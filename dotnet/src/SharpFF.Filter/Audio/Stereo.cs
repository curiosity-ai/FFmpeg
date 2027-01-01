// Port of libavfilter/af_haas.c, af_stereotools.c, af_stereowiden.c, af_virtualbass.c, af_crystalizer.c, af_compensationdelay.c,
// af_asubboost.c, af_asupercut.c and af_deesser.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class HaasFilter : AudioFilter
{
    private readonly Samples<double> _s = new();
    private double[] _buffer = [];
    private uint _w, _delay0, _delay1;
    private double _l0, _l1, _r0, _r1;

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.Dbl);
        SetLayouts(ChannelLayout.Stereo);
    }

    protected internal override void ConfigureInput(Link link)
    {
        int min = (int)(link.SampleRate * 40 * 0.001), size = 1;
        while (size < min) size <<= 1;
        _buffer = new double[size];
        _delay0 = (uint)(Options.D("left_delay") * 0.001 * link.SampleRate);
        _delay1 = (uint)(Options.D("right_delay") * 0.001 * link.SampleRate);
        double p0 = Options.B("left_phase") ? 1.0 : -1.0, p1 = Options.B("right_phase") ? 1.0 : -1.0;
        double b0 = Options.D("left_balance"), b1 = Options.D("right_balance"), g0 = Options.D("left_gain"), g1 = Options.D("right_gain");
        _l0 = (b0 + 1) / 2 * g0 * p0;
        _r0 = (1.0 - (b0 + 1) / 2) * g0 * p0;
        _l1 = (b1 + 1) / 2 * g1 * p1;
        _r1 = (1.0 - (b1 + 1) / 2) * g1 * p1;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        double levelIn = Options.D("level_in"), levelOut = Options.D("level_out"), sideGain = Options.D("side_gain");
        int source = Options.I("middle_source");
        bool invert = Options.B("middle_phase");
        var s = _s.Load(f).Span(0);
        var buffer = _buffer;
        uint mask = (uint)buffer.Length - 1, w = _w;
        for (int i = 0; i + 1 < s.Length; i += 2)
        {
            double mid = source switch { 0 => s[i], 1 => s[i + 1], 2 => (s[i] + s[i + 1]) * 0.5, _ => (s[i] - s[i + 1]) * 0.5 };
            mid *= levelIn;
            buffer[w] = mid;
            double side0 = buffer[(w - _delay0) & mask], side1 = buffer[(w - _delay1) & mask];
            if (invert) mid = -mid;
            side0 *= sideGain;
            side1 *= sideGain;
            s[i] = (mid + (side0 * _l0 - side1 * _l1)) * levelOut;
            s[i + 1] = (mid + (side1 * _r1 - side0 * _r0)) * levelOut;
            w = (w + 1) & mask;
        }
        _w = w;
        Send(f, _s);
    }
}

public sealed class StereoToolsFilter : AudioFilter
{
    private readonly Samples<double> _s = new();
    private double[] _buffer = [];
    private int _pos;
    private double _invAtan, _cos, _sin;

    protected override bool InternalTimeline => true;

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.Dbl);
        SetLayouts(ChannelLayout.Stereo);
    }

    protected internal override void ConfigureInput(Link link)
    {
        _buffer = new double[((link.SampleRate + 9) / 10 + 1) & ~1];
        OnOptionsChanged();
    }

    protected override void OnOptionsChanged()
    {
        _invAtan = 1.0 / Math.Atan(Options.D("sclevel"));
        double phase = Options.D("phase") / 180 * Math.PI;
        _cos = Math.Cos(phase);
        _sin = Math.Sin(phase);
    }

    /// <summary>The gains are the same for all samples of a frame.</summary>
    private static void Balance(int mode, double balance, out double gl, out double gr)
    {
        gl = 1.0 - CMath.FFMax(0.0, balance);
        gr = 1.0 + CMath.FFMin(0.0, balance);
        if (mode == 1)
        {
            double gd = gl - gr;
            gl = 1.0 + gd;
            gr = 1.0 - gd;
        }
        else if (mode == 2)
        {
            if (balance < 0.0)
            {
                gr = CMath.FFMax(0.5, gr);
                gl = 1.0 / gr;
            }
            else if (balance > 0.0)
            {
                gl = CMath.FFMax(0.5, gl);
                gr = 1.0 / gl;
            }
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        double sb = Options.D("base"), sbal = 1 + Options.D("sbal"), mpan = 1 + Options.D("mpan"), slev = Options.D("slev"), mlev = Options.D("mlev");
        if (sb < 0) sb *= 0.5;
        double levelIn = Options.D("level_in"), levelOut = Options.D("level_out"), scLevel = Options.D("sclevel"), delay = Options.D("delay");
        bool softclip = Options.B("softclip");
        double muteL = Options.B("mutel") ? 0.0 : 1.0, muteR = Options.B("muter") ? 0.0 : 1.0, phaseL = Options.B("phasel") ? -1.0 : 1.0, phaseR = Options.B("phaser") ? -1.0 : 1.0;
        int mode = Options.I("mode"), nbuf = (int)(In.SampleRate * (Math.Abs(delay) / 1000.0));
        nbuf -= nbuf % 2;
        Balance(Options.I("bmode_in"), Options.D("balance_in"), out double il, out double ir);
        Balance(Options.I("bmode_out"), Options.D("balance_out"), out double ol, out double or);
        double p0 = CMath.FFMin(1.0, 2.0 - mpan), p1 = CMath.FFMin(1.0, mpan), b0 = CMath.FFMin(1.0, 2.0 - sbal), b1 = CMath.FFMin(1.0, sbal);
        var s = _s.Load(f).Span(0);
        var buffer = _buffer;
        int length = buffer.Length;
        for (int i = 0; i + 1 < s.Length; i += 2)
        {
            double L = s[i] * levelIn * il, R = s[i + 1] * levelIn * ir, l, r, m, S;
            if (softclip)
            {
                R = _invAtan * Math.Atan(R * scLevel);
                L = _invAtan * Math.Atan(L * scLevel);
            }
            switch (mode)
            {
                case 0:
                case 6:
                    if (mode == 6) (L, R) = (R, L);
                    m = (L + R) * 0.5;
                    S = (L - R) * 0.5;
                    L = m * mlev * p0 + S * slev * b0;
                    R = m * mlev * p1 - S * slev * b1;
                    break;
                case 1:
                    l = L * b0;
                    r = R * b1;
                    L = 0.5 * (l + r) * mlev;
                    R = 0.5 * (l - r) * slev;
                    break;
                case 2:
                case 7:
                case 8:
                case 9:
                    l = L * mlev * p0 + R * slev * b0;
                    r = L * mlev * p1 - R * slev * b1;
                    L = mode is 2 or 7 ? l : r;
                    R = mode is 2 or 8 ? r : l;
                    break;
                case 3:
                    R = L;
                    break;
                case 4:
                    L = R;
                    break;
                case 5:
                    L = (L + R) * 0.5;
                    R = L;
                    break;
                case 10:
                    L = (L - R) * 0.5;
                    R = L;
                    break;
            }
            L *= muteL;
            R *= muteR;
            L *= phaseL;
            R *= phaseR;
            buffer[_pos] = L;
            buffer[_pos + 1] = R;
            if (delay > 0.0) R = buffer[(_pos - nbuf + 1 + length) % length];
            else if (delay < 0.0) L = buffer[(_pos - nbuf + length) % length];
            l = L + sb * L - sb * R;
            r = R + sb * R - sb * L;
            L = l * _cos - r * _sin;
            R = l * _sin + r * _cos;
            _pos += 2;
            if (_pos >= length) _pos = 0;
            if (!Enabled) continue;
            s[i] = L * ol * levelOut;
            s[i + 1] = R * or * levelOut;
        }
        Send(f, _s);
    }
}

public sealed class StereoWidenFilter : AudioFilter
{
    private readonly Samples<float> _s = new();
    private float[] _buffer = [];
    private int _cur;

    protected override bool InternalTimeline => true;

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.Flt);
        SetLayouts(ChannelLayout.Stereo);
    }

    protected internal override void ConfigureInput(Link link)
    {
        int n = (int)CMath.LlRint(Options.F("delay") * link.SampleRate / 1000) * 2;
        if (n == 0) throw SharpFFException.InvalidArgument("The delay is too short");
        _buffer = new float[n];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        float drymix = Options.F("drymix"), crossfeed = Options.F("crossfeed"), feedback = Options.F("feedback");
        var s = _s.Load(f).Span(0);
        var buffer = _buffer;
        int cur = _cur;
        for (int i = 0; i + 1 < s.Length; i += 2, cur += 2)
        {
            float left = s[i], right = s[i + 1];
            if (cur == buffer.Length) cur = 0;
            if (Enabled)
            {
                s[i] = drymix * left - crossfeed * right - feedback * buffer[cur + 1];
                s[i + 1] = drymix * right - crossfeed * left - feedback * buffer[cur];
            }
            buffer[cur] = left;
            buffer[cur + 1] = right;
        }
        _cur = cur;
        Send(f, _s);
    }
}

public sealed class VirtualBassFilter : AudioFilter
{
    private readonly Samples<double> _s = new(), _o = new();
    private double _a0, _a1, _a2, _b0, _b1;

    protected override bool InternalTimeline => true;

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.DblP);
        In.In.Layouts = ValueSet<ChannelLayout>.Of(ChannelLayout.Stereo);
        Out.Out.Layouts = ValueSet<ChannelLayout>.Of(Layouts.Parse("2.1"));
    }

    protected internal override void ConfigureInput(Link link)
    {
        double g = Math.Tan(Math.PI * Options.D("cutoff") / link.SampleRate), k = 1.0 / 0.707;
        _a0 = 1.0 / (1.0 + g * (g + k));
        _a1 = g * _a0;
        _a2 = g * _a1;
    }

    private static double Shape(double x)
    {
        double y = 2.5 * Math.Atan(0.9 * x) + 2.5 * Math.Sqrt(1.0 - 0.9 * x * (0.9 * x)) - 2.5;
        return y < 0.0 ? Math.Sin(y) : y;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _s.Load(f);
        _o.Alloc(3, f.SampleCount);
        Span<double> l = _s.Span(0), r = _s.Span(1), lfe = _o.Span(2);
        l.CopyTo(_o[0]);
        r.CopyTo(_o[1]);
        double st = Math.PI / Options.D("strength"), b0 = _b0, b1 = _b1;
        for (int n = 0; n < l.Length; n++)
        {
            double v0 = (l[n] + r[n]) * 0.5, v3 = v0 - b1, v1 = _a0 * b0 + _a1 * v3, v2 = b1 + _a1 * b0 + _a2 * v3;
            b0 = 2.0 * v1 - b0;
            b1 = 2.0 * v2 - b1;
            lfe[n] = Math.Sin(Shape(0.0 * v0 + 0.0 * v1 + 1.0 * v2) * st);
        }
        (_b0, _b1) = (b0, b1);
        var d = NewAudio(Out, f.SampleCount);
        var layout = d.ChannelLayout;
        d.CopyProps(f);
        d.ChannelLayout = layout;
        _o.Save(d);
        Graph.Recycle(f);
        Send(0, d);
    }
}

public sealed class CrystalizerFilter : TypedFilter
{
    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.Flt, SampleFormat.FltP, SampleFormat.Dbl, SampleFormat.DblP);

    private protected override void Process<T>(Samples<T> s, int count)
    {
        float level = Enabled ? Options.F("i") : 0f;
        T mult = FMath<T>.C(level), scale = T.One / (-mult + T.One);
        bool clip = Options.B("c");
        var prev = State<T>(1);
        int step = s.Length / Math.Max(count, 1);
        for (int c = 0; c < prev.Length; c++)
        {
            var d = step > 1 ? s.Span(0) : s.Span(c);
            T p = prev[c][0];
            for (int i = step > 1 ? c : 0; i < d.Length; i += step)
            {
                T v = d[i];
                if (level >= 0f)
                {
                    d[i] = v + (v - p) * mult;
                    p = v;
                    if (clip) d[i] = FMath<T>.Clip(d[i], -T.One, T.One);
                }
                else
                {
                    p = (v - p * mult) * scale;
                    d[i] = clip ? FMath<T>.Clip(p, -T.One, T.One) : p;
                }
            }
            prev[c][0] = p;
        }
    }
}

public sealed class CompensationDelayFilter : AudioFilter
{
    private readonly Samples<double> _s = new();
    private double[][] _buffer = [];
    private uint _delay, _w;

    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.DblP);

    /// <summary>Seconds that sound needs for a centimetre.</summary>
    private static double FrontDelay(int temp) => 1.0 / (1.85325 * (643.95 * Math.Sqrt((temp + 273.15) / 273.15)) * (1000.0 * 100.0) / (60.0 * 60.0));

    protected internal override void ConfigureInput(Link link)
    {
        uint min = (uint)(link.SampleRate * ((100.0 * 100.0 + 100.0 * 1.0 + 1.0) * FrontDelay(50))), size = 1;
        while (size < min) size <<= 1;
        _buffer = new double[link.Layout.Channels][];
        for (int i = 0; i < _buffer.Length; i++) _buffer[i] = new double[size];
        OnOptionsChanged();
    }

    protected override void OnOptionsChanged() =>
        _delay = (uint)((Options.I("m") * 100.0 + Options.I("cm") * 1.0 + Options.I("mm") * .1) * FrontDelay(Options.I("temp")) * In.SampleRate);

    protected override void OnFrame(int pad, Frame f)
    {
        double dry = Options.D("dry"), wet = Options.D("wet");
        _s.Load(f);
        uint w = _w;
        for (int c = 0; c < _s.Planes; c++)
        {
            var s = _s.Span(c);
            var buffer = _buffer[c];
            uint mask = (uint)buffer.Length - 1, r = (_w - _delay) & mask;
            w = _w;
            foreach (ref double v in s)
            {
                double sample = v;
                buffer[w & mask] = sample;
                v = dry * sample + wet * buffer[r & mask];
                w = (w + 1) & mask;
                r = (r + 1) & mask;
            }
        }
        _w = w;
        if (Enabled) Send(f, _s);
        else Send(0, f);
    }
}

public sealed class SubBoostFilter : AudioFilter
{
    private readonly Samples<double> _s = new();
    private double[][] _buffer = [], _w = [];
    private int[] _pos = [];
    private double _a1, _a2, _b0, _b1, _b2;
    private int _size;
    private ChannelChoice _choice;

    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.DblP);

    protected internal override void ConfigureInput(Link link)
    {
        int n = link.Layout.Channels;
        (_buffer, _w, _pos) = (new double[n][], new double[n][], new int[n]);
        for (int i = 0; i < n; i++) (_buffer[i], _w[i]) = (new double[link.SampleRate / 10], new double[3]);
        OnOptionsChanged();
    }

    protected override void OnOptionsChanged()
    {
        _choice.Reset();
        double w0 = 2 * Math.PI * Options.D("cutoff") / In.SampleRate, alpha = Math.Sin(w0) / 2 * Math.Sqrt(2.0 * (1.0 / Options.D("slope") - 1.0) + 2.0);
        double a0 = 1 + alpha;
        _a1 = -2 * Math.Cos(w0) / a0;
        _a2 = (1 - alpha) / a0;
        _b0 = (1 - Math.Cos(w0)) / 2 / a0;
        _b1 = (1 - Math.Cos(w0)) / a0;
        _b2 = (1 - Math.Cos(w0)) / 2 / a0;
        _size = (int)(In.SampleRate * Options.D("delay") / 1000);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        double mix = Enabled ? 1.0 : 0.0, wet = Enabled ? Options.D("wet") : 1.0, dry = Enabled ? Options.D("dry") : 1.0;
        double feedback = Options.D("feedback"), decay = Options.D("decay"), max = Options.D("boost"), a1 = -_a1, a2 = -_a2;
        var bypass = _choice.Bypass(In.Layout, Options.Str("channels"));
        const double A = 0.00001, B = 1.0 - A;
        _s.Load(f);
        for (int c = 0; c < _s.Planes; c++)
        {
            if (bypass[c]) continue;
            var buffer = _buffer[c];
            var w = _w[c];
            double w0 = w[0], w1 = w[1], w2 = w[2];
            int pos = _pos[c];
            foreach (ref double v in _s.Span(c))
            {
                double s = v, o = s * _b0 + w0;
                w0 = _b1 * s + w1 + a1 * o;
                w1 = _b2 * s + a2 * o;
                double b = buffer[pos] = buffer[pos] * decay + o * feedback;
                double boost = CMath.Clip((1.0 - Math.Abs(s * dry)) / Math.Abs(b), 0.0, max);
                w2 = boost > w2 ? w2 * B + A * boost : w2 * A + B * boost;
                w2 = CMath.Clip(w2, 0.0, max);
                v = (s * dry + w2 * b * mix) * wet;
                if (++pos >= _size) pos = 0;
            }
            (w[0], w[1], w[2]) = (w0, w1, w2);
            _pos[c] = pos;
        }
        Send(f, _s);
    }
}

public enum SuperCut { SubCut, SuperCut, SuperPass, SuperStop }

public sealed class SuperCutFilter(SuperCut type) : TypedFilter
{
    private struct Section
    {
        public double A1, A2, B0, B1, B2;
    }

    private readonly Section[] _s = new Section[10];
    private int _count;
    private bool _bypass;

    protected override bool GenericTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP, SampleFormat.DblP);
    protected internal override void ConfigureInput(Link link) => OnOptionsChanged();

    protected override void OnOptionsChanged()
    {
        bool cut = type is SuperCut.SubCut or SuperCut.SuperCut;
        double cutoff = Options.D(cut ? "cutoff" : "centerf"), w0 = cutoff / In.SampleRate, k = Math.Tan(Math.PI * w0);
        int order = Options.I("order"), odd = order & 1;
        _bypass = w0 >= 0.5;
        if (_bypass) return;
        if (cut)
        {
            bool sub = type == SuperCut.SubCut;
            _count = order / 2 + odd;
            if (odd != 0)
            {
                double omega = 2.0 * Math.Tan(Math.PI * w0);
                ref var c = ref _s[0];
                c.B0 = (sub ? 2.0 : omega) / (2.0 + omega);
                c.B1 = sub ? -c.B0 : c.B0;
                c.B2 = 0.0;
                c.A1 = -(omega - 2.0) / (2.0 + omega);
                c.A2 = 0.0;
            }
            for (int b = odd; b < _count; b++)
            {
                double q = 1.0 / (-2.0 * Math.Cos(Math.PI * (2.0 * (b - odd + 1) + order - 1.0) / (2.0 * order))), norm = 1.0 / (1.0 + k / q + k * k);
                ref var c = ref _s[b];
                c.B0 = sub ? norm : k * k * norm;
                c.B1 = (sub ? -2.0 : 2.0) * c.B0;
                c.B2 = c.B0;
                c.A1 = -2.0 * (k * k - 1.0) * norm;
                c.A2 = -(1.0 - k / q + k * k) * norm;
            }
            return;
        }
        double theta0 = 2.0 * Math.PI * w0, dE = 2.0 * Math.Tan(theta0 / (2.0 * Options.D("qfactor"))) / Math.Sin(theta0);
        _count = order / 2;
        for (int b = 0; b < _count; b += 2)
        {
            double D = 2.0 * Math.Sin((b + 1) * Math.PI / (2.0 * _count)), A = (1.0 + dE / 2.0 * (dE / 2.0)) / (D * dE / 2.0);
            double d = Math.Sqrt(dE * D / (A + Math.Sqrt(A * A - 1.0))), B = D * (dE / 2.0) / d, W = B + Math.Sqrt(B * B - 1.0);
            for (int j = 0; j < 2; j++)
            {
                double theta = 2.0 * Math.Atan(j == 1 ? Math.Tan(theta0 / 2.0) / W : W * Math.Tan(theta0 / 2.0));
                double beta = 0.5 * ((1.0 - d / 2.0 * Math.Sin(theta)) / (1.0 + d / 2.0 * Math.Sin(theta))), gamma = (0.5 + beta) * Math.Cos(theta), alpha;
                ref var c = ref _s[b + j];
                c.A1 = 2.0 * gamma;
                c.A2 = -2.0 * beta;
                if (type == SuperCut.SuperPass)
                {
                    alpha = 0.5 * (0.5 - beta) * Math.Sqrt(1.0 + (W - 1.0 / W) / d * ((W - 1.0 / W) / d));
                    c.B1 = 0.0;
                    c.B2 = -2.0 * alpha;
                }
                else
                {
                    alpha = 0.5 * (0.5 + beta) * ((1.0 - Math.Cos(theta)) / (1.0 - Math.Cos(theta0)));
                    c.B1 = -4.0 * alpha * Math.Cos(theta0);
                    c.B2 = 2.0 * alpha;
                }
                c.B0 = 2.0 * alpha;
            }
        }
    }

    private protected override void Process<T>(Samples<T> s, int count)
    {
        if (_bypass) return;
        var state = State<T>(20);
        double level = Options.D("level");
        for (int ch = 0; ch < s.Planes; ch++)
        {
            var d = s.Span(ch);
            if (typeof(T) == typeof(float))
                foreach (ref T v in d) v = FMath<T>.C(FMath<T>.D(v) * level);
            else
                foreach (ref T v in d) v *= FMath<T>.C(level);
            for (int b = 0; b < _count; b++)
            {
                ref var c = ref _s[b];
                T a1 = FMath<T>.C(c.A1), a2 = FMath<T>.C(c.A2), b0 = FMath<T>.C(c.B0), b1 = FMath<T>.C(c.B1), b2 = FMath<T>.C(c.B2);
                ref T s0 = ref state[ch][b * 2], s1 = ref state[ch][b * 2 + 1];
                T w0 = s0, w1 = s1;
                foreach (ref T v in d)
                {
                    T i = v, o = i * b0 + w0;
                    w0 = b1 * i + w1 + a1 * o;
                    w1 = b2 * i + a2 * o;
                    v = o;
                }
                (s0, s1) = (w0, w1);
            }
        }
    }
}

public sealed class DeesserFilter : AudioFilter
{
    private struct Channel
    {
        public double S1, S2, RatioA, RatioB, IirA, IirB;
        public bool Flip;
    }

    private readonly Samples<double> _s = new();
    private Channel[] _ch = [];

    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.DblP);
    protected internal override void ConfigureInput(Link link)
    {
        _ch = new Channel[link.Layout.Channels];
        foreach (ref var c in _ch.AsSpan()) c.RatioA = c.RatioB = 1.0;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _s.Load(f);
        double rate = In.SampleRate, overall = rate < 44100 ? 44100.0 / rate : rate / 44100.0;
        double intensity = Math.Pow(Options.D("i"), 5) * (8192 / overall), max = 1.0 / Math.Pow(10.0, (Options.D("m") - 1.0) * 48.0 / 20);
        double amount = Options.D("f") * Options.D("f") / overall;
        int mode = Options.I("s");
        for (int c = 0; c < _s.Planes; c++)
        {
            var d = _ch[c];
            foreach (ref double v in _s.Span(c))
            {
                double source = v, sample = source, s3 = d.S2;
                d.S2 = d.S1;
                d.S1 = sample;
                double m1 = (d.S1 - d.S2) * ((d.S1 - d.S2) / 1.3), m2 = (d.S2 - s3) * ((d.S1 - d.S2) / 1.3);
                double sense = (m1 - m2) * ((m1 - m2) / 1.3), attack = 7.0 + sense * 1024;
                sense = 1.0 + intensity * intensity * sense;
                sense = CMath.FFMin(sense, intensity);
                double recovery = 1.0 + 0.01 / sense, offset = 1.0 - Math.Abs(sample), k = offset * amount;
                ref double iir = ref d.Flip ? ref d.IirA : ref d.IirB;
                ref double ratio = ref d.Flip ? ref d.RatioA : ref d.RatioB;
                iir = iir * (1.0 - k) + sample * k;
                ratio = ratio < sense ? (ratio * attack + sense) / (attack + 1.0) : 1.0 + (ratio - 1.0) / recovery;
                ratio = CMath.FFMin(ratio, max);
                sample = iir + (sample - iir) / ratio;
                d.Flip = !d.Flip;
                if (!Enabled) sample = source;
                v = mode switch { 0 => source, 1 => sample, _ => source - sample };
            }
            _ch[c] = d;
        }
        Send(f, _s);
    }
}
