// vaguedenoiser: noise reduction by shrinking wavelet coefficients. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: doc/filters.texi, "ffmpeg -h filter=vaguedenoiser"; D. Donoho and I. Johnstone, "Ideal spatial adaptation by wavelet shrinkage", Biometrika 81
// (1994), for hard and soft thresholds; H.-Y. Gao, "Wavelet shrinkage denoising using the non-negative garrote", J. Comput. Graph. Stat. 7 (1998);
// S. G. Chang, B. Yu and M. Vetterli, "Adaptive wavelet thresholding for image denoising and compression", IEEE Trans. Image Process. 9 (2000), for the
// threshold per band. Which bands are shrunk, the number of levels and the estimate for "bayes" were measured (dotnet/licences/independent-filters.md).
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

internal sealed class WaveletShrinkage : VideoFilter
{
    private enum Method { Hard, Soft, Garrote }

    private readonly LiftedWavelet?[] _planes = new LiftedWavelet?[4];
    private Method _method;
    private float _threshold, _keep;
    private bool _adaptive;
    private int _levels, _mask;

    protected internal override void Init()
    {
        (_method, _adaptive, _mask) = ((Method)Options.I("method"), Options.I("type") == 1, Options.I("planes"));
        _keep = 1 - Options.F("percent") / 100;
    }

    protected internal override void ConfigureInput(Link l)
    {
        _threshold = Options.F("threshold") * (1 << Depth - 8);
        // the smallest plane sets the number of levels for all
        int smallest = Math.Min(PlaneW(l, Math.Min(1, l.Desc.PlaneCount - 1)), PlaneH(l, Math.Min(1, l.Desc.PlaneCount - 1)));
        _levels = Math.Clamp(MathUtil.Log2((uint)Math.Max(smallest - 1, 1)) - 1, 0, Options.I("nsteps"));
        for (int p = 0; p < l.Desc.PlaneCount; p++) _planes[p] = (_mask >> p & 1) != 0 ? new(PlaneW(l, p), PlaneH(l, p)) : null;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = f.Planes[0].Buffer!.IsWritable ? f : NewLike(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            if (_planes[p] is not { } t)
            {
                if (o != f) CopyPlane(o, p, f, p, w * (Depth > 8 ? 2 : 1), h);
            }
            else if (Depth > 8) Run<U16>(f, o, p, t, w, h);
            else Run<U8>(f, o, p, t, w, h);
        }
        if (o != f) Graph.Recycle(f);
        Send(0, o);
    }

    private void Run<T>(Frame f, Frame o, int p, LiftedWavelet t, int w, int h) where T : struct, IPix
    {
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(p, y, w * T.Size);
            var d = t.Row(y, w);
            int x = 0;
            for (; x <= w - 8; x += 8) Vector256.ConvertToSingle(T.Load8(s, x)).CopyTo(d[x..]);
            for (; x < w; x++) d[x] = T.Get(s, x);
        }
        Denoise(t, w, h, _levels);
        int max = (1 << Depth) - 1;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<float> s = t.Row(y, w);
            var d = o.Row(p, y, w * T.Size);
            int x = 0;
            for (; x <= w - 8; x += 8)
                T.Store8(d, x, Vector256.ConvertToInt32(Vector256.Min(Vector256.Max(Vector256.Create(s.Slice(x, 8)) + Vector256.Create(0.5f), Vector256<float>.Zero), Vector256.Create((float)max))));
            for (; x < w; x++) T.Put(d, x, (int)Math.Clamp(s[x] + 0.5f, 0, max));
        }
    }

    private void Denoise(LiftedWavelet t, int w, int h, int levels)
    {
        if (levels == 0)
        {
            Shrink(t, 0, 0, w, h);
            return;
        }
        t.Forward(w, h);
        int lw = LiftedWavelet.Low(w), lh = LiftedWavelet.Low(h);
        Shrink(t, lw, 0, w - lw, lh);
        Shrink(t, 0, lh, lw, h - lh);
        Shrink(t, lw, lh, w - lw, h - lh);
        Denoise(t, lw, lh, levels - 1);
        t.Inverse(w, h);
    }

    /// <summary>Shrinks the coefficients of a band, also those of the last low band.</summary>
    private void Shrink(LiftedWavelet t, int x, int y, int w, int h)
    {
        float threshold = _threshold;
        if (_adaptive)
        {
            double energy = 0;
            for (int i = 0; i < h; i++) energy += Energy(t.Row(y + i, x + w)[x..]);
            // BayesShrink: the noise variance over the deviation of the signal. The output of FFmpeg shows that the variance of the signal is E(c^2) - s there, where the paper has E(c^2) - s^2;
            // it follows that weak bands vanish and that strong ones have a lower threshold than in the paper.
            double signal = energy / ((double)w * h) - threshold;
            threshold = signal > 0 ? (float)((double)threshold * threshold / Math.Sqrt(signal)) : float.PositiveInfinity;
        }
        for (int i = 0; i < h; i++)
        {
            var row = t.Row(y + i, x + w)[x..];
            if (_method == Method.Hard) Hard(row, threshold, _keep);
            else if (_method == Method.Soft) Soft(row, threshold, _keep);
            else Garrote(row, threshold, _keep);
        }
    }

    private static float Energy(ReadOnlySpan<float> row)
    {
        var sum = Vector256<float>.Zero;
        float rest = 0;
        for (; row.Length >= 8; row = row[8..])
        {
            var v = Vector256.Create(row);
            sum += v * v;
        }
        foreach (float v in row) rest += v * v;
        return rest + Vector256.Sum(sum);
    }

    // Each of these mixes the shrunk coefficient with "keep" parts of the original one.

    private static void Hard(Span<float> row, float t, float keep)
    {
        for (; row.Length >= 8; row = row[8..])
        {
            var c = Vector256.Create((ReadOnlySpan<float>)row);
            Vector256.ConditionalSelect(Vector256.GreaterThan(Vector256.Abs(c), Vector256.Create(t)), c, c * keep).CopyTo(row);
        }
        foreach (ref float c in row) if (Math.Abs(c) <= t) c *= keep;
    }

    private static void Soft(Span<float> row, float t, float keep)
    {
        float less = t * (1 - keep); // not used if t is infinite
        for (; row.Length >= 8; row = row[8..])
        {
            var c = Vector256.Create((ReadOnlySpan<float>)row);
            var a = Vector256.Abs(c);
            var r = Vector256.ConditionalSelect(Vector256.GreaterThan(a, Vector256.Create(t)), a - Vector256.Create(less), a * keep);
            (r | c & Vector256.Create(-0f)).CopyTo(row);
        }
        foreach (ref float c in row) c = Math.Abs(c) <= t ? c * keep : c - MathF.CopySign(less, c);
    }

    private static void Garrote(Span<float> row, float t, float keep)
    {
        float less = t * t * (1 - keep); // not used if t is infinite
        for (; row.Length >= 8; row = row[8..])
        {
            var c = Vector256.Create((ReadOnlySpan<float>)row);
            Vector256.ConditionalSelect(Vector256.GreaterThan(Vector256.Abs(c), Vector256.Create(t)), c - Vector256.Create(less) / c, c * keep).CopyTo(row);
        }
        foreach (ref float c in row) c = Math.Abs(c) <= t ? c * keep : c - less / c;
    }
}
