// Port of libavfilter/af_afwtdn.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>Noise reduction with wavelets.</summary>
public sealed class WaveletDenoiseFilter : ActivateAudioFilter
{
    private const int MaxLevels = 13;

    private sealed class Channel(int levels, int size, int extension, int wavelet)
    {
        /// <summary>The coefficients of each level, before and after the noise reduction. The latter start at <see cref="Offsets"/>, after zeros.</summary>
        public readonly double[][] In = Rows(levels, size, extension, wavelet, false), Out = Rows(levels, size, extension, wavelet, true);
        public readonly int[] Lengths = new int[levels + 1];
        public readonly double[] Temp = new double[size + extension + 2 * wavelet + 4], A = new double[(size + extension + 2 * wavelet) / 2 + 4];
        public readonly double[] D = new double[(size + extension + 2 * wavelet) / 2 + 4];
        public readonly double[] Previous = new double[extension], Overlap = new double[extension];
        public readonly double[] Deviation = new double[MaxLevels], Mean = new double[MaxLevels], NewDeviation = new double[MaxLevels], NewMean = new double[MaxLevels];

        private static double[][] Rows(int levels, int size, int extension, int wavelet, bool zeros)
        {
            var r = new double[levels + 1][];
            for (int i = 0; i <= levels; i++) r[i] = new double[(zeros ? Offset(levels, i, wavelet) : 0) + (size >> Math.Min(i + 1, levels)) + 2];
            return r;
        }

        public static int Offset(int levels, int level, int wavelet) => level == levels ? 0 : ((1 << (levels - level - 1)) - 1) * (wavelet - 1);
    }

    private int _levels, _wavelet, _size, _extension, _drop, _pad, _delay;
    private long _eofPts;
    private bool _eof, _hasProfile;
    private ulong _position;
    private Channel[] _ch = [];
    private double[] _down = [], _up = [], _filter = [];
    private readonly Samples<double> _s = new(), _d = new();

    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.DblP);

    protected internal override void ConfigureOutput(Link link)
    {
        var t = WaveletTables.Get(Options.I("wavet"));
        _size = Options.I("samples");
        _wavelet = t[0].Length;
        _levels = (int)Math.Min(Options.I("levels"), CMath.LlRint(Math.Log(_size / (_wavelet - 1.0)) / 0.69314718055994530942));
        if (Log.IsEnabled(LogLevel.Verbose)) Log.Verbose($"[{Instance} @ 0x0] levels: {_levels}");
        (_down, _up) = (new double[2 * _wavelet], new double[2 * _wavelet]);
        for (int i = 0; i < _wavelet; i++) (_down[2 * i], _down[2 * i + 1], _up[2 * i], _up[2 * i + 1]) = (t[1][i], t[0][i], t[2][i], t[3][i]);
        _extension = _drop = _pad = ((1 << _levels) - 1) * (_wavelet - 1);
        _position = 1;
        _filter = new double[_size + 2];
        _ch = new Channel[link.Layout.Channels];
        for (int i = 0; i < _ch.Length; i++) _ch[i] = new(_levels, _size, _extension, _wavelet);
    }

    // ----- wavelets -----

    /// <summary>conv_down: two filters, every second output. May work in place for the low band.</summary>
    private void Down(double[] input, double[] low, double[] high, int count)
    {
        int skip = _wavelet - 1, i = 0;
        ReadOnlySpan<double> h = _down;
        for (; i + 1 < count; i += 2)
        {
            var x = input.AsSpan(2 * i, _wavelet + 2);
            Vector256<double> sum = default;
            for (int j = 0, k = 0; k <= h.Length - 2; j++, k += 2)
            {
                var c = Vector128.Create(h[k], h[k + 1]);
                var a = Vector256.Create(Vector128.Create(x[skip - j]), Vector128.Create(x[skip - j + 2]));
                sum += a * Vector256.Create(c, c);
            }
            (high[i], low[i], high[i + 1], low[i + 1]) = (sum[0], sum[1], sum[2], sum[3]);
        }
        for (; i < count; i++)
        {
            double a = 0, b = 0;
            for (int j = 0; j < _wavelet; j++)
            {
                double v = input[2 * i + skip - j];
                a += v * h[2 * j];
                b += v * h[2 * j + 1];
            }
            (high[i], low[i]) = (a, b);
        }
    }

    /// <summary>conv_up: the inverse of <see cref="Down"/>.</summary>
    private void Up(ReadOnlySpan<double> low, ReadOnlySpan<double> high, double[] dst, int count)
    {
        low = low[..high.Length];
        ReadOnlySpan<double> f = _up;
        int terms = _wavelet / 2;
        for (int i = 0; i < count; i += 2)
        {
            int p = i / 2;
            var sum = Vector128<double>.Zero;
            int first = Math.Max(0, p - low.Length + 1), last = Math.Min(terms - 1, p);
            for (int j = first; j <= last; j++)
            {
                var c = f.Slice(4 * j, 4);
                sum += Vector128.Create(low[p - j]) * Vector128.Create(c[0], c[2]) + Vector128.Create(high[p - j]) * Vector128.Create(c[1], c[3]);
            }
            dst[i] = sum[0];
            dst[i + 1] = sum[1];
        }
    }

    private int Extra(int levels, int level) =>
        level == levels ? 0 : ((1 << (levels - level)) - 1) * (_wavelet - 2) + (int)(_position & ((1ul << levels) - 1)) / (1 << level);

    private int LeftExtension => ((1 << _levels) - 1) * (_wavelet - 2) + (int)(_position & ((1ul << _levels) - 1));

    private int Coefficients(int level) => (int)((_position + (ulong)_size >> level) - (_position >> level));

    private void Forward(Channel c, ReadOnlySpan<double> input)
    {
        int levels = _levels, left = LeftExtension;
        for (int i = 0; i <= levels; i++) c.Lengths[i] = Coefficients(Math.Min(i + 1, levels));
        c.Previous.AsSpan(_extension - left, left).CopyTo(c.Temp);
        input.CopyTo(c.Temp.AsSpan(left));
        c.Temp.AsSpan(left + input.Length).Clear();
        if (levels == 1) Down(c.Temp, c.In[1], c.In[0], c.Lengths[1]);
        else
        {
            Array.Clear(c.A);
            Array.Clear(c.D);
            for (int i = 0; i < levels - 1; i++)
            {
                if (c.Lengths[i] == 0) return;
                int skip = Extra(levels, i + 1);
                Down(i == 0 ? c.Temp : c.A, c.A, c.D, c.Lengths[i] + skip);
                c.D.AsSpan(skip, c.Lengths[i]).CopyTo(c.In[i]);
            }
            if (c.Lengths[levels] == 0) return;
            Down(c.A, c.In[levels], c.In[levels - 1], c.Lengths[levels]);
        }
        int keep = Math.Max(0, _extension - _size);
        c.Previous.AsSpan(_extension - keep).CopyTo(c.Previous);
        input[^(_extension - keep)..].CopyTo(c.Previous.AsSpan(keep));
    }

    private void Inverse(Channel c, Span<double> dst)
    {
        int levels = _levels, left = LeftExtension, count = _size, shift = _extension - left;
        double[] x = c.Temp;
        Array.Clear(x);
        if (levels == 1) Up(c.Out[1].AsSpan(0, c.Lengths[1]), c.Out[0].AsSpan(0, c.Lengths[1]), x, count + _extension);
        else
        {
            double[] a = (levels & 1) != 0 ? x : c.A, b = a == x ? c.A : x;
            Array.Clear(c.A);
            int n = c.Lengths[levels - 2] + Extra(levels, levels - 1);
            Up(c.Out[levels].AsSpan(0, c.Lengths[levels]), c.Out[levels - 1].AsSpan(Channel.Offset(levels, levels - 1, _wavelet), c.Lengths[levels]), a, n);
            for (int level = levels - 1; level > 0; level--)
            {
                int add = Extra(levels, level);
                var high = c.Out[level - 1].AsSpan(Channel.Offset(levels, level - 1, _wavelet) - add, c.Lengths[level - 1] + add);
                Up(a, high, b, level > 1 ? c.Lengths[level - 2] + Extra(levels, level - 1) : count + _extension);
                (a, b) = (b, a);
            }
        }
        if (_extension <= count)
        {
            dst[..shift].Clear();
            x.AsSpan(0, count - shift).CopyTo(dst[shift..]);
            Dsp<double>.AddScaled(dst[.._extension], c.Overlap, 1);
            x.AsSpan(count - shift, _extension).CopyTo(c.Overlap);
            return;
        }
        Dsp<double>.AddScaled(c.Overlap.AsSpan(shift, left), x, 1);
        c.Overlap.AsSpan(0, count).CopyTo(dst);
        c.Overlap.AsSpan(count).CopyTo(c.Overlap);
        x.AsSpan(left, count).CopyTo(c.Overlap.AsSpan(_extension - count));
    }

    // ----- noise -----

    private static (double Deviation, double Mean) Measure(ReadOnlySpan<double> s)
    {
        double sum = 0, abs = 0, dev = 0;
        foreach (double v in s)
        {
            sum += v;
            abs += Math.Abs(v);
        }
        double mean = sum / s.Length;
        foreach (double v in s) dev += (v - mean) * (v - mean);
        return (Math.Sqrt(dev / s.Length), abs / s.Length);
    }

    private void Reduce(ReadOnlySpan<double> s, Span<double> d, double deviation, double mean, double newDeviation, double softness, double percent)
    {
        double x = percent * 0.01, y = 1.0 - x;
        d = d[..s.Length];
        var f = _filter.AsSpan(0, s.Length);
        if (newDeviation <= deviation) f.Clear();
        else
            for (int i = 0; i < s.Length; i++)
            {
                double v = s[i], a = Math.Abs(v);
                f[i] = a <= mean ? 0.0 : v - (v > 0 ? 1 : -1) * mean / Math.Exp(3.0 * softness * (a - mean) / mean);
            }
        for (int i = 0; i < d.Length; i++) d[i] = x * f[i] + s[i] * y;
    }

    private void Process(Channel c, ReadOnlySpan<double> src, Span<double> dst)
    {
        Forward(c, src);
        bool profile = Options.B("profile"), adaptive = Options.B("adaptive");
        double sigma = Options.D("sigma"), softness = Options.D("softness"), percent = Enabled ? Options.D("percent") : 0, noise = 0;
        Span<double> scale = stackalloc double[MaxLevels];
        for (int i = 0; i <= _levels; i++)
        {
            scale[i] = Math.Sqrt(2.0 * Math.Log(c.Lengths[i]));
            var (dev, mean) = Measure(c.In[i].AsSpan(0, c.Lengths[i]));
            (c.NewDeviation[i], c.NewMean[i]) = (dev, mean);
            if (!_hasProfile && profile) (c.Deviation[i], c.Mean[i]) = (dev * scale[i], mean * scale[i]);
            else if (!_hasProfile && !adaptive) c.Deviation[i] = c.Mean[i] = 0.5 * sigma * scale[i];
            double vad = mean <= 1.1920928955078125e-7 ? 1.0 : dev / mean;
            if (i < _levels) noise += (vad - 1.232) * (vad - 1.232);
        }
        noise *= In.SampleRate;
        noise /= _size;
        for (int i = 0; i <= _levels; i++)
        {
            if (noise < 0.05 && adaptive) (c.Deviation[i], c.Mean[i]) = (c.NewDeviation[i] * scale[i], c.NewMean[i] * scale[i]);
            Reduce(c.In[i].AsSpan(0, c.Lengths[i]), c.Out[i].AsSpan(Channel.Offset(_levels, i, _wavelet)), c.Deviation[i], c.Mean[i], c.NewDeviation[i], softness, percent);
        }
        Inverse(c, dst);
    }

    private void Block(Frame? f)
    {
        var o = NewAudio(Out, _size);
        long pts = FFConst.NoPts, rescaled = Rescale(_delay, new(1, Out.SampleRate), Out.TimeBase);
        if (f is not null)
        {
            o.CopyProps(f);
            pts = f.Pts;
            _eofPts = f.Pts + f.SampleCount;
            _s.Load(f);
        }
        else
        {
            _s.Alloc(_ch.Length, 0);
            o.Pts = _eofPts - _pad;
        }
        int count = f?.SampleCount ?? 0;
        if (count < _size)
        {
            _pad -= _size - count;
            _s.Pad(_size);
        }
        _d.Alloc(_ch.Length, _size);
        for (int i = 0; i < _ch.Length; i++) Process(_ch[i], _s.Span(i), _d.Span(i));
        if (f is not null) Graph.Recycle(f);
        if (Options.B("profile")) _hasProfile = true;
        _position += (ulong)_size;
        if (_drop >= _size)
        {
            _drop -= _size;
            _delay += _size;
            Graph.Recycle(o);
            ForwardStatus();
            return;
        }
        if (_drop > 0)
        {
            for (int i = 0; i < _ch.Length; i++) _d.Span(i)[_drop..].CopyTo(_d.Span(i));
            _d.Save(o);
            o.SampleCount = _size - _drop;
            o.Pts = pts - rescaled;
            _delay += _drop;
            _drop = 0;
            Send(0, o);
            return;
        }
        _d.Save(o);
        if (f is null && _pad < 0)
        {
            o.SampleCount = Math.Max(0, _size + _pad);
            _pad = 0;
        }
        if (f is not null) o.Pts = pts - rescaled;
        if (o.SampleCount == 0) Graph.Recycle(o);
        else Send(0, o);
    }

    protected override bool Activate()
    {
        if (!_eof && TakeSamples(0, _size) is { } f)
        {
            Block(f);
            return true;
        }
        _eof |= Ended(0);
        if (_eof && _pad != 0)
        {
            Block(null);
            return true;
        }
        if (_eof) SendEof(0, _eofPts);
        return false;
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        if (!Options.SetRuntime(Name, cmd, arg)) return false;
        if (cmd == "profile" && Options.B("profile")) _hasProfile = false;
        return true;
    }
}
