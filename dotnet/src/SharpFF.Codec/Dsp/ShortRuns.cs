using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Dsp;

/// <summary>Copies and fills of mostly a few bytes, for which a call of <see cref="Span{T}.CopyTo"/> or <see cref="Span{T}.Fill"/> costs more than the work.</summary>
internal static class ShortRuns
{
    /// <summary>As <see cref="Span{T}.CopyTo"/>, also if the two overlap.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Copy(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        if (src.Length > 16) src.CopyTo(dst);
        else if (src.Length >= 8)
        {
            dst = dst[..src.Length];
            ulong first = BinaryPrimitives.ReadUInt64LittleEndian(src), last = BinaryPrimitives.ReadUInt64LittleEndian(src[^8..]);
            BinaryPrimitives.WriteUInt64LittleEndian(dst, first);
            BinaryPrimitives.WriteUInt64LittleEndian(dst[^8..], last);
        }
        else if (src.Length >= 4)
        {
            dst = dst[..src.Length];
            uint first = BinaryPrimitives.ReadUInt32LittleEndian(src), last = BinaryPrimitives.ReadUInt32LittleEndian(src[^4..]);
            BinaryPrimitives.WriteUInt32LittleEndian(dst, first);
            BinaryPrimitives.WriteUInt32LittleEndian(dst[^4..], last);
        }
        else if (src.Length > 0)
        {
            // the first, the middle and the last one, which can be the same
            dst = dst[..src.Length];
            byte first = src[0], middle = src[src.Length >> 1], last = src[^1];
            dst[0] = first;
            dst[dst.Length >> 1] = middle;
            dst[^1] = last;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Fill(Span<byte> dst, byte value)
    {
        if (dst.Length > 16) dst.Fill(value);
        else if (dst.Length >= 8)
        {
            ulong v = value * 0x0101010101010101UL;
            BinaryPrimitives.WriteUInt64LittleEndian(dst, v);
            BinaryPrimitives.WriteUInt64LittleEndian(dst[^8..], v);
        }
        else if (dst.Length >= 4)
        {
            uint v = value * 0x01010101u;
            BinaryPrimitives.WriteUInt32LittleEndian(dst, v);
            BinaryPrimitives.WriteUInt32LittleEndian(dst[^4..], v);
        }
        else if (dst.Length > 0)
        {
            dst[0] = value;
            dst[dst.Length >> 1] = value;
            dst[^1] = value;
        }
    }
}
