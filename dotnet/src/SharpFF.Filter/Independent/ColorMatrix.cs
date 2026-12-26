// The colormatrix and eq filters. Independent implementation (LGPL-2.1-or-later), not derived from the GPL files of FFmpeg.
// Sources: doc/filters.texi, ITU-R BT.601, BT.709 and BT.2020, SMPTE 240M, 47 CFR 73.682 (luma coefficients);
// precision, rounding, limits and the curve of eq were measured with the ffmpeg program.
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>Converts Y'CbCr samples from the matrix of one standard to that of another one.</summary>
internal sealed class ColorMatrixFilter : VideoFilter
{
    // Kr and Kb in the order of the options, and the value of each in a frame's ColorSpace
    private static readonly (double Kr, double Kb, int Space)[] s_standards = [(.2126, .0722, 1), (.30, .11, 4), (.299, .114, 5), (.212, .087, 7), (.2627, .0593, 9)];

    private int _source, _target, _current;
    private int _yu, _yv, _uu, _uv, _vu, _vv;
    private short[] _luma = [];
    private byte[] _y = [], _u = [], _v = [];

    protected internal override void Init()
    {
        (_source, _target, _current) = (Options.I("src"), Options.I("dst"), -1);
        if (_target < 0) throw Invalid("Unspecified destination color space");
        if (_source == _target) throw Invalid("Source and destination color space must not be identical");
    }

    protected internal override void ConfigureInput(Link l)
    {
        int cw = MathUtil.CeilRShift(l.Width, l.Desc.Log2ChromaW);
        _luma = new short[cw];
        if (l.PixelFormat == PixelFormat.Uyvy422) (_y, _u, _v) = (new byte[2 * cw], new byte[cw], new byte[cw]);
    }

    private static int Standard(int space) => space switch { 1 => 0, 4 => 1, 5 or 6 => 2, 7 => 3, 9 or 10 => 4, _ => -1 };

    /// <summary>M(target) * M(source)^-1 for luma and colour differences scaled to +-1/2, in 16.16.</summary>
    private void SetMatrix(int source)
    {
        _current = source;
        var (a, b) = (s_standards[source], s_standards[_target]);
        double kg = 1 - a.Kr - a.Kb;
        // R, G, B of a unit of Cb and of Cr
        var cb = (R: 0.0, G: -2 * a.Kb * (1 - a.Kb) / kg, B: 2 * (1 - a.Kb));
        var cr = (R: 2 * (1 - a.Kr), G: -2 * a.Kr * (1 - a.Kr) / kg, B: 0.0);
        (_yu, _uu, _vu) = Encode(cb);
        (_yv, _uv, _vv) = Encode(cr);

        (int, int, int) Encode((double R, double G, double B) c)
        {
            double y = b.Kr * c.R + (1 - b.Kr - b.Kb) * c.G + b.Kb * c.B;
            return (Fixed(y), Fixed((c.B - y) / (2 * (1 - b.Kb))), Fixed((c.R - y) / (2 * (1 - b.Kr))));
        }

        static int Fixed(double v) => (int)Math.Floor(v * 65536 + .5);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int source = _source;
        if (source < 0 && (source = Standard(f.ColorSpace)) < 0)
            throw Invalid("Input frame does not specify a supported colorspace, and none has been specified as source either");
        if (source == _target)
        {
            Send(0, f);
            return;
        }
        if (source != _current) SetMatrix(source);
        var o = NewLike(f);
        o.ColorSpace = s_standards[_target].Space;
        int w = In.Width, h = In.Height, cw = _luma.Length;
        if (In.PixelFormat == PixelFormat.Uyvy422)
            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<byte> s = f.Row(0, y, 4 * cw);
                for (int x = 0; x < cw; x++, s = s[4..]) (_u[x], _y[2 * x], _v[x], _y[2 * x + 1]) = (s[0], s[1], s[2], s[3]);
                Chroma(_u, _v, _u, _v);
                Luma(_y, _y, 1);
                var d = o.Row(0, y, 4 * cw);
                for (int x = 0; x < cw; x++, d = d[4..]) (d[0], d[1], d[2], d[3]) = (_u[x], _y[2 * x], _v[x], _y[2 * x + 1]);
            }
        else
        {
            var (sx, sy) = (In.Desc.Log2ChromaW, In.Desc.Log2ChromaH);
            for (int y = 0; y < h; y++)
            {
                if ((y & (1 << sy) - 1) == 0) Chroma(f.Row(1, y >> sy, cw), f.Row(2, y >> sy, cw), o.Row(1, y >> sy, cw), o.Row(2, y >> sy, cw));
                Luma(f.Row(0, y, w), o.Row(0, y, w), sx);
            }
        }
        Graph.Recycle(f);
        Send(0, o);
    }

    /// <summary>Converts a row of chroma and keeps what it adds to the luma samples there.</summary>
    private void Chroma(ReadOnlySpan<byte> su, ReadOnlySpan<byte> sv, Span<byte> du, Span<byte> dv)
    {
        const int half = 32768, bias = (128 << 16) + half;
        int x = 0, n = _luma.Length;
        var luma = _luma.AsSpan();
        if (Vector256.IsHardwareAccelerated)
        {
            var (yu, yv, uu, uv) = (Vector256.Create(_yu), Vector256.Create(_yv), Vector256.Create(_uu), Vector256.Create(_uv));
            var (vu, vv, c, r, b) = (Vector256.Create(_vu), Vector256.Create(_vv), Vector256.Create(128), Vector256.Create(half), Vector256.Create(bias));
            var (lo, hi) = (Vector256<int>.Zero, Vector256.Create(255));
            for (; x <= n - 8; x += 8)
            {
                var (u, v) = (U8.Load8(su, x) - c, U8.Load8(sv, x) - c);
                var l = u * yu + v * yv + r >> 16;
                Vector128.Narrow(l.GetLower(), l.GetUpper()).CopyTo(luma[x..]);
                U8.Store8(du, x, Vector256.Min(Vector256.Max(u * uu + v * uv + b >> 16, lo), hi));
                U8.Store8(dv, x, Vector256.Min(Vector256.Max(u * vu + v * vv + b >> 16, lo), hi));
            }
        }
        for (; x < n; x++)
        {
            int u = su[x] - 128, v = sv[x] - 128;
            luma[x] = (short)(u * _yu + v * _yv + half >> 16);
            du[x] = MathUtil.ClipUInt8(u * _uu + v * _uv + bias >> 16);
            dv[x] = MathUtil.ClipUInt8(u * _vu + v * _vv + bias >> 16);
        }
    }

    private void Luma(ReadOnlySpan<byte> s, Span<byte> d, int shift)
    {
        int x = 0;
        var luma = _luma.AsSpan();
        if (Vector256.IsHardwareAccelerated)
            for (; x <= d.Length - 16; x += 16)
            {
                Vector256<short> add;
                if (shift == 0) add = Vector256.Create(luma.Slice(x, 16));
                else
                {
                    var half = Vector128.Create(luma.Slice(x >> 1, 8));
                    var (low, high) = Vector128.Widen(half.AsUInt16());
                    add = Vector256.Create(low | low << 16, high | high << 16).AsInt16();
                }
                var y = Vector256.WidenLower(Vector128.Create(s.Slice(x, 16)).ToVector256()).AsInt16() + add;
                y = Vector256.Min(Vector256.Max(y, Vector256<short>.Zero), Vector256.Create((short)255));
                Vector128.Narrow(y.GetLower(), y.GetUpper()).AsByte().CopyTo(d[x..]);
            }
        for (; x < d.Length; x++) d[x] = MathUtil.ClipUInt8(s[x] + luma[x >> shift]);
    }
}

/// <summary>Contrast, brightness, saturation and gamma.</summary>
internal sealed class EqFilter : VideoFilter
{
    private static readonly string[] s_names = ["contrast", "brightness", "saturation", "gamma", "gamma_r", "gamma_g", "gamma_b", "gamma_weight"];
    private static readonly string[] s_vars = ["n", "r", "t"];

    private struct Curve
    {
        public float Contrast, Brightness, Gamma, Weight;
        public byte[] Table;
        public bool Stale;
        public readonly bool IsIdentity => Contrast == 1 && Brightness == 0 && Gamma == 1;
        public readonly bool IsLinear => Gamma == 1 && MathF.Abs(Contrast) < 7.9f;
    }

    private readonly Expr[] _expr = new Expr[8];
    private readonly double[] _vars = new double[3]; // all 0 until there is a frame
    private readonly Curve[] _curves = new Curve[3];
    private bool _perFrame;

    protected internal override void Init()
    {
        for (int i = 0; i < 8; i++) _expr[i] = Expr.Parse(Options.Str(s_names[i]), s_vars);
        for (int i = 0; i < 3; i++) _curves[i].Table = new byte[256];
        _perFrame = Options.I("eval") == 1;
        Evaluate();
    }

    protected internal override void ConfigureInput(Link l) => _vars[1] = l.FrameRate.Num == 0 || l.FrameRate.Den == 0 ? double.NaN : l.FrameRate.ToDouble();

    private float Value(int i, float min, float max)
    {
        float v = (float)_expr[i].Eval(_vars);
        return v > min ? Math.Min(v, max) : min;
    }

    private void Evaluate()
    {
        float contrast = Value(0, -1000, 1000), brightness = Value(1, -1, 1), saturation = Value(2, 0, 3), gamma = Value(3, .1f, 10);
        float r = Value(4, .1f, 10), g = Value(5, .1f, 10), b = Value(6, .1f, 10), weight = Value(7, 0, 1);
        Set(0, contrast, brightness, gamma * g);
        Set(1, saturation, 0, (float)Math.Sqrt(b / g));
        Set(2, saturation, 0, (float)Math.Sqrt(r / g));

        void Set(int i, float c, float add, float power)
        {
            ref var curve = ref _curves[i];
            (curve.Contrast, curve.Brightness, curve.Gamma, curve.Weight, curve.Stale) = (c, add, power, weight, true);
        }
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        int i = Array.IndexOf(s_names, cmd);
        if (i < 0) return false;
        _expr[i] = Expr.Parse(arg, s_vars); // the old expression stays if this throws
        if (!_perFrame) Evaluate();
        return true;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_perFrame)
        {
            (_vars[0], _vars[2]) = (In.FrameCount, Seconds(f.Pts, In.TimeBase));
            Evaluate();
        }
        var o = NewLike(f);
        for (int p = 0; p < f.PlaneCount; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            if (p == 3 || _curves[p].IsIdentity) CopyPlane(o, p, f, p, w, h);
            else if (_curves[p].IsLinear) Linear(_curves[p], f, o, p, w, h);
            else
            {
                if (_curves[p].Stale) Fill(ref _curves[p]);
                for (int y = 0; y < h; y++)
                {
                    var d = o.Row(p, y, w);
                    f.Row(p, y, w).CopyTo(d);
                    FilterUtil.Lookup(d, _curves[p].Table);
                }
            }
        }
        Graph.Recycle(f);
        Send(0, o);
    }

    /// <summary>The line around mid grey in fixed point: 12 bits for the slope, brightness in steps of 1/100.</summary>
    private static void Linear(in Curve c, Frame f, Frame o, int plane, int w, int h)
    {
        int slope = (int)(c.Contrast * 4096), steps = (int)(100.0 * c.Brightness + 100);
        int offset = 511 * steps / 200 - 128 - (int)(128 * c.Contrast);
        var (vs, vo) = (Vector256.Create((short)slope), Vector256.Create((short)offset));
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(plane, y, w);
            var d = o.Row(plane, y, w)[..s.Length];
            int x = 0;
            if (Avx2.IsSupported)
                for (; x <= s.Length - 32; x += 32)
                {
                    // unpacking and packing both work within the 128-bit lanes, so the order is right at the end
                    var v = Vector256.Create(s.Slice(x, 32));
                    var a = Avx2.UnpackLow(v, Vector256<byte>.Zero).AsInt16() << 4;
                    var b = Avx2.UnpackHigh(v, Vector256<byte>.Zero).AsInt16() << 4;
                    Avx2.PackUnsignedSaturate(Avx2.MultiplyHigh(a, vs) + vo, Avx2.MultiplyHigh(b, vs) + vo).CopyTo(d[x..]);
                }
            else if (Vector256.IsHardwareAccelerated)
                for (; x <= s.Length - 32; x += 32)
                {
                    var (a, b) = Vector256.Widen(Vector256.Create(s.Slice(x, 32)));
                    a = Clip(VectorMath.MultiplyHigh((a << 4).AsInt16(), vs) + vo);
                    b = Clip(VectorMath.MultiplyHigh((b << 4).AsInt16(), vs) + vo);
                    Vector256.Narrow(a, b).CopyTo(d[x..]);
                }
            for (; x < s.Length; x++) d[x] = MathUtil.ClipUInt8((s[x] * slope >> 12) + offset);
        }

        static Vector256<ushort> Clip(Vector256<short> v) => Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), Vector256.Create((short)255)).AsUInt16();
    }

    private static void Fill(ref Curve c)
    {
        c.Stale = false;
        double power = 1.0 / c.Gamma;
        for (int i = 0; i < 256; i++)
        {
            double v = c.Contrast * (i / 255.0 - .5) + .5 + c.Brightness;
            v = v <= 0 ? 0 : Math.Pow(v, power) * c.Weight + v * (1 - c.Weight);
            c.Table[i] = v >= 1 ? (byte)255 : (byte)(256 * v);
        }
    }
}
