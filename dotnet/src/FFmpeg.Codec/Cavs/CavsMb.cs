// Port of libavcodec/cavsdec.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using FFmpeg.Codec.CPort;
using FFmpeg.Util;
using static FFmpeg.Codec.CPort.Lib;
using static FFmpeg.Codec.CPort.MpvConst;

namespace FFmpeg.Codec.Cavs;

internal static partial class Cavs
{
    internal static void StoreMvs(CavsCtx h)
    {
        h.ColMv[h.Mbidx * 4 + 0] = h.Mv[5];
        h.ColMv[h.Mbidx * 4 + 1] = h.Mv[6];
        h.ColMv[h.Mbidx * 4 + 2] = h.Mv[9];
        h.ColMv[h.Mbidx * 4 + 3] = h.Mv[10];
    }

    /// <summary>
    /// Scale one component of the co-located motion vector, den being 16384 / BlockDistanceRef (clause 9.9.1 b) 3)). The intermediate
    /// products stay unsigned, they can overflow an int.
    /// </summary>
    internal static int ScaleDirect(uint den, int mv, int dist)
    {
        int m = mv >> (int)(8UL * 4UL - 1UL);

        return (int)((den + (den * (uint)mv * (uint)dist ^ (uint)m) - (uint)m - 1u >> 14 ^ (uint)m) - (uint)m);
    }

    /// <summary>
    /// The parity of a field is the parity of its distance index: a first coded field has an even one, a second field an odd one
    /// (clause 9.4.6.1).
    /// </summary>
    internal static int FieldParity(CavsCtx h, int distanceIndex)
    {
        return distanceIndex & 1 ^ (h.TopFieldFirst == 0 ? 1 : 0);
    }

    /// <summary>
    /// Direct mode: scale the co-located motion vector by its own BlockDistance, carried in the mv cache (clause 9.9.1 b)). Annex B
    /// fixes PictureStructure over a sequence, so the frame and field conversion of step 2 cannot arise.
    /// </summary>
    internal static void MvPredDirect(CavsCtx h, HPtr<CavsVector> pmvFw, HPtr<CavsVector> colMv)
    {
        HPtr<CavsVector> pmvBw = pmvFw + 12;
        uint den = (uint)h.DirectDen[colMv.V.Dist];
        int deltaFw = 0, deltaBw = 0;
        int mvRefY = colMv.V.Y;

        pmvFw.V.Ref = (short)h.RefBase[0];
        pmvBw.V.Ref = (short)h.RefBase[1];
        if (h.PicStructure == 0)
        {
            // reference field selection of 9.9.1 b) 1): an enhanced second field references index 0 in both directions, its co-located block
            // being in the first field of the backward reference
            int enh = h.BFieldEnhanced;
            int diCol = h.DPB[0].Poc + (enh != 0 ? 0 : h.Field);
            int diRef = diCol - colMv.V.Dist & 511;
            int diFw0 = h.DPB[1].Poc + 1 & 511;

            if (enh == 0 || h.Field == 0)
                pmvFw.V.Ref += (short)(diRef != diFw0 ? 1 : 0);
            if (enh == 0)
                pmvBw.V.Ref += (short)h.Field;
            if (enh != 0)
            {
                // the field parity offsets of 9.9.1 b) 3)
                int parCur = h.Field ^ (h.TopFieldFirst == 0 ? 1 : 0);
                int parBw = h.Ref[pmvBw.V.Ref].Parity;

                mvRefY += 2 * (FieldParity(h, diRef) - parBw);
                deltaFw = 2 * (h.Ref[pmvFw.V.Ref].Parity - parCur);
                deltaBw = 2 * (parBw - parCur);
            }
        }
        pmvFw.V.Dist = (short)h.Dist[pmvFw.V.Ref];
        pmvBw.V.Dist = (short)h.Dist[pmvBw.V.Ref];
        pmvFw.V.RefIdx = pmvBw.V.RefIdx = 0;    // derived (clause 9.4.5)
        // scale the co-located motion vector according to its temporal span
        pmvFw.V.X = (short)ScaleDirect(den, colMv.V.X, pmvFw.V.Dist);
        pmvBw.V.X = (short)-ScaleDirect(den, colMv.V.X, pmvBw.V.Dist);
        pmvFw.V.Y = (short)(ScaleDirect(den, mvRefY, pmvFw.V.Dist) - deltaFw);
        pmvBw.V.Y = (short)(-ScaleDirect(den, mvRefY, pmvBw.V.Dist) - deltaBw);
    }

    /// <summary>Symmetric mode: derive the backward mv from the forward one, scaled by the block's own pair of distances (clause 9.9.1 c)).</summary>
    internal static void MvPredSym(CavsCtx h, HPtr<CavsVector> src, int size)
    {
        HPtr<CavsVector> dst = src + 12;
        int factor = 0;

        if (h.PicStructure != 0)
            dst.V.Ref = (short)h.RefBase[1];
        else
            dst.V.Ref = (short)(h.RefBase[1] + 1 - (src.V.Ref - h.RefBase[0]));
        dst.V.Dist = (short)h.Dist[dst.V.Ref];
        dst.V.RefIdx = 0;    // derived, not read (clause 9.4.5)
        factor = dst.V.Dist * h.ScaleDen[src.V.Ref];
        // backward mv is the scaled and negated forward mv
        dst.V.X = (short)-(src.V.X * factor + 256 >> 9);
        dst.V.Y = (short)-(src.V.Y * factor + 256 >> 9);
        SetMvs(dst, size);
    }

    /// <summary>kth-order exponential golomb code</summary>
    internal static int GetUeCode(BitCtx gb, int order)
    {
        uint ret = (uint)GetUeGolomb(gb);
        if (ret >= 1u << 31 >> order)
            return ErrInvalidData;
        if (order != 0)
            return (int)((ret << order) + GetBits(gb, order));
        return (int)ret;
    }

    /// <summary>
    /// Inverse scan and dequantize the level/run pairs of one block into dst. @param weighted scale by WeightingQuantMatrix8x8 as
    /// well; a constant in both callers, so each gets its own loop
    /// </summary>
    internal static int DequantInternal(CavsCtx h, Ptr<short> levelBuf, Ptr<byte> runBuf, HPtr<short> dst, int mul, int shift, int coeffNum, int weighted)
    {
        int round = 1 << shift - 1;
        int pos = -1;
        HPtr<byte> scantab = h.Scantable;

        // inverse scan and dequantization
        while (--coeffNum >= 0)
        {
            pos += runBuf[coeffNum];
            if (pos > 63)
                return ErrInvalidData;
            if (weighted != 0)
            {
                // scale by WeightingQuantMatrix8x8 first (9.6.2); c * mul exceeds 32 bits even for conformant coefficients
                long c = (long)(levelBuf[coeffNum] * h.WqMatrix[scantab[pos]] >> 3);
                dst[scantab[pos]] = (short)((c * (long)mul >> 4) + (long)round >> shift);
            }
            else
                dst[scantab[pos]] = (short)(levelBuf[coeffNum] * mul + round >> shift);
        }
        return 0;
    }

    internal static int Dequant(CavsCtx h, Ptr<short> levelBuf, Ptr<byte> runBuf, HPtr<short> dst, int mul, int shift, int coeffNum)
    {
        if (h.WeightingQuant != 0)
            return DequantInternal(h, levelBuf, runBuf, dst, mul, shift, coeffNum, 1);
        return DequantInternal(h, levelBuf, runBuf, dst, mul, shift, coeffNum, 0);
    }

    /// <summary>
    /// decode coefficients from one 8x8 block, dequantize, inverse transform and add them to sample block @param r pointer to 2D VLC
    /// table @param esc_golomb_order escape codes are k-golomb with this order k @param qp quantizer @param dst location of sample
    /// block @param stride line stride in frame buffer
    /// </summary>
    internal static int DecodeResidualBlock(CavsCtx h, BitCtx gb, HPtr<sbyte> r, int escGolombOrder, int qp, HPtr<byte> dst, int stride)
    {
        int i = 0, escCode = 0, level = 0, mask = 0, ret = 0;
        uint levelCode = 0, run = 0;
        Span<short> levelBuf = stackalloc short[65];
        Span<byte> runBuf = stackalloc byte[65];
        HPtr<short> block = h.Block.H();

        for (i = 0; i < 65; i++)
        {
            levelCode = (uint)GetUeCode(gb, r[204]);
            if (levelCode >= (uint)ESCAPE_CODE)
            {
                run = (levelCode - (uint)ESCAPE_CODE >> 1) + 1u;
                if (run > 64u)
                    return ErrInvalidData;
                escCode = GetUeCode(gb, escGolombOrder);
                if (escCode < 0 || escCode > 32767)
                    return ErrInvalidData;

                level = escCode + (run > (uint)r[206] ? 1 : r[(int)(177u + run)]);
                while (r[205] >= 0 && level > r[205])
                    r += 207;
                mask = (int)(0u - (levelCode & 1u));
                level = (level ^ mask) - mask;
            }
            else
            {
                level = r[(int)(levelCode * 3u + 0u)];
                if (level == 0)    // end of block signal
                    break;
                run = (uint)r[(int)(levelCode * 3u + 1u)];
                r += 207 * r[(int)(levelCode * 3u + 2u)];
            }
            levelBuf[i] = (short)level;
            runBuf[i] = (byte)run;
        }
        ret = Dequant(h, levelBuf.P(), runBuf.P(), block, DequantMul[qp], DequantShift[qp], i);
        if (ret >= 0)
            CavsDsp.CavsIdct8Add(dst, block, stride);
        // dequant() can write before it fails, so always clear the block
        block.Clear(64);
        return ret;
    }

    /// <summary>Decode mb_skip_run, table 44 unary (8.4.4.2 a)). @return SkipMbCount</summary>
    internal static int AecMbSkipRun(CavsCtx h)
    {
        int v = 0;

        while (CavsAecDecodeDecision(h.Aec, 0 + Min(v, 3)) == 0)
        {
            if (++v > h.MbWidth * h.MbHeight)
                return ErrInvalidData;
        }
        return v;
    }

    /// <summary>Decode mb_type, table 44 unary mapped by tables 54 and 55 (9.4.2 a) 2))</summary>
    internal static int AecMbTypeP(CavsCtx h)
    {
        int v = 0;

        while (CavsAecDecodeDecision(h.Aec, AEC_MB_TYPE + Min(v, 4)) == 0)
        {
            if (++v > 5 - h.SkipModeFlag)
                return ErrInvalidData;
        }
        return v != 0 ? v - 1 + h.SkipModeFlag : 5;
    }

    /// <summary>Decode mb_type in a B picture (table 45, 8.4.4.2 b)); see table 56.</summary>
    internal static int AecMbTypeB(CavsCtx h)
    {
        int a = (h.Flags & A_AVAIL) != 0 && h.LeftMbType != B_SKIP && h.LeftMbType != B_DIRECT ? 1 : 0;
        int b = (h.Flags & B_AVAIL) != 0 && h.TopMbType[h.Mbx] != B_SKIP && h.TopMbType[h.Mbx] != B_DIRECT ? 1 : 0;
        int v = 0;

        if (CavsAecDecodeDecision(h.Aec, AEC_MB_TYPE + 5 + a + b) == 0)
            return h.SkipModeFlag;
        for (v = 1; CavsAecDecodeDecision(h.Aec, AEC_MB_TYPE + 7 + Min(v, 7)) == 0; v++)
        {
            if (v >= 24 - h.SkipModeFlag)
                return ErrInvalidData;
        }
        return v + h.SkipModeFlag;
    }

    /// <summary>Decode mb_part_type (tables 46 and 57, 8.4.4.2 c)). @return MbPartType, 0 to 3</summary>
    internal static int AecMbPartType(CavsCtx h)
    {
        int b0 = CavsAecDecodeDecision(h.Aec, AEC_MB_PART_TYPE);
        int b1 = CavsAecDecodeDecision(h.Aec, AEC_MB_PART_TYPE + (b0 != 0 ? 2 : 1));

        return b0 << 1 | b1;
    }

    /// <summary>Decode mb_reference_index, table 44 unary (8.4.3 j), 8.4.4.2 f)).</summary>
    internal static int AecRefIndex(CavsCtx h, int ctxInc, int max)
    {
        if (CavsAecDecodeDecision(h.Aec, AEC_MB_REFERENCE_INDEX + ctxInc) != 0)
            return 0;
        if (h.Cur.F.PictType == AV_PICTURE_TYPE_B)
            return 1;
        if (CavsAecDecodeDecision(h.Aec, AEC_MB_REFERENCE_INDEX + 4) != 0)
            return 1;
        for (int v = 2; v <= max; v++)
        {
            if (CavsAecDecodeDecision(h.Aec, AEC_MB_REFERENCE_INDEX + 5) != 0)
                return v;
        }
        return ErrInvalidData;
    }

    /// <summary>
    /// Decode one mv_diff_x or mv_diff_y (table 49, 8.4.4.2 g)); mvda is the magnitude of the same component of the left block's
    /// mv_diff.
    /// </summary>
    internal static int AecMvDiff(CavsCtx h, int @base, int mvda, Ptr<int> diff)
    {
        int v = 0;

        if (CavsAecDecodeDecision(h.Aec, @base + (mvda < 2 ? 0 : mvda < 16 ? 1 : 2)) == 0)
        {
            diff[0] = 0;    // mvdSign is not coded for mvdAbs 0
            return 0;
        }
        if (CavsAecDecodeDecision(h.Aec, @base + 3) == 0)
            v = 1;
        else if (CavsAecDecodeDecision(h.Aec, @base + 4) == 0)
            v = 2;
        else
        {
            int even = CavsAecDecodeDecision(h.Aec, @base + 5);
            int k = 0;

            while (CavsAecDecodeBypass(h.Aec) == 0)
            {
                if (++k > 11)
                    return ErrInvalidData;
            }
            v = (1 << k) - 1;
            while (k-- != 0)
                v += CavsAecDecodeBypass(h.Aec) << k;
            v = 3 + 2 * v + even;
        }
        if (CavsAecDecodeBypass(h.Aec) != 0)    // mvdSign
            v = -v;
        if (v < -4096 || v > 4095)
            return ErrInvalidData;
        diff[0] = v;
        return 0;
    }

    /// <summary>Decode a motion vector's mv_diff pair into the cache that ff_cavs_mv() reads and the next block takes its mvda from.</summary>
    internal static int AecMv(CavsCtx h, int nP)
    {
        Span<int> diff = stackalloc int[1];
        for (int i = 0; i < 2; i++)
        {
            int @base = i != 0 ? AEC_MV_DIFF_Y : AEC_MV_DIFF_X;
            int ret = AecMvDiff(h, @base, Abs(h.Mvd[(int)((uint)nP - 1u) * 2 + i]), diff.P());

            if (ret < 0)
                return ret;
            h.Mvd[nP * 2 + i] = (short)diff[0];
        }
        return 0;
    }

    /// <summary>Decode intra_luma_pred_mode (table 47) and derive IntraLumaPredMode from predIntraPredMode per clause 9.4.4.2 a).</summary>
    internal static int AecIntraLumaPredMode(CavsCtx h, int pred)
    {
        int v = 0;

        while (v < 4 && CavsAecDecodeDecision(h.Aec, AEC_INTRA_LUMA_PRED_MODE + v) == 0)
            v++;

        if (v == 0)
            return pred;
        if (v == 4)    // 4 stands for 0 (9.4.4.2 a) 2))
            v = 0;
        return v < pred ? v : v + 1;
    }

    /// <summary>Decode intra_chroma_pred_mode (table 48, 8.4.4.2 e)). @return IntraChromaPredMode, 0 to 3 (table 60)</summary>
    internal static int AecIntraChromaPredMode(CavsCtx h)
    {
        // a and b of 8.4.4.2 e); non-intra neighbours hold INTRA_C_LP
        int a = (h.Flags & A_AVAIL) != 0 && h.LeftCPredMode != INTRA_C_LP ? 1 : 0;
        int b = (h.Flags & B_AVAIL) != 0 && h.TopCPredMode[h.Mbx] != INTRA_C_LP ? 1 : 0;
        int v = 0;

        if (CavsAecDecodeDecision(h.Aec, AEC_INTRA_CHROMA_PRED_MODE + a + b) == 0)
            v = 0;
        else if (CavsAecDecodeDecision(h.Aec, AEC_INTRA_CHROMA_PRED_MODE + 3) == 0)
            v = 1;
        else
            v = 2 + CavsAecDecodeDecision(h.Aec, AEC_INTRA_CHROMA_PRED_MODE + 3);

        h.LeftCPredMode = v;
        h.TopCPredMode[h.Mbx] = (byte)v;
        return v;
    }

    /// <summary>Decode cbp (table 50, 8.4.4.2 h), clause 9.4.7). @return MbCBP, a six bit mask over the block order numbers</summary>
    internal static int AecCbp(CavsCtx h)
    {
        int left = (h.Flags & A_AVAIL) != 0 ? ~h.LeftCbp : 0;
        int top = (h.Flags & B_AVAIL) != 0 ? ~h.TopCbp[h.Mbx] : 0;
        int cbp = 0;
        int a = 0, b = 0;

        a = left >> 1 & 1;    // left macroblock, block 1
        b = top >> 2 & 1;    // above macroblock, block 2
        cbp |= CavsAecDecodeDecision(h.Aec, AEC_CBP + a + 2 * b) << 0;

        a = ~cbp & 1;    // this macroblock, block 0
        b = top >> 3 & 1;    // above macroblock, block 3
        cbp |= CavsAecDecodeDecision(h.Aec, AEC_CBP + a + 2 * b) << 1;

        a = left >> 3 & 1;    // left macroblock, block 3
        b = ~cbp & 1;    // this macroblock, block 0
        cbp |= CavsAecDecodeDecision(h.Aec, AEC_CBP + a + 2 * b) << 2;

        a = ~cbp >> 2 & 1;    // this macroblock, block 2
        b = ~cbp >> 1 & 1;    // this macroblock, block 1
        cbp |= CavsAecDecodeDecision(h.Aec, AEC_CBP + a + 2 * b) << 3;

        if (CavsAecDecodeDecision(h.Aec, AEC_CBP + 4) != 0)
        {
            if (CavsAecDecodeDecision(h.Aec, AEC_CBP + 5) != 0)
                cbp |= 3 << 4;
            else
                cbp |= 1 << 4 + CavsAecDecodeDecision(h.Aec, AEC_CBP + 5);
        }

        h.LeftCbp = cbp;
        h.TopCbp[h.Mbx] = (byte)cbp;
        return cbp;
    }

    /// <summary>Decode mb_qp_delta (table 44 unary, 8.4.4.2 i)) and map the code number to the signed delta of clause 9.4.8.</summary>
    internal static int AecMbQpDelta(CavsCtx h, Ptr<int> delta)
    {
        int ctx = AEC_MB_QP_DELTA + (h.PrevDeltaQp != 0 ? 1 : 0);
        int v = 0;

        while (CavsAecDecodeDecision(h.Aec, ctx) == 0)
        {
            v++;
            ctx = AEC_MB_QP_DELTA + (v == 1 ? 2 : 3);
            if (v > 64)
                return ErrInvalidData;
        }

        if (v != 0)
            v = (v & 1) != 0 ? (v + 1) / 2 : -((v + 1) / 2);
        if (v < -32 || v > 31)
            return ErrInvalidData;
        delta[0] = v;
        return 0;
    }

    /// <summary>
    /// Decode the trans_coefficient pairs of one 8x8 block (8.4.4.2 j) and k)). @param chroma selects the chroma half of the context
    /// sets of table 51
    /// </summary>
    internal static int DecodeResidualBlockAec(CavsCtx h, int chroma, int qp, HPtr<byte> dst, int stride)
    {
        Span<short> levelBuf = stackalloc short[65];
        Span<byte> runBuf = stackalloc byte[65];
        HPtr<short> block = h.Block.H();
        int lmax = 0, pos = 0, i = 0, @base = 0, ret = 0;

        if (h.PicStructure != 0)
            @base = chroma != 0 ? AEC_COEFF_FRAME_CHROMA : AEC_COEFF_FRAME_LUMA;
        else
            @base = chroma != 0 ? AEC_COEFF_FIELD_CHROMA : AEC_COEFF_FIELD_LUMA;

        for (i = 0; i < 65; i++)
        {
            int pri = CavsAecPriIdx[Min(lmax, 5)];
            int ctxLvl = CavsAecCtxIdx(@base, AEC_COEFF_NUM_CTX, pri * 3 - (pri != 0 ? 1 : 0));
            int ctxRun = CavsAecCtxIdx(@base + AEC_COEFF_RUN, AEC_COEFF_RUN_NUM_CTX, pri * 4);
            int absLevel = 0, runVal = 0;

            if (ctxLvl < 0 || ctxRun < 0)
                return Min(ctxLvl, ctxRun);
            if (GetBitsLeft(h.Gb) <= 0)
                return ErrInvalidData;
            // coeffLevel, table 44 unary; secIdx as in IEEE 1857-2023 table 36, whose lMax == 0 column has no secIdx 2
            if (lmax == 0)
            {
                absLevel = 0;
                if (CavsAecDecodeDecision(h.Aec, ctxLvl) == 0)
                {
                    do
                    {
                        absLevel++;
                        if (absLevel >= CAVS_MAX_ABS_LEVEL)
                            return ErrInvalidData;
                    }
                    while (CavsAecDecodeDecision(h.Aec, ctxLvl + 1) == 0);
                }
                absLevel++;    // clause 9.5.2 a)
            }
            else
            {
                int ctxW = CavsAecCtxIdx(@base, AEC_COEFF_NUM_CTX, 14 + (pos >> 1));
                if (ctxW < 0)
                    return ctxW;
                if (CavsAecDecodeDecisionW(h.Aec, ctxLvl, ctxW) != 0)
                {
                    break;    // AbsLevel 0, end of block
                }
                absLevel = 1;
                if (CavsAecDecodeDecision(h.Aec, ctxLvl + 1) == 0)
                {
                    do
                    {
                        absLevel++;
                        if (absLevel > CAVS_MAX_ABS_LEVEL)
                            return ErrInvalidData;
                    }
                    while (CavsAecDecodeDecision(h.Aec, ctxLvl + 2) == 0);
                }
            }

            if (CavsAecDecodeBypass(h.Aec) != 0)
                levelBuf[i] = (short)-absLevel;
            else
                levelBuf[i] = (short)absLevel;
            if (levelBuf[i] < -CAVS_MAX_ABS_LEVEL || levelBuf[i] >= CAVS_MAX_ABS_LEVEL)
                return ErrInvalidData;

            ctxRun += absLevel > 1 ? 2 : 0;
            runVal = 0;
            if (CavsAecDecodeDecision(h.Aec, ctxRun) == 0)
            {
                do
                {
                    runVal++;
                    if (runVal > 64)
                        return ErrInvalidData;
                }
                while (CavsAecDecodeDecision(h.Aec, ctxRun + 1) == 0);
            }
            runBuf[i] = (byte)(runVal + 1);    // scan positions consumed, 9.5.3 b)

            // lMax is updated with this coefficient before the next pair
            lmax = Max(lmax, absLevel);
            pos = Min(pos + runVal + 1, 63);
        }

        ret = Dequant(h, levelBuf.P(), runBuf.P(), block, DequantMul[qp], DequantShift[qp], i);
        if (ret >= 0)
            CavsDsp.CavsIdct8Add(dst, block, stride);
        block.Clear(64);
        return ret;
    }

    /// <summary>
    /// Tell whether the byte aligned 00 00 01 at @p offset is a start code: in a de-emulated payload it may be a coincidence (annex
    /// A).
    /// </summary>
    internal static int IsStartCodeOffset(CavsCtx h, int offset)
    {
        int lo = 0, hi = h.NbStcOffset;

        if (h.Deemulated == 0)
            return 1;
        // stc_offset[] is sorted; a crafted payload can hold one every 4 bytes
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;

            if (h.StcOffset[mid] == (uint)offset)
                return 1;
            if (h.StcOffset[mid] < (uint)offset)
                lo = mid + 1;
            else
                hi = mid;
        }
        return 0;
    }

    /// <summary>
    /// Position the reader on the first start code prefix at or after @p offset, or near the end of the buffer when there is none.
    /// @return 1 if a start code prefix was found
    /// </summary>
    internal static int SeekToStartCode(CavsCtx h, int offset)
    {
        BitCtx gb = h.Gb;
        HPtr<byte> buf = gb.Buffer;
        int size = gb.SizeInBits >> 3;
        int i = offset;

        for (; i + 2 < size; i++)
        {
            if (buf[i] == 0 && buf[i + 1] == 0 && buf[i + 2] == 1 && IsStartCodeOffset(h, i) != 0)
                break;
        }
        SkipBitsLong(gb, i * 8 - GetBitsCount(gb));
        return i + 2 < size ? 1 : 0;
    }

    /// <summary>
    /// Position the reader on the start code that ends an AEC slice: the first one at or after the slice's own payload. The reader
    /// position is not reliable: the arithmetic decoder's look ahead has run past it.
    /// </summary>
    internal static void AecEndOfSlice(CavsCtx h)
    {
        // release gb; check_for_slice() waits for this
        h.AecActive = 0;

        SeekToStartCode(h, h.AecStart);
    }

    /// <summary>
    /// Read mb_qp_delta when the macroblock has coefficients and the picture's qp is not fixed, and keep PreviousDeltaQP for the AEC
    /// contexts (clause 9.4.8).
    /// </summary>
    internal static int DecodeMbQpDelta(CavsCtx h)
    {
        Span<int> delta = stackalloc int[1];

        if (h.Cbp != 0 && h.QpFixed == 0)
        {
            if (h.AecEnable != 0)
            {
                int ret = AecMbQpDelta(h, delta.P());
                if (ret < 0)
                    return ret;
            }
            else
                delta[0] = GetSeGolomb(h.Gb);
            h.Qp = (int)((uint)h.Qp + (uint)delta[0] & 63u);
        }
        h.PrevDeltaQp = delta[0];
        return 0;
    }

    /// <summary>Decode one 8x8 block's residual with the picture's entropy coder.</summary>
    internal static int DecodeResidual(CavsCtx h, HPtr<sbyte> r, int escGolombOrder, int chroma, int qp, HPtr<byte> dst, int stride)
    {
        if (h.AecEnable != 0)
            return DecodeResidualBlockAec(h, chroma, qp, dst, stride);
        return DecodeResidualBlock(h, h.Gb, r, escGolombOrder, qp, dst, stride);
    }

    internal static int DecodeResidualChroma(CavsCtx h)
    {
        int qpCb = CavsChromaQpOf(h, h.Qp, 0);
        int qpCr = CavsChromaQpOf(h, h.Qp, 1);
        int ret = 0;

        if ((h.Cbp & 1 << 4) != 0)
        {
            ret = DecodeResidual(h, ChromaDec.H(), 0, 1, qpCb, h.Cu, h.CStride);
            if (ret < 0)
                return ret;
        }
        if ((h.Cbp & 1 << 5) != 0)
        {
            ret = DecodeResidual(h, ChromaDec.H(), 0, 1, qpCr, h.Cv, h.CStride);
            if (ret < 0)
                return ret;
        }
        return 0;
    }

    internal static int DecodeResidualInter(CavsCtx h)
    {
        int block = 0, ret = 0;

        if (h.AecEnable != 0)
            h.Cbp = AecCbp(h);
        else
        {
            // get coded block pattern
            int cbp = GetUeGolomb(h.Gb);
            if ((uint)cbp > 63u)
                return ErrInvalidData;
            h.Cbp = CbpTab[cbp * 2 + 1];
        }
        ret = DecodeMbQpDelta(h);
        if (ret < 0)
            return ret;
        for (block = 0; block < 4; block++)
        {
            if ((h.Cbp & 1 << block) != 0)
            {
                ret = DecodeResidual(h, InterDec.H(), 0, 0, h.Qp, h.Cy + h.LumaScan[block], h.LStride);
                if (ret < 0)
                    return ret;
            }
        }

        return DecodeResidualChroma(h);
    }

    internal static void SetMvIntra(CavsCtx h)
    {
        h.Mv[5] = new CavsVector { X = 0, Y = 0, Dist = 1, Ref = REF_INTRA, RefIdx = 0 };
        SetMvs(h.Mv.H(5), BLK_16X16);
        h.Mv[17] = new CavsVector { X = 0, Y = 0, Dist = 1, Ref = REF_INTRA, RefIdx = 0 };
        SetMvs(h.Mv.H(17), BLK_16X16);
        if (h.Cur.F.PictType != AV_PICTURE_TYPE_B)
            h.ColTypeBase[h.Mbidx] = I_8X8;
    }

    internal static int DecodeMbI(CavsCtx h, int cbpCode)
    {
        BitCtx gb = h.Gb;
        Span<int> predModeUv = stackalloc int[1];
        int block = 0;
        Span<byte> top = stackalloc byte[18];
        HPtr<byte> left = default;
        HPtr<byte> d = default;
        int ret = 0;

        CavsInitMb(h);
        h.LeftMbType = I_8X8;
        h.TopMbType[h.Mbx] = I_8X8;

        // get intra prediction modes from stream
        for (block = 0; block < 4; block++)
        {
            int nA = 0, nB = 0, predpred = 0;
            int pos = Scan3x3[block];

            nA = h.PredModeY[pos - 1];
            nB = h.PredModeY[pos - 3];
            predpred = Min(nA, nB);
            if (predpred == NOT_AVAIL)    // if either is not available
                predpred = INTRA_L_LP;
            if (h.AecEnable != 0)
                predpred = AecIntraLumaPredMode(h, predpred);
            else if (GetBits1(gb) == 0)
            {
                int remMode = (int)GetBits(gb, 2);
                predpred = remMode + (remMode >= predpred ? 1 : 0);
            }
            h.PredModeY[pos] = predpred;
        }
        if (h.AecEnable != 0)
            predModeUv[0] = AecIntraChromaPredMode(h);
        else
        {
            predModeUv[0] = GetUeGolomb31(gb);
            if ((uint)predModeUv[0] > 6u)
                return ErrInvalidData;
        }
        CavsModifyMbI(h, predModeUv.P());

        // get coded block pattern
        if (h.AecEnable != 0)
        {
            // under AEC an intra MB codes cbp too (table 26, clause 9.4.7)
            h.Cbp = AecCbp(h);
        }
        else
        {
            // an I picture's second field codes cbp in mb_type (9.4.2 a) 2))
            if (h.Cur.F.PictType == AV_PICTURE_TYPE_I && h.Field == 0)
                cbpCode = GetUeGolomb(gb);
            if ((uint)cbpCode > 63u)
                return ErrInvalidData;
            h.Cbp = CbpTab[cbpCode * 2];
        }
        ret = DecodeMbQpDelta(h);
        if (ret < 0)
            return ret;

        // luma intra prediction interleaved with residual decode/transform/add
        for (block = 0; block < 4; block++)
        {
            d = h.Cy + h.LumaScan[block];
            left = CavsLoadIntraPredLuma(h, top.P(), block);
            CavsDsp.PredLuma(h.PredModeY[Scan3x3[block]], d, top.P(), left, h.LStride);
            if ((h.Cbp & 1 << block) != 0)
            {
                ret = DecodeResidual(h, IntraDec.H(), 1, 0, h.Qp, d, h.LStride);
                if (ret < 0)
                    return ret;
            }
        }

        // chroma intra prediction
        CavsLoadIntraPredChroma(h);
        CavsDsp.PredChroma(predModeUv[0], h.Cu, h.TopBorderU + h.Mbx * 10, h.LeftBorderU.H(), h.CStride);
        CavsDsp.PredChroma(predModeUv[0], h.Cv, h.TopBorderV + h.Mbx * 10, h.LeftBorderV.H(), h.CStride);

        ret = DecodeResidualChroma(h);
        if (ret < 0)
            return ret;
        CavsFilter(h, I_8X8);
        SetMvIntra(h);
        return 0;
    }

    internal static void SetIntraModeDefault(CavsCtx h)
    {
        if (h.StreamRevision > 0)
        {
            h.PredModeY[3] = h.PredModeY[6] = NOT_AVAIL;
            h.TopPredY[h.Mbx * 2 + 0] = h.TopPredY[h.Mbx * 2 + 1] = NOT_AVAIL;
        }
        else
        {
            h.PredModeY[3] = h.PredModeY[6] = INTRA_L_LP;
            h.TopPredY[h.Mbx * 2 + 0] = h.TopPredY[h.Mbx * 2 + 1] = INTRA_L_LP;
        }
    }

    /// <summary>
    /// Read one mb_reference_index and turn it into a reference list index (table 26, clauses 7.2.5 and 9.4.5). Table 26 misprints
    /// the presence predicate's brackets; GB/T 20090.2-2013 table 27 and IEEE 1857-2023 clause 7.1.5 both print it as implemented
    /// here.
    /// </summary>
    internal static int DecodeRefIndex(CavsCtx h, int list, int nP)
    {
        int @base = h.RefBase[list];
        // NumberOfReference of one direction, clause 9.4.5 figures 15 to 20
        int max = h.PicStructure == 0 && h.Cur.F.PictType == AV_PICTURE_TYPE_P ? 3 : 1;
        int idx = 0;

        if (h.RefFlag == 0 && (h.Cur.F.PictType == AV_PICTURE_TYPE_P || (h.Cur.F.PictType == AV_PICTURE_TYPE_B && h.PicStructure == 0)))
        {
            if (h.AecEnable != 0)
            {
                // a and b of 8.4.4.2 f); unavailable, intra and derived neighbours carry index 0
                int a = h.Mv[(int)((uint)nP - 1u)].RefIdx > 0 ? 1 : 0;
                int b = h.Mv[(int)((uint)nP - 4u)].RefIdx > 0 ? 1 : 0;

                idx = AecRefIndex(h, a + 2 * b, max);
                if (idx < 0)
                    return idx;
            }
            else
                idx = (int)GetBits(h.Gb, max > 1 ? 2 : 1);
        }
        h.Mv[nP].Ref = (short)(@base + idx);
        h.Mv[nP].RefIdx = (short)idx;
        return @base + idx;
    }

    /// <summary>Decode one motion vector: under AEC its mv_diff must be read before ff_cavs_mv() overwrites the cache its context comes from.</summary>
    internal static int DecodeMv(CavsCtx h, int nP, int nC, int mode, int size, int @ref)
    {
        if (h.AecEnable != 0 && mode < MV_PRED_PSKIP)
        {
            int ret = AecMv(h, nP);
            if (ret < 0)
                return ret;
        }
        CavsMv(h, nP, nC, mode, size, @ref);
        return 0;
    }

    /// <summary>what the AEC contexts of later macroblocks read about this one (8.4.4.2)</summary>
    internal static void SetInterMbCtx(CavsCtx h, int mbType, int skip)
    {
        h.LeftMbType = mbType;
        h.TopMbType[h.Mbx] = (byte)mbType;
        h.LeftCPredMode = INTRA_C_LP;
        h.TopCPredMode[h.Mbx] = INTRA_C_LP;
        if (skip != 0)
        {
            h.LeftCbp = 0;
            h.TopCbp[h.Mbx] = 0;
            h.PrevDeltaQp = 0;
        }
    }

    internal static int DecodeMbP(CavsCtx h, int mbType)
    {
        Span<int> @ref = stackalloc int[4];
        int ret = 0;

        CavsInitMb(h);
        SetInterMbCtx(h, mbType, mbType == P_SKIP ? 1 : 0);
        switch ((uint)mbType)
        {
            // PFieldSkip predicts from the reference marked 1, the same parity field of the previous frame (9.9.1 a) 1))
            case (uint)P_SKIP:
                ret = DecodeMv(h, MV_FWD_X0, MV_FWD_C2, MV_PRED_PSKIP, BLK_16X16, h.RefBase[0] + h.PFieldSkip);
                if (ret < 0)
                    return ret;
                break;
            case (uint)P_16X16:
                ret = DecodeRefIndex(h, 0, MV_FWD_X0);
                if (ret < 0)
                    return ret;
                @ref[0] = ret;
                ret = DecodeMv(h, MV_FWD_X0, MV_FWD_C2, MV_PRED_MEDIAN, BLK_16X16, @ref[0]);
                if (ret < 0)
                    return ret;
                break;
            case (uint)P_16X8:
                ret = DecodeRefIndex(h, 0, MV_FWD_X0);
                if (ret < 0)
                    return ret;
                @ref[0] = ret;
                ret = DecodeRefIndex(h, 0, MV_FWD_X2);
                if (ret < 0)
                    return ret;
                @ref[2] = ret;
                ret = DecodeMv(h, MV_FWD_X0, MV_FWD_C2, MV_PRED_TOP, BLK_16X8, @ref[0]);
                if (ret < 0)
                    return ret;
                ret = DecodeMv(h, MV_FWD_X2, MV_FWD_A1, MV_PRED_LEFT, BLK_16X8, @ref[2]);
                if (ret < 0)
                    return ret;
                break;
            case (uint)P_8X16:
                ret = DecodeRefIndex(h, 0, MV_FWD_X0);
                if (ret < 0)
                    return ret;
                @ref[0] = ret;
                ret = DecodeRefIndex(h, 0, MV_FWD_X1);
                if (ret < 0)
                    return ret;
                @ref[1] = ret;
                ret = DecodeMv(h, MV_FWD_X0, MV_FWD_B3, MV_PRED_LEFT, BLK_8X16, @ref[0]);
                if (ret < 0)
                    return ret;
                ret = DecodeMv(h, MV_FWD_X1, MV_FWD_C2, MV_PRED_TOPRIGHT, BLK_8X16, @ref[1]);
                if (ret < 0)
                    return ret;
                break;
            case (uint)P_8X8:
                ret = DecodeRefIndex(h, 0, MV_FWD_X0);
                if (ret < 0)
                    return ret;
                @ref[0] = ret;
                ret = DecodeRefIndex(h, 0, MV_FWD_X1);
                if (ret < 0)
                    return ret;
                @ref[1] = ret;
                ret = DecodeRefIndex(h, 0, MV_FWD_X2);
                if (ret < 0)
                    return ret;
                @ref[2] = ret;
                ret = DecodeRefIndex(h, 0, MV_FWD_X3);
                if (ret < 0)
                    return ret;
                @ref[3] = ret;
                ret = DecodeMv(h, MV_FWD_X0, MV_FWD_B3, MV_PRED_MEDIAN, BLK_8X8, @ref[0]);
                if (ret < 0)
                    return ret;
                ret = DecodeMv(h, MV_FWD_X1, MV_FWD_C2, MV_PRED_MEDIAN, BLK_8X8, @ref[1]);
                if (ret < 0)
                    return ret;
                ret = DecodeMv(h, MV_FWD_X2, MV_FWD_X1, MV_PRED_MEDIAN, BLK_8X8, @ref[2]);
                if (ret < 0)
                    return ret;
                ret = DecodeMv(h, MV_FWD_X3, MV_FWD_X0, MV_PRED_MEDIAN, BLK_8X8, @ref[3]);
                if (ret < 0)
                    return ret;
                break;
            default:
                return ErrInvalidData;
        }
        CavsInter(h, mbType);
        SetIntraModeDefault(h);
        StoreMvs(h);
        if (mbType != P_SKIP)
        {
            ret = DecodeResidualInter(h);
            if (ret < 0)
                return ret;
        }
        CavsFilter(h, mbType);
        h.ColTypeBase[h.Mbidx] = (byte)mbType;
        return 0;
    }

    internal static int DecodeMbB(CavsCtx h, int mbType)
    {
        int block = 0;
        Span<int> subType = stackalloc int[4];
        int flags = 0;
        Span<int> @ref = stackalloc int[8];
        int ret = 0;
        // the co-located macroblock of an enhanced second field is the one at the same position in the first field (clause 9.9.1 b) 1))
        int col = h.Mbidx - (h.BFieldEnhanced != 0 && h.Field != 0 ? h.MbWidth * h.MbHeight / 2 : 0);

        CavsInitMb(h);
        SetInterMbCtx(h, mbType, mbType == B_SKIP ? 1 : 0);

        // reset all MVs
        h.Mv[5] = new CavsVector { X = 0, Y = 0, Dist = 1, Ref = REF_DIR, RefIdx = 0 };
        SetMvs(h.Mv.H(5), BLK_16X16);
        h.Mv[17] = new CavsVector { X = 0, Y = 0, Dist = 1, Ref = REF_DIR, RefIdx = 0 };
        SetMvs(h.Mv.H(17), BLK_16X16);
        switch ((uint)mbType)
        {
            case (uint)B_SKIP:
            case (uint)B_DIRECT:
                if (h.ColTypeBase[col] == 0)
                {
                    // intra MB at co-location: in-plane prediction (9.9.1 b) 1))
                    CavsMv(h, MV_FWD_X0, MV_FWD_C2, MV_PRED_BSKIP, BLK_16X16, h.RefBase[0]);
                    CavsMv(h, MV_BWD_X0, MV_BWD_C2, MV_PRED_BSKIP, BLK_16X16, h.RefBase[1]);
                }
                else
                {
                    // direct prediction from co-located P MB, block-wise
                    for (block = 0; block < 4; block++)
                        MvPredDirect(h, h.Mv.H(MvScan[block]), h.ColMv + (col * 4 + block));
                }
                break;
            case (uint)B_FWD_16X16:
                ret = DecodeRefIndex(h, 0, MV_FWD_X0);
                if (ret < 0)
                    return ret;
                @ref[0] = ret;
                ret = DecodeMv(h, MV_FWD_X0, MV_FWD_C2, MV_PRED_MEDIAN, BLK_16X16, @ref[0]);
                if (ret < 0)
                    return ret;
                break;
            case (uint)B_SYM_16X16:
                ret = DecodeRefIndex(h, 0, MV_FWD_X0);
                if (ret < 0)
                    return ret;
                @ref[0] = ret;
                ret = DecodeMv(h, MV_FWD_X0, MV_FWD_C2, MV_PRED_MEDIAN, BLK_16X16, @ref[0]);
                if (ret < 0)
                    return ret;
                MvPredSym(h, h.Mv.H(5), BLK_16X16);
                break;
            case (uint)B_BWD_16X16:
                ret = DecodeRefIndex(h, 1, MV_BWD_X0);
                if (ret < 0)
                    return ret;
                @ref[4] = ret;
                ret = DecodeMv(h, MV_BWD_X0, MV_BWD_C2, MV_PRED_MEDIAN, BLK_16X16, @ref[4]);
                if (ret < 0)
                    return ret;
                break;
            case (uint)B_8X8:
                flags = 0;
                for (block = 0; block < 4; block++)
                {
                    if (h.AecEnable != 0)
                        subType[block] = AecMbPartType(h);
                    else
                        subType[block] = (int)GetBits(h.Gb, 2);
                }
                // all forward reference indices come first (table 26)
                for (block = 0; block < 4; block++)
                {
                    if (subType[block] == B_SUB_FWD || subType[block] == B_SUB_SYM)
                    {
                        ret = DecodeRefIndex(h, 0, MvScan[block]);
                        if (ret < 0)
                            return ret;
                        @ref[block] = ret;
                    }
                }
                for (block = 0; block < 4; block++)
                {
                    if (subType[block] == B_SUB_BWD)
                    {
                        ret = DecodeRefIndex(h, 1, MvScan[block] + MV_BWD_OFFS);
                        if (ret < 0)
                            return ret;
                        @ref[4 + block] = ret;
                    }
                }
                for (block = 0; block < 4; block++)
                {
                    switch ((uint)subType[block])
                    {
                        case (uint)B_SUB_DIRECT:
                            if (h.ColTypeBase[col] == 0)
                            {
                                // intra MB at co-location, do in-plane prediction
                                if (flags == 0)
                                {
                                    // if col-MB is a Intra MB, current Block size is 16x16.
                                    // AVS standard section 9.9.1
                                    if (block > 0)
                                    {
                                        h.Mv[7] = h.Mv[5];
                                        h.Mv[19] = h.Mv[17];
                                    }
                                    CavsMv(h, MV_FWD_X0, MV_FWD_C2, MV_PRED_BSKIP, BLK_8X8, h.RefBase[0]);
                                    CavsMv(h, MV_FWD_X0 + MV_BWD_OFFS, MV_FWD_C2 + MV_BWD_OFFS, MV_PRED_BSKIP, BLK_8X8, h.RefBase[1]);
                                    if (block > 0)
                                    {
                                        flags = MvScan[block];
                                        h.Mv[flags] = h.Mv[5];
                                        h.Mv[flags + MV_BWD_OFFS] = h.Mv[17];
                                        h.Mv[5] = h.Mv[7];
                                        h.Mv[17] = h.Mv[19];
                                    }
                                    else
                                        flags = MV_FWD_X0;
                                }
                                else
                                {
                                    h.Mv[MvScan[block]] = h.Mv[flags];
                                    h.Mv[MvScan[block] + MV_BWD_OFFS] = h.Mv[flags + MV_BWD_OFFS];
                                }
                            }
                            else
                                MvPredDirect(h, h.Mv.H(MvScan[block]), h.ColMv + (col * 4 + block));
                            break;
                        case (uint)B_SUB_FWD:
                            ret = DecodeMv(h, MvScan[block], MvScan[block] - 3, MV_PRED_MEDIAN, BLK_8X8, @ref[block]);
                            if (ret < 0)
                                return ret;
                            break;
                        case (uint)B_SUB_SYM:
                            ret = DecodeMv(h, MvScan[block], MvScan[block] - 3, MV_PRED_MEDIAN, BLK_8X8, @ref[block]);
                            if (ret < 0)
                                return ret;
                            MvPredSym(h, h.Mv.H(MvScan[block]), BLK_8X8);
                            break;
                    }
                }
                for (block = 0; block < 4; block++)
                {
                    if (subType[block] == B_SUB_BWD)
                    {
                        ret = DecodeMv(h, MvScan[block] + MV_BWD_OFFS, MvScan[block] + MV_BWD_OFFS - 3, MV_PRED_MEDIAN, BLK_8X8, @ref[4 + block]);
                        if (ret < 0)
                            return ret;
                    }
                }
                break;
            default:
                if (mbType <= B_SYM_16X16)
                    return ErrInvalidData;
                flags = CavsPartitionFlags[mbType];
                if (((uint)mbType & 1u) != 0)    // 16x8 macroblock types
                {
                    if ((flags & FWD0) != 0)
                    {
                        ret = DecodeRefIndex(h, 0, MV_FWD_X0);
                        if (ret < 0)
                            return ret;
                        @ref[0] = ret;
                    }
                    if ((flags & FWD1) != 0)
                    {
                        ret = DecodeRefIndex(h, 0, MV_FWD_X2);
                        if (ret < 0)
                            return ret;
                        @ref[2] = ret;
                    }
                    if ((flags & BWD0) != 0)
                    {
                        ret = DecodeRefIndex(h, 1, MV_BWD_X0);
                        if (ret < 0)
                            return ret;
                        @ref[4] = ret;
                    }
                    if ((flags & BWD1) != 0)
                    {
                        ret = DecodeRefIndex(h, 1, MV_BWD_X2);
                        if (ret < 0)
                            return ret;
                        @ref[4 + 2] = ret;
                    }
                    if ((flags & FWD0) != 0)
                    {
                        ret = DecodeMv(h, MV_FWD_X0, MV_FWD_C2, MV_PRED_TOP, BLK_16X8, @ref[0]);
                        if (ret < 0)
                            return ret;
                    }
                    if ((flags & SYM0) != 0)
                        MvPredSym(h, h.Mv.H(5), BLK_16X8);
                    if ((flags & FWD1) != 0)
                    {
                        ret = DecodeMv(h, MV_FWD_X2, MV_FWD_A1, MV_PRED_LEFT, BLK_16X8, @ref[2]);
                        if (ret < 0)
                            return ret;
                    }
                    if ((flags & SYM1) != 0)
                        MvPredSym(h, h.Mv.H(9), BLK_16X8);
                    if ((flags & BWD0) != 0)
                    {
                        ret = DecodeMv(h, MV_BWD_X0, MV_BWD_C2, MV_PRED_TOP, BLK_16X8, @ref[4]);
                        if (ret < 0)
                            return ret;
                    }
                    if ((flags & BWD1) != 0)
                    {
                        ret = DecodeMv(h, MV_BWD_X2, MV_BWD_A1, MV_PRED_LEFT, BLK_16X8, @ref[4 + 2]);
                        if (ret < 0)
                            return ret;
                    }
                }
                else
                {
                    if ((flags & FWD0) != 0)
                    {
                        ret = DecodeRefIndex(h, 0, MV_FWD_X0);
                        if (ret < 0)
                            return ret;
                        @ref[0] = ret;
                    }
                    if ((flags & FWD1) != 0)
                    {
                        ret = DecodeRefIndex(h, 0, MV_FWD_X1);
                        if (ret < 0)
                            return ret;
                        @ref[1] = ret;
                    }
                    if ((flags & BWD0) != 0)
                    {
                        ret = DecodeRefIndex(h, 1, MV_BWD_X0);
                        if (ret < 0)
                            return ret;
                        @ref[4] = ret;
                    }
                    if ((flags & BWD1) != 0)
                    {
                        ret = DecodeRefIndex(h, 1, MV_BWD_X1);
                        if (ret < 0)
                            return ret;
                        @ref[4 + 1] = ret;
                    }
                    if ((flags & FWD0) != 0)
                    {
                        ret = DecodeMv(h, MV_FWD_X0, MV_FWD_B3, MV_PRED_LEFT, BLK_8X16, @ref[0]);
                        if (ret < 0)
                            return ret;
                    }
                    if ((flags & SYM0) != 0)
                        MvPredSym(h, h.Mv.H(5), BLK_8X16);
                    if ((flags & FWD1) != 0)
                    {
                        ret = DecodeMv(h, MV_FWD_X1, MV_FWD_C2, MV_PRED_TOPRIGHT, BLK_8X16, @ref[1]);
                        if (ret < 0)
                            return ret;
                    }
                    if ((flags & SYM1) != 0)
                        MvPredSym(h, h.Mv.H(6), BLK_8X16);
                    if ((flags & BWD0) != 0)
                    {
                        ret = DecodeMv(h, MV_BWD_X0, MV_BWD_B3, MV_PRED_LEFT, BLK_8X16, @ref[4]);
                        if (ret < 0)
                            return ret;
                    }
                    if ((flags & BWD1) != 0)
                    {
                        ret = DecodeMv(h, MV_BWD_X1, MV_BWD_C2, MV_PRED_TOPRIGHT, BLK_8X16, @ref[4 + 1]);
                        if (ret < 0)
                            return ret;
                    }
                }
                break;
        }
        CavsInter(h, mbType);
        SetIntraModeDefault(h);
        if (mbType != B_SKIP)
        {
            ret = DecodeResidualInter(h);
            if (ret < 0)
                return ret;
        }
        CavsFilter(h, mbType);

        return 0;
    }

    /// <summary>
    /// Decode one macroblock of a P or B coded macroblock layer, table 25. @param skip_count what is left of the current mb_skip_run,
    /// or -1 when the next macroblock position starts a new one
    /// </summary>
    internal static int DecodeMbPbLayer(CavsCtx h, Ptr<int> skipCount)
    {
        bool b = h.Cur.F.PictType == AV_PICTURE_TYPE_B;
        int skip = b ? B_SKIP : P_SKIP;
        int last = b ? B_8X8 : P_8X8;
        int mbType = 0;
        bool skipped = false;
        int ret = 0;

        if (h.SkipModeFlag != 0 && skipCount[0] < 0)
        {
            if (h.AecEnable != 0)
                skipCount[0] = AecMbSkipRun(h);
            else
            {
                if (GetBitsLeft(h.Gb) < 1)
                    return ErrInvalidData;
                skipCount[0] = GetUeGolomb(h.Gb);
            }
            if (skipCount[0] < 0)
                return ErrInvalidData;
        }
        skipped = h.SkipModeFlag != 0 && skipCount[0]-- != 0;
        if (skipped)
            mbType = skip;
        else if (h.AecEnable != 0)
        {
            ret = b ? AecMbTypeB(h) : AecMbTypeP(h);
            if (ret < 0)
                return ret;
            mbType = (int)((uint)ret + (uint)skip);
        }
        else
        {
            if (GetBitsLeft(h.Gb) < 1)
                return ErrInvalidData;
            mbType = (int)((uint)GetUeGolomb(h.Gb) + (uint)skip + (uint)h.SkipModeFlag);
        }
        if (mbType > last)
            ret = DecodeMbI(h, (int)((uint)mbType - (uint)last - 1u));
        else
            ret = b ? DecodeMbB(h, mbType) : DecodeMbP(h, mbType);
        if (ret < 0)
            return ret;
        // the stuffing bit follows a coded MB and the last one of a skip run
        if (h.AecEnable != 0 && (!skipped || skipCount[0] == 0) && CavsAecDecodeStuffingBit(h.Aec) != 0)
            AecEndOfSlice(h);
        return 0;
    }

    internal static int DecodeSliceHeader(CavsCtx h, BitCtx gb)
    {
        int mby = h.Stc;

        // over 2800 lines MbRow carries high bits here (clause 7.2.4)
        if (h.Height > 2800)
        {
            mby += (int)(GetBits(gb, 3) << 7);    // slice_vertical_position_extension
        }

        if (mby >= h.MbHeight)
            return ErrInvalidData;

        h.Mby = mby;
        h.Mbidx = h.Mby * h.MbWidth;
        // the second field's first slice jumps to MbHeight / 2 (clause 3.24)
        CavsSetMbRow(h);

        // mark top macroblocks as unavailable
        h.Flags &= ~(B_AVAIL | C_AVAIL);
        if (h.PicQpFixed == 0)
        {
            h.QpFixed = (int)GetBits1(gb);
            h.Qp = (int)GetBits(gb, 6);
        }
        // inter frame or second slice can have weighting params
        if (h.Cur.F.PictType != AV_PICTURE_TYPE_I || (h.PicStructure == 0 && h.Mbidx >= h.MbWidth * h.MbHeight / 2))
        {
            if (GetBits1(gb) != 0)    // slice_weighting_flag
                return ErrPatchWelcome;
        }
        return 0;
    }

    internal static int CheckForSlice(CavsCtx h)
    {
        BitCtx gb = h.Gb;
        int align = 0;
        int ret = 0;

        if (h.Mbx != 0)
            return 0;
        // an AEC slice ends with its stuffing bit, not at a start code (7.2.4)
        if (h.AecEnable != 0 && h.AecActive != 0)
            return 0;
        for (;;)
        {
            int peek = 0;
            int stc = 0;

            align = -GetBitsCount(gb) & 7;
            // check for stuffing byte
            if (align == 0 && ShowBits(gb, 8) == 128u)
                align = 8;
            if ((ShowBitsLong(gb, 24 + align) & 16777215u) != 1u)
                return 0;
            if (IsStartCodeOffset(h, GetBitsCount(gb) + align >> 3) == 0)
                return 0;
            peek = (GetBitsCount(gb) + align >> 3) + 3;
            stc = peek < gb.SizeInBits >> 3 ? gb.Buffer[peek] : 0;
            if (stc > (SLICE_MAX_START_CODE & 255))
            {
                // video_sequence() places extension_and_user_data(1) between the picture header and picture_data() (table 13)
                if (stc != (USER_START_CODE & 255) && stc != (EXT_START_CODE & 255))
                {
                    // any other unit ends the picture's data; leave it to the caller
                    h.PicDataEnd = 1;
                    return 0;
                }
                if (SeekToStartCode(h, peek + 1) == 0)
                {
                    h.PicDataEnd = 1;
                    return 0;
                }
                continue;
            }
            SkipBitsLong(gb, 32 + align);
            h.Stc = stc;
            ret = DecodeSliceHeader(h, gb);
            if (ret < 0)
                return ret;
            if (h.AecEnable != 0)
            {
                // aec_byte_alignment_bit padding, then 8.4.1
                AlignGetBits(gb);
                h.AecStart = GetBitsCount(gb) >> 3;
                CavsAecInit(h.Aec, gb);
                h.AecActive = 1;
                h.PrevDeltaQp = 0;    // reset with PreviousQP, clause 9.3
            }
            return 1;
        }
    }

    /// <summary>
    /// Build the reference list and the temporal distances of the current frame or field (clause 9.4.5 figures 14 to 20, clause
    /// 9.4.6.1).
    /// </summary>
    internal static int SetRefList(CavsCtx h)
    {
        // the first coded field is the first displayed one (clause 7.2.3.1), and annex B.2 keeps top_field_first constant over the sequence
        int f1 = h.TopFieldFirst == 0 ? 1 : 0;    // parity of a first field
        int f2 = h.TopFieldFirst;    // parity of a second field
        bool b = h.Cur.F.PictType == AV_PICTURE_TYPE_B;
        int poc = h.Cur.Poc;
        int poc0 = h.DPB[0].Poc;
        int poc1 = h.DPB[1].Poc;
        int nref = 0;

        h.RefBase[0] = h.RefBase[1] = 0;

        if (h.PicStructure != 0)
        {
            // figures 15 and 18: whole frames, most recent first
            h.Ref[0].F = h.DPB[0].F;
            h.Ref[0].Parity = 0;
            h.Dist[0] = (b ? poc0 - poc : poc - poc0) & 511;
            for (int i = 1; i < 4; i++)
            {
                h.Ref[i].F = h.DPB[1].F;
                h.Ref[i].Parity = 0;
                h.Dist[i] = poc - poc1 & 511;
            }
            // figure 18: a B frame codes no reference index
            h.RefBase[0] = b ? 1 : 0;
            nref = 1;
        }
        else if (h.Cur.F.PictType == AV_PICTURE_TYPE_I)
        {
            // figure 14: the second field references its own first field
            for (int i = 0; i < 4; i++)
            {
                h.Ref[i].F = h.Cur.F;
                h.Ref[i].Parity = f1;
                h.Dist[i] = 1 & 511;
            }
            nref = 1;
        }
        else if (!b)
        {
            if (h.Field == 0)
            {
                // figure 16: the four fields of the two previous frames
                h.Ref[0].F = h.DPB[0].F;
                h.Ref[0].Parity = f2;
                h.Dist[0] = poc - poc0 - 1 & 511;
                h.Ref[1].F = h.DPB[0].F;
                h.Ref[1].Parity = f1;
                h.Dist[1] = poc - poc0 & 511;
                h.Ref[2].F = h.DPB[1].F;
                h.Ref[2].Parity = f2;
                h.Dist[2] = poc - poc1 - 1 & 511;
                h.Ref[3].F = h.DPB[1].F;
                h.Ref[3].Parity = f1;
                h.Dist[3] = poc - poc1 & 511;
            }
            else
            {
                // figure 17: this picture's first field, then the three before
                h.Ref[0].F = h.Cur.F;
                h.Ref[0].Parity = f1;
                h.Dist[0] = 1 & 511;
                h.Ref[1].F = h.DPB[0].F;
                h.Ref[1].Parity = f2;
                h.Dist[1] = poc - poc0 & 511;
                h.Ref[2].F = h.DPB[0].F;
                h.Ref[2].Parity = f1;
                h.Dist[2] = poc - poc0 + 1 & 511;
                h.Ref[3].F = h.DPB[1].F;
                h.Ref[3].Parity = f2;
                h.Dist[3] = poc - poc1 & 511;
            }
            nref = 4;
        }
        else
        {
            // figures 19 and 20: two backward and two forward fields
            h.Ref[0].F = h.DPB[0].F;
            h.Ref[0].Parity = f1;
            h.Dist[0] = poc0 - poc - h.Field & 511;
            h.Ref[1].F = h.DPB[0].F;
            h.Ref[1].Parity = f2;
            h.Dist[1] = poc0 + 1 - poc - h.Field & 511;
            h.Ref[2].F = h.DPB[1].F;
            h.Ref[2].Parity = f2;
            h.Dist[2] = poc + h.Field - poc1 - 1 & 511;
            h.Ref[3].F = h.DPB[1].F;
            h.Ref[3].Parity = f1;
            h.Dist[3] = poc + h.Field - poc1 & 511;
            h.RefBase[0] = 2;
            nref = 2;
        }

        for (int i = 0; i < 4; i++)
            h.ScaleDen[i] = h.Dist[i] != 0 ? 512 / h.Dist[i] : 0;

        for (int i = 0; b && i < nref; i++)
        {
            int fw = h.RefBase[0] + i;
            int bw = h.PicStructure != 0 ? h.RefBase[1] : h.RefBase[1] + 1 - i;
            int factor = h.Dist[bw] * h.ScaleDen[fw];

            if (factor > 32768)
                return ErrInvalidData;
        }
        return 0;
    }

    /// <summary>
    /// Read the weighted quantization parameters of a picture header (tables 21 and 22) and build WeightingQuantMatrix8x8 (9.2,
    /// 9.4.9).
    /// </summary>
    internal static int DecodeWeightingQuant(CavsCtx h)
    {
        // WeightingQuantParamDefault, WeightingQuantParamBase1 and WeightingQuantParamBase2 (9.2): the bases of wqP[0], wqP[1] and wqP[2].
        // The fourth set is for the reserved index 3, see below.
        // wqM8x8 of the three models (9.2 c)), as indices into wqP. The figures of 9.5 print the column number i across and the row number j
        // down, so these are read the same way: raster order of the block. The fourth layout is for the reserved model 3, see below.
        BitCtx gb = h.Gb;

        Span<byte> param = stackalloc byte[6];
        int index = 0, model = 0;

        SkipBits1(gb);    // reserved_bits
        if (GetBits1(gb) == 0)    // chroma_quant_param_disable
        {
            for (int i = 0; i < 2; i++)
            {
                int delta = GetSeGolomb(gb);
                if (delta < -16 || delta > 16)
                    return ErrInvalidData;
                h.ChromaQpDelta[i] = delta;
            }
        }
        index = (int)GetBits(gb, 2);    // weighting_quant_param_index
        model = (int)GetBits(gb, 2);    // weighting_quant_model
        // GY/T 257.1 reserves index 3 and model 3 (7.2.3.1). They are decoded as the GDM reference decoder is reported to: index 3 is a flat
        // set without deltas, model 3 a fourth layout.
        // wqP[index]; only that set is used (9.4.9)
        param.P().CopyFrom(DecodeWeightingQuantWqParam.H(index * 6), 6);
        if (index == 1 || index == 2)
        {
            for (int i = 0; i < 6; i++)
            {
                int delta = GetSeGolomb(gb);
                if (delta < -param[i] || delta > 255 - param[i])
                    return ErrInvalidData;
                param[i] += (byte)delta;
            }
        }
        if (GetBitsLeft(gb) < 0)
            return ErrInvalidData;

        for (int i = 0; i < 64; i++)
            h.WqMatrix[i] = param[DecodeWeightingQuantWqModel[model * 64 + i]];
        return 0;
    }

    internal static int DecodePic(CavsCtx h)
    {
        int ret = 0;
        int field = 0;
        Span<int> skipCount = [-1];
        bool pbFieldEnhancedFlag = false;

        if (h.TopQp.IsNull)
            return ErrInvalidData;

        SkipBits(h.Gb, 16);    // bbv_delay
        if (h.Profile == 72)
        {
            SkipBits(h.Gb, 8);    // marker_bit, bbv_delay_extension (tables 21, 22)
        }
        if (h.Stc == PIC_PB_START_CODE)
        {
            h.Cur.F.PictType = (int)(GetBits(h.Gb, 2) + (uint)AV_PICTURE_TYPE_I);
            if (h.Cur.F.PictType > AV_PICTURE_TYPE_B)
                return ErrInvalidData;
            // make sure we have the reference frames we need
            if (h.DPB[0].F.Data[0].IsNull || (h.DPB[1].F.Data[0].IsNull && h.Cur.F.PictType == AV_PICTURE_TYPE_B))
                return ErrInvalidData;
        }
        else
        {
            h.Cur.F.PictType = AV_PICTURE_TYPE_I;
            if (GetBits1(h.Gb) != 0)
            {
                SkipBits(h.Gb, 24);    // time_code
            }
            // a Broadcasting stream always has the marker bit (table 21); old JiZhun sample clips were all progressive and no low_delay, bump
            // stream revision if detected otherwise
            if (h.Profile == 72)
                h.StreamRevision = 1;
            else if (h.LowDelay != 0 || (ShowBits(h.Gb, 9) & 1u) == 0)
                h.StreamRevision = 1;
            else if ((ShowBits(h.Gb, 11) & 3u) != 0)
            {
                // similarly test top_field_first and repeat_first_field
                h.StreamRevision = 1;
            }
            if (h.StreamRevision > 0)
            {
                SkipBits(h.Gb, 1);    // marker_bit
            }
        }

        if (GetBitsLeft(h.Gb) < 23)
            return ErrInvalidData;

        ret = CavsGetBuffer(h);
        if (ret < 0)
            return ret;

        // picture_distance; DistanceIndex is twice it (clause 9.4.6.1)
        h.Cur.Poc = (int)(GetBits(h.Gb, 8) * 2u);

        if (h.LowDelay != 0)
        {
            GetUeGolomb(h.Gb);    // bbv_check_times
        }
        h.Progressive = (int)GetBits1(h.Gb);
        h.PicStructure = 1;
        if (h.Progressive == 0)
            h.PicStructure = (int)GetBits1(h.Gb);
        // clause 7.2.3: a progressive sequence has frame pictures only; its odd MbHeight would also let a field picture write past
        // coded_height
        if (h.PicStructure == 0 && h.ProgressiveSeq != 0)
            return ErrInvalidData;
        // a field coded picture uses inverse block scan method 2 (9.5.3 c))
        h.Scantable = (h.PicStructure != 0 ? h.PermutatedScantable.H() : h.PermutatedScantableField.H());
        if (h.PicStructure == 0 && h.Stc == PIC_PB_START_CODE)
        {
            SkipBits1(h.Gb);    // advanced_pred_mode_disable
        }
        h.TopFieldFirst = (int)GetBits1(h.Gb);
        SkipBits1(h.Gb);    // repeat_first_field
        h.PicQpFixed = h.QpFixed = (int)GetBits1(h.Gb);
        h.Qp = (int)GetBits(h.Gb, 6);
        if (h.Cur.F.PictType == AV_PICTURE_TYPE_I)
        {
            // only a field coded intra picture has skip_mode_flag (table 21)
            h.SkipModeFlag = 0;
            if (h.Progressive == 0 && h.PicStructure == 0)
                h.SkipModeFlag = (int)GetBits1(h.Gb);
            SkipBits(h.Gb, 4);    // reserved bits
        }
        else
        {
            if (!(h.Cur.F.PictType == AV_PICTURE_TYPE_B && h.PicStructure == 1))
                h.RefFlag = (int)GetBits1(h.Gb);
            else
            {
                // 1 for a frame coded B picture (clause 7.2.3.2)
                h.RefFlag = 1;
            }
            // no_forward_reference_flag, pb_field_enhanced_flag, r(2); table 22. JiZhun has reserved bits here and must ignore them (clause 5.4)
            SkipBits1(h.Gb);
            pbFieldEnhancedFlag = GetBits1(h.Gb) != 0 && h.Profile == 72;
            SkipBits(h.Gb, 2);
            h.SkipModeFlag = (int)GetBits1(h.Gb);
        }
        h.LoopFilterDisable = (int)GetBits1(h.Gb);
        if (h.LoopFilterDisable == 0 && GetBits1(h.Gb) != 0)
        {
            h.AlphaOffset = GetSeGolomb(h.Gb);
            h.BetaOffset = GetSeGolomb(h.Gb);
            if (h.AlphaOffset < -64 || h.AlphaOffset > 64 || h.BetaOffset < -64 || h.BetaOffset > 64)
            {
                h.AlphaOffset = h.BetaOffset = 0;
                return ErrInvalidData;
            }
        }
        else
            h.AlphaOffset = h.BetaOffset = 0;

        // AWQ parameters and aec_enable end the header (tables 21, 22)
        h.AecEnable = 0;
        h.WeightingQuant = 0;
        h.ChromaQpDelta[0] = h.ChromaQpDelta[1] = 0;
        if (h.Profile == 72)
        {
            h.WeightingQuant = (int)GetBits1(h.Gb);
            if (h.WeightingQuant != 0)
            {
                ret = DecodeWeightingQuant(h);
                if (ret < 0)
                    return ret;
            }
            h.AecEnable = (int)GetBits1(h.Gb);
        }
        // in a frame picture the field derivations reduce to the frame ones (9.9.1 b) 3))
        h.BFieldEnhanced = pbFieldEnhancedFlag && h.PicStructure == 0 && h.Cur.F.PictType == AV_PICTURE_TYPE_B ? 1 : 0;
        h.PFieldSkip = pbFieldEnhancedFlag && h.PicStructure == 0 && h.Cur.F.PictType == AV_PICTURE_TYPE_P ? 1 : 0;

        if (h.Progressive == 0)
        {
            h.Cur.F.Flags |= 1 << 3;
            if (h.TopFieldFirst != 0)
                h.Cur.F.Flags |= 1 << 4;
        }

        // needs picture_structure, so only after the whole header
        if ((ret = CavsInitPic(h)) < 0)
            return ret;
        if ((ret = SetRefList(h)) < 0)
            return ret;

        field = h.Field;
        ret = 0;
        h.AecActive = 0;    // started by the first slice header
        h.PicDataEnd = 0;
        do
        {
            ret = CheckForSlice(h);
            if (ret < 0)
                break;
            if (ret != 0)
                skipCount[0] = -1;
            if (h.AecEnable != 0 && h.AecActive == 0)
            {
                ret = ErrInvalidData;
                break;
            }
            // past the picture's data, only a pending skip run can code MBs
            if (h.PicDataEnd != 0 && !(h.SkipModeFlag != 0 && skipCount[0] > 0))
            {
                ret = ErrInvalidData;
                break;
            }
            if (h.Field != field)
            {
                field = h.Field;
                if ((ret = SetRefList(h)) < 0)
                    break;
            }
            if (h.Cur.F.PictType != AV_PICTURE_TYPE_I || h.Field != 0)
            {
                // an intra picture's second field is inter coded (9.4.2 a) 2))
                ret = DecodeMbPbLayer(h, skipCount.P());
            }
            else
            {
                ret = DecodeMbI(h, 0);
                // aec_mb_stuffing_bit is 1 on the slice's last MB (7.2.4)
                if (ret >= 0 && h.AecEnable != 0 && CavsAecDecodeStuffingBit(h.Aec) != 0)
                    AecEndOfSlice(h);
            }
            if (ret < 0)
                break;
        }
        while (CavsNextMb(h) != 0);
        return ret;
    }

    internal static int DecodeSeqHeader(CavsCtx h)
    {
        int frameRateCode = 0;
        int profile = 0, level = 0, aspectRatio = 0;
        int width = 0, height = 0;
        int mbWidth = 0, mbHeight = 0;
        int progressiveSeq = 0, lowDelay = 0;
        int chromaFormat = 0, samplePrecision = 0;
        int ret = 0;

        profile = (int)GetBits(h.Gb, 8);
        // the sequence header is the same for both profiles (table 14)
        if (profile != 32 && profile != 72)
            return ErrPatchWelcome;
        level = (int)GetBits(h.Gb, 8);
        progressiveSeq = (int)GetBits1(h.Gb);

        width = (int)GetBits(h.Gb, 14);
        height = (int)GetBits(h.Gb, 14);
        if ((h.Width != 0 || h.Height != 0) && (h.Width != width || h.Height != height))
            return ErrPatchWelcome;
        if (width <= 0 || height <= 0)
            return ErrInvalidData;
        chromaFormat = (int)GetBits(h.Gb, 2);
        samplePrecision = (int)GetBits(h.Gb, 3);
        // the Broadcasting macroblock layer is written for 8 bit 4:2:0
        if (profile == 72)
        {
            if (samplePrecision != 1)
                return ErrInvalidData;
            if (chromaFormat == 2)
                return ErrPatchWelcome;
            if (chromaFormat != 1)
                return ErrInvalidData;
        }
        aspectRatio = (int)GetBits(h.Gb, 4);
        frameRateCode = (int)GetBits(h.Gb, 4);
        if (frameRateCode == 0 || frameRateCode > 13)
            frameRateCode = 1;

        SkipBits(h.Gb, 18);    // bit_rate_lower
        SkipBits1(h.Gb);    // marker_bit
        SkipBits(h.Gb, 12);    // bit_rate_upper
        lowDelay = (int)GetBits1(h.Gb);

        mbWidth = width + 15 >> 4;
        // interlaced: an even number of MB rows (clause 7.2.2)
        mbHeight = progressiveSeq != 0 ? height + 15 >> 4 : (height + 31 >> 5) * 2;
        // the grid sizes the arrays of ff_cavs_init_top_lines(), allocated once
        if (!h.TopQp.IsNull && (mbWidth != h.MbWidth || mbHeight != h.MbHeight))
            return ErrPatchWelcome;

        // horizontal_size and vertical_size are only the displayed part
        ret = SetDimensions(h.Avctx, mbWidth * 16, mbHeight * 16);
        if (ret < 0)
            return ret;
        h.Avctx.Width = width;
        h.Avctx.Height = height;

        // commit last: a rejected header must leave the decoder as it was
        h.Profile = profile;
        h.Level = level;
        h.AspectRatio = aspectRatio;
        h.Width = width;
        h.Height = height;
        h.MbWidth = mbWidth;
        h.MbHeight = mbHeight;
        h.LowDelay = lowDelay;

        h.ProgressiveSeq = progressiveSeq;

        if (h.TopQp.IsNull)
            return CavsInitTopLines(h);
        return 0;
    }
}
