using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Util;

/// <summary>
/// Safe replacements for MemoryMarshal.Cast (which is caller-unsafe and therefore banned): bulk little-endian
/// copies between typed spans and the byte storage of frames/packets, at close to memcpy speed.
/// Counts are taken from the typed span; the byte span must be at least that large.
/// </summary>
public static class Bytes
{
    public static void Write(ReadOnlySpan<short> src, Span<byte> dst)
    {
        dst = dst[..(src.Length * 2)];
        while (src.Length >= Vector256<short>.Count)
        {
            Vector256.Create(src).AsByte().CopyTo(dst);
            src = src[Vector256<short>.Count..];
            dst = dst[32..];
        }
        for (int i = 0; i < src.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(dst[(i * 2)..], src[i]);
    }

    public static void Write(ReadOnlySpan<ushort> src, Span<byte> dst)
    {
        dst = dst[..(src.Length * 2)];
        while (src.Length >= Vector256<ushort>.Count)
        {
            Vector256.Create(src).AsByte().CopyTo(dst);
            src = src[Vector256<ushort>.Count..];
            dst = dst[32..];
        }
        for (int i = 0; i < src.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(dst[(i * 2)..], src[i]);
    }

    public static void Write(ReadOnlySpan<int> src, Span<byte> dst)
    {
        dst = dst[..(src.Length * 4)];
        while (src.Length >= Vector256<int>.Count)
        {
            Vector256.Create(src).AsByte().CopyTo(dst);
            src = src[Vector256<int>.Count..];
            dst = dst[32..];
        }
        for (int i = 0; i < src.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(dst[(i * 4)..], src[i]);
    }

    public static void Write(ReadOnlySpan<float> src, Span<byte> dst)
    {
        dst = dst[..(src.Length * 4)];
        while (src.Length >= Vector256<float>.Count)
        {
            Vector256.Create(src).AsByte().CopyTo(dst);
            src = src[Vector256<float>.Count..];
            dst = dst[32..];
        }
        for (int i = 0; i < src.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(dst[(i * 4)..], src[i]);
    }

    public static void Write(ReadOnlySpan<double> src, Span<byte> dst)
    {
        dst = dst[..(src.Length * 8)];
        while (src.Length >= Vector256<double>.Count)
        {
            Vector256.Create(src).AsByte().CopyTo(dst);
            src = src[Vector256<double>.Count..];
            dst = dst[32..];
        }
        for (int i = 0; i < src.Length; i++) BinaryPrimitives.WriteDoubleLittleEndian(dst[(i * 8)..], src[i]);
    }

    public static void Read(ReadOnlySpan<byte> src, Span<short> dst)
    {
        src = src[..(dst.Length * 2)];
        while (dst.Length >= Vector256<short>.Count)
        {
            Vector256.Create(src).AsInt16().CopyTo(dst);
            src = src[32..];
            dst = dst[Vector256<short>.Count..];
        }
        for (int i = 0; i < dst.Length; i++) dst[i] = BinaryPrimitives.ReadInt16LittleEndian(src[(i * 2)..]);
    }

    public static void Read(ReadOnlySpan<byte> src, Span<ushort> dst)
    {
        src = src[..(dst.Length * 2)];
        while (dst.Length >= Vector256<ushort>.Count)
        {
            Vector256.Create(src).AsUInt16().CopyTo(dst);
            src = src[32..];
            dst = dst[Vector256<ushort>.Count..];
        }
        for (int i = 0; i < dst.Length; i++) dst[i] = BinaryPrimitives.ReadUInt16LittleEndian(src[(i * 2)..]);
    }

    public static void Read(ReadOnlySpan<byte> src, Span<int> dst)
    {
        src = src[..(dst.Length * 4)];
        while (dst.Length >= Vector256<int>.Count)
        {
            Vector256.Create(src).AsInt32().CopyTo(dst);
            src = src[32..];
            dst = dst[Vector256<int>.Count..];
        }
        for (int i = 0; i < dst.Length; i++) dst[i] = BinaryPrimitives.ReadInt32LittleEndian(src[(i * 4)..]);
    }

    public static void Read(ReadOnlySpan<byte> src, Span<float> dst)
    {
        src = src[..(dst.Length * 4)];
        while (dst.Length >= Vector256<float>.Count)
        {
            Vector256.Create(src).AsSingle().CopyTo(dst);
            src = src[32..];
            dst = dst[Vector256<float>.Count..];
        }
        for (int i = 0; i < dst.Length; i++) dst[i] = BinaryPrimitives.ReadSingleLittleEndian(src[(i * 4)..]);
    }

    public static void Read(ReadOnlySpan<byte> src, Span<double> dst)
    {
        src = src[..(dst.Length * 8)];
        while (dst.Length >= Vector256<double>.Count)
        {
            Vector256.Create(src).AsDouble().CopyTo(dst);
            src = src[32..];
            dst = dst[Vector256<double>.Count..];
        }
        for (int i = 0; i < dst.Length; i++) dst[i] = BinaryPrimitives.ReadDoubleLittleEndian(src[(i * 8)..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint FourCC(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt32LittleEndian(s);
    /// <summary>MKTAG: little-endian four character code.</summary>
    public static uint Tag(string s) => (byte)s[0] | (uint)(byte)s[1] << 8 | (uint)(byte)s[2] << 16 | (uint)(byte)s[3] << 24;
}
