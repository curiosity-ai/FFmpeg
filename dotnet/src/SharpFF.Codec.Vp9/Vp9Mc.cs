// Port of the motion compensation functions of libavcodec/vp9dsp_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Vpx;

/// <summary>Whether a prediction replaces the destination or is averaged with it.</summary>
internal interface IVp9Store { static abstract bool Average { get; } }
internal readonly struct Vp9Put : IVp9Store { public static bool Average => false; }
internal readonly struct Vp9Avg : IVp9Store { public static bool Average => true; }

/// <summary>
/// Eight-tap prediction of blocks that are 4 to 64 samples wide. The bilinear filter is expressed as an eight-tap one: tap 3 is 128 - 8 * m
/// and tap 4 is 8 * m, which gives the same rounding.
/// </summary>
internal sealed partial class Vp9Mc
{
    private const int TmpStride = 128;
    /// <summary>Up to 64 + 71 rows of 64 samples of up to 16 bits.</summary>
    private readonly byte[] _tmp = new byte[TmpStride * 136 + 64];

    /// <summary>[filter 0-4][position 16][tap 8]. The table order is smooth, regular, sharp, bilinear, and the four-tap filter that only the encoder searches with.</summary>
    private static readonly short[] Taps = MakeTaps();

    /// <summary>The same as bytes, for the 8 bit functions. The tap of 128 at position 0 does not fit, but is not used.</summary>
    private static readonly byte[] ByteTaps = Array.ConvertAll(Taps, t => (byte)t);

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
        if (P.Size == 1 && Avx2.IsSupported)
        {
            int fx = (filter * 16 + mx) * 8, fy = (filter * 16 + my) * 8;
            if (my == 0) Fused<S, HorOnly>(dst, d, ds, src, s, ss, w, h, fx, fy);
            else if (mx == 0) Fused<S, VerOnly>(dst, d, ds, src, s, ss, w, h, fx, fy);
            else Fused<S, Both>(dst, d, ds, src, s, ss, w, h, fx, fy);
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

    private static void Column8<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int w, int h, ReadOnlySpan<byte> taps) where S : struct, IVp9Store
    {
        if (w <= 8) Column8Narrow<S>(d, ds, s, ss, w, h, taps);
        else if (w == 16) Column8Medium<S>(d, ds, s, ss, h, taps);
        else
            for (int x = 0; x < w; x += 32) Column8Wide<S>(d.Slice(x), ds, s.Slice(x), ss, h, taps);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<sbyte> TapPair(ReadOnlySpan<byte> taps, int i) => Vector256.Create(BinaryPrimitives.ReadInt16LittleEndian(taps.Slice(2 * i))).AsSByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Half(ReadOnlySpan<byte> s) => Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s)).AsByte();

    /// <summary>The filter for 16 samples, given the samples from the first tap on for each half of 8; only the first 4 of each half count if w is 4.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Row(Vector256<byte> v, Vector256<sbyte> k0, Vector256<sbyte> k1, Vector256<sbyte> k2, Vector256<sbyte> k3, int w = 8)
    {
        if (AvxVnni.IsSupported)
        {
            // k0 and k1 hold four taps each
            var round = Vector256.Create(64);
            var a = AvxVnni.MultiplyWideningAndAdd(round, Avx2.Shuffle(v, Vector256.Create((byte)0, 1, 2, 3, 1, 2, 3, 4, 2, 3, 4, 5, 3, 4, 5, 6, 0, 1, 2, 3, 1, 2, 3, 4, 2, 3, 4, 5, 3, 4, 5, 6)), k0);
            a = AvxVnni.MultiplyWideningAndAdd(a, Avx2.Shuffle(v, Vector256.Create((byte)4, 5, 6, 7, 5, 6, 7, 8, 6, 7, 8, 9, 7, 8, 9, 10, 4, 5, 6, 7, 5, 6, 7, 8, 6, 7, 8, 9, 7, 8, 9, 10)), k1);
            if (w == 4) return Avx2.PackSignedSaturate(a, a) >> 7;
            var b = AvxVnni.MultiplyWideningAndAdd(round, Avx2.Shuffle(v, Vector256.Create((byte)4, 5, 6, 7, 5, 6, 7, 8, 6, 7, 8, 9, 7, 8, 9, 10, 4, 5, 6, 7, 5, 6, 7, 8, 6, 7, 8, 9, 7, 8, 9, 10)), k0);
            b = AvxVnni.MultiplyWideningAndAdd(b, Avx2.Shuffle(v, Vector256.Create((byte)8, 9, 10, 11, 9, 10, 11, 12, 10, 11, 12, 13, 11, 12, 13, 14, 8, 9, 10, 11, 9, 10, 11, 12, 10, 11, 12, 13, 11, 12, 13, 14)), k1);
            return Avx2.PackSignedSaturate(a, b) >> 7;
        }
        return Sum(Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, Vector256.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8)), k0),
            Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, Vector256.Create((byte)2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10)), k1),
            Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, Vector256.Create((byte)4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12)), k2),
            Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, Vector256.Create((byte)6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13, 14, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13, 14)), k3));
    }

    /// <summary>The taps as <see cref="Row"/> takes them: four pairs, or two groups of four and nothing else with VNNI.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<sbyte> RowTaps(ReadOnlySpan<byte> taps, int i) => !AvxVnni.IsSupported ? TapPair(taps, i)
        : i < 2 ? Vector256.Create(BinaryPrimitives.ReadInt32LittleEndian(taps.Slice(4 * i))).AsSByte() : default;

    /// <summary>Stores two rows of 8 or 4 samples; the second one has the same address as the first if there is only one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRows<S>(Span<byte> d0, Span<byte> d1, Vector256<short> v, int w) where S : struct, IVp9Store
    {
        var p = Avx2.PackUnsignedSaturate(v, v);
        Vector128<byte> a = p.GetLower(), b = p.GetUpper();
        if (w == 8)
        {
            if (S.Average) (a, b) = (Sse2.Average(a, Half(d0)), Sse2.Average(b, Half(d1)));
            BinaryPrimitives.WriteUInt64LittleEndian(d1, b.AsUInt64().ToScalar());
            BinaryPrimitives.WriteUInt64LittleEndian(d0, a.AsUInt64().ToScalar());
        }
        else
        {
            if (S.Average)
                (a, b) = (Sse2.Average(a, Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(d0)).AsByte()), Sse2.Average(b, Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(d1)).AsByte()));
            BinaryPrimitives.WriteUInt32LittleEndian(d1, b.AsUInt32().ToScalar());
            BinaryPrimitives.WriteUInt32LittleEndian(d0, a.AsUInt32().ToScalar());
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Row8Wide<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int w, int h, ReadOnlySpan<byte> taps) where S : struct, IVp9Store
    {
        Vector256<sbyte> k0 = RowTaps(taps, 0), k1 = RowTaps(taps, 1), k2 = RowTaps(taps, 2), k3 = RowTaps(taps, 3);
        while (true)
        {
            var a = s;
            var o = d;
            for (int x = w; ;)
            {
                // lanes with samples 0-7 | 16-23 and 8-15 | 24-31, which the pack brings into order
                var p = Avx2.PackUnsignedSaturate(Row(Vector256.Create(a), k0, k1, k2, k3), Row(Vector256.Create(a.Slice(8)), k0, k1, k2, k3));
                if (S.Average) p = Avx2.Average(p, Vector256.Create((ReadOnlySpan<byte>)o));
                p.CopyTo(o);
                if ((x -= 32) == 0) break;
                a = a.Slice(32);
                o = o.Slice(32);
            }
            if (--h == 0) return;
            s = s.Slice(ss);
            d = d.Slice(ds);
        }
    }

    /// <summary>Two rows at a time; <paramref name="s"/> is the row of the first tap.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Column8Narrow<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int w, int h, ReadOnlySpan<byte> taps) where S : struct, IVp9Store
    {
        Vector256<sbyte> k0 = TapPair(taps, 0), k1 = TapPair(taps, 1), k2 = TapPair(taps, 2), k3 = TapPair(taps, 3);
        Vector128<byte> r0 = Half(s), r1 = Half(s = s.Slice(ss)), r2 = Half(s = s.Slice(ss)), r3 = Half(s = s.Slice(ss)), r4 = Half(s = s.Slice(ss)), r5 = Half(s = s.Slice(ss)), r6 = Half(s = s.Slice(ss));
        Vector256<byte> a0 = Vector256.Create(Sse2.UnpackLow(r0, r1), Sse2.UnpackLow(r1, r2)), a1 = Vector256.Create(Sse2.UnpackLow(r2, r3), Sse2.UnpackLow(r3, r4));
        var a2 = Vector256.Create(Sse2.UnpackLow(r4, r5), Sse2.UnpackLow(r5, r6));
        while (true)
        {
            s = s.Slice(ss);
            Vector128<byte> r7 = Half(s), r8 = r7;
            var d1 = d;
            if (h > 1)
            {
                s = s.Slice(ss);
                r8 = Half(s);
                d1 = d.Slice(ds);
            }
            var a3 = Vector256.Create(Sse2.UnpackLow(r6, r7), Sse2.UnpackLow(r7, r8));
            StoreRows<S>(d, d1, Sum(Avx2.MultiplyAddAdjacent(a0, k0), Avx2.MultiplyAddAdjacent(a1, k1), Avx2.MultiplyAddAdjacent(a2, k2), Avx2.MultiplyAddAdjacent(a3, k3)), w);
            if ((h -= 2) <= 0) return;
            d = d1.Slice(ds);
            a0 = a1;
            a1 = a2;
            a2 = a3;
            r6 = r8;
        }
    }

    /// <summary>Two rows of 16 samples interleaved.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Zip16(Vector128<byte> a, Vector128<byte> b) => Vector256.Create(Sse2.UnpackLow(a, b), Sse2.UnpackHigh(a, b));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Column8Medium<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int h, ReadOnlySpan<byte> taps) where S : struct, IVp9Store
    {
        Vector256<sbyte> k0 = TapPair(taps, 0), k1 = TapPair(taps, 1), k2 = TapPair(taps, 2), k3 = TapPair(taps, 3);
        Vector128<byte> r0 = Vector128.Create(s), r1 = Vector128.Create(s = s.Slice(ss)), r2 = Vector128.Create(s = s.Slice(ss)), r3 = Vector128.Create(s = s.Slice(ss));
        Vector128<byte> r4 = Vector128.Create(s = s.Slice(ss)), r5 = Vector128.Create(s = s.Slice(ss)), r6 = Vector128.Create(s = s.Slice(ss));
        Vector256<byte> p0 = Zip16(r0, r1), p1 = Zip16(r1, r2), p2 = Zip16(r2, r3), p3 = Zip16(r3, r4), p4 = Zip16(r4, r5), p5 = Zip16(r5, r6);
        while (true)
        {
            s = s.Slice(ss);
            var r7 = Vector128.Create(s);
            var p6 = Zip16(r6, r7);
            var r = Sum(Avx2.MultiplyAddAdjacent(p0, k0), Avx2.MultiplyAddAdjacent(p2, k1), Avx2.MultiplyAddAdjacent(p4, k2), Avx2.MultiplyAddAdjacent(p6, k3));
            var v = Sse2.PackUnsignedSaturate(r.GetLower(), r.GetUpper());
            if (S.Average) v = Sse2.Average(v, Vector128.Create((ReadOnlySpan<byte>)d));
            v.CopyTo(d);
            if (--h == 0) return;
            d = d.Slice(ds);
            r6 = r7;
            p0 = p1;
            p1 = p2;
            p2 = p3;
            p3 = p4;
            p4 = p5;
            p5 = p6;
        }
    }

    /// <summary>32 samples per row.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Column8Wide<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int h, ReadOnlySpan<byte> taps) where S : struct, IVp9Store
    {
        Vector256<sbyte> k0 = TapPair(taps, 0), k1 = TapPair(taps, 1), k2 = TapPair(taps, 2), k3 = TapPair(taps, 3);
        Vector256<byte> r0 = Vector256.Create(s), r1 = Vector256.Create(s = s.Slice(ss)), r2 = Vector256.Create(s = s.Slice(ss)), r3 = Vector256.Create(s = s.Slice(ss));
        Vector256<byte> r4 = Vector256.Create(s = s.Slice(ss)), r5 = Vector256.Create(s = s.Slice(ss)), r6 = Vector256.Create(s = s.Slice(ss));
        while (true)
        {
            s = s.Slice(ss);
            var r7 = Vector256.Create(s);
            var lo = Sum(Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r0, r1), k0), Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r2, r3), k1),
                Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r4, r5), k2), Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r6, r7), k3));
            var hi = Sum(Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r0, r1), k0), Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r2, r3), k1),
                Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r4, r5), k2), Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r6, r7), k3));
            var v = Avx2.PackUnsignedSaturate(lo, hi);
            if (S.Average) v = Avx2.Average(v, Vector256.Create((ReadOnlySpan<byte>)d));
            v.CopyTo(d);
            if (--h == 0) return;
            d = d.Slice(ds);
            r0 = r1;
            r1 = r2;
            r2 = r3;
            r3 = r4;
            r4 = r5;
            r5 = r6;
            r6 = r7;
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
        else Horizontal8<S>(dst, d, ds, src, s, ss, w, h, taps);
    }

    private static void Vertical<P, S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, ReadOnlySpan<short> taps)
        where P : struct, IPixel where S : struct, IVp9Store
    {
        if (P.Size == 2) Vertical16<P, S>(dst, d, ds, src, s, ss, w, h, taps);
        else if (!Ssse3.IsSupported) Scalar<P, S>(dst, d, ds, src, s, ss, w, h, taps, ss);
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
    private static Vector128<short> Filter8<P>(Vector128<short> l0, Vector128<short> h0, Vector128<short> l1, Vector128<short> h1,
        Vector128<short> l2, Vector128<short> h2, Vector128<short> l3, Vector128<short> h3,
        Vector128<short> k0, Vector128<short> k1, Vector128<short> k2, Vector128<short> k3) where P : struct, IPixel =>
        Finish<P>(Simd.MulAddPairs(l0, k0) + Simd.MulAddPairs(l1, k1) + (Simd.MulAddPairs(l2, k2) + Simd.MulAddPairs(l3, k3)),
            Simd.MulAddPairs(h0, k0) + Simd.MulAddPairs(h1, k1) + (Simd.MulAddPairs(h2, k2) + Simd.MulAddPairs(h3, k3)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Filter16<P>(Vector256<short> l0, Vector256<short> h0, Vector256<short> l1, Vector256<short> h1,
        Vector256<short> l2, Vector256<short> h2, Vector256<short> l3, Vector256<short> h3,
        Vector256<short> k0, Vector256<short> k1, Vector256<short> k2, Vector256<short> k3) where P : struct, IPixel =>
        Finish<P>(Avx2.MultiplyAddAdjacent(l0, k0) + Avx2.MultiplyAddAdjacent(l1, k1) + (Avx2.MultiplyAddAdjacent(l2, k2) + Avx2.MultiplyAddAdjacent(l3, k3)),
            Avx2.MultiplyAddAdjacent(h0, k0) + Avx2.MultiplyAddAdjacent(h1, k1) + (Avx2.MultiplyAddAdjacent(h2, k2) + Avx2.MultiplyAddAdjacent(h3, k3)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Pair16(ReadOnlySpan<short> taps, int i) => (ushort)taps[2 * i] | taps[2 * i + 1] << 16;

    /// <summary>Rounds the sums for the even and the odd samples, and brings them together. They fit into 16 bits after the shift.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Merge<P>(Vector128<int> even, Vector128<int> odd) where P : struct, IPixel
    {
        var round = Vector128.Create(64);
        var v = (((even + round) >> 7) & Vector128.Create(0xFFFF)) | (((odd + round) << 9) & Vector128.Create(unchecked((int)0xFFFF0000)));
        return Vector128.Min(Vector128.Max(v.AsInt16(), Vector128<short>.Zero), Vector128.Create((short)((1 << P.Depth) - 1))).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Merge<P>(Vector256<int> even, Vector256<int> odd) where P : struct, IPixel
    {
        var round = Vector256.Create(64);
        var v = Avx2.Blend(((even + round) >> 7).AsInt16(), ((odd + round) << 9).AsInt16(), 0xAA);
        return Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), Vector256.Create((short)((1 << P.Depth) - 1))).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> Merge<P>(Vector512<int> even, Vector512<int> odd) where P : struct, IPixel
    {
        var round = Vector512.Create(64);
        var v = Vector512.ConditionalSelect(Vector512.Create(0xFFFF), (even + round) >> 7, (odd + round) << 9).AsInt16();
        return Vector512.Min(Vector512.Max(v, Vector512<short>.Zero), Vector512.Create((short)((1 << P.Depth) - 1))).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<short> Load64(byte[] a, int i) => Vector512.Create(new ReadOnlySpan<byte>(a, i, 64)).AsInt16();

    /// <summary>The samples from each tap on are already pairs for every second sample, so nothing has to be interleaved.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Horizontal16<P, S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, ReadOnlySpan<short> taps)
        where P : struct, IPixel where S : struct, IVp9Store
    {
        if (w >= 32 && Vector512.IsHardwareAccelerated && Avx512BW.IsSupported)
        {
            Vector512<short> k0 = Vector512.Create(Pair16(taps, 0)).AsInt16(), k1 = Vector512.Create(Pair16(taps, 1)).AsInt16();
            Vector512<short> k2 = Vector512.Create(Pair16(taps, 2)).AsInt16(), k3 = Vector512.Create(Pair16(taps, 3)).AsInt16();
            for (; h > 0; h--, d += ds, s += ss)
                for (int x = 0; x < 2 * w; x += 64)
                {
                    int p = s + x;
                    var v = Merge<P>(
                        Avx512BW.MultiplyAddAdjacent(Load64(src, p - 6), k0) + Avx512BW.MultiplyAddAdjacent(Load64(src, p - 2), k1)
                            + (Avx512BW.MultiplyAddAdjacent(Load64(src, p + 2), k2) + Avx512BW.MultiplyAddAdjacent(Load64(src, p + 6), k3)),
                        Avx512BW.MultiplyAddAdjacent(Load64(src, p - 4), k0) + Avx512BW.MultiplyAddAdjacent(Load64(src, p), k1)
                            + (Avx512BW.MultiplyAddAdjacent(Load64(src, p + 4), k2) + Avx512BW.MultiplyAddAdjacent(Load64(src, p + 8), k3)));
                    if (S.Average) v = Avx512BW.Average(v.AsUInt16(), Load64(dst, d + x).AsUInt16()).AsByte();
                    v.CopyTo(new Span<byte>(dst, d + x, 64));
                }
            return;
        }
        if (w >= 16 && Avx2.IsSupported)
        {
            Vector256<short> k0 = Vector256.Create(Pair16(taps, 0)).AsInt16(), k1 = Vector256.Create(Pair16(taps, 1)).AsInt16();
            Vector256<short> k2 = Vector256.Create(Pair16(taps, 2)).AsInt16(), k3 = Vector256.Create(Pair16(taps, 3)).AsInt16();
            for (; h > 0; h--, d += ds, s += ss)
                for (int x = 0; x < 2 * w; x += 32)
                {
                    int p = s + x;
                    var v = Merge<P>(
                        Avx2.MultiplyAddAdjacent(Load32(src, p - 6).AsInt16(), k0) + Avx2.MultiplyAddAdjacent(Load32(src, p - 2).AsInt16(), k1)
                            + (Avx2.MultiplyAddAdjacent(Load32(src, p + 2).AsInt16(), k2) + Avx2.MultiplyAddAdjacent(Load32(src, p + 6).AsInt16(), k3)),
                        Avx2.MultiplyAddAdjacent(Load32(src, p - 4).AsInt16(), k0) + Avx2.MultiplyAddAdjacent(Load32(src, p).AsInt16(), k1)
                            + (Avx2.MultiplyAddAdjacent(Load32(src, p + 4).AsInt16(), k2) + Avx2.MultiplyAddAdjacent(Load32(src, p + 8).AsInt16(), k3)));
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
                    var v = Merge<P>(
                        Simd.MulAddPairs(Simd.Load16(src, p - 6).AsInt16(), k0) + Simd.MulAddPairs(Simd.Load16(src, p - 2).AsInt16(), k1)
                            + (Simd.MulAddPairs(Simd.Load16(src, p + 2).AsInt16(), k2) + Simd.MulAddPairs(Simd.Load16(src, p + 6).AsInt16(), k3)),
                        Simd.MulAddPairs(Simd.Load16(src, p - 4).AsInt16(), k0) + Simd.MulAddPairs(Simd.Load16(src, p).AsInt16(), k1)
                            + (Simd.MulAddPairs(Simd.Load16(src, p + 4).AsInt16(), k2) + Simd.MulAddPairs(Simd.Load16(src, p + 8).AsInt16(), k3)));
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

    /// <summary>Two rows at a time: the pairs of rows are used again two rows later.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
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
                Vector256<short> r4 = Load32(src, p + 4 * ss).AsInt16(), r5 = Load32(src, p + 5 * ss).AsInt16(), last = Load32(src, p + 6 * ss).AsInt16();
                Vector256<short> l0 = Avx2.UnpackLow(r0, r1), h0 = Avx2.UnpackHigh(r0, r1), l2 = Avx2.UnpackLow(r2, r3), h2 = Avx2.UnpackHigh(r2, r3), l4 = Avx2.UnpackLow(r4, r5), h4 = Avx2.UnpackHigh(r4, r5);
                Vector256<short> l1 = Avx2.UnpackLow(r1, r2), h1 = Avx2.UnpackHigh(r1, r2), l3 = Avx2.UnpackLow(r3, r4), h3 = Avx2.UnpackHigh(r3, r4), l5 = Avx2.UnpackLow(r5, last), h5 = Avx2.UnpackHigh(r5, last);
                p += 7 * ss;
                for (int y = h; ;)
                {
                    var r7 = Load32(src, p).AsInt16();
                    Vector256<short> l6 = Avx2.UnpackLow(last, r7), h6 = Avx2.UnpackHigh(last, r7);
                    var v = Filter16<P>(l0, h0, l2, h2, l4, h4, l6, h6, k0, k1, k2, k3).AsByte();
                    if (S.Average) v = Average32(v, Load32(dst, o), 2);
                    Store32(dst, o, v);
                    if (y == 1) break;
                    last = Load32(src, p + ss).AsInt16();
                    Vector256<short> l7 = Avx2.UnpackLow(r7, last), h7 = Avx2.UnpackHigh(r7, last);
                    v = Filter16<P>(l1, h1, l3, h3, l5, h5, l7, h7, k0, k1, k2, k3).AsByte();
                    if (S.Average) v = Average32(v, Load32(dst, o + ds), 2);
                    Store32(dst, o + ds, v);
                    if ((y -= 2) == 0) break;
                    p += 2 * ss;
                    o += 2 * ds;
                    (l0, h0, l2, h2, l4, h4) = (l2, h2, l4, h4, l6, h6);
                    (l1, h1, l3, h3, l5, h5) = (l3, h3, l5, h5, l7, h7);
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
                Vector128<short> r4 = Simd.Load16(src, p + 4 * ss).AsInt16(), r5 = Simd.Load16(src, p + 5 * ss).AsInt16(), last = Simd.Load16(src, p + 6 * ss).AsInt16();
                Vector128<short> l0 = Simd.ZipLow(r0, r1), h0 = Simd.ZipHigh(r0, r1), l2 = Simd.ZipLow(r2, r3), h2 = Simd.ZipHigh(r2, r3), l4 = Simd.ZipLow(r4, r5), h4 = Simd.ZipHigh(r4, r5);
                Vector128<short> l1 = Simd.ZipLow(r1, r2), h1 = Simd.ZipHigh(r1, r2), l3 = Simd.ZipLow(r3, r4), h3 = Simd.ZipHigh(r3, r4), l5 = Simd.ZipLow(r5, last), h5 = Simd.ZipHigh(r5, last);
                p += 7 * ss;
                for (int y = h; ;)
                {
                    var r7 = Simd.Load16(src, p).AsInt16();
                    Vector128<short> l6 = Simd.ZipLow(last, r7), h6 = Simd.ZipHigh(last, r7);
                    StoreRow<S>(dst, o, Filter8<P>(l0, h0, l2, h2, l4, h4, l6, h6, k0, k1, k2, k3).AsByte(), w);
                    if (y == 1) break;
                    last = Simd.Load16(src, p + ss).AsInt16();
                    Vector128<short> l7 = Simd.ZipLow(r7, last), h7 = Simd.ZipHigh(r7, last);
                    StoreRow<S>(dst, o + ds, Filter8<P>(l1, h1, l3, h3, l5, h5, l7, h7, k0, k1, k2, k3).AsByte(), w);
                    if ((y -= 2) == 0) break;
                    p += 2 * ss;
                    o += 2 * ds;
                    (l0, h0, l2, h2, l4, h4) = (l2, h2, l4, h4, l6, h6);
                    (l1, h1, l3, h3, l5, h5) = (l3, h3, l5, h5, l7, h7);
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
            else if (P.Size == 1) Column8<S>(dst.AsSpan(d), ds, _tmp.AsSpan(t), TmpStride, w, 1, ByteTaps.AsSpan(filter * 128 + my * 8, 8));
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
