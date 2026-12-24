// Port of libavfilter/vf_hqdn3d.c, vf_nlmeans.c, vf_cas.c, vf_deband.c, vf_deblock.c and vf_median.c (LGPL-2.1-or-later; vf_hqdn3d.c: GPL-2.0-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterDenoise()
    {
        Add("hqdn3d", static () => new Hqdn3dFilter());
        Add("nlmeans", static () => new NlMeansFilter());
        Add("cas", static () => new CasFilter());
        Add("deband", static () => new DebandFilter());
        Add("deblock", static () => new DeblockFilter());
        Add("median", static () => new MedianFilter());
        RegisterDenoiseMore();
    }

    static partial void RegisterDenoiseMore();
}

public sealed class Hqdn3dFilter : VideoFilter
{
    private readonly short[][] _coefs = new short[4][];
    private readonly ushort[]?[] _frames = new ushort[3][];
    private ushort[] _line = [];

    protected internal override void ConfigureOutput(Link o)
    {
        double ls = Options.D("luma_spatial"), cs = Options.D("chroma_spatial"), lt = Options.D("luma_tmp"), ct = Options.D("chroma_tmp");
        if (ls == 0) ls = 4.0;
        if (cs == 0) cs = 3.0 * ls / 4.0;
        if (lt == 0) lt = 6.0 * ls / 4.0;
        if (ct == 0) ct = lt * cs / ls;
        _coefs[0] = Coefs(ls);
        _coefs[1] = Coefs(lt);
        _coefs[2] = Coefs(cs);
        _coefs[3] = Coefs(ct);
        _line = new ushort[In.Width];
    }

    private short[] Coefs(double strength)
    {
        int bits = Depth == 16 ? 8 : 4, n = 256 << bits;
        var t = new short[2 * n];
        double gamma = Math.Log(0.25) / Math.Log(1.0 - Math.Min(strength, 252.0) / 255.0 - 0.00001);
        for (int i = -n; i < n; i++)
        {
            double f = (i * (1 << (9 - bits)) + (1 << (8 - bits)) - 1) / 512.0;
            double simil = Math.Max(0, 1.0 - Math.Abs(f) / 255.0);
            t[n + i] = (short)Round(Math.Pow(simil, gamma) * 256.0 * f);
        }
        t[0] = strength != 0 ? (short)1 : (short)0;
        return t;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        Frame o = f;
        if (!Enabled) o = NewLike(f);
        else MakeWritable(f);
        for (int p = 0; p < 3; p++)
            if (Depth == 8) Denoise<U8>(f, o, p);
            else Denoise<U16>(f, o, p);
        if (!Enabled) Graph.Recycle(o);
        Send(0, f);
    }

    private void Denoise<T>(Frame f, Frame o, int p) where T : struct, IPix
    {
        int w = PlaneW(p), h = PlaneH(p), n = w * T.Size, up = 16 - Depth, half = ((1 << up) - 1) >> 1, mask = (1 << Depth) - 1;
        var prev = _frames[p];
        if (prev is null)
        {
            _frames[p] = prev = new ushort[w * h];
            for (int y = 0; y < h; y++)
            {
                var s = f.Row(p, y, n);
                for (int x = 0; x < w; x++) prev[y * w + x] = (ushort)(((T.Get(s, x) & mask) << up) + half);
            }
        }
        short[] spatial = _coefs[p == 0 ? 0 : 2], temporal = _coefs[p == 0 ? 1 : 3];
        for (int y = 0; y < h; y++)
            if (y == 0) First<T>(f.Row(p, y, n), o.Row(p, y, n), _line.AsSpan(0, w), prev.AsSpan(0, w), spatial, temporal, up, half, mask);
            else Row<T>(f.Row(p, y, n), o.Row(p, y, n), _line.AsSpan(0, w), prev.AsSpan(y * w, w), spatial, temporal, up, half, mask);
    }

    private static void First<T>(ReadOnlySpan<byte> s, Span<byte> d, Span<ushort> line, Span<ushort> frame, ReadOnlySpan<short> spatial, ReadOnlySpan<short> temporal, int up, int half, int mask) where T : struct, IPix
    {
        int mid = spatial.Length / 2, shift = mid == 4096 ? 4 : 0, left = ((T.Get(s, 0) & mask) << up) + half;
        for (int x = 0; x < line.Length; x++)
        {
            int c = ((T.Get(s, x) & mask) << up) + half;
            left = c + spatial[mid + ((left - c) >> shift)];
            line[x] = (ushort)left;
            int v = left + temporal[mid + ((frame[x] - left) >> shift)];
            frame[x] = (ushort)v;
            T.Put(d, x, v >> up);
        }
    }

    private static void Row<T>(ReadOnlySpan<byte> s, Span<byte> d, Span<ushort> line, Span<ushort> frame, ReadOnlySpan<short> spatial, ReadOnlySpan<short> temporal, int up, int half, int mask) where T : struct, IPix
    {
        int w = line.Length, mid = spatial.Length / 2, shift = mid == 4096 ? 4 : 0;
        s = s[..(w * T.Size)];
        d = d[..(w * T.Size)];
        frame = frame[..w];
        int left = ((T.Get(s, 0) & mask) << up) + half;
        for (int x = 0; x < line.Length; x++)
        {
            int t = left + spatial[mid + ((line[x] - left) >> shift)];
            if (x + 1 < w)
            {
                int c = ((T.Get(s, x + 1) & mask) << up) + half;
                left = c + spatial[mid + ((left - c) >> shift)];
            }
            line[x] = (ushort)t;
            t += temporal[mid + ((frame[x] - t) >> shift)];
            frame[x] = (ushort)t;
            T.Put(d, x, t >> up);
        }
    }

    protected override void OnOptionsChanged() => ConfigureOutput(Out);
}

public sealed class NlMeansFilter : VideoFilter
{
    private int _patch, _patchUv, _research, _researchUv, _iiStride, _iiWidth;
    private uint _maxDiff;
    private float[] _lut = [], _weight = [], _sum = [];
    private uint[] _ii = [];
    private readonly PaddedPlane _src = new();

    protected internal override void Init()
    {
        double h = Options.D("s") * 10.0, scale = 1.0 / (h * h);
        _maxDiff = (uint)(Math.Log(255.0) / scale);
        _lut = new float[_maxDiff + 1];
        for (int i = 0; i < _maxDiff; i++) _lut[i] = (float)Math.Exp(-i * scale);
        int r = Options.I("r") | 1, p = Options.I("p") | 1, rc = Options.I("rc"), pc = Options.I("pc");
        rc = rc == 0 ? r : rc | 1;
        pc = pc == 0 ? p : pc | 1;
        (_research, _researchUv, _patch, _patchUv) = (r / 2, rc / 2, p / 2, pc / 2);
    }

    protected internal override void ConfigureOutput(Link o)
    {
        int e = Math.Max(_research, _researchUv) + Math.Max(_patch, _patchUv);
        _iiWidth = In.Width + 2 * e;
        _iiStride = (_iiWidth + 1 + 3) & ~3;
        _ii = new uint[(In.Height + 2 * e + 1) * _iiStride + 8];
        _weight = new float[In.Width * In.Height];
        _sum = new float[In.Width * In.Height];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        for (int p = 0; p < Out.Desc.PlaneCount; p++) Plane(f, o, p, p == 0 ? _patch : _patchUv, p == 0 ? _research : _researchUv);
        Graph.Recycle(f);
        Send(0, o);
    }

    private void Plane(Frame f, Frame o, int plane, int p, int r)
    {
        int w = PlaneW(plane), h = PlaneH(plane), e = r + p, stride = _iiStride;
        _src.Load(f, plane, w, h, 1, 2 * r + p);
        Span<float> weight = _weight.AsSpan(0, w * h), sum = _sum.AsSpan(0, w * h);
        weight.Clear();
        sum.Clear();
        for (int oy = -r; oy <= r; oy++)
            for (int ox = -r; ox <= r; ox++)
            {
                if (ox == 0 && oy == 0) continue;
                // integral image of the squared differences between the plane and the plane moved by (ox, oy); its first line and column are 0.
                // Only the part that is used below is computed.
                int x0 = Math.Max(0, -ox), y0 = Math.Max(0, -oy), x1 = Math.Min(w, w - ox), y1 = Math.Min(h, h - oy);
                if (x1 <= x0 || y1 <= y0) continue;
                int bw = 2 * p + 1, iw = x1 - x0 + bw - 1;
                var ii = _ii.AsSpan();
                ii[..(iw + 1)].Clear();
                for (int y = 0; y < y1 - y0 + bw - 1; y++)
                {
                    ReadOnlySpan<byte> a = _src.From(y0 + y - p, x0 - p)[..iw], b = _src.From(y0 + y - p + oy, x0 - p + ox)[..iw];
                    var up = ii.Slice(y * stride + 1, iw + 8);
                    var d = ii.Slice((y + 1) * stride, iw + 9);
                    d[0] = 0;
                    Integrate(a, b, up, d[1..]);
                }
                for (int y = y0; y < y1; y++)
                {
                    int t = (y - y0) * stride, n = x1 - x0;
                    Weights(ii.Slice(t, n), ii.Slice(t + bw, n), ii.Slice(t + bw * stride, n), ii.Slice(t + bw * stride + bw, n), _src.From(y + oy, x0 + ox)[..n], weight.Slice(y * w + x0, n), sum.Slice(y * w + x0, n), _lut, _maxDiff);
                }
            }
        for (int y = 0; y < h; y++)
        {
            var s = f.Row(plane, y, w);
            var d = o.Row(plane, y, w);
            for (int x = 0; x < w; x++) d[x] = (byte)Math.Clamp(ToInt32((sum[y * w + x] + 1f * s[x]) / (weight[y * w + x] + 1f) + 0.5f), 0, 255);
        }
    }

    private static void Integrate(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<uint> up, Span<uint> d)
    {
        uint acc = 0;
        int x = 0;
        if (Avx2.IsSupported)
            for (; x <= a.Length - 8; x += 8)
            {
                var v = U8.Load8(a, x) - U8.Load8(b, x);
                var s = Avx2.MultiplyLow(v.AsInt16(), v.AsInt16()).AsUInt32() & Vector256.Create(0xffffu);
                s += Avx2.ShiftLeftLogical128BitLane(s, 4);
                s += Avx2.ShiftLeftLogical128BitLane(s, 8);
                s += Avx2.Permute2x128(s, s, 0x08) is var low ? Avx2.Shuffle(low, 0xff) : default;
                s += Vector256.Create(acc);
                acc = s[7];
                (s + Vector256.Create(up.Slice(x, 8))).CopyTo(d[x..]);
            }
        for (; x < a.Length; x++)
        {
            int v = a[x] - b[x];
            acc += (uint)(v * v);
            d[x] = up[x] + acc;
        }
    }

    private static void Weights(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b, ReadOnlySpan<uint> d, ReadOnlySpan<uint> e, ReadOnlySpan<byte> src, Span<float> total, Span<float> sum, ReadOnlySpan<float> lut, uint max)
    {
        int x = 0;
        var vmax = Vector256.Create(max);
        for (; x <= src.Length - 8; x += 8)
        {
            var i = Vector256.Min(Vector256.Create(e.Slice(x, 8)) - Vector256.Create(d.Slice(x, 8)) - Vector256.Create(b.Slice(x, 8)) + Vector256.Create(a.Slice(x, 8)), vmax);
            if (i == vmax) continue;
            Vector128<ulong> l = i.GetLower().AsUInt64(), h = i.GetUpper().AsUInt64();
            ulong i0 = l.ToScalar(), i2 = l.GetElement(1), i4 = h.ToScalar(), i6 = h.GetElement(1);
            var w = Vector256.Create(lut[(int)(uint)i0], lut[(int)(i0 >> 32)], lut[(int)(uint)i2], lut[(int)(i2 >> 32)], lut[(int)(uint)i4], lut[(int)(i4 >> 32)], lut[(int)(uint)i6], lut[(int)(i6 >> 32)]);
            var s = Vector256.ConvertToSingle(U8.Load8(src, x)) * w;
            (Vector256.Create((ReadOnlySpan<float>)total.Slice(x, 8)) + w).CopyTo(total[x..]);
            (Vector256.Create((ReadOnlySpan<float>)sum.Slice(x, 8)) + s).CopyTo(sum[x..]);
        }
        for (; x < src.Length; x++)
        {
            uint i = Math.Min(e[x] - d[x] - b[x] + a[x], max);
            float w = lut[(int)i];
            total[x] += w;
            sum[x] += w * src[x];
        }
    }
}

public sealed class CasFilter : VideoFilter
{
    private readonly PaddedPlane _src = new();

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        for (int p = 0; p < Out.Desc.PlaneCount; p++)
        {
            int bytes = Depth > 8 ? 2 : 1, n = PlaneW(p) * bytes;
            if ((Options.I("planes") >> p & 1) == 0) CopyPlane(o, p, f, p, n, PlaneH(p));
            else if (bytes == 1) Plane<U8>(f, o, p, 511);
            else Plane<U16>(f, o, p, 2 * (1 << Depth) - 1);
        }
        Graph.Recycle(f);
        Send(0, o);
    }

    private void Plane<T>(Frame f, Frame o, int p, int top) where T : struct, IPix
    {
        int w = PlaneW(p), h = PlaneH(p), max = (1 << Depth) - 1;
        float strength = -(16f + (4.01f - 16f) * (float)Options.D("strength"));
        _src.Load(f, p, w, h, T.Size, 1);
        var last = new int[8].AsSpan();
        for (int y = 0; y < h; y++)
        {
            int n = (w + 10) * T.Size;
            ReadOnlySpan<byte> a = _src.From(y - 1, -T.Size)[..n], b = _src.From(y, -T.Size)[..n], c = _src.From(y + 1, -T.Size)[..n];
            var d = o.Row(p, y, w * T.Size);
            int x = 0;
            for (; x < w; x += 8)
            {
                Vector256<int> v1 = T.Load8(a, x + 1), v3 = T.Load8(b, x), e = T.Load8(b, x + 1), v5 = T.Load8(b, x + 2), v7 = T.Load8(c, x + 1);
                Vector256<int> k0 = T.Load8(a, x), k2 = T.Load8(a, x + 2), k6 = T.Load8(c, x), k8 = T.Load8(c, x + 2);
                var mn = Vector256.Min(Vector256.Min(Vector256.Min(v3, e), Vector256.Min(v5, v1)), v7);
                mn += Vector256.Min(mn, Vector256.Min(Vector256.Min(k0, k2), Vector256.Min(k6, k8)));
                var mx = Vector256.Max(Vector256.Max(Vector256.Max(v3, e), Vector256.Max(v5, v1)), v7);
                mx += Vector256.Max(mx, Vector256.Max(Vector256.Max(k0, k2), Vector256.Max(k6, k8)));
                var amp = Vector256.ConvertToSingle(Vector256.Min(mn, Vector256.Create(top) - mx)) / Vector256.ConvertToSingle(mx);
                // an area of zeros gives NaN; the result is 0 with any weight
                amp = Vector256.ConditionalSelect(Vector256.Equals(amp, amp), amp, Vector256<float>.One);
                var weight = Vector256.Sqrt(Vector256.Max(Vector256.Min(amp, Vector256<float>.One), Vector256<float>.Zero)) / Vector256.Create(strength);
                var r = (Vector256.ConvertToSingle(v1 + v3 + v5 + v7) * weight + Vector256.ConvertToSingle(e)) / (Vector256<float>.One + Vector256.Create(4f) * weight);
                var q = Vector256.Min(Vector256.Max(Vector256.ConvertToInt32(r), Vector256<int>.Zero), Vector256.Create(max));
                if (x <= w - 8) T.Store8(d, x, q);
                else for (int i = x; i < w; i++) T.Put(d, i, q.GetElement(i - x));
            }
        }
    }
}

public sealed class DebandFilter : VideoFilter
{
    private int[] _x = [], _y = [];
    private readonly int[] _thr = new int[4];
    /// <summary>For the luma and chroma size, distances of two of the reference samples in the plane; the others are at the opposite side.</summary>
    private readonly int[][] _down = [[], []], _up = [[], []];
    private int _reach;
    private readonly byte[][] _planes = new byte[4][];

    protected internal override void QueryFormats() => SetFormats(List(Options.B("coupling") ? "deband.cpix_fmts" : "deband.pix_fmts"));

    protected internal override void ConfigureOutput(Link o)
    {
        int w = In.Width, h = In.Height, range = Options.I("range");
        float direction = (float)Options.D("direction");
        for (int p = 0; p < In.Desc.Comp.Length; p++)
        {
            _thr[p] = (int)(((1 << In.Desc.Comp[p].Depth) - 1) * (float)Options.D((p + 1) + "thr"));
            _planes[p] = new byte[PlaneW(p) * PlaneH(p) * (Depth > 8 ? 2 : 1)];
        }
        (_x, _y, _reach) = (new int[w * h], new int[w * h], 0);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float r = MathF.Sin(x * 12.9898f + y * 78.233f) * 43758.545f;
                r -= MathF.Floor(r);
                float dir = direction < 0 ? -direction : r * direction;
                int dist = range < 0 ? -range : ToInt32(r * range);
                _x[y * w + x] = ToInt32(MathF.Cos(dir) * dist);
                _y[y * w + x] = ToInt32(MathF.Sin(dir) * dist);
                _reach = Math.Max(_reach, Math.Max(Math.Abs(_x[y * w + x]), Math.Abs(_y[y * w + x])));
            }
        for (int c = 0; c < Math.Min(In.Desc.PlaneCount, 2); c++)
        {
            int cw = PlaneW(c), ch = PlaneH(c);
            (_down[c], _up[c]) = (new int[cw * ch], new int[cw * ch]);
            for (int y = 0; y < ch; y++)
                for (int x = 0; x < cw; x++)
                {
                    int dx = _x[y * w + x], dy = _y[y * w + x] * cw;
                    (_down[c][y * cw + x], _up[c][y * cw + x]) = (dy + dx, dy - dx);
                }
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        for (int p = 0; p < Out.Desc.PlaneCount; p++)
        {
            int n = PlaneW(p) * (Depth > 8 ? 2 : 1);
            for (int y = 0; y < PlaneH(p); y++) f.Row(p, y, n).CopyTo(_planes[p].AsSpan(y * n));
        }
        if (Options.B("coupling"))
        {
            if (Depth > 8) Coupled<U16>(o);
            else Coupled<U8>(o);
        }
        else
            for (int p = 0; p < Out.Desc.PlaneCount; p++)
                if (Depth > 8) Plane<U16>(o, p);
                else Plane<U8>(o, p);
        Graph.Recycle(f);
        Send(0, o);
    }

    /// <summary>The average of the four reference samples, and whether the sample is close enough to be replaced.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Test<T>(ReadOnlySpan<byte> s, int x, int y, int w, int h, int dx, int dy, int thr, bool blur, out int src, out int avg) where T : struct, IPix
    {
        int below = Math.Clamp(y + dy, 0, h - 1) * w, above = Math.Clamp(y - dy, 0, h - 1) * w, right = Math.Clamp(x + dx, 0, w - 1), left = Math.Clamp(x - dx, 0, w - 1);
        int r0 = T.Get(s, below + right), r1 = T.Get(s, above + right), r2 = T.Get(s, above + left), r3 = T.Get(s, below + left);
        src = T.Get(s, y * w + x);
        avg = (r0 + r1 + r2 + r3) >> 2;
        if (blur) return Math.Abs(src - avg) < thr;
        return Math.Abs(src - r0) < thr && Math.Abs(src - r1) < thr && Math.Abs(src - r2) < thr && Math.Abs(src - r3) < thr;
    }

    private void Plane<T>(Frame o, int p) where T : struct, IPix
    {
        int w = PlaneW(p), h = PlaneH(p), thr = _thr[p];
        bool blur = Options.B("blur");
        ReadOnlySpan<byte> s = _planes[p];
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<int> dx = _x.AsSpan(y * In.Width, w), dy = _y.AsSpan(y * In.Width, w);
            var d = o.Row(p, y, w * T.Size);
            int reach = _reach, x = 0, inner = y >= reach && y < h - reach && w > 2 * reach ? w - reach : 0;
            if (inner > 0)
            {
                for (; x < reach; x++) T.Put(d, x, Test<T>(s, x, y, w, h, dx[x], dy[x], thr, blur, out int src, out int avg) ? avg : src);
                int c = p is 1 or 2 ? 1 : 0;
                if (blur) Inner<T, True>(s, d, _down[c].AsSpan(y * w, inner), _up[c].AsSpan(y * w, inner), y * w, x, thr);
                else Inner<T, False>(s, d, _down[c].AsSpan(y * w, inner), _up[c].AsSpan(y * w, inner), y * w, x, thr);
                x = inner;
            }
            for (; x < dx.Length; x++) T.Put(d, x, Test<T>(s, x, y, w, h, dx[x], dy[x], thr, blur, out int src, out int avg) ? avg : src);
        }
    }

    private interface IFlag { static abstract bool On { get; } }
    private readonly struct True : IFlag { public static bool On => true; }
    private readonly struct False : IFlag { public static bool On => false; }

    /// <summary>-1 if |d| >= thr, else 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Far(int d, int thr) => (thr - 1 - d | thr - 1 + d) >> 31;

    /// <summary>Fetches the four reference samples as one integer each, then tests eight pixels at once.</summary>
    private static int InnerBytes<TBlur>(ReadOnlySpan<byte> s, Span<byte> d, ReadOnlySpan<int> down, ReadOnlySpan<int> up, int row, int x, int thr) where TBlur : struct, IFlag
    {
        Span<uint> refs = stackalloc uint[32];
        var limit = Vector256.Create((byte)Math.Clamp(thr - 1, 0, 255));
        if (thr <= 0) return x;
        for (; x <= down.Length - 32; x += 32)
        {
            ReadOnlySpan<int> dn = down.Slice(x, 32), u = up.Slice(x, 32);
            for (int j = 0; j < refs.Length; j++)
            {
                int i = row + x + j, a = dn[j], b = u[j];
                refs[j] = (uint)(s[i + a] | s[i - b] << 8 | s[i - a] << 16 | s[i + b] << 24);
            }
            for (int j = 0; j < 32; j += 8)
            {
                var r = Vector256.Create((ReadOnlySpan<uint>)refs.Slice(j, 8)).AsByte();
                var v = U8.Load8(s, row + x + j);
                var sum = (r.AsUInt16() & Vector256.Create((ushort)255)) + (r.AsUInt16() >>> 8);
                var avg = (sum.AsInt32() & Vector256.Create(65535)) + (sum.AsInt32() >>> 16) >>> 2;
                var other = TBlur.On ? avg.AsByte() : r;
                var same = TBlur.On ? v.AsByte() : (v * Vector256.Create(0x01010101)).AsByte();
                var gap = Vector256.Max(same, other) - Vector256.Min(same, other);
                var near = Vector256.Equals(Vector256.Max(gap, limit), limit).AsInt32();
                U8.Store8(d, x + j, Vector256.ConditionalSelect(Vector256.Equals(near, Vector256.Create(-1)), avg, v));
            }
        }
        return x;
    }

    /// <summary>The part of a row whose reference samples are all inside the plane.</summary>
    private static void Inner<T, TBlur>(ReadOnlySpan<byte> s, Span<byte> d, ReadOnlySpan<int> down, ReadOnlySpan<int> up, int row, int x, int thr) where T : struct, IPix where TBlur : struct, IFlag
    {
        up = up[..down.Length];
        if (T.Size == 1) x = InnerBytes<TBlur>(s, d, down, up, row, x, thr);
        for (; (uint)x < (uint)down.Length; x++)
        {
            int i = row + x, a = down[x], b = up[x], v = T.Get(s, i), r0 = T.Get(s, i + a), r1 = T.Get(s, i - b), r2 = T.Get(s, i - a), r3 = T.Get(s, i + b), avg = r0 + r1 + r2 + r3 >> 2;
            // no branches: noise makes them unpredictable. The mask is 0 if all differences are below the threshold, else -1
            int far = TBlur.On ? Far(v - avg, thr) : Far(v - r0, thr) | Far(v - r1, thr) | Far(v - r2, thr) | Far(v - r3, thr);
            T.Put(d, x, avg ^ ((avg ^ v) & far));
        }
    }

    private void Coupled<T>(Frame o) where T : struct, IPix
    {
        int w = In.Width, h = In.Height, planes = Out.Desc.PlaneCount;
        bool blur = Options.B("blur");
        Span<int> src = stackalloc int[4], avg = stackalloc int[4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                bool all = true;
                for (int p = 0; p < planes; p++) all &= Test<T>(_planes[p], x, y, w, h, _x[y * w + x], _y[y * w + x], _thr[p], blur, out src[p], out avg[p]);
                for (int p = 0; p < planes; p++) T.Put(o.Row(p, y, w * T.Size), x, all ? avg[p] : src[p]);
            }
    }

    protected override void OnOptionsChanged()
    {
        if (Options.B("coupling") && (In.Desc.Log2ChromaW | In.Desc.Log2ChromaH) != 0)
        {
            Options.SetValue("coupling", 0);
            throw Invalid("coupling needs a pixel format without chroma subsampling");
        }
        ConfigureOutput(Out);
    }
}

public sealed class DeblockFilter : VideoFilter
{
    private int _ath, _bth, _gth, _dth, _max;
    private bool _strong;

    protected internal override void ConfigureOutput(Link o)
    {
        _max = (1 << Depth) - 1;
        int T(string s) => (int)((float)Options.D(s) * _max);
        (_ath, _bth, _gth, _dth, _strong) = (T("alpha"), T("beta"), T("gamma"), T("delta"), Options.I("filter") == 1);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        for (int p = 0; p < Out.Desc.PlaneCount; p++)
        {
            if ((Options.I("planes") >> p & 1) == 0) continue;
            if (Depth <= 8) Plane<U8>(f, p);
            else Plane<U16>(f, p);
        }
        Send(0, f);
    }

    private void Plane<T>(Frame f, int p) where T : struct, IPix
    {
        int w = PlaneW(p), h = PlaneH(p), block = Options.I("block"), size = T.Size, step = f.Stride(p);
        if (step < 0) throw FFmpegException.NotSupported("deblock: bottom-up frames");
        var data = f.Data(p);
        for (int x = block; x < w; x += block) Vertical<T>(data[((x - 3) * size)..], step, Math.Min(block, h));
        for (int y = block; ; y += block)
        {
            bool last = y >= h - block;
            if (last && y > h - 1) break;
            int row = y * step;
            // C goes from block to block; an edge between two blocks only changes columns that the horizontal filter has finished
            if (!last)
            {
                int x = size == 1 ? HorizontalBytes(data[(row - 3 * step)..], step, w) : 0;
                Horizontal<T>(data[(row - 3 * step + x * size)..], step, w - x);
            }
            for (int x = block; x < w; x += block) Vertical<T>(data[(row + (x - 3) * size)..], step, Math.Min(block, h - y));
            if (last) break;
        }
    }

    /// <summary>Filters count lines along a vertical edge; the span starts three samples before it. It ends at the first line that is not
    /// filtered: C does not advance to the next line then.</summary>
    private void Vertical<T>(Span<byte> s, int step, int count) where T : struct, IPix
    {
        int max = _max, ath = _ath, bth = _bth, gth = _gth, dth = _dth;
        bool strong = _strong;
        int start = 0;
        if (T.Size == 1 && max == 255 && Sse41.IsSupported)
            for (; start <= count - 8 && s.Length >= (start + 7) * step + 8; start += 8)
                if (!Vertical8(s[(start * step)..], step)) return;
        for (int i = start; i < count; i++)
        {
            var r = s.Slice(i * step, 6 * T.Size);
            int b = T.Get(r, 1), c = T.Get(r, 2), d = T.Get(r, 3), e = T.Get(r, 4), delta = d - c;
            if (Math.Abs(delta) >= ath || Math.Abs(c - b) >= bth) return;
            if (strong)
            {
                int g = T.Get(r, 5);
                if (Math.Abs(e - g) >= gth || Math.Abs(d - e) >= dth) return;
                T.Put(r, 0, Math.Clamp(T.Get(r, 0) + delta / 8, 0, max));
                T.Put(r, 1, Math.Clamp(b + delta / 4, 0, max));
                T.Put(r, 4, Math.Clamp(e - delta / 4, 0, max));
                T.Put(r, 5, Math.Clamp(g - delta / 8, 0, max));
            }
            else
            {
                if (Math.Abs(d - e) >= gth) return;
                T.Put(r, 1, Math.Clamp(b + delta / 8, 0, max));
                T.Put(r, 4, Math.Clamp(e - delta / 8, 0, max));
            }
            T.Put(r, 2, Math.Clamp(c + delta / 2, 0, max));
            T.Put(r, 3, Math.Clamp(d - delta / 2, 0, max));
        }
    }

    /// <summary>Eight lines of 8-bit samples; false if one of them ends the edge.</summary>
    private bool Vertical8(Span<byte> s, int step)
    {
        Vector128<byte> t0 = Sse2.UnpackLow(Line(s, 0), Line(s, step)), t1 = Sse2.UnpackLow(Line(s, 2 * step), Line(s, 3 * step));
        Vector128<byte> t2 = Sse2.UnpackLow(Line(s, 4 * step), Line(s, 5 * step)), t3 = Sse2.UnpackLow(Line(s, 6 * step), Line(s, 7 * step));
        Vector128<uint> u0 = Sse2.UnpackLow(t0.AsUInt16(), t1.AsUInt16()).AsUInt32(), u1 = Sse2.UnpackHigh(t0.AsUInt16(), t1.AsUInt16()).AsUInt32();
        Vector128<uint> u2 = Sse2.UnpackLow(t2.AsUInt16(), t3.AsUInt16()).AsUInt32(), u3 = Sse2.UnpackHigh(t2.AsUInt16(), t3.AsUInt16()).AsUInt32();
        Vector128<byte> ab = Sse2.UnpackLow(u0, u2).AsByte(), cd = Sse2.UnpackHigh(u0, u2).AsByte(), eg = Sse2.UnpackLow(u1, u3).AsByte(), rest = Sse2.UnpackHigh(u1, u3).AsByte();
        Vector128<short> a = Vector128.WidenLower(ab).AsInt16(), b = Vector128.WidenUpper(ab).AsInt16(), c = Vector128.WidenLower(cd).AsInt16(), d = Vector128.WidenUpper(cd).AsInt16();
        Vector128<short> e = Vector128.WidenLower(eg).AsInt16(), g = Vector128.WidenUpper(eg).AsInt16(), delta = d - c;
        var on = Vector128.LessThan(Vector128.Abs(delta), Vector128.Create((short)_ath)) & Vector128.LessThan(Vector128.Abs(c - b), Vector128.Create((short)_bth));
        if (_strong) on &= Vector128.LessThan(Vector128.Abs(e - g), Vector128.Create((short)_gth)) & Vector128.LessThan(Vector128.Abs(d - e), Vector128.Create((short)_dth));
        else on &= Vector128.LessThan(Vector128.Abs(d - e), Vector128.Create((short)_gth));
        int lines = BitOperations.TrailingZeroCount(~on.ExtractMostSignificantBits());
        if (lines == 0) return false;
        if (lines < 8) on = Vector128.LessThan(Vector128.Create(0, 1, 2, 3, 4, 5, 6, 7), Vector128.Create((short)lines));
        delta &= on;
        Vector128<short> half = Div(delta, 1), eighth = Div(delta, 3), outer = _strong ? Div(delta, 2) : eighth;
        if (_strong) (a, g) = (a + eighth, g - eighth);
        // packing clips to 0..255
        ab = Sse2.PackUnsignedSaturate(a, b + outer);
        cd = Sse2.PackUnsignedSaturate(c + half, d - half);
        eg = Sse2.PackUnsignedSaturate(e - outer, g);
        var zip = Vector128.Create((byte)0, 8, 1, 9, 2, 10, 3, 11, 4, 12, 5, 13, 6, 14, 7, 15);
        Vector128<ushort> v0 = Vector128.Shuffle(ab, zip).AsUInt16(), v1 = Vector128.Shuffle(cd, zip).AsUInt16(), v2 = Vector128.Shuffle(eg, zip).AsUInt16(), v3 = Vector128.Shuffle(rest, zip).AsUInt16();
        Vector128<uint> w0 = Sse2.UnpackLow(v0, v1).AsUInt32(), w1 = Sse2.UnpackHigh(v0, v1).AsUInt32(), w2 = Sse2.UnpackLow(v2, v3).AsUInt32(), w3 = Sse2.UnpackHigh(v2, v3).AsUInt32();
        Two(s, 0, step, Sse2.UnpackLow(w0, w2));
        Two(s, 2 * step, step, Sse2.UnpackHigh(w0, w2));
        Two(s, 4 * step, step, Sse2.UnpackLow(w1, w3));
        Two(s, 6 * step, step, Sse2.UnpackHigh(w1, w3));
        return lines == 8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Line(ReadOnlySpan<byte> s, int at) => Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(at, 8))).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Two(Span<byte> s, int at, int step, Vector128<uint> v)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(s.Slice(at, 8), v.AsUInt64().ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(s.Slice(at + step, 8), v.AsUInt64().GetElement(1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Div(Vector128<short> v, int log2) => v + Vector128.ShiftRightLogical(v >> 15, 16 - log2) >> log2;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Div(Vector256<int> v, int log2) => v + Vector256.ShiftRightLogical(v >> 31, 32 - log2) >> log2;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Wide(ReadOnlySpan<byte> s, int x) => Vector256.WidenLower(Vector128.Create(s.Slice(x, 16)).ToVector256()).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(Span<byte> d, int x, Vector256<short> on, Vector256<short> v, Vector256<short> old)
    {
        var r = Vector256.ConditionalSelect(on, Vector256.Min(Vector256.Max(v, default), Vector256.Create((short)255)), old).AsUInt16();
        Vector128.Narrow(r.GetLower(), r.GetUpper()).CopyTo(d.Slice(x, 16));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Div(Vector256<short> v, int log2) => v + Vector256.ShiftRightLogical(v >> 15, 16 - log2) >> log2;

    /// <summary>Whole vectors of <see cref="Horizontal{T}"/> for 8-bit samples; the number of columns done.</summary>
    private int HorizontalBytes(Span<byte> s, int step, int count)
    {
        if (_max != 255) return 0;
        Span<byte> r0 = s[..count], r1 = s.Slice(step, count), r2 = s.Slice(2 * step, count), r3 = s.Slice(3 * step, count), r4 = s.Slice(4 * step, count), r5 = _strong ? s.Slice(5 * step, count) : default;
        int x = 0;
        Vector256<short> ath = Vector256.Create((short)_ath), bth = Vector256.Create((short)_bth), gth = Vector256.Create((short)_gth), dth = Vector256.Create((short)_dth);
        for (; x <= count - 16; x += 16)
        {
            Vector256<short> b = Wide(r1, x), c = Wide(r2, x), d = Wide(r3, x), e = Wide(r4, x), delta = d - c;
            var on = Vector256.LessThan(Vector256.Abs(delta), ath) & Vector256.LessThan(Vector256.Abs(c - b), bth);
            Vector256<short> half = Div(delta, 1), outer = _strong ? Div(delta, 2) : Div(delta, 3);
            if (_strong)
            {
                Vector256<short> a = Wide(r0, x), g = Wide(r5, x), eighth = Div(delta, 3);
                on &= Vector256.LessThan(Vector256.Abs(e - g), gth) & Vector256.LessThan(Vector256.Abs(d - e), dth);
                Put(r0, x, on, a + eighth, a);
                Put(r5, x, on, g - eighth, g);
            }
            else on &= Vector256.LessThan(Vector256.Abs(d - e), gth);
            Put(r1, x, on, b + outer, b);
            Put(r2, x, on, c + half, c);
            Put(r3, x, on, d - half, d);
            Put(r4, x, on, e - outer, e);
        }
        return x;
    }

    /// <summary>Filters count columns along a horizontal edge; the span starts three rows above it.</summary>
    private void Horizontal<T>(Span<byte> s, int step, int count) where T : struct, IPix
    {
        int n = count * T.Size, max = _max;
        Span<byte> r0 = s[..n], r1 = s.Slice(step, n), r2 = s.Slice(2 * step, n), r3 = s.Slice(3 * step, n), r4 = s.Slice(4 * step, n), r5 = _strong ? s.Slice(5 * step, n) : default;
        int x = 0;
        Vector256<int> zero = Vector256<int>.Zero, vmax = Vector256.Create(max), ath = Vector256.Create(_ath), bth = Vector256.Create(_bth), gth = Vector256.Create(_gth), dth = Vector256.Create(_dth);
        for (; x <= count - 8; x += 8)
        {
            Vector256<int> b = T.Load8(r1, x), c = T.Load8(r2, x), d = T.Load8(r3, x), e = T.Load8(r4, x), delta = d - c;
            var on = Vector256.LessThan(Vector256.Abs(delta), ath) & Vector256.LessThan(Vector256.Abs(c - b), bth);
            Vector256<int> half = Div(delta, 1), outer = _strong ? Div(delta, 2) : Div(delta, 3);
            if (_strong)
            {
                Vector256<int> a = T.Load8(r0, x), g = T.Load8(r5, x), eighth = Div(delta, 3);
                on &= Vector256.LessThan(Vector256.Abs(e - g), gth) & Vector256.LessThan(Vector256.Abs(d - e), dth);
                T.Store8(r0, x, Pick(on, a + eighth, a, zero, vmax));
                T.Store8(r5, x, Pick(on, g - eighth, g, zero, vmax));
            }
            else on &= Vector256.LessThan(Vector256.Abs(d - e), gth);
            T.Store8(r1, x, Pick(on, b + outer, b, zero, vmax));
            T.Store8(r2, x, Pick(on, c + half, c, zero, vmax));
            T.Store8(r3, x, Pick(on, d - half, d, zero, vmax));
            T.Store8(r4, x, Pick(on, e - outer, e, zero, vmax));
        }
        for (; x < count; x++)
        {
            int b = T.Get(r1, x), c = T.Get(r2, x), d = T.Get(r3, x), e = T.Get(r4, x), delta = d - c;
            if (Math.Abs(delta) >= _ath || Math.Abs(c - b) >= _bth) continue;
            if (_strong)
            {
                int g = T.Get(r5, x);
                if (Math.Abs(e - g) >= _gth || Math.Abs(d - e) >= _dth) continue;
                T.Put(r0, x, Math.Clamp(T.Get(r0, x) + delta / 8, 0, max));
                T.Put(r1, x, Math.Clamp(b + delta / 4, 0, max));
                T.Put(r4, x, Math.Clamp(e - delta / 4, 0, max));
                T.Put(r5, x, Math.Clamp(g - delta / 8, 0, max));
            }
            else
            {
                if (Math.Abs(d - e) >= _gth) continue;
                T.Put(r1, x, Math.Clamp(b + delta / 8, 0, max));
                T.Put(r4, x, Math.Clamp(e - delta / 8, 0, max));
            }
            T.Put(r2, x, Math.Clamp(c + delta / 2, 0, max));
            T.Put(r3, x, Math.Clamp(d - delta / 2, 0, max));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Pick(Vector256<int> on, Vector256<int> v, Vector256<int> old, Vector256<int> zero, Vector256<int> max) =>
        Vector256.ConditionalSelect(on, Vector256.Min(Vector256.Max(v, zero), max), old);

    protected override void OnOptionsChanged() => ConfigureOutput(Out);
}

public sealed class MedianFilter : VideoFilter
{
    private int _radius, _radiusV, _t, _shift, _bins;
    /// <summary>Histograms of the columns: the high bits of the samples, and the low bits for every value of the high bits.</summary>
    private ushort[] _columns = [], _fineColumns = [], _coarse = [], _fine = [];
    private int[] _upTo = [];

    protected internal override void ConfigureOutput(Link o)
    {
        _radius = Options.I("radius");
        _radiusV = Options.I("radiusV");
        if (_radiusV == 0) _radiusV = _radius;
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            if ((Options.I("planes") >> p & 1) == 0) continue;
            if (PlaneW(p) < _radius * 2 + 1) _radius = (PlaneW(p) - 1) / 2;
            if (PlaneH(p) < _radiusV * 2 + 1) _radiusV = (PlaneH(p) - 1) / 2;
        }
        Options.SetValue("radius", _radius);
        Options.SetValue("radiusV", _radiusV);
        _t = (int)((2 * _radius * _radiusV + _radiusV + _radius) * 2f * (float)Options.D("percentile"));
        _shift = (Depth + 1) / 2;
        _bins = 1 << _shift;
        if (In.Width > int.MaxValue / (_bins * _bins)) throw Invalid("The video is too wide");
        _fineColumns = new ushort[_bins * _bins * In.Width];
        _columns = new ushort[_bins * In.Width];
        _coarse = new ushort[_bins];
        _fine = new ushort[_bins * _bins];
        _upTo = new int[_bins];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        for (int p = 0; p < Out.Desc.PlaneCount; p++)
            if ((Options.I("planes") >> p & 1) == 0) CopyPlane(o, p, f, p, PlaneW(p) * (Depth > 8 ? 2 : 1), PlaneH(p));
            else if (Depth <= 8) Plane<U8>(f, o, p);
            else Plane<U16>(f, o, p);
        Graph.Recycle(f);
        Send(0, o);
    }

    private void Count<T>(ReadOnlySpan<byte> s, int w, int n) where T : struct, IPix
    {
        Span<ushort> fine = _fineColumns, coarse = _columns;
        int bins = _bins, mask = bins - 1, shift = _shift;
        for (int x = 0; x < w; x++)
        {
            int v = T.Get(s, x), hi = v >> shift & mask;
            fine[bins * (w * hi + x) + (v & mask)] += (ushort)n;
            coarse[bins * x + hi] += (ushort)n;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(Span<ushort> d, ReadOnlySpan<ushort> s)
    {
        s = s[..d.Length];
        for (int i = 0; i <= d.Length - 16; i += 16) (Vector256.Create((ReadOnlySpan<ushort>)d.Slice(i, 16)) + Vector256.Create(s.Slice(i, 16))).CopyTo(d.Slice(i, 16));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Sub(Span<ushort> d, ReadOnlySpan<ushort> s)
    {
        s = s[..d.Length];
        for (int i = 0; i <= d.Length - 16; i += 16) (Vector256.Create((ReadOnlySpan<ushort>)d.Slice(i, 16)) - Vector256.Create(s.Slice(i, 16))).CopyTo(d.Slice(i, 16));
    }

    private static void MulAdd(Span<ushort> d, ReadOnlySpan<ushort> s, int f)
    {
        var v = Vector256.Create((ushort)f);
        for (int i = 0; i <= d.Length - 16; i += 16) (Vector256.Create((ReadOnlySpan<ushort>)d.Slice(i, 16)) + Vector256.Create(s.Slice(i, 16)) * v).CopyTo(d.Slice(i, 16));
    }

    private void Plane<T>(Frame f, Frame o, int p) where T : struct, IPix
    {
        int w = PlaneW(p), h = PlaneH(p), n = w * T.Size, bins = _bins, shift = _shift, r = _radius, rv = _radiusV, t = _t;
        Span<ushort> coarse = _coarse, allFine = _fine;
        Span<int> upTo = _upTo;
        ReadOnlySpan<ushort> columns = _columns, fineColumns = _fineColumns;
        Array.Clear(_fineColumns);
        Array.Clear(_columns);
        Count<T>(f.Row(p, 0, n), w, rv + 1);
        for (int y = 0; y < rv; y++) Count<T>(f.Row(p, y, n), w, 1);
        for (int y = 0; y < h; y++)
        {
            coarse.Clear();
            allFine.Clear();
            upTo.Clear();
            Count<T>(f.Row(p, Math.Max(0, y - rv - 1), n), w, -1);
            Count<T>(f.Row(p, Math.Min(h - 1, y + rv), n), w, 1);
            MulAdd(coarse, columns, r);
            for (int x = 0; x < r; x++) Add(coarse, columns.Slice(bins * x, bins));
            for (int k = 0; k < bins; k++) MulAdd(allFine.Slice(k * bins, bins), fineColumns.Slice(bins * w * k, bins), 2 * r + 1);
            var d = o.Row(p, y, n);
            for (int x = 0; x < w; x++)
            {
                Add(coarse, columns.Slice(bins * Math.Min(x + r, w - 1), bins));
                int sum = 0, k = 0;
                for (; k < coarse.Length; k++)
                {
                    int c = coarse[k];
                    if (sum + c > t) break;
                    sum += c;
                }
                var fine = allFine.Slice(k * bins, bins);
                int at = upTo[k];
                if (at <= x - r)
                {
                    fine.Clear();
                    for (at = x - r; at < Math.Min(x + r + 1, w); at++) Add(fine, fineColumns.Slice(bins * (w * k + at), bins));
                    if (at < x + r + 1) MulAdd(fine, fineColumns.Slice(bins * (w * k + w - 1), bins), x + r + 1 - w);
                }
                else
                    for (; at < x + r + 1; at++)
                    {
                        Sub(fine, fineColumns.Slice(bins * (w * k + Math.Max(at - 2 * r - 1, 0)), bins));
                        Add(fine, fineColumns.Slice(bins * (w * k + Math.Min(at, w - 1)), bins));
                    }
                upTo[k] = x + r + 1;
                Sub(coarse, columns.Slice(bins * Math.Max(x - r, 0), bins));
                int b = 0;
                for (; b < fine.Length; b++)
                {
                    sum += fine[b];
                    if (sum > t) break;
                }
                T.Put(d, x, bins * k + b);
            }
        }
    }

    protected override void OnOptionsChanged() => ConfigureOutput(Out);
}
