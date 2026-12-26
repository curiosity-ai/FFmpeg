// Port of the parts of libavcodec/get_bits.h and libavcodec/golomb.h that Dirac uses (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Dirac;

/// <summary>
/// get_bits.h with the checked reader: the position stops one byte behind the end, and reads near the end see the bytes that follow.
/// The data must go on for at least 16 bytes after its end (padding or the next unit), which makes damaged streams decode as in C.
/// </summary>
internal ref struct DiracBitReader
{
    public readonly ReadOnlySpan<byte> Data;
    /// <summary>size_in_bits.</summary>
    public readonly int Size;
    /// <summary>get_bits_count.</summary>
    public int Position;

    public DiracBitReader(ReadOnlySpan<byte> data, int sizeBits)
    {
        Data = data;
        Size = Math.Max(sizeBits, 0);
    }

    public readonly int BitsLeft => Size - Position;

    /// <summary>At least the upper 25 bits are valid.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly uint Peek() => BinaryPrimitives.ReadUInt32BigEndian(Data[(Position >> 3)..]) << (Position & 7);

    /// <summary>skip_bits_long: also backwards.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Skip(long n) => Position = (int)Math.Clamp(Position + n, 0, Size + 8L);

    /// <summary>get_bits for n in 1..25.</summary>
    public int Read(int n)
    {
        uint v = Peek() >> (32 - n);
        Skip(n);
        return (int)v;
    }

    public bool ReadBit() => Read(1) != 0;

    /// <summary>get_bits_long.</summary>
    public uint ReadLong(int n)
    {
        if (n <= 25) return n == 0 ? 0 : (uint)Read(n);
        uint high = (uint)Read(16);
        return high << (n - 16) | (uint)Read(n - 16);
    }

    public void Align() => Skip(-Position & 7);

    /// <summary>get_interleaved_ue_golomb: "0 bit" for every further bit of the value + 1, then a 1.</summary>
    public uint ReadUe()
    {
        uint window = Peek(), value = 1;
        if ((window & 0xAA800000) != 0)
        {
            int zeros = BitOperations.LeadingZeroCount(window & 0xAA800000);
            Skip(zeros + 1);
            return DataBits(value, window, zeros >> 1) - 1;
        }
        do
        {
            int zeros = BitOperations.LeadingZeroCount(window & 0xAA000000);
            if (zeros < 8)
            {
                Skip(zeros + 1);
                return DataBits(value, window, zeros >> 1) - 1;
            }
            Skip(8);
            value = DataBits(value, window, 4);
            window = Peek();
        } while (value < 0x8000000 && Position < Size + 8);
        return value - 1;
    }

    private static uint DataBits(uint value, uint window, int count)
    {
        for (window <<= 1; count > 0; count--, window <<= 2) value = value << 1 | window >> 31;
        return value;
    }

    /// <summary>dirac_get_se_golomb.</summary>
    public int ReadSe()
    {
        int v = (int)ReadUe();
        return v != 0 && ReadBit() ? -v : v;
    }
}
