// Port of the 1-D transforms of libavcodec/vp9dsp_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Vpx;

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
    /// <summary>The operands of <see cref="Mul"/>, which are usually shared by two of them.</summary>
    static abstract W Zip(V a, V b);
    /// <summary>(a * ca + b * cb + 8192) >> 14.</summary>
    static abstract V Mul(W zipped, short ca, short cb);
    /// <summary>(a * c + 8192) >> 14.</summary>
    static abstract V Scale(V a, short c);
}

/// <summary>Which inputs of a transform are zero. Most blocks have only a few low frequencies, and that saves most of the first steps.</summary>
internal interface IVp9Inputs
{
    /// <summary>The upper half is zero.</summary>
    static abstract bool HalfZero { get; }
    /// <summary>Only the lowest quarter is not zero.</summary>
    static abstract bool MostZero { get; }
}
internal readonly struct AllInputs : IVp9Inputs { public static bool HalfZero => false; public static bool MostZero => false; }
internal readonly struct LowInputs : IVp9Inputs { public static bool HalfZero => true; public static bool MostZero => false; }
internal readonly struct FewInputs : IVp9Inputs { public static bool HalfZero => true; public static bool MostZero => true; }

/// <summary>Distance of the inputs of a transform: 2 when it does the even inputs of the next larger one.</summary>
internal interface IVp9Step { static abstract int Step { get; } }
internal readonly struct EveryInput : IVp9Step { public static int Step => 1; }
internal readonly struct EvenInputs : IVp9Step { public static int Step => 2; }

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Wide Zip(Vector128<short> a, Vector128<short> b) => new(Simd.ZipLow(a, b).AsInt32(), Simd.ZipHigh(a, b).AsInt32());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> Mul(Wide z, short ca, short cb)
    {
        var k = Vector128.Create((ushort)ca | cb << 16).AsInt16();
        var r = Vector128.Create(1 << 13);
        if (AvxVnni.IsSupported)
            return Sse2.PackSignedSaturate(AvxVnni.MultiplyWideningAndAdd(r, z.Lo.AsInt16(), k) >> 14, AvxVnni.MultiplyWideningAndAdd(r, z.Hi.AsInt16(), k) >> 14);
        return Simd.PackSs((Simd.MulAddPairs(z.Lo.AsInt16(), k) + r) >> 14, (Simd.MulAddPairs(z.Hi.AsInt16(), k) + r) >> 14);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> Scale(Vector128<short> a, short c)
    {
        if (Ssse3.IsSupported) return Ssse3.MultiplyHighRoundScale(a, Vector128.Create((short)(2 * c)));
        return Mul(Zip(a, Vector128<short>.Zero), c, 0);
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Wide Zip(Vector256<short> a, Vector256<short> b)
    {
        if (Avx2.IsSupported) return new(Avx2.UnpackLow(a, b).AsInt32(), Avx2.UnpackHigh(a, b).AsInt32());
        Lanes8.Wide l = Lanes8.Zip(a.GetLower(), b.GetLower()), h = Lanes8.Zip(a.GetUpper(), b.GetUpper());
        return new(Vector256.Create(l.Lo, h.Lo), Vector256.Create(l.Hi, h.Hi));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> Mul(Wide z, short ca, short cb)
    {
        var k = Vector256.Create((ushort)ca | cb << 16).AsInt16();
        var r = Vector256.Create(1 << 13);
        if (AvxVnni.IsSupported)
            return Avx2.PackSignedSaturate(AvxVnni.MultiplyWideningAndAdd(r, z.Lo.AsInt16(), k) >> 14, AvxVnni.MultiplyWideningAndAdd(r, z.Hi.AsInt16(), k) >> 14);
        if (Avx2.IsSupported) return Avx2.PackSignedSaturate((Avx2.MultiplyAddAdjacent(z.Lo.AsInt16(), k) + r) >> 14, (Avx2.MultiplyAddAdjacent(z.Hi.AsInt16(), k) + r) >> 14);
        return Vector256.Create(Lanes8.Mul(new(z.Lo.GetLower(), z.Hi.GetLower()), ca, cb), Lanes8.Mul(new(z.Lo.GetUpper(), z.Hi.GetUpper()), ca, cb));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> Scale(Vector256<short> a, short c)
    {
        if (Avx2.IsSupported) return Avx2.MultiplyHighRoundScale(a, Vector256.Create((short)(2 * c)));
        return Vector256.Create(Lanes8.Scale(a.GetLower(), c), Lanes8.Scale(a.GetUpper(), c));
    }
}

/// <summary>32 lanes of 16 bits, only used with AVX-512BW.</summary>
internal readonly struct Lanes32 : IVp9Lanes<Vector512<short>, Lanes32.Wide>
{
    public readonly struct Wide(Vector512<int> lo, Vector512<int> hi)
    {
        public readonly Vector512<int> Lo = lo, Hi = hi;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<short> Add(Vector512<short> a, Vector512<short> b) => a + b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<short> Sub(Vector512<short> a, Vector512<short> b) => a - b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector512<short> Neg(Vector512<short> a) => -a;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Wide Mad(Vector512<short> a, Vector512<short> b, short ca, short cb)
    {
        var k = Vector512.Create((ushort)ca | cb << 16).AsInt16();
        return new(Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(a, b), k), Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(a, b), k));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Wide Add(Wide a, Wide b) => new(a.Lo + b.Lo, a.Hi + b.Hi);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Wide Sub(Wide a, Wide b) => new(a.Lo - b.Lo, a.Hi - b.Hi);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<short> Round(Wide a)
    {
        var r = Vector512.Create(1 << 13);
        return Avx512BW.PackSignedSaturate((a.Lo + r) >> 14, (a.Hi + r) >> 14);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Wide Zip(Vector512<short> a, Vector512<short> b) => new(Avx512BW.UnpackLow(a, b).AsInt32(), Avx512BW.UnpackHigh(a, b).AsInt32());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<short> Mul(Wide z, short ca, short cb)
    {
        var k = Vector512.Create((ushort)ca | cb << 16).AsInt16();
        if (!AvxVnni.V512.IsSupported) return Round(new(Avx512BW.MultiplyAddAdjacent(z.Lo.AsInt16(), k), Avx512BW.MultiplyAddAdjacent(z.Hi.AsInt16(), k)));
        var r = Vector512.Create(1 << 13);
        return Avx512BW.PackSignedSaturate(AvxVnni.V512.MultiplyWideningAndAdd(r, z.Lo.AsInt16(), k) >> 14, AvxVnni.V512.MultiplyWideningAndAdd(r, z.Hi.AsInt16(), k) >> 14);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<short> Scale(Vector512<short> a, short c) => Avx512BW.MultiplyHighRoundScale(a, Vector512.Create((short)(2 * c)));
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
    // nothing is gained by sharing here
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Wide Zip(Vector256<int> a, Vector256<int> b) => new(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Mul(Wide z, short ca, short cb) => Round(Mad(z.Hi, z.Lo, ca, cb));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Scale(Vector256<int> a, short c) => Round(new((a >> 8) * c, (a & Vector256.Create(255)) * c));
}

/// <summary>
/// 1-D inverse transforms. The small ones work on local variables of the caller; the larger ones on spans whose element k holds
/// input or output k of every lane.
/// </summary>
internal static class Vp9Transform<O, V, W> where O : struct, IVp9Lanes<V, W>
{
    /// <summary>p = a * ca + b * cb, q = a * cc + b * cd, rounded. <paramref name="b"/> is one of the inputs that may be zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Rotate<Z>(V a, V b, short ca, short cb, short cc, short cd, out V p, out V q) where Z : struct, IVp9Inputs
    {
        if (Z.HalfZero)
        {
            p = O.Scale(a, ca);
            q = O.Scale(a, cc);
        }
        else Rotate(a, b, ca, cb, cc, cd, out p, out q);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Rotate(V a, V b, short ca, short cb, short cc, short cd, out V p, out V q)
    {
        W z = O.Zip(a, b);
        p = O.Mul(z, ca, cb);
        q = O.Mul(z, cc, cd);
    }

    /// <summary>(a, b) = (a + b, a - b); <paramref name="b"/> comes from inputs of the second quarter.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly<Z>(ref V a, ref V b) where Z : struct, IVp9Inputs
    {
        if (Z.MostZero) b = a; else Butterfly(ref a, ref b);
    }

    /// <summary><see cref="Rotate{Z}"/> for inputs of the second and third quarter.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RotateMiddle<Z>(V a, V b, short ca, short cb, short cc, short cd, out V p, out V q) where Z : struct, IVp9Inputs
    {
        if (Z.MostZero) p = q = default!; else Rotate<Z>(a, b, ca, cb, cc, cd, out p, out q);
    }

    /// <summary>(a, b) = (a + b, a - b).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly(ref V a, ref V b)
    {
        V t = O.Sub(a, b);
        a = O.Add(a, b);
        b = t;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Idct4(ref V a, ref V b, ref V c, ref V d)
    {
        Rotate(a, c, 11585, 11585, 11585, -11585, out V t0, out V t1);
        Rotate(b, d, 6270, -15137, 15137, 6270, out V t2, out V t3);
        a = O.Add(t0, t3);
        b = O.Add(t1, t2);
        c = O.Sub(t1, t2);
        d = O.Sub(t0, t3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Iadst4(ref V a, ref V b, ref V c, ref V d)
    {
        V x0 = O.Round(O.Add(O.Mad(a, c, 5283, 15212), O.Mad(d, b, 9929, 13377)));
        V x1 = O.Round(O.Add(O.Mad(a, c, 9929, -5283), O.Mad(d, b, -15212, 13377)));
        V x2 = O.Round(O.Add(O.Mad(a, c, 13377, -13377), O.Mad(d, b, 13377, 0)));
        d = O.Round(O.Add(O.Mad(a, c, 15212, 9929), O.Mad(d, b, -5283, -13377)));
        (a, b, c) = (x0, x1, x2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Idct8<Z>(ref V x0, ref V x1, ref V x2, ref V x3, ref V x4, ref V x5, ref V x6, ref V x7) where Z : struct, IVp9Inputs
    {
        V t0, t1;
        if (Z.HalfZero) t0 = t1 = O.Scale(x0, 11585);
        else Rotate(x0, x4, 11585, 11585, 11585, -11585, out t0, out t1);
        RotateMiddle<Z>(x2, x6, 6270, -15137, 15137, 6270, out V t2, out V t3);
        Rotate<Z>(x1, x7, 3196, -16069, 16069, 3196, out V t4, out V t7);
        RotateMiddle<Z>(x3, x5, -9102, 13623, 13623, 9102, out V t5, out V t6);
        Butterfly<Z>(ref t0, ref t3);
        Butterfly<Z>(ref t1, ref t2);
        Butterfly<Z>(ref t4, ref t5);
        Butterfly<Z>(ref t7, ref t6);
        Rotate(t6, t5, 11585, -11585, 11585, 11585, out t5, out t6);
        x0 = O.Add(t0, t7);
        x1 = O.Add(t1, t6);
        x2 = O.Add(t2, t5);
        x3 = O.Add(t3, t4);
        x4 = O.Sub(t3, t4);
        x5 = O.Sub(t2, t5);
        x6 = O.Sub(t1, t6);
        x7 = O.Sub(t0, t7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Iadst8(ref V x0, ref V x1, ref V x2, ref V x3, ref V x4, ref V x5, ref V x6, ref V x7)
    {
        W t0a = O.Mad(x7, x0, 16305, 1606), t1a = O.Mad(x7, x0, 1606, -16305);
        W t2a = O.Mad(x5, x2, 14449, 7723), t3a = O.Mad(x5, x2, 7723, -14449);
        W t4a = O.Mad(x3, x4, 10394, 12665), t5a = O.Mad(x3, x4, 12665, -10394);
        W t6a = O.Mad(x1, x6, 4756, 15679), t7a = O.Mad(x1, x6, 15679, -4756);
        V t0 = O.Round(O.Add(t0a, t4a)), t1 = O.Round(O.Add(t1a, t5a));
        V t2 = O.Round(O.Add(t2a, t6a)), t3 = O.Round(O.Add(t3a, t7a));
        V t4 = O.Round(O.Sub(t0a, t4a)), t5 = O.Round(O.Sub(t1a, t5a));
        V t6 = O.Round(O.Sub(t2a, t6a)), t7 = O.Round(O.Sub(t3a, t7a));
        t4a = O.Mad(t4, t5, 15137, 6270);
        t5a = O.Mad(t4, t5, 6270, -15137);
        t6a = O.Mad(t7, t6, 15137, -6270);
        t7a = O.Mad(t7, t6, 6270, 15137);
        x0 = O.Add(t0, t2);
        x7 = O.Neg(O.Add(t1, t3));
        t2 = O.Sub(t0, t2);
        t3 = O.Sub(t1, t3);
        x1 = O.Neg(O.Round(O.Add(t4a, t6a)));
        x6 = O.Round(O.Add(t5a, t7a));
        t6 = O.Round(O.Sub(t4a, t6a));
        t7 = O.Round(O.Sub(t5a, t7a));
        // the sign changes after the rounding
        Rotate(t2, t3, 11585, 11585, 11585, -11585, out x3, out x4);
        x3 = O.Neg(x3);
        Rotate(t6, t7, 11585, 11585, 11585, -11585, out x2, out x5);
        x5 = O.Neg(x5);
    }

    /// <summary>The odd inputs of a 16 point IDCT, xi is input 2 * i + 1; leaves t8a, t9, t10a, t11, t12, t13a, t14, t15a.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Odd16<Z>(ref V x0, ref V x1, ref V x2, ref V x3, ref V x4, ref V x5, ref V x6, ref V x7) where Z : struct, IVp9Inputs
    {
        Rotate<Z>(x0, x7, 1606, -16305, 16305, 1606, out V t8, out V t15);
        RotateMiddle<Z>(x3, x4, -10394, 12665, 12665, 10394, out V t9, out V t14);
        RotateMiddle<Z>(x2, x5, 7723, -14449, 14449, 7723, out V t10, out V t13);
        Rotate<Z>(x1, x6, -4756, 15679, 15679, 4756, out V t11, out V t12);
        Butterfly<Z>(ref t8, ref t9);
        Butterfly<Z>(ref t11, ref t10);
        Butterfly<Z>(ref t12, ref t13);
        Butterfly<Z>(ref t15, ref t14);
        Rotate(t14, t9, 6270, -15137, 15137, 6270, out t9, out t14);
        Rotate(t13, t10, -15137, -6270, 6270, -15137, out t10, out t13);
        x0 = O.Add(t8, t11);
        x7 = O.Add(t15, t12);
        x1 = O.Add(t9, t10);
        x6 = O.Add(t14, t13);
        Rotate(O.Sub(t14, t13), O.Sub(t9, t10), 11585, -11585, 11585, 11585, out x2, out x5);
        Rotate(O.Sub(t15, t12), O.Sub(t8, t11), 11585, -11585, 11585, 11585, out x3, out x4);
    }

    /// <summary>16 points; the result goes to <paramref name="o"/>, which may be the same span.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Idct16<Z, S>(ReadOnlySpan<V> x, Span<V> o) where Z : struct, IVp9Inputs where S : struct, IVp9Step
    {
        int step = S.Step;
        x = x[..(16 * step)];
        o = o[..16];
        V e0 = x[0], e1 = x[2 * step], e2 = x[4 * step], e3 = x[6 * step], e4 = default!, e5 = default!, e6 = default!, e7 = default!;
        V o0 = x[step], o1 = x[3 * step], o2 = x[5 * step], o3 = x[7 * step], o4 = default!, o5 = default!, o6 = default!, o7 = default!;
        if (!Z.HalfZero)
        {
            (e4, e5, e6, e7) = (x[8 * step], x[10 * step], x[12 * step], x[14 * step]);
            (o4, o5, o6, o7) = (x[9 * step], x[11 * step], x[13 * step], x[15 * step]);
        }
        Idct8<Z>(ref e0, ref e1, ref e2, ref e3, ref e4, ref e5, ref e6, ref e7);
        Odd16<Z>(ref o0, ref o1, ref o2, ref o3, ref o4, ref o5, ref o6, ref o7);
        o[0] = O.Add(e0, o7);
        o[1] = O.Add(e1, o6);
        o[2] = O.Add(e2, o5);
        o[3] = O.Add(e3, o4);
        o[4] = O.Add(e4, o3);
        o[5] = O.Add(e5, o2);
        o[6] = O.Add(e6, o1);
        o[7] = O.Add(e7, o0);
        o[8] = O.Sub(e7, o0);
        o[9] = O.Sub(e6, o1);
        o[10] = O.Sub(e5, o2);
        o[11] = O.Sub(e4, o3);
        o[12] = O.Sub(e3, o4);
        o[13] = O.Sub(e2, o5);
        o[14] = O.Sub(e1, o6);
        o[15] = O.Sub(e0, o7);
    }

    /// <summary>The odd inputs x[1], x[3], ... x[31] of the 32 point IDCT; leaves t16 ... t31 as added to the even part.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Odd32<Z>(ReadOnlySpan<V> x, Span<V> o) where Z : struct, IVp9Inputs
    {
        x = x[..32];
        o = o[..16];
        V h1 = default!, h3 = default!, h5 = default!, h7 = default!, h9 = default!, h11 = default!, h13 = default!, h15 = default!;
        if (!Z.HalfZero) (h1, h3, h5, h7, h9, h11, h13, h15) = (x[17], x[19], x[21], x[23], x[25], x[27], x[29], x[31]);
        Rotate<Z>(x[1], h15, 804, -16364, 16364, 804, out V t16, out V t31);
        RotateMiddle<Z>(x[15], h1, -11003, 12140, 12140, 11003, out V t17, out V t30);
        RotateMiddle<Z>(x[9], h7, 7005, -14811, 14811, 7005, out V t18, out V t29);
        Rotate<Z>(x[7], h9, -5520, 15426, 15426, 5520, out V t19, out V t28);
        Butterfly<Z>(ref t16, ref t17);
        Butterfly<Z>(ref t19, ref t18);
        Butterfly<Z>(ref t28, ref t29);
        Butterfly<Z>(ref t31, ref t30);
        Rotate(t30, t17, 3196, -16069, 16069, 3196, out t17, out t30);
        Rotate(t29, t18, -16069, -3196, 3196, -16069, out t18, out t29);
        Butterfly(ref t16, ref t19);
        Butterfly(ref t17, ref t18);
        Butterfly(ref t30, ref t29);
        Butterfly(ref t31, ref t28);
        Rotate(t29, t18, 6270, -15137, 15137, 6270, out t18, out t29);
        Rotate(t28, t19, 6270, -15137, 15137, 6270, out t19, out t28);

        Rotate<Z>(x[5], h11, 3981, -15893, 15893, 3981, out V t20, out V t27);
        RotateMiddle<Z>(x[11], h5, -8423, 14053, 14053, 8423, out V t21, out V t26);
        RotateMiddle<Z>(x[13], h3, 9760, -13160, 13160, 9760, out V t22, out V t25);
        Rotate<Z>(x[3], h13, -2404, 16207, 16207, 2404, out V t23, out V t24);
        Butterfly<Z>(ref t20, ref t21);
        Butterfly<Z>(ref t23, ref t22);
        Butterfly<Z>(ref t24, ref t25);
        Butterfly<Z>(ref t27, ref t26);
        Rotate(t26, t21, 13623, -9102, 9102, 13623, out t21, out t26);
        Rotate(t25, t22, -9102, -13623, 13623, -9102, out t22, out t25);
        Butterfly(ref t23, ref t20);
        Butterfly(ref t22, ref t21);
        Butterfly(ref t24, ref t27);
        Butterfly(ref t25, ref t26);
        Rotate(t27, t20, -15137, -6270, 6270, -15137, out t20, out t27);
        Rotate(t26, t21, -15137, -6270, 6270, -15137, out t21, out t26);

        o[0] = O.Add(t16, t23);
        o[1] = O.Add(t17, t22);
        o[2] = O.Add(t18, t21);
        o[3] = O.Add(t19, t20);
        o[12] = O.Add(t28, t27);
        o[13] = O.Add(t29, t26);
        o[14] = O.Add(t30, t25);
        o[15] = O.Add(t31, t24);
        Rotate(O.Sub(t28, t27), O.Sub(t19, t20), 11585, -11585, 11585, 11585, out V p, out V q);
        (o[4], o[11]) = (p, q);
        Rotate(O.Sub(t29, t26), O.Sub(t18, t21), 11585, -11585, 11585, 11585, out p, out q);
        (o[5], o[10]) = (p, q);
        Rotate(O.Sub(t30, t25), O.Sub(t17, t22), 11585, -11585, 11585, 11585, out p, out q);
        (o[6], o[9]) = (p, q);
        Rotate(O.Sub(t31, t24), O.Sub(t16, t23), 11585, -11585, 11585, 11585, out p, out q);
        (o[7], o[8]) = (p, q);
    }

    /// <param name="t">Scratch space of 32 elements.</param>
    public static void Idct32<Z>(Span<V> x, Span<V> t) where Z : struct, IVp9Inputs
    {
        x = x[..32];
        t = t[..32];
        Idct16<Z, EvenInputs>(x, t);
        Odd32<Z>(x, t[16..]);
        for (int i = 0; i < 16; i++)
        {
            V a = t[i], b = t[31 - i];
            x[i] = O.Add(a, b);
            x[31 - i] = O.Sub(a, b);
        }
    }

    public static void Iadst16<Z>(Span<V> x, Span<V> t) where Z : struct, IVp9Inputs
    {
        x = x[..16];
        t = t[..16];
        Iadst16A<Z>(x, t);
        Iadst16B(x, t);
    }

    /// <summary>p, q = a0 * c0 + a1 * c1 +- (b0 * d0 + b1 * d1). a0 and b1 are the inputs that may be zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Sums<Z>(V a0, V a1, V b0, V b1, short c0, short c1, short d0, short d1, out V p, out V q) where Z : struct, IVp9Inputs
    {
        if (Z.HalfZero)
        {
            W z = O.Zip(a1, b0);
            p = O.Mul(z, c1, d0);
            q = O.Mul(z, c1, (short)-d0);
        }
        else
        {
            W a = O.Mad(a0, a1, c0, c1), b = O.Mad(b0, b1, d0, d1);
            p = O.Round(O.Add(a, b));
            q = O.Round(O.Sub(a, b));
        }
    }

    /// <summary>Input butterflies: t0a - t15a.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Iadst16A<Z>(Span<V> x, Span<V> t) where Z : struct, IVp9Inputs
    {
        x = x[..16];
        t = t[..16];
        V h8 = default!, h9 = default!, h10 = default!, h11 = default!, h12 = default!, h13 = default!, h14 = default!, h15 = default!;
        if (!Z.HalfZero) (h8, h9, h10, h11, h12, h13, h14, h15) = (x[8], x[9], x[10], x[11], x[12], x[13], x[14], x[15]);
        Sums<Z>(h15, x[0], x[7], h8, 16364, 804, 11003, 12140, out V p, out V q);
        (t[0], t[8]) = (p, q);
        Sums<Z>(h15, x[0], x[7], h8, 804, -16364, 12140, -11003, out p, out q);
        (t[1], t[9]) = (p, q);
        Sums<Z>(h13, x[2], x[5], h10, 15893, 3981, 8423, 14053, out p, out q);
        (t[2], t[10]) = (p, q);
        Sums<Z>(h13, x[2], x[5], h10, 3981, -15893, 14053, -8423, out p, out q);
        (t[3], t[11]) = (p, q);
        Sums<Z>(h11, x[4], x[3], h12, 14811, 7005, 5520, 15426, out p, out q);
        (t[4], t[12]) = (p, q);
        Sums<Z>(h11, x[4], x[3], h12, 7005, -14811, 15426, -5520, out p, out q);
        (t[5], t[13]) = (p, q);
        Sums<Z>(h9, x[6], x[1], h14, 13160, 9760, 2404, 16207, out p, out q);
        (t[6], t[14]) = (p, q);
        Sums<Z>(h9, x[6], x[1], h14, 9760, -13160, 16207, -2404, out p, out q);
        (t[7], t[15]) = (p, q);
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
        Rotate(p, q, -11585, -11585, 11585, -11585, out p, out q);
        (x[7], x[8]) = (p, q);
        Rotate(t7, t6, 11585, 11585, 11585, -11585, out p, out q);
        (x[4], x[11]) = (p, q);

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
        Rotate(q, p, 11585, 11585, 11585, -11585, out p, out q);
        (x[6], x[9]) = (p, q);
        Rotate(t14a, t15a, -11585, -11585, 11585, -11585, out p, out q);
        (x[5], x[10]) = (p, q);
    }
}
