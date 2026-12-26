// Vector forms of sinf of the ARM optimized routines used by glibc (MIT licence). They do the operations of the version for CPUs with FMA
// in the same order and in double precision, so every result has the bits that the C library returns.
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Util;

public static class VectorMath
{
    private const double HalfPiInverse = 10680707.430881744, HalfPi = 1.5707963267948966;
    private const double S1 = -0.16666654943701084, S2 = 0.008332178146138854, S3 = -0.00019517298981385725;
    private const double C1 = -0.49999999725108224, C2 = 0.041666623324344516, C3 = -0.001388676379437604, C4 = 2.4390450703564542e-05;
    /// <summary>The fast argument reduction is for magnitudes below this one; NaN and infinity are excluded too.</summary>
    private const float Limit = 120;

    /// <summary>Replaces every value by its sine: what MathF.Sin returns, but several at a time.</summary>
    public static void Sin(Span<float> x)
    {
        int i = 0;
        if (Fma.IsSupported)
        {
            for (; i <= x.Length - 8; i += 8)
            {
                var d = x.Slice(i, 8);
                var v = Vector256.Create<float>(d);
                if (!Vector256.LessThanAll(Vector256.Abs(v), Vector256.Create(Limit)))
                {
                    foreach (ref float f in d) f = MathF.Sin(f);
                    continue;
                }
                var s = Avx512F.IsSupported
                    ? Avx512F.ConvertToVector256Single(Sin(Avx512F.ConvertToVector512Double(v)))
                    : Vector256.Create(Avx.ConvertToVector128Single(Sin(Avx.ConvertToVector256Double(v.GetLower()))), Avx.ConvertToVector128Single(Sin(Avx.ConvertToVector256Double(v.GetUpper()))));
                // tiny values, among them zeros with their sign, are returned as they are
                Vector256.ConditionalSelect(Vector256.LessThan(Vector256.Abs(v), Vector256.Create(1f / 4096)), v, s).CopyTo(d);
            }
        }
        for (; i < x.Length; i++) x[i] = MathF.Sin(x[i]);
    }

    private static Vector256<double> Sin(Vector256<double> x)
    {
        var n = Vector128.ShiftRightArithmetic(Avx.ConvertToVector128Int32WithTruncation(x * Vector256.Create(HalfPiInverse)) + Vector128.Create(0x800000), 24);
        x = Fma.MultiplyAddNegated(Avx.ConvertToVector256Double(n), Vector256.Create(HalfPi), x);
        var quadrant = Vector256.WidenLower(n.ToVector256());
        var x2 = x * x;
        // sine
        var x3 = x2 * x;
        var sin = Fma.MultiplyAdd(Fma.MultiplyAdd(x2, Vector256.Create(S3), Vector256.Create(S2)), x2 * x3, Fma.MultiplyAdd(x3, Vector256.Create(S1), x));
        // cosine
        var x4 = x2 * x2;
        var cos = Fma.MultiplyAdd(Fma.MultiplyAdd(x2, Vector256.Create(C4), Vector256.Create(C3)), x2 * x4,
            Fma.MultiplyAdd(x4, Vector256.Create(C2), Fma.MultiplyAdd(x2, Vector256.Create(C1), Vector256<double>.One)));
        var odd = Vector256.Equals(quadrant & Vector256<long>.One, Vector256<long>.One).AsDouble();
        return Vector256.ConditionalSelect(odd, cos, sin) ^ Vector256.ShiftLeft(quadrant & Vector256.Create(2L), 62).AsDouble();
    }

    private static Vector512<double> Sin(Vector512<double> x)
    {
        var n = Vector256.ShiftRightArithmetic(Avx512F.ConvertToVector256Int32WithTruncation(x * Vector512.Create(HalfPiInverse)) + Vector256.Create(0x800000), 24);
        x = Avx512F.FusedMultiplyAddNegated(Avx512F.ConvertToVector512Double(n), Vector512.Create(HalfPi), x);
        var quadrant = Vector512.WidenLower(n.ToVector512());
        var x2 = x * x;
        var x3 = x2 * x;
        var sin = Avx512F.FusedMultiplyAdd(Avx512F.FusedMultiplyAdd(x2, Vector512.Create(S3), Vector512.Create(S2)), x2 * x3, Avx512F.FusedMultiplyAdd(x3, Vector512.Create(S1), x));
        var x4 = x2 * x2;
        var cos = Avx512F.FusedMultiplyAdd(Avx512F.FusedMultiplyAdd(x2, Vector512.Create(C4), Vector512.Create(C3)), x2 * x4,
            Avx512F.FusedMultiplyAdd(x4, Vector512.Create(C2), Avx512F.FusedMultiplyAdd(x2, Vector512.Create(C1), Vector512<double>.One)));
        var odd = Vector512.Equals(quadrant & Vector512<long>.One, Vector512<long>.One).AsDouble();
        return Vector512.ConditionalSelect(odd, cos, sin) ^ Vector512.ShiftLeft(quadrant & Vector512.Create(2L), 62).AsDouble();
    }
}
