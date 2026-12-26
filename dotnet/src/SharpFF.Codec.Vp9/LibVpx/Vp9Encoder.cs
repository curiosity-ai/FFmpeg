// Port of libvpx vp9/encoder/vp9_encoder.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using SharpFF.Util;
using static SharpFF.Codec.LibVpx.Vp9Const;

namespace SharpFF.Codec.LibVpx;

/// <summary>VP9_COMP: a VP9 encoder. Pictures go in with <see cref="ReceiveFrame"/>, frames come out of <see cref="GetCompressedData"/>.</summary>
internal sealed partial class Vp9Encoder
{
    public const int FlagForceKeyFrame = 1;
    private const int HighPrecisionMvQThreshold = 200;

    public readonly Vp9Common Cm = new();
    public Vp9EncoderConfig Oxcf;
    public readonly Vp9BlockCoder X;
    public readonly Vp9SpeedFeatures Sf = new();
    public readonly RdOptions Rd = new();
    public readonly Vp9TwoPassState TwoPass = new();
    public readonly Vp9Svc Svc = new();
    public readonly TplModel Tpl;
    public readonly Vp9Roi Roi = new();
    public readonly Vp9CyclicRefresh Cyclic;
    public readonly Vp9NoiseEstimate NoiseEstimate;
    private readonly Vp9Level _level = new();

    public bool UseSvc, MultiLayerArf, RowMt, RowMtBitExact, AllowCompInterInter, AllowEncodeBreakout = true, UseSkinDetection, ForceUpdateSegmentation, ComputeSourceSadOnepass;
    public double Framerate;
    public VpxFrame? Source, LastSource;
    private LookaheadEntry? _altRefSource;
    public Vp9Lookahead? Lookahead;
    public readonly VpxFrame FilteredSource = new();

    // references and what this frame replaces
    public int LstFbIdx, GldFbIdx = 1, AltFbIdx = 2, RefFrameFlags;
    public bool RefreshLastFrame, RefreshGoldenFrame, RefreshAltRefFrame, ExtRefreshFrameFlagsPending;
    private bool _extRefreshLast, _extRefreshGolden, _extRefreshAltRef, _extRefreshContext, _extRefreshContextPending;

    // what is known of the picture
    public ModeInfoExt[] MiExtBase = [];
    public byte[] SegmentationMap = [], ConsecutiveZeroMv = [], SkinMap = [];
    public double[] SsimRdMultScaling = [];
    public readonly int[] SegmentEncodeBreakout = new int[MaxSegments];
    public int EncodeBreakout, MaxMvMagnitude, MvStepParam;
    public readonly int[] InterpFilterSelected = new int[4 * 4];
    public Vp9TileData[] TileData = [];
    public byte[]? PrevPartition, PrevVarianceLow, CopiedFrameCount, ContentStateSbFd, CountArfFrameUsage, CountLastgoldenFrameUsage;
    public sbyte[]? PrevSegmentId;
    public int MaxCopiedFrame;
    public readonly long[] VbpThresholds = new long[4];
    public long VbpThresholdSad, VbpThresholdCopy, VbpThresholdMinmax;
    public int VbpBsizeMin;
    public EncodeMode DeadlineModePreviousFrame;
    public bool LastFrameDropped, ForceKeyFrame;
    private long _ambientError, _firstTimeStamp = long.MaxValue, _lastTimeStamp, _lastEndTimeStamp;

    // save_coding_context
    private readonly Vp9FrameContext _savedContext = new();
    private readonly byte[] _savedSegmentProbs = new byte[3];
    private readonly sbyte[] _savedRefDeltas = new sbyte[4], _savedModeDeltas = new sbyte[2];
    private byte[] _savedSegMap = [];

    public bool FrameIsBoosted => IsKfGfArf;
    public bool IsAltRefEnabled => !(Oxcf.Mode == EncodeMode.Realtime && Oxcf.RcMode == RateControlMode.Cbr) && Oxcf.LagInFrames >= 4 && Oxcf.EnableAutoArf != 0;

    /// <summary>vp9_create_compressor and init_config.</summary>
    public Vp9Encoder(Vp9EncoderConfig config)
    {
        Oxcf = config.Clone();
        X = new Vp9BlockCoder(this);
        Framerate = config.InitFramerate;
        var cm = Cm;
        Array.Fill(cm.RefFrameMap, -1);
        cm.NewPicture = -1;
        (cm.Profile, cm.BitDepth, cm.HighBitDepth, cm.SubX, cm.SubY) = (config.Profile, config.BitDepth, config.HighBitDepth, config.SubX, config.SubY);
        (cm.Width, cm.Height) = (config.Width, config.Height);
        cm.AllocateContexts();
        X.Configure(Vp9Dsp.Create(cm.BitDepth, cm.HighBitDepth));
        int units = cm.MiRows * cm.MiCols;
        MiExtBase = new ModeInfoExt[units];
        for (int i = 0; i < units; i++) MiExtBase[i] = new();
        SegmentationMap = new byte[units];
        ConsecutiveZeroMv = new byte[units];
        SkinMap = new byte[units];
        _savedSegMap = new byte[units];
        SsimRdMultScaling = new double[cm.MbRows * cm.MbCols];
        Array.Fill(SsimRdMultScaling, 1.0);
        Cyclic = new Vp9CyclicRefresh(this, units);
        NoiseEstimate = new Vp9NoiseEstimate(this);
        Tpl = new TplModel(this);
        foreach (var p in cm.Pictures) p.Frame.Allocate(cm.Width, cm.Height, cm.SubX, cm.SubY, cm.HighBitDepth, Border);
        _lastFrameUnfiltered.Allocate(cm.Width, cm.Height, cm.SubX, cm.SubY, cm.HighBitDepth, Border);
        FilteredSource.Allocate(cm.Width, cm.Height, cm.SubX, cm.SubY, cm.HighBitDepth, Border);
        FilteredSource.BitDepth = cm.BitDepth;
        Svc.LayeringMode = config.TemporalLayeringMode;
        Svc.NumberTemporalLayers = config.TsNumberLayers;
        if (Svc.NumberTemporalLayers > 1) InitLayerContext();
        ChangeConfig(config);
        RefFrameFlags = 0;
        NoiseEstimate.Init(cm.Width, cm.Height);
        InitRateControl();
        RefreshAltRefFrame = false;
        // C forgets the level here; it applies again from the next change of the configuration on
        _level.ClearTarget();
        if (config.Pass == 1) InitFirstPass();
        else if (config.Pass == 2) InitSecondPass();
        Sf.SetIndependent(this, config.Speed);
        Sf.SetDependent(this, config.Speed);
        InitQuantizers();
        _lf.SetSharpness(0);
    }

    // --- configuration ---

    /// <summary>vp9_change_config, for the same size.</summary>
    public void ChangeConfig(Vp9EncoderConfig config)
    {
        var cm = Cm;
        // with the quantizers' sharpness of the previous configuration, as C does it
        InitQuantizers();
        (cm.Profile, cm.BitDepth, cm.ColorSpace, cm.ColorRange) = (config.Profile, config.BitDepth, config.ColorSpace, config.ColorRange);
        _level.SetTarget(config.TargetLevel);
        // a copy: the second pass changes the bit rate, and the caller its own settings
        Oxcf = config.Clone();
        Rc.BaselineGfInterval = config.Pass == 0 && config.RcMode == RateControlMode.Q ? FixedGfInterval : (MinGfIntervalDefault + MaxGfIntervalDefault) / 2;
        RefreshGoldenFrame = false;
        RefreshLastFrame = cm.RefreshFrameContext = true;
        cm.ResetFrameContext = 0;
        ResetSegments();
        SetHighPrecisionMv(false);
        Array.Fill(SegmentEncodeBreakout, EncodeBreakout = config.EncodeBreakout);
        SetBufferSizes();
        SetFramerate(Framerate);
        Rc.WorstQuality = config.WorstAllowedQ;
        Rc.BestQuality = config.BestAllowedQ;
        cm.InterpFilter = Sf.DefaultInterpFilter;
        (cm.RenderWidth, cm.RenderHeight) = config.RenderWidth > 0 && config.RenderHeight > 0 ? (config.RenderWidth, config.RenderHeight) : (config.Width, config.Height);
        if (cm.CurrentVideoFrame == 0) UpdateFrameSize();
        if (Svc.NumberTemporalLayers > 1) UpdateLayerContextConfig();
        _altRefSource = null;
        Rc.IsSrcFrameAltRef = false;
        SetTileLimits();
        ExtRefreshFrameFlagsPending = _extRefreshContextPending = false;
        SetRowMt();
    }

    /// <summary>vp9_reset_segment_features.</summary>
    private void ResetSegments()
    {
        Cm.Seg.Disable();
        Array.Fill(Cm.Seg.TreeProbs, (byte)255);
        Cm.Seg.ClearAll();
    }

    /// <summary>vp9_set_rc_buffer_sizes.</summary>
    private void SetBufferSizes()
    {
        long bandwidth = Oxcf.TargetBandwidth;
        Rc.StartingBufferLevel = Oxcf.StartingBufferLevelMs * bandwidth / 1000;
        Rc.OptimalBufferLevel = Oxcf.OptimalBufferLevelMs == 0 ? bandwidth / 8 : Oxcf.OptimalBufferLevelMs * bandwidth / 1000;
        Rc.MaximumBufferSize = Oxcf.MaximumBufferSizeMs == 0 ? bandwidth / 8 : Oxcf.MaximumBufferSizeMs * bandwidth / 1000;
        Rc.BitsOffTarget = Math.Min(Rc.BitsOffTarget, Rc.MaximumBufferSize);
        Rc.BufferLevel = Math.Min(Rc.BufferLevel, Rc.MaximumBufferSize);
    }

    /// <summary>vp9_new_framerate.</summary>
    private void SetFramerate(double framerate)
    {
        Framerate = framerate < 0.1 ? 30 : framerate;
        UpdateRateControlFramerate();
    }

    /// <summary>update_frame_size.</summary>
    private void UpdateFrameSize()
    {
        Cm.ClearModeInfo();
        Array.Clear(Cm.LastSegMap);
        foreach (var e in MiExtBase) e.Clear();
        SetTileLimits();
    }

    /// <summary>set_tile_limits.</summary>
    private void SetTileLimits()
    {
        var (min, max) = Cm.TileColumnBits();
        Cm.Log2TileCols = Math.Clamp(Oxcf.TileColumns, min, max);
        Cm.Log2TileRows = Oxcf.TileRows;
        if (Oxcf.TargetLevel == Vp9Level.Auto) Cm.Log2TileCols = Math.Min(Cm.Log2TileCols, Math.Max(Vp9Level.Log2TileColumns(Cm.Width, Cm.Height), min));
    }

    /// <summary>vp9_set_row_mt: with one thread it only decides which searches adapt from row to row.</summary>
    public void SetRowMt()
    {
        var o = Oxcf;
        RowMt = o.RowMt && (o.Mode == EncodeMode.Realtime ? o.Speed >= 5 : o.Speed < 5 && !UseSvc && (o.Pass == 1 || o.Mode == EncodeMode.Good));
        RowMtBitExact = RowMt;
    }

    /// <summary>vp9_set_high_precision_mv.</summary>
    private void SetHighPrecisionMv(bool allow)
    {
        Cm.AllowHighPrecisionMv = allow;
        X.MvCost = allow ? X.MvCostHp : X.MvCostLow;
    }

    /// <summary>vp9_apply_encoding_flags: the VP8_EFLAG_ bits of a picture.</summary>
    public void ApplyFlags(int flags)
    {
        if ((flags & (VpxFlags.NoRefLast | VpxFlags.NoRefGolden | VpxFlags.NoRefAltRef)) != 0)
            RefFrameFlags = ((flags & VpxFlags.NoRefLast) != 0 ? 0 : LastFlag) | ((flags & VpxFlags.NoRefGolden) != 0 ? 0 : GoldFlag) | ((flags & VpxFlags.NoRefAltRef) != 0 ? 0 : AltFlag);
        if ((flags & (VpxFlags.NoUpdateLast | VpxFlags.NoUpdateGolden | VpxFlags.NoUpdateAltRef | VpxFlags.ForceGolden | VpxFlags.ForceAltRef)) != 0)
        {
            _extRefreshLast = (flags & VpxFlags.NoUpdateLast) == 0;
            _extRefreshGolden = (flags & VpxFlags.NoUpdateGolden) == 0;
            _extRefreshAltRef = (flags & VpxFlags.NoUpdateAltRef) == 0;
            ExtRefreshFrameFlagsPending = true;
        }
        if ((flags & VpxFlags.NoUpdateEntropy) == 0) return;
        _extRefreshContext = false;
        _extRefreshContextPending = true;
    }

    // --- references ---

    public int RefFrameMapIndex(int r) => r == LastFrame ? LstFbIdx : r == GoldenFrame ? GldFbIdx : AltFbIdx;
    /// <summary>get_ref_frame_buf_idx: the picture of a reference, -1 when there is none yet.</summary>
    public int RefFrameBufIndex(int r) => Cm.RefFrameMap[RefFrameMapIndex(r)];

    /// <summary>vp9_preserve_existing_gf.</summary>
    public bool PreserveExistingGolden() => RefreshGoldenFrame && Rc.IsSrcFrameAltRef && !UseSvc;

    /// <summary>get_ref_frame_flags: leaves out references that are the same picture as another.</summary>
    private int UsableReferences()
    {
        int last = RefFrameBufIndex(LastFrame), golden = RefFrameBufIndex(GoldenFrame), alt = RefFrameBufIndex(AltrefFrame), flags = LastFlag;
        if (golden != last && !(Rc.FramesTillGfUpdateDue == int.MaxValue && Svc.NumberTemporalLayers == 1)) flags |= GoldFlag;
        if (alt != last && alt != golden) flags |= AltFlag;
        return flags;
    }

    /// <summary>update_ref_frames.</summary>
    private void UpdateReferences()
    {
        var cm = Cm;
        var gf = TwoPass.GfGroup;
        int picture = cm.NewPicture;
        if (Rc.ShowArfAsGld) (AltFbIdx, GldFbIdx) = (GldFbIdx, AltFbIdx);
        else if (cm.ShowExistingFrame)
        {
            LstFbIdx = AltFbIdx;
            AltFbIdx = gf.Pop();
        }
        if (cm.FrameType == KeyFrame)
        {
            cm.SetReference(GldFbIdx, picture);
            cm.SetReference(AltFbIdx, picture);
        }
        else if (PreserveExistingGolden())
        {
            // the new golden frame goes where the alternate reference was, which becomes the golden frame by swapping the slots
            cm.SetReference(AltFbIdx, picture);
            (AltFbIdx, GldFbIdx) = (GldFbIdx, AltFbIdx);
        }
        else
        {
            if (RefreshAltRefFrame)
            {
                gf.Push(AltFbIdx);
                cm.SetReference(gf.TopArfIdx, picture);
                CopyFilterCounts(0, AltrefFrame);
                AltFbIdx = gf.TopArfIdx;
            }
            if (RefreshGoldenFrame)
            {
                cm.SetReference(GldFbIdx, picture);
                CopyFilterCounts(Rc.IsSrcFrameAltRef ? AltrefFrame : 0, GoldenFrame);
            }
        }
        if (RefreshLastFrame)
        {
            cm.SetReference(LstFbIdx, picture);
            if (!Rc.IsSrcFrameAltRef) CopyFilterCounts(0, LastFrame);
        }
        if (gf.Update[gf.Index] == UpdateType.MidOverlay) AltFbIdx = gf.Pop();
        if (IsOnePassSvc) UpdateLayerReferences();

        void CopyFilterCounts(int from, int to) => InterpFilterSelected.AsSpan(from * 4, 4).CopyTo(InterpFilterSelected.AsSpan(to * 4));
    }

    public bool IsOnePassSvc => UseSvc && Oxcf.Pass == 0;

    /// <summary>setup_interp_filter_search_mask: filters the references hardly used are not tried.</summary>
    private int InterpFilterSearchMask()
    {
        if (Cm.LastFrameType == KeyFrame || RefreshAltRefFrame) return 0;
        Span<int> total = stackalloc int[4];
        total.Clear();
        for (int r = LastFrame; r <= AltrefFrame; r++)
            for (int f = 0; f < 3; f++) total[r] += InterpFilterSelected[4 * r + f];
        int mask = 0;
        for (int f = 0; f < 3; f++)
            if (total[LastFrame] != 0 && InterpFilterSelected[4 * LastFrame + f] == 0 && Rare(total, GoldenFrame, f) && Rare(total, AltrefFrame, f)) mask |= 1 << f;
        return mask;

        bool Rare(ReadOnlySpan<int> total, int r, int f) => total[r] == 0 || InterpFilterSelected[4 * r + f] * 50 < total[r];
    }

    // --- set up of a frame ---

    /// <summary>setup_frame.</summary>
    private void SetupFrame()
    {
        var cm = Cm;
        if (cm.IntraOnlyFrame || cm.ErrorResilient) cm.SetupPastIndependence();
        else if (!UseSvc) cm.FrameContextIdx = RefreshAltRefFrame ? 1 : 0;
        if (MultiLayerArf && !UseSvc)
        {
            var gf = TwoPass.GfGroup;
            if (cm.IntraOnlyFrame) cm.FrameContextIdx = 0;
            else if (!Rc.IsSrcFrameAltRef && (RefreshGoldenFrame || RefreshAltRefFrame))
                cm.FrameContextIdx = gf.RateLevel[gf.Index] == RateLevel.GfArfStd ? 0 : gf.LayerDepth[gf.Index] <= 3 ? 1 : 2;
            else cm.FrameContextIdx = 3;
        }
        if (cm.FrameType == KeyFrame)
        {
            RefreshGoldenFrame = RefreshAltRefFrame = true;
            Array.Clear(InterpFilterSelected);
        }
        else
        {
            cm.Fc.CopyFrom(cm.FrameContexts[cm.FrameContextIdx]);
            InterpFilterSelected.AsSpan(0, 4).Clear();
        }
    }

    /// <summary>set_mv_search_params.</summary>
    private void SetMvSearchParameters()
    {
        int size = Math.Min(Cm.Width, Cm.Height);
        MvStepParam = Vp9BlockCoder.InitSearchRange(size);
        if (!Sf.Mv.AutoMvStepSize) return;
        if (Cm.IntraOnlyFrame) MaxMvMagnitude = size;
        else
        {
            if (Cm.ShowFrame) MvStepParam = Vp9BlockCoder.InitSearchRange(Math.Min(size, 2 * MaxMvMagnitude));
            MaxMvMagnitude = 0;
        }
    }

    /// <summary>set_size_independent_vars.</summary>
    private void SetSizeIndependent()
    {
        Sf.SetIndependent(this, Oxcf.Speed);
        Rd.SetSpeedThresholds(Oxcf.Mode == EncodeMode.Best, Sf.AdaptiveRdThresh != 0);
        Rd.SetSpeedThresholdsSub8x8(Oxcf.Mode == EncodeMode.Best);
        Cm.InterpFilter = Sf.DefaultInterpFilter;
    }

    /// <summary>set_size_dependent_vars; returns the quantizer.</summary>
    private int SetSizeDependent(out int bottom, out int top)
    {
        Sf.SetDependent(this, Oxcf.Speed);
        int q = PickQ(out bottom, out top);
        if (Oxcf.RcMode == RateControlMode.Cbr && Rc.ForceMaxQ)
        {
            q = Rc.WorstQuality;
            Rc.ForceMaxQ = false;
        }
        if (!Cm.IntraOnlyFrame) SetHighPrecisionMv(q < HighPrecisionMvQThreshold);
        return q;
    }

    private void InitMotionEstimation()
    {
        if (Sf.Mv.SearchMethod == SearchMethod.Nstep) X.SetSearchSites(false);
        else if (Sf.Mv.SearchMethod == SearchMethod.Diamond) X.SetSearchSites(true);
    }

    /// <summary>set_frame_size.</summary>
    private void SetFrameSize()
    {
        var cm = Cm;
        if (Oxcf.Pass == 2 && !UseSvc) SetTargetRate();
        cm.CurFrame.AllocMvs(cm.MiRows, cm.MiCols);
        InitMotionEstimation();
        bool any = false;
        for (int r = LastFrame; r <= AltrefFrame; r++)
        {
            int picture = RefFrameBufIndex(r);
            if (picture >= 0) cm.FrameRefs[r - 1] = cm.Pictures[picture].Frame;
            any |= picture >= 0;
        }
        if (!cm.IntraOnlyFrame && !any) throw new SharpFFException(ErrorCode.Bug, "Can't find at least one reference frame with valid size");
    }

    private void SetupAdaptiveQuantization()
    {
        switch (Oxcf.AqMode)
        {
            case AqMode.Variance: SetupVarianceAq(); break;
            case AqMode.Equator360: Setup360Aq(); break;
            case AqMode.Complexity: SetupComplexityAq(); break;
        }
    }

    // --- the two ways to code a frame ---

    /// <summary>encode_without_recode_loop; false when the frame is dropped.</summary>
    private bool EncodeWithoutRecodeLoop(byte[] dest)
    {
        var cm = Cm;
        var svc = Svc;
        var o = Oxcf;
        if (cm.ShowExistingFrame)
        {
            Rc.ThisFrameTarget = 0;
            return true;
        }
        ComputeSourceSadOnepass = o.Mode == EncodeMode.Realtime;
        SetFrameSize();
        if (UseSvc && (svc.TemporalLayerId < svc.NumberTemporalLayers - 1 || svc.CurrentSuperframe < 1))
        {
            ComputeSourceSadOnepass = false;
            if (ContentStateSbFd != null) Array.Clear(ContentStateSbFd);
        }
        LastSource = _unscaledLastSource != null && (o.Content == TuneContent.Screen || (o.Pass == 0 && o.RcMode == RateControlMode.Vbr && o.Mode == EncodeMode.Realtime && o.Speed >= 5)
            || (NoiseEstimate.Enabled && o.NoiseSensitivity == 0) || ComputeSourceSadOnepass) ? _unscaledLastSource : LastSource;
        if (LastSource == null) ComputeSourceSadOnepass = false;
        if (cm.IntraOnlyFrame) Array.Clear(ConsecutiveZeroMv);
        Rc.HighSourceSad = Rc.HybridIntraSceneChange = Rc.ReEncodeMaxQSceneChange = false;
        if (cm.ShowFrame && o.Mode == EncodeMode.Realtime && (o.RcMode == RateControlMode.Vbr || o.Content == TuneContent.Screen || o.Speed >= 5)) DetectSceneOnePass();
        svc.HighSourceSadSuperframe = Rc.HighSourceSad;
        svc.HighNumBlocksWithMotion = Rc.HighNumBlocksWithMotion;
        if (svc.HighSourceSadSuperframe && svc.TemporalLayerId > 0 && svc.LayeringMode == Vp9Svc.Bypass)
        {
            bool high = Rc.HighSourceSad;
            ResetTemporalLayers(cm.FrameType == KeyFrame);
            Rc.HighSourceSad = high;
        }
        NoiseEstimate.Update();
        if (o.Pass == 0 && o.RcMode == RateControlMode.Cbr && !cm.IntraOnlyFrame && !Rc.HighSourceSad && !svc.HighSourceSadSuperframe && (!UseSvc || !svc.LayerIsKeyFrame) && DropFrame()) return false;
        SetSizeIndependent();
        int q = SetSizeDependent(out _, out _);
        InitMotionEstimation();
        if (Sf.CopyPartition && PrevPartition == null)
        {
            int blocks = (cm.MiStride >> 3) * ((cm.MiRows >> 3) + 1);
            PrevPartition = new byte[cm.MiStride * cm.MiRows];
            PrevSegmentId = new sbyte[blocks];
            PrevVarianceLow = new byte[blocks * 25];
            CopiedFrameCount = new byte[blocks];
        }
        if (cm.BitDepth == 8 && o.Speed >= 5 && o.Pass == 0 && o.RcMode == RateControlMode.Cbr && o.Content != TuneContent.Screen && o.AqMode == AqMode.CyclicRefresh) UseSkinDetection = true;
        SetFrameQuantizer(q);
        SetupFrame();
        bool sceneChange = Rc.HighSourceSad || (UseSvc && svc.HighSourceSadSuperframe);
        if (Sf.OvershootDetectionCbrRt == OvershootDetection.FastMaxQ && sceneChange && DetectOvershoot(-1, ref q)) SetFrameQuantizer(q);
        if (o.AqMode is AqMode.Variance or AqMode.Equator360 or AqMode.Complexity) SetupAdaptiveQuantization();
        else if (Roi.Enabled && !cm.IntraOnlyFrame)
        {
            if (Roi.Skip[0] == 0) ApplyRoiMap();
            else
            {
                if (o.AqMode == AqMode.CyclicRefresh) Cyclic.Setup();
                if (Rc.FramesSinceKey > Vp9Roi.FramesNoSkippingAfterKey) ApplyRoiMap();
            }
        }
        else if (o.AqMode == AqMode.CyclicRefresh) Cyclic.Setup();
        ApplyActiveMap();
        EncodeFrame();
        if (Sf.OvershootDetectionCbrRt == OvershootDetection.ReEncodeMaxQ && (Rc.HighSourceSad || (UseSvc && svc.HighSourceSadSuperframe)))
        {
            SaveCodingContext();
            int size = PackBitstream(dest, 0) << 3;
            RestoreCodingContext();
            if (DetectOvershoot(size, ref q))
            {
                SetFrameQuantizer(q);
                if (o.AqMode == AqMode.CyclicRefresh) Cyclic.Restart();
                ApplyActiveMap();
                EncodeFrame();
            }
        }
        if (o.AqMode == AqMode.CyclicRefresh && cm.Seg.Enabled && !cm.IntraOnlyFrame) Cyclic.PostEncode();
        return true;

        void SetFrameQuantizer(int q)
        {
            SetQuantizer(q);
            X.SetVariancePartitionThresholds(q, 0);
        }
    }

    /// <summary>big_rate_miss_high_threshold.</summary>
    private int LargeFrameThreshold => IsKfGfArf ? Rc.ThisFrameTarget * 3 / 2 : Rc.ThisFrameTarget * 2;

    /// <summary>two_pass_first_group_inter.</summary>
    private bool IsFirstInterOfGroup()
    {
        if (Oxcf.Pass != 2) return false;
        var gf = TwoPass.GfGroup;
        return gf.Update[gf.Index] == UpdateType.Last && (gf.Index == 0 || gf.Update[gf.Index - 1] != UpdateType.Last);
    }

    /// <summary>recode_loop_test.</summary>
    private bool NeedsRecode(int high, int low, int q, int maxQ, int minQ)
    {
        int size = Rc.ProjectedFrameSize;
        bool bigMiss = !Rc.IsSrcFrameAltRef && (size > LargeFrameThreshold || size < Rc.ThisFrameTarget / 2), tooLarge = size >= Rc.MaxFrameBandwidth;
        if (!(tooLarge || bigMiss || Sf.RecodeLoop == RecodeLoop.All || (Sf.RecodeLoop == RecodeLoop.First && IsFirstInterOfGroup()) || (IsKfGfArf && Sf.RecodeLoop >= RecodeLoop.KfArfGf))) return false;
        if (tooLarge || (Sf.RecodeLoop >= RecodeLoop.KfArfGf && size >= LargeFrameThreshold)) return true;
        if ((size > high && q < maxQ) || (size < low && q > minQ)) return true;
        return Oxcf.RcMode == RateControlMode.Cq && q > Oxcf.CqLevel && size < (Rc.ThisFrameTarget * 7) >> 3;
    }

    /// <summary>get_qstep_adj.</summary>
    private static int QStep(int excess, int limit) => Math.Min(limit != 0 ? (excess + limit / 2) / limit : int.MaxValue, 4);

    /// <summary>encode_with_recode_loop: codes the frame with other quantizers until its size fits.</summary>
    private void EncodeWithRecodeLoop(byte[] dest)
    {
        var cm = Cm;
        if (cm.ShowExistingFrame)
        {
            Rc.ThisFrameTarget = 0;
            return;
        }
        int maxBandwidth = Rc.MaxFrameBandwidth, loops = 0, q = 0, low = 0, high = 0, bottom = 0, top = 0, underLimit = 0, overLimit = 0, size = 0;
        bool overshoot = false, undershoot = false, loop, keeps = false;
        SetSizeIndependent();
        bool enableAcl = Sf.AllowAcl && (cm.FrameType == KeyFrame || TwoPass.GfGroup.Index == 1);
        do
        {
            SetFrameSize();
            if (loops == 0)
            {
                q = SetSizeDependent(out bottom, out top);
                SetMvSearchParameters();
                low = bottom;
                high = top;
                (underLimit, overLimit) = FrameSizeBounds(Rc.ThisFrameTarget);
            }
            if (_unscaledLastSource != null) LastSource = _unscaledLastSource;
            SetQuantizer(q);
            if (loops == 0) SetupFrame();
            SetupAdaptiveQuantization();
            EncodeFrame();
            keeps = Sf.RecodeLoop >= RecodeLoop.KfArfGf;
            if (keeps)
            {
                SaveCodingContext();
                if (!Sf.UseNonrdPickMode) size = PackBitstream(dest, 0);
                Rc.ProjectedFrameSize = size << 3;
                if (overLimit == 0) overLimit = 1;
            }
            int lastQ = q;
            loop = false;
            if (Oxcf.RcMode == RateControlMode.Q) { }
            else if (cm.FrameType == KeyFrame && Rc.ThisKeyFrameForced && Rc.ProjectedFrameSize < Rc.MaxFrameBandwidth)
            {
                // a key frame that has to be here should look like the frame before it
                long error = Math.Max(LumaSse(Source!, cm.NewFrame), 1), highTarget = _ambientError, lowTarget = _ambientError >> 1;
                if ((error > highTarget && Rc.ProjectedFrameSize <= overLimit) || (error > lowTarget && Rc.ProjectedFrameSize <= underLimit))
                {
                    high = q > low ? q - 1 : low;
                    q = Math.Min((int)(q * highTarget / error), (high + low) >> 1);
                }
                else if (error < lowTarget && Rc.ProjectedFrameSize >= underLimit)
                {
                    low = q < high ? q + 1 : high;
                    q = Math.Min((int)(q * lowTarget / error), (high + low + 1) >> 1);
                }
                q = Math.Clamp(q, low, high);
                loop = q != lastQ;
            }
            else if (NeedsRecode(overLimit, underLimit, q, Math.Max(high, top), bottom))
            {
                int retries = 0;
                if (Rc.ProjectedFrameSize > Rc.ThisFrameTarget)
                {
                    if (q == high && (Rc.ProjectedFrameSize >= Rc.MaxFrameBandwidth || (!Rc.IsSrcFrameAltRef && Rc.ProjectedFrameSize >= LargeFrameThreshold)))
                    {
                        int maxRate = Math.Max(1, Math.Min(Rc.MaxFrameBandwidth, LargeFrameThreshold));
                        double value = cm.QIndexToQ(high) * ((double)Rc.ProjectedFrameSize / maxRate);
                        high = Math.Clamp(cm.QToQIndex(value), Rc.BestQuality, Rc.WorstQuality);
                    }
                    low = Math.Min(q + QStep(Rc.ProjectedFrameSize, Rc.ThisFrameTarget), high);
                    UpdateCorrectionFactors();
                    if (undershoot || loops > 1) q = (high + low + 1) / 2;
                    else
                    {
                        q = RegulateQ(Rc.ThisFrameTarget, bottom, Math.Max(high, top));
                        for (; q < low && retries < 10; retries++)
                        {
                            UpdateCorrectionFactors();
                            q = RegulateQ(Rc.ThisFrameTarget, bottom, Math.Max(high, top));
                        }
                    }
                    overshoot = true;
                }
                else
                {
                    high = Math.Max(q - QStep(Rc.ThisFrameTarget, Rc.ProjectedFrameSize), low);
                    UpdateCorrectionFactors();
                    if (overshoot || loops > 1) q = (high + low) / 2;
                    else
                    {
                        q = RegulateQ(Rc.ThisFrameTarget, Math.Min(low, bottom), top);
                        if (Oxcf.RcMode == RateControlMode.Cq && q < low) low = q;
                        for (; q > high && retries < 10; retries++)
                        {
                            UpdateCorrectionFactors();
                            q = RegulateQ(Rc.ThisFrameTarget, Math.Min(low, bottom), top);
                        }
                    }
                    undershoot = true;
                }
                q = Math.Clamp(q, low, high);
                loop = q != lastQ;
            }
            if (Rc.IsSrcFrameAltRef && Rc.ProjectedFrameSize < Rc.MaxFrameBandwidth) loop = false;
            if (loop)
            {
                loops++;
                if (keeps) RestoreCodingContext();
            }
        }
        while (loop);
        Rc.MaxFrameBandwidth = maxBandwidth;
        if (!IsKfGfArf)
        {
            if (!Rc.IsSrcFrameAltRef && q > TwoPass.ActiveWorstQuality) TwoPass.ActiveWorstQuality = q;
            else if (Oxcf.VbrCorpusComplexity != 0 && q == low && Rc.ProjectedFrameSize < Rc.ThisFrameTarget) TwoPass.ActiveWorstQuality = Math.Max(q, TwoPass.ActiveWorstQuality - 1);
        }
        if (enableAcl && ContextModelDifference() >= ContextModelThreshold()) EncodeFrame();
        if (keeps) RestoreCodingContext();
    }

    /// <summary>save_coding_context: what writing a frame changes.</summary>
    private void SaveCodingContext()
    {
        Cm.Seg.PredProbs.CopyTo(_savedSegmentProbs);
        Cm.LastSegMap.CopyTo(_savedSegMap);
        Cm.Lf.LastRefDeltas.CopyTo(_savedRefDeltas);
        Cm.Lf.LastModeDeltas.CopyTo(_savedModeDeltas);
        _savedContext.CopyFrom(Cm.Fc);
    }

    private void RestoreCodingContext()
    {
        _savedSegmentProbs.CopyTo(Cm.Seg.PredProbs);
        _savedSegMap.CopyTo(Cm.LastSegMap);
        _savedRefDeltas.CopyTo(Cm.Lf.LastRefDeltas);
        _savedModeDeltas.CopyTo(Cm.Lf.LastModeDeltas);
        Cm.Fc.CopyFrom(_savedContext);
    }

    /// <summary>set_mb_ssim_rdmult_scaling: smooth blocks get more bits with -tune ssim.</summary>
    private void SetSsimRdMultScaling()
    {
        int cols = (Cm.MiCols + 1) / 2, rows = (Cm.MiRows + 1) / 2;
        double sum = 0;
        for (int row = 0; row < rows; row++)
            for (int col = 0; col < cols; col++)
            {
                double variance = 0, count = 0;
                for (int r = 2 * row; r < Math.Min(Cm.MiRows, 2 * row + 2); r++)
                    for (int c = 2 * col; c < Math.Min(Cm.MiCols, 2 * col + 2); c++)
                    {
                        variance += X.LumaVariance(X.At(Source!, 0, r, c), Block8x8);
                        count += 1.0;
                    }
                variance = variance / count / 64.0;
                variance = 67.035434 * (1 - Math.Exp(-0.0021489 * variance)) + 17.492222;
                SsimRdMultScaling[row * cols + col] = variance;
                sum += Math.Log(variance);
            }
        sum = Math.Exp(sum / (double)(rows * cols));
        foreach (ref double s in SsimRdMultScaling.AsSpan(0, rows * cols)) s /= sum;
    }

    /// <summary>encode_frame_to_data_rate; returns the size, 0 when the frame was dropped.</summary>
    private int EncodeFrameToDataRate(byte[] dest)
    {
        var cm = Cm;
        var seg = cm.Seg;
        if (_extRefreshContextPending)
        {
            cm.RefreshFrameContext = _extRefreshContext;
            _extRefreshContextPending = false;
        }
        if (ExtRefreshFrameFlagsPending) (RefreshLastFrame, RefreshGoldenFrame, RefreshAltRefFrame) = (_extRefreshLast, _extRefreshGolden, _extRefreshAltRef);
        if (!cm.ShowExistingFrame)
        {
            var gf = TwoPass.GfGroup;
            cm.CurFrame.FrameIndex = cm.CurrentVideoFrame + gf.ArfSrcOffset[gf.Index];
            cm.CurFrame.FrameCodingIndex = cm.CurrentFrameCodingIndex;
            for (int r = LastFrame; r <= AltrefFrame; r++)
                if (RefFrameBufIndex(r) is >= 0 and var i) cm.SignBias[r] = cm.CurFrame.FrameIndex < cm.Pictures[i].FrameIndex ? 1 : 0;
        }
        if (cm.CurrentVideoFrame == 0) DeadlineModePreviousFrame = Oxcf.Mode;
        cm.Lf.DeltaUpdate = false;
        if (Oxcf.Pass == 2 && Sf.AdaptiveInterpFilterSearch) Sf.InterpFilterSearchMask = InterpFilterSearchMask();
        if (cm.IntraOnlyFrame)
        {
            ResetSegments();
            Rc.SourceAltRefActive = false;
            cm.ErrorResilient = Oxcf.ErrorResilientMode;
            cm.FrameParallel = Oxcf.FrameParallelDecodingMode;
            if (cm.ErrorResilient)
            {
                cm.FrameParallel = true;
                cm.ResetFrameContext = 0;
                cm.RefreshFrameContext = false;
            }
            else if (cm.IntraOnly) cm.ResetFrameContext = 2;
        }
        if (Oxcf.Tuning == VpxTuning.Ssim) SetSsimRdMultScaling();
        Rd.PredictionTypeThreshes.CopyTo(Rd.PredictionTypeThreshesPrev);
        Rd.FilterThreshes.CopyTo(Rd.FilterThreshesPrev);
        foreach (var t in TileData) t.ThreshFreqFact.CopyTo(t.ThreshFreqFactPrev);
        if (Sf.RecodeLoop != RecodeLoop.Disallow) EncodeWithRecodeLoop(dest);
        else if (!EncodeWithoutRecodeLoop(dest)) return 0;
        if (cm.ShowExistingFrame)
        {
            int shown = cm.RefFrameMap[AltFbIdx];
            cm.Pictures[cm.NewPicture].RefCount--;
            cm.Pictures[cm.NewPicture = shown].RefCount++;
        }
        if (Rc.NextKeyFrameForced && Rc.FramesToKey == 1) _ambientError = LumaSse(Source!, cm.NewFrame);
        if (cm.FrameType == KeyFrame) RefreshLastFrame = true;
        cm.FrameToShow = cm.NewFrame;
        LoopFilterFrame();
        int size = PackBitstream(dest, 0);
        LastFrameDropped = Svc.LastLayerDropped = false;
        if (seg.UpdateMap)
            for (int row = 0; row < cm.MiRows; row++)
                for (int col = 0; col < cm.MiCols; col++) cm.LastSegMap[row * cm.MiCols + col] = (byte)cm.MiGrid[cm.MiOrigin + row * cm.MiStride + col]!.SegmentId;
        UpdateReferences();
        if (!cm.ShowExistingFrame)
        {
            X.CollectCoefCounts(cm.Counts);
            if (!cm.ErrorResilient && !cm.FrameParallel)
            {
                if (!cm.IntraOnlyFrame)
                {
                    Vp9Prob.AdaptModes(cm);
                    Vp9Prob.AdaptMvs(cm, cm.AllowHighPrecisionMv);
                }
                Vp9Prob.AdaptCoefs(cm);
            }
        }
        ExtRefreshFrameFlagsPending = false;
        RefFrameFlags = UsableReferences();
        cm.LastFrameType = cm.FrameType;
        UpdateRateControlAfter(size);
        if (Oxcf.Pass == 0 && !cm.IntraOnlyFrame && !(UseSvc && Svc.LayerIsKeyFrame)) ComputeFrameLowMotion();
        size = Math.Max(1, size);
        seg.UpdateMap = seg.UpdateData = cm.Lf.DeltaUpdate = false;
        (cm.LastWidth, cm.LastHeight) = (cm.Width, cm.Height);
        if (!cm.ShowExistingFrame)
        {
            cm.LastShowFrame = cm.ShowFrame;
            cm.PrevFrame = cm.CurFrame;
        }
        if (cm.ShowFrame)
        {
            if (!cm.ShowExistingFrame) cm.SwapModeInfo();
            if (UseSvc) Svc.IncreaseFrame();
            cm.CurrentVideoFrame++;
        }
        cm.CurrentFrameCodingIndex++;
        if (UseSvc) CurrentLayer.LastFrameType = cm.FrameType;
        ForceUpdateSegmentation = false;
        Svc.PreviousFrameIsIntraOnly = cm.IntraOnly;
        return size;
    }

    // --- pictures in, frames out ---

    /// <summary>vp9_receive_raw_frame.</summary>
    public void ReceiveFrame(Frame frame, int firstPlane, long start, long end, int flags)
    {
        Lookahead ??= new Vp9Lookahead(Oxcf.Width, Oxcf.Height, Cm.SubX, Cm.SubY, Cm.HighBitDepth, Cm.BitDepth, Oxcf.LagInFrames);
        Lookahead.Push(frame, firstPlane, start, end, flags & FlagForceKeyFrame);
        bool is420 = Cm.SubX == 1 && Cm.SubY == 1;
        if ((Cm.Profile & 1) == 0 && !is420) throw new SharpFFException(ErrorCode.InvalidArgument, "Non-4:2:0 color format requires profile 1 or 3");
        if ((Cm.Profile & 1) != 0 && is420) throw new SharpFFException(ErrorCode.InvalidArgument, "4:2:0 color format requires profile 0 or 2");
    }

    /// <summary>adjust_frame_rate: follows the time stamps, smoothly for small changes.</summary>
    private void AdjustFrameRate(LookaheadEntry source)
    {
        long duration;
        int step = 0;
        if (source.Start == _firstTimeStamp)
        {
            duration = source.End - source.Start;
            step = 1;
        }
        else
        {
            long last = _lastEndTimeStamp - _lastTimeStamp;
            duration = source.End - _lastEndTimeStamp;
            if (last != 0) step = (int)((duration - last) * 10 / last);
        }
        if (duration != 0)
        {
            if (step != 0) SetFramerate(10000000.0 / duration);
            else
            {
                double interval = Math.Min((double)(source.End - _firstTimeStamp), 10000000.0), average = 10000000.0 / Framerate;
                average *= interval - average + duration;
                average /= interval;
                SetFramerate(10000000.0 / average);
            }
        }
        _lastTimeStamp = source.Start;
        _lastEndTimeStamp = source.End;
    }

    /// <summary>get_arf_src_index: how far ahead the picture is that is coded now as a hidden reference, 0 for none.</summary>
    private int AltRefSourceIndex()
    {
        if (!IsAltRefEnabled) return 0;
        var gf = TwoPass.GfGroup;
        if (Oxcf.Pass == 2) return gf.Update[gf.Index] == UpdateType.AltRef ? gf.ArfSrcOffset[gf.Index] : 0;
        return Rc.SourceAltRefPending ? Rc.FramesTillGfUpdateDue : 0;
    }

    private VpxFrame? _unscaledLastSource;
    private Vp9TemporalFilter? _temporalFilter;

    /// <summary>vp9_get_compressed_data: codes the next frame; null when more pictures are needed. A size of 0 is a dropped frame.</summary>
    public (int Size, long Start, long End)? GetCompressedData(byte[] dest, bool flush)
    {
        var cm = Cm;
        var o = Oxcf;
        var gop = TwoPass.GfGroup;
        if (IsOnePassSvc) StartLayer();
        SetHighPrecisionMv(true);
        MultiLayerArf = o.Pass == 2 && !UseSvc && o.EnableAutoArf >= 2;
        cm.ResetFrameContext = 0;
        cm.RefreshFrameContext = true;
        if (!IsOnePassSvc)
        {
            RefreshLastFrame = true;
            RefreshGoldenFrame = RefreshAltRefFrame = false;
        }
        int altRef = AltRefSourceIndex();
        for (int i = 0; i <= altRef && altRef != 0; i++)
        {
            if (Lookahead?.Peek(i) is not { } e) break;
            if (e.Flags != FlagForceKeyFrame) continue;
            altRef = 0;
            flush = true;
        }
        if (gop.Index == 1) gop.StackSize = 0;
        VpxFrame? filtered = null;
        LookaheadEntry? source = null, last = null;
        if (altRef != 0)
        {
            source = Lookahead?.Peek(altRef);
            Rc.SourceAltRefPending = false;
            if (source != null)
            {
                _altRefSource = source;
                if (o.Mode != EncodeMode.Realtime && o.ArnrMaxFrames > 0 && o.ArnrStrength > 0)
                {
                    (_temporalFilter ??= new(this)).Run(altRef);
                    filtered = FilteredSource;
                }
                cm.ShowFrame = cm.IntraOnly = false;
                RefreshAltRefFrame = true;
                RefreshGoldenFrame = RefreshLastFrame = false;
                Rc.IsSrcFrameAltRef = false;
            }
        }
        if (source == null)
        {
            if (cm.CurrentVideoFrame > 0 && (last = Lookahead?.Peek(-1)) == null) return null;
            source = Lookahead?.Pop(flush);
            if (source == null) return null;
            cm.ShowFrame = true;
            cm.IntraOnly = false;
            // check_src_altref
            Rc.IsSrcFrameAltRef = o.Pass == 2 ? gop.Update[gop.Index] == UpdateType.Overlay : _altRefSource != null && source == _altRefSource;
            if (Rc.IsSrcFrameAltRef)
            {
                _altRefSource = null;
                RefreshLastFrame = false;
            }
        }
        Source = filtered ?? source.Image;
        _unscaledLastSource = last?.Image;
        ForceKeyFrame = (source.Flags & FlagForceKeyFrame) != 0;
        if (source.Start < _firstTimeStamp) _firstTimeStamp = _lastEndTimeStamp = source.Start;
        if (cm.ShowFrame)
        {
            if (UseSvc && Svc.UseRefFrameConfig && Svc.Duration > 0) SetFramerate(10000000.0 / (o.TimebaseInTsNum / o.TimebaseInTsDen * Svc.Duration));
            else AdjustFrameRate(source);
        }
        if (IsOnePassSvc)
        {
            UpdateTemporalLayerFramerate();
            RestoreLayerContext();
        }
        if (cm.NewPicture >= 0) cm.Pictures[cm.NewPicture].RefCount--;
        cm.NewPicture = cm.GetFreePicture();
        cm.CurFrame = cm.Pictures[cm.NewPicture];
        if (o.Pass == 2 && !UseSvc) GetSecondPassParameters();
        else if (o.Pass == 1) SetFrameSize();
        if (o.EnableKeyframeFiltering && o.Mode != EncodeMode.Realtime && o.Pass != 1 && !UseSvc && !o.IsLossless && cm.FrameType == KeyFrame && o.ArnrMaxFrames > 0 && o.ArnrStrength > 0 && o.Speed < 2)
        {
            (_temporalFilter ??= new(this)).Run(-1);
            Source = FilteredSource;
        }
        if (o.Pass != 1) _level.LimitFrameBandwidth(ref Rc, cm.IntraOnlyFrame, altRef > 0);
        if (Sf.EnableTplModel && gop.Index == 1 && gop.Update[1] == UpdateType.AltRef) SetupTplStats();
        X.FpSrcPred = false;
        int size = 0;
        if (o.Pass == 1) FirstPass(source);
        else
        {
            if (o.Pass == 2)
            {
                AllowEncodeBreakout = true;
                size = EncodeFrameToDataRate(dest);
                UpdateTwoPassAfter();
            }
            else
            {
                if (UseSvc) SetParametersLayered();
                else if (o.RcMode == RateControlMode.Cbr) SetParametersOnePassCbr();
                else SetParametersOnePassVbr();
                size = EncodeFrameToDataRate(dest);
            }
        }
        if (cm.RefreshFrameContext) cm.FrameContexts[cm.FrameContextIdx].CopyFrom(cm.Fc);
        if (IsOnePassSvc) SaveLayerContext();
        if (o.TargetLevel != Vp9Level.Max && o.Pass != 1)
            _level.Update(cm, size, altRef > 0, _lastTimeStamp, _lastEndTimeStamp, _firstTimeStamp, GetRefreshMask(), 1 << LstFbIdx | 1 << GldFbIdx | 1 << AltFbIdx);
        return (size, source.Start, source.End);
    }

    /// <summary>The level of what was coded so far, 0 when it fits none.</summary>
    public int CurrentLevel => _level.Current();
}
