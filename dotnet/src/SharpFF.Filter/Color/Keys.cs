// Port of libavfilter/vf_chromakey.c, vf_colorkey.c, vf_hsvkey.c, vf_lumakey.c, vf_despill.c and vf_backgroundkey.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterColor()
    {
        Add("chromakey", static () => new ChromaKeyFilter());
        Add("chromahold", static () => new ChromaKeyFilter());
        Add("colorkey", static () => new ColorKeyFilter());
        Add("colorhold", static () => new ColorKeyFilter());
        Add("hsvkey", static () => new HsvKeyFilter());
        Add("hsvhold", static () => new HsvKeyFilter());
        Add("lumakey", static () => new LumaKeyFilter());
        Add("despill", static () => new DespillFilter());
        Add("backgroundkey", static () => new BackgroundKeyFilter());
        Add("blend", static () => new BlendFilter());
        Add("tblend", static () => new BlendFilter());
        Add("xfade", static () => new XFadeFilter());
        RegisterColorMore();
    }

    static partial void RegisterColorMore();
}

/// <summary>chromakey and chromahold.</summary>
public sealed class ChromaKeyFilter : VideoFilter
{
    private int _u, _v, _max;
    private float _similarity, _blend;
    private readonly double[][] _rows = [[], [], []];

    protected internal override void ConfigureOutput(Link o)
    {
        uint c = Options.Color("color");
        int r = (int)(c >> 24), g = (int)(c >> 16 & 255), b = (int)(c >> 8 & 255), factor = 1 << Depth - 8;
        (_u, _v) = Options.B("yuv") ? (g, b) : ((-173 * r - 339 * g + 512 * b + 511 >> 10) + 128, (512 * r - 429 * g - 83 * b + 511 >> 10) + 128);
        (_u, _v, _max) = ((ushort)(_u * factor), (ushort)(_v * factor), (1 << Depth) - 1);
        (_similarity, _blend) = (Options.F("similarity"), Options.F("blend"));
        if (Name == "chromakey") o.AlphaMode = 2;
        for (int i = 0; i < 3; i++) _rows[i] = new double[PlaneW(1)];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        if (Name == "chromakey")
        {
            if (Depth <= 8) Key<U8>(f);
            else Key<U16>(f);
            f.AlphaMode = Out.AlphaMode;
        }
        else if (Depth <= 8) Hold<U8>(f);
        else Hold<U16>(f);
        Send(0, f);
    }

    /// <summary>av_clipd to 0..1: NaN, from a distance of 16 bit samples that overflows, becomes 0.</summary>
    private static double Part(double x) => x > 0 ? Math.Min(x, 1) : 0;

    private double Distance(int u, int v, double scale) => Math.Sqrt(((u - _u) * (u - _u) + (v - _v) * (v - _v)) / scale);

    private void Distances<T>(Frame f, int y, double[] d) where T : struct, IPix
    {
        int n = d.Length;
        ReadOnlySpan<byte> u = f.Row(1, y, n * T.Size), v = f.Row(2, y, n * T.Size);
        double scale = (double)_max * _max * 2;
        for (int x = 0; x < n; x++) d[x] = Distance(T.Get(u, x), T.Get(v, x), scale);
    }

    private void Key<T>(Frame f) where T : struct, IPix
    {
        int w = f.Width, h = f.Height, sx = In.Desc.Log2ChromaW, sy = In.Desc.Log2ChromaH;
        // neighbours outside the picture keep the value of the pixel before
        Span<double> q = stackalloc double[9];
        q.Clear();
        Span<int> held = [-1, -1, -1];
        for (int y = 0; y < h; y++)
        {
            for (int k = -1; k <= 1; k++)
            {
                int c = y + k >> sy;
                if (y + k < 0 || y + k >= h || held[c % 3] == c) continue;
                Distances<T>(f, c, _rows[c % 3]);
                held[c % 3] = c;
            }
            bool inside = y > 0 && y < h - 1;
            double[] a = _rows[inside ? (y - 1 >> sy) % 3 : 0], b = _rows[(y >> sy) % 3], e = _rows[inside ? (y + 1 >> sy) % 3 : 0];
            var d = f.Row(3, y, w * T.Size);
            for (int x = 0; x < w; x++)
            {
                double diff;
                if (inside && x > 0 && x < w - 1)
                {
                    int l = x - 1 >> sx, m = x >> sx, r = x + 1 >> sx;
                    diff = 0.0 + a[l] + a[m] + a[r] + b[l] + b[m] + b[r] + e[l] + e[m] + e[r];
                    if (x == w - 2) (q[0], q[1], q[2], q[3], q[4], q[5], q[6], q[7], q[8]) = (a[l], a[m], a[r], b[l], b[m], b[r], e[l], e[m], e[r]);
                }
                else
                {
                    for (int i = 0; i < 9; i++)
                    {
                        int xx = x + i % 3 - 1, yy = y + i / 3 - 1;
                        if (xx >= 0 && xx < w && yy >= 0 && yy < h) q[i] = _rows[(yy >> sy) % 3][xx >> sx];
                    }
                    diff = 0;
                    foreach (double t in q) diff += t;
                }
                diff /= 9.0;
                T.Put(d, x, _blend > 0.0001 ? (int)(Part((diff - _similarity) / _blend) * _max) : diff > _similarity ? _max : 0);
            }
        }
    }

    private void Hold<T>(Frame f) where T : struct, IPix
    {
        int w = f.Width >> In.Desc.Log2ChromaW, h = f.Height >> In.Desc.Log2ChromaH, mid = 1 << Depth - 1;
        double scale = (double)_max * _max * 2.0;
        for (int y = 0; y < h; y++)
        {
            Span<byte> ru = f.Row(1, y, w * T.Size), rv = f.Row(2, y, w * T.Size);
            for (int x = 0; x < w; x++)
            {
                int u = T.Get(ru, x), v = T.Get(rv, x);
                double diff = Distance(u, v, scale);
                if (_blend > 0.0001)
                {
                    double k = 1.0 - Part((diff - _similarity) / _blend);
                    T.Put(ru, x, (int)(mid + (u - mid) * k));
                    T.Put(rv, x, (int)(mid + (v - mid) * k));
                }
                else if (diff > _similarity)
                {
                    T.Put(ru, x, mid);
                    T.Put(rv, x, mid);
                }
            }
        }
    }

    protected override void OnOptionsChanged() => ConfigureOutput(Out);
}

/// <summary>colorkey and colorhold.</summary>
public sealed class ColorKeyFilter : VideoFilter
{
    private double _r, _g, _b, _scale;
    private float _similarity, _inverse;
    private int _max;
    private readonly int[] _map = new int[4];
    /// <summary>For 8 bits: the alpha by squared distance.</summary>
    private byte[] _alpha = [];

    protected internal override void ConfigureOutput(Link o)
    {
        uint c = Options.Color("color");
        (_r, _g, _b) = (c >> 24, c >> 16 & 255, c >> 8 & 255);
        _similarity = Options.F("similarity");
        _inverse = 1f / Options.F("blend");
        _max = (1 << Depth) - 1;
        _scale = 255.0 / _max;
        FilterUtil.RgbaMap(In.Desc, _map);
        if (Depth > 8) return;
        if (_alpha.Length == 0) _alpha = new byte[255 * 255 * 3 + 1];
        for (int i = 0; i < _alpha.Length; i++) _alpha[i] = (byte)Alpha((double)i);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        if (Depth <= 8) Process<U8>(f);
        else Process<U16>(f);
        Send(0, f);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private int Alpha(int r, int g, int b)
    {
        double dr = r * _scale - _r, dg = g * _scale - _g, db = b * _scale - _b;
        return Alpha(dr * dr + dg * dg + db * db);
    }

    private int Alpha(double square)
    {
        double diff = Math.Sqrt(square / (255.0 * 255.0 * 3.0));
        return _inverse < 10000.0 ? (int)(Math.Clamp((diff - _similarity) * _inverse, 0.0, 1.0) * _max) : diff > _similarity ? _max : 0;
    }

    private void Process<T>(Frame f) where T : struct, IPix
    {
        bool key = Name == "colorkey";
        int ro = _map[0], go = _map[1], bo = _map[2], ao = _map[3], half = _max / 2, depth = Depth, kr = (int)_r, kg = (int)_g, kb = (int)_b;
        var alpha = _alpha;
        for (int y = 0; y < f.Height; y++)
        {
            var d = f.Row(0, y, f.Width * 4 * T.Size);
            for (int o = 0; o < f.Width * 4; o += 4)
            {
                int r = T.Get(d, o + ro), g = T.Get(d, o + go), b = T.Get(d, o + bo), t = T.Size == 1 ? alpha[(r - kr) * (r - kr) + (g - kg) * (g - kg) + (b - kb) * (b - kb)] : Alpha(r, g, b);
                if (key) { T.Put(d, o + ao, t); continue; }
                if (t <= 0) continue;
                long a = (r + g + b) / 3 * (long)t, rt = _max - t;
                T.Put(d, o + ro, (int)(a + r * rt + half >> depth));
                T.Put(d, o + go, (int)(a + g * rt + half >> depth));
                T.Put(d, o + bo, (int)(a + b * rt + half >> depth));
            }
        }
    }

    protected override void OnOptionsChanged() => ConfigureOutput(Out);
}

/// <summary>hsvkey and hsvhold.</summary>
public sealed class HsvKeyFilter : VideoFilter
{
    private float _hue, _sat, _val, _similarity, _blend, _scale, _half;
    private int _max;
    /// <summary>Saturation and cosine of the hue difference by u &lt;&lt; 8 | v.</summary>
    private float[]? _satOf, _cosOf;

    protected internal override void ConfigureOutput(Link o)
    {
        float hue = Options.F("hue");
        _hue = (float)((hue > 0 ? 1 : -1) * Math.PI * ((526f - MathF.Abs(hue)) % 360f) / 180f);
        (_sat, _val, _similarity, _blend) = (Options.F("sat"), Options.F("val"), Options.F("similarity"), Options.F("blend"));
        _max = (1 << Depth) - 1;
        (_half, _scale) = (0.5f * _max, 1f / _max);
        if (Depth > 8) return;
        (_satOf, _cosOf) = (new float[65536], new float[65536]);
        for (int i = 0; i < 65536; i++) (_satOf[i], _cosOf[i]) = Chroma(i >> 8, i & 255);
    }

    private (float Sat, float Cos) Chroma(int u, int v)
    {
        float uf = u - _half, vf = v - _half, hue = _hue < 0f ? -_hue : (float)(MathF.Atan2(uf, vf) + Math.PI);
        return (_sat < 0f ? -_sat : MathF.Sqrt((uf * uf + vf * vf) / (_half * _half * 2f)), MathF.Cos(MathF.Abs(_hue) - hue));
    }

    private int Alpha(int y, int u, int v)
    {
        var (sat, cos) = _satOf is null ? Chroma(u, v) : (_satOf[u << 8 | v], _cosOf![u << 8 | v]);
        float val = _val < 0f ? -_val : _scale * y, sk = MathF.Abs(_sat), vk = MathF.Abs(_val);
        float x = sat * sat * (val * val) + sk * sk * (vk * vk) - 2f * sat * val * sk * vk * cos + (val - vk) * (val - vk), diff = MathF.Sqrt(x > 0f ? x : 0f);
        if (diff < _similarity) return 0;
        return _blend > 1.17549435e-38f ? (int)(Math.Clamp((diff - _similarity) / _blend, 0f, 1f) * _max) : _max;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        if (Depth <= 8) Process<U8>(f);
        else Process<U16>(f);
        Send(0, f);
    }

    private void Process<T>(Frame f) where T : struct, IPix
    {
        int w = f.Width, h = f.Height, sx = In.Desc.Log2ChromaW, sy = In.Desc.Log2ChromaH;
        if (Name == "hsvkey")
        {
            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<byte> l = f.Row(0, y, w * T.Size), u = f.Row(1, y >> sy, PlaneW(1) * T.Size), v = f.Row(2, y >> sy, PlaneW(1) * T.Size);
                var a = f.Row(3, y, w * T.Size);
                for (int x = 0; x < w; x++) T.Put(a, x, Alpha(T.Get(l, x), T.Get(u, x >> sx), T.Get(v, x >> sx)));
            }
            return;
        }
        float mid = Depth <= 8 ? 128 : _half;
        for (int y = 0; y < h >> sy; y++)
        {
            ReadOnlySpan<byte> l = f.Row(0, y << sy, w * T.Size);
            Span<byte> ru = f.Row(1, y, PlaneW(1) * T.Size), rv = f.Row(2, y, PlaneW(1) * T.Size);
            for (int x = 0; x < w >> sx; x++)
            {
                int u = T.Get(ru, x), v = T.Get(rv, x), t = Alpha(T.Get(l, x << sx), u, v);
                if (t <= 0) continue;
                float k = 1f - t * _scale;
                T.Put(ru, x, (int)(mid + (u - mid) * k));
                T.Put(rv, x, (int)(mid + (v - mid) * k));
            }
        }
    }

    protected override void OnOptionsChanged() => ConfigureOutput(Out);
}

public sealed class LumaKeyFilter : VideoFilter
{
    private int _white, _black, _soft, _max;

    protected internal override void ConfigureInput(Link l)
    {
        double th = Options.D("threshold"), tol = Options.D("tolerance");
        _max = (1 << Depth) - 1;
        (_white, _black, _soft) = (Math.Clamp((int)((th + tol) * _max), 0, _max), Math.Clamp((int)((th - tol) * _max), 0, _max), (int)(Options.D("softness") * _max));
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        if (Depth <= 8) Process<U8>(f);
        else Process<U16>(f);
        Send(0, f);
    }

    private void Process<T>(Frame f) where T : struct, IPix
    {
        int w = _white, b = _black, so = _soft, m = _max;
        for (int y = 0; y < f.Height; y++)
        {
            var a = f.Row(3, y, f.Width * T.Size);
            ReadOnlySpan<byte> r = f.Row(0, y, f.Width * T.Size);
            for (int x = 0; x < f.Width; x++)
            {
                int l = T.Get(r, x);
                if (l >= b && l <= w) T.Put(a, x, 0);
                else if (l > b - so && l < w + so) T.Put(a, x, l < b ? m - (l - b + so) * m / so : (l - w) * m / so);
            }
        }
    }

    protected override void OnOptionsChanged() => ConfigureInput(In);
}

public sealed class DespillFilter : VideoFilter
{
    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        var c = In.Desc.Comp;
        int ro = c[0].Offset, go = c[1].Offset, bo = c[2].Offset, ao = c[3].Offset;
        bool alpha = Options.B("alpha"), blueType = Options.I("type") != 0;
        float brightness = Options.F("brightness"), rs = Options.F("red"), gs = Options.F("green"), bs = Options.F("blue"), mix = Options.F("mix"), factor = (1f - mix) * (1f - Options.F("expand"));
        for (int y = 0; y < f.Height; y++)
            for (var d = f.Row(0, y, f.Width * 4); d.Length >= 4; d = d[4..])
            {
                float r = d[ro] / 255f, g = d[go] / 255f, b = d[bo] / 255f;
                float map = blueType ? Math.Max(b - (r * mix + g * factor), 0f) : Math.Max(g - (r * mix + b * factor), 0f);
                r = Math.Max(r + map * rs + brightness * map, 0f);
                g = Math.Max(g + map * gs + brightness * map, 0f);
                b = Math.Max(b + map * bs + brightness * map, 0f);
                d[ro] = MathUtil.ClipUInt8((int)(r * 255));
                d[go] = MathUtil.ClipUInt8((int)(g * 255));
                d[bo] = MathUtil.ClipUInt8((int)(b * 255));
                if (alpha) d[ao] = MathUtil.ClipUInt8((int)((1f - map) * 255));
            }
        Send(0, f);
    }
}

public sealed class BackgroundKeyFilter : VideoFilter
{
    private Frame? _background;

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        if (_background is null) Store(f);
        long sum = Depth <= 8 ? Process<U8>(f) : Process<U16>(f);
        long max = ((long)In.Width * In.Height + 2L * (In.Width >> In.Desc.Log2ChromaW) * (In.Height >> In.Desc.Log2ChromaH)) * ((1 << Depth) - 1);
        if (max * Options.F("threshold") < sum) Store(f);
        Send(0, f);
    }

    private void Store(Frame f)
    {
        _background ??= NewVideo(In);
        for (int p = 0; p < f.PlaneCount; p++) CopyPlane(_background, p, f, p, PlaneW(p) * (Depth > 8 ? 2 : 1), PlaneH(p));
    }

    private long Process<T>(Frame f) where T : struct, IPix
    {
        int w = f.Width, cw = PlaneW(1), sx = In.Desc.Log2ChromaW, sy = In.Desc.Log2ChromaH, max = (1 << Depth) - 1, min = (int)(3 * max * Options.F("similarity"));
        float blend = Options.F("blend");
        var b = _background!;
        long sum = 0;
        for (int y = 0; y < f.Height; y++)
        {
            ReadOnlySpan<byte> l = f.Row(0, y, w * T.Size), u = f.Row(1, y >> sy, cw * T.Size), v = f.Row(2, y >> sy, cw * T.Size);
            ReadOnlySpan<byte> bl = b.Row(0, y, w * T.Size), bu = b.Row(1, y >> sy, cw * T.Size), bv = b.Row(2, y >> sy, cw * T.Size);
            var a = f.Row(3, y, w * T.Size);
            int x = 0;
            if (sx <= 1)
            {
                var (total, vmin, vmax, vblend) = (Vector256<int>.Zero, Vector256.Create(min), Vector256.Create(max), Vector256.Create(blend));
                for (; x <= w - 8 && (x >> sx) + 8 <= cw; x += 8)
                {
                    int c = x >> sx;
                    var chroma = Vector256.Abs(T.Load8(u, c) - T.Load8(bu, c)) + Vector256.Abs(T.Load8(v, c) - T.Load8(bv, c));
                    if (sx == 1) chroma = Vector256.Shuffle(chroma, Vector256.Create(0, 0, 1, 1, 2, 2, 3, 3));
                    var diff = Vector256.Abs(T.Load8(l, x) - T.Load8(bl, x)) + chroma;
                    total += diff;
                    if (blend > 0f)
                    {
                        var m = Vector256.ConvertToSingle(vmax);
                        T.Store8(a, x, Vector256.ConvertToInt32Native(m - Vector256.Min(Vector256.Max(Vector256.ConvertToSingle(vmin - diff) / vblend, Vector256<float>.Zero), m)));
                    }
                    else T.Store8(a, x, Vector256.GreaterThan(diff, vmin) & vmax);
                }
                sum += Vector256.Sum(total);
            }
            for (; x < w; x++)
            {
                int c = x >> sx, diff = Math.Abs(T.Get(l, x) - T.Get(bl, x)) + Math.Abs(T.Get(u, c) - T.Get(bu, c)) + Math.Abs(T.Get(v, c) - T.Get(bv, c));
                sum += diff;
                T.Put(a, x, blend > 0f ? (int)(max - Math.Clamp((min - diff) / blend, 0f, max)) : diff > min ? max : 0);
            }
        }
        return sum;
    }

    public override void Dispose() => _background?.Dispose();
}
