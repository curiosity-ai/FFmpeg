// Port of libavfilter/vf_boxblur.c (GPL-2.0-or-later).
using SharpFF.Util;
using System.Buffers.Binary;
using System.Buffers;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.Filter;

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
            return r >= 0 && 2L * r < limit ? r : throw SharpFFException.InvalidArgument($"{Name}: invalid radius value {r}, must be >= 0 and < {limit / 2}");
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
