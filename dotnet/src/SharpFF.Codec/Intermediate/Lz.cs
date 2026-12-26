// Port of libavcodec/lzf.c and of lz4_decompress of notchlc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.Intermediate;

/// <summary>Byte-oriented LZ77 formats. The output buffers need <see cref="Slack"/> bytes more than the data, for copies of whole vectors.</summary>
internal static class Lz
{
    public const int Slack = 64;

    /// <summary>Decompresses LZ4 blocks to exactly <paramref name="size"/> bytes, else throws. What lies before the output counts as zeros.</summary>
    public static void DecompressLz4(ReadOnlySpan<byte> source, Span<byte> output, int size)
    {
        int s = 0, d = 0;
        while (s < source.Length)
        {
            int token = source[s++], literals = token >> 4;
            if (literals == 15) literals += ReadLength(source, ref s);
            if (source.Length - s < literals || size - d < literals) throw Damaged();
            if (literals <= 16 && source.Length - s >= 16) Vector128.Create(source.Slice(s, 16)).CopyTo(output[d..]);
            else source.Slice(s, literals).CopyTo(output[d..]);
            s += literals;
            d += literals;
            if (s >= source.Length) break;

            int distance = s + 2 <= source.Length ? BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(s, 2)) : 0;
            s += 2;
            if (distance == 0) throw Damaged();
            int length = token & 15;
            if (length == 15) length += ReadLength(source, ref s);
            length += 4;
            if (size - d < length) throw Damaged();
            if (distance > d)
            {
                int zeros = Math.Min(distance - d, length);
                output.Slice(d, zeros).Clear();
                d += zeros;
                length -= zeros;
                if (length == 0) continue;
            }
            CopyMatch(output, d, distance, length);
            d += length;
        }
        if (d != size) throw Damaged();
    }

    private static int ReadLength(ReadOnlySpan<byte> source, ref int s)
    {
        int sum = 0, b;
        do
        {
            b = s < source.Length ? source[s++] : 0;
            if ((sum += b) > int.MaxValue / 2) throw Damaged();
        } while (b == 255);
        return sum;
    }

    /// <summary>ff_lzf_uncompress: returns the number of bytes, which can be more than the needed ones.</summary>
    public static int DecompressLzf(ReadOnlySpan<byte> source, ref byte[] buffer, int needed)
    {
        const int LiteralMax = 32, LongMatch = 9;
        int s = 0, d = 0;
        while (source.Length - s > 2 && d < needed)
        {
            int token = source[s++];
            if (buffer.Length - d < 264 + Slack) Array.Resize(ref buffer, Math.Max(needed, d) + 264 + Slack);
            if (token < LiteralMax)
            {
                source.Slice(s, token + 1).CopyTo(buffer.AsSpan(d));
                s += token + 1;
                d += token + 1;
                continue;
            }
            int length = 2 + (token >> 5), distance = ((token & 31) << 8) + 1;
            if (length == LongMatch) length += source[s++];
            distance += s < source.Length ? source[s++] : 0;
            if (distance > d) throw Damaged();
            CopyMatch(buffer, d, distance, length);
            d += length;
        }
        return d;
    }

    /// <summary>Repeats what is <paramref name="distance"/> bytes back. May write up to 31 bytes too much.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyMatch(Span<byte> output, int d, int distance, int length)
    {
        var from = output.Slice(d - distance, length + distance + 32);
        if (distance >= 32)
        {
            int i = 0;
            do
            {
                Vector256.Create<byte>(from.Slice(i, 32)).CopyTo(from.Slice(i + distance, 32));
                i += 32;
            } while (i < length);
        }
        else CopyPattern(from, distance, length);
    }

    /// <summary>A pattern shorter than a vector: every copy doubles what is there.</summary>
    private static void CopyPattern(Span<byte> from, int distance, int length)
    {
        int have = distance, end = distance + length;
        while (have < end)
        {
            int n = Math.Min(have, end - have);
            from[..n].CopyTo(from[have..]);
            have += n;
        }
    }

    private static SharpFFException Damaged() => SharpFFException.InvalidData("damaged compressed data");
}
