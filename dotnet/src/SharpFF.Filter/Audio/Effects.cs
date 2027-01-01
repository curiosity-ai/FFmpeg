// Port of libavfilter/af_acrusher.c, af_adecorrelate.c, af_adenorm.c, af_aemphasis.c, af_aexciter.c, af_apulsator.c, af_asoftclip.c and
// af_earwax.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class CrusherFilter : AudioFilter
{
    private struct Reduction { public double Target, Real, Samples, Last; }
    private double _dc, _idc, _coeff, _sqr, _aa, _aa1, _samples, _min, _diff, _mix, _phase, _freq;
    private int _round, _mode;
    private Reduction[] _sr = [];
    private readonly Samples<double> _s = new();

    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.Dbl);
    protected internal override void ConfigureInput(Link l)
    {
        _sr = new Reduction[l.Layout.Channels];
        _samples = Options.D("samples");
        OnOptionsChanged();
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        // the LFO writes to the option in C: other commands go on from its last value
        Options.SetValue("samples", _samples);
        return base.OnCommand(cmd, arg);
    }

    protected override void OnOptionsChanged()
    {
        _samples = Options.D("samples");
        _dc = Options.D("dc");
        _idc = 1.0 / _dc;
        _coeff = CMath.Exp2(Options.D("bits")) - 1;
        _sqr = Math.Sqrt(_coeff / 2);
        _aa = Options.D("aa");
        _aa1 = (1.0 - _aa) / 2.0;
        _round = (int)Math.Round(_samples, MidpointRounding.AwayFromZero);
        double rad = Options.D("lforange") / 2.0;
        _min = CMath.FFMax(_samples - rad, 1.0);
        double under = _samples - rad - _min, max = CMath.FFMin(_samples + rad, 250.0), over = _samples + rad - max;
        max -= under;
        _min -= over;
        _diff = max - _min;
        (_freq, _mode, _mix) = (Options.D("lforate"), Options.I("mode"), Options.D("mix"));
    }

    private double Factor(double y, double k) => 0.5 * (Math.Sin(Math.PI * (Math.Abs(y - k) - _aa1) / _aa - Math.PI / 2) + 1);

    private double Reduce(double x)
    {
        x = x > 0 ? x * _dc : x * _idc;
        double y, k;
        if (_mode == 0)
        {
            y = x * _coeff;
            k = MathF.Round((float)y, MidpointRounding.AwayFromZero);
            if (k - _aa1 <= y && y <= k + _aa1) k /= _coeff;
            else if (y > k + _aa1) k = k / _coeff + ((k + 1) / _coeff - k / _coeff) * Factor(y, k);
            else k = k / _coeff - (k / _coeff - (k - 1) / _coeff) * Factor(y, k);
        }
        else
        {
            y = _sqr * Math.Log(Math.Abs(x)) + _sqr * _sqr;
            k = MathF.Round((float)y, MidpointRounding.AwayFromZero);
            if (x == 0) k = 0;
            else if (k - _aa1 <= y && y <= k + _aa1) k = x / Math.Abs(x) * Math.Exp(k / _sqr - _sqr);
            else if (y > k + _aa1)
            {
                double e = Math.Exp(k / _sqr - _sqr);
                k = (x > 0 ? 1 : -1) * (e + (Math.Exp((k + 1) / _sqr - _sqr) - e) * Factor(y, k));
            }
            else
            {
                double e = Math.Exp(k / _sqr - _sqr);
                k = x / Math.Abs(x) * (e - (e - Math.Exp((k - 1) / _sqr - _sqr)) * Factor(y, k));
            }
        }
        k += (x - k) * _mix;
        return k > 0 ? k * _idc : k * _dc;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        double levelIn = Options.D("level_in"), levelOut = Options.D("level_out"), mix = _mix;
        bool lfo = Options.B("lfo");
        int ch = _sr.Length;
        var d = _s.Load(f).Span(0);
        for (; d.Length >= ch; d = d[ch..])
        {
            if (lfo)
            {
                double p = CMath.FFMin(100.0, _phase);
                if (p > 1) p %= 1.0;
                _samples = _min + _diff * (Math.Sin(p * 360.0 * Math.PI / 180) * .5 + 0.5);
                _round = (int)Math.Round(_samples, MidpointRounding.AwayFromZero);
            }
            for (int c = 0; c < ch; c++)
            {
                ref var r = ref _sr[c];
                double x = d[c] * levelIn;
                if (++r.Samples >= _round)
                {
                    r.Target += _samples;
                    r.Real += _round;
                    if (r.Target + _samples >= r.Real + 1)
                    {
                        r.Last = x;
                        (r.Target, r.Real) = (0, 0);
                    }
                    r.Samples = 0;
                }
                x = mix * r.Last + d[c] * (1.0 - mix) * levelIn;
                if (Enabled) d[c] = Reduce(x) * levelOut;
            }
            if (lfo)
            {
                _phase = Math.Abs(_phase + _freq * (1.0 / In.SampleRate));
                if (_phase >= 1.0) _phase %= 1.0;
            }
        }
        Send(f, _s);
    }
}

public sealed class DecorrelateFilter : AudioFilter
{
    /// <summary>The coefficients of one all-pass stage and its delay in samples.</summary>
    private readonly struct AllPass
    {
        public readonly int Length;
        public readonly double B0, B1, A1;

        public AllPass(int fs, double delay)
        {
            int n = (int)Math.Round(delay * fs, MidpointRounding.AwayFromZero);
            double lf = -60.0 / (0.1 * fs) * n, hf = -60.0 / (0.008 * fs) * n, t = Math.Tan(2.0 * Math.PI * 1100.0 / fs / 2.0);
            double ghf = CMath.Exp10(hf / 20.0), gd = CMath.Exp10((lf - hf) / 20.0), sgd = Math.Sqrt(gd), a0 = t + sgd;
            Length = n + 1;
            A1 = (t - sgd) / a0;
            B0 = (gd * t - sgd) / a0 * ghf;
            B1 = (gd * t + sgd) / a0 * ghf;
        }
    }

    /// <summary>
    /// The stages of one channel. All products but the one with the previous output are vectorised, a block at a time; what is left is one
    /// serial recurrence per stage. Four stages run together, each a block behind the one before, so that their recurrences overlap.
    /// </summary>
    private sealed class Cascade
    {
        private const int Lanes = 4, Block = 32, Chunk = 1024;
        private readonly AllPass[] _stages;
        /// <summary>The input of every stage and the output of the last one: _history old samples, then those of the current chunk.</summary>
        private readonly double[][] _signals;
        private readonly double[] _scratch = new double[Lanes * 4 * Block];
        private readonly int _history, _block;

        public Cascade(AllPass[] stages)
        {
            _stages = stages;
            (_history, _block) = (1, Block);
            foreach (var s in stages) (_history, _block) = (Math.Max(_history, s.Length), Math.Min(_block, s.Length - 1));
            _signals = new double[stages.Length + 1][];
            for (int i = 0; i < _signals.Length; i++) _signals[i] = new double[_history + Chunk];
        }

        public void Run(Span<double> d)
        {
            for (; !d.IsEmpty; d = d[Math.Min(d.Length, Chunk)..])
            {
                int n = Math.Min(d.Length, Chunk);
                d[..n].CopyTo(_signals[0].AsSpan(_history));
                if (_block > 0) for (int s = 0; s < _stages.Length; s += Lanes) RunStages(s, Math.Min(Lanes, _stages.Length - s), n);
                else for (int s = 0; s < _stages.Length; s++) RunSlow(s, n);
                _signals[^1].AsSpan(_history, n).CopyTo(d);
                foreach (var x in _signals) x.AsSpan(n, _history).CopyTo(x);
            }
        }

        /// <summary>A stage without delay reads its previous values in place of the oldest ones but one.</summary>
        private void RunSlow(int stage, int n)
        {
            var s = _stages[stage];
            double[] x = _signals[stage], y = _signals[stage + 1];
            for (int i = _history, e = _history + n; i < e; i++)
            {
                int o = i - s.Length, o1 = Math.Min(o + 1, i - 1);
                y[i] = s.B1 * x[i] + s.B0 * x[i - 1] + s.A1 * x[o1] + x[o] - s.A1 * y[i - 1] - s.B0 * y[o1] - s.B1 * y[o];
            }
        }

        private void RunStages(int first, int count, int n)
        {
            int blocks = (n + _block - 1) / _block;
            var t = _scratch.AsSpan();
            t.Clear();
            Span<double> a1 = stackalloc double[Lanes], last = stackalloc double[Lanes];
            a1.Clear();
            for (int i = 0; i < count; i++) a1[i] = _stages[first + i].A1;
            for (int slot = 0; slot < blocks + count - 1; slot++)
            {
                last.Clear();
                for (int i = 0; i < count; i++)
                {
                    int k = slot - i;
                    if ((uint)k >= (uint)blocks) continue;
                    int at = _history + k * _block, len = Math.Min(_block, n - k * _block);
                    Prepare(_stages[first + i], _signals[first + i], _signals[first + i + 1], at, len, t.Slice(i * 4 * Block, 4 * Block));
                    last[i] = _signals[first + i + 1][at - 1];
                }
                Recur(t, a1, last, _block);
                for (int i = 0; i < count; i++)
                {
                    int k = slot - i;
                    if ((uint)k >= (uint)blocks) continue;
                    t.Slice((i * 4 + 3) * Block, Math.Min(_block, n - k * _block)).CopyTo(_signals[first + i + 1].AsSpan(_history + k * _block));
                }
            }
        }

        /// <summary>The input part of the sum and the two products with the oldest outputs, for one block.</summary>
        private static void Prepare(in AllPass s, double[] x, double[] y, int at, int n, Span<double> t)
        {
            ReadOnlySpan<double> x0 = x.AsSpan(at, n), x1 = x.AsSpan(at - 1, n), xo1 = x.AsSpan(at - s.Length + 1, n), xo = x.AsSpan(at - s.Length, n);
            ReadOnlySpan<double> yo1 = y.AsSpan(at - s.Length + 1, n), yo = y.AsSpan(at - s.Length, n);
            Span<double> p = t[..n], q0 = t.Slice(Block, n), q1 = t.Slice(2 * Block, n);
            Vector256<double> b0 = Vector256.Create(s.B0), b1 = Vector256.Create(s.B1), a1 = Vector256.Create(s.A1);
            int i = 0;
            for (; i <= n - 4; i += 4)
            {
                var v = b1 * Vector256.Create(x0.Slice(i, 4)) + b0 * Vector256.Create(x1.Slice(i, 4));
                (v + a1 * Vector256.Create(xo1.Slice(i, 4)) + Vector256.Create(xo.Slice(i, 4))).CopyTo(p.Slice(i, 4));
                (b0 * Vector256.Create(yo1.Slice(i, 4))).CopyTo(q0.Slice(i, 4));
                (b1 * Vector256.Create(yo.Slice(i, 4))).CopyTo(q1.Slice(i, 4));
            }
            for (; i < n; i++)
            {
                p[i] = s.B1 * x0[i] + s.B0 * x1[i] + s.A1 * xo1[i] + xo[i];
                q0[i] = s.B0 * yo1[i];
                q1[i] = s.B1 * yo[i];
            }
        }

        private static void Recur(Span<double> t, ReadOnlySpan<double> a1, ReadOnlySpan<double> last, int n)
        {
            t = t[..(Lanes * 4 * Block)];
            double a = a1[0], b = a1[1], c = a1[2], d = a1[3], ya = last[0], yb = last[1], yc = last[2], yd = last[3];
            for (int i = 0; i < n && i < Block; i++)
            {
                t[i + 3 * Block] = ya = t[i] - a * ya - t[i + Block] - t[i + 2 * Block];
                t[i + 7 * Block] = yb = t[i + 4 * Block] - b * yb - t[i + 5 * Block] - t[i + 6 * Block];
                t[i + 11 * Block] = yc = t[i + 8 * Block] - c * yc - t[i + 9 * Block] - t[i + 10 * Block];
                t[i + 15 * Block] = yd = t[i + 12 * Block] - d * yd - t[i + 13 * Block] - t[i + 14 * Block];
            }
        }
    }

    private Cascade[] _ap = [];
    private readonly Samples<double> _s = new();
    protected override bool GenericTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.DblP);

    protected internal override void ConfigureInput(Link l)
    {
        long seed = Options.L("seed");
        var r = new Lfg(seed == -1 ? (uint)Random.Shared.Next() : (uint)seed);
        _ap = new Cascade[l.Layout.Channels];
        for (int c = 0; c < _ap.Length; c++)
        {
            var stages = new AllPass[Options.I("stages")];
            for (int i = 0; i < stages.Length; i++) stages[i] = new(l.SampleRate, (double)r.Next() / 0xffffffff * 2.2917e-3 + 0.83333e-3);
            _ap[c] = new(stages);
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _s.Load(f);
        for (int c = 0; c < _ap.Length; c++) _ap[c].Run(_s.Span(c));
        Send(f, _s);
    }
}

public sealed class DenormFilter : AudioFilter
{
    private long _n;
    private readonly Samples<float> _f = new();
    private readonly Samples<double> _d = new();
    protected override bool GenericTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP, SampleFormat.DblP);

    protected override void OnFrame(int pad, Frame f)
    {
        const double ln10 = 2.30258509299404568402;
        double level = Math.Exp(Options.D("level") / 20.0 * ln10);
        long n = _n;
        _n += f.SampleCount;
        if (f.SampleFormat == SampleFormat.FltP) Run(_f, f, (float)level, n);
        else Run(_d, f, level, n);
    }

    private void Run<T>(Samples<T> s, Frame f, T dc, long start) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        int type = Options.I("type");
        s.Load(f);
        for (int c = 0; c < s.Planes; c++)
        {
            if (type == 0)
            {
                TensorPrimitives.Add(s.Span(c), dc, s.Span(c));
                continue;
            }
            long n = start;
            foreach (ref T v in s.Span(c))
            {
                v += type switch { 1 => (n & 1) != 0 ? -dc : dc, 2 => (n >> 8 & 1) != 0 ? -dc : dc, _ => (n & 255) != 0 ? dc * T.Zero : dc };
                n++;
            }
        }
        Send(f, s);
    }
}

public sealed class EmphasisFilter : AudioFilter
{
    private struct Biquad { public double A0, A1, A2, B1, B2; }
    private Biquad _r1, _brick;
    private bool _useBrick;
    private double[][] _w = [];
    private readonly Samples<double> _s = new();
    protected override bool GenericTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.DblP);

    private static void Run(in Biquad q, Span<double> d, Span<double> w, double levelIn, double levelOut)
    {
        var (a0, a1, a2, b1, b2, w1, w2) = (q.A0, q.A1, q.A2, q.B1, q.B2, w[0], w[1]);
        foreach (ref double v in d)
        {
            double n = v * levelIn, t = n - w1 * b1 - w2 * b2, o = t * a0 + w1 * a1 + w2 * a2;
            w2 = w1;
            w1 = t;
            v = o * levelOut;
        }
        (w[0], w[1]) = (w1, w2);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        double i = Options.D("level_in"), o = Options.D("level_out");
        _s.Load(f);
        for (int c = 0; c < _s.Planes; c++)
            if (_useBrick)
            {
                Run(_brick, _s.Span(c), _w[c].AsSpan(2), i, 1.0);
                Run(_r1, _s.Span(c), _w[c], 1.0, o);
            }
            else Run(_r1, _s.Span(c), _w[c], i, o);
        Send(f, _s);
    }

    private static double Gain(in Biquad c, double freq, double sr)
    {
        freq *= 2.0 * Math.PI / sr;
        double zr = Math.Cos(freq), zi = -Math.Sin(freq);
        return CMath.Hypot(c.A0 + c.A1 * zr + c.A2 * (zr * zr - zi * zi), c.A1 * zi + 2 * c.A2 * zr * zi) / CMath.Hypot(1 + c.B1 * zr + c.B2 * (zr * zr - zi * zi), c.B1 * zi + 2 * c.B2 * zr * zi);
    }

    protected internal override void ConfigureInput(Link l)
    {
        _w = new double[l.Layout.Channels][];
        for (int c = 0; c < _w.Length; c++) _w[c] = new double[4];
        OnOptionsChanged();
    }

    protected override void OnOptionsChanged()
    {
        double sr = In.SampleRate, i, j, k, t = 1.0 / sr;
        int type = Options.I("type");
        bool production = Options.I("mode") != 0;
        static double Tau(double tau) => 1.0 / (2.0 * Math.PI * tau);
        (i, j, k) = type switch
        {
            0 => (100.0, 500.0, 1590.0), 1 => (70.0, 500.0, 2500.0), 2 => (50.0, 353.0, 3180.0), 4 => (Tau(0.000050), Tau(0.000015), Tau(0.0000001)),
            5 => (Tau(0.000050), Tau(0.000050 / 20), Tau(0.000050 / 50)), 6 => (Tau(0.000075), Tau(0.000075 / 20), Tau(0.000075 / 50)), _ => (Tau(0.003180), Tau(0.000318), Tau(0.000075)),
        };
        i *= 2 * Math.PI;
        j *= 2 * Math.PI;
        k *= 2 * Math.PI;
        _useBrick = type < 7;
        if (!_useBrick)
        {
            double f = 1.0 / (2 * Math.PI * (type == 7 ? 0.000050 : 0.000075)), nyq = sr * 0.5, gain = Math.Sqrt(1.0 + nyq * nyq / (f * f)), cfreq = Math.Sqrt((gain - 1.0) * f * f);
            double q = Math.Pow(sr / (type == 8 ? 3269.0 : 4750.0) + 19.5, -0.25), a = Math.Sqrt(production ? gain : 1.0 / gain);
            double w0 = cfreq * 2 * Math.PI / sr, alpha = Math.Sin(w0) / (2 * q), cw = Math.Cos(w0), tmp = 2 * Math.Sqrt(a) * alpha, ib0 = 1 / (a + 1 - (a - 1) * cw + tmp);
            _r1.A0 = a * (a + 1 + (a - 1) * cw + tmp) * ib0;
            _r1.A1 = -2 * a * (a - 1 + (a + 1) * cw) * ib0;
            _r1.A2 = a * (a + 1 + (a - 1) * cw - tmp) * ib0;
            _r1.B1 = 2 * (a - 1 - (a + 1) * cw) * ib0;
            _r1.B2 = (a + 1 - (a - 1) * cw - tmp) * ib0;
        }
        else
        {
            Biquad c = default;
            if (!production)
            {
                double g = 1.0 / (4.0 + 2.0 * i * t + 2.0 * k * t + i * k * t * t);
                c.A0 = (2.0 * t + j * t * t) * g;
                c.A1 = 2.0 * j * t * t * g;
                c.A2 = (-2.0 * t + j * t * t) * g;
                c.B1 = (-8.0 + 2.0 * i * k * t * t) * g;
                c.B2 = (4.0 - 2.0 * i * t - 2.0 * k * t + i * k * t * t) * g;
            }
            else
            {
                double g = 1.0 / (2.0 * t + j * t * t);
                c.A0 = (4.0 + 2.0 * i * t + 2.0 * k * t + i * k * t * t) * g;
                c.A1 = (-8.0 + 2.0 * i * k * t * t) * g;
                c.A2 = (4.0 - 2.0 * i * t - 2.0 * k * t + i * k * t * t) * g;
                c.B1 = 2.0 * j * t * t * g;
                c.B2 = (-2.0 * t + j * t * t) * g;
            }
            double gc = 1.0 / Gain(c, 1000.0, sr);
            _r1 = c with { A0 = c.A0 * gc, A1 = c.A1 * gc, A2 = c.A2 * gc };
        }
        double omega = 2.0 * Math.PI * CMath.FFMin(0.45 * sr, 21000.0) / sr, sn = Math.Sin(omega), cs = Math.Cos(omega), al = sn / (2 * 0.707), inv = 1.0 / (1.0 + al);
        _brick.A2 = _brick.A0 = 1.0 * inv * (1.0 - cs) * 0.5;
        _brick.A1 = _brick.A0 + _brick.A0;
        _brick.B1 = -2.0 * cs * inv;
        _brick.B2 = (1.0 - al) * inv;
    }
}

public sealed class ExciterFilter : AudioFilter
{
    [InlineArray(5)] private struct Five { private double _v; }
    [InlineArray(6)] private struct Pairs { private (double A, double B) _v; }
    private struct Channel { public double PrevMed, PrevOut; public Pairs W; }
    private double _kpa, _kpb, _ap, _srct, _knb, _kna, _an, _pwrq;
    private Five _hp, _lp;
    private Channel[] _ch = [];
    private readonly Samples<double> _s = new();

    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.Dbl);
    protected internal override void ConfigureInput(Link l)
    {
        _ch = new Channel[l.Layout.Channels];
        OnOptionsChanged();
    }

    private static double M(double x) => Math.Abs(x) > 0.00000001 ? x : 0.0;
    private static double D(double x) => Math.Abs(x) is > 0.00000001 and var a ? Math.Sqrt(a) : 0.0;

    protected override void OnOptionsChanged()
    {
        double rate = In.SampleRate, blend = Options.D("blend"), rdrive = 12.0 / Options.D("drive"), rbdr = rdrive / (10.5 - blend) * 780.0 / 33.0;
        _kpa = D(2.0 * (rdrive * rdrive) - 1.0) + 1.0;
        _kpb = (2.0 - _kpa) / 2.0;
        _ap = (rdrive * rdrive - _kpa + 1.0) / 2.0;
        double kc = _kpa / D(2.0 * D(2.0 * (rdrive * rdrive) - 1.0) - 2.0 * rdrive * rdrive), sq = kc * kc + 1.0;
        _srct = 0.1 * rate / (0.1 * rate + 1.0);
        _knb = -1.0 * rbdr / D(sq);
        _kna = 2.0 * kc * rbdr / D(sq);
        _an = rbdr * rbdr / sq;
        _pwrq = 2.0 / (2.0 * _knb + D(2.0 * _kna + 4.0 * _an - 1.0) + 1.0);
        Pass(ref _hp, 2 * Math.PI * Options.D("freq") / rate, 1);
        Pass(ref _lp, 2 * Math.PI * Options.D("ceil") / rate, -1);
    }

    private static void Pass(ref Five c, double w0, int sign)
    {
        double alpha = Math.Sin(w0) / (2.0 * 0.707), cos = Math.Cos(w0), a0 = 1 + alpha, a1 = -2 * cos, a2 = 1 - alpha, b0 = (1 + sign * cos) / 2, b1 = sign > 0 ? -(1 + cos) : 1 - cos;
        c[0] = -a1 / a0;
        c[1] = -a2 / a0;
        c[2] = b0 / a0;
        c[3] = b1 / a0;
        c[4] = b0 / a0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Process(double x, in Five c, ref (double A, double B) w)
    {
        double o = c[2] * x + w.A;
        w.A = c[3] * x + w.B + c[0] * o;
        w.B = c[4] * x + c[1] * o;
        return o;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        double levelIn = Options.D("level_in"), levelOut = Options.D("level_out"), amount = Options.D("amount"), listen = 1.0 - (Options.B("listen") ? 1 : 0);
        bool ceil = Options.D("ceil") >= 10000.0;
        int ch = _ch.Length;
        var d = _s.Load(f).Span(0);
        for (; d.Length >= ch; d = d[ch..])
            for (int c = 0; c < ch; c++)
            {
                ref var p = ref _ch[c];
                double v = Process(Process(d[c] * levelIn, in _hp, ref p.W[0]), in _hp, ref p.W[1]);
                double med = v >= 0.0 ? (D(_ap + v * (_kpa - v)) + _kpb) * _pwrq : (D(_an - v * (_kna + v)) + _knb) * _pwrq * -1.0;
                v = _srct * (med - p.PrevMed + p.PrevOut);
                p.PrevMed = M(med);
                p.PrevOut = M(v);
                v = Process(Process(v, in _hp, ref p.W[2]), in _hp, ref p.W[3]);
                if (ceil) v = Process(Process(v, in _lp, ref p.W[4]), in _lp, ref p.W[5]);
                v = v * amount + listen * d[c];
                if (Enabled) d[c] = v * levelOut;
            }
        Send(f, _s);
    }
}

public sealed class PulsatorFilter : AudioFilter
{
    private double _phaseL, _phaseR, _freq;
    private readonly Samples<double> _s = new();

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.Dbl);
        SetLayouts(ChannelLayout.Stereo);
    }

    protected internal override void ConfigureInput(Link l) =>
        _freq = Options.I("timing") switch { 0 => Options.D("bpm") / 60, 1 => 1 / (Options.I("ms") / 1000.0), _ => Options.D("hz") };

    private static double Value(double phase, double width, double offset, int mode, double amount)
    {
        double p = CMath.FFMin(100, phase / width + offset);
        if (p > 1) p %= 1.0;
        return amount * mode switch
        {
            0 => Math.Sin(p * 2 * Math.PI),
            1 => p > 0.75 ? (p - 0.75) * 4 - 1 : p > 0.25 ? -4 * p + 2 : p * 4,
            2 => p < 0.5 ? -1 : 1,
            3 => p * 2 - 1,
            _ => 1 - p * 2,
        };
    }

    private double Advance(double phase)
    {
        phase = Math.Abs(phase + _freq / In.SampleRate);
        return phase >= 1 ? phase % 1 : phase;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        double levelIn = Options.D("level_in"), levelOut = Options.D("level_out"), amount = Options.D("amount"), width = CMath.FFMin(1.99, CMath.FFMax(0.01, Options.D("width")));
        double left = Options.D("offset_l"), right = Options.D("offset_r");
        int mode = Options.I("mode");
        var d = _s.Load(f).Span(0);
        for (; d.Length >= 2; d = d[2..])
        {
            double l = d[0] * levelIn, r = d[1] * levelIn;
            double pl = l * (Value(_phaseL, width, left, mode, amount) * 0.5 + amount / 2), pr = r * (Value(_phaseR, width, right, mode, amount) * 0.5 + amount / 2);
            d[0] = (pl + l * (1 - amount)) * levelOut;
            d[1] = (pr + r * (1 - amount)) * levelOut;
            (_phaseL, _phaseR) = (Advance(_phaseL), Advance(_phaseR));
        }
        Send(f, _s);
    }
}

public sealed class SoftClipFilter : AudioFilter
{
    private const int MaxOversample = 64;
    private readonly Clipper<float>?[] _f = new Clipper<float>?[MaxOversample];
    private readonly Clipper<double>?[] _d = new Clipper<double>?[MaxOversample];
    protected override bool GenericTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP, SampleFormat.DblP);

    protected internal override void ConfigureInput(Link l)
    {
        bool single = l.SampleFormat == SampleFormat.FltP;
        for (int over = 1; over <= MaxOversample; over++) // every factor has its own state, a command can switch between them
        {
            if (single) _f[over - 1] = new(l.Layout.Channels, l.SampleRate, over);
            else _d[over - 1] = new(l.Layout.Channels, l.SampleRate, over);
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int i = Options.I("oversample") - 1;
        if (_f[i] is { } a) { a.Run(Options, f); Send(f, a.S); }
        else { _d[i]!.Run(Options, f); Send(f, _d[i]!.S); }
    }

    private sealed class Clipper<T> where T : struct, IBinaryFloatingPointIeee754<T>
    {
        public readonly Samples<T> S = new();
        private readonly int _over;
        private readonly T _b0, _b1, _b2, _a1, _a2;
        private readonly T[] _w0, _w1;
        private T[] _tmp = [];

        public Clipper(int channels, int rate, int over)
        {
            _over = over;
            (_w0, _w1) = (new T[2 * channels], new T[2 * channels]);
            double w0 = 2 * Math.PI * (rate / 2) / ((double)rate * over), alpha = Math.Sin(w0) / (2 * 0.8), cos = Math.Cos(w0);
            double a0 = 1 + alpha, a1 = -2 * cos / a0, a2 = (1 - alpha) / a0, b0 = (1 - cos) / 2 / a0, b1 = (1 - cos) / a0, b2 = (1 - cos) / 2 / a0, factor = (1 + a1 + a2) / (b0 + b1 + b2);
            (_a1, _a2, _b0, _b1, _b2) = (FMath<T>.C(a1), FMath<T>.C(a2), FMath<T>.C(b0 * factor), FMath<T>.C(b1 * factor), FMath<T>.C(b2 * factor));
        }

        private void LowPass(Span<T> d, Span<T> w)
        {
            var (x, y) = (w[0], w[1]);
            foreach (ref T v in d)
            {
                T o = v * _b0 + x;
                x = _b1 * v + y - _a1 * o;
                y = _b2 * v - _a2 * o;
                v = o;
            }
            (w[0], w[1]) = (x, y);
        }

        public void Run(FilterOptions o, Frame f)
        {
            S.Load(f);
            T one = T.One, two = one + one, threshold = FMath<T>.C(o.D("threshold")), gain = FMath<T>.C(o.D("output") * FMath<T>.D(threshold)), factor = one / threshold, param = FMath<T>.C(o.D("param"));
            if (typeof(T) == typeof(float)) gain = FMath<T>.C((float)(o.D("output") * (float)o.D("threshold")));
            int type = o.I("type");
            T scale = _over > 1 ? T.CreateTruncating(_over) * T.CreateTruncating(0.5) : one;
            for (int c = 0; c < S.Planes; c++)
            {
                var s = S.Span(c);
                var d = s;
                if (_over > 1)
                {
                    int n = checked(s.Length * _over);
                    if (_tmp.Length < n) _tmp = new T[n];
                    d = _tmp.AsSpan(0, n);
                    d.Clear();
                    for (int i = 0; i < s.Length; i++) d[i * _over] = s[i];
                    LowPass(d, _w0.AsSpan(2 * c));
                }
                Shape(d, type, factor, param);
                foreach (ref T v in d) v *= gain;
                if (_over == 1) continue;
                LowPass(d, _w1.AsSpan(2 * c));
                for (int i = 0; i < s.Length; i++) s[i] = d[i * _over] * scale;
            }
        }

        private static T Sign(T v) => v > T.Zero ? T.One : -T.One;

        private static void Shape(Span<T> d, int type, T factor, T param)
        {
            T one = T.One, two = one + one;
            switch (type)
            {
                case -1: foreach (ref T v in d) v = FMath<T>.Clip(v * factor, -one, one); break;
                case 0: foreach (ref T v in d) v = T.Tanh(v * factor * param); break;
                case 1: foreach (ref T v in d) v = FMath<T>.C(2.0 / Math.PI * FMath<T>.D(T.Atan(v * factor * param))); break;
                case 2:
                    T c3 = T.CreateTruncating(0.1481), lim = T.CreateTruncating(1.5);
                    foreach (ref T v in d) v = v * factor is var x && T.Abs(x) >= lim ? Sign(x) : x - c3 * T.Pow(x, T.CreateTruncating(3));
                    break;
                case 3: foreach (ref T v in d) v = FMath<T>.C(FMath<T>.D(two / (one + T.Exp(-two * v * factor))) - 1.0); break;
                case 4: foreach (ref T v in d) v = v * factor is var x ? x / T.Sqrt(param + x * x) : x; break;
                case 5:
                    T c5 = T.CreateTruncating(0.08192), lim5 = T.CreateTruncating(1.25);
                    foreach (ref T v in d) v = v * factor is var x && T.Abs(x) >= lim5 ? Sign(x) : x - c5 * T.Pow(x, T.CreateTruncating(5));
                    break;
                case 6: foreach (ref T v in d) v = v * factor is var x && Math.Abs(FMath<T>.D(x)) >= Math.PI / 2 ? Sign(x) : T.Sin(x); break;
                default:
                    foreach (ref T v in d) v = typeof(T) == typeof(float) ? T.CreateTruncating(CMath.Erf(float.CreateTruncating(v * factor))) : T.CreateTruncating(CMath.Erf(double.CreateTruncating(v * factor)));
                    break;
            }
        }
    }
}

public sealed class EarwaxFilter : AudioFilter
{
    private const int Taps = 32;
    private static readonly short[][] s_filter =
    [
        [4, 4, -1, 3, -2, -5, 9, 6, -4, -5, -2, -7, 6, 30, 12, -11, -3, -20, 2, 1, -14, 15, 6, 15, -14, -7, -4, 6, 6, 0, 0, 4],
        [-6, -11, -5, 3, 5, 0, 1, 3, -1, -3, -5, 1, -7, -29, -3, 4, 7, 23, 0, -6, -5, -18, 7, -10, 22, -2, 9, -12, -6, -11, -5, 0],
    ];
    // the last 32 samples followed by the new ones
    private readonly short[][] _taps = [new short[Taps], new short[Taps]];
    private readonly short[][] _tmp = [[], [], [], []];
    private readonly Samples<short> _s = new();

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.S16P);
        SetLayouts(ChannelLayout.Stereo);
        SetSampleRates(44100);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _s.Load(f);
        int n = _s.Length;
        for (int c = 0; c < 2; c++)
        {
            if (_taps[c].Length < n + Taps) Array.Resize(ref _taps[c], n + Taps);
            _s.Span(c).CopyTo(_taps[c].AsSpan(Taps));
            for (int k = 0; k < 2; k++)
            {
                ref var t = ref _tmp[2 * c + k];
                if (t.Length < n) t = new short[n];
                Convolve(_taps[c].AsSpan(0, n + Taps), s_filter[k], t.AsSpan(0, n));
            }
            _taps[c].AsSpan(n, Taps).CopyTo(_taps[c]);
        }
        Mix(_tmp[1], _tmp[2], _s.Span(0));
        Mix(_tmp[0], _tmp[3], _s.Span(1));
        Send(f, _s);
    }

    private static void Mix(ReadOnlySpan<short> a, ReadOnlySpan<short> b, Span<short> d)
    {
        a = a[..d.Length];
        b = b[..d.Length];
        for (int i = 0; i < d.Length; i++) d[i] = MathUtil.ClipInt16(a[i] + b[i]);
    }

    private static void Convolve(ReadOnlySpan<short> s, ReadOnlySpan<short> filter, Span<short> d)
    {
        for (int i = 0; i < d.Length; i++) d[i] = MathUtil.ClipInt16(Dot(s.Slice(i, Taps), filter) >> 7);
    }

    private static int Dot(ReadOnlySpan<short> s, ReadOnlySpan<short> f)
    {
        s = s[..Taps];
        f = f[..Taps];
        return Vector256.Sum(MultiplyAdd(Vector256.Create(s), Vector256.Create(f)) + MultiplyAdd(Vector256.Create(s[16..]), Vector256.Create(f[16..])));
    }

    private static Vector256<int> MultiplyAdd(Vector256<short> x, Vector256<short> y)
    {
        if (Avx2.IsSupported) return Avx2.MultiplyAddAdjacent(x, y);
        return Vector256.WidenLower(x) * Vector256.WidenLower(y) + Vector256.WidenUpper(x) * Vector256.WidenUpper(y);
    }
}
