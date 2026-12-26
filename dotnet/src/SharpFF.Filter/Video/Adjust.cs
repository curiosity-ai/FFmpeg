// Port of libavfilter/vf_hue.c and vf_lut.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    private static void RegisterAdjust()
    {
        Add("hue", "h s=1 H b=0", static () => new HueFilter());
        Add("lut", static () => new LutFilter(0));
        Add("lutyuv", static () => new LutFilter(1));
        Add("lutrgb", static () => new LutFilter(2));
    }
}

public sealed class HueFilter : Filter
{
    private static readonly string[] s_vars = ["n", "pts", "r", "t", "tb"];
    private readonly double[] _v = new double[5];
    private Expr? _deg, _rad;
    private Expr _sat = null!, _bri = null!;
    private float _lutBrightness;
    private byte[]? _lut;
    private ushort[]? _lut16;

    protected override bool GenericTimeline => true;
    protected override bool NeedsWritable => true;
    protected internal override void QueryFormats() => SetFormats(FormatLists.Of(Yuv444p, Yuv422p, Yuv420p, Yuv411p, Yuv410p, Yuv440p, Yuva444p, Yuva422p, Yuva420p,
        Yuv444p10le, Yuv422p10le, Yuv420p10le, Yuv440p10le, Yuva444p10le, Yuva422p10le, Yuva420p10le));

    protected internal override void Init()
    {
        if (Options.Has("h") && Options.Has("H")) throw SharpFFException.InvalidArgument("H and h options are incompatible and cannot be specified at the same time");
        _bri = Expr.Parse(Options.Str("b"), s_vars);
        _sat = Expr.Parse(Options.Str("s"), s_vars);
        if (Options.Has("h")) _deg = Expr.Parse(Options.Str("h"), s_vars);
        if (Options.Has("H")) _rad = Expr.Parse(Options.Str("H"), s_vars);
    }

    protected internal override void ConfigureInput(Link l)
    {
        _v[4] = l.TimeBase.ToDouble();
        _v[2] = l.FrameRate.Num == 0 || l.FrameRate.Den == 0 ? double.NaN : l.FrameRate.ToDouble();
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _v[0] = In.FrameCount;
        (_v[1], _v[3]) = f.Pts == FFConst.NoPts ? (double.NaN, double.NaN) : (f.Pts, f.Pts * In.TimeBase.ToDouble());
        float sat = (float)_sat.Eval(_v), bri = (float)_bri.Eval(_v), hue = 0;
        if (sat is < -10 or > 10) sat = Math.Clamp(CMath.ToInt(sat), -10, 10);
        if (bri < -10) bri = -10;
        if (bri > 10) bri = 10;
        if (_deg is not null) hue = (float)((float)_deg.Eval(_v) * Math.PI / 180);
        else if (_rad is not null) hue = (float)_rad.Eval(_v);
        int sin = CMath.ToInt(Math.Round(Math.Sin(hue) * (1 << 16) * sat)), cos = CMath.ToInt(Math.Round(Math.Cos(hue) * (1 << 16) * sat));
        var d = In.Desc;
        bool wide = d.Comp[0].Depth > 8;
        int w = MathUtil.CeilRShift(In.Width, d.Log2ChromaW), h = MathUtil.CeilRShift(In.Height, d.Log2ChromaH);
        for (int y = 0; y < h; y++)
            if (wide) Rotate10(f.Row(1, y, 2 * w), f.Row(2, y, 2 * w), cos, sin);
            else Rotate8(f.Row(1, y, w), f.Row(2, y, w), cos, sin);
        if (bri != 0) Luma(f, bri, wide);
        Send(0, f);
    }

    private void Luma(Frame f, float b, bool wide)
    {
        if (b != _lutBrightness)
        {
            _lutBrightness = b;
            if (wide)
            {
                _lut16 ??= new ushort[65536];
                for (int i = 0; i < 65536; i++) _lut16[i] = (ushort)Math.Clamp(CMath.ToInt(i + b * 102.4), 0, 1023);
            }
            else
            {
                _lut ??= new byte[256];
                for (int i = 0; i < 256; i++) _lut[i] = MathUtil.ClipUInt8(CMath.ToInt(i + b * 25.5));
            }
        }
        for (int y = 0; y < f.Height; y++)
            if (wide) FilterUtil.Lookup16(f.Row(0, y, 2 * f.Width), _lut16!);
            else FilterUtil.Lookup(f.Row(0, y, f.Width), _lut!);
    }

    private static void Rotate8(Span<byte> pu, Span<byte> pv, int c, int s)
    {
        const int round = (1 << 15) + (128 << 16);
        int x = 0, bias = round - 128 * c + 128 * s, biasV = round - 128 * s - 128 * c;
        if (Vector256.IsHardwareAccelerated)
        {
            var (vc, vs, bu, bv) = (Vector256.Create(c), Vector256.Create(s), Vector256.Create(bias), Vector256.Create(biasV));
            for (; x <= pu.Length - 16; x += 16)
            {
                var u = Vector256.WidenLower(Vector128.Create(pu.Slice(x, 16)).ToVector256());
                var v = Vector256.WidenLower(Vector128.Create(pv.Slice(x, 16)).ToVector256());
                var (u0, u1) = Vector256.Widen(u.AsInt16());
                var (v0, v1) = Vector256.Widen(v.AsInt16());
                var a = Vector256.NarrowWithSaturation((u0 * vc - v0 * vs + bu) >> 16, (u1 * vc - v1 * vs + bu) >> 16);
                var b = Vector256.NarrowWithSaturation((u0 * vs + v0 * vc + bv) >> 16, (u1 * vs + v1 * vc + bv) >> 16);
                Clip(a).CopyTo(pu[x..]);
                Clip(b).CopyTo(pv[x..]);
            }
        }
        for (; x < pu.Length; x++)
        {
            int u = pu[x], v = pv[x];
            pu[x] = MathUtil.ClipUInt8((c * u - s * v + bias) >> 16);
            pv[x] = MathUtil.ClipUInt8((s * u + c * v + biasV) >> 16);
        }
    }

    private static Vector128<byte> Clip(Vector256<short> a)
    {
        var t = Vector256.Min(Vector256.Max(a, Vector256<short>.Zero), Vector256.Create((short)255)).AsUInt16();
        return Vector128.Narrow(t.GetLower(), t.GetUpper());
    }

    private static void Rotate10(Span<byte> pu, Span<byte> pv, int c, int s)
    {
        const int round = (1 << 15) + (512 << 16);
        int x = 0, bias = round - 512 * c + 512 * s, biasV = round - 512 * s - 512 * c;
        if (Vector256.IsHardwareAccelerated)
        {
            var (vc, vs, bu, bv, max) = (Vector256.Create(c), Vector256.Create(s), Vector256.Create(bias), Vector256.Create(biasV), Vector256.Create((ushort)1023));
            for (; x <= pu.Length - 32; x += 32)
            {
                var u = Vector256.Min(Vector256.Create(pu.Slice(x, 32)).AsUInt16(), max).AsInt16();
                var v = Vector256.Min(Vector256.Create(pv.Slice(x, 32)).AsUInt16(), max).AsInt16();
                var (u0, u1) = Vector256.Widen(u);
                var (v0, v1) = Vector256.Widen(v);
                var a = Vector256.NarrowWithSaturation((u0 * vc - v0 * vs + bu) >> 16, (u1 * vc - v1 * vs + bu) >> 16);
                var b = Vector256.NarrowWithSaturation((u0 * vs + v0 * vc + bv) >> 16, (u1 * vs + v1 * vc + bv) >> 16);
                Vector256.Min(Vector256.Max(a, Vector256<short>.Zero), max.AsInt16()).AsByte().CopyTo(pu[x..]);
                Vector256.Min(Vector256.Max(b, Vector256<short>.Zero), max.AsInt16()).AsByte().CopyTo(pv[x..]);
            }
        }
        for (; x < pu.Length; x += 2)
        {
            int u = Math.Min((int)BinaryPrimitives.ReadUInt16LittleEndian(pu[x..]), 1023), v = Math.Min((int)BinaryPrimitives.ReadUInt16LittleEndian(pv[x..]), 1023);
            BinaryPrimitives.WriteUInt16LittleEndian(pu[x..], (ushort)Math.Clamp((c * u - s * v + bias) >> 16, 0, 1023));
            BinaryPrimitives.WriteUInt16LittleEndian(pv[x..], (ushort)Math.Clamp((s * u + c * v + biasV) >> 16, 0, 1023));
        }
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        if (cmd is not ("h" or "H" or "s" or "b")) return false;
        var e = Expr.Parse(arg, s_vars);
        switch (cmd)
        {
            case "h": (_deg, _rad) = (e, null); break;
            case "H": (_deg, _rad) = (null, e); break;
            case "s": _sat = e; break;
            default: _bri = e; break;
        }
        return true;
    }
}

/// <summary>lut (kind 0), lutyuv (1) and lutrgb (2).</summary>
public sealed class LutFilter(int kind) : Filter
{
    private static readonly PixelFormat[] s_yuv =
    [
        Yuv444p, Yuv422p, Yuv420p, Yuv411p, Yuv410p, Yuv440p, Yuva420p, Yuva422p, Yuva444p, Yuvj444p, Yuvj422p, Yuvj420p, Yuvj440p, Yuv444p9le, Yuv422p9le, Yuv420p9le,
        Yuv444p10le, Yuv422p10le, Yuv420p10le, Yuv440p10le, Yuv444p12le, Yuv422p12le, Yuv420p12le, Yuv440p12le, Yuv444p14le, Yuv422p14le, Yuv420p14le,
        Yuv444p16le, Yuv422p16le, Yuv420p16le, Yuva444p16le, Yuva422p16le, Yuva420p16le,
    ];
    private static readonly PixelFormat[] s_rgb =
    [
        Argb, Rgba, Abgr, Bgra, Rgb24, Bgr24, Rgb48le, Rgba64le, Gbrp, Gbrap, Gbrp9le, Gbrp10le, Gbrap10le, Gbrp12le, Gbrp14le, Gbrp16le, Gbrap12le, Gbrap16le,
    ];
    private static readonly PixelFormat[] s_all = [.. s_rgb, .. s_yuv, Gray, Gray9le, Gray10le, Gray12le, Gray14le, Gray16le];
    private static readonly string[] s_vars = ["w", "h", "val", "maxval", "minval", "negval", "clipval"];
    private static readonly string[] s_names = ["c0", "c1", "c2", "c3"];
    private readonly double[] _v = new double[7];
    private readonly byte[][] _lut = new byte[4][];
    private readonly ushort[][] _lut16 = new ushort[4][];

    protected override bool GenericTimeline => true;
    protected override bool NeedsWritable => true;
    protected internal override void QueryFormats() => SetFormats(FormatLists.Of(kind == 2 ? s_rgb : kind == 1 ? s_yuv : s_all));

    private double Gamma(double gamma) => Math.Pow((_v[6] - _v[4]) / (_v[3] - _v[4]), gamma) * (_v[3] - _v[4]) + _v[4];
    private double Gamma709(double gamma)
    {
        double level = (_v[6] - _v[4]) / (_v[3] - _v[4]);
        level = level < 0.018 ? 4.5 * level : 1.099 * Math.Pow(level, 1.0 / gamma) - 0.099;
        return level * (_v[3] - _v[4]) + _v[4];
    }

    protected internal override void ConfigureInput(Link l)
    {
        var d = l.Desc;
        int depth = d.Comp[0].Depth;
        bool studio = !d.Has(PixFmtFlags.Rgb) && d.Comp.Length >= 3 && !FormatLists.IsForcedFullRange(l.PixelFormat), wide = depth > 8;
        int alphaMax = studio ? (1 << depth) - 1 : l.PixelFormat is Rgb48le or Rgba64le ? 65535 : 255 << (depth - 8);
        (_v[0], _v[1]) = (l.Width, l.Height);
        for (int c = 0; c < d.Comp.Length; c++)
        {
            int min = studio && c < 3 ? 16 << (depth - 8) : 0, max = studio && c < 3 ? (c == 0 ? 235 : 240) << (depth - 8) : alphaMax;
            (_v[3], _v[4]) = (max, min);
            var e = Expr.Parse(Options.Str(s_names[c]), s_vars, [("clip", x => Math.Clamp(CMath.ToInt(x), min, max)), ("gammaval", Gamma), ("gammaval709", Gamma709)]);
            if (wide) _lut16[c] ??= new ushort[65536];
            else _lut[c] ??= new byte[256];
            for (int i = 0; i < (wide ? 65536 : 256); i++)
            {
                (_v[2], _v[6], _v[5]) = (i, Math.Clamp(i, min, max), Math.Clamp(min + max - i, min, max));
                double r = e.Eval(_v);
                if (double.IsNaN(r)) throw SharpFFException.InvalidArgument($"{Name}: Error when evaluating the expression for the value {i} for component {c}");
                int q = Math.Clamp(CMath.ToInt(r), 0, alphaMax);
                if (wide) _lut16[c][i] = (ushort)q;
                else _lut[c][i] = (byte)q;
            }
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var d = In.Desc;
        bool wide = d.Comp[0].Depth > 8, planar = d.Has(PixFmtFlags.Planar) || d.Comp.Length == 1;
        if (planar)
            for (int c = 0; c < d.Comp.Length; c++)
            {
                bool chroma = c is 1 or 2;
                int w = chroma ? MathUtil.CeilRShift(f.Width, d.Log2ChromaW) : f.Width, h = chroma ? MathUtil.CeilRShift(f.Height, d.Log2ChromaH) : f.Height;
                for (int y = 0; y < h; y++)
                    if (wide) FilterUtil.Lookup16(f.Row(d.Comp[c].Plane, y, 2 * w), _lut16[c]);
                    else FilterUtil.Lookup(f.Row(d.Comp[c].Plane, y, w), _lut[c]);
            }
        else Packed(f, d, wide);
        VideoFilter.DropColorSideData(f);
        Send(0, f);
    }

    private void Packed(Frame f, PixFmtDescriptor d, bool wide)
    {
        int step = d.Comp[0].Step, n = d.Comp.Length;
        if (wide)
        {
            for (int y = 0; y < f.Height; y++)
            {
                var r = f.Row(0, y, f.Width * step);
                for (int c = 0; c < n; c++)
                {
                    var t = _lut16[c].AsSpan(0, 65536);
                    for (int x = d.Comp[c].Offset; x < r.Length - 1; x += step) BinaryPrimitives.WriteUInt16LittleEndian(r[x..], t[BinaryPrimitives.ReadUInt16LittleEndian(r[x..])]);
                }
            }
            return;
        }
        // tables in memory order
        Span<int> order = stackalloc int[4];
        for (int c = 0; c < n; c++) order[d.Comp[c].Offset] = c;
        ReadOnlySpan<byte> t0 = _lut[order[0]].AsSpan(0, 256), t1 = _lut[order[1]].AsSpan(0, 256), t2 = _lut[order[2]].AsSpan(0, 256), t3 = n > 3 ? _lut[order[3]].AsSpan(0, 256) : default;
        for (int y = 0; y < f.Height; y++)
        {
            var r = f.Row(0, y, f.Width * step);
            if (t3.Length == 0)
                for (; r.Length >= 3; r = r[3..]) (r[2], r[1], r[0]) = (t2[r[2]], t1[r[1]], t0[r[0]]);
            else
                for (; r.Length >= 4; r = r[4..])
                {
                    uint v = BinaryPrimitives.ReadUInt32LittleEndian(r);
                    BinaryPrimitives.WriteUInt32LittleEndian(r, t0[(byte)v] | (uint)t1[(byte)(v >> 8)] << 8 | (uint)t2[(byte)(v >> 16)] << 16 | (uint)t3[(int)(v >> 24)] << 24);
                }
        }
    }

    protected override void OnOptionsChanged() => ConfigureInput(In);
}
