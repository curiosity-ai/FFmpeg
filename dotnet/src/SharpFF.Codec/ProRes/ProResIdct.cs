// Port of libavcodec/proresdsp.c, the 10 and 12 bit parts of simple_idct_template.c, and x86/proresdsp.asm (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.ProRes;

/// <summary>Dequantisation and inverse DCT. Blocks and matrices are column-major (transposed scan), like C on x86-64.</summary>
internal static class ProResIdct
{
    private const int A1 = 22725, A2 = 21407, A3 = 19265, A4 = 16384, A5 = 12873, A6 = 8867, A7 = 4520;   // 10 bit
    private const int B1 = 45451, B2 = 42813, B3 = 38531, B4 = 32767, B5 = 25746, B6 = 17734, B7 = 9041;  // 12 bit

    /// <summary>prores_idct_put_10/12: writes 8x8 16-bit little-endian samples; stride in bytes. The block is clobbered.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Put(Span<short> block, ReadOnlySpan<short> qmat, Span<byte> dst, int stride, int depth)
    {
        block = block[..64];
        qmat = qmat[..64];
        if (!Avx2.IsSupported)
        {
            PutScalar(block, qmat, dst, stride, depth);
            return;
        }
        var v01 = Vector256.Create((ReadOnlySpan<short>)block);
        var v23 = Vector256.Create((ReadOnlySpan<short>)block[16..]);
        var v45 = Vector256.Create((ReadOnlySpan<short>)block[32..]);
        var v67 = Vector256.Create((ReadOnlySpan<short>)block[48..]);
        if ((v23 | v45 | v67 | v01.WithElement(0, (short)0)) == Vector256<short>.Zero)
        {
            PutDc((short)(block[0] * qmat[0]), dst, stride, depth);
            return;
        }
        v01 *= Vector256.Create(qmat);
        v23 *= Vector256.Create(qmat[16..]);
        v45 *= Vector256.Create(qmat[32..]);
        v67 *= Vector256.Create(qmat[48..]);
        if (depth == 10) Transform10(ref v01, ref v23, ref v45, ref v67); else Transform12(ref v01, ref v23, ref v45, ref v67);
        var min = Vector256.Create((short)4);
        var max = Vector256.Create((short)((1 << depth) - 5));
        Store(dst, stride, 0, 7, Vector256.Min(Vector256.Max(v01, min), max));
        Store(dst, stride, 1, 6, Vector256.Min(Vector256.Max(v23, min), max));
        Store(dst, stride, 2, 5, Vector256.Min(Vector256.Max(v45, min), max));
        Store(dst, stride, 3, 4, Vector256.Min(Vector256.Max(v67, min), max));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Span<byte> dst, int stride, int y0, int y1, Vector256<short> v)
    {
        v.GetLower().AsByte().CopyTo(dst.Slice(y0 * stride, 16));
        v.GetUpper().AsByte().CopyTo(dst.Slice(y1 * stride, 16));
    }

    private static void PutDc(short dc, Span<byte> dst, int stride, int depth)
    {
        int t = (short)((dc + 1) >> 1);
        int v = depth == 10 ? (short)(t + 0x2008) >> 4 : (B4 * (short)(t + 8192) + 2 * B4) >> 17;
        var p = Vector128.Create((short)Math.Clamp(v, 4, (1 << depth) - 5)).AsByte();
        for (int y = 0; y < 8; y++) p.CopyTo(dst.Slice(y * stride, 16));
    }

    // ---------------------------------------------------------------- 10 bit

    /// <summary>Output: [o0|o7] [o1|o6] [o2|o5] [o3|o4]. Intermediates saturate to 16 bits like the asm.</summary>
    private static void Transform10(ref Vector256<short> v01, ref Vector256<short> v23, ref Vector256<short> v45, ref Vector256<short> v67)
    {
        v01 += Vector256.Create(1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0); // 1 << 14 after the multiplication by W4
        Pass10(v01, v23, v45, v67, 15, out var p07, out var p16, out var p25, out var p34);
        var a01 = Avx2.UnpackLow(p07, p16).AsInt32();
        var a23 = Avx2.UnpackLow(p25, p34).AsInt32();
        var a45 = Avx2.UnpackHigh(p34, p25).AsInt32();
        var a67 = Avx2.UnpackHigh(p16, p07).AsInt32();
        var b0 = Avx2.UnpackLow(a01, a23).AsInt64();
        var b1 = Avx2.UnpackHigh(a01, a23).AsInt64();
        var c0 = Avx2.UnpackLow(a45, a67).AsInt64();
        var c1 = Avx2.UnpackHigh(a45, a67).AsInt64();
        var r04 = Avx2.UnpackLow(b0, c0).AsInt16();
        var r15 = Avx2.UnpackHigh(b0, c0).AsInt16();
        var r26 = Avx2.UnpackLow(b1, c1).AsInt16();
        var r37 = Avx2.UnpackHigh(b1, c1).AsInt16();
        v01 = Avx2.Permute2x128(r04, r15, 0x20);
        v23 = Avx2.Permute2x128(r26, r37, 0x20);
        v45 = Avx2.Permute2x128(r04, r15, 0x31);
        v67 = Avx2.Permute2x128(r26, r37, 0x31);
        const short bias = 0x2008; // 8192 to centre the samples, 8 for rounding
        v01 += Vector256.Create(bias, bias, bias, bias, bias, bias, bias, bias, 0, 0, 0, 0, 0, 0, 0, 0);
        Pass10(v01, v23, v45, v67, 18, out p07, out p16, out p25, out p34);
        v01 = Avx2.Permute4x64(p07.AsInt64(), 0b11_01_10_00).AsInt16();
        v23 = Avx2.Permute4x64(p16.AsInt64(), 0b11_01_10_00).AsInt16();
        v45 = Avx2.Permute4x64(p25.AsInt64(), 0b11_01_10_00).AsInt16();
        v67 = Avx2.Permute4x64(p34.AsInt64(), 0b11_01_10_00).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Coef(short e0, short e1, short o0, short o1) =>
        Vector256.Create(e0, e1, e0, e1, e0, e1, e0, e1, o0, o1, o0, o1, o0, o1, o0, o1);

    /// <summary>One 1-D pass over 8 columns. Lane 0 of every product holds the even (a) part, lane 1 the odd (b) part.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass10(Vector256<short> v01, Vector256<short> v23, Vector256<short> v45, Vector256<short> v67, int shift,
        out Vector256<short> p07, out Vector256<short> p16, out Vector256<short> p25, out Vector256<short> p34)
    {
        var xl = Avx2.UnpackLow(v01, v23);
        var xh = Avx2.UnpackHigh(v01, v23);
        var yl = Avx2.UnpackLow(v45, v67);
        var yh = Avx2.UnpackHigh(v45, v67);
        p07 = Out10(xl, xh, yl, yh, Coef(A4, A2, A1, A3), Coef(A4, A6, A5, A7), shift);
        p16 = Out10(xl, xh, yl, yh, Coef(A4, A6, A3, -A7), Coef(-A4, -A2, -A1, -A5), shift);
        p25 = Out10(xl, xh, yl, yh, Coef(A4, -A6, A5, -A1), Coef(-A4, A2, A7, A3), shift);
        p34 = Out10(xl, xh, yl, yh, Coef(A4, -A2, A7, -A5), Coef(A4, -A6, A3, -A1), shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Out10(Vector256<short> xl, Vector256<short> xh, Vector256<short> yl, Vector256<short> yh, Vector256<short> cx, Vector256<short> cy, int shift)
    {
        var l = Avx2.MultiplyAddAdjacent(xl, cx) + Avx2.MultiplyAddAdjacent(yl, cy);
        var h = Avx2.MultiplyAddAdjacent(xh, cx) + Avx2.MultiplyAddAdjacent(yh, cy);
        var a = Avx2.Permute2x128(l, h, 0x20);
        var b = Avx2.Permute2x128(l, h, 0x31);
        return Avx2.PackSignedSaturate((a + b) >> shift, (a - b) >> shift);
    }

    // ---------------------------------------------------------------- 12 bit

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Pair(int c0, int c1) => Vector256.Create(c0 & 0xffff | c1 << 16).AsInt16();

    private static void Transform12(ref Vector256<short> v01, ref Vector256<short> v23, ref Vector256<short> v45, ref Vector256<short> v67)
    {
        // rows with only a DC coefficient use (dc + 1) >> 1 instead of the slightly different full transform
        var or = v23 | v45 | v67;
        var ac = or.GetLower() | or.GetUpper() | v01.GetUpper();
        var m = Avx2.Permute4x64(Vector128.Equals(ac, Vector128<short>.Zero).ToVector256().AsInt64(), 0b01_01_00_00).AsInt16();
        var dc = Avx2.Permute4x64(Ssse3.MultiplyHighRoundScale(v01.GetLower(), Vector128.Create((short)16384)).ToVector256().AsInt64(), 0b01_01_00_00).AsInt16();
        Pass12(v01, v23, v45, v67, Vector256.Create(1 << 15), 16, out var p07, out var p16, out var p25, out var p34);
        p07 = Vector256.ConditionalSelect(m, dc, p07);
        p16 = Vector256.ConditionalSelect(m, dc, p16);
        p25 = Vector256.ConditionalSelect(m, dc, p25);
        p34 = Vector256.ConditionalSelect(m, dc, p34);

        var a01 = Avx2.UnpackLow(p07, p16).AsInt32();
        var a23 = Avx2.UnpackLow(p25, p34).AsInt32();
        var a45 = Avx2.UnpackHigh(p34, p25).AsInt32();
        var a67 = Avx2.UnpackHigh(p16, p07).AsInt32();
        var b0 = Avx2.UnpackLow(a01, a23).AsInt64();
        var b1 = Avx2.UnpackHigh(a01, a23).AsInt64();
        var c0 = Avx2.UnpackLow(a45, a67).AsInt64();
        var c1 = Avx2.UnpackHigh(a45, a67).AsInt64();
        var r04 = Avx2.UnpackLow(b0, c0).AsInt16();
        var r15 = Avx2.UnpackHigh(b0, c0).AsInt16();
        var r26 = Avx2.UnpackLow(b1, c1).AsInt16();
        var r37 = Avx2.UnpackHigh(b1, c1).AsInt16();
        v01 = Avx2.Permute2x128(r04, r15, 0x20);
        v23 = Avx2.Permute2x128(r26, r37, 0x20);
        v45 = Avx2.Permute2x128(r04, r15, 0x31);
        v67 = Avx2.Permute2x128(r26, r37, 0x31);
        const short bias = 8192;
        v01 += Vector256.Create(bias, bias, bias, bias, bias, bias, bias, bias, 0, 0, 0, 0, 0, 0, 0, 0);
        Pass12(v01, v23, v45, v67, Vector256.Create(2 * B4), 17, out p07, out p16, out p25, out p34);
        v01 = Avx2.Permute4x64(p07.AsInt64(), 0b11_01_10_00).AsInt16();
        v23 = Avx2.Permute4x64(p16.AsInt64(), 0b11_01_10_00).AsInt16();
        v45 = Avx2.Permute4x64(p25.AsInt64(), 0b11_01_10_00).AsInt16();
        v67 = Avx2.Permute4x64(p34.AsInt64(), 0b11_01_10_00).AsInt16();
    }

    /// <summary>
    /// Three of the coefficients do not fit into a signed word: MultiplyAddAdjacent gets them modulo 65536 and the missing 65536 * x is
    /// added separately. All sums are modulo 2^32, as in C.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass12(Vector256<short> v01, Vector256<short> v23, Vector256<short> v45, Vector256<short> v67, Vector256<int> round, int shift,
        out Vector256<short> p07, out Vector256<short> p16, out Vector256<short> p25, out Vector256<short> p34)
    {
        var xl = Avx2.UnpackLow(v01, v23);
        var xh = Avx2.UnpackHigh(v01, v23);
        var yl = Avx2.UnpackLow(v45, v67);
        var yh = Avx2.UnpackHigh(v45, v67);
        var r02 = Avx2.Permute2x128(xl, xh, 0x20);
        var r13 = Avx2.Permute2x128(xl, xh, 0x31);
        var r46 = Avx2.Permute2x128(yl, yh, 0x20);
        var r57 = Avx2.Permute2x128(yl, yh, 0x31);
        var high = Vector256.Create(unchecked((int)0xffff0000));
        var (h2, h6, h3, h7) = (r02.AsInt32() & high, r46.AsInt32() & high, r13.AsInt32() & high, r57.AsInt32() & high);
        var (h1, h5) = (r13.AsInt32() << 16, r57.AsInt32() << 16);

        var a0 = Avx2.MultiplyAddAdjacent(r02, Pair(B4, B2)) + Avx2.MultiplyAddAdjacent(r46, Pair(B4, B6)) + round + h2;
        var a1 = Avx2.MultiplyAddAdjacent(r02, Pair(B4, B6)) + Avx2.MultiplyAddAdjacent(r46, Pair(-B4, -B2)) + round - h6;
        var a2 = Avx2.MultiplyAddAdjacent(r02, Pair(B4, -B6)) + Avx2.MultiplyAddAdjacent(r46, Pair(-B4, B2)) + round + h6;
        var a3 = Avx2.MultiplyAddAdjacent(r02, Pair(B4, -B2)) + Avx2.MultiplyAddAdjacent(r46, Pair(B4, -B6)) + round - h2;
        var b0 = Avx2.MultiplyAddAdjacent(r13, Pair(B1, B3)) + Avx2.MultiplyAddAdjacent(r57, Pair(B5, B7)) + h1 + h3;
        var b1 = Avx2.MultiplyAddAdjacent(r13, Pair(B3, -B7)) + Avx2.MultiplyAddAdjacent(r57, Pair(-B1, -B5)) + h1 - h5;
        var b2 = Avx2.MultiplyAddAdjacent(r13, Pair(B5, -B1)) + Avx2.MultiplyAddAdjacent(r57, Pair(B7, B3)) - h3 + h7;
        var b3 = Avx2.MultiplyAddAdjacent(r13, Pair(B7, -B5)) + Avx2.MultiplyAddAdjacent(r57, Pair(B3, -B1)) + h5 - h7;
        p07 = Avx2.PackSignedSaturate((a0 + b0) >> shift, (a0 - b0) >> shift);
        p16 = Avx2.PackSignedSaturate((a1 + b1) >> shift, (a1 - b1) >> shift);
        p25 = Avx2.PackSignedSaturate((a2 + b2) >> shift, (a2 - b2) >> shift);
        p34 = Avx2.PackSignedSaturate((a3 + b3) >> shift, (a3 - b3) >> shift);
    }

    // ---------------------------------------------------------------- portable

    /// <summary>Portable version; also the model the SIMD version is tested against.</summary>
    public static void PutScalar(Span<short> block, ReadOnlySpan<short> qmat, Span<byte> dst, int stride, int depth)
    {
        Span<short> b = stackalloc short[64];
        for (int i = 0; i < 64; i++) b[(i & 7) << 3 | i >> 3] = (short)(block[i] * qmat[i]);
        ReadOnlySpan<int> w = depth == 10 ? [A4, A1, A2, A3, A4, A5, A6, A7] : [B4, B1, B2, B3, B4, B5, B6, B7];
        int rowShift = depth == 10 ? 15 : 16, colShift = depth == 10 ? 18 : 17;
        for (int i = 0; i < 64; i += 8)
        {
            var r = b.Slice(i, 8);
            if (!r[1..].ContainsAnyExcept((short)0)) r.Fill((short)((r[0] + 1) >> 1));
            else if (depth == 10) Line(r, 1, w, w[0] * (short)(r[0] + 1), rowShift);
            else Line(r, 1, w, w[0] * r[0] + (1 << 15), rowShift);
        }
        for (int i = 0; i < 8; i++)
        {
            int c0 = depth == 10 ? w[0] * (short)(b[i] + 0x2008) : w[0] * ((short)(b[i] + 8192) + 2);
            Line(b[i..], 8, w, c0, colShift);
        }
        int max = (1 << depth) - 5;
        for (int i = 0; i < 64; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(dst[((i >> 3) * stride + (i & 7) * 2)..], (short)Math.Clamp((int)b[i], 4, max));
    }

    private static void Line(Span<short> r, int s, ReadOnlySpan<int> w, int a0, int shift)
    {
        int c1 = r[s], c2 = r[2 * s], c3 = r[3 * s], c4 = r[4 * s], c5 = r[5 * s], c6 = r[6 * s], c7 = r[7 * s];
        int a1 = a0, a2 = a0, a3 = a0;
        a0 += w[2] * c2 + w[4] * c4 + w[6] * c6;
        a1 += w[6] * c2 - w[4] * c4 - w[2] * c6;
        a2 += -w[6] * c2 - w[4] * c4 + w[2] * c6;
        a3 += -w[2] * c2 + w[4] * c4 - w[6] * c6;
        int b0 = w[1] * c1 + w[3] * c3 + w[5] * c5 + w[7] * c7;
        int b1 = w[3] * c1 - w[7] * c3 - w[1] * c5 - w[5] * c7;
        int b2 = w[5] * c1 - w[1] * c3 + w[7] * c5 + w[3] * c7;
        int b3 = w[7] * c1 - w[5] * c3 + w[3] * c5 - w[1] * c7;
        r[0] = MathUtil.ClipInt16((a0 + b0) >> shift);
        r[7 * s] = MathUtil.ClipInt16((a0 - b0) >> shift);
        r[s] = MathUtil.ClipInt16((a1 + b1) >> shift);
        r[6 * s] = MathUtil.ClipInt16((a1 - b1) >> shift);
        r[2 * s] = MathUtil.ClipInt16((a2 + b2) >> shift);
        r[5 * s] = MathUtil.ClipInt16((a2 - b2) >> shift);
        r[3 * s] = MathUtil.ClipInt16((a3 + b3) >> shift);
        r[4 * s] = MathUtil.ClipInt16((a3 - b3) >> shift);
    }
}
