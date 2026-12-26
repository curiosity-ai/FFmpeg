// Port of libvpx vp8/encoder/rdopt.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.CompilerServices;
using SharpFF.Codec.Vpx;
using static SharpFF.Codec.LibVpx.Vp8Const;
using static SharpFF.Codec.LibVpx.Vp8EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>Mode decision by rate and distortion.</summary>
internal sealed partial class Vp8BlockCoder
{
    // --- rate and distortion of blocks ---

    /// <summary>cost_coeffs.</summary>
    private int CostBlock(int block, int kind, ref byte above, ref byte left)
    {
        int c = kind == YNoDc ? 1 : 0, first = c, eob = _eobs[block], context = above + left, cost = 0;
        var q = new ReadOnlySpan<short>(_qcoeff, 16 * block, 16);
        var costs = new ReadOnlySpan<int>(_cost, Vp8ModeCosts.Tokens + kind * 24 * EntropyTokens, 24 * EntropyTokens);
        var values = _valueTokens;
        var valueCost = DctValueCost;
        for (; c < eob; c++)
        {
            int v = q[ZigZag[c]] + 2048, token = (int)(values[v] & 15);
            cost += costs[(3 * Bands[c] + context) * EntropyTokens + token] + valueCost[v];
            context = TokenClass[token];
        }
        if (c < 16) cost += costs[(3 * Bands[c] + context) * EntropyTokens + EobToken];
        above = left = c != first ? (byte)1 : (byte)0;
        return cost;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int CoefficientError(int block) => (int)VpxDsp.BlockError(new ReadOnlySpan<short>(_coeff, 16 * block, 16), new ReadOnlySpan<short>(_dqcoeff, 16 * block, 16));

    /// <summary>macro_block_yrd.</summary>
    private int LumaRd(byte[] pred, int o, int stride, out int distortion)
    {
        SubtractLuma(pred, o, stride);
        QuantizeLuma(true);
        // all but the first coefficients, which are in the second order block
        int d = (int)VpxDsp.BlockErrorAc(_coeff.AsSpan(0, 256), _dqcoeff.AsSpan(0, 256));
        distortion = (d << 2) + CoefficientError(24) >> 4;
        Vp8EntropyContext above = _enc.AboveContext[_col], left = _left;
        int rate = 0;
        for (int i = 0; i < 16; i++) rate += CostBlock(i, YNoDc, ref above[BlockAbove[i]], ref left[BlockLeft[i]]);
        return rate + CostBlock(24, Y2, ref above[8], ref left[8]);
    }

    /// <summary>The second half of rd_inter16x16_uv, rd_inter4x4_uv and rd_pick_intra_mbuv_mode.</summary>
    private int ChromaRd(byte[] pred, int u, int v, int stride, out int distortion)
    {
        SubtractChroma(pred, u, v, stride);
        QuantizeChroma();
        Vp8EntropyContext above = _enc.AboveContext[_col], left = _left;
        int rate = 0;
        for (int i = 16; i < 24; i++) rate += CostBlock(i, Uv, ref above[BlockAbove[i]], ref left[BlockLeft[i]]);
        distortion = (int)VpxDsp.BlockError(_coeff.AsSpan(256, 128), _dqcoeff.AsSpan(256, 128)) / 4;
        return rate;
    }

    // --- intra ---

    private readonly byte[] _bestPred = new byte[64];
    private readonly short[] _bestCoeffs = new short[16];

    /// <summary>rd_pick_intra4x4mby_modes with rd_pick_intra4x4block.</summary>
    private int RdPickIntraBlocks(out int rate, out int tokenRate, out int distortion, int bestRd)
    {
        rate = LumaModeCost(BPred);
        distortion = tokenRate = 0;
        long total = 0;
        Vp8EntropyContext above = _enc.AboveContext[_col], left = _left;
        CopyAboveRight();
        byte[] d = _dst.Data;
        int s = _dst.YStride;
        for (int i = 0; i < 16; i++)
        {
            int costs = BlockModeCosts(i), best = int.MaxValue, bestMode = 0, bestRate = 0, bestTokens = 0, bestError = 0, p = BlockOffset(i), o = _dstY + (i & 12) * s + 4 * (i & 3);
            var edges = new BlockEdges(d, o, s);
            ref byte a = ref above[BlockAbove[i]];
            ref byte l = ref left[BlockLeft[i]];
            byte a0 = a, l0 = l;
            for (int mode = BDcPred; mode <= BHuPred; mode++)
            {
                edges.Predict(_pred, p, 16, mode);
                TransformBlock(i, p);
                byte ta = a0, tl = l0;
                int tokens = CostBlock(i, YWithDc, ref ta, ref tl), r = _cost[costs + mode] + tokens, error = CoefficientError(i) >> 2, rd = RdCost(r, error);
                if (rd >= best) continue;
                (best, bestMode, bestRate, bestTokens, bestError) = (rd, mode, r, tokens, error);
                (a, l) = (ta, tl);
                Vp8Mc.Copy(_bestPred, 0, 16, _pred, p, 16, 4, 4);
                _dqcoeff.AsSpan(16 * i, 16).CopyTo(_bestCoeffs);
            }
            Vp8Mc.Copy(d, o, s, _bestPred, 0, 16, 4, 4);
            Vp8Dsp.IdctAdd(d, o, s, _bestCoeffs, 0);
            total += best;
            rate += bestRate;
            distortion += bestError;
            tokenRate += bestTokens;
            _mi.BModes[i] = (byte)bestMode;
            // the denoiser can read vectors where C has these modes
            _mi.BMvs[i] = new Mv(bestMode, 0);
            if (total >= bestRd) return int.MaxValue;
        }
        return RdCost(rate, distortion);
    }

    private void TransformBlock(int i, int p)
    {
        VpxDsp.Subtract(4, 4, _diff.AsSpan(p), 16, Mb, p, 16, _pred, p, 16);
        Vp8Transform.Forward(_diff.AsSpan(p), 16, _coeff.AsSpan(16 * i, 16));
        Quantize(i, Vp8QuantTables.Luma, _zbinY);
    }

    /// <summary>rd_pick_intra16x16mby_mode.</summary>
    private int RdPickIntraLuma(out int rate)
    {
        int best = int.MaxValue, bestMode = 0;
        rate = 0;
        for (int mode = DcPred; mode <= TmPred; mode++)
        {
            PredictIntraLuma(mode);
            int r = LumaRd(_dst.Data, _dstY, _dst.YStride, out int distortion) + LumaModeCost(mode), rd = RdCost(r, distortion);
            if (rd < best) (best, bestMode, rate) = (rd, mode, r);
        }
        _mi.Mode = bestMode;
        return best;
    }

    /// <summary>rd_pick_intra_mbuv_mode.</summary>
    private void RdPickIntraChroma(out int rate, out int tokenRate, out int distortion)
    {
        int best = int.MaxValue, bestMode = 0;
        rate = tokenRate = distortion = 0;
        for (int mode = DcPred; mode <= TmPred; mode++)
        {
            PredictIntraChroma(mode);
            int tokens = ChromaRd(_dst.Data, _dstU, _dstV, _dst.UvStride, out int error), r = tokens + _cost[Vp8ModeCosts.UvMode + 10 * _enc.FrameType + mode], rd = RdCost(r, error);
            if (rd < best) (best, bestMode, rate, tokenRate, distortion) = (rd, mode, r, tokens, error);
        }
        _mi.UvMode = bestMode;
    }

    /// <summary>vp8_rd_pick_intra_mode.</summary>
    private int RdPickIntraMode()
    {
        _mi.RefFrame = IntraFrame;
        RdPickIntraChroma(out int chroma, out _, out _);
        int whole = RdPickIntraLuma(out int rate);
        if (RdPickIntraBlocks(out int blockRate, out _, out _, whole) >= whole) return chroma + rate;
        _mi.Mode = BPred;
        return chroma + blockRate;
    }

    // --- split ---

    private Sixteen<Mv> _blockMvs;
    private Sixteen<byte> _blockModes;

    /// <summary>BEST_SEG_INFO: the best way found to divide the macroblock.</summary>
    private struct BestSplit
    {
        public Mv Reference, Start;
        public int Rd, Partitioning, Rate, Distortion, TokenRate, Threshold;
        public Sixteen<byte> Modes, Eobs;
        public Sixteen<Mv> Mvs;
        public Quad<Mv> Starts;
        public Pair<int> Steps;
    }

    /// <summary>labels2mode for the part with the first block k: its vector by the mode, and the rate of both.</summary>
    private int SetLabel(ReadOnlySpan<byte> labels, int label, int k, int mode, ref Mv mv, Mv reference)
    {
        int cost = 0;
        if (mode == New4x4) cost = MvBitCost(mv, reference, 102);
        else if (mode == Left4x4) mv = LeftMv(k);
        else if (mode == Above4x4) mv = k >= 4 ? _blockMvs[k - 4] : _enc.AboveBlockMv(_modeIndex, k);
        else mv = default;
        if (mode == Above4x4 && LeftMv(k) == mv) mode = Left4x4;
        for (int i = k; i < 16; i++)
            if (labels[i] == label) _blockMvs[i] = mv;
        _blockModes[k] = (byte)mode;
        return cost + _cost[Vp8ModeCosts.InterBModes + mode];
    }

    private Mv LeftMv(int k) => (k & 3) != 0 ? _blockMvs[k - 1] : _enc.LeftBlockMv(_modeIndex, k);

    /// <summary>The NEW4X4 part of rd_check_segment.</summary>
    private Mv SearchPart(ref BestSplit best, int partitioning, int label, int k)
    {
        int step = 0;
        if (_enc.CompressorSpeed != 0)
        {
            if (partitioning < 2)
            {
                best.Start = best.Starts[label == 1 && partitioning == 0 ? 2 : label];
                step = best.Steps[label];
            }
            else if (partitioning == 3 && label > 0)
            {
                best.Start = _blockMvs[(label & 3) == 0 ? label - 4 : label - 1];
                step = 2;
            }
        }
        var block = BlockAt(k, partitioning is 0 ? 16 : partitioning == 3 ? 4 : 8, partitioning is 1 ? 16 : partitioning == 3 ? 4 : 8);
        var start = new Mv(best.Start.Row >> 3, best.Start.Col >> 3);
        int error = FullDiamond(block, ref start, out var mv, step, MaxSearchSteps - 1 - step, SadPerBit4, best.Reference, out _);
        if (_enc.CompressorSpeed == 0 && error >> (partitioning switch { 0 or 1 => 3, 2 => 2, _ => 0 }) > 4000)
        {
            start = ClampFull(start);
            if (FullSearch(block, start, out var full, SadPerBit4, 16, best.Reference) < error) mv = full;
        }
        int distortion = 0;
        uint sse = 0;
        RefineFraction(block, ref mv, best.Reference, ref distortion, ref sse);
        return mv;
    }

    /// <summary>vp8_encode_inter_mb_segment and rdcost_mbsegment_y.</summary>
    private int CodePart(ReadOnlySpan<byte> labels, int label, int k, ref Vp8EntropyContext above, ref Vp8EntropyContext left, out int distortion)
    {
        uint error = 0;
        int rate = 0;
        for (int i = k; i < 16; i++)
        {
            if (labels[i] != label) continue;
            int p = BlockOffset(i);
            Interpolate(_pred, p, 16, _preY + (i & 12) * _pre.YStride + 4 * (i & 3), _pre.YStride, 4, 4, _blockMvs[i]);
            TransformBlock(i, p);
            error += (uint)CoefficientError(i);
            rate += CostBlock(i, YWithDc, ref above[BlockAbove[i]], ref left[BlockLeft[i]]);
        }
        distortion = (int)(error / 4);
        return rate;
    }

    /// <summary>rd_check_segment.</summary>
    private void TrySplit(ref BestSplit best, int partitioning)
    {
        int count = MbSplitCount[partitioning], threshold = best.Threshold / count;
        var labels = MbSplits.Slice(16 * partitioning, 16);
        Vp8EntropyContext above = _enc.AboveContext[_col], left = _left;
        int rate = SplitCost(partitioning) + ModeCost(SplitMv), distortion = 0, tokenRate = 0, total = RdCost(rate, 0);
        // what the last part leaves behind stays when no mode is possible for one, as in C
        int partRate = 0, partDistortion = 0;
        Quad<Mv> mvs;
        for (int label = 0; label < count; label++)
        {
            int k = MbSplitOffset[16 * partitioning + label], bestRd = int.MaxValue, bestMode = Zero4x4, bestTokens = 0;
            Vp8EntropyContext bestAbove = default, bestLeft = default;
            mvs = default;
            for (int mode = Left4x4; mode <= New4x4; mode++)
            {
                if (mode == New4x4)
                {
                    if (bestRd < threshold) break;
                    mvs[3] = SearchPart(ref best, partitioning, label, k);
                }
                ref var mv = ref mvs[mode - Left4x4];
                int r = SetLabel(labels, label, k, mode, ref mv, best.Reference);
                if (!InPicture(mv)) continue;
                Vp8EntropyContext a = above, l = left;
                int tokens = CodePart(labels, label, k, ref a, ref l, out int error);
                r += tokens;
                int rd = RdCost(r, error);
                if (rd >= bestRd) continue;
                (partRate, partDistortion, bestTokens, bestMode, bestRd) = (r, error, tokens, mode, rd);
                (bestAbove, bestLeft) = (a, l);
            }
            (above, left) = (bestAbove, bestLeft);
            SetLabel(labels, label, k, bestMode, ref mvs[bestMode - Left4x4], best.Reference);
            rate += partRate;
            distortion += partDistortion;
            tokenRate += bestTokens;
            total += bestRd;
            if (total >= best.Rd) break;
        }
        if (total >= best.Rd) return;
        (best.Rate, best.Distortion, best.TokenRate, best.Rd, best.Partitioning) = (rate, distortion, tokenRate, total, partitioning);
        best.Mvs = _blockMvs;
        best.Modes = _blockModes;
        _eobs.AsSpan(0, 16).CopyTo(best.Eobs);
    }

    private static int SplitCost(int partitioning)
    {
        int cost = 0, node = 0, value = MbSplitCode[2 * partitioning];
        for (int n = MbSplitCode[2 * partitioning + 1] - 1; n >= 0; n--)
        {
            int bit = value >> n & 1;
            cost += Vp8Cost.Bit(MbSplitProbs[node >> 1], bit);
            node = MbSplitTree[node + bit];
        }
        return cost;
    }

    /// <summary>vp8_cal_step_param of the distance of two vectors.</summary>
    private static int StepFor(Mv a, Mv b)
    {
        int range = Math.Clamp(Math.Max(Math.Abs(a.Row - b.Row) >> 3, Math.Abs(a.Col - b.Col) >> 3), 1, MaxFirstStep);
        return MaxSearchSteps - 1 - System.Numerics.BitOperations.Log2((uint)range);
    }

    /// <summary>vp8_rd_pick_best_mbsegmentation.</summary>
    private int PickSplit(int bestRd, int threshold, out int rate, out int tokenRate, out int distortion)
    {
        var best = new BestSplit { Rd = bestRd, Reference = _bestRef, Start = _bestRef, Threshold = threshold };
        if (_enc.CompressorSpeed == 0)
            for (int i = 0; i < 4; i++) TrySplit(ref best, i);
        else
        {
            TrySplit(ref best, 2);
            if (best.Rd < bestRd)
            {
                var keep = LimitTo(_bestRef);
                for (int i = 0; i < 4; i++) best.Starts[i] = best.Mvs[(i >> 1) * 8 + (i & 1) * 2];
                best.Steps[0] = StepFor(best.Starts[0], best.Starts[2]);
                best.Steps[1] = StepFor(best.Starts[1], best.Starts[3]);
                TrySplit(ref best, 1);
                best.Steps[0] = StepFor(best.Starts[0], best.Starts[1]);
                best.Steps[1] = StepFor(best.Starts[2], best.Starts[3]);
                TrySplit(ref best, 0);
                if (_enc.Sf.NoSkipBlock4x4Search || best.Partitioning == 2)
                {
                    best.Start = best.Starts[0];
                    TrySplit(ref best, 3);
                }
                _limits = keep;
            }
        }
        _blockMvs = best.Mvs;
        _blockModes = best.Modes;
        ((ReadOnlySpan<byte>)best.Eobs).CopyTo(_eobs);
        (rate, distortion, tokenRate) = (best.Rate, best.Distortion, best.TokenRate);
        _mi.Partitioning = best.Partitioning;
        return best.Rd;
    }

    // --- inter ---

    /// <summary>RATE_DISTORTION.</summary>
    private struct RateDistortion { public int Rate, LumaRate, ChromaRate, Distortion, ChromaDistortion; }

    /// <summary>evaluate_inter_mode_rd.</summary>
    private int EvaluateInterRd(ref RateDistortion rd, ref bool done)
    {
        PredictLuma(_pred, 0, 16);
        if (_encodeBreakout != 0)
        {
            int ac = Dequant(Vp8QuantTables.Luma, 1), dc = Dequant(Vp8QuantTables.SecondOrder, 0);
            uint threshold = Math.Max((uint)(ac * ac >> 4), _encodeBreakout), variance = (uint)LumaVariance(_pred, 0, 16, out uint sse);
            if (sse < threshold && (sse - variance < (uint)(dc * dc) >> 4 || (sse / 2 > variance && sse - variance < 64)))
            {
                uint chroma = ChromaError();
                if (chroma * 2 < threshold)
                {
                    _skip = done = true;
                    (rd.Distortion, rd.Rate, rd.ChromaRate, rd.ChromaDistortion) = ((int)(sse + chroma), 500, 0, (int)chroma);
                    return RdCost(rd.Rate, rd.Distortion);
                }
            }
        }
        rd.Rate += ModeCost(_mi.Mode);
        rd.LumaRate = LumaRd(_pred, 0, 16, out int distortion);
        rd.Rate += rd.LumaRate;
        rd.Distortion += distortion;
        PredictChroma(_pred, 256, 320, 8, ChromaMv(_mi.Mv));
        rd.ChromaRate = ChromaRd(_pred, 256, 320, 8, out rd.ChromaDistortion);
        rd.Rate += rd.ChromaRate;
        rd.Distortion += rd.ChromaDistortion;
        return int.MaxValue;
    }

    /// <summary>calculate_final_rd_costs.</summary>
    private int FinalRd(int thisRd, ref RateDistortion rd, ref int other, bool done, int intraChromaEobs)
    {
        int skip = _enc.ProbSkipFalse;
        bool y2 = _mi.HasY2;
        other += Vp8Cost.Zero(skip);
        rd.Rate += other + ReferenceCost[_mi.RefFrame];
        if (done) return thisRd;
        int any = y2 ? _eobs[24] : 0, chroma = 0;
        for (int i = 0; i < 16; i++) any += _eobs[i] > (y2 ? 1 : 0) ? 1 : 0;
        for (int i = 16; i < 24; i++) chroma += _eobs[i];
        any += _mi.RefFrame != IntraFrame ? chroma : intraChromaEobs;
        if (any == 0)
        {
            rd.Rate -= rd.LumaRate + rd.ChromaRate;
            rd.ChromaRate = 0;
            if (skip != 0)
            {
                int cost = Vp8Cost.One(skip) - Vp8Cost.Zero(skip);
                rd.Rate += cost;
                other += cost;
            }
        }
        thisRd = RdCost(rd.Rate, rd.Distortion);
        if (thisRd < int.MaxValue && _mi.RefFrame == IntraFrame) thisRd += 10 * Vp8QuantTables.DcQuant(_enc.BaseQIndex);
        return thisRd;
    }

    /// <summary>BEST_MODE.</summary>
    private struct BestMode
    {
        public int LumaRd, Rd, IntraRd;
        public Decision Decision;
        public Sixteen<byte> Modes;
        public Sixteen<Mv> Mvs;
    }

    /// <summary>update_best_mode.</summary>
    private void Keep(ref BestMode best, int thisRd, in RateDistortion rd, int other)
    {
        other += ReferenceCost[_mi.RefFrame];
        best.LumaRd = RdCost(rd.Rate - rd.ChromaRate - other, rd.Distortion - rd.ChromaDistortion);
        best.Rd = thisRd;
        best.Decision = new Decision(_mi);
        if (_mi.Mode == BPred) best.Modes = _mi.BModes;
        else if (_mi.Mode == SplitMv) (best.Modes, best.Mvs) = (_blockModes, _blockMvs);
    }

    /// <summary>vp8_rd_pick_inter_mode.</summary>
    private void RdPickInterMode(ref int returnRate, ref int returnDistortion, ref int returnIntra)
    {
        var e = _enc;
        bool noise = e.Oxcf.NoiseSensitivity != 0, sorted = false, chromaDone = false;
        int bestIndex = 0, chromaRate = 0, chromaTokens = 0, chromaDistortion = 0, chromaEobs = 0, chromaMode = 0;
        uint zeroMvSse = uint.MaxValue, bestSse = uint.MaxValue, bestRdSse = uint.MaxValue;
        RateDistortion rd = default;
        var best = new BestMode { Rd = int.MaxValue, LumaRd = int.MaxValue, IntraRd = int.MaxValue };
        FindReferences();
        returnIntra = int.MaxValue;
        TestedSoFar++;
        _skip = false;
        for (int index = 0; index < MaxModes; index++)
        {
            int thisRd = int.MaxValue, other = 0, which = ReferenceOrder[index], reference = _references[which], mode = ModeOrder[index];
            bool done = false;
            if (best.Rd <= RdThresholds[index] || reference < 0) continue;
            rd.Rate = rd.Distortion = 0;
            (_mi.Mode, _mi.RefFrame) = (mode, reference);
            if (e.IsSrcFrameAltRef && e.Oxcf.ArnrMaxFrames == 0 && (mode != ZeroMv || reference != AltrefFrame)) continue;
            if (reference != IntraFrame)
            {
                SetReference(reference);
                SelectBias(reference);
            }
            if (SkipByFrequency(index)) continue;
            if (ZbinModeBoostEnabled)
            {
                ZbinModeBoost = reference == IntraFrame || mode == SplitMv ? 0 : mode != ZeroMv ? MvBoost : reference != LastFrame ? GfZeroMvBoost : LfZeroMvBoost;
                UpdateZbin();
            }
            if (!chromaDone && reference == IntraFrame)
            {
                RdPickIntraChroma(out chromaRate, out chromaTokens, out chromaDistortion);
                chromaMode = _mi.UvMode;
                // of the last mode tried, not of the best one
                for (int i = 16; i < 24; i++) chromaEobs += _eobs[i];
                chromaDone = true;
            }
            switch (mode)
            {
                case BPred:
                {
                    int blocks = RdPickIntraBlocks(out int rate, out int tokens, out int distortion, best.LumaRd);
                    if (blocks < best.LumaRd)
                    {
                        rd = new RateDistortion
                        {
                            Rate = rate + chromaRate, LumaRate = tokens, ChromaRate = chromaTokens, Distortion = distortion + chromaDistortion, ChromaDistortion = chromaDistortion,
                        };
                    }
                    else done = true;
                    break;
                }
                case SplitMv:
                {
                    int split = PickSplit(best.LumaRd, RdThresholds[which switch { 1 => Vp8Encoder.ThrNew1, 2 => Vp8Encoder.ThrNew2, _ => Vp8Encoder.ThrNew3 }], out int rate, out rd.LumaRate, out int distortion);
                    rd.Rate += rate;
                    rd.Distortion += distortion;
                    if (split < best.LumaRd)
                    {
                        PredictSplitChroma(_pred, 256, 320, 8, _blockMvs);
                        rd.ChromaRate = ChromaRd(_pred, 256, 320, 8, out rd.ChromaDistortion);
                        rd.Rate += rd.ChromaRate;
                        rd.Distortion += rd.ChromaDistortion;
                    }
                    else done = true;
                    break;
                }
                case DcPred or VPred or HPred or TmPred:
                {
                    PredictIntraLuma(mode);
                    rd.LumaRate = LumaRd(_dst.Data, _dstY, _dst.YStride, out int distortion);
                    rd.Rate = rd.LumaRate + LumaModeCost(mode) + chromaRate;
                    rd.Distortion = distortion + chromaDistortion;
                    (rd.ChromaRate, rd.ChromaDistortion) = (chromaTokens, chromaDistortion);
                    break;
                }
                default:
                {
                    ref var mv = ref _modeMvs[10 * _signBias + mode];
                    if (mode == NewMv)
                    {
                        mv = RdSearchNewMv(reference, ref sorted);
                        rd.Rate += MvBitCost(mv, _bestRef, 96);
                    }
                    if (mode != ZeroMv) mv = _edges.Clamp(mv);
                    if ((mode is NearMv or NearestMv && mv.IsZero) || !InPicture(mv)) continue;
                    _mi.Mv = mv;
                    thisRd = EvaluateInterRd(ref rd, ref done);
                    break;
                }
            }
            thisRd = FinalRd(thisRd, ref rd, ref other, done, chromaEobs);
            if (reference == IntraFrame && thisRd < best.IntraRd) (best.IntraRd, returnIntra) = (thisRd, rd.Distortion);
            if (noise)
            {
                PredictionVariance(_modeMvs[10 * _signBias + mode], out uint sse);
                bestRdSse = Math.Min(bestRdSse, sse);
                if (mode == ZeroMv && sse < zeroMvSse) (zeroMvSse, Noise.BestZeroMvReference) = (sse, reference);
                if (mode == NewMv && sse < bestSse) (bestSse, Noise.BestMode, Noise.BestMv, Noise.BestReference) = (sse, NewMv, _mi.Mv, reference);
            }
            if (thisRd < best.Rd || _skip)
            {
                (bestIndex, returnRate, returnDistortion) = (index, rd.Rate, rd.Distortion);
                if (mode <= BPred) (_mi.UvMode, _mi.Mv) = (chromaMode, default);
                Keep(ref best, thisRd, rd, other);
                LowerThreshold(index, 2);
            }
            else RaiseThreshold(index);
            if (_skip) break;
        }
        FavourMode(bestIndex, 2);
        if (noise)
        {
            if (Noise.BestMode == DcPred)
            {
                (Noise.BestMode, Noise.BestMv, Noise.BestReference) = (best.Decision.Mode, best.Decision.Mv, best.Decision.RefFrame);
                bestSse = bestRdSse;
            }
            Denoise(bestSse, zeroMvSse, 0);
            if (best.Decision.RefFrame == IntraFrame && Noise.BestZeroMvReference != IntraFrame)
            {
                int reference = Noise.BestZeroMvReference, other = 0;
                bool done = false;
                rd.Rate = ReferenceCost[reference] + ModeCost(ZeroMv);
                rd.Distortion = 0;
                SetReference(reference);
                (_mi.RefFrame, _mi.Mode, _mi.UvMode, _mi.Mv) = (reference, ZeroMv, DcPred, default);
                int thisRd = EvaluateInterRd(ref rd, ref done);
                thisRd = FinalRd(thisRd, ref rd, ref other, done, chromaEobs);
                if (thisRd < best.Rd || _skip)
                {
                    (returnRate, returnDistortion) = (rd.Rate, rd.Distortion);
                    Keep(ref best, thisRd, rd, other);
                }
            }
        }
        if (e.IsSrcFrameAltRef && (best.Decision.Mode != ZeroMv || best.Decision.RefFrame != AltrefFrame))
        {
            UseAltRef();
            return;
        }
        best.Decision.To(_mi);
        if (_mi.Mode is BPred or SplitMv) _mi.BModes = best.Modes;
        if (_mi.Mode == BPred && noise)
            for (int i = 0; i < 16; i++) _mi.BMvs[i] = new Mv(best.Modes[i], 0);
        if (_mi.Mode == SplitMv)
        {
            _mi.BMvs = best.Mvs;
            _mi.Mv = best.Mvs[15];
        }
        if (_signBias != e.SignBias[_mi.RefFrame]) _bestRef = _bestRefMvs[1 - _signBias];
        if (_mi.Mode == NewMv) CountMv(_mi.Mv, _bestRef);
        else if (_mi.Mode == SplitMv)
            foreach (byte k in MbSplitOffset.Slice(16 * _mi.Partitioning, MbSplitCount[_mi.Partitioning]))
                if (_mi.BModes[k] == New4x4) CountMv(_mi.BMvs[k], _bestRef);
    }

    private Mv RdSearchNewMv(int reference, ref bool sorted)
    {
        var sf = _enc.Sf;
        if (!sorted) SortNeighbours(_order);
        sorted = true;
        int step = 0;
        var start = PredictMv(reference, _order, ref step);
        step = Math.Max(step, sf.FirstStep);
        start = new Mv(start.Row >> 3, start.Col >> 3);
        var keep = LimitTo(_bestRef);
        var block = new SearchBlock(0, _preY, 16, 16);
        int error = FullDiamond(block, ref start, out var mv, step, sf.MaxStepSearchSteps - 1 - step, SadPerBit16, _bestRef, out bool refine);
        if (refine)
        {
            var refined = mv;
            if (RefiningSearch(block, ref refined, SadPerBit16, 8, _bestRef) < error) mv = refined;
        }
        _limits = keep;
        int distortion = 0;
        uint sse = 0;
        RefineFraction(block, ref mv, _bestRef, ref distortion, ref sse);
        return mv;
    }
}
