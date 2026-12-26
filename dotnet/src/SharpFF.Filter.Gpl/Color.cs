// Port of libavfilter/vf_colormatrix.c and vf_histeq.c (GPL-2.0-or-later).
using SharpFF.Util;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Filter;

public sealed class ColorMatrixFilter : VideoFilter
{
    private readonly int[] _k = new int[6 * 5];
    private int[] _uv = [];
    private static readonly double[] s_luma = [0.7152, 0.0722, 0.2126, 0.5900, 0.1100, 0.3000, 0.5870, 0.1140, 0.2990, 0.7010, 0.0870, 0.2120, 0.6780, 0.0593, 0.2627];

    protected internal override void Init()
    {
        int src = Options.I("src"), dst = Options.I("dst");
        if (dst < 0) throw Invalid("Unspecified destination color space");
        if (src == dst) throw Invalid("Source and destination color space must not be identical");
        for (int s = 0; s < 5; s++)
        {
            var r = Inverse(Forward(s));
            var y = Forward(dst);
            for (int i = 0; i < 3; i++)
                for (int j = 1; j < 3; j++)
                {
                    double c = y[i, 0] * r[0, j] + y[i, 1] * r[1, j] + y[i, 2] * r[2, j];
                    _k[6 * s + 2 * i + j - 1] = c < 0 ? (int)(c * 65536.0 - 0.5 + 2.2204460492503131e-16) : (int)(c * 65536.0 + 0.5);
                }
        }
    }

    private static double[,] Forward(int i)
    {
        double g = s_luma[3 * i], b = s_luma[3 * i + 1], r = s_luma[3 * i + 2], bs = 0.5 / (b - 1.0), rs = 0.5 / (r - 1.0);
        return new[,] { { g, b, r }, { bs * g, 0.5, bs * r }, { rs * g, rs * b, 0.5 } };
    }

    private static double[,] Inverse(double[,] m)
    {
        double a = m[0, 0], b = m[0, 1], c = m[0, 2], d = m[1, 0], e = m[1, 1], f = m[1, 2], g = m[2, 0], h = m[2, 1], i = m[2, 2];
        double det = 1.0 / (a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g));
        return new[,]
        {
            { det * (e * i - f * h), det * (c * h - b * i), det * (b * f - c * e) },
            { det * (f * g - d * i), det * (a * i - c * g), det * (c * d - a * f) },
            { det * (d * h - e * g), det * (b * g - a * h), det * (a * e - b * d) },
        };
    }

    protected internal override void ConfigureInput(Link l) => _uv = new int[l.Width + 8];

    protected override void OnFrame(int pad, Frame f)
    {
        int src = Options.I("src");
        if (src < 0)
            src = f.ColorSpace switch
            {
                1 => 0, 4 => 1, 7 => 3, 5 or 6 => 2, 9 or 10 => 4, _ => throw Invalid("Input frame does not specify a supported colorspace, and none has been specified as source either"),
            };
        MakeWritable(f);
        f.ColorSpace = Options.I("dst") switch { 0 => 1, 1 => 4, 3 => 7, 2 => 5, _ => 9 };
        int c2 = _k[6 * src], c3 = _k[6 * src + 1], c4 = _k[6 * src + 2], c5 = _k[6 * src + 3], c6 = _k[6 * src + 4], c7 = _k[6 * src + 5], w = f.Width;
        static int Clip(int v) => Math.Clamp(v >> 16, 0, 255);
        if (In.PixelFormat == PixelFormat.Uyvy422)
        {
            for (int y = 0; y < f.Height; y++)
                for (var r = f.Row(0, y, (w + 1 & ~1) * 2); r.Length >= 4; r = r[4..])
                {
                    int u = r[0] - 128, v = r[2] - 128, uv = c2 * u + c3 * v + 1081344;
                    (r[0], r[2]) = ((byte)Clip(c4 * u + c5 * v + 8421376), (byte)Clip(c6 * u + c7 * v + 8421376));
                    (r[1], r[3]) = ((byte)Clip(65536 * (r[1] - 16) + uv), (byte)Clip(65536 * (r[3] - 16) + uv));
                }
            Send(0, f);
            return;
        }
        int sx = In.Desc.Log2ChromaW, sy = In.Desc.Log2ChromaH, cw = PlaneW(1);
        var line = _uv.AsSpan();
        Vector256<int> bias = Vector256.Create(1081344), cbias = Vector256.Create(8421376), mid = Vector256.Create(128);
        for (int cy = 0; cy < PlaneH(1); cy++)
        {
            Span<byte> ru = f.Row(1, cy, cw), rv = f.Row(2, cy, cw);
            int x = 0;
            for (; x <= cw - 8; x += 8)
            {
                Vector256<int> u = U8.Load8(ru, x) - mid, v = U8.Load8(rv, x) - mid, uv = u * c2 + v * c3 + bias;
                if (sx == 0) uv.CopyTo(line[x..]);
                else
                {
                    Vector256.Shuffle(uv, Vector256.Create(0, 0, 1, 1, 2, 2, 3, 3)).CopyTo(line[(2 * x)..]);
                    if (2 * x + 16 <= line.Length) Vector256.Shuffle(uv, Vector256.Create(4, 4, 5, 5, 6, 6, 7, 7)).CopyTo(line[(2 * x + 8)..]);
                }
                U8.Store8(ru, x, Clamp(u * c4 + v * c5 + cbias));
                U8.Store8(rv, x, Clamp(u * c6 + v * c7 + cbias));
            }
            for (; x < cw; x++)
            {
                int u = ru[x] - 128, v = rv[x] - 128, uv = c2 * u + c3 * v + 1081344;
                line[x << sx] = uv;
                if (sx != 0) line[2 * x + 1] = uv;
                (ru[x], rv[x]) = ((byte)Clip(c4 * u + c5 * v + 8421376), (byte)Clip(c6 * u + c7 * v + 8421376));
            }
            for (int y = cy << sy; y < Math.Min(cy + 1 << sy, f.Height); y++)
            {
                var r = f.Row(0, y, w);
                for (x = 0; x <= w - 8; x += 8) U8.Store8(r, x, Clamp((U8.Load8(r, x) - Vector256.Create(16) << 16) + Vector256.Create<int>(line.Slice(x, 8))));
                for (; x < w; x++) r[x] = (byte)Clip(65536 * (r[x] - 16) + line[x]);
            }
        }
        Send(0, f);

        static Vector256<int> Clamp(Vector256<int> v) => Vector256.Min(Vector256.Max(v >> 16, Vector256<int>.Zero), Vector256.Create(255));
    }
}

public sealed class HistEqFilter : VideoFilter
{
    private readonly int[] _map = new int[4], _lut = new int[257], _histogram = new int[256];
    private byte[] _luma = [];

    protected internal override void ConfigureInput(Link l)
    {
        FilterUtil.RgbaMap(l.Desc, _map);
        _luma = new byte[l.Width * l.Height];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int strength = (int)(Options.F("strength") * 1000), intensity = (int)(Options.F("intensity") * 1000), band = Options.I("antibanding");
        int step = In.Desc.Comp[0].Step, w = In.Width, h = In.Height;
        var (mr, mg, mb, ma) = (_map[0], _map[1], _map[2], _map[3]);
        var o = NewLike(f);
        Array.Clear(_histogram);
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(0, y, w * step);
            var l = _luma.AsSpan(y * w, w);
            for (int x = 0; x < l.Length; x++, s = s[step..])
            {
                int v = (55 * s[mr] + 182 * s[mg] + 19 * s[mb]) >> 8;
                l[x] = (byte)v;
                _histogram[v]++;
            }
        }
        for (int i = 0, sum = 0; i < 256; i++)
        {
            sum += _histogram[i];
            _lut[i] = strength * (sum * intensity / (h * w)) / 255 + (255 - strength) * i / 255;
        }
        uint random = 739187;
        const uint modulus = 714025;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(0, y, w * step), l = _luma.AsSpan(y * w, w);
            var d = o.Row(0, y, w * step);
            for (int x = 0; x < l.Length; x++, s = s[step..], d = d[step..])
            {
                int luma = l[x];
                if (luma == 0) { d[..step].Clear(); continue; }
                int lut = _lut[luma];
                if (band != 0)
                {
                    int lo = band == 1 ? (lut + _lut[luma - 1]) / 2 : _lut[luma - 1], hi = luma == 255 ? lut : band == 1 ? (lut + _lut[luma + 1]) / 2 : _lut[luma + 1];
                    if (lo != hi)
                    {
                        random = (random * 4096 + 150889) % modulus;
                        lut = lo + (int)((uint)(hi - lo + 1) * random / modulus);
                    }
                }
                uint r = s[mr], g = s[mg], b = s[mb];
                int m = (int)Math.Max(Math.Max(r, g), b);
                if (m * lut / luma > 255) (r, g, b) = (r * 255 / (uint)m, g * 255 / (uint)m, b * 255 / (uint)m);
                else (r, g, b) = (r * (uint)lut / (uint)luma, g * (uint)lut / (uint)luma, b * (uint)lut / (uint)luma);
                (d[mr], d[mg], d[mb]) = ((byte)r, (byte)g, (byte)b);
                // the reference keeps the luma in the alpha channel
                if (step == 4) d[ma] = (byte)luma;
            }
        }
        Send(0, o);
        Graph.Recycle(f);
    }
}
