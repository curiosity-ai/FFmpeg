// Resets of parsed structures before they are filled again.
namespace SharpFF.Codec.Vvc;

internal sealed partial class H266RawSliceHeader
{
    public void Reset()
    {
        NalUnitHeader.Reset();
        ShPictureHeaderInSliceHeaderFlag = default!;
        ShPictureHeader.Reset();
        ShSubpicId = default!;
        ShSliceAddress = default!;
        ShExtraBit.AsSpan().Clear();
        ShNumTilesInSliceMinus1 = default!;
        ShSliceType = default!;
        ShNoOutputOfPriorPicsFlag = default!;
        ShAlfEnabledFlag = default!;
        ShNumAlfApsIdsLuma = default!;
        ShAlfApsIdLuma.AsSpan().Clear();
        ShAlfCbEnabledFlag = default!;
        ShAlfCrEnabledFlag = default!;
        ShAlfApsIdChroma = default!;
        ShAlfCcCbEnabledFlag = default!;
        ShAlfCcCbApsId = default!;
        ShAlfCcCrEnabledFlag = default!;
        ShAlfCcCrApsId = default!;
        ShLmcsUsedFlag = default!;
        ShExplicitScalingListUsedFlag = default!;
        ShRefPicLists.Reset();
        ShNumRefIdxActiveOverrideFlag = default!;
        ShNumRefIdxActiveMinus1.AsSpan().Clear();
        ShCabacInitFlag = default!;
        ShCollocatedFromL0Flag = default!;
        ShCollocatedRefIdx = default!;
        ShPredWeightTable.Reset();
        ShQpDelta = default!;
        ShCbQpOffset = default!;
        ShCrQpOffset = default!;
        ShJointCbcrQpOffset = default!;
        ShCuChromaQpOffsetEnabledFlag = default!;
        ShSaoLumaUsedFlag = default!;
        ShSaoChromaUsedFlag = default!;
        ShDeblockingParamsPresentFlag = default!;
        ShDeblockingFilterDisabledFlag = default!;
        ShLumaBetaOffsetDiv2 = default!;
        ShLumaTcOffsetDiv2 = default!;
        ShCbBetaOffsetDiv2 = default!;
        ShCbTcOffsetDiv2 = default!;
        ShCrBetaOffsetDiv2 = default!;
        ShCrTcOffsetDiv2 = default!;
        ShDepQuantUsedFlag = default!;
        ShSignDataHidingUsedFlag = default!;
        ShTsResidualCodingDisabledFlag = default!;
        ShTsResidualCodingRiceIdxMinus1 = default!;
        ShReverseLastSigCoeffFlag = default!;
        ShSliceHeaderExtensionLength = default!;
        ShSliceHeaderExtensionDataByte.AsSpan().Clear();
        ShEntryOffsetLenMinus1 = default!;
        ShEntryPointOffsetMinus1.AsSpan().Clear();
        CurrSubpicIdx = default!;
        NumEntryPoints = default!;
        NumRefIdxActive.AsSpan().Clear();
    }
}

internal sealed partial class H266RawNALUnitHeader
{
    public void Reset()
    {
        NuhLayerId = default!;
        NalUnitType = default!;
        NuhTemporalIdPlus1 = default!;
        NuhReservedZeroBit = default!;
    }
}

internal sealed partial class H266RawPictureHeader
{
    public void Reset()
    {
        PhGdrOrIrapPicFlag = default!;
        PhNonRefPicFlag = default!;
        PhGdrPicFlag = default!;
        PhInterSliceAllowedFlag = default!;
        PhIntraSliceAllowedFlag = default!;
        PhPicParameterSetId = default!;
        PhPicOrderCntLsb = default!;
        PhRecoveryPocCnt = default!;
        PhExtraBit.AsSpan().Clear();
        PhPocMsbCyclePresentFlag = default!;
        PhPocMsbCycleVal = default!;
        PhAlfEnabledFlag = default!;
        PhNumAlfApsIdsLuma = default!;
        PhAlfApsIdLuma.AsSpan().Clear();
        PhAlfCbEnabledFlag = default!;
        PhAlfCrEnabledFlag = default!;
        PhAlfApsIdChroma = default!;
        PhAlfCcCbEnabledFlag = default!;
        PhAlfCcCbApsId = default!;
        PhAlfCcCrEnabledFlag = default!;
        PhAlfCcCrApsId = default!;
        PhLmcsEnabledFlag = default!;
        PhLmcsApsId = default!;
        PhChromaResidualScaleFlag = default!;
        PhExplicitScalingListEnabledFlag = default!;
        PhScalingListApsId = default!;
        PhVirtualBoundariesPresentFlag = default!;
        PhNumVerVirtualBoundaries = default!;
        PhVirtualBoundaryPosXMinus1.AsSpan().Clear();
        PhNumHorVirtualBoundaries = default!;
        PhVirtualBoundaryPosYMinus1.AsSpan().Clear();
        PhPicOutputFlag = default!;
        PhRefPicLists.Reset();
        PhPartitionConstraintsOverrideFlag = default!;
        PhLog2DiffMinQtMinCbIntraSliceLuma = default!;
        PhMaxMttHierarchyDepthIntraSliceLuma = default!;
        PhLog2DiffMaxBtMinQtIntraSliceLuma = default!;
        PhLog2DiffMaxTtMinQtIntraSliceLuma = default!;
        PhLog2DiffMinQtMinCbIntraSliceChroma = default!;
        PhMaxMttHierarchyDepthIntraSliceChroma = default!;
        PhLog2DiffMaxBtMinQtIntraSliceChroma = default!;
        PhLog2DiffMaxTtMinQtIntraSliceChroma = default!;
        PhCuQpDeltaSubdivIntraSlice = default!;
        PhCuChromaQpOffsetSubdivIntraSlice = default!;
        PhLog2DiffMinQtMinCbInterSlice = default!;
        PhMaxMttHierarchyDepthInterSlice = default!;
        PhLog2DiffMaxBtMinQtInterSlice = default!;
        PhLog2DiffMaxTtMinQtInterSlice = default!;
        PhCuQpDeltaSubdivInterSlice = default!;
        PhCuChromaQpOffsetSubdivInterSlice = default!;
        PhTemporalMvpEnabledFlag = default!;
        PhCollocatedFromL0Flag = default!;
        PhCollocatedRefIdx = default!;
        PhMmvdFullpelOnlyFlag = default!;
        PhMvdL1ZeroFlag = default!;
        PhBdofDisabledFlag = default!;
        PhDmvrDisabledFlag = default!;
        PhProfDisabledFlag = default!;
        PhPredWeightTable.Reset();
        PhQpDelta = default!;
        PhJointCbcrSignFlag = default!;
        PhSaoLumaEnabledFlag = default!;
        PhSaoChromaEnabledFlag = default!;
        PhDeblockingParamsPresentFlag = default!;
        PhDeblockingFilterDisabledFlag = default!;
        PhLumaBetaOffsetDiv2 = default!;
        PhLumaTcOffsetDiv2 = default!;
        PhCbBetaOffsetDiv2 = default!;
        PhCbTcOffsetDiv2 = default!;
        PhCrBetaOffsetDiv2 = default!;
        PhCrTcOffsetDiv2 = default!;
        PhExtensionLength = default!;
        PhExtensionDataByte.AsSpan().Clear();
    }
}

internal sealed partial class H266RefPicLists
{
    public void Reset()
    {
        RplSpsFlag.AsSpan().Clear();
        RplIdx.AsSpan().Clear();
        foreach (var x in RplRefList) x.Reset();
        PocLsbLt.AsSpan().Clear();
        DeltaPocMsbCyclePresentFlag.AsSpan().Clear();
        DeltaPocMsbCycleLt.AsSpan().Clear();
    }
}

internal sealed partial class H266RawPredWeightTable
{
    public void Reset()
    {
        LumaLog2WeightDenom = default!;
        DeltaChromaLog2WeightDenom = default!;
        NumL0Weights = default!;
        LumaWeightL0Flag.AsSpan().Clear();
        ChromaWeightL0Flag.AsSpan().Clear();
        DeltaLumaWeightL0.AsSpan().Clear();
        LumaOffsetL0.AsSpan().Clear();
        DeltaChromaWeightL0.AsSpan().Clear();
        DeltaChromaOffsetL0.AsSpan().Clear();
        NumL1Weights = default!;
        LumaWeightL1Flag.AsSpan().Clear();
        ChromaWeightL1Flag.AsSpan().Clear();
        DeltaLumaWeightL1.AsSpan().Clear();
        LumaOffsetL1.AsSpan().Clear();
        DeltaChromaWeightL1.AsSpan().Clear();
        DeltaChromaOffsetL1.AsSpan().Clear();
        NumWeightsL0 = default!;
        NumWeightsL1 = default!;
    }
}

internal sealed partial class H266RefPicListStruct
{
    public void Reset()
    {
        NumRefEntries = default!;
        LtrpInHeaderFlag = default!;
        InterLayerRefPicFlag.AsSpan().Clear();
        StRefPicFlag.AsSpan().Clear();
        AbsDeltaPocSt.AsSpan().Clear();
        StrpEntrySignFlag.AsSpan().Clear();
        RplsPocLsbLt.AsSpan().Clear();
        IlrpIdx.AsSpan().Clear();
    }
}
