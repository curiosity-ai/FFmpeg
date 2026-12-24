// Port of libavcodec/vvc/filter.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using FFmpeg.Codec.CPort;
using FFmpeg.Util;
using static FFmpeg.Codec.CPort.Lib;
using static FFmpeg.Codec.CPort.MpvConst;

namespace FFmpeg.Codec.Vvc;

internal static partial class Vvc
{
    internal static int GetVirtualBoundary(VvcFrameCtx fc, int ctuPos, int vertical)
    {
        VvcSps sps = fc.Ps.Sps;
        VvcPh ph = fc.Ps.Ph;
        HPtr<ushort> vbs = (vertical != 0 ? ph.VbPosX.H() : ph.VbPosY.H());
        byte nbVbs = (byte)(vertical != 0 ? ph.NumVerVbs : ph.NumHorVbs);
        int pos = ctuPos << sps.CtbLog2SizeY;

        if (sps.R.SpsVirtualBoundariesEnabledFlag != 0)
        {
            for (int i = 0; i < nbVbs; i++)
            {
                int o = vbs[i] - pos;
                if (o >= 0 && o < sps.CtbSizeY)
                    return vbs[i];
            }
        }
        return 0;
    }

    internal static int IsVirtualBoundary(VvcFrameCtx fc, int pos, int vertical)
    {
        return GetVirtualBoundary(fc, pos >> fc.Ps.Sps.CtbLog2SizeY, vertical) == pos ? 1 : 0;
    }

    internal static int GetQPc(VvcFrameCtx fc, int x0, int y0, int chroma)
    {
        int x = x0 >> MIN_TU_LOG2;
        int y = y0 >> MIN_TU_LOG2;
        int minTuWidth = fc.Ps.Pps.MinTuWidth;
        return (sbyte)fc.Tab.Qp[chroma][x + y * minTuWidth];
    }

    internal static void CopyVert(HPtr<byte> dst, HPtr<byte> src, int pixelShift, int height, int dstStride, int srcStride)
    {
        CopyCtb(dst, src, 1 << pixelShift, height, dstStride, srcStride);
    }

    internal static int CtbInPicture(VvcPps pps, int rx, int ry)
    {
        return (uint)rx < (uint)pps.CtbWidth && (uint)ry < (uint)pps.CtbHeight ? 1 : 0;
    }

    internal static int SaoReadsBorder(VvcFrameCtx fc, int rx, int ry, int cIdx, uint directions)
    {
        if (CtbInPicture(fc.Ps.Pps, rx, ry) != 0)
        {
            SaoParams sao = fc.Tab.Sao[ry * fc.Ps.Pps.CtbWidth + rx];
            return sao.TypeIdx[cIdx] == SAO_EDGE && (directions & 1u << sao.EoClass[cIdx]) != 0 ? 1 : 0;
        }
        return 0;
    }

    internal static void CopyCtbToHv(VvcFrameCtx fc, HPtr<byte> src, int srcStride, int x, int y, int width, int height, int cIdx, int rx, int ry, int top)
    {
        int ps = fc.Ps.Sps.PixelShift;
        int w = fc.Ps.Pps.Width >> fc.Ps.Sps.Hshift[cIdx];
        int h = fc.Ps.Pps.Height >> fc.Ps.Sps.Vshift[cIdx];

        int consumerRow = top != 0 ? ry - 1 : ry + 1;
        uint diagonals = 1u << SAO_EO_135D | 1u << SAO_EO_45D;
        uint rowDirections = diagonals | 1u << SAO_EO_VERT;
        uint colDirections = diagonals | 1u << SAO_EO_HORIZ;

        if (SaoReadsBorder(fc, rx, consumerRow, cIdx, rowDirections) != 0 || SaoReadsBorder(fc, rx - 1, consumerRow, cIdx, diagonals) != 0 || SaoReadsBorder(fc, rx + 1, consumerRow, cIdx, diagonals) != 0)
        {
            int index = (2 * ry + (top == 0 ? 1 : 0)) * w + x;
            HPtr<byte> row = (top != 0 ? src : src + (srcStride * (height - 1)));

            (fc.Tab.SaoPixelBufferH[cIdx] + (index << ps)).CopyFrom(row, width << ps);
        }

        if (top == 0)
        {
            if (SaoReadsBorder(fc, rx - 1, ry, cIdx, colDirections) != 0)
                CopyVert(fc.Tab.SaoPixelBufferV[cIdx] + ((2 * rx * h + y << ps)), src, ps, height, 1 << ps, srcStride);
            if (SaoReadsBorder(fc, rx + 1, ry, cIdx, colDirections) != 0)
                CopyVert(fc.Tab.SaoPixelBufferV[cIdx] + (((2 * rx + 1) * h + y << ps)), src + ((width - 1 << ps)), ps, height, 1 << ps, srcStride);
        }
    }

    internal static void SaoCopyCtbToHv(VvcLocal lc, int rx, int ry, int top)
    {
        VvcFrameCtx fc = lc.Fc;
        int ctbSizeY = fc.Ps.Sps.CtbSizeY;
        int x0 = rx << fc.Ps.Sps.CtbLog2SizeY;
        int y0 = ry << fc.Ps.Sps.CtbLog2SizeY;

        for (int cIdx = 0; cIdx < (fc.Ps.Sps.R.SpsChromaFormatIdc != 0 ? 3 : 1); cIdx++)
        {
            int x = x0 >> fc.Ps.Sps.Hshift[cIdx];
            int y = y0 >> fc.Ps.Sps.Vshift[cIdx];
            int srcStride = fc.Frame.Linesize[cIdx];
            int ctbSizeH = ctbSizeY >> fc.Ps.Sps.Hshift[cIdx];
            int ctbSizeV = ctbSizeY >> fc.Ps.Sps.Vshift[cIdx];
            int width = Min(ctbSizeH, (fc.Ps.Pps.Width >> fc.Ps.Sps.Hshift[cIdx]) - x);
            int height = Min(ctbSizeV, (fc.Ps.Pps.Height >> fc.Ps.Sps.Vshift[cIdx]) - y);
            HPtr<byte> src = fc.Frame.Data[cIdx] + ((y0 >> fc.Ps.Sps.Vshift[cIdx]) * fc.Frame.Linesize[cIdx] + (x0 >> fc.Ps.Sps.Hshift[cIdx] << fc.Ps.Sps.PixelShift));
            if ((fc.SaoMask & 1 << cIdx) == 0)
                continue;

            CopyCtbToHv(fc, src, srcStride, x, y, width, height, cIdx, rx, ry, top);
        }
    }

    internal static void VvcSaoCopyCtbToHv(VvcLocal lc, int rx, int ry, int lastRow)
    {
        if (ry != 0)
            SaoCopyCtbToHv(lc, rx, ry - 1, 0);

        SaoCopyCtbToHv(lc, rx, ry, 1);

        if (lastRow != 0)
            SaoCopyCtbToHv(lc, rx, ry, 0);
    }

    internal static int SaoCanCrossSlices(VvcFrameCtx fc, int rx, int ry, int dx, int dy)
    {
        byte lfase = fc.Ps.Pps.R.PpsLoopFilterAcrossSlicesEnabledFlag;

        return lfase != 0 || fc.Tab.SliceIdx[ry * fc.Ps.Pps.CtbWidth + rx] == fc.Tab.SliceIdx[(ry + dy) * fc.Ps.Pps.CtbWidth + (rx + dx)] ? 1 : 0;
    }

    internal static void SaoGetEdges(Ptr<byte> vertEdge, Ptr<byte> horizEdge, Ptr<byte> diagEdge, Ptr<int> restore, VvcLocal lc, Ptr<int> edges, int rx, int ry)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        H266RawSPS rsps = sps.R;
        VvcPps pps = fc.Ps.Pps;
        int subpicIdx = lc.Sc.Sh.R.CurrSubpicIdx;
        byte lfase = fc.Ps.Pps.R.PpsLoopFilterAcrossSlicesEnabledFlag;
        byte noTileFilter = (byte)(pps.R.NumTilesInPic > 1 && pps.R.PpsLoopFilterAcrossTilesEnabledFlag == 0 ? 1 : 0);
        byte noSubpicFilter = (byte)(rsps.SpsNumSubpicsMinus1 != 0 && rsps.SpsLoopFilterAcrossSubpicEnabledFlag[subpicIdx] == 0 ? 1 : 0);
        InlineArray4<byte> lfEdgeBuf = default;
        Span<byte> lfEdge = lfEdgeBuf;

        restore[0] = noSubpicFilter != 0 || noTileFilter != 0 || lfase == 0 || rsps.SpsVirtualBoundariesEnabledFlag != 0 ? 1 : 0;

        if (restore[0] == 0)
            return;

        if (edges[0] == 0)
        {
            lfEdge[0] = (byte)(noTileFilter != 0 && pps.CtbToColBd[rx] == rx ? 1 : 0);
            lfEdge[0] |= (byte)(noSubpicFilter != 0 && rsps.SpsSubpicCtuTopLeftX[subpicIdx] == rx ? 1 : 0);
            lfEdge[0] |= (byte)IsVirtualBoundary(fc, rx << sps.CtbLog2SizeY, 1);
            vertEdge[0] = (byte)(SaoCanCrossSlices(fc, rx, ry, -1, 0) == 0 || lfEdge[0] != 0 ? 1 : 0);
        }
        if (edges[2] == 0)
        {
            lfEdge[2] = (byte)(noTileFilter != 0 && pps.CtbToColBd[rx] != pps.CtbToColBd[rx + 1] ? 1 : 0);
            lfEdge[2] |= (byte)(noSubpicFilter != 0 && rsps.SpsSubpicCtuTopLeftX[subpicIdx] + rsps.SpsSubpicWidthMinus1[subpicIdx] == rx ? 1 : 0);
            lfEdge[2] |= (byte)IsVirtualBoundary(fc, rx + 1 << sps.CtbLog2SizeY, 1);
            vertEdge[1] = (byte)(SaoCanCrossSlices(fc, rx, ry, 1, 0) == 0 || lfEdge[2] != 0 ? 1 : 0);
        }
        if (edges[1] == 0)
        {
            lfEdge[1] = (byte)(noTileFilter != 0 && pps.CtbToRowBd[ry] == ry ? 1 : 0);
            lfEdge[1] |= (byte)(noSubpicFilter != 0 && rsps.SpsSubpicCtuTopLeftY[subpicIdx] == ry ? 1 : 0);
            lfEdge[1] |= (byte)IsVirtualBoundary(fc, ry << sps.CtbLog2SizeY, 0);
            horizEdge[0] = (byte)(SaoCanCrossSlices(fc, rx, ry, 0, -1) == 0 || lfEdge[1] != 0 ? 1 : 0);
        }
        if (edges[3] == 0)
        {
            lfEdge[3] = (byte)(noTileFilter != 0 && pps.CtbToRowBd[ry] != pps.CtbToRowBd[ry + 1] ? 1 : 0);
            lfEdge[3] |= (byte)(noSubpicFilter != 0 && rsps.SpsSubpicCtuTopLeftY[subpicIdx] + rsps.SpsSubpicHeightMinus1[subpicIdx] == ry ? 1 : 0);
            lfEdge[3] |= (byte)IsVirtualBoundary(fc, ry + 1 << sps.CtbLog2SizeY, 0);
            horizEdge[1] = (byte)(SaoCanCrossSlices(fc, rx, ry, 0, 1) == 0 || lfEdge[3] != 0 ? 1 : 0);
        }

        if (edges[0] == 0 && edges[1] == 0)
            diagEdge[0] = (byte)(SaoCanCrossSlices(fc, rx, ry, -1, -1) == 0 || lfEdge[0] != 0 || lfEdge[1] != 0 ? 1 : 0);

        if (edges[1] == 0 && edges[2] == 0)
            diagEdge[1] = (byte)(SaoCanCrossSlices(fc, rx, ry, 1, -1) == 0 || lfEdge[2] != 0 || lfEdge[1] != 0 ? 1 : 0);

        if (edges[2] == 0 && edges[3] == 0)
            diagEdge[2] = (byte)(SaoCanCrossSlices(fc, rx, ry, 1, 1) == 0 || lfEdge[2] != 0 || lfEdge[3] != 0 ? 1 : 0);

        if (edges[0] == 0 && edges[3] == 0)
            diagEdge[3] = (byte)(SaoCanCrossSlices(fc, rx, ry, -1, 1) == 0 || lfEdge[0] != 0 || lfEdge[3] != 0 ? 1 : 0);
    }

    internal static void SaoCopyHor(HPtr<byte> dst, HPtr<byte> src, int width, Ptr<int> edges, int ps, int corners)
    {
        int left = corners != 0 && edges[0] == 0 ? 1 : 0;
        bool right = corners != 0 && edges[2] == 0;
        int pos = 0;

        src -= (left << ps);
        dst -= (left << ps);

        if (left != 0)
        {
            CopyPixel(dst, src, ps);
            pos += 1 << ps;
        }
        (dst + pos).CopyFrom(src + pos, width << ps);
        if (right)
        {
            pos += width << ps;
            CopyPixel(dst + pos, src + pos, ps);
        }
    }

    internal static void SaoExtendsEdges(HPtr<byte> dst, int dstStride, HPtr<byte> src, int srcStride, int width, int height, VvcFrameCtx fc, int x0, int y0, int rx, int ry, Ptr<int> edges, int cIdx, int direction)
    {
        HPtr<byte> saoH = fc.Tab.SaoPixelBufferH[cIdx];
        HPtr<byte> saoV = fc.Tab.SaoPixelBufferV[cIdx];
        int x = x0 >> fc.Ps.Sps.Hshift[cIdx];
        int y = y0 >> fc.Ps.Sps.Vshift[cIdx];
        int w = fc.Ps.Pps.Width >> fc.Ps.Sps.Hshift[cIdx];
        int h = fc.Ps.Pps.Height >> fc.Ps.Sps.Vshift[cIdx];
        int ps = fc.Ps.Sps.PixelShift;

        int corners = direction == SAO_EO_135D || direction == SAO_EO_45D ? 1 : 0;

        if (direction != SAO_EO_HORIZ)
        {
            if (edges[1] == 0)
                SaoCopyHor(dst - dstStride, saoH + (((2 * ry - 1) * w + x << ps)), width, edges, ps, corners);
            if (edges[3] == 0)
                SaoCopyHor(dst + height * dstStride, saoH + (((2 * ry + 2) * w + x << ps)), width, edges, ps, corners);
        }

        if (direction != SAO_EO_VERT)
        {
            if (edges[0] == 0)
                CopyVert(dst + -((1 << ps)), saoV + (((2 * rx - 1) * h + y << ps)), ps, height, dstStride, 1 << ps);
            if (edges[2] == 0)
                CopyVert(dst + (width << ps), saoV + (((2 * rx + 2) * h + y << ps)), ps, height, dstStride, 1 << ps);
        }

        CopyCtb(dst, src, width << ps, height, dstStride, srcStride);
    }

    internal static void SaoRestoreVb(HPtr<byte> dst, int dstStride, HPtr<byte> src, int srcStride, int width, int height, int vbPos, int ps, int vertical)
    {
        int w = 2;
        int h = vertical != 0 ? height : width;
        int dx = vbPos - 1;
        int dy = 0;

        if (vertical == 0)
        {
            (w, h) = (h, w);
            (dx, dy) = (dy, dx);
        }
        dst += dy * dstStride + (dx << ps);
        src += dy * srcStride + (dx << ps);

        CopyCtb(dst, src, w << ps, h, dstStride, srcStride);
    }

    internal static void VvcSaoFilter(VvcLocal lc, int x0, int y0)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        int rx = x0 >> sps.CtbLog2SizeY;
        int ry = y0 >> sps.CtbLog2SizeY;
        Span<int> edges = [rx == 0 ? 1 : 0, ry == 0 ? 1 : 0, rx == fc.Ps.Pps.CtbWidth - 1 ? 1 : 0, ry == fc.Ps.Pps.CtbHeight - 1 ? 1 : 0];
        SaoParams sao = fc.Tab.Sao[ry * fc.Ps.Pps.CtbWidth + rx];
        // flags indicating unfilterable edges
        InlineArray2<byte> vertEdgeBuf = default;
        Span<byte> vertEdge = vertEdgeBuf;
        InlineArray2<byte> horizEdgeBuf = default;
        Span<byte> horizEdge = horizEdgeBuf;
        InlineArray4<byte> diagEdgeBuf = default;
        Span<byte> diagEdge = diagEdgeBuf;
        int restore = 0, vbX = 0, vbY = 0;

        if (sps.R.SpsVirtualBoundariesEnabledFlag != 0)
        {
            vbX = GetVirtualBoundary(fc, rx, 1);
            vbY = GetVirtualBoundary(fc, ry, 0);
        }

        SaoGetEdges(vertEdge.P(), horizEdge.P(), diagEdge.P(), new Ptr<int>(ref restore), lc, edges.P(), rx, ry);

        for (int cIdx = 0; cIdx < (sps.R.SpsChromaFormatIdc != 0 ? 3 : 1); cIdx++)
        {
            int srcStride = fc.Frame.Linesize[cIdx];
            HPtr<byte> src = fc.Frame.Data[cIdx] + ((y0 >> fc.Ps.Sps.Vshift[cIdx]) * fc.Frame.Linesize[cIdx] + (x0 >> fc.Ps.Sps.Hshift[cIdx] << fc.Ps.Sps.PixelShift));
            int hs = sps.Hshift[cIdx];
            int vs = sps.Vshift[cIdx];
            int ps = sps.PixelShift;
            int width = Min(sps.CtbSizeY, fc.Ps.Pps.Width - x0) >> hs;
            int height = Min(sps.CtbSizeY, fc.Ps.Pps.Height - y0) >> vs;
            int tab = VvcSaoFilterSaoTab[(Align(width, 8) >> 3) - 1];
            int saoEoClass = sao.EoClass[cIdx];

            if ((fc.SaoMask & 1 << cIdx) == 0)
                continue;

            switch (sao.TypeIdx[cIdx])
            {
                case SAO_BAND:
                    fc.Vvcdsp.Sao.BandFilter(tab, src, src, srcStride, srcStride, sao.OffsetVal.H(cIdx * 5), sao.BandPosition[cIdx], width, height);
                    break;
                case SAO_EDGE:
                    {
                        int dstStride = 2 * MAX_PB_SIZE + 64;
                        HPtr<byte> dst = lc.Sao.Buffer.H(dstStride + 64);

                        SaoExtendsEdges(dst, dstStride, src, srcStride, width, height, fc, x0, y0, rx, ry, edges.P(), cIdx, saoEoClass);

                        fc.Vvcdsp.Sao.EdgeFilter(tab, src, dst, srcStride, sao.OffsetVal.H(cIdx * 5), sao.EoClass[cIdx], width, height);
                        fc.Vvcdsp.Sao.EdgeRestore(restore, src, dst, srcStride, dstStride, sao, edges.P(), width, height, cIdx, vertEdge.P(), horizEdge.P(), diagEdge.P());

                        if (vbX > x0 && saoEoClass != SAO_EO_VERT)
                            SaoRestoreVb(src, srcStride, dst, dstStride, width, height, vbX - x0 >> hs, ps, 1);
                        if (vbY > y0 && saoEoClass != SAO_EO_HORIZ)
                            SaoRestoreVb(src, srcStride, dst, dstStride, width, height, vbY - y0 >> vs, ps, 0);

                        break;
                    }
            }
        }
    }

    internal static int BoundaryStrength(VvcLocal lc, ref readonly MvField curr, ref readonly MvField neigh, RefPicList[] neighRpl)
    {
        RefPicList[] rpl = lc.Sc.Rpl;

        if (curr.PredFlag == PF_PLT)
            return 0;
        if (rpl == neighRpl && curr.PredFlag == neigh.PredFlag && curr.PredFlag != 0 && curr.RefIdx[0] == neigh.RefIdx[0] && curr.RefIdx[1] == neigh.RefIdx[1] &&
            SameMv(curr.Mv[0], neigh.Mv[0]) && SameMv(curr.Mv[1], neigh.Mv[1]))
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

    internal static void VvcDeblockSubblockBs(VvcLocal lc, int cb, int x0, int y0, int width, int height, int vertical)
    {
        VvcFrameCtx fc = lc.Fc;
        HPtr<MvField> tabMvf = fc.Tab.Mvf;
        RefPicList[] rpl = lc.Sc.Rpl;
        int stridea = fc.Ps.Pps.MinPuWidth;
        int strideb = 1;
        int log2MinPuSize = MIN_PU_LOG2;

        if (vertical == 0)
        {
            (x0, y0) = (y0, x0);
            (width, height) = (height, width);
            (stridea, strideb) = (strideb, stridea);
        }

        // bs for TU internal vertical PU boundaries
        for (int i = 8 - (x0 - cb) % 8; i < width; i += 8)
        {
            int isVb = IsVirtualBoundary(fc, x0 + i, vertical);
            int xpPu = x0 + i - 1 >> log2MinPuSize;
            int xqPu = x0 + i >> log2MinPuSize;

            for (int j = 0; j < height; j += 4)
            {
                int yPu = y0 + j >> log2MinPuSize;
                HPtr<MvField> mvfP = tabMvf + (yPu * stridea + xpPu * strideb);
                HPtr<MvField> mvfQ = tabMvf + (yPu * stridea + xqPu * strideb);
                int bs = isVb != 0 ? 0 : BoundaryStrength(lc, ref mvfQ.V, ref mvfP.V, rpl);
                int x = x0 + i;
                int y = y0 + j;
                byte maxLenP = 0, maxLenQ = 0;

                if (vertical == 0)
                    (x, y) = (y, x);

                fc.Tab.Bs[vertical * 3][(y >> MIN_TU_LOG2) * fc.Ps.Pps.MinTuWidth + (x >> MIN_TU_LOG2)] = (byte)bs;

                if (i == 4 || i == width - 4)
                    maxLenP = maxLenQ = 1;
                else if (i == 8 || i == width - 8)
                    maxLenP = maxLenQ = 2;
                else
                    maxLenP = maxLenQ = 3;

                fc.Tab.MaxLenP[vertical][(y >> MIN_TU_LOG2) * fc.Ps.Pps.MinTuWidth + (x >> MIN_TU_LOG2)] = maxLenP;
                fc.Tab.MaxLenQ[vertical][(y >> MIN_TU_LOG2) * fc.Ps.Pps.MinTuWidth + (x >> MIN_TU_LOG2)] = maxLenQ;
            }
        }
    }

    internal static int DeblockBsCommon(VvcFrameCtx fc, CodingUnit cu, HPtr<MvField> mvfP, HPtr<MvField> mvfQ, int chType, int cbP, int predModeP)
    {
        if (fc.Tab.Pcmf[chType][cbP] != 0 && cu.BdpcmFlag[chType] != 0)
            return 0;

        if (predModeP == MODE_INTRA || cu.PredMode == MODE_INTRA || mvfP.V.CiipFlag != 0 || mvfQ.V.CiipFlag != 0)
            return 2;

        return -1;
    }

    internal static int DeblockIsBoundary(VvcLocal lc, int boundary, int pos, int rs, int vertical)
    {
        VvcFrameCtx fc = lc.Fc;
        H266RawSPS rsps = fc.Ps.Sps.R;
        H266RawPPS rpps = fc.Ps.Pps.R;
        int flag = 0;
        if (boundary != 0 && pos % fc.Ps.Sps.CtbSizeY == 0)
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

    internal static void VvcDeblockBsLuma(VvcLocal lc, int x0, int y0, int width, int height, CodingUnit cu, TransformUnit tu, int rs, int vertical)
    {
        VvcFrameCtx fc = lc.Fc;
        PredictionUnit pu = cu.Pu;
        int mask = LUMA_GRID - 1;
        int pos = vertical != 0 ? x0 : y0;
        int cb = vertical != 0 ? cu.X0 : cu.Y0;
        bool isIntra = cu.PredMode == MODE_INTRA;
        int cbSize = vertical != 0 ? cu.CbWidth : cu.CbHeight;
        int hasSb = !isIntra && (pu.MergeSubblockFlag != 0 || pu.InterAffineFlag != 0) && cbSize > 8 ? 1 : 0;

        if (DeblockIsBoundary(lc, pos > 0 && (pos & mask) == 0 ? 1 : 0, pos, rs, vertical) != 0)
        {
            BsLumaEdge(lc, x0, y0, width, height, cu, tu, vertical != 0, IsVirtualBoundary(fc, pos, vertical) != 0, cb - pos, hasSb != 0);
        }

        if (hasSb != 0)
            VvcDeblockSubblockBs(lc, cb, x0, y0, width, height, vertical);
    }

    /// <summary>Boundary strengths and maximum filter lengths of one luma edge, deblock_bs_luma and derive_max_filter_length_luma.</summary>
    private static void BsLumaEdge(VvcLocal lc, int x0, int y0, int width, int height, CodingUnit cu, TransformUnit tu, bool vertical, bool isVb, int offToCb, bool hasSb)
    {
        var fc = lc.Fc;
        var tab = fc.Tab;
        var pps = fc.Ps.Pps;
        int v = vertical ? 1 : 0, dx = 1 - v, log2Cb = fc.Ps.Sps.MinCbLog2SizeY, cbW = pps.MinCbWidth, tuW = pps.MinTuWidth, puW = pps.MinPuWidth;
        int n = ((vertical ? height : width) + 3) >> 2, sizeQ = vertical ? width : height;
        var rplP = (lc.BoundaryFlags & (vertical ? BOUNDARY_LEFT_SLICE : BOUNDARY_UPPER_SLICE)) != 0 ? VvcGetRefList(fc, fc.Ref, x0 - v, y0 - dx) : lc.Sc.Rpl;
        // in units of 4 samples, which are those of the transform and the prediction units
        int xq = x0 >> 2, yq = y0 >> 2, q = yq * tuW + xq, step = vertical ? tuW : 1, back = vertical ? 1 : tuW;
        int pq = yq * puW + xq, pStep = vertical ? puW : 1, pBack = vertical ? 1 : puW;
        HPtr<byte> bsTab = tab.Bs[v * 3], lenP = tab.MaxLenP[v], lenQ = tab.MaxLenQ[v], tbSize = vertical ? tab.TbWidth[0] : tab.TbHeight[0];
        HPtr<byte> cpm = tab.Cpm[0], pcmf = tab.Pcmf[0], coded = tab.TuCodedFlag[0], msf = tab.Msf, iaf = tab.Iaf;
        var mvf = tab.Mvf;
        bool intraQ = cu.PredMode == MODE_INTRA, codedQ = tu.CodedFlag[0] != 0, bdpcmQ = cu.BdpcmFlag[0] != 0;
        bool inside = offToCb != 0 && (offToCb % 8 != 0 || !hasSb);
        int maxQ = sizeQ <= 4 ? 1 : sizeQ >= 32 ? 7 : 3;
        for (int i = 0; i < n; i++, q += step, pq += pStep)
        {
            int p = q - back, cbP = ((vertical ? y0 + 4 * i : y0 - 1) >> log2Cb) * cbW + ((vertical ? x0 - 1 : x0 + 4 * i) >> log2Cb);
            int bs = 0;
            if (!isVb && !(bdpcmQ && pcmf[cbP] != 0))
            {
                ref MvField mvP = ref mvf[pq - pBack], mvQ = ref mvf[pq];
                int predP = cpm[cbP];
                if (predP == MODE_INTRA || intraQ || mvP.CiipFlag != 0 || mvQ.CiipFlag != 0) bs = 2;
                else if (codedQ || coded[p] != 0) bs = 1;
                else if (inside) bs = 0; // not aligned to 8 or without subblocks
                else if (predP != cu.PredMode) bs = 1;
                else bs = BoundaryStrength(lc, ref mvQ, ref mvP, rplP);
            }
            bsTab[q] = (byte)bs;
            int sizeP = tbSize[p], maxP = 1, max = 1;
            if (sizeP > 4 && sizeQ > 4) (maxP, max) = (sizeP >= 32 ? 7 : 3, maxQ);
            if (hasSb) max = Math.Min(5, max);
            if ((msf[cbP] | iaf[cbP]) != 0) maxP = Math.Min(5, maxP);
            lenP[q] = (byte)maxP;
            lenQ[q] = (byte)max;
        }
    }

    internal static void DeblockBsChroma(VvcFrameCtx fc, CodingUnit cu, TransformUnit tu, int x, int y, int vertical, int isVb, HPtr<byte> bsCb, HPtr<byte> bsCr)
    {
        VvcSps sps = fc.Ps.Sps;
        VvcPps pps = fc.Ps.Pps;
        int px = x - vertical;
        int py = y - (vertical == 0 ? 1 : 0);

        int cbP = (py >> sps.MinCbLog2SizeY) * pps.MinCbWidth + (px >> sps.MinCbLog2SizeY);
        int puP = (py >> MIN_PU_LOG2) * pps.MinPuWidth + (px >> MIN_PU_LOG2);
        int puQ = (y >> MIN_PU_LOG2) * pps.MinPuWidth + (x >> MIN_PU_LOG2);

        int bs = isVb != 0 ? 0 : DeblockBsCommon(fc, cu, fc.Tab.Mvf + puP, fc.Tab.Mvf + puQ, CHROMA, cbP, fc.Tab.Cpm[1][cbP]);

        if (bs >= 0)
        {
            bsCb[0] = (byte)bs;
            bsCr[0] = (byte)bs;
        }
        else
        {
            int tuP = (py >> MIN_TU_LOG2) * pps.MinTuWidth + (px >> MIN_TU_LOG2);
            int joint = fc.Tab.TuJointCbcrResidualFlag[tuP] | tu.JointCbcrResidualFlag;

            bsCb[0] = (byte)((fc.Tab.TuCodedFlag[1][tuP] | tu.CodedFlag[1] | joint) != 0 ? 1 : 0);
            bsCr[0] = (byte)((fc.Tab.TuCodedFlag[2][tuP] | tu.CodedFlag[2] | joint) != 0 ? 1 : 0);
        }
    }

    internal static void VvcDeblockBsChroma(VvcLocal lc, int x0, int y0, int width, int height, CodingUnit cu, TransformUnit tu, int rs, int vertical)
    {
        VvcFrameCtx fc = lc.Fc;
        int shift = (vertical != 0 ? fc.Ps.Sps.Hshift.H() : fc.Ps.Sps.Vshift.H())[1];
        int mask = (CHROMA_GRID << shift) - 1;
        int pos = vertical != 0 ? x0 : y0;

        if (DeblockIsBoundary(lc, pos > 0 && (pos & mask) == 0 ? 1 : 0, pos, rs, vertical) != 0)
        {
            int isVb = IsVirtualBoundary(fc, pos, vertical);
            int size = vertical != 0 ? height : width;
            int start = -(vertical != 0 ? y0 : x0) & 3;

            for (int i = start; i < size; i += 4)
            {
                int x = x0 + i * (vertical == 0 ? 1 : 0);
                int y = y0 + i * vertical;
                HPtr<byte> bsCb = fc.Tab.Bs[vertical * 3 + 1] + ((y >> MIN_TU_LOG2) * fc.Ps.Pps.MinTuWidth + (x >> MIN_TU_LOG2));
                HPtr<byte> bsCr = fc.Tab.Bs[vertical * 3 + 2] + ((y >> MIN_TU_LOG2) * fc.Ps.Pps.MinTuWidth + (x >> MIN_TU_LOG2));

                DeblockBsChroma(fc, cu, tu, x, y, vertical, isVb, bsCb, bsCr);
            }
        }
    }

    internal static void VvcDeblockBs(VvcLocal lc, int rx, int ry, int rs)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        int x0 = rx << sps.CtbLog2SizeY;
        int y0 = ry << sps.CtbLog2SizeY;

        VvcDecodeNeighbour(lc, x0, y0, rx, ry, rs);
        for (CodingUnit cu = fc.Tab.Units[rs].Head; cu != null!; cu = cu.Next)
        {
            for (TransformUnit tu = cu.Tus.Head; tu != null!; tu = tu.Next)
            {
                for (int vertical = 0; vertical <= 1; vertical++)
                {
                    if (tu.Avail[0])
                        VvcDeblockBsLuma(lc, tu.X0, tu.Y0, tu.Width, tu.Height, cu, tu, rs, vertical);
                    if (tu.Avail[1])
                    {
                        if (cu.IspSplitType != ISP_NO_SPLIT && cu.TreeType == SINGLE_TREE)
                            VvcDeblockBsChroma(lc, cu.X0, cu.Y0, cu.CbWidth, cu.CbHeight, cu, tu, rs, vertical);
                        else
                            VvcDeblockBsChroma(lc, tu.X0, tu.Y0, tu.Width, tu.Height, cu, tu, rs, vertical);
                    }
                }
            }
        }
    }

    /// <summary>part of 8.8.3.3 Derivation process of transform block boundary</summary>
    internal static void MaxFilterLengthLuma(VvcFrameCtx fc, int qx, int qy, int vertical, ref byte maxLenP, ref byte maxLenQ)
    {
        maxLenP = fc.Tab.MaxLenP[vertical][(qy >> MIN_TU_LOG2) * fc.Ps.Pps.MinTuWidth + (qx >> MIN_TU_LOG2)];
        maxLenQ = fc.Tab.MaxLenQ[vertical][(qy >> MIN_TU_LOG2) * fc.Ps.Pps.MinTuWidth + (qx >> MIN_TU_LOG2)];
    }

    /// <summary>part of 8.8.3.3 Derivation process of transform block boundary</summary>
    internal static void MaxFilterLengthChroma(VvcFrameCtx fc, int qx, int qy, int vertical, int horizontalCtuEdge, int bs, ref byte maxLenP, ref byte maxLenQ)
    {
        int px = vertical != 0 ? qx - 1 : qx;
        int py = vertical == 0 ? qy - 1 : qy;
        HPtr<byte> tbSize = (vertical != 0 ? fc.Tab.TbWidth[1] : fc.Tab.TbHeight[1]);

        int sizeP = tbSize[(py >> MIN_TU_LOG2) * fc.Ps.Pps.MinTuWidth + (px >> MIN_TU_LOG2)];
        int sizeQ = tbSize[(qy >> MIN_TU_LOG2) * fc.Ps.Pps.MinTuWidth + (qx >> MIN_TU_LOG2)];
        if (sizeP >= 8 && sizeQ >= 8)
        {
            maxLenP = maxLenQ = 3;
            if (horizontalCtuEdge != 0)
                maxLenP = 1;
        }
        else
        {
            // part of 8.8.3.6.4 Decision process for chroma block edges
            maxLenP = maxLenQ = (byte)(bs == 2 ? 1 : 0);
        }
    }

    internal static void MaxFilterLength(VvcFrameCtx fc, int qx, int qy, int cIdx, int vertical, int horizontalCtuEdge, int bs, ref byte maxLenP, ref byte maxLenQ)
    {
        if (cIdx == 0)
            MaxFilterLengthLuma(fc, qx, qy, vertical, ref maxLenP, ref maxLenQ);
        else
            MaxFilterLengthChroma(fc, qx, qy, vertical, horizontalCtuEdge, bs, ref maxLenP, ref maxLenQ);
    }

    /// <summary>part of 8.8.3.6.2 Decision process for luma block edges</summary>
    internal static int LadfQpOffset(VvcFrameCtx fc, HPtr<byte> src, int vertical)
    {
        VvcSps sps = fc.Ps.Sps;
        int level = fc.Vvcdsp.Lf.LadfLevel(vertical, src, fc.Frame.Linesize[0]);
        int offset = sps.R.SpsLadfLowestIntervalQpOffset;

        for (int i = 0; i < sps.NumLadfIntervals - 1 && (uint)level > sps.LadfIntervalLowerBound[i + 1]; i++)
            offset = sps.R.SpsLadfQpOffset[i];
        return offset;
    }

    internal static int GetQpY(VvcFrameCtx fc, int x, int y, int vertical)
    {
        int p = VvcGetQPy(fc, x - vertical, y - (vertical == 0 ? 1 : 0));
        int q = VvcGetQPy(fc, x, y);
        int qp = p + q + 1 >> 1;

        if (fc.Ps.Sps.R.SpsLadfEnabledFlag != 0)
            qp += LadfQpOffset(fc, fc.Frame.Data[0] + ((y >> fc.Ps.Sps.Vshift[0]) * fc.Frame.Linesize[0] + (x >> fc.Ps.Sps.Hshift[0] << fc.Ps.Sps.PixelShift)), vertical);
        return qp;
    }

    /// <summary>part of 8.8.3.6.2 Decision process for luma block edges</summary>
    internal static int GetQpC(VvcFrameCtx fc, int x, int y, int cIdx, int vertical)
    {
        VvcSps sps = fc.Ps.Sps;
        return GetQPc(fc, x - vertical, y - (vertical == 0 ? 1 : 0), cIdx) + GetQPc(fc, x, y, cIdx) - 2 * sps.QpBdOffset + 1 >> 1;
    }

    internal static int GetQp(VvcFrameCtx fc, int x, int y, int cIdx, int vertical)
    {
        if (cIdx == 0)
            return GetQpY(fc, x, y, vertical);
        return GetQpC(fc, x, y, cIdx, vertical);
    }


    internal static void VvcDeblock(VvcLocal lc, int x0, int y0, int rs, int vertical)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        int cEnd = sps.R.SpsChromaFormatIdc != 0 ? VVC_MAX_SAMPLE_ARRAYS : 1;
        int ctbSize = fc.Ps.Sps.CtbSizeY;
        DbParams @params = fc.Tab.Deblock[rs];
        int xEnd = Min(x0 + ctbSize, fc.Ps.Pps.Width);
        int yEnd = Min(y0 + ctbSize, fc.Ps.Pps.Height);
        int log2MinCbSize = fc.Ps.Sps.MinCbLog2SizeY;
        int minCbWidth = fc.Ps.Pps.MinCbWidth;
        int bsStride = fc.Ps.Pps.MinTuWidth;
        int bsSegmentStep = vertical != 0 ? bsStride : 1;

        if (vertical == 0)
        {
            (xEnd, yEnd) = (yEnd, xEnd);
            (x0, y0) = (y0, x0);
        }

        for (int cIdx = 0; cIdx < cEnd; cIdx++)
        {
            int hs = (vertical != 0 ? sps.Hshift.H() : sps.Vshift.H())[cIdx];
            int vs = (vertical != 0 ? sps.Vshift.H() : sps.Hshift.H())[cIdx];
            int grid = cIdx != 0 ? CHROMA_GRID << hs : LUMA_GRID;
            int tcOffset = @params.TcOffset[cIdx];
            int betaOffset = @params.BetaOffset[cIdx];
            int srcStride = fc.Frame.Linesize[cIdx];
            int xStart = x0 != 0 ? x0 : grid;
            int bsStep = (grid >> MIN_TU_LOG2) * (vertical != 0 ? 1 : bsStride);
            HPtr<byte> bsMap = fc.Tab.Bs[vertical * 3 + cIdx];

            int shiftX = sps.Hshift[cIdx], shiftY = sps.Vshift[cIdx], pixelShift = sps.PixelShift;
            var lf = fc.Vvcdsp.Lf;
            HPtr<byte> plane = fc.Frame.Data[cIdx];
            byte[] bsA = bsMap.A!;
            if (xStart >= xEnd)
                continue;

            // the strengths are read 8 at a time, most of them are zero
            int part = DEBLOCK_STEP >> 2 - vs, xCount = xEnd - xStart + MIN_TU_SIZE - 1 >> MIN_TU_LOG2, yCount = yEnd - y0 + MIN_TU_SIZE - 1 >> MIN_TU_LOG2;
            if (vertical != 0)
            {
                ulong mask = bsStep switch { 1 => ulong.MaxValue, 2 => 0x00ff00ff00ff00ff, 4 => 0x000000ff000000ff, _ => 0xff };
                for (int j = 0; j < yCount; j += part)
                {
                    int nbBs = Min(part, yCount - j), row = bsMap.O + ((y0 >> MIN_TU_LOG2) + j) * bsStride + (xStart >> MIN_TU_LOG2);
                    for (int i = 0; i < xCount; i += 8)
                    {
                        ulong any = 0;
                        for (int k = 0; k < nbBs; k++) any |= Strengths(bsA, row + k * bsStride + i, xCount - i);
                        for (any &= mask; any != 0;)
                        {
                            int n = BitOperations.TrailingZeroCount(any) >> 3;
                            any &= ~(0xfful << 8 * n);
                            Filter(xStart + (i + n << MIN_TU_LOG2), y0 + (j << MIN_TU_LOG2), row + i + n, nbBs);
                        }
                    }
                }
            }
            else
            {
                // along the edges, which are independent of each other in this direction
                for (int x = xStart, row = bsMap.O + (xStart >> MIN_TU_LOG2) * bsStride + (y0 >> MIN_TU_LOG2); x < xEnd; x += grid, row += bsStep)
                    for (int j = 0; j < yCount; j += 8)
                        for (ulong any = Strengths(bsA, row + j, yCount - j); any != 0;)
                        {
                            int n = (BitOperations.TrailingZeroCount(any) >> 3) / part * part;
                            any &= ~((part == 8 ? ulong.MaxValue : (1ul << 8 * part) - 1) << 8 * n);
                            Filter(x, y0 + (j + n << MIN_TU_LOG2), row + j + n, Min(part, yCount - j - n));
                        }
            }

            void Filter(int x, int y, int first, int nbBs)
            {
                byte horizontalCtuEdge = (byte)(vertical == 0 && x % ctbSize == 0 ? 1 : 0);
                DeblockEdge edge = default;

                for (int i = 0; i < nbBs; i++)
                {
                    int tx = x;
                    int ty = y + (i << 2);
                    int bs = bsA[first + i * bsSegmentStep];

                    if (vertical == 0)
                        (tx, ty) = (ty, tx);

                    if (bs != 0)
                    {
                        int qp = GetQp(fc, tx, ty, cIdx, vertical);
                        edge.Beta[i] = Betatable[Clip(qp + betaOffset, 0, MAX_QP)];
                        edge.Tc[i] = Tctable[Clip(qp + DEFAULT_INTRA_TC_OFFSET * (bs - 1) + (tcOffset & -2), 0, MAX_QP + DEFAULT_INTRA_TC_OFFSET)];
                        MaxFilterLength(fc, tx, ty, cIdx, vertical, horizontalCtuEdge, bs, ref edge.MaxLenP[i], ref edge.MaxLenQ[i]);

                        if (sps.R.SpsPaletteEnabledFlag != 0)
                        {
                            int cuQ = (ty >> log2MinCbSize) * minCbWidth + (tx >> log2MinCbSize);
                            int cuP = (ty - (vertical == 0 ? 1 : 0) >> log2MinCbSize) * minCbWidth + (tx - vertical >> log2MinCbSize);
                            edge.NoQ[i] = (byte)(fc.Tab.Cpm[(cIdx != 0 ? 1 : 0)][cuQ] == MODE_PLT ? 1 : 0);
                            edge.NoP[i] = (byte)(cuP >= 0 && fc.Tab.Cpm[(cIdx != 0 ? 1 : 0)][cuP] == MODE_PLT ? 1 : 0);
                        }
                    }
                }

                var (px, py) = vertical != 0 ? (x, y) : (y, x);
                HPtr<byte> src = plane + ((py >> shiftY) * srcStride + (px >> shiftX << pixelShift));
                if (cIdx == 0)
                    lf.FilterLuma(vertical, src, srcStride, ref edge, horizontalCtuEdge);
                else
                    lf.FilterChroma(vertical, src, srcStride, ref edge, vs);
            }
        }

        // the first 8 of n values
        static ulong Strengths(byte[] a, int i, int n)
        {
            if (n >= 8) return BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(a, i, 8));
            ulong v = 0;
            for (int k = 0; k < n; k++) v |= (ulong)a[i + k] << 8 * k;
            return v;
        }
    }

    internal static void VvcDeblockVertical(VvcLocal lc, int x0, int y0, int rs)
    {
        VvcDeblock(lc, x0, y0, rs, 1);
    }

    internal static void VvcDeblockHorizontal(VvcLocal lc, int x0, int y0, int rs)
    {
        VvcDeblock(lc, x0, y0, rs, 0);
    }

    internal static void AlfCopyBorder(HPtr<byte> dst, HPtr<byte> src, int pixelShift, int width, int height, int dstStride, int srcStride)
    {
        CopyCtb(dst, src, width << pixelShift, height, dstStride, srcStride);
    }

    internal static void AlfExtendHorz(HPtr<byte> dst, HPtr<byte> src, int pixelShift, int width, int height, int stride)
    {
        CopyCtb(dst, src, width << pixelShift, height, stride, 0);
    }

    internal static int AlfNeedsInput(VvcFrameCtx fc, int rx, int ry, int cIdx)
    {
        AlfParams alf = null!;

        if (CtbInPicture(fc.Ps.Pps, rx, ry) == 0)
            return 0;

        alf = fc.Tab.Alf[ry * fc.Ps.Pps.CtbWidth + rx];
        return alf.CtbFlag[cIdx] != 0 || (cIdx == 0 && (alf.CtbCcIdc[0] != 0 || alf.CtbCcIdc[1] != 0)) ? 1 : 0;
    }

    internal static void AlfCopyCtbToHv(VvcFrameCtx fc, HPtr<byte> src, int srcStride, int x, int y, int width, int height, int rx, int ry, int cIdx)
    {
        int ps = fc.Ps.Sps.PixelShift;
        int w = fc.Ps.Pps.Width >> fc.Ps.Sps.Hshift[cIdx];
        int h = fc.Ps.Pps.Height >> fc.Ps.Sps.Vshift[cIdx];
        int borderPixels = cIdx == 0 ? ALF_BORDER_LUMA : ALF_BORDER_CHROMA;
        Span<int> offsetH = [0, height - borderPixels];
        Span<int> offsetV = [0, width - borderPixels];

        // copy horizontal edges
        for (int i = 0; (ulong)i < 8UL / 4UL; i++)
        {
            if (AlfNeedsInput(fc, rx, ry + 2 * i - 1, cIdx) == 0)
                continue;

            AlfCopyBorder(fc.Tab.AlfPixelBufferH[cIdx * 2 + i] + ((borderPixels * ry * w + x << ps)), src + offsetH[i] * srcStride, ps, width, borderPixels, w << ps, srcStride);
        }
        // copy vertical edges
        for (int i = 0; (ulong)i < 8UL / 4UL; i++)
        {
            int peer = rx + 2 * i - 1;

            if (AlfNeedsInput(fc, peer, ry, cIdx) == 0 && AlfNeedsInput(fc, peer, ry - 1, cIdx) == 0 && AlfNeedsInput(fc, peer, ry + 1, cIdx) == 0)
                continue;

            AlfCopyBorder(fc.Tab.AlfPixelBufferV[cIdx * 2 + i] + ((h * rx + y) * (borderPixels << ps)), src + (offsetV[i] << ps), ps, borderPixels, height, borderPixels << ps, srcStride);
        }
    }

    internal static void AlfFillBorderH(HPtr<byte> dst, int dstStride, HPtr<byte> src, int srcStride, HPtr<byte> border, int width, int borderPixels, int ps, int edge)
    {
        if (edge != 0)
            AlfExtendHorz(dst, border, ps, width, borderPixels, dstStride);
        else
            AlfCopyBorder(dst, src, ps, width, borderPixels, dstStride, srcStride);
    }

    internal static void AlfFillBorderV(HPtr<byte> dst, int dstStride, HPtr<byte> src, HPtr<byte> border, int borderPixels, int height, int pixelShift, Ptr<int> edges, int edge)
    {
        int srcStride = borderPixels << pixelShift;

        if (edge != 0)
        {
            AlfExtendVert(dst, border, pixelShift, borderPixels, height + 2 * borderPixels, dstStride);
            return;
        }

        // left/right
        AlfCopyBorder(dst + dstStride * borderPixels * edges[1], src + srcStride * borderPixels * edges[1], pixelShift, borderPixels, height + ((edges[1] == 0 ? 1 : 0) + (edges[3] == 0 ? 1 : 0)) * borderPixels, dstStride, srcStride);

        // top left/right
        if (edges[1] != 0)
            AlfExtendHorz(dst, dst + dstStride * borderPixels, pixelShift, borderPixels, borderPixels, dstStride);

        // bottom left/right
        if (edges[3] != 0)
        {
            dst += dstStride * (borderPixels + height);
            AlfExtendHorz(dst, dst - dstStride, pixelShift, borderPixels, borderPixels, dstStride);
        }
    }

    internal static void AlfPrepareBuffer(VvcFrameCtx fc, HPtr<byte> dst, HPtr<byte> src, int x, int y, int rx, int ry, int width, int height, int dstStride, int srcStride, int cIdx, Ptr<int> edges)
    {
        int ps = fc.Ps.Sps.PixelShift;
        int w = fc.Ps.Pps.Width >> fc.Ps.Sps.Hshift[cIdx];
        int h = fc.Ps.Pps.Height >> fc.Ps.Sps.Vshift[cIdx];
        int borderPixels = cIdx == 0 ? ALF_BORDER_LUMA : ALF_BORDER_CHROMA;
        HPtr<byte> dst2 = default, src2 = default;

        CopyCtb(dst, src, width << ps, height, dstStride, srcStride);

        // top
        src2 = fc.Tab.AlfPixelBufferH[cIdx * 2 + 1] + ((borderPixels * w << ps) * (ry - 1) + (x << ps));
        dst2 = dst + -(borderPixels * dstStride);
        AlfFillBorderH(dst2, dstStride, src2, w << ps, dst, width, borderPixels, ps, edges[1]);

        // bottom
        src2 = fc.Tab.AlfPixelBufferH[cIdx * 2] + ((borderPixels * w << ps) * (ry + 1) + (x << ps));
        dst2 = dst + height * dstStride;
        AlfFillBorderH(dst2, dstStride, src2, w << ps, dst + ((height - 1) * dstStride), width, borderPixels, ps, edges[3]);

        // left
        src2 = fc.Tab.AlfPixelBufferV[cIdx * 2 + 1] + ((h * (rx - 1) + y - borderPixels) * (borderPixels << ps));
        dst2 = dst + (-((borderPixels << ps)) - borderPixels * dstStride);
        AlfFillBorderV(dst2, dstStride, src2, dst2 + (borderPixels << ps), borderPixels, height, ps, edges, edges[0]);

        // right
        src2 = fc.Tab.AlfPixelBufferV[cIdx * 2] + ((h * (rx + 1) + y - borderPixels) * (borderPixels << ps));
        dst2 = dst + ((width << ps) - borderPixels * dstStride);
        AlfFillBorderV(dst2, dstStride, src2, dst2 + -((1 << ps)), borderPixels, height, ps, edges, edges[2]);
    }

    private static readonly byte[] s_fixedClipSet = new byte[300];

    internal static void AlfGetCoeffAndClip(VvcLocal lc, HPtr<short> coeff, HPtr<short> clip, HPtr<byte> src, int srcStride, int width, int height, int vbPos, AlfParams alf)
    {
        VvcFrameCtx fc = lc.Fc;
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        HPtr<short> coeffSet = default;
        scoped Ptr<byte> clipIdxSet = default;
        HPtr<byte> classToFilt = default;
        int size = width * height / ALF_BLOCK_SIZE / ALF_BLOCK_SIZE;
        int[] classIdx = lc.Alf.ClassIdx, transposeIdx = lc.Alf.TransposeIdx;

        if (alf.CtbFiltSetIdxY < 16)
        {
            coeffSet = VvcAlfFixFiltCoeff.H();
            clipIdxSet = s_fixedClipSet;
            classToFilt = VvcAlfClassToFiltMap.H(alf.CtbFiltSetIdxY * 25);
        }
        else
        {
            int id = rsh.ShAlfApsIdLuma[alf.CtbFiltSetIdxY - 16];
            VvcAlf aps = fc.Ps.AlfList[id];
            coeffSet = aps.LumaCoeff.H();
            clipIdxSet = aps.LumaClipIdx.H();
            classToFilt = VvcAlfApsClassToFiltMap.H();
        }
        fc.Vvcdsp.Alf.Classify(classIdx, transposeIdx, src, srcStride, width, height, vbPos, lc.Alf.GradientTmp.H());
        fc.Vvcdsp.Alf.ReconCoeffAndClip(coeff, clip, classIdx, transposeIdx, size, coeffSet, clipIdxSet, classToFilt);
    }

    internal static void AlfFilterLuma(VvcLocal lc, HPtr<byte> dst, HPtr<byte> src, int dstStride, int srcStride, int x0, int y0, int width, int height, int vbPos, AlfParams alf)
    {
        VvcFrameCtx fc = lc.Fc;
        int vbPos2 = vbPos - y0;
        HPtr<short> coeff = lc.Alf.CoeffTmp.H();
        HPtr<short> clip = lc.Alf.ClipTmp.H();

        AlfGetCoeffAndClip(lc, coeff, clip, src, srcStride, width, height, vbPos2, alf);
        fc.Vvcdsp.Alf.Filter(0, dst, dstStride, src, srcStride, width, height, coeff, clip, vbPos2);
    }

    internal static void AlfFilterChroma(VvcLocal lc, HPtr<byte> dst, HPtr<byte> src, int dstStride, int srcStride, int cIdx, int width, int height, int vbPos, AlfParams alf)
    {
        VvcFrameCtx fc = lc.Fc;
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        VvcAlf aps = fc.Ps.AlfList[rsh.ShAlfApsIdChroma];
        int idx = alf.AlfCtbFilterAltIdx[cIdx - 1];
        HPtr<short> coeff = aps.ChromaCoeff.H(idx * 6);
        InlineArray12<short> clipBuf = default;
        Span<short> clip = clipBuf;

        fc.Vvcdsp.Alf.GetClipFromIdx(clip.P(), aps.ChromaClipIdx.H(idx * 6));
        fc.Vvcdsp.Alf.Filter(CHROMA, dst, dstStride, src, srcStride, width, height, coeff, clip.P(), vbPos);
    }

    internal static void AlfFilterCc(VvcLocal lc, HPtr<byte> dst, HPtr<byte> luma, int dstStride, int lumaStride, int cIdx, int width, int height, int hs, int vs, int vbPos, AlfParams alf)
    {
        VvcFrameCtx fc = lc.Fc;
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        int idx = cIdx - 1;
        int ccApsId = cIdx == CB ? rsh.ShAlfCcCbApsId : rsh.ShAlfCcCrApsId;
        VvcAlf aps = fc.Ps.AlfList[ccApsId];

        if (aps != null)
        {
            HPtr<short> coeff = aps.CcCoeff.H(idx * 28 + (alf.CtbCcIdc[idx] - 1) * 7);

            fc.Vvcdsp.Alf.FilterCc(dst, dstStride, luma, lumaStride, width, height, hs, vs, coeff, vbPos);
        }
    }

    internal static void VvcAlfCopyCtuToHv(VvcLocal lc, int x0, int y0)
    {
        VvcFrameCtx fc = lc.Fc;
        int rx = x0 >> fc.Ps.Sps.CtbLog2SizeY;
        int ry = y0 >> fc.Ps.Sps.CtbLog2SizeY;
        int ctbSizeY = fc.Ps.Sps.CtbSizeY;
        int cEnd = fc.Ps.Sps.R.SpsChromaFormatIdc != 0 ? VVC_MAX_SAMPLE_ARRAYS : 1;

        for (int cIdx = 0; cIdx < cEnd; cIdx++)
        {
            int hs = fc.Ps.Sps.Hshift[cIdx];
            int vs = fc.Ps.Sps.Vshift[cIdx];
            int x = x0 >> hs;
            int y = y0 >> vs;
            int width = Min(fc.Ps.Pps.Width - x0, ctbSizeY) >> hs;
            int height = Min(fc.Ps.Pps.Height - y0, ctbSizeY) >> vs;

            int srcStride = fc.Frame.Linesize[cIdx];
            HPtr<byte> src = fc.Frame.Data[cIdx] + ((y0 >> fc.Ps.Sps.Vshift[cIdx]) * fc.Frame.Linesize[cIdx] + (x0 >> fc.Ps.Sps.Hshift[cIdx] << fc.Ps.Sps.PixelShift));

            if ((fc.AlfMask & 1 << cIdx) != 0)
                AlfCopyCtbToHv(fc, src, srcStride, x, y, width, height, rx, ry, cIdx);
        }
    }

    internal static void AlfGetEdges(VvcLocal lc, Ptr<int> edges, int rx, int ry)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        VvcPps pps = fc.Ps.Pps;
        int subpicIdx = lc.Sc.Sh.R.CurrSubpicIdx;

        // we can't use |= instead of || in this function; |= is not a shortcut operator
        if (pps.R.PpsLoopFilterAcrossTilesEnabledFlag == 0)
        {
            edges[0] = edges[0] != 0 || (lc.BoundaryFlags & BOUNDARY_LEFT_TILE) != 0 ? 1 : 0;
            edges[1] = edges[1] != 0 || (lc.BoundaryFlags & BOUNDARY_UPPER_TILE) != 0 ? 1 : 0;
            edges[2] = edges[2] != 0 || pps.CtbToColBd[rx] != pps.CtbToColBd[rx + 1] ? 1 : 0;
            edges[3] = edges[3] != 0 || pps.CtbToRowBd[ry] != pps.CtbToRowBd[ry + 1] ? 1 : 0;
        }

        if (pps.R.PpsLoopFilterAcrossSlicesEnabledFlag == 0)
        {
            edges[0] = edges[0] != 0 || (lc.BoundaryFlags & BOUNDARY_LEFT_SLICE) != 0 ? 1 : 0;
            edges[1] = edges[1] != 0 || (lc.BoundaryFlags & BOUNDARY_UPPER_SLICE) != 0 ? 1 : 0;
            edges[2] = edges[2] != 0 || fc.Tab.SliceIdx[ry * fc.Ps.Pps.CtbWidth + rx] != fc.Tab.SliceIdx[ry * fc.Ps.Pps.CtbWidth + (rx + 1)] ? 1 : 0;
            edges[3] = edges[3] != 0 || fc.Tab.SliceIdx[ry * fc.Ps.Pps.CtbWidth + rx] != fc.Tab.SliceIdx[(ry + 1) * fc.Ps.Pps.CtbWidth + rx] ? 1 : 0;
        }

        if (sps.R.SpsLoopFilterAcrossSubpicEnabledFlag[subpicIdx] == 0)
        {
            edges[0] = edges[0] != 0 || (lc.BoundaryFlags & BOUNDARY_LEFT_SUBPIC) != 0 ? 1 : 0;
            edges[1] = edges[1] != 0 || (lc.BoundaryFlags & BOUNDARY_UPPER_SUBPIC) != 0 ? 1 : 0;
            edges[2] = edges[2] != 0 || fc.Ps.Sps.R.SpsSubpicCtuTopLeftX[subpicIdx] + fc.Ps.Sps.R.SpsSubpicWidthMinus1[subpicIdx] == rx ? 1 : 0;
            edges[3] = edges[3] != 0 || fc.Ps.Sps.R.SpsSubpicCtuTopLeftY[subpicIdx] + fc.Ps.Sps.R.SpsSubpicHeightMinus1[subpicIdx] == ry ? 1 : 0;
        }

        if (sps.R.SpsVirtualBoundariesEnabledFlag != 0)
        {
            edges[0] = edges[0] != 0 || IsVirtualBoundary(fc, rx << sps.CtbLog2SizeY, 1) != 0 ? 1 : 0;
            edges[1] = edges[1] != 0 || IsVirtualBoundary(fc, ry << sps.CtbLog2SizeY, 0) != 0 ? 1 : 0;
            edges[2] = edges[2] != 0 || IsVirtualBoundary(fc, rx + 1 << sps.CtbLog2SizeY, 1) != 0 ? 1 : 0;
            edges[3] = edges[3] != 0 || IsVirtualBoundary(fc, ry + 1 << sps.CtbLog2SizeY, 0) != 0 ? 1 : 0;
        }
    }

    internal static void AlfInitSubblock(Ptr<VvcRect> sb, Ptr<int> sbEdges, Ptr<VvcRect> b, Ptr<int> edges)
    {
        sb[0] = b[0];
        sbEdges.CopyFrom(edges, 4);
    }

    internal static void AlfGetSubblock(Ptr<VvcRect> sb, Ptr<int> edges, int bx, int by, Ptr<int> vbPos, Ptr<int> hasVb)
    {
        for (int vertical = 0; vertical <= 1; vertical++)
        {
            if (hasVb[vertical] != 0)
            {
                int c = vertical != 0 ? bx != 0 ? 0 : RIGHT : by != 0 ? TOP : BOTTOM;
                switch (c)
                {
                    case 0: sb.V.L = vbPos[vertical]; break;
                    case 1: sb.V.T = vbPos[vertical]; break;
                    case 2: sb.V.R = vbPos[vertical]; break;
                    default: sb.V.B = vbPos[vertical]; break;
                }
                edges[c] = 1;
            }
        }
    }

    internal static void AlfGetSubblocks(VvcLocal lc, Ptr<VvcRect> sbs, Ptr<int> sbEdges, Ptr<int> nbSbs, int x0, int y0, int rx, int ry)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        VvcPps pps = fc.Ps.Pps;
        int ctuSizeY = sps.CtbSizeY;
        Span<int> vbPos = [GetVirtualBoundary(fc, ry, 0), GetVirtualBoundary(fc, rx, 1)];
        Span<int> hasVb = [vbPos[0] > y0 ? 1 : 0, vbPos[1] > x0 ? 1 : 0];
        VvcRect b = new VvcRect { L = x0, T = y0, R = Min(x0 + ctuSizeY, pps.Width), B = Min(y0 + ctuSizeY, pps.Height) };
        Span<int> edges = [rx == 0 ? 1 : 0, ry == 0 ? 1 : 0, rx == pps.CtbWidth - 1 ? 1 : 0, ry == pps.CtbHeight - 1 ? 1 : 0];
        int i = 0;

        AlfGetEdges(lc, edges.P(), rx, ry);

        for (int by = 0; by <= hasVb[0]; by++)
        {
            for (int bx = 0; bx <= hasVb[1]; bx++, i++)
            {
                AlfInitSubblock(sbs + i, sbEdges + i * 4, new Ptr<VvcRect>(ref b), edges.P());
                AlfGetSubblock(sbs + i, sbEdges + i * 4, bx, by, vbPos.P(), hasVb.P());
            }
        }
        nbSbs[0] = i;
    }

    internal static void VvcAlfFilter(VvcLocal lc, int x0, int y0)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        int rx = x0 >> sps.CtbLog2SizeY;
        int ry = y0 >> sps.CtbLog2SizeY;
        int ps = sps.PixelShift;
        int paddedStride = ALF_BUFFER_STRIDE << ps;
        int paddedOffset = paddedStride * ALF_PADDING_SIZE + (ALF_PADDING_SIZE << ps);
        int cEnd = sps.R.SpsChromaFormatIdc != 0 ? VVC_MAX_SAMPLE_ARRAYS : 1;
        bool hasChroma = sps.R.SpsChromaFormatIdc != 0;
        int ctuEnd = y0 + sps.CtbSizeY;
        AlfParams alf = fc.Tab.Alf[ry * fc.Ps.Pps.CtbWidth + rx];
        InlineArray16<int> sbEdgesBuf = default;
        Span<int> sbEdges = sbEdgesBuf;
        int nbSbs = 0;
        InlineArray4<VvcRect> sbsBuf = default;
        Span<VvcRect> sbs = sbsBuf;

        AlfGetSubblocks(lc, sbs.P(), sbEdges.P(), new Ptr<int>(ref nbSbs), x0, y0, rx, ry);

        for (int i = 0; i < nbSbs; i++)
        {
            Ptr<VvcRect> sb = sbs.P(i);
            for (int cIdx = 0; cIdx < cEnd; cIdx++)
            {
                int hs = fc.Ps.Sps.Hshift[cIdx];
                int vs = fc.Ps.Sps.Vshift[cIdx];
                int x = sb.V.L >> hs;
                int y = sb.V.T >> vs;
                int width = sb.V.R - sb.V.L >> hs;
                int height = sb.V.B - sb.V.T >> vs;
                int srcStride = fc.Frame.Linesize[cIdx];
                HPtr<byte> src = fc.Frame.Data[cIdx] + ((sb.V.T >> fc.Ps.Sps.Vshift[cIdx]) * fc.Frame.Linesize[cIdx] + (sb.V.L >> fc.Ps.Sps.Hshift[cIdx] << fc.Ps.Sps.PixelShift));
                HPtr<byte> padded = default;

                if (alf.CtbFlag[cIdx] != 0 || (cIdx == 0 && hasChroma && (alf.CtbCcIdc[0] != 0 || alf.CtbCcIdc[1] != 0)))
                {
                    padded = (cIdx != 0 ? lc.Alf.BufferChroma.H() : lc.Alf.BufferLuma.H()) + paddedOffset;
                    AlfPrepareBuffer(fc, padded, src, x, y, rx, ry, width, height, paddedStride, srcStride, cIdx, sbEdges.P(i * 4));
                }
                if (alf.CtbFlag[cIdx] != 0)
                {
                    if (cIdx == 0)
                        AlfFilterLuma(lc, src, padded, srcStride, paddedStride, x, y, width, height, ctuEnd - ALF_VB_POS_ABOVE_LUMA, alf);
                    else
                        AlfFilterChroma(lc, src, padded, srcStride, paddedStride, cIdx, width, height, (ctuEnd - sb.V.T >> vs) - ALF_VB_POS_ABOVE_CHROMA, alf);
                }
                if (cIdx != 0 && alf.CtbCcIdc[cIdx - 1] != 0)
                {
                    padded = lc.Alf.BufferLuma.H(paddedOffset);
                    AlfFilterCc(lc, src, padded, srcStride, paddedStride, cIdx, width, height, hs, vs, ctuEnd - sb.V.T - ALF_VB_POS_ABOVE_LUMA, alf);
                }
            }
        }
    }

    internal static void VvcLmcsFilter(VvcLocal lc, int x, int y, int rowWidth)
    {
        SliceContext sc = lc.Sc;
        VvcFrameCtx fc = lc.Fc;
        int ctbSize = fc.Ps.Sps.CtbSizeY;
        int width = Min(fc.Ps.Pps.Width - x, rowWidth);
        int height = Min(fc.Ps.Pps.Height - y, ctbSize);
        HPtr<byte> data = fc.Frame.Data[0] + ((y >> fc.Ps.Sps.Vshift[0]) * fc.Frame.Linesize[0] + (x >> fc.Ps.Sps.Hshift[0] << fc.Ps.Sps.PixelShift));
        if (sc.Sh.R.ShLmcsUsedFlag != 0)
            fc.Vvcdsp.Lmcs.LmcsMap(data, fc.Frame.Linesize[0], width, height, fc.Ps.Lmcs, true);
    }
}
