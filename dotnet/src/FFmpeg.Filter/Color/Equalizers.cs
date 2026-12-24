// Port of libavfilter/vf_normalize.c, vf_colorconstancy.c (LGPL-2.1-or-later) and vf_histeq.c (GPL-2.0-or-later).
using System.Numerics;
using System.Runtime.Intrinsics;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterColorEnd()
    {
        Add("normalize", static () => new NormalizeFilter());
        Add("histeq", static () => new HistEqFilter());
        Add("greyedge", static () => new GreyEdgeFilter());
        RegisterColorLast();
    }

    static partial void RegisterColorLast();
}

public sealed class NormalizeFilter : VideoFilter
{
    private readonly int[] _map = new int[4], _min = new int[3], _max = new int[3], _black = new int[3], _white = new int[3];
    private readonly ushort[][] _lut = [new ushort[65536], new ushort[65536], new ushort[65536]];
    private readonly ulong[] _sums = new ulong[6];
    private ushort[] _history = [];
    private int _length;
    private long _frames;

    protected internal override void ConfigureInput(Link l)
    {
        FilterUtil.RgbaMap(l.Desc, _map);
        uint b = Options.Color("blackpt"), w = Options.Color("whitept");
        int bit = 1 << (Depth - 8);
        for (int c = 0; c < 3; c++)
        {
            int x = (int)(b >> (24 - 8 * c) & 255), y = (int)(w >> (24 - 8 * c) & 255);
            (_black[c], _white[c]) = (bit * x + (x & bit), bit * y + (y & bit));
        }
        _length = Options.I("smoothing") + 1;
        _history = new ushort[6L * _length];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (Depth <= 8) Limits<U8>(f);
        else Limits<U16>(f);
        Tables();
        if (Enabled)
        {
            MakeWritable(f);
            if (Depth <= 8) Apply<U8>(f);
            else Apply<U16>(f);
        }
        _frames++;
        Send(0, f);
    }

    private (int Plane, int Offset, int Step) Place(int c)
    {
        bool planar = In.Desc.Has(PixFmtFlags.Planar);
        return planar ? (_map[c], 0, 1) : (0, _map[c], In.Desc.Comp[0].Step / (Depth > 8 ? 2 : 1));
    }

    private void Limits<T>(Frame f) where T : struct, IPix
    {
        for (int c = 0; c < 3; c++)
        {
            var (p, offset, step) = Place(c);
            int lo = int.MaxValue, hi = 0, n = In.Width * step;
            for (int y = 0; y < In.Height; y++)
            {
                ReadOnlySpan<byte> s = f.Row(p, y, n * T.Size);
                int x = offset;
                if (step == 1 && n >= 8)
                {
                    Vector256<int> a = Vector256.Create(lo), b = Vector256.Create(hi);
                    for (; x <= n - 8; x += 8)
                    {
                        var v = T.Load8(s, x);
                        (a, b) = (Vector256.Min(a, v), Vector256.Max(b, v));
                    }
                    for (int i = 0; i < 8; i++) (lo, hi) = (Math.Min(lo, a[i]), Math.Max(hi, b[i]));
                }
                for (; x < n; x += step)
                {
                    int v = T.Get(s, x);
                    if (v < lo) lo = v;
                    if (v > hi) hi = v;
                }
            }
            (_min[c], _max[c]) = (lo, hi);
        }
    }

    private void Tables()
    {
        Span<float> lo = stackalloc float[3], hi = stackalloc float[3];
        int at = (int)(_frames % _length), count = (int)Math.Min(_frames + 1, _length);
        for (int c = 0; c < 6; c++)
        {
            ref ushort h = ref _history[(long)c * _length + at];
            if (_frames >= _length) _sums[c] -= h;
            h = (ushort)(c < 3 ? _min[c] : _max[c - 3]);
            _sums[c] += h;
            if (c < 3) lo[c] = _sums[c] / (float)count;
            else hi[c - 3] = _sums[c] / (float)count;
        }
        float low = Math.Min(Math.Min(lo[0], lo[1]), lo[2]), high = Math.Max(Math.Max(hi[0], hi[1]), hi[2]), k = Options.F("independence"), strength = Options.F("strength");
        for (int c = 0; c < 3; c++)
        {
            float a = lo[c] * k + low * (1f - k), b = hi[c] * k + high * (1f - k);
            float x = _black[c] * strength + _min[c] * (1f - strength), y = _white[c] * strength + _max[c] * (1f - strength);
            var t = _lut[c].AsSpan(_min[c]..(_max[c] + 1));
            if (a == b) { t.Fill((ushort)(int)x); continue; }
            float scale = (y - x) / (b - a);
            for (int i = 0; i < t.Length; i++) t[i] = (ushort)MathUtil.ClipUIntP2((int)((_min[c] + i - a) * scale + x + 0.5f), Depth);
        }
    }

    private void Apply<T>(Frame f) where T : struct, IPix
    {
        for (int c = 0; c < 3; c++)
        {
            var (p, offset, step) = Place(c);
            var t = _lut[c].AsSpan(0, 65536);
            for (int y = 0; y < In.Height; y++)
            {
                var r = f.Row(p, y, In.Width * step * T.Size);
                for (int x = offset; x < In.Width * step; x += step) T.Put(r, x, t[T.Get(r, x)]);
            }
        }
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

/// <summary>greyedge. The reference applies the correction to width*height consecutive bytes, so that it stops early when lines have padding; the port corrects the whole picture.</summary>
public sealed class GreyEdgeFilter : VideoFilter
{
    private readonly double[][] _gauss = new double[3][];
    private readonly double[][] _data = [[], [], [], []];
    private readonly double[] _white = new double[3];
    private double[] _line = [];
    private int _size;

    protected internal override void ConfigureInput(Link l)
    {
        double sigma = Options.D("sigma");
        int order = Options.I("difford");
        if (Math.Floor(3.0 * sigma + 0.5) == 0 && order != 0) throw Invalid("floor(3 * sigma) must be > 0 when difford > 0.");
        _size = (int)(2 * Math.Floor(3.0 * sigma + 0.5) + 1);
        int n = _size, middle = n >> 2;
        for (int i = 0; i <= order; i++) _gauss[i] = new double[n];
        double sum = 0;
        var g = _gauss[0];
        if (sigma == 0) g[0] = 1;
        else
        {
            for (int i = 0; i < n; i++) sum += g[i] = Math.Exp(-((double)(i - middle) * (i - middle)) / (2 * sigma * sigma)) / (Math.Sqrt(2 * Math.PI) * sigma);
            for (int i = 0; i < n; i++) g[i] /= sum;
        }
        if (order > 0)
        {
            sum = 0;
            var a = _gauss[1];
            for (int i = 0; i < n; i++)
            {
                a[i] = -((i - middle) / (sigma * sigma)) * g[i];
                sum += a[i] * (i - middle);
            }
            for (int i = 0; i < n; i++) a[i] /= sum;
        }
        if (order > 1)
        {
            sum = 0;
            double sum2 = 0;
            var a = _gauss[2];
            for (int i = 0; i < n; i++)
            {
                a[i] = ((double)(i - middle) * (i - middle) / Math.Pow(sigma, 4) - 1 / (sigma * sigma)) * g[i];
                sum += a[i];
            }
            for (int i = 0; i < n; i++)
            {
                a[i] -= sum / n;
                sum2 += 0.5 * (i - middle) * (i - middle) * a[i];
            }
            for (int i = 0; i < n; i++) a[i] /= sum2;
        }
        for (int i = 0; i <= order + 1; i++) _data[i] = new double[l.Width * l.Height];
        _line = new double[l.Width + n];
    }

    private static void Accumulate(ReadOnlySpan<double> s, Span<double> d, double k)
    {
        int x = 0;
        var v = Vector256.Create(k);
        for (; x <= d.Length - 4; x += 4) (Vector256.Create((ReadOnlySpan<double>)d[x..]) + Vector256.Create(s[x..]) * v).CopyTo(d[x..]);
        for (; x < d.Length; x++) d[x] += s[x] * k;
    }

    /// <summary>One pass; the terms are added in the order of the filter.</summary>
    private void Horizontal(Frame f, int p, int order, double[] dst, int w, int h)
    {
        var g = _gauss[order];
        int middle = g.Length >> 2;
        var line = _line.AsSpan(0, w + g.Length - 1);
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(p, y, w);
            for (int x = 0; x < line.Length; x++) line[x] = s[Math.Clamp(x - middle, 0, w - 1)];
            var d = dst.AsSpan(y * w, w);
            d.Clear();
            for (int i = 0; i < g.Length; i++) Accumulate(line.Slice(i, w), d, g[i]);
        }
    }

    private void Vertical(double[] src, int order, double[] dst, int w, int h)
    {
        var g = _gauss[order];
        int middle = g.Length >> 2;
        for (int y = 0; y < h; y++)
        {
            var d = dst.AsSpan(y * w, w);
            d.Clear();
            for (int i = 0; i < g.Length; i++) Accumulate(src.AsSpan(Math.Clamp(y + i - middle, 0, h - 1) * w, w), d, g[i]);
        }
    }

    private double Estimate(Frame f, int p)
    {
        int w = PlaneW(p), h = PlaneH(p), order = Options.I("difford"), norm = Options.I("minknorm");
        double[] t = _data[0], dx = _data[1], dy = _data[2];
        void Both(int a, int b, double[] d)
        {
            Horizontal(f, p, a, t, w, h);
            Vertical(t, b, d, w, h);
        }
        if (order == 0 && Options.D("sigma") == 0) Horizontal(f, p, 0, dx, w, h);
        else if (order == 0) Both(0, 0, dx);
        else
        {
            Both(order, 0, dx);
            Both(0, order, dy);
            if (order == 2) Both(1, 1, _data[3]);
            for (int i = 0; i < w * h; i++)
                dx[i] = Math.Sqrt(order == 1 ? dx[i] * dx[i] + dy[i] * dy[i] : dx[i] * dx[i] + 4 * (_data[3][i] * _data[3][i]) + dy[i] * dy[i]);
        }
        double r = 0;
        // the reference keeps its result in place of the first value
        dx[0] = 0;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(p, y, w);
            ReadOnlySpan<double> d = dx.AsSpan(y * w, w);
            if (norm == 0) for (int x = 0; x < w; x++) r = Math.Max(r, s[x] < 255 ? Math.Abs(d[x]) : 0);
            else if (norm == 1) for (int x = 0; x < w; x++) r += s[x] < 255 ? Math.Abs(d[x] / 255.0) : 0;
            else for (int x = 0; x < w; x++) r += s[x] < 255 ? Math.Pow(Math.Abs(d[x] / 255.0), norm) : 0;
        }
        return norm == 0 ? r : Math.Pow(r, 1.0 / norm);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var l = _white;
        for (int p = 0; p < 3; p++) l[p] = Estimate(f, p);
        double abs = Math.Pow(l[0] * l[0] + l[1] * l[1] + l[2] * l[2], 0.5);
        MakeWritable(f);
        Span<byte> t = stackalloc byte[256];
        for (int p = 0; p < 3; p++)
        {
            double k = abs == 0 ? 1 : l[p] / abs;
            if (k == 0) k = 1;
            for (int i = 0; i < 256; i++) t[i] = MathUtil.ClipUInt8(ToInt32(i / (k * 1.73205080757) + 0.5));
            for (int y = 0; y < PlaneH(p); y++) foreach (ref byte b in f.Row(p, y, PlaneW(p))) b = t[b];
        }
        Send(0, f);
    }
}
