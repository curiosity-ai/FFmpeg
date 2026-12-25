// Port of the motion compensation functions of libavcodec/vp9dsp_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.Vpx;

/// <summary>
/// 8 bit prediction without a buffer between the two passes: the filtered rows stay in registers until the vertical filter has used them. Every 128 bit lane holds up to
/// eight samples of a row, twice after the horizontal filter. All blocks have a multiple of four rows.
/// </summary>
internal sealed partial class Vp9Mc
{
    private interface IPasses
    {
        static abstract bool Hor { get; }
        static abstract bool Ver { get; }
    }
    private readonly struct HorOnly : IPasses { public static bool Hor => true; public static bool Ver => false; }
    private readonly struct VerOnly : IPasses { public static bool Hor => false; public static bool Ver => true; }
    private readonly struct Both : IPasses { public static bool Hor => true; public static bool Ver => true; }

    private static bool Fused512 => Avx512BW.IsSupported && AvxVnni.V512.IsSupported;

    private void Fused<S, D>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int fx, int fy) where S : struct, IVp9Store where D : struct, IPasses
    {
        if (D.Hor) s -= 3;
        if (D.Ver) s -= 3 * ss;
        if (Fused512)
        {
            if (w == 4) Narrow512<S, D, Size4>(dst, d, ds, src, s, ss, h, fx, fy);
            else if (w == 8) Narrow512<S, D, Size8>(dst, d, ds, src, s, ss, h, fx, fy);
            else if (w == 16) Medium512<S, D>(dst, d, ds, src, s, ss, h, fx, fy);
            else
                for (int x = 0; x < w; x += 32) Wide512<S, D>(dst, d + x, ds, src, s + x, ss, h, fx, fy);
        }
        else if (w == 4) Narrow256<S, D, Size4>(dst, d, ds, src, s, ss, h, fx, fy);
        else if (w == 8) Narrow256<S, D, Size8>(dst, d, ds, src, s, ss, h, fx, fy);
        else if (w == 16) Medium256<S, D>(dst, d, ds, src, s, ss, h, fx, fy);
        else Wide256<S, D>(dst, d, ds, src, s, ss, w, h, fx, fy);
    }

    // --- 512 bit ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<sbyte> Quad512(int f, int i) => Vector512.Create(System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(ByteTaps.AsSpan(f + 4 * i, 4))).AsSByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<sbyte> Pair512(int f, int i) => Vector512.Create(System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(ByteTaps.AsSpan(f + 2 * i, 2))).AsSByte();

    /// <summary>The horizontal filter for the first eight (or four) samples of each lane, as bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> Filter512<W>(Vector512<byte> v, Vector512<sbyte> k0, Vector512<sbyte> k1) where W : struct, IVp9Size
    {
        var round = Vector512.Create(64);
        var steps = Vector512.Create(Vector256.Create(Vector128.Create((byte)0, 1, 2, 3, 1, 2, 3, 4, 2, 3, 4, 5, 3, 4, 5, 6), Vector128.Create((byte)0, 1, 2, 3, 1, 2, 3, 4, 2, 3, 4, 5, 3, 4, 5, 6)),
            Vector256.Create(Vector128.Create((byte)0, 1, 2, 3, 1, 2, 3, 4, 2, 3, 4, 5, 3, 4, 5, 6), Vector128.Create((byte)0, 1, 2, 3, 1, 2, 3, 4, 2, 3, 4, 5, 3, 4, 5, 6)));
        var four = Vector512.Create((byte)4);
        var middle = Avx512BW.Shuffle(v, steps + four);
        var a = AvxVnni.V512.MultiplyWideningAndAdd(AvxVnni.V512.MultiplyWideningAndAdd(round, Avx512BW.Shuffle(v, steps), k0), middle, k1);
        var b = a;
        if (W.Log2 == 3) b = AvxVnni.V512.MultiplyWideningAndAdd(AvxVnni.V512.MultiplyWideningAndAdd(round, middle, k0), Avx512BW.Shuffle(v, steps + Vector512.Create((byte)8)), k1);
        var r = Avx512BW.PackSignedSaturate(a, b) >> 7;
        return Avx512BW.PackUnsignedSaturate(r, r);
    }

    /// <summary>The vertical filter for interleaved rows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<short> Sum512(Vector512<byte> p0, Vector512<byte> p1, Vector512<byte> p2, Vector512<byte> p3, Vector512<sbyte> c0, Vector512<sbyte> c1, Vector512<sbyte> c2, Vector512<sbyte> c3)
    {
        Vector512<short> b = Avx512BW.MultiplyAddAdjacent(p1, c1), c = Avx512BW.MultiplyAddAdjacent(p2, c2);
        var v = Avx512BW.AddSaturate(Avx512BW.MultiplyAddAdjacent(p0, c0) + Avx512BW.MultiplyAddAdjacent(p3, c3) + Avx512BW.Min(b, c), Avx512BW.Max(b, c));
        return Avx512BW.MultiplyHighRoundScale(v, Vector512.Create((short)256));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> FourRows(byte[] a, int i, int j, int k, int l)
    {
        var v = Simd.Load16(a, i).ToVector256().ToVector512();
        v = Avx512F.InsertVector128(v.AsInt32(), Simd.Load16(a, j).AsInt32(), 1).AsByte();
        v = Avx512F.InsertVector128(v.AsInt32(), Simd.Load16(a, k).AsInt32(), 2).AsByte();
        return Avx512F.InsertVector128(v.AsInt32(), Simd.Load16(a, l).AsInt32(), 3).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store<S, W>(byte[] dst, int d, Vector128<byte> v) where S : struct, IVp9Store where W : struct, IVp9Size
    {
        if (W.Log2 == 2) Simd.Store4(dst, d, S.Average ? Sse2.Average(v, Simd.Load4(dst, d)) : v);
        else Simd.Store8(dst, d, S.Average ? Sse2.Average(v, Simd.Load8(dst, d)) : v);
    }

    /// <summary>4 or 8 samples per row, four rows at a time.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Narrow512<S, D, W>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int h, int fx, int fy)
        where S : struct, IVp9Store where D : struct, IPasses where W : struct, IVp9Size
    {
        Vector512<sbyte> k0 = Quad512(fx, 0), k1 = Quad512(fx, 1), c0 = Pair512(fy, 0), c1 = Pair512(fy, 1), c2 = Pair512(fy, 2), c3 = Pair512(fy, 3);
        Vector512<byte> last = default, p0 = default, p1 = default;
        if (D.Ver)
        {
            var a = FourRows(src, s, s, s + ss, s + 2 * ss);
            s += 3 * ss;
            last = FourRows(src, s, s + ss, s + 2 * ss, s + 3 * ss);
            s += 4 * ss;
            if (D.Hor) (a, last) = (Filter512<W>(a, k0, k1), Filter512<W>(last, k0, k1));
            p1 = Avx512BW.UnpackLow(Avx512F.AlignRight64(last.AsInt64(), a.AsInt64(), 6).AsByte(), last);
            a = Avx512BW.UnpackLow(Avx512F.AlignRight64(a.AsInt64(), a.AsInt64(), 6).AsByte(), a);
            p0 = Avx512F.AlignRight64(p1.AsInt64(), a.AsInt64(), 4).AsByte();
        }
        while (true)
        {
            var v = FourRows(src, s, s + ss, s + 2 * ss, s + 3 * ss);
            if (D.Hor) v = Filter512<W>(v, k0, k1);
            if (D.Ver)
            {
                var p3 = Avx512BW.UnpackLow(Avx512F.AlignRight64(v.AsInt64(), last.AsInt64(), 6).AsByte(), v);
                var p2 = Avx512F.AlignRight64(p3.AsInt64(), p1.AsInt64(), 4).AsByte();
                var r = Sum512(p0, p1, p2, p3, c0, c1, c2, c3);
                last = v;
                p0 = p2;
                p1 = p3;
                v = Avx512BW.PackUnsignedSaturate(r, r);
            }
            Store<S, W>(dst, d, v.GetLower().GetLower());
            Store<S, W>(dst, d + ds, Avx512F.ExtractVector128(v, 1));
            Store<S, W>(dst, d + 2 * ds, Avx512F.ExtractVector128(v, 2));
            Store<S, W>(dst, d + 3 * ds, Avx512F.ExtractVector128(v, 3));
            if ((h -= 4) == 0) return;
            d += 4 * ds;
            s += 4 * ss;
        }
    }

    /// <summary>The first or only halves of the quadwords of all lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> EvenQuads(Vector512<byte> v) => Avx512F.PermuteVar8x64(v.AsInt64(), Vector512.Create(0L, 2, 4, 6, 0, 2, 4, 6)).AsByte().GetLower();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> TwoRows<D>(byte[] a, int i, int j) where D : struct, IPasses
    {
        if (D.Hor) return FourRows(a, i, i + 8, j, j + 8);
        // samples 0-7, 8-15 of both rows
        var v = Avx512F.InsertVector128(Simd.Load16(a, i).ToVector256().ToVector512().AsInt32(), Simd.Load16(a, j).AsInt32(), 1).AsInt64();
        return Avx512F.PermuteVar8x64(v, Vector512.Create(0L, 0, 1, 1, 2, 2, 3, 3)).AsByte();
    }

    /// <summary>16 samples per row, two rows at a time.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Medium512<S, D>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int h, int fx, int fy) where S : struct, IVp9Store where D : struct, IPasses
    {
        Vector512<sbyte> k0 = Quad512(fx, 0), k1 = Quad512(fx, 1), c0 = Pair512(fy, 0), c1 = Pair512(fy, 1), c2 = Pair512(fy, 2), c3 = Pair512(fy, 3);
        Vector512<byte> last = default, p0 = default, p1 = default, p2 = default;
        if (D.Ver)
        {
            Vector512<byte> a = TwoRows<D>(src, s, s), b = TwoRows<D>(src, s + ss, s + 2 * ss), c = TwoRows<D>(src, s + 3 * ss, s + 4 * ss);
            last = TwoRows<D>(src, s + 5 * ss, s + 6 * ss);
            s += 7 * ss;
            if (D.Hor) (a, b, c, last) = (Filter512<Size8>(a, k0, k1), Filter512<Size8>(b, k0, k1), Filter512<Size8>(c, k0, k1), Filter512<Size8>(last, k0, k1));
            p0 = Avx512BW.UnpackLow(Avx512F.AlignRight64(b.AsInt64(), a.AsInt64(), 4).AsByte(), b);
            p1 = Avx512BW.UnpackLow(Avx512F.AlignRight64(c.AsInt64(), b.AsInt64(), 4).AsByte(), c);
            p2 = Avx512BW.UnpackLow(Avx512F.AlignRight64(last.AsInt64(), c.AsInt64(), 4).AsByte(), last);
        }
        while (true)
        {
            var v = TwoRows<D>(src, s, s + ss);
            if (D.Hor) v = Filter512<Size8>(v, k0, k1);
            if (D.Ver)
            {
                var p3 = Avx512BW.UnpackLow(Avx512F.AlignRight64(v.AsInt64(), last.AsInt64(), 4).AsByte(), v);
                var r = Sum512(p0, p1, p2, p3, c0, c1, c2, c3);
                last = v;
                p0 = p1;
                p1 = p2;
                p2 = p3;
                v = Avx512BW.PackUnsignedSaturate(r, r);
            }
            var o = EvenQuads(v);
            Vector128<byte> x = o.GetLower(), y = o.GetUpper();
            if (S.Average) (x, y) = (Sse2.Average(x, Simd.Load16(dst, d)), Sse2.Average(y, Simd.Load16(dst, d + ds)));
            Simd.Store16(dst, d, x);
            Simd.Store16(dst, d + ds, y);
            if ((h -= 2) == 0) return;
            d += 2 * ds;
            s += 2 * ss;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> OneRow<D>(byte[] a, int i) where D : struct, IPasses => D.Hor
        ? Avx512F.PermuteVar8x64(Vector512.Create(new ReadOnlySpan<byte>(a, i, 64)).AsInt64(), Vector512.Create(0L, 1, 1, 2, 2, 3, 3, 4)).AsByte()
        : Avx512F.PermuteVar8x64(Load32(a, i).ToVector512().AsInt64(), Vector512.Create(0L, 0, 1, 1, 2, 2, 3, 3)).AsByte();

    /// <summary>32 samples per row.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Wide512<S, D>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int h, int fx, int fy) where S : struct, IVp9Store where D : struct, IPasses
    {
        Vector512<sbyte> k0 = Quad512(fx, 0), k1 = Quad512(fx, 1), c0 = Pair512(fy, 0), c1 = Pair512(fy, 1), c2 = Pair512(fy, 2), c3 = Pair512(fy, 3);
        Vector512<byte> last = default, p0 = default, p1 = default, p2 = default, p3 = default, p4 = default, p5 = default;
        if (D.Ver)
        {
            Vector512<byte> r0 = OneRow<D>(src, s), r1 = OneRow<D>(src, s + ss), r2 = OneRow<D>(src, s + 2 * ss), r3 = OneRow<D>(src, s + 3 * ss), r4 = OneRow<D>(src, s + 4 * ss), r5 = OneRow<D>(src, s + 5 * ss);
            last = OneRow<D>(src, s + 6 * ss);
            s += 7 * ss;
            if (D.Hor)
            {
                (r0, r1, r2, r3) = (Filter512<Size8>(r0, k0, k1), Filter512<Size8>(r1, k0, k1), Filter512<Size8>(r2, k0, k1), Filter512<Size8>(r3, k0, k1));
                (r4, r5, last) = (Filter512<Size8>(r4, k0, k1), Filter512<Size8>(r5, k0, k1), Filter512<Size8>(last, k0, k1));
            }
            (p0, p1, p2) = (Avx512BW.UnpackLow(r0, r1), Avx512BW.UnpackLow(r1, r2), Avx512BW.UnpackLow(r2, r3));
            (p3, p4, p5) = (Avx512BW.UnpackLow(r3, r4), Avx512BW.UnpackLow(r4, r5), Avx512BW.UnpackLow(r5, last));
        }
        while (true)
        {
            var v = OneRow<D>(src, s);
            if (D.Hor) v = Filter512<Size8>(v, k0, k1);
            if (D.Ver)
            {
                var p6 = Avx512BW.UnpackLow(last, v);
                var r = Sum512(p0, p2, p4, p6, c0, c1, c2, c3);
                last = v;
                p0 = p1;
                p1 = p2;
                p2 = p3;
                p3 = p4;
                p4 = p5;
                p5 = p6;
                v = Avx512BW.PackUnsignedSaturate(r, r);
            }
            var o = EvenQuads(v);
            if (S.Average) o = Avx2.Average(o, Load32(dst, d));
            Store32(dst, d, o);
            if (--h == 0) return;
            d += ds;
            s += ss;
        }
    }

    // --- 256 bit ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> TwoLanes(byte[] a, int i, int j) => Vector256.Create(Simd.Load16(a, i), Simd.Load16(a, j));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Filter256<W>(Vector256<byte> v, Vector256<sbyte> k0, Vector256<sbyte> k1, Vector256<sbyte> k2, Vector256<sbyte> k3) where W : struct, IVp9Size
    {
        var r = Row(v, k0, k1, k2, k3, 1 << W.Log2);
        return Avx2.PackUnsignedSaturate(r, r);
    }

    /// <summary>4 or 8 samples per row, two rows at a time.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Narrow256<S, D, W>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int h, int fx, int fy)
        where S : struct, IVp9Store where D : struct, IPasses where W : struct, IVp9Size
    {
        ReadOnlySpan<byte> tx = ByteTaps.AsSpan(fx, 8), ty = ByteTaps.AsSpan(fy, 8);
        Vector256<sbyte> k0 = RowTaps(tx, 0), k1 = RowTaps(tx, 1), k2 = RowTaps(tx, 2), k3 = RowTaps(tx, 3), c0 = TapPair(ty, 0), c1 = TapPair(ty, 1), c2 = TapPair(ty, 2), c3 = TapPair(ty, 3);
        Vector256<byte> last = default, p0 = default, p1 = default, p2 = default;
        if (D.Ver)
        {
            Vector256<byte> a = TwoLanes(src, s, s), b = TwoLanes(src, s + ss, s + 2 * ss), c = TwoLanes(src, s + 3 * ss, s + 4 * ss);
            last = TwoLanes(src, s + 5 * ss, s + 6 * ss);
            s += 7 * ss;
            if (D.Hor) (a, b, c, last) = (Filter256<W>(a, k0, k1, k2, k3), Filter256<W>(b, k0, k1, k2, k3), Filter256<W>(c, k0, k1, k2, k3), Filter256<W>(last, k0, k1, k2, k3));
            p0 = Avx2.UnpackLow(Avx2.Permute2x128(a, b, 0x21), b);
            p1 = Avx2.UnpackLow(Avx2.Permute2x128(b, c, 0x21), c);
            p2 = Avx2.UnpackLow(Avx2.Permute2x128(c, last, 0x21), last);
        }
        while (true)
        {
            var v = TwoLanes(src, s, s + ss);
            if (D.Hor) v = Filter256<W>(v, k0, k1, k2, k3);
            if (D.Ver)
            {
                var p3 = Avx2.UnpackLow(Avx2.Permute2x128(last, v, 0x21), v);
                var r = Sum(Avx2.MultiplyAddAdjacent(p0, c0), Avx2.MultiplyAddAdjacent(p1, c1), Avx2.MultiplyAddAdjacent(p2, c2), Avx2.MultiplyAddAdjacent(p3, c3));
                last = v;
                p0 = p1;
                p1 = p2;
                p2 = p3;
                v = Avx2.PackUnsignedSaturate(r, r);
            }
            Store<S, W>(dst, d, v.GetLower());
            Store<S, W>(dst, d + ds, v.GetUpper());
            if ((h -= 2) == 0) return;
            d += 2 * ds;
            s += 2 * ss;
        }
    }

    /// <summary>16 samples per row.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Medium256<S, D>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int h, int fx, int fy) where S : struct, IVp9Store where D : struct, IPasses
    {
        ReadOnlySpan<byte> tx = ByteTaps.AsSpan(fx, 8), ty = ByteTaps.AsSpan(fy, 8);
        Vector256<sbyte> k0 = RowTaps(tx, 0), k1 = RowTaps(tx, 1), k2 = RowTaps(tx, 2), k3 = RowTaps(tx, 3), c0 = TapPair(ty, 0), c1 = TapPair(ty, 1), c2 = TapPair(ty, 2), c3 = TapPair(ty, 3);
        Vector256<byte> last = default, p0 = default, p1 = default, p2 = default, p3 = default, p4 = default, p5 = default;
        if (D.Ver)
        {
            var a = TwoLanes(src, s, s + 8);
            if (D.Hor) a = Filter256<Size8>(a, k0, k1, k2, k3);
            p0 = Next(src, s += ss, ref a, k0, k1, k2, k3);
            p1 = Next(src, s += ss, ref a, k0, k1, k2, k3);
            p2 = Next(src, s += ss, ref a, k0, k1, k2, k3);
            p3 = Next(src, s += ss, ref a, k0, k1, k2, k3);
            p4 = Next(src, s += ss, ref a, k0, k1, k2, k3);
            p5 = Next(src, s += ss, ref a, k0, k1, k2, k3);
            s += ss;
            last = a;
        }
        while (true)
        {
            var v = TwoLanes(src, s, s + 8);
            if (D.Hor) v = Filter256<Size8>(v, k0, k1, k2, k3);
            if (D.Ver)
            {
                var p6 = Avx2.UnpackLow(last, v);
                var r = Sum(Avx2.MultiplyAddAdjacent(p0, c0), Avx2.MultiplyAddAdjacent(p2, c1), Avx2.MultiplyAddAdjacent(p4, c2), Avx2.MultiplyAddAdjacent(p6, c3));
                last = v;
                p0 = p1;
                p1 = p2;
                p2 = p3;
                p3 = p4;
                p4 = p5;
                p5 = p6;
                v = Avx2.PackUnsignedSaturate(r, r);
            }
            var o = Avx2.Permute4x64(v.AsInt64(), 0x08).AsByte().GetLower();
            if (S.Average) o = Sse2.Average(o, Simd.Load16(dst, d));
            Simd.Store16(dst, d, o);
            if (--h == 0) return;
            d += ds;
            s += ss;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<byte> Next(byte[] src, int s, ref Vector256<byte> a, Vector256<sbyte> k0, Vector256<sbyte> k1, Vector256<sbyte> k2, Vector256<sbyte> k3)
        {
            var b = TwoLanes(src, s, s + 8);
            if (D.Hor) b = Filter256<Size8>(b, k0, k1, k2, k3);
            var p = Avx2.UnpackLow(a, b);
            a = b;
            return p;
        }
    }

    /// <summary>32 or 64 samples per row; here the rows need a buffer, because there are not enough registers.</summary>
    private void Wide256<S, D>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int fx, int fy) where S : struct, IVp9Store where D : struct, IPasses
    {
        ReadOnlySpan<byte> tx = ByteTaps.AsSpan(fx, 8), ty = ByteTaps.AsSpan(fy, 8), a = src.AsSpan(s);
        if (D.Hor && D.Ver)
        {
            var t = _tmp.AsSpan(0, TmpStride * (h + 8));
            Row8Wide<Vp9Put>(t, TmpStride, a, ss, w, h + 7, tx);
            a = t;
            ss = TmpStride;
        }
        else if (D.Hor)
        {
            Row8Wide<S>(dst.AsSpan(d), ds, a, ss, w, h, tx);
            return;
        }
        for (int x = 0; x < w; x += 32) Column8Wide<S>(dst.AsSpan(d + x), ds, a.Slice(x), ss, h, ty);
    }
}
