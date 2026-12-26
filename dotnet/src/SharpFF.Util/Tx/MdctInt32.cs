// Port of the int32 instance of libavutil/tx_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Util.Tx;

/// <summary>
/// AV_TX_INT32_MDCT for lengths 2^n and 15 * 2^n, with the rounding of the C code. Same conventions as <see cref="Mdct"/>.
/// Create once per size; not thread safe; never allocates per call. src and dst must not overlap.
/// </summary>
public sealed class MdctInt32
{
    private readonly bool _inverse, _full;
    private readonly int _n2, _m; // complex length, power of two part (15 * _m == _n2 or _m == _n2)
    private readonly int[] _exp, _z, _map, _subMap, _outMap, _tmp;
    private readonly int[][] _tabs; // [log2 len] = cos, reversed sin
    private static readonly int[] s_tab53 =
        [Rescale(Math.Cos(2 * Math.PI / 5)), Rescale(Math.Cos(2 * Math.PI / 10)), Rescale(Math.Sin(2 * Math.PI / 5)), Rescale(Math.Sin(2 * Math.PI / 10)), Rescale(Math.Cos(2 * Math.PI / 12)), Rescale(Math.Cos(2 * Math.PI / 6))];
    private static readonly int[][] s_tabs = new int[18][];

    public int Length { get; }

    public MdctInt32(int length, bool inverse, float scale = 1f, bool full = false)
    {
        (Length, _inverse, _full, _n2) = (length, inverse, full, length / 2);
        bool pfa = _n2 % 15 == 0;
        _m = pfa ? _n2 / 15 : _n2;
        if ((length & 1) != 0 || _m < 2 || (_m & (_m - 1)) != 0) throw SharpFFException.InvalidArgument($"MDCT length {length} not supported");
        int log = int.Log2(_m), inv = inverse ? 1 : 0;
        for (int l = 3; l <= log; l++) s_tabs[l] ??= Table(1 << l);
        _tabs = s_tabs;
        _z = new int[2 * _n2];
        _tmp = new int[60];
        _outMap = [];
        _map = new int[_n2];
        _subMap = new int[_m];
        for (int i = 0; i < _m; i++)
        {
            int k = -Permute(i, _m, inv) & (_m - 1);
            if (pfa || !inverse) _subMap[k] = i;
            else _subMap[i] = k;
        }
        if (!pfa) _map = _subMap;
        else
        {   // ff_tx_gen_compound_mapping and TX_EMBED_INPUT_PFA_MAP
            const int n = 15;
            int m = _m, mInv = Inv(m, n), nInv = Inv(n, m);
            _outMap = new int[_n2];
            for (int j = 0; j < m; j++)
                for (int i = 0; i < n; i++)
                {
                    _map[j * n + i] = (i * m + j * n) % _n2;
                    _outMap[(i * m * mInv + j * n * nInv) % _n2] = i * m + j;
                }
            if (inverse) for (int i = 0; i < m; i++) _map.AsSpan(i * n + 1, n - 1).Reverse();
            var t = new int[n];
            for (int k = 0; k < _n2; k += n)
            {
                Array.Copy(_map, k, t, 0, n);
                for (int m5 = 0; m5 < 5; m5++) for (int n3 = 0; n3 < 3; n3++) _map[k + m5 * 3 + n3] = t[(m5 * 3 + n3 * 5) % 15];
            }
        }
        double theta = (scale < 0 ? _n2 : 0) + 1.0 / 8.0, sc = Math.Sqrt(Math.Abs((double)scale));
        _exp = new int[4 * _n2]; // for the inverse followed by a copy in input order
        for (int i = 0; i < _n2; i++)
        {
            double alpha = Math.PI / 2 * (i + theta) / _n2;
            (_exp[2 * i], _exp[2 * i + 1]) = (Rescale(Math.Cos(alpha) * sc), Rescale(Math.Sin(alpha) * sc));
        }
        if (inverse) for (int i = 0; i < _n2; i++) (_exp[2 * (_n2 + i)], _exp[2 * (_n2 + i) + 1]) = (_exp[2 * _map[i]], _exp[2 * _map[i] + 1]);
    }

    private static int Rescale(double x) => (int)Math.Clamp((long)MathF.Round((float)(x * 2147483648.0)), int.MinValue, int.MaxValue);

    private static int[] Table(int len)
    {   // cos(k), then -/+ the matching sines: interleaved (cos[k], cos[len/4 - k]) pairs
        int n4 = len / 4;
        var cos = new int[n4 + 1];
        for (int i = 0; i < n4; i++) cos[i] = Rescale(Math.Cos(i * (2 * Math.PI / len)));
        var t = new int[2 * n4];
        for (int i = 0; i < n4; i++) (t[2 * i], t[2 * i + 1]) = (cos[i], cos[n4 - i]);
        return t;
    }

    private static int Inv(int n, int m)
    {
        n %= m;
        for (int x = 1; x < m; x++) if (n * x % m == 1) return x;
        return 0;
    }

    private static int Permute(int i, int len, int inv)
    {
        len >>= 1;
        if (len <= 1) return i & 1;
        if ((i & len) == 0) return Permute(i, len, inv) * 2;
        len >>= 1;
        return Permute(i, len, inv) * 4 + 1 - 2 * (((i & len) == 0 ? 1 : 0) ^ inv);
    }

    public void Transform(ReadOnlySpan<int> src, Span<int> dst, int stride = 1)
    {
        if (!_inverse) Forward(src[..(2 * Length)], dst, stride);
        else if (!_full) Inverse(src, dst[..Length], stride);
        else
        {
            int n = Length, n2 = _n2;
            dst = dst[..(2 * n)];
            Inverse(src, dst.Slice(n2, n), stride);
            for (int i = 0; i < n2; i++)
            {
                dst[i] = -dst[n - i - 1];
                dst[2 * n - i - 1] = dst[n + i];
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Fold(int x, int y) => (x + y + 32) >> 6;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Round(long acc) => (int)((acc + 0x40000000) >> 31);

    private void Forward(ReadOnlySpan<int> s, Span<int> dst, int stride)
    {
        int n = _n2, n4 = n / 2, n3 = 3 * n;
        Span<int> z = _z, e = _exp.AsSpan(0, 2 * n), t = _tmp.AsSpan(0, 30);
        for (int i = 0; i < n; i++)
        {
            bool pfa = _outMap.Length > 0;
            int k = 2 * (pfa ? _map[i] : i), re, im;
            if (k < n)
            {
                re = Fold(-s[n + k], s[n - 1 - k]);
                im = Fold(-s[n3 + k], -s[n3 - 1 - k]);
            }
            else
            {
                re = Fold(-s[n + k], -s[5 * n - 1 - k]);
                im = Fold(s[k - n], -s[n3 - 1 - k]);
            }
            long er = e[k], ei = e[k + 1];
            int oim = Round(er * re - ei * im), ore = Round(ei * re + er * im);
            if (!pfa)
            {
                int at = 2 * _map[i];
                (z[at], z[at + 1]) = (ore, oim);
                continue;
            }
            int j = i % 15;
            (t[2 * j], t[2 * j + 1]) = (ore, oim);
            if (j == 14) Fft15(z[(2 * _subMap[i / 15])..], t, _m);
        }
        RunFfts(z);
        for (int i = 0; i < n4; i++)
        {
            int i0 = n4 + i, i1 = n4 - i - 1, a = 2 * Out(i0), b = 2 * Out(i1);
            long r0 = z[a], m0 = z[a + 1], r1 = z[b], m1 = z[b + 1], c0 = e[2 * i0], d0 = e[2 * i0 + 1], c1 = e[2 * i1], d1 = e[2 * i1 + 1];
            dst[(2 * i1 + 1) * stride] = Round(d0 * r0 - c0 * m0);
            dst[2 * i0 * stride] = Round(c0 * r0 + d0 * m0);
            dst[(2 * i0 + 1) * stride] = Round(d1 * r1 - c1 * m1);
            dst[2 * i1 * stride] = Round(c1 * r1 + d1 * m1);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Out(int i) => _outMap.Length > 0 ? _outMap[i] : i;

    private void RunFfts(Span<int> z)
    {
        for (int i = 0; i < _n2; i += _m) FftNs(z.Slice(2 * i, 2 * _m));
    }

    private void Inverse(ReadOnlySpan<int> src, Span<int> dst, int stride)
    {
        int n = _n2, n4 = n / 2, last = (2 * n - 1) * stride;
        bool pfa = _outMap.Length > 0;
        Span<int> z = _z, t = _tmp.AsSpan(0, 30);
        ReadOnlySpan<int> pre = _exp.AsSpan(2 * n, 2 * n), e = _exp.AsSpan(0, 2 * n), map = _map.AsSpan(0, n);
        for (int i = 0; i < map.Length; i++)
        {
            int k = 2 * map[i] * stride;
            long re = src[last - k], im = src[k], er = pre[2 * i], ei = pre[2 * i + 1];
            int ore = Round(er * re - ei * im), oim = Round(ei * re + er * im);
            if (!pfa)
            {
                (z[2 * i], z[2 * i + 1]) = (ore, oim);
                continue;
            }
            int j = i % 15;
            (t[2 * j], t[2 * j + 1]) = (ore, oim);
            if (j == 14) Fft15(z[(2 * _subMap[i / 15])..], t, _m);
        }
        RunFfts(z);
        dst = dst[..(2 * n)];
        for (int i = 0; i < n4; i++)
        {
            int i0 = n4 + i, i1 = n4 - i - 1, a = 2 * Out(i0), b = 2 * Out(i1);
            // CMUL(z[i1].re, z[i0].im, src1.im, src1.re, exp[i1].im, exp[i1].re) and the same with 0 and 1 swapped
            long r1 = z[b + 1], m1 = z[b], r0 = z[a + 1], m0 = z[a], c0 = e[2 * i0], d0 = e[2 * i0 + 1], c1 = e[2 * i1], d1 = e[2 * i1 + 1];
            dst[2 * i1] = Round(d1 * r1 - c1 * m1);
            dst[2 * i0 + 1] = Round(c1 * r1 + d1 * m1);
            dst[2 * i0] = Round(d0 * r0 - c0 * m0);
            dst[2 * i1 + 1] = Round(c0 * r0 + d0 * m0);
        }
    }

    // --- FFTs on interleaved, already permuted data

    private void FftNs(Span<int> z)
    {
        switch (z.Length)
        {
            case 4:
                (z[0], z[2]) = (z[0] + z[2], z[0] - z[2]);
                (z[1], z[3]) = (z[1] + z[3], z[1] - z[3]);
                break;
            case 8: Fft4(z); break;
            case 16: Fft8(z); break;
            default:
                int n = z.Length;
                FftNs(z[..(n / 2)]);
                FftNs(z.Slice(n / 2, n / 4));
                FftNs(z[(n / 4 * 3)..]);
                Combine(z, _tabs[int.Log2(n) - 1], n == 32);
                break;
        }
    }

    private static void Fft4(Span<int> z)
    {
        z = z[..8];
        int t1 = z[0] + z[2], t3 = z[0] - z[2], t6 = z[6] + z[4], t8 = z[6] - z[4], t2 = z[1] + z[3], t4 = z[1] - z[3], t5 = z[5] + z[7], t7 = z[5] - z[7];
        (z[0], z[4]) = (t1 + t6, t1 - t6);
        (z[3], z[7]) = (t4 + t8, t4 - t8);
        (z[2], z[6]) = (t3 + t7, t3 - t7);
        (z[1], z[5]) = (t2 + t5, t2 - t5);
    }

    private void Fft8(Span<int> z)
    {
        z = z[..16];
        Fft4(z);
        int t1 = z[8] + z[10], t2 = z[9] + z[11], t5 = z[12] + z[14], t6 = z[13] + z[15];
        (z[10], z[11], z[14], z[15]) = (z[8] - z[10], z[9] - z[11], z[12] - z[14], z[13] - z[15]);
        Butterflies(z, 0, 4, 8, 12, t1, t2, t5, t6);
        var c = _tabs[3];
        TransformOne(z, 2, 6, 10, 14, c[2], c[2]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterflies(Span<int> z, int a0, int a1, int a2, int a3, int t1, int t2, int t5, int t6)
    {
        int r0 = z[a0], i0 = z[a0 + 1], r1 = z[a1], i1 = z[a1 + 1], t3 = t5 - t1, t4 = t2 - t6;
        t5 += t1;
        t6 += t2;
        (z[a2], z[a0]) = (r0 - t5, r0 + t5);
        (z[a3 + 1], z[a1 + 1]) = (i1 - t3, i1 + t3);
        (z[a3], z[a1]) = (r1 - t4, r1 + t4);
        (z[a2 + 1], z[a0 + 1]) = (i0 - t6, i0 + t6);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TransformOne(Span<int> z, int a0, int a1, int a2, int a3, long wre, long wim)
    {
        long r2 = z[a2], i2 = z[a2 + 1], r3 = z[a3], i3 = z[a3 + 1];
        Butterflies(z, a0, a1, a2, a3, Round(wre * r2 + wim * i2), Round(wre * i2 - wim * r2), Round(wre * r3 - wim * i3), Round(wim * r3 + wre * i3));
    }

    /// <summary>ff_tx_fft_sr_combine; for 16 points the first butterfly has no multiplications.</summary>
    private static void Combine(Span<int> z, int[] table, bool sixteen)
    {
        int q = z.Length / 4;
        ReadOnlySpan<int> w = table.AsSpan(0, q);
        Span<int> a = z[..q], b = z.Slice(q, q), c = z.Slice(2 * q, q), d = z.Slice(3 * q, q);
        int i = 0;
        if (sixteen)
        {
            Butterflies(z, 0, q, 2 * q, 3 * q, c[0], c[1], d[0], d[1]);
            i = 2;
        }
        else if (Avx2.IsSupported)
            for (; i < q; i += 8)
            {
                Vector256<int> t = Vector256.Create(w.Slice(i, 8)), wim = Avx2.Shuffle(t, 0xF5), va = Vector256.Create((ReadOnlySpan<int>)a.Slice(i, 8)), vb = Vector256.Create((ReadOnlySpan<int>)b.Slice(i, 8));
                Vector256<int> x = MulComplex(Vector256.Create((ReadOnlySpan<int>)c.Slice(i, 8)), t, wim, true), y = MulComplex(Vector256.Create((ReadOnlySpan<int>)d.Slice(i, 8)), t, wim, false);
                Vector256<int> s = x + y, u = Avx2.Shuffle(x - y, 0xB1), sign = Vector256.Create(0, -1, 0, -1, 0, -1, 0, -1);
                u = (u ^ sign) - sign;
                (va + s).CopyTo(a[i..]);
                (va - s).CopyTo(c[i..]);
                (vb + u).CopyTo(b[i..]);
                (vb - u).CopyTo(d[i..]);
            }
        for (; i < q; i += 2) TransformOne(z, i, q + i, 2 * q + i, 3 * q + i, w[i], w[i + 1]);
    }

    /// <summary>v * (w.re, -/+ w.im) with rounding, for 4 complex numbers; wim holds w.im in the even lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> MulComplex(Vector256<int> v, Vector256<int> wre, Vector256<int> wim, bool conjugate)
    {
        var im = (v.AsUInt64() >>> 32).AsInt32();
        Vector256<long> rr = Avx2.Multiply(v, wre), ii = Avx2.Multiply(im, wim), ri = Avx2.Multiply(v, wim), ir = Avx2.Multiply(im, wre), round = Vector256.Create(0x40000000L);
        var re = (conjugate ? rr + ii : rr - ii) + round;
        var mi = (conjugate ? ir - ri : ir + ri) + round;
        return Avx2.Blend((re >>> 31).AsInt32(), (mi << 1).AsInt32(), 0xAA);
    }

    private static void Fft15(Span<int> o, Span<int> z, int stride)
    {
        Span<int> t = stackalloc int[30];
        for (int i = 0; i < 5; i++) Fft3(t, 2 * i, z.Slice(6 * i, 6));
        Fft5(o, t[..10], stride, 0, 6, 12, 3, 9);
        Fft5(o, t.Slice(10, 10), stride, 10, 1, 7, 13, 4);
        Fft5(o, t.Slice(20, 10), stride, 5, 11, 2, 8, 14);
    }

    private static void Fft3(Span<int> o, int at, ReadOnlySpan<int> z)
    {
        int[] tab = s_tab53;
        int r0 = z[0], i0 = z[1], r1 = z[3] - z[5], i2 = z[3] + z[5], i1 = z[2] - z[4], r2 = z[2] + z[4];
        long m0 = (long)tab[4] * r1, m1 = (long)tab[4] * i1, m2 = (long)tab[5] * r2, m3 = (long)tab[5] * i2;
        (o[at], o[at + 1]) = (r0 + r2, i0 + i2);
        (o[at + 10], o[at + 11]) = (r0 - Round(m2 + m0), i0 - Round(m3 - m1));
        (o[at + 20], o[at + 21]) = (r0 - Round(m2 - m0), i0 - Round(m3 + m1));
    }

    private static void Fft5(Span<int> o, ReadOnlySpan<int> z, int stride, int d0, int d1, int d2, int d3, int d4)
    {
        long c0 = s_tab53[0], c2 = s_tab53[1], c4 = s_tab53[2], c6 = s_tab53[3];
        stride *= 2;
        int dr = z[0], di = z[1];
        int t1i = z[2] - z[8], t0r = z[2] + z[8], t1r = z[3] - z[9], t0i = z[3] + z[9], t3i = z[4] - z[6], t2r = z[4] + z[6], t3r = z[5] - z[7], t2i = z[5] + z[7];
        (o[d0 * stride], o[d0 * stride + 1]) = (dr + t0r + t2r, di + t0i + t2i);
        // SMUL(dre, dim, are, aim, bre, bim): dre = bre * are - bim * aim, dim = bim * are - bre * aim
        int t4r = Round(t2r * c0 - t0r * c2), u0r = Round(t0r * c0 - t2r * c2), t4i = Round(t2i * c0 - t0i * c2), u0i = Round(t0i * c0 - t2i * c2);
        // CMUL: dim = bim * are + bre * aim
        int t5r = Round(t3r * c4 - t1r * c6), u1r = Round(t1r * c4 + t3r * c6), t5i = Round(t3i * c4 - t1i * c6), u1i = Round(t1i * c4 + t3i * c6);
        int z0r = u0r - u1r, z3r = u0r + u1r, z0i = u0i - u1i, z3i = u0i + u1i, z2r = t4r - t5r, z1r = t4r + t5r, z2i = t4i - t5i, z1i = t4i + t5i;
        (o[d1 * stride], o[d1 * stride + 1]) = (dr + z3r, di + z0i);
        (o[d2 * stride], o[d2 * stride + 1]) = (dr + z2r, di + z1i);
        (o[d3 * stride], o[d3 * stride + 1]) = (dr + z1r, di + z2i);
        (o[d4 * stride], o[d4 * stride + 1]) = (dr + z0r, di + z3i);
    }
}
