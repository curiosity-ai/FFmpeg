// Port of libavfilter/af_acrossover.c, af_atilt.c and af_aderivative.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Numerics.Tensors;
using System.Text;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class CrossoverFilter : AudioFilter
{
    private const int MaxSplits = 16;

    /// <summary>The coefficients b0, b1, b2, -a1, -a2.</summary>
    private readonly record struct Biquad(double B0, double B1, double B2, double A1, double A2);

    private readonly float[] _splits = new float[MaxSplits], _gains = new float[MaxSplits + 1];
    private int _nbSplits, _filters, _allPasses;
    private bool _firstOrder;
    private float _level;
    private Biquad[][] _lp = [], _hp = [], _ap = [];
    private Array? _states;
    private readonly Samples<float> _fin = new();
    private readonly Samples<double> _din = new();
    private Array? _bands;

    protected internal override void Init()
    {
        var items = Options.Str("split").Split([' ', '|'], StringSplitOptions.RemoveEmptyEntries);
        for (_nbSplits = 0; _nbSplits < MaxSplits && _nbSplits < items.Length; _nbSplits++)
        {
            float f = (float)CScan.Strtod(Encoding.UTF8.GetBytes(items[_nbSplits]), out int n);
            if (n == 0) throw SharpFFException.InvalidArgument($"Invalid syntax for frequency[{_nbSplits}].");
            if (!float.IsFinite(f) || f <= 0) throw SharpFFException.InvalidArgument($"Frequency {f} must be a positive finite number.");
            if (_nbSplits > 0 && f <= _splits[_nbSplits - 1]) throw SharpFFException.InvalidArgument($"Frequency {f} must be in increasing order.");
            _splits[_nbSplits] = f;
        }
        Array.Fill(_gains, 1f);
        items = Options.Str("gain").Split([' ', '|'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < _gains.Length && i < items.Length; i++)
        {
            float g = (float)CScan.Strtod(Encoding.UTF8.GetBytes(items[i]), out int end);
            if (end == 0) throw SharpFFException.InvalidArgument($"Invalid syntax for gain[{i}].");
            _gains[i] = items[i].AsSpan(end).StartsWith("dB") ? MathF.Exp((float)(g * 2.30258509299404568402 / 20f)) : g;
            if (!float.IsFinite(_gains[i])) throw SharpFFException.InvalidArgument($"Gain {_gains[i]} must be finite.");
        }
        OutputTypes = new MediaType[_nbSplits + 1];
        Array.Fill(OutputTypes, MediaType.Audio);
    }

    protected internal override void QueryFormats()
    {
        switch (Options.I("precision"))
        {
            case 1: SetSampleFormats(SampleFormat.FltP); break;
            case 2: SetSampleFormats(SampleFormat.DblP); break;
            default: SetSampleFormats(SampleFormat.FltP, SampleFormat.DblP); break;
        }
    }

    private static Biquad Design(int type, double fc, double q, double sr)
    {
        double w = 2.0 * Math.PI * fc / sr, cs = Math.Cos(w), alpha = Math.Sin(w) / (2.0 * q);
        double a0 = 1.0 + alpha, a1 = -2.0 * cs, a2 = 1.0 - alpha;
        var (b0, b1, b2) = type switch
        {
            0 => ((1.0 - cs) / 2.0, 1.0 - cs, (1.0 - cs) / 2.0),
            1 => ((1.0 + cs) / 2.0, -1.0 - cs, (1.0 + cs) / 2.0),
            _ => (a2, a1, a0),
        };
        return new(b0 / a0, b1 / a0, b2 / a0, -a1 / a0, -a2 / a0);
    }

    protected internal override void ConfigureInput(Link link)
    {
        int order = (Options.I("order") + 1) * 2, sr = link.SampleRate, first = (order / 2) & 1;
        _level = Options.F("level");
        _filters = order / 2;
        _firstOrder = first != 0;
        _allPasses = _filters / 2 + first;
        Span<double> q = stackalloc double[16];
        double n = order / 2.0;
        for (int i = 0; i < n / 2; i++) q[i] = 1.0 / (-2.0 * Math.Cos(Math.PI * (2.0 * (i + 1) + n - 1.0) / (2.0 * n)));
        (_lp, _hp, _ap) = (new Biquad[_nbSplits][], new Biquad[_nbSplits][], new Biquad[_nbSplits][]);
        for (int b = 0; b < _nbSplits; b++)
        {
            double fc = _splits[b];
            (_lp[b], _hp[b], _ap[b]) = (new Biquad[_filters], new Biquad[_filters], new Biquad[_allPasses]);
            if (_firstOrder)
            {
                _lp[b][0] = Design(0, fc, 0.5, sr);
                _hp[b][0] = Design(1, fc, 0.5, sr);
                double a = Math.Exp(-(2.0 * Math.PI * fc / sr));
                _ap[b][0] = new(-a, 1, 0, a, 0);
            }
            for (int i = first; i < _filters; i++)
            {
                double v = q[_filters / 2 - ((i + first) / 2 - first) - 1];
                _lp[b][i] = Design(0, fc, v, sr);
                _hp[b][i] = Design(1, fc, v, sr);
            }
            for (int i = first; i < _allPasses; i++) _ap[b][i] = Design(2, fc, q[_filters / 2 - ((i * 2 + first) / 2 - first) - 1], sr);
        }
    }

    private static void Run<T>(in Biquad c, ref (T Z1, T Z2) state, ReadOnlySpan<T> s, Span<T> d) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        T b0 = FMath<T>.C(c.B0), b1 = FMath<T>.C(c.B1), b2 = FMath<T>.C(c.B2), a1 = FMath<T>.C(c.A1), a2 = FMath<T>.C(c.A2), z1 = state.Z1, z2 = state.Z2;
        s = s[..d.Length];
        for (int i = 0; i < d.Length; i++)
        {
            T x = s[i], y = x * b0 + z1;
            z1 = b1 * x + z2 + a1 * y;
            z2 = b2 * x + a2 * y;
            d[i] = y;
        }
        state = (z1, z2);
    }

    private void Process<T>(Samples<T> s) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        int outs = Outputs.Length, count = s.Length;
        if (_bands is not Samples<T>[] bands)
        {
            _bands = bands = new Samples<T>[outs];
            for (int i = 0; i < outs; i++) bands[i] = new();
            var st = new (T, T)[s.Planes][];
            for (int i = 0; i < st.Length; i++) st[i] = new (T, T)[outs * _filters * 2 + outs * outs * _allPasses];
            _states = st;
        }
        for (int i = 0; i < outs; i++) bands[i].Alloc(s.Planes, count);
        for (int c = 0; c < s.Planes; c++)
        {
            var st = (((T, T)[][])_states!)[c];
            TensorPrimitives.Multiply(s.Span(c), FMath<T>.C(_level), bands[0].Span(c));
            int k = 0;
            for (int b = 0; b < outs; b++)
            {
                var d = bands[b].Span(c);
                if (b + 1 < outs)
                {
                    var next = bands[b + 1].Span(c);
                    for (int f = 0; f < _filters; f++) Run<T>(_hp[b][f], ref st[k++], f == 0 ? d : next, next);
                    for (int f = 0; f < _filters; f++) Run<T>(_lp[b][f], ref st[k++], d, d);
                }
                for (int a = b + 1; a + 1 < outs; a++)
                    for (int f = 0; f < _allPasses; f++) Run<T>(_ap[a][f], ref st[k++], d, d);
            }
            for (int b = 0; b < outs; b++)
            {
                var d = bands[b].Span(c);
                TensorPrimitives.Multiply(d, FMath<T>.C(_gains[b] * ((b & 1) != 0 && _firstOrder ? -1f : 1f)), d);
            }
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        bool flt = f.SampleFormat == SampleFormat.FltP;
        if (flt) Process(_fin.Load(f));
        else Process(_din.Load(f));
        for (int i = 0; i < Outputs.Length; i++)
        {
            if (Outputs[i]!.Closed || Outputs[i]!.Eof) continue;
            var o = NewAudio(Outputs[i]!, f.SampleCount);
            o.Pts = f.Pts;
            if (flt) ((Samples<float>[])_bands!)[i].Save(o);
            else ((Samples<double>[])_bands!)[i].Save(o);
            Send(i, o);
        }
        Graph.Recycle(f);
    }
}

public sealed class TiltFilter : TypedFilter
{
    private readonly (double G, double A1, double B0, double B1)[] _c = new (double, double, double, double)[30];
    private int _order;

    protected override bool GenericTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP, SampleFormat.DblP);
    protected internal override void ConfigureInput(Link link) => Design();
    protected override void OnOptionsChanged() => Design();

    private void Design()
    {
        double f0 = Options.D("freq"), alpha = Options.D("slope"), sr = In.SampleRate, w0 = 2.0 * Math.PI * f0, f1 = f0 + Options.D("width"), t = 1.0 / sr;
        _order = Options.I("order");
        double r = Math.Pow(f1 / f0, 1.0 / (_order - 1.0));
        double Warp(double w) => w0 * Math.Tan(w * t * 0.5) / Math.Tan(w0 * t * 0.5);
        for (int i = 0; i < _order; i++)
        {
            double b0 = Warp(w0 * Math.Pow(r, -alpha + i)), a0 = Warp(w0 * Math.Pow(r, i)), c = 1.0 / Math.Tan(1.0 * 0.5 / sr), d = a0 + c;
            _c[i] = (a0 / b0, (a0 - c) / d, (b0 + 1.0 * c) / d, (b0 - 1.0 * c) / d);
        }
    }

    private protected override void Process<T>(Samples<T> s, int count)
    {
        var state = State<T>(60);
        T level = FMath<T>.C(Options.D("level"));
        for (int c = 0; c < s.Planes; c++)
        {
            var d = s.Span(c);
            for (int b = 0; b < _order; b++)
            {
                T g = FMath<T>.C(_c[b].G), a1 = FMath<T>.C(_c[b].A1), b0 = FMath<T>.C(_c[b].B0), b1 = FMath<T>.C(_c[b].B1), w0 = state[c][2 * b], w1 = state[c][2 * b + 1];
                if (b == 0) TensorPrimitives.Multiply(d, level, d);
                foreach (ref T v in d)
                {
                    T o = v * b0 + w0 * b1 - w1 * a1;
                    w0 = v;
                    w1 = o;
                    v = o * g;
                }
                (state[c][2 * b], state[c][2 * b + 1]) = (w0, w1);
            }
        }
    }
}

/// <summary>aderivative and aintegral.</summary>
public sealed class DerivativeFilter(bool integral) : AudioFilter
{
    private double[]? _prev;
    private readonly Samples<float> _f = new();
    private readonly Samples<double> _d = new();
    private readonly Samples<short> _s = new();
    private readonly Samples<int> _i = new();

    protected override bool InternalTimeline => true;

    protected internal override void QueryFormats()
    {
        if (integral) SetSampleFormats(SampleFormat.FltP, SampleFormat.DblP);
        else SetSampleFormats(SampleFormat.S16P, SampleFormat.FltP, SampleFormat.S32P, SampleFormat.DblP);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _prev ??= new double[Channels];
        if (!Enabled)
        {
            Array.Clear(_prev);
            Send(0, f);
            return;
        }
        switch (f.SampleFormat)
        {
            case SampleFormat.FltP:
                Float(_f.Load(f));
                Send(f, _f);
                break;
            case SampleFormat.DblP:
                Float(_d.Load(f));
                Send(f, _d);
                break;
            case SampleFormat.S16P:
                _s.Load(f);
                for (int c = 0; c < _prev.Length; c++)
                {
                    int p = (int)_prev[c];
                    foreach (ref short v in _s.Span(c))
                    {
                        int x = v;
                        v = (short)Math.Clamp(x - p, short.MinValue, short.MaxValue);
                        p = x;
                    }
                    _prev[c] = p;
                }
                Send(f, _s);
                break;
            default:
                _i.Load(f);
                for (int c = 0; c < _prev.Length; c++)
                {
                    long p = (long)_prev[c];
                    foreach (ref int v in _i.Span(c))
                    {
                        long x = v;
                        v = (int)Math.Clamp(x - p, int.MinValue, int.MaxValue);
                        p = x;
                    }
                    _prev[c] = p;
                }
                Send(f, _i);
                break;
        }
    }

    private void Float<T>(Samples<T> s) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        for (int c = 0; c < _prev!.Length; c++)
        {
            T p = FMath<T>.C(_prev[c]);
            if (integral)
                foreach (ref T v in s.Span(c)) p = v += p;
            else
                foreach (ref T v in s.Span(c))
                {
                    T x = v;
                    v = x - p;
                    p = x;
                }
            _prev[c] = FMath<T>.D(p);
        }
    }
}
