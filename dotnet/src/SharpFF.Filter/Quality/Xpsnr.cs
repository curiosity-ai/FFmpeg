// Port of libavfilter/vf_xpsnr.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class XpsnrFilter : CompareFilter
{
    private readonly short[][] _org = new short[3][], _rec = new short[3][];
    private short[] _m1 = [], _m2 = [];
    private double[] _sse = [], _weights = [];
    private readonly ulong[] _wsse = new ulong[3];
    private readonly double[] _sumDist = new double[3], _sumXpsnr = new double[3], _cur = new double[3];
    private int _w, _h, _rate, _block, _bx;
    private ulong _maxError;
    private string[] _keys = [];

    protected internal override void ConfigureOutput(Link o)
    {
        base.ConfigureOutput(o);
        Link r = Inputs[1]!;
        _maxError = (1UL << Depth) - 1;
        _maxError *= _maxError;
        _rate = r.FrameRate.Den != 0 ? r.FrameRate.Num / r.FrameRate.Den : In.FrameRate.Den != 0 ? In.FrameRate.Num / In.FrameRate.Den : 0;
        Components = Math.Min(Components, 3);
        Letters = Letters.ToLowerInvariant();
        _keys = [.. Letters.Select(static c => "lavfi.xpsnr.xpsnr." + c)];
        (_w, _h) = (In.Width, In.Height);
        // the filters for large pictures work on pairs of rows and look 3 rows further, which is outside the picture for odd heights
        for (int c = 0; c < Components; c++) (_org[c], _rec[c]) = (new short[PlaneW(c) * (PlaneH(c) + 5)], new short[PlaneW(c) * (PlaneH(c) + 5)]);
        (_m1, _m2) = (new short[_w * (_h + 5)], new short[_w * (_h + 5)]);
        _block = Math.Max(1, 4 * (int)(32.0 * Math.Sqrt((double)(uint)(_w * _h) / (3840.0 * 2160.0)) + 0.5));
        _bx = (_w + _block - 1) / _block;
        _sse = new double[_bx * ((_h + _block - 1) / _block)];
        _weights = new double[_sse.Length];
    }

    private static void Load(Frame f, int p, int w, int h, short[] d, bool wide)
    {
        for (int y = 0; y < h; y++)
        {
            var t = d.AsSpan(y * w, w);
            var s = f.Row(p, y, wide ? 2 * w : w);
            if (wide) for (int x = 0; x < t.Length; x++) t[x] = (short)U16.Get(s, x);
            else for (int x = 0; x < t.Length; x++) t[x] = s[x];
        }
    }

    private static double Average(double sqrtWsse, double sumXpsnr, int w, int h, ulong maxError, long frames)
    {
        if (frames == 0) return double.PositiveInfinity;
        if (sqrtWsse >= frames)
        {
            double avg = sqrtWsse / frames;
            return 10.0 * Math.Log10((ulong)w * (ulong)h * maxError / (avg * avg));
        }
        return sumXpsnr / frames;
    }

    private static ulong BlockSse(short[] a, short[] b, int stride, int x, int y, int w, int h)
    {
        ulong sse = 0;
        for (int i = 0; i < h; i++) sse += QualityMath.Sse(a.AsSpan((y + i) * stride + x, w), b.AsSpan((y + i) * stride + x, w));
        return sse;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> L(ReadOnlySpan<short> s, int x) => Vector256.Create(Vector128.WidenLower(Vector128.Create(s.Slice(x, 8))), Vector128.WidenUpper(Vector128.Create(s.Slice(x, 8))));

    /// <summary>The high-pass filter for up to HD size; the rows start one sample before the first position.</summary>
    private static long HighPass(ReadOnlySpan<short> a, ReadOnlySpan<short> b, ReadOnlySpan<short> c, int n)
    {
        long sum = 0;
        int x = 0;
        var t = Vector256<long>.Zero;
        for (; x <= n - 8; x += 8)
        {
            var v = Vector256.Abs(12 * L(b, x + 1) - 2 * (L(b, x) + L(b, x + 2) + L(a, x + 1) + L(c, x + 1)) - (L(a, x) + L(a, x + 2) + L(c, x) + L(c, x + 2)));
            var (l, h) = Vector256.Widen(v);
            t += l + h;
        }
        sum = Vector256.Sum(t);
        for (; x < n; x++) sum += Math.Abs(12 * b[x + 1] - 2 * (b[x] + b[x + 2] + a[x + 1] + c[x + 1]) - (a[x] + a[x + 2] + c[x] + c[x + 2]));
        return sum;
    }

    private static ulong HighPassHalf(int x0, int y0, int w, int h, short[] s, int at, int o)
    {
        ulong sum = 0;
        for (int y = y0; y < h; y += 2)
        {
            int k = at + y * o + x0 - 2, n = w - x0 + 5;
            ReadOnlySpan<short> a = s.AsSpan(k - 2 * o, n), b = s.AsSpan(k - o, n), c = s.AsSpan(k, n), d = s.AsSpan(k + o, n), e = s.AsSpan(k + 2 * o, n), f = s.AsSpan(k + 3 * o, n);
            for (int x = 2; x < w - x0 + 2; x += 2)
            {
                int v = 12 * (c[x] + c[x + 1] + d[x] + d[x + 1]) - 3 * (b[x] + b[x + 1] + e[x] + e[x + 1]) - 3 * (c[x - 1] + c[x + 2] + d[x - 1] + d[x + 2]) - 2 * (b[x - 1] + b[x + 2] + e[x - 1] + e[x + 2])
                    - (a[x - 1] + a[x] + a[x + 1] + a[x + 2] + f[x - 1] + f[x] + f[x + 1] + f[x + 2] + b[x - 2] + c[x - 2] + d[x - 2] + e[x - 2] + b[x + 3] + c[x + 3] + d[x + 3] + e[x + 3]);
                sum += (ulong)Math.Abs(v);
            }
        }
        return sum;
    }

    /// <summary>First or second order differences of a row to the frames before it, which are updated.</summary>
    private static long Temporal(ReadOnlySpan<short> s, Span<short> m1, Span<short> m2, bool second)
    {
        long sum = 0;
        int x = 0;
        var t = Vector256<long>.Zero;
        for (; x <= s.Length - 8; x += 8)
        {
            var v = second ? L(s, x) - 2 * L(m1, x) + L(m2, x) : L(s, x) - L(m1, x);
            var (l, h) = Vector256.Widen(Vector256.Abs(v));
            t += l + h;
        }
        sum = Vector256.Sum(t);
        for (; x < s.Length; x++) sum += Math.Abs(second ? s[x] - 2 * m1[x] + m2[x] : s[x] - m1[x]);
        if (second) m1.CopyTo(m2);
        s.CopyTo(m1);
        return 2 * sum;
    }

    private long TemporalHalf(int at, int w, int h, bool second)
    {
        long sum = 0;
        short[] s = _org[0];
        int o = _w;
        for (int y = 0; y < h; y += 2)
            for (int x = 0; x < w; x += 2)
            {
                int i = at + y * o + x, j = i + o, v = s[i] + s[i + 1] + s[j] + s[j + 1], v1 = _m1[i] + _m1[i + 1] + _m1[j] + _m1[j + 1];
                if (!second) sum += Math.Abs(v - v1);
                else
                {
                    sum += Math.Abs(v - 2 * v1 + _m2[i] + _m2[i + 1] + _m2[j] + _m2[j + 1]);
                    (_m2[i], _m2[i + 1], _m2[j], _m2[j + 1]) = (_m1[i], _m1[i + 1], _m1[j], _m1[j + 1]);
                }
                (_m1[i], _m1[i + 1], _m1[j], _m1[j + 1]) = (s[i], s[i + 1], s[j], s[j + 1]);
            }
        return 2 * sum;
    }

    private double Block(int x, int y, int bw, int bh, ref double act)
    {
        short[] org = _org[0];
        int o = _w, at = y * o + x, step = _w * _h > 2048 * 1152 ? 2 : 1;
        int x0 = x > 0 ? 0 : step, y0 = y > 0 ? 0 : step, x1 = x + bw < _w ? bw : bw - step, y1 = y + bh < _h ? bh : bh - step;
        double sse = BlockSse(org, _rec[0], o, x, y, bw, bh);
        if (x1 <= x0 || y1 <= y0) return sse;
        ulong spatial = 0, temporal = 0;
        // the reference forgets the result of narrow blocks
        if (step > 1) { if (x1 > 12) spatial = HighPassHalf(x0, y0, x1, y1, org, at, o); }
        else
            for (int j = y0; j < y1; j++)
            {
                int k = at + j * o + x0 - 1, n = x1 - x0 + 2;
                spatial += (ulong)HighPass(org.AsSpan(k - o, n), org.AsSpan(k, n), org.AsSpan(k + o, n), n - 2);
            }
        act = spatial / ((double)(x1 - x0) * (y1 - y0));
        if (step > 1) temporal = (ulong)TemporalHalf(at, bw, bh, _rate >= 32);
        else for (int j = 0; j < bh; j++) temporal += (ulong)Temporal(org.AsSpan(at + j * o, bw), _m1.AsSpan(at + j * o, bw), _m2.AsSpan(at + j * o, bw), _rate >= 32);
        act += temporal / ((double)bw * bh);
        act = Math.Max(act, 1 << (Depth - 6));
        act *= act;
        return sse;
    }

    private void Weighted()
    {
        int w = _w, h = _h, b = _block, i = 0;
        double ratio = (double)(uint)(w * h) / (3840.0 * 2160.0), avg = Math.Sqrt(16.0 * (1 << (2 * Depth - 9)) / Math.Sqrt(Math.Max(0.00001, ratio)));
        double[] weights = _weights;
        if (b >= 4)
        {
            for (int y = 0; y < h; y += b)
                for (int x = 0; x < w; x += b, i++)
                {
                    double act = 1.0, prev;
                    _sse[i] = Block(x, y, Math.Min(b, w - x), Math.Min(b, h - y), ref act);
                    weights[i] = 1.0 / Math.Sqrt(act);
                    if (w * h > 640 * 480) continue;
                    if (x == 0) prev = i > 1 ? weights[i - 2] : 0;
                    else prev = x > b ? Math.Max(weights[i - 2], weights[i]) : weights[i];
                    if (i > _bx) prev = Math.Max(prev, weights[i - 1 - _bx]);
                    if (i > 0 && weights[i - 1] > prev) weights[i - 1] = prev;
                    if (x + b >= w && y + b >= h && i > _bx)
                    {
                        prev = Math.Max(weights[i - 1], weights[i - _bx]);
                        if (weights[i] > prev) weights[i] = prev;
                    }
                }
            double sum = 0;
            for (int j = 0; j < i; j++) sum += _sse[j] * weights[j];
            _wsse[0] = sum <= 0 ? 0 : (ulong)(sum * avg + 0.5);
        }
        for (int c = 0; c < Components; c++)
        {
            int pw = PlaneW(c), ph = PlaneH(c);
            if (b < 4) { _wsse[c] = BlockSse(_org[c], _rec[c], pw, 0, 0, pw, ph); continue; }
            if (c == 0) continue;
            int bx = b * pw / w, by = b * ph / h;
            double sum = 0;
            i = 0;
            for (int y = 0; y < ph; y += by)
                for (int x = 0; x < pw; x += bx, i++) sum += BlockSse(_org[c], _rec[c], pw, x, y, Math.Min(bx, pw - x), Math.Min(by, ph - y)) * (i < weights.Length ? weights[i] : 0);
            _wsse[c] = sum <= 0 ? 0 : (ulong)(sum * avg + 0.5);
        }
    }

    protected override void Compare(Frame f, Frame r)
    {
        for (int c = 0; c < Components; c++)
        {
            Load(f, c, PlaneW(c), PlaneH(c), _org[c], Depth > 8);
            Load(r, c, PlaneW(c), PlaneH(c), _rec[c], Depth > 8);
        }
        Weighted();
        for (int c = 0; c < Components; c++)
        {
            double s = Math.Sqrt(_wsse[c]);
            _cur[c] = Average(s, double.PositiveInfinity, PlaneW(c), PlaneH(c), _maxError, 1);
            _sumDist[c] += s;
            _sumXpsnr[c] += _cur[c];
        }
        Count++;
        for (int j = 0; j < Components; j++) Meta(f, _keys[j], CFloat((float)_cur[Plane(j)]));
        if (Stats is not { } st) return;
        st.Write("n: " + Count.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(4));
        for (int c = 0; c < Components; c++) st.Write($"  XPSNR {Letters[c]}: {CFloat(_cur[c], 4)}");
        st.Write("\n");
    }

    protected override void Summary()
    {
        double min = Average(_sumDist[0], _sumXpsnr[0], PlaneW(0), PlaneH(0), _maxError, Count);
        string s = $"  {Letters[0]}: {CFloat(min, 4)}";
        for (int c = 1; c < Components; c++)
        {
            double v = Average(_sumDist[c], _sumXpsnr[c], PlaneW(c), PlaneH(c), _maxError, Count);
            min = Math.Min(min, v);
            s += $"  {Letters[c]}: {CFloat(v, 4)}";
        }
        if (Components > 1) s += $"  (minimum: {CFloat(min, 4)})";
        Info("XPSNR" + s);
        Stats?.Write($"\nXPSNR average, {Count} frames{s}\n");
    }
}
