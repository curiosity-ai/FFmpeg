// Port of libavfilter/vf_signalstats.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class SignalStatsFilter : VideoFilter
{
    private static readonly string[] s_names = ["TOUT", "VREP", "BRNG"];
    private readonly int[] _color = new int[3], _hue = new int[360];
    private int[] _y = [], _u = [], _v = [], _sat = [];
    private ushort[] _hueOf = [], _satOf = [];
    private int _filters, _out;
    private Frame? _prev;

    protected internal override void Init()
    {
        (_filters, _out) = (Options.I("stat"), Options.I("out"));
        if (_out >= 0) _filters |= 1 << _out;
        uint c = Options.Color("color");
        int r = (int)(c >> 24), g = (int)(c >> 16 & 255), b = (int)(c >> 8 & 255);
        _color[0] = (66 * r + 129 * g + 25 * b + 128 >> 8) + 16;
        _color[1] = (-38 * r + -74 * g + 112 * b + 128 >> 8) + 128;
        _color[2] = (112 * r + -94 * g + -18 * b + 128 >> 8) + 128;
    }

    private static int Hue(int u, int v)
    {
        // (180.f / M_PI) * atan2f() is a double expression that floorf() rounds to float
        float d = (float)(180.0f / Math.PI * MathF.Atan2(u, v) + 180.0f);
        return (int)(MathF.Floor(d) % 360f);
    }

    private static int Saturation(int u, int v) => (int)(float)Math.Sqrt((double)u * u + (double)v * v);

    protected internal override void ConfigureOutput(Link o)
    {
        int n = 1 << (Depth > 8 ? 16 : 8);
        (_y, _u, _v, _sat) = (new int[n], new int[n], new int[n], new int[n]);
        if (Depth > 8) return;
        (_hueOf, _satOf) = (new ushort[65536], new ushort[65536]);
        for (int i = 0; i < 65536; i++)
        {
            int u = (i >> 8) - 128, v = (i & 255) - 128;
            (_hueOf[i], _satOf[i]) = ((ushort)Hue(u, v), (byte)Saturation(u, v));
        }
    }

    private void Collect<T>(Frame f, Frame prev, out long dy, out long du, out long dv, out int my, out int mu, out int mv) where T : struct, IPix
    {
        (dy, du, dv, my, mu, mv) = (0, 0, 0, 0, 0, 0);
        int w = In.Width, cw = PlaneW(1), n = _y.Length, mid = 1 << Depth - 1;
        bool wide = T.Size == 2;
        Span<int> hy = _y, hu = _u, hv = _v, hs = _sat, hh = _hue;
        for (int y = 0; y < In.Height; y++)
        {
            ReadOnlySpan<byte> r = f.Row(0, y, w * T.Size), q = prev.Row(0, y, w * T.Size);
            dy += (long)Pix.Sad(r, q, wide);
            for (int x = 0; x < w; x++)
            {
                int v = T.Get(r, x);
                my |= v;
                hy[v]++;
            }
        }
        for (int y = 0; y < PlaneH(1); y++)
        {
            ReadOnlySpan<byte> ru = f.Row(1, y, cw * T.Size), rv = f.Row(2, y, cw * T.Size);
            du += (long)Pix.Sad(ru, prev.Row(1, y, cw * T.Size), wide);
            dv += (long)Pix.Sad(rv, prev.Row(2, y, cw * T.Size), wide);
            for (int x = 0; x < cw; x++)
            {
                int u = T.Get(ru, x), v = T.Get(rv, x);
                mu |= u;
                mv |= v;
                hu[u]++;
                hv[v]++;
                if (wide)
                {
                    hs[(ushort)Saturation(u - mid, v - mid)]++;
                    hh[Hue(u - mid, v - mid)]++;
                }
                else
                {
                    int i = u << 8 | v;
                    hs[_satOf[i]]++;
                    hh[_hueOf[i]]++;
                }
            }
        }
    }

    private void Burn<T>(Frame f, int x, int y) where T : struct, IPix
    {
        int s = Depth - 8, cx = x >> In.Desc.Log2ChromaW, cy = y >> In.Desc.Log2ChromaH;
        T.Put(f.Row(0, y, In.Width * T.Size), x, _color[0] << s);
        T.Put(f.Row(1, cy, PlaneW(1) * T.Size), cx, _color[1] << s);
        T.Put(f.Row(2, cy, PlaneW(1) * T.Size), cx, _color[2] << s);
    }

    private static bool Outlier(int a, int b, int c, int t) => Math.Abs(a + c - 2 * b) >= 2 * (Math.Abs(c - a) + t);

    private int Apply<T>(int kind, Frame f, Frame? o) where T : struct, IPix
    {
        int w = In.Width, h = In.Height, score = 0, k = Depth - 8, sx = In.Desc.Log2ChromaW, sy = In.Desc.Log2ChromaH;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> r = f.Row(0, y, w * T.Size);
            switch (kind)
            {
                case 0:
                    if (y < 1 || y + 1 >= h) continue;
                    ReadOnlySpan<byte> a = f.Row(0, y - 1, w * T.Size), b = f.Row(0, y + 1, w * T.Size);
                    bool two = y >= 2 && y + 2 < h;
                    ReadOnlySpan<byte> a2 = two ? f.Row(0, y - 2, w * T.Size) : a, b2 = two ? f.Row(0, y + 2, w * T.Size) : b;
                    int t = 5 << k;
                    for (int x = 1; x < w - 1; x++)
                    {
                        if (!(Outlier(T.Get(a2, x - 1), T.Get(r, x - 1), T.Get(b2, x - 1), t) && Outlier(T.Get(a2, x), T.Get(r, x), T.Get(b2, x), t) && Outlier(T.Get(a2, x + 1), T.Get(r, x + 1), T.Get(b2, x + 1), t))) continue;
                        if (!(Outlier(T.Get(a, x - 1), T.Get(r, x - 1), T.Get(b, x - 1), t) && Outlier(T.Get(a, x), T.Get(r, x), T.Get(b, x), t) && Outlier(T.Get(a, x + 1), T.Get(r, x + 1), T.Get(b, x + 1), t))) continue;
                        score++;
                        if (o is not null) Burn<T>(o, x, y);
                    }
                    break;
                case 1:
                    if (y < 4 || Pix.Sad(f.Row(0, y - 4, w * T.Size), r, T.Size == 2) >= (ulong)w) continue;
                    score += w;
                    if (o is not null) for (int x = 0; x < w; x++) Burn<T>(o, x, y);
                    break;
                default:
                    ReadOnlySpan<byte> u = f.Row(1, y >> sy, PlaneW(1) * T.Size), v = f.Row(2, y >> sy, PlaneW(1) * T.Size);
                    for (int x = 0; x < w; x++)
                    {
                        int l = T.Get(r, x), cu = T.Get(u, x >> sx), cv = T.Get(v, x >> sx);
                        if (l >= 16 << k && l <= 235 << k && cu >= 16 << k && cu <= 240 << k && cv >= 16 << k && cv <= 240 << k) continue;
                        score++;
                        if (o is not null) Burn<T>(o, x, y);
                    }
                    break;
            }
        }
        return score;
    }

    /// <summary>Minimum, 10 % point, sum, 90 % point and maximum of a histogram.</summary>
    private static (int Min, int Low, long Total, int High, int Max) Summary(ReadOnlySpan<int> h, int lowAt, int highAt)
    {
        int min = -1, low = -1, high = -1, max = -1, sum = 0;
        long total = 0;
        for (int i = 0; i < h.Length; i++)
        {
            int n = h[i];
            if (n != 0)
            {
                if (min < 0) min = i;
                max = i;
            }
            total += (long)n * i;
            sum += n;
            if (low < 0 && sum >= lowAt) low = i;
            if (high < 0 && sum >= highAt) high = i;
        }
        return (min, low, total, high, max);
    }

    private static int Percent(int n, int p) => (int)Math.Round(n * p / 100.0, MidpointRounding.ToEven);

    protected override void OnFrame(int pad, Frame f)
    {
        bool wide = Depth > 8;
        _prev ??= Clone(f);
        var o = f;
        if (_out >= 0)
        {
            o = Clone(f);
            MakeWritable(o);
        }
        Array.Clear(_y);
        Array.Clear(_u);
        Array.Clear(_v);
        Array.Clear(_sat);
        Array.Clear(_hue);
        long dy, du, dv;
        int my, mu, mv;
        if (wide) Collect<U16>(f, _prev, out dy, out du, out dv, out my, out mu, out mv);
        else Collect<U8>(f, _prev, out dy, out du, out dv, out my, out mu, out mv);
        Span<int> found = stackalloc int[3];
        for (int i = 0; i < 3; i++)
        {
            if ((_filters >> i & 1) == 0) continue;
            var target = o != f && _out == i ? o : null;
            found[i] = wide ? Apply<U16>(i, f, target) : Apply<U8>(i, f, target);
        }
        int size = In.Width * In.Height, csize = PlaneW(1) * PlaneH(1), n = 1 << Depth;
        Write(o, "Y", Summary(_y.AsSpan(0, n), Percent(size, 10), Percent(size, 90)), size);
        Write(o, "U", Summary(_u.AsSpan(0, n), Percent(csize, 10), Percent(csize, 90)), csize);
        Write(o, "V", Summary(_v.AsSpan(0, n), Percent(csize, 10), Percent(csize, 90)), csize);
        Write(o, "SAT", Summary(_sat.AsSpan(0, n), Percent(csize, 10), Percent(csize, 90)), csize);
        long hue = 0;
        int sum = 0, median = -1;
        for (int i = 0; i < 360; i++)
        {
            hue += (long)_hue[i] * i;
            sum += _hue[i];
            if (median < 0 && sum > csize / 2) median = i;
        }
        Graph.Recycle(_prev);
        _prev = Clone(f);
        const string k = "lavfi.signalstats.";
        Meta(o, k + "HUEMED", median);
        Meta(o, k + "HUEAVG", G(1.0 * hue / csize));
        Meta(o, k + "YDIF", G(1.0 * dy / size));
        Meta(o, k + "UDIF", G(1.0 * du / csize));
        Meta(o, k + "VDIF", G(1.0 * dv / csize));
        Meta(o, k + "YBITDEPTH", BitOperations.PopCount((uint)my));
        Meta(o, k + "UBITDEPTH", BitOperations.PopCount((uint)mu));
        Meta(o, k + "VBITDEPTH", BitOperations.PopCount((uint)mv));
        for (int i = 0; i < 3; i++) if ((_filters >> i & 1) != 0) Meta(o, k + s_names[i], G(1.0 * found[i] / size));
        if (o != f) Graph.Recycle(f);
        Send(0, o);
    }

    private static void Write(Frame o, string name, (int Min, int Low, long Total, int High, int Max) s, int size)
    {
        string k = "lavfi.signalstats." + name;
        Meta(o, k + "MIN", s.Min);
        Meta(o, k + "LOW", s.Low);
        Meta(o, k + "AVG", G(1.0 * s.Total / size));
        Meta(o, k + "HIGH", s.High);
        Meta(o, k + "MAX", s.Max);
    }

    public override void Dispose() => _prev?.Dispose();
}
