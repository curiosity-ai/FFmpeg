// SIMD versions of the inverse transforms of libavcodec/hevc/dsp_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.Hevc;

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
        int size = 1 << log2, cols = Math.Min((colLimit + 7) & ~7, size), rows = Math.Min((colLimit + 4 + 7) & ~7, size);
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

    /// <summary>16 point transform of 8 columns at x, with <paramref name="step"/> samples between used rows; rows = 8 or 16 are not zero.</summary>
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

    /// <summary>Coefficient pairs of the matrix columns for the interleaved rows (first, first + step), (first + 2 * step, ...), ...</summary>
    private static int[] Pairs(int outputs, int first, int step)
    {
        var m = HevcTables.Transform;
        int n = (32 - first + 2 * step - 1) / (2 * step);
        var r = new int[outputs * n];
        for (int k = 0; k < outputs; k++)
            for (int j = 0; j < n; j++)
            {
                int a = first + 2 * j * step;
                r[k * n + j] = (m[a * 32 + k] & 0xFFFF) | (m[(a + step) * 32 + k] << 16);
            }
        return r;
    }

    // rows 1, 3, 5, ...; rows 2, 6, 10, ...; rows 4, 12, 20, 28; rows 0, 16 and 8, 24
    private static readonly int[] s_odd32 = Pairs(16, 1, 2), s_even16 = Pairs(8, 2, 4), s_even8 = Pairs(4, 4, 8), s_even4 = Pairs(2, 0, 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Gather(ReadOnlySpan<short> c, int x, int first, int step, int rows, Span<Vector256<short>> p)
    {
        for (int j = 0, a = first; j < p.Length && a < rows; j++, a += 2 * step) p[j] = ZipRows(c, x + a * 32, x + (a + step) * 32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Dot(ReadOnlySpan<Vector256<short>> p, ReadOnlySpan<int> m)
    {
        m = m[..p.Length];
        var s = Vector256<int>.Zero;
        for (int j = 0; j < p.Length; j++) s += Avx2.MultiplyAddAdjacent(p[j], Vector256.Create(m[j]).AsInt16());
        return s;
    }

    /// <summary>32 point transform of 8 columns; <paramref name="rows"/> is a multiple of 8.</summary>
    private static void Pass32(ReadOnlySpan<short> c, int x, int rows, int shift, Span<Vector128<short>> v)
    {
        v = v[..32];
        Span<Vector256<short>> p = stackalloc Vector256<short>[8];
        Span<Vector256<int>> e = stackalloc Vector256<int>[16];
        var add = Vector256.Create(1 << (shift - 1));
        // even part
        int n = (rows + 15) >> 4;
        Gather(c, x, 0, 8, rows, p[..2]); // (0, 8), (16, 24)
        for (int k = 0; k < 2; k++)
        {
            // the matrix is symmetric in rows 0 and 16 and antisymmetric in 8 and 24
            int m0 = s_even4[k * 2], m1 = s_even4[k * 2 + 1];
            var ee = Avx2.MultiplyAddAdjacent(p[0], Vector256.Create(m0 & 0xFFFF).AsInt16()) + add;
            var eo = Avx2.MultiplyAddAdjacent(p[0], Vector256.Create(m0 & ~0xFFFF).AsInt16());
            if (n > 1)
            {
                ee += Avx2.MultiplyAddAdjacent(p[1], Vector256.Create(m1 & 0xFFFF).AsInt16());
                eo += Avx2.MultiplyAddAdjacent(p[1], Vector256.Create(m1 & ~0xFFFF).AsInt16());
            }
            e[k] = ee + eo;
            e[3 - k] = ee - eo;
        }
        Gather(c, x, 4, 8, rows, p[..2]);
        for (int k = 0; k < 4; k++)
        {
            var o = Dot(p[..n], s_even8.AsSpan(k * 2, 2));
            var a = e[k];
            e[k] = a + o;
            e[7 - k] = a - o;
        }
        n = rows >> 3;
        Gather(c, x, 2, 4, rows, p[..4]);
        for (int k = 0; k < 8; k++)
        {
            var o = Dot(p[..n], s_even16.AsSpan(k * 4, 4));
            var a = e[k];
            e[k] = a + o;
            e[15 - k] = a - o;
        }
        n = rows >> 2;
        Gather(c, x, 1, 2, rows, p);
        for (int k = 0; k < 16; k++)
        {
            var o = Dot(p[..n], s_odd32.AsSpan(k * 8, 8));
            var a = e[k];
            v[k] = Pack(a + o, shift);
            v[31 - k] = Pack(a - o, shift);
        }
    }
}
