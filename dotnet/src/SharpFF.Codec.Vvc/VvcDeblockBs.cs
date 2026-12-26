// Port of libavcodec/vvc/filter.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;

namespace SharpFF.Codec.Vvc;

/// <summary>The tables for the strengths of the edges of one direction, one load away; all with one value per 4x4 samples, except those of coding blocks.</summary>
internal sealed class DeblockTables
{
    public byte[] Bs = [], BsCb = [], BsCr = [], LenP = [], LenQ = [], TbSize = [], Coded = [], CodedCb = [], CodedCr = [], Joint = [];
    /// <summary>One value per smallest coding block.</summary>
    public byte[] Cpm = [], CpmC = [], Pcmf = [], PcmfC = [], Msf = [], Iaf = [];
    public MvField[] Mvf = [];
    /// <summary>Distance to the block on the other side of the edge, and to the next one along the edge.</summary>
    public int Back, Step;
    public int Stride, CbStride, Log2Cb;

    public void Set(VvcFrameCtx fc, int vertical)
    {
        var tab = fc.Tab;
        Bs = tab.Bs[vertical * 3].A!;
        BsCb = tab.Bs[vertical * 3 + 1].A!;
        BsCr = tab.Bs[vertical * 3 + 2].A!;
        LenP = tab.MaxLenP[vertical].A!;
        LenQ = tab.MaxLenQ[vertical].A!;
        TbSize = (vertical != 0 ? tab.TbWidth[0] : tab.TbHeight[0]).A!;
        Coded = tab.TuCodedFlag[0].A!;
        CodedCb = tab.TuCodedFlag[1].A!;
        CodedCr = tab.TuCodedFlag[2].A!;
        Joint = tab.TuJointCbcrResidualFlag.A!;
        Cpm = tab.Cpm[0].A!;
        CpmC = tab.Cpm[1].A!;
        Pcmf = tab.Pcmf[0].A!;
        PcmfC = tab.Pcmf[1].A!;
        Msf = tab.Msf.A!;
        Iaf = tab.Iaf.A!;
        Mvf = tab.Mvf.A!;
        // MIN_PU_LOG2 and MIN_TU_LOG2 are the same
        Stride = fc.Ps.Pps.MinTuWidth;
        CbStride = fc.Ps.Pps.MinCbWidth;
        Log2Cb = fc.Ps.Sps.MinCbLog2SizeY;
        Back = vertical != 0 ? 1 : Stride;
        Step = vertical != 0 ? Stride : 1;
    }
}

internal sealed partial class VvcLocal
{
    /// <summary>For horizontal and vertical edges.</summary>
    public readonly DeblockTables[] Deblock = [new(), new()];
}

internal static partial class Vvc
{
    /// <summary><see cref="BoundaryStrength"/> after a look at the most frequent case, the same motion.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MotionStrength(ref readonly MvField curr, ref readonly MvField neigh, RefPicList[] rpl, RefPicList[] neighRpl) =>
        rpl == neighRpl && curr.PredFlag != 0
        && (curr.PredFlag ^ neigh.PredFlag | curr.RefIdx[0] ^ neigh.RefIdx[0] | curr.RefIdx[1] ^ neigh.RefIdx[1]
            | curr.Mv[0].X ^ neigh.Mv[0].X | curr.Mv[0].Y ^ neigh.Mv[0].Y | curr.Mv[1].X ^ neigh.Mv[1].X | curr.Mv[1].Y ^ neigh.Mv[1].Y) == 0
            ? 0 : BoundaryStrength(in curr, in neigh, rpl, neighRpl);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int BoundaryStrength(ref readonly MvField curr, ref readonly MvField neigh, RefPicList[] rpl, RefPicList[] neighRpl)
    {
        if (curr.PredFlag == PF_PLT)
            return 0;
        if (curr.PredFlag == PF_IBC)
            return Abs(neigh.Mv[0].X - curr.Mv[0].X) >= 8 || Abs(neigh.Mv[0].Y - curr.Mv[0].Y) >= 8 ? 1 : 0;

        if (curr.PredFlag == PF_BI && neigh.PredFlag == PF_BI)
        {
            // same L0 and L1
            if (rpl[0].Refs[curr.RefIdx[0]].Poc == neighRpl[0].Refs[neigh.RefIdx[0]].Poc && rpl[0].Refs[curr.RefIdx[0]].Poc == rpl[1].Refs[curr.RefIdx[1]].Poc && neighRpl[0].Refs[neigh.RefIdx[0]].Poc == neighRpl[1].Refs[neigh.RefIdx[1]].Poc)
            {
                if ((Abs(neigh.Mv[0].X - curr.Mv[0].X) >= 8 || Abs(neigh.Mv[0].Y - curr.Mv[0].Y) >= 8 || Abs(neigh.Mv[1].X - curr.Mv[1].X) >= 8 || Abs(neigh.Mv[1].Y - curr.Mv[1].Y) >= 8) && (Abs(neigh.Mv[1].X - curr.Mv[0].X) >= 8 || Abs(neigh.Mv[1].Y - curr.Mv[0].Y) >= 8 || Abs(neigh.Mv[0].X - curr.Mv[1].X) >= 8 || Abs(neigh.Mv[0].Y - curr.Mv[1].Y) >= 8))
                    return 1;
                else
                    return 0;
            }
            else if (neighRpl[0].Refs[neigh.RefIdx[0]].Poc == rpl[0].Refs[curr.RefIdx[0]].Poc && neighRpl[1].Refs[neigh.RefIdx[1]].Poc == rpl[1].Refs[curr.RefIdx[1]].Poc)
            {
                if (Abs(neigh.Mv[0].X - curr.Mv[0].X) >= 8 || Abs(neigh.Mv[0].Y - curr.Mv[0].Y) >= 8 || Abs(neigh.Mv[1].X - curr.Mv[1].X) >= 8 || Abs(neigh.Mv[1].Y - curr.Mv[1].Y) >= 8)
                    return 1;
                else
                    return 0;
            }
            else if (neighRpl[1].Refs[neigh.RefIdx[1]].Poc == rpl[0].Refs[curr.RefIdx[0]].Poc && neighRpl[0].Refs[neigh.RefIdx[0]].Poc == rpl[1].Refs[curr.RefIdx[1]].Poc)
            {
                if (Abs(neigh.Mv[1].X - curr.Mv[0].X) >= 8 || Abs(neigh.Mv[1].Y - curr.Mv[0].Y) >= 8 || Abs(neigh.Mv[0].X - curr.Mv[1].X) >= 8 || Abs(neigh.Mv[0].Y - curr.Mv[1].Y) >= 8)
                    return 1;
                else
                    return 0;
            }
            else
                return 1;
        }
        else if (curr.PredFlag != PF_BI && neigh.PredFlag != PF_BI)    // 1 MV
        {
            Mv a = default, b = default;
            int refA = 0, refB = 0;

            if ((curr.PredFlag & 1) != 0)
            {
                a = curr.Mv[0];
                refA = rpl[0].Refs[curr.RefIdx[0]].Poc;
            }
            else
            {
                a = curr.Mv[1];
                refA = rpl[1].Refs[curr.RefIdx[1]].Poc;
            }

            if ((neigh.PredFlag & 1) != 0)
            {
                b = neigh.Mv[0];
                refB = neighRpl[0].Refs[neigh.RefIdx[0]].Poc;
            }
            else
            {
                b = neigh.Mv[1];
                refB = neighRpl[1].Refs[neigh.RefIdx[1]].Poc;
            }

            if (refA == refB)
            {
                if (Abs(a.X - b.X) >= 8 || Abs(a.Y - b.Y) >= 8)
                    return 1;
                else
                    return 0;
            }
            else
                return 1;
        }

        return 1;
    }

    /// <summary>Strengths of the edges between the subblocks of a transform block, vvc_deblock_subblock_bs.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DeblockSubblockBs(VvcLocal lc, DeblockTables t, int cb, TransformUnit tu, int vertical)
    {
        var fc = lc.Fc;
        var rpl = lc.Sc.Rpl;
        int pos = vertical != 0 ? tu.X0 : tu.Y0, width = vertical != 0 ? tu.Width : tu.Height, rows = (vertical != 0 ? tu.Height : tu.Width) + 3 >> 2;
        int first = (tu.Y0 >> MIN_TU_LOG2) * t.Stride + (tu.X0 >> MIN_TU_LOG2), back = t.Back, step = t.Step;
        byte[] bs = t.Bs, lenP = t.LenP, lenQ = t.LenQ;
        var mvf = t.Mvf;
        for (int i = 8 - (pos - cb & 7); i < width; i += 8)
        {
            bool isVb = IsVirtualBoundary(fc, pos + i, vertical) != 0;
            // the edge is in front of the block that holds sample i
            int q = first + ((pos + i >> 2) - (pos >> 2)) * back, p = first + ((pos + i - 1 >> 2) - (pos >> 2)) * back;
            byte len = (byte)(i == 4 || i == width - 4 ? 1 : i == 8 || i == width - 8 ? 2 : 3);
            for (int j = 0; j < rows; j++, q += step, p += step)
            {
                bs[q] = isVb ? (byte)0 : (byte)MotionStrength(in mvf[q], in mvf[p], rpl, rpl);
                lenP[q] = len;
                lenQ[q] = len;
            }
        }
    }

    internal static int DeblockIsBoundary(VvcLocal lc, int boundary, int pos, int rs, int vertical)
    {
        VvcFrameCtx fc = lc.Fc;
        H266RawSPS rsps = fc.Ps.Sps.R;
        H266RawPPS rpps = fc.Ps.Pps.R;
        int flag = 0;
        if (boundary != 0 && lc.BoundaryFlags != 0 && (pos & fc.Ps.Sps.CtbSizeY - 1) == 0)
        {
            flag = vertical != 0 ? BOUNDARY_LEFT_SLICE : BOUNDARY_UPPER_SLICE;
            if ((lc.BoundaryFlags & flag) != 0 && rpps.PpsLoopFilterAcrossSlicesEnabledFlag == 0)
                return 0;

            flag = vertical != 0 ? BOUNDARY_LEFT_TILE : BOUNDARY_UPPER_TILE;
            if ((lc.BoundaryFlags & flag) != 0 && rpps.PpsLoopFilterAcrossTilesEnabledFlag == 0)
                return 0;

            flag = vertical != 0 ? BOUNDARY_LEFT_SUBPIC : BOUNDARY_UPPER_SUBPIC;
            if ((lc.BoundaryFlags & flag) != 0)
            {
                int qRs = rs - (vertical != 0 ? 1 : fc.Ps.Pps.CtbWidth);
                SliceContext qSlice = lc.Fc.Slices[lc.Fc.Tab.SliceIdx[qRs]];

                if (rsps.SpsLoopFilterAcrossSubpicEnabledFlag[qSlice.Sh.R.CurrSubpicIdx] == 0 || rsps.SpsLoopFilterAcrossSubpicEnabledFlag[lc.Sc.Sh.R.CurrSubpicIdx] == 0)
                    return 0;
            }
        }
        return boundary;
    }

    /// <summary>Boundary strengths and maximum filter lengths of one luma edge, deblock_bs_luma and derive_max_filter_length_luma.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DeblockBsLumaEdge(VvcLocal lc, DeblockTables t, CodingUnit cu, TransformUnit tu, bool isVb, bool hasSb, int vertical)
    {
        bool v = vertical != 0;
        int x0 = tu.X0, y0 = tu.Y0, n = (v ? tu.Height : tu.Width) + 3 >> 2, sizeQ = v ? tu.Width : tu.Height;
        var rpl = lc.Sc.Rpl;
        var rplP = (lc.BoundaryFlags & (v ? BOUNDARY_LEFT_SLICE : BOUNDARY_UPPER_SLICE)) != 0 ? VvcGetRefList(lc.Fc, lc.Fc.Ref, x0 - vertical, y0 - (vertical ^ 1)) : rpl;
        int q = (y0 >> MIN_TU_LOG2) * t.Stride + (x0 >> MIN_TU_LOG2), step = t.Step, back = t.Back, log2Cb = t.Log2Cb - MIN_TU_LOG2;
        // of the block on the other side, in units of 4 samples and then of coding blocks
        int along = (v ? y0 : x0) >> 2, across = (v ? x0 : y0) - 1 >> t.Log2Cb, cbStep = v ? t.CbStride : 1;
        across *= v ? 1 : t.CbStride;
        int offToCb = v ? cu.X0 - x0 : cu.Y0 - y0, predQ = cu.PredMode;
        bool intraQ = predQ == MODE_INTRA, codedQ = tu.CodedFlag[0] != 0, bdpcmQ = cu.BdpcmFlag[0] != 0;
        // not aligned to 8 or without subblocks
        bool inside = offToCb != 0 && ((offToCb & 7) != 0 || !hasSb);
        int maxQ = sizeQ <= 4 ? 1 : sizeQ >= 32 ? 7 : 3, limitQ = hasSb ? 5 : 7;
        byte[] cpm = t.Cpm, tbSize = t.TbSize;
        for (int i = 0; i < n; i++, q += step)
        {
            int p = q - back, cbP = across + (along + i >> log2Cb) * cbStep, bs = 0;
            if (!isVb && !(bdpcmQ && t.Pcmf[cbP] != 0))
            {
                ref MvField mvP = ref t.Mvf[p], mvQ = ref t.Mvf[q];
                int predP = cpm[cbP];
                if (predP == MODE_INTRA || intraQ || (mvP.CiipFlag | mvQ.CiipFlag) != 0) bs = 2;
                else if (codedQ || t.Coded[p] != 0) bs = 1;
                else if (inside) bs = 0;
                else if (predP != predQ) bs = 1;
                else bs = MotionStrength(in mvQ, in mvP, rpl, rplP);
            }
            t.Bs[q] = (byte)bs;
            int sizeP = tbSize[p], maxP = 1, max = 1;
            if (sizeP > 4 && sizeQ > 4) (maxP, max) = (sizeP >= 32 ? 7 : 3, maxQ);
            if ((t.Msf[cbP] | t.Iaf[cbP]) != 0) maxP = Math.Min(5, maxP);
            t.LenP[q] = (byte)maxP;
            t.LenQ[q] = (byte)Math.Min(limitQ, max);
        }
    }

    /// <summary>Boundary strengths of one edge of both chroma planes, deblock_bs_chroma.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DeblockBsChromaEdge(DeblockTables t, int x0, int y0, int size, CodingUnit cu, TransformUnit tu, bool isVb, int vertical)
    {
        bool v = vertical != 0, intraQ = cu.PredMode == MODE_INTRA, bdpcmQ = cu.BdpcmFlag[1] != 0;
        int start = -(v ? y0 : x0) & 3, codedCb = tu.CodedFlag[1] | tu.JointCbcrResidualFlag, codedCr = tu.CodedFlag[2] | tu.JointCbcrResidualFlag;
        int along = (v ? y0 : x0) + start >> 2, across = (v ? x0 : y0) - 1 >> t.Log2Cb, cbStep = v ? t.CbStride : 1, log2Cb = t.Log2Cb - MIN_TU_LOG2;
        across *= v ? 1 : t.CbStride;
        int back = t.Back, step = t.Step, q = ((v ? x0 : y0) >> 2) * back + along * step;
        for (int i = start; i < size; i += 4, along++, q += step)
        {
            int p = q - back, cbP = across + (along >> log2Cb) * cbStep, cb = 0, cr = 0;
            if (!isVb && !(bdpcmQ && t.PcmfC[cbP] != 0))
            {
                if (intraQ || t.CpmC[cbP] == MODE_INTRA || (t.Mvf[p].CiipFlag | t.Mvf[q].CiipFlag) != 0) cb = cr = 2;
                else
                {
                    int joint = t.Joint[p];
                    cb = (t.CodedCb[p] | codedCb | joint) != 0 ? 1 : 0;
                    cr = (t.CodedCr[p] | codedCr | joint) != 0 ? 1 : 0;
                }
            }
            t.BsCb[q] = (byte)cb;
            t.BsCr[q] = (byte)cr;
        }
    }

    internal static void VvcDeblockBs(VvcLocal lc, int rx, int ry, int rs)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        VvcDecodeNeighbour(lc, rx << sps.CtbLog2SizeY, ry << sps.CtbLog2SizeY, rx, ry, rs);
        DeblockTables[] tables = lc.Deblock;
        for (int vertical = 0; vertical < tables.Length; vertical++) tables[vertical].Set(fc, vertical);
        bool vbs = sps.R.SpsVirtualBoundariesEnabledFlag != 0;
        int maskH = (CHROMA_GRID << sps.Vshift[1]) - 1, maskV = (CHROMA_GRID << sps.Hshift[1]) - 1;
        for (CodingUnit cu = fc.Tab.Units[rs].Head; cu != null!; cu = cu.Next)
        {
            bool subblocks = cu.PredMode != MODE_INTRA && (cu.Pu.MergeSubblockFlag != 0 || cu.Pu.InterAffineFlag != 0);
            for (TransformUnit tu = cu.Tus.Head; tu != null!; tu = tu.Next)
            {
                for (int vertical = 0; vertical < tables.Length; vertical++)
                {
                    var t = tables[vertical];
                    if (tu.Avail[0])
                    {
                        int pos = vertical != 0 ? tu.X0 : tu.Y0;
                        bool hasSb = subblocks && (vertical != 0 ? cu.CbWidth : cu.CbHeight) > 8;
                        if (pos > 0 && (pos & LUMA_GRID - 1) == 0 && DeblockIsBoundary(lc, 1, pos, rs, vertical) != 0)
                            DeblockBsLumaEdge(lc, t, cu, tu, vbs && IsVirtualBoundary(fc, pos, vertical) != 0, hasSb, vertical);
                        if (hasSb) DeblockSubblockBs(lc, t, vertical != 0 ? cu.X0 : cu.Y0, tu, vertical);
                    }
                    if (tu.Avail[1])
                    {
                        bool whole = cu.IspSplitType != ISP_NO_SPLIT && cu.TreeType == SINGLE_TREE;
                        int x0 = whole ? cu.X0 : tu.X0, y0 = whole ? cu.Y0 : tu.Y0, pos = vertical != 0 ? x0 : y0;
                        if (pos > 0 && (pos & (vertical != 0 ? maskV : maskH)) == 0 && DeblockIsBoundary(lc, 1, pos, rs, vertical) != 0)
                            DeblockBsChromaEdge(t, x0, y0, vertical != 0 ? whole ? cu.CbHeight : tu.Height : whole ? cu.CbWidth : tu.Width, cu, tu, vbs && IsVirtualBoundary(fc, pos, vertical) != 0, vertical);
                    }
                }
            }
        }
    }
}
