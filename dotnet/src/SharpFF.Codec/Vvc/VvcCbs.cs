// Port of libavcodec/cbs_h266.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;

namespace SharpFF.Codec.Vvc;

internal static partial class VvcSyntax
{
    internal static int H266ReadRbspTrailingBits(VvcCbs ctx, BitCtx rw)
    {
        CbsU(rw, 1, 1u, 1u);
        while (GetBitsCount(rw) % 8 != 0)
            CbsU(rw, 1, 0u, 0u);
        return 0;
    }

    internal static int H266ReadNalUnitHeader(VvcCbs ctx, BitCtx rw, H266RawNALUnitHeader current, int expectedNalUnitType)
    {
        CbsU(rw, 1, 0u, 0u);
        current.NuhReservedZeroBit = (byte)CbsU(rw, 1, 0u, 1u);

        current.NuhLayerId = (byte)CbsU(rw, 6, 0u, 55u);

        if (expectedNalUnitType >= 0)
            current.NalUnitType = (byte)CbsU(rw, 5, (uint)expectedNalUnitType, (uint)expectedNalUnitType);
        else
            current.NalUnitType = (byte)CbsU(rw, 5, 0u, (uint)((1UL << 5) - 1UL));

        current.NuhTemporalIdPlus1 = (byte)CbsU(rw, 3, 1u, 7u);
        return 0;
    }

    internal static int H266ReadByteAlignment(VvcCbs ctx, BitCtx rw)
    {
        CbsU(rw, 1, 1u, 1u);
        while (GetBitsCount(rw) % 8 != 0)
            CbsU(rw, 1, 0u, 0u);
        return 0;
    }

    internal static int H266ReadGeneralConstraintsInfo(VvcCbs ctx, BitCtx rw, H266GeneralConstraintsInfo current)
    {
        int i = 0, numAdditionalBitsUsed = 0;

        current.GciPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.GciPresentFlag != 0)
        {
            // general
            current.GciIntraOnlyConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciAllLayersIndependentConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciOneAuOnlyConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);

            // picture format
            current.GciSixteenMinusMaxBitdepthConstraintIdc = (byte)CbsU(rw, 4, 0u, 8u);
            current.GciThreeMinusMaxChromaFormatConstraintIdc = (byte)CbsU(rw, 2, 0u, (uint)((1UL << 2) - 1UL));

            // NAL unit type related
            current.GciNoMixedNaluTypesInPicConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoTrailConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoStsaConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoRaslConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoRadlConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoIdrConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoCraConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoGdrConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoApsConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoIdrRplConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);

            // tile, slice, subpicture partitioning
            current.GciOneTilePerPicConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciPicHeaderInSliceHeaderConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciOneSlicePerPicConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoRectangularSliceConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciOneSlicePerSubpicConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoSubpicInfoConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);

            // CTU and block partitioning
            current.GciThreeMinusMaxLog2CtuSizeConstraintIdc = (byte)CbsU(rw, 2, 0u, (uint)((1UL << 2) - 1UL));
            current.GciNoPartitionConstraintsOverrideConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoMttConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoQtbttDualTreeIntraConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);

            // intra
            current.GciNoPaletteConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoIbcConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoIspConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoMrlConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoMipConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoCclmConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);

            // inter
            current.GciNoRefPicResamplingConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoResChangeInClvsConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoWeightedPredictionConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoRefWraparoundConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoTemporalMvpConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoSbtmvpConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoAmvrConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoBdofConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoSmvdConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoDmvrConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoMmvdConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoAffineMotionConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoProfConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoBcwConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoCiipConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoGpmConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);

            // transform, quantization, residual
            current.GciNoLumaTransformSize64ConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoTransformSkipConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoBdpcmConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoMtsConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoLfnstConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoJointCbcrConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoSbtConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoActConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoExplicitScalingListConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoDepQuantConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoSignDataHidingConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoCuQpDeltaConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoChromaQpOffsetConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);

            // loop filter
            current.GciNoSaoConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoAlfConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoCcalfConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoLmcsConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoLadfConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNoVirtualBoundariesConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GciNumAdditionalBits = (byte)CbsU(rw, 8, 0u, (uint)((1UL << 8) - 1UL));
            if (current.GciNumAdditionalBits > 5)
            {
                current.GciAllRapPicturesConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
                current.GciNoExtendedPrecisionProcessingConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
                current.GciNoTsResidualCodingRiceConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
                current.GciNoRrcRiceExtensionConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
                current.GciNoPersistentRiceAdaptationConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
                current.GciNoReverseLastSigCoeffConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
                numAdditionalBitsUsed = 6;
            }
            else
            {
                current.GciAllRapPicturesConstraintFlag = 0;
                current.GciNoExtendedPrecisionProcessingConstraintFlag = 0;
                current.GciNoTsResidualCodingRiceConstraintFlag = 0;
                current.GciNoRrcRiceExtensionConstraintFlag = 0;
                current.GciNoPersistentRiceAdaptationConstraintFlag = 0;
                current.GciNoReverseLastSigCoeffConstraintFlag = 0;
                numAdditionalBitsUsed = 0;
            }

            for (i = 0; i < current.GciNumAdditionalBits - numAdditionalBitsUsed; i++)
                current.GciReservedBit[i] = (byte)CbsU(rw, 1, 0u, 1u);
        }
        while (GetBitsCount(rw) % 8 != 0)
            CbsU(rw, 1, 0u, 0u);
        return 0;
    }

    internal static int H266ReadProfileTierLevel(VvcCbs ctx, BitCtx rw, H266RawProfileTierLevel current, int profileTierPresentFlag, int maxNumSubLayersMinus1)
    {
        int err = 0;
        int i = 0;

        if (profileTierPresentFlag != 0)
        {
            current.GeneralProfileIdc = (byte)CbsU(rw, 7, 0u, (uint)((1UL << 7) - 1UL));
            current.GeneralTierFlag = (byte)CbsU(rw, 1, 0u, 1u);
        }
        current.GeneralLevelIdc = (byte)CbsU(rw, 8, 0u, (uint)((1UL << 8) - 1UL));
        current.PtlFrameOnlyConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.PtlMultilayerEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (profileTierPresentFlag != 0)
        {
            err = H266ReadGeneralConstraintsInfo(ctx, rw, current.GeneralConstraintsInfo);
            if (err < 0)
                return err;
        }
        for (i = maxNumSubLayersMinus1 - 1; i >= 0; i--)
            current.PtlSublayerLevelPresentFlag[i] = (byte)CbsU(rw, 1, 0u, 1u);
        while (GetBitsCount(rw) % 8 != 0)
            current.PtlReservedZeroBit = (byte)CbsU(rw, 1, 0u, 1u);
        for (i = maxNumSubLayersMinus1 - 1; i >= 0; i--)
        {
            if (current.PtlSublayerLevelPresentFlag[i] != 0)
                current.SublayerLevelIdc[i] = (byte)CbsU(rw, 8, 0u, (uint)((1UL << 8) - 1UL));
        }
        if (profileTierPresentFlag != 0)
        {
            current.PtlNumSubProfiles = (byte)CbsU(rw, 8, 0u, (uint)((1UL << 8) - 1UL));
            for (i = 0; i < current.PtlNumSubProfiles; i++)
                current.GeneralSubProfileIdc[i] = CbsU(rw, 32, 0u, (uint)((1UL << 32) - 1UL));
        }
        return 0;
    }

    internal static int H266ReadVuiParametersDefault(VvcCbs ctx, BitCtx rw, H266RawVUI current)
    {
        // defined in D.8
        current.VuiProgressiveSourceFlag = 0;
        current.VuiInterlacedSourceFlag = 0;

        current.VuiNonPackedConstraintFlag = 0;
        current.VuiNonProjectedConstraintFlag = 0;

        current.VuiAspectRatioConstantFlag = 0;
        current.VuiAspectRatioIdc = 0;

        current.VuiOverscanInfoPresentFlag = 0;

        current.VuiColourPrimaries = 2;
        current.VuiTransferCharacteristics = 2;
        current.VuiMatrixCoeffs = 2;
        current.VuiFullRangeFlag = 0;

        current.VuiChromaSampleLocTypeFrame = 6;
        current.VuiChromaSampleLocTypeTopField = 6;
        current.VuiChromaSampleLocTypeBottomField = 6;
        return 0;
    }

    internal static int H266ReadVuiParameters(VvcCbs ctx, BitCtx rw, H266RawVUI current, byte chromaFormatIdc)
    {
        current.VuiProgressiveSourceFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.VuiInterlacedSourceFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.VuiNonPackedConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.VuiNonProjectedConstraintFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.VuiAspectRatioInfoPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.VuiAspectRatioInfoPresentFlag != 0)
        {
            current.VuiAspectRatioConstantFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.VuiAspectRatioIdc = (byte)CbsU(rw, 8, 0u, (uint)((1UL << 8) - 1UL));
            if (current.VuiAspectRatioIdc == 255)
            {
                current.VuiSarWidth = (ushort)CbsU(rw, 16, 0u, (uint)((1UL << 16) - 1UL));
                current.VuiSarHeight = (ushort)CbsU(rw, 16, 0u, (uint)((1UL << 16) - 1UL));
            }
        }
        else
        {
            current.VuiAspectRatioConstantFlag = 0;
            current.VuiAspectRatioIdc = 0;
        }
        current.VuiOverscanInfoPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.VuiOverscanInfoPresentFlag != 0)
            current.VuiOverscanAppropriateFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.VuiColourDescriptionPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.VuiColourDescriptionPresentFlag != 0)
        {
            current.VuiColourPrimaries = (byte)CbsU(rw, 8, 0u, (uint)((1UL << 8) - 1UL));
            current.VuiTransferCharacteristics = (byte)CbsU(rw, 8, 0u, (uint)((1UL << 8) - 1UL));
            current.VuiMatrixCoeffs = (byte)CbsU(rw, 8, 0u, (uint)((1UL << 8) - 1UL));
            current.VuiFullRangeFlag = (byte)CbsU(rw, 1, 0u, 1u);
        }
        else
        {
            current.VuiColourPrimaries = 2;
            current.VuiTransferCharacteristics = 2;
            current.VuiMatrixCoeffs = 2;
            current.VuiFullRangeFlag = 0;
        }
        current.VuiChromaLocInfoPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (chromaFormatIdc != 1 && current.VuiChromaLocInfoPresentFlag != 0)
            return ErrInvalidData;
        if (current.VuiChromaLocInfoPresentFlag != 0)
        {
            if (current.VuiProgressiveSourceFlag != 0 && current.VuiInterlacedSourceFlag == 0)
                current.VuiChromaSampleLocTypeFrame = (byte)CbsUe(rw, 0u, 6u);
            else
            {
                current.VuiChromaSampleLocTypeTopField = (byte)CbsUe(rw, 0u, 6u);
                current.VuiChromaSampleLocTypeBottomField = (byte)CbsUe(rw, 0u, 6u);
            }
        }
        else
        {
            if (chromaFormatIdc == 1)
            {
                current.VuiChromaSampleLocTypeFrame = 6;
                current.VuiChromaSampleLocTypeTopField = current.VuiChromaSampleLocTypeFrame;
                current.VuiChromaSampleLocTypeBottomField = current.VuiChromaSampleLocTypeFrame;
            }
        }
        return 0;
    }

    internal static int H266ReadVuiPayload(VvcCbs ctx, BitCtx rw, H266RawVUI current, ushort vuiPayloadSize, byte chromaFormatIdc)
    {
        int err = 0;
        int startPosition = 0, currentPosition = 0;

        startPosition = GetBitsCount(rw);
        err = H266ReadVuiParameters(ctx, rw, current, chromaFormatIdc);
        if (err < 0)
            return err;
        currentPosition = GetBitsCount(rw) - startPosition;

        if (currentPosition < 8 * vuiPayloadSize)
        {
            SkipPayloadExtension(rw, (uint)vuiPayloadSize, currentPosition);
            CbsU(rw, 1, 1u, 1u);
            while (GetBitsCount(rw) % 8 != 0)
                CbsU(rw, 1, 0u, 0u);
        }
        return 0;
    }

    internal static int H266ReadDpbParameters(VvcCbs ctx, BitCtx rw, H266DpbParameters current, byte maxSublayersMinus1, byte sublayerInfoFlag)
    {
        int i = 0;
        for (i = sublayerInfoFlag != 0 ? 0 : maxSublayersMinus1; i <= maxSublayersMinus1; i++)
        {
            current.DpbMaxDecPicBufferingMinus1[i] = (byte)CbsUe(rw, 0u, (uint)(VVC_MAX_DPB_SIZE - 1));
            current.DpbMaxNumReorderPics[i] = (byte)CbsUe(rw, 0u, (uint)current.DpbMaxDecPicBufferingMinus1[i]);
            current.DpbMaxLatencyIncreasePlus1[i] = (byte)CbsUe(rw, 0u, 4294967295u - 1u);
        }

        if (sublayerInfoFlag == 0)
        {
            for (i = 0; i < maxSublayersMinus1; i++)
            {
                current.DpbMaxDecPicBufferingMinus1[i] = current.DpbMaxDecPicBufferingMinus1[maxSublayersMinus1];
                current.DpbMaxNumReorderPics[i] = current.DpbMaxNumReorderPics[maxSublayersMinus1];
                current.DpbMaxLatencyIncreasePlus1[i] = current.DpbMaxLatencyIncreasePlus1[maxSublayersMinus1];
            }
        }

        return 0;
    }

    internal static int H266ReadRefPicListStruct(VvcCbs ctx, BitCtx rw, H266RefPicListStruct current, byte listIdx, byte rplsIdx, H266RawSPS sps)
    {
        VvcCbs h266 = ctx;
        int i = 0, j = 0, generalLayerIdx = -1, numDirectRefLayers = 0;
        H266RawVPS vps = h266.Vps[sps.SpsVideoParameterSetId];

        if (vps == null)
            return ErrInvalidData;
        // 7.4.3.3 (29)
        for (i = 0; i <= vps.VpsMaxLayersMinus1; i++)
        {
            if (sps.NalUnitHeader.NuhLayerId == vps.VpsLayerId[i])
            {
                generalLayerIdx = i;
                break;
            }
        }
        if (generalLayerIdx < 0)
            return ErrInvalidData;
        // 7.4.3.3 (28)
        for (j = 0; j <= vps.VpsMaxLayersMinus1; j++)
        {
            if (vps.VpsDirectRefLayerFlag[generalLayerIdx * 64 + j] != 0)
                numDirectRefLayers++;
        }

        current.NumRefEntries = (byte)CbsUe(rw, 0u, (uint)VVC_MAX_REF_ENTRIES);
        if (sps.SpsLongTermRefPicsFlag != 0 && rplsIdx < sps.SpsNumRefPicLists[listIdx] && current.NumRefEntries > 0)
            current.LtrpInHeaderFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (sps.SpsLongTermRefPicsFlag != 0 && rplsIdx == sps.SpsNumRefPicLists[listIdx])
            current.LtrpInHeaderFlag = 1;
        for (i = 0, j = 0; i < current.NumRefEntries; i++)
        {
            if (sps.SpsInterLayerPredictionEnabledFlag != 0)
                current.InterLayerRefPicFlag[i] = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.InterLayerRefPicFlag[i] = 0;

            if (current.InterLayerRefPicFlag[i] == 0)
            {
                if (sps.SpsLongTermRefPicsFlag != 0)
                    current.StRefPicFlag[i] = (byte)CbsU(rw, 1, 0u, 1u);
                else
                    current.StRefPicFlag[i] = 1;
                if (current.StRefPicFlag[i] != 0)
                {
                    int absDeltaPocSt = 0;
                    current.AbsDeltaPocSt[i] = (byte)CbsUe(rw, 0u, (uint)((1UL << 15) - 1UL));
                    if ((sps.SpsWeightedPredFlag != 0 || sps.SpsWeightedBipredFlag != 0) && i != 0)
                        absDeltaPocSt = current.AbsDeltaPocSt[i];
                    else
                        absDeltaPocSt = current.AbsDeltaPocSt[i] + 1;
                    if (absDeltaPocSt > 0)
                        current.StrpEntrySignFlag[i] = (byte)CbsU(rw, 1, 0u, 1u);
                }
                else
                {
                    if (current.LtrpInHeaderFlag == 0)
                    {
                        byte bits = (byte)(sps.SpsLog2MaxPicOrderCntLsbMinus4 + 4);
                        current.RplsPocLsbLt[j] = (byte)CbsU(rw, bits, 0u, (uint)((1UL << bits) - 1UL));
                        j++;
                    }
                }
            }
            else
            {
                if (numDirectRefLayers == 0)
                    return ErrInvalidData;
                current.IlrpIdx[i] = (byte)CbsUe(rw, 0u, (uint)(numDirectRefLayers - 1));
            }
        }
        return 0;
    }

    internal static int H266ReadRefPicLists(VvcCbs ctx, BitCtx rw, H266RawSPS sps, H266RawPPS pps, H266RefPicLists current)
    {
        H266RefPicListStruct refList = null!;
        int err = 0, i = 0, j = 0, numLtrpEntries = 0;
        for (i = 0; i < 2; i++)
        {
            if (sps.SpsNumRefPicLists[i] > 0 && (i == 0 || (i == 1 && pps.PpsRpl1IdxPresentFlag != 0)))
                current.RplSpsFlag[i] = (byte)CbsU(rw, 1, 0u, 1u);
            else
            {
                if (sps.SpsNumRefPicLists[i] == 0)
                    current.RplSpsFlag[i] = 0;
                else
                {
                    if (pps.PpsRpl1IdxPresentFlag == 0 && i == 1)
                        current.RplSpsFlag[1] = current.RplSpsFlag[0];
                }
            }
            if (current.RplSpsFlag[i] != 0)
            {
                if (sps.SpsNumRefPicLists[i] > 1 && (i == 0 || (i == 1 && pps.PpsRpl1IdxPresentFlag != 0)))
                {
                    byte bits = (byte)CeilLog2(sps.SpsNumRefPicLists[i]);
                    current.RplIdx[i] = (byte)CbsU(rw, bits, 0u, (uint)(sps.SpsNumRefPicLists[i] - 1));
                }
                else if (sps.SpsNumRefPicLists[i] == 1)
                    current.RplIdx[i] = 0;
                else if (i == 1 && pps.PpsRpl1IdxPresentFlag == 0)
                    current.RplIdx[1] = current.RplIdx[0];
                else
                {
                    // how to handle this? or never happpend?
                    return ErrPatchWelcome;
                }
                current.RplRefList[i].CopyFrom(sps.SpsRefPicListStruct[i * 64 + current.RplIdx[i]]);
            }
            else
            {
                err = H266ReadRefPicListStruct(ctx, rw, current.RplRefList[i], (byte)i, sps.SpsNumRefPicLists[i], sps);
                if (err < 0)
                    return err;
            }
            refList = current.RplRefList[i];

            numLtrpEntries = 0;
            for (int k = 0; k < refList.NumRefEntries; k++)
            {
                if (refList.InterLayerRefPicFlag[k] == 0)
                {
                    if (refList.StRefPicFlag[k] == 0)
                        numLtrpEntries++;
                }
            }

            for (j = 0; j < numLtrpEntries; j++)
            {
                if (refList.LtrpInHeaderFlag != 0)
                    current.PocLsbLt[i * 29 + j] = (ushort)CbsU(rw, sps.SpsLog2MaxPicOrderCntLsbMinus4 + 4, 0u, (uint)((1UL << sps.SpsLog2MaxPicOrderCntLsbMinus4 + 4) - 1UL));
                current.DeltaPocMsbCyclePresentFlag[i * 29 + j] = (byte)CbsU(rw, 1, 0u, 1u);
                if (current.DeltaPocMsbCyclePresentFlag[i * 29 + j] != 0)
                {
                    uint max = (uint)(1 << 32 - sps.SpsLog2MaxPicOrderCntLsbMinus4 - 4);
                    current.DeltaPocMsbCycleLt[i * 29 + j] = (ushort)CbsUe(rw, 0u, max);
                }
            }
        }
        return 0;
    }

    internal static int H266ReadGeneralTimingHrdParameters(VvcCbs ctx, BitCtx rw, H266RawGeneralTimingHrdParameters current)
    {
        current.NumUnitsInTick = CbsU(rw, 32, 0u, (uint)((1UL << 32) - 1UL));
        current.TimeScale = CbsU(rw, 32, 1u, (uint)((1UL << 32) - 1UL));
        current.GeneralNalHrdParamsPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.GeneralVclHrdParamsPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);

        if (current.GeneralNalHrdParamsPresentFlag != 0 || current.GeneralVclHrdParamsPresentFlag != 0)
        {
            current.GeneralSamePicTimingInAllOlsFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.GeneralDuHrdParamsPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (current.GeneralDuHrdParamsPresentFlag != 0)
                current.TickDivisorMinus2 = (byte)CbsU(rw, 8, 0u, (uint)((1UL << 8) - 1UL));
            current.BitRateScale = (byte)CbsU(rw, 4, 0u, (uint)((1UL << 4) - 1UL));
            current.CpbSizeScale = (byte)CbsU(rw, 4, 0u, (uint)((1UL << 4) - 1UL));
            if (current.GeneralDuHrdParamsPresentFlag != 0)
                current.CpbSizeDuScale = (byte)CbsU(rw, 4, 0u, (uint)((1UL << 4) - 1UL));
            current.HrdCpbCntMinus1 = (byte)CbsUe(rw, 0u, 31u);
        }
        else
        {
            // infer general_same_pic_timing_in_all_ols_flag?
            current.GeneralDuHrdParamsPresentFlag = 0;
        }
        return 0;
    }

    internal static int H266ReadSublayerHrdParameters(VvcCbs ctx, BitCtx rw, H266RawSubLayerHRDParameters current, int sublayerId, H266RawGeneralTimingHrdParameters general)
    {
        int i = 0;
        for (i = 0; i <= general.HrdCpbCntMinus1; i++)
        {
            current.BitRateValueMinus1[sublayerId * 32 + i] = CbsUe(rw, 0u, 4294967295u - 1u);
            current.CpbSizeValueMinus1[sublayerId * 32 + i] = CbsUe(rw, 0u, 4294967295u - 1u);
            if (general.GeneralDuHrdParamsPresentFlag != 0)
            {
                current.CpbSizeDuValueMinus1[sublayerId * 32 + i] = CbsUe(rw, 0u, 4294967295u - 1u);
                current.BitRateDuValueMinus1[sublayerId * 32 + i] = CbsUe(rw, 0u, 4294967295u - 1u);
            }
            current.CbrFlag[sublayerId * 32 + i] = (byte)CbsU(rw, 1, 0u, 1u);
        }
        return 0;
    }

    internal static int H266ReadOlsTimingHrdParameters(VvcCbs ctx, BitCtx rw, H266RawOlsTimingHrdParameters current, byte firstSublayer, byte maxSublayersMinus1, H266RawGeneralTimingHrdParameters general)
    {
        int err = 0;
        int i = 0;
        for (i = firstSublayer; i <= maxSublayersMinus1; i++)
        {
            current.FixedPicRateGeneralFlag[i] = (byte)CbsU(rw, 1, 0u, 1u);
            if (current.FixedPicRateGeneralFlag[i] == 0)
                current.FixedPicRateWithinCvsFlag[i] = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.FixedPicRateWithinCvsFlag[i] = 1;
            if (current.FixedPicRateWithinCvsFlag[i] != 0)
            {
                current.ElementalDurationInTcMinus1[i] = (ushort)CbsUe(rw, 0u, 2047u);
                current.LowDelayHrdFlag[i] = 0;
            }
            else if ((general.GeneralNalHrdParamsPresentFlag != 0 || general.GeneralVclHrdParamsPresentFlag != 0) && general.HrdCpbCntMinus1 == 0)
                current.LowDelayHrdFlag[i] = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.LowDelayHrdFlag[i] = 0;
            if (general.GeneralNalHrdParamsPresentFlag != 0)
            {
                err = H266ReadSublayerHrdParameters(ctx, rw, current.NalSubLayerHrdParameters, i, general);
                if (err < 0)
                    return err;
            }
            if (general.GeneralVclHrdParamsPresentFlag != 0)
            {
                err = H266ReadSublayerHrdParameters(ctx, rw, current.NalSubLayerHrdParameters, i, general);
                if (err < 0)
                    return err;
            }
        }
        return 0;
    }

    internal static int H266ReadOpi(VvcCbs ctx, BitCtx rw, H266RawOPI current)
    {
        int err = 0;

        err = H266ReadNalUnitHeader(ctx, rw, current.NalUnitHeader, VVC_OPI_NUT);

        if (err < 0)
            return err;

        current.OpiOlsInfoPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.OpiHtidInfoPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);

        if (current.OpiOlsInfoPresentFlag != 0)
            current.OpiOlsIdx = (ushort)CbsUe(rw, 0u, (uint)(VVC_MAX_TOTAL_NUM_OLSS - 1));

        if (current.OpiHtidInfoPresentFlag != 0)
            current.OpiHtidPlus1 = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));

        current.OpiExtensionFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.OpiExtensionFlag != 0)
            SkipExtension(rw);
        err = H266ReadRbspTrailingBits(ctx, rw);
        if (err < 0)
            return err;

        return 0;
    }

    internal static int H266ReadDci(VvcCbs ctx, BitCtx rw, H266RawDCI current)
    {
        int err = 0;
        int i = 0;

        err = H266ReadNalUnitHeader(ctx, rw, current.NalUnitHeader, VVC_DCI_NUT);

        if (err < 0)
            return err;

        current.DciReservedZero4bits = (byte)CbsU(rw, 4, 0u, (uint)((1UL << 4) - 1UL));
        current.DciNumPtlsMinus1 = (byte)CbsU(rw, 4, 0u, (uint)((1UL << 4) - 1UL));
        for (i = 0; i <= current.DciNumPtlsMinus1; i++)
        {
            err = H266ReadProfileTierLevel(ctx, rw, current.DciProfileTierLevel[i], 1, 0);
            if (err < 0)
                return err;
        }

        current.DciExtensionFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.DciExtensionFlag != 0)
            SkipExtension(rw);
        err = H266ReadRbspTrailingBits(ctx, rw);
        if (err < 0)
            return err;

        return 0;
    }

    internal static int H266ReadVps(VvcCbs ctx, BitCtx rw, H266RawVPS current)
    {
        int err = 0, i = 0, j = 0, k = 0;
        ushort totalNumOlss = 0;
        byte olsModeIdc = 0;
        ushort numMultiLayerOlss = 0;
        Span<byte> layerIncludedInOlsFlag = stackalloc byte[16448];
        Span<byte> numRefLayers = stackalloc byte[64];
        Span<byte> referenceLayerIdx = stackalloc byte[4096];

        err = H266ReadNalUnitHeader(ctx, rw, current.NalUnitHeader, VVC_VPS_NUT);

        if (err < 0)
            return err;

        current.VpsVideoParameterSetId = (byte)CbsU(rw, 4, 1u, (uint)(VVC_MAX_VPS_COUNT - 1));
        current.VpsMaxLayersMinus1 = (byte)CbsU(rw, 6, 0u, (uint)((1UL << 6) - 1UL));
        current.VpsMaxSublayersMinus1 = (byte)CbsU(rw, 3, 0u, 6u);
        if (current.VpsMaxLayersMinus1 > 0 && current.VpsMaxSublayersMinus1 > 0)
            current.VpsDefaultPtlDpbHrdMaxTidFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.VpsDefaultPtlDpbHrdMaxTidFlag = 1;

        if (current.VpsMaxLayersMinus1 > 0)
            current.VpsAllIndependentLayersFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.VpsAllIndependentLayersFlag = 1;

        for (i = 0; i <= current.VpsMaxLayersMinus1; i++)
        {
            current.VpsLayerId[i] = (byte)CbsU(rw, 6, 0u, (uint)((1UL << 6) - 1UL));
            if (i > 0 && current.VpsLayerId[i] <= current.VpsLayerId[i - 1])
                return ErrInvalidData;
            if (i > 0 && current.VpsAllIndependentLayersFlag == 0)
            {
                current.VpsIndependentLayerFlag[i] = (byte)CbsU(rw, 1, 0u, 1u);
                if (current.VpsIndependentLayerFlag[i] == 0)
                {
                    current.VpsMaxTidRefPresentFlag[i] = (byte)CbsU(rw, 1, 0u, 1u);
                    for (j = 0; j < i; j++)
                    {
                        current.VpsDirectRefLayerFlag[i * 64 + j] = (byte)CbsU(rw, 1, 0u, 1u);
                        if (current.VpsMaxTidRefPresentFlag[i] != 0 && current.VpsDirectRefLayerFlag[i * 64 + j] != 0)
                            current.VpsMaxTidIlRefPicsPlus1[i * 63 + j] = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));
                        else
                            current.VpsMaxTidIlRefPicsPlus1[i * 63 + j] = (byte)(current.VpsMaxSublayersMinus1 + 1);
                    }
                }
                else
                {
                    for (j = 0; j < i; j++)
                        current.VpsDirectRefLayerFlag[i * 64 + j] = 0;
                }
            }
            else
            {
                current.VpsIndependentLayerFlag[i] = 1;
                for (j = 0; j < i; j++)
                    current.VpsDirectRefLayerFlag[i * 64 + j] = 0;
            }
        }

        if (current.VpsMaxLayersMinus1 > 0)
        {
            if (current.VpsAllIndependentLayersFlag != 0)
                current.VpsEachLayerIsAnOlsFlag = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.VpsEachLayerIsAnOlsFlag = 0;
            if (current.VpsEachLayerIsAnOlsFlag == 0)
            {
                if (current.VpsAllIndependentLayersFlag == 0)
                    current.VpsOlsModeIdc = (byte)CbsU(rw, 2, 0u, (uint)((1UL << 2) - 1UL));
                else
                    current.VpsOlsModeIdc = 2;
                if (current.VpsOlsModeIdc == 2)
                {
                    current.VpsNumOutputLayerSetsMinus2 = (byte)CbsU(rw, 8, 0u, (uint)((1UL << 8) - 1UL));
                    for (i = 1; i <= current.VpsNumOutputLayerSetsMinus2 + 1; i++)
                    {
                        for (j = 0; j <= current.VpsMaxLayersMinus1; j++)
                            current.VpsOlsOutputLayerFlag[i * 64 + j] = (byte)CbsU(rw, 1, 0u, 1u);
                    }
                }
                olsModeIdc = current.VpsOlsModeIdc;
            }
            else
                olsModeIdc = 4;
            if (olsModeIdc == 4 || olsModeIdc == 0 || olsModeIdc == 1)
                totalNumOlss = (ushort)(current.VpsMaxLayersMinus1 + 1);
            else if (olsModeIdc == 2)
                totalNumOlss = (ushort)(current.VpsNumOutputLayerSetsMinus2 + 2);
            current.VpsNumPtlsMinus1 = (byte)CbsU(rw, 8, 0u, (uint)(totalNumOlss - 1));
        }
        else
        {
            current.VpsEachLayerIsAnOlsFlag = 1;
            current.VpsNumPtlsMinus1 = 0;
        }

        for (i = 0; i <= current.VpsNumPtlsMinus1; i++)
        {
            if (i > 0)
                current.VpsPtPresentFlag[i] = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.VpsPtPresentFlag[i] = 1;

            if (current.VpsDefaultPtlDpbHrdMaxTidFlag == 0)
                current.VpsPtlMaxTid[i] = (byte)CbsU(rw, 3, 0u, (uint)current.VpsMaxSublayersMinus1);
            else
                current.VpsPtlMaxTid[i] = current.VpsMaxSublayersMinus1;
        }
        while (GetBitsCount(rw) % 8 != 0)
            CbsU(rw, 1, 0u, 0u);

        {
            // calc NumMultiLayerOlss
            int m = 0;
            Span<byte> dependencyFlag = stackalloc byte[4096];
            Span<ushort> numOutputLayersInOls = stackalloc ushort[257];
            Span<byte> numSubLayersInLayerInOls = stackalloc byte[66049];
            Span<byte> outputLayerIdx = stackalloc byte[16448];

            // 7.4.3.3 vps_direct_ref_layer_flag section
            for (i = 0; i <= current.VpsMaxLayersMinus1; i++)
            {
                for (j = 0; j <= current.VpsMaxLayersMinus1; j++)
                {
                    dependencyFlag[i * 64 + j] = current.VpsDirectRefLayerFlag[i * 64 + j];
                    for (k = 0; k < i; k++)
                    {
                        if (current.VpsDirectRefLayerFlag[i * 64 + k] != 0 && dependencyFlag[k * 64 + j] != 0)
                            dependencyFlag[i * 64 + j] = 1;
                    }
                }
            }
            for (i = 0; i <= current.VpsMaxLayersMinus1; i++)
            {
                int r = 0;
                for (j = 0, r = 0; j <= current.VpsMaxLayersMinus1; j++)
                {
                    if (dependencyFlag[i * 64 + j] != 0)
                        referenceLayerIdx[i * 64 + r++] = (byte)j;
                }
                numRefLayers[i] = (byte)r;
            }

            // 7.4.3.3 vps_ols_output_layer_flag section
            numOutputLayersInOls[0] = 1;
            numSubLayersInLayerInOls[0] = (byte)(current.VpsPtlMaxTid[current.VpsOlsPtlIdx[0]] + 1);
            for (i = 1; i < totalNumOlss; i++)
            {
                if (olsModeIdc == 4 || olsModeIdc == 0)
                {
                    numOutputLayersInOls[i] = 1;
                    if (current.VpsEachLayerIsAnOlsFlag != 0)
                        numSubLayersInLayerInOls[i * 257] = (byte)(current.VpsPtlMaxTid[current.VpsOlsPtlIdx[i]] + 1);
                    else
                    {
                        numSubLayersInLayerInOls[i * 257 + i] = (byte)(current.VpsPtlMaxTid[current.VpsOlsPtlIdx[i]] + 1);
                        for (k = i - 1; k >= 0; k--)
                        {
                            numSubLayersInLayerInOls[i * 257 + k] = 0;
                            for (m = k + 1; m <= i; m++)
                            {
                                byte maxSublayerNeeded = (byte)Min(numSubLayersInLayerInOls[i * 257 + m], current.VpsMaxTidIlRefPicsPlus1[m * 63 + k]);
                                if (current.VpsDirectRefLayerFlag[m * 64 + k] != 0 && numSubLayersInLayerInOls[i * 257 + k] < maxSublayerNeeded)
                                    numSubLayersInLayerInOls[i * 257 + k] = maxSublayerNeeded;
                            }
                        }
                    }
                }
                else if (current.VpsOlsModeIdc == 1)
                {
                    numOutputLayersInOls[i] = (ushort)(i + 1);
                    for (j = 0; j < numOutputLayersInOls[i]; j++)
                        numSubLayersInLayerInOls[i * 257 + j] = (byte)(current.VpsPtlMaxTid[current.VpsOlsPtlIdx[i]] + 1);
                }
                else if (current.VpsOlsModeIdc == 2)
                {
                    byte highestIncludedLayer = 0;
                    for (j = 0; j <= current.VpsMaxLayersMinus1; j++)
                    {
                        layerIncludedInOlsFlag[i * 64 + j] = 0;
                        numSubLayersInLayerInOls[i * 257 + j] = 0;
                    }
                    for (k = 0, j = 0; k <= current.VpsMaxLayersMinus1; k++)
                    {
                        if (current.VpsOlsOutputLayerFlag[i * 64 + k] != 0)
                        {
                            layerIncludedInOlsFlag[i * 64 + k] = 1;
                            highestIncludedLayer = (byte)k;
                            outputLayerIdx[i * 64 + j] = (byte)k;
                            numSubLayersInLayerInOls[i * 257 + k] = (byte)(current.VpsPtlMaxTid[current.VpsOlsPtlIdx[i]] + 1);
                            j++;
                        }
                    }
                    numOutputLayersInOls[i] = (ushort)j;
                    for (j = 0; j < numOutputLayersInOls[i]; j++)
                    {
                        int idx = outputLayerIdx[i * 64 + j];
                        for (k = 0; k < numRefLayers[idx]; k++)
                        {
                            if (layerIncludedInOlsFlag[i * 64 + referenceLayerIdx[idx * 64 + k]] == 0)
                                layerIncludedInOlsFlag[i * 64 + referenceLayerIdx[idx * 64 + k]] = 1;
                        }
                    }
                    for (k = highestIncludedLayer - 1; k >= 0; k--)
                    {
                        if (layerIncludedInOlsFlag[i * 64 + k] != 0 && current.VpsOlsOutputLayerFlag[i * 64 + k] == 0)
                        {
                            for (m = k + 1; m <= highestIncludedLayer; m++)
                            {
                                byte maxSublayerNeeded = (byte)Min(numSubLayersInLayerInOls[i * 257 + m], current.VpsMaxTidIlRefPicsPlus1[m * 63 + k]);
                                if (current.VpsDirectRefLayerFlag[m * 64 + k] != 0 && layerIncludedInOlsFlag[i * 64 + m] != 0 && numSubLayersInLayerInOls[i * 257 + k] < maxSublayerNeeded)
                                    numSubLayersInLayerInOls[i * 257 + k] = maxSublayerNeeded;
                            }
                        }
                    }
                }
            }
            for (i = 1; i < totalNumOlss; i++)
            {
                int numLayersInOls = 0;
                if (current.VpsEachLayerIsAnOlsFlag != 0)
                    numLayersInOls = 1;
                else if (current.VpsOlsModeIdc == 0 || current.VpsOlsModeIdc == 1)
                    numLayersInOls = i + 1;
                else if (current.VpsOlsModeIdc == 2)
                {
                    for (k = 0, j = 0; k <= current.VpsMaxLayersMinus1; k++)
                    {
                        if (layerIncludedInOlsFlag[i * 64 + k] != 0)
                            j++;
                    }
                    numLayersInOls = j;
                }
                if (numLayersInOls > 1)
                    numMultiLayerOlss++;
            }
            if (current.VpsEachLayerIsAnOlsFlag == 0 && numMultiLayerOlss == 0)
                return ErrInvalidData;
        }

        for (i = 0; i <= current.VpsNumPtlsMinus1; i++)
        {
            err = H266ReadProfileTierLevel(ctx, rw, current.VpsProfileTierLevel, current.VpsPtPresentFlag[i], current.VpsPtlMaxTid[i]);
            if (err < 0)
                return err;
        }
        for (i = 0; i < totalNumOlss; i++)
        {
            if (current.VpsNumPtlsMinus1 > 0 && current.VpsNumPtlsMinus1 + 1 != totalNumOlss)
                current.VpsOlsPtlIdx[i] = (byte)CbsU(rw, 8, 0u, (uint)current.VpsNumPtlsMinus1);
            else if (current.VpsNumPtlsMinus1 == 0)
                current.VpsOlsPtlIdx[i] = 0;
            else
                current.VpsOlsPtlIdx[i] = (byte)i;
        }

        if (current.VpsEachLayerIsAnOlsFlag == 0)
        {
            ushort vpsNumDpbParams = 0;
            current.VpsNumDpbParamsMinus1 = (ushort)CbsUe(rw, 0u, (uint)(numMultiLayerOlss - 1));
            if (current.VpsEachLayerIsAnOlsFlag != 0)
                vpsNumDpbParams = 0;
            else
                vpsNumDpbParams = (ushort)(current.VpsNumDpbParamsMinus1 + 1);

            if (current.VpsMaxSublayersMinus1 > 0)
                current.VpsSublayerDpbParamsPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.VpsSublayerDpbParamsPresentFlag = 0;

            for (i = 0; i < vpsNumDpbParams; i++)
            {
                if (current.VpsDefaultPtlDpbHrdMaxTidFlag == 0)
                    current.VpsDpbMaxTid[i] = (byte)CbsU(rw, 3, 0u, (uint)current.VpsMaxSublayersMinus1);
                else
                    current.VpsDpbMaxTid[i] = current.VpsMaxSublayersMinus1;
                err = H266ReadDpbParameters(ctx, rw, current.VpsDpbParams[i], current.VpsDpbMaxTid[i], current.VpsSublayerDpbParamsPresentFlag);
                if (err < 0)
                    return err;
            }
            for (i = 0; i < numMultiLayerOlss; i++)
            {
                current.VpsOlsDpbPicWidth[i] = (ushort)CbsUe(rw, 0u, 65535u);
                current.VpsOlsDpbPicHeight[i] = (ushort)CbsUe(rw, 0u, 65535u);
                current.VpsOlsDpbChromaFormat[i] = (byte)CbsU(rw, 2, 0u, (uint)((1UL << 2) - 1UL));
                current.VpsOlsDpbBitdepthMinus8[i] = (byte)CbsUe(rw, 0u, 8u);
                if (vpsNumDpbParams > 1 && vpsNumDpbParams != numMultiLayerOlss)
                    current.VpsOlsDpbParamsIdx[i] = (ushort)CbsUe(rw, 0u, (uint)(vpsNumDpbParams - 1));
                else if (vpsNumDpbParams == 1)
                    current.VpsOlsDpbParamsIdx[i] = 0;
                else
                    current.VpsOlsDpbParamsIdx[i] = (ushort)i;
            }
            current.VpsTimingHrdParamsPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (current.VpsTimingHrdParamsPresentFlag != 0)
            {
                err = H266ReadGeneralTimingHrdParameters(ctx, rw, current.VpsGeneralTimingHrdParameters);
                if (err < 0)
                    return err;
                if (current.VpsMaxSublayersMinus1 > 0)
                    current.VpsSublayerCpbParamsPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
                else
                    current.VpsSublayerCpbParamsPresentFlag = 0;
                current.VpsNumOlsTimingHrdParamsMinus1 = (ushort)CbsUe(rw, 0u, (uint)(numMultiLayerOlss - 1));
                for (i = 0; i <= current.VpsNumOlsTimingHrdParamsMinus1; i++)
                {
                    byte firstSublayer = 0;
                    if (current.VpsDefaultPtlDpbHrdMaxTidFlag == 0)
                        current.VpsHrdMaxTid[i] = (byte)CbsU(rw, 3, 0u, (uint)current.VpsMaxSublayersMinus1);
                    else
                        current.VpsHrdMaxTid[i] = current.VpsMaxSublayersMinus1;
                    firstSublayer = (byte)(current.VpsSublayerCpbParamsPresentFlag != 0 ? 0 : current.VpsHrdMaxTid[i]);
                    err = H266ReadOlsTimingHrdParameters(ctx, rw, current.VpsOlsTimingHrdParameters, firstSublayer, current.VpsMaxSublayersMinus1, current.VpsGeneralTimingHrdParameters);
                    if (err < 0)
                        return err;
                }
                if (current.VpsNumOlsTimingHrdParamsMinus1 > 0 && current.VpsNumOlsTimingHrdParamsMinus1 + 1 != numMultiLayerOlss)
                {
                    for (i = 0; i < numMultiLayerOlss; i++)
                        current.VpsOlsTimingHrdIdx[i] = (byte)CbsUe(rw, 0u, (uint)current.VpsNumOlsTimingHrdParamsMinus1);
                }
                else if (current.VpsNumOlsTimingHrdParamsMinus1 == 0)
                {
                    for (i = 0; i < numMultiLayerOlss; i++)
                        current.VpsOlsTimingHrdIdx[i] = 0;
                }
                else
                {
                    for (i = 0; i < numMultiLayerOlss; i++)
                        current.VpsOlsTimingHrdIdx[i] = (byte)i;
                }
            }
        }

        current.VpsExtensionFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.VpsExtensionFlag != 0)
            SkipExtension(rw);
        err = H266ReadRbspTrailingBits(ctx, rw);
        if (err < 0)
            return err;

        return 0;
    }

    internal static int H266ReadSpsRangeExtension(VvcCbs ctx, BitCtx rw, H266RawSPS current)
    {
        current.SpsExtendedPrecisionFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsTransformSkipEnabledFlag != 0)
            current.SpsTsResidualCodingRicePresentInShFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.SpsTsResidualCodingRicePresentInShFlag = 0;
        current.SpsRrcRiceExtensionFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.SpsPersistentRiceAdaptationEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.SpsReverseLastSigCoeffEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);

        return 0;
    }

    internal static int H266ReadSps(VvcCbs ctx, BitCtx rw, H266RawSPS current)
    {
        VvcCbs h266 = ctx;
        int err = 0, i = 0, j = 0, maxWidthMinus1 = 0, maxHeightMinus1 = 0;
        uint ctbLog2SizeY = 0, minCbLog2SizeY = 0, minQtLog2SizeIntraY = 0, minQtLog2SizeInterY = 0, ctbSizeY = 0, maxNumMergeCand = 0;
        uint tmpWidthVal = 0, tmpHeightVal = 0;
        byte qpBdOffset = 0, subWidthC = 0, subHeightC = 0;

        err = H266ReadNalUnitHeader(ctx, rw, current.NalUnitHeader, VVC_SPS_NUT);

        if (err < 0)
            return err;

        current.SpsSeqParameterSetId = (byte)CbsU(rw, 4, 0u, (uint)((1UL << 4) - 1UL));
        current.SpsVideoParameterSetId = (byte)CbsU(rw, 4, 0u, (uint)((1UL << 4) - 1UL));
        if (current.SpsVideoParameterSetId == 0 && h266.Vps[0] == null)
        {
            H266RawVPS vps = new H266RawVPS();
            if (vps == null)
                return ErrNoMem;
            vps.VpsMaxLayersMinus1 = 0;
            vps.VpsIndependentLayerFlag[0] = 1;
            vps.VpsLayerId[0] = current.NalUnitHeader.NuhLayerId;
            h266.Vps[0] = vps;
        }

        current.SpsMaxSublayersMinus1 = (byte)CbsU(rw, 3, 0u, (uint)(VVC_MAX_SUBLAYERS - 1));
        current.SpsChromaFormatIdc = (byte)CbsU(rw, 2, 0u, 3u);
        subWidthC = H266ReadSpsH266SubWidthC[current.SpsChromaFormatIdc];
        subHeightC = H266ReadSpsH266SubHeightC[current.SpsChromaFormatIdc];

        current.SpsLog2CtuSizeMinus5 = (byte)CbsU(rw, 2, 0u, 3u);
        ctbLog2SizeY = (uint)(current.SpsLog2CtuSizeMinus5 + 5);
        ctbSizeY = (uint)(1 << (int)ctbLog2SizeY);

        current.SpsPtlDpbHrdParamsPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsPtlDpbHrdParamsPresentFlag != 0)
        {
            err = H266ReadProfileTierLevel(ctx, rw, current.ProfileTierLevel, 1, current.SpsMaxSublayersMinus1);
            if (err < 0)
                return err;
        }
        current.SpsGdrEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.SpsRefPicResamplingEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsRefPicResamplingEnabledFlag != 0)
            current.SpsResChangeInClvsAllowedFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.SpsResChangeInClvsAllowedFlag = 0;

        current.SpsPicWidthMaxInLumaSamples = (ushort)CbsUe(rw, 1u, (uint)VVC_MAX_WIDTH);
        current.SpsPicHeightMaxInLumaSamples = (ushort)CbsUe(rw, 1u, (uint)VVC_MAX_HEIGHT);

        current.SpsConformanceWindowFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsConformanceWindowFlag != 0)
        {
            ushort maxOffsetsX = (ushort)((current.SpsPicWidthMaxInLumaSamples - 1) / subWidthC);
            ushort maxOffsetsY = (ushort)((current.SpsPicHeightMaxInLumaSamples - 1) / subHeightC);
            current.SpsConfWinLeftOffset = (ushort)CbsUe(rw, 0u, (uint)maxOffsetsX);
            current.SpsConfWinRightOffset = (ushort)CbsUe(rw, 0u, (uint)(maxOffsetsX - current.SpsConfWinLeftOffset));
            current.SpsConfWinTopOffset = (ushort)CbsUe(rw, 0u, (uint)maxOffsetsY);
            current.SpsConfWinBottomOffset = (ushort)CbsUe(rw, 0u, (uint)(maxOffsetsY - current.SpsConfWinTopOffset));
        }
        else
        {
            current.SpsConfWinLeftOffset = 0;
            current.SpsConfWinRightOffset = 0;
            current.SpsConfWinTopOffset = 0;
            current.SpsConfWinBottomOffset = 0;
        }

        tmpWidthVal = (uint)CeilRShift(current.SpsPicWidthMaxInLumaSamples, (int)ctbLog2SizeY);
        tmpHeightVal = (uint)CeilRShift(current.SpsPicHeightMaxInLumaSamples, (int)ctbLog2SizeY);
        maxWidthMinus1 = (int)(tmpWidthVal - 1u);
        maxHeightMinus1 = (int)(tmpHeightVal - 1u);

        current.SpsSubpicInfoPresentFlag = (byte)CbsU(rw, 1, 0u, (uint)(current.SpsResChangeInClvsAllowedFlag == 0 ? 1 : 0));
        if (current.SpsSubpicInfoPresentFlag != 0)
        {
            current.SpsNumSubpicsMinus1 = (ushort)CbsUe(rw, 0u, (uint)(VVC_MAX_SLICES - 1));
            if (current.SpsNumSubpicsMinus1 > 0)
            {
                current.SpsIndependentSubpicsFlag = (byte)CbsU(rw, 1, 0u, 1u);
                current.SpsSubpicSameSizeFlag = (byte)CbsU(rw, 1, 0u, 1u);
            }

            if (current.SpsNumSubpicsMinus1 > 0)
            {
                int wlen = CeilLog2((int)tmpWidthVal);
                int hlen = CeilLog2((int)tmpHeightVal);
                current.SpsSubpicCtuTopLeftX[0] = 0;
                current.SpsSubpicCtuTopLeftY[0] = 0;
                if ((uint)current.SpsPicWidthMaxInLumaSamples > ctbSizeY)
                    current.SpsSubpicWidthMinus1[0] = (ushort)CbsU(rw, wlen, 0u, (uint)maxWidthMinus1);
                else
                    current.SpsSubpicWidthMinus1[0] = (ushort)maxWidthMinus1;
                if ((uint)current.SpsPicHeightMaxInLumaSamples > ctbSizeY)
                    current.SpsSubpicHeightMinus1[0] = (ushort)CbsU(rw, hlen, 0u, (uint)maxHeightMinus1);
                else
                    current.SpsSubpicHeightMinus1[0] = (ushort)maxHeightMinus1;
                if (current.SpsIndependentSubpicsFlag == 0)
                {
                    current.SpsSubpicTreatedAsPicFlag[0] = (byte)CbsU(rw, 1, 0u, 1u);
                    current.SpsLoopFilterAcrossSubpicEnabledFlag[0] = (byte)CbsU(rw, 1, 0u, 1u);
                }
                else
                {
                    current.SpsSubpicTreatedAsPicFlag[0] = 1;
                    current.SpsLoopFilterAcrossSubpicEnabledFlag[0] = 1;
                }
                for (i = 1; i <= current.SpsNumSubpicsMinus1; i++)
                {
                    if (current.SpsSubpicSameSizeFlag == 0)
                    {
                        int winRightEdge = current.SpsPicWidthMaxInLumaSamples - current.SpsConfWinRightOffset * subWidthC;
                        int winBottomEdge = current.SpsPicHeightMaxInLumaSamples - current.SpsConfWinBottomOffset * subHeightC;
                        int winLeftEdge = current.SpsConfWinLeftOffset * subWidthC;
                        int winTopEdge = current.SpsConfWinTopOffset * subHeightC;
                        int winLeftEdgeCtus = CeilRShift(winLeftEdge, (int)ctbLog2SizeY);
                        int winRightEdgeCtus = CeilRShift(winRightEdge, (int)ctbLog2SizeY);
                        int winTopEdgeCtus = CeilRShift(winTopEdge, (int)ctbLog2SizeY);
                        int winBottomEdgeCtus = CeilRShift(winBottomEdge, (int)ctbLog2SizeY);
                        int minWidth = Max(winLeftEdgeCtus - current.SpsSubpicCtuTopLeftX[i], 0);
                        int minHeight = Max(winTopEdgeCtus - current.SpsSubpicCtuTopLeftY[i], 0);

                        if ((uint)current.SpsPicWidthMaxInLumaSamples > ctbSizeY)
                            current.SpsSubpicCtuTopLeftX[i] = (ushort)CbsU(rw, wlen, 0u, (uint)(winRightEdgeCtus - 1));
                        else
                            current.SpsSubpicCtuTopLeftX[i] = 0;

                        if ((uint)current.SpsPicHeightMaxInLumaSamples > ctbSizeY)
                            current.SpsSubpicCtuTopLeftY[i] = (ushort)CbsU(rw, hlen, 0u, (uint)(winBottomEdgeCtus - 1));
                        else
                            current.SpsSubpicCtuTopLeftY[i] = 0;

                        maxWidthMinus1 = (int)(tmpWidthVal - (uint)current.SpsSubpicCtuTopLeftX[i] - 1u);
                        maxHeightMinus1 = (int)(tmpHeightVal - (uint)current.SpsSubpicCtuTopLeftY[i] - 1u);

                        if (i < current.SpsNumSubpicsMinus1 && (uint)current.SpsPicWidthMaxInLumaSamples > ctbSizeY)
                            current.SpsSubpicWidthMinus1[i] = (ushort)CbsU(rw, wlen, (uint)minWidth, (uint)maxWidthMinus1);
                        else
                            current.SpsSubpicWidthMinus1[i] = (ushort)maxWidthMinus1;

                        if (i < current.SpsNumSubpicsMinus1 && (uint)current.SpsPicHeightMaxInLumaSamples > ctbSizeY)
                            current.SpsSubpicHeightMinus1[i] = (ushort)CbsU(rw, hlen, (uint)minHeight, (uint)maxHeightMinus1);
                        else
                            current.SpsSubpicHeightMinus1[i] = (ushort)maxHeightMinus1;
                    }
                    else
                    {
                        int numSubpicCols = (int)(tmpWidthVal / (uint)(current.SpsSubpicWidthMinus1[0] + 1));
                        if (tmpWidthVal % (uint)(current.SpsSubpicWidthMinus1[0] + 1) != 0 || tmpHeightVal % (uint)(current.SpsSubpicHeightMinus1[0] + 1) != 0 || (uint)current.SpsNumSubpicsMinus1 != (uint)numSubpicCols * tmpHeightVal / (uint)(current.SpsSubpicHeightMinus1[0] + 1) - 1u)
                            return ErrInvalidData;
                        current.SpsSubpicCtuTopLeftX[i] = (ushort)(i % numSubpicCols * (current.SpsSubpicWidthMinus1[0] + 1));
                        current.SpsSubpicCtuTopLeftY[i] = (ushort)(i / numSubpicCols * (current.SpsSubpicHeightMinus1[0] + 1));
                        current.SpsSubpicWidthMinus1[i] = current.SpsSubpicWidthMinus1[0];
                        current.SpsSubpicHeightMinus1[i] = current.SpsSubpicHeightMinus1[0];
                    }
                    if (current.SpsIndependentSubpicsFlag == 0)
                    {
                        current.SpsSubpicTreatedAsPicFlag[i] = (byte)CbsU(rw, 1, 0u, 1u);
                        current.SpsLoopFilterAcrossSubpicEnabledFlag[i] = (byte)CbsU(rw, 1, 0u, 1u);
                    }
                    else
                    {
                        current.SpsSubpicTreatedAsPicFlag[i] = 1;
                        current.SpsLoopFilterAcrossSubpicEnabledFlag[i] = 0;
                    }
                }
            }
            else
            {
                current.SpsSubpicCtuTopLeftX[0] = 0;
                current.SpsSubpicCtuTopLeftY[0] = 0;
                current.SpsSubpicWidthMinus1[0] = (ushort)maxWidthMinus1;
                current.SpsSubpicHeightMinus1[0] = (ushort)maxHeightMinus1;
            }
            current.SpsSubpicIdLenMinus1 = (byte)CbsUe(rw, 0u, 15u);
            if (1 << current.SpsSubpicIdLenMinus1 + 1 < current.SpsNumSubpicsMinus1 + 1)
                return ErrInvalidData;
            current.SpsSubpicIdMappingExplicitlySignalledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (current.SpsSubpicIdMappingExplicitlySignalledFlag != 0)
            {
                current.SpsSubpicIdMappingPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
                if (current.SpsSubpicIdMappingPresentFlag != 0)
                {
                    for (i = 0; i <= current.SpsNumSubpicsMinus1; i++)
                        current.SpsSubpicId[i] = CbsU(rw, current.SpsSubpicIdLenMinus1 + 1, 0u, (uint)((1UL << current.SpsSubpicIdLenMinus1 + 1) - 1UL));
                }
            }
        }
        else
        {
            current.SpsNumSubpicsMinus1 = 0;
            current.SpsIndependentSubpicsFlag = 1;
            current.SpsSubpicSameSizeFlag = 0;
            current.SpsSubpicIdMappingExplicitlySignalledFlag = 0;
            current.SpsSubpicCtuTopLeftX[0] = 0;
            current.SpsSubpicCtuTopLeftY[0] = 0;
            current.SpsSubpicWidthMinus1[0] = (ushort)maxWidthMinus1;
            current.SpsSubpicHeightMinus1[0] = (ushort)maxHeightMinus1;
        }

        current.SpsBitdepthMinus8 = (byte)CbsUe(rw, 0u, 8u);
        qpBdOffset = (byte)(6 * current.SpsBitdepthMinus8);

        current.SpsEntropyCodingSyncEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.SpsEntryPointOffsetsPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);

        current.SpsLog2MaxPicOrderCntLsbMinus4 = (byte)CbsU(rw, 4, 0u, 12u);
        current.SpsPocMsbCycleFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsPocMsbCycleFlag != 0)
            current.SpsPocMsbCycleLenMinus1 = (byte)CbsUe(rw, 0u, (uint)(32 - current.SpsLog2MaxPicOrderCntLsbMinus4 - 5));

        current.SpsNumExtraPhBytes = (byte)CbsU(rw, 2, 0u, 2u);
        for (i = 0; i < current.SpsNumExtraPhBytes * 8; i++)
            current.SpsExtraPhBitPresentFlag[i] = (byte)CbsU(rw, 1, 0u, 1u);

        current.SpsNumExtraShBytes = (byte)CbsU(rw, 2, 0u, 2u);
        for (i = 0; i < current.SpsNumExtraShBytes * 8; i++)
            current.SpsExtraShBitPresentFlag[i] = (byte)CbsU(rw, 1, 0u, 1u);

        if (current.SpsPtlDpbHrdParamsPresentFlag != 0)
        {
            if (current.SpsMaxSublayersMinus1 > 0)
                current.SpsSublayerDpbParamsFlag = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.SpsSublayerDpbParamsFlag = 0;
            err = H266ReadDpbParameters(ctx, rw, current.SpsDpbParams, current.SpsMaxSublayersMinus1, current.SpsSublayerDpbParamsFlag);
            if (err < 0)
                return err;
        }

        current.SpsLog2MinLumaCodingBlockSizeMinus2 = (byte)CbsUe(rw, 0u, (uint)Min(4, current.SpsLog2CtuSizeMinus5 + 3));
        minCbLog2SizeY = (uint)(current.SpsLog2MinLumaCodingBlockSizeMinus2 + 2);

        current.SpsPartitionConstraintsOverrideEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);

        current.SpsLog2DiffMinQtMinCbIntraSliceLuma = (byte)CbsUe(rw, 0u, Min(6u, ctbLog2SizeY) - minCbLog2SizeY);
        minQtLog2SizeIntraY = (uint)current.SpsLog2DiffMinQtMinCbIntraSliceLuma + minCbLog2SizeY;

        current.SpsMaxMttHierarchyDepthIntraSliceLuma = (byte)CbsUe(rw, 0u, 2u * (ctbLog2SizeY - minCbLog2SizeY));

        if (current.SpsMaxMttHierarchyDepthIntraSliceLuma != 0)
        {
            current.SpsLog2DiffMaxBtMinQtIntraSliceLuma = (byte)CbsUe(rw, 0u, ctbLog2SizeY - minQtLog2SizeIntraY);
            current.SpsLog2DiffMaxTtMinQtIntraSliceLuma = (byte)CbsUe(rw, 0u, Min(6u, ctbLog2SizeY) - minQtLog2SizeIntraY);
        }
        else
        {
            current.SpsLog2DiffMaxBtMinQtIntraSliceLuma = 0;
            current.SpsLog2DiffMaxTtMinQtIntraSliceLuma = 0;
        }

        if (current.SpsChromaFormatIdc != 0)
            current.SpsQtbttDualTreeIntraFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.SpsQtbttDualTreeIntraFlag = 0;

        if (current.SpsQtbttDualTreeIntraFlag != 0)
        {
            current.SpsLog2DiffMinQtMinCbIntraSliceChroma = (byte)CbsUe(rw, 0u, Min(6u, ctbLog2SizeY) - minCbLog2SizeY);
            current.SpsMaxMttHierarchyDepthIntraSliceChroma = (byte)CbsUe(rw, 0u, 2u * (ctbLog2SizeY - minCbLog2SizeY));
            if (current.SpsMaxMttHierarchyDepthIntraSliceChroma != 0)
            {
                uint minQtLog2SizeIntraC = (uint)current.SpsLog2DiffMinQtMinCbIntraSliceChroma + minCbLog2SizeY;
                current.SpsLog2DiffMaxBtMinQtIntraSliceChroma = (byte)CbsUe(rw, 0u, Min(6u, ctbLog2SizeY) - minQtLog2SizeIntraC);
                current.SpsLog2DiffMaxTtMinQtIntraSliceChroma = (byte)CbsUe(rw, 0u, Min(6u, ctbLog2SizeY) - minQtLog2SizeIntraC);
            }
        }
        else
        {
            current.SpsLog2DiffMinQtMinCbIntraSliceChroma = 0;
            current.SpsMaxMttHierarchyDepthIntraSliceChroma = 0;
        }
        if (current.SpsMaxMttHierarchyDepthIntraSliceChroma == 0)
        {
            current.SpsLog2DiffMaxBtMinQtIntraSliceChroma = 0;
            current.SpsLog2DiffMaxTtMinQtIntraSliceChroma = 0;
        }

        current.SpsLog2DiffMinQtMinCbInterSlice = (byte)CbsUe(rw, 0u, Min(6u, ctbLog2SizeY) - minCbLog2SizeY);
        minQtLog2SizeInterY = (uint)current.SpsLog2DiffMinQtMinCbInterSlice + minCbLog2SizeY;

        current.SpsMaxMttHierarchyDepthInterSlice = (byte)CbsUe(rw, 0u, 2u * (ctbLog2SizeY - minCbLog2SizeY));
        if (current.SpsMaxMttHierarchyDepthInterSlice != 0)
        {
            current.SpsLog2DiffMaxBtMinQtInterSlice = (byte)CbsUe(rw, 0u, ctbLog2SizeY - minQtLog2SizeInterY);
            current.SpsLog2DiffMaxTtMinQtInterSlice = (byte)CbsUe(rw, 0u, Min(6u, ctbLog2SizeY) - minQtLog2SizeInterY);
        }
        else
        {
            current.SpsLog2DiffMaxBtMinQtInterSlice = 0;
            current.SpsLog2DiffMaxTtMinQtInterSlice = 0;
        }

        if (ctbSizeY > 32u)
            current.SpsMaxLumaTransformSize64Flag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.SpsMaxLumaTransformSize64Flag = 0;

        current.SpsTransformSkipEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsTransformSkipEnabledFlag != 0)
        {
            current.SpsLog2TransformSkipMaxSizeMinus2 = (byte)CbsUe(rw, 0u, 3u);
            current.SpsBdpcmEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        }

        current.SpsMtsEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsMtsEnabledFlag != 0)
        {
            current.SpsExplicitMtsIntraEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.SpsExplicitMtsInterEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        }
        else
        {
            current.SpsExplicitMtsIntraEnabledFlag = 0;
            current.SpsExplicitMtsInterEnabledFlag = 0;
        }

        current.SpsLfnstEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);

        if (current.SpsChromaFormatIdc != 0)
        {
            byte numQpTables = 0;
            current.SpsJointCbcrEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.SpsSameQpTableForChromaFlag = (byte)CbsU(rw, 1, 0u, 1u);
            numQpTables = (byte)(current.SpsSameQpTableForChromaFlag != 0 ? 1 : current.SpsJointCbcrEnabledFlag != 0 ? 3 : 2);
            for (i = 0; i < numQpTables; i++)
            {
                current.SpsQpTableStartMinus26[i] = (sbyte)CbsSe(rw, -26 - qpBdOffset, 36);
                current.SpsNumPointsInQpTableMinus1[i] = (byte)CbsUe(rw, 0u, (uint)(36 - current.SpsQpTableStartMinus26[i]));
                for (j = 0; j <= current.SpsNumPointsInQpTableMinus1[i]; j++)
                {
                    byte max = (byte)(uint)((1UL << 8) - 1UL);
                    current.SpsDeltaQpInValMinus1[i * 111 + j] = (byte)CbsUe(rw, 0u, (uint)max);
                    current.SpsDeltaQpDiffVal[i * 111 + j] = (byte)CbsUe(rw, 0u, (uint)max);
                }
            }
        }
        else
        {
            current.SpsJointCbcrEnabledFlag = 0;
            current.SpsSameQpTableForChromaFlag = 0;
        }

        current.SpsSaoEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.SpsAlfEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsAlfEnabledFlag != 0 && current.SpsChromaFormatIdc != 0)
            current.SpsCcalfEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.SpsCcalfEnabledFlag = 0;
        current.SpsLmcsEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.SpsWeightedPredFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.SpsWeightedBipredFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.SpsLongTermRefPicsFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsVideoParameterSetId > 0)
            current.SpsInterLayerPredictionEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.SpsInterLayerPredictionEnabledFlag = 0;
        current.SpsIdrRplPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.SpsRpl1SameAsRpl0Flag = (byte)CbsU(rw, 1, 0u, 1u);

        for (i = 0; i < (current.SpsRpl1SameAsRpl0Flag != 0 ? 1 : 2); i++)
        {
            current.SpsNumRefPicLists[i] = (byte)CbsUe(rw, 0u, (uint)VVC_MAX_REF_PIC_LISTS);
            for (j = 0; j < current.SpsNumRefPicLists[i]; j++)
            {
                err = H266ReadRefPicListStruct(ctx, rw, current.SpsRefPicListStruct[i * 64 + j], (byte)i, (byte)j, current);
                if (err < 0)
                    return err;
            }
        }

        if (current.SpsRpl1SameAsRpl0Flag != 0)
        {
            current.SpsNumRefPicLists[1] = current.SpsNumRefPicLists[0];
            for (j = 0; j < current.SpsNumRefPicLists[0]; j++)
                current.SpsRefPicListStruct[64 + j].CopyFrom(current.SpsRefPicListStruct[j]);
        }

        current.SpsRefWraparoundEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);

        current.SpsTemporalMvpEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsTemporalMvpEnabledFlag != 0)
            current.SpsSbtmvpEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.SpsSbtmvpEnabledFlag = 0;

        current.SpsAmvrEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.SpsBdofEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsBdofEnabledFlag != 0)
            current.SpsBdofControlPresentInPhFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.SpsBdofControlPresentInPhFlag = 0;

        current.SpsSmvdEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.SpsDmvrEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsDmvrEnabledFlag != 0)
            current.SpsDmvrControlPresentInPhFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.SpsDmvrControlPresentInPhFlag = 0;

        current.SpsMmvdEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsMmvdEnabledFlag != 0)
            current.SpsMmvdFullpelOnlyEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.SpsMmvdFullpelOnlyEnabledFlag = 0;

        current.SpsSixMinusMaxNumMergeCand = (byte)CbsUe(rw, 0u, 5u);
        maxNumMergeCand = (uint)(6 - current.SpsSixMinusMaxNumMergeCand);

        current.SpsSbtEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);

        current.SpsAffineEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsAffineEnabledFlag != 0)
        {
            current.SpsFiveMinusMaxNumSubblockMergeCand = (byte)CbsUe(rw, 0u, (uint)(5 - current.SpsSbtmvpEnabledFlag));
            current.Sps6paramAffineEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (current.SpsAmvrEnabledFlag != 0)
                current.SpsAffineAmvrEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.SpsAffineAmvrEnabledFlag = 0;
            current.SpsAffineProfEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (current.SpsAffineProfEnabledFlag != 0)
                current.SpsProfControlPresentInPhFlag = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.SpsProfControlPresentInPhFlag = 0;
        }
        else
        {
            current.Sps6paramAffineEnabledFlag = 0;
            current.SpsAffineAmvrEnabledFlag = 0;
            current.SpsAffineProfEnabledFlag = 0;
            current.SpsProfControlPresentInPhFlag = 0;
        }

        current.SpsBcwEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.SpsCiipEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);

        if (maxNumMergeCand >= 2u)
        {
            current.SpsGpmEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (current.SpsGpmEnabledFlag != 0 && maxNumMergeCand >= 3u)
                current.SpsMaxNumMergeCandMinusMaxNumGpmCand = (byte)CbsUe(rw, 0u, maxNumMergeCand - 2u);
        }
        else
            current.SpsGpmEnabledFlag = 0;

        current.SpsLog2ParallelMergeLevelMinus2 = (byte)CbsUe(rw, 0u, ctbLog2SizeY - 2u);

        current.SpsIspEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.SpsMrlEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.SpsMipEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);

        if (current.SpsChromaFormatIdc != 0)
            current.SpsCclmEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.SpsCclmEnabledFlag = 0;
        if (current.SpsChromaFormatIdc == 1)
        {
            current.SpsChromaHorizontalCollocatedFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.SpsChromaVerticalCollocatedFlag = (byte)CbsU(rw, 1, 0u, 1u);
        }
        else
        {
            current.SpsChromaHorizontalCollocatedFlag = 1;
            current.SpsChromaVerticalCollocatedFlag = 1;
        }

        current.SpsPaletteEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsChromaFormatIdc == 3 && current.SpsMaxLumaTransformSize64Flag == 0)
            current.SpsActEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.SpsActEnabledFlag = 0;
        if (current.SpsTransformSkipEnabledFlag != 0 || current.SpsPaletteEnabledFlag != 0)
            current.SpsMinQpPrimeTs = (byte)CbsUe(rw, 0u, 8u);

        current.SpsIbcEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsIbcEnabledFlag != 0)
            current.SpsSixMinusMaxNumIbcMergeCand = (byte)CbsUe(rw, 0u, 5u);

        current.SpsLadfEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsLadfEnabledFlag != 0)
        {
            current.SpsNumLadfIntervalsMinus2 = (byte)CbsU(rw, 2, 0u, (uint)((1UL << 2) - 1UL));
            current.SpsLadfLowestIntervalQpOffset = (sbyte)CbsSe(rw, -63, 63);
            for (i = 0; i < current.SpsNumLadfIntervalsMinus2 + 1; i++)
            {
                current.SpsLadfQpOffset[i] = (sbyte)CbsSe(rw, -63, 63);
                current.SpsLadfDeltaThresholdMinus1[i] = (ushort)CbsUe(rw, 0u, (uint)((2 << 8 + current.SpsBitdepthMinus8) - 3));
            }
        }

        current.SpsExplicitScalingListEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsLfnstEnabledFlag != 0 && current.SpsExplicitScalingListEnabledFlag != 0)
            current.SpsScalingMatrixForLfnstDisabledFlag = (byte)CbsU(rw, 1, 0u, 1u);

        if (current.SpsActEnabledFlag != 0 && current.SpsExplicitScalingListEnabledFlag != 0)
            current.SpsScalingMatrixForAlternativeColourSpaceDisabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.SpsScalingMatrixForAlternativeColourSpaceDisabledFlag = 0;
        if (current.SpsScalingMatrixForAlternativeColourSpaceDisabledFlag != 0)
            current.SpsScalingMatrixDesignatedColourSpaceFlag = (byte)CbsU(rw, 1, 0u, 1u);

        current.SpsDepQuantEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.SpsSignDataHidingEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);

        current.SpsVirtualBoundariesEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsVirtualBoundariesEnabledFlag != 0)
        {
            current.SpsVirtualBoundariesPresentFlag = (byte)CbsU(rw, 1, 0u, (uint)(current.SpsResChangeInClvsAllowedFlag == 0 ? 1 : 0));
            if (current.SpsVirtualBoundariesPresentFlag != 0)
            {
                current.SpsNumVerVirtualBoundaries = (byte)CbsUe(rw, 0u, (uint)(current.SpsPicWidthMaxInLumaSamples <= 8 ? 0 : VVC_MAX_VBS));
                for (i = 0; i < current.SpsNumVerVirtualBoundaries; i++)
                    current.SpsVirtualBoundaryPosXMinus1[i] = (ushort)CbsUe(rw, 0u, (uint)((current.SpsPicWidthMaxInLumaSamples + 7) / 8 - 2));
                current.SpsNumHorVirtualBoundaries = (byte)CbsUe(rw, 0u, (uint)(current.SpsPicHeightMaxInLumaSamples <= 8 ? 0 : VVC_MAX_VBS));
                for (i = 0; i < current.SpsNumHorVirtualBoundaries; i++)
                    current.SpsVirtualBoundaryPosYMinus1[i] = (ushort)CbsUe(rw, 0u, (uint)((current.SpsPicHeightMaxInLumaSamples + 7) / 8 - 2));
            }
        }
        else
        {
            current.SpsVirtualBoundariesPresentFlag = 0;
            current.SpsNumVerVirtualBoundaries = 0;
            current.SpsNumHorVirtualBoundaries = 0;
        }

        if (current.SpsPtlDpbHrdParamsPresentFlag != 0)
        {
            current.SpsTimingHrdParamsPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (current.SpsTimingHrdParamsPresentFlag != 0)
            {
                byte firstSublayer = 0;
                err = H266ReadGeneralTimingHrdParameters(ctx, rw, current.SpsGeneralTimingHrdParameters);
                if (err < 0)
                    return err;
                if (current.SpsMaxSublayersMinus1 > 0)
                    current.SpsSublayerCpbParamsPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
                else
                    current.SpsSublayerCpbParamsPresentFlag = 0;
                firstSublayer = (byte)(current.SpsSublayerCpbParamsPresentFlag != 0 ? 0 : current.SpsMaxSublayersMinus1);
                err = H266ReadOlsTimingHrdParameters(ctx, rw, current.SpsOlsTimingHrdParameters, firstSublayer, current.SpsMaxSublayersMinus1, current.SpsGeneralTimingHrdParameters);
                if (err < 0)
                    return err;
            }
        }

        current.SpsFieldSeqFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.SpsVuiParametersPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsVuiParametersPresentFlag != 0)
        {
            current.SpsVuiPayloadSizeMinus1 = (ushort)CbsUe(rw, 0u, 1023u);
            while (GetBitsCount(rw) % 8 != 0)
                CbsU(rw, 1, 0u, 0u);
            err = H266ReadVuiPayload(ctx, rw, current.Vui, (ushort)(current.SpsVuiPayloadSizeMinus1 + 1), current.SpsChromaFormatIdc);
            if (err < 0)
                return err;
        }
        else
        {
            err = H266ReadVuiParametersDefault(ctx, rw, current.Vui);
            if (err < 0)
                return err;
        }

        current.SpsExtensionFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.SpsExtensionFlag != 0)
        {
            current.SpsRangeExtensionFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.SpsExtension7bits = (byte)CbsU(rw, 7, 0u, (uint)((1UL << 7) - 1UL));

            if (current.SpsRangeExtensionFlag != 0)
            {
                if (current.SpsBitdepthMinus8 <= 10 - 8)
                    return ErrInvalidData;
                err = H266ReadSpsRangeExtension(ctx, rw, current);
                if (err < 0)
                    return err;
            }
            else
            {
                current.SpsExtendedPrecisionFlag = 0;
                current.SpsTsResidualCodingRicePresentInShFlag = 0;
                current.SpsRrcRiceExtensionFlag = 0;
                current.SpsPersistentRiceAdaptationEnabledFlag = 0;
                current.SpsReverseLastSigCoeffEnabledFlag = 0;
            }
        }
        else
        {
            current.SpsRangeExtensionFlag = 0;
            current.SpsExtension7bits = 0;
            current.SpsExtendedPrecisionFlag = 0;
            current.SpsTsResidualCodingRicePresentInShFlag = 0;
            current.SpsRrcRiceExtensionFlag = 0;
            current.SpsPersistentRiceAdaptationEnabledFlag = 0;
            current.SpsReverseLastSigCoeffEnabledFlag = 0;
        }

        if (current.SpsExtension7bits != 0)
            SkipExtension(rw);

        err = H266ReadRbspTrailingBits(ctx, rw);
        if (err < 0)
            return err;

        return 0;
    }

    internal static int H266ReadPps(VvcCbs ctx, BitCtx rw, H266RawPPS current)
    {
        int err = 0;
        VvcCbs h266 = ctx;
        H266RawSPS sps = null!;
        int i = 0;
        uint minCbSizeY = 0, divisor = 0, ctbSizeY = 0, picWidthInCtbsY = 0, picHeightInCtbsY = 0;
        byte subWidthC = 0, subHeightC = 0, qpBdOffset = 0;

        err = H266ReadNalUnitHeader(ctx, rw, current.NalUnitHeader, VVC_PPS_NUT);

        if (err < 0)
            return err;

        current.PpsPicParameterSetId = (byte)CbsU(rw, 6, 0u, (uint)((1UL << 6) - 1UL));
        current.PpsSeqParameterSetId = (byte)CbsU(rw, 4, 0u, (uint)((1UL << 4) - 1UL));
        sps = h266.Sps[current.PpsSeqParameterSetId];
        if (sps == null)
            return ErrInvalidData;

        current.PpsMixedNaluTypesInPicFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.PpsPicWidthInLumaSamples = (ushort)CbsUe(rw, 1u, (uint)sps.SpsPicWidthMaxInLumaSamples);
        current.PpsPicHeightInLumaSamples = (ushort)CbsUe(rw, 1u, (uint)sps.SpsPicHeightMaxInLumaSamples);

        minCbSizeY = (uint)(1 << sps.SpsLog2MinLumaCodingBlockSizeMinus2 + 2);
        divisor = Max(minCbSizeY, 8u);
        if ((uint)current.PpsPicWidthInLumaSamples % divisor != 0 || (uint)current.PpsPicHeightInLumaSamples % divisor != 0)
            return ErrInvalidData;
        if (sps.SpsResChangeInClvsAllowedFlag == 0 && (current.PpsPicWidthInLumaSamples != sps.SpsPicWidthMaxInLumaSamples || current.PpsPicHeightInLumaSamples != sps.SpsPicHeightMaxInLumaSamples))
            return ErrInvalidData;

        ctbSizeY = (uint)(1 << sps.SpsLog2CtuSizeMinus5 + 5);
        if (sps.SpsRefWraparoundEnabledFlag != 0)
        {
            if (ctbSizeY / minCbSizeY + 1u > (uint)current.PpsPicWidthInLumaSamples / minCbSizeY - 1u)
                return ErrInvalidData;
        }

        current.PpsConformanceWindowFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.PpsPicWidthInLumaSamples == sps.SpsPicWidthMaxInLumaSamples && current.PpsPicHeightInLumaSamples == sps.SpsPicHeightMaxInLumaSamples && current.PpsConformanceWindowFlag != 0)
            return ErrInvalidData;

        subWidthC = H266ReadPpsH266SubWidthC[sps.SpsChromaFormatIdc];
        subHeightC = H266ReadPpsH266SubHeightC[sps.SpsChromaFormatIdc];
        if (current.PpsConformanceWindowFlag != 0)
        {
            current.PpsConfWinLeftOffset = (ushort)CbsUe(rw, 0u, (uint)current.PpsPicWidthInLumaSamples);
            current.PpsConfWinRightOffset = (ushort)CbsUe(rw, 0u, (uint)current.PpsPicWidthInLumaSamples);
            current.PpsConfWinTopOffset = (ushort)CbsUe(rw, 0u, (uint)current.PpsPicHeightInLumaSamples);
            current.PpsConfWinBottomOffset = (ushort)CbsUe(rw, 0u, (uint)current.PpsPicHeightInLumaSamples);
            if (subWidthC * (current.PpsConfWinLeftOffset + current.PpsConfWinRightOffset) >= current.PpsPicWidthInLumaSamples || subHeightC * (current.PpsConfWinTopOffset + current.PpsConfWinBottomOffset) >= current.PpsPicHeightInLumaSamples)
                return ErrInvalidData;
        }
        else
        {
            if (current.PpsPicWidthInLumaSamples == sps.SpsPicWidthMaxInLumaSamples && current.PpsPicHeightInLumaSamples == sps.SpsPicHeightMaxInLumaSamples)
            {
                current.PpsConfWinLeftOffset = sps.SpsConfWinLeftOffset;
                current.PpsConfWinRightOffset = sps.SpsConfWinRightOffset;
                current.PpsConfWinTopOffset = sps.SpsConfWinTopOffset;
                current.PpsConfWinBottomOffset = sps.SpsConfWinBottomOffset;
            }
            else
            {
                current.PpsConfWinLeftOffset = 0;
                current.PpsConfWinRightOffset = 0;
                current.PpsConfWinTopOffset = 0;
                current.PpsConfWinBottomOffset = 0;
            }
        }

        current.PpsScalingWindowExplicitSignallingFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (sps.SpsRefPicResamplingEnabledFlag == 0 && current.PpsScalingWindowExplicitSignallingFlag != 0)
            return ErrInvalidData;
        if (current.PpsScalingWindowExplicitSignallingFlag != 0)
        {
            current.PpsScalingWinLeftOffset = CbsSe(rw, -current.PpsPicWidthInLumaSamples * 15 / subWidthC, current.PpsPicWidthInLumaSamples / subWidthC);
            current.PpsScalingWinRightOffset = CbsSe(rw, -current.PpsPicWidthInLumaSamples * 15 / subWidthC, current.PpsPicWidthInLumaSamples / subWidthC);
            current.PpsScalingWinTopOffset = CbsSe(rw, -current.PpsPicHeightInLumaSamples * 15 / subHeightC, current.PpsPicHeightInLumaSamples / subHeightC);
            current.PpsScalingWinBottomOffset = CbsSe(rw, -current.PpsPicHeightInLumaSamples * 15 / subHeightC, current.PpsPicHeightInLumaSamples / subHeightC);
            if (subWidthC * (current.PpsScalingWinLeftOffset + current.PpsScalingWinRightOffset) >= current.PpsPicWidthInLumaSamples || subHeightC * (current.PpsScalingWinTopOffset + current.PpsScalingWinBottomOffset) >= current.PpsPicHeightInLumaSamples)
                return ErrInvalidData;
        }
        else
        {
            current.PpsScalingWinLeftOffset = current.PpsConfWinLeftOffset;
            current.PpsScalingWinRightOffset = current.PpsConfWinRightOffset;
            current.PpsScalingWinTopOffset = current.PpsConfWinTopOffset;
            current.PpsScalingWinBottomOffset = current.PpsConfWinBottomOffset;
        }

        current.PpsOutputFlagPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.PpsNoPicPartitionFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.PpsSubpicIdMappingPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);

        if (current.PpsSubpicIdMappingPresentFlag != 0)
        {
            if (current.PpsNoPicPartitionFlag == 0)
                current.PpsNumSubpicsMinus1 = (ushort)CbsUe(rw, (uint)sps.SpsNumSubpicsMinus1, (uint)sps.SpsNumSubpicsMinus1);
            else
                current.PpsNumSubpicsMinus1 = 0;
            current.PpsSubpicIdLenMinus1 = (byte)CbsUe(rw, (uint)sps.SpsSubpicIdLenMinus1, (uint)sps.SpsSubpicIdLenMinus1);
            for (i = 0; i <= current.PpsNumSubpicsMinus1; i++)
                current.PpsSubpicId[i] = (ushort)CbsU(rw, sps.SpsSubpicIdLenMinus1 + 1, 0u, (uint)((1UL << sps.SpsSubpicIdLenMinus1 + 1) - 1UL));
        }

        for (i = 0; i <= sps.SpsNumSubpicsMinus1; i++)
        {
            if (sps.SpsSubpicIdMappingExplicitlySignalledFlag != 0)
                current.SubPicIdVal[i] = (ushort)(current.PpsSubpicIdMappingPresentFlag != 0 ? (uint)current.PpsSubpicId[i] : sps.SpsSubpicId[i]);
            else
                current.SubPicIdVal[i] = (ushort)i;
        }

        picWidthInCtbsY = (uint)CeilRShift(current.PpsPicWidthInLumaSamples, sps.SpsLog2CtuSizeMinus5 + 5);
        picHeightInCtbsY = (uint)CeilRShift(current.PpsPicHeightInLumaSamples, sps.SpsLog2CtuSizeMinus5 + 5);
        if (current.PpsNoPicPartitionFlag == 0)
        {
            uint expTileWidth = 0u, expTileHeight = 0u;
            uint unifiedSize = 0, remainingSize = 0;

            current.PpsLog2CtuSizeMinus5 = (byte)CbsU(rw, 2, (uint)sps.SpsLog2CtuSizeMinus5, (uint)sps.SpsLog2CtuSizeMinus5);
            current.PpsNumExpTileColumnsMinus1 = (byte)CbsUe(rw, 0u, Min(picWidthInCtbsY - 1u, (uint)(VVC_MAX_TILE_COLUMNS - 1)));
            current.PpsNumExpTileRowsMinus1 = (byte)CbsUe(rw, 0u, Min(picHeightInCtbsY - 1u, (uint)(VVC_MAX_TILE_ROWS - 1)));

            for (i = 0; i <= current.PpsNumExpTileColumnsMinus1; i++)
            {
                current.PpsTileColumnWidthMinus1[i] = (ushort)CbsUe(rw, 0u, picWidthInCtbsY - expTileWidth - 1u);
                expTileWidth += (uint)(current.PpsTileColumnWidthMinus1[i] + 1);
            }
            for (i = 0; i <= current.PpsNumExpTileRowsMinus1; i++)
            {
                current.PpsTileRowHeightMinus1[i] = (ushort)CbsUe(rw, 0u, picHeightInCtbsY - expTileHeight - 1u);
                expTileHeight += (uint)(current.PpsTileRowHeightMinus1[i] + 1);
            }

            remainingSize = picWidthInCtbsY;
            for (i = 0; i <= current.PpsNumExpTileColumnsMinus1; i++)
            {
                if ((uint)current.PpsTileColumnWidthMinus1[i] >= remainingSize)
                    return ErrInvalidData;
                current.ColWidthVal[i] = (ushort)(current.PpsTileColumnWidthMinus1[i] + 1);
                remainingSize -= (uint)(current.PpsTileColumnWidthMinus1[i] + 1);
            }
            unifiedSize = (uint)(current.PpsTileColumnWidthMinus1[i - 1] + 1);
            while (remainingSize > 0u)
            {
                if (i == VVC_MAX_TILE_COLUMNS)
                    return ErrInvalidData;
                unifiedSize = Min(remainingSize, unifiedSize);
                current.ColWidthVal[i] = (ushort)unifiedSize;
                remainingSize -= unifiedSize;
                i++;
            }
            current.NumTileColumns = (ushort)i;

            remainingSize = picHeightInCtbsY;
            for (i = 0; i <= current.PpsNumExpTileRowsMinus1; i++)
            {
                if ((uint)current.PpsTileRowHeightMinus1[i] >= remainingSize)
                    return ErrInvalidData;
                current.RowHeightVal[i] = (ushort)(current.PpsTileRowHeightMinus1[i] + 1);
                remainingSize -= (uint)(current.PpsTileRowHeightMinus1[i] + 1);
            }
            unifiedSize = (uint)(current.PpsTileRowHeightMinus1[i - 1] + 1);

            while (remainingSize > 0u)
            {
                if (i == VVC_MAX_TILE_ROWS)
                    return ErrInvalidData;
                unifiedSize = Min(remainingSize, unifiedSize);
                current.RowHeightVal[i] = (ushort)unifiedSize;
                remainingSize -= unifiedSize;
                i++;
            }
            current.NumTileRows = (ushort)i;

            current.NumTilesInPic = (ushort)(current.NumTileColumns * current.NumTileRows);
            if (current.NumTilesInPic > VVC_MAX_TILES_PER_AU)
                return ErrInvalidData;

            if (current.NumTilesInPic > 1)
            {
                current.PpsLoopFilterAcrossTilesEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
                current.PpsRectSliceFlag = (byte)CbsU(rw, 1, 0u, 1u);
            }
            else
            {
                current.PpsLoopFilterAcrossTilesEnabledFlag = 0;
                current.PpsRectSliceFlag = 1;
            }
            if (current.PpsRectSliceFlag != 0)
                current.PpsSingleSlicePerSubpicFlag = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.PpsSingleSlicePerSubpicFlag = 1;
            if (current.PpsRectSliceFlag != 0 && current.PpsSingleSlicePerSubpicFlag == 0)
            {
                int j = 0, numSlices = 0;
                ushort tileIdx = 0, tileX = 0, tileY = 0, ctuX = 0, ctuY = 0;
                Span<ushort> sliceTopLeftCtuX = stackalloc ushort[1000];
                Span<ushort> sliceTopLeftCtuY = stackalloc ushort[1000];
                current.PpsNumSlicesInPicMinus1 = (ushort)CbsUe(rw, 0u, (uint)(VVC_MAX_SLICES - 1));
                if (current.PpsNumSlicesInPicMinus1 > 1)
                    current.PpsTileIdxDeltaPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
                else
                    current.PpsTileIdxDeltaPresentFlag = 0;
                for (i = 0; i < current.PpsNumSlicesInPicMinus1; i++)
                {
                    current.SliceTopLeftTileIdx[i] = tileIdx;
                    tileX = (ushort)(tileIdx % current.NumTileColumns);
                    tileY = (ushort)(tileIdx / current.NumTileColumns);
                    if (tileY >= current.NumTileRows)
                        return ErrInvalidData;
                    if (tileX != current.NumTileColumns - 1)
                        current.PpsSliceWidthInTilesMinus1[i] = (ushort)CbsUe(rw, 0u, (uint)(current.NumTileColumns - 1 - tileX));
                    else
                        current.PpsSliceWidthInTilesMinus1[i] = 0;
                    if (tileY != current.NumTileRows - 1 && (current.PpsTileIdxDeltaPresentFlag != 0 || tileX == 0))
                        current.PpsSliceHeightInTilesMinus1[i] = (ushort)CbsUe(rw, 0u, (uint)(current.NumTileRows - 1 - tileY));
                    else
                    {
                        if (tileY == current.NumTileRows - 1)
                            current.PpsSliceHeightInTilesMinus1[i] = 0;
                        else
                            current.PpsSliceHeightInTilesMinus1[i] = current.PpsSliceHeightInTilesMinus1[i - 1];
                    }

                    ctuX = ctuY = 0;
                    for (j = 0; j < tileX; j++)
                        ctuX += (ushort)current.ColWidthVal[j];
                    for (j = 0; j < tileY; j++)
                        ctuY += (ushort)current.RowHeightVal[j];
                    if (current.PpsSliceWidthInTilesMinus1[i] == 0 && current.PpsSliceHeightInTilesMinus1[i] == 0 && current.RowHeightVal[tileY] > 1)
                    {
                        int uniformSliceHeight = 0, remainingHeightInCtbsY = 0;
                        remainingHeightInCtbsY = current.RowHeightVal[tileY];
                        current.PpsNumExpSlicesInTile[i] = (ushort)CbsUe(rw, 0u, (uint)(current.RowHeightVal[tileY] - 1));
                        if (current.PpsNumExpSlicesInTile[i] == 0)
                        {
                            current.NumSlicesInTile[i] = 1;
                            current.SliceHeightInCtus[i] = current.RowHeightVal[tileY];
                            sliceTopLeftCtuX[i] = ctuX;
                            sliceTopLeftCtuY[i] = ctuY;
                        }
                        else
                        {
                            ushort sliceHeightInCtus = 0;
                            int numUniformSlices = 0;

                            if (i + current.PpsNumExpSlicesInTile[i] > current.PpsNumSlicesInPicMinus1 + 1)
                                return ErrInvalidData;

                            for (j = 0; j < current.PpsNumExpSlicesInTile[i]; j++)
                            {
                                current.PpsExpSliceHeightInCtusMinus1[i + j] = (ushort)CbsUe(rw, 0u, (uint)(remainingHeightInCtbsY - (current.PpsNumExpSlicesInTile[i] - j)));
                                sliceHeightInCtus = (ushort)(current.PpsExpSliceHeightInCtusMinus1[i + j] + 1);

                                current.SliceHeightInCtus[i + j] = sliceHeightInCtus;
                                sliceTopLeftCtuX[i + j] = ctuX;
                                sliceTopLeftCtuY[i + j] = ctuY;
                                ctuY += (ushort)sliceHeightInCtus;

                                remainingHeightInCtbsY -= sliceHeightInCtus;
                            }
                            uniformSliceHeight = 1 + (j == 0 ? current.RowHeightVal[tileY] - 1 : current.PpsExpSliceHeightInCtusMinus1[i + j - 1]);

                            numUniformSlices = (remainingHeightInCtbsY + uniformSliceHeight - 1) / uniformSliceHeight;
                            if (i + current.PpsNumExpSlicesInTile[i] + numUniformSlices > current.PpsNumSlicesInPicMinus1 + 1)
                                return ErrInvalidData;

                            while (remainingHeightInCtbsY > uniformSliceHeight)
                            {
                                current.SliceHeightInCtus[i + j] = (ushort)uniformSliceHeight;
                                sliceTopLeftCtuX[i + j] = ctuX;
                                sliceTopLeftCtuY[i + j] = ctuY;
                                ctuY += (ushort)uniformSliceHeight;

                                remainingHeightInCtbsY -= uniformSliceHeight;
                                j++;
                            }
                            if (remainingHeightInCtbsY > 0)
                            {
                                current.SliceHeightInCtus[i + j] = (ushort)remainingHeightInCtbsY;
                                sliceTopLeftCtuX[i + j] = ctuX;
                                sliceTopLeftCtuY[i + j] = ctuY;
                                j++;
                            }
                            current.NumSlicesInTile[i] = (ushort)j;
                        }
                        for (int k = 0; k < current.NumSlicesInTile[i]; k++)
                            current.SliceTopLeftTileIdx[i + k] = tileIdx;
                        i += current.NumSlicesInTile[i] - 1;
                    }
                    else
                    {
                        ushort height = 0;
                        current.PpsNumExpSlicesInTile[i] = 0;
                        if (current.PpsSliceWidthInTilesMinus1[i] == 0 && current.PpsSliceHeightInTilesMinus1[i] == 0)
                            current.NumSlicesInTile[i] = 1;

                        for (j = 0; j <= current.PpsSliceHeightInTilesMinus1[i]; j++)
                            height += (ushort)current.RowHeightVal[tileY + j];
                        current.SliceHeightInCtus[i] = height;

                        sliceTopLeftCtuX[i] = ctuX;
                        sliceTopLeftCtuY[i] = ctuY;
                    }
                    if (i < current.PpsNumSlicesInPicMinus1)
                    {
                        if (current.PpsTileIdxDeltaPresentFlag != 0)
                        {
                            // Two conditions must be met:
                            // 1. −NumTilesInPic + 1 <= pps_tile_idx_delta_val[i] <= NumTilesInPic − 1
                            // 2. 0 <= tile_idx + pps_tile_idx_delta_val[i] <= NumTilesInPic − 1
                            // Combining these conditions yields: -tile_idx <= pps_tile_idx_delta_val[i] <= NumTilesInPic - 1 - tile_idx
                            current.PpsTileIdxDeltaVal[i] = (short)CbsSe(rw, -tileIdx, current.NumTilesInPic - 1 - tileIdx);
                            tileIdx += (ushort)current.PpsTileIdxDeltaVal[i];
                        }
                        else
                        {
                            current.PpsTileIdxDeltaVal[i] = 0;
                            tileIdx += (ushort)(current.PpsSliceWidthInTilesMinus1[i] + 1);
                            if (tileIdx % current.NumTileColumns == 0)
                                tileIdx += (ushort)(current.PpsSliceHeightInTilesMinus1[i] * current.NumTileColumns);
                        }
                    }
                }
                if (i == current.PpsNumSlicesInPicMinus1)
                {
                    ushort height = 0;

                    current.SliceTopLeftTileIdx[i] = tileIdx;
                    current.NumSlicesInTile[i] = 1;
                    tileX = (ushort)(tileIdx % current.NumTileColumns);
                    tileY = (ushort)(tileIdx / current.NumTileColumns);
                    if (tileY >= current.NumTileRows)
                        return ErrInvalidData;

                    ctuX = 0;
                    ctuY = 0;
                    for (j = 0; j < tileX; j++)
                        ctuX += (ushort)current.ColWidthVal[j];
                    for (j = 0; j < tileY; j++)
                        ctuY += (ushort)current.RowHeightVal[j];
                    sliceTopLeftCtuX[i] = ctuX;
                    sliceTopLeftCtuY[i] = ctuY;

                    current.PpsSliceWidthInTilesMinus1[i] = (ushort)(current.NumTileColumns - tileX - 1);
                    current.PpsSliceHeightInTilesMinus1[i] = (ushort)(current.NumTileRows - tileY - 1);

                    for (j = 0; j <= current.PpsSliceHeightInTilesMinus1[i]; j++)
                        height += (ushort)current.RowHeightVal[tileY + j];
                    current.SliceHeightInCtus[i] = height;

                    current.PpsNumExpSlicesInTile[i] = 0;
                }
                // now, we got all slice information, let's resolve NumSlicesInSubpic
                for (i = 0; i <= sps.SpsNumSubpicsMinus1; i++)
                {
                    current.NumSlicesInSubpic[i] = 0;
                    for (j = 0; j <= current.PpsNumSlicesInPicMinus1; j++)
                    {
                        ushort posX = 0, posY = 0;
                        posX = sliceTopLeftCtuX[j];
                        posY = sliceTopLeftCtuY[j];
                        if (posX >= sps.SpsSubpicCtuTopLeftX[i] && posX < sps.SpsSubpicCtuTopLeftX[i] + sps.SpsSubpicWidthMinus1[i] + 1 && posY >= sps.SpsSubpicCtuTopLeftY[i] && posY < sps.SpsSubpicCtuTopLeftY[i] + sps.SpsSubpicHeightMinus1[i] + 1)
                            current.NumSlicesInSubpic[i]++;
                    }
                    if (current.NumSlicesInSubpic[i] == 0)
                        return ErrInvalidData;
                    numSlices += current.NumSlicesInSubpic[i];
                }
                if (current.PpsNumSlicesInPicMinus1 + 1 != numSlices)
                    return ErrInvalidData;
            }
            else
            {
                if (current.PpsNoPicPartitionFlag != 0)
                    current.PpsNumSlicesInPicMinus1 = 0;
                else if (current.PpsSingleSlicePerSubpicFlag != 0)
                {
                    for (i = 0; i <= sps.SpsNumSubpicsMinus1; i++)
                        current.NumSlicesInSubpic[i] = 1;
                    current.PpsNumSlicesInPicMinus1 = sps.SpsNumSubpicsMinus1;
                }
            }
            // else?
            if (current.PpsRectSliceFlag == 0 || current.PpsSingleSlicePerSubpicFlag != 0 || current.PpsNumSlicesInPicMinus1 > 0)
                current.PpsLoopFilterAcrossSlicesEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.PpsLoopFilterAcrossSlicesEnabledFlag = 0;
        }
        else
        {
            current.PpsNumExpTileColumnsMinus1 = 0;
            current.PpsTileColumnWidthMinus1[0] = (ushort)(picWidthInCtbsY - 1u);
            current.PpsNumExpTileRowsMinus1 = 0;
            current.PpsTileRowHeightMinus1[0] = (ushort)(picHeightInCtbsY - 1u);
            current.ColWidthVal[0] = (ushort)picWidthInCtbsY;
            current.RowHeightVal[0] = (ushort)picHeightInCtbsY;
            current.NumTileColumns = 1;
            current.NumTileRows = 1;
            current.NumTilesInPic = 1;
        }

        current.PpsCabacInitPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        for (i = 0; i < 2; i++)
            current.PpsNumRefIdxDefaultActiveMinus1[i] = (byte)CbsUe(rw, 0u, 14u);
        current.PpsRpl1IdxPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.PpsWeightedPredFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.PpsWeightedBipredFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.PpsRefWraparoundEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.PpsRefWraparoundEnabledFlag != 0)
            current.PpsPicWidthMinusWraparoundOffset = (ushort)CbsUe(rw, 0u, (uint)current.PpsPicWidthInLumaSamples / minCbSizeY - ctbSizeY / minCbSizeY - 2u);

        qpBdOffset = (byte)(6 * sps.SpsBitdepthMinus8);
        current.PpsInitQpMinus26 = (sbyte)CbsSe(rw, -(26 + qpBdOffset), 37);
        current.PpsCuQpDeltaEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.PpsChromaToolOffsetsPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.PpsChromaToolOffsetsPresentFlag != 0)
        {
            current.PpsCbQpOffset = (sbyte)CbsSe(rw, -12, 12);
            current.PpsCrQpOffset = (sbyte)CbsSe(rw, -12, 12);
            current.PpsJointCbcrQpOffsetPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (current.PpsJointCbcrQpOffsetPresentFlag != 0)
                current.PpsJointCbcrQpOffsetValue = (sbyte)CbsSe(rw, -12, 12);
            else
                current.PpsJointCbcrQpOffsetValue = 0;
            current.PpsSliceChromaQpOffsetsPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.PpsCuChromaQpOffsetListEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (current.PpsCuChromaQpOffsetListEnabledFlag != 0)
            {
                current.PpsChromaQpOffsetListLenMinus1 = (byte)CbsUe(rw, 0u, 5u);
                for (i = 0; i <= current.PpsChromaQpOffsetListLenMinus1; i++)
                {
                    current.PpsCbQpOffsetList[i] = (sbyte)CbsSe(rw, -12, 12);
                    current.PpsCrQpOffsetList[i] = (sbyte)CbsSe(rw, -12, 12);
                    if (current.PpsJointCbcrQpOffsetPresentFlag != 0)
                        current.PpsJointCbcrQpOffsetList[i] = (sbyte)CbsSe(rw, -12, 12);
                    else
                        current.PpsJointCbcrQpOffsetList[i] = 0;
                }
            }
        }
        else
        {
            current.PpsCbQpOffset = 0;
            current.PpsCrQpOffset = 0;
            current.PpsJointCbcrQpOffsetPresentFlag = 0;
            current.PpsJointCbcrQpOffsetValue = 0;
            current.PpsSliceChromaQpOffsetsPresentFlag = 0;
            current.PpsCuChromaQpOffsetListEnabledFlag = 0;
        }
        current.PpsDeblockingFilterControlPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.PpsDeblockingFilterControlPresentFlag != 0)
        {
            current.PpsDeblockingFilterOverrideEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.PpsDeblockingFilterDisabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (current.PpsNoPicPartitionFlag == 0 && current.PpsDeblockingFilterOverrideEnabledFlag != 0)
                current.PpsDbfInfoInPhFlag = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.PpsDbfInfoInPhFlag = 0;
            if (current.PpsDeblockingFilterDisabledFlag == 0)
            {
                current.PpsLumaBetaOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                current.PpsLumaTcOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                if (current.PpsChromaToolOffsetsPresentFlag != 0)
                {
                    current.PpsCbBetaOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                    current.PpsCbTcOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                    current.PpsCrBetaOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                    current.PpsCrTcOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                }
                else
                {
                    current.PpsCbBetaOffsetDiv2 = current.PpsLumaBetaOffsetDiv2;
                    current.PpsCbTcOffsetDiv2 = current.PpsLumaTcOffsetDiv2;
                    current.PpsCrBetaOffsetDiv2 = current.PpsLumaBetaOffsetDiv2;
                    current.PpsCrTcOffsetDiv2 = current.PpsLumaTcOffsetDiv2;
                }
            }
            else
            {
                current.PpsLumaBetaOffsetDiv2 = 0;
                current.PpsLumaTcOffsetDiv2 = 0;
                current.PpsCbBetaOffsetDiv2 = 0;
                current.PpsCbTcOffsetDiv2 = 0;
                current.PpsCrBetaOffsetDiv2 = 0;
                current.PpsCrTcOffsetDiv2 = 0;
            }
        }
        else
        {
            current.PpsDeblockingFilterOverrideEnabledFlag = 0;
            current.PpsDeblockingFilterDisabledFlag = 0;
            current.PpsDbfInfoInPhFlag = 0;
            current.PpsLumaBetaOffsetDiv2 = 0;
            current.PpsLumaTcOffsetDiv2 = 0;
            current.PpsCbBetaOffsetDiv2 = 0;
            current.PpsCbTcOffsetDiv2 = 0;
            current.PpsCrBetaOffsetDiv2 = 0;
            current.PpsCrTcOffsetDiv2 = 0;
        }

        if (current.PpsNoPicPartitionFlag == 0)
        {
            current.PpsRplInfoInPhFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.PpsSaoInfoInPhFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.PpsAlfInfoInPhFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if ((current.PpsWeightedPredFlag != 0 || current.PpsWeightedBipredFlag != 0) && current.PpsRplInfoInPhFlag != 0)
                current.PpsWpInfoInPhFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.PpsQpDeltaInfoInPhFlag = (byte)CbsU(rw, 1, 0u, 1u);
        }
        current.PpsPictureHeaderExtensionPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.PpsSliceHeaderExtensionPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);

        current.PpsExtensionFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.PpsExtensionFlag != 0)
            SkipExtension(rw);

        err = H266ReadRbspTrailingBits(ctx, rw);
        if (err < 0)
            return err;

        if (h266.Ph != null && h266.Ph.PhPicParameterSetId == current.PpsPicParameterSetId)
        {
            h266.PhRef = null!;
            h266.Ph = null!;
        }
        return 0;
    }

    internal static int H266ReadAlfData(VvcCbs ctx, BitCtx rw, H266RawAPS current)
    {
        int j = 0, k = 0;

        current.AlfLumaFilterSignalFlag = (byte)CbsU(rw, 1, 0u, 1u);

        if (current.ApsChromaPresentFlag != 0)
        {
            current.AlfChromaFilterSignalFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.AlfCcCbFilterSignalFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.AlfCcCrFilterSignalFlag = (byte)CbsU(rw, 1, 0u, 1u);
        }
        else
        {
            current.AlfChromaFilterSignalFlag = 0;
            current.AlfCcCbFilterSignalFlag = 0;
            current.AlfCcCrFilterSignalFlag = 0;
        }

        if (current.AlfLumaFilterSignalFlag != 0)
        {
            current.AlfLumaClipFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.AlfLumaNumFiltersSignalledMinus1 = (byte)CbsUe(rw, 0u, (uint)(VVC_NUM_ALF_FILTERS - 1));
            if (current.AlfLumaNumFiltersSignalledMinus1 > 0)
            {
                uint bits = (uint)CeilLog2(current.AlfLumaNumFiltersSignalledMinus1 + 1);
                for (int filtIdx = 0; filtIdx < VVC_NUM_ALF_FILTERS; filtIdx++)
                    current.AlfLumaCoeffDeltaIdx[filtIdx] = (byte)CbsU(rw, (int)bits, 0u, (uint)current.AlfLumaNumFiltersSignalledMinus1);
            }
            for (int sfIdx = 0; sfIdx <= current.AlfLumaNumFiltersSignalledMinus1; sfIdx++)
            {
                for (j = 0; j < 12; j++)
                {
                    current.AlfLumaCoeffAbs[sfIdx * 12 + j] = (byte)CbsUe(rw, 0u, 128u);
                    if (current.AlfLumaCoeffAbs[sfIdx * 12 + j] != 0)
                        current.AlfLumaCoeffSign[sfIdx * 12 + j] = (byte)CbsU(rw, 1, 0u, (uint)((1UL << 1) - 1UL));
                    else
                        current.AlfLumaCoeffSign[sfIdx * 12 + j] = 0;
                }
            }
        }
        else
        {
            current.AlfLumaClipFlag = 0;
            current.AlfLumaNumFiltersSignalledMinus1 = 0;
        }
        for (int sfIdx = 0; sfIdx <= current.AlfLumaNumFiltersSignalledMinus1; sfIdx++)
        {
            for (j = 0; j < 12; j++)
            {
                if (current.AlfLumaClipFlag != 0)
                    current.AlfLumaClipIdx[sfIdx * 12 + j] = (byte)CbsU(rw, 2, 0u, (uint)((1UL << 2) - 1UL));
                else
                    current.AlfLumaClipIdx[sfIdx * 12 + j] = 0;
            }
        }

        if (current.AlfChromaFilterSignalFlag != 0)
        {
            current.AlfChromaClipFlag = (byte)CbsU(rw, 1, 0u, 1u);
            current.AlfChromaNumAltFiltersMinus1 = (byte)CbsUe(rw, 0u, 7u);
        }
        else
        {
            current.AlfChromaClipFlag = 0;
            current.AlfChromaNumAltFiltersMinus1 = 0;
        }
        for (int altIdx = 0; altIdx <= current.AlfChromaNumAltFiltersMinus1; altIdx++)
        {
            for (j = 0; j < 6; j++)
            {
                if (current.AlfChromaFilterSignalFlag != 0)
                    current.AlfChromaCoeffAbs[altIdx * 6 + j] = (byte)CbsUe(rw, 0u, 128u);
                else
                    current.AlfChromaCoeffAbs[altIdx * 6 + j] = 0;
                if (current.AlfChromaCoeffAbs[altIdx * 6 + j] > 0)
                    current.AlfChromaCoeffSign[altIdx * 6 + j] = (byte)CbsU(rw, 1, 0u, (uint)((1UL << 1) - 1UL));
                else
                    current.AlfChromaCoeffSign[altIdx * 6 + j] = 0;
            }
            for (j = 0; j < 6; j++)
            {
                if (current.AlfChromaClipFlag != 0)
                    current.AlfChromaClipIdx[altIdx * 6 + j] = (byte)CbsU(rw, 2, 0u, (uint)((1UL << 2) - 1UL));
                else
                    current.AlfChromaClipIdx[altIdx * 6 + j] = 0;
            }
        }

        if (current.AlfCcCbFilterSignalFlag != 0)
            current.AlfCcCbFiltersSignalledMinus1 = (byte)CbsUe(rw, 0u, 3u);
        else
            current.AlfCcCbFiltersSignalledMinus1 = 0;
        for (k = 0; k <= current.AlfCcCbFiltersSignalledMinus1; k++)
        {
            for (j = 0; j < 7; j++)
            {
                if (current.AlfCcCbFilterSignalFlag != 0)
                    current.AlfCcCbMappedCoeffAbs[k * 7 + j] = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));
                else
                    current.AlfCcCbMappedCoeffAbs[k * 7 + j] = 0;
                if (current.AlfCcCbMappedCoeffAbs[k * 7 + j] != 0)
                    current.AlfCcCbCoeffSign[k * 7 + j] = (byte)CbsU(rw, 1, 0u, (uint)((1UL << 1) - 1UL));
                else
                    current.AlfCcCbCoeffSign[k * 7 + j] = 0;
            }
        }

        if (current.AlfCcCrFilterSignalFlag != 0)
            current.AlfCcCrFiltersSignalledMinus1 = (byte)CbsUe(rw, 0u, 3u);
        else
            current.AlfCcCrFiltersSignalledMinus1 = 0;
        for (k = 0; k < current.AlfCcCrFiltersSignalledMinus1 + 1; k++)
        {
            for (j = 0; j < 7; j++)
            {
                if (current.AlfCcCrFilterSignalFlag != 0)
                    current.AlfCcCrMappedCoeffAbs[k * 7 + j] = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));
                else
                    current.AlfCcCrMappedCoeffAbs[k * 7 + j] = 0;
                if (current.AlfCcCrMappedCoeffAbs[k * 7 + j] != 0)
                    current.AlfCcCrCoeffSign[k * 7 + j] = (byte)CbsU(rw, 1, 0u, (uint)((1UL << 1) - 1UL));
                else
                    current.AlfCcCrCoeffSign[k * 7 + j] = 0;
            }
        }

        return 0;
    }

    internal static int H266ReadLmcsData(VvcCbs ctx, BitCtx rw, H266RawAPS current)
    {
        int i = 0, lmcsMaxBinIdx = 0;

        current.LmcsMinBinIdx = (byte)CbsUe(rw, 0u, 15u);
        current.LmcsDeltaMaxBinIdx = (byte)CbsUe(rw, 0u, 15u);
        current.LmcsDeltaCwPrecMinus1 = (byte)CbsUe(rw, 0u, 14u);

        lmcsMaxBinIdx = 15 - current.LmcsDeltaMaxBinIdx;

        if (lmcsMaxBinIdx < current.LmcsMinBinIdx)
            return ErrInvalidData;

        for (i = current.LmcsMinBinIdx; i <= lmcsMaxBinIdx; i++)
        {
            current.LmcsDeltaAbsCw[i] = (ushort)CbsU(rw, current.LmcsDeltaCwPrecMinus1 + 1, 0u, (uint)((1UL << current.LmcsDeltaCwPrecMinus1 + 1) - 1UL));
            if (current.LmcsDeltaAbsCw[i] > 0)
                current.LmcsDeltaSignCwFlag[i] = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.LmcsDeltaSignCwFlag[i] = 0;
        }

        if (current.ApsChromaPresentFlag != 0)
        {
            current.LmcsDeltaAbsCrs = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));
            if (current.LmcsDeltaAbsCrs > 0)
                current.LmcsDeltaSignCrsFlag = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.LmcsDeltaSignCrsFlag = 0;
        }
        else
        {
            current.LmcsDeltaAbsCrs = 0;
            current.LmcsDeltaSignCrsFlag = 0;
        }

        return 0;
    }

    internal static int H266ReadScalingListData(VvcCbs ctx, BitCtx rw, H266RawAPS current)
    {
        // 7.4.3.4, deriving DiagScanOrder
        for (int id = 0; id < 28; id++)
        {
            if (current.ApsChromaPresentFlag != 0 || id % 3 == 2 || id == 27)
            {
                current.ScalingListCopyModeFlag[id] = (byte)CbsU(rw, 1, 0u, 1u);
                if (current.ScalingListCopyModeFlag[id] == 0)
                    current.ScalingListPredModeFlag[id] = (byte)CbsU(rw, 1, 0u, 1u);
                else
                    current.ScalingListPredModeFlag[id] = 0;
                if ((current.ScalingListCopyModeFlag[id] != 0 || current.ScalingListPredModeFlag[id] != 0) && id != 0 && id != 2 && id != 8)
                {
                    int maxIdDelta = id < 2 ? id : id < 8 ? id - 2 : id - 8;
                    current.ScalingListPredIdDelta[id] = (byte)CbsUe(rw, 0u, (uint)maxIdDelta);
                }
                if (current.ScalingListCopyModeFlag[id] == 0)
                {
                    int matrixSize = id < 2 ? 2 : id < 8 ? 4 : 8;
                    if (id > 13)
                    {
                        int idx = id - 14;
                        current.ScalingListDcCoef[idx] = (sbyte)CbsSe(rw, -128, 127);
                    }
                    for (int i = 0; i < matrixSize * matrixSize; i++)
                    {
                        int x = H266ReadScalingListDataDiagScanOrder[i * 2];
                        int y = H266ReadScalingListDataDiagScanOrder[i * 2 + 1];
                        if (!(id > 25 && x >= 4 && y >= 4))
                            current.ScalingListDeltaCoef[id * 64 + i] = (sbyte)CbsSe(rw, -128, 127);
                    }
                }
                else if (id > 13)
                {
                    int idx = id - 14;
                    current.ScalingListDcCoef[idx] = 0;
                }
            }
            else
            {
                current.ScalingListCopyModeFlag[id] = 1;
                current.ScalingListPredModeFlag[id] = 0;
            }
        }

        return 0;
    }

    internal static int H266ReadAps(VvcCbs ctx, BitCtx rw, H266RawAPS current, int prefix)
    {
        int apsIdMax = (int)(uint)((1UL << 5) - 1UL);
        int err = 0;

        if (prefix != 0)
        {
        }

        err = H266ReadNalUnitHeader(ctx, rw, current.NalUnitHeader, prefix != 0 ? VVC_PREFIX_APS_NUT : VVC_SUFFIX_APS_NUT);
        if (err < 0)
            return err;

        current.ApsParamsType = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));
        if (current.ApsParamsType == VVC_ASP_TYPE_ALF || current.ApsParamsType == VVC_ASP_TYPE_SCALING)
            apsIdMax = 7;
        else if (current.ApsParamsType == VVC_ASP_TYPE_LMCS)
            apsIdMax = 3;
        current.ApsAdaptationParameterSetId = (byte)CbsU(rw, 5, 0u, (uint)apsIdMax);
        current.ApsChromaPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.ApsParamsType == VVC_ASP_TYPE_ALF)
        {
            err = H266ReadAlfData(ctx, rw, current);
            if (err < 0)
                return err;
        }
        else if (current.ApsParamsType == VVC_ASP_TYPE_LMCS)
        {
            err = H266ReadLmcsData(ctx, rw, current);
            if (err < 0)
                return err;
        }
        else if (current.ApsParamsType == VVC_ASP_TYPE_SCALING)
        {
            err = H266ReadScalingListData(ctx, rw, current);
            if (err < 0)
                return err;
        }
        current.ApsExtensionFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.ApsExtensionFlag != 0)
            SkipExtension(rw);
        err = H266ReadRbspTrailingBits(ctx, rw);
        if (err < 0)
            return err;

        return 0;
    }

    internal static int H266ReadAud(VvcCbs ctx, BitCtx rw, H266RawAUD current)
    {
        int err = 0;

        err = H266ReadNalUnitHeader(ctx, rw, current.NalUnitHeader, VVC_AUD_NUT);

        if (err < 0)
            return err;

        current.AudIrapOrGdrFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.AudPicType = (byte)CbsU(rw, 3, 0u, 2u);

        err = H266ReadRbspTrailingBits(ctx, rw);
        if (err < 0)
            return err;
        return 0;
    }

    internal static int H266ReadPredWeightTable(VvcCbs ctx, BitCtx rw, H266RawSPS sps, H266RawPPS pps, H266RefPicLists refLists, Ptr<byte> numRefIdxActive, H266RawPredWeightTable current)
    {
        int i = 0, j = 0;
        current.LumaLog2WeightDenom = (byte)CbsUe(rw, 0u, 7u);
        if (sps.SpsChromaFormatIdc != 0)
            current.DeltaChromaLog2WeightDenom = (sbyte)CbsSe(rw, -current.LumaLog2WeightDenom, 7 - current.LumaLog2WeightDenom);
        else
            current.DeltaChromaLog2WeightDenom = 0;
        if (pps.PpsWpInfoInPhFlag != 0)
        {
            current.NumL0Weights = (byte)CbsUe(rw, 0u, (uint)Min(15, refLists.RplRefList[0].NumRefEntries));
            current.NumWeightsL0 = current.NumL0Weights;
        }
        else
            current.NumWeightsL0 = numRefIdxActive[0];
        for (i = 0; i < current.NumWeightsL0; i++)
            current.LumaWeightL0Flag[i] = (byte)CbsU(rw, 1, 0u, 1u);
        if (sps.SpsChromaFormatIdc != 0)
        {
            for (i = 0; i < current.NumWeightsL0; i++)
                current.ChromaWeightL0Flag[i] = (byte)CbsU(rw, 1, 0u, 1u);
        }
        for (i = 0; i < current.NumWeightsL0; i++)
        {
            if (current.LumaWeightL0Flag[i] != 0)
            {
                current.DeltaLumaWeightL0[i] = (sbyte)CbsSe(rw, -128, 127);
                current.LumaOffsetL0[i] = (sbyte)CbsSe(rw, -128, 127);
            }
            else
            {
                current.DeltaLumaWeightL0[i] = 0;
                current.LumaOffsetL0[i] = 0;
            }
            if (current.ChromaWeightL0Flag[i] != 0)
            {
                for (j = 0; j < 2; j++)
                {
                    current.DeltaChromaWeightL0[i * 2 + j] = (sbyte)CbsSe(rw, -128, 127);
                    current.DeltaChromaOffsetL0[i * 2 + j] = (short)CbsSe(rw, -4 * 128, 4 * 127);
                }
            }
        }

        if (pps.PpsWeightedBipredFlag != 0 && refLists.RplRefList[1].NumRefEntries > 0)
        {
            if (pps.PpsWpInfoInPhFlag != 0)
            {
                current.NumL1Weights = (byte)CbsUe(rw, 0u, (uint)Min(15, refLists.RplRefList[1].NumRefEntries));
                current.NumWeightsL1 = current.NumL1Weights;
            }
            else
                current.NumWeightsL1 = numRefIdxActive[1];
        }
        else
            current.NumWeightsL1 = 0;

        for (i = 0; i < current.NumWeightsL1; i++)
            current.LumaWeightL1Flag[i] = (byte)CbsU(rw, 1, 0u, 1u);
        if (sps.SpsChromaFormatIdc != 0)
        {
            for (i = 0; i < current.NumWeightsL1; i++)
                current.ChromaWeightL1Flag[i] = (byte)CbsU(rw, 1, 0u, 1u);
        }
        for (i = 0; i < current.NumWeightsL1; i++)
        {
            if (current.LumaWeightL1Flag[i] != 0)
            {
                current.DeltaLumaWeightL1[i] = (sbyte)CbsSe(rw, -128, 127);
                current.LumaOffsetL1[i] = (sbyte)CbsSe(rw, -128, 127);
            }
            else
            {
                current.DeltaLumaWeightL1[i] = 0;
                current.LumaOffsetL1[i] = 0;
            }
            if (current.ChromaWeightL1Flag[i] != 0)
            {
                for (j = 0; j < 2; j++)
                {
                    current.DeltaChromaWeightL1[i * 2 + j] = (sbyte)CbsSe(rw, -128, 127);
                    current.DeltaChromaOffsetL1[i * 2 + j] = (short)CbsSe(rw, -4 * 128, 4 * 127);
                }
            }
        }
        return 0;
    }

    internal static int H266ReadPictureHeader(VvcCbs ctx, BitCtx rw, H266RawPictureHeader current)
    {
        int err = 0;
        VvcCbs h266 = ctx;
        H266RawVPS vps = null!;
        H266RawSPS sps = null!;
        H266RawPPS pps = null!;
        int i = 0;
        uint ctbLog2SizeY = 0, minCbLog2SizeY = 0, minQtLog2SizeIntraY = 0, minQtLog2SizeInterY = 0;
        byte qpBdOffset = 0;

        current.PhGdrOrIrapPicFlag = (byte)CbsU(rw, 1, 0u, 1u);
        current.PhNonRefPicFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.PhGdrOrIrapPicFlag != 0)
            current.PhGdrPicFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.PhGdrPicFlag = 0;
        current.PhInterSliceAllowedFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.PhInterSliceAllowedFlag != 0)
            current.PhIntraSliceAllowedFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.PhIntraSliceAllowedFlag = 1;
        current.PhPicParameterSetId = (byte)CbsUe(rw, 0u, (uint)(VVC_MAX_PPS_COUNT - 1));
        pps = h266.Pps[current.PhPicParameterSetId];
        if (pps == null)
            return ErrInvalidData;
        sps = h266.Sps[pps.PpsSeqParameterSetId];
        if (sps == null)
            return ErrInvalidData;
        vps = h266.Vps[sps.SpsVideoParameterSetId];
        if (vps == null)
            return ErrInvalidData;

        current.PhPicOrderCntLsb = (ushort)CbsU(rw, sps.SpsLog2MaxPicOrderCntLsbMinus4 + 4, 0u, (uint)((1UL << sps.SpsLog2MaxPicOrderCntLsbMinus4 + 4) - 1UL));
        if (current.PhGdrPicFlag != 0)
        {
            // H.266 7.4.3.8: ph_recovery_poc_cnt shall be in [0, MaxPicOrderCntLsb - 1].
            // The range check is deferred to decode_recovery_poc().
            current.PhRecoveryPocCnt = CbsUe(rw, 0u, 4294967295u - 1u);
        }

        for (i = 0; i < sps.SpsNumExtraPhBytes * 8; i++)
        {
            if (sps.SpsExtraPhBitPresentFlag[i] != 0)
                current.PhExtraBit[i] = (byte)CbsU(rw, 1, 0u, 1u);
        }
        if (sps.SpsPocMsbCycleFlag != 0)
        {
            current.PhPocMsbCyclePresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (current.PhPocMsbCyclePresentFlag != 0)
                current.PhPocMsbCycleVal = (byte)CbsU(rw, sps.SpsPocMsbCycleLenMinus1 + 1, 0u, (uint)((1UL << sps.SpsPocMsbCycleLenMinus1 + 1) - 1UL));
        }
        if (sps.SpsAlfEnabledFlag != 0 && pps.PpsAlfInfoInPhFlag != 0)
        {
            current.PhAlfEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (current.PhAlfEnabledFlag != 0)
            {
                current.PhNumAlfApsIdsLuma = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));
                for (i = 0; i < current.PhNumAlfApsIdsLuma; i++)
                    current.PhAlfApsIdLuma[i] = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));

                if (sps.SpsChromaFormatIdc != 0)
                {
                    current.PhAlfCbEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
                    current.PhAlfCrEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
                }
                else
                {
                    current.PhAlfCbEnabledFlag = 0;
                    current.PhAlfCrEnabledFlag = 0;
                }

                if (current.PhAlfCbEnabledFlag != 0 || current.PhAlfCrEnabledFlag != 0)
                    current.PhAlfApsIdChroma = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));

                if (sps.SpsCcalfEnabledFlag != 0)
                {
                    current.PhAlfCcCbEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
                    if (current.PhAlfCcCbEnabledFlag != 0)
                        current.PhAlfCcCbApsId = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));
                    current.PhAlfCcCrEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
                    if (current.PhAlfCcCrEnabledFlag != 0)
                        current.PhAlfCcCrApsId = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));
                }
            }
        }
        else
            current.PhAlfEnabledFlag = 0;
        if (sps.SpsLmcsEnabledFlag != 0)
        {
            current.PhLmcsEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (current.PhLmcsEnabledFlag != 0)
            {
                current.PhLmcsApsId = (byte)CbsU(rw, 2, 0u, (uint)((1UL << 2) - 1UL));
                if (sps.SpsChromaFormatIdc != 0)
                    current.PhChromaResidualScaleFlag = (byte)CbsU(rw, 1, 0u, 1u);
                else
                    current.PhChromaResidualScaleFlag = 0;
            }
        }
        else
        {
            current.PhLmcsEnabledFlag = 0;
            current.PhChromaResidualScaleFlag = 0;
        }

        if (sps.SpsExplicitScalingListEnabledFlag != 0)
        {
            current.PhExplicitScalingListEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (current.PhExplicitScalingListEnabledFlag != 0)
            {
                // todo: check the ph_scaling_list_aps_id range, when aps ready
                current.PhScalingListApsId = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));
            }
        }
        else
            current.PhExplicitScalingListEnabledFlag = 0;
        if (sps.SpsVirtualBoundariesEnabledFlag != 0 && sps.SpsVirtualBoundariesPresentFlag == 0)
        {
            current.PhVirtualBoundariesPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (current.PhVirtualBoundariesPresentFlag != 0)
            {
                current.PhNumVerVirtualBoundaries = (byte)CbsUe(rw, 0u, (uint)(pps.PpsPicWidthInLumaSamples <= 8 ? 0 : VVC_MAX_VBS));
                for (i = 0; i < current.PhNumVerVirtualBoundaries; i++)
                    current.PhVirtualBoundaryPosXMinus1[i] = (ushort)CbsUe(rw, 0u, (uint)((pps.PpsPicWidthInLumaSamples + 7) / 8 - 2));
                current.PhNumHorVirtualBoundaries = (byte)CbsUe(rw, 0u, (uint)(pps.PpsPicHeightInLumaSamples <= 8 ? 0 : VVC_MAX_VBS));
                for (i = 0; i < current.PhNumHorVirtualBoundaries; i++)
                    current.PhVirtualBoundaryPosYMinus1[i] = (ushort)CbsUe(rw, 0u, (uint)((pps.PpsPicHeightInLumaSamples + 7) / 8 - 2));
            }
            else
            {
                current.PhNumVerVirtualBoundaries = 0;
                current.PhNumHorVirtualBoundaries = 0;
            }
        }
        if (pps.PpsOutputFlagPresentFlag != 0 && current.PhNonRefPicFlag == 0)
            current.PhPicOutputFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.PhPicOutputFlag = 1;
        if (pps.PpsRplInfoInPhFlag != 0)
        {
            err = H266ReadRefPicLists(ctx, rw, sps, pps, current.PhRefPicLists);
            if (err < 0)
                return err;
        }
        if (sps.SpsPartitionConstraintsOverrideEnabledFlag != 0)
            current.PhPartitionConstraintsOverrideFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.PhPartitionConstraintsOverrideFlag = 0;

        ctbLog2SizeY = (uint)(sps.SpsLog2CtuSizeMinus5 + 5);
        minCbLog2SizeY = (uint)(sps.SpsLog2MinLumaCodingBlockSizeMinus2 + 2);
        if (current.PhIntraSliceAllowedFlag != 0)
        {
            if (current.PhPartitionConstraintsOverrideFlag != 0)
            {
                current.PhLog2DiffMinQtMinCbIntraSliceLuma = (byte)CbsUe(rw, 0u, Min(6u, ctbLog2SizeY) - minCbLog2SizeY);
                current.PhMaxMttHierarchyDepthIntraSliceLuma = (byte)CbsUe(rw, 0u, 2u * (ctbLog2SizeY - minCbLog2SizeY));
                if (current.PhMaxMttHierarchyDepthIntraSliceLuma != 0)
                {
                    minQtLog2SizeIntraY = (uint)current.PhLog2DiffMinQtMinCbIntraSliceLuma + minCbLog2SizeY;
                    current.PhLog2DiffMaxBtMinQtIntraSliceLuma = (byte)CbsUe(rw, 0u, (sps.SpsQtbttDualTreeIntraFlag != 0 ? Min(6u, ctbLog2SizeY) : ctbLog2SizeY) - minQtLog2SizeIntraY);
                    current.PhLog2DiffMaxTtMinQtIntraSliceLuma = (byte)CbsUe(rw, 0u, Min(6u, ctbLog2SizeY) - minQtLog2SizeIntraY);
                }
                else
                {
                    current.PhLog2DiffMaxBtMinQtIntraSliceLuma = sps.SpsLog2DiffMaxBtMinQtIntraSliceLuma;
                    current.PhLog2DiffMaxTtMinQtIntraSliceLuma = sps.SpsLog2DiffMaxTtMinQtIntraSliceLuma;
                }
                if (sps.SpsQtbttDualTreeIntraFlag != 0)
                {
                    current.PhLog2DiffMinQtMinCbIntraSliceChroma = (byte)CbsUe(rw, 0u, Min(6u, ctbLog2SizeY) - minCbLog2SizeY);
                    current.PhMaxMttHierarchyDepthIntraSliceChroma = (byte)CbsUe(rw, 0u, 2u * (ctbLog2SizeY - minCbLog2SizeY));
                    if (current.PhMaxMttHierarchyDepthIntraSliceChroma != 0)
                    {
                        uint minQtLog2SizeIntraC = (uint)current.PhLog2DiffMinQtMinCbIntraSliceChroma + minCbLog2SizeY;
                        current.PhLog2DiffMaxBtMinQtIntraSliceChroma = (byte)CbsUe(rw, 0u, Min(6u, ctbLog2SizeY) - minQtLog2SizeIntraC);
                        current.PhLog2DiffMaxTtMinQtIntraSliceChroma = (byte)CbsUe(rw, 0u, Min(6u, ctbLog2SizeY) - minQtLog2SizeIntraC);
                    }
                    else
                    {
                        current.PhLog2DiffMaxBtMinQtIntraSliceChroma = sps.SpsLog2DiffMaxBtMinQtIntraSliceChroma;
                        current.PhLog2DiffMaxTtMinQtIntraSliceChroma = sps.SpsLog2DiffMaxTtMinQtIntraSliceChroma;
                    }
                }
            }
            else
            {
                current.PhLog2DiffMinQtMinCbIntraSliceLuma = sps.SpsLog2DiffMinQtMinCbIntraSliceLuma;
                current.PhMaxMttHierarchyDepthIntraSliceLuma = sps.SpsMaxMttHierarchyDepthIntraSliceLuma;
                current.PhLog2DiffMaxBtMinQtIntraSliceLuma = sps.SpsLog2DiffMaxBtMinQtIntraSliceLuma;
                current.PhLog2DiffMaxTtMinQtIntraSliceLuma = sps.SpsLog2DiffMaxTtMinQtIntraSliceLuma;
                current.PhLog2DiffMinQtMinCbIntraSliceChroma = sps.SpsLog2DiffMinQtMinCbIntraSliceChroma;
                current.PhMaxMttHierarchyDepthIntraSliceChroma = sps.SpsMaxMttHierarchyDepthIntraSliceChroma;
                current.PhLog2DiffMaxBtMinQtIntraSliceChroma = sps.SpsLog2DiffMaxBtMinQtIntraSliceChroma;
                current.PhLog2DiffMaxTtMinQtIntraSliceChroma = sps.SpsLog2DiffMaxTtMinQtIntraSliceChroma;
            }

            minQtLog2SizeIntraY = (uint)current.PhLog2DiffMinQtMinCbIntraSliceLuma + minCbLog2SizeY;
            if (pps.PpsCuQpDeltaEnabledFlag != 0)
                current.PhCuQpDeltaSubdivIntraSlice = (byte)CbsUe(rw, 0u, 2u * (ctbLog2SizeY - minQtLog2SizeIntraY + (uint)current.PhMaxMttHierarchyDepthIntraSliceLuma));
            else
                current.PhCuQpDeltaSubdivIntraSlice = 0;

            if (pps.PpsCuChromaQpOffsetListEnabledFlag != 0)
                current.PhCuChromaQpOffsetSubdivIntraSlice = (byte)CbsUe(rw, 0u, 2u * (ctbLog2SizeY - minQtLog2SizeIntraY + (uint)current.PhMaxMttHierarchyDepthIntraSliceLuma));
            else
                current.PhCuChromaQpOffsetSubdivIntraSlice = 0;
        }
        if (current.PhInterSliceAllowedFlag != 0)
        {
            if (current.PhPartitionConstraintsOverrideFlag != 0)
            {
                current.PhLog2DiffMinQtMinCbInterSlice = (byte)CbsUe(rw, 0u, Min(6u, ctbLog2SizeY) - minCbLog2SizeY);
                minQtLog2SizeInterY = (uint)current.PhLog2DiffMinQtMinCbInterSlice + minCbLog2SizeY;
                current.PhMaxMttHierarchyDepthInterSlice = (byte)CbsUe(rw, 0u, 2u * (ctbLog2SizeY - minCbLog2SizeY));
                if (current.PhMaxMttHierarchyDepthInterSlice != 0)
                {
                    current.PhLog2DiffMaxBtMinQtInterSlice = (byte)CbsUe(rw, 0u, ctbLog2SizeY - minQtLog2SizeInterY);
                    current.PhLog2DiffMaxTtMinQtInterSlice = (byte)CbsUe(rw, 0u, Min(6u, ctbLog2SizeY) - minQtLog2SizeInterY);
                }
            }
            else
            {
                current.PhLog2DiffMinQtMinCbInterSlice = sps.SpsLog2DiffMinQtMinCbInterSlice;
                minQtLog2SizeInterY = (uint)current.PhLog2DiffMinQtMinCbInterSlice + minCbLog2SizeY;
                current.PhMaxMttHierarchyDepthInterSlice = sps.SpsMaxMttHierarchyDepthInterSlice;
                current.PhLog2DiffMaxBtMinQtInterSlice = sps.SpsLog2DiffMaxBtMinQtInterSlice;
                current.PhLog2DiffMaxTtMinQtInterSlice = sps.SpsLog2DiffMaxTtMinQtInterSlice;
            }

            if (pps.PpsCuQpDeltaEnabledFlag != 0)
                current.PhCuQpDeltaSubdivInterSlice = (byte)CbsUe(rw, 0u, 2u * (ctbLog2SizeY - minQtLog2SizeInterY + (uint)current.PhMaxMttHierarchyDepthInterSlice));
            else
                current.PhCuQpDeltaSubdivInterSlice = 0;

            if (pps.PpsCuChromaQpOffsetListEnabledFlag != 0)
                current.PhCuChromaQpOffsetSubdivInterSlice = (byte)CbsUe(rw, 0u, 2u * (ctbLog2SizeY - minQtLog2SizeInterY + (uint)current.PhMaxMttHierarchyDepthInterSlice));
            else
                current.PhCuChromaQpOffsetSubdivInterSlice = 0;
            if (sps.SpsTemporalMvpEnabledFlag != 0)
            {
                current.PhTemporalMvpEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
                if (current.PhTemporalMvpEnabledFlag != 0 && pps.PpsRplInfoInPhFlag != 0)
                {
                    if (current.PhRefPicLists.RplRefList[1].NumRefEntries > 0)
                        current.PhCollocatedFromL0Flag = (byte)CbsU(rw, 1, 0u, 1u);
                    else
                        current.PhCollocatedFromL0Flag = 1;
                    if ((current.PhCollocatedFromL0Flag != 0 && current.PhRefPicLists.RplRefList[0].NumRefEntries > 1) || (current.PhCollocatedFromL0Flag == 0 && current.PhRefPicLists.RplRefList[1].NumRefEntries > 1))
                    {
                        uint idx = (uint)(current.PhCollocatedFromL0Flag != 0 ? 0 : 1);
                        current.PhCollocatedRefIdx = (byte)CbsUe(rw, 0u, (uint)(current.PhRefPicLists.RplRefList[(int)idx].NumRefEntries - 1));
                    }
                    else
                        current.PhCollocatedRefIdx = 0;
                }
            }
            if (sps.SpsMmvdFullpelOnlyEnabledFlag != 0)
                current.PhMmvdFullpelOnlyFlag = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.PhMmvdFullpelOnlyFlag = 0;
            if (pps.PpsRplInfoInPhFlag == 0 || current.PhRefPicLists.RplRefList[1].NumRefEntries > 0)
            {
                current.PhMvdL1ZeroFlag = (byte)CbsU(rw, 1, 0u, 1u);
                if (sps.SpsBdofControlPresentInPhFlag != 0)
                    current.PhBdofDisabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
                else
                {
                    if (sps.SpsBdofControlPresentInPhFlag == 0)
                        current.PhBdofDisabledFlag = (byte)(1 - sps.SpsBdofEnabledFlag);
                    else
                        current.PhBdofDisabledFlag = 1;
                }
                if (sps.SpsDmvrControlPresentInPhFlag != 0)
                    current.PhDmvrDisabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
                else
                {
                    if (sps.SpsDmvrControlPresentInPhFlag == 0)
                        current.PhDmvrDisabledFlag = (byte)(1 - sps.SpsDmvrEnabledFlag);
                    else
                        current.PhDmvrDisabledFlag = 1;
                }
            }
            else
                current.PhMvdL1ZeroFlag = 1;
            if (sps.SpsProfControlPresentInPhFlag != 0)
                current.PhProfDisabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.PhProfDisabledFlag = (byte)(sps.SpsAffineProfEnabledFlag == 0 ? 1 : 0);
            if ((pps.PpsWeightedPredFlag != 0 || pps.PpsWeightedBipredFlag != 0) && pps.PpsWpInfoInPhFlag != 0)
            {
                // if pps->pps_wp_info_in_ph_fla == 1
                // pred_weight_table will not use num_ref_idx_active
                Span<byte> numRefIdxActive = stackalloc byte[2];
                err = H266ReadPredWeightTable(ctx, rw, sps, pps, current.PhRefPicLists, numRefIdxActive.P(), current.PhPredWeightTable);
                if (err < 0)
                    return err;
            }
        }

        qpBdOffset = (byte)(6 * sps.SpsBitdepthMinus8);
        if (pps.PpsQpDeltaInfoInPhFlag != 0)
            current.PhQpDelta = (sbyte)CbsSe(rw, -qpBdOffset - (26 + pps.PpsInitQpMinus26), 63 - (26 + pps.PpsInitQpMinus26));

        if (sps.SpsJointCbcrEnabledFlag != 0)
            current.PhJointCbcrSignFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.PhJointCbcrSignFlag = 0;
        if (sps.SpsSaoEnabledFlag != 0 && pps.PpsSaoInfoInPhFlag != 0)
        {
            current.PhSaoLumaEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (sps.SpsChromaFormatIdc != 0)
                current.PhSaoChromaEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.PhSaoChromaEnabledFlag = 0;
        }
        else
        {
            current.PhSaoLumaEnabledFlag = 0;
            current.PhSaoChromaEnabledFlag = 0;
        }

        if (pps.PpsDbfInfoInPhFlag != 0)
            current.PhDeblockingParamsPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.PhDeblockingParamsPresentFlag = 0;

        if (current.PhDeblockingParamsPresentFlag != 0)
        {
            if (pps.PpsDeblockingFilterDisabledFlag == 0)
            {
                current.PhDeblockingFilterDisabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
                if (current.PhDeblockingFilterDisabledFlag == 0)
                {
                    current.PhLumaBetaOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                    current.PhLumaTcOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                    if (pps.PpsChromaToolOffsetsPresentFlag != 0)
                    {
                        current.PhCbBetaOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                        current.PhCbTcOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                        current.PhCrBetaOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                        current.PhCrTcOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                    }
                    else
                    {
                        current.PhCbBetaOffsetDiv2 = current.PhLumaBetaOffsetDiv2;
                        current.PhCbTcOffsetDiv2 = current.PhLumaTcOffsetDiv2;
                        current.PhCrBetaOffsetDiv2 = current.PhLumaBetaOffsetDiv2;
                        current.PhCrTcOffsetDiv2 = current.PhLumaTcOffsetDiv2;
                    }
                }
            }
            else
                current.PhDeblockingFilterDisabledFlag = 0;
        }
        else
        {
            current.PhDeblockingFilterDisabledFlag = pps.PpsDeblockingFilterDisabledFlag;
            if (current.PhDeblockingFilterDisabledFlag == 0)
            {
                current.PhLumaBetaOffsetDiv2 = pps.PpsLumaBetaOffsetDiv2;
                current.PhLumaTcOffsetDiv2 = pps.PpsLumaTcOffsetDiv2;
                current.PhCbBetaOffsetDiv2 = pps.PpsCbBetaOffsetDiv2;
                current.PhCbTcOffsetDiv2 = pps.PpsCbTcOffsetDiv2;
                current.PhCrBetaOffsetDiv2 = pps.PpsCrBetaOffsetDiv2;
                current.PhCrTcOffsetDiv2 = pps.PpsCrTcOffsetDiv2;
            }
        }

        if (pps.PpsPictureHeaderExtensionPresentFlag != 0)
        {
            current.PhExtensionLength = (byte)CbsUe(rw, 0u, 256u);
            for (i = 0; i < current.PhExtensionLength; i++)
                current.PhExtensionDataByte[i] = (byte)CbsU(rw, 8, 0u, 255u);
        }

        return 0;
    }

    internal static int H266ReadPh(VvcCbs ctx, BitCtx rw, H266RawPH current)
    {
        int err = 0;

        err = H266ReadNalUnitHeader(ctx, rw, current.NalUnitHeader, VVC_PH_NUT);

        if (err < 0)
            return err;
        err = H266ReadPictureHeader(ctx, rw, current.PhPictureHeader);
        if (err < 0)
            return err;
        err = H266ReadRbspTrailingBits(ctx, rw);
        if (err < 0)
            return err;
        return 0;
    }

    internal static int H266ReadSliceHeader(VvcCbs ctx, BitCtx rw, H266RawSliceHeader current)
    {
        int err = 0;
        VvcCbs h266 = ctx;
        H266RawSPS sps = null!;
        H266RawPPS pps = null!;
        H266RawPictureHeader ph = null!;
        H266RefPicLists refPicLists = null!;
        int i = 0;
        byte nalUnitType = 0, qpBdOffset = 0;
        ushort numSlicesInSubpic = 0;

        err = H266ReadNalUnitHeader(ctx, rw, current.NalUnitHeader, -1);

        if (err < 0)
            return err;

        current.ShPictureHeaderInSliceHeaderFlag = (byte)CbsU(rw, 1, 0u, 1u);
        if (current.ShPictureHeaderInSliceHeaderFlag != 0)
        {
            // 7.4.8 if sh_picture_header_in_slice_header_flag is true, we do not have a PH NAL unit
            err = H266ReadPictureHeader(ctx, rw, current.ShPictureHeader);
            if (err < 0)
                return err;
            ph = current.ShPictureHeader;
        }
        else
        {
            ph = h266.Ph;
            if (ph == null)
                return ErrInvalidData;
        }

        pps = h266.Pps[ph.PhPicParameterSetId];
        if (pps == null)
            return ErrInvalidData;
        sps = h266.Sps[pps.PpsSeqParameterSetId];
        if (sps == null)
            return ErrInvalidData;

        if (sps.SpsSubpicInfoPresentFlag != 0)
        {
            current.ShSubpicId = (ushort)CbsU(rw, sps.SpsSubpicIdLenMinus1 + 1, 0u, (uint)((1UL << sps.SpsSubpicIdLenMinus1 + 1) - 1UL));
            for (i = 0; i <= sps.SpsNumSubpicsMinus1; i++)
            {
                if (pps.SubPicIdVal[i] == current.ShSubpicId)
                {
                    current.CurrSubpicIdx = (ushort)i;
                    break;
                }
            }
            if (i > sps.SpsNumSubpicsMinus1)
                return ErrInvalidData;
        }
        else
            current.CurrSubpicIdx = 0;

        numSlicesInSubpic = pps.NumSlicesInSubpic[current.CurrSubpicIdx];

        if ((pps.PpsRectSliceFlag != 0 && numSlicesInSubpic > 1) || (pps.PpsRectSliceFlag == 0 && pps.NumTilesInPic > 1))
        {
            uint bits = 0, max = 0;
            if (pps.PpsRectSliceFlag == 0)
            {
                bits = (uint)CeilLog2(pps.NumTilesInPic);
                max = (uint)(pps.NumTilesInPic - 1);
            }
            else
            {
                bits = (uint)CeilLog2(numSlicesInSubpic);
                max = (uint)(numSlicesInSubpic - 1);
            }
            current.ShSliceAddress = (ushort)CbsU(rw, (int)bits, 0u, max);
        }
        else
            current.ShSliceAddress = 0;

        for (i = 0; i < sps.SpsNumExtraShBytes * 8; i++)
        {
            if (sps.SpsExtraShBitPresentFlag[i] != 0)
                current.ShExtraBit[i] = (byte)CbsU(rw, 1, 0u, 1u);
        }

        if (pps.PpsRectSliceFlag == 0 && pps.NumTilesInPic - current.ShSliceAddress > 1)
            current.ShNumTilesInSliceMinus1 = (byte)CbsUe(rw, 0u, (uint)(pps.NumTilesInPic - 1 - current.ShSliceAddress));
        else
            current.ShNumTilesInSliceMinus1 = 0;

        if (ph.PhInterSliceAllowedFlag != 0)
            current.ShSliceType = (byte)CbsUe(rw, 0u, 2u);
        else
            current.ShSliceType = 2;

        nalUnitType = current.NalUnitHeader.NalUnitType;
        if (nalUnitType == VVC_IDR_W_RADL || nalUnitType == VVC_IDR_N_LP || nalUnitType == VVC_CRA_NUT || nalUnitType == VVC_GDR_NUT)
            current.ShNoOutputOfPriorPicsFlag = (byte)CbsU(rw, 1, 0u, 1u);

        if (sps.SpsAlfEnabledFlag != 0)
        {
            if (pps.PpsAlfInfoInPhFlag == 0)
            {
                current.ShAlfEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
                if (current.ShAlfEnabledFlag != 0)
                {
                    current.ShNumAlfApsIdsLuma = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));
                    for (i = 0; i < current.ShNumAlfApsIdsLuma; i++)
                        current.ShAlfApsIdLuma[i] = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));

                    if (sps.SpsChromaFormatIdc != 0)
                    {
                        current.ShAlfCbEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
                        current.ShAlfCrEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
                    }
                    if (current.ShAlfCbEnabledFlag != 0 || current.ShAlfCrEnabledFlag != 0)
                        current.ShAlfApsIdChroma = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));

                    if (sps.SpsCcalfEnabledFlag != 0)
                    {
                        current.ShAlfCcCbEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
                        if (current.ShAlfCcCbEnabledFlag != 0)
                            current.ShAlfCcCbApsId = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));

                        current.ShAlfCcCrEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
                        if (current.ShAlfCcCrEnabledFlag != 0)
                            current.ShAlfCcCrApsId = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));
                    }
                }
            }
            else
            {
                current.ShAlfEnabledFlag = ph.PhAlfEnabledFlag;
                if (current.ShAlfEnabledFlag != 0)
                {
                    current.ShNumAlfApsIdsLuma = ph.PhNumAlfApsIdsLuma;
                    for (i = 0; i < current.ShNumAlfApsIdsLuma; i++)
                        current.ShAlfApsIdLuma[i] = ph.PhAlfApsIdLuma[i];

                    current.ShAlfCbEnabledFlag = ph.PhAlfCbEnabledFlag;
                    current.ShAlfCrEnabledFlag = ph.PhAlfCrEnabledFlag;
                    if (current.ShAlfCbEnabledFlag != 0 || current.ShAlfCrEnabledFlag != 0)
                        current.ShAlfApsIdChroma = ph.PhAlfApsIdChroma;

                    if (sps.SpsCcalfEnabledFlag != 0)
                    {
                        current.ShAlfCcCbEnabledFlag = ph.PhAlfCcCbEnabledFlag;
                        if (current.ShAlfCcCbEnabledFlag != 0)
                            current.ShAlfCcCbApsId = ph.PhAlfCcCbApsId;

                        current.ShAlfCcCrEnabledFlag = ph.PhAlfCcCrEnabledFlag;
                        if (current.ShAlfCcCrEnabledFlag != 0)
                            current.ShAlfCcCrApsId = ph.PhAlfCcCrApsId;
                    }
                }
            }
        }

        if (current.ShPictureHeaderInSliceHeaderFlag != 0)
        {
            current.ShLmcsUsedFlag = ph.PhLmcsEnabledFlag;
            current.ShExplicitScalingListUsedFlag = ph.PhExplicitScalingListEnabledFlag;
        }
        else
        {
            if (ph.PhLmcsEnabledFlag != 0)
                current.ShLmcsUsedFlag = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.ShLmcsUsedFlag = 0;

            if (ph.PhExplicitScalingListEnabledFlag != 0)
                current.ShExplicitScalingListUsedFlag = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.ShExplicitScalingListUsedFlag = 0;
        }

        if (pps.PpsRplInfoInPhFlag == 0 && ((nalUnitType != VVC_IDR_W_RADL && nalUnitType != VVC_IDR_N_LP) || sps.SpsIdrRplPresentFlag != 0))
        {
            err = H266ReadRefPicLists(ctx, rw, sps, pps, current.ShRefPicLists);
            if (err < 0)
                return err;
            refPicLists = current.ShRefPicLists;
        }
        else
            refPicLists = ph.PhRefPicLists;
        if ((current.ShSliceType != VVC_SLICE_TYPE_I && refPicLists.RplRefList[0].NumRefEntries > 1) || (current.ShSliceType == VVC_SLICE_TYPE_B && refPicLists.RplRefList[1].NumRefEntries > 1))
        {
            current.ShNumRefIdxActiveOverrideFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (current.ShNumRefIdxActiveOverrideFlag != 0)
            {
                for (i = 0; i < (current.ShSliceType == VVC_SLICE_TYPE_B ? 2 : 1); i++)
                {
                    if (refPicLists.RplRefList[i].NumRefEntries > 1)
                        current.ShNumRefIdxActiveMinus1[i] = (byte)CbsUe(rw, 0u, 14u);
                    else
                        current.ShNumRefIdxActiveMinus1[i] = 0;
                }
            }
        }
        else
            current.ShNumRefIdxActiveOverrideFlag = 1;

        for (i = 0; i < 2; i++)
        {
            if (current.ShSliceType == VVC_SLICE_TYPE_B || (current.ShSliceType == VVC_SLICE_TYPE_P && i == 0))
            {
                if (current.ShNumRefIdxActiveOverrideFlag != 0)
                    current.NumRefIdxActive[i] = (byte)(current.ShNumRefIdxActiveMinus1[i] + 1);
                else
                    current.NumRefIdxActive[i] = (byte)Min(refPicLists.RplRefList[i].NumRefEntries, pps.PpsNumRefIdxDefaultActiveMinus1[i] + 1);

                if (current.NumRefIdxActive[i] <= 0)
                    return ErrInvalidData;
            }
            else
                current.NumRefIdxActive[i] = 0;
        }

        if (current.ShSliceType != VVC_SLICE_TYPE_I)
        {
            if (pps.PpsCabacInitPresentFlag != 0)
                current.ShCabacInitFlag = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.ShCabacInitFlag = 0;
            if (ph.PhTemporalMvpEnabledFlag != 0)
            {
                if (pps.PpsRplInfoInPhFlag == 0)
                {
                    if (current.ShSliceType == VVC_SLICE_TYPE_B)
                        current.ShCollocatedFromL0Flag = (byte)CbsU(rw, 1, 0u, 1u);
                    else
                        current.ShCollocatedFromL0Flag = 1;
                    if ((current.ShCollocatedFromL0Flag != 0 && current.NumRefIdxActive[0] > 1) || (current.ShCollocatedFromL0Flag == 0 && current.NumRefIdxActive[1] > 1))
                    {
                        uint idx = (uint)(current.ShCollocatedFromL0Flag != 0 ? 0 : 1);
                        current.ShCollocatedRefIdx = (byte)CbsUe(rw, 0u, (uint)(current.NumRefIdxActive[(int)idx] - 1));
                    }
                    else
                        current.ShCollocatedRefIdx = 0;
                }
                else
                {
                    if (current.ShSliceType == VVC_SLICE_TYPE_B)
                        current.ShCollocatedFromL0Flag = ph.PhCollocatedFromL0Flag;
                    else
                        current.ShCollocatedFromL0Flag = 1;
                    current.ShCollocatedRefIdx = ph.PhCollocatedRefIdx;
                }
            }
            if (pps.PpsWpInfoInPhFlag == 0 && ((pps.PpsWeightedPredFlag != 0 && current.ShSliceType == VVC_SLICE_TYPE_P) || (pps.PpsWeightedBipredFlag != 0 && current.ShSliceType == VVC_SLICE_TYPE_B)))
            {
                err = H266ReadPredWeightTable(ctx, rw, sps, pps, refPicLists, current.NumRefIdxActive.H(), current.ShPredWeightTable);
                if (err < 0)
                    return err;
            }
        }
        qpBdOffset = (byte)(6 * sps.SpsBitdepthMinus8);
        if (pps.PpsQpDeltaInfoInPhFlag == 0)
            current.ShQpDelta = (sbyte)CbsSe(rw, -qpBdOffset - (26 + pps.PpsInitQpMinus26), 63 - (26 + pps.PpsInitQpMinus26));
        if (pps.PpsSliceChromaQpOffsetsPresentFlag != 0)
        {
            sbyte off = 0;

            current.ShCbQpOffset = (sbyte)CbsSe(rw, -12, 12);
            off = (sbyte)(pps.PpsCbQpOffset + current.ShCbQpOffset);
            if (off < -12 || off > 12)
                return ErrInvalidData;

            current.ShCrQpOffset = (sbyte)CbsSe(rw, -12, 12);
            off = (sbyte)(pps.PpsCrQpOffset + current.ShCrQpOffset);
            if (off < -12 || off > 12)
                return ErrInvalidData;

            if (sps.SpsJointCbcrEnabledFlag != 0)
            {
                current.ShJointCbcrQpOffset = (sbyte)CbsSe(rw, -12, 12);
                off = (sbyte)(pps.PpsJointCbcrQpOffsetValue + current.ShJointCbcrQpOffset);
                if (off < -12 || off > 12)
                    return ErrInvalidData;
            }
            else
                current.ShJointCbcrQpOffset = 0;
        }
        else
        {
            current.ShCbQpOffset = 0;
            current.ShCrQpOffset = 0;
            current.ShJointCbcrQpOffset = 0;
        }
        if (pps.PpsCuChromaQpOffsetListEnabledFlag != 0)
            current.ShCuChromaQpOffsetEnabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.ShCuChromaQpOffsetEnabledFlag = 0;
        if (sps.SpsSaoEnabledFlag != 0 && pps.PpsSaoInfoInPhFlag == 0)
        {
            current.ShSaoLumaUsedFlag = (byte)CbsU(rw, 1, 0u, 1u);
            if (sps.SpsChromaFormatIdc != 0)
                current.ShSaoChromaUsedFlag = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.ShSaoChromaUsedFlag = ph.PhSaoChromaEnabledFlag;
        }
        else
        {
            current.ShSaoLumaUsedFlag = ph.PhSaoLumaEnabledFlag;
            current.ShSaoChromaUsedFlag = ph.PhSaoChromaEnabledFlag;
        }

        if (pps.PpsDeblockingFilterOverrideEnabledFlag != 0 && pps.PpsDbfInfoInPhFlag == 0)
            current.ShDeblockingParamsPresentFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.ShDeblockingParamsPresentFlag = 0;
        if (current.ShDeblockingParamsPresentFlag != 0)
        {
            if (pps.PpsDeblockingFilterDisabledFlag == 0)
                current.ShDeblockingFilterDisabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
            else
                current.ShDeblockingFilterDisabledFlag = 0;
            if (current.ShDeblockingFilterDisabledFlag == 0)
            {
                current.ShLumaBetaOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                current.ShLumaTcOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                if (pps.PpsChromaToolOffsetsPresentFlag != 0)
                {
                    current.ShCbBetaOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                    current.ShCbTcOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                    current.ShCrBetaOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                    current.ShCrTcOffsetDiv2 = (sbyte)CbsSe(rw, -12, 12);
                }
                else
                {
                    current.ShCbBetaOffsetDiv2 = current.ShLumaBetaOffsetDiv2;
                    current.ShCbTcOffsetDiv2 = current.ShLumaTcOffsetDiv2;
                    current.ShCrBetaOffsetDiv2 = current.ShLumaBetaOffsetDiv2;
                    current.ShCrTcOffsetDiv2 = current.ShLumaTcOffsetDiv2;
                }
            }
        }
        else
        {
            current.ShDeblockingFilterDisabledFlag = ph.PhDeblockingFilterDisabledFlag;
            if (current.ShDeblockingFilterDisabledFlag == 0)
            {
                current.ShLumaBetaOffsetDiv2 = ph.PhLumaBetaOffsetDiv2;
                current.ShLumaTcOffsetDiv2 = ph.PhLumaTcOffsetDiv2;
                current.ShCbBetaOffsetDiv2 = ph.PhCbBetaOffsetDiv2;
                current.ShCbTcOffsetDiv2 = ph.PhCbTcOffsetDiv2;
                current.ShCrBetaOffsetDiv2 = ph.PhCrBetaOffsetDiv2;
                current.ShCrTcOffsetDiv2 = ph.PhCrTcOffsetDiv2;
            }
        }

        if (sps.SpsDepQuantEnabledFlag != 0)
            current.ShDepQuantUsedFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.ShDepQuantUsedFlag = 0;

        if (sps.SpsSignDataHidingEnabledFlag != 0 && current.ShDepQuantUsedFlag == 0)
            current.ShSignDataHidingUsedFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.ShSignDataHidingUsedFlag = 0;

        if (sps.SpsTransformSkipEnabledFlag != 0 && current.ShDepQuantUsedFlag == 0 && current.ShSignDataHidingUsedFlag == 0)
            current.ShTsResidualCodingDisabledFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.ShTsResidualCodingDisabledFlag = 0;

        if (current.ShTsResidualCodingDisabledFlag == 0 && sps.SpsTsResidualCodingRicePresentInShFlag != 0)
            current.ShTsResidualCodingRiceIdxMinus1 = (byte)CbsU(rw, 3, 0u, (uint)((1UL << 3) - 1UL));
        else
            current.ShTsResidualCodingRiceIdxMinus1 = 0;

        if (sps.SpsReverseLastSigCoeffEnabledFlag != 0)
            current.ShReverseLastSigCoeffFlag = (byte)CbsU(rw, 1, 0u, 1u);
        else
            current.ShReverseLastSigCoeffFlag = 0;

        if (pps.PpsSliceHeaderExtensionPresentFlag != 0)
        {
            current.ShSliceHeaderExtensionLength = (ushort)CbsUe(rw, 0u, 256u);
            for (i = 0; i < current.ShSliceHeaderExtensionLength; i++)
                current.ShSliceHeaderExtensionDataByte[i] = (byte)CbsU(rw, 8, 0u, 255u);
        }

        current.NumEntryPoints = 0u;
        if (sps.SpsEntryPointOffsetsPresentFlag != 0)
        {
            byte entropySync = sps.SpsEntropyCodingSyncEnabledFlag;
            int height = 0;
            if (pps.PpsRectSliceFlag != 0)
            {
                int widthInTiles = 0;
                int sliceIdx = current.ShSliceAddress;
                for (i = 0; i < current.CurrSubpicIdx; i++)
                    sliceIdx += pps.NumSlicesInSubpic[i];
                if (sliceIdx > pps.PpsNumSlicesInPicMinus1)
                    return ErrInvalidData;

                if (pps.PpsSingleSlicePerSubpicFlag != 0)
                {
                    int widthInCtus = 0, heightInCtus = 0;
                    if (sps.SpsSubpicInfoPresentFlag != 0)
                    {
                        widthInCtus = sps.SpsSubpicWidthMinus1[sliceIdx] + 1;
                        heightInCtus = sps.SpsSubpicHeightMinus1[sliceIdx] + 1;
                    }
                    else
                    {
                        int log2CtbSize = sps.SpsLog2CtuSizeMinus5 + 5;
                        int ctbSize = 1 << log2CtbSize;
                        widthInCtus = pps.PpsPicWidthInLumaSamples + ctbSize - 1 >> log2CtbSize;
                        heightInCtus = pps.PpsPicHeightInLumaSamples + ctbSize - 1 >> log2CtbSize;
                    }

                    int subpicL = sps.SpsSubpicCtuTopLeftX[sliceIdx];
                    int subpicR = subpicL + widthInCtus;

                    int ctbX = 0, tileX = 0;
                    for (; ctbX < subpicL && tileX < pps.NumTileColumns; tileX++)
                        ctbX += pps.ColWidthVal[tileX];

                    widthInTiles = 0;
                    for (; ctbX < subpicR && tileX < pps.NumTileColumns; tileX++)
                    {
                        ctbX += pps.ColWidthVal[tileX];
                        widthInTiles++;
                    }

                    if (entropySync != 0)
                        height = heightInCtus;
                    else
                    {
                        int subpicT = sps.SpsSubpicCtuTopLeftY[sliceIdx];
                        int subpicB = subpicT + heightInCtus;

                        int ctbY = 0, tileY = 0, heightInTiles = 0;
                        for (; ctbY < subpicT && tileY < pps.NumTileRows; tileY++)
                            ctbY += pps.RowHeightVal[tileY];

                        heightInTiles = 0;
                        for (; ctbY < subpicB && tileY < pps.NumTileRows; tileY++)
                        {
                            ctbY += pps.RowHeightVal[tileY];
                            heightInTiles++;
                        }

                        height = heightInTiles;
                    }
                }
                else
                {
                    widthInTiles = pps.PpsSliceWidthInTilesMinus1[sliceIdx] + 1;

                    if (entropySync != 0)
                        height = pps.SliceHeightInCtus[sliceIdx];
                    else
                        height = pps.PpsSliceHeightInTilesMinus1[sliceIdx] + 1;
                }

                current.NumEntryPoints = (uint)(widthInTiles * height);
            }
            else
            {
                int tileIdx = 0;
                int tileY = 0;
                for (tileIdx = current.ShSliceAddress; tileIdx <= current.ShSliceAddress + current.ShNumTilesInSliceMinus1; tileIdx++)
                {
                    tileY = tileIdx / pps.NumTileColumns;
                    height = pps.RowHeightVal[tileY];
                    current.NumEntryPoints += (uint)(entropySync != 0 ? height : 1);
                }
            }
            current.NumEntryPoints--;
            if (current.NumEntryPoints > (uint)VVC_MAX_ENTRY_POINTS)
                return ErrPatchWelcome;
            if (current.NumEntryPoints > 0u)
            {
                current.ShEntryOffsetLenMinus1 = (byte)CbsUe(rw, 0u, 31u);
                for (i = 0; (uint)i < current.NumEntryPoints; i++)
                    current.ShEntryPointOffsetMinus1[i] = CbsU(rw, current.ShEntryOffsetLenMinus1 + 1, 0u, (uint)((1UL << current.ShEntryOffsetLenMinus1 + 1) - 1UL));
            }
        }
        err = H266ReadByteAlignment(ctx, rw);
        if (err < 0)
            return err;

        return 0;
    }
}
