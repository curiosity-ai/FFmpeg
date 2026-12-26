// Port of the checked bit reader of libavcodec/get_bits.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Games;

/// <summary>
/// Bits from the highest one, for parts of a packet. Unlike <see cref="BitReader"/> it behaves like C behind the end: it stays 8 bits
/// after it, and what it reads there are the bytes that follow in the packet. That only matters for damaged data.
/// </summary>
/// <param name="data">The bytes and some that follow them.</param>
/// <param name="size">The number of bytes that belong to the reader.</param>
internal ref struct CheckedBitReader(ReadOnlySpan<byte> data, int size)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private readonly int _limit = 8 * size + 8;
    private int _position;

    public readonly int Position => _position;
    public readonly int BitsLeft => _limit - 8 - _position;

    /// <summary>The next bits from the top; at least 57.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ulong Window()
    {
        int p = _position >> 3;
        return (_data.Length - p >= 8 ? BinaryPrimitives.ReadUInt64BigEndian(_data.Slice(p, 8)) : Last(_data, p)) << (_position & 7);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong Last(ReadOnlySpan<byte> data, int p)
    {
        ulong v = 0;
        for (int i = 0; i < 8; i++) v = v << 8 | (uint)(p + i < data.Length ? data[p + i] : 0);
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Skip(int n) => _position = Math.Min(_position + n, _limit);

    /// <summary>get_bits: 0 to 32 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Read(int n)
    {
        uint v = (uint)(Window() >> 1 >> 63 - n);
        Skip(n);
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadBit() => Read(1) != 0;
}
