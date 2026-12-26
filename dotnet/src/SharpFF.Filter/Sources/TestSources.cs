// Port of libavfilter/vsrc_testsrc.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    private const string VideoSourceOptions = " size|s=320x240 rate|r=25 duration|d sar=1";

    static partial void RegisterSources()
    {
        Add("testsrc", VideoSourceOptions + " decimals|n=0", static () => new TestSource());
        Add("testsrc2", VideoSourceOptions + " alpha=255", static () => new TestSource2());
        Add("color", static () => new ColorSource());
        Add("nullsrc", VideoSourceOptions, static () => new NullSource());
        Add("sine", "frequency|f=440 beep_factor|b=0 sample_rate|r=44100 duration|d samples_per_frame=1024", static () => new SineSource());
        Add("anullsrc", "channel_layout|cl=stereo sample_rate|r=44100 nb_samples|n=1024 duration|d", static () => new ANullSource());
        RegisterPatterns();
        RegisterFractals();
    }

    static partial void RegisterPatterns();
    static partial void RegisterFractals();
}

/// <summary>TestSourceContext: timing and frame properties of the generated video.</summary>
public abstract class VideoSource : SourceFilter
{
    protected int Width, Height;
    protected long Pts;
    protected Rational TimeBase;
    private Rational _rate, _sar;
    private long _duration;
    private Frame? _still;

    /// <summary>Forgets the picture that all frames show.</summary>
    protected void Redraw()
    {
        _still?.Dispose();
        _still = null;
    }

    /// <summary>All frames show the same picture.</summary>
    protected virtual bool DrawOnce => false;
    /// <summary>The testsrc family marks its frames as intra pictures, the other sources do not.</summary>
    protected virtual PictureType Type => PictureType.I;
    protected abstract void Draw(Frame f);

    protected VideoSource() => (InputTypes, OutputTypes) = ([], [MediaType.Video]);

    protected internal override void Init()
    {
        if (Options.Has("size")) (Width, Height) = ParseUtils.VideoSize(Options.Str("size"));
        _rate = Options.Rate("rate");
        _duration = Options.Str("duration") == "-1" && !Options.Given("duration") ? -1 : Options.Duration("duration", -1);
        if (_duration < -1) throw SharpFFException.InvalidArgument("negative duration");
        _sar = Options.IsKnown("sar") ? Options.Ratio("sar") : new(1, 1);
        TimeBase = _rate.Invert();
    }

    protected internal override void ConfigureOutput(Link l)
    {
        if (Width <= 0 || Height <= 0 || (long)(Width + 128) * (Height + 128) >= int.MaxValue / 8) throw SharpFFException.InvalidArgument($"Picture size {Width}x{Height} is invalid");
        (l.Width, l.Height, l.Sar, l.FrameRate, l.TimeBase) = (Width, Height, _sar, _rate, TimeBase);
    }

    protected override void Produce()
    {
        if (_duration >= 0 && MathUtil.RescaleQ(Pts, TimeBase, Rational.TimeBaseQ) >= _duration)
        {
            SendEof(0, Pts);
            return;
        }
        Next();
    }

    protected void Next()
    {
        Frame f;
        if (DrawOnce)
        {
            if (_still is null) Draw(_still = NewVideo(Out));
            f = Clone(_still);
        }
        else Draw(f = NewVideo(Out));
        (f.Pts, f.Duration, f.IsKey, f.PictureType, f.SampleAspectRatio) = (Pts, 1, Type == PictureType.I, Type, _sar);
        (f.ColorSpace, f.ColorRange, f.ChromaLocation) = (Out.ColorSpace, Out.ColorRange, Out.ChromaLocation);
        Pts++;
        Send(0, f);
    }

    public override void Dispose() => _still?.Dispose();
}

public sealed class NullSource : VideoSource
{
    protected override void Draw(Frame f)
    {
        for (int p = 0; p < f.PlaneCount; p++) f.Data(p).Clear();
    }
}

public sealed class ColorSource : VideoSource
{
    private DrawContext _draw = null!;
    protected override bool DrawOnce => true;
    protected override void OnOptionsChanged() => Redraw();
    protected internal override void QueryFormats() => SetFormats(DrawContext.SupportedFormats());

    protected internal override void ConfigureOutput(Link l)
    {
        _draw = DrawContext.Create(l);
        base.ConfigureOutput(l);
    }

    protected override void Draw(Frame f) => _draw.Fill(f, _draw.MakeColor(Options.Color("color")), 0, 0, Width, Height);
}

public sealed class TestSource : VideoSource
{
    private const int GradientSize = 6 * 256;
    private int _decimals;

    protected internal override void Init()
    {
        base.Init();
        _decimals = Options.Int("decimals", 0, 17);
    }

    protected internal override void QueryFormats() => SetFormats((int)PixelFormat.Rgb24);

    protected override void Draw(Frame frame)
    {
        var data = frame.Data(0);
        var (width, height, stride) = (Width, Height, frame.Stride(0));
        int radius = (width + height) / 4;
        int quad0 = width * width / 4 + height * height / 4 - radius * radius, dy = 1 - height;
        for (int y = 0; y < height; y++)
        {
            var row = data.Slice(y * stride, width * 3);
            int color = 0, rest = 0, quad = quad0, dx = 1 - width;
            for (int x = 0; x + 3 <= row.Length; x += 3)
            {
                int c = color ^ (quad >> 31 & 7);
                quad += dx;
                dx += 2;
                row[x] = (byte)-(c & 1);
                row[x + 1] = (byte)-(c >> 1 & 1);
                row[x + 2] = (byte)-(c >> 2 & 1);
                rest += 8;
                if (rest >= width)
                {
                    rest -= width;
                    color++;
                }
            }
            quad0 += dy;
            dy += 2;
        }

        // sliding colour line; nb_frame is unsigned
        int grad = (int)(unchecked(256u * (uint)Pts * (uint)TimeBase.Num) / (uint)TimeBase.Den % GradientSize), rgrad = 0;
        int o = stride * (height * 3 / 4);
        var line = data.Slice(o, 3 * width);
        for (int x = 0; x < width; x++)
        {
            line[3 * x] = (byte)(grad is < 256 or >= 5 * 256 ? 255 : grad is >= 2 * 256 and < 4 * 256 ? 0 : grad < 2 * 256 ? 2 * 256 - 1 - grad : grad - 4 * 256);
            line[3 * x + 1] = (byte)(grad >= 4 * 256 ? 0 : grad is >= 256 and < 3 * 256 ? 255 : grad < 256 ? grad : 4 * 256 - 1 - grad);
            line[3 * x + 2] = (byte)(grad < 2 * 256 ? 0 : grad is >= 3 * 256 and < 5 * 256 ? 255 : grad < 3 * 256 ? grad - 2 * 256 : 6 * 256 - 1 - grad);
            grad += GradientSize / width;
            rgrad += GradientSize % width;
            if (rgrad >= GradientSize)
            {
                grad++;
                rgrad -= GradientSize;
            }
            if (grad >= GradientSize) grad -= GradientSize;
        }
        for (int y = 1; y <= height / 8; y++) line.CopyTo(data[(o + y * stride)..]);

        int seg = width / 80;
        if (seg < 1 || height < 13 * seg) return;
        if (TimeBase.ToDouble() * Pts * Math.Pow(10, _decimals) >= int.MaxValue) return;
        long pow = 1;
        for (int i = 0; i < _decimals; i++) pow *= 10;
        int second = (int)MathUtil.RescaleRnd(Pts * TimeBase.Num, pow, TimeBase.Den, Rounding.Zero);
        int dxp = width - (width - seg * 64) / 2, dyp = (height - seg * 13) / 2;
        for (int i = 0; i < 8; i++)
        {
            dxp -= 8 * seg;
            Digit(second % 10, data[(dxp * 3 + dyp * stride)..], stride, seg);
            second /= 10;
            if (second == 0) break;
        }
    }

    private static void Rectangle(byte val, Span<byte> dst, int stride, int seg, int x, int y, int w, int h)
    {
        for (int i = 0; i < h * seg; i++) dst.Slice(seg * 3 * x + (seg * y + i) * stride, w * seg * 3).Fill(val);
    }

    private static ReadOnlySpan<byte> Segments => [1, 0, 5, 1, 1, 6, 5, 1, 1, 12, 5, 1, 0, 1, 1, 5, 0, 7, 1, 5, 6, 1, 1, 5, 6, 7, 1, 5];
    /// <summary>Bits: top, middle, bottom, left top, left bottom, right top, right bottom.</summary>
    private static ReadOnlySpan<byte> Masks => [1 | 4 | 8 | 16 | 32 | 64, 32 | 64, 1 | 2 | 4 | 16 | 32, 1 | 2 | 4 | 32 | 64, 2 | 8 | 32 | 64, 1 | 2 | 4 | 8 | 64, 1 | 2 | 4 | 8 | 16 | 64, 1 | 32 | 64, 127, 1 | 2 | 4 | 8 | 32 | 64];

    private static void Digit(int digit, Span<byte> dst, int stride, int seg)
    {
        Rectangle(0, dst, stride, seg, 0, 0, 8, 13);
        for (int i = 0; i < 7; i++)
            if ((Masks[digit] >> i & 1) != 0) Rectangle(255, dst, stride, seg, Segments[4 * i], Segments[4 * i + 1], Segments[4 * i + 2], Segments[4 * i + 3]);
    }
}

public sealed class TestSource2 : VideoSource
{
    private DrawContext _draw = null!;
    private uint _alpha;
    private readonly byte[] _noise = new byte[256];
    private readonly Dictionary<uint, DrawContext.Color> _colors = [];

    protected internal override void Init()
    {
        base.Init();
        _alpha = (uint)Options.Int("alpha", 0, 255) << 24;
    }

    protected internal override void QueryFormats() => SetFormats(DrawContext.SupportedFormats());

    protected internal override void ConfigureOutput(Link l)
    {
        _draw = DrawContext.Create(l);
        Width = _draw.RoundDown(false, Width);
        Height = _draw.RoundDown(true, Height);
        base.ConfigureOutput(l);
    }

    /// <summary>set_color, cached: the gradient uses at most 1536 different colours.</summary>
    private DrawContext.Color Color(uint argb)
    {
        if (!_colors.TryGetValue(argb, out var c)) _colors[argb] = c = _draw.MakeColor(argb << 8 | argb >> 24);
        return c;
    }

    private static uint Gradient(uint index)
    {
        uint si = index & 0xFF, sd = 0xFF - si;
        return (index >> 8) switch
        {
            0 => 0xFF0000 + (si << 8), 1 => 0x00FF00 + (sd << 16), 2 => 0x00FF00 + si,
            3 => 0x0000FF + (sd << 8), 4 => 0x0000FF + (si << 16), _ => 0xFF0000 + sd,
        };
    }

    private long Time(int num, int den) => MathUtil.RescaleQ(Pts, TimeBase, new(num, den));

    protected override void Draw(Frame f)
    {
        var (w, h, d) = (Width, Height, _draw);
        for (int i = 1, x = 0; i < 7; i++)
        {
            int x2 = d.RoundNear(false, (int)MathUtil.Rescale(i, w, 6));
            d.Fill(f, Color((uint)((i & 1) * 0xFF0000 | (i >> 1 & 1) * 0xFF00 | (i >> 2) * 0xFF) | _alpha), x, 0, x2 - x, h);
            x = x2;
        }
        if (h >= 64)
        {
            int dx = d.RoundUp(false, 1);
            uint y0 = (uint)Time(2, h - 16), g0 = (uint)Time(1, 128), period = 2 * (uint)(h - 16);
            for (int x = 0; x < w; x += dx)
            {
                uint g = (uint)((MathUtil.Rescale(x, 6 * 256, w) + g0) % (6 * 256));
                uint y = unchecked((uint)(y0 + MathUtil.Rescale(x, h / 2, w))) % period;
                if (y > h - 16) y = period - y;
                d.Fill(f, Color(Gradient(g) | _alpha), x, d.RoundNear(true, (int)y), dx, 16);
            }
        }
        if (w >= 64 && h >= 64)
        {
            Clock(f);
            Beat(f);
        }
        Noise(f);
        if (w >= 16 && h >= 16)
        {
            uint pw = (uint)w - 8, ph = (uint)h - 8;
            uint x = (uint)(Time(233, (int)(55 * pw)) % (pw << 1)), y = (uint)(Time(233, (int)(89 * ph)) % (ph << 1));
            if (x > pw) x = (pw << 1) - x;
            if (y > ph) y = (ph << 1) - y;
            d.Fill(f, Color(0xFF8000FF), d.RoundDown(false, (int)x), d.RoundDown(true, (int)y), 8, 8);
        }
        Text(f);
    }

    private void Clock(Frame f)
    {
        int l = Math.Min(Width, Height) - 32 >> 1, steps = Math.Max(4, l >> 5);
        int xc = (Width >> 2) + (Width >> 1), yc = Height >> 2, cycle = l << 2;
        for (int c = 0; c < 3; c++)
        {
            var color = Color(0xBBBBBBu ^ 0xFFu << (c << 3) | _alpha);
            int pos = (int)(Time(64 >> (c << 1), cycle) % cycle);
            int xh = pos < l ? pos : pos < 2 * l ? l : pos < 3 * l ? 3 * l - pos : 0;
            int yh = pos < l ? 0 : pos < 2 * l ? pos - l : pos < 3 * l ? l : cycle - pos;
            xh -= l >> 1;
            yh -= l >> 1;
            for (int i = 1; i <= steps; i++)
            {
                int x = _draw.RoundDown(false, (int)MathUtil.Rescale(xh, i, steps) + xc), y = _draw.RoundDown(true, (int)MathUtil.Rescale(yh, i, steps) + yc);
                _draw.Fill(f, color, x, y, 8, 8);
            }
        }
    }

    private void Beat(Frame f)
    {
        var d = _draw;
        int l = Math.Min(Width, Height) - 16 >> 2, cycle = l << 3, xc = Width >> 2, yc = (Height >> 2) + (Height >> 1);
        int size = (int)Time(4, cycle), step = size / l;
        size %= l;
        if ((step & 1) != 0) size = l - size;
        step = step >> 1 & 3;
        var color = Color(0xFF808080);
        int xm1 = d.RoundDown(false, xc - 8), xm2 = d.RoundUp(false, xc + 8), ym1 = d.RoundDown(true, yc - 8), ym2 = d.RoundUp(true, yc + 8);
        int x1 = d.RoundDown(false, xc - 4 - size), x2 = d.RoundUp(false, xc + 4 + size), y1 = d.RoundDown(true, yc - 4 - size), y2 = d.RoundUp(true, yc + 4 + size);
        if (step is 0 or 2) d.Fill(f, color, x1, ym1, x2 - x1, ym2 - ym1);
        if (step is 1 or 2) d.Fill(f, color, xm1, y1, xm2 - xm1, y2 - y1);
        if (step == 3) d.Fill(f, color, x1, y1, x2 - x1, y2 - y1);
    }

    private void Noise(Frame f)
    {
        int xmin = (int)MathUtil.Rescale(5, Width, 8), xmax = (int)MathUtil.Rescale(7, Width, 8), ymin = (int)MathUtil.Rescale(5, Height, 8), ymax = (int)MathUtil.Rescale(7, Height, 8);
        uint r = (uint)Pts;
        var color = Color(0xFF00FF80);
        for (int y = ymin; y + 15 < ymax; y += 16)
            for (int x = xmin; x + 15 < xmax; x += 16)
            {
                if (((x ^ y) & 16) != 0) continue;
                foreach (ref byte b in _noise.AsSpan())
                {
                    r = r * 1664525 + 1013904223;
                    b = (byte)(r >> 24);
                }
                _draw.BlendMask(f, color, _noise, 16, 16, 16, 3, x, y);
            }
    }

    private void Text(Frame f)
    {
        uint time = (uint)(Time(1, 1000) % 86400000);
        _draw.BlendRectangle(f, Color(0xC0000000), 2, 2, 100, 36);
        var color = Color(0xFFFF8000);
        Span<char> text = stackalloc char[64];
        text.TryWrite($"{time / 3600000:00}:{time / 60000 % 60:00}:{time / 1000 % 60:00}.{time % 1000:000}\n{Pts,12}", out int n);
        int x = 4, y = 4;
        foreach (char c in text[..n])
        {
            if (c == '\n') { x = 4; y += 16; continue; }
            _draw.BlendMask(f, color, VgaFont.Vga16.Slice(c * 16, 16), 1, 8, 16, 0, x, y);
            x += 8;
        }
    }
}
