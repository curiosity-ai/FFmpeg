// Port of libavfilter/src_avsynctest.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class SyncTestSource : SourceFilter
{
    private const int Pi = 0x8000;
    private int _w, _h, _sampleRate, _beep, _beepDuration, _flash, _dir = 1;
    private long _duration, _apts, _vpts, _previous = long.MinValue;
    private Rational _rate, _delay, _min, _max, _range;
    private DrawContext? _draw;
    private DrawContext.Color? _fg, _bg, _ag;

    public SyncTestSource() => (InputTypes, OutputTypes) = ([], [MediaType.Audio, MediaType.Video]);

    protected internal override void Init()
    {
        (_w, _h) = ParseUtils.VideoSize(Options.Str("size"));
        _rate = ParseUtils.VideoRate(Options.Str("framerate"));
        _sampleRate = Options.I("samplerate");
        if (_w < 2 || _h < 4) throw SharpFFException.InvalidArgument($"Size {_w}x{_h} is too small.");
        _beepDuration = (int)MathUtil.Rescale(_sampleRate, _rate.Den, _rate.Num);
        _duration = MathUtil.Rescale(Options.L("duration"), _sampleRate, FFConst.TimeBase);
        _min = _rate * new Rational(-1, 2);
        _max = _min * new Rational(-1, 1);
        _range = _max - _min;
        _delay = new(Options.I("delay"), 1);
    }

    protected internal override void QueryFormats()
    {
        var audio = Outputs[0]!.Out;
        audio.Formats = ValueSet<int>.Of((int)SampleFormat.S32);
        audio.Layouts = ValueSet<ChannelLayout>.Of(ChannelLayout.Mono);
        audio.SampleRates = ValueSet<int>.Of(_sampleRate);
        Outputs[1]!.Out.Formats = ValueSet<int>.Of(DrawContext.SupportedFormats());
    }

    protected internal override void ConfigureOutput(Link link)
    {
        if (link.Type == MediaType.Audio)
        {
            link.TimeBase = new(1, _sampleRate);
            return;
        }
        (link.Width, link.Height, link.Sar, link.FrameRate, link.TimeBase) = (_w, _h, new(1, 1), _rate, _rate.Invert());
        _draw = DrawContext.Create(link);
        _fg = _draw.MakeColor(Options.Color("fg"));
        _bg = _draw.MakeColor(Options.Color("bg"));
        _ag = _draw.MakeColor(Options.Color("ag"));
    }

    protected override bool OnCommand(string cmd, string arg) => Options.SetRuntime(Name, cmd, arg);

    protected override void Produce()
    {
        if (_duration > 0 && _apts >= _duration)
        {
            SendEof(0, _apts);
            SendEof(1, _vpts);
            return;
        }
        SendAudio();
        SendVideo();
    }

    private static int Sin(int x, Rational scale)
    {
        const int a = (int)(2.0 * Math.PI * (1 << 24)), b = (int)((1 << 7) * (12.0 / Math.PI - 1.0 - Math.PI) * (1 << 24));
        const int c = (int)((1 << 9) * 3.0 * (2.0 + Math.PI - 16.0 / Math.PI) * (1 << 24));
        x &= 2 * Pi - 1;
        if (x >= 3 * Pi / 2) x -= 2 * Pi;
        else if (x > Pi / 2) x = Pi - x;
        long x2 = x * x;
        int t1 = (int)(x2 * c >> 32), t2 = (int)((b + t1) * x2 >> 32);
        x *= 256;
        long r = ((long)(a + t2) * x + (1L << 31)) >> 17;
        return (int)MathUtil.Rescale(r, scale.Num, scale.Den);
    }

    private void SendAudio()
    {
        long delta = MathUtil.RescaleQ(_vpts, new(_sampleRate, 1), _rate) - _apts;
        if (delta < 0) return;
        var amplitude = Rational.FromDouble(Options.F("amplitude"), 32768);
        int n = (int)MathUtil.RescaleRnd(_sampleRate, _rate.Den, _rate.Num, delta > 0 ? Rounding.Up : Rounding.Down);
        var f = NewAudio(Outputs[0]!, n);
        var d = f.AudioData(0);
        int period = Options.I("period") * _sampleRate;
        for (int i = 0; i < n; i++)
        {
            long t = _apts + i;
            if (t % period == 0) _beep = 1;
            int v = 0;
            if (_beep != 0)
            {
                v = Sin((int)MathUtil.Rescale(800L * 2L * Pi, t, _sampleRate), amplitude);
                _beep++;
            }
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(d[(4 * i)..], v);
            if (_beep >= _beepDuration) _beep = 0;
        }
        f.Pts = _apts;
        _apts += n;
        Send(0, f);
    }

    private static int Part(int x, int num, int den) => (int)MathUtil.RescaleRnd(x, num, den, Rounding.Up);

    private void Text(Frame f, DrawContext.Color color, int x, int y, string s)
    {
        foreach (char c in s)
        {
            _draw!.BlendMask(f, color, VgaFont.Cga.Slice(c * 8, 8), 1, 8, 8, 0, x, y);
            x += 8;
        }
    }

    private void SendVideo()
    {
        int w = _w, h = _h, step = (int)MathUtil.RescaleRnd(w, Math.Min(_range.Den, _range.Num), _range.Num, Rounding.Down);
        bool cycle = Options.B("cycle");
        if (!cycle) _delay = new(Options.I("delay"), 1);
        var link = Outputs[1]!;
        if (MathUtil.RescaleQ(_apts, _rate, new(_sampleRate, 1)) - _vpts < 0) return;
        var f = NewVideo(link);
        _draw!.Fill(f, _bg!, 0, 0, w, h);
        int left = Part(w, 1, 10), right = Part(w, 9, 10), top = Part(h, 1, 10), bottom = Part(h, 9, 10), middle = Part(w, 1, 2), centre = Part(h, 1, 2);
        void Right(DrawContext.Color c, int y, string s) => Text(f, c, right - s.Length * 8, y, s);
        void Middle(int y, string s) => Text(f, _ag!, middle - s.Length * 4, y, s);
        Text(f, _fg!, left, top, $"FRN: {_vpts}");
        Text(f, _fg!, left, bottom, $"SEC: {CFormat.Time(_vpts, link.TimeBase)}");
        Right(_fg!, bottom, $"DLY: {_delay.Num}");
        Right(_fg!, top, $"FPS: {_rate.Num}/{_rate.Den}");
        Middle(bottom, $"P: {Options.I("period")}");
        Middle(top, $"SR: {_sampleRate}");
        Text(f, _ag!, left, centre, $"A: {CFormat.F(Options.F("amplitude"), 2)}");
        Right(_ag!, centre, $"WxH: {w}x{h}");
        long at = _vpts + _delay.Num, whole = MathUtil.Rescale(at, link.TimeBase.Num, link.TimeBase.Den);
        whole = at - MathUtil.Rescale(whole, link.TimeBase.Den, link.TimeBase.Num);
        int marker = Math.Clamp((int)(middle + step * whole), 0, w - 2);
        _draw.Fill(f, _fg!, marker, Part(h, 141, 200), Math.Min(Part(step, 2, 3), w - marker), Part(h, 1, 25));
        if (whole == 0 && _previous != whole)
        {
            if (_flash >= Options.I("period"))
            {
                if (cycle) _delay += new Rational(_dir, 1);
                if (Rational.Compare(_delay, _max) >= 0) _dir = -1;
                if (Rational.Compare(_delay, _min) <= 0) _dir = 1;
                _draw.Fill(f, _fg!, Part(w, 1, 3), Part(h, 1, 3), Part(w, 1, 3), Part(h, 1, 4));
                _flash = 0;
            }
            _flash++;
        }
        _previous = whole;
        long end = MathUtil.Rescale(_max.Num, 1, _max.Den);
        for (long i = MathUtil.Rescale(_min.Num, 1, _min.Den); i < end; i++)
            _draw.Fill(f, _fg!, Math.Clamp((int)(middle + step * i), 0, w - 2), Part(h, 7, 10), 1, Part(h, 1, 20));
        (f.Pts, f.Duration) = (_vpts++, 1);
        Send(1, f);
    }
}
