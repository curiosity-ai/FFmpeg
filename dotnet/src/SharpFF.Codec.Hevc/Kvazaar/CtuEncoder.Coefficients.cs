// Port of kvazaar src/strategies/generic/encode_coding_tree-generic.c and parts of src/context.c (BSD-3-Clause; Copyright (c)
// 2021, Tampere University, ITU/ISO/IEC, project contributors). See licences/kvazaar.txt.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Kvazaar;

internal sealed partial class CtuEncoder
{
    /// <summary>Number of greater1 flags in a group of coefficients.</summary>
    private const int MaxGreater1Flags = 8;

    /// <summary>Contexts of sig_coeff_flag in 4x4 blocks by position.</summary>
    private static ReadOnlySpan<byte> SigContext4x4 => [0, 1, 4, 5, 2, 3, 4, 5, 6, 6, 8, 8, 7, 7, 8, 8];

    /// <summary>
    /// Contexts of sig_coeff_flag in larger blocks by position in the group, for each combination of groups with coefficients to the right (1)
    /// and below (2).
    /// </summary>
    private static ReadOnlySpan<byte> SigContextInGroup =>
    [
        2, 1, 1, 0, 1, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0,
        2, 2, 2, 2, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0,
        2, 1, 0, 0, 2, 1, 0, 0, 2, 1, 0, 0, 2, 1, 0, 0,
        2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
    ];

    /// <summary>Groups with coefficients to the right (1) and below (2), from a mask of all groups with a bit per group in rows of eight.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GroupPattern(ulong groups, int x, int y, int side)
    {
        int right = x + 1 < side ? (int)(groups >> y * 8 + x + 1 & 1) : 0, below = y + 1 < side ? (int)(groups >> y * 8 + 8 + x & 1) : 0;
        return right + 2 * below;
    }

    /// <summary>Contexts of sig_coeff_flag by order, pattern of the neighbours (4 = 4x4 block) and position from the end of the scan.</summary>
    private static readonly byte[] s_sigContexts = CreateSigContexts();
    /// <summary>The position in rows of four by order and position from the end of the scan of a 4x4 group.</summary>
    private static readonly byte[] s_fromEnd = CreateFromEnd();

    private static byte[] CreateFromEnd()
    {
        var all = new byte[3 * 16];
        for (int i = 0; i < all.Length; i++) all[i] = (byte)Tables.Scan((ScanOrder)(i / 16), 2)[15 - i % 16];
        return all;
    }

    private static byte[] CreateSigContexts()
    {
        var all = new byte[3 * 5 * 16];
        for (int order = 0; order < 3; order++)
        {
            for (int i = 0; i < 5 * 16; i++)
            {
                int position = Tables.Scan((ScanOrder)order, 2)[15 - i % 16];
                all[order * 5 * 16 + i] = i >= 64 ? SigContext4x4[position] : SigContextInGroup[i / 16 * 16 + position];
            }
        }
        return all;
    }

    /// <summary>The groups of a block that have coefficients, one bit per group in rows of eight.</summary>
    private static ulong NonZeroGroups(ReadOnlySpan<short> coeff, int log2)
    {
        if (log2 == 2) return coeff[..16].ContainsAnyExcept((short)0) ? 1ul : 0;
        ulong groups = 0;
        int size = 1 << log2;
        if (log2 == 3)
        {
            for (int y = 0; y < 2; y++)
            {
                ReadOnlySpan<short> c = coeff.Slice(y * 32, 32);
                Vector128<short> or = Vector128.Create(c) | Vector128.Create(c[8..]) | Vector128.Create(c[16..]) | Vector128.Create(c[24..]);
                groups |= (ulong)(~Vector128.Equals(or.AsUInt64(), Vector128<ulong>.Zero).ExtractMostSignificantBits() & 3) << 8 * y;
            }
            return groups;
        }
        for (int y = 0; y < size >> 2; y++)
        {
            for (int x = 0; x < size; x += 16)
            {
                ReadOnlySpan<short> c = coeff.Slice(y * 4 * size + x, 3 * size + 16);
                Vector256<short> or = Vector256.Create(c) | Vector256.Create(c[size..]) | Vector256.Create(c[(2 * size)..]) | Vector256.Create(c[(3 * size)..]);
                groups |= (ulong)(~Vector256.Equals(or.AsUInt64(), Vector256<ulong>.Zero).ExtractMostSignificantBits() & 15) << 8 * y + (x >> 2);
            }
        }
        return groups;
    }

    /// <summary>The coefficients of a 4x4 group with saturation to 8 bits, by position from the end of the scan.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> LoadFromEnd(ReadOnlySpan<short> coeff, int at, int size, Vector128<byte> fromEnd)
    {
        Vector128<short> a, b;
        if (size == 4) (a, b) = (Vector128.Create(coeff), Vector128.Create(coeff[8..]));
        else
        {
            // Two groups at once, because loads of 64 bits go through the stack.
            ReadOnlySpan<short> c = coeff.Slice(at & ~7, 3 * size + 8);
            Vector128<short> r0 = Vector128.Create(c), r1 = Vector128.Create(c[size..]), r2 = Vector128.Create(c[(2 * size)..]), r3 = Vector128.Create(c[(3 * size)..]);
            if ((at & 4) == 0) (a, b) = (Vector128.Create(r0.GetLower(), r1.GetLower()), Vector128.Create(r2.GetLower(), r3.GetLower()));
            else (a, b) = (Vector128.Create(r0.GetUpper(), r1.GetUpper()), Vector128.Create(r2.GetUpper(), r3.GetUpper()));
        }
        return Vector128.Shuffle(Vector128.NarrowWithSaturation(a, b), fromEnd.AsSByte());
    }

    /// <summary>Bins as 2 * model + bin.</summary>
    private readonly ushort[] _bins = new ushort[64 * 26 + 64], _lastFlags = new ushort[16];

    /// <summary>The prefixes of kvz_encode_last_significant_xy.</summary>
    private static int AddLastPrefix(Span<ushort> bins, int at, int model, int group, int maximum, int shift)
    {
        for (int i = 0; i < group; i++) bins[at++] = (ushort)(2 * (model + (i >> shift)) + 1);
        if (group < maximum) bins[at++] = (ushort)(2 * (model + (group >> shift)));
        return at;
    }

    /// <summary>The suffix of a position.</summary>
    private static int EncodeLastSuffix(ref Cabac c, int position, int group)
    {
        if (group <= 3) return 0;
        int count = (group - 2) / 2;
        c.EncodeBypass((uint)(position - Tables.MinInGroup[group]), count);
        return count;
    }

    /// <summary>
    /// kvz_encode_coeff_nxn: codes a block that has at least one coefficient, or adds its cost to <paramref name="bits"/>. Bins with models are
    /// collected first, so that one short loop codes or counts them.
    /// </summary>
    private void EncodeCoefficients(ref Cabac c, ReadOnlySpan<short> coeff, int log2, bool luma, ScanOrder order, bool transformSkip, ref double bits)
    {
        int size = 1 << log2, side = size >> 2;
        coeff = coeff[..(size * size)];
        ReadOnlySpan<ushort> scan = Tables.Scan(order, log2), groupScan = Tables.GroupScan(order, log2);
        Span<ushort> bins = _bins;
        int at = 0, plainBits = 0;
        bool count = c.OnlyCount, hiding = _cfg.SignHiding && !_cfg.Lossless;

        ulong groups = NonZeroGroups(coeff, log2);
        int lastGroup = side * side - 1;
        while ((groups >> GroupBit(groupScan[lastGroup], log2) & 1) == 0) lastGroup--;
        Vector128<byte> fromEnd = Vector128.Create(s_fromEnd.AsSpan((int)order * 16, 16));
        ReadOnlySpan<byte> allContexts = s_sigContexts.AsSpan((int)order * 80, 80);

        if (log2 == 2 && _cfg.TransformSkip) bins[at++] = (ushort)(2 * (luma ? Ctx.TransformSkipLuma : Ctx.TransformSkipChroma) + (transformSkip ? 1 : 0));

        int sigBase = luma ? Ctx.SigLuma : Ctx.SigChroma, groupBase = Ctx.SigGroup + (luma ? 0 : 2);
        int sigOffset = sigBase + (log2 == 2 ? 0 : log2 == 3 ? order == ScanOrder.Diagonal ? 9 : 15 : luma ? 21 : 12);
        int greater1 = 1;
        for (int i = lastGroup; i >= 0; i--)
        {
            int group = groupScan[i], groupY = group >> log2 - 2, groupX = group & side - 1;
            int pattern = GroupPattern(groups, groupX, groupY, side);
            if (i != lastGroup && i != 0)
            {
                int coded = (int)(groups >> groupY * 8 + groupX & 1);
                bins[at++] = (ushort)(2 * (groupBase + (pattern != 0 ? 1 : 0)) + coded);
                if (coded == 0) continue;
            }
            ReadOnlySpan<ushort> positions = scan.Slice(i * 16, 16);
            Vector128<sbyte> packed = LoadFromEnd(coeff, positions[0], size, fromEnd), zero = Vector128.Equals(packed, Vector128<sbyte>.Zero);
            Vector128<byte> nonZero = zero.AsByte() + Vector128<byte>.One;
            // Bit 0 is the end of the scan.
            uint mask = zero.ExtractMostSignificantBits() ^ 0xffff;
            int start = 0, end = i > 0 && (mask & 0x7fff) == 0 ? 15 : 16;
            if (i == lastGroup)
            {
                start = BitOperations.TrailingZeroCount(mask) + 1;
                plainBits += AddLast(ref c, bins, ref at, positions[16 - start], log2, luma, order);
            }

            // The models of these flags are below 128.
            Vector128<byte> contexts = Vector128.Create(allContexts.Slice(log2 == 2 ? 64 : pattern * 16, 16)) + Vector128.Create((byte)(sigOffset + (luma && i > 0 ? 3 : 0)));
            contexts = contexts + contexts | nonZero;
            Span<ushort> flags = i == lastGroup ? _lastFlags : bins.Slice(at, 16);
            Vector128.WidenLower(contexts).CopyTo(flags);
            Vector128.WidenUpper(contexts).CopyTo(flags[8..]);
            if (i == 0) flags[15] = (ushort)(2 * sigBase + (int)(mask >> 15));
            if (end > start)
            {
                if (i == lastGroup) flags[start..end].CopyTo(bins[at..]);
                at += end - start;
            }
            if (mask == 0) continue;

            int found = 0, second = -1, set = (i > 0 && luma ? 2 : 0) + (greater1 == 0 ? 1 : 0), greater1Base = 2 * ((luma ? Ctx.OneLuma : Ctx.OneChroma) + 4 * set);
            uint signs = 0, negative = packed.ExtractMostSignificantBits();
            greater1 = 1;
            Span<int> levels = _levels;
            Span<sbyte> packedLevels = _packedLevels.AsSpan(0, 16);
            Vector128.Abs(packed).CopyTo(packedLevels);
            for (uint rest = mask; rest != 0; rest &= rest - 1)
            {
                int position = BitOperations.TrailingZeroCount(rest), level = packedLevels[position & 15];
                if (level is < 0 or sbyte.MaxValue) level = Math.Abs((int)coeff[positions[15 - position]]);
                signs = signs * 2 + (negative >> position & 1);
                levels[found & 15] = level;
                if (found < MaxGreater1Flags)
                {
                    bins[at++] = (ushort)(greater1Base + 2 * greater1 + (level > 1 ? 1 : 0));
                    if (level > 1)
                    {
                        greater1 = 0;
                        if (second < 0) second = found;
                    }
                    else if (greater1 is 1 or 2) greater1++;
                }
                found++;
            }
            if (second >= 0) bins[at++] = (ushort)(2 * ((luma ? Ctx.AbsLuma : Ctx.AbsChroma) + set) + (levels[second & 15] > 2 ? 1 : 0));

            bool hidden = hiding && BitOperations.Log2(mask) - BitOperations.TrailingZeroCount(mask) >= 4;
            int signCount = hidden ? found - 1 : found;
            plainBits += signCount;
            if (!count)
            {
                c.EncodeBins(bins[..at]);
                at = 0;
                c.EncodeBypass(hidden ? signs >> 1 : signs, signCount);
            }
            if (greater1 == 0 || found > MaxGreater1Flags) plainBits += EncodeRemaining(ref c, levels[..found], count);
        }
        if (count) bits += plainBits + c.CountBins(bins[..at]) / 32768.0;
        else c.EncodeBins(bins[..at]);

        static int GroupBit(int group, int log2) => (group >> log2 - 2) * 8 + (group & (1 << log2 - 2) - 1);
    }

    private readonly int[] _levels = new int[16];
    private readonly sbyte[] _packedLevels = new sbyte[16];

    /// <summary>kvz_encode_last_significant_xy.</summary>
    private static int AddLast(ref Cabac c, Span<ushort> bins, ref int at, int position, int log2, bool luma, ScanOrder scan)
    {
        int index = log2 - 2, offset = luma ? index * 3 + (index + 1) / 4 : 0, shift = luma ? (index + 3) / 4 : index;
        int x = position & (1 << log2) - 1, y = position >> log2;
        if (scan == ScanOrder.Vertical) (x, y) = (y, x);
        int groupX = Tables.GroupIndex[x], groupY = Tables.GroupIndex[y], maximum = Tables.GroupIndex[(1 << log2) - 1];
        at = AddLastPrefix(bins, at, offset + (luma ? Ctx.LastXLuma : Ctx.LastXChroma), groupX, maximum, shift);
        at = AddLastPrefix(bins, at, offset + (luma ? Ctx.LastYLuma : Ctx.LastYChroma), groupY, maximum, shift);
        if (Math.Max(groupX, groupY) <= 3) return 0;
        if (!c.OnlyCount)
        {
            c.EncodeBins(bins[..at]);
            at = 0;
        }
        return EncodeLastSuffix(ref c, x, groupX) + EncodeLastSuffix(ref c, y, groupY);
    }

    /// <summary>What the flags do not tell of the levels of a group. Returns the number of bins.</summary>
    private static int EncodeRemaining(ref Cabac c, ReadOnlySpan<int> levels, bool count)
    {
        int rice = 0, firstGreater1 = 1, sum = 0;
        for (int n = 0; n < levels.Length; n++)
        {
            int level = levels[n], known = n < MaxGreater1Flags ? 2 + firstGreater1 : 1;
            if (level >= known)
            {
                sum += count ? RemainingBits(level - known, rice) : c.EncodeRemainingLevel(level - known, rice);
                if (level > 3 << rice) rice = Math.Min(rice + 1, 4);
            }
            if (level >= 2) firstGreater1 = 0;
        }
        return sum;
    }
}
