// Port of the C transforms of libavutil/tx_template.c for float and double (LGPL-2.1-or-later): split-radix FFT and RDFT.
// All operations are done in the order of the C code, so the results are bit-identical to C without assembly, which
// for double is always. Lengths that are no power of two use the faster transforms of this folder (float only).
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace FFmpeg.Util.Tx;

/// <summary>AV_TX_FLOAT_FFT and AV_TX_DOUBLE_FFT. Create once per size; not thread safe; never allocates per call.</summary>
public sealed class ExactFft<T> where T : struct, IBinaryFloatingPointIeee754<T>
{
    private readonly int[] _map = [];
    private readonly T[] _re, _im;
    private readonly T[][] _cos = [];
    private readonly Fft? _other;
    private readonly float[] _data = [];
    public int Length { get; }

    public ExactFft(int length, bool inverse = false)
    {
        if (length < 1 || length > 1 << 24) throw FFmpegException.InvalidArgument($"invalid FFT length {length}");
        Length = length;
        (_re, _im) = (new T[length + 1], new T[length + 1]);
        if (!BitOperations.IsPow2(length))
        {
            if (typeof(T) != typeof(float)) throw FFmpegException.NotSupported($"FFT length {length} with double precision");
            _other = new(length, inverse);
            _data = new float[2 * length];
            return;
        }
        _map = new int[length];
        for (int i = 0; i < length; i++) _map[i] = -Permute(i, length, inverse ? 1 : 0) & (length - 1);
        _cos = new T[BitOperations.Log2((uint)length) + 1][];
        for (int b = 3; b < _cos.Length; b++)
        {
            int n = 1 << b;
            var t = _cos[b] = new T[n / 4 + 1];
            double freq = 2 * Math.PI / n;
            for (int i = 0; i < n / 4; i++) t[i] = T.CreateTruncating(Math.Cos(i * freq));
        }
    }

    private static int Permute(int i, int len, int inv)
    {
        len >>= 1;
        if (len <= 1) return i & 1;
        if ((i & len) == 0) return Permute(i, len, inv) * 2;
        len >>= 1;
        return Permute(i, len, inv) * 4 + 1 - 2 * (((i & len) == 0 ? 1 : 0) ^ inv);
    }

    /// <summary>2*Length values in and out, interleaved; src and dst may be the same span.</summary>
    public void Transform(ReadOnlySpan<T> src, Span<T> dst)
    {
        Split(src, out var re, out var im);
        Interleave(re, im, dst[..(2 * Length)]);
    }

    private static void Interleave(ReadOnlySpan<T> re, ReadOnlySpan<T> im, Span<T> d)
    {
        int i = 0, w = Vector256<T>.Count;
        if (Avx2.IsSupported)
            for (; i <= re.Length - w; i += w)
            {
                Vector256<T> a = Vector256.Create(re.Slice(i, w)), b = Vector256.Create(im.Slice(i, w)), l, h;
                if (typeof(T) == typeof(float))
                {
                    l = Avx.UnpackLow(a.AsSingle(), b.AsSingle()).As<float, T>();
                    h = Avx.UnpackHigh(a.AsSingle(), b.AsSingle()).As<float, T>();
                }
                else
                {
                    l = Avx.UnpackLow(a.AsDouble(), b.AsDouble()).As<double, T>();
                    h = Avx.UnpackHigh(a.AsDouble(), b.AsDouble()).As<double, T>();
                }
                Vector256.Create(l.GetLower(), h.GetLower()).CopyTo(d.Slice(2 * i, w));
                Vector256.Create(l.GetUpper(), h.GetUpper()).CopyTo(d.Slice(2 * i + w, w));
            }
        for (; i < re.Length; i++)
        {
            d[2 * i] = re[i];
            d[2 * i + 1] = im[i];
        }
    }

    private static void Copy(ReadOnlySpan<T> s, Span<float> d)
    {
        for (int i = 0; i < d.Length; i++) d[i] = float.CreateTruncating(s[i]);
    }

    /// <summary>The result in split form, valid until the next call; both spans have room for one more value.</summary>
    internal void Split(ReadOnlySpan<T> src, out Span<T> re, out Span<T> im)
    {
        int n = Length;
        re = _re.AsSpan(0, n);
        im = _im.AsSpan(0, n);
        src = src[..(2 * n)];
        if (_other is not null)
        {
            Copy(src, _data);
            _other.Transform(_data, _data);
            for (int i = 0; i < n; i++) (re[i], im[i]) = (T.CreateTruncating(_data[2 * i]), T.CreateTruncating(_data[2 * i + 1]));
            return;
        }
        var map = _map.AsSpan(0, n);
        for (int i = 0; i < map.Length; i++)
        {
            int m = 2 * map[i];
            re[i] = src[m];
            im[i] = src[m + 1];
        }
        Run(re, im);
    }

    private void Run(Span<T> re, Span<T> im)
    {
        int n = re.Length;
        if (n <= 4)
        {
            if (n == 4) Four(re, im);
            else if (n == 2)
            {
                (re[0], re[1]) = (re[0] + re[1], re[0] - re[1]);
                (im[0], im[1]) = (im[0] + im[1], im[0] - im[1]);
            }
            return;
        }
        int q = n >> 2, h = n >> 1;
        Run(re[..h], im[..h]);
        Run(re.Slice(h, q), im.Slice(h, q));
        Run(re.Slice(h + q, q), im.Slice(h + q, q));
        ReadOnlySpan<T> cos = _cos[BitOperations.Log2((uint)n)];
        if (q >= Vector256<T>.Count) Combine(re, im, cos, q);
        else if (typeof(T) == typeof(float) && q == 4) Sixteen(re, im, cos);
        else Small(re, im, cos, q);
    }

    private static void Four(Span<T> re, Span<T> im)
    {
        re = re[..4];
        im = im[..4];
        T t3 = re[0] - re[1], t1 = re[0] + re[1], t8 = re[3] - re[2], t6 = re[3] + re[2];
        T t4 = im[0] - im[1], t2 = im[0] + im[1], t7 = im[2] - im[3], t5 = im[2] + im[3];
        re[0] = t1 + t6;
        re[1] = t3 + t7;
        re[2] = t1 - t6;
        re[3] = t3 - t7;
        im[0] = t2 + t5;
        im[1] = t4 + t8;
        im[2] = t2 - t5;
        im[3] = t4 - t8;
    }

    private static void Small(Span<T> re, Span<T> im, ReadOnlySpan<T> cos, int q)
    {
        for (int k = 0; k < q; k++)
        {
            int a = k, b = k + q, c = k + 2 * q, d = k + 3 * q;
            T t1 = re[c], t2 = im[c], t5 = re[d], t6 = im[d];
            if (k > 0)
            {
                T wr = cos[k], wi = cos[q - k], r = t1, i = t2;
                t1 = r * wr + i * wi;
                t2 = i * wr - r * wi;
                (r, i) = (t5, t6);
                t5 = r * wr - i * wi;
                t6 = r * wi + i * wr;
            }
            T r0 = re[a], i0 = im[a], r1 = re[b], i1 = im[b], t3 = t5 - t1, t4 = t2 - t6;
            t5 += t1;
            t6 = t2 + t6;
            re[c] = r0 - t5;
            re[a] = r0 + t5;
            im[d] = i1 - t3;
            im[b] = i1 + t3;
            re[d] = r1 - t4;
            re[b] = r1 + t4;
            im[c] = i0 - t6;
            im[a] = i0 + t6;
        }
    }

    /// <summary>Combine for 16 values, which four lanes hold.</summary>
    private static void Sixteen(Span<T> re, Span<T> im, ReadOnlySpan<T> cos)
    {
        re = re[..16];
        im = im[..16];
        Vector128<float> wr = Vector128.Create(cos[..4]).AsSingle(), wi = Vector128.Shuffle(Vector128.Create(cos.Slice(1, 4)).AsSingle(), Vector128.Create(3, 2, 1, 0));
        Vector128<float> r = Vector128.Create<T>(re.Slice(8, 4)).AsSingle(), i = Vector128.Create<T>(im.Slice(8, 4)).AsSingle();
        var t1 = r * wr + i * wi;
        var t2 = i * wr - r * wi;
        r = Vector128.Create<T>(re.Slice(12, 4)).AsSingle();
        i = Vector128.Create<T>(im.Slice(12, 4)).AsSingle();
        var t5 = r * wr - i * wi;
        var t6 = r * wi + i * wr;
        var t3 = t5 - t1;
        var t4 = t2 - t6;
        t5 += t1;
        t6 = t2 + t6;
        r = Vector128.Create<T>(re[..4]).AsSingle();
        i = Vector128.Create<T>(im.Slice(4, 4)).AsSingle();
        (r - t5).As<float, T>().CopyTo(re.Slice(8, 4));
        (r + t5).As<float, T>().CopyTo(re[..4]);
        (i - t3).As<float, T>().CopyTo(im.Slice(12, 4));
        (i + t3).As<float, T>().CopyTo(im.Slice(4, 4));
        r = Vector128.Create<T>(re.Slice(4, 4)).AsSingle();
        i = Vector128.Create<T>(im[..4]).AsSingle();
        (r - t4).As<float, T>().CopyTo(re.Slice(12, 4));
        (r + t4).As<float, T>().CopyTo(re.Slice(4, 4));
        (i - t6).As<float, T>().CopyTo(im.Slice(8, 4));
        (i + t6).As<float, T>().CopyTo(im[..4]);
    }

    internal static Vector256<T> Reverse(Vector256<T> v) => typeof(T) == typeof(float)
        ? Vector256.Shuffle(v.AsSingle(), Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0)).As<float, T>()
        : Vector256.Shuffle(v.AsDouble(), Vector256.Create(3L, 2, 1, 0)).As<double, T>();

    private static void Combine(Span<T> re, Span<T> im, ReadOnlySpan<T> cos, int q)
    {
        Span<T> ar = re[..q], br = re.Slice(q, q), cr = re.Slice(2 * q, q), dr = re.Slice(3 * q, q);
        Span<T> ai = im[..q], bi = im.Slice(q, q), ci = im.Slice(2 * q, q), di = im.Slice(3 * q, q);
        cos = cos[..(q + 1)];
        int w = Vector256<T>.Count;
        for (int k = 0; k <= q - w; k += w)
        {
            Vector256<T> wr = Vector256.Create(cos.Slice(k, w)), wi = Reverse(Vector256.Create(cos.Slice(q - k - w + 1, w)));
            Vector256<T> r = Vector256.Create<T>(cr.Slice(k, w)), i = Vector256.Create<T>(ci.Slice(k, w));
            var t1 = r * wr + i * wi;
            var t2 = i * wr - r * wi;
            r = Vector256.Create<T>(dr.Slice(k, w));
            i = Vector256.Create<T>(di.Slice(k, w));
            var t5 = r * wr - i * wi;
            var t6 = r * wi + i * wr;
            var t3 = t5 - t1;
            var t4 = t2 - t6;
            t5 += t1;
            t6 = t2 + t6;
            r = Vector256.Create<T>(ar.Slice(k, w));
            i = Vector256.Create<T>(bi.Slice(k, w));
            (r - t5).CopyTo(cr.Slice(k, w));
            (r + t5).CopyTo(ar.Slice(k, w));
            (i - t3).CopyTo(di.Slice(k, w));
            (i + t3).CopyTo(bi.Slice(k, w));
            r = Vector256.Create<T>(br.Slice(k, w));
            i = Vector256.Create<T>(ai.Slice(k, w));
            (r - t4).CopyTo(dr.Slice(k, w));
            (r + t4).CopyTo(br.Slice(k, w));
            (i - t6).CopyTo(ci.Slice(k, w));
            (i + t6).CopyTo(ai.Slice(k, w));
        }
    }
}

/// <summary>AV_TX_FLOAT_RDFT and AV_TX_DOUBLE_RDFT. Length must be a multiple of 4. The input is not changed.</summary>
public sealed class ExactRdft<T> where T : struct, IBinaryFloatingPointIeee754<T>
{
    private readonly ExactFft<T> _fft;
    private readonly T[] _fact = new T[8], _cos, _sin, _data;
    private readonly bool _inverse;
    public int Length { get; }

    public ExactRdft(int length, bool inverse, double scale = 1)
    {
        if (length < 4 || (length & 3) != 0) throw FFmpegException.InvalidArgument($"invalid RDFT length {length}");
        (Length, _inverse) = (length, inverse);
        _fft = new(length / 2, inverse);
        if (typeof(T) == typeof(float)) scale = (float)scale;
        double f = 2 * Math.PI / length, m = inverse ? 2 * scale : scale, inv = inverse ? 1 : 0;
        ReadOnlySpan<double> fact = [(inverse ? 0.5 : 1.0) * m, (inverse ? 0.5 : 1.0) * m, m, -m, 0.5 * m, -0.5 * m, (0.5 - inv) * m, -(0.5 - inv) * m];
        for (int i = 0; i < 8; i++) _fact[i] = T.CreateTruncating(fact[i]);
        (_cos, _sin) = (new T[length / 4], new T[length / 4]);
        for (int i = 0; i < _cos.Length; i++)
        {
            _cos[i] = T.CreateTruncating(Math.Cos(i * f));
            _sin[i] = T.CreateTruncating(Math.Cos((length - i * 4) / 4.0 * f)) * T.CreateTruncating(inverse ? 1 : -1);
        }
        _data = inverse ? new T[length + 2] : [];
    }

    /// <summary>Forward: Length samples to Length + 2 values (complex, interleaved). Inverse: the other way round. src and dst may be the same span.</summary>
    public void Transform(ReadOnlySpan<T> src, Span<T> dst)
    {
        int n = Length, len2 = n >> 1, len4 = n >> 2;
        if (_inverse)
        {
            Span<T> x = _data;
            src[..(n + 2)].CopyTo(x);
            x[1] = x[n];
            Mix(x, x, len2, len4);
            _fft.Transform(x, dst);
            return;
        }
        dst = dst[..(n + 2)];
        _fft.Transform(src, dst);
        Mix(dst, dst, len2, len4);
        dst[n] = dst[1];
        dst[1] = dst[n + 1] = T.Zero;
    }

    private void Mix(ReadOnlySpan<T> s, Span<T> d, int len2, int len4)
    {
        ReadOnlySpan<T> f = _fact, tcos = _cos.AsSpan(0, len4), tsin = _sin.AsSpan(0, len4);
        T dc = s[0], ny = s[1];
        d[0] = f[0] * (dc + ny);
        d[1] = f[1] * (dc - ny);
        d[2 * len4] = f[2] * s[2 * len4];
        d[2 * len4 + 1] = f[3] * s[2 * len4 + 1];
        T f4 = f[4], f5 = f[5], f6 = f[6], f7 = f[7];
        for (int i = typeof(T) == typeof(float) && Avx.IsSupported ? MixVectors(d, tcos, tsin, len2) : 1; i < tcos.Length; i++)
        {
            var a = d.Slice(2 * i, 2);
            var b = d.Slice(2 * (len2 - i), 2);
            T ar = a[0], ai = a[1], br = b[0], bi = b[1], c = tcos[i], sn = tsin[i];
            T t0r = f4 * (ar + br), t0i = f5 * (ai - bi), t1r = f6 * (ai + bi), t1i = f7 * (ar - br);
            T t2r = t1r * c - t1i * sn, t2i = t1r * sn + t1i * c;
            a[0] = t0r + t2r;
            a[1] = t2i - t0i;
            b[0] = t0r - t2r;
            b[1] = t2i + t0i;
        }
    }

    /// <summary>The loop of <see cref="Mix"/> for four pairs of float values at a time; subtractions are additions of the negated value, which is exact.</summary>
    private int MixVectors(Span<T> d, ReadOnlySpan<T> tcos, ReadOnlySpan<T> tsin, int len2)
    {
        float f4 = float.CreateTruncating(_fact[4]), f5 = float.CreateTruncating(_fact[5]), f6 = float.CreateTruncating(_fact[6]), f7 = float.CreateTruncating(_fact[7]);
        Vector256<float> f45 = Vector256.Create(f4, f5, f4, f5, f4, f5, f4, f5), f67 = Vector256.Create(f6, f7, f6, f7, f6, f7, f6, f7);
        Vector256<float> odd = Vector256.Create(0f, -0f, 0f, -0f, 0f, -0f, 0f, -0f), even = Vector256.Create(-0f, 0f, -0f, 0f, -0f, 0f, -0f, 0f);
        int i = 1;
        for (; i <= tcos.Length - 4; i += 4)
        {
            Span<T> pa = d.Slice(2 * i, 8), pb = d.Slice(2 * (len2 - i - 3), 8);
            var a = Vector256.Create<T>(pa).AsSingle();
            var b = Swap(Vector256.Create<T>(pb).AsSingle()) ^ odd;
            Vector128<float> c = Vector128.Create(tcos.Slice(i, 4)).AsSingle(), s = Vector128.Create(tsin.Slice(i, 4)).AsSingle();
            var t0 = (a + b) * f45;
            var t1 = Avx.Permute(a - b, 0xb1) * f67;
            var t2 = Avx.AddSubtract(t1 * Vector256.Create(Vector128.Shuffle(c, Vector128.Create(0, 0, 1, 1)), Vector128.Shuffle(c, Vector128.Create(2, 2, 3, 3))),
                Avx.Permute(t1, 0xb1) * Vector256.Create(Vector128.Shuffle(s, Vector128.Create(0, 0, 1, 1)), Vector128.Shuffle(s, Vector128.Create(2, 2, 3, 3))));
            (t2 + (t0 ^ odd)).As<float, T>().CopyTo(pa);
            Swap(t0 + (t2 ^ even)).As<float, T>().CopyTo(pb);
        }
        return i;

        static Vector256<float> Swap(Vector256<float> v) => Vector256.Shuffle(v.AsDouble(), Vector256.Create(3L, 2, 1, 0)).AsSingle();
    }
}
