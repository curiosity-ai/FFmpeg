// Port of the second pass in libvpx vp9/encoder/vp9_firstpass.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using static SharpFF.Codec.LibVpx.Vp9Const;

namespace SharpFF.Codec.LibVpx;

/// <summary>Plans the key frames, the groups of frames between golden frames and their bits with the statistics of the first pass.</summary>
internal sealed partial class Vp9Encoder
{
    private const int NormalBoost = 100, MinArfGfBoost = 250, KfMaxTotalBoost = 5400, GfMaxTotalBoost = 5400;

    /// <summary>What the pictures up to a frame have in common, summed up while looking at one after the other.</summary>
    private struct MotionSums
    {
        public double InOut, InOutSum, AbsInOutSum, RatioSum;

        /// <summary>accumulate_frame_motion_stats.</summary>
        public void Add(in Vp9FirstPassStats s)
        {
            double pct = s.PcntMotion;
            InOut = s.MvInOutCount * pct;
            InOutSum += InOut;
            AbsInOutSum += Math.Abs(InOut);
            if (pct <= 0.05) return;
            double r = Math.Abs(s.MvRAbs) / NotZero(Math.Abs(s.MvR)), c = Math.Abs(s.MvCAbs) / NotZero(Math.Abs(s.MvC));
            RatioSum += pct * (r < s.MvRAbs ? r : s.MvRAbs);
            RatioSum += pct * (c < s.MvCAbs ? c : s.MvCAbs);
        }
    }

    /// <summary>fps_get_num_frames: the last entry of the statistics holds the totals.</summary>
    private int StatFrames => TwoPass.Stats.Length - 1;

    private bool HasStats(int frame) => frame >= 0 && frame < StatFrames;

    /// <summary>calculate_active_area.</summary>
    private double ActiveArea(in Vp9FirstPassStats s) => Math.Clamp(1.0 - (s.IntraSkipPct / 2 + s.InactiveZoneRows * 2 / Cm.MbRows), 0.5, 1.0);

    /// <summary>get_distribution_av_err.</summary>
    private double DistributionError()
    {
        ref var t = ref TwoPass.TotalStats;
        double weight = t.Weight / t.Count;
        return Oxcf.VbrCorpusComplexity != 0 ? weight * TwoPass.MeanModScore : t.CodedError * weight / t.Count;
    }

    /// <summary>calculate_mod_frame_score.</summary>
    private double FrameScore(in Vp9FirstPassStats s, double average)
    {
        double score = average * Math.Pow(s.CodedError * s.Weight / NotZero(average), Oxcf.TwoPassVbrBias / 100.0);
        return score * Math.Pow(ActiveArea(s), 0.5);
    }

    /// <summary>calc_norm_frame_score.</summary>
    private double NormalizedScore(in Vp9FirstPassStats s, double average) =>
        Math.Clamp(FrameScore(s, average) / NotZero(TwoPass.MeanModScore), Oxcf.TwoPassVbrMinSection / 100.0, Oxcf.TwoPassVbrMaxSection / 100.0);

    /// <summary>frame_max_bits.</summary>
    private int MaxFrameBits() => (int)Math.Clamp((long)Rc.AvgFrameBandwidth * Oxcf.TwoPassVbrMaxSection / 100, 0, Math.Max(Rc.MaxFrameBandwidth, 0));

    /// <summary>calc_correction_factor.</summary>
    private static double TwoPassCorrection(double errorPerMb, double divisor, int q)
    {
        ReadOnlySpan<double> powers = [0.65, 0.70, 0.75, 0.85, 0.90, 0.90, 0.90, 1.00, 1.25];
        double p = powers[q >> 5] + (powers[(q >> 5) + 1] - powers[q >> 5]) * (q % 32) / 32.0;
        return Math.Clamp(Math.Pow(errorPerMb / NotZero(divisor), p), 0.05, 5.0);
    }

    /// <summary>get_twopass_worst_quality: the first quantizer with which frames of this error take no more than the target.</summary>
    private int TwoPassWorstQuality(double error, double inactiveZone, double noise, int bandwidth)
    {
        var tp = TwoPass;
        int target = ClampInterTarget(bandwidth), area = Cm.Width * Cm.Height;
        double noiseFactor = Math.Clamp(Math.Pow(noise / Vp9BlockCoder.DefaultNoise, 0.5), 0.9, 1.1);
        inactiveZone = Math.Clamp(inactiveZone, 0.0, 1.0);
        if (target <= 0) return Rc.WorstQuality;
        double active = Math.Max(0.01, 1.0 - inactiveZone), errorPerMb = error / active, speed = 1.0 + 0.04 * Oxcf.Speed;
        int mbs = (int)Math.Max(1, Cm.MbCount * active);
        ulong bitsPerMb = ((ulong)target << 9) / (ulong)mbs;
        double lastError = Math.Max(0.25, Math.Min(4.0, tp.RollingArfGroupActualBits / NotZero(tp.RollingArfGroupTargetBits)));
        tp.BpmFactor *= (3.0 + lastError) / 4.0;
        tp.BpmFactor = Math.Max(0.25, Math.Min(4.0, tp.BpmFactor));
        double divisor = area <= 640 * 360 ? 115.0 : area < 1280 * 720 ? 125.0 : area <= 1920 * 1080 ? 130.0 : area < 3840 * 2160 ? 150.0 : 200.0;
        int q = Rc.BestQuality;
        for (; q < Rc.WorstQuality; q++)
            if ((ulong)BitsPerMb(InterFrame, q, TwoPassCorrection(errorPerMb, divisor, q) * speed * tp.BpmFactor * noiseFactor) <= bitsPerMb) break;
        return Oxcf.RcMode == RateControlMode.Cq ? Math.Max(q, Oxcf.CqLevel) : q;
    }

    /// <summary>vp9_init_second_pass.</summary>
    private void InitSecondPass()
    {
        var tp = TwoPass;
        ReadOnlySpan<byte> data = Oxcf.TwoPassStatsIn;
        tp.Stats = new Vp9FirstPassStats[data.Length / Vp9FirstPassStats.Size];
        for (int i = 0; i < tp.Stats.Length; i++) tp.Stats[i] = Vp9FirstPassStats.Read(data[(i * Vp9FirstPassStats.Size)..]);
        tp.StatsIn = 0;
        tp.TotalStats = tp.TotalLeftStats = tp.Stats[^1];
        ref var total = ref tp.TotalStats;
        double average, sum = 0;
        if (Oxcf.VbrCorpusComplexity != 0)
        {
            tp.MeanModScore = Oxcf.VbrCorpusComplexity / 10.0;
            average = DistributionError();
        }
        else
        {
            average = DistributionError();
            for (int i = 0; i < StatFrames; i++) sum += FrameScore(tp.Stats[i], average);
            tp.MeanModScore = sum / NotZero(total.Count);
        }
        sum = 0;
        for (int i = 0; i < StatFrames; i++) sum += NormalizedScore(tp.Stats[i], average);
        tp.NormalizedScoreLeft = sum;
        if (Oxcf.VbrCorpusComplexity != 0) Oxcf.TargetBandwidth = (long)(Oxcf.TargetBandwidth * (sum / total.Count));
        // each frame has its own duration; the average is good enough here
        SetFramerate(10000000.0 * total.Count / total.Duration);
        tp.BitsLeft = (long)(total.Duration * Oxcf.TargetBandwidth / 10000000.0);
        tp.SrUpdateLag = 1;
        Rc.VbrBitsOffTarget = Rc.VbrBitsOffTargetFast = 0;
        Rc.RateErrorEstimate = 0;
        tp.KfZeroMotionPct = tp.LastKfGroupZeroMotionPct = 100;
        tp.BpmFactor = 1.0;
        tp.RollingArfGroupTargetBits = tp.RollingArfGroupActualBits = 1;
        tp.ArnrStrengthAdjustment = 0;
    }

    // --- how well a frame predicts the ones that follow ---

    /// <summary>get_sr_decay_rate: from the difference to the error with the older reference.</summary>
    private double SecondRefDecay(in Vp9FirstPassStats s)
    {
        double diff = s.SrCodedError - s.CodedError, decay = 1.0;
        if (diff > 0.1)
        {
            double part = TwoPass.SrDiffFactor * (diff * 0.25 / s.IntraError), inter = s.PcntInter;
            if (s.CodedError > 10.0 && s.IntraError / NotZero(s.CodedError) < 6.0) inter = s.PcntInter + s.PcntIntraLow - s.PcntNeutral;
            decay = 1.0 - part - 0.005 * (100 * (1.0 - inter));
        }
        return Math.Max(decay, TwoPass.SrDefaultDecayLimit);
    }

    /// <summary>get_zero_motion_factor.</summary>
    private double ZeroMotionFactor(in Vp9FirstPassStats s) => Math.Min(SecondRefDecay(s), s.PcntInter - s.PcntMotion);

    /// <summary>get_prediction_decay_rate.</summary>
    private double PredictionDecay(in Vp9FirstPassStats s)
    {
        double decay = SecondRefDecay(s), zero = TwoPass.ZmFactor * (s.PcntInter - s.PcntMotion);
        return Math.Max(zero, decay + (1.0 - decay) * zero);
    }

    /// <summary>check_transition_to_still.</summary>
    private bool BecomesStill(int frame, int length)
    {
        if (frame + length > StatFrames) return false;
        for (int i = 0; i < length; i++)
        {
            ref var s = ref TwoPass.Stats[frame + i];
            if (s.PcntInter - s.PcntMotion < 0.999) return false;
        }
        return true;
    }

    /// <summary>detect_flash_from_frame_stats: the frame after a flash looks more like the frame before it.</summary>
    private bool IsFlash(int frame)
    {
        if (!HasStats(frame)) return false;
        ref var s = ref TwoPass.Stats[frame];
        return s.SrCodedError < s.CodedError || (s.PcntSecondRef > s.PcntInter && s.PcntSecondRef >= 0.5);
    }

    // --- boosts ---

    /// <summary>calc_frame_boost.</summary>
    private double FrameBoost(in Vp9FirstPassStats s, int qindex, double inOut)
    {
        double q = Cm.QIndexToQ(qindex), correction = Math.Min(0.5 + q * 0.015, 1.5);
        double boost = TwoPass.ErrPerMb * ActiveArea(s) / NotZero(s.CodedError);
        if (inOut > 0.0) boost += boost * (inOut * 2.0);
        boost *= correction;
        return Math.Min(boost, TwoPass.GfFrameMaxBoost * correction);
    }

    /// <summary>calc_kf_frame_boost.</summary>
    private double KeyFrameBoost(in Vp9FirstPassStats s, ref double srSum, double zmFactor)
    {
        double q = Cm.QIndexToQ(Rc.AvgFrameQIndex[InterFrame]), correction = Math.Min(0.50 + q * 0.015, 2.00);
        double boost = TwoPass.KfErrPerMb * ActiveArea(s) / NotZero(s.CodedError + srSum);
        srSum = Math.Max(0.0, srSum + (s.SrCodedError - s.CodedError));
        boost = (boost + TwoPass.KfFrameMinBoost) * correction;
        double max = Cm.CurrentVideoFrame == 0 ? TwoPass.KfFrameMaxBoostFirst : TwoPass.KfFrameMaxBoostSubs;
        return Math.Min(boost, max * (zmFactor * correction));
    }

    /// <summary>compute_arf_boost: how much better the hidden reference should be, from the frames before and after it.</summary>
    private int ArfBoost(int arf, int forward, int backward, int qindex)
    {
        int boost = (int)Sum(0, 1, forward) + (int)Sum(-1, -1, backward);
        return Math.Max(Math.Max(boost, (backward + forward) * 40), MinArfGfBoost);

        double Sum(int first, int step, int count)
        {
            double score = 0, decay = 1.0;
            var motion = default(MotionSums);
            for (int n = 0, i = arf + first; n < count && HasStats(i); n++, i += step)
            {
                ref var s = ref TwoPass.Stats[i];
                motion.Add(s);
                if (!IsFlash(i) && !IsFlash(i + 1)) decay = Math.Max(decay * PredictionDecay(s), 0.01);
                score += decay * FrameBoost(s, qindex, motion.InOut);
            }
            return score;
        }
    }

    /// <summary>calculate_section_intra_ratio.</summary>
    private uint SectionIntraRatio(int from, int length)
    {
        double intra = 0, coded = 0;
        for (int i = from; i < StatFrames && i < from + length; i++)
        {
            intra += TwoPass.Stats[i].IntraError;
            coded += TwoPass.Stats[i].CodedError;
        }
        return (uint)(int)(intra / NotZero(coded));
    }

    /// <summary>calculate_total_gf_group_bits.</summary>
    private long GroupBits(double groupError)
    {
        var tp = TwoPass;
        int max = MaxFrameBits(), pending = Rc.SourceAltRefPending ? 1 : 0, frames = Rc.BaselineGfInterval + pending - (Cm.IntraOnlyFrame || Rc.SourceAltRefActive ? 1 : 0);
        long bits = 0;
        if (tp.KfGroupBits > 0 && tp.KfGroupErrorLeft > 0.0)
        {
            int interval = Rc.FramesSinceKey + Rc.FramesToKey, distance = Rc.FramesToKey - (Rc.BaselineGfInterval + pending);
            bits = (long)(tp.KfGroupBits * (groupError / tp.KfGroupErrorLeft));
            // earlier groups get a little more than their share
            bits += (long)((double)distance / interval * Rc.AvgFrameBandwidth * (Rc.BaselineGfInterval / 16.0));
        }
        bits = bits < 0 ? 0 : Math.Min(bits, tp.KfGroupBits);
        return Math.Min(bits, (long)max * frames);
    }

    /// <summary>calculate_boost_bits.</summary>
    private static int BoostBits(int frames, int boost, long groupBits)
    {
        if (boost == 0 || groupBits <= 0 || frames < 0) return 0;
        int chunks = frames * NormalBoost + boost;
        if (boost > 1023)
        {
            int divisor = boost >> 10;
            boost /= divisor;
            chunks /= divisor;
        }
        return Math.Max((int)(boost * groupBits / chunks), 0);
    }

    // --- golden frame groups ---

    /// <summary>find_arf_order: puts hidden references in the middle of a range of frames, then in the middle of its halves.</summary>
    private void FindArfOrder(ref int index, int depth, int start, int end)
    {
        var gf = TwoPass.GfGroup;
        if (end - start < 2 || depth > gf.AllowedMaxLayerDepth)
        {
            for (int i = start; i <= end; i++, index++)
            {
                gf.Set(index, UpdateType.Last, RateLevel.InterNormal, depth, 0, i);
                gf.GfuBoost[index] = NormalBoost;
            }
            gf.MaxLayerDepth = Math.Max(gf.MaxLayerDepth, depth);
            return;
        }
        int mid = (start + end + 1) >> 1;
        gf.Set(index, UpdateType.AltRef, RateLevel.GfArfLow, depth, mid - start, mid);
        // C reads the statistics up to this frame, which stops at their end
        int arf = Math.Min(TwoPass.StatsIn + mid + 1, StatFrames);
        gf.GfuBoost[index] = Math.Max(MinArfGfBoost, ArfBoost(arf, end - mid + 1, mid - start, Rc.AvgFrameQIndex[InterFrame]) >> depth);
        index++;
        FindArfOrder(ref index, depth + 1, start, mid - 1);
        gf.Set(index++, UpdateType.UseBuffer, RateLevel.InterNormal, depth, 0, mid);
        FindArfOrder(ref index, depth + 1, mid + 1, end);
    }

    /// <summary>set_gf_overlay_frame_type.</summary>
    private void SetGoldenOrOverlay(int index, bool altRefActive)
    {
        var gf = TwoPass.GfGroup;
        gf.Update[index] = altRefActive ? (byte)UpdateType.Overlay : (byte)UpdateType.Golden;
        gf.RateLevel[index] = altRefActive ? (byte)RateLevel.InterNormal : (byte)RateLevel.GfArfStd;
        gf.LayerDepth[index] = altRefActive ? (byte)(GfGroup.MaxArfLayers - 1) : (byte)0;
        if (altRefActive) gf.GfuBoost[index] = NormalBoost;
    }

    /// <summary>define_gf_group_structure.</summary>
    private void DefineGroupStructure()
    {
        var gf = TwoPass.GfGroup;
        bool key = Cm.FrameType == KeyFrame, pending = Rc.SourceAltRefPending;
        int index = 1, depth = 1, interval = Rc.BaselineGfInterval;
        gf.FrameStart = Cm.CurrentVideoFrame;
        gf.FrameEnd = gf.FrameStart + interval;
        gf.MaxLayerDepth = gf.AllowedMaxLayerDepth = 0;
        if (!key) SetGoldenOrOverlay(0, Rc.SourceAltRefActive);
        if (pending)
        {
            gf.Set(index++, UpdateType.AltRef, RateLevel.GfArfStd, depth++, interval - 1, interval);
            gf.MaxLayerDepth = 1;
            gf.AllowedMaxLayerDepth = Oxcf.EnableAutoArf;
        }
        FindArfOrder(ref index, depth, 1, interval - (key || pending ? 1 : 0));
        SetGoldenOrOverlay(index, pending);
        gf.ArfSrcOffset[index] = 0;
        gf.FrameGopIndex[index] = (byte)interval;
        gf.GroupSize = index;
    }

    /// <summary>allocate_gf_group_bits.</summary>
    private void AllocateGroupBits(long bits, int arfBits)
    {
        var tp = TwoPass;
        var gf = tp.GfGroup;
        bool key = Cm.FrameType == KeyFrame, pending = Rc.SourceAltRefPending;
        int max = MaxFrameBits(), index = 1, interval = Rc.BaselineGfInterval;
        if (!key) gf.BitAllocation[0] = Rc.SourceAltRefActive ? 0 : arfBits;
        if (pending || !key) bits -= arfBits;
        if (pending) gf.BitAllocation[index++] = arfBits;
        int mid = index + (interval >> 1) - 1, normal = interval - 1, each = Each(normal);
        gf.GfuBoost[1] = Rc.GfuBoost;
        if (MultiLayerArf)
        {
            Span<int> depthBits = stackalloc int[GfGroup.MaxArfLayers], depthCount = stackalloc int[GfGroup.MaxArfLayers], depthBoost = stackalloc int[GfGroup.MaxArfLayers];
            depthBits.Clear();
            depthCount.Clear();
            depthBoost.Clear();
            int arfs = 1;
            for (int i = 0; i < gf.GroupSize; i++)
            {
                if (gf.Update[i] != UpdateType.AltRef) continue;
                depthBoost[gf.LayerDepth[i]] += gf.GfuBoost[i];
                depthCount[gf.LayerDepth[i]]++;
            }
            for (int d = 2; d < GfGroup.MaxArfLayers && depthBoost[d] != 0; d++)
            {
                depthBits[d] = BoostBits(interval - arfs - depthCount[d], depthBoost[d], bits);
                bits -= depthBits[d];
                arfs += depthCount[d];
            }
            int target = Limit(Each(normal - (arfs - 1)));
            for (; index < gf.GroupSize; index++)
            {
                int d = gf.LayerDepth[index];
                gf.BitAllocation[index] = gf.Update[index] switch
                {
                    UpdateType.AltRef => (int)((long)depthBits[d] * gf.GfuBoost[index] / depthBoost[d]),
                    UpdateType.UseBuffer => 0,
                    _ => target,
                };
            }
            gf.BitAllocation[index] = 0;
            return;
        }
        double average = 1.0, total = 1.0;
        bool corpus = Oxcf.VbrCorpusComplexity != 0;
        if (corpus)
        {
            average = DistributionError();
            if (normal != 0) total = 0;
            for (int i = tp.StatsIn; i < StatFrames && i < tp.StatsIn + normal; i++) total += NormalizedScore(tp.Stats[i], average);
        }
        int reduction = 0;
        for (int i = 0; i < normal && tp.StatsIn < StatFrames; i++)
        {
            ref var s = ref tp.Stats[tp.StatsIn++];
            if (corpus) each = (int)(bits * (NormalizedScore(s, average) / total));
            int target = each;
            if (i == normal - 1 && i >= 1)
            {
                reduction = each / 16;
                target -= reduction;
            }
            gf.BitAllocation[index++] = Limit(target);
        }
        // the middle frame gets what the last one lost
        gf.BitAllocation[mid] += reduction;

        int Each(int frames) => frames > 1 ? (int)(bits / frames) : (int)bits;
        int Limit(int v) => ClampLikeC(v, 0, Math.Min(max, (int)bits));
    }

    /// <summary>clamp of C, which allows a maximum below the minimum.</summary>
    private static int ClampLikeC(int v, int min, int max) => v < min ? min : v > max ? max : v;

    /// <summary>adjust_group_arnr_filter.</summary>
    private static int ArnrAdjustment(double noise, double inter, double motion)
    {
        int r = noise < 150 ? noise < 75 ? -2 : -1 : noise > 250 ? 1 : 0;
        return inter - motion > 0.50 ? r + 1 : r;
    }

    /// <summary>get_active_gf_inverval_range.</summary>
    private (int Min, int Max) GroupIntervalRange(int arfOrKey, int first)
    {
        int maxQ = (int)Cm.QIndexToQ(TwoPass.ActiveWorstQuality), term = first == 0 ? maxQ / 32 : (int)(Cm.QIndexToQ(Rc.LastBoostedQIndex) / 6);
        int min = Math.Min(Rc.MinGfInterval + arfOrKey + Math.Min(2, maxQ / 200), Rc.MaxGfInterval + arfOrKey), max = 11 + arfOrKey + Math.Min(5, term) | 1;
        max = max < min ? min : Math.Min(max, Rc.MaxGfInterval + arfOrKey);
        if (max <= Rc.FramesToKey && max >= Rc.FramesToKey - Rc.MinGfInterval) max = Rc.FramesToKey / 2;
        return (min, Math.Max(max, min));
    }

    /// <summary>get_gop_coding_frame_num: how many frames the next group has.</summary>
    private int GroupFrames(out bool altRef, int first, int min, int max, double intraFactor)
    {
        double decay = 1.00, srSum = 0, zeroMotion = 1.0, ratioLimit = (Cm.Height + Cm.Width) / 4.0;
        var motion = default(MotionSums);
        int n = 0;
        altRef = true;
        while (n < Rc.StaticSceneMaxGfInterval && n < Rc.FramesToKey)
        {
            n++;
            if (!HasStats(first + n)) break;
            ref var next = ref TwoPass.Stats[first + n];
            bool flash = IsFlash(first + n + 1);
            motion.Add(next);
            if (Rc.FramesSinceKey + n - 1 > 1) zeroMotion = Math.Min(zeroMotion, ZeroMotionFactor(next));
            if (!flash)
            {
                double last = decay;
                decay = PredictionDecay(next);
                if (n > Rc.MinGfInterval && decay >= 0.999 && last < 0.9 && BecomesStill(first + n, 5))
                {
                    altRef = false;
                    break;
                }
                srSum += n == 1 ? next.CodedError : next.SrCodedError - next.CodedError;
            }
            if (n >= max && (zeroMotion < 0.995 || Rc.SourceAltRefActive)) break;
            if (n >= min && Rc.FramesToKey - n >= Rc.MinGfInterval && (n & 1) != 0 && !flash
                && (motion.RatioSum > ratioLimit || motion.AbsInOutSum > 4.0 || srSum > intraFactor * next.IntraError)) break;
        }
        altRef = altRef && zeroMotion < 0.995 && n < Oxcf.LagInFrames && n >= Rc.MinGfInterval;
        return n;
    }

    /// <summary>define_gf_group.</summary>
    private void DefineGroup(int first)
    {
        var tp = TwoPass;
        ref var rc = ref Rc;
        var gf = tp.GfGroup;
        int start = tp.StatsIn;
        bool key = Cm.IntraOnlyFrame, lossless = Oxcf.IsLossless;
        int arfOrKey = key || rc.SourceAltRefActive ? 1 : 0;
        if (!key) gf.Clear();
        var (min, max) = GroupIntervalRange(arfOrKey, first);
        double intraFactor = 1.0;
        if (MultiLayerArf) intraFactor = 1.0 + 0.25 * Math.Min(Oxcf.EnableAutoArf, max > 0 ? System.Numerics.BitOperations.Log2((uint)max) + 1 : 0);
        int n = GroupFrames(out bool altRef, first, min, max, intraFactor), qindex = rc.AvgFrameQIndex[InterFrame];
        altRef &= IsAltRefEnabled;
        rc.ConstrainedGfGroup = n >= rc.FramesToKey;
        if (altRef)
        {
            int forward = rc.FramesToKey - n >= n - 1 ? n - 1 : Math.Max(0, rc.FramesToKey - n);
            rc.GfuBoost = ArfBoost(Math.Min(first + n + 1, StatFrames), forward, n - 1, qindex);
        }
        else rc.GfuBoost = Math.Min((int)tp.GfMaxTotalBoost, ArfBoost(Math.Min(first + 1, StatFrames), n - 1, 0, qindex));
        rc.SourceAltRefPending = altRef;

        rc.ArfActiveBestQualityAdjustmentFactor = 1.0;
        rc.ArfIncreaseActiveBestQuality = 0;
        if (!lossless)
        {
            const double last = 0.2;
            if (rc.FramesSinceKey >= rc.FramesToKey)
            {
                // the last groups of a key frame group get less, the first ones more
                rc.ArfActiveBestQualityAdjustmentFactor = last + (1.0 - last) * (rc.FramesToKey - n) / Math.Max(1, (rc.FramesToKey + rc.FramesSinceKey) / 2 - n);
                rc.ArfIncreaseActiveBestQuality = 1;
            }
            else if (rc.FramesToKey - n > 0)
            {
                rc.ArfActiveBestQualityAdjustmentFactor = last + (1.0 - last) * (rc.FramesSinceKey + n) / Math.Max(1, (rc.FramesToKey + rc.FramesSinceKey) / 2 + n);
                rc.ArfIncreaseActiveBestQuality = -1;
            }
        }
        rc.GfuBoost = Math.Min(rc.GfuBoost, n * 200);
        if (Oxcf.AqMode == AqMode.Perceptual) rc.GfuBoost = Math.Min(rc.GfuBoost, MinArfGfBoost);
        rc.BaselineGfInterval = n - (altRef ? 1 : 0);
        bool flash = altRef && IsFlash(start + rc.BaselineGfInterval);

        double average = DistributionError(), error = 0, raw = 0, noise = 0, skip = 0, inactive = 0, inter = 0, motion = 0;
        for (int i = first + arfOrKey; i < first + n && HasStats(i); i++)
        {
            ref var s = ref tp.Stats[i];
            error += NormalizedScore(s, average);
            raw += s.CodedError;
            noise += s.FrameNoiseEnergy;
            skip += s.IntraSkipPct;
            inactive += s.InactiveZoneRows;
            inter += s.PcntInter;
            motion += s.PcntMotion;
        }
        long bits = GroupBits(error);
        int frames = rc.BaselineGfInterval + (altRef ? 1 : 0) - arfOrKey;
        gf.GroupNoiseEnergy = frames > 0 ? (int)(noise / frames) : 0;
        if (Oxcf.RcMode != RateControlMode.Q && rc.BaselineGfInterval > 1)
        {
            int q = TwoPassWorstQuality(raw / frames, skip / frames + inactive * 2 / (frames * (double)Cm.MbRows), noise / frames, (int)(bits / frames));
            tp.ActiveWorstQuality = (int)((q + tp.ActiveWorstQuality * (tp.ActiveWqFactor - 1)) / tp.ActiveWqFactor);
        }
        tp.ArnrStrengthAdjustment = rc.BaselineGfInterval > 1 ? ArnrAdjustment(noise / frames, inter / frames, motion / frames) : 0;
        int arfBits = BoostBits(rc.BaselineGfInterval - 1, rc.GfuBoost, bits);
        tp.KfGroupErrorLeft -= error;
        DefineGroupStructure();
        AllocateGroupBits(bits, arfBits);
        tp.StatsIn = start;
        tp.SectionIntraRating = SectionIntraRatio(start, rc.BaselineGfInterval);
        tp.RollingArfGroupTargetBits = tp.RollingArfGroupActualBits = 0;
        rc.PreserveArfAsGld = rc.PreserveNextArfAsGld;
        rc.PreserveNextArfAsGld = !lossless && !UseSvc && Oxcf.AqMode == AqMode.None && MultiLayerArf && !flash;
    }

    // --- key frames ---

    /// <summary>slide_transition and intra_step_transition.</summary>
    private static bool IsTransition(in Vp9FirstPassStats s, in Vp9FirstPassStats last, in Vp9FirstPassStats next)
    {
        if (s.IntraError < s.CodedError * 1.5 && s.CodedError > last.CodedError * 5.0 && s.CodedError > next.CodedError * 5.0) return true;
        double lastIntra = 1.0 - last.PcntInter, intra = 1.0 - s.PcntInter, nextIntra = 1.0 - next.PcntInter, modified = intra + s.PcntNeutral;
        double lastRatio = last.IntraError / NotZero(last.CodedError), ratio = s.IntraError / NotZero(s.CodedError), nextRatio = next.IntraError / NotZero(next.CodedError);
        return (ratio < 2.0 && lastRatio > 2.25 && nextRatio > 2.25 && intra > 3 * lastIntra && intra > 3 * nextIntra && (intra > 0.075 || modified > 0.85))
            || (ratio < 1.25 && modified > 0.85 && ratio < lastRatio * 0.9 && ratio < nextRatio * 0.9);
    }

    /// <summary>test_candidate_kf.</summary>
    private bool IsKeyFrameCandidate(int frame)
    {
        var stats = TwoPass.Stats;
        ref var last = ref stats[frame - 1];
        ref var s = ref stats[frame];
        ref var next = ref stats[frame + 1];
        double intra = 1.0 - s.PcntInter;
        if (IsFlash(frame) || IsFlash(frame + 1) || s.PcntSecondRef >= 0.2) return false;
        if (!(s.PcntInter < 0.05 || IsTransition(s, last, next)
            || (s.CodedError > next.CodedError * 1.2 && s.CodedError > last.CodedError * 1.2 && intra > 0.25 && intra + s.PcntNeutral > 0.5 && s.IntraError / NotZero(s.CodedError) < 2.5)))
            return false;
        // the frames that follow must be predictable from the key frame
        double score = 0, before = 0, decay = 1.0;
        int i = 0;
        for (; i < 16; i++)
        {
            ref var f = ref stats[frame + 1 + i];
            double ratio = Math.Min(12.5 * f.IntraError / NotZero(f.CodedError), 128.0);
            decay *= f.PcntInter > 0.85 ? f.PcntInter : (0.85 + f.PcntInter) / 2.0;
            score += decay * ratio;
            if (f.PcntInter < 0.05 || ratio < 1.5 || (f.PcntInter - f.PcntNeutral < 0.20 && ratio < 3.0) || score - before < 3.0 || f.IntraError < 0.5) break;
            before = score;
            if (frame + 1 + i == StatFrames - 1) break;
        }
        return score > 30.0 && i > 3;
    }

    /// <summary>vp9_get_frames_to_next_key.</summary>
    private int FramesToNextKey(int key)
    {
        int max = Math.Min(StatFrames - key, Oxcf.KeyFreq);
        if (!Oxcf.AutoKey) return max;
        Span<double> recent = stackalloc double[8];
        recent.Fill(1.0);
        int n = 1;
        for (; n < max; n++)
        {
            if (key + n + 1 >= StatFrames) continue;
            if (IsKeyFrameCandidate(key + n)) break;
            double decay = PredictionDecay(TwoPass.Stats[key + n + 1]), product = 1.0;
            recent[(n - 1) % recent.Length] = decay;
            foreach (double d in recent) product *= d;
            // a transition from motion to a still picture
            if (n - 1 > Rc.MinGfInterval && decay >= 0.999 && product < 0.9 && BecomesStill(key + n, Oxcf.KeyFreq - (n - 1))) break;
        }
        return n;
    }

    /// <summary>find_next_key_frame: the length of the group of the key frame that is coded now, and its bits.</summary>
    private void FindNextKeyFrame(int key)
    {
        var tp = TwoPass;
        ref var rc = ref Rc;
        var gf = tp.GfGroup;
        int start = tp.StatsIn;
        ref var keyStats = ref tp.Stats[key];
        double average = DistributionError(), zeroMotion = 1.0;
        Cm.FrameType = KeyFrame;
        rc.FramesSinceKey = 0;
        gf.Clear();
        rc.ThisKeyFrameForced = rc.NextKeyFrameForced;
        rc.SourceAltRefActive = false;
        rc.FramesTillGfUpdateDue = 0;
        double keyError = NormalizedScore(keyStats, average), groupError = 0;
        rc.FramesToKey = FramesToNextKey(key);
        rc.NextKeyFrameForced = rc.FramesToKey >= Oxcf.KeyFreq;
        for (int i = 0; i < rc.FramesToKey; i++) groupError += NormalizedScore(tp.Stats[key + i], average);
        tp.KfGroupBits = 0;
        if (tp.BitsLeft > 0 && tp.NormalizedScoreLeft > 0.0)
            tp.KfGroupBits = Math.Max(0, Math.Min((long)(tp.BitsLeft * (groupError / tp.NormalizedScoreLeft)), (long)MaxFrameBits() * rc.FramesToKey));

        int scan = 32, end = Math.Min(StatFrames, start + Math.Min(48, rc.FramesToKey - 1)), frames = Math.Max(end - start, 0);
        double still = 0, predictable = 0, boost = 0, srSum = 0, inOut = 0;
        for (int i = start; i < end; i++)
        {
            ref var s = ref tp.Stats[i];
            still += s.PcntInter - s.PcntMotion;
            predictable += 1 - s.CodedError / s.IntraError;
        }
        if (frames >= 32) scan = Math.Max(Math.Min((int)Math.Max(64 * (still / frames) - 16, 160 * (predictable / frames) - 112), 48), 32);
        for (int i = 0; i < rc.FramesToKey - 1 && start + i < StatFrames; i++)
        {
            ref var s = ref tp.Stats[start + i];
            if (i > scan && zeroMotion < 0.99) break;
            zeroMotion = i > 0 ? Math.Min(zeroMotion, ZeroMotionFactor(s)) : s.PcntInter - s.PcntMotion;
            if (i < 2) srSum = 0.0;
            double b = KeyFrameBoost(s, ref srSum, 0.75 + zeroMotion / 2.0);
            boost += b;
            inOut += Math.Abs(s.MvInOutCount * s.PcntMotion);
            if (b < 25.00 || inOut > 6.0 || srSum > keyStats.IntraError * 1.50) break;
        }
        tp.KfZeroMotionPct = (int)(zeroMotion * 100.0);
        tp.KeyFrameSectionIntraRating = SectionIntraRatio(start, rc.FramesToKey);
        if (zeroMotion > 0.99 && rc.FramesToKey > 8) rc.KfBoost = (int)tp.KfMaxTotalBoost;
        else rc.KfBoost = Math.Min(Math.Max(Math.Max((int)boost, rc.FramesToKey * 3), 300), (int)tp.KfMaxTotalBoost);
        int bits = BoostBits(rc.FramesToKey - 1, rc.KfBoost, tp.KfGroupBits);
        // without frames to the next key frame (-g 0) that is 0 * infinity, which x86 converts to the smallest number
        double share = (tp.KfGroupBits - bits) * (keyError / groupError);
        bits += double.IsNaN(share) ? int.MinValue : (int)share;
        bits = Math.Min(bits, (int)Math.Clamp(tp.KfGroupBits - (rc.FramesToKey - 1) * FrameOverheadBits, 0, int.MaxValue));
        tp.KfGroupBits -= bits;
        gf.Set(0, UpdateType.Key, RateLevel.KfStd, 0, 0, 0);
        gf.BitAllocation[0] = bits;
        tp.KfGroupErrorLeft = groupError - keyError;
        tp.NormalizedScoreLeft -= groupError;
    }

    // --- the next frame ---

    /// <summary>vp9_init_vizier_params without parameters from outside.</summary>
    private void InitTwoPassParameters()
    {
        var tp = TwoPass;
        int area = Cm.Width * Cm.Height;
        tp.ActiveWqFactor = 4.0;
        tp.ErrPerMb = 12500.0;
        tp.SrDefaultDecayLimit = 0.75;
        tp.SrDiffFactor = 1.0;
        tp.GfFrameMaxBoost = tp.KfFrameMaxBoostFirst = tp.KfFrameMaxBoostSubs = 96.0;
        tp.GfMaxTotalBoost = GfMaxTotalBoost;
        tp.KfFrameMinBoost = 40.0;
        tp.KfMaxTotalBoost = KfMaxTotalBoost;
        tp.ZmFactor = 0.5;
        tp.KfErrPerMb = area < 1280 * 720 ? 2000.0 : area < 1920 * 1080 ? 500.0 : 250.0;
    }

    private void SetEnergy(in Vp9FirstPassStats s)
    {
        TwoPass.MbAvEnergy = Math.Log(s.IntraError * 256.0 + 1.0);
        TwoPass.MbSmoothPct = s.IntraSmoothPct;
    }

    /// <summary>vp9_rc_get_second_pass_params: type, references and bits of the next frame.</summary>
    private void GetSecondPassParameters()
    {
        var tp = TwoPass;
        ref var rc = ref Rc;
        var gf = tp.GfGroup;
        int frame = Cm.CurrentVideoFrame;
        if (frame == 0) InitTwoPassParameters();
        if (gf.Update[gf.Index] == UpdateType.AltRef)
        {
            ConfigureBufferUpdates(gf.Index);
            rc.BaseFrameTarget = ClampInterTarget(gf.BitAllocation[gf.Index]);
            Cm.FrameType = InterFrame;
            SetEnergy(tp.Stats[Math.Min(frame + gf.ArfSrcOffset[gf.Index], StatFrames)]);
            return;
        }
        if (Oxcf.RcMode == RateControlMode.Q) tp.ActiveWorstQuality = Oxcf.CqLevel;
        else if (frame == 0)
        {
            ref var left = ref tp.TotalLeftStats;
            long bandwidth = Math.Min(tp.BitsLeft / (int)tp.TotalStats.Count, int.MaxValue);
            int q = TwoPassWorstQuality(left.CodedError / left.Count, left.IntraSkipPct / left.Count + left.InactiveZoneRows * 2 / (Cm.MbRows * left.Count),
                left.FrameNoiseEnergy / left.Count, (int)bandwidth);
            tp.ActiveWorstQuality = tp.BaselineActiveWorstQuality = q;
            rc.NiAvQi = rc.LastQ[InterFrame] = rc.AvgFrameQIndex[InterFrame] = q;
            rc.AvgQ = Cm.QIndexToQ(q);
            rc.LastQ[KeyFrame] = rc.AvgFrameQIndex[KeyFrame] = (q + Oxcf.BestAllowedQ) / 2;
        }
        if (tp.StatsIn >= StatFrames) return;
        ref var s = ref tp.Stats[tp.StatsIn++];
        // pictures with many flat blocks are graphics
        tp.IsGraphics = s.IntraSkipPct >= 0.15;
        if (rc.FramesToKey == 0 || ForceKeyFrame) FindNextKeyFrame(frame);
        else Cm.FrameType = InterFrame;
        if (rc.FramesTillGfUpdateDue == 0)
        {
            DefineGroup(frame);
            rc.FramesTillGfUpdateDue = rc.BaselineGfInterval;
        }
        ConfigureBufferUpdates(gf.Index);
        rc.BaseFrameTarget = gf.BitAllocation[gf.Index];
        SetEnergy(s);
        tp.TotalLeftStats.Add(s, -1);
    }

    /// <summary>vp9_twopass_postencode_update.</summary>
    private void UpdateTwoPassAfter()
    {
        var tp = TwoPass;
        ref var rc = ref Rc;
        int used = rc.BaseFrameTarget;
        rc.VbrBitsOffTarget += used - rc.ProjectedFrameSize;
        tp.BitsLeft = Math.Max(tp.BitsLeft - used, 0);
        tp.RollingArfGroupTargetBits += rc.ThisFrameTarget;
        tp.RollingArfGroupActualBits += rc.ProjectedFrameSize;
        rc.RateErrorEstimate = rc.TotalActualBits != 0 ? Math.Clamp((int)(rc.VbrBitsOffTarget * 100 / rc.TotalActualBits), -100, 100) : 0;
        if (Cm.FrameType != KeyFrame)
        {
            tp.KfGroupBits -= used;
            tp.LastKfGroupZeroMotionPct = tp.KfZeroMotionPct;
        }
        tp.KfGroupBits = Math.Max(tp.KfGroupBits, 0);
        tp.GfGroup.Index++;
        if (Oxcf.RcMode == RateControlMode.Q || rc.IsSrcFrameAltRef) return;
        int maxLimit = rc.WorstQuality - tp.ActiveWorstQuality, minLimit = Oxcf.RcMode == RateControlMode.Cq ? 20 : 48, aqMin = 0, aqMax = 0;
        if (Oxcf.AqMode is not (AqMode.None or AqMode.Psnr or AqMode.Perceptual))
        {
            int offset = Cm.Seg.AqAvOffset;
            if (offset < 0) aqMax = Math.Min(maxLimit, -offset);
            else aqMin = Math.Min(minLimit, offset);
        }
        if (rc.RateErrorEstimate > Oxcf.UnderShootPct)
        {
            tp.ExtendMaxQ--;
            if (rc.RollingTargetBits >= rc.RollingActualBits) tp.ExtendMinQ++;
        }
        else if (rc.RateErrorEstimate < -Oxcf.OverShootPct)
        {
            tp.ExtendMinQ--;
            if (rc.RollingTargetBits < rc.RollingActualBits) tp.ExtendMaxQ++;
        }
        else
        {
            if (rc.ProjectedFrameSize > 2 * rc.BaseFrameTarget && rc.ProjectedFrameSize > 2 * rc.AvgFrameBandwidth) tp.ExtendMaxQ++;
            if (rc.RollingTargetBits < rc.RollingActualBits) tp.ExtendMinQ--;
            else if (rc.RollingTargetBits > rc.RollingActualBits) tp.ExtendMaxQ--;
        }
        tp.ExtendMinQ = ClampLikeC(tp.ExtendMinQ, aqMin, minLimit);
        tp.ExtendMaxQ = ClampLikeC(tp.ExtendMaxQ, aqMax, maxLimit);
        if (IsKfGfArf) return;
        int thresh = rc.BaseFrameTarget / 2;
        if (rc.ProjectedFrameSize < thresh)
        {
            rc.VbrBitsOffTargetFast = Math.Min(rc.VbrBitsOffTargetFast + (thresh - rc.ProjectedFrameSize), 4 * (long)rc.AvgFrameBandwidth);
            if (rc.AvgFrameBandwidth != 0) tp.ExtendMinQFast = (int)(rc.VbrBitsOffTargetFast * 8 / rc.AvgFrameBandwidth);
            tp.ExtendMinQFast = Math.Min(tp.ExtendMinQFast, minLimit - tp.ExtendMinQ);
        }
        else tp.ExtendMinQFast = rc.VbrBitsOffTargetFast != 0 ? Math.Min(tp.ExtendMinQFast, minLimit - tp.ExtendMinQ) : 0;
    }
}
