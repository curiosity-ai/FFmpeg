// Port of kvazaar src/strategies/generic/encode_coding_tree-generic.c and parts of src/context.c (BSD-3-Clause; Copyright (c)
// 2021, Tampere University, ITU/ISO/IEC, project contributors). See licences/kvazaar.txt.
using System.Runtime.CompilerServices;

namespace FFmpeg.Codec.Kvazaar;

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

    /// <summary>The contexts of a group by position, relative to the first one of the plane, and the first of them.</summary>
    private static ReadOnlySpan<byte> SigContexts(int log2, ScanOrder scan, bool luma, int group, int pattern, out int offset)
    {
        offset = 0;
        if (log2 == 2) return SigContext4x4;
        offset = (log2 == 3 ? scan == ScanOrder.Diagonal ? 9 : 15 : luma ? 21 : 12) + (luma && group > 0 ? 3 : 0);
        return SigContextInGroup.Slice(pattern * 16, 16);
    }

    /// <summary>Groups with coefficients to the right (1) and below (2), from a mask of all groups with a bit per group in rows of eight.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GroupPattern(ulong groups, int x, int y, int side)
    {
        int right = x + 1 < side ? (int)(groups >> y * 8 + x + 1 & 1) : 0, below = y + 1 < side ? (int)(groups >> y * 8 + 8 + x & 1) : 0;
        return right + 2 * below;
    }

    /// <summary>kvz_encode_last_significant_xy.</summary>
    private static void EncodeLast(ref Cabac c, int x, int y, int log2, bool luma, ScanOrder scan, ref double bits)
    {
        int index = log2 - 2, offset = luma ? index * 3 + (index + 1) / 4 : 0, shift = luma ? (index + 3) / 4 : index;
        if (scan == ScanOrder.Vertical) (x, y) = (y, x);
        int baseX = offset + (luma ? Ctx.LastXLuma : Ctx.LastXChroma), baseY = offset + (luma ? Ctx.LastYLuma : Ctx.LastYChroma);
        int groupX = Tables.GroupIndex[x], groupY = Tables.GroupIndex[y], maximum = Tables.GroupIndex[(1 << log2) - 1];
        double sum = 0;
        for (int i = 0; i < groupX; i++) c.AddBits(baseX + (i >> shift), 1, ref sum);
        if (groupX < maximum) c.AddBits(baseX + (groupX >> shift), 0, ref sum);
        for (int i = 0; i < groupY; i++) c.AddBits(baseY + (i >> shift), 1, ref sum);
        if (groupY < maximum) c.AddBits(baseY + (groupY >> shift), 0, ref sum);
        if (groupX > 3)
        {
            int count = (groupX - 2) / 2;
            c.EncodeBypass((uint)(x - Tables.MinInGroup[groupX]), count);
            sum += count;
        }
        if (groupY > 3)
        {
            int count = (groupY - 2) / 2;
            c.EncodeBypass((uint)(y - Tables.MinInGroup[groupY]), count);
            sum += count;
        }
        if (c.OnlyCount) bits += sum;
    }

    /// <summary>kvz_encode_coeff_nxn: codes a block that has at least one coefficient, or adds its cost to <paramref name="bits"/>.</summary>
    private void EncodeCoefficients(ref Cabac c, ReadOnlySpan<short> coeff, int log2, bool luma, ScanOrder order, bool transformSkip, ref double bits)
    {
        int size = 1 << log2, side = size >> 2, count = side * side;
        coeff = coeff[..(size * size)];
        ReadOnlySpan<ushort> scan = Tables.Scan(order, log2), groupScan = Tables.GroupScan(order, log2);
        double sum = 0;

        // The groups with coefficients; the positions in rows of eight.
        ulong groups = 0;
        int lastPosition = coeff.LastIndexOfAnyExcept((short)0);
        for (int y = 0; y <= lastPosition >> log2; y += 4)
        {
            for (int x = 0; x < size; x += 4)
            {
                int at = y * size + x;
                if (coeff.Slice(at, 4).ContainsAnyExcept((short)0) || coeff.Slice(at + size, 4).ContainsAnyExcept((short)0) ||
                    coeff.Slice(at + 2 * size, 4).ContainsAnyExcept((short)0) || coeff.Slice(at + 3 * size, 4).ContainsAnyExcept((short)0))
                    groups |= 1UL << y * 2 + (x >> 2);
            }
        }
        int lastGroup = count - 1;
        while ((groups >> GroupBit(groupScan[lastGroup], side) & 1) == 0) lastGroup--;
        int last = lastGroup * 16 + 15;
        while (coeff[scan[last]] == 0) last--;

        if (log2 == 2 && _cfg.TransformSkip) c.AddBits(luma ? Ctx.TransformSkipLuma : Ctx.TransformSkipChroma, transformSkip ? 1 : 0, ref sum);
        EncodeLast(ref c, scan[last] & size - 1, scan[last] >> log2, log2, luma, order, ref bits);

        int sigBase = luma ? Ctx.SigLuma : Ctx.SigChroma, groupBase = Ctx.SigGroup + (luma ? 0 : 2);
        Span<int> levels = stackalloc int[16];
        int greater1 = 1;
        for (int i = lastGroup; i >= 0; i--)
        {
            int start = i * 16, group = groupScan[i], groupY = group / side, groupX = group - groupY * side, found = 0;
            int first = 16, lastInGroup = -1, position = 15;
            uint signs = 0;
            int pattern = GroupPattern(groups, groupX, groupY, side);
            if (i == lastGroup)
            {
                position = last - start;
                int level = coeff[scan[last]];
                levels[0] = Math.Abs(level);
                signs = level < 0 ? 1u : 0;
                found = 1;
                first = lastInGroup = position--;
            }
            else if (i != 0)
            {
                int coded = (int)(groups >> groupY * 8 + groupX & 1);
                c.AddBits(groupBase + (pattern != 0 ? 1 : 0), coded, ref sum);
                if (coded == 0) continue;
            }

            ReadOnlySpan<byte> contexts = SigContexts(log2, order, luma, group, pattern, out int offset);
            ReadOnlySpan<ushort> positions = scan.Slice(start, 16);
            offset += sigBase;
            for (; position >= 0; position--)
            {
                int at = positions[position], level = coeff[at];
                if (position > 0 || i == 0 || found != 0)
                {
                    int context = i == 0 && position == 0 ? sigBase : offset + contexts[(at >> log2 & 3) * 4 + (at & 3)];
                    c.AddBits(context, level != 0 ? 1 : 0, ref sum);
                }
                if (level == 0) continue;
                levels[found++] = Math.Abs(level);
                signs = 2 * signs + (level < 0 ? 1u : 0);
                if (lastInGroup == -1) lastInGroup = position;
                first = position;
            }
            if (found == 0) continue;

            int set = (i > 0 && luma ? 2 : 0) + (greater1 == 0 ? 1 : 0), second = -1;
            greater1 = 1;
            int greater1Base = (luma ? Ctx.OneLuma : Ctx.OneChroma) + 4 * set;
            for (int n = 0; n < Math.Min(found, MaxGreater1Flags); n++)
            {
                int symbol = levels[n] > 1 ? 1 : 0;
                c.AddBits(greater1Base + greater1, symbol, ref sum);
                if (symbol != 0)
                {
                    greater1 = 0;
                    if (second == -1) second = n;
                }
                else if (greater1 is < 3 and > 0) greater1++;
            }
            if (greater1 == 0 && second != -1) c.AddBits((luma ? Ctx.AbsLuma : Ctx.AbsChroma) + set, levels[second] > 2 ? 1 : 0, ref sum);

            bool hidden = _cfg.SignHiding && lastInGroup - first >= 4 && !_cfg.Lossless;
            int signCount = hidden ? found - 1 : found;
            c.EncodeBypass(hidden ? signs >> 1 : signs, signCount);
            sum += signCount;
            if (greater1 != 0 && found <= MaxGreater1Flags) continue;

            int rice = 0, firstGreater1 = 1;
            for (int n = 0; n < found; n++)
            {
                int level = levels[n], known = n < MaxGreater1Flags ? 2 + firstGreater1 : 1;
                if (level >= known)
                {
                    sum += c.EncodeRemainingLevel(level - known, rice);
                    if (level > 3 << rice) rice = Math.Min(rice + 1, 4);
                }
                if (level >= 2) firstGreater1 = 0;
            }
        }
        if (c.OnlyCount) bits += sum;

        static int GroupBit(int group, int side) => group / side * 8 + group % side;
    }
}
