// Port of libavfilter/vf_gradfun.c, vf_dedot.c, vf_bilateral.c and vf_dblur.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterDenoiseMore()
    {
        Add("gradfun", static () => new GradfunFilter());
        Add("dedot", static () => new DedotFilter());
        Add("bilateral", static () => new BilateralFilter());
        Add("dblur", static () => new DirectionalBlurFilter());
        RegisterDenoiseThird();
    }

    private static void RegisterDenoiseThird()
    {
        Add("fftdnoiz", static () => new FftDnoizFilter());
        Add("dctdnoiz", static () => new DctDenoiseFilter());
        Add("bm3d", static () => new Bm3dFilter());
        Add("qp", static () => new QpFilter());
        RegisterDenoiseEnd();
    }

    static partial void RegisterDenoiseEnd();
}

public sealed class GradfunFilter : VideoFilter
{
    private static ReadOnlySpan<ushort> Dither =>
    [
        0x00, 0x60, 0x18, 0x78, 0x06, 0x66, 0x1E, 0x7E, 0x40, 0x20, 0x58, 0x38, 0x46, 0x26, 0x5E, 0x3E, 0x10, 0x70, 0x08, 0x68, 0x16, 0x76, 0x0E, 0x6E, 0x50, 0x30, 0x48, 0x28, 0x56, 0x36, 0x4E, 0x2E,
        0x04, 0x64, 0x1C, 0x7C, 0x02, 0x62, 0x1A, 0x7A, 0x44, 0x24, 0x5C, 0x3C, 0x42, 0x22, 0x5A, 0x3A, 0x14, 0x74, 0x0C, 0x6C, 0x12, 0x72, 0x0A, 0x6A, 0x54, 0x34, 0x4C, 0x2C, 0x52, 0x32, 0x4A, 0x2A,
    ];

    private const int Pad = 32;
    private int _thresh, _radius, _chromaRadius;
    private ushort[] _dc = [], _sums = [], _wide = [];

    protected internal override void ConfigureOutput(Link o)
    {
        _thresh = (int)((1 << 15) / (float)Options.D("strength"));
        _radius = Math.Clamp((Options.I("radius") + 1) & ~1, 4, 32);
        _chromaRadius = Math.Clamp((((_radius >> In.Desc.Log2ChromaW) + (_radius >> In.Desc.Log2ChromaH)) / 2 + 1) & ~1, 4, 32);
        int stride = ((In.Width + 15) & ~15) / 2;
        _dc = new ushort[stride + 2 * Pad];
        _sums = new ushort[stride * (_radius + 1)];
        _wide = new ushort[2 * _dc.Length + 32];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        for (int p = 0; p < Out.Desc.PlaneCount; p++)
        {
            int r = p == 0 ? _radius : _chromaRadius;
            if (Math.Min(PlaneW(p), PlaneH(p)) > 2 * r) Plane(f, p, PlaneW(p), PlaneH(p), r);
        }
        Send(0, f);
    }

    private void BlurLine(int row, int prev, ReadOnlySpan<byte> s0, ReadOnlySpan<byte> s1, int stride, int n)
    {
        var d = _dc.AsSpan(Pad, n);
        var b = _sums.AsSpan(row * stride, n);
        ReadOnlySpan<ushort> a = prev < 0 ? default : _sums.AsSpan(prev * stride, n);
        s0 = s0[..(2 * n)];
        s1 = s1[..(2 * n)];
        int x = 0;
        var low = Vector256.Create((ushort)255);
        for (; x <= n - 16; x += 16)
        {
            var (p, q) = (Vector256.Create(s0.Slice(2 * x, 32)).AsUInt16(), Vector256.Create(s1.Slice(2 * x, 32)).AsUInt16());
            var v = (p & low) + (p >> 8) + (q & low) + (q >> 8);
            if (prev >= 0) v += Vector256.Create(a.Slice(x, 16));
            (v - Vector256.Create((ReadOnlySpan<ushort>)b.Slice(x, 16))).CopyTo(d[x..]);
            v.CopyTo(b[x..]);
        }
        for (; x < n; x++)
        {
            int v = (prev < 0 ? 0 : a[x]) + s0[2 * x] + s0[2 * x + 1] + s1[2 * x] + s1[2 * x + 1];
            d[x] = (ushort)(v - b[x]);
            b[x] = (ushort)v;
        }
    }

    private void Plane(Frame f, int p, int w, int h, int r)
    {
        int stride = ((w + 15) & ~15) / 2, half = w / 2, y;
        uint factor = (1u << 21) / (uint)(r * r);
        _dc.AsSpan().Clear();
        for (y = 0; y < r; y++) BlurLine(y, y - 1, f.Row(p, 2 * y, w), f.Row(p, 2 * y + 1, w), stride, half);
        while (true)
        {
            if (y + 1 < h - r)
            {
                int mod = (y + r) / 2 % r;
                BlurLine(mod, mod != 0 ? mod - 1 : r - 1, f.Row(p, y + r, w), f.Row(p, y + r + 1, w), stride, half);
                var dc = _dc.AsSpan(Pad);
                uint v = 0;
                for (int x = 0; x < r; x++) v += dc[x];
                v = SlideMean(dc[..half], r, v, factor);
                dc[(half - r)..((w + r + 1) / 2 - r)].Fill((ushort)(v * factor >> 16));
                _dc.AsSpan(Pad - r / 2, r / 2).Fill(dc[0]);
                Double(_dc.AsSpan(Pad - r / 2), _wide.AsSpan(0, w + 1 & ~1));
            }
            if (y == r) for (int i = 0; i < r; i++) FilterLine(f.Row(p, i, w), i);
            FilterLine(f.Row(p, y, w), y);
            if (++y >= h) break;
            FilterLine(f.Row(p, y, w), y);
            if (++y >= h) break;
        }
    }

    /// <summary>Replaces d[x - r] by the scaled sum of the r values up to x, for x from r; sum is that of the first r values. Returns the last sum.</summary>
    private static uint SlideMean(Span<ushort> d, int r, uint sum, uint factor)
    {
        int x = 0;
        ReadOnlySpan<ushort> add = d[r..];
        d = d[..add.Length];
        if (Avx2.IsSupported)
        {
            var (carry, f) = (Vector256.Create(sum), Vector256.Create(factor));
            for (; x <= add.Length - 8; x += 8)
            {
                var o = d.Slice(x, 8);
                // prefix sums: inside both halves, then of the lower half into the upper one
                var t = Avx2.ConvertToVector256Int32(Vector128.Create(add.Slice(x, 8))) - Avx2.ConvertToVector256Int32(Vector128.Create((ReadOnlySpan<ushort>)o));
                t += Avx2.ShiftLeftLogical128BitLane(t, 4);
                t += Avx2.ShiftLeftLogical128BitLane(t, 8);
                t += Avx2.Shuffle(Avx2.Permute2x128(t, t, 0x08), 0xFF);
                var s = t.AsUInt32() + carry;
                carry = Avx2.PermuteVar8x32(s, Vector256.Create(7u));
                var m = (s * f >>> 16).AsInt32();
                Sse41.PackUnsignedSaturate(m.GetLower(), m.GetUpper()).CopyTo(o);
            }
            sum = carry.ToScalar();
        }
        for (; x < add.Length; x++)
        {
            sum += (uint)(add[x] - d[x]);
            d[x] = (ushort)(sum * factor >> 16);
        }
        return sum;
    }

    /// <summary>Every value twice; the length of d is even.</summary>
    private static void Double(ReadOnlySpan<ushort> s, Span<ushort> d)
    {
        int x = 0;
        s = s[..(d.Length / 2)];
        if (Avx2.IsSupported)
            for (; x <= s.Length - 16; x += 16)
            {
                var v = Avx2.Permute4x64(Vector256.Create(s.Slice(x, 16)).AsInt64(), 0xD8).AsUInt16();
                var o = d.Slice(2 * x, 32);
                Avx2.UnpackLow(v, v).CopyTo(o);
                Avx2.UnpackHigh(v, v).CopyTo(o[16..]);
            }
        for (; x < s.Length; x++) d[2 * x] = d[2 * x + 1] = s[x];
    }

    private void FilterLine(Span<byte> d, int y)
    {
        ReadOnlySpan<ushort> dc = _wide.AsSpan(0, d.Length + 16), dither = Dither.Slice((y & 7) * 8, 8);
        int x = 0, thresh = _thresh;
        var dv = Vector256.WidenLower(Vector256.Create(Vector128.Create(dither), Vector128<ushort>.Zero)).AsInt32();
        if (Avx2.IsSupported)
        {
            Vector256<short> ds = Vector256.Create(Vector128.Create(dither), Vector128.Create(dither)).AsInt16(), s127 = Vector256.Create((short)127);
            var ts = Vector256.Create((ushort)thresh);
            for (; x <= d.Length - 16; x += 16)
            {
                var pix = Avx2.ConvertToVector256Int16(Vector128.Create((ReadOnlySpan<byte>)d.Slice(x, 16))) << 7;
                var delta = Vector256.Create(dc.Slice(x, 16)).AsInt16() - pix;
                var m = Vector256.Max(s127 - Avx2.MultiplyHigh(Vector256.Abs(delta).AsUInt16(), ts).AsInt16(), Vector256<short>.Zero);
                m *= m;
                pix = (pix + (Avx2.MultiplyHigh(m, delta) << 2 | (m * delta >>> 14)) + ds) >> 7;
                Sse2.PackUnsignedSaturate(pix.GetLower(), pix.GetUpper()).CopyTo(d[x..]);
            }
        }
        Vector256<int> vt = Vector256.Create(thresh), v127 = Vector256.Create(127);
        for (; x <= d.Length - 8; x += 8)
        {
            var pix = U8.Load8(d, x) << 7;
            var delta = Vector256.WidenLower(Vector256.Create(Vector128.Create(dc.Slice(x, 8)), Vector128<ushort>.Zero)).AsInt32() - pix;
            var m = Vector256.Max(v127 - (Vector256.Abs(delta) * vt >> 16), Vector256<int>.Zero);
            pix += (m * m * delta >> 14) + dv;
            U8.Store8(d, x, Vector256.Min(Vector256.Max(pix >> 7, Vector256<int>.Zero), Vector256.Create(255)));
        }
        for (; x < d.Length; x++)
        {
            int pix = d[x] << 7, delta = dc[x] - pix, m = Math.Max(0, 127 - (Math.Abs(delta) * thresh >> 16));
            d[x] = (byte)Math.Clamp((pix + (m * m * delta >> 14) + dither[x & 7]) >> 7, 0, 255);
        }
    }
}

public sealed class DedotFilter : QueueFilter
{
    private readonly Frame?[] _frames = new Frame?[5];
    private int _luma2d, _lumaT, _chromaT1, _chromaT2, _eofFrames = -1;

    protected internal override void Init() => SetInputs(1);

    protected internal override void ConfigureOutput(Link o)
    {
        int max = (1 << Depth) - 1;
        int T(string s) => (int)((float)Options.D(s) * max);
        (_luma2d, _lumaT, _chromaT1, _chromaT2) = (T("lt"), T("tl"), T("tc"), T("ct"));
    }

    protected override bool Wants(int pad) => _eofFrames < 0;

    protected override bool Step()
    {
        if (HasFrame(0))
        {
            var f = Take(0);
            UpdateEnabled(In, f, In.FrameCount);
            for (int i = 2; i < 4; i++) _frames[i] ??= Clone(f);
            _frames[4] = f;
        }
        else
        {
            if (!Ended(0)) return false;
            if (_eofFrames < 0) _eofFrames = (_frames[0] is null ? 0 : 1) + (_frames[1] is null ? 0 : 1);
            if (_eofFrames == 0)
            {
                SendEof(0, _frames[2]?.Pts ?? EndPts(0));
                return false;
            }
            _eofFrames--;
            _frames[4] = Clone(_frames[3]!);
        }
        Frame? o = null;
        if (_frames[0] is not null && _frames[1] is not null)
        {
            o = Clone(_frames[2]!);
            if (Enabled)
            {
                MakeWritable(o);
                int m = Options.I("m");
                for (int p = 0; p < 3; p++)
                    if ((m & (p == 0 ? 1 : 2)) != 0)
                        for (int y = p == 0 ? 1 : 0; y < PlaneH(p) - (p == 0 ? 1 : 0); y++)
                            if (Depth <= 8) Line<U8>(o, p, y);
                            else Line<U16>(o, p, y);
            }
        }
        if (_frames[0] is { } old) Graph.Recycle(old);
        for (int i = 0; i < 4; i++) _frames[i] = _frames[i + 1];
        _frames[4] = null;
        if (o is not null) Send(0, o);
        return true;
    }

    private void Line<T>(Frame o, int p, int y) where T : struct, IPix
    {
        int w = PlaneW(p), n = w * T.Size;
        ReadOnlySpan<byte> p0 = _frames[0]!.Row(p, y, n), p1 = _frames[1]!.Row(p, y, n), s = _frames[2]!.Row(p, y, n), p3 = _frames[3]!.Row(p, y, n), p4 = _frames[4]!.Row(p, y, n);
        var d = o.Row(p, y, n);
        bool luma = p == 0;
        ReadOnlySpan<byte> above = luma ? _frames[2]!.Row(0, y - 1, n) : s, below = luma ? _frames[2]!.Row(0, y + 1, n) : s;
        int x = luma ? 1 : 0, end = luma ? w - 1 : w, t1 = luma ? _lumaT : _chromaT1;
        Vector256<int> v1 = Vector256.Create(t1), v2 = Vector256.Create(luma ? _luma2d : _chromaT2);
        for (; x <= end - 8; x += 8)
        {
            var c = T.Load8(s, x);
            Vector256<int> a = T.Load8(p1, x), b = T.Load8(p3, x);
            var hit = Vector256.LessThanOrEqual(Vector256.Max(Vector256.Max(Vector256.Abs(c - T.Load8(p0, x)), Vector256.Abs(c - T.Load8(p4, x))), Vector256.Abs(a - b)), v1);
            if (hit == Vector256<int>.Zero) continue;
            Vector256<int> d1 = Vector256.Abs(c - a), d3 = Vector256.Abs(c - b);
            if (luma) hit &= Vector256.GreaterThan(Vector256.Max(Vector256.Abs(T.Load8(above, x) + T.Load8(below, x) - c - c), Vector256.Abs(T.Load8(s, x - 1) + T.Load8(s, x + 1) - c - c)), v2);
            else hit &= Vector256.GreaterThan(Vector256.Min(d1, d3), v2);
            var r = (c + Vector256.ConditionalSelect(Vector256.LessThan(d1, d3), a, b) + Vector256<int>.One) >> 1;
            T.Store8(d, x, Vector256.ConditionalSelect(hit, r, c));
        }
        for (; x < end; x++)
        {
            int c = T.Get(s, x), a = T.Get(p1, x), b = T.Get(p3, x), d1 = Math.Abs(c - a), d3 = Math.Abs(c - b);
            if (Math.Abs(c - T.Get(p0, x)) > t1 || Math.Abs(c - T.Get(p4, x)) > t1 || Math.Abs(a - b) > t1) continue;
            if (luma ? Math.Abs(T.Get(above, x) + T.Get(below, x) - 2 * c) <= _luma2d && Math.Abs(T.Get(s, x - 1) + T.Get(s, x + 1) - 2 * c) <= _luma2d : d1 <= _chromaT2 || d3 <= _chromaT2) continue;
            T.Put(d, x, (c + (d1 < d3 ? a : b) + 1) >> 1);
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        foreach (var f in _frames) f?.Dispose();
    }
}

public sealed class BilateralFilter : VideoFilter
{
    private float[] _range = [], _out = [], _temp = [], _factorA = [], _factorB = [], _lineF = [], _lineY = [];
    private float _alpha;

    protected internal override void ConfigureOutput(Link o)
    {
        float inv = 1f / ((float)Options.D("sigmaR") * ((1 << Depth) - 1));
        _alpha = MathF.Exp(-MathF.Sqrt(2f) / (float)Options.D("sigmaS"));
        _range = new float[1 << Depth];
        for (int i = 0; i < _range.Length; i++) _range[i] = _alpha * MathF.Exp(-i * inv);
        int n = In.Width * In.Height;
        (_out, _temp, _factorA, _factorB, _lineF, _lineY) = (new float[n], new float[n], new float[n], new float[n], new float[In.Width], new float[In.Width]);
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

    private static Vector256<float> Alpha<T>(ReadOnlySpan<float> range, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int x) where T : struct, IPix
    {
        var v = Vector256.Abs(T.Load8(a, x) - T.Load8(b, x)).AsUInt64();
        ulong p = v.GetElement(0), q = v.GetElement(1), r = v.GetElement(2), s = v.GetElement(3);
        return Vector256.Create(range[(int)(uint)p], range[(int)(p >> 32)], range[(int)(uint)q], range[(int)(q >> 32)], range[(int)(uint)r], range[(int)(r >> 32)], range[(int)(uint)s], range[(int)(s >> 32)]);
    }

    private void Plane<T>(Frame f, int p) where T : struct, IPix
    {
        int w = PlaneW(p), h = PlaneH(p), n = w * T.Size;
        float inv = 1f - _alpha;
        ReadOnlySpan<float> range = _range;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(p, y, n);
            Span<float> t = _temp.AsSpan(y * w, w), a = _factorA.AsSpan(y * w, w);
            int last = T.Get(s, 0);
            float yp = last, fp = 1;
            t[0] = yp;
            a[0] = 1;
            for (int x = 1; x < t.Length; x++)
            {
                int c = T.Get(s, x);
                float al = range[Math.Abs(c - last)];
                t[x] = yp = inv * c + al * yp;
                a[x] = fp = inv + al * fp;
                last = c;
            }
            t[w - 1] += T.Get(s, w - 1);
            last = T.Get(s, w - 1);
            yp = last;
            a[w - 1] += 1;
            fp = 1;
            for (int x = w - 2; x >= 0; x--)
            {
                int c = T.Get(s, x);
                float al = range[Math.Abs(c - last)];
                yp = inv * c + al * yp;
                t[x] += yp;
                last = c;
                fp = inv + al * fp;
                a[x] += fp;
            }
        }
        _temp.AsSpan(0, w).CopyTo(_out);
        _factorA.AsSpan(0, w).CopyTo(_factorB);
        for (int y = 1; y < h; y++)
        {
            ReadOnlySpan<byte> s0 = f.Row(p, y - 1, n), s1 = f.Row(p, y, n);
            ReadOnlySpan<float> xy = _temp.AsSpan(y * w, w), py = _out.AsSpan((y - 1) * w, w), xf = _factorA.AsSpan(y * w, w), pf = _factorB.AsSpan((y - 1) * w, w);
            Span<float> cy = _out.AsSpan(y * w, w), cf = _factorB.AsSpan(y * w, w);
            int x = 0;
            var vi = Vector256.Create(inv);
            for (; x <= cy.Length - 8; x += 8)
            {
                var al = Alpha<T>(range, s1, s0, x);
                (vi * Vector256.Create(xy.Slice(x, 8)) + al * Vector256.Create(py.Slice(x, 8))).CopyTo(cy[x..]);
                (vi * Vector256.Create(xf.Slice(x, 8)) + al * Vector256.Create(pf.Slice(x, 8))).CopyTo(cf[x..]);
            }
            for (; x < cy.Length; x++)
            {
                float al = range[Math.Abs(T.Get(s1, x) - T.Get(s0, x))];
                cy[x] = inv * xy[x] + al * py[x];
                cf[x] = inv * xf[x] + al * pf[x];
            }
        }
        Span<float> lf = _lineF.AsSpan(0, w), ly = _lineY.AsSpan(0, w);
        int e = (h - 1) * w;
        _factorA.AsSpan(e, w).CopyTo(lf);
        _temp.AsSpan(e, w).CopyTo(ly);
        for (int x = 0; x < w; x++)
        {
            _factorB[e + x] += lf[x];
            _out[e + x] = (_out[e + x] + ly[x]) / _factorB[e + x];
        }
        for (int y = h - 2; y >= 0; y--)
        {
            ReadOnlySpan<byte> s0 = f.Row(p, y + 1, n), s1 = f.Row(p, y, n);
            ReadOnlySpan<float> xy = _temp.AsSpan(y * w, w), xf = _factorA.AsSpan(y * w, w);
            Span<float> o = _out.AsSpan(y * w, w), bf = _factorB.AsSpan(y * w, w);
            int x = 0;
            var vi = Vector256.Create(inv);
            for (; x <= o.Length - 8; x += 8)
            {
                var al = Alpha<T>(range, s1, s0, x);
                var nf = vi * Vector256.Create(xf.Slice(x, 8)) + al * Vector256.Create((ReadOnlySpan<float>)lf.Slice(x, 8));
                var ny = vi * Vector256.Create(xy.Slice(x, 8)) + al * Vector256.Create((ReadOnlySpan<float>)ly.Slice(x, 8));
                nf.CopyTo(lf[x..]);
                ny.CopyTo(ly[x..]);
                ((Vector256.Create((ReadOnlySpan<float>)o.Slice(x, 8)) + ny) / (Vector256.Create((ReadOnlySpan<float>)bf.Slice(x, 8)) + nf)).CopyTo(o[x..]);
            }
            for (; x < o.Length; x++)
            {
                float al = range[Math.Abs(T.Get(s1, x) - T.Get(s0, x))];
                lf[x] = inv * xf[x] + al * lf[x];
                float factor = bf[x] + lf[x];
                ly[x] = inv * xy[x] + al * ly[x];
                o[x] = (o[x] + ly[x]) / factor;
            }
        }
        for (int y = 0; y < h; y++)
        {
            var d = f.Row(p, y, n);
            ReadOnlySpan<float> o = _out.AsSpan(y * w, w);
            int x = 0;
            if (Avx.IsSupported) for (; x <= o.Length - 8; x += 8) T.Store8(d, x, Avx.ConvertToVector256Int32(Vector256.Create(o.Slice(x, 8))));
            for (; x < o.Length; x++) T.Put(d, x, (int)(long)MathF.Round(o[x]));
        }
    }

    protected override void OnOptionsChanged() => ConfigureOutput(Out);
}

public sealed class DirectionalBlurFilter : VideoFilter
{
    private float[] _buf = [];
    private float _b0, _b1, _q, _c, _r3;

    protected internal override void ConfigureOutput(Link o) => _buf = new float[In.Width * In.Height];

    private void SetParams(float angle, float r)
    {
        angle = (float)(angle * Math.PI / 180f);
        float mu = MathF.Cos(angle), nu = MathF.Sin(angle), r1 = mu * r * (mu * r), r2 = nu * r * (nu * r);
        _r3 = mu * nu * r * r;
        float w1 = MathF.Sqrt(0.25f + r1), w2 = MathF.Sqrt(0.25f + r2);
        float a0 = (w1 + 0.5f) * (w2 + 0.5f) - MathF.Abs(_r3), a1 = 0.5f + w2 - a0, a2 = 0.5f + w1 - a0, a3 = a0 - w1 - w2;
        (_b0, _b1, _q, _c) = (1f / a0, -a2 / a0, -a1 / a0, -a3 / a0);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        SetParams((float)Options.D("angle"), (float)Options.D("radius"));
        for (int p = 0; p < Out.Desc.PlaneCount; p++)
        {
            if ((Options.I("planes") >> p & 1) == 0) continue;
            int w = PlaneW(p), h = PlaneH(p), max = Depth == 32 ? 0 : (1 << Depth) - 1;
            for (int y = 0; y < h; y++)
            {
                var b = _buf.AsSpan(y * w, w);
                if (Depth == 8)
                {
                    Floats.Load<U8>(f.Row(p, y, w), 1, b);
                }
                else if (Depth <= 16)
                {
                    Floats.Load<U16>(f.Row(p, y, 2 * w), 1, b);
                }
                else
                {
                    var s = f.Row(p, y, 4 * w);
                    for (int x = 0; x < b.Length; x++) b[x] = Pix.F32(s, x);
                }
            }
            bool down = _r3 > 0;
            Pass(w, w, h - 1, w, !down);
            Pass((h - 2) * w, -w, h - 1, w, down);
            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<float> b = _buf.AsSpan(y * w, w);
                if (Depth == 8)
                {
                    var d = f.Row(p, y, w);
                    int x = Round<U8>(b, d, 255);
                    for (; x < b.Length; x++) d[x] = (byte)Math.Clamp((int)(long)MathF.Round(b[x]), 0, 255);
                }
                else if (Depth <= 16)
                {
                    var d = f.Row(p, y, 2 * w);
                    int x = Round<U16>(b, d, max);
                    for (; x < b.Length; x++) U16.Put(d, x, Math.Clamp((int)(long)MathF.Round(b[x]), 0, max));
                }
                else
                {
                    var d = f.Row(p, y, 4 * w);
                    for (int x = 0; x < b.Length; x++) Pix.F32(d, x, b[x]);
                }
            }
        }
        Send(0, f);
    }

    /// <summary>Rounds whole vectors; the filter has a gain of 1, so all values are far inside the range of int.</summary>
    private static int Round<T>(ReadOnlySpan<float> s, Span<byte> d, int max) where T : struct, IPix
    {
        int x = 0;
        for (; x <= s.Length - 8; x += 8)
            T.Store8(d, x, Vector256.Min(Vector256.Max(Vector256.ConvertToInt32Native(Vector256.Round(Vector256.Create(s.Slice(x, 8)))), default), Vector256.Create(max)));
        return x;
    }

    /// <summary>Filters count rows, each with the one before it, step values away.</summary>
    private void Pass(int at, int step, int count, int w, bool reverse)
    {
        if (w >= 4)
            for (; count >= 4; count -= 4, at += 4 * step)
            {
                Span<float> a = _buf.AsSpan(at, w), b = _buf.AsSpan(at + step, w), c = _buf.AsSpan(at + 2 * step, w), d = _buf.AsSpan(at + 3 * step, w);
                if (reverse) Lines<Backward>(_buf.AsSpan(at - step, w), a, b, c, d);
                else Lines<Forward>(_buf.AsSpan(at - step, w), a, b, c, d);
            }
        for (; count > 0; count--, at += step) Line(_buf.AsSpan(at, w), _buf.AsSpan(at - step, w), reverse);
    }

    private interface IDirection { static abstract int At(int x, int w); }
    private readonly struct Forward : IDirection { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int At(int x, int w) => x; }
    private readonly struct Backward : IDirection { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int At(int x, int w) => w - 1 - x; }

    /// <summary>Four rows together, each one sample behind the one before it: that hides the latency of the recursion.</summary>
    private void Lines<T>(ReadOnlySpan<float> above, Span<float> r0, Span<float> r1, Span<float> r2, Span<float> r3) where T : struct, IDirection
    {
        float b0 = _b0, b1 = _b1, q = _q, c = _c;
        int w = above.Length;
        r0 = r0[..w];
        r1 = r1[..w];
        r2 = r2[..w];
        r3 = r3[..w];
        int first = T.At(0, w);
        float g0 = q * r0[first] + c * r0[first], g1 = q * r1[first] + c * r1[first], g2 = q * r2[first] + c * r2[first], g3 = q * r3[first] + c * r3[first];
        // v is the new value of the row, at the sample the next row does next
        float v0 = 0, v1 = 0, v2 = 0;
        for (int x = 0; x < 3; x++)
        {
            if (x > 1) v2 = Step(ref r2[T.At(x - 2, w)], v1, ref g2, b0, b1, q, c);
            if (x > 0) v1 = Step(ref r1[T.At(x - 1, w)], v0, ref g1, b0, b1, q, c);
            v0 = Step(ref r0[T.At(x, w)], above[T.At(x, w)], ref g0, b0, b1, q, c);
        }
        for (int x = 3; x < w; x++)
        {
            int i = T.At(x, w), i1 = T.At(x - 1, w), i2 = T.At(x - 2, w), i3 = T.At(x - 3, w);
            Step(ref r3[i3], v2, ref g3, b0, b1, q, c);
            v2 = Step(ref r2[i2], v1, ref g2, b0, b1, q, c);
            v1 = Step(ref r1[i1], v0, ref g1, b0, b1, q, c);
            v0 = Step(ref r0[i], above[i], ref g0, b0, b1, q, c);
        }
        for (int x = w; x < w + 3; x++)
        {
            Step(ref r3[T.At(x - 3, w)], v2, ref g3, b0, b1, q, c);
            if (x - 2 < w) v2 = Step(ref r2[T.At(x - 2, w)], v1, ref g2, b0, b1, q, c);
            if (x - 1 < w) v1 = Step(ref r1[T.At(x - 1, w)], v0, ref g1, b0, b1, q, c);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Step(ref float a, float b, ref float g, float b0, float b1, float q, float c)
    {
        float v = b0 * a + b1 * b + g;
        a = v;
        g = q * v + c * b;
        return v;
    }

    private void Line(Span<float> a, ReadOnlySpan<float> b, bool reverse)
    {
        float b0 = _b0, b1 = _b1, q = _q, c = _c;
        b = b[..a.Length];
        if (!reverse)
        {
            float g = q * a[0] + c * a[0];
            for (int x = 0; x < a.Length; x++)
            {
                float v = a[x] = b0 * a[x] + b1 * b[x] + g;
                g = q * v + c * b[x];
            }
        }
        else
        {
            float g = q * a[^1] + c * a[^1];
            for (int x = a.Length - 1; (uint)x < (uint)a.Length; x--)
            {
                float v = a[x] = b0 * a[x] + b1 * b[x] + g;
                g = q * v + c * b[x];
            }
        }
    }
}
