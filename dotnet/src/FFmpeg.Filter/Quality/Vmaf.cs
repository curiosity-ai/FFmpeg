// Port of libavfilter/vf_siti.c, vf_vif.c and vf_vmafmotion.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public sealed class SitiFilter : VideoFilter
{
    private int[] _cur = [], _prev = [];
    private float[] _m = [];
    private float _maxSi, _maxTi, _minSi, _minTi, _sumSi, _sumTi;
    private long _count;

    protected internal override void ConfigureInput(Link l)
    {
        (_cur, _prev) = (new int[l.Width * l.Height], new int[l.Width * l.Height]);
        _m = new float[l.Width * l.Height + 8];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int w = In.Width, h = In.Height;
        bool full = f.ColorRange == ColorRange.Unspecified ? f.PixelFormat is PixelFormat.Yuvj420p or PixelFormat.Yuvj422p : f.ColorRange == ColorRange.Jpeg;
        int factor = Depth <= 8 ? 1 : 4, shift = 16 * factor, limit = 235 * factor - shift, top = 256 * factor - 1;
        _count++;
        for (int y = 0; y < h; y++)
        {
            var d = _cur.AsSpan(y * w, w);
            if (Depth <= 8) Pix.Load<U8>(f.Row(0, y, w), d);
            else Pix.Load<U16>(f.Row(0, y, 2 * w), d);
            if (!full) for (int x = 0; x < d.Length; x++) d[x] = top * Math.Clamp(d[x] - shift, 0, limit) / limit & 0xffff;
        }
        for (int y = 1; y < h - 1; y++)
        {
            if (w < 3) break;
            ReadOnlySpan<int> a = _cur.AsSpan((y - 1) * w, w), b = _cur.AsSpan(y * w, w), c = _cur.AsSpan((y + 1) * w, w);
            var d = _m.AsSpan((y - 1) * (w - 2), w - 2);
            int x = 0;
            for (; x <= d.Length - 8; x += 8)
            {
                Vector256<int> a0 = Vector256.Create(a[x..]), a1 = Vector256.Create(a[(x + 1)..]), a2 = Vector256.Create(a[(x + 2)..]), b0 = Vector256.Create(b[x..]), b2 = Vector256.Create(b[(x + 2)..]);
                Vector256<int> c0 = Vector256.Create(c[x..]), c1 = Vector256.Create(c[(x + 1)..]), c2 = Vector256.Create(c[(x + 2)..]);
                Vector256<int> gx = a0 - a2 + ((b0 - b2) << 1) + c0 - c2, gy = a0 + (a1 << 1) + a2 - c0 - (c1 << 1) - c2, sq = gx * gx + gy * gy;
                Vector256.Narrow(Vector256.Sqrt(Vector256.ConvertToDouble(Vector256.WidenLower(sq))), Vector256.Sqrt(Vector256.ConvertToDouble(Vector256.WidenUpper(sq)))).CopyTo(d[x..]);
            }
            for (; x < d.Length; x++)
            {
                int gx = a[x] - a[x + 2] + 2 * (b[x] - b[x + 2]) + c[x] - c[x + 2], gy = a[x] + 2 * a[x + 1] + a[x + 2] - c[x] - 2 * c[x + 1] - c[x + 2];
                d[x] = (float)Math.Sqrt((double)gx * gx + (double)gy * gy);
            }
        }
        float si = Deviation((w - 2) * (h - 2));
        for (int i = 0; i < _cur.Length; i++) _m[i] = _count > 1 ? _cur[i] - _prev[i] : 0;
        float ti = Deviation(w * h);
        (_cur, _prev) = (_prev, _cur);
        _maxSi = Math.Max(si, _maxSi);
        _maxTi = Math.Max(ti, _maxTi);
        _sumSi += si;
        _sumTi += ti;
        _minSi = _count == 1 ? si : Math.Min(si, _minSi);
        _minTi = _count == 1 ? ti : Math.Min(ti, _minTi);
        Meta(f, "lavfi.siti.si", CFloat(si, 2));
        Meta(f, "lavfi.siti.ti", CFloat(ti, 2));
        Send(0, f);
    }

    private float Deviation(int size)
    {
        var v = _m.AsSpan(0, Math.Max(size, 0));
        double mean = 0, sum = 0;
        int x = 0;
        var t = Vector256<double>.Zero;
        for (; x <= v.Length - 8; x += 8)
        {
            var (l, h) = Vector256.Widen(Vector256.Create((ReadOnlySpan<float>)v.Slice(x, 8)));
            t += l + h;
        }
        mean = Vector256.Sum(t);
        for (; x < v.Length; x++) mean += v[x];
        mean /= size;
        (x, t) = (0, Vector256<double>.Zero);
        var m = Vector256.Create(mean);
        for (; x <= v.Length - 8; x += 8)
        {
            var (l, h) = Vector256.Widen(Vector256.Create((ReadOnlySpan<float>)v.Slice(x, 8)));
            var d = Vector256.Narrow(l - m, h - m);
            (l, h) = Vector256.Widen(d * d);
            t += l + h;
        }
        sum = Vector256.Sum(t);
        for (; x < v.Length; x++)
        {
            float d = (float)(v[x] - mean);
            sum += d * d;
        }
        return (float)Math.Sqrt(sum / size);
    }

    public override void Dispose()
    {
        if (Options.B("print_summary"))
            Info($"SITI Summary:\nTotal frames: {_count}\n\nSpatial Information:\nAverage: {CFloat(_sumSi / _count)}\nMax: {CFloat(_maxSi)}\nMin: {CFloat(_minSi)}\n\nTemporal Information:\nAverage: {CFloat(_sumTi / _count)}\nMax: {CFloat(_maxTi)}\nMin: {CFloat(_minTi)}");
        _count = 0;
    }
}

public sealed class VifFilter : CompareFilter
{
    private static readonly float[][] s_filters =
    [
        [
            0.00745626912f, 0.0142655009f, 0.0250313189f, 0.0402820669f, 0.0594526194f, 0.0804751068f, 0.0999041125f, 0.113746084f, 0.118773937f,
            0.113746084f, 0.0999041125f, 0.0804751068f, 0.0594526194f, 0.0402820669f, 0.0250313189f, 0.0142655009f, 0.00745626912f,
        ],
        [0.0189780835f, 0.0558981746f, 0.120920904f, 0.192116052f, 0.224173605f, 0.192116052f, 0.120920904f, 0.0558981746f, 0.0189780835f],
        [0.054488685f, 0.244201347f, 0.402619958f, 0.244201347f, 0.054488685f],
        [0.166378498f, 0.667243004f, 0.166378498f],
    ];

    private readonly float[][] _buf = new float[13][];
    private float[] _ref = [], _main = [], _tmp = [];
    private readonly double[] _sum = new double[4], _min = new double[4], _max = new double[4];
    private readonly float[] _score = new float[4];
    private static readonly string[] s_keys = ["lavfi.vif.scale.0", "lavfi.vif.scale.1", "lavfi.vif.scale.2", "lavfi.vif.scale.3"];

    protected internal override void ConfigureOutput(Link o)
    {
        CheckSize();
        // the C code reads outside of its buffers
        if (In.Width < 16 || In.Height < 16) throw FFmpegException.NotSupported("vif of pictures smaller than 16x16");
        int n = In.Width * In.Height;
        for (int i = 0; i < _buf.Length; i++) _buf[i] = new float[n];
        (_ref, _main, _tmp) = (new float[n], new float[n], new float[In.Width + 32]);
        Array.Fill(_min, double.MaxValue);
        Array.Fill(_max, -double.MaxValue);
        ConfigureAll(SyncExtend.Stop, SyncExtend.Stop);
        Sync[0].Sync = 2;
        Sync.Configure(null);
    }

    private void Offset(Frame f, float[] d)
    {
        float factor = 1f / (1 << (Depth - 8));
        int w = In.Width;
        for (int y = 0; y < In.Height; y++)
        {
            var s = f.Row(0, y, Depth <= 8 ? w : 2 * w);
            var t = d.AsSpan(y * w, w);
            if (Depth <= 8) for (int x = 0; x < t.Length; x++) t[x] = s[x] * factor - 128f;
            else for (int x = 0; x < t.Length; x++) t[x] = U16.Get(s, x) * factor - 128f;
        }
    }

    private void Filter1d(float[] filter, ReadOnlySpan<float> src, Span<float> dst, int w, int h)
    {
        int r = filter.Length / 2;
        var tmp = _tmp.AsSpan(0, w + 2 * r + 8);
        for (int y = 0; y < h; y++)
        {
            var mid = tmp[r..];
            int x = 0;
            for (; x <= w - 8; x += 8)
            {
                var s = Vector256<float>.Zero;
                for (int i = 0; i < filter.Length; i++) s += filter[i] * Vector256.Create(src.Slice(Mirror(y - r + i, h - 1) * w + x, 8));
                s.CopyTo(mid[x..]);
            }
            for (; x < w; x++)
            {
                float s = 0;
                for (int i = 0; i < filter.Length; i++) s += filter[i] * src[Mirror(y - r + i, h - 1) * w + x];
                mid[x] = s;
            }
            for (int i = 1; i <= r; i++)
            {
                tmp[r - i] = mid[Mirror(-i, w - 1)];
                mid[w - 1 + i] = mid[Mirror(w - 1 + i, w - 1)];
            }
            var d = dst.Slice(y * w, w);
            for (x = 0; x <= w - 8; x += 8)
            {
                var s = Vector256<float>.Zero;
                for (int i = 0; i < filter.Length; i++) s += filter[i] * Vector256.Create((ReadOnlySpan<float>)tmp.Slice(x + i, 8));
                s.CopyTo(d[x..]);
            }
            for (; x < w; x++)
            {
                float s = 0;
                for (int i = 0; i < filter.Length; i++) s += filter[i] * tmp[x + i];
                d[x] = s;
            }
        }
    }

    private static int Mirror(int x, int w)
    {
        if (w == 0) return 0;
        while ((uint)x > (uint)w)
        {
            x = -x;
            if (x < 0) x += 2 * w;
        }
        return x;
    }

    private static void Half(ReadOnlySpan<float> s, Span<float> d, int w, int h)
    {
        for (int y = 0; y < h / 2; y++)
            for (int x = 0; x < w / 2; x++) d[y * (w / 2) + x] = s[2 * y * w + 2 * x];
    }

    private static void Products(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> aa, Span<float> bb, Span<float> ab)
    {
        System.Numerics.Tensors.TensorPrimitives.Multiply(a, a, aa);
        System.Numerics.Tensors.TensorPrimitives.Multiply(b, b, bb);
        System.Numerics.Tensors.TensorPrimitives.Multiply(a, b, ab);
    }

    private (float Num, float Den) Statistic(int w, int h)
    {
        const float eps = 1.0e-10f, nsq = 2;
        float num = 0, den = 0;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<float> m1 = _buf[7].AsSpan(y * w, w), m2 = _buf[8].AsSpan(y * w, w), m12 = _buf[9].AsSpan(y * w, w), xx = _buf[10].AsSpan(y * w, w), yy = _buf[11].AsSpan(y * w, w), xy = _buf[12].AsSpan(y * w, w);
            float rowNum = 0, rowDen = 0;
            for (int x = 0; x < w; x++)
            {
                float s1 = xx[x] - m1[x], s2 = yy[x] - m2[x], s12 = xy[x] - m12[x];
                s1 = s1 > 0 ? s1 : 0;
                s2 = s2 > 0 ? s2 : 0;
                s12 = s12 > 0 ? s12 : 0;
                float g = s12 / (s1 + eps), sv = s2 - g * s12;
                if (s1 < eps) (g, sv, s1) = (0, s2, 0);
                if (s2 < eps) (g, sv) = (0, 0);
                if (g < 0) (sv, g) = (s2, 0);
                sv = sv > eps ? sv : eps;
                g = g > 100f ? 100f : g;
                float n = MathF.Log2(1f + g * g * s1 / (sv + nsq)), d = MathF.Log2(1f + s1 / nsq);
                if (float.IsNaN(d)) n = d = 1;
                rowNum += n;
                rowDen += d;
            }
            num += rowNum;
            den += rowDen;
        }
        return (num, den);
    }

    protected override void Compare(Frame f, Frame r)
    {
        Offset(r, _ref);
        Offset(f, _main);
        var b = _buf;
        float[] a = _ref, m = _main;
        int w = In.Width, h = In.Height;
        for (int scale = 0; scale < 4; scale++)
        {
            float[] filter = s_filters[scale];
            if (scale > 0)
            {
                Filter1d(filter, a, b[5], w, h);
                Filter1d(filter, m, b[6], w, h);
                Half(b[5], b[0], w, h);
                Half(b[6], b[1], w, h);
                (w, h, a, m) = (w / 2, h / 2, b[0], b[1]);
            }
            int n = w * h;
            Filter1d(filter, a, b[5], w, h);
            Filter1d(filter, m, b[6], w, h);
            Products(b[5].AsSpan(0, n), b[6].AsSpan(0, n), b[7], b[8], b[9]);
            Products(a.AsSpan(0, n), m.AsSpan(0, n), b[2], b[3], b[4]);
            Filter1d(filter, b[2], b[10], w, h);
            Filter1d(filter, b[3], b[11], w, h);
            Filter1d(filter, b[4], b[12], w, h);
            var (num, den) = Statistic(w, h);
            _score[scale] = den <= 1.1920929e-07f ? 1 : num / den;
        }
        for (int i = 0; i < 4; i++)
        {
            Meta(f, s_keys[i], CFloat(_score[i]));
            _min[i] = Math.Min(_min[i], _score[i]);
            _max[i] = Math.Max(_max[i], _score[i]);
            _sum[i] += _score[i];
        }
        Count++;
    }

    protected override void Summary()
    {
        for (int i = 0; i < 4; i++) Info($"VIF scale={i} average:{CFloat(_sum[i] / Count)} min:{CFloat(_min[i])}: max:{CFloat(_max[i])}");
    }
}

public sealed class VmafMotionFilter : VideoFilter
{
    private StatsFile? _stats;
    private readonly int[] _filter = [1785, 8002, 13193, 8002, 1785];
    private byte[] _tmp = [], _cur = [], _prev = [];
    private double _sum;
    private long _count;

    protected internal override void Init() => _stats = StatsFile.Open(Options.Str("stats_file"));

    protected internal override void QueryFormats() => SetFormats(FormatLists.Where(static d =>
        (d.Flags & (PixFmtFlags.Rgb | PixFmtFlags.HwAccel | PixFmtFlags.Bitstream | PixFmtFlags.Palette)) == 0 && (d.Has(PixFmtFlags.Planar) || d.NbComponents == 1)
        && (!d.Has(PixFmtFlags.BigEndian) || d.Comp[0].Depth == 8) && d.Comp[0].Depth is 8 or 10));

    protected internal override void ConfigureInput(Link l)
    {
        if (l.Width < 3 || l.Height < 3) throw Invalid("the video is too small");
        int n = 2 * l.Width * l.Height;
        (_tmp, _cur, _prev) = (new byte[2 * l.Width + 32], new byte[n], new byte[n]);
    }

    private static int Tap(int x, int n)
    {
        x = Math.Abs(x);
        return x >= n ? 2 * n - 1 - x : x;
    }

    private void Blur<T>(Frame f, int w, int h, int bits) where T : struct, IPix
    {
        Vector256<int> k0 = Pix.Factor(_filter[0]), k1 = Pix.Factor(_filter[1]), k2 = Pix.Factor(_filter[2]);
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> a = f.Row(0, Tap(y - 2, h), w * T.Size), b = f.Row(0, Tap(y - 1, h), w * T.Size), c = f.Row(0, y, w * T.Size), d = f.Row(0, Tap(y + 1, h), w * T.Size), e = f.Row(0, Tap(y + 2, h), w * T.Size);
            var t = _tmp.AsSpan(4, 2 * w);
            int x = 0;
            for (; x <= w - 8; x += 8)
                U16.Store8(t, x, (Pix.Mul(T.Load8(a, x) + T.Load8(e, x), k0) + Pix.Mul(T.Load8(b, x) + T.Load8(d, x), k1) + Pix.Mul(T.Load8(c, x), k2)) >> bits);
            for (; x < w; x++) U16.Put(t, x, ((T.Get(a, x) + T.Get(e, x)) * _filter[0] + (T.Get(b, x) + T.Get(d, x)) * _filter[1] + T.Get(c, x) * _filter[2]) >> bits);
            ReadOnlySpan<byte> all = _tmp;
            U16.Put(_tmp, 0, U16.Get(all, 2 + 2));
            U16.Put(_tmp, 1, U16.Get(all, 2 + 1));
            U16.Put(_tmp, 2 + w, U16.Get(all, 2 + w - 1));
            U16.Put(_tmp, 3 + w, U16.Get(all, 2 + w - 2));
            var o = _cur.AsSpan(2 * w * y, 2 * w);
            for (x = 0; x <= w - 8; x += 8)
            {
                Vector256<int> s0 = U16.Load8(all, x), s1 = U16.Load8(all, x + 1), s2 = U16.Load8(all, x + 2), s3 = U16.Load8(all, x + 3), s4 = U16.Load8(all, x + 4);
                U16.Store8(o, x, (Pix.Mul(s0, k0) + Pix.Mul(s4, k0) + Pix.Mul(s1, k1) + Pix.Mul(s3, k1) + Pix.Mul(s2, k2)) >> 15);
            }
            for (; x < w; x++) U16.Put(o, x, ((U16.Get(all, x) + U16.Get(all, x + 4)) * _filter[0] + (U16.Get(all, x + 1) + U16.Get(all, x + 3)) * _filter[1] + U16.Get(all, x + 2) * _filter[2]) >> 15);
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int w = In.Width, h = In.Height;
        if (Depth == 8) Blur<U8>(f, w, h, 8);
        else Blur<U16>(f, w, h, 10);
        double score = _count == 0 ? 0 : Pix.Sad(_prev, _cur, true) * 1.0 / (w * h << 7);
        (_cur, _prev) = (_prev, _cur);
        _count++;
        _sum += score;
        Meta(f, "lavfi.vmafmotion.score", CFloat((float)score, 2));
        _stats?.Write($"n:{_count} motion:{CFloat(score, 2)}\n");
        Send(0, f);
    }

    public override void Dispose()
    {
        if (_count > 0) Info($"VMAF Motion avg: {CFloat(_sum / _count, 3)}");
        _count = 0;
        _stats?.Dispose();
        _stats = null;
    }
}
