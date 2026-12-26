// Port of libavcodec/get_bits.h, golomb.h and unary.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.CPort;

/// <summary>
/// GetBitContext of the checked bit reader: the position never moves past the end by more than 8 bits. The buffer needs
/// <see cref="Util.FFConst.InputPadding"/> readable bytes after the data. A class, so that decoder contexts can hold and share it.
/// </summary>
internal sealed class BitCtx
{
    private static readonly byte[] s_empty = new byte[80];
    public byte[] Buf = s_empty;
    /// <summary>Position relative to <see cref="Start"/>.</summary>
    public int Index, SizeInBits;
    private int _limit;
    /// <summary>First byte of the data in Buf.</summary>
    public int Start;
    public HPtr<byte> Buffer => new(Buf, Start);

    public void Init(HPtr<byte> p, int sizeBits)
    {
        if (sizeBits < 0 || p.IsNull) (p, sizeBits) = (new(s_empty, 0), 0);
        (Buf, Start, Index, SizeInBits, _limit) = (p.A!, p.O, 0, sizeBits, sizeBits + 8);
    }

    public void CopyFrom(BitCtx o) => (Buf, Start, Index, SizeInBits, _limit) = (o.Buf, o.Start, o.Index, o.SizeInBits, o._limit);
    public BitCtx Clone()
    {
        var c = new BitCtx();
        c.CopyFrom(this);
        return c;
    }
    public void Reset() => Init(default, 0);

    /// <summary>At least 25 valid bits, left aligned.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Cache(int index) => BinaryPrimitives.ReadUInt32BigEndian(new ReadOnlySpan<byte>(Buf, Start + (index >> 3), 4)) << (index & 7);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong Cache64(int index) => BinaryPrimitives.ReadUInt64BigEndian(new ReadOnlySpan<byte>(Buf, Start + (index >> 3), 8)) << (index & 7);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Advance(int index) => Index = Math.Min(index, _limit);
    public void Move(int n) => Index += Math.Clamp(n, -Index, _limit - Index);
}

/// <summary>The C functions and macros that ported code calls by name.</summary>
internal static partial class Lib
{
    /// <summary>init_get_bits8.</summary>
    public static int InitGetBits8(BitCtx gb, HPtr<byte> p, int bytes)
    {
        if (bytes < 0 || bytes > int.MaxValue / 8 - 8) { gb.Reset(); return ErrInvalidData; }
        gb.Init(p, bytes * 8);
        return 0;
    }
    public static int InitGetBits(BitCtx gb, HPtr<byte> p, int bits) { gb.Init(p, bits); return bits < 0 ? ErrInvalidData : 0; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int GetBitsCount(BitCtx gb) => gb.Index;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int GetBitsLeft(BitCtx gb) => gb.SizeInBits - gb.Index;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetBits1(BitCtx gb)
    {
        int i = gb.Index, r = gb.Buf[gb.Start + (i >> 3)] >> (7 - (i & 7)) & 1;
        gb.Advance(i + 1);
        return r;
    }
    /// <summary>get_bits, n in 0..25.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint GetBits(BitCtx gb, int n)
    {
        int i = gb.Index;
        uint r = gb.Cache(i) >> 1 >> (31 - n);
        gb.Advance(i + n);
        return r;
    }
    public static int GetBitsz(BitCtx gb, int n) => (int)GetBits(gb, n);
    public static uint GetBitsLong(BitCtx gb, int n)
    {
        int i = gb.Index;
        uint r = (uint)(gb.Cache64(i) >> 1 >> (63 - n));
        gb.Advance(i + n);
        return r;
    }
    public static ulong GetBits64(BitCtx gb, int n) => n <= 32 ? GetBitsLong(gb, n) : (ulong)GetBitsLong(gb, n - 32) << 32 | GetBitsLong(gb, 32);
    public static int GetSbits(BitCtx gb, int n)
    {
        int i = gb.Index, r = (int)gb.Cache(i) >> (32 - n);
        gb.Advance(i + n);
        return r;
    }
    public static int GetSbitsLong(BitCtx gb, int n) => n == 0 ? 0 : (int)(GetBitsLong(gb, n) << (32 - n)) >> (32 - n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint ShowBits(BitCtx gb, int n) => gb.Cache(gb.Index) >> 1 >> (31 - n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint ShowBits1(BitCtx gb) => ShowBits(gb, 1);
    public static uint ShowBitsLong(BitCtx gb, int n) => (uint)(gb.Cache64(gb.Index) >> 1 >> (63 - n));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void SkipBits(BitCtx gb, int n) => gb.Advance(gb.Index + n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void SkipBits1(BitCtx gb) => gb.Advance(gb.Index + 1);
    public static void SkipBitsLong(BitCtx gb, int n) => gb.Move(n);
    /// <summary>Returns the byte position.</summary>
    public static HPtr<byte> AlignGetBits(BitCtx gb)
    {
        int n = -gb.Index & 7;
        if (n != 0) SkipBits(gb, n);
        return new(gb.Buf, gb.Start + (gb.Index >> 3));
    }

    /// <summary>get_vlc2; the table knows its own number of bits and levels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetVlc2(BitCtx gb, Vlc vlc, int unusedBits = 0, int unusedDepth = 0)
    {
        int i = gb.Index, bits = vlc.Bits;
        ReadOnlySpan<int> t = vlc.Table;
        int e = t[(int)(gb.Cache(i) >> (32 - bits))], len = (sbyte)e;
        while (len < 0)
        {
            i += bits;
            bits = -len;
            e = t[(e >> 8) + (int)(gb.Cache(i) >> (32 - bits))];
            len = (sbyte)e;
        }
        gb.Advance(i + len);
        return e >> 8;
    }

    /// <summary>get_unary: number of bits before the stop bit, at most len.</summary>
    public static int GetUnary(BitCtx gb, int stop, int len)
    {
        int i;
        for (i = 0; i < len && GetBits1(gb) != stop; i++) { }
        return i;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Decode012(BitCtx gb) => GetBits1(gb) == 0 ? 0 : GetBits1(gb) + 1;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Decode210(BitCtx gb) => GetBits1(gb) != 0 ? 0 : 2 - GetBits1(gb);

    // golomb.h

    /// <summary>get_ue_golomb: negative for codes longer than 25 bits.</summary>
    public static int GetUeGolomb(BitCtx gb)
    {
        int i = gb.Index;
        uint c = gb.Cache(i);
        int z = BitOperations.LeadingZeroCount(c);
        if (z > 12) { gb.Advance(i + 2 * Math.Min(z, 31) + 1); return ErrInvalidData; }
        gb.Advance(i + 2 * z + 1);
        return (int)(c >> (31 - 2 * z)) - 1;
    }
    public static int GetUeGolomb31(BitCtx gb) => GetUeGolomb(gb);
    public static uint GetUeGolombLong(BitCtx gb)
    {
        uint b = ShowBitsLong(gb, 32);
        int z = BitOperations.LeadingZeroCount(b);
        SkipBitsLong(gb, z);
        return z >= 32 ? uint.MaxValue : GetBitsLong(gb, z + 1) - 1;
    }
    public static int GetSeGolomb(BitCtx gb)
    {
        int i = gb.Index;
        uint c = gb.Cache(i);
        int z = BitOperations.LeadingZeroCount(c);
        if (z > 12) { gb.Advance(i + 2 * Math.Min(z, 31) + 1); return ErrInvalidData; }
        gb.Advance(i + 2 * z + 1);
        uint u = c >> (31 - 2 * z);
        return (u & 1) != 0 ? -(int)(u >> 1) : (int)(u >> 1);
    }
    public static int GetSeGolombLong(BitCtx gb)
    {
        uint u = GetUeGolombLong(gb);
        int s = (int)(u & 1) - 1;
        return ((int)(u >> 1) ^ s) + 1;
    }
    /// <summary>get_interleaved_ue_golomb.</summary>
    public static uint GetInterleavedUeGolomb(BitCtx gb)
    {
        uint r = 1;
        int i = gb.Index, end = gb.SizeInBits + 8;
        do
        {
            // four pairs at a time, because C only tests for the end of the data after each byte
            uint c = gb.Cache(i);
            for (int n = 0; n < 4; n++, c <<= 2)
            {
                if ((int)c < 0) { gb.Advance(i + 2 * n + 1); return r - 1; }
                r = r << 1 | c >> 30 & 1;
            }
            i = Math.Min(i + 8, end);
        } while (r < 0x8000000 && i < end);
        gb.Advance(i);
        return r - 1;
    }

    public static int GetInterleavedSeGolomb(BitCtx gb)
    {
        int i = gb.Index;
        uint c = gb.Cache(i);
        if ((c & 0xAA800000) != 0)
        {
            uint u = GetInterleavedUeGolomb(gb) + 1;
            int sign = -(int)(u & 1);
            return (int)((u >> 1) ^ (uint)sign) - sign;
        }
        i = Math.Min(i + 8, gb.SizeInBits + 8);
        c |= 1 | gb.Cache(i) >> 8;
        if ((c & 0xAAAAAAAA) == 0) return int.MinValue; // INVALID_VLC; nothing is consumed
        int log = 31;
        for (; (c & 0x80000000) == 0; log--) c = (c << 2) - ((c << log) >> (log - 1)) + (c >> 30);
        gb.Advance(i + 63 - 2 * log - 8);
        return (int)((((c << log) >> log) - 1 ^ (uint)-(int)(c & 1)) + 1) >> 1;
    }
}
