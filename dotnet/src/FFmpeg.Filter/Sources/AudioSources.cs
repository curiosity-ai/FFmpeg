// Port of libavfilter/asrc_sine.c and asrc_anullsrc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public sealed class SineSource : SourceFilter
{
    private const int LogPeriod = 15, Amplitude = 4095, AmplitudeShift = 3;

    private struct Sampling
    {
        public uint Phi;
        private uint _dphi;
        private int _phiRem, _dphiRem, _dphiDen;

        public Sampling(double frequency, int rate)
        {
            int maxDen = int.MaxValue / rate;
            frequency %= rate;
            var r = Rational.FromDouble(frequency % 1.0, maxDen);
            int den = Math.Min(r.Den, maxDen);
            double step = Math.ScaleB(frequency, 32) / rate;
            _dphi = (uint)step;
            _dphiDen = den * rate;
            _dphiRem = (int)Math.Round((step - _dphi) * _dphiDen, MidpointRounding.AwayFromZero);
            if (_dphiRem >= _dphiDen)
            {
                _dphi++;
                _dphiRem = 0;
            }
            _phiRem = (-_dphiDen - 1) / 2;
        }

        public void Advance()
        {
            Phi += _dphi;
            _phiRem += _dphiRem;
            if (_phiRem >= 0)
            {
                _phiRem -= _dphiDen;
                Phi++;
            }
        }
    }

    private static readonly short[] s_sin = MakeTable();
    private readonly double[] _v = new double[4];
    private int _rate;
    private long _duration, _pts;
    private Sampling _signal, _beep;
    private int _beepPeriod, _beepIndex, _beepLength;
    private Expr _samples = null!;

    public SineSource() => (InputTypes, OutputTypes) = ([], [MediaType.Audio]);

    private static short[] MakeTable()
    {
        var sin = new short[1 << LogPeriod];
        const int half = 1 << LogPeriod - 2;
        const uint ampls = Amplitude << AmplitudeShift;
        const ulong unit2 = (ulong)(ampls * ampls) << 32;
        sin[half] = (short)ampls;
        for (int step = half; step > 1; step /= 2)
        {
            uint k = 0x10000;
            for (int i = 0; i < half / 2; i += step)
            {
                uint s = (uint)(sin[i] + sin[i + step]), c = (uint)(sin[half - i] + sin[half - i - step]), n2 = s * s + c * c;
                while (true)
                {
                    uint n = (uint)(k + unit2 / ((ulong)k * n2) + 1 >> 1);
                    if (k == n) break;
                    k = n;
                }
                sin[i + step / 2] = (short)(k * s + 0x7FFF >> 16);
                sin[half - i - step / 2] = (short)(k * c + 0x8000 >> 16);
            }
        }
        for (int i = 0; i <= half; i++) sin[i] = (short)(sin[i] + (1 << AmplitudeShift - 1) >> AmplitudeShift);
        for (int i = 0; i < half; i++) sin[half * 2 - i] = sin[i];
        for (int i = 0; i < 2 * half; i++) sin[i + 2 * half] = (short)-sin[i];
        return sin;
    }

    protected internal override void Init()
    {
        double frequency = Options.Double("frequency", 0), factor = Options.Double("beep_factor", 0);
        _rate = Options.Int("sample_rate", 1);
        _duration = Options.Duration("duration", 0);
        if (_duration < 0) throw FFmpegException.InvalidArgument("sine: negative duration");
        _signal = new(frequency, _rate);
        if (factor != 0)
        {
            _beepPeriod = _rate;
            _beepLength = _beepPeriod / 25;
            _beep = new(factor * frequency, _rate);
        }
        _samples = Expr.Parse(Options.Str("samples_per_frame"), ["n", "pts", "t", "TB"]);
    }

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.S16);
        Out.Out.Layouts = ValueSet<ChannelLayout>.Of(ChannelLayout.Mono);
        Out.Out.SampleRates = ValueSet<int>.Of(_rate);
    }

    protected internal override void ConfigureOutput(Link l)
    {
        _duration = MathUtil.Rescale(_duration, _rate, FFConst.TimeBase);
        l.TimeBase = new(1, _rate);
    }

    protected override void Produce()
    {
        double tb = Out.TimeBase.ToDouble();
        (_v[0], _v[1], _v[2], _v[3]) = (Out.FrameCount, _pts, _pts * tb, tb);
        int n = FilterUtil.ToInt(Math.Round(_samples.Eval(_v), MidpointRounding.ToEven));
        if (n <= 0) n = 1024;
        if (_duration != 0)
        {
            n = (int)Math.Min(n, _duration - _pts);
            if (n == 0) { SendEof(0, _pts); return; }
        }
        var f = NewAudio(Out, n);
        var d = f.AudioData(0);
        var (signal, beep, sin) = (_signal, _beep, s_sin);
        for (; d.Length >= 2; d = d[2..])
        {
            int v = sin[signal.Phi >> 32 - LogPeriod];
            signal.Advance();
            if (_beepIndex < _beepLength)
            {
                v += sin[beep.Phi >> 32 - LogPeriod] * 2;
                beep.Advance();
            }
            if (++_beepIndex == _beepPeriod) _beepIndex = 0;
            BinaryPrimitives.WriteInt16LittleEndian(d, (short)v);
        }
        (_signal, _beep) = (signal, beep);
        f.Pts = _pts;
        _pts += n;
        Send(0, f);
    }

}

public sealed class ANullSource : SourceFilter
{
    private int _rate, _samples;
    private long _duration, _pts;
    private ChannelLayout _layout;

    public ANullSource() => (InputTypes, OutputTypes) = ([], [MediaType.Audio]);

    protected internal override void Init()
    {
        if (!ChannelLayout.TryParse(Options.Str("channel_layout"), out _layout)) throw FFmpegException.InvalidArgument("invalid channel layout");
        _rate = Options.Int("sample_rate", 1);
        _samples = Options.Int("nb_samples", 1, ushort.MaxValue);
        _duration = Options.Duration("duration", -1);
    }

    protected internal override void QueryFormats()
    {
        Out.Out.Layouts = ValueSet<ChannelLayout>.Of(_layout);
        Out.Out.SampleRates = ValueSet<int>.Of(_rate);
    }

    protected internal override void ConfigureOutput(Link l)
    {
        if (_duration >= 0) _duration = MathUtil.Rescale(_duration, _rate, FFConst.TimeBase);
        l.TimeBase = new(1, _rate);
    }

    protected override void Produce()
    {
        if (_duration >= 0 && _pts >= _duration) { SendEof(0, _pts); return; }
        var f = NewAudio(Out, _duration >= 0 ? (int)Math.Min(_samples, _duration - _pts) : _samples);
        for (int p = 0; p < f.PlaneCount; p++) AudioUtil.Silence(f.AudioData(p), f.SampleFormat);
        f.Pts = _pts;
        _pts += f.SampleCount;
        Send(0, f);
    }

}
