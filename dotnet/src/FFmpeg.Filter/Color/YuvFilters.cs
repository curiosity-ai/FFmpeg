// Port of libavfilter/vf_colorcorrect.c, vf_colorize.c, vf_monochrome.c, vf_colormatrix.c, vf_chromanr.c and vf_chromashift.c (LGPL-2.1-or-later).
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterColorMore()
    {
        Add("colorcontrast", static () => new ColorContrastFilter());
        Add("colortemperature", static () => new ColorTemperatureFilter());
        Add("exposure", static () => new ExposureFilter());
        Add("vibrance", static () => new VibranceFilter());
        Add("colorlevels", static () => new ColorLevelsFilter());
        Add("grayworld", static () => new GrayWorldFilter());
        Add("colorchannelmixer", static () => new ColorChannelMixerFilter());
        Add("huesaturation", static () => new HueSaturationFilter());
        Add("selectivecolor", static () => new SelectiveColorFilter());
        Add("colormap", static () => new ColorMapFilter());
        Add("colorcorrect", static () => new ColorCorrectFilter());
        Add("colorize", static () => new ColorizeFilter());
        Add("monochrome", static () => new MonochromeFilter());
        Add("colormatrix", static () => new ColorMatrixFilter());
        Add("chromanr", static () => new ChromaNoiseFilter());
        Add("chromashift", static () => new ChromaShiftFilter());
        Add("rgbashift", static () => new ChromaShiftFilter());
        RegisterLuts();
    }

    static partial void RegisterLuts();
}

public sealed class ColorCorrectFilter : VideoFilter
{
    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        if (Depth > 8) Process<U16>(f);
        else Process<U8>(f);
        Send(0, f);
    }

    private void Process<T>(Frame f) where T : struct, IPix
    {
        int w = PlaneW(1), h = PlaneH(1), n = w * T.Size, imax = (1 << Depth) - 1, step = 1 << In.Desc.Log2ChromaW;
        float rl = Options.F("rl"), bl = Options.F("bl"), rh = Options.F("rh"), bh = Options.F("bh"), scale = 1f / imax, max = imax, saturation = Options.F("saturation");
        if (Options.I("analyze") != 0)
        {
            var (ul, uh) = Analyze<T>(f, 1, scale);
            var (vl, vh) = Analyze<T>(f, 2, scale);
            (bl, rl, bh, rh) = (-ul, -vl, -uh, -vh);
        }
        float bd = bh - bl, rd = rh - rl;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> ry = f.Row(0, y << In.Desc.Log2ChromaH, f.Width * T.Size);
            Span<byte> ru = f.Row(1, y, n), rv = f.Row(2, y, n);
            int x = 0;
            // eight luma samples from pairs; the last ones may have no partner
            for (; x <= w - 8 && step * (x + 8) <= f.Width && step * T.Size <= 4; x += 8)
            {
                Vector256<int> yi = (step * T.Size) switch
                {
                    1 => T.Load8(ry, x),
                    2 when step == 1 => T.Load8(ry, x),
                    2 => Pix.Widen(Vector128.Create(ry.Slice(2 * x, 16)).AsUInt16() & Vector128.Create((ushort)0xff)),
                    4 when step == 2 => Vector256.Create(ry.Slice(4 * x, 32)).AsInt32() & Vector256.Create(0xffff),
                    _ => Vector256.Create(ry.Slice(4 * x, 32)).AsInt32() & Vector256.Create(0xff),
                };
                Vector256<float> l = Vector256.ConvertToSingle(yi) * scale, half = Vector256.Create(.5f), u = Vector256.ConvertToSingle(T.Load8(ru, x)) * scale - half, v = Vector256.ConvertToSingle(T.Load8(rv, x)) * scale - half;
                T.Store8(ru, x, Clip8((saturation * (u + l * bd + Vector256.Create(bl)) + half) * max, imax));
                T.Store8(rv, x, Clip8((saturation * (v + l * rd + Vector256.Create(rl)) + half) * max, imax));
            }
            for (; x < w; x++)
            {
                float l = T.Get(ry, x * step) * scale, u = T.Get(ru, x) * scale - .5f, v = T.Get(rv, x) * scale - .5f;
                T.Put(ru, x, Floats.Clip((saturation * (u + l * bd + bl) + 0.5f) * max, imax));
                T.Put(rv, x, Floats.Clip((saturation * (v + l * rd + rl) + 0.5f) * max, imax));
            }
        }
    }

    /// <summary><see cref="Floats.Clip"/>: values too large for an int become int.MinValue as on x86.</summary>
    private static Vector256<int> Clip8(Vector256<float> v, int max)
    {
        var inside = Vector256.GreaterThanOrEqual(v, Vector256.Create(-2147483648f)) & Vector256.LessThan(v, Vector256.Create(2147483648f));
        return Vector256.Clamp(Vector256.ConvertToInt32(v) & inside.AsInt32(), default, Vector256.Create(max));
    }

    private readonly int[] _hist = new int[65536];

    private (float Low, float High) Analyze<T>(Frame f, int p, float scale) where T : struct, IPix
    {
        int w = PlaneW(p), h = PlaneH(p), max = (1 << Depth) - 1;
        var hist = _hist.AsSpan(0, max + 1);
        hist.Clear();
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> r = f.Row(p, y, w * T.Size);
            for (int x = 0; x < w; x++) hist[T.Get(r, x) & max]++;
        }
        switch (Options.I("analyze"))
        {
            case 1:
            {
                long sum = 0;
                for (int i = 0; i <= max; i++) sum += (long)i * hist[i];
                float v = scale * sum / (float)(h * w) - 0.5f;
                return (v, v);
            }
            case 2:
            {
                int lo = 0, hi = max;
                while (hist[lo] == 0) lo++;
                while (hist[hi] == 0) hi--;
                return (scale * lo - 0.5f, scale * hi - 0.5f);
            }
            default:
            {
                int m = max;
                long c = 0;
                for (int i = 0; i <= max; i++) if ((c += hist[i]) >= w * h / 2) { m = i; break; }
                return (scale * m - 0.5f, scale * m - 0.5f);
            }
        }
    }
}

public sealed class ColorizeFilter : VideoFilter
{
    private int _y = -1, _u, _v;
    private float _mix;
    private ushort[] _lut = [];

    protected internal override void ConfigureInput(Link l)
    {
        static float Hue(float p, float q, float t)
        {
            if (t < 0f) t += 1f;
            if (t > 1f) t -= 1f;
            if (t < 1f / 6f) return p + (q - p) * 6f * t;
            if (t < 1f / 2f) return q;
            if (t < 2f / 3f) return p + (q - p) * (2f / 3f - t) * 6f;
            return p;
        }
        float h = Options.F("hue") / 360f, s = Options.F("saturation"), li = Options.F("lightness"), r = li, g = li, b = li;
        if (s != 0f)
        {
            float q = li < 0.5f ? li * (1f + s) : li + s - li * s, p = 2f * li - q;
            (r, g, b) = (Hue(p, q, h + 1f / 3f), Hue(p, q, h), Hue(p, q, h - 1f / 3f));
        }
        int max = (1 << Depth) - 1;
        _y = (int)(((0.21260 * 219.0 / 255.0) * r + (0.71520 * 219.0 / 255.0) * g + (0.07220 * 219.0 / 255.0) * b) * max);
        _u = (int)((-(0.11457 * 224.0 / 255.0) * r - (0.38543 * 224.0 / 255.0) * g + (0.50000 * 224.0 / 255.0) * b + 0.5) * max);
        _v = (int)(((0.50000 * 224.0 / 255.0) * r - (0.45415 * 224.0 / 255.0) * g - (0.04585 * 224.0 / 255.0) * b + 0.5) * max);
        _mix = Options.F("mix");
        _lut = new ushort[max + 1];
        for (int i = 0; i <= max; i++) _lut[i] = (ushort)(int)(_y + (i - (float)_y) * _mix);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        bool wide = Depth > 8;
        int mask = _lut.Length - 1, w = f.Width;
        for (int y = 0; y < f.Height; y++)
        {
            var r = f.Row(0, y, wide ? 2 * w : w);
            if (_mix == 0) { Pix.Fill(r, _y, wide); continue; }
            if (_mix == 1) break;
            if (wide) for (int x = 0; x < w; x++) U16.Put(r, x, _lut[U16.Get(r, x) & mask]);
            else for (int x = 0; x < r.Length; x++) r[x] = (byte)_lut[r[x] & mask];
        }
        for (int y = 0; y < PlaneH(1); y++)
        {
            Pix.Fill(f.Row(1, y, PlaneW(1) * (wide ? 2 : 1)), _u, wide);
            Pix.Fill(f.Row(2, y, PlaneW(1) * (wide ? 2 : 1)), _v, wide);
        }
        Send(0, f);
    }

    protected override void OnOptionsChanged() => ConfigureInput(In);
}

public sealed class MonochromeFilter : VideoFilter
{
    private float[] _gain = [], _envelope = [];

    protected internal override void ConfigureInput(Link l)
    {
        _gain = new float[PlaneW(1)];
        _envelope = new float[1 << Depth];
        float imax = 1f / ((1 << Depth) - 1), ihigh = 1f - Options.F("high");
        for (int i = 0; i < _envelope.Length; i++)
        {
            float x = i * imax, t;
            const float beta = 0.6f;
            if (x < beta)
            {
                float d = MathF.Abs(x / beta - 1f);
                t = 1f - d * d;
            }
            else
            {
                float d = (1f - x) / (1f - beta);
                t = d * d * (3f - 2f * d);
            }
            _envelope[i] = t + (1f - t) * ihigh;
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        if (Depth > 8) Process<U16>(f);
        else Process<U8>(f);
        Send(0, f);
    }

    private void Process<T>(Frame f) where T : struct, IPix
    {
        int w = f.Width, cw = PlaneW(1), sx = In.Desc.Log2ChromaW, sy = In.Desc.Log2ChromaH, imax = (1 << Depth) - 1, half = 1 << Depth - 1;
        float max = imax, scale = 1f / max, size = 1f / Options.F("size"), b = Options.F("cb") * .5f, r = Options.F("cr") * .5f;
        for (int y = 0; y < f.Height; y++)
        {
            Span<byte> ry = f.Row(0, y, w * T.Size), ru = f.Row(1, y >> sy, cw * T.Size), rv = f.Row(2, y >> sy, cw * T.Size);
            if ((y & (1 << sy) - 1) == 0)
                for (int x = 0; x < cw; x++)
                {
                    float u = T.Get(ru, x) * scale - .5f, v = T.Get(rv, x) * scale - .5f;
                    _gain[x] = MathF.Exp(-Math.Clamp(((b - u) * (b - u) + (r - v) * (r - v)) * size, 0f, 1f));
                }
            for (int x = 0; x < w; x++)
            {
                int i = T.Get(ry, x) & imax;
                float l = i * scale, t = _envelope[i], n = (1f - t) * l + t * _gain[x >> sx] * l;
                T.Put(ry, x, Math.Clamp((int)MathF.Round(n * max, MidpointRounding.ToEven), 0, imax));
            }
        }
        for (int y = 0; y < PlaneH(1); y++)
        {
            Pix.Fill(f.Row(1, y, cw * T.Size), half, T.Size == 2);
            Pix.Fill(f.Row(2, y, cw * T.Size), half, T.Size == 2);
        }
    }

    protected override void OnOptionsChanged() => ConfigureInput(In);
}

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

public sealed class ChromaNoiseFilter : VideoFilter
{
    private ushort[] _y = [], _u = [], _v = [];
    private ushort[] _su = [], _sv = [], _n = [];

    protected internal override void ConfigureInput(Link l)
    {
        int n = PlaneW(1) * PlaneH(1);
        (_y, _u, _v) = (new ushort[n], new ushort[n], new ushort[n]);
        (_su, _sv, _n) = (new ushort[PlaneW(1)], new ushort[PlaneW(1)], new ushort[PlaneW(1)]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        if (Depth > 8) Process<U16>(f);
        else Process<U8>(f);
        Send(0, f);
    }

    private void Process<T>(Frame f) where T : struct, IPix
    {
        int w = PlaneW(1), h = PlaneH(1), sx = In.Desc.Log2ChromaW, sizeW = Options.I("sizew"), sizeH = Options.I("sizeh"), stepW = Options.I("stepw"), stepH = Options.I("steph");
        float scale = 1 << Depth - 8, ty = Options.F("threy"), tu = Options.F("threu"), tv = Options.F("threv");
        int thres = (int)(Options.F("thres") * scale);
        bool extra = ty < 200f || tu < 200f || tv < 200f, euclid = Options.I("distance") == 1;
        int ity = extra ? (int)(ty * scale) : 65535, itu = extra ? (int)(tu * scale) : 65535, itv = extra ? (int)(tv * scale) : 65535;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> ry = f.Row(0, y << In.Desc.Log2ChromaH, f.Width * T.Size), ru = f.Row(1, y, w * T.Size), rv = f.Row(2, y, w * T.Size);
            Span<ushort> dy = _y.AsSpan(y * w, w), du = _u.AsSpan(y * w, w), dv = _v.AsSpan(y * w, w);
            for (int x = 0; x < w; x++) (dy[x], du[x], dv[x]) = ((ushort)T.Get(ry, x << sx), (ushort)T.Get(ru, x), (ushort)T.Get(rv, x));
        }
        // sums of the whole window fit 16 bits
        bool narrow = stepW == 1 && (!euclid || Depth <= 8) && (2 * sizeW + 1) * ((2 * sizeH) / stepH + 1L) * ((1 << Depth) - 1) <= 65535;
        for (int y = 0; y < h; y++)
        {
            int y0 = Math.Max(0, y - sizeH), y1 = Math.Min(h - 1, y + sizeH);
            Span<byte> ru = f.Row(1, y, w * T.Size), rv = f.Row(2, y, w * T.Size);
            if (narrow)
            {
                Array.Clear(_su);
                Array.Clear(_sv);
                Array.Clear(_n);
                for (int yy = y0; yy <= y1; yy += stepH)
                    for (int dx = Math.Max(-sizeW, 1 - w); dx <= Math.Min(sizeW, w - 1); dx++) Accumulate(y * w, yy * w, dx, w, thres, ity, itu, itv, euclid);
                for (int x = 0; x < w; x++)
                {
                    int n = _n[x] + 1, half = n >> 1;
                    T.Put(ru, x, (_su[x] + _u[y * w + x] + half) / n);
                    T.Put(rv, x, (_sv[x] + _v[y * w + x] + half) / n);
                }
                continue;
            }
            for (int x = 0; x < w; x++)
            {
                int x0 = Math.Max(0, x - sizeW), x1 = Math.Min(w - 1, x + sizeW), cy = _y[y * w + x], cu = _u[y * w + x], cv = _v[y * w + x], su = cu, sv = cv, n = 1;
                for (int yy = y0; yy <= y1; yy += stepH)
                    for (int xx = yy * w + x0; xx <= yy * w + x1; xx += stepW)
                    {
                        int l = _y[xx], u = _u[xx], v = _v[xx], dy = Math.Abs(cy - l), du = Math.Abs(cu - u), dv = Math.Abs(cv - v);
                        if (euclid ? !(MathF.Sqrt((float)((long)dy * dy + (long)du * du + (long)dv * dv)) < thres) : dy + du + dv >= thres) continue;
                        if (extra && (du >= itu || dv >= itv || dy >= ity)) continue;
                        su += u;
                        sv += v;
                        n++;
                    }
                T.Put(ru, x, (su + (n >> 1)) / n);
                T.Put(rv, x, (sv + (n >> 1)) / n);
            }
        }
    }

    /// <summary>Adds the samples dx to the right in another row to the sums of all pixels they are close enough to.</summary>
    private void Accumulate(int c, int o, int dx, int w, int thres, int ty, int tu, int tv, bool euclid)
    {
        int x = Math.Max(0, -dx), n = Math.Min(w, w - dx) - x;
        ReadOnlySpan<ushort> cy = _y.AsSpan(c + x, n), cu = _u.AsSpan(c + x, n), cv = _v.AsSpan(c + x, n), oy = _y.AsSpan(o + x + dx, n), ou = _u.AsSpan(o + x + dx, n), ov = _v.AsSpan(o + x + dx, n);
        Span<ushort> su = _su.AsSpan(x, n), sv = _sv.AsSpan(x, n), sn = _n.AsSpan(x, n);
        int i = 0;
        var (vt, vty, vtu, vtv) = (Vector256.Create((ushort)thres), Vector256.Create((ushort)ty), Vector256.Create((ushort)tu), Vector256.Create((ushort)tv));
        for (; i <= n - 16; i += 16)
        {
            Vector256<ushort> u = Vector256.Create(ou.Slice(i, 16)), v = Vector256.Create(ov.Slice(i, 16));
            Vector256<ushort> dy = Diff(Vector256.Create(cy.Slice(i, 16)), Vector256.Create(oy.Slice(i, 16))), du = Diff(Vector256.Create(cu.Slice(i, 16)), u), dv = Diff(Vector256.Create(cv.Slice(i, 16)), v);
            Vector256<ushort> m;
            if (euclid)
            {
                // squares of at most 255 need 18 bits together: x*x + y*y + z*z < t*t, saturated where it does not matter
                var (l0, h0) = Squares(dy);
                var (l1, h1) = Squares(du);
                var (l2, h2) = Squares(dv);
                var t2 = Vector256.Create((uint)(thres * thres));
                m = Vector256.Narrow(Vector256.LessThan(l0 + l1 + l2, t2), Vector256.LessThan(h0 + h1 + h2, t2));
            }
            else m = Vector256.LessThan(Vector256.AddSaturate(Vector256.AddSaturate(dy, du), dv), vt);
            m &= Vector256.LessThan(du, vtu) & Vector256.LessThan(dv, vtv) & Vector256.LessThan(dy, vty);
            (Vector256.Create((ReadOnlySpan<ushort>)su.Slice(i, 16)) + (u & m)).CopyTo(su[i..]);
            (Vector256.Create((ReadOnlySpan<ushort>)sv.Slice(i, 16)) + (v & m)).CopyTo(sv[i..]);
            (Vector256.Create((ReadOnlySpan<ushort>)sn.Slice(i, 16)) - m).CopyTo(sn[i..]);
        }
        for (; i < n; i++)
        {
            int dy = Math.Abs(cy[i] - oy[i]), du = Math.Abs(cu[i] - ou[i]), dv = Math.Abs(cv[i] - ov[i]);
            if (euclid ? dy * dy + du * du + dv * dv >= thres * thres : dy + du + dv >= thres) continue;
            if (du >= tu || dv >= tv || dy >= ty) continue;
            su[i] += ou[i];
            sv[i] += ov[i];
            sn[i]++;
        }

        static Vector256<ushort> Diff(Vector256<ushort> a, Vector256<ushort> b) => Vector256.Max(a, b) - Vector256.Min(a, b);
        static (Vector256<uint>, Vector256<uint>) Squares(Vector256<ushort> v) => Vector256.Widen(v * v);
    }
}

/// <summary>chromashift and rgbashift.</summary>
public sealed class ChromaShiftFilter : VideoFilter
{
    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        bool rgb = Name == "rgbashift";
        int size = Depth > 8 ? 2 : 1, n = In.Desc.PlaneCount;
        if (rgb)
        {
            Shift(o, f, 2, Options.I("rh"), Options.I("rv"));
            Shift(o, f, 0, Options.I("gh"), Options.I("gv"));
            Shift(o, f, 1, Options.I("bh"), Options.I("bv"));
            if (n > 3) Shift(o, f, 3, Options.I("ah"), Options.I("av"));
        }
        else
        {
            CopyPlane(o, 0, f, 0, f.Width * size, f.Height);
            Shift(o, f, 1, Options.I("cbh"), Options.I("cbv"));
            Shift(o, f, 2, Options.I("crh"), Options.I("crv"));
        }
        Graph.Recycle(f);
        Send(0, o);
    }

    private void Shift(Frame o, Frame f, int p, int dx, int dy)
    {
        bool wide = Depth > 8, wrap = Options.I("edge") == 1;
        int w = PlaneW(p), h = PlaneH(p), size = wide ? 2 : 1, n = w * size, at = (wrap ? ((dx % w) + w) % w : Math.Clamp(dx, -w, w)) * size;
        for (int y = 0; y < h; y++)
        {
            int sy = wrap ? ((y - dy) % h + h) % h : Math.Clamp(y - dy, 0, h - 1);
            ReadOnlySpan<byte> s = f.Row(p, sy, n);
            var d = o.Row(p, y, n);
            if (at >= 0)
            {
                s[..(n - at)].CopyTo(d[at..]);
                if (wrap) s[(n - at)..].CopyTo(d);
                else Pix.Fill(d[..at], wide ? U16.Get(s, 0) : s[0], wide);
            }
            else
            {
                s[-at..].CopyTo(d);
                Pix.Fill(d[(n + at)..], wide ? U16.Get(s, w - 1) : s[w - 1], wide);
            }
        }
    }
}
