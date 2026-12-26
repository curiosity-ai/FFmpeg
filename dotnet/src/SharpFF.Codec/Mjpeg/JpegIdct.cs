// Port of the 10 and 12-bit versions of libavcodec/x86/simple_idct10.asm (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Mjpeg;

/// <summary>
/// ff_simple_idct10_put / ff_simple_idct12_put (x86) followed by shift_output, which scales the samples to 16 bits. The x86 12-bit
/// version uses the 10-bit coefficients with other shifts and differs from the C template by single steps.
/// </summary>
internal static class JpegIdct
{
    private static ReadOnlySpan<int> W => [22725, 21407, 19265, 16384, 12873, 8867, 4520];

    public static void Put(Span<short> block, Span<byte> dst, int stride, int bits)
    {
        var (rowShift, colShift) = bits == 12 ? (15, 16) : (12, 19);
        var w = W[..7];
        block = block[..64];
        Span<int> t = stackalloc int[8];
        for (int y = 0; y < 8; y++)
        {
            var row = block.Slice(y * 8, 8);
            Pass(row, 1, w[3] * row[0] + (1 << (rowShift - 1)), w, t);
            for (int x = 0; x < 8; x++) row[x] = MathUtil.ClipInt16(t[x] >> rowShift);
        }
        for (int x = 0; x < 8; x++)
        {
            Pass(block[x..], 8, w[3] * block[x] + (1 << (colShift - 1)), w, t);
            for (int y = 0; y < 8; y++)
                BinaryPrimitives.WriteUInt16LittleEndian(dst[(y * stride + 2 * x)..], (ushort)(MathUtil.ClipUIntP2(t[y] >> colShift, bits) << (16 - bits)));
        }
    }

    private static void Pass(ReadOnlySpan<short> r, int s, int a0, ReadOnlySpan<int> w, Span<int> o)
    {
        int c1 = r[s], c2 = r[2 * s], c3 = r[3 * s], c4 = r[4 * s], c5 = r[5 * s], c6 = r[6 * s], c7 = r[7 * s];
        unchecked
        {
            int a1 = a0 + w[5] * c2 - w[3] * c4 - w[1] * c6, a2 = a0 - w[5] * c2 - w[3] * c4 + w[1] * c6, a3 = a0 - w[1] * c2 + w[3] * c4 - w[5] * c6;
            a0 += w[1] * c2 + w[3] * c4 + w[5] * c6;
            int b0 = w[0] * c1 + w[2] * c3 + w[4] * c5 + w[6] * c7, b1 = w[2] * c1 - w[6] * c3 - w[0] * c5 - w[4] * c7;
            int b2 = w[4] * c1 - w[0] * c3 + w[6] * c5 + w[2] * c7, b3 = w[6] * c1 - w[4] * c3 + w[2] * c5 - w[0] * c7;
            (o[0], o[7], o[1], o[6]) = (a0 + b0, a0 - b0, a1 + b1, a1 - b1);
            (o[2], o[5], o[3], o[4]) = (a2 + b2, a2 - b2, a3 + b3, a3 - b3);
        }
    }
}
