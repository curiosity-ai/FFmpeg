// Port of the loop filters of libavcodec/vp8dsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Vpx;

/// <summary>VP7/VP8 loop filters for 16 samples along an edge (or 8 of each chroma plane).</summary>
internal static class Vp8LoopFilter
{
    /// <summary>The four samples on each side of an edge.</summary>
    private struct Edge
    {
        public Vector128<byte> P3, P2, P1, P0, Q0, Q1, Q2, Q3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> AbsDiff(Vector128<byte> a, Vector128<byte> b) => Vector128.SubtractSaturate(a, b) | Vector128.SubtractSaturate(b, a);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> LessOrEqual(Vector128<byte> a, Vector128<byte> b) => Vector128.Equals(Vector128.SubtractSaturate(a, b), default);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> SimpleMask(in Edge e, int lim, bool vp7)
    {
        var d = AbsDiff(e.P0, e.Q0);
        if (!vp7) d = Vector128.AddSaturate(Vector128.AddSaturate(d, d), (AbsDiff(e.P1, e.Q1) >>> 1));
        return LessOrEqual(d, Vector128.Create((byte)lim));
    }

    /// <summary>normal_limit and the inverse of hev.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> NormalMask(in Edge e, int limE, int limI, int thresh, bool vp7, out Vector128<byte> smooth)
    {
        var flat = Vector128.Max(AbsDiff(e.P1, e.P0), AbsDiff(e.Q1, e.Q0));
        smooth = LessOrEqual(flat, Vector128.Create((byte)thresh));
        var m = Vector128.Max(Vector128.Max(AbsDiff(e.P3, e.P2), AbsDiff(e.P2, e.P1)), Vector128.Max(AbsDiff(e.Q3, e.Q2), AbsDiff(e.Q2, e.Q1)));
        return LessOrEqual(Vector128.Max(m, flat), Vector128.Create((byte)limI)) & SimpleMask(e, limE, vp7);
    }

    /// <summary>filter_common; the lanes in <paramref name="tap2"/> use the two tap variant and also change P1 and Q1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Common(ref Edge e, Vector128<byte> mask, Vector128<byte> tap2, bool vp7)
    {
        var sign = Vector128.Create((byte)0x80);
        Vector128<sbyte> p1 = (e.P1 ^ sign).AsSByte(), p0 = (e.P0 ^ sign).AsSByte(), q0 = (e.Q0 ^ sign).AsSByte(), q1 = (e.Q1 ^ sign).AsSByte();
        var d = Vector128.SubtractSaturate(q0, p0);
        var a = Vector128.AndNot(Vector128.SubtractSaturate(p1, q1), tap2.AsSByte());
        a = Vector128.AddSaturate(Vector128.AddSaturate(Vector128.AddSaturate(a, d), d), d) & mask.AsSByte();
        var f1 = Shift3(Vector128.AddSaturate(a, Vector128.Create((sbyte)4)));
        var f2 = vp7 ? f1 + (Vector128.Equals(a & Vector128.Create((sbyte)7), Vector128.Create((sbyte)4)) & mask.AsSByte())
            : Shift3(Vector128.AddSaturate(a, Vector128.Create((sbyte)3)));
        e.P0 = Vector128.AddSaturate(p0, f2).AsByte() ^ sign;
        e.Q0 = Vector128.SubtractSaturate(q0, f1).AsByte() ^ sign;
        // (f1 + 1) >> 1 of values in -16..15
        var h = ((f1.AsByte() + Vector128.Create((byte)0x81)) >>> 1).AsSByte() - Vector128.Create((sbyte)0x40);
        h &= tap2.AsSByte();
        e.P1 = Vector128.AddSaturate(p1, h).AsByte() ^ sign;
        e.Q1 = Vector128.SubtractSaturate(q1, h).AsByte() ^ sign;
    }

    /// <summary>Arithmetic shift right by three.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> Shift3(Vector128<sbyte> v) =>
        ((v.AsByte() ^ Vector128.Create((byte)0x80)) >>> 3).AsSByte() - Vector128.Create((sbyte)0x10);

    /// <summary>filter_mbedge for the lanes in <paramref name="mask"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MbEdge(ref Edge e, Vector128<byte> mask)
    {
        var sign = Vector128.Create((byte)0x80);
        Vector128<sbyte> p1 = (e.P1 ^ sign).AsSByte(), p0 = (e.P0 ^ sign).AsSByte(), q0 = (e.Q0 ^ sign).AsSByte(), q1 = (e.Q1 ^ sign).AsSByte();
        var d = Vector128.SubtractSaturate(q0, p0);
        var w = Vector128.AddSaturate(Vector128.AddSaturate(Vector128.AddSaturate(Vector128.SubtractSaturate(p1, q1), d), d), d) & mask.AsSByte();
        var (lo, hi) = Vector128.Widen(w);
        Vector128<short> nine = Vector128.Create((short)9), r = Vector128.Create((short)63);
        lo *= nine;
        hi *= nine;
        Vector128<short> l = lo + r, h = hi + r;
        var a2 = PackLow(l >> 7, h >> 7);
        l += lo;
        h += hi;
        var a1 = PackLow(l >> 7, h >> 7);
        l += lo;
        h += hi;
        var a0 = PackLow(l >> 7, h >> 7);
        e.P2 = Vector128.AddSaturate((e.P2 ^ sign).AsSByte(), a2).AsByte() ^ sign;
        e.P1 = Vector128.AddSaturate(p1, a1).AsByte() ^ sign;
        e.P0 = Vector128.AddSaturate(p0, a0).AsByte() ^ sign;
        e.Q0 = Vector128.SubtractSaturate(q0, a0).AsByte() ^ sign;
        e.Q1 = Vector128.SubtractSaturate(q1, a1).AsByte() ^ sign;
        e.Q2 = Vector128.SubtractSaturate((e.Q2 ^ sign).AsSByte(), a2).AsByte() ^ sign;
    }

    // the values fit in 8 bits, so truncation is enough
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> PackLow(Vector128<short> lo, Vector128<short> hi) =>
        System.Runtime.Intrinsics.X86.Sse2.IsSupported ? System.Runtime.Intrinsics.X86.Sse2.PackSignedSaturate(lo, hi) : Vector128.Narrow(lo, hi);

    /// <summary>Filters a loaded edge; false when nothing changes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Normal(ref Edge e, int limE, int limI, int thresh, bool inner, bool vp7)
    {
        var mask = NormalMask(e, limE, limI, thresh, vp7, out var smooth);
        if (mask == Vector128<byte>.Zero) return false;
        if (inner) Common(ref e, mask, smooth, vp7);
        else
        {
            var high = Vector128.AndNot(mask, smooth);
            var low = mask & smooth;
            if (high != Vector128<byte>.Zero) Common(ref e, high, Vector128<byte>.Zero, vp7);
            if (low != Vector128<byte>.Zero) MbEdge(ref e, low);
        }
        return true;
    }

    /// <summary>The next row starting <paramref name="s"/> bytes later.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Next16(ref Span<byte> r, int s)
    {
        var v = Vector128.Create((ReadOnlySpan<byte>)r);
        r = r.Slice(s);
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Next8(ref Span<byte> r, int s)
    {
        var v = Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(r)).AsByte();
        r = r.Slice(s);
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Last8(Span<byte> r) => Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(r)).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> NextUv(ref Span<byte> u, ref Span<byte> v, int s) => Simd.Low64(Next8(ref u, s).AsInt32(), Next8(ref v, s).AsInt32()).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PutUv(ref Span<byte> u, ref Span<byte> v, int s, Vector128<byte> x)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(u, x.AsUInt64().ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(v, x.AsUInt64().GetElement(1));
        u = u.Slice(s);
        v = v.Slice(s);
    }

    /// <summary>v_loop_filter16y(_inner): horizontal edge above row <paramref name="o"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void V16(byte[] b, int o, int s, int limE, int limI, int thresh, bool inner, bool vp7)
    {
        var top = b.AsSpan(o - 4 * s, 7 * s + 16);
        var r = top;
        Edge e;
        e.P3 = Next16(ref r, s);
        e.P2 = Next16(ref r, s);
        e.P1 = Next16(ref r, s);
        e.P0 = Next16(ref r, s);
        e.Q0 = Next16(ref r, s);
        e.Q1 = Next16(ref r, s);
        e.Q2 = Next16(ref r, s);
        e.Q3 = Vector128.Create((ReadOnlySpan<byte>)r);
        if (!Normal(ref e, limE, limI, thresh, inner, vp7)) return;
        r = top.Slice(s);
        if (!inner) e.P2.CopyTo(r);
        r = r.Slice(s);
        e.P1.CopyTo(r);
        r = r.Slice(s);
        e.P0.CopyTo(r);
        r = r.Slice(s);
        e.Q0.CopyTo(r);
        r = r.Slice(s);
        e.Q1.CopyTo(r);
        if (!inner) e.Q2.CopyTo(r.Slice(s));
    }

    /// <summary>v_loop_filter8uv(_inner).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void V8Uv(byte[] bu, byte[] bv, int u, int v, int s, int limE, int limI, int thresh, bool inner, bool vp7)
    {
        Span<byte> topU = bu.AsSpan(u - 4 * s, 7 * s + 8), topV = bv.AsSpan(v - 4 * s, 7 * s + 8);
        Span<byte> ru = topU, rv = topV;
        Edge e;
        e.P3 = NextUv(ref ru, ref rv, s);
        e.P2 = NextUv(ref ru, ref rv, s);
        e.P1 = NextUv(ref ru, ref rv, s);
        e.P0 = NextUv(ref ru, ref rv, s);
        e.Q0 = NextUv(ref ru, ref rv, s);
        e.Q1 = NextUv(ref ru, ref rv, s);
        e.Q2 = NextUv(ref ru, ref rv, s);
        e.Q3 = Simd.Low64(Last8(ru).AsInt32(), Last8(rv).AsInt32()).AsByte();
        if (!Normal(ref e, limE, limI, thresh, inner, vp7)) return;
        int first = inner ? 2 * s : s;
        ru = topU.Slice(first);
        rv = topV.Slice(first);
        if (!inner) PutUv(ref ru, ref rv, s, e.P2);
        PutUv(ref ru, ref rv, s, e.P1);
        PutUv(ref ru, ref rv, s, e.P0);
        PutUv(ref ru, ref rv, s, e.Q0);
        PutUv(ref ru, ref rv, s, e.Q1);
        if (!inner) PutUv(ref ru, ref rv, s, e.Q2);
    }

    /// <summary>h_loop_filter16y(_inner): vertical edge left of column <paramref name="o"/>.</summary>
    public static void H16(byte[] b, int o, int s, int limE, int limI, int thresh, bool inner, bool vp7) =>
        H(b.AsSpan(o - 4), b.AsSpan(o - 4 + 8 * s), s, limE, limI, thresh, inner, vp7);

    /// <summary>h_loop_filter8uv(_inner).</summary>
    public static void H8Uv(byte[] bu, byte[] bv, int u, int v, int s, int limE, int limI, int thresh, bool inner, bool vp7) =>
        H(bu.AsSpan(u - 4), bv.AsSpan(v - 4), s, limE, limI, thresh, inner, vp7);

    /// <summary>Filters the column between the samples 3 and 4 of 8 rows at <paramref name="a"/> and 8 rows at <paramref name="b"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void H(Span<byte> a, Span<byte> b, int s, int limE, int limI, int thresh, bool inner, bool vp7)
    {
        Span<byte> ra = a, rb = b;
        var x0 = Simd.ZipLow(Next8(ref ra, s), Next8(ref rb, s));
        var x1 = Simd.ZipLow(Next8(ref ra, s), Next8(ref rb, s));
        var x2 = Simd.ZipLow(Next8(ref ra, s), Next8(ref rb, s));
        var x3 = Simd.ZipLow(Next8(ref ra, s), Next8(ref rb, s));
        var x4 = Simd.ZipLow(Next8(ref ra, s), Next8(ref rb, s));
        var x5 = Simd.ZipLow(Next8(ref ra, s), Next8(ref rb, s));
        var x6 = Simd.ZipLow(Next8(ref ra, s), Next8(ref rb, s));
        var x7 = Simd.ZipLow(Last8(ra), Last8(rb));
        Vector128<byte> y0 = Simd.ZipLow(x0, x4), y1 = Simd.ZipLow(x1, x5), y2 = Simd.ZipLow(x2, x6), y3 = Simd.ZipLow(x3, x7);
        Vector128<byte> y4 = Simd.ZipHigh(x0, x4), y5 = Simd.ZipHigh(x1, x5), y6 = Simd.ZipHigh(x2, x6), y7 = Simd.ZipHigh(x3, x7);
        Vector128<byte> z0 = Simd.ZipLow(y0, y2), z1 = Simd.ZipLow(y1, y3), z2 = Simd.ZipHigh(y0, y2), z3 = Simd.ZipHigh(y1, y3);
        Vector128<byte> z4 = Simd.ZipLow(y4, y6), z5 = Simd.ZipLow(y5, y7), z6 = Simd.ZipHigh(y4, y6), z7 = Simd.ZipHigh(y5, y7);
        Edge e;
        e.P3 = Simd.ZipLow(z0, z1);
        e.P2 = Simd.ZipHigh(z0, z1);
        e.P1 = Simd.ZipLow(z2, z3);
        e.P0 = Simd.ZipHigh(z2, z3);
        e.Q0 = Simd.ZipLow(z4, z5);
        e.Q1 = Simd.ZipHigh(z4, z5);
        e.Q2 = Simd.ZipLow(z6, z7);
        e.Q3 = Simd.ZipHigh(z6, z7);
        if (!Normal(ref e, limE, limI, thresh, inner, vp7)) return;
        if (inner)
        {
            Store4x16(a.Slice(2), b.Slice(2), s, e.P1, e.P0, e.Q0, e.Q1);
            return;
        }
        // transpose the 8 columns back to 16 rows
        Vector128<short> a0 = Simd.ZipLow(e.P3, e.P2).AsInt16(), a1 = Simd.ZipHigh(e.P3, e.P2).AsInt16(), a2 = Simd.ZipLow(e.P1, e.P0).AsInt16(), a3 = Simd.ZipHigh(e.P1, e.P0).AsInt16();
        Vector128<short> a4 = Simd.ZipLow(e.Q0, e.Q1).AsInt16(), a5 = Simd.ZipHigh(e.Q0, e.Q1).AsInt16(), a6 = Simd.ZipLow(e.Q2, e.Q3).AsInt16(), a7 = Simd.ZipHigh(e.Q2, e.Q3).AsInt16();
        a = Store8x4(a, s, Simd.ZipLow(a0, a2).AsInt32(), Simd.ZipLow(a4, a6).AsInt32());
        Store8x4(a.Slice(s), s, Simd.ZipHigh(a0, a2).AsInt32(), Simd.ZipHigh(a4, a6).AsInt32());
        b = Store8x4(b, s, Simd.ZipLow(a1, a3).AsInt32(), Simd.ZipLow(a5, a7).AsInt32());
        Store8x4(b.Slice(s), s, Simd.ZipHigh(a1, a3).AsInt32(), Simd.ZipHigh(a5, a7).AsInt32());
    }

    /// <summary>Writes four rows of 8 samples and returns the last one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Span<byte> Store8x4(Span<byte> d, int s, Vector128<int> l, Vector128<int> r)
    {
        Vector128<ulong> v = Simd.ZipLow(l, r).AsUInt64(), w = Simd.ZipHigh(l, r).AsUInt64();
        BinaryPrimitives.WriteUInt64LittleEndian(d, v.ToScalar());
        d = d.Slice(s);
        BinaryPrimitives.WriteUInt64LittleEndian(d, v.GetElement(1));
        d = d.Slice(s);
        BinaryPrimitives.WriteUInt64LittleEndian(d, w.ToScalar());
        d = d.Slice(s);
        BinaryPrimitives.WriteUInt64LittleEndian(d, w.GetElement(1));
        return d;
    }

    /// <summary>Writes four rows of 4 samples and returns the last one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Span<byte> Store4x4(Span<byte> d, int s, Vector128<short> v)
    {
        var i = v.AsInt32();
        BinaryPrimitives.WriteInt32LittleEndian(d, i.ToScalar());
        d = d.Slice(s);
        BinaryPrimitives.WriteInt32LittleEndian(d, i.GetElement(1));
        d = d.Slice(s);
        BinaryPrimitives.WriteInt32LittleEndian(d, i.GetElement(2));
        d = d.Slice(s);
        BinaryPrimitives.WriteInt32LittleEndian(d, i.GetElement(3));
        return d;
    }

    /// <summary>Writes four columns to 8 rows at <paramref name="a"/> and 8 rows at <paramref name="b"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store4x16(Span<byte> a, Span<byte> b, int s, Vector128<byte> c0, Vector128<byte> c1, Vector128<byte> c2, Vector128<byte> c3)
    {
        Vector128<short> a0 = Simd.ZipLow(c0, c1).AsInt16(), a1 = Simd.ZipHigh(c0, c1).AsInt16(), a2 = Simd.ZipLow(c2, c3).AsInt16(), a3 = Simd.ZipHigh(c2, c3).AsInt16();
        a = Store4x4(a, s, Simd.ZipLow(a0, a2));
        Store4x4(a.Slice(s), s, Simd.ZipHigh(a0, a2));
        b = Store4x4(b, s, Simd.ZipLow(a1, a3));
        Store4x4(b.Slice(s), s, Simd.ZipHigh(a1, a3));
    }

    /// <summary>v_loop_filter_simple.</summary>
    public static void SimpleV(byte[] b, int o, int s, int lim, bool vp7)
    {
        var e = new Edge { P1 = Simd.Load16(b, o - 2 * s), P0 = Simd.Load16(b, o - s), Q0 = Simd.Load16(b, o), Q1 = Simd.Load16(b, o + s) };
        var mask = SimpleMask(e, lim, vp7);
        if (mask == Vector128<byte>.Zero) return;
        Common(ref e, mask, Vector128<byte>.Zero, vp7);
        Simd.Store16(b, o - s, e.P0);
        Simd.Store16(b, o, e.Q0);
    }

    /// <summary>h_loop_filter_simple.</summary>
    public static void SimpleH(byte[] b, int o, int s, int lim, bool vp7)
    {
        o -= 2;
        var r0 = Load4x4(b, o, s);
        var r1 = Load4x4(b, o + 4 * s, s);
        var r2 = Load4x4(b, o + 8 * s, s);
        var r3 = Load4x4(b, o + 12 * s, s);
        // each register holds 4 rows of 4 samples; gather the columns
        var g = Vector128.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15);
        Vector128<int> c0 = Vector128.Shuffle(r0, g).AsInt32(), c1 = Vector128.Shuffle(r1, g).AsInt32(), c2 = Vector128.Shuffle(r2, g).AsInt32(), c3 = Vector128.Shuffle(r3, g).AsInt32();
        Simd.Transpose4(ref c0, ref c1, ref c2, ref c3);
        var e = new Edge { P1 = c0.AsByte(), P0 = c1.AsByte(), Q0 = c2.AsByte(), Q1 = c3.AsByte() };
        var mask = SimpleMask(e, lim, vp7);
        if (mask == Vector128<byte>.Zero) return;
        Common(ref e, mask, Vector128<byte>.Zero, vp7);
        Store4x16(b.AsSpan(o), b.AsSpan(o + 8 * s), s, e.P1, e.P0, e.Q0, e.Q1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load4x4(byte[] b, int o, int s) =>
        Simd.Low64(Simd.ZipLow(Simd.Load4(b, o).AsInt32(), Simd.Load4(b, o + s).AsInt32()), Simd.ZipLow(Simd.Load4(b, o + 2 * s).AsInt32(), Simd.Load4(b, o + 3 * s).AsInt32())).AsByte();
}
