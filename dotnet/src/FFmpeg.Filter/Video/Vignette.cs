// Port of libavfilter/vf_vignette.c and wavelet97.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Util;
using static FFmpeg.Util.PixelFormat;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    private static void RegisterVignette() =>
        Add("vignette", "angle|a=PI/5 x0=w/2 y0=h/2 mode=forward eval=init dither=1 aspect=1 noise=0.5 decimated=0", static () => new VignetteFilter());
}

public sealed class VignetteFilter : Filter
{
    private static readonly string[] s_vars = ["w", "h", "n", "pts", "r", "t", "tb"];
    private readonly double[] _v = new double[7];
    private Expr _angle = null!, _x0 = null!, _y0 = null!;
    private int _mode;
    private bool _perFrame, _dither, _decimated, _rgb;
    private double _noise, _dmax, _a, _cx, _cy;
    private float _xScale, _yScale;
    private uint _seed;
    private float[] _map = [], _chroma = [];
    private Wavelet97? _wavelet;

    protected override bool GenericTimeline => true;
    protected override bool NeedsWritable => true;
    protected internal override void QueryFormats() => SetFormats(FormatLists.Of(Yuv444p, Yuv422p, Yuv420p, Yuv411p, Yuv410p, Yuv440p, Rgb24, Bgr24, Gray));

    protected internal override void Init()
    {
        _angle = Expr.Parse(Options.Str("angle"), s_vars);
        _x0 = Expr.Parse(Options.Str("x0"), s_vars);
        _y0 = Expr.Parse(Options.Str("y0"), s_vars);
        _mode = Options.Int("mode", 0, 2, ("forward", 0), ("backward", 1), ("wavelet", 2));
        _perFrame = Options.Int("eval", 0, 1, ("init", 0), ("frame", 1)) == 1;
        _dither = Options.Bool("dither");
        _noise = Options.Double("noise", 0.01, 255);
        _decimated = Options.Bool("decimated");
    }

    protected internal override void ConfigureInput(Link l)
    {
        (_v[0], _v[1], _v[6]) = (l.Width, l.Height, l.TimeBase.ToDouble());
        _v[4] = l.FrameRate.Num == 0 || l.FrameRate.Den == 0 ? double.NaN : l.FrameRate.ToDouble();
        Rational sar = l.Sar.Num == 0 || l.Sar.Den == 0 ? new(1, 1) : l.Sar, aspect = Options.Ratio("aspect");
        (_xScale, _yScale) = sar.Num > sar.Den ? ((float)(sar / aspect).ToDouble(), 1f) : (1f, (float)(aspect / sar).ToDouble());
        double hw = l.Width / 2.0, hh = l.Height / 2.0;
        _dmax = Math.Sqrt(hw * hw + hh * hh);
        _rgb = l.Desc.Has(PixFmtFlags.Rgb);
        _map = new float[l.Width * l.Height * (_rgb && _mode != 2 ? 3 : 1)];
        if (l.Desc.NbComponents >= 3 && !_rgb) _chroma = new float[MathUtil.CeilRShift(l.Width, l.Desc.Log2ChromaW) * MathUtil.CeilRShift(l.Height, l.Desc.Log2ChromaH)];
        if (_mode == 2) _wavelet = new(l.Width, l.Height, _decimated);
        if (!_perFrame) Update(null);
    }

    private void Update(Frame? f)
    {
        _v[2] = f is null ? double.NaN : In.FrameCount;
        (_v[3], _v[5]) = f is null || f.Pts == FFConst.NoPts ? (double.NaN, double.NaN) : (f.Pts, f.Pts * In.TimeBase.ToDouble());
        (_a, _cx, _cy) = (_angle.Eval(_v), _x0.Eval(_v), _y0.Eval(_v));
        if (double.IsNaN(_a) || double.IsNaN(_cx) || double.IsNaN(_cy)) _perFrame = true;
        float a = (float)_a;
        _a = a > 0 ? Math.Min(a, (float)(Math.PI / 2)) : 0f;
        int w = In.Width, h = In.Height, n = _map.Length / (w * h);
        double k = _a, max = _dmax;
        bool inverse = _mode == 1;
        for (int y = 0; y < h; y++)
        {
            var row = _map.AsSpan(y * w * n, w * n);
            // rows and columns at the same distance on both sides of the centre are equal
            int yy = Distance(y, _cy, _yScale), my = Mirror(_cy, y);
            if (my >= 0 && my < y && Distance(my, _cy, _yScale) == -yy)
            {
                _map.AsSpan(my * w * n, w * n).CopyTo(row);
                continue;
            }
            for (int x = 0; x < w; x++)
            {
                int xx = Distance(x, _cx, _xScale), mx = Mirror(_cx, x);
                float gain;
                if (mx >= 0 && mx < x && Distance(mx, _cx, _xScale) == -xx) gain = row[mx * n];
                else
                {
                    double d = Math.Sqrt((double)xx * xx + (double)yy * yy) / max, v = 0;
                    if (!(d > 1))
                    {
                        double c = Math.Cos(k * d);
                        v = c * c * (c * c);
                    }
                    if (inverse) v = v > 1.0 / 256 ? 1.0 / v : 256;
                    gain = (float)v;
                }
                for (int i = 0; i < n; i++) row[x * n + i] = gain;
            }
        }

        static int Distance(int x, double centre, float scale) => FilterUtil.ToInt((x - centre) * scale);
        static int Mirror(double centre, int x) => FilterUtil.ToInt(2 * centre) - x;
        if (_chroma.Length == 0) return;
        int hs = In.Desc.Log2ChromaW, vs = In.Desc.Log2ChromaH, cw = MathUtil.CeilRShift(w, hs);
        for (int y = 0; y * cw < _chroma.Length; y++)
        {
            var row = _chroma.AsSpan(y * cw, cw);
            var src = _map.AsSpan((y << vs) * w, w);
            for (int x = 0; x < row.Length; x++) row[x] = src[x << hs];
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_perFrame) Update(f);
        int planes = _rgb ? 1 : In.Desc.NbComponents;
        for (int p = 0; p < planes; p++)
        {
            int w = p == 0 ? f.Width : MathUtil.CeilRShift(f.Width, In.Desc.Log2ChromaW), h = p == 0 ? f.Height : MathUtil.CeilRShift(f.Height, In.Desc.Log2ChromaH);
            var map = p == 0 ? _map : _chroma;
            if (_mode == 2)
            {
                if (_rgb) for (int c = 0; c < 3; c++) Denoise(f, 0, c, 3, w, h, map, 0);
                else Denoise(f, p, 0, 1, w, h, map, p == 0 ? 0 : 127);
                continue;
            }
            if (_rgb) w *= 3;
            for (int y = 0; y < h; y++) Row(f.Row(p, y, w), map.AsSpan(y * w, w), p == 0 ? 0 : 127);
        }
        Send(0, f);
    }

    private double Dither()
    {
        if (!_dither) return 0;
        double v = _seed / 4294967296.0;
        _seed = unchecked(_seed * 1664525 + 1013904223);
        return v;
    }

    private void Row(Span<byte> d, ReadOnlySpan<float> map, int bias)
    {
        if (Avx2.IsSupported && d.Length >= 8)
        {
            Span<uint> t = stackalloc uint[8];
            uint a = 1, c = 0, seed = _seed;
            unchecked
            {
                for (int i = 0; i < 8; i++)
                {
                    t[i] = _dither ? a * seed + c : 0;
                    (a, c) = (a * 1664525, c * 1664525 + 1013904223);
                }
            }
            if (!_dither) (a, c) = (1, 0);
            var (state, va, vc, vb) = (Vector256.Create((ReadOnlySpan<uint>)t), Vector256.Create(a), Vector256.Create(c), Vector256.Create((float)bias));
            // the 32 bits become the low mantissa bits of 2^20 + state / 2^32
            var (exp, one) = (Vector256.Create(0x4130000000000000ul), Vector256.Create(1048576.0));
            for (; d.Length >= 8; d = d[8..], map = map[8..])
            {
                var s = Avx2.ConvertToVector256Int32(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(d)).AsByte());
                var v = Vector256.Create(map) * (Vector256.ConvertToSingle(s) - vb) + vb;
                var (lo, hi) = Vector256.Widen(v);
                var (u, w) = Vector256.Widen(state);
                var x = Avx.ConvertToVector128Int32WithTruncation(lo + ((u | exp).AsDouble() - one));
                var y = Avx.ConvertToVector128Int32WithTruncation(hi + ((w | exp).AsDouble() - one));
                var r = Sse2.PackSignedSaturate(x, y);
                BinaryPrimitives.WriteUInt64LittleEndian(d, Sse2.PackUnsignedSaturate(r, r).AsUInt64().ToScalar());
                state = state * va + vc;
            }
            _seed = _dither ? state[0] : _seed;
        }
        for (int i = 0; i < d.Length; i++) d[i] = MathUtil.ClipUInt8(FilterUtil.ToInt(map[i] * (d[i] - bias) + bias + Dither()));
    }

    private void Denoise(Frame f, int plane, int offset, int step, int w, int h, float[] map, int bias)
    {
        var (cur, var) = _wavelet!.Input(w, h);
        double nn = _noise * _noise;
        for (int y = 0; y < h; y++)
        {
            var s = f.Row(plane, y, w * step)[offset..];
            var m = map.AsSpan(y * w, w);
            var c = cur.Slice(y * w, w);
            var v = var.Slice(y * w, w);
            for (int x = 0; x < w; x++)
            {
                double a = m[x] > 1e-6 ? m[x] : 1e-6, t = (s[x * step] - bias) / a;
                c[x] = (float)(t > -bias ? t < 255 - bias ? t : 255 - bias : -bias);
                v[x] = (float)(nn / (a * a));
            }
        }
        var r = _wavelet.Run(w, h);
        for (int y = 0; y < h; y++)
        {
            var d = f.Row(plane, y, w * step)[offset..];
            var c = r.Slice(y * w, w);
            for (int x = 0; x < w; x++) d[x * step] = MathUtil.ClipUInt8(FilterUtil.ToInt(c[x] + bias + Dither()));
        }
    }
}

/// <summary>Wavelet domain Wiener filter with the 9/7 wavelet, in place in one array of planes.</summary>
internal sealed class Wavelet97
{
    private const double Sqrt2 = 1.41421356237309504880;
    private const int Box = 3;
    private static readonly double[][] s_analysis =
    [
        [0.6029490182363579 * Sqrt2, 0.2668641184428723 * Sqrt2, -0.07822326652898785 * Sqrt2, -0.01686411844287495 * Sqrt2, 0.02674875741080976 * Sqrt2],
        [1.115087052456994 / Sqrt2, -0.5912717631142470 / Sqrt2, -0.05754352622849957 / Sqrt2, 0.09127176311424948 / Sqrt2, 0],
    ];
    private static readonly double[][] s_synthesis =
    [
        [1.115087052456994 / Sqrt2, 0.5912717631142470 / Sqrt2, -0.05754352622849957 / Sqrt2, -0.09127176311424948 / Sqrt2, 0],
        [0.6029490182363579 * Sqrt2, -0.2668641184428723 * Sqrt2, -0.07822326652898785 * Sqrt2, 0.01686411844287495 * Sqrt2, 0.02674875741080976 * Sqrt2],
    ];
    /// <summary>The noise variance propagates with the squared taps.</summary>
    private static readonly double[][] s_squared = Array.ConvertAll(s_analysis, static c => Array.ConvertAll(c, static v => v * v));
    /// <summary>Synthesis taps by parity of the output sample of a decimated transform.</summary>
    private static readonly double[][] s_mixed =
    [
        [s_synthesis[0][0], s_synthesis[1][1], s_synthesis[0][2], s_synthesis[1][3], s_synthesis[0][4]],
        [s_synthesis[1][0], s_synthesis[0][1], s_synthesis[1][2], s_synthesis[0][3], s_synthesis[1][4]],
    ];

    private readonly float[] _p;
    private readonly int _size;
    private readonly bool _decimated;

    /// <summary>Sample x of line y is at y * YStride + x * XStride.</summary>
    private readonly record struct Lattice(int XStride, int YStride, int W, int H)
    {
        public Lattice Transposed => new(YStride, XStride, H, W);
    }

    public Wavelet97(int w, int h, bool decimated)
    {
        (_size, _decimated) = (w * h, decimated);
        _p = new float[checked(_size * (decimated ? 5 : 9 + 3 * Levels(w, h)))];
    }

    private static int Levels(int w, int h) => Math.Max(System.Numerics.BitOperations.Log2((uint)Math.Min(w, h) | 1) - 2, 0);

    /// <summary>The planes to fill with samples and noise variances.</summary>
    public Planes Input(int w, int h) => new(_p.AsSpan(0, w * h), _p.AsSpan(_size, w * h));

    public readonly ref struct Planes(Span<float> samples, Span<float> variance)
    {
        private readonly Span<float> _s = samples, _v = variance;
        public void Deconstruct(out Span<float> s, out Span<float> v)
        {
            s = _s;
            v = _v;
        }
    }

    public ReadOnlySpan<float> Run(int w, int h)
    {
        var l = new Lattice(1, w, w, h);
        return _p.AsSpan(_decimated ? RunDecimated(Levels(w, h), l) : RunUndecimated(Levels(w, h), l), w * h);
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

    // ----- kernels: count samples that are inc apart -----

    private static double Tap(ReadOnlySpan<float> s, int o, ReadOnlySpan<int> off, ReadOnlySpan<double> c)
    {
        double sum = s[o] * c[0];
        sum += c[1] * (s[o + off[0]] + s[o + off[1]]);
        sum += c[2] * (s[o + off[2]] + s[o + off[3]]);
        sum += c[3] * (s[o + off[4]] + s[o + off[5]]);
        sum += c[4] * (s[o + off[6]] + s[o + off[7]]);
        return sum;
    }

    private static Vector256<double> Load(ReadOnlySpan<float> s) => Vector256.WidenLower(Vector128.Create(s).ToVector256());
    private static Vector256<double> Pair(ReadOnlySpan<float> a, ReadOnlySpan<float> b) => Vector256.WidenLower((Vector128.Create(a) + Vector128.Create(b)).ToVector256());
    private static void Store(Vector256<double> v, Span<float> d) => Vector128.Narrow(v.GetLower(), v.GetUpper()).CopyTo(d);

    private static Vector256<double> VectorTap(ReadOnlySpan<float> s, int o, ReadOnlySpan<int> off, ReadOnlySpan<double> c)
    {
        var sum = Load(s[o..]) * c[0];
        sum += Pair(s[(o + off[0])..], s[(o + off[1])..]) * c[1];
        sum += Pair(s[(o + off[2])..], s[(o + off[3])..]) * c[2];
        sum += Pair(s[(o + off[4])..], s[(o + off[5])..]) * c[3];
        sum += Pair(s[(o + off[6])..], s[(o + off[7])..]) * c[4];
        return sum;
    }

    private void Fir(int d, int s, int count, int inc, ReadOnlySpan<int> off, ReadOnlySpan<double> c)
    {
        var p = _p.AsSpan();
        int i = 0;
        if (inc == 1) for (; i <= count - 4; i += 4) Store(VectorTap(p, s + i, off, c), p[(d + i)..]);
        for (; i < count; i++) p[d + i * inc] = (float)Tap(p, s + i * inc, off, c);
    }

    private void Fir2(int d, int low, int high, int count, int inc, ReadOnlySpan<int> off)
    {
        var p = _p.AsSpan();
        ReadOnlySpan<double> a = s_synthesis[0], b = s_synthesis[1];
        int i = 0;
        if (inc == 1) for (; i <= count - 4; i += 4) Store((VectorTap(p, low + i, off, a) + VectorTap(p, high + i, off, b)) * 0.5, p[(d + i)..]);
        for (; i < count; i++) p[d + i * inc] = (float)((Tap(p, low + i * inc, off, a) + Tap(p, high + i * inc, off, b)) * 0.5);
    }

    /// <summary>Calls the kernel for runs with equal tap offsets: whole rows across the filter direction, or the middle and the single edge samples along it.</summary>
    private void Filter(Lattice l, int step, int kind, int d0, int d1, int s0, int s1, double[][] c)
    {
        Span<int> off = stackalloc int[8];
        bool along = l.XStride < l.YStride;
        int period = kind >= 2 ? 2 : 1, edge = 4 * step, middle = along ? Math.Max(0, l.W - 2 * edge) : 0;
        for (int line = 0; line < (along ? l.H : 1); line++)
            for (int x = 0; x < l.W; x++)
            {
                int o = line * l.YStride + x * l.XStride, r = x % step, n = (l.W - r + step - 1) / step, count, inc;
                if (middle > 0 && x >= edge && x < edge + middle)
                {
                    if (x >= edge + period) { x = edge + middle - 1; continue; }
                    for (int i = 0; i < 4; i++) (off[2 * i], off[2 * i + 1]) = (-(i + 1) * step * l.XStride, (i + 1) * step * l.XStride);
                    (count, inc) = ((edge + middle - x + period - 1) / period, period * l.XStride);
                }
                else
                {
                    for (int i = 0; i < 8; i++) off[i] = (Mirror(x / step + ((i & 1) == 0 ? -(i / 2 + 1) : i / 2 + 1), n - 1) * step + r - x) * l.XStride;
                    (count, inc) = along ? (1, 2) : (l.H, l.YStride);
                }
                switch (kind)
                {
                    case 0:
                        Fir(d0 + o, s0 + o, count, inc, off, c[0]);
                        Fir(d1 + o, s0 + o, count, inc, off, c[1]);
                        break;
                    case 1: Fir2(d0 + o, s0 + o, s1 + o, count, inc, off); break;
                    default: Fir(d0 + o, s0 + o, count, inc, off, c[x & 1]); break;
                }
            }
    }

    private void Decompose(ReadOnlySpan<int> dst, int src, int t0, int t1, double[][] c, int step, Lattice l)
    {
        Filter(l, step, 0, t0, t1, src, 0, c);
        Filter(l.Transposed, step, 0, dst[0], dst[1], t0, 0, c);
        Filter(l.Transposed, step, 0, dst[2], dst[3], t1, 0, c);
    }

    private void Compose(int dst, ReadOnlySpan<int> src, int t0, int t1, int step, Lattice l)
    {
        Filter(l.Transposed, step, 1, t0, 0, src[0], src[1], s_synthesis);
        Filter(l.Transposed, step, 1, t1, 0, src[2], src[3], s_synthesis);
        Filter(l, step, 1, dst, 0, t0, t1, s_synthesis);
    }

    private void BoxFilter(int plane, int temp, int step, Lattice l)
    {
        BoxLines(temp, plane, step, l);
        BoxLines(plane, temp, step, l.Transposed);
    }

    private void BoxLines(int d, int s, int step, Lattice l)
    {
        var p = _p.AsSpan();
        Span<int> off = stackalloc int[7];
        bool along = l.XStride < l.YStride;
        int edge = Box * step, middle = along ? l.W - 2 * edge : 0;
        for (int line = 0; line < (along ? l.H : 1); line++)
            for (int x = 0; x < l.W; x++)
            {
                int o = line * l.YStride + x * l.XStride, count = along ? 1 : l.H, inc = along ? l.XStride : l.YStride;
                for (int k = 0; k < 7; k++) off[k] = (Mirror(x + (k - Box) * step, l.W - 1) - x) * l.XStride;
                if (x == edge && middle > 0)
                {
                    count = middle;
                    x += middle - 1;
                }
                int i = 0;
                if (inc == 1)
                    for (; i <= count - 4; i += 4)
                    {
                        var sum = Vector256<double>.Zero;
                        int b = s + o + i;
                        for (int k = 0; k < 7; k++) sum += Load(p[(b + off[k])..]);
                        Store(sum / 7.0, p[(d + o + i)..]);
                    }
                for (; i < count; i++)
                {
                    double sum = 0;
                    int b = s + o + i * inc;
                    foreach (int k in off) sum += p[b + k];
                    p[d + o + i * inc] = (float)(sum / 7);
                }
            }
    }

    /// <summary>Wiener shrinkage of a detail band; the signal variance is estimated from boxes of coefficients.</summary>
    private void Shrink(int band, int var, int t0, int t1, int t2, int step, Lattice l)
    {
        var p = _p.AsSpan();
        double threshold = 1 + 3 * Math.Sqrt(2.0 / 49);
        for (int y = 0; y < l.H; y++)
        {
            int o = y * l.YStride, x = 0;
            if (l.XStride == 1)
                for (; x <= l.W - 8; x += 8)
                {
                    var b = Vector256.Create((ReadOnlySpan<float>)p[(band + o + x)..]);
                    var v = Vector256.Create((ReadOnlySpan<float>)p[(var + o + x)..]);
                    (b * b / v).CopyTo(p[(t0 + o + x)..]);
                    (Vector256<float>.One / v).CopyTo(p[(t1 + o + x)..]);
                }
            for (; x < l.W; x++)
            {
                int i = o + x * l.XStride;
                float b = p[band + i], v = p[var + i];
                p[t0 + i] = b * b / v;
                p[t1 + i] = 1 / v;
            }
        }
        BoxFilter(t0, t2, step, l);
        BoxFilter(t1, t2, step, l);
        for (int y = 0; y < l.H; y++)
        {
            int o = y * l.YStride, x = 0;
            if (l.XStride == 1)
                for (; x <= l.W - 4; x += 4)
                {
                    int i = o + x;
                    var e = Load(p[(t0 + i)..]) - Vector256.Create(threshold);
                    e = Vector256.ConditionalSelect(Vector256.GreaterThan(e, Vector256<double>.Zero), e, Vector256<double>.Zero) / Load(p[(t1 + i)..]);
                    var signal = Vector128.Narrow(e.GetLower(), e.GetUpper());
                    (Vector128.Create((ReadOnlySpan<float>)p[(band + i)..]) * (signal / (signal + Vector128.Create((ReadOnlySpan<float>)p[(var + i)..])))).CopyTo(p[(band + i)..]);
                }
            for (; x < l.W; x++)
            {
                int i = o + x * l.XStride;
                double e = p[t0 + i] - threshold;
                float signal = (float)((e > 0 ? e : 0) / p[t1 + i]);
                p[band + i] *= signal / (signal + p[var + i]);
            }
        }
    }

    private int RunUndecimated(int levels, Lattice l)
    {
        int s = _size, cur = 0, var = s, next = 2 * s, t0 = 3 * s, t1 = 4 * s, bands = 9 * s;
        Span<int> v = [5 * s, 6 * s, 7 * s, 8 * s];
        for (int i = 0; i < levels; i++)
        {
            ReadOnlySpan<int> b = [next, bands + 3 * i * s, bands + (3 * i + 1) * s, bands + (3 * i + 2) * s];
            Decompose(b, cur, t0, t1, s_analysis, 1 << i, l);
            Decompose(v, var, t0, t1, s_squared, 1 << i, l);
            for (int j = 1; j < 4; j++) Shrink(b[j], v[j], t0, t1, cur, 1 << i, l);
            (cur, next) = (next, cur);
            (var, v[0]) = (v[0], var);
        }
        for (int i = levels - 1; i >= 0; i--)
        {
            Compose(next, [cur, bands + 3 * i * s, bands + (3 * i + 1) * s, bands + (3 * i + 2) * s], t0, t1, 1 << i, l);
            (cur, next) = (next, cur);
        }
        return cur;
    }

    private static Lattice Level(Lattice l, int n) => new(l.XStride << n, l.YStride << n, MathUtil.CeilRShift(l.W, n), MathUtil.CeilRShift(l.H, n));

    private int RunDecimated(int levels, Lattice l)
    {
        int cur = 0, var = _size, t0 = 2 * _size, t1 = 3 * _size, t2 = 4 * _size;
        for (int i = 0; i < levels; i++)
        {
            var a = Level(l, i);
            Filter(a, 1, 2, t0, 0, cur, 0, s_analysis);
            Filter(a.Transposed, 1, 2, cur, 0, t0, 0, s_analysis);
            Filter(a, 1, 2, t0, 0, var, 0, s_squared);
            Filter(a.Transposed, 1, 2, var, 0, t0, 0, s_squared);
            for (int j = 1; j < 4; j++)
            {
                int o = (j & 1) * a.XStride + (j >> 1) * a.YStride;
                Shrink(cur + o, var + o, t0 + o, t1 + o, t2 + o, 1, new(2 * a.XStride, 2 * a.YStride, (a.W + 1 - (j & 1)) / 2, (a.H + 1 - (j >> 1)) / 2));
            }
        }
        for (int i = levels - 1; i >= 0; i--)
        {
            var a = Level(l, i);
            Filter(a.Transposed, 1, 2, t0, 0, cur, 0, s_mixed);
            Filter(a, 1, 2, cur, 0, t0, 0, s_mixed);
        }
        return cur;
    }
}
