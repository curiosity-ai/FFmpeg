// Port of libavcodec/cavsdsp.c and the intra prediction of cavs.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using FFmpeg.Codec.CPort;
using FFmpeg.Codec.Dsp;
using FFmpeg.Codec.H264;

namespace FFmpeg.Codec.Cavs;

internal static class CavsDsp
{
    // ---- in-loop deblocking filter

    /// <summary>The thresholds of an edge.</summary>
    internal readonly record struct Limits(int Alpha, int Beta, int Tc);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Near(Vector128<short> a, Vector128<short> b, Vector128<short> limit) => Vector128.LessThan(Vector128.Abs(a - b), limit);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Clip8(Vector128<short> v) => Vector128.Min(Vector128.Max(v, Vector128<short>.Zero), Vector128.Create((short)255));

    /// <summary>Eight samples across an edge; false when nothing changes. Strong filter: tc &lt; 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Filter(Vector128<short> p2, ref Vector128<short> p1, ref Vector128<short> p0, ref Vector128<short> q0, ref Vector128<short> q1,
        Vector128<short> q2, Vector128<short> mask, int alpha, int beta, int tc, bool luma)
    {
        var b = Vector128.Create((short)beta);
        var m = mask & Near(p0, q0, Vector128.Create((short)alpha)) & Near(p1, p0, b) & Near(q1, q0, b);
        if (m == Vector128<short>.Zero) return false;
        Vector128<short> ap = Near(p2, p0, b), aq = Near(q2, q0, b), np1 = p1, nq1 = q1, np0, nq0;
        if (tc < 0)
        {
            var s = p0 + q0 + Vector128.Create((short)2);
            var small = Near(p0, q0, Vector128.Create((short)((alpha >> 2) + 2)));
            ap &= small;
            aq &= small;
            Vector128<short> p = p1 + p1 + s >> 2, q = q1 + q1 + s >> 2;
            np0 = Vector128.ConditionalSelect(ap, p1 + p0 + s >> 2, p);
            nq0 = Vector128.ConditionalSelect(aq, q1 + q0 + s >> 2, q);
            if (luma)
            {
                np1 = Vector128.ConditionalSelect(ap, p, p1);
                nq1 = Vector128.ConditionalSelect(aq, q, q1);
            }
        }
        else
        {
            Vector128<short> hi = Vector128.Create((short)tc), lo = -hi, four = Vector128.Create((short)4), three = Vector128.Create((short)3);
            var d = Vector128.Min(Vector128.Max((q0 - p0) * three + p1 - q1 + four >> 3, lo), hi);
            np0 = Clip8(p0 + d);
            nq0 = Clip8(q0 - d);
            if (luma)
            {
                d = Vector128.Min(Vector128.Max((np0 - p1) * three + p2 - nq0 + four >> 3, lo), hi);
                np1 = Vector128.ConditionalSelect(ap, Clip8(p1 + d), p1);
                d = Vector128.Min(Vector128.Max((q1 - nq0) * three + np0 - q2 + four >> 3, lo), hi);
                nq1 = Vector128.ConditionalSelect(aq, Clip8(q1 - d), q1);
            }
        }
        p1 = Vector128.ConditionalSelect(m, np1, p1);
        p0 = Vector128.ConditionalSelect(m, np0, p0);
        q0 = Vector128.ConditionalSelect(m, nq0, q0);
        q1 = Vector128.ConditionalSelect(m, nq1, q1);
        return true;
    }

    private static void EdgeV(HPtr<byte> d, int stride, Vector128<short> mask, int alpha, int beta, int tc, bool luma)
    {
        byte[] a = d.A!;
        int o = d.O - 4;
        var r0 = Simd.Widen8(Simd.Load8(a, o));
        var r1 = Simd.Widen8(Simd.Load8(a, o + stride));
        var r2 = Simd.Widen8(Simd.Load8(a, o + 2 * stride));
        var r3 = Simd.Widen8(Simd.Load8(a, o + 3 * stride));
        var r4 = Simd.Widen8(Simd.Load8(a, o + 4 * stride));
        var r5 = Simd.Widen8(Simd.Load8(a, o + 5 * stride));
        var r6 = Simd.Widen8(Simd.Load8(a, o + 6 * stride));
        var r7 = Simd.Widen8(Simd.Load8(a, o + 7 * stride));
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        if (!Filter(r1, ref r2, ref r3, ref r4, ref r5, r6, mask, alpha, beta, tc, luma)) return;
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Simd.Store8(a, o, Simd.PackUs(r0, r0));
        Simd.Store8(a, o + stride, Simd.PackUs(r1, r1));
        Simd.Store8(a, o + 2 * stride, Simd.PackUs(r2, r2));
        Simd.Store8(a, o + 3 * stride, Simd.PackUs(r3, r3));
        Simd.Store8(a, o + 4 * stride, Simd.PackUs(r4, r4));
        Simd.Store8(a, o + 5 * stride, Simd.PackUs(r5, r5));
        Simd.Store8(a, o + 6 * stride, Simd.PackUs(r6, r6));
        Simd.Store8(a, o + 7 * stride, Simd.PackUs(r7, r7));
    }

    private static void EdgeH(HPtr<byte> d, int stride, Vector128<short> mask, int alpha, int beta, int tc, bool luma)
    {
        byte[] a = d.A!;
        int o = d.O;
        Vector128<short> p2 = Simd.Widen8(Simd.Load8(a, o - 3 * stride)), p1 = Simd.Widen8(Simd.Load8(a, o - 2 * stride)), p0 = Simd.Widen8(Simd.Load8(a, o - stride));
        Vector128<short> q0 = Simd.Widen8(Simd.Load8(a, o)), q1 = Simd.Widen8(Simd.Load8(a, o + stride)), q2 = Simd.Widen8(Simd.Load8(a, o + 2 * stride));
        if (!Filter(p2, ref p1, ref p0, ref q0, ref q1, q2, mask, alpha, beta, tc, luma)) return;
        Simd.Store8(a, o - 2 * stride, Simd.PackUs(p1, p1));
        Simd.Store8(a, o - stride, Simd.PackUs(p0, p0));
        Simd.Store8(a, o, Simd.PackUs(q0, q0));
        Simd.Store8(a, o + stride, Simd.PackUs(q1, q1));
    }

    public static void CavsFilterLv(HPtr<byte> d, int stride, Limits limits, int bs1, int bs2)
    {
        int tc = limits.Tc;
        if (bs1 == 2) (tc, bs2) = (-1, 1);
        if (bs1 != 0) EdgeV(d, stride, Vector128<short>.AllBitsSet, limits.Alpha, limits.Beta, tc, true);
        if (bs2 != 0) EdgeV(d + 8 * stride, stride, Vector128<short>.AllBitsSet, limits.Alpha, limits.Beta, tc, true);
    }

    public static void CavsFilterLh(HPtr<byte> d, int stride, Limits limits, int bs1, int bs2)
    {
        int tc = limits.Tc;
        if (bs1 == 2) (tc, bs2) = (-1, 1);
        if (bs1 != 0) EdgeH(d, stride, Vector128<short>.AllBitsSet, limits.Alpha, limits.Beta, tc, true);
        if (bs2 != 0) EdgeH(d + 8, stride, Vector128<short>.AllBitsSet, limits.Alpha, limits.Beta, tc, true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Mask(int bs1, int bs2) => Vector128.Create(bs1 != 0 ? -1L : 0, bs2 != 0 ? -1L : 0).AsInt16();

    public static void CavsFilterCv(HPtr<byte> d, int stride, Limits limits, int bs1, int bs2)
    {
        int tc = limits.Tc;
        if (bs1 == 2) (tc, bs2) = (-1, 1);
        if ((bs1 | bs2) != 0) EdgeV(d, stride, Mask(bs1, bs2), limits.Alpha, limits.Beta, tc, false);
    }

    public static void CavsFilterCh(HPtr<byte> d, int stride, Limits limits, int bs1, int bs2)
    {
        int tc = limits.Tc;
        if (bs1 == 2) (tc, bs2) = (-1, 1);
        if ((bs1 | bs2) != 0) EdgeH(d, stride, Mask(bs1, bs2), limits.Alpha, limits.Beta, tc, false);
    }

    // ---- inverse transform

    [InlineArray(8)]
    private struct Rows
    {
        private Vector128<short> _e;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Wide(Vector128<short> v)
    {
        var (lo, hi) = Vector128.Widen(v);
        return Vector256.Create(lo, hi);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass(ref Rows r, int rnd, int shift)
    {
        Vector256<int> s1 = Wide(r[1]), s3 = Wide(r[3]), s5 = Wide(r[5]), s7 = Wide(r[7]);
        Vector256<int> a0 = s1 + s1 + s1 - (s7 + s7), a1 = s3 + s3 + s3 + s5 + s5, a2 = s3 + s3 - (s5 + s5 + s5), a3 = s1 + s1 + s7 + s7 + s7;
        Vector256<int> b4 = (a0 + a1 + a3 << 1) + a1, b5 = (a0 - a1 + a2 << 1) + a0, b6 = (a3 - a2 - a1 << 1) + a3, b7 = (a0 - a2 - a3 << 1) - a2;
        Vector256<int> s0 = Wide(r[0]), s2 = Wide(r[2]), s4 = Wide(r[4]), s6 = Wide(r[6]);
        var ten = Vector256.Create(10);
        Vector256<int> a7 = (s2 << 2) - s6 * ten, a6 = (s6 << 2) + s2 * ten;
        Vector256<int> a5 = (s0 - s4 << 3) + Vector256.Create(rnd), a4 = (s0 + s4 << 3) + Vector256.Create(rnd);
        Vector256<int> b0 = a4 + a6, b1 = a5 + a7, b2 = a5 - a7, b3 = a4 - a6;
        r[0] = Out(b0 + b4, shift);
        r[1] = Out(b1 + b5, shift);
        r[2] = Out(b2 + b6, shift);
        r[3] = Out(b3 + b7, shift);
        r[4] = Out(b3 - b7, shift);
        r[5] = Out(b2 - b6, shift);
        r[6] = Out(b1 - b5, shift);
        r[7] = Out(b0 - b4, shift);
    }

    /// <summary>First pass (shift 3): clip to 16 bit, then shift; a clip before the second shift does not change the result.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Out(Vector256<int> v, int shift) => Simd.PackSs(v.GetLower(), v.GetUpper()) >> shift;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Rows r) => Simd.Transpose8(ref r[0], ref r[1], ref r[2], ref r[3], ref r[4], ref r[5], ref r[6], ref r[7]);

    /// <param name="size">Upper limit of the sum of the absolute values of the coefficients.</param>
    public static void CavsIdct8Add(HPtr<byte> dst, Span<short> block, int stride, long size)
    {
        // no output of a pass exceeds 16 bits then: its largest factor is 10, and the first pass divides by 8
        if (size <= 2600) Idct16(dst.Span(7 * stride + 8), block, stride);
        else Idct32(dst, block, stride);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass16(ref Vector128<short> r0, ref Vector128<short> r1, ref Vector128<short> r2, ref Vector128<short> r3,
        ref Vector128<short> r4, ref Vector128<short> r5, ref Vector128<short> r6, ref Vector128<short> r7, short rnd, int shift)
    {
        Vector128<short> a0 = r1 + r1 + r1 - (r7 + r7), a1 = r3 + r3 + r3 + r5 + r5, a2 = r3 + r3 - (r5 + r5 + r5), a3 = r1 + r1 + r7 + r7 + r7;
        Vector128<short> b4 = a0 + a1 + a3, b5 = a0 - a1 + a2, b6 = a3 - a2 - a1, b7 = a0 - a2 - a3;
        b4 = b4 + b4 + a1;
        b5 = b5 + b5 + a0;
        b6 = b6 + b6 + a3;
        b7 = b7 + b7 - a2;
        Vector128<short> d2 = r2 + r2, d6 = r6 + r6, c = Vector128.Create(rnd);
        Vector128<short> a7 = d2 + d2 - (d6 << 2) - d6, a6 = d6 + d6 + (d2 << 2) + d2;
        Vector128<short> a5 = (r0 - r4 << 3) + c, a4 = (r0 + r4 << 3) + c;
        Vector128<short> b0 = a4 + a6, b1 = a5 + a7, b2 = a5 - a7, b3 = a4 - a6;
        r0 = b0 + b4 >> shift;
        r1 = b1 + b5 >> shift;
        r2 = b2 + b6 >> shift;
        r3 = b3 + b7 >> shift;
        r4 = b3 - b7 >> shift;
        r5 = b2 - b6 >> shift;
        r6 = b1 - b5 >> shift;
        r7 = b0 - b4 >> shift;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Idct16(Span<byte> d, ReadOnlySpan<short> b, int stride)
    {
        b = b[..64];
        Vector128<short> r0 = Vector128.Create(b), r1 = Vector128.Create(b[8..]), r2 = Vector128.Create(b[16..]), r3 = Vector128.Create(b[24..]);
        Vector128<short> r4 = Vector128.Create(b[32..]), r5 = Vector128.Create(b[40..]), r6 = Vector128.Create(b[48..]), r7 = Vector128.Create(b[56..]);
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Pass16(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7, 4, 3);
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Pass16(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7, 64, 7);
        AddRow(d, r0);
        AddRow(d = d[stride..], r1);
        AddRow(d = d[stride..], r2);
        AddRow(d = d[stride..], r3);
        AddRow(d = d[stride..], r4);
        AddRow(d = d[stride..], r5);
        AddRow(d = d[stride..], r6);
        AddRow(d[stride..], r7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddRow(Span<byte> d, Vector128<short> v)
    {
        v += Simd.Widen8(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(d)).AsByte());
        BinaryPrimitives.WriteUInt64LittleEndian(d, Simd.PackUs(v, v).AsUInt64().ToScalar());
    }

    private static void Idct32(HPtr<byte> dst, Span<short> b, int stride)
    {
        Rows r = default;
        for (int i = 0; i < 8; i++) r[i] = Vector128.Create(b.Slice(i * 8, 8));
        Transpose(ref r);
        Pass(ref r, 4, 3);
        Transpose(ref r);
        Pass(ref r, 64, 7);
        byte[] a = dst.A!;
        for (int i = 0, o = dst.O; i < 8; i++, o += stride)
        {
            var v = Vector128.AddSaturate(Simd.Widen8(Simd.Load8(a, o)), r[i]);
            Simd.Store8(a, o, Simd.PackUs(v, v));
        }
    }

    // ---- motion compensation

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(byte[] d, int o, Vector128<short> v, bool avg)
    {
        var p = Simd.PackUs(v, v);
        Simd.Store8(d, o, avg ? Simd.Average(Simd.Load8(d, o), p) : p);
    }

    /// <summary>-a + 5b + 5c - d.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Half(Vector128<short> a, Vector128<short> b, Vector128<short> c, Vector128<short> d) => (b + c) * Vector128.Create((short)5) - (a + d);

    /// <summary>-1 -2 96 42 -7 with a bias of -16384, rounded, shifted by 7.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Quarter(Vector128<short> a, Vector128<short> b, Vector128<short> c, Vector128<short> d, Vector128<short> e)
    {
        var v = c * Vector128.Create((short)96) + d * Vector128.Create((short)42) - a - b - b - e * Vector128.Create((short)7) + Vector128.Create((short)(64 - 16384));
        return (v >> 7) + Vector128.Create((short)128);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> L(byte[] s, int i) => Simd.Widen8(Simd.Load8(s, i));

    /// <summary>One dimensional filters, step 1 (horizontal) or the stride (vertical); q: 1 half, 0 quarter to the left, 2 to the right.</summary>
    private static void One(byte[] d, int o, byte[] s, int i, int stride, int step, int q, bool avg)
    {
        if (q == 1)
        {
            var four = Vector128.Create((short)4);
            for (int y = 0; y < 8; y++, i += stride, o += stride)
                Put(d, o, Half(L(s, i - step), L(s, i), L(s, i + step), L(s, i + 2 * step)) + four >> 3, avg);
            return;
        }
        if (q == 2) (i, step) = (i + step, -step);
        for (int y = 0; y < 8; y++, i += stride, o += stride)
            Put(d, o, Quarter(L(s, i - 2 * step), L(s, i - step), L(s, i), L(s, i + step), L(s, i + 2 * step)), avg);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> L16(byte[] s, int i) => Simd.Widen16(Simd.Load16(s, i));

    /// <summary>The same for 16x16 samples.</summary>
    private static void One16(byte[] d, int o, byte[] s, int i, int stride, int step, int q, bool avg)
    {
        if (q == 2) (i, step) = (i + step, -step);
        for (int y = 0; y < 16; y++, i += stride, o += stride)
        {
            Vector256<short> b = L16(s, i - step), c = L16(s, i), e = L16(s, i + step), f = L16(s, i + 2 * step), v;
            if (q == 1) v = (c + e) * Vector256.Create((short)5) - b - f + Vector256.Create((short)4) >> 3;
            else
            {
                v = c * Vector256.Create((short)96) + e * Vector256.Create((short)42) - L16(s, i - 2 * step) - b - b - f * Vector256.Create((short)7);
                v = (v + Vector256.Create((short)(64 - 16384)) >> 7) + Vector256.Create((short)128);
            }
            var p = Simd.PackUs(v);
            Simd.Store16(d, o, avg ? Simd.Average(Simd.Load16(d, o), p) : p);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    [InlineArray(13)]
    private struct Tmp
    {
        private Vector128<short> _e;
    }

    /// <summary>The sum of c0 a + c1 b + c2 c + c3 d + c4 e + bias, shifted and saturated to 16 bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Sum(Vector128<short> a, Vector128<short> b, Vector128<short> c, Vector128<short> d, Vector128<short> e, int shift)
    {
        Vector128<short> k0 = Vector128.Create(-1, -2, -1, -2, -1, -2, -1, -2), k1 = Vector128.Create((short)96, 42, 96, 42, 96, 42, 96, 42);
        Vector128<short> k2 = Vector128.Create((short)-7, 1, -7, 1, -7, 1, -7, 1), one = Vector128.Create((short)512);
        var lo = Simd.MulAddPairs(Simd.ZipLow(a, b), k0) + Simd.MulAddPairs(Simd.ZipLow(c, d), k1) + Simd.MulAddPairs(Simd.ZipLow(e, one), k2);
        var hi = Simd.MulAddPairs(Simd.ZipHigh(a, b), k0) + Simd.MulAddPairs(Simd.ZipHigh(c, d), k1) + Simd.MulAddPairs(Simd.ZipHigh(e, one), k2);
        return Simd.PackSs(lo >> shift, hi >> shift);
    }

    private static void HalfHalf(byte[] d, int o, byte[] s, int i, int stride, bool avg)
    {
        Tmp t = default;
        i -= stride;
        for (int y = 0; y < 11; y++, i += stride) t[y] = Half(L(s, i - 1), L(s, i), L(s, i + 1), L(s, i + 2));
        var rnd = Vector128.Create((short)32);
        for (int y = 0; y < 8; y++, o += stride) Put(d, o, Half(t[y], t[y + 1], t[y + 2], t[y + 3]) + rnd >> 6, avg);
    }

    /// <summary>The half/half position averaged with the full sample at src2.</summary>
    private static void Diagonal(byte[] d, int o, byte[] s, int i, int j, int stride, bool avg)
    {
        Tmp t = default;
        i -= stride;
        for (int y = 0; y < 11; y++, i += stride) t[y] = Half(L(s, i - 1), L(s, i), L(s, i + 1), L(s, i + 2));
        Vector128<short> k0 = Vector128.Create(-1, 5, -1, 5, -1, 5, -1, 5), k1 = Vector128.Create(5, -1, 5, -1, 5, -1, 5, -1), k2 = Vector128.Create((short)64), one = Vector128.Create((short)1);
        for (int y = 0; y < 8; y++, o += stride, j += stride)
        {
            Vector128<short> a = t[y], b = t[y + 1], c = t[y + 2], e = t[y + 3], f = L(s, j);
            var lo = Simd.MulAddPairs(Simd.ZipLow(a, b), k0) + Simd.MulAddPairs(Simd.ZipLow(c, e), k1) + Simd.MulAddPairs(Simd.ZipLow(f, one), k2);
            var hi = Simd.MulAddPairs(Simd.ZipHigh(a, b), k0) + Simd.MulAddPairs(Simd.ZipHigh(c, e), k1) + Simd.MulAddPairs(Simd.ZipHigh(f, one), k2);
            Put(d, o, Simd.PackSs(lo >> 7, hi >> 7), avg);
        }
    }

    /// <summary>Half horizontally, a quarter vertically.</summary>
    private static void HalfQuarter(byte[] d, int o, byte[] s, int i, int stride, bool right, bool avg)
    {
        Tmp t = default;
        i -= 2 * stride;
        for (int y = 0; y < 13; y++, i += stride) t[y] = Half(L(s, i - 1), L(s, i), L(s, i + 1), L(s, i + 2));
        for (int y = 0; y < 8; y++, o += stride)
            Put(d, o, right ? Sum(t[y + 5], t[y + 4], t[y + 3], t[y + 2], t[y + 1], 10) : Sum(t[y], t[y + 1], t[y + 2], t[y + 3], t[y + 4], 10), avg);
    }

    /// <summary>
    /// A quarter horizontally, half vertically. C filters horizontally first; without rounding in between the order does not matter,
    /// and this way the intermediate fits 16 bit.
    /// </summary>
    private static void QuarterHalf(byte[] d, int o, byte[] s, int i, int stride, bool right, bool avg)
    {
        int step = right ? -1 : 1;
        if (right) i++;
        for (int y = 0; y < 8; y++, i += stride, o += stride)
        {
            Put(d, o, Sum(V(s, i - 2 * step, stride), V(s, i - step, stride), V(s, i, stride), V(s, i + step, stride), V(s, i + 2 * step, stride), 10), avg);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> V(byte[] s, int i, int stride) => Half(L(s, i - stride), L(s, i), L(s, i + stride), L(s, i + 2 * stride));

    /// <summary>put/avg_cavs_qpel_pixels_tab: size 0 is 16x16, 1 is 8x8; dxy is mx + 4 my in quarter samples.</summary>
    public static void Mc(int size, bool avg, int dxy, HPtr<byte> dst, HPtr<byte> src, int stride)
    {
        byte[] d = dst.A!, s = src.A!;
        if (dxy == 0)
        {
            if (size == 0) Full16(dst.Span(15 * stride + 16), src.Span(15 * stride + 16), stride, avg);
            else Full8(dst.Span(7 * stride + 8), src.Span(7 * stride + 8), stride, avg);
        }
        else if (size != 0) Mc8(d, dst.O, s, src.O, stride, dxy, avg);
        else if (dxy < 4) One16(d, dst.O, s, src.O, stride, 1, dxy - 1, avg);
        else if ((dxy & 3) == 0) One16(d, dst.O, s, src.O, stride, stride, (dxy >> 2) - 1, avg);
        else
            for (int n = 0; n < 4; n++)
            {
                int k = (n & 1) * 8 + (n >> 1) * 8 * stride;
                Mc8(d, dst.O + k, s, src.O + k, stride, dxy, avg);
            }
    }

    private static void Full16(Span<byte> d, ReadOnlySpan<byte> s, int stride, bool avg)
    {
        for (int y = 16; ; d = d[stride..], s = s[stride..])
        {
            var v = Vector128.Create(s);
            if (avg) v = Simd.Average(Vector128.Create((ReadOnlySpan<byte>)d), v);
            v.CopyTo(d);
            if (--y == 0) return;
        }
    }

    private static void Full8(Span<byte> d, ReadOnlySpan<byte> s, int stride, bool avg)
    {
        if (!avg)
        {
            for (int y = 8; ; d = d[stride..], s = s[stride..])
            {
                BinaryPrimitives.WriteUInt64LittleEndian(d, BinaryPrimitives.ReadUInt64LittleEndian(s));
                if (--y == 0) return;
            }
        }
        for (int y = 8; ; d = d[stride..], s = s[stride..])
        {
            var v = Simd.Average(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s)).AsByte(), Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(d)).AsByte());
            BinaryPrimitives.WriteUInt64LittleEndian(d, v.AsUInt64().ToScalar());
            if (--y == 0) return;
        }
    }

    private static void Mc8(byte[] d, int o, byte[] s, int i, int stride, int dxy, bool avg)
    {
        switch (dxy)
        {
            case 1 or 2 or 3: One(d, o, s, i, stride, 1, dxy == 1 ? 0 : dxy == 2 ? 1 : 2, avg); break;
            case 4 or 8 or 12: One(d, o, s, i, stride, stride, dxy == 4 ? 0 : dxy == 8 ? 1 : 2, avg); break;
            case 5: Diagonal(d, o, s, i, i, stride, avg); break;
            case 7: Diagonal(d, o, s, i, i + 1, stride, avg); break;
            case 13: Diagonal(d, o, s, i, i + stride, stride, avg); break;
            case 15: Diagonal(d, o, s, i, i + stride + 1, stride, avg); break;
            case 6: HalfQuarter(d, o, s, i, stride, false, avg); break;
            case 14: HalfQuarter(d, o, s, i, stride, true, avg); break;
            case 9: QuarterHalf(d, o, s, i, stride, false, avg); break;
            case 11: QuarterHalf(d, o, s, i, stride, true, avg); break;
            default: HalfHalf(d, o, s, i, stride, avg); break;
        }
    }

    /// <summary>The same block of both chroma planes: 8x8 samples for size 0, 4x4 for size 1; x and y are eighths of a sample.</summary>
    public static void ChromaMc(int size, bool avg, HPtr<byte> cb, HPtr<byte> cr, HPtr<byte> srcCb, HPtr<byte> srcCr, int stride, int x, int y)
    {
        int n = 8 >> size, len = (n - 1) * stride + n, right = x != 0 ? 1 : 0, down = y != 0 ? stride : 0;
        Span<byte> db = cb.Span(len), dr = cr.Span(len);
        ReadOnlySpan<byte> sb = srcCb.Span(len + right + down), sr = srcCr.Span(len + right + down);
        if (avg) H264Qpel.ChromaPair<H264Qpel.AvgOp>(db, dr, stride, sb, sr, stride, n, n, x, y);
        else H264Qpel.ChromaPair<H264Qpel.Put>(db, dr, stride, sb, sr, stride, n, n, x, y);
    }

    // ---- intra prediction; top[0], left[0] is the corner

    public static void PredLuma(int mode, HPtr<byte> d, Ptr<byte> top, HPtr<byte> left, int stride)
    {
        switch (mode)
        {
            case Cavs.INTRA_L_VERT: Vert(d, top, stride); break;
            case Cavs.INTRA_L_HORIZ: Horiz(d, left, stride); break;
            case Cavs.INTRA_L_LP: LowPass(d, top, left, stride); break;
            case Cavs.INTRA_L_DOWN_LEFT: DownLeft(d, top, left, stride); break;
            case Cavs.INTRA_L_DOWN_RIGHT: DownRight(d, top, left, stride); break;
            case Cavs.INTRA_L_LP_LEFT: LowPassLeft(d, left, stride); break;
            case Cavs.INTRA_L_LP_TOP: LowPassTop(d, top, stride); break;
            default: Dc128(d, stride); break;
        }
    }

    public static void PredChroma(int mode, HPtr<byte> d, HPtr<byte> top, HPtr<byte> left, int stride)
    {
        switch (mode)
        {
            case Cavs.INTRA_C_LP: LowPass(d, top, left, stride); break;
            case Cavs.INTRA_C_HORIZ: Horiz(d, left, stride); break;
            case Cavs.INTRA_C_VERT: Vert(d, top, stride); break;
            case Cavs.INTRA_C_PLANE: Plane(d, top, left, stride); break;
            case Cavs.INTRA_C_LP_LEFT: LowPassLeft(d, left, stride); break;
            case Cavs.INTRA_C_LP_TOP: LowPassTop(d, top, stride); break;
            default: Dc128(d, stride); break;
        }
    }

    private static void Vert(HPtr<byte> d, Ptr<byte> top, int stride)
    {
        var t = top.Span(9)[1..];
        for (int y = 0; y < 8; y++) t.CopyTo((d + y * stride).Span(8));
    }

    private static void Horiz(HPtr<byte> d, HPtr<byte> left, int stride)
    {
        for (int y = 0; y < 8; y++) (d + y * stride).Span(8).Fill(left[y + 1]);
    }

    private static void Dc128(HPtr<byte> d, int stride)
    {
        for (int y = 0; y < 8; y++) (d + y * stride).Span(8).Fill(128);
    }

    private static void Plane(HPtr<byte> d, HPtr<byte> top, HPtr<byte> left, int stride)
    {
        int ih = 0, iv = 0;
        for (int x = 0; x < 4; x++)
        {
            ih += (x + 1) * (top[5 + x] - top[3 - x]);
            iv += (x + 1) * (left[5 + x] - left[3 - x]);
        }
        int ia = top[8] + left[8] << 4;
        ih = 17 * ih + 16 >> 5;
        iv = 17 * iv + 16 >> 5;
        for (int y = 0; y < 8; y++)
        {
            var row = (d + y * stride).Span(8);
            for (int x = 0; x < row.Length; x++) row[x] = (byte)Math.Clamp(ia + (x - 3) * ih + (y - 3) * iv + 16 >> 5, 0, 255);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Lp(ReadOnlySpan<byte> a, int i) => a[i - 1] + 2 * a[i] + a[i + 1] + 2 >> 2;

    private static void LowPass(HPtr<byte> d, Ptr<byte> top, HPtr<byte> left, int stride)
    {
        Span<int> h = stackalloc int[8];
        ReadOnlySpan<byte> t = top.Span(10), l = left.Span(10);
        for (int x = 0; x < 8; x++) h[x] = Lp(t, x + 1);
        for (int y = 0; y < 8; y++)
        {
            var row = (d + y * stride).Span(8);
            int v = Lp(l, y + 1);
            for (int x = 0; x < row.Length; x++) row[x] = (byte)(h[x] + v >> 1);
        }
    }

    private static void DownLeft(HPtr<byte> d, Ptr<byte> top, HPtr<byte> left, int stride)
    {
        Span<byte> v = stackalloc byte[15];
        ReadOnlySpan<byte> t = top.Span(18), l = left.Span(18);
        for (int i = 0; i < v.Length; i++) v[i] = (byte)(Lp(t, i + 2) + Lp(l, i + 2) >> 1);
        for (int y = 0; y < 8; y++) v.Slice(y, 8).CopyTo((d + y * stride).Span(8));
    }

    private static void DownRight(HPtr<byte> d, Ptr<byte> top, HPtr<byte> left, int stride)
    {
        Span<byte> v = stackalloc byte[15];
        ReadOnlySpan<byte> t = top.Span(9), l = left.Span(9);
        for (int i = 1; i < 8; i++) (v[7 + i], v[7 - i]) = ((byte)Lp(t, i), (byte)Lp(l, i));
        v[7] = (byte)(l[1] + 2 * t[0] + t[1] + 2 >> 2);
        for (int y = 0; y < 8; y++) v.Slice(7 - y, 8).CopyTo((d + y * stride).Span(8));
    }

    private static void LowPassLeft(HPtr<byte> d, HPtr<byte> left, int stride)
    {
        ReadOnlySpan<byte> l = left.Span(10);
        for (int y = 0; y < 8; y++) (d + y * stride).Span(8).Fill((byte)Lp(l, y + 1));
    }

    private static void LowPassTop(HPtr<byte> d, Ptr<byte> top, int stride)
    {
        Span<byte> v = stackalloc byte[8];
        ReadOnlySpan<byte> t = top.Span(10);
        for (int x = 0; x < v.Length; x++) v[x] = (byte)Lp(t, x + 1);
        for (int y = 0; y < 8; y++) v.CopyTo((d + y * stride).Span(8));
    }
}
