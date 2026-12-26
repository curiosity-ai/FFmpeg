// Port of libvpx vp9/encoder/vp9_svc_layercontext.c for one spatial layer (BSD-3-Clause; Copyright (c) 2014 The WebM project authors).
using static SharpFF.Codec.LibVpx.Vp9Const;

namespace SharpFF.Codec.LibVpx;

/// <summary>LAYER_CONTEXT: the rate control of a temporal layer.</summary>
internal sealed class Vp9LayerContext
{
    public Vp9RateState Rc;
    public int TargetBandwidth, AvgFrameSize, CurrentVideoFrame, FramesFromKeyFrame, LastFrameType;
    public double Framerate;
    public bool IsKeyFrame;
    public LookaheadEntry? AltRefSource;
}

/// <summary>SVC: temporal layers whose references the application chooses (VP9E_TEMPORAL_LAYERING_MODE_BYPASS).</summary>
internal sealed class Vp9Svc
{
    /// <summary>VP9E_TEMPORAL_LAYERING_MODE_NOLAYERING and VP9E_TEMPORAL_LAYERING_MODE_BYPASS.</summary>
    public const int NoLayering = 0, Bypass = 1, MaxTemporalLayers = 5;

    public int LayeringMode, TemporalLayerId, NumberTemporalLayers = 1, CurrentSuperframe;
    /// <summary>temporal_layer_id_per_spatial: the layer that <see cref="UseRefFrameConfig"/> puts the next frame in.</summary>
    public int NextTemporalLayerId;
    public bool LastLayerDropped, NonReferenceFrame, HighSourceSadSuperframe, HighNumBlocksWithMotion, UseGfTemporalRefCurrentLayer, PreviousFrameIsIntraOnly;
    public readonly Vp9LayerContext[] Layers = [new(), new(), new(), new(), new()];

    // vpx_svc_ref_frame_config_t
    public bool UseRefFrameConfig;
    public int UpdateBufferSlot, LastIdx, GoldenIdx = 1, AltRefIdx = 2;
    public bool ReferenceLast, ReferenceGolden, ReferenceAltRef;
    public long Duration;

    /// <summary>layer_context[temporal_layer_id].is_key_frame.</summary>
    public bool LayerIsKeyFrame => Layers[TemporalLayerId].IsKeyFrame;

    /// <summary>vp9_inc_frame_in_layer.</summary>
    public void IncreaseFrame()
    {
        Layers[0].CurrentVideoFrame++;
        Layers[0].FramesFromKeyFrame++;
        CurrentSuperframe++;
    }
}

internal sealed partial class Vp9Encoder
{
    private Vp9LayerContext CurrentLayer => Svc.Layers[Svc.TemporalLayerId];

    /// <summary>vp9_init_layer_context.</summary>
    private void InitLayerContext()
    {
        for (int i = 0; i < Oxcf.TsNumberLayers; i++)
        {
            var layer = Svc.Layers[i];
            layer.LastFrameType = 2;
            layer.TargetBandwidth = Oxcf.LayerTargetBitrate[i];
            ref var rc = ref layer.Rc;
            rc.NiAvQi = rc.WorstQuality = Oxcf.WorstAllowedQ;
            rc.BestQuality = Oxcf.BestAllowedQ;
            for (int k = 0; k < 5; k++) rc.CorrectionFactors[k] = 1.0;
            if (Oxcf.RcMode == RateControlMode.Cbr) rc.LastQ[InterFrame] = rc.AvgFrameQIndex[InterFrame] = rc.AvgFrameQIndex[KeyFrame] = Oxcf.WorstAllowedQ;
            else
            {
                rc.LastQ[KeyFrame] = rc.LastQ[InterFrame] = Oxcf.BestAllowedQ;
                rc.AvgFrameQIndex[KeyFrame] = rc.AvgFrameQIndex[InterFrame] = (Oxcf.WorstAllowedQ + Oxcf.BestAllowedQ) / 2;
            }
            rc.BufferLevel = rc.BitsOffTarget = Oxcf.StartingBufferLevelMs * layer.TargetBandwidth / 1000;
        }
    }

    /// <summary>vp9_update_layer_context_change_config.</summary>
    private void UpdateLayerContextConfig()
    {
        int target = (int)Oxcf.TargetBandwidth;
        Svc.LayeringMode = Oxcf.TemporalLayeringMode;
        bool layered = Svc.LayeringMode != Vp9Svc.NoLayering;
        float share = 1;
        for (int i = 0; i < (layered || Oxcf.RcMode == RateControlMode.Cbr ? Oxcf.TsNumberLayers : 1); i++)
        {
            var layer = Svc.Layers[i];
            ref var rc = ref layer.Rc;
            layer.TargetBandwidth = Oxcf.LayerTargetBitrate[i];
            if (target != 0) share = (float)layer.TargetBandwidth / target;
            // C adds the rounding in double precision after a product in single precision
            double round = layered ? 0.5 : 0;
            rc.StartingBufferLevel = (long)((float)Rc.StartingBufferLevel * share + round);
            rc.OptimalBufferLevel = (long)((float)Rc.OptimalBufferLevel * share + round);
            rc.MaximumBufferSize = (long)((float)Rc.MaximumBufferSize * share + round);
            rc.BitsOffTarget = Math.Min(rc.BitsOffTarget, rc.MaximumBufferSize);
            rc.BufferLevel = Math.Min(rc.BufferLevel, rc.MaximumBufferSize);
            layer.Framerate = layered || Oxcf.RcMode == RateControlMode.Cbr ? Framerate / Oxcf.TsRateDecimator[i] : Framerate;
            rc.AvgFrameBandwidth = Saturate(Round(layer.TargetBandwidth / layer.Framerate));
            rc.MaxFrameBandwidth = Rc.MaxFrameBandwidth;
            rc.WorstQuality = Rc.WorstQuality;
            rc.BestQuality = Rc.BestQuality;
        }
    }

    /// <summary>vp9_update_temporal_layer_framerate.</summary>
    private void UpdateTemporalLayerFramerate()
    {
        var layer = CurrentLayer;
        int t = Svc.TemporalLayerId;
        layer.Framerate = Framerate / Oxcf.TsRateDecimator[t];
        layer.Rc.AvgFrameBandwidth = Saturate(Round(layer.TargetBandwidth / layer.Framerate));
        layer.Rc.MaxFrameBandwidth = Rc.MaxFrameBandwidth;
        layer.AvgFrameSize = t == 0 ? layer.Rc.AvgFrameBandwidth
            : (int)Round((layer.TargetBandwidth - Oxcf.LayerTargetBitrate[t - 1]) / (layer.Framerate - Framerate / Oxcf.TsRateDecimator[t - 1]));
    }

    /// <summary>vp9_restore_layer_context.</summary>
    private void RestoreLayerContext()
    {
        var (sinceKey, toKey) = (Rc.FramesSinceKey, Rc.FramesToKey);
        Rc = CurrentLayer.Rc;
        Oxcf.TargetBandwidth = CurrentLayer.TargetBandwidth;
        _altRefSource = CurrentLayer.AltRefSource;
        if (Svc.NumberTemporalLayers > 1) (Rc.FramesSinceKey, Rc.FramesToKey) = (sinceKey, toKey);
    }

    /// <summary>vp9_save_layer_context.</summary>
    private void SaveLayerContext()
    {
        CurrentLayer.Rc = Rc;
        CurrentLayer.TargetBandwidth = (int)Oxcf.TargetBandwidth;
        CurrentLayer.AltRefSource = _altRefSource;
    }

    /// <summary>vp9_one_pass_svc_start_layer.</summary>
    private void StartLayer()
    {
        var svc = Svc;
        if (svc.UseRefFrameConfig)
        {
            svc.TemporalLayerId = svc.NextTemporalLayerId;
            ExtRefreshFrameFlagsPending = true;
            (LstFbIdx, GldFbIdx, AltFbIdx) = (svc.LastIdx, svc.GoldenIdx, svc.AltRefIdx);
            _extRefreshLast = _extRefreshGolden = _extRefreshAltRef = false;
            RefFrameFlags = (svc.ReferenceLast ? LastFlag : 0) | (svc.ReferenceGolden ? GoldFlag : 0) | (svc.ReferenceAltRef ? AltFlag : 0);
            ref var rc = ref CurrentLayer.Rc;
            rc.WorstQuality = Oxcf.WorstAllowedQ;
            rc.BestQuality = Oxcf.BestAllowedQ;
        }
        svc.UseGfTemporalRefCurrentLayer = false;
        svc.NonReferenceFrame = Cm.FrameType != KeyFrame && !_extRefreshLast && !_extRefreshGolden && !_extRefreshAltRef && svc.UpdateBufferSlot == 0;
        svc.HighSourceSadSuperframe = svc.HighNumBlocksWithMotion = false;
        UpdateFrameSize();
    }

    /// <summary>vp9_svc_reset_temporal_layers.</summary>
    private void ResetTemporalLayers(bool key)
    {
        for (int i = 0; i < Svc.NumberTemporalLayers; i++)
        {
            Svc.Layers[i].CurrentVideoFrame = 0;
            if (key) Svc.Layers[i].FramesFromKeyFrame = 0;
        }
        UpdateTemporalLayerFramerate();
        RestoreLayerContext();
    }

    /// <summary>vp9_svc_update_ref_frame.</summary>
    private void UpdateLayerReferences()
    {
        var svc = Svc;
        bool key = Cm.FrameType == KeyFrame, config = svc.LayeringMode == Vp9Svc.Bypass && svc.UseRefFrameConfig;
        for (int i = 0; i < Vp9Common.RefFrames; i++)
            if (config ? key || (svc.UpdateBufferSlot & 1 << i) != 0 : key && i != LstFbIdx && i != GldFbIdx && i != AltFbIdx) Cm.SetReference(i, Cm.NewPicture);
        (svc.LastIdx, svc.GoldenIdx, svc.AltRefIdx) = (LstFbIdx, GldFbIdx, AltFbIdx);
        svc.ReferenceLast = (RefFrameFlags & LastFlag) != 0;
        svc.ReferenceGolden = (RefFrameFlags & GoldFlag) != 0;
        svc.ReferenceAltRef = (RefFrameFlags & AltFlag) != 0;
    }
}
