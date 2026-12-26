// Port of libavfilter/af_loudnorm.c (LGPL-2.1-or-later).
using System.Globalization;
using System.Numerics.Tensors;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>EBU R128 loudness normalisation with a true peak limiter.</summary>
public sealed class LoudNormFilter : Filter
{
    private enum FrameType { First, Inner, Final, Linear }
    private enum Limiter { Out, Attack, Sustain, Release }

    private double _targetI, _targetLra, _targetTp, _measuredI, _measuredLra, _measuredTp, _measuredThresh, _offset;
    private bool _linear, _dualMono;
    private int _print;
    private string? _statsFile;

    private double[] _buf = [], _limiter = [], _prevSample = [], _src = [], _dst = [];
    private readonly double[] _delta = new double[30], _weights = new double[21], _reduction = new double[2];
    private readonly long[] _pts = new long[30];
    private double _prevDelta;
    private int _bufIndex, _prevBufIndex, _index, _limiterIndex, _peakIndex, _envIndex, _envCount, _attack, _release, _prevSamples, _ch;
    private Limiter _state;
    private FrameType _type;
    private bool _aboveThreshold;
    private Ebur128? _in, _out;
    private SampleQueue _queue = null!;

    public LoudNormFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Audio]);

    protected internal override void Init()
    {
        _targetI = Options.Double("I", -70, -5);
        _targetLra = Options.Double("LRA", 1, 50);
        _targetTp = Options.Double("TP", -9, 0);
        _measuredI = Options.Double("measured_I", -99, 0);
        _measuredLra = Options.Double("measured_LRA", 0, 99);
        _measuredTp = Options.Double("measured_TP", -99, 99);
        _measuredThresh = Options.Double("measured_thresh", -99, 0);
        _offset = Options.Double("offset", -99, 99);
        _linear = Options.Bool("linear");
        _dualMono = Options.Bool("dual_mono");
        _print = Options.Int("print_format", 0, 2, ("none", 0), ("json", 1), ("summary", 2));
        _statsFile = Options.Get("stats_file");
        if (_statsFile is not null && _print == 0) throw SharpFFException.InvalidArgument("stats_file requested but print_format not specified");
        if (!_linear) return;
        double offset = _targetI - _measuredI, tp = _measuredTp + offset;
        if (_measuredTp != 99 && _measuredThresh != -70 && _measuredLra != 0 && _measuredI != 0 && tp <= _targetTp && _measuredLra <= _targetLra)
            (_type, _offset) = (FrameType.Linear, offset);
    }

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.Dbl);
        if (_type != FrameType.Linear) SetCommon(ValueSet<int>.Of(192000), static (l, s) => l.SampleRates ??= s);
    }

    private static int FrameSize(int rate, int ms)
    {
        int n = (int)Math.Round(rate * (ms / 1000.0), MidpointRounding.AwayFromZero);
        return n + n % 2;
    }

    protected internal override void ConfigureOutput(Link o)
    {
        int rate = In.SampleRate;
        _ch = In.Layout.Channels;
        (_in, _out) = (new(_ch, rate, _dualMono && _ch == 1), new(_ch, rate, _dualMono && _ch == 1));
        _buf = new double[FrameSize(rate, 3000) * _ch];
        _limiter = new double[FrameSize(rate, 210) * _ch];
        _prevSample = new double[_ch];
        double total = 0;
        const double sigma = 3.5;
        double c1 = 1.0 / (sigma * Math.Sqrt(2.0 * Math.PI)), c2 = 2.0 * Math.Pow(sigma, 2.0);
        for (int i = 0; i < 21; i++) total += _weights[i] = c1 * Math.Exp(-(Math.Pow(i - 10, 2.0) / c2));
        double adjust = 1.0 / total;
        for (int i = 0; i < 21; i++) _weights[i] *= adjust;
        _index = 1;
        _offset = Math.Pow(10.0, _offset / 20.0);
        _targetTp = Math.Pow(10.0, _targetTp / 20.0);
        _attack = FrameSize(rate, 10);
        _release = FrameSize(rate, 100);
        if (_release < 2) throw SharpFFException.InvalidArgument("loudnorm: sample rate too low");
        _queue = new(Graph, In);
    }

    private double Gaussian(int index)
    {
        double r = 0;
        index = index - 10 > 0 ? index - 10 : index + 20;
        for (int i = 0; i < 21; i++) r += _delta[index + i < 30 ? index + i : index + i - 30] * _weights[i];
        return r;
    }

    private void DetectPeak(int offset, int samples, out int peakDelta, out double peakValue)
    {
        (peakDelta, peakValue) = (-1, 0);
        int ch = _ch, size = _limiter.Length, index = _limiterIndex + offset * ch + 1920 * ch;
        ReadOnlySpan<double> buf = _limiter;
        var prev = _prevSample.AsSpan(0, ch);
        double ceiling = _targetTp;
        if (index >= size) index -= size;
        if (_type == FrameType.First) for (int c = 0; c < ch; c++) prev[c] = Math.Abs(buf[index + c - ch]);

        for (int n = 0; n < samples; n++)
        {
            // skip whole vectors that stay below the ceiling
            if (index + 4 <= size && n > 0)
            {
                int run = Quiet(buf[index..Math.Min(size, index + (samples - n) * ch)], ceiling) / ch;
                if (run > 0)
                {
                    n += run;
                    index += run * ch;
                    for (int c = 0; c < ch; c++) prev[c] = Math.Abs(buf[index - ch + c]);
                    if (index >= size) index -= size;
                    if (n >= samples) return;
                }
            }
            for (int c = 0; c < ch; c++)
            {
                double x = Math.Abs(buf[Wrap(index + c)]);
                if (x > ceiling && prev[c] <= x && n > 0 && Math.Abs(buf[Wrap(index + c + ch)]) <= x)
                {
                    bool detected = true;
                    for (int i = 2; i < 12 && detected; i++) detected = !(Math.Abs(buf[Wrap(index + c + i * ch)]) > x);
                    if (!detected) continue;
                    double max = 0;
                    for (c = 0; c < ch; c++)
                    {
                        if (c == 0 || Math.Abs(buf[index + c]) > max) max = Math.Abs(buf[index + c]);
                        prev[c] = Math.Abs(buf[Wrap(index + c)]);
                    }
                    (peakDelta, _peakIndex, peakValue) = (n, index, max);
                    return;
                }
                prev[c] = x;
            }
            index += ch;
            if (index >= size) index -= size;
        }

        int Wrap(int i) => i < size ? i : i - size;
    }

    /// <summary>Number of leading samples that are not above the ceiling, in steps of four.</summary>
    private static int Quiet(ReadOnlySpan<double> s, double ceiling)
    {
        var c = Vector256.Create(ceiling);
        int n = 0;
        for (; s.Length >= 4; s = s[4..], n += 4) if (Vector256.GreaterThanAny(Vector256.Abs(Vector256.Create(s)), c)) break;
        return n;
    }

    private void Scale(int samples, double gain)
    {
        for (int left = samples * _ch; left > 0;)
        {
            var s = _limiter.AsSpan(_envIndex, Math.Min(left, _limiter.Length - _envIndex));
            TensorPrimitives.Multiply(s, gain, s);
            left -= s.Length;
            Advance(s.Length);
        }
    }

    private void Advance(int n)
    {
        _envIndex += n;
        if (_envIndex >= _limiter.Length) _envIndex -= _limiter.Length;
    }

    private void TruePeakLimiter(Span<double> output, int samples)
    {
        int ch = _ch, size = _limiter.Length, index = _limiterIndex, done = 0;
        double ceiling = _targetTp;
        var buf = _limiter;
        if (_type == FrameType.First)
        {
            // as in C, only a prefix of 1920 samples is looked at
            double max = 0;
            var start = buf.AsSpan(0, 1920 * ch);
            foreach (double x in start) max = Math.Abs(x) > max ? Math.Abs(x) : max;
            if (max > ceiling)
            {
                _reduction[1] = ceiling / max;
                _state = Limiter.Sustain;
                TensorPrimitives.Multiply(start, _reduction[1], start);
            }
        }
        do
        {
            int peak;
            double value;
            switch (_state)
            {
                case Limiter.Out:
                    DetectPeak(done, samples - done, out peak, out value);
                    if (peak == -1)
                    {
                        done = samples;
                        break;
                    }
                    _envCount = 0;
                    done += peak - _attack;
                    (_reduction[0], _reduction[1]) = (1.0, ceiling / value);
                    _state = Limiter.Attack;
                    _envIndex = _peakIndex - _attack * ch;
                    if (_envIndex < 0) _envIndex += size;
                    if (_envIndex > size) _envIndex -= size;
                    break;
                case Limiter.Attack:
                    Ramp(_attack, true, samples, ref done);
                    if (done < samples) (_envCount, _attack, _state) = (0, 1920, Limiter.Sustain);
                    break;
                case Limiter.Sustain:
                    DetectPeak(done, samples, out peak, out value);
                    if (peak == -1)
                    {
                        _state = Limiter.Release;
                        (_reduction[0], _reduction[1], _envCount) = (_reduction[1], 1.0, 0);
                        break;
                    }
                    double reduction = ceiling / value;
                    if (reduction < _reduction[1])
                    {
                        _state = Limiter.Attack;
                        _attack = Math.Max(peak, 2);
                        (_reduction[0], _reduction[1], _envCount) = (_reduction[1], reduction, 0);
                        break;
                    }
                    int n = done >= samples ? Math.Min(peak, 1) : Math.Min(peak, samples - done);
                    Scale(n, _reduction[1]);
                    _envCount = n;
                    done += n;
                    break;
                default:
                    Ramp(_release, false, samples, ref done);
                    if (done < samples) (_envCount, _state) = (0, Limiter.Out);
                    break;
            }
        } while (done < samples);

        for (int left = samples * ch; left > 0;)
        {
            int n = Math.Min(left, size - index);
            var s = buf.AsSpan(index, n);
            var d = output[..n];
            int i = 0;
            Vector256<double> c = Vector256.Create(ceiling), sign = Vector256.Create(-0.0);
            for (; i <= n - 4; i += 4)
            {
                var x = Vector256.Create((ReadOnlySpan<double>)s.Slice(i, 4));
                Vector256.ConditionalSelect(Vector256.GreaterThan(Vector256.Abs(x), c), c | (x & sign), x).CopyTo(d.Slice(i));
            }
            for (; i < n; i++) d[i] = Math.Abs(s[i]) > ceiling ? ceiling * (s[i] < 0 ? -1 : 1) : s[i];
            output = output[n..];
            left -= n;
            index += n;
            if (index >= size) index -= size;
        }
    }

    /// <summary>The attack and release envelopes.</summary>
    private void Ramp(int length, bool attack, int samples, ref int done)
    {
        double g0 = _reduction[0], g1 = _reduction[1];
        while (_envCount < length)
        {
            double t = (double)_envCount / (length - 1), env = attack ? g0 - t * (g0 - g1) : g0 + t * (g1 - g0);
            foreach (ref double v in _limiter.AsSpan(_envIndex, _ch)) v *= env;
            Advance(_ch);
            _envCount++;
            if (++done >= samples) return;
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _queue.Add(f);
        Drain(false);
    }

    private void Drain(bool eof)
    {
        while (true)
        {
            int rate = In.SampleRate;
            var f = _queue.Take(_type switch { FrameType.First => FrameSize(rate, 3000), FrameType.Linear when _queue.Count > 0 => _queue.NextFrame, _ => FrameSize(rate, 100) }, eof);
            if (f is null) return;
            if (_type == FrameType.First) for (int i = 0; i < 30; i++) _pts[i] = unchecked(f.Pts + i * FrameSize(rate, 100));
            else _pts[_type == FrameType.Linear ? 0 : 29] = f.Pts;
            Process(f);
        }
    }

    private void Process(Frame f)
    {
        int ch = _ch, rate = In.SampleRate, count = f.SampleCount, sub = FrameSize(rate, 100);
        var d = AudioUtil.Target(this, f, out bool same);
        d.Pts = _pts[0];
        _pts.AsSpan(1).CopyTo(_pts);
        if (_src.Length < count * ch) (_src, _dst) = (new double[count * ch], new double[count * ch]);
        ReadOnlySpan<double> src = _src.AsSpan(0, count * ch);
        Bytes.Read(f.AudioData(0), _src.AsSpan(0, count * ch));
        var dst = _dst.AsSpan(0, count * ch);
        _in!.Add(src);

        if (_type == FrameType.First && count < FrameSize(rate, 3000))
        {
            double global = _in.Global(), peak = _in.Peak(0);
            for (int c = 1; c < ch; c++) if (_in.Peak(c) > peak) peak = _in.Peak(c);
            double offset = Math.Pow(10.0, (_targetI - global) / 20.0);
            _offset = peak * offset < _targetTp ? offset : _targetTp / peak;
            _type = FrameType.Linear;
        }
        switch (_type)
        {
            case FrameType.First:
                src.CopyTo(_buf.AsSpan(_bufIndex));
                double first = _in.ShortTerm(), env;
                _aboveThreshold = !(first < _measuredThresh);
                env = first <= -70.0 ? 0.0 : _targetI - (_aboveThreshold ? first : _measuredI);
                Array.Fill(_delta, Math.Pow(10.0, env / 20.0));
                _prevDelta = _delta[_index];
                double g = _delta[_index];
                for (int i = 0; i < _limiter.Length; i++) _limiter[i] = _buf[i] * g * _offset;
                (_limiterIndex, _bufIndex) = (0, _limiter.Length);
                TruePeakLimiter(dst, sub);
                _out!.Add(dst[..(sub * ch)]);
                count = sub;
                _type = FrameType.Inner;
                break;
            case FrameType.Inner:
                Inner(src, dst, count, sub);
                break;
            case FrameType.Final:
                Final(src, dst, count, sub);
                break;
            default:
                TensorPrimitives.Multiply(src, _offset, dst);
                _out!.Add(dst);
                break;
        }
        if (!same) Graph.Recycle(f);
        d.SampleCount = count;
        Bytes.Write(dst[..(count * ch)], d.AudioData(0));
        Send(0, d);
    }

    private void Inner(ReadOnlySpan<double> src, Span<double> dst, int count, int sub)
    {
        int ch = _ch, size = _limiter.Length;
        double gain = Gaussian(_index + 10 < 30 ? _index + 10 : _index + 10 - 30), next = Gaussian(_index + 11 < 30 ? _index + 11 : _index + 11 - 30);
        for (int n = 0; n < count; n++)
        {
            double g = gain + (double)n / count * (next - gain);
            var (o, b) = (_limiterIndex, _bufIndex);
            // the write position may be the read position: the new samples go in first
            for (int c = 0; c < ch; c++) _buf[_prevBufIndex + c] = src[n * ch + c];
            for (int c = 0; c < ch; c++) _limiter[o + c] = _buf[b + c] * g * _offset;
            if ((_limiterIndex += ch) >= size) _limiterIndex -= size;
            if ((_prevBufIndex += ch) >= _buf.Length) _prevBufIndex -= _buf.Length;
            if ((_bufIndex += ch) >= _buf.Length) _bufIndex -= _buf.Length;
        }
        _limiterIndex += (sub - count) * ch;
        if (_limiterIndex >= size) _limiterIndex -= size;
        TruePeakLimiter(dst, count);
        _out!.Add(dst);

        double global = _in!.Global(), shortTerm = _in.ShortTerm(), relative = _in.RelativeThreshold();
        if (!_aboveThreshold)
        {
            if (shortTerm > _measuredThresh) _prevDelta *= 1.0058;
            if (_out.ShortTerm() >= _targetI) _aboveThreshold = true;
        }
        if (shortTerm < relative || shortTerm <= -70.0 || !_aboveThreshold) _delta[_index] = _prevDelta;
        else
        {
            double half = _targetLra / 2.0, diff = shortTerm - global, env = Math.Abs(diff) < half ? diff : half * (diff < 0 ? -1 : 1);
            _delta[_index] = Math.Pow(10.0, (env + (_targetI - shortTerm)) / 20.0);
        }
        _prevDelta = _delta[_index];
        if (++_index >= 30) _index -= 30;
        _prevSamples = count;
    }

    private void Final(ReadOnlySpan<double> src, Span<double> dst, int count, int sub)
    {
        int ch = _ch, pos = Math.Min(_limiter.Length, src.Length);
        double gain = Gaussian(_index + 10 < 30 ? _index + 10 : _index + 10 - 30);
        for (int i = 0; i < pos; i++) _limiter[i] = src[i] * gain * _offset;
        _limiterIndex = 0;
        for (int i = 0; i < count / sub; i++)
        {
            TruePeakLimiter(dst[(i * sub * ch)..], sub);
            for (int n = 0; n < sub * ch; n++)
            {
                _limiter[_limiterIndex] = pos < src.Length ? src[pos++] * gain * _offset : 0;
                if (++_limiterIndex == _limiter.Length) _limiterIndex = 0;
            }
        }
        dst[(count / sub * sub * ch)..].Clear();
        _out!.Add(dst);
    }

    protected override void OnEof(int pad, long pts)
    {
        Drain(true);
        if (_type == FrameType.Inner)
        {
            int ch = _ch, sub = FrameSize(In.SampleRate, 100), n = _buf.Length / ch - _prevSamples - (sub - _prevSamples);
            int offset = (_limiter.Length / ch - _prevSamples) * ch - (sub - _prevSamples) * ch;
            int at = _bufIndex - offset < 0 ? _bufIndex - offset + _buf.Length : _bufIndex - offset;
            var f = NewAudio(Out, n);
            var d = f.AudioData(0);
            int first = Math.Min(n * ch, _buf.Length - at);
            Bytes.Write(_buf.AsSpan(at, first), d);
            if (first < n * ch) Bytes.Write(_buf.AsSpan(0, n * ch - first), d[(first * 8)..]);
            _type = FrameType.Final;
            Process(f);
        }
        base.OnEof(pad, pts);
    }

    /// <summary>The statistics that the C filter prints when it is closed.</summary>
    public string Statistics()
    {
        if (_in is null || _out is null || _print == 0) return "";
        double tpIn = _in.Peak(0), tpOut = _out.Peak(0);
        for (int c = 1; c < _ch; c++) (tpIn, tpOut) = (_in.Peak(c) > tpIn ? _in.Peak(c) : tpIn, _out.Peak(c) > tpOut ? _out.Peak(c) : tpOut);
        double iOut = _out.Global();
        bool lin = _type == FrameType.Linear, json = _print == 1;
        double[] v = [_in.Global(), 20.0 * Math.Log10(tpIn), _in.Range(), _in.RelativeThreshold(), iOut, 20.0 * Math.Log10(tpOut), _out.Range(), _out.RelativeThreshold(), _targetI - iOut];
        string[] names = ["input_i", "input_tp", "input_lra", "input_thresh", "output_i", "output_tp", "output_lra", "output_thresh"];
        string[] titles = ["Input Integrated:   ", "Input True Peak:    ", "Input LRA:          ", "Input Threshold:    ", "Output Integrated:  ", "Output True Peak:   ", "Output LRA:         ", "Output Threshold:   "];
        string[] units = ["LUFS", "dBTP", "LU", "LUFS"];
        var s = new System.Text.StringBuilder(json ? "{\n" : "");
        for (int i = 0; i < 8; i++)
        {
            if (json) s.Append($"\t\"{names[i]}\" : \"{Number(v[i], 2, i == 5)}\",\n");
            else s.Append($"{titles[i]}{Number(v[i], 1, i % 4 != 2),6} {units[i % 4]}\n{(i % 4 == 3 ? "\n" : "")}");
        }
        if (json) s.Append($"\t\"normalization_type\" : \"{(lin ? "linear" : "dynamic")}\",\n\t\"target_offset\" : \"{Number(v[8], 2, false)}\"\n}}\n");
        else s.Append($"Normalization Type:   {(lin ? "Linear" : "Dynamic")}\nTarget Offset:      {Number(v[8], 1, true),6} LU\n");
        return s.ToString();
    }

    private static string Number(double v, int digits, bool plus)
    {
        string s = double.IsInfinity(v) ? "inf" : double.IsNaN(v) ? "nan" : Math.Abs(v).ToString("F" + digits, CultureInfo.InvariantCulture);
        return (double.IsNegative(v) ? "-" : plus ? "+" : "") + s;
    }

    public override void Dispose()
    {
        if (_print == 0 || _in is null) return;
        string s = Statistics();
        _print = 0;
        Console.Error.Write("\n" + s);
        if (_statsFile == "-") Console.Out.Write(s);
        else if (_statsFile is not null) File.WriteAllText(_statsFile, s);
    }
}
