// Port of struct VP9EncoderConfig of libvpx vp9/encoder/vp9_encoder.h (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
namespace SharpFF.Codec.LibVpx;

internal enum EncodeMode { Good, Best, Realtime }
/// <summary>vpx_rc_mode.</summary>
internal enum RateControlMode { Vbr, Cbr, Cq, Q }
internal enum AqMode { None, Variance, Complexity, CyclicRefresh, Equator360, Perceptual, Psnr, Lookahead }
/// <summary>vp9e_tune_content.</summary>
internal enum TuneContent { Default, Screen, Film }
/// <summary>vp8e_tuning.</summary>
internal enum VpxTuning { Psnr, Ssim }

internal sealed class Vp9EncoderConfig
{
    public const int ColorSpaceSrgb = 7;

    public int Profile, BitDepth = 8, Width, Height;
    public bool HighBitDepth;
    public int SubX = 1, SubY = 1;
    public double InitFramerate;
    /// <summary>g_timebase_in_ts: ticks of 1/10000000 s per time stamp of the application, as a fraction.</summary>
    public long TimebaseInTsNum, TimebaseInTsDen;
    public long TargetBandwidth;
    public int NoiseSensitivity, Sharpness, Speed, RcMaxIntraBitratePct;
    public EncodeMode Mode;
    public int Pass;
    public bool AutoKey;
    public int KeyFreq, LagInFrames;
    public RateControlMode RcMode;
    public int UnderShootPct, OverShootPct;
    public long StartingBufferLevelMs, OptimalBufferLevelMs, MaximumBufferSizeMs;
    public int DropFramesWaterMark, FixedQ, WorstAllowedQ, BestAllowedQ, CqLevel;
    public AqMode AqMode;
    public bool AltRefAq, FramePeriodicBoost;
    public int TwoPassVbrBias, TwoPassVbrMinSection, TwoPassVbrMaxSection, VbrCorpusComplexity;
    public int TsNumberLayers = 1;
    public readonly int[] LayerTargetBitrate = new int[12], TsRateDecimator = new int[5];
    public int SsTargetBitrate;
    public int EnableAutoArf;
    public int EncodeBreakout;
    public bool ErrorResilientMode, FrameParallelDecodingMode;
    public int ArnrMaxFrames, ArnrStrength, MinGfInterval, MaxGfInterval;
    public int TileColumns, TileRows;
    public bool EnableTplModel, EnableKeyframeFiltering;
    public int MaxThreads;
    public int TargetLevel;
    public byte[]? TwoPassStatsIn;
    public VpxTuning Tuning;
    public TuneContent Content;
    public int ColorSpace, ColorRange, RenderWidth, RenderHeight;
    public int TemporalLayeringMode;
    public bool RowMt;
    public int DeltaQUv;

    public Vp9EncoderConfig Clone() => (Vp9EncoderConfig)MemberwiseClone();

    public bool IsLossless => BestAllowedQ == 0 && WorstAllowedQ == 0;
}
