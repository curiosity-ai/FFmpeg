// Port of libavfilter/vf_eq.c (GPL-2.0-or-later).
using SharpFF.Util;
using System.Buffers.Binary;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.Filter;

public sealed class EqFilter : Filter
{
    private static readonly string[] s_vars = ["n", "r", "t"];
    private static readonly string[] s_names = ["contrast", "brightness", "saturation", "gamma", "gamma_r", "gamma_g", "gamma_b", "gamma_weight"];
    private struct Param
    {
        public double Contrast, Brightness, Gamma, GammaWeight;
        public byte[] Lut;
        public bool LutClean;
    }

    private readonly Expr[] _e = new Expr[8];
    private readonly double[] _v = new double[3];
    private readonly Param[] _p = new Param[3];
    private bool _perFrame;

    protected override bool GenericTimeline => true;
    protected override bool NeedsWritable => true;
    protected internal override void QueryFormats() => SetFormats(FormatLists.Of(Gray, Yuv410p, Yuv411p, Yuv420p, Yuva420p, Yuv422p, Yuva422p, Yuv444p, Yuva444p));

    protected internal override void Init()
    {
        for (int i = 0; i < 8; i++) _e[i] = Expr.Parse(Options.Str(s_names[i]), s_vars);
        for (int i = 0; i < 3; i++) _p[i].Lut = new byte[256];
        _perFrame = Options.Int("eval", 0, 1, ("init", 0), ("frame", 1)) == 1;
        if (!_perFrame) Evaluate();
    }

    protected internal override void ConfigureInput(Link l) => (_v[0], _v[1]) = (0, l.FrameRate.Num == 0 || l.FrameRate.Den == 0 ? double.NaN : l.FrameRate.ToDouble());

    private float Value(int i, float min, float max) => Clip((float)_e[i].Eval(_v), min, max);
    private static float Clip(float a, float min, float max) => a > min ? a < max ? a : max : min; // av_clipf: NaN gives the minimum

    private void Evaluate()
    {
        for (int i = 0; i < 4; i++) Evaluate(i);
    }

    /// <summary>Evaluates one of the first three options, or all that concern gamma.</summary>
    private void Evaluate(int i)
    {
        var (p, q, r) = (_p[0], _p[1], _p[2]);
        switch (i)
        {
            case 0: p.Contrast = Value(0, -1000, 1000); break;
            case 1: p.Brightness = Value(1, -1, 1); break;
            case 2: q.Contrast = r.Contrast = Value(2, 0, 3); break;
            default:
                float g = Value(3, 0.1f, 10), gr = Value(4, 0.1f, 10), gg = Value(5, 0.1f, 10), gb = Value(6, 0.1f, 10);
                p.GammaWeight = q.GammaWeight = r.GammaWeight = Value(7, 0, 1);
                (p.Gamma, q.Gamma, r.Gamma) = (g * gg, Math.Sqrt(gb / gg), Math.Sqrt(gr / gg));
                break;
        }
        Set(ref _p[0], p.Contrast, p.Brightness, p.Gamma, p.GammaWeight);
        Set(ref _p[1], q.Contrast, 0, q.Gamma, q.GammaWeight);
        Set(ref _p[2], r.Contrast, 0, r.Gamma, r.GammaWeight);
    }

    private static void Set(ref Param p, double contrast, double brightness, double gamma, double weight)
    {
        if (p.Contrast == contrast && p.Brightness == brightness && p.Gamma == gamma && p.GammaWeight == weight) return;
        (p.Contrast, p.Brightness, p.Gamma, p.GammaWeight, p.LutClean) = (contrast, brightness, gamma, weight, false);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _v[0] = In.FrameCount;
        _v[2] = f.Pts == FFConst.NoPts ? double.NaN : f.Pts * In.TimeBase.ToDouble();
        if (_perFrame) Evaluate();
        var d = In.Desc;
        for (int i = 0; i < Math.Min(3, d.Comp.Length); i++)
        {
            ref var p = ref _p[i];
            if (p.Contrast == 1 && p.Brightness == 0 && p.Gamma == 1) continue;
            int w = i == 0 ? In.Width : MathUtil.CeilRShift(In.Width, d.Log2ChromaW), h = i == 0 ? In.Height : MathUtil.CeilRShift(In.Height, d.Log2ChromaH);
            bool linear = p.Gamma == 1 && Math.Abs(p.Contrast) < 7.9;
            if (linear) Linear(f, i, w, h, p);
            else
            {
                if (!p.LutClean) CreateLut(ref p);
                for (int y = 0; y < h; y++) FilterUtil.Lookup(f.Row(i, y, w), p.Lut);
            }
        }
        Send(0, f);
    }

    private static void CreateLut(ref Param p)
    {
        double g = 1.0 / p.Gamma, lw = 1.0 - p.GammaWeight;
        for (int i = 0; i < 256; i++)
        {
            double v = p.Contrast * (i / 255.0 - 0.5) + 0.5 + p.Brightness;
            if (v <= 0) { p.Lut[i] = 0; continue; }
            v = v * lw + Math.Pow(v, g) * p.GammaWeight;
            p.Lut[i] = v >= 1 ? (byte)255 : (byte)(256.0 * v);
        }
        p.LutClean = true;
    }

    private static void Linear(Frame f, int plane, int w, int h, in Param p)
    {
        int contrast = (int)(p.Contrast * 256 * 16), brightness = (int)(100.0 * p.Brightness + 100.0) * 511 / 200 - 128 - contrast / 32;
        var (vc, vb) = (Vector256.Create((short)contrast), Vector256.Create((short)brightness));
        for (int y = 0; y < h; y++)
        {
            var r = f.Row(plane, y, w);
            int x = 0;
            if (Avx2.IsSupported)
                for (; x <= w - 32; x += 32)
                {
                    var (a, b) = Vector256.Widen(Vector256.Create(r.Slice(x, 32)));
                    var m = Avx2.MultiplyHigh((a << 4).AsInt16(), vc) + vb;
                    var n = Avx2.MultiplyHigh((b << 4).AsInt16(), vc) + vb;
                    Avx2.Permute4x64(Avx2.PackUnsignedSaturate(m, n).AsInt64(), 0xD8).AsByte().CopyTo(r[x..]);
                }
            for (; x < w; x++) r[x] = MathUtil.ClipUInt8((r[x] * contrast >> 12) + brightness);
        }
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        int i = Array.IndexOf(s_names, cmd);
        if (i < 0) return false;
        _e[i] = Expr.Parse(arg, s_vars);
        if (!_perFrame) Evaluate(Math.Min(i, 3));
        return true;
    }
}
