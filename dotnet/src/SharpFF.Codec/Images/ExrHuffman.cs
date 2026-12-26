// Port of the Huffman decoder of libavcodec/exr.c (LGPL-2.1-or-later).
using System.Buffers.Binary;

namespace SharpFF.Codec.Images;

/// <summary>
/// 16-bit symbols with canonical codes, longer ones first, preceded by the lengths of the codes; one symbol repeats the one before.
/// </summary>
internal sealed class ExrHuffman
{
    private const int TableBits = 12, MaxLength = 32, Symbols = (1 << 16) + 1;
    private const int LengthShift = 48, CountShift = 56;

    private readonly byte[] _lengths = new byte[Symbols];
    /// <summary>The symbols in the order of the lengths of their codes.</summary>
    private readonly ushort[] _symbols = new ushort[Symbols];
    /// <summary>By length: the first code, with its first bit on top, and where its symbols start.</summary>
    private readonly uint[] _firstCodes = new uint[MaxLength + 1];
    private readonly int[] _firstSymbols = new int[MaxLength + 1];
    /// <summary>Which of the symbols stands for a repeat.</summary>
    private int _repeatIndex;
    /// <summary>The length of the shortest codes that the table has no room for.</summary>
    private int _shortestLong;

    private readonly uint[] _single = new uint[1 << TableBits]; // length << 16 | symbol
    /// <summary>
    /// For the next 12 bits up to three symbols in the lower 48 bits, the length of their codes and their number, which is 0 for the
    /// repeat symbol. 0 for longer codes.
    /// </summary>
    private readonly ulong[] _table = new ulong[1 << TableBits];

    /// <summary>Decodes a block.</summary>
    /// <param name="valid">False if the symbols do not fit</param>
    /// <returns>
    /// False if the codes are not a complete set, as in damaged files only, or if C has no tables for them. What it does then depends on how
    /// it builds tables.
    /// </returns>
    public bool TryDecode(ReadOnlySpan<byte> data, Span<byte> to, out bool valid)
    {
        valid = false;
        if (data.Length < 20) return false;
        int first = BinaryPrimitives.ReadInt32LittleEndian(data), last = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        uint bits = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        if (first < 0 || last >= Symbols || first >= last) return false;
        data = data[20..];
        int size = ReadLengths(data, _lengths.AsSpan(first, last - first + 1));
        if (size < 0 || !BuildCodes(first, last)) return false;
        data = data[size..];
        if (bits > 8L * data.Length || bits > int.MaxValue) return false;
        valid = Decode(data, (int)bits, to);
        return true;
    }

    /// <summary>Lengths have 6 bits; from 59 on they stand for a number of zeros.</summary>
    /// <returns>The number of bytes or -1</returns>
    private static int ReadLengths(ReadOnlySpan<byte> data, Span<byte> lengths)
    {
        const int ShortRun = 59, LongRun = 63;
        var bits = new BitReader(data);
        for (int i = 0; i < lengths.Length;)
        {
            if (bits.BitsLeft < 6) return -1;
            int length = (int)bits.Read(6);
            if (length < ShortRun)
            {
                lengths[i++] = (byte)length;
                continue;
            }
            int run = length == LongRun ? (int)bits.Read(8) + 2 + LongRun - ShortRun : length - ShortRun + 2;
            if (run > lengths.Length - i) return -1;
            lengths.Slice(i, run).Clear();
            i += run;
        }
        return bits.BitsLeft < 0 ? -1 : (bits.Position + 7) / 8;
    }

    private bool BuildCodes(int first, int last)
    {
        Span<int> counts = stackalloc int[64];
        counts.Clear();
        var lengths = _lengths.AsSpan(first, last - first + 1);
        foreach (byte length in lengths) counts[length & 63]++;
        ulong space = 0;
        for (int length = MaxLength; length > 0; length--)
        {
            _firstCodes[length] = (uint)space;
            space += (ulong)counts[length] << MaxLength - length;
        }
        if (space != 1UL << MaxLength || counts[(MaxLength + 1)..].ContainsAnyExcept(0) || !FitsTablesOfC(counts)) return false;

        Span<int> next = stackalloc int[MaxLength + 1];
        for (int length = 1, at = 0; length <= MaxLength; length++)
        {
            _firstSymbols[length] = next[length] = at;
            at += counts[length];
        }
        int unused = -1;
        var symbols = _symbols.AsSpan();
        for (int i = 0; i < lengths.Length - 1; i++)
        {
            int length = lengths[i];
            if (length == 0) unused = first + i;
            else symbols[next[length]++] = (ushort)(first + i);
        }
        // The last code is the one for repeats, with a symbol that has no code itself
        int repeat = first > 0 ? 0 : last < 65535 ? 65535 : unused;
        if (repeat < 0) return false;
        int repeatLength = lengths[^1], repeatAt = next[repeatLength];
        if (repeatLength == 0) return false;
        symbols[repeatAt] = (ushort)repeat;
        _repeatIndex = repeatAt;
        _shortestLong = TableBits + 1;
        while (_shortestLong < MaxLength && counts[_shortestLong] == 0) _shortestLong++;
        FillTable(counts, repeatAt - _firstSymbols[repeatLength], repeatLength);
        return true;
    }

    /// <summary>
    /// The tables for longer codes, one for each 12-bit prefix, have to start below 2^15 in C, which gives up otherwise although the file is valid.
    /// Not counted here for codes of more than 24 bits, that have a third level of tables.
    /// </summary>
    private bool FitsTablesOfC(ReadOnlySpan<int> counts)
    {
        if (counts.Slice(2 * TableBits + 1, MaxLength - 2 * TableBits).ContainsAnyExcept(0)) return false;
        int size = 1 << TableBits, length = 2 * TableBits;
        ulong end = 1UL << MaxLength; // of the longer codes
        for (int i = 1; i <= TableBits; i++) end -= (ulong)counts[i] << MaxLength - i;
        for (ulong prefix = 0; prefix < end; prefix += 1 << MaxLength - TableBits)
        {   // The first code is the longest
            while (counts[length] == 0 || prefix >= _firstCodes[length] + ((ulong)counts[length] << MaxLength - length)) length--;
            if (size > short.MaxValue) return false;
            size += 1 << length - TableBits;
        }
        return true;
    }

    private void FillTable(ReadOnlySpan<int> counts, int repeatIndex, int repeatLength)
    {
        const uint Repeat = 1u << 31;
        Span<uint> single = _single;
        single.Clear();
        for (int length = 1; length <= TableBits; length++)
        {
            int at = (int)(_firstCodes[length] >> MaxLength - TableBits), step = 1 << TableBits - length;
            var symbols = _symbols.AsSpan(_firstSymbols[length], counts[length]);
            foreach (ushort symbol in symbols)
            {
                single.Slice(at, step).Fill((uint)length << 16 | symbol);
                at += step;
            }
        }
        if (repeatLength <= TableBits)
        {
            int step = 1 << TableBits - repeatLength;
            var codes = single.Slice((int)(_firstCodes[repeatLength] >> MaxLength - TableBits) + repeatIndex * step, step);
            codes.Fill(codes[0] | Repeat);
        }
        Span<ulong> table = _table;
        for (int i = 0; i < table.Length; i++)
        {
            ulong symbols = 0;
            int length = 0, count = 0;
            for (; count < 3; count++)
            {
                uint code = single[(i << length) & (1 << TableBits) - 1];
                int more = (int)(code >> 16) & 63;
                if (more == 0 || length + more > TableBits) break;
                if ((code & Repeat) != 0)
                {
                    if (count == 0) length = more;
                    break;
                }
                symbols |= (ulong)(code & 0xFFFF) << 16 * count;
                length += more;
            }
            table[i] = symbols | (ulong)length << LengthShift | (ulong)count << CountShift;
        }
    }

    private bool Decode(ReadOnlySpan<byte> data, int bits, Span<byte> to)
    {
        ReadOnlySpan<ulong> table = _table.AsSpan(0, 1 << TableBits);
        int position = 0, at = 0, repeat = -1; // at: bytes
        // As long as four lookups cannot reach the end of either
        while (position < bits - 64 && at < to.Length - 32)
        {
            ulong window = BinaryPrimitives.ReadUInt64BigEndian(data[(position >> 3)..]) << (position & 7);
            for (int i = 0; ; i++)
            {
                ulong entry = table[(int)(window >> 64 - TableBits)];
                int count = (int)(entry >> CountShift), length = (int)(entry >> LengthShift) & 63;
                if (count == 0)
                {
                    if (i > 0) break; // needs more bits than there may be
                    if (length == 0)
                    {
                        ushort symbol = LongCode((uint)(window >> 32), out length, out bool isRepeat);
                        position += length;
                        if (!isRepeat)
                        {
                            BinaryPrimitives.WriteUInt16LittleEndian(to[at..], symbol);
                            at += 2;
                            break;
                        }
                    }
                    else position += length;
                    repeat = (int)(window << length >> 56);
                    break;
                }
                BinaryPrimitives.WriteUInt64LittleEndian(to[at..], entry);
                at += 2 * count;
                position += length;
                if (i == 3) break;
                window <<= length;
            }
            if (repeat < 0) continue;
            position += 8;
            if (!Repeat(to, ref at, repeat)) return false;
            repeat = -1;
        }
        return DecodeEnd(data, position, bits, to, at);
    }

    private bool DecodeEnd(ReadOnlySpan<byte> data, int position, int bits, Span<byte> to, int at)
    {
        while (position < bits && at < to.Length)
        {
            uint window = Peek(data, position);
            uint code = _single[window >> 32 - TableBits];
            int length = (int)(code >> 16) & 63;
            ushort symbol = (ushort)code;
            bool isRepeat = code >> 31 != 0;
            if (length == 0) symbol = LongCode(window, out length, out isRepeat);
            position += length;
            if (isRepeat)
            {
                int count = (int)(Peek(data, position) >> 24);
                position += 8;
                if (!Repeat(to, ref at, count)) return false;
                continue;
            }
            BinaryPrimitives.WriteUInt16LittleEndian(to[at..], symbol);
            at += 2;
        }
        return true;
    }

    private static bool Repeat(Span<byte> to, ref int at, int count)
    {
        if (at == 0 || 2 * count > to.Length - at) return false;
        ushort symbol = BinaryPrimitives.ReadUInt16LittleEndian(to[(at - 2)..]);
        for (int end = at + 2 * count; at < end; at += 2) BinaryPrimitives.WriteUInt16LittleEndian(to[at..], symbol);
        return true;
    }

    /// <summary>The next 32 bits, with zeros behind the end.</summary>
    private static uint Peek(ReadOnlySpan<byte> data, int position)
    {
        ulong v = 0;
        for (int i = 0, at = position >> 3; i < 5; i++, at++) v = v << 8 | ((uint)at < (uint)data.Length ? data[at] : 0u);
        return (uint)(v >> 8 - (position & 7));
    }

    private ushort LongCode(uint window, out int length, out bool isRepeat)
    {
        length = _shortestLong;
        while (window < _firstCodes[length]) length++; // the first code of the longest is 0
        int index = _firstSymbols[length] + (int)(window - _firstCodes[length] >> MaxLength - length);
        isRepeat = index == _repeatIndex;
        return _symbols[index];
    }
}
