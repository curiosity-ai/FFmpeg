// Port of the motion compensation functions of libavcodec/vp9dsp_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace FFmpeg.Codec.Vpx;

internal sealed partial class Vp9Mc
{
    /// <summary>
    /// 8 bit prediction with a vector between samples in both directions for widths 4 and 8 and an even height, in one pass: the filtered rows stay in registers.
    /// Offsets and strides count samples. For Avx2.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void PredictNarrow<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int filter, int mx, int my) where S : struct, IVp9Store
    {
        ReadOnlySpan<byte> tx = ByteTaps.AsSpan((filter * 16 + mx) * 8, 8), ty = ByteTaps.AsSpan((filter * 16 + my) * 8, 8), a = src;
        Span<byte> o = dst;
        Vector256<sbyte> h0 = RowTaps(tx, 0), h1 = RowTaps(tx, 1), h2 = RowTaps(tx, 2), h3 = RowTaps(tx, 3);
        Vector256<sbyte> k0 = TapPair(ty, 0), k1 = TapPair(ty, 1), k2 = TapPair(ty, 2), k3 = TapPair(ty, 3);
        s -= 3 * ss + 3;
        // rows 2 i and 2 i + 1 in the lower and upper half
        Vector256<byte> p0 = Two(a, s, ss, w, h0, h1, h2, h3), p1 = Two(a, s + 2 * ss, ss, w, h0, h1, h2, h3), p2 = Two(a, s + 4 * ss, ss, w, h0, h1, h2, h3), p3 = Two(a, s + 6 * ss, ss, w, h0, h1, h2, h3);
        Vector256<byte> a0 = Zip(p0, p1), a1 = Zip(p1, p2), a2 = Zip(p2, p3);
        s += 8 * ss;
        while (true)
        {
            // the row behind the last one is not needed, and may not exist
            var p4 = Two(a, s, h > 2 ? ss : 0, w, h0, h1, h2, h3);
            var a3 = Zip(p3, p4);
            StoreRows<S>(o.Slice(d), o.Slice(d + ds), Sum(Avx2.MultiplyAddAdjacent(a0, k0), Avx2.MultiplyAddAdjacent(a1, k1), Avx2.MultiplyAddAdjacent(a2, k2), Avx2.MultiplyAddAdjacent(a3, k3)), w);
            if ((h -= 2) <= 0) return;
            s += 2 * ss;
            d += 2 * ds;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            p3 = p4;
        }
    }

    /// <summary>Two rows filtered horizontally.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Two(ReadOnlySpan<byte> a, int s, int ss, int w, Vector256<sbyte> k0, Vector256<sbyte> k1, Vector256<sbyte> k2, Vector256<sbyte> k3)
    {
        var v = Row(Vector256.Create(Vector128.Create(a.Slice(s, 16)), Vector128.Create(a.Slice(s + ss, 16))), k0, k1, k2, k3, w);
        return Avx2.PackUnsignedSaturate(v, v);
    }

    /// <summary>Rows 0 and 1, and rows 1 and 2, interleaved.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Zip(Vector256<byte> a, Vector256<byte> b) => Avx2.UnpackLow(a, Avx2.Permute2x128(a, b, 0x21));
}
