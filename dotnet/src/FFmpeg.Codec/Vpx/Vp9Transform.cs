// Port of the 1-D transforms of libavcodec/vp9dsp_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.Vpx;

/// <summary>Vector arithmetic of the inverse transforms on lanes of type <typeparamref name="V"/> with double width products <typeparamref name="W"/>.</summary>
internal interface IVp9Lanes<V, W>
{
    static abstract V Add(V a, V b);
    static abstract V Sub(V a, V b);
    static abstract V Neg(V a);
    /// <summary>a * ca + b * cb.</summary>
    static abstract W Mad(V a, V b, short ca, short cb);
    static abstract W Add(W a, W b);
    static abstract W Sub(W a, W b);
    /// <summary>(a + 8192) >> 14.</summary>
    static abstract V Round(W a);
}

/// <summary>Eight 16 bit lanes.</summary>
internal readonly struct Lanes8 : IVp9Lanes<Vector128<short>, Lanes8.Wide>
{
    public readonly struct Wide(Vector128<int> lo, Vector128<int> hi)
    {
        public readonly Vector128<int> Lo = lo, Hi = hi;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Add(Vector128<short> a, Vector128<short> b) => a + b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Sub(Vector128<short> a, Vector128<short> b) => a - b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Neg(Vector128<short> a) => -a;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Wide Mad(Vector128<short> a, Vector128<short> b, short ca, short cb)
    {
        var k = Vector128.Create((ushort)ca | cb << 16).AsInt16();
        return new(Simd.MulAddPairs(Simd.ZipLow(a, b), k), Simd.MulAddPairs(Simd.ZipHigh(a, b), k));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Wide Add(Wide a, Wide b) => new(a.Lo + b.Lo, a.Hi + b.Hi);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Wide Sub(Wide a, Wide b) => new(a.Lo - b.Lo, a.Hi - b.Hi);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> Round(Wide a)
    {
        var r = Vector128.Create(1 << 13);
        return Simd.PackSs((a.Lo + r) >> 14, (a.Hi + r) >> 14);
    }
}

/// <summary>Sixteen 16 bit lanes; products are kept in the lane order of the 128 bit unpack instructions.</summary>
internal readonly struct Lanes16 : IVp9Lanes<Vector256<short>, Lanes16.Wide>
{
    public readonly struct Wide(Vector256<int> lo, Vector256<int> hi)
    {
        public readonly Vector256<int> Lo = lo, Hi = hi;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> Add(Vector256<short> a, Vector256<short> b) => a + b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> Sub(Vector256<short> a, Vector256<short> b) => a - b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> Neg(Vector256<short> a) => -a;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Wide Mad(Vector256<short> a, Vector256<short> b, short ca, short cb)
    {
        if (Avx2.IsSupported)
        {
            var k = Vector256.Create((ushort)ca | cb << 16).AsInt16();
            return new(Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), k), Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), k));
        }
        Lanes8.Wide l = Lanes8.Mad(a.GetLower(), b.GetLower(), ca, cb), h = Lanes8.Mad(a.GetUpper(), b.GetUpper(), ca, cb);
        return new(Vector256.Create(l.Lo, h.Lo), Vector256.Create(l.Hi, h.Hi));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Wide Add(Wide a, Wide b) => new(a.Lo + b.Lo, a.Hi + b.Hi);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Wide Sub(Wide a, Wide b) => new(a.Lo - b.Lo, a.Hi - b.Hi);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> Round(Wide a)
    {
        var r = Vector256.Create(1 << 13);
        Vector256<int> lo = (a.Lo + r) >> 14, hi = (a.Hi + r) >> 14;
        if (Avx2.IsSupported) return Avx2.PackSignedSaturate(lo, hi);
        return Vector256.Create(Simd.PackSs(lo.GetLower(), hi.GetLower()), Simd.PackSs(lo.GetUpper(), hi.GetUpper()));
    }
}

/// <summary>
/// Eight 32 bit lanes for high bit depth. A product sum is the pair (Hi, Lo) = Hi * 256 + Lo, exact for inputs of up to 24 bits, which
/// avoids 64 bit arithmetic: floor(floor(x / 256) / 64) == floor(x / 16384).
/// </summary>
internal readonly struct Lanes8Hi : IVp9Lanes<Vector256<int>, Lanes8Hi.Wide>
{
    public readonly struct Wide(Vector256<int> hi, Vector256<int> lo)
    {
        public readonly Vector256<int> Hi = hi, Lo = lo;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Add(Vector256<int> a, Vector256<int> b) => a + b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Sub(Vector256<int> a, Vector256<int> b) => a - b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Neg(Vector256<int> a) => -a;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Wide Mad(Vector256<int> a, Vector256<int> b, short ca, short cb)
    {
        var m = Vector256.Create(255);
        return new((a >> 8) * ca + (b >> 8) * cb, (a & m) * ca + (b & m) * cb);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Wide Add(Wide a, Wide b) => new(a.Hi + b.Hi, a.Lo + b.Lo);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Wide Sub(Wide a, Wide b) => new(a.Hi - b.Hi, a.Lo - b.Lo);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Round(Wide a) => (a.Hi + ((a.Lo + Vector256.Create(1 << 13)) >> 8)) >> 6;
}

/// <summary>In-place 1-D inverse transforms; element k of the span holds input/output k of every lane.</summary>
internal static class Vp9Transform<O, V, W> where O : struct, IVp9Lanes<V, W>
{
    /// <summary>(a * ca + b * cb + 8192) >> 14.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Mul(V a, V b, short ca, short cb) => O.Round(O.Mad(a, b, ca, cb));

    public static void Idct4(Span<V> x)
    {
        x = x[..4];
        V a = x[0], b = x[1], c = x[2], d = x[3];
        V t0 = Mul(a, c, 11585, 11585), t1 = Mul(a, c, 11585, -11585);
        V t2 = Mul(b, d, 6270, -15137), t3 = Mul(b, d, 15137, 6270);
        x[0] = O.Add(t0, t3);
        x[1] = O.Add(t1, t2);
        x[2] = O.Sub(t1, t2);
        x[3] = O.Sub(t0, t3);
    }

    public static void Iadst4(Span<V> x)
    {
        x = x[..4];
        V a = x[0], b = x[1], c = x[2], d = x[3];
        x[0] = O.Round(O.Add(O.Mad(a, c, 5283, 15212), O.Mad(d, b, 9929, 13377)));
        x[1] = O.Round(O.Add(O.Mad(a, c, 9929, -5283), O.Mad(d, b, -15212, 13377)));
        x[2] = O.Round(O.Add(O.Mad(a, c, 13377, -13377), O.Mad(d, b, 13377, 0)));
        x[3] = O.Round(O.Add(O.Mad(a, c, 15212, 9929), O.Mad(d, b, -5283, -13377)));
    }

    public static void Idct8(Span<V> x)
    {
        x = x[..8];
        V t0a = Mul(x[0], x[4], 11585, 11585), t1a = Mul(x[0], x[4], 11585, -11585);
        V t2a = Mul(x[2], x[6], 6270, -15137), t3a = Mul(x[2], x[6], 15137, 6270);
        V t4a = Mul(x[1], x[7], 3196, -16069), t7a = Mul(x[1], x[7], 16069, 3196);
        V t5a = Mul(x[5], x[3], 13623, -9102), t6a = Mul(x[5], x[3], 9102, 13623);
        V t0 = O.Add(t0a, t3a), t1 = O.Add(t1a, t2a), t2 = O.Sub(t1a, t2a), t3 = O.Sub(t0a, t3a);
        V t4 = O.Add(t4a, t5a), t7 = O.Add(t7a, t6a);
        t5a = O.Sub(t4a, t5a);
        t6a = O.Sub(t7a, t6a);
        V t5 = Mul(t6a, t5a, 11585, -11585), t6 = Mul(t6a, t5a, 11585, 11585);
        x[0] = O.Add(t0, t7);
        x[1] = O.Add(t1, t6);
        x[2] = O.Add(t2, t5);
        x[3] = O.Add(t3, t4);
        x[4] = O.Sub(t3, t4);
        x[5] = O.Sub(t2, t5);
        x[6] = O.Sub(t1, t6);
        x[7] = O.Sub(t0, t7);
    }

    public static void Iadst8(Span<V> x)
    {
        x = x[..8];
        W t0a = O.Mad(x[7], x[0], 16305, 1606), t1a = O.Mad(x[7], x[0], 1606, -16305);
        W t2a = O.Mad(x[5], x[2], 14449, 7723), t3a = O.Mad(x[5], x[2], 7723, -14449);
        W t4a = O.Mad(x[3], x[4], 10394, 12665), t5a = O.Mad(x[3], x[4], 12665, -10394);
        W t6a = O.Mad(x[1], x[6], 4756, 15679), t7a = O.Mad(x[1], x[6], 15679, -4756);
        V t0 = O.Round(O.Add(t0a, t4a)), t1 = O.Round(O.Add(t1a, t5a));
        V t2 = O.Round(O.Add(t2a, t6a)), t3 = O.Round(O.Add(t3a, t7a));
        V t4 = O.Round(O.Sub(t0a, t4a)), t5 = O.Round(O.Sub(t1a, t5a));
        V t6 = O.Round(O.Sub(t2a, t6a)), t7 = O.Round(O.Sub(t3a, t7a));
        t4a = O.Mad(t4, t5, 15137, 6270);
        t5a = O.Mad(t4, t5, 6270, -15137);
        t6a = O.Mad(t7, t6, 15137, -6270);
        t7a = O.Mad(t7, t6, 6270, 15137);
        x[0] = O.Add(t0, t2);
        x[7] = O.Neg(O.Add(t1, t3));
        t2 = O.Sub(t0, t2);
        t3 = O.Sub(t1, t3);
        x[1] = O.Neg(O.Round(O.Add(t4a, t6a)));
        x[6] = O.Round(O.Add(t5a, t7a));
        t6 = O.Round(O.Sub(t4a, t6a));
        t7 = O.Round(O.Sub(t5a, t7a));
        x[3] = O.Neg(Mul(t2, t3, 11585, 11585));
        x[4] = Mul(t2, t3, 11585, -11585);
        x[2] = Mul(t6, t7, 11585, 11585);
        x[5] = O.Neg(Mul(t6, t7, 11585, -11585));
    }

    /// <summary>The odd inputs of a 16 point IDCT, <paramref name="x"/>[i] is input 2 * i + 1; leaves t8a, t9, t10a, t11, t12, t13a, t14, t15a.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Odd16(Span<V> x)
    {
        x = x[..8];
        V t8a = Mul(x[0], x[7], 1606, -16305), t15a = Mul(x[0], x[7], 16305, 1606);
        V t9a = Mul(x[4], x[3], 12665, -10394), t14a = Mul(x[4], x[3], 10394, 12665);
        V t10a = Mul(x[2], x[5], 7723, -14449), t13a = Mul(x[2], x[5], 14449, 7723);
        V t11a = Mul(x[6], x[1], 15679, -4756), t12a = Mul(x[6], x[1], 4756, 15679);
        V t8 = O.Add(t8a, t9a), t9 = O.Sub(t8a, t9a), t10 = O.Sub(t11a, t10a), t11 = O.Add(t11a, t10a);
        V t12 = O.Add(t12a, t13a), t13 = O.Sub(t12a, t13a), t14 = O.Sub(t15a, t14a), t15 = O.Add(t15a, t14a);
        t9a = Mul(t14, t9, 6270, -15137);
        t14a = Mul(t14, t9, 15137, 6270);
        t10a = Mul(t13, t10, -15137, -6270);
        t13a = Mul(t13, t10, 6270, -15137);
        x[0] = O.Add(t8, t11);
        x[1] = O.Add(t9a, t10a);
        t10 = O.Sub(t9a, t10a);
        t11a = O.Sub(t8, t11);
        t12a = O.Sub(t15, t12);
        t13 = O.Sub(t14a, t13a);
        x[6] = O.Add(t14a, t13a);
        x[7] = O.Add(t15, t12);
        x[2] = Mul(t13, t10, 11585, -11585);
        x[5] = Mul(t13, t10, 11585, 11585);
        x[3] = Mul(t12a, t11a, 11585, -11585);
        x[4] = Mul(t12a, t11a, 11585, 11585);
    }

    /// <param name="t">Scratch space of 16 elements.</param>
    public static void Idct16(Span<V> x, Span<V> t)
    {
        x = x[..16];
        t = t[..16];
        for (int i = 0; i < 8; i++)
        {
            t[i] = x[2 * i];
            t[i + 8] = x[2 * i + 1];
        }
        Idct8(t);
        Odd16(t[8..]);
        for (int i = 0; i < 8; i++)
        {
            V a = t[i], b = t[15 - i];
            x[i] = O.Add(a, b);
            x[15 - i] = O.Sub(a, b);
        }
    }

    /// <summary>First half of the odd part of the 32 point IDCT.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Odd32A(Span<V> x)
    {
        x = x[..16];
        // input 2 * i + 1 is x[i]
        V t16a = Mul(x[0], x[15], 804, -16364), t31a = Mul(x[0], x[15], 16364, 804);
        V t17a = Mul(x[8], x[7], 12140, -11003), t30a = Mul(x[8], x[7], 11003, 12140);
        V t18a = Mul(x[4], x[11], 7005, -14811), t29a = Mul(x[4], x[11], 14811, 7005);
        V t19a = Mul(x[12], x[3], 15426, -5520), t28a = Mul(x[12], x[3], 5520, 15426);
        V t16 = O.Add(t16a, t17a), t17 = O.Sub(t16a, t17a), t18 = O.Sub(t19a, t18a), t19 = O.Add(t19a, t18a);
        V t28 = O.Add(t28a, t29a), t29 = O.Sub(t28a, t29a), t30 = O.Sub(t31a, t30a), t31 = O.Add(t31a, t30a);
        t17a = Mul(t30, t17, 3196, -16069);
        t30a = Mul(t30, t17, 16069, 3196);
        t18a = Mul(t29, t18, -16069, -3196);
        t29a = Mul(t29, t18, 3196, -16069);

        V t20a = Mul(x[2], x[13], 3981, -15893), t27a = Mul(x[2], x[13], 15893, 3981);
        V t21a = Mul(x[10], x[5], 14053, -8423), t26a = Mul(x[10], x[5], 8423, 14053);
        V t22a = Mul(x[6], x[9], 9760, -13160), t25a = Mul(x[6], x[9], 13160, 9760);
        V t23a = Mul(x[14], x[1], 16207, -2404), t24a = Mul(x[14], x[1], 2404, 16207);

        x[0] = O.Add(t16, t19);
        x[1] = O.Add(t17a, t18a);
        x[2] = O.Sub(t17a, t18a);
        x[3] = O.Sub(t16, t19);
        x[12] = O.Sub(t31, t28);
        x[13] = O.Sub(t30a, t29a);
        x[14] = O.Add(t30a, t29a);
        x[15] = O.Add(t31, t28);

        V t20 = O.Add(t20a, t21a), t21 = O.Sub(t20a, t21a), t22 = O.Sub(t23a, t22a), t23 = O.Add(t23a, t22a);
        V t24 = O.Add(t24a, t25a), t25 = O.Sub(t24a, t25a), t26 = O.Sub(t27a, t26a), t27 = O.Add(t27a, t26a);
        t21a = Mul(t26, t21, 13623, -9102);
        t26a = Mul(t26, t21, 9102, 13623);
        t22a = Mul(t25, t22, -9102, -13623);
        t25a = Mul(t25, t22, 13623, -9102);
        x[4] = O.Sub(t23, t20);
        x[5] = O.Sub(t22a, t21a);
        x[6] = O.Add(t22a, t21a);
        x[7] = O.Add(t23, t20);
        x[8] = O.Add(t24, t27);
        x[9] = O.Add(t25a, t26a);
        x[10] = O.Sub(t25a, t26a);
        x[11] = O.Sub(t24, t27);
    }

    /// <summary>Second half: leaves t16 ... t31 as added to the even part.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Odd32B(Span<V> x)
    {
        x = x[..16];
        V t18a = Mul(x[13], x[2], 6270, -15137), t29a = Mul(x[13], x[2], 15137, 6270);
        V t19 = Mul(x[12], x[3], 6270, -15137), t28 = Mul(x[12], x[3], 15137, 6270);
        V t20 = Mul(x[11], x[4], -15137, -6270), t27 = Mul(x[11], x[4], 6270, -15137);
        V t21a = Mul(x[10], x[5], -15137, -6270), t26a = Mul(x[10], x[5], 6270, -15137);
        V t16a = x[0], t17 = x[1], t22 = x[6], t23a = x[7], t24a = x[8], t25 = x[9], t30 = x[14], t31a = x[15];
        x[0] = O.Add(t16a, t23a);
        x[1] = O.Add(t17, t22);
        x[2] = O.Add(t18a, t21a);
        x[3] = O.Add(t19, t20);
        x[12] = O.Add(t28, t27);
        x[13] = O.Add(t29a, t26a);
        x[14] = O.Add(t30, t25);
        x[15] = O.Add(t31a, t24a);
        V t20a = O.Sub(t19, t20), t21 = O.Sub(t18a, t21a), t22a = O.Sub(t17, t22), t23 = O.Sub(t16a, t23a);
        V t24 = O.Sub(t31a, t24a), t25a = O.Sub(t30, t25), t26 = O.Sub(t29a, t26a), t27a = O.Sub(t28, t27);
        x[4] = Mul(t27a, t20a, 11585, -11585);
        x[11] = Mul(t27a, t20a, 11585, 11585);
        x[5] = Mul(t26, t21, 11585, -11585);
        x[10] = Mul(t26, t21, 11585, 11585);
        x[6] = Mul(t25a, t22a, 11585, -11585);
        x[9] = Mul(t25a, t22a, 11585, 11585);
        x[7] = Mul(t24, t23, 11585, -11585);
        x[8] = Mul(t24, t23, 11585, 11585);
    }

    /// <param name="t">Scratch space of 48 elements.</param>
    public static void Idct32(Span<V> x, Span<V> t)
    {
        x = x[..32];
        t = t[..48];
        for (int i = 0; i < 16; i++)
        {
            t[i] = x[2 * i];
            t[i + 16] = x[2 * i + 1];
        }
        Idct16(t[..16], t[32..]);
        Odd32A(t.Slice(16, 16));
        Odd32B(t.Slice(16, 16));
        for (int i = 0; i < 16; i++)
        {
            V a = t[i], b = t[31 - i];
            x[i] = O.Add(a, b);
            x[31 - i] = O.Sub(a, b);
        }
    }

    public static void Iadst16(Span<V> x, Span<V> t)
    {
        x = x[..16];
        t = t[..16];
        Iadst16A(x, t);
        Iadst16B(x, t);
    }

    /// <summary>Input butterflies: t0a - t15a.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Iadst16A(Span<V> x, Span<V> t)
    {
        x = x[..16];
        t = t[..16];
        W a = O.Mad(x[15], x[0], 16364, 804), b = O.Mad(x[7], x[8], 11003, 12140);
        t[0] = O.Round(O.Add(a, b));
        t[8] = O.Round(O.Sub(a, b));
        a = O.Mad(x[15], x[0], 804, -16364);
        b = O.Mad(x[7], x[8], 12140, -11003);
        t[1] = O.Round(O.Add(a, b));
        t[9] = O.Round(O.Sub(a, b));
        a = O.Mad(x[13], x[2], 15893, 3981);
        b = O.Mad(x[5], x[10], 8423, 14053);
        t[2] = O.Round(O.Add(a, b));
        t[10] = O.Round(O.Sub(a, b));
        a = O.Mad(x[13], x[2], 3981, -15893);
        b = O.Mad(x[5], x[10], 14053, -8423);
        t[3] = O.Round(O.Add(a, b));
        t[11] = O.Round(O.Sub(a, b));
        a = O.Mad(x[11], x[4], 14811, 7005);
        b = O.Mad(x[3], x[12], 5520, 15426);
        t[4] = O.Round(O.Add(a, b));
        t[12] = O.Round(O.Sub(a, b));
        a = O.Mad(x[11], x[4], 7005, -14811);
        b = O.Mad(x[3], x[12], 15426, -5520);
        t[5] = O.Round(O.Add(a, b));
        t[13] = O.Round(O.Sub(a, b));
        a = O.Mad(x[9], x[6], 13160, 9760);
        b = O.Mad(x[1], x[14], 2404, 16207);
        t[6] = O.Round(O.Add(a, b));
        t[14] = O.Round(O.Sub(a, b));
        a = O.Mad(x[9], x[6], 9760, -13160);
        b = O.Mad(x[1], x[14], 16207, -2404);
        t[7] = O.Round(O.Add(a, b));
        t[15] = O.Round(O.Sub(a, b));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Iadst16B(Span<V> x, Span<V> t)
    {
        x = x[..16];
        t = t[..16];
        // the half fed by t0a - t7a
        V t0 = O.Add(t[0], t[4]), t1 = O.Add(t[1], t[5]), t2 = O.Add(t[2], t[6]), t3 = O.Add(t[3], t[7]);
        V t4 = O.Sub(t[0], t[4]), t5 = O.Sub(t[1], t[5]), t6 = O.Sub(t[2], t[6]), t7 = O.Sub(t[3], t[7]);
        W a = O.Mad(t4, t5, 15137, 6270), b = O.Mad(t4, t5, 6270, -15137);
        W c = O.Mad(t7, t6, 15137, -6270), d = O.Mad(t7, t6, 6270, 15137);
        x[0] = O.Add(t0, t2);
        x[15] = O.Neg(O.Add(t1, t3));
        V p = O.Sub(t0, t2), q = O.Sub(t1, t3);
        x[3] = O.Neg(O.Round(O.Add(a, c)));
        x[12] = O.Round(O.Add(b, d));
        t6 = O.Round(O.Sub(a, c));
        t7 = O.Round(O.Sub(b, d));
        x[7] = Mul(p, q, -11585, -11585);
        x[8] = Mul(p, q, 11585, -11585);
        x[4] = Mul(t7, t6, 11585, 11585);
        x[11] = Mul(t7, t6, 11585, -11585);

        // the half fed by t8a - t15a
        W w8 = O.Mad(t[8], t[9], 16069, 3196), w9 = O.Mad(t[8], t[9], 3196, -16069);
        W w12 = O.Mad(t[13], t[12], 16069, -3196), w13 = O.Mad(t[13], t[12], 3196, 16069);
        V t8a = O.Round(O.Add(w8, w12)), t9a = O.Round(O.Add(w9, w13));
        V t12a = O.Round(O.Sub(w8, w12)), t13a = O.Round(O.Sub(w9, w13));
        W w10 = O.Mad(t[10], t[11], 9102, 13623), w11 = O.Mad(t[10], t[11], 13623, -9102);
        W w14 = O.Mad(t[15], t[14], 9102, -13623), w15 = O.Mad(t[15], t[14], 13623, 9102);
        V t10a = O.Round(O.Add(w10, w14)), t11a = O.Round(O.Add(w11, w15));
        V t14a = O.Round(O.Sub(w10, w14)), t15a = O.Round(O.Sub(w11, w15));
        a = O.Mad(t12a, t13a, 15137, 6270);
        b = O.Mad(t12a, t13a, 6270, -15137);
        c = O.Mad(t15a, t14a, 15137, -6270);
        d = O.Mad(t15a, t14a, 6270, 15137);
        x[1] = O.Neg(O.Add(t8a, t10a));
        x[14] = O.Add(t9a, t11a);
        p = O.Sub(t8a, t10a);
        q = O.Sub(t9a, t11a);
        x[2] = O.Round(O.Add(a, c));
        x[13] = O.Neg(O.Round(O.Add(b, d)));
        t14a = O.Round(O.Sub(a, c));
        t15a = O.Round(O.Sub(b, d));
        x[6] = Mul(q, p, 11585, 11585);
        x[9] = Mul(q, p, 11585, -11585);
        x[5] = Mul(t14a, t15a, -11585, -11585);
        x[10] = Mul(t14a, t15a, 11585, -11585);
    }
}
