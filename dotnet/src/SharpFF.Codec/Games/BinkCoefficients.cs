// Port of read_dct_coeffs, unquantize_dct_coeffs and read_residue of libavcodec/bink.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Games;

/// <summary>
/// The coefficients and residues of Bink video come bit plane by bit plane. A list has what can still become other than 0: groups of 16 or
/// 32, of 4, and single coefficients. A bit says whether something in the entry begins in this plane. Then the entry is replaced by its parts.
/// </summary>
internal static class BinkCoefficients
{
    /// <summary>What an entry is, above the 8 bits with the number of its first coefficient.</summary>
    private const int First4 = 0 << 8, Next12 = 1 << 8, Four = 2 << 8, Single = 3 << 8;
    private const int Kind = 3 << 8;
    /// <summary>Single coefficients go before the start of the list, and groups behind its end.</summary>
    private const int ListStart = 64, ListSize = 128;

    /// <summary>Reads and dequantises a block, of which the first coefficient is there already. Returns the number of others, or -1 if the data is damaged.</summary>
    /// <param name="reader">The bits.</param>
    /// <param name="block">The coefficients.</param>
    /// <param name="quantizers">64 factors for each of 16 qualities, in the order of the scan.</param>
    /// <param name="quality">The quality; -1 if the bits have it.</param>
    public static int Read(ref BitReaderLE reader, Span<int> block, ReadOnlySpan<int> quantizers, int quality)
    {
        if (reader.BitsLeft < 4) return -1;
        var r = reader;
        Span<int> list = stackalloc int[ListSize];
        Span<byte> found = stackalloc byte[64];
        ReadOnlySpan<byte> scan = BinkTables.Scan;
        block = block[..64];
        int start = ListStart, end = ListStart, count = 0;
        list[end++] = 4 | First4;
        list[end++] = 24 | First4;
        list[end++] = 44 | First4;
        list[end++] = 1 | Single;
        list[end++] = 2 | Single;
        list[end++] = 3 | Single;
        for (int bits = (int)r.Read(4) - 1; bits >= 0; bits--)
            for (int i = start; i < end;)
            {
                int entry = list[i];
                if (entry == 0 || !r.ReadBit())
                {
                    i++;
                    continue;
                }
                int c = entry & 0xFF;
                if ((entry & Kind) == Next12)
                {
                    list[i] = c | Four;
                    for (int k = 4; k <= 12; k += 4) list[end++] = c + k | Four;
                    continue;
                }
                if ((entry & Kind) == Single)
                {
                    list[i++] = 0;
                    block[scan[c & 63]] = ReadValue(ref r, bits);
                    found[count++ & 63] = (byte)c;
                    continue;
                }
                if ((entry & Kind) == Four) list[i++] = 0;
                else list[i] = c + 4 | Next12;
                for (int last = c + 4; c < last; c++)
                {
                    if (r.ReadBit()) list[--start] = c | Single;
                    else
                    {
                        block[scan[c & 63]] = ReadValue(ref r, bits);
                        found[count++ & 63] = (byte)c;
                    }
                }
            }
        if (quality < 0) quality = (int)r.Read(4);
        reader = r;
        if (quality > 15) return -1;

        var factors = quantizers.Slice(64 * quality, 64);
        block[0] = block[0] * factors[0] >> 11;
        foreach (byte c in found[..count])
        {
            ref int v = ref block[scan[c & 63]];
            v = v * factors[c & 63] >> 11;
        }
        return count;
    }

    /// <summary>A value whose highest bit is in this plane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadValue(ref BitReaderLE r, int bits)
    {
        int v = (int)r.Read(bits + 1), sign = -(v >> bits), size = v & (1 << bits) - 1 | 1 << bits;
        return (size ^ sign) - sign;
    }

    /// <summary>read_residue: differences for a cleared block. At most <paramref name="most"/> bits of values are in it.</summary>
    public static void ReadResidue(ref BitReaderLE reader, Span<short> block, int most)
    {
        var r = reader;
        block = block[..64];
        Span<int> list = stackalloc int[ListSize];
        Span<byte> found = stackalloc byte[64];
        ReadOnlySpan<byte> scan = BinkTables.Scan;
        int start = ListStart, end = ListStart, count = 0;
        list[end++] = 4 | First4;
        list[end++] = 24 | First4;
        list[end++] = 44 | First4;
        list[end++] = 0 | Four;
        for (int mask = 1 << (int)r.Read(3); mask != 0; mask >>= 1)
        {
            foreach (byte position in found[..count])
            {
                if (!r.ReadBit()) continue;
                ref short v = ref block[position & 63];
                v = (short)(v < 0 ? v - mask : v + mask);
                if (--most < 0) goto done;
            }
            for (int i = start; i < end;)
            {
                int entry = list[i];
                if (entry == 0 || !r.ReadBit())
                {
                    i++;
                    continue;
                }
                int c = entry & 0xFF;
                if ((entry & Kind) == Next12)
                {
                    list[i] = c | Four;
                    for (int k = 4; k <= 12; k += 4) list[end++] = c + k | Four;
                    continue;
                }
                int last = c + 4;
                bool isSingle = (entry & Kind) == Single;
                if (isSingle) last = c + 1;
                if ((entry & Kind) == First4) list[i] = c + 4 | Next12;
                else list[i++] = 0;
                for (; c < last; c++)
                {
                    if (!isSingle && r.ReadBit())
                    {
                        list[--start] = c | Single;
                        continue;
                    }
                    byte position = scan[c & 63];
                    found[count++ & 63] = position;
                    block[position & 63] = (short)(r.ReadBit() ? -mask : mask);
                    if (--most < 0) goto done;
                }
            }
        }
    done:
        reader = r;
    }
}
