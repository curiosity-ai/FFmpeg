// Port of libavfilter/af_adeclick.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Filter;

/// <summary>Replaces clicks (adeclick) or clipped samples (adeclip) by values predicted from the samples around them.</summary>
public sealed class DeclickFilter(bool clips) : ActivateAudioFilter
{
    private sealed class Channel(int window, int order)
    {
        public readonly double[] Detection = new double[window], Coeffs = new double[order + 1], Correlation = new double[order + 1], Tmp = new double[order + 1], Output = new double[window], Buffer = new double[2 * window], Input = new double[window];
        public readonly bool[] Click = new bool[window], Interpolated = new bool[window];
        public readonly int[] Index = new int[window];
        public double[] Fifo = new double[2 * window], Matrix = [], Vector = [], Y = [], Result = [];
    }

    private int _window, _order, _burst, _hop, _skip, _count, _enabledCount;
    private double _threshold;
    private double[] _lut = [];
    private bool[] _enabledFifo = [], _enabled = [];
    private uint[] _histogram = [];
    private Channel[] _ch = [];
    private long _pts = FFConst.NoPts, _errors, _samples, _left;
    private bool _eof;

    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.DblP);

    protected internal override void ConfigureInput(Link link)
    {
        int n = _window = (int)CMath.FFMax(100, link.SampleRate * Options.D("window") / 1000.0);
        _order = (int)CMath.FFMax(n * Options.D("arorder") / 100.0, 1);
        if (!clips) _burst = (int)(n * Options.D("burst") / 1000.0);
        _hop = (int)CMath.FFMax(1, n * (1.0 - Options.D("overlap") / 100.0));
        _threshold = Options.D("threshold");
        if (clips) _histogram = new uint[Options.I("hsize")];
        _lut = Window(n, _hop);
        _skip = Options.I("method") != 0 ? (n - _hop) / 2 : 0;
        _count = _skip;
        (_enabled, _enabledFifo) = (new bool[n], new bool[2 * n]);
        _ch = new Channel[link.Layout.Channels];
        for (int i = 0; i < _ch.Length; i++) _ch[i] = new(n, _order);
    }

    private static double[] Window(int window, int hop)
    {
        int n = 1 << (32 - BitOperations.LeadingZeroCount((uint)window));
        double[] a = new double[n + 2], b = new double[n + 2], fa = new double[n + 2], fb = new double[n + 2], r = new double[window];
        a.AsSpan(0, window - hop).Fill(1);
        b.AsSpan(0, hop).Fill(1);
        var fft = new ExactRdft<double>(n, false);
        fft.Transform(a, fa);
        fft.Transform(b, fb);
        for (int i = 0; i <= n; i += 2) (a[i], a[i + 1]) = (fa[i] * fb[i] - fa[i + 1] * fb[i + 1], fa[i] * fb[i + 1] + fb[i] * fa[i + 1]);
        new ExactRdft<double>(n, true, 1.0 / n).Transform(a, fa);
        double scale = 1.0 / (window - hop);
        for (int i = 0; i < r.Length; i++) r[i] = fa[i] * scale;
        return r;
    }

    private static void Autocorrelation(ReadOnlySpan<double> input, Span<double> output, double scale)
    {
        for (int i = 0; i < output.Length; i++)
        {
            ReadOnlySpan<double> a = input[i..], b = input[..a.Length];
            double v = 0;
            for (int j = 0; j < a.Length; j++) v += a[j] * b[j];
            output[i] = v * scale;
        }
    }

    private double Autoregression(Channel c)
    {
        double[] k = c.Coeffs, r = c.Correlation, a = c.Tmp;
        Array.Clear(a);
        Autocorrelation(c.Input, r, 1.0 / _window);
        k[0] = a[0] = -r[1] / r[0];
        double alpha = r[0] * (1.0 - k[0] * k[0]);
        for (int i = 1; i < _order; i++)
        {
            double e = 0;
            for (int j = 0; j < i; j++) e += a[j] * r[i - j];
            e += r[i + 1];
            k[i] = -e / alpha;
            alpha *= 1.0 - k[i] * k[i];
            for (int j = i - 1; j >= 0; j--) k[j] = a[j] + k[i] * a[i - j - 1];
            k.AsSpan(0, i + 1).CopyTo(a);
        }
        k[0] = 1.0;
        a.AsSpan(0, _order).CopyTo(k.AsSpan(1));
        return Math.Sqrt(alpha);
    }

    // ----- detection -----

    private int Collect(Channel c)
    {
        c.Click.AsSpan(0, _order).Clear();
        c.Click.AsSpan(_window - _order).Clear();
        int n = 0;
        for (int i = _order; i < _window - _order; i++) if (c.Click[i]) c.Index[n++] = i;
        return n;
    }

    private int DetectClips(Channel c)
    {
        var h = _histogram;
        Array.Clear(h);
        foreach (double v in c.Input) h[(int)(FMath<double>.Min(Math.Abs(v), 1) * (h.Length - 1))]++;
        Array.Clear(c.Click);
        double max = 0;
        for (int i = h.Length - 1; i > 1; i--)
        {
            if (h[i] == 0) continue;
            if (h[i] / (double)Math.Max(h[i - 1], 1) > _threshold) max = i / (double)h.Length;
            break;
        }
        if (max > 0) for (int i = 0; i < _window; i++) c.Click[i] = Math.Abs(c.Input[i]) >= max;
        return Collect(c);
    }

    private int DetectClicks(Channel c, double sigma)
    {
        double[] detection = c.Detection;
        var click = c.Click;
        Array.Clear(detection);
        var d = detection.AsSpan(_order);
        for (int j = 0; j <= _order; j++) Dsp<double>.AddScaled(d, c.Input.AsSpan(_order - j, d.Length), c.Coeffs[j]);
        double limit = sigma * _threshold;
        for (int i = 0; i < detection.Length; i++) click[i] = Math.Abs(detection[i]) > limit;
        for (int i = 0, prev = -1; i < click.Length; i++)
        {
            if (!click[i]) continue;
            if (prev >= 0 && i > prev + 1 && i <= _burst + prev) click.AsSpan(prev + 1, i - prev - 1).Fill(true);
            prev = i;
        }
        return Collect(c);
    }

    // ----- interpolation -----

    private static double[] Grow(ref double[] a, int n)
    {
        if (a.Length < n) a = new double[Math.Max(n, 2 * a.Length)];
        return a;
    }

    private static bool Factorize(double[] m, int n)
    {
        for (int i = 0; i < n; i++)
        {
            var row = m.AsSpan(i * n, n);
            double v = row[i];
            for (int j = 0; j < i; j++) v -= m[j * n + j] * row[j] * row[j];
            if (v == 0) return false;
            row[i] = v;
            for (int j = i + 1; j < n; j++)
            {
                var other = m.AsSpan(j * n, n);
                double x = other[i];
                for (int k = 0; k < i; k++) x -= m[k * n + k] * row[k] * other[k];
                other[i] = x / v;
            }
        }
        return true;
    }

    private bool Interpolate(Channel c, int n)
    {
        if (n > int.MaxValue / 8 / n) return false;
        double[] m = Grow(ref c.Matrix, n * n), vector = Grow(ref c.Vector, n), y = Grow(ref c.Y, n), o = Grow(ref c.Result, n), r = c.Correlation, src = c.Input;
        var index = c.Index;
        Autocorrelation(c.Coeffs, r, 1);
        for (int i = 0; i < n; i++)
            for (int j = i; j < n; j++)
            {
                int d = index[j] - index[i];
                m[j * n + i] = m[i * n + j] = d <= _order ? r[d] : 0;
            }
        for (int i = 0; i < n; i++)
        {
            double v = 0;
            for (int j = -_order; j <= _order; j++)
                if (!c.Click[index[i] - j]) v -= src[index[i] - j] * r[Math.Abs(j)];
            vector[i] = v;
        }
        if (!Factorize(m, n)) return false;
        for (int i = 0; i < n; i++)
        {
            double v = vector[i];
            for (int j = 0; j < i; j++) v -= m[i * n + j] * y[j];
            y[i] = v;
        }
        for (int i = n - 1; i >= 0; i--)
        {
            double v = y[i] / m[i * n + i];
            for (int j = i + 1; j < n; j++) v -= m[j * n + i] * o[j];
            o[i] = v;
        }
        return true;
    }

    private void Process(Channel c, Span<byte> dst, int count)
    {
        double sigma = Autoregression(c);
        c.Input.CopyTo(c.Output, 0);
        bool finite = true;
        foreach (double v in c.Coeffs) finite &= double.IsFinite(v);
        if (finite && (clips ? DetectClips(c) : DetectClicks(c, sigma)) is > 0 and var n)
        {
            if (!Interpolate(c, n))
            {
                // as C, which gives up on this block
                dst[..(count * 8)].Clear();
                return;
            }
            _enabledFifo.AsSpan(0, Math.Min(_enabledCount, _window)).CopyTo(_enabled);
            for (int i = 0; i < n; i++)
            {
                int k = c.Index[i];
                if (!_enabled[k]) continue;
                c.Output[k] = c.Result[i];
                c.Interpolated[k] = true;
            }
        }
        var buf = c.Buffer;
        if (Options.I("method") == 0) for (int i = 0; i < _lut.Length; i++) buf[i] += c.Output[i] * _lut[i];
        else c.Output.AsSpan(_skip, _hop).CopyTo(buf);
        Samples<double>.Write(buf, 0, count, dst);
        buf.AsSpan(_hop).CopyTo(buf);
        buf.AsSpan(buf.Length - _hop).Clear();
    }

    private void Block()
    {
        int n = _left > 0 ? (int)Math.Min(_hop, _left) : _hop, have = Math.Min(_count, _window);
        var o = NewAudio(Out, n);
        for (int i = 0; i < _ch.Length; i++)
        {
            var c = _ch[i];
            c.Fifo.AsSpan(0, have).CopyTo(c.Input);
            Process(c, o.AudioData(i), n);
        }
        int drain = Math.Min(_hop, _count), drainEnabled = Math.Min(_hop, _enabledCount);
        foreach (var c in _ch)
        {
            c.Interpolated.AsSpan(_hop).CopyTo(c.Interpolated);
            c.Interpolated.AsSpan(_window - _hop).Clear();
            // C counts after it has moved on
            for (int i = 0; i < _hop; i++) if (c.Interpolated[i]) _errors++;
            c.Fifo.AsSpan(drain, _count - drain).CopyTo(c.Fifo);
        }
        _enabledFifo.AsSpan(drainEnabled, _enabledCount - drainEnabled).CopyTo(_enabledFifo);
        _count -= drain;
        _enabledCount -= drainEnabled;
        o.Pts = _pts;
        if (_pts != FFConst.NoPts) _pts += Rescale(_hop, new(1, Out.SampleRate), Out.TimeBase);
        _samples += (long)n * _ch.Length;
        Send(0, o);
        if (_left > 0) _left -= _hop;
    }

    protected override bool Activate()
    {
        // C queues more samples even when there are enough for a block
        if (TakeSamples(0, _window) is { } f)
        {
            if (_pts == FFConst.NoPts) _pts = f.Pts;
            int n = f.SampleCount;
            for (int i = 0; i < _ch.Length; i++)
            {
                if (_ch[i].Fifo.Length < _count + n) Array.Resize(ref _ch[i].Fifo, 2 * _ch[i].Fifo.Length);
                Samples<double>.Read(f.AudioData(i), _ch[i].Fifo, _count, n);
            }
            _enabled.AsSpan(0, n).Fill(Enabled);
            if (_enabledFifo.Length < _enabledCount + n) Array.Resize(ref _enabledFifo, 2 * _enabledFifo.Length);
            _enabled.AsSpan(0, n).CopyTo(_enabledFifo.AsSpan(_enabledCount));
            _count += n;
            _enabledCount += n;
            Graph.Recycle(f);
        }
        if (_count >= _window || _left > 0)
        {
            Block();
            return true;
        }
        if (!_eof && Ended(0))
        {
            _eof = true;
            _left = _count - _skip;
            return true;
        }
        if (_eof && _left <= 0) SendEof(0, _pts);
        return false;
    }

    public override void Dispose()
    {
        if (_samples > 0) Info($"Detected {(clips ? "clips" : "clicks")} in {_errors} of {_samples} samples ({CFormat.G(100.0 * _errors / _samples, 6)}%).");
        base.Dispose();
    }
}
