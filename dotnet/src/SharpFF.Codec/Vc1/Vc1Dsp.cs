// Port of libavcodec/vc1dsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.CPort;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Mpeg4;
using static SharpFF.Codec.CPort.Lib;

namespace SharpFF.Codec.Vc1;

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
        if (Avx2.IsSupported) { Transform8x8(b); return; }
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

    // The AVX2 versions keep the columns 0-3 of a row in the lower lane and 4-7 in the upper one, and rows as pairs of interleaved samples.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> K2(short a, short b) => Vector256.Create((ushort)a | b << 16).AsInt16();

    /// <summary>The butterflies of the 8 point transform for eight columns; a: rows 0 and 4, b: 2 and 6, c: 1 and 3, d: 5 and 7.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass8(Vector256<short> a, Vector256<short> b, Vector256<short> c, Vector256<short> d, int round,
        out Vector256<int> t5, out Vector256<int> t6, out Vector256<int> t7, out Vector256<int> t8, out Vector256<int> t1, out Vector256<int> t2, out Vector256<int> t3, out Vector256<int> t4)
    {
        var rnd = Vector256.Create(round);
        var e1 = MulAdd(a, K2(12, 12)) + rnd;
        var e2 = MulAdd(a, K2(12, -12)) + rnd;
        var e3 = MulAdd(b, K2(16, 6));
        var e4 = MulAdd(b, K2(6, -16));
        t5 = e1 + e3;
        t6 = e2 + e4;
        t7 = e2 - e4;
        t8 = e1 - e3;
        t1 = MulAdd(c, K2(16, 15)) + MulAdd(d, K2(9, 4));
        t2 = MulAdd(c, K2(15, -4)) - MulAdd(d, K2(16, 9));
        t3 = MulAdd(c, K2(9, -16)) + MulAdd(d, K2(4, 15));
        t4 = MulAdd(c, K2(4, -9)) + MulAdd(d, K2(15, -16));
    }

    /// <summary>The low halves of a >> shift and b >> shift, interleaved.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Pair(Vector256<int> a, Vector256<int> b, [ConstantExpected] int shift) => Avx2.Blend((a >> shift).AsInt16(), (b << (16 - shift)).AsInt16(), 0xAA);

    /// <summary>Turns four pairs of rows into the rows 0 and 4, 1 and 5, 2 and 6, 3 and 7 of the transposed block, one per lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2, ref Vector256<short> r3)
    {
        Vector256<long> t0 = Avx2.UnpackLow(r0.AsInt32(), r1.AsInt32()).AsInt64(), t1 = Avx2.UnpackHigh(r0.AsInt32(), r1.AsInt32()).AsInt64();
        Vector256<long> t2 = Avx2.UnpackLow(r2.AsInt32(), r3.AsInt32()).AsInt64(), t3 = Avx2.UnpackHigh(r2.AsInt32(), r3.AsInt32()).AsInt64();
        r0 = Avx2.UnpackLow(t0, t2).AsInt16();
        r1 = Avx2.UnpackHigh(t0, t2).AsInt16();
        r2 = Avx2.UnpackLow(t1, t3).AsInt16();
        r3 = Avx2.UnpackHigh(t1, t3).AsInt16();
    }

    /// <summary>Interleaves the two rows of a pair of lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> ZipLanes(Vector256<short> v) => Avx2.Shuffle(Avx2.Permute4x64(v.AsInt64(), 0xD8).AsByte(),
        Vector256.Create((byte)0, 1, 8, 9, 2, 3, 10, 11, 4, 5, 12, 13, 6, 7, 14, 15, 0, 1, 8, 9, 2, 3, 10, 11, 4, 5, 12, 13, 6, 7, 14, 15)).AsInt16();

    /// <summary>The results of a second pass, one row per lane. They always fit into 16 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Rows(Vector256<int> a, Vector256<int> b) => Avx2.Permute4x64(Avx2.PackSignedSaturate(a >> 7, b >> 7).AsInt64(), 0xD8).AsInt16();

    /// <summary>The 8 point transform of the four vectors x with 4 results each, before the shift.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Eight(Vector128<short> x0, Vector128<short> x1, Vector128<short> x2, Vector128<short> x3, int round,
        out Vector128<int> o0, out Vector128<int> o1, out Vector128<int> o2, out Vector128<int> o3, out Vector128<int> o4, out Vector128<int> o5, out Vector128<int> o6, out Vector128<int> o7)
    {
        var order = Vector128.Create((byte)0, 1, 8, 9, 4, 5, 12, 13, 2, 3, 6, 7, 10, 11, 14, 15);
        Vector128<int> a = Ssse3.Shuffle(x0.AsByte(), order).AsInt32(), b = Ssse3.Shuffle(x1.AsByte(), order).AsInt32(), c = Ssse3.Shuffle(x2.AsByte(), order).AsInt32(), d = Ssse3.Shuffle(x3.AsByte(), order).AsInt32();
        Simd.Transpose4(ref a, ref b, ref c, ref d);
        Vector128<short> p = a.AsInt16(), q = b.AsInt16(), r = c.AsInt16(), t = d.AsInt16();
        var rnd = Vector128.Create(round);
        Vector128<int> e1 = Simd.MulAddPairs(p, K(12, 12)) + rnd, e2 = Simd.MulAddPairs(p, K(12, -12)) + rnd, e3 = Simd.MulAddPairs(q, K(16, 6)), e4 = Simd.MulAddPairs(q, K(6, -16));
        Vector128<int> t5 = e1 + e3, t6 = e2 + e4, t7 = e2 - e4, t8 = e1 - e3;
        var t1 = Simd.MulAddPairs(r, K(16, 15)) + Simd.MulAddPairs(t, K(9, 4));
        var t2 = Simd.MulAddPairs(r, K(15, -4)) - Simd.MulAddPairs(t, K(16, 9));
        var t3 = Simd.MulAddPairs(r, K(9, -16)) + Simd.MulAddPairs(t, K(4, 15));
        var t4 = Simd.MulAddPairs(r, K(4, -9)) + Simd.MulAddPairs(t, K(15, -16));
        (o0, o1, o2, o3) = (t5 + t1, t6 + t2, t7 + t3, t8 + t4);
        (o4, o5, o6, o7) = (t8 - t4, t7 - t3, t6 - t2, t5 - t1);
    }

    /// <summary>The 4 point transform of eight vectors, before the shift. Each lane of p and q has two of them, in the order 0, 2, 1, 3.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Four(Vector256<short> p, Vector256<short> q, int round, out Vector256<int> o0, out Vector256<int> o1, out Vector256<int> o2, out Vector256<int> o3)
    {
        var even = Avx.Shuffle(p.AsSingle(), q.AsSingle(), 0x88).AsInt16();
        var odd = Avx.Shuffle(p.AsSingle(), q.AsSingle(), 0xDD).AsInt16();
        var rnd = Vector256.Create(round);
        Vector256<int> t1 = MulAdd(even, K2(17, 17)) + rnd, t2 = MulAdd(even, K2(17, -17)) + rnd, t3 = MulAdd(odd, K2(22, 10)), t4 = MulAdd(odd, K2(-10, 22));
        o0 = t1 + t3;
        o1 = t2 - t4;
        o2 = t2 + t4;
        o3 = t1 - t3;
    }

    private static void Transform8x4(byte[] d, int o, int stride, Span<short> b)
    {
        Eight(Vector128.Create<short>(b[..8]), Vector128.Create<short>(b.Slice(8, 8)), Vector128.Create<short>(b.Slice(16, 8)), Vector128.Create<short>(b.Slice(24, 8)), 4,
            out var o0, out var o1, out var o2, out var o3, out var o4, out var o5, out var o6, out var o7);
        // interleaved columns with the rows 0, 1, 2, 3 to columns with the rows 0, 2, 1, 3
        var order = Vector256.Create((byte)0, 1, 8, 9, 4, 5, 12, 13, 2, 3, 10, 11, 6, 7, 14, 15, 0, 1, 8, 9, 4, 5, 12, 13, 2, 3, 10, 11, 6, 7, 14, 15);
        var p = Avx2.Shuffle(Pair(Vector256.Create(o0, o4), Vector256.Create(o1, o5), 3).AsByte(), order).AsInt16();
        var q = Avx2.Shuffle(Pair(Vector256.Create(o2, o6), Vector256.Create(o3, o7), 3).AsByte(), order).AsInt16();
        Four(p, q, 64, out var r0, out var r1, out var r2, out var r3);
        Add8x2(d, o, stride, Rows(r0, r1));
        Add8x2(d, o + 2 * stride, stride, Rows(r2, r3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add8x2(byte[] d, int o, int stride, Vector256<short> v)
    {
        var x = Simd.PackUs(Simd.AddSaturate(Row2(d, o, d, o + stride), v)).AsUInt64();
        BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(d, o, 8), x.ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(d, o + stride, 8), x[1]);
    }

    /// <summary>Adds the low halves of the rows, which are 32 bits wide.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add4x4(byte[] d, int o, int stride, Vector128<int> r0, Vector128<int> r1, Vector128<int> r2, Vector128<int> r3)
    {
        var x = Vector128.Create(BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(d, o, 4)), BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(d, o + stride, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(d, o + 2 * stride, 4)), BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(d, o + 3 * stride, 4))).AsByte();
        var a = Simd.AddSaturate(Vector128.WidenLower(x).AsInt16(), Simd.PackSs(r0 >> 7, r1 >> 7));
        var b = Simd.AddSaturate(Vector128.WidenUpper(x).AsInt16(), Simd.PackSs(r2 >> 7, r3 >> 7));
        var y = Simd.PackUs(a, b).AsUInt32();
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(d, o, 4), y.ToScalar());
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(d, o + stride, 4), y[1]);
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(d, o + 2 * stride, 4), y[2]);
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(d, o + 3 * stride, 4), y[3]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Quads(ReadOnlySpan<short> b, int o, int k) => Vector128.Create(Vector64.Create(b.Slice(o, 4)), Vector64.Create(b.Slice(k, 4)));

    private static void Transform4x8(byte[] d, int o, int stride, ReadOnlySpan<short> b)
    {
        var order = Vector256.Create((byte)0, 1, 4, 5, 2, 3, 6, 7, 8, 9, 12, 13, 10, 11, 14, 15, 0, 1, 4, 5, 2, 3, 6, 7, 8, 9, 12, 13, 10, 11, 14, 15);
        var p = Avx2.Shuffle(Vector256.Create(Quads(b, 0, 8), Quads(b, 32, 40)).AsByte(), order).AsInt16();
        var q = Avx2.Shuffle(Vector256.Create(Quads(b, 16, 24), Quads(b, 48, 56)).AsByte(), order).AsInt16();
        Four(p, q, 4, out var c0, out var c1, out var c2, out var c3);
        Eight(Column(c0), Column(c1), Column(c2), Column(c3), 64, out var o0, out var o1, out var o2, out var o3, out var o4, out var o5, out var o6, out var o7);
        var one = Vector128<int>.One;
        Add4x4(d, o, stride, o0, o1, o2, o3);
        Add4x4(d, o + 4 * stride, stride, o4 + one, o5 + one, o6 + one, o7 + one);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<short> Column(Vector256<int> v) => Vector128.Narrow(v.GetLower() >> 3, v.GetUpper() >> 3);
    }

    /// <summary>The first pass; the rows are those of <see cref="Transpose"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Rows8(ref Vector256<short> r04, ref Vector256<short> r15, ref Vector256<short> r26, ref Vector256<short> r37)
    {
        Vector256<short> lo = Avx2.UnpackLow(r15, r37), hi = Avx2.UnpackHigh(r15, r37);
        Pass8(ZipLanes(r04), ZipLanes(r26), Avx2.Permute2x128(lo, hi, 0x20), Avx2.Permute2x128(lo, hi, 0x31), 4,
            out var t5, out var t6, out var t7, out var t8, out var t1, out var t2, out var t3, out var t4);
        r04 = Pair(t5 + t1, t6 + t2, 3);
        r15 = Pair(t7 + t3, t8 + t4, 3);
        r26 = Pair(t8 - t4, t7 - t3, 3);
        r37 = Pair(t6 - t2, t5 - t1, 3);
        Transpose(ref r04, ref r15, ref r26, ref r37);
    }

    private static void Transform8x8(Span<short> b)
    {
        Vector256<short> r01 = Vector256.Create<short>(b[..16]), r23 = Vector256.Create<short>(b.Slice(16, 16)), r45 = Vector256.Create<short>(b.Slice(32, 16)), r67 = Vector256.Create<short>(b.Slice(48, 16));
        Vector256<short> r04 = Avx2.Permute2x128(r01, r45, 0x20), r15 = Avx2.Permute2x128(r01, r45, 0x31), r26 = Avx2.Permute2x128(r23, r67, 0x20), r37 = Avx2.Permute2x128(r23, r67, 0x31);
        Rows8(ref r04, ref r15, ref r26, ref r37);
        Vector256<short> lo = Avx2.UnpackLow(r15, r37), hi = Avx2.UnpackHigh(r15, r37);
        Pass8(ZipLanes(r04), ZipLanes(r26), Avx2.Permute2x128(lo, hi, 0x20), Avx2.Permute2x128(lo, hi, 0x31), 64,
            out var t5, out var t6, out var t7, out var t8, out var t1, out var t2, out var t3, out var t4);
        var one = Vector256<int>.One;
        Rows(t5 + t1, t6 + t2).CopyTo(b[..16]);
        Rows(t7 + t3, t8 + t4).CopyTo(b.Slice(16, 16));
        Rows(t8 - t4 + one, t7 - t3 + one).CopyTo(b.Slice(32, 16));
        Rows(t6 - t2 + one, t5 - t1 + one).CopyTo(b.Slice(48, 16));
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
        if (Avx2.IsSupported) { Transform8x4(dest.A!, dest.O, stride, b); return; }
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
        if (Avx2.IsSupported) { Transform4x8(dest.A!, dest.O, stride, b); return; }
        static Vector128<short> L(Span<short> b, int o) => Vector128.Create(Vector64.Create<short>(b.Slice(o, 4)), Vector64<short>.Zero);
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
        Pass(Quads(b, 0, 8), Quads(b, 16, 24), 4, out var c0, out var c1, out var c2, out var c3);
        Pass(Vector128.Narrow(c0 >> 3, c1 >> 3), Vector128.Narrow(c2 >> 3, c3 >> 3), 64, out var r0, out var r1, out var r2, out var r3);
        Add4x4(dest.A!, dest.O, stride, r0, r1, r2, r3);

        // four vectors, two in each argument
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Pass(Vector128<short> x, Vector128<short> y, int round, out Vector128<int> o0, out Vector128<int> o1, out Vector128<int> o2, out Vector128<int> o3)
        {
            Vector128<int> p = Swap(x), q = Swap(y), zl = Simd.ZipLow(p, q), zh = Simd.ZipHigh(p, q);
            Vector128<short> even = Simd.ZipLow(zl, zh).AsInt16(), odd = Simd.ZipHigh(zl, zh).AsInt16();
            var rnd = Vector128.Create(round);
            Vector128<int> t1 = Simd.MulAddPairs(even, K(17, 17)) + rnd, t2 = Simd.MulAddPairs(even, K(17, -17)) + rnd, t3 = Simd.MulAddPairs(odd, K(22, 10)), t4 = Simd.MulAddPairs(odd, K(-10, 22));
            o0 = t1 + t3;
            o1 = t2 - t4;
            o2 = t2 + t4;
            o3 = t1 - t3;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<int> Swap(Vector128<short> v) => Vector128.Shuffle(v, Vector128.Create((short)0, 2, 1, 3, 4, 6, 5, 7)).AsInt32();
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
        if (size == 16)
        {
            if (v == 0) Horizontal16<T>(d, o, s, i, stride, rnd, avg);
            else if (h == 0) Vertical16<T>(d, o, s, i, stride, 1 - rnd, avg);
            else Both16<T>(d, o, s, i, stride, h, rnd, avg);
        }
        else
        {
            if (v == 0) Horizontal8<T>(d, o, s, i, stride, rnd, avg);
            else if (h == 0) Vertical8<T>(d, o, s, i, stride, 1 - rnd, avg);
            else Both8<T>(d, o, s, i, stride, h, rnd, avg);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Filter(Vector128<short> a, Vector128<short> b, Vector128<short> c, Vector128<short> d, int mode)
    {
        if (mode == 1) return b * Vector128.Create((short)53) + c * Vector128.Create((short)18) - (a << 2) - d * Vector128.Create((short)3);
        if (mode == 2) return (b + c) * Vector128.Create((short)9) - a - d;
        return b * Vector128.Create((short)18) + c * Vector128.Create((short)53) - a * Vector128.Create((short)3) - (d << 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Round(int mode, int bias) => (mode == 2 ? 8 : 32) - bias;

    private static void Vertical8<T>(byte[] d, int o, byte[] s, int i, int stride, int bias, bool avg) where T : struct, IMode
    {
        var round = Vector128.Create((short)Round(T.Value, bias));
        Vector128<short> a = Row(s, i - stride), b = Row(s, i), c = Row(s, i + stride);
        i += 2 * stride;
        for (int y = 0; y < 8; y++, o += stride, i += stride)
        {
            var e = Row(s, i);
            var r = Filter(a, b, c, e, T.Value) + round;
            r = T.Value == 2 ? r >> 4 : r >> 6;
            Store(d, o, Simd.PackUs(r, r), 8, avg);
            (a, b, c) = (b, c, e);
        }
    }

    private static void Vertical16<T>(byte[] d, int o, byte[] s, int i, int stride, int bias, bool avg) where T : struct, IMode
    {
        var round = Vector256.Create((short)Round(T.Value, bias));
        Vector256<short> a = Load(s, i - stride), b = Load(s, i), c = Load(s, i + stride);
        i += 2 * stride;
        for (int y = 0; y < 16; y++, o += stride, i += stride)
        {
            var e = Load(s, i);
            var r = Filter(a, b, c, e, T.Value) + round;
            Store(d, o, Simd.PackUs(T.Value == 2 ? r >> 4 : r >> 6), 16, avg);
            (a, b, c) = (b, c, e);
        }
    }

    private static void Horizontal8<T>(byte[] d, int o, byte[] s, int i, int stride, int bias, bool avg) where T : struct, IMode
    {
        var round = Vector128.Create((short)Round(T.Value, bias));
        for (int y = 0; y < 8; y++, o += stride, i += stride)
        {
            // the last bytes are not used, but all are inside of the readable area
            var x = Load(s, i - 1);
            Vector128<short> lo = x.GetLower(), hi = x.GetUpper();
            var r = Filter(lo, Align(hi, lo, 2), Align(hi, lo, 4), Align(hi, lo, 6), T.Value) + round;
            r = T.Value == 2 ? r >> 4 : r >> 6;
            Store(d, o, Simd.PackUs(r, r), 8, avg);
        }
    }

    private static void Horizontal16<T>(byte[] d, int o, byte[] s, int i, int stride, int bias, bool avg) where T : struct, IMode
    {
        var round = Vector256.Create((short)Round(T.Value, bias));
        for (int y = 0; y < 16; y++, o += stride, i += stride)
        {
            var r = Filter(Load(s, i - 1), Load(s, i), Load(s, i + 1), Load(s, i + 2), T.Value) + round;
            Store(d, o, Simd.PackUs(T.Value == 2 ? r >> 4 : r >> 6), 16, avg);
        }
    }

    /// <summary>Shift and rounding constant of the first pass, which is vertical.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FirstShift(int h, int v) => (h == 2 ? 1 : 5) + (v == 2 ? 1 : 5) >> 1;

    private static void Both8<T>(byte[] d, int o, byte[] s, int i, int stride, int h, int rnd, bool avg) where T : struct, IMode
    {
        int shift = FirstShift(h, T.Value);
        var r1 = Vector256.Create((short)((1 << (shift - 1)) + rnd - 1));
        var r2 = Vector128.Create(64 - rnd);
        var taps = Taps(h);
        Vector128<short> k0 = taps.A.GetLower(), k1 = taps.B.GetLower();
        i--;
        // the last lanes are not used, but all are inside of the readable area
        Vector256<short> p0 = Load(s, i - stride), p1 = Load(s, i), p2 = Load(s, i + stride);
        i += 2 * stride;
        for (int y = 0; y < 8; y++, o += stride, i += stride)
        {
            var p3 = Load(s, i);
            var x = Filter(p0, p1, p2, p3, T.Value) + r1 >> shift;
            (p0, p1, p2) = (p1, p2, p3);
            Vector128<short> a = x.GetLower(), hi = x.GetUpper(), b = Align(hi, a, 2), c = Align(hi, a, 4), e = Align(hi, a, 6);
            var u = Simd.MulAddPairs(Simd.ZipLow(a, b), k0) + Simd.MulAddPairs(Simd.ZipLow(c, e), k1) + r2 >> 7;
            var w = Simd.MulAddPairs(Simd.ZipHigh(a, b), k0) + Simd.MulAddPairs(Simd.ZipHigh(c, e), k1) + r2 >> 7;
            var r = Simd.PackSs(u, w);
            Store(d, o, Simd.PackUs(r, r), 8, avg);
        }
    }

    private static void Both16<T>(byte[] d, int o, byte[] s, int i, int stride, int h, int rnd, bool avg) where T : struct, IMode
    {
        int shift = FirstShift(h, T.Value);
        var r1 = Vector256.Create((short)((1 << (shift - 1)) + rnd - 1));
        var r2 = Vector256.Create(64 - rnd);
        var (k0, k1) = Taps(h);
        i--;
        Vector256<short> p0 = Load(s, i - stride), p1 = Load(s, i), p2 = Load(s, i + stride);
        // the last three columns
        Vector128<short> q0 = Simd.Widen8(Simd.Load4(s, i + 16 - stride)), q1 = Simd.Widen8(Simd.Load4(s, i + 16)), q2 = Simd.Widen8(Simd.Load4(s, i + 16 + stride));
        i += 2 * stride;
        for (int y = 0; y < 16; y++, o += stride, i += stride)
        {
            var p3 = Load(s, i);
            var q3 = Simd.Widen8(Simd.Load4(s, i + 16));
            var a = Filter(p0, p1, p2, p3, T.Value) + r1 >> shift;
            var tail = Filter(q0, q1, q2, q3, T.Value) + r1.GetLower() >> shift;
            (p0, p1, p2) = (p1, p2, p3);
            (q0, q1, q2) = (q1, q2, q3);
            var next = Avx2.IsSupported ? Avx2.Permute2x128(a, tail.ToVector256(), 0x21) : Vector256.Create(a.GetUpper(), tail);
            Vector256<short> b = Align(next, a, 2), c = Align(next, a, 4), e = Align(next, a, 6);
            var lo = MulAdd(ZipLow(a, b), k0) + MulAdd(ZipLow(c, e), k1) + r2 >> 7;
            var hi = MulAdd(ZipHigh(a, b), k0) + MulAdd(ZipHigh(c, e), k1) + r2 >> 7;
            var r = Avx2.IsSupported ? Avx2.PackSignedSaturate(lo, hi) : Vector256.Create(Simd.PackSs(lo.GetLower(), hi.GetLower()), Simd.PackSs(lo.GetUpper(), hi.GetUpper()));
            Store(d, o, Simd.PackUs(r), 16, avg);
        }
    }

    /// <summary>Eight of the samples of lo and hi, starting with byte n.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Align(Vector128<short> hi, Vector128<short> lo, [ConstantExpected] byte n)
    {
        if (Ssse3.IsSupported) return Ssse3.AlignRight(hi, lo, n);
        var at = Vector128.Create((ushort)0, 1, 2, 3, 4, 5, 6, 7) + Vector128.Create((ushort)(n / 2));
        return Vector128.Shuffle(lo, at.AsInt16()) | Vector128.Shuffle(hi, (at - Vector128.Create((ushort)8)).AsInt16());
    }

    /// <summary>The same for each lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Align(Vector256<short> hi, Vector256<short> lo, [ConstantExpected] byte n) =>
        Avx2.IsSupported ? Avx2.AlignRight(hi, lo, n) : Vector256.Create(Align(hi.GetLower(), lo.GetLower(), n), Align(hi.GetUpper(), lo.GetUpper(), n));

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
