// Port of the float transforms of libavutil/tx_template.c (LGPL-2.1-or-later): FFT, MDCT, RDFT and DCT-II/III,
// with the sign, scale and sample-order conventions of av_tx_init()/av_tx_fn.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Util.Tx;

/// <summary>AV_TX_FLOAT_FFT: unnormalised complex DFT, interleaved re/im. Create once per size; not thread safe; never allocates per call.</summary>
public sealed class Fft
{
    private readonly FftKernel _k;
    private readonly float[] _re, _im;
    private readonly bool _inverse;
    public int Length { get; }

    /// <summary>With a batch above one only <see cref="TransformSplit"/> works: value i of transform k is at i * batch + k.</summary>
    public Fft(int length, bool inverse = false, int batch = 1)
    {
        (Length, _inverse) = (length, inverse);
        _k = new(length, batch);
        (_re, _im) = batch == 1 ? (new float[length], new float[length]) : ([], []);
    }

    /// <summary>2*Length floats in and out; src and dst may be the same span.</summary>
    public void Transform(ReadOnlySpan<float> src, Span<float> dst)
    {
        src = src[..(2 * Length)];
        dst = dst[..(2 * Length)];
        Span<float> re = _re, im = _im;
        TxUtil.Deinterleave(src, re, im);
        if (_inverse) _k.Transform(im, re); else _k.Transform(re, im);
        TxUtil.Interleave(re, im, dst);
    }

    /// <summary>In-place on split arrays (the fastest form).</summary>
    public void TransformSplit(Span<float> re, Span<float> im)
    {
        if (_inverse) _k.Transform(im, re); else _k.Transform(re, im);
    }
}

/// <summary>
/// AV_TX_FLOAT_MDCT. <paramref name="length"/> is the number of coefficients N (any even number).
/// Forward: 2N samples to N coefficients. Inverse: N coefficients to the N middle samples (positions N/2..3N/2 of the full 2N output),
/// or to all 2N with <paramref name="full"/> (AV_TX_FULL_IMDCT).
/// Create once per size; not thread safe; never allocates per call.
/// </summary>
public sealed class Mdct
{
    private readonly FftKernel _k;
    private readonly float[] _er, _ei, _zr, _zi;
    private readonly float[] _line;
    private readonly bool _inverse, _full;
    private readonly int _n2;
    public int Length { get; }

    public Mdct(int length, bool inverse, float scale = 1f, bool full = false)
    {
        if (length < 2 || (length & 1) != 0) throw SharpFFException.InvalidArgument($"invalid MDCT length {length}");
        (Length, _inverse, _full, _n2) = (length, inverse, full, length / 2);
        _k = new(_n2);
        (_er, _ei, _zr, _zi) = (new float[_n2], new float[_n2], new float[_n2], new float[_n2]);
        _line = new float[length];
        // ff_tx_mdct_gen_exp
        double theta = (scale < 0 ? _n2 : 0) + 1.0 / 8.0, sc = Math.Sqrt(Math.Abs((double)scale));
        for (int i = 0; i < _n2; i++)
        {
            double alpha = Math.PI / 2 * (i + theta) / _n2;
            _er[i] = (float)(Math.Cos(alpha) * sc);
            _ei[i] = (float)(Math.Sin(alpha) * sc);
        }
    }

    /// <summary>
    /// stride (in floats) spaces the input samples of an inverse or the output samples of a forward transform, as in C.
    /// src and dst may be the same span.
    /// </summary>
    public void Transform(ReadOnlySpan<float> src, Span<float> dst, int stride = 1)
    {
        if (!_inverse) { Forward(src, dst, stride); return; }
        int n = Length;
        if (stride != 1)
        {
            Span<float> l = _line;
            for (int i = 0; i < l.Length; i++) l[i] = src[i * stride];
            src = l;
        }
        if (!_full) { Inverse(src[..n], dst[..n]); return; }
        dst = dst[..(2 * n)];
        Inverse(src[..n], dst.Slice(n / 2, n));
        for (int i = 0; i < n / 2; i++)
        {
            dst[i] = -dst[n - i - 1];
            dst[2 * n - i - 1] = dst[n + i];
        }
    }

    private void Inverse(ReadOnlySpan<float> src, Span<float> dst)
    {
        int n = Length, n2 = _n2;
        ReadOnlySpan<float> er = _er.AsSpan(0, n2), ei = _ei.AsSpan(0, n2);
        Span<float> zr = _zr.AsSpan(0, n2), zi = _zi.AsSpan(0, n2);
        var (sr, si) = _k.Scratch;
        Span<float> ir = _k.InputInOutput ? zr : si.AsSpan(0, n2), ii = _k.InputInOutput ? zi : sr.AsSpan(0, n2);
        int i = 0;
        if (Avx2.IsSupported)
            for (; i + 8 <= n2; i += 8)
            {
                var a = TxUtil.LoadRevOdd(src.Slice(n - 16 - 2 * i, 16));
                var b = TxUtil.LoadEven(src.Slice(2 * i, 16));
                var c = Vector256.Create(er.Slice(i, 8));
                var s = Vector256.Create(ei.Slice(i, 8));
                Vector256.MultiplyAddEstimate(-b, s, a * c).CopyTo(ir.Slice(i, 8));
                Vector256.MultiplyAddEstimate(b, c, a * s).CopyTo(ii.Slice(i, 8));
            }
        for (; i < n2; i++)
        {
            float a = src[n - 1 - 2 * i], b = src[2 * i];
            ir[i] = a * er[i] - b * ei[i];
            ii[i] = a * ei[i] + b * er[i];
        }
        _k.TransformTo(zi, zr, sr, si); // inverse = forward with re and im swapped
        int m = n2 - 1, half = n2 / 2;
        i = 0;
        if (Avx2.IsSupported)
            for (; i + 8 <= half; i += 8)
            {
                int h = n2 - 8 - i;
                Vector256<float> cl = Vector256.Create(er.Slice(i, 8)), sl = Vector256.Create(ei.Slice(i, 8));
                Vector256<float> ch = Vector256.Create(er.Slice(h, 8)), sh = Vector256.Create(ei.Slice(h, 8));
                Vector256<float> rl = Vector256.Create(zr.Slice(i, 8)), il = Vector256.Create(zi.Slice(i, 8));
                Vector256<float> rh = Vector256.Create(zr.Slice(h, 8)), ih = Vector256.Create(zi.Slice(h, 8));
                var al = Vector256.MultiplyAddEstimate(-rl, cl, il * sl);
                var bl = Vector256.MultiplyAddEstimate(rl, sl, il * cl);
                var ah = Vector256.MultiplyAddEstimate(-rh, ch, ih * sh);
                var bh = Vector256.MultiplyAddEstimate(rh, sh, ih * ch);
                TxUtil.StoreZip(al, TxUtil.Reverse(bh), dst.Slice(2 * i, 16));
                TxUtil.StoreZip(ah, TxUtil.Reverse(bl), dst.Slice(2 * h, 16));
            }
        for (; i <= m - i; i++)
        {
            int j = m - i;
            float ai = zi[i] * ei[i] - zr[i] * er[i], bi = zi[i] * er[i] + zr[i] * ei[i];
            float aj = zi[j] * ei[j] - zr[j] * er[j], bj = zi[j] * er[j] + zr[j] * ei[j];
            (dst[2 * i], dst[2 * i + 1]) = (ai, bj);
            (dst[2 * j], dst[2 * j + 1]) = (aj, bi);
        }
    }

    private void Forward(ReadOnlySpan<float> src, Span<float> dst, int stride)
    {
        int n = Length, n2 = _n2, n3 = 3 * n2;
        src = src[..(2 * n)];
        ReadOnlySpan<float> er = _er.AsSpan(0, n2), ei = _ei.AsSpan(0, n2);
        Span<float> zr = _zr.AsSpan(0, n2), zi = _zi.AsSpan(0, n2);
        var (sr, si) = _k.Scratch;
        Span<float> ir = _k.InputInOutput ? zr : sr.AsSpan(0, n2), ii = _k.InputInOutput ? zi : si.AsSpan(0, n2);
        int i = 0;
        if (Avx2.IsSupported)
        {
            for (; 2 * i + 16 <= n2; i += 8)
            {
                int k = 2 * i;
                var a = TxUtil.LoadRevOdd(src.Slice(n2 - 16 - k, 16)) - TxUtil.LoadEven(src.Slice(n2 + k, 16));
                var b = -TxUtil.LoadEven(src.Slice(n3 + k, 16)) - TxUtil.LoadRevOdd(src.Slice(n3 - 16 - k, 16));
                FwdTwiddle(a, b, er.Slice(i, 8), ei.Slice(i, 8), ir.Slice(i, 8), ii.Slice(i, 8));
            }
        }
        for (; 2 * i < n2; i++)
        {
            int k = 2 * i;
            float a = src[n2 - 1 - k] - src[n2 + k], b = -src[n3 + k] - src[n3 - 1 - k];
            ii[i] = a * er[i] - b * ei[i];
            ir[i] = a * ei[i] + b * er[i];
        }
        if (Avx2.IsSupported)
            for (; i + 8 <= n2; i += 8)
            {
                int k = 2 * i;
                var a = -TxUtil.LoadEven(src.Slice(n2 + k, 16)) - TxUtil.LoadRevOdd(src.Slice(5 * n2 - 16 - k, 16));
                var b = TxUtil.LoadEven(src.Slice(k - n2, 16)) - TxUtil.LoadRevOdd(src.Slice(n3 - 16 - k, 16));
                FwdTwiddle(a, b, er.Slice(i, 8), ei.Slice(i, 8), ir.Slice(i, 8), ii.Slice(i, 8));
            }
        for (; i < n2; i++)
        {
            int k = 2 * i;
            float a = -src[n2 + k] - src[5 * n2 - 1 - k], b = src[k - n2] - src[n3 - 1 - k];
            ii[i] = a * er[i] - b * ei[i];
            ir[i] = a * ei[i] + b * er[i];
        }
        _k.TransformTo(zr, zi, sr, si);

        Span<float> o = stride == 1 ? dst[..n] : _line;
        int half = n2 / 2;
        i = 0;
        if (Avx2.IsSupported)
            for (; i + 8 <= half; i += 8)
            {
                int h = n2 - 8 - i;
                Vector256<float> cl = Vector256.Create(er.Slice(i, 8)), sl = Vector256.Create(ei.Slice(i, 8));
                Vector256<float> ch = Vector256.Create(er.Slice(h, 8)), sh = Vector256.Create(ei.Slice(h, 8));
                Vector256<float> rl = Vector256.Create(zr.Slice(i, 8)), il = Vector256.Create(zi.Slice(i, 8));
                Vector256<float> rh = Vector256.Create(zr.Slice(h, 8)), ih = Vector256.Create(zi.Slice(h, 8));
                var al = Vector256.MultiplyAddEstimate(-il, cl, rl * sl);
                var bl = Vector256.MultiplyAddEstimate(il, sl, rl * cl);
                var ah = Vector256.MultiplyAddEstimate(-ih, ch, rh * sh);
                var bh = Vector256.MultiplyAddEstimate(ih, sh, rh * ch);
                TxUtil.StoreZip(bl, TxUtil.Reverse(ah), o.Slice(2 * i, 16));
                TxUtil.StoreZip(bh, TxUtil.Reverse(al), o.Slice(2 * h, 16));
            }
        for (; i <= n2 - 1 - i; i++)
        {
            int j = n2 - 1 - i;
            float ai = zr[i] * ei[i] - zi[i] * er[i], bi = zr[i] * er[i] + zi[i] * ei[i];
            float aj = zr[j] * ei[j] - zi[j] * er[j], bj = zr[j] * er[j] + zi[j] * ei[j];
            (o[2 * i], o[2 * i + 1]) = (bi, aj);
            (o[2 * j], o[2 * j + 1]) = (bj, ai);
        }
        if (stride != 1) for (i = 0; i < n; i++) dst[i * stride] = o[i];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FwdTwiddle(Vector256<float> a, Vector256<float> b, ReadOnlySpan<float> er, ReadOnlySpan<float> ei, Span<float> ir, Span<float> ii)
    {
        Vector256<float> c = Vector256.Create(er), s = Vector256.Create(ei);
        Vector256.MultiplyAddEstimate(-b, s, a * c).CopyTo(ii);
        Vector256.MultiplyAddEstimate(b, c, a * s).CopyTo(ir);
    }
}

/// <summary>
/// AV_TX_FLOAT_RDFT. Forward: N reals to N/2+1 interleaved complex values. Inverse: N/2+1 complex values to N reals (the input is
/// overwritten, as in C; scale 1/N makes the round trip an identity). N must be a multiple of 4.
/// </summary>
public sealed class Rdft
{
    private readonly Fft _fft;
    private readonly float[] _cos, _sin;
    private readonly float[] _fact = new float[8];
    private readonly bool _inverse;
    public int Length { get; }

    public Rdft(int length, bool inverse, float scale = 1f)
    {
        if (length < 4 || (length & 3) != 0)
            throw SharpFFException.InvalidArgument($"invalid RDFT length {length}");
        (Length, _inverse) = (length, inverse);
        _fft = new(length / 2, inverse);
        int len4 = MathUtil.Align(length, 4) / 4;
        double f = 2 * Math.PI / length, m = inverse ? 2 * (double)scale : scale;
        int inv = inverse ? 1 : 0;
        _fact[0] = _fact[1] = (float)((inverse ? 0.5 : 1.0) * m);
        _fact[2] = (float)m;
        _fact[3] = (float)-m;
        _fact[4] = (float)(0.5 * m);
        _fact[5] = (float)(-0.5 * m);
        _fact[6] = (float)((0.5 - inv) * m);
        _fact[7] = (float)(-(0.5 - inv) * m);
        _cos = new float[len4 + 1];
        _sin = new float[len4 + 1];
        for (int i = 0; i < _cos.Length; i++)
        {
            _cos[i] = (float)Math.Cos(i * f);
            _sin[i] = (float)Math.Cos((length - i * 4) / 4.0 * f) * (inverse ? 1 : -1);
        }
    }

    public void Transform(Span<float> src, Span<float> dst)
    {
        int len = Length, len2 = len >> 1, len4 = len >> 2;
        ReadOnlySpan<float> f = _fact, tcos = _cos, tsin = _sin;
        Span<float> d = (_inverse ? src : dst)[..(len + 2)];
        if (_inverse) d[1] = d[len];
        else _fft.Transform(src, d);
        float t = d[0];
        d[0] = (t + d[1]) * f[0];
        d[1] = (t - d[1]) * f[1];
        d[2 * len4] *= f[2];
        d[2 * len4 + 1] *= f[3];
        int i = 1;
        if (Avx2.IsSupported)
        {
            Vector256<float> f4 = Vector256.Create(f[4]), f5 = Vector256.Create(f[5]), f6 = Vector256.Create(f[6]), f7 = Vector256.Create(f[7]);
            for (; i + 8 <= len4; i += 8)
            {
                // eight values from both ends, the later ones in reverse; r and i stay in the order of the unpack instructions
                int hi = 2 * (len2 - i) - 6;
                Span<float> lower = d.Slice(2 * i, 16), upper = d.Slice(hi - 8, 16);
                Vector256<float> a0 = Vector256.Create((ReadOnlySpan<float>)lower), a1 = Vector256.Create((ReadOnlySpan<float>)lower[8..]);
                var b0 = Avx2.Permute4x64(Vector256.Create((ReadOnlySpan<float>)upper[8..]).AsDouble(), 0x1B).AsSingle();
                var b1 = Avx2.Permute4x64(Vector256.Create((ReadOnlySpan<float>)upper).AsDouble(), 0x1B).AsSingle();
                Vector256<float> kr = Avx.Shuffle(a0, a1, 0x88), ki = Avx.Shuffle(a0, a1, 0xDD), jr = Avx.Shuffle(b0, b1, 0x88), ji = Avx.Shuffle(b0, b1, 0xDD);
                var c = Avx2.Permute4x64(Vector256.Create(tcos.Slice(i, 8)).AsDouble(), 0xD8).AsSingle();
                var s = Avx2.Permute4x64(Vector256.Create(tsin.Slice(i, 8)).AsDouble(), 0xD8).AsSingle();
                Vector256<float> t0r = f4 * (kr + jr), t0i = f5 * (ki - ji), t1r = f6 * (ki + ji), t1i = f7 * (kr - jr);
                Vector256<float> t2r = t1r * c - t1i * s, t2i = t1r * s + t1i * c;
                kr = t0r + t2r;
                ki = t2i - t0i;
                jr = t0r - t2r;
                ji = t2i + t0i;
                Avx.UnpackLow(kr, ki).CopyTo(lower);
                Avx.UnpackHigh(kr, ki).CopyTo(lower[8..]);
                Avx2.Permute4x64(Avx.UnpackLow(jr, ji).AsDouble(), 0x1B).AsSingle().CopyTo(upper[8..]);
                Avx2.Permute4x64(Avx.UnpackHigh(jr, ji).AsDouble(), 0x1B).AsSingle().CopyTo(upper);
            }
        }
        for (; i < len4; i++)
        {
            int j = 2 * (len2 - i), k = 2 * i;
            float t0r = f[4] * (d[k] + d[j]), t0i = f[5] * (d[k + 1] - d[j + 1]);
            float t1r = f[6] * (d[k + 1] + d[j + 1]), t1i = f[7] * (d[k] - d[j]);
            float t2r = t1r * tcos[i] - t1i * tsin[i], t2i = t1r * tsin[i] + t1i * tcos[i];
            d[k] = t0r + t2r;
            d[k + 1] = t2i - t0i;
            d[j] = t0r - t2r;
            d[j + 1] = t2i + t0i;
        }
        if (_inverse) _fft.Transform(d, dst);
        else
        {
            d[len] = d[1];
            d[1] = d[len + 1] = 0;
        }
    }
}

/// <summary>AV_TX_FLOAT_DCT: forward DCT-II, inverse DCT-III (the input is overwritten; the inverse needs 2 extra input samples).
/// length is the real number of samples in both directions (av_tx_init takes length / 2 for the inverse).</summary>
public sealed class Dct
{
    private readonly Rdft _rdft;
    private readonly float[] _exp;
    private readonly bool _inverse;
    public int Length { get; }

    public Dct(int length, bool inverse, float scale = 1f)
    {
        (Length, _inverse) = (length, inverse);
        int len = length;
        _rdft = new(len, inverse, inverse ? scale * 0.5f : scale);
        _exp = new float[len / 2 * 3];
        double freq = Math.PI / (len * 2);
        for (int i = 0; i < len; i++) _exp[i] = (float)(Math.Cos(i * freq) * (inverse ? 1 : 2));
        for (int i = 0; i < len / 2; i++)
            _exp[len + i] = (float)(inverse ? 0.5 / Math.Sin((2 * i + 1) * freq) : Math.Cos((len - 2 * i - 1) * freq));
    }

    /// <summary>Forward: dst needs Length + 2 floats of room.</summary>
    public void Transform(Span<float> src, Span<float> dst)
    {
        int len = Length, len2 = len >> 1;
        ReadOnlySpan<float> exp = _exp;
        if (!_inverse)
        {
            for (int i = 0; i < len2; i++)
            {
                float a = src[i], b = src[len - i - 1], t1 = (a + b) * 0.5f, t2 = (a - b) * exp[len + i];
                src[i] = t1 + t2;
                src[len - i - 1] = t1 - t2;
            }
            _rdft.Transform(src, dst);
            float next = dst[len];
            for (int i = len - 2; i > 0; i -= 2)
            {
                float er = exp[len - i], ei = exp[i], dr = dst[i], di = dst[i + 1];
                float t = er * dr - ei * di;
                dst[i] = er * di + ei * dr;
                dst[i + 1] = next;
                next += t;
            }
            dst[0] *= exp[0];
            dst[1] = next;
            return;
        }
        src[len] = 2 * src[len - 1];
        for (int i = len - 2; i >= 2; i -= 2)
        {
            float v1 = src[i], v2 = src[i - 1] - src[i + 1], er = exp[len - i], ei = exp[i];
            src[i + 1] = er * v1 - ei * v2;
            src[i] = er * v2 + ei * v1;
        }
        _rdft.Transform(src, dst);
        for (int i = 0; i < len2; i++)
        {
            float a = dst[i], b = dst[len - i - 1], t1 = a + b, t2 = (a - b) * exp[len + i];
            dst[i] = t1 + t2;
            dst[len - i - 1] = t1 - t2;
        }
    }
}

internal static class TxUtil
{
    /// <summary>{s0, s2, ... s14}</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> LoadEven(ReadOnlySpan<float> s) =>
        Avx2.Permute4x64(Avx.Shuffle(Vector256.Create(s), Vector256.Create(s[8..]), 0x88).AsDouble(), 0xD8).AsSingle();
    /// <summary>{s15, s13, ... s1}</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> LoadRevOdd(ReadOnlySpan<float> s) =>
        Avx2.Permute4x64(Avx.Shuffle(Vector256.Create(s[8..]), Vector256.Create(s), 0x77).AsDouble(), 0x72).AsSingle();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> Reverse(Vector256<float> v) => Vector256.Shuffle(v, Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StoreZip(Vector256<float> a, Vector256<float> b, Span<float> d)
    {
        var l = Avx.UnpackLow(a, b);
        var h = Avx.UnpackHigh(a, b);
        Avx.Permute2x128(l, h, 0x20).CopyTo(d);
        Avx.Permute2x128(l, h, 0x31).CopyTo(d[8..]);
    }

    public static void Deinterleave(ReadOnlySpan<float> s, Span<float> re, Span<float> im)
    {
        int n = s.Length / 2, i = 0;
        re = re[..n];
        im = im[..n];
        if (Avx2.IsSupported)
            for (; i + 8 <= n; i += 8)
            {
                Vector256<float> a = Vector256.Create(s.Slice(2 * i, 8)), b = Vector256.Create(s.Slice(2 * i + 8, 8));
                Avx2.Permute4x64(Avx.Shuffle(a, b, 0x88).AsDouble(), 0xD8).AsSingle().CopyTo(re.Slice(i, 8));
                Avx2.Permute4x64(Avx.Shuffle(a, b, 0xDD).AsDouble(), 0xD8).AsSingle().CopyTo(im.Slice(i, 8));
            }
        for (; i < n; i++) (re[i], im[i]) = (s[2 * i], s[2 * i + 1]);
    }

    public static void Interleave(ReadOnlySpan<float> re, ReadOnlySpan<float> im, Span<float> d)
    {
        int n = d.Length / 2, i = 0;
        re = re[..n];
        im = im[..n];
        if (Avx2.IsSupported)
            for (; i + 8 <= n; i += 8) StoreZip(Vector256.Create(re.Slice(i, 8)), Vector256.Create(im.Slice(i, 8)), d.Slice(2 * i, 16));
        for (; i < n; i++) (d[2 * i], d[2 * i + 1]) = (re[i], im[i]);
    }
}
