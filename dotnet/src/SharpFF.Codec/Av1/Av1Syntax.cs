// Port of libavcodec/cbs_av1.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;

namespace SharpFF.Codec.Av1;

internal static partial class Av1
{
    internal static int CbsAv1TileLog2(int blksize, int target)
    {
        int k = 0;
        for (k = 0; blksize << k < target; k++)
        {
        }
        return k;
    }

    internal static int CbsAv1GetRelativeDist(AV1RawSequenceHeader seq, uint a, uint b)
    {
        uint diff = 0, m = 0;
        if (seq.EnableOrderHint == 0)
            return 0;
        diff = a - b;
        m = (uint)(1 << seq.OrderHintBitsMinus1);
        diff = (diff & m - 1u) - (diff & m);
        return (int)diff;
    }

    internal static int Av1ObuHeader(Av1Cbs ctx, BitCtx rw, AV1RawOBUHeader current)
    {
        Av1Cbs priv = ctx;
        current.ObuForbiddenBit = (byte)CbsU(ctx, rw, 1, 0u, 0u);

        current.ObuType = (byte)CbsU(ctx, rw, 4, 0u, (uint)AV1_OBU_PADDING);
        current.ObuExtensionFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        current.ObuHasSizeField = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        current.ObuReserved1bit = (byte)CbsU(ctx, rw, 1, 0u, 0u);

        if (current.ObuExtensionFlag != 0)
        {
            current.TemporalId = (byte)CbsU(ctx, rw, 3, 0u, (uint)((1UL << 3) - 1UL));
            current.SpatialId = (byte)CbsU(ctx, rw, 2, 0u, (uint)((1UL << 2) - 1UL));
            current.ExtensionHeaderReserved3bits = (byte)CbsU(ctx, rw, 3, 0u, 0u);
        }
        else
        {
            current.TemporalId = (byte)CbsInfer(ctx, 0);
            current.SpatialId = (byte)CbsInfer(ctx, 0);
        }

        priv.TemporalId = current.TemporalId;
        priv.SpatialId = current.SpatialId;

        return 0;
    }

    internal static int Av1TrailingBits(Av1Cbs ctx, BitCtx rw, int nbBits)
    {
        CbsU(ctx, rw, 1, 1u, 1u);
        --nbBits;

        while (nbBits > 0)
        {
            CbsU(ctx, rw, 1, 0u, 0u);
            --nbBits;
        }

        return 0;
    }

    internal static int Av1ColorConfig(Av1Cbs ctx, BitCtx rw, AV1RawColorConfig current, int seqProfile)
    {
        Av1Cbs priv = ctx;
        current.HighBitdepth = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        if (seqProfile == 2 && current.HighBitdepth != 0)
        {
            current.TwelveBit = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            priv.BitDepth = current.TwelveBit != 0 ? 12 : 10;
        }
        else
            priv.BitDepth = current.HighBitdepth != 0 ? 10 : 8;

        if (seqProfile == 1)
            current.MonoChrome = (byte)CbsInfer(ctx, 0);
        else
            current.MonoChrome = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        priv.NumPlanes = current.MonoChrome != 0 ? 1 : 3;

        current.ColorDescriptionPresentFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        if (current.ColorDescriptionPresentFlag != 0)
        {
            current.ColorPrimaries = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
            current.TransferCharacteristics = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
            current.MatrixCoefficients = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
        }
        else
        {
            current.ColorPrimaries = (byte)CbsInfer(ctx, AVCOL_PRI_UNSPECIFIED);
            current.TransferCharacteristics = (byte)CbsInfer(ctx, AVCOL_TRC_UNSPECIFIED);
            current.MatrixCoefficients = (byte)CbsInfer(ctx, AVCOL_SPC_UNSPECIFIED);
        }

        if (current.MonoChrome != 0)
        {
            current.ColorRange = (byte)CbsU(ctx, rw, 1, 0u, 1u);

            current.SubsamplingX = (byte)CbsInfer(ctx, 1);
            current.SubsamplingY = (byte)CbsInfer(ctx, 1);
            current.ChromaSamplePosition = (byte)CbsInfer(ctx, AV1_CSP_UNKNOWN);
            current.SeparateUvDeltaQ = (byte)CbsInfer(ctx, 0);
        }
        else if (current.ColorPrimaries == AVCOL_PRI_BT709 && current.TransferCharacteristics == AVCOL_TRC_IEC61966_2_1 && current.MatrixCoefficients == AVCOL_SPC_RGB)
        {
            current.ColorRange = (byte)CbsInfer(ctx, 1);
            current.SubsamplingX = (byte)CbsInfer(ctx, 0);
            current.SubsamplingY = (byte)CbsInfer(ctx, 0);
            current.SeparateUvDeltaQ = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        }
        else
        {
            current.ColorRange = (byte)CbsU(ctx, rw, 1, 0u, 1u);

            if (seqProfile == 0)
            {
                current.SubsamplingX = (byte)CbsInfer(ctx, 1);
                current.SubsamplingY = (byte)CbsInfer(ctx, 1);
            }
            else if (seqProfile == 1)
            {
                current.SubsamplingX = (byte)CbsInfer(ctx, 0);
                current.SubsamplingY = (byte)CbsInfer(ctx, 0);
            }
            else
            {
                if (priv.BitDepth == 12)
                {
                    current.SubsamplingX = (byte)CbsU(ctx, rw, 1, 0u, (uint)((1UL << 1) - 1UL));
                    if (current.SubsamplingX != 0)
                        current.SubsamplingY = (byte)CbsU(ctx, rw, 1, 0u, (uint)((1UL << 1) - 1UL));
                    else
                        current.SubsamplingY = (byte)CbsInfer(ctx, 0);
                }
                else
                {
                    current.SubsamplingX = (byte)CbsInfer(ctx, 1);
                    current.SubsamplingY = (byte)CbsInfer(ctx, 0);
                }
            }
            if (current.SubsamplingX != 0 && current.SubsamplingY != 0)
                current.ChromaSamplePosition = (byte)CbsU(ctx, rw, 2, (uint)AV1_CSP_UNKNOWN, (uint)AV1_CSP_COLOCATED);

            current.SeparateUvDeltaQ = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        }

        return 0;
    }

    internal static int Av1TimingInfo(Av1Cbs ctx, BitCtx rw, AV1RawTimingInfo current)
    {
        current.NumUnitsInDisplayTick = CbsU(ctx, rw, 32, 1u, (uint)((1UL << 32) - 1UL));
        current.TimeScale = CbsU(ctx, rw, 32, 1u, (uint)((1UL << 32) - 1UL));

        current.EqualPictureInterval = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        if (current.EqualPictureInterval != 0)
            current.NumTicksPerPictureMinus1 = CbsUvlc(ctx, rw, 0u, (uint)((1UL << 32) - 1UL) - 1u);

        return 0;
    }

    internal static int Av1DecoderModelInfo(Av1Cbs ctx, BitCtx rw, AV1RawDecoderModelInfo current)
    {
        current.BufferDelayLengthMinus1 = (byte)CbsU(ctx, rw, 5, 0u, (uint)((1UL << 5) - 1UL));
        current.NumUnitsInDecodingTick = CbsU(ctx, rw, 32, 1u, (uint)((1UL << 32) - 1UL));
        current.BufferRemovalTimeLengthMinus1 = (byte)CbsU(ctx, rw, 5, 0u, (uint)((1UL << 5) - 1UL));
        current.FramePresentationTimeLengthMinus1 = (byte)CbsU(ctx, rw, 5, 0u, (uint)((1UL << 5) - 1UL));

        return 0;
    }

    internal static int Av1SequenceHeaderObu(Av1Cbs ctx, BitCtx rw, AV1RawSequenceHeader current)
    {
        Av1Cbs priv = ctx;
        int i = 0, err = 0;

        priv.SeenFrameHeader = 0;

        current.SeqProfile = (byte)CbsU(ctx, rw, 3, 0u, 2u);
        current.StillPicture = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        current.ReducedStillPictureHeader = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        if (current.ReducedStillPictureHeader != 0)
        {
            current.TimingInfoPresentFlag = (byte)CbsInfer(ctx, 0);
            current.DecoderModelInfoPresentFlag = (byte)CbsInfer(ctx, 0);
            current.InitialDisplayDelayPresentFlag = (byte)CbsInfer(ctx, 0);
            current.OperatingPointsCntMinus1 = (byte)CbsInfer(ctx, 0);
            current.OperatingPointIdc[0] = (ushort)CbsInfer(ctx, 0);

            current.SeqLevelIdx[0] = (byte)CbsU(ctx, rw, 5, 0u, (uint)((1UL << 5) - 1UL));

            current.SeqTier[0] = (byte)CbsInfer(ctx, 0);
            current.DecoderModelPresentForThisOp[0] = (byte)CbsInfer(ctx, 0);
            current.InitialDisplayDelayPresentForThisOp[0] = (byte)CbsInfer(ctx, 0);
        }
        else
        {
            current.TimingInfoPresentFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            if (current.TimingInfoPresentFlag != 0)
            {
                err = Av1TimingInfo(ctx, rw, current.TimingInfo);
                if (err < 0)
                    return err;

                current.DecoderModelInfoPresentFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                if (current.DecoderModelInfoPresentFlag != 0)
                {
                    err = Av1DecoderModelInfo(ctx, rw, current.DecoderModelInfo);
                    if (err < 0)
                        return err;
                }
            }
            else
                current.DecoderModelInfoPresentFlag = (byte)CbsInfer(ctx, 0);

            current.InitialDisplayDelayPresentFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);

            current.OperatingPointsCntMinus1 = (byte)CbsU(ctx, rw, 5, 0u, (uint)((1UL << 5) - 1UL));
            for (i = 0; i <= current.OperatingPointsCntMinus1; i++)
            {
                current.OperatingPointIdc[i] = (ushort)CbsU(ctx, rw, 12, 0u, (uint)((1UL << 12) - 1UL));
                current.SeqLevelIdx[i] = (byte)CbsU(ctx, rw, 5, 0u, (uint)((1UL << 5) - 1UL));

                if (current.SeqLevelIdx[i] > 7)
                    current.SeqTier[i] = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                else
                    current.SeqTier[i] = (byte)CbsInfer(ctx, 0);

                if (current.DecoderModelInfoPresentFlag != 0)
                {
                    current.DecoderModelPresentForThisOp[i] = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                    if (current.DecoderModelPresentForThisOp[i] != 0)
                    {
                        int n = current.DecoderModelInfo.BufferDelayLengthMinus1 + 1;
                        current.DecoderBufferDelay[i] = CbsU(ctx, rw, n, 0u, (uint)((1UL << n) - 1UL));
                        current.EncoderBufferDelay[i] = CbsU(ctx, rw, n, 0u, (uint)((1UL << n) - 1UL));
                        current.LowDelayModeFlag[i] = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                    }
                }
                else
                    current.DecoderModelPresentForThisOp[i] = (byte)CbsInfer(ctx, 0);

                if (current.InitialDisplayDelayPresentFlag != 0)
                {
                    current.InitialDisplayDelayPresentForThisOp[i] = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                    if (current.InitialDisplayDelayPresentForThisOp[i] != 0)
                        current.InitialDisplayDelayMinus1[i] = (byte)CbsU(ctx, rw, 4, 0u, (uint)((1UL << 4) - 1UL));
                }
            }
        }

        current.FrameWidthBitsMinus1 = (byte)CbsU(ctx, rw, 4, 0u, (uint)((1UL << 4) - 1UL));
        current.FrameHeightBitsMinus1 = (byte)CbsU(ctx, rw, 4, 0u, (uint)((1UL << 4) - 1UL));

        current.MaxFrameWidthMinus1 = (ushort)CbsU(ctx, rw, current.FrameWidthBitsMinus1 + 1, 0u, (uint)((1UL << current.FrameWidthBitsMinus1 + 1) - 1UL));
        current.MaxFrameHeightMinus1 = (ushort)CbsU(ctx, rw, current.FrameHeightBitsMinus1 + 1, 0u, (uint)((1UL << current.FrameHeightBitsMinus1 + 1) - 1UL));

        if (current.ReducedStillPictureHeader != 0)
            current.FrameIdNumbersPresentFlag = (byte)CbsInfer(ctx, 0);
        else
            current.FrameIdNumbersPresentFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        if (current.FrameIdNumbersPresentFlag != 0)
        {
            current.DeltaFrameIdLengthMinus2 = (byte)CbsU(ctx, rw, 4, 0u, (uint)((1UL << 4) - 1UL));
            current.AdditionalFrameIdLengthMinus1 = (byte)CbsU(ctx, rw, 3, 0u, (uint)((1UL << 3) - 1UL));
        }

        current.Use128x128Superblock = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        current.EnableFilterIntra = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        current.EnableIntraEdgeFilter = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        if (current.ReducedStillPictureHeader != 0)
        {
            current.EnableInterintraCompound = (byte)CbsInfer(ctx, 0);
            current.EnableMaskedCompound = (byte)CbsInfer(ctx, 0);
            current.EnableWarpedMotion = (byte)CbsInfer(ctx, 0);
            current.EnableDualFilter = (byte)CbsInfer(ctx, 0);
            current.EnableOrderHint = (byte)CbsInfer(ctx, 0);
            current.EnableJntComp = (byte)CbsInfer(ctx, 0);
            current.EnableRefFrameMvs = (byte)CbsInfer(ctx, 0);

            current.SeqForceScreenContentTools = (byte)CbsInfer(ctx, AV1_SELECT_SCREEN_CONTENT_TOOLS);
            current.SeqForceIntegerMv = (byte)CbsInfer(ctx, AV1_SELECT_INTEGER_MV);
        }
        else
        {
            current.EnableInterintraCompound = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            current.EnableMaskedCompound = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            current.EnableWarpedMotion = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            current.EnableDualFilter = (byte)CbsU(ctx, rw, 1, 0u, 1u);

            current.EnableOrderHint = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            if (current.EnableOrderHint != 0)
            {
                current.EnableJntComp = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                current.EnableRefFrameMvs = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            }
            else
            {
                current.EnableJntComp = (byte)CbsInfer(ctx, 0);
                current.EnableRefFrameMvs = (byte)CbsInfer(ctx, 0);
            }

            current.SeqChooseScreenContentTools = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            if (current.SeqChooseScreenContentTools != 0)
                current.SeqForceScreenContentTools = (byte)CbsInfer(ctx, AV1_SELECT_SCREEN_CONTENT_TOOLS);
            else
                current.SeqForceScreenContentTools = (byte)CbsU(ctx, rw, 1, 0u, (uint)((1UL << 1) - 1UL));
            if (current.SeqForceScreenContentTools > 0)
            {
                current.SeqChooseIntegerMv = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                if (current.SeqChooseIntegerMv != 0)
                    current.SeqForceIntegerMv = (byte)CbsInfer(ctx, AV1_SELECT_INTEGER_MV);
                else
                    current.SeqForceIntegerMv = (byte)CbsU(ctx, rw, 1, 0u, (uint)((1UL << 1) - 1UL));
            }
            else
                current.SeqForceIntegerMv = (byte)CbsInfer(ctx, AV1_SELECT_INTEGER_MV);

            if (current.EnableOrderHint != 0)
                current.OrderHintBitsMinus1 = (byte)CbsU(ctx, rw, 3, 0u, (uint)((1UL << 3) - 1UL));
        }

        current.EnableSuperres = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        current.EnableCdef = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        current.EnableRestoration = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        err = Av1ColorConfig(ctx, rw, current.ColorConfig, current.SeqProfile);
        if (err < 0)
            return err;

        current.FilmGrainParamsPresent = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        return 0;
    }

    internal static int Av1TemporalDelimiterObu(Av1Cbs ctx, BitCtx rw)
    {
        Av1Cbs priv = ctx;

        priv.SeenFrameHeader = 0;

        return 0;
    }

    internal static int Av1SetFrameRefs(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        Av1Cbs priv = ctx;
        AV1RawSequenceHeader seq = priv.SequenceHeader;
        Span<sbyte> refFrameIdx = stackalloc sbyte[7], usedFrame = stackalloc sbyte[8];
        Span<short> shiftedOrderHints = stackalloc short[8];
        int curFrameHint = 0, latestOrderHint = 0, earliestOrderHint = 0, @ref = 0;
        int i = 0, j = 0;

        for (i = 0; i < AV1_REFS_PER_FRAME; i++)
            refFrameIdx[i] = AV1_REF_FRAME_NONE;
        refFrameIdx[0] = (sbyte)current.LastFrameIdx;
        refFrameIdx[3] = (sbyte)current.GoldenFrameIdx;

        for (i = 0; i < AV1_NUM_REF_FRAMES; i++)
            usedFrame[i] = 0;
        usedFrame[current.LastFrameIdx] = 1;
        usedFrame[current.GoldenFrameIdx] = 1;

        curFrameHint = 1 << seq.OrderHintBitsMinus1;
        for (i = 0; i < AV1_NUM_REF_FRAMES; i++)
            shiftedOrderHints[i] = (short)(curFrameHint + CbsAv1GetRelativeDist(seq, (uint)priv.Ref[i].OrderHint, (uint)priv.OrderHint));

        latestOrderHint = shiftedOrderHints[current.LastFrameIdx];
        earliestOrderHint = shiftedOrderHints[current.GoldenFrameIdx];

        @ref = AV1_REF_FRAME_NONE;
        for (i = 0; i < AV1_NUM_REF_FRAMES; i++)
        {
            int hint = shiftedOrderHints[i];
            if (usedFrame[i] == 0 && hint >= curFrameHint && (@ref < 0 || hint >= latestOrderHint))
            {
                @ref = i;
                latestOrderHint = hint;
            }
        }
        if (@ref >= 0)
        {
            refFrameIdx[6] = (sbyte)@ref;
            usedFrame[@ref] = 1;
        }

        @ref = AV1_REF_FRAME_NONE;
        for (i = 0; i < AV1_NUM_REF_FRAMES; i++)
        {
            int hint = shiftedOrderHints[i];
            if (usedFrame[i] == 0 && hint >= curFrameHint && (@ref < 0 || hint < earliestOrderHint))
            {
                @ref = i;
                earliestOrderHint = hint;
            }
        }
        if (@ref >= 0)
        {
            refFrameIdx[4] = (sbyte)@ref;
            usedFrame[@ref] = 1;
        }

        @ref = AV1_REF_FRAME_NONE;
        for (i = 0; i < AV1_NUM_REF_FRAMES; i++)
        {
            int hint = shiftedOrderHints[i];
            if (usedFrame[i] == 0 && hint >= curFrameHint && (@ref < 0 || hint < earliestOrderHint))
            {
                @ref = i;
                earliestOrderHint = hint;
            }
        }
        if (@ref >= 0)
        {
            refFrameIdx[5] = (sbyte)@ref;
            usedFrame[@ref] = 1;
        }

        for (i = 0; i < AV1_REFS_PER_FRAME - 2; i++)
        {
            int refFrame = Av1SetFrameRefsRefFrameList[i];
            if (refFrameIdx[refFrame - AV1_REF_FRAME_LAST] < 0)
            {
                @ref = AV1_REF_FRAME_NONE;
                for (j = 0; j < AV1_NUM_REF_FRAMES; j++)
                {
                    int hint = shiftedOrderHints[j];
                    if (usedFrame[j] == 0 && hint < curFrameHint && (@ref < 0 || hint >= latestOrderHint))
                    {
                        @ref = j;
                        latestOrderHint = hint;
                    }
                }
                if (@ref >= 0)
                {
                    refFrameIdx[refFrame - AV1_REF_FRAME_LAST] = (sbyte)@ref;
                    usedFrame[@ref] = 1;
                }
            }
        }

        @ref = AV1_REF_FRAME_NONE;
        for (i = 0; i < AV1_NUM_REF_FRAMES; i++)
        {
            int hint = shiftedOrderHints[i];
            if (@ref < 0 || hint < earliestOrderHint)
            {
                @ref = i;
                earliestOrderHint = hint;
            }
        }
        for (i = 0; i < AV1_REFS_PER_FRAME; i++)
        {
            if (refFrameIdx[i] < 0)
                refFrameIdx[i] = (sbyte)@ref;
            current.RefFrameIdx[i] = (sbyte)CbsInfer(ctx, refFrameIdx[i]);
        }

        return 0;
    }

    internal static int Av1SuperresParams(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        Av1Cbs priv = ctx;
        AV1RawSequenceHeader seq = priv.SequenceHeader;
        int denom = 0;

        if (seq.EnableSuperres != 0)
            current.UseSuperres = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        else
            current.UseSuperres = (byte)CbsInfer(ctx, 0);

        if (current.UseSuperres != 0)
        {
            current.CodedDenom = (byte)CbsU(ctx, rw, 3, 0u, (uint)((1UL << 3) - 1UL));
            denom = current.CodedDenom + AV1_SUPERRES_DENOM_MIN;
        }
        else
            denom = AV1_SUPERRES_NUM;

        priv.UpscaledWidth = priv.FrameWidth;
        priv.FrameWidth = (priv.UpscaledWidth * AV1_SUPERRES_NUM + denom / 2) / denom;

        return 0;
    }

    internal static int Av1FrameSize(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        Av1Cbs priv = ctx;
        AV1RawSequenceHeader seq = priv.SequenceHeader;
        int err = 0;

        if (current.FrameSizeOverrideFlag != 0)
        {
            current.FrameWidthMinus1 = (ushort)CbsU(ctx, rw, seq.FrameWidthBitsMinus1 + 1, 0u, (uint)((1UL << seq.FrameWidthBitsMinus1 + 1) - 1UL));
            current.FrameHeightMinus1 = (ushort)CbsU(ctx, rw, seq.FrameHeightBitsMinus1 + 1, 0u, (uint)((1UL << seq.FrameHeightBitsMinus1 + 1) - 1UL));
        }
        else
        {
            current.FrameWidthMinus1 = (ushort)CbsInfer(ctx, seq.MaxFrameWidthMinus1);
            current.FrameHeightMinus1 = (ushort)CbsInfer(ctx, seq.MaxFrameHeightMinus1);
        }

        priv.FrameWidth = current.FrameWidthMinus1 + 1;
        priv.FrameHeight = current.FrameHeightMinus1 + 1;

        err = Av1SuperresParams(ctx, rw, current);
        if (err < 0)
            return err;

        return 0;
    }

    internal static int Av1RenderSize(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        Av1Cbs priv = ctx;
        current.RenderAndFrameSizeDifferent = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        if (current.RenderAndFrameSizeDifferent != 0)
        {
            current.RenderWidthMinus1 = (ushort)CbsU(ctx, rw, 16, 0u, (uint)((1UL << 16) - 1UL));
            current.RenderHeightMinus1 = (ushort)CbsU(ctx, rw, 16, 0u, (uint)((1UL << 16) - 1UL));
        }
        else
        {
            current.RenderWidthMinus1 = (ushort)CbsInfer(ctx, current.FrameWidthMinus1);
            current.RenderHeightMinus1 = (ushort)CbsInfer(ctx, current.FrameHeightMinus1);
        }

        priv.RenderWidth = current.RenderWidthMinus1 + 1;
        priv.RenderHeight = current.RenderHeightMinus1 + 1;

        return 0;
    }

    internal static int Av1FrameSizeWithRefs(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        Av1Cbs priv = ctx;
        int i = 0, err = 0;

        for (i = 0; i < AV1_REFS_PER_FRAME; i++)
        {
            current.FoundRef[i] = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            if (current.FoundRef[i] != 0)
            {
                AV1ReferenceFrameState @ref = priv.Ref[current.RefFrameIdx[i]];

                if (@ref.Valid == 0)
                    return ErrInvalidData;

                current.FrameWidthMinus1 = (ushort)CbsInfer(ctx, @ref.UpscaledWidth - 1);
                current.FrameHeightMinus1 = (ushort)CbsInfer(ctx, @ref.FrameHeight - 1);
                current.RenderWidthMinus1 = (ushort)CbsInfer(ctx, @ref.RenderWidth - 1);
                current.RenderHeightMinus1 = (ushort)CbsInfer(ctx, @ref.RenderHeight - 1);

                priv.UpscaledWidth = @ref.UpscaledWidth;
                priv.FrameWidth = priv.UpscaledWidth;
                priv.FrameHeight = @ref.FrameHeight;
                priv.RenderWidth = @ref.RenderWidth;
                priv.RenderHeight = @ref.RenderHeight;
                break;
            }
        }

        if (i >= AV1_REFS_PER_FRAME)
        {
            err = Av1FrameSize(ctx, rw, current);
            if (err < 0)
                return err;
            err = Av1RenderSize(ctx, rw, current);
            if (err < 0)
                return err;
        }
        else
        {
            err = Av1SuperresParams(ctx, rw, current);
            if (err < 0)
                return err;
        }

        return 0;
    }

    internal static int Av1InterpolationFilter(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        current.IsFilterSwitchable = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        if (current.IsFilterSwitchable != 0)
            current.InterpolationFilter = (byte)CbsInfer(ctx, AV1_INTERPOLATION_FILTER_SWITCHABLE);
        else
            current.InterpolationFilter = (byte)CbsU(ctx, rw, 2, 0u, (uint)((1UL << 2) - 1UL));

        return 0;
    }

    internal static int Av1TileInfo(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        Av1Cbs priv = ctx;
        AV1RawSequenceHeader seq = priv.SequenceHeader;
        int miCols = 0, miRows = 0, sbCols = 0, sbRows = 0, sbShift = 0, sbSize = 0;
        int maxTileWidthSb = 0, maxTileHeightSb = 0, maxTileAreaSb = 0;
        int minLog2TileCols = 0, maxLog2TileCols = 0, maxLog2TileRows = 0;
        int minLog2Tiles = 0, minLog2TileRows = 0;
        miCols = 2 * (priv.FrameWidth + 7 >> 3);
        miRows = 2 * (priv.FrameHeight + 7 >> 3);

        sbCols = seq.Use128x128Superblock != 0 ? miCols + 31 >> 5 : miCols + 15 >> 4;
        sbRows = seq.Use128x128Superblock != 0 ? miRows + 31 >> 5 : miRows + 15 >> 4;

        sbShift = seq.Use128x128Superblock != 0 ? 5 : 4;
        sbSize = sbShift + 2;

        maxTileWidthSb = AV1_MAX_TILE_WIDTH >> sbSize;
        maxTileAreaSb = AV1_MAX_TILE_AREA >> 2 * sbSize;

        minLog2TileCols = CbsAv1TileLog2(maxTileWidthSb, sbCols);
        maxLog2TileCols = CbsAv1TileLog2(1, Min(sbCols, AV1_MAX_TILE_COLS));
        maxLog2TileRows = CbsAv1TileLog2(1, Min(sbRows, AV1_MAX_TILE_ROWS));
        minLog2Tiles = Max(minLog2TileCols, CbsAv1TileLog2(maxTileAreaSb, sbRows * sbCols));

        current.UniformTileSpacingFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        if (current.UniformTileSpacingFlag != 0)
        {
            int tileWidthSb = 0, tileHeightSb = 0;

            current.TileColsLog2 = (byte)CbsIncrement(ctx, rw, (uint)minLog2TileCols, (uint)maxLog2TileCols);

            tileWidthSb = sbCols + (1 << current.TileColsLog2) - 1 >> current.TileColsLog2;

            for (int off = 0, j = 0; off < sbCols; off += tileWidthSb)
                current.TileStartColSb[j++] = (byte)off;

            current.TileCols = (ushort)((sbCols + tileWidthSb - 1) / tileWidthSb);

            minLog2TileRows = Max(minLog2Tiles - current.TileColsLog2, 0);

            current.TileRowsLog2 = (byte)CbsIncrement(ctx, rw, (uint)minLog2TileRows, (uint)maxLog2TileRows);

            tileHeightSb = sbRows + (1 << current.TileRowsLog2) - 1 >> current.TileRowsLog2;

            for (int off = 0, j = 0; off < sbRows; off += tileHeightSb)
                current.TileStartRowSb[j++] = (byte)off;

            current.TileRows = (ushort)((sbRows + tileHeightSb - 1) / tileHeightSb);

            int i = 0;
            for (i = 0; i < current.TileCols - 1; i++)
                current.WidthInSbsMinus1[i] = (byte)CbsInfer(ctx, tileWidthSb - 1);
            current.WidthInSbsMinus1[i] = (byte)CbsInfer(ctx, sbCols - (current.TileCols - 1) * tileWidthSb - 1);
            for (i = 0; i < current.TileRows - 1; i++)
                current.HeightInSbsMinus1[i] = (byte)CbsInfer(ctx, tileHeightSb - 1);
            current.HeightInSbsMinus1[i] = (byte)CbsInfer(ctx, sbRows - (current.TileRows - 1) * tileHeightSb - 1);
        }
        else
        {
            int widestTileSb = 0, startSb = 0, sizeSb = 0, maxWidth = 0, maxHeight = 0, i = 0;

            widestTileSb = 0;

            startSb = 0;
            for (i = 0; startSb < sbCols && i < AV1_MAX_TILE_COLS; i++)
            {
                current.TileStartColSb[i] = (byte)startSb;
                maxWidth = Min(sbCols - startSb, maxTileWidthSb);
                current.WidthInSbsMinus1[i] = (byte)CbsNs(ctx, rw, (uint)maxWidth);
                sizeSb = current.WidthInSbsMinus1[i] + 1;
                widestTileSb = Max(sizeSb, widestTileSb);
                startSb += sizeSb;
            }
            current.TileColsLog2 = (byte)CbsAv1TileLog2(1, i);
            current.TileCols = (ushort)i;

            if (minLog2Tiles > 0)
                maxTileAreaSb = sbRows * sbCols >> minLog2Tiles + 1;
            else
                maxTileAreaSb = sbRows * sbCols;
            maxTileHeightSb = Max(maxTileAreaSb / widestTileSb, 1);

            startSb = 0;
            for (i = 0; startSb < sbRows && i < AV1_MAX_TILE_ROWS; i++)
            {
                current.TileStartRowSb[i] = (byte)startSb;
                maxHeight = Min(sbRows - startSb, maxTileHeightSb);
                current.HeightInSbsMinus1[i] = (byte)CbsNs(ctx, rw, (uint)maxHeight);
                sizeSb = current.HeightInSbsMinus1[i] + 1;
                startSb += sizeSb;
            }
            current.TileRowsLog2 = (byte)CbsAv1TileLog2(1, i);
            current.TileRows = (ushort)i;
        }

        if (current.TileColsLog2 > 0 || current.TileRowsLog2 > 0)
        {
            current.ContextUpdateTileId = (ushort)CbsU(ctx, rw, current.TileColsLog2 + current.TileRowsLog2, 0u, (uint)((1UL << current.TileColsLog2 + current.TileRowsLog2) - 1UL));
            current.TileSizeBytesMinus1 = (byte)CbsU(ctx, rw, 2, 0u, (uint)((1UL << 2) - 1UL));
        }
        else
            current.ContextUpdateTileId = (ushort)CbsInfer(ctx, 0);

        priv.TileCols = current.TileCols;
        priv.TileRows = current.TileRows;

        return 0;
    }

    internal static int Av1QuantizationParams(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        Av1Cbs priv = ctx;
        AV1RawSequenceHeader seq = priv.SequenceHeader;
        current.BaseQIdx = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));

        current.DeltaQYDc = (sbyte)CbsDeltaQ(ctx, rw);

        if (priv.NumPlanes > 1)
        {
            if (seq.ColorConfig.SeparateUvDeltaQ != 0)
                current.DiffUvDelta = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            else
                current.DiffUvDelta = (byte)CbsInfer(ctx, 0);

            current.DeltaQUDc = (sbyte)CbsDeltaQ(ctx, rw);
            current.DeltaQUAc = (sbyte)CbsDeltaQ(ctx, rw);

            if (current.DiffUvDelta != 0)
            {
                current.DeltaQVDc = (sbyte)CbsDeltaQ(ctx, rw);
                current.DeltaQVAc = (sbyte)CbsDeltaQ(ctx, rw);
            }
            else
            {
                current.DeltaQVDc = (sbyte)CbsInfer(ctx, current.DeltaQUDc);
                current.DeltaQVAc = (sbyte)CbsInfer(ctx, current.DeltaQUAc);
            }
        }
        else
        {
            current.DeltaQUDc = (sbyte)CbsInfer(ctx, 0);
            current.DeltaQUAc = (sbyte)CbsInfer(ctx, 0);
            current.DeltaQVDc = (sbyte)CbsInfer(ctx, 0);
            current.DeltaQVAc = (sbyte)CbsInfer(ctx, 0);
        }

        current.UsingQmatrix = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        if (current.UsingQmatrix != 0)
        {
            current.QmY = (byte)CbsU(ctx, rw, 4, 0u, (uint)((1UL << 4) - 1UL));
            current.QmU = (byte)CbsU(ctx, rw, 4, 0u, (uint)((1UL << 4) - 1UL));
            if (seq.ColorConfig.SeparateUvDeltaQ != 0)
                current.QmV = (byte)CbsU(ctx, rw, 4, 0u, (uint)((1UL << 4) - 1UL));
            else
                current.QmV = (byte)CbsInfer(ctx, current.QmU);
        }

        return 0;
    }

    internal static int Av1SegmentationParams(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        Av1Cbs priv = ctx;
        int i = 0, j = 0;

        current.SegmentationEnabled = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        if (current.SegmentationEnabled != 0)
        {
            if (current.PrimaryRefFrame == AV1_PRIMARY_REF_NONE)
            {
                current.SegmentationUpdateMap = (byte)CbsInfer(ctx, 1);
                current.SegmentationTemporalUpdate = (byte)CbsInfer(ctx, 0);
                current.SegmentationUpdateData = (byte)CbsInfer(ctx, 1);
            }
            else
            {
                current.SegmentationUpdateMap = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                if (current.SegmentationUpdateMap != 0)
                    current.SegmentationTemporalUpdate = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                else
                    current.SegmentationTemporalUpdate = (byte)CbsInfer(ctx, 0);
                current.SegmentationUpdateData = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            }

            for (i = 0; i < AV1_MAX_SEGMENTS; i++)
            {
                HPtr<byte> refFeatureEnabled = default;
                HPtr<short> refFeatureValue = default;

                if (current.PrimaryRefFrame == AV1_PRIMARY_REF_NONE)
                {
                    refFeatureEnabled = Av1SegmentationParamsDefaultFeatureEnabled.H();
                    refFeatureValue = Av1SegmentationParamsDefaultFeatureValue.H();
                }
                else
                {
                    refFeatureEnabled = priv.Ref[current.RefFrameIdx[current.PrimaryRefFrame]].FeatureEnabled.H(i * 8);
                    refFeatureValue = priv.Ref[current.RefFrameIdx[current.PrimaryRefFrame]].FeatureValue.H(i * 8);
                }

                for (j = 0; j < AV1_SEG_LVL_MAX; j++)
                {
                    if (current.SegmentationUpdateData != 0)
                    {
                        current.FeatureEnabled[i * 8 + j] = (byte)CbsU(ctx, rw, 1, 0u, 1u);

                        if (current.FeatureEnabled[i * 8 + j] != 0 && Av1SegmentationParamsBits[j] > 0)
                        {
                            if (Av1SegmentationParamsSign[j] != 0)
                                current.FeatureValue[i * 8 + j] = (short)CbsSu(ctx, rw, 1 + Av1SegmentationParamsBits[j]);
                            else
                                current.FeatureValue[i * 8 + j] = (short)CbsU(ctx, rw, Av1SegmentationParamsBits[j], 0u, (uint)((1UL << Av1SegmentationParamsBits[j]) - 1UL));
                        }
                        else
                            current.FeatureValue[i * 8 + j] = (short)CbsInfer(ctx, 0);
                    }
                    else
                    {
                        current.FeatureEnabled[i * 8 + j] = (byte)CbsInfer(ctx, refFeatureEnabled[j]);
                        current.FeatureValue[i * 8 + j] = (short)CbsInfer(ctx, refFeatureValue[j]);
                    }
                }
            }
        }
        else
        {
            for (i = 0; i < AV1_MAX_SEGMENTS; i++)
            {
                for (j = 0; j < AV1_SEG_LVL_MAX; j++)
                {
                    current.FeatureEnabled[i * 8 + j] = (byte)CbsInfer(ctx, 0);
                    current.FeatureValue[i * 8 + j] = (short)CbsInfer(ctx, 0);
                }
            }
        }

        return 0;
    }

    internal static int Av1DeltaQParams(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        if (current.BaseQIdx > 0)
            current.DeltaQPresent = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        else
            current.DeltaQPresent = (byte)CbsInfer(ctx, 0);

        if (current.DeltaQPresent != 0)
            current.DeltaQRes = (byte)CbsU(ctx, rw, 2, 0u, (uint)((1UL << 2) - 1UL));

        return 0;
    }

    internal static int Av1DeltaLfParams(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        if (current.DeltaQPresent != 0)
        {
            if (current.AllowIntrabc == 0)
                current.DeltaLfPresent = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            else
                current.DeltaLfPresent = (byte)CbsInfer(ctx, 0);
            if (current.DeltaLfPresent != 0)
            {
                current.DeltaLfRes = (byte)CbsU(ctx, rw, 2, 0u, (uint)((1UL << 2) - 1UL));
                current.DeltaLfMulti = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            }
            else
            {
                current.DeltaLfRes = (byte)CbsInfer(ctx, 0);
                current.DeltaLfMulti = (byte)CbsInfer(ctx, 0);
            }
        }
        else
        {
            current.DeltaLfPresent = (byte)CbsInfer(ctx, 0);
            current.DeltaLfRes = (byte)CbsInfer(ctx, 0);
            current.DeltaLfMulti = (byte)CbsInfer(ctx, 0);
        }

        return 0;
    }

    internal static int Av1LoopFilterParams(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        Av1Cbs priv = ctx;
        int i = 0;

        if (priv.CodedLossless != 0 || current.AllowIntrabc != 0)
        {
            current.LoopFilterLevel[0] = (byte)CbsInfer(ctx, 0);
            current.LoopFilterLevel[1] = (byte)CbsInfer(ctx, 0);
            current.LoopFilterRefDeltas[0] = (sbyte)CbsInfer(ctx, 1);
            current.LoopFilterRefDeltas[1] = (sbyte)CbsInfer(ctx, 0);
            current.LoopFilterRefDeltas[2] = (sbyte)CbsInfer(ctx, 0);
            current.LoopFilterRefDeltas[3] = (sbyte)CbsInfer(ctx, 0);
            current.LoopFilterRefDeltas[5] = (sbyte)CbsInfer(ctx, 0);
            current.LoopFilterRefDeltas[4] = (sbyte)CbsInfer(ctx, -1);
            current.LoopFilterRefDeltas[7] = (sbyte)CbsInfer(ctx, -1);
            current.LoopFilterRefDeltas[6] = (sbyte)CbsInfer(ctx, -1);
            for (i = 0; i < 2; i++)
                current.LoopFilterModeDeltas[i] = (sbyte)CbsInfer(ctx, 0);
            return 0;
        }

        current.LoopFilterLevel[0] = (byte)CbsU(ctx, rw, 6, 0u, (uint)((1UL << 6) - 1UL));
        current.LoopFilterLevel[1] = (byte)CbsU(ctx, rw, 6, 0u, (uint)((1UL << 6) - 1UL));

        if (priv.NumPlanes > 1)
        {
            if (current.LoopFilterLevel[0] != 0 || current.LoopFilterLevel[1] != 0)
            {
                current.LoopFilterLevel[2] = (byte)CbsU(ctx, rw, 6, 0u, (uint)((1UL << 6) - 1UL));
                current.LoopFilterLevel[3] = (byte)CbsU(ctx, rw, 6, 0u, (uint)((1UL << 6) - 1UL));
            }
        }

        current.LoopFilterSharpness = (byte)CbsU(ctx, rw, 3, 0u, (uint)((1UL << 3) - 1UL));

        current.LoopFilterDeltaEnabled = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        if (current.LoopFilterDeltaEnabled != 0)
        {
            HPtr<sbyte> refLoopFilterRefDeltas = default, refLoopFilterModeDeltas = default;

            if (current.PrimaryRefFrame == AV1_PRIMARY_REF_NONE)
            {
                refLoopFilterRefDeltas = Av1LoopFilterParamsDefaultLoopFilterRefDeltas.H();
                refLoopFilterModeDeltas = Av1LoopFilterParamsDefaultLoopFilterModeDeltas.H();
            }
            else
            {
                refLoopFilterRefDeltas = priv.Ref[current.RefFrameIdx[current.PrimaryRefFrame]].LoopFilterRefDeltas.H();
                refLoopFilterModeDeltas = priv.Ref[current.RefFrameIdx[current.PrimaryRefFrame]].LoopFilterModeDeltas.H();
            }

            current.LoopFilterDeltaUpdate = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            for (i = 0; i < AV1_TOTAL_REFS_PER_FRAME; i++)
            {
                if (current.LoopFilterDeltaUpdate != 0)
                    current.UpdateRefDelta[i] = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                else
                    current.UpdateRefDelta[i] = (byte)CbsInfer(ctx, 0);
                if (current.UpdateRefDelta[i] != 0)
                    current.LoopFilterRefDeltas[i] = (sbyte)CbsSu(ctx, rw, 1 + 6);
                else
                    current.LoopFilterRefDeltas[i] = (sbyte)CbsInfer(ctx, refLoopFilterRefDeltas[i]);
            }
            for (i = 0; i < 2; i++)
            {
                if (current.LoopFilterDeltaUpdate != 0)
                    current.UpdateModeDelta[i] = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                else
                    current.UpdateModeDelta[i] = (byte)CbsInfer(ctx, 0);
                if (current.UpdateModeDelta[i] != 0)
                    current.LoopFilterModeDeltas[i] = (sbyte)CbsSu(ctx, rw, 1 + 6);
                else
                    current.LoopFilterModeDeltas[i] = (sbyte)CbsInfer(ctx, refLoopFilterModeDeltas[i]);
            }
        }
        else
        {
            for (i = 0; i < AV1_TOTAL_REFS_PER_FRAME; i++)
                current.LoopFilterRefDeltas[i] = (sbyte)CbsInfer(ctx, Av1LoopFilterParamsDefaultLoopFilterRefDeltas[i]);
            for (i = 0; i < 2; i++)
                current.LoopFilterModeDeltas[i] = (sbyte)CbsInfer(ctx, Av1LoopFilterParamsDefaultLoopFilterModeDeltas[i]);
        }

        return 0;
    }

    internal static int Av1CdefParams(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        Av1Cbs priv = ctx;
        AV1RawSequenceHeader seq = priv.SequenceHeader;
        int i = 0;

        if (priv.CodedLossless != 0 || current.AllowIntrabc != 0 || seq.EnableCdef == 0)
        {
            current.CdefDampingMinus3 = (byte)CbsInfer(ctx, 0);
            current.CdefBits = (byte)CbsInfer(ctx, 0);
            current.CdefYPriStrength[0] = (byte)CbsInfer(ctx, 0);
            current.CdefYSecStrength[0] = (byte)CbsInfer(ctx, 0);
            current.CdefUvPriStrength[0] = (byte)CbsInfer(ctx, 0);
            current.CdefUvSecStrength[0] = (byte)CbsInfer(ctx, 0);

            return 0;
        }

        current.CdefDampingMinus3 = (byte)CbsU(ctx, rw, 2, 0u, (uint)((1UL << 2) - 1UL));
        current.CdefBits = (byte)CbsU(ctx, rw, 2, 0u, (uint)((1UL << 2) - 1UL));

        for (i = 0; i < 1 << current.CdefBits; i++)
        {
            current.CdefYPriStrength[i] = (byte)CbsU(ctx, rw, 4, 0u, (uint)((1UL << 4) - 1UL));
            current.CdefYSecStrength[i] = (byte)CbsU(ctx, rw, 2, 0u, (uint)((1UL << 2) - 1UL));

            if (priv.NumPlanes > 1)
            {
                current.CdefUvPriStrength[i] = (byte)CbsU(ctx, rw, 4, 0u, (uint)((1UL << 4) - 1UL));
                current.CdefUvSecStrength[i] = (byte)CbsU(ctx, rw, 2, 0u, (uint)((1UL << 2) - 1UL));
            }
        }

        return 0;
    }

    internal static int Av1LrParams(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        Av1Cbs priv = ctx;
        AV1RawSequenceHeader seq = priv.SequenceHeader;
        bool usesLr = false, usesChromaLr = false;
        int i = 0;

        if (priv.AllLossless != 0 || current.AllowIntrabc != 0 || seq.EnableRestoration == 0)
            return 0;

        usesLr = usesChromaLr = false;
        for (i = 0; i < priv.NumPlanes; i++)
        {
            current.LrType[i] = (byte)CbsU(ctx, rw, 2, 0u, (uint)((1UL << 2) - 1UL));

            if (current.LrType[i] != AV1_RESTORE_NONE)
            {
                usesLr = true;
                if (i > 0)
                    usesChromaLr = true;
            }
        }

        if (usesLr)
        {
            if (seq.Use128x128Superblock != 0)
                current.LrUnitShift = (byte)CbsIncrement(ctx, rw, 1u, 2u);
            else
                current.LrUnitShift = (byte)CbsIncrement(ctx, rw, 0u, 2u);

            if (seq.ColorConfig.SubsamplingX != 0 && seq.ColorConfig.SubsamplingY != 0 && usesChromaLr)
                current.LrUvShift = (byte)CbsU(ctx, rw, 1, 0u, (uint)((1UL << 1) - 1UL));
            else
                current.LrUvShift = (byte)CbsInfer(ctx, 0);
        }

        return 0;
    }

    internal static int Av1ReadTxMode(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        Av1Cbs priv = ctx;
        if (priv.CodedLossless != 0)
            current.TxMode = (byte)CbsInfer(ctx, AV1_ONLY_4X4);
        else
            current.TxMode = (byte)CbsIncrement(ctx, rw, (uint)AV1_TX_MODE_LARGEST, (uint)AV1_TX_MODE_SELECT);

        return 0;
    }

    internal static int Av1FrameReferenceMode(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        if (current.FrameType == AV1_FRAME_INTRA_ONLY || current.FrameType == AV1_FRAME_KEY)
            current.ReferenceSelect = (byte)CbsInfer(ctx, 0);
        else
            current.ReferenceSelect = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        return 0;
    }

    internal static int Av1SkipModeParams(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        Av1Cbs priv = ctx;
        AV1RawSequenceHeader seq = priv.SequenceHeader;
        bool skipModeAllowed = false;
        if (current.FrameType == AV1_FRAME_KEY || current.FrameType == AV1_FRAME_INTRA_ONLY || current.ReferenceSelect == 0 || seq.EnableOrderHint == 0)
            skipModeAllowed = false;
        else
        {
            int forwardIdx = 0, backwardIdx = 0;
            int forwardHint = 0, backwardHint = 0;
            int refHint = 0, dist = 0, i = 0;

            forwardIdx = -1;
            backwardIdx = -1;
            for (i = 0; i < AV1_REFS_PER_FRAME; i++)
            {
                refHint = priv.Ref[current.RefFrameIdx[i]].OrderHint;
                dist = CbsAv1GetRelativeDist(seq, (uint)refHint, (uint)priv.OrderHint);
                if (dist < 0)
                {
                    if (forwardIdx < 0 || CbsAv1GetRelativeDist(seq, (uint)refHint, (uint)forwardHint) > 0)
                    {
                        forwardIdx = i;
                        forwardHint = refHint;
                    }
                }
                else if (dist > 0)
                {
                    if (backwardIdx < 0 || CbsAv1GetRelativeDist(seq, (uint)refHint, (uint)backwardHint) < 0)
                    {
                        backwardIdx = i;
                        backwardHint = refHint;
                    }
                }
            }

            if (forwardIdx < 0)
                skipModeAllowed = false;
            else if (backwardIdx >= 0)
                skipModeAllowed = true;
            else
            {
                // Frames for skip mode are forward_idx and backward_idx.
                int secondForwardIdx = 0;
                int secondForwardHint = 0;

                secondForwardIdx = -1;
                for (i = 0; i < AV1_REFS_PER_FRAME; i++)
                {
                    refHint = priv.Ref[current.RefFrameIdx[i]].OrderHint;
                    if (CbsAv1GetRelativeDist(seq, (uint)refHint, (uint)forwardHint) < 0)
                    {
                        if (secondForwardIdx < 0 || CbsAv1GetRelativeDist(seq, (uint)refHint, (uint)secondForwardHint) > 0)
                        {
                            secondForwardIdx = i;
                            secondForwardHint = refHint;
                        }
                    }
                }

                if (secondForwardIdx < 0)
                    skipModeAllowed = false;
                else
                    skipModeAllowed = true;
            }
        }

        // Frames for skip mode are forward_idx and second_forward_idx.
        if (skipModeAllowed)
            current.SkipModePresent = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        else
            current.SkipModePresent = (byte)CbsInfer(ctx, 0);

        return 0;
    }

    internal static int Av1GlobalMotionParam(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current, int type, int @ref, int idx)
    {
        uint absBits = 0, precBits = 0, numSyms = 0;
        if (idx < 2)
        {
            if (type == AV1_WARP_MODEL_TRANSLATION)
            {
                absBits = (uint)(AV1_GM_ABS_TRANS_ONLY_BITS - (current.AllowHighPrecisionMv == 0 ? 1 : 0));
                precBits = (uint)(AV1_GM_TRANS_ONLY_PREC_BITS - (current.AllowHighPrecisionMv == 0 ? 1 : 0));
            }
            else
            {
                absBits = (uint)AV1_GM_ABS_TRANS_BITS;
                precBits = (uint)AV1_GM_TRANS_PREC_BITS;
            }
        }
        else
        {
            absBits = (uint)AV1_GM_ABS_ALPHA_BITS;
            precBits = (uint)AV1_GM_ALPHA_PREC_BITS;
        }

        numSyms = (uint)(2 * (1 << (int)absBits) + 1);
        current.GmParams[@ref * 6 + idx] = CbsSubexp(ctx, rw, numSyms);

        // Actual gm_params value is not reconstructed here.

        return 0;
    }

    internal static int Av1GlobalMotionParams(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        int @ref = 0, type = 0;
        int err = 0;

        if (current.FrameType == AV1_FRAME_KEY || current.FrameType == AV1_FRAME_INTRA_ONLY)
            return 0;

        for (@ref = AV1_REF_FRAME_LAST; @ref <= AV1_REF_FRAME_ALTREF; @ref++)
        {
            current.IsGlobal[@ref] = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            if (current.IsGlobal[@ref] != 0)
            {
                current.IsRotZoom[@ref] = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                if (current.IsRotZoom[@ref] != 0)
                    type = AV1_WARP_MODEL_ROTZOOM;
                else
                {
                    current.IsTranslation[@ref] = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                    type = current.IsTranslation[@ref] != 0 ? AV1_WARP_MODEL_TRANSLATION : AV1_WARP_MODEL_AFFINE;
                }
            }
            else
                type = AV1_WARP_MODEL_IDENTITY;

            if (type >= AV1_WARP_MODEL_ROTZOOM)
            {
                err = Av1GlobalMotionParam(ctx, rw, current, type, @ref, 2);
                if (err < 0)
                    return err;
                err = Av1GlobalMotionParam(ctx, rw, current, type, @ref, 3);
                if (err < 0)
                    return err;
                if (type == AV1_WARP_MODEL_AFFINE)
                {
                    err = Av1GlobalMotionParam(ctx, rw, current, type, @ref, 4);
                    if (err < 0)
                        return err;
                    err = Av1GlobalMotionParam(ctx, rw, current, type, @ref, 5);
                    if (err < 0)
                        return err;
                }
            }
            // gm_params[ref][4] = -gm_params[ref][3]
            // gm_params[ref][5] = gm_params[ref][2]
            if (type >= AV1_WARP_MODEL_TRANSLATION)
            {
                err = Av1GlobalMotionParam(ctx, rw, current, type, @ref, 0);
                if (err < 0)
                    return err;
                err = Av1GlobalMotionParam(ctx, rw, current, type, @ref, 1);
                if (err < 0)
                    return err;
            }
        }

        return 0;
    }

    internal static int Av1FilmGrainParams(Av1Cbs ctx, BitCtx rw, AV1RawFilmGrainParams current, AV1RawFrameHeader frameHeader)
    {
        Av1Cbs priv = ctx;
        AV1RawSequenceHeader seq = priv.SequenceHeader;
        int numPosLuma = 0, numPosChroma = 0;
        int i = 0;

        if (seq.FilmGrainParamsPresent == 0 || (frameHeader.ShowFrame == 0 && frameHeader.ShowableFrame == 0))
            return 0;

        current.ApplyGrain = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        if (current.ApplyGrain == 0)
            return 0;

        current.GrainSeed = (ushort)CbsU(ctx, rw, 16, 0u, (uint)((1UL << 16) - 1UL));

        if (frameHeader.FrameType == AV1_FRAME_INTER)
            current.UpdateGrain = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        else
            current.UpdateGrain = (byte)CbsInfer(ctx, 1);

        if (current.UpdateGrain == 0)
        {
            current.FilmGrainParamsRefIdx = (byte)CbsU(ctx, rw, 3, 0u, (uint)((1UL << 3) - 1UL));
            return 0;
        }

        current.NumYPoints = (byte)CbsU(ctx, rw, 4, 0u, 14u);
        for (i = 0; i < current.NumYPoints; i++)
        {
            current.PointYValue[i] = (byte)CbsU(ctx, rw, 8, (uint)(i != 0 ? current.PointYValue[i - 1] + 1 : 0), (uint)((1UL << 8) - 1UL) - (uint)(current.NumYPoints - i - 1));
            current.PointYScaling[i] = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
        }

        if (seq.ColorConfig.MonoChrome != 0)
            current.ChromaScalingFromLuma = (byte)CbsInfer(ctx, 0);
        else
            current.ChromaScalingFromLuma = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        if (seq.ColorConfig.MonoChrome != 0 || current.ChromaScalingFromLuma != 0 || (seq.ColorConfig.SubsamplingX == 1 && seq.ColorConfig.SubsamplingY == 1 && current.NumYPoints == 0))
        {
            current.NumCbPoints = (byte)CbsInfer(ctx, 0);
            current.NumCrPoints = (byte)CbsInfer(ctx, 0);
        }
        else
        {
            current.NumCbPoints = (byte)CbsU(ctx, rw, 4, 0u, 10u);
            for (i = 0; i < current.NumCbPoints; i++)
            {
                current.PointCbValue[i] = (byte)CbsU(ctx, rw, 8, (uint)(i != 0 ? current.PointCbValue[i - 1] + 1 : 0), (uint)((1UL << 8) - 1UL) - (uint)(current.NumCbPoints - i - 1));
                current.PointCbScaling[i] = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
            }
            current.NumCrPoints = (byte)CbsU(ctx, rw, 4, 0u, 10u);
            for (i = 0; i < current.NumCrPoints; i++)
            {
                current.PointCrValue[i] = (byte)CbsU(ctx, rw, 8, (uint)(i != 0 ? current.PointCrValue[i - 1] + 1 : 0), (uint)((1UL << 8) - 1UL) - (uint)(current.NumCrPoints - i - 1));
                current.PointCrScaling[i] = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
            }
        }

        current.GrainScalingMinus8 = (byte)CbsU(ctx, rw, 2, 0u, (uint)((1UL << 2) - 1UL));
        current.ArCoeffLag = (byte)CbsU(ctx, rw, 2, 0u, (uint)((1UL << 2) - 1UL));
        numPosLuma = 2 * current.ArCoeffLag * (current.ArCoeffLag + 1);
        if (current.NumYPoints != 0)
        {
            numPosChroma = numPosLuma + 1;
            for (i = 0; i < numPosLuma; i++)
                current.ArCoeffsYPlus128[i] = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
        }
        else
            numPosChroma = numPosLuma;
        if (current.ChromaScalingFromLuma != 0 || current.NumCbPoints != 0)
        {
            for (i = 0; i < numPosChroma; i++)
                current.ArCoeffsCbPlus128[i] = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
        }
        if (current.ChromaScalingFromLuma != 0 || current.NumCrPoints != 0)
        {
            for (i = 0; i < numPosChroma; i++)
                current.ArCoeffsCrPlus128[i] = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
        }
        current.ArCoeffShiftMinus6 = (byte)CbsU(ctx, rw, 2, 0u, (uint)((1UL << 2) - 1UL));
        current.GrainScaleShift = (byte)CbsU(ctx, rw, 2, 0u, (uint)((1UL << 2) - 1UL));
        if (current.NumCbPoints != 0)
        {
            current.CbMult = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
            current.CbLumaMult = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
            current.CbOffset = (ushort)CbsU(ctx, rw, 9, 0u, (uint)((1UL << 9) - 1UL));
        }
        if (current.NumCrPoints != 0)
        {
            current.CrMult = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
            current.CrLumaMult = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
            current.CrOffset = (ushort)CbsU(ctx, rw, 9, 0u, (uint)((1UL << 9) - 1UL));
        }

        current.OverlapFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        current.ClipToRestrictedRange = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        return 0;
    }

    internal static int Av1UncompressedHeader(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current)
    {
        Av1Cbs priv = ctx;
        AV1RawSequenceHeader seq = null!;
        int idLen = 0, diffLen = 0, allFrames = 0;
        bool frameIsIntra = false;
        int orderHintBits = 0;
        int i = 0, err = 0;

        if (priv.SequenceHeader == null)
            return ErrInvalidData;
        seq = priv.SequenceHeader;

        idLen = seq.AdditionalFrameIdLengthMinus1 + seq.DeltaFrameIdLengthMinus2 + 3;
        allFrames = (1 << AV1_NUM_REF_FRAMES) - 1;

        if (seq.ReducedStillPictureHeader != 0)
        {
            current.ShowExistingFrame = (byte)CbsInfer(ctx, 0);
            current.FrameType = (byte)CbsInfer(ctx, AV1_FRAME_KEY);
            current.ShowFrame = (byte)CbsInfer(ctx, 1);
            current.ShowableFrame = (byte)CbsInfer(ctx, 0);
            frameIsIntra = true;
        }
        else
        {
            current.ShowExistingFrame = (byte)CbsU(ctx, rw, 1, 0u, 1u);

            if (current.ShowExistingFrame != 0)
            {
                AV1ReferenceFrameState @ref = null!;

                current.FrameToShowMapIdx = (byte)CbsU(ctx, rw, 3, 0u, (uint)((1UL << 3) - 1UL));
                @ref = priv.Ref[current.FrameToShowMapIdx];

                if (@ref.Valid == 0)
                    return ErrInvalidData;

                if (seq.DecoderModelInfoPresentFlag != 0 && seq.TimingInfo.EqualPictureInterval == 0)
                    current.FramePresentationTime = CbsU(ctx, rw, seq.DecoderModelInfo.FramePresentationTimeLengthMinus1 + 1, 0u, (uint)((1UL << seq.DecoderModelInfo.FramePresentationTimeLengthMinus1 + 1) - 1UL));

                if (seq.FrameIdNumbersPresentFlag != 0)
                    current.DisplayFrameId = CbsU(ctx, rw, idLen, 0u, (uint)((1UL << idLen) - 1UL));

                current.FrameType = (byte)CbsInfer(ctx, @ref.FrameType);
                if (current.FrameType == AV1_FRAME_KEY)
                {
                    current.RefreshFrameFlags = (byte)CbsInfer(ctx, allFrames);

                    // Section 7.21
                    current.CurrentFrameId = (uint)CbsInfer(ctx, @ref.FrameId);
                    priv.UpscaledWidth = @ref.UpscaledWidth;
                    priv.FrameWidth = @ref.FrameWidth;
                    priv.FrameHeight = @ref.FrameHeight;
                    priv.RenderWidth = @ref.RenderWidth;
                    priv.RenderHeight = @ref.RenderHeight;
                    priv.BitDepth = @ref.BitDepth;
                    priv.OrderHint = @ref.OrderHint;

                    priv.LoopFilterRefDeltas.H().CopyFrom(@ref.LoopFilterRefDeltas.H(), 8);
                    priv.LoopFilterModeDeltas.H().CopyFrom(@ref.LoopFilterModeDeltas.H(), 2);
                    priv.FeatureEnabled.H().CopyFrom(@ref.FeatureEnabled.H(), 64);
                    priv.FeatureValue.H().CopyFrom(@ref.FeatureValue.H(), 64);
                }
                else
                    current.RefreshFrameFlags = (byte)CbsInfer(ctx, 0);

                current.FrameWidthMinus1 = (ushort)CbsInfer(ctx, @ref.UpscaledWidth - 1);
                current.FrameHeightMinus1 = (ushort)CbsInfer(ctx, @ref.FrameHeight - 1);
                current.RenderWidthMinus1 = (ushort)CbsInfer(ctx, @ref.RenderWidth - 1);
                current.RenderHeightMinus1 = (ushort)CbsInfer(ctx, @ref.RenderHeight - 1);

                // Section 7.20
                goto updateRefs;
            }

            current.FrameType = (byte)CbsU(ctx, rw, 2, 0u, (uint)((1UL << 2) - 1UL));
            frameIsIntra = current.FrameType == AV1_FRAME_INTRA_ONLY || current.FrameType == AV1_FRAME_KEY;

            current.ShowFrame = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            if (current.ShowFrame != 0 && seq.DecoderModelInfoPresentFlag != 0 && seq.TimingInfo.EqualPictureInterval == 0)
                current.FramePresentationTime = CbsU(ctx, rw, seq.DecoderModelInfo.FramePresentationTimeLengthMinus1 + 1, 0u, (uint)((1UL << seq.DecoderModelInfo.FramePresentationTimeLengthMinus1 + 1) - 1UL));
            if (current.ShowFrame != 0)
                current.ShowableFrame = (byte)CbsInfer(ctx, current.FrameType != AV1_FRAME_KEY ? 1 : 0);
            else
                current.ShowableFrame = (byte)CbsU(ctx, rw, 1, 0u, 1u);

            if (current.FrameType == AV1_FRAME_SWITCH || (current.FrameType == AV1_FRAME_KEY && current.ShowFrame != 0))
                current.ErrorResilientMode = (byte)CbsInfer(ctx, 1);
            else
                current.ErrorResilientMode = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        }

        if (current.FrameType == AV1_FRAME_KEY && current.ShowFrame != 0)
        {
            for (i = 0; i < AV1_NUM_REF_FRAMES; i++)
            {
                priv.Ref[i].Valid = 0;
                priv.Ref[i].OrderHint = 0;
            }
            for (i = 0; i < AV1_REFS_PER_FRAME; i++)
                priv.OrderHints[i + AV1_REF_FRAME_LAST] = 0;
        }

        current.DisableCdfUpdate = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        if (seq.SeqForceScreenContentTools == AV1_SELECT_SCREEN_CONTENT_TOOLS)
            current.AllowScreenContentTools = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        else
            current.AllowScreenContentTools = (byte)CbsInfer(ctx, seq.SeqForceScreenContentTools);
        if (current.AllowScreenContentTools != 0)
        {
            if (seq.SeqForceIntegerMv == AV1_SELECT_INTEGER_MV)
                current.ForceIntegerMv = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            else
                current.ForceIntegerMv = (byte)CbsInfer(ctx, seq.SeqForceIntegerMv);
        }
        else
            current.ForceIntegerMv = (byte)CbsInfer(ctx, 0);

        if (seq.FrameIdNumbersPresentFlag != 0)
        {
            current.CurrentFrameId = CbsU(ctx, rw, idLen, 0u, (uint)((1UL << idLen) - 1UL));

            diffLen = seq.DeltaFrameIdLengthMinus2 + 2;
            for (i = 0; i < AV1_NUM_REF_FRAMES; i++)
            {
                if (current.CurrentFrameId > (uint)(1 << diffLen))
                {
                    if ((uint)priv.Ref[i].FrameId > current.CurrentFrameId || (uint)priv.Ref[i].FrameId < current.CurrentFrameId - (uint)(1 << diffLen))
                        priv.Ref[i].Valid = 0;
                }
                else
                {
                    if ((uint)priv.Ref[i].FrameId > current.CurrentFrameId && (uint)priv.Ref[i].FrameId < (uint)(1 << idLen) + current.CurrentFrameId - (uint)(1 << diffLen))
                        priv.Ref[i].Valid = 0;
                }
            }
        }
        else
            current.CurrentFrameId = (uint)CbsInfer(ctx, 0);

        if (current.FrameType == AV1_FRAME_SWITCH)
            current.FrameSizeOverrideFlag = (byte)CbsInfer(ctx, 1);
        else if (seq.ReducedStillPictureHeader != 0)
            current.FrameSizeOverrideFlag = (byte)CbsInfer(ctx, 0);
        else
            current.FrameSizeOverrideFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        orderHintBits = seq.EnableOrderHint != 0 ? seq.OrderHintBitsMinus1 + 1 : 0;
        if (orderHintBits > 0)
            current.OrderHint = (byte)CbsU(ctx, rw, orderHintBits, 0u, (uint)((1UL << orderHintBits) - 1UL));
        else
            current.OrderHint = (byte)CbsInfer(ctx, 0);
        priv.OrderHint = current.OrderHint;

        if (frameIsIntra || current.ErrorResilientMode != 0)
            current.PrimaryRefFrame = (byte)CbsInfer(ctx, AV1_PRIMARY_REF_NONE);
        else
            current.PrimaryRefFrame = (byte)CbsU(ctx, rw, 3, 0u, (uint)((1UL << 3) - 1UL));

        if (seq.DecoderModelInfoPresentFlag != 0)
        {
            current.BufferRemovalTimePresentFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            if (current.BufferRemovalTimePresentFlag != 0)
            {
                for (i = 0; i <= seq.OperatingPointsCntMinus1; i++)
                {
                    if (seq.DecoderModelPresentForThisOp[i] != 0)
                    {
                        int opPtIdc = seq.OperatingPointIdc[i];
                        int inTemporalLayer = opPtIdc >> priv.TemporalId & 1;
                        int inSpatialLayer = opPtIdc >> priv.SpatialId + 8 & 1;
                        if (seq.OperatingPointIdc[i] == 0 || (inTemporalLayer != 0 && inSpatialLayer != 0))
                            current.BufferRemovalTime[i] = CbsU(ctx, rw, seq.DecoderModelInfo.BufferRemovalTimeLengthMinus1 + 1, 0u, (uint)((1UL << seq.DecoderModelInfo.BufferRemovalTimeLengthMinus1 + 1) - 1UL));
                    }
                }
            }
        }

        if (current.FrameType == AV1_FRAME_SWITCH || (current.FrameType == AV1_FRAME_KEY && current.ShowFrame != 0))
            current.RefreshFrameFlags = (byte)CbsInfer(ctx, allFrames);
        else
            current.RefreshFrameFlags = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));

        if (!frameIsIntra || current.RefreshFrameFlags != allFrames)
        {
            if (seq.EnableOrderHint != 0)
            {
                for (i = 0; i < AV1_NUM_REF_FRAMES; i++)
                {
                    if (current.ErrorResilientMode != 0)
                        current.RefOrderHint[i] = (byte)CbsU(ctx, rw, orderHintBits, 0u, (uint)((1UL << orderHintBits) - 1UL));
                    else
                        current.RefOrderHint[i] = (byte)CbsInfer(ctx, priv.Ref[i].OrderHint);
                    if (current.RefOrderHint[i] != priv.Ref[i].OrderHint)
                        priv.Ref[i].Valid = 0;
                }
            }
        }

        if (current.FrameType == AV1_FRAME_KEY || current.FrameType == AV1_FRAME_INTRA_ONLY)
        {
            err = Av1FrameSize(ctx, rw, current);
            if (err < 0)
                return err;
            err = Av1RenderSize(ctx, rw, current);
            if (err < 0)
                return err;

            if (current.AllowScreenContentTools != 0 && priv.UpscaledWidth == priv.FrameWidth)
                current.AllowIntrabc = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            else
                current.AllowIntrabc = (byte)CbsInfer(ctx, 0);
        }
        else
        {
            if (seq.EnableOrderHint == 0)
                current.FrameRefsShortSignaling = (byte)CbsInfer(ctx, 0);
            else
            {
                current.FrameRefsShortSignaling = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                if (current.FrameRefsShortSignaling != 0)
                {
                    current.LastFrameIdx = (byte)CbsU(ctx, rw, 3, 0u, (uint)((1UL << 3) - 1UL));
                    current.GoldenFrameIdx = (byte)CbsU(ctx, rw, 3, 0u, (uint)((1UL << 3) - 1UL));
                    err = Av1SetFrameRefs(ctx, rw, current);
                    if (err < 0)
                        return err;
                }
            }

            for (i = 0; i < AV1_REFS_PER_FRAME; i++)
            {
                if (current.FrameRefsShortSignaling == 0)
                    current.RefFrameIdx[i] = (sbyte)CbsU(ctx, rw, 3, 0u, (uint)((1UL << 3) - 1UL));
                if (seq.FrameIdNumbersPresentFlag != 0)
                    current.DeltaFrameIdMinus1[i] = CbsU(ctx, rw, seq.DeltaFrameIdLengthMinus2 + 2, 0u, (uint)((1UL << seq.DeltaFrameIdLengthMinus2 + 2) - 1UL));
            }

            if (current.FrameSizeOverrideFlag != 0 && current.ErrorResilientMode == 0)
            {
                err = Av1FrameSizeWithRefs(ctx, rw, current);
                if (err < 0)
                    return err;
            }
            else
            {
                err = Av1FrameSize(ctx, rw, current);
                if (err < 0)
                    return err;
                err = Av1RenderSize(ctx, rw, current);
                if (err < 0)
                    return err;
            }

            if (current.ForceIntegerMv != 0)
                current.AllowHighPrecisionMv = (byte)CbsInfer(ctx, 0);
            else
                current.AllowHighPrecisionMv = (byte)CbsU(ctx, rw, 1, 0u, 1u);

            err = Av1InterpolationFilter(ctx, rw, current);
            if (err < 0)
                return err;

            current.IsMotionModeSwitchable = (byte)CbsU(ctx, rw, 1, 0u, 1u);

            if (current.ErrorResilientMode != 0 || seq.EnableRefFrameMvs == 0)
                current.UseRefFrameMvs = (byte)CbsInfer(ctx, 0);
            else
                current.UseRefFrameMvs = (byte)CbsU(ctx, rw, 1, 0u, 1u);

            for (i = 0; i < AV1_REFS_PER_FRAME; i++)
            {
                int refFrame = AV1_REF_FRAME_LAST + i;
                int hint = priv.Ref[current.RefFrameIdx[i]].OrderHint;
                priv.OrderHints[refFrame] = hint;
                if (seq.EnableOrderHint == 0)
                    priv.RefFrameSignBias[refFrame] = 0;
                else
                    priv.RefFrameSignBias[refFrame] = CbsAv1GetRelativeDist(seq, (uint)hint, (uint)current.OrderHint) > 0 ? 1 : 0;
            }

            current.AllowIntrabc = (byte)CbsInfer(ctx, 0);
        }

        if (seq.ReducedStillPictureHeader != 0 || current.DisableCdfUpdate != 0)
            current.DisableFrameEndUpdateCdf = (byte)CbsInfer(ctx, 1);
        else
            current.DisableFrameEndUpdateCdf = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        if (current.PrimaryRefFrame == AV1_PRIMARY_REF_NONE)
        {
        }

        // Init non-coeff CDFs.
        // Setup past independence.
        // Load CDF tables from previous frame.
        // Load params from previous frame.

        // Perform motion field estimation process.
        err = Av1TileInfo(ctx, rw, current);
        if (err < 0)
            return err;

        err = Av1QuantizationParams(ctx, rw, current);
        if (err < 0)
            return err;

        err = Av1SegmentationParams(ctx, rw, current);
        if (err < 0)
            return err;

        err = Av1DeltaQParams(ctx, rw, current);
        if (err < 0)
            return err;

        err = Av1DeltaLfParams(ctx, rw, current);
        if (err < 0)
            return err;

        // Init coeff CDFs / load previous segments.
        priv.CodedLossless = 1;
        for (i = 0; i < AV1_MAX_SEGMENTS; i++)
        {
            int qindex = 0;
            if (current.FeatureEnabled[i * 8] != 0)
                qindex = current.BaseQIdx + current.FeatureValue[i * 8];
            else
                qindex = current.BaseQIdx;
            qindex = (int)ClipUIntP2(qindex, 8);

            if (qindex != 0 || current.DeltaQYDc != 0 || current.DeltaQUAc != 0 || current.DeltaQUDc != 0 || current.DeltaQVAc != 0 || current.DeltaQVDc != 0)
                priv.CodedLossless = 0;
        }
        priv.AllLossless = priv.CodedLossless != 0 && priv.FrameWidth == priv.UpscaledWidth ? 1 : 0;

        err = Av1LoopFilterParams(ctx, rw, current);
        if (err < 0)
            return err;

        err = Av1CdefParams(ctx, rw, current);
        if (err < 0)
            return err;

        err = Av1LrParams(ctx, rw, current);
        if (err < 0)
            return err;

        err = Av1ReadTxMode(ctx, rw, current);
        if (err < 0)
            return err;

        err = Av1FrameReferenceMode(ctx, rw, current);
        if (err < 0)
            return err;

        err = Av1SkipModeParams(ctx, rw, current);
        if (err < 0)
            return err;

        if (frameIsIntra || current.ErrorResilientMode != 0 || seq.EnableWarpedMotion == 0)
            current.AllowWarpedMotion = (byte)CbsInfer(ctx, 0);
        else
            current.AllowWarpedMotion = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        current.ReducedTxSet = (byte)CbsU(ctx, rw, 1, 0u, 1u);

        err = Av1GlobalMotionParams(ctx, rw, current);
        if (err < 0)
            return err;

        err = Av1FilmGrainParams(ctx, rw, current.FilmGrain, current);
        if (err < 0)
            return err;

    updateRefs:
        for (i = 0; i < AV1_NUM_REF_FRAMES; i++)
        {
            if ((current.RefreshFrameFlags & 1 << i) != 0)
            {

                priv.Ref[i].Valid = 1;
                priv.Ref[i].FrameId = (int)current.CurrentFrameId;
                priv.Ref[i].UpscaledWidth = priv.UpscaledWidth;
                priv.Ref[i].FrameWidth = priv.FrameWidth;
                priv.Ref[i].FrameHeight = priv.FrameHeight;
                priv.Ref[i].RenderWidth = priv.RenderWidth;
                priv.Ref[i].RenderHeight = priv.RenderHeight;
                priv.Ref[i].FrameType = current.FrameType;
                priv.Ref[i].SubsamplingX = seq.ColorConfig.SubsamplingX;
                priv.Ref[i].SubsamplingY = seq.ColorConfig.SubsamplingY;
                priv.Ref[i].BitDepth = priv.BitDepth;
                priv.Ref[i].OrderHint = priv.OrderHint;

                for (int j = 0; j < AV1_REFS_PER_FRAME; j++)
                    priv.Ref[i].SavedOrderHints[j + AV1_REF_FRAME_LAST] = priv.OrderHints[j + AV1_REF_FRAME_LAST];

                if (current.ShowExistingFrame != 0)
                {
                    priv.Ref[i].LoopFilterRefDeltas.H().CopyFrom(priv.LoopFilterRefDeltas.H(), 8);
                    priv.Ref[i].LoopFilterModeDeltas.H().CopyFrom(priv.LoopFilterModeDeltas.H(), 2);
                    priv.Ref[i].FeatureEnabled.H().CopyFrom(priv.FeatureEnabled.H(), 64);
                    priv.Ref[i].FeatureValue.H().CopyFrom(priv.FeatureValue.H(), 64);
                }
                else
                {
                    priv.Ref[i].LoopFilterRefDeltas.H().CopyFrom(current.LoopFilterRefDeltas.H(), 8);
                    priv.Ref[i].LoopFilterModeDeltas.H().CopyFrom(current.LoopFilterModeDeltas.H(), 2);
                    priv.Ref[i].FeatureEnabled.H().CopyFrom(current.FeatureEnabled.H(), 64);
                    priv.Ref[i].FeatureValue.H().CopyFrom(current.FeatureValue.H(), 64);
                }
            }
        }

        return 0;
    }

    internal static int Av1TileGroupObu(Av1Cbs ctx, BitCtx rw, AV1RawTileGroup current)
    {
        Av1Cbs priv = ctx;
        int numTiles = 0, tileBits = 0;
        int err = 0;

        numTiles = priv.TileCols * priv.TileRows;
        if (numTiles > 1)
            current.TileStartAndEndPresentFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        else
            current.TileStartAndEndPresentFlag = (byte)CbsInfer(ctx, 0);

        if (numTiles == 1 || current.TileStartAndEndPresentFlag == 0)
        {
            current.TgStart = (ushort)CbsInfer(ctx, 0);
            current.TgEnd = (ushort)CbsInfer(ctx, numTiles - 1);
        }
        else
        {
            tileBits = CbsAv1TileLog2(1, priv.TileCols) + CbsAv1TileLog2(1, priv.TileRows);
            current.TgStart = (ushort)CbsU(ctx, rw, tileBits, (uint)priv.TileNum, (uint)(numTiles - 1));
            current.TgEnd = (ushort)CbsU(ctx, rw, tileBits, (uint)current.TgStart, (uint)(numTiles - 1));
        }

        priv.TileNum = current.TgEnd + 1;

        err = Av1ByteAlignment(ctx, rw);
        if (err < 0)
            return err;

        // Reset header for next frame.
        if (current.TgEnd == numTiles - 1)
            priv.SeenFrameHeader = 0;

        // Tile data follows.
        return 0;
    }

    internal static int Av1FrameObu(Av1Cbs ctx, BitCtx rw, AV1RawFrame current)
    {
        int err = 0;

        err = Av1FrameHeaderObu(ctx, rw, current.Header, 0);
        if (err < 0)
            return err;

        err = Av1ByteAlignment(ctx, rw);
        if (err < 0)
            return err;

        return 0;
    }

    internal static int Av1TileListObu(Av1Cbs ctx, BitCtx rw, AV1RawTileList current)
    {
        current.OutputFrameWidthInTilesMinus1 = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
        current.OutputFrameHeightInTilesMinus1 = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));

        current.TileCountMinus1 = (ushort)CbsU(ctx, rw, 16, 0u, (uint)((1UL << 16) - 1UL));

        // Tile data follows.
        return 0;
    }

    internal static int Av1MetadataHdrCll(Av1Cbs ctx, BitCtx rw, AV1RawMetadataHDRCLL current)
    {
        current.MaxCll = (ushort)CbsU(ctx, rw, 16, 0u, (uint)((1UL << 16) - 1UL));
        current.MaxFall = (ushort)CbsU(ctx, rw, 16, 0u, (uint)((1UL << 16) - 1UL));

        return 0;
    }

    internal static int Av1MetadataHdrMdcv(Av1Cbs ctx, BitCtx rw, AV1RawMetadataHDRMDCV current)
    {
        int i = 0;

        for (i = 0; i < 3; i++)
        {
            current.PrimaryChromaticityX[i] = (ushort)CbsU(ctx, rw, 16, 0u, (uint)((1UL << 16) - 1UL));
            current.PrimaryChromaticityY[i] = (ushort)CbsU(ctx, rw, 16, 0u, (uint)((1UL << 16) - 1UL));
        }

        current.WhitePointChromaticityX = (ushort)CbsU(ctx, rw, 16, 0u, (uint)((1UL << 16) - 1UL));
        current.WhitePointChromaticityY = (ushort)CbsU(ctx, rw, 16, 0u, (uint)((1UL << 16) - 1UL));

        current.LuminanceMax = CbsU(ctx, rw, 32, 0u, (uint)((1UL << 32) - 1UL));
        current.LuminanceMin = CbsU(ctx, rw, 32, 0u, (uint)((1UL << 32) - 1UL));

        return 0;
    }

    internal static int Av1ScalabilityStructure(Av1Cbs ctx, BitCtx rw, AV1RawMetadataScalability current)
    {
        Av1Cbs priv = ctx;
        AV1RawSequenceHeader seq = null!;
        int i = 0, j = 0;

        if (priv.SequenceHeader == null)
            return ErrInvalidData;
        seq = priv.SequenceHeader;

        current.SpatialLayersCntMinus1 = (byte)CbsU(ctx, rw, 2, 0u, (uint)((1UL << 2) - 1UL));
        current.SpatialLayerDimensionsPresentFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        current.SpatialLayerDescriptionPresentFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        current.TemporalGroupDescriptionPresentFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        current.ScalabilityStructureReserved3bits = (byte)CbsU(ctx, rw, 3, 0u, 0u);
        if (current.SpatialLayerDimensionsPresentFlag != 0)
        {
            for (i = 0; i <= current.SpatialLayersCntMinus1; i++)
            {
                current.SpatialLayerMaxWidth[i] = (ushort)CbsU(ctx, rw, 16, 0u, (uint)(seq.MaxFrameWidthMinus1 + 1));
                current.SpatialLayerMaxHeight[i] = (ushort)CbsU(ctx, rw, 16, 0u, (uint)(seq.MaxFrameHeightMinus1 + 1));
            }
        }
        if (current.SpatialLayerDescriptionPresentFlag != 0)
        {
            for (i = 0; i <= current.SpatialLayersCntMinus1; i++)
                current.SpatialLayerRefId[i] = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
        }
        if (current.TemporalGroupDescriptionPresentFlag != 0)
        {
            current.TemporalGroupSize = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
            for (i = 0; i < current.TemporalGroupSize; i++)
            {
                current.TemporalGroupTemporalId[i] = (byte)CbsU(ctx, rw, 3, 0u, (uint)((1UL << 3) - 1UL));
                current.TemporalGroupTemporalSwitchingUpPointFlag[i] = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                current.TemporalGroupSpatialSwitchingUpPointFlag[i] = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                current.TemporalGroupRefCnt[i] = (byte)CbsU(ctx, rw, 3, 0u, (uint)((1UL << 3) - 1UL));
                for (j = 0; j < current.TemporalGroupRefCnt[i]; j++)
                    current.TemporalGroupRefPicDiff[i * 7 + j] = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
            }
        }

        return 0;
    }

    internal static int Av1MetadataScalability(Av1Cbs ctx, BitCtx rw, AV1RawMetadataScalability current)
    {
        int err = 0;

        current.ScalabilityModeIdc = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));

        if (current.ScalabilityModeIdc == AV1_SCALABILITY_SS)
        {
            err = Av1ScalabilityStructure(ctx, rw, current);
            if (err < 0)
                return err;
        }

        return 0;
    }

    internal static int Av1MetadataItutT35(Av1Cbs ctx, BitCtx rw, AV1RawMetadataITUTT35 current)
    {
        int err = 0;

        current.ItuTT35CountryCode = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));
        if (current.ItuTT35CountryCode == 255)
            current.ItuTT35CountryCodeExtensionByte = (byte)CbsU(ctx, rw, 8, 0u, (uint)((1UL << 8) - 1UL));

        err = CbsPayload(ctx, rw);
        if (err < 0)
            return err;

        return 0;
    }

    internal static int Av1MetadataTimecode(Av1Cbs ctx, BitCtx rw, AV1RawMetadataTimecode current)
    {
        current.CountingType = (byte)CbsU(ctx, rw, 5, 0u, (uint)((1UL << 5) - 1UL));
        current.FullTimestampFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        current.DiscontinuityFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        current.CntDroppedFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);
        current.NFrames = (ushort)CbsU(ctx, rw, 9, 0u, (uint)((1UL << 9) - 1UL));

        if (current.FullTimestampFlag != 0)
        {
            current.SecondsValue = (byte)CbsU(ctx, rw, 6, 0u, 59u);
            current.MinutesValue = (byte)CbsU(ctx, rw, 6, 0u, 59u);
            current.HoursValue = (byte)CbsU(ctx, rw, 5, 0u, 23u);
        }
        else
        {
            current.SecondsFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);
            if (current.SecondsFlag != 0)
            {
                current.SecondsValue = (byte)CbsU(ctx, rw, 6, 0u, 59u);
                current.MinutesFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                if (current.MinutesFlag != 0)
                {
                    current.MinutesValue = (byte)CbsU(ctx, rw, 6, 0u, 59u);
                    current.HoursFlag = (byte)CbsU(ctx, rw, 1, 0u, 1u);
                    if (current.HoursFlag != 0)
                        current.HoursValue = (byte)CbsU(ctx, rw, 5, 0u, 23u);
                }
            }
        }

        current.TimeOffsetLength = (byte)CbsU(ctx, rw, 5, 0u, (uint)((1UL << 5) - 1UL));
        if (current.TimeOffsetLength > 0)
            current.TimeOffsetValue = CbsU(ctx, rw, current.TimeOffsetLength, 0u, (uint)((1UL << current.TimeOffsetLength) - 1UL));
        else
            current.TimeOffsetLength = (byte)CbsInfer(ctx, 0);

        return 0;
    }

    internal static int Av1MetadataUnknown(Av1Cbs ctx, BitCtx rw, AV1RawMetadataUnknown current)
    {
        int err = 0;

        err = CbsPayload(ctx, rw);

        if (err < 0)
            return err;

        return 0;
    }

    internal static int Av1MetadataObu(Av1Cbs ctx, BitCtx rw, AV1RawMetadata current)
    {
        int err = 0;

        current.MetadataType = (ulong)CbsLeb128(ctx, rw);

        switch (current.MetadataType)
        {
            case (ulong)AV1_METADATA_TYPE_HDR_CLL:
                err = Av1MetadataHdrCll(ctx, rw, current.Metadata.HdrCll);
                if (err < 0)
                    return err;
                break;
            case (ulong)AV1_METADATA_TYPE_HDR_MDCV:
                err = Av1MetadataHdrMdcv(ctx, rw, current.Metadata.HdrMdcv);
                if (err < 0)
                    return err;
                break;
            case (ulong)AV1_METADATA_TYPE_SCALABILITY:
                err = Av1MetadataScalability(ctx, rw, current.Metadata.Scalability);
                if (err < 0)
                    return err;
                break;
            case (ulong)AV1_METADATA_TYPE_ITUT_T35:
                err = Av1MetadataItutT35(ctx, rw, current.Metadata.ItutT35);
                if (err < 0)
                    return err;
                break;
            case (ulong)AV1_METADATA_TYPE_TIMECODE:
                err = Av1MetadataTimecode(ctx, rw, current.Metadata.Timecode);
                if (err < 0)
                    return err;
                break;
            default:
                err = Av1MetadataUnknown(ctx, rw, current.Metadata.Unknown);
                if (err < 0)
                    return err;
                break;
        }

        return 0;
    }
}
