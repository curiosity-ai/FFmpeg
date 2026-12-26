// Port of libavfilter/af_firequalizer.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using System.Text;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Filter;

public sealed class FirEqualizerFilter : ActivateAudioFilter
{
    private const int MinBits = 4, MaxBits = 16, MaxEntries = 4096;

    private struct Overlap
    {
        public int Buffer, Length;
    }

    private int _size, _analysisSize, _firLength, _blockMax, _frameMax, _remaining, _channels;
    private long _nextPts;
    private ExactRdft<float>? _analysisInverse, _forward, _inverse, _cepstrum, _cepstrumInverse, _analysis;
    private ExactFft<float>? _fft;
    private float[] _analysisTime = [], _analysisFreq = [], _dump = [], _kernel = [], _freq = [], _cepstrumTime = [], _cepstrumFreq = [];
    private float[][] _history = [];
    private Overlap[] _overlap = [];
    private readonly Samples<float> _s = new();
    private readonly List<(double Freq, double Gain)> _entries = [];
    private string _gain = "", _gainEntry = "", _dumpFile = "";
    private bool _multi, _zeroPhase, _minPhase, _fixed;

    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP);

    protected internal override void ConfigureInput(Link link)
    {
        (_gain, _gainEntry, _dumpFile) = (Options.Str("gain"), Options.Str("gain_entry"), Options.Str("dumpfile"));
        (_multi, _zeroPhase, _minPhase, _fixed) = (Options.B("multi"), Options.B("zero_phase"), Options.B("min_phase"), Options.B("fixed"));
        int rate = link.SampleRate, bits;
        _channels = link.Layout.Channels;
        double delay = rate * Options.D("delay");
        if (!double.IsFinite(delay) || delay >= 1L << 30) throw SharpFFException.InvalidArgument("too large or non-finite delay, please decrease it.");
        _firLength = Math.Max(2 * (int)delay + 1, 3);
        _remaining = _firLength - 1;
        for (bits = MinBits; bits <= MaxBits; bits++)
        {
            _size = 1 << bits;
            _blockMax = _size - _firLength + 1;
            if (_blockMax * 2L >= _firLength) break;
        }
        if (bits > MaxBits) throw SharpFFException.InvalidArgument("too large delay, please decrease it.");
        (_forward, _inverse) = (new(_size, false), new(_size, true, 0.5));
        if (Options.B("fft2") && !_multi && _channels > 1) _fft = new(_size);
        if (_minPhase)
        {
            int n = bits + 2;
            if (n > MaxBits) throw SharpFFException.InvalidArgument("too large delay, please decrease it.");
            n = 1 << Math.Min(MaxBits, n + 1);
            (_cepstrum, _cepstrumInverse, _cepstrumTime, _cepstrumFreq) = (new(n, false), new(n, true, 0.5), new float[n], new float[n + 2]);
        }
        for (; bits <= MaxBits; bits++)
        {
            _analysisSize = 1 << bits;
            if (rate <= Options.D("accuracy") * _analysisSize) break;
        }
        if (bits > MaxBits) throw SharpFFException.InvalidArgument("too small accuracy, please increase it.");
        _analysisInverse = new(_analysisSize, true, 0.5);
        if (_dumpFile.Length != 0) (_analysis, _dump) = (new(_analysisSize, false), new float[_analysisSize + 2]);
        (_analysisTime, _analysisFreq, _freq) = (new float[_analysisSize + 2], new float[_analysisSize + 2], new float[2 * (_size + 2)]);
        (_history, _overlap) = (new float[_channels][], new Overlap[_channels]);
        for (int i = 0; i < _channels; i++) _history[i] = new float[2 * _size];
        Generate(_gain, _gainEntry);
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        bool gain = cmd == "gain";
        if (!gain && cmd != "gain_entry" || (gain ? _gain : _gainEntry) == arg) return gain || cmd == "gain_entry";
        try
        {
            Generate(gain ? arg : _gain, gain ? _gainEntry : arg);
        }
        catch (SharpFFException e)
        {
            Log.Error($"[{Instance} @ 0x0] {e.Message}");
            return true;
        }
        if (gain) _gain = arg;
        else _gainEntry = arg;
        return true;
    }

    // ----- the kernel -----

    private double Entry(double freq, double gain)
    {
        string? error = _entries.Count >= MaxEntries ? "entry table overflow." : double.IsNaN(freq) ? $"nan frequency ({CFormat.G(freq, 6)}, {CFormat.G(gain, 6)})."
            : _entries.Count > 0 && freq <= _entries[^1].Freq ? $"unsorted frequency ({CFormat.G(freq, 6)}, {CFormat.G(gain, 6)})." : null;
        if (error is not null) throw SharpFFException.InvalidArgument(error);
        _entries.Add((freq, gain));
        return 0;
    }

    /// <summary>The entry before <paramref name="freq"/>, or -1 when <paramref name="edge"/> is the result.</summary>
    private int Find(double freq, out double edge)
    {
        edge = 0;
        if (_entries.Count == 0) return -1;
        edge = _entries[0].Gain;
        if (freq <= _entries[0].Freq) return -1;
        edge = _entries[^1].Gain;
        if (freq >= _entries[^1].Freq) return -1;
        edge = double.NaN;
        for (int l = 0, u = _entries.Count - 1; l < u;)
        {
            int m = (l + u) / 2;
            if (freq < _entries[m].Freq) u = m;
            else if (freq > _entries[m + 1].Freq) l = m + 1;
            else return m;
        }
        return -1;
    }

    private double Linear(double freq)
    {
        if (double.IsNaN(freq)) return freq;
        int i = Find(freq, out double edge);
        if (i < 0) return edge;
        var (f0, g0) = _entries[i];
        var (f1, g1) = _entries[i + 1];
        double d = f1 - f0, d0 = freq - f0, d1 = f1 - freq;
        return d0 != 0 && d1 != 0 ? (d0 * g1 + d1 * g0) / d : d0 != 0 ? g1 : g0;
    }

    private double Cubic(double freq)
    {
        int i = Find(freq, out double edge);
        if (i < 0) return edge;
        var (f0, g0) = _entries[i];
        var (f1, g1) = _entries[i + 1];
        double unit = f1 - f0, m0 = i != 0 ? unit * (g0 - _entries[i - 1].Gain) / (f0 - _entries[i - 1].Freq) : 0, m1 = g1 - g0;
        double m2 = i != _entries.Count - 2 ? unit * (_entries[i + 2].Gain - g1) / (_entries[i + 2].Freq - f1) : 0;
        double sum = Math.Abs(m0) + Math.Abs(m1);
        m0 = sum > 0 ? (Math.Abs(m0) * m1 + Math.Abs(m1) * m0) / sum : 0;
        sum = Math.Abs(m1) + Math.Abs(m2);
        m1 = sum > 0 ? (Math.Abs(m1) * m2 + Math.Abs(m2) * m1) / sum : 0;
        double d = g0, c = m0, b = 3 * g1 - m1 - 2 * c - 3 * d, a = g1 - b - c - d, x = (freq - f0) / unit, x2 = x * x;
        return a * (x2 * x) + b * x2 + c * x + d;
    }

    private static double Window(int function, double u) => function switch
    {
        0 => 1.0,
        1 => 0.5 + 0.5 * Math.Cos(u),
        2 => 0.53836 + 0.46164 * Math.Cos(u),
        3 => 0.42 + 0.5 * Math.Cos(u) + 0.08 * Math.Cos(2 * u),
        4 => 0.40897 + 0.5 * Math.Cos(u) + 0.09103 * Math.Cos(2 * u),
        5 => 0.4243801 + 0.4973406 * Math.Cos(u) + 0.0782793 * Math.Cos(2 * u),
        6 => 0.355768 + 0.487396 * Math.Cos(u) + 0.144232 * Math.Cos(2 * u) + 0.012604 * Math.Cos(3 * u),
        7 => 0.3635819 + 0.4891775 * Math.Cos(u) + 0.1365995 * Math.Cos(2 * u) + 0.0106411 * Math.Cos(3 * u),
        8 => 0.35875 + 0.48829 * Math.Cos(u) + 0.14128 * Math.Cos(2 * u) + 0.01168 * Math.Cos(3 * u),
        _ => u <= 0.5 * Math.PI ? 1.0 : 0.5 + 0.5 * Math.Cos(2 * u - Math.PI),
    };

    private void Generate(string gain, string gainEntry)
    {
        int scale = Options.I("scale"), wfunc = Options.I("wfunc"), n = _analysisSize, center = _firLength / 2, half = _size / 2;
        bool xlog = scale >= 2, ylog = (scale & 1) != 0;
        _entries.Clear();
        if (gainEntry.Length != 0) Expr.Parse(gainEntry, default, null, [("entry", Entry)]).Eval();
        var expr = Expr.Parse(gain, ["f", "sr", "ch", "chid", "chs", "chlayout"], [("gain_interpolate", Linear), ("cubic_interpolate", Cubic)]);
        StreamWriter? dump = null;
        if (_dumpFile.Length != 0)
            try
            {
                dump = new(_dumpFile, false, new UTF8Encoding(false));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Log.Warn($"[{Instance} @ 0x0] dumping failed.");
            }
        using var _ = dump;
        int rate = In.SampleRate, count = _multi ? _channels : 1;
        var kernel = new float[2 * _size * count];
        var time = new float[_size];
        double[] vars = [0, rate, 0, 0, _channels, In.Layout.Order == ChannelOrder.Native ? In.Layout.Mask : 0];
        for (int ch = 0; ch < count; ch++)
        {
            var freq = kernel.AsSpan(ch * 2 * _size, _size + 2);
            vars[2] = ch;
            vars[3] = In.Layout.ChannelAt(ch);
            for (int k = 0; k <= n / 2; k++)
            {
                vars[0] = k * (rate / (double)n);
                if (xlog) vars[0] = Math.Log2(0.05 * vars[0]);
                double r = expr.Eval(vars);
                _analysisFreq[2 * k] = (float)(ylog ? Math.Pow(10.0, 0.05 * r) : _minPhase ? Math.Abs(r) : r);
                _analysisFreq[2 * k + 1] = 0;
            }
            if (_dump.Length != 0) _analysisFreq.CopyTo(_dump, 0);
            _analysisInverse!.Transform(_analysisFreq, _analysisTime);
            for (int k = 0; k <= center; k++)
            {
                double win = Window(wfunc, k * (Math.PI / center));
                _analysisTime[k] = (float)(_analysisTime[k] * (2.0 / n * (2.0 / _size) * win));
                if (k != 0) _analysisTime[n - k] = _analysisTime[k];
            }
            _analysisTime.AsSpan(center + 1, n - _firLength).Clear();
            _analysisTime.AsSpan(0, half).CopyTo(time);
            _analysisTime.AsSpan(n - half, half).CopyTo(time.AsSpan(half));
            if (_minPhase) MinimumPhase(time);
            _forward!.Transform(time, freq);
            foreach (float v in freq) if (!float.IsFinite(v)) throw SharpFFException.InvalidArgument("filter kernel contains nan or infinity.");
            if (!_minPhase) for (int k = 0; k <= half; k++) freq[k] = freq[2 * k];
            if (dump is not null) Dump(dump, ch);
        }
        _kernel = kernel;
    }

    private void MinimumPhase(float[] time)
    {
        float[] t = _cepstrumTime, f = _cepstrumFreq;
        int n = t.Length, half = _size / 2;
        double norm = 2.0 / n, min = 1e-7 / _size;
        Array.Clear(t);
        time.AsSpan(0, half).CopyTo(t);
        time.AsSpan(half, half).CopyTo(t.AsSpan(n - half));
        _cepstrum!.Transform(t, f);
        for (int k = 0; k < f.Length; k += 2) (f[k], f[k + 1]) = ((float)Math.Log(CMath.FFMax(f[k], min)), 0);
        _cepstrumInverse!.Transform(f, t);
        t.AsSpan(n / 2 + 1).Clear();
        for (int k = 1; k <= n / 2; k++) t[k] *= 2;
        _cepstrum.Transform(t, f);
        for (int k = 0; k < f.Length; k += 2)
        {
            double mag = Math.Exp(f[k] * norm) * norm, phase = f[k + 1] * norm;
            f[k] = (float)(mag * Math.Cos(phase));
            f[k + 1] = (float)(mag * Math.Sin(phase));
        }
        _cepstrumInverse.Transform(f, t);
        Array.Clear(time);
        t.AsSpan(0, _firLength).CopyTo(time);
        if (_dump.Length == 0) return;
        Array.Clear(_analysisTime);
        t.AsSpan(0, _firLength).CopyTo(_analysisTime);
    }

    private void Dump(StreamWriter w, int ch)
    {
        static string F(double v, int width) => CFormat.F(v, 10).PadLeft(width);
        int scale = Options.I("dumpscale"), rate = In.SampleRate, center = _firLength / 2, n = _analysisSize;
        double delay = _zeroPhase ? 0 : (double)center / rate;
        var t = _analysisTime;
        for (int x = 0; x < _firLength; x++) t[_minPhase || x <= center ? x : n - (x - center)] *= _size / 2;
        if (ch != 0) w.Write("\n\n");
        w.Write($"# time[{ch}] (time amplitude)\n");
        if (_minPhase) for (int x = 0; x < _firLength; x++) w.Write($"{F((double)x / rate, 15)} {F(t[x], 15)}\n");
        else
        {
            for (int x = center; x > 0; x--) w.Write($"{F(delay - (double)x / rate, 15)} {F(t[n - x], 15)}\n");
            for (int x = 0; x <= center; x++) w.Write($"{F(delay + (double)x / rate, 15)} {F(t[x], 15)}\n");
        }
        _analysis!.Transform(t, _analysisFreq);
        w.Write($"\n\n# freq[{ch}] (frequency desired_gain actual_gain)\n");
        for (int x = 0; x <= n / 2; x++)
        {
            double vx = (double)x * rate / n, a = _dump[2 * x], re = _analysisFreq[2 * x], im = _analysisFreq[2 * x + 1], b = _minPhase ? (float)Math.Sqrt(re * re + im * im) : re;
            if (scale >= 2) vx = Math.Log2(0.05 * vx);
            if ((scale & 1) != 0) (a, b) = (20.0 * Math.Log10(Math.Abs(a)), 20.0 * Math.Log10(Math.Abs(b)));
            w.Write($"{F(vx, 17)} {F(a, 17)} {F(b, 17)}\n");
        }
    }

    // ----- convolution -----

    /// <summary>One block for one channel (fast_convolute, fast_convolute_nonlinear) or, with <paramref name="b"/>, for two (fast_convolute2).</summary>
    /// <summary>Exchanges real and imaginary parts and multiplies by half the kernel, which is symmetric.</summary>
    private static void SwapAndScale(Span<float> f, ReadOnlySpan<float> kernel, int n)
    {
        int k = 0;
        Vector256<int> up = Vector256.Create(0, 0, 1, 1, 2, 2, 3, 3), down = Vector256.Create(3, 3, 2, 2, 1, 1, 0, 0), swap = Vector256.Create(1, 0, 3, 2, 5, 4, 7, 6);
        for (; k <= n - 4; k += 4)
        {
            if (k < n / 2 && k + 3 > n / 2) break;
            var g = k < n / 2 ? Vector256.Shuffle(Vector128.Create(kernel.Slice(k, 4)).ToVector256(), up) : Vector256.Shuffle(Vector128.Create(kernel.Slice(n - k - 3, 4)).ToVector256(), down);
            (g * 0.5f * Vector256.Shuffle(Vector256.Create<float>(f.Slice(2 * k, 8)), swap)).CopyTo(f.Slice(2 * k, 8));
        }
        for (; k < n; k++)
        {
            float g = 0.5f * kernel[Math.Min(k, n - k)];
            (f[2 * k], f[2 * k + 1]) = (g * f[2 * k + 1], g * f[2 * k]);
        }
    }

    private void Block(int ch, Span<float> a, Span<float> b)
    {
        int n = _size, count = a.Length, center = _minPhase ? 0 : _firLength / 2;
        ref var o = ref _overlap[ch];
        var f = _freq;
        ReadOnlySpan<float> kernel = _kernel.AsSpan(_multi ? ch * 2 * n : 0, n + 2);
        if (b.IsEmpty)
        {
            Span<float> buf = _history[ch].AsSpan(o.Buffer * n, n), old = _history[ch].AsSpan((1 - o.Buffer) * n, n)[o.Length..];
            buf[..center].Clear();
            a.CopyTo(buf[center..]);
            buf[(center + count)..].Clear();
            _forward!.Transform(buf, f);
            if (_minPhase)
                SpectrumMath.Multiply(f.AsSpan(0, n + 2), kernel);
            else SpectrumMath.Scale(f, kernel[..(n / 2 + 1)]);
            _inverse!.Transform(f, buf);
            Dsp<float>.AddScaled(buf[..old.Length], old, 1);
            buf[..count].CopyTo(a);
        }
        else
        {
            // C uses the space of both channels as one buffer of complex numbers
            Span<float> buf = _history[ch + o.Buffer], old = _history[ch + 1 - o.Buffer].AsSpan(2 * o.Length);
            buf[..(2 * center)].Clear();
            SpectrumMath.Interleave(a, b[..count], buf[(2 * center)..]);
            buf[(2 * (center + count))..].Clear();
            _fft!.Transform(buf, f);
            SwapAndScale(f.AsSpan(0, 2 * n), kernel, n);
            _fft.Transform(f, buf);
            Dsp<float>.AddScaled(buf[..old.Length], old, 1);
            SpectrumMath.Deinterleave(buf, b[..count], a);
        }
        (o.Buffer, o.Length) = (1 - o.Buffer, count);
    }

    private void Convolve(int ch, Span<float> a, Span<float> b)
    {
        while (a.Length > _blockMax)
        {
            int n = a.Length > 2 * _blockMax ? _blockMax : a.Length / 2;
            Block(ch, a[..n], b.IsEmpty ? b : b[..n]);
            a = a[n..];
            if (!b.IsEmpty) b = b[n..];
        }
        Block(ch, a, b);
    }

    private void Process(Frame f)
    {
        _s.Load(f);
        int ch = 0;
        if (!_minPhase && _fft is not null) for (; ch + 1 < _channels; ch += 2) Convolve(ch, _s.Span(ch), _s.Span(ch + 1));
        for (; ch < _channels; ch++) Convolve(ch, _s.Span(ch), default);
        _nextPts = FFConst.NoPts;
        if (f.Pts != FFConst.NoPts)
        {
            _nextPts = f.Pts + Rescale(f.SampleCount, new(1, In.SampleRate), In.TimeBase);
            if (_zeroPhase && !_minPhase) f.Pts -= Rescale(_firLength / 2, new(1, In.SampleRate), In.TimeBase);
        }
        _frameMax = Math.Max(_frameMax, f.SampleCount);
        Send(f, _s);
    }

    protected override bool Activate()
    {
        if ((_fixed ? TakeSamples(0, _blockMax) : TakeFrame(0)) is { } f)
        {
            Process(f);
            return true;
        }
        if (!Ended(0)) return false;
        if (_remaining > 0 && _frameMax > 0)
        {
            f = NewAudio(Out, Math.Min(_remaining, _frameMax));
            _s.Alloc(_channels, f.SampleCount).Clear();
            _s.Save(f);
            f.Pts = _nextPts;
            _remaining -= f.SampleCount;
            Process(f);
            return true;
        }
        ForwardStatus();
        return false;
    }
}
