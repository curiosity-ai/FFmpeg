// Port of kvazaar src/rdo.c, src/fast_coeff_cost.c and src/fast_coeff_cost.h (BSD-3-Clause; Copyright (c) 2021, Tampere University,
// ITU/ISO/IEC, project contributors). See licences/kvazaar.txt.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.Kvazaar;

internal sealed partial class CtuEncoder
{
    /// <summary>A bit in the fixed-point numbers of the rate-distortion optimised quantisation.</summary>
    private const int OneBit = 1 << 15;
    private const int MaxGreater2Flags = 1;

    /// <summary>Cost of a bin by model state ^ bin.</summary>
    private static ReadOnlySpan<int> FixedEntropyBits =>
    [
        32768, 32768, 30426, 35232, 28306, 37696, 26378, 40159, 24617, 42623, 23005, 45087, 21523, 47551, 20159, 50015,
        18899, 52479, 17734, 54942, 16653, 57406, 15650, 59870, 14717, 62334, 13849, 64798, 13038, 67262, 12282, 69725,
        11575, 72189, 10914, 74653, 10294, 77117, 9714, 79581, 9169, 82044, 8658, 84508, 8178, 86972, 7727, 89436,
        7303, 91900, 6903, 94363, 6527, 96827, 6173, 99291, 5840, 101755, 5525, 104219, 5228, 106683, 4948, 109146,
        4684, 111610, 4435, 114074, 4199, 116538, 3977, 119002, 3767, 121465, 3568, 123929, 3380, 126393, 3202, 128857,
        3034, 131321, 2876, 133785, 2725, 136248, 2583, 138712, 2448, 141176, 2321, 143640, 2200, 146104, 2086, 148568,
        1978, 151031, 1875, 153495, 1778, 155959, 1686, 158423, 1599, 160887, 1517, 163351, 1439, 165814, 1364, 168278,
        1294, 170742, 1228, 173207, 1165, 175669, 1105, 178134, 1048, 180598, 994, 183061, 943, 185525, 895, 187989,
    ];

    /// <summary>What a coefficient of 0, 1, 2 and more costs by QP, in 1/256 bit.</summary>
    private static ReadOnlySpan<ushort> FastCoeffWeights =>
    [
        41, 1056, 896, 1784, 41, 1056, 896, 1784, 41, 1056, 896, 1784, 41, 1056, 896, 1784, 41, 1056, 896, 1784, 41, 1056, 896, 1784, 41, 1056, 896, 1784, 41, 1056, 896, 1784,
        41, 1056, 896, 1784, 41, 1056, 896, 1784, 41, 1056, 896, 1784, 40, 1034, 911, 1765, 33, 1103, 1003, 1783, 28, 1132, 1010, 1766, 24, 1147, 1065, 1742, 19, 1185, 1035, 1721,
        13, 1270, 1024, 1679, 10, 1314, 1012, 1657, 9, 1327, 974, 1643, 7, 1332, 969, 1626, 6, 1361, 972, 1625, 5, 1337, 977, 1619, 4, 1324, 1008, 1620, 3, 1303, 1061, 1611,
        2, 1284, 1076, 1604, 2, 1269, 1102, 1589, 1, 1258, 1127, 1581, 1, 1256, 1123, 1570, 1, 1247, 1158, 1575, 1, 1245, 1175, 1575, 1, 1245, 1179, 1572, 1, 1222, 1227, 1595,
        0, 1227, 1226, 1606, 0, 1240, 1226, 1596, 0, 1241, 1230, 1606, 0, 1239, 1246, 1625, 0, 1222, 1272, 1651, 0, 1214, 1293, 1706, 0, 1229, 1289, 1690, 0, 1228, 1300, 1726,
        0, 1224, 1317, 1759, 0, 1258, 1336, 1850, 0, 1273, 1319, 1864, 0, 1361, 1155, 1686, 0, 1358, 1166, 1734, 0, 1347, 1201, 1782, 0, 1329, 1212, 1818, 0, 1326, 1237, 1879,
        0, 1327, 1236, 1879, 0, 1380, 1157, 1860,
    ];

    // By position in scan order.
    private readonly double[] _costCoeff = new double[32 * 32], _costSig = new double[32 * 32], _costCoeff0 = new double[32 * 32];
    private readonly double[] _costGroup = new double[64];
    // By position in the block: how the bits change if the level is one more or one less, and if it starts or stops being zero.
    private readonly int[] _rateUp = new int[32 * 32], _rateDown = new int[32 * 32], _rateSig = new int[32 * 32], _rdoqDelta = new int[32 * 32];

    /// <summary>kvz_get_coeff_cost: estimated bits of a block.</summary>
    private double CoeffCost(short[] coeffs, int offset, int log2, int plane, ScanOrder scan)
    {
        ReadOnlySpan<short> c = coeffs.AsSpan(offset, 1 << 2 * log2);
        if (S.Qp < _cfg.FastResidualCostLimit && S.Qp < 50) return FastCoeffCost(c, FastCoeffWeights.Slice(S.Qp * 4, 4));
        if (!c.ContainsAnyExcept((short)0)) return 0;
        double bits = 0;
        // Without updates this changes nothing but the range, which does not matter when counting.
        EncodeCoefficients(ref _searchCabac, c, log2, plane == 0, scan, false, ref bits);
        return bits;
    }

    private static double FastCoeffCost(ReadOnlySpan<short> c, ReadOnlySpan<ushort> weights)
    {
        Vector128<short> three = Vector128.Create((short)3);
        // Weights are below 2^15. The sum of all four is what one coefficient of each kind costs.
        Vector128<int> sum = Vector128<int>.Zero;
        Vector128<short> w0 = Vector128.Create((short)weights[0]), w1 = Vector128.Create((short)weights[1]), w2 = Vector128.Create((short)weights[2]), w3 = Vector128.Create((short)weights[3]);
        for (int i = 0; i < c.Length; i += 8)
        {
            // Abs of the smallest number is negative, so that it takes an unsigned minimum.
            Vector128<short> v = Vector128.Min(Vector128.Abs(Vector128.Create(c[i..])).AsUInt16(), three.AsUInt16()).AsInt16();
            Vector128<short> w = Vector128.Equals(v, Vector128<short>.Zero) & w0 | Vector128.Equals(v, Vector128<short>.One) & w1 |
                Vector128.Equals(v, Vector128.Create((short)2)) & w2 | Vector128.Equals(v, three) & w3;
            sum += Vector128.WidenLower(w) + Vector128.WidenUpper(w);
        }
        return Vector128.Sum(sum) / 256.0;
    }

    /// <summary>kvz_get_ic_rate: bits of a level without its sig_coeff_flag, with its sign.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int LevelRate(int level, int one0, int one1, int two0, int two1, int rice, bool greater1, bool greater2)
    {
        int rate = OneBit, baseLevel = greater1 ? greater2 ? 3 : 2 : 1;
        if (level >= baseLevel)
        {
            rate += RemainingRate(level - baseLevel, rice);
            if (greater1)
            {
                rate += one1;
                if (greater2) rate += two1;
            }
        }
        else if (level == 1) rate += one0;
        else if (level == 2) rate += one1 + two0;
        return rate;
    }

    private static int RemainingRate(int symbol, int rice)
    {
        const int Prefix = 3;
        if (symbol < Prefix << rice) return ((symbol >> rice) + 1 + rice) * OneBit;
        int length = rice;
        symbol -= Prefix << rice;
        while (symbol >= 1 << length) symbol -= 1 << length++;
        return (Prefix + length + 1 - rice + length) * OneBit;
    }

    /// <summary>calc_last_bits for x or y.</summary>
    private static void LastRates(ReadOnlySpan<byte> models, int first, int log2, bool luma, Span<int> rates)
    {
        int index = log2 - 2, offset = luma ? index * 3 + (index + 1 >> 2) : 0, shift = luma ? index + 3 >> 2 : index, sum = 0, i = 0;
        for (; i < Tables.GroupIndex[(1 << log2) - 1]; i++)
        {
            int state = models[first + offset + (i >> shift)];
            rates[i] = sum + FixedEntropyBits[state];
            sum += FixedEntropyBits[state ^ 1];
        }
        rates[i] = sum;
    }

    /// <summary>kvz_rdoq: chooses the levels, and where the coefficients end, by rate and distortion.</summary>
    private void Rdoq(short[] coef, short[] levels, int lo, int log2, int plane, ScanOrder order, CuType type, int transformDepth)
    {
        bool luma = plane == 0, signHiding = _cfg.SignHiding;
        int size = 1 << log2, count = size * size, side = size >> 2, qp = ScaledQp(luma, S.Qp), shift = QuantShift + qp / 6 + (15 - 8 - log2);
        int round = 1 << shift - 1, maximum = int.MaxValue - round, list = ListIndex(type, luma ? 0 : 1);
        ReadOnlySpan<short> factors = _lists.Quant(log2 - 2, list, qp % 6).AsSpan(0, count), c = coef.AsSpan(0, count);
        ReadOnlySpan<double> scales = _lists.ErrorScale(log2 - 2, list, qp % 6).AsSpan(0, count);
        ReadOnlySpan<ushort> scan = Tables.Scan(order, log2), groupScan = Tables.GroupScan(order, log2);
        ReadOnlySpan<byte> models = S.Cabac.Models;
        ReadOnlySpan<int> entropy = FixedEntropyBits;
        Span<short> q = levels.AsSpan(lo, count);
        q.Clear();
        int last = LastPosition(c, factors, scan, round, shift);
        if (last < 0) return;

        double lambda = S.Lambda, uncoded = 0, baseCost = 0;
        double[] costCoeff = _costCoeff, costSig = _costSig, costCoeff0 = _costCoeff0, costGroup = _costGroup;
        int[] rateUp = _rateUp, rateDown = _rateDown, rateSig = _rateSig, deltas = _rdoqDelta;
        int lastGroup = last >> 4, rice = 0, contextSet = last > 0 && luma ? 2 : 0, c1 = 1, ones = 0, twos = 0;
        int oneModel = luma ? Ctx.OneLuma : Ctx.OneChroma, absModel = luma ? Ctx.AbsLuma : Ctx.AbsChroma, sigModel = luma ? Ctx.SigLuma : Ctx.SigChroma;
        int groupModel = Ctx.SigGroup + (luma ? 0 : 2);
        ulong groups = 0;

        for (int group = lastGroup; group >= 0; group--)
        {
            int position = groupScan[group], gx = position & side - 1, gy = position / side, pattern = GroupPattern(groups, gx, gy, side);
            ReadOnlySpan<byte> contexts = SigContexts(log2, order, luma, group, pattern, out int contextOffset);
            contextOffset += sigModel;
            double sigCost = 0, sigCost0 = 0, codedLevels = 0, uncodedLevels = 0;
            int before0 = 0;
            bool any = false;
            int start = group * 16;
            for (int n = Math.Min(15, last - start); n >= 0; n--)
            {
                int i = start + n, pos = scan[i], level = Math.Min(Math.Abs((int)c[pos]) * factors[pos], maximum), highest = level + round >> shift;
                double temp = scales[pos], err = level, cost0 = err * err * temp;
                costCoeff0[i] = cost0;
                uncoded += cost0;
                int state1 = models[oneModel + 4 * contextSet + c1], state2 = models[absModel + contextSet];
                int one0 = entropy[state1], one1 = entropy[state1 ^ 1], two0 = entropy[state2], two1 = entropy[state2 ^ 1];
                bool greater1 = ones < MaxGreater1Flags, greater2 = twos < MaxGreater2Flags;

                // kvz_get_coded_level
                double cost = double.MaxValue, sig = 0, sigNow = 0;
                int best = 0;
                if (i != last)
                {
                    int state = models[pos == 0 ? sigModel : contextOffset + contexts[(pos >> log2 & 3) * 4 + (pos & 3)]];
                    int zero = entropy[state], one = entropy[state ^ 1];
                    if (highest < 3)
                    {
                        sig = lambda * zero;
                        cost = cost0 + sig;
                    }
                    if (highest != 0) sigNow = lambda * one;
                    if (signHiding) rateSig[pos] = one - zero;
                }
                else rateSig[pos] = 0;
                if (highest != 0)
                {
                    for (int l = highest, lowest = Math.Max(1, highest - 1); l >= lowest; l--)
                    {
                        double e = level - l * (1 << shift);
                        double now = e * e * temp + lambda * LevelRate(l, one0, one1, two0, two1, rice, greater1, greater2);
                        now += sigNow;
                        if (now < cost) (best, cost, sig) = (l, now, sigNow);
                    }
                }
                costCoeff[i] = cost;
                costSig[i] = sig;

                if (signHiding)
                {
                    deltas[pos] = level - best * (1 << shift) >> shift - 8;
                    if (best > 0)
                    {
                        int now = LevelRate(best, one0, one1, two0, two1, rice, greater1, greater2);
                        rateUp[pos] = LevelRate(best + 1, one0, one1, two0, two1, rice, greater1, greater2) - now;
                        rateDown[pos] = LevelRate(best - 1, one0, one1, two0, two1, rice, greater1, greater2) - now;
                    }
                    else rateUp[pos] = one0;
                }
                q[pos] = (short)best;
                baseCost += cost;
                if (best > 0)
                {
                    if (best >= (greater1 ? greater2 ? 3 : 2 : 1) && best > 3 << rice) rice = Math.Min(rice + 1, 4);
                    ones++;
                    if (best > 1)
                    {
                        c1 = 0;
                        twos++;
                    }
                    else if (c1 is 1 or 2) c1++;
                    any = true;
                    codedLevels += cost - sig;
                    uncodedLevels += cost0;
                    if (n != 0) before0++;
                }
                sigCost += sig;
                if (n == 0) sigCost0 = sig;
            }
            if (group == 0) break;

            // The next group starts with new contexts.
            contextSet = group == 1 || !luma ? 0 : 2;
            if (c1 == 0) contextSet++;
            (c1, rice, ones, twos) = (1, 0, 0, 0);

            int groupState = models[groupModel + (pattern != 0 ? 1 : 0)];
            costGroup[group] = 0;
            if (!any)
            {
                costGroup[group] = lambda * entropy[groupState];
                baseCost += costGroup[group] - sigCost;
                continue;
            }
            if (group < lastGroup)
            {
                if (before0 == 0)
                {
                    baseCost -= sigCost0;
                    sigCost -= sigCost0;
                }
                double zeroCost = baseCost;
                costGroup[group] = lambda * entropy[groupState ^ 1];
                baseCost += costGroup[group];
                zeroCost += lambda * entropy[groupState];
                zeroCost += uncodedLevels;
                zeroCost -= codedLevels;
                zeroCost -= sigCost;
                if (zeroCost < baseCost)
                {
                    baseCost = zeroCost;
                    costGroup[group] = lambda * entropy[groupState];
                    for (int i = start; i < start + 16; i++)
                    {
                        ref short level = ref q[scan[i]];
                        if (level == 0) continue;
                        level = 0;
                        costCoeff[i] = costCoeff0[i];
                        costSig[i] = 0;
                    }
                    continue;
                }
            }
            groups |= 1ul << gy * 8 + gx;
        }
        costGroup[0] = 0;
        groups |= 1;

        int cbfState = models[type != CuType.Intra && luma ? Ctx.RootCbf : luma ? Ctx.CbfLuma + (transformDepth == 0 ? 1 : 0) : Ctx.CbfChroma + transformDepth];
        double bestCost = uncoded + lambda * entropy[cbfState];
        baseCost += lambda * entropy[cbfState ^ 1];
        int end = BestEnd(q, scan, groupScan, groups, order, log2, last, baseCost, bestCost, models, luma);

        int sum = 0;
        for (int i = 0; i < end; i++)
        {
            ref short level = ref q[scan[i]];
            sum += level;
            if (c[scan[i]] < 0) level = (short)-level;
        }
        for (int i = end; i <= last; i++) q[scan[i]] = 0;
        if (signHiding && sum >= 2) HideSignsRdoq(c, q, scan, end, qp);
    }

    /// <summary>The last position with a level when rounding.</summary>
    private static int LastPosition(ReadOnlySpan<short> c, ReadOnlySpan<short> factors, ReadOnlySpan<ushort> scan, int round, int shift)
    {
        int maximum = int.MaxValue - round;
        for (int i = scan.Length - 1; i >= 0; i--)
        {
            int pos = scan[i];
            if (Math.Min(Math.Abs((int)c[pos]) * factors[pos], maximum) + round >> shift > 0) return i;
        }
        return -1;
    }

    /// <summary>Where the coefficients should end, which is one position after the last or 0 for none.</summary>
    private int BestEnd(ReadOnlySpan<short> q, ReadOnlySpan<ushort> scan, ReadOnlySpan<ushort> groupScan, ulong groups, ScanOrder order, int log2, int last,
        double baseCost, double bestCost, ReadOnlySpan<byte> models, bool luma)
    {
        Span<int> ratesX = stackalloc int[10], ratesY = stackalloc int[10];
        LastRates(models, luma ? Ctx.LastXLuma : Ctx.LastXChroma, log2, luma, ratesX);
        LastRates(models, luma ? Ctx.LastYLuma : Ctx.LastYChroma, log2, luma, ratesY);
        double[] costCoeff = _costCoeff, costSig = _costSig, costCoeff0 = _costCoeff0;
        double lambda = S.Lambda;
        int side = 1 << log2 - 2, end = 0;
        for (int group = last >> 4; group >= 0; group--)
        {
            int position = groupScan[group];
            baseCost -= _costGroup[group];
            if ((groups >> position / side * 8 + (position & side - 1) & 1) == 0) continue;
            for (int i = Math.Min(group * 16 + 15, last); i >= group * 16; i--)
            {
                int pos = scan[i], level = q[pos];
                if (level == 0)
                {
                    baseCost -= costSig[i];
                    continue;
                }
                int y = pos >> log2, x = pos & (1 << log2) - 1;
                if (order == ScanOrder.Vertical) (x, y) = (y, x);
                int gx = Tables.GroupIndex[x], gy = Tables.GroupIndex[y];
                double rate = ratesX[gx] + ratesY[gy];
                if (gx > 3) rate += OneBit * (gx - 2 >> 1);
                if (gy > 3) rate += OneBit * (gy - 2 >> 1);
                double total = baseCost + lambda * rate - costSig[i];
                if (total < bestCost) (end, bestCost) = (i + 1, total);
                if (level > 1) return end;
                baseCost -= costCoeff[i];
                baseCost += costCoeff0[i];
            }
        }
        return end;
    }

    /// <summary>kvz_rdoq_sign_hiding: makes the parity of the levels of a group tell the sign of its first level.</summary>
    private void HideSignsRdoq(ReadOnlySpan<short> c, Span<short> q, ReadOnlySpan<ushort> scan, int end, int qp)
    {
        int[] rateUp = _rateUp, rateDown = _rateDown, rateSig = _rateSig, deltas = _rdoqDelta;
        int scale = ScalingLists.DequantScales[qp % 6];
        // This scales the distortion to bits.
        long factor = (long)(scale * scale * (1 << 2 * (qp / 6)) / S.Lambda / 16 + 0.5);
        int lastGroup = end - 1 >> 4;
        for (int group = lastGroup; group >= 0; group--)
        {
            ReadOnlySpan<ushort> s = scan.Slice(group * 16, 16);
            int first = 16, last = -1, sum = 0;
            for (int n = 0; n < s.Length; n++)
            {
                int level = q[s[n]];
                if (level == 0) continue;
                if (first == 16) first = n;
                last = n;
                sum += level;
            }
            if (last - first < 4) continue;
            int sign = q[s[first]] <= 0 ? 1 : 0;
            if (sign == (sum & 1)) continue;

            long best = long.MaxValue;
            int bestPos = 0, bestChange = 0;
            for (int n = group == lastGroup ? last : 15; n >= 0; n--)
            {
                int pos = s[n], level = Math.Abs((int)q[pos]), change;
                long distortion = factor * deltas[pos], cost;
                if (level != 0)
                {
                    long up = rateUp[pos], down = rateDown[pos];
                    if (level == 1)
                    {
                        down -= OneBit + rateSig[pos];
                        if (group == lastGroup && n == last) down -= 4 * OneBit;
                    }
                    up -= distortion;
                    down += distortion;
                    if (up < down) (change, cost) = (1, up);
                    else (change, cost) = (-1, n == first && level == 1 ? long.MaxValue : down);
                }
                else
                {
                    cost = -Math.Abs(distortion) + (OneBit + rateUp[pos] + rateSig[pos]);
                    change = 1;
                    if (n < first && (c[pos] >= 0 ? 0 : 1) != sign) cost = long.MaxValue;
                }
                if (cost < best) (best, bestPos, bestChange) = (cost, pos, change);
            }
            if (q[bestPos] is short.MaxValue or short.MinValue) bestChange = -1;
            q[bestPos] += (short)(c[bestPos] >= 0 ? bestChange : -bestChange);
        }
    }
}
