// Port of libavcodec/binkdsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Games;

/// <summary>Transform and copies of Bink video. Pixels wrap around.</summary>
internal static class BinkDsp
{
    /// <summary>bink_idct_put, or bink_idct_add if <paramref name="add"/> is set.</summary>
    /// <param name="block">The coefficients.</param>
    /// <param name="dst">8x8 pixels.</param>
    /// <param name="stride">The distance of its lines.</param>
    /// <param name="add">Whether to add the result to the pixels.</param>
    public static void Transform(ReadOnlySpan<int> block, Span<byte> dst, int stride, bool add)
    {
        Vector256<int> a = Vector256.Create(block), b = Vector256.Create(block[8..]), c = Vector256.Create(block[16..]), d = Vector256.Create(block[24..]);
        Vector256<int> e = Vector256.Create(block[32..]), f = Vector256.Create(block[40..]), g = Vector256.Create(block[48..]), h = Vector256.Create(block[56..]);
        Pass(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        IntBlock.Transpose(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        Pass(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        // columns of bytes
        var round = Vector256.Create(0x7F);
        var ab = Vector256.Narrow(a + round >> 8, b + round >> 8);
        var cd = Vector256.Narrow(c + round >> 8, d + round >> 8);
        var ef = Vector256.Narrow(e + round >> 8, f + round >> 8);
        var gh = Vector256.Narrow(g + round >> 8, h + round >> 8);
        Vector128<byte> t0 = Vector128.Narrow(ab.GetLower(), ab.GetUpper()).AsByte(), t1 = Vector128.Narrow(cd.GetLower(), cd.GetUpper()).AsByte();
        Vector128<byte> t2 = Vector128.Narrow(ef.GetLower(), ef.GetUpper()).AsByte(), t3 = Vector128.Narrow(gh.GetLower(), gh.GetUpper()).AsByte();
        // A 16 bytes long transposition in four steps: each one interleaves the halves.
        Interleave(ref t0, ref t1, ref t2, ref t3);
        Interleave(ref t0, ref t1, ref t2, ref t3);
        Interleave(ref t0, ref t1, ref t2, ref t3);
        Store(t0, dst, stride, add);
        Store(t1, dst[(2 * stride)..], stride, add);
        Store(t2, dst[(4 * stride)..], stride, add);
        Store(t3, dst[(6 * stride)..], stride, add);
    }

    /// <summary>One step of a transposition of 8x8 bytes: the 64 bytes are shuffled like cards.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Interleave(ref Vector128<byte> a, ref Vector128<byte> b, ref Vector128<byte> c, ref Vector128<byte> d) =>
        (a, b, c, d) = (Simd.ZipLow(a, c), Simd.ZipHigh(a, c), Simd.ZipLow(b, d), Simd.ZipHigh(b, d));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector128<byte> lines, Span<byte> dst, int stride, bool add)
    {
        var second = dst.Slice(stride, 8);
        if (add) lines += Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(dst), BinaryPrimitives.ReadUInt64LittleEndian(second)).AsByte();
        BinaryPrimitives.WriteUInt64LittleEndian(dst, lines.AsUInt64().ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(second, lines.AsUInt64().GetElement(1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Multiply(Vector256<int> v, int factor) => v * factor >> 11;

    /// <summary>IDCT_TRANSFORM without the rounding.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass(ref Vector256<int> s0, ref Vector256<int> s1, ref Vector256<int> s2, ref Vector256<int> s3,
        ref Vector256<int> s4, ref Vector256<int> s5, ref Vector256<int> s6, ref Vector256<int> s7)
    {
        const int C4 = 2896, C6 = 2217, C2 = 3784, Sum = -5352; // 12 bits
        Vector256<int> a0 = s0 + s4, a1 = s0 - s4, a2 = s2 + s6, a3 = Multiply(s2 - s6, C4);
        Vector256<int> a4 = s5 + s3, a5 = s5 - s3, a6 = s1 + s7, a7 = s1 - s7;
        Vector256<int> b0 = a4 + a6, b1 = Multiply(a5 + a7, C2), b2 = Multiply(a5, Sum) - b0 + b1, b3 = Multiply(a6 - a4, C4) - b2, b4 = Multiply(a7, C6) + b3 - b1;
        Vector256<int> outer = a0 + a2, inner = a0 - a2, second = a1 + a3 - a2, third = a1 - a3 + a2;
        s0 = outer + b0;
        s1 = second + b2;
        s2 = third + b3;
        s3 = inner - b4;
        s4 = inner + b4;
        s5 = third - b3;
        s6 = second - b2;
        s7 = outer - b0;
    }

    /// <summary>The transform of a block with only its first coefficient.</summary>
    public static byte TransformConstant(int coefficient) => (byte)(coefficient + 0x7F >> 8);

    public static void Fill(Span<byte> dst, int stride, byte value, int size = 8)
    {
        for (int y = 0; y < size; y++) dst.Slice(y * stride, size).Fill(value);
    }

    public static void Add(Span<byte> dst, int stride, byte value)
    {
        for (int y = 0; y < 8; y += 2) Store(Vector128.Create(value), dst[(y * stride)..], stride, true);
    }

    /// <summary>add_pixels8.</summary>
    public static void Add(Span<byte> dst, int stride, ReadOnlySpan<short> block)
    {
        for (int y = 0; y < 8; y += 2)
            Store(Vector128.Narrow(Vector128.Create(block[(8 * y)..]), Vector128.Create(block[(8 * y + 8)..])).AsByte(), dst[(y * stride)..], stride, true);
    }

    /// <summary>put_pixels8. Copies in one picture go line by line.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Copy(ReadOnlySpan<byte> src, Span<byte> dst, int stride)
    {
        for (int o = 0; o <= 7 * stride; o += stride) BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(o, 8), BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(o, 8)));
    }

    /// <summary>scale_block: 8x8 pixels become 16x16.</summary>
    public static void Double(ReadOnlySpan<byte> src, Span<byte> dst, int stride)
    {
        for (int y = 0; y < 8; y++)
        {
            var line = Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(8 * y, 8))).AsByte();
            line = Simd.ZipLow(line, line);
            line.CopyTo(dst.Slice(2 * y * stride, 16));
            line.CopyTo(dst.Slice((2 * y + 1) * stride, 16));
        }
    }
}
