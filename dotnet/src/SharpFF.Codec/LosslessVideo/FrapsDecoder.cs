// Port of libavcodec/fraps.c and of the part of huffman.c that it uses (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Images;
using SharpFF.Codec.MiscVideo;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>
/// Fraps screen capture. Versions 0 and 1 are uncompressed; from 2 on each plane has Huffman codes for the differences to the line above, for
/// 4:2:0 or, with odd versions, for RGB with green subtracted from the others.
/// </summary>
internal sealed class FrapsDecoder(CodecParameters par, CodecOptions options) : PictureDecoder(par, options)
{
    private const uint RepeatFlag = 1u << 31, LongHeaderFlag = 1 << 30;
    private readonly FrapsPlane[] _planes = [new(), new(), new()];

    protected override bool DecodePicture(Packet packet, Frame frame)
    {
        ReadOnlySpan<byte> data = packet.Data;
        if (data.Length < 4) throw SharpFFException.InvalidData("Packet is too short");
        uint header = BinaryPrimitives.ReadUInt32LittleEndian(data);
        int version = (int)(header & 255), headerSize = (header & LongHeaderFlag) != 0 ? 8 : 4, width = Par.Width, height = Par.Height;
        bool hasPalette = version == 1 && data[1] == 2;
        if (version > 5) throw SharpFFException.NotSupported($"Fraps version {version}");
        if (version < 2)
        {
            if (!hasPalette && (header & RepeatFlag) != 0) return false;
            long size = headerSize + (hasPalette ? (long)width * height + 1024 : version == 0 ? (long)width * height * 3 / 2 : (long)width * height * 3);
            if (data.Length != size) throw SharpFFException.InvalidData($"Invalid frame length {data.Length} (should be {size})");
        }
        else
        {
            if (data.Length == 8) return false;
            FindPlanes(data, headerSize);
        }

        bool rgb = (version & 1) != 0;
        Par.PixelFormat = !rgb ? PixelFormat.Yuvj420p : hasPalette ? PixelFormat.Pal8 : PixelFormat.Bgr24;
        Par.ColorRange = rgb ? ColorRange.Unspecified : ColorRange.Jpeg;
        Par.ColorSpace = rgb ? 2 : 1; // unspecified or BT.709
        ImageUtil.GetBuffer(frame, Par, Pictures);
        if (version >= 2)
        {
            if (rgb) DecodeRgb(data, frame);
            else DecodeYuv(data, frame);
        }
        else if (version == 0) CopyYuv(data[headerSize..], frame);
        else if (hasPalette) CopyPaletted(data[headerSize..], frame);
        else
            for (int y = 0; y < height; y++) data.Slice(headerSize + y * width * 3, width * 3).CopyTo(frame.Row(0, height - 1 - y));
        return true;
    }

    /// <summary>8x2 pixels after each other: two lines of luma, then both chroma planes.</summary>
    private void CopyYuv(ReadOnlySpan<byte> data, Frame frame)
    {
        if ((Par.Width & 7) != 0 || (Par.Height & 1) != 0) throw SharpFFException.InvalidData($"Invalid frame size {Par.Width}x{Par.Height}");
        for (int y = 0; y < Par.Height; y += 2)
        {
            Span<byte> even = frame.Row(0, y, Par.Width), odd = frame.Row(0, y + 1, Par.Width), u = frame.Row(1, y >> 1, Par.Width / 2), v = frame.Row(2, y >> 1, Par.Width / 2);
            for (; even.Length >= 8 && odd.Length >= 8; even = even[8..], odd = odd[8..], u = u[4..], v = v[4..], data = data[24..])
            {
                BinaryPrimitives.WriteUInt64LittleEndian(even, BinaryPrimitives.ReadUInt64LittleEndian(data));
                BinaryPrimitives.WriteUInt64LittleEndian(odd, BinaryPrimitives.ReadUInt64LittleEndian(data[8..]));
                BinaryPrimitives.WriteUInt32LittleEndian(u, BinaryPrimitives.ReadUInt32LittleEndian(data[16..]));
                BinaryPrimitives.WriteUInt32LittleEndian(v, BinaryPrimitives.ReadUInt32LittleEndian(data[20..]));
            }
        }
    }

    private void CopyPaletted(ReadOnlySpan<byte> data, Frame frame)
    {
        var palette = frame.Row(1, 0, 1024);
        for (int i = 0; i < 1024; i += 4) BinaryPrimitives.WriteUInt32LittleEndian(palette[i..], BinaryPrimitives.ReadUInt32LittleEndian(data[i..]) | 0xFF000000);
        for (int y = 0; y < Par.Height; y++) data.Slice(1024 + y * Par.Width, Par.Width).CopyTo(frame.Row(0, y));
    }

    private void FindPlanes(ReadOnlySpan<byte> data, int headerSize)
    {
        const int Counts = 1024;
        if (!data[headerSize..].StartsWith("FPSx"u8) || data.Length < 3 * Counts + 24) throw SharpFFException.InvalidData("error in data stream");
        int size = data.Length - headerSize;
        uint before = 0;
        for (int i = 0; i < 3; i++)
        {
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(data[(headerSize + 4 + 4 * i)..]);
            if (start >= size || i > 0 && start <= before + Counts) throw SharpFFException.InvalidData($"plane {i} offset is out of bounds");
            _planes[i].Start = headerSize + (int)start;
            if (i > 0) _planes[i - 1].End = headerSize + (int)start;
            before = start;
        }
        _planes[2].End = data.Length;
    }

    private void DecodeYuv(ReadOnlySpan<byte> data, Frame frame)
    {
        for (int i = 0; i < 3; i++)
        {
            int width = i == 0 ? Par.Width : Par.Width >> 1, height = i == 0 ? Par.Height : Par.Height >> 1;
            var plane = _planes[i];
            plane.Begin(data, width);
            Span<byte> before = default;
            for (int y = 0; y < height; y++)
            {
                var differences = plane.ReadLine(data);
                var line = frame.Row(i, y, width);
                if (y > 0) TensorPrimitives.Add<byte>(before, differences, line);
                else if (i > 0) TensorPrimitives.Add<byte>(differences, 0x80, line);
                else differences.CopyTo(line);
                before = line;
            }
        }
    }

    private void DecodeRgb(ReadOnlySpan<byte> data, Frame frame)
    {
        int width = Par.Width;
        foreach (var plane in _planes)
        {
            plane.Begin(data, width);
            plane.ClearLine(width);
        }
        for (int y = Par.Height - 1; y >= 0; y--)
        {
            Span<byte> blue = _planes[0].AddLine(data), green = _planes[1].AddLine(data), red = _planes[2].AddLine(data);
            Interleave(blue, green, red, frame.Row(0, y));
        }
    }

    /// <summary>Adds green to the other two, and writes pixels of three bytes.</summary>
    private static void Interleave(ReadOnlySpan<byte> blue, ReadOnlySpan<byte> green, ReadOnlySpan<byte> red, Span<byte> to)
    {
        green = green[..blue.Length];
        red = red[..blue.Length];
        int x = 0;
        var pack = Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 255, 255, 255, 255);
        for (; x <= blue.Length - 18; x += 16)
        {   // writes 4 bytes too many
            var g = Vector128.Create(green.Slice(x, 16));
            Vector128<byte> b = Vector128.Create(blue.Slice(x, 16)) + g, r = Vector128.Create(red.Slice(x, 16)) + g;
            Vector128<short> bg0 = Simd.ZipLow(b, g).AsInt16(), bg1 = Simd.ZipHigh(b, g).AsInt16();
            Vector128<short> r0 = Simd.ZipLow(r, r).AsInt16(), r1 = Simd.ZipHigh(r, r).AsInt16();
            var line = to.Slice(3 * x, 52);
            Vector128.Shuffle(Simd.ZipLow(bg0, r0).AsByte(), pack).CopyTo(line);
            Vector128.Shuffle(Simd.ZipHigh(bg0, r0).AsByte(), pack).CopyTo(line[12..]);
            Vector128.Shuffle(Simd.ZipLow(bg1, r1).AsByte(), pack).CopyTo(line[24..]);
            Vector128.Shuffle(Simd.ZipHigh(bg1, r1).AsByte(), pack).CopyTo(line[36..]);
        }
        for (; x < blue.Length; x++)
        {
            byte g = green[x];
            (to[3 * x], to[3 * x + 1], to[3 * x + 2]) = ((byte)(blue[x] + g), g, (byte)(red[x] + g));
        }
    }
}

/// <summary>The Huffman codes of a plane: 256 counts, from which the codes follow, and the codes in 32-bit words.</summary>
internal sealed class FrapsPlane
{
    /// <summary>The bits that the table looks at. Three lookups fit into what is at hand after a load.</summary>
    private const int Bits = 11;
    private const int LengthShift = 24, CountShift = 28;

    public int Start, End;
    private int _codes, _endBit, _position;

    /// <summary>For the next bits up to three symbols, the length of their codes and the number of symbols; 0 for longer codes.</summary>
    private readonly uint[] _table = new uint[1 << Bits];
    /// <summary>All codes in ascending order: the first 32 bits from which on they apply, their lengths and symbols.</summary>
    private readonly uint[] _firsts = new uint[256];
    private readonly byte[] _lengths = new byte[256], _symbols = new byte[256];

    private byte[] _buffer = [], _line = [];
    private int _width, _ready;

    public void Begin(ReadOnlySpan<byte> data, int width)
    {
        if (End - Start < 1024) throw SharpFFException.InvalidData("Error decoding plane");
        BuildCodes(data[Start..]);
        (_codes, _position, _endBit) = (Start + 1024, 0, 8 * (End - Start - 1024));
        (_width, _ready) = (width, 0);
        if (_buffer.Length < width + 16) _buffer = new byte[width + 16];
    }

    public void ClearLine(int width)
    {
        if (_line.Length != width) _line = new byte[width];
        else Array.Clear(_line);
    }

    /// <summary>Adds the next line to the one before.</summary>
    public Span<byte> AddLine(ReadOnlySpan<byte> data)
    {
        TensorPrimitives.Add<byte>(_line, ReadLine(data), _line);
        return _line;
    }

    /// <summary>ff_huff_build_tree with zero counts, in linear time after sorting. Of equal counts the lower symbol comes first, then the older node.</summary>
    private void BuildCodes(ReadOnlySpan<byte> counts)
    {
        Span<ulong> sorted = stackalloc ulong[256]; // count << 32 | symbol
        long sum = 0;
        uint largest = 0;
        for (int i = 0; i < 256; i++)
        {
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(counts[(4 * i)..]);
            sum += count;
            largest = Math.Max(largest, count);
            sorted[i] = (ulong)count << 32 | (uint)i;
        }
        if (sum >> 31 != 0) throw SharpFFException.InvalidData("Too high symbol frequencies. Tree construction is not possible");
        Span<short> children = stackalloc short[2 * 256]; // 0-255 for leaves in the order of the sort, then the nodes
        if (largest < 1 << 23)
        {
            sorted.Sort();
            BuildTree(sorted, children);
        }
        else
        {
            QuickSort.Sort(sorted, default(OverflowingComparer));
            BuildTreeByInsertion(sorted, children);
        }

        // Depth first, the first child with a 0
        Span<short> stack = stackalloc short[256];
        Span<byte> depths = stackalloc byte[256];
        int top = 1, codes = 0;
        (stack[0], depths[0]) = (256 + 254, 0);
        ulong next = 0;
        while (top > 0)
        {
            int node = stack[--top], depth = depths[top];
            if (node < 256)
            {
                if (depth > 32) throw SharpFFException.InvalidData("Error building tree");
                (_firsts[codes], _lengths[codes], _symbols[codes]) = ((uint)next, (byte)depth, (byte)sorted[node]);
                codes++;
                next += 1UL << 32 - depth;
                continue;
            }
            (stack[top], depths[top++]) = (children[2 * (node - 256) + 1], (byte)(depth + 1));
            (stack[top], depths[top++]) = (children[2 * (node - 256)], (byte)(depth + 1));
        }
        FillTable();
    }

    /// <summary>Each node takes the two smallest that are left; as nodes are made in the order of their counts, they need no sort.</summary>
    private static void BuildTree(ReadOnlySpan<ulong> sorted, Span<short> children)
    {
        Span<uint> nodeCounts = stackalloc uint[256];
        int leaf = 0, inner = 0;
        for (int node = 0; node < 255; node++)
        {
            uint count = 0;
            for (int side = 0; side < 2; side++)
            {
                if (leaf < 256 && (inner == node || (uint)(sorted[leaf] >> 32) <= nodeCounts[inner]))
                {
                    children[2 * node + side] = (short)leaf;
                    count += (uint)(sorted[leaf++] >> 32);
                }
                else
                {
                    children[2 * node + side] = (short)(256 + inner);
                    count += nodeCounts[inner++];
                }
            }
            nodeCounts[node] = count;
        }
    }

    /// <summary>What C compares; with counts from 2^23 on the difference overflows, and the leaves are not in order.</summary>
    private readonly struct OverflowingComparer : IComparer<ulong>
    {
        public int Compare(ulong a, ulong b) => (int)(((uint)(a >> 32) - (uint)(b >> 32)) * 256 + (uint)a - (uint)b);
    }

    /// <summary>The same as C does it, which takes the nodes in the order of the list also if it is not one of counts.</summary>
    private static void BuildTreeByInsertion(ReadOnlySpan<ulong> sorted, Span<short> children)
    {
        Span<ulong> list = stackalloc ulong[512]; // count << 32 | number
        list.Clear();
        for (int i = 0; i < 256; i++) list[i] = sorted[i] >> 32 << 32 | (uint)i;
        for (int node = 0; node < 256; node++)
        {
            ulong first = list[2 * node], second = list[2 * node + 1];
            (children[2 * node], children[2 * node + 1]) = ((short)first, (short)second);
            uint count = (uint)(first >> 32) + (uint)(second >> 32);
            int at = 256 + node;
            for (; at > 2 * node + 2 && count < (uint)(list[at - 1] >> 32); at--) list[at] = list[at - 1];
            if (at < 512) list[at] = (ulong)count << 32 | (uint)(256 + node);
        }
    }

    private void FillTable()
    {
        Span<uint> table = _table;
        Span<uint> single = stackalloc uint[1 << Bits]; // length << 8 | symbol
        single.Clear();
        for (int i = 0; i < 256; i++)
            if (_lengths[i] <= Bits) single.Slice((int)(_firsts[i] >> 32 - Bits), 1 << Bits - _lengths[i]).Fill((uint)_lengths[i] << 8 | _symbols[i]);
        for (int i = 0; i < table.Length; i++)
        {
            uint entry = 0;
            int length = 0, count = 0;
            for (; count < 3; count++)
            {
                uint code = single[(i << length) & (1 << Bits) - 1];
                int more = (int)(code >> 8);
                if (more == 0 || length + more > Bits) break;
                entry |= (code & 255) << 8 * count;
                length += more;
            }
            table[i] = count == 0 ? 0 : entry | (uint)length << LengthShift | (uint)count << CountShift;
        }
    }

    /// <summary>At least 33 bits from a position on, in the upper end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Load(ReadOnlySpan<byte> words, int position)
    {
        int at = position >> 5 << 2;
        ulong v = (uint)at < (uint)words.Length && words.Length - at >= 8 ? BinaryPrimitives.ReadUInt64LittleEndian(words[at..]) : LoadEnd(words, at);
        return BitOperations.RotateLeft(v, 32) << (position & 31);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong LoadEnd(ReadOnlySpan<byte> words, int at)
    {
        ulong v = 0;
        for (int i = Math.Min(words.Length - at, 8) - 1; i >= 0; i--) v = v << 8 | words[at + i];
        return v;
    }

    /// <summary>The symbols of a line, valid until the next call.</summary>
    public ReadOnlySpan<byte> ReadLine(ReadOnlySpan<byte> data)
    {
        var words = data[_codes..End];
        ReadOnlySpan<uint> table = _table.AsSpan(0, 1 << Bits);
        Span<byte> buffer = _buffer;
        int width = _width, n = _ready, position = _position;
        // Lookups give more symbols than there are left in a line at times; they are for the next one.
        if (n > 0) BinaryPrimitives.WriteUInt64LittleEndian(buffer, BinaryPrimitives.ReadUInt64LittleEndian(buffer[width..]));
        while (n < width)
        {
            ulong bits = Load(words, position);
            uint entry = table[(int)(bits >> 64 - Bits)];
            if (entry == 0)
            {
                position += ReadLongCode((uint)(bits >> 32), out buffer[n++]);
                continue;
            }
            for (int i = 0; ;)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(buffer[n..], entry);
                n += (int)(entry >> CountShift);
                int length = (int)(entry >> LengthShift) & 15;
                position += length;
                if (++i == 3) break;
                bits <<= length;
                entry = table[(int)(bits >> 64 - Bits)];
            }
        }
        (_ready, _position) = (n - width, position);
        if (position > _endBit)
        {   // The symbols for the next line do not count yet
            for (int i = 0; i < _ready; i++) position -= LengthOf(buffer[width + i]);
            if (position > _endBit) throw SharpFFException.InvalidData("Error decoding plane");
        }
        return buffer[..width];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ReadLongCode(uint bits, out byte symbol)
    {
        int i = _firsts.AsSpan().BinarySearch(bits);
        if (i < 0) i = ~i - 1;
        symbol = _symbols[i];
        return _lengths[i];
    }

    private int LengthOf(byte symbol) => _lengths[_symbols.AsSpan().IndexOf(symbol)];
}
