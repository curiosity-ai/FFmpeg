// SIMD versions of the luma deblocking and the LMCS mapping in VvcDspFilter.cs, port of libavcodec/vvc/filter_template.c and
// libavcodec/h26x/h2656_deblock_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.CPort;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.Vvc;

/// <summary>The piecewise linear LMCS mapping of 10 bit samples in the form that the AVX-512 code needs.</summary>
internal sealed class LmcsCurve
{
    /// <summary>The piece of the first sample of every block of 16 samples.</summary>
    public readonly short[] First = new short[64];
    /// <summary>For each piece: the first sample after it, the start of its input and of its output, the slope. Twice 16 values.</summary>
    public readonly short[] Next = new short[32], In = new short[32], Out = new short[32], Scale = new short[32];
    public bool Valid;
    /// <summary>For every block of 64 samples: the piece of its first sample and the first samples of up to two pieces that start in it.</summary>
    public readonly short[] First64 = new short[16], Start1 = new short[16], Start2 = new short[16];
    public bool Valid64;
    /// <summary>The same relative to the block, 64 without such a piece.</summary>
    public readonly short[] Offset1 = new short[16], Offset2 = new short[16];
    /// <summary>What the arithmetic can leave out: every block of 64 samples is one piece, or none has more than two; piece i starts at 64 * i in the output; no result needs clipping.</summary>
    public bool Even, Two, EvenOut, InRange;

    public void Set(ReadOnlySpan<ushort> lut, ReadOnlySpan<uint> starts, ReadOnlySpan<uint> input, ReadOnlySpan<uint> output, ReadOnlySpan<ushort> scale)
    {
        for (int i = 0; i < 32; i++)
        {
            int k = i & 15;
            Next[i] = k < 15 ? (short)starts[k + 1] : short.MaxValue;
            (In[i], Out[i], Scale[i]) = ((short)input[k], (short)output[k], (short)scale[k]);
        }
        for (int b = 0, i = 0; b < 64; b++)
        {
            while (i < 15 && 16 * b >= Next[i]) i++;
            First[b] = (short)i;
        }
        // more than one piece may start in a block, and the arithmetic has only 16 bits: use it where it gives the table
        Valid = true;
        for (int x = 0; x < 1024 && Valid; x++)
        {
            int i = First[x >> 4];
            if (x >= Next[i]) i++;
            int d = (short)((x - In[i]) << 4), v = (short)((d * Scale[i] + 0x4000) >> 15) + Out[i];
            Valid = Math.Clamp(v, 0, 1023) == lut[x];
        }
        for (int b = 0, i = 0; b < 16; b++)
        {
            while (i < 15 && 64 * b >= Next[i]) i++;
            First64[b] = (short)i;
            Start1[b] = Next[i];
            Start2[b] = i < 15 ? Next[i + 1] : short.MaxValue;
        }
        (Even, Two, EvenOut, InRange) = (true, true, true, true);
        for (int b = 0; b < 16; b++)
        {
            Offset1[b] = (short)Math.Clamp(Start1[b] - 64 * b, 0, 64);
            Offset2[b] = (short)Math.Clamp(Start2[b] - 64 * b, 0, 64);
            Two &= Offset2[b] == 64;
            EvenOut &= Out[b] == 64 * b;
        }
        for (int b = 0; b < 16; b++) Even &= First64[b] == b && In[b] == 64 * b && Start1[b] >= 64 * (b + 1);
        Valid64 = true;
        for (int x = 0; x < 1024 && Valid64; x++)
        {
            int b = x >> 6, i = First64[b] + (x >= Start1[b] ? 1 : 0) + (x >= Start2[b] ? 1 : 0);
            if (i > 15)
            {
                Valid64 = false;
                break;
            }
            int d = (short)((x - In[i]) << 4), v = (short)((d * Scale[i] + 0x4000) >> 15) + Out[i];
            Valid64 = Math.Clamp(v, 0, 1023) == lut[x];
            InRange &= v is >= 0 and <= 1023;
        }
    }
}

internal sealed partial class VvcDsp<P>
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LmcsAvx512(byte[] a, int o, int stride, int width, int height, LmcsCurve c)
    {
        Vector512<short> f0 = Vector512.Create(c.First, 0), f1 = Vector512.Create(c.First, 32), one = Vector512<short>.One;
        Vector512<short> next = Vector512.Create(c.Next), from = Vector512.Create(c.In), to = Vector512.Create(c.Out), scale = Vector512.Create(c.Scale);
        var max = Vector512.Create((short)1023);
        var index = Vector512.Create((short)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31);
        for (int y = 0; y < height; y++, o += stride)
            for (int x = 0; x < width; x += 32)
            {
                var span = new Span<byte>(a, o + 2 * x, 64);
                var v = Vector512.Create((ReadOnlySpan<byte>)span).AsInt16();
                var i = Avx512BW.PermuteVar32x16x2(f0, v >>> 4, f1);
                i -= Vector512.GreaterThanOrEqual(v, Avx512BW.PermuteVar32x16(next, i));
                var r = Avx512BW.MultiplyHighRoundScale((v - Avx512BW.PermuteVar32x16(from, i)) << 4, Avx512BW.PermuteVar32x16(scale, i)) + Avx512BW.PermuteVar32x16(to, i);
                r = Vector512.Min(Vector512.Max(r, Vector512<short>.Zero), max);
                if (width - x < 32) r = Vector512.ConditionalSelect(Vector512.LessThan(index, Vector512.Create((short)(width - x))), r, v);
                r.AsByte().CopyTo(span);
            }
    }

    /// <summary>A table of 16 values for byte shuffles: the low bytes and the high bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector256<byte> Low, Vector256<byte> High) ByteTables(short[] t)
    {
        var v = Vector256.Create(new ReadOnlySpan<short>(t, 0, 16)).AsUInt16();
        Vector128<byte> l = Vector128.Narrow(v.GetLower() & Vector128.Create((ushort)255), v.GetUpper() & Vector128.Create((ushort)255));
        Vector128<byte> h = Vector128.Narrow(v.GetLower() >>> 8, v.GetUpper() >>> 8);
        return (Vector256.Create(l, l), Vector256.Create(h, h));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> LookUp((Vector256<byte> Low, Vector256<byte> High) t, Vector256<byte> low, Vector256<byte> high) =>
        (Avx2.Shuffle(t.Low, low) | Avx2.Shuffle(t.High, high)).AsInt16();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LmcsAvx2(byte[] a, int o, int stride, int width, int height, LmcsCurve c, bool halves)
    {
        // these make the other byte of every sample zero
        Vector256<short> noHigh = Vector256.Create(unchecked((short)0x8000)), noLow = Vector256.Create((short)0x80);
        var rest = Vector256.Create((short)63);
        bool even = c.Even, two = c.Two, evenOut = c.EvenOut, inRange = c.InRange;
        Vector256<byte> first = ByteTables(c.First64).Low, start1 = ByteTables(c.Offset1).Low, start2 = ByteTables(c.Offset2).Low;
        var (from, to, scale) = (ByteTables(c.In), ByteTables(c.Out), ByteTables(c.Scale));
        for (int y = 0; y < height; y++, o += stride)
        {
            var row = new Span<byte>(a, o, 2 * width);
            for (int x = 0; x < width; x += 16)
            {
                // in halves: predictions of blocks of 8 samples have often just been written there, which a larger load would have to wait for
                Vector256<short> v;
                if (halves || row.Length < 32) v = Vector256.Create(LoadHalf(a, o + 2 * x), width - x > 8 ? LoadHalf(a, o + 2 * x + 16) : default);
                else v = Vector256.Create((ReadOnlySpan<byte>)row).AsInt16();
                Vector256<short> i = v >>> 6, d = v & rest;
                if (!even)
                {
                    var b = (i | noHigh).AsByte();
                    i = Avx2.Shuffle(first, b).AsInt16() - Vector256.GreaterThanOrEqual(d, Avx2.Shuffle(start1, b).AsInt16());
                    if (!two) i -= Vector256.GreaterThanOrEqual(d, Avx2.Shuffle(start2, b).AsInt16());
                }
                Vector256<byte> l = (i | noHigh).AsByte(), h = (i << 8 | noLow).AsByte();
                if (!even) d = v - LookUp(from, l, h);
                v = Avx2.MultiplyHighRoundScale(d << 4, LookUp(scale, l, h)) + (evenOut ? i << 6 : LookUp(to, l, h));
                if (row.Length < 32)
                {
                    StoreClipped(a, o + 2 * x, v, width - x);
                    break;
                }
                if (!inRange) v = Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), Vector256.Create((short)1023));
                v.AsByte().CopyTo(row);
                row = row[32..];
            }
        }
    }

    // ------------------------------------------------------------------ luma deblocking, 4 lines at a time

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Row8(byte[] a, int o) => P.Size == 1 ? Vector128.WidenLower(Simd.Load8(a, o)).AsInt16() : Simd.Load16(a, o).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Low32(Vector128<int> v) => Vector128.WidenLower(v.AsUInt16()).AsInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> High32(Vector128<int> v) => Vector128.WidenUpper(v.AsUInt16()).AsInt32();

    /// <summary>8 samples of 4 rows as 8 columns.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadColumns(byte[] a, int o, int stride, out Vector128<int> c0, out Vector128<int> c1, out Vector128<int> c2, out Vector128<int> c3,
        out Vector128<int> c4, out Vector128<int> c5, out Vector128<int> c6, out Vector128<int> c7)
    {
        Vector128<short> r0 = Row8(a, o), r1 = Row8(a, o + stride), r2 = Row8(a, o + 2 * stride), r3 = Row8(a, o + 3 * stride);
        Vector128<int> t0 = Sse2.UnpackLow(r0, r1).AsInt32(), t1 = Sse2.UnpackLow(r2, r3).AsInt32(), t2 = Sse2.UnpackHigh(r0, r1).AsInt32(), t3 = Sse2.UnpackHigh(r2, r3).AsInt32();
        Vector128<int> a01 = Sse2.UnpackLow(t0, t1), a23 = Sse2.UnpackHigh(t0, t1), a45 = Sse2.UnpackLow(t2, t3), a67 = Sse2.UnpackHigh(t2, t3);
        (c0, c1, c2, c3) = (Low32(a01), High32(a01), Low32(a23), High32(a23));
        (c4, c5, c6, c7) = (Low32(a45), High32(a45), Low32(a67), High32(a67));
    }

    /// <summary>The reverse.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreColumns(byte[] a, int o, int stride, Vector128<int> c0, Vector128<int> c1, Vector128<int> c2, Vector128<int> c3,
        Vector128<int> c4, Vector128<int> c5, Vector128<int> c6, Vector128<int> c7)
    {
        Vector128<short> a01 = Sse41.PackUnsignedSaturate(c0, c1).AsInt16(), a23 = Sse41.PackUnsignedSaturate(c2, c3).AsInt16();
        Vector128<short> a45 = Sse41.PackUnsignedSaturate(c4, c5).AsInt16(), a67 = Sse41.PackUnsignedSaturate(c6, c7).AsInt16();
        Vector128<int> x0 = Zip(a01), x1 = Zip(a23), x2 = Zip(a45), x3 = Zip(a67);
        Vector128<long> l01 = Sse2.UnpackLow(x0, x1).AsInt64(), l23 = Sse2.UnpackHigh(x0, x1).AsInt64(), h01 = Sse2.UnpackLow(x2, x3).AsInt64(), h23 = Sse2.UnpackHigh(x2, x3).AsInt64();
        StoreRow8(a, o, Sse2.UnpackLow(l01, h01).AsInt16());
        StoreRow8(a, o + stride, Sse2.UnpackHigh(l01, h01).AsInt16());
        StoreRow8(a, o + 2 * stride, Sse2.UnpackLow(l23, h23).AsInt16());
        StoreRow8(a, o + 3 * stride, Sse2.UnpackHigh(l23, h23).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Zip(Vector128<short> v) => Sse2.UnpackLow(v, Sse2.UnpackHigh(v.AsInt64(), v.AsInt64()).AsInt16()).AsInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRow8(byte[] a, int o, Vector128<short> v)
    {
        if (P.Size == 1) Simd.Store8(a, o, Sse2.PackUnsignedSaturate(v, v));
        else Simd.Store16(a, o, v.AsByte());
    }

    /// <summary>v, changed by at most t towards x.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Towards(Vector128<int> v, Vector128<int> x, int t)
    {
        var limit = Vector128.Create(t);
        return v + Vector128.Min(Vector128.Max(x - v, -limit), limit);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Curve(Vector128<int> a, Vector128<int> b, Vector128<int> c) => Vector128.Abs(a - b - b + c);

    /// <summary>Element 0 and 3, the only lines that take part in the decisions.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Outer(Vector128<int> mask) => (mask.ExtractMostSignificantBits() & 9) == 9;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Outer2(Vector128<int> v) => v.ToScalar() + v.GetElement(3);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DeblockLuma(byte[] a, int o, int stride, bool vertical, int tc, int beta, bool noP, bool noQ, int maxLenP, int maxLenQ, bool largeP, bool largeQ)
    {
        Vector128<int> p3, p2, p1, p0, q0, q1, q2, q3;
        if (vertical) LoadColumns(a, o - 4 * P.Size, stride, out p3, out p2, out p1, out p0, out q0, out q1, out q2, out q3);
        else
        {
            (p3, p2, p1, p0) = (P.Load4(a, o - 4 * stride), P.Load4(a, o - 3 * stride), P.Load4(a, o - 2 * stride), P.Load4(a, o - stride));
            (q0, q1, q2, q3) = (P.Load4(a, o), P.Load4(a, o + stride), P.Load4(a, o + 2 * stride), P.Load4(a, o + 3 * stride));
        }
        Vector128<int> dp = Curve(p2, p1, p0), dq = Curve(q2, q1, q0), d = dp + dq, step = Vector128.Abs(p0 - q0), tc25 = Vector128.Create((tc * 5 + 1) >> 1);
        if (largeP || largeQ)
        {
            if (!largeP) maxLenP = 3;
            if (!largeQ) maxLenQ = 3;
            if (Large(a, o, stride, vertical, tc, beta, noP, noQ, maxLenP, maxLenQ, largeP, largeQ, dp, dq, step, tc25, p3, p2, p1, p0, q0, q1, q2, q3)) return;
        }
        if (Outer2(d) >= beta) return;
        if (maxLenP > 2 && maxLenQ > 2)
        {
            var flat = Vector128.LessThan(Vector128.Abs(p3 - p0) + Vector128.Abs(q3 - q0), Vector128.Create(beta >> 3)) & Vector128.LessThan(step, tc25) &
                Vector128.LessThan(d + d, Vector128.Create(beta >> 2));
            if (Outer(flat))
            {
                Vector128<int> n4 = Vector128.Create(4), m = p0 + q0;
                if (!noP)
                {
                    Vector128<int> s = p2 + p1 + m;
                    var r0 = Towards(p0, (s + p1 + m + q1 + n4) >> 3, 3 * tc);
                    var r1 = Towards(p1, (s + Vector128.Create(2)) >> 2, 2 * tc);
                    var r2 = Towards(p2, (s + ((p3 + p2) << 1) + n4) >> 3, tc);
                    if (!noQ)
                    {
                        s = q2 + q1 + m;
                        (q0, q1, q2) = (Towards(q0, (s + q1 + m + p1 + n4) >> 3, 3 * tc), Towards(q1, (s + Vector128.Create(2)) >> 2, 2 * tc), Towards(q2, (s + ((q3 + q2) << 1) + n4) >> 3, tc));
                    }
                    (p0, p1, p2) = (r0, r1, r2);
                }
                else if (!noQ)
                {
                    var s = q2 + q1 + m;
                    (q0, q1, q2) = (Towards(q0, (s + q1 + m + p1 + n4) >> 3, 3 * tc), Towards(q1, (s + Vector128.Create(2)) >> 2, 2 * tc), Towards(q2, (s + ((q3 + q2) << 1) + n4) >> 3, tc));
                }
                if (vertical) StoreColumns(a, o - 4 * P.Size, stride, p3, p2, p1, p0, q0, q1, q2, q3);
                else
                {
                    P.Store4(a, o - 3 * stride, p2);
                    P.Store4(a, o - 2 * stride, p1);
                    P.Store4(a, o - stride, p0);
                    P.Store4(a, o, q0);
                    P.Store4(a, o + stride, q1);
                    P.Store4(a, o + 2 * stride, q2);
                }
                return;
            }
        }

        var diff = q0 - p0;
        var delta = ((diff << 3) + diff - Vector128.Create(3) * (q1 - p1) + Vector128.Create(8)) >> 4;
        var on = Vector128.LessThan(Vector128.Abs(delta), Vector128.Create(10 * tc));
        if (on == Vector128<int>.Zero) return;
        bool second = maxLenP > 1 && maxLenQ > 1;
        int side = (beta + (beta >> 1)) >> 3;
        Vector128<int> zero = Vector128<int>.Zero, max = Vector128.Create((1 << P.Depth) - 1), tcv = Vector128.Create(tc);
        delta = Vector128.Min(Vector128.Max(delta, -tcv), tcv) & on;
        bool twoP = second && !noP && Outer2(dp) < side, twoQ = second && !noQ && Outer2(dq) < side;
        if (twoP)
        {
            var limit = Vector128.Create(tc >> 1);
            var e = (((p2 + p0 + Vector128<int>.One) >> 1) - p1 + delta) >> 1;
            p1 = Vector128.Min(Vector128.Max(p1 + (Vector128.Min(Vector128.Max(e, -limit), limit) & on), zero), max);
        }
        if (twoQ)
        {
            var limit = Vector128.Create(tc >> 1);
            var e = (((q2 + q0 + Vector128<int>.One) >> 1) - q1 - delta) >> 1;
            q1 = Vector128.Min(Vector128.Max(q1 + (Vector128.Min(Vector128.Max(e, -limit), limit) & on), zero), max);
        }
        if (!noP) p0 = Vector128.Min(Vector128.Max(p0 + delta, zero), max);
        if (!noQ) q0 = Vector128.Min(Vector128.Max(q0 - delta, zero), max);
        if (vertical) StoreColumns(a, o - 4 * P.Size, stride, p3, p2, p1, p0, q0, q1, q2, q3);
        else
        {
            if (twoP) P.Store4(a, o - 2 * stride, p1);
            P.Store4(a, o - stride, p0);
            P.Store4(a, o, q0);
            if (twoQ) P.Store4(a, o + stride, q1);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Large(byte[] a, int o, int stride, bool vertical, int tc, int beta, bool noP, bool noQ, int maxLenP, int maxLenQ, bool largeP, bool largeQ,
        in Vector128<int> dp, in Vector128<int> dq, in Vector128<int> step, in Vector128<int> tc25, in Vector128<int> p3, in Vector128<int> p2, in Vector128<int> p1, in Vector128<int> p0,
        in Vector128<int> q0, in Vector128<int> q1, in Vector128<int> q2, in Vector128<int> q3)
    {
        Vector128<int> p7 = default, p6 = default, p5 = default, p4 = default, q4 = default, q5 = default, q6 = default, q7 = default, one = Vector128<int>.One;
        if (vertical)
        {
            if (largeP) LoadColumns(a, o - 8 * P.Size, stride, out p7, out p6, out p5, out p4, out _, out _, out _, out _);
            if (largeQ) LoadColumns(a, o + 4 * P.Size, stride, out q4, out q5, out q6, out q7, out _, out _, out _, out _);
        }
        else
        {
            if (largeP)
            {
                (p6, p5, p4) = (P.Load4(a, o - 7 * stride), P.Load4(a, o - 6 * stride), P.Load4(a, o - 5 * stride));
                if (maxLenP == 7) p7 = P.Load4(a, o - 8 * stride);
            }
            if (largeQ)
            {
                (q4, q5, q6) = (P.Load4(a, o + 4 * stride), P.Load4(a, o + 5 * stride), P.Load4(a, o + 6 * stride));
                if (maxLenQ == 7) q7 = P.Load4(a, o + 7 * stride);
            }
        }
        var d = (largeP ? (dp + Curve(p5, p4, p3) + one) >> 1 : dp) + (largeQ ? (dq + Curve(q5, q4, q3) + one) >> 1 : dq);
        if (Outer2(d) >= beta) return false;
        Vector128<int> sp = Vector128.Abs(p3 - p0), sq = Vector128.Abs(q0 - q3);
        if (maxLenP == 7) sp += Vector128.Abs(p7 - p6 - p5 + p4);
        if (maxLenQ == 7) sq += Vector128.Abs(q4 - q5 - q6 + q7);
        if (largeP) sp = (sp + Vector128.Abs(p3 - (maxLenP == 7 ? p7 : p5)) + one) >> 1;
        if (largeQ) sq = (sq + Vector128.Abs(q3 - (maxLenQ == 7 ? q7 : q5)) + one) >> 1;
        if (!Outer(Vector128.LessThan(sp + sq, Vector128.Create(beta * 3 >> 5)) & Vector128.LessThan(step, tc25) & Vector128.LessThan(d + d, Vector128.Create(beta >> 4)))) return false;

        Vector128<int> m, eight = Vector128.Create(8), s2 = p1 + p0 + q0 + q1;
        if (maxLenP == 5 && maxLenQ == 5) m = (p4 + p3 + ((p2 + s2 + q2) << 1) + q3 + q4 + eight) >> 4;
        else if (maxLenP == maxLenQ) m = (p6 + p5 + p4 + p3 + p2 + s2 + p0 + q0 + q2 + q3 + q4 + q5 + q6 + eight) >> 4;
        else if (maxLenP + maxLenQ == 12) m = (p5 + p4 + p3 + p2 + (s2 << 1) + q2 + q3 + q4 + q5 + eight) >> 4;
        else if (maxLenP + maxLenQ == 8) m = (p3 + p2 + s2 + q2 + q3 + Vector128.Create(4)) >> 3;
        else if (maxLenQ == 7) m = (((p2 + p1 + p0 + q0) << 1) + p0 + p1 + q1 + q2 + q3 + q4 + q5 + q6 + eight) >> 4;
        else m = (p6 + p5 + p4 + p3 + p2 + p1 + ((q2 + q1 + q0 + p0) << 1) + q0 + q1 + eight) >> 4;

        if (!noP)
        {
            var r = ((maxLenP == 7 ? p7 + p6 : maxLenP == 5 ? p5 + p4 : p3 + p2) + one) >> 1;
            Side(a, vertical ? o - 8 * P.Size : o - stride, vertical ? stride : -stride, vertical, true, maxLenP, tc, m, r, p0, p1, p2, p3, p4, p5, p6, p7);
        }
        if (!noQ)
        {
            var r = ((maxLenQ == 7 ? q7 + q6 : maxLenQ == 5 ? q5 + q4 : q3 + q2) + one) >> 1;
            Side(a, o, stride, vertical, false, maxLenQ, tc, m, r, q0, q1, q2, q3, q4, q5, q6, q7);
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Blend(Vector128<int> v, Vector128<int> m, Vector128<int> r, int k, int t) =>
        Towards(v, (m * Vector128.Create(k) + r * Vector128.Create(64 - k) + Vector128.Create(32)) >> 6, t >> 1);

    /// <summary>Filters the samples of one side, x0 next to the edge.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Side(byte[] a, int o, int stride, bool vertical, bool left, int length, int tc, in Vector128<int> m, in Vector128<int> r, in Vector128<int> x0,
        in Vector128<int> x1, in Vector128<int> x2, in Vector128<int> x3, in Vector128<int> x4, in Vector128<int> x5, in Vector128<int> x6, in Vector128<int> x7)
    {
        Vector128<int> y0, y1, y2, y3 = x3, y4 = x4, y5 = x5, y6 = x6;
        if (length == 3) (y0, y1, y2) = (Blend(x0, m, r, 53, 6 * tc), Blend(x1, m, r, 32, 4 * tc), Blend(x2, m, r, 11, 2 * tc));
        else if (length == 5)
        {
            (y0, y1, y2) = (Blend(x0, m, r, 58, 6 * tc), Blend(x1, m, r, 45, 5 * tc), Blend(x2, m, r, 32, 4 * tc));
            (y3, y4) = (Blend(x3, m, r, 19, 3 * tc), Blend(x4, m, r, 6, 2 * tc));
        }
        else
        {
            (y0, y1, y2) = (Blend(x0, m, r, 59, 6 * tc), Blend(x1, m, r, 50, 5 * tc), Blend(x2, m, r, 41, 4 * tc));
            (y3, y4, y5, y6) = (Blend(x3, m, r, 32, 3 * tc), Blend(x4, m, r, 23, 2 * tc), Blend(x5, m, r, 14, tc), Blend(x6, m, r, 5, tc));
        }
        if (vertical)
        {
            if (length == 3)
            {
                // the samples further away were not read
                o += left ? 4 * P.Size : 0;
                LoadColumns(a, o, stride, out var c0, out var c1, out var c2, out var c3, out var c4, out var c5, out var c6, out var c7);
                if (left) StoreColumns(a, o, stride, c0, y2, y1, y0, c4, c5, c6, c7);
                else StoreColumns(a, o, stride, y0, y1, y2, c3, c4, c5, c6, c7);
            }
            else if (left) StoreColumns(a, o, stride, x7, y6, y5, y4, y3, y2, y1, y0);
            else StoreColumns(a, o, stride, y0, y1, y2, y3, y4, y5, y6, x7);
            return;
        }
        P.Store4(a, o, y0);
        P.Store4(a, o + stride, y1);
        P.Store4(a, o + 2 * stride, y2);
        if (length == 3) return;
        P.Store4(a, o + 3 * stride, y3);
        P.Store4(a, o + 4 * stride, y4);
        if (length == 5) return;
        P.Store4(a, o + 5 * stride, y5);
        P.Store4(a, o + 6 * stride, y6);
    }

    private static void DeblockLumaSimd(HPtr<byte> pix, int stride, bool vertical, ref DeblockEdge e, int horCtuEdge)
    {
        for (int i = 0; i < 2; i++)
        {
            if (e.Tc[i] == 0) continue;
            int tc = P.Depth < 10 ? (e.Tc[i] + (1 << (9 - P.Depth & 31))) >> (10 - P.Depth) : e.Tc[i] << (P.Depth - 10);
            if (tc == 0) continue;
            int maxLenP = e.MaxLenP[i], maxLenQ = e.MaxLenQ[i];
            DeblockLuma(pix.A!, pix.O + 4 * i * (vertical ? stride : P.Size), stride, vertical, tc, e.Beta[i] << (P.Depth - 8), e.NoP[i] != 0, e.NoQ[i] != 0,
                maxLenP, maxLenQ, maxLenP > 3 && horCtuEdge == 0, maxLenQ > 3);
        }
    }
}
