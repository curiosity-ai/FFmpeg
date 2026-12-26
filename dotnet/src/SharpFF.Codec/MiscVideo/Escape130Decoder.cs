// Port of libavcodec/escape130.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Games;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>
/// Eidos Escape 130: YUV 4:2:0 in blocks of 2x2 pixels. Blocks are left as they are, take their values from the block before, or have new
/// ones. Luma has 6 bits, chroma 5.
/// </summary>
internal sealed class Escape130Decoder : GameVideoDecoder
{
    private const int HeaderBits = 16 * 8;

    /// <summary>A picture in the values of the stream, without gaps between the lines.</summary>
    private readonly struct Planes(int size)
    {
        public readonly byte[] Y = new byte[size], U = new byte[size / 4], V = new byte[size / 4];
    }

    private readonly byte[] _averages;
    private readonly int _width, _height;
    private Planes _new, _old;

    public Escape130Decoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        Par.PixelFormat = PixelFormat.Yuv420p;
        (_width, _height) = (Par.Width, Par.Height);
        if ((_width & 1 | _height & 1) != 0) throw SharpFFException.InvalidData("Dimensions should be a multiple of two.");
        (_new, _old) = (new(_width * _height), new(_width * _height));
        _averages = new byte[_width * _height / 4];
        _old.U.AsSpan().Fill(0x10);
        _old.V.AsSpan().Fill(0x10);
    }

    protected override bool DecodePicture(Packet pkt, Frame f)
    {
        if (pkt.Size <= HeaderBits / 8) throw SharpFFException.InvalidData("Insufficient frame data");
        var r = new BitReaderLE(pkt.PaddedData, pkt.Size);
        r.Skip(HeaderBits);
        DecodeBlocks(r);
        Allocate(f);
        for (int y = 0; y < _height; y++) ShowLuma(_new.Y.AsSpan(y * _width, _width), f.Row(0, y));
        for (int y = 0; y < _height / 2; y++)
        {
            ShowChroma(_new.U.AsSpan(y * _width / 2, _width / 2), f.Row(1, y));
            ShowChroma(_new.V.AsSpan(y * _width / 2, _width / 2), f.Row(2, y));
        }
        (_new, _old) = (_old, _new);
        return true;
    }

    /// <summary>decode_skip_count: how many blocks stay before the next one that changes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadSkip(ref BitReaderLE r)
    {
        if (r.BitsLeft >= 1 + 3)
        {
            if (r.ReadBit()) return 0;
            int v = (int)r.Read(3);
            if (v != 0) return v;
            v = (int)r.Read(8);
            if (v != 0) return v + 7;
            v = (int)r.Read(15);
            if (v != 0) return v + 262;
        }
        throw SharpFFException.InvalidData("Error decoding skip value");
    }

    private void DecodeBlocks(BitReaderLE r)
    {
        int stride = _width;
        Span<byte> luma = _new.Y, u = _new.U, v = _new.V, averages = _averages;
        ReadOnlySpan<byte> oldLuma = _old.Y, oldU = _old.U, oldV = _old.V;
        ReadOnlySpan<ulong> patterns = s_patterns.AsSpan(0, 256);
        // the values of the last block; the pixels in the order of the lines
        uint pixels = 0, cb = 0x10, cr = 0x10;
        int average = 0;
        for (int row = 0, column = 0, i = 0; i < u.Length; i++)
        {
            int skip = Math.Min(ReadSkip(ref r), u.Length - i);
            if (skip > 0)
            {
                for (int left = skip; left > 0;)
                {
                    int n = Math.Min(left, stride / 2 - column), o = 2 * (row * stride + column);
                    Copy(oldLuma, luma, o, 2 * n);
                    Copy(oldLuma, luma, o + stride, 2 * n);
                    Copy(oldU, u, i, n);
                    Copy(oldV, v, i, n);
                    i += n;
                    left -= n;
                    column += n;
                    if (column == stride / 2) (column, row) = (0, row + 1);
                }
                if (i == u.Length) break;
                // where the last one of them is
                int last = 2 * (column == 0 ? (row - 1) * stride + stride / 2 - 1 : row * stride + column - 1);
                pixels = BinaryPrimitives.ReadUInt16LittleEndian(oldLuma.Slice(last, 2)) | (uint)BinaryPrimitives.ReadUInt16LittleEndian(oldLuma.Slice(last + stride, 2)) << 16;
                (cb, cr, average) = (oldU[i - 1], oldV[i - 1], averages[i - 1]);
            }

            if (r.ReadBit())
            {
                int pattern = (int)r.Read(8);
                average = 2 * (int)r.Read(5);
                pixels = Clip(Vector128.CreateScalar(patterns[pattern]).AsInt16() + Vector128.Create((short)average));
            }
            else if (r.ReadBit())
            {
                if (r.ReadBit()) average = (int)r.Read(6);
                else
                {
                    // from -4 to 4 without 0
                    int adjust = (int)r.Read(3);
                    average = average + adjust - 4 + (adjust >> 2) & 63;
                }
                pixels = (uint)average * 0x01010101;
            }
            if (r.ReadBit())
            {
                if (r.ReadBit())
                {
                    cb = r.Read(5);
                    cr = r.Read(5);
                }
                else
                {
                    int adjust = (int)r.Read(3) * 4;
                    // one more than the difference, four bits each
                    cb = cb + (0x21000122u >> adjust & 15) - 1 & 31;
                    cr = cr + (0x00012221u >> adjust & 15) - 1 & 31;
                }
            }
            averages[i] = (byte)average;
            u[i] = (byte)cb;
            v[i] = (byte)cr;
            int at = 2 * (row * stride + column);
            BinaryPrimitives.WriteUInt16LittleEndian(luma.Slice(at, 2), (ushort)pixels);
            BinaryPrimitives.WriteUInt16LittleEndian(luma.Slice(at + stride, 2), (ushort)(pixels >> 16));
            if (++column == stride / 2) (column, row) = (0, row + 1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Clip(Vector128<short> v)
        {
            v = Vector128.Max(Vector128.Min(v, Vector128.Create((short)63)), Vector128<short>.Zero);
            return Vector128.Narrow(v, v).AsUInt32().ToScalar();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Copy(ReadOnlySpan<byte> src, Span<byte> dst, int o, int n)
        {
            if (n > 8) src.Slice(o, n).CopyTo(dst[o..]);
            else
            {
                src = src.Slice(o, n);
                dst = dst.Slice(o, n);
                for (int i = 0; i < src.Length && i < dst.Length; i++) dst[i] = src[i];
            }
        }
    }

    private static void ShowLuma(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        for (; src.Length >= 32; src = src[32..], dst = dst[32..]) (Vector256.Create(src).AsUInt16() << 2).AsByte().CopyTo(dst);
        for (int i = 0; i < src.Length; i++) dst[i] = (byte)(src[i] << 2);
    }

    private static void ShowChroma(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        Vector128<byte> low = Vector128.Create(ChromaValues[..16]), high = Vector128.Create(ChromaValues[16..]), split = Vector128.Create((byte)16);
        for (; src.Length >= 16; src = src[16..], dst = dst[16..])
        {
            var v = Vector128.Create(src);
            (Vector128.Shuffle(low, v) | Vector128.Shuffle(high, v - split)).CopyTo(dst);
        }
        for (int i = 0; i < src.Length; i++) dst[i] = ChromaValues[src[i] & 31];
    }

    private static ReadOnlySpan<byte> ChromaValues =>
    [
        20, 28, 36, 44, 52, 60, 68, 76, 84, 92, 100, 106, 112, 116, 120, 124,
        128, 132, 136, 140, 144, 150, 156, 164, 172, 180, 188, 196, 204, 212, 220, 228,
    ];

    /// <summary>The differences of the four pixels from their average, 16 bits each: by the signs in 6 bits and the size in 2 bits.</summary>
    private static readonly ulong[] s_patterns = BuildPatterns();

    private static ulong[] BuildPatterns()
    {
        ReadOnlySpan<sbyte> signs =
        [
            0, 0, 0, 0, -1, 1, 0, 0, 1, -1, 0, 0, -1, 0, 1, 0, -1, 1, 1, 0, 0, -1, 1, 0, 1, -1, 1, 0, -1, -1, 1, 0,
            1, 0, -1, 0, 0, 1, -1, 0, 1, 1, -1, 0, -1, 1, -1, 0, 1, -1, -1, 0, -1, 0, 0, 1, -1, 1, 0, 1, 0, -1, 0, 1,
            0, 0, 0, 0, 1, -1, 0, 1, -1, -1, 0, 1, -1, 0, 1, 1, -1, 1, 1, 1, 0, -1, 1, 1, 1, -1, 1, 1, -1, -1, 1, 1,
            0, 0, -1, 1, 1, 0, -1, 1, -1, 0, -1, 1, 0, 1, -1, 1, 1, 1, -1, 1, -1, 1, -1, 1, 0, -1, -1, 1, 1, -1, -1, 1,
            0, 0, 0, 0, -1, -1, -1, 1, 1, 0, 0, -1, 0, 1, 0, -1, 1, 1, 0, -1, -1, 1, 0, -1, 1, -1, 0, -1, 0, 0, 1, -1,
            1, 0, 1, -1, -1, 0, 1, -1, 0, 1, 1, -1, 1, 1, 1, -1, -1, 1, 1, -1, 0, -1, 1, -1, 1, -1, 1, -1, -1, -1, 1, -1,
            0, 0, 0, 0, 1, 0, -1, -1, 0, 1, -1, -1, 1, 1, -1, -1, -1, 1, -1, -1, 1, -1, -1, -1,
        ];
        ReadOnlySpan<int> sizes = [2, 4, 10, 20];
        var patterns = new ulong[256];
        for (int size = 0; size < 4; size++)
            for (int i = 0; i < signs.Length; i++) patterns[size << 6 | i >> 2] |= (ulong)(ushort)(signs[i] * sizes[size]) << 16 * (i & 3);
        return patterns;
    }
}
