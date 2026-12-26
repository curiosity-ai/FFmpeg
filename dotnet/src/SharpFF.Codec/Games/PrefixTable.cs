// Replacement for the VLC tables of libavcodec/vlc.c for codes that are different in each packet (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Games;

/// <summary>
/// Prefix codes from the highest bit with a value for each. A table has the short codes, a tree the others. Both are used again for the next set of codes.
/// </summary>
internal sealed class PrefixTable
{
    /// <summary>The codes up to this length are in the table.</summary>
    private const int TableBits = 10;
    /// <summary>In the length of an entry: it is not valid.</summary>
    private const int InvalidFlag = 0x100;

    /// <summary>An entry has a value in its lower half and the length of the code in the upper one. If this is 0, the lower half is the number of a node.</summary>
    private readonly long[] _table = new long[1 << TableBits];
    /// <summary>Two entries for each node. The first node is that of codes which do not exist.</summary>
    private long[] _nodes = new long[64];
    private int _nodeCount;

    public void Clear()
    {
        _nodes[0] = _nodes[1] = Entry(0, TableBits + 1, false);
        _nodeCount = 1;
        _table.AsSpan().Clear();
    }

    private static long Entry(int value, int length, bool isValid) => (long)(isValid ? length : length | InvalidFlag) << 32 | (uint)value;

    /// <summary>Adds a code with 1 to 32 bits.</summary>
    /// <param name="code">Its bits.</param>
    /// <param name="length">Their number.</param>
    /// <param name="value">What <see cref="Read"/> returns for it.</param>
    /// <param name="isValid">Whether <see cref="IsValid"/> is true.</param>
    public void Add(uint code, int length, int value, bool isValid = true)
    {
        long entry = Entry(value, length, isValid);
        if (length <= TableBits)
        {
            _table.AsSpan((int)(code << TableBits - length), 1 << TableBits - length).Fill(entry);
            return;
        }
        int first = (int)(code >> length - TableBits), node = (int)_table[first];
        if (node == 0) _table[first] = node = AddNode();
        for (int i = length - TableBits - 1; i > 0; i--)
        {
            int at = 2 * node + (int)(code >> i & 1);
            node = (int)_nodes[at];
            if (node == 0)
            {
                node = AddNode();
                _nodes[at] = node;
            }
        }
        _nodes[2 * node + (int)(code & 1)] = entry;
    }

    private int AddNode()
    {
        if (2 * _nodeCount == _nodes.Length) Array.Resize(ref _nodes, 2 * _nodes.Length);
        _nodes[2 * _nodeCount] = _nodes[2 * _nodeCount + 1] = 0;
        return _nodeCount++;
    }

    /// <summary>The entry for the code at the top of the bits. The value is its lower half.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long Read(ulong bits)
    {
        long entry = _table[(int)(bits >> 64 - TableBits)];
        return entry >> 32 != 0 ? entry : ReadLong(entry, bits << TableBits);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private long ReadLong(long entry, ulong bits)
    {
        for (; entry >> 32 == 0; bits <<= 1) entry = _nodes[2 * (int)entry + (int)(bits >> 63)];
        return entry;
    }

    /// <summary>How many bits an entry has.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Length(long entry) => (int)(entry >> 32) & 0xFF;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsValid(long entry) => (entry & (long)InvalidFlag << 32) == 0;
}
