// Port of libavcodec/cavs.h, libavcodec/cavs.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.CPort;
using SharpFF.Codec.H264;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;

namespace SharpFF.Codec.Cavs;

internal static partial class Cavs
{
    /// <summary>
    /// Chroma quantization parameter (9.6.1): table 61 indexed by CurrentQP plus the picture's chroma delta for @p plane (0 Cb, 1
    /// Cr). The standard keeps the index in 0..63, but some streams exceed it, so clip.
    /// </summary>
    internal static int CavsChromaQpOf(CavsCtx h, int qp, int plane)
    {
        return CavsChromaQp[(int)ClipUIntP2(qp + h.ChromaQpDelta[plane], 6)];
    }

    internal static void SetMvs(HPtr<CavsVector> mv, int size)
    {
        switch ((uint)size)
        {
            case (uint)BLK_16X16:
                mv[4] = mv[0];
                mv[5] = mv[0];
                goto case (uint)BLK_16X8;
            case (uint)BLK_16X8:
                mv[1] = mv[0];
                break;
            case (uint)BLK_8X16:
                mv[4] = mv[0];
                break;
        }
    }

    /// <summary>replicate one partition's mv_diff over the 8x8 blocks it covers</summary>
    internal static void SetMvds(HPtr<short> mvd, int size)
    {
        switch ((uint)size)
        {
            case (uint)BLK_16X16:
                (mvd + 8).CopyFrom(mvd, 2);
                (mvd + 10).CopyFrom(mvd, 2);
                goto case (uint)BLK_16X8;
            case (uint)BLK_16X8:
                (mvd + 2).CopyFrom(mvd, 2);
                break;
            case (uint)BLK_8X16:
                (mvd + 8).CopyFrom(mvd, 2);
                break;
        }
    }

    /// <summary>The boundary strength between two blocks of h.Mv; b: also compare the backward vectors.</summary>
    internal static int GetBs(CavsCtx h, int p, int q, bool b)
    {
        ReadOnlySpan<CavsVector> mv = h.Mv;
        ref readonly CavsVector vp = ref mv[p], vq = ref mv[q];
        if (vp.Ref == REF_INTRA || vq.Ref == REF_INTRA) return 2;
        if (Differ(vp, vq)) return 1;
        return b && Differ(mv[p + 12], mv[q + 12]) ? 1 : 0;
    }

    /// <summary>Whether the references differ or the vectors by a sample or more.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Differ(in CavsVector p, in CavsVector q) => p.Ref != q.Ref | (uint)(p.X - q.X + 3) > 6 | (uint)(p.Y - q.Y + 3) > 6;

    /// <summary>Average of the chroma QPs of the current block and a neighbour for the chroma edge between them (9.11).</summary>
    internal static int ChromaQpAvg(CavsCtx h, int qpNb, int plane)
    {
        return CavsChromaQpOf(h, h.Qp, plane) + CavsChromaQpOf(h, qpNb, plane) + 1 >> 1;
    }

    /// <summary>Saves the lines that the intra prediction of the following macroblocks needs before the deblocking changes them.</summary>
    private static void SaveBorders(CavsCtx h)
    {
        int x = h.Mbx * 16, cx = h.Mbx * 10 + 1, ls = h.LStride, cs = h.CStride;
        h.TopleftBorderY = h.TopBorderY[x + 15];
        h.TopleftBorderU = h.TopBorderU[cx + 7];
        h.TopleftBorderV = h.TopBorderV[cx + 7];
        Vector128.Create(h.Cy.Rest().Slice(15 * ls, 16)).CopyTo((h.TopBorderY + x).Span(16));
        BinaryPrimitives.WriteUInt64LittleEndian((h.TopBorderU + cx).Span(8), BinaryPrimitives.ReadUInt64LittleEndian(h.Cu.Rest()[(7 * cs)..]));
        BinaryPrimitives.WriteUInt64LittleEndian((h.TopBorderV + cx).Span(8), BinaryPrimitives.ReadUInt64LittleEndian(h.Cv.Rest()[(7 * cs)..]));
        SaveColumn(h.Cy.Rest()[15..], ls, h.LeftBorderY.AsSpan(1, 16));
        SaveColumn(h.Cu.Rest()[7..], cs, h.LeftBorderU.AsSpan(1, 8));
        SaveColumn(h.Cv.Rest()[7..], cs, h.LeftBorderV.AsSpan(1, 8));
    }

    private static void SaveColumn(ReadOnlySpan<byte> s, int stride, Span<byte> d)
    {
        d[0] = s[0];
        for (int i = 1; i < d.Length; i++)
        {
            s = s[stride..];
            d[i] = s[0];
        }
    }

    /// <summary>The thresholds for an edge between blocks with the mean quantizer qp: alpha, beta and tc (9.11).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static CavsDsp.Limits EdgeLimits(CavsCtx h, int qp)
    {
        int a = Math.Clamp(qp + h.AlphaOffset, 0, 63);
        return new(AlphaTab[a], BetaTab[Math.Clamp(qp + h.BetaOffset, 0, 63)], TcTab[a]);
    }

    /// <summary>in-loop deblocking filter for a single macroblock; boundary strengths: --4---5-- 0 2 | | 6 | 7 | 1 3 | ---------</summary>
    internal static void CavsFilter(CavsCtx h, int mbType)
    {
        SaveBorders(h);
        int qp = h.Qp;
        if (h.LoopFilterDisable == 0)
        {
            int bs0 = 2, bs1 = 2, bs2 = 2, bs3 = 2, bs4 = 2, bs5 = 2, bs6 = 2, bs7 = 2;
            if (mbType != I_8X8)
            {
                bool b = mbType > P_8X8;
                int flags = CavsPartitionFlags[mbType];
                bs2 = bs3 = bs6 = bs7 = 0;
                if ((flags & SPLITV) != 0)
                {
                    bs2 = GetBs(h, 5, 6, b);
                    bs3 = GetBs(h, 9, 10, b);
                }
                if ((flags & SPLITH) != 0)
                {
                    bs6 = GetBs(h, 5, 9, b);
                    bs7 = GetBs(h, 6, 10, b);
                }
                bs0 = GetBs(h, 4, 5, b);
                bs1 = GetBs(h, 8, 9, b);
                bs4 = GetBs(h, 1, 5, b);
                bs5 = GetBs(h, 2, 6, b);
            }
            int ls = h.LStride;
            if ((bs0 | bs1) != 0 && (h.Flags & A_AVAIL) != 0)
            {
                CavsDsp.CavsFilterLv(h.Cy, ls, EdgeLimits(h, qp + h.LeftQp + 1 >> 1), bs0, bs1);
                FilterChroma(h, h.LeftQp, bs0, bs1, true);
            }
            if ((bs2 | bs3 | bs6 | bs7) != 0)
            {
                var limits = EdgeLimits(h, qp);
                if ((bs2 | bs3) != 0) CavsDsp.CavsFilterLv(h.Cy + 8, ls, limits, bs2, bs3);
                if ((bs6 | bs7) != 0) CavsDsp.CavsFilterLh(h.Cy + 8 * ls, ls, limits, bs6, bs7);
            }
            if ((bs4 | bs5) != 0 && (h.Flags & B_AVAIL) != 0)
            {
                int top = h.TopQp[h.Mbx];
                CavsDsp.CavsFilterLh(h.Cy, ls, EdgeLimits(h, qp + top + 1 >> 1), bs4, bs5);
                FilterChroma(h, top, bs4, bs5, false);
            }
        }
        h.LeftQp = qp;
        h.TopQp[h.Mbx] = (byte)qp;
    }

    /// <summary>The left or upper edge of both chroma blocks.</summary>
    private static void FilterChroma(CavsCtx h, int otherQp, int bs1, int bs2, bool vertical)
    {
        var limits = EdgeLimits(h, ChromaQpAvg(h, otherQp, 0));
        int stride = h.CStride;
        if (vertical) CavsDsp.CavsFilterCv(h.Cu, stride, limits, bs1, bs2);
        else CavsDsp.CavsFilterCh(h.Cu, stride, limits, bs1, bs2);
        if (h.ChromaQpDelta[0] != h.ChromaQpDelta[1]) limits = EdgeLimits(h, ChromaQpAvg(h, otherQp, 1));
        if (vertical) CavsDsp.CavsFilterCv(h.Cv, stride, limits, bs1, bs2);
        else CavsDsp.CavsFilterCh(h.Cv, stride, limits, bs1, bs2);
    }

    internal static HPtr<byte> CavsLoadIntraPredLuma(CavsCtx h, Ptr<byte> top, int block)
    {
        int i = 0;
        HPtr<byte> left = default;

        switch (block)
        {
            case 0:
                left = h.LeftBorderY.H();
                h.LeftBorderY[0] = h.LeftBorderY[1];
                h.LeftBorderY.H(17).Fill((byte)h.LeftBorderY[16], 9);
                (top + 1).CopyFrom(h.TopBorderY + h.Mbx * 16, 16);
                top[17] = top[16];
                top[0] = top[1];
                if ((h.Flags & A_AVAIL) != 0 && (h.Flags & B_AVAIL) != 0)
                    h.LeftBorderY[0] = top[0] = h.TopleftBorderY;
                break;
            case 1:
                left = h.InternBorderY.H();
                for (i = 0; i < 8; i++)
                    h.InternBorderY[i + 1] = h.Cy[7 + i * h.LStride];
                h.InternBorderY.H(9).Fill((byte)h.InternBorderY[8], 9);
                h.InternBorderY[0] = h.InternBorderY[1];
                (top + 1).CopyFrom(h.TopBorderY + (h.Mbx * 16 + 8), 8);
                if ((h.Flags & C_AVAIL) != 0)
                    (top + 9).CopyFrom(h.TopBorderY + ((h.Mbx + 1) * 16), 8);
                else
                    (top + 9).Fill((byte)top[8], 9);
                top[17] = top[16];
                top[0] = top[1];
                if ((h.Flags & B_AVAIL) != 0)
                    h.InternBorderY[0] = top[0] = h.TopBorderY[h.Mbx * 16 + 7];
                break;
            case 2:
                left = h.LeftBorderY.H(8);
                (top + 1).CopyFrom(h.Cy + 7 * h.LStride, 16);
                top[17] = top[16];
                top[0] = top[1];
                if ((h.Flags & A_AVAIL) != 0)
                    top[0] = h.LeftBorderY[8];
                break;
            case 3:
                left = h.InternBorderY.H(8);
                for (i = 0; i < 8; i++)
                    h.InternBorderY[i + 9] = h.Cy[7 + (i + 8) * h.LStride];
                h.InternBorderY.H(17).Fill((byte)h.InternBorderY[16], 9);
                top.CopyFrom(h.Cy + (7 + 7 * h.LStride), 9);
                (top + 9).Fill((byte)top[8], 9);
                break;
        }
        return left;
    }

    internal static void CavsLoadIntraPredChroma(CavsCtx h)
    {
        // extend borders by one pixel
        h.LeftBorderU[9] = h.LeftBorderU[8];
        h.LeftBorderV[9] = h.LeftBorderV[8];
        if ((h.Flags & C_AVAIL) != 0)
        {
            h.TopBorderU[h.Mbx * 10 + 9] = h.TopBorderU[h.Mbx * 10 + 11];
            h.TopBorderV[h.Mbx * 10 + 9] = h.TopBorderV[h.Mbx * 10 + 11];
        }
        else
        {
            h.TopBorderU[h.Mbx * 10 + 9] = h.TopBorderU[h.Mbx * 10 + 8];
            h.TopBorderV[h.Mbx * 10 + 9] = h.TopBorderV[h.Mbx * 10 + 8];
        }
        if ((h.Flags & A_AVAIL) != 0 && (h.Flags & B_AVAIL) != 0)
        {
            h.TopBorderU[h.Mbx * 10] = h.LeftBorderU[0] = h.TopleftBorderU;
            h.TopBorderV[h.Mbx * 10] = h.LeftBorderV[0] = h.TopleftBorderV;
        }
        else
        {
            h.LeftBorderU[0] = h.LeftBorderU[1];
            h.LeftBorderV[0] = h.LeftBorderV[1];
            h.TopBorderU[h.Mbx * 10] = h.TopBorderU[h.Mbx * 10 + 1];
            h.TopBorderV[h.Mbx * 10] = h.TopBorderV[h.Mbx * 10 + 1];
        }
    }

    internal static void ModifyPred(HPtr<sbyte> modTable, Ptr<int> mode)
    {
        mode[0] = modTable[mode[0]];
        if (mode[0] < 0)
            mode[0] = 0;
    }

    internal static void CavsModifyMbI(CavsCtx h, Ptr<int> predModeUv)
    {
        // save pred modes before they get modified
        h.PredModeY[3] = h.PredModeY[5];
        h.PredModeY[6] = h.PredModeY[8];
        h.TopPredY[h.Mbx * 2 + 0] = h.PredModeY[7];
        h.TopPredY[h.Mbx * 2 + 1] = h.PredModeY[8];

        // modify pred modes according to availability of neighbour samples
        if ((h.Flags & A_AVAIL) == 0)
        {
            ModifyPred(LeftModifierL.H(), h.PredModeY.H(4));
            ModifyPred(LeftModifierL.H(), h.PredModeY.H(7));
            ModifyPred(LeftModifierC.H(), predModeUv);
        }
        if ((h.Flags & B_AVAIL) == 0)
        {
            ModifyPred(TopModifierL.H(), h.PredModeY.H(4));
            ModifyPred(TopModifierL.H(), h.PredModeY.H(5));
            ModifyPred(TopModifierC.H(), predModeUv);
        }
    }

    /// <summary>Predicts one block from one reference field or frame; offsets and vectors as in the C function.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void McDirPart(CavsCtx h, CavsRef r, int size, bool avg, int xOffset, int yOffset, int mvX, int mvY)
    {
        MpvFrame pic = r.F;
        ReadOnlySpan<HPtr<byte>> data = pic.Data.AsSpan(0, 3);
        if (data[0].A is not { } refY || h.Cy.A is not { } dy || h.Cu.A is not { } du || h.Cv.A is not { } dv) return;
        int ls = h.LStride, cs = h.CStride, n = 16 >> size, to = xOffset * 2 + yOffset * ls * 2, toC = xOffset + yOffset * cs;
        int mx = mvX + (xOffset + 8 * h.Mbx) * 8, my = mvY + (yOffset + 8 * h.FieldMby) * 8;
        int x = mx >> 2, y = my >> 2, cx = mx >> 3, cy = my >> 3, dxy = (mx & 3) + ((my & 3) << 2);
        // motion vectors address a field in quarter field lines (9.9.2.1)
        int picWidth = 16 * h.MbWidth, picHeight = h.PicStructure != 0 ? 16 * h.MbHeight : 8 * h.MbHeight;
        int extraX = (mx & 7) != 0 ? 3 : 0, extraY = (my & 7) != 0 ? 3 : 0;
        int parityY = 0, parityC = 0;
        if (r.Parity != 0) (parityY, parityC) = (r.Parity * pic.Linesize[0], r.Parity * pic.Linesize[1]);
        int fromY = data[0].O + parityY + x + y * ls, from = parityC + cx + cy * cs;
        if (x < extraX || y < extraY || x + n + extraX > picWidth || y + n + extraY > picHeight)
        {
            // the block with the samples around it, at the start of the buffer; the chroma blocks after it
            HPtr<byte> buf = h.EdgeEmuBuffer;
            Lib.EmulatedEdgeMc(buf, new HPtr<byte>(refY, fromY - 2 - 2 * ls), ls, ls, n + 5, n + 5, x - 2, y - 2, picWidth, picHeight);
            CavsDsp.Mc(size, avg, dxy, h.Cy + to, buf + (2 + 2 * ls), ls);
            int c = (n >> 1) + 1;
            Lib.EmulatedEdgeMc(buf, data[1] + from, cs, cs, c, c, cx, cy, picWidth >> 1, picHeight >> 1);
            Lib.EmulatedEdgeMc(buf + 10 * cs, data[2] + from, cs, cs, c, c, cx, cy, picWidth >> 1, picHeight >> 1);
            CavsDsp.ChromaMc(size, avg, h.Cu + toC, h.Cv + toC, buf, buf + 10 * cs, cs, mx & 7, my & 7);
            return;
        }
        CavsDsp.Mc(size, avg, dxy, new HPtr<byte>(dy, h.Cy.O + to), new HPtr<byte>(refY, fromY), ls);
        n >>= 1;
        Span<byte> cb = du.AsSpan(h.Cu.O + toC), cr = dv.AsSpan(h.Cv.O + toC);
        ReadOnlySpan<byte> sb = data[1].Rest()[from..], sr = data[2].Rest()[from..];
        if (avg) H264Qpel.ChromaPair<H264Qpel.AvgOp>(cb, cr, cs, sb, sr, cs, n, n, mx & 7, my & 7);
        else H264Qpel.ChromaPair<H264Qpel.Put>(cb, cr, cs, sb, sr, cs, n, n, mx & 7, my & 7);
    }

    internal static void McPartStd(CavsCtx h, int size, int xOffset, int yOffset, int mv)
    {
        CavsVector fwd = h.Mv[mv], bwd = h.Mv[mv + 12];
        if (fwd.Ref >= 0) McDirPart(h, h.Ref[fwd.Ref], size, false, xOffset, yOffset, fwd.X, fwd.Y);
        if (bwd.Ref >= 0) McDirPart(h, h.Ref[bwd.Ref], size, fwd.Ref >= 0, xOffset, yOffset, bwd.X, bwd.Y);
    }

    internal static void CavsInter(CavsCtx h, int mbType)
    {
        if (CavsPartitionFlags[mbType] == 0)
            McPartStd(h, 0, 0, 0, 5);
        else
        {
            McPartStd(h, 1, 0, 0, 5);
            McPartStd(h, 1, 4, 0, 6);
            McPartStd(h, 1, 0, 4, 9);
            McPartStd(h, 1, 4, 4, 10);
        }
    }

    internal static void ScaleMv(CavsCtx h, Ptr<int> dX, Ptr<int> dY, HPtr<CavsVector> src, int distp)
    {
        long den = (long)h.ScaleDen[Max(src.V.Ref, 0)];
        dX[0] = (int)((long)(src.V.X * distp) * den + 256L + (long)(src.V.X >> (int)(8UL * 2UL - 1UL)) >> 9);
        dY[0] = (int)((long)(src.V.Y * distp) * den + 256L + (long)(src.V.Y >> (int)(8UL * 2UL - 1UL)) >> 9);
    }

    internal static void MvPredMedian(CavsCtx h, HPtr<CavsVector> mvP, HPtr<CavsVector> mvA, HPtr<CavsVector> mvB, HPtr<CavsVector> mvC)
    {
        int ax = 0, ay = 0, bx = 0, by = 0, cx = 0, cy = 0;
        int lenAb = 0, lenBc = 0, lenCa = 0, lenMid = 0;

        // scale candidates according to their temporal span
        ScaleMv(h, new Ptr<int>(ref ax), new Ptr<int>(ref ay), mvA, mvP.V.Dist);
        ScaleMv(h, new Ptr<int>(ref bx), new Ptr<int>(ref by), mvB, mvP.V.Dist);
        ScaleMv(h, new Ptr<int>(ref cx), new Ptr<int>(ref cy), mvC, mvP.V.Dist);
        // find the geometrical median of the three candidates
        lenAb = Abs(ax - bx) + Abs(ay - by);
        lenBc = Abs(bx - cx) + Abs(by - cy);
        lenCa = Abs(cx - ax) + Abs(cy - ay);
        lenMid = MidPred(lenAb, lenBc, lenCa);
        if (lenMid == lenAb)
        {
            mvP.V.X = (short)cx;
            mvP.V.Y = (short)cy;
        }
        else if (lenMid == lenBc)
        {
            mvP.V.X = (short)ax;
            mvP.V.Y = (short)ay;
        }
        else
        {
            mvP.V.X = (short)bx;
            mvP.V.Y = (short)by;
        }
    }

    internal static void CavsMv(CavsCtx h, int nP, int nC, int mode, int size, int @ref)
    {
        HPtr<CavsVector> mvP = h.Mv.H(nP);
        HPtr<CavsVector> mvA = h.Mv.H((int)((uint)nP - 1u));
        HPtr<CavsVector> mvB = h.Mv.H((int)((uint)nP - 4u));
        HPtr<CavsVector> mvC = h.Mv.H(nC);
        HPtr<CavsVector> mvP2 = default;

        mvP.V.Ref = (short)@ref;
        mvP.V.Dist = (short)h.Dist[mvP.V.Ref];
        // a derived reference has index 0 (clause 9.4.5)
        if (mode >= MV_PRED_PSKIP)
            mvP.V.RefIdx = 0;
        if (mvC.V.Ref == NOT_AVAIL || nP == MV_FWD_X3 || nP == MV_BWD_X3)
        {
            mvC = h.Mv.H((int)((uint)nP - 5u));    // set to top-left (mvD)
        }
        // the zero-vector cases of 9.9.1 a) 2) and 3), against this block's own reference
        if (mode == MV_PRED_PSKIP && (mvA.V.Ref == NOT_AVAIL || mvB.V.Ref == NOT_AVAIL || ((mvA.V.X | mvA.V.Y) == 0 && mvA.V.Ref == @ref) || ((mvB.V.X | mvB.V.Y) == 0 && mvB.V.Ref == @ref)))
            mvP2 = h.Un.H();
        else if (mvA.V.Ref >= 0 && mvB.V.Ref < 0 && mvC.V.Ref < 0)
        {
            // if there is only one suitable candidate, take it
            mvP2 = mvA;
        }
        else if (mvA.V.Ref < 0 && mvB.V.Ref >= 0 && mvC.V.Ref < 0)
            mvP2 = mvB;
        else if (mvA.V.Ref < 0 && mvB.V.Ref < 0 && mvC.V.Ref >= 0)
            mvP2 = mvC;
        else if (mode == MV_PRED_LEFT && mvA.V.Ref == @ref)
            mvP2 = mvA;
        else if (mode == MV_PRED_TOP && mvB.V.Ref == @ref)
            mvP2 = mvB;
        else if (mode == MV_PRED_TOPRIGHT && mvC.V.Ref == @ref)
            mvP2 = mvC;
        if (!mvP2.IsNull)
        {
            mvP.V.X = mvP2.V.X;
            mvP.V.Y = mvP2.V.Y;
        }
        else
            MvPredMedian(h, mvP, mvA, mvB, mvC);

        if (mode < MV_PRED_PSKIP)
        {
            int dx = 0, dy = 0, mx = 0, my = 0;

            // under AEC mv_diff is already in the cache (aec_mv() in cavsdec.c)
            if (h.AecEnable != 0)
            {
                dx = h.Mvd[nP * 2];
                dy = h.Mvd[nP * 2 + 1];
            }
            else
            {
                dx = GetSeGolomb(h.Gb);
                dy = GetSeGolomb(h.Gb);
                h.Mvd[nP * 2] = (short)dx;
                h.Mvd[nP * 2 + 1] = (short)dy;
            }
            mx = (int)((uint)dx + (uint)mvP.V.X);
            my = (int)((uint)dy + (uint)mvP.V.Y);

            if (mx != (short)mx || my != (short)my)
            {
            }
            else
            {
                mvP.V.X = (short)mx;
                mvP.V.Y = (short)my;
            }
            SetMvds(h.Mvd.H(nP * 2), size);
        }
        SetMvs(mvP, size);
    }

    /// <summary>
    /// Point the macroblock sample pointers at macroblock row h-&gt;mby, addressed inside the macroblock's own field at the doubled
    /// stride (clause 7.2.3.1).
    /// </summary>
    internal static void CavsSetMbRow(CavsCtx h)
    {
        int parity = 0;

        h.Field = h.PicStructure == 0 && h.Mby >= h.MbHeight / 2 ? 1 : 0;
        h.FieldMby = h.Mby - h.Field * (h.MbHeight / 2);
        // the first row of a field has nothing above it
        if (h.FieldMby == 0)
            h.Flags &= ~(B_AVAIL | C_AVAIL | D_AVAIL);
        if (h.PicStructure == 0)
            parity = h.Field ^ (h.TopFieldFirst == 0 ? 1 : 0);

        h.Cy = h.Cur.F.Data[0] + (parity * h.Cur.F.Linesize[0] + h.FieldMby * 16 * h.LStride);
        h.Cu = h.Cur.F.Data[1] + (parity * h.Cur.F.Linesize[1] + h.FieldMby * 8 * h.CStride);
        h.Cv = h.Cur.F.Data[2] + (parity * h.Cur.F.Linesize[2] + h.FieldMby * 8 * h.CStride);
    }

    /// <summary>initialise predictors for motion vectors and intra prediction</summary>
    internal static void CavsInitMb(CavsCtx h)
    {
        int i = 0;

        // a macroblock has no mv_diff until one is decoded for it
        h.Mvd.H(10).Clear(4);
        h.Mvd.H(18).Clear(4);
        h.Mvd.H(34).Clear(4);
        h.Mvd.H(42).Clear(4);
        // copy predictors from top line (MB B and C) into cache
        for (i = 0; i < 3; i++)
        {
            h.Mv[MV_FWD_B2 + i] = h.TopMv[0][h.Mbx * 2 + i];
            h.Mv[MV_BWD_B2 + i] = h.TopMv[1][h.Mbx * 2 + i];
        }
        h.PredModeY[1] = h.TopPredY[h.Mbx * 2 + 0];
        h.PredModeY[2] = h.TopPredY[h.Mbx * 2 + 1];
        // clear top predictors if MB B is not available
        if ((h.Flags & B_AVAIL) == 0)
        {
            h.Mv[1] = h.Un[0];
            h.Mv[2] = h.Un[0];
            h.Mv[13] = h.Un[0];
            h.Mv[14] = h.Un[0];
            h.PredModeY[1] = h.PredModeY[2] = NOT_AVAIL;
            h.Flags &= ~(C_AVAIL | D_AVAIL);
        }
        else if (h.Mbx != 0)
            h.Flags |= D_AVAIL;
        if (h.Mbx == h.MbWidth - 1)    // MB C not available
            h.Flags &= ~C_AVAIL;
        // clear top-right predictors if MB C is not available
        if ((h.Flags & C_AVAIL) == 0)
        {
            h.Mv[3] = h.Un[0];
            h.Mv[15] = h.Un[0];
        }
        // clear top-left predictors if MB D is not available
        if ((h.Flags & D_AVAIL) == 0)
        {
            h.Mv[0] = h.Un[0];
            h.Mv[12] = h.Un[0];
        }
    }

    /// <summary>save predictors for later macroblocks and increase macroblock address @return 0 if end of frame is reached, 1 otherwise</summary>
    internal static int CavsNextMb(CavsCtx h)
    {
        int i = 0;

        h.Flags |= A_AVAIL;
        h.Cy += 16;
        h.Cu += 8;
        h.Cv += 8;
        // copy mvs as predictors to the left
        for (i = 0; i <= 20; i += 4)
        {
            h.Mv[i] = h.Mv[i + 2];
            h.Mvd.H(i * 2).CopyFrom(h.Mvd.H((i + 2) * 2), 2);
        }
        // copy bottom mvs from cache to top line
        h.TopMv[0][h.Mbx * 2 + 0] = h.Mv[9];
        h.TopMv[0][h.Mbx * 2 + 1] = h.Mv[10];
        h.TopMv[1][h.Mbx * 2 + 0] = h.Mv[21];
        h.TopMv[1][h.Mbx * 2 + 1] = h.Mv[22];
        // next MB address
        h.Mbidx++;
        h.Mbx++;
        if (h.Mbx == h.MbWidth)    // New mb line
        {
            h.Flags = B_AVAIL | C_AVAIL;
            // clear left pred_modes
            h.PredModeY[3] = h.PredModeY[6] = NOT_AVAIL;
            // clear left mv predictors
            for (i = 0; i <= 20; i += 4)
            {
                h.Mv[i] = h.Un[0];
                h.Mvd.H(i * 2).Clear(2);
            }
            h.Mbx = 0;
            h.Mby++;
            if (h.Mby == h.MbHeight)    // Frame end
                return 0;
            // re-calculate sample pointers
            CavsSetMbRow(h);
        }
        return 1;
    }

    internal static int CavsInitPic(CavsCtx h)
    {
        int i = 0;

        // clear some predictors
        for (i = 0; i <= 20; i += 4)
        {
            h.Mv[i] = h.Un[0];
            h.Mvd.H(i * 2).Clear(2);
        }
        h.Mv[17] = new CavsVector { X = 0, Y = 0, Dist = 1, Ref = REF_DIR, RefIdx = 0 };
        SetMvs(h.Mv.H(17), BLK_16X16);
        h.Mv[5] = new CavsVector { X = 0, Y = 0, Dist = 1, Ref = REF_DIR, RefIdx = 0 };
        SetMvs(h.Mv.H(5), BLK_16X16);
        h.PredModeY[3] = h.PredModeY[6] = NOT_AVAIL;
        // a field is every other line of the frame (clause 6.1.2)
        h.LStride = h.Cur.F.Linesize[0] << (h.PicStructure == 0 ? 1 : 0);
        h.CStride = h.Cur.F.Linesize[1] << (h.PicStructure == 0 ? 1 : 0);
        h.LumaScan[2] = 8 * h.LStride;
        h.LumaScan[3] = 8 * h.LStride + 8;
        h.Mbx = h.Mby = h.Mbidx = 0;
        h.Flags = 0;
        CavsSetMbRow(h);

        return 0;
    }
}
