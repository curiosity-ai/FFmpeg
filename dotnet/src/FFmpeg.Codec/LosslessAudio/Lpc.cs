// Port of libavcodec/lpc.c, lpc_functions.h and x86/lpc.asm (LGPL-2.1-or-later).
// Encoder output depends on the rounding of every floating point operation, so the order of operations follows the C/asm code exactly.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Util;

namespace FFmpeg.Codec.LosslessAudio;

/// <summary>LPCContext for Levinson-Durbin analysis of integer samples.</summary>
public sealed class Lpc
{
    public const int MinOrder = 1, MaxOrder = 32;
    public const int OrderEst = 0, Order2Level = 1, Order4Level = 2, Order8Level = 3, OrderSearch = 4, OrderLog = 5;
    public const int TypeDefault = -1, TypeNone = 0, TypeFixed = 1, TypeLevinson = 2, TypeCholesky = 3;

    private const int Pad = 48; // zeros in front of the window: autocorrelation reads up to MaxOrder + 15 samples back
    private double[] _win = [];
    private int _len = -1;
    private readonly double[] _autoc = new double[Pad];
    private readonly double[] _lpc = new double[MaxOrder * MaxOrder];

    /// <summary>
    /// ff_lpc_calc_coefs (Levinson only). coefs is [order-1][..] flattened with MaxOrder stride. Returns the chosen order
    /// (max_order unless method is OrderEst, in which case only that order is quantised).
    /// </summary>
    public int CalcCoefs(ReadOnlySpan<int> samples, int minOrder, int maxOrder, int precision, Span<int> coefs, Span<int> shift,
        int method, int minShift, int maxShift, int zeroShift)
    {
        if (_win.Length < samples.Length + Pad + 4) _win = new double[samples.Length + Pad + 4];
        else if (_len > samples.Length) _win.AsSpan(Pad + samples.Length).Clear();
        _len = samples.Length;
        ApplyWelchWindow(samples, _win.AsSpan(Pad, samples.Length));
        Autocorrelate(_win, samples.Length, maxOrder + 1, _autoc);
        ComputeCoefs(_autoc, maxOrder, _lpc);

        if (method == OrderEst)
        {
            int est = minOrder;
            for (int i = maxOrder - 1; i >= minOrder - 1; i--)
                if (Math.Abs(_lpc[i * MaxOrder + i]) > 0.10) { est = i + 1; break; }
            Quantize(est - 1, coefs, shift);
            return est;
        }
        for (int i = minOrder - 1; i < maxOrder; i++) Quantize(i, coefs, shift);
        return maxOrder;

        void Quantize(int i, Span<int> c, Span<int> s) =>
            s[i] = QuantizeCoefs(_lpc.AsSpan(i * MaxOrder, i + 1), precision, c.Slice(i * MaxOrder, i + 1), minShift, maxShift, zeroShift);
    }

    /// <summary>ff_lpc_calc_ref_coefs: reflection coefficients of the Welch windowed samples.</summary>
    public void CalcRefCoefs(ReadOnlySpan<int> samples, int order, Span<double> refl)
    {
        if (_win.Length < samples.Length + Pad + 4) _win = new double[samples.Length + Pad + 4];
        else if (_len > samples.Length) _win.AsSpan(Pad + samples.Length).Clear();
        _len = samples.Length;
        ApplyWelchWindow(samples, _win.AsSpan(Pad, samples.Length));
        Autocorrelate(_win, samples.Length, order + 1, _autoc);
        Span<double> gen0 = stackalloc double[MaxOrder], gen1 = stackalloc double[MaxOrder];
        for (int i = 0; i < order; i++) gen0[i] = gen1[i] = _autoc[i + 1];
        double err = _autoc[0];
        refl[0] = -gen1[0] / (err != 0 ? err : 1);
        err += gen1[0] * refl[0];
        for (int i = 1; i < order; i++)
        {
            for (int j = 0; j < order - i; j++)
            {
                gen1[j] = gen1[j + 1] + refl[i - 1] * gen0[j];
                gen0[j] = gen1[j + 1] * refl[i - 1] + gen0[j];
            }
            refl[i] = -gen1[0] / (err != 0 ? err : 1);
            err += gen1[0] * refl[i];
        }
    }

    /// <summary>ff_lpc_apply_welch_window_avx2, including its accumulated rounding and the fused multiply-add.</summary>
    internal static void ApplyWelchWindow(ReadOnlySpan<int> data, Span<double> w)
    {
        int len = data.Length;
        w = w[..len];
        if (len <= 2) { w.Clear(); return; }
        double c = 2.0 / (len - 1.0);
        var one = Vector256.Create(1.0);
        if ((len & 1) != 0)
        {
            var x = Vector256.Create(c) + Vector256.Create(-1.0, -2.0, -3.0, -4.0);
            var step = Vector256.Create(-4.0);
            int lo = 0, hi = len - 4, left = len - 8;
            if (left >= 8)
            {
                do
                {
                    var v = Vector256.FusedMultiplyAdd(-x, x, one);
                    (v * ToDouble(data, lo)).CopyTo(w[lo..]);
                    (Reverse(v) * ToDouble(data, hi)).CopyTo(w[hi..]);
                    x += step;
                    lo += 4;
                    hi -= 4;
                    left -= 8;
                } while (left > 0);
            }
            double s = x.ToScalar();
            hi += 3;
            for (; lo < hi; lo++, hi--)
            {
                double v = Math.FusedMultiplyAdd(-s, s, 1.0);
                w[lo] = data[lo] * v;
                w[hi] = data[hi] * v;
                s += -1.0;
            }
            w[lo] = 0.0;
        }
        else
        {
            int n2 = len >> 1, lo = n2 - 4, hi = n2, left = len - 8;
            var x = Vector256.Create(c) + Vector256.Create(3.0, 2.0, 1.0, 0.0) - Vector256.Create((double)n2);
            var step = Vector256.Create(4.0);
            if (left >= 8)
            {
                do
                {
                    var v = Vector256.FusedMultiplyAdd(-x, x, one);
                    (v * ToDouble(data, lo)).CopyTo(w[lo..]);
                    (Reverse(v) * ToDouble(data, hi)).CopyTo(w[hi..]);
                    x += step;
                    lo -= 4;
                    hi += 4;
                    left -= 8;
                } while (left >= 0);
            }
            // the asm redoes the last pair with a differently rounded weight
            double s = x.ToScalar() - 4.0 - -1.0 + -1.0;
            lo += 4;
            hi -= 1;
            for (; lo >= 0; lo--, hi++)
            {
                double v = Math.FusedMultiplyAdd(-s, s, 1.0);
                w[lo] = data[lo] * v;
                w[hi] = data[hi] * v;
                s -= -1.0;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> ToDouble(ReadOnlySpan<int> d, int i) 
    {
        var v = Vector128.Create(d.Slice(i, 4));
        return Avx.IsSupported ? Avx.ConvertToVector256Double(v) : Vector256.ConvertToDouble(Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Reverse(Vector256<double> v) => Vector256.Shuffle(v, Vector256.Create(3L, 2, 1, 0));

    /// <summary>
    /// lpc_compute_autocorr_sse2 for lags 0..lags-1 of buf[Pad..Pad+len], buf[..Pad] being zero. The asm sums the products of even and odd samples
    /// separately (starting from 1 and 0) and adds the two at the end; here every lag keeps those two accumulators, updated in sample order.
    /// </summary>
    internal static void Autocorrelate(double[] buf, int len, int lags, Span<double> autoc)
    {
        for (int lag = 0; lag < lags; lag += 12)
        {
            Vector256<double> a0 = Vector256.Create(1.0), a1 = a0, a2 = a0, b0 = default, b1 = default, b2 = default;
            // old[k .. k + 11] are the samples lag + 11 .. lag before cur[k]
            ReadOnlySpan<double> cur = buf.AsSpan(Pad, len), old = buf.AsSpan(Pad - lag - 11, len + 11);
            while (cur.Length >= 2 && old.Length >= 13)
            {
                Vector256<double> x = Vector256.Create(cur[0]), y = Vector256.Create(cur[1]);
                a2 += x * Vector256.Create(old);
                b2 += y * Vector256.Create(old.Slice(1, 4));
                a1 += x * Vector256.Create(old.Slice(4, 4));
                b1 += y * Vector256.Create(old.Slice(5, 4));
                a0 += x * Vector256.Create(old.Slice(8, 4));
                b0 += y * Vector256.Create(old.Slice(9, 4));
                cur = cur[2..];
                old = old[2..];
            }
            if (cur.Length > 0)
            {
                var x = Vector256.Create(cur[0]);
                a2 += x * Vector256.Create(old);
                a1 += x * Vector256.Create(old.Slice(4, 4));
                a0 += x * Vector256.Create(old.Slice(8, 4));
            }
            Reverse(a0 + b0).CopyTo(autoc[lag..]);
            Reverse(a1 + b1).CopyTo(autoc[(lag + 4)..]);
            Reverse(a2 + b2).CopyTo(autoc[(lag + 8)..]);
        }
    }

    /// <summary>compute_lpc_coefs with normalize = 1, fail = 0: row i holds the predictor of order i + 1.</summary>
    private static void ComputeCoefs(ReadOnlySpan<double> autoc, int maxOrder, Span<double> lpc)
    {
        double err = autoc[0];
        autoc = autoc[1..];
        ReadOnlySpan<double> last = lpc;
        for (int i = 0; i < maxOrder; i++)
        {
            double r = -autoc[i];
            for (int j = 0; j < i; j++) r -= last[j] * autoc[i - j - 1];
            if (err != 0) r /= err;
            err *= 1.0 - r * r;
            var row = lpc.Slice(i * MaxOrder, MaxOrder);
            row[i] = r;
            for (int j = 0; j < (i + 1) >> 1; j++)
            {
                double f = last[j], b = last[i - 1 - j];
                row[j] = f + r * b;
                row[i - 1 - j] = b + r * f;
            }
            last = row;
        }
    }

    /// <summary>quantize_lpc_coefs: returns the shift.</summary>
    private static int QuantizeCoefs(Span<double> lpc, int precision, Span<int> dst, int minShift, int maxShift, int zeroShift)
    {
        int qmax = (1 << (precision - 1)) - 1;
        double cmax = 0.0;
        foreach (double v in lpc) { double a = Math.Abs(v); cmax = cmax > a ? cmax : a; }
        if (cmax * (1 << maxShift) < 1.0) { dst.Clear(); return zeroShift; }
        int sh = maxShift;
        while (cmax * (1 << sh) > qmax && sh > minShift) sh--;
        if (sh == 0 && cmax > qmax)
        {
            double scale = qmax / cmax;
            for (int i = 0; i < lpc.Length; i++) lpc[i] *= scale;
        }
        double error = 0;
        for (int i = 0; i < lpc.Length; i++)
        {
            error -= lpc[i] * (1 << sh);
            dst[i] = Math.Clamp((int)MathF.Round((float)error), -qmax, qmax); // lrintf
            error -= dst[i];
        }
        return sh;
    }
}
