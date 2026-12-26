// Port of the 8-bit parts of libavcodec/idctdsp.c and libavcodec/blockdsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Codec.Dsp;

/// <summary>Clamped transfers between row-major 8x8 coefficient blocks and pixels.</summary>
public static class IdctDsp
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Pack(Vector128<short> a, Vector128<short> b) => Sse2.IsSupported ? Sse2.PackUnsignedSaturate(a, b)
        : Vector128.Narrow(Vector128.Clamp(a, Vector128<short>.Zero, Vector128.Create((short)255)).AsUInt16(), Vector128.Clamp(b, Vector128<short>.Zero, Vector128.Create((short)255)).AsUInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store2(Span<byte> dst, int stride, Vector128<byte> v)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(dst, v.AsUInt64().ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(stride, 8), v.AsUInt64().GetElement(1));
    }

    /// <summary>ff_put_pixels_clamped.</summary>
    public static void PutPixelsClamped(ReadOnlySpan<short> block, Span<byte> dst, int stride)
    {
        block = block[..64];
        for (int y = 0; y < 8; y += 2)
            Store2(dst[(y * stride)..], stride, Pack(Vector128.Create(block.Slice(y * 8, 8)), Vector128.Create(block.Slice(y * 8 + 8, 8))));
    }

    /// <summary>ff_put_signed_pixels_clamped: like Put with a bias of 128.</summary>
    public static void PutSignedPixelsClamped(ReadOnlySpan<short> block, Span<byte> dst, int stride)
    {
        block = block[..64];
        var bias = Vector128.Create((byte)128);
        for (int y = 0; y < 8; y += 2)
            Store2(dst[(y * stride)..], stride, PackSigned(Vector128.Create(block.Slice(y * 8, 8)), Vector128.Create(block.Slice(y * 8 + 8, 8))) ^ bias);

        static Vector128<byte> PackSigned(Vector128<short> a, Vector128<short> b) => Vector128.NarrowWithSaturation(a, b).AsByte();
    }

    /// <summary>ff_add_pixels_clamped.</summary>
    public static void AddPixelsClamped(ReadOnlySpan<short> block, Span<byte> dst, int stride)
    {
        block = block[..64];
        for (int y = 0; y < 8; y += 2)
        {
            var d = dst[(y * stride)..];
            var p = Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(d), BinaryPrimitives.ReadUInt64LittleEndian(d.Slice(stride, 8))).AsByte();
            var a = Add(Vector128.WidenLower(p).AsInt16(), Vector128.Create(block.Slice(y * 8, 8)));
            var b = Add(Vector128.WidenUpper(p).AsInt16(), Vector128.Create(block.Slice(y * 8 + 8, 8)));
            Store2(d, stride, Pack(a, b));
        }

        static Vector128<short> Add(Vector128<short> x, Vector128<short> y) => Sse2.IsSupported ? Sse2.AddSaturate(x, y)
            : x + Vector128.Min(y, Vector128.Create((short)(short.MaxValue - 255)));
    }

    /// <summary>fill_block_tab[0] (width 16) / [1] (width 8).</summary>
    public static void FillBlock(Span<byte> dst, int stride, int width, int height, byte value)
    {
        for (int y = 0; y < height; y++) dst.Slice(y * stride, width).Fill(value);
    }
}
