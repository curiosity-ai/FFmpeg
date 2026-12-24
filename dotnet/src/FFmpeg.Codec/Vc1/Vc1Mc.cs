// Port of libavcodec/vc1_mc.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using FFmpeg.Codec.CPort;
using FFmpeg.Util;
using static FFmpeg.Codec.CPort.Lib;
using static FFmpeg.Codec.CPort.MpvConst;
using static FFmpeg.Codec.Vc1.Vc1Tables;

namespace FFmpeg.Codec.Vc1;

internal static partial class Vc1Dec
{
    internal static void Vc1ScaleLuma(HPtr<byte> srcY, int k, int linesize)
    {
        int i = 0, j = 0;
        for (j = 0; j < k; j++)
        {
            for (i = 0; i < k; i++)
                srcY[i] = (byte)((srcY[i] - 128 >> 1) + 128);
            srcY += linesize;
        }
    }

    internal static void Vc1ScaleChroma(HPtr<byte> srcU, HPtr<byte> srcV, int k, int uvlinesize)
    {
        int i = 0, j = 0;
        for (j = 0; j < k; j++)
        {
            for (i = 0; i < k; i++)
            {
                srcU[i] = (byte)((srcU[i] - 128 >> 1) + 128);
                srcV[i] = (byte)((srcV[i] - 128 >> 1) + 128);
            }
            srcU += uvlinesize;
            srcV += uvlinesize;
        }
    }

    internal static void Vc1LutScaleLuma(HPtr<byte> srcY, HPtr<byte> lut1, HPtr<byte> lut2, int k, int linesize)
    {
        int i = 0, j = 0;

        for (j = 0; j < k; j += 2)
        {
            for (i = 0; i < k; i++)
                srcY[i] = lut1[srcY[i]];
            srcY += linesize;

            if (j + 1 == k)
                break;

            for (i = 0; i < k; i++)
                srcY[i] = lut2[srcY[i]];
            srcY += linesize;
        }
    }

    internal static void Vc1LutScaleChroma(HPtr<byte> srcU, HPtr<byte> srcV, HPtr<byte> lut1, HPtr<byte> lut2, int k, int uvlinesize)
    {
        int i = 0, j = 0;

        for (j = 0; j < k; j += 2)
        {
            for (i = 0; i < k; i++)
            {
                srcU[i] = lut1[srcU[i]];
                srcV[i] = lut1[srcV[i]];
            }
            srcU += uvlinesize;
            srcV += uvlinesize;

            if (j + 1 == k)
                break;

            for (i = 0; i < k; i++)
            {
                srcU[i] = lut2[srcU[i]];
                srcV[i] = lut2[srcV[i]];
            }
            srcU += uvlinesize;
            srcV += uvlinesize;
        }
    }

    internal static int GetLumaMv(VC1Context v, int dir, Ptr<short> tx, Ptr<short> ty)
    {
        MpvCtx s = v.S;
        int idx = v.MvF[dir][s.BlockIndex[0] + v.BlocksOff] | v.MvF[dir][s.BlockIndex[1] + v.BlocksOff] << 1 | v.MvF[dir][s.BlockIndex[2] + v.BlocksOff] << 2 | v.MvF[dir][s.BlockIndex[3] + v.BlocksOff] << 3;
        int oppCount = Popcount4[idx];

        switch (oppCount)
        {
            case 0:
            case 4:
                tx[0] = (short)Median4(s.Mv[dir * 8], s.Mv[dir * 8 + 2], s.Mv[dir * 8 + 4], s.Mv[dir * 8 + 6]);
                ty[0] = (short)Median4(s.Mv[dir * 8 + 1], s.Mv[dir * 8 + 2 + 1], s.Mv[dir * 8 + 4 + 1], s.Mv[dir * 8 + 6 + 1]);
                break;
            case 1:
                tx[0] = (short)MidPred(s.Mv[dir * 8 + (idx < 2 ? 1 : 0) * 2], s.Mv[dir * 8 + (1 + (idx < 4 ? 1 : 0)) * 2], s.Mv[dir * 8 + (2 + (idx < 8 ? 1 : 0)) * 2]);
                ty[0] = (short)MidPred(s.Mv[dir * 8 + (idx < 2 ? 1 : 0) * 2 + 1], s.Mv[dir * 8 + (1 + (idx < 4 ? 1 : 0)) * 2 + 1], s.Mv[dir * 8 + (2 + (idx < 8 ? 1 : 0)) * 2 + 1]);
                break;
            case 3:
                tx[0] = (short)MidPred(s.Mv[dir * 8 + (idx > 13 ? 1 : 0) * 2], s.Mv[dir * 8 + (1 + (idx > 11 ? 1 : 0)) * 2], s.Mv[dir * 8 + (2 + (idx > 7 ? 1 : 0)) * 2]);
                ty[0] = (short)MidPred(s.Mv[dir * 8 + (idx > 13 ? 1 : 0) * 2 + 1], s.Mv[dir * 8 + (1 + (idx > 11 ? 1 : 0)) * 2 + 1], s.Mv[dir * 8 + (2 + (idx > 7 ? 1 : 0)) * 2 + 1]);
                break;
            case 2:
                tx[0] = (short)((s.Mv[dir * 8 + (GetLumaMvIndex2[idx] >> 4) * 2] + s.Mv[dir * 8 + (GetLumaMvIndex2[idx] & 15) * 2]) / 2);
                ty[0] = (short)((s.Mv[dir * 8 + (GetLumaMvIndex2[idx] >> 4) * 2 + 1] + s.Mv[dir * 8 + (GetLumaMvIndex2[idx] & 15) * 2 + 1]) / 2);
                break;
        }
        return oppCount;
    }

    internal static int GetChromaMv(VC1Context v, int dir, Ptr<short> tx, Ptr<short> ty)
    {
        MpvCtx s = v.S;
        int idx = (v.MbType[s.BlockIndex[0]] == 0 ? 1 : 0) | (v.MbType[s.BlockIndex[1]] == 0 ? 1 : 0) << 1 | (v.MbType[s.BlockIndex[2]] == 0 ? 1 : 0) << 2 | (v.MbType[s.BlockIndex[3]] == 0 ? 1 : 0) << 3;
        int validCount = Popcount4[idx];

        switch (validCount)
        {
            case 4:
                tx[0] = (short)Median4(s.Mv[dir * 8], s.Mv[dir * 8 + 2], s.Mv[dir * 8 + 4], s.Mv[dir * 8 + 6]);
                ty[0] = (short)Median4(s.Mv[dir * 8 + 1], s.Mv[dir * 8 + 2 + 1], s.Mv[dir * 8 + 4 + 1], s.Mv[dir * 8 + 6 + 1]);
                break;
            case 3:
                tx[0] = (short)MidPred(s.Mv[dir * 8 + (idx > 13 ? 1 : 0) * 2], s.Mv[dir * 8 + (1 + (idx > 11 ? 1 : 0)) * 2], s.Mv[dir * 8 + (2 + (idx > 7 ? 1 : 0)) * 2]);
                ty[0] = (short)MidPred(s.Mv[dir * 8 + (idx > 13 ? 1 : 0) * 2 + 1], s.Mv[dir * 8 + (1 + (idx > 11 ? 1 : 0)) * 2 + 1], s.Mv[dir * 8 + (2 + (idx > 7 ? 1 : 0)) * 2 + 1]);
                break;
            case 2:
                tx[0] = (short)((s.Mv[dir * 8 + (GetChromaMvIndex2[idx] >> 4) * 2] + s.Mv[dir * 8 + (GetChromaMvIndex2[idx] & 15) * 2]) / 2);
                ty[0] = (short)((s.Mv[dir * 8 + (GetChromaMvIndex2[idx] >> 4) * 2 + 1] + s.Mv[dir * 8 + (GetChromaMvIndex2[idx] & 15) * 2 + 1]) / 2);
                break;
            default:
                return 0;
        }
        return validCount;
    }

    /// <summary>Do motion compensation over 1 macroblock Mostly adapted hpel_motion and qpel_motion from mpegvideo.c</summary>
    internal static void Vc1Mc1mv(VC1Context v, int dir)
    {
        MpvCtx s = v.S;
        HPtr<byte> srcY = default, srcU = default, srcV = default;
        int dxy = 0, mx = 0, my = 0, uvmx = 0, uvmy = 0, srcX = 0, srcY2 = 0, uvsrcX = 0, uvsrcY = 0;
        int vEdgePos = s.VEdgePos >> v.FieldMode;
        int i = 0;
        HPtr<byte> luty = default, lutuv = default;
        int useIc = 0;
        int interlace = 0;
        int linesize = 0, uvlinesize = 0;

        if ((v.FieldMode == 0 || (v.RefFieldType[dir] == 1 && v.CurFieldType == 1)) && v.S.LastPic.Data[0].IsNull)
            return;

        linesize = s.CurPic.Ptr.F.Linesize[0];
        uvlinesize = s.CurPic.Ptr.F.Linesize[1];

        mx = s.Mv[dir * 8];
        my = s.Mv[dir * 8 + 1];

        // store motion vectors for further use in B-frames
        if (s.PictType == AV_PICTURE_TYPE_P)
        {
            for (i = 0; i < 4; i++)
            {
                s.CurPic.MotionVal[1][(s.BlockIndex[i] + v.BlocksOff) * 2] = (short)mx;
                s.CurPic.MotionVal[1][(s.BlockIndex[i] + v.BlocksOff) * 2 + 1] = (short)my;
            }
        }

        uvmx = mx + ((mx & 3) == 3 ? 1 : 0) >> 1;
        uvmy = my + ((my & 3) == 3 ? 1 : 0) >> 1;
        v.LumaMv[s.MbX * 2] = (short)uvmx;
        v.LumaMv[s.MbX * 2 + 1] = (short)uvmy;

        if (v.FieldMode != 0 && v.CurFieldType != v.RefFieldType[dir])
        {
            my = my - 2 + 4 * v.CurFieldType;
            uvmy = uvmy - 2 + 4 * v.CurFieldType;
        }

        // fastuvmc shall be ignored for interlaced frame picture
        if (v.Fastuvmc != 0 && v.Fcm != ILACE_FRAME)
        {
            uvmx = uvmx + (uvmx < 0 ? uvmx & 1 : -(uvmx & 1));
            uvmy = uvmy + (uvmy < 0 ? uvmy & 1 : -(uvmy & 1));
        }
        if (dir == 0)
        {
            if (v.FieldMode != 0 && v.CurFieldType != v.RefFieldType[dir] && v.SecondField != 0)
            {
                srcY = s.CurPic.Data[0];
                srcU = s.CurPic.Data[1];
                srcV = s.CurPic.Data[2];
                luty = v.CurrLuty;
                lutuv = v.CurrLutuv;
                useIc = v.CurrUseIc[0];
                interlace = 1;
            }
            else
            {
                srcY = s.LastPic.Data[0];
                srcU = s.LastPic.Data[1];
                srcV = s.LastPic.Data[2];
                luty = v.LastLuty.H();
                lutuv = v.LastLutuv.H();
                useIc = v.LastUseIc[0];
                interlace = v.LastInterlaced;
            }
        }
        else
        {
            srcY = s.NextPic.Data[0];
            srcU = s.NextPic.Data[1];
            srcV = s.NextPic.Data[2];
            luty = v.NextLuty.H();
            lutuv = v.NextLutuv.H();
            useIc = v.NextUseIc[0];
            interlace = v.NextInterlaced;
        }

        if (srcY.IsNull || srcU.IsNull)
            return;

        srcX = s.MbX * 16 + (mx >> 2);
        srcY2 = s.MbY * 16 + (my >> 2);
        uvsrcX = s.MbX * 8 + (uvmx >> 2);
        uvsrcY = s.MbY * 8 + (uvmy >> 2);

        if (v.Profile != PROFILE_ADVANCED)
        {
            srcX = Clip(srcX, -16, s.MbWidth * 16);
            srcY2 = Clip(srcY2, -16, s.MbHeight * 16);
            uvsrcX = Clip(uvsrcX, -8, s.MbWidth * 8);
            uvsrcY = Clip(uvsrcY, -8, s.MbHeight * 8);
        }
        else
        {
            srcX = Clip(srcX, -17, s.Avctx.CodedWidth);
            uvsrcX = Clip(uvsrcX, -8, s.Avctx.CodedWidth >> 1);
            if (v.Fcm == ILACE_FRAME)
            {
                srcY2 = Clip(srcY2, -18 + (srcY2 & 1), s.Avctx.CodedHeight + (srcY2 & 1));
                uvsrcY = Clip(uvsrcY, -8 + (uvsrcY & 1), (s.Avctx.CodedHeight >> 1) + (uvsrcY & 1));
            }
            else
            {
                srcY2 = Clip(srcY2, -18, s.Avctx.CodedHeight + 1);
                uvsrcY = Clip(uvsrcY, -8, s.Avctx.CodedHeight >> 1);
            }
        }

        srcY += srcY2 * s.Linesize + srcX;
        srcU += uvsrcY * s.Uvlinesize + uvsrcX;
        srcV += uvsrcY * s.Uvlinesize + uvsrcX;

        if (v.FieldMode != 0 && v.RefFieldType[dir] != 0)
        {
            srcY += linesize;
            srcU += uvlinesize;
            srcV += uvlinesize;
        }

        // for grayscale we should not try to read from unknown area

        if (v.Rangeredfrm != 0 || useIc != 0 || s.HEdgePos < 22 || vEdgePos < 22 || (uint)(srcX - s.Mspel) > (uint)(s.HEdgePos - (mx & 3) - 16 - s.Mspel * 3) || (uint)(srcY2 - 1) > (uint)(vEdgePos - (my & 3) - 16 - 3))
        {
            HPtr<byte> ubuf = s.Sc.EdgeEmuBuffer + 19 * s.Linesize;
            HPtr<byte> vbuf = ubuf + 9 * s.Uvlinesize;
            int k = 17 + s.Mspel * 2;

            srcY -= s.Mspel * (1 + s.Linesize);
            if (interlace != 0)
            {
                Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer, srcY, linesize << 1, linesize << 1, k, v.FieldMode != 0 ? k : k + 1 >> 1, srcX - s.Mspel, srcY2 - s.Mspel >> (v.FieldMode == 0 ? 1 : 0), s.HEdgePos, s.VEdgePos >> 1);
                if (v.FieldMode == 0)
                    Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer + linesize, srcY + linesize, linesize << 1, linesize << 1, k, k >> 1, srcX - s.Mspel, srcY2 - s.Mspel + 1 >> 1, s.HEdgePos, s.VEdgePos >> 1);
            }
            else
                Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer, srcY, linesize, linesize, k, v.FieldMode != 0 ? (k << 1) - 1 : k, srcX - s.Mspel, v.FieldMode != 0 ? 2 * (srcY2 - s.Mspel) + v.RefFieldType[dir] : srcY2 - s.Mspel, s.HEdgePos, s.VEdgePos);
            srcY = s.Sc.EdgeEmuBuffer;
            if (interlace != 0)
            {
                Lib.EmulatedEdgeMc(ubuf, srcU, uvlinesize << 1, uvlinesize << 1, 9, v.FieldMode != 0 ? 9 : 5, uvsrcX, uvsrcY >> (v.FieldMode == 0 ? 1 : 0), s.HEdgePos >> 1, s.VEdgePos >> 2);
                Lib.EmulatedEdgeMc(vbuf, srcV, uvlinesize << 1, uvlinesize << 1, 9, v.FieldMode != 0 ? 9 : 5, uvsrcX, uvsrcY >> (v.FieldMode == 0 ? 1 : 0), s.HEdgePos >> 1, s.VEdgePos >> 2);
                if (v.FieldMode == 0)
                {
                    Lib.EmulatedEdgeMc(ubuf + uvlinesize, srcU + uvlinesize, uvlinesize << 1, uvlinesize << 1, 9, 4, uvsrcX, uvsrcY + 1 >> 1, s.HEdgePos >> 1, s.VEdgePos >> 2);
                    Lib.EmulatedEdgeMc(vbuf + uvlinesize, srcV + uvlinesize, uvlinesize << 1, uvlinesize << 1, 9, 4, uvsrcX, uvsrcY + 1 >> 1, s.HEdgePos >> 1, s.VEdgePos >> 2);
                }
            }
            else
            {
                Lib.EmulatedEdgeMc(ubuf, srcU, uvlinesize, uvlinesize, 9, v.FieldMode != 0 ? 17 : 9, uvsrcX, v.FieldMode != 0 ? 2 * uvsrcY + v.RefFieldType[dir] : uvsrcY, s.HEdgePos >> 1, s.VEdgePos >> 1);
                Lib.EmulatedEdgeMc(vbuf, srcV, uvlinesize, uvlinesize, 9, v.FieldMode != 0 ? 17 : 9, uvsrcX, v.FieldMode != 0 ? 2 * uvsrcY + v.RefFieldType[dir] : uvsrcY, s.HEdgePos >> 1, s.VEdgePos >> 1);
            }
            srcU = ubuf;
            srcV = vbuf;
            // if we deal with range reduction we need to scale source blocks
            if (v.Rangeredfrm != 0)
            {
                Vc1ScaleLuma(srcY, k, s.Linesize);
                Vc1ScaleChroma(srcU, srcV, 9, s.Uvlinesize);
            }
            // if we deal with intensity compensation we need to scale source blocks
            if (useIc != 0)
            {
                Vc1LutScaleLuma(srcY, luty + ((v.FieldMode != 0 ? v.RefFieldType[dir] : 0 + srcY2 - s.Mspel & 1) * 256), luty + ((v.FieldMode != 0 ? v.RefFieldType[dir] : 1 + srcY2 - s.Mspel & 1) * 256), k, s.Linesize);
                Vc1LutScaleChroma(srcU, srcV, lutuv + ((v.FieldMode != 0 ? v.RefFieldType[dir] : 0 + uvsrcY & 1) * 256), lutuv + ((v.FieldMode != 0 ? v.RefFieldType[dir] : 1 + uvsrcY & 1) * 256), 9, s.Uvlinesize);
            }
            srcY += s.Mspel * (1 + s.Linesize);
        }

        if (s.Mspel != 0)
        {
            dxy = (my & 3) << 2 | mx & 3;
            v.Vc1dsp.PutVc1MspelPixelsTab(0, dxy, s.Dest[0], srcY, s.Linesize, v.Rnd);
        }
        else
        {
            dxy = my & 2 | (mx & 2) >> 1;
            if (v.Rnd == 0)
                HpelTab.PutPixelsTab(0, dxy, s.Dest[0], srcY, s.Linesize, 16);
            else
                HpelTab.PutNoRndPixelsTab(0, dxy, s.Dest[0], srcY, s.Linesize, 16);
        }

        // Chroma MC always uses qpel bilinear
        uvmx = (uvmx & 3) << 1;
        uvmy = (uvmy & 3) << 1;
        if (v.Rnd == 0)
        {
            H264Chroma.PutH264ChromaPixelsTab(0, s.Dest[1], srcU, s.Uvlinesize, 8, uvmx, uvmy);
            H264Chroma.PutH264ChromaPixelsTab(0, s.Dest[2], srcV, s.Uvlinesize, 8, uvmx, uvmy);
        }
        else
        {
            v.Vc1dsp.PutNoRndVc1ChromaPixelsTab(0, s.Dest[1], srcU, s.Uvlinesize, 8, uvmx, uvmy);
            v.Vc1dsp.PutNoRndVc1ChromaPixelsTab(0, s.Dest[2], srcV, s.Uvlinesize, 8, uvmx, uvmy);
        }
        if (v.FieldMode != 0)
        {
            v.MvF[dir][s.BlockIndex[4] + v.MbOff] = (byte)(v.CurFieldType != v.RefFieldType[dir] ? 1 : 0);
            v.MvF[dir][s.BlockIndex[5] + v.MbOff] = (byte)(v.CurFieldType != v.RefFieldType[dir] ? 1 : 0);
        }
    }

    /// <summary>Do motion compensation for 4-MV macroblock - luminance block</summary>
    internal static void Vc1Mc4mvLuma(VC1Context v, int n, int dir, int avg)
    {
        MpvCtx s = v.S;
        HPtr<byte> srcY = default;
        int dxy = 0, mx = 0, my = 0, srcX = 0, srcY2 = 0;
        int off = 0;
        int fieldmv = v.Fcm == ILACE_FRAME ? v.BlkMvType[s.BlockIndex[n]] : 0;
        int vEdgePos = s.VEdgePos >> v.FieldMode;
        HPtr<byte> luty = default;
        int useIc = 0;
        int interlace = 0;
        int linesize = 0;

        if ((v.FieldMode == 0 || (v.RefFieldType[dir] == 1 && v.CurFieldType == 1)) && v.S.LastPic.Data[0].IsNull)
            return;

        linesize = s.CurPic.Ptr.F.Linesize[0];

        mx = s.Mv[dir * 8 + n * 2];
        my = s.Mv[dir * 8 + n * 2 + 1];

        if (dir == 0)
        {
            if (v.FieldMode != 0 && v.CurFieldType != v.RefFieldType[dir] && v.SecondField != 0)
            {
                srcY = s.CurPic.Data[0];
                luty = v.CurrLuty;
                useIc = v.CurrUseIc[0];
                interlace = 1;
            }
            else
            {
                srcY = s.LastPic.Data[0];
                luty = v.LastLuty.H();
                useIc = v.LastUseIc[0];
                interlace = v.LastInterlaced;
            }
        }
        else
        {
            srcY = s.NextPic.Data[0];
            luty = v.NextLuty.H();
            useIc = v.NextUseIc[0];
            interlace = v.NextInterlaced;
        }

        if (srcY.IsNull)
            return;

        if (v.FieldMode != 0)
        {
            if (v.CurFieldType != v.RefFieldType[dir])
                my = my - 2 + 4 * v.CurFieldType;
        }

        if (s.PictType == AV_PICTURE_TYPE_P && n == 3 && v.FieldMode != 0)
        {
            int oppCount = GetLumaMv(v, 0, s.CurPic.MotionVal[1] + ((s.BlockIndex[0] + v.BlocksOff) * 2), s.CurPic.MotionVal[1] + ((s.BlockIndex[0] + v.BlocksOff) * 2 + 1));
            int k = 0, f = oppCount > 2 ? 1 : 0;
            for (k = 0; k < 4; k++)
                v.MvF[1][s.BlockIndex[k] + v.BlocksOff] = (byte)f;
        }

        if (v.Fcm == ILACE_FRAME)    // not sure if needed for other types of picture
        {
            int qx = 0, qy = 0;
            int width = s.Avctx.CodedWidth;
            int height = s.Avctx.CodedHeight >> 1;
            if (s.PictType == AV_PICTURE_TYPE_P)
            {
                s.CurPic.MotionVal[1][(s.BlockIndex[n] + v.BlocksOff) * 2] = (short)mx;
                s.CurPic.MotionVal[1][(s.BlockIndex[n] + v.BlocksOff) * 2 + 1] = (short)my;
            }
            qx = s.MbX * 16 + (mx >> 2);
            qy = s.MbY * 8 + (my >> 3);

            if (qx < -17)
                mx -= 4 * (qx + 17);
            else if (qx > width)
                mx -= 4 * (qx - width);
            if (qy < -18)
                my -= 8 * (qy + 18);
            else if (qy > height + 1)
                my -= 8 * (qy - height - 1);
        }

        if (v.Fcm == ILACE_FRAME && fieldmv != 0)
            off = (n > 1 ? s.Linesize : 0) + (n & 1) * 8;
        else
            off = s.Linesize * 4 * (n & 2) + (n & 1) * 8;

        srcX = s.MbX * 16 + (n & 1) * 8 + (mx >> 2);
        if (fieldmv == 0)
            srcY2 = s.MbY * 16 + (n & 2) * 4 + (my >> 2);
        else
            srcY2 = s.MbY * 16 + (n > 1 ? 1 : 0) + (my >> 2);

        if (v.Profile != PROFILE_ADVANCED)
        {
            srcX = Clip(srcX, -16, s.MbWidth * 16);
            srcY2 = Clip(srcY2, -16, s.MbHeight * 16);
        }
        else
        {
            srcX = Clip(srcX, -17, s.Avctx.CodedWidth);
            if (v.Fcm == ILACE_FRAME)
                srcY2 = Clip(srcY2, -18 + (srcY2 & 1), s.Avctx.CodedHeight + (srcY2 & 1));
            else
                srcY2 = Clip(srcY2, -18, s.Avctx.CodedHeight + 1);
        }

        srcY += srcY2 * s.Linesize + srcX;
        if (v.FieldMode != 0 && v.RefFieldType[dir] != 0)
            srcY += linesize;

        if (v.Rangeredfrm != 0 || useIc != 0 || s.HEdgePos < 13 || vEdgePos < 23 || (uint)(srcX - s.Mspel) > (uint)(s.HEdgePos - (mx & 3) - 8 - s.Mspel * 2) || (uint)(srcY2 - (s.Mspel << fieldmv)) > (uint)(vEdgePos - (my & 3) - (8 + s.Mspel * 2 << fieldmv)))
        {
            int k = 9 + s.Mspel * 2;

            srcY -= s.Mspel * (1 + (s.Linesize << fieldmv));
            // check emulate edge stride and offset
            if (interlace != 0)
            {
                Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer, srcY, linesize << 1, linesize << 1, k, v.FieldMode != 0 ? k : (k << fieldmv) + 1 >> 1, srcX - s.Mspel, srcY2 - (s.Mspel << fieldmv) >> (v.FieldMode == 0 ? 1 : 0), s.HEdgePos, s.VEdgePos >> 1);
                if (v.FieldMode == 0 && fieldmv == 0)
                    Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer + linesize, srcY + linesize, linesize << 1, linesize << 1, k, k >> 1, srcX - s.Mspel, srcY2 - s.Mspel + 1 >> 1, s.HEdgePos, s.VEdgePos >> 1);
            }
            else
                Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer, srcY, linesize, linesize, k, v.FieldMode != 0 ? (k << 1) - 1 : k << fieldmv, srcX - s.Mspel, v.FieldMode != 0 ? 2 * (srcY2 - s.Mspel) + v.RefFieldType[dir] : srcY2 - (s.Mspel << fieldmv), s.HEdgePos, s.VEdgePos);
            srcY = s.Sc.EdgeEmuBuffer;
            // if we deal with range reduction we need to scale source blocks
            if (v.Rangeredfrm != 0)
                Vc1ScaleLuma(srcY, k, s.Linesize << fieldmv);
            // if we deal with intensity compensation we need to scale source blocks
            if (useIc != 0)
                Vc1LutScaleLuma(srcY, luty + ((v.FieldMode != 0 ? v.RefFieldType[dir] : (0 << fieldmv) + srcY2 - (s.Mspel << fieldmv) & 1) * 256), luty + ((v.FieldMode != 0 ? v.RefFieldType[dir] : (1 << fieldmv) + srcY2 - (s.Mspel << fieldmv) & 1) * 256), k, s.Linesize << fieldmv);
            srcY += s.Mspel * (1 + (s.Linesize << fieldmv));
        }

        if (s.Mspel != 0)
        {
            dxy = (my & 3) << 2 | mx & 3;
            if (avg != 0)
                v.Vc1dsp.AvgVc1MspelPixelsTab(1, dxy, s.Dest[0] + off, srcY, s.Linesize << fieldmv, v.Rnd);
            else
                v.Vc1dsp.PutVc1MspelPixelsTab(1, dxy, s.Dest[0] + off, srcY, s.Linesize << fieldmv, v.Rnd);
        }
        else
        {
            dxy = my & 2 | (mx & 2) >> 1;
            if (v.Rnd == 0)
                HpelTab.PutPixelsTab(1, dxy, s.Dest[0] + off, srcY, s.Linesize, 8);
            else
                HpelTab.PutNoRndPixelsTab(1, dxy, s.Dest[0] + off, srcY, s.Linesize, 8, (s.Avctx.Flags & 1 << 23) != 0);
        }
    }

    /// <summary>Do motion compensation for 4-MV macroblock - both chroma blocks</summary>
    internal static void Vc1Mc4mvChroma(VC1Context v, int dir)
    {
        MpvCtx s = v.S;
        HPtr<byte> srcU = default, srcV = default;
        int uvmx = 0, uvmy = 0, uvsrcX = 0, uvsrcY = 0;
        short tx = 0, ty = 0;
        int chromaRefType = 0;
        int vEdgePos = s.VEdgePos >> v.FieldMode;
        HPtr<byte> lutuv = default;
        int useIc = 0;
        int interlace = 0;
        int uvlinesize = 0;

        if (v.FieldMode == 0 && v.S.LastPic.Data[0].IsNull)
            return;

        // calculate chroma MV vector from four luma MVs
        if (v.FieldMode == 0 || v.Numref == 0)
        {
            int validCount = GetChromaMv(v, dir, new Ptr<short>(ref tx), new Ptr<short>(ref ty));
            if (validCount == 0)
            {
                s.CurPic.MotionVal[1][(s.BlockIndex[0] + v.BlocksOff) * 2] = 0;
                s.CurPic.MotionVal[1][(s.BlockIndex[0] + v.BlocksOff) * 2 + 1] = 0;
                v.LumaMv[s.MbX * 2] = v.LumaMv[s.MbX * 2 + 1] = 0;
                return;    // no need to do MC for intra blocks
            }
            chromaRefType = v.RefFieldType[dir];
        }
        else
        {
            int oppCount = GetLumaMv(v, dir, new Ptr<short>(ref tx), new Ptr<short>(ref ty));
            chromaRefType = v.CurFieldType ^ (oppCount > 2 ? 1 : 0);
        }
        if (v.FieldMode != 0 && chromaRefType == 1 && v.CurFieldType == 1 && v.S.LastPic.Data[0].IsNull)
            return;
        s.CurPic.MotionVal[1][(s.BlockIndex[0] + v.BlocksOff) * 2] = tx;
        s.CurPic.MotionVal[1][(s.BlockIndex[0] + v.BlocksOff) * 2 + 1] = ty;

        uvlinesize = s.CurPic.Ptr.F.Linesize[1];

        uvmx = tx + ((tx & 3) == 3 ? 1 : 0) >> 1;
        uvmy = ty + ((ty & 3) == 3 ? 1 : 0) >> 1;

        v.LumaMv[s.MbX * 2] = (short)uvmx;
        v.LumaMv[s.MbX * 2 + 1] = (short)uvmy;

        if (v.Fastuvmc != 0)
        {
            uvmx = uvmx + (uvmx < 0 ? uvmx & 1 : -(uvmx & 1));
            uvmy = uvmy + (uvmy < 0 ? uvmy & 1 : -(uvmy & 1));
        }
        // Field conversion bias
        if (v.CurFieldType != chromaRefType)
            uvmy += 2 - 4 * chromaRefType;

        uvsrcX = s.MbX * 8 + (uvmx >> 2);
        uvsrcY = s.MbY * 8 + (uvmy >> 2);

        if (v.Profile != PROFILE_ADVANCED)
        {
            uvsrcX = Clip(uvsrcX, -8, s.MbWidth * 8);
            uvsrcY = Clip(uvsrcY, -8, s.MbHeight * 8);
        }
        else
        {
            uvsrcX = Clip(uvsrcX, -8, s.Avctx.CodedWidth >> 1);
            uvsrcY = Clip(uvsrcY, -8, s.Avctx.CodedHeight >> 1);
        }

        if (dir == 0)
        {
            if (v.FieldMode != 0 && v.CurFieldType != chromaRefType && v.SecondField != 0)
            {
                srcU = s.CurPic.Data[1];
                srcV = s.CurPic.Data[2];
                lutuv = v.CurrLutuv;
                useIc = v.CurrUseIc[0];
                interlace = 1;
            }
            else
            {
                srcU = s.LastPic.Data[1];
                srcV = s.LastPic.Data[2];
                lutuv = v.LastLutuv.H();
                useIc = v.LastUseIc[0];
                interlace = v.LastInterlaced;
            }
        }
        else
        {
            srcU = s.NextPic.Data[1];
            srcV = s.NextPic.Data[2];
            lutuv = v.NextLutuv.H();
            useIc = v.NextUseIc[0];
            interlace = v.NextInterlaced;
        }

        if (srcU.IsNull)
            return;

        srcU += uvsrcY * s.Uvlinesize + uvsrcX;
        srcV += uvsrcY * s.Uvlinesize + uvsrcX;

        if (v.FieldMode != 0)
        {
            if (chromaRefType != 0)
            {
                srcU += uvlinesize;
                srcV += uvlinesize;
            }
        }

        if (v.Rangeredfrm != 0 || useIc != 0 || s.HEdgePos < 18 || vEdgePos < 18 || (uint)uvsrcX > (uint)((s.HEdgePos >> 1) - 9) || (uint)uvsrcY > (uint)((vEdgePos >> 1) - 9))
        {
            if (interlace != 0)
            {
                Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer, srcU, uvlinesize << 1, uvlinesize << 1, 9, v.FieldMode != 0 ? 9 : 5, uvsrcX, uvsrcY >> (v.FieldMode == 0 ? 1 : 0), s.HEdgePos >> 1, s.VEdgePos >> 2);
                Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer + 16, srcV, uvlinesize << 1, uvlinesize << 1, 9, v.FieldMode != 0 ? 9 : 5, uvsrcX, uvsrcY >> (v.FieldMode == 0 ? 1 : 0), s.HEdgePos >> 1, s.VEdgePos >> 2);
                if (v.FieldMode == 0)
                {
                    Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer + uvlinesize, srcU + uvlinesize, uvlinesize << 1, uvlinesize << 1, 9, 4, uvsrcX, uvsrcY + 1 >> 1, s.HEdgePos >> 1, s.VEdgePos >> 2);
                    Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer + (16 + uvlinesize), srcV + uvlinesize, uvlinesize << 1, uvlinesize << 1, 9, 4, uvsrcX, uvsrcY + 1 >> 1, s.HEdgePos >> 1, s.VEdgePos >> 2);
                }
            }
            else
            {
                Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer, srcU, uvlinesize, uvlinesize, 9, v.FieldMode != 0 ? 17 : 9, uvsrcX, v.FieldMode != 0 ? 2 * uvsrcY + chromaRefType : uvsrcY, s.HEdgePos >> 1, s.VEdgePos >> 1);
                Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer + 16, srcV, uvlinesize, uvlinesize, 9, v.FieldMode != 0 ? 17 : 9, uvsrcX, v.FieldMode != 0 ? 2 * uvsrcY + chromaRefType : uvsrcY, s.HEdgePos >> 1, s.VEdgePos >> 1);
            }
            srcU = s.Sc.EdgeEmuBuffer;
            srcV = s.Sc.EdgeEmuBuffer + 16;

            // if we deal with range reduction we need to scale source blocks
            if (v.Rangeredfrm != 0)
                Vc1ScaleChroma(srcU, srcV, 9, s.Uvlinesize);
            // if we deal with intensity compensation we need to scale source blocks
            if (useIc != 0)
                Vc1LutScaleChroma(srcU, srcV, lutuv + ((v.FieldMode != 0 ? chromaRefType : 0 + uvsrcY & 1) * 256), lutuv + ((v.FieldMode != 0 ? chromaRefType : 1 + uvsrcY & 1) * 256), 9, s.Uvlinesize);
        }

        // Chroma MC always uses qpel bilinear
        uvmx = (uvmx & 3) << 1;
        uvmy = (uvmy & 3) << 1;
        if (v.Rnd == 0)
        {
            H264Chroma.PutH264ChromaPixelsTab(0, s.Dest[1], srcU, s.Uvlinesize, 8, uvmx, uvmy);
            H264Chroma.PutH264ChromaPixelsTab(0, s.Dest[2], srcV, s.Uvlinesize, 8, uvmx, uvmy);
        }
        else
        {
            v.Vc1dsp.PutNoRndVc1ChromaPixelsTab(0, s.Dest[1], srcU, s.Uvlinesize, 8, uvmx, uvmy);
            v.Vc1dsp.PutNoRndVc1ChromaPixelsTab(0, s.Dest[2], srcV, s.Uvlinesize, 8, uvmx, uvmy);
        }
        if (v.FieldMode != 0)
        {
            v.MvF[dir][s.BlockIndex[4] + v.MbOff] = (byte)(v.CurFieldType != chromaRefType ? 1 : 0);
            v.MvF[dir][s.BlockIndex[5] + v.MbOff] = (byte)(v.CurFieldType != chromaRefType ? 1 : 0);
        }
    }

    /// <summary>Do motion compensation for 4-MV interlaced frame chroma macroblock (both U and V)</summary>
    internal static void Vc1Mc4mvChroma4(VC1Context v, int dir, int dir2, int avg)
    {
        MpvCtx s = v.S;
        HPtr<byte> srcU = default, srcV = default;
        int uvsrcX = 0, uvsrcY = 0;
        InlineArray4<int> uvmxFieldBuf = default;
        Span<int> uvmxField = uvmxFieldBuf;
        InlineArray4<int> uvmyFieldBuf = default;
        Span<int> uvmyField = uvmyFieldBuf;
        int i = 0, off = 0, tx = 0, ty = 0;
        int fieldmv = v.BlkMvType[s.BlockIndex[0]];
        int vDist = fieldmv != 0 ? 1 : 4;    // vertical offset for lower sub-blocks
        int vEdgePos = s.VEdgePos >> 1;
        int useIc = 0;
        int interlace = 0;
        int uvlinesize = 0;
        HPtr<byte> lutuv = default;

        uvlinesize = s.CurPic.Ptr.F.Linesize[1];

        for (i = 0; i < 4; i++)
        {
            int d = i < 2 ? dir : dir2;
            tx = s.Mv[d * 8 + i * 2];
            uvmxField[i] = tx + ((tx & 3) == 3 ? 1 : 0) >> 1;
            ty = s.Mv[d * 8 + i * 2 + 1];
            if (fieldmv != 0)
                uvmyField[i] = (ty >> 4) * 8 + Vc1Mc4mvChroma4SRndtblfield[(ty & 15)];
            else
                uvmyField[i] = ty + ((ty & 3) == 3 ? 1 : 0) >> 1;
        }

        for (i = 0; i < 4; i++)
        {
            off = (i & 1) * 4 + ((i & 2) != 0 ? vDist * s.Uvlinesize : 0);
            uvsrcX = s.MbX * 8 + (i & 1) * 4 + (uvmxField[i] >> 2);
            uvsrcY = s.MbY * 8 + ((i & 2) != 0 ? vDist : 0) + (uvmyField[i] >> 2);
            // FIXME: implement proper pull-back (see vc1cropmv.c, vc1CROPMV_ChromaPullBack())
            uvsrcX = Clip(uvsrcX, -8, s.Avctx.CodedWidth >> 1);
            if (v.Fcm == ILACE_FRAME)
                uvsrcY = Clip(uvsrcY, -8 + (uvsrcY & 1), (s.Avctx.CodedHeight >> 1) + (uvsrcY & 1));
            else
                uvsrcY = Clip(uvsrcY, -8, s.Avctx.CodedHeight >> 1);
            if (i < 2 ? dir != 0 : dir2 != 0)
            {
                srcU = s.NextPic.Data[1];
                srcV = s.NextPic.Data[2];
                lutuv = v.NextLutuv.H();
                useIc = v.NextUseIc[0];
                interlace = v.NextInterlaced;
            }
            else
            {
                srcU = s.LastPic.Data[1];
                srcV = s.LastPic.Data[2];
                lutuv = v.LastLutuv.H();
                useIc = v.LastUseIc[0];
                interlace = v.LastInterlaced;
            }
            if (srcU.IsNull)
                return;
            srcU += uvsrcY * s.Uvlinesize + uvsrcX;
            srcV += uvsrcY * s.Uvlinesize + uvsrcX;
            uvmxField[i] = (uvmxField[i] & 3) << 1;
            uvmyField[i] = (uvmyField[i] & 3) << 1;

            if (useIc != 0 || s.HEdgePos < 10 || vEdgePos < 5 << fieldmv || (uint)uvsrcX > (uint)((s.HEdgePos >> 1) - 5) || (uint)uvsrcY > (uint)(vEdgePos - (5 << fieldmv)))
            {
                if (interlace != 0)
                {
                    Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer, srcU, uvlinesize << 1, uvlinesize << 1, 5, (5 << fieldmv) + 1 >> 1, uvsrcX, uvsrcY >> 1, s.HEdgePos >> 1, s.VEdgePos >> 2);
                    Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer + 16, srcV, uvlinesize << 1, uvlinesize << 1, 5, (5 << fieldmv) + 1 >> 1, uvsrcX, uvsrcY >> 1, s.HEdgePos >> 1, s.VEdgePos >> 2);
                    if (fieldmv == 0)
                    {
                        Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer + uvlinesize, srcU + uvlinesize, uvlinesize << 1, uvlinesize << 1, 5, 2, uvsrcX, uvsrcY + 1 >> 1, s.HEdgePos >> 1, s.VEdgePos >> 2);
                        Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer + (16 + uvlinesize), srcV + uvlinesize, uvlinesize << 1, uvlinesize << 1, 5, 2, uvsrcX, uvsrcY + 1 >> 1, s.HEdgePos >> 1, s.VEdgePos >> 2);
                    }
                }
                else
                {
                    Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer, srcU, uvlinesize, uvlinesize, 5, 5 << fieldmv, uvsrcX, uvsrcY, s.HEdgePos >> 1, s.VEdgePos >> 1);
                    Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer + 16, srcV, uvlinesize, uvlinesize, 5, 5 << fieldmv, uvsrcX, uvsrcY, s.HEdgePos >> 1, s.VEdgePos >> 1);
                }
                srcU = s.Sc.EdgeEmuBuffer;
                srcV = s.Sc.EdgeEmuBuffer + 16;

                // if we deal with intensity compensation we need to scale source blocks
                if (useIc != 0)
                    Vc1LutScaleChroma(srcU, srcV, lutuv + ((uvsrcY + (0 << fieldmv) & 1) * 256), lutuv + ((uvsrcY + (1 << fieldmv) & 1) * 256), 5, s.Uvlinesize << fieldmv);
            }
            if (avg != 0)
            {
                if (v.Rnd == 0)
                {
                    H264Chroma.AvgH264ChromaPixelsTab(1, s.Dest[1] + off, srcU, s.Uvlinesize << fieldmv, 4, uvmxField[i], uvmyField[i]);
                    H264Chroma.AvgH264ChromaPixelsTab(1, s.Dest[2] + off, srcV, s.Uvlinesize << fieldmv, 4, uvmxField[i], uvmyField[i]);
                }
                else
                {
                    v.Vc1dsp.AvgNoRndVc1ChromaPixelsTab(1, s.Dest[1] + off, srcU, s.Uvlinesize << fieldmv, 4, uvmxField[i], uvmyField[i]);
                    v.Vc1dsp.AvgNoRndVc1ChromaPixelsTab(1, s.Dest[2] + off, srcV, s.Uvlinesize << fieldmv, 4, uvmxField[i], uvmyField[i]);
                }
            }
            else
            {
                if (v.Rnd == 0)
                {
                    H264Chroma.PutH264ChromaPixelsTab(1, s.Dest[1] + off, srcU, s.Uvlinesize << fieldmv, 4, uvmxField[i], uvmyField[i]);
                    H264Chroma.PutH264ChromaPixelsTab(1, s.Dest[2] + off, srcV, s.Uvlinesize << fieldmv, 4, uvmxField[i], uvmyField[i]);
                }
                else
                {
                    v.Vc1dsp.PutNoRndVc1ChromaPixelsTab(1, s.Dest[1] + off, srcU, s.Uvlinesize << fieldmv, 4, uvmxField[i], uvmyField[i]);
                    v.Vc1dsp.PutNoRndVc1ChromaPixelsTab(1, s.Dest[2] + off, srcV, s.Uvlinesize << fieldmv, 4, uvmxField[i], uvmyField[i]);
                }
            }
        }
    }

    /// <summary>Motion compensation for direct or interpolated blocks in B-frames</summary>
    internal static void Vc1InterpMc(VC1Context v)
    {
        MpvCtx s = v.S;
        HPtr<byte> srcY = default, srcU = default, srcV = default;
        int dxy = 0, mx = 0, my = 0, uvmx = 0, uvmy = 0, srcX = 0, srcY2 = 0, uvsrcX = 0, uvsrcY = 0;
        int vEdgePos = s.VEdgePos >> v.FieldMode;
        int useIc = v.NextUseIc[0];
        int interlace = v.NextInterlaced;
        int linesize = 0, uvlinesize = 0;

        if (v.FieldMode == 0 && v.S.NextPic.Data[0].IsNull)
            return;

        linesize = s.CurPic.Ptr.F.Linesize[0];
        uvlinesize = s.CurPic.Ptr.F.Linesize[1];

        mx = s.Mv[8];
        my = s.Mv[8 + 1];
        uvmx = mx + ((mx & 3) == 3 ? 1 : 0) >> 1;
        uvmy = my + ((my & 3) == 3 ? 1 : 0) >> 1;
        if (v.FieldMode != 0 && v.CurFieldType != v.RefFieldType[1])
        {
            my = my - 2 + 4 * v.CurFieldType;
            uvmy = uvmy - 2 + 4 * v.CurFieldType;
        }
        if (v.Fastuvmc != 0)
        {
            uvmx = uvmx + (uvmx < 0 ? -(uvmx & 1) : uvmx & 1);
            uvmy = uvmy + (uvmy < 0 ? -(uvmy & 1) : uvmy & 1);
        }
        srcY = s.NextPic.Data[0];
        srcU = s.NextPic.Data[1];
        srcV = s.NextPic.Data[2];

        srcX = s.MbX * 16 + (mx >> 2);
        srcY2 = s.MbY * 16 + (my >> 2);
        uvsrcX = s.MbX * 8 + (uvmx >> 2);
        uvsrcY = s.MbY * 8 + (uvmy >> 2);

        if (v.Profile != PROFILE_ADVANCED)
        {
            srcX = Clip(srcX, -16, s.MbWidth * 16);
            srcY2 = Clip(srcY2, -16, s.MbHeight * 16);
            uvsrcX = Clip(uvsrcX, -8, s.MbWidth * 8);
            uvsrcY = Clip(uvsrcY, -8, s.MbHeight * 8);
        }
        else
        {
            srcX = Clip(srcX, -17, s.Avctx.CodedWidth);
            uvsrcX = Clip(uvsrcX, -8, s.Avctx.CodedWidth >> 1);
            if (v.Fcm == ILACE_FRAME)
            {
                srcY2 = Clip(srcY2, -18 + (srcY2 & 1), s.Avctx.CodedHeight + (srcY2 & 1));
                uvsrcY = Clip(uvsrcY, -8 + (uvsrcY & 1), (s.Avctx.CodedHeight >> 1) + (uvsrcY & 1));
            }
            else
            {
                srcY2 = Clip(srcY2, -18, s.Avctx.CodedHeight + 1);
                uvsrcY = Clip(uvsrcY, -8, s.Avctx.CodedHeight >> 1);
            }
        }

        srcY += srcY2 * s.Linesize + srcX;
        srcU += uvsrcY * s.Uvlinesize + uvsrcX;
        srcV += uvsrcY * s.Uvlinesize + uvsrcX;

        if (v.FieldMode != 0 && v.RefFieldType[1] != 0)
        {
            srcY += linesize;
            srcU += uvlinesize;
            srcV += uvlinesize;
        }

        // for grayscale we should not try to read from unknown area

        if (v.Rangeredfrm != 0 || s.HEdgePos < 22 || vEdgePos < 22 || useIc != 0 || (uint)(srcX - 1) > (uint)(s.HEdgePos - (mx & 3) - 16 - 3) || (uint)(srcY2 - 1) > (uint)(vEdgePos - (my & 3) - 16 - 3))
        {
            HPtr<byte> ubuf = s.Sc.EdgeEmuBuffer + 19 * s.Linesize;
            HPtr<byte> vbuf = ubuf + 9 * s.Uvlinesize;
            int k = 17 + s.Mspel * 2;

            srcY -= s.Mspel * (1 + s.Linesize);
            if (interlace != 0)
            {
                Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer, srcY, linesize << 1, linesize << 1, k, v.FieldMode != 0 ? k : k + 1 >> 1, srcX - s.Mspel, srcY2 - s.Mspel >> (v.FieldMode == 0 ? 1 : 0), s.HEdgePos, s.VEdgePos >> 1);
                if (v.FieldMode == 0)
                    Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer + linesize, srcY + linesize, linesize << 1, linesize << 1, k, k >> 1, srcX - s.Mspel, srcY2 - s.Mspel + 1 >> 1, s.HEdgePos, s.VEdgePos >> 1);
            }
            else
                Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer, srcY, linesize, linesize, k, v.FieldMode != 0 ? (k << 1) - 1 : k, srcX - s.Mspel, v.FieldMode != 0 ? 2 * (srcY2 - s.Mspel) + v.RefFieldType[1] : srcY2 - s.Mspel, s.HEdgePos, s.VEdgePos);
            srcY = s.Sc.EdgeEmuBuffer;
            if (interlace != 0)
            {
                Lib.EmulatedEdgeMc(ubuf, srcU, uvlinesize << 1, uvlinesize << 1, 9, v.FieldMode != 0 ? 9 : 5, uvsrcX, uvsrcY >> (v.FieldMode == 0 ? 1 : 0), s.HEdgePos >> 1, s.VEdgePos >> 2);
                Lib.EmulatedEdgeMc(vbuf, srcV, uvlinesize << 1, uvlinesize << 1, 9, v.FieldMode != 0 ? 9 : 5, uvsrcX, uvsrcY >> (v.FieldMode == 0 ? 1 : 0), s.HEdgePos >> 1, s.VEdgePos >> 2);
                if (v.FieldMode == 0)
                {
                    Lib.EmulatedEdgeMc(ubuf + uvlinesize, srcU + uvlinesize, uvlinesize << 1, uvlinesize << 1, 9, 4, uvsrcX, uvsrcY + 1 >> 1, s.HEdgePos >> 1, s.VEdgePos >> 2);
                    Lib.EmulatedEdgeMc(vbuf + uvlinesize, srcV + uvlinesize, uvlinesize << 1, uvlinesize << 1, 9, 4, uvsrcX, uvsrcY + 1 >> 1, s.HEdgePos >> 1, s.VEdgePos >> 2);
                }
            }
            else
            {
                Lib.EmulatedEdgeMc(ubuf, srcU, uvlinesize, uvlinesize, 9, v.FieldMode != 0 ? 17 : 9, uvsrcX, v.FieldMode != 0 ? 2 * uvsrcY + v.RefFieldType[1] : uvsrcY, s.HEdgePos >> 1, s.VEdgePos >> 1);
                Lib.EmulatedEdgeMc(vbuf, srcV, uvlinesize, uvlinesize, 9, v.FieldMode != 0 ? 17 : 9, uvsrcX, v.FieldMode != 0 ? 2 * uvsrcY + v.RefFieldType[1] : uvsrcY, s.HEdgePos >> 1, s.VEdgePos >> 1);
            }
            srcU = ubuf;
            srcV = vbuf;
            // if we deal with range reduction we need to scale source blocks
            if (v.Rangeredfrm != 0)
            {
                Vc1ScaleLuma(srcY, k, s.Linesize);
                Vc1ScaleChroma(srcU, srcV, 9, s.Uvlinesize);
            }

            if (useIc != 0)
            {
                HPtr<byte> luty = v.NextLuty.H();
                HPtr<byte> lutuv = v.NextLutuv.H();
                Vc1LutScaleLuma(srcY, luty + ((v.FieldMode != 0 ? v.RefFieldType[1] : 0 + srcY2 - s.Mspel & 1) * 256), luty + ((v.FieldMode != 0 ? v.RefFieldType[1] : 1 + srcY2 - s.Mspel & 1) * 256), k, s.Linesize);
                Vc1LutScaleChroma(srcU, srcV, lutuv + ((v.FieldMode != 0 ? v.RefFieldType[1] : 0 + uvsrcY & 1) * 256), lutuv + ((v.FieldMode != 0 ? v.RefFieldType[1] : 1 + uvsrcY & 1) * 256), 9, s.Uvlinesize);
            }
            srcY += s.Mspel * (1 + s.Linesize);
        }

        if (s.Mspel != 0)
        {
            dxy = (my & 3) << 2 | mx & 3;
            v.Vc1dsp.AvgVc1MspelPixelsTab(0, dxy, s.Dest[0], srcY, s.Linesize, v.Rnd);
        }
        else
        {
            dxy = my & 2 | (mx & 2) >> 1;

            if (v.Rnd == 0)
                HpelTab.AvgPixelsTab(0, dxy, s.Dest[0], srcY, s.Linesize, 16);
            else
                HpelTab.AvgNoRndPixelsTab(dxy, s.Dest[0], srcY, s.Linesize, 16);
        }

        // Chroma MC always uses qpel bilinear
        uvmx = (uvmx & 3) << 1;
        uvmy = (uvmy & 3) << 1;
        if (v.Rnd == 0)
        {
            H264Chroma.AvgH264ChromaPixelsTab(0, s.Dest[1], srcU, s.Uvlinesize, 8, uvmx, uvmy);
            H264Chroma.AvgH264ChromaPixelsTab(0, s.Dest[2], srcV, s.Uvlinesize, 8, uvmx, uvmy);
        }
        else
        {
            v.Vc1dsp.AvgNoRndVc1ChromaPixelsTab(0, s.Dest[1], srcU, s.Uvlinesize, 8, uvmx, uvmy);
            v.Vc1dsp.AvgNoRndVc1ChromaPixelsTab(0, s.Dest[2], srcV, s.Uvlinesize, 8, uvmx, uvmy);
        }
    }
}
