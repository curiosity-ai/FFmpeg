// Port of libavfilter/vf_floodfill.c, vf_scroll.c, vf_shear.c, vf_pixelize.c, vf_lenscorrection.c, vf_epx.c and vf_perspective.c (LGPL-2.1-or-later; vf_perspective.c: GPL-2.0-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public sealed class FloodFillFilter : VideoFilter
{
    private int[] _stack = new int[1024];

    protected override void OnFrame(int pad, Frame f)
    {
        int x = Options.I("x"), y = Options.I("y"), planes = In.Desc.PlaneCount;
        if (x < f.Width && y < f.Height)
        {
            Span<int> s = [Options.I("s0"), Options.I("s1"), Options.I("s2"), Options.I("s3")], d = [Options.I("d0"), Options.I("d1"), Options.I("d2"), Options.I("d3")];
            if (Depth == 8) Run<U8>(ref f, x, y, s[..planes], d[..planes]);
            else Run<U16>(ref f, x, y, s[..planes], d[..planes]);
        }
        Send(0, f);
    }

    private static bool Same<T>(Frame f, int x, int y, ReadOnlySpan<int> s) where T : struct, IPix
    {
        for (int p = 0; p < s.Length; p++) if (T.Get(f.Row(p, y, f.Width * T.Size), x) != s[p]) return false;
        return true;
    }

    private void Run<T>(ref Frame f, int x, int y, Span<int> s, ReadOnlySpan<int> d) where T : struct, IPix
    {
        int w = f.Width, h = f.Height, n = 0;
        for (int p = 0; p < s.Length; p++) if (s[p] < 0) s[p] = T.Get(f.Row(p, y, w * T.Size), x);
        if (d.SequenceEqual(s) || !Same<T>(f, x, y, s)) return;
        MakeWritable(f);
        // whole runs at a time; the order does not matter
        _stack[n++] = y * w + x;
        while (n > 0)
        {
            (y, x) = Math.DivRem(_stack[--n], w);
            if (!Same<T>(f, x, y, s)) continue;
            int x0 = x, x1 = x + 1;
            while (x0 > 0 && Same<T>(f, x0 - 1, y, s)) x0--;
            while (x1 < w && Same<T>(f, x1, y, s)) x1++;
            for (int p = 0; p < s.Length; p++)
            {
                var r = f.Row(p, y, w * T.Size);
                for (int i = x0; i < x1; i++) T.Put(r, i, d[p]);
            }
            for (int v = y - 1; v <= y + 1; v += 2)
            {
                if ((uint)v >= (uint)h) continue;
                bool inside = false;
                for (int i = x0; i < x1; i++)
                {
                    bool same = Same<T>(f, i, v, s);
                    if (same && !inside)
                    {
                        if (n == _stack.Length) Array.Resize(ref _stack, 2 * n);
                        _stack[n++] = v * w + i;
                    }
                    inside = same;
                }
            }
        }
    }
}

public sealed class ScrollFilter : VideoFilter
{
    private float _h, _v;

    protected internal override void ConfigureInput(Link l) => (_h, _v) = ((1f - (float)Options.D("hpos")) * l.Width, (1f - (float)Options.D("vpos")) * l.Height);

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        _h %= f.Width;
        _v %= f.Height;
        int hp = (int)_h, vp = (int)_v, bytes = (Depth + 7) >> 3;
        if (hp < 0) hp += f.Width;
        if (vp < 0) vp += f.Height;
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            bool chroma = p is 1 or 2;
            int w = PlaneW(p) * bytes, h = PlaneH(p), x = (chroma ? MathUtil.CeilRShift(hp, In.Desc.Log2ChromaW) : hp) * bytes, v = chroma ? MathUtil.CeilRShift(vp, In.Desc.Log2ChromaH) : vp;
            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<byte> s = f.Row(p, (y + v) % h, w);
                var d = o.Row(p, y, w);
                if (x < w) s[x..].CopyTo(d);
                if (x > 0) s[..x].CopyTo(d[(w - x)..]);
            }
        }
        _h += (float)Options.D("horizontal") * f.Width;
        _v += (float)Options.D("vertical") * f.Height;
        Send(0, o);
        Graph.Recycle(f);
    }
}

public sealed class ShearFilter : VideoFilter
{
    private DrawContext _draw = null!;
    private DrawContext.Color? _color;

    protected internal override void ConfigureOutput(Link o)
    {
        _draw = DrawContext.Create(o);
        _color = Options.Str("fillcolor") == "none" ? null : _draw.MakeColor(Options.Color("fillcolor"));
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        if (_color is { } c) _draw.Fill(o, c, 0, 0, o.Width, o.Height);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
            if (Depth <= 8) Plane<U8>(f, o, p, PlaneW(p), PlaneH(p));
            else Plane<U16>(f, o, p, PlaneW(p), PlaneH(p));
        Send(0, o);
        Graph.Recycle(f);
    }

    private void Plane<T>(Frame f, Frame o, int p, int w, int h) where T : struct, IPix
    {
        float shx = (float)Options.D("shx"), shy = (float)Options.D("shy");
        int hsub = p is 1 or 2 ? 1 << In.Desc.Log2ChromaW : 1, vsub = p is 1 or 2 ? 1 << In.Desc.Log2ChromaH : 1, stride = f.Stride(p), max = (1 << Depth) - 1;
        float wx = vsub * shx * h * 0.5f / hsub, wy = hsub * shy * w * 0.5f / vsub;
        ReadOnlySpan<byte> src = f.Data(p);
        if (Options.I("interp") == 0)
        {
            (wx, wy) = ((int)wx, (int)wy);
            for (int y = 0; y < h; y++)
            {
                var d = o.Row(p, y, w * T.Size);
                float ox = vsub * shx * y / hsub;
                for (int x = 0; x < w; x++)
                {
                    int sx = (int)(x + ox - wx), sy = (int)(y + hsub * shy * x / vsub - wy);
                    if (sx >= 0 && sx < w - 1 && sy >= 0 && sy < h - 1) T.Put(d, x, T.Get(src.Slice(sy * stride, w * T.Size), sx));
                }
            }
            return;
        }
        for (int y = 0; y < h; y++)
        {
            var d = o.Row(p, y, w * T.Size);
            float ox = vsub * shx * y / hsub;
            for (int x = 0; x < w; x++)
            {
                float sx = x + ox - wx, sy = y + hsub * shy * x / vsub - wy;
                if (!(sx >= 0 && sx < w - 1 && sy >= 0 && sy < h - 1)) continue;
                int ax = (int)sx, ay = (int)sy;
                float du = sx - ax, dv = sy - ay, sum = 0;
                var a = src.Slice(ay * stride + ax * T.Size, 2 * T.Size);
                var b = src.Slice((ay + 1) * stride + ax * T.Size, 2 * T.Size);
                sum += (1f - du) * (1f - dv) * T.Get(a, 0);
                sum += du * (1f - dv) * T.Get(a, 1);
                sum += (1f - du) * dv * T.Get(b, 0);
                sum += du * dv * T.Get(b, 1);
                T.Put(d, x, Math.Clamp((int)MathF.Round(sum), 0, max));
            }
        }
    }
}

public sealed class PixelizeFilter : VideoFilter
{
    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        int lw = In.Desc.Log2ChromaW, lh = In.Desc.Log2ChromaH, cw = Math.Max(1, Options.I("width") >> lw), ch = Math.Max(1, Options.I("height") >> lh);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            if ((Options.I("planes") >> p & 1) == 0) continue;
            var (bw, bh) = p is 1 or 2 ? (cw, ch) : (cw << lw, ch << lh);
            if (Depth <= 8) Plane<U8>(f, p, PlaneW(p), PlaneH(p), bw, bh);
            else Plane<U16>(f, p, PlaneW(p), PlaneH(p), bw, bh);
        }
        Send(0, f);
    }

    private void Plane<T>(Frame f, int p, int w, int h, int bw, int bh) where T : struct, IPix
    {
        int mode = Options.I("mode");
        Span<byte> data = f.Data(p);
        int stride = f.Stride(p);
        for (int y = 0; y < h; y += bh)
        {
            int rows = Math.Min(bh, h - y);
            for (int x = 0; x < w; x += bw)
            {
                int n = Math.Min(bw, w - x), v;
                if (mode == 0)
                {
                    long sum = 0;
                    for (int j = 0; j < rows; j++) sum += Sum<T>(data.Slice((y + j) * stride + x * T.Size, n * T.Size), n);
                    v = (int)((ulong)sum / (ulong)(n * rows));
                }
                else
                {
                    v = T.Get(data[(y * stride + x * T.Size)..], 0);
                    for (int j = 0; j < rows; j++) v = Extreme<T>(data.Slice((y + j) * stride + x * T.Size, n * T.Size), n, v, mode == 2);
                }
                for (int j = 0; j < rows; j++)
                {
                    var d = data.Slice((y + j) * stride + x * T.Size, n * T.Size);
                    if (T.Size == 1) d.Fill((byte)v);
                    else for (int i = 0; i < n; i++) T.Put(d, i, v);
                }
            }
        }
    }

    private static long Sum<T>(ReadOnlySpan<byte> s, int n) where T : struct, IPix
    {
        var v = Vector256<int>.Zero;
        int x = 0, sum;
        for (; x <= n - 8; x += 8) v += T.Load8(s, x);
        sum = Vector256.Sum(v);
        for (; x < n; x++) sum += T.Get(s, x);
        return sum;
    }

    private static int Extreme<T>(ReadOnlySpan<byte> s, int n, int v, bool max) where T : struct, IPix
    {
        int x = 0;
        if (n >= 8)
        {
            var m = Vector256.Create(v);
            if (max) for (; x <= n - 8; x += 8) m = Vector256.Max(m, T.Load8(s, x));
            else for (; x <= n - 8; x += 8) m = Vector256.Min(m, T.Load8(s, x));
            for (int i = 0; i < 8; i++) v = max ? Math.Max(v, m[i]) : Math.Min(v, m[i]);
        }
        for (; x < n; x++) v = max ? Math.Max(v, T.Get(s, x)) : Math.Min(v, T.Get(s, x));
        return v;
    }
}

public sealed class LensCorrectionFilter : VideoFilter
{
    private readonly int[][] _correction = [[], [], [], []];
    private readonly int[] _fill = new int[4];

    protected internal override void ConfigureOutput(Link o)
    {
        uint c = Options.Color("fc");
        int r = (int)(c >> 24), g = (int)(c >> 16 & 255), b = (int)(c >> 8 & 255), a = (int)(c & 255), k = 1 << (Depth - 8);
        if (In.Desc.Has(PixFmtFlags.Rgb))
            // planes in the order G, B, R, A
            (_fill[0], _fill[1], _fill[2], _fill[3]) = (g * k, b * k, r * k, a * k);
        else (_fill[0], _fill[1], _fill[2], _fill[3]) = (Pix.RgbToYBt709(r, g, b) * k, Pix.RgbToUBt709(r, g, b) * k, Pix.RgbToVBt709(r, g, b) * k, a * k);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int w = PlaneW(p), h = PlaneH(p), xc = (int)(Options.D("cx") * w), yc = (int)(Options.D("cy") * h), k1 = (int)(Options.D("k1") * (1 << 24)), k2 = (int)(Options.D("k2") * (1 << 24));
            long inv = (4L << 60) / (w * w + h * h);
            var t = _correction[p] = new int[w * h];
            for (int j = 0; j < h; j++)
                for (int i = 0; i < w; i++)
                {
                    int x = i - xc, y = j - yc;
                    long r2 = ((x * x + y * y) * inv + (1L << 31)) >> 32, r4 = (r2 * r2 + (1 << 27)) >> 28;
                    t[j * w + i] = (int)((r2 * k1 + r4 * k2 + (1L << 27) + (1L << 52)) >> 28);
                }
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
            if (Depth <= 8) Plane<U8>(f, o, p, PlaneW(p), PlaneH(p));
            else Plane<U16>(f, o, p, PlaneW(p), PlaneH(p));
        Send(0, o);
        Graph.Recycle(f);
    }

    private void Plane<T>(Frame f, Frame o, int p, int w, int h) where T : struct, IPix
    {
        int xc = (int)(Options.D("cx") * w), yc = (int)(Options.D("cy") * h), stride = f.Stride(p), fill = _fill[p], top = (1 << Depth) - 1;
        bool bilinear = Options.I("i") != 0;
        ReadOnlySpan<byte> src = f.Data(p);
        for (int y = 0; y < h; y++)
        {
            var d = o.Row(p, y, w * T.Size);
            ReadOnlySpan<int> t = _correction[p].AsSpan(y * w, w);
            int oy = y - yc;
            for (int j = 0; j < t.Length; j++)
            {
                long m = t[j], ox = j - xc, px = m * ox + (1 << 23), py = m * oy + (1 << 23);
                int x = xc + (int)(px >> 24), v = yc + (int)(py >> 24);
                if ((uint)x >= (uint)w || (uint)v >= (uint)h) { T.Put(d, j, fill); continue; }
                int at = v * stride + x * T.Size;
                if (!bilinear) { T.Put(d, j, T.Get(src.Slice(at, T.Size), 0)); continue; }
                int nx = x + 1 < w ? 1 : 0, ny = v + 1 < h ? stride : 0;
                const ulong max = (1 << 24) - 1, add = 1 << 23;
                ulong du = ox >= 0 ? (ulong)px & max : max - (((ulong)(m * -ox) + add) & max), dv = oy >= 0 ? (ulong)py & max : max - (((ulong)(m * -oy) + add) & max);
                ulong sum = (max - du) * (max - dv) * (ulong)T.Get(src.Slice(at, T.Size), 0);
                sum += du * (max - dv) * (ulong)T.Get(src[at..], nx);
                sum += (max - du) * dv * (ulong)T.Get(src[(at + ny)..], 0);
                sum += du * dv * (ulong)T.Get(src[(at + ny)..], nx);
                T.Put(d, j, (int)Math.Min((sum + (1UL << 47)) >> 48, (ulong)top));
            }
        }
    }
}

public sealed class EpxFilter : VideoFilter
{
    private int _n;
    private uint[] _rows = [], _out = [];

    protected internal override void ConfigureOutput(Link o)
    {
        _n = Options.I("n");
        (o.Width, o.Height) = (In.Width * _n, In.Height * _n);
        (_rows, _out) = (new uint[3 * (In.Width + 10)], new uint[9 * (In.Width + 8)]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int w = In.Width, h = In.Height, s = w + 10, t = w + 8, n = _n;
        var o = NewLike(f);
        for (int y = 0; y < h; y++)
        {
            for (int k = 0; k < 3; k++)
            {
                var r = _rows.AsSpan(k * s, s);
                ReadOnlySpan<byte> b = f.Row(0, Math.Clamp(y + k - 1, 0, h - 1), 4 * w);
                int x = 0;
                for (; x <= w - 8; x += 8) Vector256.Create(b.Slice(4 * x, 32)).AsUInt32().CopyTo(r[(x + 1)..]);
                for (; x < w; x++) r[x + 1] = BinaryPrimitives.ReadUInt32LittleEndian(b[(4 * x)..]);
                r[0] = r[1];
                r[w + 1] = r[w];
            }
            if (n == 2) Scale2(_rows, s, _out, t, w);
            else Scale3(_rows, s, _out, t, w);
            for (int k = 0; k < n; k++)
            {
                var d = o.Row(0, y * n + k, 4 * n * w);
                ReadOnlySpan<uint> a = _out.AsSpan(k * n * t, w), b = _out.AsSpan((k * n + 1) * t, w), c = n == 3 ? _out.AsSpan((k * n + 2) * t, w) : default;
                for (int x = 0; x < a.Length; x++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(d, a[x]);
                    BinaryPrimitives.WriteUInt32LittleEndian(d[4..], b[x]);
                    if (n == 3) BinaryPrimitives.WriteUInt32LittleEndian(d[8..], c[x]);
                    d = d[(4 * n)..];
                }
            }
        }
        Send(0, o);
        Graph.Recycle(f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<uint> V(uint[] a, int i) => Vector256.Create(a.AsSpan(i, 8));

    private static void Scale2(uint[] r, int s, uint[] o, int t, int w)
    {
        for (int x = 0; x < w; x += 8)
        {
            Vector256<uint> b = V(r, x + 1), d = V(r, s + x), e = V(r, s + x + 1), f = V(r, s + x + 2), h = V(r, 2 * s + x + 1);
            var use = ~(Vector256.Equals(b, h) | Vector256.Equals(d, f));
            Vector256.ConditionalSelect(use & Vector256.Equals(d, b), d, e).CopyTo(o, x);
            Vector256.ConditionalSelect(use & Vector256.Equals(b, f), f, e).CopyTo(o, t + x);
            Vector256.ConditionalSelect(use & Vector256.Equals(d, h), d, e).CopyTo(o, 2 * t + x);
            Vector256.ConditionalSelect(use & Vector256.Equals(h, f), f, e).CopyTo(o, 3 * t + x);
        }
    }

    private static void Scale3(uint[] r, int s, uint[] o, int t, int w)
    {
        for (int x = 0; x < w; x += 8)
        {
            Vector256<uint> a = V(r, x), b = V(r, x + 1), c = V(r, x + 2), d = V(r, s + x), e = V(r, s + x + 1), f = V(r, s + x + 2), g = V(r, 2 * s + x), h = V(r, 2 * s + x + 1), i = V(r, 2 * s + x + 2);
            var use = ~(Vector256.Equals(b, h) | Vector256.Equals(d, f));
            Vector256<uint> db = use & Vector256.Equals(d, b), bf = use & Vector256.Equals(b, f), dh = use & Vector256.Equals(d, h), hf = use & Vector256.Equals(h, f);
            Vector256<uint> na = ~Vector256.Equals(e, a), nc = ~Vector256.Equals(e, c), ng = ~Vector256.Equals(e, g), ni = ~Vector256.Equals(e, i);
            Vector256.ConditionalSelect(db, d, e).CopyTo(o, x);
            Vector256.ConditionalSelect(db & nc | bf & na, b, e).CopyTo(o, t + x);
            Vector256.ConditionalSelect(bf, f, e).CopyTo(o, 2 * t + x);
            Vector256.ConditionalSelect(db & ng | dh & na, d, e).CopyTo(o, 3 * t + x);
            e.CopyTo(o, 4 * t + x);
            Vector256.ConditionalSelect(bf & ni | hf & nc, f, e).CopyTo(o, 5 * t + x);
            Vector256.ConditionalSelect(dh, d, e).CopyTo(o, 6 * t + x);
            Vector256.ConditionalSelect(dh & ni | hf & ng, h, e).CopyTo(o, 7 * t + x);
            Vector256.ConditionalSelect(hf, f, e).CopyTo(o, 8 * t + x);
        }
    }
}

public sealed class PerspectiveFilter : VideoFilter
{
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
        for (int i = 0; i < 8; i++) r[i] = _exprs[i].Eval(_values);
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
            for (int x = 0; x < m.Length; x++) m[x] = (Low(256 * (x0 * x + x1 * y + x2) / (x6 * x + x7 * y + x8)), Low(256 * (x3 * x + x4 * y + x5) / (x6 * x + x7 * y + x8)));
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
