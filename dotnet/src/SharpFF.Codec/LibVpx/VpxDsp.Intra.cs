// Port of the 4x4 predictors of libvpx vpx_dsp/intrapred.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using static SharpFF.Codec.LibVpx.Vp9Const;

namespace SharpFF.Codec.LibVpx;

/// <summary>
/// Intra prediction of 4x4 blocks. The whole edge fits into one vector: the last left sample once more, the left samples from below, the one at the top left and
/// eight from above. Every directional mode then takes the samples of the block from the edge itself or from its averages of two and three neighbours.
/// </summary>
internal static partial class VpxDsp
{
    private const byte N = 255;

    /// <summary>For each mode the positions in the averages of two samples, in those of three and in the edge.</summary>
    private static ReadOnlySpan<byte> Intra4Order =>
    [
        // DC_PRED, not used
        N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N,
        // V_PRED
        N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, 6, 7, 8, 9, 6, 7, 8, 9, 6, 7, 8, 9, 6, 7, 8, 9,
        // H_PRED
        N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, 4, 4, 4, 4, 3, 3, 3, 3, 2, 2, 2, 2, 1, 1, 1, 1,
        // D45_PRED
        N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, 6, 7, 8, 9, 7, 8, 9, 10, 8, 9, 10, 11, 9, 10, 11, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, 13,
        // D135_PRED
        N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, 4, 5, 6, 7, 3, 4, 5, 6, 2, 3, 4, 5, 1, 2, 3, 4, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N,
        // D117_PRED
        5, 6, 7, 8, N, N, N, N, N, 5, 6, 7, N, N, N, N, N, N, N, N, 4, 5, 6, 7, 3, N, N, N, 2, 4, 5, 6, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N,
        // D153_PRED
        4, N, N, N, 3, N, 4, N, 2, N, 3, N, 1, N, 2, N, N, 4, 5, 6, N, 3, N, 4, N, 2, N, 3, N, 1, N, 2, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N,
        // D207_PRED
        3, N, 2, N, 2, N, 1, N, 1, N, N, N, N, N, N, N, N, 2, N, 1, N, 1, N, 0, N, 0, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, 0, 0, 0, 0, 0, 0,
        // D63_PRED
        6, 7, 8, 9, N, N, N, N, 7, 8, 9, 10, N, N, N, N, N, N, N, N, 6, 7, 8, 9, N, N, N, N, 7, 8, 9, 10, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N, N,
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Pick(Vector128<byte> v, Vector128<byte> order) => Ssse3.IsSupported ? Ssse3.Shuffle(v, order) : Vector128.Shuffle(v, order);

    /// <summary>build_intra_predictors and the prediction for a block whose own part of the picture is complete.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Intra4x4(int mode, ReadOnlySpan<byte> src, int r, int rs, Span<byte> dst, int d, int ds, in IntraEdges e)
    {
        int above = r - rs;
        // the samples above from the one at the left on
        var top = e.Top ? Load16(src, above - 1) : Vector128.Create((byte)127);
        // four more only at the right of a block inside of the prediction, and only if they are in the picture
        if (!e.Right || e.Cols < 8) top = Pick(top, Vector128.Create((byte)0, 1, 2, 3, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4));
        uint left = 0x81818181;
        if (e.Left) left = (uint)(src[r - 1] << 24 | src[r + rs - 1] << 16 | src[r + 2 * rs - 1] << 8 | src[r + 3 * rs - 1]);
        else if (e.Top) top = top.WithElement(0, (byte)129);
        var edge = Vector128.CreateScalar((ulong)left << 8 | (left & 255)).AsByte() | Pick(top, Vector128.Create(N, N, N, N, N, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10));
        Vector128<byte> p;
        if (mode == DcPred)
        {
            int sum = 128;
            if (e.Left || e.Top)
            {
                // both sides, or one of them twice
                var sides = Pick(edge, e.Left ? e.Top ? Vector128.Create(1, 2, 3, 4, 6, 7, 8, 9, N, N, N, N, N, N, N, N) : Vector128.Create(1, 2, 3, 4, 1, 2, 3, 4, N, N, N, N, N, N, N, N)
                    : Vector128.Create(6, 7, 8, 9, 6, 7, 8, 9, N, N, N, N, N, N, N, N));
                sum = Sad(sides, Vector128<byte>.Zero).ToScalar() + 4 >> 3;
            }
            p = Vector128.Create((byte)sum);
        }
        else if (mode == TmPred)
        {
            var a = Simd.Widen16(Pick(edge, Vector128.Create((byte)6, 7, 8, 9, 6, 7, 8, 9, 6, 7, 8, 9, 6, 7, 8, 9)));
            var l = Simd.Widen16(Pick(edge, Vector128.Create((byte)4, 4, 4, 4, 3, 3, 3, 3, 2, 2, 2, 2, 1, 1, 1, 1)));
            p = Simd.PackUs(a + l - Vector256.Create((short)edge.GetElement(5)));
        }
        else
        {
            var order = Intra4Order.Slice(48 * mode, 48);
            Vector128<byte> b = Vector128.Shuffle(edge, Vector128.Create((byte)1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, N));
            Vector128<byte> c = Vector128.Shuffle(edge, Vector128.Create((byte)2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, N, N));
            // floor((a + c) / 2), then the rounded average with b
            var three = Simd.Average(Simd.Average(edge, c) - ((edge ^ c) & Vector128<byte>.One), b);
            p = Pick(Simd.Average(edge, b), Vector128.Create(order[..16])) | Pick(three, Vector128.Create(order.Slice(16, 16))) | Pick(edge, Vector128.Create(order.Slice(32, 16)));
        }
        var rows = p.AsUInt32();
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(d, 4), rows.ToScalar());
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(d + ds, 4), rows.GetElement(1));
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(d + 2 * ds, 4), rows.GetElement(2));
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(d + 3 * ds, 4), rows.GetElement(3));
    }
}
