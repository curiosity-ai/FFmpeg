// Port of libavcodec/4xm.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Codec.H264;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.Games;

/// <summary>
/// 4X Movie: key frames are similar to JPEG or have blocks of four colours. The other ones have blocks of 8x8 to 1x2 pixels from the last picture.
/// </summary>
internal sealed class FourXmDecoder : GameVideoDecoder
{
    private const int MaxParts = 100, BlockTypeBits = 5, EndOfPrefixes = 256;

    /// <summary>The types of blocks; <see cref="Same"/> has a different meaning in old versions.</summary>
    private const int Moved = 0, SplitHeight = 1, SplitWidth = 2, Same = 3, MovedAndBrighter = 4, Filled = 5, TwoPixels = 6;

    private static uint Tag(ReadOnlySpan<byte> name) => BinaryPrimitives.ReadUInt32LittleEndian(name);

    /// <summary>A frame that comes in several packets.</summary>
    private struct PartialFrame
    {
        public byte[]? Data;
        public int Size, Id;
    }

    private readonly int _version, _stride;
    /// <summary>What the decoder writes to. Its blocks can keep what was there two pictures ago, so it is not the output.</summary>
    private byte[] _picture, _last;
    private readonly PartialFrame[] _parts = new PartialFrame[MaxParts];
    private byte[] _swapped = [];

    /// <summary>The motion vectors as distances in bytes.</summary>
    private readonly int[] _vectors = new int[256];
    /// <summary>For each of four sets of codes the block type for the next bits, and above 4 bits the length of the code.</summary>
    private readonly byte[] _blockTypes = new byte[4 << BlockTypeBits];

    private readonly PrefixTable _prefixes = new();
    private readonly int[] _coefficients = new int[64];
    /// <summary>The samples of a macroblock: four blocks of luma and one of each chroma.</summary>
    private readonly short[] _samples = new short[6 * 64];

    public FourXmDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        int width = Par.Width, height = Par.Height;
        if (Par.ExtraData.Length != 4) throw SharpFFException.InvalidData("extradata wrong or missing");
        if ((width | height) % 16 != 0) throw SharpFFException.InvalidData("unsupported width/height");
        if (!ImageUtil.SizeOk(width, height)) throw SharpFFException.InvalidData("invalid dimensions");
        _version = BinaryPrimitives.ReadUInt16LittleEndian(Par.ExtraData.AsSpan(2));
        Par.PixelFormat = _version > 2 ? PixelFormat.Rgb565le : PixelFormat.Bgr555le;
        _stride = 2 * width;
        (_picture, _last) = (new byte[_stride * height], new byte[_stride * height]);
        bool isNew = _version > 1;
        for (int i = 0; i < 256; i++)
            _vectors[i] = isNew ? 2 * FourXmTables.Vectors[2 * i] + FourXmTables.Vectors[2 * i + 1] * _stride : 2 * ((i & 15) - 8) + ((i >> 4) - 8) * _stride;
        var codes = FourXmTables.BlockTypes[(isNew ? 0 : 56)..];
        for (int set = 0; set < 4; set++)
            for (int type = 0; type < 7; type++)
            {
                int code = codes[14 * set + 2 * type], length = codes[14 * set + 2 * type + 1];
                if (length != 0) _blockTypes.AsSpan((set << BlockTypeBits) + (code << BlockTypeBits - length), 1 << BlockTypeBits - length).Fill((byte)(type | length << 4));
            }
    }

    private static uint Number(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
    private static SharpFFException Damaged(string what) => SharpFFException.InvalidData(what);

    protected override bool DecodePicture(Packet pkt, Frame f)
    {
        var data = pkt.PaddedData;
        int size = pkt.Size;
        if (size < 20 || size < unchecked(Number(data, 4) + 8)) throw Damaged("size mismatch");
        uint tag = Number(data, 0);
        int start = 12;
        if (tag == Tag("cfrm"u8))
        {
            if (!AddPart(data, size, out int part)) return false;
            data = _parts[part].Data;
            (size, start) = (_parts[part].Size, 0);
            (_parts[part].Size, _parts[part].Id) = (0, 0);
            tag = Tag("pfrm"u8);
        }
        bool isKey = tag == Tag("ifr2"u8) || tag == Tag("ifrm"u8);
        if (!isKey && tag != Tag("pfrm"u8) && tag != Tag("pfr2"u8)) throw Damaged($"ignoring unknown chunk length:{size}");
        Allocate(f);
        f.IsKey = isKey;
        f.PictureType = isKey ? PictureType.I : PictureType.P;
        if (tag == Tag("ifr2"u8)) DecodeColorBlocks(data[(start - 4)..size]);
        else if (isKey) DecodeKeyFrame(data[start..], size - start);
        else DecodeInterFrame(data, start, size);
        for (int y = 0; y < Par.Height; y++) _picture.AsSpan(y * _stride, _stride).CopyTo(f.Row(0, y));
        (_picture, _last) = (_last, _picture);
        return true;
    }

    /// <summary>Adds a packet to its frame, and returns true with the number of the frame when it is complete.</summary>
    private bool AddPart(ReadOnlySpan<byte> data, int size, out int index)
    {
        const int Header = 20;
        if (_version <= 1) throw Damaged($"cfrm in version {_version}");
        int id = (int)Number(data, 12), wholeSize = (int)Number(data, 16), free = -1;
        if (wholeSize < 0) throw Damaged("sizes invalid");
        for (index = 0; index < MaxParts && _parts[index].Id != id; index++)
            if (_parts[index].Size == 0) free = index;
        if (index == MaxParts)
        {
            if (free < 0) throw Damaged("too many incomplete frames");
            index = free;
        }
        ref var part = ref _parts[index];
        part.Id = id;
        int whole = checked(part.Size + size - Header);
        if (part.Data is null || part.Data.Length < whole + FFConst.InputPadding) Array.Resize(ref part.Data, Math.Max(whole + FFConst.InputPadding, 2 * part.Size));
        data[Header..size].CopyTo(part.Data.AsSpan(part.Size));
        part.Data.AsSpan(whole).Clear();
        part.Size = whole;
        return whole >= wholeSize;
    }

    /// <summary>Copies the part of a packet that has 32-bit words with the opposite order of bytes.</summary>
    private ReadOnlySpan<byte> Swap(ReadOnlySpan<byte> src)
    {
        if (_swapped.Length < src.Length) _swapped = new byte[src.Length];
        var dst = _swapped.AsSpan(0, src.Length);
        int words = src.Length & ~3;
        EaBlocks.SwapBytes(src[..words], dst, 4);
        src[words..].CopyTo(dst[words..]);
        return dst;
    }

    /// <summary>What describes an inter frame.</summary>
    private ref struct Streams
    {
        public CheckedBitReader Bits;
        public ReadOnlySpan<byte> Vectors, Colors;
    }

    /// <summary>decode_p_frame.</summary>
    private void DecodeInterFrame(ReadOnlySpan<byte> packet, int start, int end)
    {
        const int Header = 20;
        var data = packet[start..];
        uint size = (uint)(end - start), bits, colors, vectors, header = 0;
        if (_version > 1)
        {
            header = Header;
            if (size < header) throw Damaged("packet too small");
            (bits, colors, vectors) = (Number(data, 8), Number(data, 12), Number(data, 16));
        }
        else
        {
            bits = BinaryPrimitives.ReadUInt16LittleEndian(packet[(start - 4)..]);
            colors = BinaryPrimitives.ReadUInt16LittleEndian(packet[(start - 2)..]);
            vectors = (uint)Math.Max((int)(size - bits - colors), 0);
        }
        if (bits > size || bits >= int.MaxValue / 8 || vectors > size - bits || colors > size - vectors - bits || header > size - vectors - bits - colors) throw Damaged("wrong sizes");
        var s = new Streams
        {
            Bits = new(Swap(data.Slice((int)header, (int)bits)), (int)bits),
            Colors = data[(int)(header + bits)..(int)size],
            Vectors = data[(int)(header + bits + colors)..(int)size],
        };
        for (int y = 0; y < Par.Height; y += 8)
            for (int x = 0; x < _stride; x += 16) DecodeBlock(ref s, y * _stride + x, 3, 3);
    }

    /// <summary>decode_p_block for a block with a size of powers of 2.</summary>
    private void DecodeBlock(ref Streams s, int offset, int log2Width, int log2Height)
    {
        if (s.Bits.BitsLeft < 1) throw Damaged("bitstream overread");
        int set = log2Width > 0 && log2Height > 0 ? 0 : log2Width + log2Height == 1 ? 3 : log2Height == 0 ? 1 : 2;
        int entry = _blockTypes[(set << BlockTypeBits) + (int)(s.Bits.Window() >> 64 - BlockTypeBits)], type = entry & 15, vector = 0;
        s.Bits.Skip(entry >> 4);
        uint add = 0;
        switch (type)
        {
            case SplitHeight:
                log2Height--;
                DecodeBlock(ref s, offset, log2Width, log2Height);
                DecodeBlock(ref s, offset + (_stride << log2Height), log2Width, log2Height);
                return;
            case SplitWidth:
                log2Width--;
                DecodeBlock(ref s, offset, log2Width, log2Height);
                DecodeBlock(ref s, offset + (2 << log2Width), log2Width, log2Height);
                return;
            case TwoPixels:
                uint pixels = TakeColor(ref s, 4);
                BinaryPrimitives.WriteUInt16LittleEndian(_picture.AsSpan(offset), (ushort)pixels);
                BinaryPrimitives.WriteUInt16LittleEndian(_picture.AsSpan(offset + (log2Width > 0 ? 2 : _stride)), (ushort)(pixels >> 16));
                return;
            case Same:
                if (_version >= 2) return;
                break;
            case Filled:
                add = TakeColor(ref s, 2);
                Fill(offset, log2Width, 1 << log2Height, (ushort)add);
                return;
            case Moved or MovedAndBrighter:
                if (s.Vectors.IsEmpty) throw Damaged("bytestream overread");
                vector = _vectors[s.Vectors[0]];
                s.Vectors = s.Vectors[1..];
                if (type == MovedAndBrighter) add = TakeColor(ref s, 2) * 0x10001;
                break;
        }
        int from = offset + vector, end = _stride * (Par.Height - (1 << log2Height) + 1) - (2 << log2Width);
        if (from < 0 || from > end) throw Damaged("mv out of pic");
        Copy(from, offset, log2Width, 1 << log2Height, add);
    }

    /// <summary>One or two of the next colours.</summary>
    private static uint TakeColor(ref Streams s, int bytes)
    {
        if (s.Colors.Length < bytes) throw Damaged("wordstream overread");
        uint v = bytes == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(s.Colors) : Number(s.Colors, 0);
        s.Colors = s.Colors[bytes..];
        return v;
    }

    private void Fill(int offset, int log2Width, int height, ushort color)
    {
        for (; height > 0; height--, offset += _stride)
        {
            var line = _picture.AsSpan(offset, 2 << log2Width);
            if (line.Length == 16) Vector128.Create(color).AsByte().CopyTo(line);
            else
                for (int x = 0; x < line.Length; x += 2) BinaryPrimitives.WriteUInt16LittleEndian(line[x..], color);
        }
    }

    /// <summary>mcdc: a copy with the same value added to all pixels. C adds it to pairs, so the first one of them carries into the second one.</summary>
    private void Copy(int from, int to, int log2Width, int height, uint add)
    {
        int stride = _stride, last = (height - 1) * stride;
        ReadOnlySpan<byte> src = _last.AsSpan(from);
        var dst = _picture.AsSpan(to);
        var adds = Vector128.Create(add);
        switch (log2Width)
        {
            case 0:
                for (int o = 0; o <= last; o += stride) BinaryPrimitives.WriteUInt16LittleEndian(dst[o..], (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(src[o..]) + add));
                break;
            case 1:
                for (int o = 0; o <= last; o += stride) BinaryPrimitives.WriteUInt32LittleEndian(dst[o..], BinaryPrimitives.ReadUInt32LittleEndian(src[o..]) + add);
                break;
            case 2:
                for (int o = 0; o <= last; o += stride)
                    BinaryPrimitives.WriteUInt64LittleEndian(dst[o..], (Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(src[o..])).AsUInt32() + adds).AsUInt64().ToScalar());
                break;
            default:
                for (int o = 0; o <= last; o += stride) (Vector128.Create(src.Slice(o, 16)).AsUInt32() + adds).AsByte().CopyTo(dst.Slice(o, 16));
                break;
        }
    }

    /// <summary>decode_i2_frame: 16x16 pixels have two colours and two between them, one of the four for 4x4 pixels.</summary>
    private void DecodeColorBlocks(ReadOnlySpan<byte> data)
    {
        if (data.Length < (Par.Width >> 4) * (Par.Height >> 4) * 8) throw Damaged("packet size too small");
        for (int y = 0; y < Par.Height; y += 16)
            for (int x = 0; x < _stride; x += 32)
            {
                int first = BinaryPrimitives.ReadUInt16LittleEndian(data), second = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
                ulong colors = (uint)(first | second << 16) | (ulong)(uint)(Mix(first, second) | Mix(second, first) << 16) << 32;
                uint bits = Number(data, 4);
                data = data[8..];
                for (int line = 0; line < 16; line += 4, bits >>= 8)
                {
                    ulong a = FourPixels(colors, bits), b = FourPixels(colors, bits >> 2), c = FourPixels(colors, bits >> 4), d = FourPixels(colors, bits >> 6);
                    var pixels = Vector256.Create(a, b, c, d).AsByte();
                    for (int i = 0; i < 4; i++) pixels.CopyTo(_picture.AsSpan((y + line + i) * _stride + x, 32));
                }
            }
    }

    private static ulong FourPixels(ulong colors, uint index) => (ushort)(colors >> (int)(index & 3) * 16) * 0x0001000100010001UL;

    /// <summary>mix: two thirds of a colour and one third of the other one.</summary>
    private static int Mix(int a, int b)
    {
        int blue = 2 * (a & 0x1F) + (b & 0x1F), green = 2 * (a & 0x3E0) + (b & 0x3E0) >> 5, red = 2 * (a >> 10) + (b >> 10);
        return red / 3 * 1024 + green / 3 * 32 + blue / 3;
    }

    /// <summary>decode_i_frame: run lengths and sizes with prefix codes are in one part, the bits of the values in another one.</summary>
    private void DecodeKeyFrame(ReadOnlySpan<byte> data, int size)
    {
        const uint MaxSize = 1 << 26;
        uint valueSize = Number(data, 0);
        if (valueSize > MaxSize || size < valueSize + 12) throw Damaged("packet size too small");
        uint prefixSize = unchecked(4 * Number(data, (int)valueSize + 4));
        if (prefixSize > MaxSize || prefixSize + valueSize + 12 != size) throw Damaged("size mismatch");
        int start = (int)valueSize + 12;
        start += ReadCodes(data[start..], (int)prefixSize);
        var values = new CheckedBitReader(data[4..], (int)valueSize);
        var prefixes = new CheckedBitReader(Swap(data[start..size]), size - start);
        int dc = 0;
        for (int y = 0; y < Par.Height; y += 16)
            for (int x = 0; x < _stride; x += 32)
            {
                for (int i = 0; i < 6; i++) DecodeCoefficients(ref prefixes, ref values, ref dc, _samples.AsSpan(64 * i, 64), i < 4);
                Paint(y * _stride + x);
            }
    }

    /// <summary>read_huffman_tables: creates the codes from how often each of them occurs, and returns the size of these numbers.</summary>
    private int ReadCodes(ReadOnlySpan<byte> data, int size)
    {
        const int Leaves = 257, None = 256 * 256;
        Span<int> frequencies = stackalloc int[2 * Leaves], parents = stackalloc int[2 * Leaves];
        Span<bool> isSecond = stackalloc bool[2 * Leaves];
        frequencies.Clear();
        parents.Fill(-1);
        int at = 2;
        for (int start = data[0], end = data[1]; ;)
        {
            if (size - at < Math.Max(end - start + 1, 0) + 1) throw Damaged("invalid data in read_huffman_tables");
            for (int i = start; i <= end; i++) frequencies[i] = data[at++];
            start = data[at++];
            if (start == 0) break;
            end = data[at++];
        }
        frequencies[EndOfPrefixes] = 1;
        at = at + 3 & ~3;
        if (at > size) throw Damaged("ptr overflow in read_huffman_tables");

        // The two nodes with the lowest frequencies get a common parent until there is only one.
        for (int node = Leaves; node < 512; node++)
        {
            int lowest = None, second = None, lowestNode = 0, secondNode = 0;
            for (int i = 0; i < node; i++)
            {
                int n = frequencies[i];
                if (n == 0 || n >= second) continue;
                if (n < lowest) (second, secondNode, lowest, lowestNode) = (lowest, lowestNode, n, i);
                else (second, secondNode) = (n, i);
            }
            if (second == None) break;
            frequencies[node] = lowest + second;
            isSecond[lowestNode] = false;
            isSecond[secondNode] = true;
            parents[lowestNode] = parents[secondNode] = node;
            frequencies[lowestNode] = frequencies[secondNode] = 0;
        }

        _prefixes.Clear();
        for (int i = 0; i < Leaves; i++)
        {
            uint code = 0;
            int length = 0;
            for (int node = i; parents[node] >= 0; node = parents[node], length++)
                if (isSecond[node]) code |= 1u << length;
            if (length > 0) _prefixes.Add(code, length, i);
        }
        return at;
    }

    /// <summary>decode_i_block and its transform. For luma the average gray is added.</summary>
    private void DecodeCoefficients(ref CheckedBitReader prefixReader, ref CheckedBitReader valueReader, ref int dc, Span<short> dst, bool isLuma)
    {
        var prefixes = prefixReader;
        var values = valueReader;
        if (prefixes.BitsLeft < 2) throw Damaged("bitstream overread");
        long entry = _prefixes.Read(prefixes.Window());
        prefixes.Skip(PrefixTable.Length(entry));
        int code = (int)entry;
        if (code >> 4 != 0 || !PrefixTable.IsValid(entry)) throw Damaged("error dc run != 0");
        ReadOnlySpan<byte> quantizers = FourXmTables.Quantizers, zigzag = H264Tables.ZigzagDirect;
        dc += ReadValue(ref values, code) * quantizers[0];
        var block = _coefficients.AsSpan(0, 64);
        block.Clear();
        const int Gray = 0x80 * 8 * 8;
        block[0] = (short)(dc + (isLuma ? Gray : 0));
        bool isConstant = true;
        for (int i = 1; i < 64;)
        {
            entry = _prefixes.Read(prefixes.Window());
            prefixes.Skip(PrefixTable.Length(entry));
            code = (int)entry;
            if (code == 0) break;
            i += code >> 4;
            if (code == 0xF0)
            {
                i++;
                continue;
            }
            if ((code & 15) == 0) throw Damaged("0 coeff");
            int value = ReadValue(ref values, code & 15);
            if (i >= 64) break;
            int position = zigzag[i++] & 63;
            block[position] = (short)(value * quantizers[position]);
            isConstant = false;
        }
        prefixReader = prefixes;
        valueReader = values;
        if (isConstant) FourXmDsp.TransformConstant(block[0], dst);
        else FourXmDsp.Transform(block, dst);
    }

    /// <summary>get_xbits: like the values in JPEG. Without bits it is 0.</summary>
    private static int ReadValue(ref CheckedBitReader r, int bits)
    {
        int v = (int)r.Read(bits);
        return bits == 0 || v >> bits - 1 != 0 ? v : v - (1 << bits) + 1;
    }

    /// <summary>The second half of idct_put: 16x16 pixels.</summary>
    private void Paint(int offset)
    {
        ReadOnlySpan<short> samples = _samples;
        for (int y = 0; y < 16; y++, offset += _stride)
        {
            int left = (y >> 3) * 128 + (y & 7) * 8, chroma = 256 + (y >> 1) * 8;
            FourXmDsp.Convert(samples.Slice(left, 8), samples.Slice(left + 64, 8), samples.Slice(chroma, 8), samples.Slice(chroma + 64, 8), _picture.AsSpan(offset, 32));
        }
    }
}
