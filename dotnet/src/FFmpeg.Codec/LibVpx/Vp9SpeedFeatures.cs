// Port of libvpx vp9/encoder/vp9_speed_features.{c,h} (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using static FFmpeg.Codec.LibVpx.Vp9Const;

namespace FFmpeg.Codec.LibVpx;

internal enum RecodeLoop { Disallow, KfMaxBw, KfArfGf, First, All }
internal enum AutoMinMaxMode { NotInUse, RelaxedNeighbours, StrictNeighbours }
internal enum LpfPickMethod { FullImage, SubImage, FromQ, Minimal }
internal enum PartitionSearchType { Search, Fixed, Reference, VarBased, SourceVarBased, MlBased }
internal enum OvershootDetection { None, FastMaxQ, ReEncodeMaxQ }
internal enum TrellisMethod { Disabled, Enabled, SourceVariance, ResidualMse }

/// <summary>SPEED_FEATURES: which shortcuts the encoder takes, from the deadline and the speed of the configuration.</summary>
internal sealed class Vp9SpeedFeatures
{
    public const int IntraAll = 0x3FF, IntraDc = 1 << DcPred, IntraDcTm = IntraDc | 1 << TmPred, IntraDcHV = IntraDc | 1 << VPred | 1 << HPred, IntraDcTmHV = IntraDcHV | 1 << TmPred;
    public const int InterAll = 1 << NearestMv | 1 << NearMv | 1 << ZeroMv | 1 << NewMv, InterNearestNewZero = 1 << NearestMv | 1 << ZeroMv | 1 << NewMv;
    public const int ThrLast = 0, ThrGold = 1, ThrAltr = 2, ThrCompLa = 3, ThrCompGa = 4, ThrIntra = 5;
    public const int DisableCompoundSplit = 1 << ThrCompGa | 1 << ThrCompLa, LastAndIntraSplitOnly = DisableCompoundSplit | 1 << ThrAltr | 1 << ThrGold,
        DisableAllInterSplit = LastAndIntraSplitOnly | 1 << ThrLast, DisableAllSplit = DisableAllInterSplit | 1 << ThrIntra;
    public const int UseFullRd = 0, UseLargestAll = 1, UseTx8x8 = 2;
    public const int FlagEarlyTerminate = 1, FlagSkipCompBestIntra = 2, FlagSkipIntraBestInter = 8, FlagSkipIntraDirMismatch = 16, FlagSkipIntraLowVar = 32;
    public const int Use2Taps = 0, Use4Taps = 1, Use8Taps = 2, Use8TapsSharp = 3;
    public const int MaxModes = 30;

    public struct MvFeatures
    {
        public SearchMethod SearchMethod;
        public bool ReduceFirstStepSize, AutoMvStepSize, EnableAdaptiveSubpelForceStop, UseDownsampledSad;
        public SubpelMethod SubpelSearchMethod;
        public int SubpelSearchLevel, SubpelForceStop, FullpelSearchStepParam;
        /// <summary>adapt_subpel_force_stop.</summary>
        public int AdaptMvThresh, ForceStopBelow, ForceStopAbove;
    }

    public MvFeatures Mv;
    public bool FrameParameterUpdate, OptimizeCoefficients, StaticSegmentation, AdaptiveRdThreshRowMt, SkipEncodeSb, SkipEncodeFrame, AllowSkipRecode;
    public RecodeLoop RecodeLoop;
    public int CompInterJointSearchIterLevel, AdaptiveRdThresh, CoeffProbAppxStep;
    public TrellisMethod TrellisMethod;
    public double TrellisThresh;
    public bool AllowAcl, EnableTplModel, AllowTxfmDomainDistortion;
    public double TxDomainThresh;
    public int LfMotionThreshold, TxSizeSearchMethod, TxSizeSearchDepth;
    public bool UseLp32x32Fdct, ReferenceMasking, UseSquarePartitionOnly, LessRectangularCheck, PruneRefFrameForRectPartitions;
    public int ModeSkipStart;
    public PartitionSearchType PartitionSearchType;
    public int AlwaysThisBlockSize, UseSquareOnlyThreshHigh, UseSquareOnlyThreshLow;
    public AutoMinMaxMode AutoMinMaxPartitionSize;
    public int RdAutoPartitionMinLimit, DefaultMinPartitionSize, DefaultMaxPartitionSize;
    public bool AdjustPartitioningFromLastFrame, AdaptiveMotionSearch, EnhancedFullPixelMotionSearch;
    public int LastPartitioningRedoFrequency, DisableSplitMask, ExhaustiveSearchesThresh;
    public readonly (int Range, int Interval)[] MeshPatterns = new (int, int)[4];
    public bool ScheduleModeSearch, AdaptiveModeSearch, PruneSingleModeByMvDiff, EarlyTermInterpSearchPlaneRd, CbPartitionSearch, MotionFieldModeSearch, AltRefSearchFp, UseQuantFp, ForceFrameBoost;
    public int AdaptivePredInterpFilter, CbPredFilterSearch, MaxDeltaQIndex, ModeSearchSkipFlags;
    public uint DisableFilterSearchVarThresh;
    public readonly int[] IntraYModeMask = new int[TxSizes], IntraUvModeMask = new int[TxSizes], IntraYModeBsizeMask = new int[BlockSizes], InterModeMask = new int[BlockSizes];
    public bool UseRdBreakout, UseUvIntraRdEstimate, FastCoefUpdates, UseNonrdPickMode, UseFastCoefCosting, ReuseInterPredSby, TxSizeSearchBreakout, AdaptiveInterpFilterSearch;
    public LpfPickMethod LpfPick;
    public int RecodeToleranceLow, RecodeToleranceHigh, MaxIntraBsize, SearchTypeCheckFrequency, EncodeBreakoutThresh, DefaultInterpFilter, InterpFilterSearchMask;
    /// <summary>partition_search_breakout_thr.</summary>
    public long BreakoutDist;
    public int BreakoutRate;
    /// <summary>rd_ml_partition.</summary>
    public bool MlSearchBreakout, MlSearchEarlyTermination, MlVarPruning;
    public readonly float[] MlSearchBreakoutThresh = new float[3];
    public readonly int[] MlPruneRectThresh = new int[4];
    public bool SimpleModelRdFromVar, ShortCircuitFlatBlocks, LimitNewmvEarlyExit, BiasGolden, BaseMvAggressive, CopyPartition, UseSourceSad, UseSimpleBlockYrd, AdaptPartitionSourceSad;
    public int ShortCircuitLowTempVar, AdaptPartitionThresh;
    public bool UseAltrefOnepass, UseCompoundNonrdPickmode, NonrdKeyframe, Disable16x16PartNonkey, DisableGoldenRef, NonrdUseMlPartition, ForceSmoothInterpol, RtIntraDcOnlyLowContent;
    public OvershootDetection OvershootDetectionCbrRt;
    public int UseAccurateSubpelSearch, VariancePartThreshMult;
    public SearchMethod TemporalFilterSearchMethod;

    private static ReadOnlySpan<byte> BestMesh => [64, 4, 28, 2, 15, 1, 7, 1, 64, 8, 28, 4, 15, 1, 7, 1];
    private static ReadOnlySpan<byte> GoodMesh => [64, 8, 28, 4, 15, 1, 7, 1, 64, 8, 14, 2, 7, 1, 7, 1, 64, 16, 24, 8, 12, 4, 7, 1];

    private void SetMesh(ReadOnlySpan<byte> table, int level)
    {
        for (int i = 0; i < 4; i++) MeshPatterns[i] = (table[level * 8 + 2 * i], table[level * 8 + 2 * i + 1]);
    }

    private static int PartitionMinLimit(int area) => area < 1280 * 720 ? Block4x4 : area < 1920 * 1080 ? Block8x8 : Block16x16;

    private void SetBreakoutThresh(float a, float b, float c) => (MlSearchBreakoutThresh[0], MlSearchBreakoutThresh[1], MlSearchBreakoutThresh[2]) = (a, b, c);

    // --- features that depend on the size of the frame ---

    private void GoodDependent(Vp9Encoder cpi, int speed)
    {
        var cm = cpi.Cm;
        int min = Math.Min(cm.Width, cm.Height);
        bool p480 = min >= 480, p720 = min >= 720, p1080 = min >= 1080, p2160 = min >= 2160, boosted = cpi.FrameIsBoosted;
        BreakoutDist = 1 << 20;
        BreakoutRate = 80;
        UseSquareOnlyThreshHigh = BlockSizes;
        UseSquareOnlyThreshLow = Block4x4;
        if (p480)
        {
            MlSearchEarlyTermination = true;
            RecodeToleranceHigh = 45;
        }
        else UseSquareOnlyThreshHigh = Block32x32;
        if (p720) AltRefSearchFp = true;
        if (!p1080)
        {
            MlSearchBreakout = true;
            if (p720) SetBreakoutThresh(0, 0, 0);
            else SetBreakoutThresh(2.5f, 1.5f, 1.5f);
        }
        if (!p720) PruneSingleModeByMvDiff = !p480 || !boosted;
        if (speed >= 1)
        {
            MlSearchEarlyTermination = false;
            MlSearchBreakout = true;
            UseSquareOnlyThreshHigh = p480 ? Block64x64 : Block32x32;
            UseSquareOnlyThreshLow = Block16x16;
            if (p720)
            {
                DisableSplitMask = cm.ShowFrame ? DisableAllSplit : DisableAllInterSplit;
                BreakoutDist = 1 << 22;
                SetBreakoutThresh(-5, -5, -9);
            }
            else
            {
                DisableSplitMask = DisableCompoundSplit;
                BreakoutDist = 1 << 21;
                SetBreakoutThresh(-1, -1, -1);
            }
            if (cm.HighBitDepth)
                foreach (ref float t in MlSearchBreakoutThresh.AsSpan()) t -= 1;
        }
        if (speed >= 2)
        {
            UseSquareOnlyThreshHigh = Block4x4;
            UseSquareOnlyThreshLow = BlockSizes;
            if (p720)
            {
                DisableSplitMask = cm.ShowFrame ? DisableAllSplit : DisableAllInterSplit;
                AdaptivePredInterpFilter = 0;
                BreakoutDist = 1 << 24;
                BreakoutRate = 120;
                MlSearchBreakout = false;
            }
            else
            {
                DisableSplitMask = LastAndIntraSplitOnly;
                BreakoutDist = 1 << 22;
                BreakoutRate = 100;
                SetBreakoutThresh(0, -1, -4);
            }
            RdAutoPartitionMinLimit = PartitionMinLimit(cm.Width * cm.Height);
            if (p2160)
            {
                UseSquarePartitionOnly = true;
                IntraYModeMask[Tx32x32] = IntraUvModeMask[Tx32x32] = IntraDc;
                AltRefSearchFp = true;
                CbPredFilterSearch = 2;
                AdaptiveInterpFilterSearch = true;
                DisableSplitMask = DisableAllSplit;
            }
        }
        if (speed >= 3)
        {
            MlSearchBreakout = false;
            if (p720)
            {
                DisableSplitMask = DisableAllSplit;
                ScheduleModeSearch = cm.BaseQIndex < 220;
                BreakoutDist = 1 << 25;
                BreakoutRate = 200;
            }
            else
            {
                MaxIntraBsize = Block32x32;
                DisableSplitMask = DisableAllInterSplit;
                ScheduleModeSearch = cm.BaseQIndex < 175;
                BreakoutDist = 1 << 23;
                BreakoutRate = 120;
            }
        }
        if (speed >= 1 && cpi.Oxcf.Pass == 2 && (cpi.TwoPass.IsGraphics || cpi.InternalImageEdge())) DisableSplitMask = DisableCompoundSplit;
        if (speed >= 4)
        {
            BreakoutRate = 300;
            BreakoutDist = p720 ? 1 << 26 : 1 << 24;
            DisableSplitMask = DisableAllSplit;
        }
        if (speed >= 5) BreakoutRate = 500;
    }

    private void RealtimeDependent(Vp9Common cm, int speed)
    {
        bool p720 = Math.Min(cm.Width, cm.Height) >= 720;
        if (speed >= 1) DisableSplitMask = p720 ? cm.ShowFrame ? DisableAllSplit : DisableAllInterSplit : DisableCompoundSplit;
        if (speed >= 2) DisableSplitMask = p720 ? cm.ShowFrame ? DisableAllSplit : DisableAllInterSplit : LastAndIntraSplitOnly;
        if (speed >= 5)
        {
            BreakoutRate = 200;
            BreakoutDist = p720 ? 1 << 25 : 1 << 23;
        }
        if (speed >= 7) EncodeBreakoutThresh = p720 ? 800 : 300;
    }

    /// <summary>vp9_set_speed_features_framesize_dependent.</summary>
    public void SetDependent(Vp9Encoder cpi, int speed)
    {
        var oxcf = cpi.Oxcf;
        BreakoutDist = 1 << 19;
        BreakoutRate = 80;
        MlSearchEarlyTermination = MlSearchBreakout = false;
        if (oxcf.Mode == EncodeMode.Realtime) RealtimeDependent(cpi.Cm, speed);
        else if (oxcf.Mode == EncodeMode.Good) GoodDependent(cpi, speed);
        if (DisableSplitMask == DisableAllSplit) AdaptivePredInterpFilter = 0;
        if (cpi.EncodeBreakout != 0 && oxcf.Mode == EncodeMode.Realtime && EncodeBreakoutThresh > cpi.EncodeBreakout) cpi.EncodeBreakout = EncodeBreakoutThresh;
        for (int i = 0; i < 6; i++)
            if ((DisableSplitMask & 1 << i) != 0) cpi.Rd.ThreshMultSub8x8[i] = int.MaxValue;
        if (!AdaptiveRdThreshRowMt && cpi.RowMtBitExact && oxcf.MaxThreads > 1) AdaptiveRdThresh = 0;
    }

    // --- features that do not depend on it, at least by name ---

    private static ReadOnlySpan<double> TxDomThresholds => [99, 14, 12, 8, 4, 0];
    private static ReadOnlySpan<double> QoptThresholds => [99, 12, 10, 4, 2, 0];

    private void Good(Vp9Encoder cpi, int speed)
    {
        var cm = cpi.Cm;
        var oxcf = cpi.Oxcf;
        bool boosted = cpi.FrameIsBoosted, graphics = cpi.TwoPass.IsGraphics;
        AdaptiveInterpFilterSearch = true;
        AdaptivePredInterpFilter = 1;
        AdaptiveRdThresh = 1;
        AdaptiveRdThreshRowMt = false;
        AllowSkipRecode = true;
        LessRectangularCheck = true;
        Mv.AutoMvStepSize = Mv.UseDownsampledSad = true;
        PruneRefFrameForRectPartitions = true;
        TemporalFilterSearchMethod = SearchMethod.Nstep;
        TxSizeSearchBreakout = true;
        UseSquarePartitionOnly = !boosted;
        EarlyTermInterpSearchPlaneRd = true;
        CbPredFilterSearch = 1;
        TrellisMethod = OptimizeCoefficients ? TrellisMethod.ResidualMse : TrellisMethod.Disabled;
        TrellisThresh = boosted ? 4 : 3;
        IntraYModeMask[Tx32x32] = IntraDcHV;
        CompInterJointSearchIterLevel = 1;
        ReferenceMasking = true;
        MlVarPruning = true;
        (MlPruneRectThresh[0], MlPruneRectThresh[1], MlPruneRectThresh[2], MlPruneRectThresh[3]) = (-1, 350, 325, 250);
        ExhaustiveSearchesThresh = graphics ? 1 << 22 : int.MaxValue;
        SetMesh(GoodMesh, 0);
        if (speed >= 1)
        {
            MlVarPruning = !boosted;
            MlPruneRectThresh[1] = MlPruneRectThresh[2] = MlPruneRectThresh[3] = 225;
            UseSquarePartitionOnly = oxcf.Pass == 2 && (graphics || cpi.InternalImageEdge()) ? !boosted : !cm.IntraOnlyFrame;
            AllowTxfmDomainDistortion = true;
            TxDomainThresh = TxDomThresholds[Math.Min(speed, 5)];
            TrellisMethod = OptimizeCoefficients ? TrellisMethod.SourceVariance : TrellisMethod.Disabled;
            TrellisThresh = QoptThresholds[Math.Min(speed, 5)];
            UseRdBreakout = true;
            AdaptiveMotionSearch = true;
            AdaptiveRdThresh = 2;
            Mv.SubpelSearchLevel = 1;
            AllowAcl = false;
            IntraUvModeMask[Tx32x32] = IntraDcHV;
            if (oxcf.Content != TuneContent.Film)
            {
                ModeSkipStart = 10;
                IntraYModeMask[Tx16x16] = IntraUvModeMask[Tx16x16] = IntraDcHV;
            }
            RecodeToleranceLow = 15;
            RecodeToleranceHigh = 30;
            ExhaustiveSearchesThresh = graphics ? 1 << 23 : int.MaxValue;
            UseAccurateSubpelSearch = Use4Taps;
        }
        if (speed >= 2)
        {
            MlVarPruning = false;
            RecodeLoop = oxcf.VbrCorpusComplexity != 0 ? RecodeLoop.First : RecodeLoop.KfArfGf;
            TxSizeSearchMethod = boosted ? UseFullRd : UseLargestAll;
            ModeSearchSkipFlags = cm.FrameType == KeyFrame ? 0 : FlagSkipIntraDirMismatch | FlagSkipIntraBestInter | FlagSkipCompBestIntra | FlagSkipIntraLowVar;
            DisableFilterSearchVarThresh = 100;
            CompInterJointSearchIterLevel = 2;
            AutoMinMaxPartitionSize = AutoMinMaxMode.RelaxedNeighbours;
            RecodeToleranceHigh = 45;
            EnhancedFullPixelMotionSearch = false;
            PruneRefFrameForRectPartitions = false;
            MlPruneRectThresh[1] = MlPruneRectThresh[2] = MlPruneRectThresh[3] = -1;
            Mv.SubpelSearchLevel = 0;
            if (graphics) SetMesh(GoodMesh, 1);
            UseAccurateSubpelSearch = Use2Taps;
        }
        if (speed >= 3)
        {
            UseSquarePartitionOnly = !cm.IntraOnlyFrame;
            TxSizeSearchMethod = cm.IntraOnlyFrame ? UseFullRd : UseLargestAll;
            Mv.SubpelSearchMethod = SubpelMethod.TreePruned;
            AdaptivePredInterpFilter = 0;
            AdaptiveModeSearch = true;
            CbPartitionSearch = !boosted;
            CbPredFilterSearch = 2;
            AltRefSearchFp = true;
            RecodeLoop = RecodeLoop.KfMaxBw;
            AdaptiveRdThresh = 3;
            ModeSkipStart = 6;
            IntraYModeMask[Tx32x32] = IntraUvModeMask[Tx32x32] = IntraDc;
            if (graphics) SetMesh(GoodMesh, 2);
        }
        if (speed >= 4)
        {
            UseSquarePartitionOnly = true;
            TxSizeSearchMethod = UseLargestAll;
            Mv.SearchMethod = SearchMethod.BigDiamond;
            Mv.SubpelSearchMethod = SubpelMethod.TreePrunedMore;
            AdaptiveRdThresh = 4;
            if (cm.FrameType != KeyFrame) ModeSearchSkipFlags |= FlagEarlyTerminate;
            DisableFilterSearchVarThresh = 200;
            UseLp32x32Fdct = true;
            FastCoefUpdates = true;
            UseFastCoefCosting = true;
            MotionFieldModeSearch = !boosted;
        }
        if (speed >= 5)
        {
            OptimizeCoefficients = false;
            Mv.SearchMethod = SearchMethod.Hex;
            DisableFilterSearchVarThresh = 500;
            Array.Fill(IntraYModeMask, IntraDc);
            Array.Fill(IntraUvModeMask, IntraDc);
            Mv.ReduceFirstStepSize = true;
            SimpleModelRdFromVar = true;
        }
    }

    private void Realtime(Vp9Encoder cpi, int speed)
    {
        var cm = cpi.Cm;
        var oxcf = cpi.Oxcf;
        var svc = cpi.Svc;
        bool key = cm.FrameType == KeyFrame, screen = oxcf.Content == TuneContent.Screen, cbr = oxcf.RcMode == RateControlMode.Cbr, vbrLag = oxcf.RcMode == RateControlMode.Vbr && oxcf.LagInFrames > 0;
        int area = cm.Width * cm.Height;
        StaticSegmentation = false;
        AdaptiveRdThresh = 1;
        AdaptiveRdThreshRowMt = false;
        UseFastCoefCosting = true;
        ExhaustiveSearchesThresh = int.MaxValue;
        AllowAcl = CopyPartition = UseSourceSad = UseSimpleBlockYrd = AdaptPartitionSourceSad = UseAltrefOnepass = UseCompoundNonrdPickmode = NonrdKeyframe = false;
        OvershootDetectionCbrRt = OvershootDetection.None;
        Disable16x16PartNonkey = DisableGoldenRef = EnableTplModel = EnhancedFullPixelMotionSearch = false;
        UseAccurateSubpelSearch = Use2Taps;
        NonrdUseMlPartition = false;
        VariancePartThreshMult = 1;
        CbPredFilterSearch = 0;
        ForceSmoothInterpol = RtIntraDcOnlyLowContent = Mv.EnableAdaptiveSubpelForceStop = false;
        if (speed >= 1)
        {
            AllowTxfmDomainDistortion = true;
            TxDomainThresh = 0;
            TrellisMethod = TrellisMethod.Disabled;
            TrellisThresh = 0;
            UseSquarePartitionOnly = !cm.IntraOnlyFrame;
            LessRectangularCheck = true;
            TxSizeSearchMethod = cm.IntraOnlyFrame ? UseFullRd : UseLargestAll;
            UseRdBreakout = true;
            AdaptiveMotionSearch = true;
            AdaptivePredInterpFilter = 1;
            Mv.AutoMvStepSize = true;
            AdaptiveRdThresh = 2;
            IntraYModeMask[Tx32x32] = IntraUvModeMask[Tx32x32] = IntraUvModeMask[Tx16x16] = IntraDcHV;
        }
        if (speed >= 2)
        {
            ModeSearchSkipFlags = key ? 0 : FlagSkipIntraDirMismatch | FlagSkipIntraBestInter | FlagSkipCompBestIntra | FlagSkipIntraLowVar;
            AdaptivePredInterpFilter = 2;
            ReferenceMasking = true;
            DisableFilterSearchVarThresh = 50;
            CompInterJointSearchIterLevel = 2;
            AutoMinMaxPartitionSize = AutoMinMaxMode.RelaxedNeighbours;
            LfMotionThreshold = 7;
            AdjustPartitioningFromLastFrame = true;
            LastPartitioningRedoFrequency = 3;
            UseLp32x32Fdct = true;
            ModeSkipStart = 11;
            IntraYModeMask[Tx16x16] = IntraDcHV;
        }
        if (speed >= 3)
        {
            UseSquarePartitionOnly = true;
            DisableFilterSearchVarThresh = 100;
            UseUvIntraRdEstimate = true;
            SkipEncodeSb = true;
            Mv.SubpelSearchLevel = 0;
            AdaptiveRdThresh = 4;
            ModeSkipStart = 6;
            AllowSkipRecode = false;
            OptimizeCoefficients = false;
            DisableSplitMask = DisableAllSplit;
            LpfPick = LpfPickMethod.FromQ;
        }
        if (speed >= 4)
        {
            if (vbrLag) UseAltrefOnepass = true;
            Mv.SubpelForceStop = QuarterPel;
            Array.Fill(IntraYModeMask, IntraDcHV);
            Array.Fill(IntraUvModeMask, IntraDc);
            IntraYModeMask[Tx32x32] = IntraDc;
            FrameParameterUpdate = false;
            Mv.SearchMethod = SearchMethod.FastHex;
            MaxIntraBsize = Block32x32;
            UseFastCoefCosting = false;
            UseQuantFp = !key;
            InterModeMask.AsSpan(Block32x32).Fill(InterNearestNewZero);
            AdaptiveRdThresh = 2;
            FastCoefUpdates = !key;
            ModeSearchSkipFlags = FlagSkipIntraDirMismatch;
            TxSizeSearchMethod = key ? UseLargestAll : UseTx8x8;
            PartitionSearchType = PartitionSearchType.VarBased;
        }
        if (speed >= 5)
        {
            UseAltrefOnepass = false;
            AutoMinMaxPartitionSize = key ? AutoMinMaxMode.RelaxedNeighbours : AutoMinMaxMode.StrictNeighbours;
            DefaultMaxPartitionSize = Block32x32;
            DefaultMinPartitionSize = Block8x8;
            ForceFrameBoost = key || cpi.Rc.FramesSinceKey % (LastPartitioningRedoFrequency << 1) == 1;
            MaxDeltaQIndex = key ? 20 : 15;
            PartitionSearchType = vbrLag && cpi.Rc.IsSrcFrameAltRef ? PartitionSearchType.VarBased : PartitionSearchType.Reference;
            UseNonrdPickMode = true;
            ReuseInterPredSby = true;
            CoeffProbAppxStep = 4;
            SimpleModelRdFromVar = true;
            if (oxcf.RcMode == RateControlMode.Vbr) Mv.SearchMethod = SearchMethod.Nstep;
            if (!key)
                for (int i = 0; i < BlockSizes; i++)
                    IntraYModeBsizeMask[i] = screen ? i >= Block32x32 ? IntraDcHV : IntraDcTmHV : i > Block16x16 ? IntraDc : IntraDcHV;
            if (screen) ShortCircuitFlatBlocks = true;
            if (cbr && !screen)
            {
                LimitNewmvEarlyExit = true;
                if (!cpi.UseSvc) BiasGolden = true;
            }
            if (!key && cbr && !cpi.Rc.DisableOvershootMaxqCbr)
                OvershootDetectionCbrRt = area <= 352 * 288 && !cpi.UseSvc && !screen ? OvershootDetection.ReEncodeMaxQ : OvershootDetection.FastMaxQ;
            if (vbrLag && cm.Width <= 1280 && cm.Height <= 720) UseAltrefOnepass = UseCompoundNonrdPickmode = true;
            if (area > 1280 * 720) CbPredFilterSearch = 2;
            UseSourceSad = true;
        }
        if (speed >= 6)
        {
            if (vbrLag) UseAltrefOnepass = UseCompoundNonrdPickmode = true;
            PartitionSearchType = PartitionSearchType.VarBased;
            Mv.SearchMethod = SearchMethod.Nstep;
            Mv.ReduceFirstStepSize = true;
            SkipEncodeSb = false;
            AdaptPartitionSourceSad = true;
            AdaptPartitionThresh = area <= 640 * 360 ? 40000 : 60000;
            cpi.ContentStateSbFd ??= new byte[(cm.MiStride >> 3) * ((cm.MiRows >> 3) + 1)];
            if (cbr && !screen) ShortCircuitLowTempVar = 1;
            if (svc.TemporalLayerId > 0)
            {
                AdaptiveRdThresh = 4;
                LimitNewmvEarlyExit = false;
                BaseMvAggressive = true;
            }
            if (!key && cbr && !cpi.Rc.DisableOvershootMaxqCbr) OvershootDetectionCbrRt = OvershootDetection.FastMaxQ;
        }
        if (speed >= 7)
        {
            AdaptPartitionSourceSad = false;
            AdaptiveRdThresh = 3;
            Mv.SearchMethod = SearchMethod.FastDiamond;
            Mv.FullpelSearchStepParam = 10;
            if (svc.NumberTemporalLayers > 2 && svc.TemporalLayerId == 0)
            {
                Mv.SearchMethod = SearchMethod.Nstep;
                Mv.FullpelSearchStepParam = 6;
            }
            if (svc.TemporalLayerId > 0)
            {
                UseSimpleBlockYrd = true;
                if (svc.NonReferenceFrame) Mv.SubpelSearchMethod = SubpelMethod.TreePrunedEvenMore;
            }
            if (cpi.UseSvc && cpi.RowMt && oxcf.MaxThreads > 1) AdaptiveRdThreshRowMt = true;
            cpi.MaxCopiedFrame = 0;
            if (!cpi.LastFrameDropped && (!cpi.UseSvc || !svc.LastLayerDropped))
            {
                CopyPartition = true;
                cpi.MaxCopiedFrame = svc.NumberTemporalLayers > 1 && svc.TemporalLayerId == svc.NumberTemporalLayers - 1 ? 255 : 2;
            }
            if (cpi.UseSvc && svc.UseGfTemporalRefCurrentLayer && svc.TemporalLayerId > 0) cpi.RefFrameFlags &= ~GoldFlag;
            if (area > 640 * 480) CbPredFilterSearch = 2;
        }
        if (speed >= 8)
        {
            AdaptiveRdThresh = 4;
            SkipEncodeSb = true;
            NonrdKeyframe = true;
            if (!cpi.UseSvc) cpi.MaxCopiedFrame = 4;
            if (cpi.RowMt && oxcf.MaxThreads > 1) AdaptiveRdThreshRowMt = true;
            if (!cm.IntraOnlyFrame && area <= 352 * 288) NonrdUseMlPartition = true;
            if (cm.HighBitDepth) NonrdUseMlPartition = false;
            if (screen) Mv.SubpelForceStop = HalfPel;
            RtIntraDcOnlyLowContent = true;
            if (!cpi.UseSvc && cbr && !screen)
            {
                ShortCircuitLowTempVar = 3;
                if (cpi.NoiseEstimate.Enabled && cm.Width >= 1280 && cm.Height >= 720 && cpi.NoiseEstimate.ExtractLevel() >= NoiseLevel.Medium) ShortCircuitLowTempVar = 2;
                AdaptiveRdThresh = area > 352 * 288 ? 1 : 2;
            }
            LimitNewmvEarlyExit = false;
            UseSimpleBlockYrd = true;
            if (area > 352 * 288) CbPredFilterSearch = 2;
        }
        if (speed >= 9)
        {
            if (!key) Array.Fill(IntraYModeBsizeMask, IntraDc);
            CbPredFilterSearch = 2;
            Mv.EnableAdaptiveSubpelForceStop = true;
            Mv.AdaptMvThresh = 1;
            Mv.ForceStopBelow = QuarterPel;
            Mv.ForceStopAbove = HalfPel;
            if (!key && cm.Width >= 320 && cm.Height >= 240) Disable16x16PartNonkey = true;
            if (cbr) DisableGoldenRef = true;
            if (cpi.Rc.AvgFrameLowMotion < 70) DefaultInterpFilter = Bilinear;
            if (area >= 640 * 360) VariancePartThreshMult = 2;
        }
        if (!key && area <= 320 * 240 && PartitionSearchType == PartitionSearchType.VarBased && cpi.Rc.AvgFrameQIndex[InterFrame] > 208 && cm.CurrentVideoFrame > 8) Disable16x16PartNonkey = true;
        if (NonrdUseMlPartition) PartitionSearchType = PartitionSearchType.MlBased;
        if (UseAltrefOnepass)
        {
            if (cpi.Rc.IsSrcFrameAltRef && !key)
            {
                PartitionSearchType = PartitionSearchType.Fixed;
                AlwaysThisBlockSize = Block64x64;
            }
            cpi.CountArfFrameUsage ??= new byte[(cm.MiStride >> 3) * ((cm.MiRows >> 3) + 1)];
            cpi.CountLastgoldenFrameUsage ??= new byte[(cm.MiStride >> 3) * ((cm.MiRows >> 3) + 1)];
        }
        if (svc.PreviousFrameIsIntraOnly)
        {
            PartitionSearchType = PartitionSearchType.Fixed;
            AlwaysThisBlockSize = Block64x64;
        }
        if (screen && oxcf.Speed >= 5 && (svc.HighNumBlocksWithMotion || svc.LastLayerDropped))
        {
            Mv.SearchMethod = SearchMethod.Nstep;
            Mv.FullpelSearchStepParam = 2;
        }
        // cyclic refresh is not used for slow speeds
        if (speed <= 3 && oxcf.AqMode == AqMode.CyclicRefresh) oxcf.AqMode = AqMode.None;
        if (oxcf.Mode != cpi.DeadlineModePreviousFrame) NonrdKeyframe = true;
    }

    /// <summary>vp9_set_speed_features_framesize_independent.</summary>
    public void SetIndependent(Vp9Encoder cpi, int speed)
    {
        var oxcf = cpi.Oxcf;
        var x = cpi.X;
        bool graphics = cpi.TwoPass.IsGraphics;
        FrameParameterUpdate = true;
        Mv.SearchMethod = SearchMethod.Nstep;
        RecodeLoop = RecodeLoop.First;
        Mv.SubpelSearchMethod = SubpelMethod.Tree;
        Mv.SubpelSearchLevel = 2;
        Mv.SubpelForceStop = EighthPel;
        OptimizeCoefficients = !oxcf.IsLossless;
        Mv.ReduceFirstStepSize = Mv.AutoMvStepSize = Mv.UseDownsampledSad = false;
        CoeffProbAppxStep = 1;
        Mv.FullpelSearchStepParam = 6;
        CompInterJointSearchIterLevel = 0;
        TxSizeSearchMethod = UseFullRd;
        UseLp32x32Fdct = AdaptiveMotionSearch = false;
        EnhancedFullPixelMotionSearch = true;
        AdaptivePredInterpFilter = CbPredFilterSearch = 0;
        AdaptiveModeSearch = PruneSingleModeByMvDiff = EarlyTermInterpSearchPlaneRd = CbPartitionSearch = MotionFieldModeSearch = AltRefSearchFp = UseQuantFp = ReferenceMasking = false;
        PartitionSearchType = PartitionSearchType.Search;
        LessRectangularCheck = UseSquarePartitionOnly = false;
        UseSquareOnlyThreshHigh = BlockSizes;
        UseSquareOnlyThreshLow = Block4x4;
        AutoMinMaxPartitionSize = AutoMinMaxMode.NotInUse;
        RdAutoPartitionMinLimit = Block4x4;
        DefaultMaxPartitionSize = Block64x64;
        DefaultMinPartitionSize = Block4x4;
        AdjustPartitioningFromLastFrame = false;
        LastPartitioningRedoFrequency = 4;
        DisableSplitMask = ModeSearchSkipFlags = 0;
        ForceFrameBoost = false;
        MaxDeltaQIndex = 0;
        DisableFilterSearchVarThresh = 0;
        AdaptiveInterpFilterSearch = AllowTxfmDomainDistortion = false;
        TxDomainThresh = 99;
        TrellisMethod = OptimizeCoefficients ? TrellisMethod.Enabled : TrellisMethod.Disabled;
        TrellisThresh = 99;
        AllowAcl = true;
        EnableTplModel = oxcf.EnableTplModel;
        PruneRefFrameForRectPartitions = false;
        TemporalFilterSearchMethod = SearchMethod.Mesh;
        Array.Fill(IntraYModeMask, IntraAll);
        Array.Fill(IntraUvModeMask, IntraAll);
        UseRdBreakout = SkipEncodeSb = UseUvIntraRdEstimate = AllowSkipRecode = false;
        LpfPick = LpfPickMethod.FullImage;
        FastCoefUpdates = UseFastCoefCosting = false;
        ModeSkipStart = MaxModes;
        ScheduleModeSearch = UseNonrdPickMode = false;
        Array.Fill(InterModeMask, InterAll);
        MaxIntraBsize = Block64x64;
        ReuseInterPredSby = false;
        AlwaysThisBlockSize = Block16x16;
        SearchTypeCheckFrequency = 50;
        EncodeBreakoutThresh = 0;
        RecodeToleranceLow = 12;
        RecodeToleranceHigh = 25;
        DefaultInterpFilter = Switchable;
        SimpleModelRdFromVar = ShortCircuitFlatBlocks = LimitNewmvEarlyExit = BiasGolden = BaseMvAggressive = false;
        ShortCircuitLowTempVar = 0;
        Array.Fill(MlPruneRectThresh, -1);
        MlVarPruning = false;
        UseAccurateSubpelSearch = Use8Taps;
        AdaptiveRdThresh = 1;
        TxSizeSearchBreakout = true;
        TxSizeSearchDepth = 2;
        ExhaustiveSearchesThresh = graphics ? 1 << 20 : int.MaxValue;
        SetMesh(BestMesh, graphics ? 0 : 1);
        if (oxcf.Mode == EncodeMode.Realtime) Realtime(cpi, speed);
        else if (oxcf.Mode == EncodeMode.Good) Good(cpi, speed);
        if (oxcf.Pass == 1) OptimizeCoefficients = false;
        if (oxcf.Pass == 0)
        {
            RecodeLoop = RecodeLoop.Disallow;
            OptimizeCoefficients = false;
        }
        x.SubpelMethod = Mv.SubpelForceStop == FullPel ? SubpelMethod.None : Mv.SubpelSearchMethod;
        x.Optimize = OptimizeCoefficients && oxcf.Pass != 1;
        x.MinPartitionSize = DefaultMinPartitionSize;
        x.MaxPartitionSize = DefaultMaxPartitionSize;
        if (!oxcf.FramePeriodicBoost) MaxDeltaQIndex = 0;
        if (!AdaptiveRdThreshRowMt && cpi.RowMtBitExact && oxcf.MaxThreads > 1) AdaptiveRdThresh = 0;
    }
}
