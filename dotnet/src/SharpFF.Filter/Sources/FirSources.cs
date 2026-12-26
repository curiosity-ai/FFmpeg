// Port of libavfilter/asrc_afdelaysrc.c, asrc_hilbert.c, asrc_sinc.c, asrc_afirsrc.c and asrc_anoisesrc.c (LGPL-2.1-or-later).
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Filter;

/// <summary>A source that sends the coefficients of a filter.</summary>
public abstract class CoefficientSource : SourceFilter
{
    private long _pts;
    protected float[] Taps = [];

    protected CoefficientSource() => (InputTypes, OutputTypes) = ([], [MediaType.Audio]);

    protected virtual SampleFormat Format => SampleFormat.Flt;
    protected abstract void Compute(int rate);

    protected internal override void QueryFormats()
    {
        SetSampleFormats(Format);
        Out.Out.Layouts = ValueSet<ChannelLayout>.Of(ChannelLayout.Mono);
        Out.Out.SampleRates = ValueSet<int>.Of(Options.I("sample_rate"));
    }

    protected internal override void ConfigureOutput(Link link)
    {
        int rate = Options.I("sample_rate");
        link.TimeBase = new(1, rate);
        Compute(rate);
    }

    protected sealed override void Produce()
    {
        int n = (int)Math.Min(Options.I("nb_samples"), Taps.Length - _pts);
        if (n <= 0)
        {
            SendEof(0, _pts);
            return;
        }
        var f = NewAudio(Out, n);
        for (int i = 0; i < f.PlaneCount; i++) Samples<float>.Write(Taps, (int)_pts, n, f.AudioData(i));
        f.Pts = _pts;
        _pts += n;
        Send(0, f);
    }

    private protected static float Sin(double x) => MathF.Sin((float)x);
    private protected static float Cos(double x) => MathF.Cos((float)x);
}

public sealed class FractionalDelaySource : CoefficientSource
{
    private ChannelLayout _layout;

    protected override SampleFormat Format => SampleFormat.FltP;

    protected internal override void Init()
    {
        if (!ChannelLayout.TryParse(Options.Str("channel_layout"), out _layout)) throw SharpFFException.InvalidArgument("invalid channel layout");
    }

    protected internal override void QueryFormats()
    {
        base.QueryFormats();
        Out.Out.Layouts = ValueSet<ChannelLayout>.Of(_layout);
    }

    private static float Sinc(double v)
    {
        float x = (float)v;
        return x == 0f ? 1f : (float)(Sin(Math.PI * x) / (Math.PI * x));
    }

    protected override void Compute(int rate)
    {
        double delay = Options.D("delay");
        int n = Options.I("taps");
        if (n <= 0) n = (int)(delay * 8 + 1);
        Taps = new float[n];
        for (int i = 0; i < n; i++)
        {
            float x = i;
            Taps[i] = Sinc(x - delay) * Cos(Math.PI * (x - delay) / n) / Sinc((x - delay) / n);
        }
    }
}

public sealed class HilbertSource : CoefficientSource
{
    protected internal override void Init()
    {
        int n = Options.I("taps");
        if ((n & 1) == 0) throw SharpFFException.InvalidArgument($"Number of taps {n} must be odd length.");
    }

    protected override void Compute(int rate)
    {
        int n = Options.I("taps");
        Taps = new float[n];
        WindowFunctions.Generate(Taps, Options.I("win_func"));
        for (int i = 0; i < n; i++)
        {
            int k = -(n / 2) + i;
            float pk = (float)(Math.PI * k);
            if ((k & 1) != 0) Taps[i] *= (1f - MathF.Cos(pk)) / pk;
            else Taps[i] = 0;
        }
    }
}

public sealed class SincSource : CoefficientSource
{
    private static readonly float[][] s_beta =
    [
        [-6.784957e-10f, 1.02856e-05f, 0.1087556f, (float)(-0.8988365 + .001)],
        [-6.897885e-10f, 1.027433e-05f, 0.10876f, (float)(-0.8994658 + .002)],
        [-1.000683e-09f, 1.030092e-05f, 0.1087677f, (float)(-0.9007898 + .003)],
        [-3.654474e-10f, 1.040631e-05f, 0.1087085f, (float)(-0.8977766 + .006)],
        [8.106988e-09f, 6.983091e-06f, 0.1091387f, (float)(-0.9172048 + .015)],
        [9.519571e-09f, 7.272678e-06f, 0.1090068f, (float)(-0.9140768 + .025)],
        [-5.626821e-09f, 1.342186e-05f, 0.1083999f, (float)(-0.9065452 + .05)],
        [-9.965946e-08f, 5.073548e-05f, 0.1040967f, (float)(-0.7672778 + .085)],
        [1.604808e-07f, -5.856462e-05f, 0.1185998f, (float)(-1.34824 + .1)],
        [-1.511964e-07f, 6.363034e-05f, 0.1064627f, (float)(-0.9876665 + .18)],
    ];

    private float _beta;

    private static float[] MakeLowPass(int n, float fc, float beta)
    {
        int m = n - 1;
        var h = new float[n];
        float mult = (float)(1f / WindowFunctions.BesselI0(beta)), mult1 = 1f / (.5f * m);
        for (int i = 0; i <= m / 2; i++)
        {
            float z = i - .5f * m, x = (float)(z * Math.PI), y = z * mult1;
            h[i] = x != 0 ? MathF.Sin(fc * x) / x : fc;
            h[i] = (float)(h[i] * (WindowFunctions.BesselI0(beta * MathF.Sqrt(1f - y * y)) * mult));
            h[m - i] = h[i];
        }
        return h;
    }

    private static float KaiserBeta(float att, float band)
    {
        if (att >= 60f)
        {
            float realm = MathF.Log(band / .0005f) / MathF.Log(2f);
            int k = CMath.ToInt(realm);
            float[] c0 = s_beta[Math.Clamp(k, 0, 9)], c1 = s_beta[(int)Math.Clamp(1L + k, 0, 9)];
            float b0 = ((c0[0] * att + c0[1]) * att + c0[2]) * att + c0[3], b1 = ((c1[0] * att + c1[1]) * att + c1[2]) * att + c1[3];
            return b0 + (b1 - b0) * (realm - k);
        }
        if (att > 50f) return .1102f * (att - 8.7f);
        return att > 20.96f ? .58417f * MathF.Pow(att - 20.96f, .4f) + .07886f * (att - 20.96f) : 0;
    }

    private float[] LowPass(float fn, float fc, int taps)
    {
        fc /= fn;
        if (fc <= 0f || fc >= 1f) return [];
        float att = Options.F("att"), band = .05f * .5f;
        if (_beta < 0) _beta = KaiserBeta(att, band * .5f / fc);
        if (taps == 0)
        {
            float a = (float)(att < 60f ? (att - 7.95f) / (2.285f * Math.PI * 2f) : ((.0007528358f - 1.577737e-05 * _beta) * _beta + 0.6248022f) * _beta + .06186902f);
            taps = Math.Clamp(CMath.ToInt(MathF.Ceiling(a / band + 1)), 11, 32767);
            if (Options.B("round")) taps = 1 + 2 * CMath.ToInt(CMath.ToInt(taps / 2 * fc + .5f) / fc + .5f);
        }
        return MakeLowPass(taps | 1, fc, _beta);
    }

    private static void Invert(float[] h)
    {
        for (int i = 0; i < h.Length; i++) h[i] = -h[i];
        h[(h.Length - 1) / 2] += 1;
    }

    private static float Jump(float delta, float detect) => detect * ((delta < -detect * .7f ? 1 : 0) - (delta > detect * .7f ? 1 : 0));

    private static float[] ToPhase(float[] h, float phase)
    {
        float phase1 = (phase > 50f ? 100f - phase : phase) / 50f;
        int n = 32, peak = 0;
        for (int i = h.Length; i > 1; i >>= 1) n <<= 1;
        float[] w = new float[n + 2], wraps = new float[n / 2 + 1];
        h.CopyTo(w, 0);
        ExactRdft<float> forward = new(n, false), inverse = new(n, true);
        forward.Transform(w, w);
        float previous1 = 0, previous2 = 0, sum1 = 0, sum2 = 0;
        for (int i = 0; i <= n; i += 2)
        {
            float angle = MathF.Atan2(w[i + 1], w[i]), delta = angle - previous2, adjust = Jump(delta, (float)(2 * Math.PI));
            previous2 = angle;
            sum2 += adjust;
            angle += sum2;
            delta = angle - previous1;
            adjust = Jump(delta, MathF.PI);
            previous1 = angle;
            sum1 += Math.Abs(adjust);
            wraps[i >> 1] = sum1;
            float m = MathF.Sqrt(w[i] * w[i] + w[i + 1] * w[i + 1]);
            (w[i], w[i + 1]) = (m != 0 ? MathF.Log(m) : -26, 0);
        }
        inverse.Transform(w, w);
        float scale = 2f / n;
        for (int i = 0; i < n; i++) w[i] *= scale;
        for (int i = 1; i < n / 2; i++)
        {
            w[i] *= 2;
            w[i + n / 2] = 0;
        }
        forward.Transform(w, w);
        for (int i = 2; i < n; i += 2) w[i + 1] = phase1 * i / n * wraps[n >> 1] + (1 - phase1) * (w[i + 1] + wraps[i >> 1]) - wraps[i >> 1];
        w[0] = (float)Math.Exp(w[0]);
        w[1] = (float)Math.Exp(w[1]);
        for (int i = 2; i < n; i += 2)
        {
            float x = MathF.Exp(w[i]), a = w[i + 1];
            (w[i], w[i + 1]) = (x * MathF.Cos(a), x * MathF.Sin(a));
        }
        inverse.Transform(w, w);
        for (int i = 0; i < n; i++) w[i] *= scale;
        float sum = 0, peakSum = 0;
        int last = Math.Min(n - 1, CMath.ToInt(wraps[n >> 1] / Math.PI + .5f));
        for (int i = 0; i <= last; i++)
        {
            sum += w[i];
            if (Math.Abs(sum) > Math.Abs(peakSum)) (peakSum, peak) = (sum, i);
        }
        while (peak != 0 && Math.Abs(w[peak - 1]) > Math.Abs(w[peak]) && w[peak - 1] * w[peak] > 0) peak--;
        int begin = 0;
        if (phase1 == 1) begin = peak - h.Length / 2;
        else if (phase1 != 0)
        {
            begin = CMath.ToInt((.997f - (2 - phase1) * .22f) * h.Length + .5f);
            int end = CMath.ToInt((.997f + (0 - phase1) * .22f) * h.Length + .5f);
            begin = peak - (begin & ~3);
            end = peak + 1 + (end + 3 & ~3);
            h = new float[Math.Max(0, end - begin)];
        }
        for (int i = 0; i < h.Length; i++) h[i] = w[begin + (phase > 50f ? h.Length - 1 - i : i) + n & n - 1];
        return h;
    }

    protected override void Compute(int rate)
    {
        float fn = rate * .5f, high = Options.F("hp"), low = Options.F("lp"), phase = Options.F("phase");
        if (high >= fn || low >= fn) throw SharpFFException.InvalidArgument($"filter frequency must be less than {rate}/2.");
        _beta = Options.F("beta");
        float[] a = LowPass(fn, high, Options.I("hptaps")), b = LowPass(fn, low, Options.I("lptaps"));
        if (a.Length > 0) Invert(a);
        var h = b.Length > a.Length ? b : a;
        if (a.Length > 0 && b.Length > 0)
        {
            var other = h == a ? b : a;
            for (int i = 0; i < other.Length; i++) h[i + (h.Length - other.Length) / 2] += other[i];
            if (high < low) Invert(h);
        }
        if (phase != 50f) h = ToPhase(h, phase);
        Taps = new float[2 << System.Numerics.BitOperations.Log2((uint)h.Length | 1)];
        h.CopyTo(Taps, 0);
    }
}

public abstract class PointSource : CoefficientSource
{
    /// <summary>parse_string: numbers separated by any character. The array has room for <paramref name="extra"/> more.</summary>
    protected static float[] Parse(string s, int extra, out int count)
    {
        var r = new List<float>();
        ReadOnlySpan<char> t = s;
        do
        {
            r.Add((float)Expr.ParseNumber(t, out int n));
            t = t[n..];
            if (t.Length > 0) t = t[1..];
        } while (t.Length > 0);
        count = r.Count;
        for (int i = 0; i < extra; i++) r.Add(0);
        return [.. r];
    }
}

public sealed class FirSource : PointSource
{
    protected override void Compute(int rate)
    {
        int taps = Options.I("taps");
        if ((taps & 1) == 0)
        {
            Log.Warn($"[{Instance} @ 0x0] Number of taps {taps} must be odd length.");
            taps |= 1;
        }
        float[] freq = Parse(Options.Str("frequency"), 0, out int m), mag = Parse(Options.Str("magnitude"), m, out int mags), phase = Parse(Options.Str("phase"), m, out int phases);
        if (m != mags && m != phases && m >= 2) throw SharpFFException.InvalidArgument("Number of frequencies, magnitudes and phases must be same and >= 2.");
        if (freq[0] != 0) throw SharpFFException.InvalidArgument("First frequency must be 0.");
        if (freq[m - 1] != 1) throw SharpFFException.InvalidArgument("Last frequency must be 1.");
        for (int i = 1; i < m; i++) if (freq[i] < freq[i - 1]) throw SharpFFException.InvalidArgument("Frequencies must be in increasing order.");
        int n = 2 << System.Numerics.BitOperations.Log2((uint)taps), middle = taps / 2;
        float[] s = new float[2 * n], d = new float[2 * n], win = new float[taps];
        WindowFunctions.Generate(win, Options.I("win_func"));
        for (int i = 0; i < n / 2; i++)
        {
            float x = i / (float)(n / 2);
            int j = 1;
            while (j < m && !(x <= freq[j])) j++;
            if (j == m) continue;
            float t = (x - freq[j - 1]) / (freq[j] - freq[j - 1]);
            float mg = t * (mag[j] - mag[j - 1]) + mag[j - 1], ph = t * (phase[j] - phase[j - 1]) + phase[j - 1];
            (s[2 * i], s[2 * i + 1]) = (mg * MathF.Cos(ph), mg * MathF.Sin(ph));
        }
        new ExactFft<float>(n, true).Transform(s, d);
        float compensation = 2f / n;
        Taps = new float[taps];
        for (int i = 0; i <= middle; i++)
        {
            Taps[i] = d[2 * (middle - i)] * compensation * win[i];
            Taps[middle + i] = d[2 * i] * compensation * win[middle + i];
        }
    }
}

public sealed class FirEqualizerSource : PointSource
{
    private static readonly float[][] s_presets =
    [
        [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], // flat
        [5.0f, 4.5f, 4.0f, 3.5f, 1.5f, 1.0f, 1.5f, 1.5f, 2.0f, 3.0f, 3.5f, 4.0f, 3.7f, 3.0f, 3.0f, 0], // acoustic
        [10.0f, 8.8f, 8.5f, 6.5f, 2.5f, 1.5f, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], // bass
        [-5.5f, -5.0f, -4.5f, -4.2f, -3.5f, -3.0f, -1.9f, 0, 0, 0, 0, 0, 0, 0, 0, 0], // beats
        [-0.3f, 0.3f, -3.5f, -9.0f, -1.0f, 0.0f, 1.8f, 2.1f, 0.0f, 0.0f, 0.0f, 4.4f, 9.0f, 9.0f, 9.0f, 0], // classic
        [3.5f, 5.5f, 6.5f, 9.5f, 8.0f, 6.5f, 3.5f, 2.5f, 1.3f, 5.0f, 7.0f, 9.0f, 10.0f, 11.0f, 9.0f, 0], // clear
        [12.0f, 8.0f, 0.0f, -6.7f, -12.0f, -9.0f, -3.5f, -3.5f, -6.1f, 0.0f, -3.0f, -5.0f, 0.0f, 1.2f, 3.0f, 0], // deep bass
        [12.0f, 10.0f, 0.5f, -1.0f, -3.0f, -5.0f, -5.0f, -4.8f, -4.5f, -2.5f, -1.0f, 0.0f, -2.5f, -2.5f, 0.0f, 0], // dubstep
        [4.0f, 4.0f, 3.5f, 1.0f, 0.0f, -0.5f, -2.0f, 0.0f, 2.0f, 0.0f, 0.0f, 1.0f, 3.0f, 4.0f, 4.5f, 0], // electronic
        [6.1f, 7.0f, 12.0f, 6.1f, -5.0f, -12.0f, -2.5f, 3.0f, 6.5f, 0.0f, -2.2f, -4.5f, -6.1f, -9.2f, -10.0f, 0], // hardstyle
        [4.5f, 4.3f, 4.0f, 2.5f, 1.5f, 3.0f, -1.0f, -1.5f, -1.5f, 1.5f, 0.0f, -1.0f, 0.0f, 1.5f, 3.0f, 0], // hip-hop
        [0.0f, 0.0f, 0.0f, 2.0f, 4.0f, 5.9f, -5.9f, -4.5f, -2.5f, 2.5f, 1.0f, -0.8f, -0.8f, -0.8f, -0.8f, 0], // jazz
        [10.5f, 10.5f, 7.5f, 0.0f, 2.0f, 5.5f, 0.0f, 0.0f, 0.0f, 6.1f, 0.0f, 0.0f, 6.1f, 10.0f, 12.0f, 0], // metal
        [3.0f, 3.0f, 6.1f, 8.5f, 9.0f, 7.0f, 6.1f, 6.1f, 5.0f, 8.0f, 3.5f, 3.5f, 8.0f, 10.0f, 8.0f, 0], // movie
        [0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.3f, 2.0f, 2.5f, 5.0f, -1.5f, -2.0f, -3.0f, -3.0f, -3.0f, -3.0f, 0], // pop
        [3.0f, 3.0f, 7.0f, 6.1f, 4.5f, 1.5f, -1.5f, -2.0f, -1.5f, 2.0f, 2.5f, 3.0f, 3.5f, 3.8f, 4.0f, 0], // r&b
        [0.0f, 0.0f, 0.0f, 3.0f, 3.0f, -10.0f, -4.0f, -1.0f, 0.8f, 3.0f, 3.0f, 3.0f, 3.0f, 3.0f, 3.0f, 0], // rock
        [-1.5f, -2.0f, -3.0f, -3.0f, -0.5f, 1.5f, 3.5f, 3.5f, 3.5f, 3.0f, 2.0f, 1.5f, 0.0f, 0.0f, -1.5f, 0], // vocal booster
    ];

    private static float Interpolate(float[] freq, float[] mag, int j, float x, bool cubic, bool last)
    {
        if (!cubic)
        {
            float d = freq[j + 1] - freq[j], d0 = x - freq[j], d1 = freq[j + 1] - x;
            return d0 != 0 && d1 != 0 ? (d0 * mag[j + 1] + d1 * mag[j]) / d : d0 != 0 ? mag[j + 1] : mag[j];
        }
        if (x <= freq[j]) return mag[j];
        float unit = freq[j + 1] - freq[j], m0 = j != 0 ? unit * (mag[j] - mag[j - 1]) / (freq[j] - freq[j - 1]) : 0, m1 = mag[j + 1] - mag[j];
        float m2 = !last ? unit * (mag[j + 2] - mag[j + 1]) / (freq[j + 2] - freq[j + 1]) : 0, sum = Math.Abs(m0) + Math.Abs(m1);
        m0 = sum > 0f ? (Math.Abs(m0) * m1 + Math.Abs(m1) * m0) / sum : 0f;
        sum = Math.Abs(m1) + Math.Abs(m2);
        m1 = sum > 0f ? (Math.Abs(m1) * m2 + Math.Abs(m2) * m1) / sum : 0f;
        float dd = mag[j], c = m0, b = 3f * mag[j + 1] - m1 - 2f * c - 3f * dd, a = mag[j + 1] - b - c - dd, x1 = (x - freq[j]) / unit, x2 = x1 * x1, x3 = x2 * x1;
        return a * x3 + b * x2 + c * x1 + dd;
    }

    protected override void Compute(int rate)
    {
        int preset = Options.I("preset"), taps = Options.I("taps"), n = taps * 2;
        float[] freq = Parse(preset < 0 ? Options.Str("bands") : "25 40 63 100 160 250 400 630 1000 1600 2500 4000 6300 10000 16000 24000", 2, out int m), mag;
        int gains = m;
        if (preset < 0) mag = Parse(Options.Str("gains"), 2, out gains);
        else
        {
            mag = new float[m + 2];
            s_presets[preset].CopyTo(mag, 0);
        }
        if (m != gains || m < 2) throw SharpFFException.InvalidArgument("Number of bands and gains must be same and >= 2.");
        (freq[m], mag[m]) = (rate * 0.5f, mag[m - 1]);
        float factor = CMath.FFMin(rate * 0.5f, freq[m - 1]) / n;
        float[] s = new float[2 * n], d = new float[2 * n];
        for (int i = 0; i < taps; i++)
        {
            float x = factor * i;
            int j = 0;
            while (j < m && !(x <= freq[j + 1])) j++;
            if (j < m) s[2 * i] = s[2 * (n - i - 1)] = Interpolate(freq, mag, j, x, Options.I("interp") != 0, j == taps - 1);
        }
        for (int i = 0; i < n; i++) s[2 * i] = CMath.Exp10(s[2 * i] / 20f);
        var inverse = new ExactFft<float>(n, true);
        Taps = new float[taps];
        if (Options.I("phase") == 0)
        {
            inverse.Transform(s, d);
            int middle = taps / 2;
            for (int i = 0; i < middle; i++) Taps[middle - i] = Taps[middle + i] = d[2 * i] / n;
            return;
        }
        float threshold = MathF.Pow(10f, -100f / 20f), log = MathF.Log(threshold);
        for (int i = 0; i < n; i++) s[2 * i] = s[2 * i] < threshold ? log : MathF.Log(s[2 * i]);
        inverse.Transform(s, d);
        for (int i = 0; i < d.Length; i++) d[i] /= n;
        for (int i = 1; i < taps; i++)
        {
            d[2 * i] += d[2 * (n - i)];
            d[2 * i + 1] -= d[2 * (n - i) + 1];
            d[2 * (n - i)] = d[2 * (n - i) + 1] = 0;
        }
        d[2 * (taps - 1) + 1] *= -1f;
        new ExactFft<float>(n).Transform(d, s);
        for (int i = 0; i < n; i++)
        {
            float r = MathF.Exp(s[2 * i]), a = s[2 * i + 1];
            (s[2 * i], s[2 * i + 1]) = (r * MathF.Cos(a), r * MathF.Sin(a));
        }
        inverse.Transform(s, d);
        for (int i = 0; i < taps; i++) Taps[i] = d[2 * i] / n;
    }
}

public sealed class NoiseSource : SourceFilter
{
    private readonly double[] _b = new double[7];
    private Lfg _random = null!;
    private long _left, _pts;
    private bool _infinite;
    private int _color;
    private double _amplitude;
    private double[] _data = [];

    public NoiseSource() => (InputTypes, OutputTypes) = ([], [MediaType.Audio]);

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.Dbl);
        Out.Out.Layouts = ValueSet<ChannelLayout>.Of(ChannelLayout.Mono);
        Out.Out.SampleRates = ValueSet<int>.Of(Options.I("sample_rate"));
    }

    protected internal override void ConfigureOutput(Link link)
    {
        int rate = Options.I("sample_rate");
        link.TimeBase = new(1, rate);
        long seed = Options.L("seed"), duration = Options.L("duration");
        _random = new(seed == -1 ? (uint)Random.Shared.NextInt64(1L << 32) : (uint)seed);
        _infinite = duration == 0;
        _left = MathUtil.Rescale(duration, rate, FFConst.TimeBase);
        (_color, _amplitude) = (Options.I("color"), Options.D("amplitude"));
        if (_color == 5) (_b[0], _b[1]) = (_amplitude * Options.D("density"), _amplitude);
    }

    private double Filter(double w)
    {
        var b = _b;
        double v;
        switch (_color)
        {
            case 0: return w;
            case 1:
                b[0] = 0.99886 * b[0] + w * 0.0555179;
                b[1] = 0.99332 * b[1] + w * 0.0750759;
                b[2] = 0.96900 * b[2] + w * 0.1538520;
                b[3] = 0.86650 * b[3] + w * 0.3104856;
                b[4] = 0.55000 * b[4] + w * 0.5329522;
                b[5] = -0.7616 * b[5] - w * 0.0168980;
                break;
            case 3:
                b[0] = 0.0555179 * w - 0.99886 * b[0];
                b[1] = 0.0750759 * w - 0.99332 * b[1];
                b[2] = 0.1538520 * w - 0.96900 * b[2];
                b[3] = 0.3104856 * w - 0.86650 * b[3];
                b[4] = 0.5329522 * w - 0.55000 * b[4];
                b[5] = -0.016898 * w + 0.76160 * b[5];
                break;
            case 2:
                b[0] = v = (0.02 * w + b[0]) / 1.02;
                return v * 3.5;
            case 4:
                b[0] = v = (0.02 * w - b[0]) / 1.02;
                return v * 3.5;
            default: return Math.Sign(w) * b[1] * (Math.Abs(w) < b[0] ? 1 : 0);
        }
        v = b[0] + b[1] + b[2] + b[3] + b[4] + b[5] + b[6] + w * 0.5362;
        b[6] = w * 0.115926;
        return v * 0.11;
    }

    protected override void Produce()
    {
        int n = Options.I("nb_samples");
        if (!_infinite)
        {
            if (_left <= 0)
            {
                SendEof(0, _pts);
                return;
            }
            n = (int)Math.Min(n, _left);
            _left -= n;
        }
        var f = NewAudio(Out, n);
        if (_data.Length < n) _data = new double[n];
        for (int i = 0; i < n; i++) _data[i] = Filter(_amplitude * (2 * ((double)_random.Next() / 0xffffffff) - 1));
        Samples<double>.Write(_data, 0, n, f.AudioData(0));
        f.Pts = _pts;
        _pts += n;
        Send(0, f);
    }
}
