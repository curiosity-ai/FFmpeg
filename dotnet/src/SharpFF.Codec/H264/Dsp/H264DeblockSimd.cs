// Port of libavcodec/x86/h264_deblock.asm, the 8 bit part (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.H264;

/// <summary>Deblocking of whole 16 sample edges of 8 bit planes; the two chroma planes are filtered together.</summary>
internal static class H264DeblockSimd
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> AbsDiff(Vector128<byte> a, Vector128<byte> b) => Vector128.SubtractSaturate(a, b) | Vector128.SubtractSaturate(b, a);

    /// <summary>0xFF where a &gt;= b.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Ge(Vector128<byte> a, Vector128<byte> b) => Vector128.Equals(Vector128.Max(a, b), a);

    /// <summary>0xFF for the samples to leave alone.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Unfiltered(Vector128<byte> p1, Vector128<byte> p0, Vector128<byte> q0, Vector128<byte> q1, Vector128<byte> alpha, Vector128<byte> beta) =>
        Ge(AbsDiff(p0, q0), alpha) | Ge(Vector128.Max(AbsDiff(p1, p0), AbsDiff(q1, q0)), beta);

    /// <summary>DEBLOCK_P0_Q0: moves p0 and q0 by ((q0 - p0) * 4 + p1 - q1 + 4) >> 3, limited to tc.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FilterP0Q0(Vector128<byte> p1, ref Vector128<byte> p0, ref Vector128<byte> q0, Vector128<byte> q1, Vector128<byte> tc)
    {
        var odd = (p0 ^ q0) & Vector128<byte>.One;
        var a = Simd.Average(Simd.Average(~q1, p1), Vector128.Create((byte)3));
        a = Vector128.AddSaturate(Simd.Average(a, odd), Simd.Average(~p0, q0));
        var bias = Vector128.Create((byte)0xA1);
        var down = Vector128.Min(Vector128.SubtractSaturate(bias, a), tc);
        var up = Vector128.Min(Vector128.SubtractSaturate(a, bias), tc);
        p0 = Vector128.AddSaturate(Vector128.SubtractSaturate(p0, down), up);
        q0 = Vector128.AddSaturate(Vector128.SubtractSaturate(q0, up), down);
    }

    /// <summary>p1 + clip(((p2 + avg) >> 1) - p1, -tc0, tc0).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> FilterP1(Vector128<byte> p2, Vector128<byte> p1, Vector128<byte> avg, Vector128<byte> tc0)
    {
        var v = Simd.Average(p2, avg) - ((p2 ^ avg) & Vector128<byte>.One);
        return Vector128.Min(Vector128.Max(v, Vector128.SubtractSaturate(p1, tc0)), Vector128.AddSaturate(p1, tc0));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Normal(Vector128<byte> p2, ref Vector128<byte> p1, ref Vector128<byte> p0, ref Vector128<byte> q0, ref Vector128<byte> q1, Vector128<byte> q2,
        int alpha, int beta, uint tc) =>
        // every tc0 covers four samples
        Normal(p2, ref p1, ref p0, ref q0, ref q1, q2, Vector128.Create((byte)alpha), Vector128.Create((byte)beta),
            Vector128.Shuffle(Vector128.CreateScalar(tc).AsByte(), Vector128.Create((byte)0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3)));

    /// <summary>The bS 1 to 3 filter; a negative tc0 means bS 0. False if nothing is filtered.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Normal(Vector128<byte> p2, ref Vector128<byte> p1, ref Vector128<byte> p0, ref Vector128<byte> q0, ref Vector128<byte> q1, Vector128<byte> q2,
        Vector128<byte> a, Vector128<byte> b, Vector128<byte> tc0)
    {
        var mask = ~(Unfiltered(p1, p0, q0, q1, a, b) | Vector128.LessThan(tc0.AsSByte(), Vector128<sbyte>.Zero).AsByte());
        if (mask == Vector128<byte>.Zero) return false;
        tc0 &= mask;
        var mp = Vector128.AndNot(mask, Ge(AbsDiff(p2, p0), b));
        var mq = Vector128.AndNot(mask, Ge(AbsDiff(q2, q0), b));
        var avg = Simd.Average(p0, q0);
        var np1 = FilterP1(p2, p1, avg, tc0 & mp);
        var nq1 = FilterP1(q2, q1, avg, tc0 & mq);
        FilterP0Q0(p1, ref p0, ref q0, q1, tc0 - mp - mq);
        p1 = np1;
        q1 = nq1;
        return true;
    }

    public static void LumaV(byte[] d, int o, int s, int alpha, int beta, uint tc)
    {
        Vector128<byte> p2 = Simd.Load16(d, o - 3 * s), p1 = Simd.Load16(d, o - 2 * s), p0 = Simd.Load16(d, o - s);
        Vector128<byte> q0 = Simd.Load16(d, o), q1 = Simd.Load16(d, o + s), q2 = Simd.Load16(d, o + 2 * s);
        if (!Normal(p2, ref p1, ref p0, ref q0, ref q1, q2, alpha, beta, tc)) return;
        Simd.Store16(d, o - 2 * s, p1);
        Simd.Store16(d, o - s, p0);
        Simd.Store16(d, o, q0);
        Simd.Store16(d, o + s, q1);
    }

    public static void LumaH(byte[] d, int o, int s, int alpha, int beta, uint tc)
    {
        Load16x8(d, o - 4, o - 4 + 8 * s, s, out _, out var p2, out var p1, out var p0, out var q0, out var q1, out var q2, out _);
        if (!Normal(p2, ref p1, ref p0, ref q0, ref q1, q2, alpha, beta, tc)) return;
        StoreInner(d, o - 2, o - 2 + 8 * s, s, p1, p0, q0, q1);
    }

    /// <summary>Stores four columns; the second eight rows begin at o2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreInner(byte[] d, int o, int o2, int s, Vector128<byte> p1, Vector128<byte> p0, Vector128<byte> q0, Vector128<byte> q1)
    {
        Vector128<short> a = Simd.ZipLow(p1, p0).AsInt16(), b = Simd.ZipHigh(p1, p0).AsInt16(), e = Simd.ZipLow(q0, q1).AsInt16(), f = Simd.ZipHigh(q0, q1).AsInt16();
        Store4x4(d, o, s, Simd.ZipLow(a, e).AsUInt32());
        Store4x4(d, o + 4 * s, s, Simd.ZipHigh(a, e).AsUInt32());
        Store4x4(d, o2, s, Simd.ZipLow(b, f).AsUInt32());
        Store4x4(d, o2 + 4 * s, s, Simd.ZipHigh(b, f).AsUInt32());
    }

    /// <summary>
    /// The left edge between a frame and a field macroblock pair: eight rows at o and eight at o2. ab holds alpha and beta of the first,
    /// then of the second eight rows in bytes, tc the limits of two rows each.
    /// </summary>
    public static void LumaHalves(byte[] d, int o, int o2, int s, uint ab, ulong tc, bool intra)
    {
        o -= 4;
        o2 -= 4;
        Load16x8(d, o, o2, s, out var p3, out var p2, out var p1, out var p0, out var q0, out var q1, out var q2, out var q3);
        var lim = Vector128.CreateScalar(ab).AsByte();
        var alpha = Vector128.Shuffle(lim, Vector128.Create(0UL, 0x0202020202020202).AsByte());
        var beta = Vector128.Shuffle(lim, Vector128.Create(0x0101010101010101UL, 0x0303030303030303).AsByte());
        if (!intra)
        {
            var tc0 = Vector128.Shuffle(Vector128.CreateScalar(tc).AsByte(), Vector128.Create((byte)0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7));
            if (Normal(p2, ref p1, ref p0, ref q0, ref q1, q2, alpha, beta, tc0)) StoreInner(d, o + 2, o2 + 2, s, p1, p0, q0, q1);
            return;
        }
        var strong = Vector128.Create(0x0101010101010101UL * (((ab & 0xFF) >> 2) + 2), 0x0101010101010101UL * (((ab >> 16 & 0xFF) >> 2) + 2)).AsByte();
        if (!Strong(p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, q3, alpha, beta, strong)) return;
        StoreColumns(d, o, o2, s, p3, p2, p1, p0, q0, q1, q2, q3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store4x4(byte[] d, int o, int s, Vector128<uint> v)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(d, o, 4), v.ToScalar());
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(d, o + s, 4), v.GetElement(1));
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(d, o + 2 * s, 4), v.GetElement(2));
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(d, o + 3 * s, 4), v.GetElement(3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Load8x8(byte[] d, int o, int s, out Vector128<int> c01, out Vector128<int> c23, out Vector128<int> c45, out Vector128<int> c67)
    {
        Vector128<short> a = Simd.ZipLow(Simd.Load8(d, o), Simd.Load8(d, o + s)).AsInt16();
        Vector128<short> b = Simd.ZipLow(Simd.Load8(d, o + 2 * s), Simd.Load8(d, o + 3 * s)).AsInt16();
        Vector128<short> e = Simd.ZipLow(Simd.Load8(d, o + 4 * s), Simd.Load8(d, o + 5 * s)).AsInt16();
        Vector128<short> f = Simd.ZipLow(Simd.Load8(d, o + 6 * s), Simd.Load8(d, o + 7 * s)).AsInt16();
        Vector128<int> l0 = Simd.ZipLow(a, b).AsInt32(), h0 = Simd.ZipHigh(a, b).AsInt32(), l1 = Simd.ZipLow(e, f).AsInt32(), h1 = Simd.ZipHigh(e, f).AsInt32();
        c01 = Simd.ZipLow(l0, l1);
        c23 = Simd.ZipHigh(l0, l1);
        c45 = Simd.ZipLow(h0, h1);
        c67 = Simd.ZipHigh(h0, h1);
    }

    /// <summary>Loads 16 rows of 8 samples as columns; the second eight rows begin at o2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Load16x8(byte[] d, int o, int o2, int s, out Vector128<byte> c0, out Vector128<byte> c1, out Vector128<byte> c2, out Vector128<byte> c3,
        out Vector128<byte> c4, out Vector128<byte> c5, out Vector128<byte> c6, out Vector128<byte> c7)
    {
        Load8x8(d, o, s, out var a0, out var a1, out var a2, out var a3);
        Load8x8(d, o2, s, out var b0, out var b1, out var b2, out var b3);
        c0 = Simd.Low64(a0, b0).AsByte();
        c1 = Simd.High64(a0, b0).AsByte();
        c2 = Simd.Low64(a1, b1).AsByte();
        c3 = Simd.High64(a1, b1).AsByte();
        c4 = Simd.Low64(a2, b2).AsByte();
        c5 = Simd.High64(a2, b2).AsByte();
        c6 = Simd.Low64(a3, b3).AsByte();
        c7 = Simd.High64(a3, b3).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store2x8(byte[] d, int o, int s, Vector128<int> v)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(d, o, 8), v.AsUInt64().ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(d, o + s, 8), v.AsUInt64().GetElement(1));
    }

    /// <summary>The bS 4 filter; false if nothing is filtered.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Strong(Vector128<byte> p3, ref Vector128<byte> p2, ref Vector128<byte> p1, ref Vector128<byte> p0,
        ref Vector128<byte> q0, ref Vector128<byte> q1, ref Vector128<byte> q2, Vector128<byte> q3, Vector128<byte> a, Vector128<byte> b, Vector128<byte> strong)
    {
        var mask = ~Unfiltered(p1, p0, q0, q1, a, b);
        if (mask == Vector128<byte>.Zero) return false;
        Vector256<short> wp3 = Simd.Widen16(p3), wp2 = Simd.Widen16(p2), wp1 = Simd.Widen16(p1), wp0 = Simd.Widen16(p0);
        Vector256<short> wq0 = Simd.Widen16(q0), wq1 = Simd.Widen16(q1), wq2 = Simd.Widen16(q2), wq3 = Simd.Widen16(q3);
        var two = Vector256.Create((short)2);
        var near = Vector128.AndNot(mask, Ge(AbsDiff(p0, q0), strong));
        var mp = Vector128.AndNot(near, Ge(AbsDiff(p2, p0), b));
        var mq = Vector128.AndNot(near, Ge(AbsDiff(q2, q0), b));
        var mid = wp0 + wq0 + two;
        var weakP = Simd.PackUs((wp1 + wp1 + wp0 + wq1 + two) >>> 2);
        var weakQ = Simd.PackUs((wq1 + wq1 + wq0 + wp1 + two) >>> 2);
        var p210 = wp2 + wp1 + mid;
        var q210 = wq2 + wq1 + mid;
        // p210 already holds half of the rounding constant
        var strongP0 = Simd.PackUs((p210 + mid + wp1 + wq1) >>> 3);
        var strongQ0 = Simd.PackUs((q210 + mid + wq1 + wp1) >>> 3);
        var strongP1 = Simd.PackUs(p210 >>> 2);
        var strongQ1 = Simd.PackUs(q210 >>> 2);
        var strongP2 = Simd.PackUs((wp3 + wp3 + wp2 + wp2 + p210 + two) >>> 3);
        var strongQ2 = Simd.PackUs((wq3 + wq3 + wq2 + wq2 + q210 + two) >>> 3);
        p0 = Vector128.ConditionalSelect(mask, Vector128.ConditionalSelect(mp, strongP0, weakP), p0);
        q0 = Vector128.ConditionalSelect(mask, Vector128.ConditionalSelect(mq, strongQ0, weakQ), q0);
        p1 = Vector128.ConditionalSelect(mp, strongP1, p1);
        q1 = Vector128.ConditionalSelect(mq, strongQ1, q1);
        p2 = Vector128.ConditionalSelect(mp, strongP2, p2);
        q2 = Vector128.ConditionalSelect(mq, strongQ2, q2);
        return true;
    }

    public static void LumaIntraV(byte[] d, int o, int s, int alpha, int beta)
    {
        Vector128<byte> p3 = Simd.Load16(d, o - 4 * s), p2 = Simd.Load16(d, o - 3 * s), p1 = Simd.Load16(d, o - 2 * s), p0 = Simd.Load16(d, o - s);
        Vector128<byte> q0 = Simd.Load16(d, o), q1 = Simd.Load16(d, o + s), q2 = Simd.Load16(d, o + 2 * s), q3 = Simd.Load16(d, o + 3 * s);
        if (!Strong(p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, q3, Vector128.Create((byte)alpha), Vector128.Create((byte)beta), Vector128.Create((byte)((alpha >> 2) + 2)))) return;
        Simd.Store16(d, o - 3 * s, p2);
        Simd.Store16(d, o - 2 * s, p1);
        Simd.Store16(d, o - s, p0);
        Simd.Store16(d, o, q0);
        Simd.Store16(d, o + s, q1);
        Simd.Store16(d, o + 2 * s, q2);
    }

    public static void LumaIntraH(byte[] d, int o, int s, int alpha, int beta)
    {
        o -= 4;
        Load16x8(d, o, o + 8 * s, s, out var p3, out var p2, out var p1, out var p0, out var q0, out var q1, out var q2, out var q3);
        if (!Strong(p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, q3, Vector128.Create((byte)alpha), Vector128.Create((byte)beta), Vector128.Create((byte)((alpha >> 2) + 2)))) return;
        StoreColumns(d, o, o + 8 * s, s, p3, p2, p1, p0, q0, q1, q2, q3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreColumns(byte[] d, int o, int o2, int s, Vector128<byte> p3, Vector128<byte> p2, Vector128<byte> p1, Vector128<byte> p0,
        Vector128<byte> q0, Vector128<byte> q1, Vector128<byte> q2, Vector128<byte> q3)
    {
        Vector128<short> a = Simd.ZipLow(p3, p2).AsInt16(), b = Simd.ZipLow(p1, p0).AsInt16(), c = Simd.ZipLow(q0, q1).AsInt16(), e = Simd.ZipLow(q2, q3).AsInt16();
        Store8x8(d, o, s, a, b, c, e);
        a = Simd.ZipHigh(p3, p2).AsInt16();
        b = Simd.ZipHigh(p1, p0).AsInt16();
        c = Simd.ZipHigh(q0, q1).AsInt16();
        e = Simd.ZipHigh(q2, q3).AsInt16();
        Store8x8(d, o2, s, a, b, c, e);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store8x8(byte[] d, int o, int s, Vector128<short> a, Vector128<short> b, Vector128<short> c, Vector128<short> e)
    {
        Vector128<int> l0 = Simd.ZipLow(a, b).AsInt32(), h0 = Simd.ZipHigh(a, b).AsInt32(), l1 = Simd.ZipLow(c, e).AsInt32(), h1 = Simd.ZipHigh(c, e).AsInt32();
        Store2x8(d, o, s, Simd.ZipLow(l0, l1));
        Store2x8(d, o + 2 * s, s, Simd.ZipHigh(l0, l1));
        Store2x8(d, o + 4 * s, s, Simd.ZipLow(h0, h1));
        Store2x8(d, o + 6 * s, s, Simd.ZipHigh(h0, h1));
    }

    /// <summary>
    /// Eight samples of the same edge in both chroma planes. ab holds alpha and beta of Cb, then of Cr, in bytes; tc the limits
    /// (tc0 + 1, 0 for none) of Cb and Cr, four bytes each, spread over the samples by <paramref name="spread"/>. Intra edges use the bS 4 filter.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Chroma(Vector128<byte> p1, ref Vector128<byte> p0, ref Vector128<byte> q0, Vector128<byte> q1, uint ab, ulong tc, Vector128<byte> spread, bool intra)
    {
        var lim = Vector128.CreateScalar(ab).AsByte();
        var alpha = Vector128.Shuffle(lim, Vector128.Create(0UL, 0x0202020202020202).AsByte());
        var beta = Vector128.Shuffle(lim, Vector128.Create(0x0101010101010101UL, 0x0303030303030303).AsByte());
        return Chroma(p1, ref p0, ref q0, q1, alpha, beta, Vector128.Shuffle(Vector128.CreateScalar(tc).AsByte(), spread), intra);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Chroma(Vector128<byte> p1, ref Vector128<byte> p0, ref Vector128<byte> q0, Vector128<byte> q1, Vector128<byte> alpha, Vector128<byte> beta, Vector128<byte> t, bool intra)
    {
        var skip = Unfiltered(p1, p0, q0, q1, alpha, beta);
        if (skip == Vector128<byte>.AllBitsSet) return false;
        if (intra)
        {
            // (2 * p1 + p0 + q1 + 2) >> 2 without leaving bytes
            var one = Vector128<byte>.One;
            var a = Simd.Average(p0, q1) - ((p0 ^ q1) & one);
            var b = Simd.Average(q0, p1) - ((q0 ^ p1) & one);
            p0 = Vector128.ConditionalSelect(skip, p0, Simd.Average(p1, a));
            q0 = Vector128.ConditionalSelect(skip, q0, Simd.Average(q1, b));
            return true;
        }
        FilterP0Q0(p1, ref p0, ref q0, q1, Vector128.AndNot(t, skip));
        return true;
    }

    private static Vector128<byte> Spread(int n, int half) => n == 2
        ? Vector128.Create((byte)0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7)
        : half == 0 ? Vector128.Create((byte)0, 0, 0, 0, 1, 1, 1, 1, 4, 4, 4, 4, 5, 5, 5, 5)
        : Vector128.Create((byte)2, 2, 2, 2, 3, 3, 3, 3, 6, 6, 6, 6, 7, 7, 7, 7);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> LoadPair(byte[] a, int ao, byte[] b, int bo) => Vector128.Create(
        BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(a, ao, 8)), BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(b, bo, 8))).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StorePair(byte[] a, int ao, byte[] b, int bo, Vector128<byte> v)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(a, ao, 8), v.AsUInt64().ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(b, bo, 8), v.AsUInt64().GetElement(1));
    }

    /// <summary>A horizontal edge, 8 samples wide.</summary>
    public static void ChromaV(byte[] cb, int bo, byte[] cr, int ro, int s, uint ab, ulong tc, bool intra)
    {
        Vector128<byte> p1 = LoadPair(cb, bo - 2 * s, cr, ro - 2 * s), p0 = LoadPair(cb, bo - s, cr, ro - s);
        Vector128<byte> q0 = LoadPair(cb, bo, cr, ro), q1 = LoadPair(cb, bo + s, cr, ro + s);
        if (!Chroma(p1, ref p0, ref q0, q1, ab, tc, Spread(2, 0), intra)) return;
        StorePair(cb, bo - s, cr, ro - s, p0);
        StorePair(cb, bo, cr, ro, q0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Load8x4(byte[] d, int o, int o2, int s, out Vector128<int> c01, out Vector128<int> c23)
    {
        Vector128<short> a = Simd.ZipLow(Simd.Load4(d, o), Simd.Load4(d, o + s)).AsInt16();
        Vector128<short> b = Simd.ZipLow(Simd.Load4(d, o + 2 * s), Simd.Load4(d, o + 3 * s)).AsInt16();
        Vector128<short> e = Simd.ZipLow(Simd.Load4(d, o2), Simd.Load4(d, o2 + s)).AsInt16();
        Vector128<short> f = Simd.ZipLow(Simd.Load4(d, o2 + 2 * s), Simd.Load4(d, o2 + 3 * s)).AsInt16();
        Vector128<int> l0 = Simd.ZipLow(a, b).AsInt32(), l1 = Simd.ZipLow(e, f).AsInt32();
        c01 = Simd.ZipLow(l0, l1);
        c23 = Simd.ZipHigh(l0, l1);
    }

    /// <summary>A vertical edge of 4 * n rows.</summary>
    public static void ChromaH(byte[] cb, int bo, byte[] cr, int ro, int s, uint ab, ulong tc, bool intra, int n)
    {
        bo -= 2;
        ro -= 2;
        for (int half = 0; half < n >> 1; half++, bo += 8 * s, ro += 8 * s)
        {
            Load8x4(cb, bo, bo + 4 * s, s, out var b01, out var b23);
            Load8x4(cr, ro, ro + 4 * s, s, out var r01, out var r23);
            Vector128<byte> p1 = Simd.Low64(b01, r01).AsByte(), p0 = Simd.High64(b01, r01).AsByte();
            Vector128<byte> q0 = Simd.Low64(b23, r23).AsByte(), q1 = Simd.High64(b23, r23).AsByte();
            if (!Chroma(p1, ref p0, ref q0, q1, ab, tc, Spread(n, half), intra)) continue;
            Store2x8Columns(cb, bo + 1, bo + 1 + 4 * s, s, Simd.ZipLow(p0, q0).AsUInt16());
            Store2x8Columns(cr, ro + 1, ro + 1 + 4 * s, s, Simd.ZipHigh(p0, q0).AsUInt16());
        }
    }

    /// <summary>
    /// The left edge of both chroma planes (4:2:0) between a frame and a field macroblock pair: four rows, and four more
    /// <paramref name="second"/> bytes further on. Thresholds as in <see cref="LumaHalves"/>, for each plane; the limits (tc0 + 1) are of one row each.
    /// </summary>
    public static void ChromaHalves(byte[] cb, int bo, byte[] cr, int ro, int second, int s, uint abCb, uint abCr, ulong tcCb, ulong tcCr, bool intra)
    {
        bo -= 2;
        ro -= 2;
        Load8x4(cb, bo, bo + second, s, out var b01, out var b23);
        Load8x4(cr, ro, ro + second, s, out var r01, out var r23);
        Vector128<byte> p1 = Simd.Low64(b01, r01).AsByte(), p0 = Simd.High64(b01, r01).AsByte();
        Vector128<byte> q0 = Simd.Low64(b23, r23).AsByte(), q1 = Simd.High64(b23, r23).AsByte();
        var lim = Vector128.CreateScalar(abCb | (ulong)abCr << 32).AsByte();
        var alpha = Vector128.Shuffle(lim, Vector128.Create((byte)0, 0, 0, 0, 2, 2, 2, 2, 4, 4, 4, 4, 6, 6, 6, 6));
        var beta = Vector128.Shuffle(lim, Vector128.Create((byte)1, 1, 1, 1, 3, 3, 3, 3, 5, 5, 5, 5, 7, 7, 7, 7));
        if (!Chroma(p1, ref p0, ref q0, q1, alpha, beta, Vector128.Create(tcCb, tcCr).AsByte(), intra)) return;
        Store2x8Columns(cb, bo + 1, bo + 1 + second, s, Simd.ZipLow(p0, q0).AsUInt16());
        Store2x8Columns(cr, ro + 1, ro + 1 + second, s, Simd.ZipHigh(p0, q0).AsUInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store2x8Columns(byte[] d, int o, int o2, int s, Vector128<ushort> v)
    {
        ulong a = v.AsUInt64().ToScalar(), b = v.AsUInt64().GetElement(1);
        for (int i = 0; i < 4; i++, a >>= 16, b >>= 16, o += s, o2 += s)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(d, o, 2), (ushort)a);
            BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(d, o2, 2), (ushort)b);
        }
    }
}
