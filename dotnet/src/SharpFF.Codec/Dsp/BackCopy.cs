// Port of av_memcpy_backptr of libavutil/mem.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Dsp;

/// <summary>Copies within a buffer as in LZ77: the target may overlap the source, which then repeats.</summary>
internal static class BackCopy
{
    /// <summary>Copies <paramref name="count"/> bytes from <paramref name="back"/> (&gt; 0) bytes before <paramref name="position"/> to there.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Copy(Span<byte> buffer, int position, int back, int count)
    {
        if (count is >= 4 and <= 16 && back >= count)
        {
            var src = buffer.Slice(position - back, count);
            var dst = buffer.Slice(position, count);
            if (count >= 8)
            {
                ulong first = BinaryPrimitives.ReadUInt64LittleEndian(src), last = BinaryPrimitives.ReadUInt64LittleEndian(src[^8..]);
                BinaryPrimitives.WriteUInt64LittleEndian(dst, first);
                BinaryPrimitives.WriteUInt64LittleEndian(dst[^8..], last);
            }
            else
            {
                uint first = BinaryPrimitives.ReadUInt32LittleEndian(src), last = BinaryPrimitives.ReadUInt32LittleEndian(src[^4..]);
                BinaryPrimitives.WriteUInt32LittleEndian(dst, first);
                BinaryPrimitives.WriteUInt32LittleEndian(dst[^4..], last);
            }
            return;
        }
        CopyAny(buffer, position, back, count);
    }

    private static void CopyAny(Span<byte> buffer, int position, int back, int count)
    {
        if (back == 1)
        {
            buffer.Slice(position, count).Fill(buffer[position - 1]);
            return;
        }
        // What has been copied extends the pattern.
        for (int source = position - back; count > 0;)
        {
            int n = Math.Min(position - source, count);
            buffer.Slice(source, n).CopyTo(buffer[position..]);
            position += n;
            count -= n;
        }
    }
}
