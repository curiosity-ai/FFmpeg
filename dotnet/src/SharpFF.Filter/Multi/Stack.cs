// Port of libavfilter/vf_stack.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>hstack, vstack and xstack.</summary>
public sealed class StackFilter : SyncFilter
{
    private struct Item
    {
        public int X, Y;
    }

    private Item[] _items = [];
    private int _cols, _rows;
    private string? _layout;
    private uint? _fill;
    private DrawContext? _draw;
    private DrawContext.Color _color = null!;

    protected internal override void Init()
    {
        int n = Options.I("inputs");
        if (Name == "xstack")
        {
            _layout = Options.Get("layout");
            (_cols, _rows) = Options.Size("grid");
            if (Options.Str("fill") is not "none" and var c)
                try { _fill = ParseUtils.Color(c); }
                catch (SharpFFException) { }
            bool grid = _cols != 0 && _rows != 0;
            if (_layout is not null && grid) throw Invalid("Both layout and grid were specified. Only one is allowed.");
            if (_layout is null && !grid)
            {
                if (n != 2) throw Invalid("No layout or grid specified.");
                (_cols, _rows) = (2, 1);
            }
            if (_layout is null)
            {
                if (_rows > int.MaxValue / _cols) throw Invalid("xstack: grid too large");
                n = _rows * _cols;
            }
        }
        if (n > 65536) throw Invalid("too many inputs");
        _items = new Item[n];
        SetInputs(n);
    }

    protected internal override void QueryFormats() => SetFormats(_fill is not null ? DrawContext.SupportedFormats() : Formats(0, PixFmtFlags.Bitstream | PixFmtFlags.Palette));

    private Item Place(Link l, int x, int y) => x <= int.MaxValue - l.Width && y <= int.MaxValue - l.Height ? new() { X = x, Y = y } : throw Invalid("stack: picture too large");

    protected internal override void ConfigureOutput(Link o)
    {
        int w = In.Width, h = In.Height, n = Inputs.Length;
        if (Name == "vstack")
        {
            h = 0;
            for (int i = 0; i < n; h += Inputs[i++]!.Height)
            {
                if (Inputs[i]!.Width != w) throw Invalid($"Input {i} width {Inputs[i]!.Width} does not match input 0 width {w}.");
                _items[i] = Place(Inputs[i]!, 0, h);
            }
        }
        else if (Name == "hstack")
        {
            w = 0;
            for (int i = 0; i < n; w += Inputs[i++]!.Width)
            {
                if (Inputs[i]!.Height != h) throw Invalid($"Input {i} height {Inputs[i]!.Height} does not match input 0 height {h}.");
                _items[i] = Place(Inputs[i]!, w, 0);
            }
        }
        else if (_layout is null)
        {
            (w, h) = (0, 0);
            for (int r = 0, k = 0; r < _rows; r++)
            {
                int rh = Inputs[k]!.Height, x = 0;
                for (int c = 0; c < _cols; c++, k++)
                {
                    if (Inputs[k]!.Height != rh) throw Invalid($"Input {k} height {Inputs[k]!.Height} does not match current row's height {rh}.");
                    _items[k] = Place(Inputs[k]!, x, h);
                    x += Inputs[k]!.Width;
                }
                h += rh;
                if (r == 0) w = x;
                if (w != x) throw Invalid($"Row {r} width {x} does not match previous row width {w}.");
            }
        }
        else
        {
            if (_fill is { } c)
            {
                _draw = DrawContext.Create(In);
                _color = _draw.MakeColor(c);
            }
            var args = _layout.Split('|', StringSplitOptions.RemoveEmptyEntries);
            if (args.Length < n) throw Invalid("xstack: too few positions");
            Span<long> at = stackalloc long[2];
            for (int i = 0; i < n; i++)
            {
                var xy = args[i].Split('_', StringSplitOptions.RemoveEmptyEntries);
                if (xy.Length < 2) throw Invalid("xstack: position expected");
                for (int j = 0; j < 2; j++)
                {
                    at[j] = 0;
                    foreach (var t in xy[j].Split('+', StringSplitOptions.RemoveEmptyEntries)) at[j] += Term(t, i);
                    if (at[j] > int.MaxValue) throw Invalid("xstack: position too large");
                }
                _items[i] = Place(Inputs[i]!, (int)at[0], (int)at[1]);
                w = Math.Max(w, Inputs[i]!.Width + (int)at[0]);
                h = Math.Max(h, Inputs[i]!.Height + (int)at[1]);
            }
        }
        (o.Width, o.Height) = (w, h);
        for (int i = 1; i < n; i++) if (Inputs[i]!.FrameRate != o.FrameRate) { o.FrameRate = new(1, 0); break; }
        ConfigureAll(SyncExtend.Stop, Options.B("shortest") ? SyncExtend.Stop : SyncExtend.Infinity);
        Sync.Configure(null);
        o.TimeBase = Sync.TimeBase;
    }

    /// <summary>"wN", "hN" or a number, as sscanf reads them.</summary>
    private int Term(string t, int self)
    {
        bool w = t[0] == 'w', h = t[0] == 'h';
        int p = w || h ? 1 : 0, e;
        while (p < t.Length && char.IsWhiteSpace(t[p])) p++;
        e = p < t.Length && t[p] is '-' or '+' ? p + 1 : p;
        while (e < t.Length && char.IsAsciiDigit(t[e])) e++;
        if (!int.TryParse(t.AsSpan(p, e - p), out int v) || v < 0) throw Invalid($"xstack: invalid position '{t}'");
        if (!w && !h) return v;
        if (v == self || v >= Inputs.Length) throw Invalid($"xstack: invalid input in '{t}'");
        return w ? Inputs[v]!.Width : Inputs[v]!.Height;
    }

    protected override void OnEvent()
    {
        var o = NewVideo(Out);
        o.Pts = SyncPts;
        o.SampleAspectRatio = Out.Sar;
        _draw?.Fill(o, _color, 0, 0, o.Width, o.Height);
        var d = Out.Desc;
        for (int i = 0; i < _items.Length; i++)
        {
            var f = Sync.Peek(i)!;
            var (l, it) = (Inputs[i]!, _items[i]);
            for (int p = 0; p < d.PlaneCount; p++)
            {
                // the chroma of an input ends where the chroma of the next one starts
                int x = LineSize(d, p, it.X), bytes = LineSize(d, p, it.X + l.Width) - x, sub = p is 1 or 2 ? d.Log2ChromaH : 0;
                int y = MathUtil.CeilRShift(it.Y, sub), rows = MathUtil.CeilRShift(it.Y + l.Height, sub) - y;
                for (int k = 0; k < rows; k++) f.Row(p, k, bytes).CopyTo(o.Row(p, y + k, x + bytes)[x..]);
            }
        }
        Send(0, o);
    }

    private static int LineSize(PixFmtDescriptor d, int p, int w) => w == 0 ? 0 : d.LineSize(p, w);
}
