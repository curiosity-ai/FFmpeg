// Port of the forward float MDCT and split-radix FFT of libavutil/tx_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.Aac;

/// <summary>
/// The forward MDCT with exactly the operations of the scalar C code, so that the encoder takes the same decisions as a reference
/// run without SIMD. The vector paths use plain products and sums (no FMA) and give the same bits as the scalar ones.
/// </summary>
internal sealed class EncMdct
{
    private readonly int _n2;
    private readonly float[] _er, _ei, _zr, _zi, _fr, _fi;
    private readonly int[] _map;
    private readonly int[]? _in15, _out15;
    /// <summary>cos and "wim" (reversed cos) tables, indexed by log2 of the FFT size.</summary>
    private readonly float[][] _cos = new float[12][], _wim = new float[12][];

    public EncMdct(int length, float scale)
    {
        int n2 = _n2 = length / 2;
        (_er, _ei, _zr, _zi, _fr, _fi) = (new float[n2], new float[n2], new float[n2], new float[n2], new float[n2], new float[n2]);
        double sc = Math.Sqrt(Math.Abs((double)scale));
        for (int i = 0; i < n2; i++)
        {
            double alpha = Math.PI / 2 * (i + 1.0 / 8.0) / n2;
            _er[i] = (float)(Math.Cos(alpha) * sc);
            _ei[i] = (float)(Math.Sin(alpha) * sc);
        }
        int m = int.IsPow2(n2) ? n2 : n2 / 15;
        _map = new int[m];
        for (int i = 0; i < m; i++) _map[-Permute(i, m) & (m - 1)] = i;
        if (m != n2) (_in15, _out15) = Maps(m);
        for (int log = 3; 1 << log <= m; log++)
        {
            int len = 1 << log, n4 = len / 4;
            double freq = 2 * Math.PI / len;
            var tab = new float[n4 + 1];
            for (int i = 0; i < n4; i++) tab[i] = (float)Math.Cos(i * freq);
            var rev = new float[n4 + 1];
            for (int i = 0; i <= n4; i++) rev[i] = tab[n4 - i];
            (_cos[log], _wim[log]) = (tab, rev);
        }
    }

    private static int Permute(int i, int len)
    {
        len >>= 1;
        if (len <= 1) return i & 1;
        if ((i & len) == 0) return Permute(i, len) * 2;
        len >>= 1;
        return Permute(i, len) * 4 + 1 - 2 * ((i & len) == 0 ? 1 : 0);
    }

    /// <summary>ff_tx_gen_compound_mapping for 15 * m, with the input map of the 15 point transform in it.</summary>
    private static (int[], int[]) Maps(int m)
    {
        int len = 15 * m, mInv = Inverse(m, 15), nInv = Inverse(15, m);
        int[] input = new int[len], output = new int[len], t = new int[15];
        for (int j = 0; j < m; j++)
            for (int i = 0; i < 15; i++)
            {
                input[j * 15 + i] = (i * m + j * 15) % len;
                output[(i * m * mInv + j * 15 * nInv) % len] = i * m + j;
            }
        for (int k = 0; k < len; k += 15)
        {
            input.AsSpan(k, 15).CopyTo(t);
            for (int a = 0; a < 5; a++)
                for (int b = 0; b < 3; b++) input[k + a * 3 + b] = t[(a * 3 + b * 5) % 15];
        }
        return (input, output);
        static int Inverse(int n, int mod) { n %= mod; for (int x = 1; x < mod; x++) if (n * x % mod == 1) return x; return 1; }
    }

    /// <summary>ff_tx_mdct_pfa_15xM_fwd</summary>
    private void Forward15(ReadOnlySpan<float> src, Span<float> dst)
    {
        int len4 = _n2, len3 = len4 * 3, len8 = len4 >> 1, m = len4 / 15;
        src = src[..(4 * len4)];
        dst = dst[..(2 * len4)];
        Span<float> zr = _zr.AsSpan(0, len4), zi = _zi.AsSpan(0, len4), re = stackalloc float[15], im = stackalloc float[15];
        ReadOnlySpan<float> er = _er.AsSpan(0, len4), ei = _ei.AsSpan(0, len4);
        ReadOnlySpan<int> output = _out15.AsSpan(0, len4);
        for (int i = 0; i < m; i++)
        {
            var map = _in15.AsSpan(15 * i, 15);
            for (int j = 0; j < map.Length; j++)
            {
                int h = map[j], k = 2 * h;
                float r, x;
                if (k < len4) (r, x) = (-src[len4 + k] + src[len4 - 1 - k], -src[len3 + k] + -src[len3 - 1 - k]);
                else (r, x) = (-src[len4 + k] + -src[5 * len4 - 1 - k], src[k - len4] + -src[len3 - 1 - k]);
                im[j] = r * er[h] - x * ei[h];
                re[j] = r * ei[h] + x * er[h];
            }
            Fft15(re, im, zr[_map[i]..], zi[_map[i]..], m);
        }
        int log = System.Numerics.BitOperations.Log2((uint)m);
        for (int i = 0; i < len4; i += m) Fft(zr.Slice(i, m), zi.Slice(i, m), log);
        for (int i = 0; i < len8; i++)
        {
            int i0 = len8 + i, i1 = len8 - i - 1, s0 = output[i0], s1 = output[i1];
            float r1 = zr[s1], m1 = zi[s1], r0 = zr[s0], m0 = zi[s0];
            dst[2 * i1 + 1] = r0 * ei[i0] - m0 * er[i0];
            dst[2 * i0] = r0 * er[i0] + m0 * ei[i0];
            dst[2 * i0 + 1] = r1 * ei[i1] - m1 * er[i1];
            dst[2 * i1] = r1 * er[i1] + m1 * ei[i1];
        }
    }

    private static readonly float s_c5 = (float)Math.Cos(2 * Math.PI / 5), s_c10 = (float)Math.Cos(2 * Math.PI / 10), s_s5 = (float)Math.Sin(2 * Math.PI / 5), s_s10 = (float)Math.Sin(2 * Math.PI / 10),
        s_c12 = (float)Math.Cos(2 * Math.PI / 12), s_c6 = (float)Math.Cos(2 * Math.PI / 6);

    private static void Fft15(ReadOnlySpan<float> re, ReadOnlySpan<float> im, Span<float> or, Span<float> oi, int stride)
    {
        Span<float> tr = stackalloc float[16], ti = stackalloc float[16];
        re = re[..15];
        im = im[..15];
        for (int i = 0; i < 5; i++)
        {
            int k = 3 * i;
            float r0 = re[k], i0 = im[k], t1r = im[k + 1] - im[k + 2], t2i = im[k + 1] + im[k + 2], t1i = re[k + 1] - re[k + 2], t2r = re[k + 1] + re[k + 2];
            tr[i] = r0 + t2r;
            ti[i] = i0 + t2i;
            t1r = s_c12 * t1r;
            t1i = s_c12 * t1i;
            t2r = s_c6 * t2r;
            t2i = s_c6 * t2i;
            tr[5 + i] = r0 - t2r + t1r;
            ti[5 + i] = i0 - t2i - t1i;
            tr[10 + i] = r0 - t2r - t1r;
            ti[10 + i] = i0 - t2i + t1i;
        }
        Fft5(tr, ti, or, oi, 0, 6 * stride, 12 * stride, 3 * stride, 9 * stride);
        Fft5(tr[5..], ti[5..], or, oi, 10 * stride, stride, 7 * stride, 13 * stride, 4 * stride);
        Fft5(tr[10..], ti[10..], or, oi, 5 * stride, 11 * stride, 2 * stride, 8 * stride, 14 * stride);
    }

    private static void Fft5(ReadOnlySpan<float> re, ReadOnlySpan<float> im, Span<float> or, Span<float> oi, int d0, int d1, int d2, int d3, int d4)
    {
        re = re[..5];
        im = im[..5];
        float dr = re[0], di = im[0];
        float t1i = re[1] - re[4], t0r = re[1] + re[4], t1r = im[1] - im[4], t0i = im[1] + im[4];
        float t3i = re[2] - re[3], t2r = re[2] + re[3], t3r = im[2] - im[3], t2i = im[2] + im[3];
        or[d0] = dr + t0r + t2r;
        oi[d0] = di + t0i + t2i;
        float t4r = s_c5 * t2r - s_c10 * t0r, n0r = s_c5 * t0r - s_c10 * t2r, t4i = s_c5 * t2i - s_c10 * t0i, n0i = s_c5 * t0i - s_c10 * t2i;
        float t5r = s_s5 * t3r - s_s10 * t1r, n1r = s_s5 * t1r + s_s10 * t3r, t5i = s_s5 * t3i - s_s10 * t1i, n1i = s_s5 * t1i + s_s10 * t3i;
        float z0r = n0r - n1r, z3r = n0r + n1r, z0i = n0i - n1i, z3i = n0i + n1i;
        float z2r = t4r - t5r, z1r = t4r + t5r, z2i = t4i - t5i, z1i = t4i + t5i;
        or[d1] = dr + z3r;
        oi[d1] = di + z0i;
        or[d2] = dr + z2r;
        oi[d2] = di + z1i;
        or[d3] = dr + z1r;
        oi[d3] = di + z2i;
        or[d4] = dr + z0r;
        oi[d4] = di + z3i;
    }

    /// <summary>4 * n2 windowed samples to 2 * n2 coefficients.</summary>
    public void Forward(ReadOnlySpan<float> src, Span<float> dst)
    {
        if (_in15 is not null) { Forward15(src, dst); return; }
        int len2 = _n2, len4 = len2 >> 1, len3 = len2 * 3;
        src = src[..(4 * len2)];
        dst = dst[..(2 * len2)];
        Span<float> fr = _fr.AsSpan(0, len2), fi = _fi.AsSpan(0, len2), zr = _zr.AsSpan(0, len2), zi = _zi.AsSpan(0, len2);
        ReadOnlySpan<float> er = _er.AsSpan(0, len2), ei = _ei.AsSpan(0, len2);
        ReadOnlySpan<int> map = _map.AsSpan(0, len2);
        int i = 0;
        for (; 2 * i < len2; i++)
        {
            int k = 2 * i;
            fr[i] = -src[len2 + k] + src[len2 - 1 - k];
            fi[i] = -src[len3 + k] + -src[len3 - 1 - k];
        }
        for (; i < fr.Length; i++)
        {
            int k = 2 * i;
            fr[i] = -src[len2 + k] + -src[5 * len2 - 1 - k];
            fi[i] = src[k - len2] + -src[len3 - 1 - k];
        }
        for (i = 0; i < fr.Length; i++)
        {
            int idx = map[i];
            zi[idx] = fr[i] * er[i] - fi[i] * ei[i];
            zr[idx] = fr[i] * ei[i] + fi[i] * er[i];
        }
        Fft(zr, zi, System.Numerics.BitOperations.Log2((uint)len2));
        for (i = 0; i < len4; i++)
        {
            int i0 = len4 + i, i1 = len4 - i - 1;
            float r1 = zr[i1], m1 = zi[i1], r0 = zr[i0], m0 = zi[i0];
            dst[2 * i1 + 1] = r0 * ei[i0] - m0 * er[i0];
            dst[2 * i0] = r0 * er[i0] + m0 * ei[i0];
            dst[2 * i0 + 1] = r1 * ei[i1] - m1 * er[i1];
            dst[2 * i1] = r1 * er[i1] + m1 * ei[i1];
        }
    }

    private void Fft(Span<float> re, Span<float> im, int log)
    {
        switch (log)
        {
            case 1: Fft2(re, im); return;
            case 2: Fft4(re, im); return;
            case 3: Fft8(re, im); return;
        }
        int n = 1 << log, n4 = n >> 2;
        Fft(re[..(2 * n4)], im[..(2 * n4)], log - 1);
        Fft(re.Slice(2 * n4, n4), im.Slice(2 * n4, n4), log - 2);
        Fft(re.Slice(3 * n4, n4), im.Slice(3 * n4, n4), log - 2);
        Combine(re[..n], im[..n], _cos[log].AsSpan(0, n4), _wim[log].AsSpan(0, n4));
    }

    private static void Combine(Span<float> re, Span<float> im, ReadOnlySpan<float> cos, ReadOnlySpan<float> wim)
    {
        int n = cos.Length, i = 0;
        wim = wim[..n];
        Span<float> r0 = re[..n], r1 = re.Slice(n, n), r2 = re.Slice(2 * n, n), r3 = re.Slice(3 * n, n);
        Span<float> i0 = im[..n], i1 = im.Slice(n, n), i2 = im.Slice(2 * n, n), i3 = im.Slice(3 * n, n);
        for (; i + 8 <= n; i += 8)
        {
            Vector256<float> c = Vector256.Create(cos.Slice(i, 8)), w = Vector256.Create(wim.Slice(i, 8));
            Vector256<float> a2r = Load(r2, i), a2i = Load(i2, i), a3r = Load(r3, i), a3i = Load(i3, i);
            var t1 = a2r * c + a2i * w;
            var t2 = a2i * c - a2r * w;
            var t5 = a3r * c - a3i * w;
            var t6 = a3r * w + a3i * c;
            Vector256<float> x0 = Load(r0, i), y0 = Load(i0, i), x1 = Load(r1, i), y1 = Load(i1, i);
            var t3 = t5 - t1;
            t5 += t1;
            var t4 = t2 - t6;
            t6 = t2 + t6;
            (x0 - t5).CopyTo(r2.Slice(i, 8));
            (x0 + t5).CopyTo(r0.Slice(i, 8));
            (y1 - t3).CopyTo(i3.Slice(i, 8));
            (y1 + t3).CopyTo(i1.Slice(i, 8));
            (x1 - t4).CopyTo(r3.Slice(i, 8));
            (x1 + t4).CopyTo(r1.Slice(i, 8));
            (y0 - t6).CopyTo(i2.Slice(i, 8));
            (y0 + t6).CopyTo(i0.Slice(i, 8));
        }
        for (; i + 4 <= n; i += 4)
        {
            Vector128<float> c = Vector128.Create(cos.Slice(i, 4)), w = Vector128.Create(wim.Slice(i, 4));
            Vector128<float> a2r = Load4(r2, i), a2i = Load4(i2, i), a3r = Load4(r3, i), a3i = Load4(i3, i);
            var t1 = a2r * c + a2i * w;
            var t2 = a2i * c - a2r * w;
            var t5 = a3r * c - a3i * w;
            var t6 = a3r * w + a3i * c;
            Vector128<float> x0 = Load4(r0, i), y0 = Load4(i0, i), x1 = Load4(r1, i), y1 = Load4(i1, i);
            var t3 = t5 - t1;
            t5 += t1;
            var t4 = t2 - t6;
            t6 = t2 + t6;
            (x0 - t5).CopyTo(r2.Slice(i, 4));
            (x0 + t5).CopyTo(r0.Slice(i, 4));
            (y1 - t3).CopyTo(i3.Slice(i, 4));
            (y1 + t3).CopyTo(i1.Slice(i, 4));
            (x1 - t4).CopyTo(r3.Slice(i, 4));
            (x1 + t4).CopyTo(r1.Slice(i, 4));
            (y0 - t6).CopyTo(i2.Slice(i, 4));
            (y0 + t6).CopyTo(i0.Slice(i, 4));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Load(ReadOnlySpan<float> s, int i) => Vector256.Create(s.Slice(i, 8));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Load4(ReadOnlySpan<float> s, int i) => Vector128.Create(s.Slice(i, 4));

    private static void Fft2(Span<float> re, Span<float> im)
    {
        (re[1], re[0]) = (re[0] - re[1], re[0] + re[1]);
        (im[1], im[0]) = (im[0] - im[1], im[0] + im[1]);
    }

    private static void Fft4(Span<float> re, Span<float> im)
    {
        re = re[..4];
        im = im[..4];
        float t3 = re[0] - re[1], t1 = re[0] + re[1], t8 = re[3] - re[2], t6 = re[3] + re[2];
        float t4 = im[0] - im[1], t2 = im[0] + im[1], t7 = im[2] - im[3], t5 = im[2] + im[3];
        re[2] = t1 - t6;
        re[0] = t1 + t6;
        im[3] = t4 - t8;
        im[1] = t4 + t8;
        re[3] = t3 - t7;
        re[1] = t3 + t7;
        im[2] = t2 - t5;
        im[0] = t2 + t5;
    }

    private void Fft8(Span<float> re, Span<float> im)
    {
        re = re[..8];
        im = im[..8];
        float cos = _cos[3][1];
        Fft4(re, im);
        float t1 = re[4] + re[5], t2 = im[4] + im[5], t5 = re[6] + re[7], t6 = im[6] + im[7];
        re[5] = re[4] - re[5];
        im[5] = im[4] - im[5];
        re[7] = re[6] - re[7];
        im[7] = im[6] - im[7];
        Butterflies(re, im, 0, 2, t1, t2, t5, t6);
        float r2 = re[5], i2 = im[5], r3 = re[7], i3 = im[7];
        Butterflies(re, im, 1, 2, r2 * cos + i2 * cos, i2 * cos - r2 * cos, r3 * cos - i3 * cos, r3 * cos + i3 * cos);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterflies(Span<float> re, Span<float> im, int o, int s, float t1, float t2, float t5, float t6)
    {
        float r0 = re[o], i0 = im[o], r1 = re[o + s], i1 = im[o + s];
        float t3 = t5 - t1;
        t5 += t1;
        re[o + 2 * s] = r0 - t5;
        re[o] = r0 + t5;
        im[o + 3 * s] = i1 - t3;
        im[o + s] = i1 + t3;
        float t4 = t2 - t6;
        t6 = t2 + t6;
        re[o + 3 * s] = r1 - t4;
        re[o + s] = r1 + t4;
        im[o + 2 * s] = i0 - t6;
        im[o] = i0 + t6;
    }
}
