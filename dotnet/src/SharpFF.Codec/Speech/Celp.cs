// Port of libavcodec/celp_filters.c, acelp_filters.c, acelp_vectors.c, celp_math.c, lsp.c and acelp_pitch_delay.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.Speech;

/// <summary>AMRFixed: the sparse fixed codebook vector.</summary>
internal sealed class SparseFixed
{
    public int N, NoRepeatMask, PitchLag;
    public float PitchFac;
    public readonly int[] X = new int[16];
    public readonly float[] Y = new float[16];
}

/// <summary>Filters shared by the CELP speech codecs. Filters with memory take a buffer and a position; the samples before it are the history.
/// The order of the float operations is that of the C code.</summary>
internal static class Celp
{
    // ---- celp_filters.c ----

    public static void ConvolveCirc(Span<short> o, ReadOnlySpan<short> v, ReadOnlySpan<short> filter)
    {
        int len = o.Length;
        o.Clear();
        for (int i = 0; i < len; i++)
        {
            if (v[i] == 0) continue;
            for (int k = 0; k < i; k++) o[k] += (short)((v[i] * filter[len + k - i]) >> 15);
            for (int k = i; k < len; k++) o[k] += (short)((v[i] * filter[k - i]) >> 15);
        }
    }

    public static void CircAdd(Span<float> o, ReadOnlySpan<float> v, ReadOnlySpan<float> lagged, int lag, float fac, int n)
    {
        int k = 0;
        for (; k < lag; k++) o[k] = v[k] + fac * lagged[n + k - lag];
        for (; k < n; k++) o[k] = v[k] + fac * lagged[k - lag];
    }

    /// <summary>ff_celp_lp_synthesis_filter: true on overflow when stopOnOverflow is set.</summary>
    public static bool Synthesis(Span<short> buf, int pos, ReadOnlySpan<short> coefs, ReadOnlySpan<short> v, int length, bool stopOnOverflow, int shift, int rounder)
    {
        int order = coefs.Length;
        for (int n = 0; n < length; n++)
        {
            int sum = rounder;
            var h = buf.Slice(pos + n - order, order + 1);
            for (int i = 0; i < coefs.Length; i++) sum -= coefs[i] * h[order - 1 - i];
            int sum1 = ((sum >> 12) + v[n]) >> shift;
            sum = MathUtil.ClipInt16(sum1);
            if (stopOnOverflow && sum != sum1) return true;
            h[order] = (short)sum;
        }
        return false;
    }

    /// <summary>ff_celp_lp_synthesis_filterf: buf[pos..] = v filtered by 1 / A(z); v may be buf[pos..] itself.</summary>
    public static void Synthesis(Span<float> buf, int pos, ReadOnlySpan<float> coefs, ReadOnlySpan<float> v, int length)
    {
        int order = coefs.Length, n = 0;
        float a = coefs[0], b = coefs[1], c = coefs[2], c0 = a, c1 = b, c2 = c, c3 = coefs[3];
        b -= c0 * c0;
        c -= c1 * c0;
        c -= c0 * b;
        float old0 = buf[pos - 4], old1 = buf[pos - 3], old2 = buf[pos - 2], old3 = buf[pos - 1];
        for (; n <= length - 4; n += 4)
        {
            Span<float> h = buf.Slice(pos + n - order, order + 4);
            var x = v.Slice(n, 4);
            float o0 = x[0], o1 = x[1], o2 = x[2], o3 = x[3];
            o0 -= c2 * old1;
            o1 -= c2 * old2;
            o2 -= c2 * old3;
            o0 -= c1 * old2;
            o1 -= c1 * old3;
            o0 -= c0 * old3;
            o0 -= c3 * old0;
            o1 -= c3 * old1;
            o2 -= c3 * old2;
            o3 -= c3 * old3;
            // C writes c[i-1] * x[n-i] for increasing i; h[order - i] is x[n-i]
            for (int i = 5; i < coefs.Length; i += 2)
            {
                old3 = h[order - i];
                float val = coefs[i - 1];
                o0 -= val * old3;
                o1 -= val * old0;
                o2 -= val * old1;
                o3 -= val * old2;
                old2 = h[order - i - 1];
                val = coefs[i];
                o0 -= val * old2;
                o1 -= val * old3;
                o2 -= val * old0;
                o3 -= val * old1;
                (old0, old2) = (old2, old0);
                old1 = old3;
            }
            float t0 = o0, t1 = o1, t2 = o2;
            o3 -= a * t2;
            o2 -= a * t1;
            o1 -= a * t0;
            o3 -= b * t1;
            o2 -= b * t0;
            o3 -= c * t0;
            h[order + 3] = o3;
            h[order + 2] = o2;
            h[order + 1] = o1;
            h[order] = o0;
            (old0, old1, old2, old3) = (o0, o1, o2, o3);
        }
        for (; n < length; n++)
        {
            float s = v[n];
            for (int i = 1; i <= order; i++) s -= coefs[i - 1] * buf[pos + n - i];
            buf[pos + n] = s;
        }
    }

    /// <summary>ff_celp_lp_zero_synthesis_filterf: o = v[pos..] filtered by A(z).</summary>
    public static void ZeroSynthesis(Span<float> o, ReadOnlySpan<float> coefs, ReadOnlySpan<float> v, int pos, int length)
    {
        int order = coefs.Length;
        o = o[..length];
        for (int n = 0; n < o.Length; n++)
        {
            var h = v.Slice(pos + n - order, order + 1);
            float s = h[order];
            for (int i = 0; i < coefs.Length; i++) s += coefs[i] * h[order - 1 - i];
            o[n] = s;
        }
    }

    // ---- acelp_filters.c ----

    /// <summary>ff_acelp_interpolate: buf[o..] from buf[p..]; the ranges may overlap.</summary>
    public static void Interpolate(Span<short> dst, int o, ReadOnlySpan<short> src, int p, ReadOnlySpan<short> filter, int precision, int frac, int filterLength, int length)
    {
        for (int n = 0; n < length; n++)
        {
            int idx = 0, v = 0x4000;
            for (int i = 0; i < filterLength;)
            {
                v += src[p + n + i] * filter[idx + frac];
                idx += precision;
                i++;
                v += src[p + n - i] * filter[idx - frac];
            }
            dst[o + n] = (short)(v >> 15);
        }
    }

    /// <summary>ff_acelp_interpolatef: buf[o..] from buf[p..]; the ranges may overlap.</summary>
    public static void Interpolate(Span<float> dst, int o, ReadOnlySpan<float> src, int p, ReadOnlySpan<float> filter, int precision, int frac, int filterLength, int length)
    {
        Span<float> fwd = stackalloc float[filterLength], back = stackalloc float[filterLength];
        for (int i = 0; i < filterLength; i++) (fwd[i], back[i]) = (filter[i * precision + frac], filter[(i + 1) * precision - frac]);
        for (int n = 0; n < length; n++)
        {
            var s = src.Slice(p + n - filterLength, 2 * filterLength);
            float v = 0;
            for (int i = 0; i < fwd.Length; i++)
            {
                v += s[filterLength + i] * fwd[i];
                v += s[filterLength - 1 - i] * back[i];
            }
            dst[o + n] = v;
        }
    }

    public static void HighPass(Span<short> o, int[] mem, ReadOnlySpan<short> buf, int pos, int length)
    {
        for (int i = 0; i < length; i++)
        {
            int tmp = (int)((mem[0] * 15836L) >> 13);
            tmp += (int)((mem[1] * -7667L) >> 13);
            tmp += 7699 * (buf[pos + i] - 2 * buf[pos + i - 1] + buf[pos + i - 2]);
            o[i] = (short)MathUtil.ClipInt16((tmp + 0x800) >> 12);
            (mem[1], mem[0]) = (mem[0], tmp);
        }
    }

    public static void Order2Transfer(Span<float> o, ReadOnlySpan<float> v, float z0, float z1, float p0, float p1, float gain, Span<float> mem, int n)
    {
        float m0 = mem[0], m1 = mem[1];
        for (int i = 0; i < n; i++)
        {
            float tmp = gain * v[i] - p0 * m0 - p1 * m1;
            o[i] = tmp + z0 * m0 + z1 * m1;
            (m1, m0) = (m0, tmp);
        }
        (mem[0], mem[1]) = (m0, m1);
    }

    public static void TiltCompensation(ref float mem, float tilt, Span<float> samples)
    {
        float next = samples[^1];
        for (int i = samples.Length - 1; i > 0; i--) samples[i] -= tilt * samples[i - 1];
        samples[0] -= tilt * mem;
        mem = next;
    }

    // ---- acelp_vectors.c ----

    public static ReadOnlySpan<byte> Fc2Pulses9BitsTrack1Gray => [1, 3, 8, 6, 18, 16, 11, 13, 38, 36, 31, 33, 21, 23, 28, 26];
    public static ReadOnlySpan<byte> Fc2Pulses9BitsTrack2Gray =>
        [0, 2, 5, 4, 12, 10, 7, 9, 25, 24, 20, 22, 14, 15, 19, 17, 36, 31, 21, 26, 1, 6, 16, 11, 27, 29, 32, 30, 39, 37, 34, 35];
    public static ReadOnlySpan<byte> Fc4Pulses8BitsTracks13 => [0, 5, 10, 15, 20, 25, 30, 35, 40, 45, 50, 55, 60, 65, 70, 75];
    public static ReadOnlySpan<byte> Fc4Pulses8BitsTrack4 =>
        [3, 4, 8, 9, 13, 14, 18, 19, 23, 24, 28, 29, 33, 34, 38, 39, 43, 44, 48, 49, 53, 54, 58, 59, 63, 64, 68, 69, 73, 74, 78, 79];
    public static ReadOnlySpan<float> Pow07 => [0.700000f, 0.490000f, 0.343000f, 0.240100f, 0.168070f, 0.117649f, 0.082354f, 0.057648f, 0.040354f, 0.028248f];
    public static ReadOnlySpan<float> Pow075 => [0.750000f, 0.562500f, 0.421875f, 0.316406f, 0.237305f, 0.177979f, 0.133484f, 0.100113f, 0.075085f, 0.056314f];
    public static ReadOnlySpan<float> Pow055 => [0.550000f, 0.302500f, 0.166375f, 0.091506f, 0.050328f, 0.027681f, 0.015224f, 0.008373f, 0.004605f, 0.002533f];

    public static void PulsePerTrack(Span<short> v, ReadOnlySpan<byte> tab1, ReadOnlySpan<byte> tab2, int indexes, int signs, int count, int bits)
    {
        int mask = (1 << bits) - 1;
        for (int i = 0; i < count; i++)
        {
            v[i + tab1[indexes & mask]] += (short)((signs & 1) != 0 ? 8191 : -8192);
            indexes >>= bits;
            signs >>= 1;
        }
        v[tab2[indexes]] += (short)((signs & 1) != 0 ? 8191 : -8192);
    }

    public static void Decode10Pulses35Bits(ReadOnlySpan<short> index, SparseFixed f, ReadOnlySpan<byte> gray, int half, int bits)
    {
        int mask = (1 << bits) - 1;
        f.NoRepeatMask = 0;
        f.N = 2 * half;
        for (int i = 0; i < half; i++)
        {
            int pos1 = gray[index[2 * i + 1] & mask] + i, pos2 = gray[index[2 * i] & mask] + i;
            float sign = (index[2 * i + 1] & (1 << bits)) != 0 ? -1f : 1f;
            f.X[2 * i + 1] = pos1;
            f.X[2 * i] = pos2;
            f.Y[2 * i + 1] = sign;
            f.Y[2 * i] = pos2 < pos1 ? -sign : sign;
        }
    }

    public static void WeightedSum(Span<short> o, ReadOnlySpan<short> a, ReadOnlySpan<short> b, short wa, short wb, short rounder, int shift)
    {
        for (int i = 0; i < o.Length; i++) o[i] = (short)MathUtil.ClipInt16((a[i] * wa + b[i] * wb + rounder) >> shift);
    }

    public static void WeightedSum(Span<float> o, ReadOnlySpan<float> a, ReadOnlySpan<float> b, float wa, float wb)
    {
        a = a[..o.Length];
        b = b[..o.Length];
        for (int i = 0; i < o.Length; i++) o[i] = wa * a[i] + wb * b[i];
    }

    public static void AdaptiveGainControl(Span<float> o, ReadOnlySpan<float> v, float speechEnergy, int size, float alpha, ref float gainMem)
    {
        float energy = Dot(v, v, size), scale = 1f, mem = gainMem;
        if (energy != 0) scale = (float)Math.Sqrt(speechEnergy / energy);
        scale = (float)(scale * (1.0 - alpha));
        for (int i = 0; i < size; i++)
        {
            mem = alpha * mem + scale;
            o[i] = v[i] * mem;
        }
        gainMem = mem;
    }

    public static void ScaleToSumOfSquares(Span<float> o, ReadOnlySpan<float> v, float sum, int n)
    {
        float s = Dot(v, v, n);
        if (s != 0) s = (float)Math.Sqrt(sum / s);
        for (int i = 0; i < n; i++) o[i] = v[i] * s;
    }

    public static void SetFixedVector(Span<float> o, SparseFixed f, float scale, int size)
    {
        for (int i = 0; i < f.N; i++)
        {
            int x = f.X[i];
            bool repeats = ((f.NoRepeatMask >> i) & 1) == 0;
            float y = f.Y[i] * scale;
            if (f.PitchLag <= 0) continue;
            do
            {
                o[x] += y;
                y *= f.PitchFac;
                x += f.PitchLag;
            } while (x < size && repeats);
        }
    }

    public static void ClearFixedVector(Span<float> o, SparseFixed f, int size)
    {
        for (int i = 0; i < f.N; i++)
        {
            int x = f.X[i];
            bool repeats = ((f.NoRepeatMask >> i) & 1) == 0;
            if (f.PitchLag <= 0) continue;
            do
            {
                o[x] = 0;
                x += f.PitchLag;
            } while (x < size && repeats);
        }
    }

    // ---- celp_math.c, float_dsp ----

    /// <summary>ff_scalarproduct_float_c: strictly sequential, like the C code.</summary>
    public static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b, int n)
    {
        a = a[..n];
        b = b[..n];
        float p = 0;
        for (int i = 0; i < a.Length; i++) p += a[i] * b[i];
        return p;
    }

    public static long Dot(ReadOnlySpan<short> a, ReadOnlySpan<short> b, int n)
    {
        a = a[..n];
        b = b[..n];
        long p = 0;
        for (int i = 0; i < a.Length; i++) p += a[i] * b[i];
        return p;
    }

    private static ReadOnlySpan<ushort> TabLog2 => [
        4, 1459, 2870, 4240, 5572, 6867, 8127, 9355, 10552, 11719, 12858, 13971, 15057, 16120, 17158,
        18175, 19170, 20145, 21100, 22036, 22954, 23854, 24738, 25605, 26457, 27294, 28116, 28924, 29719, 30500, 31269,
        32025, 32769,
    ];

    public static int Log2Q15(uint value)
    {
        int power = MathUtil.Log2(value);
        value <<= 31 - power;
        int x0 = (int)((value & 0x7c000000) >> 26), dx = (int)((value & 0x03fff800) >> 11);
        int v = TabLog2[x0];
        v += (dx * (TabLog2[x0 + 1] - TabLog2[x0])) >> 15;
        return (power << 15) + v;
    }

    // ---- lsp.c ----

    private const int MaxLpHalfOrder = 10;

    private static ReadOnlySpan<short> TabCos => [
        32767, 32738, 32617, 32421, 32145, 31793, 31364, 30860, 30280, 29629, 28905, 28113, 27252, 26326, 25336, 24285,
        23176, 22011, 20793, 19525, 18210, 16851, 15451, 14014, 12543, 11043, 9515, 7965, 6395, 4810, 3214, 1609,
        1, -1607, -3211, -4808, -6393, -7962, -9513, -11040, -12541, -14012, -15449, -16848, -18207, -19523, -20791, -22009,
        -23174, -24283, -25334, -26324, -27250, -28111, -28904, -29627, -30279, -30858, -31363, -31792, -32144, -32419, -32616, -32736,
        -32768,
    ];

    public static void ReorderLsf(Span<short> lsfq, int minDistance, int min, int max)
    {
        int order = lsfq.Length;
        for (int i = 0; i < order - 1; i++)
            for (int j = i; j >= 0 && lsfq[j] > lsfq[j + 1]; j--) (lsfq[j], lsfq[j + 1]) = (lsfq[j + 1], lsfq[j]);
        for (int i = 0; i < order; i++)
        {
            lsfq[i] = (short)Math.Max(lsfq[i], min);
            min = lsfq[i] + minDistance;
        }
        lsfq[order - 1] = (short)Math.Min(lsfq[order - 1], max);
    }

    public static void SetMinDistLsf(Span<float> lsf, double spacing)
    {
        float prev = 0;
        for (int i = 0; i < lsf.Length; i++) prev = lsf[i] = (float)MaxC(lsf[i], prev + spacing);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double MaxC(double a, double b) => a > b ? a : b;

    private static short Cos(ushort arg)
    {
        int offset = (byte)arg, ind = arg >> 8;
        return (short)(TabCos[ind] + (offset * (TabCos[ind + 1] - TabCos[ind]) >> 8));
    }

    public static void Lsf2Lsp(Span<short> lsp, ReadOnlySpan<short> lsf)
    {
        for (int i = 0; i < lsp.Length; i++) lsp[i] = Cos((ushort)(lsf[i] * 20861 >> 15));
    }

    public static void Lsf2Lsp(Span<double> lsp, ReadOnlySpan<float> lsf)
    {
        for (int i = 0; i < lsp.Length; i++) lsp[i] = Math.Cos(2.0 * Math.PI * lsf[i]);
    }

    private static void Lsp2Poly(Span<int> f, ReadOnlySpan<short> lsp, int half)
    {
        f[0] = 0x400000;
        f[1] = -lsp[0] * 256;
        for (int i = 2; i <= half; i++)
        {
            f[i] = f[i - 2];
            for (int j = i; j > 1; j--) f[j] -= (int)(((long)f[j - 1] * lsp[2 * i - 2]) >> 14) - f[j - 2];
            f[1] -= lsp[2 * i - 2] * 256;
        }
    }

    public static void Lsp2Poly(ReadOnlySpan<double> lsp, Span<double> f, int half)
    {
        f[0] = 1;
        f[1] = -2 * lsp[0];
        for (int i = 2; i <= half; i++)
        {
            double val = -2 * lsp[2 * i - 2];
            f[i] = val * f[i - 1] + 2 * f[i - 2];
            for (int j = i - 1; j > 1; j--) f[j] += f[j - 1] * val + f[j - 2];
            f[1] += val;
        }
    }

    /// <summary>acelp_lsp2lpc: lp has 2 * half + 1 entries, lp[0] = 4096.</summary>
    public static void Lsp2Lpc(Span<short> lp, ReadOnlySpan<short> lsp, int half)
    {
        Span<int> f1 = stackalloc int[MaxLpHalfOrder + 1], f2 = stackalloc int[MaxLpHalfOrder + 1];
        Lsp2Poly(f1, lsp, half);
        Lsp2Poly(f2, lsp[1..], half);
        lp[0] = 4096;
        for (int i = 1; i < half + 1; i++)
        {
            int ff1 = f1[i] + f1[i - 1], ff2 = f2[i] - f2[i - 1];
            ff1 += 1 << 10;
            lp[i] = (short)((ff1 + ff2) >> 11);
            lp[(half << 1) + 1 - i] = (short)((ff1 - ff2) >> 11);
        }
    }

    public static void AmrWbLsp2Lpc(ReadOnlySpan<double> lsp, Span<float> lp, int order)
    {
        int half = order >> 1;
        Span<double> buf = stackalloc double[MaxLpHalfOrder + 2], pa = stackalloc double[MaxLpHalfOrder + 1], qa = buf[1..];
        buf[0] = 0;
        Lsp2Poly(lsp, pa, half);
        Lsp2Poly(lsp[1..], qa, half - 1);
        for (int i = 1, j = order - 1; i < half; i++, j--)
        {
            double paf = pa[i] * (1 + lsp[order - 1]), qaf = (qa[i] - buf[i - 1]) * (1 - lsp[order - 1]);
            lp[i - 1] = (float)((paf + qaf) * 0.5);
            lp[j - 1] = (float)((paf - qaf) * 0.5);
        }
        lp[half - 1] = (float)((1.0 + lsp[order - 1]) * pa[half] * 0.5);
        lp[order - 1] = (float)lsp[order - 1];
    }

    public static void LpDecode(Span<short> lp1, Span<short> lp2, ReadOnlySpan<short> lsp2, ReadOnlySpan<short> prev, int order)
    {
        Span<short> lsp1 = stackalloc short[order];
        for (int i = 0; i < order; i++) lsp1[i] = (short)((lsp2[i] + prev[i]) >> 1);
        Lsp2Lpc(lp1, lsp1, order >> 1);
        Lsp2Lpc(lp2, lsp2, order >> 1);
    }

    public static void Lsp2Lpc(ReadOnlySpan<double> lsp, Span<float> lpc, int half)
    {
        Span<double> pa = stackalloc double[MaxLpHalfOrder + 1], qa = stackalloc double[MaxLpHalfOrder + 1];
        Lsp2Poly(lsp, pa, half);
        Lsp2Poly(lsp[1..], qa, half);
        for (int i = half - 1; i >= 0; i--)
        {
            double paf = pa[i + 1] + pa[i], qaf = qa[i + 1] - qa[i];
            lpc[i] = (float)(0.5 * (paf + qaf));
            lpc[2 * half - 1 - i] = (float)(0.5 * (paf - qaf));
        }
    }

    public static void SortNearlySorted(Span<float> v)
    {
        for (int i = 0; i < v.Length - 1; i++)
            for (int j = i; j >= 0 && v[j] > v[j + 1]; j--) (v[j], v[j + 1]) = (v[j + 1], v[j]);
    }

    // ---- acelp_pitch_delay.c ----

    public static void UpdatePastGain(Span<short> energy, int gainCorrFactor, int log2Order, bool erasure)
    {
        int last = (1 << log2Order) - 1, avg = energy[last];
        for (int i = last; i > 0; i--)
        {
            avg += energy[i - 1];
            energy[i] = energy[i - 1];
        }
        energy[0] = (short)(erasure ? Math.Max(avg >> log2Order, -10240) - 4096 : (6165 * ((Log2Q15((uint)gainCorrFactor) >> 2) - (13 << 13))) >> 13);
    }

    public static short DecodeGainCode(int gainCorrFactor, ReadOnlySpan<short> v, int mrEnergy, ReadOnlySpan<short> energy, ReadOnlySpan<short> prediction, int size)
    {
        mrEnergy <<= 10;
        for (int i = 0; i < prediction.Length; i++) mrEnergy += energy[i] * prediction[i];
        double g = gainCorrFactor * Exp10((double)mrEnergy / (20 << 23)) / Math.Sqrt((int)Dot(v, v, size));
        return (short)(ToInt(g) >> 12);
    }

    /// <summary>ff_exp10.</summary>
    public static double Exp10(double x) => Math.Pow(2, 3.32192809488736234787 * x);

    /// <summary>cvttsd2si: out of range values and NaN give int.MinValue, as on x86.</summary>
    public static int ToInt(double v) => v > -2147483649.0 && v < 2147483648.0 ? (int)v : int.MinValue;

    public static float AmrSetFixedGain(float factor, float meanEnergy, Span<float> predictionError, float energyMean, ReadOnlySpan<float> predTable)
    {
        float val = (float)(factor * Exp10(0.05 * (Dot(predTable, predictionError, 4) + energyMean)) / MathF.Sqrt(meanEnergy != 0 ? meanEnergy : 1f));
        predictionError[1..4].CopyTo(predictionError);
        predictionError[3] = (float)(20.0 * MathF.Log10(factor));
        return val;
    }

    public static void DecodePitchLag(out int lagInt, out int lagFrac, int index, int prevLag, int subframe, bool thirdAsFirst, int resolution)
    {
        const int DelayMin = 20, DelayMax = 143;
        if (subframe == 0 || (subframe == 2 && thirdAsFirst))
        {
            if (index < 197) index += 59;
            else index = 3 * index - 335;
        }
        else if (resolution == 4)
        {
            int min = Math.Clamp(prevLag - 5, DelayMin, DelayMax - 9);
            if (index < 4) index = 3 * (index + min) + 1;
            else if (index < 12) index += 3 * min + 7;
            else index = 3 * (index + min - 6) + 1;
        }
        else
        {
            index--;
            if (resolution == 5) index += 3 * Math.Clamp(prevLag - 10, DelayMin, DelayMax - 19);
            else index += 3 * Math.Clamp(prevLag - 5, DelayMin, DelayMax - 9);
        }
        lagInt = index * 10923 >> 15;
        lagFrac = index - 3 * lagInt - 1;
    }
}
