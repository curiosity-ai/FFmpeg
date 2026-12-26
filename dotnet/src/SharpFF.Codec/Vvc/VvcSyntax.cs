// Port of libavcodec/cbs_h266.h and libavcodec/vvc.h (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.Vvc.VvcSyntax;

namespace SharpFF.Codec.Vvc;

internal sealed partial class VvcCbs
{
    public readonly H266RawVPS[] Vps = new H266RawVPS[16];
    public readonly H266RawSPS[] Sps = new H266RawSPS[16];
    public readonly H266RawPPS[] Pps = new H266RawPPS[64];
    public H266RawPictureHeader Ph = null!;
    public object PhRef = null!;
}

internal sealed partial class H266DpbParameters
{
    public readonly byte[] DpbMaxDecPicBufferingMinus1 = new byte[7];
    public readonly byte[] DpbMaxNumReorderPics = new byte[7];
    public readonly byte[] DpbMaxLatencyIncreasePlus1 = new byte[7];
}

internal sealed partial class H266GeneralConstraintsInfo
{
    public byte GciPresentFlag;
    public byte GciIntraOnlyConstraintFlag;
    public byte GciAllLayersIndependentConstraintFlag;
    public byte GciOneAuOnlyConstraintFlag;
    public byte GciSixteenMinusMaxBitdepthConstraintIdc;
    public byte GciThreeMinusMaxChromaFormatConstraintIdc;
    public byte GciNoMixedNaluTypesInPicConstraintFlag;
    public byte GciNoTrailConstraintFlag;
    public byte GciNoStsaConstraintFlag;
    public byte GciNoRaslConstraintFlag;
    public byte GciNoRadlConstraintFlag;
    public byte GciNoIdrConstraintFlag;
    public byte GciNoCraConstraintFlag;
    public byte GciNoGdrConstraintFlag;
    public byte GciNoApsConstraintFlag;
    public byte GciNoIdrRplConstraintFlag;
    public byte GciOneTilePerPicConstraintFlag;
    public byte GciPicHeaderInSliceHeaderConstraintFlag;
    public byte GciOneSlicePerPicConstraintFlag;
    public byte GciNoRectangularSliceConstraintFlag;
    public byte GciOneSlicePerSubpicConstraintFlag;
    public byte GciNoSubpicInfoConstraintFlag;
    public byte GciThreeMinusMaxLog2CtuSizeConstraintIdc;
    public byte GciNoPartitionConstraintsOverrideConstraintFlag;
    public byte GciNoMttConstraintFlag;
    public byte GciNoQtbttDualTreeIntraConstraintFlag;
    public byte GciNoPaletteConstraintFlag;
    public byte GciNoIbcConstraintFlag;
    public byte GciNoIspConstraintFlag;
    public byte GciNoMrlConstraintFlag;
    public byte GciNoMipConstraintFlag;
    public byte GciNoCclmConstraintFlag;
    public byte GciNoRefPicResamplingConstraintFlag;
    public byte GciNoResChangeInClvsConstraintFlag;
    public byte GciNoWeightedPredictionConstraintFlag;
    public byte GciNoRefWraparoundConstraintFlag;
    public byte GciNoTemporalMvpConstraintFlag;
    public byte GciNoSbtmvpConstraintFlag;
    public byte GciNoAmvrConstraintFlag;
    public byte GciNoBdofConstraintFlag;
    public byte GciNoSmvdConstraintFlag;
    public byte GciNoDmvrConstraintFlag;
    public byte GciNoMmvdConstraintFlag;
    public byte GciNoAffineMotionConstraintFlag;
    public byte GciNoProfConstraintFlag;
    public byte GciNoBcwConstraintFlag;
    public byte GciNoCiipConstraintFlag;
    public byte GciNoGpmConstraintFlag;
    public byte GciNoLumaTransformSize64ConstraintFlag;
    public byte GciNoTransformSkipConstraintFlag;
    public byte GciNoBdpcmConstraintFlag;
    public byte GciNoMtsConstraintFlag;
    public byte GciNoLfnstConstraintFlag;
    public byte GciNoJointCbcrConstraintFlag;
    public byte GciNoSbtConstraintFlag;
    public byte GciNoActConstraintFlag;
    public byte GciNoExplicitScalingListConstraintFlag;
    public byte GciNoDepQuantConstraintFlag;
    public byte GciNoSignDataHidingConstraintFlag;
    public byte GciNoCuQpDeltaConstraintFlag;
    public byte GciNoChromaQpOffsetConstraintFlag;
    public byte GciNoSaoConstraintFlag;
    public byte GciNoAlfConstraintFlag;
    public byte GciNoCcalfConstraintFlag;
    public byte GciNoLmcsConstraintFlag;
    public byte GciNoLadfConstraintFlag;
    public byte GciNoVirtualBoundariesConstraintFlag;
    public byte GciNumAdditionalBits;
    public readonly byte[] GciReservedBit = new byte[255];
    public byte GciAllRapPicturesConstraintFlag;
    public byte GciNoExtendedPrecisionProcessingConstraintFlag;
    public byte GciNoTsResidualCodingRiceConstraintFlag;
    public byte GciNoRrcRiceExtensionConstraintFlag;
    public byte GciNoPersistentRiceAdaptationConstraintFlag;
    public byte GciNoReverseLastSigCoeffConstraintFlag;
}

internal sealed partial class H266RawAPS
{
    public readonly H266RawNALUnitHeader NalUnitHeader = new();
    public byte ApsParamsType;
    public byte ApsAdaptationParameterSetId;
    public byte ApsChromaPresentFlag;
    public byte AlfLumaFilterSignalFlag;
    public byte AlfChromaFilterSignalFlag;
    public byte AlfCcCbFilterSignalFlag;
    public byte AlfCcCrFilterSignalFlag;
    public byte AlfLumaClipFlag;
    public byte AlfLumaNumFiltersSignalledMinus1;
    public readonly byte[] AlfLumaCoeffDeltaIdx = new byte[25];
    public readonly byte[] AlfLumaCoeffAbs = new byte[300];
    public readonly byte[] AlfLumaCoeffSign = new byte[300];
    public readonly byte[] AlfLumaClipIdx = new byte[300];
    public byte AlfChromaClipFlag;
    public byte AlfChromaNumAltFiltersMinus1;
    public readonly byte[] AlfChromaCoeffAbs = new byte[48];
    public readonly byte[] AlfChromaCoeffSign = new byte[48];
    public readonly byte[] AlfChromaClipIdx = new byte[48];
    public byte AlfCcCbFiltersSignalledMinus1;
    public readonly byte[] AlfCcCbMappedCoeffAbs = new byte[28];
    public readonly byte[] AlfCcCbCoeffSign = new byte[28];
    public byte AlfCcCrFiltersSignalledMinus1;
    public readonly byte[] AlfCcCrMappedCoeffAbs = new byte[28];
    public readonly byte[] AlfCcCrCoeffSign = new byte[28];
    public readonly byte[] ScalingListCopyModeFlag = new byte[28];
    public readonly byte[] ScalingListPredModeFlag = new byte[28];
    public readonly byte[] ScalingListPredIdDelta = new byte[28];
    public readonly sbyte[] ScalingListDcCoef = new sbyte[14];
    public readonly sbyte[] ScalingListDeltaCoef = new sbyte[1792];
    public byte LmcsMinBinIdx;
    public byte LmcsDeltaMaxBinIdx;
    public byte LmcsDeltaCwPrecMinus1;
    public readonly ushort[] LmcsDeltaAbsCw = new ushort[16];
    public readonly byte[] LmcsDeltaSignCwFlag = new byte[16];
    public byte LmcsDeltaAbsCrs;
    public byte LmcsDeltaSignCrsFlag;
    public byte ApsExtensionFlag;
}

internal sealed partial class H266RawAUD
{
    public readonly H266RawNALUnitHeader NalUnitHeader = new();
    public byte AudIrapOrGdrFlag;
    public byte AudPicType;
}

internal sealed partial class H266RawDCI
{
    public readonly H266RawNALUnitHeader NalUnitHeader = new();
    public byte DciReservedZero4bits;
    public byte DciNumPtlsMinus1;
    public readonly H266RawProfileTierLevel[] DciProfileTierLevel = Mem.NewArray<H266RawProfileTierLevel>(16);
    public byte DciExtensionFlag;
}

internal sealed partial class H266RawGeneralTimingHrdParameters
{
    public uint NumUnitsInTick;
    public uint TimeScale;
    public byte GeneralNalHrdParamsPresentFlag;
    public byte GeneralVclHrdParamsPresentFlag;
    public byte GeneralSamePicTimingInAllOlsFlag;
    public byte GeneralDuHrdParamsPresentFlag;
    public byte TickDivisorMinus2;
    public byte BitRateScale;
    public byte CpbSizeScale;
    public byte CpbSizeDuScale;
    public byte HrdCpbCntMinus1;
}

internal sealed partial class H266RawNALUnitHeader
{
    public byte NuhLayerId;
    public byte NalUnitType;
    public byte NuhTemporalIdPlus1;
    public byte NuhReservedZeroBit;
}

internal sealed partial class H266RawOPI
{
    public readonly H266RawNALUnitHeader NalUnitHeader = new();
    public byte OpiOlsInfoPresentFlag;
    public byte OpiHtidInfoPresentFlag;
    public ushort OpiOlsIdx;
    public byte OpiHtidPlus1;
    public byte OpiExtensionFlag;
}

internal sealed partial class H266RawOlsTimingHrdParameters
{
    public readonly byte[] FixedPicRateGeneralFlag = new byte[7];
    public readonly byte[] FixedPicRateWithinCvsFlag = new byte[7];
    public readonly ushort[] ElementalDurationInTcMinus1 = new ushort[7];
    public readonly byte[] LowDelayHrdFlag = new byte[7];
    public readonly H266RawSubLayerHRDParameters NalSubLayerHrdParameters = new();
}

internal sealed partial class H266RawPH
{
    public readonly H266RawNALUnitHeader NalUnitHeader = new();
    public readonly H266RawPictureHeader PhPictureHeader = new();
}

internal sealed partial class H266RawPPS
{
    public readonly H266RawNALUnitHeader NalUnitHeader = new();
    public byte PpsPicParameterSetId;
    public byte PpsSeqParameterSetId;
    public byte PpsMixedNaluTypesInPicFlag;
    public ushort PpsPicWidthInLumaSamples;
    public ushort PpsPicHeightInLumaSamples;
    public byte PpsConformanceWindowFlag;
    public ushort PpsConfWinLeftOffset;
    public ushort PpsConfWinRightOffset;
    public ushort PpsConfWinTopOffset;
    public ushort PpsConfWinBottomOffset;
    public byte PpsScalingWindowExplicitSignallingFlag;
    public int PpsScalingWinLeftOffset;
    public int PpsScalingWinRightOffset;
    public int PpsScalingWinTopOffset;
    public int PpsScalingWinBottomOffset;
    public byte PpsOutputFlagPresentFlag;
    public byte PpsNoPicPartitionFlag;
    public byte PpsSubpicIdMappingPresentFlag;
    public ushort PpsNumSubpicsMinus1;
    public byte PpsSubpicIdLenMinus1;
    public readonly ushort[] PpsSubpicId = new ushort[1000];
    public byte PpsLog2CtuSizeMinus5;
    public byte PpsNumExpTileColumnsMinus1;
    public byte PpsNumExpTileRowsMinus1;
    public readonly ushort[] PpsTileColumnWidthMinus1 = new ushort[30];
    public readonly ushort[] PpsTileRowHeightMinus1 = new ushort[990];
    public byte PpsLoopFilterAcrossTilesEnabledFlag;
    public byte PpsRectSliceFlag;
    public byte PpsSingleSlicePerSubpicFlag;
    public ushort PpsNumSlicesInPicMinus1;
    public byte PpsTileIdxDeltaPresentFlag;
    public readonly ushort[] PpsSliceWidthInTilesMinus1 = new ushort[1000];
    public readonly ushort[] PpsSliceHeightInTilesMinus1 = new ushort[1000];
    public readonly ushort[] PpsNumExpSlicesInTile = new ushort[1000];
    public readonly ushort[] PpsExpSliceHeightInCtusMinus1 = new ushort[1000];
    public readonly short[] PpsTileIdxDeltaVal = new short[1000];
    public byte PpsLoopFilterAcrossSlicesEnabledFlag;
    public byte PpsCabacInitPresentFlag;
    public readonly byte[] PpsNumRefIdxDefaultActiveMinus1 = new byte[2];
    public byte PpsRpl1IdxPresentFlag;
    public byte PpsWeightedPredFlag;
    public byte PpsWeightedBipredFlag;
    public byte PpsRefWraparoundEnabledFlag;
    public ushort PpsPicWidthMinusWraparoundOffset;
    public sbyte PpsInitQpMinus26;
    public byte PpsCuQpDeltaEnabledFlag;
    public byte PpsChromaToolOffsetsPresentFlag;
    public sbyte PpsCbQpOffset;
    public sbyte PpsCrQpOffset;
    public byte PpsJointCbcrQpOffsetPresentFlag;
    public sbyte PpsJointCbcrQpOffsetValue;
    public byte PpsSliceChromaQpOffsetsPresentFlag;
    public byte PpsCuChromaQpOffsetListEnabledFlag;
    public byte PpsChromaQpOffsetListLenMinus1;
    public readonly sbyte[] PpsCbQpOffsetList = new sbyte[6];
    public readonly sbyte[] PpsCrQpOffsetList = new sbyte[6];
    public readonly sbyte[] PpsJointCbcrQpOffsetList = new sbyte[6];
    public byte PpsDeblockingFilterControlPresentFlag;
    public byte PpsDeblockingFilterOverrideEnabledFlag;
    public byte PpsDeblockingFilterDisabledFlag;
    public byte PpsDbfInfoInPhFlag;
    public sbyte PpsLumaBetaOffsetDiv2;
    public sbyte PpsLumaTcOffsetDiv2;
    public sbyte PpsCbBetaOffsetDiv2;
    public sbyte PpsCbTcOffsetDiv2;
    public sbyte PpsCrBetaOffsetDiv2;
    public sbyte PpsCrTcOffsetDiv2;
    public byte PpsRplInfoInPhFlag;
    public byte PpsSaoInfoInPhFlag;
    public byte PpsAlfInfoInPhFlag;
    public byte PpsWpInfoInPhFlag;
    public byte PpsQpDeltaInfoInPhFlag;
    public byte PpsPictureHeaderExtensionPresentFlag;
    public byte PpsSliceHeaderExtensionPresentFlag;
    public byte PpsExtensionFlag;
    public ushort NumTileColumns;
    public ushort NumTileRows;
    public ushort NumTilesInPic;
    public readonly ushort[] SliceHeightInCtus = new ushort[1000];
    public readonly ushort[] NumSlicesInSubpic = new ushort[1000];
    public readonly ushort[] SubPicIdVal = new ushort[1000];
    public readonly ushort[] ColWidthVal = new ushort[30];
    public readonly ushort[] RowHeightVal = new ushort[990];
    public readonly ushort[] SliceTopLeftTileIdx = new ushort[1000];
    public readonly ushort[] NumSlicesInTile = new ushort[1000];
}

internal sealed partial class H266RawPictureHeader
{
    public byte PhGdrOrIrapPicFlag;
    public byte PhNonRefPicFlag;
    public byte PhGdrPicFlag;
    public byte PhInterSliceAllowedFlag;
    public byte PhIntraSliceAllowedFlag;
    public byte PhPicParameterSetId;
    public ushort PhPicOrderCntLsb;
    public uint PhRecoveryPocCnt;
    public readonly byte[] PhExtraBit = new byte[16];
    public byte PhPocMsbCyclePresentFlag;
    public byte PhPocMsbCycleVal;
    public byte PhAlfEnabledFlag;
    public byte PhNumAlfApsIdsLuma;
    public readonly byte[] PhAlfApsIdLuma = new byte[8];
    public byte PhAlfCbEnabledFlag;
    public byte PhAlfCrEnabledFlag;
    public byte PhAlfApsIdChroma;
    public byte PhAlfCcCbEnabledFlag;
    public byte PhAlfCcCbApsId;
    public byte PhAlfCcCrEnabledFlag;
    public byte PhAlfCcCrApsId;
    public byte PhLmcsEnabledFlag;
    public byte PhLmcsApsId;
    public byte PhChromaResidualScaleFlag;
    public byte PhExplicitScalingListEnabledFlag;
    public byte PhScalingListApsId;
    public byte PhVirtualBoundariesPresentFlag;
    public byte PhNumVerVirtualBoundaries;
    public readonly ushort[] PhVirtualBoundaryPosXMinus1 = new ushort[3];
    public byte PhNumHorVirtualBoundaries;
    public readonly ushort[] PhVirtualBoundaryPosYMinus1 = new ushort[3];
    public byte PhPicOutputFlag;
    public readonly H266RefPicLists PhRefPicLists = new();
    public byte PhPartitionConstraintsOverrideFlag;
    public byte PhLog2DiffMinQtMinCbIntraSliceLuma;
    public byte PhMaxMttHierarchyDepthIntraSliceLuma;
    public byte PhLog2DiffMaxBtMinQtIntraSliceLuma;
    public byte PhLog2DiffMaxTtMinQtIntraSliceLuma;
    public byte PhLog2DiffMinQtMinCbIntraSliceChroma;
    public byte PhMaxMttHierarchyDepthIntraSliceChroma;
    public byte PhLog2DiffMaxBtMinQtIntraSliceChroma;
    public byte PhLog2DiffMaxTtMinQtIntraSliceChroma;
    public byte PhCuQpDeltaSubdivIntraSlice;
    public byte PhCuChromaQpOffsetSubdivIntraSlice;
    public byte PhLog2DiffMinQtMinCbInterSlice;
    public byte PhMaxMttHierarchyDepthInterSlice;
    public byte PhLog2DiffMaxBtMinQtInterSlice;
    public byte PhLog2DiffMaxTtMinQtInterSlice;
    public byte PhCuQpDeltaSubdivInterSlice;
    public byte PhCuChromaQpOffsetSubdivInterSlice;
    public byte PhTemporalMvpEnabledFlag;
    public byte PhCollocatedFromL0Flag;
    public byte PhCollocatedRefIdx;
    public byte PhMmvdFullpelOnlyFlag;
    public byte PhMvdL1ZeroFlag;
    public byte PhBdofDisabledFlag;
    public byte PhDmvrDisabledFlag;
    public byte PhProfDisabledFlag;
    public readonly H266RawPredWeightTable PhPredWeightTable = new();
    public sbyte PhQpDelta;
    public byte PhJointCbcrSignFlag;
    public byte PhSaoLumaEnabledFlag;
    public byte PhSaoChromaEnabledFlag;
    public byte PhDeblockingParamsPresentFlag;
    public byte PhDeblockingFilterDisabledFlag;
    public sbyte PhLumaBetaOffsetDiv2;
    public sbyte PhLumaTcOffsetDiv2;
    public sbyte PhCbBetaOffsetDiv2;
    public sbyte PhCbTcOffsetDiv2;
    public sbyte PhCrBetaOffsetDiv2;
    public sbyte PhCrTcOffsetDiv2;
    public byte PhExtensionLength;
    public readonly byte[] PhExtensionDataByte = new byte[256];
}

internal sealed partial class H266RawPredWeightTable
{
    public byte LumaLog2WeightDenom;
    public sbyte DeltaChromaLog2WeightDenom;
    public byte NumL0Weights;
    public readonly byte[] LumaWeightL0Flag = new byte[15];
    public readonly byte[] ChromaWeightL0Flag = new byte[15];
    public readonly sbyte[] DeltaLumaWeightL0 = new sbyte[15];
    public readonly sbyte[] LumaOffsetL0 = new sbyte[15];
    public readonly sbyte[] DeltaChromaWeightL0 = new sbyte[30];
    public readonly short[] DeltaChromaOffsetL0 = new short[30];
    public byte NumL1Weights;
    public readonly byte[] LumaWeightL1Flag = new byte[15];
    public readonly byte[] ChromaWeightL1Flag = new byte[15];
    public readonly sbyte[] DeltaLumaWeightL1 = new sbyte[15];
    public readonly sbyte[] LumaOffsetL1 = new sbyte[15];
    public readonly sbyte[] DeltaChromaWeightL1 = new sbyte[30];
    public readonly short[] DeltaChromaOffsetL1 = new short[30];
    public byte NumWeightsL0;
    public byte NumWeightsL1;
}

internal sealed partial class H266RawProfileTierLevel
{
    public byte GeneralProfileIdc;
    public byte GeneralTierFlag;
    public byte GeneralLevelIdc;
    public byte PtlFrameOnlyConstraintFlag;
    public byte PtlMultilayerEnabledFlag;
    public readonly H266GeneralConstraintsInfo GeneralConstraintsInfo = new();
    public readonly byte[] PtlSublayerLevelPresentFlag = new byte[6];
    public readonly byte[] SublayerLevelIdc = new byte[6];
    public byte PtlNumSubProfiles;
    public readonly uint[] GeneralSubProfileIdc = new uint[256];
    public byte PtlReservedZeroBit;
}

internal sealed partial class H266RawSPS
{
    public readonly H266RawNALUnitHeader NalUnitHeader = new();
    public byte SpsSeqParameterSetId;
    public byte SpsVideoParameterSetId;
    public byte SpsMaxSublayersMinus1;
    public byte SpsChromaFormatIdc;
    public byte SpsLog2CtuSizeMinus5;
    public byte SpsPtlDpbHrdParamsPresentFlag;
    public readonly H266RawProfileTierLevel ProfileTierLevel = new();
    public byte SpsGdrEnabledFlag;
    public byte SpsRefPicResamplingEnabledFlag;
    public byte SpsResChangeInClvsAllowedFlag;
    public ushort SpsPicWidthMaxInLumaSamples;
    public ushort SpsPicHeightMaxInLumaSamples;
    public byte SpsConformanceWindowFlag;
    public ushort SpsConfWinLeftOffset;
    public ushort SpsConfWinRightOffset;
    public ushort SpsConfWinTopOffset;
    public ushort SpsConfWinBottomOffset;
    public byte SpsSubpicInfoPresentFlag;
    public ushort SpsNumSubpicsMinus1;
    public byte SpsIndependentSubpicsFlag;
    public byte SpsSubpicSameSizeFlag;
    public readonly ushort[] SpsSubpicCtuTopLeftX = new ushort[1000];
    public readonly ushort[] SpsSubpicCtuTopLeftY = new ushort[1000];
    public readonly ushort[] SpsSubpicWidthMinus1 = new ushort[1000];
    public readonly ushort[] SpsSubpicHeightMinus1 = new ushort[1000];
    public readonly byte[] SpsSubpicTreatedAsPicFlag = new byte[1000];
    public readonly byte[] SpsLoopFilterAcrossSubpicEnabledFlag = new byte[1000];
    public byte SpsSubpicIdLenMinus1;
    public byte SpsSubpicIdMappingExplicitlySignalledFlag;
    public byte SpsSubpicIdMappingPresentFlag;
    public readonly uint[] SpsSubpicId = new uint[1000];
    public byte SpsBitdepthMinus8;
    public byte SpsEntropyCodingSyncEnabledFlag;
    public byte SpsEntryPointOffsetsPresentFlag;
    public byte SpsLog2MaxPicOrderCntLsbMinus4;
    public byte SpsPocMsbCycleFlag;
    public byte SpsPocMsbCycleLenMinus1;
    public byte SpsNumExtraPhBytes;
    public readonly byte[] SpsExtraPhBitPresentFlag = new byte[16];
    public byte SpsNumExtraShBytes;
    public readonly byte[] SpsExtraShBitPresentFlag = new byte[16];
    public byte SpsSublayerDpbParamsFlag;
    public readonly H266DpbParameters SpsDpbParams = new();
    public byte SpsLog2MinLumaCodingBlockSizeMinus2;
    public byte SpsPartitionConstraintsOverrideEnabledFlag;
    public byte SpsLog2DiffMinQtMinCbIntraSliceLuma;
    public byte SpsMaxMttHierarchyDepthIntraSliceLuma;
    public byte SpsLog2DiffMaxBtMinQtIntraSliceLuma;
    public byte SpsLog2DiffMaxTtMinQtIntraSliceLuma;
    public byte SpsQtbttDualTreeIntraFlag;
    public byte SpsLog2DiffMinQtMinCbIntraSliceChroma;
    public byte SpsMaxMttHierarchyDepthIntraSliceChroma;
    public byte SpsLog2DiffMaxBtMinQtIntraSliceChroma;
    public byte SpsLog2DiffMaxTtMinQtIntraSliceChroma;
    public byte SpsLog2DiffMinQtMinCbInterSlice;
    public byte SpsMaxMttHierarchyDepthInterSlice;
    public byte SpsLog2DiffMaxBtMinQtInterSlice;
    public byte SpsLog2DiffMaxTtMinQtInterSlice;
    public byte SpsMaxLumaTransformSize64Flag;
    public byte SpsTransformSkipEnabledFlag;
    public byte SpsLog2TransformSkipMaxSizeMinus2;
    public byte SpsBdpcmEnabledFlag;
    public byte SpsMtsEnabledFlag;
    public byte SpsExplicitMtsIntraEnabledFlag;
    public byte SpsExplicitMtsInterEnabledFlag;
    public byte SpsLfnstEnabledFlag;
    public byte SpsJointCbcrEnabledFlag;
    public byte SpsSameQpTableForChromaFlag;
    public readonly sbyte[] SpsQpTableStartMinus26 = new sbyte[3];
    public readonly byte[] SpsNumPointsInQpTableMinus1 = new byte[3];
    public readonly byte[] SpsDeltaQpInValMinus1 = new byte[333];
    public readonly byte[] SpsDeltaQpDiffVal = new byte[333];
    public byte SpsSaoEnabledFlag;
    public byte SpsAlfEnabledFlag;
    public byte SpsCcalfEnabledFlag;
    public byte SpsLmcsEnabledFlag;
    public byte SpsWeightedPredFlag;
    public byte SpsWeightedBipredFlag;
    public byte SpsLongTermRefPicsFlag;
    public byte SpsInterLayerPredictionEnabledFlag;
    public byte SpsIdrRplPresentFlag;
    public byte SpsRpl1SameAsRpl0Flag;
    public readonly byte[] SpsNumRefPicLists = new byte[2];
    public readonly H266RefPicListStruct[] SpsRefPicListStruct = Mem.NewArray<H266RefPicListStruct>(128);
    public byte SpsRefWraparoundEnabledFlag;
    public byte SpsTemporalMvpEnabledFlag;
    public byte SpsSbtmvpEnabledFlag;
    public byte SpsAmvrEnabledFlag;
    public byte SpsBdofEnabledFlag;
    public byte SpsBdofControlPresentInPhFlag;
    public byte SpsSmvdEnabledFlag;
    public byte SpsDmvrEnabledFlag;
    public byte SpsDmvrControlPresentInPhFlag;
    public byte SpsMmvdEnabledFlag;
    public byte SpsMmvdFullpelOnlyEnabledFlag;
    public byte SpsSixMinusMaxNumMergeCand;
    public byte SpsSbtEnabledFlag;
    public byte SpsAffineEnabledFlag;
    public byte SpsFiveMinusMaxNumSubblockMergeCand;
    public byte Sps6paramAffineEnabledFlag;
    public byte SpsAffineAmvrEnabledFlag;
    public byte SpsAffineProfEnabledFlag;
    public byte SpsProfControlPresentInPhFlag;
    public byte SpsBcwEnabledFlag;
    public byte SpsCiipEnabledFlag;
    public byte SpsGpmEnabledFlag;
    public byte SpsMaxNumMergeCandMinusMaxNumGpmCand;
    public byte SpsLog2ParallelMergeLevelMinus2;
    public byte SpsIspEnabledFlag;
    public byte SpsMrlEnabledFlag;
    public byte SpsMipEnabledFlag;
    public byte SpsCclmEnabledFlag;
    public byte SpsChromaHorizontalCollocatedFlag;
    public byte SpsChromaVerticalCollocatedFlag;
    public byte SpsPaletteEnabledFlag;
    public byte SpsActEnabledFlag;
    public byte SpsMinQpPrimeTs;
    public byte SpsIbcEnabledFlag;
    public byte SpsSixMinusMaxNumIbcMergeCand;
    public byte SpsLadfEnabledFlag;
    public byte SpsNumLadfIntervalsMinus2;
    public sbyte SpsLadfLowestIntervalQpOffset;
    public readonly sbyte[] SpsLadfQpOffset = new sbyte[4];
    public readonly ushort[] SpsLadfDeltaThresholdMinus1 = new ushort[4];
    public byte SpsExplicitScalingListEnabledFlag;
    public byte SpsScalingMatrixForLfnstDisabledFlag;
    public byte SpsScalingMatrixForAlternativeColourSpaceDisabledFlag;
    public byte SpsScalingMatrixDesignatedColourSpaceFlag;
    public byte SpsDepQuantEnabledFlag;
    public byte SpsSignDataHidingEnabledFlag;
    public byte SpsVirtualBoundariesEnabledFlag;
    public byte SpsVirtualBoundariesPresentFlag;
    public byte SpsNumVerVirtualBoundaries;
    public readonly ushort[] SpsVirtualBoundaryPosXMinus1 = new ushort[3];
    public byte SpsNumHorVirtualBoundaries;
    public readonly ushort[] SpsVirtualBoundaryPosYMinus1 = new ushort[3];
    public byte SpsTimingHrdParamsPresentFlag;
    public byte SpsSublayerCpbParamsPresentFlag;
    public readonly H266RawGeneralTimingHrdParameters SpsGeneralTimingHrdParameters = new();
    public readonly H266RawOlsTimingHrdParameters SpsOlsTimingHrdParameters = new();
    public byte SpsFieldSeqFlag;
    public byte SpsVuiParametersPresentFlag;
    public ushort SpsVuiPayloadSizeMinus1;
    public readonly H266RawVUI Vui = new();
    public byte SpsExtensionFlag;
    public byte SpsRangeExtensionFlag;
    public byte SpsExtension7bits;
    public byte SpsExtendedPrecisionFlag;
    public byte SpsTsResidualCodingRicePresentInShFlag;
    public byte SpsRrcRiceExtensionFlag;
    public byte SpsPersistentRiceAdaptationEnabledFlag;
    public byte SpsReverseLastSigCoeffEnabledFlag;
}

internal sealed partial class H266RawSlice
{
    public H266RawSPS Sps = null!;
    public H266RawPPS Pps = null!;
    public H266RawPictureHeader Ph = null!;
}

internal sealed partial class H266RawSliceHeader
{
    public readonly H266RawNALUnitHeader NalUnitHeader = new();
    public byte ShPictureHeaderInSliceHeaderFlag;
    public readonly H266RawPictureHeader ShPictureHeader = new();
    public ushort ShSubpicId;
    public ushort ShSliceAddress;
    public readonly byte[] ShExtraBit = new byte[16];
    public byte ShNumTilesInSliceMinus1;
    public byte ShSliceType;
    public byte ShNoOutputOfPriorPicsFlag;
    public byte ShAlfEnabledFlag;
    public byte ShNumAlfApsIdsLuma;
    public readonly byte[] ShAlfApsIdLuma = new byte[8];
    public byte ShAlfCbEnabledFlag;
    public byte ShAlfCrEnabledFlag;
    public byte ShAlfApsIdChroma;
    public byte ShAlfCcCbEnabledFlag;
    public byte ShAlfCcCbApsId;
    public byte ShAlfCcCrEnabledFlag;
    public byte ShAlfCcCrApsId;
    public byte ShLmcsUsedFlag;
    public byte ShExplicitScalingListUsedFlag;
    public readonly H266RefPicLists ShRefPicLists = new();
    public byte ShNumRefIdxActiveOverrideFlag;
    public readonly byte[] ShNumRefIdxActiveMinus1 = new byte[2];
    public byte ShCabacInitFlag;
    public byte ShCollocatedFromL0Flag;
    public byte ShCollocatedRefIdx;
    public readonly H266RawPredWeightTable ShPredWeightTable = new();
    public sbyte ShQpDelta;
    public sbyte ShCbQpOffset;
    public sbyte ShCrQpOffset;
    public sbyte ShJointCbcrQpOffset;
    public byte ShCuChromaQpOffsetEnabledFlag;
    public byte ShSaoLumaUsedFlag;
    public byte ShSaoChromaUsedFlag;
    public byte ShDeblockingParamsPresentFlag;
    public byte ShDeblockingFilterDisabledFlag;
    public sbyte ShLumaBetaOffsetDiv2;
    public sbyte ShLumaTcOffsetDiv2;
    public sbyte ShCbBetaOffsetDiv2;
    public sbyte ShCbTcOffsetDiv2;
    public sbyte ShCrBetaOffsetDiv2;
    public sbyte ShCrTcOffsetDiv2;
    public byte ShDepQuantUsedFlag;
    public byte ShSignDataHidingUsedFlag;
    public byte ShTsResidualCodingDisabledFlag;
    public byte ShTsResidualCodingRiceIdxMinus1;
    public byte ShReverseLastSigCoeffFlag;
    public ushort ShSliceHeaderExtensionLength;
    public readonly byte[] ShSliceHeaderExtensionDataByte = new byte[256];
    public byte ShEntryOffsetLenMinus1;
    public readonly uint[] ShEntryPointOffsetMinus1 = new uint[4050];
    public ushort CurrSubpicIdx;
    public uint NumEntryPoints;
    public readonly byte[] NumRefIdxActive = new byte[2];
}

internal sealed partial class H266RawSubLayerHRDParameters
{
    public readonly uint[] BitRateValueMinus1 = new uint[224];
    public readonly uint[] CpbSizeValueMinus1 = new uint[224];
    public readonly uint[] CpbSizeDuValueMinus1 = new uint[224];
    public readonly uint[] BitRateDuValueMinus1 = new uint[224];
    public readonly byte[] CbrFlag = new byte[224];
}

internal sealed partial class H266RawVPS
{
    public readonly H266RawNALUnitHeader NalUnitHeader = new();
    public byte VpsVideoParameterSetId;
    public byte VpsMaxLayersMinus1;
    public byte VpsMaxSublayersMinus1;
    public byte VpsDefaultPtlDpbHrdMaxTidFlag;
    public byte VpsAllIndependentLayersFlag;
    public readonly byte[] VpsLayerId = new byte[64];
    public readonly byte[] VpsIndependentLayerFlag = new byte[64];
    public readonly byte[] VpsMaxTidRefPresentFlag = new byte[64];
    public readonly byte[] VpsDirectRefLayerFlag = new byte[4096];
    public readonly byte[] VpsMaxTidIlRefPicsPlus1 = new byte[4032];
    public byte VpsEachLayerIsAnOlsFlag;
    public byte VpsOlsModeIdc;
    public byte VpsNumOutputLayerSetsMinus2;
    public readonly byte[] VpsOlsOutputLayerFlag = new byte[16448];
    public byte VpsNumPtlsMinus1;
    public readonly byte[] VpsPtPresentFlag = new byte[256];
    public readonly byte[] VpsPtlMaxTid = new byte[256];
    public readonly H266RawProfileTierLevel VpsProfileTierLevel = new();
    public readonly byte[] VpsOlsPtlIdx = new byte[257];
    public ushort VpsNumDpbParamsMinus1;
    public byte VpsSublayerDpbParamsPresentFlag;
    public readonly byte[] VpsDpbMaxTid = new byte[257];
    public readonly H266DpbParameters[] VpsDpbParams = Mem.NewArray<H266DpbParameters>(257);
    public readonly ushort[] VpsOlsDpbPicWidth = new ushort[257];
    public readonly ushort[] VpsOlsDpbPicHeight = new ushort[257];
    public readonly byte[] VpsOlsDpbChromaFormat = new byte[257];
    public readonly byte[] VpsOlsDpbBitdepthMinus8 = new byte[257];
    public readonly ushort[] VpsOlsDpbParamsIdx = new ushort[257];
    public byte VpsTimingHrdParamsPresentFlag;
    public readonly H266RawGeneralTimingHrdParameters VpsGeneralTimingHrdParameters = new();
    public byte VpsSublayerCpbParamsPresentFlag;
    public ushort VpsNumOlsTimingHrdParamsMinus1;
    public readonly byte[] VpsHrdMaxTid = new byte[257];
    public readonly H266RawOlsTimingHrdParameters VpsOlsTimingHrdParameters = new();
    public readonly byte[] VpsOlsTimingHrdIdx = new byte[257];
    public byte VpsExtensionFlag;
}

internal sealed partial class H266RawVUI
{
    public byte VuiProgressiveSourceFlag;
    public byte VuiInterlacedSourceFlag;
    public byte VuiNonPackedConstraintFlag;
    public byte VuiNonProjectedConstraintFlag;
    public byte VuiAspectRatioInfoPresentFlag;
    public byte VuiAspectRatioConstantFlag;
    public byte VuiAspectRatioIdc;
    public ushort VuiSarWidth;
    public ushort VuiSarHeight;
    public byte VuiOverscanInfoPresentFlag;
    public byte VuiOverscanAppropriateFlag;
    public byte VuiColourDescriptionPresentFlag;
    public byte VuiColourPrimaries;
    public byte VuiTransferCharacteristics;
    public byte VuiMatrixCoeffs;
    public byte VuiFullRangeFlag;
    public byte VuiChromaLocInfoPresentFlag;
    public byte VuiChromaSampleLocTypeFrame;
    public byte VuiChromaSampleLocTypeTopField;
    public byte VuiChromaSampleLocTypeBottomField;
}

internal sealed partial class H266RefPicListStruct
{
    public byte NumRefEntries;
    public byte LtrpInHeaderFlag;
    public readonly byte[] InterLayerRefPicFlag = new byte[29];
    public readonly byte[] StRefPicFlag = new byte[29];
    public readonly byte[] AbsDeltaPocSt = new byte[29];
    public readonly byte[] StrpEntrySignFlag = new byte[29];
    public readonly byte[] RplsPocLsbLt = new byte[29];
    public readonly byte[] IlrpIdx = new byte[29];

    public void CopyFrom(H266RefPicListStruct o)
    {
        NumRefEntries = o.NumRefEntries;
        LtrpInHeaderFlag = o.LtrpInHeaderFlag;
        o.InterLayerRefPicFlag.CopyTo(InterLayerRefPicFlag, 0);
        o.StRefPicFlag.CopyTo(StRefPicFlag, 0);
        o.AbsDeltaPocSt.CopyTo(AbsDeltaPocSt, 0);
        o.StrpEntrySignFlag.CopyTo(StrpEntrySignFlag, 0);
        o.RplsPocLsbLt.CopyTo(RplsPocLsbLt, 0);
        o.IlrpIdx.CopyTo(IlrpIdx, 0);
    }
}

internal sealed partial class H266RefPicLists
{
    public readonly byte[] RplSpsFlag = new byte[2];
    public readonly byte[] RplIdx = new byte[2];
    public readonly H266RefPicListStruct[] RplRefList = Mem.NewArray<H266RefPicListStruct>(2);
    public readonly ushort[] PocLsbLt = new ushort[58];
    public readonly byte[] DeltaPocMsbCyclePresentFlag = new byte[58];
    public readonly ushort[] DeltaPocMsbCycleLt = new ushort[58];
}

internal static partial class VvcSyntax
{
    internal const int VVC_MAX_DPB_SIZE = 16;
    internal const int VVC_MAX_REF_ENTRIES = 29;
    internal const int VVC_OPI_NUT = 12;
    internal const int VVC_MAX_TOTAL_NUM_OLSS = 257;
    internal const int VVC_DCI_NUT = 13;
    internal const int VVC_VPS_NUT = 14;
    internal const int VVC_MAX_VPS_COUNT = 16;
    internal const int VVC_SPS_NUT = 15;
    internal const int VVC_MAX_SUBLAYERS = 7;
    internal const int VVC_MAX_WIDTH = 25332;
    internal const int VVC_MAX_HEIGHT = 25332;
    internal const int VVC_MAX_SLICES = 1000;
    internal const int VVC_MAX_REF_PIC_LISTS = 64;
    internal const int VVC_MAX_VBS = 3;
    internal const int VVC_PPS_NUT = 16;
    internal const int VVC_MAX_TILE_COLUMNS = 30;
    internal const int VVC_MAX_TILE_ROWS = 990;
    internal const int VVC_MAX_TILES_PER_AU = 990;
    internal const int VVC_NUM_ALF_FILTERS = 25;
    internal const int VVC_PREFIX_APS_NUT = 17;
    internal const int VVC_SUFFIX_APS_NUT = 18;
    internal const int VVC_ASP_TYPE_ALF = 0;
    internal const int VVC_ASP_TYPE_SCALING = 2;
    internal const int VVC_ASP_TYPE_LMCS = 1;
    internal const int VVC_AUD_NUT = 20;
    internal const int VVC_MAX_PPS_COUNT = 64;
    internal const int VVC_PH_NUT = 19;
    internal const int VVC_IDR_W_RADL = 7;
    internal const int VVC_IDR_N_LP = 8;
    internal const int VVC_CRA_NUT = 9;
    internal const int VVC_GDR_NUT = 10;
    internal const int VVC_SLICE_TYPE_I = 2;
    internal const int VVC_SLICE_TYPE_B = 0;
    internal const int VVC_SLICE_TYPE_P = 1;
    internal const int VVC_MAX_ENTRY_POINTS = 4050;
    internal const int VVC_RASL_NUT = 3;

    // ------------------------------------------------------------------ coded bitstream reading

    private static void Need(BitCtx rw, int n)
    {
        if (rw.SizeInBits - rw.Index < n) throw SharpFFException.InvalidData("invalid value: bitstream ended");
    }

    private static uint InRange(uint v, uint min, uint max)
    {
        if (v < min || v > max) throw SharpFFException.InvalidData("syntax element out of range");
        return v;
    }

    internal static uint CbsU(BitCtx rw, int width, uint min, uint max)
    {
        Need(rw, width);
        return InRange(width == 0 ? 0 : GetBitsLong(rw, width), min, max);
    }

    private static uint Golomb(BitCtx rw)
    {
        int zeros = 0;
        while (true)
        {
            Need(rw, 1);
            if (GetBits1(rw) != 0) break;
            if (++zeros >= 32) throw SharpFFException.InvalidData("invalid Exp-Golomb code");
        }
        if (zeros == 0) return 0;
        Need(rw, zeros);
        return (uint)((1UL << zeros) - 1 + GetBitsLong(rw, zeros));
    }

    internal static uint CbsUe(BitCtx rw, uint min, uint max) => InRange(Golomb(rw), min, max);

    internal static int CbsSe(BitCtx rw, int min, int max)
    {
        uint u = Golomb(rw);
        int v = (u & 1) != 0 ? (int)((u + 1L) >> 1) : (int)-(u >> 1);
        if (v < min || v > max) throw SharpFFException.InvalidData("syntax element out of range");
        return v;
    }

    /// <summary>ff_cbs_h2645_read_more_rbsp_data.</summary>
    internal static int CbsMore(BitCtx rw) => VvcPacket.MoreRbspData(rw) ? 1 : 0;

    /// <summary>cbs_h266_read_extension_data.</summary>
    internal static void SkipExtension(BitCtx rw)
    {
        while (VvcPacket.MoreRbspData(rw)) rw.Move(1);
    }

    internal static void SkipPayloadExtension(BitCtx rw, uint size, int pos)
    {
        int left = (int)(size * 8) - pos;
        if (left <= 0 || left <= 7 && ((int)(rw.Cache(rw.Index) >> (32 - left)) & (1 << (left - 1)) - 1) == 0) return;
        int n = Math.Min(left, 8), last = (int)(rw.Cache(rw.Index + left - n) >> (32 - n));
        if (last == 0) throw SharpFFException.InvalidData("no payload_bit_equal_to_one");
        rw.Move(left - System.Numerics.BitOperations.TrailingZeroCount(last) - 1);
    }

    /// <summary>memcmp of the parsed structures, which contain a pointer to the extension data.</summary>
    internal static int SameSps(H266RawSPS a, H266RawSPS b) => a == b || (b.SpsExtension7bits == 0 && a.Raw.AsSpan().SequenceEqual(b.Raw)) ? 1 : 0;

    internal const int VVC_RADL_NUT = 2, VVC_RSV_IRAP_11 = 11, VVC_EOS_NUT = 21, VVC_EOB_NUT = 22, VVC_PREFIX_SEI_NUT = 23, VVC_SUFFIX_SEI_NUT = 24;

    internal static readonly byte[] H266ReadSpsH266SubWidthC =
    [
        1, 2, 2, 1,
    ];

    internal static readonly byte[] H266ReadSpsH266SubHeightC =
    [
        1, 2, 1, 1,
    ];

    internal static readonly byte[] H266ReadPpsH266SubWidthC =
    [
        1, 2, 2, 1,
    ];

    internal static readonly byte[] H266ReadPpsH266SubHeightC =
    [
        1, 2, 1, 1,
    ];

    /// <summary>[64][2]</summary>
    internal static readonly byte[] H266ReadScalingListDataDiagScanOrder =
    [
        0, 0, 0, 1, 1, 0, 0, 2, 1, 1, 2, 0, 0, 3, 1, 2, 2, 1, 3, 0, 0, 4, 1, 3, 2, 2, 3, 1, 4, 0, 0, 5, 1, 4, 2, 3, 3, 2, 4, 1, 5, 0, 0, 6, 1, 5,
        2, 4, 3, 3, 4, 2, 5, 1, 6, 0, 0, 7, 1, 6, 2, 5, 3, 4, 4, 3, 5, 2, 6, 1, 7, 0, 1, 7, 2, 6, 3, 5, 4, 4, 5, 3, 6, 2, 7, 1, 2, 7, 3, 6, 4, 5,
        5, 4, 6, 3, 7, 2, 3, 7, 4, 6, 5, 5, 6, 4, 7, 3, 4, 7, 5, 6, 6, 5, 7, 4, 5, 7, 6, 6, 7, 5, 6, 7, 7, 6, 7, 7,
    ];
}
