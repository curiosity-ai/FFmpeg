// Port of the loop filters of libavcodec/vp9dsp_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.Vpx;

/// <summary>
/// The filters for 8 bit video. Decisions and the narrow filter work on bytes with saturation, so that the whole edge fits
/// into registers.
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

    /// <summary>Filters the edge in front of the sample at <paramref name="i"/>.</summary>
    private void Filter8<TEdge>(byte[] a, int i, int stride, int kindA, int levelA, int kindB, int levelB) where TEdge : struct, IEdge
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
        if (narrow == Vector128<byte>.Zero) return;

        var flat = Vector128<byte>.Zero;
        if (kindA >= Wide8 || kindB >= Wide8)
        {
            var wide = Vector128.Max(inner, Vector128.Max(Vector128.Max(AbsDiff(p3, p0), AbsDiff(p2, p0)), Vector128.Max(AbsDiff(q2, q0), AbsDiff(q3, q0))));
            flat = Vector128.LessThanOrEqual(wide, Vector128<byte>.One) & narrow & ByteHalves(kindA >= Wide8 ? -1 : 0, kindB >= Wide8 ? -1 : 0);
            narrow = Vector128.AndNot(narrow, flat);
        }
        Vector128<byte> n1 = p1, n0 = p0, m0 = q0, m1 = q1;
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
                if (!both) return;
                (x, y) = (Simd.ZipHigh(n1, n0).AsInt16(), Simd.ZipHigh(m0, m1).AsInt16());
                Store4Columns(a, i - 2 + 8 * stride, stride, Simd.ZipLow(x, y).AsUInt32(), Simd.ZipHigh(x, y).AsUInt32());
                return;
            }
            StoreHalfOrAll(a, i - 2 * stride, n1, both);
            StoreHalfOrAll(a, i - stride, n0, both);
            StoreHalfOrAll(a, i, m0, both);
            StoreHalfOrAll(a, i + stride, m1, both);
            return;
        }

        if (kindA == Wide16 || kindB == Wide16)
            Filter16<TEdge>(a, i, stride, both, p3, p2, p1, p0, q0, q1, q2, q3, n1, n0, m0, m1, flat, ByteHalves(kindA == Wide16 ? -1 : 0, kindB == Wide16 ? -1 : 0));
        else Flat8<TEdge>(a, i, stride, both, p3, p2, p1, p0, q0, q1, q2, q3, n1, n0, m0, m1, flat);
    }

    /// <summary>The filter that changes three samples on each side, where <paramref name="flat"/> is set. n and m are the results of the narrow one.</summary>
    private static void Flat8<TEdge>(byte[] a, int i, int stride, bool both, Vector128<byte> p3, Vector128<byte> p2, Vector128<byte> p1, Vector128<byte> p0,
        Vector128<byte> q0, Vector128<byte> q1, Vector128<byte> q2, Vector128<byte> q3, Vector128<byte> n1, Vector128<byte> n0, Vector128<byte> m0, Vector128<byte> m1, Vector128<byte> flat)
        where TEdge : struct, IEdge
    {
        Average7(p3, p2, p1, p0, q0, q1, q2, q3, ref n1, ref n0, ref m0, ref m1, flat, out var n2, out var m2);
        if (TEdge.Columns)
        {
            Store8Columns(a, i - 4, stride, both, p3, n2, n1, n0, m0, m1, m2, q3);
            return;
        }
        StoreHalfOrAll(a, i - 3 * stride, n2, both);
        StoreHalfOrAll(a, i - 2 * stride, n1, both);
        StoreHalfOrAll(a, i - stride, n0, both);
        StoreHalfOrAll(a, i, m0, both);
        StoreHalfOrAll(a, i + stride, m1, both);
        StoreHalfOrAll(a, i + 2 * stride, m2, both);
    }

    /// <summary>The averages over seven samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Average7(Vector128<byte> p3, Vector128<byte> p2, Vector128<byte> p1, Vector128<byte> p0, Vector128<byte> q0, Vector128<byte> q1, Vector128<byte> q2, Vector128<byte> q3,
        ref Vector128<byte> n1, ref Vector128<byte> n0, ref Vector128<byte> m0, ref Vector128<byte> m1, Vector128<byte> flat, out Vector128<byte> n2, out Vector128<byte> m2)
    {
        Vector256<short> P3 = Simd.Widen16(p3), P2 = Simd.Widen16(p2), P1 = Simd.Widen16(p1), P0 = Simd.Widen16(p0);
        Vector256<short> Q0 = Simd.Widen16(q0), Q1 = Simd.Widen16(q1), Q2 = Simd.Widen16(q2), Q3 = Simd.Widen16(q3);
        var sum = P3 + P3 + P3 + P2 + P2 + P1 + P0 + Q0 + Vector256.Create((short)4);
        n2 = Vector128.ConditionalSelect(flat, Simd.PackUs(sum >>> 3), p2);
        sum += P1 + Q1 - P3 - P2;
        n1 = Vector128.ConditionalSelect(flat, Simd.PackUs(sum >>> 3), n1);
        sum += P0 + Q2 - P3 - P1;
        n0 = Vector128.ConditionalSelect(flat, Simd.PackUs(sum >>> 3), n0);
        sum += Q0 + Q3 - P3 - P0;
        m0 = Vector128.ConditionalSelect(flat, Simd.PackUs(sum >>> 3), m0);
        sum += Q1 + Q3 - P2 - Q0;
        m1 = Vector128.ConditionalSelect(flat, Simd.PackUs(sum >>> 3), m1);
        sum += Q2 + Q3 - P1 - Q1;
        m2 = Vector128.ConditionalSelect(flat, Simd.PackUs(sum >>> 3), q2);
    }

    /// <summary>The filters for edges of large transforms: seven samples on each side change where eight are flat.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Filter16<TEdge>(byte[] a, int i, int stride, bool both, Vector128<byte> p3, Vector128<byte> p2, Vector128<byte> p1, Vector128<byte> p0,
        Vector128<byte> q0, Vector128<byte> q1, Vector128<byte> q2, Vector128<byte> q3, Vector128<byte> n1, Vector128<byte> n0, Vector128<byte> m0, Vector128<byte> m1, Vector128<byte> flat,
        Vector128<byte> wide) where TEdge : struct, IEdge
    {
        Vector128<byte> p7, p6, p5, p4, q4, q5, q6, q7;
        if (TEdge.Columns)
        {
            Load4Columns(a, i - 8, stride, both, out p7, out p6, out p5, out p4);
            Load4Columns(a, i + 4, stride, both, out q4, out q5, out q6, out q7);
        }
        else
        {
            (p7, p6, p5, p4) = (LoadHalfOrAll(a, i - 8 * stride, both), LoadHalfOrAll(a, i - 7 * stride, both), LoadHalfOrAll(a, i - 6 * stride, both), LoadHalfOrAll(a, i - 5 * stride, both));
            (q4, q5, q6, q7) = (LoadHalfOrAll(a, i + 4 * stride, both), LoadHalfOrAll(a, i + 5 * stride, both), LoadHalfOrAll(a, i + 6 * stride, both), LoadHalfOrAll(a, i + 7 * stride, both));
        }
        var far = Vector128.Max(
            Vector128.Max(Vector128.Max(AbsDiff(p7, p0), AbsDiff(p6, p0)), Vector128.Max(AbsDiff(p5, p0), AbsDiff(p4, p0))),
            Vector128.Max(Vector128.Max(AbsDiff(q4, q0), AbsDiff(q5, q0)), Vector128.Max(AbsDiff(q6, q0), AbsDiff(q7, q0))));
        var flat16 = Vector128.LessThanOrEqual(far, Vector128<byte>.One) & flat & wide;
        if (flat16 == Vector128<byte>.Zero)
        {
            Flat8<TEdge>(a, i, stride, both, p3, p2, p1, p0, q0, q1, q2, q3, n1, n0, m0, m1, flat);
            return;
        }
        Vector128<byte> n2 = p2, m2 = q2;
        if (flat16 != flat) Average7(p3, p2, p1, p0, q0, q1, q2, q3, ref n1, ref n0, ref m0, ref m1, flat, out n2, out m2);

        Vector256<short> P7 = Simd.Widen16(p7), P6 = Simd.Widen16(p6), P5 = Simd.Widen16(p5), P4 = Simd.Widen16(p4), P3 = Simd.Widen16(p3), P2 = Simd.Widen16(p2), P1 = Simd.Widen16(p1), P0 = Simd.Widen16(p0);
        Vector256<short> Q0 = Simd.Widen16(q0), Q1 = Simd.Widen16(q1), Q2 = Simd.Widen16(q2), Q3 = Simd.Widen16(q3), Q4 = Simd.Widen16(q4), Q5 = Simd.Widen16(q5), Q6 = Simd.Widen16(q6), Q7 = Simd.Widen16(q7);
        var sum = (P7 << 3) - P7 + P6 + P6 + P5 + P4 + P3 + P2 + P1 + P0 + Q0 + Vector256.Create((short)8);
        var n6 = Vector128.ConditionalSelect(flat16, Simd.PackUs(sum >>> 4), p6);
        sum += P5 + Q1 - P7 - P6;
        var n5 = Vector128.ConditionalSelect(flat16, Simd.PackUs(sum >>> 4), p5);
        sum += P4 + Q2 - P7 - P5;
        var n4 = Vector128.ConditionalSelect(flat16, Simd.PackUs(sum >>> 4), p4);
        sum += P3 + Q3 - P7 - P4;
        var n3 = Vector128.ConditionalSelect(flat16, Simd.PackUs(sum >>> 4), p3);
        sum += P2 + Q4 - P7 - P3;
        n2 = Vector128.ConditionalSelect(flat16, Simd.PackUs(sum >>> 4), n2);
        sum += P1 + Q5 - P7 - P2;
        n1 = Vector128.ConditionalSelect(flat16, Simd.PackUs(sum >>> 4), n1);
        sum += P0 + Q6 - P7 - P1;
        n0 = Vector128.ConditionalSelect(flat16, Simd.PackUs(sum >>> 4), n0);
        sum += Q0 + Q7 - P7 - P0;
        m0 = Vector128.ConditionalSelect(flat16, Simd.PackUs(sum >>> 4), m0);
        sum += Q1 + Q7 - P6 - Q0;
        m1 = Vector128.ConditionalSelect(flat16, Simd.PackUs(sum >>> 4), m1);
        sum += Q2 + Q7 - P5 - Q1;
        m2 = Vector128.ConditionalSelect(flat16, Simd.PackUs(sum >>> 4), m2);
        sum += Q3 + Q7 - P4 - Q2;
        var m3 = Vector128.ConditionalSelect(flat16, Simd.PackUs(sum >>> 4), q3);
        sum += Q4 + Q7 - P3 - Q3;
        var m4 = Vector128.ConditionalSelect(flat16, Simd.PackUs(sum >>> 4), q4);
        sum += Q5 + Q7 - P2 - Q4;
        var m5 = Vector128.ConditionalSelect(flat16, Simd.PackUs(sum >>> 4), q5);
        sum += Q6 + Q7 - P1 - Q5;
        var m6 = Vector128.ConditionalSelect(flat16, Simd.PackUs(sum >>> 4), q6);
        if (!TEdge.Columns)
        {
            StoreHalfOrAll(a, i - 7 * stride, n6, both);
            StoreHalfOrAll(a, i - 6 * stride, n5, both);
            StoreHalfOrAll(a, i - 5 * stride, n4, both);
            StoreHalfOrAll(a, i - 4 * stride, n3, both);
            StoreHalfOrAll(a, i - 3 * stride, n2, both);
            StoreHalfOrAll(a, i - 2 * stride, n1, both);
            StoreHalfOrAll(a, i - stride, n0, both);
            StoreHalfOrAll(a, i, m0, both);
            StoreHalfOrAll(a, i + stride, m1, both);
            StoreHalfOrAll(a, i + 2 * stride, m2, both);
            StoreHalfOrAll(a, i + 3 * stride, m3, both);
            StoreHalfOrAll(a, i + 4 * stride, m4, both);
            StoreHalfOrAll(a, i + 5 * stride, m5, both);
            StoreHalfOrAll(a, i + 6 * stride, m6, both);
            return;
        }
        Store8Columns(a, i - 8, stride, both, p7, n6, n5, n4, n3, n2, n1, n0);
        Store8Columns(a, i, stride, both, m0, m1, m2, m3, m4, m5, m6, q7);
    }

    /// <summary>Four columns of 8 or 16 rows as vectors.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Load4Columns(byte[] a, int i, int stride, bool both, out Vector128<byte> c0, out Vector128<byte> c1, out Vector128<byte> c2, out Vector128<byte> c3)
    {
        var s = new ReadOnlySpan<byte>(a, i, (both ? 15 : 7) * stride + 4);
        Vector128<uint> r0 = Load4Rows(s, stride), r1 = Load4Rows(s.Slice(4 * stride), stride), r2 = default, r3 = default;
        if (both)
        {
            r2 = Load4Rows(s.Slice(8 * stride), stride);
            r3 = Load4Rows(s.Slice(12 * stride), stride);
        }
        // the bytes of a column next to each other, then the columns of all rows together
        var order = Vector128.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15);
        r0 = Vector128.Shuffle(r0.AsByte(), order).AsUInt32();
        r1 = Vector128.Shuffle(r1.AsByte(), order).AsUInt32();
        r2 = Vector128.Shuffle(r2.AsByte(), order).AsUInt32();
        r3 = Vector128.Shuffle(r3.AsByte(), order).AsUInt32();
        Vector128<int> lo0 = Simd.ZipLow(r0.AsInt32(), r1.AsInt32()), hi0 = Simd.ZipHigh(r0.AsInt32(), r1.AsInt32()), lo1 = Simd.ZipLow(r2.AsInt32(), r3.AsInt32()), hi1 = Simd.ZipHigh(r2.AsInt32(), r3.AsInt32());
        c0 = Simd.Low64(lo0, lo1).AsByte();
        c1 = Simd.High64(lo0, lo1).AsByte();
        c2 = Simd.Low64(hi0, hi1).AsByte();
        c3 = Simd.High64(hi0, hi1).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> Load4Rows(ReadOnlySpan<byte> s, int stride) => Vector128.Create(
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(s), System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(stride)),
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(2 * stride)), System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(3 * stride)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store8Columns(byte[] a, int o, int stride, bool both, Vector128<byte> c0, Vector128<byte> c1, Vector128<byte> c2, Vector128<byte> c3,
        Vector128<byte> c4, Vector128<byte> c5, Vector128<byte> c6, Vector128<byte> c7)
    {
        // from column 2 1 0, row 3 2 1 0 to row 3 2 1 0, column 2 1 0
        Interleave(ref c0, ref c1, ref c2, ref c3, ref c4, ref c5, ref c6, ref c7);
        Interleave(ref c0, ref c1, ref c2, ref c3, ref c4, ref c5, ref c6, ref c7);
        Interleave(ref c0, ref c1, ref c2, ref c3, ref c4, ref c5, ref c6, ref c7);
        StoreRowPair(a, o, stride, c0);
        StoreRowPair(a, o + 2 * stride, stride, c1);
        StoreRowPair(a, o + 4 * stride, stride, c2);
        StoreRowPair(a, o + 6 * stride, stride, c3);
        if (!both) return;
        StoreRowPair(a, o + 8 * stride, stride, c4);
        StoreRowPair(a, o + 10 * stride, stride, c5);
        StoreRowPair(a, o + 12 * stride, stride, c6);
        StoreRowPair(a, o + 14 * stride, stride, c7);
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
