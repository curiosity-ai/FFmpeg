// Port of libavcodec/eatgv.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Games;

/// <summary>Electronic Arts TGV video with a palette: whole pictures packed with a kind of LZ77, or blocks of 4x4 pixels from the last picture and from the packet.</summary>
internal sealed class EaTgvDecoder : GameVideoDecoder
{
    private const uint IntraTag = 'k' | 'V' << 8 | 'G' << 16 | (uint)'T' << 24;
    private const int MaxVectorBits = 25;

    /// <summary>The last whole picture without gaps between the lines.</summary>
    private byte[]? _picture;
    private short[] _vectors = [];
    private Vector128<byte>[] _blocks = [];

    public EaTgvDecoder(CodecParameters par, CodecOptions o) : base(par, o) => (Par.PixelFormat, Par.FrameRate) = (PixelFormat.Pal8, new(15, 1));

    protected override bool DecodePicture(Packet pkt, Frame f)
    {
        var data = pkt.Data;
        if (data.Length < 8) throw SharpFFException.InvalidData("packet too small");
        bool intra = BinaryPrimitives.ReadUInt32LittleEndian(data) == IntraTag;
        int start = 8;
        if (intra)
        {
            if (data.Length < 8 + 12) throw SharpFFException.InvalidData("truncated header");
            int width = BinaryPrimitives.ReadUInt16LittleEndian(data[8..]), height = BinaryPrimitives.ReadUInt16LittleEndian(data[10..]), colors = BinaryPrimitives.ReadUInt16LittleEndian(data[14..]);
            if (Par.Width != width || Par.Height != height) _picture = null;
            ChangeSize(width, height);
            start += 12;
            for (int i = 0; i < Math.Min(colors, 256) && data.Length - start >= 3; i++, start += 3)
                BinaryPrimitives.WriteUInt32LittleEndian(Palette.AsSpan(4 * i), 0xFF000000 | (uint)(data[start] << 16 | data[start + 1] << 8 | data[start + 2]));
            if (data.Length - start < 5) throw SharpFFException.InvalidData("packet too small");
        }
        Allocate(f);
        Palette.CopyTo(f.Data(1));
        if (intra)
        {
            f.IsKey = true;
            f.PictureType = PictureType.I;
            int width = Par.Width, height = Par.Height, stride = f.Stride(0);
            _picture ??= new byte[width * height];
            Unpack(pkt.PaddedData[start..], data.Length - start, _picture);
            var dst = f.Data(0);
            for (int y = 0; y < height; y++) _picture.AsSpan(y * width, width).CopyTo(dst[(y * stride)..]);
        }
        else
        {
            if (!Kept.HasBuffers) return false; // nothing to refer to
            f.PictureType = PictureType.P;
            DecodeInter(pkt.PaddedData[start..], data.Length - start, f);
        }
        Keep(f);
        return true;
    }

    /// <summary>unpack: copies of bytes from the packet and from the bytes before. The data can end anywhere.</summary>
    private static void Unpack(ReadOnlySpan<byte> src, int length, Span<byte> dst)
    {
        int s = (src[0] & 1) != 0 ? 5 : 2, d = 0;
        if (length - s < 3) throw SharpFFException.InvalidData("truncated intra frame");
        int size = src[s] << 16 | src[s + 1] << 8 | src[s + 2];
        s += 3;
        while (size > 0 && s < length)
        {
            // There are always at least 3 bytes of padding.
            var code = src.Slice(s, 4);
            int first = code[0], literals = first & 3, offset = 0, copied = 0;
            if ((first & 0x80) == 0)
            {
                offset = ((first & 0x60) << 3) + code[1] + 1;
                copied = (first >> 2 & 7) + 3;
                s += 2;
            }
            else if ((first & 0x40) == 0)
            {
                literals = code[1] >> 6;
                offset = ((code[1] & 0x3F) << 8 | code[2]) + 1;
                copied = (first & 0x3F) + 4;
                s += 3;
            }
            else if ((first & 0x20) == 0)
            {
                offset = ((first & 0x10) << 12) + (code[1] << 8 | code[2]) + 1;
                copied = ((first & 0xC) << 6) + code[3] + 5;
                s += 4;
            }
            else
            {
                if (first < 0xFC) literals = (first & 31) + 1 << 2;
                s++;
            }
            if (literals > length - s) break;
            if (literals > 0)
            {
                size -= literals;
                int n = Math.Min(literals, dst.Length - d);
                if (n < 4) for (int i = 0; i < n; i++) dst[d + i] = src[s + i];
                else src.Slice(s, n).CopyTo(dst[d..]);
                d += n;
                s += n;
            }
            if (copied > 0)
            {
                if (d < offset) return;
                size -= copied;
                int n = Math.Min(copied, dst.Length - d);
                BackCopy.Copy(dst, d, offset, n);
                d += n;
            }
        }
    }

    /// <summary>Four numbers of two bits, the highest first, to bytes.</summary>
    private static readonly uint[] s_indices = [.. Enumerable.Range(0, 256).Select(static v => (uint)(v >> 6 | (v >> 4 & 3) << 8 | (v >> 2 & 3) << 16 | (v & 3) << 24))];

    /// <summary>tgv_decode_inter.</summary>
    private void DecodeInter(ReadOnlySpan<byte> src, int length, Frame f)
    {
        if (length < 12) throw SharpFFException.InvalidData("truncated inter frame");
        int vectors = BinaryPrimitives.ReadUInt16LittleEndian(src), raw = BinaryPrimitives.ReadUInt16LittleEndian(src[2..]), packed = BinaryPrimitives.ReadUInt16LittleEndian(src[4..]);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(src[6..]);
        if (bits is 0 or > MaxVectorBits) throw SharpFFException.InvalidData($"Invalid value for motion vector bits: {bits}");
        src = src[12..];
        length -= 12;
        int vectorBytes = (vectors * 2 * 10 + 31 & ~31) >> 3;
        if (length < vectorBytes + 16 * raw + 8 * packed) throw SharpFFException.InvalidData("truncated inter frame");

        if (_vectors.Length < 2 * vectors) _vectors = new short[2 * vectors];
        var r = new BitReaderLE(src);
        foreach (ref short v in _vectors.AsSpan(0, 2 * vectors)) v = (short)r.ReadSigned(10);
        src = src[vectorBytes..];

        // blocks as they are, and blocks of four colours
        if (_blocks.Length < raw + packed) _blocks = new Vector128<byte>[raw + packed];
        var blocks = _blocks.AsSpan(0, raw + packed);
        for (int i = 0; i < raw; i++) blocks[i] = Vector128.Create(src.Slice(16 * i, 16));
        src = src[(16 * raw)..];
        ReadOnlySpan<uint> table = s_indices.AsSpan(0, 256);
        for (int i = 0; i < packed; i++)
        {
            var colors = Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(8 * i, 4))).AsByte();
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(8 * i + 4, 4));
            var indices = Vector128.Create(table[(int)(v >> 24)], table[(int)(v >> 16 & 255)], table[(int)(v >> 8 & 255)], table[(int)(v & 255)]);
            blocks[raw + i] = Vector128.ShuffleNative(colors, indices.AsByte());
        }
        src = src[(8 * packed)..];
        length -= vectorBytes + 16 * raw + 8 * packed;
        if (length * 8L < (long)bits * (Par.Height / 4) * (Par.Width / 4)) throw SharpFFException.InvalidData("truncated inter frame");
        BuildPicture(new(src, length), bits, _vectors.AsSpan(0, 2 * vectors), blocks, f);
    }

    /// <summary>Every block has the number of a vector or of a block of the packet.</summary>
    private void BuildPicture(BitReaderLE r, int bits, ReadOnlySpan<short> vectors, ReadOnlySpan<Vector128<byte>> blocks, Frame f)
    {
        int width = Par.Width, height = Par.Height, stride = f.Stride(0), oldStride = Kept.Stride(0);
        var dst = f.Data(0);
        ReadOnlySpan<byte> old = Kept.Data(0);
        for (int y = 0; y + 4 <= height; y += 4)
        {
            var line = dst.Slice(y * stride, 4 * stride);
            for (int x = 0; x + 4 <= width; x += 4)
            {
                int v = (int)r.Read(bits);
                if (2 * v + 1 < vectors.Length)
                {
                    int fromX = x + vectors[2 * v], fromY = y + vectors[2 * v + 1];
                    if ((uint)fromX > (uint)(width - 4) || (uint)fromY > (uint)(height - 4)) continue;
                    var from = old.Slice(fromY * oldStride + fromX, 3 * oldStride + 4);
                    Put(line, x, Get(from, 0));
                    Put(line, x + stride, Get(from, oldStride));
                    Put(line, x + 2 * stride, Get(from, 2 * oldStride));
                    Put(line, x + 3 * stride, Get(from, 3 * oldStride));
                    continue;
                }
                v -= vectors.Length / 2;
                if (v >= blocks.Length) continue;
                var block = blocks[v].AsUInt32();
                Put(line, x, block.ToScalar());
                Put(line, x + stride, block.GetElement(1));
                Put(line, x + 2 * stride, block.GetElement(2));
                Put(line, x + 3 * stride, block.GetElement(3));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Get(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(o, 4));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Put(Span<byte> d, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(o, 4), v);
    }
}
