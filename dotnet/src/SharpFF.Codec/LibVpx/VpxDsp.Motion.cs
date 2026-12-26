// Port of libvpx vpx_dsp/{sad,variance}.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.LibVpx;

/// <summary>The comparisons of the motion searches.</summary>
internal static partial class VpxDsp
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> Load64(ReadOnlySpan<byte> a, int i) => Vector512.Create(a.Slice(i, 64));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Load32(ReadOnlySpan<byte> a, int i) => Vector256.Create(a.Slice(i, 32));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load16(ReadOnlySpan<byte> a, int i) => Vector128.Create(a.Slice(i, 16));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Load8(ReadOnlySpan<byte> a, int i) => BinaryPrimitives.ReadUInt64LittleEndian(a.Slice(i, 8));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Load4(ReadOnlySpan<byte> a, int i) => BinaryPrimitives.ReadUInt32LittleEndian(a.Slice(i, 4));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Rows16(ReadOnlySpan<byte> a, int i, int stride) => Vector256.Create(Load16(a, i), Load16(a, i + stride));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Rows8(ReadOnlySpan<byte> a, int i, int stride) => Vector128.Create(Load8(a, i), Load8(a, i + stride)).AsByte();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Rows4(ReadOnlySpan<byte> a, int i, int stride) =>
        Vector128.Create(Load4(a, i), Load4(a, i + stride), Load4(a, i + 2 * stride), Load4(a, i + 3 * stride)).AsByte();

    /// <summary>The total of each vector, whose sums are in the even elements.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Sums(Vector128<int> a, Vector128<int> b, Vector128<int> c, Vector128<int> d)
    {
        var l = a | (b.AsInt64() << 32).AsInt32();
        var h = c | (d.AsInt64() << 32).AsInt32();
        return Simd.Low64(l, h) + Simd.High64(l, h);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Sums(Vector256<int> a, Vector256<int> b, Vector256<int> c, Vector256<int> d)
    {
        var l = a | (b.AsInt64() << 32).AsInt32();
        var h = c | (d.AsInt64() << 32).AsInt32();
        Vector128<int> l1 = l.GetLower() + l.GetUpper(), h1 = h.GetLower() + h.GetUpper();
        return Simd.Low64(l1, h1) + Simd.High64(l1, h1);
    }

    /// <summary>
    /// vpx_sad*x4d: the differences from four blocks of one picture, whose positions are <paramref name="at"/>. Stops when all of them have reached
    /// <paramref name="limit"/>, which C does not do: the searches ignore such blocks, so the results of these are only "at least the limit".
    /// </summary>
    public static Vector128<int> Sad4(byte[] a, int ao, int asx, byte[] b, Vector128<int> at, int bs, int w, int h, int limit = int.MaxValue) => w switch
    {
        64 => Sad4Of64(a, ao, asx, b, at, bs, h, limit),
        32 => Sad4Of32(a, ao, asx, b, at, bs, h, limit),
        16 => Sad4Of16(a, ao, asx, b, at, bs, h, limit),
        8 => Sad4Of8(a, ao, asx, b, at, bs, h),
        _ => Sad4Of4(a, ao, asx, b, at, bs, h),
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<int> Sad4Of64(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, Vector128<int> at, int bs, int h, int limit)
    {
        int b0 = at[0], b1 = at[1], b2 = at[2], b3 = at[3];
        Vector256<int> s0 = default, s1 = default, s2 = default, s3 = default;
        if (Wide)
        {
            Vector512<int> z0 = default, z1 = default, z2 = default, z3 = default;
            while (true)
            {
                var s = Load64(a, ao);
                z0 += Avx512BW.SumAbsoluteDifferences(s, Load64(b, b0)).AsInt32();
                z1 += Avx512BW.SumAbsoluteDifferences(s, Load64(b, b1)).AsInt32();
                z2 += Avx512BW.SumAbsoluteDifferences(s, Load64(b, b2)).AsInt32();
                z3 += Avx512BW.SumAbsoluteDifferences(s, Load64(b, b3)).AsInt32();
                if ((--h & 7) == 0)
                {
                    var t = Sums(z0.GetLower() + z0.GetUpper(), z1.GetLower() + z1.GetUpper(), z2.GetLower() + z2.GetUpper(), z3.GetLower() + z3.GetUpper());
                    if (h == 0 || Vector128.GreaterThanOrEqualAll(t, Vector128.Create(limit))) return t;
                }
                ao += asx;
                b0 += bs;
                b1 += bs;
                b2 += bs;
                b3 += bs;
            }
        }
        while (true)
        {
            Vector256<byte> l = Load32(a, ao), r = Load32(a, ao + 32);
            s0 += Sad(l, Load32(b, b0)) + Sad(r, Load32(b, b0 + 32));
            s1 += Sad(l, Load32(b, b1)) + Sad(r, Load32(b, b1 + 32));
            s2 += Sad(l, Load32(b, b2)) + Sad(r, Load32(b, b2 + 32));
            s3 += Sad(l, Load32(b, b3)) + Sad(r, Load32(b, b3 + 32));
            if ((--h & 7) == 0)
            {
                var t = Sums(s0, s1, s2, s3);
                if (h == 0 || Vector128.GreaterThanOrEqualAll(t, Vector128.Create(limit))) return t;
            }
            ao += asx;
            b0 += bs;
            b1 += bs;
            b2 += bs;
            b3 += bs;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<int> Sad4Of32(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, Vector128<int> at, int bs, int h, int limit)
    {
        int b0 = at[0], b1 = at[1], b2 = at[2], b3 = at[3];
        Vector256<int> s0 = default, s1 = default, s2 = default, s3 = default;
        while (true)
        {
            var s = Load32(a, ao);
            s0 += Sad(s, Load32(b, b0));
            s1 += Sad(s, Load32(b, b1));
            s2 += Sad(s, Load32(b, b2));
            s3 += Sad(s, Load32(b, b3));
            if ((--h & 7) == 0)
            {
                var t = Sums(s0, s1, s2, s3);
                if (h == 0 || Vector128.GreaterThanOrEqualAll(t, Vector128.Create(limit))) return t;
            }
            ao += asx;
            b0 += bs;
            b1 += bs;
            b2 += bs;
            b3 += bs;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<int> Sad4Of16(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, Vector128<int> at, int bs, int h, int limit)
    {
        int b0 = at[0], b1 = at[1], b2 = at[2], b3 = at[3];
        Vector256<int> s0 = default, s1 = default, s2 = default, s3 = default;
        while (true)
        {
            var s = Rows16(a, ao, asx);
            s0 += Sad(s, Rows16(b, b0, bs));
            s1 += Sad(s, Rows16(b, b1, bs));
            s2 += Sad(s, Rows16(b, b2, bs));
            s3 += Sad(s, Rows16(b, b3, bs));
            h -= 2;
            if ((h & 7) == 0)
            {
                var t = Sums(s0, s1, s2, s3);
                if (h == 0 || Vector128.GreaterThanOrEqualAll(t, Vector128.Create(limit))) return t;
            }
            else if (h < 0) return Sums(s0, s1, s2, s3);
            ao += 2 * asx;
            b0 += 2 * bs;
            b1 += 2 * bs;
            b2 += 2 * bs;
            b3 += 2 * bs;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<int> Sad4Of8(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, Vector128<int> at, int bs, int h)
    {
        int b0 = at[0], b1 = at[1], b2 = at[2], b3 = at[3];
        Vector128<int> s0 = default, s1 = default, s2 = default, s3 = default;
        for (; h > 0; h -= 2)
        {
            var s = Rows8(a, ao, asx);
            s0 += Sad(s, Rows8(b, b0, bs));
            s1 += Sad(s, Rows8(b, b1, bs));
            s2 += Sad(s, Rows8(b, b2, bs));
            s3 += Sad(s, Rows8(b, b3, bs));
            ao += 2 * asx;
            b0 += 2 * bs;
            b1 += 2 * bs;
            b2 += 2 * bs;
            b3 += 2 * bs;
        }
        return Sums(s0, s1, s2, s3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<int> Sad4Of4(byte[] a, int ao, int asx, byte[] b, Vector128<int> at, int bs, int h)
    {
        if ((h & 3) != 0) return Vector128.Create(Sad(a, ao, asx, b, at[0], bs, 4, h), Sad(a, ao, asx, b, at[1], bs, 4, h), Sad(a, ao, asx, b, at[2], bs, 4, h), Sad(a, ao, asx, b, at[3], bs, 4, h));
        int b0 = at[0], b1 = at[1], b2 = at[2], b3 = at[3];
        Vector128<int> s0 = default, s1 = default, s2 = default, s3 = default;
        for (; h > 0; h -= 4)
        {
            var s = Rows4((ReadOnlySpan<byte>)a, ao, asx);
            s0 += Sad(s, Rows4((ReadOnlySpan<byte>)b, b0, bs));
            s1 += Sad(s, Rows4((ReadOnlySpan<byte>)b, b1, bs));
            s2 += Sad(s, Rows4((ReadOnlySpan<byte>)b, b2, bs));
            s3 += Sad(s, Rows4((ReadOnlySpan<byte>)b, b3, bs));
            ao += 4 * asx;
            b0 += 4 * bs;
            b1 += 4 * bs;
            b2 += 4 * bs;
            b3 += 4 * bs;
        }
        return Sums(s0, s1, s2, s3);
    }

    // --- averages ---

    /// <summary>The averages of the four 8x8 blocks of 16x16 samples minus those of others.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Vector128<int> AverageDifferences(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, int bo, int bs)
    {
        Vector256<int> upper = default, lower = default;
        for (int y = 0; y < 8; y++, ao += asx, bo += bs)
        {
            upper += Sad(Vector256.Create(Load16(a, ao), Load16(b, bo)), Vector256<byte>.Zero);
            lower += Sad(Vector256.Create(Load16(a, ao + 8 * asx), Load16(b, bo + 8 * bs)), Vector256<byte>.Zero);
        }
        // the sums are in the lower halves of 64 bit elements: two of a, two of b
        var v = (upper | (lower.AsInt64() << 32).AsInt32()) + Vector256.Create(32) >> 6;
        return Vector128.Shuffle(v.GetLower() - v.GetUpper(), Vector128.Create(0, 2, 1, 3));
    }

    /// <summary>The sum of 16, 32 or 64 samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SumOfRow(ReadOnlySpan<byte> a, int i, int width)
    {
        if (width == 16)
        {
            var one = Sad(Load16(a, i), Vector128<byte>.Zero);
            return one.ToScalar() + one.GetElement(2);
        }
        var s = Sad(Load32(a, i), Vector256<byte>.Zero);
        if (width == 64) s += Sad(Load32(a, i + 32), Vector256<byte>.Zero);
        var h = s.GetLower() + s.GetUpper();
        return h.ToScalar() + h.GetElement(2);
    }

    // --- all eight neighbours of a position ---

    /// <summary>
    /// The differences from the blocks <paramref name="len"/> samples above, below, left and right of <paramref name="at"/> and then diagonally from it, in the order of the
    /// search sites. For blocks of 4 and 8 columns and small distances one load gets the three blocks of a row.
    /// </summary>
    public static bool SadNear(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, int at, int stride, int len, int times, int w, int h, ref Vector256<int> sads)
    {
        if (w == 16 && len <= 8)
        {
            if (len == 8) SadNear16<Samples8>(a, ao, asx, b, at, stride, times, h, ref sads);
            else if (len == 4) SadNear16<Samples4>(a, ao, asx, b, at, stride, times, h, ref sads);
            else if (len == 2) SadNear16<Samples2>(a, ao, asx, b, at, stride, times, h, ref sads);
            else SadNear16<Samples1>(a, ao, asx, b, at, stride, times, h, ref sads);
            return true;
        }
        if (w > 8 || !Avx2.IsSupported || len > 8 || (w == 4 && len == 8)) return false;
        if (len == 8) SadNear<WindowFar>(a, ao, asx, b, at, stride, len, times, w, h, default, ref sads);
        else SadNear<WindowNear>(a, ao, asx, b, at, stride, len, times, w, h, Vector256.Create(WindowOrder.Slice(32 * ((len >> 1) + (w == 4 ? 3 : 0)), 32)), ref sads);
        return true;
    }

    /// <summary>Takes the three blocks of a row out of 16 samples: distance 1, 2 and 4, for 8 and for 4 columns.</summary>
    private static ReadOnlySpan<byte> WindowOrder =>
    [
        0, 1, 2, 3, 4, 5, 6, 7, 1, 2, 3, 4, 5, 6, 7, 8, 2, 3, 4, 5, 6, 7, 8, 9, 2, 3, 4, 5, 6, 7, 8, 9,
        0, 1, 2, 3, 4, 5, 6, 7, 2, 3, 4, 5, 6, 7, 8, 9, 4, 5, 6, 7, 8, 9, 10, 11, 4, 5, 6, 7, 8, 9, 10, 11,
        0, 1, 2, 3, 4, 5, 6, 7, 4, 5, 6, 7, 8, 9, 10, 11, 8, 9, 10, 11, 12, 13, 14, 15, 8, 9, 10, 11, 12, 13, 14, 15,
        0, 1, 2, 3, 255, 255, 255, 255, 1, 2, 3, 4, 255, 255, 255, 255, 2, 3, 4, 5, 255, 255, 255, 255, 2, 3, 4, 5, 255, 255, 255, 255,
        0, 1, 2, 3, 255, 255, 255, 255, 2, 3, 4, 5, 255, 255, 255, 255, 4, 5, 6, 7, 255, 255, 255, 255, 4, 5, 6, 7, 255, 255, 255, 255,
        0, 1, 2, 3, 255, 255, 255, 255, 4, 5, 6, 7, 255, 255, 255, 255, 8, 9, 10, 11, 255, 255, 255, 255, 8, 9, 10, 11, 255, 255, 255, 255,
    ];

    private interface IWindow
    {
        /// <summary>The blocks at the left, in the middle and at the right.</summary>
        static abstract Vector256<byte> Load(ReadOnlySpan<byte> b, int i, Vector256<byte> order);
    }
    private struct WindowNear : IWindow
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<byte> Load(ReadOnlySpan<byte> b, int i, Vector256<byte> order) => Avx2.Shuffle(Vector256.Create(Load16(b, i)), order);
    }
    private struct WindowFar : IWindow
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<byte> Load(ReadOnlySpan<byte> b, int i, Vector256<byte> order) => Load32(b, i);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SadNear<W>(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, int at, int stride, int len, int times, int w, int h, Vector256<byte> order, ref Vector256<int> sads)
        where W : struct, IWindow
    {
        Vector256<int> up = default, mid = default, down = default;
        int u = at - len * stride - len, m = at - len, d = at + len * stride - len, bs = stride * times;
        for (; h > 0; h--, ao += asx, u += bs, m += bs, d += bs)
        {
            var s = Vector256.Create(w == 8 ? Load8(a, ao) : Load4(a, ao)).AsByte();
            up += Avx2.SumAbsoluteDifferences(s, W.Load(b, u, order)).AsInt32();
            mid += Avx2.SumAbsoluteDifferences(s, W.Load(b, m, order)).AsInt32();
            down += Avx2.SumAbsoluteDifferences(s, W.Load(b, d, order)).AsInt32();
        }
        // the sums are 64 bit elements: left, middle, right
        var outer = up | (down.AsInt64() << 32).AsInt32();
        var v = Avx2.Blend(Avx2.PermuteVar8x32(outer, Vector256.Create(2, 3, 0, 0, 0, 4, 1, 5)), Avx2.PermuteVar8x32(mid, Vector256.Create(0, 0, 0, 4, 0, 0, 0, 0)), 0b1100);
        sads = times == 1 ? v : v + v;
    }

    private readonly struct Samples1 : ISamples { public static int Count => 1; }
    private readonly struct Samples2 : ISamples { public static int Count => 2; }

    /// <summary>The same for 16 columns. The distance is a constant so that the three blocks of a row need only one check of the bounds.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SadNear16<L>(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, int at, int stride, int times, int h, ref Vector256<int> sads) where L : struct, ISamples
    {
        Vector128<int> up = default, down = default, left = default, right = default, upLeft = default, upRight = default, downLeft = default, downRight = default;
        int m = at - L.Count, u = m - L.Count * stride, d = m + L.Count * stride, bs = stride * times;
        for (; h > 0; h--, ao += asx, u += bs, m += bs, d += bs)
        {
            var s = Load16(a, ao);
            var row = b.Slice(u, 2 * L.Count + 16);
            upLeft += Sad(s, Vector128.Create(row.Slice(0, 16)));
            up += Sad(s, Vector128.Create(row.Slice(L.Count, 16)));
            upRight += Sad(s, Vector128.Create(row.Slice(2 * L.Count, 16)));
            row = b.Slice(m, 2 * L.Count + 16);
            left += Sad(s, Vector128.Create(row.Slice(0, 16)));
            right += Sad(s, Vector128.Create(row.Slice(2 * L.Count, 16)));
            row = b.Slice(d, 2 * L.Count + 16);
            downLeft += Sad(s, Vector128.Create(row.Slice(0, 16)));
            down += Sad(s, Vector128.Create(row.Slice(L.Count, 16)));
            downRight += Sad(s, Vector128.Create(row.Slice(2 * L.Count, 16)));
        }
        var v = Vector256.Create(RowSums(up, down, left, right), RowSums(upLeft, upRight, downLeft, downRight));
        sads = times == 1 ? v : v + v;
    }

    // --- variance of a bilinear prediction ---

    private interface ISwitch;
    private struct On : ISwitch;
    private struct Off : ISwitch;

    /// <summary>
    /// vpx_sub_pixel_variance and vpx_sub_pixel_avg_variance: sum of the differences and of their squares from a prediction <paramref name="fx"/> and
    /// <paramref name="fy"/> eighths of a sample behind <paramref name="s"/>. Filters and compares in one pass over the rows.
    /// </summary>
    public static void SubpelVariance(byte[] src, int s, int ss, int fx, int fy, byte[] r, int ro, int rs, int w, int h, byte[]? second, out uint sse, out int sum)
    {
        if (second != null)
        {
            if (fy == 0) SubpelRows<On, Off, On>(src, s, ss, fx, 0, r, ro, rs, w, h, second, out sse, out sum);
            else if (fx == 0) SubpelRows<Off, On, On>(src, s, ss, 0, fy, r, ro, rs, w, h, second, out sse, out sum);
            else SubpelRows<On, On, On>(src, s, ss, fx, fy, r, ro, rs, w, h, second, out sse, out sum);
        }
        else if (fy == 0) SubpelRows<On, Off, Off>(src, s, ss, fx, 0, r, ro, rs, w, h, default, out sse, out sum);
        else if (fx == 0) SubpelRows<Off, On, Off>(src, s, ss, 0, fy, r, ro, rs, w, h, default, out sse, out sum);
        else SubpelRows<On, On, Off>(src, s, ss, fx, fy, r, ro, rs, w, h, default, out sse, out sum);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SubpelRows<X, Y, S>(ReadOnlySpan<byte> src, int s, int ss, int fx, int fy, ReadOnlySpan<byte> r, int ro, int rs, int w, int h, ReadOnlySpan<byte> second, out uint sse, out int sum)
        where X : struct, ISwitch where Y : struct, ISwitch where S : struct, ISwitch
    {
        if (w >= 32 && Wide) Subpel32<X, Y, S>(src, s, ss, fx, fy, r, ro, rs, w, h, second, out sse, out sum);
        else if (w >= 16) Subpel16<X, Y, S>(src, s, ss, fx, fy, r, ro, rs, w, h, second, out sse, out sum);
        else Subpel8<X, Y, S>(src, s, ss, fx, fy, r, ro, rs, w, h, second, out sse, out sum);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<short> Filtered32<X>(ReadOnlySpan<byte> s, int i, Vector512<short> f, Vector512<short> four) where X : struct, ISwitch
    {
        var a = Avx512BW.ConvertToVector512Int16(Load32(s, i));
        if (typeof(X) != typeof(On)) return a;
        // (a * (8 - f) + b * f + 4) >> 3
        return a + (((Avx512BW.ConvertToVector512Int16(Load32(s, i + 1)) - a) * f + four) >> 3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Subpel32<X, Y, S>(ReadOnlySpan<byte> src, int s, int ss, int fx, int fy, ReadOnlySpan<byte> r, int ro, int rs, int w, int h, ReadOnlySpan<byte> second, out uint sse, out int sum)
        where X : struct, ISwitch where Y : struct, ISwitch where S : struct, ISwitch
    {
        Vector512<short> f = Vector512.Create((short)fx), g = Vector512.Create((short)fy), four = Vector512.Create((short)4), one = Vector512<short>.One;
        Vector512<int> s2 = default, s1 = default;
        for (int x = 0; x < w; x += 32)
        {
            // at most 64 differences of 9 bits for each element
            Vector512<short> run = default, last = default;
            int i = s + x, j = ro + x, k = x;
            if (typeof(Y) == typeof(On))
            {
                last = Filtered32<X>(src, i, f, four);
                i += ss;
            }
            for (int y = 0; y < h; y++, i += ss, j += rs, k += w)
            {
                var v = Filtered32<X>(src, i, f, four);
                if (typeof(Y) == typeof(On))
                {
                    var t = v;
                    v = last + (((t - last) * g + four) >> 3);
                    last = t;
                }
                if (typeof(S) == typeof(On)) v = (v + Avx512BW.ConvertToVector512Int16(Load32(second, k)) + one) >> 1;
                v -= Avx512BW.ConvertToVector512Int16(Load32(r, j));
                run += v;
                s2 += Avx512BW.MultiplyAddAdjacent(v, v);
            }
            s1 += Avx512BW.MultiplyAddAdjacent(run, one);
        }
        (sse, sum) = ((uint)Vector512.Sum(s2), Vector512.Sum(s1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Filtered16<X>(ReadOnlySpan<byte> s, int i, Vector256<short> f, Vector256<short> four) where X : struct, ISwitch
    {
        var a = Simd.Widen16(Load16(s, i));
        if (typeof(X) != typeof(On)) return a;
        return a + (((Simd.Widen16(Load16(s, i + 1)) - a) * f + four) >> 3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Subpel16<X, Y, S>(ReadOnlySpan<byte> src, int s, int ss, int fx, int fy, ReadOnlySpan<byte> r, int ro, int rs, int w, int h, ReadOnlySpan<byte> second, out uint sse, out int sum)
        where X : struct, ISwitch where Y : struct, ISwitch where S : struct, ISwitch
    {
        Vector256<short> f = Vector256.Create((short)fx), g = Vector256.Create((short)fy), four = Vector256.Create((short)4), one = Vector256<short>.One;
        Vector256<int> s2 = default, s1 = default;
        for (int x = 0; x < w; x += 16)
        {
            Vector256<short> run = default, last = default;
            int i = s + x, j = ro + x, k = x;
            if (typeof(Y) == typeof(On))
            {
                last = Filtered16<X>(src, i, f, four);
                i += ss;
            }
            for (int y = 0; y < h; y++, i += ss, j += rs, k += w)
            {
                var v = Filtered16<X>(src, i, f, four);
                if (typeof(Y) == typeof(On))
                {
                    var t = v;
                    v = last + (((t - last) * g + four) >> 3);
                    last = t;
                }
                if (typeof(S) == typeof(On)) v = (v + Simd.Widen16(Load16(second, k)) + one) >> 1;
                v -= Simd.Widen16(Load16(r, j));
                run += v;
                s2 += Madd(v, v);
            }
            s1 += Madd(run, one);
        }
        (sse, sum) = ((uint)Vector256.Sum(s2), Vector256.Sum(s1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Row8(ReadOnlySpan<byte> s, int i, int w) => Simd.Widen8(Vector128.CreateScalar(w == 8 ? Load8(s, i) : Load4(s, i)).AsByte());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Filtered8<X>(ReadOnlySpan<byte> s, int i, int w, Vector128<short> f, Vector128<short> four) where X : struct, ISwitch
    {
        var a = Row8(s, i, w);
        if (typeof(X) != typeof(On)) return a;
        return a + (((Row8(s, i + 1, w) - a) * f + four) >> 3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Subpel8<X, Y, S>(ReadOnlySpan<byte> src, int i, int ss, int fx, int fy, ReadOnlySpan<byte> r, int ro, int rs, int w, int h, ReadOnlySpan<byte> second, out uint sse, out int sum)
        where X : struct, ISwitch where Y : struct, ISwitch where S : struct, ISwitch
    {
        Vector128<short> f = Vector128.Create((short)fx), g = Vector128.Create((short)fy), four = Vector128.Create((short)4), one = Vector128<short>.One;
        Vector128<int> s2 = default;
        Vector128<short> run = default, last = default;
        if (typeof(Y) == typeof(On))
        {
            last = Filtered8<X>(src, i, w, f, four);
            i += ss;
        }
        for (int y = 0, k = 0; y < h; y++, i += ss, ro += rs, k += w)
        {
            var v = Filtered8<X>(src, i, w, f, four);
            if (typeof(Y) == typeof(On))
            {
                var t = v;
                v = last + (((t - last) * g + four) >> 3);
                last = t;
            }
            if (typeof(S) == typeof(On)) v = (v + Row8(second, k, w) + one) >> 1;
            v -= Row8(r, ro, w);
            run += v;
            s2 += Simd.MulAddPairs(v, v);
        }
        (sse, sum) = ((uint)Vector128.Sum(s2), Vector128.Sum(Simd.MulAddPairs(run, one)));
    }
}
