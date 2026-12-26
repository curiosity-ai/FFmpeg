// Port of libvpx vp8/encoder/pickinter.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.CompilerServices;
using static SharpFF.Codec.LibVpx.Vp8Const;

namespace SharpFF.Codec.LibVpx;

/// <summary>Mode decision by variance.</summary>
internal sealed partial class Vp8BlockCoder
{
    private const int MaxGfArfDenoiseRange = 8;

    private int LumaModeCost(int mode) => _cost[Vp8ModeCosts.MbMode + 10 * _enc.FrameType + mode];

    /// <summary>Where the costs of the modes of a 4x4 block are; in key pictures they depend on the neighbours.</summary>
    private int BlockModeCosts(int i) => _enc.FrameType == KeyFrame ? Vp8ModeCosts.BModes + 100 * _enc.AboveBlockMode(_modeIndex, i) + 10 * _enc.LeftBlockMode(_modeIndex, i) : Vp8ModeCosts.InterBModes;

    private int LumaVariance(byte[] pred, int o, int stride, out uint sse) => (int)VpxDsp.Variance(Mb, 0, 16, pred, o, stride, 16, 16, out sse);

    // --- specks that stay when nothing moves ---

    private static int CornerGradient(byte[] b, int o, int stride, int row, int col, int dRow, int dCol)
    {
        o += row * stride + col;
        int y = b[o];
        return Math.Max(Math.Max(Math.Abs(y - b[o + dCol]), Math.Abs(y - b[o + dRow * stride])), Math.Abs(y - b[o + dRow * stride + dCol]));
    }

    /// <summary>check_dot_artifact_candidate.</summary>
    private bool IsDotCandidate(byte[] target, int t, byte[] last, int l, int stride, int lastStride, int shift)
    {
        var e = _enc;
        _zeroLastDotSuppress = false;
        if (e.CurrentLayer != 0 || e.ConsecZeroLastMvBias[_mbIndex] <= (e.Oxcf.NumberOfLayers > 1 ? 20 : 30) || DotSuppressCount >= e.Mbs / 10 || e.Oxcf.ScreenContentMode != 0) return false;
        _zeroLastDotSuppress = true;
        for (int i = 0; i < 4; i++)
        {
            int row = (i >> 1) * shift, col = (i & 1) * shift, dr = 1 - (i & 2), dc = 1 - 2 * (i & 1);
            if (CornerGradient(last, l, lastStride, row, col, dr, dc) < 6 || CornerGradient(target, t, stride, row, col, dr, dc) > 3) continue;
            DotSuppressCount++;
            return true;
        }
        return false;
    }

    private bool FindDots()
    {
        var e = _enc;
        if ((e.RefFrameFlags & LastFlag) == 0) return false;
        var last = e.Frames[e.LastIndex];
        VpxFrame target = _src, chroma = _src;
        if (e.Oxcf.NoiseSensitivity != 0)
        {
            target = e.Denoiser!.RunningAverage[LastFrame];
            if (e.Oxcf.NoiseSensitivity >= 2) chroma = target;
        }
        int Luma(VpxFrame f) => f.YOff + 16 * (_row * f.YStride + _col);
        int Chroma(VpxFrame f) => 8 * (_row * f.UvStride + _col);
        // C has one stride for both pictures; all of them are of the same size
        return IsDotCandidate(target.Data, Luma(target), last.Data, Luma(last), target.YStride, last.YStride, 15)
            || IsDotCandidate(chroma.Data, chroma.UOff + Chroma(chroma), last.Data, last.UOff + Chroma(last), chroma.UvStride, last.UvStride, 7)
            || IsDotCandidate(chroma.Data, chroma.VOff + Chroma(chroma), last.Data, last.VOff + Chroma(last), chroma.UvStride, last.UvStride, 7);
    }

    // --- intra ---

    /// <summary>pick_intra4x4mby_modes; ends as soon as the error is larger than the one to beat.</summary>
    private int PickIntraBlocks(out int rate, ref int bestDistortion)
    {
        int cost = LumaModeCost(BPred), distortion = 0, i = 0;
        CopyAboveRight();
        byte[] d = _dst.Data;
        int s = _dst.YStride;
        for (; i < 16; i++)
        {
            int costs = BlockModeCosts(i), best = int.MaxValue, bestMode = 0, bestRate = 0, bestError = 0, p = BlockOffset(i);
            var edges = new BlockEdges(d, _dstY + (i & 12) * s + 4 * (i & 3), s);
            for (int mode = BDcPred; mode <= BHePred; mode++)
            {
                edges.Predict(_pred, p, 16, mode);
                int error = BlockError(p), modeRate = _cost[costs + mode], rd = RdCost(modeRate, error);
                if (rd >= best) continue;
                (best, bestMode, bestRate, bestError) = (rd, mode, modeRate, error);
            }
            EncodeIntraBlock(i, bestMode);
            cost += bestRate;
            distortion += bestError;
            _mi.BModes[i] = (byte)bestMode;
            if (distortion > bestDistortion) break;
        }
        rate = cost;
        if (i < 16)
        {
            bestDistortion = int.MaxValue;
            return int.MaxValue;
        }
        bestDistortion = distortion;
        return RdCost(cost, distortion);
    }

    /// <summary>vpx_get4x4sse_cs of source and prediction.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int BlockError(int p)
    {
        VpxDsp.Variance(Mb, p, 16, _pred, p, 16, 4, 4, out uint sse);
        return (int)sse;
    }

    /// <summary>pick_intra_mbuv_mode.</summary>
    private void PickIntraChroma()
    {
        int best = int.MaxValue, bestMode = 0;
        for (int mode = DcPred; mode <= TmPred; mode++)
        {
            PredictIntraChroma(mode);
            int error = (int)(VpxDsp.Mse(_src.Data, _srcU, _src.UvStride, _dst.Data, _dstU, _dst.UvStride, 8, 8) +
                              VpxDsp.Mse(_src.Data, _srcV, _src.UvStride, _dst.Data, _dstV, _dst.UvStride, 8, 8));
            if (error < best) (best, bestMode) = (error, mode);
        }
        _mi.UvMode = bestMode;
    }

    /// <summary>vp8_pick_intra_mode.</summary>
    private int PickIntraMode()
    {
        _mi.RefFrame = IntraFrame;
        PickIntraChroma();
        int best = int.MaxValue, bestMode = DcPred, bestRate = 0, bestSse = 0;
        for (int mode = DcPred; mode <= TmPred; mode++)
        {
            PredictIntraLuma(mode);
            int distortion = LumaVariance(_dst.Data, _dstY, _dst.YStride, out uint sse), rate = LumaModeCost(mode), rd = RdCost(rate, distortion);
            if (rd < best) (best, bestMode, bestSse, bestRate) = (rd, mode, (int)sse, rate);
        }
        _mi.Mode = bestMode;
        if (PickIntraBlocks(out int blockRate, ref bestSse) >= best) return bestRate;
        _mi.Mode = BPred;
        return blockRate;
    }

    // --- inter ---

    /// <summary>check_for_encode_breakout.</summary>
    private void CheckBreakout(uint sse)
    {
        int ac = Dequant(Vp8QuantTables.Luma, 1);
        if (sse < Math.Max((uint)(ac * ac >> 4), _encodeBreakout)) _skip = ChromaError() * 2 < _encodeBreakout;
    }

    /// <summary>evaluate_inter_mode.</summary>
    private int EvaluateInter(ref uint sse, int rate, ref int distortion, int adjustment)
    {
        var e = _enc;
        int mode = _mi.Mode;
        if (mode != NewMv || !e.Sf.HalfPixelSearch || e.FullPixel) distortion = PredictionVariance(_mi.Mv, out sse);
        int rd = RdCost(rate, distortion);
        bool aggressive = e.Oxcf.NoiseSensitivity > 0 && e.Denoiser!.Mode == Vp8Denoiser.OnYuvAggressive;
        if (e.Oxcf.ScreenContentMode == 0 && mode == ZeroMv && _mi.RefFrame == LastFrame && (aggressive || e.ClosestReferenceFrame == LastFrame))
            rd = (int)((long)rd * (IsSkin ? 100 : adjustment) / 100);
        CheckBreakout(sse);
        return rd;
    }

    /// <summary>vp8_get_inter_mbpred_error.</summary>
    private int PredictionVariance(Mv mv, out uint sse) => VarianceAt(new SearchBlock(0, _preY, 16, 16), mv.Row, mv.Col, out sse);

    /// <summary>calculate_zeromv_rd_adjustment: no vector is preferred where the neighbours hardly move.</summary>
    private int ZeroMvAdjustment()
    {
        if (_enc.LfZeroMvPct <= 40) return 100;
        int still = 0;
        for (int i = 0; i < 3; i++)
        {
            var m = _enc.Modes[_modeIndex - (i switch { 0 => 1, 1 => _enc.ModeStride, _ => _enc.ModeStride + 1 })];
            if (m.RefFrame != IntraFrame && Math.Abs((int)m.Mv.Row) < 8 && Math.Abs((int)m.Mv.Col) < 8) still++;
        }
        if (still > 2 || (still > 0 && !(_haveTop && _haveLeft))) return 80;
        return still > 0 ? 90 : 100;
    }

    private readonly int[] _order = new int[8];

    /// <summary>vp8_pick_inter_mode.</summary>
    private void PickInterMode(ref int returnRate, ref int returnDistortion, ref int returnIntra)
    {
        var e = _enc;
        ref var sf = ref e.Sf;
        bool noise = e.Oxcf.NoiseSensitivity != 0, sorted = false;
        int best = int.MaxValue, bestIntra = int.MaxValue, bestIndex = 0;
        uint sse = uint.MaxValue, bestRdSse = uint.MaxValue, zeroMvSse = uint.MaxValue, bestSse = uint.MaxValue;
        bool dots = FindDots();
        IsSkin = e.Oxcf.ScreenContentMode == 0 && e.SkinMap[_mbIndex] != 0;
        FindReferences();
        Decision decision = default;
        TestedSoFar++;
        returnIntra = int.MaxValue;
        _skip = false;
        _mi.RefFrame = IntraFrame;
        int adjustment = e.Speed < 12 ? ZeroMvAdjustment() : 100;
        if (noise) adjustment = (int)((uint)adjustment * e.Denoiser!.PickModeMvBias / 100);
        if (dots) adjustment = 150;

        for (int index = 0; index < MaxModes; index++)
        {
            int rd = int.MaxValue, reference = _references[ReferenceOrder[index]];
            if (best <= RdThresholds[index] || reference < 0) continue;
            _mi.RefFrame = reference;
            if (reference != IntraFrame)
            {
                SetReference(reference);
                SelectBias(reference);
            }
            if (SkipByFrequency(index)) continue;
            int mode = ModeOrder[index], rate = ReferenceCost[reference], distortion = 0;
            _mi.Mode = mode;
            _mi.UvMode = DcPred;
            if (e.IsSrcFrameAltRef && e.Oxcf.ArnrMaxFrames == 0 && (mode != ZeroMv || reference != AltrefFrame)) continue;
            switch (mode)
            {
                case BPred:
                    distortion = (int)bestRdSse;
                    PickIntraBlocks(out int blockRate, ref distortion);
                    if (distortion == int.MaxValue) break;
                    rate += blockRate;
                    distortion = LumaVariance(_pred, 0, 16, out sse);
                    rd = RdCost(rate, distortion);
                    if (rd < bestIntra) (bestIntra, returnIntra) = (rd, distortion);
                    break;
                case SplitMv: break;
                case DcPred or VPred or HPred or TmPred:
                    PredictIntraLuma(mode);
                    distortion = LumaVariance(_dst.Data, _dstY, _dst.YStride, out sse);
                    rate += LumaModeCost(mode);
                    rd = RdCost(rate, distortion);
                    if (rd < bestIntra) (bestIntra, returnIntra) = (rd, distortion);
                    break;
                default:
                    int slot = 10 * _signBias + mode;
                    if (mode == NewMv)
                    {
                        SearchNewMv(reference, ref sorted, ref distortion, ref sse);
                        rate += MvBitCost(_modeMvs[slot], _bestRef, 128);
                    }
                    var mv = _modeMvs[slot];
                    if ((mode != ZeroMv && mv.IsZero) || !InPicture(mv)) continue;
                    rate += ModeCost(mode);
                    _mi.Mv = mv;
                    rd = EvaluateInter(ref sse, rate, ref distortion, adjustment);
                    break;
            }
            if (noise)
            {
                bool old = reference != LastFrame && e.FramesSinceReference(reference) > MaxGfArfDenoiseRange;
                if (mode == ZeroMv && sse < zeroMvSse && !old) (zeroMvSse, Noise.BestZeroMvReference) = (sse, reference);
                if (mode == NewMv && sse < bestSse && !old) (bestSse, Noise.BestMode, Noise.BestMv, Noise.BestReference) = (sse, NewMv, _mi.Mv, reference);
            }
            if (rd < best || _skip)
            {
                (bestIndex, returnRate, returnDistortion, bestRdSse, best) = (index, rate, distortion, sse, rd);
                decision = new Decision(_mi);
                LowerThreshold(index, 2);
            }
            else RaiseThreshold(index);
            if (_skip) break;
        }
        FavourMode(bestIndex, 3);
        ErrorBins[Math.Min(returnDistortion >> 7, ErrorBinCount - 1)]++;
        if (noise)
        {
            if (Noise.BestMode == DcPred)
            {
                (Noise.BestMode, Noise.BestMv, Noise.BestReference) = (decision.Mode, decision.Mv, decision.RefFrame);
                bestSse = bestRdSse;
            }
            var d = e.Denoiser!;
            bool noisy = e.Oxcf.NoiseSensitivity == 4 ? d.NmseSourceDiff > 70 * d.AggressiveThreshold / 100 : e.MseSourceDenoised > 1000;
            IncreaseDenoising = !IsSkin && Noise.BestMode == ZeroMv && (Noise.BestReference == LastFrame || Noise.BestReference == e.ClosestReferenceFrame) && e.ConsecZeroLast[_mbIndex] >= 20 && noisy;
            DenoiseZeroMv = false;
            Denoise(bestSse, zeroMvSse, e.ConsecZeroLastMvBias[_mbIndex]);
            bool again = decision.RefFrame == IntraFrame || (decision.Mode != ZeroMv && DenoiseZeroMv && e.MseSourceDenoised > 2000);
            if (!dots && again && Noise.BestZeroMvReference != IntraFrame)
            {
                int reference = Noise.BestZeroMvReference, distortion = 0;
                SetReference(reference);
                (_mi.RefFrame, _mi.Mode, _mi.UvMode, _mi.Mv) = (reference, ZeroMv, DcPred, default);
                if (EvaluateInter(ref sse, ReferenceCost[reference] + ModeCost(ZeroMv), ref distortion, 100) < best) decision = new Decision(_mi);
            }
        }
        if (e.IsSrcFrameAltRef && (decision.Mode != ZeroMv || decision.RefFrame != AltrefFrame))
        {
            UseAltRef();
            return;
        }
        if (!_skip) decision.To(_mi);
        if (decision.Mode <= BPred) PickIntraChroma();
        if (_signBias != e.SignBias[_mi.RefFrame]) _bestRef = _bestRefMvs[1 - _signBias];
        if (_mi.Mode == NewMv) CountMv(_mi.Mv, _bestRef);
    }

    private void SearchNewMv(int reference, ref bool sorted, ref int distortion, ref uint sse)
    {
        var e = _enc;
        ref var sf = ref e.Sf;
        int adjust = e.Speed > 5 ? e.Speed >= 8 ? 3 : 2 : 1, step = sf.FirstStep + adjust;
        var start = _bestRef;
        if (sf.ImprovedMvPred)
        {
            if (!sorted) SortNeighbours(_order);
            sorted = true;
            int range = 0;
            start = PredictMv(reference, _order, ref range);
            step = Math.Max(step, range + adjust);
        }
        start = new Mv(start.Row >> 3, start.Col >> 3);
        var keep = LimitTo(_bestRef);
        var block = new SearchBlock(0, _preY, 16, 16);
        Mv mv;
        if (sf.HexSearch) HexSearch(block, start, out mv, SadPerBit16, _bestRef);
        else FullDiamond(block, ref start, out mv, step, e.Speed >= 8 ? 0 : sf.MaxStepSearchSteps - 1 - step, SadPerBit16, _bestRef, out _);
        _limits = keep;
        RefineFraction(block, ref mv, _bestRef, ref distortion, ref sse);
        _modeMvs[10 * _signBias + NewMv] = _edges.Clamp(mv);
    }
}
