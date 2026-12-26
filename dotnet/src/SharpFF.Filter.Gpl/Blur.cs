// Port of libavfilter/vf_smartblur.c and vf_sab.c (GPL-2.0-or-later).
using SharpFF.Util;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics;

namespace SharpFF.Filter;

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
