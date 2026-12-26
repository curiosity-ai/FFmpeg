// Port of the functions for more than 8 bits of libvpx vpx_dsp/{sad,variance}.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.LibVpx;

/// <summary>Differences of blocks with samples of 10 and 12 bits. Offsets and strides count samples.</summary>
internal static partial class VpxDsp
{
    /// <summary>16 samples: a part of one row, two rows of 8, or four of 4.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Sixteen<W>(ReadOnlySpan<byte> a, int i, int stride) where W : struct, ISamples
    {
        if (W.Count >= 16) return Load32(a, 2 * i).AsInt16();
        if (W.Count == 8) return Vector256.Create(Load16(a, 2 * i), Load16(a, 2 * (i + stride))).AsInt16();
        return Vector256.Create(Vector128.Create(Load8(a, 2 * i), Load8(a, 2 * (i + stride))), Vector128.Create(Load8(a, 2 * (i + 2 * stride)), Load8(a, 2 * (i + 3 * stride)))).AsInt16();
    }

    private interface ISamples { static abstract int Count { get; } }
    private readonly struct Samples4 : ISamples { public static int Count => 4; }
    private readonly struct Samples8 : ISamples { public static int Count => 8; }
    private readonly struct Samples16 : ISamples { public static int Count => 16; }
    private readonly struct Samples32 : ISamples { public static int Count => 32; }
    private readonly struct Samples64 : ISamples { public static int Count => 64; }

    /// <summary>The sums of absolute differences from four blocks; stops when all of them have reached <paramref name="limit"/>.</summary>
    public static Vector128<int> HighSad4(byte[] a, int ao, int asx, byte[] b, Vector128<int> at, int bs, int w, int h, int limit) => w switch
    {
        64 => Wide ? HighSad4Wide<Samples64>(a, ao, asx, b, at, bs, h, limit) : HighSad4Columns<Samples64>(a, ao, asx, b, at, bs, h, limit),
        32 => Wide ? HighSad4Wide<Samples32>(a, ao, asx, b, at, bs, h, limit) : HighSad4Columns<Samples32>(a, ao, asx, b, at, bs, h, limit),
        16 => HighSad4<Samples16>(a, ao, asx, b, at, bs, h, limit),
        8 => HighSad4<Samples8>(a, ao, asx, b, at, bs, h, limit),
        _ => h < 4 ? Vector128.Create(HighSad(a, ao, asx, b, at[0], bs, w, h), HighSad(a, ao, asx, b, at[1], bs, w, h), HighSad(a, ao, asx, b, at[2], bs, w, h), HighSad(a, ao, asx, b, at[3], bs, w, h))
            : HighSad4<Samples4>(a, ao, asx, b, at, bs, h, limit),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<int> Pairs(Vector512<ushort> v) => (v.AsUInt32() & Vector512.Create(0xFFFFu)).AsInt32() + (v.AsUInt32() >>> 16).AsInt32();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Pairs(Vector256<ushort> v) => (v.AsUInt32() & Vector256.Create(0xFFFFu)).AsInt32() + (v.AsUInt32() >>> 16).AsInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ushort> Distance(Vector512<short> a, Vector512<short> b) => Vector512.Abs(a - b).AsUInt16();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Distance(Vector256<short> a, Vector256<short> b) => Vector256.Abs(a - b).AsUInt16();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<int> HighSad4<W>(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, Vector128<int> at, int bs, int h, int limit) where W : struct, ISamples
    {
        int b0 = at[0], b1 = at[1], b2 = at[2], b3 = at[3];
        // rows per step, and steps until 16 values of up to 12 bits have been added in each element
        int rows = W.Count == 4 ? 4 : W.Count == 8 ? 2 : 1, steps = W.Count == 16 ? 8 : W.Count == 8 ? 4 : 1;
        Vector256<int> s0 = default, s1 = default, s2 = default, s3 = default;
        while (true)
        {
            Vector256<ushort> t0 = default, t1 = default, t2 = default, t3 = default;
            for (int n = steps; n > 0; n--)
            {
                var s = Sixteen<W>(a, ao, asx);
                t0 += Distance(s, Sixteen<W>(b, b0, bs));
                t1 += Distance(s, Sixteen<W>(b, b1, bs));
                t2 += Distance(s, Sixteen<W>(b, b2, bs));
                t3 += Distance(s, Sixteen<W>(b, b3, bs));
                ao += rows * asx;
                b0 += rows * bs;
                b1 += rows * bs;
                b2 += rows * bs;
                b3 += rows * bs;
                if ((h -= rows) <= 0) break;
            }
            s0 += Pairs(t0);
            s1 += Pairs(t1);
            s2 += Pairs(t2);
            s3 += Pairs(t3);
            if (h > 0 && (h & 7) != 0) continue;
            var r = RowSums(s0.GetLower() + s0.GetUpper(), s1.GetLower() + s1.GetUpper(), s2.GetLower() + s2.GetUpper(), s3.GetLower() + s3.GetUpper());
            if (h <= 0 || Vector128.GreaterThanOrEqualAll(r, Vector128.Create(limit))) return r;
        }
    }

    /// <summary>The same for blocks of 32 and 64 columns.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<int> HighSad4Wide<W>(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, Vector128<int> at, int bs, int h, int limit) where W : struct, ISamples
    {
        int b0 = at[0], b1 = at[1], b2 = at[2], b3 = at[3], steps = W.Count == 64 ? 4 : 8;
        Vector512<int> z0 = default, z1 = default, z2 = default, z3 = default;
        while (true)
        {
            Vector512<ushort> t0 = default, t1 = default, t2 = default, t3 = default;
            for (int n = steps; n > 0; n--)
            {
                var s = Load64(a, 2 * ao).AsInt16();
                t0 += Distance(s, Load64(b, 2 * b0).AsInt16());
                t1 += Distance(s, Load64(b, 2 * b1).AsInt16());
                t2 += Distance(s, Load64(b, 2 * b2).AsInt16());
                t3 += Distance(s, Load64(b, 2 * b3).AsInt16());
                if (W.Count == 64)
                {
                    s = Load64(a, 2 * ao + 64).AsInt16();
                    t0 += Distance(s, Load64(b, 2 * b0 + 64).AsInt16());
                    t1 += Distance(s, Load64(b, 2 * b1 + 64).AsInt16());
                    t2 += Distance(s, Load64(b, 2 * b2 + 64).AsInt16());
                    t3 += Distance(s, Load64(b, 2 * b3 + 64).AsInt16());
                }
                ao += asx;
                b0 += bs;
                b1 += bs;
                b2 += bs;
                b3 += bs;
            }
            z0 += Pairs(t0);
            z1 += Pairs(t1);
            z2 += Pairs(t2);
            z3 += Pairs(t3);
            if ((h -= steps) > 0 && (h & 7) != 0) continue;
            var r = RowSums(Fold(z0), Fold(z1), Fold(z2), Fold(z3));
            if (h <= 0 || Vector128.GreaterThanOrEqualAll(r, Vector128.Create(limit))) return r;
        }
    }

    /// <summary>The same with vectors of half the size, 16 columns at a time.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<int> HighSad4Columns<W>(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, Vector128<int> at, int bs, int h, int limit) where W : struct, ISamples
    {
        int b0 = 2 * at[0], b1 = 2 * at[1], b2 = 2 * at[2], b3 = 2 * at[3];
        (ao, asx, bs) = (2 * ao, 2 * asx, 2 * bs);
        Vector256<int> s0 = default, s1 = default, s2 = default, s3 = default;
        while (true)
        {
            Vector256<ushort> t0 = default, t1 = default, t2 = default, t3 = default;
            // four rows of 64 or eight of 32 samples can be added in 16 bits
            for (int n = W.Count == 64 ? 4 : 8; n > 0; n--)
            {
                for (int x = 0; x < 2 * W.Count; x += 32)
                {
                    var s = Load32(a, ao + x).AsInt16();
                    t0 += Distance(s, Load32(b, b0 + x).AsInt16());
                    t1 += Distance(s, Load32(b, b1 + x).AsInt16());
                    t2 += Distance(s, Load32(b, b2 + x).AsInt16());
                    t3 += Distance(s, Load32(b, b3 + x).AsInt16());
                }
                ao += asx;
                b0 += bs;
                b1 += bs;
                b2 += bs;
                b3 += bs;
            }
            s0 += Pairs(t0);
            s1 += Pairs(t1);
            s2 += Pairs(t2);
            s3 += Pairs(t3);
            h -= W.Count == 64 ? 4 : 8;
            if (h > 0 && (h & 7) != 0) continue;
            var r = RowSums(s0.GetLower() + s0.GetUpper(), s1.GetLower() + s1.GetUpper(), s2.GetLower() + s2.GetUpper(), s3.GetLower() + s3.GetUpper());
            if (h <= 0 || Vector128.GreaterThanOrEqualAll(r, Vector128.Create(limit))) return r;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Fold(Vector512<int> v)
    {
        var h = v.GetLower() + v.GetUpper();
        return h.GetLower() + h.GetUpper();
    }

    public static int HighSad(byte[] a, int ao, int asx, byte[] b, int bo, int bs, int w, int h) => w switch
    {
        64 => HighSad<Samples64>(a, ao, asx, b, bo, bs, h),
        32 => HighSad<Samples32>(a, ao, asx, b, bo, bs, h),
        16 => HighSad<Samples16>(a, ao, asx, b, bo, bs, h),
        8 => HighSad<Samples8>(a, ao, asx, b, bo, bs, h),
        _ when h >= 4 => HighSad<Samples4>(a, ao, asx, b, bo, bs, h),
        _ => TwoRows(a, ao, asx, b, bo, bs),
    };

    /// <summary>Every second row of a block of 4x4.</summary>
    private static int TwoRows(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, int bo, int bs)
    {
        Vector128<short> s = Vector128.Create(Load8(a, 2 * ao), Load8(a, 2 * (ao + asx))).AsInt16(), r = Vector128.Create(Load8(b, 2 * bo), Load8(b, 2 * (bo + bs))).AsInt16();
        return Vector128.Sum(Vector128.Abs(s - r));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int HighSad<W>(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, int bo, int bs, int h) where W : struct, ISamples
    {
        int rows = W.Count == 4 ? 4 : W.Count == 8 ? 2 : 1, count = 0;
        if (W.Count >= 32 && Wide)
        {
            Vector512<int> z = default;
            do
            {
                var t = Distance(Load64(a, 2 * ao).AsInt16(), Load64(b, 2 * bo).AsInt16());
                if (W.Count == 64) t += Distance(Load64(a, 2 * ao + 64).AsInt16(), Load64(b, 2 * bo + 64).AsInt16());
                z += Pairs(t);
                ao += asx;
                bo += bs;
            }
            while (--h > 0);
            return Vector512.Sum(z);
        }
        Vector256<int> sum = default;
        Vector256<ushort> part = default;
        while (true)
        {
            part += Distance(Sixteen<W>(a, ao, asx), Sixteen<W>(b, bo, bs));
            for (int x = 16; W.Count > 16 && x < W.Count; x += 16) part += Distance(Sixteen<W>(a, ao + x, asx), Sixteen<W>(b, bo + x, bs));
            h -= rows;
            if ((++count & 3) == 0 || h <= 0)
            {
                sum += Pairs(part);
                part = default;
                if (h <= 0) return Vector256.Sum(sum);
            }
            ao += rows * asx;
            bo += rows * bs;
        }
    }

    /// <summary>
    /// The sums of the variance functions, before the rounding to 8 bits: of <paramref name="r"/> and the block between the samples of <paramref name="src"/>, in eighths,
    /// averaged with <paramref name="second"/> unless that is null.
    /// </summary>
    public static void HighVariance(byte[] src, int s, int ss, int fx, int fy, byte[] r, int ro, int rs, int w, int h, byte[]? second, out ulong squares, out int sum)
    {
        if (fx == 0)
        {
            if (fy == 0) HighVariance<Off, Off>(src, s, ss, 0, 0, r, ro, rs, w, h, second, out squares, out sum);
            else HighVariance<Off, On>(src, s, ss, 0, fy, r, ro, rs, w, h, second, out squares, out sum);
        }
        else if (fy == 0) HighVariance<On, Off>(src, s, ss, fx, 0, r, ro, rs, w, h, second, out squares, out sum);
        else HighVariance<On, On>(src, s, ss, fx, fy, r, ro, rs, w, h, second, out squares, out sum);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HighVariance<X, Y>(byte[] src, int s, int ss, int fx, int fy, byte[] r, int ro, int rs, int w, int h, byte[]? second, out ulong squares, out int sum)
        where X : struct, ISwitch where Y : struct, ISwitch
    {
        if (w >= 32 && Wide) HighVariance<HighLanes32, Vector512<short>, Vector512<int>, X, Y>(src, s, ss, fx, fy, r, ro, rs, w, h, second, out squares, out sum);
        else if (w >= 16) HighVariance<HighLanes16, Vector256<short>, Vector256<int>, X, Y>(src, s, ss, fx, fy, r, ro, rs, w, h, second, out squares, out sum);
        else if (w == 8) HighVariance<HighLanes8, Vector128<short>, Vector128<int>, X, Y>(src, s, ss, fx, fy, r, ro, rs, w, h, second, out squares, out sum);
        else HighVariance<HighLanes4, Vector128<short>, Vector128<int>, X, Y>(src, s, ss, fx, fy, r, ro, rs, w, h, second, out squares, out sum);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void HighVariance<L, S, I, X, Y>(ReadOnlySpan<byte> src, int s, int ss, int fx, int fy, ReadOnlySpan<byte> r, int ro, int rs, int w, int h, ReadOnlySpan<byte> second,
        out ulong squares, out int sum) where L : struct, ILanes<S, I> where S : struct where I : struct where X : struct, ISwitch where Y : struct, ISwitch
    {
        S four = L.All(4), one = L.All(1), f = L.All(fx), g = L.All(fy);
        I total = default, wide = default;
        for (int x = 0; x < w; x += L.Count)
        {
            S above = default, part = default;
            I part2 = default;
            int i = s + x, j = ro + x, k = x;
            if (typeof(Y) == typeof(On))
            {
                above = L.Load(src, i);
                if (typeof(X) == typeof(On)) above = L.Mix(above, L.Load(src, i + 1), f, four);
                i += ss;
            }
            for (int y = 1; ; y++, i += ss, j += rs, k += w)
            {
                S v = L.Load(src, i);
                if (typeof(X) == typeof(On)) v = L.Mix(v, L.Load(src, i + 1), f, four);
                if (typeof(Y) == typeof(On))
                {
                    var below = v;
                    v = L.Mix(above, below, g, four);
                    above = below;
                }
                if (!second.IsEmpty) v = L.Average(v, L.Load(second, k));
                v = L.Subtract(v, L.Load(r, j));
                part = L.Add(part, v);
                part2 = L.Add(part2, L.Madd(v, v));
                if (y == h) break;
                if ((y & 7) != 0) continue;
                total = L.Add(total, L.Madd(part, one));
                wide = L.Widen(wide, part2);
                part = default;
                part2 = default;
            }
            total = L.Add(total, L.Madd(part, one));
            wide = L.Widen(wide, part2);
        }
        squares = L.Total(wide);
        sum = Vector128.Sum(L.Low(total));
    }
}
