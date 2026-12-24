// Port of libavcodec/vc1dsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.CPort;
using FFmpeg.Codec.Dsp;
using FFmpeg.Codec.Mpeg4;
using static FFmpeg.Codec.CPort.Lib;

namespace FFmpeg.Codec.Vc1;

/// <summary>Transforms, loop filter and motion compensation of VC-1. Coefficient blocks have a stride of 8.</summary>
internal sealed class Vc1Dsp
{
    /// <summary>Simple and main profile streams without RES_FASTTX use the IDCT of WMV2.</summary>
    public bool SimpleIdct;

    // ---------------------------------------------------------------- overlap filter

    public void Vc1VSOverlap(HPtr<short> top, HPtr<short> bottom)
    {
        var t = top.Span(64);
        var u = bottom.Span(16);
        var (a, b, c, d) = (Vector128.Create(t.Slice(48, 8)), Vector128.Create(t.Slice(56, 8)), Vector128.Create(u[..8]), Vector128.Create(u.Slice(8, 8)));
        var r1 = Vector128.Create((short)4, 3, 4, 3, 4, 3, 4, 3);
        var r2 = Vector128.Create((short)3, 4, 3, 4, 3, 4, 3, 4);
        var d1 = a - d;
        var d2 = d1 + b - c;
        ((a << 3) - d1 + r1 >> 3).CopyTo(t.Slice(48, 8));
        ((b << 3) - d2 + r2 >> 3).CopyTo(t.Slice(56, 8));
        ((c << 3) + d2 + r1 >> 3).CopyTo(u[..8]);
        ((d << 3) + d1 + r2 >> 3).CopyTo(u.Slice(8, 8));
    }

    public void Vc1HSOverlap(HPtr<short> left, HPtr<short> right, int leftStride, int rightStride, int flags)
    {
        int rnd1 = (flags & 2) != 0 ? 3 : 4, rnd2 = 7 - rnd1;
        for (int i = 0; i < 8; i++)
        {
            var l = left.Span(8);
            var r = right.Span(2);
            int a = l[6], b = l[7], c = r[0], d = r[1];
            int d1 = a - d, d2 = a - d + b - c;
            l[6] = (short)(a * 8 - d1 + rnd1 >> 3);
            l[7] = (short)(b * 8 - d2 + rnd2 >> 3);
            r[0] = (short)(c * 8 + d2 + rnd1 >> 3);
            r[1] = (short)(d * 8 + d1 + rnd2 >> 3);
            right += rightStride;
            left += leftStride;
            if ((flags & 1) != 0) (rnd1, rnd2) = (rnd2, rnd1);
        }
    }

    // ---------------------------------------------------------------- loop filter

    // Every function handles groups of four lines; bit n of segs selects group n. The third line of a group decides whether the others are
    // filtered at all.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Filter(Vector128<short> p4, Vector128<short> p3, Vector128<short> p2, ref Vector128<short> p1, ref Vector128<short> q1,
        Vector128<short> q2, Vector128<short> q3, Vector128<short> q4, int pq, int segs)
    {
        static Vector128<short> A(Vector128<short> a, Vector128<short> b, Vector128<short> c, Vector128<short> d) => (a - d << 1) - (b - c) * 5 + Vector128.Create((short)4) >> 3;
        var a0 = A(p2, p1, q1, q2);
        var a0Sign = a0 >> 15;
        a0 = Vector128.Abs(a0);
        var a3 = Vector128.Min(Vector128.Abs(A(p4, p3, p2, p1)), Vector128.Abs(A(q1, q2, q3, q4)));
        var clip = p1 - q1;
        var clipSign = clip >> 15;
        clip = Vector128.Abs(clip) >>> 1;
        var groups = Vector128.Create((short)1, 1, 1, 1, 2, 2, 2, 2);
        var mask = Vector128.LessThan(a0, Vector128.Create((short)pq)) & Vector128.LessThan(a3, a0) & Vector128.GreaterThan(clip, Vector128<short>.Zero);
        mask &= Vector128.Shuffle(mask, Vector128.Create((short)2, 2, 2, 2, 6, 6, 6, 6)) & (a0Sign ^ clipSign) & Vector128.Equals(Vector128.Create((short)segs) & groups, groups);
        if (mask == Vector128<short>.Zero) return false;
        var d = Vector128.Min((a0 - a3) * 5 >> 3, clip);
        d = (d ^ clipSign) - clipSign & mask;
        // d moves the samples towards each other by at most half of their difference: no clamping needed
        p1 -= d;
        q1 += d;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Filter(Vector256<short> p4, Vector256<short> p3, Vector256<short> p2, ref Vector256<short> p1, ref Vector256<short> q1,
        Vector256<short> q2, Vector256<short> q3, Vector256<short> q4, int pq, int segs)
    {
        static Vector256<short> A(Vector256<short> a, Vector256<short> b, Vector256<short> c, Vector256<short> d) => (a - d << 1) - (b - c) * 5 + Vector256.Create((short)4) >> 3;
        var a0 = A(p2, p1, q1, q2);
        var a0Sign = a0 >> 15;
        a0 = Vector256.Abs(a0);
        var a3 = Vector256.Min(Vector256.Abs(A(p4, p3, p2, p1)), Vector256.Abs(A(q1, q2, q3, q4)));
        var clip = p1 - q1;
        var clipSign = clip >> 15;
        clip = Vector256.Abs(clip) >>> 1;
        var groups = Vector256.Create((short)1, 1, 1, 1, 2, 2, 2, 2, 4, 4, 4, 4, 8, 8, 8, 8);
        var mask = Vector256.LessThan(a0, Vector256.Create((short)pq)) & Vector256.LessThan(a3, a0) & Vector256.GreaterThan(clip, Vector256<short>.Zero);
        mask &= Third(mask) & (a0Sign ^ clipSign) & Vector256.Equals(Vector256.Create((short)segs) & groups, groups);
        if (mask == Vector256<short>.Zero) return false;
        var d = Vector256.Min((a0 - a3) * 5 >> 3, clip);
        d = (d ^ clipSign) - clipSign & mask;
        p1 -= d;
        q1 += d;
        return true;
    }

    /// <summary>The third element of every group of four in all of its elements.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Third(Vector256<short> m) => Avx2.IsSupported ? Avx2.ShuffleHigh(Avx2.ShuffleLow(m, 0xAA), 0xAA)
        : Vector256.Shuffle(m, Vector256.Create((short)2, 2, 2, 2, 6, 6, 6, 6, 10, 10, 10, 10, 14, 14, 14, 14));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Row(byte[] a, int o) => Simd.Widen8(Simd.Load8(a, o));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Row2(byte[] a, int oa, byte[] b, int ob) => Simd.Widen16(Bytes16(a, oa, b, ob));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Bytes16(byte[] a, int oa, byte[] b, int ob) =>
        Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(a, oa, 8)), BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(b, ob, 8))).AsByte();

    /// <summary>The horizontal edge above o, eight samples.</summary>
    public static void LoopV8(byte[] a, int o, int stride, int pq, int segs)
    {
        Vector128<short> p1 = Row(a, o - stride), q1 = Row(a, o);
        if (!Filter(Row(a, o - 4 * stride), Row(a, o - 3 * stride), Row(a, o - 2 * stride), ref p1, ref q1, Row(a, o + stride), Row(a, o + 2 * stride), Row(a, o + 3 * stride), pq, segs)) return;
        var v = Simd.PackUs(p1, q1).AsUInt64();
        BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(a, o - stride, 8), v.ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(a, o, 8), v[1]);
    }

    /// <summary>The horizontal edge above o, 16 samples.</summary>
    public static void LoopV16(byte[] a, int o, int stride, int pq, int segs)
    {
        Vector256<short> p1 = Load(a, o - stride), q1 = Load(a, o);
        if (!Filter(Load(a, o - 4 * stride), Load(a, o - 3 * stride), Load(a, o - 2 * stride), ref p1, ref q1, Load(a, o + stride), Load(a, o + 2 * stride), Load(a, o + 3 * stride), pq, segs)) return;
        Simd.Store16(a, o - stride, Simd.PackUs(p1));
        Simd.Store16(a, o, Simd.PackUs(q1));
    }

    /// <summary>The horizontal edges of two blocks of eight samples.</summary>
    public static void LoopV8x2(byte[] a, int o, byte[] b, int k, int stride, int pq, int segs)
    {
        Vector256<short> p1 = Row2(a, o - stride, b, k - stride), q1 = Row2(a, o, b, k);
        if (!Filter(Row2(a, o - 4 * stride, b, k - 4 * stride), Row2(a, o - 3 * stride, b, k - 3 * stride), Row2(a, o - 2 * stride, b, k - 2 * stride), ref p1, ref q1,
            Row2(a, o + stride, b, k + stride), Row2(a, o + 2 * stride, b, k + 2 * stride), Row2(a, o + 3 * stride, b, k + 3 * stride), pq, segs)) return;
        Vector128<ulong> p = Simd.PackUs(p1).AsUInt64(), q = Simd.PackUs(q1).AsUInt64();
        BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(a, o - stride, 8), p.ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(a, o, 8), q.ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(b, k - stride, 8), p[1]);
        BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(b, k, 8), q[1]);
    }

    /// <summary>The vertical edges to the left of o and k, eight lines each.</summary>
    public static void LoopH8x2(byte[] a, int o, byte[] b, int k, int stride, int pq, int segs)
    {
        if ((segs & 12) == 0) H8(a, o, stride, 2 * stride, 4 * stride, pq, segs);
        else if ((segs & 3) == 0) H8(b, k, stride, 2 * stride, 4 * stride, pq, segs >> 2);
        else H8x2(a, o, b, k, stride, 2 * stride, 4 * stride, pq, segs);
    }

    // Line i is at (i & 1) * one + (i >> 1 & 1) * two + (i >> 2) * four.

    private static void H8(byte[] a, int o, int one, int two, int four, int pq, int segs)
    {
        o -= 4;
        Vector128<short> t0 = ZipRows(a, o, one), t1 = ZipRows(a, o + two, one), t2 = ZipRows(a, o + four, one), t3 = ZipRows(a, o + two + four, one);
        Vector128<int> u0 = Simd.ZipLow(t0, t1).AsInt32(), u1 = Simd.ZipHigh(t0, t1).AsInt32(), u2 = Simd.ZipLow(t2, t3).AsInt32(), u3 = Simd.ZipHigh(t2, t3).AsInt32();
        Vector128<byte> w0 = Simd.ZipLow(u0, u2).AsByte(), w1 = Simd.ZipHigh(u0, u2).AsByte(), w2 = Simd.ZipLow(u1, u3).AsByte(), w3 = Simd.ZipHigh(u1, u3).AsByte();
        Vector128<short> p1 = High(w1), q1 = Low(w2);
        if (!Filter(Low(w0), High(w0), Low(w1), ref p1, ref q1, High(w2), Low(w3), High(w3), pq, segs)) return;
        var v = (p1 | q1 << 8).AsUInt64();
        Store2x4(a, o + 3, v.ToScalar(), one, two);
        Store2x4(a, o + 3 + four, v[1], one, two);
    }

    private static void H8x2(byte[] a, int o, byte[] b, int k, int one, int two, int four, int pq, int segs)
    {
        o -= 4;
        k -= 4;
        // bytes are transposed first, then widened
        var t0 = ZipRows(a, o, b, k, one);
        var t1 = ZipRows(a, o + two, b, k + two, one);
        var t2 = ZipRows(a, o + four, b, k + four, one);
        var t3 = ZipRows(a, o + two + four, b, k + two + four, one);
        Vector256<int> u0 = ZipLow(t0, t1).AsInt32(), u1 = ZipHigh(t0, t1).AsInt32(), u2 = ZipLow(t2, t3).AsInt32(), u3 = ZipHigh(t2, t3).AsInt32();
        Vector256<byte> w0 = ZipLow(u0, u2), w1 = ZipHigh(u0, u2), w2 = ZipLow(u1, u3), w3 = ZipHigh(u1, u3);
        Vector256<short> p1 = High(w1), q1 = Low(w2);
        if (!Filter(Low(w0), High(w0), Low(w1), ref p1, ref q1, High(w2), Low(w3), High(w3), pq, segs)) return;
        var v = (p1 | q1 << 8).AsUInt64();
        Store2x4(a, o + 3, v[0], one, two);
        Store2x4(a, o + 3 + four, v[1], one, two);
        Store2x4(b, k + 3, v[2], one, two);
        Store2x4(b, k + 3 + four, v[3], one, two);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store2x4(byte[] a, int o, ulong v, int one, int two)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(a, o, 2), (ushort)v);
        BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(a, o + one, 2), (ushort)(v >> 16));
        BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(a, o + two, 2), (ushort)(v >> 32));
        BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(a, o + two + one, 2), (ushort)(v >> 48));
    }

    /// <summary>Two rows of eight bytes, their bytes interleaved.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> ZipRows(byte[] a, int o, int stride) => Simd.ZipLow(Simd.Load8(a, o), Simd.Load8(a, o + stride)).AsInt16();

    /// <summary>The same for each block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> ZipRows(byte[] a, int o, byte[] b, int k, int stride) => Vector256.Create(ZipRows(a, o, stride), ZipRows(b, k, stride));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Low(Vector128<byte> v) => Vector128.WidenLower(v).AsInt16();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> High(Vector128<byte> v) => Vector128.WidenUpper(v).AsInt16();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Low(Vector256<byte> v) => Avx2.IsSupported ? Avx2.UnpackLow(v, Vector256<byte>.Zero).AsInt16()
        : Vector256.Create(Vector128.WidenLower(v.GetLower()), Vector128.WidenLower(v.GetUpper())).AsInt16();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> High(Vector256<byte> v) => Avx2.IsSupported ? Avx2.UnpackHigh(v, Vector256<byte>.Zero).AsInt16()
        : Vector256.Create(Vector128.WidenUpper(v.GetLower()), Vector128.WidenUpper(v.GetUpper())).AsInt16();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> ZipLow(Vector256<int> a, Vector256<int> b) => (Avx2.IsSupported ? Avx2.UnpackLow(a, b)
        : Vector256.Create(Simd.ZipLow(a.GetLower(), b.GetLower()), Simd.ZipLow(a.GetUpper(), b.GetUpper()))).AsByte();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> ZipHigh(Vector256<int> a, Vector256<int> b) => (Avx2.IsSupported ? Avx2.UnpackHigh(a, b)
        : Vector256.Create(Simd.ZipHigh(a.GetLower(), b.GetLower()), Simd.ZipHigh(a.GetUpper(), b.GetUpper()))).AsByte();

    /// <summary>vc1_h_loop_filter4 for the even and the odd lines of a block.</summary>
    public static void Vc1HLoopFilterFields8(HPtr<byte> src, int stride, int pq) => H8(src.A!, src.O, 2 * stride, 4 * stride, stride, pq, 3);
    /// <summary>vc1_h_loop_filter4 for the even and the odd lines of two blocks.</summary>
    public static void Vc1HLoopFilterFields8x2(HPtr<byte> s0, HPtr<byte> s1, int stride, int pq) => H8x2(s0.A!, s0.O, s1.A!, s1.O, 2 * stride, 4 * stride, stride, pq, 15);
    public static void Vc1VLoopFilter8x2(HPtr<byte> s0, HPtr<byte> s1, int stride, int pq) => LoopV8x2(s0.A!, s0.O, s1.A!, s1.O, stride, pq, 15);
    public static void Vc1HLoopFilter8x2(HPtr<byte> s0, HPtr<byte> s1, int stride, int pq) => H8x2(s0.A!, s0.O, s1.A!, s1.O, stride, 2 * stride, 4 * stride, pq, 15);
    public void Vc1HLoopFilter4(HPtr<byte> src, int stride, int pq)
    {
        // only four lines may be readable
        byte[] a = src.A!;
        int o = src.O - 4;
        Vector128<int> x0 = ZipRows(a, o, stride).AsInt32(), x1 = ZipRows(a, o + 2 * stride, stride).AsInt32();
        Vector128<short> u0 = Simd.ZipLow(x0.AsInt16(), x1.AsInt16()), u1 = Simd.ZipHigh(x0.AsInt16(), x1.AsInt16());
        Vector128<byte> b0 = u0.AsByte(), b1 = u1.AsByte();
        Vector128<short> r0 = Low(b0), r1 = High(b0), r2 = Low(b1), r3 = High(b1);
        var p1 = Vector128.Create(r1.GetUpper(), Vector64<short>.Zero);
        var q1 = Vector128.Create(r2.GetLower(), Vector64<short>.Zero);
        if (!Filter(r0, Vector128.Create(r0.GetUpper(), Vector64<short>.Zero), r1, ref p1, ref q1, Vector128.Create(r2.GetUpper(), Vector64<short>.Zero), r3,
            Vector128.Create(r3.GetUpper(), Vector64<short>.Zero), pq, 1)) return;
        Store2x4(a, o + 3, (p1 | q1 << 8).AsUInt64().ToScalar(), stride, 2 * stride);
    }
    public void Vc1VLoopFilter8(HPtr<byte> src, int stride, int pq) => LoopV8(src.A!, src.O, stride, pq, 3);
    public void Vc1HLoopFilter8(HPtr<byte> src, int stride, int pq) => H8(src.A!, src.O, stride, 2 * stride, 4 * stride, pq, 3);
    public void Vc1VLoopFilter16(HPtr<byte> src, int stride, int pq) => LoopV16(src.A!, src.O, stride, pq, 15);
    public void Vc1HLoopFilter16(HPtr<byte> src, int stride, int pq) => H8x2(src.A!, src.O, src.A!, src.O + 8 * stride, stride, 2 * stride, 4 * stride, pq, 15);

    // ---------------------------------------------------------------- transforms

    private static void AddDc(HPtr<byte> dest, int stride, int dc, int w, int h)
    {
        byte[] a = dest.A!;
        int o = dest.O;
        var v = Vector128.Create((short)dc);
        if (w == 8)
            for (int i = 0; i < h; i++, o += stride)
            {
                var s = Simd.AddSaturate(Row(a, o), v);
                Simd.Store8(a, o, Simd.PackUs(s, s));
            }
        else
            for (int i = 0; i < h; i++, o += stride)
            {
                var s = Simd.AddSaturate(Simd.Widen8(Simd.Load4(a, o)), v);
                Simd.Store4(a, o, Simd.PackUs(s, s));
            }
    }

    public void Vc1InvTrans8x8Dc(HPtr<byte> dest, int stride, HPtr<short> block)
    {
        if (SimpleIdct) { Dsp.SimpleIdct.Add(block.Span(64), dest.Span(7 * stride + 8), stride); return; }
        int dc = 3 * block[0] + 1 >> 1;
        AddDc(dest, stride, 3 * dc + 16 >> 5, 8, 8);
    }
    public void Vc1InvTrans8x4Dc(HPtr<byte> dest, int stride, HPtr<short> block)
    {
        if (SimpleIdct) { Wmv2Dsp.Add84(block.Span(32), dest.Span(3 * stride + 8), stride); return; }
        int dc = 3 * block[0] + 1 >> 1;
        AddDc(dest, stride, 17 * dc + 64 >> 7, 8, 4);
    }
    public void Vc1InvTrans4x8Dc(HPtr<byte> dest, int stride, HPtr<short> block)
    {
        if (SimpleIdct) { Wmv2Dsp.Add48(block.Rest(), dest.Span(7 * stride + 4), stride); return; }
        int dc = 17 * block[0] + 4 >> 3;
        AddDc(dest, stride, 12 * dc + 64 >> 7, 4, 8);
    }
    public void Vc1InvTrans4x4Dc(HPtr<byte> dest, int stride, HPtr<short> block)
    {
        if (SimpleIdct) { SimpleIdct44(dest, stride, block); return; }
        int dc = 17 * block[0] + 4 >> 3;
        AddDc(dest, stride, 17 * dc + 64 >> 7, 4, 4);
    }

    /// <summary>The butterflies of the 8 point transform on 32-bit lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass8(Vector128<short> s0, Vector128<short> s1, Vector128<short> s2, Vector128<short> s3, Vector128<short> s4, Vector128<short> s5, Vector128<short> s6, Vector128<short> s7,
        int round, out Vector128<int> t5, out Vector128<int> t6, out Vector128<int> t7, out Vector128<int> t8, out Vector128<int> t1, out Vector128<int> t2, out Vector128<int> t3, out Vector128<int> t4, bool high)
    {
        Vector128<short> a, b, c, d;
        if (!high) (a, b, c, d) = (Simd.ZipLow(s0, s4), Simd.ZipLow(s2, s6), Simd.ZipLow(s1, s3), Simd.ZipLow(s5, s7));
        else (a, b, c, d) = (Simd.ZipHigh(s0, s4), Simd.ZipHigh(s2, s6), Simd.ZipHigh(s1, s3), Simd.ZipHigh(s5, s7));
        var rnd = Vector128.Create(round);
        var e1 = Simd.MulAddPairs(a, K(12, 12)) + rnd;
        var e2 = Simd.MulAddPairs(a, K(12, -12)) + rnd;
        var e3 = Simd.MulAddPairs(b, K(16, 6));
        var e4 = Simd.MulAddPairs(b, K(6, -16));
        t5 = e1 + e3;
        t6 = e2 + e4;
        t7 = e2 - e4;
        t8 = e1 - e3;
        t1 = Simd.MulAddPairs(c, K(16, 15)) + Simd.MulAddPairs(d, K(9, 4));
        t2 = Simd.MulAddPairs(c, K(15, -4)) - Simd.MulAddPairs(d, K(16, 9));
        t3 = Simd.MulAddPairs(c, K(9, -16)) + Simd.MulAddPairs(d, K(4, 15));
        t4 = Simd.MulAddPairs(c, K(4, -9)) + Simd.MulAddPairs(d, K(15, -16));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> K(short a, short b) => Vector128.Create(a, b, a, b, a, b, a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void First8(ref Vector128<short> r0, ref Vector128<short> r1, ref Vector128<short> r2, ref Vector128<short> r3, ref Vector128<short> r4, ref Vector128<short> r5, ref Vector128<short> r6, ref Vector128<short> r7)
    {
        Pass8(r0, r1, r2, r3, r4, r5, r6, r7, 4, out var a5, out var a6, out var a7, out var a8, out var a1, out var a2, out var a3, out var a4, false);
        Pass8(r0, r1, r2, r3, r4, r5, r6, r7, 4, out var b5, out var b6, out var b7, out var b8, out var b1, out var b2, out var b3, out var b4, true);
        r0 = Vector128.Narrow(a5 + a1 >> 3, b5 + b1 >> 3);
        r1 = Vector128.Narrow(a6 + a2 >> 3, b6 + b2 >> 3);
        r2 = Vector128.Narrow(a7 + a3 >> 3, b7 + b3 >> 3);
        r3 = Vector128.Narrow(a8 + a4 >> 3, b8 + b4 >> 3);
        r4 = Vector128.Narrow(a8 - a4 >> 3, b8 - b4 >> 3);
        r5 = Vector128.Narrow(a7 - a3 >> 3, b7 - b3 >> 3);
        r6 = Vector128.Narrow(a6 - a2 >> 3, b6 - b2 >> 3);
        r7 = Vector128.Narrow(a5 - a1 >> 3, b5 - b1 >> 3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Second8(ref Vector128<short> r0, ref Vector128<short> r1, ref Vector128<short> r2, ref Vector128<short> r3, ref Vector128<short> r4, ref Vector128<short> r5, ref Vector128<short> r6, ref Vector128<short> r7)
    {
        var one = Vector128<int>.One;
        Pass8(r0, r1, r2, r3, r4, r5, r6, r7, 64, out var a5, out var a6, out var a7, out var a8, out var a1, out var a2, out var a3, out var a4, false);
        Pass8(r0, r1, r2, r3, r4, r5, r6, r7, 64, out var b5, out var b6, out var b7, out var b8, out var b1, out var b2, out var b3, out var b4, true);
        r0 = Vector128.Narrow(a5 + a1 >> 7, b5 + b1 >> 7);
        r1 = Vector128.Narrow(a6 + a2 >> 7, b6 + b2 >> 7);
        r2 = Vector128.Narrow(a7 + a3 >> 7, b7 + b3 >> 7);
        r3 = Vector128.Narrow(a8 + a4 >> 7, b8 + b4 >> 7);
        r4 = Vector128.Narrow(a8 - a4 + one >> 7, b8 - b4 + one >> 7);
        r5 = Vector128.Narrow(a7 - a3 + one >> 7, b7 - b3 + one >> 7);
        r6 = Vector128.Narrow(a6 - a2 + one >> 7, b6 - b2 + one >> 7);
        r7 = Vector128.Narrow(a5 - a1 + one >> 7, b5 - b1 + one >> 7);
    }

    public void Vc1InvTrans8x8(HPtr<short> block)
    {
        var b = block.Span(64);
        if (SimpleIdct) { Dsp.SimpleIdct.Transform(b); return; }
        Vector128<short> r0 = Vector128.Create(b[..8]), r1 = Vector128.Create(b.Slice(8, 8)), r2 = Vector128.Create(b.Slice(16, 8)), r3 = Vector128.Create(b.Slice(24, 8)),
            r4 = Vector128.Create(b.Slice(32, 8)), r5 = Vector128.Create(b.Slice(40, 8)), r6 = Vector128.Create(b.Slice(48, 8)), r7 = Vector128.Create(b.Slice(56, 8));
        First8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Second8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        r0.CopyTo(b[..8]);
        r1.CopyTo(b.Slice(8, 8));
        r2.CopyTo(b.Slice(16, 8));
        r3.CopyTo(b.Slice(24, 8));
        r4.CopyTo(b.Slice(32, 8));
        r5.CopyTo(b.Slice(40, 8));
        r6.CopyTo(b.Slice(48, 8));
        r7.CopyTo(b.Slice(56, 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add8(byte[] a, int o, Vector128<short> v)
    {
        v = Simd.AddSaturate(Row(a, o), v);
        Simd.Store8(a, o, Simd.PackUs(v, v));
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add4(byte[] a, int o, Vector128<short> v)
    {
        v = Simd.AddSaturate(Simd.Widen8(Simd.Load4(a, o)), v);
        Simd.Store4(a, o, Simd.PackUs(v, v));
    }

    public void Vc1InvTrans8x4(HPtr<byte> dest, int stride, HPtr<short> block)
    {
        var b = block.Span(32);
        if (SimpleIdct) { Wmv2Dsp.Add84(b, dest.Span(3 * stride + 8), stride); return; }
        Vector128<short> r0 = Vector128.Create(b[..8]), r1 = Vector128.Create(b.Slice(8, 8)), r2 = Vector128.Create(b.Slice(16, 8)), r3 = Vector128.Create(b.Slice(24, 8));
        Vector128<short> r4 = default, r5 = default, r6 = default, r7 = default;
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        First8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Pass4(r0, r1, r2, r3, 64, out var a0, out var a1, out var a2, out var a3, false);
        Pass4(r0, r1, r2, r3, 64, out var b0, out var b1, out var b2, out var b3, true);
        byte[] d = dest.A!;
        int o = dest.O;
        Add8(d, o, Vector128.Narrow(a0 >> 7, b0 >> 7));
        Add8(d, o + stride, Vector128.Narrow(a1 >> 7, b1 >> 7));
        Add8(d, o + 2 * stride, Vector128.Narrow(a2 >> 7, b2 >> 7));
        Add8(d, o + 3 * stride, Vector128.Narrow(a3 >> 7, b3 >> 7));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass4(Vector128<short> s0, Vector128<short> s1, Vector128<short> s2, Vector128<short> s3, int round,
        out Vector128<int> o0, out Vector128<int> o1, out Vector128<int> o2, out Vector128<int> o3, bool high)
    {
        Vector128<short> a, b;
        if (!high) (a, b) = (Simd.ZipLow(s0, s2), Simd.ZipLow(s1, s3));
        else (a, b) = (Simd.ZipHigh(s0, s2), Simd.ZipHigh(s1, s3));
        var rnd = Vector128.Create(round);
        var t1 = Simd.MulAddPairs(a, K(17, 17)) + rnd;
        var t2 = Simd.MulAddPairs(a, K(17, -17)) + rnd;
        var t3 = Simd.MulAddPairs(b, K(22, 10));
        var t4 = Simd.MulAddPairs(b, K(-10, 22));
        o0 = t1 + t3;
        o1 = t2 - t4;
        o2 = t2 + t4;
        o3 = t1 - t3;
    }

    public void Vc1InvTrans4x8(HPtr<byte> dest, int stride, HPtr<short> block)
    {
        var b = block.Rest();
        if (SimpleIdct) { Wmv2Dsp.Add48(b, dest.Span(7 * stride + 4), stride); return; }
        static Vector128<short> L(Span<short> b, int o) => Vector128.Create(b.Slice(o, 4)[0], b[o + 1], b[o + 2], b[o + 3], 0, 0, 0, 0);
        Vector128<short> r0 = L(b, 0), r1 = L(b, 8), r2 = L(b, 16), r3 = L(b, 24), r4 = L(b, 32), r5 = L(b, 40), r6 = L(b, 48), r7 = L(b, 56);
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Pass4(r0, r1, r2, r3, 4, out var a0, out var a1, out var a2, out var a3, false);
        Pass4(r0, r1, r2, r3, 4, out var b0, out var b1, out var b2, out var b3, true);
        (r0, r1, r2, r3) = (Vector128.Narrow(a0 >> 3, b0 >> 3), Vector128.Narrow(a1 >> 3, b1 >> 3), Vector128.Narrow(a2 >> 3, b2 >> 3), Vector128.Narrow(a3 >> 3, b3 >> 3));
        r4 = r5 = r6 = r7 = default;
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Second8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        byte[] d = dest.A!;
        int o = dest.O;
        Add4(d, o, r0);
        Add4(d, o + stride, r1);
        Add4(d, o + 2 * stride, r2);
        Add4(d, o + 3 * stride, r3);
        Add4(d, o + 4 * stride, r4);
        Add4(d, o + 5 * stride, r5);
        Add4(d, o + 6 * stride, r6);
        Add4(d, o + 7 * stride, r7);
    }

    public void Vc1InvTrans4x4(HPtr<byte> dest, int stride, HPtr<short> block)
    {
        if (SimpleIdct) { SimpleIdct44(dest, stride, block); return; }
        var b = block.Span(28);
        for (int i = 0; i < 4; i++)
        {
            var s = b.Slice(8 * i, 4);
            int t1 = 17 * (s[0] + s[2]) + 4, t2 = 17 * (s[0] - s[2]) + 4, t3 = 22 * s[1] + 10 * s[3], t4 = 22 * s[3] - 10 * s[1];
            s[0] = (short)(t1 + t3 >> 3);
            s[1] = (short)(t2 - t4 >> 3);
            s[2] = (short)(t2 + t4 >> 3);
            s[3] = (short)(t1 - t3 >> 3);
        }
        for (int i = 0; i < 4; i++)
        {
            int t1 = 17 * (b[i] + b[16 + i]) + 64, t2 = 17 * (b[i] - b[16 + i]) + 64, t3 = 22 * b[8 + i] + 10 * b[24 + i], t4 = 22 * b[24 + i] - 10 * b[8 + i];
            Put(dest + i, stride, t1 + t3 >> 7, t2 - t4 >> 7, t2 + t4 >> 7, t1 - t3 >> 7);
        }
    }

    private static void Put(HPtr<byte> d, int stride, int a, int b, int c, int e)
    {
        d[0] = ClipUInt8(d[0] + a);
        d[stride] = ClipUInt8(d[stride] + b);
        d[2 * stride] = ClipUInt8(d[2 * stride] + c);
        d[3 * stride] = ClipUInt8(d[3 * stride] + e);
    }

    /// <summary>ff_simple_idct44_add.</summary>
    private static void SimpleIdct44(HPtr<byte> dest, int stride, HPtr<short> block)
    {
        const int R1 = 30274, R2 = 12540, R3 = 23170, C1 = 3784, C2 = 1567, C3 = 2896;
        var b = block.Span(28);
        for (int i = 0; i < 4; i++)
        {
            var s = b.Slice(8 * i, 4);
            int c0 = (s[0] + s[2]) * R3 + (1 << 10), c2 = (s[0] - s[2]) * R3 + (1 << 10), c1 = s[1] * R1 + s[3] * R2, c3 = s[1] * R2 - s[3] * R1;
            s[0] = (short)(c0 + c1 >> 11);
            s[1] = (short)(c2 + c3 >> 11);
            s[2] = (short)(c2 - c3 >> 11);
            s[3] = (short)(c0 - c1 >> 11);
        }
        for (int i = 0; i < 4; i++)
        {
            int c0 = (b[i] + b[16 + i]) * C3 + (1 << 16), c2 = (b[i] - b[16 + i]) * C3 + (1 << 16), c1 = b[8 + i] * C1 + b[24 + i] * C2, c3 = b[8 + i] * C2 - b[24 + i] * C1;
            Put(dest + i, stride, c0 + c1 >> 17, c2 + c3 >> 17, c2 - c3 >> 17, c0 - c1 >> 17);
        }
    }

    // ---------------------------------------------------------------- motion compensation

    /// <summary>size: 0 for 16x16, 1 for 8x8; mode: horizontal + 4 * vertical quarter samples.</summary>
    public void PutVc1MspelPixelsTab(int size, int mode, HPtr<byte> dst, HPtr<byte> src, int stride, int rnd)
    {
        if (size == 0) Mspel(dst, src, stride, mode, rnd, 16, false);
        else Mspel(dst, src, stride, mode, rnd, 8, false);
    }
    public void AvgVc1MspelPixelsTab(int size, int mode, HPtr<byte> dst, HPtr<byte> src, int stride, int rnd)
    {
        if (size == 0) Mspel(dst, src, stride, mode, rnd, 16, true);
        else Mspel(dst, src, stride, mode, rnd, 8, true);
    }

    private interface IMode { static abstract int Value { get; } }
    private struct Mode1 : IMode { public static int Value => 1; }
    private struct Mode2 : IMode { public static int Value => 2; }
    private struct Mode3 : IMode { public static int Value => 3; }

    /// <summary>Coefficients of the four taps, as pairs.</summary>
    private static (Vector256<short> A, Vector256<short> B) Taps(int mode)
    {
        static Vector256<short> K(int a, int b) => Vector256.Create((ushort)a | b << 16).AsInt16();
        return mode switch { 1 => (K(-4, 53), K(18, -3)), 2 => (K(-1, 9), K(9, -1)), _ => (K(-3, 18), K(53, -4)) };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Filter(Vector256<short> a, Vector256<short> b, Vector256<short> c, Vector256<short> d, int mode)
    {
        // no intermediate result leaves the 16-bit range
        if (mode == 1) return b * Vector256.Create((short)53) + c * Vector256.Create((short)18) - (a << 2) - d * Vector256.Create((short)3);
        if (mode == 2) return (b + c) * Vector256.Create((short)9) - a - d;
        return b * Vector256.Create((short)18) + c * Vector256.Create((short)53) - a * Vector256.Create((short)3) - (d << 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Load(byte[] a, int o) => Simd.Widen16(Simd.Load16(a, o));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(byte[] d, int o, Vector128<byte> v, int size, bool avg)
    {
        if (size == 16) Simd.Store16(d, o, avg ? Simd.Average(Simd.Load16(d, o), v) : v);
        else Simd.Store8(d, o, avg ? Simd.Average(Simd.Load8(d, o), v) : v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> LoadN(byte[] a, int o, int size) => size == 16 ? Load(a, o) : Simd.Widen8(Simd.Load8(a, o)).ToVector256();

    private static void Mspel(HPtr<byte> dst, HPtr<byte> src, int stride, int mode, int rnd, int size, bool avg)
    {
        byte[] d = dst.A!, s = src.A!;
        int o = dst.O, i = src.O, h = mode & 3, v = mode >> 2;
        if (mode == 0)
        {
            for (int y = 0; y < size; y++, o += stride, i += stride) Store(d, o, size == 16 ? Simd.Load16(s, i) : Simd.Load8(s, i), size, avg);
            return;
        }
        switch (v == 0 ? h : v)
        {
            case 1: Filtered<Mode1>(d, o, s, i, stride, h, v, rnd, size, avg); break;
            case 2: Filtered<Mode2>(d, o, s, i, stride, h, v, rnd, size, avg); break;
            default: Filtered<Mode3>(d, o, s, i, stride, h, v, rnd, size, avg); break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Filtered<T>(byte[] d, int o, byte[] s, int i, int stride, int h, int v, int rnd, int size, bool avg) where T : struct, IMode
    {
        if (h != 0 && v != 0)
        {
            if (size == 16) Both<T>(d, o, s, i, stride, h, rnd, 16, avg);
            else Both<T>(d, o, s, i, stride, h, rnd, 8, avg);
            return;
        }
        int step = h == 0 ? stride : 1, bias = h == 0 ? 1 - rnd : rnd;
        if (size == 16) Single<T>(d, o, s, i, stride, step, bias, 16, avg);
        else Single<T>(d, o, s, i, stride, step, bias, 8, avg);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Single<T>(byte[] d, int o, byte[] s, int i, int stride, int step, int bias, int size, bool avg) where T : struct, IMode
    {
        int shift = T.Value == 2 ? 4 : 6;
        var round = Vector256.Create((short)((1 << (shift - 1)) - bias));
        for (int y = 0; y < size; y++, o += stride, i += stride)
        {
            var r = Filter(LoadN(s, i - step, size), LoadN(s, i, size), LoadN(s, i + step, size), LoadN(s, i + 2 * step, size), T.Value) + round;
            Store(d, o, Simd.PackUs(T.Value == 2 ? r >> 4 : r >> 6), size, avg);
        }
    }

    private static void Both<T>(byte[] d, int o, byte[] s, int i, int stride, int h, int rnd, int size, bool avg) where T : struct, IMode
    {
        int v = T.Value;
        ReadOnlySpan<byte> shifts = [0, 5, 1, 5];
        int shift = shifts[h] + shifts[v] >> 1;
        var r1 = Vector256.Create((short)((1 << (shift - 1)) + rnd - 1));
        var r2 = Vector256.Create(64 - rnd);
        var (k0, k1) = Taps(h);
        i--;
        Stack32<short> tmpBuf = default;
        Span<short> tmp = tmpBuf;
        for (int y = 0; y < size; y++, o += stride, i += stride)
        {
            // the last lanes of the 8 pixel version are not used, but all are inside of the readable area
            (Filter(Load(s, i - stride), Load(s, i), Load(s, i + stride), Load(s, i + 2 * stride), v) + r1 >> shift).CopyTo(tmp);
            if (size == 16) TailColumns(s, i + 16, stride, v, r1.ToScalar(), shift, tmp[16..]);
            Vector256<short> a = Vector256.Create(tmp), b = Vector256.Create(tmp[1..]), c = Vector256.Create(tmp[2..]), e = Vector256.Create(tmp[3..]);
            var lo = MulAdd(ZipLow(a, b), k0) + MulAdd(ZipLow(c, e), k1) + r2 >> 7;
            var hi = MulAdd(ZipHigh(a, b), k0) + MulAdd(ZipHigh(c, e), k1) + r2 >> 7;
            Store(d, o, Simd.PackUs(Vector128.Narrow(lo.GetLower(), hi.GetLower()), Vector128.Narrow(lo.GetUpper(), hi.GetUpper())), size, avg);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TailColumns(byte[] s, int i, int stride, int v, int round, int shift, Span<short> t)
    {
        var x = Filter(Simd.Widen8(Simd.Load4(s, i - stride)).ToVector256(), Simd.Widen8(Simd.Load4(s, i)).ToVector256(), Simd.Widen8(Simd.Load4(s, i + stride)).ToVector256(), Simd.Widen8(Simd.Load4(s, i + 2 * stride)).ToVector256(), v);
        (x + Vector256.Create((short)round) >> shift).CopyTo(t);
    }

    // within 128-bit lanes
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> ZipLow(Vector256<short> a, Vector256<short> b) => Avx2.IsSupported ? Avx2.UnpackLow(a, b)
        : Vector256.Create(Simd.ZipLow(a.GetLower(), b.GetLower()), Simd.ZipLow(a.GetUpper(), b.GetUpper()));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> ZipHigh(Vector256<short> a, Vector256<short> b) => Avx2.IsSupported ? Avx2.UnpackHigh(a, b)
        : Vector256.Create(Simd.ZipHigh(a.GetLower(), b.GetLower()), Simd.ZipHigh(a.GetUpper(), b.GetUpper()));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> MulAdd(Vector256<short> a, Vector256<short> b) => Avx2.IsSupported ? Avx2.MultiplyAddAdjacent(a, b)
        : Vector256.Create(Simd.MulAddPairs(a.GetLower(), b.GetLower()), Simd.MulAddPairs(a.GetUpper(), b.GetUpper()));

    /// <summary>size: 0 for a width of 8, 1 for 4.</summary>
    public void PutNoRndVc1ChromaPixelsTab(int size, HPtr<byte> dst, HPtr<byte> src, int stride, int h, int x, int y) => H264Chroma.Mc(dst, src, stride, h, x, y, 8 >> size, 28, false);
    public void AvgNoRndVc1ChromaPixelsTab(int size, HPtr<byte> dst, HPtr<byte> src, int stride, int h, int x, int y) => H264Chroma.Mc(dst, src, stride, h, x, y, 8 >> size, 28, true);

    // ---------------------------------------------------------------- sprites

    public void SpriteH(HPtr<byte> dst, HPtr<byte> src, int offset, int advance, int count)
    {
        for (int i = 0; i < count; i++, offset += advance)
        {
            int a = src[offset >> 16], b = src[(offset >> 16) + 1];
            dst[i] = (byte)(a + ((b - a) * (offset & 0xFFFF) >> 16));
        }
    }

    public void SpriteVSingle(HPtr<byte> dst, HPtr<byte> a, HPtr<byte> b, int offset, int width)
    {
        for (int i = 0; i < width; i++) dst[i] = (byte)Mix(a[i], b[i], offset);
    }
    public void SpriteVDoubleNoscale(HPtr<byte> dst, HPtr<byte> s1, HPtr<byte> s2, int alpha, int width) => SpriteVSingle(dst, s1, s2, alpha, width);
    public void SpriteVDoubleOnescale(HPtr<byte> dst, HPtr<byte> a1, HPtr<byte> b1, int offset1, HPtr<byte> s2, int alpha, int width)
    {
        for (int i = 0; i < width; i++) dst[i] = (byte)Mix(Mix(a1[i], b1[i], offset1), s2[i], alpha);
    }
    public void SpriteVDoubleTwoscale(HPtr<byte> dst, HPtr<byte> a1, HPtr<byte> b1, int offset1, HPtr<byte> a2, HPtr<byte> b2, int offset2, int alpha, int width)
    {
        for (int i = 0; i < width; i++) dst[i] = (byte)Mix(Mix(a1[i], b1[i], offset1), Mix(a2[i], b2[i], offset2), alpha);
    }
    private static int Mix(int a, int b, int f) => a + ((b - a) * f >> 16);
}
