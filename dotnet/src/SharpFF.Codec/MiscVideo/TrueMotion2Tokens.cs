// Port of the streams of libavcodec/truemotion2.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Games;

namespace SharpFF.Codec.MiscVideo;

/// <summary>
/// The values of one of the seven streams in a packet of TrueMotion 2. Those with differences have a table for them, which is applied here.
/// Without data the stream has the same values as in the last packet.
/// </summary>
/// <param name="hasDeltas">Whether the values are numbers of differences.</param>
internal sealed class TrueMotion2Tokens(bool hasDeltas)
{
    private const int MaxDeltas = 64, MaxTokens = 0xFFFFFF, MaxCodeBits = 25, MaxNodes = 0x10000;
    private const int Escape = int.MinValue;

    private readonly int[] _deltas = new int[MaxDeltas];
    private readonly PrefixTable _codes = new();
    private int[] _values = [];
    /// <summary>What to use if there are not enough values.</summary>
    private readonly int[] _last = new int[16];
    private int _next;

    /// <summary>For the tree with the codes.</summary>
    private int _literalBits, _maxBits, _leaves, _maxLeaves, _firstValue;
    private bool _firstIsValid;

    /// <summary>The number of values.</summary>
    public int Count { get; private set; }
    /// <summary>More values were necessary than there are.</summary>
    public bool IsExhausted { get; private set; }

    public void Restart() => (_next, IsExhausted) = (0, false);

    /// <summary>GET_TOK: the next values; 0 for those that do not exist.</summary>
    /// <param name="count">At most 16.</param>
    public ReadOnlySpan<int> Take(int count)
    {
        int at = _next, left = Count - at;
        if (left < count)
        {
            _last.AsSpan().Clear();
            _values.AsSpan(at, left).CopyTo(_last);
            IsExhausted = true;
            _next = Count;
            return _last.AsSpan(0, count);
        }
        _next = at + count;
        return _values.AsSpan(at, count);
    }

    /// <summary>tm2_read_stream: returns the size of the stream, or -1 if it is damaged. Then all values are the first one of the table.</summary>
    /// <param name="data">The rest of the packet with the bytes of each 32-bit number in reverse order, and some bytes more.</param>
    /// <param name="size">The size without them.</param>
    public int Read(ReadOnlySpan<byte> data, int size)
    {
        int read = ReadStream(data, size);
        if (read < 0) _values.AsSpan(0, Count).Fill(hasDeltas ? _deltas[0] : 0);
        return read;
    }

    private int ReadStream(ReadOnlySpan<byte> data, int size)
    {
        if (size < 4) return -1;
        int position = 0, length = ReadNumber(data, size, ref position);
        if (length == 0) return 4;
        if (length < 0 || length >= int.MaxValue / 4 - 1 || length * 4 + 4 > size) return -1;
        int end = length * 4 + 4, count = ReadNumber(data, size, ref position);
        if ((count & 1) != 0)
        {
            length = ReadNumber(data, size, ref position);
            if (length == Escape) length = ReadNumber(data, size, ref position);
            if (length > 0)
            {
                if (end <= position) return -1;
                var bits = new CheckedBitReader(data[position..], end - position);
                if (!ReadDeltas(ref bits)) return -1;
                position = SkipWords(position, bits.Position, size);
            }
        }
        // two unknown numbers, or three if the first one is an escape
        length = ReadNumber(data, size, ref position);
        position = Math.Min(position + (length == Escape ? 8 : 4), size);

        if (end <= position) return -1;
        var tree = new CheckedBitReader(data[position..], end - position);
        if (!ReadCodes(ref tree)) return -1;
        position = SkipWords(position, tree.Position, size);

        count >>= 1;
        if (count is < 0 or > MaxTokens) return -1;
        if (_values.Length < count) Array.Resize(ref _values, count);
        Count = count;
        length = ReadNumber(data, size, ref position);
        if (length < 0) return -1;
        if (length == 0)
        {
            if (count > 0 && !_firstIsValid) return -1;
            _values.AsSpan(0, count).Fill(_firstValue);
            return end;
        }
        return end > position && ReadValues(data[position..], end - position, _values.AsSpan(0, count)) ? end : -1;
    }

    /// <summary>bytestream2_get_be32.</summary>
    private static int ReadNumber(ReadOnlySpan<byte> data, int size, ref int position)
    {
        if (size - position < 4)
        {
            position = size;
            return 0;
        }
        position += 4;
        return BinaryPrimitives.ReadInt32BigEndian(data[(position - 4)..]);
    }

    private static int SkipWords(int position, int bits, int size) => Math.Min(position + (bits + 31 >> 5 << 2), size);

    /// <summary>tm2_read_deltas.</summary>
    private bool ReadDeltas(ref CheckedBitReader r)
    {
        int count = (int)r.Read(9), bits = (int)r.Read(5);
        if (count is < 1 or > MaxDeltas || bits < 1) return false;
        for (int i = 0; i < MaxDeltas; i++) _deltas[i] = i < count ? (int)(r.Read(bits) << 32 - bits) >> 32 - bits : 0;
        return true;
    }

    /// <summary>tm2_build_huff_table.</summary>
    private bool ReadCodes(ref CheckedBitReader r)
    {
        _literalBits = (int)r.Read(5);
        _maxBits = (int)r.Read(5);
        r.Skip(5); // the shortest code
        int nodes = (int)r.Read(17);
        if (_literalBits < 1 || _maxBits > MaxCodeBits || nodes is <= 0 or > MaxNodes) return false;
        _maxBits = Math.Max(_maxBits, 1);
        (_leaves, _maxLeaves) = (0, nodes + 1 >> 1);
        _codes.Clear();
        return ReadTree(ref r, 0, 0) == _maxBits && _leaves == _maxLeaves;
    }

    /// <summary>tm2_read_tree: the length of the longest code, or -1.</summary>
    private int ReadTree(ref CheckedBitReader r, uint code, int length)
    {
        if (length > _maxBits) return -1;
        if (r.ReadBit())
        {
            int first = ReadTree(ref r, code << 1, length + 1);
            if (first < 0) return -1;
            int second = ReadTree(ref r, code << 1 | 1, length + 1);
            return second < 0 ? -1 : Math.Max(first, second);
        }
        if (_leaves >= _maxLeaves) return -1;
        length = Math.Max(length, 1);
        int value = (int)r.Read(_literalBits);
        bool isValid = !hasDeltas || value < MaxDeltas;
        if (hasDeltas && isValid) value = _deltas[value];
        _codes.Add(code, length, value, isValid);
        if (_leaves++ == 0) (_firstValue, _firstIsValid) = (value, isValid);
        return length;
    }

    /// <summary>False if there are less values than there should be, or if one of them is wrong.</summary>
    private bool ReadValues(ReadOnlySpan<byte> data, int size, Span<int> values)
    {
        var codes = _codes;
        long position = 0, end = 8L * size;
        int i = 0;
        // From 57 bits there are always two codes.
        for (; i <= values.Length - 2 && position >> 3 <= data.Length - 8; i += 2)
        {
            ulong bits = BinaryPrimitives.ReadUInt64BigEndian(data.Slice((int)(position >> 3), 8)) << (int)(position & 7);
            long first = codes.Read(bits);
            int length = PrefixTable.Length(first);
            long second = codes.Read(bits << length);
            if (!PrefixTable.IsValid(first | second) || position + length >= end) return false;
            position += length + PrefixTable.Length(second);
            values[i] = (int)first;
            values[i + 1] = (int)second;
        }
        var r = new CheckedBitReader(data, size);
        r.Skip((int)position);
        for (; i < values.Length; i++)
        {
            if (r.BitsLeft <= 0) return false;
            long entry = codes.Read(r.Window());
            if (!PrefixTable.IsValid(entry)) return false;
            r.Skip(PrefixTable.Length(entry));
            values[i] = (int)entry;
        }
        return true;
    }
}
