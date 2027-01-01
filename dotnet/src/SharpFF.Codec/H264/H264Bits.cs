// Port of libavcodec/get_bits.h and golomb.h as used by the H.264 decoder (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.H264;

/// <summary>
/// GetBitContext equivalent that can be stored in a class. Reads past the end yield zero bits while <see cref="Pos"/>
/// keeps advancing up to 8 bits past the size, so <see cref="Left"/> goes negative exactly as in C.
/// The array must have at least 8 readable bytes after the payload.
/// </summary>
public struct H264Bits
{
    /// <summary>H264_MAX_MMCO_COUNT.</summary>
    internal const int MaxMmco = 32 * 2 + 3;

    public byte[] Buf;
    /// <summary>Absolute bit position in <see cref="Buf"/>.</summary>
    public int Pos;
    /// <summary>Absolute bit position of the end of the data.</summary>
    public int End;
    /// <summary>The position never gets higher than this.</summary>
    private int _limit;

    /// <param name="stops">The reader stops 8 bits after the end, as in C files without UNCHECKED_BITSTREAM_READER (of the H.264 ones all but
    /// h264_cavlc.c, h264_cabac.c and h264_parser.c). Reads there get the last of these bits and what follows them in memory.</param>
    public H264Bits(byte[] buf, int byteOffset, int sizeBits, bool stops = true)
    {
        Buf = buf;
        Pos = byteOffset * 8;
        End = Pos + Math.Max(sizeBits, 0);
        _limit = (buf.Length - 8) * 8;
        if (stops) _limit = Math.Min(_limit, End + 8);
    }

    /// <summary>Continues without the limit of 8 bits after the end.</summary>
    public void RunOn() => _limit = (Buf.Length - 8) * 8;
    /// <summary>Goes back to the limit of 8 bits after the end.</summary>
    public void Stop() => _limit = Math.Min((Buf.Length - 8) * 8, End + 8);

    public readonly int Left { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => End - Pos; }

    /// <summary>The next 32 bits (at least 25 of them valid, as UPDATE_CACHE in C).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly uint Cache() =>
        BinaryPrimitives.ReadUInt32BigEndian(Buf.AsSpan(Pos >> 3, 4)) << (Pos & 7);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly uint Peek32() =>
        (uint)(BinaryPrimitives.ReadUInt64BigEndian(Buf.AsSpan(Pos >> 3, 8)) << (Pos & 7) >> 32);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int Peek(int n) => (int)(Cache() >> (32 - n));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Skip(int n) => Pos = Math.Min(Pos + n, _limit);

    /// <summary>get_bits, 1..25 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Get(int n)
    {
        int v = (int)(Cache() >> (32 - n));
        Skip(n);
        return v;
    }

    /// <summary>get_bits_long, 0..32 bits.</summary>
    public uint GetLong(int n)
    {
        if (n == 0) return 0;
        uint v = Peek32() >> (32 - n);
        Skip(n);
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Get1()
    {
        int v = (Buf[Pos >> 3] >> (7 - (Pos & 7))) & 1;
        if (Pos < _limit) Pos++;
        return v;
    }

    /// <summary>get_ue_golomb: 0..8190, or a negative value for longer codes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Ue()
    {
        uint buf = Cache();
        if (buf >= 1u << 27)
        {
            int z = BitOperations.LeadingZeroCount(buf);
            Skip(2 * z + 1);
            return (int)(buf >> (31 - 2 * z)) - 1;
        }
        return UeSlow(buf);
    }

    private int UeSlow(uint buf)
    {
        int log = 2 * BitOperations.Log2(buf | 1) - 31;
        Skip(32 - log);
        return log < 7 ? -1 : (int)(buf >> log) - 1;
    }

    /// <summary>get_ue_golomb_long.</summary>
    public uint UeLong()
    {
        uint buf = Peek32();
        int log = 31 - BitOperations.Log2(buf | 1);
        Skip(log);
        return GetLong(log + 1) - 1;
    }

    private static ReadOnlySpan<byte> Ue31Len => [19, 17, 15, 15, 13, 13, 13, 13, 11, 11, 11, 11, 11, 11, 11, 11];

    /// <summary>get_ue_golomb_31: 0..30 exact, anything else reads as 31 or 32.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Ue31()
    {
        uint buf = Cache() >> 23;
        if (buf >= 16)
        {
            int z = BitOperations.LeadingZeroCount(buf) - 23;
            Skip(2 * z + 1);
            return (int)(buf >> (8 - 2 * z)) - 1;
        }
        Skip(Ue31Len[(int)buf]);
        return buf == 8 ? 31 : 32;
    }

    /// <summary>get_se_golomb.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Se()
    {
        uint buf = Cache();
        if (buf >= 1u << 27)
        {
            int z = BitOperations.LeadingZeroCount(buf);
            Skip(2 * z + 1);
            int v = (int)(buf >> (31 - 2 * z));
            int sign = -(v & 1);
            return ((v >> 1) ^ sign) - sign;
        }
        return SeSlow(buf);
    }

    /// <summary>Two times get_se_golomb, added to the halves of the motion vector mv.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int AddSe2(int mv)
    {
        ulong w = BinaryPrimitives.ReadUInt64BigEndian(Buf.AsSpan(Pos >> 3, 8)) << (Pos & 7);
        int n = 2 * BitOperations.LeadingZeroCount(w) + 1, x, y;
        if (n <= 17)
        {
            int v = (int)(w >> (64 - n));
            w <<= n;
            int m = 2 * BitOperations.LeadingZeroCount(w) + 1;
            if (m <= 17)
            {
                int u = (int)(w >> (64 - m));
                Skip(n + m);
                x = (v >> 1 ^ -(v & 1)) + (v & 1);
                y = (u >> 1 ^ -(u & 1)) + (u & 1);
                return (ushort)(mv + x) | (mv >> 16) + y << 16;
            }
        }
        x = Se();
        y = Se();
        return (ushort)(mv + x) | (mv >> 16) + y << 16;
    }

    private int SeSlow(uint buf)
    {
        int log = BitOperations.Log2(buf | 1);
        Skip(31 - log);
        buf = Cache() >> log;
        Skip(32 - log);
        int sign = -(int)(buf & 1);
        return ((int)(buf >> 1) ^ sign) - sign;
    }

    /// <summary>get_se_golomb_long.</summary>
    public int SeLong()
    {
        uint buf = UeLong();
        int sign = (int)(buf & 1) - 1;
        return ((int)(buf >> 1) ^ sign) + 1;
    }

    /// <summary>get_te_golomb.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Te(int range) => range == 2 ? Get1() ^ 1 : Ue();

    /// <summary>get_te0_golomb.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Te0(int range) => range == 1 ? 0 : range == 2 ? Get1() ^ 1 : Ue();
}
