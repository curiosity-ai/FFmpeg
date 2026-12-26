// Port of the transforms of libavutil/tx.c and tx_template.c for lengths that are no power of two (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.Intrinsics;

namespace SharpFF.Util.Tx;

/// <summary>
/// The prime factor, 3, 5, 7, 9 and 15 point and naive FFTs, split up as C does it without assembly and with the same order of operations.
/// Eight (double: four) columns are done at a time, which does not change the result.
/// </summary>
internal sealed class ExactMixed<T> where T : struct, IBinaryFloatingPointIeee754<T>
{
    private static readonly int W = Vector256<T>.Count;

    private readonly int _n, _m;                 // lengths of the first and the second transform; _m is 1 for a single one
    private readonly Leaf? _firstLeaf, _secondLeaf;
    private readonly ExactMixed<T>? _firstMixed;
    private readonly ExactFft<T>? _firstPow2, _secondPow2;
    private readonly int[] _in = [], _out = [];
    private readonly T[] _re, _im, _tr = [], _ti = [], _cr = [], _ci = [];

    public ExactMixed(int length, bool inverse)
    {
        (_re, _im) = (new T[length + 1], new T[length + 1]);
        int len1 = length is 3 or 5 or 7 or 9 or 15 ? 0 : Decompose(length, inverse);
        if (len1 == 0)
        {
            (_n, _m, _firstLeaf) = (length, 1, new(length, inverse));
            return;
        }
        int len2 = length / len1;
        if (!BitOperations.IsPow2(len2)) (len1, len2) = (len2, len1);
        (_n, _m) = (len1, len2);
        if (BitOperations.IsPow2(len1)) _firstPow2 = new(len1, inverse);
        else if (len1 is 3 or 5 or 7 or 9 or 15 || Decompose(len1, inverse) == 0) _firstLeaf = new(len1, inverse);
        else _firstMixed = new(len1, inverse);
        if (BitOperations.IsPow2(len2)) _secondPow2 = new(len2, inverse);
        else _secondLeaf = new(len2, inverse);
        (_tr, _ti) = (new T[length], new T[length]);
        if (_firstLeaf is null) (_cr, _ci) = (new T[len1], new T[len1]);
        (_in, _out) = (new int[length], new int[length]);
        long mInv = Inverse(len2, len1), nInv = Inverse(len1, len2);
        for (int j = 0; j < len2; j++)
            for (int i = 0; i < len1; i++)
            {
                _in[i * len2 + j] = (int)(((long)i * len2 + (long)j * len1) % length);
                _out[i * len2 + j] = (int)((i * len2 * mInv % length + j * len1 * nInv % length) % length);
            }
    }

    private static int Inverse(int n, int m)
    {
        n %= m;
        for (int x = 1; x < m; x++)
            if ((long)n * x % m == 1) return x;
        return 0;
    }

    /// <summary>ff_tx_decompose_length: the factor with the highest priority, or 0.</summary>
    private static int Decompose(int length, bool inverse)
    {
        int best = 0, bestPriority = 0;
        int two = 1 << BitOperations.TrailingZeroCount(length);
        ReadOnlySpan<int> factors = [two, 3, 5, 7, 9, 15];
        foreach (int f in factors)
        {
            if (f is 1 or > 131072 || length % f != 0 || BigInteger.GreatestCommonDivisor(f, length / f) != 1) continue;
            int p = f == two ? 96 * f : (64 + (inverse || f == 15 ? 0 : 64) + 16 * f) * f;
            if (p > bestPriority) (best, bestPriority) = (f, p);
        }
        return best;
    }

    /// <summary>Interleaved input to split output, which is valid until the next call.</summary>
    public void Split(ReadOnlySpan<T> src, out Span<T> re, out Span<T> im)
    {
        int n = _n * _m;
        src = src[..(2 * n)];
        re = _re.AsSpan(0, n);
        im = _im.AsSpan(0, n);
        // The second half of the work buffers is not needed here: take the input apart in place of the output.
        for (int i = 0; i < re.Length; i++) (re[i], im[i]) = (src[2 * i], src[2 * i + 1]);
        Run(re, im, re, im);
    }

    /// <summary>All input is read before output is written, so both may be the same.</summary>
    private void Run(ReadOnlySpan<T> xr, ReadOnlySpan<T> xi, Span<T> yr, Span<T> yi)
    {
        int n = _n, m = _m;
        if (m == 1)
        {
            var leaf = _firstLeaf!;
            Span<T> lr = leaf.InRe, li = leaf.InIm;
            for (int j = 0; j < n; j++) (lr[j * W], li[j * W]) = (xr[j], xi[j]);
            leaf.Run();
            lr = leaf.OutRe;
            li = leaf.OutIm;
            for (int j = 0; j < n; j++) (yr[j], yi[j]) = (lr[j * W], li[j * W]);
            return;
        }
        Span<T> tr = _tr, ti = _ti;
        if (_firstLeaf is { } first)
        {
            Span<T> ar = first.InRe, ai = first.InIm;
            for (int i = 0; i < m; i += W)
            {
                int count = Math.Min(W, m - i);
                for (int j = 0; j < n; j++)
                {
                    var map = _in.AsSpan(j * m + i, count);
                    Span<T> r = ar.Slice(j * W, count), s = ai.Slice(j * W, count);
                    for (int c = 0; c < map.Length; c++) (r[c], s[c]) = (xr[map[c]], xi[map[c]]);
                }
                first.Run();
                for (int j = 0; j < n; j++)
                {
                    first.OutRe.Slice(j * W, count).CopyTo(tr[(j * m + i)..]);
                    first.OutIm.Slice(j * W, count).CopyTo(ti[(j * m + i)..]);
                }
            }
        }
        else
        {
            Span<T> cr = _cr, ci = _ci;
            for (int i = 0; i < m; i++)
            {
                for (int j = 0; j < cr.Length; j++)
                {
                    int k = _in[j * m + i];
                    (cr[j], ci[j]) = (xr[k], xi[k]);
                }
                scoped Span<T> r = cr, s = ci;
                if (_firstMixed is { } mixed) mixed.Run(cr, ci, cr, ci);
                else _firstPow2!.Split(cr, ci, out r, out s);
                for (int j = 0; j < r.Length; j++) (tr[j * m + i], ti[j * m + i]) = (r[j], s[j]);
            }
        }
        if (_secondPow2 is { } pow2)
        {
            for (int j = 0; j < n; j++)
            {
                pow2.Split(tr.Slice(j * m, m), ti.Slice(j * m, m), out var r, out var s);
                var map = _out.AsSpan(j * m, m);
                for (int i = 0; i < map.Length; i++) (yr[map[i]], yi[map[i]]) = (r[i], s[i]);
            }
            return;
        }
        var second = _secondLeaf!;
        Span<T> br = second.InRe, bi = second.InIm, or = second.OutRe, oi = second.OutIm;
        for (int j = 0; j < n; j += W)
        {
            int count = Math.Min(W, n - j);
            for (int c = 0; c < count; c++)
            {
                Span<T> r = tr.Slice((j + c) * m, m), s = ti.Slice((j + c) * m, m);
                for (int i = 0; i < r.Length; i++) (br[i * W + c], bi[i * W + c]) = (r[i], s[i]);
            }
            second.Run();
            for (int c = 0; c < count; c++)
            {
                var map = _out.AsSpan((j + c) * m, m);
                for (int i = 0; i < map.Length; i++) (yr[map[i]], yi[map[i]]) = (or[i * W + c], oi[i * W + c]);
            }
        }
    }

    /// <summary>A transform that is not split up further, for a vector of columns: value c of column i is at i * W + c.</summary>
    private sealed class Leaf
    {
        private readonly int _length;
        private readonly bool _inverse;
        private readonly int[] _map;
        private readonly T[] _tab = [], _wr = [], _wi = [], _xr, _xi, _yr, _yi;
        private readonly Vector256<T>[] _v;

        public Leaf(int length, bool inverse)
        {
            (_length, _inverse) = (length, inverse);
            (_xr, _xi, _yr, _yi) = (new T[length * W], new T[length * W], new T[length * W], new T[length * W]);
            _map = new int[length];
            for (int i = 0; i < length; i++) _map[i] = i;
            _v = new Vector256<T>[60];
            switch (length)
            {
                case 3 or 5 or 7 or 9:
                    if (inverse) _map.AsSpan(1).Reverse();
                    break;
                case 15:
                    for (int m = 0; m < 5; m++)
                        for (int n = 0; n < 3; n++)
                            if (inverse) _map[(m * 3 + n * 5) % 15] = m * 3 + n;
                            else _map[m * 3 + n] = (m * 3 + n * 5) % 15;
                    if (inverse)
                        for (int w = 1; w <= 7; w++) (_map[w], _map[15 - w]) = (_map[15 - w], _map[w]);
                    break;
                case <= 1024:
                    double phase = Phase;
                    (_wr, _wi) = (new T[length * length], new T[length * length]);
                    for (int i = 0; i < length; i++)
                        for (int j = 0; j < length; j++)
                        {
                            double factor = phase * i * j;
                            (_wr[i * j], _wi[i * j]) = (T.CreateTruncating(Math.Cos(factor)), T.CreateTruncating(Math.Sin(factor)));
                        }
                    break;
            }
            const double Pi2 = 2 * Math.PI;
            double[] tab = length switch
            {
                3 or 5 or 15 => [Math.Cos(Pi2 / 5), Math.Cos(Pi2 / 10), Math.Sin(Pi2 / 5), Math.Sin(Pi2 / 10), Math.Cos(Pi2 / 12), Math.Cos(Pi2 / 12), Math.Cos(Pi2 / 6)],
                7 => [Math.Cos(Pi2 / 7), Math.Sin(Pi2 / 7), Math.Sin(Pi2 / 28), Math.Cos(Pi2 / 28), Math.Cos(Pi2 / 14), Math.Sin(Pi2 / 14)],
                9 => [Math.Cos(Pi2 / 3), Math.Sin(Pi2 / 3), Math.Cos(Pi2 / 9), Math.Sin(Pi2 / 9), Math.Cos(Pi2 / 36), Math.Sin(Pi2 / 36), 0, 0],
                _ => [],
            };
            _tab = [.. tab.Select(T.CreateTruncating)];
            if (length == 9) (_tab[6], _tab[7]) = (_tab[2] + _tab[5], _tab[3] - _tab[4]);
        }

        private double Phase => _inverse ? 2.0 * Math.PI / _length : -2.0 * Math.PI / _length;

        public Span<T> InRe => _xr;
        public Span<T> InIm => _xi;
        public Span<T> OutRe => _yr;
        public Span<T> OutIm => _yi;

        public void Run()
        {
            if (_tab.Length == 0)
            {
                Naive();
                return;
            }
            // in: re 0..14, im 15..29; out: re 30..44, im 45..59
            Span<Vector256<T>> v = _v;
            int n = _length;
            for (int i = 0; i < _map.Length; i++)
            {
                v[i] = Vector256.Create<T>(_xr.AsSpan(_map[i] * W, W));
                v[15 + i] = Vector256.Create<T>(_xi.AsSpan(_map[i] * W, W));
            }
            Span<Vector256<T>> xr = v[..15], xi = v.Slice(15, 15), yr = v.Slice(30, 15), yi = v.Slice(45, 15);
            switch (n)
            {
                case 3: Three(xr, xi, yr, yi, 1); break;
                case 5: Five(xr, xi, yr, yi, 0, 1, 2, 3, 4); break;
                case 7: Seven(xr, xi, yr, yi); break;
                case 9: Nine(xr, xi, yr, yi); break;
                default:
                    for (int i = 0; i < 5; i++) Three(xr[(3 * i)..], xi[(3 * i)..], yr[i..], yi[i..], 5);
                    Five(yr, yi, xr, xi, 0, 6, 12, 3, 9);
                    Five(yr[5..], yi[5..], xr, xi, 10, 1, 7, 13, 4);
                    Five(yr[10..], yi[10..], xr, xi, 5, 11, 2, 8, 14);
                    yr = xr;
                    yi = xi;
                    break;
            }
            for (int i = 0; i < n; i++)
            {
                yr[i].CopyTo(_yr.AsSpan(i * W, W));
                yi[i].CopyTo(_yi.AsSpan(i * W, W));
            }
        }

        private void Naive()
        {
            int n = _length;
            double phase = Phase;
            for (int i = 0; i < n; i++)
            {
                Vector256<T> sr = default, si = default;
                ReadOnlySpan<T> xr = _xr, xi = _xi, wr = _wr, wi = _wi;
                int k = 0;
                for (int j = 0; j < n; j++, k += i)
                {
                    T c, s;
                    if (wr.Length > 0) (c, s) = (wr[k], wi[k]);
                    else
                    {
                        double factor = phase * i * j;
                        (c, s) = (T.CreateTruncating(Math.Cos(factor)), T.CreateTruncating(Math.Sin(factor)));
                    }
                    Vector256<T> ar = Vector256.Create(xr[..W]), ai = Vector256.Create(xi[..W]), br = Vector256.Create(c), bi = Vector256.Create(s);
                    xr = xr[W..];
                    xi = xi[W..];
                    sr += ar * br - ai * bi;
                    si += ar * bi + ai * br;
                }
                sr.CopyTo(_yr.AsSpan(i * W, W));
                si.CopyTo(_yi.AsSpan(i * W, W));
            }
        }

        private void Three(ReadOnlySpan<Vector256<T>> xr, ReadOnlySpan<Vector256<T>> xi, Span<Vector256<T>> yr, Span<Vector256<T>> yi, int stride)
        {
            T c8 = _tab[4], c9 = _tab[5], c10 = _tab[6];
            Vector256<T> t0r = xr[0], t0i = xi[0], t1r = xi[1] - xi[2], t2i = xi[1] + xi[2], t1i = xr[1] - xr[2], t2r = xr[1] + xr[2];
            yr[0] = t0r + t2r;
            yi[0] = t0i + t2i;
            t1r = t1r * c8;
            t1i = t1i * c9;
            t2r = t2r * c10;
            t2i = t2i * c10;
            yr[stride] = t0r - t2r + t1r;
            yi[stride] = t0i - t2i - t1i;
            yr[2 * stride] = t0r - t2r - t1r;
            yi[2 * stride] = t0i - t2i + t1i;
        }

        private void Five(ReadOnlySpan<Vector256<T>> xr, ReadOnlySpan<Vector256<T>> xi, Span<Vector256<T>> yr, Span<Vector256<T>> yi, int d0, int d1, int d2, int d3, int d4)
        {
            T c0 = _tab[0], c2 = _tab[1], c4 = _tab[2], c6 = _tab[3];
            Vector256<T> dr = xr[0], di = xi[0];
            Vector256<T> t1i = xr[1] - xr[4], t0r = xr[1] + xr[4], t1r = xi[1] - xi[4], t0i = xi[1] + xi[4];
            Vector256<T> t3i = xr[2] - xr[3], t2r = xr[2] + xr[3], t3r = xi[2] - xi[3], t2i = xi[2] + xi[3];
            yr[d0] = dr + t0r + t2r;
            yi[d0] = di + t0i + t2i;
            Vector256<T> t4r = t2r * c0 - t0r * c2, t4i = t2i * c0 - t0i * c2;
            t0r = t0r * c0 - t2r * c2;
            t0i = t0i * c0 - t2i * c2;
            Vector256<T> t5r = t3r * c4 - t1r * c6, t5i = t3i * c4 - t1i * c6;
            t1r = t3r * c6 + t1r * c4;
            t1i = t3i * c6 + t1i * c4;
            Vector256<T> z0r = t0r - t1r, z3r = t0r + t1r, z0i = t0i - t1i, z3i = t0i + t1i;
            Vector256<T> z2r = t4r - t5r, z1r = t4r + t5r, z2i = t4i - t5i, z1i = t4i + t5i;
            yr[d1] = dr + z3r;
            yi[d1] = di + z0i;
            yr[d2] = dr + z2r;
            yi[d2] = di + z1i;
            yr[d3] = dr + z1r;
            yi[d3] = di + z2i;
            yr[d4] = dr + z0r;
            yi[d4] = di + z3i;
        }

        private void Seven(ReadOnlySpan<Vector256<T>> xr, ReadOnlySpan<Vector256<T>> xi, Span<Vector256<T>> yr, Span<Vector256<T>> yi)
        {
            T ar = _tab[0], ai = _tab[1], br = _tab[2], bi = _tab[3], cr = _tab[4], ci = _tab[5];
            Vector256<T> dr = xr[0], di = xi[0];
            Vector256<T> t1r = xr[1] - xr[6], t0r = xr[1] + xr[6], t1i = xi[1] - xi[6], t0i = xi[1] + xi[6];
            Vector256<T> t3r = xr[2] - xr[5], t2r = xr[2] + xr[5], t3i = xi[2] - xi[5], t2i = xi[2] + xi[5];
            Vector256<T> t5r = xr[3] - xr[4], t4r = xr[3] + xr[4], t5i = xi[3] - xi[4], t4i = xi[3] + xi[4];
            yr[0] = dr + t0r + t2r + t4r;
            yi[0] = di + t0i + t2i + t4i;
            Vector256<T> z0r = t0r * ar - t4r * cr - t2r * br, z1r = t4r * ar - t0r * br - t2r * cr, z2r = t2r * ar - t0r * cr - t4r * br;
            Vector256<T> z0i = t0i * ar - t2i * br - t4i * cr, z1i = t4i * ar - t0i * br - t2i * cr, z2i = t2i * ar - t0i * cr - t4i * br;
            t0r = t1i * ci + t5i * bi - t3i * ai;
            t2r = t5i * ai + t3i * ci - t1i * bi;
            t4r = t5i * ci + t3i * bi + t1i * ai;
            t0i = t1r * ai + t3r * bi + t5r * ci;
            t2i = t3r * ci + t5r * ai - t1r * bi;
            t4i = t1r * ci + t5r * bi - t3r * ai;
            (t1r, z0r) = (z0r - t4r, z0r + t4r);
            (t3r, z1r) = (z1r - t2r, z1r + t2r);
            (t5r, z2r) = (z2r - t0r, z2r + t0r);
            (t1i, z0i) = (z0i - t0i, z0i + t0i);
            (t3i, z1i) = (z1i - t2i, z1i + t2i);
            (t5i, z2i) = (z2i - t4i, z2i + t4i);
            yr[1] = dr + z0r;
            yi[1] = di + t1i;
            yr[2] = dr + t3r;
            yi[2] = di + z1i;
            yr[3] = dr + z2r;
            yi[3] = di + t5i;
            yr[4] = dr + t5r;
            yi[4] = di + z2i;
            yr[5] = dr + z1r;
            yi[5] = di + t3i;
            yr[6] = dr + t1r;
            yi[6] = di + z0i;
        }

        private void Nine(ReadOnlySpan<Vector256<T>> xr, ReadOnlySpan<Vector256<T>> xi, Span<Vector256<T>> yr, Span<Vector256<T>> yi)
        {
            Half(xr, out var dr, out var t1r, out var t3r, out var t5r, out var t7r, out var a1r, out var a2r, out var a3r, out var a4r, yr);
            Half(xi, out var di, out var t1i, out var t3i, out var t5i, out var t7i, out var a1i, out var a2i, out var a3i, out var a4i, yi);
            Odd(t1r, t3r, t5r, t7r, out var b1r, out var b2r, out var b3r, out var b4r);
            Odd(t1i, t3i, t5i, t7i, out var b1i, out var b2i, out var b3i, out var b4i);
            yr[1] = a1r + b1i;
            yi[1] = a1i - b1r;
            yr[2] = a2r + b2i;
            yi[2] = a2i - b2r;
            yr[3] = a3r + b3i;
            yi[3] = a3i - b3r;
            yr[4] = a4r + b4i;
            yi[4] = a4i - b4r;
            yr[5] = a4r - b4i;
            yi[5] = a4i + b4r;
            yr[6] = a3r - b3i;
            yi[6] = a3i + b3r;
            yr[7] = a2r - b2i;
            yi[7] = a2i + b2r;
            yr[8] = a1r - b1i;
            yi[8] = a1i + b1r;
        }

        /// <summary>The butterflies and the x values of fft9 for the real or the imaginary parts, and output 0.</summary>
        private void Half(ReadOnlySpan<Vector256<T>> x, out Vector256<T> dc, out Vector256<T> t1, out Vector256<T> t3, out Vector256<T> t5, out Vector256<T> t7,
            out Vector256<T> x1, out Vector256<T> x2, out Vector256<T> x3, out Vector256<T> x4, Span<Vector256<T>> y)
        {
            dc = x[0];
            t1 = x[1] - x[8];
            t3 = x[2] - x[7];
            t5 = x[3] - x[6];
            t7 = x[4] - x[5];
            Vector256<T> t0 = x[1] + x[8], t2 = x[2] + x[7], t4 = x[3] + x[6], t6 = x[4] + x[5];
            Vector256<T> w0 = t0 - t6, w1 = t2 - t6, z0 = dc + t4, z1 = t0 + t2 + t6;
            y[0] = z0 + z1;
            x3 = z0 + z1 * _tab[0];
            z0 = dc + t4 * _tab[0];
            x1 = w0 * _tab[2] + w1 * _tab[5];
            x2 = w0 * _tab[5] - w1 * _tab[6];
            x4 = x1 + x2;
            x1 = z0 + x1;
            x2 = z0 + x2;
            x4 = z0 - x4;
        }

        /// <summary>The y values of fft9.</summary>
        private void Odd(Vector256<T> t1, Vector256<T> t3, Vector256<T> t5, Vector256<T> t7, out Vector256<T> y1, out Vector256<T> y2, out Vector256<T> y3, out Vector256<T> y4)
        {
            Vector256<T> w2 = t1 - t7, w3 = t3 + t7;
            y3 = (t1 - t3 + t7) * _tab[1];
            y1 = w2 * _tab[3] + w3 * _tab[4];
            y2 = w2 * _tab[4] - w3 * _tab[7];
            var y0 = t5 * _tab[1];
            y4 = y1 - y2;
            y1 = y0 + y1;
            y2 = y2 - y0;
            y4 = y0 - y4;
        }
    }
}
