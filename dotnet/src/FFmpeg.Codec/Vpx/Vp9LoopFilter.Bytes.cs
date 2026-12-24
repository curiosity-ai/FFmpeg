// Port of the loop filters of libavcodec/vp9dsp_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.Vpx;

/// <summary>
/// The filters up to 8 samples wide for 8 bit video. Decisions and the narrow filter work on bytes with saturation, so that the whole edge fits
/// into registers. Edges with flat areas for the 16 wide filter are left to the general version.
/// </summary>
internal sealed partial class Vp9LoopFilter
{
    private interface IEdge
    {
        /// <summary>The edge is between two columns.</summary>
        static abstract bool Columns { get; }
    }

    private readonly struct ColumnEdge : IEdge { public static bool Columns => true; }
    private readonly struct RowEdge : IEdge { public static bool Columns => false; }

    /// <summary>Eight times a, eight times b. The JIT would build a Vector64 from single bytes in memory.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> ByteHalves(int a, int b) => Vector128.Create((byte)a * 0x0101010101010101UL, (byte)b * 0x0101010101010101UL).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> AbsDiff(Vector128<byte> a, Vector128<byte> b) => Vector128.SubtractSaturate(a, b) | Vector128.SubtractSaturate(b, a);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> LoadHalfOrAll(byte[] a, int i, bool both) => both ? Simd.Load16(a, i) : Simd.Load8(a, i);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreHalfOrAll(byte[] a, int i, Vector128<byte> v, bool both)
    {
        if (both) Simd.Store16(a, i, v); else Simd.Store8(a, i, v);
    }

    /// <summary>Eight samples of a row interleaved with those eight rows below.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> LoadZip(byte[] a, int i, int stride, bool both) =>
        Simd.ZipLow(Simd.Load8(a, i), both ? Simd.Load8(a, i + 8 * stride) : Vector128<byte>.Zero);

    /// <summary>
    /// Interleaves the first half of all bytes with the second half. The position of a byte is a number of seven bits; this rotates them to the left.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Interleave(ref Vector128<byte> a, ref Vector128<byte> b, ref Vector128<byte> c, ref Vector128<byte> d,
        ref Vector128<byte> e, ref Vector128<byte> f, ref Vector128<byte> g, ref Vector128<byte> h)
    {
        Vector128<byte> t0 = Simd.ZipLow(a, e), t1 = Simd.ZipHigh(a, e), t2 = Simd.ZipLow(b, f), t3 = Simd.ZipHigh(b, f);
        Vector128<byte> t4 = Simd.ZipLow(c, g), t5 = Simd.ZipHigh(c, g), t6 = Simd.ZipLow(d, h), t7 = Simd.ZipHigh(d, h);
        (a, b, c, d) = (t0, t1, t2, t3);
        (e, f, g, h) = (t4, t5, t6, t7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> Shift3(Vector128<sbyte> v)
    {
        // an arithmetic shift of bytes
        var bias = Vector128.Create((byte)0x10);
        return (((v.AsUInt16() >>> 3).AsByte() & Vector128.Create((byte)0x1F) ^ bias) - bias).AsSByte();
    }

    /// <summary>Filters the edge in front of the sample at <paramref name="i"/>; false if that needs the 16 wide filter.</summary>
    private bool Narrow<TEdge>(byte[] a, int i, int stride, int kindA, int levelA, int kindB, int levelB) where TEdge : struct, IEdge
    {
        bool both = kindB != None;
        Vector128<byte> p3, p2, p1, p0, q0, q1, q2, q3;
        int o = TEdge.Columns ? i - 4 : i - 4 * stride;
        if (TEdge.Columns)
        {
            (p3, p2, p1, p0) = (LoadZip(a, o, stride, both), LoadZip(a, o + stride, stride, both), LoadZip(a, o + 2 * stride, stride, both), LoadZip(a, o + 3 * stride, stride, both));
            (q0, q1, q2, q3) = (LoadZip(a, o + 4 * stride, stride, both), LoadZip(a, o + 5 * stride, stride, both), LoadZip(a, o + 6 * stride, stride, both), LoadZip(a, o + 7 * stride, stride, both));
            // position bits: row 2 1 0, column 2 1 0, row 3
            Interleave(ref p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, ref q3);
            Interleave(ref p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, ref q3);
            Interleave(ref p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, ref q3);
            // now column 2 1 0, row 3 2 1 0
        }
        else
        {
            (p3, p2, p1, p0) = (LoadHalfOrAll(a, o, both), LoadHalfOrAll(a, o + stride, both), LoadHalfOrAll(a, o + 2 * stride, both), LoadHalfOrAll(a, o + 3 * stride, both));
            (q0, q1, q2, q3) = (LoadHalfOrAll(a, i, both), LoadHalfOrAll(a, i + stride, both), LoadHalfOrAll(a, i + 2 * stride, both), LoadHalfOrAll(a, i + 3 * stride, both));
        }

        Vector128<byte> dp = AbsDiff(p1, p0), dq = AbsDiff(q1, q0), inner = Vector128.Max(dp, dq), cross = AbsDiff(p0, q0);
        var steps = Vector128.Max(Vector128.Max(Vector128.Max(AbsDiff(p3, p2), AbsDiff(p2, p1)), Vector128.Max(AbsDiff(q2, q1), AbsDiff(q3, q2))), inner);
        var edge = Vector128.AddSaturate(Vector128.AddSaturate(cross, cross), (AbsDiff(p1, q1).AsUInt16() >>> 1).AsByte() & Vector128.Create((byte)0x7F));
        var over = Vector128.SubtractSaturate(steps, ByteHalves(_lim[levelA & 63], _lim[levelB & 63])) |
            Vector128.SubtractSaturate(edge, ByteHalves(_mblim[levelA & 63], _mblim[levelB & 63]));
        var narrow = Vector128.Equals(over, Vector128<byte>.Zero) & ByteHalves(-1, both ? -1 : 0);
        if (narrow == Vector128<byte>.Zero) return true;

        var flat = Vector128<byte>.Zero;
        if (kindA >= Wide8 || kindB >= Wide8)
        {
            var wide = Vector128.Max(inner, Vector128.Max(Vector128.Max(AbsDiff(p3, p0), AbsDiff(p2, p0)), Vector128.Max(AbsDiff(q2, q0), AbsDiff(q3, q0))));
            flat = Vector128.LessThanOrEqual(wide, Vector128<byte>.One) & narrow & ByteHalves(kindA >= Wide8 ? -1 : 0, kindB >= Wide8 ? -1 : 0);
            if (flat != Vector128<byte>.Zero && (kindA == Wide16 || kindB == Wide16)) return false;
            narrow = Vector128.AndNot(narrow, flat);
        }
        Vector128<byte> n1 = p1, n0 = p0, m0 = q0, m1 = q1, n2 = p2, m2 = q2;
        if (narrow != Vector128<byte>.Zero)
        {
            var sign = Vector128.Create((byte)0x80);
            Vector128<sbyte> s1 = (p1 ^ sign).AsSByte(), s0 = (p0 ^ sign).AsSByte(), r0 = (q0 ^ sign).AsSByte(), r1 = (q1 ^ sign).AsSByte();
            var flatEnough = Vector128.LessThanOrEqual(inner, ByteHalves(levelA >> 4, levelB >> 4)).AsSByte();
            var w = Vector128.AndNot(Vector128.SubtractSaturate(s1, r1), flatEnough);
            var d = Vector128.SubtractSaturate(r0, s0);
            w = Vector128.AddSaturate(Vector128.AddSaturate(Vector128.AddSaturate(w, d), d), d) & narrow.AsSByte();
            Vector128<sbyte> f1 = Shift3(Vector128.AddSaturate(w, Vector128.Create((sbyte)4))), f2 = Shift3(Vector128.AddSaturate(w, Vector128.Create((sbyte)3)));
            n0 = Vector128.AddSaturate(s0, f2).AsByte() ^ sign;
            m0 = Vector128.SubtractSaturate(r0, f1).AsByte() ^ sign;
            // (f1 + 1) >> 1 as an average of unsigned numbers; 0 where the narrow filter is off
            f1 = (Simd.Average(f1.AsByte() ^ sign, sign) ^ sign).AsSByte() & flatEnough & narrow.AsSByte();
            n1 = Vector128.AddSaturate(s1, f1).AsByte() ^ sign;
            m1 = Vector128.SubtractSaturate(r1, f1).AsByte() ^ sign;
        }
        if (flat == Vector128<byte>.Zero)
        {
            if (TEdge.Columns)
            {
                Vector128<short> x = Simd.ZipLow(n1, n0).AsInt16(), y = Simd.ZipLow(m0, m1).AsInt16();
                Store4Columns(a, i - 2, stride, Simd.ZipLow(x, y).AsUInt32(), Simd.ZipHigh(x, y).AsUInt32());
                if (!both) return true;
                (x, y) = (Simd.ZipHigh(n1, n0).AsInt16(), Simd.ZipHigh(m0, m1).AsInt16());
                Store4Columns(a, i - 2 + 8 * stride, stride, Simd.ZipLow(x, y).AsUInt32(), Simd.ZipHigh(x, y).AsUInt32());
                return true;
            }
            StoreHalfOrAll(a, i - 2 * stride, n1, both);
            StoreHalfOrAll(a, i - stride, n0, both);
            StoreHalfOrAll(a, i, m0, both);
            StoreHalfOrAll(a, i + stride, m1, both);
            return true;
        }

        Vector256<short> P3 = Simd.Widen16(p3), P2 = Simd.Widen16(p2), P1 = Simd.Widen16(p1), P0 = Simd.Widen16(p0);
        Vector256<short> Q0 = Simd.Widen16(q0), Q1 = Simd.Widen16(q1), Q2 = Simd.Widen16(q2), Q3 = Simd.Widen16(q3);
        var sum = P3 + P3 + P3 + P2 + P2 + P1 + P0 + Q0 + Vector256.Create((short)4);
        n2 = Vector128.ConditionalSelect(flat, Simd.PackUs(sum >>> 3), n2);
        sum += P1 + Q1 - P3 - P2;
        n1 = Vector128.ConditionalSelect(flat, Simd.PackUs(sum >>> 3), n1);
        sum += P0 + Q2 - P3 - P1;
        n0 = Vector128.ConditionalSelect(flat, Simd.PackUs(sum >>> 3), n0);
        sum += Q0 + Q3 - P3 - P0;
        m0 = Vector128.ConditionalSelect(flat, Simd.PackUs(sum >>> 3), m0);
        sum += Q1 + Q3 - P2 - Q0;
        m1 = Vector128.ConditionalSelect(flat, Simd.PackUs(sum >>> 3), m1);
        sum += Q2 + Q3 - P1 - Q1;
        m2 = Vector128.ConditionalSelect(flat, Simd.PackUs(sum >>> 3), m2);
        if (TEdge.Columns)
        {
            // from column 2 1 0, row 3 2 1 0 to row 3 2 1 0, column 2 1 0
            Interleave(ref p3, ref n2, ref n1, ref n0, ref m0, ref m1, ref m2, ref q3);
            Interleave(ref p3, ref n2, ref n1, ref n0, ref m0, ref m1, ref m2, ref q3);
            Interleave(ref p3, ref n2, ref n1, ref n0, ref m0, ref m1, ref m2, ref q3);
            StoreRowPair(a, o, stride, p3);
            StoreRowPair(a, o + 2 * stride, stride, n2);
            StoreRowPair(a, o + 4 * stride, stride, n1);
            StoreRowPair(a, o + 6 * stride, stride, n0);
            if (!both) return true;
            StoreRowPair(a, o + 8 * stride, stride, m0);
            StoreRowPair(a, o + 10 * stride, stride, m1);
            StoreRowPair(a, o + 12 * stride, stride, m2);
            StoreRowPair(a, o + 14 * stride, stride, q3);
            return true;
        }
        StoreHalfOrAll(a, i - 3 * stride, n2, both);
        StoreHalfOrAll(a, i - 2 * stride, n1, both);
        StoreHalfOrAll(a, i - stride, n0, both);
        StoreHalfOrAll(a, i, m0, both);
        StoreHalfOrAll(a, i + stride, m1, both);
        StoreHalfOrAll(a, i + 2 * stride, m2, both);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRowPair(byte[] a, int i, int stride, Vector128<byte> v)
    {
        Simd.Store8(a, i, v);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(a, i + stride, 8), v.AsUInt64().GetElement(1));
    }

    /// <summary>Writes eight rows of four samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store4Columns(byte[] a, int i, int stride, Vector128<uint> lo, Vector128<uint> hi)
    {
        Put(a, i, lo.ToScalar());
        Put(a, i += stride, lo.GetElement(1));
        Put(a, i += stride, lo.GetElement(2));
        Put(a, i += stride, lo.GetElement(3));
        Put(a, i += stride, hi.ToScalar());
        Put(a, i += stride, hi.GetElement(1));
        Put(a, i += stride, hi.GetElement(2));
        Put(a, i + stride, hi.GetElement(3));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Put(byte[] a, int i, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(a, i, 4), v);
    }
}
