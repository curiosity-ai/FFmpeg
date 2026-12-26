// Replacement for libavcodec/vlc.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec;

/// <summary>
/// Multi-level VLC decoding table. Entry layout: (value &lt;&lt; 8) | (byte)len. len &gt; 0: value is the symbol;
/// len &lt; 0: value is the offset of a subtable indexed with -len bits; len == 0: invalid code (value -1, consumes nothing).
/// Codes may be up to 32 bits; symbols must fit in 24 signed bits.
/// </summary>
public sealed class Vlc
{
    private const int Invalid = -1 << 8;
    private readonly record struct Code(uint Bits, int Len, int Symbol); // Bits left-aligned

    public int Bits { get; }
    public int[] Table { get; }

    private Vlc(int bits, List<Code> codes)
    {
        if (bits is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(bits));
        Bits = bits;
        codes.Sort(static (a, b) => a.Bits.CompareTo(b.Bits));
        var table = new List<int>();
        Build(table, bits, codes, 0, codes.Count, 0);
        Table = [.. table];
    }

    /// <summary>ff_vlc_init_sparse. Entries with length 0 are skipped. symbols empty means symbol = index.</summary>
    /// <param name="littleEndian">VLC_INIT_LE: the first bit of a code is its least significant one; for <see cref="BitReaderLE"/>.</param>
    public static Vlc Create(int bits, ReadOnlySpan<byte> lengths, ReadOnlySpan<uint> codes, ReadOnlySpan<int> symbols = default, bool littleEndian = false)
    {
        var list = new List<Code>(lengths.Length);
        for (int i = 0; i < lengths.Length; i++)
            if (lengths[i] != 0)
                list.Add(new(littleEndian ? Reverse(codes[i]) : codes[i] << (32 - lengths[i]), lengths[i], symbols.IsEmpty ? i : symbols[i]));
        var vlc = new Vlc(bits, list);
        if (littleEndian) vlc.ReverseIndices(0, bits);
        return vlc;
    }

    private static uint Reverse(uint v)
    {
        v = (v >> 1 & 0x55555555) | (v & 0x55555555) << 1;
        v = (v >> 2 & 0x33333333) | (v & 0x33333333) << 2;
        v = (v >> 4 & 0x0f0f0f0f) | (v & 0x0f0f0f0f) << 4;
        return System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(v);
    }

    /// <summary>Reorders a table and its subtables for an index whose first bit is the least significant one.</summary>
    private void ReverseIndices(int offset, int bits)
    {
        var t = Table.AsSpan(offset, 1 << bits);
        for (int i = 0; i < t.Length; i++)
        {
            int j = (int)(Reverse((uint)i) >> (32 - bits));
            if (i < j) (t[i], t[j]) = (t[j], t[i]);
            if ((sbyte)t[i] < 0) ReverseIndices(t[i] >> 8, -(sbyte)t[i]);
        }
    }

    /// <summary>
    /// ff_vlc_init_from_lengths: codes are assigned in order from the lengths; negative lengths reserve code space
    /// without a symbol, zero lengths are skipped.
    /// </summary>
    public static Vlc FromLengths(int bits, ReadOnlySpan<sbyte> lengths, ReadOnlySpan<int> symbols = default, int symbolOffset = 0, bool littleEndian = false)
    {
        var list = new List<Code>(lengths.Length);
        ulong code = 0;
        for (int i = 0; i < lengths.Length; i++)
        {
            int len = Math.Abs((int)lengths[i]);
            if (len == 0) continue;
            if (code > uint.MaxValue || (code & ((1UL << (32 - len)) - 1)) != 0) throw SharpFFException.InvalidData("invalid VLC lengths");
            if (lengths[i] > 0) list.Add(new((uint)code, len, (symbols.IsEmpty ? i : symbols[i]) + symbolOffset));
            code += 1UL << (32 - len);
        }
        if (code > 1UL << 32) throw SharpFFException.InvalidData("over-subscribed VLC");
        var vlc = new Vlc(bits, list);
        if (littleEndian) vlc.ReverseIndices(0, bits);
        return vlc;
    }

    private static int Build(List<int> table, int bits, List<Code> codes, int start, int end, int consumed)
    {
        int offset = table.Count, size = 1 << bits;
        table.AddRange(Enumerable.Repeat(Invalid, size));
        for (int i = start; i < end;)
        {
            var c = codes[i];
            int idx = (int)(c.Bits << consumed >> (32 - bits));
            int len = c.Len - consumed;
            if (len <= bits)
            {
                for (int k = 0; k < 1 << (bits - len); k++)
                {
                    if (table[offset + idx + k] != Invalid) throw SharpFFException.InvalidData("incorrect VLC codes");
                    table[offset + idx + k] = c.Symbol << 8 | len;
                }
                i++;
                continue;
            }
            int j = i, sub = 0;
            for (; j < end && (int)(codes[j].Bits << consumed >> (32 - bits)) == idx; j++) sub = Math.Max(sub, codes[j].Len - consumed - bits);
            if (table[offset + idx] != Invalid) throw SharpFFException.InvalidData("incorrect VLC codes");
            sub = Math.Min(sub, bits);
            int subOffset = Build(table, sub, codes, i, j, consumed + bits);
            table[offset + idx] = subOffset << 8 | (byte)(sbyte)-sub;
            i = j;
        }
        return offset;
    }
}
