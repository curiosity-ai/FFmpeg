// SIMD versions of the inverse transforms of libavcodec/hevc/dsp_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Hevc;

/// <summary>
/// Partial butterflies on 8 columns at a time: two rows are interleaved into one vector of 16 bit pairs, so that one pmaddwd
/// gives the contribution of both rows to 8 columns.
/// </summary>
internal static partial class HevcTransform
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Row(short[] c, int i) => Vector128.Create(new ReadOnlySpan<short>(c, i, 8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PutRow(short[] c, int i, Vector128<short> v) => v.CopyTo(new Span<short>(c, i, 8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Zip(Vector128<short> a, Vector128<short> b) => Vector256.Create(Sse2.UnpackLow(a, b), Sse2.UnpackHigh(a, b));

    /// <summary>x * a + y * b for the pairs (x, y) of <paramref name="v"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> M(Vector256<short> v, int a, int b) => Avx2.MultiplyAddAdjacent(v, Vector256.Create((a & 0xFFFF) | (b << 16)).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Pack(Vector256<int> v, int shift)
    {
        v >>= shift;
        return Sse2.PackSignedSaturate(v.GetLower(), v.GetUpper());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> M(Vector128<short> v, int a, int b) => Sse2.MultiplyAddAdjacent(v, Vector128.Create((a & 0xFFFF) | (b << 16)).AsInt16());

    private static void Dst4Sse(short[] c, int depth)
    {
        var a = Vector128.Create(new ReadOnlySpan<short>(c, 0, 8));
        var b = Vector128.Create(new ReadOnlySpan<short>(c, 8, 8));
        for (int pass = 0; pass < 2; pass++)
        {
            int shift = pass == 0 ? 7 : 20 - depth;
            var add = Vector128.Create(1 << (shift - 1));
            Vector128<short> s01, s23;
            if (pass == 0)
            {
                s01 = Sse2.UnpackLow(a, Sse2.ShiftRightLogical128BitLane(a, 8));
                s23 = Sse2.UnpackLow(b, Sse2.ShiftRightLogical128BitLane(b, 8));
            }
            else
            {
                // rows become columns: pairs of a row are adjacent already
                s01 = Sse.Shuffle(a.AsSingle(), b.AsSingle(), 0x88).AsInt16();
                s23 = Sse.Shuffle(a.AsSingle(), b.AsSingle(), 0xDD).AsInt16();
            }
            var o0 = (M(s01, 29, 74) + M(s23, 84, 55) + add) >> shift;
            var o1 = (M(s01, 55, 74) + M(s23, -29, -84) + add) >> shift;
            var o2 = (M(s01, 74, 0) + M(s23, -74, 74) + add) >> shift;
            var o3 = (M(s01, 84, -74) + M(s23, 55, -29) + add) >> shift;
            if (pass == 1) Simd.Transpose4(ref o0, ref o1, ref o2, ref o3);
            a = Sse2.PackSignedSaturate(o0, o1);
            b = Sse2.PackSignedSaturate(o2, o3);
        }
        a.CopyTo(new Span<short>(c, 0, 8));
        b.CopyTo(new Span<short>(c, 8, 8));
    }

    private static void Idct4Sse(short[] c, int depth)
    {
        var a = Vector128.Create(new ReadOnlySpan<short>(c, 0, 8));
        var b = Vector128.Create(new ReadOnlySpan<short>(c, 8, 8));
        for (int pass = 0; pass < 2; pass++)
        {
            int shift = pass == 0 ? 7 : 20 - depth;
            var add = Vector128.Create(1 << (shift - 1));
            Vector128<short> s02, s13;
            if (pass == 0)
            {
                s02 = Sse2.UnpackLow(a, b);
                s13 = Sse2.UnpackHigh(a, b);
            }
            else
            {
                // a = rows 0, 1; b = rows 2, 3: gather columns (0, 2) and (1, 3) of every row
                var s = Vector128.Create((byte)0, 1, 4, 5, 8, 9, 12, 13, 2, 3, 6, 7, 10, 11, 14, 15);
                var sa = Ssse3.Shuffle(a.AsByte(), s).AsInt64();
                var sb = Ssse3.Shuffle(b.AsByte(), s).AsInt64();
                s02 = Sse2.UnpackLow(sa, sb).AsInt16();
                s13 = Sse2.UnpackHigh(sa, sb).AsInt16();
            }
            Vector128<int> e0 = M(s02, 64, 64) + add, e1 = M(s02, 64, -64) + add, o0 = M(s13, 83, 36), o1 = M(s13, 36, -83);
            Vector128<int> r0 = (e0 + o0) >> shift, r1 = (e1 + o1) >> shift, r2 = (e1 - o1) >> shift, r3 = (e0 - o0) >> shift;
            if (pass == 1) Simd.Transpose4(ref r0, ref r1, ref r2, ref r3);
            a = Sse2.PackSignedSaturate(r0, r1);
            b = Sse2.PackSignedSaturate(r2, r3);
        }
        a.CopyTo(new Span<short>(c, 0, 8));
        b.CopyTo(new Span<short>(c, 8, 8));
    }

    private static void Idct8Avx2(short[] c, int depth)
    {
        Vector128<short> r0 = Row(c, 0), r1 = Row(c, 8), r2 = Row(c, 16), r3 = Row(c, 24), r4 = Row(c, 32), r5 = Row(c, 40), r6 = Row(c, 48), r7 = Row(c, 56);
        for (int pass = 0; pass < 2; pass++)
        {
            int shift = pass == 0 ? 7 : 20 - depth;
            var add = Vector256.Create(1 << (shift - 1));
            Vector256<short> p13 = Zip(r1, r3), p57 = Zip(r5, r7), p04 = Zip(r0, r4), p26 = Zip(r2, r6);
            Vector256<int> ee0 = M(p04, 64, 64) + add, ee1 = M(p04, 64, -64) + add, eo0 = M(p26, 83, 36), eo1 = M(p26, 36, -83);
            Vector256<int> e0 = ee0 + eo0, e1 = ee1 + eo1, e2 = ee1 - eo1, e3 = ee0 - eo0;
            var o0 = M(p13, 89, 75) + M(p57, 50, 18);
            var o1 = M(p13, 75, -18) + M(p57, -89, -50);
            var o2 = M(p13, 50, -89) + M(p57, 18, 75);
            var o3 = M(p13, 18, -50) + M(p57, 75, -89);
            r0 = Pack(e0 + o0, shift);
            r1 = Pack(e1 + o1, shift);
            r2 = Pack(e2 + o2, shift);
            r3 = Pack(e3 + o3, shift);
            r4 = Pack(e3 - o3, shift);
            r5 = Pack(e2 - o2, shift);
            r6 = Pack(e1 - o1, shift);
            r7 = Pack(e0 - o0, shift);
            Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        }
        PutRow(c, 0, r0);
        PutRow(c, 8, r1);
        PutRow(c, 16, r2);
        PutRow(c, 24, r3);
        PutRow(c, 32, r4);
        PutRow(c, 40, r5);
        PutRow(c, 48, r6);
        PutRow(c, 56, r7);
    }

    /// <summary>Transposes the 8x8 block at <paramref name="i"/> into <paramref name="d"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(Span<Vector128<short>> r, int i, Span<short> d, int stride)
    {
        r = r.Slice(i, 8);
        Vector128<short> r0 = r[0], r1 = r[1], r2 = r[2], r3 = r[3], r4 = r[4], r5 = r[5], r6 = r[6], r7 = r[7];
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        d = d[..(7 * stride + 8)];
        r0.CopyTo(d);
        r1.CopyTo(d[stride..]);
        r2.CopyTo(d[(2 * stride)..]);
        r3.CopyTo(d[(3 * stride)..]);
        r4.CopyTo(d[(4 * stride)..]);
        r5.CopyTo(d[(5 * stride)..]);
        r6.CopyTo(d[(6 * stride)..]);
        r7.CopyTo(d[(7 * stride)..]);
    }

    /// <summary>Both passes of the 16 and 32 point transforms. Coefficients are only at x &lt; colLimit and y &lt; colLimit + 4.</summary>
    private static void IdctLarge(short[] c, int log2, int colLimit, int depth)
    {
        int size = 1 << log2, cols = Math.Min((colLimit + 7) & ~7, size), rows = Math.Min(colLimit + 4, size);
        Span<short> t = stackalloc short[32 * 32];
        Span<Vector128<short>> v = stackalloc Vector128<short>[32];
        // first pass: columns; the result is stored transposed
        for (int x = 0; x < cols; x += 8)
        {
            if (log2 == 4) Pass16(c, x, 16, rows, 7, v);
            else Pass32(c, x, rows, 7, v);
            for (int y = 0; y < size; y += 8) Transpose(v, y, t[((x << log2) + y)..], size);
        }
        for (int y = 0; y < size; y += 8)
        {
            if (log2 == 4) Pass16(t, y, 16, cols, 20 - depth, v);
            else Pass32(t, y, cols, 20 - depth, v);
            for (int x = 0; x < size; x += 8) Transpose(v, x, c.AsSpan((y << log2) + x), size);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> ZipRows(ReadOnlySpan<short> c, int a, int b) => Zip(Vector128.Create(c.Slice(a, 8)), Vector128.Create(c.Slice(b, 8)));

    /// <summary>A row paired with zeros.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> ZipRow(ReadOnlySpan<short> c, int a) => Zip(Vector128.Create(c.Slice(a, 8)), Vector128<short>.Zero);

    /// <summary>16 point transform of 8 columns at x, with <paramref name="step"/> samples between used rows; only the first <paramref name="rows"/> are not zero.</summary>
    private static void Pass16(ReadOnlySpan<short> c, int x, int step, int rows, int shift, Span<Vector128<short>> v)
    {
        v = v[..16];
        var add = Vector256.Create(1 << (shift - 1));
        Vector256<short> p13 = ZipRows(c, x + step, x + 3 * step), p57 = ZipRows(c, x + 5 * step, x + 7 * step);
        var o0 = M(p13, 90, 87) + M(p57, 80, 70);
        var o1 = M(p13, 87, 57) + M(p57, 9, -43);
        var o2 = M(p13, 80, 9) + M(p57, -70, -87);
        var o3 = M(p13, 70, -43) + M(p57, -87, 9);
        var o4 = M(p13, 57, -80) + M(p57, -25, 90);
        var o5 = M(p13, 43, -90) + M(p57, 57, 25);
        var o6 = M(p13, 25, -70) + M(p57, 90, -80);
        var o7 = M(p13, 9, -25) + M(p57, 43, -57);
        Vector256<short> p26 = ZipRows(c, x + 2 * step, x + 6 * step), p04 = ZipRows(c, x, x + 4 * step);
        Vector256<int> eo0 = M(p26, 89, 75), eo1 = M(p26, 75, -18), eo2 = M(p26, 50, -89), eo3 = M(p26, 18, -50);
        Vector256<int> eee0 = M(p04, 64, 0) + add, eee1 = eee0, eeo0 = M(p04, 0, 83), eeo1 = M(p04, 0, 36);
        if (rows > 8)
        {
            Vector256<short> p911 = ZipRows(c, x + 9 * step, x + 11 * step), p1315 = ZipRows(c, x + 13 * step, x + 15 * step);
            o0 += M(p911, 57, 43) + M(p1315, 25, 9);
            o1 += M(p911, -80, -90) + M(p1315, -70, -25);
            o2 += M(p911, -25, 57) + M(p1315, 90, 43);
            o3 += M(p911, 90, 25) + M(p1315, -80, -57);
            o4 += M(p911, -9, -87) + M(p1315, 43, 70);
            o5 += M(p911, -87, 70) + M(p1315, 9, -80);
            o6 += M(p911, 43, 9) + M(p1315, -57, 87);
            o7 += M(p911, 70, -80) + M(p1315, 87, -90);
            Vector256<short> p1014 = ZipRows(c, x + 10 * step, x + 14 * step), p812 = ZipRows(c, x + 8 * step, x + 12 * step);
            eo0 += M(p1014, 50, 18);
            eo1 += M(p1014, -89, -50);
            eo2 += M(p1014, 18, 75);
            eo3 += M(p1014, 75, -89);
            var e8 = M(p812, 64, 0);
            eee0 += e8;
            eee1 -= e8;
            eeo0 += M(p812, 0, 36);
            eeo1 -= M(p812, 0, 83);
        }
        Vector256<int> ee0 = eee0 + eeo0, ee1 = eee1 + eeo1, ee2 = eee1 - eeo1, ee3 = eee0 - eeo0;
        Vector256<int> e0 = ee0 + eo0, e1 = ee1 + eo1, e2 = ee2 + eo2, e3 = ee3 + eo3, e4 = ee3 - eo3, e5 = ee2 - eo2, e6 = ee1 - eo1, e7 = ee0 - eo0;
        v[15] = Pack(e0 - o0, shift);
        v[0] = Pack(e0 + o0, shift);
        v[1] = Pack(e1 + o1, shift);
        v[2] = Pack(e2 + o2, shift);
        v[3] = Pack(e3 + o3, shift);
        v[4] = Pack(e4 + o4, shift);
        v[5] = Pack(e5 + o5, shift);
        v[6] = Pack(e6 + o6, shift);
        v[7] = Pack(e7 + o7, shift);
        v[8] = Pack(e7 - o7, shift);
        v[9] = Pack(e6 - o6, shift);
        v[10] = Pack(e5 - o5, shift);
        v[11] = Pack(e4 - o4, shift);
        v[12] = Pack(e3 - o3, shift);
        v[13] = Pack(e2 - o2, shift);
        v[14] = Pack(e1 - o1, shift);
    }

    /// <summary>Number of groups of four rows that may contain coefficients; the 32 point transform is compiled for each.</summary>
    private interface IRows
    {
        static abstract int N { get; }
    }

    private readonly struct Rows8 : IRows
    {
        public static int N => 2;
    }

    private readonly struct Rows12 : IRows
    {
        public static int N => 3;
    }

    private readonly struct Rows24 : IRows
    {
        public static int N => 6;
    }

    private readonly struct Rows28 : IRows
    {
        public static int N => 7;
    }

    private readonly struct Rows32 : IRows
    {
        public static int N => 8;
    }

    /// <summary>32 point transform of 8 columns; the first <paramref name="rows"/> rows may contain coefficients.</summary>
    private static void Pass32(ReadOnlySpan<short> c, int x, int rows, int shift, Span<Vector128<short>> v)
    {
        switch ((rows + 3) >> 2)
        {
            case <= 2: Pass32<Rows8>(c, x, shift, v); break;
            case 3: Pass32<Rows12>(c, x, shift, v); break;
            case <= 6: Pass32<Rows24>(c, x, shift, v); break;
            case 7: Pass32<Rows28>(c, x, shift, v); break;
            default: Pass32<Rows32>(c, x, shift, v); break;
        }
    }

    private static void Pass32<R>(ReadOnlySpan<short> c, int x, int shift, Span<Vector128<short>> v) where R : struct, IRows
    {
        Span<Vector256<int>> e = stackalloc Vector256<int>[16];
        c = c[x..];
        Even32<R>(c, 1 << (shift - 1), e);
        Odd32<R>(c, e, shift, v);
    }

    /// <summary>The sums of the even rows for outputs 0 to 15.</summary>
    private static void Even32<R>(ReadOnlySpan<short> c, int round, Span<Vector256<int>> e) where R : struct, IRows
    {
        e = e[..16];
        c = c[..(R.N > 7 ? 30 * 32 + 8 : R.N > 6 ? 28 * 32 + 8 : R.N > 3 ? 24 * 32 + 8 : 16 * 32 + 8)];
        var add = Vector256.Create(round);
        // rows 0, 16 and 8, 24; without rows above 16 the second of a pair is zero
        Vector256<short> p0 = R.N > 4 ? ZipRows(c, 0, 16 * 32) : ZipRow(c, 0), p1 = R.N > 6 ? ZipRows(c, 8 * 32, 24 * 32) : ZipRow(c, 8 * 32);
        Vector256<int> ee0 = M(p0, 64, 64) + add, ee1 = M(p0, 64, -64) + add, eo0 = Vector256<int>.Zero, eo1 = Vector256<int>.Zero;
        if (R.N > 2)
        {
            eo0 = M(p1, 83, 36);
            eo1 = M(p1, 36, -83);
        }
        Vector256<int> a0 = ee0 + eo0, a1 = ee1 + eo1, a2 = ee1 - eo1, a3 = ee0 - eo0;
        // rows 4, 12, 20, 28
        Vector256<short> q0 = R.N > 3 ? ZipRows(c, 4 * 32, 12 * 32) : ZipRow(c, 4 * 32), q1 = R.N > 7 ? ZipRows(c, 20 * 32, 28 * 32) : R.N > 5 ? ZipRow(c, 20 * 32) : default;
        Vector256<int> o0 = M(q0, 89, 75), o1 = M(q0, 75, -18), o2 = M(q0, 50, -89), o3 = M(q0, 18, -50);
        if (R.N > 5)
        {
            o0 += M(q1, 50, 18);
            o1 += M(q1, -89, -50);
            o2 += M(q1, 18, 75);
            o3 += M(q1, 75, -89);
        }
        Vector256<int> b0 = a0 + o0, b1 = a1 + o1, b2 = a2 + o2, b3 = a3 + o3, b4 = a3 - o3, b5 = a2 - o2, b6 = a1 - o1, b7 = a0 - o0;
        // rows 2, 6, 10, ...
        Vector256<short> r0 = ZipRows(c, 2 * 32, 6 * 32), r1 = R.N > 3 ? ZipRows(c, 10 * 32, 14 * 32) : R.N > 2 ? ZipRow(c, 10 * 32) : default;
        Vector256<short> r2 = R.N > 4 ? ZipRows(c, 18 * 32, 22 * 32) : default, r3 = R.N > 7 ? ZipRows(c, 26 * 32, 30 * 32) : R.N > 6 ? ZipRow(c, 26 * 32) : default;
        var s0 = M(r0, 90, 87);
        if (R.N > 2) s0 += M(r1, 80, 70);
        if (R.N > 4) s0 += M(r2, 57, 43);
        if (R.N > 6) s0 += M(r3, 25, 9);
        e[0] = b0 + s0;
        e[15] = b0 - s0;
        var s1 = M(r0, 87, 57);
        if (R.N > 2) s1 += M(r1, 9, -43);
        if (R.N > 4) s1 += M(r2, -80, -90);
        if (R.N > 6) s1 += M(r3, -70, -25);
        e[1] = b1 + s1;
        e[14] = b1 - s1;
        var s2 = M(r0, 80, 9);
        if (R.N > 2) s2 += M(r1, -70, -87);
        if (R.N > 4) s2 += M(r2, -25, 57);
        if (R.N > 6) s2 += M(r3, 90, 43);
        e[2] = b2 + s2;
        e[13] = b2 - s2;
        var s3 = M(r0, 70, -43);
        if (R.N > 2) s3 += M(r1, -87, 9);
        if (R.N > 4) s3 += M(r2, 90, 25);
        if (R.N > 6) s3 += M(r3, -80, -57);
        e[3] = b3 + s3;
        e[12] = b3 - s3;
        var s4 = M(r0, 57, -80);
        if (R.N > 2) s4 += M(r1, -25, 90);
        if (R.N > 4) s4 += M(r2, -9, -87);
        if (R.N > 6) s4 += M(r3, 43, 70);
        e[4] = b4 + s4;
        e[11] = b4 - s4;
        var s5 = M(r0, 43, -90);
        if (R.N > 2) s5 += M(r1, 57, 25);
        if (R.N > 4) s5 += M(r2, -87, 70);
        if (R.N > 6) s5 += M(r3, 9, -80);
        e[5] = b5 + s5;
        e[10] = b5 - s5;
        var s6 = M(r0, 25, -70);
        if (R.N > 2) s6 += M(r1, 90, -80);
        if (R.N > 4) s6 += M(r2, 43, 9);
        if (R.N > 6) s6 += M(r3, -57, 87);
        e[6] = b6 + s6;
        e[9] = b6 - s6;
        var s7 = M(r0, 9, -25);
        if (R.N > 2) s7 += M(r1, 43, -57);
        if (R.N > 4) s7 += M(r2, 70, -80);
        if (R.N > 6) s7 += M(r3, 87, -90);
        e[7] = b7 + s7;
        e[8] = b7 - s7;
    }

    /// <summary>Adds the odd rows.</summary>
    private static void Odd32<R>(ReadOnlySpan<short> c, ReadOnlySpan<Vector256<int>> e, int shift, Span<Vector128<short>> v) where R : struct, IRows
    {
        e = e[..16];
        v = v[..32];
        c = c[..((4 * R.N - 1) * 32 + 8)];
        Vector256<short> p0 = ZipRows(c, 1 * 32, 3 * 32), p1 = ZipRows(c, 5 * 32, 7 * 32);
        Vector256<short> p2 = R.N > 2 ? ZipRows(c, 9 * 32, 11 * 32) : default;
        Vector256<short> p3 = R.N > 3 ? ZipRows(c, 13 * 32, 15 * 32) : default;
        Vector256<short> p4 = R.N > 4 ? ZipRows(c, 17 * 32, 19 * 32) : default;
        Vector256<short> p5 = R.N > 5 ? ZipRows(c, 21 * 32, 23 * 32) : default;
        Vector256<short> p6 = R.N > 6 ? ZipRows(c, 25 * 32, 27 * 32) : default;
        Vector256<short> p7 = R.N > 7 ? ZipRows(c, 29 * 32, 31 * 32) : default;
        Vector256<int> o, a;
        o = M(p0, 90, 90) + M(p1, 88, 85);
        if (R.N > 2) o += M(p2, 82, 78);
        if (R.N > 3) o += M(p3, 73, 67) + M(p4, 61, 54) + M(p5, 46, 38);
        if (R.N > 6) o += M(p6, 31, 22);
        if (R.N > 7) o += M(p7, 13, 4);
        a = e[0];
        v[0] = Pack(a + o, shift);
        v[31] = Pack(a - o, shift);
        o = M(p0, 90, 82) + M(p1, 67, 46);
        if (R.N > 2) o += M(p2, 22, -4);
        if (R.N > 3) o += M(p3, -31, -54) + M(p4, -73, -85) + M(p5, -90, -88);
        if (R.N > 6) o += M(p6, -78, -61);
        if (R.N > 7) o += M(p7, -38, -13);
        a = e[1];
        v[1] = Pack(a + o, shift);
        v[30] = Pack(a - o, shift);
        o = M(p0, 88, 67) + M(p1, 31, -13);
        if (R.N > 2) o += M(p2, -54, -82);
        if (R.N > 3) o += M(p3, -90, -78) + M(p4, -46, -4) + M(p5, 38, 73);
        if (R.N > 6) o += M(p6, 90, 85);
        if (R.N > 7) o += M(p7, 61, 22);
        a = e[2];
        v[2] = Pack(a + o, shift);
        v[29] = Pack(a - o, shift);
        o = M(p0, 85, 46) + M(p1, -13, -67);
        if (R.N > 2) o += M(p2, -90, -73);
        if (R.N > 3) o += M(p3, -22, 38) + M(p4, 82, 88) + M(p5, 54, -4);
        if (R.N > 6) o += M(p6, -61, -90);
        if (R.N > 7) o += M(p7, -78, -31);
        a = e[3];
        v[3] = Pack(a + o, shift);
        v[28] = Pack(a - o, shift);
        o = M(p0, 82, 22) + M(p1, -54, -90);
        if (R.N > 2) o += M(p2, -61, 13);
        if (R.N > 3) o += M(p3, 78, 85) + M(p4, 31, -46) + M(p5, -90, -67);
        if (R.N > 6) o += M(p6, 4, 73);
        if (R.N > 7) o += M(p7, 88, 38);
        a = e[4];
        v[4] = Pack(a + o, shift);
        v[27] = Pack(a - o, shift);
        o = M(p0, 78, -4) + M(p1, -82, -73);
        if (R.N > 2) o += M(p2, 13, 85);
        if (R.N > 3) o += M(p3, 67, -22) + M(p4, -88, -61) + M(p5, 31, 90);
        if (R.N > 6) o += M(p6, 54, -38);
        if (R.N > 7) o += M(p7, -90, -46);
        a = e[5];
        v[5] = Pack(a + o, shift);
        v[26] = Pack(a - o, shift);
        o = M(p0, 73, -31) + M(p1, -90, -22);
        if (R.N > 2) o += M(p2, 78, 67);
        if (R.N > 3) o += M(p3, -38, -90) + M(p4, -13, 82) + M(p5, 61, -46);
        if (R.N > 6) o += M(p6, -88, -4);
        if (R.N > 7) o += M(p7, 85, 54);
        a = e[6];
        v[6] = Pack(a + o, shift);
        v[25] = Pack(a - o, shift);
        o = M(p0, 67, -54) + M(p1, -78, 38);
        if (R.N > 2) o += M(p2, 85, -22);
        if (R.N > 3) o += M(p3, -90, 4) + M(p4, 90, 13) + M(p5, -88, -31);
        if (R.N > 6) o += M(p6, 82, 46);
        if (R.N > 7) o += M(p7, -73, -61);
        a = e[7];
        v[7] = Pack(a + o, shift);
        v[24] = Pack(a - o, shift);
        o = M(p0, 61, -73) + M(p1, -46, 82);
        if (R.N > 2) o += M(p2, 31, -88);
        if (R.N > 3) o += M(p3, -13, 90) + M(p4, -4, -90) + M(p5, 22, 85);
        if (R.N > 6) o += M(p6, -38, -78);
        if (R.N > 7) o += M(p7, 54, 67);
        a = e[8];
        v[8] = Pack(a + o, shift);
        v[23] = Pack(a - o, shift);
        o = M(p0, 54, -85) + M(p1, -4, 88);
        if (R.N > 2) o += M(p2, -46, -61);
        if (R.N > 3) o += M(p3, 82, 13) + M(p4, -90, 38) + M(p5, 67, -78);
        if (R.N > 6) o += M(p6, -22, 90);
        if (R.N > 7) o += M(p7, -31, -73);
        a = e[9];
        v[9] = Pack(a + o, shift);
        v[22] = Pack(a - o, shift);
        o = M(p0, 46, -90) + M(p1, 38, 54);
        if (R.N > 2) o += M(p2, -90, 31);
        if (R.N > 3) o += M(p3, 61, -88) + M(p4, 22, 67) + M(p5, -85, 13);
        if (R.N > 6) o += M(p6, 73, -82);
        if (R.N > 7) o += M(p7, 4, 78);
        a = e[10];
        v[10] = Pack(a + o, shift);
        v[21] = Pack(a - o, shift);
        o = M(p0, 38, -88) + M(p1, 73, -4);
        if (R.N > 2) o += M(p2, -67, 90);
        if (R.N > 3) o += M(p3, -46, -31) + M(p4, 85, -78) + M(p5, 13, 61);
        if (R.N > 6) o += M(p6, -90, 54);
        if (R.N > 7) o += M(p7, 22, -82);
        a = e[11];
        v[11] = Pack(a + o, shift);
        v[20] = Pack(a - o, shift);
        o = M(p0, 31, -78) + M(p1, 90, -61);
        if (R.N > 2) o += M(p2, 4, 54);
        if (R.N > 3) o += M(p3, -88, 82) + M(p4, -38, -22) + M(p5, 73, -90);
        if (R.N > 6) o += M(p6, 67, -13);
        if (R.N > 7) o += M(p7, -46, 85);
        a = e[12];
        v[12] = Pack(a + o, shift);
        v[19] = Pack(a - o, shift);
        o = M(p0, 22, -61) + M(p1, 85, -90);
        if (R.N > 2) o += M(p2, 73, -38);
        if (R.N > 3) o += M(p3, -4, 46) + M(p4, -78, 90) + M(p5, -82, 54);
        if (R.N > 6) o += M(p6, -13, -31);
        if (R.N > 7) o += M(p7, 67, -88);
        a = e[13];
        v[13] = Pack(a + o, shift);
        v[18] = Pack(a - o, shift);
        o = M(p0, 13, -38) + M(p1, 61, -78);
        if (R.N > 2) o += M(p2, 88, -90);
        if (R.N > 3) o += M(p3, 85, -73) + M(p4, 54, -31) + M(p5, 4, 22);
        if (R.N > 6) o += M(p6, -46, 67);
        if (R.N > 7) o += M(p7, -82, 90);
        a = e[14];
        v[14] = Pack(a + o, shift);
        v[17] = Pack(a - o, shift);
        o = M(p0, 4, -13) + M(p1, 22, -31);
        if (R.N > 2) o += M(p2, 38, -46);
        if (R.N > 3) o += M(p3, 54, -61) + M(p4, 67, -73) + M(p5, 78, -82);
        if (R.N > 6) o += M(p6, 85, -88);
        if (R.N > 7) o += M(p7, 90, -90);
        a = e[15];
        v[15] = Pack(a + o, shift);
        v[16] = Pack(a - o, shift);
    }
}
