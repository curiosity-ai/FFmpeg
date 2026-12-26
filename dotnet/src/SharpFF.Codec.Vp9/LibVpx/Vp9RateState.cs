// Port of libvpx vp9/encoder/vp9_ratectrl.h and of the GF_GROUP and TWO_PASS structures of vp9_firstpass.h (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.LibVpx;

[InlineArray(5)]
internal struct PerRateLevel<T> { private T _0; }
[InlineArray(Vp9Lookahead.MaxLagBuffers + 1)]
internal struct PerLagFrame<T> { private T _0; }

/// <summary>RATE_FACTOR_LEVEL.</summary>
internal static class RateLevel
{
    public const int InterNormal = 0, InterHigh = 1, GfArfLow = 2, GfArfStd = 3, KfStd = 4;
}

/// <summary>RATE_CONTROL. A structure, because each temporal layer has a copy that is put in place for its frames.</summary>
internal struct Vp9RateState
{
    public int BaseFrameTarget, ThisFrameTarget, ProjectedFrameSize, Sb64TargetRate;
    public Pair<int> LastQ, AvgFrameQIndex;
    public int LastBoostedQIndex, LastKfQIndex, GfuBoost, KfBoost;
    public PerRateLevel<double> CorrectionFactors;
    public PerRateLevel<bool> DampedAdjustment;
    public int FramesSinceGolden, FramesTillGfUpdateDue, MinGfInterval, MaxGfInterval, StaticSceneMaxGfInterval, BaselineGfInterval;
    public bool ConstrainedGfGroup, ThisKeyFrameForced, NextKeyFrameForced, SourceAltRefPending, SourceAltRefActive, IsSrcFrameAltRef;
    public int FramesToKey, FramesSinceKey;
    public int AvgFrameBandwidth, MinFrameBandwidth, MaxFrameBandwidth, LastAvgFrameBandwidth;
    public int NiAvQi, NiTotQi, NiFrames;
    public double TotQ, AvgQ;
    public long BufferLevel, BitsOffTarget, VbrBitsOffTarget, VbrBitsOffTargetFast;
    public int DecimationFactor, DecimationCount;
    public int RollingTargetBits, RollingActualBits, LongRollingTargetBits, LongRollingActualBits, RateErrorEstimate;
    public long TotalActualBits, TotalTargetBits, TotalTargetVsActual;
    public int WorstQuality, BestQuality;
    public long StartingBufferLevel, OptimalBufferLevel, MaximumBufferSize;
    /// <summary>Whether the last two frames were too large (-1) or too small (1), and their quantizers.</summary>
    public int Rc1Frame, Rc2Frame, Q1Frame, Q2Frame;
    // one pass
    public int FacActiveWorstInter, FacActiveWorstGf;
    public PerLagFrame<ulong> AvgSourceSad;
    public ulong PrevAvgSourceSadLag;
    public int HighSourceSadLagIndex, CountLastSceneChange, AvgFrameLowMotion, AfRatioOnepassVbr;
    public bool HighNumBlocksWithMotion, AltRefGfGroup, LastFrameIsSrcAltref, HighSourceSad, HybridIntraSceneChange, ReEncodeMaxQSceneChange, ResetHighSourceSad, ForceMaxQ;
    public double PercArfUsage;
    // two pass
    public double ArfActiveBestQualityAdjustmentFactor;
    public int ArfIncreaseActiveBestQuality;
    public bool PreserveArfAsGld, PreserveNextArfAsGld, ShowArfAsGld;
}

/// <summary>FRAME_UPDATE_TYPE.</summary>
internal static class UpdateType
{
    public const int Key = 0, Last = 1, Golden = 2, AltRef = 3, Overlay = 4, MidOverlay = 5, UseBuffer = 6;
}

/// <summary>GF_GROUP: what is planned for the frames of a golden frame group.</summary>
internal sealed class GfGroup
{
    public const int MaxStaticLength = 250, MaxArfLayers = 6;
    private const int Size = MaxStaticLength + 2;
    public int Index;
    public readonly byte[] RateLevel = new byte[Size], Update = new byte[Size], ArfSrcOffset = new byte[Size], LayerDepth = new byte[Size], FrameGopIndex = new byte[Size];
    public readonly int[] BitAllocation = new int[Size], GfuBoost = new int[Size];
    public int FrameStart, FrameEnd;
    public readonly int[] ArfIndexStack = new int[Vp9Lookahead.MaxLagBuffers * 2];
    public int TopArfIdx, StackSize, GroupSize, MaxLayerDepth, AllowedMaxLayerDepth, GroupNoiseEnergy;

    public void Clear()
    {
        foreach (var a in (ReadOnlySpan<byte[]>)[RateLevel, Update, ArfSrcOffset, LayerDepth, FrameGopIndex]) Array.Clear(a);
        foreach (var a in (ReadOnlySpan<int[]>)[BitAllocation, GfuBoost, ArfIndexStack]) Array.Clear(a);
        Index = FrameStart = FrameEnd = TopArfIdx = StackSize = GroupSize = MaxLayerDepth = AllowedMaxLayerDepth = GroupNoiseEnergy = 0;
    }

    public void Set(int i, int update, int rateLevel, int depth, int sourceOffset, int gopIndex)
    {
        Update[i] = (byte)update;
        RateLevel[i] = (byte)rateLevel;
        LayerDepth[i] = (byte)depth;
        ArfSrcOffset[i] = (byte)sourceOffset;
        FrameGopIndex[i] = (byte)gopIndex;
    }

    /// <summary>stack_push.</summary>
    public void Push(int value)
    {
        ArfIndexStack.AsSpan(0, StackSize).CopyTo(ArfIndexStack.AsSpan(1));
        ArfIndexStack[0] = value;
        StackSize++;
    }

    /// <summary>stack_pop.</summary>
    public int Pop()
    {
        int r = ArfIndexStack[0];
        ArfIndexStack.AsSpan(1, StackSize - 1).CopyTo(ArfIndexStack);
        StackSize--;
        return r;
    }
}

/// <summary>TWO_PASS.</summary>
internal sealed class Vp9TwoPassState
{
    public uint SectionIntraRating, KeyFrameSectionIntraRating;
    public Vp9FirstPassStats TotalStats, ThisFrameStats, TotalLeftStats;
    public Vp9FirstPassStats[] Stats = [];
    /// <summary>The next frame of <see cref="Stats"/>.</summary>
    public int StatsIn;
    public bool FirstPassDone;
    public long BitsLeft;
    public double MeanModScore, NormalizedScoreLeft, MbAvEnergy, MbSmoothPct;
    public bool IsGraphics;
    public long KfGroupBits;
    public double KfGroupErrorLeft, BpmFactor;
    public int RollingArfGroupTargetBits, RollingArfGroupActualBits, SrUpdateLag;
    public int KfZeroMotionPct, LastKfGroupZeroMotionPct, ActiveWorstQuality, BaselineActiveWorstQuality, ExtendMinQ, ExtendMaxQ, ExtendMinQFast, ArnrStrengthAdjustment;
    public readonly int[] LastQIndexOfArfLayer = new int[GfGroup.MaxArfLayers];
    public readonly GfGroup GfGroup = new();
    public double ErrPerMb, SrDefaultDecayLimit, SrDiffFactor, KfErrPerMb, KfFrameMinBoost, KfFrameMaxBoostFirst, KfFrameMaxBoostSubs, KfMaxTotalBoost, GfMaxTotalBoost, GfFrameMaxBoost,
        ZmFactor, ActiveWqFactor;
}
