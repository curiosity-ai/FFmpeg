// Port of libavfilter/vf_rotate.c and vf_tile.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    private static void RegisterRotate()
    {
        Add("rotate", "angle|a=0 out_w|ow=iw out_h|oh=ih fillcolor|c=black bilinear=1", static () => new RotateFilter());
        Add("tile", "layout=6x5 nb_frames=0 margin=0 padding=0 color=black overlap=0 init_padding=0", static () => new TileFilter());
    }
}

public sealed class RotateFilter : Filter
{
    protected override bool NeedsTopDown => true;

    private const int IntPi = 3294199;
    private static readonly string[] s_vars = ["in_w", "iw", "in_h", "ih", "out_w", "ow", "out_h", "oh", "hsub", "vsub", "n", "t"];
    private readonly double[] _v = new double[12];
    private uint? _fill;
    private bool _bilinear;
    private int _planes;
    private Expr _angle = null!;
    private DrawContext _draw = null!;
    private DrawContext.Color? _color;

    protected override bool GenericTimeline => true;
    protected internal override void QueryFormats() => SetFormats(FormatLists.Of(Gbrp, Gbrap, Argb, Rgba, Abgr, Bgra, _0rgb, Rgb0, _0bgr, Bgr0, Rgb24, Bgr24, Gray, Yuv410p,
        Yuv444p, Yuvj444p, Yuv420p, Yuvj420p, Yuva444p, Yuva420p, Yuv420p10le, Yuva420p10le, Yuv444p10le, Yuva444p10le, Yuv420p12le, Yuv444p12le,
        Yuv444p16le, Yuva444p16le, Yuv420p16le, Yuva420p16le, Yuv444p9le, Yuva444p9le, Yuv420p9le, Yuva420p9le));

    protected internal override void Init()
    {
        if (Options.Str("fillcolor") != "none") _fill = Options.Color("fillcolor");
        _bilinear = Options.Bool("bilinear");
    }

    private double Rotated(double a, bool width)
    {
        double w = _v[0], h = _v[2];
        float s = (float)Math.Sin(a), c = (float)Math.Cos(a);
        return width ? Pos(h * s) + Pos(-w * c) + Pos(w * c) + Pos(-h * s) : Pos(-h * c) + Pos(-w * s) + Pos(h * c) + Pos(w * s);

        static double Pos(double x) => 0 > x ? 0 : x;
    }

    private Expr Parse(string option) => Expr.Parse(Options.Str(option), s_vars, [("rotw", a => Rotated(a, true)), ("roth", a => Rotated(a, false))]);

    protected internal override void ConfigureOutput(Link o)
    {
        _draw = DrawContext.Create(In);
        _color = _fill is { } c ? _draw.MakeColor(c) : null;
        Array.Fill(_v, double.NaN);
        _v[0] = _v[1] = In.Width;
        _v[2] = _v[3] = In.Height;
        (_v[8], _v[9]) = (1 << In.Desc.Log2ChromaW, 1 << In.Desc.Log2ChromaH);
        _planes = 0;
        _angle = Parse("angle");
        var width = Parse("out_w");
        _v[4] = _v[5] = width.EvalAfresh(_v);
        double h = Parse("out_h").Eval(_v);
        if (!Valid(h)) return;
        _v[6] = _v[7] = h;
        double w = width.EvalAfresh(_v);
        if (!Valid(w)) return;
        _v[4] = _v[5] = w;
        (o.Width, o.Height) = (CMath.ToInt(_v[4] + 0.5), CMath.ToInt(_v[6] + 0.5));
        _planes = _draw.Planes;

        // after its error message for a size that is infinite or not positive the C code goes on with the input size and draws only the background
        static bool Valid(double v) => double.IsNaN(v) ? throw SharpFFException.InvalidArgument("rotate: the output size is not a number") : double.IsFinite(v) && v > 0;
    }

    /// <summary>Sine of a / 2^20, scaled by 2^16.</summary>
    private static int IntSin(long a)
    {
        long res = 0;
        if (a < 0) a = IntPi - a;
        a %= 2 * IntPi;
        if (a >= IntPi * 3 / 2) a -= 2 * IntPi;
        if (a >= IntPi / 2) a = IntPi - a;
        long a2 = a * a / (1 << 20);
        for (int i = 2; i < 11; i += 2)
        {
            res += a;
            a = -a * a2 / ((1 << 20) * i * (i + 1));
        }
        return (int)(res + 8 >> 4);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var d = NewVideo(Out);
        d.CopyProps(f);
        _v[10] = In.FrameCount;
        _v[11] = f.Pts == FFConst.NoPts ? double.NaN : f.Pts * In.TimeBase.ToDouble();
        double angle = _angle.Eval(_v);
        int a = CMath.ToInt(angle * 65536 * 16), s = IntSin(a), c = IntSin((long)unchecked(a + IntPi / 2));
        if (_color is not null) _draw.Fill(d, _color, 0, 0, Out.Width, Out.Height);
        bool wide = In.Desc.Comp[0].Depth > 8;
        for (int p = 0; p < _planes; p++)
        {
            int hs = _draw.HSub[p], vs = _draw.VSub[p], step = _draw.PixelStep[p];
            int ow = MathUtil.CeilRShift(Out.Width, hs), oh = MathUtil.CeilRShift(Out.Height, vs), iw = MathUtil.CeilRShift(In.Width, hs), ih = MathUtil.CeilRShift(In.Height, vs);
            var src = f.Planes[p].Buffer!.Span[f.Planes[p].Offset..];
            int stride = f.Planes[p].Stride;
            const double eps = 1.1920929e-07f;
            int simple = Math.Abs(angle) < eps && ow == iw && oh == ih ? 0 : Math.Abs(angle - Math.PI / 2) < eps && ow == ih && oh == iw ? 1 :
                Math.Abs(angle - Math.PI) < eps && ow == iw && oh == ih ? 2 : Math.Abs(angle - 3 * Math.PI / 2) < eps && ow == ih && oh == iw ? 3 : -1;
            int x = unchecked(-(oh - 1) * s / 2 + -(ow - 1) * c / 2 + 65536 * (iw - 1) / 2), y = unchecked(-(oh - 1) * c / 2 + (ow - 1) * s / 2 + 65536 * (ih - 1) / 2);
            for (int j = 0; j < oh; j++, x = unchecked(x + s), y = unchecked(y + c))
            {
                var dst = d.Row(p, j, ow * step);
                switch (simple)
                {
                    case 0: f.Row(p, j, ow * step).CopyTo(dst); break;
                    case 1: Column(src[(j * step)..], stride, dst, step, true); break;
                    case 2: FilterUtil.Reverse(f.Row(p, oh - 1 - j, ow * step), dst, step); break;
                    case 3: Column(src[((oh - 1 - j) * step)..], stride, dst, step, false); break;
                    default:
                        if (!_bilinear) Nearest(src, stride, dst, step, x, y, c, s, iw, ih);
                        else if (wide) Bilinear16(src, stride, dst, x, y, c, s, iw, ih);
                        else if (step == 1) Bilinear8(src, stride, dst, x, y, c, s, iw, ih);
                        else BilinearPacked(src, stride, dst, step, x, y, c, s, iw, ih);
                        break;
                }
            }
        }
        Graph.Recycle(f);
        Send(0, d);
    }

    private static void Column(ReadOnlySpan<byte> src, int stride, Span<byte> dst, int step, bool up)
    {
        int n = dst.Length / step, o = up ? (n - 1) * stride : 0;
        if (up) stride = -stride;
        for (int i = 0; i < dst.Length; i += step, o += stride)
            for (int k = 0; k < step; k++) dst[i + k] = src[o + k];
    }

    /// <summary>The positions one outside of the picture avoid border artifacts.</summary>
    private static bool Inside(int x, int y, int w, int h) => (uint)((x >> 16) + 1) <= (uint)w + 1 && (uint)((y >> 16) + 1) <= (uint)h + 1;

    private static void Nearest(ReadOnlySpan<byte> src, int stride, Span<byte> dst, int step, int x, int y, int c, int s, int w, int h)
    {
        for (; dst.Length >= step; dst = dst[step..], x = unchecked(x + c), y = unchecked(y - s))
        {
            if (!Inside(x, y, w, h)) continue;
            int o = Math.Clamp(y >> 16, 0, h - 1) * stride + Math.Clamp(x >> 16, 0, w - 1) * step;
            for (int k = 0; k < step; k++) dst[k] = src[o + k];
        }
    }

    private static void Bilinear8(ReadOnlySpan<byte> src, int stride, Span<byte> dst, int x, int y, int c, int s, int w, int h)
    {
        for (int i = 0; i < dst.Length; i++, x = unchecked(x + c), y = unchecked(y - s))
        {
            if (!Inside(x, y, w, h)) continue;
            int x0 = Math.Clamp(x >> 16, 0, w - 1), y0 = Math.Clamp(y >> 16, 0, h - 1), fx = x & 0xFFFF, fy = y & 0xFFFF;
            int dx = x0 < w - 1 ? 1 : 0;
            var r0 = src.Slice(y0 * stride + x0, dx + 1);
            var r1 = src.Slice((y0 < h - 1 ? y0 + 1 : y0) * stride + x0, dx + 1);
            int s0 = (0x10000 - fx) * r0[0] + fx * r0[dx], s1 = (0x10000 - fx) * r1[0] + fx * r1[dx];
            dst[i] = (byte)((long)(0x10000 - fy) * s0 + (long)fy * s1 >> 32);
        }
    }

    private static void BilinearPacked(ReadOnlySpan<byte> src, int stride, Span<byte> dst, int step, int x, int y, int c, int s, int w, int h)
    {
        for (; dst.Length >= step; dst = dst[step..], x = unchecked(x + c), y = unchecked(y - s))
        {
            if (!Inside(x, y, w, h)) continue;
            int x0 = Math.Clamp(x >> 16, 0, w - 1), y0 = Math.Clamp(y >> 16, 0, h - 1), fx = x & 0xFFFF, fy = y & 0xFFFF;
            int dx = x0 < w - 1 ? step : 0;
            var r0 = src.Slice(y0 * stride + x0 * step, dx + step);
            var r1 = src.Slice((y0 < h - 1 ? y0 + 1 : y0) * stride + x0 * step, dx + step);
            for (int k = 0; k < step; k++)
            {
                int s0 = (0x10000 - fx) * r0[k] + fx * r0[dx + k], s1 = (0x10000 - fx) * r1[k] + fx * r1[dx + k];
                dst[k] = (byte)((long)(0x10000 - fy) * s0 + (long)fy * s1 >> 32);
            }
        }
    }

    private static void Bilinear16(ReadOnlySpan<byte> src, int stride, Span<byte> dst, int x, int y, int c, int s, int w, int h)
    {
        for (; dst.Length >= 2; dst = dst[2..], x = unchecked(x + c), y = unchecked(y - s))
        {
            if (!Inside(x, y, w, h)) continue;
            int x0 = Math.Clamp(x >> 16, 0, w - 1), y0 = Math.Clamp(y >> 16, 0, h - 1);
            long fx = x & 0xFFFF, fy = y & 0xFFFF;
            int dx = x0 < w - 1 ? 2 : 0;
            var r0 = src.Slice(y0 * stride + x0 * 2, dx + 2);
            var r1 = src.Slice((y0 < h - 1 ? y0 + 1 : y0) * stride + x0 * 2, dx + 2);
            long s0 = (0x10000 - fx) * BinaryPrimitives.ReadUInt16LittleEndian(r0) + fx * BinaryPrimitives.ReadUInt16LittleEndian(r0[dx..]);
            long s1 = (0x10000 - fx) * BinaryPrimitives.ReadUInt16LittleEndian(r1) + fx * BinaryPrimitives.ReadUInt16LittleEndian(r1[dx..]);
            BinaryPrimitives.WriteUInt16LittleEndian(dst, (ushort)((0x10000 - fy) * s0 + fy * s1 >> 32));
        }
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        if (cmd is not ("angle" or "a")) return false;
        _angle = Expr.Parse(arg, s_vars);
        return true;
    }
}

public sealed class TileFilter : Filter
{
    private int _w, _h, _margin, _padding, _overlap, _initPadding, _current, _frames;
    private DrawContext _draw = null!;
    private DrawContext.Color _blank = null!;
    private Frame? _out, _prev;

    protected internal override void QueryFormats() => SetFormats(DrawContext.SupportedFormats());

    protected internal override void Init()
    {
        (_w, _h) = ParseUtils.VideoSize(Options.Str("layout"));
        _frames = Options.Int("nb_frames", 0);
        _margin = Options.Int("margin", 0, 1024);
        _padding = Options.Int("padding", 0, 1024);
        _overlap = Options.Int("overlap", 0);
        _initPadding = Options.Int("init_padding", 0);
        long total = (long)_w * _h;
        if (_w <= 0 || _h <= 0 || total > int.MaxValue) throw SharpFFException.InvalidArgument($"Tile size {_w}x{_h} is insane.");
        if (_frames == 0) _frames = (int)total;
        else if (_frames > total) throw SharpFFException.InvalidArgument($"nb_frames must be less than or equal to {_w}x{_h}={total}");
        if (_overlap >= _frames) _overlap = _frames - 1;
        if (_initPadding < _frames) _current = _initPadding;
    }

    protected internal override void ConfigureOutput(Link o)
    {
        long w = (long)_w * In.Width + (_w - 1L) * _padding + 2 * _margin, h = (long)_h * In.Height + (_h - 1L) * _padding + 2 * _margin;
        if (w > int.MaxValue || h > int.MaxValue) throw SharpFFException.InvalidArgument($"Total size {w}x{h} is too much.");
        (o.Width, o.Height) = ((int)w, (int)h);
        o.FrameRate = In.FrameRate * new Rational(1, _frames - _overlap);
        _draw = DrawContext.Create(In);
        _blank = _draw.MakeColor(Options.Color("color"));
    }

    private (int X, int Y) Position(int i) => (_margin + (In.Width + _padding) * (i % _w), _margin + (In.Height + _padding) * (i / _w));

    protected override void OnFrame(int pad, Frame f)
    {
        if (_out is null)
        {
            _out = NewVideo(Out);
            _out.CopyProps(f);
            if (_margin != 0 || _padding != 0 || _initPadding != 0) _draw.Fill(_out, _blank, 0, 0, Out.Width, Out.Height);
            else if (_frames < _w * _h)
            {
                // tiles that are never written: the frame pool of C hands out zeroed memory
                var desc = PixelFormats.Get(Out.PixelFormat);
                for (int p = 0; p < desc.PlaneCount; p++)
                    for (int r = 0; r < desc.PlaneHeight(p, Out.Height); r++) _out.Row(p, r, desc.LineSize(p, Out.Width)).Clear();
            }
            _initPadding = 0;
        }
        if (_prev is not null)
            for (int i = _frames - _overlap; i < _frames; i++)
            {
                var (sx, sy) = Position(i);
                var (dx, dy) = Position(i - (_frames - _overlap));
                _draw.Copy(_out, _prev, dx, dy, sx, sy, In.Width, In.Height);
            }
        var (x, y) = Position(_current);
        _draw.Copy(_out, f, x, y, 0, 0, In.Width, In.Height);
        Graph.Recycle(f);
        if (++_current == _frames) Finish();
    }

    private void Finish()
    {
        var o = _out!;
        for (; _current < _frames; _current++)
        {
            var (x, y) = Position(_current);
            _draw.Fill(o, _blank, x, y, In.Width, In.Height);
        }
        _current = _overlap;
        if (_current != 0)
        {
            if (_prev is not null) Graph.Recycle(_prev);
            _prev = Clone(o);
        }
        _out = null;
        Send(0, o);
    }

    protected override void OnEof(int pad, long pts)
    {
        if (_current != 0 && _out is not null) Finish();
        base.OnEof(pad, pts);
    }

    public override void Dispose()
    {
        _out?.Dispose();
        _prev?.Dispose();
    }
}
