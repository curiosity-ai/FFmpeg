// Port of libavcodec/eaidct.c and aandcttab.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Games;

/// <summary>What the DCT codecs of Electronic Arts have in common.</summary>
internal static class EaBlocks
{
    /// <summary>ff_inv_aanscales.</summary>
    public static ReadOnlySpan<ushort> InverseScales =>
    [
        4096, 2953, 3135, 3483, 4096, 5213, 7568, 14846, 2953, 2129, 2260, 2511, 2953, 3759, 5457, 10703, 3135, 2260, 2399, 2666, 3135, 3990,
        5793, 11363, 3483, 2511, 2666, 2962, 3483, 4433, 6436, 12625, 4096, 2953, 3135, 3483, 4096, 5213, 7568, 14846, 5213, 3759, 3990, 4433,
        5213, 6635, 9633, 18895, 7568, 5457, 5793, 6436, 7568, 9633, 13985, 27432, 14846, 10703, 11363, 12625, 14846, 18895, 27432, 53809,
    ];

    /// <summary>ff_ea_idct_put_c: the pixels of a block of 8x8 coefficients.</summary>
    public static void Put(ReadOnlySpan<short> block, Span<byte> dst, int stride)
    {
        block = block[..64];
        Vector128<short> first = Vector128.Create(block[..8]), r1 = Vector128.Create(block.Slice(8, 8)), r2 = Vector128.Create(block.Slice(16, 8)), r3 = Vector128.Create(block.Slice(24, 8)), r4 = Vector128.Create(block.Slice(32, 8)),
            r5 = Vector128.Create(block.Slice(40, 8)), r6 = Vector128.Create(block.Slice(48, 8)), r7 = Vector128.Create(block.Slice(56, 8));
        if ((r1 | r2 | r3 | r4 | r5 | r6 | r7 | first.WithElement(0, (short)0)) == Vector128<short>.Zero)
        {
            PutConstant(MathUtil.ClipUInt8((short)(block[0] + 4) >> 4), dst, stride);
            return;
        }
        // The rounding of the second pass. Values between the passes have 16 bits.
        var r0 = first + Vector128.CreateScalar((short)4);
        Vector256<int> x0 = Widen(r0), x1 = Widen(r1), x2 = Widen(r2), x3 = Widen(r3), x4 = Widen(r4), x5 = Widen(r5), x6 = Widen(r6), x7 = Widen(r7);
        Transform(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7);
        r0 = Narrow(x0);
        r1 = Narrow(x1);
        r2 = Narrow(x2);
        r3 = Narrow(x3);
        r4 = Narrow(x4);
        r5 = Narrow(x5);
        r6 = Narrow(x6);
        r7 = Narrow(x7);
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        x0 = Widen(r0);
        x1 = Widen(r1);
        x2 = Widen(r2);
        x3 = Widen(r3);
        x4 = Widen(r4);
        x5 = Widen(r5);
        x6 = Widen(r6);
        x7 = Widen(r7);
        Transform(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7);
        r0 = Shift(x0);
        r1 = Shift(x1);
        r2 = Shift(x2);
        r3 = Shift(x3);
        r4 = Shift(x4);
        r5 = Shift(x5);
        r6 = Shift(x6);
        r7 = Shift(x7);
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Vector128<ulong> a = Simd.PackUs(r0, r1).AsUInt64(), b = Simd.PackUs(r2, r3).AsUInt64(), c = Simd.PackUs(r4, r5).AsUInt64(), d = Simd.PackUs(r6, r7).AsUInt64();
        Put8(dst, 0, a.ToScalar());
        Put8(dst, stride, a.GetElement(1));
        Put8(dst, 2 * stride, b.ToScalar());
        Put8(dst, 3 * stride, b.GetElement(1));
        Put8(dst, 4 * stride, c.ToScalar());
        Put8(dst, 5 * stride, c.GetElement(1));
        Put8(dst, 6 * stride, d.ToScalar());
        Put8(dst, 7 * stride, d.GetElement(1));
    }

    /// <summary>A block of 8x8 pixels of the same value.</summary>
    public static void PutConstant(byte value, Span<byte> dst, int stride)
    {
        ulong v = value * 0x0101010101010101UL;
        dst = dst[..(7 * stride + 8)];
        for (int o = 0; o <= 7 * stride; o += stride) Put8(dst, o, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put8(Span<byte> d, int o, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(d.Slice(o, 8), v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Widen(Vector128<short> v)
    {
        if (Avx2.IsSupported) return Avx2.ConvertToVector256Int32(v);
        var (lower, upper) = Vector128.Widen(v);
        return Vector256.Create(lower, upper);
    }

    /// <summary>The low halves.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Narrow(Vector256<int> v) => Vector128.Narrow(v.GetLower(), v.GetUpper());

    /// <summary>To pixels, which are clipped later. More than 16 bits do not come out of the shift with a value that clips differently.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Shift(Vector256<int> v)
    {
        v >>= 4;
        return Simd.PackSs(v.GetLower(), v.GetUpper());
    }

    /// <summary>IDCT_TRANSFORM.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transform(ref Vector256<int> s0, ref Vector256<int> s1, ref Vector256<int> s2, ref Vector256<int> s3, ref Vector256<int> s4, ref Vector256<int> s5, ref Vector256<int> s6, ref Vector256<int> s7)
    {
        const int half = 181 /* sqrt(1/2) << 8 */, c4 = 669 /* cos(pi/8)*sqrt(2) << 9 */, c2 = 277 /* sin(pi/8)*sqrt(2) << 9 */, c5 = 196 /* sin(pi/8) << 9 */;
        Vector256<int> a1 = s1 + s7, a7 = s1 - s7, a5 = s5 + s3, a3 = s5 - s3, a2 = s2 + s6, a6 = (s2 - s6) * half >> 8, a0 = s0 + s4, a4 = s0 - s4;
        Vector256<int> odd = a7 * (c4 - c5) - a3 * c5 >> 9, middle = (a1 - a5) * half >> 8, b3 = a3 * (c2 + c5) + a7 * c5 >> 9;
        Vector256<int> b0 = odd + a1 + a5, b1 = odd + middle, b2 = b3 + middle;
        Vector256<int> even0 = a0 + a2 + a6, even1 = a4 + a6, even2 = a4 - a6, even3 = a0 - a2 - a6;
        s0 = even0 + b0;
        s1 = even1 + b1;
        s2 = even2 + b2;
        s3 = even3 + b3;
        s4 = even3 - b3;
        s5 = even2 - b2;
        s6 = even1 - b1;
        s7 = even0 - b0;
    }

    /// <summary>bswap16_buf or bswap32_buf: copies words of 2 or 4 bytes with their bytes in the opposite order. Remaining bytes are left out.</summary>
    public static void SwapBytes(ReadOnlySpan<byte> src, Span<byte> dst, int wordSize)
    {
        src = src[..(src.Length / wordSize * wordSize)];
        dst = dst[..src.Length];
        var order = wordSize == 2 ? Vector128.Create((byte)1, 0, 3, 2, 5, 4, 7, 6, 9, 8, 11, 10, 13, 12, 15, 14) : Vector128.Create((byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12);
        for (; src.Length >= 16 && dst.Length >= 16; src = src[16..], dst = dst[16..]) Vector128.Shuffle(Vector128.Create(src), order).CopyTo(dst);
        for (int i = 0; i < src.Length; i++) dst[i] = src[i ^ wordSize - 1];
    }
}
