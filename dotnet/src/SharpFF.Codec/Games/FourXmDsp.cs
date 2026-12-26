// Port of the transform of libavcodec/4xm.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Games;

/// <summary>Transform and colours of 4X Movie key frames.</summary>
internal static class FourXmDsp
{
    /// <summary>idct: from 64 coefficients to 64 samples.</summary>
    public static void Transform(ReadOnlySpan<int> block, Span<short> dst)
    {
        Vector256<int> a = Vector256.Create(block), b = Vector256.Create(block[8..]), c = Vector256.Create(block[16..]), d = Vector256.Create(block[24..]);
        Vector256<int> e = Vector256.Create(block[32..]), f = Vector256.Create(block[40..]), g = Vector256.Create(block[48..]), h = Vector256.Create(block[56..]);
        Pass(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        IntBlock.Transpose(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        Pass(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        Vector128<short> r0 = Shorten(a), r1 = Shorten(b), r2 = Shorten(c), r3 = Shorten(d), r4 = Shorten(e), r5 = Shorten(f), r6 = Shorten(g), r7 = Shorten(h);
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        r0.CopyTo(dst);
        r1.CopyTo(dst[8..]);
        r2.CopyTo(dst[16..]);
        r3.CopyTo(dst[24..]);
        r4.CopyTo(dst[32..]);
        r5.CopyTo(dst[40..]);
        r6.CopyTo(dst[48..]);
        r7.CopyTo(dst[56..]);
    }

    /// <summary>The same if only the first coefficient is not 0.</summary>
    public static void TransformConstant(int coefficient, Span<short> dst) => dst[..64].Fill((short)(coefficient >> 6));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Shorten(Vector256<int> v)
    {
        v >>= 6;
        return Vector128.Narrow(v.GetLower(), v.GetUpper());
    }

    /// <summary>MULTIPLY.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Multiply(Vector256<int> v, int factor) => v * factor >> 16;

    /// <summary>One pass of the transform after Arai, Agui and Nakajima.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass(ref Vector256<int> s0, ref Vector256<int> s1, ref Vector256<int> s2, ref Vector256<int> s3,
        ref Vector256<int> s4, ref Vector256<int> s5, ref Vector256<int> s6, ref Vector256<int> s7)
    {
        const int C1082 = 70936, C1414 = 92682, C1847 = 121095, C2613 = 171254; // 16 bits after the point
        Vector256<int> sum04 = s0 + s4, diff04 = s0 - s4, sum26 = s2 + s6, diff26 = Multiply(s2 - s6, C1414) - sum26;
        Vector256<int> even0 = sum04 + sum26, even3 = sum04 - sum26, even1 = diff04 + diff26, even2 = diff04 - diff26;
        Vector256<int> z13 = s5 + s3, z10 = s5 - s3, z11 = s1 + s7, z12 = s1 - s7;
        Vector256<int> odd7 = z11 + z13, z5 = Multiply(z10 + z12, C1847);
        var odd6 = Multiply(z10, -C2613) + z5 - odd7;
        var odd5 = Multiply(z11 - z13, C1414) - odd6;
        var odd4 = Multiply(z12, C1082) - z5 + odd5;
        s0 = even0 + odd7;
        s7 = even0 - odd7;
        s1 = even1 + odd6;
        s6 = even1 - odd6;
        s2 = even2 + odd5;
        s5 = even2 - odd5;
        s4 = even3 + odd4;
        s3 = even3 - odd4;
    }

    /// <summary>The colours of idct_put for 16 pixels: two times 8 samples of luma, and 8 of each chroma.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Convert(ReadOnlySpan<short> left, ReadOnlySpan<short> right, ReadOnlySpan<short> cb, ReadOnlySpan<short> cr, Span<byte> dst)
    {
        Vector128<short> u = Vector128.Create(cb), v = Vector128.Create(cr), forGreen = u + v >> 1;
        Convert(Vector128.Create(left), Simd.ZipLow(u, u), Simd.ZipLow(v, v), Simd.ZipLow(forGreen, forGreen)).CopyTo(dst);
        Convert(Vector128.Create(right), Simd.ZipHigh(u, u), Simd.ZipHigh(v, v), Simd.ZipHigh(forGreen, forGreen)).CopyTo(dst[16..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Convert(Vector128<short> luma, Vector128<short> cb, Vector128<short> cr, Vector128<short> forGreen)
    {
        // Blue is not limited and carries into the others, also when 16 bits are not enough for the sum.
        Vector128<int> blue0 = Vector128.WidenLower(cb), blue1 = Vector128.WidenUpper(cb);
        blue0 = blue0 + blue0 + Vector128.WidenLower(luma) >> 3;
        blue1 = blue1 + blue1 + Vector128.WidenUpper(luma) >> 3;
        var green = (luma - forGreen & Vector128.Create((short)0xFC)) << 3;
        var red = (luma + cr & Vector128.Create((short)0xF8)) << 8;
        return (Vector128.Narrow(blue0, blue1) + green + red).AsByte();
    }
}
