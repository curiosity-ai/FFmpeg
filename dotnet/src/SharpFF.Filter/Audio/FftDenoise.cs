// Port of libavfilter/af_afftdn.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Text;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Filter;

public sealed class FftDenoiseFilter : ActivateAudioFilter
{
    private const int Solve = 5, Bands = 15;
    private const double C = 2.30258509299404568402 * 0.1, Scale = 1L << 23;

    private abstract class Channel
    {
        public readonly double[] BandNoise = new double[Bands], AutoVar = new double[Bands], Norm = new double[Bands], Avr = new double[Bands], Avi = new double[Bands], Var = new double[Bands];
        public double[] Amt = [], BandAmt = [], BandExcit = [], Gain = [], Smoothed = [], Prior = [], PriorExcit = [], Clean = [], Noisy = [], Out = [], Spread = [], AbsVar = [], RelVar = [], MinAbsVar = [];
        public double Reduction, LastReduction, Floor, LastFloor, Residual, LastResidual, MaxGain, MaxVar, GainScale;

        /// <summary>Moves the window on and appends the samples of a frame.</summary>
        public abstract void Append(Frame f, int c, int advance);
        /// <summary>The windowed samples into the frequency domain.</summary>
        public abstract void Forward(double[] window);
        public abstract void Magnitudes(Span<double> mag);
        public abstract void Inverse(double[] window);
        public abstract (double Re, double Im, double Power) Bin(int i);
        public abstract void Write(Frame f, int c, int mode);
    }

    private sealed class Channel<T>(int window, int n) : Channel where T : struct, IBinaryFloatingPointIeee754<T>
    {
        private readonly ExactRdft<T> _fft = new(n, false), _ifft = new(n, true);
        private readonly T[] _win = new T[window], _time = new T[n], _freq = new T[2 * n + 2], _io = new T[window], _gains = new T[n];

        public override void Append(Frame f, int c, int advance)
        {
            int k = window - advance, count = f.SampleCount;
            _win.AsSpan(advance).CopyTo(_win);
            Samples<T>.Read(f.AudioData(c), _win, k, count);
            _win.AsSpan(k + count).Clear();
        }

        public override void Forward(double[] w)
        {
            for (int i = 0; i < w.Length; i++) _time[i] = T.CreateTruncating(w[i] * double.CreateTruncating(_win[i]) * Scale);
            _time.AsSpan(w.Length).Clear();
            _fft.Transform(_time, _freq);
        }

        public override void Magnitudes(Span<double> mag)
        {
            SpectrumMath.Magnitudes<T>(_freq, mag);
        }

        public override (double, double, double) Bin(int i)
        {
            T re = _freq[2 * i], im = _freq[2 * i + 1];
            return (double.CreateTruncating(re), double.CreateTruncating(im), double.CreateTruncating(re * re + im * im));
        }

        public override void Inverse(double[] w)
        {
            int i = 0;
            if (typeof(T) == typeof(float))
            {
                Span<T> gains = _gains.AsSpan(0, Smoothed.Length);
                for (; i <= gains.Length - 8; i += 8)
                    Vector256.Narrow(Vector256.Create(Smoothed.AsSpan(i, 4)), Vector256.Create(Smoothed.AsSpan(i + 4, 4))).As<float, T>().CopyTo(gains.Slice(i, 8));
                for (int k = 0; k < i; k += 4)
                {
                    var g = Vector256.Shuffle(Vector128.Create<T>(gains.Slice(k, 4)).AsSingle().ToVector256(), Vector256.Create(0, 0, 1, 1, 2, 2, 3, 3));
                    var d = _freq.AsSpan(2 * k, 8);
                    (Vector256.Create<T>(d).AsSingle() * g).As<float, T>().CopyTo(d);
                }
            }
            for (; i < Smoothed.Length; i++)
            {
                T g = T.CreateTruncating(Smoothed[i]);
                _freq[2 * i] *= g;
                _freq[2 * i + 1] *= g;
            }
            _ifft.Transform(_freq, _time);
            i = 0;
            if (typeof(T) == typeof(float))
                for (; i <= w.Length - 4; i += 4)
                {
                    var d = Out.AsSpan(i, 4);
                    var t = Vector256.WidenLower(Vector128.Create(_time.AsSpan(i, 4)).AsSingle().ToVector256());
                    (Vector256.Create<double>(d) + Vector256.Create(w.AsSpan(i, 4)) * t * (1 / Scale)).CopyTo(d);
                }
            for (; i < w.Length; i++) Out[i] += w[i] * double.CreateTruncating(_time[i]) / Scale;
        }

        public override void Write(Frame f, int c, int mode)
        {
            int k = f.SampleCount;
            if (mode == 0)
            {
                Samples<T>.Write(_win, 0, k, f.AudioData(c));
                return;
            }
            for (int i = 0; i < k; i++) _io[i] = T.CreateTruncating(mode == 1 ? Out[i] : double.CreateTruncating(_win[i]) - Out[i]);
            Samples<T>.Write(_io, 0, k, f.AudioData(c));
        }
    }

    private float _rate, _ratio, _floorOffset;
    private bool _trackNoise, _trackResidual, _sampling;
    private int _smooth, _link, _outMode, _sampleMode, _sampleBlocks, _fftLength, _bins, _window, _advance, _bandCount, _noiseBands;
    private readonly int[] _centre = new int[Bands], _edge = new int[Bands + 2];
    private readonly double[] _a = new double[Solve * Solve], _vb = new double[Solve], _b = new double[Solve * Bands], _c = new double[Solve * Bands];
    private int[] _bin2band = [];
    private double[] _win = [], _alpha = [], _beta = [];
    private double _floor, _sampleFloor;
    private Channel[] _ch = [];
    private long _sent;

    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP, SampleFormat.DblP);

    protected internal override void Init() => _sampleMode = Options.I("sample_noise");

    protected override bool OnCommand(string cmd, string arg)
    {
        if (!Options.SetRuntime(Name, cmd, arg)) return false;
        if (cmd is "sample_noise" or "sn")
        {
            _sampleMode = Options.I("sample_noise");
            return true;
        }
        Load();
        return true;
    }

    private void Load()
    {
        (_ratio, _floorOffset, _trackNoise, _trackResidual) = (Options.F("adaptivity"), Options.F("floor_offset"), Options.B("track_noise"), Options.B("track_residual"));
        (_smooth, _link, _outMode) = (Options.I("gain_smooth"), Options.I("noise_link"), Options.I("output_mode"));
        foreach (var ch in _ch)
        {
            (ch.Reduction, ch.Floor, ch.Residual) = (Options.F("noise_reduction"), Options.F("noise_floor"), Options.F("residual_floor"));
            SetParameters(ch, true);
        }
    }

    // ----- noise profile -----

    private double ProfileNoise(int band, double a, double b, double c)
    {
        static double Db(double d) => 10.0 * Math.Log(1.0 + d * d) / 2.30258509299404568402;
        return -Db(a / _centre[band]) + Db(b / _centre[band]) - Db(_centre[band] / c);
    }

    private void SolveVector()
    {
        for (int i = 0; i < Solve - 1; i++)
            for (int j = i + 1; j < Solve; j++) _vb[j] -= _a[j + i * Solve] * _vb[i];
        _vb[Solve - 1] /= _a[Solve * Solve - 1];
        for (int i = Solve - 2; i >= 0; i--)
        {
            double d = _vb[i];
            for (int j = i + 1; j < Solve; j++) d -= _a[i + j * Solve] * _vb[j];
            _vb[i] = d / _a[i + i * Solve];
        }
    }

    private void Fit(ReadOnlySpan<double> noise)
    {
        for (int j = 0, i = 0; j < Solve; j++)
        {
            double sum = 0;
            for (int k = 0; k < Bands; k++) sum += _b[i++] * noise[k];
            _vb[j] = sum;
        }
        SolveVector();
    }

    private double BandNoise(Channel ch, int band)
    {
        if (band < Bands) return ch.BandNoise[band];
        Fit(ch.BandNoise);
        double f = 0.5 * _rate / _centre[Bands - 1], sum = 0, product = 1;
        f = 15.0 + Math.Log(f / 1.5) / Math.Log(1.5);
        for (int j = 0; j < Solve; j++)
        {
            sum += product * _vb[j];
            product *= f;
        }
        return sum;
    }

    private static void ReduceMean(Span<double> v)
    {
        double mean = 0;
        foreach (double x in v) mean += x;
        mean /= Bands;
        foreach (ref double x in v) x -= mean;
    }

    private void SetParameters(Channel ch, bool autoVar)
    {
        ch.LastFloor = ch.Floor;
        if (_trackResidual) ch.LastFloor = FMath<double>.Max(ch.LastFloor, ch.Residual);
        ch.MaxVar = _floor * Math.Exp((100.0 + ch.LastFloor) * C);
        if (autoVar) AutoVar(ch);
        if (_trackResidual)
        {
            ch.LastResidual = ch.Residual;
            ch.LastReduction = FMath<double>.Max(ch.LastFloor - ch.LastResidual + 100.0, 0);
        }
        else
        {
            ch.LastReduction = ch.Reduction;
            ch.LastResidual = Math.Clamp(ch.LastFloor - ch.LastReduction, -80, -20);
        }
        ch.MaxGain = Math.Exp(ch.LastReduction * (0.5 * C));
        ch.GainScale = 1.0 / (ch.MaxGain * ch.MaxGain);
        SetBands(ch);
        for (int i = 0; i < _bins; i++)
        {
            ch.AbsVar[i] = FMath<double>.Max(ch.MaxVar * ch.RelVar[i], 1.0);
            ch.MinAbsVar[i] = ch.GainScale * ch.AbsVar[i];
        }
    }

    private void AutoVar(Channel ch)
    {
        for (int i = 0; i < Bands; i++) ch.AutoVar[i] = ch.MaxVar * Math.Exp((ch.BandNoise[i] - 2.0) * C);
    }

    private void SetBands(Channel ch)
    {
        double noise = ch.BandNoise[0], d2 = 0, d5 = 0;
        int i = 0, j = 0, k = 0;
        for (int m = 0; m < _bins; m++)
        {
            if (m == j)
            {
                i = j;
                d5 = noise;
                j = k >= Bands ? _bins : (int)(_fftLength * _centre[k] / _rate);
                d2 = j - i;
                noise = BandNoise(ch, k);
                k++;
            }
            ch.RelVar[m] = Math.Exp((d5 * ((j - m) / d2) + noise * ((m - i) / d2)) * C);
        }
        AutoVar(ch);
    }

    private void ReadCustom(Channel ch)
    {
        int i = 0;
        foreach (var a in Options.Str("band_noise").Split(['|', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            float v = (float)CScan.Strtod(Encoding.UTF8.GetBytes(a), out int n);
            if (n == 0 || i == Bands) break;
            ch.BandNoise[i++] = FMath<double>.Clip(v, -24, 24);
        }
    }

    private int BandEdge(int band)
    {
        long i = CMath.LlRint(band == Bands ? _centre[Bands - 1] * 1.224745 : _centre[band] / 1.224745);
        return (int)Math.Min((float)i, _rate / 2);
    }

    private static double Bark(double x)
    {
        double d = x / 7500.0;
        return 13.0 * Math.Atan(7.6E-4 * x) + 3.5 * Math.Atan(d * d);
    }

    protected internal override void ConfigureInput(Link link)
    {
        _rate = link.SampleRate;
        _advance = (int)(_rate / 80);
        if (_advance == 0) throw SharpFFException.InvalidArgument("afftdn: unsupported sample rate");
        _window = 3 * _advance;
        _fftLength = 1 << (32 - BitOperations.LeadingZeroCount((uint)_window));
        _bins = _fftLength / 2 + 1;
        _centre[0] = 80;
        for (int i = 1; i < Bands; i++)
        {
            int v = (int)CMath.LlRint(1.5 * _centre[i - 1] + 5.0);
            _centre[i] = v < 1000 ? 10 * (v / 10) : v < 5000 ? 50 * ((v + 20) / 50) : v < 15000 ? 100 * ((v + 45) / 100) : 1000 * ((v + 495) / 1000);
        }
        for (int j = 0; j < Solve; j++)
            for (int k = 0; k < Solve; k++)
            {
                double sum = 0;
                for (int m = 0; m < Bands; m++) sum += Math.Pow(m, j + k);
                _a[j + k * Solve] = sum;
            }
        for (int i = 0; i < Solve - 1; i++)
            for (int j = i + 1; j < Solve; j++)
            {
                double d = _a[j + i * Solve] /= _a[i + i * Solve];
                for (int k = i + 1; k < Solve; k++) _a[j + k * Solve] -= d * _a[i + k * Solve];
            }
        for (int j = 0; j < Solve; j++)
            for (int k = 0; k < Bands; k++) _c[k * Solve + j] = _b[j * Bands + k] = Math.Pow(k, j);
        double div = Options.F("band_multiplier");
        _bin2band = new int[_bins];
        for (int i = 0; i < _bins; i++) _bin2band[i] = (int)CMath.LlRint(div * Bark(0.5 * i * _rate / _fftLength));
        int bands = _bandCount = _bin2band[^1] + 1;
        (_alpha, _beta, _win) = (new double[bands], new double[bands], new double[_window]);

        // the same for all channels: how much each band masks the others
        double[] spread = new double[bands * bands], excit = new double[bands], prior = new double[bands];
        double p1 = Math.Pow(0.1, 2.5 / div), p2 = Math.Pow(0.1, 1.0 / div), min = Math.Pow(0.1, 2.5), max = Math.Pow(0.1, 1.0);
        for (int m = 0; m < bands; m++)
            for (int n = 0; n < bands; n++) spread[m * bands + n] = n < m ? Math.Pow(p2, m - n) : n > m ? Math.Pow(p1, n - m) : 1.0;
        foreach (int b in _bin2band) excit[b] += 1.0;
        for (int m = 0; m < bands; m++)
            for (int n = 0; n < bands; n++) prior[m] += spread[m * bands + n] * excit[n];
        for (int i = 0; i < bands; i++)
            excit[i] = FMath<double>.Clip(i < CMath.LlRint(12.0 * div) ? Math.Pow(0.1, 1.45 + 0.1 * i / div) : Math.Pow(0.1, 2.5 - 0.2 * (i / div - 14.0)), min, max);
        for (int i = 0; i < bands; i++)
            for (int k = 0; k < bands; k++) spread[i * bands + k] *= excit[i] / prior[i];

        double sar = _advance / _rate;
        for (int i = 0, j = 0; i < _bins; i++)
            if (_bin2band[i] > j)
            {
                double d6 = (i - 1) * _rate / _fftLength;
                _alpha[j] = Math.Exp(-sar / FMath<double>.Min(0.008 + 2.2 / d6, 0.03));
                _beta[j] = 1.0 - _alpha[j];
                j = _bin2band[i];
            }
        double wscale = Math.Sqrt(8.0 / (9.0 * _fftLength)), total = 0;
        for (int i = 0; i < _window; i++)
        {
            double d = Math.Sin(i * Math.PI / _window);
            d *= wscale * d;
            _win[i] = d;
            total += d * d;
        }
        _floor = (1L << 48) * Math.Exp(-23.025558369790467) * (0.5 * total);
        _sampleFloor = _floor * Math.Exp(4.144600506562284);

        _ch = new Channel[link.Layout.Channels];
        for (int c = 0; c < _ch.Length; c++)
        {
            Channel ch = _ch[c] = link.SampleFormat == SampleFormat.FltP ? new Channel<float>(_window, _fftLength) : new Channel<double>(_window, _fftLength);
            switch (Options.I("noise_type"))
            {
                case 1: for (int i = 0; i < Bands; i++) ch.BandNoise[i] = ProfileNoise(i, 50.0, 500.5, 2125.0); break;
                case 2: for (int i = 0; i < Bands; i++) ch.BandNoise[i] = ProfileNoise(i, 1.0, 500.0, 1.0E10); break;
                case 3: ReadCustom(ch); break;
            }
            ReduceMean(ch.BandNoise);
            ch.Spread = spread;
            (ch.PriorExcit, ch.BandExcit, ch.BandAmt, ch.Out) = ([.. prior], [.. excit], new double[bands], new double[_fftLength * 2]);
            (ch.Amt, ch.Gain, ch.Smoothed, ch.Prior, ch.Clean, ch.Noisy) = (new double[_bins], new double[_bins], new double[_bins], new double[_bins], new double[_bins], new double[_bins]);
            (ch.AbsVar, ch.RelVar, ch.MinAbsVar) = (new double[_bins], new double[_bins], new double[_bins]);
        }
        Load();
        _edge[0] = Math.Min(_fftLength, (int)(_fftLength * BandEdge(0) / _rate));
        for (int j = 1; j <= Bands; j++)
        {
            _edge[j] = Math.Min(_fftLength, (int)(_fftLength * BandEdge(j) / _rate));
            if (_edge[j] > CMath.LlRint(1.1 * _edge[j - 1])) _noiseBands++;
        }
    }

    // ----- sampling of a noise profile -----

    private void SampleBlock(Channel ch)
    {
        ch.Forward(_win);
        int edge = _edge[0], j = edge, k = 0, last = Math.Min(_fftLength, _edge[Bands]);
        double var = 0, avr = 0, avi = 0;
        void Add(int b)
        {
            if (b < 0) return;
            ch.Norm[b] += j - edge;
            ch.Avr[b] += avr;
            ch.Avi[b] += avi;
            ch.Var[b] += var;
        }
        for (int i = j; i <= last; i++)
        {
            if (i == j && i < last)
            {
                if (j > edge) Add(k - 1);
                k++;
                edge = j;
                j = _edge[k];
                if (k == Bands) j++;
                var = avr = avi = 0;
            }
            var (re, im, power) = ch.Bin(i);
            avr += re;
            avi += im;
            var += FMath<double>.Max(power, _sampleFloor);
        }
        Add(k - 1);
    }

    private void FinishSampling(Channel ch)
    {
        Span<double> t = stackalloc double[Bands];
        t.Clear();
        for (int i = 0; i < _noiseBands; i++)
        {
            ch.Avr[i] /= ch.Norm[i];
            ch.Avi[i] /= ch.Norm[i];
            ch.Var[i] /= ch.Norm[i];
            ch.Var[i] -= ch.Avr[i] * ch.Avr[i] + ch.Avi[i] * ch.Avi[i];
            ch.AutoVar[i] = ch.Var[i];
            t[i] = 10.0 * Math.Log10(ch.Var[i] / _floor) - 100.0;
        }
        for (int i = Math.Max(_noiseBands, 1); i < Bands; i++) t[i] = t[i - 1];
        Fit(t);
        for (int m = 0, i = 0; m < Bands; m++)
        {
            double sum = 0;
            for (int n = 0; n < Solve; n++) sum += _c[i++] * _vb[n];
            t[m] = sum;
        }
        ReduceMean(t);
        var log = new StringBuilder("bn=");
        for (int i = 0; i < Bands; i++)
        {
            ch.BandNoise[i] = FMath<double>.Clip(t[i], -24, 24);
            log.Append(CFormat.F(ch.BandNoise[i])).Append(' ');
        }
        Info(log.ToString());
        SetParameters(ch, true);
    }

    // ----- filtering -----

    private static double LimitGain(double a, double b) => a > 1.0 ? (b * a - 1.0) / (b + a - 2.0) : a < 1.0 ? (b * a - 2.0 * a + 1.0) / (b - a) : 1.0;

    private void Track(Channel ch)
    {
        double num = 0, den = 0, offset = 0;
        int size = 0;
        foreach (double v in ch.Noisy)
            if (v > _floor)
            {
                num += Math.Log(v);
                den += v;
                size++;
            }
        size = Math.Max(size, 1);
        den /= size;
        if (!(Math.Exp(num / size) / den > 0.8)) return;
        foreach (double v in ch.Noisy) offset = FMath<double>.Max(offset, Math.Abs(v - den));
        ch.Floor = 0.1 * FMath<double>.Clip(10.0 * Math.Log10(den) - 100.0 + _floorOffset * (offset / den), -90, -20) + ch.Floor * 0.9;
        SetParameters(ch, true);
    }

    private void Process(Channel ch)
    {
        ch.Forward(_win);
        double ratio = _sent > 0 ? _ratio : 1.0, rest = 1.0 - ratio;
        int n = _bins;
        Span<double> noisy = ch.Noisy.AsSpan(0, n), abs = ch.AbsVar.AsSpan(0, n), prior = ch.Prior.AsSpan(0, n), clean = ch.Clean.AsSpan(0, n), gain = ch.Gain.AsSpan(0, n), amt = ch.Amt.AsSpan(0, n);
        ch.Magnitudes(noisy);
        int from = 0;
        Vector256<double> one = Vector256.Create(1.0), vratio = Vector256.Create(ratio), vrest = Vector256.Create(rest);
        for (; from <= n - 4; from += 4)
        {
            var power = Vector256.Create<double>(noisy.Slice(from, 4));
            power *= power;
            Vector256<double> v = power / Vector256.Create<double>(abs.Slice(from, 4)), above = v - one;
            above = Vector256.ConditionalSelect(Vector256.GreaterThan(above, default), above, default);
            var w = vratio * Vector256.Create<double>(prior.Slice(from, 4)) + vrest * above;
            var g = w / (one + w);
            (v * (g * g)).CopyTo(prior.Slice(from, 4));
            (power * (g * g)).CopyTo(clean.Slice(from, 4));
            g.CopyTo(gain.Slice(from, 4));
        }
        for (int i = from; i < noisy.Length; i++)
        {
            double power = noisy[i] * noisy[i], v = power / abs[i];
            double w = ratio * prior[i] + rest * FMath<double>.Max(v - 1.0, 0.0), g = w / (1.0 + w);
            prior[i] = v * (g * g);
            clean[i] = power * (g * g);
            gain[i] = g;
        }
        if (_trackNoise) Track(ch);
        int bands = _bandCount;
        double[] excit = ch.BandExcit;
        Array.Clear(excit);
        for (int i = 0; i < n; i++) excit[_bin2band[i]] += clean[i];
        for (int i = 0; i < bands; i++) ch.PriorExcit[i] = excit[i] = FMath<double>.Max(excit[i], _alpha[i] * excit[i] + _beta[i] * ch.PriorExcit[i]);
        for (int j = 0; j < bands; j++)
        {
            double sum = 0;
            var row = ch.Spread.AsSpan(j * bands, bands);
            for (int k = 0; k < row.Length; k++) sum += row[k] * excit[k];
            ch.BandAmt[j] = sum;
        }
        for (int i = 0; i < n; i++) amt[i] = ch.BandAmt[_bin2band[i]];
        ReadOnlySpan<double> min = ch.MinAbsVar.AsSpan(0, n);
        for (from = 0; from <= n - 4; from += 4)
        {
            Vector256<double> a = Vector256.Create<double>(gain.Slice(from, 4)), m = Vector256.Create<double>(amt.Slice(from, 4)), s = Vector256.Create<double>(abs.Slice(from, 4));
            var b = Vector256.ConditionalSelect(Vector256.GreaterThan(m, Vector256.Create(min.Slice(from, 4))), Vector256.Sqrt(s / m), Vector256.Create(ch.MaxGain));
            // both quotients of LimitGain at once
            Vector256<double> above = Vector256.GreaterThan(a, one), ba = b * a, two = one + one;
            var x = Vector256.ConditionalSelect(above, ba - one, ba - two * a + one) / Vector256.ConditionalSelect(above, b + a - two, b - a);
            x = Vector256.ConditionalSelect(above | Vector256.LessThan(a, one), x, one);
            Vector256.ConditionalSelect(Vector256.GreaterThan(m, s), one, x).CopyTo(gain.Slice(from, 4));
        }
        for (int i = from; i < n; i++)
            if (amt[i] > abs[i]) gain[i] = 1.0;
            else gain[i] = LimitGain(gain[i], amt[i] > ch.MinAbsVar[i] ? Math.Sqrt(abs[i] / amt[i]) : ch.MaxGain);
        gain.CopyTo(ch.Smoothed);
        for (int i = _smooth; _smooth > 0 && i < n - _smooth; i++)
        {
            double centre = gain[i], num = 0, den = 0;
            foreach (double g in gain.Slice(i - _smooth, 2 * _smooth + 1))
            {
                double d = 1.0 - Math.Abs(g - centre);
                num += g * d;
                den += d;
            }
            ch.Smoothed[i] = num / den;
        }
        ch.Inverse(_win);
    }

    protected override bool Activate()
    {
        if (TakeSamples(0, _advance) is not { } f)
        {
            ForwardStatus();
            return false;
        }
        for (int c = 0; c < _ch.Length; c++) _ch[c].Append(f, c, _advance);
        if (_trackNoise) LinkFloors();
        if (_sampleMode == 1)
        {
            foreach (var ch in _ch)
            {
                Array.Clear(ch.Norm);
                Array.Clear(ch.Avr);
                Array.Clear(ch.Avi);
                Array.Clear(ch.Var);
            }
            (_sampleMode, _sampling, _sampleBlocks) = (0, true, 0);
        }
        if (_sampling)
        {
            foreach (var ch in _ch) SampleBlock(ch);
            _sampleBlocks++;
        }
        if (_sampleMode == 2)
        {
            if (_sampleBlocks > 0) foreach (var ch in _ch) FinishSampling(ch);
            (_sampleMode, _sampling, _sampleBlocks) = (0, false, 0);
        }
        foreach (var ch in _ch) Process(ch);
        var o = AudioUtil.Target(this, f, out bool same);
        int mode = Enabled ? _outMode : 0;
        for (int c = 0; c < _ch.Length; c++)
        {
            _ch[c].Write(o, c, mode);
            var d = _ch[c].Out.AsSpan(0, _window);
            d[_advance..].CopyTo(d);
            d[(_window - _advance)..].Clear();
        }
        if (!same) Graph.Recycle(f);
        _sent++;
        Send(0, o);
        return true;
    }

    private void LinkFloors()
    {
        double sum = 0, min = double.MaxValue, max = double.MinValue;
        foreach (var ch in _ch)
        {
            sum += ch.Floor;
            max = FMath<double>.Max(max, ch.Floor);
            min = FMath<double>.Min(min, ch.Floor);
        }
        foreach (var ch in _ch)
        {
            ch.Floor = _link switch { 1 => min, 2 => max, 3 => sum / _ch.Length, _ => ch.Floor };
            if (ch.Floor != ch.LastFloor) SetParameters(ch, false);
        }
    }
}
