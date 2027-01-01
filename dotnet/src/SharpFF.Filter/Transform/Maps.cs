// Port of libavfilter/vf_displace.c, vf_remap.c, vf_zoompan.c, vf_tiltandshift.c, vf_feedback.c and vf_geq.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using System.Runtime.CompilerServices;
using System.Buffers.Binary;
using SharpFF.SwScale;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterTransformMore()
    {
        Add("displace", static () => new DisplaceFilter());
        Add("remap", static () => new RemapFilter());
        Add("zoompan", static () => new ZoomPanFilter());
        Add("tiltandshift", static () => new TiltAndShiftFilter());
        Add("feedback", static () => new FeedbackFilter());
        Add("geq", static () => new GeqFilter());
        RegisterTransformEnd();
    }

    static partial void RegisterTransformEnd();
}

/// <summary>A filter with a picture and two maps.</summary>
public abstract class MapFilter : SyncFilter
{
    protected internal override void Init() => SetInputs(3);

    protected void ConfigureMaps(Link o)
    {
        o.FrameRate = In.FrameRate;
        ConfigureAll(SyncExtend.Null, SyncExtend.Infinity);
        (Sync[0].Sync, Sync[0].Before, Sync[0].After) = (2, SyncExtend.Stop, SyncExtend.Stop);
        Sync.Configure(null);
        o.TimeBase = Sync.TimeBase;
    }
}

public sealed class DisplaceFilter : MapFilter
{
    protected internal override void ConfigureOutput(Link o)
    {
        foreach (var l in Inputs) if (l!.Width != In.Width || l.Height != In.Height) throw Invalid("First input link parameters do not match the corresponding second and third input link parameters");
        ConfigureMaps(o);
    }

    protected override void OnEvent()
    {
        Frame f = Sync.Peek(0)!, o;
        // without both maps (they start later) the picture as it is, where C reads a null pointer
        if (!Enabled || Sync.Peek(1) is not { } xs || Sync.Peek(2) is not { } ys) o = Clone(f);
        else
        {
            o = NewLike(f);
            bool rgb = In.Desc.Has(PixFmtFlags.Rgb), planar = In.Desc.PlaneCount > 1 || In.Desc.NbComponents == 1;
            int step = planar ? 1 : In.Desc.Comp[0].Step;
            for (int k = 0; k < In.Desc.NbComponents; k++)
            {
                int p = planar ? k : 0, c = planar ? 0 : k;
                Plane(f, xs, ys, o, p, c, step, PlaneW(p), PlaneH(p), rgb || k == 3 ? 0 : k == 0 ? 16 : 128);
            }
        }
        o.Pts = SyncPts;
        Send(0, o);
    }

    private static int Mirror(int v, int n)
    {
        if (v < 0) return -v < n ? -v : -v % n;
        return v < 2 * n ? 2 * n - 1 - v : n - v % n - 1;
    }

    /// <summary>A row with clamped or mirrored coordinates, which are at most 128 outside of a plane that is larger than that.</summary>
    private static void Eights(ReadOnlySpan<byte> src, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d, int y, int stride, int w, int h, bool mirror)
    {
        Span<int> at = stackalloc int[8];
        Vector256<int> right = Vector256.Create(w - 1), bottom = Vector256.Create(h - 1), pitch = Vector256.Create(stride);
        var column = Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7) - Vector256.Create(128);
        for (int x = 0; ; x += 8)
        {
            // the last eight pixels may overlap those before
            x = Math.Min(x, d.Length - 8);
            var u = Wide(a, x) + column + Vector256.Create(x);
            var v = Wide(b, x) + Vector256.Create(y - 128);
            if (mirror)
            {
                u = Vector256.Abs(u);
                v = Vector256.Abs(v);
                // 2 * n - 1 - v from n on
                u += Vector256.GreaterThan(u, right) & (right + right + Vector256<int>.One - u - u);
                v += Vector256.GreaterThan(v, bottom) & (bottom + bottom + Vector256<int>.One - v - v);
            }
            else
            {
                u = Vector256.Min(Vector256.Max(u, Vector256<int>.Zero), right);
                v = Vector256.Min(Vector256.Max(v, Vector256<int>.Zero), bottom);
            }
            (v * pitch + u).CopyTo(at);
            var to = d.Slice(x, 8);
            for (int k = 0; k < 8; k++) to[k] = src[at[k]];
            if (x == d.Length - 8) return;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Wide(ReadOnlySpan<byte> s, int x)
        {
            var t = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(x, 8))).AsByte());
            return Vector256.Create(Vector128.WidenLower(t), Vector128.WidenUpper(t)).AsInt32();
        }
    }

    private void Plane(Frame f, Frame xs, Frame ys, Frame o, int p, int c, int step, int w, int h, int blank)
    {
        int edge = Options.I("edge"), stride = f.Stride(p);
        ReadOnlySpan<byte> src = f.Data(p)[c..];
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> a = xs.Row(p, y, w * step)[c..], b = ys.Row(p, y, w * step)[c..];
            var d = o.Row(p, y, w * step)[c..];
            int i = 0;
            if (step == 1 && edge is 1 or 3 && h >= 256 && w >= 256)
            {
                Eights(src, a[..w], b[..w], d[..w], y, stride, w, h, edge == 3);
                continue;
            }
            switch (edge)
            {
                case 0:
                    for (int x = 0; x < w && (uint)i < (uint)a.Length && (uint)i < (uint)b.Length && (uint)i < (uint)d.Length; x++, i += step)
                    {
                        int v = y + b[i] - 128, u = x + a[i] - 128;
                        d[i] = (uint)v >= (uint)h || (uint)u >= (uint)w ? (byte)blank : src[v * stride + u * step];
                    }
                    break;
                case 1:
                    for (int x = 0; x < w && (uint)i < (uint)a.Length && (uint)i < (uint)b.Length && (uint)i < (uint)d.Length; x++, i += step)
                        d[i] = src[Math.Clamp(y + b[i] - 128, 0, h - 1) * stride + Math.Clamp(x + a[i] - 128, 0, w - 1) * step];
                    break;
                case 2:
                    for (int x = 0; x < w; x++, i += step)
                    {
                        int v = y + b[i] - 128, u = x + a[i] - 128;
                        if ((uint)v >= (uint)h && (v %= h) < 0) v += h;
                        if ((uint)u >= (uint)w && (u %= w) < 0) u += w;
                        d[i] = src[v * stride + u * step];
                    }
                    break;
                default:
                    for (int x = 0; x < w && (uint)i < (uint)a.Length && (uint)i < (uint)b.Length && (uint)i < (uint)d.Length; x++, i += step)
                    {
                        int v = y + b[i] - 128, u = x + a[i] - 128;
                        if ((uint)v >= (uint)h) v = Mirror(v, h);
                        if ((uint)u >= (uint)w) u = Mirror(u, w);
                        d[i] = src[v * stride + u * step];
                    }
                    break;
            }
        }
    }
}

public sealed class RemapFilter : MapFilter
{
    private readonly int[] _fill = new int[4];

    protected internal override void QueryFormats()
    {
        int[] f = List(Options.I("format") == 0 ? "remap.pix_fmts" : "remap.gray_pix_fmts");
        var set = ValueSet<int>.Of(f);
        In.In.Formats = Out.Out.Formats = set;
        set = ValueSet<int>.Of(List("remap.map_fmts"));
        Inputs[1]!.In.Formats = Inputs[2]!.In.Formats = set;
    }

    protected internal override void ConfigureOutput(Link o)
    {
        Link x = Inputs[1]!, y = Inputs[2]!;
        if (x.Width != y.Width || x.Height != y.Height) throw Invalid("the sizes of the second and third input differ");
        FilterUtil.FillColor(In.Desc, Options.Color("fill"), _fill);
        (o.Width, o.Height, o.Sar) = (x.Width, x.Height, In.Sar);
        ConfigureMaps(o);
    }

    protected override void OnEvent()
    {
        Frame f = Sync.Peek(0)!, o = NewVideo(Out);
        // null when the maps start later: every pixel is then out of range, where C reads a null pointer
        Frame? xs = Sync.Peek(1), ys = Sync.Peek(2);
        o.CopyProps(f);
        bool planar = In.Desc.PlaneCount > 1 || In.Desc.NbComponents == 1;
        int bytes = Depth > 8 ? 2 : 1, step = planar ? bytes : In.Desc.Comp[0].Step, n = o.Width;
        for (int k = 0; k < In.Desc.NbComponents; k++)
        {
            int p = planar ? k : 0, c = planar ? 0 : k * bytes, stride = f.Stride(p), fill = _fill[k], w = f.Width, h = f.Height;
            ReadOnlySpan<byte> src = f.Data(p)[c..];
            for (int y = 0; y < o.Height; y++)
            {
                ReadOnlySpan<byte> a = xs is null ? default : xs.Row(0, y, 2 * n), b = ys is null ? default : ys.Row(0, y, 2 * n);
                var d = o.Row(p, y, n * step)[c..];
                for (int x = 0, i = 0; x < n; x++, i += step)
                {
                    int u = a.IsEmpty ? int.MaxValue : U16.Get(a, x), v = b.IsEmpty ? int.MaxValue : U16.Get(b, x);
                    if (bytes == 1) d[i] = u < w && v < h ? src[v * stride + u * step] : (byte)fill;
                    else U16.Put(d[i..], 0, u < w && v < h ? U16.Get(src[(v * stride + u * step)..], 0) : fill);
                }
            }
        }
        o.Pts = SyncPts;
        Send(0, o);
    }
}

public sealed class ZoomPanFilter : QueueFilter
{
    private static readonly string[] s_names = ["in_w", "iw", "in_h", "ih", "out_w", "ow", "out_h", "oh", "in", "on", "duration", "pduration", "in_time", "it", "out_time", "time", "ot", "frame", "zoom", "pzoom", "x", "px", "y", "py", "a", "sar", "dar", "hsub", "vsub"];
    private readonly double[] _v = new double[s_names.Length];
    private Expr _zoomExpr = null!, _xExpr = null!, _yExpr = null!;
    private double _x, _y, _zoom = 1;
    private int _previous, _count, _current, _width, _height;
    private long _frames, _taken;
    private Frame? _in;
    private readonly Frame _view = new();
    private Scaler? _scaler;
    private (int, int) _scalerSize;

    protected internal override void Init() => SetInputs(1);

    protected internal override void ConfigureOutput(Link o)
    {
        (_width, _height) = Options.Size("s");
        var rate = Options.Rate("fps");
        (o.Width, o.Height, o.TimeBase, o.FrameRate) = (_width, _height, new(rate.Den, rate.Num), rate);
        (_zoomExpr, _xExpr, _yExpr) = (Expr.Parse(Options.Str("zoom"), s_names), Expr.Parse(Options.Str("x"), s_names), Expr.Parse(Options.Str("y"), s_names));
    }

    protected override bool Wants(int pad) => _in == null && !HasFrame(0);
    protected override bool HasMore => _in != null;

    protected override bool Step()
    {
        if (_in == null)
        {
            if (!HasFrame(0))
            {
                if (Ended(0)) SendEof(0, EndPts(0)); // C does not convert the time either
                return false;
            }
            _in = Take(0);
            double a = (double)_in.Width / _in.Height, sar = In.Sar.Num != 0 ? (double)In.Sar.Num / In.Sar.Den : 1;
            ReadOnlySpan<double> v = [_in.Width, _in.Width, _in.Height, _in.Height, _width, _width, _height, _height, _taken++, Out.FrameCount];
            v.CopyTo(_v);
            _v[11] = _previous;
            (_v[18], _v[19], _v[20], _v[21], _v[22], _v[23]) = (1, _zoom, 0, _x, 0, _y);
            (_v[24], _v[25], _v[26], _v[27], _v[28]) = (a, sar, a * sar, 1 << In.Desc.Log2ChromaW, 1 << In.Desc.Log2ChromaH);
            _count = ToInt32(Expr.Parse(Options.Str("d"), s_names).Eval(_v));
            _v[10] = _count;
        }
        Output(_in);
        return true;
    }

    private void Output(Frame f)
    {
        var v = _v;
        long pts = _frames;
        (v[21], v[23], v[19], v[11]) = (_x, _y, _zoom, _previous);
        v[12] = v[13] = Seconds(f.Pts, In.TimeBase);
        v[14] = v[15] = v[16] = pts * Out.TimeBase.ToDouble();
        v[17] = _current;
        v[9] = Out.FrameCount;
        double zoom = FilterUtil.Clip(_zoomExpr.Eval(v), 1, 10);
        v[18] = zoom;
        int w = (int)(f.Width * (1.0 / zoom)), h = (int)(f.Height * (1.0 / zoom)), lw = In.Desc.Log2ChromaW, lh = In.Desc.Log2ChromaH;
        double dx = FilterUtil.Clip(_xExpr.Eval(v), 0, Math.Max(f.Width - w, 0));
        v[20] = dx;
        double dy = FilterUtil.Clip(_yExpr.Eval(v), 0, Math.Max(f.Height - h, 0));
        v[22] = dy;
        int x = (int)dx & ~((1 << lw) - 1), y = (int)dy & ~((1 << lh) - 1);
        var o = NewVideo(Out);
        _view.Ref(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            bool chroma = p is 1 or 2;
            FilterUtil.Shift(_view, p, chroma ? MathUtil.CeilRShift(x, lw) : x, chroma ? MathUtil.CeilRShift(y, lh) : y);
        }
        (_view.Width, _view.Height) = (w, h);
        if (_scaler == null || _scalerSize != (w, h))
        {
            _scaler?.Dispose();
            _scaler = new(w, h, In.PixelFormat, _width, _height, Out.PixelFormat, new() { Flags = SwsFlags.Bicubic });
            _scalerSize = (w, h);
        }
        _scaler.Scale(_view, o);
        _view.Unref();
        o.Pts = pts;
        _frames++;
        if (++_current >= _count)
        {
            (_x, _y, _zoom, _previous) = (dx, dy, zoom, _count);
            (_count, _current) = (0, 0);
            Graph.Recycle(f);
            _in = null;
        }
        Send(0, o);
    }

    public override void Dispose()
    {
        base.Dispose();
        _in?.Dispose();
        _view.Dispose();
        _scaler?.Dispose();
    }
}

public sealed class TiltAndShiftFilter : VideoFilter
{
    protected override bool NeedsTopDown => true;

    private readonly Queue<Frame> _queue = new();
    private readonly List<Frame> _order = [];
    private int _hold;

    protected internal override void ConfigureOutput(Link o)
    {
        _hold = Options.I("hold");
        if (Options.I("start") != 0 && _hold == 0) _hold = o.Width;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _queue.Enqueue(f);
        int needed = Out.Width - Options.I("pad");
        if (needed >= 0 && _queue.Count >= needed) Output(); // compared as size_t in C: with a larger pad everything waits for the end
    }

    protected override void OnEof(int pad, long pts)
    {
        while (_queue.Count > 0) Output();
        SendEof(0, Rescale(pts, In.TimeBase, Out.TimeBase));
    }

    /// <summary>Copies one column, with the chroma column it belongs to; a null source means black.</summary>
    private void Column(Frame d, Frame? s, int column, bool tilt)
    {
        for (int p = 0; p < 3; p++)
        {
            int x = p == 0 ? column : column >> In.Desc.Log2ChromaW, h = PlaneH(p), ds = d.Stride(p);
            var to = d.Data(p)[x..];
            if (s == null)
            {
                byte black = p > 0 ? (byte)128 : In.PixelFormat is PixelFormat.Yuvj420p or PixelFormat.Yuvj422p or PixelFormat.Yuvj444p or PixelFormat.Yuvj440p || Out.ColorRange == ColorRange.Jpeg ? (byte)0 : (byte)16;
                for (int y = 0; y < h; y++) to[y * ds] = black;
                continue;
            }
            int ss = s.Stride(p);
            ReadOnlySpan<byte> from = s.Data(p)[(tilt ? x : 0)..];
            for (int y = 0; y < h; y++) to[y * ds] = from[y * ss];
        }
    }

    private void Output()
    {
        int w = Out.Width, n = _queue.Count, x = 0;
        var o = NewVideo(Out);
        if (Options.I("start") == 2) for (; x < Math.Min(_hold, w); x++) Column(o, null, x, false);
        _order.Clear();
        foreach (var f in _queue) _order.Add(f);
        Frame? last = null;
        bool tilt = Options.I("tilt") != 0;
        for (int i = 0; x < n; x++)
        {
            Column(o, last = _order[i], x, tilt);
            if (_hold <= x) i++;
        }
        if (Options.I("end") != 1) last = null;
        for (; x < w; x++) Column(o, last, x, true);
        var head = _queue.Dequeue();
        o.CopyProps(head);
        Graph.Recycle(head);
        _hold--;
        Send(0, o);
    }

    public override void Dispose()
    {
        while (_queue.TryDequeue(out var f)) f.Dispose();
    }
}

public sealed class FeedbackFilter : QueueFilter
{
    private readonly Queue<Frame> _waiting = new();
    private int _x, _y, _w, _h;

    protected internal override void Init()
    {
        SetInputs(2);
        OutputTypes = [MediaType.Video, MediaType.Video];
        (_x, _y, _w, _h) = (Options.I("x"), Options.I("y"), Options.I("w"), Options.I("h"));
    }

    protected internal override void QueryFormats() => SetFormats(Formats(0, PixFmtFlags.Bitstream | PixFmtFlags.HwAccel | PixFmtFlags.Palette));

    private void Adjust()
    {
        if (_x >= In.Width) _x = 0;
        if (_y >= In.Height) _y = 0;
        if (_w <= 0) _w = In.Width - _x;
        if (_h <= 0) _h = In.Height - _y;
        (_w, _h) = (Math.Min(_w, In.Width), Math.Min(_h, In.Height));
        (_x, _y) = (Math.Min(_x, In.Width - _w), Math.Min(_y, In.Height - _h));
    }

    protected internal override void ConfigureInput(Link l)
    {
        if (l != In) return;
        Adjust();
        (Inputs[1]!.Width, Inputs[1]!.Height) = (_w, _h);
    }

    protected internal override void ConfigureOutput(Link o)
    {
        Adjust();
        (o.Width, o.Height) = o == Outputs[0] ? (In.Width, In.Height) : (_w, _h);
    }

    protected override bool Wants(int pad) => pad == 0 && !HasFrame(0);

    protected override bool Step()
    {
        var steps = In.Desc.PlaneCount;
        if (HasFrame(1) && _waiting.TryDequeue(out var d))
        {
            var s = Take(1);
            MakeWritable(d);
            for (int p = 0; p < steps; p++)
            {
                bool chroma = p is 1 or 2;
                int step = FilterUtil.PixelStep(In.Desc, p), hs = chroma ? In.Desc.Log2ChromaW : 0, vs = chroma ? In.Desc.Log2ChromaH : 0, n = (s.Width >> hs) * step;
                // the rows of an odd offset: the last one wins
                for (int y = 0; y < s.Height; y++) s.Row(p, y >> vs, n).CopyTo(d.Data(p)[(((_y + y) >> vs) * d.Stride(p) + (_x >> hs) * step)..]);
            }
            Graph.Recycle(s);
            Send(0, d);
            return true;
        }
        if (HasFrame(0))
        {
            var f = Take(0);
            UpdateEnabled(In, f, In.FrameCount);
            if (!Enabled)
            {
                Send(0, f);
                return true;
            }
            var c = Clone(f);
            _waiting.Enqueue(f);
            for (int p = 0; p < steps; p++) FilterUtil.Shift(c, p, (p is 1 or 2 ? _x >> In.Desc.Log2ChromaW : _x) * FilterUtil.PixelStep(In.Desc, p), p is 1 or 2 ? _y >> In.Desc.Log2ChromaH : _y);
            (c.Width, c.Height) = (_w, _h);
            Send(1, c);
            return true;
        }
        for (int i = 0; i < 2; i++)
            if (Ended(i))
            {
                long pts = Rescale(EndPts(i), Inputs[i]!.TimeBase, Out.TimeBase);
                SendEof(0, pts);
                SendEof(1, pts);
                break;
            }
        return false;
    }

    public override void Dispose()
    {
        base.Dispose();
        while (_waiting.TryDequeue(out var f)) f.Dispose();
    }
}

public sealed class GeqFilter : VideoFilter
{
    private static readonly string[] s_names = ["X", "Y", "W", "H", "N", "SW", "SH", "T"];
    private readonly Expr[] _exprs = new Expr[4];
    private readonly double[] _v = new double[8];
    private readonly double[]?[] _sums = new double[]?[4];
    private readonly bool[] _summed = new bool[4];
    private Frame? _in;
    private bool _rgb, _nearest;
    // what Get needs for every sample
    private int _planes, _depth;
    private readonly int[] _w = new int[4], _h = new int[4];

    protected internal override void ConfigureInput(Link l)
    {
        (_planes, _depth) = (l.Desc.PlaneCount, Depth);
        for (int p = 0; p < _planes; p++) (_w[p], _h[p]) = (PlaneW(p), PlaneH(p));
    }

    protected internal override void Init()
    {
        string? S(string n) => Options.Given(n) ? Options.Str(n) : null;
        string? y = S("lum_expr"), u = S("cb_expr"), v = S("cr_expr"), a = S("alpha_expr"), r = S("red_expr"), g = S("green_expr"), b = S("blue_expr");
        if ((y ?? r ?? g ?? b) == null) throw Invalid("A luminance or RGB expression is mandatory");
        _rgb = y == null;
        if ((y ?? u ?? v) != null && (r ?? g ?? b) != null) throw Invalid("Either YCbCr or RGB but not both must be specified");
        (u, v) = (u ?? v ?? y, v ?? u ?? y);
        _nearest = Options.I("interpolation") == 0;
        string[] e = _rgb ? [g ?? "g(X,Y)", b ?? "b(X,Y)", r ?? "r(X,Y)", a ?? "0"] : [y!, u!, v!, a ?? "0"];
        for (int p = 0; p < 4; p++)
        {
            int own = p;
            (string, Func<double, double, double>)[] f = _rgb
                ? [("g", (x, z) => Get(x, z, 0)), ("b", (x, z) => Get(x, z, 1)), ("r", (x, z) => Get(x, z, 2)), ("alpha", (x, z) => Get(x, z, 3)), ("p", (x, z) => Get(x, z, own)),
                    ("gsum", (x, z) => Sum(x, z, 0)), ("bsum", (x, z) => Sum(x, z, 1)), ("rsum", (x, z) => Sum(x, z, 2)), ("alphasum", (x, z) => Sum(x, z, 3)), ("psum", (x, z) => Sum(x, z, own))]
                : [("lum", (x, z) => Get(x, z, 0)), ("cb", (x, z) => Get(x, z, 1)), ("cr", (x, z) => Get(x, z, 2)), ("alpha", (x, z) => Get(x, z, 3)), ("p", (x, z) => Get(x, z, own)),
                    ("lumsum", (x, z) => Sum(x, z, 0)), ("cbsum", (x, z) => Sum(x, z, 1)), ("crsum", (x, z) => Sum(x, z, 2)), ("alphasum", (x, z) => Sum(x, z, 3)), ("psum", (x, z) => Sum(x, z, own))];
            _exprs[p] = Expr.Parse(e[p], s_names, null, f);
        }
    }

    protected internal override void QueryFormats() => SetFormats(List(_rgb ? "geq.rgb_pix_fmts" : "geq.yuv_pix_fmts"));

    private double Sample(ReadOnlySpan<byte> row, int x) => _depth == 8 ? row[x] : _depth <= 16 ? U16.Get(row, x) : Pix.F32(row, x);

    private double Get(double x, double y, int p)
    {
        if ((uint)p >= (uint)_planes) return 0;
        int w = _w[p], h = _h[p], bytes = _depth == 8 ? 1 : _depth <= 16 ? 2 : 4;
        x = FilterUtil.Clip(x, 0, w - 1);
        y = FilterUtil.Clip(y, 0, h - 1);
        int xi = (int)x, yi = (int)y;
        var a = _in!.Row(p, yi, w * bytes);
        if (_nearest) return Sample(a, xi);
        int xn = Math.Min(xi + 1, w - 1), yn = Math.Min(yi + 1, h - 1);
        x -= xi;
        y -= yi;
        var b = _in.Row(p, yn, w * bytes);
        if (_depth == 8) return (1 - y) * ((1 - x) * a[xi] + x * a[xn]) + y * ((1 - x) * b[xi] + x * b[xn]);
        if (_depth == 32)
        {
            // C computes x*float in double too
            return (1 - y) * ((1 - x) * Pix.F32(a, xi) + x * Pix.F32(a, xn)) + y * ((1 - x) * Pix.F32(b, xi) + x * Pix.F32(b, xn));
        }
        return (1 - y) * ((1 - x) * Sample(a, xi) + x * Sample(a, xn)) + y * ((1 - x) * Sample(b, xi) + x * Sample(b, xn));
    }

    private double Sum(double x, double y, int p)
    {
        if (p >= In.Desc.PlaneCount) return 0;
        int w = PlaneW(p), h = PlaneH(p);
        if (!_summed[p])
        {
            var s = _sums[p] ??= new double[w * h];
            for (int j = 0; j < h; j++)
            {
                var r = _in!.Row(p, j, w * (Depth == 8 ? 1 : Depth <= 16 ? 2 : 4));
                double line = 0;
                for (int i = 0; i < w; i++) s[j * w + i] = (line += Sample(r, i)) + (j > 0 ? s[j * w + i - w] : 0);
            }
            _summed[p] = true;
        }
        return Integral(_sums[p]!, Round(FilterUtil.Clip(x, -w, 2 * w)), Round(FilterUtil.Clip(y, -h, 2 * h)), w, h);
    }

    private static double Integral(double[] s, int x, int y, int w, int h)
    {
        if (x > w - 1) return 2 * Integral(s, w - 1, y, w, h) - Integral(s, 2 * (w - 1) - x, y, w, h);
        if (y > h - 1) return 2 * Integral(s, x, h - 1, w, h) - Integral(s, x, 2 * (h - 1) - y, w, h);
        if (x < 0) return x == -1 ? 0 : -Integral(s, -x - 2, y, w, h);
        if (y < 0) return y == -1 ? 0 : -Integral(s, x, -y - 2, w, h);
        return s[x + y * w];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var (v, o) = (_v, NewLike(f));
        _in = f;
        Array.Clear(_summed);
        (v[4], v[7]) = (In.FrameCount, Seconds(f.Pts, In.TimeBase));
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            (v[2], v[3], v[5], v[6]) = (w, h, w / (double)In.Width, h / (double)In.Height);
            var e = _exprs[p];
            for (int y = 0; y < h; y++)
            {
                v[1] = y;
                var d = o.Row(p, y, w * (_depth == 8 ? 1 : _depth <= 16 ? 2 : 4));
                for (int x = 0; x < w; x++)
                {
                    v[0] = x;
                    double r = e.Eval(v);
                    if (_depth == 8) d[x] = (byte)ToInt32(r);
                    else if (_depth <= 16) U16.Put(d, x, ToInt32(r));
                    else Pix.F32(d, x, (float)r);
                }
            }
        }
        Send(0, o);
        Graph.Recycle(f);
    }
}
