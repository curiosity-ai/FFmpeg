// Port of libavfilter/f_ebur128.c and af_replaygain.c (LGPL-2.1-or-later).
using System.Text;
using SharpFF.SwResample;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class Ebur128Filter : ActivateFilter
{
    private const int HistSize = 8001;
    private const double AbsThres = -70;

    private struct Biquad { public double B0, B1, B2, A1, A2; }

    private static double[]? s_energy;

    /// <summary>A sliding window of the filtered signal and the histogram of its loudness.</summary>
    private sealed class Integrator
    {
        public double[] Cache = [], Sum = [];
        public int Pos, Size;
        public bool Filled;
        public double RelThreshold, KeptPowers;
        public int KeptCount;
        public readonly uint[] Histogram = new uint[HistSize];

        public int Gate(double power, double loudness, int threshold)
        {
            Histogram[HistPos(loudness)]++;
            KeptPowers += power;
            KeptCount++;
            double rel = KeptPowers / KeptCount;
            if (rel == 0) rel = 1e-12;
            RelThreshold = Loudness(rel) + threshold;
            return HistPos(RelThreshold);
        }
    }

    private static int HistPos(double power) => Math.Clamp(CMath.ToInt((power - AbsThres) * 100), 0, HistSize - 1);
    private static double Loudness(double energy) => -0.691 + 10 * Math.Log10(energy);
    private static double DbFs(double v) => 20 * Math.Log10(v);

    private readonly Integrator _i400 = new(), _i3000 = new();
    private Biquad _pre, _rlb;
    private double[] _y = [], _z = [], _weight = [], _samplePeaks = [], _truePeaks = [], _frameTruePeaks = [], _in = [], _over = [];
    private double _truePeak, _samplePeak, _integrated = AbsThres, _range, _lraLow, _lraHigh, _panLaw;
    private Resampler? _swr;
    private Frame? _swrOut, _picture, _frame;
    private bool _video, _metadata, _dualMono, _relative, _sampleMode, _trueMode;
    private int _channels, _count, _block, _index, _meter, _range3, _target, _gaugeType, _audio;
    private LogLevel _level;
    private int _graphX, _graphW, _graphH, _gaugeX, _yZero, _yMax, _yMin;
    private int[] _lines = [];
    private const int Pad = 8, Top = 40, GaugeW = 20;

    public Ebur128Filter()
    {
        InputTypes = [MediaType.Audio];
        OutputTypes = [MediaType.Audio];
    }

    protected internal override void Init()
    {
        (_video, _metadata, _dualMono, _relative) = (Options.B("video"), Options.B("metadata"), Options.B("dualmono"), Options.I("scale") != 0);
        (_meter, _target, _gaugeType, _panLaw) = (Options.I("meter"), Options.I("target"), Options.I("gauge"), Options.D("panlaw"));
        int peak = Options.I("peak");
        (_sampleMode, _trueMode) = ((peak & 2) != 0, (peak & 4) != 0);
        _level = Options.I("framelog") switch { 32 => LogLevel.Info, -8 => LogLevel.Quiet, 40 => LogLevel.Verbose, _ => _video || _metadata ? LogLevel.Verbose : LogLevel.Info };
        _range3 = 3 * _meter;
        if (_video) OutputTypes = [MediaType.Video, MediaType.Audio];
        _audio = _video ? 1 : 0;
        s_energy ??= [.. Enumerable.Range(0, HistSize).Select(static i => CMath.Exp10((HistLoudness(i) + 0.691) / 10.0))];
    }

    private static double HistLoudness(int i) => i / 100.0 + AbsThres;

    protected internal override void QueryFormats()
    {
        In.In.Formats = Outputs[_audio]!.Out.Formats = ValueSet<int>.Of((int)SampleFormat.Dbl);
        if (_video) Out.Out.Formats = ValueSet<int>.Of((int)PixelFormat.Rgb24);
    }

    protected internal override void ConfigureInput(Link link)
    {
        double q = 0.7071752369554196, k = Math.Tan(Math.PI * 1681.974450955533 / link.SampleRate);
        double vh = Math.Pow(10.0, 3.999843853973347 / 20.0), vb = Math.Pow(vh, 0.4996667741545416), a0 = 1.0 + k / q + k * k;
        _pre = new() { B0 = (vh + vb * k / q + k * k) / a0, B1 = 2.0 * (k * k - vh) / a0, B2 = (vh - vb * k / q + k * k) / a0, A1 = 2.0 * (k * k - 1.0) / a0, A2 = (1.0 - k / q + k * k) / a0 };
        q = 0.5003270373238773;
        k = Math.Tan(Math.PI * 38.13547087602444 / link.SampleRate);
        _rlb = new() { B0 = 1, B1 = -2, B2 = 1, A1 = 2.0 * (k * k - 1.0) / (1.0 + k / q + k * k), A2 = (1.0 - k / q + k * k) / (1.0 + k / q + k * k) };
        if (_metadata || _trueMode) _block = Math.Max(link.SampleRate / 10, 1);
    }

    protected internal override void ConfigureOutput(Link link)
    {
        if (link.Type == MediaType.Video) ConfigureVideo(link);
        else ConfigureAudio(link);
    }

    private void ConfigureAudio(Link link)
    {
        int n = _channels = link.Layout.Channels, rate = link.SampleRate;
        if (rate > int.MaxValue / 3 || rate < 3) throw SharpFFException.InvalidArgument("ebur128: unsupported sample rate");
        (_i400.Size, _i3000.Size) = (unchecked(rate * 2) / 5, rate * 3);
        if ((long)n * _i3000.Size > int.MaxValue / 8 || _i400.Size <= 0) throw SharpFFException.InvalidArgument("ebur128: unsupported sample rate");
        (_y, _z, _weight) = (new double[3 * n], new double[3 * n], new double[n]);
        foreach (var i in (ReadOnlySpan<Integrator>)[_i400, _i3000]) (i.Cache, i.Sum) = (new double[n * i.Size], new double[n]);
        for (int i = 0; i < n; i++)
            _weight[i] = link.Layout.ChannelAt(i) switch
            {
                3 or 35 => 0,           // LFE, LFE2
                4 or 5 or 8 or 9 or 10 or 33 or 34 => 1.41, // back, side and surround direct
                _ => 1.0,
            };
        if (_trueMode)
        {
            _swr = new(link.Layout, SampleFormat.Dbl, rate, link.Layout, SampleFormat.Dbl, 192000);
            _swrOut = Graph.NewFrame();
            _swrOut.AllocAudio(SampleFormat.Dbl, link.Layout, 19200, 192000);
            (_truePeaks, _frameTruePeaks, _over) = (new double[n], new double[n], new double[n * 19200]);
        }
        if (_sampleMode) _samplePeaks = new double[n];
    }

    // ----- picture -----

    private int LuToY(double v)
    {
        v += 2 * _meter;
        v = Math.Clamp((float)v, 0f, (float)_range3);
        v = _range3 - v;
        return CMath.ToInt(v * _graphH / _range3);
    }

    private static ReadOnlySpan<byte> GraphColors =>
    [
        0xdd, 0x66, 0x66, 0x66, 0x66, 0xdd, 0x96, 0x33, 0x33, 0x33, 0x33, 0x96, 0xdd, 0x96, 0x96, 0x96, 0x96, 0xdd, 0xdd, 0x33, 0x33, 0x33, 0x33, 0xdd,
        0xdd, 0x66, 0x66, 0x66, 0xdd, 0x66, 0x96, 0x33, 0x33, 0x33, 0x96, 0x33, 0xdd, 0x96, 0x96, 0x96, 0xdd, 0x96, 0xdd, 0x33, 0x33, 0x33, 0xdd, 0x33,
    ];

    private ReadOnlySpan<byte> GraphColor(int v, int y)
    {
        int id = (y < _yMin ? 8 : 0) + (_lines[y] != 0 || y == _yZero ? 4 : 0) + (y >= v ? 2 : 0) + (y > _yMax ? 1 : 0);
        return GraphColors.Slice(3 * id, 3);
    }

    private static readonly byte[] s_yellow = [0xdd, 0xdd, 0], s_teal = [0, 0x96, 0x96];

    private static void Text(Frame f, int x, int y, bool big, ReadOnlySpan<byte> color, string text)
    {
        var font = big ? VgaFont.Vga16 : VgaFont.Cga;
        int h = big ? 16 : 8, stride = f.Stride(0);
        var d = f.Data(0);
        if (text.Length > 127) text = text[..127];
        for (int i = 0; i < text.Length; i++)
            for (int r = 0; r < h; r++)
            {
                var p = d.Slice((y + r) * stride + (x + i * 8) * 3, 24);
                int bits = font[text[i] * h + r];
                for (int b = 0; b < 8; b++, bits <<= 1)
                    if ((bits & 0x80) != 0) color.CopyTo(p[(b * 3)..]);
                    else p.Slice(b * 3, 3).Clear();
            }
    }

    private static void Line(Frame f, int x, int y, int len, int step)
    {
        var d = f.Data(0);
        int p = y * f.Stride(0) + x * 3;
        for (int i = 0; i < len; i++, p += step) (d[p], d[p + 1], d[p + 2]) = (0, 255, 0);
    }

    private void ConfigureVideo(Link link)
    {
        var (w, h) = ParseUtils.VideoSize(Options.Str("size"));
        if (w < 640 || h < 480) throw SharpFFException.InvalidArgument($"Video size {w}x{h} is too small, minimum size is 640x480");
        (link.Width, link.Height, link.Sar, link.FrameRate, link.TimeBase) = (w, h, new(1, 1), new(10, 1), new(1, 10));
        _graphH = h - Pad - Top;
        _gaugeX = w - Pad - GaugeW;
        _graphX = Pad + 24 + Pad;
        _graphW = _gaugeX - _graphX - Pad;
        var f = _picture = NewVideo(link);
        f.SampleAspectRatio = new(1, 1);
        _lines = new int[_graphH + 1];
        for (int y = 0; y < h; y++) f.Row(0, y, w * 3).Clear();
        Text(f, Pad, Pad + 16, false, s_teal, " LU");
        for (int i = _meter; i >= -_meter * 2; i--)
        {
            int y = LuToY(i);
            _lines[y] = i;
            Text(f, Pad + (i is < 10 and > -10 ? 8 : 0), y - 4 + Top, false, s_teal, (i < 0 ? "-" : i > 0 ? "+" : " ") + Math.Abs(i));
        }
        (_yZero, _yMax, _yMin) = (LuToY(0), LuToY(1), LuToY(-1));
        for (int y = 0; y < _graphH; y++)
        {
            var c = GraphColor(int.MaxValue, y);
            var p = f.Data(0).Slice((y + Top) * f.Stride(0) + _graphX * 3, _graphW * 3);
            for (int x = 0; x < p.Length; x += 3) c.CopyTo(p[x..]);
        }
        foreach (var (x, rw) in (ReadOnlySpan<(int, int)>)[(_graphX, _graphW), (_gaugeX, GaugeW)])
        {
            Line(f, x, Top - 1, rw, 3);
            Line(f, x, Top + _graphH, rw, 3);
            Line(f, x - 1, Top, _graphH, f.Stride(0));
            Line(f, x + rw, Top, _graphH, f.Stride(0));
        }
    }

    private string Status(double m, double s)
    {
        double t = _relative ? _target : 0;
        return $"TARGET:{_target} LUFS    M:{CFormat.F(m - t, 1),6} S:{CFormat.F(s - t, 1),6}     I:{CFormat.F(_integrated - t, 1),6} {(_relative ? "LU" : "LUFS")}       LRA:{CFormat.F(_range, 1),6} LU";
    }

    private Frame Draw(double m, double s, long pts)
    {
        var f = _picture!;
        MakeWritable(f);
        int graph = LuToY(s - _target), gauge = LuToY((_gaugeType == 0 ? m : s) - _target);
        var d = f.Data(0);
        int stride = f.Stride(0);
        for (int y = 0; y < _graphH; y++)
        {
            var p = d.Slice((y + Top) * stride + _graphX * 3, _graphW * 3);
            p[3..].CopyTo(p);
            GraphColor(graph, y).CopyTo(p[^3..]);
            p = d.Slice((y + Top) * stride + _gaugeX * 3, GaugeW * 3);
            var c = GraphColor(gauge, y);
            for (int x = 0; x < p.Length; x += 3) c.CopyTo(p[x..]);
        }
        Text(f, Pad, Pad - Pad / 2, true, s_yellow, Status(m, s) + " ");
        f.Pts = Rescale(pts, In.TimeBase, Out.TimeBase);
        f.Duration = 1;
        return Clone(f);
    }

    // ----- measurement -----

    private static double FindPeak(double[] peaks, ReadOnlySpan<double> s)
    {
        int n = peaks.Length;
        double max = 0;
        for (int c = 0; c < n; c++)
        {
            double p = peaks[c];
            for (int i = c; i < s.Length; i += n)
            {
                double v = Math.Abs(s[i]);
                p = p > v ? p : v;
            }
            max = max > p ? max : p;
            peaks[c] = p;
        }
        return max;
    }

    /// <summary>Filters the samples from <paramref name="start"/> to <paramref name="end"/>, which must not cross the end of a window.</summary>
    private void Accumulate(int start, int end)
    {
        int n = _channels, count = end - start;
        Biquad a = _pre, b = _rlb;
        for (int c = 0; c < n; c++)
        {
            double y0, y1 = _y[3 * c + 1], y2 = _y[3 * c + 2], z0, z1 = _z[3 * c + 1], z2 = _z[3 * c + 2], s4 = _i400.Sum[c], s3 = _i3000.Sum[c];
            var x = _in.AsSpan(start * n, count * n);
            var c4 = _i400.Cache.AsSpan(_i400.Pos * n, x.Length);
            var c3 = _i3000.Cache.AsSpan(_i3000.Pos * n, x.Length);
            for (int i = c; (uint)i < (uint)x.Length; i += n)
            {
                double v = x[i];
                y0 = a.B0 * v + y1;
                y1 = a.B1 * v + y2 - a.A1 * y0;
                y2 = a.B2 * v - a.A2 * y0;
                z0 = b.B0 * y0 + z1;
                z1 = b.B1 * y0 + z2 - b.A1 * z0;
                z2 = b.B2 * y0 - b.A2 * z0;
                double bin = z0 * z0;
                s4 += bin - c4[i];
                s3 += bin - c3[i];
                c4[i] = c3[i] = bin;
            }
            (_y[3 * c + 1], _y[3 * c + 2], _z[3 * c + 1], _z[3 * c + 2], _i400.Sum[c], _i3000.Sum[c]) = (y1, y2, z1, z2, s4, s3);
        }
        foreach (var w in (ReadOnlySpan<Integrator>)[_i400, _i3000])
            if ((w.Pos += count) == w.Size) (w.Filled, w.Pos) = (true, 0);
    }

    private double Measure(Integrator w, int size, out double loudness)
    {
        double p = 1e-12;
        if (w.Filled)
        {
            for (int c = 0; c < _channels; c++) p += _weight[c] * w.Sum[c];
            p /= size;
        }
        loudness = Loudness(p);
        return p;
    }

    private void Update(double p400, double m, double p3000, double s)
    {
        if (m >= AbsThres)
        {
            double sum = 0;
            ulong n = 0;
            for (int i = _i400.Gate(p400, m, -10); i < HistSize; i++)
            {
                uint v = _i400.Histogram[i];
                if (v == 0) continue;
                n += v;
                sum += v * s_energy![i];
            }
            if (n != 0)
            {
                _integrated = Loudness(sum / n);
                if (_channels == 1 && _dualMono) _integrated -= _panLaw;
            }
        }
        if (!(s >= AbsThres)) return;
        ulong powers = 0;
        int pos = _i3000.Gate(p3000, s, -20);
        var h = _i3000.Histogram;
        for (int i = pos; i < h.Length; i++) powers += h[i];
        if (powers == 0) return;
        ulong k = 0, limit = (ulong)(10 * powers * 0.01 + 0.5);
        for (int i = pos; i < h.Length; i++)
            if ((k += h[i]) >= limit)
            {
                _lraLow = HistLoudness(i);
                break;
            }
        k = powers;
        limit = (ulong)(95 * powers * 0.01 + 0.5);
        for (int i = h.Length - 1; i >= 0; i--)
            if ((k -= Math.Min(k, h[i])) < limit)
            {
                _lraHigh = HistLoudness(i);
                break;
            }
        _range = _lraHigh - _lraLow;
    }

    private void Peaks(Dictionary<string, string> d, string name, double[] peaks)
    {
        double max = 0;
        for (int c = 0; c < peaks.Length; c++)
        {
            max = Math.Max(max, peaks[c]);
            d[$"lavfi.r128.{name}_peaks_ch{c}"] = CFormat.F(peaks[c], 3);
        }
        d[$"lavfi.r128.{name}_peak"] = CFormat.F(max, 3);
    }

    /// <summary>Goes on with the current frame; false after a picture, which is sent before the rest is used.</summary>
    private void Process(Frame f)
    {
        int n = f.SampleCount;
        if (_index == 0)
        {
            if (_in.Length < n * _channels) _in = new double[n * _channels];
            Bytes.Read(f.AudioData(0), _in.AsSpan(0, n * _channels));
            if (_trueMode)
            {
                int got = _swr!.ConvertRaw(f, n, false, _swrOut, 19200);
                var o = _over.AsSpan(0, got * _channels);
                Bytes.Read(_swrOut!.AudioData(0)[..(o.Length * 8)], o);
                Array.Clear(_frameTruePeaks);
                double peak = FindPeak(_frameTruePeaks, o);
                for (int c = 0; c < _channels; c++)
                {
                    peak = CMath.FFMax(peak, _truePeaks[c]);
                    _truePeaks[c] = CMath.FFMax(_truePeaks[c], _frameTruePeaks[c]);
                }
                _truePeak = DbFs(peak);
            }
            if (_sampleMode) _samplePeak = DbFs(FindPeak(_samplePeaks, _in.AsSpan(0, n * _channels)));
        }
        int rate = In.SampleRate, step = rate / 10;
        while (_index < n)
        {
            int count = Math.Min(n - _index, Math.Min(_i400.Size - _i400.Pos, _i3000.Size - _i3000.Pos));
            if (step > _count) count = Math.Min(count, step - _count);
            Accumulate(_index, _index + count);
            _index += count;
            if ((_count += count) != step) continue;
            long pts = unchecked(f.Pts + MathUtil.RescaleQ(_index - 1, new(1, rate), Outputs[_audio]!.TimeBase));
            _count = 0;
            double p400 = Measure(_i400, _i400.Size, out double m), p3000 = Measure(_i3000, _i3000.Size, out double s);
            Update(p400, m, p3000, s);
            if (_channels == 1 && _dualMono)
            {
                m -= _panLaw;
                s -= _panLaw;
            }
            if (_video)
            {
                Again();
                Send(0, Draw(m, s, pts));
                return;
            }
            if (_metadata)
            {
                var d = f.Metadata ??= [];
                d["lavfi.r128.M"] = CFormat.F(m, 3);
                d["lavfi.r128.S"] = CFormat.F(s, 3);
                d["lavfi.r128.I"] = CFormat.F(_integrated, 3);
                d["lavfi.r128.LRA"] = CFormat.F(_range, 3);
                d["lavfi.r128.LRA.low"] = CFormat.F(_lraLow, 3);
                d["lavfi.r128.LRA.high"] = CFormat.F(_lraHigh, 3);
                if (_sampleMode) Peaks(d, "sample", _samplePeaks);
                if (_trueMode) Peaks(d, "true", _truePeaks);
            }
            if (_level != LogLevel.Quiet && Log.IsEnabled(_level))
            {
                var b = new StringBuilder($"t: {CFormat.Time(pts, Out.TimeBase),-10} {Status(m, s)}");
                if (_sampleMode) Print(b, "SPK", _samplePeaks);
                if (_trueMode) Print(b, "FTPK", _frameTruePeaks);
                if (_trueMode) Print(b, "TPK", _truePeaks);
                Log.Write(_level, $"[{Instance} @ 0x0] {b}");
            }
        }
        _index = 0;
        _frame = null;
        Send(_audio, f);
    }

    private static void Print(StringBuilder b, string name, double[] peaks)
    {
        b.Append($"  {name}:");
        foreach (double p in peaks) b.Append($" {CFormat.F(DbFs(p), 1),5}");
        b.Append(" dBFS");
    }

    protected override bool Activate()
    {
        _frame ??= _block > 0 ? TakeSamples(0, _block) : TakeFrame(0);
        if (_frame is { } f)
        {
            Process(f);
            return true;
        }
        if (Ended(0, out long pts)) for (int i = 0; i < Outputs.Length; i++) SendEof(i, Rescale(pts, In.TimeBase, Outputs[i]!.TimeBase));
        return false;
    }

    public override void Dispose()
    {
        if (_channels > 0 && Log.IsEnabled(LogLevel.Info))
        {
            if (_channels == 1 && _dualMono)
            {
                _i400.RelThreshold -= _panLaw;
                _i3000.RelThreshold -= _panLaw;
                _lraLow -= _panLaw;
                _lraHigh -= _panLaw;
            }
            static string F(double v) => CFormat.F(v, 1).PadLeft(5);
            Info($"Summary:\n\n  Integrated loudness:\n    I:         {F(_integrated)} LUFS\n    Threshold: {F(_i400.RelThreshold)} LUFS\n\n  Loudness range:\n    LRA:       {F(_range)} LU\n" +
                $"    Threshold: {F(_i3000.RelThreshold)} LUFS\n    LRA low:   {F(_lraLow)} LUFS\n    LRA high:  {F(_lraHigh)} LUFS" +
                (_sampleMode ? $"\n\n  Sample peak:\n    Peak:      {F(_samplePeak)} dBFS" : "") + (_trueMode ? $"\n\n  True peak:\n    Peak:      {F(_truePeak)} dBFS" : ""));
        }
        base.Dispose();
    }
}

public sealed class ReplayGainFilter : ActivateAudioFilter
{
    /// <summary>Sample rate, then the coefficients b and a of the Yule-Walker filter and b and a of the Butterworth filter.</summary>
    private static readonly double[][] s_tables =
    [
        [192000,
            0.01184742123123, -0.04631092400086, 0.06584226961238, -0.02165588522478, -0.05656260778952, 0.08607493592760, -0.03375544339786, -0.04216579932754, 0.06416711490648, -0.03444708260844, 0.00697275872241,
            1.00000000000000, -5.24727318348167, 10.60821585192244, -8.74127665810413, -1.33906071371683, 8.07972882096606, -5.46179918950847, 0.54318070652536, 0.87450969224280, -0.34656083539754, 0.03034796843589,
            0.99653501465135, -1.99307002930271, 0.99653501465135, 1.00000000000000, -1.99305802314321, 0.99308203546221],
        [176400,
            0.00268568524529, -0.00852379426080, 0.00852704191347, 0.00146116310295, -0.00950855828762, 0.00625449515499, 0.00116183868722, -0.00362461417136, 0.00203961000134, -0.00050664587933, 0.00004327455427,
            1.00000000000000, -5.57512782763045, 12.44291056065794, -12.87462799681221, 3.08554846961576, 6.62493459880692, -7.07662766313248, 2.51175542736441, 0.06731510802735, -0.24567753819213, 0.03961404162376,
            0.99622916581118, -1.99245833162236, 0.99622916581118, 1.00000000000000, -1.99244411238133, 0.99247255086339],
        [144000,
            0.00639682359450, -0.02556437970955, 0.04230854400938, -0.03722462201267, 0.01718514827295, 0.00610592243009, -0.03065965747365, 0.04345745003539, -0.03298592681309, 0.01320937236809, -0.00220304127757,
            1.00000000000000, -6.14814623523425, 15.80002457141566, -20.78487587686937, 11.98848552310315, 3.36462015062606, -10.22419868359470, 6.65599702146473, -1.67141861110485, -0.05417956536718, 0.07374767867406,
            0.99538268958706, -1.99076537917413, 0.99538268958706, 1.00000000000000, -1.99074405950505, 0.99078669884321],
        [128000,
            0.00553120584305, -0.02112620545016, 0.03549076243117, -0.03362498312306, 0.01425867248183, 0.01344686928787, -0.03392770787836, 0.03464136459530, -0.02039116051549, 0.00667420794705, -0.00093763762995,
            1.00000000000000, -6.14581710839925, 16.04785903675838, -22.19089131407749, 15.24756471580286, -0.52001440400238, -8.00488641699940, 6.60916094768855, -2.37856022810923, 0.33106947986101, 0.00459820832036,
            0.99480702681278, -1.98961405362557, 0.99480702681278, 1.00000000000000, -1.98958708647324, 0.98964102077790],
        [112000,
            0.00528778718259, -0.01893240907245, 0.03185982561867, -0.02926260297838, 0.00715743034072, 0.01985743355827, -0.03222614850941, 0.02565681978192, -0.01210662313473, 0.00325436284541, -0.00044173593001,
            1.00000000000000, -6.24932108456288, 17.42344320538476, -27.86819709054896, 26.79087344681326, -13.43711081485123, -0.66023612948173, 6.03658091814935, -4.24926577030310, 1.40829268709186, -0.19480852628112,
            0.99406737810867, -1.98813475621734, 0.99406737810867, 1.00000000000000, -1.98809955990514, 0.98816995252954],
        [96000,
            0.00588138296683, -0.01613559730421, 0.02184798954216, -0.01742490405317, 0.00464635643780, 0.01117772513205, -0.02123865824368, 0.01959354413350, -0.01079720643523, 0.00352183686289, -0.00063124341421,
            1.00000000000000, -5.97808823642008, 16.21362507964068, -25.72923730652599, 25.40470663139513, -14.66166287771134, 2.81597484359752, 2.51447125969733, -2.23575306985286, 0.75788151036791, -0.10078025199029,
            0.99308203517541, -1.98616407035082, 0.99308203517541, 1.00000000000000, -1.98611621154089, 0.98621192916075],
        [88200,
            0.02667482047416, -0.11377479336097, 0.23063167910965, -0.30726477945593, 0.33188520686529, -0.33862680249063, 0.31807161531340, -0.23730796929880, 0.12273894790371, -0.03840017967282, 0.00549673387936,
            1.00000000000000, -6.31836451657302, 18.31351310801799, -31.88210014815921, 36.53792146976740, -28.23393036467559, 14.24725258227189, -4.04670980012854, 0.18865757280515, 0.25420333563908, -0.06012333531065,
            0.99247255046129, -1.98494510092259, 0.99247255046129, 1.00000000000000, -1.98488843762335, 0.98500176422183],
        [64000,
            0.02613056568174, -0.08128786488109, 0.14937282347325, -0.21695711675126, 0.25010286673402, -0.23162283619278, 0.17424041833052, -0.10299599216680, 0.04258696481981, -0.00977952936493, 0.00105325558889,
            1.00000000000000, -5.73625477092119, 16.15249794355035, -29.68654912464508, 39.55706155674083, -39.82524556246253, 30.50605345013009, -17.43051772821245, 7.05154573908017, -1.80783839720514, 0.22127840210813,
            0.98964101933472, -1.97928203866944, 0.98964101933472, 1.00000000000000, -1.97917472731009, 0.97938935002880],
        [56000,
            0.03144914734085, -0.06151729206963, 0.08066788708145, -0.09737939921516, 0.08943210803999, -0.06989984672010, 0.04926972841044, -0.03161257848451, 0.01456837493506, -0.00316015108496, 0.00132807215875,
            1.00000000000000, -4.87377313090032, 12.03922160140209, -20.10151118381395, 25.10388534415171, -24.29065560815903, 18.27158469090663, -10.45249552560593, 4.30319491872003, -1.13716992070185, 0.14510733527035,
            0.98816995007392, -1.97633990014784, 0.98816995007392, 1.00000000000000, -1.97619994516973, 0.97647985512594],
        [48000,
            0.03857599435200, -0.02160367184185, -0.00123395316851, -0.00009291677959, -0.01655260341619, 0.02161526843274, -0.02074045215285, 0.00594298065125, 0.00306428023191, 0.00012025322027, 0.00288463683916,
            1.00000000000000, -3.84664617118067, 7.81501653005538, -11.34170355132042, 13.05504219327545, -12.28759895145294, 9.48293806319790, -5.87257861775999, 2.75465861874613, -0.86984376593551, 0.13919314567432,
            0.98621192462708, -1.97242384925416, 0.98621192462708, 1.00000000000000, -1.97223372919527, 0.97261396931306],
        [44100,
            0.05418656406430, -0.02911007808948, -0.00848709379851, -0.00851165645469, -0.00834990904936, 0.02245293253339, -0.02596338512915, 0.01624864962975, -0.00240879051584, 0.00674613682247, -0.00187763777362,
            1.00000000000000, -3.47845948550071, 6.36317777566148, -8.54751527471874, 9.47693607801280, -8.81498681370155, 6.85401540936998, -4.39470996079559, 2.19611684890774, -0.75104302451432, 0.13149317958808,
            0.98500175787242, -1.97000351574484, 0.98500175787242, 1.00000000000000, -1.96977855582618, 0.97022847566350],
        [37800,
            0.08717879977844, -0.01000374016172, -0.06265852122368, -0.01119328800950, -0.00114279372960, 0.02081333954769, -0.01603261863207, 0.01936763028546, 0.00760044736442, -0.00303979112271, -0.00075088605788,
            1.00000000000000, -2.62816311472146, 3.53734535817992, -3.81003448678921, 3.91291636730132, -3.53518605896288, 2.71356866157873, -1.86723311846592, 1.12075382367659, -0.48574086886890, 0.11330544663849,
            0.98252400815195, -1.96504801630391, 0.98252400815195, 1.00000000000000, -1.96474258269041, 0.96535344991740],
        [32000,
            0.15457299681924, -0.09331049056315, -0.06247880153653, 0.02163541888798, -0.05588393329856, 0.04781476674921, 0.00222312597743, 0.03174092540049, -0.01390589421898, 0.00651420667831, -0.00881362733839,
            1.00000000000000, -2.37898834973084, 2.84868151156327, -2.64577170229825, 2.23697657451713, -1.67148153367602, 1.00595954808547, -0.45953458054983, 0.16378164858596, -0.05032077717131, 0.02347897407020,
            0.97938932735214, -1.95877865470428, 0.97938932735214, 1.00000000000000, -1.95835380975398, 0.95920349965459],
        [24000,
            0.30296907319327, -0.22613988682123, -0.08587323730772, 0.03282930172664, -0.00915702933434, -0.02364141202522, -0.00584456039913, 0.06276101321749, -0.00000828086748, 0.00205861885564, -0.02950134983287,
            1.00000000000000, -1.61273165137247, 1.07977492259970, -0.25656257754070, -0.16276719120440, -0.22638893773906, 0.39120800788284, -0.22138138954925, 0.04500235387352, 0.02005851806501, 0.00302439095741,
            0.97531843204928, -1.95063686409857, 0.97531843204928, 1.00000000000000, -1.95002759149878, 0.95124613669835],
        [22050,
            0.33642304856132, -0.25572241425570, -0.11828570177555, 0.11921148675203, -0.07834489609479, -0.00469977914380, -0.00589500224440, 0.05724228140351, 0.00832043980773, -0.01635381384540, -0.01760176568150,
            1.00000000000000, -1.49858979367799, 0.87350271418188, 0.12205022308084, -0.80774944671438, 0.47854794562326, -0.12453458140019, -0.04067510197014, 0.08333755284107, -0.04237348025746, 0.02977207319925,
            0.97316523498161, -1.94633046996323, 0.97316523498161, 1.00000000000000, -1.94561023566527, 0.94705070426118],
        [18900,
            0.38524531015142, -0.27682212062067, -0.09980181488805, 0.09951486755646, -0.08934020156622, -0.00322369330199, -0.00110329090689, 0.03784509844682, 0.01683906213303, -0.01147039862572, -0.01941767987192,
            1.00000000000000, -1.29708918404534, 0.90399339674203, -0.29613799017877, -0.42326645916207, 0.37934887402200, -0.37919795944938, 0.23410283284785, -0.03892971758879, 0.00403009552351, 0.03640166626278,
            0.96535326815829, -1.93070653631658, 0.96535326815829, 1.00000000000000, -1.92950577983524, 0.93190729279793],
        [16000,
            0.44915256608450, -0.14351757464547, -0.22784394429749, -0.01419140100551, 0.04078262797139, -0.12398163381748, 0.04097565135648, 0.10478503600251, -0.01863887810927, -0.03193428438915, 0.00541907748707,
            1.00000000000000, -0.62820619233671, 0.29661783706366, -0.37256372942400, 0.00213767857124, -0.42029820170918, 0.22199650564824, 0.00613424350682, 0.06747620744683, 0.05784820375801, 0.03222754072173,
            0.96454515552826, -1.92909031105652, 0.96454515552826, 1.00000000000000, -1.92783286977036, 0.93034775234268],
        [12000,
            0.56619470757641, -0.75464456939302, 0.16242137742230, 0.16744243493672, -0.18901604199609, 0.30931782841830, -0.27562961986224, 0.00647310677246, 0.08647503780351, -0.03788984554840, -0.00588215443421,
            1.00000000000000, -1.04800335126349, 0.29156311971249, -0.26806001042947, 0.00819999645858, 0.45054734505008, -0.33032403314006, 0.06739368333110, -0.04784254229033, 0.01639907836189, 0.01807364323573,
            0.96009142950541, -1.92018285901082, 0.96009142950541, 1.00000000000000, -1.91858953033784, 0.92177618768381],
        [11025,
            0.58100494960553, -0.53174909058578, -0.14289799034253, 0.17520704835522, 0.02377945217615, 0.15558449135573, -0.25344790059353, 0.01628462406333, 0.06920467763959, -0.03721611395801, -0.00749618797172,
            1.00000000000000, -0.51035327095184, -0.31863563325245, -0.20256413484477, 0.14728154134330, 0.38952639978999, -0.23313271880868, -0.05246019024463, -0.02505961724053, 0.02442357316099, 0.01818801111503,
            0.95856916599601, -1.91713833199203, 0.95856916599601, 1.00000000000000, -1.91542108074780, 0.91885558323625],
        [8000,
            0.53648789255105, -0.42163034350696, -0.00275953611929, 0.04267842219415, -0.10214864179676, 0.14590772289388, -0.02459864859345, -0.11202315195388, -0.04060034127000, 0.04788665548180, -0.02217936801134,
            1.00000000000000, -0.25049871956020, -0.43193942311114, -0.03424681017675, -0.04678328784242, 0.26408300200955, 0.15113130533216, -0.17556493366449, -0.18823009262115, 0.05477720428674, 0.04704409688120,
            0.94597685600279, -1.89195371200558, 0.94597685600279, 1.00000000000000, -1.88903307939452, 0.89487434461664],
    ];

    private readonly uint[] _histogram = new uint[12000];
    private readonly Samples<float> _s = new();
    private float[] _t = [];
    private float _peak;
    private double[] _table = [];
    private readonly History _yule = new(10, 1), _butter = new(2, 23);

    /// <summary>
    /// A stereo IIR filter. As in C, the histories are 256 values that are moved down when full and are cleared when their end is almost silent.
    /// They are held as pairs of double, which the sums need.
    /// </summary>
    private sealed class History(int taps, int offset)
    {
        private readonly Vector128<double>[] _a = new Vector128<double>[128], _b = new Vector128<double>[128], _ca = new Vector128<double>[taps], _cb = new Vector128<double>[taps];
        private int _i = taps;

        public void Run(double[] table, ReadOnlySpan<float> s, Span<float> d)
        {
            int i = _i, order = _ca.Length;
            bool loud = false;
            for (int k = i - order; k < i; k++) loud |= Vector128.GreaterThanAny(Vector128.Max(Vector128.Abs(_a[k]), Vector128.Abs(_b[k])), Vector128.Create((double)1e-10f));
            if (!loud)
            {
                Array.Clear(_a);
                Array.Clear(_b);
            }
            for (int k = 0; k < order; k++) (_ca[k], _cb[k]) = (Vector128.Create(table[offset + 2 * order + 1 - k]), Vector128.Create(table[offset + order - k]));
            var first = Vector128.Create(table[offset]);
            d = d[..s.Length];
            for (; s.Length >= 2 && d.Length >= 2; s = s[2..], d = d[2..])
            {
                ReadOnlySpan<Vector128<double>> ha = _a.AsSpan(i - order, order), hb = _b.AsSpan(i - order, order), ca = _ca.AsSpan(0, ha.Length), cb = _cb.AsSpan(0, ha.Length);
                hb = hb[..ha.Length];
                var x = _b[i] = Vector128.Create((double)s[0], s[1]);
                x *= first;
                for (int k = ha.Length - 1; k >= 0; k--) x += hb[k] * cb[k] - ha[k] * ca[k];
                (d[0], d[1]) = ((float)x[0], (float)x[1]);
                _a[i] = Vector128.Create((double)d[0], d[1]);
                if (++i == 128)
                {
                    _a.AsSpan(128 - order).CopyTo(_a);
                    _b.AsSpan(128 - order).CopyTo(_b);
                    i = order;
                }
            }
            _i = i;
        }
    }

    protected internal override bool MetadataOnly => true;

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.Flt);
        SetLayouts(ChannelLayout.Default(2));
        Span<int> rates = stackalloc int[s_tables.Length];
        for (int i = 0; i < rates.Length; i++) rates[i] = (int)s_tables[i][0];
        SetSampleRates(rates);
    }

    protected internal override void ConfigureInput(Link link) => _table = Array.Find(s_tables, t => (int)t[0] == link.SampleRate)!;

    protected override bool Activate()
    {
        if (TakeSamples(0, In.SampleRate / 20) is not { } f)
        {
            if (Ended(0) && !Out.Eof)
            {
                Finish();
                ForwardStatus();
            }
            return false;
        }
        _s.Load(f);
        var s = (ReadOnlySpan<float>)_s.Span(0);
        float peak = 0;
        foreach (float v in s)
            if (v > peak) peak = v;
            else if (-v > peak) peak = -v;
        _peak = CMath.FFMax(peak, _peak);
        if (_t.Length < s.Length) _t = new float[s.Length];
        var t = _t.AsSpan(0, s.Length);
        _yule.Run(_table, s, t);
        _butter.Run(_table, t, t);
        double sum = 1e-16;
        for (int i = 0; i + 1 < t.Length; i += 2) sum += t[i] * t[i] + t[i + 1] * t[i + 1];
        double level = Math.Floor(100 * (10 * Math.Log10(sum / f.SampleCount) + 90.0 - 3.0));
        _histogram[(int)Math.Clamp(CMath.LlRint(level), 0, _histogram.Length - 1)]++;
        Send(0, f);
        return true;
    }

    private void Finish()
    {
        uint loud = 0, total = 0;
        foreach (uint v in _histogram) total += v;
        int i = _histogram.Length - 1;
        for (; i >= 0; i--) if ((loud += _histogram[i]) * 20 >= total) break;
        float gain = Math.Clamp((float)(64.54 - i / 100.0), -24f, 64f);
        Info($"track_gain = {(gain >= 0 ? "+" : "")}{CFormat.F(gain, 2)} dB");
        Info($"track_peak = {CFormat.F(_peak)}");
    }
}
