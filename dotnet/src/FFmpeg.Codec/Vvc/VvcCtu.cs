// Port of libavcodec/vvc/ctu.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using FFmpeg.Codec.CPort;
using FFmpeg.Util;
using static FFmpeg.Codec.CPort.Lib;
using static FFmpeg.Codec.CPort.MpvConst;

namespace FFmpeg.Codec.Vvc;

internal static partial class Vvc
{
    internal static void SetTbSize(VvcFrameCtx fc, TransformBlock tb)
    {
        int xTb = tb.X0 >> MIN_TU_LOG2;
        int yTb = tb.Y0 >> MIN_TU_LOG2;
        int hs = fc.Ps.Sps.Hshift[tb.CIdx];
        int vs = fc.Ps.Sps.Vshift[tb.CIdx];
        int isChroma = tb.CIdx != 0 ? 1 : 0;
        int width = Max(1, tb.TbWidth >> MIN_TU_LOG2 - hs);
        int height = Max(1, tb.TbHeight >> MIN_TU_LOG2 - vs);
        int stride = fc.Ps.Pps.MinTuWidth;
        int off = yTb * stride + xTb;

        FillTab(fc.Tab.TbWidth[isChroma] + off, stride, width, height, (byte)tb.TbWidth);
        FillTab(fc.Tab.TbHeight[isChroma] + off, stride, width, height, (byte)tb.TbHeight);
    }

    internal static void SetTbTab(HPtr<byte> tab, byte v, VvcFrameCtx fc, TransformBlock tb)
    {
        int width = tb.TbWidth << fc.Ps.Sps.Hshift[tb.CIdx];
        int height = tb.TbHeight << fc.Ps.Sps.Vshift[tb.CIdx];

        int stride = fc.Ps.Pps.MinTuWidth;
        int off = (tb.Y0 >> MIN_TU_LOG2) * stride + (tb.X0 >> MIN_TU_LOG2);

        FillTab(tab + off, stride, Max(1, width >> MIN_TU_LOG2), height + MIN_TU_SIZE - 1 >> MIN_TU_LOG2, v);
    }

    /// <summary>8.7.1 Derivation process for quantization parameters</summary>
    internal static int GetQpYPred(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        VvcPps pps = fc.Ps.Pps;
        CodingUnit cu = lc.Cu;
        int ctbLog2Size = sps.CtbLog2SizeY;
        int ctbSizeMask = (1 << ctbLog2Size) - 1;
        int xQg = lc.Parse.CuQgTopLeftX;
        int yQg = lc.Parse.CuQgTopLeftY;
        int minCbWidth = fc.Ps.Pps.MinCbWidth;
        int xCb = cu.X0 >> sps.MinCbLog2SizeY;
        int yCb = cu.Y0 >> sps.MinCbLog2SizeY;
        int rx = cu.X0 >> ctbLog2Size;
        int ry = cu.Y0 >> ctbLog2Size;
        bool inSameCtbA = xQg - 1 >> ctbLog2Size == rx && yQg >> ctbLog2Size == ry;
        bool inSameCtbB = xQg >> ctbLog2Size == rx && yQg - 1 >> ctbLog2Size == ry;
        int qPyPred = 0, qPyA = 0, qPyB = 0;

        if (lc.Na.CandUp != 0)
        {
            bool firstQgInCtu = (xQg & ctbSizeMask) == 0 && (yQg & ctbSizeMask) == 0;
            int qPyUp = (sbyte)fc.Tab.Qp[0][xCb + (yCb - 1) * minCbWidth];
            if (firstQgInCtu && pps.CtbToColBd[(xQg >> ctbLog2Size)] == xQg >> ctbLog2Size)
                return qPyUp;
        }

        // qPy_pred
        qPyPred = lc.Ep.IsFirstQg != 0 ? lc.Sc.Sh.SliceQpY : lc.Ep.QpY;

        // qPy_b
        if (lc.Na.CandUp == 0 || !inSameCtbB)
            qPyB = qPyPred;
        else
            qPyB = (sbyte)fc.Tab.Qp[0][xCb + (yCb - 1) * minCbWidth];

        // qPy_a
        if (lc.Na.CandLeft == 0 || !inSameCtbA)
            qPyA = qPyPred;
        else
            qPyA = (sbyte)fc.Tab.Qp[0][xCb - 1 + yCb * minCbWidth];

        return qPyA + qPyB + 1 >> 1;
    }

    internal static void SetCbTab(VvcLocal lc, HPtr<byte> tab, byte v)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcPps pps = fc.Ps.Pps;
        CodingUnit cu = lc.Cu;
        int log2MinCbSize = fc.Ps.Sps.MinCbLog2SizeY;
        int xCb = cu.X0 >> log2MinCbSize;
        int yCb = cu.Y0 >> log2MinCbSize;
        int cbWidth = cu.CbWidth;
        int cbHeight = cu.CbHeight;
        int off = yCb * pps.MinCbWidth + xCb;

        FillTab(tab + off, pps.MinCbWidth, cbWidth >> log2MinCbSize, cbHeight >> log2MinCbSize, v);
    }

    internal static int SetQpY(VvcLocal lc, int x0, int y0, int hasQpDelta)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        EntryPoint ep = lc.Ep;
        CodingUnit cu = lc.Cu;
        int cuQpDelta = 0;

        if (lc.Fc.Ps.Pps.R.PpsCuQpDeltaEnabledFlag == 0)
            ep.QpY = lc.Sc.Sh.SliceQpY;
        else if (ep.IsFirstQg != 0 || (lc.Parse.CuQgTopLeftX == x0 && lc.Parse.CuQgTopLeftY == y0))
        {
            ep.QpY = (sbyte)GetQpYPred(lc);
            ep.IsFirstQg = 0;
        }

        if (hasQpDelta != 0)
        {
            int cuQpDeltaAbs = VvcCuQpDeltaAbs(lc);

            if (cuQpDeltaAbs != 0)
                cuQpDelta = VvcCuQpDeltaSignFlag(lc) != 0 ? -cuQpDeltaAbs : cuQpDeltaAbs;
            if (cuQpDelta > 31 + sps.QpBdOffset / 2 || cuQpDelta < -(32 + sps.QpBdOffset / 2))
                return ErrInvalidData;
            lc.Parse.IsCuQpDeltaCoded = 1;

            if (cuQpDelta != 0)
            {
                int off = sps.QpBdOffset;
                ep.QpY = (sbyte)(ep.QpY + cuQpDelta + 64 + 2 * off - (64 + off) * ((ep.QpY + cuQpDelta + 64 + 2 * off > 0 ? ep.QpY + cuQpDelta + 64 + 2 * off : ep.QpY + cuQpDelta + 64 + 2 * off - (64 + off) + 1) / (64 + off)) - off);
            }
        }

        SetCbTab(lc, lc.Fc.Tab.Qp[0], (byte)ep.QpY);
        cu.Qp[0] = ep.QpY;

        return 0;
    }

    internal static void SetQpCTab(VvcLocal lc, TransformUnit tu, TransformBlock tb)
    {
        bool isJcbcr = tu.JointCbcrResidualFlag != 0 && tu.CodedFlag[1] != 0 && tu.CodedFlag[2] != 0;
        int idx = isJcbcr ? JCBCR : tb.CIdx;

        SetTbTab(lc.Fc.Tab.Qp[tb.CIdx], (byte)lc.Cu.Qp[idx], lc.Fc, tb);
    }

    internal static void SetQpC(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        VvcPps pps = fc.Ps.Pps;
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        CodingUnit cu = lc.Cu;
        int xCenter = cu.X0 + cu.CbWidth / 2;
        int yCenter = cu.Y0 + cu.CbHeight / 2;
        bool singleTree = cu.TreeType == SINGLE_TREE;
        int qpLuma = (singleTree ? lc.Ep.QpY : VvcGetQPy(fc, xCenter, yCenter)) + sps.QpBdOffset;
        int qpChroma = Clip(qpLuma, 0, MAX_QP + sps.QpBdOffset);
        Span<int> shChromaQpOffset = [rsh.ShCbQpOffset, rsh.ShCrQpOffset, rsh.ShJointCbcrQpOffset];
        int qp = 0;

        for (int i = CB - 1; i < CR + sps.R.SpsJointCbcrEnabledFlag; i++)
        {
            qp = sps.ChromaQpTable[i * 112 + qpChroma];
            qp = qp + pps.ChromaQpOffset[i] + shChromaQpOffset[i] + lc.Parse.ChromaQpOffset[i];
            qp = Clip(qp, -sps.QpBdOffset, MAX_QP) + sps.QpBdOffset;
            cu.Qp[i + 1] = (sbyte)qp;
        }
    }

    internal static TransformUnit AddTu(VvcLocal lc, CodingUnit cu, int x0, int y0, int tuWidth, int tuHeight)
    {
        TransformUnit tu = AllocTu(lc, cu);

        if (tu == null)
            return null!;

        tu.X0 = x0;
        tu.Y0 = y0;
        tu.Width = tuWidth;
        tu.Height = tuHeight;
        tu.JointCbcrResidualFlag = 0;
        tu.CodedFlag.H().Clear(3);
        tu.Avail[0] = tu.Avail[1] = false;
        tu.NbTbs = 0;

        return tu;
    }

    internal static TransformBlock AddTb(TransformUnit tu, VvcLocal lc, int x0, int y0, int tbWidth, int tbHeight, int cIdx)
    {
        TransformBlock tb = null!;

        tb = tu.Tbs[tu.NbTbs++];
        tb.HasCoeffs = 0;
        tb.X0 = x0;
        tb.Y0 = y0;
        tb.TbWidth = tbWidth;
        tb.TbHeight = tbHeight;
        tb.Log2TbWidth = 31 - BitOperations.LeadingZeroCount((uint)(uint)(tbWidth | 1));
        tb.Log2TbHeight = 31 - BitOperations.LeadingZeroCount((uint)(uint)(tbHeight | 1));

        tb.MaxScanX = tb.MaxScanY = 0;
        tb.MinScanX = tb.MinScanY = 0;

        tb.CIdx = (byte)cIdx;
        tb.Ts = 0;
        tb.Coeffs = default;
        tb.PackedCoeffs = 0;
        tu.Avail[(cIdx != 0 ? 1 : 0)] = true;
        return tb;
    }

    internal static void AllocTbCoeffs(VvcLocal lc, TransformBlock tb)
    {
        tb.Coeffs = lc.Coeffs;
        lc.Coeffs += tb.TbWidth * tb.TbHeight;
    }

    internal static byte TuYCodedFlagDecode(VvcLocal lc, int isSbtNotCoded, int subTuIndex, int isIsp, int isChromaCoded)
    {
        byte tuYCodedFlag = 0;
        VvcSps sps = lc.Fc.Ps.Sps;
        CodingUnit cu = lc.Cu;

        if (isSbtNotCoded == 0)
        {
            bool hasYCodedFlag = subTuIndex < cu.NumIntraSubpartitions - 1 || lc.Parse.InferTuCbfLuma == 0;
            if (isIsp == 0)
            {
                bool isLarge = cu.CbWidth > sps.MaxTbSizeY || cu.CbHeight > sps.MaxTbSizeY;
                hasYCodedFlag = (cu.PredMode == MODE_INTRA && cu.ActEnabledFlag == 0) || isChromaCoded != 0 || isLarge;
            }
            tuYCodedFlag = (byte)(hasYCodedFlag ? VvcTuYCodedFlag(lc) : 1);
        }
        if (isIsp != 0)
            lc.Parse.InferTuCbfLuma = lc.Parse.InferTuCbfLuma != 0 && tuYCodedFlag == 0 ? 1 : 0;
        return tuYCodedFlag;
    }

    internal static void ChromaQpOffsetDecode(VvcLocal lc, int is128, int isChromaCoded)
    {
        VvcPps pps = lc.Fc.Ps.Pps;
        H266RawSliceHeader rsh = lc.Sc.Sh.R;

        if ((is128 != 0 || isChromaCoded != 0) && rsh.ShCuChromaQpOffsetEnabledFlag != 0 && lc.Parse.IsCuChromaQpOffsetCoded == 0)
        {
            int cuChromaQpOffsetFlag = VvcCuChromaQpOffsetFlag(lc);
            if (cuChromaQpOffsetFlag != 0)
            {
                int cuChromaQpOffsetIdx = 0;
                if (pps.R.PpsChromaQpOffsetListLenMinus1 > 0)
                    cuChromaQpOffsetIdx = VvcCuChromaQpOffsetIdx(lc);
                for (int i = CB - 1; i < JCBCR; i++)
                    lc.Parse.ChromaQpOffset[i] = pps.ChromaQpOffsetList[cuChromaQpOffsetIdx * 3 + i];
            }
            else
                lc.Parse.ChromaQpOffset.H().Clear(3);
            lc.Parse.IsCuChromaQpOffsetCoded = 1;
        }
    }

    internal static int HlsTransformUnit(VvcLocal lc, int x0, int y0, int tuWidth, int tuHeight, int subTuIndex, int chType)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        VvcPps pps = fc.Ps.Pps;
        CodingUnit cu = lc.Cu;
        TransformUnit tu = AddTu(lc, cu, x0, y0, tuWidth, tuHeight);
        int treeType = cu.TreeType;
        int is128 = cu.CbWidth > 64 || cu.CbHeight > 64 ? 1 : 0;
        bool isIsp = cu.IspSplitType != ISP_NO_SPLIT;
        bool isIspLastTu = isIsp && subTuIndex == cu.NumIntraSubpartitions - 1;
        int isSbtNotCoded = cu.SbtFlag != 0 && ((subTuIndex == 0 && cu.SbtPosFlag != 0) || (subTuIndex == 1 && cu.SbtPosFlag == 0)) ? 1 : 0;
        bool chromaAvailable = treeType != DUAL_TREE_LUMA && sps.R.SpsChromaFormatIdc != 0 && (!isIsp || isIspLastTu);
        int ret = 0, xc = 0, yc = 0, wc = 0, hc = 0, isChromaCoded = 0;

        if (tu == null)
            return ErrInvalidData;

        if (treeType == SINGLE_TREE && isIspLastTu)
        {
            xc = cu.X0;
            yc = cu.Y0;
            wc = cu.CbWidth;
            hc = cu.CbHeight;
        }
        else
        {
            xc = x0;
            yc = y0;
            wc = tuWidth;
            hc = tuHeight;
        }

        if (chromaAvailable && isSbtNotCoded == 0)
        {
            tu.CodedFlag[1] = (byte)VvcTuCbCodedFlag(lc);
            tu.CodedFlag[2] = (byte)VvcTuCrCodedFlag(lc, tu.CodedFlag[1]);
        }

        isChromaCoded = chromaAvailable && (tu.CodedFlag[1] != 0 || tu.CodedFlag[2] != 0) ? 1 : 0;

        if (treeType != DUAL_TREE_CHROMA)
        {
            int hasQpDelta = 0;
            tu.CodedFlag[0] = TuYCodedFlagDecode(lc, isSbtNotCoded, subTuIndex, isIsp ? 1 : 0, isChromaCoded);
            hasQpDelta = (is128 != 0 || tu.CodedFlag[0] != 0 || isChromaCoded != 0) && pps.R.PpsCuQpDeltaEnabledFlag != 0 && lc.Parse.IsCuQpDeltaCoded == 0 ? 1 : 0;
            ret = SetQpY(lc, x0, y0, hasQpDelta);
            if (ret < 0)
                return ret;
            AddTb(tu, lc, x0, y0, tuWidth, tuHeight, 0);
        }
        if (treeType != DUAL_TREE_LUMA)
        {
            ChromaQpOffsetDecode(lc, is128, isChromaCoded);
            if (chromaAvailable)
            {
                int hs = sps.Hshift[1];
                int vs = sps.Vshift[1];
                AddTb(tu, lc, xc, yc, wc >> hs, hc >> vs, CB);
                AddTb(tu, lc, xc, yc, wc >> hs, hc >> vs, CR);
            }
        }
        if (sps.R.SpsJointCbcrEnabledFlag != 0 && ((cu.PredMode == MODE_INTRA && (tu.CodedFlag[1] != 0 || tu.CodedFlag[2] != 0)) || (tu.CodedFlag[1] != 0 && tu.CodedFlag[2] != 0)) && chromaAvailable)
            tu.JointCbcrResidualFlag = (byte)VvcTuJointCbcrResidualFlag(lc, tu.CodedFlag[1], tu.CodedFlag[2]);

        for (int i = 0; i < tu.NbTbs; i++)
        {
            TransformBlock tb = tu.Tbs[i];
            bool isChroma = tb.CIdx != 0;
            tb.HasCoeffs = tu.CodedFlag[tb.CIdx];
            if (tb.HasCoeffs != 0 && isChroma)
                tb.HasCoeffs = (byte)(tb.CIdx == CB ? 1 : !(tu.CodedFlag[1] != 0 && tu.JointCbcrResidualFlag != 0) ? 1 : 0);
            if (tb.HasCoeffs != 0 || cu.ActEnabledFlag != 0 || (isChroma && tu.JointCbcrResidualFlag != 0))
                AllocTbCoeffs(lc, tb);
            if (tb.HasCoeffs != 0)
            {
                tb.Ts = (byte)cu.BdpcmFlag[tb.CIdx];
                if (sps.R.SpsTransformSkipEnabledFlag != 0 && cu.BdpcmFlag[tb.CIdx] == 0 && tb.TbWidth <= sps.MaxTsSize && tb.TbHeight <= sps.MaxTsSize && cu.SbtFlag == 0 && (isChroma || !isIsp))
                    tb.Ts = (byte)VvcTransformSkipFlag(lc, isChroma ? 1 : 0);

                ret = VvcResidualCoding(lc, tb);
                if (ret < 0)
                    return ret;

                SetTbTab(fc.Tab.TuCodedFlag[tb.CIdx], tu.CodedFlag[tb.CIdx], fc, tb);
            }
            else if (cu.ActEnabledFlag != 0)
                tb.Coeffs.Clear(tb.TbWidth * tb.TbHeight);
            if (tb.CIdx != CR)
                SetTbSize(fc, tb);
            if (tb.CIdx == CB)
                SetTbTab(fc.Tab.TuJointCbcrResidualFlag, tu.JointCbcrResidualFlag, fc, tb);
        }

        return 0;
    }

    internal static int HlsTransformTree(VvcLocal lc, int x0, int y0, int tuWidth, int tuHeight, int chType)
    {
        CodingUnit cu = lc.Cu;
        VvcSps sps = lc.Fc.Ps.Sps;
        int ret = 0;

        lc.Parse.InferTuCbfLuma = 1;
        if (cu.IspSplitType == ISP_NO_SPLIT && cu.SbtFlag == 0)
        {
            if (tuWidth > sps.MaxTbSizeY || tuHeight > sps.MaxTbSizeY)
            {
                bool verSplitFirst = tuWidth > sps.MaxTbSizeY && tuWidth > tuHeight;
                int trafoWidth = verSplitFirst ? tuWidth / 2 : tuWidth;
                int trafoHeight = !verSplitFirst ? tuHeight / 2 : tuHeight;

                ret = HlsTransformTree(lc, x0, y0, trafoWidth, trafoHeight, chType);
                if (ret < 0)
                    return ret;
                if (verSplitFirst)
                {
                    ret = HlsTransformTree(lc, x0 + trafoWidth, y0, trafoWidth, trafoHeight, chType);
                    if (ret < 0)
                        return ret;
                }
                else
                {
                    ret = HlsTransformTree(lc, x0, y0 + trafoHeight, trafoWidth, trafoHeight, chType);
                    if (ret < 0)
                        return ret;
                }
            }
            else
            {
                ret = HlsTransformUnit(lc, x0, y0, tuWidth, tuHeight, 0, chType);
                if (ret < 0)
                    return ret;
            }
        }
        else if (cu.SbtFlag != 0)
        {
            if (cu.SbtHorizontalFlag == 0)
            {
                int trafoWidth = tuWidth * lc.Parse.SbtNumFourthsTb0 / 4;
                ret = HlsTransformUnit(lc, x0, y0, trafoWidth, tuHeight, 0, chType);
                if (ret < 0)
                    return ret;
                ret = HlsTransformUnit(lc, x0 + trafoWidth, y0, tuWidth - trafoWidth, tuHeight, 1, chType);
                if (ret < 0)
                    return ret;
            }
            else
            {
                int trafoHeight = tuHeight * lc.Parse.SbtNumFourthsTb0 / 4;
                ret = HlsTransformUnit(lc, x0, y0, tuWidth, trafoHeight, 0, chType);
                if (ret < 0)
                    return ret;
                ret = HlsTransformUnit(lc, x0, y0 + trafoHeight, tuWidth, tuHeight - trafoHeight, 1, chType);
                if (ret < 0)
                    return ret;
            }
        }
        else if (cu.IspSplitType == ISP_HOR_SPLIT)
        {
            int trafoHeight = tuHeight / cu.NumIntraSubpartitions;
            for (int i = 0; i < cu.NumIntraSubpartitions; i++)
            {
                ret = HlsTransformUnit(lc, x0, y0 + trafoHeight * i, tuWidth, trafoHeight, i, 0);
                if (ret < 0)
                    return ret;
            }
        }
        else if (cu.IspSplitType == ISP_VER_SPLIT)
        {
            int trafoWidth = tuWidth / cu.NumIntraSubpartitions;
            for (int i = 0; i < cu.NumIntraSubpartitions; i++)
            {
                ret = HlsTransformUnit(lc, x0 + trafoWidth * i, y0, trafoWidth, tuHeight, i, 0);
                if (ret < 0)
                    return ret;
            }
        }

        return 0;
    }

    internal static int SkippedTransformTree(VvcLocal lc, int x0, int y0, int tuWidth, int tuHeight)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        VvcSps sps = fc.Ps.Sps;

        if (tuWidth > sps.MaxTbSizeY || tuHeight > sps.MaxTbSizeY)
        {
            bool verSplitFirst = tuWidth > sps.MaxTbSizeY && tuWidth > tuHeight;
            int trafoWidth = verSplitFirst ? tuWidth / 2 : tuWidth;
            int trafoHeight = !verSplitFirst ? tuHeight / 2 : tuHeight;

            {
                int ret = SkippedTransformTree(lc, x0, y0, trafoWidth, trafoHeight);
                if (ret < 0)
                    return ret;
            }
            if (verSplitFirst)
            {
                {
                    int ret = SkippedTransformTree(lc, x0 + trafoWidth, y0, trafoWidth, trafoHeight);
                    if (ret < 0)
                        return ret;
                }
            }
            else
            {
                {
                    int ret = SkippedTransformTree(lc, x0, y0 + trafoHeight, trafoWidth, trafoHeight);
                    if (ret < 0)
                        return ret;
                }
            }
        }
        else
        {
            TransformUnit tu = AddTu(lc, lc.Cu, x0, y0, tuWidth, tuHeight);
            int start = 0, end = 0;

            if (tu == null)
                return ErrInvalidData;
            VvcChannelRange(new Ptr<int>(ref start), new Ptr<int>(ref end), cu.TreeType, sps.R.SpsChromaFormatIdc);
            for (int i = start; i < end; i++)
            {
                TransformBlock tb = AddTb(tu, lc, x0, y0, tuWidth >> sps.Hshift[i], tuHeight >> sps.Vshift[i], i);
                if (i != CR)
                    SetTbSize(fc, tb);
            }
        }

        return 0;
    }

    /// <summary>6.4.3 Allowed ternary split process</summary>
    internal static void CanSplit(VvcLocal lc, int x0, int y0, int cbWidth, int cbHeight, int mttDepth, int depthOffset, int partIdx, int lastSplitMode, int treeType, int modeType, Ptr<VvcAllowedSplit> split)
    {
        int minQtSize = 0, maxBtSize = 0, maxTtSize = 0, maxMttDepth = 0;
        VvcFrameCtx fc = lc.Fc;
        VvcSh sh = lc.Sc.Sh;
        VvcSps sps = fc.Ps.Sps;
        VvcPps pps = fc.Ps.Pps;
        int chroma = treeType == DUAL_TREE_CHROMA ? 1 : 0;
        int minCbSizeY = sps.MinCbSizeY;
        Ptr<int> qt = new Ptr<int>(ref split.V.Qt);
        Ptr<int> btv = new Ptr<int>(ref split.V.Btv);
        Ptr<int> bth = new Ptr<int>(ref split.V.Bth);
        Ptr<int> ttv = new Ptr<int>(ref split.V.Ttv);
        Ptr<int> tth = new Ptr<int>(ref split.V.Tth);

        qt[0] = bth[0] = btv[0] = tth[0] = ttv[0] = 1;

        if (mttDepth != 0)
            qt[0] = 0;

        minQtSize = sh.MinQtSize[chroma];
        if (cbWidth <= minQtSize)
            qt[0] = 0;

        if (chroma != 0)
        {
            int chromaArea = (cbWidth >> sps.Hshift[1]) * (cbHeight >> sps.Vshift[1]);
            int chromaWidth = cbWidth >> sps.Hshift[1];

            if (chromaWidth == 8)
                ttv[0] = 0;
            else if (chromaWidth <= 4)
            {
                if (chromaWidth == 4)
                    btv[0] = 0;
                qt[0] = 0;
            }
            if (modeType == MODE_TYPE_INTRA)
                qt[0] = btv[0] = bth[0] = ttv[0] = tth[0] = 0;
            if (chromaArea <= 32)
            {
                ttv[0] = tth[0] = 0;
                if (chromaArea <= 16)
                    btv[0] = bth[0] = 0;
            }
        }
        maxBtSize = sh.MaxBtSize[chroma];
        maxTtSize = sh.MaxTtSize[chroma];
        maxMttDepth = sh.MaxMttDepth[chroma] + depthOffset;

        if (modeType == MODE_TYPE_INTER)
        {
            int area = cbWidth * cbHeight;
            if (area == 32)
                btv[0] = bth[0] = 0;
            else if (area == 64)
                ttv[0] = tth[0] = 0;
        }
        if (cbWidth <= 2 * minCbSizeY)
        {
            ttv[0] = 0;
            if (cbWidth <= minCbSizeY)
                btv[0] = 0;
        }
        if (cbHeight <= 2 * minCbSizeY)
        {
            tth[0] = 0;
            if (cbHeight <= minCbSizeY)
                bth[0] = 0;
        }
        if (cbWidth > maxBtSize || cbHeight > maxBtSize)
            btv[0] = bth[0] = 0;
        maxTtSize = Min(64, maxTtSize);
        if (cbWidth > maxTtSize || cbHeight > maxTtSize)
            ttv[0] = tth[0] = 0;
        if (mttDepth >= maxMttDepth)
            btv[0] = bth[0] = ttv[0] = tth[0] = 0;
        if (x0 + cbWidth > pps.Width)
        {
            ttv[0] = tth[0] = 0;
            if (cbHeight > 64)
                btv[0] = 0;
            if (y0 + cbHeight <= pps.Height)
                bth[0] = 0;
            else if (cbWidth > minQtSize)
                btv[0] = bth[0] = 0;
        }
        if (y0 + cbHeight > pps.Height)
        {
            btv[0] = ttv[0] = tth[0] = 0;
            if (cbWidth > 64)
                bth[0] = 0;
        }
        if (mttDepth > 0 && partIdx == 1)
        {
            if (lastSplitMode == SPLIT_TT_VER)
                btv[0] = 0;
            else if (lastSplitMode == SPLIT_TT_HOR)
                bth[0] = 0;
        }
        if (cbWidth <= 64 && cbHeight > 64)
            btv[0] = 0;
        if (cbWidth > 64 && cbHeight <= 64)
            bth[0] = 0;
    }

    internal static int GetNumIntraSubpartitions(int ispSplitType, int cbWidth, int cbHeight)
    {
        if (ispSplitType == ISP_NO_SPLIT)
            return 1;
        if ((cbWidth == 4 && cbHeight == 8) || (cbWidth == 8 && cbHeight == 4))
            return 2;
        return 4;
    }

    internal static int GetCclmEnabled(VvcLocal lc, int x0, int y0)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        int enabled = 0;

        if (sps.R.SpsCclmEnabledFlag == 0)
            return 0;
        if (sps.R.SpsQtbttDualTreeIntraFlag == 0 || !(lc.Sc.Sh.R.ShSliceType == VVC_SLICE_TYPE_I) || sps.CtbLog2SizeY < 6)
            return 1;
        else
        {
            int x64 = x0 >> 6 << 6;
            int y64 = y0 >> 6 << 6;
            int y32 = y0 >> 5 << 5;
            int x64Cu = x64 >> fc.Ps.Sps.MinCbLog2SizeY;
            int y64Cu = y64 >> fc.Ps.Sps.MinCbLog2SizeY;
            int y32Cu = y32 >> fc.Ps.Sps.MinCbLog2SizeY;
            int minCbWidth = fc.Ps.Pps.MinCbWidth;
            int depth = fc.Tab.CqtDepth[1][y64Cu * minCbWidth + x64Cu];
            int minDepth = fc.Ps.Sps.CtbLog2SizeY - 6;
            int msm64 = fc.Tab.Msm[0][(y64 >> 5) * fc.Ps.Pps.Width32 + (x64 >> 5)];
            int msm32 = fc.Tab.Msm[1][(y32 >> 5) * fc.Ps.Pps.Width32 + (x64 >> 5)];

            enabled = fc.Tab.CbWidth[1][y64Cu * minCbWidth + x64Cu] == 64 && fc.Tab.CbHeight[1][y64Cu * minCbWidth + x64Cu] == 64 ? 1 : 0;
            enabled |= depth == minDepth && msm64 == SPLIT_BT_HOR && fc.Tab.CbWidth[1][y32Cu * minCbWidth + x64Cu] == 64 && fc.Tab.CbHeight[1][y32Cu * minCbWidth + x64Cu] == 32 ? 1 : 0;
            enabled |= depth > minDepth ? 1 : 0;
            enabled |= depth == minDepth && msm64 == SPLIT_BT_HOR && msm32 == SPLIT_BT_VER ? 1 : 0;

            if (enabled != 0)
            {
                int w = fc.Tab.CbWidth[0][y64Cu * minCbWidth + x64Cu];
                int h = fc.Tab.CbHeight[0][y64Cu * minCbWidth + x64Cu];
                int depth0 = fc.Tab.CqtDepth[0][y64Cu * minCbWidth + x64Cu];
                if ((w == 64 && h == 64 && fc.Tab.Ispmf[(y64 >> 6) * fc.Ps.Pps.Width64 + (x64 >> 6)] != 0) || ((w < 64 || h < 64) && depth0 == minDepth))
                    return 0;
            }
        }

        return enabled;
    }

    /// <summary>8.4.2 Derivation process for luma intra prediction mode</summary>
    internal static int LumaIntraPredMode(VvcLocal lc, int intraSubpartitionsModeFlag)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        int x0 = cu.X0;
        int y0 = cu.Y0;
        int pred = 0;
        int intraLumaNotPlanarFlag = 1;
        int intraLumaMpmRemainder = 0;
        int intraLumaMpmFlag = 1;
        int intraLumaMpmIdx = 0;

        if (cu.IntraLumaRefIdx == 0)
            intraLumaMpmFlag = VvcIntraLumaMpmFlag(lc);
        if (intraLumaMpmFlag != 0)
        {
            if (cu.IntraLumaRefIdx == 0)
                intraLumaNotPlanarFlag = VvcIntraLumaNotPlanarFlag(lc, intraSubpartitionsModeFlag);
            if (intraLumaNotPlanarFlag != 0)
                intraLumaMpmIdx = VvcIntraLumaMpmIdx(lc);
        }
        else
            intraLumaMpmRemainder = VvcIntraLumaMpmRemainder(lc);

        if (intraLumaNotPlanarFlag == 0)
            pred = INTRA_PLANAR;
        else
        {
            VvcSps sps = fc.Ps.Sps;
            int xA = x0 - 1 >> sps.MinCbLog2SizeY;
            int yA = y0 + cu.CbHeight - 1 >> sps.MinCbLog2SizeY;
            int xB = x0 + cu.CbWidth - 1 >> sps.MinCbLog2SizeY;
            int yB = y0 - 1 >> sps.MinCbLog2SizeY;
            int minCbWidth = fc.Ps.Pps.MinCbWidth;
            int x0b = (int)ModUIntP2((uint)x0, (uint)sps.CtbLog2SizeY);
            int y0b = (int)ModUIntP2((uint)y0, (uint)sps.CtbLog2SizeY);
            bool availableL = lc.CtbLeftFlag != 0 || x0b != 0;
            bool availableU = lc.CtbUpFlag != 0 || y0b != 0;

            int a = 0, b = 0;
            InlineArray5<int> candBuf = default;
            Span<int> cand = candBuf;

            if (!availableL || fc.Tab.Cpm[0][yA * minCbWidth + xA] != MODE_INTRA || fc.Tab.Imf[yA * minCbWidth + xA] != 0)
                a = INTRA_PLANAR;
            else
                a = fc.Tab.Ipm[yA * minCbWidth + xA];

            if (!availableU || fc.Tab.Cpm[0][yB * minCbWidth + xB] != MODE_INTRA || fc.Tab.Imf[yB * minCbWidth + xB] != 0 || y0b == 0)
                b = INTRA_PLANAR;
            else
                b = fc.Tab.Ipm[yB * minCbWidth + xB];

            if (a == b && a > INTRA_DC)
            {
                cand[0] = a;
                cand[1] = 2 + (a + 61) % 64;
                cand[2] = 2 + (a - 1) % 64;
                cand[3] = 2 + (a + 60) % 64;
                cand[4] = 2 + a % 64;
            }
            else
            {
                int minab = Min(a, b);
                int maxab = Max(a, b);
                if (a > INTRA_DC && b > INTRA_DC)
                {
                    int diff = maxab - minab;
                    cand[0] = a;
                    cand[1] = b;
                    if (diff == 1)
                    {
                        cand[2] = 2 + (minab + 61) % 64;
                        cand[3] = 2 + (maxab - 1) % 64;
                        cand[4] = 2 + (minab + 60) % 64;
                    }
                    else if (diff >= 62)
                    {
                        cand[2] = 2 + (minab - 1) % 64;
                        cand[3] = 2 + (maxab + 61) % 64;
                        cand[4] = 2 + minab % 64;
                    }
                    else if (diff == 2)
                    {
                        cand[2] = 2 + (minab - 1) % 64;
                        cand[3] = 2 + (minab + 61) % 64;
                        cand[4] = 2 + (maxab - 1) % 64;
                    }
                    else
                    {
                        cand[2] = 2 + (minab + 61) % 64;
                        cand[3] = 2 + (minab - 1) % 64;
                        cand[4] = 2 + (maxab + 61) % 64;
                    }
                }
                else if (a > INTRA_DC || b > INTRA_DC)
                {
                    cand[0] = maxab;
                    cand[1] = 2 + (maxab + 61) % 64;
                    cand[2] = 2 + (maxab - 1) % 64;
                    cand[3] = 2 + (maxab + 60) % 64;
                    cand[4] = 2 + maxab % 64;
                }
                else
                {
                    cand[0] = INTRA_DC;
                    cand[1] = INTRA_VERT;
                    cand[2] = INTRA_HORZ;
                    cand[3] = INTRA_VERT - 4;
                    cand[4] = INTRA_VERT + 4;
                }
            }
            if (intraLumaMpmFlag != 0)
                pred = cand[intraLumaMpmIdx];
            else
            {
                SortModes(cand);
                pred = intraLumaMpmRemainder + 1;
                for (int i = 0; (ulong)i < 20UL / 4UL; i++)
                {
                    if (pred >= cand[i])
                        pred++;
                }
            }
        }
        return pred;
    }

    internal static int LfnstIdxDecode(VvcLocal lc)
    {
        CodingUnit cu = lc.Cu;
        int treeType = cu.TreeType;
        VvcSps sps = lc.Fc.Ps.Sps;
        int cbWidth = cu.CbWidth;
        int cbHeight = cu.CbHeight;
        TransformUnit tu = cu.Tus.Head;
        int lfnstWidth = 0, lfnstHeight = 0, minLfnst = 0;
        int lfnstIdx = 0;

        cu.ApplyLfnstFlag.H().Clear(3);

        if (sps.R.SpsLfnstEnabledFlag == 0 || cu.PredMode != MODE_INTRA || Max(cbWidth, cbHeight) > sps.MaxTbSizeY)
            return 0;

        while (tu != null)
        {
            for (int j = 0; j < tu.NbTbs; j++)
            {
                TransformBlock tb = tu.Tbs[j];
                if (tu.CodedFlag[tb.CIdx] != 0 && tb.Ts != 0)
                    return 0;
            }
            tu = tu.Next;
        }

        if (treeType == DUAL_TREE_CHROMA)
        {
            lfnstWidth = cbWidth >> sps.Hshift[1];
            lfnstHeight = cbHeight >> sps.Vshift[1];
        }
        else
        {
            bool vs = cu.IspSplitType == ISP_VER_SPLIT;
            bool hs = cu.IspSplitType == ISP_HOR_SPLIT;
            lfnstWidth = vs ? cbWidth / cu.NumIntraSubpartitions : cbWidth;
            lfnstHeight = hs ? cbHeight / cu.NumIntraSubpartitions : cbHeight;
        }
        minLfnst = Min(lfnstWidth, lfnstHeight);
        if (treeType != DUAL_TREE_CHROMA && cu.IntraMipFlag != 0 && minLfnst < 16)
            return 0;

        if (minLfnst >= 4)
        {
            if ((cu.IspSplitType != ISP_NO_SPLIT || lc.Parse.LfnstDcOnly == 0) && lc.Parse.LfnstZeroOutSigCoeffFlag != 0)
                lfnstIdx = VvcLfnstIdx(lc, treeType != SINGLE_TREE ? 1 : 0);
        }

        if (lfnstIdx != 0)
        {
            cu.ApplyLfnstFlag[0] = treeType != DUAL_TREE_CHROMA ? 1 : 0;
            cu.ApplyLfnstFlag[1] = cu.ApplyLfnstFlag[2] = treeType == DUAL_TREE_CHROMA ? 1 : 0;
        }

        return lfnstIdx;
    }

    internal static int MtsIdxDecode(VvcLocal lc)
    {
        CodingUnit cu = lc.Cu;
        VvcSps sps = lc.Fc.Ps.Sps;
        int cbWidth = cu.CbWidth;
        int cbHeight = cu.CbHeight;
        byte transformSkipFlag = cu.Tus.Head.Tbs[0].Ts;    // fix me
        int mtsIdx = MTS_DCT2_DCT2;
        if (cu.TreeType != DUAL_TREE_CHROMA && cu.LfnstIdx == 0 && transformSkipFlag == 0 && Max(cbWidth, cbHeight) <= 32 && cu.IspSplitType == ISP_NO_SPLIT && cu.SbtFlag == 0 && lc.Parse.MtsZeroOutSigCoeffFlag != 0 && lc.Parse.MtsDcOnly == 0)
        {
            if ((cu.PredMode == MODE_INTER && sps.R.SpsExplicitMtsInterEnabledFlag != 0) || (cu.PredMode == MODE_INTRA && sps.R.SpsExplicitMtsIntraEnabledFlag != 0))
                mtsIdx = VvcMtsIdx(lc);
        }

        return mtsIdx;
    }

    internal static int DeriveCenterLumaIntraPredMode(VvcFrameCtx fc, VvcSps sps, VvcPps pps, CodingUnit cu)
    {
        int xCenter = cu.X0 + cu.CbWidth / 2 >> sps.MinCbLog2SizeY;
        int yCenter = cu.Y0 + cu.CbHeight / 2 >> sps.MinCbLog2SizeY;
        int minCbWidth = pps.MinCbWidth;
        int intraMipFlag = fc.Tab.Imf[yCenter * minCbWidth + xCenter];
        int cuPredMode = fc.Tab.Cpm[0][yCenter * minCbWidth + xCenter];
        int intraPredModeY = fc.Tab.Ipm[yCenter * minCbWidth + xCenter];

        if (intraMipFlag != 0)
        {
            if (cu.TreeType == SINGLE_TREE && sps.R.SpsChromaFormatIdc == CHROMA_FORMAT_444)
                return INTRA_INVALID;
            return INTRA_PLANAR;
        }
        if (cuPredMode == MODE_IBC || cuPredMode == MODE_PLT)
            return INTRA_DC;
        return intraPredModeY;
    }

    internal static void DeriveChromaIntraPredMode(VvcLocal lc, int cclmModeFlag, int cclmModeIdx, int intraChromaPredMode)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        VvcSps sps = fc.Ps.Sps;
        VvcPps pps = fc.Ps.Pps;
        int xCb = cu.X0 >> sps.MinCbLog2SizeY;
        int yCb = cu.Y0 >> sps.MinCbLog2SizeY;
        int minCbWidth = pps.MinCbWidth;
        int intraMipFlag = fc.Tab.Imf[yCb * minCbWidth + xCb];
        int lumaIntraPredMode = fc.Tab.Ipm[yCb * minCbWidth + xCb];

        if (cu.TreeType == SINGLE_TREE && sps.R.SpsChromaFormatIdc == CHROMA_FORMAT_444 && (intraChromaPredMode == 4 || cu.ActEnabledFlag != 0) && intraMipFlag != 0)
        {
            cu.MipChromaDirectFlag = 1;
            cu.IntraPredModeC = lumaIntraPredMode;
            return;
        }
        lumaIntraPredMode = DeriveCenterLumaIntraPredMode(fc, sps, pps, cu);

        if (cu.ActEnabledFlag != 0)
        {
            cu.IntraPredModeC = lumaIntraPredMode;
            return;
        }
        if (cclmModeFlag != 0)
            cu.IntraPredModeC = INTRA_LT_CCLM + cclmModeIdx;
        else if (intraChromaPredMode == 4)
            cu.IntraPredModeC = lumaIntraPredMode;
        else
        {
            Span<int> modes = [INTRA_PLANAR, INTRA_VERT, INTRA_HORZ, INTRA_DC];
            int idx = 0;

            // This workaround is necessary to have 4:4:4 video decode correctly
            // See VVC ticket https://jvet.hhi.fraunhofer.de/trac/vvc/ticket/1602
            // and VTM source https://vcgit.hhi.fraunhofer.de/jvet/VVCSoftware_VTM/-/blob/master/source/Lib/CommonLib/UnitTools.cpp#L736
            if (cu.TreeType == SINGLE_TREE && sps.R.SpsChromaFormatIdc == CHROMA_FORMAT_444 && intraMipFlag != 0)
                idx = 4;
            else
            {
                for (idx = 0; (ulong)idx < 16UL / 4UL; idx++)
                {
                    if (modes[idx] == lumaIntraPredMode)
                        break;
                }
            }

            cu.IntraPredModeC = DeriveChromaIntraPredModePredModeC[intraChromaPredMode * 5 + idx];
        }
        if (sps.R.SpsChromaFormatIdc == CHROMA_FORMAT_422 && cu.IntraPredModeC <= INTRA_VDIAG)
            cu.IntraPredModeC = DeriveChromaIntraPredModeModeMap422[cu.IntraPredModeC];
    }

    internal static byte PackMipInfo(int intraMipFlag, int intraMipTransposedFlag, int intraMipMode)
    {
        return (byte)(intraMipMode << 2 | intraMipTransposedFlag << 1 | intraMipFlag);
    }

    internal static void IntraLumaPredModes(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        VvcPps pps = fc.Ps.Pps;
        CodingUnit cu = lc.Cu;
        int log2MinCbSize = sps.MinCbLog2SizeY;
        int x0 = cu.X0;
        int y0 = cu.Y0;
        int xCb = x0 >> log2MinCbSize;
        int yCb = y0 >> log2MinCbSize;
        int cbWidth = cu.CbWidth;
        int cbHeight = cu.CbHeight;

        cu.IntraLumaRefIdx = 0;
        if (sps.R.SpsBdpcmEnabledFlag != 0 && cbWidth <= sps.MaxTsSize && cbHeight <= sps.MaxTsSize)
            cu.BdpcmFlag[0] = VvcIntraBdpcmLumaFlag(lc);
        if (cu.BdpcmFlag[0] != 0)
            cu.IntraPredModeY = VvcIntraBdpcmLumaDirFlag(lc) != 0 ? INTRA_VERT : INTRA_HORZ;
        else
        {
            if (sps.R.SpsMipEnabledFlag != 0)
                cu.IntraMipFlag = (byte)VvcIntraMipFlag(lc, fc.Tab.Imf);
            if (cu.IntraMipFlag != 0)
            {
                int intraMipTransposedFlag = VvcIntraMipTransposedFlag(lc);
                int intraMipMode = VvcIntraMipMode(lc);
                int x = yCb * pps.MinCbWidth + xCb;
                for (int y = 0; y < cbHeight >> log2MinCbSize; y++)
                {
                    int width = cbWidth >> log2MinCbSize;
                    byte mipInfo = PackMipInfo(cu.IntraMipFlag, intraMipTransposedFlag, intraMipMode);
                    (fc.Tab.Imf + x).Fill((byte)mipInfo, width);
                    x += pps.MinCbWidth;
                }
                cu.IntraPredModeY = intraMipMode;
            }
            else
            {
                int intraSubpartitionsModeFlag = 0;
                if (sps.R.SpsMrlEnabledFlag != 0 && y0 % sps.CtbSizeY > 0)
                    cu.IntraLumaRefIdx = (byte)VvcIntraLumaRefIdx(lc);
                if (sps.R.SpsIspEnabledFlag != 0 && cu.IntraLumaRefIdx == 0 && cbWidth <= sps.MaxTbSizeY && cbHeight <= sps.MaxTbSizeY && cbWidth * cbHeight > MIN_TU_SIZE * MIN_TU_SIZE && cu.ActEnabledFlag == 0)
                    intraSubpartitionsModeFlag = VvcIntraSubpartitionsModeFlag(lc);
                if ((x0 & 63) == 0 && (y0 & 63) == 0)
                    fc.Tab.Ispmf[(y0 >> 6) * fc.Ps.Pps.Width64 + (x0 >> 6)] = (byte)intraSubpartitionsModeFlag;
                cu.IspSplitType = VvcIspSplitType(lc, intraSubpartitionsModeFlag);
                cu.NumIntraSubpartitions = GetNumIntraSubpartitions(cu.IspSplitType, cbWidth, cbHeight);
                cu.IntraPredModeY = LumaIntraPredMode(lc, intraSubpartitionsModeFlag);
            }
        }
        SetCbTab(lc, fc.Tab.Ipm, (byte)cu.IntraPredModeY);
    }

    internal static void IntraChromaPredModes(VvcLocal lc)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        CodingUnit cu = lc.Cu;
        int hs = sps.Hshift[1];
        int vs = sps.Vshift[1];
        int cclmModeFlag = 0;
        int cclmModeIdx = 0;
        int intraChromaPredMode = 0;

        if (cu.ActEnabledFlag == 0)
        {
            cu.MipChromaDirectFlag = 0;
            if (sps.R.SpsBdpcmEnabledFlag != 0 && cu.CbWidth >> hs <= sps.MaxTsSize && cu.CbHeight >> vs <= sps.MaxTsSize)
                cu.BdpcmFlag[1] = cu.BdpcmFlag[2] = VvcIntraBdpcmChromaFlag(lc);
            if (cu.BdpcmFlag[1] != 0)
                cu.IntraPredModeC = VvcIntraBdpcmChromaDirFlag(lc) != 0 ? INTRA_VERT : INTRA_HORZ;
            else
            {
                int cclmEnabled = GetCclmEnabled(lc, cu.X0, cu.Y0);

                if (cclmEnabled != 0)
                    cclmModeFlag = VvcCclmModeFlag(lc);

                if (cclmModeFlag != 0)
                    cclmModeIdx = VvcCclmModeIdx(lc);
                else
                    intraChromaPredMode = VvcIntraChromaPredMode(lc);
            }
        }

        if (cu.BdpcmFlag[1] == 0)
            DeriveChromaIntraPredMode(lc, cclmModeFlag, cclmModeIdx, intraChromaPredMode);
    }

    internal static int PredModeDecode(VvcLocal lc, int treeType, int modeType)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        VvcSps sps = fc.Ps.Sps;
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        int chType = treeType == DUAL_TREE_CHROMA ? 1 : 0;
        bool is4x4 = cu.CbWidth == 4 && cu.CbHeight == 4;
        bool is128 = cu.CbWidth == 128 || cu.CbHeight == 128;
        int hs = sps.Hshift[1];
        int vs = sps.Vshift[1];
        int predModeFlag = 0;
        int predModeIbcFlag = 0;
        int predMode = 0;

        cu.SkipFlag = 0;
        if (!(rsh.ShSliceType == VVC_SLICE_TYPE_I) || sps.R.SpsIbcEnabledFlag != 0)
        {
            if (treeType != DUAL_TREE_CHROMA && ((!is4x4 && modeType != MODE_TYPE_INTRA) || (sps.R.SpsIbcEnabledFlag != 0 && !is128)))
                cu.SkipFlag = (byte)VvcCuSkipFlag(lc, fc.Tab.Skip);

            if (is4x4 || modeType == MODE_TYPE_INTRA || rsh.ShSliceType == VVC_SLICE_TYPE_I)
                predModeFlag = 1;
            else if (modeType == MODE_TYPE_INTER || cu.SkipFlag != 0)
                predModeFlag = 0;
            else
                predModeFlag = VvcPredModeFlag(lc, chType);
            predMode = predModeFlag != 0 ? MODE_INTRA : MODE_INTER;

            if (((rsh.ShSliceType == VVC_SLICE_TYPE_I && cu.SkipFlag == 0) || (!(rsh.ShSliceType == VVC_SLICE_TYPE_I) && (predMode != MODE_INTRA || ((is4x4 || modeType == MODE_TYPE_INTRA) && cu.SkipFlag == 0)))) && !is128 && modeType != MODE_TYPE_INTER && sps.R.SpsIbcEnabledFlag != 0 && treeType != DUAL_TREE_CHROMA)
                predModeIbcFlag = VvcPredModeIbcFlag(lc, chType);
            else if (cu.SkipFlag != 0 && (is4x4 || modeType == MODE_TYPE_INTRA))
                predModeIbcFlag = 1;
            else if (is128 || modeType == MODE_TYPE_INTER || treeType == DUAL_TREE_CHROMA)
                predModeIbcFlag = 0;
            else
                predModeIbcFlag = rsh.ShSliceType == VVC_SLICE_TYPE_I ? sps.R.SpsIbcEnabledFlag : 0;
            if (predModeIbcFlag != 0)
                predMode = MODE_IBC;
        }
        else
            predMode = MODE_INTRA;

        if (predMode == MODE_INTRA && sps.R.SpsPaletteEnabledFlag != 0 && !is128 && cu.SkipFlag == 0 && modeType != MODE_TYPE_INTER && cu.CbWidth * cu.CbHeight > (treeType != DUAL_TREE_CHROMA ? 16 : 16 << hs << vs) && (modeType != MODE_TYPE_INTRA || treeType != DUAL_TREE_CHROMA))
        {
            if (VvcPredModePltFlag(lc) != 0)
                predMode = MODE_PLT;
        }

        SetCbTab(lc, fc.Tab.Cpm[cu.ChType], (byte)predMode);
        if (treeType == SINGLE_TREE)
            SetCbTab(lc, fc.Tab.Cpm[1], (byte)predMode);

        return predMode;
    }

    internal static void SbtInfo(VvcLocal lc, VvcSps sps)
    {
        CodingUnit cu = lc.Cu;
        int cbWidth = cu.CbWidth;
        int cbHeight = cu.CbHeight;

        if (cu.PredMode == MODE_INTER && sps.R.SpsSbtEnabledFlag != 0 && cu.CiipFlag == 0 && cbWidth <= sps.MaxTbSizeY && cbHeight <= sps.MaxTbSizeY)
        {
            bool sbtVerH = cbWidth >= 8;
            bool sbtHorH = cbHeight >= 8;
            cu.SbtFlag = 0;
            if (sbtVerH || sbtHorH)
                cu.SbtFlag = (byte)VvcSbtFlag(lc);
            if (cu.SbtFlag != 0)
            {
                bool sbtVerQ = cbWidth >= 16;
                bool sbtHorQ = cbHeight >= 16;
                int cuSbtQuadFlag = 0;

                if ((sbtVerH || sbtHorH) && (sbtVerQ || sbtHorQ))
                    cuSbtQuadFlag = VvcSbtQuadFlag(lc);
                if (cuSbtQuadFlag != 0)
                {
                    cu.SbtHorizontalFlag = (byte)(sbtHorQ ? 1 : 0);
                    if (sbtVerQ && sbtHorQ)
                        cu.SbtHorizontalFlag = (byte)VvcSbtHorizontalFlag(lc);
                }
                else
                {
                    cu.SbtHorizontalFlag = (byte)(sbtHorH ? 1 : 0);
                    if (sbtVerH && sbtHorH)
                        cu.SbtHorizontalFlag = (byte)VvcSbtHorizontalFlag(lc);
                }
                cu.SbtPosFlag = (byte)VvcSbtPosFlag(lc);

                {
                    int sbtMin = cuSbtQuadFlag != 0 ? 1 : 2;
                    lc.Parse.SbtNumFourthsTb0 = cu.SbtPosFlag != 0 ? 4 - sbtMin : sbtMin;
                }
            }
        }
    }

    internal static int SkippedTransformTreeUnit(VvcLocal lc)
    {
        H266RawSPS rsps = lc.Fc.Ps.Sps.R;
        CodingUnit cu = lc.Cu;
        int ret = 0;

        if (cu.TreeType != DUAL_TREE_CHROMA)
        {
            ret = SetQpY(lc, cu.X0, cu.Y0, 0);
            if (ret < 0)
                return ret;
        }
        if (rsps.SpsChromaFormatIdc != 0 && cu.TreeType != DUAL_TREE_LUMA)
            SetQpC(lc);
        ret = SkippedTransformTree(lc, cu.X0, cu.Y0, cu.CbWidth, cu.CbHeight);
        if (ret < 0)
            return ret;
        return 0;
    }

    internal static void SetCbSize(VvcFrameCtx fc, CodingUnit cu)
    {
        int log2MinCbSize = fc.Ps.Sps.MinCbLog2SizeY;
        int stride = fc.Ps.Pps.MinCbWidth;
        int width = cu.CbWidth >> log2MinCbSize;
        int height = cu.CbHeight >> log2MinCbSize;
        int off = (cu.Y0 >> log2MinCbSize) * stride + (cu.X0 >> log2MinCbSize);
        int chType = cu.ChType;

        FillTab(fc.Tab.CbWidth[chType] + off, stride, width, height, (byte)cu.CbWidth);
        FillTab(fc.Tab.CbHeight[chType] + off, stride, width, height, (byte)cu.CbHeight);
        FillTab(fc.Tab.CqtDepth[chType] + off, stride, width, height, (byte)cu.CqtDepth);
    }

    internal static void SetCbPos(VvcFrameCtx fc, CodingUnit cu)
    {
        int log2MinCbSize = fc.Ps.Sps.MinCbLog2SizeY;
        int stride = fc.Ps.Pps.MinCbWidth;
        int width = cu.CbWidth >> log2MinCbSize;
        int height = cu.CbHeight >> log2MinCbSize;
        int off = (cu.Y0 >> log2MinCbSize) * stride + (cu.X0 >> log2MinCbSize);
        int chType = cu.ChType;

        HPtr<int> dstX = fc.Tab.CbPosX[chType] + off;
        HPtr<int> dstY = fc.Tab.CbPosY[chType] + off;

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                dstX[x] = cu.X0;
                dstY[x] = cu.Y0;
            }
            dstX += stride;
            dstY += stride;
        }
    }

    internal static CodingUnit AddCu(VvcLocal lc, int x0, int y0, int cbWidth, int cbHeight, int cqtDepth, int treeType)
    {
        VvcFrameCtx fc = lc.Fc;
        int chType = treeType == DUAL_TREE_CHROMA ? 1 : 0;
        CodingUnit cu = AllocCu(lc);

        if (cu == null)
            return null!;

        cu.Pu.Reset();

        lc.Parse.PrevTuCbfY = 0;

        cu.SbtFlag = 0;
        cu.ActEnabledFlag = 0;

        cu.TreeType = treeType;
        cu.X0 = x0;
        cu.Y0 = y0;
        cu.CbWidth = cbWidth;
        cu.CbHeight = cbHeight;
        cu.ChType = chType;
        cu.CqtDepth = cqtDepth;
        cu.Tus.Head = cu.Tus.Tail = null!;
        cu.BdpcmFlag[0] = cu.BdpcmFlag[1] = cu.BdpcmFlag[2] = 0;
        cu.IspSplitType = ISP_NO_SPLIT;
        cu.IntraMipFlag = 0;
        cu.CiipFlag = 0;
        cu.CodedFlag = 1;
        cu.NumIntraSubpartitions = 1;
        cu.Pu.DmvrFlag = 0;

        SetCbSize(fc, cu);
        return cu;
    }

    internal static void SetCuTabs(VvcLocal lc, CodingUnit cu)
    {
        VvcFrameCtx fc = lc.Fc;
        PredictionUnit pu = cu.Pu;
        TransformUnit tu = cu.Tus.Head;

        if (pu.Mi.MotionModelIdc != 0)
            SetCbPos(fc, cu);

        SetCbTab(lc, fc.Tab.Mmi, (byte)pu.Mi.MotionModelIdc);
        SetCbTab(lc, fc.Tab.Msf, pu.MergeSubblockFlag);
        if (cu.TreeType != DUAL_TREE_CHROMA)
        {
            SetCbTab(lc, fc.Tab.Skip, cu.SkipFlag);
            SetCbTab(lc, fc.Tab.Pcmf[0], (byte)cu.BdpcmFlag[0]);
        }
        if (cu.TreeType != DUAL_TREE_LUMA)
            SetCbTab(lc, fc.Tab.Pcmf[1], (byte)cu.BdpcmFlag[1]);

        while (tu != null)
        {
            for (int j = 0; j < tu.NbTbs; j++)
            {
                TransformBlock tb = tu.Tbs[j];
                if (tb.CIdx != 0)
                    SetQpCTab(lc, tu, tb);
            }
            tu = tu.Next;
        }
    }

    /// <summary>8.5.2.7 Derivation process for merge motion vector difference</summary>
    internal static void DeriveMmvd(VvcLocal lc, Ptr<MvField> mvf, Ptr<Mv> mmvdOffset)
    {
        SliceContext sc = lc.Sc;
        InlineArray2<Mv> mmvdBuf = default;
        Span<Mv> mmvd = mmvdBuf;

        if (mvf.V.PredFlag == PF_BI)
        {
            RefPicList[] rpl = sc.Rpl;
            int poc = lc.Fc.Ps.Ph.Poc;
            Span<int> diff = [poc - rpl[0].Refs[mvf.V.RefIdx[0]].Poc, poc - rpl[1].Refs[mvf.V.RefIdx[1]].Poc];
            bool sign = Sign(diff[0]) != Sign(diff[1]);

            if (diff[0] == diff[1])
                mmvd[1] = mmvd[0] = mmvdOffset[0];
            else
            {
                int i = Abs(diff[0]) < Abs(diff[1]) ? 1 : 0;
                int o = i == 0 ? 1 : 0;
                mmvd[i] = mmvdOffset[0];
                if (rpl[0].Refs[mvf.V.RefIdx[0]].IsLt == 0 && rpl[1].Refs[mvf.V.RefIdx[1]].IsLt == 0)
                    VvcMvScale(mmvd.P(o), mmvdOffset, diff[i], diff[o]);
                else
                {
                    mmvd[o].X = sign ? -mmvd[i].X : mmvd[i].X;
                    mmvd[o].Y = sign ? -mmvd[i].Y : mmvd[i].Y;
                }
            }
            mvf.V.Mv[0].X += mmvd[0].X;
            mvf.V.Mv[0].Y += mmvd[0].Y;
            mvf.V.Mv[1].X += mmvd[1].X;
            mvf.V.Mv[1].Y += mmvd[1].Y;
            VvcClipMv(((Span<Mv>)mvf.V.Mv).P());
            VvcClipMv(((Span<Mv>)mvf.V.Mv).P(1));
        }
        else
        {
            int idx = mvf.V.PredFlag - PF_L0;
            mvf.V.Mv[idx].X += mmvdOffset.V.X;
            mvf.V.Mv[idx].Y += mmvdOffset.V.Y;
            VvcClipMv(((Span<Mv>)mvf.V.Mv).P(idx));
        }
    }

    internal static void MvfToMi(Ptr<MvField> mvf, MotionInfo mi)
    {
        mi.PredFlag = mvf.V.PredFlag;
        mi.BcwIdx = mvf.V.BcwIdx;
        mi.HpelIfIdx = mvf.V.HpelIfIdx;
        for (int i = 0; i < 2; i++)
        {
            int mask = i + 1;
            if (((uint)mvf.V.PredFlag & (uint)mask) != 0)
            {
                mi.Mv[i * 3] = mvf.V.Mv[i];
                mi.RefIdx[i] = mvf.V.RefIdx[i];
            }
        }
    }

    internal static void MvMergeRefinePredFlag(Ptr<MvField> mvf, int width, int height)
    {
        if (mvf.V.PredFlag == PF_BI && width + height == 12)
        {
            mvf.V.PredFlag = PF_L0;
            mvf.V.BcwIdx = 0;
        }
    }

    /// <summary>subblock-based inter prediction data</summary>
    internal static void MergeDataSubblock(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcPh ph = fc.Ps.Ph;
        CodingUnit cu = lc.Cu;
        PredictionUnit pu = cu.Pu;
        int mergeSubblockIdx = 0;

        if (ph.MaxNumSubblockMergeCand > 1u)
            mergeSubblockIdx = VvcMergeSubblockIdx(lc, (int)ph.MaxNumSubblockMergeCand);
        VvcSbMvMergeMode(lc, mergeSubblockIdx, pu);
    }

    internal static void MergeDataRegular(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        VvcPh ph = fc.Ps.Ph;
        CodingUnit cu = lc.Cu;
        PredictionUnit pu = lc.Cu.Pu;
        int mergeIdx = 0;
        Mv mmvdOffset = default;
        MvField mvf = default;

        if (sps.R.SpsMmvdEnabledFlag != 0)
            pu.MmvdMergeFlag = (byte)VvcMmvdMergeFlag(lc);
        if (pu.MmvdMergeFlag != 0)
        {
            int mmvdCandFlag = 0;
            if (sps.MaxNumMergeCand > 1)
                mmvdCandFlag = VvcMmvdCandFlag(lc);
            VvcMmvdOffsetCoding(lc, new Ptr<Mv>(ref mmvdOffset), ph.R.PhMmvdFullpelOnlyFlag);
            mergeIdx = mmvdCandFlag;
        }
        else if (sps.MaxNumMergeCand > 1)
            mergeIdx = VvcMergeIdx(lc);
        VvcLumaMvMergeMode(lc, mergeIdx, 0, new Ptr<MvField>(ref mvf));
        if (pu.MmvdMergeFlag != 0)
            DeriveMmvd(lc, new Ptr<MvField>(ref mvf), new Ptr<Mv>(ref mmvdOffset));
        MvMergeRefinePredFlag(new Ptr<MvField>(ref mvf), cu.CbWidth, cu.CbHeight);
        VvcStoreMvf(lc, new Ptr<MvField>(ref mvf));
        MvfToMi(new Ptr<MvField>(ref mvf), pu.Mi);
    }

    internal static int CiipFlagDecode(VvcLocal lc, int ciipAvaiable, int gpmAvaiable, int is128)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        CodingUnit cu = lc.Cu;

        if (ciipAvaiable != 0 && gpmAvaiable != 0)
            return VvcCiipFlag(lc);
        return sps.R.SpsCiipEnabledFlag != 0 && cu.SkipFlag == 0 && is128 == 0 && cu.CbWidth * cu.CbHeight >= 64 ? 1 : 0;
    }

    internal static void MergeDataGpm(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        PredictionUnit pu = lc.Cu.Pu;
        InlineArray2<int> mergeGpmIdxBuf = default;
        Span<int> mergeGpmIdx = mergeGpmIdxBuf;

        pu.MergeGpmFlag = 1;
        pu.GpmPartitionIdx = (byte)VvcMergeGpmPartitionIdx(lc);
        mergeGpmIdx[0] = VvcMergeGpmIdx(lc, 0);
        mergeGpmIdx[1] = 0;
        if (sps.MaxNumGpmMergeCand > 2)
            mergeGpmIdx[1] = VvcMergeGpmIdx(lc, 1);

        VvcLumaMvMergeGpm(lc, mergeGpmIdx.P(), pu.GpmMv.H());
        VvcStoreGpmMvf(lc, pu);
    }

    internal static void MergeDataCiip(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        CodingUnit cu = lc.Cu;
        MotionInfo mi = cu.Pu.Mi;
        int mergeIdx = 0;
        MvField mvf = default;

        if (sps.MaxNumMergeCand > 1)
            mergeIdx = VvcMergeIdx(lc);
        VvcLumaMvMergeMode(lc, mergeIdx, 1, new Ptr<MvField>(ref mvf));
        MvMergeRefinePredFlag(new Ptr<MvField>(ref mvf), cu.CbWidth, cu.CbHeight);
        VvcStoreMvf(lc, new Ptr<MvField>(ref mvf));
        MvfToMi(new Ptr<MvField>(ref mvf), mi);
        cu.IntraPredModeY = cu.IntraPredModeC = INTRA_PLANAR;
        cu.IntraLumaRefIdx = 0;
        cu.IntraMipFlag = 0;
    }

    /// <summary>block-based inter prediction data</summary>
    internal static void MergeDataBlock(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        CodingUnit cu = lc.Cu;
        int cbWidth = cu.CbWidth;
        int cbHeight = cu.CbHeight;
        int is128 = cbWidth == 128 || cbHeight == 128 ? 1 : 0;
        int ciipAvaiable = sps.R.SpsCiipEnabledFlag != 0 && cu.SkipFlag == 0 && cbWidth * cbHeight >= 64 ? 1 : 0;
        int gpmAvaiable = sps.R.SpsGpmEnabledFlag != 0 && rsh.ShSliceType == VVC_SLICE_TYPE_B && cbWidth >= 8 && cbHeight >= 8 && cbWidth < 8 * cbHeight && cbHeight < 8 * cbWidth ? 1 : 0;

        int regularMergeFlag = 1;

        if (is128 == 0 && (ciipAvaiable != 0 || gpmAvaiable != 0))
            regularMergeFlag = VvcRegularMergeFlag(lc, cu.SkipFlag);
        if (regularMergeFlag != 0)
            MergeDataRegular(lc);
        else
        {
            cu.CiipFlag = (byte)CiipFlagDecode(lc, ciipAvaiable, gpmAvaiable, is128);
            if (cu.CiipFlag != 0)
                MergeDataCiip(lc);
            else
                MergeDataGpm(lc);
        }
    }

    internal static int MergeDataIbc(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        MotionInfo mi = lc.Cu.Pu.Mi;
        int mergeIdx = 0;
        int ret = 0;

        mi.PredFlag = PF_IBC;

        if (sps.MaxNumIbcMergeCand > 1)
            mergeIdx = VvcMergeIdx(lc);

        ret = VvcLumaMvMergeIbc(lc, mergeIdx, mi.Mv.H());
        if (ret != 0)
            return ret;
        VvcStoreMv(lc, mi);

        return 0;
    }

    internal static int HlsMergeData(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcPh ph = fc.Ps.Ph;
        CodingUnit cu = lc.Cu;
        PredictionUnit pu = lc.Cu.Pu;
        int ret = 0;

        pu.MergeGpmFlag = 0;
        pu.Mi.NumSbX = pu.Mi.NumSbY = 1;
        if (cu.PredMode == MODE_IBC)
        {
            ret = MergeDataIbc(lc);
            if (ret != 0)
                return ret;
        }
        else
        {
            if (ph.MaxNumSubblockMergeCand > 0u && cu.CbWidth >= 8 && cu.CbHeight >= 8)
                pu.MergeSubblockFlag = (byte)VvcMergeSubblockFlag(lc);
            if (pu.MergeSubblockFlag != 0)
                MergeDataSubblock(lc);
            else
                MergeDataBlock(lc);
        }
        return 0;
    }

    internal static void HlsMvdCoding(VvcLocal lc, Ptr<Mv> mvd)
    {
        InlineArray2<int> mvBuf = default;
        Span<int> mv = mvBuf;

        for (int i = 0; i < 2; i++)
            mv[i] = VvcAbsMvdGreater0Flag(lc);

        for (int i = 0; i < 2; i++)
        {
            if (mv[i] != 0)
                mv[i] += VvcAbsMvdGreater1Flag(lc);
        }

        for (int i = 0; i < 2; i++)
        {
            if (mv[i] > 0)
            {
                if (mv[i] == 2)
                    mv[i] += VvcAbsMvdMinus2(lc);
                mv[i] = (1 - 2 * VvcMvdSignFlag(lc)) * mv[i];
            }
        }
        mvd.V.X = mv[0];
        mvd.V.Y = mv[1];
    }

    internal static int BcwIdxDecode(VvcLocal lc, MotionInfo mi, int cbWidth, int cbHeight)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        VvcPps pps = fc.Ps.Pps;
        VvcPh ph = fc.Ps.Ph;
        VvcSh sh = lc.Sc.Sh;
        PredWeightTable w = pps.R.PpsWpInfoInPhFlag != 0 ? ph.Pwt : sh.Pwt;
        int bcwIdx = 0;

        if (sps.R.SpsBcwEnabledFlag != 0 && mi.PredFlag == PF_BI && w.WeightFlag[mi.RefIdx[0]] == 0 && w.WeightFlag[30 + mi.RefIdx[1]] == 0 && w.WeightFlag[15 + mi.RefIdx[0]] == 0 && w.WeightFlag[30 + 15 + mi.RefIdx[1]] == 0 && cbWidth * cbHeight >= 256)
            bcwIdx = VvcBcwIdx(lc, VvcNoBackwardPredFlag(lc));
        return bcwIdx;
    }

    internal static sbyte RefIdxDecode(VvcLocal lc, VvcSh sh, int symMvdFlag, int lx)
    {
        H266RawSliceHeader rsh = sh.R;
        int refIdx = 0;

        if (rsh.NumRefIdxActive[lx] > 1 && symMvdFlag == 0)
            refIdx = VvcRefIdxLx(lc, rsh.NumRefIdxActive[lx]);
        else if (symMvdFlag != 0)
            refIdx = sh.RefIdxSym[lx];
        return (sbyte)refIdx;
    }

    internal static int MvdsDecode(VvcLocal lc, Ptr<Mv> mvds, int numCpMv, int lx)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcPh ph = fc.Ps.Ph;
        PredictionUnit pu = lc.Cu.Pu;
        MotionInfo mi = pu.Mi;
        int hasNoZeroMvd = 0;

        if (lx == L1 && ph.R.PhMvdL1ZeroFlag != 0 && mi.PredFlag == PF_BI)
        {
            for (int j = 0; j < numCpMv; j++)
                mvds[lx * 3 + j] = default;
        }
        else
        {
            Ptr<Mv> mvd0 = mvds + lx * 3;
            if (lx == L1 && pu.SymMvdFlag != 0)
            {
                mvd0.V.X = -mvds[0].X;
                mvd0.V.Y = -mvds[0].Y;
            }
            else
                HlsMvdCoding(lc, mvd0);
            hasNoZeroMvd |= mvd0.V.X != 0 || mvd0.V.Y != 0 ? 1 : 0;
            for (int j = 1; j < numCpMv; j++)
            {
                Ptr<Mv> mvd = mvds + (lx * 3 + j);
                HlsMvdCoding(lc, mvd);
                mvd.V.X += mvd0.V.X;
                mvd.V.Y += mvd0.V.Y;
                hasNoZeroMvd |= mvd.V.X != 0 || mvd.V.Y != 0 ? 1 : 0;
            }
        }
        return hasNoZeroMvd;
    }

    internal static void MvpAddDifference(MotionInfo mi, int numCpMv, Ptr<Mv> mvds, int amvrShift)
    {
        for (int i = 0; i < 2; i++)
        {
            int mask = i + PF_L0;
            if (((uint)mi.PredFlag & (uint)mask) != 0)
            {
                for (int j = 0; j < numCpMv; j++)
                {
                    Ptr<Mv> mvd = mvds + (i * 3 + j);
                    mi.Mv[i * 3 + j].X += mvd.V.X * (1 << amvrShift);
                    mi.Mv[i * 3 + j].Y += mvd.V.Y * (1 << amvrShift);
                    VvcWrapMv(mi.Mv.H(i * 3 + j));
                }
            }
        }
    }

    internal static int MvpDataIbc(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        PredictionUnit pu = lc.Cu.Pu;
        VvcSps sps = fc.Ps.Sps;
        MotionInfo mi = lc.Cu.Pu.Mi;
        int mvpL0Flag = 0;
        int amvrShift = 4;
        HPtr<Mv> mv = mi.Mv.H();
        int ret = 0;

        mi.PredFlag = PF_IBC;
        mi.NumSbX = 1;
        mi.NumSbY = 1;

        HlsMvdCoding(lc, mv);
        if (sps.MaxNumIbcMergeCand > 1)
            mvpL0Flag = VvcMvpLxFlag(lc);
        if (sps.R.SpsAmvrEnabledFlag != 0 && (mv.V.X != 0 || mv.V.Y != 0))
            amvrShift = VvcAmvrShift(lc, pu.InterAffineFlag, cu.PredMode, 1);

        ret = VvcMvpIbc(lc, mvpL0Flag, amvrShift, mv);
        if (ret != 0)
            return ret;
        VvcStoreMv(lc, mi);

        return 0;
    }

    internal static int MvpData(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        PredictionUnit pu = lc.Cu.Pu;
        VvcSps sps = fc.Ps.Sps;
        VvcPh ph = fc.Ps.Ph;
        VvcSh sh = lc.Sc.Sh;
        H266RawSliceHeader rsh = sh.R;
        MotionInfo mi = pu.Mi;
        int cbWidth = cu.CbWidth;
        int cbHeight = cu.CbHeight;

        InlineArray2<int> mvpLxFlagBuf = default;
        Span<int> mvpLxFlag = mvpLxFlagBuf;
        int cuAffineTypeFlag = 0;
        int numCpMv = 0;
        int amvrEnabled = 0, hasNoZeroMvd = 0, amvrShift = 0;
        InlineArray6<Mv> mvdsBuf = default;
        Span<Mv> mvds = mvdsBuf;

        mi.PredFlag = VvcPredFlag(lc, rsh.ShSliceType == VVC_SLICE_TYPE_B ? 1 : 0);
        if (sps.R.SpsAffineEnabledFlag != 0 && cbWidth >= 16 && cbHeight >= 16)
        {
            pu.InterAffineFlag = (byte)VvcInterAffineFlag(lc);
            SetCbTab(lc, fc.Tab.Iaf, pu.InterAffineFlag);
            if (sps.R.Sps6paramAffineEnabledFlag != 0 && pu.InterAffineFlag != 0)
                cuAffineTypeFlag = VvcCuAffineTypeFlag(lc);
        }
        mi.MotionModelIdc = pu.InterAffineFlag + cuAffineTypeFlag;
        numCpMv = (int)((uint)mi.MotionModelIdc + 1u);

        if (sps.R.SpsSmvdEnabledFlag != 0 && ph.R.PhMvdL1ZeroFlag == 0 && mi.PredFlag == PF_BI && pu.InterAffineFlag == 0 && sh.RefIdxSym[0] > -1 && sh.RefIdxSym[1] > -1)
            pu.SymMvdFlag = VvcSymMvdFlag(lc);

        for (int i = 0; i <= L1; i++)
        {
            int predFlag = PF_L0 + (i == 0 ? 1 : 0);
            if (mi.PredFlag != predFlag)
            {
                mi.RefIdx[i] = RefIdxDecode(lc, sh, pu.SymMvdFlag, i);
                hasNoZeroMvd |= MvdsDecode(lc, mvds.P(), numCpMv, i);
                mvpLxFlag[i] = VvcMvpLxFlag(lc);
            }
        }

        amvrEnabled = mi.MotionModelIdc == MOTION_TRANSLATION ? sps.R.SpsAmvrEnabledFlag : sps.R.SpsAffineAmvrEnabledFlag;
        amvrEnabled &= hasNoZeroMvd;

        amvrShift = VvcAmvrShift(lc, pu.InterAffineFlag, cu.PredMode, amvrEnabled);

        mi.HpelIfIdx = (byte)(amvrShift == 3 ? 1 : 0);
        mi.BcwIdx = (byte)BcwIdxDecode(lc, mi, cbWidth, cbHeight);

        if (mi.MotionModelIdc != 0)
            VvcAffineMvp(lc, mvpLxFlag.P(), amvrShift, mi);
        else
            VvcMvp(lc, mvpLxFlag.P(), amvrShift, mi);

        MvpAddDifference(mi, numCpMv, mvds.P(), amvrShift);

        if (mi.MotionModelIdc != 0)
            VvcStoreSbMvs(lc, pu);
        else
            VvcStoreMv(lc, pu.Mi);

        return 0;
    }

    /// <summary>derive dmvr from 8.5.1 General decoding process for coding units coded in inter prediction mode</summary>
    internal static void DeriveDmvrBdofFlag(VvcLocal lc, PredictionUnit pu)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcPps pps = fc.Ps.Pps;
        VvcPh ph = fc.Ps.Ph;
        VvcSh sh = lc.Sc.Sh;
        int poc = ph.Poc;
        MotionInfo mi = pu.Mi;
        HPtr<sbyte> refIdx = mi.RefIdx.H();
        VvcRefPic rp0 = lc.Sc.Rpl[0].Refs[refIdx[0]];
        VvcRefPic rp1 = lc.Sc.Rpl[1].Refs[refIdx[1]];
        CodingUnit cu = lc.Cu;
        PredWeightTable w = pps.R.PpsWpInfoInPhFlag != 0 ? fc.Ps.Ph.Pwt : sh.Pwt;

        pu.BdofFlag = 0;

        if (mi.PredFlag == PF_BI && poc - rp0.Poc == rp1.Poc - poc && rp0.IsLt == 0 && rp1.IsLt == 0 && cu.CiipFlag == 0 && mi.BcwIdx == 0 && w.WeightFlag[refIdx[0]] == 0 && w.WeightFlag[30 + refIdx[1]] == 0 && w.WeightFlag[15 + refIdx[0]] == 0 && w.WeightFlag[30 + 15 + refIdx[1]] == 0 && cu.CbWidth >= 8 && cu.CbHeight >= 8 && cu.CbWidth * cu.CbHeight >= 128 && rp0.IsScaled == 0 && rp1.IsScaled == 0)
        {
            if (ph.R.PhBdofDisabledFlag == 0 && mi.MotionModelIdc == MOTION_TRANSLATION && pu.MergeSubblockFlag == 0 && pu.SymMvdFlag == 0)
                pu.BdofFlag = 1;
            if (ph.R.PhDmvrDisabledFlag == 0 && pu.GeneralMergeFlag != 0 && pu.MmvdMergeFlag == 0)
                pu.DmvrFlag = 1;
        }
    }

    /// <summary>part of 8.5.1 General decoding process for coding units coded in inter prediction mode</summary>
    internal static void RefineRegularSubblock(VvcLocal lc)
    {
        CodingUnit cu = lc.Cu;
        PredictionUnit pu = lc.Cu.Pu;

        DeriveDmvrBdofFlag(lc, pu);
        if (pu.DmvrFlag != 0 || pu.BdofFlag != 0)
        {
            pu.Mi.NumSbX = cu.CbWidth > 16 ? cu.CbWidth >> 4 : 1;
            pu.Mi.NumSbY = cu.CbHeight > 16 ? cu.CbHeight >> 4 : 1;
        }
    }

    internal static void FillDmvrInfo(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;

        if (cu.PredMode == MODE_IBC || cu.PredMode == MODE_PLT)
            VvcSetIntraMvf(lc, true, cu.PredMode == MODE_IBC ? PF_IBC : PF_PLT, false);
        else
        {
            VvcPps pps = fc.Ps.Pps;
            int stride = CeilRShift(pps.Width, COL_MVF_LOG2);
            int shift = COL_MVF_LOG2 - MIN_PU_LOG2;
            int x0 = CeilRShift(cu.X0, COL_MVF_LOG2);
            int y0 = CeilRShift(cu.Y0, COL_MVF_LOG2);
            int x1 = CeilRShift(cu.X0 + cu.CbWidth, COL_MVF_LOG2);
            int y1 = CeilRShift(cu.Y0 + cu.CbHeight, COL_MVF_LOG2);

            if (x0 >= x1)
                return;

            for (int y = y0; y < y1; y++)
            {
                HPtr<MvField> src = fc.Tab.Mvf + ((y << shift) * pps.MinPuWidth + (x0 << shift));
                HPtr<MvField> dst = fc.Ref.TabDmvrMvf + (y * stride + x0);

                for (int x = 0; x < x1 - x0; x++)
                    dst[x] = src[(x << shift)];
            }
        }
    }

    internal static int InterData(VvcLocal lc)
    {
        CodingUnit cu = lc.Cu;
        PredictionUnit pu = lc.Cu.Pu;
        MotionInfo mi = pu.Mi;
        int ret = 0;

        pu.GeneralMergeFlag = 1;
        if (cu.SkipFlag == 0)
            pu.GeneralMergeFlag = (byte)VvcGeneralMergeFlag(lc);

        if (pu.GeneralMergeFlag != 0)
            ret = HlsMergeData(lc);
        else if (cu.PredMode == MODE_IBC)
            ret = MvpDataIbc(lc);
        else
            ret = MvpData(lc);

        if (ret != 0)
            return ret;

        if (cu.PredMode == MODE_IBC)
            VvcUpdateHmvp(lc, mi);
        else if (pu.MergeGpmFlag == 0 && pu.InterAffineFlag == 0 && pu.MergeSubblockFlag == 0)
        {
            RefineRegularSubblock(lc);
            VvcUpdateHmvp(lc, mi);
        }

        if (pu.DmvrFlag == 0)
            FillDmvrInfo(lc);
        return ret;
    }

    internal static TransformUnit PaletteAddTu(VvcLocal lc, int start, int end, int treeType)
    {
        CodingUnit cu = lc.Cu;
        VvcSps sps = lc.Fc.Ps.Sps;
        TransformUnit tu = AddTu(lc, cu, cu.X0, cu.Y0, cu.CbWidth, cu.CbHeight);

        if (tu == null)
            return null!;

        for (int c = start; c < end; c++)
        {
            int w = tu.Width >> sps.Hshift[c];
            int h = tu.Height >> sps.Vshift[c];
            TransformBlock tb = AddTb(tu, lc, tu.X0, tu.Y0, w, h, c);
            AllocTbCoeffs(lc, tb);
            if (c != CR)
                SetTbSize(lc.Fc, tb);
        }

        if (cu.Plt == null)
            cu.Plt = NewPalette(lc);
        for (int i = 0; i < VVC_MAX_SAMPLE_ARRAYS; i++)
            cu.Plt[i].Size = 0;

        return tu;
    }

    internal static int PalettePredicted(VvcLocal lc, bool localDualTree, int start, int end, Ptr<bool> predictorReused, int predictorSize, int maxEntries)
    {
        CodingUnit cu = lc.Cu;
        int nbPredicted = 0;

        if (localDualTree)
        {
            start = 0;
            end = VVC_MAX_SAMPLE_ARRAYS;
        }

        for (int i = 0; i < predictorSize && nbPredicted < maxEntries; i++)
        {
            int run = VvcPalettePredictorRun(lc, predictorSize - i);
            if (run < 0)
                return run;

            if (run == 1)
                break;

            if (run > 1)
                i += run - 1;

            predictorReused[i] = true;
            for (int c = start; c < end; c++)
                cu.Plt[c].Entries[nbPredicted] = lc.Ep.Pp[c].Entries[i];
            nbPredicted++;
        }

        for (int c = start; c < end; c++)
            cu.Plt[c].Size = (byte)nbPredicted;

        return 0;
    }

    internal static int PaletteSignaled(VvcLocal lc, bool localDualTree, int start, int end, int maxEntries)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        CodingUnit cu = lc.Cu;
        int nbPredicted = cu.Plt[start].Size;
        int nbSignaled = nbPredicted < maxEntries ? VvcNumSignalledPaletteEntries(lc, maxEntries - nbPredicted) : 0;
        int size = nbPredicted + nbSignaled;
        bool dualTreeLuma = localDualTree && cu.TreeType == DUAL_TREE_LUMA;

        if (nbSignaled < 0)
            return ErrInvalidData;

        for (int c = start; c < end; c++)
        {
            Palette plt = cu.Plt[c];
            for (int i = nbPredicted; i < size; i++)
            {
                plt.Entries[i] = (ushort)VvcNewPaletteEntries(lc, sps.BitDepth);
                if (dualTreeLuma)
                {
                    cu.Plt[c + 1].Entries[i] = (ushort)(1 << sps.BitDepth - 1);
                    cu.Plt[c + 2].Entries[i] = (ushort)(1 << sps.BitDepth - 1);
                }
            }
            plt.Size = (byte)size;
        }

        return 0;
    }

    internal static void PaletteUpdatePredictor(VvcLocal lc, bool localDualTree, int start, int end, Ptr<bool> predictorReused, int predictorSize)
    {
        CodingUnit cu = lc.Cu;
        int maxPredictor = VVC_MAX_NUM_PALETTE_PREDICTOR_SIZE >> (cu.TreeType != SINGLE_TREE && !localDualTree ? 1 : 0);

        if (localDualTree)
        {
            start = 0;
            end = VVC_MAX_SAMPLE_ARRAYS;
        }

        for (int c = start; c < end; c++)
        {
            Palette pp = lc.Ep.Pp[c];
            Palette plt = cu.Plt[c];
            int i = cu.Plt[start].Size;

            // copy unused predictors to the end of plt
            for (int j = 0; j < predictorSize && i < maxPredictor; j++)
            {
                if (!predictorReused[j])
                {
                    plt.Entries[i] = pp.Entries[j];
                    i++;
                }
            }

            pp.Entries.H().CopyFrom(plt.Entries.H(), i);
            pp.Size = (byte)i;
        }
    }

    internal static int PaletteQp(VvcLocal lc, int treeType, bool escapePresent)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcPps pps = fc.Ps.Pps;
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        CodingUnit cu = lc.Cu;
        int ret = 0;

        if (treeType != DUAL_TREE_CHROMA)
        {
            bool hasQpDelta = escapePresent && pps.R.PpsCuQpDeltaEnabledFlag != 0 && lc.Parse.IsCuQpDeltaCoded == 0;
            ret = SetQpY(lc, cu.X0, cu.Y0, (int)(hasQpDelta ? 1 : 0));
            if (ret < 0)
                return ret;
        }

        if (treeType != DUAL_TREE_LUMA)
        {
            if (rsh.ShCuChromaQpOffsetEnabledFlag != 0 && lc.Parse.IsCuChromaQpOffsetCoded == 0)
                ChromaQpOffsetDecode(lc, 0, 1);
            SetQpC(lc);
        }

        return 0;
    }

    internal static int PaletteSubblockData(VvcLocal lc, int maxIndex, int subsetId, bool transpose, Ptr<byte> runType, Ptr<byte> index, Ptr<int> prevRunPos, Ptr<bool> adjust)
    {
        CodingUnit cu = lc.Cu;
        TransformUnit tu = cu.Tus.Head;
        VvcSps sps = lc.Fc.Ps.Sps;
        int width = tu.Tbs[0].TbWidth;
        int height = tu.Tbs[0].TbHeight;
        int minPos = subsetId << 4;
        int maxPos = Min(minPos + 16, width * height);
        int wmask = width - 1;
        int hmask = height - 1;
        int wlog2 = 31 - BitOperations.LeadingZeroCount((uint)(uint)(width | 1));
        int hlog2 = 31 - BitOperations.LeadingZeroCount((uint)(uint)(height | 1));
        int startIdx = tu.Tbs[0].CIdx;
        byte esc = cu.Plt[tu.Tbs[0].CIdx].Size;
        InlineArray16<byte> runCopyBuf = default;
        Span<byte> runCopy = runCopyBuf;

        for (int i = minPos; i < maxPos; i++)
        {
            int xc = transpose ? i >> hlog2 : i & wmask ^ -(i >> wlog2 & 1) & wmask;
            int yc = !transpose ? i >> wlog2 : i & hmask ^ -(i >> hlog2 & 1) & hmask;

            if (i > 0 && maxIndex > 0)
                runCopy[i - minPos] = (byte)(VvcRunCopyFlag(lc, runType[i - 1], prevRunPos[0], i) ? 1 : 0);

            runType[i] = 0;
            if (maxIndex > 0 && runCopy[i - minPos] == 0)
            {
                if (((!transpose && yc > 0) || (transpose && xc > 0)) && i > 0 && runType[i - 1] == 0)
                    runType[i] = (byte)(VvcCopyAbovePaletteIndicesFlag(lc) ? 1 : 0);
                prevRunPos[0] = i;
            }
            else if (i > 0)
                runType[i] = runType[i - 1];
        }

        for (int i = minPos; i < maxPos; i++)
        {
            int xc = transpose ? i >> hlog2 : i & wmask ^ -(i >> wlog2 & 1) & wmask;
            int yc = !transpose ? i >> wlog2 : i & hmask ^ -(i >> hlog2 & 1) & hmask;
            int prevXc = i > 0 ? transpose ? i - 1 >> hlog2 : i - 1 & wmask ^ -(i - 1 >> wlog2 & 1) & wmask : 0;
            int prevYc = i > 0 ? !transpose ? i - 1 >> wlog2 : i - 1 & hmask ^ -(i - 1 >> hlog2 & 1) & hmask : 0;

            int idx = 0;
            if (maxIndex > 0 && runCopy[i - minPos] == 0 && runType[i] == 0)
            {
                if (maxIndex - (int)(adjust[0] ? 1 : 0) > 0)
                    idx = VvcPaletteIdxIdc(lc, maxIndex, adjust[0]);
                if (i > 0)
                {
                    int refIdx = runType[i - 1] == 0 ? index[prevYc * width + prevXc] : index[(yc - (!transpose ? 1 : 0)) * width + (xc - (int)(transpose ? 1 : 0))];
                    idx += idx >= refIdx ? 1 : 0;
                }
                adjust[0] = true;
            }
            else
                idx = index[prevYc * width + prevXc];

            if (runType[i] == 0)
                index[yc * width + xc] = (byte)idx;
            else
                index[yc * width + xc] = index[(yc - (!transpose ? 1 : 0)) * width + (xc - (int)(transpose ? 1 : 0))];
        }

        for (int c = 0; c < tu.NbTbs; c++)
        {
            TransformBlock tb = tu.Tbs[c];
            int cIdx = tb.CIdx;
            Palette plt = cu.Plt[cIdx];
            int scale = VvcPaletteDeriveScale(lc, tu, tb);
            int hs = sps.Hshift[cIdx] - sps.Hshift[startIdx];
            int vs = sps.Vshift[cIdx] - sps.Vshift[startIdx];

            for (int i = minPos; i < maxPos; i++)
            {
                int xc = transpose ? i >> hlog2 : i & wmask ^ -(i >> wlog2 & 1) & wmask;
                int yc = !transpose ? i >> wlog2 : i & hmask ^ -(i >> hlog2 & 1) & hmask;
                if ((xc & hs) == 0 && (yc & vs) == 0)
                {
                    int v = index[yc * width + xc];
                    if (v == esc)
                    {
                        int coeff = VvcPaletteEscapeVal(lc, (1 << sps.BitDepth) - 1);
                        if (coeff < 0)
                            return ErrInvalidData;
                        int pixel = (int)Clip((long)coeff * (long)scale > 0L ? (long)coeff * (long)scale + (long)(1 << 6 >> 1) >> 6 : (long)coeff * (long)scale + (long)(1 << 6 >> 1) - 1L >> 6, 0L, (1L << sps.BitDepth) - 1L);
                        tb.Coeffs[(yc >> vs) * tb.TbWidth + (xc >> hs)] = pixel;
                    }
                    else
                        tb.Coeffs[(yc >> vs) * tb.TbWidth + (xc >> hs)] = plt.Entries[v];
                }
            }
        }

        return 0;
    }

    internal static int HlsPaletteCoding(VvcLocal lc, int treeType)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        CodingUnit cu = lc.Cu;
        Palette[] pp = lc.Ep.Pp;
        int maxEntries = treeType == SINGLE_TREE ? 31 : 15;
        bool localDualTree = treeType != SINGLE_TREE && (!(rsh.ShSliceType == VVC_SLICE_TYPE_I) || (rsh.ShSliceType == VVC_SLICE_TYPE_I && sps.R.SpsQtbttDualTreeIntraFlag == 0));
        bool escapePresent = false;
        bool transpose = false;
        bool adjust = false;
        int maxIndex = 0;
        int prevRunPos = 0;

        int predictorSize = 0, start = 0, end = 0, ret = 0;
        Stack63<bool> reusedBuf = default;
        Span<bool> reused = reusedBuf;
        Span<byte> runType = stackalloc byte[4096];
        Span<byte> index = stackalloc byte[4096];

        TransformUnit tu = null!;

        VvcChannelRange(new Ptr<int>(ref start), new Ptr<int>(ref end), treeType, sps.R.SpsChromaFormatIdc);

        tu = PaletteAddTu(lc, start, end, treeType);
        if (tu == null)
            return ErrNoMem;

        predictorSize = pp[start].Size;
        reused.P().Clear((int)(1UL * (ulong)predictorSize));

        ret = PalettePredicted(lc, localDualTree, start, end, reused.P(), predictorSize, maxEntries);
        if (ret < 0)
            return ret;

        ret = PaletteSignaled(lc, localDualTree, start, end, maxEntries);
        if (ret < 0)
            return ret;

        PaletteUpdatePredictor(lc, localDualTree, start, end, reused.P(), predictorSize);

        if (cu.Plt[start].Size > 0)
            escapePresent = VvcPaletteEscapeValPresentFlag(lc);

        maxIndex = cu.Plt[start].Size - 1 + (int)(escapePresent ? 1 : 0);
        if (maxIndex > 0)
        {
            adjust = false;
            transpose = VvcPaletteTransposeFlag(lc);
        }

        ret = PaletteQp(lc, treeType, escapePresent);
        if (ret < 0)
            return ret;

        index[0] = 0;
        for (int i = 0; i <= tu.Tbs[0].TbWidth * tu.Tbs[0].TbHeight - 1 >> 4; i++)
        {
            ret = PaletteSubblockData(lc, maxIndex, i, transpose, runType.P(), index.P(), new Ptr<int>(ref prevRunPos), new Ptr<bool>(ref adjust));
            if (ret < 0)
                return ret;
        }

        return 0;
    }

    internal static int IntraData(VvcLocal lc)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        CodingUnit cu = lc.Cu;
        int treeType = cu.TreeType;
        bool predModePltFlag = cu.PredMode == MODE_PLT;
        int ret = 0;

        if (treeType == SINGLE_TREE || treeType == DUAL_TREE_LUMA)
        {
            if (predModePltFlag)
            {
                if ((ret = HlsPaletteCoding(lc, treeType)) < 0)
                    return ret;
                VvcSetIntraMvf(lc, false, PF_PLT, false);
            }
            else
            {
                IntraLumaPredModes(lc);
                VvcSetIntraMvf(lc, false, PF_INTRA, cu.CiipFlag != 0);
            }
        }
        if ((treeType == SINGLE_TREE || treeType == DUAL_TREE_CHROMA) && sps.R.SpsChromaFormatIdc != 0)
        {
            if (predModePltFlag && treeType == DUAL_TREE_CHROMA)
            {
                if ((ret = HlsPaletteCoding(lc, treeType)) < 0)
                    return ret;
            }
            else if (!predModePltFlag)
                IntraChromaPredModes(lc);
        }

        return ret;
    }

    internal static int HlsCodingUnit(VvcLocal lc, int x0, int y0, int cbWidth, int cbHeight, int cqtDepth, int treeType, int modeType)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        bool is128 = cbWidth > 64 || cbHeight > 64;
        int ret = 0;

        CodingUnit cu = AddCu(lc, x0, y0, cbWidth, cbHeight, cqtDepth, treeType);

        if (cu == null)
            return ErrNoMem;

        VvcSetNeighbourAvailable(lc, cu.X0, cu.Y0, cu.CbWidth, cu.CbHeight);

        if (rsh.ShSliceType == VVC_SLICE_TYPE_I && is128)
            modeType = MODE_TYPE_INTRA;
        cu.PredMode = PredModeDecode(lc, treeType, modeType);

        if (cu.PredMode == MODE_INTRA && sps.R.SpsActEnabledFlag != 0 && treeType == SINGLE_TREE)
            cu.ActEnabledFlag = (byte)VvcCuActEnabledFlag(lc);

        if (cu.PredMode == MODE_INTRA || cu.PredMode == MODE_PLT)
            ret = IntraData(lc);
        else if (treeType != DUAL_TREE_CHROMA)    // MODE_INTER or MODE_IBC
            ret = InterData(lc);

        if (ret < 0)
            return ret;

        if (cu.PredMode != MODE_INTRA && cu.PredMode != MODE_PLT && lc.Cu.Pu.GeneralMergeFlag == 0)
            cu.CodedFlag = (byte)VvcCuCodedFlag(lc);
        else
            cu.CodedFlag = (byte)(!(cu.SkipFlag != 0 || cu.PredMode == MODE_PLT) ? 1 : 0);

        if (cu.CodedFlag != 0)
        {
            SbtInfo(lc, sps);
            if (sps.R.SpsActEnabledFlag != 0 && cu.PredMode != MODE_INTRA && treeType == SINGLE_TREE)
                cu.ActEnabledFlag = (byte)VvcCuActEnabledFlag(lc);
            lc.Parse.LfnstDcOnly = 1;
            lc.Parse.LfnstZeroOutSigCoeffFlag = 1;
            lc.Parse.MtsDcOnly = 1;
            lc.Parse.MtsZeroOutSigCoeffFlag = 1;
            ret = HlsTransformTree(lc, x0, y0, cbWidth, cbHeight, cu.ChType);
            if (ret < 0)
                return ret;
            cu.LfnstIdx = LfnstIdxDecode(lc);
            cu.MtsIdx = MtsIdxDecode(lc);
            SetQpC(lc);
        }
        else if (cu.PredMode != MODE_PLT)
        {
            ret = SkippedTransformTreeUnit(lc);
            if (ret < 0)
                return ret;
        }
        SetCuTabs(lc, cu);

        return 0;
    }

    internal static int DeriveModeTypeCondition(VvcLocal lc, int split, int cbWidth, int cbHeight, int modeTypeCurr)
    {
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        VvcSps sps = lc.Fc.Ps.Sps;
        int area = cbWidth * cbHeight;

        if ((rsh.ShSliceType == VVC_SLICE_TYPE_I && sps.R.SpsQtbttDualTreeIntraFlag != 0) || modeTypeCurr != MODE_TYPE_ALL || sps.R.SpsChromaFormatIdc == 0 || sps.R.SpsChromaFormatIdc == CHROMA_FORMAT_444)
            return 0;
        if ((area == 64 && (split == SPLIT_QT || split == SPLIT_TT_HOR || split == SPLIT_TT_VER)) || (area == 32 && (split == SPLIT_BT_HOR || split == SPLIT_BT_VER)))
            return 1;
        if ((area == 64 && (split == SPLIT_BT_HOR || split == SPLIT_BT_VER) && sps.R.SpsChromaFormatIdc == CHROMA_FORMAT_420) || (area == 128 && (split == SPLIT_TT_HOR || split == SPLIT_TT_VER) && sps.R.SpsChromaFormatIdc == CHROMA_FORMAT_420) || (cbWidth == 8 && split == SPLIT_BT_VER) || (cbWidth == 16 && split == SPLIT_TT_VER))
            return 1 + (!(rsh.ShSliceType == VVC_SLICE_TYPE_I) ? 1 : 0);

        return 0;
    }

    internal static int ModeTypeDecode(VvcLocal lc, int x0, int y0, int cbWidth, int cbHeight, int split, int chType, int modeTypeCurr)
    {
        int modeType = 0;
        int modeTypeCondition = DeriveModeTypeCondition(lc, split, cbWidth, cbHeight, modeTypeCurr);

        if (modeTypeCondition == 1)
            modeType = MODE_TYPE_INTRA;
        else if (modeTypeCondition == 2)
            modeType = VvcNonInterFlag(lc, x0, y0, chType) != 0 ? MODE_TYPE_INTRA : MODE_TYPE_INTER;
        else
            modeType = modeTypeCurr;

        return modeType;
    }

    internal static int CodingTreeBtv(VvcLocal lc, int x0, int y0, int cbWidth, int cbHeight, int qgOnY, int qgOnC, int cbSubDiv, int cqtDepth, int mttDepth, int depthOffset, int treeType, int modeType)
    {
        VvcPps pps = lc.Fc.Ps.Pps;
        int x1 = x0 + cbWidth / 2;
        int ret = 0;

        depthOffset += x0 + cbWidth > pps.Width ? 1 : 0;
        ret = HlsCodingTree(lc, x0, y0, cbWidth / 2, cbHeight, qgOnY, qgOnC, cbSubDiv + 1, cqtDepth, mttDepth + 1, depthOffset, 0, SPLIT_BT_VER, treeType, modeType);
        if (ret < 0)
            return ret;
        if (x1 < pps.Width)
        {
            ret = HlsCodingTree(lc, x1, y0, cbWidth / 2, cbHeight, qgOnY, qgOnC, cbSubDiv + 1, cqtDepth, mttDepth + 1, depthOffset, 1, SPLIT_BT_VER, treeType, modeType);
            if (ret < 0)
                return ret;
        }

        return 0;
    }

    internal static int CodingTreeBth(VvcLocal lc, int x0, int y0, int cbWidth, int cbHeight, int qgOnY, int qgOnC, int cbSubDiv, int cqtDepth, int mttDepth, int depthOffset, int treeType, int modeType)
    {
        VvcPps pps = lc.Fc.Ps.Pps;
        int y1 = y0 + cbHeight / 2;
        int ret = 0;

        depthOffset += y0 + cbHeight > pps.Height ? 1 : 0;
        ret = HlsCodingTree(lc, x0, y0, cbWidth, cbHeight / 2, qgOnY, qgOnC, cbSubDiv + 1, cqtDepth, mttDepth + 1, depthOffset, 0, SPLIT_BT_HOR, treeType, modeType);
        if (ret < 0)
            return ret;
        if (y1 < pps.Height)
        {
            ret = HlsCodingTree(lc, x0, y1, cbWidth, cbHeight / 2, qgOnY, qgOnC, cbSubDiv + 1, cqtDepth, mttDepth + 1, depthOffset, 1, SPLIT_BT_HOR, treeType, modeType);
            if (ret < 0)
                return ret;
        }

        return 0;
    }

    internal static int CodingTreeTtv(VvcLocal lc, int x0, int y0, int cbWidth, int cbHeight, int qgOnY, int qgOnC, int cbSubDiv, int cqtDepth, int mttDepth, int depthOffset, int treeType, int modeType)
    {
        VvcSh sh = lc.Sc.Sh;
        int x1 = x0 + cbWidth / 4;
        int x2 = x0 + cbWidth * 3 / 4;
        int ret = 0;

        qgOnY = qgOnY != 0 && cbSubDiv + 2 <= sh.CuQpDeltaSubdiv ? 1 : 0;
        qgOnC = qgOnC != 0 && cbSubDiv + 2 <= sh.CuChromaQpOffsetSubdiv ? 1 : 0;

        ret = HlsCodingTree(lc, x0, y0, cbWidth / 4, cbHeight, qgOnY, qgOnC, cbSubDiv + 2, cqtDepth, mttDepth + 1, depthOffset, 0, SPLIT_TT_VER, treeType, modeType);
        if (ret < 0)
            return ret;
        ret = HlsCodingTree(lc, x1, y0, cbWidth / 2, cbHeight, qgOnY, qgOnC, cbSubDiv + 1, cqtDepth, mttDepth + 1, depthOffset, 1, SPLIT_TT_VER, treeType, modeType);
        if (ret < 0)
            return ret;
        ret = HlsCodingTree(lc, x2, y0, cbWidth / 4, cbHeight, qgOnY, qgOnC, cbSubDiv + 2, cqtDepth, mttDepth + 1, depthOffset, 2, SPLIT_TT_VER, treeType, modeType);
        if (ret < 0)
            return ret;

        return 0;
    }

    internal static int CodingTreeTth(VvcLocal lc, int x0, int y0, int cbWidth, int cbHeight, int qgOnY, int qgOnC, int cbSubDiv, int cqtDepth, int mttDepth, int depthOffset, int treeType, int modeType)
    {
        VvcSh sh = lc.Sc.Sh;
        int y1 = y0 + cbHeight / 4;
        int y2 = y0 + 3 * cbHeight / 4;
        int ret = 0;

        qgOnY = qgOnY != 0 && cbSubDiv + 2 <= sh.CuQpDeltaSubdiv ? 1 : 0;
        qgOnC = qgOnC != 0 && cbSubDiv + 2 <= sh.CuChromaQpOffsetSubdiv ? 1 : 0;

        ret = HlsCodingTree(lc, x0, y0, cbWidth, cbHeight / 4, qgOnY, qgOnC, cbSubDiv + 2, cqtDepth, mttDepth + 1, depthOffset, 0, SPLIT_TT_HOR, treeType, modeType);
        if (ret < 0)
            return ret;
        ret = HlsCodingTree(lc, x0, y1, cbWidth, cbHeight / 2, qgOnY, qgOnC, cbSubDiv + 1, cqtDepth, mttDepth + 1, depthOffset, 1, SPLIT_TT_HOR, treeType, modeType);
        if (ret < 0)
            return ret;
        ret = HlsCodingTree(lc, x0, y2, cbWidth, cbHeight / 4, qgOnY, qgOnC, cbSubDiv + 2, cqtDepth, mttDepth + 1, depthOffset, 2, SPLIT_TT_HOR, treeType, modeType);
        if (ret < 0)
            return ret;

        return 0;
    }

    internal static int CodingTreeQt(VvcLocal lc, int x0, int y0, int cbWidth, int cbHeight, int qgOnY, int qgOnC, int cbSubDiv, int cqtDepth, int mttDepth, int depthOffset, int treeType, int modeType)
    {
        VvcPps pps = lc.Fc.Ps.Pps;
        int x1 = x0 + cbWidth / 2;
        int y1 = y0 + cbHeight / 2;
        int ret = 0;

        ret = HlsCodingTree(lc, x0, y0, cbWidth / 2, cbHeight / 2, qgOnY, qgOnC, cbSubDiv + 2, cqtDepth + 1, 0, 0, 0, SPLIT_QT, treeType, modeType);
        if (ret < 0)
            return ret;
        if (x1 < pps.Width)
        {
            ret = HlsCodingTree(lc, x1, y0, cbWidth / 2, cbHeight / 2, qgOnY, qgOnC, cbSubDiv + 2, cqtDepth + 1, 0, 0, 1, SPLIT_QT, treeType, modeType);
            if (ret < 0)
                return ret;
        }
        if (y1 < pps.Height)
        {
            ret = HlsCodingTree(lc, x0, y1, cbWidth / 2, cbHeight / 2, qgOnY, qgOnC, cbSubDiv + 2, cqtDepth + 1, 0, 0, 2, SPLIT_QT, treeType, modeType);
            if (ret < 0)
                return ret;
        }
        if (x1 < pps.Width && y1 < pps.Height)
        {
            ret = HlsCodingTree(lc, x1, y1, cbWidth / 2, cbHeight / 2, qgOnY, qgOnC, cbSubDiv + 2, cqtDepth + 1, 0, 0, 3, SPLIT_QT, treeType, modeType);
            if (ret < 0)
                return ret;
        }

        return 0;
    }

    internal static int HlsCodingTree(VvcLocal lc, int x0, int y0, int cbWidth, int cbHeight, int qgOnY, int qgOnC, int cbSubDiv, int cqtDepth, int mttDepth, int depthOffset, int partIdx, int lastSplitMode, int treeTypeCurr, int modeTypeCurr)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcPps pps = fc.Ps.Pps;
        VvcSh sh = lc.Sc.Sh;
        H266RawSliceHeader rsh = sh.R;
        int chType = treeTypeCurr == DUAL_TREE_CHROMA ? 1 : 0;
        int ret = 0;
        VvcAllowedSplit allowed = default;

        if (pps.R.PpsCuQpDeltaEnabledFlag != 0 && qgOnY != 0 && cbSubDiv <= sh.CuQpDeltaSubdiv)
        {
            lc.Parse.IsCuQpDeltaCoded = 0;
            lc.Parse.CuQgTopLeftX = x0;
            lc.Parse.CuQgTopLeftY = y0;
        }
        if (rsh.ShCuChromaQpOffsetEnabledFlag != 0 && qgOnC != 0 && cbSubDiv <= sh.CuChromaQpOffsetSubdiv)
        {
            lc.Parse.IsCuChromaQpOffsetCoded = 0;
            lc.Parse.ChromaQpOffset.H().Clear(3);
        }

        CanSplit(lc, x0, y0, cbWidth, cbHeight, mttDepth, depthOffset, partIdx, lastSplitMode, treeTypeCurr, modeTypeCurr, new Ptr<VvcAllowedSplit>(ref allowed));
        if (VvcSplitCuFlag(lc, x0, y0, cbWidth, cbHeight, chType, new Ptr<VvcAllowedSplit>(ref allowed)) != 0)
        {
            int split = VvcSplitMode(lc, x0, y0, cbWidth, cbHeight, cqtDepth, mttDepth, chType, new Ptr<VvcAllowedSplit>(ref allowed));
            int modeType = ModeTypeDecode(lc, x0, y0, cbWidth, cbHeight, split, chType, modeTypeCurr);

            int treeType = (int)(modeType == MODE_TYPE_INTRA ? (uint)DUAL_TREE_LUMA : (uint)treeTypeCurr);

            if (split != SPLIT_QT)
            {
                if ((x0 & 31) == 0 && (y0 & 31) == 0 && mttDepth <= 1)
                    fc.Tab.Msm[mttDepth][(y0 >> 5) * fc.Ps.Pps.Width32 + (x0 >> 5)] = (byte)split;
            }
            ret = CodingTree((int)((uint)split - 1u), lc, x0, y0, cbWidth, cbHeight, qgOnY, qgOnC, cbSubDiv, cqtDepth, mttDepth, depthOffset, treeType, modeType);
            if (ret < 0)
                return ret;
            if (modeTypeCurr == MODE_TYPE_ALL && modeType == MODE_TYPE_INTRA)
            {
                ret = HlsCodingTree(lc, x0, y0, cbWidth, cbHeight, 0, qgOnC, cbSubDiv, cqtDepth, mttDepth, 0, 0, split, DUAL_TREE_CHROMA, modeType);
                if (ret < 0)
                    return ret;
            }
        }
        else
        {
            ret = HlsCodingUnit(lc, x0, y0, cbWidth, cbHeight, cqtDepth, treeTypeCurr, modeTypeCurr);
            if (ret < 0)
                return ret;
        }

        return 0;
    }

    internal static int DualTreeImplicitQtSplit(VvcLocal lc, int x0, int y0, int cbSize, int cqtDepth)
    {
        VvcSh sh = lc.Sc.Sh;
        H266RawSliceHeader rsh = sh.R;
        VvcPps pps = lc.Fc.Ps.Pps;
        int cbSubdiv = 2 * cqtDepth;
        int ret = 0;

        if (cbSize > 64)
        {
            int x1 = x0 + cbSize / 2;
            int y1 = y0 + cbSize / 2;
            if (pps.R.PpsCuQpDeltaEnabledFlag != 0 && cbSubdiv <= sh.CuQpDeltaSubdiv)
            {
                lc.Parse.IsCuQpDeltaCoded = 0;
                lc.Parse.CuQgTopLeftX = x0;
                lc.Parse.CuQgTopLeftY = y0;
            }
            if (rsh.ShCuChromaQpOffsetEnabledFlag != 0 && cbSubdiv <= sh.CuChromaQpOffsetSubdiv)
            {
                lc.Parse.IsCuChromaQpOffsetCoded = 0;
                lc.Parse.ChromaQpOffset.H().Clear(3);
            }
            ret = DualTreeImplicitQtSplit(lc, x0, y0, cbSize / 2, cqtDepth + 1);
            if (ret < 0)
                return ret;
            if (x1 < pps.Width)
            {
                ret = DualTreeImplicitQtSplit(lc, x1, y0, cbSize / 2, cqtDepth + 1);
                if (ret < 0)
                    return ret;
            }
            if (y1 < pps.Height)
            {
                ret = DualTreeImplicitQtSplit(lc, x0, y1, cbSize / 2, cqtDepth + 1);
                if (ret < 0)
                    return ret;
            }
            if (x1 < pps.Width && y1 < pps.Height)
            {
                ret = DualTreeImplicitQtSplit(lc, x1, y1, cbSize / 2, cqtDepth + 1);
                if (ret < 0)
                    return ret;
            }
        }
        else
        {
            {
                const int qgOnY = 1;
                ret = HlsCodingTree(lc, x0, y0, cbSize, cbSize, qgOnY, qgOnY == 0 ? 1 : 0, cbSubdiv, cqtDepth, 0, 0, 0, SPLIT_NONE, DUAL_TREE_LUMA, MODE_TYPE_ALL);
                if (ret < 0)
                    return ret;
            }
            {
                int qgOnY = DUAL_TREE_CHROMA == DUAL_TREE_LUMA ? 1 : 0;
                ret = HlsCodingTree(lc, x0, y0, cbSize, cbSize, qgOnY, qgOnY == 0 ? 1 : 0, cbSubdiv, cqtDepth, 0, 0, 0, SPLIT_NONE, DUAL_TREE_CHROMA, MODE_TYPE_ALL);
                if (ret < 0)
                    return ret;
            }
        }
        return 0;
    }

    internal static void HlsSao(VvcLocal lc, int rx, int ry)
    {
        VvcFrameCtx fc = lc.Fc;
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        int saoMergeLeftFlag = 0;
        int saoMergeUpFlag = 0;
        SaoParams sao = fc.Tab.Sao[ry * fc.Ps.Pps.CtbWidth + rx];
        int cIdx = 0, i = 0;

        if (rsh.ShSaoLumaUsedFlag != 0 || rsh.ShSaoChromaUsedFlag != 0)
        {
            if (rx > 0)
            {
                if (lc.CtbLeftFlag != 0)
                    saoMergeLeftFlag = VvcSaoMergeFlagDecode(lc);
            }
            if (ry > 0 && saoMergeLeftFlag == 0)
            {
                if (lc.CtbUpFlag != 0)
                    saoMergeUpFlag = VvcSaoMergeFlagDecode(lc);
            }
        }

        for (cIdx = 0; cIdx < (fc.Ps.Sps.R.SpsChromaFormatIdc != 0 ? 3 : 1); cIdx++)
        {
            int saoUsedFlag = cIdx == 0 ? rsh.ShSaoLumaUsedFlag : rsh.ShSaoChromaUsedFlag;
            if (saoUsedFlag == 0)
            {
                sao.TypeIdx[cIdx] = SAO_NOT_APPLIED;
                continue;
            }

            if (cIdx == 2)
            {
                sao.TypeIdx[2] = sao.TypeIdx[1];
                sao.EoClass[2] = sao.EoClass[1];
            }
            else
            {
                if (saoMergeUpFlag == 0 && saoMergeLeftFlag == 0)
                    sao.TypeIdx[cIdx] = (byte)VvcSaoTypeIdxDecode(lc);
                else if (saoMergeLeftFlag != 0)
                    sao.TypeIdx[cIdx] = fc.Tab.Sao[ry * fc.Ps.Pps.CtbWidth + (rx - 1)].TypeIdx[cIdx];
                else if (saoMergeUpFlag != 0)
                    sao.TypeIdx[cIdx] = fc.Tab.Sao[(ry - 1) * fc.Ps.Pps.CtbWidth + rx].TypeIdx[cIdx];
                else
                    sao.TypeIdx[cIdx] = 0;
            }

            if (sao.TypeIdx[cIdx] == SAO_NOT_APPLIED)
                continue;

            for (i = 0; i < 4; i++)
            {
                if (saoMergeUpFlag == 0 && saoMergeLeftFlag == 0)
                    sao.OffsetAbs[cIdx * 4 + i] = VvcSaoOffsetAbsDecode(lc);
                else if (saoMergeLeftFlag != 0)
                    sao.OffsetAbs[cIdx * 4 + i] = fc.Tab.Sao[ry * fc.Ps.Pps.CtbWidth + (rx - 1)].OffsetAbs[cIdx * 4 + i];
                else if (saoMergeUpFlag != 0)
                    sao.OffsetAbs[cIdx * 4 + i] = fc.Tab.Sao[(ry - 1) * fc.Ps.Pps.CtbWidth + rx].OffsetAbs[cIdx * 4 + i];
                else
                    sao.OffsetAbs[cIdx * 4 + i] = 0;
            }

            if (sao.TypeIdx[cIdx] == SAO_BAND)
            {
                for (i = 0; i < 4; i++)
                {
                    if (sao.OffsetAbs[cIdx * 4 + i] != 0)
                    {
                        if (saoMergeUpFlag == 0 && saoMergeLeftFlag == 0)
                            sao.OffsetSign[cIdx * 4 + i] = VvcSaoOffsetSignDecode(lc);
                        else if (saoMergeLeftFlag != 0)
                            sao.OffsetSign[cIdx * 4 + i] = fc.Tab.Sao[ry * fc.Ps.Pps.CtbWidth + (rx - 1)].OffsetSign[cIdx * 4 + i];
                        else if (saoMergeUpFlag != 0)
                            sao.OffsetSign[cIdx * 4 + i] = fc.Tab.Sao[(ry - 1) * fc.Ps.Pps.CtbWidth + rx].OffsetSign[cIdx * 4 + i];
                        else
                            sao.OffsetSign[cIdx * 4 + i] = 0;
                    }
                    else
                        sao.OffsetSign[cIdx * 4 + i] = 0;
                }
                if (saoMergeUpFlag == 0 && saoMergeLeftFlag == 0)
                    sao.BandPosition[cIdx] = (byte)VvcSaoBandPositionDecode(lc);
                else if (saoMergeLeftFlag != 0)
                    sao.BandPosition[cIdx] = fc.Tab.Sao[ry * fc.Ps.Pps.CtbWidth + (rx - 1)].BandPosition[cIdx];
                else if (saoMergeUpFlag != 0)
                    sao.BandPosition[cIdx] = fc.Tab.Sao[(ry - 1) * fc.Ps.Pps.CtbWidth + rx].BandPosition[cIdx];
                else
                    sao.BandPosition[cIdx] = 0;
            }
            else if (cIdx != 2)
            {
                if (saoMergeUpFlag == 0 && saoMergeLeftFlag == 0)
                    sao.EoClass[cIdx] = VvcSaoEoClassDecode(lc);
                else if (saoMergeLeftFlag != 0)
                    sao.EoClass[cIdx] = fc.Tab.Sao[ry * fc.Ps.Pps.CtbWidth + (rx - 1)].EoClass[cIdx];
                else if (saoMergeUpFlag != 0)
                    sao.EoClass[cIdx] = fc.Tab.Sao[(ry - 1) * fc.Ps.Pps.CtbWidth + rx].EoClass[cIdx];
                else
                    sao.EoClass[cIdx] = 0;
            }

            // Inferred parameters
            sao.OffsetVal[cIdx * 5] = 0;
            for (i = 0; i < 4; i++)
            {
                sao.OffsetVal[cIdx * 5 + i + 1] = (short)sao.OffsetAbs[cIdx * 4 + i];
                if (sao.TypeIdx[cIdx] == SAO_EDGE)
                {
                    if (i > 1)
                        sao.OffsetVal[cIdx * 5 + i + 1] = (short)-sao.OffsetVal[cIdx * 5 + i + 1];
                }
                else if (sao.OffsetSign[cIdx * 4 + i] != 0)
                    sao.OffsetVal[cIdx * 5 + i + 1] = (short)-sao.OffsetVal[cIdx * 5 + i + 1];
                sao.OffsetVal[cIdx * 5 + i + 1] *= (short)(1 << fc.Ps.Sps.BitDepth - Min(10, fc.Ps.Sps.BitDepth));
            }
        }
    }

    internal static void AlfParams(VvcLocal lc, int rx, int ry)
    {
        VvcFrameCtx fc = lc.Fc;
        H266RawSliceHeader sh = lc.Sc.Sh.R;
        AlfParams alf = fc.Tab.Alf[ry * fc.Ps.Pps.CtbWidth + rx];

        alf.CtbFlag[0] = alf.CtbFlag[1] = alf.CtbFlag[2] = 0;
        alf.CtbCcIdc[0] = alf.CtbCcIdc[1] = 0;
        if (sh.ShAlfEnabledFlag != 0)
        {
            alf.CtbFlag[0] = (byte)VvcAlfCtbFlag(lc, rx, ry, 0);
            if (alf.CtbFlag[0] != 0)
            {
                byte alfUseApsFlag = 0;
                if (sh.ShNumAlfApsIdsLuma > 0)
                    alfUseApsFlag = (byte)VvcAlfUseApsFlag(lc);
                if (alfUseApsFlag != 0)
                {
                    alf.CtbFiltSetIdxY = 16;
                    if (sh.ShNumAlfApsIdsLuma > 1)
                        alf.CtbFiltSetIdxY += (byte)VvcAlfLumaPrevFilterIdx(lc);
                }
                else
                    alf.CtbFiltSetIdxY = (byte)VvcAlfLumaFixedFilterIdx(lc);
            }
            for (int cIdx = CB; cIdx <= CR; cIdx++)
            {
                byte alfEnabledFlag = (byte)(cIdx == CB ? sh.ShAlfCbEnabledFlag : sh.ShAlfCrEnabledFlag);
                if (alfEnabledFlag != 0)
                {
                    VvcAlf aps = fc.Ps.AlfList[sh.ShAlfApsIdChroma];
                    alf.CtbFlag[cIdx] = (byte)VvcAlfCtbFlag(lc, rx, ry, cIdx);
                    alf.AlfCtbFilterAltIdx[cIdx - 1] = 0;
                    if (alf.CtbFlag[cIdx] != 0 && aps.NumChromaFilters > 1)
                        alf.AlfCtbFilterAltIdx[cIdx - 1] = (byte)VvcAlfCtbFilterAltIdx(lc, cIdx, aps.NumChromaFilters);
                }
            }
        }
        if (fc.Ps.Sps.R.SpsCcalfEnabledFlag != 0)
        {
            Span<byte> ccEnabled = [sh.ShAlfCcCbEnabledFlag, sh.ShAlfCcCrEnabledFlag];
            Span<byte> ccApsId = [sh.ShAlfCcCbApsId, sh.ShAlfCcCrApsId];
            for (int i = 0; i < 2; i++)
            {
                if (ccEnabled[i] != 0)
                {
                    VvcAlf aps = fc.Ps.AlfList[ccApsId[i]];
                    alf.CtbCcIdc[i] = (byte)VvcAlfCtbCcIdc(lc, rx, ry, i, aps.NumCcFilters[i]);
                }
            }
        }
    }

    internal static void DeblockParams(VvcLocal lc, int rx, int ry)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSh sh = lc.Sc.Sh;
        fc.Tab.Deblock[ry * fc.Ps.Pps.CtbWidth + rx].CopyFrom(sh.Deblock);
    }

    internal static int HlsCodingTreeUnit(VvcLocal lc, int x0, int y0, int ctuIdx, int rx, int ry)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        VvcPps pps = fc.Ps.Pps;
        VvcSh sh = lc.Sc.Sh;
        H266RawSliceHeader rsh = sh.R;
        uint ctbSize = (uint)sps.CtbSizeY;
        int ret = 0;

        lc.Parse.ChromaQpOffset.H().Clear(3);

        HlsSao(lc, x0 >> sps.CtbLog2SizeY, y0 >> sps.CtbLog2SizeY);
        AlfParams(lc, x0 >> sps.CtbLog2SizeY, y0 >> sps.CtbLog2SizeY);
        DeblockParams(lc, x0 >> sps.CtbLog2SizeY, y0 >> sps.CtbLog2SizeY);

        if (rsh.ShSliceType == VVC_SLICE_TYPE_I && sps.R.SpsQtbttDualTreeIntraFlag != 0)
            ret = DualTreeImplicitQtSplit(lc, x0, y0, (int)ctbSize, 0);
        else
            ret = HlsCodingTree(lc, x0, y0, (int)ctbSize, (int)ctbSize, 1, 1, 0, 0, 0, 0, 0, SPLIT_NONE, SINGLE_TREE, MODE_TYPE_ALL);
        if (ret < 0)
            return ret;

        if (rx == pps.CtbToColBd[rx + 1] - 1)
        {
            if ((uint)ctuIdx == sh.NumCtusInCurrSlice - 1u)
            {
                int endOfSliceOneBit = VvcEndOfSliceFlagDecode(lc);
                if (endOfSliceOneBit == 0)
                    return ErrInvalidData;
            }
            else
            {
                if (ry == pps.CtbToRowBd[ry + 1] - 1)
                {
                    int endOfTileOneBit = VvcEndOfTileOneBit(lc);
                    if (endOfTileOneBit == 0)
                        return ErrInvalidData;
                }
                else
                {
                    if (fc.Ps.Sps.R.SpsEntropyCodingSyncEnabledFlag != 0)
                    {
                        int endOfSubsetOneBit = VvcEndOfSubsetOneBit(lc);
                        if (endOfSubsetOneBit == 0)
                            return ErrInvalidData;
                    }
                }
            }
        }

        return 0;
    }

    internal static int VvcCodingTreeUnit(VvcLocal lc, int ctuIdx, int rs, int rx, int ry)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        VvcPps pps = fc.Ps.Pps;
        int xCtb = rx << sps.CtbLog2SizeY;
        int yCtb = ry << sps.CtbLog2SizeY;
        int ctbSize = 1 << sps.CtbLog2SizeY << sps.CtbLog2SizeY;
        EntryPoint ep = lc.Ep;
        int ret = 0;

        if (rx == pps.CtbToColBd[rx])
        {
            ep.NumHmvp = 0;
            ep.NumHmvpIbc = 0;
            ep.IsFirstQg = (byte)(ry == pps.CtbToRowBd[ry] || ctuIdx == 0 ? 1 : 0);
        }

        lc.Coeffs = fc.Tab.Coeffs + rs * ctbSize * VVC_MAX_SAMPLE_ARRAYS;
        lc.Cu = null!;
        lc.Parse.Units = fc.Tab.Units[rs];

        ret = VvcCabacInit(lc, ctuIdx, rx, ry);
        if (ret < 0)
            return ret;
        VvcDecodeNeighbour(lc, xCtb, yCtb, rx, ry, rs);
        ret = HlsCodingTreeUnit(lc, xCtb, yCtb, ctuIdx, rx, ry);
        if (ret < 0)
            return ret;

        return 0;
    }

    internal static void VvcDecodeNeighbour(VvcLocal lc, int xCtb, int yCtb, int rx, int ry, int rs)
    {
        VvcFrameCtx fc = lc.Fc;
        int ctbSize = fc.Ps.Sps.CtbSizeY;

        lc.EndOfTilesX = fc.Ps.Pps.Width;
        lc.EndOfTilesY = fc.Ps.Pps.Height;
        if (fc.Ps.Pps.CtbToColBd[rx] != fc.Ps.Pps.CtbToColBd[rx + 1])
            lc.EndOfTilesX = Min(xCtb + ctbSize, lc.EndOfTilesX);
        if (fc.Ps.Pps.CtbToRowBd[ry] != fc.Ps.Pps.CtbToRowBd[ry + 1])
            lc.EndOfTilesY = Min(yCtb + ctbSize, lc.EndOfTilesY);

        lc.BoundaryFlags = 0;
        if (rx > 0 && fc.Ps.Pps.CtbToColBd[rx] != fc.Ps.Pps.CtbToColBd[rx - 1])
            lc.BoundaryFlags |= BOUNDARY_LEFT_TILE;
        if (rx > 0 && fc.Tab.SliceIdx[rs] != fc.Tab.SliceIdx[rs - 1])
            lc.BoundaryFlags |= BOUNDARY_LEFT_SLICE;
        if (ry > 0 && fc.Ps.Pps.CtbToRowBd[ry] != fc.Ps.Pps.CtbToRowBd[ry - 1])
            lc.BoundaryFlags |= BOUNDARY_UPPER_TILE;
        if (ry > 0 && fc.Tab.SliceIdx[rs] != fc.Tab.SliceIdx[rs - fc.Ps.Pps.CtbWidth])
            lc.BoundaryFlags |= BOUNDARY_UPPER_SLICE;
        if (fc.Ps.Sps.R.SpsSubpicCtuTopLeftX[lc.Sc.Sh.R.CurrSubpicIdx] == rx)
            lc.BoundaryFlags |= BOUNDARY_LEFT_SUBPIC;
        if (fc.Ps.Sps.R.SpsSubpicCtuTopLeftY[lc.Sc.Sh.R.CurrSubpicIdx] == ry)
            lc.BoundaryFlags |= BOUNDARY_UPPER_SUBPIC;
        lc.CtbLeftFlag = (byte)(rx > 0 && (lc.BoundaryFlags & BOUNDARY_LEFT_TILE) == 0 ? 1 : 0);
        lc.CtbUpFlag = (byte)(ry > 0 && (lc.BoundaryFlags & BOUNDARY_UPPER_TILE) == 0 && (lc.BoundaryFlags & BOUNDARY_UPPER_SLICE) == 0 ? 1 : 0);
        lc.CtbUpRightFlag = (byte)(lc.CtbUpFlag != 0 && fc.Ps.Pps.CtbToColBd[rx] == fc.Ps.Pps.CtbToColBd[rx + 1] && fc.Ps.Pps.CtbToRowBd[ry] == fc.Ps.Pps.CtbToRowBd[ry - 1] ? 1 : 0);
        lc.CtbUpLeftFlag = (byte)(lc.CtbLeftFlag != 0 && lc.CtbUpFlag != 0 ? 1 : 0);
    }

    internal static void VvcSetNeighbourAvailable(VvcLocal lc, int x0, int y0, int w, int h)
    {
        int log2CtbSize = lc.Fc.Ps.Sps.CtbLog2SizeY;
        int x0b = (int)ModUIntP2((uint)x0, (uint)log2CtbSize);
        int y0b = (int)ModUIntP2((uint)y0, (uint)log2CtbSize);

        lc.Na.CandUp = lc.CtbUpFlag != 0 || y0b != 0 ? 1 : 0;
        lc.Na.CandLeft = lc.CtbLeftFlag != 0 || x0b != 0 ? 1 : 0;
        lc.Na.CandUpLeft = x0b != 0 || y0b != 0 ? lc.Na.CandLeft != 0 && lc.Na.CandUp != 0 ? 1 : 0 : lc.CtbUpLeftFlag;
        lc.Na.CandUpRightSap = x0b + w == 1 << log2CtbSize ? lc.CtbUpRightFlag != 0 && y0b == 0 ? 1 : 0 : lc.Na.CandUp;
        lc.Na.CandUpRight = lc.Na.CandUpRightSap != 0 && x0 + w < lc.EndOfTilesX ? 1 : 0;
    }

    internal static int VvcGetQPy(VvcFrameCtx fc, int xc, int yc)
    {
        int minCbLog2SizeY = fc.Ps.Sps.MinCbLog2SizeY;
        int x = xc >> minCbLog2SizeY;
        int y = yc >> minCbLog2SizeY;
        return (sbyte)fc.Tab.Qp[0][x + y * fc.Ps.Pps.MinCbWidth];
    }

    internal static void VvcEpInitStatCoeff(EntryPoint ep, int bitDepth, int persistentRiceAdaptationEnabledFlag)
    {
        for (ulong i = 0UL; i < 12UL / 4UL; ++i)
            ep.StatCoeff[(int)i] = persistentRiceAdaptationEnabledFlag != 0 ? 2 * (31 - BitOperations.LeadingZeroCount((uint)(uint)(bitDepth - 10 | 1))) : 0;
    }

    internal static void VvcChannelRange(Ptr<int> start, Ptr<int> end, int treeType, byte chromaFormatIdc)
    {
        bool hasChroma = chromaFormatIdc != 0 && treeType != DUAL_TREE_LUMA;
        bool hasLuma = treeType != DUAL_TREE_CHROMA;

        start[0] = hasLuma ? 0 : CB;
        end[0] = hasChroma ? VVC_MAX_SAMPLE_ARRAYS : CB;
    }
}
