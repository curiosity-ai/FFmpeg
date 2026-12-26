// Port of libavfilter/vf_owdenoise.c and vf_vaguedenoiser.c (GPL-2.0-or-later).
using SharpFF.Util;
using System.Runtime.Intrinsics;

namespace SharpFF.Filter;

public sealed class OwDenoiseFilter : VideoFilter
{
    private static ReadOnlySpan<byte> Dither =>
    [
        0, 48, 12, 60, 3, 51, 15, 63, 32, 16, 44, 28, 35, 19, 47, 31, 8, 56, 4, 52, 11, 59, 7, 55, 40, 24, 36, 20, 43, 27, 39, 23,
        2, 50, 14, 62, 1, 49, 13, 61, 34, 18, 46, 30, 33, 17, 45, 29, 10, 58, 6, 54, 9, 57, 5, 53, 42, 26, 38, 22, 41, 25, 37, 21,
    ];

    private float[][][] _plane = [];
    private Undecimated97 _wavelet = null!;
    private int _stride, _depth;

    protected internal override void ConfigureOutput(Link o)
    {
        _depth = Options.I("depth");
        while (_depth > 0 && (1 << _depth > In.Width || 1 << _depth > In.Height)) _depth--;
        _stride = (In.Width + 15) & ~15;
        _plane = new float[_depth + 1][][];
        for (int i = 0; i <= _depth; i++)
        {
            _plane[i] = new float[4][];
            for (int j = 0; j < 4; j++) _plane[i][j] = new float[_stride * In.Height];
        }
        _wavelet = new(Math.Max(In.Width, In.Height), 1 << _depth);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        double l = Options.D("luma_strength"), c = Options.D("chroma_strength");
        MakeWritable(f);
        for (int p = 0; p < 3; p++)
        {
            double s = p == 0 ? l : c;
            if (s <= 0) continue;
            if (Depth <= 8) Plane<U8>(f, p, s);
            else Plane<U16>(f, p, s);
        }
        Send(0, f);
    }

    private void Plane<T>(Frame f, int p, double strength) where T : struct, IPix
    {
        int w = PlaneW(p), h = PlaneH(p), n = w * T.Size, depth = _depth;
        while (depth > 0 && (1 << depth > w || 1 << depth > h)) depth--;
        var first = _plane[0];
        for (int y = 0; y < h; y++)
        {
            var s = f.Row(p, y, n);
            var d = first[0].AsSpan(y * _stride, w);
            for (int x = 0; x < d.Length; x++) d[x] = T.Get(s, x);
        }
        for (int i = 0; i < depth; i++) _wavelet.Decompose(_plane[i + 1], _plane[i][0], first[1], first[2], _stride, 1 << i, w, h);
        for (int i = 1; i <= depth; i++)
            for (int j = 1; j < 4; j++)
                for (int y = 0; y < h; y++) Shrink(_plane[i][j].AsSpan(y * _stride, w), strength);
        for (int i = depth - 1; i >= 0; i--) _wavelet.Compose(_plane[i][0], _plane[i + 1], first[1], first[2], _stride, 1 << i, w, h);
        for (int y = 0; y < h; y++)
        {
            var d = f.Row(p, y, n);
            ReadOnlySpan<float> s = first[0].AsSpan(y * _stride, w);
            if (T.Size == 1)
                for (int x = 0; x < s.Length; x++) d[x] = (byte)Math.Clamp(ToInt32(s[x] + Dither[(x & 7) * 8 + (y & 7)] * (1.0 / 64) + 1.0 / 128), 0, 255);
            else
                for (int x = 0; x < s.Length; x++) T.Put(d, x, ToInt32(s[x]));
        }
    }

    private static void Shrink(Span<float> s, double strength)
    {
        int x = 0;
        Vector256<double> t = Vector256.Create(strength), sign = Vector256.Create(-0.0);
        for (; x <= s.Length - 4; x += 4)
        {
            var v = Vector256.WidenLower(Vector128.Create((ReadOnlySpan<float>)s.Slice(x, 4)).ToVector256());
            var a = Vector256.Abs(v);
            v = Vector256.GreaterThan(a, t) & ((a - t) | (v & sign));
            Vector256.Narrow(v, v).GetLower().CopyTo(s[x..]);
        }
        for (; x < s.Length; x++)
        {
            double v = s[x];
            s[x] = (float)(v > strength ? v - strength : v < -strength ? v + strength : 0);
        }
    }
}

public sealed class VagueDenoiserFilter : VideoFilter
{
    private const int NPad = 10;
    private static readonly float[] AnalysisLow = [0.037828455506995f, -0.023849465019380f, -0.110624404418423f, 0.377402855612654f, 0.852698679009403f];
    private static readonly float[] AnalysisHigh = [-0.064538882628938f, 0.040689417609558f, 0.418092273222212f, -0.788485616405664f];
    private static readonly float[] SynthesisLow = [-0.064538882628938f, -0.040689417609558f, 0.418092273222212f, 0.788485616405664f];
    private static readonly float[] SynthesisHigh = [-0.037828455506995f, -0.023849465019380f, 0.110624404418423f, 0.377402855612654f, -0.852698679009403f];

    private float _threshold;
    private int _steps;
    private float[] _block = [];
    /// <summary>Eight lines are transformed at once, one per vector element.</summary>
    private Vector256<float>[] _in = [], _out = [], _tmp = [];

    protected internal override void ConfigureOutput(Link o)
    {
        _threshold = (float)Options.D("threshold") * (1 << (Depth - 8));
        int planes = Options.I("planes"), p = (planes & 6) != 0 && In.Desc.PlaneCount > 1 ? 1 : 0, max = 1;
        while (max < 15 && 1 << max < PlaneW(p) && 1 << max < PlaneH(p)) max++;
        _steps = Math.Min(Options.I("nsteps"), Math.Max(max - 2, 0));
        _block = new float[In.Width * In.Height + 8];
        int n = 40 + Math.Max(In.Width, In.Height);
        (_in, _out, _tmp) = (new Vector256<float>[n], new Vector256<float>[n], new Vector256<float>[n]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        for (int p = 0; p < Out.Desc.PlaneCount; p++)
        {
            if ((Options.I("planes") >> p & 1) == 0) continue;
            if (Depth <= 8) Plane<U8>(f, p);
            else Plane<U16>(f, p);
        }
        Send(0, f);
    }

    private static void Extend(Span<Vector256<float>> d, int size, int left, int right)
    {
        int first = NPad, last = NPad - 1 + size, end = last;
        if (left == 2) d[--first] = d[NPad];
        if (right == 2) d[++last] = d[end];
        for (int i = 0, n = first; i < n; i++) d[--first] = d[NPad + 1 + i];
        for (int i = 0, n = NPad + NPad - 1 + size - last; i < n; i++) d[++last] = d[end - 1 - i];
    }

    private void Forward(int size)
    {
        int low = (size + 1) >> 1;
        Span<Vector256<float>> s = _in, d = _out;
        Extend(s, size, 1, 1);
        Vector256<float> c0 = Vector256.Create(AnalysisLow[0]), c1 = Vector256.Create(AnalysisLow[1]), c2 = Vector256.Create(AnalysisLow[2]), c3 = Vector256.Create(AnalysisLow[3]), c4 = Vector256.Create(AnalysisLow[4]);
        Vector256<float> h0 = Vector256.Create(AnalysisHigh[0]), h1 = Vector256.Create(AnalysisHigh[1]), h2 = Vector256.Create(AnalysisHigh[2]), h3 = Vector256.Create(AnalysisHigh[3]);
        for (int i = NPad; i < NPad + low; i++)
        {
            var t = s.Slice(2 * i - 14, 9);
            d[i] = t[0] * c0 + t[1] * c1 + t[2] * c2 + t[3] * c3 + t[4] * c4 + t[5] * c3 + t[6] * c2 + t[7] * c1 + t[8] * c0;
            d[i + low] = t[2] * h0 + t[3] * h1 + t[4] * h2 + t[5] * h3 + t[6] * h2 + t[7] * h1 + t[8] * h0;
        }
    }

    private void Inverse(int size)
    {
        int low = (size + 1) >> 1, high = size >> 1, end = ((size + 2) >> 1) + 11;
        Span<Vector256<float>> s = _in, d = _out, t = _tmp;
        s.Slice(NPad, low).CopyTo(t[NPad..]);
        Extend(t, low, 1, size % 2 == 0 ? 2 : 1);
        d[..(2 * NPad + size)].Clear();
        Vector256<float> l0 = Vector256.Create(SynthesisLow[0]), l1 = Vector256.Create(SynthesisLow[1]), l2 = Vector256.Create(SynthesisLow[2]), l3 = Vector256.Create(SynthesisLow[3]);
        for (int i = 9; i < end; i++)
        {
            Vector256<float> v = t[i], a = v * l0, b = v * l1, c = v * l2;
            var o = d.Slice(2 * i - 13, 7);
            o[0] += a;
            o[1] += b;
            o[2] += c;
            o[3] += v * l3;
            o[4] += c;
            o[5] += b;
            o[6] += a;
        }
        s.Slice(NPad + low, high).CopyTo(t[NPad..]);
        Extend(t, high, 2, size % 2 == 0 ? 1 : 2);
        Vector256<float> h0 = Vector256.Create(SynthesisHigh[0]), h1 = Vector256.Create(SynthesisHigh[1]), h2 = Vector256.Create(SynthesisHigh[2]), h3 = Vector256.Create(SynthesisHigh[3]), h4 = Vector256.Create(SynthesisHigh[4]);
        for (int i = 8; i < end; i++)
        {
            Vector256<float> v = t[i], a = v * h0, b = v * h1, c = v * h2, e = v * h3;
            var o = d.Slice(2 * i - 13, 9);
            o[0] += a;
            o[1] += b;
            o[2] += c;
            o[3] += e;
            o[4] += v * h4;
            o[5] += e;
            o[6] += c;
            o[7] += b;
            o[8] += a;
        }
    }

    private void LoadColumns(int x, int lanes, int w, int n)
    {
        for (int i = 0; i < n; i++)
            if (lanes == 8) _in[NPad + i] = Vector256.Create(_block.AsSpan(i * w + x, 8));
            else for (int k = 0; k < lanes; k++) _in[NPad + i] = _in[NPad + i].WithElement(k, _block[i * w + x + k]);
    }

    private void StoreColumns(int x, int lanes, int w, int n)
    {
        for (int i = 0; i < n; i++)
            if (lanes == 8) _out[NPad + i].CopyTo(_block.AsSpan(i * w + x, 8));
            else for (int k = 0; k < lanes; k++) _block[i * w + x + k] = _out[NPad + i][k];
    }

    private void LoadRows(int y, int lanes, int w, int n)
    {
        ReadOnlySpan<float> b = _block.AsSpan(y * w);
        int l = lanes - 1;
        for (int i = 0; i < n; i++) _in[NPad + i] = Vector256.Create(b[i], b[Math.Min(1, l) * w + i], b[Math.Min(2, l) * w + i], b[Math.Min(3, l) * w + i], b[Math.Min(4, l) * w + i], b[Math.Min(5, l) * w + i], b[Math.Min(6, l) * w + i], b[Math.Min(7, l) * w + i]);
    }

    private void StoreRows(int y, int lanes, int w, int n)
    {
        for (int k = 0; k < lanes; k++)
        {
            var b = _block.AsSpan((y + k) * w, n);
            for (int i = 0; i < b.Length; i++) b[i] = _out[NPad + i].GetElement(k);
        }
    }

    private void Plane<T>(Frame f, int p) where T : struct, IPix
    {
        int w = PlaneW(p), h = PlaneH(p), n = w * T.Size;
        for (int y = 0; y < h; y++)
        {
            var s = f.Row(p, y, n);
            var b = _block.AsSpan(y * w, w);
            for (int x = 0; x < b.Length; x++) b[x] = T.Get(s, x);
        }
        int cw = w, ch = h;
        for (int s = 0; s < _steps; s++)
        {
            for (int y = 0; y < ch; y += 8)
            {
                int lanes = Math.Min(8, ch - y);
                LoadRows(y, lanes, w, cw);
                Forward(cw);
                StoreRows(y, lanes, w, cw);
            }
            for (int x = 0; x < cw; x += 8)
            {
                int lanes = Math.Min(8, cw - x);
                LoadColumns(x, lanes, w, ch);
                Forward(ch);
                StoreColumns(x, lanes, w, ch);
            }
            cw = (cw + 1) >> 1;
            ch = (ch + 1) >> 1;
        }
        if (Options.I("type") == 0) Threshold(0, w, h, w, _threshold);
        else
        {
            (cw, ch) = (w, h);
            for (int s = 0; s < _steps; s++)
            {
                int hl = (cw + 1) >> 1, hh = cw >> 1, vl = (ch + 1) >> 1, vh = ch >> 1;
                if (s == _steps - 1) Threshold(0, hl, vl, w, Bayes(0, hl, vl, w));
                Threshold(hl, hh, vl, w, Bayes(hl, hh, vl, w));
                Threshold(vl * w, hl, vh, w, Bayes(vl * w, hl, vh, w));
                Threshold(hl + vl * w, hh, vh, w, Bayes(hl + vl * w, hh, vh, w));
                (cw, ch) = (hl, vl);
            }
        }
        for (int s = _steps - 1; s >= 0; s--)
        {
            (cw, ch) = (w, h);
            for (int i = 0; i < s; i++) (cw, ch) = ((cw + 1) >> 1, (ch + 1) >> 1);
            for (int x = 0; x < cw; x += 8)
            {
                int lanes = Math.Min(8, cw - x);
                LoadColumns(x, lanes, w, ch);
                Inverse(ch);
                StoreColumns(x, lanes, w, ch);
            }
            for (int y = 0; y < ch; y += 8)
            {
                int lanes = Math.Min(8, ch - y);
                LoadRows(y, lanes, w, cw);
                Inverse(cw);
                StoreRows(y, lanes, w, cw);
            }
        }
        int max = (1 << Depth) - 1;
        for (int y = 0; y < h; y++)
        {
            var d = f.Row(p, y, n);
            ReadOnlySpan<float> b = _block.AsSpan(y * w, w);
            for (int x = 0; x < b.Length; x++) T.Put(d, x, Math.Clamp(ToInt32(b[x] + 0.5f), 0, max));
        }
    }

    private float Bayes(int at, int w, int h, int stride)
    {
        float mean = 0, t = _threshold;
        for (int y = 0; y < h; y++)
            foreach (float v in _block.AsSpan(at + y * stride, w)) mean += v * v;
        mean /= w * h;
        float r = MathF.Sqrt(mean - t);
        return t * t / (r > 1.1920929e-07f ? r : 1.1920929e-07f);
    }

    private void Threshold(int at, int w, int h, int stride, float t)
    {
        int method = Options.I("method");
        float percent = (float)Options.D("percent"), frac = 1f - percent * 0.01f, shift = t * 0.01f * percent, p01 = percent * 0.01f, tr2 = t * t * p01;
        for (int y = 0; y < h; y++)
        {
            var b = _block.AsSpan(at + y * stride, w);
            for (int x = 0; x < b.Length; x++)
            {
                float v = b[x], a = MathF.Abs(v);
                if (a <= t) b[x] = v * frac;
                else if (method == 1) b[x] = (v < 0 ? -1f : v > 0 ? 1f : 0f) * (a - shift);
                else if (method == 2) b[x] = v * ((a * a - tr2) / (a * a));
            }
        }
    }
}
