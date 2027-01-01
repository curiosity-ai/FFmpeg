// Port of libavcodec/xvididct.c and libavcodec/x86/xvididct.asm (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Mpeg4;

/// <summary>
/// The IDCT of XviD. Every row of a block is stored with its even coefficients first (0 2 4 6 1 3 5 7, see <see cref="Permutation"/>).
/// Saturates like the SSE2 version.
/// </summary>
internal static class XvidIdct
{
    public static ReadOnlySpan<byte> Permutation =>
    [
        0, 4, 1, 5, 2, 6, 3, 7, 8, 12, 9, 13, 10, 14, 11, 15, 16, 20, 17, 21, 18, 22, 19, 23, 24, 28, 25, 29, 26, 30, 27, 31,
        32, 36, 33, 37, 34, 38, 35, 39, 40, 44, 41, 45, 42, 46, 43, 47, 48, 52, 49, 53, 50, 54, 51, 55, 56, 60, 57, 61, 58, 62, 59, 63,
    ];

    private static ReadOnlySpan<short> Tab => [22725, 21407, 19266, 16384, 12873, 8867, 4520, 31521, 29692, 26722, 22725, 17855, 12299, 6270,
        29692, 27969, 25172, 21407, 16819, 11585, 5906, 26722, 25172, 22654, 19266, 15137, 10426, 5315];
    private static ReadOnlySpan<int> Rounding => [65536, 3597, 2260, 1203, 0, 120, 512, 512];
    private static ReadOnlySpan<byte> RowTab => [0, 7, 14, 21, 0, 21, 14, 7];
    private const short Tan1 = 0x32EC, Tan2 = 0x6A0A, Tan3 = unchecked((short)0xAB0E), Sqrt2 = 0x5A82;

    public static void Put(Span<short> block, Span<byte> dst, int stride)
    {
        if (!Avx2.IsSupported) { Scalar(block); IdctDsp.PutPixelsClamped(block, dst, stride); return; }
        Transform(block, out var o0, out var o1, out var o2, out var o3, out var o4, out var o5, out var o6, out var o7);
        Store2(dst, stride, Sse2.PackUnsignedSaturate(o0, o1));
        Store2(dst[(2 * stride)..], stride, Sse2.PackUnsignedSaturate(o2, o3));
        Store2(dst[(4 * stride)..], stride, Sse2.PackUnsignedSaturate(o4, o5));
        Store2(dst[(6 * stride)..], stride, Sse2.PackUnsignedSaturate(o6, o7));
    }

    public static void Add(Span<short> block, Span<byte> dst, int stride)
    {
        if (!Avx2.IsSupported) { Scalar(block); IdctDsp.AddPixelsClamped(block, dst, stride); return; }
        Transform(block, out var o0, out var o1, out var o2, out var o3, out var o4, out var o5, out var o6, out var o7);
        Add2(dst, stride, o0, o1);
        Add2(dst[(2 * stride)..], stride, o2, o3);
        Add2(dst[(4 * stride)..], stride, o4, o5);
        Add2(dst[(6 * stride)..], stride, o6, o7);
    }

    public static void Transform(Span<short> block)
    {
        if (!Avx2.IsSupported) { Scalar(block); return; }
        Transform(block, out var o0, out var o1, out var o2, out var o3, out var o4, out var o5, out var o6, out var o7);
        o0.CopyTo(block);
        o1.CopyTo(block[8..]);
        o2.CopyTo(block[16..]);
        o3.CopyTo(block[24..]);
        o4.CopyTo(block[32..]);
        o5.CopyTo(block[40..]);
        o6.CopyTo(block[48..]);
        o7.CopyTo(block[56..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store2(Span<byte> dst, int stride, Vector128<byte> v)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(dst, v.AsUInt64().ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(stride, 8), v.AsUInt64().GetElement(1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add2(Span<byte> dst, int stride, Vector128<short> a, Vector128<short> b)
    {
        var p = Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(dst), BinaryPrimitives.ReadUInt64LittleEndian(dst.Slice(stride, 8))).AsByte();
        Store2(dst, stride, Sse2.PackUnsignedSaturate(Sse2.AddSaturate(a, Vector128.WidenLower(p).AsInt16()), Sse2.AddSaturate(b, Vector128.WidenUpper(p).AsInt16())));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> E(short a, short b, short c, short d, short e, short f, short g, short h) => Vector128.Create(a, b, c, d, e, f, g, h);

    // coefficient vectors of one table: x0/x2, x4/x6, x1/x3, x5/x7
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Two(Vector128<short> a, Vector128<short> b) => Vector256.Create(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Rows(ReadOnlySpan<short> two, Vector256<short> e1, Vector256<short> e2, Vector256<short> o1, Vector256<short> o2, Vector256<int> round)
    {
        var x = Vector256.Create(two[..16]).AsInt32();
        var a = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(x, 0x00).AsInt16(), e1) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(x, 0x55).AsInt16(), e2) + round;
        var b = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(x, 0xAA).AsInt16(), o1) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(x, 0xFF).AsInt16(), o2);
        return Avx2.ShuffleHigh(Avx2.PackSignedSaturate((a + b) >> 11, (a - b) >> 11), 0x1B);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transform(ReadOnlySpan<short> block, out Vector128<short> o0, out Vector128<short> o1, out Vector128<short> o2, out Vector128<short> o3,
        out Vector128<short> o4, out Vector128<short> o5, out Vector128<short> o6, out Vector128<short> o7)
    {
        block = block[..64];
        // tables 04, 17, 26, 35
        var e1A = E(16384, 21407, 16384, 8867, 16384, -8867, 16384, -21407);
        var e1B = E(22725, 29692, 22725, 12299, 22725, -12299, 22725, -29692);
        var e1C = E(21407, 27969, 21407, 11585, 21407, -11585, 21407, -27969);
        var e1D = E(19266, 25172, 19266, 10426, 19266, -10426, 19266, -25172);
        var e2A = E(16384, 8867, -16384, -21407, -16384, 21407, 16384, -8867);
        var e2B = E(22725, 12299, -22725, -29692, -22725, 29692, 22725, -12299);
        var e2C = E(21407, 11585, -21407, -27969, -21407, 27969, 21407, -11585);
        var e2D = E(19266, 10426, -19266, -25172, -19266, 25172, 19266, -10426);
        var o1A = E(22725, 19266, 19266, -4520, 12873, -22725, 4520, -12873);
        var o1B = E(31521, 26722, 26722, -6270, 17855, -31521, 6270, -17855);
        var o1C = E(29692, 25172, 25172, -5906, 16819, -29692, 5906, -16819);
        var o1D = E(26722, 22654, 22654, -5315, 15137, -26722, 5315, -15137);
        var o2A = E(12873, 4520, -22725, -12873, 4520, 19266, 19266, -22725);
        var o2B = E(17855, 6270, -31521, -17855, 6270, 26722, 26722, -31521);
        var o2C = E(16819, 5906, -29692, -16819, 5906, 25172, 25172, -29692);
        var o2D = E(15137, 5315, -26722, -15137, 5315, 22654, 22654, -26722);
        var r01 = Rows(block, Two(e1A, e1B), Two(e2A, e2B), Two(o1A, o1B), Two(o2A, o2B), Vector256.Create(65536, 65536, 65536, 65536, 3597, 3597, 3597, 3597));
        var r23 = Rows(block[16..], Two(e1C, e1D), Two(e2C, e2D), Two(o1C, o1D), Two(o2C, o2D), Vector256.Create(2260, 2260, 2260, 2260, 1203, 1203, 1203, 1203));
        Vector256<short> r45 = default, r67 = default;
        if ((Vector256.Create(block[32..48]) | Vector256.Create(block[48..])) != Vector256<short>.Zero)
        {
            r45 = Rows(block[32..], Two(e1A, e1D), Two(e2A, e2D), Two(o1A, o1D), Two(o2A, o2D), Vector256.Create(0, 0, 0, 0, 120, 120, 120, 120));
            r67 = Rows(block[48..], Two(e1C, e1B), Two(e2C, e2B), Two(o1C, o1B), Two(o2C, o2B), Vector256.Create(512));
        }

        var (tan1, tan2, tan3, sqrt2) = (Vector128.Create(Tan1), Vector128.Create(Tan2), Vector128.Create(Tan3), Vector128.Create(Sqrt2));
        var (x0, x1, x2, x3) = (r01.GetLower(), r01.GetUpper(), r23.GetLower(), r23.GetUpper());
        var (x4, x5, x6, x7) = (r45.GetLower(), r45.GetUpper(), r67.GetLower(), r67.GetUpper());
        // odd
        var t3 = Sse2.SubtractSaturate(Sse2.AddSaturate(Sse2.MultiplyHigh(tan3, x3), x3), x5); // tan3 * x3 - x5
        var t1 = Sse2.AddSaturate(Sse2.AddSaturate(Sse2.MultiplyHigh(tan3, x5), x5), x3);      // tan3 * x5 + x3
        var u0 = Sse2.AddSaturate(Sse2.MultiplyHigh(tan1, x7), x1);
        var u1 = Sse2.SubtractSaturate(Sse2.MultiplyHigh(tan1, x1), x7);
        var b0 = Sse2.AddSaturate(t1, u0);
        var b3 = Sse2.SubtractSaturate(u1, t3);
        var v0 = Sse2.SubtractSaturate(u0, t1);
        var v1 = Sse2.AddSaturate(t3, u1);
        var b2 = Sse2.MultiplyHigh(Sse2.SubtractSaturate(v0, v1), sqrt2);
        var b1 = Sse2.MultiplyHigh(Sse2.AddSaturate(v1, v0), sqrt2);
        b1 = Sse2.AddSaturate(b1, b1);
        b2 = Sse2.AddSaturate(b2, b2);
        // even
        var w0 = Sse2.AddSaturate(Sse2.MultiplyHigh(tan2, x6), x2);
        var w1 = Sse2.SubtractSaturate(Sse2.MultiplyHigh(tan2, x2), x6);
        var p = Sse2.AddSaturate(x4, x0);
        var q = Sse2.SubtractSaturate(x0, x4);
        var a3 = Sse2.SubtractSaturate(p, w0);
        var a0 = Sse2.AddSaturate(w0, p);
        var a2 = Sse2.SubtractSaturate(q, w1);
        var a1 = Sse2.AddSaturate(w1, q);
        o0 = Sse2.AddSaturate(b0, a0) >> 6;
        o7 = Sse2.SubtractSaturate(a0, b0) >> 6;
        o1 = Sse2.AddSaturate(b1, a1) >> 6;
        o6 = Sse2.SubtractSaturate(a1, b1) >> 6;
        o2 = Sse2.AddSaturate(b2, a2) >> 6;
        o5 = Sse2.SubtractSaturate(a2, b2) >> 6;
        o3 = Sse2.AddSaturate(b3, a3) >> 6;
        o4 = Sse2.SubtractSaturate(a3, b3) >> 6;
    }

    /// <summary>Portable version of the same computation; the result is in row-major order.</summary>
    private static void Scalar(Span<short> block)
    {
        block = block[..64];
        for (int y = 0; y < 8; y++)
        {
            var c = Tab.Slice(RowTab[y], 7);
            var r = block.Slice(y * 8, 8);
            int rnd = Rounding[y];
            int k = c[3] * r[0] + rnd, k4 = c[3] * r[2];
            int a0 = k + c[1] * r[1] + k4 + c[5] * r[3];
            int a1 = k + c[5] * r[1] - k4 - c[1] * r[3];
            int a2 = k - c[5] * r[1] - k4 + c[1] * r[3];
            int a3 = k - c[1] * r[1] + k4 - c[5] * r[3];
            int b0 = c[0] * r[4] + c[2] * r[5] + c[4] * r[6] + c[6] * r[7];
            int b1 = c[2] * r[4] - c[6] * r[5] - c[0] * r[6] - c[4] * r[7];
            int b2 = c[4] * r[4] - c[0] * r[5] + c[6] * r[6] + c[2] * r[7];
            int b3 = c[6] * r[4] - c[4] * r[5] + c[2] * r[6] - c[0] * r[7];
            r[0] = S((a0 + b0) >> 11); r[7] = S((a0 - b0) >> 11);
            r[1] = S((a1 + b1) >> 11); r[6] = S((a1 - b1) >> 11);
            r[2] = S((a2 + b2) >> 11); r[5] = S((a2 - b2) >> 11);
            r[3] = S((a3 + b3) >> 11); r[4] = S((a3 - b3) >> 11);
        }
        for (int x = 0; x < 8; x++)
        {
            int x0 = block[x], x1 = block[8 + x], x2 = block[16 + x], x3 = block[24 + x], x4 = block[32 + x], x5 = block[40 + x], x6 = block[48 + x], x7 = block[56 + x];
            int t3 = S(S((Tan3 * x3 >> 16) + x3) - x5), t1 = S(S((Tan3 * x5 >> 16) + x5) + x3);
            int u0 = S((Tan1 * x7 >> 16) + x1), u1 = S((Tan1 * x1 >> 16) - x7);
            int b0 = S(t1 + u0), b3 = S(u1 - t3), v0 = S(u0 - t1), v1 = S(t3 + u1);
            int b2 = S(2 * (S(v0 - v1) * Sqrt2 >> 16)), b1 = S(2 * (S(v0 + v1) * Sqrt2 >> 16));
            int w0 = S((Tan2 * x6 >> 16) + x2), w1 = S((Tan2 * x2 >> 16) - x6);
            int p = S(x0 + x4), q = S(x0 - x4);
            int a3 = S(p - w0), a0 = S(p + w0), a2 = S(q - w1), a1 = S(q + w1);
            block[x] = (short)(S(a0 + b0) >> 6); block[56 + x] = (short)(S(a0 - b0) >> 6);
            block[8 + x] = (short)(S(a1 + b1) >> 6); block[48 + x] = (short)(S(a1 - b1) >> 6);
            block[16 + x] = (short)(S(a2 + b2) >> 6); block[40 + x] = (short)(S(a2 - b2) >> 6);
            block[24 + x] = (short)(S(a3 + b3) >> 6); block[32 + x] = (short)(S(a3 - b3) >> 6);
        }

        static short S(int v) => MathUtil.ClipInt16(v);
    }
}
