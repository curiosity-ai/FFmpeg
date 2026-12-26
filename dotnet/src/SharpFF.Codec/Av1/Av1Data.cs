// Port of libavcodec/cbs_av1.h (LGPL-2.1-or-later).
using SharpFF.Codec.CPort;
using SharpFF.Util;

namespace SharpFF.Codec.Av1;

internal sealed partial class AV1RawColorConfig
{
    public byte HighBitdepth;
    public byte TwelveBit;
    public byte MonoChrome;
    public byte ColorDescriptionPresentFlag;
    public byte ColorPrimaries;
    public byte TransferCharacteristics;
    public byte MatrixCoefficients;
    public byte ColorRange;
    public byte SubsamplingX;
    public byte SubsamplingY;
    public byte ChromaSamplePosition;
    public byte SeparateUvDeltaQ;
}

internal sealed partial class AV1RawDecoderModelInfo
{
    public byte BufferDelayLengthMinus1;
    public uint NumUnitsInDecodingTick;
    public byte BufferRemovalTimeLengthMinus1;
    public byte FramePresentationTimeLengthMinus1;
}

internal sealed partial class AV1RawFilmGrainParams
{
    public byte ApplyGrain;
    public ushort GrainSeed;
    public byte UpdateGrain;
    public byte FilmGrainParamsRefIdx;
    public byte NumYPoints;
    public readonly byte[] PointYValue = new byte[14];
    public readonly byte[] PointYScaling = new byte[14];
    public byte ChromaScalingFromLuma;
    public byte NumCbPoints;
    public readonly byte[] PointCbValue = new byte[10];
    public readonly byte[] PointCbScaling = new byte[10];
    public byte NumCrPoints;
    public readonly byte[] PointCrValue = new byte[10];
    public readonly byte[] PointCrScaling = new byte[10];
    public byte GrainScalingMinus8;
    public byte ArCoeffLag;
    public readonly byte[] ArCoeffsYPlus128 = new byte[24];
    public readonly byte[] ArCoeffsCbPlus128 = new byte[25];
    public readonly byte[] ArCoeffsCrPlus128 = new byte[25];
    public byte ArCoeffShiftMinus6;
    public byte GrainScaleShift;
    public byte CbMult;
    public byte CbLumaMult;
    public ushort CbOffset;
    public byte CrMult;
    public byte CrLumaMult;
    public ushort CrOffset;
    public byte OverlapFlag;
    public byte ClipToRestrictedRange;
}

internal sealed partial class AV1RawFrame
{
    public readonly AV1RawFrameHeader Header = new();
}

internal sealed partial class AV1RawFrameHeader
{
    public byte ShowExistingFrame;
    public byte FrameToShowMapIdx;
    public uint FramePresentationTime;
    public uint DisplayFrameId;
    public byte FrameType;
    public byte ShowFrame;
    public byte ShowableFrame;
    public byte ErrorResilientMode;
    public byte DisableCdfUpdate;
    public byte AllowScreenContentTools;
    public byte ForceIntegerMv;
    public uint CurrentFrameId;
    public byte FrameSizeOverrideFlag;
    public byte OrderHint;
    public byte BufferRemovalTimePresentFlag;
    public readonly uint[] BufferRemovalTime = new uint[32];
    public byte PrimaryRefFrame;
    public ushort FrameWidthMinus1;
    public ushort FrameHeightMinus1;
    public byte UseSuperres;
    public byte CodedDenom;
    public byte RenderAndFrameSizeDifferent;
    public ushort RenderWidthMinus1;
    public ushort RenderHeightMinus1;
    public readonly byte[] FoundRef = new byte[7];
    public byte RefreshFrameFlags;
    public byte AllowIntrabc;
    public readonly byte[] RefOrderHint = new byte[8];
    public byte FrameRefsShortSignaling;
    public byte LastFrameIdx;
    public byte GoldenFrameIdx;
    public readonly sbyte[] RefFrameIdx = new sbyte[7];
    public readonly uint[] DeltaFrameIdMinus1 = new uint[7];
    public byte AllowHighPrecisionMv;
    public byte IsFilterSwitchable;
    public byte InterpolationFilter;
    public byte IsMotionModeSwitchable;
    public byte UseRefFrameMvs;
    public byte DisableFrameEndUpdateCdf;
    public byte UniformTileSpacingFlag;
    public byte TileColsLog2;
    public byte TileRowsLog2;
    public readonly byte[] TileStartColSb = new byte[64];
    public readonly byte[] TileStartRowSb = new byte[64];
    public readonly byte[] WidthInSbsMinus1 = new byte[64];
    public readonly byte[] HeightInSbsMinus1 = new byte[64];
    public ushort ContextUpdateTileId;
    public byte TileSizeBytesMinus1;
    public ushort TileCols;
    public ushort TileRows;
    public byte BaseQIdx;
    public sbyte DeltaQYDc;
    public byte DiffUvDelta;
    public sbyte DeltaQUDc;
    public sbyte DeltaQUAc;
    public sbyte DeltaQVDc;
    public sbyte DeltaQVAc;
    public byte UsingQmatrix;
    public byte QmY;
    public byte QmU;
    public byte QmV;
    public byte SegmentationEnabled;
    public byte SegmentationUpdateMap;
    public byte SegmentationTemporalUpdate;
    public byte SegmentationUpdateData;
    public readonly byte[] FeatureEnabled = new byte[64];
    public readonly short[] FeatureValue = new short[64];
    public byte DeltaQPresent;
    public byte DeltaQRes;
    public byte DeltaLfPresent;
    public byte DeltaLfRes;
    public byte DeltaLfMulti;
    public readonly byte[] LoopFilterLevel = new byte[4];
    public byte LoopFilterSharpness;
    public byte LoopFilterDeltaEnabled;
    public byte LoopFilterDeltaUpdate;
    public readonly byte[] UpdateRefDelta = new byte[8];
    public readonly sbyte[] LoopFilterRefDeltas = new sbyte[8];
    public readonly byte[] UpdateModeDelta = new byte[2];
    public readonly sbyte[] LoopFilterModeDeltas = new sbyte[2];
    public byte CdefDampingMinus3;
    public byte CdefBits;
    public readonly byte[] CdefYPriStrength = new byte[8];
    public readonly byte[] CdefYSecStrength = new byte[8];
    public readonly byte[] CdefUvPriStrength = new byte[8];
    public readonly byte[] CdefUvSecStrength = new byte[8];
    public readonly byte[] LrType = new byte[3];
    public byte LrUnitShift;
    public byte LrUvShift;
    public byte TxMode;
    public byte ReferenceSelect;
    public byte SkipModePresent;
    public byte AllowWarpedMotion;
    public byte ReducedTxSet;
    public readonly byte[] IsGlobal = new byte[8];
    public readonly byte[] IsRotZoom = new byte[8];
    public readonly byte[] IsTranslation = new byte[8];
    public readonly uint[] GmParams = new uint[48];
    public readonly AV1RawFilmGrainParams FilmGrain = new();
}

internal sealed partial class AV1RawMetadata
{
    public ulong MetadataType;
    public readonly AV1RawMetadataMetadata Metadata = new();
}

internal sealed partial class AV1RawMetadataHDRCLL
{
    public ushort MaxCll;
    public ushort MaxFall;
}

internal sealed partial class AV1RawMetadataHDRMDCV
{
    public readonly ushort[] PrimaryChromaticityX = new ushort[3];
    public readonly ushort[] PrimaryChromaticityY = new ushort[3];
    public ushort WhitePointChromaticityX;
    public ushort WhitePointChromaticityY;
    public uint LuminanceMax;
    public uint LuminanceMin;
}

internal sealed partial class AV1RawMetadataITUTT35
{
    public byte ItuTT35CountryCode;
    public byte ItuTT35CountryCodeExtensionByte;
}

internal sealed partial class AV1RawMetadataScalability
{
    public byte ScalabilityModeIdc;
    public byte SpatialLayersCntMinus1;
    public byte SpatialLayerDimensionsPresentFlag;
    public byte SpatialLayerDescriptionPresentFlag;
    public byte TemporalGroupDescriptionPresentFlag;
    public byte ScalabilityStructureReserved3bits;
    public readonly ushort[] SpatialLayerMaxWidth = new ushort[4];
    public readonly ushort[] SpatialLayerMaxHeight = new ushort[4];
    public readonly byte[] SpatialLayerRefId = new byte[4];
    public byte TemporalGroupSize;
    public readonly byte[] TemporalGroupTemporalId = new byte[255];
    public readonly byte[] TemporalGroupTemporalSwitchingUpPointFlag = new byte[255];
    public readonly byte[] TemporalGroupSpatialSwitchingUpPointFlag = new byte[255];
    public readonly byte[] TemporalGroupRefCnt = new byte[255];
    public readonly byte[] TemporalGroupRefPicDiff = new byte[1785];
}

internal sealed partial class AV1RawMetadataTimecode
{
    public byte CountingType;
    public byte FullTimestampFlag;
    public byte DiscontinuityFlag;
    public byte CntDroppedFlag;
    public ushort NFrames;
    public byte SecondsValue;
    public byte MinutesValue;
    public byte HoursValue;
    public byte SecondsFlag;
    public byte MinutesFlag;
    public byte HoursFlag;
    public byte TimeOffsetLength;
    public uint TimeOffsetValue;
}

internal sealed partial class AV1RawMetadataUnknown
{
}

internal sealed partial class AV1RawOBUHeader
{
    public byte ObuForbiddenBit;
    public byte ObuType;
    public byte ObuExtensionFlag;
    public byte ObuHasSizeField;
    public byte ObuReserved1bit;
    public byte TemporalId;
    public byte SpatialId;
    public byte ExtensionHeaderReserved3bits;
}

internal sealed partial class AV1RawSequenceHeader
{
    public byte SeqProfile;
    public byte StillPicture;
    public byte ReducedStillPictureHeader;
    public byte TimingInfoPresentFlag;
    public byte DecoderModelInfoPresentFlag;
    public byte InitialDisplayDelayPresentFlag;
    public byte OperatingPointsCntMinus1;
    public readonly AV1RawTimingInfo TimingInfo = new();
    public readonly AV1RawDecoderModelInfo DecoderModelInfo = new();
    public readonly ushort[] OperatingPointIdc = new ushort[32];
    public readonly byte[] SeqLevelIdx = new byte[32];
    public readonly byte[] SeqTier = new byte[32];
    public readonly byte[] DecoderModelPresentForThisOp = new byte[32];
    public readonly uint[] DecoderBufferDelay = new uint[32];
    public readonly uint[] EncoderBufferDelay = new uint[32];
    public readonly byte[] LowDelayModeFlag = new byte[32];
    public readonly byte[] InitialDisplayDelayPresentForThisOp = new byte[32];
    public readonly byte[] InitialDisplayDelayMinus1 = new byte[32];
    public byte FrameWidthBitsMinus1;
    public byte FrameHeightBitsMinus1;
    public ushort MaxFrameWidthMinus1;
    public ushort MaxFrameHeightMinus1;
    public byte FrameIdNumbersPresentFlag;
    public byte DeltaFrameIdLengthMinus2;
    public byte AdditionalFrameIdLengthMinus1;
    public byte Use128x128Superblock;
    public byte EnableFilterIntra;
    public byte EnableIntraEdgeFilter;
    public byte EnableInterintraCompound;
    public byte EnableMaskedCompound;
    public byte EnableWarpedMotion;
    public byte EnableDualFilter;
    public byte EnableOrderHint;
    public byte EnableJntComp;
    public byte EnableRefFrameMvs;
    public byte SeqChooseScreenContentTools;
    public byte SeqForceScreenContentTools;
    public byte SeqChooseIntegerMv;
    public byte SeqForceIntegerMv;
    public byte OrderHintBitsMinus1;
    public byte EnableSuperres;
    public byte EnableCdef;
    public byte EnableRestoration;
    public readonly AV1RawColorConfig ColorConfig = new();
    public byte FilmGrainParamsPresent;
}

internal sealed partial class AV1RawTileGroup
{
    public byte TileStartAndEndPresentFlag;
    public ushort TgStart;
    public ushort TgEnd;
}

internal sealed partial class AV1RawTileList
{
    public byte OutputFrameWidthInTilesMinus1;
    public byte OutputFrameHeightInTilesMinus1;
    public ushort TileCountMinus1;
}

internal sealed partial class AV1RawTimingInfo
{
    public uint NumUnitsInDisplayTick;
    public uint TimeScale;
    public byte EqualPictureInterval;
    public uint NumTicksPerPictureMinus1;
}

internal sealed partial class AV1ReferenceFrameState
{
    public int Valid;
    public int FrameId;
    public int UpscaledWidth;
    public int FrameWidth;
    public int FrameHeight;
    public int RenderWidth;
    public int RenderHeight;
    public int FrameType;
    public int SubsamplingX;
    public int SubsamplingY;
    public int BitDepth;
    public int OrderHint;
    public readonly int[] SavedOrderHints = new int[8];
    public readonly sbyte[] LoopFilterRefDeltas = new sbyte[8];
    public readonly sbyte[] LoopFilterModeDeltas = new sbyte[2];
    public readonly byte[] FeatureEnabled = new byte[64];
    public readonly short[] FeatureValue = new short[64];
}

internal sealed partial class Av1Cbs
{
    public AV1RawSequenceHeader SequenceHeader = null!;
    public int SeenFrameHeader;
    public int TemporalId;
    public int SpatialId;
    public int BitDepth;
    public int OrderHint;
    public int FrameWidth;
    public int FrameHeight;
    public int UpscaledWidth;
    public int RenderWidth;
    public int RenderHeight;
    public int NumPlanes;
    public int CodedLossless;
    public int AllLossless;
    public int TileCols;
    public int TileRows;
    public int TileNum;
    public readonly int[] OrderHints = new int[8];
    public readonly int[] RefFrameSignBias = new int[8];
    public readonly AV1ReferenceFrameState[] Ref = Mem.NewArray<AV1ReferenceFrameState>(8);
    public readonly sbyte[] LoopFilterRefDeltas = new sbyte[8];
    public readonly sbyte[] LoopFilterModeDeltas = new sbyte[2];
    public readonly byte[] FeatureEnabled = new byte[64];
    public readonly short[] FeatureValue = new short[64];
}

internal sealed partial class AV1RawMetadataMetadata
{
    public readonly AV1RawMetadataHDRCLL HdrCll = new();
    public readonly AV1RawMetadataHDRMDCV HdrMdcv = new();
    public readonly AV1RawMetadataScalability Scalability = new();
    public readonly AV1RawMetadataITUTT35 ItutT35 = new();
    public readonly AV1RawMetadataTimecode Timecode = new();
    public readonly AV1RawMetadataUnknown Unknown = new();
}

internal static partial class Av1
{
    internal const int AV1_OBU_PADDING = 15;
    internal const int AVCOL_PRI_UNSPECIFIED = 2;
    internal const int AVCOL_TRC_UNSPECIFIED = 2;
    internal const int AVCOL_SPC_UNSPECIFIED = 2;
    internal const int AV1_CSP_UNKNOWN = 0;
    internal const int AVCOL_PRI_BT709 = 1;
    internal const int AVCOL_TRC_IEC61966_2_1 = 13;
    internal const int AVCOL_SPC_RGB = 0;
    internal const int AV1_CSP_COLOCATED = 2;
    internal const int AV1_SELECT_SCREEN_CONTENT_TOOLS = 2;
    internal const int AV1_SELECT_INTEGER_MV = 2;
    internal const int AV1_REFS_PER_FRAME = 7;
    internal const int AV1_REF_FRAME_NONE = -1;
    internal const int AV1_NUM_REF_FRAMES = 8;
    internal const int AV1_REF_FRAME_LAST = 1;
    internal const int AV1_SUPERRES_DENOM_MIN = 9;
    internal const int AV1_SUPERRES_NUM = 8;
    internal const int AV1_INTERPOLATION_FILTER_SWITCHABLE = 4;
    internal const int AV1_MAX_TILE_WIDTH = 4096;
    internal const int AV1_MAX_TILE_AREA = 9437184;
    internal const int AV1_MAX_TILE_COLS = 64;
    internal const int AV1_MAX_TILE_ROWS = 64;
    internal const int AV1_PRIMARY_REF_NONE = 7;
    internal const int AV1_MAX_SEGMENTS = 8;
    internal const int AV1_SEG_LVL_MAX = 8;
    internal const int AV1_TOTAL_REFS_PER_FRAME = 8;
    internal const int AV1_RESTORE_NONE = 0;
    internal const int AV1_ONLY_4X4 = 0;
    internal const int AV1_TX_MODE_LARGEST = 1;
    internal const int AV1_TX_MODE_SELECT = 2;
    internal const int AV1_FRAME_INTRA_ONLY = 2;
    internal const int AV1_FRAME_KEY = 0;
    internal const int AV1_WARP_MODEL_TRANSLATION = 1;
    internal const int AV1_GM_ABS_TRANS_ONLY_BITS = 9;
    internal const int AV1_GM_TRANS_ONLY_PREC_BITS = 3;
    internal const int AV1_GM_ABS_TRANS_BITS = 12;
    internal const int AV1_GM_TRANS_PREC_BITS = 6;
    internal const int AV1_GM_ABS_ALPHA_BITS = 12;
    internal const int AV1_GM_ALPHA_PREC_BITS = 15;
    internal const int AV1_REF_FRAME_ALTREF = 7;
    internal const int AV1_WARP_MODEL_ROTZOOM = 2;
    internal const int AV1_WARP_MODEL_AFFINE = 3;
    internal const int AV1_WARP_MODEL_IDENTITY = 0;
    internal const int AV1_FRAME_INTER = 1;
    internal const int AV1_FRAME_SWITCH = 3;
    internal const int AV1_SCALABILITY_SS = 14;
    internal const int AV1_METADATA_TYPE_HDR_CLL = 1;
    internal const int AV1_METADATA_TYPE_HDR_MDCV = 2;
    internal const int AV1_METADATA_TYPE_SCALABILITY = 3;
    internal const int AV1_METADATA_TYPE_ITUT_T35 = 4;
    internal const int AV1_METADATA_TYPE_TIMECODE = 5;
    internal const int AV1_REF_FRAME_LAST2 = 2;
    internal const int AV1_REF_FRAME_LAST3 = 3;
    internal const int AV1_REF_FRAME_BWDREF = 5;
    internal const int AV1_REF_FRAME_ALTREF2 = 6;

    internal static readonly byte[] Av1SetFrameRefsRefFrameList =
    [
        AV1_REF_FRAME_LAST2, AV1_REF_FRAME_LAST3, AV1_REF_FRAME_BWDREF, AV1_REF_FRAME_ALTREF2, AV1_REF_FRAME_ALTREF, 0,
    ];

    internal static readonly byte[] Av1SegmentationParamsBits =
    [
        8, 6, 6, 6, 6, 3, 0, 0,
    ];

    internal static readonly byte[] Av1SegmentationParamsSign =
    [
        1, 1, 1, 1, 1, 0, 0, 0,
    ];

    internal static readonly byte[] Av1SegmentationParamsDefaultFeatureEnabled =
    [
        0, 0, 0, 0, 0, 0, 0, 0,
    ];

    internal static readonly short[] Av1SegmentationParamsDefaultFeatureValue =
    [
        0, 0, 0, 0, 0, 0, 0, 0,
    ];

    internal static readonly sbyte[] Av1LoopFilterParamsDefaultLoopFilterRefDeltas =
    [
        1, 0, 0, 0, -1, 0, -1, -1,
    ];

    internal static readonly sbyte[] Av1LoopFilterParamsDefaultLoopFilterModeDeltas =
    [
        0, 0,
    ];
}
