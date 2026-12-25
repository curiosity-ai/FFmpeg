// Port of the motion compensation functions of libavcodec/vp9dsp_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.Vpx;

/// <summary>Whether a prediction replaces the destination or is averaged with it.</summary>
internal interface IVp9Store { static abstract bool Average { get; } }
internal readonly struct Vp9Put : IVp9Store { public static bool Average => false; }
internal readonly struct Vp9Avg : IVp9Store { public static bool Average => true; }

/// <summary>
/// Eight-tap prediction of blocks that are 4 to 64 samples wide. The bilinear filter is expressed as an eight-tap one: tap 3 is 128 - 8 * m
/// and tap 4 is 8 * m, which gives the same rounding.
/// </summary>
internal sealed class Vp9Mc
{
    private const int TmpStride = 128;
    /// <summary>Up to 64 + 71 rows of 64 samples of up to 16 bits.</summary>
    private readonly byte[] _tmp = new byte[TmpStride * 136 + 64];

    /// <summary>[filter 0-4][position 16][tap 8]. The table order is smooth, regular, sharp, bilinear, and the four-tap filter that only the encoder searches with.</summary>
    private static readonly short[] Taps = MakeTaps();

    private static short[] MakeTaps()
    {
        var t = new short[5 * 16 * 8];
        Vp9Tables.SubpelFilters.CopyTo(t);
        LibVpx.Vp9EncTables.FourTapFilters.CopyTo(t.AsSpan(4 * 16 * 8));
        for (int i = 0; i < 16; i++)
        {
            t[(3 * 16 + i) * 8 + 3] = (short)(128 - 8 * i);
            t[(3 * 16 + i) * 8 + 4] = (short)(8 * i);
        }
        return t;
    }

    /// <summary>The unscaled functions vp9_mc_func [w][filter][avg][!!mx][!!my]; offsets and strides are in bytes.</summary>
    public void Predict<P, S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int filter, int mx, int my)
        where P : struct, IPixel where S : struct, IVp9Store
    {
        if ((mx | my) == 0)
        {
            Copy<S>(dst, d, ds, src, s, ss, w * P.Size, h, P.Size);
            return;
        }
        if (my == 0) Horizontal<P, S>(dst, d, ds, src, s, ss, w, h, Taps.AsSpan((filter * 16 + mx) * 8, 8));
        else if (mx == 0) Vertical<P, S>(dst, d, ds, src, s, ss, w, h, Taps.AsSpan((filter * 16 + my) * 8, 8));
        else
        {
            Horizontal<P, Vp9Put>(_tmp, 0, TmpStride, src, s - 3 * ss, ss, w, h + 7, Taps.AsSpan((filter * 16 + mx) * 8, 8));
            Vertical<P, S>(dst, d, ds, _tmp, 3 * TmpStride, TmpStride, w, h, Taps.AsSpan((filter * 16 + my) * 8, 8));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Load32(byte[] a, int i) => Vector256.Create(new ReadOnlySpan<byte>(a, i, 32));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store32(byte[] a, int i, Vector256<byte> v) => v.CopyTo(new Span<byte>(a, i, 32));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Average32(Vector256<byte> a, Vector256<byte> b, int size)
    {
        if (Avx2.IsSupported) return size == 1 ? Avx2.Average(a, b) : Avx2.Average(a.AsUInt16(), b.AsUInt16()).AsByte();
        return Vector256.Create(Average16(a.GetLower(), b.GetLower(), size), Average16(a.GetUpper(), b.GetUpper(), size));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Average16(Vector128<byte> a, Vector128<byte> b, int size)
    {
        if (size == 1) return Simd.Average(a, b);
        if (Sse2.IsSupported) return Sse2.Average(a.AsUInt16(), b.AsUInt16()).AsByte();
        return ((a.AsUInt16() + b.AsUInt16() + Vector128<ushort>.One) >>> 1).AsByte();
    }

    /// <param name="n">Bytes per row: 4 to 128.</param>
    private static void Copy<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int n, int h, int size) where S : struct, IVp9Store
    {
        if (n >= 32)
        {
            for (; h > 0; h--, d += ds, s += ss)
                for (int x = 0; x < n; x += 32)
                {
                    var v = Load32(src, s + x);
                    if (S.Average) v = Average32(v, Load32(dst, d + x), size);
                    Store32(dst, d + x, v);
                }
        }
        else if (n == 16)
        {
            for (; h > 0; h--, d += ds, s += ss)
            {
                var v = Simd.Load16(src, s);
                if (S.Average) v = Average16(v, Simd.Load16(dst, d), size);
                Simd.Store16(dst, d, v);
            }
        }
        else if (n == 8)
        {
            for (; h > 0; h--, d += ds, s += ss)
            {
                var v = Simd.Load8(src, s);
                if (S.Average) v = Average16(v, Simd.Load8(dst, d), size);
                Simd.Store8(dst, d, v);
            }
        }
        else
        {
            for (; h > 0; h--, d += ds, s += ss)
            {
                var v = Simd.Load4(src, s);
                if (S.Average) v = Average16(v, Simd.Load4(dst, d), size);
                Simd.Store4(dst, d, v);
            }
        }
    }

    private static void Horizontal<P, S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, ReadOnlySpan<short> taps)
        where P : struct, IPixel where S : struct, IVp9Store
    {
        if (P.Size == 2) Horizontal16<P, S>(dst, d, ds, src, s, ss, w, h, taps);
        else if (!Ssse3.IsSupported) Scalar<P, S>(dst, d, ds, src, s, ss, w, h, taps, 1);
        else if (w >= 16 && Avx2.IsSupported) Horizontal8Wide<S>(dst, d, ds, src, s, ss, w, h, taps);
        else Horizontal8<S>(dst, d, ds, src, s, ss, w, h, taps);
    }

    private static void Vertical<P, S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, ReadOnlySpan<short> taps)
        where P : struct, IPixel where S : struct, IVp9Store
    {
        if (P.Size == 2) Vertical16<P, S>(dst, d, ds, src, s, ss, w, h, taps);
        else if (!Ssse3.IsSupported) Scalar<P, S>(dst, d, ds, src, s, ss, w, h, taps, ss);
        else if (w >= 32 && Avx2.IsSupported) Vertical8Wide<S>(dst, d, ds, src, s, ss, w, h, taps);
        else Vertical8<S>(dst, d, ds, src, s, ss, w, h, taps);
    }

    private static void Scalar<P, S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, ReadOnlySpan<short> taps, int step)
        where P : struct, IPixel where S : struct, IVp9Store
    {
        int max = (1 << P.Depth) - 1;
        for (; h > 0; h--, d += ds, s += ss)
            for (int x = 0; x < w; x++)
            {
                int v = 64;
                for (int k = 0; k < 8; k++) v += taps[k] * P.Get(src, s + x * P.Size + (k - 3) * step);
                v = Math.Clamp(v >> 7, 0, max);
                if (S.Average) v = P.Get(dst, d + x * P.Size) + v + 1 >> 1;
                P.Set(dst, d + x * P.Size, v);
            }
    }

    // --- 8 bit ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static short Pair(ReadOnlySpan<short> taps, int i) => (short)((byte)taps[2 * i] | taps[2 * i + 1] << 8);

    /// <summary>Sums the four products of tap pairs, the outer ones first so that only a value that is clipped anyway can saturate, and rounds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Sum(Vector128<short> a, Vector128<short> b, Vector128<short> c, Vector128<short> d)
    {
        var v = Vector128.AddSaturate(a + d + Vector128.Min(b, c), Vector128.Max(b, c));
        return Ssse3.MultiplyHighRoundScale(v, Vector128.Create((short)256));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Sum(Vector256<short> a, Vector256<short> b, Vector256<short> c, Vector256<short> d)
    {
        var v = Vector256.AddSaturate(a + d + Vector256.Min(b, c), Vector256.Max(b, c));
        return Avx2.MultiplyHighRoundScale(v, Vector256.Create((short)256));
    }

    private static void Horizontal8<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, ReadOnlySpan<short> taps) where S : struct, IVp9Store
    {
        Vector128<sbyte> k0 = Vector128.Create(Pair(taps, 0)).AsSByte(), k1 = Vector128.Create(Pair(taps, 1)).AsSByte();
        Vector128<sbyte> k2 = Vector128.Create(Pair(taps, 2)).AsSByte(), k3 = Vector128.Create(Pair(taps, 3)).AsSByte();
        var m0 = Vector128.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8);
        var m1 = m0 + Vector128.Create((byte)2);
        var m2 = m0 + Vector128.Create((byte)4);
        var m3 = m0 + Vector128.Create((byte)6);
        for (; h > 0; h--, d += ds, s += ss)
            for (int x = 0; x < w; x += 8)
            {
                var v = Simd.Load16(src, s + x - 3);
                var r = Sum(Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(v, m0), k0), Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(v, m1), k1),
                    Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(v, m2), k2), Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(v, m3), k3));
                var p = Sse2.PackUnsignedSaturate(r, r);
                if (w == 4)
                {
                    if (S.Average) p = Sse2.Average(p, Simd.Load4(dst, d));
                    Simd.Store4(dst, d, p);
                }
                else
                {
                    if (S.Average) p = Sse2.Average(p, Simd.Load8(dst, d + x));
                    Simd.Store8(dst, d + x, p);
                }
            }
    }

    private static void Horizontal8Wide<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, ReadOnlySpan<short> taps) where S : struct, IVp9Store
    {
        Vector256<sbyte> k0 = Vector256.Create(Pair(taps, 0)).AsSByte(), k1 = Vector256.Create(Pair(taps, 1)).AsSByte();
        Vector256<sbyte> k2 = Vector256.Create(Pair(taps, 2)).AsSByte(), k3 = Vector256.Create(Pair(taps, 3)).AsSByte();
        var m0 = Vector256.Create(Vector128.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8));
        var m1 = m0 + Vector256.Create((byte)2);
        var m2 = m0 + Vector256.Create((byte)4);
        var m3 = m0 + Vector256.Create((byte)6);
        for (; h > 0; h--, d += ds, s += ss)
        {
            if (w == 16)
            {
                var v = Vector256.Create(Simd.Load16(src, s - 3), Simd.Load16(src, s + 5));
                var r = Sum(Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, m0), k0), Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, m1), k1),
                    Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, m2), k2), Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, m3), k3));
                var p = Sse2.PackUnsignedSaturate(r.GetLower(), r.GetUpper());
                if (S.Average) p = Sse2.Average(p, Simd.Load16(dst, d));
                Simd.Store16(dst, d, p);
                continue;
            }
            for (int x = 0; x < w; x += 32)
            {
                // lanes with samples 0-7 | 16-23 and 8-15 | 24-31, which the pack brings into order
                var v = Load32(src, s + x - 3);
                var r = Sum(Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, m0), k0), Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, m1), k1),
                    Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, m2), k2), Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, m3), k3));
                v = Load32(src, s + x + 5);
                var q = Sum(Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, m0), k0), Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, m1), k1),
                    Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, m2), k2), Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, m3), k3));
                var p = Avx2.PackUnsignedSaturate(r, q);
                if (S.Average) p = Avx2.Average(p, Load32(dst, d + x));
                Store32(dst, d + x, p);
            }
        }
    }

    private static void Vertical8<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, ReadOnlySpan<short> taps) where S : struct, IVp9Store
    {
        Vector128<sbyte> k0 = Vector128.Create(Pair(taps, 0)).AsSByte(), k1 = Vector128.Create(Pair(taps, 1)).AsSByte();
        Vector128<sbyte> k2 = Vector128.Create(Pair(taps, 2)).AsSByte(), k3 = Vector128.Create(Pair(taps, 3)).AsSByte();
        if (w <= 8)
        {
            // pairs of rows interleaved, of an even and an odd first row alternately
            int p = s - 3 * ss;
            Vector128<byte> r0 = Simd.Load8(src, p), r1 = Simd.Load8(src, p + ss), r2 = Simd.Load8(src, p + 2 * ss), r3 = Simd.Load8(src, p + 3 * ss);
            Vector128<byte> r4 = Simd.Load8(src, p + 4 * ss), r5 = Simd.Load8(src, p + 5 * ss), r6 = Simd.Load8(src, p + 6 * ss);
            Vector128<byte> a0 = Sse2.UnpackLow(r0, r1), a1 = Sse2.UnpackLow(r2, r3), a2 = Sse2.UnpackLow(r4, r5);
            Vector128<byte> b0 = Sse2.UnpackLow(r1, r2), b1 = Sse2.UnpackLow(r3, r4), b2 = Sse2.UnpackLow(r5, r6);
            p += 7 * ss;
            for (; h > 0; h -= 2, d += 2 * ds, p += 2 * ss)
            {
                r0 = Simd.Load8(src, p);
                r1 = Simd.Load8(src, p + ss);
                var a3 = Sse2.UnpackLow(r6, r0);
                var b3 = Sse2.UnpackLow(r0, r1);
                r6 = r1;
                var x = Sum(Ssse3.MultiplyAddAdjacent(a0, k0), Ssse3.MultiplyAddAdjacent(a1, k1), Ssse3.MultiplyAddAdjacent(a2, k2), Ssse3.MultiplyAddAdjacent(a3, k3));
                var y = Sum(Ssse3.MultiplyAddAdjacent(b0, k0), Ssse3.MultiplyAddAdjacent(b1, k1), Ssse3.MultiplyAddAdjacent(b2, k2), Ssse3.MultiplyAddAdjacent(b3, k3));
                (a0, a1, a2, b0, b1, b2) = (a1, a2, a3, b1, b2, b3);
                Vector128<byte> v = Sse2.PackUnsignedSaturate(x, x), u = Sse2.PackUnsignedSaturate(y, y);
                if (w == 8)
                {
                    if (S.Average)
                    {
                        v = Sse2.Average(v, Simd.Load8(dst, d));
                        u = Sse2.Average(u, Simd.Load8(dst, d + ds));
                    }
                    Simd.Store8(dst, d, v);
                    Simd.Store8(dst, d + ds, u);
                }
                else
                {
                    if (S.Average)
                    {
                        v = Sse2.Average(v, Simd.Load4(dst, d));
                        u = Sse2.Average(u, Simd.Load4(dst, d + ds));
                    }
                    Simd.Store4(dst, d, v);
                    Simd.Store4(dst, d + ds, u);
                }
            }
            return;
        }
        for (int c = 0; c < w; c += 16)
        {
            int p = s + c - 3 * ss, o = d + c;
            Vector128<byte> r0 = Simd.Load16(src, p), r1 = Simd.Load16(src, p + ss), r2 = Simd.Load16(src, p + 2 * ss), r3 = Simd.Load16(src, p + 3 * ss);
            Vector128<byte> r4 = Simd.Load16(src, p + 4 * ss), r5 = Simd.Load16(src, p + 5 * ss), r6 = Simd.Load16(src, p + 6 * ss);
            p += 7 * ss;
            for (int y = 0; y < h; y++, o += ds, p += ss)
            {
                var r7 = Simd.Load16(src, p);
                var lo = Sum(Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(r0, r1), k0), Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(r2, r3), k1),
                    Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(r4, r5), k2), Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(r6, r7), k3));
                var hi = Sum(Ssse3.MultiplyAddAdjacent(Sse2.UnpackHigh(r0, r1), k0), Ssse3.MultiplyAddAdjacent(Sse2.UnpackHigh(r2, r3), k1),
                    Ssse3.MultiplyAddAdjacent(Sse2.UnpackHigh(r4, r5), k2), Ssse3.MultiplyAddAdjacent(Sse2.UnpackHigh(r6, r7), k3));
                var v = Sse2.PackUnsignedSaturate(lo, hi);
                if (S.Average) v = Sse2.Average(v, Simd.Load16(dst, o));
                Simd.Store16(dst, o, v);
                r0 = r1; r1 = r2; r2 = r3; r3 = r4; r4 = r5; r5 = r6; r6 = r7;
            }
        }
    }

    private static void Vertical8Wide<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, ReadOnlySpan<short> taps) where S : struct, IVp9Store
    {
        Vector256<sbyte> k0 = Vector256.Create(Pair(taps, 0)).AsSByte(), k1 = Vector256.Create(Pair(taps, 1)).AsSByte();
        Vector256<sbyte> k2 = Vector256.Create(Pair(taps, 2)).AsSByte(), k3 = Vector256.Create(Pair(taps, 3)).AsSByte();
        for (int c = 0; c < w; c += 32)
        {
            int p = s + c - 3 * ss, o = d + c;
            Vector256<byte> r0 = Load32(src, p), r1 = Load32(src, p + ss), r2 = Load32(src, p + 2 * ss), r3 = Load32(src, p + 3 * ss);
            Vector256<byte> r4 = Load32(src, p + 4 * ss), r5 = Load32(src, p + 5 * ss), r6 = Load32(src, p + 6 * ss);
            p += 7 * ss;
            for (int y = 0; y < h; y++, o += ds, p += ss)
            {
                var r7 = Load32(src, p);
                var lo = Sum(Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r0, r1), k0), Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r2, r3), k1),
                    Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r4, r5), k2), Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r6, r7), k3));
                var hi = Sum(Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r0, r1), k0), Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r2, r3), k1),
                    Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r4, r5), k2), Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r6, r7), k3));
                var v = Avx2.PackUnsignedSaturate(lo, hi);
                if (S.Average) v = Avx2.Average(v, Load32(dst, o));
                Store32(dst, o, v);
                r0 = r1; r1 = r2; r2 = r3; r3 = r4; r4 = r5; r5 = r6; r6 = r7;
            }
        }
    }

    // --- 10 and 12 bit; eight samples per 256 bit vector of 32 bit sums ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Finish<P>(Vector128<int> lo, Vector128<int> hi) where P : struct, IPixel
    {
        var r = Vector128.Create(64);
        var v = Simd.PackSs((lo + r) >> 7, (hi + r) >> 7);
        return Vector128.Clamp(v, Vector128<short>.Zero, Vector128.Create((short)((1 << P.Depth) - 1)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Finish<P>(Vector256<int> lo, Vector256<int> hi) where P : struct, IPixel
    {
        var r = Vector256.Create(64);
        var v = Avx2.PackSignedSaturate((lo + r) >> 7, (hi + r) >> 7);
        return Vector256.Clamp(v, Vector256<short>.Zero, Vector256.Create((short)((1 << P.Depth) - 1)));
    }

    /// <summary>Filters eight samples given the eight inputs of each.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Filter8<P>(Vector128<short> a, Vector128<short> b, Vector128<short> c, Vector128<short> d,
        Vector128<short> e, Vector128<short> f, Vector128<short> g, Vector128<short> h,
        Vector128<short> k0, Vector128<short> k1, Vector128<short> k2, Vector128<short> k3) where P : struct, IPixel =>
        Finish<P>(
            Simd.MulAddPairs(Simd.ZipLow(a, b), k0) + Simd.MulAddPairs(Simd.ZipLow(c, d), k1) + Simd.MulAddPairs(Simd.ZipLow(e, f), k2) + Simd.MulAddPairs(Simd.ZipLow(g, h), k3),
            Simd.MulAddPairs(Simd.ZipHigh(a, b), k0) + Simd.MulAddPairs(Simd.ZipHigh(c, d), k1) + Simd.MulAddPairs(Simd.ZipHigh(e, f), k2) + Simd.MulAddPairs(Simd.ZipHigh(g, h), k3));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Filter16<P>(Vector256<short> a, Vector256<short> b, Vector256<short> c, Vector256<short> d,
        Vector256<short> e, Vector256<short> f, Vector256<short> g, Vector256<short> h,
        Vector256<short> k0, Vector256<short> k1, Vector256<short> k2, Vector256<short> k3) where P : struct, IPixel =>
        Finish<P>(
            Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), k0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(c, d), k1)
                + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(e, f), k2) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(g, h), k3),
            Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), k0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(c, d), k1)
                + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(e, f), k2) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(g, h), k3));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Pair16(ReadOnlySpan<short> taps, int i) => (ushort)taps[2 * i] | taps[2 * i + 1] << 16;

    private static void Horizontal16<P, S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, ReadOnlySpan<short> taps)
        where P : struct, IPixel where S : struct, IVp9Store
    {
        if (w >= 16 && Avx2.IsSupported)
        {
            Vector256<short> k0 = Vector256.Create(Pair16(taps, 0)).AsInt16(), k1 = Vector256.Create(Pair16(taps, 1)).AsInt16();
            Vector256<short> k2 = Vector256.Create(Pair16(taps, 2)).AsInt16(), k3 = Vector256.Create(Pair16(taps, 3)).AsInt16();
            for (; h > 0; h--, d += ds, s += ss)
                for (int x = 0; x < 2 * w; x += 32)
                {
                    int p = s + x;
                    var v = Filter16<P>(Load32(src, p - 6).AsInt16(), Load32(src, p - 4).AsInt16(), Load32(src, p - 2).AsInt16(), Load32(src, p).AsInt16(),
                        Load32(src, p + 2).AsInt16(), Load32(src, p + 4).AsInt16(), Load32(src, p + 6).AsInt16(), Load32(src, p + 8).AsInt16(), k0, k1, k2, k3).AsByte();
                    if (S.Average) v = Average32(v, Load32(dst, d + x), 2);
                    Store32(dst, d + x, v);
                }
            return;
        }
        {
            Vector128<short> k0 = Vector128.Create(Pair16(taps, 0)).AsInt16(), k1 = Vector128.Create(Pair16(taps, 1)).AsInt16();
            Vector128<short> k2 = Vector128.Create(Pair16(taps, 2)).AsInt16(), k3 = Vector128.Create(Pair16(taps, 3)).AsInt16();
            for (; h > 0; h--, d += ds, s += ss)
                for (int x = 0; x < 2 * w; x += 16)
                {
                    int p = s + x;
                    var v = Filter8<P>(Simd.Load16(src, p - 6).AsInt16(), Simd.Load16(src, p - 4).AsInt16(), Simd.Load16(src, p - 2).AsInt16(), Simd.Load16(src, p).AsInt16(),
                        Simd.Load16(src, p + 2).AsInt16(), Simd.Load16(src, p + 4).AsInt16(), Simd.Load16(src, p + 6).AsInt16(), Simd.Load16(src, p + 8).AsInt16(), k0, k1, k2, k3).AsByte();
                    StoreRow<S>(dst, d + x, v, w);
                }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRow<S>(byte[] dst, int d, Vector128<byte> v, int w) where S : struct, IVp9Store
    {
        if (w == 4)
        {
            if (S.Average) v = Average16(v, Simd.Load8(dst, d), 2);
            Simd.Store8(dst, d, v);
        }
        else
        {
            if (S.Average) v = Average16(v, Simd.Load16(dst, d), 2);
            Simd.Store16(dst, d, v);
        }
    }

    private static void Vertical16<P, S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, ReadOnlySpan<short> taps)
        where P : struct, IPixel where S : struct, IVp9Store
    {
        s -= 3 * ss;
        if (w >= 16 && Avx2.IsSupported)
        {
            Vector256<short> k0 = Vector256.Create(Pair16(taps, 0)).AsInt16(), k1 = Vector256.Create(Pair16(taps, 1)).AsInt16();
            Vector256<short> k2 = Vector256.Create(Pair16(taps, 2)).AsInt16(), k3 = Vector256.Create(Pair16(taps, 3)).AsInt16();
            for (int c = 0; c < 2 * w; c += 32)
            {
                int p = s + c, o = d + c;
                Vector256<short> r0 = Load32(src, p).AsInt16(), r1 = Load32(src, p + ss).AsInt16(), r2 = Load32(src, p + 2 * ss).AsInt16(), r3 = Load32(src, p + 3 * ss).AsInt16();
                Vector256<short> r4 = Load32(src, p + 4 * ss).AsInt16(), r5 = Load32(src, p + 5 * ss).AsInt16(), r6 = Load32(src, p + 6 * ss).AsInt16();
                p += 7 * ss;
                for (int y = 0; y < h; y++, o += ds, p += ss)
                {
                    var r7 = Load32(src, p).AsInt16();
                    var v = Filter16<P>(r0, r1, r2, r3, r4, r5, r6, r7, k0, k1, k2, k3).AsByte();
                    if (S.Average) v = Average32(v, Load32(dst, o), 2);
                    Store32(dst, o, v);
                    r0 = r1; r1 = r2; r2 = r3; r3 = r4; r4 = r5; r5 = r6; r6 = r7;
                }
            }
            return;
        }
        {
            Vector128<short> k0 = Vector128.Create(Pair16(taps, 0)).AsInt16(), k1 = Vector128.Create(Pair16(taps, 1)).AsInt16();
            Vector128<short> k2 = Vector128.Create(Pair16(taps, 2)).AsInt16(), k3 = Vector128.Create(Pair16(taps, 3)).AsInt16();
            for (int c = 0; c < 2 * w; c += 16)
            {
                int p = s + c, o = d + c;
                Vector128<short> r0 = Simd.Load16(src, p).AsInt16(), r1 = Simd.Load16(src, p + ss).AsInt16(), r2 = Simd.Load16(src, p + 2 * ss).AsInt16(), r3 = Simd.Load16(src, p + 3 * ss).AsInt16();
                Vector128<short> r4 = Simd.Load16(src, p + 4 * ss).AsInt16(), r5 = Simd.Load16(src, p + 5 * ss).AsInt16(), r6 = Simd.Load16(src, p + 6 * ss).AsInt16();
                p += 7 * ss;
                for (int y = 0; y < h; y++, o += ds, p += ss)
                {
                    var r7 = Simd.Load16(src, p).AsInt16();
                    StoreRow<S>(dst, o, Filter8<P>(r0, r1, r2, r3, r4, r5, r6, r7, k0, k1, k2, k3).AsByte(), w);
                    r0 = r1; r1 = r2; r2 = r3; r3 = r4; r4 = r5; r5 = r6; r6 = r7;
                }
            }
        }
    }

    // --- scaled references ---

    /// <summary>vp9_scaled_mc_func: steps of <paramref name="dx"/> and <paramref name="dy"/> sixteenths per sample.</summary>
    public void Scaled<P, S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int filter, int mx, int my, int dx, int dy)
        where P : struct, IPixel where S : struct, IVp9Store
    {
        var filters = Taps.AsSpan(filter * 128, 128);
        int rows = ((h - 1) * dy + my >> 4) + 8;
        s -= 3 * ss;
        var round = Vector128.Create(64);
        int max = (1 << P.Depth) - 1;
        for (int y = 0; y < rows; y++, s += ss)
        {
            int t = y * TmpStride, m = mx, p = s - 3 * P.Size;
            for (int x = 0; x < w; x += 4)
            {
                // four samples: madd with their own filters, then add across
                var a = Products<P>(src, p + (m >> 4) * P.Size, filters.Slice((m & 15) * 8, 8));
                m += dx;
                var b = Products<P>(src, p + (m >> 4) * P.Size, filters.Slice((m & 15) * 8, 8));
                m += dx;
                var c = Products<P>(src, p + (m >> 4) * P.Size, filters.Slice((m & 15) * 8, 8));
                m += dx;
                var e = Products<P>(src, p + (m >> 4) * P.Size, filters.Slice((m & 15) * 8, 8));
                m += dx;
                Simd.Transpose4(ref a, ref b, ref c, ref e);
                P.Store4(_tmp, t + x * P.Size, (a + b + c + e + round) >> 7);
            }
        }
        for (int y = 0, t = 0; y < h; y++, d += ds)
        {
            var f = filters.Slice(my * 8, 8);
            if (my == 0) Copy<S>(dst, d, ds, _tmp, t + 3 * TmpStride, TmpStride, w * P.Size, 1, P.Size); // the tap of 128 does not fit in a signed byte
            else if (w <= 8 || !Avx2.IsSupported) VerticalRow<P, S>(dst, d, t, w, f, max);
            else Vertical<P, S>(dst, d, ds, _tmp, t + 3 * TmpStride, TmpStride, w, 1, f);
            my += dy;
            t += (my >> 4) * TmpStride;
            my &= 15;
        }
    }

    private void VerticalRow<P, S>(byte[] dst, int d, int t, int w, ReadOnlySpan<short> f, int max) where P : struct, IPixel where S : struct, IVp9Store
    {
        for (int x = 0; x < w; x += 4)
        {
            int o = t + x * P.Size;
            var v = Vector128.Create(64);
            for (int k = 0; k < f.Length; k++) v += P.Load4(_tmp, o + k * TmpStride) * f[k];
            v = Vector128.Clamp(v >> 7, Vector128<int>.Zero, Vector128.Create(max));
            if (S.Average) v = (v + P.Load4(dst, d + x * P.Size) + Vector128<int>.One) >> 1;
            P.Store4(dst, d + x * P.Size, v);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Products<P>(byte[] src, int p, ReadOnlySpan<short> f) where P : struct, IPixel
    {
        var v = P.Size == 1 ? Simd.Widen8(Simd.Load8(src, p)) : Simd.Load16(src, p).AsInt16();
        return Simd.MulAddPairs(v, Vector128.Create(f));
    }
}
