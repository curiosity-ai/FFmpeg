// Port of libavcodec/lossless_videodsp.c, lossless_videoencdsp.c, huffyuvdsp.c, huffyuvencdsp.c and bswapdsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>Row predictors shared by the lossless video codecs. 16 bit rows are ushort arrays; frames hold them as little-endian bytes.</summary>
internal static class LosslessDsp
{
    private static readonly Vector128<byte> s_spread8 = Vector128.Create((byte)255, 255, 255, 255, 255, 255, 255, 255, 7, 7, 7, 7, 7, 7, 7, 7);
    private static readonly Vector128<byte> s_spread16 = Vector128.Create((byte)255, 255, 255, 255, 255, 255, 255, 255, 6, 7, 6, 7, 6, 7, 6, 7);

    /// <summary>bswap32_buf over whole words.</summary>
    public static void SwapWords(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int n = src.Length & ~3, i = 0;
        src = src[..n];
        dst = dst[..n];
        var order = Vector256.Create((byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12, 19, 18, 17, 16, 23, 22, 21, 20, 27, 26, 25, 24, 31, 30, 29, 28);
        for (; i + 32 <= n; i += 32) Vector256.Shuffle(Vector256.Create(src.Slice(i, 32)), order).CopyTo(dst.Slice(i, 32));
        for (; i < n; i += 4) BinaryPrimitives.WriteUInt32LittleEndian(dst[i..], BinaryPrimitives.ReadUInt32BigEndian(src[i..]));
    }

    /// <summary>add_bytes: dst += src.</summary>
    public static void Add(Span<byte> dst, ReadOnlySpan<byte> src)
    {
        int i = 0;
        src = src[..dst.Length];
        for (; i + 32 <= dst.Length; i += 32) (Vector256.Create(dst.Slice(i, 32)) + Vector256.Create(src.Slice(i, 32))).CopyTo(dst.Slice(i, 32));
        for (; i < dst.Length; i++) dst[i] += src[i];
    }

    /// <summary>diff_bytes: dst = a - b.</summary>
    public static void Sub(Span<byte> dst, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int i = 0;
        a = a[..dst.Length];
        b = b[..dst.Length];
        for (; i + 32 <= dst.Length; i += 32) (Vector256.Create(a.Slice(i, 32)) - Vector256.Create(b.Slice(i, 32))).CopyTo(dst.Slice(i, 32));
        for (; i < dst.Length; i++) dst[i] = (byte)(a[i] - b[i]);
    }

    /// <summary>add_left_pred: running sum of src starting at acc; returns the last value.</summary>
    public static byte AddLeft(Span<byte> dst, ReadOnlySpan<byte> src, byte acc)
    {
        int i = 0;
        src = src[..dst.Length];
        if (dst.Length >= 16)
        {
            var spread = s_spread8;
            var a = Vector128.Create(acc);
            for (; i + 16 <= dst.Length; i += 16)
            {
                var v = Vector128.Create(src.Slice(i, 16));
                v += (v.AsUInt64() << 8).AsByte();
                v += (v.AsUInt64() << 16).AsByte();
                v += (v.AsUInt64() << 32).AsByte();
                v += Vector128.Shuffle(v, spread) + a;
                v.CopyTo(dst.Slice(i, 16));
                a = Vector128.Create(v.GetElement(15));
            }
            acc = a.ToScalar();
        }
        for (; i < dst.Length; i++) dst[i] = acc += src[i];
        return acc;
    }

    /// <summary>add_left_pred_int16.</summary>
    public static ushort AddLeft(Span<ushort> dst, ReadOnlySpan<ushort> src, ushort mask, ushort acc)
    {
        int i = 0;
        src = src[..dst.Length];
        if (dst.Length >= 8)
        {
            var spread = s_spread16;
            var a = Vector128.Create(acc);
            var m = Vector128.Create(mask);
            for (; i + 8 <= dst.Length; i += 8)
            {
                var v = Vector128.Create(src.Slice(i, 8));
                v += (v.AsUInt64() << 16).AsUInt16();
                v += (v.AsUInt64() << 32).AsUInt16();
                v += Vector128.Shuffle(v.AsByte(), spread).AsUInt16() + a;
                v &= m;
                v.CopyTo(dst.Slice(i, 8));
                a = Vector128.Create(v.GetElement(7));
            }
            acc = a.ToScalar();
        }
        for (; i < dst.Length; i++) dst[i] = acc = (ushort)((acc + src[i]) & mask);
        return acc;
    }

    /// <summary>add_hfyu_left_pred_bgr32; left holds the four running sums.</summary>
    public static void AddLeft4(Span<byte> dst, ReadOnlySpan<byte> src, Span<byte> left)
    {
        int i = 0;
        src = src[..dst.Length];
        left = left[..4];
        if (dst.Length >= 16)
        {
            var hi = Vector128.Create((byte)255, 255, 255, 255, 255, 255, 255, 255, 4, 5, 6, 7, 4, 5, 6, 7);
            var a = Vector128.Create(BinaryPrimitives.ReadUInt32LittleEndian(left)).AsByte();
            for (; i + 16 <= dst.Length; i += 16)
            {
                var v = Vector128.Create(src.Slice(i, 16));
                v += (v.AsUInt64() << 32).AsByte();
                v += Vector128.Shuffle(v, hi) + a;
                v.CopyTo(dst.Slice(i, 16));
                a = Vector128.Create(v.AsUInt32().GetElement(3)).AsByte();
            }
            BinaryPrimitives.WriteUInt32LittleEndian(left, a.AsUInt32().ToScalar());
        }
        for (; i < dst.Length; i++) dst[i] = left[i & 3] += src[i];
    }

    /// <summary>
    /// add_median_pred. Every pixel depends on the one before it, so the loop runs one pixel at a time in lane 0 of vector registers,
    /// where minimum and maximum need no branches; the other operands are shifted down from 8 byte groups.
    /// </summary>
    public static void AddMedian(Span<byte> dst, ReadOnlySpan<byte> top, ReadOnlySpan<byte> diff, ref byte left, ref byte leftTop)
    {
        int n = dst.Length, i = 0;
        if (n == 0) return;
        top = top[..n];
        diff = diff[..n];
        byte lastTop = top[n - 1];
        int l = left, lt = leftTop;
        if (n > 16)
        {
            // the first pixel needs leftTop
            l = (byte)(MathUtil.MidPred(l, top[0], (byte)(l + top[0] - lt)) + diff[0]);
            dst[0] = (byte)l;
            var lv = Vector128.CreateScalar((byte)l);
            for (i = 1; i + 8 <= n; i += 8)
            {
                var t = Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(top.Slice(i, 8)));
                var g = (t.AsByte() - Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(top.Slice(i - 1, 8))).AsByte()).AsUInt64();
                var d = Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(diff.Slice(i, 8)));
                var o = dst.Slice(i, 8);
                for (int k = 0; k < o.Length; k++)
                {
                    var tb = t.AsByte();
                    lv = Vector128.Max(Vector128.Min(lv, tb), Vector128.Min(Vector128.Max(lv, tb), lv + g.AsByte())) + d.AsByte();
                    o[k] = lv.ToScalar();
                    t >>= 8;
                    g >>= 8;
                    d >>= 8;
                }
            }
            (l, lt) = (dst[i - 1], top[i - 1]);
        }
        for (; i < n; i++)
        {
            int t = top[i];
            l = (byte)(MathUtil.MidPred(l, t, (byte)(l + t - lt)) + diff[i]);
            lt = t;
            dst[i] = (byte)l;
        }
        (left, leftTop) = ((byte)l, lastTop);
    }

    /// <summary>add_lag_median_prediction: unlike above the gradient is not reduced modulo 256. dst holds the differences.</summary>
    public static void AddMedianWide(Span<byte> dst, ReadOnlySpan<byte> top, int l, int lt)
    {
        int n = dst.Length, i = 0;
        if (n == 0) return;
        top = top[..n];
        if (n > 16)
        {
            l = (byte)(MathUtil.MidPred(l, top[0], l + top[0] - lt) + dst[0]);
            dst[0] = (byte)l;
            var lv = Vector128.CreateScalar((short)l);
            var mask = Vector128.CreateScalar((short)255);
            for (i = 1; i + 4 <= n; i += 4)
            {
                var t = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(top.Slice(i, 4))).AsByte()).AsUInt64();
                var g = (t.AsInt16() - Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(top.Slice(i - 1, 4))).AsByte()).AsInt16()).AsUInt64();
                var o = dst.Slice(i, 4);
                var d = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(o)).AsByte()).AsUInt64();
                for (int k = 0; k < o.Length; k++)
                {
                    var tb = t.AsInt16();
                    lv = (Vector128.Max(Vector128.Min(lv, tb), Vector128.Min(Vector128.Max(lv, tb), lv + g.AsInt16())) + d.AsInt16()) & mask;
                    o[k] = (byte)lv.ToScalar();
                    t >>= 16;
                    g >>= 16;
                    d >>= 16;
                }
            }
            (l, lt) = (dst[i - 1], top[i - 1]);
        }
        for (; i < n; i++)
        {
            int t = top[i];
            l = (byte)(MathUtil.MidPred(l, t, l + t - lt) + dst[i]);
            lt = t;
            dst[i] = (byte)l;
        }
    }

    /// <summary>add_hfyu_median_pred_int16 (wrap: the gradient is reduced by the mask) and magicyuv_median_pred16 (not wrapped, at most 14 bit).</summary>
    public static void AddMedian(Span<ushort> dst, ReadOnlySpan<ushort> top, ReadOnlySpan<ushort> diff, ushort mask, bool wrap, ref ushort left, ref ushort leftTop)
    {
        int n = dst.Length, i = 0;
        if (n == 0) return;
        top = top[..n];
        diff = diff[..n];
        int gradientMask = wrap ? mask : -1;
        ushort lastTop = top[n - 1];
        int l = left, lt = leftTop;
        if (n > 8)
        {
            l = (MathUtil.MidPred(l, top[0], (l + top[0] - lt) & gradientMask) + diff[0]) & mask;
            dst[0] = (ushort)l;
            var m = Vector128.Create(mask);
            // without wrapping the gradient may be negative: adding a bias to all operands keeps the comparisons unsigned
            var bias = Vector128.Create(wrap ? (ushort)0 : (ushort)0x4000);
            var gm = wrap ? m : Vector128<ushort>.AllBitsSet;
            var lv = Vector128.CreateScalar((ushort)l);
            for (i = 1; i + 8 <= n; i += 8)
            {
                var tv = Vector128.Create(top.Slice(i, 8));
                var gv = tv - Vector128.Create(top.Slice(i - 1, 8));
                var dv = Vector128.Create(diff.Slice(i, 8));
                tv += bias;
                var (t1, g1, d1) = (High(tv), High(gv), High(dv));
                var o = dst.Slice(i, 8);
                for (int k = 0; k < o.Length; k++)
                {
                    if (k == 4) (tv, gv, dv) = (t1, g1, d1);
                    var a = lv + bias;
                    lv = (Vector128.Max(Vector128.Min(a, tv), Vector128.Min(Vector128.Max(a, tv), (a + gv) & gm)) - bias + dv) & m;
                    o[k] = lv.ToScalar();
                    tv = (tv.AsUInt64() >> 16).AsUInt16();
                    gv = (gv.AsUInt64() >> 16).AsUInt16();
                    dv = (dv.AsUInt64() >> 16).AsUInt16();
                }
            }
            (l, lt) = (dst[i - 1], top[i - 1]);
        }
        for (; i < n; i++)
        {
            int t = top[i];
            l = (MathUtil.MidPred(l, t, (l + t - lt) & gradientMask) + diff[i]) & mask;
            lt = t;
            dst[i] = (ushort)l;
        }
        (left, leftTop) = ((ushort)l, lastTop);

        static Vector128<ushort> High(Vector128<ushort> v) => Vector128.CreateScalar(v.AsUInt64().GetElement(1)).AsUInt16();
    }

    /// <summary>add_gradient_pred with explicit left and top-left neighbours. scratch holds one row.</summary>
    public static void AddGradient(Span<byte> dst, ReadOnlySpan<byte> top, ReadOnlySpan<byte> diff, Span<byte> scratch, ref byte left, ref byte leftTop)
    {
        int n = dst.Length, i = 1;
        if (n == 0) return;
        top = top[..n];
        diff = diff[..n];
        scratch = scratch[..n];
        scratch[0] = (byte)(diff[0] + top[0] - leftTop);
        for (; i + 32 <= n; i += 32)
            (Vector256.Create(diff.Slice(i, 32)) + Vector256.Create(top.Slice(i, 32)) - Vector256.Create(top.Slice(i - 1, 32))).CopyTo(scratch.Slice(i, 32));
        for (; i < n; i++) scratch[i] = (byte)(diff[i] + top[i] - top[i - 1]);
        leftTop = top[n - 1];
        left = AddLeft(dst, scratch, left);
    }

    /// <summary>The same for 16 bit samples; the row starts from the sample above.</summary>
    public static void AddGradient(Span<ushort> dst, ReadOnlySpan<ushort> top, ReadOnlySpan<ushort> diff, Span<ushort> scratch, ushort mask)
    {
        int n = dst.Length, i = 1;
        if (n == 0) return;
        top = top[..n];
        diff = diff[..n];
        scratch = scratch[..n];
        scratch[0] = (ushort)(diff[0] + top[0]);
        for (; i + 16 <= n; i += 16)
            (Vector256.Create(diff.Slice(i, 16)) + Vector256.Create(top.Slice(i, 16)) - Vector256.Create(top.Slice(i - 1, 16))).CopyTo(scratch.Slice(i, 16));
        for (; i < n; i++) scratch[i] = (ushort)(diff[i] + top[i] - top[i - 1]);
        AddLeft(dst, scratch, mask, 0);
    }

    /// <summary>sub_median_pred; left and leftTop are the pixels before src and top.</summary>
    public static void SubMedian(Span<byte> dst, ReadOnlySpan<byte> top, ReadOnlySpan<byte> src, ref byte left, ref byte leftTop)
    {
        int n = dst.Length;
        if (n <= 0) return;
        top = top[..n];
        src = src[..n];
        dst[0] = (byte)(src[0] - MathUtil.MidPred(left, top[0], (byte)(left + top[0] - leftTop)));
        int i = 1;
        for (; i + 32 <= n; i += 32)
        {
            var l = Vector256.Create(src.Slice(i - 1, 32));
            var t = Vector256.Create(top.Slice(i, 32));
            var g = l + t - Vector256.Create(top.Slice(i - 1, 32));
            var med = Vector256.Max(Vector256.Min(l, t), Vector256.Min(Vector256.Max(l, t), g));
            (Vector256.Create(src.Slice(i, 32)) - med).CopyTo(dst.Slice(i, 32));
        }
        for (; i < n; i++) dst[i] = (byte)(src[i] - MathUtil.MidPred(src[i - 1], top[i], (byte)(src[i - 1] + top[i] - top[i - 1])));
        (left, leftTop) = (src[n - 1], top[n - 1]);
    }

    /// <summary>sub_hfyu_median_pred_int16 (dst is not masked).</summary>
    public static void SubMedian(Span<ushort> dst, ReadOnlySpan<ushort> top, ReadOnlySpan<ushort> src, int mask, ref ushort left, ref ushort leftTop)
    {
        int n = dst.Length;
        if (n <= 0) return;
        top = top[..n];
        src = src[..n];
        dst[0] = (ushort)(src[0] - MathUtil.MidPred(left, top[0], (left + top[0] - leftTop) & mask));
        int i = 1;
        var m = Vector256.Create((ushort)mask);
        for (; i + 16 <= n; i += 16)
        {
            var l = Vector256.Create(src.Slice(i - 1, 16));
            var t = Vector256.Create(top.Slice(i, 16));
            var g = (l + t - Vector256.Create(top.Slice(i - 1, 16))) & m;
            var med = Vector256.Max(Vector256.Min(l, t), Vector256.Min(Vector256.Max(l, t), g));
            (Vector256.Create(src.Slice(i, 16)) - med).CopyTo(dst.Slice(i, 16));
        }
        for (; i < n; i++) dst[i] = (ushort)(src[i] - MathUtil.MidPred(src[i - 1], top[i], (src[i - 1] + top[i] - top[i - 1]) & mask));
        (left, leftTop) = (src[n - 1], top[n - 1]);
    }

    /// <summary>dst = (dst + src) &amp; mask (add_int16).</summary>
    public static void Add(Span<ushort> dst, ReadOnlySpan<ushort> src, ushort mask)
    {
        int i = 0;
        src = src[..dst.Length];
        var m = Vector256.Create(mask);
        for (; i + 16 <= dst.Length; i += 16) ((Vector256.Create(dst.Slice(i, 16)) + Vector256.Create(src.Slice(i, 16))) & m).CopyTo(dst.Slice(i, 16));
        for (; i < dst.Length; i++) dst[i] = (ushort)((dst[i] + src[i]) & mask);
    }

    /// <summary>dst = (a - b) &amp; mask (diff_int16).</summary>
    public static void Sub(Span<ushort> dst, ReadOnlySpan<ushort> a, ReadOnlySpan<ushort> b, ushort mask)
    {
        int i = 0;
        a = a[..dst.Length];
        b = b[..dst.Length];
        var m = Vector256.Create(mask);
        for (; i + 16 <= dst.Length; i += 16) ((Vector256.Create(a.Slice(i, 16)) - Vector256.Create(b.Slice(i, 16))) & m).CopyTo(dst.Slice(i, 16));
        for (; i < dst.Length; i++) dst[i] = (ushort)((a[i] - b[i]) & mask);
    }

    /// <summary>Little-endian frame row to ushort samples.</summary>
    public static void Load(ReadOnlySpan<byte> src, Span<ushort> dst)
    {
        int i = 0;
        src = src[..(dst.Length * 2)];
        for (; i + 16 <= dst.Length; i += 16) Vector256.Create(src.Slice(i * 2, 32)).AsUInt16().CopyTo(dst.Slice(i, 16));
        for (; i < dst.Length; i++) dst[i] = BinaryPrimitives.ReadUInt16LittleEndian(src[(i * 2)..]);
    }

    /// <summary>ushort samples to a little-endian frame row.</summary>
    public static void Store(ReadOnlySpan<ushort> src, Span<byte> dst)
    {
        int i = 0;
        dst = dst[..(src.Length * 2)];
        for (; i + 16 <= src.Length; i += 16) Vector256.Create(src.Slice(i, 16)).AsByte().CopyTo(dst.Slice(i * 2, 32));
        for (; i < src.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(dst[(i * 2)..], src[i]);
    }
}
