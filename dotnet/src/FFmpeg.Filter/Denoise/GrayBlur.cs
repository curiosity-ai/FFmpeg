// Port of libavfilter/vf_smartblur.c and vf_sab.c, and of the parts of libswscale (utils.c, x86/yuv2yuvX.asm) that they use to blur a plane
// (LGPL-2.1-or-later; vf_smartblur.c and vf_sab.c: GPL-2.0-or-later).
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Util;

namespace FFmpeg.Filter;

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
                if (q is < short.MinValue or > short.MaxValue) throw FFmpegException.InvalidArgument("sws: initFilter failed");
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

public sealed class SmartblurFilter : VideoFilter
{
    private readonly GrayBlur?[] _blur = new GrayBlur?[3];
    private readonly int[] _threshold = new int[3];

    protected internal override void ConfigureOutput(Link o)
    {
        string[] names = ["luma", "chroma", "alpha"];
        for (int i = 0; i < 3; i++)
        {
            float radius = (float)Options.D(names[i] + "_radius"), strength = (float)Options.D(names[i] + "_strength");
            _threshold[i] = Options.I(names[i] + "_threshold");
            if (i > 0)
            {
                if (radius < 0.1) radius = (float)Options.D("luma_radius");
                if (strength < -1.0) strength = (float)Options.D("luma_strength");
                if (_threshold[i] < -30) _threshold[i] = Options.I("luma_threshold");
            }
            if (i >= In.Desc.PlaneCount || i == 2 && In.Desc.PlaneCount < 4) continue;
            var vec = GrayBlur.Gaussian(radius, 3f);
            for (int j = 0; j < vec.Length; j++) vec[j] *= strength;
            vec[vec.Length / 2] += 1.0 - strength;
            int p = i == 2 ? 3 : i;
            _blur[i] = new(PlaneW(p), PlaneH(p), vec);
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        for (int p = 0; p < Out.Desc.PlaneCount; p++)
        {
            int k = p == 3 ? 2 : Math.Min(p, 1), t = _threshold[k], w = PlaneW(p);
            _blur[k]!.Run(f, p, o.Data(p), o.Stride(p));
            if (t != 0) for (int y = 0; y < PlaneH(p); y++) Limit(f.Row(p, y, w), o.Row(p, y, w), t);
        }
        Graph.Recycle(f);
        Send(0, o);
    }

    private static void Limit(ReadOnlySpan<byte> s, Span<byte> d, int t)
    {
        s = s[..d.Length];
        int x = 0;
        var vt = Vector256.Create((short)Math.Abs(t));
        for (; x <= d.Length - 16; x += 16)
        {
            Vector256<short> orig = Vector256.WidenLower(Vector128.Create(s.Slice(x, 16)).ToVector256()).AsInt16(), filt = Vector256.WidenLower(Vector128.Create((ReadOnlySpan<byte>)d.Slice(x, 16)).ToVector256()).AsInt16();
            var diff = orig - filt;
            var abs = Vector256.Abs(diff);
            Vector256<short> sign = diff >> 15, step = (vt ^ sign) - sign, r;
            if (t > 0)
                r = Vector256.ConditionalSelect(Vector256.GreaterThan(abs, vt + vt), orig, Vector256.ConditionalSelect(Vector256.GreaterThan(abs, vt), orig - step, filt));
            else
                r = Vector256.ConditionalSelect(Vector256.LessThanOrEqual(abs, vt), orig, Vector256.ConditionalSelect(Vector256.LessThanOrEqual(abs, vt + vt), filt + step, filt));
            Vector128.Narrow(r.GetLower(), r.GetUpper()).AsByte().CopyTo(d[x..]);
        }
        for (; x < d.Length; x++)
        {
            int diff = s[x] - d[x], a = Math.Abs(diff), at = Math.Abs(t), step = diff < 0 ? -at : at;
            if (t > 0) d[x] = a > 2 * t ? s[x] : a > t ? (byte)(s[x] - step) : d[x];
            else d[x] = a <= at ? s[x] : a <= 2 * at ? (byte)(d[x] + step) : d[x];
        }
    }
}

public sealed class SabFilter : VideoFilter
{
    private sealed class Param
    {
        public GrayBlur Pre = null!;
        public int Width;
        public int[] Distance = [];
        /// <summary>For the difference of a sample and the center, from 256.</summary>
        public readonly int[] Color = new int[512];
    }

    private readonly Param[] _params = new Param[2];
    private byte[] _pre = [];
    private readonly PaddedPlane _src = new(), _filtered = new();
    private Frame? _work;
    private long[] _sums = [];

    protected internal override void ConfigureOutput(Link o)
    {
        for (int i = 0; i < 2; i++)
        {
            string n = i == 0 ? "luma" : "chroma";
            float radius = (float)Options.D(n + "_radius"), pre = (float)Options.D(n + "_pre_filter_radius"), strength = (float)Options.D(n + "_strength");
            if (i > 0)
            {
                if (radius < 0.1) radius = (float)Options.D("luma_radius");
                if (pre < 0.1) pre = (float)Options.D("luma_pre_filter_radius");
                if (strength < 0.1) strength = (float)Options.D("luma_strength");
            }
            var p = _params[i] = new() { Pre = new(PlaneW(i), PlaneH(i), GrayBlur.Gaussian(pre, 3f)) };
            var vec = GrayBlur.Gaussian(strength, 5.0);
            int mid = vec.Length / 2;
            for (int k = 0; k < 512; k++)
            {
                int at = k - 256 + mid;
                p.Color[512 - k & 511] = (int)((at < 0 || at >= vec.Length ? 0.0 : vec[at]) / vec[mid] * (1 << 12) + 0.5);
            }
            vec = GrayBlur.Gaussian(radius, 3f);
            p.Width = vec.Length;
            p.Distance = new int[vec.Length * vec.Length];
            for (int y = 0; y < vec.Length; y++)
                for (int x = 0; x < vec.Length; x++) p.Distance[y * vec.Length + x] = (int)(vec[x] * vec[y] * (1 << 10) + 0.5);
        }
        _work = new Frame();
        _work.AllocVideo(PixelFormat.Gray, In.Width, In.Height);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        for (int p = 0; p < 3; p++) Blur(f, o, p, _params[p == 0 ? 0 : 1]);
        Graph.Recycle(f);
        Send(0, o);
    }

    private void Blur(Frame f, Frame o, int p, Param k)
    {
        int w = PlaneW(p), h = PlaneH(p), n = k.Width, r = n / 2;
        k.Pre.Run(f, p, _work!.Data(0), _work.Stride(0));
        _src.Load(f, p, w, h, 1, r, Border.Reflect);
        _filtered.Load(_work, 0, w, h, 1, r, Border.Reflect);
        ReadOnlySpan<int> dist = k.Distance;
        if (_sums.Length < w) _sums = new long[w];
        for (int y = 0; y < h; y++)
        {
            var d = o.Row(p, y, w);
            var center = _filtered.From(y, 0)[..w];
            var sums = _sums.AsSpan(0, w);
            sums.Clear();
            for (int dy = 0; dy < n; dy++)
            {
                ReadOnlySpan<byte> s = _src.From(y + dy - r, -r)[..(w + 2 * r)], t = _filtered.From(y + dy - r, -r)[..(w + 2 * r)];
                if (n == 3) Row3(sums, s, t, center, dist.Slice(3 * dy, 3), k.Color);
                else RowN(sums, s, t, center, dist.Slice(dy * n, n), k.Color);
            }
            Divide(sums, d);
        }
    }

    /// <summary>Adds the weighted samples (low half) and the weights (high half) of one row of the window.</summary>
    private static void Row3(Span<long> sums, ReadOnlySpan<byte> s, ReadOnlySpan<byte> t, ReadOnlySpan<byte> center, ReadOnlySpan<int> dist, ReadOnlySpan<int> colors)
    {
        int c0 = dist[0], c1 = dist[1], c2 = dist[2];
        center = center[..sums.Length];
        for (int x = 0; x < sums.Length; x++)
        {
            var color = colors.Slice(256 - center[x], 256);
            ReadOnlySpan<byte> a = s.Slice(x, 3), b = t.Slice(x, 3);
            sums[x] += (long)(color[b[0]] * c0) * (a[0] + (1L << 32)) + (long)(color[b[1]] * c1) * (a[1] + (1L << 32)) + (long)(color[b[2]] * c2) * (a[2] + (1L << 32));
        }
    }

    private static void RowN(Span<long> sums, ReadOnlySpan<byte> s, ReadOnlySpan<byte> t, ReadOnlySpan<byte> center, ReadOnlySpan<int> dist, ReadOnlySpan<int> colors)
    {
        center = center[..sums.Length];
        for (int x = 0; x < sums.Length; x++)
        {
            var color = colors.Slice(256 - center[x], 256);
            ReadOnlySpan<byte> a = s.Slice(x, dist.Length), b = t.Slice(x, dist.Length);
            long sum = 0;
            for (int i = 0; i < dist.Length; i++) sum += (long)(color[b[i]] * dist[i]) * (a[i] + (1L << 32));
            sums[x] += sum;
        }
    }

    /// <summary>(sum + div / 2) / div. The numbers are positive and have at most 32 bits, so the double quotient truncates to the same value.</summary>
    private static void Divide(ReadOnlySpan<long> sums, Span<byte> d)
    {
        int x = 0;
        for (; x <= sums.Length - 8; x += 8)
        {
            Vector256<int> a = Vector256.Create(sums.Slice(x, 4)).AsInt32(), b = Vector256.Create(sums.Slice(x + 4, 4)).AsInt32(), order = Vector256.Create(0, 2, 4, 6, 1, 3, 5, 7);
            a = Vector256.Shuffle(a, order);
            b = Vector256.Shuffle(b, order);
            Vector256<int> sum = Vector256.Create(a.GetLower(), b.GetLower()), div = Vector256.Create(a.GetUpper(), b.GetUpper());
            sum += div >>> 1;
            var (sl, sh) = Vector256.Widen(sum);
            var (dl, dh) = Vector256.Widen(div);
            var q = Vector256.Narrow(Vector256.Floor(Vector256.ConvertToDouble(sl) / Vector256.ConvertToDouble(dl)), Vector256.Floor(Vector256.ConvertToDouble(sh) / Vector256.ConvertToDouble(dh)));
            U8.Store8(d, x, Vector256.ConvertToInt32Native(q));
        }
        for (; x < sums.Length; x++)
        {
            int sum = (int)sums[x], div = (int)(sums[x] >> 32);
            d[x] = (byte)((sum + div / 2) / div);
        }
    }

    public override void Dispose() => _work?.Dispose();
}
