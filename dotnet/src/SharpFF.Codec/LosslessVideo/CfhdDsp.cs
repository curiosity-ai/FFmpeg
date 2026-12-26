// Port of libavcodec/cfhddsp.c and libavcodec/x86/cfhddsp.asm (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>Inverse wavelet filters of CineForm. Overflow behaves like the x86 version: 32 bit sums, saturated in the middle of a line.</summary>
internal static class CfhdDsp
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static short Sat(int v) => (short)Math.Clamp(v, short.MinValue, short.MaxValue);

    /// <summary>Two output rows from one row of low coefficients (with its neighbours above and below) and one of high ones.</summary>
    private static void VertRow(ReadOnlySpan<short> prev, ReadOnlySpan<short> cur, ReadOnlySpan<short> next, ReadOnlySpan<short> high, Span<short> o0, Span<short> o1)
    {
        int n = o0.Length, i = 0;
        prev = prev[..n];
        cur = cur[..n];
        next = next[..n];
        high = high[..n];
        o1 = o1[..n];
        var four = Vector256.Create(4);
        for (; i + 16 <= n; i += 16)
        {
            var p = Vector256.Create(prev.Slice(i, 16));
            var q = Vector256.Create(next.Slice(i, 16));
            var c = Vector256.Create(cur.Slice(i, 16));
            var h = Vector256.Create(high.Slice(i, 16));
            Butterfly(Vector256.WidenLower(p) - Vector256.WidenLower(q), Vector256.WidenLower(c), Vector256.WidenLower(h), four, out var a0, out var b0);
            Butterfly(Vector256.WidenUpper(p) - Vector256.WidenUpper(q), Vector256.WidenUpper(c), Vector256.WidenUpper(h), four, out var a1, out var b1);
            Vector256.NarrowWithSaturation(a0, a1).CopyTo(o0.Slice(i, 16));
            Vector256.NarrowWithSaturation(b0, b1).CopyTo(o1.Slice(i, 16));
        }
        for (; i < n; i++)
        {
            int d = prev[i] - next[i];
            o0[i] = Sat((d + 4 >> 3) + cur[i] + high[i] >> 1);
            o1[i] = Sat((4 - d >> 3) + cur[i] - high[i] >> 1);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly(Vector256<int> d, Vector256<int> c, Vector256<int> h, Vector256<int> four, out Vector256<int> a, out Vector256<int> b)
    {
        a = ((d + four >> 3) + c + h) >> 1;
        b = ((four - d >> 3) + c - h) >> 1;
    }

    /// <summary>vert_filter: 2 * height rows. The spans start at the first coefficient.</summary>
    public static void Vert(Span<short> dst, int dstStride, ReadOnlySpan<short> low, int lowStride, ReadOnlySpan<short> high, int highStride, int width, int height)
    {
        ReadOnlySpan<short> l0 = low[..width], l1 = low.Slice(lowStride, width), l2 = low.Slice(2 * lowStride, width);
        Edge(l0, l1, l2, high[..width], dst[..width], dst.Slice(dstStride, width), false);
        for (int i = 1; i < height - 1; i++)
        {
            VertRow(l0, l1, l2, high.Slice(i * highStride, width), dst.Slice(2 * i * dstStride, width), dst.Slice((2 * i + 1) * dstStride, width));
            l0 = l1;
            l1 = l2;
            if (i + 2 < height) l2 = low.Slice((i + 2) * lowStride, width);
        }
        int e = height - 1;
        Edge(low.Slice(e * lowStride, width), low.Slice((e - 1) * lowStride, width), low.Slice((e - 2) * lowStride, width), high.Slice(e * highStride, width),
            dst.Slice(2 * e * dstStride, width), dst.Slice((2 * e + 1) * dstStride, width), true);
    }

    /// <summary>The first (or, mirrored, last) pair of rows: a is the outermost low row.</summary>
    private static void Edge(ReadOnlySpan<short> a, ReadOnlySpan<short> b, ReadOnlySpan<short> c, ReadOnlySpan<short> h, Span<short> o0, Span<short> o1, bool last)
    {
        for (int i = 0; i < o0.Length; i++)
        {
            int outer = 11 * a[i] - 4 * b[i] + c[i] + 4 >> 3, inner = 5 * a[i] + 4 * b[i] - c[i] + 4 >> 3;
            o0[i] = Sat((last ? inner : outer) + h[i] >> 1);
            o1[i] = Sat((last ? outer : inner) - h[i] >> 1);
        }
    }

    /// <summary>One row of horiz_filter; max is 0 or the largest sample value to clip to.</summary>
    public static void HorizRow(Span<short> dst, ReadOnlySpan<short> low, ReadOnlySpan<short> high, int width, int max)
    {
        dst = dst[..(2 * width)];
        low = low[..width];
        high = high[..width];
        int i = 1;
        Vector256<int> four = Vector256.Create(4);
        Vector256<short> lo = Vector256.Create((short)(max != 0 ? 0 : short.MinValue)), hi = Vector256.Create((short)(max != 0 ? max : short.MaxValue));
        for (; i + 16 < width; i += 16)
        {
            var p = Vector256.Create(low.Slice(i - 1, 16));
            var q = Vector256.Create(low.Slice(i + 1, 16));
            var c = Vector256.Create(low.Slice(i, 16));
            var h = Vector256.Create(high.Slice(i, 16));
            Butterfly(Vector256.WidenLower(p) - Vector256.WidenLower(q), Vector256.WidenLower(c), Vector256.WidenLower(h), four, out var a0, out var b0);
            Butterfly(Vector256.WidenUpper(p) - Vector256.WidenUpper(q), Vector256.WidenUpper(c), Vector256.WidenUpper(h), four, out var a1, out var b1);
            // even samples in the low halves, odd ones in the high halves
            var r0 = Vector256.Min(Vector256.Max(Vector256.NarrowWithSaturation(a0, b0), lo), hi);
            var r1 = Vector256.Min(Vector256.Max(Vector256.NarrowWithSaturation(a1, b1), lo), hi);
            Interleave(r0).CopyTo(dst.Slice(2 * i, 16));
            Interleave(r1).CopyTo(dst.Slice(2 * i + 16, 16));
        }
        for (; i < width - 1; i++)
        {
            int d = low[i - 1] - low[i + 1];
            dst[2 * i] = Clip(Sat((d + 4 >> 3) + low[i] + high[i] >> 1), max);
            dst[2 * i + 1] = Clip(Sat((4 - d >> 3) + low[i] - high[i] >> 1), max);
        }
        int e = width - 1;
        dst[0] = Clip((short)((11 * low[0] - 4 * low[1] + low[2] + 4 >> 3) + high[0] >> 1), max);
        dst[1] = Clip((short)((5 * low[0] + 4 * low[1] - low[2] + 4 >> 3) - high[0] >> 1), max);
        dst[2 * e] = Clip((short)((5 * low[e] + 4 * low[e - 1] - low[e - 2] + 4 >> 3) + high[e] >> 1), max);
        dst[2 * e + 1] = Clip((short)((11 * low[e] - 4 * low[e - 1] + low[e - 2] + 4 >> 3) - high[e] >> 1), max);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Interleave(Vector256<short> v) =>
        Vector256.Create(Vector128.Shuffle(Vector128.Create(v.GetLower().AsInt64().GetElement(0), v.GetUpper().AsInt64().GetElement(0)).AsByte(), s_zip).AsInt16(),
            Vector128.Shuffle(Vector128.Create(v.GetLower().AsInt64().GetElement(1), v.GetUpper().AsInt64().GetElement(1)).AsByte(), s_zip).AsInt16());

    private static readonly Vector128<byte> s_zip = Vector128.Create((byte)0, 1, 8, 9, 2, 3, 10, 11, 4, 5, 12, 13, 6, 7, 14, 15);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static short Clip(short v, int max) => max == 0 ? v : (short)Math.Clamp((int)v, 0, max);

    /// <summary>horiz_filter_clip_bayer has no x86 version: 16 bit intermediates as in C. dst receives every sample (the caller spreads them).</summary>
    public static void HorizRowBayer(Span<short> dst, ReadOnlySpan<short> low, ReadOnlySpan<short> high, int width, int max)
    {
        dst = dst[..(2 * width)];
        low = low[..width];
        high = high[..width];
        for (int i = 0; i < width; i++)
        {
            int a, b;
            if (i == 0) (a, b) = (11 * low[0] - 4 * low[1] + low[2] + 4 >> 3, 5 * low[0] + 4 * low[1] - low[2] + 4 >> 3);
            else if (i == width - 1) (a, b) = (5 * low[i] + 4 * low[i - 1] - low[i - 2] + 4 >> 3, 11 * low[i] - 4 * low[i - 1] + low[i - 2] + 4 >> 3);
            else (a, b) = ((short)(low[i - 1] - low[i + 1] + 4 >> 3) + low[i], (short)(low[i + 1] - low[i - 1] + 4 >> 3) + low[i]);
            if (i == 0 || i == width - 1) (a, b) = ((short)a, (short)b);
            dst[2 * i] = Clip((short)(a + high[i] >> 1), max);
            dst[2 * i + 1] = Clip((short)(b - high[i] >> 1), max);
        }
    }

    /// <summary>horiz_filter: height rows of 2 * width samples, the output rows being 2 * dstStride apart.</summary>
    public static void Horiz(Span<short> dst, int dstStride, ReadOnlySpan<short> low, int lowStride, ReadOnlySpan<short> high, int highStride, int width, int height)
    {
        for (int i = 0; i < height; i++) HorizRow(dst[(2 * i * dstStride)..], low[(i * lowStride)..], high[(i * highStride)..], width, 0);
    }

    public static void TimesFour(Span<short> buf, int stride, int width, int height)
    {
        for (int y = 0; y < height; y++)
        {
            var row = buf.Slice(y * stride, width);
            int x = 0;
            for (; x + 16 <= width; x += 16) (Vector256.Create((ReadOnlySpan<short>)row.Slice(x, 16)) << 2).CopyTo(row.Slice(x, 16));
            for (; x < width; x++) row[x] <<= 2;
        }
    }
}
