// Port of libavfilter/vf_datascope.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using SharpFF.Util;

namespace SharpFF.Filter;

public abstract class DataScope : VideoScopeFilter
{
    private protected DrawContext Draw = null!;
    private protected DrawContext.Color Picked = new();
    private protected readonly int[] Value = new int[4], Map = [0, 1, 2, 3];
    private protected bool Rgb;
    private protected int Comps => Draw.Desc.NbComponents;

    protected internal override void QueryFormats() => SetFormats(DrawContext.SupportedFormats());

    private protected DrawContext.Color Make(byte r, byte g, byte b, byte a = 255) => Draw.MakeColor((uint)r << 24 | (uint)g << 16 | (uint)b << 8 | a);

    private protected void Text(Frame f, DrawContext.Color color, int x0, int y0, ReadOnlySpan<char> text, bool vertical = false)
    {
        for (int x = x0; text.Length > 0; text = text[1..])
        {
            Draw.BlendMask(f, color, VgaFont.Cga.Slice(text[0] * 8, 8), 1, 8, 8, 0, x, y0);
            if (vertical) y0 += 8;
            else x += 8;
        }
    }

    /// <summary>pick_color: the raw samples of a pixel, as values and as a colour for drawing.</summary>
    private protected void Pick(Frame f, int x, int y)
    {
        Value.AsSpan().Clear();
        foreach (var c in Picked.Comp) c.AsSpan().Clear();
        Picked.Rgba = 255;
        int size = Depth <= 8 ? 1 : 2, planes = Draw.Planes;
        for (int p = 0; p < planes; p++)
        {
            int n = planes == 1 ? 4 : 1, step = planes == 1 ? Draw.PixelStep[0] : size, col = (x >> Draw.HSub[p]) * step, row = y >> Draw.VSub[p];
            // C reads four samples of a packed or gray format, whatever it has; past the row this port sees 0
            var s = f.Row(p, row, planes == 1 ? MathUtil.CeilRShift(f.Width, Draw.HSub[p]) * step : col + size)[col..];
            for (int i = 0; i < n && (i + 1) * size <= s.Length; i++)
            {
                int v = size == 1 ? s[i] : BinaryPrimitives.ReadUInt16LittleEndian(s[(2 * i)..]);
                Value[p + i] = v;
                Set(Picked, p, i, v);
            }
        }
    }

    private protected void Set(DrawContext.Color c, int plane, int i, int v)
    {
        if (Depth <= 8) c.Comp[plane][i] = (byte)v;
        else BinaryPrimitives.WriteUInt16LittleEndian(c.Comp[plane].AsSpan(2 * i), (ushort)v);
    }

    private protected int Get(DrawContext.Color c, int plane, int i) => Depth <= 8 ? c.Comp[plane][i] : BinaryPrimitives.ReadUInt16LittleEndian(c.Comp[plane].AsSpan(2 * i));

    private protected void MapRgb(Link l)
    {
        Rgb = l.Desc.Has(PixFmtFlags.Rgb);
        for (int i = 0; Rgb && i < l.Desc.NbComponents; i++) Map[i] = l.Desc.PlaneCount > 1 ? l.Desc.Comp[i].Plane : l.Desc.Comp[i].Offset / (Depth > 8 ? 2 : 1);
    }

    private protected static string Zero(double v, int decimals, int width)
    {
        string s = CFloat(v, decimals);
        return double.IsFinite(v) ? s.PadLeft(width, '0') : s.PadLeft(width);
    }
}

public sealed class DataScopeFilter : DataScope
{
    private DrawContext.Color _yellow = null!, _white = null!, _black = null!, _gray = null!, _reverse = null!;
    private int _chars;

    protected internal override void ConfigureInput(Link l)
    {
        Draw = DrawContext.Create(l);
        _white = Make(255, 255, 255);
        _black = Make(0, 0, 0, (byte)(Options.F("opacity") * 255));
        _yellow = Make(255, 255, 0);
        _gray = Make(77, 77, 77);
        _reverse = new() { Rgba = 255 };
        _chars = (l.Desc.Comp[0].Depth + 7) / 8 * 2 + Options.I("format");
    }

    protected internal override void ConfigureOutput(Link o)
    {
        (o.Width, o.Height) = Options.Size("size");
        o.Sar = new(1, 1);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int components = Options.I("components"), n = Math.Max(Draw.Planes, Comps), rows = 0, x0 = Options.I("x"), y0 = Options.I("y"), mode = Options.I("mode"), xoff = 0, yoff = 0;
        var o = NewVideo(Out);
        o.CopyProps(f);
        Draw.Fill(o, _black, 0, 0, o.Width, o.Height);
        for (int p = 0; p < n; p++) if ((components & 1 << p) != 0) rows++;
        rows = Math.Max(rows, 1);
        int cw = _chars * 10, ch = rows * 12;
        Span<char> text = stackalloc char[16];
        if (Options.B("axis"))
        {
            xoff = 10 * Number(text, y0 + o.Height / ch);
            yoff = 10 * Number(text, x0 + o.Width / cw);
            for (int y = 0; y < (o.Height - yoff) / ch; y++)
            {
                int len = Number(text, y0 + y), at = yoff + y * ch + (rows + 1) * rows;
                Draw.Fill(o, _gray, 0, at - 2, xoff, 10);
                Text(o, _yellow, 2, at, text[..len]);
            }
            for (int x = 0; x < (o.Width - xoff) / cw; x++)
            {
                int len = Number(text, x0 + x), at = xoff + x * cw + 2 * _chars;
                Draw.Fill(o, _gray, at - 2, 0, 10, yoff);
                Text(o, _yellow, at, 2, text[..len], vertical: true);
            }
        }
        int w = (int)Math.Min((o.Width - xoff) / cw, (long)f.Width - x0), h = (int)Math.Min((o.Height - yoff) / ch, (long)f.Height - y0);
        // hexadecimal with two or four digits, decimal with three or five
        ReadOnlySpan<char> format = Options.I("format") == 0 ? _chars == 2 ? "X2" : "X4" : _chars == 3 ? "D3" : "D5";
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                Pick(f, x + x0, y + y0);
                int left = xoff + x * cw, top = yoff + y * ch, line = 0;
                if (mode == 2)
                {
                    int max = (1 << Depth) - 1, mid = Depth <= 8 ? 127 : (max + 1) / 2;
                    for (int p = 0; p < Draw.Planes; p++)
                        for (int i = 0; i < 3; i++) Set(_reverse, p, i, Get(Picked, p, i) > mid ? 0 : Depth <= 8 ? 255 : max);
                    Draw.Fill(o, Picked, left, top, cw, ch);
                }
                for (int p = 0; p < n; p++)
                {
                    if ((components & 1 << p) == 0) continue;
                    Value[p].TryFormat(text, out int len, format, CultureInfo.InvariantCulture);
                    Text(o, mode switch { 0 => _white, 1 => Picked, _ => _reverse }, left + 2, top + line++ * 10 + 2, text[..len]);
                }
            }
        Graph.Recycle(f);
        Send(0, o);

        static int Number(Span<char> s, int v)
        {
            v.TryFormat(s, out int len, provider: CultureInfo.InvariantCulture);
            return len;
        }
    }

    protected override void OnOptionsChanged() => ConfigureInput(In);
}

public sealed class PixScopeFilter : DataScope
{
    private DrawContext.Color _dark = null!, _black = null!, _white = null!;
    private readonly DrawContext.Color[] _colors = new DrawContext.Color[4];
    private readonly ushort[] _values = new ushort[4 * 80 * 80];
    private int _x, _y, _w, _h;

    protected internal override void ConfigureInput(Link l)
    {
        Draw = DrawContext.CreateDefault(l.Desc);
        _dark = Make(0, 0, 0, (byte)(Options.F("o") * 255));
        _black = Make(0, 0, 0);
        _white = Make(255, 255, 255);
        MapRgb(l);
        DrawContext.Color red = Make(255, 0, 0), green = Make(0, 255, 0), blue = Make(0, 0, 255);
        (_colors[0], _colors[1], _colors[2], _colors[3]) = Rgb ? (red, green, blue, _white) : (_white, blue, red, _white);
        if (l.Width < 640 || l.Height < 480) throw Invalid("min supported resolution is 640x480");
        (_w, _h) = (Options.I("w"), Options.I("h"));
        (_x, _y) = ((int)(Options.F("x") * (l.Width - 1)), (int)(Options.F("y") * (l.Height - 1)));
        if (_x + _w >= l.Width || _y + _h >= l.Height) (_x, _y) = (Math.Min(_x, l.Width - _w), Math.Min(_y, l.Height - _h));
    }

    protected override void OnFrame(int pad, Frame f)
    {
        const int Ww = 300, Wh = 480;
        Span<int> max = stackalloc int[4], min = [int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue];
        Span<float> average = stackalloc float[4];
        Span<double> std = stackalloc double[4], rms = stackalloc double[4];
        max.Clear();
        average.Clear();
        std.Clear();
        rms.Clear();
        var o = Clone(f);
        MakeWritable(o);
        int w = Ww / _w, h = Ww / _h, n = _w * _h;
        float wx = Options.F("wx"), wy = Options.F("wy");
        int x0 = (int)((f.Width - Ww) * Math.Abs(wx)), y0 = (int)((f.Height - Wh) * Math.Abs(wy));
        if (wx < 0 && Hidden()) x0 = (int)((f.Width - Ww) * (1 + wx));
        if (wy < 0 && Hidden()) y0 = (int)((f.Height - Wh) * (1 + wy));
        bool Hidden() => _x + _w >= x0 && _x + _w <= x0 + Ww && _y + _h >= y0 && _y + _h <= y0 + Wh;
        Draw.BlendRectangle(o, _dark, x0, y0, Ww, Wh);
        for (int y = 0; y < _h; y++)
            for (int x = 0; x < _w; x++)
            {
                Pick(f, x + _x, y + _y);
                Draw.Fill(o, Picked, x * w + (Ww - 4 - _w * w) / 2 + x0, y * h + 2 + y0, w, h);
                for (int i = 0; i < 4; i++)
                {
                    int v = Value[i];
                    _values[(y * _w + x) * 4 + i] = (ushort)v;
                    rms[i] += (double)v * v;
                    average[i] += v;
                    (min[i], max[i]) = (Math.Min(min[i], v), Math.Max(max[i], v));
                }
            }
        Draw.BlendRectangle(o, _black, _x - 2, _y - 2, _w + 4, 1);
        Draw.BlendRectangle(o, _white, _x - 1, _y - 1, _w + 2, 1);
        Draw.BlendRectangle(o, _white, _x - 1, _y - 1, 1, _h + 2);
        Draw.BlendRectangle(o, _black, _x - 2, _y - 2, 1, _h + 4);
        Draw.BlendRectangle(o, _white, _x - 1, _y + 1 + _h, _w + 3, 1);
        Draw.BlendRectangle(o, _black, _x - 2, _y + 2 + _h, _w + 4, 1);
        Draw.BlendRectangle(o, _white, _x + 1 + _w, _y - 1, 1, _h + 2);
        Draw.BlendRectangle(o, _black, _x + 2 + _w, _y - 2, 1, _h + 5);
        for (int i = 0; i < 4; i++) (rms[i], average[i]) = (Math.Sqrt(rms[i] / n), average[i] / n);
        for (int i = 0; i < 4; i++)
        {
            // in the order of the C arrays, which are filled by row as well
            for (int k = 0; k < n; k++)
            {
                float d = _values[4 * k + i] - average[i];
                std[i] += d * d;
            }
            std[i] = Math.Sqrt(std[i] / n);
        }
        int tx = x0 + 28, ty = y0 + Ww;
        Text(o, _white, tx, ty + 5, "CH   AVG    MIN    MAX    RMS");
        for (int i = 0; i < Comps; i++)
        {
            int c = Map[i];
            Text(o, _colors[i], tx, ty + 15 * (i + 1), Inv($"{(Rgb ? "RGBA" : "YUVA")[i]}  {Zero(average[c], 1, 7)} {min[c]:D5} {max[c]:D5} {Zero(rms[c], 1, 7)}"));
        }
        Text(o, _white, tx, ty + 15 * 5, "CH   STD");
        for (int i = 0; i < Comps; i++) Text(o, _colors[i], tx, ty + 15 * (i + 6), Inv($"{(Rgb ? "RGBA" : "YUVA")[i]}  {Zero(std[Map[i]], 2, 7)}"));
        Graph.Recycle(f);
        Send(0, o);
    }

    protected override void OnOptionsChanged() => ConfigureInput(In);
}

public sealed class OscilloscopeFilter : DataScope
{
    private DrawContext.Color _dark = null!, _white = null!, _gray = null!;
    private readonly DrawContext.Color[] _colors = new DrawContext.Color[4];
    private ushort[] _values = [];
    private int _count, _x1, _y1, _x2, _y2, _ox, _oy, _w, _h, _max;

    protected internal override void ConfigureInput(Link l)
    {
        Draw = DrawContext.CreateDefault(l.Desc);
        _white = Make(255, 255, 255);
        _gray = Make(128, 128, 128);
        _dark = Make(0, 0, 0, (byte)(Options.F("o") * 255));
        MapRgb(l);
        if (Rgb) (_colors[0], _colors[1], _colors[2], _colors[3]) = (Make(255, 0, 0), Make(0, 255, 0), Make(0, 0, 255), _white);
        else (_colors[0], _colors[1], _colors[2], _colors[3]) = (_white, Make(0, 255, 255), Make(255, 0, 255), _white);
        _max = 1 << Depth;
        double diagonal = Math.Sqrt((double)l.Width * l.Width + (double)l.Height * l.Height);
        _values = new ushort[4 * ((int)diagonal + 2)];
        (_h, _w) = ((int)(Options.F("th") * l.Height), (int)(Options.F("tw") * l.Width));
        int size = (int)((int)diagonal * Options.F("s"));
        double tilt = (Options.F("t") - 0.5) * Math.PI;
        int cx = (int)(Options.F("x") * (l.Width - 1)), cy = (int)(Options.F("y") * (l.Height - 1));
        _x1 = (int)(cx - size / 2.0 * Math.Cos(tilt));
        _x2 = (int)(cx + size / 2.0 * Math.Cos(tilt));
        _y1 = (int)(cy - size / 2.0 * Math.Sin(tilt));
        _y2 = (int)(cy + size / 2.0 * Math.Sin(tilt));
        (_ox, _oy) = ((int)((l.Width - _w) * Options.F("tx")), (int)((l.Height - _h) * Options.F("ty")));
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int components = Options.I("c"), comps = Comps;
        bool stats = Options.B("st");
        MakeWritable(f);
        _count = 0;
        Trace(f, _x1, _y1, _x2, _y2, null, (int)(In.FrameCount + 1 & 1));
        Draw.BlendRectangle(f, _dark, _ox, _oy, _w, _h + (stats ? 20 : 0));
        if (Options.B("g") && f.Height >= 10)
        {
            Draw.Fill(f, _gray, _ox, _oy, _w - 1, 1);
            for (int i = 1; i < 5; i++) Draw.Fill(f, _gray, _ox, _oy + i * (_h - 1) / 4, _w, 1);
            for (int i = 0; i < 10; i++) Draw.Fill(f, _gray, _ox + i * (_w - 1) / 10, _oy, 1, _h);
            Draw.Fill(f, _gray, _ox + _w - 1, _oy, 1, _h);
        }
        for (int i = 1; i < _count; i++)
            for (int c = 0; c < comps; c++)
            {
                if ((1 << c & components) == 0) continue;
                int now = _h - _values[4 * i + Map[c]] * _h / _max, before = _h - _values[4 * i - 4 + Map[c]] * _h / _max;
                Trace(f, _ox + i * _w / _count, _oy + now, _ox + (i - 1) * _w / _count, _oy + before, _colors[c], 0);
            }
        if (stats && _h > 10 && _w > 280 * System.Numerics.BitOperations.PopCount((uint)components))
            for (int c = 0, k = 0; c < comps; c++)
            {
                if ((1 << c & components) == 0) continue;
                int min = int.MaxValue, max = 0;
                float sum = 0;
                for (int i = 0; i < _count; i++)
                {
                    int v = _values[4 * i + Map[c]];
                    (min, max, sum) = (Math.Min(min, v), Math.Max(max, v), sum + v);
                }
                Text(f, _white, _ox + 2 + 280 * k++, _oy + _h + 4, Inv($"{(Rgb ? "RGBA" : "YUVA")[c]} avg:{CFloat(sum / _count, 1)} min:{min} max:{max}"));
            }
        Send(0, f);
    }

    /// <summary>A line of the colour; without one the samples on the line are read, and replaced by dots if the scope is shown.</summary>
    private void Trace(Frame f, int x0, int y0, int x1, int y1, DrawContext.Color? color, int state)
    {
        if (color is not null && Depth <= 8 && Draw.Planes > 1)
        {
            for (int p = 0; p < Draw.Planes; p++) Line(f, p, x0, y0, x1, y1, color.Comp[p][0]);
            return;
        }
        int dx = Math.Abs(x1 - x0), sx = x0 < x1 ? 1 : -1, dy = Math.Abs(y1 - y0), sy = y0 < y1 ? 1 : -1, err = (dx > dy ? dx : -dy) / 2;
        bool scope = color is null && Options.B("sc");
        while (true)
        {
            if ((uint)x0 < (uint)f.Width && (uint)y0 < (uint)f.Height)
            {
                if (color is not null) for (int p = 0; p < Draw.Planes; p++) Put(p, color, 0);
                else
                {
                    Pick(f, x0, y0);
                    for (int i = 0; i < 4; i++) _values[4 * _count + i] = (ushort)Value[i];
                    _count++;
                    if (scope) Put(0, null, (_max - 1) * (_count + state & 1));
                }
            }
            if (x0 == x1 && y0 == y1) break;
            int e2 = err;
            if (e2 > -dx) (err, x0) = (err - dy, x0 + sx);
            if (e2 < dy) (err, y0) = (err + dx, y0 + sy);
        }

        void Put(int p, DrawContext.Color? c, int v)
        {
            bool packed = Draw.Planes == 1, wide = Draw.Desc.Comp[p].Depth != 8;
            int step = packed ? Draw.PixelStep[0] : wide ? 2 : 1, n = packed ? Comps : 1, size = wide ? 2 : 1;
            var d = f.Row(p, y0 >> Draw.VSub[p], MathUtil.CeilRShift(f.Width, Draw.HSub[p]) * step)[((x0 >> Draw.HSub[p]) * step)..];
            for (int i = 0; i < n; i++)
            {
                int s = c is null ? v : Get(c, p, i);
                if (!wide) d[i] = (byte)s;
                else if (i + 2 <= d.Length) BinaryPrimitives.WriteUInt16LittleEndian(d[i..], (ushort)s); // C steps by bytes here
            }
        }
    }

    /// <summary>A line in one plane of 8 bits.</summary>
    private void Line(Frame f, int p, int x0, int y0, int x1, int y1, byte v)
    {
        int dx = Math.Abs(x1 - x0), sx = x0 < x1 ? 1 : -1, dy = Math.Abs(y1 - y0), sy = y0 < y1 ? 1 : -1, err = (dx > dy ? dx : -dy) / 2;
        int w = f.Width, h = f.Height, hs = Draw.HSub[p], vs = Draw.VSub[p], stride = f.Stride(p), at = f.Planes[p].Offset;
        var d = f.Planes[p].Buffer!.Span;
        while (true)
        {
            if ((uint)x0 < (uint)w && (uint)y0 < (uint)h) d[at + (y0 >> vs) * stride + (x0 >> hs)] = v;
            if (x0 == x1 && y0 == y1) break;
            int e2 = err;
            if (e2 > -dx) (err, x0) = (err - dy, x0 + sx);
            if (e2 < dy) (err, y0) = (err + dx, y0 + sy);
        }
    }

    protected override void OnOptionsChanged() => ConfigureInput(In);
}
