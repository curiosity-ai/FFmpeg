// Port of libvpx vp9/encoder/vp9_{rd,encodemv}.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using static SharpFF.Codec.LibVpx.Vp9Const;
using static SharpFF.Codec.LibVpx.Vp9EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>RD_COST.</summary>
internal struct RdCost
{
    public int Rate;
    public long Dist, Cost;

    /// <summary>vp9_rd_cost_reset.</summary>
    public static RdCost Invalid => new() { Rate = int.MaxValue, Dist = long.MaxValue, Cost = long.MaxValue };
}

/// <summary>RD_OPT: the thresholds of the mode search, and what earlier frames gained with each choice.</summary>
internal sealed class RdOptions
{
    public const int MaxModes = 30, MaxRefs = 6;
    /// <summary>THR_MODES.</summary>
    public const int NearestLast = 0, NearestAlt = 1, NearestGold = 2, Dc = 3, NewLast = 4, NewAlt = 5, NewGold = 6, NearLast = 7, NearAlt = 8, NearGold = 9, ZeroLast = 10, ZeroGold = 11,
        ZeroAlt = 12, CompNearestLa = 13, CompNearestGa = 14, Tm = 15, CompNearLa = 16, CompNewLa = 17, CompNearGa = 18, CompNewGa = 19, CompZeroLa = 20, CompZeroGa = 21, H = 22, V = 23,
        D135 = 24, D207 = 25, D153 = 26, D63 = 27, D117 = 28, D45 = 29;

    public readonly int[] ThreshMult = new int[MaxModes], ThreshMultSub8x8 = new int[MaxRefs], Threshes = new int[MaxSegments * BlockSizes * MaxModes];
    public readonly long[] PredictionTypeThreshes = new long[4 * 3], FilterThreshes = new long[4 * 4], PredictionTypeThreshesPrev = new long[4 * 3], FilterThreshesPrev = new long[4 * 4];
    public int RdMult, RdDiv;
    public double R0;

    private static ReadOnlySpan<byte> BlockFactor => [2, 3, 3, 4, 6, 6, 8, 12, 12, 16, 24, 24, 32];

    /// <summary>vp9_set_rd_speed_thresholds and vp9_set_rd_speed_thresholds_sub8x8.</summary>
    public void SetSpeedThresholds(bool best, bool adaptive)
    {
        ReadOnlySpan<short> add = [0, 0, 0, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 2000, 2000, 2000, 1000, 1000, 1000, 1500, 2000, 1500, 2000, 2500, 2500, 2000, 2000, 2500, 2500, 2500, 2500, 2500, 2500];
        for (int i = 0; i < MaxModes; i++) ThreshMult[i] = i < 3 ? adaptive ? 300 : 0 : (best ? -500 : 0) + add[i];
    }

    public void SetSpeedThresholdsSub8x8(bool best)
    {
        int d = best ? 500 : 0;
        for (int i = 0; i < MaxRefs; i++) ThreshMultSub8x8[i] = (i is 3 or 4 ? 4500 : 2500) - d;
    }

    /// <summary>set_block_thresholds.</summary>
    public void SetBlockThresholds(Vp9Common cm)
    {
        for (int s = 0; s < MaxSegments; s++)
        {
            int qindex = Math.Clamp(cm.Seg.QIndex(s, cm.BaseQIndex) + cm.YDcDeltaQ, 0, MaxQ);
            double q = cm.DcQuant(qindex, 0) / (double)(4 << (2 * ((cm.BitDepth - 8) >> 1)));
            int factor = Math.Max((int)(Math.Pow(q, 1.25) * 5.12), 8);
            for (int b = 0; b < BlockSizes; b++)
            {
                int t = factor * BlockFactor[b], max = int.MaxValue / t;
                var mult = b >= Block8x8 ? ThreshMult : ThreshMultSub8x8;
                for (int i = 0; i < mult.Length; i++) Threshes[(s * BlockSizes + b) * MaxModes + i] = mult[i] < max ? mult[i] * t / 4 : int.MaxValue;
            }
        }
    }

    /// <summary>vp9_update_rd_thresh_fact.</summary>
    public static void UpdateThreshFact(int[] factors, int rdThresh, int bsize, int bestMode)
    {
        if (rdThresh <= 0) return;
        int modes = bsize < Block8x8 ? MaxRefs : MaxModes, first = Math.Max(bsize - 1, Block4x4), last = Math.Min(bsize + 2, Block64x64);
        for (int b = first; b <= last; b++)
        {
            var f = factors.AsSpan(b * MaxModes, modes);
            int old = (uint)bestMode < (uint)f.Length ? f[bestMode] : 0, i = 0;
            for (; i + 8 <= f.Length; i += 8) Vector256.Min(Vector256.Create((ReadOnlySpan<int>)f.Slice(i, 8)) + Vector256<int>.One, Vector256.Create(rdThresh * 64)).CopyTo(f.Slice(i, 8));
            for (; i < f.Length; i++) f[i] = Math.Min(f[i] + 1, rdThresh * 64);
            if ((uint)bestMode < (uint)f.Length) f[bestMode] = old - (old >> 4);
        }
    }
}

internal sealed partial class Vp9BlockCoder
{
    /// <summary>Costs of the modes, from the probabilities of the frame.</summary>
    private readonly int[] _yModeCosts = new int[10 * 10 * 10], _mbModeCost = new int[10], _uvModeCost = new int[2 * 10 * 10], _interpCosts = new int[4 * 3], _txSizeCost = new int[3 * 2 * 4];
    private readonly int[] _interModeCost = new int[7 * 4], _partitionCost = new int[16 * 4];
    public SubpelMethod SubpelMethod;

    public int PartitionCost(int ctx, int partition) => _partitionCost[ctx * 4 + partition];

    private void FillModeCosts()
    {
        var fc = Cm.Fc;
        for (int i = 0; i < 100; i++) Vp9Cost.Tokens(_yModeCosts.AsSpan(i * 10, 10), KfYModeProb.Slice(i * 9, 9), IntraModeTree);
        Vp9Cost.Tokens(_mbModeCost, fc.YMode.AsSpan(9, 9), IntraModeTree);
        for (int i = 0; i < 10; i++)
        {
            Vp9Cost.Tokens(_uvModeCost.AsSpan(i * 10, 10), KfUvModeProb.Slice(i * 9, 9), IntraModeTree);
            Vp9Cost.Tokens(_uvModeCost.AsSpan((10 + i) * 10, 10), fc.UvMode.AsSpan(i * 9, 9), IntraModeTree);
        }
        for (int i = 0; i < 4; i++) Vp9Cost.Tokens(_interpCosts.AsSpan(i * 3, 3), fc.SwitchableInterp.AsSpan(i * 2, 2), SwitchableInterpTree);
        for (int max = Tx8x8; max < TxSizes; max++)
            for (int ctx = 0; ctx < 2; ctx++)
            {
                var probs = fc.TxProbs(max).AsSpan(ctx * max, max);
                for (int tx = 0, before = 0; tx <= max; tx++)
                {
                    _txSizeCost[((max - 1) * 2 + ctx) * 4 + tx] = before + (tx < max ? Vp9Cost.Zero(probs[tx]) : 0);
                    if (tx < max) before += Vp9Cost.One(probs[tx]);
                }
            }
    }

    private void FillTokenCosts()
    {
        Span<byte> probs = stackalloc byte[11];
        for (int i = 0, o = 0, p = 0; i < 4 * 2 * 2; i++)
            for (int band = 0; band < 6; band++, o += TokenCostBand)
                for (int ctx = 0; ctx < 6; ctx++, p += 3)
                {
                    if (band == 0 && ctx >= 3) continue;
                    // vp9_model_to_full_probs
                    Cm.Fc.Coef.AsSpan(p, 3).CopyTo(probs);
                    Pareto8Full.Slice((probs[2] - 1) * 8, 8).CopyTo(probs[3..]);
                    Vp9Cost.Tokens(TokenCosts.AsSpan(o + ctx * EntropyTokens, EntropyTokens), probs, CoefTree);
                    Vp9Cost.TokensSkip(TokenCosts.AsSpan(o + (6 + ctx) * EntropyTokens, EntropyTokens), probs, CoefTree);
                }
    }

    /// <summary>build_nmv_component_cost_table.</summary>
    private static void BuildMvComponentCosts(int[] cost, ReadOnlySpan<byte> p, bool useHp)
    {
        Span<int> classCost = stackalloc int[11], fp = stackalloc int[4], class0 = stackalloc int[2];
        int sign0 = Vp9Cost.Zero(p[MvProb.Sign]), sign1 = Vp9Cost.One(p[MvProb.Sign]);
        Vp9Cost.Tokens(classCost, p.Slice(MvProb.Class, 10), MvClassTree);
        Vp9Cost.Tokens(class0, p.Slice(MvProb.Class0, 1), MvClass0Tree);
        cost[MvMax] = 0;
        for (int d = 0; d < 2; d++)
        {
            Vp9Cost.Tokens(fp, p.Slice(MvProb.Class0Fp + 3 * d, 3), MvFpTree);
            for (int o = 0; o < 8; o++)
            {
                int c = classCost[0] + class0[d] + fp[o >> 1] + (useHp ? Vp9Cost.Bit(p[MvProb.Class0Hp], o & 1) : 0), v = d * 8 + o + 1;
                cost[MvMax + v] = c + sign0;
                cost[MvMax - v] = c + sign1;
            }
        }
        Vp9Cost.Tokens(fp, p.Slice(MvProb.Fp, 3), MvFpTree);
        int hp0 = useHp ? Vp9Cost.Zero(p[MvProb.Hp]) : 0, hp1 = useHp ? Vp9Cost.One(p[MvProb.Hp]) : 0;
        var fractions = Vector256.Create(fp[0] + hp0, fp[0] + hp1, fp[1] + hp0, fp[1] + hp1, fp[2] + hp0, fp[2] + hp1, fp[3] + hp0, fp[3] + hp1);
        var backwards = Vector256.Shuffle(fractions, Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0));
        // costs of the bits of the whole samples, one more for each class
        Span<int> bits = stackalloc int[1 << MvProb.Classes - 1];
        bits[0] = 0;
        for (int k = 1; k < MvProb.Classes; k++)
        {
            int n = 1 << k, half = n >> 1, zero = Vp9Cost.Zero(p[MvProb.Bits + k - 1]), one = Vp9Cost.One(p[MvProb.Bits + k - 1]);
            for (int d = 0; d < half; d++)
            {
                bits[half + d] = bits[d] + one;
                bits[d] += zero;
            }
            for (int d = 0; d < n; d++)
            {
                int whole = classCost[k] + bits[d], v = (2 << (k + 2)) + d * 8 + 1;
                Vector256<int> up = fractions + Vector256.Create(whole + sign0), down = backwards + Vector256.Create(whole + sign1);
                if (v + 7 <= MvMax)
                {
                    up.CopyTo(cost.AsSpan(MvMax + v, 8));
                    down.CopyTo(cost.AsSpan(MvMax - v - 7, 8));
                    continue;
                }
                // the largest vector is one short of the end of its class
                for (int i = 0; i < 7; i++) (cost[MvMax + v + i], cost[MvMax - v - i]) = (up[i], down[7 - i]);
            }
        }
    }

    /// <summary>vp9_build_nmv_cost_table.</summary>
    public void BuildMvCosts()
    {
        bool hp = Cm.AllowHighPrecisionMv;
        var tables = hp ? MvCostHp : MvCostLow;
        ReadOnlySpan<byte> p = Cm.Fc.Mv;
        Vp9Cost.Tokens(JointCost, p[..3], MvJointTree);
        for (int i = 0; i < 2; i++) BuildMvComponentCosts(tables[i], p.Slice(MvProb.Comp + i * MvProb.CompSize, MvProb.CompSize), hp);
    }

    /// <summary>cal_nmvjointsadcost and cal_nmvsadcosts.</summary>
    public void InitMvSadCosts()
    {
        JointSadCost[0] = 600;
        JointSadCost[1] = JointSadCost[2] = JointSadCost[3] = 300;
        for (int i = 1; i <= MvMax; i++) MvSadCost[MvMax + i] = MvSadCost[MvMax - i] = (int)(256 * (2 * (MathF.Log2(8 * i) + .6)));
    }

    /// <summary>vp9_initialize_rd_consts.</summary>
    public void InitializeRdConsts()
    {
        var rd = Cpi.Rd;
        var cm = Cm;
        rd.RdDiv = 7;
        rd.RdMult = Cpi.ComputeRdMult(cm.BaseQIndex + cm.YDcDeltaQ);
        SetErrorPerBit(rd.RdMult);
        SelectTxSize = Sf.TxSizeSearchMethod != Vp9SpeedFeatures.UseLargestAll || cm.FrameType == KeyFrame;
        rd.SetBlockThresholds(cm);
        bool key = cm.FrameType == KeyFrame;
        if (Cpi.Oxcf.Pass == 1)
        {
            if (!cm.IntraOnlyFrame) BuildMvCosts();
            return;
        }
        if (!Sf.UseNonrdPickMode || key) FillTokenCosts();
        if (Sf.PartitionSearchType != PartitionSearchType.VarBased || key)
            for (int i = 0; i < 16; i++) Vp9Cost.Tokens(_partitionCost.AsSpan(i * 4, 4), PartitionProbs(i), Vp9EncTables.PartitionTree);
        if (Sf.UseNonrdPickMode && (cm.CurrentVideoFrame & 7) != 1 && !key) return;
        FillModeCosts();
        if (cm.IntraOnlyFrame) return;
        BuildMvCosts();
        for (int i = 0; i < 7; i++) Vp9Cost.Tokens(_interModeCost.AsSpan(i * 4, 4), cm.Fc.InterMode.AsSpan(i * 3, 3), InterModeTree);
    }

    /// <summary>set_error_per_bit.</summary>
    public void SetErrorPerBit(int rdmult) => ErrorPerBit = Math.Max(rdmult >> 6, 1);

    /// <summary>vp9_initialize_me_consts.</summary>
    public void InitializeMeConsts(int qindex)
    {
        double q = Cm.QIndexToQ(qindex);
        SadPerBit16 = (int)(0.0418 * q + 2.4107);
        SadPerBit4 = (int)(0.063 * q + 2.742);
    }

    private static ReadOnlySpan<int> RateTable =>
    [
        65536, 6086, 5574, 5275, 5063, 4899, 4764, 4651, 4553, 4389, 4255, 4142, 4044, 3958, 3881, 3811, 3748, 3635, 3538, 3453, 3376, 3307, 3244, 3186, 3133, 3037, 2952, 2877, 2809, 2747, 2690,
        2638, 2589, 2501, 2423, 2353, 2290, 2232, 2179, 2130, 2084, 2001, 1928, 1862, 1802, 1748, 1698, 1651, 1608, 1530, 1460, 1398, 1342, 1290, 1243, 1199, 1159, 1086, 1021, 963, 911, 864, 821,
        781, 745, 680, 623, 574, 530, 490, 455, 424, 395, 345, 304, 269, 239, 213, 190, 171, 154, 126, 104, 87, 73, 61, 52, 44, 38, 28, 21, 16, 12, 10, 8, 6, 5, 3, 2, 1, 1, 1, 0, 0,
    ];
    private static ReadOnlySpan<int> DistTable =>
    [
        0, 0, 1, 1, 1, 2, 2, 2, 3, 3, 4, 5, 5, 6, 7, 7, 8, 9, 11, 12, 13, 15, 16, 17, 18, 21, 24, 26, 29, 31, 34, 36, 39, 44, 49, 54, 59, 64, 69, 73, 78, 88, 97, 106, 115, 124, 133, 142, 151, 167, 184, 200,
        215, 231, 245, 260, 274, 301, 327, 351, 375, 397, 418, 439, 458, 495, 528, 559, 587, 613, 637, 659, 680, 717, 749, 777, 801, 823, 842, 859, 874, 899, 919, 936, 949, 960, 969, 977, 983, 994,
        1001, 1006, 1010, 1013, 1015, 1017, 1018, 1020, 1022, 1022, 1023, 1023, 1023, 1024,
    ];

    /// <summary>vp9_model_rd_from_var_lapndz: rate and distortion of a Laplacian source with a uniform quantizer.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ModelRdFromVar(uint var, int log2, uint qstep, out int rate, out long dist)
    {
        rate = 0;
        dist = 0;
        if (var == 0) return;
        ulong ratio = ((ulong)(qstep * qstep) << (log2 + 10)) + (var >> 1);
        int xsq = (int)Math.Min(ratio / var, 245727);
        // the table xsq_iq_q10 is (8 + low three bits) << (k + 2), minus 32
        int tmp = (xsq >> 2) + 8, k = BitOperations.Log2((uint)tmp) - 3, xq = (k << 3) + (tmp >> k & 7);
        int start = ((8 + (xq & 7)) << (k + 2)) - 32, a = (xsq - start << 10) >> (2 + k), b = 1024 - a;
        int r = (RateTable[xq] * b + RateTable[xq + 1] * a) >> 10, d = (DistTable[xq] * b + DistTable[xq + 1] * a) >> 10;
        rate = (r << log2) + 1 >> 1;
        dist = var * (long)d + 512 >> 10;
    }

    /// <summary>vp9_mv_pred: the best of the vectors near the block to start a search from.</summary>
    public void PredictMv(in Buf2D reference, int refFrame, int bsize)
    {
        int w = 4 * Num4x4BlocksWideLookup[bsize], h = 4 * Num4x4BlocksHighLookup[bsize], best = int.MaxValue, bestIndex = 0, maxMv = 0;
        int seen = int.MinValue, seenBefore = int.MinValue;
        ref var list = ref MiExt.RefMvs[refFrame];
        ref var src = ref Planes[0].Src;
        for (int i = 0, n = bsize < MaxPartitionSize ? 3 : 2; i < n; i++)
        {
            var mv = i < 2 ? list[i] : PredMv[refFrame];
            if (mv.Row == short.MaxValue || mv.Col == short.MaxValue || (i == 1 && list[0] == list[1])) continue;
            int row = mv.Row + 3 + (mv.Row >= 0 ? 1 : 0) >> 3, col = mv.Col + 3 + (mv.Col >= 0 ? 1 : 0) >> 3;
            maxMv = Math.Max(maxMv, Math.Max(Math.Abs((int)mv.Row), Math.Abs((int)mv.Col)) >> 3);
            // C compares a position again unless it is zero, but that does not change the choice
            int position = row << 16 | col & 0xFFFF;
            if (position == seen || position == seenBefore) continue;
            (seen, seenBefore) = (position, seen);
            int sad = Dsp.Sad(src.Buf, src.Off, src.Stride, reference.Buf, reference.Off + row * reference.Stride + col, reference.Stride, w, h);
            if (sad < best) (best, bestIndex) = (sad, i);
        }
        MvBestRefIndex[refFrame] = bestIndex;
        MaxMvContext[refFrame] = maxMv;
        PredMvSad[refFrame] = best;
    }

    /// <summary>vp9_get_switchable_rate.</summary>
    public int SwitchableRate() => _interpCosts[InterpFilterContext() * 3 + Mi.InterpFilter];

    /// <summary>vp9_get_intra_cost_penalty.</summary>
    public int IntraCostPenalty(int bsize, int qindex, int qdelta)
    {
        int reduction = bsize <= Block16x16 ? bsize <= Block8x8 ? 4 : 2 : 0;
        if (Cpi.NoiseEstimate.Enabled && Cpi.NoiseEstimate.Level == NoiseLevel.High) reduction = 0;
        return 20 * DcQlookup[Math.Clamp(qindex + qdelta, 0, 255)] >> reduction;
    }

    /// <summary>vp9_get_sby_variance and the version for more than 8 bits: the variance of the luma of a block.</summary>
    public uint LumaVariance(in Buf2D b, int bsize) => Dsp.Variance(b.Buf, b.Off, b.Stride, _flat, 0, 0, 4 * Num4x4BlocksWideLookup[bsize], 4 * Num4x4BlocksHighLookup[bsize], out _);
    public uint PerPixelVariance(in Buf2D b, int bsize)
    {
        int s = NumPelsLog2Lookup[bsize];
        return (uint)(((ulong)LumaVariance(b, bsize) + (1u << (s - 1))) >> s);
    }

    private readonly byte[] _flat = new byte[64 * 2 + 64];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool LessThanThresh(long bestRd, int thresh, int fact) => bestRd < ((long)thresh * fact >> 5) || thresh == int.MaxValue;
}
