// Port of the motion compensation functions of libavcodec/vp9dsp_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Vpx;

/// <summary>
/// 8 bit prediction without a buffer between the two passes: the filtered rows stay in registers until the vertical filter has used them. Every 128 bit lane holds up to
/// eight samples of a row, twice after the horizontal filter. All blocks have an even number of rows. (The same with 512 bits was not faster.)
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

    private void Fused<S, D>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int fx, int fy) where S : struct, IVp9Store where D : struct, IPasses
    {
        if (D.Hor) s -= 3;
        if (D.Ver) s -= 3 * ss;
        if (w == 4) Narrow256<S, D, Size4>(dst, d, ds, src, s, ss, h, fx, fy);
        else if (w == 8) Narrow256<S, D, Size8>(dst, d, ds, src, s, ss, h, fx, fy);
        else if (w == 16) Medium256<S, D>(dst, d, ds, src, s, ss, h, fx, fy);
        else Wide256<S, D>(dst, d, ds, src, s, ss, w, h, fx, fy);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store<S, W>(byte[] dst, int d, Vector128<byte> v) where S : struct, IVp9Store where W : struct, IVp9Size
    {
        if (W.Log2 == 2) Simd.Store4(dst, d, S.Average ? Sse2.Average(v, Simd.Load4(dst, d)) : v);
        else Simd.Store8(dst, d, S.Average ? Sse2.Average(v, Simd.Load8(dst, d)) : v);
    }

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
