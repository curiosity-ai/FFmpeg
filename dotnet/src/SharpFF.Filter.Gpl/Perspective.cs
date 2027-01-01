// Port of libavfilter/vf_perspective.c (GPL-2.0-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class PerspectiveFilter : VideoFilter
{
    protected override bool NeedsTopDown => true;

    private static readonly string[] s_names = ["W", "H", "in", "on"], s_options = ["x0", "y0", "x1", "y1", "x2", "y2", "x3", "y3"];
    private readonly Expr[] _exprs = new Expr[8];
    private readonly double[] _values = new double[4];
    private readonly int[] _coeff = new int[4 * 256];
    private (int U, int V)[] _map = [];

    protected internal override void Init()
    {
        for (int i = 0; i < 8; i++) _exprs[i] = Expr.Parse(Options.Str(s_options[i]), s_names);
        Span<double> t = stackalloc double[4];
        for (int i = 0; i < 256; i++)
        {
            double sum = 0;
            for (int j = 0; j < 4; j++) sum += t[j] = Coefficient(j - i / 256.0 - 1);
            for (int j = 0; j < 4; j++) _coeff[4 * i + j] = Round(2048 * t[j] / sum);
        }
    }

    private static double Coefficient(double d)
    {
        const double a = -0.60;
        d = Math.Abs(d);
        return d < 1.0 ? 1.0 - (a + 3.0) * d * d + (a + 2.0) * d * d * d : d < 2.0 ? -4.0 * a + 8.0 * a * d - 5.0 * a * d * d + a * d * d * d : 0.0;
    }

    protected internal override void ConfigureInput(Link l)
    {
        _map = new (int, int)[l.Width * l.Height];
        if (Options.I("eval") == 0) Compute(1, 1);
    }

    /// <summary>lrint, then the low 32 bits.</summary>
    private static int Low(double v) => Math.Abs(v) < 9.2e18 ? (int)(long)Math.Round(v) : 0;

    private void Compute(long n, long on)
    {
        int w = In.Width, h = In.Height;
        (_values[0], _values[1], _values[2], _values[3]) = (w, h, n, on);
        Span<double> r = stackalloc double[8];
        for (int i = 0; i < 8; i++)
        {
            _exprs[i].Reset();
            r[i] = _exprs[i].Eval(_values);
        }
        double x0, x1, x2, x3, x4, x5, x6, x7, x8;
        if (Options.I("sense") == 0)
        {
            x6 = ((r[0] - r[2] - r[4] + r[6]) * (r[5] - r[7]) - (r[1] - r[3] - r[5] + r[7]) * (r[4] - r[6])) * h;
            x7 = ((r[1] - r[3] - r[5] + r[7]) * (r[2] - r[6]) - (r[0] - r[2] - r[4] + r[6]) * (r[3] - r[7])) * w;
            double q = (r[2] - r[6]) * (r[5] - r[7]) - (r[4] - r[6]) * (r[3] - r[7]);
            x0 = q * (r[2] - r[0]) * h + x6 * r[2];
            x1 = q * (r[4] - r[0]) * w + x7 * r[4];
            x2 = q * r[0] * w * h;
            x3 = q * (r[3] - r[1]) * h + x6 * r[3];
            x4 = q * (r[5] - r[1]) * w + x7 * r[5];
            x5 = q * r[1] * w * h;
            x8 = q * w * h;
        }
        else
        {
            double t0 = r[0] * (r[7] - r[3]) + r[2] * (r[1] - r[7]) + r[6] * (r[3] - r[1]);
            double t1 = r[2] * (r[5] - r[7]) + r[4] * (r[7] - r[3]) + r[6] * (r[3] - r[5]);
            double t2 = r[0] * (r[7] - r[5]) + r[4] * (r[1] - r[7]) + r[6] * (r[5] - r[1]);
            double t3 = r[0] * (r[3] - r[5]) + r[2] * (r[5] - r[1]) + r[4] * (r[1] - r[3]);
            x0 = t0 * t1 * w * (r[5] - r[1]);
            x1 = t0 * t1 * w * (r[0] - r[4]);
            x2 = t0 * t1 * w * (r[1] * r[4] - r[0] * r[5]);
            x3 = t1 * t2 * h * (r[3] - r[1]);
            x4 = t1 * t2 * h * (r[0] - r[2]);
            x5 = t1 * t2 * h * (r[1] * r[2] - r[0] * r[3]);
            x6 = t1 * t2 * (r[3] - r[1]) + t0 * t3 * (r[5] - r[7]);
            x7 = t1 * t2 * (r[0] - r[2]) + t0 * t3 * (r[6] - r[4]);
            x8 = t1 * t2 * (r[1] * r[2] - r[0] * r[3]) + t0 * t3 * (r[4] * r[7] - r[5] * r[6]);
        }
        for (int y = 0; y < h; y++)
        {
            var m = _map.AsSpan(y * w, w);
            int x = 0;
            if (Avx.IsSupported)
            {
                // the operations of the scalar line in the same order
                Vector256<double> yu = Vector256.Create(x1 * y), yv = Vector256.Create(x4 * y), yw = Vector256.Create(x7 * y), scale = Vector256.Create(256.0), limit = Vector256.Create(2147483000.0);
                for (; x <= m.Length - 4; x += 4)
                {
                    var vx = Vector256.Create((double)x) + Vector256.Create(0.0, 1, 2, 3);
                    var under = Vector256.Create(x6) * vx + yw + Vector256.Create(x8);
                    var u = scale * (Vector256.Create(x0) * vx + yu + Vector256.Create(x2)) / under;
                    var v = scale * (Vector256.Create(x3) * vx + yv + Vector256.Create(x5)) / under;
                    if (!Vector256.LessThanAll(Vector256.Max(Vector256.Abs(u), Vector256.Abs(v)), limit)) break; // the rest needs 64-bit integers
                    Vector128<int> iu = Avx.ConvertToVector128Int32(u), iv = Avx.ConvertToVector128Int32(v);
                    var to = m.Slice(x, 4);
                    to[0] = (iu[0], iv[0]);
                    to[1] = (iu[1], iv[1]);
                    to[2] = (iu[2], iv[2]);
                    to[3] = (iu[3], iv[3]);
                }
            }
            for (; x < m.Length; x++) m[x] = (Low(256 * (x0 * x + x1 * y + x2) / (x6 * x + x7 * y + x8)), Low(256 * (x3 * x + x4 * y + x5) / (x6 * x + x7 * y + x8)));
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (Options.I("eval") == 1) Compute(In.FrameCount + 1, Out.FrameCount + 1);
        var o = NewLike(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
            if (Options.I("interpolation") == 0) Linear(f, o, p, PlaneW(p), PlaneH(p));
            else Cubic(f, o, p, PlaneW(p), PlaneH(p));
        Send(0, o);
        Graph.Recycle(f);
    }

    private void Linear(Frame f, Frame o, int p, int w, int h)
    {
        int hsub = p is 1 or 2 ? In.Desc.Log2ChromaW : 0, vsub = p is 1 or 2 ? In.Desc.Log2ChromaH : 0, stride = f.Stride(p);
        ReadOnlySpan<byte> src = f.Data(p);
        for (int y = 0; y < h; y++)
        {
            var d = o.Row(p, y, w);
            ReadOnlySpan<(int U, int V)> map = _map.AsSpan((y << vsub) * In.Width, In.Width);
            for (int x = 0; x < d.Length; x++)
            {
                var (u, v) = map[x << hsub];
                u >>= hsub;
                v >>= vsub;
                int su = u & 255, sv = v & 255, iu = 256 - su, iv = 256 - sv, sum;
                u >>= 8;
                v >>= 8;
                if ((uint)u < (uint)(w - 1))
                {
                    if ((uint)v < (uint)(h - 1))
                    {
                        ReadOnlySpan<byte> a = src.Slice(u + v * stride, 2), b = src.Slice(u + v * stride + stride, 2);
                        sum = iv * (iu * a[0] + su * a[1]) + sv * (iu * b[0] + su * b[1]);
                        sum = (sum + (1 << 15)) >> 16;
                    }
                    else
                    {
                        var a = src.Slice(u + (v < 0 ? 0 : h - 1) * stride, 2);
                        sum = (iu * a[0] + su * a[1] + 128) >> 8;
                    }
                }
                else
                {
                    u = u < 0 ? 0 : w - 1;
                    if ((uint)v < (uint)(h - 1)) sum = (iv * src[u + v * stride] + sv * src[u + v * stride + stride] + 128) >> 8;
                    else sum = src[u + (v < 0 ? 0 : h - 1) * stride];
                }
                d[x] = (byte)Math.Clamp(sum, 0, 255);
            }
        }
    }

    private void Cubic(Frame f, Frame o, int p, int w, int h)
    {
        int hsub = p is 1 or 2 ? In.Desc.Log2ChromaW : 0, vsub = p is 1 or 2 ? In.Desc.Log2ChromaH : 0, stride = f.Stride(p);
        ReadOnlySpan<byte> src = f.Data(p);
        ReadOnlySpan<int> coeff = _coeff;
        for (int y = 0; y < h; y++)
        {
            var d = o.Row(p, y, w);
            ReadOnlySpan<(int U, int V)> map = _map.AsSpan((y << vsub) * In.Width, In.Width);
            for (int x = 0; x < d.Length; x++)
            {
                var (u, v) = map[x << hsub];
                u >>= hsub;
                v >>= vsub;
                ReadOnlySpan<int> cu = coeff.Slice((u & 255) * 4, 4), cv = coeff.Slice((v & 255) * 4, 4);
                u >>= 8;
                v >>= 8;
                int sum = 0;
                if (u > 0 && v > 0 && u < w - 2 && v < h - 2)
                {
                    int at = u - 1 + (v - 1) * stride;
                    ReadOnlySpan<byte> a = src.Slice(at, 4), b = src.Slice(at + stride, 4), c = src.Slice(at + 2 * stride, 4), e = src.Slice(at + 3 * stride, 4);
                    sum = cv[0] * (cu[0] * a[0] + cu[1] * a[1] + cu[2] * a[2] + cu[3] * a[3]) + cv[1] * (cu[0] * b[0] + cu[1] * b[1] + cu[2] * b[2] + cu[3] * b[3])
                        + cv[2] * (cu[0] * c[0] + cu[1] * c[1] + cu[2] * c[2] + cu[3] * c[3]) + cv[3] * (cu[0] * e[0] + cu[1] * e[1] + cu[2] * e[2] + cu[3] * e[3]);
                }
                else
                    for (int dy = 0; dy < 4; dy++)
                    {
                        int row = Math.Clamp(v + dy - 1, 0, h - 1) * stride;
                        for (int dx = 0; dx < 4; dx++) sum += cu[dx] * cv[dy] * src[Math.Clamp(u + dx - 1, 0, w - 1) + row];
                    }
                d[x] = (byte)Math.Clamp((sum + (1 << 21)) >> 22, 0, 255);
            }
        }
    }
}
