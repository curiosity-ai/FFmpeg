// Port of the variance functions of libvpx vpx_dsp/variance.c, for several positions at once (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.LibVpx;

/// <summary>
/// The search for vectors between samples always compares the positions at the left, at the right, above and below of the best one. They share most of the
/// samples and half of the filtered ones, so they are all done in one pass over the block.
/// </summary>
internal static partial class VpxDsp
{
    /// <summary>Vectors of 16 bit samples and of 32 bit sums for one width.</summary>
    private interface ILanes<S, I>
    {
        static abstract int Count { get; }
        /// <summary>Samples of 10 or 12 bits, whose sums are collected separately for every 8 rows.</summary>
        static abstract bool High { get; }
        static abstract S Load(ReadOnlySpan<byte> a, int i);
        static abstract S All(int v);
        static abstract S Add(S a, S b);
        static abstract S Subtract(S a, S b);
        /// <summary>(a * (8 - f) + b * f + 4) >> 3.</summary>
        static abstract S Mix(S a, S b, S f, S four);
        /// <summary>(a + b + 1) >> 1 for values that are not negative.</summary>
        static abstract S Average(S a, S b);
        static abstract I Madd(S a, S b);
        static abstract I Add(I a, I b);
        static abstract Vector128<int> Low(I a);
        /// <summary>Adds the unsigned elements of <paramref name="part"/> to sums of 64 bits.</summary>
        static abstract I Widen(I total, I part);
        /// <summary>The total of such sums.</summary>
        static abstract ulong Total(I wide);
    }

    private readonly struct Lanes4 : ILanes<Vector128<short>, Vector128<int>>
    {
        public static int Count => 4;
        public static bool High => false;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Load(ReadOnlySpan<byte> a, int i) => Simd.Widen8(Vector128.CreateScalar(Load4(a, i)).AsByte());
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> All(int v) => Vector128.Create((short)v);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Add(Vector128<short> a, Vector128<short> b) => a + b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Subtract(Vector128<short> a, Vector128<short> b) => a - b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Mix(Vector128<short> a, Vector128<short> b, Vector128<short> f, Vector128<short> four) => a + (((b - a) * f + four) >> 3);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Average(Vector128<short> a, Vector128<short> b) => (a + b + Vector128<short>.One) >> 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Madd(Vector128<short> a, Vector128<short> b) => Simd.MulAddPairs(a, b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Add(Vector128<int> a, Vector128<int> b) => a + b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Low(Vector128<int> a) => a;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Widen(Vector128<int> total, Vector128<int> part) => (total.AsInt64() + (part.AsInt64() & Vector128.Create(0xFFFFFFFFL)) + (part.AsInt64() >>> 32)).AsInt32();
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ulong Total(Vector128<int> wide) => (ulong)Vector128.Sum(wide.AsInt64());
    }

    private readonly struct Lanes8 : ILanes<Vector128<short>, Vector128<int>>
    {
        public static int Count => 8;
        public static bool High => false;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Load(ReadOnlySpan<byte> a, int i) => Simd.Widen8(Vector128.CreateScalar(Load8(a, i)).AsByte());
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> All(int v) => Vector128.Create((short)v);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Add(Vector128<short> a, Vector128<short> b) => a + b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Subtract(Vector128<short> a, Vector128<short> b) => a - b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Mix(Vector128<short> a, Vector128<short> b, Vector128<short> f, Vector128<short> four) => a + (((b - a) * f + four) >> 3);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Average(Vector128<short> a, Vector128<short> b) => (a + b + Vector128<short>.One) >> 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Madd(Vector128<short> a, Vector128<short> b) => Simd.MulAddPairs(a, b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Add(Vector128<int> a, Vector128<int> b) => a + b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Low(Vector128<int> a) => a;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Widen(Vector128<int> total, Vector128<int> part) => (total.AsInt64() + (part.AsInt64() & Vector128.Create(0xFFFFFFFFL)) + (part.AsInt64() >>> 32)).AsInt32();
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ulong Total(Vector128<int> wide) => (ulong)Vector128.Sum(wide.AsInt64());
    }

    private readonly struct Lanes16 : ILanes<Vector256<short>, Vector256<int>>
    {
        public static int Count => 16;
        public static bool High => false;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> Load(ReadOnlySpan<byte> a, int i) => Simd.Widen16(Load16(a, i));
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> All(int v) => Vector256.Create((short)v);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> Add(Vector256<short> a, Vector256<short> b) => a + b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> Subtract(Vector256<short> a, Vector256<short> b) => a - b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> Mix(Vector256<short> a, Vector256<short> b, Vector256<short> f, Vector256<short> four) => a + (((b - a) * f + four) >> 3);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> Average(Vector256<short> a, Vector256<short> b) => (a + b + Vector256<short>.One) >> 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Madd(Vector256<short> a, Vector256<short> b) => VpxDsp.Madd(a, b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Add(Vector256<int> a, Vector256<int> b) => a + b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Low(Vector256<int> a) => a.GetLower() + a.GetUpper();
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Widen(Vector256<int> total, Vector256<int> part) => (total.AsInt64() + (part.AsInt64() & Vector256.Create(0xFFFFFFFFL)) + (part.AsInt64() >>> 32)).AsInt32();
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ulong Total(Vector256<int> wide) => (ulong)Vector256.Sum(wide.AsInt64());
    }

    private readonly struct Lanes32 : ILanes<Vector512<short>, Vector512<int>>
    {
        public static int Count => 32;
        public static bool High => false;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<short> Load(ReadOnlySpan<byte> a, int i) => Avx512BW.ConvertToVector512Int16(Load32(a, i));
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<short> All(int v) => Vector512.Create((short)v);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<short> Add(Vector512<short> a, Vector512<short> b) => a + b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<short> Subtract(Vector512<short> a, Vector512<short> b) => a - b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<short> Mix(Vector512<short> a, Vector512<short> b, Vector512<short> f, Vector512<short> four) => a + (((b - a) * f + four) >> 3);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<short> Average(Vector512<short> a, Vector512<short> b) => (a + b + Vector512<short>.One) >> 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<int> Madd(Vector512<short> a, Vector512<short> b) => Avx512BW.MultiplyAddAdjacent(a, b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<int> Add(Vector512<int> a, Vector512<int> b) => a + b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<int> Low(Vector512<int> a)
        {
            var h = a.GetLower() + a.GetUpper();
            return h.GetLower() + h.GetUpper();
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<int> Widen(Vector512<int> total, Vector512<int> part) => (total.AsInt64() + (part.AsInt64() & Vector512.Create(0xFFFFFFFFL)) + (part.AsInt64() >>> 32)).AsInt32();
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ulong Total(Vector512<int> wide) => (ulong)Vector512.Sum(wide.AsInt64());
    }

    private readonly struct HighLanes4 : ILanes<Vector128<short>, Vector128<int>>
    {
        public static int Count => 4;
        public static bool High => true;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Load(ReadOnlySpan<byte> a, int i) => Vector128.CreateScalar(Load8(a, 2 * i)).AsInt16();
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> All(int v) => Vector128.Create((short)v);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Add(Vector128<short> a, Vector128<short> b) => a + b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Subtract(Vector128<short> a, Vector128<short> b) => a - b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Mix(Vector128<short> a, Vector128<short> b, Vector128<short> f, Vector128<short> four) => a + (((b - a) * f + four) >> 3);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Average(Vector128<short> a, Vector128<short> b) => (a + b + Vector128<short>.One) >> 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Madd(Vector128<short> a, Vector128<short> b) => Simd.MulAddPairs(a, b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Add(Vector128<int> a, Vector128<int> b) => a + b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Low(Vector128<int> a) => a;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Widen(Vector128<int> total, Vector128<int> part) => (total.AsInt64() + (part.AsInt64() & Vector128.Create(0xFFFFFFFFL)) + (part.AsInt64() >>> 32)).AsInt32();
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ulong Total(Vector128<int> wide) => (ulong)Vector128.Sum(wide.AsInt64());
    }

    private readonly struct HighLanes8 : ILanes<Vector128<short>, Vector128<int>>
    {
        public static int Count => 8;
        public static bool High => true;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Load(ReadOnlySpan<byte> a, int i) => Load16(a, 2 * i).AsInt16();
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> All(int v) => Vector128.Create((short)v);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Add(Vector128<short> a, Vector128<short> b) => a + b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Subtract(Vector128<short> a, Vector128<short> b) => a - b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Mix(Vector128<short> a, Vector128<short> b, Vector128<short> f, Vector128<short> four) => a + (((b - a) * f + four) >> 3);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Average(Vector128<short> a, Vector128<short> b) => (a + b + Vector128<short>.One) >> 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Madd(Vector128<short> a, Vector128<short> b) => Simd.MulAddPairs(a, b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Add(Vector128<int> a, Vector128<int> b) => a + b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Low(Vector128<int> a) => a;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Widen(Vector128<int> total, Vector128<int> part) => (total.AsInt64() + (part.AsInt64() & Vector128.Create(0xFFFFFFFFL)) + (part.AsInt64() >>> 32)).AsInt32();
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ulong Total(Vector128<int> wide) => (ulong)Vector128.Sum(wide.AsInt64());
    }

    private readonly struct HighLanes16 : ILanes<Vector256<short>, Vector256<int>>
    {
        public static int Count => 16;
        public static bool High => true;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> Load(ReadOnlySpan<byte> a, int i) => Load32(a, 2 * i).AsInt16();
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> All(int v) => Vector256.Create((short)v);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> Add(Vector256<short> a, Vector256<short> b) => a + b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> Subtract(Vector256<short> a, Vector256<short> b) => a - b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> Mix(Vector256<short> a, Vector256<short> b, Vector256<short> f, Vector256<short> four) => a + (((b - a) * f + four) >> 3);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> Average(Vector256<short> a, Vector256<short> b) => (a + b + Vector256<short>.One) >> 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Madd(Vector256<short> a, Vector256<short> b) => VpxDsp.Madd(a, b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Add(Vector256<int> a, Vector256<int> b) => a + b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Low(Vector256<int> a) => a.GetLower() + a.GetUpper();
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Widen(Vector256<int> total, Vector256<int> part) => (total.AsInt64() + (part.AsInt64() & Vector256.Create(0xFFFFFFFFL)) + (part.AsInt64() >>> 32)).AsInt32();
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ulong Total(Vector256<int> wide) => (ulong)Vector256.Sum(wide.AsInt64());
    }

    private readonly struct HighLanes32 : ILanes<Vector512<short>, Vector512<int>>
    {
        public static int Count => 32;
        public static bool High => true;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<short> Load(ReadOnlySpan<byte> a, int i) => Load64(a, 2 * i).AsInt16();
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<short> All(int v) => Vector512.Create((short)v);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<short> Add(Vector512<short> a, Vector512<short> b) => a + b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<short> Subtract(Vector512<short> a, Vector512<short> b) => a - b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<short> Mix(Vector512<short> a, Vector512<short> b, Vector512<short> f, Vector512<short> four) => a + (((b - a) * f + four) >> 3);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<short> Average(Vector512<short> a, Vector512<short> b) => (a + b + Vector512<short>.One) >> 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<int> Madd(Vector512<short> a, Vector512<short> b) => Avx512BW.MultiplyAddAdjacent(a, b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<int> Add(Vector512<int> a, Vector512<int> b) => a + b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<int> Low(Vector512<int> a)
        {
            var h = a.GetLower() + a.GetUpper();
            return h.GetLower() + h.GetUpper();
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<int> Widen(Vector512<int> total, Vector512<int> part) => (total.AsInt64() + (part.AsInt64() & Vector512.Create(0xFFFFFFFFL)) + (part.AsInt64() >>> 32)).AsInt32();
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ulong Total(Vector512<int> wide) => (ulong)Vector512.Sum(wide.AsInt64());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> RowSums(Vector128<int> a, Vector128<int> b, Vector128<int> c, Vector128<int> d) => Ssse3.IsSupported
        ? Ssse3.HorizontalAdd(Ssse3.HorizontalAdd(a, b), Ssse3.HorizontalAdd(c, d))
        : Vector128.Create(Vector128.Sum(a), Vector128.Sum(b), Vector128.Sum(c), Vector128.Sum(d));

    /// <summary>
    /// The variances of the predictions <paramref name="step"/> eighths of a sample at the left, at the right, above and below of the position <paramref name="fx"/> and
    /// <paramref name="fy"/> eighths behind <paramref name="s"/>. The fractions are 0 or at least as large as the step.
    /// </summary>
    public static void SubpelCross(byte[] src, int s, int ss, int fx, int fy, int step, byte[] r, int ro, int rs, int w, int h, int bits, ref Vector128<uint> sse, ref Vector128<uint> variance)
    {
        if (fx == 0)
        {
            if (fy == 0) SubpelCross<Off, Off>(src, s, ss, 0, 0, step, r, ro, rs, w, h, bits, ref sse, ref variance);
            else SubpelCross<Off, On>(src, s, ss, 0, fy, step, r, ro, rs, w, h, bits, ref sse, ref variance);
        }
        else if (fy == 0) SubpelCross<On, Off>(src, s, ss, fx, 0, step, r, ro, rs, w, h, bits, ref sse, ref variance);
        else SubpelCross<On, On>(src, s, ss, fx, fy, step, r, ro, rs, w, h, bits, ref sse, ref variance);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SubpelCross<X, Y>(ReadOnlySpan<byte> src, int s, int ss, int fx, int fy, int step, ReadOnlySpan<byte> r, int ro, int rs, int w, int h, int bits, ref Vector128<uint> sse, ref Vector128<uint> variance)
        where X : struct, ISwitch where Y : struct, ISwitch
    {
        if (bits != 0)
        {
            if (w >= 32 && Wide) Cross<HighLanes32, Vector512<short>, Vector512<int>, X, Y>(src, s, ss, fx, fy, step, r, ro, rs, w, h, bits, ref sse, ref variance);
            else if (w >= 16) Cross<HighLanes16, Vector256<short>, Vector256<int>, X, Y>(src, s, ss, fx, fy, step, r, ro, rs, w, h, bits, ref sse, ref variance);
            else if (w == 8) Cross<HighLanes8, Vector128<short>, Vector128<int>, X, Y>(src, s, ss, fx, fy, step, r, ro, rs, w, h, bits, ref sse, ref variance);
            else Cross<HighLanes4, Vector128<short>, Vector128<int>, X, Y>(src, s, ss, fx, fy, step, r, ro, rs, w, h, bits, ref sse, ref variance);
        }
        else if (w >= 32 && Wide) Cross<Lanes32, Vector512<short>, Vector512<int>, X, Y>(src, s, ss, fx, fy, step, r, ro, rs, w, h, bits, ref sse, ref variance);
        else if (w >= 16) Cross<Lanes16, Vector256<short>, Vector256<int>, X, Y>(src, s, ss, fx, fy, step, r, ro, rs, w, h, bits, ref sse, ref variance);
        else if (w == 8) Cross<Lanes8, Vector128<short>, Vector128<int>, X, Y>(src, s, ss, fx, fy, step, r, ro, rs, w, h, bits, ref sse, ref variance);
        else Cross<Lanes4, Vector128<short>, Vector128<int>, X, Y>(src, s, ss, fx, fy, step, r, ro, rs, w, h, bits, ref sse, ref variance);
    }

    /// <summary>Filters the row at <paramref name="i"/> for the positions at the left, in the middle and at the right.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Row<L, S, I, X>(ReadOnlySpan<byte> src, int i, S f, S fl, S fr, S four, out S left, out S mid, out S right) where L : struct, ILanes<S, I> where X : struct, ISwitch
    {
        S a = L.Load(src, i), b = L.Load(src, i + 1);
        if (typeof(X) == typeof(On))
        {
            left = L.Mix(a, b, fl, four);
            mid = L.Mix(a, b, f, four);
            right = L.Mix(a, b, fr, four);
        }
        else
        {
            left = L.Mix(L.Load(src, i - 1), a, fl, four);
            mid = a;
            right = L.Mix(a, b, fr, four);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Cross<L, S, I, X, Y>(ReadOnlySpan<byte> src, int s, int ss, int fx, int fy, int step, ReadOnlySpan<byte> r, int ro, int rs, int w, int h, int bits, ref Vector128<uint> sse,
        ref Vector128<uint> variance) where L : struct, ILanes<S, I> where S : struct where I : struct where X : struct, ISwitch where Y : struct, ISwitch
    {
        S four = L.All(4), one = L.All(1), f = L.All(fx), g = L.All(fy);
        S fl = L.All(typeof(X) == typeof(On) ? fx - step : 8 - step), fr = L.All(fx + step), gu = L.All(typeof(Y) == typeof(On) ? fy - step : 8 - step), gd = L.All(fy + step);
        I l2 = default, r2 = default, u2 = default, d2 = default, l1 = default, r1 = default, u1 = default, d1 = default, lw = default, rw = default, uw = default, dw = default;
        for (int x = 0; x < w; x += L.Count)
        {
            // at most 64 differences of 9 bits, or 8 of 13 bits, for each element
            S lr = default, rr = default, ur = default, dr = default, above = default;
            int i = s + x, j = ro + x;
            if (typeof(Y) != typeof(On))
            {
                S a = L.Load(src, i - ss);
                above = typeof(X) == typeof(On) ? L.Mix(a, L.Load(src, i - ss + 1), f, four) : a;
            }
            Row<L, S, I, X>(src, i, f, fl, fr, four, out var left, out var mid, out var right);
            for (int y = 1; ; y++, j += rs)
            {
                i += ss;
                var o = L.Load(r, j);
                Row<L, S, I, X>(src, i, f, fl, fr, four, out var nextLeft, out var nextMid, out var nextRight);
                S lp, rp, up;
                if (typeof(Y) == typeof(On))
                {
                    lp = L.Mix(left, nextLeft, g, four);
                    rp = L.Mix(right, nextRight, g, four);
                    up = L.Mix(mid, nextMid, gu, four);
                }
                else
                {
                    lp = left;
                    rp = right;
                    up = L.Mix(above, mid, gu, four);
                    above = mid;
                }
                var dp = L.Mix(mid, nextMid, gd, four);
                (left, mid, right) = (nextLeft, nextMid, nextRight);
                lp = L.Subtract(lp, o);
                rp = L.Subtract(rp, o);
                up = L.Subtract(up, o);
                dp = L.Subtract(dp, o);
                lr = L.Add(lr, lp);
                rr = L.Add(rr, rp);
                ur = L.Add(ur, up);
                dr = L.Add(dr, dp);
                l2 = L.Add(l2, L.Madd(lp, lp));
                r2 = L.Add(r2, L.Madd(rp, rp));
                u2 = L.Add(u2, L.Madd(up, up));
                d2 = L.Add(d2, L.Madd(dp, dp));
                if (y == h) break;
                if (!L.High || (y & 7) != 0) continue;
                l1 = L.Add(l1, L.Madd(lr, one));
                r1 = L.Add(r1, L.Madd(rr, one));
                u1 = L.Add(u1, L.Madd(ur, one));
                d1 = L.Add(d1, L.Madd(dr, one));
                (lw, rw, uw, dw) = (L.Widen(lw, l2), L.Widen(rw, r2), L.Widen(uw, u2), L.Widen(dw, d2));
                lr = rr = ur = dr = default;
                l2 = r2 = u2 = d2 = default;
            }
            l1 = L.Add(l1, L.Madd(lr, one));
            r1 = L.Add(r1, L.Madd(rr, one));
            u1 = L.Add(u1, L.Madd(ur, one));
            d1 = L.Add(d1, L.Madd(dr, one));
            if (!L.High) continue;
            (lw, rw, uw, dw) = (L.Widen(lw, l2), L.Widen(rw, r2), L.Widen(uw, u2), L.Widen(dw, d2));
            l2 = r2 = u2 = d2 = default;
        }
        if (L.High)
        {
            HighVariances(Vector256.Create(L.Total(lw), L.Total(rw), L.Total(uw), L.Total(dw)), RowSums(L.Low(l1), L.Low(r1), L.Low(u1), L.Low(d1)), BitOperations.Log2((uint)(w * h)), bits,
                ref sse, ref variance);
            return;
        }
        Variances(RowSums(L.Low(l2), L.Low(r2), L.Low(u2), L.Low(d2)).AsUInt32(), RowSums(L.Low(l1), L.Low(r1), L.Low(u1), L.Low(d1)), BitOperations.Log2((uint)(w * h)), ref sse, ref variance);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Variances(Vector128<uint> squares, Vector128<int> sums, int log2, ref Vector128<uint> sse, ref Vector128<uint> variance)
    {
        sse = squares;
        // the squares of sums of up to 256 differences fit
        if (log2 <= 8) variance = squares - ((sums * sums).AsUInt32() >> log2);
        else
        {
            long a = sums.ToScalar(), b = sums.GetElement(1), c = sums.GetElement(2), d = sums.GetElement(3);
            variance = squares - Vector128.Create((uint)(a * a >> log2), (uint)(b * b >> log2), (uint)(c * c >> log2), (uint)(d * d >> log2));
        }
    }

    /// <summary>The same for more than 8 bits: rounds to 8 bits, which can make the variance negative.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HighVariances(Vector256<ulong> squares, Vector128<int> sums, int log2, int bits, ref Vector128<uint> sse, ref Vector128<uint> variance)
    {
        squares = squares + Vector256.Create(1UL << (2 * bits - 1)) >>> 2 * bits;
        sse = Vector128.Narrow(squares.GetLower(), squares.GetUpper());
        sums = sums + Vector128.Create(1 << (bits - 1)) >> bits;
        long a = sums.ToScalar(), b = sums.GetElement(1), c = sums.GetElement(2), d = sums.GetElement(3);
        var mean = Vector128.Create((uint)(a * a >> log2), (uint)(b * b >> log2), (uint)(c * c >> log2), (uint)(d * d >> log2));
        variance = sse - Vector128.Min(sse, mean);
    }

    /// <summary>
    /// The variances of the blocks one sample at the left, at the right, above and below of <paramref name="s"/>. The rounding of more than 8 bits is that of the
    /// differences of <paramref name="r"/> from them.
    /// </summary>
    public static void VarianceCross(byte[] src, int s, int ss, byte[] r, int ro, int rs, int w, int h, int bits, ref Vector128<uint> sse, ref Vector128<uint> variance)
    {
        if (bits != 0)
        {
            if (w >= 32 && Wide) VarianceCross<HighLanes32, Vector512<short>, Vector512<int>>(src, s, ss, r, ro, rs, w, h, bits, ref sse, ref variance);
            else if (w >= 16) VarianceCross<HighLanes16, Vector256<short>, Vector256<int>>(src, s, ss, r, ro, rs, w, h, bits, ref sse, ref variance);
            else if (w == 8) VarianceCross<HighLanes8, Vector128<short>, Vector128<int>>(src, s, ss, r, ro, rs, w, h, bits, ref sse, ref variance);
            else VarianceCross<HighLanes4, Vector128<short>, Vector128<int>>(src, s, ss, r, ro, rs, w, h, bits, ref sse, ref variance);
        }
        else if (w >= 32 && Wide) VarianceCross<Lanes32, Vector512<short>, Vector512<int>>(src, s, ss, r, ro, rs, w, h, bits, ref sse, ref variance);
        else if (w >= 16) VarianceCross<Lanes16, Vector256<short>, Vector256<int>>(src, s, ss, r, ro, rs, w, h, bits, ref sse, ref variance);
        else if (w == 8) VarianceCross<Lanes8, Vector128<short>, Vector128<int>>(src, s, ss, r, ro, rs, w, h, bits, ref sse, ref variance);
        else VarianceCross<Lanes4, Vector128<short>, Vector128<int>>(src, s, ss, r, ro, rs, w, h, bits, ref sse, ref variance);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VarianceCross<L, S, I>(ReadOnlySpan<byte> src, int s, int ss, ReadOnlySpan<byte> r, int ro, int rs, int w, int h, int bits, ref Vector128<uint> sse, ref Vector128<uint> variance)
        where L : struct, ILanes<S, I> where S : struct where I : struct
    {
        var one = L.All(1);
        I l2 = default, r2 = default, u2 = default, d2 = default, l1 = default, r1 = default, u1 = default, d1 = default, lw = default, rw = default, uw = default, dw = default;
        for (int x = 0; x < w; x += L.Count)
        {
            S lr = default, rr = default, ur = default, dr = default;
            int i = s + x, j = ro + x;
            S above = L.Load(src, i - ss), mid = L.Load(src, i);
            for (int y = 1; ; y++, j += rs, i += ss)
            {
                S o = L.Load(r, j), below = L.Load(src, i + ss);
                S lp = L.Subtract(L.Load(src, i - 1), o), rp = L.Subtract(L.Load(src, i + 1), o), up = L.Subtract(above, o), dp = L.Subtract(below, o);
                (above, mid) = (mid, below);
                lr = L.Add(lr, lp);
                rr = L.Add(rr, rp);
                ur = L.Add(ur, up);
                dr = L.Add(dr, dp);
                l2 = L.Add(l2, L.Madd(lp, lp));
                r2 = L.Add(r2, L.Madd(rp, rp));
                u2 = L.Add(u2, L.Madd(up, up));
                d2 = L.Add(d2, L.Madd(dp, dp));
                if (y == h) break;
                if (!L.High || (y & 7) != 0) continue;
                l1 = L.Add(l1, L.Madd(lr, one));
                r1 = L.Add(r1, L.Madd(rr, one));
                u1 = L.Add(u1, L.Madd(ur, one));
                d1 = L.Add(d1, L.Madd(dr, one));
                (lw, rw, uw, dw) = (L.Widen(lw, l2), L.Widen(rw, r2), L.Widen(uw, u2), L.Widen(dw, d2));
                lr = rr = ur = dr = default;
                l2 = r2 = u2 = d2 = default;
            }
            l1 = L.Add(l1, L.Madd(lr, one));
            r1 = L.Add(r1, L.Madd(rr, one));
            u1 = L.Add(u1, L.Madd(ur, one));
            d1 = L.Add(d1, L.Madd(dr, one));
            if (!L.High) continue;
            (lw, rw, uw, dw) = (L.Widen(lw, l2), L.Widen(rw, r2), L.Widen(uw, u2), L.Widen(dw, d2));
            l2 = r2 = u2 = d2 = default;
        }
        if (L.High)
        {
            HighVariances(Vector256.Create(L.Total(lw), L.Total(rw), L.Total(uw), L.Total(dw)), -RowSums(L.Low(l1), L.Low(r1), L.Low(u1), L.Low(d1)), BitOperations.Log2((uint)(w * h)), bits,
                ref sse, ref variance);
            return;
        }
        Variances(RowSums(L.Low(l2), L.Low(r2), L.Low(u2), L.Low(d2)).AsUInt32(), RowSums(L.Low(l1), L.Low(r1), L.Low(u1), L.Low(d1)), BitOperations.Log2((uint)(w * h)), ref sse, ref variance);
    }
}
