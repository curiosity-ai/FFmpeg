// Port of libavcodec/dirac_arith.{c,h} (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Dirac;

/// <summary>The adaptive binary arithmetic decoder.</summary>
internal struct DiracArith
{
    // enum dirac_arith_contexts. The first four: +1 without coefficients next to it, +2 with one in the parent band.
    public const int Zpzn1 = 0, Zp2 = 4, Zp5 = 7, CoeffData = 14, SignZero = 16, ZeroBlock = 18, DeltaQuant = 19, DeltaQuantData = 20;
    private const int ContextCount = 22;

    /// <summary>16 bit probabilities of a zero. More than the 22 of C, so that a masked index needs no bounds check.</summary>
    [InlineArray(32)]
    internal struct ContextArray { private ushort _first; }

    public ContextArray Contexts;
    public byte[] Data;
    public int Position, End;
    /// <summary>
    /// From the top: a 0, the 16 bits that are compared, the next bits of the data, a 1 that marks their end, zeros. There are at least 15 of
    /// the next bits, so the lower half is never 0.
    /// </summary>
    public ulong Low;
    public int Range;
    private int _start;
    private bool _overflow;

    /// <summary>ff_dirac_next_ctx: the context for the next follow bit of a number.</summary>
    public static ReadOnlySpan<byte> Next => [4, 4, 9, 9, 5, 6, 7, 8, 8, 10, 11, 12, 13, 13, 0, 0, 0, 0, 0, 19, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>ff_dirac_prob_branchless: the change of a probability p after a 0 and after a 1 at [p / 256 * 2 + bit].</summary>
    private static ReadOnlySpan<short> Adaption =>
    [
        255, 0, 376, -2, 471, -5, 553, -8, 625, -11, 690, -15, 750, -20, 805, -24, 857, -29, 906, -35, 952, -41, 995, -47, 1037, -53, 1077, -60, 1114, -67, 1151, -74,
        1186, -82, 1219, -89, 1251, -97, 1282, -106, 1312, -114, 1341, -123, 1369, -132, 1396, -141, 1422, -150, 1447, -160, 1471, -170, 1495, -180, 1518, -190, 1540, -201, 1561, -211, 1582, -222,
        1602, -233, 1622, -244, 1640, -256, 1659, -267, 1676, -279, 1694, -291, 1710, -303, 1727, -315, 1742, -327, 1757, -340, 1772, -353, 1786, -366, 1800, -379, 1814, -392, 1827, -405, 1839, -419,
        1851, -433, 1863, -447, 1874, -461, 1885, -475, 1896, -489, 1906, -504, 1916, -518, 1925, -533, 1934, -548, 1943, -563, 1952, -578, 1960, -593, 1968, -609, 1975, -624, 1982, -640, 1989, -656,
        1996, -672, 2002, -688, 2008, -705, 2013, -721, 2019, -738, 2024, -754, 2029, -771, 2033, -788, 2038, -805, 2042, -822, 2045, -840, 2049, -857, 2052, -875, 2055, -892, 2058, -910, 2060, -928,
        2063, -946, 2065, -964, 2066, -983, 2068, -1001, 2069, -1020, 2070, -1038, 2071, -1057, 2072, -1076, 2072, -1095, 2072, -1114, 2072, -1133, 2072, -1153, 2072, -1172, 2071, -1192, 2070, -1211, 2069, -1231,
        2068, -1251, 2066, -1271, 2065, -1291, 2063, -1311, 2061, -1332, 2058, -1352, 2056, -1373, 2053, -1393, 2050, -1414, 2047, -1435, 2044, -1456, 2040, -1477, 2037, -1498, 2033, -1520, 2029, -1541, 2025, -1562,
        2021, -1584, 2016, -1606, 2011, -1628, 2006, -1649, 2001, -1671, 1996, -1694, 1991, -1716, 1985, -1738, 1980, -1760, 1974, -1783, 1968, -1806, 1961, -1828, 1955, -1851, 1949, -1874, 1942, -1897, 1935, -1920,
        1920, -1935, 1897, -1942, 1874, -1949, 1851, -1955, 1828, -1961, 1806, -1968, 1783, -1974, 1760, -1980, 1738, -1985, 1716, -1991, 1694, -1996, 1671, -2001, 1649, -2006, 1628, -2011, 1606, -2016, 1584, -2021,
        1562, -2025, 1541, -2029, 1520, -2033, 1498, -2037, 1477, -2040, 1456, -2044, 1435, -2047, 1414, -2050, 1393, -2053, 1373, -2056, 1352, -2058, 1332, -2061, 1311, -2063, 1291, -2065, 1271, -2066, 1251, -2068,
        1231, -2069, 1211, -2070, 1192, -2071, 1172, -2072, 1153, -2072, 1133, -2072, 1114, -2072, 1095, -2072, 1076, -2072, 1057, -2071, 1038, -2070, 1020, -2069, 1001, -2068, 983, -2066, 964, -2065, 946, -2063,
        928, -2060, 910, -2058, 892, -2055, 875, -2052, 857, -2049, 840, -2045, 822, -2042, 805, -2038, 788, -2033, 771, -2029, 754, -2024, 738, -2019, 721, -2013, 705, -2008, 688, -2002, 672, -1996,
        656, -1989, 640, -1982, 624, -1975, 609, -1968, 593, -1960, 578, -1952, 563, -1943, 548, -1934, 533, -1925, 518, -1916, 504, -1906, 489, -1896, 475, -1885, 461, -1874, 447, -1863, 433, -1851,
        419, -1839, 405, -1827, 392, -1814, 379, -1800, 366, -1786, 353, -1772, 340, -1757, 327, -1742, 315, -1727, 303, -1710, 291, -1694, 279, -1676, 267, -1659, 256, -1640, 244, -1622, 233, -1602,
        222, -1582, 211, -1561, 201, -1540, 190, -1518, 180, -1495, 170, -1471, 160, -1447, 150, -1422, 141, -1396, 132, -1369, 123, -1341, 114, -1312, 106, -1282, 97, -1251, 89, -1219, 82, -1186,
        74, -1151, 67, -1114, 60, -1077, 53, -1037, 47, -995, 41, -952, 35, -906, 29, -857, 24, -805, 20, -750, 15, -690, 11, -625, 8, -553, 5, -471, 2, -376, 0, -255,
    ];

    /// <summary>ff_dirac_init_arith_decoder: takes the next <paramref name="length"/> bytes of the reader, which is at <paramref name="start"/> of the array.</summary>
    public void Init(byte[] data, int start, ref DiracBitReader reader, int length)
    {
        reader.Align();
        length = Math.Min(length, reader.BitsLeft / 8);
        Data = data;
        Position = start + reader.Position / 8;
        End = Position + length;
        reader.Skip(length * 8L);
        _start = Position;
        (Range, _overflow) = (0xFFFF, false);
        Low = (ulong)Next32(Data.AsSpan(0, End), Position) << 31 | 1L << 30;
        Position += 4;
        ((Span<ushort>)Contexts)[..ContextCount].Fill(0x8000);
    }

    /// <summary>
    /// The data ended too early or a number was too long. C takes the first 4 bytes and then 2 whenever 16 bits were used; it is an error if
    /// that happened more than 4 times without 2 bytes left.
    /// </summary>
    public readonly bool Error
    {
        get
        {
            int length = End - _start, used = 8 * (Position - _start) - 16 - (46 - BitOperations.TrailingZeroCount(Low));
            return _overflow || (used >> 4) - (length - Math.Min(length, 4) >> 1) > 4;
        }
    }

    public void SetOverflow() => _overflow = true;

    /// <summary>dirac_get_arith_bit with the state in locals of the caller.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Bit(ref DiracArith c, ReadOnlySpan<byte> src, int context, ref ulong low, ref int range, ref int position)
    {
        ref ushort p = ref c.Contexts[context & 31];
        int zero = p, part = (range * zero) >>> 16;
        long split = (long)part << 47, rest = (long)low - split;
        // All ones for a 0.
        long mask = rest >> 63;
        int bit = (int)mask + 1, r = range - part;
        r += (part - r) & (int)mask;
        p = (ushort)(zero + Adaption[(zero >> 8) * 2 + bit & 511]);
        int shift = BitOperations.LeadingZeroCount((uint)(r - 1) | 1) - 17 + ((r - 1) >> 15);
        range = r << shift;
        low = (ulong)(rest + (split & mask)) << shift & long.MaxValue;
        if ((uint)low == 0)
        {
            low = low - (low & 0 - low) + ((ulong)Next32(src, position) * 2 + 1 << BitOperations.TrailingZeroCount(low) - 32);
            position += 4;
        }
        return bit;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Next32(ReadOnlySpan<byte> src, int position) =>
        position <= src.Length - 4 ? BinaryPrimitives.ReadUInt32BigEndian(src.Slice(position, 4)) : Last32(src, position);

    /// <summary>The bits after the end are ones; streams rely on that.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Last32(ReadOnlySpan<byte> src, int position)
    {
        uint v = 0;
        for (int i = 0; i < 4; i++) v = v << 8 | (position + i < src.Length ? src[position + i] : 0xFFu);
        return v;
    }

    public int Bit(int context) => Bit(ref this, Data.AsSpan(0, End), context, ref Low, ref Range, ref Position);

    /// <summary>dirac_get_arith_uint.</summary>
    public uint UInt(int follow, int data)
    {
        uint v = 1;
        while (Bit(follow) == 0)
        {
            if (v >= 0x40000000)
            {
                _overflow = true;
                return uint.MaxValue;
            }
            v = v * 2 + (uint)Bit(data);
            follow = Next[follow];
        }
        return v - 1;
    }

    /// <summary>dirac_get_arith_int.</summary>
    public int Int(int follow, int data)
    {
        int v = (int)UInt(follow, data);
        return v != 0 && Bit(data + 1) != 0 ? -v : v;
    }
}
