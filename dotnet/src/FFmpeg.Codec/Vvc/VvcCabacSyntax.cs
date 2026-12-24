// Port of libavcodec/vvc/cabac.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using FFmpeg.Codec.CPort;
using FFmpeg.Util;
using static FFmpeg.Codec.CPort.Lib;
using static FFmpeg.Codec.CPort.MpvConst;

namespace FFmpeg.Codec.Vvc;

internal static partial class Vvc
{
    internal static int CabacReinit(VvcLocal lc)
    {
        return CabacSkipBytes(lc.Ep.Cc) < 0 ? ErrInvalidData : 0;
    }

    internal static void CabacInitState(VvcLocal lc)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        int qp = (int)ClipUIntP2(lc.Sc.Sh.SliceQpY, 6);
        int initType = 2 - rsh.ShSliceType;

        VvcEpInitStatCoeff(lc.Ep, sps.BitDepth, sps.R.SpsPersistentRiceAdaptationEnabledFlag);

        if (rsh.ShCabacInitFlag != 0 && !(rsh.ShSliceType == VVC_SLICE_TYPE_I))
            initType ^= 3;

        for (int i = 0; i < VVC_CONTEXTS; i++)
        {
            HPtr<VvcCabacState> state = lc.Ep.CabacState.H(i);
            int initValue = InitValues[initType * 378 + i];
            int shiftIdx = InitValues[1134 + i];
            int m = (initValue >> 3) - 4;
            int n = (initValue & 7) * 18 + 1;
            int pre = Clip((m * (qp - 16) >> 1) + n, 1, 127);

            int shift0 = (shiftIdx >> 2) + 2;
            int shift1 = (shiftIdx & 3) + 3 + shift0;
            int bias0 = (1 << shift0) - 1;
            int bias1 = (1 << shift1) - 1;

            state.V.State[0] = (ushort)(pre << 7);
            state.V.State[1] = (ushort)(pre << 7);
            state.V.Shift[0] = (ushort)(shift0 + 4);
            state.V.Shift[1] = (ushort)shift1;
            state.V.Bias[0] = (short)(bias0 << 4);
            state.V.Bias[1] = (short)bias1;
            state.V.Bias[2] = 1023 << 4;
            state.V.Bias[2 + 1] = 16383;
        }
    }

    internal static int VvcCabacInit(VvcLocal lc, int ctuIdx, int rx, int ry)
    {
        int ret = 0;
        VvcPps pps = lc.Fc.Ps.Pps;
        bool firstCtbInSlice = ctuIdx == 0;
        bool firstCtbInTile = rx == pps.CtbToColBd[rx] && ry == pps.CtbToRowBd[ry];

        if (firstCtbInSlice || firstCtbInTile)
        {
            if (lc.Sc.NbEps == 1 && !firstCtbInSlice)
                ret = CabacReinit(lc);
            if (ret == 0)
                CabacInitState(lc);
        }
        else if (lc.Sc.NbEps == 1 && rx == pps.CtbToColBd[rx] && lc.Fc.Ps.Sps.R.SpsEntropyCodingSyncEnabledFlag != 0)
            return ErrPatchWelcome;
        return ret;
    }

    /// <summary>9.3.3.4 Truncated binary (TB) binarization process</summary>
    internal static int TruncatedBinaryDecode(VvcLocal lc, int cMax)
    {
        int n = cMax + 1;
        int k = 31 - BitOperations.LeadingZeroCount((uint)(uint)(n | 1));
        int u = (1 << k + 1) - n;
        int v = 0;
        for (int i = 0; i < k; i++)
            v = v << 1 | GetCabacBypass(lc.Ep.Cc);
        if (v >= u)
        {
            v = v << 1 | GetCabacBypass(lc.Ep.Cc);
            v -= u;
        }
        return v;
    }

    /// <summary>9.3.3.5 k-th order Exp - Golomb binarization process</summary>
    internal static int KthOrderEgkDecode(VvcCabac c, int k, int max)
    {
        int bit = 1;
        int value = 0;
        int symbol = 0;

        while (bit != 0)
        {
            bit = GetCabacBypass(c);
            if (max - value < bit << k)
                return ErrInvalidData;
            value += bit << k++;
        }

        if (--k != 0)
        {
            for (int i = 0; i < k; i++)
                symbol = symbol << 1 | GetCabacBypass(c);
            value += symbol;
        }

        if (value > max)
            return ErrInvalidData;

        return value;
    }

    /// <summary>9.3.3.6 Limited k-th order Exp-Golomb binarization process</summary>
    internal static int LimitedKthOrderEgkDecode(VvcCabac c, int k, int maxPreExtLen, int truncSuffixLen)
    {
        int preExtLen = 0;
        int escapeLength = 0;
        int val = 0;
        while (preExtLen < maxPreExtLen && GetCabacBypass(c) != 0)
            preExtLen++;
        if (preExtLen == maxPreExtLen)
            escapeLength = truncSuffixLen;
        else
            escapeLength = preExtLen + k;
        while (escapeLength-- > 0)
            val = (val << 1) + GetCabacBypass(c);
        val += (1 << preExtLen) - 1 << k;
        return val;
    }

    /// <summary>9.3.3.7 Fixed-length binarization process</summary>
    internal static int FixedLengthDecode(VvcCabac c, int len)
    {
        int value = 0;

        for (int i = 0; i < len; i++)
            value = value << 1 | GetCabacBypass(c);

        return value;
    }

    internal static void GetLeftTop(VvcLocal lc, Ptr<byte> left, Ptr<byte> top, int x0, int y0, HPtr<byte> leftCtx, HPtr<byte> topCtx)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        int minCbWidth = fc.Ps.Pps.MinCbWidth;
        int x0b = (int)ModUIntP2((uint)x0, (uint)sps.CtbLog2SizeY);
        int y0b = (int)ModUIntP2((uint)y0, (uint)sps.CtbLog2SizeY);
        int xCb = x0 >> sps.MinCbLog2SizeY;
        int yCb = y0 >> sps.MinCbLog2SizeY;

        if (lc.CtbLeftFlag != 0 || x0b != 0)
            left[0] = leftCtx[yCb * minCbWidth + (xCb - 1)];
        if (lc.CtbUpFlag != 0 || y0b != 0)
            top[0] = topCtx[(yCb - 1) * minCbWidth + xCb];
    }

    internal static byte GetInc(VvcLocal lc, HPtr<byte> ctx)
    {
        byte left = 0, top = 0;
        GetLeftTop(lc, new Ptr<byte>(ref left), new Ptr<byte>(ref top), lc.Cu.X0, lc.Cu.Y0, ctx, ctx);
        return (byte)(left + top);
    }

    internal static int VvcSaoMergeFlagDecode(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), SAO_MERGE_FLAG);
    }

    internal static int VvcSaoTypeIdxDecode(VvcLocal lc)
    {
        if (VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), SAO_TYPE_IDX) == 0)
            return SAO_NOT_APPLIED;

        if (GetCabacBypass(lc.Ep.Cc) == 0)
            return SAO_BAND;
        return SAO_EDGE;
    }

    internal static int VvcSaoBandPositionDecode(VvcLocal lc)
    {
        return FixedLengthDecode(lc.Ep.Cc, 5);
    }

    internal static int VvcSaoOffsetAbsDecode(VvcLocal lc)
    {
        int i = 0;
        int length = (1 << Min(lc.Fc.Ps.Sps.BitDepth, 10) - 5) - 1;

        while (i < length && GetCabacBypass(lc.Ep.Cc) != 0)
            i++;
        return i;
    }

    internal static int VvcSaoOffsetSignDecode(VvcLocal lc)
    {
        return GetCabacBypass(lc.Ep.Cc);
    }

    internal static int VvcSaoEoClassDecode(VvcLocal lc)
    {
        return GetCabacBypass(lc.Ep.Cc) << 1 | GetCabacBypass(lc.Ep.Cc);
    }

    internal static int VvcAlfCtbFlag(VvcLocal lc, int rx, int ry, int cIdx)
    {
        int inc = cIdx * 3;
        VvcFrameCtx fc = lc.Fc;
        if (lc.CtbLeftFlag != 0)
        {
            AlfParams left = fc.Tab.Alf[ry * fc.Ps.Pps.CtbWidth + (rx - 1)];
            inc += left.CtbFlag[cIdx];
        }
        if (lc.CtbUpFlag != 0)
        {
            AlfParams above = fc.Tab.Alf[(ry - 1) * fc.Ps.Pps.CtbWidth + rx];
            inc += above.CtbFlag[cIdx];
        }
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), ALF_CTB_FLAG + inc);
    }

    internal static int VvcAlfUseApsFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), ALF_USE_APS_FLAG);
    }

    internal static int VvcAlfLumaPrevFilterIdx(VvcLocal lc)
    {
        return TruncatedBinaryDecode(lc, lc.Sc.Sh.R.ShNumAlfApsIdsLuma - 1);
    }

    internal static int VvcAlfLumaFixedFilterIdx(VvcLocal lc)
    {
        return TruncatedBinaryDecode(lc, 15);
    }

    internal static int VvcAlfCtbFilterAltIdx(VvcLocal lc, int cIdx, int numChromaFilters)
    {
        int i = 0;
        int length = numChromaFilters - 1;

        while (i < length && VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), ALF_CTB_FILTER_ALT_IDX + cIdx - 1) != 0)
            i++;
        return i;
    }

    internal static int VvcAlfCtbCcIdc(VvcLocal lc, int rx, int ry, int idx, int ccFiltersSignalled)
    {
        int inc = idx == 0 ? ALF_CTB_CC_CB_IDC : ALF_CTB_CC_CR_IDC;
        int i = 0;
        VvcFrameCtx fc = lc.Fc;
        if (lc.CtbLeftFlag != 0)
        {
            AlfParams left = fc.Tab.Alf[ry * fc.Ps.Pps.CtbWidth + (rx - 1)];
            inc += left.CtbCcIdc[idx] != 0 ? 1 : 0;
        }
        if (lc.CtbUpFlag != 0)
        {
            AlfParams above = fc.Tab.Alf[(ry - 1) * fc.Ps.Pps.CtbWidth + rx];
            inc += above.CtbCcIdc[idx] != 0 ? 1 : 0;
        }

        if (VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), inc) == 0)
            return 0;
        i++;
        while (i < ccFiltersSignalled && GetCabacBypass(lc.Ep.Cc) != 0)
            i++;
        return i;
    }

    internal static int VvcSplitCuFlag(VvcLocal lc, int x0, int y0, int cbWidth, int cbHeight, int isChroma, Ptr<VvcAllowedSplit> a)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcPps pps = fc.Ps.Pps;
        bool isInside = x0 + cbWidth <= pps.Width && y0 + cbHeight <= pps.Height;

        if ((a.V.Btv != 0 || a.V.Bth != 0 || a.V.Ttv != 0 || a.V.Tth != 0 || a.V.Qt != 0) && isInside)
        {
            byte inc = 0, leftHeight = (byte)cbHeight, topWidth = (byte)cbWidth;

            GetLeftTop(lc, new Ptr<byte>(ref leftHeight), new Ptr<byte>(ref topWidth), x0, y0, fc.Tab.CbHeight[isChroma], fc.Tab.CbWidth[isChroma]);
            inc += (byte)(leftHeight < cbHeight ? 1 : 0);
            inc += (byte)(topWidth < cbWidth ? 1 : 0);
            inc += (byte)((a.V.Btv + a.V.Bth + a.V.Ttv + a.V.Tth + 2 * a.V.Qt - 1) / 2 * 3);

            return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), SPLIT_CU_FLAG + inc);
        }
        return !isInside ? 1 : 0;
    }

    internal static int SplitQtFlagDecode(VvcLocal lc, int x0, int y0, int chType, int cqtDepth)
    {
        VvcFrameCtx fc = lc.Fc;
        int inc = 0;
        byte depthLeft = 0, depthTop = 0;

        GetLeftTop(lc, new Ptr<byte>(ref depthLeft), new Ptr<byte>(ref depthTop), x0, y0, fc.Tab.CqtDepth[chType], fc.Tab.CqtDepth[chType]);
        inc += depthLeft > cqtDepth ? 1 : 0;
        inc += depthTop > cqtDepth ? 1 : 0;
        inc += (cqtDepth >= 2 ? 1 : 0) * 3;

        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), SPLIT_QT_FLAG + inc);
    }

    internal static int MttSplitCuVerticalFlagDecode(VvcLocal lc, int x0, int y0, int cbWidth, int cbHeight, int chType, Ptr<VvcAllowedSplit> a)
    {
        if ((a.V.Bth != 0 || a.V.Tth != 0) && (a.V.Btv != 0 || a.V.Ttv != 0))
        {
            int inc = 0;
            int v = a.V.Btv + a.V.Ttv;
            int h = a.V.Bth + a.V.Tth;
            if (v > h)
                inc = 4;
            else if (v < h)
                inc = 3;
            else
            {
                VvcFrameCtx fc = lc.Fc;
                VvcSps sps = fc.Ps.Sps;
                int minCbWidth = fc.Ps.Pps.MinCbWidth;
                int x0b = (int)ModUIntP2((uint)x0, (uint)sps.CtbLog2SizeY);
                int y0b = (int)ModUIntP2((uint)y0, (uint)sps.CtbLog2SizeY);
                int xCb = x0 >> sps.MinCbLog2SizeY;
                int yCb = y0 >> sps.MinCbLog2SizeY;
                bool availableA = lc.CtbUpFlag != 0 || y0b != 0;
                bool availableL = lc.CtbLeftFlag != 0 || x0b != 0;
                int da = cbWidth / (availableA ? fc.Tab.CbWidth[chType][(yCb - 1) * minCbWidth + xCb] : 1);
                int dl = cbHeight / (availableL ? fc.Tab.CbHeight[chType][yCb * minCbWidth + (xCb - 1)] : 1);

                if (da == dl || !availableA || !availableL)
                    inc = 0;
                else if (da < dl)
                    inc = 1;
                else
                    inc = 2;
            }
            return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), MTT_SPLIT_CU_VERTICAL_FLAG + inc);
        }
        return !(a.V.Bth != 0 || a.V.Tth != 0) ? 1 : 0;
    }

    internal static int MttSplitCuBinaryFlagDecode(VvcLocal lc, int mttSplitCuVerticalFlag, int mttDepth)
    {
        int inc = 2 * mttSplitCuVerticalFlag + (mttDepth <= 1 ? 1 : 0);
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), MTT_SPLIT_CU_BINARY_FLAG + inc);
    }

    internal static int VvcSplitMode(VvcLocal lc, int x0, int y0, int cbWidth, int cbHeight, int cqtDepth, int mttDepth, int chType, Ptr<VvcAllowedSplit> a)
    {
        bool allowNoQt = a.V.Btv != 0 || a.V.Bth != 0 || a.V.Ttv != 0 || a.V.Tth != 0;
        int splitQtFlag = 0;
        int mttSplitCuVerticalFlag = 0;
        int mttSplitCuBinaryFlag = 0;
        Span<int> mttSplitModes = [SPLIT_TT_HOR, SPLIT_BT_HOR, SPLIT_TT_VER, SPLIT_BT_VER];
        if (allowNoQt && a.V.Qt != 0)
            splitQtFlag = SplitQtFlagDecode(lc, x0, y0, chType, cqtDepth);
        else
            splitQtFlag = !allowNoQt || a.V.Qt != 0 ? 1 : 0;
        if (splitQtFlag != 0)
            return SPLIT_QT;
        mttSplitCuVerticalFlag = MttSplitCuVerticalFlagDecode(lc, x0, y0, cbWidth, cbHeight, chType, a);
        if ((a.V.Btv != 0 && a.V.Ttv != 0 && mttSplitCuVerticalFlag != 0) || (a.V.Bth != 0 && a.V.Tth != 0 && mttSplitCuVerticalFlag == 0))
            mttSplitCuBinaryFlag = MttSplitCuBinaryFlagDecode(lc, mttSplitCuVerticalFlag, mttDepth);
        else
        {
            if (a.V.Btv == 0 && a.V.Bth == 0)
                mttSplitCuBinaryFlag = 0;
            else if (a.V.Ttv == 0 && a.V.Tth == 0)
                mttSplitCuBinaryFlag = 1;
            else if (a.V.Bth != 0 && a.V.Ttv != 0)
                mttSplitCuBinaryFlag = 1 - mttSplitCuVerticalFlag;
            else
                mttSplitCuBinaryFlag = mttSplitCuVerticalFlag;
        }
        return mttSplitModes[(mttSplitCuVerticalFlag << 1) + mttSplitCuBinaryFlag];
    }

    internal static int VvcNonInterFlag(VvcLocal lc, int x0, int y0, int chType)
    {
        VvcFrameCtx fc = lc.Fc;
        byte inc = 0, left = MODE_INTER, top = MODE_INTER;

        GetLeftTop(lc, new Ptr<byte>(ref left), new Ptr<byte>(ref top), x0, y0, fc.Tab.Cpm[chType], fc.Tab.Cpm[chType]);
        inc = (byte)(left == MODE_INTRA || top == MODE_INTRA ? 1 : 0);
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), NON_INTER_FLAG + inc);
    }

    internal static int VvcPredModeFlag(VvcLocal lc, int isChroma)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        byte inc = 0, left = MODE_INTER, top = MODE_INTER;

        GetLeftTop(lc, new Ptr<byte>(ref left), new Ptr<byte>(ref top), cu.X0, cu.Y0, fc.Tab.Cpm[isChroma], fc.Tab.Cpm[isChroma]);
        inc = (byte)(left == MODE_INTRA || top == MODE_INTRA ? 1 : 0);
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), PRED_MODE_FLAG + inc);
    }

    internal static int VvcPredModePltFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), PRED_MODE_PLT_FLAG);
    }

    internal static int VvcIntraBdpcmLumaFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), INTRA_BDPCM_LUMA_FLAG);
    }

    internal static int VvcIntraBdpcmLumaDirFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), INTRA_BDPCM_LUMA_DIR_FLAG);
    }

    internal static int VvcIntraBdpcmChromaFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), INTRA_BDPCM_CHROMA_FLAG);
    }

    internal static int VvcIntraBdpcmChromaDirFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), INTRA_BDPCM_CHROMA_DIR_FLAG);
    }

    internal static int VvcCuSkipFlag(VvcLocal lc, HPtr<byte> cuSkipFlag)
    {
        int inc = GetInc(lc, cuSkipFlag);
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), CU_SKIP_FLAG + inc);
    }

    internal static int VvcPredModeIbcFlag(VvcLocal lc, int isChroma)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        byte leftMode = MODE_INTER, topMode = MODE_INTER;
        int inc = 0;

        GetLeftTop(lc, new Ptr<byte>(ref leftMode), new Ptr<byte>(ref topMode), cu.X0, cu.Y0, fc.Tab.Cpm[isChroma], fc.Tab.Cpm[isChroma]);
        inc = (leftMode == MODE_IBC ? 1 : 0) + (topMode == MODE_IBC ? 1 : 0);
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), PRED_MODE_IBC_FLAG + inc);
    }

    internal static byte GetMipInc(VvcLocal lc, HPtr<byte> ctx)
    {
        byte left = 0, top = 0;
        GetLeftTop(lc, new Ptr<byte>(ref left), new Ptr<byte>(ref top), lc.Cu.X0, lc.Cu.Y0, ctx, ctx);
        return (byte)((left & 1) + (top & 1));
    }

    internal static int VvcIntraMipFlag(VvcLocal lc, HPtr<byte> intraMipFlag)
    {
        int w = lc.Cu.CbWidth;
        int h = lc.Cu.CbHeight;
        int inc = w > h * 2 || h > w * 2 ? 3 : GetMipInc(lc, intraMipFlag);
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), INTRA_MIP_FLAG + inc);
    }

    internal static int VvcIntraMipTransposedFlag(VvcLocal lc)
    {
        return GetCabacBypass(lc.Ep.Cc);
    }

    internal static int VvcIntraMipMode(VvcLocal lc)
    {
        int w = lc.Cu.CbWidth;
        int h = lc.Cu.CbHeight;
        int cMax = w == 4 && h == 4 ? 15 : w == 4 || h == 4 || (w == 8 && h == 8) ? 7 : 5;
        return TruncatedBinaryDecode(lc, cMax);
    }

    internal static int VvcIntraLumaRefIdx(VvcLocal lc)
    {
        int i = 0;
        for (i = 0; i < 2; i++)
        {
            if (VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), INTRA_LUMA_REF_IDX + i) == 0)
                return i;
        }
        return i;
    }

    internal static int VvcIntraSubpartitionsModeFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), INTRA_SUBPARTITIONS_MODE_FLAG);
    }

    internal static int VvcIspSplitType(VvcLocal lc, int intraSubpartitionsModeFlag)
    {
        if (intraSubpartitionsModeFlag == 0)
            return ISP_NO_SPLIT;
        return 1 + VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), INTRA_SUBPARTITIONS_SPLIT_FLAG);
    }

    internal static int VvcIntraLumaMpmFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), INTRA_LUMA_MPM_FLAG);
    }

    internal static int VvcIntraLumaNotPlanarFlag(VvcLocal lc, int intraSubpartitionsModeFlag)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), INTRA_LUMA_NOT_PLANAR_FLAG + (intraSubpartitionsModeFlag == 0 ? 1 : 0));
    }

    internal static int VvcIntraLumaMpmIdx(VvcLocal lc)
    {
        int i = 0;
        for (i = 0; i < 4 && GetCabacBypass(lc.Ep.Cc) != 0; i++)
        {
        }
        // nothing
        return i;
    }

    internal static int VvcIntraLumaMpmRemainder(VvcLocal lc)
    {
        return TruncatedBinaryDecode(lc, 60);
    }

    internal static int VvcCclmModeFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), CCLM_MODE_FLAG);
    }

    internal static int VvcCclmModeIdx(VvcLocal lc)
    {
        if (VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), CCLM_MODE_IDX) == 0)
            return 0;
        return GetCabacBypass(lc.Ep.Cc) + 1;
    }

    internal static int VvcIntraChromaPredMode(VvcLocal lc)
    {
        if (VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), INTRA_CHROMA_PRED_MODE) == 0)
            return 4;
        return GetCabacBypass(lc.Ep.Cc) << 1 | GetCabacBypass(lc.Ep.Cc);
    }

    internal static int VvcPalettePredictorRun(VvcLocal lc, int max)
    {
        return KthOrderEgkDecode(lc.Ep.Cc, 0, max);
    }

    internal static int VvcNumSignalledPaletteEntries(VvcLocal lc, int max)
    {
        return KthOrderEgkDecode(lc.Ep.Cc, 0, max);
    }

    internal static int VvcNewPaletteEntries(VvcLocal lc, int bitDepth)
    {
        return FixedLengthDecode(lc.Ep.Cc, bitDepth);
    }

    internal static bool VvcPaletteEscapeValPresentFlag(VvcLocal lc)
    {
        return GetCabacBypass(lc.Ep.Cc) != 0;
    }

    internal static bool VvcPaletteTransposeFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), PALETTE_TRANSPOSE_FLAG) != 0;
    }

    internal static bool VvcRunCopyFlag(VvcLocal lc, int prevRunType, int prevRunPosition, int curPos)
    {
        Span<byte> runLeftLut = [0, 1, 2, 3, 4];
        Span<byte> runTopLut = [5, 6, 6, 7, 7];

        int binDist = curPos - prevRunPosition - 1;
        Ptr<byte> runLut = (prevRunType == 1 ? runTopLut.P() : runLeftLut.P());
        byte ctxInc = (byte)(binDist <= 4 ? runLut[binDist] : runLut[4]);

        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), RUN_COPY_FLAG + ctxInc) != 0;
    }

    internal static bool VvcCopyAbovePaletteIndicesFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), COPY_ABOVE_PALETTE_INDICES_FLAG) != 0;
    }

    internal static int VvcPaletteIdxIdc(VvcLocal lc, int maxPaletteIndex, bool adjust)
    {
        return TruncatedBinaryDecode(lc, maxPaletteIndex - (int)(adjust ? 1 : 0));
    }

    internal static int VvcPaletteEscapeVal(VvcLocal lc, int max)
    {
        return KthOrderEgkDecode(lc.Ep.Cc, 5, max);
    }

    internal static int VvcGeneralMergeFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), GENERAL_MERGE_FLAG);
    }

    internal static int GetInterFlagInc(VvcLocal lc, int x0, int y0)
    {
        byte leftMerge = 0, topMerge = 0;
        byte leftAffine = 0, topAffine = 0;
        VvcFrameCtx fc = lc.Fc;

        GetLeftTop(lc, new Ptr<byte>(ref leftMerge), new Ptr<byte>(ref topMerge), x0, y0, fc.Tab.Msf, fc.Tab.Msf);
        GetLeftTop(lc, new Ptr<byte>(ref leftAffine), new Ptr<byte>(ref topAffine), x0, y0, fc.Tab.Iaf, fc.Tab.Iaf);
        return (leftMerge != 0 || leftAffine != 0 ? 1 : 0) + (topMerge + topAffine);
    }

    internal static int VvcMergeSubblockFlag(VvcLocal lc)
    {
        int inc = GetInterFlagInc(lc, lc.Cu.X0, lc.Cu.Y0);
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), MERGE_SUBBLOCK_FLAG + inc);
    }

    internal static int VvcMergeSubblockIdx(VvcLocal lc, int maxNumSubblockMergeCand)
    {
        int i = 0;
        if (VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), MERGE_SUBBLOCK_IDX) == 0)
            return 0;
        for (i = 1; i < maxNumSubblockMergeCand - 1 && GetCabacBypass(lc.Ep.Cc) != 0; i++)
        {
        }
        // nothing
        return i;
    }

    internal static int VvcRegularMergeFlag(VvcLocal lc, int cuSkipFlag)
    {
        int inc = cuSkipFlag == 0 ? 1 : 0;
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), REGULAR_MERGE_FLAG + inc);
    }

    internal static int VvcMmvdMergeFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), MMVD_MERGE_FLAG);
    }

    internal static int VvcMmvdCandFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), MMVD_CAND_FLAG);
    }

    internal static int MmvdDistanceIdxDecode(VvcLocal lc)
    {
        int i = 0;
        if (VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), MMVD_DISTANCE_IDX) == 0)
            return 0;
        for (i = 1; i < 7 && GetCabacBypass(lc.Ep.Cc) != 0; i++)
        {
        }
        // nothing
        return i;
    }

    internal static int MmvdDirectionIdxDecode(VvcLocal lc)
    {
        return GetCabacBypass(lc.Ep.Cc) << 1 | GetCabacBypass(lc.Ep.Cc);
    }

    internal static void VvcMmvdOffsetCoding(VvcLocal lc, Ptr<Mv> mmvdOffset, int phMmvdFullpelOnlyFlag)
    {
        int shift = phMmvdFullpelOnlyFlag != 0 ? 4 : 2;
        int mmvdDistance = 1 << MmvdDistanceIdxDecode(lc) + shift;
        int mmvdDirectionIdx = MmvdDirectionIdxDecode(lc);
        Span<int> mmvdSigns = [1, 0, -1, 0, 0, 1, 0, -1];
        mmvdOffset.V.X = mmvdDistance * mmvdSigns[mmvdDirectionIdx * 2];
        mmvdOffset.V.Y = mmvdDistance * mmvdSigns[mmvdDirectionIdx * 2 + 1];
    }

    internal static int GetLumaPredMode(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        int predMode = 0;

        if (cu.TreeType != DUAL_TREE_CHROMA)
            predMode = cu.PredMode;
        else
        {
            int xCb = cu.X0 >> fc.Ps.Sps.MinCbLog2SizeY;
            int yCb = cu.Y0 >> fc.Ps.Sps.MinCbLog2SizeY;
            int minCbWidth = fc.Ps.Pps.MinCbWidth;
            predMode = fc.Tab.Cpm[0][yCb * minCbWidth + xCb];
        }
        return predMode;
    }

    internal static int VvcMergeIdx(VvcLocal lc)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        bool isIbc = GetLumaPredMode(lc) == MODE_IBC;
        int cMax = (isIbc ? sps.MaxNumIbcMergeCand : sps.MaxNumMergeCand) - 1;
        int i = 0;

        if (VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), MERGE_IDX) == 0)
            return 0;

        for (i = 1; i < cMax && GetCabacBypass(lc.Ep.Cc) != 0; i++)
        {
        }
        // nothing
        return i;
    }

    internal static int VvcMergeGpmPartitionIdx(VvcLocal lc)
    {
        return FixedLengthDecode(lc.Ep.Cc, 6);
    }

    internal static int VvcMergeGpmIdx(VvcLocal lc, int idx)
    {
        int cMax = lc.Fc.Ps.Sps.MaxNumGpmMergeCand - idx - 1;
        int i = 0;

        if (VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), MERGE_IDX) == 0)
            return 0;

        for (i = 1; i < cMax && GetCabacBypass(lc.Ep.Cc) != 0; i++)
        {
        }

        // nothing
        return i;
    }

    internal static int VvcCiipFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), CIIP_FLAG);
    }

    internal static int VvcPredFlag(VvcLocal lc, int isB)
    {
        int w = lc.Cu.CbWidth;
        int h = lc.Cu.CbHeight;
        if (isB == 0)
            return PF_L0;
        if (w + h > 12)
        {
            int log2 = 31 - BitOperations.LeadingZeroCount((uint)(uint)(w | 1)) + (31 - BitOperations.LeadingZeroCount((uint)(uint)(h | 1)));
            int inc = 7 - (1 + log2 >> 1);
            if (VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), INTER_PRED_IDC + inc) != 0)
                return PF_BI;
        }
        return PF_L0 + VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), INTER_PRED_IDC + 5);
    }

    internal static int VvcInterAffineFlag(VvcLocal lc)
    {
        int inc = GetInterFlagInc(lc, lc.Cu.X0, lc.Cu.Y0);
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), INTER_AFFINE_FLAG + inc);
    }

    internal static int VvcCuAffineTypeFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), CU_AFFINE_TYPE_FLAG);
    }

    internal static int VvcSymMvdFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), SYM_MVD_FLAG);
    }

    internal static int VvcRefIdxLx(VvcLocal lc, byte nbRefs)
    {
        int cMax = nbRefs - 1;
        int maxCtx = Min(cMax, 2);
        int i = 0;

        while (i < maxCtx && VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), REF_IDX_LX + i) != 0)
            i++;
        if (i == 2)
        {
            while (i < cMax && GetCabacBypass(lc.Ep.Cc) != 0)
                i++;
        }
        return i;
    }

    internal static int VvcAbsMvdGreater0Flag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), ABS_MVD_GREATER0_FLAG);
    }

    internal static int VvcAbsMvdGreater1Flag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), ABS_MVD_GREATER1_FLAG);
    }

    internal static int VvcAbsMvdMinus2(VvcLocal lc)
    {
        return LimitedKthOrderEgkDecode(lc.Ep.Cc, 1, 15, 17);
    }

    internal static int VvcMvdSignFlag(VvcLocal lc)
    {
        return GetCabacBypass(lc.Ep.Cc);
    }

    internal static int VvcMvpLxFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), MVP_LX_FLAG);
    }

    internal static int AmvrFlag(VvcLocal lc, int interAffineFlag)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), AMVR_FLAG + interAffineFlag);
    }

    internal static int AmvrPrecisionIdx(VvcLocal lc, int inc, int cMax)
    {
        int i = 0;
        if (VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), AMVR_PRECISION_IDX + inc) == 0)
            return 0;
        i++;
        if (i < cMax && VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), AMVR_PRECISION_IDX + 1) != 0)
            i++;
        return i;
    }

    internal static int VvcAmvrShift(VvcLocal lc, int interAffineFlag, int predMode, int hasAmvrFlag)
    {
        int amvrShift = 2;
        if (hasAmvrFlag != 0)
        {
            if (predMode == MODE_IBC || AmvrFlag(lc, interAffineFlag) != 0)
            {
                int idx = 0;
                if (interAffineFlag != 0)
                {
                    idx = AmvrPrecisionIdx(lc, 2, 1);
                    amvrShift = idx * 4;
                }
                else if (predMode == MODE_IBC)
                {
                    idx = AmvrPrecisionIdx(lc, 1, 1);
                    amvrShift = 4 + idx * 2;
                }
                else
                {
                    idx = AmvrPrecisionIdx(lc, 0, 2);
                    amvrShift = VvcAmvrShiftShifts[idx];
                }
            }
        }
        return amvrShift;
    }

    internal static int VvcBcwIdx(VvcLocal lc, int noBackwardPredFlag)
    {
        int cMax = noBackwardPredFlag != 0 ? 4 : 2;
        int i = 1;
        if (VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), BCW_IDX) == 0)
            return 0;
        while (i < cMax && GetCabacBypass(lc.Ep.Cc) != 0)
            i++;
        return i;
    }

    internal static int VvcTuCbCodedFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), TU_CB_CODED_FLAG + lc.Cu.BdpcmFlag[1]);
    }

    internal static int VvcTuCrCodedFlag(VvcLocal lc, int tuCbCodedFlag)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), TU_CR_CODED_FLAG + (lc.Cu.BdpcmFlag[1] != 0 ? 2 : tuCbCodedFlag));
    }

    internal static int VvcTuYCodedFlag(VvcLocal lc)
    {
        CodingUnit cu = lc.Cu;
        int inc = 0;
        if (cu.BdpcmFlag[0] != 0)
            inc = 1;
        else if (cu.IspSplitType == ISP_NO_SPLIT)
            inc = 0;
        else
            inc = 2 + lc.Parse.PrevTuCbfY;
        lc.Parse.PrevTuCbfY = VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), TU_Y_CODED_FLAG + inc);
        return lc.Parse.PrevTuCbfY;
    }

    internal static int VvcCuActEnabledFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), CU_ACT_ENABLED_FLAG);
    }

    internal static int VvcCuQpDeltaAbs(VvcLocal lc)
    {
        int v = 0, i = 0, k = 0;
        if (VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), CU_QP_DELTA_ABS) == 0)
            return 0;

        // prefixVal
        for (v = 1; v < 5 && VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), CU_QP_DELTA_ABS + 1) != 0; v++)
        {
        }
        // nothing
        if (v < 5)
            return v;

        // 9.3.3.5 k-th order Exp-Golomb binarization process
        // suffixVal
        // CuQpDeltaVal shall in the range of −( 32 + QpBdOffset / 2 ) to +( 31 + QpBdOffset / 2 )
        // so k = 6 should enough
        for (k = 0; k < 6 && GetCabacBypass(lc.Ep.Cc) != 0; k++)
        {
        }
        // nothing
        i = (1 << k) - 1;
        v = 0;
        while (k-- != 0)
            v = (v << 1) + GetCabacBypass(lc.Ep.Cc);
        v += i;

        return v + 5;
    }

    internal static int VvcCuQpDeltaSignFlag(VvcLocal lc)
    {
        return GetCabacBypass(lc.Ep.Cc);
    }

    internal static int VvcCuChromaQpOffsetFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), CU_CHROMA_QP_OFFSET_FLAG);
    }

    internal static int VvcCuChromaQpOffsetIdx(VvcLocal lc)
    {
        int cMax = lc.Fc.Ps.Pps.R.PpsChromaQpOffsetListLenMinus1;
        int i = 0;
        for (i = 0; i < cMax && VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), CU_CHROMA_QP_OFFSET_IDX) != 0; i++)
        {
        }
        // nothing
        return i;
    }

    internal static int LastSignificantCoeffXyPrefix(VvcLocal lc, int log2TbSize, int log2ZoTbSize, int cIdx, int ctx)
    {
        int i = 0;
        int max = (log2ZoTbSize << 1) - 1;
        int ctxOffset = 0, ctxShift = 0;
        if (log2TbSize == 0)
            return 0;
        if (cIdx == 0)
        {
            Span<int> offsetY = [0, 0, 3, 6, 10, 15];
            ctxOffset = offsetY[log2TbSize - 1];
            ctxShift = log2TbSize + 1 >> 2;
        }
        else
        {
            Span<int> shifts = [0, 0, 0, 1, 2, 2, 2];
            ctxOffset = 20;
            ctxShift = shifts[log2TbSize];
        }
        while (i < max && VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), ctx + (i >> ctxShift) + ctxOffset) != 0)
            i++;
        return i;
    }

    internal static int LastSignificantCoeffXPrefixDecode(VvcLocal lc, int log2TbWidth, int log2ZoTbWidth, int cIdx)
    {
        return LastSignificantCoeffXyPrefix(lc, log2TbWidth, log2ZoTbWidth, cIdx, LAST_SIG_COEFF_X_PREFIX);
    }

    internal static int LastSignificantCoeffYPrefixDecode(VvcLocal lc, int log2TbHeight, int log2ZoTbHeight, int cIdx)
    {
        return LastSignificantCoeffXyPrefix(lc, log2TbHeight, log2ZoTbHeight, cIdx, LAST_SIG_COEFF_Y_PREFIX);
    }

    internal static int LastSigCoeffSuffixDecode(VvcLocal lc, int lastSignificantCoeffYPrefix)
    {
        int length = (lastSignificantCoeffYPrefix >> 1) - 1;
        int value = GetCabacBypass(lc.Ep.Cc);

        for (int i = 1; i < length; i++)
            value = value << 1 | GetCabacBypass(lc.Ep.Cc);
        return value;
    }

    internal static int VvcTuJointCbcrResidualFlag(VvcLocal lc, int tuCbCodedFlag, int tuCrCodedFlag)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), TU_JOINT_CBCR_RESIDUAL_FLAG + 2 * tuCbCodedFlag + tuCrCodedFlag - 1);
    }

    internal static int VvcTransformSkipFlag(VvcLocal lc, int inc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), TRANSFORM_SKIP_FLAG + inc);
    }

    /// <summary>9.3.4.2.7 Derivation process for the variables locNumSig, locSumAbsPass1</summary>
    internal static int GetLocalSum(HPtr<int> level, int w, int h, int xc, int yc, int histValue)
    {
        int locSum = 3 * histValue;
        level += w * yc + xc;
        if (xc < w - 1)
        {
            locSum += level[1];
            if (xc < w - 2)
                locSum += level[2] - histValue;
            if (yc < h - 1)
                locSum += level[w + 1] - histValue;
        }
        if (yc < h - 1)
        {
            locSum += level[w];
            if (yc < h - 2)
                locSum += level[(w << 1)] - histValue;
        }
        return locSum;
    }

    internal static void UpdatePass1Context(HPtr<ushort> ctx, int stride, int level)
    {
        uint c = (uint)(level + (level - 1 << 8));

        ctx[-1] += (ushort)c;
        ctx[-2] += (ushort)c;
        ctx[-stride] += (ushort)c;
        ctx[-stride - 1] += (ushort)c;
        ctx[-2 * stride] += (ushort)c;
    }

    /// <summary>9.3.4.2.7 Derivation process for the variables locNumSig, locSumAbsPass1</summary>
    internal static int GetLocalSumTs(HPtr<byte> level, int w, int xc, int yc)
    {
        int locSum = 0;
        level += w * yc + xc;
        if (xc > 0)
            locSum += level[-1] != 0 ? 1 : 0;
        if (yc > 0)
            locSum += level[-w] != 0 ? 1 : 0;
        return locSum;
    }

    internal static int GetGtxFlagInc(int cIdx, int d, int localSum, int last)
    {
        int inc = 0;
        if (last != 0)
        {
            Span<int> incs = [0, 21, 21];
            inc = incs[cIdx];
        }
        else
        {
            int offset = Min(localSum, 4);

            if (cIdx == 0)
                inc = 1 + offset + (d == 0 ? 15 : d < 3 ? 10 : d < 10 ? 5 : 0);
            else
                inc = 22 + offset + (d == 0 ? 5 : 0);
        }
        return inc;
    }

    internal static int AbsLevelGtxFlagDecode(VvcLocal lc, int inc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), ABS_LEVEL_GTX_FLAG + inc);
    }

    internal static int ParLevelFlagDecode(VvcLocal lc, int inc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), PAR_LEVEL_FLAG + inc);
    }

    internal static int ParLevelFlagTsDecode(VvcLocal lc)
    {
        int inc = 32;
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), PAR_LEVEL_FLAG + inc);
    }

    internal static int SbCodedFlagDecode(VvcLocal lc, HPtr<byte> sbCodedFlag, ResidualCoding rc, int xs, int ys)
    {
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        TransformBlock tb = rc.Tb;
        int w = rc.WidthInSbs;
        int h = rc.HeightInSbs;
        int inc = 0;

        if (tb.Ts != 0 && rsh.ShTsResidualCodingDisabledFlag == 0)
        {
            int left = xs > 0 ? sbCodedFlag[-1] : 0;
            int above = ys > 0 ? sbCodedFlag[-w] : 0;
            inc = left + above + 4;
        }
        else
        {
            int right = xs < w - 1 ? sbCodedFlag[1] : 0;
            int bottom = ys < h - 1 ? sbCodedFlag[w] : 0;
            inc = (right | bottom) + (tb.CIdx != 0 ? 2 : 0);
        }
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), SB_CODED_FLAG + inc);
    }

    internal static int SigCoeffFlagTsDecode(VvcLocal lc, ResidualCoding rc, int xc, int yc)
    {
        int localNumSig = GetLocalSumTs(rc.AbsLevelPass1.H(), rc.Tb.TbWidth, xc, yc);
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), SIG_COEFF_FLAG + 60 + localNumSig);
    }

    internal static int SigCoeffFlagDecode(VvcLocal lc, int cIdx, int d, int qstate, int locSumAbsPass1)
    {
        int offset = Min(locSumAbsPass1 + 1 >> 1, 3);
        int state = Max(0, qstate - 1);
        int inc = cIdx == 0 ? 12 * state + offset + (d < 2 ? 8 : d < 5 ? 4 : 0) : 36 + 8 * state + offset + (d < 2 ? 4 : 0);
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), SIG_COEFF_FLAG + inc);
    }

    internal static int AbsGetRiceParam(VvcLocal lc, ResidualCoding rc, int xc, int yc, int baseLevel)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        TransformBlock tb = rc.Tb;
        Span<int> riceParams = [0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 3, 3, 3, 3];
        int locSumAbs = 0;
        int shiftVal = 0;

        locSumAbs = GetLocalSum(rc.AbsLevel.H(), tb.TbWidth, tb.TbHeight, xc, yc, rc.HistValue);

        if (sps.R.SpsRrcRiceExtensionFlag == 0)
            shiftVal = 0;
        else
            shiftVal = 31 - BitOperations.LeadingZeroCount((uint)(uint)(Max(Min(locSumAbs, 2048), 8) | 1)) - 3 & ~1;

        locSumAbs = (int)ClipUIntP2((locSumAbs >> shiftVal) - baseLevel * 5, 5);

        return riceParams[locSumAbs] + shiftVal;
    }

    internal static int AbsDecode(VvcLocal lc, int cRiceParam)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        int max_bin = 6;
        int prefix = 0;
        int suffix = 0;

        while (prefix < max_bin && GetCabacBypass(lc.Ep.Cc) != 0)
            prefix++;
        if (prefix < max_bin)
        {
            for (int i = 0; i < cRiceParam; i++)
                suffix = suffix << 1 | GetCabacBypass(lc.Ep.Cc);
        }
        else
            suffix = LimitedKthOrderEgkDecode(lc.Ep.Cc, cRiceParam + 1, 26 - sps.Log2TransformRange, sps.Log2TransformRange);
        return suffix + (prefix << cRiceParam);
    }

    internal static int AbsRemainderDecode(VvcLocal lc, ResidualCoding rc, int xc, int yc)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        Span<int> baseLevel = [4, 4, 4, 4, 3, 2, 2, 1];
        int cRiceParam = AbsGetRiceParam(lc, rc, xc, yc, baseLevel[sps.R.SpsRrcRiceExtensionFlag * 4 + (sps.BitDepth > 12 ? 1 : 0) * 2 + (rsh.ShSliceType == VVC_SLICE_TYPE_I ? 1 : 0)]);
        int rem = AbsDecode(lc, cRiceParam);

        return rem;
    }

    internal static int AbsRemainderTsDecode(VvcLocal lc, ResidualCoding rc, int xc, int yc)
    {
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        int cRiceParam = rsh.ShTsResidualCodingRiceIdxMinus1 + 1;
        int rem = AbsDecode(lc, cRiceParam);

        return rem;
    }

    internal static int CoeffSignFlagDecode(VvcLocal lc)
    {
        return GetCabacBypass(lc.Ep.Cc);
    }

    /// <summary>9.3.4.2.10 Derivation process of ctxInc for the syntax element coeff_sign_flag for transform skip mode</summary>
    internal static int CoeffSignFlagTsDecode(VvcLocal lc, CodingUnit cu, ResidualCoding rc, int xc, int yc)
    {
        TransformBlock tb = rc.Tb;
        int w = tb.TbWidth;
        HPtr<sbyte> level = rc.CoeffSignLevel.H(yc * w + xc);
        int leftSign = xc != 0 ? level[-1] : 0;
        int aboveSign = yc != 0 ? level[-w] : 0;
        int bdpcmFlag = cu.BdpcmFlag[tb.CIdx];
        int inc = 0;

        if (leftSign == -aboveSign)
            inc = bdpcmFlag != 0 ? 3 : 0;
        else if (leftSign >= 0 && aboveSign >= 0)
            inc = bdpcmFlag != 0 ? 4 : 1;
        else
            inc = bdpcmFlag != 0 ? 5 : 2;
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), COEFF_SIGN_FLAG + inc);
    }

    internal static int AbsLevelGt1FlagTsDecode(VvcLocal lc, CodingUnit cu, ResidualCoding rc, int xc, int yc)
    {
        TransformBlock tb = rc.Tb;
        int inc = 0;

        if (cu.BdpcmFlag[tb.CIdx] != 0)
            inc = 67;
        else
            inc = 64 + GetLocalSumTs(rc.AbsLevelPass1.H(), tb.TbWidth, xc, yc);
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), ABS_LEVEL_GTX_FLAG + inc);
    }

    internal static int AbsLevelGtxFlagTsDecode(VvcLocal lc, int j)
    {
        int inc = 67 + j;
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), ABS_LEVEL_GTX_FLAG + inc);
    }

    internal static int DecAbsLevelDecode(VvcLocal lc, ResidualCoding rc, int xc, int yc, Ptr<int> absLevel)
    {
        int cRiceParam = AbsGetRiceParam(lc, rc, xc, yc, 0);
        int decAbsLevel = AbsDecode(lc, cRiceParam);
        int zeroPos = (rc.Qstate < 2 ? 1 : 2) << cRiceParam;

        absLevel[0] = 0;
        if (decAbsLevel != zeroPos)
        {
            absLevel[0] = decAbsLevel;
            if (decAbsLevel < zeroPos)
                absLevel[0] += 1;
        }
        return decAbsLevel;
    }

    internal static void EpUpdateHist(EntryPoint ep, ResidualCoding rc, int remainder, int addin)
    {
        HPtr<int> stat = ep.StatCoeff.H(rc.Tb.CIdx);
        if (rc.UpdateHist != 0 && remainder > 0)
        {
            stat[0] = stat[0] + (31 - BitOperations.LeadingZeroCount((uint)(uint)(remainder | 1))) + addin >> 1;
            rc.UpdateHist = 0;
        }
    }

    internal static void InitResidualCoding(VvcLocal lc, ResidualCoding rc, int log2ZoTbWidth, int log2ZoTbHeight, TransformBlock tb)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        int log2SbW = Min(log2ZoTbWidth, log2ZoTbHeight) < 2 ? 1 : 2;
        int log2SbH = log2SbW;

        if (log2ZoTbWidth + log2ZoTbHeight > 3)
        {
            if (log2ZoTbWidth < 2)
            {
                log2SbW = log2ZoTbWidth;
                log2SbH = 4 - log2SbW;
            }
            else if (log2ZoTbHeight < 2)
            {
                log2SbH = log2ZoTbHeight;
                log2SbW = 4 - log2SbH;
            }
        }
        rc.Log2SbW = log2SbW;
        rc.Log2SbH = log2SbH;
        rc.NumSbCoeff = 1 << log2SbW + log2SbH;
        rc.LastSubBlock = (1 << log2ZoTbWidth + log2ZoTbHeight - (log2SbW + log2SbH)) - 1;
        rc.HistValue = sps.R.SpsPersistentRiceAdaptationEnabledFlag != 0 ? 1 << lc.Ep.StatCoeff[tb.CIdx] : 0;
        rc.UpdateHist = sps.R.SpsPersistentRiceAdaptationEnabledFlag != 0 ? 1 : 0;
        rc.RemBinsPass1 = (1 << log2ZoTbWidth + log2ZoTbHeight) * 7 >> 2;

        rc.SbScanXOff = VvcDiagScanX.H((log2ZoTbWidth - log2SbW) * 1280 + (log2ZoTbHeight - log2SbH) * 256);
        rc.SbScanYOff = VvcDiagScanY.H((log2ZoTbWidth - log2SbW) * 1280 + (log2ZoTbHeight - log2SbH) * 256);

        rc.ScanXOff = VvcDiagScanX.H(log2SbW * 1280 + log2SbH * 256);
        rc.ScanYOff = VvcDiagScanY.H(log2SbW * 1280 + log2SbH * 256);

        rc.InferSbCbf = 1;

        rc.WidthInSbs = 1 << log2ZoTbWidth - log2SbW;
        rc.HeightInSbs = 1 << log2ZoTbHeight - log2SbH;
        rc.NbSbs = rc.WidthInSbs * rc.HeightInSbs;

        rc.LastScanPos = rc.NumSbCoeff;
        rc.Qstate = 0;

        rc.Tb = tb;
    }

    internal static int ResidualTsCodingSubblock(VvcLocal lc, ResidualCoding rc, int i)
    {
        CodingUnit cu = lc.Cu;
        TransformBlock tb = rc.Tb;
        int bdpcmFlag = cu.BdpcmFlag[tb.CIdx];
        int xs = rc.SbScanXOff[i];
        int ys = rc.SbScanYOff[i];
        HPtr<byte> sbCodedFlag = rc.SbCodedFlag.H(ys * rc.WidthInSbs + xs);
        bool inferSbSigCoeffFlag = true;
        int lastScanPosPass1 = -1, lastScanPosPass2 = -1, n = 0;
        InlineArray16<int> absLevelGtxFlagBuf = default;
        Span<int> absLevelGtxFlag = absLevelGtxFlagBuf;
        InlineArray16<int> absLevelPass2Buf = default;
        Span<int> absLevelPass2 = absLevelPass2Buf;    // AbsLevelPass2

        if (i != rc.LastSubBlock || rc.InferSbCbf == 0)
            sbCodedFlag[0] = (byte)SbCodedFlagDecode(lc, sbCodedFlag, rc, xs, ys);
        else
            sbCodedFlag[0] = 1;
        if (sbCodedFlag[0] != 0 && i < rc.LastSubBlock)
            rc.InferSbCbf = 0;

        // first scan pass
        for (n = 0; n < rc.NumSbCoeff && rc.RemBinsPass1 >= 4; n++)
        {
            int xc = (xs << rc.Log2SbW) + rc.ScanXOff[n];
            int yc = (ys << rc.Log2SbH) + rc.ScanYOff[n];
            int off = yc * tb.TbWidth + xc;
            HPtr<byte> absLevelPass1 = rc.AbsLevelPass1.H(off);
            HPtr<sbyte> coeffSignLevel = rc.CoeffSignLevel.H(off);
            int sigCoeffFlag = 0;
            int parLevelFlag = 0;

            absLevelGtxFlag[n] = 0;
            lastScanPosPass1 = n;
            if (sbCodedFlag[0] != 0 && (n != rc.NumSbCoeff - 1 || !inferSbSigCoeffFlag))
            {
                sigCoeffFlag = SigCoeffFlagTsDecode(lc, rc, xc, yc);
                rc.RemBinsPass1--;
                if (sigCoeffFlag != 0)
                    inferSbSigCoeffFlag = false;
            }
            else
                sigCoeffFlag = n == rc.NumSbCoeff - 1 && inferSbSigCoeffFlag && sbCodedFlag[0] != 0 ? 1 : 0;
            coeffSignLevel[0] = 0;
            if (sigCoeffFlag != 0)
            {
                coeffSignLevel[0] = (sbyte)(1 - 2 * CoeffSignFlagTsDecode(lc, cu, rc, xc, yc));
                absLevelGtxFlag[n] = AbsLevelGt1FlagTsDecode(lc, cu, rc, xc, yc);
                rc.RemBinsPass1 -= 2;
                if (absLevelGtxFlag[n] != 0)
                {
                    parLevelFlag = ParLevelFlagTsDecode(lc);
                    rc.RemBinsPass1--;
                }
            }
            absLevelPass1[0] = (byte)(sigCoeffFlag + parLevelFlag + absLevelGtxFlag[n]);
        }

        // greater than x scan pass
        for (n = 0; n < rc.NumSbCoeff && rc.RemBinsPass1 >= 4; n++)
        {
            int xc = (xs << rc.Log2SbW) + rc.ScanXOff[n];
            int yc = (ys << rc.Log2SbH) + rc.ScanYOff[n];
            int off = yc * tb.TbWidth + xc;

            absLevelPass2[n] = rc.AbsLevelPass1[off];
            for (int j = 1; j < 5 && absLevelGtxFlag[n] != 0; j++)
            {
                absLevelGtxFlag[n] = AbsLevelGtxFlagTsDecode(lc, j);
                absLevelPass2[n] += absLevelGtxFlag[n] << 1;
                rc.RemBinsPass1--;
            }
            lastScanPosPass2 = n;
        }

        // remainder scan pass
        for (n = 0; n < rc.NumSbCoeff; n++)
        {
            int xc = (xs << rc.Log2SbW) + rc.ScanXOff[n];
            int yc = (ys << rc.Log2SbH) + rc.ScanYOff[n];
            int off = yc * tb.TbWidth + xc;
            HPtr<byte> absLevelPass1 = rc.AbsLevelPass1.H(off);
            HPtr<int> absLevel = rc.AbsLevel.H(off);
            HPtr<sbyte> coeffSignLevel = rc.CoeffSignLevel.H(off);
            int absRemainder = 0;

            if ((n <= lastScanPosPass2 && absLevelPass2[n] >= 10) || (n > lastScanPosPass2 && n <= lastScanPosPass1 && absLevelPass1[0] >= 2) || (n > lastScanPosPass1 && sbCodedFlag[0] != 0))
                absRemainder = AbsRemainderTsDecode(lc, rc, xc, yc);
            if (n <= lastScanPosPass2)
                absLevel[0] = absLevelPass2[n] + 2 * absRemainder;
            else if (n <= lastScanPosPass1)
                absLevel[0] = absLevelPass1[0] + 2 * absRemainder;
            else
            {
                absLevel[0] = absRemainder;
                if (absRemainder != 0)
                {
                    // n > lastScanPosPass1
                    coeffSignLevel[0] = (sbyte)(1 - 2 * CoeffSignFlagDecode(lc));
                }
            }
            if (bdpcmFlag == 0 && n <= lastScanPosPass1)
            {
                int left = xc > 0 ? absLevel[-1] : 0;
                int above = yc > 0 ? absLevel[-tb.TbWidth] : 0;
                int pred = Max(left, above);

                if (absLevel[0] == 1 && pred > 0)
                    absLevel[0] = pred;
                else if (absLevel[0] > 0 && absLevel[0] <= pred)
                    absLevel[0]--;
            }
            if (absLevel[0] != 0)
            {
                tb.Coeffs[off] = coeffSignLevel[0] * absLevel[0];
                tb.MaxScanX = Max(xc, tb.MaxScanX);
                tb.MaxScanY = Max(yc, tb.MaxScanY);
                tb.MinScanX = Min(xc, tb.MinScanX);
                tb.MinScanY = Min(yc, tb.MinScanY);
            }
            else
                tb.Coeffs[off] = 0;
        }

        return 0;
    }

    internal static int HlsResidualTsCoding(VvcLocal lc, TransformBlock tb)
    {
        ResidualCoding rc = lc.Rc;
        tb.MinScanX = tb.MinScanY = 2147483647;
        InitResidualCoding(lc, rc, tb.Log2TbWidth, tb.Log2TbHeight, tb);
        for (int i = 0; i <= rc.LastSubBlock; i++)
        {
            int ret = ResidualTsCodingSubblock(lc, rc, i);
            if (ret < 0)
                return ret;
        }

        return 0;
    }

    internal static int ResidualCodingSubblock(VvcLocal lc, ResidualCoding rc, int i)
    {
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        TransformBlock tb = rc.Tb;
        InlineArray16<byte> sigIndexBuf = default;
        Span<byte> sigIndex = sigIndexBuf;
        InlineArray16<byte> sigDepBuf = default;
        Span<byte> sigDep = sigDepBuf;
        int nbSignificant = 0;
        int firstPosMode0 = 0, firstPosMode1 = 0;
        bool inferSbDcSigCoeffFlag = false;
        int n = 0, parity = 0;
        InlineArray16<int> absLevelGt2FlagBuf = default;
        Span<int> absLevelGt2Flag = absLevelGt2FlagBuf;
        int stride = rc.Pass1Stride;
        HPtr<ushort> context = rc.Pass1Context.H(2 * stride + 2);
        InlineArray16<int> levelsBuf = default;
        Span<int> levels = levelsBuf;
        int xs = rc.SbScanXOff[i];
        int ys = rc.SbScanYOff[i];
        HPtr<byte> sbCodedFlag = rc.SbCodedFlag.H(ys * rc.WidthInSbs + xs);

        if (i < rc.LastSubBlock && i > 0)
        {
            sbCodedFlag[0] = (byte)SbCodedFlagDecode(lc, sbCodedFlag, rc, xs, ys);
            inferSbDcSigCoeffFlag = true;
        }
        else
            sbCodedFlag[0] = 1;
        if (sbCodedFlag[0] != 0 && (xs > 3 || ys > 3) && tb.CIdx == 0)
            lc.Parse.MtsZeroOutSigCoeffFlag = 0;

        if (sbCodedFlag[0] == 0)
            return 0;

        firstPosMode0 = i == rc.LastSubBlock ? rc.LastScanPos : rc.NumSbCoeff - 1;
        firstPosMode1 = firstPosMode0;
        for (n = firstPosMode0; n >= 0 && rc.RemBinsPass1 >= 4; n--)
        {
            int xc = (xs << rc.Log2SbW) + rc.ScanXOff[n];
            int yc = (ys << rc.Log2SbH) + rc.ScanYOff[n];
            int last = xc == rc.LastSignificantCoeffX && yc == rc.LastSignificantCoeffY ? 1 : 0;
            HPtr<ushort> ctx = context + (yc * stride + xc);
            uint contextValue = (uint)ctx[0];
            int absLevel = 0;
            int sigCoeffFlag = 0;

            absLevelGt2Flag[n] = 0;
            if ((n > 0 || !inferSbDcSigCoeffFlag) && last == 0)
            {
                sigCoeffFlag = SigCoeffFlagDecode(lc, tb.CIdx, xc + yc, rc.Qstate, (int)(contextValue & 255u));
                rc.RemBinsPass1--;
                if (sigCoeffFlag != 0)
                    inferSbDcSigCoeffFlag = false;
            }
            else
                sigCoeffFlag = last != 0 || (rc.ScanXOff[n] == 0 && rc.ScanYOff[n] == 0 && inferSbDcSigCoeffFlag) ? 1 : 0;
            if (sigCoeffFlag != 0)
            {
                int absLevelGt1Flag = 0, parLevelFlag = 0;
                int inc = GetGtxFlagInc(tb.CIdx, xc + yc, (int)(contextValue >> 8), last);
                absLevelGt1Flag = AbsLevelGtxFlagDecode(lc, inc);
                rc.RemBinsPass1--;
                if (absLevelGt1Flag != 0)
                {
                    parLevelFlag = ParLevelFlagDecode(lc, inc);
                    absLevelGt2Flag[n] = AbsLevelGtxFlagDecode(lc, inc + 32);
                    rc.RemBinsPass1 -= 2;
                }
                sigIndex[nbSignificant] = (byte)n;
                sigDep[nbSignificant++] = (byte)(rc.Qstate > 1 ? 1 : 0);

                absLevel = 1 + parLevelFlag + absLevelGt1Flag + (absLevelGt2Flag[n] << 1);
                UpdatePass1Context(ctx, stride, absLevel);
            }
            levels[n] = absLevel;

            if (rsh.ShDepQuantUsedFlag != 0)
                rc.Qstate = QstateTranslateTable[rc.Qstate * 2 + (absLevel & 1)];

            firstPosMode1 = n - 1;
        }
        for (n = firstPosMode0; n > firstPosMode1; n--)
        {
            int xc = (xs << rc.Log2SbW) + rc.ScanXOff[n];
            int yc = (ys << rc.Log2SbH) + rc.ScanYOff[n];
            int pos = yc * tb.TbWidth + xc;
            int absLevel = levels[n];

            if (absLevelGt2Flag[n] != 0)
            {
                int absRemainder = AbsRemainderDecode(lc, rc, xc, yc);
                EpUpdateHist(lc.Ep, rc, absRemainder, 2);
                absLevel += 2 * absRemainder;
            }
            levels[n] = absLevel;
            rc.AbsLevel[pos] = absLevel;
        }
        for (n = firstPosMode1; n >= 0; n--)
        {
            int xc = (xs << rc.Log2SbW) + rc.ScanXOff[n];
            int yc = (ys << rc.Log2SbH) + rc.ScanYOff[n];
            int pos = yc * tb.TbWidth + xc;
            int absLevel = 0;

            if (sbCodedFlag[0] != 0)
            {
                int decAbsLevel = DecAbsLevelDecode(lc, rc, xc, yc, new Ptr<int>(ref absLevel));
                EpUpdateHist(lc.Ep, rc, decAbsLevel, 0);
            }
            levels[n] = absLevel;
            rc.AbsLevel[pos] = absLevel;
            if (absLevel > 0)
            {
                sigIndex[nbSignificant] = (byte)n;
                sigDep[nbSignificant++] = (byte)(rc.Qstate > 1 ? 1 : 0);
            }
            if (rsh.ShDepQuantUsedFlag != 0)
                rc.Qstate = QstateTranslateTable[rc.Qstate * 2 + (absLevel & 1)];
        }

        bool hideLastSign = rsh.ShSignDataHidingUsedFlag != 0 && nbSignificant > 0 && sigIndex[0] - sigIndex[nbSignificant - 1] > 3;

        for (int j = 0; j < nbSignificant; j++)
        {
            int index = sigIndex[j];
            int xc = (xs << rc.Log2SbW) + rc.ScanXOff[index];
            int yc = (ys << rc.Log2SbH) + rc.ScanYOff[index];
            int level = levels[index];
            bool lastSign = hideLastSign && j == nbSignificant - 1;
            int sign = 0;

            if (lastSign)
                sign = 1 - 2 * (rsh.ShDepQuantUsedFlag == 0 && (parity ^ level & 1) != 0 ? 1 : 0);
            else
                sign = 1 - 2 * CoeffSignFlagDecode(lc);

            int pos = yc * tb.TbWidth + xc;
            int coeff = rsh.ShDepQuantUsedFlag != 0 ? (2 * level - sigDep[j]) * sign : level * sign;
            tb.Coeffs[pos] = coeff;
            if (hideLastSign)
                parity ^= level & 1;
            tb.MaxScanX = Max(xc, tb.MaxScanX);
            tb.MaxScanY = Max(yc, tb.MaxScanY);
        }

        return 0;
    }

    internal static int DiagScanPos(int x, int y, int w, int h)
    {
        int d = x + y;
        int dw = d > w ? d - w : 0;
        int firstX = d >= h ? d - h + 1 : 0;

        return (d * (d + 1) - dw * (dw + 1) - firstX * (firstX + 1) >> 1) + x;
    }

    internal static void DeriveLastScanPos(ResidualCoding rc)
    {
        int x = rc.LastSignificantCoeffX;
        int y = rc.LastSignificantCoeffY;
        int sbw = 1 << rc.Log2SbW;
        int sbh = 1 << rc.Log2SbH;

        rc.LastSubBlock = DiagScanPos(x >> rc.Log2SbW, y >> rc.Log2SbH, rc.WidthInSbs, rc.HeightInSbs);
        rc.LastScanPos = DiagScanPos(x & sbw - 1, y & sbh - 1, sbw, sbh);
    }

    internal static void LastSignificantCoeffXYDecode(ResidualCoding rc, VvcLocal lc, int log2ZoTbWidth, int log2ZoTbHeight)
    {
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        TransformBlock tb = rc.Tb;
        int lastSignificantCoeffX = 0, lastSignificantCoeffY = 0;

        lastSignificantCoeffX = LastSignificantCoeffXPrefixDecode(lc, tb.Log2TbWidth, log2ZoTbWidth, tb.CIdx);

        lastSignificantCoeffY = LastSignificantCoeffYPrefixDecode(lc, tb.Log2TbHeight, log2ZoTbHeight, tb.CIdx);

        if (lastSignificantCoeffX > 3)
        {
            int suffix = LastSigCoeffSuffixDecode(lc, lastSignificantCoeffX);
            lastSignificantCoeffX = (1 << (lastSignificantCoeffX >> 1) - 1) * (2 + (lastSignificantCoeffX & 1)) + suffix;
        }
        if (lastSignificantCoeffY > 3)
        {
            int suffix = LastSigCoeffSuffixDecode(lc, lastSignificantCoeffY);
            lastSignificantCoeffY = (1 << (lastSignificantCoeffY >> 1) - 1) * (2 + (lastSignificantCoeffY & 1)) + suffix;
        }
        if (rsh.ShReverseLastSigCoeffFlag != 0)
        {
            lastSignificantCoeffX = (1 << log2ZoTbWidth) - 1 - lastSignificantCoeffX;
            lastSignificantCoeffY = (1 << log2ZoTbHeight) - 1 - lastSignificantCoeffY;
        }
        rc.LastSignificantCoeffX = lastSignificantCoeffX;
        rc.LastSignificantCoeffY = lastSignificantCoeffY;
    }

    internal static int HlsResidualCoding(VvcLocal lc, TransformBlock tb)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        CodingUnit cu = lc.Cu;
        int log2TbWidth = tb.Log2TbWidth;
        int log2TbHeight = tb.Log2TbHeight;
        int cIdx = tb.CIdx;
        int log2ZoTbWidth = 0, log2ZoTbHeight = 0;
        ResidualCoding rc = lc.Rc;

        if (sps.R.SpsMtsEnabledFlag != 0 && cu.SbtFlag != 0 && cIdx == 0 && log2TbWidth == 5 && log2TbHeight < 6)
            log2ZoTbWidth = 4;
        else
            log2ZoTbWidth = Min(log2TbWidth, 5);

        if (sps.R.SpsMtsEnabledFlag != 0 && cu.SbtFlag != 0 && cIdx == 0 && log2TbWidth < 6 && log2TbHeight == 5)
            log2ZoTbHeight = 4;
        else
            log2ZoTbHeight = Min(log2TbHeight, 5);

        InitResidualCoding(lc, rc, log2ZoTbWidth, log2ZoTbHeight, tb);
        LastSignificantCoeffXYDecode(rc, lc, log2ZoTbWidth, log2ZoTbHeight);
        DeriveLastScanPos(rc);

        if (rc.LastSubBlock == 0 && log2TbWidth >= 2 && log2TbHeight >= 2 && tb.Ts == 0 && rc.LastScanPos > 0)
            lc.Parse.LfnstDcOnly = 0;
        if ((rc.LastSubBlock > 0 && log2TbWidth >= 2 && log2TbHeight >= 2) || (rc.LastScanPos > 7 && (log2TbWidth == 2 || log2TbWidth == 3) && log2TbWidth == log2TbHeight))
            lc.Parse.LfnstZeroOutSigCoeffFlag = 0;
        if ((rc.LastSubBlock > 0 || rc.LastScanPos > 0) && cIdx == 0)
            lc.Parse.MtsDcOnly = 0;

        tb.Coeffs.Clear(tb.TbWidth * tb.TbHeight);
        rc.AbsLevel.H().Clear(tb.TbWidth * tb.TbHeight);
        rc.SbCodedFlag.H().Clear(rc.NbSbs);
        rc.Pass1Stride = (1 << log2ZoTbWidth) + 2;
        rc.Pass1Context.H().Clear(((1 << log2ZoTbHeight) + 2) * rc.Pass1Stride);

        for (int i = rc.LastSubBlock; i >= 0; i--)
        {
            int ret = ResidualCodingSubblock(lc, rc, i);
            if (ret < 0)
                return ret;
        }

        return 0;
    }

    internal static int VvcResidualCoding(VvcLocal lc, TransformBlock tb)
    {
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        bool ts = rsh.ShTsResidualCodingDisabledFlag == 0 && tb.Ts != 0;

        return ts ? HlsResidualTsCoding(lc, tb) : HlsResidualCoding(lc, tb);
    }

    internal static int VvcCuCodedFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), CU_CODED_FLAG);
    }

    internal static int VvcSbtFlag(VvcLocal lc)
    {
        int w = lc.Cu.CbWidth;
        int h = lc.Cu.CbHeight;
        int inc = w * h <= 256 ? 1 : 0;
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), CU_SBT_FLAG + inc);
    }

    internal static int VvcSbtQuadFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), CU_SBT_QUAD_FLAG);
    }

    internal static int VvcSbtHorizontalFlag(VvcLocal lc)
    {
        int w = lc.Cu.CbWidth;
        int h = lc.Cu.CbHeight;
        int inc = w == h ? 0 : w < h ? 1 : 2;
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), CU_SBT_HORIZONTAL_FLAG + inc);
    }

    internal static int VvcSbtPosFlag(VvcLocal lc)
    {
        return VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), CU_SBT_POS_FLAG);
    }

    internal static int VvcLfnstIdx(VvcLocal lc, int inc)
    {
        if (VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), LFNST_IDX + inc) == 0)
            return 0;
        if (VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), LFNST_IDX + 2) == 0)
            return 1;
        return 2;
    }

    internal static int VvcMtsIdx(VvcLocal lc)
    {
        int i = 0;
        for (i = 0; i < 4; i++)
        {
            if (VvcGetCabac(lc.Ep.Cc, lc.Ep.CabacState.H(), MTS_IDX + i) == 0)
                return i;
        }
        return i;
    }

    internal static int VvcEndOfSliceFlagDecode(VvcLocal lc)
    {
        return GetCabacTerminate(lc.Ep.Cc);
    }

    internal static int VvcEndOfTileOneBit(VvcLocal lc)
    {
        return GetCabacTerminate(lc.Ep.Cc);
    }

    internal static int VvcEndOfSubsetOneBit(VvcLocal lc)
    {
        return GetCabacTerminate(lc.Ep.Cc);
    }
}
