// Port of libavfilter/vf_fade.c and vf_drawbox.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    private static void RegisterDrawing()
    {
        Add("overlay", "x=0 y=0 eof_action=0 eval=frame shortest=0 format=yuv420 repeatlast=1 alpha=auto ts_sync_mode=default", static () => new OverlayFilter());
        Add("fade", "type|t=0 start_frame|s=0 nb_frames|n=25 alpha=0 start_time|st=0 duration|d=0 color|c=black", static () => new FadeFilter());
        Add("drawbox", static () => new DrawBoxFilter(false));
        Add("drawgrid", static () => new DrawBoxFilter(true));
    }
}

public sealed class FadeFilter : Filter
{
    private static readonly PixelFormat[] s_studio =
    [
        Yuv444p, Yuv422p, Yuv420p, Yuv411p, Yuv410p, Yuv440p, Yuv420p9le, Yuv422p9le, Yuv444p9le, Yuv420p10le, Yuv422p10le, Yuv444p10le, Yuv420p12le, Yuv422p12le, Yuv444p12le, Yuv440p12le,
        Yuv420p14le, Yuv422p14le, Yuv444p14le, Yuv420p16le, Yuv422p16le, Yuv444p16le,
        Yuva420p9le, Yuva422p9le, Yuva444p9le, Yuva420p10le, Yuva422p10le, Yuva444p10le, Yuva422p12le, Yuva444p12le, Yuva420p16le, Yuva422p16le, Yuva444p16le,
    ];
    private static readonly PixelFormat[] s_black =
    [
        Yuv444p, Yuv422p, Yuv420p, Yuv411p, Yuv410p, Yuvj444p, Yuvj422p, Yuvj420p, Yuv440p, Yuvj440p, Yuva420p, Yuva422p, Yuva444p, Rgb24, Bgr24, Argb, Abgr, Rgba, Bgra, Gbrp, Gbrap,
        Yuv420p9le, Yuv422p9le, Yuv444p9le, Yuv420p10le, Yuv422p10le, Yuv444p10le, Yuv420p12le, Yuv422p12le, Yuv444p12le, Yuv440p12le, Yuv420p14le, Yuv422p14le, Yuv444p14le, Yuv420p16le, Yuv422p16le, Yuv444p16le,
        Yuva420p9le, Yuva422p9le, Yuva444p9le, Yuva420p10le, Yuva422p10le, Yuva444p10le, Yuva422p12le, Yuva444p12le, Yuva420p16le, Yuva422p16le, Yuva444p16le,
    ];
    private static readonly PixelFormat[] s_rgb = [Rgb24, Bgr24, Argb, Abgr, Rgba, Bgra, Gbrp];
    private static readonly PixelFormat[] s_rgba = [Argb, Abgr, Rgba, Bgra, Gbrap];
    private static readonly PixelFormat[] s_alpha =
        [Yuva420p, Yuva422p, Yuva444p, Yuva420p9le, Yuva422p9le, Yuva444p9le, Yuva420p10le, Yuva422p10le, Yuva444p10le, Yuva422p12le, Yuva444p12le, Yuva420p16le, Yuva422p16le, Yuva444p16le, .. s_rgba];

    private bool _out, _alpha, _blackFade;
    private int _startFrame, _frames, _perFrame, _state, _factor;
    private long _start, _duration;
    private ulong _startPts, _durationPts; // unsigned as in C: negative and missing timestamps are later than any other
    private uint _color, _black;

    protected override bool GenericTimeline => true;
    protected override bool NeedsWritable => true;

    protected internal override void Init()
    {
        _out = Options.Int("type", 0, 1, ("in", 0), ("out", 1)) == 1;
        _startFrame = Options.Int("start_frame", 0);
        _frames = Options.Int("nb_frames", 1);
        _alpha = Options.Bool("alpha");
        (_start, _duration) = (Options.Duration("start_time", 0), Options.Duration("duration", 0));
        _color = Options.Color("color");
        _perFrame = (1 << 16) / _frames;
        if (_duration != 0) _frames = 0;
        _blackFade = _color == 0xFF;
    }

    protected internal override void QueryFormats()
    {
        SetFormats(FormatLists.Of(_alpha ? _blackFade ? s_alpha : s_rgba : _blackFade ? s_black : s_rgb));
        if (_alpha || !_blackFade) SetCommon(ValueSet<int>.Of(0, 2), static (l, s) => l.AlphaModes = s);
    }

    protected internal override void ConfigureInput(Link l)
    {
        _alpha &= l.Desc.Has(PixFmtFlags.Alpha);
        if (_duration != 0) _durationPts = (ulong)MathUtil.RescaleQ(_duration, Rational.TimeBaseQ, l.TimeBase);
        if (_start != 0) _startPts = (ulong)MathUtil.RescaleQ(_start, Rational.TimeBaseQ, l.TimeBase);
        _black = Array.IndexOf(s_studio, l.PixelFormat) >= 0 && !_alpha ? 16u << (l.Desc.Comp[0].Depth - 8) : 0;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        long n = In.FrameCount;
        ulong pts = (ulong)f.Pts;
        if (_state == 0)
        {
            _factor = 0;
            if (pts >= _startPts && n >= _startFrame)
            {
                _state = 1;
                if (_startPts == 0 && _startFrame != 0) _startPts = pts;
                if (_startPts != 0 && _startFrame == 0) _startFrame = (int)n;
            }
        }
        if (_state == 1)
        {
            if (_durationPts == 0)
            {
                _factor = (int)((n - _startFrame) * _perFrame);
                if (n > _startFrame + _frames) _state = 2;
            }
            else
            {
                _factor = (int)((pts - _startPts) * 65535 / _durationPts);
                if (pts > _startPts + _durationPts) _state = 2;
            }
        }
        if (_state == 2) _factor = 65535;
        _factor = MathUtil.ClipUInt16(_factor);
        if (_out) _factor = 65535 - _factor;
        if (_factor < 65535) Apply(f);
        Send(0, f);
    }

    private void Apply(Frame f)
    {
        var d = In.Desc;
        bool rgb = d.Has(PixFmtFlags.Rgb), planar = d.Has(PixFmtFlags.Planar), wide = d.Comp[0].Depth > 8;
        uint luma = (_black << 16) + 32768 - _black * (uint)_factor;
        if (_alpha)
        {
            if (planar) Plane(f, 3, f.Width, f.Height, luma, wide);
            else Lut(f, d.Comp[3].Offset, 4, 0);
        }
        else if (rgb && !_blackFade)
        {
            for (int i = 0; i < 3; i++)
            {
                uint c = _color >> (24 - 8 * i) & 255;
                if (planar) Plane(f, d.Comp[i].Plane, f.Width, f.Height, (c << 16) - c * (uint)_factor + 32768, false);
                else Lut(f, d.Comp[i].Offset, d.Comp[i].Step, c);
            }
        }
        else
        {
            for (int i = 0; i < (planar && rgb ? 3 : 1); i++) Plane(f, i, f.Width * (planar ? 1 : d.Comp[0].Step), f.Height, luma, wide);
            if (rgb || f.PlaneCount < 3) return;
            uint mid = 1u << (d.Comp[0].Depth - 1), chroma = (wide ? ((mid << 1) + 1) << 15 : 8421367 /* sic */) - mid * (uint)_factor;
            for (int i = 1; i < 3; i++) Plane(f, i, MathUtil.CeilRShift(f.Width, d.Log2ChromaW), MathUtil.CeilRShift(f.Height, d.Log2ChromaH), chroma, wide);
        }
    }

    /// <summary>One component of packed RGB: interpolates towards the colour c.</summary>
    private void Lut(Frame f, int offset, int step, uint c)
    {
        Span<byte> lut = stackalloc byte[256];
        for (int i = 0; i < 256; i++) lut[i] = (byte)(((c << 16) + (uint)((i - (int)c) * _factor) + 32768) >> 16);
        for (int y = 0; y < f.Height; y++)
        {
            var r = f.Row(0, y, f.Width * step);
            for (int x = offset; x < r.Length; x += step) r[x] = lut[r[x]];
        }
    }

    /// <summary>p = (p * factor + add) >> 16.</summary>
    private void Plane(Frame f, int plane, int w, int h, uint add, bool wide)
    {
        uint factor = (uint)_factor;
        var (vf, lo, hi) = (Vector256.Create((ushort)factor), Vector256.Create((ushort)add), Vector256.Create((ushort)(add >> 16)));
        for (int y = 0; y < h; y++)
        {
            var r = f.Row(plane, y, wide ? 2 * w : w);
            int x = 0;
            if (Avx2.IsSupported)
                for (; x <= r.Length - 32; x += 32)
                {
                    var v = Vector256.Create(r.Slice(x, 32));
                    if (wide) Mad(v.AsUInt16(), vf, lo, hi).AsByte().CopyTo(r[x..]);
                    else
                    {
                        var (a, b) = Vector256.Widen(v);
                        Vector256.Narrow(Mad(a, vf, lo, hi), Mad(b, vf, lo, hi)).CopyTo(r[x..]);
                    }
                }
            if (wide) for (; x < r.Length; x += 2) BinaryPrimitives.WriteUInt16LittleEndian(r[x..], (ushort)((BinaryPrimitives.ReadUInt16LittleEndian(r[x..]) * factor + add) >> 16));
            else for (; x < r.Length; x++) r[x] = (byte)((r[x] * factor + add) >> 16);
        }
    }

    private static Vector256<ushort> Mad(Vector256<ushort> p, Vector256<ushort> f, Vector256<ushort> lo, Vector256<ushort> hi)
    {
        var l = p * f + lo;
        return Avx2.MultiplyHigh(p, f) + hi - Vector256.LessThan(l, lo);
    }
}

public sealed class DrawBoxFilter(bool grid) : Filter
{
    private static readonly string[] s_vars = ["dar", "hsub", "vsub", "in_h", "ih", "in_w", "iw", "sar", "x", "y", "h", "w", "t", "fill"];
    private bool _invert, _replace, _detected;
    private uint _rgba;
    private int _x, _y, _w, _h, _t;
    private readonly byte[][] _lut = [new byte[256], new byte[256], new byte[256], new byte[256]];
    private readonly int[] _offset = new int[4];

    protected override bool GenericTimeline => true;
    protected override bool NeedsWritable => true;

    protected internal override void Init()
    {
        _detected = !grid && Options.Has("box_source");
        if (_detected && Options.Str("box_source") != "side_data_detection_bboxes") throw SharpFFException.InvalidArgument($"Error box source: {Options.Str("box_source")}");
        _invert = Options.Str("color") == "invert";
        if (!_invert) _rgba = Options.Color("color");
        _replace = Options.Bool("replace");
    }

    protected internal override void QueryFormats() => SetFormats(FormatLists.Of(Yuv444p, Yuv422p, Yuv420p, Yuv411p, Yuv410p, Yuvj444p, Yuvj422p, Yuvj420p, Yuv440p, Yuvj440p,
        Yuva420p, Yuva422p, Yuva444p, Rgb24, Bgr24, Rgba, Bgra, Argb, Abgr, _0rgb, _0bgr, Rgb0, Bgr0));

    protected internal override void ConfigureInput(Link l)
    {
        var d = l.Desc;
        Span<double> v = stackalloc double[s_vars.Length];
        v[3] = v[4] = l.Height;
        v[5] = v[6] = l.Width;
        v[7] = l.Sar.Num != 0 ? l.Sar.ToDouble() : 1;
        v[0] = (double)l.Width / l.Height * v[7];
        v[1] = d.Log2ChromaW;
        v[2] = d.Log2ChromaH;
        v[8] = v[9] = v[10] = v[11] = v[12] = double.NaN;
        var (x, y, w, h, t) = (Expr.Parse(Options.Str("x"), s_vars), Expr.Parse(Options.Str("y"), s_vars), Expr.Parse(Options.Str("width"), s_vars), Expr.Parse(Options.Str("height"), s_vars), Expr.Parse(Options.Str("thickness"), s_vars));
        for (int i = 0; i <= 5; i++)
        {
            v[13] = l.Width;
            v[8] = x.EvalAfresh(v);
            v[13] = l.Height;
            v[9] = y.EvalAfresh(v);
            v[13] = l.Width - Math.Truncate(v[8]);
            v[11] = w.EvalAfresh(v);
            v[13] = l.Height - Math.Truncate(v[9]);
            v[10] = h.EvalAfresh(v);
            v[13] = int.MaxValue;
            v[12] = t.EvalAfresh(v);
        }
        const int max = int.MaxValue / 4;
        if (!(Math.Abs(v[8]) <= max && Math.Abs(v[9]) <= max && Math.Abs(v[11]) <= max && Math.Abs(v[10]) <= max && Math.Abs(v[12]) <= int.MaxValue)) throw SharpFFException.InvalidArgument($"{Name}: box is out of range");
        (_x, _y, _w, _h, _t) = ((int)v[8], (int)v[9], (int)v[11], (int)v[10], (int)v[12]);
        _w = _w > 0 ? _w : l.Width;
        _h = _h > 0 ? _h : l.Height;

        bool rgb = d.Has(PixFmtFlags.Rgb), put = d.Has(PixFmtFlags.Alpha) && _replace;
        var (r, g, b, a) = ((int)(_rgba >> 24), (int)(_rgba >> 16 & 255), (int)(_rgba >> 8 & 255), (int)(_rgba & 255));
        Span<int> c = [r, g, b, a];
        if (!rgb)
        {
            c[0] = (Fix(0.29900 * 219.0 / 255.0) * r + Fix(0.58700 * 219.0 / 255.0) * g + Fix(0.11400 * 219.0 / 255.0) * b + 512 + (16 << 10)) >> 10;
            c[1] = ((-Fix(0.16874 * 224.0 / 255.0) * r - Fix(0.33126 * 224.0 / 255.0) * g + Fix(0.50000 * 224.0 / 255.0) * b + 511) >> 10) + 128;
            c[2] = ((Fix(0.50000 * 224.0 / 255.0) * r - Fix(0.41869 * 224.0 / 255.0) * g - Fix(0.08131 * 224.0 / 255.0) * b + 511) >> 10) + 128;
        }
        double alpha = (double)a / 255;
        float falpha = a / 255f;
        for (int i = 0; i < 4; i++)
        {
            if (i < d.Comp.Length) _offset[i] = d.Comp[i].Offset;
            for (int p = 0; p < 256; p++)
                _lut[i][p] = _invert ? (byte)(i == 0 || rgb && i < 3 ? 255 - p : p) : put ? (byte)c[i] : i == 3 ? (byte)p : rgb ? (byte)((1f - falpha) * p + falpha * c[i]) : (byte)((1 - alpha) * p + alpha * c[i]);
        }
    }

    private static int Fix(double x) => (int)(x * (1 << 10) + 0.5);

    protected override void OnFrame(int pad, Frame f)
    {
        if (!_detected) Draw(f);
        else if (f.SideData?.Find(static s => s.Type == DetectionBoxes)?.Data is not { } sd) Log.Write(LogLevel.Warning, $"[{Instance} @ 0x0] No detection bboxes.");
        else
        {
            // AVDetectionBBoxHeader: the number of boxes, the offset of the first one and their size
            ReadOnlySpan<byte> b = sd;
            uint count = b.Length < 280 ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(b[256..]);
            ulong offset = count == 0 ? 0 : BinaryPrimitives.ReadUInt64LittleEndian(b[264..]), size = count == 0 ? 0 : BinaryPrimitives.ReadUInt64LittleEndian(b[272..]);
            for (; count > 0 && offset <= (ulong)b.Length - 16 && size is >= 16 and < int.MaxValue; count--, offset += size)
            {
                var box = b.Slice((int)offset, 16);
                (_x, _y, _w, _h) = (BinaryPrimitives.ReadInt32LittleEndian(box), BinaryPrimitives.ReadInt32LittleEndian(box[4..]), BinaryPrimitives.ReadInt32LittleEndian(box[8..]), BinaryPrimitives.ReadInt32LittleEndian(box[12..]));
                Draw(f);
            }
        }
        Send(0, f);
    }

    private const int DetectionBoxes = 22;

    private void Draw(Frame f)
    {
        int left = grid ? 0 : Math.Max(_x, 0), top = grid ? 0 : Math.Max(_y, 0), right = grid ? f.Width : Math.Min(_x + _w, f.Width), down = grid ? f.Height : Math.Min(_y + _h, f.Height);
        for (int y = top; y < down; y++)
        {
            if (grid)
            {
                int ym = Mod(y - _y, _h);
                if (ym < _t) { Span(f, y, left, right); continue; }
                if (_t <= 0) continue;
                // runs of columns that belong to a vertical line
                for (int x = 0; x < right;)
                {
                    int m = Mod(x - _x, _w);
                    if (m < _t)
                    {
                        int e = Math.Min(right, x + Math.Min(_t, _w) - m);
                        Span(f, y, x, e);
                        x = e;
                    }
                    else x += _w - m;
                }
                continue;
            }
            if (y - _y < _t || _y + _h - 1 - y < _t) { Span(f, y, left, right); continue; }
            int l1 = (int)Math.Clamp((long)_x + _t, left, right), r0 = (int)Math.Clamp((long)_x + _w - _t, l1, Math.Max(l1, right));
            Span(f, y, left, l1);
            Span(f, y, r0, right);
        }
    }

    private static int Mod(int a, int b) => a % b is var m && m < 0 ? m + b : m;

    private void Span(Frame f, int y, int x0, int x1)
    {
        if (x1 <= x0) return;
        var d = In.Desc;
        if (d.Has(PixFmtFlags.Rgb))
        {
            int step = d.Comp[0].Step;
            var r = f.Row(0, y, f.Width * step)[(x0 * step)..(x1 * step)];
            for (int i = 0; i < d.Comp.Length; i++)
            {
                var lut = _lut[i].AsSpan(0, 256);
                for (int x = _offset[i]; x < r.Length; x += step) r[x] = lut[r[x]];
            }
            return;
        }
        Map(f.Row(0, y, f.Width)[x0..x1], _lut[0]);
        if (_invert) return;
        if (d.Comp.Length > 3) Map(f.Row(3, y, f.Width)[x0..x1], _lut[3]);
        for (int i = 1; i < 3; i++)
        {
            // a chroma sample is blended once for every luma sample it covers
            var r = f.Row(i, y >> d.Log2ChromaH, MathUtil.CeilRShift(f.Width, d.Log2ChromaW));
            var lut = _lut[i].AsSpan(0, 256);
            for (int x = x0; x < x1; x++) r[x >> d.Log2ChromaW] = lut[r[x >> d.Log2ChromaW]];
        }
    }

    private static void Map(Span<byte> r, byte[] table)
    {
        var lut = table.AsSpan(0, 256);
        for (int x = 0; x < r.Length; x++) r[x] = lut[r[x]];
    }

    /// <summary>A command that fails leaves everything as it was.</summary>
    protected override bool OnCommand(string cmd, string arg)
    {
        if (!Options.IsRuntime(cmd)) return false;
        string? old = Options.Get(cmd);
        try
        {
            Options.Set(Name, cmd, arg);
            Init();
            ConfigureInput(In);
        }
        catch (SharpFFException)
        {
            if (old is not null) Options.Set(Name, cmd, old); else Options.Unset(cmd);
            Init();
            ConfigureInput(In);
            throw;
        }
        return true;
    }
}
