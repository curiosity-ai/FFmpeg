// Port of libvpx vp8/common/onyx.h, vp8/encoder/onyx_int.h and vp8/common/onyxc_int.h (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.InteropServices;

namespace SharpFF.Codec.LibVpx;

/// <summary>MODE_ of VP8_CONFIG, in the order of C: the first three code in one pass.</summary>
internal enum Vp8Mode { Realtime, GoodQuality, BestQuality, FirstPass, SecondPass, SecondPassBest }

/// <summary>VP8_CONFIG. Quantizers are those of the application (0 to 63) until <see cref="Vp8Encoder.ChangeConfig"/> has taken a copy.</summary>
internal sealed class Vp8EncoderConfig
{
    public int Version, Width, Height;
    public SharpFF.Util.Rational TimeBase;
    /// <summary>In kbit/s, in bit/s in the copy of the encoder.</summary>
    public uint TargetBandwidth;
    public int NoiseSensitivity, Sharpness, CpuUsed;
    public uint MaxIntraBitratePct;
    public Vp8Mode Mode;
    public bool AutoKey;
    public int KeyFreq;
    public bool AllowLag;
    public int LagInFrames;
    public RateControlMode RcMode;
    public int UnderShootPct, OverShootPct;
    public long StartingBufferLevel, OptimalBufferLevel, MaximumBufferSize, StartingBufferLevelMs, OptimalBufferLevelMs, MaximumBufferSizeMs;
    public int WorstAllowedQ, BestAllowedQ, CqLevel;
    public bool AllowDropFrames;
    public int DropFramesWaterMark;
    public int TwoPassVbrBias, TwoPassVbrMinSection, TwoPassVbrMaxSection;
    /// <summary>auto_alt_ref.</summary>
    public bool PlayAlternate;
    public uint EncodeBreakout;
    /// <summary>VPX_ERROR_RESILIENT_DEFAULT = 1, VPX_ERROR_RESILIENT_PARTITIONS = 2.</summary>
    public int ErrorResilient;
    public int Threads, TokenPartitions;
    public int ArnrMaxFrames, ArnrStrength, ArnrType;
    public byte[]? TwoPassStatsIn;
    public VpxTuning Tuning;
    public int NumberOfLayers = 1, Periodicity;
    public readonly int[] TargetBitrate = new int[5], RateDecimator = new int[5], LayerId = new int[16];
    public int ScreenContentMode;

    public Vp8EncoderConfig Clone() => (Vp8EncoderConfig)MemberwiseClone();
}

/// <summary>SPEED_FEATURES.</summary>
[StructLayout(LayoutKind.Auto)]
internal struct Vp8SpeedFeatures
{
    public bool Rd, ImprovedQuant, IterativeSubPixel, HalfPixelSearch, QuarterPixelSearch, AutoFilter, OptimizeCoefficients, UseFastQuantForPick, NoSkipBlock4x4Search, ImprovedMvPred;
    /// <summary>NSTEP or HEX.</summary>
    public bool HexSearch;
    /// <summary>1 for all pictures, 2 for key, golden and alternate ones.</summary>
    public int RecodeLoop;
    public int FirstStep, MaxStepSearchSteps;
}

/// <summary>LAYER_CONTEXT: the state of the rate control of a temporal layer.</summary>
internal sealed class Vp8LayerContext
{
    public double Framerate;
    public int TargetBandwidth;
    public long StartingBufferLevel, OptimalBufferLevel, MaximumBufferSize, StartingBufferLevelMs, OptimalBufferLevelMs, MaximumBufferSizeMs;
    public int AvgFrameSizeForLayer;
    public long BufferLevel, BitsOffTarget, TotalActualBits;
    public int ActiveWorstQuality, ActiveBestQuality, NiAvQi, NiTotQi, NiFrames, AvgFrameQIndex;
    public double RateCorrectionFactor, KeyFrameRateCorrectionFactor, GfRateCorrectionFactor;
    public int ZbinOverQuant, InterFrameTarget;
    public long TotalByteCount;
    public int FilterLevel, FramesSinceLastDropOvershoot;
    public bool ForceMaxQp;
    public int LastFramePercentIntra;
    public int LastQKey, LastQInter;
    public readonly int[] RefFrameUsage = new int[4];
}
