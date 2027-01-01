// Port of libavfilter/vf_lut2.c, vf_pseudocolor.c, vf_histogram.c, vf_tonemap.c and vf_colordetect.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterLuts()
    {
        Add("colorspace", static () => new ColorSpaceFilter());
        Add("lut2", static () => new Lut2Filter());
        Add("tlut2", static () => new TemporalLut2Filter());
        Add("pseudocolor", static () => new PseudoColorFilter());
        Add("histogram", static () => new HistogramFilter());
        Add("thistogram", static () => new HistogramFilter());
        Add("tonemap", static () => new TonemapFilter());
        Add("colordetect", static () => new ColorDetectFilter());
        RegisterPalettes();
    }

    static partial void RegisterPalettes();
}

/// <summary>The tables of lut2 and tlut2.</summary>
internal sealed class Lut2Table
{
    private static readonly string[] s_names = ["w", "h", "x", "y", "bdx", "bdy"];
    private readonly ushort[][] _lut = new ushort[4][];
    private int _depthX, _depthY, _odepth;

    public void Configure(FilterOptions o, Link x, int depthY, int odepth, int planes)
    {
        (_depthX, _depthY) = (x.Desc.Comp[0].Depth, depthY);
        _odepth = odepth == 0 ? _depthX : odepth;
        for (int p = 0; p < planes; p++)
        {
            var e = Expr.Parse(o.Str("c" + p), s_names);
            var lut = _lut[p] = new ushort[1 << _depthX + depthY];
            double[] v = [x.Width, x.Height, 0, 0, _depthX, depthY];
            for (int j = 0; j < 1 << depthY; j++)
                for (int i = 0; i < 1 << _depthX; i++)
                {
                    (v[2], v[3]) = (i, j);
                    double r = e.Eval(v);
                    if (double.IsNaN(r)) throw SharpFFException.InvalidArgument($"Error when evaluating the expression '{o.Str("c" + p)}' for the values {i} and {j} for the component {p}.");
                    lut[(j << _depthX) + i] = (ushort)(r is > -2147483649.0 and < 2147483648.0 ? (int)r : 0);
                }
        }
    }

    public void Apply(Frame o, Frame x, Frame y, int plane, int w, int h)
    {
        switch (_depthX > 8, _depthY > 8, _odepth > 8)
        {
            case (false, false, false): Apply<U8, U8, U8>(o, x, y, plane, w, h); break;
            case (false, false, true): Apply<U8, U8, U16>(o, x, y, plane, w, h); break;
            case (false, true, false): Apply<U8, U16, U8>(o, x, y, plane, w, h); break;
            case (false, true, true): Apply<U8, U16, U16>(o, x, y, plane, w, h); break;
            case (true, false, false): Apply<U16, U8, U8>(o, x, y, plane, w, h); break;
            case (true, false, true): Apply<U16, U8, U16>(o, x, y, plane, w, h); break;
            case (true, true, false): Apply<U16, U16, U8>(o, x, y, plane, w, h); break;
            default: Apply<U16, U16, U16>(o, x, y, plane, w, h); break;
        }
    }

    private void Apply<TX, TY, TO>(Frame o, Frame x, Frame y, int p, int w, int h) where TX : struct, IPix where TY : struct, IPix where TO : struct, IPix
    {
        ushort[] lut = _lut[p];
        int max = (1 << _odepth) - 1, depth = _depthX;
        for (int r = 0; r < h; r++)
        {
            ReadOnlySpan<byte> a = x.Row(p, r, w * TX.Size), b = y.Row(p, r, w * TY.Size);
            var d = o.Row(p, r, w * TO.Size);
            for (int i = 0; i < w; i++) TO.Put(d, i, Math.Min(lut[(TY.Get(b, i) << depth | TX.Get(a, i)) & lut.Length - 1], max));
        }
    }
}

public sealed class Lut2Filter : SyncFilter
{
    private readonly Lut2Table _lut = new();
    private int _odepth;

    protected override void OnOptionsChanged() => _lut.Configure(Options, In, Inputs[1]!.Desc.Comp[0].Depth, _odepth, In.Desc.PlaneCount);

    internal static int CheckDepth(int d) => d is 0 or 8 or 9 or 10 or 12 or 14 or 16 ? d : throw Invalid($"Invalid output depth {d}");

    protected internal override void Init()
    {
        _odepth = CheckDepth(Options.I("d"));
        SetInputs(2);
    }

    protected internal override void QueryFormats()
    {
        if (_odepth == 0) { SetFormats(List("lut2.all_pix_fmts")); return; }
        foreach (var i in Inputs) i!.In.Formats = ValueSet<int>.Of(List("lut2.all_pix_fmts"));
        Out.Out.Formats = ValueSet<int>.Of(List($"lut2.bit{_odepth}_pix_fmts"));
    }

    protected internal override void ConfigureOutput(Link o)
    {
        var (a, b) = (In, Inputs[1]!);
        (o.Width, o.Height, o.Sar, o.FrameRate) = (a.Width, a.Height, a.Sar, a.FrameRate);
        if (_odepth == 0 && a.PixelFormat != b.PixelFormat) throw Invalid("inputs must be of same pixel format");
        if (a.Width != b.Width || a.Height != b.Height) throw Invalid($"First input link parameters (size {a.Width}x{a.Height}) do not match the corresponding second input link parameters (size {b.Width}x{b.Height})");
        if (a.Desc.PlaneCount != b.Desc.PlaneCount || a.Desc.PlaneCount != o.Desc.PlaneCount) throw Invalid("Numbers of planes do not match.");
        if (PlaneW(a, 1) != PlaneW(b, 1) || PlaneH(a, 1) != PlaneH(b, 1) || PlaneW(a, 1) != PlaneW(o, 1) || PlaneH(a, 1) != PlaneH(o, 1)) throw Invalid("Chroma sizes do not match.");
        ConfigureAll(SyncExtend.Stop, SyncExtend.Infinity);
        Sync[0].Sync = 2;
        _lut.Configure(Options, a, b.Desc.Comp[0].Depth, _odepth, a.Desc.PlaneCount);
        Sync.Configure(Options);
        o.TimeBase = Sync.TimeBase;
    }

    protected override void OnEvent()
    {
        if (!Enabled || Sync.Peek(1) is not { } y)
        {
            var c = Sync.Take(0)!;
            c.Pts = SyncPts;
            Send(0, c);
            return;
        }
        var x = Sync.Peek(0)!;
        var o = NewLike(x);
        for (int p = 0; p < In.Desc.PlaneCount; p++) _lut.Apply(o, x, y, p, PlaneW(p), PlaneH(p));
        o.Pts = SyncPts;
        Send(0, o);
    }
}

public sealed class TemporalLut2Filter : VideoFilter
{
    private readonly Lut2Table _lut = new();
    private Frame? _prev;

    protected override void OnOptionsChanged() => ConfigureOutput(Out);
    protected internal override void QueryFormats() => SetFormats(List("lut2.all_pix_fmts"));
    protected internal override void ConfigureOutput(Link o) => _lut.Configure(Options, In, Depth, 0, In.Desc.PlaneCount);

    protected override void OnFrame(int pad, Frame f)
    {
        if (_prev is not { } prev) { _prev = f; return; }
        Frame o;
        if (!Enabled) o = Clone(f);
        else
        {
            o = NewLike(f);
            DropColorSideData(o);
            for (int p = 0; p < In.Desc.PlaneCount; p++) _lut.Apply(o, f, prev, p, PlaneW(p), PlaneH(p));
        }
        Graph.Recycle(prev);
        _prev = f;
        Send(0, o);
    }

    public override void Dispose() => _prev?.Dispose();
}

public sealed class PseudoColorFilter : VideoFilter
{
    private sealed record Curve(double[] R, double[] G, double[] B, Func<double, double> FR, Func<double, double> FG, Func<double, double> FB, bool Yuv = false, double OffG = 0, double OffB = 0);

    private static double Limit(double x) => Math.Min(Math.Max(x, 0), 1);
    private static double Solar(double x) => 0.5 * Math.Sin(x) + 0.5;
    private static double FieryU(double x) => 0.75 - 0.25 * Math.Cos(2.0 * x * Math.PI);
    private static double FieryV(double x) => 0.25 + 0.25 * Math.Cos(2.0 * x * Math.PI);
    private static double Wave(double x) => 0.25 * Math.Sin(2.0 * x * Math.PI) + 0.5;

    private static Curve Poly(double[] r, double[] g, double[] b) => new(r, g, b, Limit, Limit, Limit);
    private static Curve YuvCurve(Func<double, double> v, Func<double, double> u)
    {
        double[] ramp = [0, 0, 0, 0, 0, 0, 1.0 / 256, 0];
        return new(ramp, ramp, ramp, v, Limit, u, true);
    }

    // magma, inferno, plasma, viridis, turbo, cividis, solar, spectral, cool, heat, fiery, blues, green, helix
    private static Curve Get(int i)
    {
        double[] solar = [0, 0, 0, 0, 0.000001983938313, -0.0007618323, 0.2, -Math.PI / 2];
        return i switch
        {
            0 => Poly([-7.5631093e-16, 7.4289183e-13, -2.8525484e-10, 5.4446085e-08, -5.5596238e-06, 3.0569325e-04, -2.3137421e-03, 1.2152095e-02],
                [1.3217636e-15, -1.2214648e-12, 4.4319712e-10, -8.0197993e-08, 7.6598370e-06, -3.6523704e-04, 8.4836670e-03, -2.5536888e-02],
                [-1.1446568e-15, 1.0013446e-12, -3.5651575e-10, 6.6775016e-08, -6.7120346e-06, 2.7346619e-04, 4.7969657e-03, 1.1971441e-02]),
            1 => Poly([-3.9848859e-18, 9.4821649e-14, -6.7371977e-11, 1.8469937e-08, -2.5359307e-06, 1.7959053e-04, 3.9782564e-04, 2.8845935e-04],
                [6.8408539e-16, -6.5499979e-13, 2.4562526e-10, -4.5989298e-08, 4.5723324e-06, -2.2111913e-04, 5.2023164e-03, -1.1226064e-02],
                [-2.9921470e-15, 2.5864165e-12, -8.7403799e-10, 1.4713388e-07, -1.2701505e-05, 4.5159935e-04, 3.1087989e-03, 1.9122831e-02]),
            2 => Poly([3.6196089e-16, -3.3623041e-13, 1.2324010e-10, -2.2769060e-08, 2.2297792e-06, -1.2567829e-04, 9.9791629e-03, 5.7247918e-02],
                [5.0262888e-16, -5.3193896e-13, 2.2451715e-10, -4.7529623e-08, 5.1374873e-06, -2.3260136e-04, 3.1502825e-03, 1.5362491e-02],
                [-1.7782261e-16, 2.2487839e-13, -1.0610236e-10, 2.4112644e-08, -2.6331623e-06, 8.9499751e-05, 2.1386328e-03, 5.3824268e-01]),
            3 => Poly([9.4850045e-16, -8.6629383e-13, 3.0310944e-10, -5.1340396e-08, 4.6024275e-06, -2.2744239e-04, 4.5559993e-03, 2.5662350e-01],
                [9.6461041e-17, -6.9209477e-14, 1.7625397e-11, -2.0229773e-09, 1.4900110e-07, -1.9315187e-05, 5.8967339e-03, 3.9544827e-03],
                [5.1785449e-16, -3.6663004e-13, 1.0249990e-10, -1.5431998e-08, 1.5007941e-06, -1.2001502e-04, 7.6951526e-03, 3.2292815e-01]),
            4 => Poly([-4.3683890e-15, 3.7020347e-12, -1.1712592e-09, 1.6401790e-07, -8.6842919e-06, -1.8542465e-06, 8.4485325e-03, 1.6267077e-01],
                [-4.0011069e-16, 2.7861423e-13, -6.3388921e-11, 5.8872238e-09, -5.4466522e-07, 1.8037114e-05, 1.0599869e-02, 7.6914696e-02],
                [-2.8242609e-15, 2.9234108e-12, -1.1726546e-09, 2.2552115e-07, -2.0059387e-05, 5.0595552e-04, 1.7714932e-02, 2.7271836e-01]),
            5 => Poly([-9.5484131e-16, 9.6988184e-13, -4.0058766e-10, 8.5743924e-08, -9.9644797e-06, 5.9197908e-04, -1.0361579e-02, 3.3164429e-02],
                [1.2731941e-17, -9.4238449e-15, 2.2808841e-12, -1.1548296e-10, -2.3888913e-08, 3.8986680e-06, 2.5879330e-03, 1.2769733e-01],
                [4.6004608e-16, -5.0686849e-13, 2.2753449e-10, -5.3074099e-08, 6.7196096e-06, -4.4120020e-04, 1.3435551e-02, 2.8293355e-01]),
            6 => new(solar, solar, solar, Solar, Solar, Solar, false, -9, 9),
            7 => Poly([-1.6820e-15, 1.4982e-12, -5.0442e-10, 8.0490e-08, -6.1903e-06, 1.5821e-04, 6.4359e-03, 6.2887e-01],
                [1.2526e-15, -1.2203e-12, 4.7013e-10, -8.9360e-08, 8.3839e-06, -3.6642e-04, 1.4784e-02, -9.8075e-03],
                [1.4755e-15, -1.6765e-12, 7.3188e-10, -1.5522e-07, 1.6406e-05, -7.7883e-04, 1.4502e-02, 2.1597e-01]),
            8 => YuvCurve(static x => 0.25 * Math.Sin(2.0 * x * Math.PI - Math.PI) + 0.5, Wave),
            9 => YuvCurve(static x => 0.25 * Math.Cos(2.0 * x * Math.PI + Math.PI) + 0.75, Wave),
            10 => YuvCurve(FieryU, FieryV),
            11 => YuvCurve(FieryV, FieryU),
            12 => YuvCurve(FieryV, FieryV),
            _ => YuvCurve(static x => 0.5 + 0.15 * Math.Sin(5.0 * x * Math.PI + Math.PI), static x => 0.5 + 0.15 * Math.Cos(6.0 * x * Math.PI + Math.PI / 2)),
        };
    }

    // End of each range (/ 65536) and its colour; a negative colour leaves the picture alone.
    private static (int[] Ends, float[][] Fill) Ranges(int preset)
    {
        float[] keep = [-1, -1, -1], purple = [0.5f, 0, 0.5f], red = [1, 0, 0];
        return preset switch
        {
            6 => ([4096, 60416, 65536], [purple, keep, red]),
            11 => ([4096, 60161, 65536], [purple, keep, red]),
            12 => ([1280, 62977, 65536], [purple, keep, red]),
            13 => ([256, 65280, 65536], [purple, keep, red]),
            7 => ([4096, 5632, 57856, 60416, 65536], [purple, [0, 1, 1], keep, [1, 1, 0], red]),
            8 => ([8192, 65536], [[0.8f, 0.4f, 0.8f], keep]),
            _ => ([54784, 57344, 65536], [keep, [1, 0.3f, 0.6f], [1, 0.2f, 0.5f]]),
        };
    }

    private static int CurveOf(int preset) => preset switch { < 6 => preset, 10 => 6, _ => preset - 7 };

    private static readonly string[] s_names = ["w", "h", "val", "ymin", "umin", "vmin", "amin", "ymax", "umax", "vmax", "amax"];
    private readonly int[][] _lut = [new int[65536], new int[65536], new int[65536], new int[65536]];
    private int _index, _max;
    private float _opacity;

    private static double Eval(double[] poly, double x, Func<double, double> f)
    {
        double r = 0;
        for (int i = 0; i < 8; i++) r += Math.Pow(x, i) * poly[7 - i];
        return f(r);
    }

    protected internal override void ConfigureInput(Link l)
    {
        int planes = l.Desc.PlaneCount, preset = Options.I("preset"), depth = Depth;
        bool rgb = l.Desc.Has(PixFmtFlags.Rgb);
        _index = Options.I("index");
        _opacity = Options.F("opacity");
        _max = (1 << depth) - 1;
        if (_index >= planes) throw Invalid("index out of allowed range");
        if (preset < 0)
        {
            int m = 1 << depth - 8;
            double[] v = [l.Width, l.Height, 0, 16 * m, 16 * m, 16 * m, 0, 235 * m, 240 * m, 240 * m, _max];
            for (int c = 0; c < planes; c++)
            {
                var e = Expr.Parse(Options.Str("c" + c), s_names);
                for (int i = 0; i < 65536; i++)
                {
                    v[2] = i;
                    double r = e.Eval(v);
                    if (double.IsNaN(r)) throw Invalid($"Error when evaluating the expression '{Options.Str("c" + c)}' for the value {i} for the component {c}.");
                    _lut[c][i] = Floats.Int((float)r);
                }
            }
            return;
        }
        bool fills = preset is 6 or 7 or 8 or 9 or 11 or 12 or 13;
        var curve = fills ? null : Get(CurveOf(preset));
        var (ends, fill) = fills ? Ranges(preset) : ([65536], []);
        for (int seg = 0, i = 0; seg < ends.Length; seg++)
            for (int end = (int)(((_max + 1L) * ends[seg] + 65535) / 65536); i < end; i++)
            {
                double r, g, b;
                if (curve is null)
                {
                    (r, g, b) = (fill[seg][0], fill[seg][1], fill[seg][2]);
                    if (g >= 0 && b >= 0 && r >= 0)
                    {
                        (r, g, b) = (r * _max, g * _max, b * _max);
                        if (!rgb) (r, g, b) = ToYuv(r, g, b);
                    }
                }
                else
                {
                    double x = i / (double)_max * 256.0;
                    (g, b, r) = (Eval(curve.G, x + curve.OffG, curve.FG), Eval(curve.B, x + curve.OffB, curve.FB), Eval(curve.R, x, curve.FR));
                    if (!curve.Yuv || !rgb) (r, g, b) = (r * _max, g * _max, b * _max);
                    if (!rgb && !curve.Yuv) (r, g, b) = ToYuv(r, g, b);
                    else if (rgb && curve.Yuv)
                    {
                        const double Wr = 0.2126, Wb = 0.0722, Wg = 1 - Wr - Wb, Umax = 0.436, Vmax = 0.615;
                        double y = g, u = b - 0.5, v = r - 0.5;
                        r = Math.Clamp((y + v * (1 - Wr) / Vmax) * _max, 0, _max);
                        g = Math.Clamp((y - u * Wb * (1 - Wb) / (Umax * Wg) - v * Wr * (1 - Wr) / (Vmax * Wg)) * _max, 0, _max);
                        b = Math.Clamp((y + u * (1 - Wb) / Umax) * _max, 0, _max);
                    }
                }
                (_lut[0][i], _lut[1][i], _lut[2][i], _lut[3][i]) = (Floats.Int((float)g), Floats.Int((float)b), Floats.Int((float)r), _max);
            }
    }

    private (double V, double Y, double U) ToYuv(double r, double g, double b) => (
        (0.50000 * 224.0 / 255.0) * r - (0.45415 * 224.0 / 255.0) * g - (0.04585 * 224.0 / 255.0) * b + _max * 0.5,
        (0.21260 * 219.0 / 255.0) * r + (0.71520 * 219.0 / 255.0) * g + (0.07220 * 219.0 / 255.0) * b,
        -(0.11457 * 224.0 / 255.0) * r - (0.38543 * 224.0 / 255.0) * g + (0.50000 * 224.0 / 255.0) * b + _max * 0.5);

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
            if (Depth > 8) Process<U16>(f, o, p);
            else Process<U8>(f, o, p);
        Graph.Recycle(f);
        Send(0, o);
    }

    private void Process<T>(Frame f, Frame o, int p) where T : struct, IPix
    {
        bool chroma = p is 1 or 2, ichroma = _index is 1 or 2;
        int w = PlaneW(p), h = PlaneH(p), max = _max;
        // position in the index plane: x << up >> down
        var (sx, sy) = (In.Desc.Log2ChromaW, In.Desc.Log2ChromaH);
        var (upX, upY, downX, downY) = chroma == ichroma ? (0, 0, 0, 0) : chroma ? (sx, sy, 0, 0) : (0, 0, sx, sy);
        ReadOnlySpan<int> lut = _lut[p].AsSpan(0, 65536);
        float opacity = _opacity;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> i = f.Row(_index, y << upY >> downY, PlaneW(_index) * T.Size), s = f.Row(p, y, w * T.Size);
            var d = o.Row(p, y, w * T.Size);
            if (opacity == 1)
                for (int x = 0; x < w; x++)
                {
                    int v = lut[T.Get(i, x << upX >> downX) & 65535];
                    T.Put(d, x, (uint)v <= (uint)max ? v : T.Get(s, x));
                }
            else
                for (int x = 0; x < w; x++)
                {
                    int v = lut[T.Get(i, x << upX >> downX) & 65535], q = T.Get(s, x);
                    T.Put(d, x, (uint)v <= (uint)max ? (int)(q + (v - (float)q) * opacity) : q);
                }
        }
    }

    protected override void OnOptionsChanged()
    {
        int old = _index;
        try { ConfigureInput(In); }
        catch (SharpFFException)
        {
            _index = old;
            Options.SetValue("index", old);
            throw;
        }
    }
}

public sealed class HistogramFilter : VideoFilter
{
    private readonly uint[] _hist = new uint[65536];
    private readonly ushort[] _tops = new ushort[65536];
    private readonly byte[][] _bg = new byte[4][], _fg = new byte[4][];
    private readonly byte[] _envelope = new byte[4];
    private readonly int[] _start = new int[4];
    private bool _temporal, _log, _useEnvelope;
    private int _size, _mult, _mid, _ncomp, _dncomp, _width, _x, _mode, _components, _level, _scale, _slide;
    private Frame? _out;

    private (bool Rgb, int Bits)? Common()
    {
        if (In.Out.Formats?.Items is not { Count: > 0 } l) return null;
        static (bool, int) Key(int f) { var d = PixelFormats.Get((PixelFormat)f); return (d.Has(PixFmtFlags.Rgb), d.Comp[0].Depth); }
        var k = Key(l[0]);
        return l.TrueForAll(x => Key(x) == k) && k.Item2 is 8 or 9 or 10 or 12 ? k : null;
    }

    protected internal override int[]? KnownInputFormats => List("histogram.levels_in_pix_fmts");
    protected internal override bool FormatsReady => Common() is not null;

    protected internal override void QueryFormats()
    {
        var (rgb, bits) = Common()!.Value;
        Out.Out.Formats = ValueSet<int>.Of(List($"histogram.levels_out_{(rgb ? "rgb" : "yuv")}{bits}_pix_fmts"));
    }

    protected internal override void ConfigureInput(Link l)
    {
        _temporal = Name == "thistogram";
        (_mode, _log, _components) = (Options.I("display_mode"), Options.I("levels_mode") != 0, Options.I("components"));
        if (_temporal)
        {
            (_width, _useEnvelope, _slide) = (Options.I("width"), Options.B("envelope"), Options.I("slide"));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(_envelope, Options.Color("ecolor"));
        }
        else (_level, _scale) = (Options.I("level_height"), Options.I("scale_height"));
        var d = l.Desc;
        _ncomp = d.NbComponents;
        _size = 1 << d.Comp[0].Depth;
        _mult = _size / 256;
        bool rgb = d.Has(PixFmtFlags.Rgb);
        byte[] black = rgb ? [0, 0, 0, 255] : [0, 127, 127, 255], white = rgb ? [255, 255, 255, 255] : [255, 127, 127, 255], gray = [127, 127, 127, 255];
        if (!rgb)
        {
            _mid = 127;
            _start[1] = _start[2] = _size / 2;
            int r = _envelope[0], g = _envelope[1], b = _envelope[2];
            (_envelope[0], _envelope[1], _envelope[2]) = ((byte)Pix.RgbToYBt709(r, g, b), (byte)Pix.RgbToUBt709(r, g, b), (byte)Pix.RgbToVBt709(r, g, b));
        }
        int colors = _temporal || _mode == 0 ? 0 : Options.I("colors_mode");
        // red, green, blue or Y, U, V
        byte[][] own = rgb ? [[255, 0, 0, 255], [0, 255, 0, 255], [0, 0, 255, 255]] : [[(byte)(colors is 5 or 8 or 9 ? 0 : 255), 127, 127, 255], [127, 255, 127, 255], [127, 127, 255, 255]];
        for (int i = 0; i < 4; i++)
        {
            byte[] bg = colors is 1 or 5 ? white : colors is 2 or 3 or 6 ? gray : black, fg = colors is 1 or 3 or 5 or 7 ? black : colors == 9 ? gray : white;
            // the alpha component has no colour of its own and keeps what the swaps left
            if (colors is 4 or 5 or 6 && i < 3) fg = own[i];
            if (colors is 7 or 8 or 9) bg = i < 3 ? own[i] : colors == 7 ? white : black;
            (_bg[i], _fg[i]) = ([.. bg], [.. fg]);
            _fg[i][3] = (byte)((_temporal ? 0 : Options.F("fgopacity")) * 255);
            _bg[i][3] = (byte)(Options.F("bgopacity") * 255);
        }
    }

    protected internal override void ConfigureOutput(Link o)
    {
        _dncomp = o.Desc.NbComponents;
        if (_temporal || _mode == 0) _ncomp = Math.Min(_ncomp, _dncomp);
        int n = 0;
        for (int i = 0; i < _ncomp; i++) n += _components >> i & 1;
        int across = Math.Max(_mode == 1 ? n : 0, 1), down = Math.Max(_mode == 2 ? n : 0, 1);
        if (_temporal)
        {
            if (_width == 0) _width = In.Width;
            (o.Width, o.Height) = (_width * across, _size * down);
        }
        else (o.Width, o.Height) = (_size * across, (_level + _scale) * down);
        o.Sar = new(1, 1);
    }

    private void Put(Frame o, int plane, int x, int y, int v, bool scaled = true)
    {
        if (_size <= 256) o.Row(plane, y, x + 1)[x] = (byte)v;
        else U16.Put(o.Row(plane, y, 2 * x + 2), x, scaled ? v * _mult : v);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        bool wide = _size > 256;
        var o = _out;
        if (_temporal && o is not null)
        {
            o.SideData = null;
            MakeWritable(o);
        }
        else
        {
            o = _out = NewVideo(Out);
            for (int k = 0; k < Out.Desc.PlaneCount; k++)
            {
                int bytes = PlaneW(Out, k) * (wide ? 2 : 1);
                for (int i = 0; i < PlaneH(Out, k); i++) Pix.Fill(o.Row(Out.Desc.Comp[k].Plane, i, bytes), _bg[0][k] * (wide ? _mult : 1), wide);
            }
        }
        for (int m = 0, k = 0; k < _ncomp; k++)
        {
            if ((_components >> k & 1) == 0) continue;
            int p = In.Desc.Comp[k].Plane, step = _temporal ? _width : _size, across = _mode == 1 ? m * step : 0, down = _mode == 2 ? m * (_temporal ? _size : _level + _scale) : 0;
            m++;
            var hist = _hist.AsSpan(0, _size);
            Count(f, p, hist);
            uint max = 1;
            foreach (uint v in hist) max = Math.Max(max, v);
            double maxLog = Math.Log2(unchecked(max + 1));
            if (_temporal) Column(o, p, across, down, hist, max, maxLog);
            else Bars(o, p, across, down, hist, max, maxLog);
            hist.Clear();
        }
        o.CopyProps(f);
        o.SampleAspectRatio = Out.Sar;
        Graph.Recycle(f);
        if (!_temporal) { _out = null; Send(0, o); return; }
        if (++_x >= _width)
        {
            _x = 0;
            if (_slide is 4 or 0) { _out = null; Send(0, o); return; }
        }
        else if (_slide == 4) return;
        Send(0, Clone(o));
    }

    private void Count(Frame f, int p, Span<uint> hist)
    {
        int w = PlaneW(p), h = PlaneH(p), mask = hist.Length - 1;
        for (int y = 0; y < h; y++)
        {
            if (_size <= 256) foreach (byte b in f.Row(p, y, w)) hist[b & mask]++;
            else
            {
                ReadOnlySpan<byte> r = f.Row(p, y, 2 * w);
                for (int x = 0; x < w; x++) hist[U16.Get(r, x) & mask]++;
            }
        }
    }

    private void Bars(Frame o, int p, int x0, int y0, ReadOnlySpan<uint> hist, uint max, double maxLog)
    {
        int n = hist.Length;
        var tops = _tops.AsSpan(0, n);
        for (int i = 0; i < n; i++)
            tops[i] = (ushort)Math.Clamp(_log ? Round(_level * (1.0 - Math.Log2(unchecked(hist[i] + 1)) / maxLog)) : (int)(_level - (hist[i] * (long)_level + max - 1) / max), 0, _level);
        for (int l = _mode != 0 ? 0 : p; l < (_mode != 0 ? _dncomp : p + 1); l++)
            for (int j = 0; j < _level; j++)
                if (n <= 256) Compare(o.Row(l, y0 + j, x0 + n).Slice(x0, n), tops, j, _mode != 0 ? _fg[p][l] : (byte)255, _mode != 0 ? _bg[p][l] : (byte)0, _mode == 0);
                else Compare16(o.Row(l, y0 + j, 2 * (x0 + n)).Slice(2 * x0, 2 * n), tops, j, _mode != 0 ? _fg[p][l] * _mult : 255 * _mult, _mode != 0 ? _bg[p][l] * _mult : 0, _mode == 0);
        for (int l = 0; l < _dncomp; l++)
            for (int j = _level; j < _level + _scale; j++)
                for (int i = 0; i < n; i++) Put(o, l, x0 + i, y0 + j, p == l ? i : _size <= 256 ? _mid : _mid * _mult, false);
    }

    /// <summary>Samples of row y whose bar reaches it get the foreground; the others the background or, with <paramref name="leave"/>, nothing.</summary>
    private static void Compare(Span<byte> d, ReadOnlySpan<ushort> tops, int y, byte fg, byte bg, bool leave)
    {
        var (vy, vf, vb) = (Vector256.Create((ushort)y), Vector256.Create(fg), Vector256.Create(bg));
        for (int i = 0; i <= d.Length - 32; i += 32)
        {
            var r = d.Slice(i, 32);
            var t = tops.Slice(i, 32);
            var on = Vector256.Narrow(Vector256.GreaterThanOrEqual(vy, Vector256.Create(t[..16])), Vector256.GreaterThanOrEqual(vy, Vector256.Create(t[16..])));
            Vector256.ConditionalSelect(on, vf, leave ? Vector256.Create((ReadOnlySpan<byte>)r) : vb).CopyTo(r);
        }
    }

    private static void Compare16(Span<byte> d, ReadOnlySpan<ushort> tops, int y, int fg, int bg, bool leave)
    {
        var (vy, vf, vb) = (Vector256.Create((ushort)y), Vector256.Create((ushort)fg), Vector256.Create((ushort)bg));
        for (int i = 0; i <= tops.Length - 16; i += 16)
        {
            var r = d.Slice(2 * i, 32);
            var on = Vector256.GreaterThanOrEqual(vy, Vector256.Create(tops.Slice(i, 16)));
            Vector256.ConditionalSelect(on, vf, leave ? Vector256.Create((ReadOnlySpan<byte>)r).AsUInt16() : vb).AsByte().CopyTo(r);
        }
    }

    private void Column(Frame o, int p, int x0, int y0, ReadOnlySpan<uint> hist, uint max, double maxLog)
    {
        int bpp = _size > 256 ? 2 : 1, maxValue = _size - 1 - _start[p], lo = _size - 1, hi = 0;
        if (_slide is 2 or 3)
        {
            _x = _slide == 2 ? _width - 1 : 0;
            for (int j = 0; j < Out.Height; j++)
            {
                var r = o.Row(p, j, Out.Width * bpp);
                if (_slide == 2) r[bpp..].CopyTo(r);
                else r[..^bpp].CopyTo(r[bpp..]);
            }
        }
        for (int i = 0; i < _size; i++)
        {
            uint n = hist[_size - i - 1];
            if (n != 0) (lo, hi) = (Math.Min(lo, i), Math.Max(hi, i));
            int v = _start[p] + (_log ? Round(maxValue * (Math.Log2(unchecked(n + 1)) / maxLog)) : Round(unchecked((uint)maxValue * n) / (float)max));
            Put(o, p, x0 + _x, y0 + i, v, false);
        }
        if (!_useEnvelope) return;
        for (int c = 0; c < (_dncomp >= 3 ? 3 : 1); c++)
        {
            Put(o, c, x0 + _x, y0 + lo, _envelope[c]);
            Put(o, c, x0 + _x, y0 + hi, _envelope[c]);
        }
    }

    public override void Dispose() => _out?.Dispose();
}

public sealed class TonemapFilter : VideoFilter
{
    private int _mode;
    private double _param, _desat;

    protected internal override void Init()
    {
        (_mode, _param, _desat) = (Options.I("tonemap"), Options.D("param"), Options.D("desat"));
        if (_mode == 2 && double.IsNaN(_param)) _param = 1.8f;
        else if (_mode == 4 && !double.IsNaN(_param)) _param = (1.0f - _param) / _param;
        else if (_mode == 6 && double.IsNaN(_param)) _param = 0.3f;
        if (double.IsNaN(_param)) _param = 1;
    }

    private static float Hable(float v)
    {
        const float a = 0.15f, b = 0.50f, c = 0.10f, d = 0.20f, e = 0.02f, f = 0.30f;
        return (v * (v * a + b * c) + d * e) / (v * (v * a + b) + d * f) - e / f;
    }

    private static (float A, float B) MobiusCoefficients(float j, double peak) =>
        ((float)(-j * j * (peak - 1.0f) / (j * j - 2.0f * j + peak)), (float)((j * j - 2.0f * j * peak + peak) / Math.Max(peak - 1.0f, 1e-6)));

    private static float Mobius(float v, float j, double peak)
    {
        if (v <= j) return v;
        var (a, b) = MobiusCoefficients(j, peak);
        return (b * b + 2.0f * b * j + j * j) / (b - a) * (v + a) / (v + b);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        if (f.ColorTransfer == 2) o.ColorTransfer = 8;
        double peak = Options.D("peak");
        if (peak == 0) peak = ColorScience.SignalPeak(f);
        var luma = f.ColorSpace == 2 ? null : DrawContext.LumaCoefficients(f.ColorSpace);
        if (_desat > 0 && luma is null) _desat = 0;
        var (cr, cg, cb) = luma ?? default;
        var d = In.Desc;
        int rp = d.Comp[0].Plane, gp = d.Comp[1].Plane, bp = d.Comp[2].Plane;
        for (int y = 0; y < f.Height; y++)
        {
            ReadOnlySpan<byte> ri = f.Row(rp, y, f.Width * 4), gi = f.Row(gp, y, f.Width * 4), bi = f.Row(bp, y, f.Width * 4);
            Span<byte> ro = o.Row(rp, y, f.Width * 4), go = o.Row(gp, y, f.Width * 4), bo = o.Row(bp, y, f.Width * 4);
            for (int x = _mode == 2 ? 0 : MapVectors(ri, gi, bi, ro, go, bo, cr, cg, cb, peak); x < f.Width; x++)
            {
                float r = Pix.F32(ri, x), g = Pix.F32(gi, x), b = Pix.F32(bi, x);
                if (_desat > 0)
                {
                    float l = (float)(cr * r + cg * g + cb * b), over = (float)(FMax(l - _desat, 1e-6) / FMax(l, 1e-6));
                    (r, g, b) = (r * (1 - over) + l * over, g * (1 - over) + l * over, b * (1 - over) + l * over);
                }
                float m = r > g ? r : g, sig = (float)FMax(m > b ? m : b, 1e-6), k = Map(sig, peak) / sig;
                Pix.F32(ro, x, r * k);
                Pix.F32(go, x, g * k);
                Pix.F32(bo, x, b * k);
            }
        }
        if (d.Has(PixFmtFlags.Alpha)) CopyPlane(o, 3, f, 3, f.Width * 4, f.Height);
        ColorScience.UpdateHdr(o, peak);
        Graph.Recycle(f);
        Send(0, o);
    }

    /// <summary>The loop over a row eight pixels at a time, with doubles where C has them; for all modes but gamma. Returns how far it got.</summary>
    private int MapVectors(ReadOnlySpan<byte> ri, ReadOnlySpan<byte> gi, ReadOnlySpan<byte> bi, Span<byte> ro, Span<byte> go, Span<byte> bo, double cr, double cg, double cb, double peak)
    {
        int mode = _mode, x = 0;
        bool desaturate = _desat > 0;
        float fparam = (float)_param, hable = mode == 5 ? Hable((float)peak) : 0, ma = 0, mb = 0, mc = 0;
        if (mode == 6)
        {
            (ma, mb) = MobiusCoefficients(fparam, peak);
            mc = (mb * mb + 2.0f * mb * fparam + fparam * fparam) / (mb - ma);
        }
        Vector256<double> vr = Vector256.Create(cr), vg = Vector256.Create(cg), vb = Vector256.Create(cb), tiny = Vector256.Create(1e-6), vdesat = Vector256.Create(_desat);
        Vector256<double> vparam = Vector256.Create(_param), vpeak = Vector256.Create(peak), white = Vector256.Create(peak + _param);
        Vector256<float> one = Vector256.Create(1f);
        for (; x <= ri.Length - 32; x += 32)
        {
            Vector256<float> r = Vector256.Create(ri.Slice(x, 32)).AsSingle(), g = Vector256.Create(gi.Slice(x, 32)).AsSingle(), b = Vector256.Create(bi.Slice(x, 32)).AsSingle();
            if (desaturate)
            {
                var l = Vector256.Narrow(vr * Vector256.WidenLower(r) + vg * Vector256.WidenLower(g) + vb * Vector256.WidenLower(b), vr * Vector256.WidenUpper(r) + vg * Vector256.WidenUpper(g) + vb * Vector256.WidenUpper(b));
                Vector256<double> l0 = Vector256.WidenLower(l), l1 = Vector256.WidenUpper(l);
                var over = Vector256.Narrow(Larger(l0 - vdesat, tiny) / Larger(l0, tiny), Larger(l1 - vdesat, tiny) / Larger(l1, tiny));
                Vector256<float> rest = one - over, grey = l * over;
                (r, g, b) = (r * rest + grey, g * rest + grey, b * rest + grey);
            }
            Vector256<float> sig = Vector256.ConditionalSelect(Vector256.GreaterThan(r, g), r, g), limit = Vector256.Create((float)1e-6), y;
            sig = Vector256.ConditionalSelect(Vector256.GreaterThan(sig, b), sig, b);
            sig = Vector256.ConditionalSelect(Vector256.GreaterThan(sig, limit), sig, limit);
            Vector256<double> s0 = default, s1 = default;
            if (mode is 1 or 3 or 4) (s0, s1) = (Vector256.WidenLower(sig), Vector256.WidenUpper(sig));
            switch (mode)
            {
                case 1:
                    y = Vector256.Narrow(s0 * vparam / vpeak, s1 * vparam / vpeak);
                    break;
                case 3:
                    y = Vector256.Narrow(s0 * vparam, s1 * vparam);
                    y = Vector256.ConditionalSelect(Vector256.GreaterThan(y, default), y, default);
                    y = Vector256.ConditionalSelect(Vector256.GreaterThan(y, one), one, y);
                    break;
                case 4:
                    y = Vector256.Narrow(s0 / (s0 + vparam) * white / vpeak, s1 / (s1 + vparam) * white / vpeak);
                    break;
                case 5:
                    Vector256<float> c = sig * 0.15f;
                    y = ((sig * (c + Vector256.Create(0.50f * 0.10f)) + Vector256.Create(0.20f * 0.02f)) / (sig * (c + Vector256.Create(0.50f)) + Vector256.Create(0.20f * 0.30f)) - Vector256.Create(0.02f / 0.30f)) / Vector256.Create(hable);
                    break;
                case 6:
                    y = Vector256.Create(mc) * (sig + Vector256.Create(ma)) / (sig + Vector256.Create(mb));
                    y = Vector256.ConditionalSelect(Vector256.LessThanOrEqual(sig, Vector256.Create(fparam)), sig, y);
                    break;
                default:
                    y = sig;
                    break;
            }
            y /= sig;
            (r * y).AsByte().CopyTo(ro.Slice(x, 32));
            (g * y).AsByte().CopyTo(go.Slice(x, 32));
            (b * y).AsByte().CopyTo(bo.Slice(x, 32));
        }
        return x / 4;

        static Vector256<double> Larger(Vector256<double> a, Vector256<double> b) => Vector256.ConditionalSelect(Vector256.GreaterThan(a, b), a, b);
    }

    /// <summary>FFMAX, which differs from Math.Max for NaN.</summary>
    private static double FMax(double a, double b) => a > b ? a : b;

    private float Map(float sig, double peak) => _mode switch
    {
        1 => (float)(sig * _param / peak),
        2 => (float)(sig > 0.05f ? Math.Pow(sig / peak, 1.0f / _param) : sig * Math.Pow(0.05f / peak, 1.0f / _param) / 0.05f),
        3 => Math.Min(Math.Max((float)(sig * _param), 0), 1.0f),
        5 => Hable(sig) / Hable((float)peak),
        4 => (float)(sig / (sig + _param) * (peak + _param) / peak),
        6 => Mobius(sig, (float)_param, peak),
        _ => sig,
    };
}

/// <summary>Reports the colour range and the alpha mode that the samples imply, in the log.</summary>
public sealed class ColorDetectFilter : VideoFilter
{
    private int _mode, _min, _max, _mpegRange, _offset, _alpha, _alphaPlane;
    private bool _full;

    protected internal override void QueryFormats() => SetFormats(Formats(PixFmtFlags.Planar, PixFmtFlags.Palette | PixFmtFlags.HwAccel | PixFmtFlags.Bitstream | PixFmtFlags.Float | PixFmtFlags.Bayer | PixFmtFlags.Xyz | PixFmtFlags.BigEndian));

    protected internal override void ConfigureInput(Link l)
    {
        _mode = Options.I("mode");
        int depth = Depth, range = (1 << depth) - 1, threshold = (int)MathF.Round(Options.F("threshold") * range), min = 16 << depth - 8, max = 235 << depth - 8;
        (_min, _max) = (Math.Clamp(min - threshold, 0, range), Math.Clamp(max + threshold, 0, range));
        (_mpegRange, _offset) = l.ColorRange == ColorRange.Jpeg ? (range, threshold) : (max - min, range * (min + threshold) + (1 << depth - 1));
        _full = l.Desc.Has(PixFmtFlags.Rgb);
        bool alpha = l.Desc.Has(PixFmtFlags.Alpha);
        _alphaPlane = l.Desc.Comp[^1].Plane;
        _alpha = alpha ? 0 : -1;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if ((_mode & 1) != 0 && !_full) _full = Depth > 8 ? OutOfRange<U16>(f) : OutOfRange<U8>(f);
        if ((_mode & 2) != 0 && _alpha is not (-1 or 3))
            for (int i = 0; i < (In.Desc.Has(PixFmtFlags.Rgb) ? 3 : 1) && _alpha != 3; i++) _alpha |= Depth > 8 ? Alpha<U16>(f, i) : Alpha<U8>(f, i);
        Send(0, f);
    }

    private bool OutOfRange<T>(Frame f) where T : struct, IPix
    {
        for (int y = 0; y < f.Height; y++)
        {
            ReadOnlySpan<byte> r = f.Row(0, y, f.Width * T.Size);
            bool c = false;
            int x = 0;
            if (T.Size == 1)
            {
                Vector256<byte> lo = Vector256.Create((byte)_min), hi = Vector256.Create((byte)_max), any = default;
                for (; x <= r.Length - 32; x += 32)
                {
                    var v = Vector256.Create(r.Slice(x, 32));
                    any |= v ^ Vector256.Min(Vector256.Max(v, lo), hi);
                }
                c = any != default;
            }
            else
            {
                Vector256<ushort> lo = Vector256.Create((ushort)_min), hi = Vector256.Create((ushort)_max), any = default;
                for (; x <= f.Width - 16; x += 16)
                {
                    var v = Vector256.Create(r.Slice(2 * x, 32)).AsUInt16();
                    any |= v ^ Vector256.Min(Vector256.Max(v, lo), hi);
                }
                c = any != default;
            }
            for (; x < f.Width; x++) c |= T.Get(r, x) < _min | T.Get(r, x) > _max;
            if (c) return true;
        }
        return false;
    }

    private int Alpha<T>(Frame f, int p) where T : struct, IPix
    {
        bool transparent = false, jpeg = In.ColorRange == ColorRange.Jpeg;
        long max = (1 << Depth) - 1;
        for (int y = 0; y < f.Height; y++)
        {
            ReadOnlySpan<byte> c = f.Row(p, y, f.Width * T.Size), a = f.Row(_alphaPlane, y, f.Width * T.Size);
            bool straight = false;
            int x = 0;
            if (Depth < 16)
            {
                Vector256<int> above = default, below = default, vmax = Vector256.Create((int)max), offset = Vector256.Create(_offset), range = Vector256.Create(_mpegRange);
                for (; x <= f.Width - 8; x += 8)
                {
                    Vector256<int> v = T.Load8(c, x), al = T.Load8(a, x);
                    above |= jpeg ? Vector256.GreaterThan(v, al + offset) : Vector256.GreaterThan(vmax * v - offset, range * al);
                    below |= al ^ vmax;
                }
                straight = above != default;
                transparent |= below != default;
            }
            for (; x < f.Width; x++)
            {
                long v = T.Get(c, x), al = T.Get(a, x);
                straight |= jpeg ? v > al + _offset : max * v - _offset > _mpegRange * al;
                transparent |= al != max;
            }
            if (straight) return 3;
        }
        return transparent ? 1 : 0;
    }

    public override void Dispose()
    {
        if (_mode == 0 || Options is null || !WantInfo) return;
        Info("Detected color properties:");
        if ((_mode & 1) != 0) Info("  Color range: " + (_full ? "JPEG / full range" : "undetermined"));
        if ((_mode & 2) != 0) Info("  Alpha mode: " + _alpha switch { -1 => "none", 3 => "straight", 1 => "undetermined", _ => "opaque" });
    }
}
