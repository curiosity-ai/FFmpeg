// Loops over interleaved complex numbers that the ports of the spectral filters share (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>All operations are those of the scalar loops, in the same order.</summary>
internal static class SpectrumMath
{
    /// <summary>x[i] = x[i] * y[i] for complex numbers.</summary>
    public static void Multiply(Span<float> x, ReadOnlySpan<float> y)
    {
        y = y[..x.Length];
        int i = 0;
        if (Avx.IsSupported)
            for (; i <= x.Length - 8; i += 8)
            {
                Vector256<float> a = Vector256.Create<float>(x.Slice(i, 8)), b = Vector256.Create(y.Slice(i, 8));
                Avx.AddSubtract(Avx.DuplicateEvenIndexed(b) * a, Avx.DuplicateOddIndexed(b) * Avx.Permute(a, 0xb1)).CopyTo(x.Slice(i, 8));
            }
        for (; i + 1 < x.Length; i += 2)
        {
            float re = y[i] * x[i] - y[i + 1] * x[i + 1], im = y[i + 1] * x[i] + y[i] * x[i + 1];
            (x[i], x[i + 1]) = (re, im);
        }
    }

    /// <summary>Complex numbers times real ones, one per number.</summary>
    public static void Scale(Span<float> x, ReadOnlySpan<float> gain)
    {
        x = x[..(2 * gain.Length)];
        int i = 0;
        var twice = Vector256.Create(0, 0, 1, 1, 2, 2, 3, 3);
        for (; i <= gain.Length - 4; i += 4)
            (Vector256.Create<float>(x.Slice(2 * i, 8)) * Vector256.Shuffle(Vector128.Create(gain.Slice(i, 4)).ToVector256(), twice)).CopyTo(x.Slice(2 * i, 8));
        for (; i < gain.Length; i++)
        {
            x[2 * i] *= gain[i];
            x[2 * i + 1] *= gain[i];
        }
    }

    /// <summary>hypotf as glibc does it: the root in double precision.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Hypot(float x, float y) => (float)Math.Sqrt((double)x * x + (double)y * y);

    /// <summary>Magnitudes of four complex numbers; needs AVX2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> Hypot(Vector256<float> c)
    {
        Vector256<double> l = Avx.ConvertToVector256Double(c.GetLower()), h = Avx.ConvertToVector256Double(c.GetUpper());
        return Avx.ConvertToVector128Single(Avx.Sqrt(Avx2.Permute4x64(Avx.HorizontalAdd(l * l, h * h), 0xd8)));
    }

    /// <summary>hypotf of each complex number.</summary>
    public static void Magnitudes(ReadOnlySpan<float> c, Span<float> magnitudes)
    {
        c = c[..(2 * magnitudes.Length)];
        int i = 0;
        if (Avx2.IsSupported)
            for (; i <= magnitudes.Length - 4; i += 4) Hypot(Vector256.Create(c.Slice(2 * i, 8))).CopyTo(magnitudes.Slice(i, 4));
        for (; i < magnitudes.Length; i++) magnitudes[i] = Hypot(c[2 * i], c[2 * i + 1]);
    }

    /// <summary>hypot, the double precision function, of each complex number.</summary>
    public static void Magnitudes<T>(ReadOnlySpan<T> c, Span<double> magnitudes) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        c = c[..(2 * magnitudes.Length)];
        int i = 0;
        if (Avx2.IsSupported)
            for (; i <= magnitudes.Length - 4; i += 4)
            {
                Vector256<double> a, b;
                if (typeof(T) == typeof(float))
                {
                    var v = Vector256.Create(c.Slice(2 * i, 8)).AsSingle();
                    (a, b) = (Avx.ConvertToVector256Double(v.GetLower()), Avx.ConvertToVector256Double(v.GetUpper()));
                }
                else (a, b) = (Vector256.Create(c.Slice(2 * i, 4)).AsDouble(), Vector256.Create(c.Slice(2 * i + 4, 4)).AsDouble());
                a = Vector256.Abs(a);
                b = Vector256.Abs(b);
                Vector256<double> x = Avx.UnpackLow(a, b), y = Avx.UnpackHigh(a, b), ax = Avx.Max(x, y), ay = Avx.Min(x, y);
                var ordinary = Vector256.GreaterThan(ax, Vector256.Create(1e-140)) & Vector256.LessThan(ax, Vector256.Create(1e140)) & Vector256.GreaterThan(ay, ax * Vector256.Create(1.1102230246251565e-16));
                if (Avx.MoveMask(ordinary) != 15)
                {
                    for (int k = i; k < i + 4; k++) magnitudes[k] = CMath.Hypot(double.CreateTruncating(c[2 * k]), double.CreateTruncating(c[2 * k + 1]));
                    continue;
                }
                // see CMath.Hypot
                var h = Avx.Sqrt(ax * ax + ay * ay);
                var two = Vector256.Create(2.0);
                Vector256<double> near = Vector256.LessThanOrEqual(h, two * ay), dn = h - ay, df = h - ax;
                var t1 = Vector256.ConditionalSelect(near, ax * (two * dn - ax), two * df * (ax - two * ay));
                var t2 = Vector256.ConditionalSelect(near, (dn - two * (ax - ay)) * dn, (Vector256.Create(4.0) * df - ay) * ay + df * df);
                Avx2.Permute4x64(h - (t1 + t2) / (two * h), 0xd8).CopyTo(magnitudes.Slice(i, 4));
            }
        for (; i < magnitudes.Length; i++) magnitudes[i] = CMath.Hypot(double.CreateTruncating(c[2 * i]), double.CreateTruncating(c[2 * i + 1]));
    }

    public static void Interleave(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> d)
    {
        b = b[..a.Length];
        d = d[..(2 * a.Length)];
        int i = 0;
        if (Avx.IsSupported)
            for (; i <= a.Length - 8; i += 8)
            {
                Vector256<float> x = Vector256.Create(a.Slice(i, 8)), y = Vector256.Create(b.Slice(i, 8)), l = Avx.UnpackLow(x, y), h = Avx.UnpackHigh(x, y);
                Avx.Permute2x128(l, h, 0x20).CopyTo(d.Slice(2 * i, 8));
                Avx.Permute2x128(l, h, 0x31).CopyTo(d.Slice(2 * i + 8, 8));
            }
        for (; i < a.Length; i++) (d[2 * i], d[2 * i + 1]) = (a[i], b[i]);
    }

    /// <summary>Real numbers as complex ones.</summary>
    public static void FromReal(ReadOnlySpan<float> a, Span<float> d)
    {
        d = d[..(2 * a.Length)];
        int i = 0;
        for (; i <= a.Length - 8; i += 8)
        {
            var (l, h) = Vector256.Widen(Vector256.Create(a.Slice(i, 8)).AsUInt32());
            l.AsSingle().CopyTo(d.Slice(2 * i, 8));
            h.AsSingle().CopyTo(d.Slice(2 * i + 8, 8));
        }
        for (; i < a.Length; i++) (d[2 * i], d[2 * i + 1]) = (a[i], 0);
    }

    public static void Deinterleave(ReadOnlySpan<float> s, Span<float> a, Span<float> b)
    {
        s = s[..(2 * a.Length)];
        b = b[..a.Length];
        int i = 0;
        if (Avx.IsSupported)
            for (; i <= a.Length - 8; i += 8)
            {
                Vector256<float> x = Vector256.Create(s.Slice(2 * i, 8)), y = Vector256.Create(s.Slice(2 * i + 8, 8)), l = Avx.Permute2x128(x, y, 0x20), h = Avx.Permute2x128(x, y, 0x31);
                Avx.Shuffle(l, h, 0x88).CopyTo(a.Slice(i, 8));
                Avx.Shuffle(l, h, 0xdd).CopyTo(b.Slice(i, 8));
            }
        for (; i < a.Length; i++) (a[i], b[i]) = (s[2 * i], s[2 * i + 1]);
    }

    /// <summary>The real parts of complex numbers times a factor.</summary>
    public static void Real(ReadOnlySpan<float> s, Span<float> d, float factor)
    {
        s = s[..(2 * d.Length)];
        int i = 0;
        if (Avx2.IsSupported)
            for (; i <= d.Length - 8; i += 8)
            {
                var v = Avx.Shuffle(Vector256.Create(s.Slice(2 * i, 8)), Vector256.Create(s.Slice(2 * i + 8, 8)), 0x88);
                (Avx2.Permute4x64(v.AsDouble(), 0xd8).AsSingle() * Vector256.Create(factor)).CopyTo(d.Slice(i, 8));
            }
        for (; i < d.Length; i++) d[i] = s[2 * i] * factor;
    }
}
