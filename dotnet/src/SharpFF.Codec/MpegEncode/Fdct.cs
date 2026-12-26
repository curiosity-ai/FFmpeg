// Port of libavcodec/jfdctint_template.c (8 bit and high bit depth), libavcodec/jfdctfst.c and libavcodec/faandct.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.MpegEncode;

/// <summary>The forward DCTs selected by -dct int, fastint and faan, with their 2-4-8 variants for interlaced DV.</summary>
internal static class Fdct
{
    /// <summary>ff_jpeg_fdct_islow_8: pass1 = 4, output shift 4. High bit depth: pass1 = 1, output shift 2.</summary>
    public static void Int8(Span<short> d) => Islow(d, 4, 4, false);
    public static void Int8Of248(Span<short> d) => Islow(d, 4, 4, true);
    public static void Int10(Span<short> d) => Islow(d, 1, 2, false);

    private static void Islow(Span<short> d, int pass1, int outShift, bool f248)
    {
        d = d[..64];
        if (Avx2.IsSupported)
        {
            IslowAvx2(d, pass1, outShift, f248);
            return;
        }
        for (int i = 0; i < 64; i += 8) IslowLine(d[i..], 1, 13 - pass1, true, pass1);
        for (int i = 0; i < 8; i++)
            if (f248) Islow248Column(d[i..], outShift);
            else IslowLine(d[i..], 8, 13 + outShift, false, outShift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static short Descale(int x, int n) => (short)(x + (1 << (n - 1)) >> n);

    private static void IslowLine(Span<short> p, int s, int shift, bool row, int dcShift)
    {
        int t0 = p[0] + p[7 * s], t7 = p[0] - p[7 * s], t1 = p[s] + p[6 * s], t6 = p[s] - p[6 * s];
        int t2 = p[2 * s] + p[5 * s], t5 = p[2 * s] - p[5 * s], t3 = p[3 * s] + p[4 * s], t4 = p[3 * s] - p[4 * s];
        int t10 = t0 + t3, t13 = t0 - t3, t11 = t1 + t2, t12 = t1 - t2;
        p[0] = row ? (short)((t10 + t11) << dcShift) : Descale(t10 + t11, dcShift);
        p[4 * s] = row ? (short)((t10 - t11) << dcShift) : Descale(t10 - t11, dcShift);
        int z1 = (t12 + t13) * 4433;
        p[2 * s] = Descale(z1 + t13 * 6270, shift);
        p[6 * s] = Descale(z1 - t12 * 15137, shift);
        z1 = t4 + t7;
        int z2 = t5 + t6, z3 = t4 + t6, z4 = t5 + t7, z5 = (z3 + z4) * 9633;
        t4 *= 2446;
        t5 *= 16819;
        t6 *= 25172;
        t7 *= 12299;
        z1 *= -7373;
        z2 *= -20995;
        z3 = z3 * -16069 + z5;
        z4 = z4 * -3196 + z5;
        p[7 * s] = Descale(t4 + z1 + z3, shift);
        p[5 * s] = Descale(t5 + z2 + z4, shift);
        p[3 * s] = Descale(t6 + z2 + z3, shift);
        p[s] = Descale(t7 + z1 + z4, shift);
    }

    private static void Islow248Column(Span<short> p, int outShift)
    {
        int t0 = p[0] + p[8], t1 = p[16] + p[24], t2 = p[32] + p[40], t3 = p[48] + p[56];
        int t4 = p[0] - p[8], t5 = p[16] - p[24], t6 = p[32] - p[40], t7 = p[48] - p[56];
        Half(p, 0, t0 + t3, t1 + t2, t1 - t2, t0 - t3);
        Half(p, 8, t4 + t7, t5 + t6, t5 - t6, t4 - t7);

        void Half(Span<short> p, int o, int t10, int t11, int t12, int t13)
        {
            p[o] = Descale(t10 + t11, outShift);
            p[o + 32] = Descale(t10 - t11, outShift);
            int z1 = (t12 + t13) * 4433;
            p[o + 16] = Descale(z1 + t13 * 6270, 13 + outShift);
            p[o + 48] = Descale(z1 - t12 * 15137, 13 + outShift);
        }
    }

    // ---- AVX2: eight lines at a time on 32-bit integers

    private static void IslowAvx2(Span<short> d, int pass1, int outShift, bool f248)
    {
        var v0 = Load(d, 0);
        var v1 = Load(d, 8);
        var v2 = Load(d, 16);
        var v3 = Load(d, 24);
        var v4 = Load(d, 32);
        var v5 = Load(d, 40);
        var v6 = Load(d, 48);
        var v7 = Load(d, 56);
        Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Lines(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7, 13 - pass1, true, pass1);
        // the C code stores the first pass as int16
        v0 = Wrap(v0); v1 = Wrap(v1); v2 = Wrap(v2); v3 = Wrap(v3);
        v4 = Wrap(v4); v5 = Wrap(v5); v6 = Wrap(v6); v7 = Wrap(v7);
        Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        if (!f248) Lines(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7, 13 + outShift, false, outShift);
        else
        {
            var (t0, t4, t1, t5) = (v0 + v1, v0 - v1, v2 + v3, v2 - v3);
            var (t2, t6, t3, t7) = (v4 + v5, v4 - v5, v6 + v7, v6 - v7);
            Even(t0 + t3, t1 + t2, t1 - t2, t0 - t3, out v0, out v2, out v4, out v6, 13 + outShift, outShift);
            Even(t4 + t7, t5 + t6, t5 - t6, t4 - t7, out v1, out v3, out v5, out v7, 13 + outShift, outShift);
        }
        Store(d, 0, v0, v1);
        Store(d, 16, v2, v3);
        Store(d, 32, v4, v5);
        Store(d, 48, v6, v7);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Load(Span<short> s, int o) => Avx2.ConvertToVector256Int32(Vector128.Create((ReadOnlySpan<short>)s.Slice(o, 8)));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Wrap(Vector256<int> v) => v << 16 >> 16;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Store(Span<short> s, int o, Vector256<int> a, Vector256<int> b) =>
            Avx2.Permute4x64(Avx2.PackSignedSaturate(a << 16 >> 16, b << 16 >> 16).AsInt64(), 0xd8).AsInt16().CopyTo(s.Slice(o, 16));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Mul(Vector256<int> v, int c) => Avx2.MultiplyLow(v, Vector256.Create(c));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Round(Vector256<int> v, int n) => Avx2.ShiftRightArithmetic(v + Vector256.Create(1 << (n - 1)), Vector128.CreateScalar(n));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Even(Vector256<int> t10, Vector256<int> t11, Vector256<int> t12, Vector256<int> t13,
        out Vector256<int> o0, out Vector256<int> o2, out Vector256<int> o4, out Vector256<int> o6, int shift, int dcShift)
    {
        o0 = Round(t10 + t11, dcShift);
        o4 = Round(t10 - t11, dcShift);
        var z1 = Mul(t12 + t13, 4433);
        o2 = Round(z1 + Mul(t13, 6270), shift);
        o6 = Round(z1 - Mul(t12, 15137), shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Lines(ref Vector256<int> v0, ref Vector256<int> v1, ref Vector256<int> v2, ref Vector256<int> v3,
        ref Vector256<int> v4, ref Vector256<int> v5, ref Vector256<int> v6, ref Vector256<int> v7, int shift, bool row, int dcShift)
    {
        var (t0, t7, t1, t6) = (v0 + v7, v0 - v7, v1 + v6, v1 - v6);
        var (t2, t5, t3, t4) = (v2 + v5, v2 - v5, v3 + v4, v3 - v4);
        var (t10, t13, t11, t12) = (t0 + t3, t0 - t3, t1 + t2, t1 - t2);
        if (row)
        {
            v0 = Avx2.ShiftLeftLogical(t10 + t11, Vector128.CreateScalar(dcShift));
            v4 = Avx2.ShiftLeftLogical(t10 - t11, Vector128.CreateScalar(dcShift));
            var e = Mul(t12 + t13, 4433);
            v2 = Round(e + Mul(t13, 6270), shift);
            v6 = Round(e - Mul(t12, 15137), shift);
        }
        else Even(t10, t11, t12, t13, out v0, out v2, out v4, out v6, shift, dcShift);
        var (z1, z2, z3, z4) = (t4 + t7, t5 + t6, t4 + t6, t5 + t7);
        var z5 = Mul(z3 + z4, 9633);
        z1 = Mul(z1, -7373);
        z2 = Mul(z2, -20995);
        z3 = Mul(z3, -16069) + z5;
        z4 = Mul(z4, -3196) + z5;
        v7 = Round(Mul(t4, 2446) + z1 + z3, shift);
        v5 = Round(Mul(t5, 16819) + z2 + z4, shift);
        v3 = Round(Mul(t6, 25172) + z2 + z3, shift);
        v1 = Round(Mul(t7, 12299) + z1 + z4, shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector256<int> a, ref Vector256<int> b, ref Vector256<int> c, ref Vector256<int> d,
        ref Vector256<int> e, ref Vector256<int> f, ref Vector256<int> g, ref Vector256<int> h)
    {
        var (ab0, ab1) = (Avx2.UnpackLow(a, b).AsInt64(), Avx2.UnpackHigh(a, b).AsInt64());
        var (cd0, cd1) = (Avx2.UnpackLow(c, d).AsInt64(), Avx2.UnpackHigh(c, d).AsInt64());
        var (ef0, ef1) = (Avx2.UnpackLow(e, f).AsInt64(), Avx2.UnpackHigh(e, f).AsInt64());
        var (gh0, gh1) = (Avx2.UnpackLow(g, h).AsInt64(), Avx2.UnpackHigh(g, h).AsInt64());
        var (p0, p1, p2, p3) = (Avx2.UnpackLow(ab0, cd0).AsInt32(), Avx2.UnpackHigh(ab0, cd0).AsInt32(), Avx2.UnpackLow(ab1, cd1).AsInt32(), Avx2.UnpackHigh(ab1, cd1).AsInt32());
        var (q0, q1, q2, q3) = (Avx2.UnpackLow(ef0, gh0).AsInt32(), Avx2.UnpackHigh(ef0, gh0).AsInt32(), Avx2.UnpackLow(ef1, gh1).AsInt32(), Avx2.UnpackHigh(ef1, gh1).AsInt32());
        a = Avx2.Permute2x128(p0, q0, 0x20);
        b = Avx2.Permute2x128(p1, q1, 0x20);
        c = Avx2.Permute2x128(p2, q2, 0x20);
        d = Avx2.Permute2x128(p3, q3, 0x20);
        e = Avx2.Permute2x128(p0, q0, 0x31);
        f = Avx2.Permute2x128(p1, q1, 0x31);
        g = Avx2.Permute2x128(p2, q2, 0x31);
        h = Avx2.Permute2x128(p3, q3, 0x31);
    }

    // ---- ff_fdct_ifast

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int M(int v, int c) => (short)(v * c >> 8);

    public static void IFast(Span<short> d)
    {
        d = d[..64];
        for (int i = 0; i < 64; i += 8) IFastLine(d[i..], 1);
        for (int i = 0; i < 8; i++) IFastLine(d[i..], 8);
    }

    public static void IFast248(Span<short> d)
    {
        d = d[..64];
        for (int i = 0; i < 64; i += 8) IFastLine(d[i..], 1);
        for (int i = 0; i < 8; i++)
        {
            var p = d[i..];
            int t0 = p[0] + p[8], t1 = p[16] + p[24], t2 = p[32] + p[40], t3 = p[48] + p[56];
            int t4 = p[0] - p[8], t5 = p[16] - p[24], t6 = p[32] - p[40], t7 = p[48] - p[56];
            Half(p, 0, t0 + t3, t1 + t2, t1 - t2, t0 - t3);
            Half(p, 8, t4 + t7, t5 + t6, t5 - t6, t4 - t7);
        }

        static void Half(Span<short> p, int o, int t10, int t11, int t12, int t13)
        {
            p[o] = (short)(t10 + t11);
            p[o + 32] = (short)(t10 - t11);
            int z1 = M(t12 + t13, 181);
            p[o + 16] = (short)(t13 + z1);
            p[o + 48] = (short)(t13 - z1);
        }
    }

    private static void IFastLine(Span<short> p, int s)
    {
        int t0 = p[0] + p[7 * s], t7 = p[0] - p[7 * s], t1 = p[s] + p[6 * s], t6 = p[s] - p[6 * s];
        int t2 = p[2 * s] + p[5 * s], t5 = p[2 * s] - p[5 * s], t3 = p[3 * s] + p[4 * s], t4 = p[3 * s] - p[4 * s];
        int t10 = t0 + t3, t13 = t0 - t3, t11 = t1 + t2, t12 = t1 - t2;
        p[0] = (short)(t10 + t11);
        p[4 * s] = (short)(t10 - t11);
        int z1 = M(t12 + t13, 181);
        p[2 * s] = (short)(t13 + z1);
        p[6 * s] = (short)(t13 - z1);
        t10 = t4 + t5;
        t11 = t5 + t6;
        t12 = t6 + t7;
        int z5 = M(t10 - t12, 98), z2 = M(t10, 139) + z5, z4 = M(t12, 334) + z5, z3 = M(t11, 181);
        int z11 = t7 + z3, z13 = t7 - z3;
        p[5 * s] = (short)(z13 + z2);
        p[3 * s] = (short)(z13 - z2);
        p[s] = (short)(z11 + z4);
        p[7 * s] = (short)(z11 - z4);
    }

    // ---- ff_faandct

    private const double A1 = 0.70710678118654752440, A2 = 0.54119610014619698435, A5 = 0.38268343236508977170, A4 = 1.30656296487637652774;
    private static readonly float[] s_postscale = MakePostscale();

    private static float[] MakePostscale()
    {
        double[] b = [1.0, 0.720959822006947913789091890943021267, 0.765366864730179543456919968060797734, 0.850430094767256448766702844371412325,
            1.0, 1.272758580572833938461007018281767032, 1.847759065022573512256366378793576574, 3.624509785411551372409941227504289587];
        var r = new float[64];
        for (int i = 0; i < 64; i++) r[i] = (float)(b[i >> 3] * b[i & 7]);
        return r;
    }

    private static short Lrint(float v) => (short)(int)MathF.Round(v, MidpointRounding.ToEven);

    private static void FaanLine(Span<float> v)
    {
        float t0 = v[0] + v[7], t7 = v[0] - v[7], t1 = v[1] + v[6], t6 = v[1] - v[6], t2 = v[2] + v[5], t5 = v[2] - v[5], t3 = v[3] + v[4], t4 = v[3] - v[4];
        float t10 = t0 + t3, t13 = t0 - t3, t11 = t1 + t2, t12 = t1 - t2;
        v[0] = t10 + t11;
        v[4] = t10 - t11;
        t12 += t13;
        t12 = (float)(t12 * A1);
        v[2] = t13 + t12;
        v[6] = t13 - t12;
        t4 += t5;
        t5 += t6;
        t6 += t7;
        float z2 = (float)(t4 * (A2 + A5) - t6 * A5), z4 = (float)(t6 * (A4 - A5) + t4 * A5);
        t5 = (float)(t5 * A1);
        float z11 = t7 + t5, z13 = t7 - t5;
        v[5] = z13 + z2;
        v[3] = z13 - z2;
        v[1] = z11 + z4;
        v[7] = z11 - z4;
    }

    public static void Faan(Span<short> d)
    {
        d = d[..64];
        Span<float> t = stackalloc float[64], c = stackalloc float[8];
        FaanRows(t, d);
        for (int i = 0; i < 8; i++)
        {
            for (int j = 0; j < 8; j++) c[j] = t[8 * j + i];
            FaanLine(c);
            for (int j = 0; j < 8; j++) d[8 * j + i] = Lrint(s_postscale[8 * j + i] * c[j]);
        }
    }

    private static void FaanRows(Span<float> t, Span<short> d)
    {
        for (int i = 0; i < 64; i++) t[i] = d[i]; // sums of two int16 values are exact in float
        for (int i = 0; i < 64; i += 8) FaanLine(t.Slice(i, 8));
    }

    public static void Faan248(Span<short> d)
    {
        d = d[..64];
        Span<float> t = stackalloc float[64];
        FaanRows(t, d);
        for (int i = 0; i < 8; i++)
        {
            var p = t[i..];
            float t0 = p[0] + p[8], t1 = p[16] + p[24], t2 = p[32] + p[40], t3 = p[48] + p[56];
            float t4 = p[0] - p[8], t5 = p[16] - p[24], t6 = p[32] - p[40], t7 = p[48] - p[56];
            Half(d[i..], 0, t0 + t3, t1 + t2, t1 - t2, t0 - t3, i);
            Half(d[i..], 8, t4 + t7, t5 + t6, t5 - t6, t4 - t7, i);
        }

        static void Half(Span<short> d, int o, float t10, float t11, float t12, float t13, int i)
        {
            var ps = s_postscale;
            d[o] = Lrint(ps[i] * (t10 + t11));
            d[o + 32] = Lrint(ps[32 + i] * (t10 - t11));
            t12 += t13;
            t12 = (float)(t12 * A1);
            d[o + 16] = Lrint(ps[16 + i] * (t13 + t12));
            d[o + 48] = Lrint(ps[48 + i] * (t13 - t12));
        }
    }
}
