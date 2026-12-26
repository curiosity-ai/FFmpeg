// Port of libvpx vpx_dsp/fwd_txfm.c and vp9/encoder/vp9_dct.c (BSD-3-Clause; Copyright (c) 2010, 2015 The WebM project authors).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Vpx;

namespace SharpFF.Codec.LibVpx;

using F8 = Vp9Fdct1D<Lanes8, Vector128<short>, Lanes8.Wide>;
using F16 = Vp9Fdct1D<Lanes16, Vector256<short>, Lanes16.Wide>;
using FHi = Vp9Fdct1D<Lanes8Hi, Vector256<int>, Lanes8Hi.Wide>;

/// <summary>In-place 1-D forward transforms; element k of the span is input or output k of every lane.</summary>
internal static class Vp9Fdct1D<O, V, W> where O : struct, IVp9Lanes<V, W>
{
    private const short C1 = 16364, C2 = 16305, C3 = 16207, C4 = 16069, C5 = 15893, C6 = 15679, C7 = 15426, C8 = 15137, C9 = 14811, C10 = 14449, C11 = 14053,
        C12 = 13623, C13 = 13160, C14 = 12665, C15 = 12140, C16 = 11585, C17 = 11003, C18 = 10394, C19 = 9760, C20 = 9102, C21 = 8423, C22 = 7723, C23 = 7005,
        C24 = 6270, C25 = 5520, C26 = 4756, C27 = 3981, C28 = 3196, C29 = 2404, C30 = 1606, C31 = 804;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Mul(V a, V b, short ca, short cb) => O.Round(O.Mad(a, b, ca, cb));

    public static void Dct4(Span<V> x)
    {
        x = x[..4];
        V s0 = O.Add(x[0], x[3]), s1 = O.Add(x[1], x[2]), s2 = O.Sub(x[1], x[2]), s3 = O.Sub(x[0], x[3]);
        x[0] = Mul(s0, s1, C16, C16);
        x[2] = Mul(s0, s1, C16, -C16);
        x[1] = Mul(s2, s3, C24, C8);
        x[3] = Mul(s2, s3, -C8, C24);
    }

    public static void Adst4(Span<V> x)
    {
        const short p1 = 5283, p2 = 9929, p3 = 13377, p4 = 15212;
        x = x[..4];
        V a = x[0], b = x[1], c = x[2], d = x[3];
        W x0 = O.Add(O.Mad(a, b, p1, p2), O.Mad(d, d, p4, 0)), x2 = O.Add(O.Mad(a, b, p4, -p1), O.Mad(d, d, p2, 0)), x3 = O.Mad(c, c, p3, 0);
        x[0] = O.Round(O.Add(x0, x3));
        x[1] = O.Round(O.Add(O.Mad(a, b, p3, p3), O.Mad(d, d, -p3, 0)));
        x[2] = O.Round(O.Sub(x2, x3));
        x[3] = O.Round(O.Add(O.Sub(x2, x0), x3));
    }

    /// <summary>The transform of eight values, stored <paramref name="step"/> apart.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dct8(V i0, V i1, V i2, V i3, V i4, V i5, V i6, V i7, Span<V> o, int step)
    {
        Dct8(ref i0, ref i1, ref i2, ref i3, ref i4, ref i5, ref i6, ref i7);
        (o[0], o[step], o[2 * step], o[3 * step], o[4 * step], o[5 * step], o[6 * step], o[7 * step]) = (i0, i1, i2, i3, i4, i5, i6, i7);
    }

    /// <summary>The transform of eight values that stay in registers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Dct8(ref V i0, ref V i1, ref V i2, ref V i3, ref V i4, ref V i5, ref V i6, ref V i7)
    {
        V s0 = O.Add(i0, i7), s1 = O.Add(i1, i6), s2 = O.Add(i2, i5), s3 = O.Add(i3, i4);
        V s4 = O.Sub(i3, i4), s5 = O.Sub(i2, i5), s6 = O.Sub(i1, i6), s7 = O.Sub(i0, i7);
        V x0 = O.Add(s0, s3), x1 = O.Add(s1, s2), x2 = O.Sub(s1, s2), x3 = O.Sub(s0, s3);
        i0 = Mul(x0, x1, C16, C16);
        i4 = Mul(x0, x1, C16, -C16);
        i2 = Mul(x2, x3, C24, C8);
        i6 = Mul(x2, x3, -C8, C24);
        V t2 = Mul(s6, s5, C16, -C16), t3 = Mul(s6, s5, C16, C16);
        x0 = O.Add(s4, t2);
        x1 = O.Sub(s4, t2);
        x2 = O.Sub(s7, t3);
        x3 = O.Add(s7, t3);
        i1 = Mul(x0, x3, C28, C4);
        i5 = Mul(x1, x2, C12, C20);
        i3 = Mul(x2, x1, C12, -C20);
        i7 = Mul(x3, x0, C28, -C4);
    }

    public static void Dct8(Span<V> x)
    {
        x = x[..8];
        Dct8(x[0], x[1], x[2], x[3], x[4], x[5], x[6], x[7], x, 1);
    }

    public static void Adst8(Span<V> x)
    {
        x = x[..8];
        V x0 = x[7], x1 = x[0], x2 = x[5], x3 = x[2], x4 = x[3], x5 = x[4], x6 = x[1], x7 = x[6];
        W s0 = O.Mad(x0, x1, C2, C30), s1 = O.Mad(x0, x1, C30, -C2), s2 = O.Mad(x2, x3, C10, C22), s3 = O.Mad(x2, x3, C22, -C10);
        W s4 = O.Mad(x4, x5, C18, C14), s5 = O.Mad(x4, x5, C14, -C18), s6 = O.Mad(x6, x7, C26, C6), s7 = O.Mad(x6, x7, C6, -C26);
        V a0 = O.Round(O.Add(s0, s4)), a1 = O.Round(O.Add(s1, s5)), a2 = O.Round(O.Add(s2, s6)), a3 = O.Round(O.Add(s3, s7));
        x4 = O.Round(O.Sub(s0, s4));
        x5 = O.Round(O.Sub(s1, s5));
        x6 = O.Round(O.Sub(s2, s6));
        x7 = O.Round(O.Sub(s3, s7));
        s4 = O.Mad(x4, x5, C8, C24);
        s5 = O.Mad(x4, x5, C24, -C8);
        s6 = O.Mad(x6, x7, -C24, C8);
        s7 = O.Mad(x6, x7, C8, C24);
        x[0] = O.Add(a0, a2);
        x[7] = O.Neg(O.Add(a1, a3));
        x2 = O.Sub(a0, a2);
        x3 = O.Sub(a1, a3);
        x[1] = O.Neg(O.Round(O.Add(s4, s6)));
        x[6] = O.Round(O.Add(s5, s7));
        x6 = O.Round(O.Sub(s4, s6));
        x7 = O.Round(O.Sub(s5, s7));
        x[3] = O.Neg(Mul(x2, x3, C16, C16));
        x[4] = Mul(x2, x3, C16, -C16);
        x[2] = Mul(x6, x7, C16, C16);
        x[5] = O.Neg(Mul(x6, x7, C16, -C16));
    }

    /// <summary>The odd outputs of a 16 point transform, from the differences of its inputs.</summary>
    /// <param name="negated">The 32 point transform rounds two products with the opposite sign.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Odd16(V s0, V s1, V s2, V s3, V s4, V s5, V s6, V s7, Span<V> o, int step, bool negated)
    {
        V a2 = Mul(s5, s2, C16, -C16), a3 = Mul(s4, s3, C16, -C16), a4 = Mul(s4, s3, C16, C16), a5 = Mul(s5, s2, C16, C16);
        V b0 = O.Add(s0, a3), b1 = O.Add(s1, a2), b2 = O.Sub(s1, a2), b3 = O.Sub(s0, a3), b4 = O.Sub(s7, a4), b5 = O.Sub(s6, a5), b6 = O.Add(s6, a5), b7 = O.Add(s7, a4);
        V c1 = Mul(b1, b6, -C8, C24), c6 = Mul(b1, b6, C24, C8);
        V d0 = O.Add(b0, c1), d1 = O.Sub(b0, c1), d6 = O.Sub(b7, c6), d7 = O.Add(b7, c6), d2, d3, d4, d5;
        if (negated)
        {
            V c2 = Mul(b2, b5, -C24, -C8), c5 = Mul(b2, b5, -C8, C24);
            (d2, d3, d4, d5) = (O.Sub(b3, c2), O.Add(b3, c2), O.Add(b4, c5), O.Sub(b4, c5));
        }
        else
        {
            V c2 = Mul(b2, b5, C24, C8), c5 = Mul(b2, b5, C8, -C24);
            (d2, d3, d4, d5) = (O.Add(b3, c2), O.Sub(b3, c2), O.Sub(b4, c5), O.Add(b4, c5));
        }
        o[step] = Mul(d0, d7, C30, C2);
        o[9 * step] = Mul(d1, d6, C14, C18);
        o[5 * step] = Mul(d2, d5, C22, C10);
        o[13 * step] = Mul(d3, d4, C6, C26);
        o[3 * step] = Mul(d3, d4, -C26, C6);
        o[11 * step] = Mul(d2, d5, -C10, C22);
        o[7 * step] = Mul(d1, d6, -C18, C14);
        o[15 * step] = Mul(d0, d7, -C2, C30);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Dct16(Span<V> x)
    {
        x = x[..16];
        V i0 = O.Add(x[0], x[15]), i1 = O.Add(x[1], x[14]), i2 = O.Add(x[2], x[13]), i3 = O.Add(x[3], x[12]);
        V i4 = O.Add(x[4], x[11]), i5 = O.Add(x[5], x[10]), i6 = O.Add(x[6], x[9]), i7 = O.Add(x[7], x[8]);
        V s0 = O.Sub(x[7], x[8]), s1 = O.Sub(x[6], x[9]), s2 = O.Sub(x[5], x[10]), s3 = O.Sub(x[4], x[11]);
        V s4 = O.Sub(x[3], x[12]), s5 = O.Sub(x[2], x[13]), s6 = O.Sub(x[1], x[14]), s7 = O.Sub(x[0], x[15]);
        Dct8(i0, i1, i2, i3, i4, i5, i6, i7, x, 2);
        Odd16(s0, s1, s2, s3, s4, s5, s6, s7, x, 1, false);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Adst16(Span<V> x)
    {
        x = x[..16];
        W s0 = O.Mad(x[15], x[0], C1, C31), s1 = O.Mad(x[15], x[0], C31, -C1), s2 = O.Mad(x[13], x[2], C5, C27), s3 = O.Mad(x[13], x[2], C27, -C5);
        W s4 = O.Mad(x[11], x[4], C9, C23), s5 = O.Mad(x[11], x[4], C23, -C9), s6 = O.Mad(x[9], x[6], C13, C19), s7 = O.Mad(x[9], x[6], C19, -C13);
        W s8 = O.Mad(x[7], x[8], C17, C15), s9 = O.Mad(x[7], x[8], C15, -C17), s10 = O.Mad(x[5], x[10], C21, C11), s11 = O.Mad(x[5], x[10], C11, -C21);
        W s12 = O.Mad(x[3], x[12], C25, C7), s13 = O.Mad(x[3], x[12], C7, -C25), s14 = O.Mad(x[1], x[14], C29, C3), s15 = O.Mad(x[1], x[14], C3, -C29);
        V x0 = O.Round(O.Add(s0, s8)), x1 = O.Round(O.Add(s1, s9)), x2 = O.Round(O.Add(s2, s10)), x3 = O.Round(O.Add(s3, s11));
        V x4 = O.Round(O.Add(s4, s12)), x5 = O.Round(O.Add(s5, s13)), x6 = O.Round(O.Add(s6, s14)), x7 = O.Round(O.Add(s7, s15));
        V x8 = O.Round(O.Sub(s0, s8)), x9 = O.Round(O.Sub(s1, s9)), x10 = O.Round(O.Sub(s2, s10)), x11 = O.Round(O.Sub(s3, s11));
        V x12 = O.Round(O.Sub(s4, s12)), x13 = O.Round(O.Sub(s5, s13)), x14 = O.Round(O.Sub(s6, s14)), x15 = O.Round(O.Sub(s7, s15));

        s8 = O.Mad(x8, x9, C4, C28);
        s9 = O.Mad(x8, x9, C28, -C4);
        s10 = O.Mad(x10, x11, C20, C12);
        s11 = O.Mad(x10, x11, C12, -C20);
        s12 = O.Mad(x12, x13, -C28, C4);
        s13 = O.Mad(x12, x13, C4, C28);
        s14 = O.Mad(x14, x15, -C12, C20);
        s15 = O.Mad(x14, x15, C20, C12);
        V a0 = O.Add(x0, x4), a1 = O.Add(x1, x5), a2 = O.Add(x2, x6), a3 = O.Add(x3, x7);
        V a4 = O.Sub(x0, x4), a5 = O.Sub(x1, x5), a6 = O.Sub(x2, x6), a7 = O.Sub(x3, x7);
        V a8 = O.Round(O.Add(s8, s12)), a9 = O.Round(O.Add(s9, s13)), a10 = O.Round(O.Add(s10, s14)), a11 = O.Round(O.Add(s11, s15));
        V a12 = O.Round(O.Sub(s8, s12)), a13 = O.Round(O.Sub(s9, s13)), a14 = O.Round(O.Sub(s10, s14)), a15 = O.Round(O.Sub(s11, s15));

        s4 = O.Mad(a4, a5, C8, C24);
        s5 = O.Mad(a4, a5, C24, -C8);
        s6 = O.Mad(a6, a7, -C24, C8);
        s7 = O.Mad(a6, a7, C8, C24);
        s12 = O.Mad(a12, a13, C8, C24);
        s13 = O.Mad(a12, a13, C24, -C8);
        s14 = O.Mad(a14, a15, -C24, C8);
        s15 = O.Mad(a14, a15, C8, C24);
        x2 = O.Sub(a0, a2);
        x3 = O.Sub(a1, a3);
        x6 = O.Round(O.Sub(s4, s6));
        x7 = O.Round(O.Sub(s5, s7));
        x10 = O.Sub(a8, a10);
        x11 = O.Sub(a9, a11);
        x14 = O.Round(O.Sub(s12, s14));
        x15 = O.Round(O.Sub(s13, s15));
        x[0] = O.Add(a0, a2);
        x[1] = O.Neg(O.Add(a8, a10));
        x[2] = O.Round(O.Add(s12, s14));
        x[3] = O.Neg(O.Round(O.Add(s4, s6)));
        x[4] = Mul(x6, x7, C16, C16);
        x[5] = Mul(x14, x15, -C16, -C16);
        x[6] = Mul(x10, x11, C16, C16);
        x[7] = Mul(x2, x3, -C16, -C16);
        x[8] = Mul(x2, x3, C16, -C16);
        x[9] = Mul(x10, x11, -C16, C16);
        x[10] = Mul(x14, x15, C16, -C16);
        x[11] = Mul(x6, x7, -C16, C16);
        x[12] = O.Round(O.Add(s5, s7));
        x[13] = O.Neg(O.Round(O.Add(s13, s15)));
        x[14] = O.Add(a9, a11);
        x[15] = O.Neg(O.Add(a1, a3));
    }

    /// <summary>The first two stages of the 32 point transform; the fast version rounds the values after them.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Dct32Start(Span<V> x)
    {
        x = x[..32];
        for (int i = 0; i < 8; i++)
        {
            V a = O.Add(x[i], x[31 - i]), b = O.Add(x[15 - i], x[16 + i]), c = O.Sub(x[15 - i], x[16 + i]), d = O.Sub(x[i], x[31 - i]);
            x[i] = O.Add(a, b);
            x[15 - i] = O.Sub(a, b);
            x[16 + i] = c;
            x[31 - i] = d;
        }
        for (int i = 20; i < 24; i++)
        {
            V a = x[i], b = x[47 - i];
            x[i] = Mul(b, a, C16, -C16);
            x[47 - i] = Mul(b, a, C16, C16);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly(ref V a, ref V b) => (a, b) = (O.Add(a, b), O.Sub(a, b));

    /// <summary>The other stages; the outputs are in <paramref name="o"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Dct32End(Span<V> x, Span<V> o)
    {
        x = x[..32];
        o = o[..32];
        Dct8(x[0], x[1], x[2], x[3], x[4], x[5], x[6], x[7], o, 4);
        Odd16(x[8], x[9], x[10], x[11], x[12], x[13], x[14], x[15], o, 2, true);
        Odd32(x, o);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Odd32(Span<V> x, Span<V> o)
    {
        x = x.Slice(16, 16);
        o = o[..32];
        // stage 3
        V a0 = O.Add(x[0], x[7]), a1 = O.Add(x[1], x[6]), a2 = O.Add(x[2], x[5]), a3 = O.Add(x[3], x[4]);
        V a4 = O.Sub(x[3], x[4]), a5 = O.Sub(x[2], x[5]), a6 = O.Sub(x[1], x[6]), a7 = O.Sub(x[0], x[7]);
        V a8 = O.Sub(x[15], x[8]), a9 = O.Sub(x[14], x[9]), a10 = O.Sub(x[13], x[10]), a11 = O.Sub(x[12], x[11]);
        V a12 = O.Add(x[12], x[11]), a13 = O.Add(x[13], x[10]), a14 = O.Add(x[14], x[9]), a15 = O.Add(x[15], x[8]);
        // stage 4
        (a2, a13) = (Mul(a2, a13, -C8, C24), Mul(a13, a2, C8, C24));
        (a3, a12) = (Mul(a3, a12, -C8, C24), Mul(a12, a3, C8, C24));
        (a4, a11) = (Mul(a4, a11, -C24, -C8), Mul(a11, a4, C24, -C8));
        (a5, a10) = (Mul(a5, a10, -C24, -C8), Mul(a10, a5, C24, -C8));
        // stage 5
        Butterfly(ref a0, ref a3);
        Butterfly(ref a1, ref a2);
        Butterfly(ref a7, ref a4);
        Butterfly(ref a6, ref a5);
        Butterfly(ref a8, ref a11);
        Butterfly(ref a9, ref a10);
        Butterfly(ref a15, ref a12);
        Butterfly(ref a14, ref a13);
        // stage 6
        (a1, a14) = (Mul(a1, a14, -C4, C28), Mul(a14, a1, C4, C28));
        (a2, a13) = (Mul(a2, a13, -C28, -C4), Mul(a13, a2, C28, -C4));
        (a5, a10) = (Mul(a5, a10, -C20, C12), Mul(a10, a5, C20, C12));
        (a6, a9) = (Mul(a6, a9, -C12, -C20), Mul(a9, a6, C12, -C20));
        // stage 7
        Butterfly(ref a0, ref a1);
        Butterfly(ref a3, ref a2);
        Butterfly(ref a4, ref a5);
        Butterfly(ref a7, ref a6);
        Butterfly(ref a8, ref a9);
        Butterfly(ref a11, ref a10);
        Butterfly(ref a12, ref a13);
        Butterfly(ref a15, ref a14);
        o[1] = Mul(a0, a15, C31, C1);
        o[17] = Mul(a1, a14, C15, C17);
        o[9] = Mul(a2, a13, C23, C9);
        o[25] = Mul(a3, a12, C7, C25);
        o[5] = Mul(a4, a11, C27, C5);
        o[21] = Mul(a5, a10, C11, C21);
        o[13] = Mul(a6, a9, C19, C13);
        o[29] = Mul(a7, a8, C3, C29);
        o[3] = Mul(a8, a7, C3, -C29);
        o[19] = Mul(a9, a6, C19, -C13);
        o[11] = Mul(a10, a5, C11, -C21);
        o[27] = Mul(a11, a4, C27, -C5);
        o[7] = Mul(a12, a3, C7, -C25);
        o[23] = Mul(a13, a2, C23, -C9);
        o[15] = Mul(a14, a1, C15, -C17);
        o[31] = Mul(a15, a0, C31, -C1);
    }
}

/// <summary>
/// Forward transforms of residuals. The coefficients come out transposed: column by column, see <see cref="Vp9Scan"/>. Residuals of 8 bit video need only
/// 16 bit lanes, except in the second pass of the exact 32x32 transform.
/// </summary>
internal sealed class Vp9ForwardTransform
{
    private readonly Vector128<short>[] _x8 = new Vector128<short>[8];
    private readonly Vector256<short>[] _x16 = new Vector256<short>[64];
    private readonly Vector256<int>[] _xHi = new Vector256<int>[64];
    private readonly short[] _tmp = new short[32 * 32];
    private readonly int[] _tmpHi = new int[32 * 32];

    private static ReadOnlySpan<short> Diff(ReadOnlySpan<short> s, int stride, int y, int n) => s.Slice(y * stride, n);

    /// <summary>
    /// Whether the residual of a video with more than 8 bits is within the range of 8 bit video, which is so nearly always. The transform without its limits is then
    /// the same.
    /// </summary>
    private static bool Fits(ReadOnlySpan<short> s, int stride, int n)
    {
        s = s[..((n - 1) * stride + n)];
        Vector256<short> bits = default;
        if (n == 8) for (int i = 0; i < s.Length; i += 2 * stride) bits |= Vector256.Abs(Vector256.Create(Vector128.Create(s.Slice(i, 8)), Vector128.Create(s.Slice(i + stride, 8))));
        else for (int y = 0; y < s.Length; y += stride)
            for (int x = 0; x < n; x += 16) bits |= Vector256.Abs(Vector256.Create(s.Slice(y + x, 16)));
        return (bits & Vector256.Create(unchecked((short)0xFF00))) == Vector256<short>.Zero;
    }

    private static bool Fits4(ReadOnlySpan<short> s, int stride)
    {
        var a = Simd.Low64(Vector128.Create(s[..8]).AsInt32(), Vector128.Create(s.Slice(stride, 8)).AsInt32()).AsInt16();
        var b = Simd.Low64(Vector128.Create(s.Slice(2 * stride, 8)).AsInt32(), Vector128.Create(s.Slice(3 * stride, 8)).AsInt32()).AsInt16();
        return ((Vector128.Abs(a) | Vector128.Abs(b)) & Vector128.Create(unchecked((short)0xFF00))) == Vector128<short>.Zero;
    }

    /// <summary>vpx_fdct4x4, vp9_fht4x4. Reads eight samples of each row.</summary>
    public void Forward4x4(ReadOnlySpan<short> s, int stride, Span<int> o, int type, bool high)
    {
        if (high && !Fits4(s, stride))
        {
            High(s, stride, o, 0, type, false);
            return;
        }
        // two rows in each vector
        var a = Simd.Low64(Vector128.Create(s[..8]).AsInt32(), Vector128.Create(s.Slice(stride, 8)).AsInt32()).AsInt16() << 4;
        var b = Simd.Low64(Vector128.Create(s.Slice(2 * stride, 8)).AsInt32(), Vector128.Create(s.Slice(3 * stride, 8)).AsInt32()).AsInt16() << 4;
        if (a.ToScalar() != 0) a += Vector128.CreateScalar((short)1);
        Pass4(ref a, ref b, (type & 1) != 0);
        Transpose4(ref a, ref b);
        Pass4(ref a, ref b, (type & 2) != 0);
        a = a + Vector128<short>.One >> 2;
        b = b + Vector128<short>.One >> 2;
        // stored in large pieces because the quantizer reads them so
        o = o[..16];
        Vector256.Create(Vector128.WidenLower(a), Vector128.WidenUpper(a)).CopyTo(o);
        Vector256.Create(Vector128.WidenLower(b), Vector128.WidenUpper(b)).CopyTo(o[8..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Pairs4(Vector128<short> a, short ca, short cb) => Simd.MulAddPairs(a, Vector128.Create((ushort)ca | cb << 16).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Round4(Vector128<int> a, Vector128<int> b)
    {
        var r = Vector128.Create(1 << 13);
        return Simd.PackSs((a + r) >> 14, (b + r) >> 14);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4(ref Vector128<short> a, ref Vector128<short> b)
    {
        Vector128<int> l = Simd.ZipLow(a, SwapHalves(a)).AsInt32(), h = Simd.ZipLow(b, SwapHalves(b)).AsInt32();
        a = Simd.ZipLow(l, h).AsInt16();
        b = Simd.ZipHigh(l, h).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> SwapHalves(Vector128<short> v) => Vector128.Shuffle(v.AsInt32(), Vector128.Create(2, 3, 0, 1)).AsInt16();

    /// <summary>One pass over the columns of a 4x4 block, whose rows are two to a vector.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass4(ref Vector128<short> a, ref Vector128<short> b, bool adst)
    {
        const short c8 = 15137, c16 = 11585, c24 = 6270, p1 = 5283, p2 = 9929, p3 = 13377, p4 = 15212;
        if (adst)
        {
            Vector128<short> p = Simd.ZipLow(a, SwapHalves(a)), q = Simd.ZipLow(b, SwapHalves(b));
            var o0 = Pairs4(p, p1, p2) + Pairs4(q, p3, p4);
            var o1 = Pairs4(p, p3, p3) + Pairs4(q, 0, -p3);
            var o2 = Pairs4(p, p4, -p1) + Pairs4(q, -p3, p2);
            var o3 = Pairs4(p, p2, -p4) + Pairs4(q, p3, -p1);
            (a, b) = (Round4(o0, o1), Round4(o2, o3));
        }
        else
        {
            b = SwapHalves(b);
            Vector128<short> sum = a + b, difference = a - b;
            Vector128<short> p = Simd.ZipLow(sum, SwapHalves(sum)), q = Simd.ZipLow(difference, SwapHalves(difference));
            (a, b) = (Round4(Pairs4(p, c16, c16), Pairs4(q, c8, c24)), Round4(Pairs4(p, c16, -c16), Pairs4(q, c24, -c8)));
        }
    }

    /// <summary>vpx_fdct8x8, vp9_fht8x8.</summary>
    public void Forward8x8(ReadOnlySpan<short> s, int stride, Span<int> o, int type, bool high)
    {
        if (high && !Fits(s, stride, 8))
        {
            High(s, stride, o, 1, type, false);
            return;
        }
        o = o[..64];
        if (type == 0)
        {
            Dct8x8(s, stride, o);
            return;
        }
        var x = _x8.AsSpan(0, 8);
        for (int i = 0; i < x.Length; i++) x[i] = Vector128.Create(s.Slice(i * stride, 8)) << 2;
        if ((type & 1) != 0) F8.Adst8(x); else F8.Dct8(x);
        Simd.Transpose8(ref x[0], ref x[1], ref x[2], ref x[3], ref x[4], ref x[5], ref x[6], ref x[7]);
        if ((type & 2) != 0) F8.Adst8(x); else F8.Dct8(x);
        for (int i = 0; i < x.Length; i++)
        {
            var v = (x[i] - (x[i] >> 15)) >> 1;
            Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v)).CopyTo(o.Slice(8 * i, 8));
        }
    }

    /// <summary>The usual case, without going through memory between the two passes.</summary>
    private static void Dct8x8(ReadOnlySpan<short> s, int stride, Span<int> o)
    {
        s = s[..(7 * stride + 8)];
        Vector128<short> a = Vector128.Create(s) << 2, b = Vector128.Create(s = s[stride..]) << 2, c = Vector128.Create(s = s[stride..]) << 2, d = Vector128.Create(s = s[stride..]) << 2;
        Vector128<short> e = Vector128.Create(s = s[stride..]) << 2, f = Vector128.Create(s = s[stride..]) << 2, g = Vector128.Create(s = s[stride..]) << 2, h = Vector128.Create(s[stride..]) << 2;
        F8.Dct8(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        Simd.Transpose8(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        F8.Dct8(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        o = o[..64];
        StoreHalved(a, o);
        StoreHalved(b, o[8..]);
        StoreHalved(c, o[16..]);
        StoreHalved(d, o[24..]);
        StoreHalved(e, o[32..]);
        StoreHalved(f, o[40..]);
        StoreHalved(g, o[48..]);
        StoreHalved(h, o[56..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreHalved(Vector128<short> v, Span<int> o)
    {
        v = (v - (v >> 15)) >> 1;
        (Avx2.IsSupported ? Avx2.ConvertToVector256Int32(v) : Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v))).CopyTo(o);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreWide(Vector256<short> v, Span<int> o)
    {
        if (Vector512.IsHardwareAccelerated && Avx512BW.IsSupported)
        {
            Avx512BW.ConvertToVector512Int32(v).CopyTo(o);
            return;
        }
        Vector256.WidenLower(v).CopyTo(o);
        Vector256.WidenUpper(v).CopyTo(o[8..]);
    }

    private static void Transpose16(Span<Vector256<short>> x, Span<short> o, int stride)
    {
        Vp9Itxfm.Transpose8x2(x[..8]);
        Vp9Itxfm.Transpose8x2(x.Slice(8, 8));
        for (int k = 0; k < 8; k++)
        {
            Vector256<short> a = x[k], b = x[k + 8];
            Vector256.Create(a.GetLower(), b.GetLower()).CopyTo(o.Slice(k * stride, 16));
            Vector256.Create(a.GetUpper(), b.GetUpper()).CopyTo(o.Slice((k + 8) * stride, 16));
        }
    }

    /// <summary>vpx_fdct16x16, vp9_fht16x16.</summary>
    public void Forward16x16(ReadOnlySpan<short> s, int stride, Span<int> o, int type, bool high)
    {
        if (high && !Fits(s, stride, 16))
        {
            High(s, stride, o, 2, type, false);
            return;
        }
        o = o[..256];
        var x = _x16.AsSpan(0, 16);
        for (int i = 0; i < x.Length; i++) x[i] = Vector256.Create(s.Slice(i * stride, 16)) << 2;
        if ((type & 1) != 0) F16.Adst16(x); else F16.Dct16(x);
        var one = Vector256<short>.One;
        // the pure cosine transform rounds halves up, the others away from zero
        if (type == 0) for (int i = 0; i < x.Length; i++) x[i] = (x[i] + one) >> 2;
        else for (int i = 0; i < x.Length; i++) x[i] = (x[i] + one - (x[i] >> 15)) >> 2;
        var t = _tmp.AsSpan(0, 256);
        Transpose16(x, t, 16);
        for (int i = 0; i < x.Length; i++) x[i] = Vector256.Create((ReadOnlySpan<short>)t.Slice(16 * i, 16));
        if ((type & 2) != 0) F16.Adst16(x); else F16.Dct16(x);
        for (int i = 0; i < x.Length; i++) StoreWide(x[i], o.Slice(16 * i, 16));
    }

    /// <summary>vpx_fdct32x32, or vpx_fdct32x32_rd when <paramref name="fast"/>.</summary>
    public void Forward32x32(ReadOnlySpan<short> s, int stride, Span<int> o, bool fast, bool high)
    {
        if (high && !Fits(s, stride, 32))
        {
            High(s, stride, o, 3, 0, fast);
            return;
        }
        o = o[..1024];
        var x = _x16.AsSpan(0, 32);
        var y = _x16.AsSpan(32, 32);
        var t = _tmp.AsSpan(0, 1024);
        var one = Vector256<short>.One;
        for (int g = 0; g < 32; g += 16)
        {
            for (int i = 0; i < x.Length; i++) x[i] = Vector256.Create(s.Slice(i * stride + g, 16)) << 2;
            F16.Dct32Start(x);
            F16.Dct32End(x, y);
            for (int i = 0; i < y.Length; i++) y[i] = (y[i] + one - Vector256.GreaterThan(y[i], Vector256<short>.Zero)) >> 2;
            Transpose16(y[..16], t[(g * 32)..], 32);
            Transpose16(y[16..], t[(g * 32 + 16)..], 32);
        }
        if (fast)
        {
            for (int g = 0; g < 32; g += 16)
            {
                for (int i = 0; i < x.Length; i++) x[i] = Vector256.Create((ReadOnlySpan<short>)t.Slice(i * 32 + g, 16));
                F16.Dct32Start(x);
                for (int i = 0; i < x.Length; i++) x[i] = (x[i] + one - (x[i] >> 15)) >> 2;
                F16.Dct32End(x, y);
                for (int i = 0; i < y.Length; i++) StoreWide(y[i], o.Slice(32 * i + g, 16));
            }
            return;
        }
        var h = _xHi.AsSpan(0, 32);
        for (int g = 0; g < 32; g += 8)
        {
            for (int i = 0; i < h.Length; i++) h[i] = Widen(t.Slice(i * 32 + g, 8));
            Second32(h, o, g, false);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Widen(ReadOnlySpan<short> s)
    {
        var v = Vector128.Create(s);
        return Avx2.IsSupported ? Avx2.ConvertToVector256Int32(v) : Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v));
    }

    private void Second32(Span<Vector256<int>> h, Span<int> o, int g, bool fast)
    {
        var y = _xHi.AsSpan(32, 32);
        var one = Vector256<int>.One;
        FHi.Dct32Start(h);
        if (fast) for (int i = 0; i < h.Length; i++) h[i] = (h[i] + one - (h[i] >> 31)) >> 2;
        FHi.Dct32End(h, y);
        if (!fast) for (int i = 0; i < y.Length; i++) y[i] = (y[i] + one - (y[i] >> 31)) >> 2;
        for (int i = 0; i < y.Length; i++) y[i].CopyTo(o.Slice(32 * i + g, 8));
    }

    /// <summary>All transforms with 32 bit lanes, for more than 8 bits.</summary>
    internal void High(ReadOnlySpan<short> s, int stride, Span<int> o, int tx, int type, bool fast)
    {
        int n = 4 << tx, lanes = Math.Min(n, 8);
        var t = _tmpHi.AsSpan(0, n * n);
        var x = _xHi.AsSpan(0, n);
        Span<short> pad = stackalloc short[8];
        for (int g = 0; g < n; g += 8)
        {
            for (int i = 0; i < n; i++)
            {
                if (n > 4) x[i] = Widen(s.Slice(i * stride + g, 8)) << 2;
                else
                {
                    s.Slice(i * stride, 4).CopyTo(pad);
                    x[i] = Widen(pad) << 4;
                }
            }
            if (n == 4 && x[0].ToScalar() != 0) x[0] += Vector256.CreateScalar(1);
            Run(x, tx, (type & 1) != 0);
            if (tx == 2)
                for (int i = 0; i < n; i++) x[i] = (x[i] + Vector256<int>.One - (type == 0 ? Vector256<int>.Zero : x[i] >> 31)) >> 2;
            if (tx == 3)
            {
                _xHi.AsSpan(32, 32).CopyTo(x);
                for (int i = 0; i < n; i++) x[i] = (x[i] + Vector256<int>.One - Vector256.GreaterThan(x[i], Vector256<int>.Zero)) >> 2;
            }
            for (int i = 0; i < n; i++)
                for (int k = 0; k < lanes; k++) t[(g + k) * n + i] = x[i].GetElement(k);
        }
        for (int g = 0; g < n; g += 8)
        {
            if (n == 4) for (int i = 0; i < 4; i++) x[i] = Vector256.Create(Vector128.Create((ReadOnlySpan<int>)t.Slice(4 * i, 4)), Vector128<int>.Zero);
            else for (int i = 0; i < n; i++) x[i] = Vector256.Create((ReadOnlySpan<int>)t.Slice(n * i + g, 8));
            if (tx == 3)
            {
                Second32(x, o, g, fast);
                continue;
            }
            Run(x, tx, (type & 2) != 0);
            if (tx == 0) for (int i = 0; i < 4; i++) ((x[i].GetLower() + Vector128<int>.One) >> 2).CopyTo(o.Slice(4 * i, 4));
            else for (int i = 0; i < n; i++) (tx == 1 ? (x[i] - (x[i] >> 31)) >> 1 : x[i]).CopyTo(o.Slice(n * i + g, 8));
        }
    }

    private void Run(Span<Vector256<int>> x, int tx, bool adst)
    {
        switch (tx)
        {
            case 0: if (adst) FHi.Adst4(x); else FHi.Dct4(x); break;
            case 1: if (adst) FHi.Adst8(x); else FHi.Dct8(x); break;
            case 2: if (adst) FHi.Adst16(x); else FHi.Dct16(x); break;
            default:
                FHi.Dct32Start(x);
                FHi.Dct32End(x, _xHi.AsSpan(32, 32));
                break;
        }
    }

    /// <summary>vp9_fwht4x4: the lossless transform.</summary>
    public static void Walsh4x4(ReadOnlySpan<short> s, int stride, Span<int> o)
    {
        o = o[..16];
        for (int i = 0; i < 4; i++) Walsh(s[i], s[i + stride], s[i + 2 * stride], s[i + 3 * stride], ref o[i], ref o[i + 4], ref o[i + 8], ref o[i + 12]);
        Span<int> t = stackalloc int[16];
        o.CopyTo(t);
        for (int i = 0; i < 4; i++) Walsh(t[4 * i], t[4 * i + 1], t[4 * i + 2], t[4 * i + 3], ref o[i], ref o[i + 4], ref o[i + 8], ref o[i + 12]);
        for (int i = 0; i < o.Length; i++) o[i] *= 4;

        static void Walsh(int a, int b, int c, int d, ref int o0, ref int o1, ref int o2, ref int o3)
        {
            a += b;
            d -= c;
            int e = (a - d) >> 1;
            b = e - b;
            c = e - c;
            o0 = a - c;
            o1 = c;
            o2 = d + b;
            o3 = b;
        }
    }

    /// <summary>vpx_fdct*_1: only the constant term.</summary>
    public static int DcOnly(ReadOnlySpan<short> s, int stride, int tx)
    {
        int n = 4 << tx, sum = 0;
        for (int y = 0; y < n; y++)
            foreach (short v in s.Slice(y * stride, n)) sum += v;
        return tx switch { 0 => sum * 2, 1 => sum, 2 => sum >> 1, _ => sum >> 3 };
    }
}
