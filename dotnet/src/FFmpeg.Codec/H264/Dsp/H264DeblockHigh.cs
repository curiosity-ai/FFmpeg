// Port of the loop filters of libavcodec/h264dsp_template.c for 9 to 12 bit samples (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.H264;

/// <summary>
/// 16 sample luma edges and 8 sample chroma edges in 16 bit lanes. Samples of at most 12 bits keep every sum inside the lanes.
/// Offsets and strides are in bytes; alpha, beta and tc are scaled to the sample depth here.
/// </summary>
internal static class H264DeblockHigh
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Load(byte[] d, int o) => Vector256.Create(new ReadOnlySpan<byte>(d, o, 32)).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(byte[] d, int o, Vector256<short> v) => v.AsByte().CopyTo(new Span<byte>(d, o, 32));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Filtered(Vector256<short> p1, Vector256<short> p0, Vector256<short> q0, Vector256<short> q1, Vector256<short> alpha, Vector256<short> beta) =>
        Vector256.LessThan(Vector256.Abs(p0 - q0), alpha) & Vector256.LessThan(Vector256.Abs(p1 - p0), beta) & Vector256.LessThan(Vector256.Abs(q1 - q0), beta);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Clip(Vector256<short> v, Vector256<short> limit) => Vector256.Min(Vector256.Max(v, -limit), limit);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FilterP0Q0(Vector256<short> p1, ref Vector256<short> p0, ref Vector256<short> q0, Vector256<short> q1, Vector256<short> tc, int depth)
    {
        var delta = Clip((((q0 - p0) << 2) + (p1 - q1) + Vector256.Create((short)4)) >> 3, tc);
        var max = Vector256.Create((short)((1 << depth) - 1));
        p0 = Vector256.Min(Vector256.Max(p0 + delta, Vector256<short>.Zero), max);
        q0 = Vector256.Min(Vector256.Max(q0 - delta, Vector256<short>.Zero), max);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Normal(Vector256<short> p2, ref Vector256<short> p1, ref Vector256<short> p0, ref Vector256<short> q0, ref Vector256<short> q1, Vector256<short> q2,
        int alpha, int beta, uint tc, int depth)
    {
        int bd = depth - 8;
        var b = Vector256.Create((short)(beta << bd));
        // four samples per tc0 byte
        var t = Vector256.Create(Expand((sbyte)tc), Expand((sbyte)(tc >> 8)), Expand((sbyte)(tc >> 16)), Expand((sbyte)(tc >> 24))).AsInt16();
        var mask = Filtered(p1, p0, q0, q1, Vector256.Create((short)(alpha << bd)), b) & Vector256.GreaterThanOrEqual(t, Vector256<short>.Zero);
        t = (t << bd) & mask;
        var mp = Vector256.LessThan(Vector256.Abs(p2 - p0), b) & mask;
        var mq = Vector256.LessThan(Vector256.Abs(q2 - q0), b) & mask;
        var avg = (p0 + q0 + Vector256<short>.One) >> 1;
        var np1 = p1 + Clip(((p2 + avg) >> 1) - p1, t & mp);
        var nq1 = q1 + Clip(((q2 + avg) >> 1) - q1, t & mq);
        FilterP0Q0(p1, ref p0, ref q0, q1, t - mp - mq, depth);
        p1 = np1;
        q1 = nq1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Expand(sbyte v) => (ushort)v * 0x0001000100010001L;

    public static void LumaV(byte[] d, int o, int s, int alpha, int beta, uint tc, int depth)
    {
        Vector256<short> p1 = Load(d, o - 2 * s), p0 = Load(d, o - s), q0 = Load(d, o), q1 = Load(d, o + s);
        Normal(Load(d, o - 3 * s), ref p1, ref p0, ref q0, ref q1, Load(d, o + 2 * s), alpha, beta, tc, depth);
        Store(d, o - 2 * s, p1);
        Store(d, o - s, p0);
        Store(d, o, q0);
        Store(d, o + s, q1);
    }

    [InlineArray(8)]
    private struct Columns { private Vector256<short> _0; }

    private static void LoadColumns(byte[] d, int o, int s, ref Columns c)
    {
        Load8(d, o, s, out var a0, out var a1, out var a2, out var a3, out var a4, out var a5, out var a6, out var a7);
        Load8(d, o + 8 * s, s, out var b0, out var b1, out var b2, out var b3, out var b4, out var b5, out var b6, out var b7);
        c[0] = Vector256.Create(a0, b0);
        c[1] = Vector256.Create(a1, b1);
        c[2] = Vector256.Create(a2, b2);
        c[3] = Vector256.Create(a3, b3);
        c[4] = Vector256.Create(a4, b4);
        c[5] = Vector256.Create(a5, b5);
        c[6] = Vector256.Create(a6, b6);
        c[7] = Vector256.Create(a7, b7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Load8(byte[] d, int o, int s, out Vector128<short> r0, out Vector128<short> r1, out Vector128<short> r2, out Vector128<short> r3,
        out Vector128<short> r4, out Vector128<short> r5, out Vector128<short> r6, out Vector128<short> r7)
    {
        r0 = Simd.Load16(d, o).AsInt16();
        r1 = Simd.Load16(d, o + s).AsInt16();
        r2 = Simd.Load16(d, o + 2 * s).AsInt16();
        r3 = Simd.Load16(d, o + 3 * s).AsInt16();
        r4 = Simd.Load16(d, o + 4 * s).AsInt16();
        r5 = Simd.Load16(d, o + 5 * s).AsInt16();
        r6 = Simd.Load16(d, o + 6 * s).AsInt16();
        r7 = Simd.Load16(d, o + 7 * s).AsInt16();
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
    }

    private static void StoreColumns(byte[] d, int o, int s, in Columns c)
    {
        Store8(d, o, s, c[0].GetLower(), c[1].GetLower(), c[2].GetLower(), c[3].GetLower(), c[4].GetLower(), c[5].GetLower(), c[6].GetLower(), c[7].GetLower());
        Store8(d, o + 8 * s, s, c[0].GetUpper(), c[1].GetUpper(), c[2].GetUpper(), c[3].GetUpper(), c[4].GetUpper(), c[5].GetUpper(), c[6].GetUpper(), c[7].GetUpper());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store8(byte[] d, int o, int s, Vector128<short> r0, Vector128<short> r1, Vector128<short> r2, Vector128<short> r3,
        Vector128<short> r4, Vector128<short> r5, Vector128<short> r6, Vector128<short> r7)
    {
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Simd.Store16(d, o, r0.AsByte());
        Simd.Store16(d, o + s, r1.AsByte());
        Simd.Store16(d, o + 2 * s, r2.AsByte());
        Simd.Store16(d, o + 3 * s, r3.AsByte());
        Simd.Store16(d, o + 4 * s, r4.AsByte());
        Simd.Store16(d, o + 5 * s, r5.AsByte());
        Simd.Store16(d, o + 6 * s, r6.AsByte());
        Simd.Store16(d, o + 7 * s, r7.AsByte());
    }

    public static void LumaH(byte[] d, int o, int s, int alpha, int beta, uint tc, int depth)
    {
        var c = default(Columns);
        LoadColumns(d, o - 8, s, ref c);
        Vector256<short> p1 = c[2], p0 = c[3], q0 = c[4], q1 = c[5];
        Normal(c[1], ref p1, ref p0, ref q0, ref q1, c[6], alpha, beta, tc, depth);
        (c[2], c[3], c[4], c[5]) = (p1, p0, q0, q1);
        StoreColumns(d, o - 8, s, c);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Strong(ref Columns c, int alpha, int beta, int depth)
    {
        Vector256<short> p3 = c[0], p2 = c[1], p1 = c[2], p0 = c[3], q0 = c[4], q1 = c[5], q2 = c[6], q3 = c[7];
        alpha <<= depth - 8;
        var b = Vector256.Create((short)(beta << (depth - 8)));
        var two = Vector256.Create((short)2);
        var mask = Filtered(p1, p0, q0, q1, Vector256.Create((short)alpha), b);
        var near = Vector256.LessThan(Vector256.Abs(p0 - q0), Vector256.Create((short)((alpha >> 2) + 2))) & mask;
        var mp = Vector256.LessThan(Vector256.Abs(p2 - p0), b) & near;
        var mq = Vector256.LessThan(Vector256.Abs(q2 - q0), b) & near;
        var mid = p0 + q0 + two;
        var p210 = p2 + p1 + mid;
        var q210 = q2 + q1 + mid;
        // up to eight 12 bit samples: the sums use all 16 bits, so shift them as unsigned
        c[1] = Vector256.ConditionalSelect(mp, (p3 + p3 + p2 + p2 + p210 + two) >>> 3, p2);
        c[2] = Vector256.ConditionalSelect(mp, p210 >>> 2, p1);
        c[3] = Vector256.ConditionalSelect(mask, Vector256.ConditionalSelect(mp, (p210 + mid + p1 + q1) >>> 3, (p1 + p1 + p0 + q1 + two) >>> 2), p0);
        c[4] = Vector256.ConditionalSelect(mask, Vector256.ConditionalSelect(mq, (q210 + mid + q1 + p1) >>> 3, (q1 + q1 + q0 + p1 + two) >>> 2), q0);
        c[5] = Vector256.ConditionalSelect(mq, q210 >>> 2, q1);
        c[6] = Vector256.ConditionalSelect(mq, (q3 + q3 + q2 + q2 + q210 + two) >>> 3, q2);
    }

    public static void LumaIntraV(byte[] d, int o, int s, int alpha, int beta, int depth)
    {
        var c = default(Columns);
        for (int i = 0; i < 8; i++) c[i] = Load(d, o + (i - 4) * s);
        Strong(ref c, alpha, beta, depth);
        for (int i = 1; i < 7; i++) Store(d, o + (i - 4) * s, c[i]);
    }

    public static void LumaIntraH(byte[] d, int o, int s, int alpha, int beta, int depth)
    {
        var c = default(Columns);
        LoadColumns(d, o - 8, s, ref c);
        Strong(ref c, alpha, beta, depth);
        StoreColumns(d, o - 8, s, c);
    }

    /// <summary>A horizontal edge of both chroma planes; the layout of ab and tc is that of <see cref="H264DeblockSimd.ChromaV"/>.</summary>
    public static void ChromaV(byte[] cb, int bo, byte[] cr, int ro, int s, uint ab, ulong tc, bool intra, int depth)
    {
        Vector256<short> p1 = Pair(cb, bo - 2 * s, cr, ro - 2 * s), p0 = Pair(cb, bo - s, cr, ro - s), q0 = Pair(cb, bo, cr, ro), q1 = Pair(cb, bo + s, cr, ro + s);
        Chroma(p1, ref p0, ref q0, q1, ab, Spread(tc, 0x0303020201010000UL), intra, depth);
        Simd.Store16(cb, bo - s, p0.GetLower().AsByte());
        Simd.Store16(cr, ro - s, p0.GetUpper().AsByte());
        Simd.Store16(cb, bo, q0.GetLower().AsByte());
        Simd.Store16(cr, ro, q0.GetUpper().AsByte());
    }

    /// <summary>A vertical edge of 4 * n rows.</summary>
    public static void ChromaH(byte[] cb, int bo, byte[] cr, int ro, int s, uint ab, ulong tc, bool intra, int n, int depth)
    {
        bo -= 4;
        ro -= 4;
        for (int half = 0; half < n >> 1; half++, bo += 8 * s, ro += 8 * s)
        {
            Load4x8(cb, bo, s, out var b0, out var b1, out var b2, out var b3);
            Load4x8(cr, ro, s, out var r0, out var r1, out var r2, out var r3);
            Vector256<short> p0 = Vector256.Create(b1, r1), q0 = Vector256.Create(b2, r2);
            var spread = Spread(tc, n == 2 ? 0x0303020201010000UL : half == 0 ? 0x0101010100000000UL : 0x0303030302020202UL);
            Chroma(Vector256.Create(b0, r0), ref p0, ref q0, Vector256.Create(b3, r3), ab, spread, intra, depth);
            StoreMiddle(cb, bo + 2, s, p0.GetLower(), q0.GetLower());
            StoreMiddle(cr, ro + 2, s, p0.GetUpper(), q0.GetUpper());
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Pair(byte[] a, int ao, byte[] b, int bo) => Vector256.Create(Simd.Load16(a, ao), Simd.Load16(b, bo)).AsInt16();

    /// <summary>Selects one limit byte per sample for Cb (bytes 0-3) and Cr (4-7).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Spread(ulong tc, ulong index)
    {
        var b = Vector128.Shuffle(Vector128.CreateScalar(tc).AsByte(), Vector128.Create(index, index + 0x0404040404040404UL).AsByte());
        return Simd.Widen16(b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Chroma(Vector256<short> p1, ref Vector256<short> p0, ref Vector256<short> q0, Vector256<short> q1, uint ab, Vector256<short> tc, bool intra, int depth)
    {
        int bd = depth - 8;
        var alpha = Vector256.Create(Vector128.Create((short)((int)(ab & 0xFF) << bd)), Vector128.Create((short)((int)(ab >> 16 & 0xFF) << bd)));
        var beta = Vector256.Create(Vector128.Create((short)((int)(ab >> 8 & 0xFF) << bd)), Vector128.Create((short)((int)(ab >> 24) << bd)));
        var mask = Filtered(p1, p0, q0, q1, alpha, beta);
        if (intra)
        {
            var two = Vector256.Create((short)2);
            var a = (p1 + p1 + p0 + q1 + two) >> 2;
            var b = (q1 + q1 + q0 + p1 + two) >> 2;
            p0 = Vector256.ConditionalSelect(mask, a, p0);
            q0 = Vector256.ConditionalSelect(mask, b, q0);
            return;
        }
        // tc holds tc0 + 1, 0 for unfiltered groups
        mask &= Vector256.GreaterThan(tc, Vector256<short>.Zero);
        FilterP0Q0(p1, ref p0, ref q0, q1, (((tc - Vector256<short>.One) << bd) + Vector256<short>.One) & mask, depth);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Load4x8(byte[] d, int o, int s, out Vector128<short> c0, out Vector128<short> c1, out Vector128<short> c2, out Vector128<short> c3)
    {
        Vector128<short> r0 = Simd.Load8(d, o).AsInt16(), r1 = Simd.Load8(d, o + s).AsInt16(), r2 = Simd.Load8(d, o + 2 * s).AsInt16(), r3 = Simd.Load8(d, o + 3 * s).AsInt16();
        Vector128<short> r4 = Simd.Load8(d, o + 4 * s).AsInt16(), r5 = Simd.Load8(d, o + 5 * s).AsInt16(), r6 = Simd.Load8(d, o + 6 * s).AsInt16(), r7 = Simd.Load8(d, o + 7 * s).AsInt16();
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        (c0, c1, c2, c3) = (r0, r1, r2, r3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreMiddle(byte[] d, int o, int s, Vector128<short> p0, Vector128<short> q0)
    {
        Store4x4(d, o, s, Simd.ZipLow(p0, q0).AsUInt32());
        Store4x4(d, o + 4 * s, s, Simd.ZipHigh(p0, q0).AsUInt32());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store4x4(byte[] d, int o, int s, Vector128<uint> v)
    {
        for (int i = 0; i < 4; i++) BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(d, o + i * s, 4), v.GetElement(i));
    }
}
