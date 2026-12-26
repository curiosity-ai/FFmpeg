// Port of libavcodec/mss2dsp.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Mss;

/// <summary>What MSS2 does with its WMV9 pictures.</summary>
internal static class Mss2Dsp
{
    private const int RedFromCr = 91881, GreenFromCb = -22554, GreenFromCr = -46802, BlueFromCb = 116130;

    /// <summary>One line of mss2_blit_wmv9_template.</summary>
    /// <param name="dst">R, G and B.</param>
    /// <param name="mask">If it is not empty, only the pixels with <paramref name="maskColor"/> in it change.</param>
    /// <param name="maskColor">See there.</param>
    /// <param name="luma">A sample for every pixel.</param>
    /// <param name="cb">A sample for every two pixels.</param>
    /// <param name="cr">The same.</param>
    public static void ConvertLine(Span<byte> dst, ReadOnlySpan<byte> mask, int maskColor, ReadOnlySpan<byte> luma, ReadOnlySpan<byte> cb, ReadOnlySpan<byte> cr)
    {
        int x = 0;
        for (; x <= luma.Length - 16; x += 16)
        {
            var selected = Vector128<byte>.AllBitsSet;
            if (!mask.IsEmpty)
            {
                selected = Vector128.Equals(Vector128.Create(mask.Slice(x, 16)), Vector128.Create((byte)maskColor));
                if (selected == Vector128<byte>.Zero) continue;
            }
            Convert(Vector128.Create(luma.Slice(x, 16)), Vector128.CreateScalar(Read8(cb, x / 2)).AsByte(), Vector128.CreateScalar(Read8(cr, x / 2)).AsByte(), selected, dst.Slice(3 * x, 48));
        }
        for (; x < luma.Length; x++)
        {
            if (!mask.IsEmpty && mask[x] != maskColor) continue;
            int y = luma[x], u = cb[x >> 1] - 128, v = cr[x >> 1] - 128;
            var pixel = dst.Slice(3 * x, 3);
            pixel[0] = MathUtil.ClipUInt8(y + (RedFromCr * v + 32768 >> 16));
            pixel[1] = MathUtil.ClipUInt8(y + (GreenFromCb * u + GreenFromCr * v + 32768 >> 16));
            pixel[2] = MathUtil.ClipUInt8(y + (BlueFromCb * u + 32768 >> 16));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Read8(ReadOnlySpan<byte> src, int x) => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(x, 8));

    /// <summary>16 pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Convert(Vector128<byte> luma, Vector128<byte> cb, Vector128<byte> cr, Vector128<byte> selected, Span<byte> dst)
    {
        var middle = Vector128.Create((short)128);
        Vector128<short> u = Vector128.WidenLower(cb).AsInt16() - middle, v = Vector128.WidenLower(cr).AsInt16() - middle;
        Vector128<int> u0 = Vector128.WidenLower(u), u1 = Vector128.WidenUpper(u), v0 = Vector128.WidenLower(v), v1 = Vector128.WidenUpper(v);
        var round = Vector128.Create(32768);
        var r = Vector128.Narrow(v0 * RedFromCr + round >> 16, v1 * RedFromCr + round >> 16);
        var g = Vector128.Narrow(u0 * GreenFromCb + v0 * GreenFromCr + round >> 16, u1 * GreenFromCb + v1 * GreenFromCr + round >> 16);
        var b = Vector128.Narrow(u0 * BlueFromCb + round >> 16, u1 * BlueFromCb + round >> 16);
        Vector128<short> y0 = Vector128.WidenLower(luma).AsInt16(), y1 = Vector128.WidenUpper(luma).AsInt16();
        var red = Simd.PackUs(y0 + Simd.ZipLow(r, r), y1 + Simd.ZipHigh(r, r));
        var green = Simd.PackUs(y0 + Simd.ZipLow(g, g), y1 + Simd.ZipHigh(g, g));
        var blue = Simd.PackUs(y0 + Simd.ZipLow(b, b), y1 + Simd.ZipHigh(b, b));

        // R0 G0 R1 G1 .. and B0 0 B1 0 .. become R0 G0 B0 0 .., and then four of these pixels twelve bytes
        Vector128<short> rg0 = Simd.ZipLow(red, green).AsInt16(), rg1 = Simd.ZipHigh(red, green).AsInt16();
        Vector128<short> b0 = Simd.ZipLow(blue, selected).AsInt16(), b1 = Simd.ZipHigh(blue, selected).AsInt16();
        Store4(Simd.ZipLow(rg0, b0).AsByte(), dst);
        Store4(Simd.ZipHigh(rg0, b0).AsByte(), dst[12..]);
        Store4(Simd.ZipLow(rg1, b1).AsByte(), dst[24..]);
        Store4(Simd.ZipHigh(rg1, b1).AsByte(), dst[36..]);
    }

    /// <summary>Four pixels of R, G, B and whether to write them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store4(Vector128<byte> pixels, Span<byte> dst)
    {
        var old = Vector128.CreateScalar(Read8(dst, 0)).AsUInt32().WithElement(2, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(dst.Slice(8, 4))).AsByte();
        var bytes = Vector128.ShuffleNative(pixels, Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 15, 15, 15, 15));
        var written = Vector128.ShuffleNative(pixels, Vector128.Create((byte)3, 3, 3, 7, 7, 7, 11, 11, 11, 15, 15, 15, 15, 15, 15, 15));
        bytes = Vector128.ConditionalSelect(written, bytes, old);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(dst, bytes.AsUInt64().ToScalar());
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(8, 4), bytes.AsUInt32().GetElement(2));
    }

    /// <summary>upsample_plane_c: doubles the size of a plane in place, first the height and then the width, beginning at the end.</summary>
    public static void DoubleSize(Span<byte> plane, int stride, int width, int height)
    {
        if (width == 0 || height == 0) return;
        width += width & 1;
        height += height & 1;
        int y = height - 1;
        plane.Slice(stride * (y >> 1), width).CopyTo(plane[(stride * y)..]);
        int half = (width - 1 >> 1) + 1;
        while ((y -= 2) > 0)
            Interpolate(plane.Slice(stride * (y + 1 >> 1), half), plane.Slice(stride * (y >> 1), half), plane.Slice(stride * (y + 1), half), plane.Slice(stride * y, half));
        for (y = height - 1; y >= 0; y--) DoubleWidth(plane.Slice(stride * y, width));
    }

    /// <summary>Two lines between two others. The nearer one counts three times.</summary>
    private static void Interpolate(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> nearA, Span<byte> nearB)
    {
        int x = 0;
        for (; x <= a.Length - 16; x += 16)
        {
            var (first, second) = Mix(Vector128.Create(a.Slice(x, 16)), Vector128.Create(b.Slice(x, 16)), 2);
            first.CopyTo(nearA.Slice(x, 16));
            second.CopyTo(nearB.Slice(x, 16));
        }
        for (; x < a.Length; x++)
        {
            int va = a[x], vb = b[x];
            nearA[x] = (byte)(3 * va + vb + 2 >> 2);
            nearB[x] = (byte)(va + 3 * vb + 2 >> 2);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector128<byte> NearA, Vector128<byte> NearB) Mix(Vector128<byte> a, Vector128<byte> b, ushort round)
    {
        Vector128<ushort> a0 = Vector128.WidenLower(a), a1 = Vector128.WidenUpper(a), b0 = Vector128.WidenLower(b), b1 = Vector128.WidenUpper(b);
        Vector128<ushort> sum0 = a0 + b0 + Vector128.Create(round), sum1 = a1 + b1 + Vector128.Create(round);
        return (Vector128.Narrow(sum0 + a0 + a0 >> 2, sum1 + a1 + a1 >> 2), Vector128.Narrow(sum0 + b0 + b0 >> 2, sum1 + b1 + b1 >> 2));
    }

    private static void DoubleWidth(Span<byte> line)
    {
        line[^1] = line[line.Length - 1 >> 1];
        // Behind the first one there are two new samples between each two of the old ones.
        int x = line.Length / 2 - 1;
        for (; x >= 16; x -= 16)
        {
            var (first, second) = Mix(Vector128.Create<byte>(line.Slice(x - 16, 16)), Vector128.Create<byte>(line.Slice(x - 15, 16)), 1);
            Simd.ZipHigh(first, second).CopyTo(line.Slice(2 * x - 15, 16));
            Simd.ZipLow(first, second).CopyTo(line.Slice(2 * x - 31, 16));
        }
        while (--x >= 0)
        {
            int a = line[x], b = line[x + 1];
            line[2 * x + 1] = (byte)(3 * a + b + 1 >> 2);
            line[2 * x + 2] = (byte)(a + 3 * b + 1 >> 2);
        }
    }
}
