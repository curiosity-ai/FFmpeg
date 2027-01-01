// Port of the simple studio profile of libavcodec/mpeg4videodec.c, with the 32-bit version of libavcodec/simple_idct_template.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Mpeg4;

/// <summary>The simple studio profile: intra pictures of 10 bits in 4:2:2 or 4:4:4, whose macroblocks are DCT or lossless DPCM.</summary>
internal sealed partial class Mpeg4Decoder
{
    private const uint SliceStartCode = 0x1B7;
    private const int StudioBits = 10, StudioMin = -(1 << 16), StudioMax = (1 << 16) - 1, StudioVlcBits = 9;

    private static readonly Vlc StudioDcLuma = StudioVlc(StudioDcLumaTable), StudioDcChroma = StudioVlc(StudioDcChromaTable);
    private static readonly Vlc[] StudioAc = [.. Enumerable.Range(0, 12).Select(static i => StudioVlc(StudioIntraTable.Slice(48 * i, 48)))];

    private static Vlc StudioVlc(ReadOnlySpan<sbyte> pairs)
    {
        Span<sbyte> len = stackalloc sbyte[pairs.Length / 2];
        Span<int> symbols = stackalloc int[len.Length];
        for (int i = 0; i < len.Length; i++) (symbols[i], len[i]) = (pairs[2 * i], pairs[2 * i + 1]);
        return Vlc.FromLengths(StudioVlcBits, len, symbols);
    }

    /// <summary>Additional code length and next table of each group.</summary>
    private static ReadOnlySpan<byte> StudioState => [0, 0, 0, 1, 1, 1, 2, 1, 3, 1, 4, 1, 5, 1, 1, 2, 2, 2, 3, 2, 4, 2, 5, 2, 6, 2, 1, 3, 2, 4, 3, 5, 4, 6, 5, 7, 6, 8, 7, 9, 8, 10, 0, 11];

    private static ReadOnlySpan<sbyte> StudioDcLumaTable =>
    [
        2, 4, 10, 4, 3, 4, 1, 5, 0, 6, 11, 7, 12, 8, 13, 9, 14, 10, 15, 11, 16, 12, 17, 13, 18, 13, 7, 3, 6, 3, 8, 3, 5, 3, 9, 3,
        4, 3,
    ];

    private static ReadOnlySpan<sbyte> StudioDcChromaTable =>
    [
        0, 4, 8, 4, 1, 4, 9, 5, 10, 6, 11, 7, 12, 8, 13, 9, 14, 10, 15, 11, 16, 12, 17, 13, 18, 13, 5, 3, 4, 3, 6, 3, 3, 3, 7, 3,
        2, 3,
    ];

    private static ReadOnlySpan<sbyte> StudioIntraTable =>
    [
        0, -6, 21, 13, 6, 13, 5, 12, 4, 11, 20, 10, 3, 9, 12, 8, 11, 7, 10, 7, 2, 7, 19, 6, 18, 6, 9, 6, 8, 5, 17, 4, 7, 4, 1, 4,
        0, 4, 16, 3, 15, 3, 14, 3, 13, 2, 0, 0, 0, -6, 21, 8, 20, 8, 19, 7, 18, 5, 17, 4, 16, 3, 15, 2, 14, 1, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, -6, 0, -15, 20, 15, 19, 14, 6, 14, 5, 14,
        21, 13, 18, 13, 17, 11, 12, 10, 4, 9, 16, 8, 3, 7, 15, 6, 11, 6, 2, 5, 1, 5, 10, 4, 9, 4, 14, 3, 8, 3, 7, 3, 0, 3, 13, 2,
        0, -6, 20, 13, 12, 13, 6, 13, 5, 13, 21, 12, 19, 12, 18, 10, 4, 9, 11, 8, 17, 7, 16, 6, 3, 6, 15, 5, 10, 5, 2, 5, 0, 5, 9, 4,
        8, 4, 1, 4, 7, 3, 14, 2, 13, 2, 0, 0, 0, -6, 0, -15, 12, 15, 6, 14, 21, 13, 20, 13, 5, 13, 19, 11, 11, 10, 4, 9, 18, 8, 10, 7,
        3, 7, 0, 7, 17, 6, 16, 6, 9, 6, 2, 5, 8, 4, 1, 4, 15, 3, 7, 3, 14, 2, 13, 2, 0, -6, 0, -15, 20, 15, 12, 14, 11, 13, 6, 13,
        5, 13, 21, 12, 4, 12, 19, 11, 10, 11, 3, 10, 0, 10, 9, 8, 18, 7, 8, 7, 2, 7, 17, 6, 7, 5, 1, 5, 16, 3, 15, 2, 14, 2, 13, 2,
        0, -6, 0, -15, 12, 15, 11, 14, 6, 14, 5, 14, 21, 12, 20, 12, 10, 12, 4, 11, 0, 11, 9, 10, 3, 10, 19, 8, 8, 8, 2, 8, 18, 6, 7, 6,
        1, 4, 17, 3, 14, 3, 13, 3, 16, 2, 15, 2, 0, -6, 12, 12, 6, 12, 21, 11, 11, 11, 5, 11, 20, 10, 10, 10, 9, 9, 0, 9, 8, 8, 2, 8,
        19, 7, 7, 7, 4, 7, 3, 7, 18, 5, 1, 5, 14, 4, 13, 4, 17, 2, 16, 2, 15, 2, 0, 0, 0, -6, 12, 13, 6, 13, 21, 12, 11, 12, 5, 12,
        20, 11, 3, 11, 10, 10, 9, 10, 2, 10, 0, 10, 8, 9, 7, 8, 4, 8, 19, 6, 1, 6, 13, 4, 18, 3, 15, 3, 14, 3, 17, 2, 16, 2, 0, 0,
        0, -6, 12, 12, 11, 12, 6, 12, 0, 12, 21, 10, 10, 10, 5, 10, 20, 8, 9, 8, 2, 8, 8, 7, 7, 7, 4, 6, 3, 6, 1, 6, 13, 5, 19, 4,
        14, 4, 16, 3, 15, 3, 18, 2, 17, 2, 0, 0, 0, -6, 12, 13, 6, 13, 5, 13, 0, 13, 4, 11, 11, 10, 21, 9, 10, 9, 9, 9, 8, 8, 2, 8,
        7, 7, 1, 7, 20, 6, 14, 5, 13, 5, 15, 4, 3, 4, 17, 3, 16, 3, 19, 2, 18, 2, 0, 0, 0, -6, 6, 11, 5, 11, 12, 10, 11, 10, 0, 10,
        21, 9, 10, 9, 4, 9, 3, 9, 9, 8, 8, 6, 2, 6, 7, 5, 1, 5, 18, 4, 17, 4, 16, 4, 15, 4, 19, 3, 14, 3, 13, 3, 20, 2, 0, 0,
    ];

    private readonly int[] _studioDc = new int[3];
    private int[] _studioBlock = [];
    private ushort[] _studioPcm = [];
    /// <summary>Quantiser matrices and scan for a transposed block: the transform starts with the rows.</summary>
    private readonly int[] _studioLuma = new int[64], _studioChroma = new int[64];
    private readonly byte[] _studioScan = new byte[64];

    protected override bool Studio => _h.Studio;
    protected override PixelFormat PictureFormat => !_h.Studio ? PixelFormat.Yuv420p : _h.Rgb ? PixelFormat.Gbrp10le : _h.ChromaFormat == 2 ? PixelFormat.Yuv422p10le : PixelFormat.Yuv444p10le;

    private static int Transposed(int i) => i >> 3 | (i & 7) << 3;

    private int StudioHeader(int ret)
    {
        var h = _h;
        if (h.StudioBits != 0) Par.BitsPerRawSample = h.StudioBits;
        if (ret != 0 || h.PictType == PictureType.None) return ret;
        PictType = h.PictType;
        if (h.ResetDc) ResetStudioDc();
        for (int i = 0; i < 64; i++)
        {
            (_studioLuma[i], _studioChroma[i]) = (h.StudioLuma[Transposed(i)], h.StudioChroma[Transposed(i)]);
            _studioScan[i] = (byte)Transposed(h.AlternateScan ? (byte)Mpeg4Tables.AltVerticalScan[i] : Mpeg12Data.ZigZag[i]);
        }
        return 0;
    }

    private void ResetStudioDc() => Array.Fill(_studioDc, 1 << (StudioBits + _h.DctPrecision + _h.IntraDcPrecision - 1));

    private int StudioQScale(ref BitReader gb)
    {
        int q = (int)gb.Read(5);
        return _h.QScaleType ? Mpeg12Data.NonLinearQscale[q] : q << 1;
    }

    /// <summary>The part of ff_h263_decode_frame that decodes slices.</summary>
    protected override int DecodeStudio(ref BitReader gb)
    {
        if (_studioBlock.Length == 0) (_studioBlock, _studioPcm) = (new int[12 * 64], new ushort[3 * 256]);
        MbX = MbY = 0;
        int ret = StudioSlice(ref gb);
        while (MbY < MbHeight)
        {
            gb.AlignToByte();
            while (gb.BitsLeft >= 32 && gb.Peek(32) != SliceStartCode) gb.Skip(8);
            if (gb.BitsLeft < 32) break;
            if (StudioSlice(ref gb) < 0) ret = -1;
        }
        return ret;
    }

    private int StudioSlice(ref BitReader gb)
    {
        if (gb.BitsLeft < 32 || gb.Read(32) != SliceStartCode) return -1;
        int num = (int)gb.Read(BitOperations.Log2((uint)MbNum) + 1);
        if (num >= MbNum) return -1;
        (MbX, MbY) = (num % MbWidth, num / MbWidth);
        QScale = StudioQScale(ref gb);
        if (gb.ReadBit())
        {
            gb.Skip(1 + 1 + 6);
            while (gb.ReadBit()) gb.Skip(8);
        }
        ResetStudioDc();
        for (; MbY < MbHeight; MbY++, MbX = 0)
            for (; MbX < MbWidth; MbX++)
            {
                int ret = StudioMb(ref gb);
                if (ret == SliceError)
                {
                    if ((Detect & ErrorDetection.IgnoreErrors) != 0 && gb.BitsLeft > 0) continue;
                    return -1;
                }
                if (ret != SliceEnd) continue;
                if (++MbX >= MbWidth) (MbX, MbY) = (0, MbY + 1);
                return 0;
            }
        return gb.BitsLeft >= 0 ? 0 : -1;
    }

    private int StudioMb(ref BitReader gb)
    {
        var p = CurPic!;
        int shift = _h.ChromaFormat == 3 ? 0 : 1;
        if (gb.ReadBit())
        {
            if (!gb.ReadBit())
            {
                gb.Skip(1);
                QScale = StudioQScale(ref gb);
            }
            int count = shift == 0 ? 12 : 8;
            for (int n = 0; n < count; n++)
                if (!StudioBlock(ref gb, n)) return SliceError;
            for (int n = 0; n < count; n++)
            {
                int c = n < 4 ? 0 : (n & 1) + 1, x = n < 4 ? n & 1 : n >> 3, y = n < 4 ? n >> 1 : n >> 1 & 1;
                var (buf, at) = p.Plane(c);
                int stride = c == 0 ? LineSize : UvLineSize;
                at += (16 * MbY + 8 * y) * stride + 2 * ((MbX * 16 >> (c == 0 ? 0 : shift)) + 8 * x);
                StudioIdct(_studioBlock.AsSpan(64 * n, 64), buf.AsSpan(at), stride);
            }
        }
        else
        {
            gb.Skip(1);
            bool up = gb.ReadBit();
            for (int c = 0; c < 3; c++)
                if (!StudioDpcm(ref gb, c, 16 >> (c == 0 ? 0 : shift))) return SliceError;
            for (int c = 0; c < 3; c++)
            {
                int w = 16 >> (c == 0 ? 0 : shift);
                var (buf, at) = p.Plane(c);
                int stride = c == 0 ? LineSize : UvLineSize;
                at += 16 * MbY * stride + 2 * MbX * w;
                for (int y = 0; y < 16; y++)
                {
                    var src = _studioPcm.AsSpan(256 * c + y * w, w);
                    if (up) src.Reverse();
                    var dst = buf.AsSpan(at + (up ? 15 - y : y) * stride, 2 * w);
                    for (int x = 0; x < src.Length; x++) System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(dst[(2 * x)..], src[x]);
                }
            }
        }
        int left = gb.BitsLeft;
        if (left >= 24 && gb.Peek(23) == 0)
        {
            Mpeg4Header.NextStudioCode(ref gb);
            return SliceEnd;
        }
        return left == 0 || left is > 0 and < 8 && gb.Peek(left) == 0 ? SliceEnd : SliceOk;
    }

    /// <summary>get_xbits: a value without a sign bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int XBits(ref BitReader gb, int n)
    {
        int v = (int)gb.Read(n);
        return v >> (n - 1) != 0 ? v : v - (1 << n) + 1;
    }

    /// <summary>After an error the next macroblock starts where C stopped, which matters with <c>-err_detect ignore_err</c>.</summary>
    private static bool Fail(ref BitReader reader, in BitReader gb)
    {
        reader = gb;
        return false;
    }

    private bool StudioBlock(ref BitReader reader, int n)
    {
        var h = _h;
        var gb = reader;
        int cc = n < 4 ? 0 : (n & 1) + 1;
        var block = _studioBlock.AsSpan(64 * n, 64);
        ReadOnlySpan<int> matrix = (cc == 0 ? _studioLuma : _studioChroma).AsSpan(0, 64);
        ReadOnlySpan<byte> scan = _studioScan.AsSpan(0, 64);
        block.Clear();
        int size = gb.ReadVlc(cc == 0 || h.Rgb ? StudioDcLuma : StudioDcChroma);
        if (size < 0) return Fail(ref reader, gb);
        if (size != 0)
        {
            int diff = XBits(ref gb, size);
            if (size > 8 && !gb.ReadBit()) return Fail(ref reader, gb);
            _studioDc[cc] += diff;
        }
        int dc = _studioDc[cc] * (8 >> h.IntraDcPrecision);
        if (!h.MpegQuant) dc *= 8 >> h.DctPrecision;
        block[0] = Math.Clamp(dc, StudioMin, StudioMax);
        int mismatch = 1 ^ block[0], idx = 1, scale = QScale << (3 - h.DctPrecision), escape = StudioBits + h.DctPrecision + 4;
        var tables = StudioAc;
        var vlc = tables[0];
        while (true)
        {
            int group = gb.ReadVlc(vlc);
            if ((uint)group > 21) return Fail(ref reader, gb);
            if (group == 0) break;
            int len = StudioState[2 * group], level;
            vlc = tables[StudioState[2 * group + 1]];
            if (group <= 6)
            {
                idx += (1 << len) + (len != 0 ? (int)gb.Read(len) : 0);
                if (idx > 63 && gb.BitsLeft < 0) return Fail(ref reader, gb);
                continue;
            }
            if (group <= 12)
            {
                int code = (int)gb.Read(len);
                idx += (1 << (len - 1)) + (code >> 1);
                level = (code & 1) != 0 ? 1 : -1;
            }
            else if (group <= 20) level = XBits(ref gb, len);
            else level = (int)(gb.Read(escape) << (32 - escape)) >> (32 - escape);
            if ((uint)idx > 63) return Fail(ref reader, gb);
            int j = scan[idx++] & 63;
            level = Math.Clamp(level * matrix[j] * scale / 16, StudioMin, StudioMax);
            block[j] = level;
            mismatch ^= level;
        }
        block[63] ^= mismatch & 1;
        reader = gb;
        return true;
    }

    private bool StudioDpcm(ref BitReader reader, int n, int w)
    {
        var gb = reader;
        int mean = (int)gb.Read(StudioBits);
        if (mean == 0) return Fail(ref reader, gb);
        _studioDc[n] = mean * (1 << (_h.DctPrecision + _h.IntraDcPrecision));
        int rice = (int)gb.Read(4);
        if (rice is 0 or > 11 and not 15) return Fail(ref reader, gb);
        if (rice == 15) rice = 0;
        var d = _studioPcm.AsSpan(256 * n, 16 * w);
        ReadOnlySpan<ushort> above = [];
        for (int y = 0; y < 16; y++)
        {
            const int Half = 1 << (StudioBits - 1);
            int output = Half, top = Half;
            var row = d.Slice(y * w, w);
            for (int x = 0; x < row.Length; x++)
            {
                int left = output, topLeft = top;
                uint bits = gb.Peek(12);
                int prefix = BitOperations.LeadingZeroCount(bits << 20 | 1u << 19), residual;
                gb.Skip(Math.Min(prefix + 1, 12));
                if (prefix == 12) return Fail(ref reader, gb);
                if (prefix == 11) residual = (int)gb.Read(StudioBits);
                else residual = (prefix << rice) + (rice != 0 ? (int)gb.Read(rice) : 0);
                residual = (residual & 1) != 0 ? -residual >> 1 : residual >> 1;
                if (x < above.Length) top = above[x];
                int min = Math.Min(left, top), max = Math.Max(left, top), p = Math.Min(Math.Max(left + top - topLeft, min), max);
                int p2 = (Math.Min(min, topLeft) + Math.Max(max, topLeft)) >> 1;
                if (p2 == p) p2 = mean;
                if (p2 > p) residual = -residual;
                row[x] = (ushort)(output = (residual + p) & ((1 << StudioBits) - 1));
            }
            above = row;
        }
        reader = gb;
        return true;
    }

    // ---------------------------------------------------------------- transform

    /// <summary>ff_simple_idct_put_int32_10bit; the coefficients are transposed.</summary>
    private static void StudioIdct(ReadOnlySpan<int> block, Span<byte> dst, int stride)
    {
        Span<int> t = stackalloc int[64], u = stackalloc int[64];
        block = block[..64];
        StudioPass(block, t, 1 << 12, 13);
        for (int i = 0; i < 64; i++) u[i] = t[i >> 3 | (i & 7) << 3];
        // the rounding term of the columns: W4 * ((1 << 20) / W4)
        StudioPass(u, t, 16384 * ((1 << 20) / 16384), 21);
        for (int y = 0; y < 8; y++)
        {
            var v = Vector256.Min(Vector256.Max(Vector256.Create((ReadOnlySpan<int>)t.Slice(8 * y, 8)), Vector256<int>.Zero), Vector256.Create((1 << StudioBits) - 1));
            Vector128.Narrow(v.GetLower(), v.GetUpper()).AsByte().CopyTo(dst.Slice(y * stride, 16));
        }
    }

    private static void StudioPass(ReadOnlySpan<int> s, Span<int> d, int round, int shift)
    {
        const int W1 = 22725, W2 = 21407, W3 = 19265, W4 = 16384, W5 = 12873, W6 = 8867, W7 = 4520;
        Vector256<int> r1 = Vector256.Create(s.Slice(8, 8)), r2 = Vector256.Create(s.Slice(16, 8)), r3 = Vector256.Create(s.Slice(24, 8)),
            r5 = Vector256.Create(s.Slice(40, 8)), r6 = Vector256.Create(s.Slice(48, 8)), r7 = Vector256.Create(s.Slice(56, 8));
        var c0 = Vector256.Create(s[..8]) * W4 + Vector256.Create(round);
        var c4 = Vector256.Create(s.Slice(32, 8)) * W4;
        var a0 = c0 + c4 + r2 * W2 + r6 * W6;
        var a3 = c0 + c4 - r2 * W2 - r6 * W6;
        var a1 = c0 - c4 + r2 * W6 - r6 * W2;
        var a2 = c0 - c4 - r2 * W6 + r6 * W2;
        var b0 = r1 * W1 + r3 * W3 + r5 * W5 + r7 * W7;
        var b1 = r1 * W3 - r3 * W7 - r5 * W1 - r7 * W5;
        var b2 = r1 * W5 - r3 * W1 + r5 * W7 + r7 * W3;
        var b3 = r1 * W7 - r3 * W5 + r5 * W3 - r7 * W1;
        ((a0 + b0) >> shift).CopyTo(d[..8]);
        ((a1 + b1) >> shift).CopyTo(d.Slice(8, 8));
        ((a2 + b2) >> shift).CopyTo(d.Slice(16, 8));
        ((a3 + b3) >> shift).CopyTo(d.Slice(24, 8));
        ((a3 - b3) >> shift).CopyTo(d.Slice(32, 8));
        ((a2 - b2) >> shift).CopyTo(d.Slice(40, 8));
        ((a1 - b1) >> shift).CopyTo(d.Slice(48, 8));
        ((a0 - b0) >> shift).CopyTo(d.Slice(56, 8));
    }
}
