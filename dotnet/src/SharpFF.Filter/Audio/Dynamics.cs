// Port of libavfilter/af_sidechaincompress.c, af_agate.c, af_alimiter.c, af_compand.c, af_adynamicsmooth.c and hermite.h (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>Two inputs that are read in step: the main signal and a control signal.</summary>
public abstract class SidechainFilter : AudioFilter
{
    private readonly bool _side;
    private AudioFifo[] _fifo = [];
    private long _pts;
    private readonly Samples<double> _a = new(), _b = new();

    protected SidechainFilter(bool side) : base(side ? 2 : 1) => _side = side;

    /// <summary>Interleaved samples; dst may be src.</summary>
    private protected abstract void Process(double[] src, double[] dst, double[] control, int count, int controlChannels, bool side);

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.Dbl);
        if (_side) Inputs[1]!.In.Layouts = ValueSet<ChannelLayout>.All;
    }

    protected internal override void ConfigureOutput(Link o)
    {
        if (_side) _fifo = [new(SampleFormat.Dbl, Inputs[0]!.Layout.Channels), new(SampleFormat.Dbl, Inputs[1]!.Layout.Channels)];
        OnOptionsChanged();
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (!_side)
        {
            _a.Load(f);
            Process(_a[0], _a[0], _a[0], f.SampleCount, Channels, false);
            Send(f, _a);
            return;
        }
        if (Out.Eof) { Graph.Recycle(f); return; }
        _fifo[pad].Write(f);
        Graph.Recycle(f);
        int n = Math.Min(_fifo[0].Count, _fifo[1].Count);
        if (n == 0) return;
        Take(_fifo[0], _a, n, Inputs[0]!.Layout.Channels);
        Take(_fifo[1], _b, n, Inputs[1]!.Layout.Channels);
        Process(_a[0], _a[0], _b[0], n, Inputs[1]!.Layout.Channels, true);
        var o = NewAudio(Out, n);
        o.Pts = _pts;
        _pts += MathUtil.RescaleQ(n, new(1, Out.SampleRate), Out.TimeBase);
        _a.Save(o);
        Send(0, o);
    }

    private static void Take(AudioFifo q, Samples<double> s, int n, int channels)
    {
        s.Alloc(1, n * channels);
        Samples<double>.Read(q.Peek(0, n), s[0], 0, n * channels);
        q.Skip(n);
    }

    protected internal override bool Request()
    {
        if (!_side) return base.Request();
        if (Out.Eof) return false;
        bool any = false;
        for (int i = 0; i < 2 && !Out.Eof; i++) if (_fifo[i].Count == 0 && Inputs[i] is { Eof: false } l) any |= l.Src.Request();
        return any;
    }

    /// <summary>The level of the control signal at one instant.</summary>
    private protected static double Level(ReadOnlySpan<double> s, double gain, bool max, bool rms)
    {
        double v = Math.Abs(s[0] * gain);
        if (max) for (int c = 1; c < s.Length; c++) v = CMath.FFMax(Math.Abs(s[c] * gain), v);
        else
        {
            for (int c = 1; c < s.Length; c++) v += Math.Abs(s[c] * gain);
            v /= s.Length;
        }
        return rms ? v * v : v;
    }

    /// <summary>hermite_interpolation.</summary>
    private protected static double Hermite(double x, double x0, double x1, double p0, double p1, double m0, double m1)
    {
        double width = x1 - x0, t = (x - x0) / width;
        m0 *= width;
        m1 *= width;
        double t2 = t * t, t3 = t2 * t, ct2 = -3 * p0 - 2 * m0 + 3 * p1 - m1, ct3 = 2 * p0 + m0 - 2 * p1 + m1;
        return ct3 * t3 + ct2 * t2 + m0 * t + p0;
    }

    public override void Dispose() { foreach (var f in _fifo) f.Dispose(); }
}

public sealed class CompressorFilter(bool side) : SidechainFilter(side)
{
    private double _slope, _attack, _release, _thres, _linStart, _linStop, _adjStart, _adjStop, _start, _stop, _compStart, _compStop, _ratio, _knee;
    private bool _rms, _upward;

    protected override void OnOptionsChanged()
    {
        double threshold = Options.D("threshold"), sk = Math.Sqrt(_knee = Options.D("knee"));
        _ratio = Options.D("ratio");
        (_rms, _upward) = (Options.I("detection") != 0, Options.I("mode") != 0);
        _thres = Math.Log(threshold);
        _linStart = threshold / sk;
        _linStop = threshold * sk;
        _adjStart = _linStart * _linStart;
        _adjStop = _linStop * _linStop;
        _start = Math.Log(_linStart);
        _stop = Math.Log(_linStop);
        _compStart = (_start - _thres) / _ratio + _thres;
        _compStop = (_stop - _thres) / _ratio + _thres;
        _attack = Math.Min(1.0, 1.0 / (Options.D("attack") * Out.SampleRate / 4000.0));
        _release = Math.Min(1.0, 1.0 / (Options.D("release") * Out.SampleRate / 4000.0));
    }

    private double Gain(double linSlope)
    {
        double slope = Math.Log(linSlope);
        if (_rms) slope *= 0.5;
        double gain = (slope - _thres) / _ratio + _thres, delta = 1.0 / _ratio;
        if (_upward)
        {
            if (_knee > 1.0 && slope > _start) gain = Hermite(slope, _stop, _start, _stop, _compStart, 1.0, delta);
        }
        else if (_knee > 1.0 && slope < _stop) gain = Hermite(slope, _start, _stop, _start, _compStop, 1.0, delta);
        return Math.Exp(gain - slope);
    }

    private protected override void Process(double[] src, double[] dst, double[] control, int count, int cc, bool side)
    {
        double makeup = Options.D("makeup"), mix = Options.D("mix"), levelIn = Options.D("level_in"), levelSc = side ? Options.D("level_sc") : levelIn, slope = _slope;
        bool max = Options.I("link") == 1;
        double detector = _upward ? _rms ? _adjStop : _linStop : _rms ? _adjStart : _linStart;
        int ch = Channels;
        for (int i = 0; i < count; i++)
        {
            double v = Level(control.AsSpan(i * cc, cc), levelSc, max, _rms), gain = 1.0;
            slope += (v - slope) * (v > slope ? _attack : _release);
            if (slope > 0.0 && (_upward ? slope < detector : slope > detector)) gain = Gain(slope);
            var s = src.AsSpan(i * ch, ch);
            var d = dst.AsSpan(i * ch, ch);
            double g = gain * makeup * mix + (1.0 - mix);
            for (int c = 0; c < s.Length; c++) d[c] = s[c] * levelIn * g;
        }
        _slope = slope;
    }
}

public sealed class GateFilter(bool side) : SidechainFilter(side)
{
    private double _slope, _attack, _release, _thres, _linStart, _linStop, _start, _stop;
    private bool _set;

    protected override bool GenericTimeline => InputTypes.Length == 1;
    protected override bool InternalTimeline => InputTypes.Length == 2;

    /// <summary>agate_config_input; not repeated for commands.</summary>
    protected override void OnOptionsChanged()
    {
        if (_set) return;
        _set = true;
        double threshold = Options.D("threshold"), sk = Math.Sqrt(Options.D("knee"));
        if (Options.I("detection") != 0) threshold *= threshold;
        _attack = Math.Min(1.0, 1.0 / (Options.D("attack") * In.SampleRate / 4000.0));
        _release = Math.Min(1.0, 1.0 / (Options.D("release") * In.SampleRate / 4000.0));
        _linStop = threshold * sk;
        _linStart = threshold / sk;
        _thres = Math.Log(threshold);
        _start = Math.Log(_linStart);
        _stop = Math.Log(_linStop);
    }

    private double Gain(double linSlope, double ratio, double knee, double range, bool upward)
    {
        double slope = Math.Log(linSlope), gain = (slope - _thres) * ratio + _thres;
        if (upward)
        {
            if (knee > 1.0 && slope < _stop) gain = Hermite(slope, _stop, _start, (_stop - _thres) * ratio + _thres, _start, ratio, 1.0);
        }
        else if (knee > 1.0 && slope > _start) gain = Hermite(slope, _start, _stop, (_start - _thres) * ratio + _thres, _stop, ratio, 1.0);
        return CMath.FFMax(range, Math.Exp(gain - slope));
    }

    private protected override void Process(double[] src, double[] dst, double[] control, int count, int cc, bool side)
    {
        double makeup = Options.D("makeup"), levelIn = Options.D("level_in"), levelSc = side ? Options.D("level_sc") : levelIn, slope = _slope;
        double ratio = Options.D("ratio"), knee = Options.D("knee"), range = Options.D("range");
        bool max = Options.I("link") == 1, rms = Options.I("detection") != 0, upward = Options.I("mode") != 0;
        int ch = Channels;
        for (int i = 0; i < count; i++)
        {
            double v = Level(control.AsSpan(i * cc, cc), levelSc, max, rms), gain = 1.0;
            slope += (v - slope) * (v > slope ? _attack : _release);
            if (slope > 0.0 && (upward ? slope > _linStart : slope < _linStop)) gain = Gain(slope, ratio, knee, range, upward);
            double g = Enabled ? levelIn * gain * makeup : 1;
            var s = src.AsSpan(i * ch, ch);
            var d = dst.AsSpan(i * ch, ch);
            for (int c = 0; c < s.Length; c++) d[c] = s[c] * g;
        }
        _slope = slope;
    }
}

public sealed class LimiterFilter : AudioFilter
{
    private double _att = 1, _asc, _delta;
    private int _ascCount, _ascPos = -1, _size, _pos, _iter, _len, _inTrim, _outPad;
    private double[] _buffer = [], _nextDelta = [];
    private int[] _nextPos = [];
    private long _nextIn = FFConst.NoPts, _nextOut = FFConst.NoPts;
    private readonly Queue<(long Pts, int Samples)> _meta = new();
    private readonly Samples<double> _s = new();

    protected override bool GenericTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.Dbl);

    protected internal override void ConfigureInput(Link l)
    {
        int ch = l.Layout.Channels;
        long size = l.SampleRate * (long)ch / 10 + ch;
        if (size > Array.MaxLength / 8) throw SharpFFException.InvalidArgument("alimiter: too many samples");
        (_buffer, _nextDelta, _nextPos) = (new double[size], new double[size], new int[size]);
        Array.Fill(_nextPos, -1);
        _size = (int)(l.SampleRate * (Options.D("attack") / 1000.0) * ch);
        _size -= _size % ch;
        if (Options.B("latency")) _inTrim = _outPad = _size / ch - 1;
        if (_size <= 0) throw SharpFFException.InvalidArgument("Attack is too small.");
    }

    private double ReleaseDelta(double release, double ascCoeff, double limit, double patt, bool asc, bool auto)
    {
        double rdelta = (1.0 - patt) / (In.SampleRate * release);
        if (asc && auto && _ascCount > 0)
        {
            double a = limit / (ascCoeff * _asc) * _ascCount;
            if (a > patt) rdelta = Math.Min(rdelta, Math.Max((a - patt) / (In.SampleRate * release), rdelta / 10));
        }
        return rdelta;
    }

    private static double Peak(ReadOnlySpan<double> s)
    {
        double p = 0;
        foreach (double v in s) p = CMath.FFMax(p, Math.Abs(v));
        return p;
    }

    private void Process(double[] data, int count)
    {
        int ch = Channels, size = _size;
        double release = Options.D("release") / 1000.0, asc = Math.Pow(0.5, Options.D("asc_level") - 0.5) * 2 * -1, limit = Options.D("limit");
        bool auto = Options.B("asc");
        double level = Options.B("level") ? 1 / limit : 1, levelIn = Options.D("level_in"), levelOut = Options.D("level_out");
        var (buffer, nextPos, nextDelta) = (_buffer, _nextPos, _nextDelta);
        for (int n = 0; n < count; n++)
        {
            var s = data.AsSpan(n * ch, ch);
            var b = buffer.AsSpan(_pos, ch);
            double peak = 0;
            for (int c = 0; c < s.Length; c++)
            {
                double v = b[c] = s[c] * levelIn;
                peak = CMath.FFMax(peak, Math.Abs(v));
            }
            if (peak > limit)
            {
                if (auto)
                {
                    _asc += peak;
                    _ascCount++;
                }
                double patt = CMath.FFMin(limit / peak, 1.0), rdelta = ReleaseDelta(release, asc, limit, patt, false, auto), delta = (limit / peak - _att) / size * ch;
                if (delta < _delta)
                {
                    _delta = delta;
                    nextPos[0] = _pos;
                    nextPos[1] = -1;
                    nextDelta[0] = rdelta;
                    (_len, _iter) = (1, 0);
                }
                else
                {
                    bool found = false;
                    int i;
                    for (i = _iter; i < _iter + _len; i++)
                    {
                        int j = i % size;
                        double ppeak = nextPos[j] >= 0 ? Peak(buffer.AsSpan(nextPos[j], ch)) : 0;
                        double pdelta = (limit / peak - limit / ppeak) / (((size - nextPos[j] + _pos) % size) / ch);
                        if (pdelta < nextDelta[j])
                        {
                            nextDelta[j] = pdelta;
                            found = true;
                            break;
                        }
                    }
                    if (found)
                    {
                        _len = i - _iter + 1;
                        nextPos[(_iter + _len) % size] = _pos;
                        nextDelta[(_iter + _len) % size] = rdelta;
                        nextPos[(_iter + _len + 1) % size] = -1;
                        _len++;
                    }
                }
            }
            int next = _pos + ch >= size ? 0 : _pos + ch;
            var o = buffer.AsSpan(next, ch);
            peak = Peak(o);
            if (_pos == _ascPos) _ascPos = -1;
            if (auto && _ascPos == -1 && peak > limit)
            {
                _asc -= peak;
                _ascCount--;
            }
            _att += _delta;
            for (int c = 0; c < s.Length; c++) s[c] = o[c] * _att;
            if (next == nextPos[_iter])
            {
                if (auto)
                {
                    _delta = ReleaseDelta(release, asc, limit, _att, true, true);
                    if (_len > 1)
                    {
                        int p = nextPos[(_iter + 1) % size];
                        double ppeak = p >= 0 ? Peak(buffer.AsSpan(p, ch)) : 0, pdelta = (limit / ppeak - _att) / (((size + p - next) % size) / ch);
                        if (pdelta < _delta) _delta = pdelta;
                    }
                }
                else
                {
                    _delta = nextDelta[_iter];
                    _att = limit / peak;
                }
                _len--;
                nextPos[_iter] = -1;
                _iter = (_iter + 1) % size;
            }
            if (_att > 1.0)
            {
                (_att, _delta, _iter, _len) = (1.0, 0.0, 0, 0);
                nextPos[0] = -1;
            }
            if (_att <= 0.0)
            {
                _att = 0.0000000000001;
                _delta = (1.0 - _att) / (In.SampleRate * release);
            }
            if (_att != 1.0 && 1.0 - _att < 0.0000000000001) _att = 1.0;
            if (_delta != 0.0 && Math.Abs(_delta) < 0.00000000000001) _delta = 0.0;
            for (int c = 0; c < s.Length; c++) s[c] = CMath.Clip(s[c], -limit, limit) * level * levelOut;
            _pos = next;
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int n = f.SampleCount, ch = Channels;
        _s.Load(f);
        Process(_s[0], n);
        _meta.Enqueue((f.Pts, n));
        int skip = Math.Min(n, _inTrim);
        _inTrim -= skip;
        if (skip == n) { Graph.Recycle(f); return; }
        f = Writable(f);
        f.SampleCount = n - skip;
        Samples<double>.Write(_s[0], skip * ch, (n - skip) * ch, f.AudioData(0));
        var (pts, samples) = _meta.Dequeue();
        var rate = new Rational(1, f.SampleRate == 0 ? In.SampleRate : f.SampleRate);
        f.Pts = _nextOut != FFConst.NoPts && f.Pts != _nextOut && _nextIn != FFConst.NoPts && pts == _nextIn ? _nextOut : pts;
        _nextIn = unchecked(pts + MathUtil.RescaleQ(samples, In.TimeBase, rate));
        _nextOut = unchecked(f.Pts + MathUtil.RescaleQ(f.SampleCount, In.TimeBase, rate));
        Send(0, f);
    }

    protected override void OnEof(int pad, long pts)
    {
        while (_outPad > 0 && !Out.Closed)
        {
            var f = NewAudio(Out, Math.Min(1024, _outPad));
            f.AudioData(0).Clear();
            _outPad -= f.SampleCount;
            f.Pts = _nextIn;
            OnFrame(0, f);
        }
        base.OnEof(pad, pts);
    }
}

/// <summary>The curve of compand and mcompand: line and parabola segments in the logarithmic domain.</summary>
internal sealed class TransferFunction
{
    private struct Segment { public double X, Y, A, B; }

    private readonly Segment[] _seg;
    private readonly double _inMin, _outMin;

    public TransferFunction(string points, char[] separators, double curve, double radius, double gain)
    {
        int count = 1 + points.AsSpan().CountAny(separators), num;
        var items = points.Split(separators, StringSplitOptions.RemoveEmptyEntries);
        var seg = _seg = new Segment[(count + 4) * 2];
        for (int i = 0; i < count; i++)
        {
            int n = 0, m = 0;
            double x = i < items.Length ? Expr.Strtod(items[i], out n) : 0, y = 0;
            if (n > 0 && n < items[i].Length && items[i][n] == '/') y = Expr.Strtod(items[i].AsSpan(n + 1), out m);
            if (m == 0) throw SharpFFException.InvalidArgument("Invalid and/or missing input/output value.");
            if (i > 0 && seg[2 * i].X > x) throw SharpFFException.InvalidArgument("Transfer function input values must be increasing.");
            (seg[2 * (i + 1)].X, seg[2 * (i + 1)].Y) = (x, y - x);
        }
        num = count;
        if (seg[2 * num].X != 0) num++;
        (seg[0].X, seg[0].Y) = (seg[2].X - 2 * curve, seg[2].Y);
        num++;
        for (int i = 2; i < num; i++)
        {
            double g1 = (seg[2 * (i - 1)].Y - seg[2 * (i - 2)].Y) * (seg[2 * i].X - seg[2 * (i - 1)].X);
            double g2 = (seg[2 * i].Y - seg[2 * (i - 1)].Y) * (seg[2 * (i - 1)].X - seg[2 * (i - 2)].X);
            if (Math.Abs(g1 - g2) != 0) continue;
            num--;
            for (int j = --i; j < num; j++) seg[2 * j] = seg[2 * (j + 1)];
        }
        for (int i = 0; i < seg.Length; i += 2)
        {
            seg[i].Y += gain;
            seg[i].X *= 2.30258509299404568402 / 20;
            seg[i].Y *= 2.30258509299404568402 / 20;
        }
        for (int i = 4; i < seg.Length; i += 2)
        {
            ref var l4 = ref seg[i - 4];
            ref var l3 = ref seg[i - 3];
            ref var l2 = ref seg[i - 2];
            ref var l0 = ref seg[i];
            l4.A = 0;
            l4.B = (l2.Y - l4.Y) / (l2.X - l4.X);
            l2.A = 0;
            l2.B = (l0.Y - l2.Y) / (l0.X - l2.X);
            double theta = Math.Atan2(l2.Y - l4.Y, l2.X - l4.X), len = CMath.Hypot(l2.X - l4.X, l2.Y - l4.Y), r = CMath.FFMin(radius, len);
            l3.X = l2.X - r * Math.Cos(theta);
            l3.Y = l2.Y - r * Math.Sin(theta);
            theta = Math.Atan2(l0.Y - l2.Y, l0.X - l2.X);
            len = CMath.Hypot(l0.X - l2.X, l0.Y - l2.Y);
            r = CMath.FFMin(radius, len / 2);
            double x = l2.X + r * Math.Cos(theta), y = l2.Y + r * Math.Sin(theta), cx = (l3.X + l2.X + x) / 3, cy = (l3.Y + l2.Y + y) / 3;
            (l2.X, l2.Y) = (x, y);
            double in1 = cx - l3.X, out1 = cy - l3.Y, in2 = l2.X - l3.X, out2 = l2.Y - l3.Y;
            l3.A = (out2 / in2 - out1 / in1) / (in2 - in1);
            l3.B = out1 / in1 - l3.A * in1;
        }
        // the loop has gone one step past the end
        seg[^3].X = 0;
        seg[^3].Y = seg[^2].Y;
        _inMin = Math.Exp(seg[1].X);
        _outMin = Math.Exp(seg[1].Y);
    }

    /// <summary>With <paramref name="closed"/> the lowest level itself also gets the lowest gain.</summary>
    public double Gain(double v, bool closed = false)
    {
        if (closed ? v <= _inMin : v < _inMin) return _outMin;
        double l = Math.Log(v);
        var seg = _seg;
        int i;
        for (i = 1; i < seg.Length; i++) if (l <= seg[i].X) break;
        ref readonly var s = ref seg[i - 1];
        l -= s.X;
        return Math.Exp(s.Y + l * (s.A * l + s.B));
    }
}

public sealed class CompandFilter : AudioFilter
{
    private TransferFunction _curve = null!;
    private double[] _attack = [], _decay = [], _volume = [];
    private double[][] _delay = [];
    private int _count, _index;
    private long _pts = FFConst.NoPts;
    private readonly Samples<double> _s = new(), _o = new();

    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.DblP);

    private static string[] Items(string s) => s.Split([' ', '|'], StringSplitOptions.RemoveEmptyEntries);

    private int Count(string option) => 1 + Options.Str(option).Count(static c => c is ' ' or '|');

    private double[] Times(string option, int channels, out int parsed)
    {
        string s = Options.Str(option);
        int count = Math.Min(Count(option), channels);
        var items = Items(s);
        if (items.Length < count) throw SharpFFException.InvalidArgument($"compand: invalid {option}");
        var r = new double[channels];
        parsed = 0;
        for (int i = 0; i < count; i++)
        {
            double v = Expr.Strtod(items[i], out int n);
            if (n == 0) continue;
            r[i] = v;
            parsed++;
            if (v < 0) throw SharpFFException.InvalidArgument($"compand: negative {option}");
        }
        return r;
    }

    protected internal override void ConfigureOutput(Link o)
    {
        int ch = o.Layout.Channels, rate = o.SampleRate;
        double curve = Options.D("soft-knee"), radius = curve * 2.30258509299404568402 / 20.0;
        _attack = Times("attacks", ch, out int na);
        _decay = Times("decays", ch, out int nd);
        if (na != nd) throw SharpFFException.InvalidArgument($"Number of attacks {na} differs from number of decays {nd}.");
        if (Count("attacks") > ch || Count("decays") > ch) Warn("Number of attacks/decays bigger than number of channels. Ignoring rest of entries.");
        for (int i = nd; i < ch; i++) (_attack[i], _decay[i]) = nd > 0 ? (_attack[nd - 1], _decay[nd - 1]) : default;
        _curve = new(Options.Str("points"), [' ', '|'], curve, radius, Options.D("gain"));
        _volume = new double[ch];
        for (int i = 0; i < ch; i++)
        {
            _attack[i] = Coefficient(_attack[i], rate);
            _decay[i] = Coefficient(_decay[i], rate);
            _volume[i] = CMath.Exp10(Options.D("volume") / 20);
        }
        int delay = (int)(Options.D("delay") * rate);
        if (delay <= 0) return;
        _delay = new double[ch][];
        for (int i = 0; i < ch; i++) _delay[i] = new double[delay];
    }

    private static double Coefficient(double t, int rate) => t > 1.0 / rate ? 1.0 - Math.Exp(-1.0 / (rate * t)) : 1.0;

    private double Update(double volume, double v, int c)
    {
        double delta = v - volume;
        return volume + (delta > 0.0 ? delta * _attack[c] : delta * _decay[c]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int n = f.SampleCount;
        _s.Load(f);
        if (_delay.Length == 0)
        {
            for (int c = 0; c < _s.Planes; c++)
            {
                var d = _s.Span(c);
                double vol = _volume[c];
                for (int i = 0; i < d.Length; i++)
                {
                    vol = Update(vol, Math.Abs(d[i]), c);
                    d[i] *= _curve.Gain(vol);
                }
                _volume[c] = vol;
            }
            Send(f, _s);
            return;
        }
        if (_pts == FFConst.NoPts) _pts = f.Pts == FFConst.NoPts ? 0 : f.Pts;
        int size = _delay[0].Length, first = Math.Max(0, size - _count), count = 0, index = 0;
        _o.Alloc(_s.Planes, Math.Max(0, n - first));
        for (int c = 0; c < _s.Planes; c++)
        {
            var s = _s.Span(c);
            var (o, d) = (_o[c], _delay[c]);
            (count, index) = (_count, _index);
            double vol = _volume[c];
            for (int i = 0, k = 0; i < s.Length; i++)
            {
                double v = s[i];
                vol = Update(vol, Math.Abs(v), c);
                if (count >= size) o[k++] = d[index] * _curve.Gain(vol);
                else count++;
                d[index] = v;
                if (++index >= size) index = 0;
            }
            _volume[c] = vol;
        }
        (_count, _index) = (count, index);
        if (_o.Length > 0)
        {
            var r = NewAudio(Out, _o.Length);
            r.CopyProps(f);
            r.Pts = _pts;
            _pts += MathUtil.RescaleQ(_o.Length, new(1, In.SampleRate), In.TimeBase);
            _o.Save(r);
            Send(0, r);
        }
        Graph.Recycle(f);
    }

    protected override void OnEof(int pad, long pts)
    {
        while (_count > 0 && !Out.Closed)
        {
            int n = Math.Min(2048, _count), index = 0;
            _o.Alloc(_delay.Length, n);
            for (int c = 0; c < _delay.Length; c++)
            {
                index = _index;
                var o = _o.Span(c);
                var d = _delay[c];
                double g = _curve.Gain(_volume[c]);
                for (int i = 0; i < o.Length; i++)
                {
                    o[i] = d[index] * g;
                    if (++index >= d.Length) index = 0;
                }
            }
            _count -= n;
            _index = index;
            var f = NewAudio(Out, n);
            f.Pts = _pts;
            _pts += MathUtil.RescaleQ(n, new(1, Out.SampleRate), Out.TimeBase);
            _o.Save(f);
            Send(0, f);
        }
        base.OnEof(pad, pts);
    }
}

public sealed class DynamicSmoothFilter : AudioFilter
{
    private double[,] _state = new double[0, 3];
    private readonly Samples<double> _s = new();

    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.DblP);
    protected internal override void ConfigureInput(Link l) => _state = new double[l.Layout.Channels, 3];

    protected override void OnFrame(int pad, Frame f)
    {
        double sensitivity = Options.D("sensitivity"), wc = Options.D("basefreq") / In.SampleRate;
        _s.Load(f);
        for (int c = 0; c < _s.Planes; c++)
        {
            double low1 = _state[c, 0], low2 = _state[c, 1], inz = _state[c, 2];
            foreach (ref double v in _s.Span(c))
            {
                double low1z = low1, low2z = low2, bandz = low2z - low1z, wd = wc + sensitivity * Math.Abs(bandz);
                double g = FMin(1.0, wd * (5.9948827 + wd * (-11.969296 + wd * 15.959062)));
                low1 = low1z + g * (0.5 * (v + inz) - low1z);
                low2 = low2z + g * (0.5 * (low1 + low1z) - low2z);
                inz = v;
                if (Enabled) v = low2;
            }
            (_state[c, 0], _state[c, 1], _state[c, 2]) = (low1, low2, inz);
        }
        Send(f, _s);
    }

    /// <summary>fmin: a NaN counts as missing.</summary>
    private static double FMin(double a, double b) => a < b || double.IsNaN(b) ? a : b;
}
