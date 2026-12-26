// Port of the loop filters of libavcodec/h264dsp_template.c for 9 to 12 bit samples (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.H264;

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
        in Limits limits, int depth)
    {
        Vector256<short> b = limits.Beta << (depth - 8), t = limits.Tc;
        var mask = Filtered(p1, p0, q0, q1, limits.Alpha << (depth - 8), b) & Vector256.GreaterThanOrEqual(t, Vector256<short>.Zero);
        t = (t << (depth - 8)) & mask;
        var mp = Vector256.LessThan(Vector256.Abs(p2 - p0), b) & mask;
        var mq = Vector256.LessThan(Vector256.Abs(q2 - q0), b) & mask;
        var avg = (p0 + q0 + Vector256<short>.One) >> 1;
        var np1 = p1 + Clip(((p2 + avg) >> 1) - p1, t & mp);
        var nq1 = q1 + Clip(((q2 + avg) >> 1) - q1, t & mq);
        FilterP0Q0(p1, ref p0, ref q0, q1, t - mp - mq, depth);
        p1 = np1;
        q1 = nq1;
    }

    /// <summary>The limits of each sample along an edge, not yet scaled to the sample depth: tc0 of a luma edge, tc0 + 1 of a chroma edge.</summary>
    public readonly struct Limits(Vector256<short> alpha, Vector256<short> beta, Vector256<short> tc)
    {
        public readonly Vector256<short> Alpha = alpha, Beta = beta, Tc = tc;
    }

    /// <summary>The same thresholds for the whole edge, and one byte of <paramref name="tc"/> for four samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Limits Uniform(int alpha, int beta, uint tc = 0) => new(Vector256.Create((short)alpha), Vector256.Create((short)beta),
        Vector256.Create(Expand((sbyte)tc), Expand((sbyte)(tc >> 8)), Expand((sbyte)(tc >> 16)), Expand((sbyte)(tc >> 24))).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Expand(sbyte v) => (ushort)v * 0x0001000100010001L;

    public static void LumaV(byte[] d, int o, int s, int alpha, int beta, uint tc, int depth)
    {
        Vector256<short> p1 = Load(d, o - 2 * s), p0 = Load(d, o - s), q0 = Load(d, o), q1 = Load(d, o + s);
        Normal(Load(d, o - 3 * s), ref p1, ref p0, ref q0, ref q1, Load(d, o + 2 * s), Uniform(alpha, beta, tc), depth);
        Store(d, o - 2 * s, p1);
        Store(d, o - s, p0);
        Store(d, o, q0);
        Store(d, o + s, q1);
    }

    /// <summary>The rows i and i + 8 of the 16 next to a vertical edge.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> LoadRows(ReadOnlySpan<byte> d, int i, int s) =>
        Vector256.Create(Vector128.Create(d.Slice(i * s, 16)), Vector128.Create(d.Slice((i + 8) * s, 16))).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRows(Span<byte> d, int i, int s, Vector256<short> v)
    {
        v.GetLower().AsByte().CopyTo(d.Slice(i * s, 16));
        v.GetUpper().AsByte().CopyTo(d.Slice((i + 8) * s, 16));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Low(Vector256<short> a, Vector256<short> b) =>
        Avx2.IsSupported ? Avx2.UnpackLow(a, b) : Vector256.Create(Simd.ZipLow(a.GetLower(), b.GetLower()), Simd.ZipLow(a.GetUpper(), b.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> High(Vector256<short> a, Vector256<short> b) =>
        Avx2.IsSupported ? Avx2.UnpackHigh(a, b) : Vector256.Create(Simd.ZipHigh(a.GetLower(), b.GetLower()), Simd.ZipHigh(a.GetUpper(), b.GetUpper()));

    /// <summary>Transposes the 8x8 values in the lower and those in the upper halves, by zipping three times.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2, ref Vector256<short> r3,
        ref Vector256<short> r4, ref Vector256<short> r5, ref Vector256<short> r6, ref Vector256<short> r7)
    {
        Vector256<short> a0 = Low(r0, r4), a1 = High(r0, r4), a2 = Low(r1, r5), a3 = High(r1, r5), a4 = Low(r2, r6), a5 = High(r2, r6), a6 = Low(r3, r7), a7 = High(r3, r7);
        Vector256<short> b0 = Low(a0, a4), b1 = High(a0, a4), b2 = Low(a1, a5), b3 = High(a1, a5), b4 = Low(a2, a6), b5 = High(a2, a6), b6 = Low(a3, a7), b7 = High(a3, a7);
        (r0, r1, r2, r3) = (Low(b0, b4), High(b0, b4), Low(b1, b5), High(b1, b5));
        (r4, r5, r6, r7) = (Low(b2, b6), High(b2, b6), Low(b3, b7), High(b3, b7));
    }

    public static void LumaH(byte[] d, int o, int s, int alpha, int beta, uint tc, int depth) => LumaH(d, o, s, Uniform(alpha, beta, tc), depth);

    public static void LumaH(byte[] d, int o, int s, in Limits limits, int depth)
    {
        var m = d.AsSpan(o - 8, 15 * s + 16);
        Vector256<short> p3 = LoadRows(m, 0, s), p2 = LoadRows(m, 1, s), p1 = LoadRows(m, 2, s), p0 = LoadRows(m, 3, s);
        Vector256<short> q0 = LoadRows(m, 4, s), q1 = LoadRows(m, 5, s), q2 = LoadRows(m, 6, s), q3 = LoadRows(m, 7, s);
        Transpose(ref p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, ref q3);
        Normal(p2, ref p1, ref p0, ref q0, ref q1, q2, limits, depth);
        // only the four columns in the middle change
        Vector256<short> a0 = Low(p1, q0), a1 = High(p1, q0), b0 = Low(p0, q1), b1 = High(p0, q1);
        m = m.Slice(4);
        StoreMiddleRows(m, 0, s, Low(a0, b0).AsUInt64());
        StoreMiddleRows(m, 2, s, High(a0, b0).AsUInt64());
        StoreMiddleRows(m, 4, s, Low(a1, b1).AsUInt64());
        StoreMiddleRows(m, 6, s, High(a1, b1).AsUInt64());
    }

    /// <summary>Four samples of the rows i, i + 1, i + 8 and i + 9.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreMiddleRows(Span<byte> d, int i, int s, Vector256<ulong> v)
    {
        Vector128<ulong> lo = v.GetLower(), hi = v.GetUpper();
        BinaryPrimitives.WriteUInt64LittleEndian(d.Slice(i * s), lo.ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(d.Slice((i + 1) * s), lo.GetElement(1));
        BinaryPrimitives.WriteUInt64LittleEndian(d.Slice((i + 8) * s), hi.ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(d.Slice((i + 9) * s), hi.GetElement(1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Strong(Vector256<short> p3, ref Vector256<short> p2, ref Vector256<short> p1, ref Vector256<short> p0,
        ref Vector256<short> q0, ref Vector256<short> q1, ref Vector256<short> q2, Vector256<short> q3, in Limits limits, int depth)
    {
        Vector256<short> alpha = limits.Alpha << (depth - 8), b = limits.Beta << (depth - 8), two = Vector256.Create((short)2);
        var mask = Filtered(p1, p0, q0, q1, alpha, b);
        var near = Vector256.LessThan(Vector256.Abs(p0 - q0), (alpha >> 2) + two) & mask;
        var mp = Vector256.LessThan(Vector256.Abs(p2 - p0), b) & near;
        var mq = Vector256.LessThan(Vector256.Abs(q2 - q0), b) & near;
        var mid = p0 + q0 + two;
        var p210 = p2 + p1 + mid;
        var q210 = q2 + q1 + mid;
        // up to eight 12 bit samples: the sums use all 16 bits, so shift them as unsigned
        var n2 = Vector256.ConditionalSelect(mp, (p3 + p3 + p2 + p2 + p210 + two) >>> 3, p2);
        var n1 = Vector256.ConditionalSelect(mp, p210 >>> 2, p1);
        var n0 = Vector256.ConditionalSelect(mask, Vector256.ConditionalSelect(mp, (p210 + mid + p1 + q1) >>> 3, (p1 + p1 + p0 + q1 + two) >>> 2), p0);
        q0 = Vector256.ConditionalSelect(mask, Vector256.ConditionalSelect(mq, (q210 + mid + q1 + p1) >>> 3, (q1 + q1 + q0 + p1 + two) >>> 2), q0);
        q1 = Vector256.ConditionalSelect(mq, q210 >>> 2, q1);
        q2 = Vector256.ConditionalSelect(mq, (q3 + q3 + q2 + q2 + q210 + two) >>> 3, q2);
        (p2, p1, p0) = (n2, n1, n0);
    }

    public static void LumaIntraV(byte[] d, int o, int s, int alpha, int beta, int depth)
    {
        Vector256<short> p2 = Load(d, o - 3 * s), p1 = Load(d, o - 2 * s), p0 = Load(d, o - s), q0 = Load(d, o), q1 = Load(d, o + s), q2 = Load(d, o + 2 * s);
        Strong(Load(d, o - 4 * s), ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, Load(d, o + 3 * s), Uniform(alpha, beta), depth);
        Store(d, o - 3 * s, p2);
        Store(d, o - 2 * s, p1);
        Store(d, o - s, p0);
        Store(d, o, q0);
        Store(d, o + s, q1);
        Store(d, o + 2 * s, q2);
    }

    public static void LumaIntraH(byte[] d, int o, int s, int alpha, int beta, int depth) => LumaIntraH(d, o, s, Uniform(alpha, beta), depth);

    public static void LumaIntraH(byte[] d, int o, int s, in Limits limits, int depth)
    {
        var m = d.AsSpan(o - 8, 15 * s + 16);
        Vector256<short> p3 = LoadRows(m, 0, s), p2 = LoadRows(m, 1, s), p1 = LoadRows(m, 2, s), p0 = LoadRows(m, 3, s);
        Vector256<short> q0 = LoadRows(m, 4, s), q1 = LoadRows(m, 5, s), q2 = LoadRows(m, 6, s), q3 = LoadRows(m, 7, s);
        Transpose(ref p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, ref q3);
        Strong(p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, q3, limits, depth);
        Transpose(ref p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, ref q3);
        StoreRows(m, 0, s, p3);
        StoreRows(m, 1, s, p2);
        StoreRows(m, 2, s, p1);
        StoreRows(m, 3, s, p0);
        StoreRows(m, 4, s, q0);
        StoreRows(m, 5, s, q1);
        StoreRows(m, 6, s, q2);
        StoreRows(m, 7, s, q3);
    }

    /// <summary>A horizontal edge of both chroma planes; the layout of ab and tc is that of <see cref="H264DeblockSimd.ChromaV"/>.</summary>
    public static void ChromaV(byte[] cb, int bo, byte[] cr, int ro, int s, uint ab, ulong tc, bool intra, int depth)
    {
        Vector256<short> p1 = Pair(cb, bo - 2 * s, cr, ro - 2 * s), p0 = Pair(cb, bo - s, cr, ro - s), q0 = Pair(cb, bo, cr, ro), q1 = Pair(cb, bo + s, cr, ro + s);
        Chroma(p1, ref p0, ref q0, q1, ByPlane(ab, Spread(tc, 0x0303020201010000UL)), intra, depth);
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
            Chroma(Vector256.Create(b0, r0), ref p0, ref q0, Vector256.Create(b3, r3), ByPlane(ab, spread), intra, depth);
            StoreMiddle(cb, bo + 2, s, p0.GetLower(), q0.GetLower());
            StoreMiddle(cr, ro + 2, s, p0.GetUpper(), q0.GetUpper());
        }
    }

    /// <summary>
    /// The left edge between a frame and a field macroblock pair, 16 rows with the limits of two macroblocks. Those of a field macroblock lie next to the
    /// upper and the lower half of the edge, those of a frame macroblock next to every other row.
    /// </summary>
    /// <param name="ab">alpha and beta of both, a byte each.</param>
    /// <param name="tc">Four limits of each, for two of its rows.</param>
    public static Limits Rows16(uint ab, ulong tc, bool field)
    {
        var index = field ? Vector128.Create((byte)0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7) : Vector128.Create((byte)0, 4, 0, 4, 1, 5, 1, 5, 2, 6, 2, 6, 3, 7, 3, 7);
        var alpha = index >>> 2 << 1;
        var v = Vector128.CreateScalar(ab).AsByte();
        return new(SignedRows(v, alpha) & Vector256.Create((short)255), SignedRows(v, alpha + Vector128<byte>.One) & Vector256.Create((short)255),
            SignedRows(Vector128.CreateScalar(tc).AsByte(), index));
    }

    /// <summary>The same for eight rows of Cb and eight of Cr.</summary>
    public static Limits Rows8(uint abCb, ulong tcCb, uint abCr, ulong tcCr, bool field)
    {
        var index = field ? Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15) : Vector128.Create((byte)0, 4, 1, 5, 2, 6, 3, 7, 8, 12, 9, 13, 10, 14, 11, 15);
        var alpha = index >>> 2 << 1;
        var v = Vector128.CreateScalar(abCb | (ulong)abCr << 32).AsByte();
        return new(SignedRows(v, alpha) & Vector256.Create((short)255), SignedRows(v, alpha + Vector128<byte>.One) & Vector256.Create((short)255),
            SignedRows(Vector128.Create(tcCb, tcCr).AsByte(), index));
    }

    /// <summary>All bits that are set in any of the eight samples around a vertical edge.</summary>
    public static Vector128<ushort> AllBits(byte[] d, int o, int s, int rows)
    {
        var m = d.AsSpan(o - 8, (rows - 1) * s + 16);
        var v = Vector128.Create(m);
        for (int i = 1; i < rows; i++)
        {
            m = m.Slice(s);
            v |= Vector128.Create(m);
        }
        return v.AsUInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> SignedRows(Vector128<byte> v, Vector128<byte> index)
    {
        var b = Vector128.Shuffle(v, index).AsSByte();
        return Vector256.Create(Vector128.WidenLower(b), Vector128.WidenUpper(b));
    }

    /// <summary>A vertical edge of eight rows at two places, in different planes or not, which lie in the lower and the upper half of the limits.</summary>
    public static void ChromaH(byte[] a, int ao, byte[] b, int bo, int s, in Limits limits, bool intra, int depth)
    {
        Load4x8(a, ao - 4, s, out var a0, out var a1, out var a2, out var a3);
        Load4x8(b, bo - 4, s, out var b0, out var b1, out var b2, out var b3);
        Vector256<short> p0 = Vector256.Create(a1, b1), q0 = Vector256.Create(a2, b2);
        Chroma(Vector256.Create(a0, b0), ref p0, ref q0, Vector256.Create(a3, b3), limits, intra, depth);
        StoreMiddle(a, ao - 2, s, p0.GetLower(), q0.GetLower());
        StoreMiddle(b, bo - 2, s, p0.GetUpper(), q0.GetUpper());
    }

    /// <summary>alpha and beta of Cb and of Cr, a byte each.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Limits ByPlane(uint ab, Vector256<short> tc) => new(
        Vector256.Create(Vector128.Create((short)(ab & 0xFF)), Vector128.Create((short)(ab >> 16 & 0xFF))),
        Vector256.Create(Vector128.Create((short)(ab >> 8 & 0xFF)), Vector128.Create((short)(ab >> 24))), tc);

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
    private static void Chroma(Vector256<short> p1, ref Vector256<short> p0, ref Vector256<short> q0, Vector256<short> q1, in Limits limits, bool intra, int depth)
    {
        int bd = depth - 8;
        var tc = limits.Tc;
        var mask = Filtered(p1, p0, q0, q1, limits.Alpha << bd, limits.Beta << bd);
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
