// Port of libavfilter/vf_convolve.c and vf_fftfilt.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterTransformEnd()
    {
        Add("convolve", static () => new ConvolveFilter(0));
        Add("deconvolve", static () => new ConvolveFilter(1));
        Add("xcorrelate", static () => new ConvolveFilter(2));
        Add("fftfilt", static () => new FftFiltFilter());
        RegisterTransformLast();
    }

    static partial void RegisterTransformLast();
}

/// <summary>convolve, deconvolve and xcorrelate.</summary>
public sealed class ConvolveFilter(int mode) : SyncFilter
{
    private sealed class PlaneState
    {
        public int N;
        public Fft Forward = null!, Inverse = null!;
        /// <summary>Kept between pictures, as an odd size leaves one column and row of the previous contents in use.</summary>
        public float[] Input = [], Impulse = [], Filter = [];
        public bool Ready;
    }

    private readonly PlaneState[] _planes = [new(), new(), new(), new()];
    private float[] _b = [], _c = [], _d = [];

    protected internal override void Init() => SetInputs(2);

    protected internal override void ConfigureInput(Link l)
    {
        if (l == In) return;
        if (mode == 2)
        {
            if (In.Width <= l.Width || In.Height <= l.Height) throw Invalid("Width and height of second input videos must be less than first input.");
        }
        else if (In.Width != l.Width || In.Height != l.Height) throw Invalid("Width and height of input videos must be same.");
    }

    protected internal override void ConfigureOutput(Link o)
    {
        (o.Width, o.Height, o.TimeBase, o.Sar, o.FrameRate) = (In.Width, In.Height, In.TimeBase, In.Sar, In.FrameRate);
        Sync.ConfigureDual(In, Inputs[1]!, Options);
        int max = 0;
        for (int p = 0; p < In.Desc.NbComponents; p++)
        {
            int n = 1 << MathUtil.Log2((uint)(2 * Math.Max(PlaneW(p), PlaneH(p)) - 1));
            max = Math.Max(max, n);
            _planes[p] = new() { N = n, Forward = new(n), Inverse = new(n, true), Input = new float[2 * n * n], Impulse = new float[2 * n * n], Filter = new float[2 * n * n] };
        }
        (_b, _c, _d) = (new float[2 * max * max], new float[2 * max * max], new float[2 * max * max]);
    }

    private static void Transpose(float[] s, float[] d, int n)
    {
        const int block = 16;
        for (int y0 = 0; y0 < n; y0 += block)
            for (int x0 = 0; x0 < n; x0 += block)
                for (int y = y0; y < Math.Min(y0 + block, n); y++)
                {
                    int count = Math.Min(block, n - x0);
                    ReadOnlySpan<float> r = s.AsSpan(2 * (y * n + x0), 2 * count);
                    int at = 2 * (x0 * n + y);
                    for (; r.Length >= 2; r = r[2..], at += 2 * n) (d[at], d[at + 1]) = (r[0], r[1]);
                }
    }

    private static void Rows(Fft f, float[] s, float[] d, int n)
    {
        for (int y = 0; y < n; y++) f.Transform(s.AsSpan(2 * y * n, 2 * n), d.AsSpan(2 * y * n, 2 * n));
    }

    private void Spectrum(PlaneState s, float[] input, float[] output)
    {
        Rows(s.Forward, input, _b, s.N);
        Transpose(_b, _d, s.N);
        Rows(s.Forward, _d, output, s.N);
    }

    /// <summary>get_input: the picture in the middle, its borders repeated around it.</summary>
    private static void Centre<T>(float[] d, Frame f, int p, int w, int h, int n, float scale) where T : struct, IPix
    {
        int iw = (n - w) / 2, ih = (n - h) / 2;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(p, y, w * T.Size);
            var r = d.AsSpan(2 * (y + ih) * n, 2 * n);
            var t = r.Slice(2 * iw, 2 * w);
            for (int x = 0; x < w; x++) (t[2 * x], t[2 * x + 1]) = (T.Get(s, x) * scale, 0);
            float v = r[2 * iw];
            for (int x = 0; x < iw; x++) (r[2 * x], r[2 * x + 1]) = (v, 0);
            for (int x = n - iw; x < n; x++) (r[2 * x], r[2 * x + 1]) = (r[2 * (n - iw - 1)], 0);
        }
        for (int k = 0; k < 2 * ih; k++)
        {
            var (to, from) = k < ih ? (k, ih) : (n - 2 * ih + k, n - ih - 1);
            ReadOnlySpan<float> s = d.AsSpan(2 * from * n, 2 * n);
            var r = d.AsSpan(2 * to * n, 2 * n);
            for (int x = 0; x < n; x++) (r[2 * x], r[2 * x + 1]) = (s[2 * x], 0);
        }
    }

    /// <summary>get_zeropadded_input: normalized samples.</summary>
    private static void Padded<T>(float[] d, Frame f, int p, int w, int h, int n) where T : struct, IPix
    {
        float sum = 0;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(p, y, w * T.Size);
            for (int x = 0; x < w; x++) sum += T.Get(s, x);
        }
        float mean = sum / (w * h);
        sum = 0;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(p, y, w * T.Size);
            for (int x = 0; x < w; x++)
            {
                float t = T.Get(s, x) - mean;
                sum += t * t;
            }
        }
        float scale = 1f / MathF.Sqrt(sum / (w * h));
        d.AsSpan(0, 2 * n * n).Clear();
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(p, y, w * T.Size);
            var r = d.AsSpan(2 * y * n, 2 * w);
            for (int x = 0; x < w; x++) r[2 * x] = (T.Get(s, x) - mean) * scale;
        }
    }

    private void Input<T>(float[] d, Frame f, int p, int w, int h, int n, bool impulse) where T : struct, IPix
    {
        if (mode == 2) { Padded<T>(d, f, p, w, h, n); return; }
        float total = 0;
        if (impulse)
        {
            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<byte> s = f.Row(p, y, w * T.Size);
                for (int x = 0; x < w; x++) total += T.Get(s, x);
            }
        }
        Centre<T>(d, f, p, w, h, n, impulse ? 1f / Math.Max(1, total) : 1);
    }

    private static void Put<T>(ReadOnlySpan<float> s, Span<byte> d, float scale, int max) where T : struct, IPix
    {
        for (int x = 0; 2 * x < s.Length; x++) T.Put(d, x, Math.Clamp((int)(s[2 * x] * scale), 0, max));
    }

    private void Output<T>(float[] s, Frame f, int p, int w, int h, int n) where T : struct, IPix
    {
        int max = (1 << Depth) - 1;
        float scale = 1f / (n * n);
        if (mode == 2)
        {
            scale *= max * 16;
            for (int y = 0; y < h; y++) Put<T>(s.AsSpan(2 * y * n, 2 * w), f.Row(p, y, w * T.Size), scale, max);
            return;
        }
        int hw = w / 2, hh = h / 2;
        for (int y = 0; y < 2 * hh; y++)
        {
            int from = y >= hh ? y - hh : n - hh + y;
            var d = f.Row(p, y, 2 * hw * T.Size);
            Put<T>(s.AsSpan(2 * from * n, 2 * hw), d[(hw * T.Size)..], scale, max);
            Put<T>(s.AsSpan(2 * (from * n + n - hw), 2 * hw), d, scale, max);
        }
    }

    private static void Multiply(Span<float> a, ReadOnlySpan<float> b, float noise)
    {
        b = b[..a.Length];
        for (int i = 0; i + 1 < a.Length; i += 2)
        {
            float re = a[i], im = a[i + 1], fr = b[i] + noise, fi = b[i + 1];
            a[i] = fr * re - fi * im;
            a[i + 1] = fi * re + fr * im;
        }
    }

    private static void Correlate(Span<float> a, ReadOnlySpan<float> b, float scale)
    {
        b = b[..a.Length];
        for (int i = 0; i + 1 < a.Length; i += 2)
        {
            float re = a[i], im = a[i + 1], fr = b[i] * scale, fi = -b[i + 1] * scale;
            a[i] = fr * re - fi * im;
            a[i + 1] = fi * re + fr * im;
        }
    }

    private static void Divide(Span<float> a, ReadOnlySpan<float> b, float noise)
    {
        b = b[..a.Length];
        for (int i = 0; i + 1 < a.Length; i += 2)
        {
            float re = a[i], im = a[i + 1], fr = b[i], fi = b[i + 1], div = fr * fr + fi * fi + noise;
            a[i] = (fr * re + fi * im) / div;
            a[i + 1] = (fr * im - fi * re) / div;
        }
    }

    protected override void OnEvent()
    {
        var f = DualGetWritable(out var second);
        if (second != null)
            for (int p = 0; p < In.Desc.NbComponents; p++)
            {
                if ((Options.I("planes") >> p & 1) == 0) continue;
                if (Depth == 8) Run<U8>(f, second, p);
                else Run<U16>(f, second, p);
            }
        Send(0, f);
    }

    private void Run<T>(Frame f, Frame second, int p) where T : struct, IPix
    {
        var s = _planes[p];
        int n = s.N, w = PlaneW(p), h = PlaneH(p);
        Input<T>(s.Input, f, p, w, h, n, false);
        Spectrum(s, s.Input, _c);
        if (Options.I(mode == 2 ? "secondary" : "impulse") != 0 || !s.Ready)
        {
            Input<T>(s.Impulse, second, p, PlaneW(Inputs[1]!, p), PlaneH(Inputs[1]!, p), n, true);
            // Spectrum() uses the buffers b and d only
            Spectrum(s, s.Impulse, s.Filter);
            s.Ready = true;
        }
        var a = _c.AsSpan(0, 2 * n * n);
        if (mode == 0) Multiply(a, s.Filter, Options.F("noise"));
        else if (mode == 1) Divide(a, s.Filter, Options.F("noise"));
        else Correlate(a, s.Filter, 1f / (n * n));
        Rows(s.Inverse, _c, _d, n);
        Transpose(_d, s.Input, n);
        Rows(s.Inverse, s.Input, _b, n);
        Output<T>(_b, f, p, w, h, n);
    }
}

public sealed class FftFiltFilter : VideoFilter
{
    private static readonly string[] s_names = ["X", "Y", "W", "H", "N", "WS", "HS"], s_weights = ["weight_Y", "weight_U", "weight_V"];
    private readonly Expr[] _exprs = new Expr[3];
    private readonly int[] _dc = new int[3], _hlen = new int[3], _vlen = new int[3];
    private readonly Rdft[] _h = new Rdft[3], _hi = new Rdft[3], _v = new Rdft[3], _vi = new Rdft[3];
    private readonly double[][] _weight = [[], [], []];
    private readonly float[][] _columns = [[], [], []];
    private readonly double[] _values = new double[7];
    private float[] _rows = [], _in = [], _out = [];

    protected internal override void Init()
    {
        int y = Options.I("dc_Y"), u = Options.I("dc_U"), v = Options.I("dc_V");
        (_dc[0], _dc[1], _dc[2]) = (y, u != 0 ? u : v != 0 ? v : y, v != 0 ? v : u != 0 ? u : y);
        string? S(string n) => Options.Given(n) ? Options.Str(n) : null;
        string ey = Options.Str("weight_Y");
        string? eu = S("weight_U"), ev = S("weight_V");
        string[] e = [ey, eu ?? ev ?? ey, ev ?? eu ?? ey];
        var f = new (string, Func<double, double, double>)[3];
        for (int i = 0; i < 3; i++)
        {
            int p = i;
            f[i] = (s_weights[i], (a, b) => Value(a, b, p));
        }
        for (int i = 0; i < 3; i++) _exprs[i] = Expr.Parse(e[i], s_names, null, f);
    }

    private double Value(double x, double y, int p) => _columns[p].Length == 0 ? 0 : _columns[p][(ToInt32(x) & (_hlen[p] - 1)) * (_vlen[p] + 2) + (ToInt32(y) & (_vlen[p] - 1))];

    protected internal override void ConfigureInput(Link l)
    {
        int rows = 0, max = 0;
        for (int p = 0; p < l.Desc.NbComponents; p++)
        {
            int w = PlaneW(l, p), h = PlaneH(l, p);
            int a = _hlen[p] = 1 << (MathUtil.Log2((uint)w) + 1), b = _vlen[p] = 1 << (MathUtil.Log2((uint)h) + 1);
            if (a < 4 || b < 4) throw Invalid("fftfilt: the picture is too small");
            (_h[p], _hi[p], _v[p], _vi[p]) = (new(a, false), new(a, true), new(b, false), new(b, true));
            _columns[p] = new float[a * (b + 2)];
            _weight[p] = new double[a * b];
            rows = Math.Max(rows, h * (a + 2));
            max = Math.Max(max, Math.Max(a, b) + 2);
        }
        (_rows, _in, _out) = (new float[rows], new float[8 * max], new float[8 * max]);
        if (Options.I("eval") == 0) for (int p = 0; p < l.Desc.NbComponents; p++) Weights(l, p);
    }

    private void Weights(Link l, int p)
    {
        var v = _values;
        (v[2], v[3], v[4], v[5], v[6]) = (PlaneW(l, p), PlaneH(l, p), l.FrameCount, _hlen[p], _vlen[p]);
        for (int i = 0, k = 0; i < _hlen[p]; i++)
        {
            v[0] = i;
            for (int j = 0; j < _vlen[p]; j++)
            {
                v[1] = j;
                _weight[p][k++] = _exprs[p].Eval(v);
            }
        }
    }

    /// <summary>copy_rev: continues the samples in reverse.</summary>
    private static void Continue(Span<float> d, int w, int w2)
    {
        int i = w;
        for (; i < w + (w2 - w) / 2; i++) d[i] = d[2 * w - i - 1];
        for (; i < w2; i++) d[i] = d[w2 - i];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        for (int p = 0; p < In.Desc.NbComponents; p++)
            if (Depth <= 8) Forward<U8>(f, p, PlaneW(p), PlaneH(p));
            else Forward<U16>(f, p, PlaneW(p), PlaneH(p));
        if (Options.I("eval") == 1) for (int p = 0; p < In.Desc.NbComponents; p++) Weights(In, p);
        for (int p = 0; p < In.Desc.NbComponents; p++)
            if (Depth <= 8) Inverse<U8>(o, p, PlaneW(p), PlaneH(p));
            else Inverse<U16>(o, p, PlaneW(p), PlaneH(p));
        Send(0, o);
        Graph.Recycle(f);
    }

    private void Forward<T>(Frame f, int p, int w, int h) where T : struct, IPix
    {
        int a = _hlen[p], b = _vlen[p], hs = a + 2, vs = b + 2;
        var (rows, columns) = (_rows, _columns[p]);
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(p, y, w * T.Size);
            var t = _in.AsSpan(0, hs);
            Floats.Load<T>(s, 1, t[..w]);
            Continue(t, w, a);
            var r = rows.AsSpan(y * hs, hs);
            _h[p].Transform(t, r);
            r[1] = r[a];
        }
        // columns in groups of eight, to read the rows only once
        for (int i0 = 0; i0 < a; i0 += 8)
        {
            int count = Math.Min(8, a - i0);
            int j = 0;
            if (count == 8) for (; j <= h - 8; j += 8) GBlurFilter.Transpose(rows.AsSpan(j * hs + i0), hs, _in.AsSpan(j), vs);
            for (; j < h; j++)
            {
                ReadOnlySpan<float> r = rows.AsSpan(j * hs + i0, count);
                for (int i = 0; i < r.Length; i++) _in[i * vs + j] = r[i];
            }
            for (int i = 0; i < count; i++)
            {
                var t = _in.AsSpan(i * vs, vs);
                Continue(t, h, b);
                var c = columns.AsSpan((i0 + i) * vs, vs);
                _v[p].Transform(t, c);
                c[1] = c[b];
            }
        }
    }

    private void Inverse<T>(Frame o, int p, int w, int h) where T : struct, IPix
    {
        int a = _hlen[p], b = _vlen[p], hs = a + 2, vs = b + 2;
        var (rows, columns) = (_rows, _columns[p]);
        for (int i = 0; i < a; i++)
        {
            ReadOnlySpan<double> k = _weight[p].AsSpan(i * b, b);
            var c = columns.AsSpan(i * vs, b);
            int j = 0;
            for (; j <= c.Length - 8; j += 8)
            {
                var eight = c.Slice(j, 8);
                var (lo, hi) = Vector256.Widen(Vector256.Create((ReadOnlySpan<float>)eight));
                Vector256.Narrow(lo * Vector256.Create(k.Slice(j, 4)), hi * Vector256.Create(k.Slice(j + 4, 4))).CopyTo(eight);
            }
            for (; j < c.Length; j++) c[j] = (float)(c[j] * k[j]);
        }
        columns[0] += a * b * _dc[p] * (1 << (Depth - 8));
        for (int i0 = 0; i0 < a; i0 += 8)
        {
            int count = Math.Min(8, a - i0);
            for (int i = 0; i < count; i++)
            {
                var c = columns.AsSpan((i0 + i) * vs, vs);
                (c[b], c[b + 1], c[1]) = (c[1], 0, 0);
                _vi[p].Transform(c, _out.AsSpan(i * vs, vs));
            }
            int j = 0;
            if (count == 8) for (; j <= h - 8; j += 8) GBlurFilter.Transpose(_out.AsSpan(j), vs, rows.AsSpan(j * hs + i0), hs);
            for (; j < h; j++)
            {
                var r = rows.AsSpan(j * hs + i0, count);
                for (int i = 0; i < r.Length; i++) r[i] = _out[i * vs + j];
            }
        }
        float scale = 1f / (a * b);
        int max = (1 << Depth) - 1;
        for (int y = 0; y < h; y++)
        {
            var r = rows.AsSpan(y * hs, hs);
            (r[a], r[a + 1], r[1]) = (r[1], 0, 0);
            _hi[p].Transform(r, _out.AsSpan(0, hs));
            ReadOnlySpan<float> s = _out.AsSpan(0, w);
            var d = o.Row(p, y, w * T.Size);
            int x = 0;
            for (; x <= s.Length - 8; x += 8) T.Store8(d, x, Vector256.Min(Vector256.Max(Vector256.ConvertToInt32(Vector256.Round(Vector256.Create(s.Slice(x, 8)) * scale)), Vector256<int>.Zero), Vector256.Create(max)));
            for (; x < s.Length; x++) T.Put(d, x, Math.Clamp((int)MathF.Round(s[x] * scale), 0, max));
        }
    }
}
