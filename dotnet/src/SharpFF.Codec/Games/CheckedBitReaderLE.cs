// Port of the checked bit reader of libavcodec/get_bits.h with BITSTREAM_READER_LE (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Games;

/// <summary>As <see cref="CheckedBitReader"/>, but with bits from the lowest one.</summary>
/// <param name="data">The bytes and some that follow them.</param>
/// <param name="size">The number of bytes that belong to the reader.</param>
internal ref struct CheckedBitReaderLE(ReadOnlySpan<byte> data, int size)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private readonly int _limit = 8 * size + 8;
    private int _position;

    public readonly int Position => _position;
    public readonly int BitsLeft => _limit - 8 - _position;

    /// <summary>At least the next 57 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ulong Window()
    {
        int p = _position >> 3;
        return (_data.Length - p >= 8 ? BinaryPrimitives.ReadUInt64LittleEndian(_data.Slice(p, 8)) : Last(_data, p)) >> (_position & 7);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong Last(ReadOnlySpan<byte> data, int p)
    {
        ulong v = 0;
        for (int i = 7; i >= 0; i--) v = v << 8 | (uint)(p + i < data.Length ? data[p + i] : 0);
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Skip(int n) => _position = Math.Min(_position + n, _limit);

    /// <summary>get_bits: 0 to 32 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Read(int n)
    {
        uint v = (uint)(Window() & (1UL << n) - 1);
        Skip(n);
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadBit() => Read(1) != 0;

    /// <summary>get_vlc2, with a table created for little-endian codes of at most 57 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadVlc(Vlc vlc)
    {
        ulong w = Window();
        ReadOnlySpan<int> t = vlc.Table;
        int e = t[(int)w & (1 << vlc.Bits) - 1], length = (sbyte)e, used = 0;
        if (length < 0)
        {
            used = vlc.Bits;
            e = t[(e >> 8) + ((int)(w >> used) & (1 << -length) - 1)];
            length = (sbyte)e;
        }
        Skip(used + length);
        return e >> 8;
    }
}
