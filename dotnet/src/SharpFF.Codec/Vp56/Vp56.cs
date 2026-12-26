// Port of libavcodec/vp56.h, libavcodec/vp56.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;

namespace SharpFF.Codec.Vp56;

internal static partial class Vp56
{
    internal static int Vp56RacGets(VpxRangeCoder c, int bits)
    {
        int value = 0;

        while (bits-- != 0)
            value = value << 1 | VpxRacGet(c);

        return value;
    }

    /// <summary>P(7)</summary>
    internal static int Vp56RacGetsNn(VpxRangeCoder c, int bits)
    {
        int v = Vp56RacGets(c, 7) << 1;
        return v + (v == 0 ? 1 : 0);
    }

    internal static int Vp56RacGetTree(VpxRangeCoder c, HPtr<sbyte> tree, HPtr<byte> probs)
    {
        int i = 0;
        while (tree[i] > 0)
            i += VpxRacGetProbBranchy(c, probs[tree[i + 1]]) != 0 ? tree[i] * 2 : 2;
        return -tree[i];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetTree(ref VpxRacState c, ReadOnlySpan<sbyte> tree, ReadOnlySpan<byte> probs)
    {
        int i = 0;
        while (tree[i] > 0) i += c.Branch(probs[tree[i + 1]]) ? tree[i] * 2 : 2;
        return -tree[i];
    }

    /// <summary>The absolute value of a coefficient that is greater than four.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int LargeCoeff(ref VpxRacState c, ReadOnlySpan<byte> probs)
    {
        int idx = GetTree(ref c, Vp56PcTree, probs), v = Vp56CoeffBias[idx + 5];
        for (int i = Vp56CoeffBitLength[idx]; i >= 0; i--) v += c.Get(Vp56CoeffParseTable[idx * 11 + i]) << i;
        return v;
    }

    internal static void Vp56InitDequant(Vp56Ctx s, int quantizer)
    {
        s.Quantizer = quantizer;
        s.DequantDc = (ushort)(Vp56DcDequant[quantizer] << 2);
        s.DequantAc = (ushort)(Vp56AcDequant[quantizer] << 2);
    }

    internal static int Vp56GetVectorsPredictors(Vp56Ctx s, int row, int col, int refFrame)
    {
        int nbPred = 0;
        Span<VP56mv> vect = [new VP56mv { X = 0, Y = 0 }, new VP56mv { X = 0, Y = 0 }];
        int pos = 0, offset = 0;
        VP56mv mvp = default;

        for (pos = 0; pos < 12; pos++)
        {
            mvp.X = (short)(col + Vp56CandidatePredictorPos[pos * 2]);
            mvp.Y = (short)(row + Vp56CandidatePredictorPos[pos * 2 + 1]);
            if (mvp.X < 0 || mvp.X >= s.MbWidth || mvp.Y < 0 || mvp.Y >= s.MbHeight)
                continue;
            offset = mvp.X + s.MbWidth * mvp.Y;

            if (Vp56ReferenceFrame[s.Macroblocks[offset].Type] != refFrame)
                continue;
            if ((s.Macroblocks[offset].Mv.X == vect[0].X && s.Macroblocks[offset].Mv.Y == vect[0].Y) || (s.Macroblocks[offset].Mv.X == 0 && s.Macroblocks[offset].Mv.Y == 0))
                continue;

            vect[nbPred++] = s.Macroblocks[offset].Mv;
            if (nbPred > 1)
            {
                nbPred = -1;
                break;
            }
            s.VectorCandidatePos = pos;
        }

        s.VectorCandidate[0] = vect[0];
        s.VectorCandidate[1] = vect[1];

        return nbPred + 1;
    }

    internal static void Vp56ParseMbTypeModels(Vp56Ctx s)
    {
        Span<int> p = stackalloc int[10];
        VpxRangeCoder c = s.C;
        Vp56Model model = s.Modelp;
        int i = 0, ctx = 0, type = 0;

        for (ctx = 0; ctx < 3; ctx++)
        {
            if (VpxRacGetProbBranchy(c, 174) != 0)
            {
                int idx = Vp56RacGets(c, 4);
                model.MbTypesStats.H(ctx * 20).CopyFrom(Vp56PreDefMbTypeStats.H(idx * 60 + ctx * 20), 20);
            }
            if (VpxRacGetProbBranchy(c, 254) != 0)
            {
                for (type = 0; type < 10; type++)
                {
                    for (i = 0; i < 2; i++)
                    {
                        if (VpxRacGetProbBranchy(c, 205) != 0)
                        {
                            int delta = 0, sign = VpxRacGet(c);

                            delta = Vp56RacGetTree(c, Vp56PmbtmTree.H(), Vp56MbTypeModelModel.H());
                            if (delta == 0)
                                delta = 4 * Vp56RacGets(c, 7);
                            model.MbTypesStats[ctx * 20 + type * 2 + i] += (byte)((delta ^ -sign) + sign);
                        }
                    }
                }
            }
        }

        // compute MB type probability tables based on previous MB type
        for (ctx = 0; ctx < 3; ctx++)
        {
            for (type = 0; type < 10; type++)
                p[type] = 100 * model.MbTypesStats[ctx * 20 + type * 2 + 1];

            for (type = 0; type < 10; type++)
            {
                int p02 = 0, p34 = 0, p0234 = 0, p17 = 0, p56 = 0, p89 = 0, p5689 = 0, p156789 = 0;

                // conservative MB type probability
                model.MbType[ctx * 100 + type * 10] = (byte)(255 - 255 * model.MbTypesStats[ctx * 20 + type * 2] / (1 + model.MbTypesStats[ctx * 20 + type * 2] + model.MbTypesStats[ctx * 20 + type * 2 + 1]));

                p[type] = 0;    // same MB type => weight is null

                // binary tree parsing probabilities
                p02 = p[0] + p[2];
                p34 = p[3] + p[4];
                p0234 = p02 + p34;
                p17 = p[1] + p[7];
                p56 = p[5] + p[6];
                p89 = p[8] + p[9];
                p5689 = p56 + p89;
                p156789 = p17 + p5689;

                model.MbType[ctx * 100 + type * 10 + 1] = (byte)(1 + 255 * p0234 / (1 + p0234 + p156789));
                model.MbType[ctx * 100 + type * 10 + 2] = (byte)(1 + 255 * p02 / (1 + p0234));
                model.MbType[ctx * 100 + type * 10 + 3] = (byte)(1 + 255 * p17 / (1 + p156789));
                model.MbType[ctx * 100 + type * 10 + 4] = (byte)(1 + 255 * p[0] / (1 + p02));
                model.MbType[ctx * 100 + type * 10 + 5] = (byte)(1 + 255 * p[3] / (1 + p34));
                model.MbType[ctx * 100 + type * 10 + 6] = (byte)(1 + 255 * p[1] / (1 + p17));
                model.MbType[ctx * 100 + type * 10 + 7] = (byte)(1 + 255 * p56 / (1 + p5689));
                model.MbType[ctx * 100 + type * 10 + 8] = (byte)(1 + 255 * p[5] / (1 + p56));
                model.MbType[ctx * 100 + type * 10 + 9] = (byte)(1 + 255 * p[8] / (1 + p89));

                // restore initial value
                p[type] = 100 * model.MbTypesStats[ctx * 20 + type * 2 + 1];
            }
        }
    }

    internal static int Vp56ParseMbType(Vp56Ctx s, int prevType, int ctx)
    {
        HPtr<byte> mbTypeModel = s.Modelp.MbType.H(ctx * 100 + prevType * 10);
        VpxRangeCoder c = s.C;

        if (VpxRacGetProbBranchy(c, mbTypeModel[0]) != 0)
            return prevType;
        else
            return Vp56RacGetTree(c, Vp56PmbtTree.H(), mbTypeModel);
    }

    internal static void Vp56Decode4mv(Vp56Ctx s, int row, int col)
    {
        VP56mv mv = new VP56mv { X = 0, Y = 0 };
        Span<int> type = stackalloc int[4];
        int b = 0;

        // parse each block type
        for (b = 0; b < 4; b++)
        {
            type[b] = Vp56RacGets(s.C, 2);
            if (type[b] != 0)
            {
                type[b]++;    // only returns 0, 2, 3 or 4 (all INTER_PF)
            }
        }

        // get vectors
        for (b = 0; b < 4; b++)
        {
            switch (type[b])
            {
                case VP56_MB_INTER_NOVEC_PF:
                    s.Mv[b] = new VP56mv { X = 0, Y = 0 };
                    break;
                case VP56_MB_INTER_DELTA_PF:
                    DispatchVectorAdjustment(s, s.Mv.H(b));
                    break;
                case VP56_MB_INTER_V1_PF:
                    s.Mv[b] = s.VectorCandidate[0];
                    break;
                case VP56_MB_INTER_V2_PF:
                    s.Mv[b] = s.VectorCandidate[1];
                    break;
            }
            mv.X += (short)s.Mv[b].X;
            mv.Y += (short)s.Mv[b].Y;
        }

        // this is the one selected for the whole MB for prediction
        s.Macroblocks[row * s.MbWidth + col].Mv = s.Mv[3];

        // chroma vectors are average luma vectors
        s.Mv[4].X = s.Mv[5].X = (short)(mv.X > 0 ? mv.X + (1 << 2 >> 1) >> 2 : mv.X + (1 << 2 >> 1) - 1 >> 2);
        s.Mv[4].Y = s.Mv[5].Y = (short)(mv.Y > 0 ? mv.Y + (1 << 2 >> 1) >> 2 : mv.Y + (1 << 2 >> 1) - 1 >> 2);
    }

    internal static int Vp56DecodeMv(Vp56Ctx s, int row, int col)
    {
        scoped Ptr<VP56mv> mv = default;
        Span<VP56mv> vect = [new VP56mv { X = 0, Y = 0 }];
        int ctx = 0, b = 0;

        ctx = Vp56GetVectorsPredictors(s, row, col, VP56_FRAME_PREVIOUS);
        s.MbType = Vp56ParseMbType(s, s.MbType, ctx);
        s.Macroblocks[row * s.MbWidth + col].Type = (byte)s.MbType;

        switch (s.MbType)
        {
            case VP56_MB_INTER_V1_PF:
                mv = s.VectorCandidate.H();
                break;
            case VP56_MB_INTER_V2_PF:
                mv = s.VectorCandidate.H(1);
                break;
            case VP56_MB_INTER_V1_GF:
                Vp56GetVectorsPredictors(s, row, col, VP56_FRAME_GOLDEN);
                mv = s.VectorCandidate.H();
                break;
            case VP56_MB_INTER_V2_GF:
                Vp56GetVectorsPredictors(s, row, col, VP56_FRAME_GOLDEN);
                mv = s.VectorCandidate.H(1);
                break;
            case VP56_MB_INTER_DELTA_PF:
                DispatchVectorAdjustment(s, vect.P());
                mv = vect.P();
                break;
            case VP56_MB_INTER_DELTA_GF:
                Vp56GetVectorsPredictors(s, row, col, VP56_FRAME_GOLDEN);
                DispatchVectorAdjustment(s, vect.P());
                mv = vect.P();
                break;
            case VP56_MB_INTER_4V:
                Vp56Decode4mv(s, row, col);
                return s.MbType;
            default:
                mv = vect.P();
                break;
        }

        s.Macroblocks[row * s.MbWidth + col].Mv = mv[0];

        // same vector for all blocks
        for (b = 0; b < 6; b++)
            s.Mv[b] = mv[0];

        return s.MbType;
    }

    internal static int Vp56ConcealMv(Vp56Ctx s, int row, int col)
    {
        scoped Ptr<VP56mv> mv = default;
        Span<VP56mv> vect = [new VP56mv { X = 0, Y = 0 }];
        int b = 0;

        s.MbType = VP56_MB_INTER_NOVEC_PF;
        s.Macroblocks[row * s.MbWidth + col].Type = (byte)s.MbType;

        mv = vect.P();

        s.Macroblocks[row * s.MbWidth + col].Mv = mv[0];

        // same vector for all blocks
        for (b = 0; b < 6; b++)
            s.Mv[b] = mv[0];

        return s.MbType;
    }

    internal static void Vp56AddPredictorsDc(Vp56Ctx s, int refFrame)
    {
        int idx = s.IdctScantable[0];
        int b = 0;

        for (b = 0; b < 6; b++)
        {
            HPtr<VP56RefDc> ab = s.AboveBlocks + s.AboveBlockIdx[b];
            HPtr<VP56RefDc> lb = s.LeftBlock.H(Vp56B6to4[b]);
            int count = 0;
            int dc = 0;
            int i = 0;

            if (refFrame == lb.V.RefFrame)
            {
                dc += lb.V.DcCoeff;
                count++;
            }
            if (refFrame == ab.V.RefFrame)
            {
                dc += ab.V.DcCoeff;
                count++;
            }
            if (s.IsVp5 != 0)
            {
                for (i = 0; i < 2; i++)
                {
                    if (count < 2 && refFrame == ab[-1 + 2 * i].RefFrame)
                    {
                        dc += ab[-1 + 2 * i].DcCoeff;
                        count++;
                    }
                }
            }
            if (count == 0)
                dc = s.PrevDc[Vp56B2p[b] * 3 + refFrame];
            else if (count == 2)
                dc /= 2;

            s.BlockCoeff[b * 64 + idx] += (short)dc;
            s.PrevDc[Vp56B2p[b] * 3 + refFrame] = s.BlockCoeff[b * 64 + idx];
            ab.V.DcCoeff = s.BlockCoeff[b * 64 + idx];
            ab.V.RefFrame = refFrame;
            lb.V.DcCoeff = s.BlockCoeff[b * 64 + idx];
            lb.V.RefFrame = refFrame;
            s.BlockCoeff[b * 64 + idx] *= (short)s.DequantDc;
        }
    }

    internal static void Vp56DeblockFilter(Vp56Ctx s, HPtr<byte> yuv, int stride, int dx, int dy)
    {
        if (s.IsVp5 != 0)
        {
            int t = Vp56FilterThreshold[s.Quantizer];
            if (dx != 0)
                Vp56Dsp.EdgeFilterHor(yuv + (10 - dx), stride, t);
            if (dy != 0)
                Vp56Dsp.EdgeFilterVer(yuv + (stride * (10 - dy)), stride, t);
        }
        else
        {
            int boundingValues = Vp56FilterThreshold[s.Quantizer];
            if (dx != 0)
                Vp56Dsp.EdgeFilterHor(yuv + (10 - dx), stride, boundingValues);
            if (dy != 0)
                Vp56Dsp.EdgeFilterVer(yuv + (stride * (10 - dy)), stride, boundingValues);
        }
    }

    internal static void Vp56Mc(Vp56Ctx s, int b, int plane, HPtr<byte> src, int stride, int x, int y, int refStride)
    {
        HPtr<byte> dst = s.Frames[0].Data[plane] + s.BlockOffset[b];
        HPtr<byte> srcBlock = default;
        int srcOffset = 0;
        int overlapOffset = 0;
        int mask = s.Vp56CoordDiv[b] - 1;
        int deblockFiltering = s.DeblockFiltering;
        int dx = 0;
        int dy = 0;

        if (s.Avctx.SkipLoopFilter >= AVDISCARD_ALL || (s.Avctx.SkipLoopFilter >= AVDISCARD_NONKEY && (s.Frames[0].Flags & AV_FRAME_FLAG_KEY) == 0))
            deblockFiltering = 0;

        dx = s.Mv[b].X / s.Vp56CoordDiv[b];
        dy = s.Mv[b].Y / s.Vp56CoordDiv[b];

        if (b >= 4)
        {
            x /= 2;
            y /= 2;
        }
        x += dx - 2;
        y += dy - 2;

        if (s.Interlaced != 0 && s.IlBlock != 0)
        {
            // extract 12*(4+16+4) block from frame (containing both fields), then treat src_block as specific field
            Lib.EmulatedEdgeMc(s.EdgeEmuBuffer, src + (s.BlockOffset[b] + (dy - 4) * refStride + dx - 2), refStride, refStride, 12, 24, x, y - 2, s.PlaneWidth[plane], s.PlaneHeight[plane]);
            srcBlock = s.EdgeEmuBuffer;
            srcOffset = 2 + 4 * refStride;
        }
        else if (x < 0 || x + 12 >= s.PlaneWidth[plane] || y < 0 || y + 12 >= s.PlaneHeight[plane])
        {
            Lib.EmulatedEdgeMc(s.EdgeEmuBuffer, src + (s.BlockOffset[b] + (dy - 2) * stride + dx - 2), stride, stride, 12, 12, x, y, s.PlaneWidth[plane], s.PlaneHeight[plane]);
            srcBlock = s.EdgeEmuBuffer;
            srcOffset = 2 + 2 * stride;
        }
        else if (deblockFiltering != 0)
        {
            // only need a 12x12 block, but there is no such dsp function,
            // so copy a 16x12 block
            Vp56Dsp.Copy16(s.EdgeEmuBuffer, src + (s.BlockOffset[b] + (dy - 2) * stride + dx - 2), stride, 12);
            srcBlock = s.EdgeEmuBuffer;
            srcOffset = 2 + 2 * stride;
        }
        else
        {
            srcBlock = src;
            srcOffset = s.BlockOffset[b] + dy * stride + dx;
        }

        if (deblockFiltering != 0)
            Vp56DeblockFilter(s, srcBlock, stride, dx & 7, dy & 7);

        if ((s.Mv[b].X & mask) != 0)
            overlapOffset += s.Mv[b].X > 0 ? 1 : -1;
        if ((s.Mv[b].Y & mask) != 0)
            overlapOffset += s.Mv[b].Y > 0 ? stride : -stride;

        if (overlapOffset != 0)
        {
            if (s.IsVp5 == 0)
                Vp6Filter(s, dst, srcBlock, srcOffset, srcOffset + overlapOffset, stride, s.Mv[b], mask, s.FilterSelection, b < 4 ? 1 : 0);
            else
                Vp56Dsp.PutNoRndPixelsL2(dst, srcBlock + srcOffset, srcBlock + (srcOffset + overlapOffset), stride, 8);
        }
        else
            Vp56Dsp.Copy8(dst, srcBlock + srcOffset, stride);
    }

    internal static void Vp56IdctPut(Vp56Ctx s, HPtr<byte> dest, int stride, HPtr<short> block, int selector)
    {
        // the C transform for up to 10 coefficients reads a 4x4 corner; zigzag position 10 lies outside of it
        if (selector is <= 10 and not 1)
            block[4] = 0;
        Vp56Dsp.IdctPut(dest, stride, block);
    }

    internal static void Vp56IdctAdd(Vp56Ctx s, HPtr<byte> dest, int stride, HPtr<short> block, int selector)
    {
        if (selector is > 1 and <= 10)
            block[4] = 0;
        if (selector > 1)
            Vp56Dsp.IdctAdd(dest, stride, block);
        else
            Vp56Dsp.IdctDcAdd(dest, stride, block);
    }

    internal static void Vp56RenderMb(Vp56Ctx s, int row, int col, int isAlpha, int mbType)
    {
        int b = 0, ab = 0, bMax = 0, plane = 0, off = 0;
        MpvFrame frameCurrent = null!, frameRef = null!;
        int refFrame = Vp56ReferenceFrame[mbType];
        Span<int> refStride = stackalloc int[4];

        Vp56AddPredictorsDc(s, refFrame);

        frameCurrent = s.Frames[0];
        frameRef = s.Frames[refFrame];
        if (mbType != VP56_MB_INTRA && frameRef.Data[0].IsNull)
            return;

        refStride.P().CopyFrom(s.Stride.H(), 4);
        if (s.Interlaced != 0 && s.IlBlock != 0)
        {
            s.BlockOffset[2] -= s.Stride[0] * 7;
            s.BlockOffset[3] -= s.Stride[0] * 7;
            s.Stride[0] *= 2;
        }

        ab = 6 * isAlpha;
        bMax = 6 - 2 * isAlpha;

        switch (mbType)
        {
            case VP56_MB_INTRA:
                for (b = 0; b < bMax; b++)
                {
                    plane = Vp56B2p[b + ab];
                    Vp56IdctPut(s, frameCurrent.Data[plane] + s.BlockOffset[b], s.Stride[plane], s.BlockCoeff.H(b * 64), s.IdctSelector[b]);
                }
                break;
            case VP56_MB_INTER_NOVEC_PF:
            case VP56_MB_INTER_NOVEC_GF:
                for (b = 0; b < bMax; b++)
                {
                    plane = Vp56B2p[b + ab];
                    off = s.BlockOffset[b];
                    Vp56Dsp.Copy8(frameCurrent.Data[plane] + off, frameRef.Data[plane] + off, s.Stride[plane]);
                    Vp56IdctAdd(s, frameCurrent.Data[plane] + off, s.Stride[plane], s.BlockCoeff.H(b * 64), s.IdctSelector[b]);
                }
                break;
            case VP56_MB_INTER_DELTA_PF:
            case VP56_MB_INTER_V1_PF:
            case VP56_MB_INTER_V2_PF:
            case VP56_MB_INTER_DELTA_GF:
            case VP56_MB_INTER_4V:
            case VP56_MB_INTER_V1_GF:
            case VP56_MB_INTER_V2_GF:
                for (b = 0; b < bMax; b++)
                {
                    int xOff = b == 1 || b == 3 ? 8 : 0;
                    int yOff = b == 2 || b == 3 ? s.Interlaced != 0 && s.IlBlock != 0 ? 1 : 8 : 0;
                    plane = Vp56B2p[b + ab];
                    Vp56Mc(s, b, plane, frameRef.Data[plane], s.Stride[plane], 16 * col + xOff, 16 * row + yOff, refStride[plane]);
                    Vp56IdctAdd(s, frameCurrent.Data[plane] + s.BlockOffset[b], s.Stride[plane], s.BlockCoeff.H(b * 64), s.IdctSelector[b]);
                }
                break;
        }

        if (isAlpha != 0)
        {
            s.BlockCoeff[256] = 0;
            s.BlockCoeff[320] = 0;
        }

        if (s.Interlaced != 0 && s.IlBlock != 0)
        {
            s.Stride[0] /= 2;
            s.BlockOffset[2] += s.Stride[0] * 7;
            s.BlockOffset[3] += s.Stride[0] * 7;
        }
    }

    internal static int Vp56DecodeMb(Vp56Ctx s, int row, int col, int isAlpha)
    {
        int mbType = 0;
        int ret = 0;

        if (s.Interlaced != 0)
        {
            int prob = s.IlProb;

            if (col > 0)
            {
                if (s.IlBlock != 0)
                    prob -= prob >> 1;
                else
                {
                    prob += 256 - prob >> 1;    // can be simplified/combined
                }
            }

            s.IlBlock = VpxRacGetProb(s.C, (byte)prob);
        }

        if ((s.Frames[0].Flags & AV_FRAME_FLAG_KEY) != 0)
            mbType = VP56_MB_INTRA;
        else
            mbType = Vp56DecodeMv(s, row, col);

        ret = DispatchCoeff(s);
        if (ret < 0)
            return ret;

        Vp56RenderMb(s, row, col, isAlpha, mbType);

        return 0;
    }

    internal static int Vp56ConcealMb(Vp56Ctx s, int row, int col, int isAlpha)
    {
        int mbType = 0;

        if ((s.Frames[0].Flags & AV_FRAME_FLAG_KEY) != 0)
            mbType = VP56_MB_INTRA;
        else
            mbType = Vp56ConcealMv(s, row, col);

        Vp56RenderMb(s, row, col, isAlpha, mbType);

        return 0;
    }

    internal static int Vp56SizeChanged(Vp56Ctx s)
    {
        AvCtx avctx = s.Avctx;
        int stride = s.Frames[0].Linesize[0];
        int i = 0;

        s.PlaneWidth[0] = s.PlaneWidth[3] = avctx.CodedWidth;
        s.PlaneWidth[1] = s.PlaneWidth[2] = avctx.CodedWidth / 2;
        s.PlaneHeight[0] = s.PlaneHeight[3] = avctx.CodedHeight;
        s.PlaneHeight[1] = s.PlaneHeight[2] = avctx.CodedHeight / 2;

        s.HaveUndamagedFrame = 0;

        for (i = 0; i < 4; i++)
            s.Stride[i] = s.Flip * s.Frames[0].Linesize[i];

        s.MbWidth = (avctx.CodedWidth + 15) / 16;
        s.MbHeight = (avctx.CodedHeight + 15) / 16;

        if (s.MbWidth > 1000 || s.MbHeight > 1000)
        {
            SetDimensions(avctx, 0, 0);
            return ErrInvalidData;
        }

        s.AboveBlocks = new VP56RefDc[4 * s.MbWidth + 6];
        s.Macroblocks = new VP56Macroblock[s.MbWidth * s.MbHeight];
        s.EdgeEmuBuffer = new byte[16 * stride * 2];
        if (s.Flip < 0)
            s.EdgeEmuBuffer += 15 * stride * 2;

        if (s.AlphaContext != null)
            return Vp56SizeChanged(s.AlphaContext);

        return 0;
    }

    internal static int Vp56DecodeMbs(Vp56Ctx s, int isAlpha)
    {
        MpvFrame p = s.Frames[0];
        int mbRow = 0, mbCol = 0, mbRowFlip = 0, mbOffset = 0;
        int block = 0, y = 0, uv = 0;
        int strideY = 0, strideUv = 0;
        bool damaged = false;

        if ((p.Flags & AV_FRAME_FLAG_KEY) != 0)
        {
            p.PictType = AV_PICTURE_TYPE_I;
            DispatchDefaultModels(s);
            for (block = 0; block < s.MbHeight * s.MbWidth; block++)
                s.Macroblocks[block].Type = VP56_MB_INTRA;
        }
        else
        {
            p.PictType = AV_PICTURE_TYPE_P;
            Vp56ParseMbTypeModels(s);
            DispatchVectorModels(s);
            s.MbType = VP56_MB_INTER_NOVEC_PF;
        }

        if (DispatchCoeffModels(s) != 0)
            goto next;

        if (s.Interlaced != 0)
        {
            s.Frames[0].Flags |= AV_FRAME_FLAG_INTERLACED;
            s.IlProb = Vp56RacGets(s.C, 8);
        }

        s.PrevDc.H().Clear(9);
        s.PrevDc[3] = 128;
        s.PrevDc[6] = 128;

        for (block = 0; block < 4 * s.MbWidth + 6; block++)
        {
            s.AboveBlocks[block].RefFrame = VP56_FRAME_NONE;
            s.AboveBlocks[block].DcCoeff = 0;
            s.AboveBlocks[block].NotNullDc = 0;
        }
        s.AboveBlocks[2 * s.MbWidth + 2].RefFrame = VP56_FRAME_CURRENT;
        s.AboveBlocks[3 * s.MbWidth + 4].RefFrame = VP56_FRAME_CURRENT;

        strideY = p.Linesize[0];
        strideUv = p.Linesize[1];

        if (s.Flip < 0)
            mbOffset = 7;

        // main macroblocks loop
        for (mbRow = 0; mbRow < s.MbHeight; mbRow++)
        {
            if (s.Flip < 0)
                mbRowFlip = s.MbHeight - mbRow - 1;
            else
                mbRowFlip = mbRow;

            for (block = 0; block < 4; block++)
            {
                s.LeftBlock[block].RefFrame = VP56_FRAME_NONE;
                s.LeftBlock[block].DcCoeff = 0;
                s.LeftBlock[block].NotNullDc = 0;
            }
            s.CoeffCtx.H().Clear(256);
            s.CoeffCtxLast.H().Fill(24, 4);

            s.AboveBlockIdx[0] = 1;
            s.AboveBlockIdx[1] = 2;
            s.AboveBlockIdx[2] = 1;
            s.AboveBlockIdx[3] = 2;
            s.AboveBlockIdx[4] = 2 * s.MbWidth + 2 + 1;
            s.AboveBlockIdx[5] = 3 * s.MbWidth + 4 + 1;

            s.BlockOffset[s.Frbi] = (mbRowFlip * 16 + mbOffset) * strideY;
            s.BlockOffset[s.Srbi] = s.BlockOffset[s.Frbi] + 8 * strideY;
            s.BlockOffset[1] = s.BlockOffset[0] + 8;
            s.BlockOffset[3] = s.BlockOffset[2] + 8;
            s.BlockOffset[4] = (mbRowFlip * 8 + mbOffset) * strideUv;
            s.BlockOffset[5] = s.BlockOffset[4];

            for (mbCol = 0; mbCol < s.MbWidth; mbCol++)
            {
                if (!damaged)
                {
                    int ret = Vp56DecodeMb(s, mbRow, mbCol, isAlpha);
                    if (ret < 0)
                    {
                        damaged = true;
                        if (s.HaveUndamagedFrame == 0 || s.NoConcealment)
                        {
                            s.DiscardFrame = 1;
                            return ErrInvalidData;
                        }
                    }
                }
                if (damaged)
                    Vp56ConcealMb(s, mbRow, mbCol, isAlpha);

                for (y = 0; y < 4; y++)
                {
                    s.AboveBlockIdx[y] += 2;
                    s.BlockOffset[y] += 16;
                }

                for (uv = 4; uv < 6; uv++)
                {
                    s.AboveBlockIdx[uv] += 1;
                    s.BlockOffset[uv] += 8;
                }
            }
        }

        if (!damaged)
            s.HaveUndamagedFrame = 1;

    next:
        return 0;
    }
}
