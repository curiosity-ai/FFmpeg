// Port of libavcodec/vvc/refs.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;

namespace SharpFF.Codec.Vvc;

internal static partial class Vvc
{
    internal static RefPicList[] VvcGetRefList(VvcFrameCtx fc, VvcFrame @ref, int x0, int y0)
    {
        int xCb = x0 >> fc.Ps.Sps.CtbLog2SizeY;
        int yCb = y0 >> fc.Ps.Sps.CtbLog2SizeY;
        int picWidthCb = fc.Ps.Pps.CtbWidth;
        int ctbAddrRs = yCb * picWidthCb + xCb;

        return @ref.RplTab[ctbAddrRs].RefPicList;
    }

    internal static void VvcClearRefs(VvcFrameCtx fc)
    {
        for (int i = 0; i < VVC_MAX_DPB_SIZE + 1; i++)
            VvcUnrefFrame(fc, fc.DPB[i], VVC_FRAME_FLAG_SHORT_REF | VVC_FRAME_FLAG_LONG_REF);
    }

    internal static void VvcFlushDpb(VvcFrameCtx fc)
    {
        for (int i = 0; i < VVC_MAX_DPB_SIZE + 1; i++)
            VvcUnrefFrame(fc, fc.DPB[i], ~0);
    }

    internal static void VvcBumpFrame(VvcCtx s, VvcFrameCtx fc)
    {
        VvcSps sps = fc.Ps.Sps;
        int poc = fc.Ps.Ph.Poc;
        int dpb = 0;
        int minPoc = 2147483647;

        for (int i = 0; i < VVC_MAX_DPB_SIZE + 1; i++)
        {
            VvcFrame frame = fc.DPB[i];
            if (frame.Flags != 0 && frame.Sequence == s.SeqOutput && frame.Poc != poc)
                dpb++;
        }

        if (sps != null && dpb >= sps.R.SpsDpbParams.DpbMaxDecPicBufferingMinus1[sps.R.SpsMaxSublayersMinus1] + 1)
        {
            for (int i = 0; i < VVC_MAX_DPB_SIZE + 1; i++)
            {
                VvcFrame frame = fc.DPB[i];
                if (frame.Flags != 0 && frame.Sequence == s.SeqOutput && frame.Poc != poc)
                {
                    if (frame.Flags == VVC_FRAME_FLAG_OUTPUT && frame.Poc < minPoc)
                        minPoc = frame.Poc;
                }
            }

            for (int i = 0; i < VVC_MAX_DPB_SIZE + 1; i++)
            {
                VvcFrame frame = fc.DPB[i];
                if ((frame.Flags & VVC_FRAME_FLAG_OUTPUT) != 0 && frame.Sequence == s.SeqOutput && frame.Poc <= minPoc)
                    frame.Flags |= VVC_FRAME_FLAG_BUMPING;
            }

            dpb--;
        }
    }

    internal static VvcFrame FindRefIdx(VvcCtx s, VvcFrameCtx fc, int poc, byte useMsb)
    {
        uint mask = useMsb != 0 ? unchecked((uint)~0) : fc.Ps.Sps.MaxPicOrderCntLsb - 1u;

        for (int i = 0; i < VVC_MAX_DPB_SIZE + 1; i++)
        {
            VvcFrame @ref = fc.DPB[i];

            // In the specification, the current frame is not considered part of
            // the DPB at this stage, therefore we treat it as if it's not there.
            if (@ref == fc.Ref)
                continue;

            if (@ref.InUse != 0 && @ref.Sequence == s.SeqDecode)
            {
                if (((uint)@ref.Poc & mask) == (uint)poc)
                    return @ref;
            }
        }
        return null!;
    }

    internal static void MarkRef(VvcFrame frame, int flag)
    {
        frame.Flags &= unchecked((byte)~(VVC_FRAME_FLAG_LONG_REF | VVC_FRAME_FLAG_SHORT_REF));
        frame.Flags |= (byte)flag;
    }

    internal static int CheckCandidateRef(VvcFrame frame, VvcRefPic refp)
    {
        VvcFrame @ref = refp.Ref;

        if (@ref.Sps != frame.Sps)
            return 0;

        if (refp.IsScaled != 0)
        {
            int max = Max(8, frame.Sps.MinCbSizeY);
            return frame.RefWidth * 2 >= @ref.RefWidth && frame.RefHeight * 2 >= @ref.RefHeight && frame.RefWidth <= @ref.RefWidth * 8 && frame.RefHeight <= @ref.RefHeight * 8 && (long)frame.RefWidth * (long)frame.Sps.R.SpsPicWidthMaxInLumaSamples >= (long)@ref.RefWidth * (long)(frame.Pps.R.PpsPicWidthInLumaSamples - max) && (long)frame.RefHeight * (long)frame.Sps.R.SpsPicHeightMaxInLumaSamples >= (long)@ref.RefHeight * (long)(frame.Pps.R.PpsPicHeightInLumaSamples - max) ? 1 : 0;
        }
        return frame.Pps.R.PpsPicWidthInLumaSamples == @ref.Pps.R.PpsPicWidthInLumaSamples && frame.Pps.R.PpsPicHeightInLumaSamples == @ref.Pps.R.PpsPicHeightInLumaSamples ? 1 : 0;
    }

    /// <summary>add a reference with the given poc to the list and mark it as used in DPB</summary>
    internal static int AddCandidateRef(VvcCtx s, VvcFrameCtx fc, RefPicList list, int poc, int refFlag, byte useMsb)
    {
        VvcRefPic refp = list.Refs[list.NbRefs];
        VvcFrame @ref = null!;

        if ((useMsb != 0 && poc == fc.Ref.Poc) || list.NbRefs >= VVC_MAX_REF_ENTRIES)
            return ErrInvalidData;

        @ref = FindRefIdx(s, fc, poc, useMsb);

        if (!(s.VclUnitType == VVC_IDR_W_RADL || s.VclUnitType == VVC_IDR_N_LP || s.VclUnitType == VVC_CRA_NUT || s.VclUnitType == VVC_GDR_NUT))
        {
            bool refCorrupt = @ref == null || (@ref.Flags & VVC_FRAME_FLAG_CORRUPT) != 0;
            bool recovering = s.NoOutputBeforeRecoveryFlag != 0 && (s.VclUnitType == VVC_RASL_NUT || !(s.GdrRecoveryPointPoc == INV_POC));

            if (refCorrupt && !recovering)
            {
                if (s.OutputCorrupt == 0)
                    return ErrInvalidData;

                fc.Ref.Flags |= VVC_FRAME_FLAG_CORRUPT;
            }
        }

        if (@ref == null)
        {
            @ref = GenerateMissingRef2(s, fc, poc)!;
            if (@ref == null)
                return ErrNoMem;
        }

        refp.Poc = poc;
        refp.Ref = @ref;
        refp.IsLt = refFlag & VVC_FRAME_FLAG_LONG_REF;
        refp.IsScaled = @ref.Sps.R.SpsNumSubpicsMinus1 != fc.Ref.Sps.R.SpsNumSubpicsMinus1 || WinDiffers(new Ptr<VvcWindow>(ref @ref.ScalingWin), new Ptr<VvcWindow>(ref fc.Ref.ScalingWin)) != 0 || @ref.Pps.R.PpsPicWidthInLumaSamples != fc.Ref.Pps.R.PpsPicWidthInLumaSamples || @ref.Pps.R.PpsPicHeightInLumaSamples != fc.Ref.Pps.R.PpsPicHeightInLumaSamples ? 1 : 0;

        if (CheckCandidateRef(fc.Ref, refp) == 0)
            return ErrInvalidData;

        if (refp.IsScaled != 0)
        {
            refp.Scale[0] = (int)((((long)@ref.RefWidth << 14) + (long)(fc.Ref.RefWidth >> 1)) / (long)fc.Ref.RefWidth);
            refp.Scale[1] = (int)((((long)@ref.RefHeight << 14) + (long)(fc.Ref.RefHeight >> 1)) / (long)fc.Ref.RefHeight);
        }
        list.NbRefs++;

        MarkRef(@ref, refFlag);
        return 0;
    }

    internal static int InitSliceRpl(VvcFrameCtx fc, SliceContext sc)
    {
        VvcFrame frame = fc.Ref;
        VvcSh sh = sc.Sh;

        if (sc.SliceIdx >= frame.NbRplElems)
            return ErrInvalidData;

        for (int i = 0; (uint)i < sh.NumCtusInCurrSlice; i++)
        {
            int rs = (int)sh.CtbAddrInCurrSlice[i];
            frame.RplTab[rs] = frame.Rpl[sc.SliceIdx];
        }

        sc.Rpl = frame.RplTab[(int)sh.CtbAddrInCurrSlice[0]].RefPicList;

        return 0;
    }

    internal static int DeltaPocSt(H266RefPicListStruct rpls, int lx, int i, VvcSps sps)
    {
        int absDeltaPocSt = rpls.AbsDeltaPocSt[i];
        if (!((sps.R.SpsWeightedPredFlag != 0 || sps.R.SpsWeightedBipredFlag != 0) && i != 0))
            absDeltaPocSt++;
        return (1 - 2 * rpls.StrpEntrySignFlag[i]) * absDeltaPocSt;
    }

    internal static int PocLt(Ptr<int> prevDeltaPocMsb, int poc, H266RefPicLists refLists, int lx, int j, int maxPocLsb)
    {
        H266RefPicListStruct rpls = refLists.RplRefList[lx];
        int ltPoc = rpls.LtrpInHeaderFlag != 0 ? refLists.PocLsbLt[lx * 29 + j] : rpls.RplsPocLsbLt[j];

        if (refLists.DeltaPocMsbCyclePresentFlag[lx * 29 + j] != 0)
        {
            uint delta = (uint)(refLists.DeltaPocMsbCycleLt[lx * 29 + j] + prevDeltaPocMsb[0]);
            ltPoc += (int)((uint)poc - delta * (uint)maxPocLsb - (uint)(poc & maxPocLsb - 1));
            prevDeltaPocMsb[0] = (int)delta;
        }
        return ltPoc;
    }

    internal static int VvcSliceRpl(VvcCtx s, VvcFrameCtx fc, SliceContext sc)
    {
        VvcSps sps = fc.Ps.Sps;
        H266RawPPS pps = fc.Ps.Pps.R;
        VvcPh ph = fc.Ps.Ph;
        H266RawSliceHeader rsh = sc.Sh.R;
        int maxPocLsb = (int)sps.MaxPicOrderCntLsb;
        H266RefPicLists refLists = pps.PpsRplInfoInPhFlag != 0 ? ph.R.PhRefPicLists : rsh.ShRefPicLists;
        int ret = 0;

        ret = InitSliceRpl(fc, sc);
        if (ret < 0)
            return ret;

        for (int lx = 0; lx <= L1; lx++)
        {
            H266RefPicListStruct rpls = refLists.RplRefList[lx];
            RefPicList rpl = sc.Rpl[lx];
            int pocBase = ph.Poc;
            int prevDeltaPocMsb = 0;

            rpl.NbRefs = 0;
            for (int i = 0, j = 0; i < rpls.NumRefEntries; i++)
            {
                int poc = 0;
                if (rpls.InterLayerRefPicFlag[i] == 0)
                {
                    int useMsb = 1;
                    int refFlag = 0;
                    if (rpls.StRefPicFlag[i] != 0)
                    {
                        poc = pocBase + DeltaPocSt(rpls, lx, i, sps);
                        pocBase = poc;
                        refFlag = VVC_FRAME_FLAG_SHORT_REF;
                    }
                    else
                    {
                        useMsb = refLists.DeltaPocMsbCyclePresentFlag[lx * 29 + j];
                        poc = PocLt(new Ptr<int>(ref prevDeltaPocMsb), ph.Poc, refLists, lx, j, maxPocLsb);
                        refFlag = VVC_FRAME_FLAG_LONG_REF;
                        j++;
                    }
                    ret = AddCandidateRef(s, fc, rpl, poc, refFlag, (byte)useMsb);
                    if (ret < 0)
                        return ret;
                }
                else
                {
                    // OPI_B_3.bit and VPS_A_3.bit should cover this
                    ret = ErrPatchWelcome;
                    return ret;
                }
            }
            if (rsh.NumRefIdxActive[lx] > rpl.NbRefs)
                return ErrInvalidData;
            if (ph.R.PhTemporalMvpEnabledFlag != 0 && (rsh.ShCollocatedFromL0Flag == 0 ? 1 : 0) == lx && rsh.ShCollocatedRefIdx < rpl.NbRefs)
            {
                VvcRefPic refp = rpl.Refs[rsh.ShCollocatedRefIdx];
                if (refp.IsScaled != 0 || refp.Ref.Sps.CtbLog2SizeY != sps.CtbLog2SizeY)
                    return ErrInvalidData;
                fc.Ref.CollocatedRef = refp.Ref;
            }
        }
        return 0;
    }

    internal static int VvcFrameRpl(VvcCtx s, VvcFrameCtx fc, SliceContext sc)
    {
        int ret = 0;

        // clear the reference flags on all frames except the current one
        for (int i = 0; i < VVC_MAX_DPB_SIZE + 1; i++)
        {
            VvcFrame frame = fc.DPB[i];

            if (frame == fc.Ref)
                continue;

            MarkRef(frame, 0);
        }

        if ((ret = VvcSliceRpl(s, fc, sc)) < 0)
            goto fail;

    fail:
        // release any frames that are now unused
        for (int i = 0; i < VVC_MAX_DPB_SIZE + 1; i++)
            VvcUnrefFrame(fc, fc.DPB[i], 0);
        return ret;
    }
}
