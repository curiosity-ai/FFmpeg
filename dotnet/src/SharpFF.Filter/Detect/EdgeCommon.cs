// Port of libavfilter/edge_common.c, edge_template.c, vf_edgedetect.c and vf_blurdetect.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>Canny edge detection steps on planes stored without gaps.</summary>
internal static class Edges
{
    public const sbyte Up45 = 0, Down45 = 1, Horizontal = 2, Vertical = 3;

    private static sbyte Direction(int gx, int gy)
    {
        if (gx == 0) return Vertical;
        if (gx < 0) (gx, gy) = (-gx, -gy);
        gy *= 1 << 16;
        int t1 = 27146 * gx, t3 = unchecked(158218 * gx);
        if (gy > -t3 && gy < -t1) return Up45;
        if (gy > -t1 && gy < t1) return Horizontal;
        return gy > t1 && gy < t3 ? Down45 : Vertical;
    }

    /// <summary>ff_gaussian_blur: 5x5, sigma 1.4; step is the distance of two samples in the source.</summary>
    public static void Blur<T>(int w, int h, Span<byte> dst, Frame src, int plane, int step = 1) where T : struct, IPix
    {
        int n = w * T.Size;
        for (int y = 0; y < h; y++)
        {
            var d = dst.Slice(y * n, n);
            ReadOnlySpan<byte> r2 = src.Row(plane, y, step * n);
            if (y < 2 || y >= h - 2) { r2[..n].CopyTo(d); continue; }
            ReadOnlySpan<byte> r0 = src.Row(plane, y - 2, step * n), r1 = src.Row(plane, y - 1, step * n), r3 = src.Row(plane, y + 1, step * n), r4 = src.Row(plane, y + 2, step * n);
            int x = 0;
            for (; x < Math.Min(w, 2); x++) T.Put(d, x, T.Get(r2, x * step));
            if (T.Size == 1 && step == 1 && Avx2.IsSupported) x = BlurRow(d, r0, r1, r2, r3, r4, x, w - 2);
            for (; x < w - 2; x++)
            {
                int i = x * step, a = i - 2 * step, b = i - step, c = i + step, e = i + 2 * step;
                T.Put(d, x, ((T.Get(r0, a) + T.Get(r4, a) + T.Get(r0, e) + T.Get(r4, e)) * 2 + (T.Get(r0, b) + T.Get(r4, b) + T.Get(r0, c) + T.Get(r4, c)) * 4 + (T.Get(r0, i) + T.Get(r4, i)) * 5
                    + (T.Get(r1, a) + T.Get(r3, a) + T.Get(r1, e) + T.Get(r3, e)) * 4 + (T.Get(r1, b) + T.Get(r3, b) + T.Get(r1, c) + T.Get(r3, c)) * 9 + (T.Get(r1, i) + T.Get(r3, i)) * 12
                    + (T.Get(r2, a) + T.Get(r2, e)) * 5 + (T.Get(r2, b) + T.Get(r2, c)) * 12 + T.Get(r2, i) * 15) / 159);
            }
            for (; x < w; x++) T.Put(d, x, T.Get(r2, x * step));
        }
    }

    private static Vector256<ushort> W(ReadOnlySpan<byte> s, int x) => Avx2.ConvertToVector256Int16(Vector128.Create(s.Slice(x, 16))).AsUInt16();

    private static int BlurRow(Span<byte> d, ReadOnlySpan<byte> r0, ReadOnlySpan<byte> r1, ReadOnlySpan<byte> r2, ReadOnlySpan<byte> r3, ReadOnlySpan<byte> r4, int x, int end)
    {
        // sums reach 159 * 255 < 65536; x / 159 == x * 52759 >> 23 in that range
        var mul = Vector256.Create((ushort)52759);
        var (k9, k12, k5, k15) = (Vector256.Create((ushort)9), Vector256.Create((ushort)12), Vector256.Create((ushort)5), Vector256.Create((ushort)15));
        for (; x <= end - 16; x += 16)
        {
            var s = (W(r0, x - 2) + W(r4, x - 2) + W(r0, x + 2) + W(r4, x + 2) << 1) + (W(r0, x - 1) + W(r4, x - 1) + W(r0, x + 1) + W(r4, x + 1) + W(r1, x - 2) + W(r3, x - 2) + W(r1, x + 2) + W(r3, x + 2) << 2)
                + (W(r0, x) + W(r4, x) + W(r2, x - 2) + W(r2, x + 2)) * k5 + (W(r1, x - 1) + W(r3, x - 1) + W(r1, x + 1) + W(r3, x + 1)) * k9
                + (W(r1, x) + W(r3, x) + W(r2, x - 1) + W(r2, x + 1)) * k12 + W(r2, x) * k15;
            var q = Avx2.MultiplyHigh(s, mul) >> 7;
            Vector128.Narrow(q.GetLower(), q.GetUpper()).CopyTo(d[x..]);
        }
        return x;
    }

    /// <summary>ff_sobel. The 16-bit version of C steps the gradient rows by half their length.</summary>
    public static void Sobel<T>(int w, int h, Span<ushort> dst, Span<sbyte> dir, ReadOnlySpan<byte> src, int step = 1) where T : struct, IPix
    {
        int n = w * step * T.Size;
        for (int y = 1; y < h - 1; y++)
        {
            ReadOnlySpan<byte> a = src.Slice((y - 1) * n, n), b = src.Slice(y * n, n), c = src.Slice((y + 1) * n, n);
            var d = dst.Slice(y * (w / T.Size), w);
            var q = dir.Slice(y * w, w);
            for (int x = 1; x < w - 1; x++)
            {
                int l = (x - 1) * step, r = (x + 1) * step, m = x * step;
                int gx = -T.Get(a, l) + T.Get(a, r) - 2 * T.Get(b, l) + 2 * T.Get(b, r) - T.Get(c, l) + T.Get(c, r);
                int gy = -T.Get(a, l) + T.Get(c, l) - 2 * T.Get(a, m) + 2 * T.Get(c, m) - T.Get(a, r) + T.Get(c, r);
                d[x] = (ushort)(Math.Abs(gx) + Math.Abs(gy));
                q[x] = Direction(gx, gy);
            }
        }
    }

    public static void NonMaximumSuppression(int w, int h, Span<byte> dst, ReadOnlySpan<sbyte> dir, ReadOnlySpan<ushort> src)
    {
        for (int y = 1; y < h - 1; y++)
            for (int x = 1, i = y * w + 1; x < w - 1; x++, i++)
            {
                int o = dir[i] switch { Up45 => w - 1, Down45 => -w - 1, Horizontal => -1, _ => -w }, v = src[i];
                if (v > src[i + o] && v > src[i - o]) dst[i] = (byte)Math.Min(v, 255);
            }
    }

    /// <summary>ff_double_threshold; source and destination may be the same.</summary>
    public static void DoubleThreshold(int low, int high, int w, int h, Span<byte> dst, int dstStride, ReadOnlySpan<byte> src)
    {
        for (int y = 0; y < h; y++)
            for (int x = 0, i = y * w; x < w; x++, i++)
            {
                int v = src[i];
                if (v <= high && (x == 0 || x == w - 1 || y == 0 || y == h - 1 || v <= low || !(src[i - w - 1] > high || src[i - w] > high || src[i - w + 1] > high || src[i - 1] > high
                    || src[i + 1] > high || src[i + w - 1] > high || src[i + w] > high || src[i + w + 1] > high))) v = 0;
                dst[y * dstStride + x] = (byte)v;
            }
    }
}

public sealed class EdgeDetectFilter : VideoFilter
{
    private int _low, _high, _mode, _planes;
    private byte[] _tmp = [];
    private readonly ushort[][] _gradients = new ushort[3][];
    private sbyte[] _dir = [];

    protected internal override void Init()
    {
        _low = (byte)(Options.D("low") * 255.0 + .5);
        _high = (byte)(Options.D("high") * 255.0 + .5);
        (_mode, _planes) = (Options.I("mode"), Options.I("planes"));
    }

    protected internal override void QueryFormats() => SetFormats(List("edgedetect." + _mode switch { 0 => "wires", 1 => "colormix", _ => "canny" } + "_pix_fmts"));

    protected internal override void ConfigureInput(Link l)
    {
        int n = l.Width * l.Height;
        (_tmp, _dir) = (new byte[n], new sbyte[n]);
        // the borders are never written and must stay 0, so each plane has its own array
        for (int p = 0; p < 3; p++) _gradients[p] = new ushort[PlaneW(l, p) * PlaneH(l, p)];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        bool mix = _mode == 1;
        var o = mix ? NewLike(f) : f;
        if (!mix) MakeWritable(f);
        for (int p = 0; p < (In.PixelFormat == PixelFormat.Gray ? 1 : 3); p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            if ((_planes >> p & 1) == 0)
            {
                if (mix) CopyPlane(o, p, f, p, w, h);
                continue;
            }
            Edges.Blur<U8>(w, h, _tmp, f, p);
            Edges.Sobel<U8>(w, h, _gradients[p], _dir, _tmp);
            Array.Clear(_tmp, 0, w * h);
            Edges.NonMaximumSuppression(w, h, _tmp, _dir, _gradients[p]);
            Edges.DoubleThreshold(_low, _high, w, h, o.Data(p), o.Stride(p), _tmp);
            if (!mix) continue;
            for (int y = 0; y < h; y++)
            {
                var d = o.Row(p, y, w);
                var s = f.Row(p, y, w);
                for (int x = 0; x < d.Length; x++) d[x] = (byte)(d[x] + s[x] >> 1);
            }
        }
        if (mix) Graph.Recycle(f);
        Send(0, o);
    }
}

public sealed class BlurDetectFilter : VideoFilter
{
    private int _low, _high, _radius, _percent, _bw, _bh, _planes;
    private double _total;
    private long _frames;
    private float[] _blocks = [];
    private byte[] _blur = [], _tmp = [];
    private ushort[] _gradients = [];
    private sbyte[] _dir = [];

    protected internal override void Init()
    {
        _low = (byte)(Options.F("low") * 255.0 + .5);
        _high = (byte)(Options.F("high") * 255.0 + .5);
        (_radius, _percent, _bw, _bh, _planes) = (Options.I("radius"), Options.I("block_pct"), Options.I("block_width"), Options.I("block_height"), Options.I("planes"));
    }

    protected internal override void ConfigureInput(Link l)
    {
        if (_bw < 1 || _bh < 1) (_bw, _bh) = (l.Width, l.Height);
        int n = l.Width * l.Height, sx = l.Desc.Log2ChromaW, sy = l.Desc.Log2ChromaH;
        (_blur, _tmp, _gradients, _dir) = (new byte[n], new byte[n], new ushort[n], new sbyte[n]);
        _blocks = new float[Math.Max(l.Width / _bw, PlaneW(l, 1) / MathUtil.CeilRShift(_bw, sx)) * Math.Max(l.Height / _bh, PlaneH(l, 1) / MathUtil.CeilRShift(_bh, sy))];
    }

    private float EdgeWidth(int i, int j, int dir, int w, int h)
    {
        var (dx, dy) = dir switch { Edges.Horizontal => (1, 0), Edges.Vertical => (0, 1), Edges.Up45 => (1, -1), _ => (1, 1) };
        var s = _blur;
        int step = dy * w + dx, at = j * w + i, sign = s[at] > s[at - step] ? 1 : -1, total = 0;
        for (int side = -1; side <= 1; side += 2)
        {
            int k = 0;
            for (; k < _radius; k++)
            {
                int x = i + side * (k + 1) * dx, y = j + side * (k + 1) * dy;
                if (x < 0 || x >= w || y < 0 || y >= h) return 0;
                int p2 = at + side * (k + 1) * step, t = (s[p2 - side * step] - s[p2]) * sign;
                if (side < 0 ? t <= 0 : t >= 0) break;
            }
            total += k;
        }
        float width = total;
        return dir is Edges.Up45 or Edges.Down45 ? (float)(width * 0.7) : width;
    }

    private float Calculate(int w, int h, int sx, int sy)
    {
        int bw = MathUtil.CeilRShift(_bw, sx), bh = MathUtil.CeilRShift(_bh, sy), n = 0;
        for (int by = 0; by < h / bh; by++)
            for (int bx = 0; bx < w / bw; bx++)
            {
                double sum = 0;
                int count = 0;
                for (int j = by * bh; j < (by + 1) * bh; j++)
                    for (int i = bx * bw; i < (bx + 1) * bw; i++)
                    {
                        if (_tmp[j * w + i] == 0) continue;
                        float e = EdgeWidth(i, j, _dir[j * w + i], w, h);
                        if (!(e > 0.001)) continue;
                        count++;
                        sum += e;
                    }
                if (sum >= 2 && count != 0) _blocks[n++] = (float)(sum / count);
            }
        Array.Sort(_blocks, 0, n);
        n = (int)((n * (long)_percent + 99) / 100);
        float total = 0;
        for (int i = 0; i < n; i++) total += _blocks[i];
        return total / n;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        float blur = 0;
        int planes = 0;
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            if ((_planes >> p & 1) == 0) continue;
            planes++;
            int w = PlaneW(p), h = PlaneH(p);
            Edges.Blur<U8>(w, h, _blur, f, p);
            Edges.Sobel<U8>(w, h, _gradients, _dir, _blur);
            Array.Clear(_tmp);
            Edges.NonMaximumSuppression(w, h, _tmp, _dir, _gradients);
            Edges.DoubleThreshold(_low, _high, w, h, _tmp, w, _tmp);
            blur += Calculate(w, h, p is 1 or 2 ? In.Desc.Log2ChromaW : 0, p is 1 or 2 ? In.Desc.Log2ChromaH : 0);
        }
        if (planes > 0) blur /= planes;
        _total += blur;
        Meta(f, "lavfi.blur", CFloat(blur));
        _frames = In.FrameCount + 1;
        Send(0, f);
    }

    public override void Dispose()
    {
        if (_frames > 0 && WantInfo) Info(Inv($"blur mean: {_total / _frames:F7}"));
    }
}
