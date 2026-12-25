// Port of libavcodec/vvc/mvs.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using FFmpeg.Codec.CPort;
using FFmpeg.Util;
using static FFmpeg.Codec.CPort.Lib;
using static FFmpeg.Codec.CPort.MpvConst;

namespace FFmpeg.Codec.Vvc;

internal static partial class Vvc
{
    /// <summary>check if the two luma locations belong to the same motion estimation region</summary>
    internal static int IsSameMer(VvcFrameCtx fc, int xN, int yN, int xP, int yP)
    {
        byte plevel = fc.Ps.Sps.Log2ParallelMergeLevel;

        return xN >> plevel == xP >> plevel && yN >> plevel == yP >> plevel ? 1 : 0;
    }

    /// <summary>return true if we have same mvs and ref_idxs</summary>
    internal static int CompareMvRefIdx(HPtr<MvField> n, HPtr<MvField> o)
    {
        if (o.IsNull || n.V.PredFlag != o.V.PredFlag)
            return 0;
        for (int i = 0; i < 2; i++)
        {
            int mask = i + 1;
            if (((uint)n.V.PredFlag & (uint)mask) != 0)
            {
                bool sameRefIdx = n.V.RefIdx[i] == o.V.RefIdx[i];
                bool sameMv = SameMv(n.V.Mv[i], o.V.Mv[i]);
                if (!sameRefIdx || !sameMv)
                    return 0;
            }
        }
        return 1;
    }

    /// <summary>8.5.2.15 Temporal motion buffer compression process for collocated motion vectors</summary>
    internal static void MvCompression(Ptr<Mv> motion)
    {
        Span<int> mv = [motion.V.X, motion.V.Y];
        for (int i = 0; i < 2; i++)
        {
            int s = mv[i] >> 17;
            int f = 31 - BitOperations.LeadingZeroCount((uint)(uint)(mv[i] ^ s | 31 | 1)) - 4;
            int mask = -1 * (1 << f) >> 1;
            int round = 1 << f >> 2;
            mv[i] = mv[i] + round & mask;
        }
        motion.V.X = mv[0];
        motion.V.Y = mv[1];
    }

    internal static void VvcMvScale(Ptr<Mv> dst, Ptr<Mv> src, int td, int tb)
    {
        int tx = 0, scaleFactor = 0;

        td = ClipInt8(td);
        tb = ClipInt8(tb);
        tx = (16384 + (Abs(td) >> 1)) / td;
        scaleFactor = ClipIntP2(tb * tx + 32 >> 6, 12);
        dst.V.X = ClipIntP2(scaleFactor * src.V.X + 127 + (scaleFactor * src.V.X < 0 ? 1 : 0) >> 8, 17);
        dst.V.Y = ClipIntP2(scaleFactor * src.V.Y + 127 + (scaleFactor * src.V.Y < 0 ? 1 : 0) >> 8, 17);
    }

    /// <summary>part of 8.5.2.12 Derivation process for collocated motion vectors</summary>
    internal static int CheckMvset(Ptr<Mv> mvLXCol, Ptr<Mv> mvCol, int colPic, int poc, RefPicList[] refPicList, int x, int refIdxLx, RefPicList[] refPicListCol, int listCol, int refidxCol)
    {
        int curLt = refPicList[x].Refs[refIdxLx].IsLt;
        int colLt = refPicListCol[listCol].Refs[refidxCol].IsLt;
        int colPocDiff = 0, curPocDiff = 0;

        if (curLt != colLt)
        {
            mvLXCol.V.X = 0;
            mvLXCol.V.Y = 0;
            return 0;
        }

        colPocDiff = colPic - refPicListCol[listCol].Refs[refidxCol].Poc;
        curPocDiff = poc - refPicList[x].Refs[refIdxLx].Poc;

        MvCompression(mvCol);
        if (curLt != 0 || colPocDiff == curPocDiff)
        {
            mvLXCol.V.X = ClipIntP2(mvCol.V.X, 17);
            mvLXCol.V.Y = ClipIntP2(mvCol.V.Y, 17);
        }
        else
            VvcMvScale(mvLXCol, mvCol, colPocDiff, curPocDiff);
        return 1;
    }

    /// <summary>derive NoBackwardPredFlag</summary>
    internal static int VvcNoBackwardPredFlag(VvcLocal lc)
    {
        int checkDiffpicount = 0;
        int i = 0, j = 0;
        RefPicList[] rpl = lc.Sc.Rpl;

        for (j = 0; j < 2; j++)
        {
            for (i = 0; i < lc.Sc.Sh.R.NumRefIdxActive[j]; i++)
            {
                if (rpl[j].Refs[i].Poc > lc.Fc.Ps.Ph.Poc)
                {
                    checkDiffpicount++;
                    break;
                }
            }
        }
        return checkDiffpicount == 0 ? 1 : 0;
    }

    /// <summary>8.5.2.12 Derivation process for collocated motion vectors</summary>
    internal static int DeriveTemporalColocatedMvs(VvcLocal lc, MvField tempCol, int refIdxLx, Ptr<Mv> mvLXCol, int x, int colPic, RefPicList[] refPicListCol, int sbFlag)
    {
        VvcFrameCtx fc = lc.Fc;
        SliceContext sc = lc.Sc;
        RefPicList[] refPicList = sc.Rpl;

        if (tempCol.PredFlag == PF_INTRA || tempCol.PredFlag == PF_IBC || tempCol.PredFlag == PF_PLT)
            return 0;

        if (sbFlag != 0)
        {
            if (x == 0)
            {
                if ((tempCol.PredFlag & PF_L0) != 0)
                    return CheckMvset(mvLXCol, ((Span<Mv>)tempCol.Mv).P(), colPic, fc.Ps.Ph.Poc, refPicList, x, refIdxLx, refPicListCol, 0, tempCol.RefIdx[0]);
                else if (VvcNoBackwardPredFlag(lc) != 0 && (tempCol.PredFlag & PF_L1) != 0)
                    return CheckMvset(mvLXCol, ((Span<Mv>)tempCol.Mv).P(1), colPic, fc.Ps.Ph.Poc, refPicList, x, refIdxLx, refPicListCol, L1, tempCol.RefIdx[1]);
            }
            else
            {
                if ((tempCol.PredFlag & PF_L1) != 0)
                    return CheckMvset(mvLXCol, ((Span<Mv>)tempCol.Mv).P(1), colPic, fc.Ps.Ph.Poc, refPicList, x, refIdxLx, refPicListCol, L1, tempCol.RefIdx[1]);
                else if (VvcNoBackwardPredFlag(lc) != 0 && (tempCol.PredFlag & PF_L0) != 0)
                    return CheckMvset(mvLXCol, ((Span<Mv>)tempCol.Mv).P(), colPic, fc.Ps.Ph.Poc, refPicList, x, refIdxLx, refPicListCol, 0, tempCol.RefIdx[0]);
            }
        }
        else
        {
            if ((tempCol.PredFlag & PF_L0) == 0)
                return CheckMvset(mvLXCol, ((Span<Mv>)tempCol.Mv).P(1), colPic, fc.Ps.Ph.Poc, refPicList, x, refIdxLx, refPicListCol, L1, tempCol.RefIdx[1]);
            else if (tempCol.PredFlag == PF_L0)
                return CheckMvset(mvLXCol, ((Span<Mv>)tempCol.Mv).P(), colPic, fc.Ps.Ph.Poc, refPicList, x, refIdxLx, refPicListCol, 0, tempCol.RefIdx[0]);
            else if (tempCol.PredFlag == PF_BI)
            {
                if (VvcNoBackwardPredFlag(lc) != 0)
                {
                    if (x == 0)
                        return CheckMvset(mvLXCol, ((Span<Mv>)tempCol.Mv).P(), colPic, fc.Ps.Ph.Poc, refPicList, x, refIdxLx, refPicListCol, 0, tempCol.RefIdx[0]);
                    else
                        return CheckMvset(mvLXCol, ((Span<Mv>)tempCol.Mv).P(1), colPic, fc.Ps.Ph.Poc, refPicList, x, refIdxLx, refPicListCol, L1, tempCol.RefIdx[1]);
                }
                else
                {
                    if (lc.Sc.Sh.R.ShCollocatedFromL0Flag == 0)
                        return CheckMvset(mvLXCol, ((Span<Mv>)tempCol.Mv).P(), colPic, fc.Ps.Ph.Poc, refPicList, x, refIdxLx, refPicListCol, 0, tempCol.RefIdx[0]);
                    else
                        return CheckMvset(mvLXCol, ((Span<Mv>)tempCol.Mv).P(1), colPic, fc.Ps.Ph.Poc, refPicList, x, refIdxLx, refPicListCol, L1, tempCol.RefIdx[1]);
                }
            }
        }
        return 0;
    }

    /// <summary>8.5.2.11 Derivation process for temporal luma motion vector prediction</summary>
    internal static int TemporalLumaMotionVector(VvcLocal lc, int refIdxLx, Ptr<Mv> mvLXCol, int x, int checkCenter, int sbFlag)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        VvcPps pps = fc.Ps.Pps;
        CodingUnit cu = lc.Cu;
        int subpicIdx = lc.Sc.Sh.R.CurrSubpicIdx;
        int x2 = 0, y = 0, xEnd = 0, yEnd = 0, colPic = 0, availableFlagLXCol = 0;
        int colStride = CeilRShift(fc.Ps.Pps.Width, COL_MVF_LOG2);
        VvcFrame @ref = fc.Ref.CollocatedRef;
        HPtr<MvField> tabMvf = default;
        MvField tempCol = default;

        if (@ref == null)
        {
            mvLXCol[0] = default;
            return 0;
        }

        if (fc.Ps.Ph.R.PhTemporalMvpEnabledFlag == 0 || cu.CbWidth * cu.CbHeight <= 32)
            return 0;

        tabMvf = @ref.TabDmvrMvf;
        colPic = @ref.Poc;

        // bottom right collocated motion vector
        x2 = cu.X0 + cu.CbWidth;
        y = cu.Y0 + cu.CbHeight;

        xEnd = pps.SubpicX[subpicIdx] + pps.SubpicWidth[subpicIdx];
        yEnd = pps.SubpicY[subpicIdx] + pps.SubpicHeight[subpicIdx];

        if (!tabMvf.IsNull && cu.Y0 >> sps.CtbLog2SizeY == y >> sps.CtbLog2SizeY && x2 < xEnd && y < yEnd)
        {
            x2 &= ~7;
            y &= ~7;
            tempCol = tabMvf[(y >> COL_MVF_LOG2) * colStride + (x2 >> COL_MVF_LOG2)];
            availableFlagLXCol = DeriveTemporalColocatedMvs(lc, tempCol, refIdxLx, mvLXCol, x, colPic, VvcGetRefList(fc, @ref, x2, y), sbFlag);
        }
        if (checkCenter != 0)
        {
            // derive center collocated motion vector
            if (!tabMvf.IsNull && availableFlagLXCol == 0)
            {
                x2 = cu.X0 + (cu.CbWidth >> 1);
                y = cu.Y0 + (cu.CbHeight >> 1);
                x2 &= ~7;
                y &= ~7;
                tempCol = tabMvf[(y >> COL_MVF_LOG2) * colStride + (x2 >> COL_MVF_LOG2)];
                availableFlagLXCol = DeriveTemporalColocatedMvs(lc, tempCol, refIdxLx, mvLXCol, x, colPic, VvcGetRefList(fc, @ref, x2, y), sbFlag);
            }
        }
        return availableFlagLXCol;
    }

    internal static void VvcSetMvf(VvcLocal lc, int x0, int y0, int w, int h, ref readonly MvField mvf)
    {
        var fc = lc.Fc;
        int stride = fc.Ps.Pps.MinPuWidth, n = (w + 3) >> MIN_PU_LOG2;
        var v = mvf;
        var row = fc.Tab.Mvf + ((y0 >> MIN_PU_LOG2) * stride + (x0 >> MIN_PU_LOG2));
        for (int y = 0; y < h; y += 1 << MIN_PU_LOG2, row += stride)
        {
            var to = row.Span(n);
            for (int i = 0; i < to.Length; i++) to[i] = v;
        }
    }

    internal static void VvcSetIntraMvf(VvcLocal lc, bool dmvr, int pf, bool ciipFlag)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        HPtr<MvField> tabMvf = fc.Tab.Mvf;

        if (dmvr)
        {
            int stride = CeilRShift(fc.Ps.Pps.Width, COL_MVF_LOG2);
            int x1 = CeilRShift(cu.X0 + cu.CbWidth, COL_MVF_LOG2);
            int y1 = CeilRShift(cu.Y0 + cu.CbHeight, COL_MVF_LOG2);

            for (int y = CeilRShift(cu.Y0, COL_MVF_LOG2); y < y1; y++)
            {
                for (int x = CeilRShift(cu.X0, COL_MVF_LOG2); x < x1; x++)
                {
                    HPtr<MvField> mv = fc.Ref.TabDmvrMvf + (y * stride + x);
                    mv.V.PredFlag = (byte)pf;
                    mv.V.CiipFlag = (byte)(ciipFlag ? 1 : 0);
                }
            }
            return;
        }

        int minPuWidth = fc.Ps.Pps.MinPuWidth;
        int minPuSize = 1 << MIN_PU_LOG2;
        for (int dy = 0; dy < cu.CbHeight; dy += minPuSize)
        {
            for (int dx = 0; dx < cu.CbWidth; dx += minPuSize)
            {
                int x = cu.X0 + dx;
                int y = cu.Y0 + dy;
                HPtr<MvField> mv = tabMvf + ((y >> MIN_PU_LOG2) * minPuWidth + (x >> MIN_PU_LOG2));

                mv.V.PredFlag = (byte)pf;
                mv.V.CiipFlag = (byte)(ciipFlag ? 1 : 0);
            }
        }
    }

    /// <summary>cbProfFlagLX from 8.5.5.9 Derivation process for motion vector arrays from affine control point motion vectors</summary>
    internal static int DeriveCbProfFlagLx(VvcLocal lc, PredictionUnit pu, int lx, int isFallback)
    {
        MotionInfo mi = pu.Mi;
        HPtr<Mv> cpMv = mi.Mv.H(lx * 3);
        if (lc.Fc.Ps.Ph.R.PhProfDisabledFlag != 0 || isFallback != 0)
            return 0;
        if (mi.MotionModelIdc == MOTION_4_PARAMS_AFFINE)
        {
            if (SameMv(cpMv[0], cpMv[1]))
                return 0;
        }
        if (mi.MotionModelIdc == MOTION_6_PARAMS_AFFINE)
        {
            if (SameMv(cpMv[0], cpMv[1]) && SameMv(cpMv[0], cpMv[2]))
                return 0;
        }
        if (lc.Sc.Rpl[lx].Refs[mi.RefIdx[lx]].IsScaled != 0)
            return 0;
        return 1;
    }

    internal static int IsFallbackMode(Ptr<SubblockParams> sp, int predFlag)
    {
        int a = 4 * (2048 + sp.V.DHorX);
        int b = 4 * sp.V.DHorY;
        int c = 4 * (2048 + sp.V.DVerY);
        int d = 4 * sp.V.DVerX;
        if (predFlag == PF_BI)
        {
            int maxW4 = Max(0, Max(a, Max(b, a + b)));
            int minW4 = Min(0, Min(a, Min(b, a + b)));
            int maxH4 = Max(0, Max(c, Max(d, c + d)));
            int minH4 = Min(0, Min(c, Min(d, c + d)));
            int bxWx4 = (maxW4 - minW4 >> 11) + 9;
            int bxHx4 = (maxH4 - minH4 >> 11) + 9;
            return bxWx4 * bxHx4 > 225 ? 1 : 0;
        }
        else
        {
            int bxWxh = (Abs(a) >> 11) + 9;
            int bxHxh = (Abs(d) >> 11) + 9;
            int bxWxv = (Abs(b) >> 11) + 9;
            int bxHxv = (Abs(c) >> 11) + 9;
            if (bxWxh * bxHxh <= 165 && bxWxv * bxHxv <= 165)
                return 0;
        }
        return 1;
    }

    internal static void InitSubblockParams(Ptr<SubblockParams> sp, MotionInfo mi, int cbWidth, int cbHeight, int lx)
    {
        int log2Cbw = 31 - BitOperations.LeadingZeroCount((uint)(uint)(cbWidth | 1));
        int log2Cbh = 31 - BitOperations.LeadingZeroCount((uint)(uint)(cbHeight | 1));
        HPtr<Mv> cpMv = mi.Mv.H(lx * 3);
        int numCpMv = (int)((uint)mi.MotionModelIdc + 1u);
        sp.V.DHorX = (cpMv[1].X - cpMv[0].X) * (1 << MAX_CU_DEPTH - log2Cbw);
        sp.V.DVerX = (cpMv[1].Y - cpMv[0].Y) * (1 << MAX_CU_DEPTH - log2Cbw);
        if (numCpMv == 3)
        {
            sp.V.DHorY = (cpMv[2].X - cpMv[0].X) * (1 << MAX_CU_DEPTH - log2Cbh);
            sp.V.DVerY = (cpMv[2].Y - cpMv[0].Y) * (1 << MAX_CU_DEPTH - log2Cbh);
        }
        else
        {
            sp.V.DHorY = -sp.V.DVerX;
            sp.V.DVerY = sp.V.DHorX;
        }
        sp.V.MvScaleHor = cpMv[0].X * (1 << MAX_CU_DEPTH);
        sp.V.MvScaleVer = cpMv[0].Y * (1 << MAX_CU_DEPTH);
        sp.V.CbWidth = cbWidth;
        sp.V.CbHeight = cbHeight;
        sp.V.IsFallback = IsFallbackMode(sp, mi.PredFlag);
    }

    internal static void DeriveSubblockDiffMvs(VvcLocal lc, PredictionUnit pu, Ptr<SubblockParams> sp, int lx)
    {
        Stack1<Mv> laDiffBuf = default;
        Span<Mv> laDiff = laDiffBuf;
        pu.CbProfFlag[lx] = DeriveCbProfFlagLx(lc, pu, lx, sp.V.IsFallback);
        if (pu.CbProfFlag[lx] != 0)
        {
            int dmvLimit = 1 << 5;
            int posOffsetX = 6 * (sp.V.DHorX + sp.V.DHorY);
            int posOffsetY = 6 * (sp.V.DVerX + sp.V.DVerY);
            for (int x = 0; x < AFFINE_MIN_BLOCK_SIZE; x++)
            {
                for (int y = 0; y < AFFINE_MIN_BLOCK_SIZE; y++)
                {
                    Ptr<Mv> diff = laDiff.P();
                    diff.V.X = x * (sp.V.DHorX * (1 << 2)) + y * (sp.V.DHorY * (1 << 2)) - posOffsetX;
                    diff.V.Y = x * (sp.V.DVerX * (1 << 2)) + y * (sp.V.DVerY * (1 << 2)) - posOffsetY;
                    VvcRoundMv(diff, 0, 8);
                    pu.DiffMvX[lx * 16 + AFFINE_MIN_BLOCK_SIZE * y + x] = (short)Clip(diff.V.X, -dmvLimit + 1, dmvLimit - 1);
                    pu.DiffMvY[lx * 16 + AFFINE_MIN_BLOCK_SIZE * y + x] = (short)Clip(diff.V.Y, -dmvLimit + 1, dmvLimit - 1);
                }
            }
        }
    }

    internal static void StoreCpMv(VvcLocal lc, MotionInfo mi, int lx)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        int log2MinCbSize = fc.Ps.Sps.MinCbLog2SizeY;
        int minCbSize = fc.Ps.Sps.MinCbSizeY;
        int minCbWidth = fc.Ps.Pps.MinCbWidth;
        int numCpMv = (int)((uint)mi.MotionModelIdc + 1u);

        for (int dy = 0; dy < cu.CbHeight; dy += minCbSize)
        {
            for (int dx = 0; dx < cu.CbWidth; dx += minCbSize)
            {
                int xCb = cu.X0 + dx >> log2MinCbSize;
                int yCb = cu.Y0 + dy >> log2MinCbSize;
                int offset = (yCb * minCbWidth + xCb) * MAX_CONTROL_POINTS;

                (fc.Tab.CpMv[lx] + offset).CopyFrom(mi.Mv.H(lx * 3), numCpMv);
            }
        }
    }

    /// <summary>8.5.5.9 Derivation process for motion vector arrays from affine control point motion vectors</summary>
    internal static void VvcStoreSbMvs(VvcLocal lc, PredictionUnit pu)
    {
        CodingUnit cu = lc.Cu;
        MotionInfo mi = pu.Mi;
        int sbw = cu.CbWidth / mi.NumSbX;
        int sbh = cu.CbHeight / mi.NumSbY;
        Span<SubblockParams> @params = stackalloc SubblockParams[2];
        MvField mvf = default;

        mvf.PredFlag = (byte)mi.PredFlag;
        mvf.BcwIdx = mi.BcwIdx;
        mvf.HpelIfIdx = mi.HpelIfIdx;
        for (int i = 0; i < 2; i++)
        {
            int mask = i + 1;
            if (((uint)mi.PredFlag & (uint)mask) != 0)
            {
                StoreCpMv(lc, mi, i);
                InitSubblockParams(@params.P(i), mi, cu.CbWidth, cu.CbHeight, i);
                DeriveSubblockDiffMvs(lc, pu, @params.P(i), i);
                mvf.RefIdx[i] = mi.RefIdx[i];
            }
        }

        for (int sby = 0; sby < mi.NumSbY; sby++)
        {
            for (int sbx = 0; sbx < mi.NumSbX; sbx++)
            {
                int x0 = cu.X0 + sbx * sbw;
                int y0 = cu.Y0 + sby * sbh;
                for (int i = 0; i < 2; i++)
                {
                    int mask = i + 1;
                    if (((uint)mi.PredFlag & (uint)mask) != 0)
                    {
                        ref SubblockParams sp = ref @params[i];
                        int xPosCb = sp.IsFallback != 0 ? cu.CbWidth >> 1 : 2 + (sbx << MIN_CU_LOG2);
                        int yPosCb = sp.IsFallback != 0 ? cu.CbHeight >> 1 : 2 + (sby << MIN_CU_LOG2);
                        ref Mv mv = ref mvf.Mv[i];

                        mv.X = sp.MvScaleHor + sp.DHorX * xPosCb + sp.DHorY * yPosCb;
                        mv.Y = sp.MvScaleVer + sp.DVerX * xPosCb + sp.DVerY * yPosCb;
                        VvcRoundMv(ref mv, 0, MAX_CU_DEPTH);
                        VvcClipMv(ref mv);
                    }
                }
                VvcSetMvf(lc, x0, y0, sbw, sbh, ref mvf);
            }
        }
    }

    internal static void VvcStoreGpmMvf(VvcLocal lc, PredictionUnit pu)
    {
        CodingUnit cu = lc.Cu;
        int angleIdx = VvcGpmAngleIdx[pu.GpmPartitionIdx];
        int distanceIdx = VvcGpmDistanceIdx[pu.GpmPartitionIdx];
        int displacementX = VvcGpmDistanceLut[angleIdx];
        int displacementY = VvcGpmDistanceLut[(angleIdx + 8) % 32];
        int isFlip = angleIdx >= 13 && angleIdx <= 27 ? 1 : 0;
        int shiftHor = angleIdx % 16 == 8 || (angleIdx % 16 != 0 && cu.CbHeight >= cu.CbWidth) ? 0 : 1;
        int sign = angleIdx < 16 ? 1 : -1;
        int blockSize = 4;
        int offsetX = -cu.CbWidth >> 1;
        int offsetY = -cu.CbHeight >> 1;

        if (shiftHor == 0)
            offsetY += sign * (distanceIdx * cu.CbHeight >> 3);
        else
            offsetX += sign * (distanceIdx * cu.CbWidth >> 3);

        for (int y = 0; y < cu.CbHeight; y += blockSize)
        {
            for (int x = 0; x < cu.CbWidth; x += blockSize)
            {
                int motionIdx = ((x + offsetX) * (1 << 1) + 5) * displacementX + ((y + offsetY) * (1 << 1) + 5) * displacementY;
                int sType = Abs(motionIdx) < 32 ? 2 : motionIdx <= 0 ? 1 - isFlip : isFlip;
                int predFlag = pu.GpmMv[0].PredFlag | pu.GpmMv[1].PredFlag;
                int x0 = cu.X0 + x;
                int y0 = cu.Y0 + y;

                if (sType == 0)
                    VvcSetMvf(lc, x0, y0, blockSize, blockSize, ref pu.GpmMv[0]);
                else if (sType == 1 || (sType == 2 && predFlag != PF_BI))
                    VvcSetMvf(lc, x0, y0, blockSize, blockSize, ref pu.GpmMv[1]);
                else
                {
                    MvField mvf = pu.GpmMv[0];
                    HPtr<MvField> mv1 = pu.GpmMv.H(1);
                    int lx = mv1.V.PredFlag - PF_L0;
                    mvf.PredFlag = PF_BI;
                    mvf.RefIdx[lx] = mv1.V.RefIdx[lx];
                    mvf.Mv[lx] = mv1.V.Mv[lx];
                    VvcSetMvf(lc, x0, y0, blockSize, blockSize, ref mvf);
                }
            }
        }
    }

    internal static void VvcStoreMvf(VvcLocal lc, Ptr<MvField> mvf)
    {
        CodingUnit cu = lc.Cu;
        VvcSetMvf(lc, cu.X0, cu.Y0, cu.CbWidth, cu.CbHeight, ref mvf.V);
    }

    internal static void VvcStoreMv(VvcLocal lc, MotionInfo mi)
    {
        CodingUnit cu = lc.Cu;
        MvField mvf = default;

        mvf.HpelIfIdx = mi.HpelIfIdx;
        mvf.BcwIdx = mi.BcwIdx;
        mvf.PredFlag = (byte)mi.PredFlag;

        for (int i = 0; i < 2; i++)
        {
            int mask = i + 1;
            if (((uint)mvf.PredFlag & (uint)mask) != 0)
            {
                mvf.Mv[i] = mi.Mv[i * 3];
                mvf.RefIdx[i] = mi.RefIdx[i];
            }
        }
        VvcSetMvf(lc, cu.X0, cu.Y0, cu.CbWidth, cu.CbHeight, ref mvf);
    }

    internal static int IsAvailable(VvcFrameCtx fc, int x0, int y0)
    {
        VvcSps sps = fc.Ps.Sps;
        int x = x0 >> sps.MinCbLog2SizeY;
        int y = y0 >> sps.MinCbLog2SizeY;
        int minCbWidth = fc.Ps.Pps.MinCbWidth;

        return fc.Tab.CbWidth[0][y * minCbWidth + x] != 0 ? 1 : 0;
    }

    internal static int IsA0Available(VvcLocal lc, CodingUnit cu)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        int x0b = (int)ModUIntP2((uint)cu.X0, (uint)sps.CtbLog2SizeY);
        int candBottomLeft = 0;

        if (x0b == 0 && lc.CtbLeftFlag == 0)
            candBottomLeft = 0;
        else
        {
            int maxY = Min(fc.Ps.Pps.Height, (cu.Y0 >> sps.CtbLog2SizeY) + 1 << sps.CtbLog2SizeY);
            if (cu.Y0 + cu.CbHeight >= maxY)
                candBottomLeft = 0;
            else
                candBottomLeft = IsAvailable(fc, cu.X0 - 1, cu.Y0 + cu.CbHeight);
        }
        return candBottomLeft;
    }

    internal static void InitNeighbourContext(NeighbourContext ctx, VvcLocal lc)
    {
        CodingUnit cu = lc.Cu;
        NeighbourAvailable na = lc.Na;
        int x0 = cu.X0;
        int y0 = cu.Y0;
        int cbWidth = cu.CbWidth;
        int cbHeight = cu.CbHeight;
        int a0Available = IsA0Available(lc, cu);

        Span<Neighbour> neighbours = [new Neighbour { X = x0 - 1, Y = y0 + cbHeight, Checked = a0Available == 0 ? 1 : 0 }, new Neighbour { X = x0 - 1, Y = y0 + cbHeight - 1, Checked = na.CandLeft == 0 ? 1 : 0 }, new Neighbour { X = x0 - 1, Y = y0, Checked = na.CandLeft == 0 ? 1 : 0 }, new Neighbour { X = x0 + cbWidth, Y = y0 - 1, Checked = na.CandUpRight == 0 ? 1 : 0 }, new Neighbour { X = x0 + cbWidth - 1, Y = y0 - 1, Checked = na.CandUp == 0 ? 1 : 0 }, new Neighbour { X = x0 - 1, Y = y0 - 1, Checked = na.CandUpLeft == 0 ? 1 : 0 }, new Neighbour { X = x0, Y = y0 - 1, Checked = na.CandUp == 0 ? 1 : 0 }];

        ctx.Neighbours.H().CopyFrom(neighbours.P(), 7);
        ctx.Lc = lc;
    }

    internal static int PredFlagToMode(int pred)
    {
        return PredFlagToModeLut[pred];
    }

    internal static int CheckAvailable(HPtr<Neighbour> n, VvcLocal lc, int checkMer)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        CodingUnit cu = lc.Cu;
        HPtr<MvField> tabMvf = fc.Tab.Mvf;
        int minPuWidth = fc.Ps.Pps.MinPuWidth;

        if (n.V.Checked == 0)
        {
            n.V.Checked = 1;
            n.V.Available = sps.R.SpsEntropyCodingSyncEnabledFlag == 0 || n.V.X >> sps.CtbLog2SizeY <= cu.X0 >> sps.CtbLog2SizeY ? 1 : 0;
            n.V.Available = n.V.Available != 0 && IsAvailable(fc, n.V.X, n.V.Y) != 0 && cu.PredMode == PredFlagToMode(tabMvf[(n.V.Y >> MIN_PU_LOG2) * minPuWidth + (n.V.X >> MIN_PU_LOG2)].PredFlag) ? 1 : 0;
            if (checkMer != 0)
                n.V.Available = n.V.Available != 0 && IsSameMer(fc, n.V.X, n.V.Y, cu.X0, cu.Y0) == 0 ? 1 : 0;
        }
        return n.V.Available;
    }

    internal static HPtr<MvField> MvMergeCandidate(VvcLocal lc, int xCand, int yCand)
    {
        VvcFrameCtx fc = lc.Fc;
        int minPuWidth = fc.Ps.Pps.MinPuWidth;
        HPtr<MvField> tabMvf = fc.Tab.Mvf;
        HPtr<MvField> mvf = tabMvf + ((yCand >> MIN_PU_LOG2) * minPuWidth + (xCand >> MIN_PU_LOG2));

        return mvf;
    }

    internal static HPtr<MvField> MvMergeFromNb(NeighbourContext ctx, int nb)
    {
        VvcLocal lc = ctx.Lc;
        HPtr<Neighbour> n = ctx.Neighbours.H(nb);

        if (CheckAvailable(n, lc, 1) != 0)
            return MvMergeCandidate(lc, n.V.X, n.V.Y);
        return default;
    }

    /// <summary>8.5.2.3 Derivation process for spatial merging candidates</summary>
    internal static int MvMergeSpatialCandidates(VvcLocal lc, int mergeIdx, Ptr<HPtr<MvField>> nbList, Ptr<MvField> candList, Ptr<int> nbMergeCand)
    {
        HPtr<MvField> cand = default;
        int numCands = 0;
        NeighbourContext nctx = lc.Nctx;

        InitNeighbourContext(nctx, lc);
        for (int i = 0; (ulong)i < 32UL / 8UL; i++)
        {
            int nb = MvMergeSpatialCandidatesNbs[i * 2];
            int old = MvMergeSpatialCandidatesNbs[i * 2 + 1];
            cand = (nbList[nb] = MvMergeFromNb(nctx, nb));
            if (!cand.IsNull && CompareMvRefIdx(cand, nbList[old]) == 0)
            {
                candList[numCands] = cand[0];
                if (mergeIdx == numCands)
                    return 1;
                numCands++;
            }
        }
        if (numCands != 4)
        {
            cand = MvMergeFromNb(nctx, B2);
            if (!cand.IsNull && CompareMvRefIdx(cand, nbList[1]) == 0 && CompareMvRefIdx(cand, nbList[4]) == 0)
            {
                candList[numCands] = cand[0];
                if (mergeIdx == numCands)
                    return 1;
                numCands++;
            }
        }
        nbMergeCand[0] = numCands;
        return 0;
    }

    internal static int MvMergeTemporalCandidate(VvcLocal lc, Ptr<MvField> cand)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;

        cand[0] = default;
        if (fc.Ps.Ph.R.PhTemporalMvpEnabledFlag != 0 && cu.CbWidth * cu.CbHeight > 32)
        {
            int availableL0 = TemporalLumaMotionVector(lc, 0, ((Span<Mv>)cand.V.Mv).P(), 0, 1, 0);
            int availableL1 = lc.Sc.Sh.R.ShSliceType == VVC_SLICE_TYPE_B ? TemporalLumaMotionVector(lc, 0, ((Span<Mv>)cand.V.Mv).P(1), 1, 1, 0) : 0;
            cand.V.PredFlag = (byte)(availableL0 + (availableL1 << 1));
        }
        return cand.V.PredFlag;
    }

    /// <summary>8.5.2.6 Derivation process for history-based merging candidates</summary>
    internal static int MvMergeHistoryCandidates(VvcLocal lc, int mergeIdx, Ptr<HPtr<MvField>> nbList, Ptr<MvField> candList, Ptr<int> numCands)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        EntryPoint ep = lc.Ep;
        for (int i = 1; i <= ep.NumHmvp && numCands[0] < sps.MaxNumMergeCand - 1; i++)
        {
            HPtr<MvField> h = ep.Hmvp.H(ep.NumHmvp - i);
            bool sameMotion = i <= 2 && (CompareMvRefIdx(h, nbList[1]) != 0 || CompareMvRefIdx(h, nbList[4]) != 0);
            if (!sameMotion)
            {
                candList[numCands[0]] = h[0];
                if (mergeIdx == numCands[0])
                    return 1;
                numCands[0]++;
            }
        }
        return 0;
    }

    /// <summary>8.5.2.4 Derivation process for pairwise average merging candidate</summary>
    internal static int MvMergePairwiseCandidate(Ptr<MvField> candList, int numCands, int isB)
    {
        if (numCands > 1)
        {
            int numRefRists = isB != 0 ? 2 : 1;
            Ptr<MvField> p0 = candList;
            Ptr<MvField> p1 = candList + 1;
            Ptr<MvField> cand = candList + numCands;

            cand.V.PredFlag = 0;
            for (int i = 0; i < numRefRists; i++)
            {
                int mask = i + 1;
                if (((uint)p0.V.PredFlag & (uint)mask) != 0)
                {
                    cand.V.PredFlag |= (byte)(uint)mask;
                    cand.V.RefIdx[i] = p0.V.RefIdx[i];
                    if (((uint)p1.V.PredFlag & (uint)mask) != 0)
                    {
                        Ptr<Mv> mv = ((Span<Mv>)cand.V.Mv).P(i);
                        mv.V.X = p0.V.Mv[i].X + p1.V.Mv[i].X;
                        mv.V.Y = p0.V.Mv[i].Y + p1.V.Mv[i].Y;
                        VvcRoundMv(mv, 0, 1);
                    }
                    else
                        cand.V.Mv[i] = p0.V.Mv[i];
                }
                else if (((uint)p1.V.PredFlag & (uint)mask) != 0)
                {
                    cand.V.PredFlag |= (byte)(uint)mask;
                    cand.V.Mv[i] = p1.V.Mv[i];
                    cand.V.RefIdx[i] = p1.V.RefIdx[i];
                }
            }
            if (cand.V.PredFlag != 0)
            {
                cand.V.HpelIfIdx = (byte)(p0.V.HpelIfIdx == p1.V.HpelIfIdx ? p0.V.HpelIfIdx : 0);
                cand.V.BcwIdx = 0;
                cand.V.CiipFlag = 0;
                return 1;
            }
        }
        return 0;
    }

    /// <summary>8.5.2.5 Derivation process for zero motion vector merging candidates</summary>
    internal static void MvMergeZeroMotionCandidate(VvcLocal lc, int mergeIdx, Ptr<MvField> candList, int numCands)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        int numRefIdx = rsh.ShSliceType == VVC_SLICE_TYPE_P ? rsh.NumRefIdxActive[0] : Min(rsh.NumRefIdxActive[0], rsh.NumRefIdxActive[1]);
        int zeroIdx = 0;

        while (numCands < sps.MaxNumMergeCand)
        {
            Ptr<MvField> cand = candList + numCands;

            cand.V.PredFlag = (byte)(PF_L0 + ((rsh.ShSliceType == VVC_SLICE_TYPE_B ? 1 : 0) << 1));
            cand.V.Mv[0] = default;
            cand.V.Mv[1] = default;
            cand.V.RefIdx[0] = (sbyte)(zeroIdx < numRefIdx ? zeroIdx : 0);
            cand.V.RefIdx[1] = (sbyte)(zeroIdx < numRefIdx ? zeroIdx : 0);
            cand.V.BcwIdx = 0;
            cand.V.HpelIfIdx = 0;
            if (mergeIdx == numCands)
                return;
            numCands++;
            zeroIdx++;
        }
    }

    internal static void MvMergeMode(VvcLocal lc, int mergeIdx, Ptr<MvField> candList)
    {
        int numCands = 0;
        Span<HPtr<MvField>> nbList = [default!, default!, default!, default!, default!, default!, default!, default!];

        if (MvMergeSpatialCandidates(lc, mergeIdx, nbList.P(), candList, new Ptr<int>(ref numCands)) != 0)
            return;

        if (MvMergeTemporalCandidate(lc, candList + numCands) != 0)
        {
            if (mergeIdx == numCands)
                return;
            numCands++;
        }

        if (MvMergeHistoryCandidates(lc, mergeIdx, nbList.P(), candList, new Ptr<int>(ref numCands)) != 0)
            return;

        if (MvMergePairwiseCandidate(candList, numCands, lc.Sc.Sh.R.ShSliceType == VVC_SLICE_TYPE_B ? 1 : 0) != 0)
        {
            if (mergeIdx == numCands)
                return;
            numCands++;
        }

        MvMergeZeroMotionCandidate(lc, mergeIdx, candList, numCands);
    }

    /// <summary>8.5.2.2 Derivation process for luma motion vectors for merge mode</summary>
    internal static void VvcLumaMvMergeMode(VvcLocal lc, int mergeIdx, int ciipFlag, Ptr<MvField> mv)
    {
        CodingUnit cu = lc.Cu;
        InlineArray6<MvField> candListBuf = default;
        Span<MvField> candList = candListBuf;

        VvcSetNeighbourAvailable(lc, cu.X0, cu.Y0, cu.CbWidth, cu.CbHeight);
        MvMergeMode(lc, mergeIdx, candList.P());
        mv[0] = candList[mergeIdx];
        // ciip flag in not inhritable
        mv.V.CiipFlag = (byte)ciipFlag;
    }

    /// <summary>8.5.4.2 Derivation process for luma motion vectors for geometric partitioning merge mode</summary>
    internal static void VvcLumaMvMergeGpm(VvcLocal lc, Ptr<int> mergeGpmIdx, HPtr<MvField> mv)
    {
        CodingUnit cu = lc.Cu;
        InlineArray6<MvField> candListBuf = default;
        Span<MvField> candList = candListBuf;

        Span<int> idx = [mergeGpmIdx[0], mergeGpmIdx[1] + (mergeGpmIdx[1] >= mergeGpmIdx[0] ? 1 : 0)];

        VvcSetNeighbourAvailable(lc, cu.X0, cu.Y0, cu.CbWidth, cu.CbHeight);
        MvMergeMode(lc, Max(idx[0], idx[1]), candList.P());
        mv.Clear(2);
        for (int i = 0; i < 2; i++)
        {
            int lx = idx[i] & 1;
            int mask = lx + PF_L0;
            Ptr<MvField> cand = candList.P(idx[i]);
            if ((cand.V.PredFlag & mask) == 0)
            {
                lx = lx == 0 ? 1 : 0;
                mask = lx + PF_L0;
            }
            mv[i].PredFlag = (byte)mask;
            mv[i].RefIdx[lx] = cand.V.RefIdx[lx];
            mv[i].Mv[lx] = cand.V.Mv[lx];
        }
    }

    /// <summary>8.5.5.5 Derivation process for luma affine control point motion vectors from a neighbouring block</summary>
    internal static void AffineCpsFromNb(VvcLocal lc, int xNb, int yNb, int nbw, int nbh, int lx, HPtr<Mv> cps, int numCps)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        int x0 = cu.X0;
        int y0 = cu.Y0;
        int cbWidth = cu.CbWidth;
        int cbHeight = cu.CbHeight;
        HPtr<MvField> tabMvf = fc.Tab.Mvf;
        int minCbLog2Size = fc.Ps.Sps.MinCbLog2SizeY;
        int minCbWidth = fc.Ps.Pps.MinCbWidth;

        int log2Nbw = 31 - BitOperations.LeadingZeroCount((uint)(uint)(nbw | 1));
        int log2Nbh = 31 - BitOperations.LeadingZeroCount((uint)(uint)(nbh | 1));
        bool isCtbBoundary = (yNb + nbh) % fc.Ps.Sps.CtbSizeY == 0 && yNb + nbh == y0;
        Ptr<Mv> l = default, r = default;
        int mvScaleHor = 0, mvScaleVer = 0, dHorX = 0, dVerX = 0, dHorY = 0, dVerY = 0, motionModelIdcNb = 0;
        if (isCtbBoundary)
        {
            int minPuWidth = fc.Ps.Pps.MinPuWidth;
            l = ((Span<Mv>)tabMvf[(yNb + nbh - 1 >> MIN_PU_LOG2) * minPuWidth + (xNb >> MIN_PU_LOG2)].Mv).P(lx);
            r = ((Span<Mv>)tabMvf[(yNb + nbh - 1 >> MIN_PU_LOG2) * minPuWidth + (xNb + nbw - 1 >> MIN_PU_LOG2)].Mv).P(lx);
        }
        else
        {
            int x = xNb >> minCbLog2Size;
            int y = yNb >> minCbLog2Size;
            motionModelIdcNb = fc.Tab.Mmi[y * minCbWidth + x];

            l = fc.Tab.CpMv[lx] + (((yNb >> minCbLog2Size) * minCbWidth + (xNb >> minCbLog2Size)) * MAX_CONTROL_POINTS);
            r = fc.Tab.CpMv[lx] + (((yNb >> minCbLog2Size) * minCbWidth + (xNb + nbw - 1 >> minCbLog2Size)) * MAX_CONTROL_POINTS + 1);
        }
        mvScaleHor = l.V.X * (1 << 7);
        mvScaleVer = l.V.Y * (1 << 7);
        dHorX = (r.V.X - l.V.X) * (1 << 7 - log2Nbw);
        dVerX = (r.V.Y - l.V.Y) * (1 << 7 - log2Nbw);
        if (!isCtbBoundary && motionModelIdcNb == MOTION_6_PARAMS_AFFINE)
        {
            HPtr<Mv> lb = fc.Tab.CpMv[lx] + (((yNb + nbh - 1 >> minCbLog2Size) * minCbWidth + (xNb >> minCbLog2Size)) * MAX_CONTROL_POINTS + 2);
            dHorY = (lb.V.X - l.V.X) * (1 << 7 - log2Nbh);
            dVerY = (lb.V.Y - l.V.Y) * (1 << 7 - log2Nbh);
        }
        else
        {
            dHorY = -dVerX;
            dVerY = dHorX;
        }

        if (isCtbBoundary)
            yNb = y0;
        cps[0].X = mvScaleHor + dHorX * (x0 - xNb) + dHorY * (y0 - yNb);
        cps[0].Y = mvScaleVer + dVerX * (x0 - xNb) + dVerY * (y0 - yNb);
        cps[1].X = mvScaleHor + dHorX * (x0 + cbWidth - xNb) + dHorY * (y0 - yNb);
        cps[1].Y = mvScaleVer + dVerX * (x0 + cbWidth - xNb) + dVerY * (y0 - yNb);
        if (numCps == 3)
        {
            cps[2].X = mvScaleHor + dHorX * (x0 - xNb) + dHorY * (y0 + cbHeight - yNb);
            cps[2].Y = mvScaleVer + dVerX * (x0 - xNb) + dVerY * (y0 + cbHeight - yNb);
        }
        for (int i = 0; i < numCps; i++)
        {
            VvcRoundMv(cps + i, 0, 7);
            VvcClipMv(cps + i);
        }
    }

    /// <summary>derive affine neighbour's position, width and height,</summary>
    internal static int AffineNeighbourCb(VvcFrameCtx fc, int xNb, int yNb, Ptr<int> xCb, Ptr<int> yCb, Ptr<int> cbw, Ptr<int> cbh)
    {
        int log2MinCbSize = fc.Ps.Sps.MinCbLog2SizeY;
        int minCbWidth = fc.Ps.Pps.MinCbWidth;
        int x = xNb >> log2MinCbSize;
        int y = yNb >> log2MinCbSize;
        int motionModelIdc = fc.Tab.Mmi[y * minCbWidth + x];
        if (motionModelIdc != 0)
        {
            xCb[0] = fc.Tab.CbPosX[0][y * minCbWidth + x];
            yCb[0] = fc.Tab.CbPosY[0][y * minCbWidth + x];
            cbw[0] = fc.Tab.CbWidth[0][y * minCbWidth + x];
            cbh[0] = fc.Tab.CbHeight[0][y * minCbWidth + x];
        }
        return motionModelIdc;
    }

    /// <summary>part of 8.5.5.2 Derivation process for motion vectors and reference indices in subblock merge mode</summary>
    internal static int AffineMergeCandidate(VvcLocal lc, int xCand, int yCand, MotionInfo mi)
    {
        VvcFrameCtx fc = lc.Fc;
        int x = 0, y = 0, w = 0, h = 0, motionModelIdc = 0;

        motionModelIdc = AffineNeighbourCb(fc, xCand, yCand, new Ptr<int>(ref x), new Ptr<int>(ref y), new Ptr<int>(ref w), new Ptr<int>(ref h));
        if (motionModelIdc != 0)
        {
            int minPuWidth = fc.Ps.Pps.MinPuWidth;
            HPtr<MvField> tabMvf = fc.Tab.Mvf;
            HPtr<MvField> mvf = tabMvf + ((y >> MIN_PU_LOG2) * minPuWidth + (x >> MIN_PU_LOG2));

            mi.BcwIdx = mvf.V.BcwIdx;
            mi.PredFlag = mvf.V.PredFlag;
            for (int i = 0; i < 2; i++)
            {
                int mask = i + 1;
                if (((uint)mi.PredFlag & (uint)mask) != 0)
                    AffineCpsFromNb(lc, x, y, w, h, i, mi.Mv.H(i * 3), motionModelIdc + 1);
                mi.RefIdx[i] = mvf.V.RefIdx[i];
            }
            mi.MotionModelIdc = motionModelIdc;
        }
        return motionModelIdc;
    }

    internal static int AffineMergeFromNbs(NeighbourContext ctx, Ptr<int> nbs, int numNbs, MotionInfo cand)
    {
        VvcLocal lc = ctx.Lc;
        for (int i = 0; i < numNbs; i++)
        {
            HPtr<Neighbour> n = ctx.Neighbours.H(nbs[i]);
            if (CheckAvailable(n, lc, 1) != 0 && AffineMergeCandidate(lc, n.V.X, n.V.Y, cand) != 0)
                return 1;
        }
        return 0;
    }

    internal static HPtr<MvField> DeriveCornerMvf(NeighbourContext ctx, Ptr<int> neighbour, int numNeighbour)
    {
        VvcFrameCtx fc = ctx.Lc.Fc;
        HPtr<MvField> tabMvf = fc.Tab.Mvf;
        int minPuWidth = fc.Ps.Pps.MinPuWidth;
        for (int i = 0; i < numNeighbour; i++)
        {
            HPtr<Neighbour> n = ctx.Neighbours.H(neighbour[i]);
            if (CheckAvailable(n, ctx.Lc, 1) != 0)
                return tabMvf + ((n.V.Y >> MIN_PU_LOG2) * minPuWidth + (n.V.X >> MIN_PU_LOG2));
        }
        return default;
    }

    /// <summary>check if the mv's and refidx are the same between A and B</summary>
    internal static int ComparePfRefIdx(HPtr<MvField> a, HPtr<MvField> b, Ptr<MvField> c, int lx)
    {
        int mask = lx + 1 & a.V.PredFlag;
        if (((uint)b.V.PredFlag & (uint)mask) == 0)
            return 0;
        if (a.V.RefIdx[lx] != b.V.RefIdx[lx])
            return 0;
        if (!c.IsNull)
        {
            if (((uint)c.V.PredFlag & (uint)mask) == 0)
                return 0;
            if (a.V.RefIdx[lx] != c.V.RefIdx[lx])
                return 0;
        }
        return 1;
    }

    internal static void SbClipLocation(VvcLocal lc, int xCtb, int yCtb, Ptr<Mv> tempMv, Ptr<int> x, Ptr<int> y)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcPps pps = fc.Ps.Pps;
        int ctbLog2Size = fc.Ps.Sps.CtbLog2SizeY;
        int subpicIdx = lc.Sc.Sh.R.CurrSubpicIdx;
        int xEnd = pps.SubpicX[subpicIdx] + pps.SubpicWidth[subpicIdx];
        int yEnd = pps.SubpicY[subpicIdx] + pps.SubpicHeight[subpicIdx];

        x[0] = Clip(x[0] + tempMv.V.X, xCtb, Min(xEnd - 1, xCtb + (1 << ctbLog2Size) + 3)) & ~7;
        y[0] = Clip(y[0] + tempMv.V.Y, yCtb, Min(yEnd - 1, yCtb + (1 << ctbLog2Size) - 1)) & ~7;
    }

    /// <summary>The result of <see cref="SbTemproalLumaMotion"/> for the block before: neighbours have the same collocated motion most of the time.</summary>
    private struct LastColMotion
    {
        public MvField Field;
        public RefPicList[]? Lists;
    }

    /// <summary>False if the result is that of the last call.</summary>
    private static bool SbTemproalLumaMotion(VvcLocal lc, int xCtb, int yCtb, Ptr<Mv> tempMv, int x, int y, Ptr<byte> predFlag, Ptr<Mv> mv, ref LastColMotion last)
    {
        MvField tempCol = default;
        Ptr<Mv> mvLXCol = default;
        int refIdxLx = 0;
        VvcFrameCtx fc = lc.Fc;
        VvcSh sh = lc.Sc.Sh;
        int colStride = CeilRShift(fc.Ps.Pps.Width, COL_MVF_LOG2);
        VvcFrame @ref = fc.Ref.CollocatedRef;
        HPtr<MvField> tabMvf = @ref.TabDmvrMvf;
        int colPic = @ref.Poc;
        int x2 = 0;

        SbClipLocation(lc, xCtb, yCtb, tempMv, new Ptr<int>(ref x), new Ptr<int>(ref y));

        ref MvField col = ref tabMvf[(y >> COL_MVF_LOG2) * colStride + (x >> COL_MVF_LOG2)];
        RefPicList[] lists = VvcGetRefList(fc, @ref, x, y);
        if (last.Lists == lists && last.Field.PredFlag == col.PredFlag && last.Field.RefIdx[0] == col.RefIdx[0] && last.Field.RefIdx[1] == col.RefIdx[1]
            && SameMv(last.Field.Mv[0], col.Mv[0]) && SameMv(last.Field.Mv[1], col.Mv[1])) return false;
        last.Lists = lists;
        last.Field = tempCol = col;
        mvLXCol = mv;
        predFlag[0] = (byte)DeriveTemporalColocatedMvs(lc, tempCol, refIdxLx, mvLXCol, x2, colPic, lists, 1);
        if (sh.R.ShSliceType == VVC_SLICE_TYPE_B)
        {
            x2 = 1;
            mvLXCol = mv + 1;
            predFlag[0] |= (byte)(DeriveTemporalColocatedMvs(lc, tempCol, refIdxLx, mvLXCol, x2, colPic, lists, 1) << 1);
        }
        return true;
    }

    /// <summary>8.5.5.4 Derivation process for subblock-based temporal merging base motion data</summary>
    internal static int SbTemporalLumaMotionData(VvcLocal lc, HPtr<MvField> a1, int xCtb, int yCtb, Ptr<MvField> ctrMvf, Ptr<Mv> tempMv)
    {
        VvcFrameCtx fc = lc.Fc;
        RefPicList[] rpl = lc.Sc.Rpl;
        CodingUnit cu = lc.Cu;
        int x = cu.X0 + cu.CbWidth / 2;
        int y = cu.Y0 + cu.CbHeight / 2;
        VvcFrame @ref = fc.Ref.CollocatedRef;

        int colPic = 0;

        tempMv[0] = default;

        if (@ref == null)
        {
            ctrMvf[0] = default;
            return 0;
        }

        colPic = @ref.Poc;

        if (!a1.IsNull)
        {
            if ((a1.V.PredFlag & PF_L0) != 0 && colPic == rpl[0].Refs[a1.V.RefIdx[0]].Poc)
                tempMv[0] = a1.V.Mv[0];
            else if ((a1.V.PredFlag & PF_L1) != 0 && colPic == rpl[1].Refs[a1.V.RefIdx[1]].Poc)
                tempMv[0] = a1.V.Mv[1];
            VvcRoundMv(tempMv, 0, 4);
        }
        LastColMotion last = default;
        SbTemproalLumaMotion(lc, xCtb, yCtb, tempMv, x, y, new Ptr<byte>(ref ctrMvf.V.PredFlag), ((Span<Mv>)ctrMvf.V.Mv).P(), ref last);

        return ctrMvf.V.PredFlag;
    }

    /// <summary>8.5.5.3 Derivation process for subblock-based temporal merging candidates</summary>
    internal static int SbTemporalMergeCandidate(VvcLocal lc, NeighbourContext nctx, PredictionUnit pu)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        VvcSps sps = fc.Ps.Sps;
        VvcPh ph = fc.Ps.Ph;
        MotionInfo mi = pu.Mi;
        int ctbLog2Size = sps.CtbLog2SizeY;
        int x0 = cu.X0;
        int y0 = cu.Y0;
        int n = A1;
        HPtr<MvField> a1 = default;
        MvField ctrMvf = default;
        Stack1<Mv> laTempMvBuf = default;
        Span<Mv> laTempMv = laTempMvBuf;
        Ptr<Mv> tempMv = laTempMv.P();
        int xCtb = x0 >> ctbLog2Size << ctbLog2Size;
        int yCtb = y0 >> ctbLog2Size << ctbLog2Size;

        if (ph.R.PhTemporalMvpEnabledFlag == 0 || sps.R.SpsSbtmvpEnabledFlag == 0 || (cu.CbWidth < 8 && cu.CbHeight < 8))
            return 0;

        mi.NumSbX = cu.CbWidth >> 3;
        mi.NumSbY = cu.CbHeight >> 3;

        a1 = DeriveCornerMvf(nctx, new Ptr<int>(ref n), 1);
        if (SbTemporalLumaMotionData(lc, a1, xCtb, yCtb, new Ptr<MvField>(ref ctrMvf), tempMv) != 0)
        {
            int sbw = cu.CbWidth / mi.NumSbX;
            int sbh = cu.CbHeight / mi.NumSbY;
            MvField mvf = default;
            LastColMotion last = default;
            for (int sby = 0; sby < mi.NumSbY; sby++)
            {
                for (int sbx = 0; sbx < mi.NumSbX; sbx++)
                {
                    int x = x0 + sbx * sbw;
                    int y = y0 + sby * sbh;
                    if (SbTemproalLumaMotion(lc, xCtb, yCtb, tempMv, x + sbw / 2, y + sbh / 2, new Ptr<byte>(ref mvf.PredFlag), ((Span<Mv>)mvf.Mv).P(), ref last) && mvf.PredFlag == 0)
                    {
                        mvf.PredFlag = ctrMvf.PredFlag;
                        ((Span<Mv>)mvf.Mv).P().CopyFrom(((Span<Mv>)ctrMvf.Mv).P(), 2);
                    }
                    VvcSetMvf(lc, x, y, sbw, sbh, ref mvf);
                }
            }
            return 1;
        }
        return 0;
    }

    internal static int AffineMergeConst1(HPtr<MvField> c0, HPtr<MvField> c1, HPtr<MvField> c2, MotionInfo mi)
    {
        if (!c0.IsNull && !c1.IsNull && !c2.IsNull)
        {
            mi.PredFlag = 0;
            for (int i = 0; i < 2; i++)
            {
                int mask = i + 1;
                if (ComparePfRefIdx(c0, c1, c2, i) != 0)
                {
                    mi.PredFlag |= (int)(uint)mask;
                    mi.RefIdx[i] = c0.V.RefIdx[i];
                    mi.Mv[i * 3] = c0.V.Mv[i];
                    mi.Mv[i * 3 + 1] = c1.V.Mv[i];
                    mi.Mv[i * 3 + 2] = c2.V.Mv[i];
                }
            }
            if (mi.PredFlag != 0)
            {
                if (mi.PredFlag == PF_BI)
                    mi.BcwIdx = c0.V.BcwIdx;
                mi.MotionModelIdc = MOTION_6_PARAMS_AFFINE;
                return 1;
            }
        }
        return 0;
    }

    internal static int AffineMergeConst2(HPtr<MvField> c0, HPtr<MvField> c1, Ptr<MvField> c3, MotionInfo mi)
    {
        if (!c0.IsNull && !c1.IsNull && !c3.IsNull)
        {
            mi.PredFlag = 0;
            for (int i = 0; i < 2; i++)
            {
                int mask = i + 1;
                if (ComparePfRefIdx(c0, c1, c3, i) != 0)
                {
                    mi.PredFlag |= (int)(uint)mask;
                    mi.RefIdx[i] = c0.V.RefIdx[i];
                    mi.Mv[i * 3] = c0.V.Mv[i];
                    mi.Mv[i * 3 + 1] = c1.V.Mv[i];
                    mi.Mv[i * 3 + 2].X = c3.V.Mv[i].X + c0.V.Mv[i].X - c1.V.Mv[i].X;
                    mi.Mv[i * 3 + 2].Y = c3.V.Mv[i].Y + c0.V.Mv[i].Y - c1.V.Mv[i].Y;
                    VvcClipMv(mi.Mv.H(i * 3 + 2));
                }
            }
            if (mi.PredFlag != 0)
            {
                mi.BcwIdx = (byte)(mi.PredFlag == PF_BI ? c0.V.BcwIdx : 0);
                mi.MotionModelIdc = MOTION_6_PARAMS_AFFINE;
                return 1;
            }
        }
        return 0;
    }

    internal static int AffineMergeConst3(HPtr<MvField> c0, HPtr<MvField> c2, Ptr<MvField> c3, MotionInfo mi)
    {
        if (!c0.IsNull && !c2.IsNull && !c3.IsNull)
        {
            mi.PredFlag = 0;
            for (int i = 0; i < 2; i++)
            {
                int mask = i + 1;
                if (ComparePfRefIdx(c0, c2, c3, i) != 0)
                {
                    mi.PredFlag |= (int)(uint)mask;
                    mi.RefIdx[i] = c0.V.RefIdx[i];
                    mi.Mv[i * 3] = c0.V.Mv[i];
                    mi.Mv[i * 3 + 1].X = c3.V.Mv[i].X + c0.V.Mv[i].X - c2.V.Mv[i].X;
                    mi.Mv[i * 3 + 1].Y = c3.V.Mv[i].Y + c0.V.Mv[i].Y - c2.V.Mv[i].Y;
                    VvcClipMv(mi.Mv.H(i * 3 + 1));
                    mi.Mv[i * 3 + 2] = c2.V.Mv[i];
                }
            }
            if (mi.PredFlag != 0)
            {
                mi.BcwIdx = (byte)(mi.PredFlag == PF_BI ? c0.V.BcwIdx : 0);
                mi.MotionModelIdc = MOTION_6_PARAMS_AFFINE;
                return 1;
            }
        }
        return 0;
    }

    internal static int AffineMergeConst4(HPtr<MvField> c1, HPtr<MvField> c2, Ptr<MvField> c3, MotionInfo mi)
    {
        if (!c1.IsNull && !c2.IsNull && !c3.IsNull)
        {
            mi.PredFlag = 0;
            for (int i = 0; i < 2; i++)
            {
                int mask = i + 1;
                if (ComparePfRefIdx(c1, c2, c3, i) != 0)
                {
                    mi.PredFlag |= (int)(uint)mask;
                    mi.RefIdx[i] = c1.V.RefIdx[i];
                    mi.Mv[i * 3].X = c1.V.Mv[i].X + c2.V.Mv[i].X - c3.V.Mv[i].X;
                    mi.Mv[i * 3].Y = c1.V.Mv[i].Y + c2.V.Mv[i].Y - c3.V.Mv[i].Y;
                    VvcClipMv(mi.Mv.H(i * 3));
                    mi.Mv[i * 3 + 1] = c1.V.Mv[i];
                    mi.Mv[i * 3 + 2] = c2.V.Mv[i];
                }
            }
            if (mi.PredFlag != 0)
            {
                mi.BcwIdx = (byte)(mi.PredFlag == PF_BI ? c1.V.BcwIdx : 0);
                mi.MotionModelIdc = MOTION_6_PARAMS_AFFINE;
                return 1;
            }
        }
        return 0;
    }

    internal static int AffineMergeConst5(HPtr<MvField> c0, HPtr<MvField> c1, MotionInfo mi)
    {
        if (!c0.IsNull && !c1.IsNull)
        {
            mi.PredFlag = 0;
            for (int i = 0; i < 2; i++)
            {
                int mask = i + 1;
                if (ComparePfRefIdx(c0, c1, default, i) != 0)
                {
                    mi.PredFlag |= (int)(uint)mask;
                    mi.RefIdx[i] = c0.V.RefIdx[i];
                    mi.Mv[i * 3] = c0.V.Mv[i];
                    mi.Mv[i * 3 + 1] = c1.V.Mv[i];
                }
            }
            if (mi.PredFlag != 0)
            {
                if (mi.PredFlag == PF_BI)
                    mi.BcwIdx = c0.V.BcwIdx;
                mi.MotionModelIdc = MOTION_4_PARAMS_AFFINE;
                return 1;
            }
        }
        return 0;
    }

    internal static int AffineMergeConst6(HPtr<MvField> c0, HPtr<MvField> c2, int cbWidth, int cbHeight, MotionInfo mi)
    {
        if (!c0.IsNull && !c2.IsNull)
        {
            int shift = 7 + (31 - BitOperations.LeadingZeroCount((uint)(uint)(cbWidth | 1))) - (31 - BitOperations.LeadingZeroCount((uint)(uint)(cbHeight | 1)));
            mi.PredFlag = 0;
            for (int i = 0; i < 2; i++)
            {
                int mask = i + 1;
                if (ComparePfRefIdx(c0, c2, default, i) != 0)
                {
                    mi.PredFlag |= (int)(uint)mask;
                    mi.RefIdx[i] = c0.V.RefIdx[i];
                    mi.Mv[i * 3] = c0.V.Mv[i];
                    mi.Mv[i * 3 + 1].X = c0.V.Mv[i].X * (1 << 7) + (c2.V.Mv[i].Y - c0.V.Mv[i].Y) * (1 << shift);
                    mi.Mv[i * 3 + 1].Y = c0.V.Mv[i].Y * (1 << 7) - (c2.V.Mv[i].X - c0.V.Mv[i].X) * (1 << shift);
                    VvcRoundMv(mi.Mv.H(i * 3 + 1), 0, 7);
                    VvcClipMv(mi.Mv.H(i * 3 + 1));
                }
            }
            if (mi.PredFlag != 0)
            {
                if (mi.PredFlag == PF_BI)
                    mi.BcwIdx = c0.V.BcwIdx;
                mi.MotionModelIdc = MOTION_4_PARAMS_AFFINE;
                return 1;
            }
        }
        return 0;
    }

    internal static void AffineMergeZeroMotion(VvcLocal lc, MotionInfo mi)
    {
        CodingUnit cu = lc.Cu;

        mi.Reset();
        mi.PredFlag = PF_L0 + ((lc.Sc.Sh.R.ShSliceType == VVC_SLICE_TYPE_B ? 1 : 0) << 1);
        mi.MotionModelIdc = MOTION_4_PARAMS_AFFINE;
        mi.NumSbX = cu.CbWidth >> MIN_PU_LOG2;
        mi.NumSbY = cu.CbHeight >> MIN_PU_LOG2;
    }

    /// <summary>8.5.5.6 Derivation process for constructed affine control point motion vector merging candidates</summary>
    internal static int AffineMergeConstCandidates(VvcLocal lc, MotionInfo mi, NeighbourContext nctx, int mergeSubblockIdx, int numCands)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        Span<int> tl = [B2, B3, A2];
        Span<int> tr = [B1, B0];
        Span<int> bl = [A1, A0];
        HPtr<MvField> c0 = default, c1 = default, c2 = default;

        c0 = DeriveCornerMvf(nctx, tl.P(), (int)(12UL / 4UL));
        c1 = DeriveCornerMvf(nctx, tr.P(), (int)(8UL / 4UL));
        c2 = DeriveCornerMvf(nctx, bl.P(), (int)(8UL / 4UL));

        if (fc.Ps.Sps.R.Sps6paramAffineEnabledFlag != 0)
        {
            MvField corner3 = default;
            scoped Ptr<MvField> c3 = default;
            // Const1
            if (AffineMergeConst1(c0, c1, c2, mi) != 0)
            {
                if (mergeSubblockIdx == numCands)
                    return 1;
                numCands++;
            }

            corner3 = default;
            if (fc.Ps.Ph.R.PhTemporalMvpEnabledFlag != 0)
            {
                int availableL0 = TemporalLumaMotionVector(lc, 0, ((Span<Mv>)corner3.Mv).P(), 0, 0, 0);
                int availableL1 = lc.Sc.Sh.R.ShSliceType == VVC_SLICE_TYPE_B ? TemporalLumaMotionVector(lc, 0, ((Span<Mv>)corner3.Mv).P(1), 1, 0, 0) : 0;

                corner3.PredFlag = (byte)(availableL0 + (availableL1 << 1));
                if (corner3.PredFlag != 0)
                    c3 = new Ptr<MvField>(ref corner3);
            }

            // Const2
            if (AffineMergeConst2(c0, c1, c3, mi) != 0)
            {
                if (mergeSubblockIdx == numCands)
                    return 1;
                numCands++;
            }

            // Const3
            if (AffineMergeConst3(c0, c2, c3, mi) != 0)
            {
                if (mergeSubblockIdx == numCands)
                    return 1;
                numCands++;
            }

            // Const4
            if (AffineMergeConst4(c1, c2, c3, mi) != 0)
            {
                if (mergeSubblockIdx == numCands)
                    return 1;
                numCands++;
            }
        }

        // Const5
        if (AffineMergeConst5(c0, c1, mi) != 0)
        {
            if (mergeSubblockIdx == numCands)
                return 1;
            numCands++;
        }

        if (AffineMergeConst6(c0, c2, cu.CbWidth, cu.CbHeight, mi) != 0)
        {
            if (mergeSubblockIdx == numCands)
                return 1;
        }
        return 0;
    }

    /// <summary>return 1 if candidate is SbCol</summary>
    internal static int SbMvMergeMode(VvcLocal lc, int mergeSubblockIdx, PredictionUnit pu)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        CodingUnit cu = lc.Cu;
        MotionInfo mi = pu.Mi;
        int numCands = 0;
        NeighbourContext nctx = lc.Nctx;

        InitNeighbourContext(nctx, lc);

        // SbCol
        if (SbTemporalMergeCandidate(lc, nctx, pu) != 0)
        {
            if (mergeSubblockIdx == numCands)
                return 1;
            numCands++;
        }

        pu.InterAffineFlag = 1;
        mi.NumSbX = cu.CbWidth >> MIN_PU_LOG2;
        mi.NumSbY = cu.CbHeight >> MIN_PU_LOG2;

        if (sps.R.SpsAffineEnabledFlag != 0)
        {
            Span<int> ak = [A0, A1];
            Span<int> bk = [B0, B1, B2];
            // A
            if (AffineMergeFromNbs(nctx, ak.P(), (int)(8UL / 4UL), mi) != 0)
            {
                if (mergeSubblockIdx == numCands)
                    return 0;
                numCands++;
            }

            // B
            if (AffineMergeFromNbs(nctx, bk.P(), (int)(12UL / 4UL), mi) != 0)
            {
                if (mergeSubblockIdx == numCands)
                    return 0;
                numCands++;
            }

            // Const1 to Const6
            if (AffineMergeConstCandidates(lc, mi, nctx, mergeSubblockIdx, numCands) != 0)
                return 0;
        }
        // Zero
        AffineMergeZeroMotion(lc, mi);
        return 0;
    }

    internal static void VvcSbMvMergeMode(VvcLocal lc, int mergeSubblockIdx, PredictionUnit pu)
    {
        CodingUnit cu = lc.Cu;
        VvcSetNeighbourAvailable(lc, cu.X0, cu.Y0, cu.CbWidth, cu.CbHeight);
        if (SbMvMergeMode(lc, mergeSubblockIdx, pu) == 0)
            VvcStoreSbMvs(lc, pu);
    }

    internal static int MvpCandidate(VvcLocal lc, int xCand, int yCand, int lx, HPtr<sbyte> refIdx, HPtr<Mv> mv)
    {
        VvcFrameCtx fc = lc.Fc;
        RefPicList[] rpl = lc.Sc.Rpl;
        int minPuWidth = fc.Ps.Pps.MinPuWidth;
        HPtr<MvField> tabMvf = fc.Tab.Mvf;
        HPtr<MvField> mvf = tabMvf + ((yCand >> MIN_PU_LOG2) * minPuWidth + (xCand >> MIN_PU_LOG2));
        int maskx = lx + 1;
        int poc = rpl[lx].Refs[refIdx[lx]].Poc;
        int available = 0;

        if (((uint)mvf.V.PredFlag & (uint)maskx) != 0 && rpl[lx].Refs[mvf.V.RefIdx[lx]].Poc == poc)
        {
            available = 1;
            mv[0] = mvf.V.Mv[lx];
        }
        else
        {
            int ly = lx == 0 ? 1 : 0;
            int masky = ly + 1;
            if (((uint)mvf.V.PredFlag & (uint)masky) != 0 && rpl[ly].Refs[mvf.V.RefIdx[ly]].Poc == poc)
            {
                available = 1;
                mv[0] = mvf.V.Mv[ly];
            }
        }

        return available;
    }

    internal static int AffineMvpCandidate(VvcLocal lc, int xCand, int yCand, int lx, HPtr<sbyte> refIdx, HPtr<Mv> cps, int numCp)
    {
        VvcFrameCtx fc = lc.Fc;
        int xNb = 0, yNb = 0, nbw = 0, nbh = 0, motionModelIdc = 0, available = 0;

        motionModelIdc = AffineNeighbourCb(fc, xCand, yCand, new Ptr<int>(ref xNb), new Ptr<int>(ref yNb), new Ptr<int>(ref nbw), new Ptr<int>(ref nbh));
        if (motionModelIdc != 0)
        {
            int minPuWidth = fc.Ps.Pps.MinPuWidth;
            HPtr<MvField> tabMvf = fc.Tab.Mvf;
            HPtr<MvField> mvf = tabMvf + ((yNb >> MIN_PU_LOG2) * minPuWidth + (xNb >> MIN_PU_LOG2));
            RefPicList[] rpl = lc.Sc.Rpl;
            int maskx = lx + 1;
            int poc = rpl[lx].Refs[refIdx[lx]].Poc;

            if (((uint)mvf.V.PredFlag & (uint)maskx) != 0 && rpl[lx].Refs[mvf.V.RefIdx[lx]].Poc == poc)
            {
                available = 1;
                AffineCpsFromNb(lc, xNb, yNb, nbw, nbh, lx, cps, numCp);
            }
            else
            {
                int ly = lx == 0 ? 1 : 0;
                int masky = ly + 1;
                if (((uint)mvf.V.PredFlag & (uint)masky) != 0 && rpl[ly].Refs[mvf.V.RefIdx[ly]].Poc == poc)
                {
                    available = 1;
                    AffineCpsFromNb(lc, xNb, yNb, nbw, nbh, ly, cps, numCp);
                }
            }
        }
        return available;
    }

    internal static int MvpFromNbs(NeighbourContext ctx, Ptr<int> nbs, int numNbs, int lx, HPtr<sbyte> refIdx, int amvrShift, HPtr<Mv> cps, int numCps)
    {
        VvcLocal lc = ctx.Lc;
        int available = 0;

        for (int i = 0; i < numNbs; i++)
        {
            HPtr<Neighbour> n = ctx.Neighbours.H(nbs[i]);
            if (CheckAvailable(n, lc, 0) != 0)
            {
                if (numCps > 1)
                    available = AffineMvpCandidate(lc, n.V.X, n.V.Y, lx, refIdx, cps, numCps);
                else
                    available = MvpCandidate(lc, n.V.X, n.V.Y, lx, refIdx, cps);
                if (available != 0)
                {
                    for (int c = 0; c < numCps; c++)
                        VvcRoundMv(cps + c, amvrShift, amvrShift);
                    return 1;
                }
            }
        }
        return 0;
    }

    internal static int MvpSpatialCandidates(VvcLocal lc, int mvpLxFlag, int lx, HPtr<sbyte> refIdx, int amvrShift, HPtr<Mv> mv, Ptr<int> nbMergeCand)
    {
        Span<int> ak = [A0, A1];
        Span<int> bk = [B0, B1, B2];
        NeighbourContext nctx = lc.Nctx;
        int availableA = 0, numCands = 0;
        Stack1<Mv> laMvABuf = default;
        Span<Mv> laMvA = laMvABuf;
        Ptr<Mv> mvA = laMvA.P();

        InitNeighbourContext(nctx, lc);

        availableA = MvpFromNbs(nctx, ak.P(), (int)(8UL / 4UL), lx, refIdx, amvrShift, mv, 1);
        if (availableA != 0)
        {
            if (mvpLxFlag == numCands)
                return 1;
            numCands++;
            mvA[0] = mv[0];
        }
        if (MvpFromNbs(nctx, bk.P(), (int)(12UL / 4UL), lx, refIdx, amvrShift, mv, 1) != 0)
        {
            if (availableA == 0 || !(SameMv(mvA.V, mv.V)))
            {
                if (mvpLxFlag == numCands)
                    return 1;
                numCands++;
            }
        }
        nbMergeCand[0] = numCands;
        return 0;
    }

    internal static int MvpTemporalCandidates(VvcLocal lc, int mvpLxFlag, int lx, HPtr<sbyte> refIdx, int amvrShift, HPtr<Mv> mv, Ptr<int> numCands)
    {
        if (TemporalLumaMotionVector(lc, refIdx[lx], mv, lx, 1, 0) != 0)
        {
            if (mvpLxFlag == numCands[0])
            {
                VvcRoundMv(mv, amvrShift, amvrShift);
                return 1;
            }
            numCands[0]++;
        }
        return 0;
    }

    internal static int MvpHistoryCandidates(VvcLocal lc, int mvpLxFlag, int lx, sbyte refIdx, int amvrShift, HPtr<Mv> mv, int numCands)
    {
        EntryPoint ep = lc.Ep;
        RefPicList[] rpl = lc.Sc.Rpl;
        int poc = rpl[lx].Refs[refIdx].Poc;

        if (ep.NumHmvp == 0)
            return 0;
        for (int i = 1; i <= Min(4, ep.NumHmvp); i++)
        {
            HPtr<MvField> h = ep.Hmvp.H(i - 1);
            for (int j = 0; j < 2; j++)
            {
                int ly = j != 0 ? lx == 0 ? 1 : 0 : lx;
                int mask = PF_L0 + ly;
                if (((uint)h.V.PredFlag & (uint)mask) != 0 && poc == rpl[ly].Refs[h.V.RefIdx[ly]].Poc)
                {
                    if (mvpLxFlag == numCands)
                    {
                        mv[0] = h.V.Mv[ly];
                        VvcRoundMv(mv, amvrShift, amvrShift);
                        return 1;
                    }
                    numCands++;
                }
            }
        }
        return 0;
    }

    /// <summary>8.5.2.8 Derivation process for luma motion vector prediction</summary>
    internal static void Mvp(VvcLocal lc, int mvpLxFlag, int lx, HPtr<sbyte> refIdx, int amvrShift, HPtr<Mv> mv)
    {
        int numCands = 0;

        if (MvpSpatialCandidates(lc, mvpLxFlag, lx, refIdx, amvrShift, mv, new Ptr<int>(ref numCands)) != 0)
            return;

        if (MvpTemporalCandidates(lc, mvpLxFlag, lx, refIdx, amvrShift, mv, new Ptr<int>(ref numCands)) != 0)
            return;

        if (MvpHistoryCandidates(lc, mvpLxFlag, lx, refIdx[lx], amvrShift, mv, numCands) != 0)
            return;

        mv[0] = default;
    }

    internal static void VvcMvp(VvcLocal lc, Ptr<int> mvpLxFlag, int amvrShift, MotionInfo mi)
    {
        CodingUnit cu = lc.Cu;
        mi.NumSbX = 1;
        mi.NumSbY = 1;

        VvcSetNeighbourAvailable(lc, cu.X0, cu.Y0, cu.CbWidth, cu.CbHeight);
        if (mi.PredFlag != PF_L1)
            Mvp(lc, mvpLxFlag[0], 0, mi.RefIdx.H(), amvrShift, mi.Mv.H());
        if (mi.PredFlag != PF_L0)
            Mvp(lc, mvpLxFlag[1], L1, mi.RefIdx.H(), amvrShift, mi.Mv.H(3));
    }

    internal static int IbcSpatialCandidates(VvcLocal lc, int mergeIdx, Ptr<Mv> candList, Ptr<int> nbMergeCand)
    {
        CodingUnit cu = lc.Cu;
        VvcFrameCtx fc = lc.Fc;
        int minPuWidth = fc.Ps.Pps.MinPuWidth;
        HPtr<MvField> tabMvf = fc.Tab.Mvf;
        bool isGt4by4 = cu.CbWidth * cu.CbHeight > 16;
        int numCands = 0;

        NeighbourContext nctx = lc.Nctx;
        HPtr<Neighbour> a1 = nctx.Neighbours.H(1);
        HPtr<Neighbour> b1 = nctx.Neighbours.H(4);

        if (!isGt4by4)
        {
            nbMergeCand[0] = 0;
            return 0;
        }

        InitNeighbourContext(nctx, lc);

        if (CheckAvailable(a1, lc, 0) != 0)
        {
            candList[numCands++] = tabMvf[(a1.V.Y >> MIN_PU_LOG2) * minPuWidth + (a1.V.X >> MIN_PU_LOG2)].Mv[0];
            if (numCands > mergeIdx)
                return 1;
        }
        if (CheckAvailable(b1, lc, 0) != 0)
        {
            HPtr<MvField> mvf = tabMvf + ((b1.V.Y >> MIN_PU_LOG2) * minPuWidth + (b1.V.X >> MIN_PU_LOG2));
            if (numCands == 0 || !(SameMv(candList[0], mvf.V.Mv[0])))
            {
                candList[numCands++] = mvf.V.Mv[0];
                if (numCands > mergeIdx)
                    return 1;
            }
        }

        nbMergeCand[0] = numCands;
        return 0;
    }

    internal static int IbcHistoryCandidates(VvcLocal lc, int mergeIdx, Ptr<Mv> candList, Ptr<int> nbMergeCand)
    {
        CodingUnit cu = lc.Cu;
        EntryPoint ep = lc.Ep;
        bool isGt4by4 = cu.CbWidth * cu.CbHeight > 16;
        int numCands = nbMergeCand[0];

        for (int i = 1; i <= ep.NumHmvpIbc; i++)
        {
            bool sameMotion = false;
            HPtr<MvField> mvf = ep.HmvpIbc.H(ep.NumHmvpIbc - i);
            for (int j = 0; j < nbMergeCand[0]; j++)
            {
                sameMotion = isGt4by4 && i == 1 && SameMv(mvf.V.Mv[0], candList[j]);
                if (sameMotion)
                    break;
            }
            if (!sameMotion)
            {
                candList[numCands++] = mvf.V.Mv[0];
                if (numCands > mergeIdx)
                    return 1;
            }
        }

        nbMergeCand[0] = numCands;
        return 0;
    }

    internal static void IbcAddMvp(HPtr<Mv> mv, Ptr<Mv> mvp, int amvrShift)
    {
        VvcRoundMv(mv, amvrShift, 0);
        VvcRoundMv(mvp, amvrShift, amvrShift);
        mv.V.X += mvp.V.X;
        mv.V.Y += mvp.V.Y;
        VvcWrapMv(mv);
    }

    internal static void IbcMergeCandidates(VvcLocal lc, int mergeIdx, Ptr<Mv> mv)
    {
        CodingUnit cu = lc.Cu;
        InlineArray6<Mv> laCandListBuf = default;
        Span<Mv> laCandList = laCandListBuf;
        Ptr<Mv> candList = laCandList.P();
        int nbCands = 0;

        VvcSetNeighbourAvailable(lc, cu.X0, cu.Y0, cu.CbWidth, cu.CbHeight);
        if (IbcSpatialCandidates(lc, mergeIdx, candList, new Ptr<int>(ref nbCands)) != 0 || IbcHistoryCandidates(lc, mergeIdx, candList, new Ptr<int>(ref nbCands)) != 0)
        {
            mv[0] = candList[mergeIdx];
            return;
        }

        // zero mv
        mv[0] = default;
    }

    internal static int IbcCheckMv(VvcLocal lc, HPtr<Mv> mv)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = lc.Fc.Ps.Sps;
        CodingUnit cu = lc.Cu;
        HPtr<Mv> bv = cu.Pu.Mi.Mv.H();

        if (sps.CtbSizeY < (cu.Y0 + (bv.V.Y >> 4) & sps.CtbSizeY - 1) + cu.CbHeight)
            return ErrInvalidData;

        return 0;
    }

    internal static int VvcMvpIbc(VvcLocal lc, int mvpL0Flag, int amvrShift, HPtr<Mv> mv)
    {
        Stack1<Mv> laMvpBuf = default;
        Span<Mv> laMvp = laMvpBuf;
        Ptr<Mv> mvp = laMvp.P();

        IbcMergeCandidates(lc, mvpL0Flag, mvp);
        IbcAddMvp(mv, mvp, amvrShift);
        return IbcCheckMv(lc, mv);
    }

    internal static int VvcLumaMvMergeIbc(VvcLocal lc, int mergeIdx, HPtr<Mv> mv)
    {
        IbcMergeCandidates(lc, mergeIdx, mv);
        return IbcCheckMv(lc, mv);
    }

    internal static int AffineMvpConstructedCp(NeighbourContext ctx, Ptr<int> neighbour, int numNeighbour, int lx, sbyte refIdx, int amvrShift, HPtr<Mv> cp)
    {
        VvcLocal lc = ctx.Lc;
        VvcFrameCtx fc = lc.Fc;
        HPtr<MvField> tabMvf = fc.Tab.Mvf;
        int minPuWidth = fc.Ps.Pps.MinPuWidth;
        RefPicList[] rpl = lc.Sc.Rpl;
        bool available = false;

        for (int i = 0; i < numNeighbour; i++)
        {
            HPtr<Neighbour> n = ctx.Neighbours.H(neighbour[i]);
            if (CheckAvailable(n, ctx.Lc, 0) != 0)
            {
                int maskx = lx + 1;
                HPtr<MvField> mvf = tabMvf + ((n.V.Y >> MIN_PU_LOG2) * minPuWidth + (n.V.X >> MIN_PU_LOG2));
                int poc = rpl[lx].Refs[refIdx].Poc;
                if (((uint)mvf.V.PredFlag & (uint)maskx) != 0 && rpl[lx].Refs[mvf.V.RefIdx[lx]].Poc == poc)
                {
                    available = true;
                    cp[0] = mvf.V.Mv[lx];
                }
                else
                {
                    int ly = lx == 0 ? 1 : 0;
                    int masky = ly + 1;
                    if (((uint)mvf.V.PredFlag & (uint)masky) != 0 && rpl[ly].Refs[mvf.V.RefIdx[ly]].Poc == poc)
                    {
                        available = true;
                        cp[0] = mvf.V.Mv[ly];
                    }
                }
                if (available)
                {
                    VvcRoundMv(cp, amvrShift, amvrShift);
                    return 1;
                }
            }
        }
        return 0;
    }

    /// <summary>8.5.5.8 Derivation process for constructed affine control point motion vector prediction candidates</summary>
    internal static int AffineMvpConst1(NeighbourContext nctx, int lx, sbyte refIdx, int amvrShift, HPtr<Mv> cps, Ptr<int> available)
    {
        Span<int> tl = [B2, B3, A2];
        Span<int> tr = [B1, B0];
        Span<int> bl = [A1, A0];

        available[0] = AffineMvpConstructedCp(nctx, tl.P(), (int)(12UL / 4UL), lx, refIdx, amvrShift, cps);
        available[1] = AffineMvpConstructedCp(nctx, tr.P(), (int)(8UL / 4UL), lx, refIdx, amvrShift, cps + 1);
        available[2] = AffineMvpConstructedCp(nctx, bl.P(), (int)(8UL / 4UL), lx, refIdx, amvrShift, cps + 2);
        return available[0] != 0 && available[1] != 0 ? 1 : 0;
    }

    /// <summary>8.5.5.7 item 7</summary>
    internal static void AffineMvpConst2(int idx, HPtr<Mv> cps, int numCp)
    {
        Mv mv = cps[idx];
        for (int j = 0; j < numCp; j++)
            cps[j] = mv;
    }

    /// <summary>8.5.5.7 Derivation process for luma affine control point motion vector predictors</summary>
    internal static void AffineMvp(VvcLocal lc, int mvpLxFlag, int lx, HPtr<sbyte> refIdx, int amvrShift, int motionModelIdc, HPtr<Mv> cps)
    {
        Span<int> ak = [A0, A1];
        Span<int> bk = [B0, B1, B2];
        int numCp = (int)((uint)motionModelIdc + 1u);
        NeighbourContext nctx = lc.Nctx;
        InlineArray3<int> availableBuf = default;
        Span<int> available = availableBuf;
        int numCands = 0;

        InitNeighbourContext(nctx, lc);
        // Ak
        if (MvpFromNbs(nctx, ak.P(), (int)(8UL / 4UL), lx, refIdx, amvrShift, cps, numCp) != 0)
        {
            if (mvpLxFlag == numCands)
                return;
            numCands++;
        }
        // Bk
        if (MvpFromNbs(nctx, bk.P(), (int)(12UL / 4UL), lx, refIdx, amvrShift, cps, numCp) != 0)
        {
            if (mvpLxFlag == numCands)
                return;
            numCands++;
        }

        // Const1
        if (AffineMvpConst1(nctx, lx, refIdx[lx], amvrShift, cps, available.P()) != 0)
        {
            if (available[2] != 0 || motionModelIdc == MOTION_4_PARAMS_AFFINE)
            {
                if (mvpLxFlag == numCands)
                    return;
                numCands++;
            }
        }

        // Const2
        for (int i = 2; i >= 0; i--)
        {
            if (available[i] != 0)
            {
                if (mvpLxFlag == numCands)
                {
                    AffineMvpConst2(i, cps, numCp);
                    return;
                }
                numCands++;
            }
        }
        if (TemporalLumaMotionVector(lc, refIdx[lx], cps, lx, 1, 0) != 0)
        {
            if (mvpLxFlag == numCands)
            {
                VvcRoundMv(cps, amvrShift, amvrShift);
                for (int i = 1; i < numCp; i++)
                    cps[i] = cps[0];
                return;
            }
            numCands++;
        }

        // Zero Mv
        cps.Clear(numCp);
    }

    internal static void VvcAffineMvp(VvcLocal lc, Ptr<int> mvpLxFlag, int amvrShift, MotionInfo mi)
    {
        CodingUnit cu = lc.Cu;

        mi.NumSbX = cu.CbWidth >> MIN_PU_LOG2;
        mi.NumSbY = cu.CbHeight >> MIN_PU_LOG2;

        VvcSetNeighbourAvailable(lc, cu.X0, cu.Y0, cu.CbWidth, cu.CbHeight);
        if (mi.PredFlag != PF_L1)
            AffineMvp(lc, mvpLxFlag[0], 0, mi.RefIdx.H(), amvrShift, mi.MotionModelIdc, mi.Mv.H());
        if (mi.PredFlag != PF_L0)
            AffineMvp(lc, mvpLxFlag[1], L1, mi.RefIdx.H(), amvrShift, mi.MotionModelIdc, mi.Mv.H(3));
    }

    /// <summary>8.5.2.14 Rounding process for motion vectors</summary>
    internal static void VvcRoundMv(Ptr<Mv> mv, int lshift, int rshift) => VvcRoundMv(ref mv.V, lshift, rshift);

    internal static void VvcRoundMv(ref Mv mv, int lshift, int rshift)
    {
        if (rshift != 0)
        {
            int offset = 1 << rshift - 1;
            mv.X = (mv.X + offset - (mv.X >= 0 ? 1 : 0) >> rshift) * (1 << lshift);
            mv.Y = (mv.Y + offset - (mv.Y >= 0 ? 1 : 0) >> rshift) * (1 << lshift);
        }
        else
        {
            mv.X = mv.X * (1 << lshift);
            mv.Y = mv.Y * (1 << lshift);
        }
    }

    internal static void VvcClipMv(Ptr<Mv> mv) => VvcClipMv(ref mv.V);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void VvcClipMv(ref Mv mv)
    {
        mv.X = Clip(mv.X, MV_MIN, MV_MAX);
        mv.Y = Clip(mv.Y, MV_MIN, MV_MAX);
    }

    internal static void VvcWrapMv(HPtr<Mv> mv)
    {
        mv.V.X = (mv.V.X & (1 << MV_BITS) - 1 ^ 1 << MV_BITS - 1) + MV_MIN;
        mv.V.Y = (mv.V.Y & (1 << MV_BITS) - 1 ^ 1 << MV_BITS - 1) + MV_MIN;
    }

    /// <summary>8.5.2.1 Derivation process for motion vector components and reference indices</summary>
    internal static int IsGreaterMer(VvcFrameCtx fc, int x0, int y0, int x0Br, int y0Br)
    {
        byte plevel = fc.Ps.Sps.Log2ParallelMergeLevel;

        return x0Br >> plevel > x0 >> plevel && y0Br >> plevel > y0 >> plevel ? 1 : 0;
    }

    internal static void UpdateHmvp(HPtr<MvField> hmvp, Ptr<int> numHmvp, HPtr<MvField> mvf, bool ibc)
    {
        int i = 0;
        for (i = 0; i < numHmvp[0]; i++)
        {
            if ((ibc ? CompareL0Mv(mvf, hmvp + i) : CompareMvRefIdx(mvf, hmvp + i)) != 0)
            {
                numHmvp[0]--;
                break;
            }
        }
        if (i == MAX_NUM_HMVP_CANDS)
        {
            numHmvp[0]--;
            i = 0;
        }

        // element by element: overlapping blocks take a slow path of memmove
        var list = hmvp.Span(numHmvp[0] + 1);
        for (; i + 1 < list.Length; i++) list[i] = list[i + 1];
        list[^1] = mvf[0];
        numHmvp[0]++;
    }

    internal static int CompareL0Mv(HPtr<MvField> n, HPtr<MvField> o)
    {
        return SameMv(n.V.Mv[0], o.V.Mv[0]) ? 1 : 0;
    }

    /// <summary>8.5.2.16 Updating process for the history-based motion vector predictor candidate list</summary>
    internal static void VvcUpdateHmvp(VvcLocal lc, MotionInfo mi)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        int minPuWidth = fc.Ps.Pps.MinPuWidth;
        HPtr<MvField> tabMvf = fc.Tab.Mvf;
        EntryPoint ep = lc.Ep;

        if (cu.PredMode == MODE_IBC)
        {
            if (cu.CbWidth * cu.CbHeight <= 16)
                return;
            UpdateHmvp(ep.HmvpIbc.H(), new Ptr<int>(ref ep.NumHmvpIbc), tabMvf + ((cu.Y0 >> MIN_PU_LOG2) * minPuWidth + (cu.X0 >> MIN_PU_LOG2)), true);
        }
        else
        {
            if (IsGreaterMer(fc, cu.X0, cu.Y0, cu.X0 + cu.CbWidth, cu.Y0 + cu.CbHeight) == 0)
                return;
            UpdateHmvp(ep.Hmvp.H(), new Ptr<int>(ref ep.NumHmvp), tabMvf + ((cu.Y0 >> MIN_PU_LOG2) * minPuWidth + (cu.X0 >> MIN_PU_LOG2)), false);
        }
    }

    internal static HPtr<MvField> VvcGetMvf(VvcFrameCtx fc, int x0, int y0)
    {
        int minPuWidth = fc.Ps.Pps.MinPuWidth;
        HPtr<MvField> tabMvf = fc.Tab.Mvf;

        return tabMvf + ((y0 >> MIN_PU_LOG2) * minPuWidth + (x0 >> MIN_PU_LOG2));
    }
}
