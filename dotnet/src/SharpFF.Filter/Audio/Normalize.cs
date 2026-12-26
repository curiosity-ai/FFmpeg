// Port of libavfilter/af_speechnorm.c and af_dynaudnorm.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class SpeechNormFilter : ActivateAudioFilter
{
    private const int MaxItems = 882000;

    private struct Period
    {
        public int Size;
        public bool Done;
        public double Peak, Rms;
    }

    private sealed class Channel
    {
        public int State = -1, Start, End, Size;
        public Period[] Items = new Period[256]; // items that were never reached are zero, as in C
        public double Gain, Peak, Rms;

        public Period At(int i) => i < Items.Length ? Items[i] : default;
        public ref Period Ref(int i)
        {
            if (i >= Items.Length) Array.Resize(ref Items, Math.Min(MaxItems, Math.Max(i + 1, Items.Length * 2)));
            return ref Items[i];
        }

        /// <summary>get_pi_samples: what can be output without further input.</summary>
        public int Available()
        {
            int i = Start, sum = Size;
            if (!At(i).Done) return sum;
            while (i != End)
            {
                if (++i >= MaxItems) i = 0;
                if (!At(i).Done) break;
                sum += At(i).Size;
            }
            return sum;
        }
    }

    private Channel[] _ch = [];
    private readonly Queue<Frame> _queue = new();
    private readonly Samples<float> _f = new();
    private readonly Samples<double> _d = new();
    private double _prevGain = 1.0;
    private int _maxPeriod;
    private bool _eof;
    private long _pts;
    private ChannelChoice _choice;

    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP, SampleFormat.DblP);

    protected internal override void ConfigureInput(Link link)
    {
        _maxPeriod = link.SampleRate / 10;
        _ch = new Channel[link.Layout.Channels];
        for (int i = 0; i < _ch.Length; i++) _ch[i] = new() { Gain = Options.D("expansion") };
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        bool link = Options.B("link");
        if (!base.OnCommand(cmd, arg)) return false;
        _choice.Reset();
        if (link != Options.B("link")) _prevGain = 1.0;
        return true;
    }

    private double NextGain(double peak, bool bypass, double state, double rmsSum, int size)
    {
        double compression = 1.0 / Options.D("compression"), threshold = Options.D("threshold"), rms = Options.D("rms");
        bool raise = Options.B("invert") ? peak <= threshold : peak >= threshold;
        double expansion = CMath.FFMin(Options.D("expansion"), Options.D("peak") / peak);
        if (rms > double.BitIncrement(1.0) - 1.0) expansion = CMath.FFMin(expansion, rms / Math.Sqrt(rmsSum / size));
        if (bypass) return 1.0;
        return raise ? CMath.FFMin(expansion, state + Options.D("raise")) : CMath.FFMin(expansion, CMath.FFMax(compression, state - Options.D("fall")));
    }

    private void NextPeriod(Channel c, bool bypass)
    {
        if (c.Size != 0) return;
        var p = c.At(c.Start);
        (c.Size, c.Rms, c.Peak) = (p.Size, p.Rms, p.Peak);
        if (++c.Start >= MaxItems) c.Start = 0;
        c.Gain = NextGain(c.Peak, bypass, c.Gain, c.Rms, c.Size);
    }

    private double MinGain(Channel c, int max)
    {
        double state = c.Gain, min = CMath.FFMin(Options.D("expansion"), state);
        for (int size = c.Size, i = c.Start; size <= max && i != c.End;)
        {
            var p = c.At(i);
            state = NextGain(p.Peak, false, state, p.Rms, p.Size);
            min = CMath.FFMin(min, state);
            size += p.Size;
            if (++i >= MaxItems) i = 0;
        }
        return min;
    }

    private void Analyze<T>(Channel c, ReadOnlySpan<T> s) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        T minPeak = FMath<T>.C(1.0 / 32768.0);
        if (c.State < 0) c.State = s[0] >= T.Zero ? 1 : 0;
        for (int n = 0; n < s.Length;)
        {
            ref var p = ref c.Ref(c.End);
            int sign = s[n] >= T.Zero ? 1 : 0;
            if (c.State != sign || p.Size > _maxPeriod)
            {
                T peak = FMath<T>.C(p.Peak), sum = FMath<T>.C(p.Rms);
                int state = c.State;
                c.State = sign;
                if (peak >= minPeak || p.Size > _maxPeriod)
                {
                    p.Done = true;
                    if (++c.End >= MaxItems) c.End = 0;
                    p = ref c.Ref(c.End);
                    p = c.State != state ? new() { Peak = 2.2250738585072014e-308 } : new() { Peak = FMath<T>.D(peak), Rms = FMath<T>.D(sum) };
                }
            }
            T max = FMath<T>.C(p.Peak), rms = FMath<T>.C(p.Rms);
            int start = n;
            if (c.State != 0)
                for (; n < s.Length && s[n] >= T.Zero; n++)
                {
                    max = max > s[n] ? max : s[n];
                    rms += s[n] * s[n];
                }
            else
                for (; n < s.Length && s[n] < T.Zero; n++)
                {
                    max = max > -s[n] ? max : -s[n];
                    rms += s[n] * s[n];
                }
            if (n == start) n++; // a NaN, on which C would hang
            (p.Peak, p.Rms) = (FMath<T>.D(max), FMath<T>.D(rms));
            p.Size += n - start;
        }
    }

    private void Process<T>(Samples<T> s, int count) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        var bypass = _choice.Bypass(In.Layout, Options.Str("channels"));
        if (!Options.B("link"))
        {
            for (int ch = 0; ch < _ch.Length; ch++)
            {
                var c = _ch[ch];
                var d = s.Span(ch);
                for (int n = 0; n < count;)
                {
                    NextPeriod(c, bypass[ch]);
                    int size = Math.Min(count - n, c.Size);
                    T gain = FMath<T>.C(c.Gain);
                    c.Size -= size;
                    if (Enabled) foreach (ref T v in d.Slice(n, size)) v *= gain;
                    n += size;
                }
            }
            return;
        }
        for (int n = 0; n < count;)
        {
            int size = count - n;
            T gain = FMath<T>.C(Options.D("expansion"));
            for (int ch = 0; ch < _ch.Length; ch++)
            {
                NextPeriod(_ch[ch], bypass[ch]);
                size = Math.Min(size, _ch[ch].Size);
            }
            for (int ch = 0; ch < _ch.Length; ch++) if (!bypass[ch]) gain = FMath<T>.C(CMath.FFMin(FMath<T>.D(gain), MinGain(_ch[ch], size)));
            T min = FMath<T>.C(_prevGain), range = gain - min, length = T.CreateTruncating(size);
            for (int ch = 0; ch < _ch.Length; ch++)
            {
                _ch[ch].Size -= size;
                if (bypass[ch] || !Enabled) continue;
                var d = s.Span(ch).Slice(n, size);
                for (int i = 0; i < d.Length; i++) d[i] *= min + range * (T.CreateTruncating(i) / length);
            }
            _prevGain = FMath<T>.D(gain);
            n += size;
        }
    }

    private bool CanOutput()
    {
        if (_queue.Count == 0) return false;
        if (_eof) return true;
        int n = _queue.Peek().SampleCount;
        foreach (var c in _ch) if (c.Available() < n) return false;
        return true;
    }

    protected override bool Activate()
    {
        if (CanOutput())
        {
            var f = _queue.Dequeue();
            int n = f.SampleCount;
            _pts = f.Pts + Rescale(n, new(1, Out.SampleRate), Out.TimeBase);
            if (f.SampleFormat == SampleFormat.FltP)
            {
                Process(_f.Load(f), n);
                Send(f, _f);
            }
            else
            {
                Process(_d.Load(f), n);
                Send(f, _d);
            }
            return true;
        }
        while (TakeFrame(0) is { } f)
        {
            _queue.Enqueue(f);
            if (f.SampleCount == 0) continue;
            if (f.SampleFormat == SampleFormat.FltP)
            {
                _f.Load(f);
                for (int c = 0; c < _ch.Length; c++) Analyze<float>(_ch[c], _f.Span(c));
            }
            else
            {
                _d.Load(f);
                for (int c = 0; c < _ch.Length; c++) Analyze<double>(_ch[c], _d.Span(c));
            }
        }
        if (Ended(0)) _eof = true;
        if (!_eof) return CanOutput();
        if (_queue.Count > 0) return true;
        SendEof(0, _pts);
        return false;
    }
}

public sealed class DynAudNormFilter : ActivateAudioFilter
{
    private const int MaxFilter = 301;
    private const double Epsilon = 2.2204460492503131e-16;

    /// <summary>cqueue: a short queue that is read by index.</summary>
    private sealed class History
    {
        private readonly double[] _e = new double[MaxFilter * 4];
        public int Count;
        public double this[int i] => _e[i];
        public ReadOnlySpan<double> Span => _e.AsSpan(0, Count);
        public void Add(double v) => _e[Count++] = v;
        public double Pop()
        {
            double v = _e[0];
            _e.AsSpan(1, --Count).CopyTo(_e);
            return v;
        }

        public void Resize(int old, int size)
        {
            if (Count == 0) return;
            if (size > old)
            {
                int side = (size - old) / 2;
                _e.AsSpan(0, Count).CopyTo(_e.AsSpan(side));
                _e.AsSpan(0, side).Fill(_e[side]);
                Count += side;
            }
            else
                for (int n = (old - size + 1) / 2; n > 0 && Count > 0; n--) Pop();
        }
    }

    private readonly Queue<(Frame Frame, bool Enabled)> _queue = new();
    private readonly double[] _weights = new double[MaxFilter], _vars = new double[6];
    private readonly Samples<double> _s = new(), _window = new();
    private double[] _prev = [], _dc = [], _compress = [];
    private History[] _original = [], _minimum = [], _smoothed = [], _threshold = [];
    private int _frameLen, _advance, _size;
    private bool _eof;
    private long _pts, _sent;
    private Expr? _expr;
    private ChannelChoice _choice;

    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.DblP);

    private void ReadOptions()
    {
        _size = Options.I("gausssize") | 1;
        double sigma = (_size / 2.0 - 1.0) / 3.0 + 1.0 / 3.0, c1 = 1.0 / (sigma * Math.Sqrt(2.0 * Math.PI)), c2 = 2.0 * sigma * sigma, total = 0.0;
        for (int i = 0; i < _size; i++)
        {
            int x = i - _size / 2;
            total += _weights[i] = c1 * Math.Exp(-x * x / c2);
        }
        double adjust = 1.0 / total;
        for (int i = 0; i < _size; i++) _weights[i] *= adjust;
        string s = Options.Str("curve");
        _expr = s.Length > 0 ? Expr.Parse(s, ["ch", "sn", "nb_channels", "t", "sr", "p"]) : null;
    }

    private void SetFrameLength()
    {
        long n = CMath.LlRint(In.SampleRate * (Options.I("framelen") / 1000.0));
        if (n >= int.MaxValue / 2) throw SharpFFException.InvalidArgument("The frame is too long");
        n += n % 2;
        if (n != _frameLen)
        {
            _frameLen = (int)n;
            _window.Alloc(In.Layout.Channels, _frameLen * 2).Clear();
        }
        _advance = (int)Math.Max(1, CMath.LlRint(_frameLen * (1.0 - Options.D("overlap"))));
    }

    protected internal override void ConfigureInput(Link link)
    {
        int n = link.Layout.Channels;
        ReadOptions();
        SetFrameLength();
        (_prev, _dc, _compress) = (new double[n], new double[n], new double[n]);
        Array.Fill(_prev, 1.0);
        (_original, _minimum, _smoothed, _threshold) = (new History[n], new History[n], new History[n], new History[n]);
        for (int i = 0; i < n; i++) (_original[i], _minimum[i], _smoothed[i], _threshold[i]) = (new(), new(), new(), new());
        _vars[4] = link.SampleRate;
        _vars[2] = n;
    }

    protected override void OnOptionsChanged()
    {
        int old = _size;
        ReadOptions();
        _choice.Reset();
        if (old == _size) return;
        for (int c = 0; c < _original.Length; c++)
        {
            _original[c].Resize(old, _size);
            _minimum[c].Resize(old, _size);
            _threshold[c].Resize(old, _size);
        }
    }

    private static double Bound(double threshold, double v) => CMath.Erf(0.8862269254527580136490837416705725913987747280611935 * (v / threshold)) * threshold;

    private (double Gain, double Threshold) LocalGain(Samples<double> s, int channel)
    {
        int first = channel < 0 ? 0 : channel, end = channel < 0 ? s.Planes : channel + 1;
        double max = Epsilon;
        for (int c = first; c < end; c++) max = PeakLevel(s.Span(c), max);
        double maximum = Options.D("peak") / max, rmsGain = double.MaxValue, target = double.MaxValue;
        if (Options.D("targetrms") > Epsilon)
        {
            double sum = 0.0;
            for (int c = first; c < end; c++) foreach (double v in s.Span(c)) sum += v * v;
            sum /= s.Length * (end - first);
            rmsGain = Options.D("targetrms") / FMath<double>.Max(Math.Sqrt(sum), Epsilon);
        }
        if (_expr is not null)
        {
            _vars[0] = channel;
            _vars[5] = max;
            target = _expr.Eval(_vars) / max;
        }
        return (Bound(Options.D("maxgain"), FMath<double>.Min(target, FMath<double>.Min(maximum, rmsGain))), max > Options.D("threshold") ? 1.0 : 0.0);
    }

    private static double PeakLevel(ReadOnlySpan<double> s, double max)
    {
        if (Vector256.IsHardwareAccelerated && s.Length >= 4)
        {
            var m = Vector256.Create(max);
            for (; s.Length >= 4; s = s[4..]) m = Vector256.MaxNumber(m, Vector256.Abs(Vector256.Create(s)));
            max = FMath<double>.Max(FMath<double>.Max(m[0], m[1]), FMath<double>.Max(m[2], m[3]));
        }
        foreach (double v in s) max = FMath<double>.Max(max, Math.Abs(v));
        return max;
    }

    private void UpdateHistory(int c, (double Gain, double Threshold) gain)
    {
        History orig = _original[c], min = _minimum[c], thr = _threshold[c];
        bool alt = Options.B("altboundary");
        if (orig.Count == 0)
        {
            double initial = alt ? gain.Gain : FMath<double>.Min(1.0, gain.Gain);
            _prev[c] = initial;
            while (orig.Count < _size / 2)
            {
                orig.Add(initial);
                thr.Add(gain.Threshold);
            }
        }
        orig.Add(gain.Gain);
        while (orig.Count >= _size)
        {
            if (min.Count == 0)
            {
                double initial = alt ? orig[0] : 1.0;
                int input = _size / 2;
                while (min.Count < _size / 2)
                {
                    input++;
                    initial = FMath<double>.Min(initial, orig[input]);
                    min.Add(initial);
                }
            }
            double m = double.MaxValue;
            foreach (double v in orig.Span) m = FMath<double>.Min(m, v);
            min.Add(m);
            thr.Add(gain.Threshold);
            orig.Pop();
        }
        while (min.Count >= _size)
        {
            double result = 0.0, sum = 0.0;
            for (int i = 0; i < min.Count; i++)
            {
                double w = thr[i] * _weights[i];
                sum += w;
                result += w * min[i];
            }
            if (sum == 0.0) result = 1.0;
            _smoothed[c].Add(FMath<double>.Min(result, orig[0]));
            min.Pop();
            thr.Pop();
        }
    }

    private static double Update(double value, double old, double k) => k * value + (1.0 - k) * old;

    private void CorrectDc(Samples<double> s, bool[] bypass)
    {
        double diff = 1.0 / s.Length;
        bool first = _original[0].Count == 0;
        for (int c = 0; c < s.Planes; c++)
        {
            var d = s.Span(c);
            double average = 0.0;
            foreach (double v in d) average += v * diff;
            double prev = first ? average : _dc[c];
            double next = _dc[c] = first ? average : Update(average, _dc[c], 0.1);
            if (bypass[c]) continue;
            for (int i = 0; i < d.Length; i++)
            {
                double f0 = 1.0 - diff * (i + 1.0), f1 = 1.0 - f0;
                d[i] -= f0 * prev + f1 * next;
            }
        }
    }

    private static double CompressThreshold(double threshold)
    {
        if (!(threshold > Epsilon && threshold < 1.0 - Epsilon)) return threshold;
        double current = threshold;
        for (double step = 1.0; step > Epsilon; step /= 2.0)
            while (CMath.LlRint((current + step) * 9223372036854775808.0) > CMath.LlRint(current * 9223372036854775808.0) && Bound(current + step, 1.0) <= threshold) current += step;
        return current;
    }

    private void Compress(Samples<double> s, bool[] bypass)
    {
        bool first = _original[0].Count == 0, coupled = Options.B("coupling");
        double factor = Options.D("compress"), a = 0.0, b = 0.0, step = 1.0 / s.Length;
        for (int c = 0; c < s.Planes; c++)
        {
            if (!coupled || c == 0)
            {
                double variance = 0.0;
                for (int i = c; i < (coupled ? s.Planes : c + 1); i++) foreach (double v in s.Span(i)) variance += v * v;
                variance /= coupled ? s.Planes * s.Length - 1 : s.Length - 1;
                double current = FMath<double>.Min(1.0, factor * FMath<double>.Max(Math.Sqrt(variance), Epsilon));
                if (!coupled) current = CompressThreshold(current);
                double prev = first ? current : _compress[c];
                _compress[c] = first ? current : Update(current, _compress[c], 1.0 / 3.0);
                a = CompressThreshold(prev);
                b = CompressThreshold(_compress[c]);
            }
            if (bypass[c]) continue;
            var d = s.Span(c);
            for (int i = 0; i < d.Length; i++)
            {
                double f0 = 1.0 - step * (i + 1.0), f1 = 1.0 - f0;
                d[i] = Math.CopySign(Bound(f0 * a + f1 * b, Math.Abs(d[i])), d[i]);
            }
        }
    }

    /// <summary>analyze_frame; true when the samples were changed.</summary>
    private bool Analyze(Samples<double> s, bool[] bypass)
    {
        bool dc = Options.B("correctdc"), compress = Options.D("compress") > Epsilon;
        if (dc) CorrectDc(s, bypass);
        if (compress) Compress(s, bypass);
        var analyzed = s;
        if (_frameLen != _advance)
        {
            int offset = _frameLen - _advance;
            for (int c = 0; c < s.Planes; c++)
            {
                var w = _window.Span(c);
                w.Slice(_advance, offset).CopyTo(w);
                s.Span(c).CopyTo(w[offset..]);
                if (s.Length < _advance) w.Slice(offset + s.Length, _advance - s.Length).Clear();
            }
            analyzed = _window;
        }
        else
            for (int c = 0; c < s.Planes; c++) s.Span(c)[..Math.Min(_frameLen, s.Length)].CopyTo(_window.Span(c));
        _vars[1] = _sent;
        _vars[3] = _sent * 1.0 / Out.SampleRate;
        if (Options.B("coupling"))
        {
            var gain = LocalGain(analyzed, -1);
            for (int c = 0; c < s.Planes; c++) UpdateHistory(c, gain);
        }
        else
            for (int c = 0; c < s.Planes; c++) UpdateHistory(c, LocalGain(analyzed, c));
        return dc || compress;
    }

    private void Drain(bool[] bypass)
    {
        while ((_queue.Count >= _size || _eof && _queue.Count > 0) && _smoothed[0].Count > 0)
        {
            var (f, enabled) = _queue.Dequeue();
            _s.Load(f);
            double step = 1.0 / f.SampleCount;
            for (int c = 0; c < _s.Planes; c++)
            {
                double next = _smoothed[c].Pop(), prev = _prev[c];
                _prev[c] = next;
                if (enabled && !bypass[c]) Amplify(_s.Span(c), prev, next, step);
            }
            _pts = f.Pts + Rescale(f.SampleCount, new(1, Out.SampleRate), Out.TimeBase);
            _sent += f.SampleCount;
            Send(f, _s);
        }
    }

    private static void Amplify(Span<double> d, double prev, double next, double step)
    {
        for (int i = 0; i < d.Length; i++)
        {
            double f0 = 1.0 - step * (i + 1.0), f1 = 1.0 - f0;
            d[i] *= f0 * prev + f1 * next;
        }
    }

    protected override bool Activate()
    {
        SetFrameLength();
        var bypass = _choice.Bypass(In.Layout, Options.Str("channels"));
        bool any = false;
        if (!_eof)
        {
            if (TakeSamples(0, _advance) is { } f)
            {
                Drain(bypass);
                if (Analyze(_s.Load(f), bypass))
                {
                    var d = AudioUtil.Target(this, f, out bool same);
                    if (!same) Graph.Recycle(f);
                    _s.Save(d);
                    f = d;
                }
                _queue.Enqueue((f, Enabled));
                any = true;
            }
            if (QueuedSamples(0) >= _advance) return true;
        }
        if (!_eof && Ended(0)) _eof = true;
        if (!_eof) return any;
        if (_queue.Count == 0)
        {
            SendEof(0, _pts);
            return false;
        }
        while (_smoothed[0].Count == 0) for (int c = 0; c < _original.Length; c++) UpdateHistory(c, (_original[c][0], 1.0));
        Drain(bypass);
        // flush_buffer
        _s.Alloc(_original.Length, _advance);
        double peak = Options.D("peak"), rms = Options.D("targetrms"), level = Options.B("altboundary") ? Epsilon : rms > Epsilon ? FMath<double>.Min(peak, rms) : peak;
        for (int c = 0; c < _s.Planes; c++)
        {
            var d = _s.Span(c);
            d.Fill(level);
            if (Options.B("correctdc")) for (int i = 0; i < d.Length; i++) d[i] = d[i] * ((i & 1) == 1 ? -1 : 1) + _dc[c];
        }
        Analyze(_s, bypass);
        return true;
    }
}
