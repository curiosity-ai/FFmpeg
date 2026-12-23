// Port of libavcodec/vp5.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using FFmpeg.Codec.CPort;
using FFmpeg.Util;
using static FFmpeg.Codec.CPort.Lib;
using static FFmpeg.Codec.CPort.MpvConst;

namespace FFmpeg.Codec.Vp56;

internal static partial class Vp56
{
    internal static int Vp5ParseHeader(Vp56Ctx s, HPtr<byte> buf, int bufSize)
    {
        VpxRangeCoder c = s.C;
        int rows = 0, cols = 0;
        int ret = 0;

        ret = VpxInitRangeDecoder(s.C, buf, bufSize);
        if (ret < 0)
            return ret;
        if (VpxRacGet(c) == 0)
            s.Frames[0].Flags |= AV_FRAME_FLAG_KEY;
        else
            s.Frames[0].Flags &= ~AV_FRAME_FLAG_KEY;
        VpxRacGet(c);
        Vp56InitDequant(s, Vp56RacGets(c, 6));
        if ((s.Frames[0].Flags & AV_FRAME_FLAG_KEY) != 0)
        {
            int renderX = 0, renderY = 0;

            Vp56RacGets(c, 8);
            if (Vp56RacGets(c, 5) > 5)
                return ErrInvalidData;
            Vp56RacGets(c, 2);
            s.Interlaced = Vp56RacGets(c, 1);
            rows = Vp56RacGets(c, 8);    // number of stored macroblock rows
            cols = Vp56RacGets(c, 8);    // number of stored macroblock cols
            if (rows == 0 || cols == 0)
                return ErrInvalidData;
            renderY = Vp56RacGets(c, 8);    // number of displayed macroblock rows
            renderX = Vp56RacGets(c, 8);    // number of displayed macroblock cols
            if (renderX == 0 || renderX > cols || renderY == 0 || renderY > rows)
                return ErrInvalidData;
            Vp56RacGets(c, 2);
            if (s.Macroblocks.IsNull || 16 * cols != s.Avctx.CodedWidth || 16 * rows != s.Avctx.CodedHeight)
            {
                ret = SetDimensions(s.Avctx, 16 * cols, 16 * rows);
                if (ret < 0)
                    return ret;
                return VP56_SIZE_CHANGE;
            }
        }
        else if (s.Macroblocks.IsNull)
            return ErrInvalidData;
        return 0;
    }

    internal static void Vp5ParseVectorAdjustment(Vp56Ctx s, Ptr<VP56mv> vect)
    {
        VpxRangeCoder c = s.C;
        Vp56Model model = s.Modelp;
        int comp = 0, di = 0;

        for (comp = 0; comp < 2; comp++)
        {
            int delta = 0;
            if (VpxRacGetProbBranchy(c, model.VectorDct[comp]) != 0)
            {
                int sign = VpxRacGetProb(c, model.VectorSig[comp]);
                di = VpxRacGetProb(c, model.VectorPdi[comp * 2]);
                di |= VpxRacGetProb(c, model.VectorPdi[comp * 2 + 1]) << 1;
                delta = Vp56RacGetTree(c, Vp56PvaTree.H(), model.VectorPdv.H(comp * 7));
                delta = di | delta << 2;
                delta = (delta ^ -sign) + sign;
            }
            if (comp == 0)
                vect.V.X = (short)delta;
            else
                vect.V.Y = (short)delta;
        }
    }

    internal static void Vp5ParseVectorModels(Vp56Ctx s)
    {
        VpxRangeCoder c = s.C;
        Vp56Model model = s.Modelp;
        int comp = 0, node = 0;

        for (comp = 0; comp < 2; comp++)
        {
            if (VpxRacGetProbBranchy(c, Vp5VmcPct[comp * 11]) != 0)
                model.VectorDct[comp] = (byte)Vp56RacGetsNn(c, 7);
            if (VpxRacGetProbBranchy(c, Vp5VmcPct[comp * 11 + 1]) != 0)
                model.VectorSig[comp] = (byte)Vp56RacGetsNn(c, 7);
            if (VpxRacGetProbBranchy(c, Vp5VmcPct[comp * 11 + 2]) != 0)
                model.VectorPdi[comp * 2] = (byte)Vp56RacGetsNn(c, 7);
            if (VpxRacGetProbBranchy(c, Vp5VmcPct[comp * 11 + 3]) != 0)
                model.VectorPdi[comp * 2 + 1] = (byte)Vp56RacGetsNn(c, 7);
        }

        for (comp = 0; comp < 2; comp++)
        {
            for (node = 0; node < 7; node++)
            {
                if (VpxRacGetProbBranchy(c, Vp5VmcPct[comp * 11 + 4 + node]) != 0)
                    model.VectorPdv[comp * 7 + node] = (byte)Vp56RacGetsNn(c, 7);
            }
        }
    }

    internal static int Vp5ParseCoeffModels(Vp56Ctx s)
    {
        VpxRangeCoder c = s.C;
        Vp56Model model = s.Modelp;
        Span<byte> defProb = stackalloc byte[11];
        int node = 0, cg = 0, ctx = 0;
        int ct = 0;    // code type
        int pt = 0;    // plane type (0 for Y, 1 for U or V)

        defProb.P().Fill(128, 11);

        for (pt = 0; pt < 2; pt++)
        {
            for (node = 0; node < 11; node++)
            {
                if (VpxRacGetProbBranchy(c, Vp5DccvPct[pt * 11 + node]) != 0)
                {
                    defProb[node] = (byte)Vp56RacGetsNn(c, 7);
                    model.CoeffDccv[pt * 11 + node] = defProb[node];
                }
                else if ((s.Frames[0].Flags & AV_FRAME_FLAG_KEY) != 0)
                    model.CoeffDccv[pt * 11 + node] = defProb[node];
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
                        if (VpxRacGetProbBranchy(c, Vp5RactPct[ct * 132 + pt * 66 + cg * 11 + node]) != 0)
                        {
                            defProb[node] = (byte)Vp56RacGetsNn(c, 7);
                            model.CoeffRact[pt * 198 + ct * 66 + cg * 11 + node] = defProb[node];
                        }
                        else if ((s.Frames[0].Flags & AV_FRAME_FLAG_KEY) != 0)
                            model.CoeffRact[pt * 198 + ct * 66 + cg * 11 + node] = defProb[node];
                    }
                }
            }
        }

        // coeff_dcct is a linear combination of coeff_dccv
        for (pt = 0; pt < 2; pt++)
        {
            for (ctx = 0; ctx < 36; ctx++)
            {
                for (node = 0; node < 5; node++)
                    model.CoeffDcct[pt * 180 + ctx * 5 + node] = (byte)Clip((model.CoeffDccv[pt * 11 + node] * Vp5DccvLc[node * 72 + ctx * 2] + 128 >> 8) + Vp5DccvLc[node * 72 + ctx * 2 + 1], 1, 254);
            }
        }

        // coeff_acct is a linear combination of coeff_ract
        for (ct = 0; ct < 3; ct++)
        {
            for (pt = 0; pt < 2; pt++)
            {
                for (cg = 0; cg < 3; cg++)
                {
                    for (ctx = 0; ctx < 6; ctx++)
                    {
                        for (node = 0; node < 5; node++)
                            model.CoeffAcct[pt * 270 + ct * 90 + cg * 30 + ctx * 5 + node] = (byte)Clip((model.CoeffRact[pt * 198 + ct * 66 + cg * 11 + node] * Vp5RactLc[ct * 180 + cg * 60 + node * 12 + ctx * 2] + 128 >> 8) + Vp5RactLc[ct * 180 + cg * 60 + node * 12 + ctx * 2 + 1], 1, 254);
                    }
                }
            }
        }
        return 0;
    }

    internal static int Vp5ParseCoeff(Vp56Ctx s)
    {
        VpxRangeCoder c = s.C;
        Vp56Model model = s.Modelp;
        HPtr<byte> permute = s.IdctScantable.H();
        HPtr<byte> model1 = default, model2 = default;
        int coeff = 0, sign = 0, coeffIdx = 0;
        int b = 0, i = 0, cg = 0, idx = 0, ctx = 0, ctxLast = 0;
        int pt = 0;    // plane type (0 for Y, 1 for U or V)

        if (VpxRacIsEnd(c) != 0)
            return ErrInvalidData;

        for (b = 0; b < 6; b++)
        {
            int ct = 1;    // code type

            if (b > 3)
                pt = 1;

            ctx = 6 * s.CoeffCtx[Vp56B6to4[b] * 64] + s.AboveBlocks[s.AboveBlockIdx[b]].NotNullDc;
            model1 = model.CoeffDccv.H(pt * 11);
            model2 = model.CoeffDcct.H(pt * 180 + ctx * 5);

            coeffIdx = 0;
            for (;;)
            {
                if (VpxRacGetProbBranchy(c, model2[0]) != 0)
                {
                    if (VpxRacGetProbBranchy(c, model2[2]) != 0)
                    {
                        if (VpxRacGetProbBranchy(c, model2[3]) != 0)
                        {
                            s.CoeffCtx[Vp56B6to4[b] * 64 + coeffIdx] = 4;
                            idx = Vp56RacGetTree(c, Vp56PcTree.H(), model1);
                            sign = VpxRacGet(c);
                            coeff = Vp56CoeffBias[idx + 5];
                            for (i = Vp56CoeffBitLength[idx]; i >= 0; i--)
                                coeff += VpxRacGetProb(c, Vp56CoeffParseTable[idx * 11 + i]) << i;
                        }
                        else
                        {
                            if (VpxRacGetProbBranchy(c, model2[4]) != 0)
                            {
                                coeff = 3 + VpxRacGetProb(c, model1[5]);
                                s.CoeffCtx[Vp56B6to4[b] * 64 + coeffIdx] = 3;
                            }
                            else
                            {
                                coeff = 2;
                                s.CoeffCtx[Vp56B6to4[b] * 64 + coeffIdx] = 2;
                            }
                            sign = VpxRacGet(c);
                        }
                        ct = 2;
                    }
                    else
                    {
                        ct = 1;
                        s.CoeffCtx[Vp56B6to4[b] * 64 + coeffIdx] = 1;
                        sign = VpxRacGet(c);
                        coeff = 1;
                    }
                    coeff = (coeff ^ -sign) + sign;
                    if (coeffIdx != 0)
                        coeff *= s.DequantAc;
                    s.BlockCoeff[b * 64 + permute[coeffIdx]] = (short)coeff;
                }
                else
                {
                    if (ct != 0 && VpxRacGetProbBranchy(c, model2[1]) == 0)
                        break;
                    ct = 0;
                    s.CoeffCtx[Vp56B6to4[b] * 64 + coeffIdx] = 0;
                }
                coeffIdx++;
                if (coeffIdx >= 64)
                    break;

                cg = Vp5CoeffGroups[coeffIdx];
                ctx = s.CoeffCtx[Vp56B6to4[b] * 64 + coeffIdx];
                model1 = model.CoeffRact.H(pt * 198 + ct * 66 + cg * 11);
                model2 = (cg > 2 ? model1 : model.CoeffAcct.H(pt * 270 + ct * 90 + cg * 30 + ctx * 5));
            }

            ctxLast = Min(s.CoeffCtxLast[Vp56B6to4[b]], 24);
            s.CoeffCtxLast[Vp56B6to4[b]] = (byte)coeffIdx;
            if (coeffIdx < ctxLast)
            {
                for (i = coeffIdx; i <= ctxLast; i++)
                    s.CoeffCtx[Vp56B6to4[b] * 64 + i] = 5;
            }
            s.AboveBlocks[s.AboveBlockIdx[b]].NotNullDc = s.CoeffCtx[Vp56B6to4[b] * 64];
            s.IdctSelector[b] = 63;
        }
        return 0;
    }

    internal static void Vp5DefaultModelsInit(Vp56Ctx s)
    {
        Vp56Model model = s.Modelp;
        int i = 0;

        for (i = 0; i < 2; i++)
        {
            model.VectorSig[i] = 128;
            model.VectorDct[i] = 128;
            model.VectorPdi[i * 2] = 85;
            model.VectorPdi[i * 2 + 1] = 128;
        }
        model.MbTypesStats.H().CopyFrom(Vp56DefMbTypesStats.H(), 60);
        model.VectorPdv.H().Fill(128, 14);
    }
}
