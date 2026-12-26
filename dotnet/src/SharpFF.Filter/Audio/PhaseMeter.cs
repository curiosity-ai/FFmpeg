// Port of libavfilter/avf_aphasemeter.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>Measures and shows the phase between two channels.</summary>
public sealed class PhaseMeterFilter : ActivateFilter
{
    private struct Span
    {
        public bool On, Started;
        public long Start, End;
    }

    private bool _video, _phasing;
    private int _width, _height, _block;
    private Rational _rate;
    private long _duration, _lastPts = FFConst.NoPts, _end;
    private readonly byte[] _median = new byte[4];
    private bool _drawMedian;
    private Frame? _picture;
    private Span _mono, _outPhase;
    private readonly Samples<float> _s = new();

    protected internal override void Init()
    {
        (_video, _phasing) = (Options.B("video"), Options.B("phasing"));
        InputTypes = [MediaType.Audio];
        OutputTypes = _video ? [MediaType.Audio, MediaType.Video] : [MediaType.Audio];
        (_width, _height) = ParseUtils.VideoSize(Options.Str("size"));
        _rate = ParseUtils.VideoRate(Options.Str("rate"));
    }

    protected internal override void QueryFormats()
    {
        In.In.Formats = Out.Out.Formats = ValueSet<int>.Of((int)SampleFormat.Flt);
        SetLayouts(ChannelLayout.Stereo);
        if (_video) Outputs[1]!.Out.Formats = ValueSet<int>.Of((int)PixelFormat.Rgba);
    }

    protected internal override void ConfigureInput(Link link)
    {
        _duration = MathUtil.Rescale(Options.L("duration"), link.SampleRate, FFConst.TimeBase);
        if (_video) _block = (int)Math.Clamp(MathUtil.Rescale(link.SampleRate, _rate.Den, _rate.Num), 1, int.MaxValue);
    }

    protected internal override void ConfigureOutput(Link link)
    {
        if (link.Type != MediaType.Video) return;
        (link.Width, link.Height, link.Sar, link.FrameRate, link.TimeBase) = (_width, _height, new(1, 1), _rate, new(_rate.Den, _rate.Num));
        string color = Options.Str("mpc");
        _drawMedian = color != "none";
        if (_drawMedian) System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(_median, ParseUtils.Color(color));
    }

    private int X(float phase) => Math.Clamp((int)((phase + 1f) / 2f * (_width - 1f)), 0, _width - 1);

    private void Detect(ref Span s, Frame? f, bool on, string name, long end)
    {
        if (!s.On && on) (s.On, s.Started, s.Start) = (true, true, f!.Pts);
        if (s.On && on && s.Started)
        {
            s.End = end;
            if (s.End - s.Start >= _duration)
            {
                string t = CFormat.Time(s.Start, In.TimeBase);
                (f!.Metadata ??= [])[$"lavfi.aphasemeter.{name}_start"] = t;
                Info($"{name}_start: {t}");
                s.Started = false;
            }
        }
        if (!s.On || on) return;
        s.End = f?.Pts ?? end;
        long duration = s.End - s.Start;
        if (duration >= _duration)
        {
            string t = CFormat.Time(s.End, In.TimeBase), d = CFormat.Time(duration, In.TimeBase);
            if (f is not null)
            {
                f.Metadata ??= [];
                f.Metadata[$"lavfi.aphasemeter.{name}_end"] = t;
                f.Metadata[$"lavfi.aphasemeter.{name}_duration"] = d;
            }
            Info($"{name}_end: {t} | {name}_duration: {d}");
        }
        s.On = false;
    }

    private void Process(Frame f)
    {
        _s.Load(f);
        ReadOnlySpan<float> s = _s.Span(0);
        Span<byte> d = default;
        int row = 4 * _width;
        if (_video && _picture is null)
        {
            _picture = NewVideo(Outputs[1]!);
            for (int i = 0; i < _height; i++) _picture.Row(0, i, row).Clear();
        }
        else if (_video)
        {
            MakeWritable(_picture!);
            for (int i = _height - 1; i >= 10; i--) _picture!.Row(0, i - 1, row).CopyTo(_picture.Row(0, i, row));
        }
        if (_video)
        {
            d = _picture!.Row(0, 0, row);
            d.Clear();
        }
        int rc = Options.I("rc"), gc = Options.I("gc"), bc = Options.I("bc");
        float sum = 0;
        for (int i = 0; i + 1 < s.Length; i += 2)
        {
            float a = s[i], b = s[i + 1], v = a * b / (a * a + b * b) * 2, phase = float.IsNaN(v) ? 1 : v;
            if (_video)
            {
                var p = d.Slice(X(phase) * 4, 4);
                p[0] = (byte)Math.Min(255, p[0] + rc);
                p[1] = (byte)Math.Min(255, p[1] + gc);
                p[2] = (byte)Math.Min(255, p[2] + bc);
                p[3] = 255;
            }
            sum += phase;
        }
        sum /= f.SampleCount;
        if (_video)
        {
            if (_drawMedian) _median.CopyTo(d[(X(sum) * 4)..]);
            for (int i = 1; i < 10 && i < _height; i++) d.CopyTo(_picture!.Row(0, i, row));
        }
        (f.Metadata ??= [])["lavfi.aphasemeter.phase"] = CFormat.F(sum);
        if (_phasing)
        {
            long end = _end = f.Pts + Rescale(f.SampleCount, new(1, In.SampleRate), In.TimeBase);
            float tolerance = 1f - Options.F("tolerance"), angle = MathF.Cos(Options.F("angle") / 180f * MathF.PI);
            Detect(ref _mono, f, tolerance - sum < 1.1920928955078125e-7f, "mono", end);
            Detect(ref _outPhase, f, angle - sum > 1.1920928955078125e-7f, "out_phase", end);
        }
        if (_video)
        {
            long pts = Rescale(f.Pts, In.TimeBase, Outputs[1]!.TimeBase);
            if (pts != _lastPts)
            {
                (_picture!.Pts, _picture.Duration, _lastPts) = (pts, 1, pts);
                Send(1, Clone(_picture));
            }
        }
        Send(0, f);
    }

    protected override bool Activate()
    {
        if ((_block > 0 ? TakeSamples(0, _block) : TakeFrame(0)) is { } f)
        {
            Process(f);
            return true;
        }
        if (Ended(0, out long pts)) for (int i = 0; i < Outputs.Length; i++) SendEof(i, Rescale(pts, In.TimeBase, Outputs[i]!.TimeBase));
        return false;
    }

    public override void Dispose()
    {
        if (_phasing)
        {
            Detect(ref _mono, null, false, "mono", _end);
            Detect(ref _outPhase, null, false, "out_phase", _end);
        }
        base.Dispose();
        if (_picture is not null) Graph.Recycle(_picture);
        _picture = null;
    }
}
