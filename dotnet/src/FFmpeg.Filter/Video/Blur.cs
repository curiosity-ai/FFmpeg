// Port of libavfilter/vf_boxblur.c, boxblur.c, vf_unsharp.c (GPL-2.0-or-later) and vf_gblur.c, vf_gblur_init.h, x86/vf_gblur.asm (MIT / LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Util;
using static FFmpeg.Util.PixelFormat;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    private static void RegisterBlur()
    {
        Add("boxblur", "luma_radius|lr=2 luma_power|lp=2 chroma_radius|cr chroma_power|cp=-1 alpha_radius|ar alpha_power|ap=-1", static () => new BoxBlurFilter());
        Add("gblur", static () => new GBlurFilter());
        Add("unsharp", "luma_msize_x|lx=5 luma_msize_y|ly=5 luma_amount|la=1 chroma_msize_x|cx=5 chroma_msize_y|cy=5 chroma_amount|ca=0 alpha_msize_x|ax=5 alpha_msize_y|ay=5 alpha_amount|aa=0", static () => new UnsharpFilter());
    }
}

public sealed class BoxBlurFilter : Filter
{
    private static readonly string[] s_vars = ["w", "h", "cw", "ch", "hsub", "vsub"];
    private readonly int[] _radius = new int[4], _power = new int[4];
    private int[] _sum = [];
    private byte[] _a = [], _b = [];

    protected override bool GenericTimeline => true;
    protected internal override void QueryFormats() => SetFormats(FormatLists.Where(static d =>
        !d.Has(PixFmtFlags.Bitstream) && !d.Has(PixFmtFlags.Palette) && d.Comp[0].Depth <= 16 && (d.Has(PixFmtFlags.Planar) || d.NbComponents == 1) && (!d.Has(PixFmtFlags.BigEndian) || d.Comp[0].Depth == 8)));

    protected internal override void ConfigureInput(Link l)
    {
        var d = l.Desc;
        int w = l.Width, h = l.Height, cw = w >> d.Log2ChromaW, ch = h >> d.Log2ChromaH, power = Options.Int("luma_power", 0);
        double[] v = [w, h, cw, ch, 1 << d.Log2ChromaW, 1 << d.Log2ChromaH];
        string luma = Options.Str("luma_radius");
        int Radius(string? e, int limit)
        {
            int r = CMath.ToInt(Expr.Evaluate(e ?? luma, s_vars, v));
            return r >= 0 && 2L * r < limit ? r : throw FFmpegException.InvalidArgument($"{Name}: invalid radius value {r}, must be >= 0 and < {limit / 2}");
        }
        int Power(string o) => Options.Int(o, -1) is var p && p < 0 ? power : p;
        _radius[0] = Radius(luma, Math.Min(w, h));
        _radius[1] = _radius[2] = Radius(Options.Get("chroma_radius"), Math.Min(cw, ch));
        _radius[3] = Radius(Options.Get("alpha_radius"), Math.Min(w, h));
        _power[0] = power;
        _power[1] = _power[2] = Power("chroma_power");
        _power[3] = Power("alpha_power");
        (_a, _b, _sum) = (new byte[2 * w], new byte[2 * w], new int[2 * w]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var d = In.Desc;
        int size = d.Comp[0].Depth > 8 ? 2 : 1;
        Frame o = NewVideo(Out), t = NewVideo(Out);
        o.CopyProps(f);
        for (int p = 0; p < f.PlaneCount; p++)
        {
            bool chroma = p is 1 or 2;
            int w = chroma ? MathUtil.CeilRShift(f.Width, d.Log2ChromaW) : f.Width, h = chroma ? MathUtil.CeilRShift(f.Height, d.Log2ChromaH) : f.Height;
            int radius = _radius[p], power = radius == 0 ? 0 : _power[p];
            // every vertical pass goes from one buffer to the other and the last one has to end in o
            var (cur, other) = (power & 1) != 0 ? (t, o) : (o, t);
            for (int y = 0; y < h; y++) Horizontal(f.Row(p, y, w * size), cur.Row(p, y, w * size), radius, power, size);
            for (int i = 0; i < power; i++)
            {
                if (size == 1) Vertical8(cur, other, p, w, h, radius);
                else Vertical16(cur, other, p, w, h, radius);
                (cur, other) = (other, cur);
            }
            // The C code treats the interleaved chroma of nv12 like planar chroma and leaves the right half of its output undefined; it stays unfiltered here.
            if (p == 1 && d.Comp[1].Step > size)
                for (int y = 0; y < h; y++) f.Row(1, y, 2 * w * size)[(w * size)..].CopyTo(o.Row(1, y, 2 * w * size)[(w * size)..]);
        }
        Graph.Recycle(t);
        Graph.Recycle(f);
        Send(0, o);
    }

    private void Horizontal(ReadOnlySpan<byte> src, Span<byte> dst, int radius, int power, int size)
    {
        if (power == 0) { src.CopyTo(dst); return; }
        Span<byte> a = _a.AsSpan(0, src.Length), b = _b.AsSpan(0, src.Length);
        for (; power > 1; power--)
        {
            Blur(src, a, radius, size);
            src = a;
            var c = a;
            a = b;
            b = c;
        }
        Blur(src, dst, radius, size);
    }

    private static void Blur(ReadOnlySpan<byte> src, Span<byte> dst, int radius, int size)
    {
        if (size == 1) Blur8(src, dst, radius);
        else Blur16(src, dst, radius);
    }

    private static void Blur8(ReadOnlySpan<byte> src, Span<byte> dst, int radius)
    {
        int length = radius * 2 + 1, inv = ((1 << 16) + length / 2) / length, len = src.Length, sum = src[radius], x;
        for (x = 0; x < radius; x++) sum += src[x] << 1;
        sum = sum * inv + (1 << 15);
        for (x = 0; x <= radius; x++)
        {
            sum += (src[radius + x] - src[radius - x]) * inv;
            dst[x] = (byte)(sum >> 16);
        }
        int n = len - radius - x;
        ReadOnlySpan<byte> add = src.Slice(radius + x, n), sub = src[..n];
        var o = dst.Slice(x, n);
        for (int i = 0; i < o.Length && i < add.Length && i < sub.Length; i++)
        {
            sum += (add[i] - sub[i]) * inv;
            o[i] = (byte)(sum >> 16);
        }
        for (x += n; x < len; x++)
        {
            sum += (src[2 * len - radius - x - 1] - src[x - radius - 1]) * inv;
            dst[x] = (byte)(sum >> 16);
        }
    }

    private static int U16(ReadOnlySpan<byte> s, int i) => BinaryPrimitives.ReadUInt16LittleEndian(s[(2 * i)..]);
    private static void W16(Span<byte> s, int i, int v) => BinaryPrimitives.WriteUInt16LittleEndian(s[(2 * i)..], (ushort)v);

    private static void Blur16(ReadOnlySpan<byte> src, Span<byte> dst, int radius)
    {
        int length = radius * 2 + 1, inv = ((1 << 16) + length / 2) / length, len = src.Length / 2, sum = U16(src, radius), x;
        for (x = 0; x < radius; x++) sum += U16(src, x) << 1;
        sum = sum * inv + (1 << 15);
        for (x = 0; x <= radius; x++)
        {
            sum += (U16(src, radius + x) - U16(src, radius - x)) * inv;
            W16(dst, x, sum >> 16);
        }
        for (; x < len - radius; x++)
        {
            sum += (U16(src, radius + x) - U16(src, x - radius - 1)) * inv;
            W16(dst, x, sum >> 16);
        }
        for (; x < len; x++)
        {
            sum += (U16(src, 2 * len - radius - x - 1) - U16(src, x - radius - 1)) * inv;
            W16(dst, x, sum >> 16);
        }
    }

    /// <summary>The rows added to and removed from the running sums for output row y.</summary>
    private static (int Add, int Sub) Rows(int y, int h, int radius) =>
        y <= radius ? (radius + y, radius - y) : y < h - radius ? (radius + y, y - radius - 1) : (2 * h - radius - y - 1, y - radius - 1);

    private void Vertical8(Frame src, Frame dst, int p, int w, int h, int radius)
    {
        int length = radius * 2 + 1, inv = ((1 << 16) + length / 2) / length;
        var sum = _sum.AsSpan(0, w);
        var r = src.Row(p, radius, w);
        for (int x = 0; x < w; x++) sum[x] = r[x];
        for (int y = 0; y < radius; y++)
        {
            r = src.Row(p, y, w);
            for (int x = 0; x < w; x++) sum[x] += r[x] << 1;
        }
        for (int x = 0; x < w; x++) sum[x] = sum[x] * inv + (1 << 15);
        var vi = Vector256.Create(inv);
        for (int y = 0; y < h; y++)
        {
            var (ia, ib) = Rows(y, h, radius);
            ReadOnlySpan<byte> a = src.Row(p, ia, w), b = src.Row(p, ib, w);
            var d = dst.Row(p, y, w);
            int x = 0;
            if (Avx2.IsSupported)
                for (; x <= w - 16; x += 16)
                {
                    var t = Avx2.ConvertToVector256Int16(Vector128.Create(a.Slice(x, 16))) - Avx2.ConvertToVector256Int16(Vector128.Create(b.Slice(x, 16)));
                    var (lo, hi) = Vector256.Widen(t);
                    var s0 = Vector256.Create(sum.Slice(x, 8)) + lo * vi;
                    var s1 = Vector256.Create(sum.Slice(x + 8, 8)) + hi * vi;
                    s0.CopyTo(sum[x..]);
                    s1.CopyTo(sum[(x + 8)..]);
                    var n = Vector256.Narrow(s0 >>> 16, s1 >>> 16) & Vector256.Create((short)255);
                    Vector128.Narrow(n.GetLower().AsUInt16(), n.GetUpper().AsUInt16()).CopyTo(d[x..]);
                }
            for (; x < w; x++)
            {
                sum[x] += (a[x] - b[x]) * inv;
                d[x] = (byte)(sum[x] >> 16);
            }
        }
    }

    private void Vertical16(Frame src, Frame dst, int p, int w, int h, int radius)
    {
        int length = radius * 2 + 1, inv = ((1 << 16) + length / 2) / length;
        var sum = _sum.AsSpan(0, w);
        var r = src.Row(p, radius, w * 2);
        for (int x = 0; x < w; x++) sum[x] = U16(r, x);
        for (int y = 0; y < radius; y++)
        {
            r = src.Row(p, y, w * 2);
            for (int x = 0; x < w; x++) sum[x] += U16(r, x) << 1;
        }
        for (int x = 0; x < w; x++) sum[x] = sum[x] * inv + (1 << 15);
        var vi = Vector256.Create(inv);
        for (int y = 0; y < h; y++)
        {
            var (ia, ib) = Rows(y, h, radius);
            ReadOnlySpan<byte> a = src.Row(p, ia, w * 2), b = src.Row(p, ib, w * 2);
            var d = dst.Row(p, y, w * 2);
            int x = 0;
            if (Vector256.IsHardwareAccelerated)
                for (; x <= w - 16; x += 16)
                {
                    var (a0, a1) = Vector256.Widen(Vector256.Create(a.Slice(2 * x, 32)).AsUInt16());
                    var (b0, b1) = Vector256.Widen(Vector256.Create(b.Slice(2 * x, 32)).AsUInt16());
                    var s0 = Vector256.Create(sum.Slice(x, 8)) + (a0 - b0).AsInt32() * vi;
                    var s1 = Vector256.Create(sum.Slice(x + 8, 8)) + (a1 - b1).AsInt32() * vi;
                    s0.CopyTo(sum[x..]);
                    s1.CopyTo(sum[(x + 8)..]);
                    Vector256.Narrow(s0 >>> 16, s1 >>> 16).AsByte().CopyTo(d[(2 * x)..]);
                }
            for (; x < w; x++)
            {
                sum[x] += (U16(a, x) - U16(b, x)) * inv;
                W16(d, x, sum[x] >> 16);
            }
        }
    }
}

/// <summary>Recursive Gaussian approximation. Every step uses fused multiply-add like the AVX2 code of the reference.</summary>
public sealed class GBlurFilter : Filter
{
    private float[] _buffer = [], _local = [];
    private float _sigma, _sigmaV;
    private int _steps, _planes;

    protected override bool GenericTimeline => true;
    protected override bool NeedsWritable => true;
    protected internal override void QueryFormats() => SetFormats(FormatLists.Of(Yuva444p, Yuv444p, Yuv440p, Yuvj444p, Yuvj440p, Yuva422p, Yuv422p, Yuva420p, Yuv420p, Yuvj422p, Yuvj420p,
        Yuvj411p, Yuv411p, Yuv410p, Yuv420p9le, Yuv422p9le, Yuv444p9le, Yuv420p10le, Yuv422p10le, Yuv444p10le, Yuv420p12le, Yuv422p12le, Yuv444p12le, Yuv440p12le,
        Yuv420p14le, Yuv422p14le, Yuv444p14le, Yuv420p16le, Yuv422p16le, Yuv444p16le, Yuva420p9le, Yuva422p9le, Yuva444p9le, Yuva420p10le, Yuva422p10le, Yuva444p10le,
        Yuva422p12le, Yuva444p12le, Yuva420p16le, Yuva422p16le, Yuva444p16le, Gbrp, Gbrp9le, Gbrp10le, Gbrp12le, Gbrp14le, Gbrp16le, Gbrap, Gbrap10le, Gbrap12le, Gbrap16le,
        Gray, Gray9le, Gray10le, Gray12le, Gray14le, Gray16le, Gbrpf32le, Gbrapf32le, Grayf32le));

    protected internal override void Init()
    {
        _sigma = (float)Options.Double("sigma", 0, 1024);
        _sigmaV = (float)Options.Double("sigmaV", -1, 1024);
        _steps = Options.Int("steps", 1, 6);
        _planes = Options.Int("planes", 0, 15);
        if (_sigmaV < 0) Options.SetValue("sigmaV", _sigmaV = _sigma);
    }

    protected internal override void ConfigureInput(Link l)
    {
        _buffer = new float[(l.Width + 7) * (l.Height + 7)];
        _local = new float[(l.Width + 8) * 8];
    }

    private static (float Post, float Boundary, float Nu) Params(float sigma, int steps)
    {
        double lambda = sigma * sigma / (2.0 * steps), dnu = (1.0 + 2.0 * lambda - Math.Sqrt(1.0 + 4.0 * lambda)) / (2.0 * lambda);
        float post = (float)Math.Pow(dnu / lambda, steps), boundary = (float)(1.0 / (1.0 - dnu)), nu = (float)dnu;
        return (float.IsNormal(post) ? post : 1, float.IsNormal(boundary) ? boundary : 1, float.IsNormal(nu) ? nu : 0);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var (post, bound, nu) = Params(_sigma, _steps);
        var (postV, boundV, nuV) = Params(_sigmaV, _steps);
        var d = In.Desc;
        int depth = d.Comp[0].Depth, size = depth > 16 ? 4 : depth > 8 ? 2 : 1;
        for (int p = 0; p < f.PlaneCount; p++)
        {
            if ((_planes >> p & 1) == 0) continue;
            bool chroma = p is 1 or 2;
            int w = chroma ? MathUtil.CeilRShift(f.Width, d.Log2ChromaW) : f.Width, h = chroma ? MathUtil.CeilRShift(f.Height, d.Log2ChromaH) : f.Height, stride = (w + 7) & ~7;
            var buf = _buffer.AsSpan(0, stride * h);
            for (int y = 0; y < h; y++)
                if (size == 4) LoadFloat(f.Row(p, y, 4 * w), buf.Slice(y * stride, stride));
                else Load(f.Row(p, y, size * w), buf.Slice(y * stride, stride), size == 2);
            int done = 0;
            if (Vector256.IsHardwareAccelerated) for (; done <= h - 8; done += 8) Horizontal8(buf.Slice(done * stride, 8 * stride), w, stride, nu, bound);
            for (; done < h; done++) Horizontal(buf.Slice(done * stride, w), nu, bound);
            Vertical(buf, stride, h, nuV, boundV);
            float scale = post * postV, max = (1 << depth) - 1;
            for (int y = 0; y < h; y++)
                if (size == 4) StoreFloat(buf.Slice(y * stride, stride), f.Row(p, y, 4 * w), scale);
                else Store(buf.Slice(y * stride, stride), f.Row(p, y, size * w), size == 2, scale, max);
        }
        Send(0, f);
    }

    private static void LoadFloat(ReadOnlySpan<byte> s, Span<float> d)
    {
        int x = 0, n = s.Length / 4;
        for (; x <= n - 8; x += 8) Vector256.Create(s.Slice(4 * x, 32)).AsSingle().CopyTo(d[x..]);
        for (; x < n; x++) d[x] = BinaryPrimitives.ReadSingleLittleEndian(s[(4 * x)..]);
        d[n..].Clear();
    }

    /// <summary>Scales and limits to the finite range; NaN becomes the lower limit like with maxps in C.</summary>
    private static void StoreFloat(ReadOnlySpan<float> s, Span<byte> d, float scale)
    {
        int x = 0, n = d.Length / 4;
        var (vs, min, max) = (Vector256.Create(scale), Vector256.Create(float.MinValue), Vector256.Create(float.MaxValue));
        for (; x <= n - 8; x += 8) Vector256.MinNative(Vector256.MaxNative(Vector256.Create(s.Slice(x, 8)) * vs, min), max).AsByte().CopyTo(d[(4 * x)..]);
        for (; x < n; x++)
        {
            float v = s[x] * scale;
            v = v > float.MinValue ? v : float.MinValue;
            BinaryPrimitives.WriteSingleLittleEndian(d[(4 * x)..], v < float.MaxValue ? v : float.MaxValue);
        }
    }

    private static void Load(ReadOnlySpan<byte> s, Span<float> d, bool wide)
    {
        int x = 0;
        if (wide)
        {
            if (Vector256.IsHardwareAccelerated)
                for (; 2 * x <= s.Length - 16; x += 8) Vector256.ConvertToSingle(Vector256.WidenLower(Vector128.Create(s.Slice(2 * x, 16)).ToVector256().AsUInt16()).AsInt32()).CopyTo(d[x..]);
            for (; 2 * x < s.Length; x++) d[x] = BinaryPrimitives.ReadUInt16LittleEndian(s[(2 * x)..]);
        }
        else
        {
            if (Vector256.IsHardwareAccelerated)
                for (; x <= s.Length - 16; x += 16)
                {
                    var (a, b) = Vector256.Widen(Vector256.WidenLower(Vector128.Create(s.Slice(x, 16)).ToVector256()));
                    Vector256.ConvertToSingle(a.AsInt32()).CopyTo(d[x..]);
                    Vector256.ConvertToSingle(b.AsInt32()).CopyTo(d[(x + 8)..]);
                }
            for (; x < s.Length; x++) d[x] = s[x];
        }
        d[x..].Clear();
    }

    private static Vector256<int> Scale(ReadOnlySpan<float> s, Vector256<float> scale, Vector256<float> max) =>
        Vector256.ConvertToInt32(Vector256.Round(Vector256.Min(Vector256.Max(Vector256.Create(s[..8]) * scale, Vector256<float>.Zero), max)));

    private static void Store(ReadOnlySpan<float> s, Span<byte> d, bool wide, float scale, float max)
    {
        int x = 0, n = wide ? d.Length / 2 : d.Length;
        if (Vector256.IsHardwareAccelerated)
        {
            var (vs, vm) = (Vector256.Create(scale), Vector256.Create(max));
            for (; x <= n - 16; x += 16)
            {
                var v = Vector256.Narrow(Scale(s[x..], vs, vm).AsUInt32(), Scale(s[(x + 8)..], vs, vm).AsUInt32());
                if (wide) v.AsByte().CopyTo(d[(2 * x)..]);
                else Vector128.Narrow(v.GetLower(), v.GetUpper()).CopyTo(d[x..]);
            }
        }
        for (; x < n; x++)
        {
            int v = (int)MathF.Round(Math.Clamp(s[x] * scale, 0, max));
            if (wide) BinaryPrimitives.WriteUInt16LittleEndian(d[(2 * x)..], (ushort)v);
            else d[x] = (byte)v;
        }
    }

    private void Horizontal(Span<float> r, float nu, float bound)
    {
        for (int step = 0; step < _steps; step++)
        {
            float p = r[0] *= bound;
            for (int x = 1; x < r.Length; x++) r[x] = p = MathF.FusedMultiplyAdd(p, nu, r[x]);
            r[^1] = p *= bound;
            for (int x = r.Length - 2; x >= 0; x--) r[x] = p = MathF.FusedMultiplyAdd(p, nu, r[x]);
        }
    }

    /// <summary>Eight rows at once through a transposed copy.</summary>
    private void Horizontal8(Span<float> rows, int w, int stride, float nu, float bound)
    {
        var t = _local.AsSpan(0, 8 * stride);
        for (int x = 0; x < stride; x += 8) Transpose(rows[x..], stride, t[(8 * x)..], 8);
        var (vn, vb) = (Vector256.Create(nu), Vector256.Create(bound));
        t = t[..(8 * w)];
        for (int step = 0; step < _steps; step++)
        {
            var p = Vector256.Create(t[..8]) * vb;
            p.CopyTo(t);
            for (int x = 8; x <= t.Length - 8; x += 8)
            {
                var q = t.Slice(x, 8);
                p = Vector256.FusedMultiplyAdd(p, vn, Vector256.Create(q));
                p.CopyTo(q);
            }
            p *= vb;
            p.CopyTo(t[^8..]);
            for (int x = t.Length - 16; x >= 0; x -= 8)
            {
                var q = t.Slice(x, 8);
                p = Vector256.FusedMultiplyAdd(p, vn, Vector256.Create(q));
                p.CopyTo(q);
            }
        }
        t = _local.AsSpan(0, 8 * stride);
        for (int x = 0; x < stride; x += 8) Transpose(t[(8 * x)..], 8, rows[x..], stride);
    }

    private static void Transpose(ReadOnlySpan<float> s, int ss, Span<float> d, int ds)
    {
        var (a, b, c, e) = (Vector256.Create(s.Slice(0, 8)), Vector256.Create(s.Slice(ss, 8)), Vector256.Create(s.Slice(2 * ss, 8)), Vector256.Create(s.Slice(3 * ss, 8)));
        var (f, g, h, i) = (Vector256.Create(s.Slice(4 * ss, 8)), Vector256.Create(s.Slice(5 * ss, 8)), Vector256.Create(s.Slice(6 * ss, 8)), Vector256.Create(s.Slice(7 * ss, 8)));
        if (Avx.IsSupported)
        {
            var (ab0, ab1, ce0, ce1) = (Avx.UnpackLow(a, b), Avx.UnpackHigh(a, b), Avx.UnpackLow(c, e), Avx.UnpackHigh(c, e));
            var (fg0, fg1, hi0, hi1) = (Avx.UnpackLow(f, g), Avx.UnpackHigh(f, g), Avx.UnpackLow(h, i), Avx.UnpackHigh(h, i));
            var (q0, q1, q2, q3) = (Avx.Shuffle(ab0, ce0, 0x44), Avx.Shuffle(ab0, ce0, 0xEE), Avx.Shuffle(ab1, ce1, 0x44), Avx.Shuffle(ab1, ce1, 0xEE));
            var (r0, r1, r2, r3) = (Avx.Shuffle(fg0, hi0, 0x44), Avx.Shuffle(fg0, hi0, 0xEE), Avx.Shuffle(fg1, hi1, 0x44), Avx.Shuffle(fg1, hi1, 0xEE));
            Avx.Permute2x128(q0, r0, 0x20).CopyTo(d.Slice(0, 8));
            Avx.Permute2x128(q1, r1, 0x20).CopyTo(d.Slice(ds, 8));
            Avx.Permute2x128(q2, r2, 0x20).CopyTo(d.Slice(2 * ds, 8));
            Avx.Permute2x128(q3, r3, 0x20).CopyTo(d.Slice(3 * ds, 8));
            Avx.Permute2x128(q0, r0, 0x31).CopyTo(d.Slice(4 * ds, 8));
            Avx.Permute2x128(q1, r1, 0x31).CopyTo(d.Slice(5 * ds, 8));
            Avx.Permute2x128(q2, r2, 0x31).CopyTo(d.Slice(6 * ds, 8));
            Avx.Permute2x128(q3, r3, 0x31).CopyTo(d.Slice(7 * ds, 8));
            return;
        }
        for (int y = 0; y < 8; y++) for (int x = 0; x < 8; x++) d[x * ds + y] = s[y * ss + x];
    }

    private void Vertical(Span<float> b, int stride, int h, float nu, float bound)
    {
        for (int step = 0; step < _steps; step++)
        {
            Multiply(b[..stride], bound);
            for (int y = 1; y < h; y++) Accumulate(b.Slice((y - 1) * stride, stride), b.Slice(y * stride, stride), nu);
            Multiply(b.Slice((h - 1) * stride, stride), bound);
            for (int y = h - 2; y >= 0; y--) Accumulate(b.Slice((y + 1) * stride, stride), b.Slice(y * stride, stride), nu);
        }
    }

    private static void Multiply(Span<float> r, float k)
    {
        for (int x = 0; x < r.Length; x++) r[x] *= k;
    }

    private static void Accumulate(ReadOnlySpan<float> p, Span<float> r, float nu)
    {
        int x = 0;
        var vn = Vector256.Create(nu);
        if (Vector256.IsHardwareAccelerated)
            for (; x <= r.Length - 8; x += 8) Vector256.FusedMultiplyAdd(Vector256.Create(p.Slice(x, 8)), vn, Vector256.Create(r.Slice(x, 8))).CopyTo(r[x..]);
        for (; x < r.Length; x++) r[x] = MathF.FusedMultiplyAdd(p[x], nu, r[x]);
    }

    /// <summary>A negative sigmaV follows sigma only when the filter starts.</summary>
    protected override void OnOptionsChanged() =>
        (_sigma, _sigmaV, _steps, _planes) = (Options.F("sigma"), Options.F("sigmaV"), Options.I("steps"), Options.I("planes"));
}

public sealed class UnsharpFilter : Filter
{
    private readonly (int X, int Y, int Amount)[] _p = new (int, int, int)[3];
    private uint[] _row = [], _state = [];

    protected override bool GenericTimeline => true;
    protected internal override void QueryFormats() => SetFormats(FormatLists.Of(Yuva420p, Yuva422p, Yuva444p, Yuva444p9le, Yuva444p10le, Yuva444p12le, Yuva444p16le, Yuva422p9le, Yuva422p10le, Yuva422p12le, Yuva422p16le,
        Yuva420p9le, Yuva420p10le, Yuva420p16le, Yuv420p, Yuv422p, Yuv444p, Yuv410p, Yuv411p, Yuv440p, Yuvj420p, Yuvj422p, Yuv420p9le, Yuv422p9le, Yuv444p9le,
        Yuv420p10le, Yuv422p10le, Yuv444p10le, Yuv440p10le, Yuv420p12le, Yuv422p12le, Yuv444p12le, Yuv440p12le, Yuv420p16le, Yuv422p16le, Yuv444p16le, Yuvj444p, Yuvj440p));

    protected internal override void Init()
    {
        ReadOnlySpan<string> names = ["luma", "chroma", "alpha"];
        for (int i = 0; i < 3; i++)
        {
            int x = Options.Int(names[i] + "_msize_x", 3, 23), y = Options.Int(names[i] + "_msize_y", 3, 23);
            _p[i] = (x / 2, y / 2, (int)((float)Options.Double(names[i] + "_amount", -2, 5) * 65536.0));
            if ((x / 2 + y / 2) * 2 > 25) throw FFmpegException.InvalidArgument($"{Name}: {names[i]} matrix size is too large");
            if ((x & y & 1) == 0) throw FFmpegException.InvalidArgument($"{Name}: invalid even size for {names[i]} matrix size {x}x{y}");
        }
    }

    protected internal override void ConfigureInput(Link l)
    {
        _row = new uint[l.Width + 32];
        _state = new uint[l.Width * 2 * _p.Max(static p => p.Y)];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var d = In.Desc;
        var o = NewVideo(Out);
        o.CopyProps(f);
        for (int i = 0; i < d.Comp.Length; i++)
        {
            bool chroma = i is 1 or 2;
            int w = chroma ? MathUtil.CeilRShift(f.Width, d.Log2ChromaW) : f.Width, h = chroma ? MathUtil.CeilRShift(f.Height, d.Log2ChromaH) : f.Height;
            Plane(f, o, i, w, h, d.Comp[0].Depth, _p[(i + 1) / 2]);
        }
        Graph.Recycle(f);
        Send(0, o);
    }

    private void Plane(Frame f, Frame o, int plane, int w, int h, int depth, (int X, int Y, int Amount) p)
    {
        int bytes = depth > 8 ? 2 * w : w, shift = (p.X + p.Y) * 2;
        if (p.Amount == 0)
        {
            for (int y = 0; y < h; y++) f.Row(plane, y, bytes).CopyTo(o.Row(plane, y, bytes));
            return;
        }
        // the finite state machines of the C code compute a binomial filter: [1 1] applied 2 * steps times in each direction
        var state = _state.AsSpan(0, w * 2 * p.Y);
        state.Clear();
        var row = _row.AsSpan(0, w + 2 * p.X);
        for (int y = -p.Y; y < h + p.Y; y++)
        {
            Horizontal(f.Row(plane, Math.Clamp(y, 0, h - 1), bytes), row, w, p.X, depth > 8);
            for (int z = 0; z < 2 * p.Y; z++) Stage(row[..w], state.Slice(z * w, w));
            if (y < p.Y) continue;
            if (depth > 8) Apply16(f.Row(plane, y - p.Y, bytes), o.Row(plane, y - p.Y, bytes), row, shift, p.Amount, depth);
            else Apply8(f.Row(plane, y - p.Y, bytes), o.Row(plane, y - p.Y, bytes), row, shift, p.Amount);
        }
    }

    private static void Horizontal(ReadOnlySpan<byte> s, Span<uint> r, int w, int steps, bool wide)
    {
        var m = r.Slice(steps, w);
        int x = 0;
        if (wide)
        {
            if (Vector256.IsHardwareAccelerated) for (; x <= w - 8; x += 8) Vector256.WidenLower(Vector128.Create(s.Slice(2 * x, 16)).ToVector256().AsUInt16()).CopyTo(m[x..]);
            for (; x < w; x++) m[x] = BinaryPrimitives.ReadUInt16LittleEndian(s[(2 * x)..]);
        }
        else
        {
            if (Vector256.IsHardwareAccelerated)
                for (; x <= w - 16; x += 16)
                {
                    var (a, b) = Vector256.Widen(Vector256.WidenLower(Vector128.Create(s.Slice(x, 16)).ToVector256()));
                    a.CopyTo(m[x..]);
                    b.CopyTo(m[(x + 8)..]);
                }
            for (; x < w; x++) m[x] = s[x];
        }
        r[..steps].Fill(m[0]);
        r[(steps + w)..].Fill(m[w - 1]);
        for (int k = 1; k <= steps; k++)
        {
            int n = r.Length - 2 * k;
            for (x = 0; Vector256.IsHardwareAccelerated && x <= n - 8; x += 8)
                (Vector256.Create(r.Slice(x, 8)) + (Vector256.Create(r.Slice(x + 1, 8)) << 1) + Vector256.Create(r.Slice(x + 2, 8))).CopyTo(r[x..]);
            for (; x < n; x++) r[x] += 2 * r[x + 1] + r[x + 2];
        }
    }

    private static void Stage(Span<uint> r, Span<uint> s)
    {
        int x = 0;
        if (Vector256.IsHardwareAccelerated)
            for (; x <= r.Length - 8; x += 8)
            {
                var (a, b) = (Vector256.Create(r.Slice(x, 8)), Vector256.Create(s.Slice(x, 8)));
                a.CopyTo(s[x..]);
                (a + b).CopyTo(r[x..]);
            }
        for (; x < r.Length; x++) (r[x], s[x]) = (r[x] + s[x], r[x]);
    }

    private static void Apply8(ReadOnlySpan<byte> s, Span<byte> d, ReadOnlySpan<uint> t, int shift, int amount)
    {
        uint half = 1u << (shift - 1);
        int x = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var (vh, va) = (Vector256.Create(half), Vector256.Create(amount));
            for (; x <= d.Length - 16; x += 16)
            {
                var (a, b) = Vector256.Widen(Vector256.WidenLower(Vector128.Create(s.Slice(x, 16)).ToVector256()));
                var (p, q) = (a.AsInt32(), b.AsInt32());
                p += (p - (Vector256.Create(t.Slice(x, 8)) + vh >>> shift).AsInt32()) * va >> 16;
                q += (q - (Vector256.Create(t.Slice(x + 8, 8)) + vh >>> shift).AsInt32()) * va >> 16;
                var n = Vector256.Min(Vector256.Max(Vector256.Narrow(p, q), Vector256<short>.Zero), Vector256.Create((short)255)).AsUInt16();
                Vector128.Narrow(n.GetLower(), n.GetUpper()).CopyTo(d[x..]);
            }
        }
        for (; x < d.Length; x++) d[x] = MathUtil.ClipUInt8(s[x] + ((s[x] - (int)(t[x] + half >> shift)) * amount >> 16));
    }

    private static void Apply16(ReadOnlySpan<byte> s, Span<byte> d, ReadOnlySpan<uint> t, int shift, int amount, int depth)
    {
        uint half = 1u << (shift - 1);
        int x = 0, n = d.Length / 2, max = (1 << depth) - 1;
        if (Vector256.IsHardwareAccelerated && depth <= 12)
        {
            var (vh, va, vm) = (Vector256.Create(half), Vector256.Create(amount), Vector256.Create(max));
            for (; x <= n - 16; x += 16)
            {
                var (a, b) = Vector256.Widen(Vector256.Create(s.Slice(2 * x, 32)).AsUInt16());
                var (p, q) = (a.AsInt32(), b.AsInt32());
                p += (p - (Vector256.Create(t.Slice(x, 8)) + vh >>> shift).AsInt32()) * va >> 16;
                q += (q - (Vector256.Create(t.Slice(x + 8, 8)) + vh >>> shift).AsInt32()) * va >> 16;
                p = Vector256.Min(Vector256.Max(p, Vector256<int>.Zero), vm);
                q = Vector256.Min(Vector256.Max(q, Vector256<int>.Zero), vm);
                Vector256.Narrow(p, q).AsByte().CopyTo(d[(2 * x)..]);
            }
        }
        for (; x < n; x++)
        {
            int v = BinaryPrimitives.ReadUInt16LittleEndian(s[(2 * x)..]);
            v += (int)((long)(v - (int)(t[x] + half >> shift)) * amount >> 16);
            BinaryPrimitives.WriteUInt16LittleEndian(d[(2 * x)..], (ushort)Math.Clamp(v, 0, max));
        }
    }
}
