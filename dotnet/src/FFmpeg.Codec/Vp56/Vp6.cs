// Port of libavcodec/vp6.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using FFmpeg.Codec.CPort;
using FFmpeg.Util;
using static FFmpeg.Codec.CPort.Lib;
using static FFmpeg.Codec.CPort.MpvConst;

namespace FFmpeg.Codec.Vp56;

internal static partial class Vp56
{
    internal static int Vp6ParseHeader(Vp56Ctx s, HPtr<byte> buf, int bufSize)
    {
        VpxRangeCoder c = s.C;
        int parseFilterInfo = 0;
        int coeffOffset = 0;
        int vrtShift = 0;
        int subVersion = 0;
        int rows = 0, cols = 0;
        int res = 0;
        int ret = 0;
        int separatedCoeff = buf[0] & 1;

        if ((buf[0] & 128) == 0)
            s.Frames[0].Flags |= AV_FRAME_FLAG_KEY;
        else
            s.Frames[0].Flags &= ~AV_FRAME_FLAG_KEY;
        Vp56InitDequant(s, buf[0] >> 1 & 63);

        if ((s.Frames[0].Flags & AV_FRAME_FLAG_KEY) != 0)
        {
            subVersion = buf[1] >> 3;
            if (subVersion > 8)
                return ErrInvalidData;
            s.FilterHeader = buf[1] & 6;
            s.Interlaced = buf[1] & 1;
            if (s.Interlaced != 0)
                s.DefCoeffReorder = Vp6IlCoeffReorder.H();
            else
                s.DefCoeffReorder = Vp6DefCoeffReorder.H();
            if (separatedCoeff != 0 || s.FilterHeader == 0)
            {
                coeffOffset = AV_RB16(buf + 2) - 2;
                buf += 2;
                bufSize -= 2;
            }

            rows = buf[2];    // number of stored macroblock rows
            cols = buf[3];    // number of stored macroblock cols
            // buf[4] is number of displayed macroblock rows
            // buf[5] is number of displayed macroblock cols
            if (rows == 0 || cols == 0)
                return ErrInvalidData;

            if (s.Macroblocks.IsNull || 16 * cols != s.Avctx.CodedWidth || 16 * rows != s.Avctx.CodedHeight)
            {
                if (s.Avctx.ExtradataSize == 0 && Align(s.Avctx.Width, 16) == 16 * cols && Align(s.Avctx.Height, 16) == 16 * rows)
                {
                    // We assume this is properly signalled container cropping,
                    // in an F4V file. Just set the coded_width/height, don't
                    // touch the cropped ones.
                    s.Avctx.CodedWidth = 16 * cols;
                    s.Avctx.CodedHeight = 16 * rows;
                }
                else
                {
                    ret = SetDimensions(s.Avctx, 16 * cols, 16 * rows);
                    if (ret < 0)
                        return ret;

                    if (s.Avctx.ExtradataSize == 1)
                    {
                        s.Avctx.Width -= s.Avctx.Extradata[0] >> 4;
                        s.Avctx.Height -= s.Avctx.Extradata[0] & 15;
                    }
                }
                res = VP56_SIZE_CHANGE;
            }

            ret = VpxInitRangeDecoder(c, buf + 6, bufSize - 6);
            if (ret < 0)
                goto fail;
            Vp56RacGets(c, 2);

            parseFilterInfo = s.FilterHeader;
            if (subVersion < 8)
                vrtShift = 5;
            s.SubVersion = subVersion;
            s.GoldenFrame = 0;
        }
        else
        {
            if (s.SubVersion == 0 || s.Avctx.CodedWidth == 0 || s.Avctx.CodedHeight == 0)
                return ErrInvalidData;

            if (separatedCoeff != 0 || s.FilterHeader == 0)
            {
                coeffOffset = AV_RB16(buf + 1) - 2;
                buf += 2;
                bufSize -= 2;
            }
            ret = VpxInitRangeDecoder(c, buf + 1, bufSize - 1);
            if (ret < 0)
                return ret;

            s.GoldenFrame = VpxRacGet(c);
            if (s.FilterHeader != 0)
            {
                s.DeblockFiltering = VpxRacGet(c);
                if (s.DeblockFiltering != 0)
                    VpxRacGet(c);
                if (s.SubVersion > 7)
                    parseFilterInfo = VpxRacGet(c);
            }
        }

        if (parseFilterInfo != 0)
        {
            if (VpxRacGet(c) != 0)
            {
                s.FilterMode = 2;
                s.SampleVarianceThreshold = Vp56RacGets(c, 5) << vrtShift;
                s.MaxVectorLength = 2 << Vp56RacGets(c, 3);
            }
            else if (VpxRacGet(c) != 0)
                s.FilterMode = 1;
            else
                s.FilterMode = 0;
            if (s.SubVersion > 7)
                s.FilterSelection = Vp56RacGets(c, 4);
            else
                s.FilterSelection = 16;
        }

        s.UseHuffman = VpxRacGet(c);

        s.HuffCoeff = 0;
        if (coeffOffset != 0)
        {
            buf += coeffOffset;
            bufSize -= coeffOffset;
            if (bufSize < 0)
            {
                ret = ErrInvalidData;
                goto fail;
            }
            if (s.UseHuffman != 0)
            {
                s.HuffCoeff = 1;
                ret = InitGetBits8(s.Gb, buf, bufSize);
                if (ret < 0)
                    return ret;
            }
            else
            {
                ret = VpxInitRangeDecoder(s.Cc, buf, bufSize);
                if (ret < 0)
                    goto fail;
                s.Ccp = s.Cc;
            }
        }
        else
            s.Ccp = s.C;

        return res;
    fail:
        if (res == VP56_SIZE_CHANGE)
            SetDimensions(s.Avctx, 0, 0);
        return ret;
    }

    internal static void Vp6CoeffOrderTableInit(Vp56Ctx s)
    {
        int i = 0, pos = 0, idx = 1;

        s.Modelp.CoeffIndexToPos[0] = 0;
        for (i = 0; i < 16; i++)
        {
            for (pos = 1; pos < 64; pos++)
            {
                if (s.Modelp.CoeffReorder[pos] == i)
                    s.Modelp.CoeffIndexToPos[idx++] = (byte)pos;
            }
        }

        for (idx = 0; idx < 64; idx++)
        {
            int max = 0;
            for (i = 0; i <= idx; i++)
            {
                int v = s.Modelp.CoeffIndexToPos[i];
                if (v > max)
                    max = v;
            }
            if (s.SubVersion > 6)
                max++;
            s.Modelp.CoeffIndexToIdctSelector[idx] = (byte)max;
        }
    }

    internal static void Vp6DefaultModelsInit(Vp56Ctx s)
    {
        Vp56Model model = s.Modelp;

        model.VectorDct[0] = 162;
        model.VectorDct[1] = 164;
        model.VectorSig[0] = 128;
        model.VectorSig[1] = 128;

        model.MbTypesStats.H().CopyFrom(Vp56DefMbTypesStats.H(), 60);
        model.VectorFdv.H().CopyFrom(Vp6DefFdvVectorModel.H(), 16);
        model.VectorPdv.H().CopyFrom(Vp6DefPdvVectorModel.H(), 14);
        model.CoeffRunv.H().CopyFrom(Vp6DefRunvCoeffModel.H(), 28);
        model.CoeffReorder.H().CopyFrom(s.DefCoeffReorder, 64);

        Vp6CoeffOrderTableInit(s);
    }

    internal static void Vp6ParseVectorModels(Vp56Ctx s)
    {
        VpxRangeCoder c = s.C;
        Vp56Model model = s.Modelp;
        int comp = 0, node = 0;

        for (comp = 0; comp < 2; comp++)
        {
            if (VpxRacGetProbBranchy(c, Vp6SigDctPct[comp * 2]) != 0)
                model.VectorDct[comp] = (byte)Vp56RacGetsNn(c, 7);
            if (VpxRacGetProbBranchy(c, Vp6SigDctPct[comp * 2 + 1]) != 0)
                model.VectorSig[comp] = (byte)Vp56RacGetsNn(c, 7);
        }

        for (comp = 0; comp < 2; comp++)
        {
            for (node = 0; node < 7; node++)
            {
                if (VpxRacGetProbBranchy(c, Vp6PdvPct[comp * 7 + node]) != 0)
                    model.VectorPdv[comp * 7 + node] = (byte)Vp56RacGetsNn(c, 7);
            }
        }

        for (comp = 0; comp < 2; comp++)
        {
            for (node = 0; node < 8; node++)
            {
                if (VpxRacGetProbBranchy(c, Vp6FdvPct[comp * 8 + node]) != 0)
                    model.VectorFdv[comp * 8 + node] = (byte)Vp56RacGetsNn(c, 7);
            }
        }
    }

    internal static int Vp6ParseCoeffModels(Vp56Ctx s)
    {
        VpxRangeCoder c = s.C;
        Vp56Model model = s.Modelp;
        Span<int> defProb = stackalloc int[11];
        int node = 0, cg = 0, ctx = 0, pos = 0;
        int ct = 0;    // code type
        int pt = 0;    // plane type (0 for Y, 1 for U or V)
        int ret = 0;

        defProb.P().Fill(128, 11);

        for (pt = 0; pt < 2; pt++)
        {
            for (node = 0; node < 11; node++)
            {
                if (VpxRacGetProbBranchy(c, Vp6DccvPct[pt * 11 + node]) != 0)
                {
                    defProb[node] = Vp56RacGetsNn(c, 7);
                    model.CoeffDccv[pt * 11 + node] = (byte)defProb[node];
                }
                else if ((s.Frames[0].Flags & AV_FRAME_FLAG_KEY) != 0)
                    model.CoeffDccv[pt * 11 + node] = (byte)defProb[node];
            }
        }

        if (VpxRacGet(c) != 0)
        {
            for (pos = 1; pos < 64; pos++)
            {
                if (VpxRacGetProbBranchy(c, Vp6CoeffReorderPct[pos]) != 0)
                    model.CoeffReorder[pos] = (byte)Vp56RacGets(c, 4);
            }
            Vp6CoeffOrderTableInit(s);
        }

        for (cg = 0; cg < 2; cg++)
        {
            for (node = 0; node < 14; node++)
            {
                if (VpxRacGetProbBranchy(c, Vp6RunvPct[cg * 14 + node]) != 0)
                    model.CoeffRunv[cg * 14 + node] = (byte)Vp56RacGetsNn(c, 7);
            }
        }

        for (ct = 0; ct < 3; ct++)
        {
            for (pt = 0; pt < 2; pt++)
            {
                for (cg = 0; cg < 6; cg++)
                {
                    for (node = 0; node < 11; node++)
                    {
                        if (VpxRacGetProbBranchy(c, Vp6RactPct[ct * 132 + pt * 66 + cg * 11 + node]) != 0)
                        {
                            defProb[node] = Vp56RacGetsNn(c, 7);
                            model.CoeffRact[pt * 198 + ct * 66 + cg * 11 + node] = (byte)defProb[node];
                        }
                        else if ((s.Frames[0].Flags & AV_FRAME_FLAG_KEY) != 0)
                            model.CoeffRact[pt * 198 + ct * 66 + cg * 11 + node] = (byte)defProb[node];
                    }
                }
            }
        }

        if (s.UseHuffman != 0)
        {
            for (pt = 0; pt < 2; pt++)
            {
                ret = Vp6Huff(s, model.CoeffDccv.H(pt * 11), Vp6HuffCoeffMap.H(), 12, pt);
                if (ret < 0)
                    return ret;
                ret = Vp6Huff(s, model.CoeffRunv.H(pt * 14), Vp6HuffRunMap.H(), 9, 2 + pt);
                if (ret < 0)
                    return ret;
                for (ct = 0; ct < 3; ct++)
                {
                    for (int cg2 = 0; cg2 < 4; cg2++)
                    {
                        ret = Vp6Huff(s, model.CoeffRact.H(pt * 198 + ct * 66 + cg2 * 11), Vp6HuffCoeffMap.H(), 12, 4 + pt * 12 + ct * 4 + cg2);
                        if (ret < 0)
                            return ret;
                    }
                }
            }
            s.NbNull.H().Clear(4);
        }
        else
        {
            // coeff_dcct is a linear combination of coeff_dccv
            for (pt = 0; pt < 2; pt++)
            {
                for (ctx = 0; ctx < 3; ctx++)
                {
                    for (node = 0; node < 5; node++)
                        model.CoeffDcct[pt * 180 + ctx * 5 + node] = (byte)Clip((model.CoeffDccv[pt * 11 + node] * Vp6DccvLc[ctx * 10 + node * 2] + 128 >> 8) + Vp6DccvLc[ctx * 10 + node * 2 + 1], 1, 255);
                }
            }
        }
        return 0;
    }

    internal static void Vp6ParseVectorAdjustment(Vp56Ctx s, Ptr<VP56mv> vect)
    {
        VpxRangeCoder c = s.C;
        Vp56Model model = s.Modelp;
        int comp = 0;

        vect[0] = new VP56mv { X = 0, Y = 0 };
        if (s.VectorCandidatePos < 2)
            vect[0] = s.VectorCandidate[0];

        for (comp = 0; comp < 2; comp++)
        {
            int i = 0, delta = 0;

            if (VpxRacGetProbBranchy(c, model.VectorDct[comp]) != 0)
            {
                for (i = 0; (ulong)i < 7UL; i++)
                {
                    int j = Vp6ParseVectorAdjustmentProbOrder[i];
                    delta |= VpxRacGetProb(c, model.VectorFdv[comp * 8 + j]) << j;
                }
                if ((delta & 240) != 0)
                    delta |= VpxRacGetProb(c, model.VectorFdv[comp * 8 + 3]) << 3;
                else
                    delta |= 8;
            }
            else
                delta = Vp56RacGetTree(c, Vp56PvaTree.H(), model.VectorPdv.H(comp * 7));

            if (delta != 0 && VpxRacGetProbBranchy(c, model.VectorSig[comp]) != 0)
                delta = -delta;

            if (comp == 0)
                vect.V.X += (short)delta;
            else
                vect.V.Y += (short)delta;
        }
    }

    /// <summary>Read number of consecutive blocks with null DC or AC. This value is &lt; 74.</summary>
    internal static uint Vp6GetNbNull(Vp56Ctx s)
    {
        int val = (int)GetBits(s.Gb, 2);
        if (val == 2)
            val += (int)GetBits(s.Gb, 2);
        else if (val == 3)
        {
            val = (int)GetBits1(s.Gb) << 2;
            val = 6 + val + (int)GetBits(s.Gb, 2 + val);
        }
        return (uint)val;
    }

    internal static int Vp6ParseCoeffHuffman(Vp56Ctx s)
    {
        Vp56Model model = s.Modelp;
        HPtr<byte> permute = s.IdctScantable.H();
        int vlcCoeff = 0;
        int sign = 0, coeffIdx = 0;
        int b = 0, cg = 0, idx = 0;
        int pt = 0;    // plane type (0 for Y, 1 for U or V)

        for (b = 0; b < 6; b++)
        {
            int ct = 0;    // code type
            if (b > 3)
                pt = 1;
            vlcCoeff = pt;

            for (coeffIdx = 0;;)
            {
                int run = 1;
                if (coeffIdx < 2 && s.NbNull[coeffIdx * 2 + pt] != 0)
                {
                    s.NbNull[coeffIdx * 2 + pt]--;
                    if (coeffIdx != 0)
                        break;
                }
                else
                {
                    if (GetBitsLeft(s.Gb) <= 0)
                        return ErrInvalidData;
                    int coeff = Vp6Sym(s, vlcCoeff);
                    if (coeff == 0)
                    {
                        if (coeffIdx != 0)
                        {
                            int pt2 = coeffIdx >= 6 ? 1 : 0;
                            run += Vp6Sym(s, 2 + pt2);
                            if (run >= 9)
                                run += (int)GetBits(s.Gb, 6);
                        }
                        else
                            s.NbNull[pt] = Vp6GetNbNull(s);
                        ct = 0;
                    }
                    else if (coeff == 11)    // end of block
                    {
                        if (coeffIdx == 1)    // first AC coeff ?
                            s.NbNull[2 + pt] = Vp6GetNbNull(s);
                        break;
                    }
                    else
                    {
                        int coeff2 = Vp56CoeffBias[coeff];
                        if (coeff > 4)
                            coeff2 += (int)GetBits(s.Gb, coeff <= 9 ? coeff - 4 : 11);
                        ct = 1 + (coeff2 > 1 ? 1 : 0);
                        sign = (int)GetBits1(s.Gb);
                        coeff2 = (coeff2 ^ -sign) + sign;
                        if (coeffIdx != 0)
                            coeff2 *= s.DequantAc;
                        idx = model.CoeffIndexToPos[coeffIdx];
                        s.BlockCoeff[b * 64 + permute[idx]] = (short)coeff2;
                    }
                }
                coeffIdx += run;
                if (coeffIdx >= 64)
                    break;
                cg = Min(Vp6CoeffGroups[coeffIdx], 3);
                vlcCoeff = 4 + pt * 12 + ct * 4 + cg;
            }
            s.IdctSelector[b] = model.CoeffIndexToIdctSelector[Min(coeffIdx, 63)];
        }
        return 0;
    }

    internal static int Vp6ParseCoeff(Vp56Ctx s)
    {
        VpxRangeCoder c = s.Ccp;
        Vp56Model model = s.Modelp;
        HPtr<byte> permute = s.IdctScantable.H();
        HPtr<byte> model1 = default, model2 = default, model3 = default;
        int coeff = 0, sign = 0, coeffIdx = 0;
        int b = 0, i = 0, cg = 0, idx = 0, ctx = 0;
        int pt = 0;    // plane type (0 for Y, 1 for U or V)

        if (VpxRacIsEnd(c) != 0)
            return ErrInvalidData;

        for (b = 0; b < 6; b++)
        {
            int ct = 1;    // code type
            int run = 1;

            if (b > 3)
                pt = 1;

            ctx = s.LeftBlock[Vp56B6to4[b]].NotNullDc + s.AboveBlocks[s.AboveBlockIdx[b]].NotNullDc;
            model1 = model.CoeffDccv.H(pt * 11);
            model2 = model.CoeffDcct.H(pt * 180 + ctx * 5);

            coeffIdx = 0;
            for (;;)
            {
                if ((coeffIdx > 1 && ct == 0) || VpxRacGetProbBranchy(c, model2[0]) != 0)
                {
                    // parse a coeff
                    if (VpxRacGetProbBranchy(c, model2[2]) != 0)
                    {
                        if (VpxRacGetProbBranchy(c, model2[3]) != 0)
                        {
                            idx = Vp56RacGetTree(c, Vp56PcTree.H(), model1);
                            coeff = Vp56CoeffBias[idx + 5];
                            for (i = Vp56CoeffBitLength[idx]; i >= 0; i--)
                                coeff += VpxRacGetProb(c, Vp56CoeffParseTable[idx * 11 + i]) << i;
                        }
                        else
                        {
                            if (VpxRacGetProbBranchy(c, model2[4]) != 0)
                                coeff = 3 + VpxRacGetProb(c, model1[5]);
                            else
                                coeff = 2;
                        }
                        ct = 2;
                    }
                    else
                    {
                        ct = 1;
                        coeff = 1;
                    }
                    sign = VpxRacGet(c);
                    coeff = (coeff ^ -sign) + sign;
                    if (coeffIdx != 0)
                        coeff *= s.DequantAc;
                    idx = model.CoeffIndexToPos[coeffIdx];
                    s.BlockCoeff[b * 64 + permute[idx]] = (short)coeff;
                    run = 1;
                }
                else
                {
                    // parse a run
                    ct = 0;
                    if (coeffIdx > 0)
                    {
                        if (VpxRacGetProbBranchy(c, model2[1]) == 0)
                            break;

                        model3 = model.CoeffRunv.H((coeffIdx >= 6 ? 1 : 0) * 14);
                        run = Vp56RacGetTree(c, Vp6PcrTree.H(), model3);
                        if (run == 0)
                        {
                            for (run = 9, i = 0; i < 6; i++)
                                run += VpxRacGetProb(c, model3[i + 8]) << i;
                        }
                    }
                }
                coeffIdx += run;
                if (coeffIdx >= 64)
                    break;
                cg = Vp6CoeffGroups[coeffIdx];
                model1 = (model2 = model.CoeffRact.H(pt * 198 + ct * 66 + cg * 11));
            }

            s.LeftBlock[Vp56B6to4[b]].NotNullDc = s.AboveBlocks[s.AboveBlockIdx[b]].NotNullDc = (byte)(s.BlockCoeff[b * 64] != 0 ? 1 : 0);
            s.IdctSelector[b] = model.CoeffIndexToIdctSelector[Min(coeffIdx, 63)];
        }
        return 0;
    }

    internal static void Vp6FilterDiag2(Vp56Ctx s, HPtr<byte> dst, HPtr<byte> src, int stride, int hWeight, int vWeight)
    {
        HPtr<byte> tmp = s.EdgeEmuBuffer + 16;
        H264Chroma.PutH264ChromaPixelsTab(0, tmp, src, stride, 9, hWeight, 0);
        H264Chroma.PutH264ChromaPixelsTab(0, dst, tmp, stride, 8, 0, vWeight);
    }

    internal static void Vp6Filter(Vp56Ctx s, HPtr<byte> dst, HPtr<byte> src, int offset1, int offset2, int stride, VP56mv mv, int mask, int select, int luma)
    {
        int filter4 = 0;
        int x8 = mv.X & mask;
        int y8 = mv.Y & mask;

        if (luma != 0)
        {
            x8 *= 2;
            y8 *= 2;
            filter4 = s.FilterMode;
            if (filter4 == 2)
            {
                if (s.MaxVectorLength != 0 && (Abs(mv.X) > s.MaxVectorLength || Abs(mv.Y) > s.MaxVectorLength))
                    filter4 = 0;
                else if (s.SampleVarianceThreshold != 0 && Vp56Dsp.Variance(src + offset1, stride) < s.SampleVarianceThreshold)
                    filter4 = 0;
            }
        }

        if ((y8 != 0 && (offset2 - offset1) * s.Flip < 0) || (y8 == 0 && offset1 > offset2))
            offset1 = offset2;

        if (filter4 != 0)
        {
            if (y8 == 0)    // left or right combine
                Vp56Dsp.FilterHv4(dst, src + offset1, stride, 1, Vp6BlockCopyFilter.H(select * 32 + x8 * 4));
            else if (x8 == 0)    // above or below combine
                Vp56Dsp.FilterHv4(dst, src + offset1, stride, stride, Vp6BlockCopyFilter.H(select * 32 + y8 * 4));
            else
                Vp56Dsp.Vp6FilterDiag4(dst, src + (offset1 + ((mv.X ^ mv.Y) >> 31)), stride, Vp6BlockCopyFilter.H(select * 32 + x8 * 4), Vp6BlockCopyFilter.H(select * 32 + y8 * 4));
        }
        else
        {
            if (x8 == 0 || y8 == 0)
                H264Chroma.PutH264ChromaPixelsTab(0, dst, src + offset1, stride, 8, x8, y8);
            else
                Vp6FilterDiag2(s, dst, src + (offset1 + ((mv.X ^ mv.Y) >> 31)), stride, x8, y8);
        }
    }
}
