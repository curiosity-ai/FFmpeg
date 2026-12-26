// Port of libavfilter/avf_showfreqs.c and avf_showspatial.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Filter;

public sealed class ShowFreqsFilter : ScopeFilter
{
    private int _size, _hop, _bins, _channels, _drawn;
    private float _scale, _min;
    private ExactFft<float>? _fft;
    private float[] _window = [], _in = [], _bars = [];
    private float[][] _samples = [], _spectra = [], _average = [];
    private int[] _starts = [];
    private bool[] _bypass = [];
    private uint[] _colors = [];
    private long _last = FFConst.NoPts, _sent;

    protected internal override void QueryFormats() => SetFormats(PixelFormat.Rgba, SampleFormat.FltP);

    protected internal override void ConfigureOutput(Link link)
    {
        base.ConfigureOutput(link);
        _size = Options.I("win_size");
        (_bins, _min, _channels) = (_size / 2, Options.F("minamp"), In.Layout.Channels);
        _fft = new(_size);
        _window = new float[_size];
        float overlap = WindowFunctions.Generate(_window, Options.I("win_func"));
        if (Options.F("overlap") != 1) overlap = Options.F("overlap");
        _hop = (int)((1.0 - overlap) * _size);
        if (_hop < 1) throw SharpFFException.InvalidArgument("overlap too big");
        foreach (float v in _window) _scale += v * v;
        _in = new float[2 * _size];
        (_samples, _spectra, _average, _bypass) = (new float[_channels][], new float[_channels][], new float[_channels][], new bool[_channels]);
        for (int c = 0; c < _channels; c++) (_samples[c], _spectra[c], _average[c]) = (new float[_size], new float[2 * _size], new float[_bins]);
        string names = Options.Str("channels");
        if (names != "all")
        {
            _ = ChannelLayout.TryParse(names, out var layout);
            for (int c = 0; c < _channels; c++) _bypass[c] = layout.Channels == 0 || layout.IndexOf(In.Layout.ChannelAt(c)) < 0;
        }
        _drawn = _bypass.Count(static b => !b);
        _colors = BitScopeFilter.ParseColors(Options.Str("colors"), _channels);
        (_starts, _bars) = (new int[_bins], new float[_bins]);
        for (int f = 0; f < _bins; f++) (_starts[f], _bars[f]) = (Start(f), Size(f));
    }

    private int Start(int f) => Options.I("fscale") switch
    {
        0 => (int)(Width / (float)_bins * f),
        1 => (int)(Width - Math.Pow(Width, (_bins - f - 1) / (_bins - 1.0))),
        _ => (int)(Math.Pow(Width, f / (_bins - 1.0)) - 1),
    };

    private float Size(int f) => Options.I("fscale") switch
    {
        0 => Width / (float)_bins,
        1 => (float)(Math.Pow(Width, (_bins - f - 1) / (_bins - 1.0)) - Math.Pow(Width, (_bins - f - 2) / (_bins - 1.0))),
        _ => (float)(Math.Pow(Width, (f + 1) / (_bins - 1.0)) - Math.Pow(Width, f / (_bins - 1.0))),
    };

    protected override bool Activate()
    {
        if (TakeSamples(0, _hop) is { } f)
        {
            Draw(f);
            Graph.Recycle(f);
            return true;
        }
        ForwardStatus();
        return false;
    }

    protected override void Draw(Frame f)
    {
        int offset = _size - _hop;
        for (int c = 0; c < _channels; c++)
        {
            var s = _samples[c];
            s.AsSpan(_hop).CopyTo(s);
            Samples<float>.Read(f.AudioData(c), s, offset, f.SampleCount);
            s.AsSpan(offset + f.SampleCount).Clear();
        }
        long pts = Rescale(f.Pts, In.TimeBase, Out.TimeBase);
        if (_last >= pts) return;
        _last = pts;
        var o = NewVideo(Out);
        Clear(o);
        int mode = Options.I("data");
        var d = o.Data(0);
        int stride = o.Stride(0);
        for (int c = 0, k = 0; c < _channels; c++)
        {
            if (_bypass[c]) continue;
            for (int n = 0; n < _size; n++) _in[2 * n] = _samples[c][n] * _window[n];
            var x = _spectra[c];
            _fft!.Transform(_in, x);
            int previous = -1;
            for (int b = 0; b < _bins; b++)
            {
                float re = x[2 * b], im = x[2 * b + 1];
                double a = 0;
                if (mode == 0) a = CMath.Clip(Math.Sqrt(re * re + im * im) / _scale, 0, 1);
                else if (mode == 1) a = CMath.Clip((Math.PI + Math.Atan2(im, re)) / (2 * Math.PI), 0, 1);
                else if (b > 0)
                {
                    float re1 = x[2 * b - 2], im1 = x[2 * b - 1];
                    a = CMath.Clip((Math.PI - Math.Atan2(re * re1 + im * im1, im * re1 - im1 * re)) / (2 * Math.PI), 0, 1);
                }
                Plot(d, stride, c, k, a, b, _colors[c], ref previous);
            }
            k++;
        }
        (o.Pts, o.Duration) = (pts, 1);
        _sent++;
        Send(0, o);
    }

    private void Dot(Span<byte> d, int stride, int x, int y, uint color)
    {
        if ((uint)x >= (uint)Width) return;
        var p = d.Slice(y * stride + 4 * x, 4);
        uint old = BinaryPrimitives.ReadUInt32LittleEndian(p);
        BinaryPrimitives.WriteUInt32LittleEndian(p, (old & 0xffffff) != 0 ? old | color : color);
    }

    private void Plot(Span<byte> d, int stride, int ch, int index, double a, int f, uint color, ref int previous)
    {
        int start = _starts[f], w = Width, end = Height, y;
        float size = _bars[f];
        a = Options.I("ascale") switch
        {
            1 => 1.0 - Math.Sqrt(a),
            2 => 1.0 - Math.Cbrt(a),
            3 => Math.Log(CMath.Clip(a, _min, 1)) / Math.Log(_min),
            _ => 1.0 - a,
        };
        if (Options.I("cmode") == 0) y = CMath.ToInt(a * Height - 1);
        else
        {
            int h = Height / _drawn;
            end = h * (index + 1);
            y = CMath.ToInt(h * index + a * h - 1);
        }
        if (y < 0) return;
        int averaging = Options.I("averaging");
        ref float avg = ref _average[ch][f];
        if (averaging == 0) y = CMath.ToInt(avg = _sent == 0 ? y : Math.Min(0, y));
        else if (averaging > 1)
        {
            avg += y * (y - avg) / (Math.Min(_sent + 1, averaging) * (float)y);
            y = Math.Clamp(CMath.ToInt(avg), 0, Height - 1);
        }
        // In C the end of a bar is compared as float.
        int stop = (int)Math.Min(w, Math.Ceiling(start + size));
        switch (Options.I("mode"))
        {
            case 0:
                if (previous == -1) previous = y;
                if (y <= previous)
                {
                    for (int x = start + 1; x < stop; x++) Dot(d, stride, x, y, color);
                    for (int i = y; i <= previous; i++) Dot(d, stride, start, i, color);
                }
                else
                {
                    for (int i = previous; i <= y; i++) Dot(d, stride, start, i, color);
                    for (int x = start + 1; x < stop; x++) Dot(d, stride, x, y, color);
                }
                previous = y;
                break;
            case 1:
                for (int x = start; x < stop; x++)
                    for (int i = y; i < end; i++) Dot(d, stride, x, i, color);
                break;
            default:
                for (int x = start; x < stop; x++) Dot(d, stride, x, y, color);
                break;
        }
    }
}

public sealed class ShowSpatialFilter : ScopeFilter
{
    private int _size, _hop, _count, _consumed;
    private long _pts;
    private ExactFft<float>? _fft;
    private float[] _window = [], _in = [];
    private readonly float[][] _fifo = [[], []], _spectra = [[], []];

    protected internal override void QueryFormats()
    {
        SetFormats(PixelFormat.Gbrp, SampleFormat.FltP);
        In.In.Layouts = ValueSet<ChannelLayout>.Of(ChannelLayout.Stereo);
    }

    protected internal override void ConfigureOutput(Link link)
    {
        base.ConfigureOutput(link);
        if (Width < 4 || Height < 4) throw SharpFFException.InvalidArgument("showspatial: the picture is too small");
        (_size, _hop) = (Options.I("win_size"), BlockSize);
        _fft = new(_size);
        (_window, _in) = (new float[_size], new float[2 * _size]);
        WindowFunctions.Generate(_window, Options.I("win_func"));
        for (int c = 0; c < 2; c++) (_fifo[c], _spectra[c]) = (new float[2 * _size], new float[2 * _size]);
    }

    protected override bool Activate()
    {
        if (_count < _size && TakeFrame(0) is { } f)
        {
            (_pts, _consumed) = (f.Pts, 0);
            for (int c = 0; c < 2; c++)
            {
                if (_fifo[c].Length < _count + f.SampleCount) Array.Resize(ref _fifo[c], 2 * (_count + f.SampleCount));
                Samples<float>.Read(f.AudioData(c), _fifo[c], _count, f.SampleCount);
            }
            _count += f.SampleCount;
            Graph.Recycle(f);
        }
        if (_count >= _size)
        {
            Draw(_pts + _consumed);
            _consumed += _hop;
            int n = Math.Min(_hop, _count);
            _count -= n;
            for (int c = 0; c < 2; c++) _fifo[c].AsSpan(n, _count).CopyTo(_fifo[c]);
            return true;
        }
        ForwardStatus();
        return false;
    }

    protected override void Draw(Frame f) => throw new InvalidOperationException();

    private static void Dot(Span<byte> d, int at, int stride, byte v) => d[at] = d[at + 1] = d[at - 1] = d[at + stride] = d[at - stride] = v;

    private void Draw(long pts)
    {
        for (int c = 0; c < 2; c++)
        {
            for (int n = 0; n < _size; n++) _in[2 * n] = _fifo[c][n] * _window[n];
            _fft!.Transform(_in, _spectra[c]);
        }
        var o = NewVideo(Out);
        for (int p = 0; p < 3; p++)
            for (int y = 0; y < Height; y++) o.Row(p, y, Width).Clear();
        Span<byte> dg = o.Data(0), db = o.Data(1), dr = o.Data(2);
        int sg = o.Stride(0), sb = o.Stride(1), sr = o.Stride(2), h = Height - 2, w = Width - 2;
        ReadOnlySpan<float> left = _spectra[0], right = _spectra[1];
        for (int i = _size / 2 - 1; i >= 0; i--)
        {
            float lr = left[2 * i], li = left[2 * i + 1], rr = right[2 * i], ri = right[2 * i + 1];
            float l = Hypot(lr, li), r = Hypot(rr, ri), sum = l + r;
            float lp = MathF.Atan2(li, lr), rp = MathF.Atan2(ri, rr);
            float phase = (float)(((rp - lp) / (2.0 * Math.PI) + 1.0) * 0.5);
            float diff = (sum < 0.000001f ? 0f : (r - l) / sum) * 0.5f + 0.5f;
            float cr = CMath.Clip(MathF.Cbrt(l / sum), 0f, 1f) * 255f, cb = CMath.Clip(MathF.Cbrt(r / sum), 0f, 1f) * 255f, cg = phase * 255f;
            int x = Math.Clamp(CMath.ToInt(w * diff), 0, w - 2) + 1, y = Math.Clamp(CMath.ToInt(h * phase), 0, h - 2) + 1;
            Dot(dg, sg * y + x, sg, (byte)CMath.ToInt(cg));
            Dot(db, sb * y + x, sb, (byte)CMath.ToInt(cb));
            Dot(dr, sr * y + x, sr, (byte)CMath.ToInt(cr));
        }
        (o.Pts, o.Duration) = (Rescale(pts, In.TimeBase, Out.TimeBase), 1);
        Send(0, o);
    }

    internal static float Hypot(float x, float y) => (float)Math.Sqrt((double)x * x + (double)y * y);
}
