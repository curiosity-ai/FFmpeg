// Port of libavfilter/avf_showwaves.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>What showwaves and showwavespic share: columns of a waveform.</summary>
internal sealed class WaveDrawer
{
    private const int Point = 0, Line = 1, PointToPoint = 2;
    private readonly int _mode, _scale;
    private readonly bool _full, _gray;
    private readonly uint[] _colors;
    private readonly int[] _previous, _heights = new int[65536];
    public readonly bool Split;
    public readonly int ChannelHeight;

    public WaveDrawer(FilterOptions options, int mode, Link link, int channels, Rational n)
    {
        (_mode, _scale, _full, _gray) = (mode, options.I("scale"), options.I("draw") == 1, link.PixelFormat == PixelFormat.Gray);
        Split = options.B("split_channels");
        if (Split && link.Height < channels) throw SharpFFException.InvalidArgument("Image height must be at least the number of channels to draw");
        ChannelHeight = Split ? link.Height / channels : link.Height;
        for (int i = 0; i < _heights.Length; i++) _heights[i] = Level((short)i, ChannelHeight);
        (_colors, _previous) = (new uint[channels], new int[channels]);
        byte x = _full ? (byte)255 : (byte)(n.Den * 255 / ((Split ? 1 : channels) * n.Num));
        var names = options.Str("colors").Split([' ', '|'], StringSplitOptions.RemoveEmptyEntries);
        uint color = uint.MaxValue;
        for (int c = 0; c < channels; c++)
        {
            try
            {
                if (c < names.Length) color = ParseUtils.Color(names[c]);
            }
            catch (SharpFFException e)
            {
                Log.Error(e.Message);
            }
            if (_gray) _colors[c] = x;
            else for (int k = 0; k < 32; k += 8) _colors[c] |= (uint)(byte)((color >> 24 - k & 255) * x / 255.0) << k;
        }
    }

    private int Level(short s, int height)
    {
        int abs = Math.Abs((int)s), sign = s > 0 ? 1 : -1, half = height / 2;
        bool centered = _mode == 3;
        if (_scale == 0) return centered ? (int)MathUtil.Rescale(abs, height, 32767) : half - (int)MathUtil.Rescale(s, half, 32767);
        double v = _scale switch { 1 => Math.Log10(1 + abs), 2 => Math.Sqrt(abs), _ => Math.Cbrt(abs) }, max = _scale switch { 1 => Math.Log10(1 + 32767), 2 => Math.Sqrt(32767), _ => Math.Cbrt(32767) };
        return centered ? (int)(v * height / max) : (int)(half - sign * (v * half / max));
    }

    public void EndPicture() => Array.Clear(_previous);

    public void Draw(Span<byte> d, int stride, int column, int channel, short sample)
    {
        int h = _heights[(ushort)sample], height = ChannelHeight;
        if (Split) d = d[(channel * height * stride)..];
        d = d[(_gray ? column : 4 * column)..];
        uint color = _colors[channel];
        int from, to;
        if (_mode == 3)
        {
            from = (height - Math.Min(h, height)) / 2;
            to = from + Math.Min(h, height);
        }
        else if (_mode == Line) (from, to) = Order(height / 2, Math.Clamp(h, 0, height - 1));
        else
        {
            bool inside = (uint)h < (uint)height;
            if (inside) Column(d, stride, h, h + 1, color);
            if (_mode == Point) return;
            int previous = _previous[channel];
            _previous[channel] = h;
            if (!inside || previous == 0 || h == previous) return;
            (from, to) = Order(Math.Clamp(previous, -1, height), Math.Clamp(h, 0, height - 1));
            from++;
        }
        Column(d, stride, from, to, color);
    }

    private static (int, int) Order(int a, int b) => a > b ? (b, a) : (a, b);

    private void Column(Span<byte> d, int stride, int from, int to, uint color)
    {
        if (from >= to) return;
        d = d[(from * stride)..];
        for (int k = to - from, at = 0; k > 0; k--, at += stride)
        {
            if (_gray)
            {
                d[at] += (byte)color;
                continue;
            }
            var p = d.Slice(at, 4);
            uint v = color;
            if (!_full)
            {
                uint old = BinaryPrimitives.ReadUInt32LittleEndian(p);
                v = (old & 0x7f7f7f7f) + (color & 0x7f7f7f7f) ^ (old ^ color) & 0x80808080;
            }
            BinaryPrimitives.WriteUInt32LittleEndian(p, v);
        }
    }

    public static Frame NewPicture(Frame o)
    {
        int bytes = o.Width * (o.PixelFormat == PixelFormat.Gray ? 1 : 4);
        for (int y = 0; y < o.Height; y++) o.Row(0, y, bytes).Clear();
        return o;
    }
}

public sealed class ShowWavesFilter : ScopeFilter
{
    private Rational _n, _q = new(0, 1);
    private WaveDrawer? _drawer;
    private short[] _history = [], _block = [];
    private int _index, _steps, _step;

    protected internal override void QueryFormats()
    {
        SetFormats(PixelFormat.Rgba, SampleFormat.S16);
        Out.Out.Formats = ValueSet<int>.Of((int)PixelFormat.Rgba, (int)PixelFormat.Gray);
    }

    protected internal override void ConfigureOutput(Link link)
    {
        base.ConfigureOutput(link);
        int channels = In.Layout.Channels;
        Rational perColumn = new(In.SampleRate, Width);
        _n = Options.Str("n") is { Length: > 0 } s ? ParseUtils.Ratio(s, int.MaxValue) : new(0, 1);
        if (_n.Num == 0 || _n.Den == 0) _n = perColumn * Rate.Invert();
        else
        {
            link.FrameRate = perColumn / _n;
            link.TimeBase = link.FrameRate.Invert();
        }
        long length = _n.Num <= 0 || _n.Den <= 0 ? 0 : MathUtil.Rescale(Width * channels * 2, _n.Num, _n.Den);
        if (length is <= 0 or > int.MaxValue / 2) throw SharpFFException.InvalidArgument("showwaves: invalid number of samples per column");
        _history = new short[length];
        _steps = (int)(((long)_n.Num + _n.Den - 1) / _n.Den);
        _drawer = new(Options, Options.I("mode"), link, channels, _n);
    }

    protected override bool Activate()
    {
        var q = _q + new Rational(Width, 1) * _n;
        int n = Math.Max(1, (q.Num + q.Den / 2) / q.Den);
        if (TakeSamples(0, n) is { } f)
        {
            _q = q - new Rational(n, 1);
            Draw(f);
            Graph.Recycle(f);
            return true;
        }
        ForwardStatus();
        return false;
    }

    protected override void Draw(Frame f)
    {
        int channels = In.Layout.Channels, count = f.SampleCount * channels, w = Width, column = 0, i;
        if (_block.Length < count) _block = new short[count];
        Samples<short>.Read(f.AudioData(0), _block, 0, count);
        var history = _history;
        int index = _index;
        for (int at = 0; at < count;)
        {
            int k = Math.Min(count - at, history.Length - index);
            _block.AsSpan(at, k).CopyTo(history.AsSpan(index));
            at += k;
            if ((index += k) == history.Length) index = 0;
        }
        _index = index;
        var o = WaveDrawer.NewPicture(NewVideo(Out));
        var d = o.Data(0);
        int stride = o.Stride(0);
        for (i = 0; i < history.Length; i++)
        {
            for (int c = 0; c < channels; c++)
            {
                _drawer!.Draw(d, stride, column, c, history[index++]);
                if (index == history.Length) index = 0;
            }
            if (++_step < _steps) continue;
            _step = 0;
            if (++column == w) break;
        }
        _drawer!.EndPicture();
        o.Pts = f.Pts == FFConst.NoPts ? f.Pts : Rescale(f.Pts + history.Length - i - 1, In.TimeBase, Out.TimeBase);
        o.Duration = 1;
        Send(0, o);
    }
}

public sealed class ShowWavesPictureFilter : Filter
{
    private readonly List<Frame> _frames = [];
    private WaveDrawer? _drawer;
    private long _total;

    public ShowWavesPictureFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Video]);

    protected internal override void QueryFormats()
    {
        In.In.Formats = ValueSet<int>.Of((int)SampleFormat.S16);
        Out.Out.Formats = ValueSet<int>.Of((int)PixelFormat.Rgba, (int)PixelFormat.Gray);
    }

    protected internal override void ConfigureOutput(Link link)
    {
        var (w, h) = ParseUtils.VideoSize(Options.Str("size"));
        (link.Width, link.Height, link.Sar, link.FrameRate, link.TimeBase) = (w, h, new(1, 1), new(1, 1), new(1, 1));
        _drawer = new(Options, 3, link, In.Layout.Channels, new(1, 1));
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _frames.Add(f);
        _total += f.SampleCount;
    }

    protected override void OnEof(int pad, long pts)
    {
        if (_frames.Count > 0) Draw();
        SendEof(0, Rescale(pts, In.TimeBase, Out.TimeBase));
    }

    private void Draw()
    {
        int w = Out.Width, channels = In.Layout.Channels, column = 0;
        long per = _total / w, last = per + _total % w, n = 0;
        if (per == 0)
        {
            Log.Error($"[{Instance} @ 0x0] Too few samples");
            return;
        }
        bool peak = Options.I("filter") == 1;
        var sum = new long[channels];
        var o = WaveDrawer.NewPicture(NewVideo(Out));
        var d = o.Data(0);
        short[] block = [];
        foreach (var f in _frames)
        {
            int count = f.SampleCount * channels;
            if (block.Length < count) block = new short[count];
            Samples<short>.Read(f.AudioData(0), block, 0, count);
            for (int i = 0; i < count; i += channels)
            {
                for (int c = 0; c < channels; c++)
                {
                    int v = Math.Abs((int)block[i + c]);
                    sum[c] = peak ? Math.Max(sum[c], v) : sum[c] + v;
                }
                long max = column == w - 1 ? last : per;
                if (++n != max) continue;
                for (int c = 0; c < channels; c++)
                {
                    _drawer!.Draw(d, o.Stride(0), column, c, (short)(sum[c] / (peak ? 1 : max)));
                    sum[c] = 0;
                }
                column++;
                n = 0;
            }
        }
        (o.Pts, o.Duration) = (0, 1);
        Send(0, o);
    }

    public override void Dispose()
    {
        base.Dispose();
        foreach (var f in _frames) Graph.Recycle(f);
        _frames.Clear();
    }
}
