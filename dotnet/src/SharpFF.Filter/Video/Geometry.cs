// Port of libavfilter/vf_crop.c, vf_pad.c, vf_hflip.c, vf_vflip.c and vf_transpose.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    private static void RegisterGeometry()
    {
        Add("crop", "out_w|w=iw out_h|h=ih x=(in_w-out_w)/2 y=(in_h-out_h)/2 keep_aspect=0 exact=0", static () => new CropFilter());
        Add("pad", "width|w=iw height|h=ih x=0 y=0 color=black eval=init aspect=0", static () => new PadFilter());
        Add("hflip", "", static () => new HFlipFilter());
        Add("vflip", "", static () => new VFlipFilter());
        Add("transpose", "dir=0 passthrough=0", static () => new TransposeFilter());
    }
}

public sealed class CropFilter : Filter
{
    private static readonly string[] s_vars = ["in_w", "iw", "in_h", "ih", "out_w", "ow", "out_h", "oh", "a", "sar", "dar", "hsub", "vsub", "x", "y", "n", "t"];
    private readonly double[] _v = new double[s_vars.Length];
    private Expr _we = null!, _he = null!, _xe = null!, _ye = null!;
    private bool _keepAspect, _exact;
    private int _x, _y, _w, _h, _inW, _inH, _hsub, _vsub;
    private Rational _sar;
    private readonly int[] _step = new int[4];

    protected internal override void Init()
    {
        _we = Expr.Parse(Options.Str("out_w"), s_vars);
        _he = Expr.Parse(Options.Str("out_h"), s_vars);
        _xe = Expr.Parse(Options.Str("x"), s_vars);
        _ye = Expr.Parse(Options.Str("y"), s_vars);
        (_keepAspect, _exact) = (Options.Bool("keep_aspect"), Options.Bool("exact"));
    }

    protected internal override void QueryFormats() => SetFormats(FormatLists.Where(static d =>
        !d.Has(PixFmtFlags.Bitstream) && (d.Has(PixFmtFlags.Planar) || (d.Log2ChromaW | d.Log2ChromaH) == 0)));

    /// <summary>normalize_double.</summary>
    private static bool Normalize(ref int n, double d)
    {
        if (double.IsNaN(d)) return false;
        if (d is > int.MaxValue or < int.MinValue)
        {
            n = d > 0 ? int.MaxValue : int.MinValue;
            return false;
        }
        n = (int)Math.Round(d, MidpointRounding.ToEven);
        return true;
    }

    private void Area(Link l)
    {
        var d = l.Desc;
        _v[0] = _v[1] = l.Width;
        _v[2] = _v[3] = l.Height;
        _v[8] = (float)l.Width / l.Height;
        _v[9] = l.Sar.Num != 0 ? l.Sar.ToDouble() : 1;
        _v[10] = _v[8] * _v[9];
        _v[11] = 1 << d.Log2ChromaW;
        _v[12] = 1 << d.Log2ChromaH;
        _v[4] = _v[5] = _v[6] = _v[7] = double.NaN;
        _v[15] = 0;
        _v[16] = double.NaN;
        FilterUtil.MaxPixelSteps(d, _step);
        (_hsub, _vsub) = (d.Log2ChromaW, d.Log2ChromaH);
        _v[4] = _v[5] = _we.EvalAfresh(_v);
        _v[6] = _v[7] = _he.EvalAfresh(_v);
        _v[4] = _v[5] = _we.EvalAfresh(_v);
        if (!Normalize(ref _w, _v[4]) || !Normalize(ref _h, _v[6])) throw SharpFFException.InvalidArgument("crop: Too big value or invalid expression for out_w/ow or out_h/oh.");
        if (!_exact)
        {
            _w &= -(1 << _hsub);
            _h &= -(1 << _vsub);
        }
        if (_keepAspect)
        {
            var dar = l.Sar * new Rational(l.Width, l.Height);
            _sar = ScaleFilter.Reduce((long)dar.Num * _h, (long)dar.Den * _w);
        }
        else _sar = l.Sar;
        if (_w <= 0 || _h <= 0 || _w > l.Width || _h > l.Height) throw SharpFFException.InvalidArgument($"crop: Invalid too big or non positive size for width '{_w}' or height '{_h}'");
        _x = (l.Width - _w) / 2;
        _y = (l.Height - _h) / 2;
        if (!_exact)
        {
            _x &= -(1 << _hsub);
            _y &= -(1 << _vsub);
        }
        (_inW, _inH) = (l.Width, l.Height);
    }

    protected internal override void ConfigureInput(Link link)
    {
        _v[13] = _v[14] = double.NaN;
        Area(link);
    }

    protected internal override void ConfigureOutput(Link link) => (link.Width, link.Height, link.Sar) = (_w, _h, _sar);

    protected override void OnFrame(int pad, Frame f)
    {
        var l = In;
        if (f.Width != _inW || f.Height != _inH)
        {
            (l.Width, l.Height) = (f.Width, f.Height);
            Area(l);
            ConfigureOutput(Out);
        }
        _v[15] = l.FrameCount;
        _v[16] = f.Pts == FFConst.NoPts ? double.NaN : f.Pts * l.TimeBase.ToDouble();
        _v[13] = _xe.Eval(_v);
        _v[14] = _ye.Eval(_v);
        _v[13] = _xe.Eval(_v);
        Normalize(ref _x, _v[13]);
        Normalize(ref _y, _v[14]);
        _x = Math.Max(_x, 0);
        _y = Math.Max(_y, 0);
        if ((uint)_x + (uint)_w > l.Width) _x = l.Width - _w;
        if ((uint)_y + (uint)_h > l.Height) _y = l.Height - _h;
        if (!_exact)
        {
            _x &= -(1 << _hsub);
            _y &= -(1 << _vsub);
        }
        (f.Width, f.Height) = (_w, _h);
        var planes = f.Planes;
        planes[0].Offset += _y * planes[0].Stride + _x * _step[0];
        if (!l.Desc.Has(PixFmtFlags.Palette))
            for (int i = 1; i < Math.Min(3, planes.Length); i++) planes[i].Offset += (_y >> _vsub) * planes[i].Stride + (_x * _step[i] >> _hsub);
        if (planes.Length > 3) planes[3].Offset += _y * planes[3].Stride + _x * _step[3];
        Send(0, f);
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        if (cmd is not ("out_w" or "w" or "out_h" or "h" or "x" or "y")) return false;
        Options.Set(Name, cmd, arg);
        var old = (_x, _y, _w, _h);
        try
        {
            Init();
            ConfigureInput(In);
        }
        catch (SharpFFException)
        {
            (_x, _y, _w, _h) = old;
            throw;
        }
        ConfigureOutput(Out);
        return true;
    }
}

public sealed class PadFilter : Filter
{
    private static readonly string[] s_vars = ["in_w", "iw", "in_h", "ih", "out_w", "ow", "out_h", "oh", "x", "y", "a", "sar", "dar", "hsub", "vsub"];
    private Expr _we = null!, _he = null!, _xe = null!, _ye = null!;
    private int _w, _h, _x, _y, _inW, _inH, _linkW, _linkH;
    private Rational _aspect;
    private uint _rgba;
    private bool _perFrame;
    private DrawContext _draw = null!;
    private DrawContext.Color _color = null!;

    protected internal override void Init()
    {
        _we = Expr.Parse(Options.Str("width"), s_vars);
        _he = Expr.Parse(Options.Str("height"), s_vars);
        _xe = Expr.Parse(Options.Str("x"), s_vars);
        _ye = Expr.Parse(Options.Str("y"), s_vars);
        _aspect = Options.Ratio("aspect");
        _rgba = Options.Color("color");
        _perFrame = Options.Int("eval", 0, 1, ("init", 0), ("frame", 1)) == 1;
    }

    protected internal override void QueryFormats() => SetFormats(DrawContext.SupportedFormats());

    protected internal override void ConfigureInput(Link l)
    {
        _draw = DrawContext.Create(l);
        _color = _draw.MakeColor(_rgba);
        Span<double> v = stackalloc double[s_vars.Length];
        v.Clear();
        v[0] = v[1] = l.Width;
        v[2] = v[3] = l.Height;
        v[4] = v[5] = v[6] = v[7] = double.NaN;
        v[10] = (double)l.Width / l.Height;
        v[11] = l.Sar.Num != 0 ? (double)l.Sar.Num / l.Sar.Den : 1;
        v[12] = v[10] * v[11];
        v[13] = 1 << _draw.HSubMax;
        v[14] = 1 << _draw.VSubMax;
        v[4] = v[5] = _w = CMath.ToInt(_we.EvalAfresh(v));
        v[6] = v[7] = _h = CMath.ToInt(_he.EvalAfresh(v));
        if (_h == 0) v[6] = v[7] = _h = l.Height;
        v[4] = v[5] = _w = CMath.ToInt(_we.EvalAfresh(v));
        if (_w == 0) v[4] = v[5] = _w = l.Width;
        if (_aspect.Num != 0 && _aspect.Den != 0)
        {
            var a = _aspect / l.Sar;
            if (a.Num == 0 || a.Den == 0) throw SharpFFException.InvalidArgument("pad: invalid aspect");
            if (_h < MathUtil.Rescale(_w, a.Den, a.Num)) v[6] = v[7] = _h = (int)MathUtil.Rescale(_w, a.Den, a.Num);
            else v[4] = v[5] = _w = (int)MathUtil.Rescale(_h, a.Num, a.Den);
        }
        v[8] = _x = CMath.ToInt(_xe.EvalAfresh(v));
        v[9] = _y = CMath.ToInt(_ye.EvalAfresh(v));
        v[8] = _x = CMath.ToInt(_xe.EvalAfresh(v));
        if (_x < 0 || (long)_x + l.Width > _w) _x = (int)(((long)_w - l.Width) / 2);
        if (_y < 0 || (long)_y + l.Height > _h) _y = (int)(((long)_h - l.Height) / 2);
        _w = _draw.RoundDown(false, _w);
        _h = _draw.RoundDown(true, _h);
        if (_w < l.Width || _h < l.Height) throw SharpFFException.InvalidArgument("pad: Padded dimensions cannot be smaller than input dimensions.");
        _x = _draw.RoundDown(false, _x);
        _y = _draw.RoundDown(true, _y);
        _inW = _draw.RoundDown(false, l.Width);
        _inH = _draw.RoundDown(true, l.Height);
        (_linkW, _linkH) = (l.Width, l.Height);
        if (_x < 0 || _y < 0 || _w <= 0 || _h <= 0 || (uint)_x + (uint)l.Width > _w || (uint)_y + (uint)l.Height > _h)
            throw SharpFFException.InvalidArgument($"pad: Input area {_x}:{_y}:{_x + l.Width}:{_y + l.Height} not within the padded area 0:0:{_w}:{_h} or zero-sized");
    }

    protected internal override void ConfigureOutput(Link l) => (l.Width, l.Height) = (_w, _h);

    protected override void OnFrame(int pad, Frame f)
    {
        if (_perFrame && (f.Width != _linkW || f.Height != _linkH || f.SampleAspectRatio != Out.Sar))
        {
            (In.Width, In.Height, In.Sar) = (f.Width, f.Height, f.SampleAspectRatio);
            ConfigureInput(In);
            ConfigureOutput(Out);
        }
        else if (!_perFrame && (f.Width != _linkW || f.Height != _linkH)) throw SharpFFException.InvalidArgument("Changing video frame properties on the fly is not supported by all filters");
        var o = NewVideo(Out.PixelFormat, _w, _h);
        o.CopyProps(f);
        if (_y != 0) _draw.Fill(o, _color, 0, 0, _w, _y);
        if (_h > _y + _inH) _draw.Fill(o, _color, 0, _y + _inH, _w, _h - _y - _inH);
        _draw.Fill(o, _color, 0, _y, _x, f.Height);
        _draw.Copy(o, f, _x, _y, 0, 0, f.Width, f.Height);
        _draw.Fill(o, _color, _x + _inW, _y, _w - _x - _inW, f.Height);
        Graph.Recycle(f);
        Send(0, o);
    }
}

public sealed class HFlipFilter : Filter
{
    protected override bool GenericTimeline => true;
    private readonly int[] _step = new int[4];

    protected internal override void QueryFormats() => SetFormats(FormatLists.Where(static d =>
        !d.Has(PixFmtFlags.Bitstream) && !(d.Log2ChromaW != d.Log2ChromaH && d.Comp.Length > 1 && d.Comp[0].Plane == d.Comp[1].Plane)));

    protected internal override void ConfigureInput(Link l) => FilterUtil.MaxPixelSteps(l.Desc, _step);

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewVideo(Out);
        o.CopyProps(f);
        var d = In.Desc;
        bool pal = d.Has(PixFmtFlags.Palette), bayer = d.Has(PixFmtFlags.Bayer) && (f.Width & 1) == 0;
        if (pal) f.Row(1, 0, 1024).CopyTo(o.Row(1, 0, 1024));
        int planes = pal ? 1 : f.PlaneCount;
        for (int p = 0; p < planes; p++)
        {
            bool chroma = p is 1 or 2;
            int w = chroma ? MathUtil.CeilRShift(f.Width, d.Log2ChromaW) : f.Width, h = d.PlaneHeight(p, f.Height), step = _step[p];
            if (bayer) (w, step) = (w / 2, step * 2);
            for (int y = 0; y < h; y++) FilterUtil.Reverse(f.Row(p, y, w * step), o.Row(p, y, w * step), step);
        }
        Graph.Recycle(f);
        Send(0, o);
    }
}

public sealed class VFlipFilter : Filter
{
    protected override bool GenericTimeline => true;

    protected override void OnFrame(int pad, Frame f)
    {
        var d = In.Desc;
        if (d.Has(PixFmtFlags.Bayer)) { FlipBayer(f); return; }
        int n = d.Has(PixFmtFlags.Palette) ? 1 : f.PlaneCount;
        for (int p = 0; p < n; p++)
        {
            ref var pl = ref f.Planes[p];
            pl.Offset += (d.PlaneHeight(p, In.Height) - 1) * pl.Stride;
            pl.Stride = -pl.Stride;
        }
        Send(0, f);
    }

    /// <summary>Pairs of rows stay together, so that the colour pattern does not change.</summary>
    private void FlipBayer(Frame f)
    {
        int h = Out.Height, n = Out.Width << (In.Desc.Comp[0].Step > 1 ? 1 : 0);
        if ((h & 1) != 0) throw SharpFFException.InvalidData("Bayer vertical flip needs even height");
        var o = NewVideo(Out);
        o.CopyProps(f);
        for (int y = 0; y < h; y++) f.Row(0, y, n).CopyTo(o.Row(0, h - 2 - (y & ~1) + (y & 1), n));
        Graph.Recycle(f);
        Send(0, o);
    }
}

public sealed class TransposeFilter : Filter
{
    private int _dir, _passthrough;
    private readonly int[] _step = new int[4];

    protected internal override void Init()
    {
        _dir = Options.Int("dir", 0, 7, ("cclock_flip", 0), ("clock", 1), ("cclock", 2), ("clock_flip", 3));
        _passthrough = Options.Int("passthrough", 0, int.MaxValue, ("none", 0), ("portrait", 2), ("landscape", 1));
    }

    protected internal override void QueryFormats() => SetFormats(FormatLists.Where(static d =>
        !d.Has(PixFmtFlags.Palette) && !d.Has(PixFmtFlags.Bitstream) && d.Log2ChromaW == d.Log2ChromaH));

    protected internal override void ConfigureOutput(Link o)
    {
        var i = In;
        if ((_dir & 4) != 0) (_dir, _passthrough) = (_dir & 3, 1);
        if (i.Width >= i.Height && _passthrough == 1 || i.Width <= i.Height && _passthrough == 2) return;
        _passthrough = 0;
        FilterUtil.MaxPixelSteps(o.Desc, _step);
        (o.Width, o.Height) = (i.Height, i.Width);
        o.Sar = i.Sar.Num != 0 ? new(i.Sar.Den, i.Sar.Num) : i.Sar;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_passthrough != 0) { Send(0, f); return; }
        var o = NewVideo(Out);
        o.CopyProps(f);
        o.SampleAspectRatio = f.SampleAspectRatio.Num == 0 ? f.SampleAspectRatio : new(f.SampleAspectRatio.Den, f.SampleAspectRatio.Num);
        var d = Out.Desc;
        for (int p = 0; p < f.PlaneCount; p++)
        {
            int step = _step[p], inH = d.PlaneHeight(p, f.Height), outW = inH, outH = d.PlaneHeight(p, o.Height);
            var (sp, dp) = (f.Planes[p], o.Planes[p]);
            int so = sp.Offset, ss = sp.Stride, dO = dp.Offset, ds = dp.Stride;
            if ((_dir & 1) != 0) (so, ss) = (so + ss * (inH - 1), -ss);
            if ((_dir & 2) != 0) (dO, ds) = (dO + ds * (outH - 1), -ds);
            FilterUtil.Transpose(sp.Buffer!.Span, so, ss, dp.Buffer!.Span, dO, ds, outW, outH, step);
        }
        Graph.Recycle(f);
        Send(0, o);
    }
}

internal static class FilterUtil
{
    /// <summary>av_gcd_q.</summary>
    public static Rational Gcd(Rational a, Rational b) => FrameSync.GcdQ(a, b);

    /// <summary>sscanf("%d"): white space, a sign and digits; the rest is left in <paramref name="s"/>.</summary>
    public static bool ScanLong(ref ReadOnlySpan<char> s, out long v)
    {
        s = s.TrimStart(" \t\n\v\f\r");
        int n = s.Length > 0 && s[0] is '-' or '+' ? 1 : 0;
        while (n < s.Length && char.IsAsciiDigit(s[n])) n++;
        bool ok = long.TryParse(s[..n], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out v);
        s = s[n..];
        return ok;
    }

    /// <summary>sscanf("%f").</summary>
    public static float? ScanFloat(string t)
    {
        var s = t.AsSpan().TrimStart();
        for (int k = s.Length; k > 0; k--)
            if (float.TryParse(s[..k], System.Globalization.NumberStyles.AllowLeadingSign | System.Globalization.NumberStyles.AllowDecimalPoint | System.Globalization.NumberStyles.AllowExponent, System.Globalization.CultureInfo.InvariantCulture, out float v)) return v;
        return null;
    }

    public static int? ScanInt(string t)
    {
        ReadOnlySpan<char> s = t;
        return ScanLong(ref s, out long v) ? (int)v : null;
    }

    /// <summary>av_image_fill_max_pixsteps.</summary>
    public static void MaxPixelSteps(PixFmtDescriptor d, Span<int> steps)
    {
        steps.Clear();
        foreach (var c in d.Comp) steps[c.Plane] = Math.Max(steps[c.Plane], c.Step);
    }

    /// <summary>(int)x with the x86 result for values out of range.</summary>
    /// <summary>(int64_t)x with the x86 result for values out of range.</summary>
    public static long ToLong(double x) => x is >= -9223372036854775808.0 and < 9223372036854775808.0 ? (long)x : long.MinValue;

    public static void Lookup(Span<byte> r, byte[] table) => Lookup(r, r, table);

    /// <summary>d[x] = table[s[x]]; both rows may be the same.</summary>
    public static void Lookup(ReadOnlySpan<byte> s, Span<byte> d, byte[] table)
    {
        var t = table.AsSpan(0, 256);
        for (; d.Length >= 8; d = d[8..], s = s[8..])
        {
            ulong v = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(s);
            uint a = t[(byte)v] | (uint)t[(byte)(v >> 8)] << 8 | (uint)t[(byte)(v >> 16)] << 16 | (uint)t[(byte)(v >> 24)] << 24;
            uint b = t[(byte)(v >> 32)] | (uint)t[(byte)(v >> 40)] << 8 | (uint)t[(byte)(v >> 48)] << 16 | (uint)t[(byte)(v >> 56)] << 24;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(d, a | (ulong)b << 32);
        }
        for (int x = 0; x < d.Length; x++) d[x] = t[s[x]];
    }

    /// <summary>The same for rows of little-endian 16-bit samples.</summary>
    public static void Lookup16(Span<byte> r, ushort[] table)
    {
        var t = table.AsSpan(0, 65536);
        for (; r.Length >= 2; r = r[2..])
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(r, t[System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(r)]);
    }

    /// <summary>ff_fill_rgba_map: planes, or sample offsets in packed formats, of r, g, b, a.</summary>
    public static void RgbaMap(PixFmtDescriptor d, Span<int> map)
    {
        bool planar = d.Has(PixFmtFlags.Planar);
        for (int i = 0; i < d.Comp.Length; i++) map[i] = planar ? d.Comp[i].Plane : d.Comp[i].Offset / ((d.Comp[i].Depth + 7) / 8);
        if (d.NbComponents == 3 && map.Length > 3) map[3] = planar || map[0] == 0 || map[1] == 0 || map[2] == 0 ? 3 : 0;
    }

    /// <summary>av_clipd_c.</summary>
    public static double Clip(double a, double min, double max) => a > min ? a > max ? max : a : min;

    public static int PixelStep(PixFmtDescriptor d, int plane)
    {
        int step = 0;
        foreach (var c in d.Comp) if (c.Plane == plane) step = Math.Max(step, c.Step);
        return step;
    }

    /// <summary>Moves the start of a plane by bytes and rows; the frame shares its buffers.</summary>
    public static void Shift(Frame f, int plane, int bytes, int rows)
    {
        ref var p = ref f.Planes[plane];
        p.Offset += rows * p.Stride + bytes;
    }

    /// <summary>A colour as RGB samples or BT.709 YUV samples, in the order of the planes or of a packed pixel.</summary>
    public static void FillColor(PixFmtDescriptor d, uint c, int[] fill)
    {
        int r = (int)(c >> 24), g = (int)(c >> 16 & 255), b = (int)(c >> 8 & 255), a = (int)(c & 255), k = 1 << (d.Comp[0].Depth - 8);
        if (d.Has(PixFmtFlags.Rgb))
        {
            Span<int> map = stackalloc int[4];
            if (d.Comp.Length < 4 && !d.Has(PixFmtFlags.Planar)) map[3] = 3;
            RgbaMap(d, map);
            (fill[map[3]], fill[map[0]], fill[map[1]], fill[map[2]]) = (a * k, r * k, g * k, b * k);
        }
        else (fill[0], fill[1], fill[2], fill[3]) = (Pix.RgbToYBt709(r, g, b) * k, Pix.RgbToUBt709(r, g, b) * k, Pix.RgbToVBt709(r, g, b) * k, a * k);
    }

    /// <summary>Copies pixels of <paramref name="step"/> bytes in reverse order.</summary>
    public static void Reverse(ReadOnlySpan<byte> s, Span<byte> d, int step)
    {
        int n = s.Length, i = 0;
        if (Vector256.IsHardwareAccelerated && 32 % step == 0)
        {
            var idx = step switch
            {
                1 => Vector256.Create((byte)15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0),
                2 => Vector256.Create((byte)14, 15, 12, 13, 10, 11, 8, 9, 6, 7, 4, 5, 2, 3, 0, 1, 14, 15, 12, 13, 10, 11, 8, 9, 6, 7, 4, 5, 2, 3, 0, 1),
                4 => Vector256.Create((byte)12, 13, 14, 15, 8, 9, 10, 11, 4, 5, 6, 7, 0, 1, 2, 3, 12, 13, 14, 15, 8, 9, 10, 11, 4, 5, 6, 7, 0, 1, 2, 3),
                8 => Vector256.Create((byte)8, 9, 10, 11, 12, 13, 14, 15, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 0, 1, 2, 3, 4, 5, 6, 7),
                _ => Vector256.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15),
            };
            for (; i <= n - 32; i += 32)
            {
                var x = Vector256.Create(s.Slice(n - 32 - i, 32));
                var v = Avx2.IsSupported ? Avx2.Shuffle(x, idx) : Vector256.Create(Vector128.ShuffleNative(x.GetLower(), idx.GetLower()), Vector128.ShuffleNative(x.GetUpper(), idx.GetLower()));
                Vector256.Create(v.GetUpper(), v.GetLower()).CopyTo(d[i..]);
            }
        }
        else if (Vector128.IsHardwareAccelerated && step is 3 or 6)
        {
            // the bytes above the last whole pixel are overwritten by the next vector
            var (idx, bytes) = step == 3
                ? (Vector128.Create((byte)13, 14, 15, 10, 11, 12, 7, 8, 9, 4, 5, 6, 1, 2, 3, 0), 15)
                : (Vector128.Create((byte)10, 11, 12, 13, 14, 15, 4, 5, 6, 7, 8, 9, 0, 1, 2, 3), 12);
            for (; i <= n - 16; i += bytes) Vector128.ShuffleNative(Vector128.Create(s.Slice(n - 16 - i, 16)), idx).CopyTo(d.Slice(i, 16));
        }
        if (step == 1) for (; i < n; i++) d[i] = s[n - 1 - i];
        else for (; i <= n - step; i += step) s.Slice(n - step - i, step).CopyTo(d.Slice(i, step));
    }

    public static void Transpose(ReadOnlySpan<byte> src, int so, int ss, Span<byte> dst, int dO, int ds, int w, int h, int step)
    {
        int y0 = 0;
        if (step is 1 or 2 && Vector128.IsHardwareAccelerated)
        {
            int block = 16 / step;
            for (; y0 <= h - block; y0 += block)
            {
                int x = 0;
                if (Avx2.IsSupported)
                {
                    if (step == 1)
                        for (; x <= w - 16; x += 16) Block8Avx2(src, so + x * ss + y0, ss, dst, dO + y0 * ds + x, ds);
                    else
                        for (; x <= w - 16; x += 16) Block16Avx2(src, so + x * ss + y0 * 2, ss, dst, dO + y0 * ds + 2 * x, ds);
                }
                for (; x <= w - block; x += block)
                    if (step == 1) Block8(src, so + x * ss + y0, ss, dst, dO + y0 * ds + x, ds);
                    else Block16(src, so + x * ss + y0 * 2, ss, dst, dO + y0 * ds + 2 * x, ds);
                if (x < w) Scalar(src, so + x * ss + y0 * step, ss, dst, dO + y0 * ds + x * step, ds, w - x, block, step);
            }
            if (y0 < h) Scalar(src, so + y0 * step, ss, dst, dO + y0 * ds, ds, w, h - y0, step);
            return;
        }
        if (step is 3 or 4 && Vector128.IsHardwareAccelerated)
            // 16 bytes are read, 12 of them used for three byte pixels
            for (int end = step == 4 ? h - 4 : h - 6; y0 <= end; y0 += 4)
            {
                int x = 0;
                for (; x <= w - 4; x += 4) Block32(src, so + x * ss + y0 * step, ss, dst, dO + y0 * ds + x * step, ds, step == 3);
                if (x < w) Scalar(src, so + x * ss + y0 * step, ss, dst, dO + y0 * ds + x * step, ds, w - x, 4, step);
            }
        for (; y0 < h; y0 += 8)
            for (int x = 0; x < w; x += 8)
                Scalar(src, so + x * ss + y0 * step, ss, dst, dO + y0 * ds + x * step, ds, Math.Min(8, w - x), Math.Min(8, h - y0), step);
    }

    private static void Scalar(ReadOnlySpan<byte> src, int so, int ss, Span<byte> dst, int dO, int ds, int w, int h, int step)
    {
        for (int y = 0; y < h; y++, so += step, dO += ds)
        {
            var d = dst.Slice(dO, w * step);
            int s = so;
            switch (step)
            {
                case 1: for (int x = 0; x < d.Length; x++, s += ss) d[x] = src[s]; break;
                case 4: for (int x = 0; x <= d.Length - 4; x += 4, s += ss) BinaryPrimitives.WriteUInt32LittleEndian(d[x..], BinaryPrimitives.ReadUInt32LittleEndian(src[s..])); break;
                case 8: for (int x = 0; x <= d.Length - 8; x += 8, s += ss) BinaryPrimitives.WriteUInt64LittleEndian(d[x..], BinaryPrimitives.ReadUInt64LittleEndian(src[s..])); break;
                case 6:
                    for (int x = 0; x <= d.Length - 6; x += 6, s += ss)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(d[x..], BinaryPrimitives.ReadUInt32LittleEndian(src[s..]));
                        BinaryPrimitives.WriteUInt16LittleEndian(d[(x + 4)..], BinaryPrimitives.ReadUInt16LittleEndian(src[(s + 4)..]));
                    }
                    break;
                default: for (int x = 0; x < d.Length; x += step, s += ss) src.Slice(s, step).CopyTo(d[x..]); break;
            }
        }
    }

    /// <summary>4 x 4 pixels of three or four bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Block32(ReadOnlySpan<byte> s, int so, int ss, Span<byte> d, int dO, int ds, bool three)
    {
        Vector128<byte> a = Vector128.Create(s.Slice(so, 16)), b = Vector128.Create(s.Slice(so + ss, 16)), c = Vector128.Create(s.Slice(so + 2 * ss, 16)), e = Vector128.Create(s.Slice(so + 3 * ss, 16));
        if (three)
        {
            var wide = Vector128.Create((byte)0, 1, 2, 2, 3, 4, 5, 5, 6, 7, 8, 8, 9, 10, 11, 11);
            (a, b, c, e) = (Vector128.ShuffleNative(a, wide), Vector128.ShuffleNative(b, wide), Vector128.ShuffleNative(c, wide), Vector128.ShuffleNative(e, wide));
        }
        Vector128<uint> l0 = Vector128.ZipLower(a.AsUInt32(), c.AsUInt32()), l1 = Vector128.ZipLower(b.AsUInt32(), e.AsUInt32()), h0 = Vector128.ZipUpper(a.AsUInt32(), c.AsUInt32()), h1 = Vector128.ZipUpper(b.AsUInt32(), e.AsUInt32());
        Put(Vector128.ZipLower(l0, l1).AsByte(), d, dO, three);
        Put(Vector128.ZipUpper(l0, l1).AsByte(), d, dO + ds, three);
        Put(Vector128.ZipLower(h0, h1).AsByte(), d, dO + 2 * ds, three);
        Put(Vector128.ZipUpper(h0, h1).AsByte(), d, dO + 3 * ds, three);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Put(Vector128<byte> v, Span<byte> d, int at, bool three)
        {
            if (!three) { v.CopyTo(d.Slice(at, 16)); return; }
            v = Vector128.ShuffleNative(v, Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 14, 14, 14, 14));
            d = d.Slice(at, 12);
            BinaryPrimitives.WriteUInt64LittleEndian(d, v.AsUInt64().ToScalar());
            BinaryPrimitives.WriteUInt32LittleEndian(d[8..], v.AsUInt32()[2]);
        }
    }

    private static void Block8(ReadOnlySpan<byte> s, int so, int ss, Span<byte> d, int dO, int ds)
    {
        Span<Vector128<byte>> a = stackalloc Vector128<byte>[16], b = stackalloc Vector128<byte>[16];
        for (int i = 0; i < 16; i++) a[i] = Vector128.Create(s.Slice(so + i * ss, 16));
        // four perfect shuffles of the row index transpose the block
        for (int pass = 0; pass < 4; pass++)
        {
            for (int i = 0; i < 8; i++)
            {
                b[2 * i] = Vector128.ZipLower(a[i], a[i + 8]);
                b[2 * i + 1] = Vector128.ZipUpper(a[i], a[i + 8]);
            }
            var t = a;
            a = b;
            b = t;
        }
        for (int i = 0; i < 16; i++) a[i].CopyTo(d.Slice(dO + i * ds, 16));
    }

    private static void Block16(ReadOnlySpan<byte> s, int so, int ss, Span<byte> d, int dO, int ds)
    {
        var a0 = Vector128.Create(s.Slice(so, 16)).AsUInt16();
        var a1 = Vector128.Create(s.Slice(so + ss, 16)).AsUInt16();
        var a2 = Vector128.Create(s.Slice(so + 2 * ss, 16)).AsUInt16();
        var a3 = Vector128.Create(s.Slice(so + 3 * ss, 16)).AsUInt16();
        var a4 = Vector128.Create(s.Slice(so + 4 * ss, 16)).AsUInt16();
        var a5 = Vector128.Create(s.Slice(so + 5 * ss, 16)).AsUInt16();
        var a6 = Vector128.Create(s.Slice(so + 6 * ss, 16)).AsUInt16();
        var a7 = Vector128.Create(s.Slice(so + 7 * ss, 16)).AsUInt16();
        Vector128<ushort> b0 = Vector128.ZipLower(a0, a4), b1 = Vector128.ZipUpper(a0, a4), b2 = Vector128.ZipLower(a1, a5), b3 = Vector128.ZipUpper(a1, a5);
        Vector128<ushort> b4 = Vector128.ZipLower(a2, a6), b5 = Vector128.ZipUpper(a2, a6), b6 = Vector128.ZipLower(a3, a7), b7 = Vector128.ZipUpper(a3, a7);
        (a0, a1, a2, a3) = (Vector128.ZipLower(b0, b4), Vector128.ZipUpper(b0, b4), Vector128.ZipLower(b1, b5), Vector128.ZipUpper(b1, b5));
        (a4, a5, a6, a7) = (Vector128.ZipLower(b2, b6), Vector128.ZipUpper(b2, b6), Vector128.ZipLower(b3, b7), Vector128.ZipUpper(b3, b7));
        Vector128.ZipLower(a0, a4).AsByte().CopyTo(d.Slice(dO, 16));
        Vector128.ZipUpper(a0, a4).AsByte().CopyTo(d.Slice(dO + ds, 16));
        Vector128.ZipLower(a1, a5).AsByte().CopyTo(d.Slice(dO + 2 * ds, 16));
        Vector128.ZipUpper(a1, a5).AsByte().CopyTo(d.Slice(dO + 3 * ds, 16));
        Vector128.ZipLower(a2, a6).AsByte().CopyTo(d.Slice(dO + 4 * ds, 16));
        Vector128.ZipUpper(a2, a6).AsByte().CopyTo(d.Slice(dO + 5 * ds, 16));
        Vector128.ZipLower(a3, a7).AsByte().CopyTo(d.Slice(dO + 6 * ds, 16));
        Vector128.ZipUpper(a3, a7).AsByte().CopyTo(d.Slice(dO + 7 * ds, 16));
    }

    /// <summary>Source rows i and i + 8, so that each lane has eight rows to transpose.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Rows(ReadOnlySpan<byte> s, int at, int ss) =>
        Vector256.Create(Vector128.Create(s.Slice(at, 16)), Vector128.Create(s.Slice(at + 8 * ss, 16)));

    /// <summary>16 source rows of 8 samples to 8 rows of 16.</summary>
    private static void Block16Avx2(ReadOnlySpan<byte> s, int so, int ss, Span<byte> d, int dO, int ds)
    {
        Vector256<ushort> a0 = Rows(s, so, ss).AsUInt16(), a1 = Rows(s, so + ss, ss).AsUInt16(), a2 = Rows(s, so + 2 * ss, ss).AsUInt16(), a3 = Rows(s, so + 3 * ss, ss).AsUInt16();
        Vector256<ushort> a4 = Rows(s, so + 4 * ss, ss).AsUInt16(), a5 = Rows(s, so + 5 * ss, ss).AsUInt16(), a6 = Rows(s, so + 6 * ss, ss).AsUInt16(), a7 = Rows(s, so + 7 * ss, ss).AsUInt16();
        Vector256<ushort> b0 = Avx2.UnpackLow(a0, a4), b1 = Avx2.UnpackHigh(a0, a4), b2 = Avx2.UnpackLow(a1, a5), b3 = Avx2.UnpackHigh(a1, a5);
        Vector256<ushort> b4 = Avx2.UnpackLow(a2, a6), b5 = Avx2.UnpackHigh(a2, a6), b6 = Avx2.UnpackLow(a3, a7), b7 = Avx2.UnpackHigh(a3, a7);
        (a0, a1, a2, a3) = (Avx2.UnpackLow(b0, b4), Avx2.UnpackHigh(b0, b4), Avx2.UnpackLow(b1, b5), Avx2.UnpackHigh(b1, b5));
        (a4, a5, a6, a7) = (Avx2.UnpackLow(b2, b6), Avx2.UnpackHigh(b2, b6), Avx2.UnpackLow(b3, b7), Avx2.UnpackHigh(b3, b7));
        Avx2.UnpackLow(a0, a4).AsByte().CopyTo(d.Slice(dO, 32));
        Avx2.UnpackHigh(a0, a4).AsByte().CopyTo(d.Slice(dO + ds, 32));
        Avx2.UnpackLow(a1, a5).AsByte().CopyTo(d.Slice(dO + 2 * ds, 32));
        Avx2.UnpackHigh(a1, a5).AsByte().CopyTo(d.Slice(dO + 3 * ds, 32));
        Avx2.UnpackLow(a2, a6).AsByte().CopyTo(d.Slice(dO + 4 * ds, 32));
        Avx2.UnpackHigh(a2, a6).AsByte().CopyTo(d.Slice(dO + 5 * ds, 32));
        Avx2.UnpackLow(a3, a7).AsByte().CopyTo(d.Slice(dO + 6 * ds, 32));
        Avx2.UnpackHigh(a3, a7).AsByte().CopyTo(d.Slice(dO + 7 * ds, 32));
    }

    /// <summary>16 x 16 bytes.</summary>
    private static void Block8Avx2(ReadOnlySpan<byte> s, int so, int ss, Span<byte> d, int dO, int ds)
    {
        Vector256<byte> a0 = Rows(s, so, ss), a1 = Rows(s, so + ss, ss), a2 = Rows(s, so + 2 * ss, ss), a3 = Rows(s, so + 3 * ss, ss);
        Vector256<byte> a4 = Rows(s, so + 4 * ss, ss), a5 = Rows(s, so + 5 * ss, ss), a6 = Rows(s, so + 6 * ss, ss), a7 = Rows(s, so + 7 * ss, ss);
        Vector256<byte> b0 = Avx2.UnpackLow(a0, a4), b1 = Avx2.UnpackHigh(a0, a4), b2 = Avx2.UnpackLow(a1, a5), b3 = Avx2.UnpackHigh(a1, a5);
        Vector256<byte> b4 = Avx2.UnpackLow(a2, a6), b5 = Avx2.UnpackHigh(a2, a6), b6 = Avx2.UnpackLow(a3, a7), b7 = Avx2.UnpackHigh(a3, a7);
        (a0, a1, a2, a3) = (Avx2.UnpackLow(b0, b4), Avx2.UnpackHigh(b0, b4), Avx2.UnpackLow(b1, b5), Avx2.UnpackHigh(b1, b5));
        (a4, a5, a6, a7) = (Avx2.UnpackLow(b2, b6), Avx2.UnpackHigh(b2, b6), Avx2.UnpackLow(b3, b7), Avx2.UnpackHigh(b3, b7));
        Two(Avx2.UnpackLow(a0, a4), d, dO, ds);
        Two(Avx2.UnpackHigh(a0, a4), d, dO + 2 * ds, ds);
        Two(Avx2.UnpackLow(a1, a5), d, dO + 4 * ds, ds);
        Two(Avx2.UnpackHigh(a1, a5), d, dO + 6 * ds, ds);
        Two(Avx2.UnpackLow(a2, a6), d, dO + 8 * ds, ds);
        Two(Avx2.UnpackHigh(a2, a6), d, dO + 10 * ds, ds);
        Two(Avx2.UnpackLow(a3, a7), d, dO + 12 * ds, ds);
        Two(Avx2.UnpackHigh(a3, a7), d, dO + 14 * ds, ds);
    }

    /// <summary>Stores two rows: each lane has eight samples of both.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Two(Vector256<byte> v, Span<byte> d, int at, int ds)
    {
        v = Avx2.Permute4x64(v.AsUInt64(), 0xD8).AsByte();
        v.GetLower().CopyTo(d.Slice(at, 16));
        v.GetUpper().CopyTo(d.Slice(at + ds, 16));
    }
}
