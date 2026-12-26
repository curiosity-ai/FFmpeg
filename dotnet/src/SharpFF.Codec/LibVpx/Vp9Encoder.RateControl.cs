// Port of libvpx vp9/encoder/vp9_ratectrl.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using SharpFF.Util;
using static SharpFF.Codec.LibVpx.Vp9Const;

namespace SharpFF.Codec.LibVpx;

/// <summary>
/// Rate control: the size a frame should have, and the quantizer that gives this size. Floating point operations are done in the order of the C code, since the
/// results decide about every bit of the stream.
/// </summary>
internal sealed partial class Vp9Encoder
{
    public const int FrameOverheadBits = 200, StaticKfGroupThresh = 99;
    private const int DefaultKfBoost = 2000, DefaultGfBoost = 2000, MinGfIntervalDefault = 4, MaxGfIntervalDefault = 16, FixedGfInterval = 8;
    private const int MaxMbRate = 250, MaxRate1080p = 4000000, StaticMotionThresh = 95;
    private const double MinBpbFactor = 0.005, MaxBpbFactor = 50;

    /// <summary>The state of the frame's temporal layer.</summary>
    public Vp9RateState Rc;
    private MinQTables _minQ = null!;

    /// <summary>The lowest quantizer to use, if the active worst one is the index: for frames with high or low motion, and golden and other frames.</summary>
    private sealed class MinQTables
    {
        public readonly int[] KfLow = new int[QIndexRange], KfHigh = new int[QIndexRange], GfLow = new int[QIndexRange], GfHigh = new int[QIndexRange], Inter = new int[QIndexRange];
        private static readonly MinQTables?[] Cache = new MinQTables?[3];

        private MinQTables(Vp9Common cm)
        {
            for (int i = 0; i < QIndexRange; i++)
            {
                double q = cm.QIndexToQ(i);
                KfLow[i] = Get(cm, q, 0.000001, -0.0004, 0.150);
                KfHigh[i] = Get(cm, q, 0.0000021, -0.00125, 0.45);
                GfLow[i] = Get(cm, q, 0.0000015, -0.0009, 0.30);
                Inter[i] = Get(cm, q, 0.00000271, -0.00113, 0.70);
                GfHigh[i] = Get(cm, q, 0.0000021, -0.00125, 0.55);
            }
        }

        private static int Get(Vp9Common cm, double max, double x3, double x2, double x1)
        {
            double target = Math.Min(((x3 * max + x2) * max + x1) * max, max);
            if (target <= 2.0) return 0;
            for (int i = 0; i < QIndexRange; i++)
                if (target <= cm.QIndexToQ(i)) return i;
            return QIndexRange - 1;
        }

        public static MinQTables For(Vp9Common cm) => Cache[cm.BitDepth / 2 - 4] ??= new MinQTables(cm);
    }

    internal static int Saturate(double v) => v >= int.MaxValue ? int.MaxValue : v <= int.MinValue ? int.MinValue : (int)v;
    internal static double Round(double v) => Math.Round(v, MidpointRounding.AwayFromZero);

    // --- bits for a quantizer ---

    /// <summary>vp9_rc_bits_per_mb: bits of a macroblock, times 512.</summary>
    public int BitsPerMb(int frameType, int q, double factor)
    {
        double qv = Cm.QIndexToQ(q);
        int e = frameType == KeyFrame ? 2700000 : 1800000;
        e += (int)(e * qv) >> 12;
        return (int)(e * factor / qv);
    }

    /// <summary>vp9_estimate_bits_at_q.</summary>
    public int EstimateBitsAtQ(int frameType, int q, int mbs, double factor) => Math.Max(FrameOverheadBits, (int)((ulong)((long)BitsPerMb(frameType, q, factor) * mbs) >> 9));

    /// <summary>vp9_compute_qdelta.</summary>
    private int QDelta(double start, double target)
    {
        int s = Rc.WorstQuality, t = Rc.WorstQuality;
        for (int i = Rc.BestQuality; i < Rc.WorstQuality; i++)
        {
            s = i;
            if (Cm.QIndexToQ(i) >= start) break;
        }
        for (int i = Rc.BestQuality; i < Rc.WorstQuality; i++)
        {
            t = i;
            if (Cm.QIndexToQ(i) >= target) break;
        }
        return t - s;
    }

    /// <summary>vp9_compute_qdelta_by_rate: the change of the quantizer for a multiple of the bits.</summary>
    public int QDeltaByRate(int frameType, int q, double ratio)
    {
        int bits = (int)(ratio * BitsPerMb(frameType, q, 1.0));
        for (int i = Rc.BestQuality; i < Rc.WorstQuality; i++)
            if (BitsPerMb(frameType, i, 1.0) <= bits) return i - q;
        return Rc.WorstQuality - q;
    }

    // --- target sizes ---

    /// <summary>vp9_rc_clamp_pframe_target_size.</summary>
    private int ClampInterTarget(int target)
    {
        int min = Math.Max(Rc.MinFrameBandwidth, Rc.AvgFrameBandwidth >> 5);
        if (target < min || (RefreshGoldenFrame && Rc.IsSrcFrameAltRef)) target = min;
        return Math.Min(target, Rc.MaxFrameBandwidth);
    }

    /// <summary>vp9_rc_clamp_iframe_target_size.</summary>
    private int ClampIntraTarget(int target)
    {
        if (Oxcf.RcMaxIntraBitratePct != 0) target = (int)Math.Min(target, (long)Rc.AvgFrameBandwidth * Oxcf.RcMaxIntraBitratePct / 100);
        return Math.Min(target, Rc.MaxFrameBandwidth);
    }

    /// <summary>vp9_rc_set_frame_target.</summary>
    private void SetFrameTarget(int target)
    {
        Rc.ThisFrameTarget = target;
        Rc.Sb64TargetRate = (int)Math.Min((long)target * 64 * 64 / (Cm.Width * Cm.Height), int.MaxValue);
    }

    // --- buffer ---

    /// <summary>vp9_update_buffer_level_preencode.</summary>
    private void UpdateBufferLevelBefore()
    {
        Rc.BitsOffTarget = Math.Min(Rc.BitsOffTarget + Rc.AvgFrameBandwidth, Rc.MaximumBufferSize);
        Rc.BufferLevel = Rc.BitsOffTarget;
    }

    /// <summary>vp9_update_buffer_level_svc_preencode: a frame fills the buffers of its temporal layer and of those above.</summary>
    private void UpdateLayerBufferLevelsBefore()
    {
        for (int i = Svc.TemporalLayerId; i < Svc.NumberTemporalLayers; i++)
        {
            var layer = Svc.Layers[i];
            ref var rc = ref layer.Rc;
            rc.BitsOffTarget = Math.Min(rc.BitsOffTarget + Saturate(Round(layer.TargetBandwidth / layer.Framerate)), rc.MaximumBufferSize);
            rc.BufferLevel = rc.BitsOffTarget;
            if (i == Svc.TemporalLayerId) Rc.BitsOffTarget = Rc.BufferLevel = rc.BitsOffTarget;
        }
    }

    /// <summary>update_buffer_level_postencode.</summary>
    private void UpdateBufferLevelAfter(int size)
    {
        Rc.BitsOffTarget = Math.Min(Rc.BitsOffTarget - size, Rc.MaximumBufferSize);
        if (Oxcf.Content == TuneContent.Screen && Oxcf.DropFramesWaterMark == 0) Rc.BitsOffTarget = Math.Max(Rc.BitsOffTarget, -Rc.MaximumBufferSize);
        Rc.BufferLevel = Rc.BitsOffTarget;
        if (!UseSvc) return;
        for (int i = Svc.TemporalLayerId + 1; i < Svc.NumberTemporalLayers; i++)
        {
            ref var rc = ref Svc.Layers[i].Rc;
            rc.BitsOffTarget = rc.BufferLevel = Math.Min(rc.BitsOffTarget - size, rc.MaximumBufferSize);
        }
    }

    private static int DefaultMinGfInterval(int width, int height, double framerate)
    {
        const double safe = 3840 * 2160 * 20.0;
        double factor = width * height * framerate;
        int interval = Math.Clamp((int)Round(framerate * 0.125), MinGfIntervalDefault, MaxGfIntervalDefault);
        return factor <= safe ? interval : Math.Max(interval, (int)Round(MinGfIntervalDefault * factor / safe));
    }

    private static int DefaultMaxGfInterval(double framerate, int min)
    {
        int interval = Math.Min(MaxGfIntervalDefault, (int)Round(framerate * 0.75));
        return Math.Max(interval + (interval & 1), min);
    }

    /// <summary>vp9_rc_init.</summary>
    private void InitRateControl()
    {
        var o = Oxcf;
        ref var rc = ref Rc;
        int middle = o.Pass == 0 && o.RcMode == RateControlMode.Cbr ? o.WorstAllowedQ : (o.WorstAllowedQ + o.BestAllowedQ) / 2;
        rc.AvgFrameQIndex[KeyFrame] = rc.AvgFrameQIndex[InterFrame] = middle;
        rc.LastQ[KeyFrame] = o.BestAllowedQ;
        rc.LastQ[InterFrame] = o.WorstAllowedQ;
        rc.BufferLevel = rc.BitsOffTarget = rc.StartingBufferLevel;
        rc.RollingTargetBits = rc.RollingActualBits = rc.LongRollingTargetBits = rc.LongRollingActualBits = rc.AvgFrameBandwidth;
        rc.AfRatioOnepassVbr = 10;
        rc.HighSourceSadLagIndex = -1;
        rc.FacActiveWorstInter = 150;
        rc.FacActiveWorstGf = 100;
        rc.FramesSinceKey = 8;
        rc.NiAvQi = o.WorstAllowedQ;
        rc.AvgQ = Cm.QIndexToQ(o.WorstAllowedQ);
        for (int i = 0; i < 5; i++) rc.CorrectionFactors[i] = 1.0;
        rc.MinGfInterval = o.MinGfInterval;
        rc.MaxGfInterval = o.MaxGfInterval;
        if (rc.MinGfInterval == 0) rc.MinGfInterval = DefaultMinGfInterval(o.Width, o.Height, o.InitFramerate);
        if (rc.MaxGfInterval == 0) rc.MaxGfInterval = DefaultMaxGfInterval(o.InitFramerate, rc.MinGfInterval);
        rc.BaselineGfInterval = (rc.MinGfInterval + rc.MaxGfInterval) / 2;
        rc.StaticSceneMaxGfInterval = o.Pass == 0 && o.RcMode == RateControlMode.Q ? FixedGfInterval : GfGroup.MaxStaticLength;
        rc.ArfActiveBestQualityAdjustmentFactor = 1.0;
        _minQ = MinQTables.For(Cm);
    }

    // --- dropped frames ---

    /// <summary>vp9_test_drop.</summary>
    private bool TestDrop()
    {
        int mark = Oxcf.DropFramesWaterMark;
        if (mark == 0) return false;
        if (Rc.BufferLevel < 0) return true;
        int level = (int)(mark * Rc.OptimalBufferLevel / 100);
        if (Rc.BufferLevel > level && Rc.DecimationFactor > 0) Rc.DecimationFactor--;
        else if ((Rc.BufferLevel <= level || (UseSvc && Oxcf.TargetBandwidth <= 0)) && Rc.DecimationFactor == 0) Rc.DecimationFactor = 1;
        if (Rc.DecimationFactor == 0) Rc.DecimationCount = 0;
        else if (Rc.DecimationCount > 0)
        {
            Rc.DecimationCount--;
            return true;
        }
        else Rc.DecimationCount = Rc.DecimationFactor;
        return false;
    }

    /// <summary>vp9_rc_drop_frame.</summary>
    private bool DropFrame()
    {
        if (!TestDrop()) return false;
        // vp9_rc_postencode_update_drop_frame
        Cm.CurrentVideoFrame++;
        Rc.FramesSinceKey++;
        Rc.FramesToKey--;
        Rc.Rc1Frame = Rc.Rc2Frame = 0;
        Rc.LastAvgFrameBandwidth = Rc.AvgFrameBandwidth;
        Rc.LastQ[InterFrame] = Cm.BaseQIndex;
        if (UseSvc && Rc.BufferLevel > Rc.OptimalBufferLevel) Rc.BufferLevel = Rc.BitsOffTarget = Rc.OptimalBufferLevel;
        DeadlineModePreviousFrame = Oxcf.Mode;
        ExtRefreshFrameFlagsPending = false;
        LastFrameDropped = true;
        if (UseSvc)
        {
            Svc.LastLayerDropped = true;
            Svc.IncreaseFrame();
        }
        return true;
    }

    // --- choice of the quantizer ---

    /// <summary>adjust_q_cbr: avoids that the quantizer oscillates.</summary>
    private int AdjustQCbr(int q)
    {
        if (!Rc.ResetHighSourceSad && Rc.Rc1Frame * Rc.Rc2Frame == -1 && Rc.Q1Frame != Rc.Q2Frame)
        {
            int c = Math.Clamp(q, Math.Min(Rc.Q1Frame, Rc.Q2Frame), Math.Max(Rc.Q1Frame, Rc.Q2Frame));
            q = Rc.Rc1Frame == -1 && q > c ? q + c >> 1 : c;
        }
        if (Oxcf.Content == TuneContent.Screen && Oxcf.AqMode == AqMode.CyclicRefresh) q = Cyclic!.LimitQ(q);
        return Math.Max(Math.Min(q, Rc.WorstQuality), Rc.BestQuality);
    }

    private int FrameRateLevel => Cm.IntraOnlyFrame ? RateLevel.KfStd : Oxcf.Pass == 2 ? TwoPass.GfGroup.RateLevel[TwoPass.GfGroup.Index]
        : (RefreshAltRefFrame || RefreshGoldenFrame) && !Rc.IsSrcFrameAltRef && !UseSvc && Oxcf.RcMode != RateControlMode.Cbr ? RateLevel.GfArfStd : RateLevel.InterNormal;

    private double CorrectionFactor
    {
        get => Math.Clamp(Rc.CorrectionFactors[FrameRateLevel], MinBpbFactor, MaxBpbFactor);
        set => Rc.CorrectionFactors[FrameRateLevel] = Math.Clamp(value, MinBpbFactor, MaxBpbFactor);
    }

    /// <summary>vp9_rc_update_rate_correction_factors: compares the size of a frame with the prediction.</summary>
    private void UpdateCorrectionFactors()
    {
        if (Rc.IsSrcFrameAltRef) return;
        double factor = CorrectionFactor;
        int level = TwoPass.GfGroup.RateLevel[TwoPass.GfGroup.Index], correction = 100;
        int projected = Oxcf.AqMode == AqMode.CyclicRefresh && Cm.Seg.Enabled ? Cyclic!.EstimateBitsAtQ(factor)
            : EstimateBitsAtQ(Cm.IntraOnly ? KeyFrame : Cm.FrameType, Cm.BaseQIndex, Cm.MbCount, factor);
        if (projected > FrameOverheadBits) correction = (int)(100 * (long)Rc.ProjectedFrameSize / projected);
        double limit = 1.0;
        if (!Rc.DampedAdjustment[level]) Rc.DampedAdjustment[level] = true;
        else limit = 0.25 + 0.5 * Math.Min(1, Math.Abs(Math.Log10(0.01 * correction)));
        Rc.Q2Frame = Rc.Q1Frame;
        Rc.Q1Frame = Cm.BaseQIndex;
        Rc.Rc2Frame = Rc.Rc1Frame;
        Rc.Rc1Frame = correction > 110 ? -1 : correction < 90 ? 1 : 0;
        if (Rc.Rc1Frame == -1 && Rc.Rc2Frame == 1 && correction > 1000) Rc.Rc2Frame = 0;
        if (correction > 102)
        {
            correction = (int)(100 + (correction - 100) * limit);
            factor = Math.Min(factor * correction / 100, MaxBpbFactor);
        }
        else if (correction < 99)
        {
            correction = (int)(100 - (100 - correction) * limit);
            factor = Math.Max(factor * correction / 100, MinBpbFactor);
        }
        CorrectionFactor = factor;
    }

    /// <summary>vp9_rc_regulate_q: the quantizer with the size closest to the target.</summary>
    private int RegulateQ(int targetBits, int best, int worst)
    {
        double factor = CorrectionFactor;
        int q = worst, lastError = int.MaxValue, target = (int)(((ulong)targetBits << 9) / (ulong)Cm.MbCount);
        bool cyclic = Oxcf.AqMode == AqMode.CyclicRefresh && Cyclic!.Apply;
        int type = Cm.IntraOnly ? KeyFrame : Cm.FrameType, i = best;
        do
        {
            int bits = cyclic ? Cyclic!.BitsPerMb(i, factor) : BitsPerMb(type, i, factor);
            if (bits <= target)
            {
                q = target - bits <= lastError ? i : i - 1;
                break;
            }
            lastError = bits - target;
        }
        while (++i <= worst);
        return Oxcf.RcMode == RateControlMode.Cbr ? AdjustQCbr(q) : q;
    }

    private static int ActiveQuality(int q, int boost, int low, int high, int[] lowMotion, int[] highMotion)
    {
        if (boost > high) return lowMotion[q];
        if (boost < low) return highMotion[q];
        int gap = high - low, offset = high - boost, diff = highMotion[q] - lowMotion[q];
        return lowMotion[q] + (offset * diff + (gap >> 1)) / gap;
    }

    private int KfActiveQuality(int q) => ActiveQuality(q, Rc.KfBoost, 300, 4800, _minQ.KfLow, _minQ.KfHigh);
    private int GfActiveQuality(int q) => ActiveQuality(q, MultiLayerArf ? TwoPass.GfGroup.GfuBoost[TwoPass.GfGroup.Index] : Rc.GfuBoost, 400, 2000, _minQ.GfLow, _minQ.GfHigh);

    /// <summary>A quantizer index for a factor times its quantizer, but not below the best allowed.</summary>
    private int ScaledQuality(int q, double factor)
    {
        double v = Cm.QIndexToQ(q);
        return Math.Max(q + QDelta(v, v * factor), Rc.BestQuality);
    }

    /// <summary>calc_active_worst_quality_one_pass_vbr.</summary>
    private int WorstQualityOnePassVbr()
    {
        int frame = Cm.CurrentVideoFrame, q;
        if (Cm.FrameType == KeyFrame) q = frame == 0 ? Rc.WorstQuality : Rc.LastQ[KeyFrame] << 1;
        else if (!Rc.IsSrcFrameAltRef && !UseSvc && (RefreshGoldenFrame || RefreshAltRefFrame)) q = frame == 1 ? Rc.LastQ[KeyFrame] * 5 >> 2 : Rc.LastQ[InterFrame] * Rc.FacActiveWorstGf / 100;
        else q = frame == 1 ? Rc.LastQ[KeyFrame] << 1 : Rc.AvgFrameQIndex[InterFrame] * Rc.FacActiveWorstInter / 100;
        return Math.Min(q, Rc.WorstQuality);
    }

    /// <summary>calc_active_worst_quality_one_pass_cbr: from the average quantizer and the fullness of the buffer.</summary>
    private int WorstQualityOnePassCbr()
    {
        long critical = Rc.OptimalBufferLevel >> 3;
        if (Cm.IntraOnlyFrame || Rc.ResetHighSourceSad || Rc.ForceMaxQ) return Rc.WorstQuality;
        int ambient = Cm.CurrentVideoFrame < 5 * Svc.NumberTemporalLayers ? Math.Min(Rc.AvgFrameQIndex[InterFrame], Rc.AvgFrameQIndex[KeyFrame]) : Rc.AvgFrameQIndex[InterFrame];
        int worst = Math.Min(Rc.WorstQuality, ambient * 5 >> 2), adjustment = 0;
        if (Rc.BufferLevel > Rc.OptimalBufferLevel)
        {
            int maxDown = Oxcf.Content == TuneContent.Screen ? worst >> 3 : worst / 3;
            if (maxDown == 0) return worst;
            long step = (Rc.MaximumBufferSize - Rc.OptimalBufferLevel) / maxDown;
            if (step != 0) adjustment = (int)((Rc.BufferLevel - Rc.OptimalBufferLevel) / step);
            return worst - adjustment;
        }
        if (Rc.BufferLevel <= critical) return Rc.WorstQuality;
        if (critical == 0) return worst;
        long range = Rc.OptimalBufferLevel - critical;
        if (range != 0) adjustment = (int)((Rc.WorstQuality - ambient) * (Rc.OptimalBufferLevel - Rc.BufferLevel) / range);
        return ambient + adjustment;
    }

    /// <summary>The quality of a key frame that is not the first one, from the average of the others.</summary>
    private int KeyQualityOnePass()
    {
        int q = KfActiveQuality(Rc.AvgFrameQIndex[KeyFrame]);
        double factor = Cm.Width * Cm.Height <= 352 * 288 ? 0.75 : 1.0, v = Cm.QIndexToQ(q);
        return q + QDelta(v, v * factor);
    }

    /// <summary>The end of the functions that choose a quantizer: not above the range, unless the frame has the maximum size already.</summary>
    private int RegulateWithin(int best, int worst, ref int top)
    {
        int q = RegulateQ(Rc.ThisFrameTarget, best, worst);
        if (q > top)
        {
            if (Rc.ThisFrameTarget >= Rc.MaxFrameBandwidth) top = q;
            else q = top;
        }
        return q;
    }

    /// <summary>rc_pick_q_and_bounds_one_pass_cbr.</summary>
    private int PickQOnePassCbr(out int bottom, out int top)
    {
        int worst = WorstQualityOnePassCbr(), best;
        if (!Cm.IntraOnlyFrame) best = _minQ.Inter[Math.Min(Rc.AvgFrameQIndex[Cm.CurrentVideoFrame > 1 ? InterFrame : KeyFrame], worst)];
        else if (Rc.ThisKeyFrameForced) best = ScaledQuality(Rc.LastBoostedQIndex, 0.75);
        else best = Cm.CurrentVideoFrame > 0 ? KeyQualityOnePass() : Rc.BestQuality;
        bottom = best = Math.Clamp(best, Rc.BestQuality, Rc.WorstQuality);
        top = worst = Math.Clamp(worst, best, Rc.WorstQuality);
        return Cm.IntraOnlyFrame && Rc.ThisKeyFrameForced ? Rc.LastBoostedQIndex : RegulateWithin(best, worst, ref top);
    }

    /// <summary>Constrained quality may use less than the quality level when far below the target bit rate.</summary>
    private int ReducedCqLevel(int level)
    {
        if (Oxcf.RcMode == RateControlMode.Cq && Rc.TotalTargetBits > 0)
        {
            double x = (double)Rc.TotalActualBits / Rc.TotalTargetBits;
            if (x < 0.1) level = (int)(level * x / 0.1);
        }
        return level;
    }

    private int CqLevelTwoPass()
    {
        int level = Oxcf.CqLevel;
        if (Oxcf.RcMode == RateControlMode.Cq && TwoPass.MbSmoothPct > 0.1) level = Math.Max(level - (int)((TwoPass.MbSmoothPct - 0.1) / 0.05), 0);
        return ReducedCqLevel(level);
    }

    private static ReadOnlySpan<double> ConstantQRates => [0.50, 1.0, 0.85, 1.0, 0.70, 1.0, 0.85, 1.0];

    /// <summary>rc_pick_q_and_bounds_one_pass_vbr.</summary>
    private int PickQOnePassVbr(out int bottom, out int top)
    {
        var mode = Oxcf.RcMode;
        int cq = ReducedCqLevel(Oxcf.CqLevel), worst = WorstQualityOnePassVbr(), best, q;
        bool boosted = !Rc.IsSrcFrameAltRef && (RefreshGoldenFrame || RefreshAltRefFrame);
        if (Cm.IntraOnlyFrame) best = mode == RateControlMode.Q ? ScaledQuality(cq, 0.25) : Rc.ThisKeyFrameForced ? ScaledQuality(Rc.LastBoostedQIndex, 0.75) : KeyQualityOnePass();
        else if (boosted)
        {
            q = Rc.FramesSinceKey > 1 ? Math.Min(Rc.AvgFrameQIndex[InterFrame], worst) : Rc.AvgFrameQIndex[KeyFrame];
            best = mode switch
            {
                RateControlMode.Cq => GfActiveQuality(Math.Max(q, cq)) * 15 / 16,
                RateControlMode.Q => ScaledQuality(cq, RefreshAltRefFrame ? 0.40 : 0.50),
                _ => GfActiveQuality(q),
            };
        }
        else if (mode == RateControlMode.Q) best = ScaledQuality(cq, ConstantQRates[Cm.CurrentVideoFrame % FixedGfInterval]);
        else
        {
            best = _minQ.Inter[Cm.CurrentVideoFrame > 1 ? Math.Min(Rc.AvgFrameQIndex[InterFrame], worst) : Rc.AvgFrameQIndex[KeyFrame]];
            if (mode == RateControlMode.Cq) best = Math.Max(best, cq);
        }
        bottom = best = Math.Clamp(best, Rc.BestQuality, Rc.WorstQuality);
        worst = Math.Clamp(worst, best, Rc.WorstQuality);
        int delta = 0;
        if (Cm.FrameType == KeyFrame && !Rc.ThisKeyFrameForced && Cm.CurrentVideoFrame != 0) delta = QDeltaByRate(Cm.FrameType, worst, 2.0);
        else if (boosted) delta = QDeltaByRate(Cm.FrameType, worst, 1.75);
        if (Rc.HighSourceSad && Sf.UseAltrefOnepass) delta = 0;
        top = Math.Max(worst + delta, best);
        if (mode == RateControlMode.Q) return best;
        return Cm.FrameType == KeyFrame && Rc.ThisKeyFrameForced ? Rc.LastBoostedQIndex : RegulateWithin(best, worst, ref top);
    }

    private static ReadOnlySpan<double> RateFactorDeltas => [1.00, 1.00, 1.50, 1.75, 2.00];

    /// <summary>vp9_frame_type_qdelta.</summary>
    private int FrameTypeQDelta(int level, int q) => QDeltaByRate(Cm.FrameType, q, RateFactorDeltas[level]);

    /// <summary>pick_kf_q_bound_two_pass.</summary>
    private void KeyBoundsTwoPass(out int best, out int worst)
    {
        worst = TwoPass.ActiveWorstQuality;
        if (Rc.ThisKeyFrameForced)
        {
            if (TwoPass.LastKfGroupZeroMotionPct >= StaticMotionThresh)
            {
                best = Math.Min(Rc.LastKfQIndex, Rc.LastBoostedQIndex);
                double v = Cm.QIndexToQ(best);
                worst = Math.Min(best + QDelta(v, v * 1.25), worst);
            }
            else best = ScaledQuality(Rc.LastBoostedQIndex, 0.75);
            return;
        }
        double factor = 1.0;
        best = KfActiveQuality(worst);
        if (TwoPass.KfZeroMotionPct >= StaticKfGroupThresh) best /= 4;
        best = Math.Min(worst, Math.Max(1, best));
        if (Cm.Width * Cm.Height <= 352 * 288) factor -= 0.25;
        factor += 0.05 - 0.001 * TwoPass.KfZeroMotionPct;
        double qv = Cm.QIndexToQ(best);
        best += QDelta(qv, qv * factor);
    }

    /// <summary>rc_constant_q.</summary>
    private int ConstantQTwoPass(out int bottom, out int top, int index)
    {
        var gop = TwoPass.GfGroup;
        int cq = CqLevelTwoPass(), best = cq, worst = cq;
        if (Cm.IntraOnlyFrame && Rc.FramesToKey > 1) KeyBoundsTwoPass(out best, out worst);
        if (!Cm.IntraOnlyFrame && !Rc.IsSrcFrameAltRef && RefreshAltRefFrame)
        {
            best = GfActiveQuality(cq);
            if (gop.RateLevel[index] == RateLevel.GfArfLow)
            {
                int depth = gop.LayerDepth[index];
                best = ((depth - 1) * cq + best + depth / 2) / depth;
            }
        }
        (bottom, top) = (best, worst);
        return best;
    }

    /// <summary>vp9_rc_pick_q_and_bounds_two_pass.</summary>
    private int PickQTwoPass(out int bottom, out int top, int index)
    {
        if (Oxcf.RcMode == RateControlMode.Q) return ConstantQTwoPass(out bottom, out top, index);
        var gop = TwoPass.GfGroup;
        bool boosted = !Rc.IsSrcFrameAltRef && (RefreshGoldenFrame || RefreshAltRefFrame), intra = Cm.IntraOnlyFrame;
        int cq = CqLevelTwoPass(), worst = TwoPass.ActiveWorstQuality, best, q;
        if (intra) KeyBoundsTwoPass(out best, out worst);
        else if (boosted)
        {
            q = Rc.FramesSinceKey > 1 && Rc.AvgFrameQIndex[InterFrame] < worst ? Rc.AvgFrameQIndex[InterFrame] : worst;
            if (Oxcf.RcMode == RateControlMode.Cq) q = Math.Max(q, cq);
            best = GfActiveQuality(q);
            int other = Rc.ArfIncreaseActiveBestQuality == 1 ? _minQ.GfHigh[q] : Rc.ArfIncreaseActiveBestQuality == -1 ? _minQ.GfLow[q] : best;
            best = (int)((double)best * Rc.ArfActiveBestQualityAdjustmentFactor + (double)other * (1.0 - Rc.ArfActiveBestQualityAdjustmentFactor));
            if (gop.RateLevel[index] == RateLevel.GfArfLow)
            {
                int depth = gop.LayerDepth[index];
                best = ((depth - 1) * q + best + depth / 2) / depth;
            }
        }
        else
        {
            best = _minQ.Inter[worst];
            if (Oxcf.RcMode == RateControlMode.Cq) best = Math.Max(best, cq);
        }
        if (intra || boosted)
        {
            best -= TwoPass.ExtendMinQ + TwoPass.ExtendMinQFast;
            worst += TwoPass.ExtendMaxQ / 2;
            if (gop.RateLevel[index] == RateLevel.GfArfLow) best = Math.Max(best, TwoPass.LastQIndexOfArfLayer[gop.LayerDepth[index] - 1]);
        }
        else
        {
            best -= (TwoPass.ExtendMinQ + TwoPass.ExtendMinQFast) / 2;
            worst += TwoPass.ExtendMaxQ;
            best = Math.Max(best, TwoPass.LastQIndexOfArfLayer[gop.MaxLayerDepth - 1]);
        }
        if (!intra || !Rc.ThisKeyFrameForced || TwoPass.LastKfGroupZeroMotionPct < StaticMotionThresh)
            worst = Math.Max(worst + FrameTypeQDelta(gop.RateLevel[index], worst), best);
        bottom = best = Math.Clamp(best, Rc.BestQuality, Rc.WorstQuality);
        top = worst = Math.Clamp(worst, best, Rc.WorstQuality);
        if (!intra) return RegulateWithin(best, worst, ref top);
        if (!Rc.ThisKeyFrameForced) return best;
        return TwoPass.LastKfGroupZeroMotionPct >= StaticMotionThresh ? Math.Min(Rc.LastKfQIndex, Rc.LastBoostedQIndex) : Rc.LastBoostedQIndex;
    }

    /// <summary>vp9_rc_pick_q_and_bounds.</summary>
    private int PickQ(out int bottom, out int top)
    {
        int q = Oxcf.Pass != 0 ? PickQTwoPass(out bottom, out top, TwoPass.GfGroup.Index)
            : Oxcf.RcMode == RateControlMode.Cbr ? PickQOnePassCbr(out bottom, out top) : PickQOnePassVbr(out bottom, out top);
        if (Sf.UseNonrdPickMode)
        {
            if (Sf.ForceFrameBoost) q -= Sf.MaxDeltaQIndex;
            if (q < bottom) bottom = q;
            else if (q > top) top = q;
        }
        return q;
    }

    /// <summary>vp9_configure_buffer_updates.</summary>
    private void ConfigureBufferUpdates(int index)
    {
        int type = TwoPass.GfGroup.Update[index];
        Rc.IsSrcFrameAltRef = type is UpdateType.Overlay or UpdateType.MidOverlay or UpdateType.UseBuffer;
        Cm.ShowExistingFrame = Rc.ShowArfAsGld = false;
        RefreshLastFrame = type is UpdateType.Key or UpdateType.Last or UpdateType.Golden or UpdateType.MidOverlay;
        RefreshGoldenFrame = type is UpdateType.Key or UpdateType.Golden or UpdateType.Overlay;
        RefreshAltRefFrame = type is UpdateType.Key or UpdateType.AltRef;
        if (type == UpdateType.Overlay && Rc.PreserveArfAsGld)
        {
            Rc.ShowArfAsGld = Cm.ShowExistingFrame = true;
            RefreshGoldenFrame = Cm.RefreshFrameContext = false;
        }
        else if (type == UpdateType.UseBuffer)
        {
            Cm.ShowExistingFrame = true;
            Cm.RefreshFrameContext = false;
        }
    }

    /// <summary>vp9_rc_compute_frame_size_bounds.</summary>
    private (int Under, int Over) FrameSizeBounds(int target)
    {
        if (Oxcf.RcMode == RateControlMode.Q) return (0, int.MaxValue);
        int low = (int)((long)Sf.RecodeToleranceLow * target / 100), high = (int)((long)Sf.RecodeToleranceHigh * target / 100);
        return (Math.Max(target - low - 100, 0), Math.Min(target + high + 100, Rc.MaxFrameBandwidth));
    }

    // --- after a frame ---

    private void UpdateGoldenFrameStats()
    {
        if (RefreshGoldenFrame)
        {
            Rc.FramesSinceGolden = 0;
            if (!Rc.SourceAltRefPending && (Oxcf.Pass != 2 || TwoPass.GfGroup.Index == 0)) Rc.SourceAltRefActive = false;
            if (Rc.FramesTillGfUpdateDue > 0) Rc.FramesTillGfUpdateDue--;
        }
        else if (!RefreshAltRefFrame)
        {
            if (Rc.FramesTillGfUpdateDue > 0) Rc.FramesTillGfUpdateDue--;
            Rc.FramesSinceGolden++;
            if (Rc.ShowArfAsGld)
            {
                Rc.FramesSinceGolden = 0;
                if (!Rc.SourceAltRefPending && TwoPass.GfGroup.Index == 0) Rc.SourceAltRefActive = false;
            }
        }
    }

    /// <summary>update_altref_usage.</summary>
    private void UpdateAltRefUsage()
    {
        if (!Rc.AltRefGfGroup || Rc.IsSrcFrameAltRef || RefreshGoldenFrame || RefreshAltRefFrame) return;
        int sum = 0, arf = 0, n = ((Cm.MiCols + 7) >> 3) * ((Cm.MiRows + 7) >> 3);
        for (int i = 0; i < n; i++)
        {
            sum += CountArfFrameUsage![i] + CountLastgoldenFrameUsage![i];
            arf += CountArfFrameUsage[i];
        }
        if (sum > 0) Rc.PercArfUsage = 0.75 * Rc.PercArfUsage + 0.25 * (100.0 * arf / sum);
    }

    /// <summary>vp9_compute_frame_low_motion.</summary>
    private void ComputeFrameLowMotion()
    {
        int count = 0;
        for (int row = 0; row < Cm.MiRows; row++)
            for (int i = Cm.MiOrigin + row * Cm.MiStride, end = i + Cm.MiCols; i < end; i++)
            {
                var mi = Cm.MiGrid[i]!;
                if (mi.RefFrame[0] == LastFrame && Math.Abs((int)mi.Mv[0].Row) < 16 && Math.Abs((int)mi.Mv[0].Col) < 16) count++;
            }
        Rc.AvgFrameLowMotion = 3 * Rc.AvgFrameLowMotion + 100 * count / (Cm.MiRows * Cm.MiCols) >> 2;
    }

    private static int Rolling(int average, int value, int shift) => (int)(((long)average * ((1 << shift) - 1) + value + (1 << (shift - 1))) >> shift);

    /// <summary>vp9_rc_postencode_update.</summary>
    private void UpdateRateControlAfter(int bytes)
    {
        ref var rc = ref Rc;
        int q = Cm.BaseQIndex, depth = TwoPass.GfGroup.LayerDepth[TwoPass.GfGroup.Index];
        bool intra = Cm.IntraOnlyFrame;
        rc.ProjectedFrameSize = bytes << 3;
        UpdateCorrectionFactors();
        if (intra)
        {
            rc.LastQ[KeyFrame] = q;
            rc.AvgFrameQIndex[KeyFrame] = 3 * rc.AvgFrameQIndex[KeyFrame] + q + 2 >> 2;
            if (UseSvc)
                foreach (var layer in Svc.Layers.AsSpan(0, Svc.NumberTemporalLayers))
                {
                    layer.Rc.LastQ[KeyFrame] = q;
                    layer.Rc.AvgFrameQIndex[KeyFrame] = rc.AvgFrameQIndex[KeyFrame];
                }
        }
        else if (UseSvc || (!rc.IsSrcFrameAltRef && !RefreshGoldenFrame && !RefreshAltRefFrame))
        {
            rc.LastQ[InterFrame] = q;
            rc.AvgFrameQIndex[InterFrame] = 3 * rc.AvgFrameQIndex[InterFrame] + q + 2 >> 2;
            rc.NiFrames++;
            rc.TotQ += Cm.QIndexToQ(q);
            rc.AvgQ = rc.TotQ / rc.NiFrames;
            rc.NiTotQi += q;
            rc.NiAvQi = rc.NiTotQi / rc.NiFrames;
        }
        if (UseSvc && Cm.FrameType == KeyFrame && Oxcf.RcMode == RateControlMode.Cbr && rc.ProjectedFrameSize / 3 > rc.AvgFrameBandwidth)
        {
            // vp9_svc_adjust_avg_frame_qindex
            rc.AvgFrameQIndex[InterFrame] = Math.Max(rc.AvgFrameQIndex[InterFrame], q + rc.WorstQuality >> 1);
            foreach (var layer in Svc.Layers.AsSpan(0, Svc.NumberTemporalLayers)) layer.Rc.AvgFrameQIndex[InterFrame] = rc.AvgFrameQIndex[InterFrame];
        }
        bool boosted = Cm.FrameType == KeyFrame || (!rc.ConstrainedGfGroup && (RefreshAltRefFrame || (RefreshGoldenFrame && !rc.IsSrcFrameAltRef)));
        if (q < rc.LastBoostedQIndex || boosted) rc.LastBoostedQIndex = q;
        if (q < TwoPass.LastQIndexOfArfLayer[depth] || boosted) TwoPass.LastQIndexOfArfLayer[depth] = q;
        if (intra) rc.LastKfQIndex = q;
        UpdateBufferLevelAfter(rc.ProjectedFrameSize);
        if (!intra)
        {
            rc.RollingTargetBits = Rolling(rc.RollingTargetBits, rc.ThisFrameTarget, 2);
            rc.RollingActualBits = Rolling(rc.RollingActualBits, rc.ProjectedFrameSize, 2);
            rc.LongRollingTargetBits = Rolling(rc.LongRollingTargetBits, rc.ThisFrameTarget, 5);
            rc.LongRollingActualBits = Rolling(rc.LongRollingActualBits, rc.ProjectedFrameSize, 5);
        }
        rc.TotalActualBits += rc.ProjectedFrameSize;
        rc.TotalTargetBits += Cm.ShowFrame ? rc.AvgFrameBandwidth : 0;
        rc.TotalTargetVsActual = rc.TotalActualBits - rc.TotalTargetBits;
        if (!UseSvc)
        {
            if (IsAltRefEnabled && RefreshAltRefFrame && !intra)
            {
                rc.FramesSinceGolden = 0;
                rc.SourceAltRefPending = false;
                rc.SourceAltRefActive = true;
            }
            else UpdateGoldenFrameStats();
        }
        if (intra) rc.FramesSinceKey = 0;
        if (Cm.ShowFrame)
        {
            rc.FramesSinceKey++;
            rc.FramesToKey--;
        }
        if (Oxcf.Pass == 0)
        {
            if (!intra && Sf.UseAltrefOnepass) UpdateAltRefUsage();
            rc.LastFrameIsSrcAltref = rc.IsSrcFrameAltRef;
        }
        if (!intra) rc.ResetHighSourceSad = false;
        rc.LastAvgFrameBandwidth = rc.AvgFrameBandwidth;
        DeadlineModePreviousFrame = Oxcf.Mode;
    }

    // --- one pass ---

    /// <summary>vp9_calc_pframe_target_size_one_pass_vbr.</summary>
    private int InterTargetOnePassVbr()
    {
        int ratio = Rc.AfRatioOnepassVbr;
        long target = (long)Rc.AvgFrameBandwidth * Rc.BaselineGfInterval;
        if (!Rc.IsSrcFrameAltRef && (RefreshGoldenFrame || RefreshAltRefFrame)) target *= ratio;
        target /= Rc.BaselineGfInterval + ratio - 1;
        if (UseSvc) target = InterTargetOnePassCbr();
        return ClampInterTarget((int)Math.Min(target, int.MaxValue));
    }

    /// <summary>vp9_calc_iframe_target_size_one_pass_vbr.</summary>
    private int IntraTargetOnePassVbr() => ClampIntraTarget(Rc.AvgFrameBandwidth > int.MaxValue / 25 ? int.MaxValue : Rc.AvgFrameBandwidth * 25);

    /// <summary>adjust_gfint_frame_constraint.</summary>
    private void ConstrainGfInterval(int constraint)
    {
        Rc.ConstrainedGfGroup = false;
        if (constraint <= 7 * Rc.BaselineGfInterval >> 2 && constraint > Rc.BaselineGfInterval)
        {
            Rc.BaselineGfInterval = constraint >> 1;
            if (Rc.BaselineGfInterval < 5) Rc.BaselineGfInterval = constraint;
            Rc.ConstrainedGfGroup = true;
        }
        else if (Rc.BaselineGfInterval > constraint)
        {
            Rc.BaselineGfInterval = constraint;
            Rc.ConstrainedGfGroup = true;
        }
    }

    private bool UseAltRefOnePass => Sf.UseAltrefOnepass && Oxcf.EnableAutoArf != 0;

    /// <summary>vp9_set_gf_update_one_pass_vbr.</summary>
    private void SetGoldenUpdateOnePassVbr()
    {
        if (Rc.FramesTillGfUpdateDue != 0) return;
        double error = 1.0;
        Rc.GfuBoost = DefaultGfBoost;
        if (Oxcf.AqMode == AqMode.CyclicRefresh && Oxcf.Pass == 0) Cyclic!.SetGoldenUpdate();
        else Rc.BaselineGfInterval = Math.Min(20, Math.Max(10, (Rc.MinGfInterval + Rc.MaxGfInterval) / 2));
        Rc.AfRatioOnepassVbr = 10;
        if (Rc.RollingTargetBits > 0) error = (double)Rc.RollingActualBits / Rc.RollingTargetBits;
        if (Cm.CurrentVideoFrame > 30)
        {
            int low = Rc.AvgFrameLowMotion;
            if (Rc.AvgFrameQIndex[InterFrame] > 7 * Rc.WorstQuality >> 3 && error > 3.5) Rc.BaselineGfInterval = Math.Min(15, 3 * Rc.BaselineGfInterval >> 1);
            else if (low is > 0 and < 20) Rc.BaselineGfInterval = Math.Max(6, Rc.BaselineGfInterval >> 1);
            if (low > 0) Rc.GfuBoost = Math.Max(500, DefaultGfBoost * (low << 1) / (low + 100));
            else if (low == 0 && error > 1.0) Rc.GfuBoost = DefaultGfBoost >> 1;
            Rc.AfRatioOnepassVbr = Math.Min(15, Math.Max(5, 3 * Rc.GfuBoost / 400));
        }
        ConstrainGfInterval(Rc.FramesToKey);
        Rc.FramesTillGfUpdateDue = Rc.BaselineGfInterval;
        RefreshGoldenFrame = true;
        Rc.SourceAltRefPending = Rc.AltRefGfGroup = UseAltRefOnePass;
    }

    /// <summary>vp9_rc_get_one_pass_vbr_params.</summary>
    private void SetParametersOnePassVbr()
    {
        if (!RefreshAltRefFrame && (Cm.CurrentVideoFrame == 0 || ForceKeyFrame || Rc.FramesToKey == 0 || Oxcf.Mode != DeadlineModePreviousFrame))
        {
            Cm.FrameType = KeyFrame;
            Rc.ThisKeyFrameForced = Cm.CurrentVideoFrame != 0 && Rc.FramesToKey == 0;
            Rc.FramesToKey = Oxcf.KeyFreq;
            Rc.KfBoost = DefaultKfBoost;
            Rc.SourceAltRefActive = false;
        }
        else Cm.FrameType = InterFrame;
        SetGoldenUpdateOnePassVbr();
        SetFrameTarget(Cm.FrameType == KeyFrame ? IntraTargetOnePassVbr() : InterTargetOnePassVbr());
        if (Oxcf.AqMode == AqMode.CyclicRefresh && Oxcf.Pass == 0) Cyclic!.UpdateParameters();
    }

    /// <summary>vp9_calc_pframe_target_size_one_pass_cbr.</summary>
    private int InterTargetOnePassCbr()
    {
        long diff = Rc.OptimalBufferLevel - Rc.BufferLevel, onePercent = 1 + Rc.OptimalBufferLevel / 100;
        int target = UseSvc ? Svc.Layers[Svc.TemporalLayerId].AvgFrameSize : Rc.AvgFrameBandwidth, min = Math.Max(target >> 4, FrameOverheadBits);
        if (diff > 0) target -= (int)((long)target * (int)Math.Min(diff / onePercent, Oxcf.UnderShootPct) / 200);
        else if (diff < 0) target += (int)((long)target * (int)Math.Min(-diff / onePercent, Oxcf.OverShootPct) / 200);
        return Math.Max(min, target);
    }

    /// <summary>vp9_calc_iframe_target_size_one_pass_cbr.</summary>
    private int IntraTargetOnePassCbr()
    {
        long target;
        if (Cm.CurrentVideoFrame == 0) target = Rc.StartingBufferLevel / 2;
        else
        {
            double framerate = Svc.NumberTemporalLayers > 1 && Oxcf.RcMode == RateControlMode.Cbr ? Svc.Layers[Svc.TemporalLayerId].Framerate : Framerate;
            int boost = Math.Max(32, (int)Round(2 * framerate - 16));
            if (Rc.FramesSinceKey < framerate / 2) boost = (int)Round(boost * Rc.FramesSinceKey / (framerate / 2));
            target = (long)(16 + boost) * Rc.AvgFrameBandwidth >> 4;
        }
        return ClampIntraTarget((int)Math.Min(int.MaxValue, target));
    }

    /// <summary>vp9_rc_get_one_pass_cbr_params.</summary>
    private void SetParametersOnePassCbr()
    {
        if (Cm.CurrentVideoFrame == 0 || ForceKeyFrame || (Oxcf.AutoKey && Rc.FramesToKey == 0) || Oxcf.Mode != DeadlineModePreviousFrame)
        {
            Cm.FrameType = KeyFrame;
            Rc.FramesToKey = Oxcf.KeyFreq;
            Rc.KfBoost = DefaultKfBoost;
            Rc.SourceAltRefActive = false;
        }
        else Cm.FrameType = InterFrame;
        if (Rc.FramesTillGfUpdateDue == 0)
        {
            if (Oxcf.AqMode == AqMode.CyclicRefresh) Cyclic!.SetGoldenUpdate();
            else Rc.BaselineGfInterval = (Rc.MinGfInterval + Rc.MaxGfInterval) / 2;
            Rc.FramesTillGfUpdateDue = Math.Min(Rc.BaselineGfInterval, Rc.FramesToKey);
            RefreshGoldenFrame = true;
            Rc.GfuBoost = DefaultGfBoost;
        }
        if (Oxcf.AqMode == AqMode.CyclicRefresh) Cyclic!.UpdateParameters();
        SetFrameTarget(Cm.IntraOnlyFrame ? IntraTargetOnePassCbr() : InterTargetOnePassCbr());
        if (Cm.ShowFrame) UpdateBufferLevelBefore();
    }

    /// <summary>vp9_rc_get_svc_params, for temporal layers.</summary>
    private void SetParametersLayered()
    {
        var layer = Svc.Layers[Svc.TemporalLayerId];
        bool cbr = Oxcf.RcMode == RateControlMode.Cbr;
        int target;
        if (Cm.CurrentVideoFrame == 0 || ForceKeyFrame || (Oxcf.AutoKey && Svc.CurrentSuperframe % Oxcf.KeyFreq == 0) || Oxcf.Mode != DeadlineModePreviousFrame)
        {
            Cm.FrameType = KeyFrame;
            Rc.SourceAltRefActive = false;
            if (Cm.CurrentVideoFrame > 0)
            {
                // vp9_svc_reset_temporal_layers
                UpdateTemporalLayerFramerate();
                RestoreLayerContext();
            }
            layer.IsKeyFrame = true;
            RefFrameFlags = 0;
            target = cbr ? IntraTargetOnePassCbr() : IntraTargetOnePassVbr();
        }
        else
        {
            Cm.FrameType = InterFrame;
            if (Cm.CurrentVideoFrame > 0) layer.IsKeyFrame = false;
            if (cbr) target = InterTargetOnePassCbr();
            else
            {
                Rc.FacActiveWorstInter = 140;
                Rc.FacActiveWorstGf = 100;
                if (Rc.RollingTargetBits > 0)
                {
                    double error = (double)Rc.RollingActualBits / Rc.RollingTargetBits;
                    if (error < 1.0) Rc.FacActiveWorstInter = 120;
                    else if (error > 2.0) Rc.FacActiveWorstInter = 160;
                }
                target = InterTargetOnePassVbr();
            }
        }
        if (Oxcf.AqMode == AqMode.CyclicRefresh) Cyclic!.UpdateParameters();
        SetFrameTarget(target);
        if (Cm.ShowFrame) UpdateLayerBufferLevelsBefore();
    }

    // --- frame rate ---

    /// <summary>vp9_rc_set_gf_interval_range.</summary>
    private void SetGfIntervalRange()
    {
        ref var rc = ref Rc;
        if (Oxcf.Pass == 0 && Oxcf.RcMode == RateControlMode.Q)
        {
            rc.MaxGfInterval = rc.MinGfInterval = rc.StaticSceneMaxGfInterval = FixedGfInterval;
            return;
        }
        rc.MaxGfInterval = Oxcf.MaxGfInterval;
        rc.MinGfInterval = Oxcf.MinGfInterval;
        if (rc.MinGfInterval == 0) rc.MinGfInterval = DefaultMinGfInterval(Oxcf.Width, Oxcf.Height, Framerate);
        if (rc.MaxGfInterval == 0) rc.MaxGfInterval = DefaultMaxGfInterval(Framerate, rc.MinGfInterval);
        rc.StaticSceneMaxGfInterval = GfGroup.MaxStaticLength;
        rc.MaxGfInterval = Math.Min(rc.MaxGfInterval, rc.StaticSceneMaxGfInterval);
        rc.MinGfInterval = Math.Min(rc.MinGfInterval, rc.MaxGfInterval);
        if (Oxcf.TargetLevel != Vp9Level.Auto) return;
        foreach (var l in Vp9Level.Specs)
        {
            if (l.MaxPictureSize < (uint)(Cm.Width * Cm.Height) || l.MaxBreadth < Math.Max(Cm.Width, Cm.Height)) continue;
            if (rc.MinGfInterval <= l.MinAltRefDistance)
            {
                rc.MinGfInterval = (int)l.MinAltRefDistance;
                rc.MaxGfInterval = Math.Max(rc.MaxGfInterval, rc.MinGfInterval);
            }
            break;
        }
    }

    /// <summary>vp9_rc_update_framerate.</summary>
    private void UpdateRateControlFramerate()
    {
        Rc.AvgFrameBandwidth = Saturate(Round(Oxcf.TargetBandwidth / Framerate));
        Rc.MinFrameBandwidth = Math.Max((int)Math.Min((long)Rc.AvgFrameBandwidth * Oxcf.TwoPassVbrMinSection / 100, int.MaxValue), FrameOverheadBits);
        Rc.MaxFrameBandwidth = Math.Max(Math.Max(Cm.MbCount * MaxMbRate, MaxRate1080p), (int)Math.Min((long)Rc.AvgFrameBandwidth * Oxcf.TwoPassVbrMaxSection / 100, int.MaxValue));
        SetGfIntervalRange();
    }

    private bool IsKfGfArf => Cm.IntraOnlyFrame || RefreshAltRefFrame || (RefreshGoldenFrame && !Rc.IsSrcFrameAltRef);

    /// <summary>vbr_rate_correction: gives back or takes away what earlier frames used too little or much.</summary>
    private int CorrectVbrTarget(int frameTarget)
    {
        long off = Rc.VbrBitsOffTarget, target = frameTarget;
        int window = (int)Math.Min(16, TwoPass.TotalStats.Count - Cm.CurrentVideoFrame);
        if (window > 0)
        {
            long max = Math.Min(off > 0 ? off / window : -off / window, target * 50 / 100);
            if (off > 0) target += Math.Min(off, max);
            else target -= Math.Min(-off, max);
        }
        if (!IsKfGfArf && !Rc.IsSrcFrameAltRef && Rc.VbrBitsOffTargetFast != 0)
        {
            long one = Math.Max(Rc.AvgFrameBandwidth, target), extra = Math.Min(Rc.VbrBitsOffTargetFast, one);
            extra = Math.Min(extra, Math.Max(one / 8, Rc.VbrBitsOffTargetFast / 8));
            target += extra;
            Rc.VbrBitsOffTargetFast -= extra;
        }
        return (int)Math.Min(target, int.MaxValue);
    }

    /// <summary>vp9_set_target_rate.</summary>
    private void SetTargetRate()
    {
        int target = Cm.FrameType == KeyFrame ? ClampIntraTarget(Rc.BaseFrameTarget) : ClampInterTarget(Rc.BaseFrameTarget);
        if (Oxcf.VbrCorpusComplexity == 0 && Oxcf.RcMode is RateControlMode.Vbr or RateControlMode.Cq) target = CorrectVbrTarget(target);
        SetFrameTarget(target);
    }

    // --- scene changes ---

    /// <summary>adjust_gf_boost_lag_one_pass_vbr: looks at the differences of the frames in the lookahead.</summary>
    private void AdjustGoldenBoostWithLag(ulong avgSad)
    {
        const uint thresh1 = 70000, thresh2 = 120000;
        ref var rc = ref Rc;
        int total = Lookahead!.Depth - 1, highIndex = -1, steadyIndex = -1;
        ulong lagSad = avgSad;
        for (int idx = 1; idx <= total; idx++)
        {
            ulong reference = rc.AvgSourceSad[0], sad = rc.AvgSourceSad[idx];
            for (int i = 1; i < idx; i++)
                if (rc.AvgSourceSad[i] > 0) reference = 3 * reference + rc.AvgSourceSad[i] >> 2;
            if (highIndex < 0 && (sad > Math.Max(thresh1, (uint)(reference << 1)) || sad > Math.Max(3 * thresh1 >> 2, (uint)(reference << 2)))) highIndex = idx;
            if (steadyIndex < 0 && idx > 1 && idx < total && rc.AvgSourceSad[idx - 1] > thresh1 >> 2)
            {
                bool steady = true;
                for (int i = idx; i < total && steady; i++)
                    steady = rc.AvgSourceSad[i] > 0 && rc.AvgSourceSad[i] < thresh1 >> 2 && rc.AvgSourceSad[i] < rc.AvgSourceSad[idx - 1] >> 1;
                if (steady) steadyIndex = idx;
            }
            lagSad += sad;
        }
        if (total > 0) lagSad /= (ulong)total;
        rc.HighSourceSadLagIndex = highIndex != -1 && highIndex != rc.HighSourceSadLagIndex - 1 && Math.Abs(highIndex - rc.HighSourceSadLagIndex) < 4 ? -1 : highIndex;
        if (RefreshGoldenFrame && Cm.CurrentVideoFrame > 30 && Oxcf.LagInFrames > 8)
        {
            double error = rc.RollingTargetBits > 0 ? (double)rc.RollingActualBits / rc.RollingTargetBits : 1.0;
            bool high = highIndex != -1 || lagSad > rc.PrevAvgSourceSadLag << 1 || lagSad > thresh2;
            bool low = highIndex == -1 && (lagSad < rc.PrevAvgSourceSadLag >> 1 || lagSad < thresh1);
            if (low)
            {
                rc.GfuBoost = DefaultGfBoost;
                rc.BaselineGfInterval = Math.Min(15, 3 * rc.BaselineGfInterval >> 1);
            }
            else if (high)
            {
                rc.GfuBoost = DefaultGfBoost >> 1;
                rc.BaselineGfInterval = Math.Max(error > 3.0 ? 10 : 6, rc.BaselineGfInterval >> 1);
            }
            rc.BaselineGfInterval = Math.Min(rc.BaselineGfInterval, Oxcf.LagInFrames - 1);
            int constraint = rc.FramesToKey;
            if (rc.HighSourceSadLagIndex > 0) constraint = Math.Min(constraint, rc.HighSourceSadLagIndex);
            if (steadyIndex > 3) constraint = Math.Min(constraint, steadyIndex);
            ConstrainGfInterval(constraint);
            rc.FramesTillGfUpdateDue = rc.BaselineGfInterval;
            rc.FacActiveWorstInter = 150;
            rc.FacActiveWorstGf = 100;
            if (error < 2.0 && !high)
            {
                rc.FacActiveWorstInter = 120;
                rc.FacActiveWorstGf = 90;
            }
            else if (error > 8.0 && rc.AvgFrameQIndex[InterFrame] < 16) rc.FacActiveWorstInter = rc.AvgFrameQIndex[InterFrame] < 8 ? 400 : 200;
            if (low && rc.AvgFrameLowMotion > 80) rc.AfRatioOnepassVbr = 15;
            else if (high || rc.AvgFrameLowMotion < 30)
            {
                rc.AfRatioOnepassVbr = 5;
                rc.GfuBoost = DefaultGfBoost >> 2;
            }
            if (UseAltRefOnePass)
            {
                bool rarelyUsed = Cm.FrameType != KeyFrame && !rc.HighSourceSad && rc.PercArfUsage < 15 && Oxcf.Speed >= 5;
                rc.SourceAltRefPending = rc.AltRefGfGroup = !(rarelyUsed || (rc.HighSourceSadLagIndex > 0 && rc.HighSourceSadLagIndex <= rc.FramesTillGfUpdateDue) || lagSad > 3 * thresh1 >> 3);
                if (rc.AltRefGfGroup && rc.BaselineGfInterval > 12) rc.BaselineGfInterval = rc.FramesTillGfUpdateDue = 12;
            }
            SetFrameTarget(InterTargetOnePassVbr());
        }
        rc.PrevAvgSourceSadLag = lagSad;
    }

    /// <summary>The average difference of a chessboard pattern of superblocks inside of the picture.</summary>
    private ulong AverageSourceSad(VpxFrame a, VpxFrame b, out int samples, out int zero)
    {
        int cols = (Cm.MiCols + 7) / 8, rows = (Cm.MiRows + 7) / 8;
        ulong sum = 0;
        samples = zero = 0;
        for (int row = 1; row < rows - 1; row++)
            for (int col = 1; col < cols - 1; col++)
            {
                if (((row ^ col) & 1) != 0) continue;
                int sad = X.Dsp.Sad(a.Data, a.YOff + 64 * (row * a.YStride + col), a.YStride, b.Data, b.YOff + 64 * (row * b.YStride + col), b.YStride, 64, 64);
                sum += (ulong)sad;
                samples++;
                if (sad == 0) zero++;
            }
        return samples > 0 ? sum / (ulong)samples : sum;
    }

    /// <summary>vp9_scene_detection_onepass.</summary>
    private void DetectSceneOnePass()
    {
        ref var rc = ref Rc;
        if (Source is not { } source || _unscaledLastSource is not { } last || (UseSvc && Svc.CurrentSuperframe == 0) || Cm.HighBitDepth) return;
        rc.HighSourceSad = rc.HighNumBlocksWithMotion = false;
        int lag = Oxcf.LagInFrames, start = 0, count = 1;
        bool forceKey = false, vbr = Oxcf.RcMode == RateControlMode.Vbr, cbr = Oxcf.RcMode == RateControlMode.Cbr;
        ulong current = 0;
        uint minThresh = Oxcf.Content == TuneContent.Screen ? 20000u : 65000u, keyThresh = Oxcf.Speed <= 5 ? 240000u : 140000u;
        float thresh = vbr ? 2.1f : 8.0f;
        if (lag > 0)
        {
            start = Lookahead!.Depth - 1;
            count = Cm.CurrentVideoFrame == 1 ? start : 2;
            current = rc.AvgSourceSad[1];
            rc.HighSourceSad = current > Math.Max(minThresh, (uint)(rc.AvgSourceSad[0] * thresh)) && Cm.CurrentVideoFrame > lag;
            if (rc.HighSourceSad && current > keyThresh) forceKey = true;
            if (current > 0) rc.AvgSourceSad[0] = 3 * rc.AvgSourceSad[0] + current >> 2;
            for (int i = 1; i < lag - 1; i++) rc.AvgSourceSad[i] = rc.AvgSourceSad[i + 1];
        }
        for (int i = 0; i < count; i++)
        {
            int index = 0;
            VpxFrame a = source, b = last;
            if (lag > 0)
            {
                index = start - i + 1;
                // C has only collected this many pictures, so the last one has nothing to be compared with
                if (i + 1 >= count || start - i - 1 < 0) continue;
                a = Lookahead!.Peek(start - i)!.Image;
                b = Lookahead!.Peek(start - i - 1)!.Image;
            }
            ulong sad = AverageSourceSad(a, b, out int samples, out int zero);
            if (index == 0)
            {
                rc.HighSourceSad = sad > Math.Max(minThresh, (uint)(rc.AvgSourceSad[0] * thresh)) && rc.FramesSinceKey > 2 && zero < 3 * (samples >> 2);
                if (rc.HighSourceSad && sad > keyThresh) forceKey = true;
                if (sad > 0 || cbr) rc.AvgSourceSad[0] = 3 * rc.AvgSourceSad[0] + sad >> 2;
            }
            else rc.AvgSourceSad[index] = sad;
            if (zero < 3 * samples >> 2) rc.HighNumBlocksWithMotion = true;
        }
        if (cbr && Oxcf.Content != TuneContent.Screen && !UseSvc)
        {
            if (rc.HighSourceSad && rc.LastQ[InterFrame] == rc.BestQuality && rc.AvgFrameQIndex[InterFrame] < rc.BestQuality << 1
                && rc.CorrectionFactors[RateLevel.InterNormal] == MinBpbFactor)
            {
                rc.CorrectionFactors[RateLevel.InterNormal] = 0.5;
                rc.AvgFrameQIndex[InterFrame] = rc.WorstQuality;
                rc.BufferLevel = rc.BitsOffTarget = rc.OptimalBufferLevel;
                rc.ResetHighSourceSad = true;
            }
            if (Cm.FrameType != KeyFrame && rc.ResetHighSourceSad) rc.ThisFrameTarget = rc.AvgFrameBandwidth;
        }
        if (UseSvc)
            foreach (var layer in Svc.Layers.AsSpan(0, Svc.NumberTemporalLayers)) layer.Rc.AvgSourceSad[0] = rc.AvgSourceSad[0];
        if (vbr && Cm.FrameType != KeyFrame && rc.HighSourceSad && rc.FramesToKey > 3 && rc.CountLastSceneChange > 4 && !ExtRefreshFrameFlagsPending)
        {
            RefreshGoldenFrame = true;
            if (forceKey) Cm.FrameType = KeyFrame;
            rc.SourceAltRefPending = UseAltRefOnePass;
            rc.GfuBoost = DefaultGfBoost >> 1;
            rc.BaselineGfInterval = Math.Min(20, Math.Max(10, rc.BaselineGfInterval));
            ConstrainGfInterval(rc.FramesToKey);
            rc.FramesTillGfUpdateDue = rc.BaselineGfInterval;
            SetFrameTarget(InterTargetOnePassVbr());
            rc.CountLastSceneChange = 0;
        }
        else rc.CountLastSceneChange++;
        if (lag > 0) AdjustGoldenBoostWithLag(current);
    }

    /// <summary>vp9_encodedframe_overshoot: whether a frame that got much too large is coded again with the worst quantizer.</summary>
    private bool DetectOvershoot(int frameSize, ref int q)
    {
        ref var rc = ref Rc;
        int qpThresh = Oxcf.Content == TuneContent.Screen ? 7 * (rc.WorstQuality >> 3) : 3 * (rc.WorstQuality >> 2), rateThresh = rc.AvgFrameBandwidth << 3;
        if ((Sf.OvershootDetectionCbrRt != OvershootDetection.FastMaxQ && frameSize <= rateThresh) || Cm.BaseQIndex >= qpThresh) return false;
        q = rc.WorstQuality;
        Cyclic!.CounterMaxQSceneChange = 0;
        rc.ReEncodeMaxQSceneChange = true;
        if (Sf.OvershootDetectionCbrRt == OvershootDetection.ReEncodeMaxQ && frameSize > rateThresh << 1)
        {
            int intra = 0;
            for (int row = 0; row < Cm.MiRows; row++)
                for (int i = Cm.MiOrigin + row * Cm.MiStride, end = i + Cm.MiCols; i < end; i++)
                    if (Cm.MiGrid[i]!.RefFrame[0] == IntraFrame) intra++;
            if (100 * intra / (Cm.MiRows * Cm.MiCols) > 60) rc.HybridIntraSceneChange = true;
        }
        rc.AvgFrameQIndex[InterFrame] = q;
        rc.BufferLevel = rc.BitsOffTarget = rc.OptimalBufferLevel;
        rc.Rc1Frame = rc.Rc2Frame = 0;
        double factor = rc.CorrectionFactors[RateLevel.InterNormal], q2 = Cm.QIndexToQ(q);
        int bits = (int)(((ulong)rc.AvgFrameBandwidth << 9) / (ulong)Cm.MbCount), e = 1800000;
        e += (int)(e * q2) >> 12;
        double wanted = (double)bits * q2 / e;
        if (wanted > factor) rc.CorrectionFactors[RateLevel.InterNormal] = factor = Math.Min(Math.Min(2.0 * factor, wanted), MaxBpbFactor);
        if (UseSvc)
            foreach (var layer in Svc.Layers.AsSpan(0, Svc.NumberTemporalLayers))
            {
                ref var l = ref layer.Rc;
                l.AvgFrameQIndex[InterFrame] = q;
                l.BufferLevel = l.BitsOffTarget = l.OptimalBufferLevel;
                l.Rc1Frame = l.Rc2Frame = 0;
                l.CorrectionFactors[RateLevel.InterNormal] = factor;
                l.ForceMaxQ = true;
            }
        return true;
    }
}
