// Port of kvazaar src/rdo.c, src/fast_coeff_cost.c and src/fast_coeff_cost.h (BSD-3-Clause; Copyright (c) 2021, Tampere University,
// ITU/ISO/IEC, project contributors). See licences/kvazaar.txt.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Kvazaar;

internal sealed partial class CtuEncoder
{
    /// <summary>A bit in the fixed-point numbers of the rate-distortion optimised quantisation.</summary>
    private const int OneBit = 1 << 15;
    private const int MaxGreater2Flags = 1;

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
            rate += RemainingBits(level - baseLevel, rice) * OneBit;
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

    /// <summary>The bins of coeff_abs_level_remaining.</summary>
    private static int RemainingBits(int symbol, int rice)
    {
        const int Prefix = 3;
        if (symbol < Prefix << rice) return (symbol >> rice) + 1 + rice;
        // The length grows by one for each range, each twice as large as the one before.
        int length = BitOperations.Log2((uint)(symbol - (Prefix << rice) + (1 << rice)));
        return Prefix + 1 - rice + 2 * length;
    }

    /// <summary>calc_last_bits for x or y.</summary>
    private static void LastRates(ReadOnlySpan<byte> models, int first, int log2, bool luma, Span<int> rates)
    {
        int index = log2 - 2, offset = luma ? index * 3 + (index + 1 >> 2) : 0, shift = luma ? index + 3 >> 2 : index, sum = 0, i = 0;
        for (; i < Tables.GroupIndex[(1 << log2) - 1]; i++)
        {
            int state = models[first + offset + (i >> shift)];
            rates[i] = sum + Cabac.FixedEntropyBits[state];
            sum += Cabac.FixedEntropyBits[state ^ 1];
        }
        rates[i] = sum;
    }

    /// <summary>By position in the block: the levels before quantisation, in fixed point.</summary>
    private readonly int[] _scaled = new int[32 * 32];
    /// <summary>By position in a 4x4 group: the distortion of level 0, and of the rounded level and the one below it.</summary>
    private readonly double[] _groupError0 = new double[16], _groupError = new double[16], _groupErrorBelow = new double[16];

    /// <summary>Scales the coefficients and finds the 4x4 groups that would get levels by rounding, one bit per group in rows of eight.</summary>
    private static ulong ScaleGroups(ReadOnlySpan<short> c, ReadOnlySpan<short> factors, Span<int> scaled, int log2, int round, int shift)
    {
        // The rounded level is not zero from this value on.
        Vector256<int> limit = Vector256.Create((1 << shift) - round - 1), maximum = Vector256.Create(int.MaxValue - round);
        int size = 1 << log2;
        ulong groups = 0;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x += 8)
            {
                int at = y * size + x;
                if (log2 == 2)
                {
                    Vector128<int> four = Vector128.Min(Vector128.Abs(Vector128.WidenLower(Vector64.Create(c.Slice(at, 4)).ToVector128())) *
                        Vector128.WidenLower(Vector64.Create(factors.Slice(at, 4)).ToVector128()), maximum.GetLower());
                    four.CopyTo(scaled[at..]);
                    if (Vector128.GreaterThanAny(four, limit.GetLower())) groups = 1;
                    continue;
                }
                Vector256<int> v = Vector256.Min(Product(Vector128.Abs(Vector128.Create(c.Slice(at, 8))), Vector128.Create(factors.Slice(at, 8))), maximum);
                v.CopyTo(scaled.Slice(at, 8));
                Vector256<long> any = Vector256.GreaterThan(v, limit).AsInt64();
                if (any == Vector256<long>.Zero) continue;
                uint bits = Vector256.GreaterThan(v, limit).ExtractMostSignificantBits();
                groups |= (ulong)(((bits & 15) != 0 ? 1u : 0) | ((bits >> 4) != 0 ? 2u : 0)) << (y >> 2) * 8 + (x >> 2);
            }
        }
        return groups;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> ToDouble(Vector128<int> v) =>
        Avx.IsSupported ? Avx.ConvertToVector256Double(v) : Vector256.ConvertToDouble(Vector256.WidenLower(v.ToVector256()));

    /// <summary>The distortion of level 0 for a 4x4 group.</summary>
    private void ErrorsOfZero(ReadOnlySpan<int> scaled, ReadOnlySpan<double> scales, int size)
    {
        double[] zero = _groupError0;
        for (int y = 0; y < 4; y++)
        {
            Vector256<double> v = ToDouble(Vector128.Create(scaled.Slice(y * size, 4)));
            (v * v * Vector256.Create(scales.Slice(y * size, 4))).CopyTo(zero, y * 4);
        }
    }

    /// <summary>The distortion of the rounded levels and of those one lower.</summary>
    private void ErrorsOfLevels(ReadOnlySpan<int> scaled, ReadOnlySpan<double> scales, int size, int round, int shift)
    {
        double[] error = _groupError, below = _groupErrorBelow;
        Vector128<int> add = Vector128.Create(round), step = Vector128.Create(1 << shift);
        for (int y = 0; y < 4; y++)
        {
            Vector128<int> v = Vector128.Create(scaled.Slice(y * size, 4)), rest = v - (v + add >> shift << shift);
            Vector256<double> e = ToDouble(rest), f = ToDouble(rest + step), scale = Vector256.Create(scales.Slice(y * size, 4));
            (e * e * scale).CopyTo(error, y * 4);
            (f * f * scale).CopyTo(below, y * 4);
        }
    }

    /// <summary>kvz_rdoq: chooses the levels, and where the coefficients end, by rate and distortion. All sums are in the order of C.</summary>
    private void Rdoq(short[] coef, short[] levels, int lo, int log2, int plane, ScanOrder order, CuType type, int transformDepth)
    {
        bool luma = plane == 0, signHiding = _cfg.SignHiding;
        int size = 1 << log2, count = size * size, side = size >> 2, qp = ScaledQp(luma, S.Qp), shift = QuantShift + qp / 6 + (15 - 8 - log2);
        int round = 1 << shift - 1, list = ListIndex(type, luma ? 0 : 1);
        ReadOnlySpan<short> c = coef.AsSpan(0, count);
        Span<int> scaled = _scaled.AsSpan(0, count);
        Span<short> q = levels.AsSpan(lo, count);
        q.Clear();
        ulong possible = ScaleGroups(c, _lists.Quant(log2 - 2, list, qp % 6).AsSpan(0, count), scaled, log2, round, shift);
        if (possible == 0) return;

        ReadOnlySpan<double> scales = _lists.ErrorScale(log2 - 2, list, qp % 6).AsSpan(0, count);
        ReadOnlySpan<ushort> scan = Tables.Scan(order, log2), groupScan = Tables.GroupScan(order, log2);
        ReadOnlySpan<byte> models = S.Cabac.Models, allContexts = s_sigContexts.AsSpan((int)order * 80, 80), inner = s_fromEnd.AsSpan((int)order * 16, 16);
        ReadOnlySpan<int> entropy = Cabac.FixedEntropyBits;

        double lambda = S.Lambda, uncoded = 0, baseCost = 0;
        double[] costCoeff = _costCoeff, costSig = _costSig, costCoeff0 = _costCoeff0, costGroup = _costGroup, error0 = _groupError0;
        int lastGroup = side * side - 1, last = 0, contextSet, c1 = 1;
        while ((possible >> (groupScan[lastGroup] >> log2 - 2) * 8 + (groupScan[lastGroup] & side - 1) & 1) == 0) lastGroup--;
        for (last = lastGroup * 16 + 15; scaled[scan[last]] + round >> shift == 0; last--) { }
        contextSet = last > 0 && luma ? 2 : 0;
        int sigModel = luma ? Ctx.SigLuma : Ctx.SigChroma, groupModel = Ctx.SigGroup + (luma ? 0 : 2);
        int sigOffset = sigModel + (log2 == 2 ? 0 : log2 == 3 ? order == ScanOrder.Diagonal ? 9 : 15 : luma ? 21 : 12), used = log2 == 2 ? 9 : 3;
        ulong groups = 0;
        // By context in the group: the bits of the flags for zero and not zero.
        Span<int> zeroBits = stackalloc int[16], oneBits = stackalloc int[16];
        Span<double> zeroCosts = stackalloc double[16];

        for (int group = lastGroup; group >= 0; group--)
        {
            int position = groupScan[group], gx = position & side - 1, gy = position >> log2 - 2, pattern = GroupPattern(groups, gx, gy, side);
            ReadOnlySpan<byte> contexts = allContexts.Slice(log2 == 2 ? 64 : pattern * 16, 16);
            ReadOnlySpan<byte> sigStates = models.Slice(sigOffset + (luma && group > 0 ? 3 : 0), used);
            for (int i = 0; i < sigStates.Length; i++)
            {
                int state = sigStates[i], zero = entropy[state & 127];
                zeroBits[i & 15] = zero;
                oneBits[i & 15] = entropy[(state ^ 1) & 127];
                zeroCosts[i & 15] = lambda * zero;
            }
            // The first coefficient of all has a context of its own.
            if (group == 0)
            {
                int state = models[sigModel];
                zeroBits[15] = entropy[state];
                oneBits[15] = entropy[state ^ 1];
                zeroCosts[15] = lambda * zeroBits[15];
            }
            int start = group * 16, corner = scan[start], groupState = models[groupModel + (pattern != 0 ? 1 : 0)];
            ErrorsOfZero(scaled[corner..], scales[corner..], size);

            if ((possible >> gy * 8 + gx & 1) == 0)
            {
                // Nothing but zeros. The sums are local for speed.
                double sum = 0, total = baseCost, all = uncoded;
                for (int k = 0; k < inner.Length; k++)
                {
                    double error = error0[inner[k] & 15], sig = zeroCosts[(group == 0 && k == 15 ? 15 : contexts[k]) & 15];
                    all += error;
                    total += error + sig;
                    sum += sig;
                    if (group == 0) costSig[15 - k] = sig;
                }
                (uncoded, baseCost) = (all, total);
                if (group == 0) break;
                costGroup[group] = lambda * entropy[groupState];
                baseCost += costGroup[group] - sum;
                contextSet = (group == 1 || !luma ? 0 : 2) + (c1 == 0 ? 1 : 0);
                c1 = 1;
                continue;
            }

            ErrorsOfLevels(scaled[corner..], scales[corner..], size, round, shift);
            GroupCosts g = default;
            (g.Uncoded, g.Total) = (uncoded, baseCost);
            QuantizeGroup(ref g, models, scaled, scan.Slice(start, 16), contexts, inner, q, zeroBits, oneBits, zeroCosts, group, last, contextSet, ref c1, luma, round, shift);
            (uncoded, baseCost) = (g.Uncoded, g.Total);
            if (group == 0) break;

            // The next group starts with new contexts.
            contextSet = (group == 1 || !luma ? 0 : 2) + (c1 == 0 ? 1 : 0);
            c1 = 1;
            costGroup[group] = 0;
            if (!g.Any)
            {
                costGroup[group] = lambda * entropy[groupState];
                baseCost += costGroup[group] - g.Sig;
                continue;
            }
            if (group < lastGroup)
            {
                if (g.Before0 == 0)
                {
                    baseCost -= g.Sig0;
                    g.Sig -= g.Sig0;
                }
                double zeroCost = baseCost;
                costGroup[group] = lambda * entropy[groupState ^ 1];
                baseCost += costGroup[group];
                zeroCost += lambda * entropy[groupState];
                zeroCost += g.UncodedLevels;
                zeroCost -= g.CodedLevels;
                zeroCost -= g.Sig;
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

        for (int group = last >> 4, at = last; group >= 0 && at >= end; group--)
        {
            int first = Math.Max(group * 16, end);
            if ((groups >> (groupScan[group] >> log2 - 2) * 8 + (groupScan[group] & side - 1) & 1) != 0)
            {
                for (int i = Math.Min(at, group * 16 + 15); i >= first; i--) q[scan[i]] = 0;
            }
        }
        if (end == 0) return;
        Vector256<int> sums = Vector256<int>.Zero;
        for (int i = 0; i < count; i += 16)
        {
            Vector256<short> level = Vector256.Create(q.Slice(i, 16)), sign = Vector256.Create(c.Slice(i, 16)) >> 15;
            sums += Vector256.WidenLower(level) + Vector256.WidenUpper(level);
            ((level ^ sign) - sign).CopyTo(q.Slice(i, 16));
        }
        if (signHiding && Vector256.Sum(sums) >= 2) HideSignsRdoq(c, q, scan, groups, groupScan, log2, end, qp);
    }

    /// <summary>The costs of a group of coefficients, and the sums over the block that go on.</summary>
    private struct GroupCosts
    {
        public double Total, Uncoded, Sig, Sig0, CodedLevels, UncodedLevels;
        /// <summary>Levels that are not zero besides the first coefficient of the group.</summary>
        public int Before0;
        public bool Any;
    }

    /// <summary>Chooses the levels of a group that has some.</summary>
    private void QuantizeGroup(ref GroupCosts g, ReadOnlySpan<byte> models, ReadOnlySpan<int> scaled, ReadOnlySpan<ushort> scan, ReadOnlySpan<byte> contexts,
        ReadOnlySpan<byte> inner, Span<short> q, ReadOnlySpan<int> zeroBits, ReadOnlySpan<int> oneBits, ReadOnlySpan<double> zeroCosts, int group, int last,
        int contextSet, ref int c1, bool luma, int round, int shift)
    {
        ReadOnlySpan<int> entropy = Cabac.FixedEntropyBits;
        double[] costCoeff = _costCoeff, costSig = _costSig, costCoeff0 = _costCoeff0, error0 = _groupError0, errors = _groupError, errorsBelow = _groupErrorBelow;
        int[] rateUp = _rateUp, rateDown = _rateDown, rateSig = _rateSig, deltas = _rdoqDelta;
        double lambda = S.Lambda, sumSig = 0, codedLevels = 0, uncodedLevels = 0, sum = g.Total, uncoded = g.Uncoded;
        bool signHiding = _cfg.SignHiding, greater1 = true, greater2 = true;
        int start = group * 16, ones = 0, twos = 0, rice = 0, one = c1;
        ReadOnlySpan<byte> oneStates = models.Slice((luma ? Ctx.OneLuma : Ctx.OneChroma) + 4 * contextSet, 4);
        int state1 = oneStates[one & 3], state2 = models[(luma ? Ctx.AbsLuma : Ctx.AbsChroma) + contextSet];
        int one0 = entropy[state1], one1 = entropy[state1 ^ 1], two0 = entropy[state2], two1 = entropy[state2 ^ 1];
        double cost0 = 0, sig = 0;
        scan = scan[..16];
        for (int n = Math.Min(15, last - start); n >= 0; n--)
        {
            int k = 15 - n, i = start + n, pos = scan[n], level = scaled[pos], highest = level + round >> shift, r = inner[k & 15] & 15;
            int context = group == 0 && n == 0 ? 15 : contexts[k & 15] & 15;
            cost0 = error0[r];
            uncoded += cost0;
            costCoeff0[i] = cost0;
            if (highest == 0)
            {
                sig = zeroCosts[context];
                sum += cost0 + sig;
                costSig[i] = sig;
                if (signHiding)
                {
                    rateSig[pos] = oneBits[context] - zeroBits[context];
                    deltas[pos] = level >> shift - 8;
                    rateUp[pos] = one0;
                }
                sumSig += sig;
                continue;
            }

            // kvz_get_coded_level
            double cost = double.MaxValue, sigNow = 0;
            int best = 0;
            sig = 0;
            if (i != last)
            {
                if (highest < 3)
                {
                    sig = zeroCosts[context];
                    cost = cost0 + sig;
                }
                sigNow = lambda * oneBits[context];
                rateSig[pos] = oneBits[context] - zeroBits[context];
            }
            else rateSig[pos] = 0;
            double now = errors[r] + lambda * LevelRate(highest, one0, one1, two0, two1, rice, greater1, greater2);
            now += sigNow;
            if (now < cost) (best, cost, sig) = (highest, now, sigNow);
            if (highest > 1)
            {
                now = errorsBelow[r] + lambda * LevelRate(highest - 1, one0, one1, two0, two1, rice, greater1, greater2);
                now += sigNow;
                if (now < cost) (best, cost, sig) = (highest - 1, now, sigNow);
            }
            costCoeff[i] = cost;
            costSig[i] = sig;
            q[pos] = (short)best;
            sum += cost;
            sumSig += sig;
            if (signHiding)
            {
                deltas[pos] = level - best * (1 << shift) >> shift - 8;
                if (best > 0)
                {
                    int rate = LevelRate(best, one0, one1, two0, two1, rice, greater1, greater2);
                    rateUp[pos] = LevelRate(best + 1, one0, one1, two0, two1, rice, greater1, greater2) - rate;
                    rateDown[pos] = LevelRate(best - 1, one0, one1, two0, two1, rice, greater1, greater2) - rate;
                }
                else rateUp[pos] = one0;
            }
            if (best == 0) continue;
            if (best >= (greater1 ? greater2 ? 3 : 2 : 1) && best > 3 << rice) rice = Math.Min(rice + 1, 4);
            greater1 = ++ones < MaxGreater1Flags;
            if (best > 1)
            {
                one = 0;
                greater2 = ++twos < MaxGreater2Flags;
            }
            else if (one is 1 or 2) one++;
            state1 = oneStates[one & 3];
            one0 = entropy[state1 & 127];
            one1 = entropy[(state1 ^ 1) & 127];
            codedLevels += cost - sig;
            uncodedLevels += cost0;
            if (n != 0) g.Before0++;
            g.Any = true;
        }
        c1 = one;
        (g.Total, g.Uncoded, g.Sig, g.Sig0, g.CodedLevels, g.UncodedLevels) = (sum, uncoded, sumSig, sig, codedLevels, uncodedLevels);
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
    private void HideSignsRdoq(ReadOnlySpan<short> c, Span<short> q, ReadOnlySpan<ushort> scan, ulong groups, ReadOnlySpan<ushort> groupScan, int log2, int end, int qp)
    {
        int[] rateUp = _rateUp, rateDown = _rateDown, rateSig = _rateSig, deltas = _rdoqDelta;
        int scale = ScalingLists.DequantScales[qp % 6];
        // This scales the distortion to bits.
        long factor = (long)(scale * scale * (1 << 2 * (qp / 6)) / S.Lambda / 16 + 0.5);
        int lastGroup = end - 1 >> 4;
        for (int group = lastGroup; group >= 0; group--)
        {
            if ((groups >> (groupScan[group] >> log2 - 2) * 8 + (groupScan[group] & (1 << log2 - 2) - 1) & 1) == 0) continue;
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
