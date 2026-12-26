// Port of the quantization in LAME libmp3lame/takehiro.c, quantize_pvt.c and vbrquantize.c (LGPL-2.0-or-later; Copyright (c)
// 1999-2005 Takehiro Tominaga, 2000-2012 Robert Hegemann, 2001 Naoki Shibata, 2002-2005 Gabriel Bouvigne).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.Lame;

/// <summary>The rounding of x^(3/4) to integers and its inverse, and the noise that this makes.</summary>
internal static class LameQuantization
{
    private const int TableSize = LameBitCounter.MaxValue + 2;
    private const int Lanes = 8;
    private const float Magic = 65536 * 128;
    private const int MagicBits = 0x4b000000;
    private const int LowestStep = 116;

    /// <summary>x^(4/3).</summary>
    public static readonly float[] Pow43 = InitPow43();
    /// <summary>What is added to a value before it is rounded a second time; the index is the nearest integer.</summary>
    private static readonly float[] s_adjust = InitAdjust();
    /// <summary>The same for the nearest integers 0 to 7 as thresholds: values below become n - 1, all others n.</summary>
    private static readonly float[] s_threshold = InitThreshold();
    private static readonly float[] s_step = InitStep(), s_step34 = InitStep34();

    /// <summary>Step size 2^((gain - 210) / 4).</summary>
    public static float Step(int gain) => s_step[gain + LowestStep];
    /// <summary>Step size^(-3/4).</summary>
    public static float InverseStep34(int gain) => s_step34[gain];

    /// <summary>Samples so far above full scale that no gain can represent them; an assertion of the C code stops the program.</summary>
    public static SharpFFException TooLoud() => SharpFFException.InvalidData("libmp3lame: samples are too far above full scale");

    private static float[] InitPow43()
    {
        var t = new float[TableSize];
        for (int i = 1; i < t.Length; i++) t[i] = (float)Math.Pow(i, 4.0 / 3.0);
        return t;
    }

    private static float[] InitStep()
    {
        var t = new float[257 + LowestStep + 1];
        for (int i = 0; i < t.Length; i++) t[i] = (float)Math.Pow(2.0, (i - 210 - LowestStep) * 0.25);
        return t;
    }

    private static float[] InitStep34()
    {
        var t = new float[257];
        for (int i = 0; i < t.Length; i++) t[i] = (float)Math.Pow(2.0, (i - 210) * -0.1875);
        return t;
    }

    private static float[] InitAdjust()
    {
        var t = new float[TableSize];
        for (int i = 1; i < t.Length; i++) t[i] = (float)(i - 0.5 - Math.Pow(0.5 * (Pow43[i - 1] + Pow43[i]), 0.75));
        return t;
    }

    private static float[] InitThreshold()
    {
        var t = new float[Lanes];
        for (int n = 1; n < t.Length; n++)
        {
            float x = n - 0.5f;
            while (Round(x) < n) x = MathF.BitIncrement(x);
            t[n] = x;
        }
        return t;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Load(ReadOnlySpan<float> s, int i) => Vector256.Create(s.Slice(i, Lanes));

    /// <summary>Elements of a table: the first 8 are in a register, others are loaded one by one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Lookup(ReadOnlySpan<float> table, Vector256<float> low, Vector256<int> index)
    {
        if (Vector256.LessThanAll(index, Vector256.Create(Lanes))) return Vector256.ShuffleNative(low, index);
        return LookupLarge(table, index);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> LookupLarge(ReadOnlySpan<float> table, Vector256<int> index)
    {
        var a = index.GetLower().AsInt64();
        var b = index.GetUpper().AsInt64();
        long a0 = a.ToScalar(), a1 = a.GetElement(1), b0 = b.ToScalar(), b1 = b.GetElement(1);
        return Vector256.Create(table[(int)a0], table[(int)(a0 >> 32)], table[(int)a1], table[(int)(a1 >> 32)],
            table[(int)b0], table[(int)(b0 >> 32)], table[(int)b1], table[(int)(b1 >> 32)]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Round(Vector256<float> x, ReadOnlySpan<float> adjust, Vector256<float> threshold)
    {
        var n = (x + Vector256.Create(Magic)).AsInt32() - Vector256.Create(MagicBits);
        if (Vector256.LessThanAll(n, Vector256.Create(Lanes))) return n + Vector256.LessThan(x, Vector256.ShuffleNative(threshold, n)).AsInt32();
        // as in C, in double: with large numbers the table has positive and negative values, so there is no single threshold
        var (lo, hi) = Vector256.Widen(x);
        var (adjustLo, adjustHi) = Vector256.Widen(LookupLarge(adjust, n));
        var magic = Vector256.Create((double)Magic);
        return Vector256.Narrow(lo + magic + adjustLo, hi + magic + adjustHi).AsInt32() - Vector256.Create(MagicBits);
    }

    private static int Round(float x)
    {
        double d = (double)x + Magic;
        d += s_adjust[BitConverter.SingleToInt32Bits((float)d) - MagicBits];
        return BitConverter.SingleToInt32Bits((float)d) - MagicBits;
    }

    public static void Quantize(ReadOnlySpan<float> xrpow, Span<int> q, float inverseStep)
    {
        ReadOnlySpan<float> adjust = s_adjust;
        Vector256<float> threshold = Load(s_threshold, 0), step = Vector256.Create(inverseStep);
        q = q[..xrpow.Length];
        while (xrpow.Length >= Lanes && q.Length >= Lanes)
        {
            Round(step * Vector256.Create(xrpow), adjust, threshold).CopyTo(q);
            xrpow = xrpow[Lanes..];
            q = q[Lanes..];
        }
        for (int i = 0; i < q.Length; i++) q[i] = Round(inverseStep * xrpow[i]);
    }

    /// <summary>The same where it is known that nothing above 1 comes out, with other rounding.</summary>
    public static void QuantizeOnes(ReadOnlySpan<float> xrpow, Span<int> q, float inverseStep)
    {
        float limit = (1.0f - 0.4054f) / inverseStep;
        q = q[..xrpow.Length];
        while (xrpow.Length >= Lanes && q.Length >= Lanes)
        {
            (Vector256<int>.One + Vector256.GreaterThan(Vector256.Create(limit), Vector256.Create(xrpow)).AsInt32()).CopyTo(q);
            xrpow = xrpow[Lanes..];
            q = q[Lanes..];
        }
        for (int i = 0; i < q.Length; i++) q[i] = limit > xrpow[i] ? 0 : 1;
    }

    /// <summary>Clears the values that come from less than <paramref name="limit"/>.</summary>
    public static void ClearBelow(ReadOnlySpan<float> xrpow, Span<int> q, float limit)
    {
        q = q[..xrpow.Length];
        for (; xrpow.Length >= Lanes && q.Length >= Lanes; xrpow = xrpow[Lanes..], q = q[Lanes..])
            (Vector256.Create((ReadOnlySpan<int>)q) & Vector256.GreaterThanOrEqual(Vector256.Create(xrpow), Vector256.Create(limit)).AsInt32()).CopyTo(q);
        for (int i = 0; i < q.Length; i++)
            if (xrpow[i] < limit) q[i] = 0;
    }

    /// <summary>Sum of the squared differences between spectrum and quantized values, in the order of the C code.</summary>
    public static float Noise(ReadOnlySpan<float> xr, ReadOnlySpan<int> q, float step)
    {
        ReadOnlySpan<float> pow43 = Pow43;
        Vector256<float> low = Load(pow43, 0), s = Vector256.Create(step);
        float noise = 0;
        q = q[..xr.Length];
        while (xr.Length >= Lanes && q.Length >= Lanes)
        {
            var d = Vector256.Abs(Vector256.Create(xr)) - Lookup(pow43, low, Vector256.Create(q)) * s;
            d *= d;
            noise = AddInOrder(noise, d);
            xr = xr[Lanes..];
            q = q[Lanes..];
        }
        for (int i = 0; i < q.Length; i++)
        {
            float d = Math.Abs(xr[i]) - pow43[q[i]] * step;
            noise += d * d;
        }
        return noise;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float AddInOrder(float sum, Vector256<float> v)
    {
        Vector128<float> a = v.GetLower(), b = v.GetUpper();
        sum = sum + a.ToScalar() + a.GetElement(1);
        sum = sum + a.GetElement(2) + a.GetElement(3);
        sum = sum + b.ToScalar() + b.GetElement(1);
        return sum + b.GetElement(2) + b.GetElement(3);
    }

    /// <summary>
    /// Noise of a band for a gain, by the rules of the VBR code: groups of four are added in double. Stops when the sum is above
    /// <paramref name="limit"/>, for then the exact value does not matter.
    /// </summary>
    public static float Noise(ReadOnlySpan<float> xr, ReadOnlySpan<float> xr34, int gain, float limit)
    {
        ReadOnlySpan<float> pow43 = Pow43, adjust = s_adjust;
        float inverseStep = s_step34[gain], step = Step(gain), noise = 0;
        Vector256<float> lowPow = Load(pow43, 0), threshold = Load(s_threshold, 0), s = Vector256.Create(step), s34 = Vector256.Create(inverseStep);
        xr34 = xr34[..xr.Length];
        while (xr.Length >= Lanes && xr34.Length >= Lanes)
        {
            var q = Round(s34 * Vector256.Create(xr34), adjust, threshold);
            var d = Vector256.Abs(Vector256.Create(xr)) - s * Lookup(pow43, lowPow, q);
            var (lo, hi) = Vector256.Widen(d);
            lo *= lo;
            hi *= hi;
            noise = (float)(noise + PairSum(lo));
            noise = (float)(noise + PairSum(hi));
            if (noise > limit) return noise;
            xr = xr[Lanes..];
            xr34 = xr34[Lanes..];
        }
        Span<double> x = stackalloc double[4];
        for (int i = 0; i < xr.Length; i += 4)
        {
            x.Clear();
            for (int k = 0; k < 4 && i + k < xr.Length; k++)
            {
                double d = Math.Abs(xr[i + k]) - step * pow43[Round(inverseStep * xr34[i + k])];
                x[k] = d * d;
            }
            noise = (float)(noise + (x[0] + x[1] + (x[2] + x[3])));
        }
        return noise;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double PairSum(Vector256<double> v)
    {
        Vector128<double> a = v.GetLower(), b = v.GetUpper();
        return a.ToScalar() + a.GetElement(1) + (b.ToScalar() + b.GetElement(1));
    }

    /// <summary>
    /// |x|^(3/4) of the first <paramref name="count"/> lines; <paramref name="xrpow"/> gets whole vectors. False: there is nothing
    /// to encode.
    /// </summary>
    public static bool Pow34(ReadOnlySpan<float> xr, int count, Span<float> xrpow, out float max)
    {
        var m = Vector256<float>.Zero;
        int i = 0;
        for (; i < count; i += Lanes)
        {
            var a = Vector256.Abs(Load(xr, i));
            var (lo, hi) = Vector256.Widen(a);
            var p = Vector256.Narrow(Vector256.Sqrt(lo * Vector256.Sqrt(lo)), Vector256.Sqrt(hi * Vector256.Sqrt(hi)));
            p.CopyTo(xrpow.Slice(i, Lanes));
            if (i + Lanes <= count) m = Vector256.Max(m, p);
        }
        max = Max(m);
        foreach (float x in xrpow[(count & -Lanes)..count]) max = Math.Max(max, x);
        if (max > 1e-14f) return true;
        // the C code compares the sum with 1e-20, which a single value above it (1e-15 here) exceeds
        float sum = 0;
        foreach (float x in xr[..count]) sum += Math.Abs(x);
        return sum > 1e-20f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Max(Vector256<float> v)
    {
        var h = Vector128.Max(v.GetLower(), v.GetUpper());
        return Math.Max(Math.Max(h[0], h[1]), Math.Max(h[2], h[3]));
    }

    public static float Max(ReadOnlySpan<float> x)
    {
        float max = 0;
        if (x.Length >= Lanes)
        {
            var m = Vector256<float>.Zero;
            for (; x.Length >= Lanes; x = x[Lanes..]) m = Vector256.Max(m, Vector256.Create(x));
            max = Max(m);
        }
        foreach (float v in x) max = Math.Max(max, v);
        return max;
    }

    /// <summary>Multiplies a band; returns the largest value that comes out.</summary>
    public static float Amplify(Span<float> x, float factor)
    {
        System.Numerics.Tensors.TensorPrimitives.Multiply(x, factor, x);
        return Max(x);
    }
}
