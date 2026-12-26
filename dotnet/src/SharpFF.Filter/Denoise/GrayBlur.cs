// Port of the parts of libswscale (utils.c, x86/yuv2yuvX.asm) that vf_smartblur.c and vf_sab.c use to blur a plane (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>
/// sws_scale from gray8 to gray8 of the same size with a filter vector and without SWS_ACCURATE_RND, as it works on x86: all lines except the last two
/// use yuv2yuvX, which rounds every product down.
/// </summary>
internal sealed class GrayBlur
{
    private readonly int _w, _h, _hSize, _vSize, _ring;
    private readonly short[] _hCoefs, _vCoefs, _lines;
    private readonly int[] _hPos, _vPos;
    /// <summary>The horizontal middle part has the same coefficients everywhere.</summary>
    private readonly bool _same;

    public GrayBlur(int w, int h, double[] vec)
    {
        (_w, _h) = (w, h);
        (_hCoefs, _hPos, _hSize) = Create(w, 4, 1 << 14, vec);
        (_vCoefs, _vPos, _vSize) = Create(h, 2, 1 << 12, vec);
        _ring = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)_vSize);
        _lines = new short[(w + 16) * _ring];
        int a = _hSize + 1, b = w - a;
        _same = b > a;
        for (int i = a; i < b && _same; i++) _same = _hPos[i] - i == _hPos[a] - a && _hCoefs.AsSpan(i * _hSize, _hSize).SequenceEqual(_hCoefs.AsSpan(a * _hSize, _hSize));
    }

    /// <summary>sws_getGaussianVec.</summary>
    public static double[] Gaussian(double variance, double quality)
    {
        int n = (int)(variance * quality + 0.5) | 1;
        double middle = (n - 1) * 0.5, sum = 0;
        var c = new double[n];
        for (int i = 0; i < n; i++)
        {
            double d = i - middle;
            c[i] = Math.Exp(-d * d / (2 * variance * variance)) / Math.Sqrt(2 * variance * Math.PI);
        }
        foreach (double v in c) sum += v;
        double height = 1.0 / sum;
        for (int i = 0; i < n; i++) c[i] *= height;
        return c;
    }

    /// <summary>initFilter for a scale of 1.</summary>
    private static (short[], int[], int) Create(int n, int align, int one, double[] vec)
    {
        const long Unit = 1L << 54;
        int size2 = vec.Length, min = 0;
        var pos = new int[n];
        var f2 = new long[n * size2];
        for (int i = 0; i < n; i++)
        {
            pos[i] = i - (size2 - 1) / 2;
            for (int k = 0; k < size2; k++) f2[i * size2 + k] = (long)(vec[k] * Unit);
        }
        for (int i = n - 1; i >= 0; i--)
        {
            int m = size2;
            long cut = 0;
            var row = f2.AsSpan(i * size2, size2);
            for (int j = 0; j < size2; j++)
            {
                cut += Math.Abs(row[0]);
                if (cut > 0.002 * Unit || i < n - 1 && pos[i] >= pos[i + 1]) break;
                row[1..].CopyTo(row);
                row[^1] = 0;
                pos[i]++;
            }
            cut = 0;
            for (int j = size2 - 1; j > 0; j--)
            {
                cut += Math.Abs(row[j]);
                if (cut > 0.002 * Unit) break;
                m--;
            }
            min = Math.Max(min, m);
        }
        if (min == 1 && align == 2) align = 1;
        int size = (min + align - 1) & ~(align - 1);
        var f = new long[n * size];
        for (int i = 0; i < n; i++)
        {
            var row = f.AsSpan(i * size, size);
            for (int j = 0; j < Math.Min(size, size2); j++) row[j] = f2[i * size2 + j];
            if (pos[i] < 0)
            {
                for (int j = 1; j < size; j++)
                {
                    int left = Math.Max(j + pos[i], 0);
                    long v = row[j];
                    row[left] += v;
                    row[j] = 0;
                }
                pos[i] = 0;
            }
            if (pos[i] + size <= n) continue;
            int shift = pos[i] + Math.Min(size - n, 0);
            long acc = 0;
            for (int j = size - 1; j >= 0; j--)
                if (pos[i] + j >= n)
                {
                    acc += row[j];
                    row[j] = 0;
                }
            for (int j = size - 1; j >= 0; j--) row[j] = j < shift ? 0 : row[j - shift];
            pos[i] -= shift;
            row[n - 1 - pos[i]] += acc;
        }
        int outSize = Math.Min(size, (n + align - 1) & ~(align - 1));
        var o = new short[n * outSize];
        for (int i = 0; i < n; i++)
        {
            long error = 0, sum = 0;
            for (int j = 0; j < size; j++) sum += f[i * size + j];
            sum = (sum + one / 2) / one;
            if (sum == 0) sum = 1;
            for (int j = 0; j < outSize; j++)
            {
                long v = f[i * size + j] + error, q = (v >= 0 ? v + (sum >> 1) : v - (sum >> 1)) / sum;
                if (q is < short.MinValue or > short.MaxValue) throw SharpFFException.InvalidArgument("sws: initFilter failed");
                o[i * outSize + j] = (short)q;
                error = v - q * sum;
            }
        }
        return (o, pos, outSize);
    }

    public void Run(Frame src, int p, Span<byte> dst, int stride)
    {
        int ls = _w + 16;
        for (int y = 0, done = 0; y < _h; y++)
        {
            for (int end = Math.Min(_vPos[y] + _vSize, _h); done < end; done++) Horizontal(src.Row(p, done, _w), _lines.AsSpan((done & _ring - 1) * ls, ls));
            Vertical(y, dst.Slice(y * stride, _w));
        }
    }

    private void Horizontal(ReadOnlySpan<byte> s, Span<short> d)
    {
        int n = _hSize, w = _w, x = 0;
        // the middle of the line has the same coefficients everywhere
        int a = n + 1, b = w - n - 1;
        for (; x < Math.Min(a, w); x++) One(s, d, x);
        if (_same && Avx2.IsSupported)
        {
            ReadOnlySpan<short> c = _hCoefs.AsSpan(a * n, n);
            if (n == 4) x = Four(s, d, x, b, _hPos[a] - a, c);
            for (; x <= b - 16; x += 16)
            {
                Vector256<int> lo = default, hi = default;
                int at = _hPos[x];
                for (int j = 0; j < n; j += 2)
                {
                    var k = Pair(c, j);
                    var u = Vector128.Create(s.Slice(at + j, 16));
                    var v = j + 1 < n ? Vector128.Create(s.Slice(at + j + 1, 16)) : default;
                    lo += Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(Sse2.UnpackLow(u, v)), k);
                    hi += Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(Sse2.UnpackHigh(u, v)), k);
                }
                Pack(lo, hi).CopyTo(d[x..]);
            }
        }
        for (; x < w; x++) One(s, d, x);
    }

    private static Vector256<short> Pack(Vector256<int> lo, Vector256<int> hi) => Vector256.Narrow(Vector256.Min(lo >> 7, Vector256.Create(32767)), Vector256.Min(hi >> 7, Vector256.Create(32767)));

    private static Vector256<short> Pair(ReadOnlySpan<short> c, int j) => Vector256.Create((c[j] & 0xffff) | (j + 1 < c.Length ? c[j + 1] : 0) << 16).AsInt16();

    private static int Four(ReadOnlySpan<byte> s, Span<short> d, int x, int end, int shift, ReadOnlySpan<short> c)
    {
        Vector256<short> k0 = Pair(c, 0), k1 = Pair(c, 2);
        for (; x <= end - 16; x += 16)
        {
            var t = s.Slice(x + shift, 19);
            Vector256<short> a = Avx2.ConvertToVector256Int16(Vector128.Create(t)), b = Avx2.ConvertToVector256Int16(Vector128.Create(t[1..])), e = Avx2.ConvertToVector256Int16(Vector128.Create(t[2..])), f = Avx2.ConvertToVector256Int16(Vector128.Create(t[3..]));
            var lo = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), k0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(e, f), k1);
            var hi = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), k0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(e, f), k1);
            Avx2.PackSignedSaturate(lo >> 7, hi >> 7).CopyTo(d[x..]);
        }
        return x;
    }

    private void One(ReadOnlySpan<byte> s, Span<short> d, int x)
    {
        int v = 0, at = _hPos[x];
        var c = _hCoefs.AsSpan(x * _hSize, _hSize);
        for (int j = 0; j < c.Length && at + j < s.Length; j++) v += s[at + j] * c[j];
        d[x] = (short)Math.Min(v >> 7, 32767);
    }

    private void Vertical(int y, Span<byte> d)
    {
        int n = _vSize, ls = _w + 16, x = 0, w = d.Length;
        var c = _vCoefs.AsSpan(y * n, n);
        int pos = _vPos[y], mask = _ring - 1;
        ReadOnlySpan<short> l = _lines;
        int rows = Math.Min(n, _h - _vPos[y]);
        if (n == 1)
        {
            l = l[((pos & mask) * ls)..];
            for (; x < w; x++) d[x] = (byte)Math.Clamp((l[x] + 64) >> 7, 0, 255);
            return;
        }
        if (y >= _h - 2)
        {
            for (; x < w; x++)
            {
                int v = 64 << 12;
                for (int j = 0; j < rows; j++) v += l[(pos + j & mask) * ls + x] * c[j];
                d[x] = (byte)Math.Clamp(v >> 19, 0, 255);
            }
            return;
        }
        int start = ((n - 1) * 8 + 64) >> 4;
        Span<byte> tail = stackalloc byte[16];
        if (rows == 4 && Avx2.IsSupported)
        {
            ReadOnlySpan<short> l0 = l.Slice((pos & mask) * ls, ls), l1 = l.Slice((pos + 1 & mask) * ls, ls), l2 = l.Slice((pos + 2 & mask) * ls, ls), l3 = l.Slice((pos + 3 & mask) * ls, ls);
            Vector256<short> c0 = Vector256.Create(c[0]), c1 = Vector256.Create(c[1]), c2 = Vector256.Create(c[2]), c3 = Vector256.Create(c[3]), s = Vector256.Create((short)start);
            for (; x <= w - 16; x += 16)
            {
                var v = (s + Avx2.MultiplyHigh(Vector256.Create(l0.Slice(x, 16)), c0) + Avx2.MultiplyHigh(Vector256.Create(l1.Slice(x, 16)), c1) + Avx2.MultiplyHigh(Vector256.Create(l2.Slice(x, 16)), c2) + Avx2.MultiplyHigh(Vector256.Create(l3.Slice(x, 16)), c3)) >> 3;
                Sse2.PackUnsignedSaturate(v.GetLower(), v.GetUpper()).CopyTo(d[x..]);
            }
        }
        for (; x < w; x += 16)
        {
            var v = Vector256.Create((short)start);
            for (int j = 0; j < rows; j++) v += MulHigh(Vector256.Create(l.Slice((pos + j & mask) * ls + x, 16)), Vector256.Create(c[j]));
            v = Vector256.Min(Vector256.Max(v >> 3, Vector256<short>.Zero), Vector256.Create((short)255));
            var o = Vector128.Narrow(v.GetLower(), v.GetUpper()).AsByte();
            if (x <= w - 16) o.CopyTo(d[x..]);
            else
            {
                o.CopyTo(tail);
                tail[..(w - x)].CopyTo(d[x..]);
            }
        }
    }

    private static Vector256<short> MulHigh(Vector256<short> a, Vector256<short> b)
    {
        if (Avx2.IsSupported) return Avx2.MultiplyHigh(a, b);
        var (al, ah) = Vector256.Widen(a);
        var (bl, bh) = Vector256.Widen(b);
        return Vector256.Narrow(al * bl >> 16, ah * bh >> 16);
    }
}
