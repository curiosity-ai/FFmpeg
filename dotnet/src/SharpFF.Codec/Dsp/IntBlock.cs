// Helpers for transforms with 32-bit coefficients.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.Dsp;

/// <summary>8x8 integers in eight vectors.</summary>
internal static class IntBlock
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Transpose(ref Vector256<int> a, ref Vector256<int> b, ref Vector256<int> c, ref Vector256<int> d,
        ref Vector256<int> e, ref Vector256<int> f, ref Vector256<int> g, ref Vector256<int> h)
    {
        // four parts of 4x4
        Vector128<int> a0 = a.GetLower(), b0 = b.GetLower(), c0 = c.GetLower(), d0 = d.GetLower(), a1 = a.GetUpper(), b1 = b.GetUpper(), c1 = c.GetUpper(), d1 = d.GetUpper();
        Vector128<int> e0 = e.GetLower(), f0 = f.GetLower(), g0 = g.GetLower(), h0 = h.GetLower(), e1 = e.GetUpper(), f1 = f.GetUpper(), g1 = g.GetUpper(), h1 = h.GetUpper();
        Simd.Transpose4(ref a0, ref b0, ref c0, ref d0);
        Simd.Transpose4(ref a1, ref b1, ref c1, ref d1);
        Simd.Transpose4(ref e0, ref f0, ref g0, ref h0);
        Simd.Transpose4(ref e1, ref f1, ref g1, ref h1);
        (a, b, c, d) = (Vector256.Create(a0, e0), Vector256.Create(b0, f0), Vector256.Create(c0, g0), Vector256.Create(d0, h0));
        (e, f, g, h) = (Vector256.Create(a1, e1), Vector256.Create(b1, f1), Vector256.Create(c1, g1), Vector256.Create(d1, h1));
    }
}
