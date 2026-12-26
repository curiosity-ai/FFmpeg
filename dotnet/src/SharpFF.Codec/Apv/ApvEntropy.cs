// Port of libavcodec/apv_entropy.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.Apv;

/// <summary>The bits of one tile component. Reading past the end sees the bytes that follow, as in C.</summary>
internal ref struct ApvBits
{
    private readonly ReadOnlySpan<byte> _data;
    private readonly int _limit;
    public int Position;

    /// <param name="data">Starts at the tile component; 16 more bytes than <paramref name="size"/> are readable.</param>
    public ApvBits(ReadOnlySpan<byte> data, int size)
    {
        _data = data[..(size + 16)];
        _limit = size * 8 + 8;
    }

    /// <summary>The next bits, at the top of the result; at least 57 are valid.</summary>
    public readonly ulong Top
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => BinaryPrimitives.ReadUInt64BigEndian(_data.Slice(Position >> 3, 8)) << (Position & 7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly uint Peek(int n) => (uint)(Top >> 1 >> (63 - n));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Skip(int n) => Position = Math.Min(_limit, Position + n);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Read(int n)
    {
        uint v = Peek(n);
        Skip(n);
        return v;
    }
}

internal struct ApvEntropyState()
{
    public int PrevDc = 0, PrevKDc = 5, PrevKLevel = 0;
}

internal static class ApvEntropy
{
    private const int LutBits = 9, LutSize = 1 << LutBits, RunFirst = 0, LevelFirst = 1;
    private const int MinCoeff = -32768, MaxCoeff = 32767;

    private struct Single
    {
        public ushort Result;
        public byte Consume;
        public bool More;
    }

    /// <summary>Up to four symbols, alternating between runs and levels.</summary>
    private struct Multi
    {
        /// <summary>Positions of the levels relative to the scan position before the entry.</summary>
        public byte Pos0, Pos1;
        public sbyte Level0, Level1;
        public byte Advance, Count, KRun, KLevel0, KLevel1;
        /// <summary>Bits up to the end of each symbol; the last one is always the total.</summary>
        public byte Offset0, Offset1, Offset2, Offset3;
        /// <summary>The table for the next lookup.</summary>
        public byte Next;
    }

    private static int TableIndex(int type, int kRun, int kLevel) => (type * 3 + kRun) * 5 + kLevel;

    private static readonly Single[] s_single = BuildSingle();
    /// <summary>[table index * LutSize + bits].</summary>
    private static readonly Multi[] s_multi = BuildMulti();
    /// <summary>Positions past the end of the block map to the unused coefficient 64.</summary>
    private static readonly byte[] s_zigzag = BuildZigzag();

    private static byte[] BuildZigzag()
    {
        ReadOnlySpan<byte> direct =
        [
            0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
            35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
        ];
        var t = new byte[256];
        t.AsSpan().Fill(64);
        direct.CopyTo(t);
        return t;
    }

    private static Single[] BuildSingle()
    {
        var t = new Single[6 * LutSize];
        for (int k = 0; k <= 5; k++)
            for (int code = 0; code < LutSize; code++)
            {
                ref var e = ref t[k * LutSize + code];
                int first = code & 1 << LutBits - 1, rest = code ^ first;
                if (first != 0) (e.Consume, e.Result) = ((byte)(1 + k), (ushort)(rest >> LutBits - k - 1));
                else if ((code & 1 << LutBits - 2) == 0) (e.Consume, e.Result) = ((byte)(2 + k), (ushort)((1 << k) + (rest >> LutBits - k - 2)));
                else
                {
                    rest ^= 1 << LutBits - 2;
                    int left = LutBits - 2, set = left - BitOperations.Log2((uint)rest | 1), last = set - 1 + k;
                    if (rest != 0 && set + last <= left)
                    {
                        e.Consume = (byte)(2 + set + last);
                        e.Result = (ushort)((2 << k) + (((1 << set - 1) - 1) << k) + (code >> left - set - last & (1 << last) - 1));
                    }
                    else (e.Consume, e.More) = (2, true);
                }
            }
        return t;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadVlc(ref ApvBits b, int k)
    {
        ulong top = b.Top;
        ref readonly var e = ref s_single[k * LutSize + (int)(top >> 64 - LutBits)];
        if (!e.More)
        {
            b.Skip(e.Consume);
            return e.Result;
        }
        return ReadLongVlc(ref b, k, e.Consume);
    }

    private static int ReadLongVlc(ref ApvBits b, int k, int consume)
    {
        b.Skip(consume);
        int zeros = 15 - BitOperations.Log2(b.Peek(16) | 1);
        if (zeros == 0) return MaxCoeff + 1; // only at the end of the data
        b.Skip(zeros + 1);
        return (2 << k) + ((1 << zeros) - 1) * (1 << k) + (int)b.Read(zeros + k);
    }

    private static Multi[] BuildMulti()
    {
        var t = new Multi[30 * LutSize];
        Span<byte> buffer = stackalloc byte[32];
        for (int type = RunFirst; type <= LevelFirst; type++)
            for (int startRun = 0; startRun <= 2; startRun++)
                for (int startLevel = 0; startLevel <= 4; startLevel++)
                    for (int code = 0; code < LutSize; code++)
                    {
                        BinaryPrimitives.WriteUInt16BigEndian(buffer, (ushort)(code << 16 - LutBits));
                        var b = new ApvBits(buffer, 16);
                        ref var e = ref t[TableIndex(type, startRun, startLevel) * LutSize + code];
                        int kRun = startRun, kLevel = startLevel, advance = 0, levels = 0;
                        for (int sym = type; sym < type + 4; sym++)
                        {
                            bool run = (sym & 1) == 0;
                            int value = ReadVlc(ref b, run ? kRun : kLevel);
                            bool negative = !run && b.Read(1) != 0;
                            if (b.Position > LutBits) break;
                            if (run)
                            {
                                advance += value;
                                kRun = Math.Min(value >> 2, 2);
                            }
                            else
                            {
                                value++;
                                kLevel = Math.Min(value >> 2, 4);
                                sbyte level = (sbyte)(negative ? -value : value);
                                if (levels++ == 0) (e.Level0, e.Pos0, e.KLevel0) = (level, (byte)advance, (byte)kLevel);
                                else (e.Level1, e.Pos1) = (level, (byte)advance);
                                advance++;
                            }
                            byte position = (byte)b.Position;
                            switch (e.Count++)
                            {
                                case 0: e.Offset0 = position; break;
                                case 1: e.Offset1 = position; break;
                                case 2: e.Offset2 = position; break;
                            }
                            e.Offset3 = position;
                        }
                        if (levels < 1) e.Pos0 = (byte)advance;
                        if (levels < 2) e.Pos1 = (byte)advance;
                        (e.Advance, e.KRun, e.KLevel1) = ((byte)advance, (byte)kRun, (byte)kLevel);
                        e.Next = (byte)TableIndex(type ^ e.Count & 1, kRun, kLevel);
                    }
        return t;
    }

    /// <summary>A run code which is too long for the table; negative on errors.</summary>
    private static int LongRun(ref ApvBits b, uint next, int k)
    {
        uint bits = next & 0xffff;
        int zeros = 15 - BitOperations.Log2(bits | 1);
        if (zeros >= 6) return -1;
        int count = zeros + k;
        uint low = bits >> 16 - (1 + 2 * zeros + k) & (1u << count) - 1;
        b.Skip(2 + zeros + 1 + count);
        return (2 << k) + ((1 << zeros) - 1) * (1 << k) + (int)low;
    }

    /// <summary>A level code which is too long for the table; false when it is out of range.</summary>
    private static bool LongLevel(ref ApvBits b, uint next, int k, out int level, out int abs)
    {
        int zeros = 15 - BitOperations.Log2(next & 0xffff | 1);
        b.Skip(2 + zeros + 1);
        abs = (2 << k) + ((1 << zeros) - 1) * (1 << k) + (int)b.Read(zeros + k) + 1;
        level = b.Read(1) != 0 ? -abs : abs;
        return level is >= MinCoeff and <= MaxCoeff;
    }

    /// <summary>Consumes the symbols of an entry up to the one that reaches the end of the block. Returns the scan position.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Finish(ref ApvBits b, in Multi e, int scan, int type)
    {
        int end0, end1, end2, end3;
        if (type == RunFirst) (end0, end1, end2, end3) = (e.Pos0, e.Pos0 + 1, e.Pos1, e.Pos1 + 1);
        else (end0, end1, end2, end3) = (1, e.Pos1, e.Pos1 + 1, e.Advance);
        int last = e.Count - 1, i = 0, end = end0, bits = e.Offset0;
        if (i < last && scan + end < 64) (i, end, bits) = (1, end1, e.Offset1);
        if (i == 1 && i < last && scan + end < 64) (i, end, bits) = (2, end2, e.Offset2);
        if (i == 2 && i < last && scan + end < 64) (end, bits) = (end3, e.Offset3);
        b.Skip(bits);
        return scan + end;
    }

    /// <summary>
    /// ff_apv_entropy_decode_block: false when the data is damaged. The first 64 coefficients (rows of 8) must be zero before; the
    /// others are scratch space.
    /// </summary>
    public static bool DecodeBlock(Span<short> coeff, ref ApvBits bits, ref ApvEntropyState state)
    {
        coeff = coeff[..128];
        var b = bits;
        var tables = s_multi;
        ReadOnlySpan<byte> zigzag = s_zigzag;

        int diff = ReadVlc(ref b, state.PrevKDc), dc = state.PrevDc;
        if (diff != 0) dc = b.Read(1) != 0 ? dc - diff : dc + diff;
        if (dc is < MinCoeff or > MaxCoeff) return false;
        coeff[0] = (short)dc;
        state.PrevDc = dc;
        state.PrevKDc = Math.Min(diff >> 1, 5);

        // The first level of a block sets the k_level of the next one
        int scan = 1, kLevel = state.PrevKLevel, table = TableIndex(RunFirst, 0, kLevel);
        bool first = true;
        while (true)
        {
            uint next = b.Peek(18);
            ref readonly var e = ref tables[table * LutSize + (int)(next >> 18 - LutBits)];
            if (e.Count != 0)
            {
                coeff[zigzag[(byte)(scan + e.Pos0)] & 127] = e.Level0;
                coeff[zigzag[(byte)(scan + e.Pos1)] & 127] = e.Level1;
                if (first && (e.Count > 1 || table >= 15))
                {
                    // the level is only real if the run before it did not reach the end of the block
                    if (table >= 15 || scan + e.Pos0 < 64) state.PrevKLevel = e.KLevel0;
                    first = false;
                }
                if (scan + e.Advance >= 64)
                {
                    scan = Finish(ref b, e, scan, table >= 15 ? LevelFirst : RunFirst);
                    break;
                }
                b.Skip(e.Offset3);
                scan += e.Advance;
                table = e.Next;
                continue;
            }
            int kRun = table / 5 % 3;
            kLevel = table % 5;
            if (table < 15)
            {
                int run = LongRun(ref b, next, kRun);
                if (run < 0) return false;
                scan += run;
                if (scan >= 64) break;
                table = TableIndex(LevelFirst, Math.Min(run >> 2, 2), kLevel);
            }
            else
            {
                if (!LongLevel(ref b, next, kLevel, out int level, out int abs)) return false;
                coeff[zigzag[(byte)scan] & 127] = (short)level;
                scan++;
                kLevel = Math.Min(abs >> 2, 4);
                if (first) state.PrevKLevel = kLevel;
                first = false;
                if (scan >= 64) break;
                table = TableIndex(RunFirst, kRun, kLevel);
            }
        }
        bits.Position = b.Position;
        return scan == 64;
    }
}
