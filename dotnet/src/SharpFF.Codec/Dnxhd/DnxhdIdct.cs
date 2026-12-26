// Port of the 10 and 12 bit transforms of libavcodec/x86/simple_idct10.asm (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Codec.Dnxhd;

/// <summary>ff_simple_idct10_put and ff_simple_idct12_put. Blocks are transposed (column-major), like C on x86-64.</summary>
internal static class DnxhdIdct
{
    private const short W1 = 22725, W2 = 21407, W3 = 19265, W4 = 16384, W5 = 12873, W6 = 8867, W7 = 4520;

    /// <summary>Block with only a DC coefficient.</summary>
    public static void PutDc(int dc, Span<byte> dst, int stride, int depth)
    {
        int v = depth == 10
            ? W4 * MathUtil.ClipInt16((W4 * (short)dc + (1 << 11)) >> 12) + (1 << 18) >> 19
            : W4 * (short)(MathUtil.ClipInt16((W4 * (short)dc + (1 << 14)) >> 15) + 2) >> 16;
        var p = Vector128.Create((short)Math.Clamp(v, 0, (1 << depth) - 1)).AsByte();
        for (int y = 0; y < 8; y++) p.CopyTo(dst.Slice(y * stride, 16));
    }

    /// <summary>Writes 8x8 16-bit little-endian samples; stride in bytes.</summary>
    public static void Put(ReadOnlySpan<short> block, Span<byte> dst, int stride, int depth)
    {
        block = block[..64];
        if (!Avx2.IsSupported)
        {
            PutScalar(block, dst, stride, depth);
            return;
        }
        var v01 = Vector256.Create(block);
        var v23 = Vector256.Create(block[16..]);
        var v45 = Vector256.Create(block[32..]);
        var v67 = Vector256.Create(block[48..]);
        Pass(v01, v23, v45, v67, depth == 10 ? 12 : 15, depth == 10 ? 1 << 11 : 1 << 14, out var p07, out var p16, out var p25, out var p34);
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
        if (depth != 10) v01 += Vector256.Create(2, 2, 2, 2, 2, 2, 2, 2, 0, 0, 0, 0, 0, 0, 0, 0);
        Pass(v01, v23, v45, v67, depth == 10 ? 19 : 16, depth == 10 ? 1 << 18 : 0, out p07, out p16, out p25, out p34);
        var max = Vector256.Create((short)((1 << depth) - 1));
        Store(dst, stride, 0, 7, p07, max);
        Store(dst, stride, 1, 6, p16, max);
        Store(dst, stride, 2, 5, p25, max);
        Store(dst, stride, 3, 4, p34, max);
    }

    /// <summary>ff_simple_idct_int16_10bit in place on a row-major block.</summary>
    public static void Transform10(Span<short> b)
    {
        for (int i = 0; i < 64; i += 8) Line(b[i..], 1, W4 * b[i] + (1 << 11), 12);
        for (int i = 0; i < 8; i++) Line(b[i..], 8, W4 * b[i] + (1 << 18), 19);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Span<byte> dst, int stride, int y0, int y1, Vector256<short> p, Vector256<short> max)
    {
        var v = Avx2.Permute4x64(Vector256.Min(Vector256.Max(p, Vector256<short>.Zero), max).AsInt64(), 0b11_01_10_00).AsByte();
        v.GetLower().CopyTo(dst.Slice(y0 * stride, 16));
        v.GetUpper().CopyTo(dst.Slice(y1 * stride, 16));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Coef(short e0, short e1, short o0, short o1) =>
        Vector256.Create(e0, e1, e0, e1, e0, e1, e0, e1, o0, o1, o0, o1, o0, o1, o0, o1);

    /// <summary>One 1-D pass over 8 columns. Lane 0 of every product holds the even part, lane 1 the odd part.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass(Vector256<short> v01, Vector256<short> v23, Vector256<short> v45, Vector256<short> v67, int shift, int rounding,
        out Vector256<short> p07, out Vector256<short> p16, out Vector256<short> p25, out Vector256<short> p34)
    {
        var xl = Avx2.UnpackLow(v01, v23);
        var xh = Avx2.UnpackHigh(v01, v23);
        var yl = Avx2.UnpackLow(v45, v67);
        var yh = Avx2.UnpackHigh(v45, v67);
        var round = Vector256.Create(rounding);
        p07 = Out(xl, xh, yl, yh, Coef(W4, W2, W1, W3), Coef(W4, W6, W5, W7), round, shift);
        p16 = Out(xl, xh, yl, yh, Coef(W4, W6, W3, -W7), Coef(-W4, -W2, -W1, -W5), round, shift);
        p25 = Out(xl, xh, yl, yh, Coef(W4, -W6, W5, -W1), Coef(-W4, W2, W7, W3), round, shift);
        p34 = Out(xl, xh, yl, yh, Coef(W4, -W2, W7, -W5), Coef(W4, -W6, W3, -W1), round, shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Out(Vector256<short> xl, Vector256<short> xh, Vector256<short> yl, Vector256<short> yh, Vector256<short> cx, Vector256<short> cy, Vector256<int> round, int shift)
    {
        var l = Avx2.MultiplyAddAdjacent(xl, cx) + Avx2.MultiplyAddAdjacent(yl, cy);
        var h = Avx2.MultiplyAddAdjacent(xh, cx) + Avx2.MultiplyAddAdjacent(yh, cy);
        var a = Avx2.Permute2x128(l, h, 0x20) + round;
        var b = Avx2.Permute2x128(l, h, 0x31);
        return Avx2.PackSignedSaturate((a + b) >> shift, (a - b) >> shift);
    }

    private static void PutScalar(ReadOnlySpan<short> block, Span<byte> dst, int stride, int depth)
    {
        Span<short> b = stackalloc short[64];
        for (int i = 0; i < 64; i++) b[(i & 7) << 3 | i >> 3] = block[i];
        for (int i = 0; i < 64; i += 8) Line(b[i..], 1, W4 * b[i] + (depth == 10 ? 1 << 11 : 1 << 14), depth == 10 ? 12 : 15);
        for (int i = 0; i < 8; i++) Line(b[i..], 8, depth == 10 ? W4 * b[i] + (1 << 18) : W4 * (short)(b[i] + 2), depth == 10 ? 19 : 16);
        int max = (1 << depth) - 1;
        for (int i = 0; i < 64; i++)
            BinaryPrimitives.WriteInt16LittleEndian(dst[((i >> 3) * stride + (i & 7) * 2)..], (short)Math.Clamp((int)b[i], 0, max));
    }

    private static void Line(Span<short> r, int s, int a0, int shift)
    {
        int c1 = r[s], c2 = r[2 * s], c3 = r[3 * s], c4 = r[4 * s], c5 = r[5 * s], c6 = r[6 * s], c7 = r[7 * s];
        int a1 = a0, a2 = a0, a3 = a0;
        a0 += W2 * c2 + W4 * c4 + W6 * c6;
        a1 += W6 * c2 - W4 * c4 - W2 * c6;
        a2 += -W6 * c2 - W4 * c4 + W2 * c6;
        a3 += -W2 * c2 + W4 * c4 - W6 * c6;
        int b0 = W1 * c1 + W3 * c3 + W5 * c5 + W7 * c7;
        int b1 = W3 * c1 - W7 * c3 - W1 * c5 - W5 * c7;
        int b2 = W5 * c1 - W1 * c3 + W7 * c5 + W3 * c7;
        int b3 = W7 * c1 - W5 * c3 + W3 * c5 - W1 * c7;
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
