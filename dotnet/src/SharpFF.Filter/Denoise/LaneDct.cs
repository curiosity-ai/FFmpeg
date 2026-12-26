// Port of the float DCT of libavutil/tx_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>DCT-II or DCT-III of eight signals at once, with the scale of <see cref="Util.Tx.Dct"/>. The length is a power of two from 4 to 256.</summary>
internal sealed class LaneDct
{
    private readonly bool _inverse;
    private readonly int _n;
    private readonly float[] _exp, _cos, _sin;
    private readonly float[] _fact = new float[8];
    private readonly (int Radix, int S, int M, float[] W)[] _passes;
    private readonly Vector256<float>[] _tmp, _work;

    public static bool Supports(int n) => Vector256.IsHardwareAccelerated && n is >= 4 and <= 256 && System.Numerics.BitOperations.IsPow2(n);

    public LaneDct(int n, bool inverse, float scale = 1f)
    {
        (_n, _inverse) = (n, inverse);
        _exp = new float[n / 2 * 3];
        double freq = Math.PI / (n * 2), m = inverse ? (double)scale : scale;
        for (int i = 0; i < n; i++) _exp[i] = (float)(Math.Cos(i * freq) * (inverse ? 1 : 2));
        for (int i = 0; i < n / 2; i++) _exp[n + i] = (float)(inverse ? 0.5 / Math.Sin((2 * i + 1) * freq) : Math.Cos((n - 2 * i - 1) * freq));
        double half = inverse ? -0.5 : 0.5;
        (_fact[0], _fact[2], _fact[3], _fact[4], _fact[5], _fact[6], _fact[7]) = ((float)((inverse ? 0.5 : 1) * m), (float)m, (float)-m, (float)(0.5 * m), (float)(-0.5 * m), (float)(half * m), (float)(-half * m));
        int quarter = n / 4;
        (_cos, _sin) = (new float[quarter + 1], new float[quarter + 1]);
        for (int i = 0; i <= quarter; i++)
        {
            _cos[i] = (float)Math.Cos(i * 2 * Math.PI / n);
            _sin[i] = (float)Math.Cos((n - i * 4) / 4.0 * 2 * Math.PI / n) * (inverse ? 1 : -1);
        }
        (_tmp, _work) = (new Vector256<float>[n], new Vector256<float>[n + 2]);
        var passes = new List<(int, int, int, float[])>();
        for (int left = n / 2, s = 1; left > 1;)
        {
            int r = left % 4 == 0 ? 4 : 2;
            left /= r;
            var w = new float[2 * (r - 1) * left];
            for (int k = 1; k < r; k++)
                for (int p = 0; p < left; p++)
                {
                    var (sin, cos) = Math.SinCos((inverse ? 2 : -2) * Math.PI * p * k / (r * (double)left));
                    (w[2 * ((r - 1) * p + k - 1)], w[2 * ((r - 1) * p + k - 1) + 1]) = ((float)cos, (float)sin);
                }
            passes.Add((r, s, left, w));
            s *= r;
        }
        _passes = [.. passes];
    }

    /// <summary>Complex transform of n / 2 values (re, im, re, im...); an even number of moves ends in x.</summary>
    private void Fft(Span<Vector256<float>> x)
    {
        // split radix transforms that round like the reference
        if (_n <= 16)
        {
            if (_n == 4) Radix2(x[..4], _tmp, 1, 1, _passes[0].W);
            else if (_n == 8) Four(x, _tmp, 1, _inverse);
            else Eight(x, _tmp, _inverse);
            _tmp.AsSpan(0, _n).CopyTo(x);
            return;
        }
        Span<Vector256<float>> a = x[.._n], b = _tmp;
        foreach (var (r, s, m, w) in _passes)
        {
            if (r == 4) Radix4(a, b, s, m, w, _inverse); else Radix2(a, b, s, m, w);
            var t = a;
            a = b;
            b = t;
        }
        if ((_passes.Length & 1) != 0) a.CopyTo(x);
    }

    /// <summary>ff_tx_fft4_ns of every step-th value.</summary>
    private static void Four(ReadOnlySpan<Vector256<float>> x, Span<Vector256<float>> y, int step, bool inverse)
    {
        int b = 4 * step, c = (inverse ? 6 : 2) * step, d = (inverse ? 2 : 6) * step;
        Vector256<float> t3 = x[0] - x[b], t1 = x[0] + x[b], t8 = x[d] - x[c], t6 = x[d] + x[c];
        Vector256<float> t4 = x[1] - x[b + 1], t2 = x[1] + x[b + 1], t7 = x[c + 1] - x[d + 1], t5 = x[c + 1] + x[d + 1];
        (y[0], y[1], y[2], y[3]) = (t1 + t6, t2 + t5, t3 + t7, t4 + t8);
        (y[4], y[5], y[6], y[7]) = (t1 - t6, t2 - t5, t3 - t7, t4 - t8);
    }

    /// <summary>ff_tx_fft8_ns, with the order of operations of the assembly (FFT8_AVX), which rounds differently from the C code.</summary>
    private static void Eight(ReadOnlySpan<Vector256<float>> x, Span<Vector256<float>> y, bool inverse)
    {
        Four(x, y, 2, inverse);
        int a = inverse ? 14 : 2, b = inverse ? 6 : 10, c = inverse ? 2 : 14, d = inverse ? 10 : 6;
        const float cos = 0.70710678118654752440f;
        Combine(y, 0, x[a] + x[b], x[a + 1] + x[b + 1], x[c] + x[d], x[c + 1] + x[d + 1]);
        Vector256<float> pr = x[a] - x[b], pi = x[a + 1] - x[b + 1], qr = x[c] - x[d], qi = x[c + 1] - x[d + 1];
        Combine(y, 2, (pr + pi) * cos, (pi - pr) * cos, (qr - qi) * cos, (qr + qi) * cos);
    }

    /// <summary>BUTTERFLIES for a transform of eight.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Combine(Span<Vector256<float>> y, int k, Vector256<float> t1, Vector256<float> t2, Vector256<float> t5, Vector256<float> t6)
    {
        Vector256<float> r0 = y[k], i0 = y[k + 1], r1 = y[k + 4], i1 = y[k + 5];
        Vector256<float> t3 = t5 - t1, s5 = t5 + t1, t4 = t2 - t6, s6 = t2 + t6;
        (y[k], y[k + 1], y[k + 4], y[k + 5]) = (r0 + s5, i0 + s6, r1 + t4, i1 + t3);
        (y[k + 8], y[k + 9], y[k + 12], y[k + 13]) = (r0 - s5, i0 - s6, r1 - t4, i1 - t3);
    }

    private static void Radix2(ReadOnlySpan<Vector256<float>> x, Span<Vector256<float>> y, int s, int m, float[] tw)
    {
        for (int p = 0; p < m; p++)
            for (int q = 0; q < s; q++)
            {
                int i = 2 * (p * s + q), j = i + 2 * s * m, o = 2 * (2 * p * s + q);
                Vector256<float> ar = x[i], ai = x[i + 1], br = x[j], bi = x[j + 1];
                (y[o], y[o + 1]) = (ar + br, ai + bi);
                Put(y, o + 2 * s, ar - br, ai - bi, tw, 2 * p, p == 0);
            }
    }

    private static void Radix4(ReadOnlySpan<Vector256<float>> x, Span<Vector256<float>> y, int s, int m, float[] tw, bool inverse)
    {
        for (int p = 0; p < m; p++)
            for (int q = 0; q < s; q++)
            {
                int i = 2 * (p * s + q), step = 2 * s * m, o = 2 * (4 * p * s + q);
                Vector256<float> ar = x[i], ai = x[i + 1], br = x[i + step], bi = x[i + step + 1], cr = x[i + 2 * step], ci = x[i + 2 * step + 1], dr = x[i + 3 * step], di = x[i + 3 * step + 1];
                Vector256<float> s0r = ar + cr, s0i = ai + ci, d0r = ar - cr, d0i = ai - ci, s1r = br + dr, s1i = bi + di, d1r = br - dr, d1i = bi - di;
                if (inverse) (d1r, d1i) = (-d1r, -d1i);
                (y[o], y[o + 1]) = (s0r + s1r, s0i + s1i);
                Put(y, o + 2 * s, d0r + d1i, d0i - d1r, tw, 6 * p, p == 0);
                Put(y, o + 4 * s, s0r - s1r, s0i - s1i, tw, 6 * p + 2, p == 0);
                Put(y, o + 6 * s, d0r - d1i, d0i + d1r, tw, 6 * p + 4, p == 0);
            }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(Span<Vector256<float>> y, int o, Vector256<float> r, Vector256<float> i, float[] tw, int at, bool one)
    {
        if (!one)
        {
            float wr = tw[at], wi = tw[at + 1];
            (r, i) = (r * wr - i * wi, r * wi + i * wr);
        }
        y[o] = r;
        y[o + 1] = i;
    }

    private void Middle(Span<Vector256<float>> d)
    {
        int half = _n >> 1, quarter = _n >> 2;
        ReadOnlySpan<float> f = _fact;
        var t = d[0];
        d[0] = (t + d[1]) * f[0];
        d[1] = (t - d[1]) * f[0];
        d[2 * quarter] *= f[2];
        d[2 * quarter + 1] *= f[3];
        for (int i = 1; i < quarter; i++)
        {
            int k = 2 * i, j = 2 * (half - i);
            Vector256<float> t0r = f[4] * (d[k] + d[j]), t0i = f[5] * (d[k + 1] - d[j + 1]), t1r = f[6] * (d[k + 1] + d[j + 1]), t1i = f[7] * (d[k] - d[j]);
            Vector256<float> t2r = t1r * _cos[i] - t1i * _sin[i], t2i = t1r * _sin[i] + t1i * _cos[i];
            (d[k], d[k + 1], d[j], d[j + 1]) = (t0r + t2r, t2i - t0i, t0r - t2r, t2i + t0i);
        }
    }

    /// <summary>In place.</summary>
    public void Transform(Span<Vector256<float>> x)
    {
        int n = _n, half = n >> 1;
        ReadOnlySpan<float> exp = _exp;
        x = x[..n];
        Span<Vector256<float>> d = _work;
        if (!_inverse)
        {
            for (int i = 0; i < half; i++)
            {
                Vector256<float> a = x[i], b = x[n - i - 1], t1 = (a + b) * 0.5f, t2 = (a - b) * exp[n + i];
                d[i] = t1 + t2;
                d[n - i - 1] = t1 - t2;
            }
            Fft(d);
            Middle(d);
            var next = d[1];
            for (int i = n - 2; i > 0; i -= 2)
            {
                float er = exp[n - i], ei = exp[i];
                Vector256<float> dr = d[i], di = d[i + 1];
                x[i] = er * di + ei * dr;
                x[i + 1] = next;
                next += er * dr - ei * di;
            }
            x[0] = d[0] * exp[0];
            x[1] = next;
            return;
        }
        d[0] = x[0];
        d[1] = 2f * x[n - 1];
        for (int i = n - 2; i >= 2; i -= 2)
        {
            float er = exp[n - i], ei = exp[i];
            Vector256<float> v1 = x[i], v2 = x[i - 1] - x[i + 1];
            d[i + 1] = er * v1 - ei * v2;
            d[i] = er * v2 + ei * v1;
        }
        Middle(d);
        Fft(d);
        for (int i = 0; i < half; i++)
        {
            Vector256<float> a = d[i], b = d[n - i - 1], t1 = a + b, t2 = (a - b) * exp[n + i];
            x[i] = t1 + t2;
            x[n - i - 1] = t1 - t2;
        }
    }

    /// <summary>Transposes eight rows of eight values.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Transpose(ref Vector256<float> a, ref Vector256<float> b, ref Vector256<float> c, ref Vector256<float> d, ref Vector256<float> e, ref Vector256<float> f, ref Vector256<float> g, ref Vector256<float> h)
    {
        Four(a.GetLower(), b.GetLower(), c.GetLower(), d.GetLower(), out var a0, out var a1, out var a2, out var a3);
        Four(e.GetLower(), f.GetLower(), g.GetLower(), h.GetLower(), out var b0, out var b1, out var b2, out var b3);
        Four(a.GetUpper(), b.GetUpper(), c.GetUpper(), d.GetUpper(), out var c0, out var c1, out var c2, out var c3);
        Four(e.GetUpper(), f.GetUpper(), g.GetUpper(), h.GetUpper(), out var d0, out var d1, out var d2, out var d3);
        (a, b, c, d) = (Vector256.Create(a0, b0), Vector256.Create(a1, b1), Vector256.Create(a2, b2), Vector256.Create(a3, b3));
        (e, f, g, h) = (Vector256.Create(c0, d0), Vector256.Create(c1, d1), Vector256.Create(c2, d2), Vector256.Create(c3, d3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Four(Vector128<float> a, Vector128<float> b, Vector128<float> c, Vector128<float> d, out Vector128<float> w, out Vector128<float> x, out Vector128<float> y, out Vector128<float> z)
    {
        if (Sse.IsSupported)
        {
            Vector128<float> l0 = Sse.UnpackLow(a, b), h0 = Sse.UnpackHigh(a, b), l1 = Sse.UnpackLow(c, d), h1 = Sse.UnpackHigh(c, d);
            (w, x, y, z) = (Sse.MoveLowToHigh(l0, l1), Sse.MoveHighToLow(l1, l0), Sse.MoveLowToHigh(h0, h1), Sse.MoveHighToLow(h1, h0));
            return;
        }
        (w, x, y, z) = (Vector128.Create(a[0], b[0], c[0], d[0]), Vector128.Create(a[1], b[1], c[1], d[1]), Vector128.Create(a[2], b[2], c[2], d[2]), Vector128.Create(a[3], b[3], c[3], d[3]));
    }
}
