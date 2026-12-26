// Port of parts of libavutil/x86/float_dsp.asm (LGPL-2.1-or-later): the sums are done in the order of the FMA3 and AVX versions,
// so the results are the same as those of C on processors that have these.
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Filter;

internal static class Dsp<T> where T : struct, IBinaryFloatingPointIeee754<T>
{
    /// <summary>sum + a * b, with one rounding where the processor has FMA.</summary>
    private static Vector256<T> Mla(Vector256<T> sum, Vector256<T> a, Vector256<T> b) => !Fma.IsSupported ? sum + a * b
        : typeof(T) == typeof(float) ? Fma.MultiplyAdd(a.AsSingle(), b.AsSingle(), sum.AsSingle()).As<float, T>()
        : Fma.MultiplyAdd(a.AsDouble(), b.AsDouble(), sum.AsDouble()).As<double, T>();

    /// <summary>scalarproduct_float and scalarproduct_double; the length is a multiple of 16, or of 4 for float.</summary>
    public static T Dot(ReadOnlySpan<T> a, ReadOnlySpan<T> b)
    {
        b = b[..a.Length];
        int w = Vector256<T>.Count;
        Vector256<T> m0 = default, m1 = default, m2 = default, m3 = default;
        if (typeof(T) == typeof(double))
        {
            for (; a.Length >= 16 && b.Length >= 16; a = a[16..], b = b[16..])
            {
                m0 += Vector256.Create(a) * Vector256.Create(b);
                m1 += Vector256.Create(a[w..]) * Vector256.Create(b[w..]);
                m2 += Vector256.Create(a[(2 * w)..]) * Vector256.Create(b[(2 * w)..]);
                m3 += Vector256.Create(a[(3 * w)..]) * Vector256.Create(b[(3 * w)..]);
            }
            m0 = m0 + m1 + (m2 + m3);
            var d = m0.GetLower() + m0.GetUpper();
            return d[0] + d[1];
        }
        if (a.Length >= 32)
        {
            for (; a.Length >= 32 && b.Length >= 32; a = a[32..], b = b[32..])
            {
                m0 = Mla(m0, Vector256.Create(a), Vector256.Create(b));
                m1 = Mla(m1, Vector256.Create(a[w..]), Vector256.Create(b[w..]));
                m2 = Mla(m2, Vector256.Create(a[(2 * w)..]), Vector256.Create(b[(2 * w)..]));
                m3 = Mla(m3, Vector256.Create(a[(3 * w)..]), Vector256.Create(b[(3 * w)..]));
            }
            m0 += m2;
            m1 += m3;
        }
        if (a.Length >= 16 && b.Length >= 16)
        {
            m0 = Mla(m0, Vector256.Create(a), Vector256.Create(b));
            m1 = Mla(m1, Vector256.Create(a[w..]), Vector256.Create(b[w..]));
        }
        m0 += m1;
        int rest = a.Length & 15;
        a = a[^rest..];
        b = b[^rest..];
        if (a.Length >= 8 && b.Length >= 8)
        {
            m0 = Mla(m0, Vector256.Create(a), Vector256.Create(b));
            a = a[8..];
            b = b[8..];
        }
        var x = m0.GetLower() + m0.GetUpper();
        if (a.Length >= 4 && b.Length >= 4)
        {
            Vector128<T> p = Vector128.Create(a), q = Vector128.Create(b);
            x = Fma.IsSupported ? Fma.MultiplyAdd(p.AsSingle(), q.AsSingle(), x.AsSingle()).As<float, T>() : x + p * q;
        }
        return x[1] + x[3] + (x[0] + x[2]);
    }

    /// <summary>vector_fmac_scalar: d += s * m, with one rounding where the processor has FMA.</summary>
    public static void Mac(Span<T> d, ReadOnlySpan<T> s, T m)
    {
        s = s[..d.Length];
        int w = Vector256<T>.Count;
        var v = Vector256.Create(m);
        for (; d.Length >= w && s.Length >= w; d = d[w..], s = s[w..])
        {
            Vector256<T> a = Vector256.Create(s), b = Vector256.Create<T>(d);
            Mla(b, a, v).CopyTo(d);
        }
        for (int i = 0; i < d.Length; i++) d[i] = Fma.IsSupported ? T.FusedMultiplyAdd(s[i], m, d[i]) : d[i] + s[i] * m;
    }

    /// <summary>d += s * m with two roundings, as compiled C code does it.</summary>
    public static void AddScaled(Span<T> d, ReadOnlySpan<T> s, T m)
    {
        s = s[..d.Length];
        int w = Vector256<T>.Count;
        var v = Vector256.Create(m);
        for (; d.Length >= w && s.Length >= w; d = d[w..], s = s[w..]) (Vector256.Create<T>(d) + Vector256.Create(s) * v).CopyTo(d);
        for (int i = 0; i < d.Length; i++) d[i] += s[i] * m;
    }

    /// <summary>d *= m.</summary>
    public static void Scale(Span<T> d, T m)
    {
        int w = Vector256<T>.Count;
        var v = Vector256.Create(m);
        for (; d.Length >= w; d = d[w..]) (Vector256.Create<T>(d) * v).CopyTo(d);
        foreach (ref T x in d) x *= m;
    }
}
