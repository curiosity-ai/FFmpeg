// Port of libavcodec/vc1_pred.c (LGPL-2.1-or-later).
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
    internal static int ScaleMv(int value, int bfrac, int inv, int qs)
    {
        int n = bfrac;
        if (inv != 0)
            n -= 256;
        if (qs == 0)
            return 2 * (value * n + 255 >> 9);
        return value * n + 128 >> 8;
    }

    internal static int ScaleforsameX(VC1Context v, int n, int dir)
    {
        int scaledvalue = 0, refdist = 0;
        int scalesame1 = 0, scalesame2 = 0;
        int scalezone1X = 0, zone1offsetX = 0;
        int tableIndex = dir ^ v.SecondField;

        if (v.S.PictType != AV_PICTURE_TYPE_B)
            refdist = v.Refdist;
        else
            refdist = dir != 0 ? v.Brfd : v.Frfd;
        if (refdist > 3)
            refdist = 3;
        scalesame1 = Vc1FieldMvpredScales[tableIndex * 28 + 4 + refdist];
        scalesame2 = Vc1FieldMvpredScales[tableIndex * 28 + 8 + refdist];
        scalezone1X = Vc1FieldMvpredScales[tableIndex * 28 + 12 + refdist];
        zone1offsetX = Vc1FieldMvpredScales[tableIndex * 28 + 20 + refdist];

        if (Abs(n) > 255)
            scaledvalue = n;
        else
        {
            if (Abs(n) < scalezone1X)
                scaledvalue = n * scalesame1 >> 8;
            else
            {
                if (n < 0)
                    scaledvalue = (n * scalesame2 >> 8) - zone1offsetX;
                else
                    scaledvalue = (n * scalesame2 >> 8) + zone1offsetX;
            }
        }
        return Clip(scaledvalue, -v.RangeX, v.RangeX - 1);
    }

    internal static int ScaleforsameY(VC1Context v, int n, int dir)
    {
        int scaledvalue = 0, refdist = 0;
        int scalesame1 = 0, scalesame2 = 0;
        int scalezone1Y = 0, zone1offsetY = 0;
        int tableIndex = dir ^ v.SecondField;

        if (v.S.PictType != AV_PICTURE_TYPE_B)
            refdist = v.Refdist;
        else
            refdist = dir != 0 ? v.Brfd : v.Frfd;
        if (refdist > 3)
            refdist = 3;
        scalesame1 = Vc1FieldMvpredScales[tableIndex * 28 + 4 + refdist];
        scalesame2 = Vc1FieldMvpredScales[tableIndex * 28 + 8 + refdist];
        scalezone1Y = Vc1FieldMvpredScales[tableIndex * 28 + 16 + refdist];
        zone1offsetY = Vc1FieldMvpredScales[tableIndex * 28 + 24 + refdist];

        if (Abs(n) > 63)
            scaledvalue = n;
        else
        {
            if (Abs(n) < scalezone1Y)
                scaledvalue = n * scalesame1 >> 8;
            else
            {
                if (n < 0)
                    scaledvalue = (n * scalesame2 >> 8) - zone1offsetY;
                else
                    scaledvalue = (n * scalesame2 >> 8) + zone1offsetY;
            }
        }

        if (v.CurFieldType != 0 && v.RefFieldType[dir] == 0)
            return Clip(scaledvalue, -v.RangeY / 2 + 1, v.RangeY / 2);
        else
            return Clip(scaledvalue, -v.RangeY / 2, v.RangeY / 2 - 1);
    }

    internal static int ScaleforoppX(VC1Context v, int n)
    {
        int scalezone1X = 0, zone1offsetX = 0;
        int scaleopp1 = 0, scaleopp2 = 0, brfd = 0;
        int scaledvalue = 0;

        brfd = Min(v.Brfd, 3);
        scalezone1X = Vc1BFieldMvpredScales[12 + brfd];
        zone1offsetX = Vc1BFieldMvpredScales[20 + brfd];
        scaleopp1 = Vc1BFieldMvpredScales[4 + brfd];
        scaleopp2 = Vc1BFieldMvpredScales[8 + brfd];

        if (Abs(n) > 255)
            scaledvalue = n;
        else
        {
            if (Abs(n) < scalezone1X)
                scaledvalue = n * scaleopp1 >> 8;
            else
            {
                if (n < 0)
                    scaledvalue = (n * scaleopp2 >> 8) - zone1offsetX;
                else
                    scaledvalue = (n * scaleopp2 >> 8) + zone1offsetX;
            }
        }
        return Clip(scaledvalue, -v.RangeX, v.RangeX - 1);
    }

    internal static int ScaleforoppY(VC1Context v, int n, int dir)
    {
        int scalezone1Y = 0, zone1offsetY = 0;
        int scaleopp1 = 0, scaleopp2 = 0, brfd = 0;
        int scaledvalue = 0;

        brfd = Min(v.Brfd, 3);
        scalezone1Y = Vc1BFieldMvpredScales[16 + brfd];
        zone1offsetY = Vc1BFieldMvpredScales[24 + brfd];
        scaleopp1 = Vc1BFieldMvpredScales[4 + brfd];
        scaleopp2 = Vc1BFieldMvpredScales[8 + brfd];

        if (Abs(n) > 63)
            scaledvalue = n;
        else
        {
            if (Abs(n) < scalezone1Y)
                scaledvalue = n * scaleopp1 >> 8;
            else
            {
                if (n < 0)
                    scaledvalue = (n * scaleopp2 >> 8) - zone1offsetY;
                else
                    scaledvalue = (n * scaleopp2 >> 8) + zone1offsetY;
            }
        }
        if (v.CurFieldType != 0 && v.RefFieldType[dir] == 0)
            return Clip(scaledvalue, -v.RangeY / 2 + 1, v.RangeY / 2);
        else
            return Clip(scaledvalue, -v.RangeY / 2, v.RangeY / 2 - 1);
    }

    internal static int Scaleforsame(VC1Context v, int n, int dim, int dir)
    {
        int brfd = 0, scalesame = 0;
        int hpel = 1 - v.S.QuarterSample;

        n >>= hpel;
        if (v.S.PictType != AV_PICTURE_TYPE_B || v.SecondField != 0 || dir == 0)
        {
            if (dim != 0)
                n = ScaleforsameY(v, n, dir) * (1 << hpel);
            else
                n = ScaleforsameX(v, n, dir) * (1 << hpel);
            return n;
        }
        brfd = Min(v.Brfd, 3);
        scalesame = Vc1BFieldMvpredScales[brfd];

        n = (n * scalesame >> 8) * (1 << hpel);
        return n;
    }

    internal static int Scaleforopp(VC1Context v, int n, int dim, int dir)
    {
        int refdist = 0, scaleopp = 0;
        int hpel = 1 - v.S.QuarterSample;

        n >>= hpel;
        if (v.S.PictType == AV_PICTURE_TYPE_B && v.SecondField == 0 && dir == 1)
        {
            if (dim != 0)
                n = ScaleforoppY(v, n, dir) * (1 << hpel);
            else
                n = ScaleforoppX(v, n) * (1 << hpel);
            return n;
        }
        if (v.S.PictType != AV_PICTURE_TYPE_B)
            refdist = v.Refdist;
        else
            refdist = dir != 0 ? v.Brfd : v.Frfd;
        refdist = Min(refdist, 3);
        scaleopp = Vc1FieldMvpredScales[(dir ^ v.SecondField) * 28 + refdist];

        n = (n * scaleopp >> 8) * (1 << hpel);
        return n;
    }

    /// <summary>Predict and set motion vector</summary>
    internal static void Vc1PredMv(VC1Context v, int n, int dmvX, int dmvY, int mv1, int rX, int rY, HPtr<byte> isIntra, int predFlag, int dir)
    {
        MpvCtx s = v.S;
        int xy = 0, wrap = 0, off = 0;
        int px = 0, py = 0;
        int sum = 0;
        bool mixedmvPic = false;
        int numSamefield = 0, numOppfield = 0;
        int opposite = 0, aF = 0, bF = 0, cF = 0;
        InlineArray2<short> fieldPredABuf = default;
        Span<short> fieldPredA = fieldPredABuf;
        InlineArray2<short> fieldPredBBuf = default;
        Span<short> fieldPredB = fieldPredBBuf;
        InlineArray2<short> fieldPredCBuf = default;
        Span<short> fieldPredC = fieldPredCBuf;
        bool aValid = false, bValid = false, cValid = false;
        int hybridmvThresh = 0, yBias = 0;

        if (v.MvMode == MV_PMODE_MIXED_MV || (v.MvMode == MV_PMODE_INTENSITY_COMP && v.MvMode2 == MV_PMODE_MIXED_MV))
            mixedmvPic = true;
        else
            mixedmvPic = false;
        // scale MV difference to be quad-pel
        if (s.QuarterSample == 0)
        {
            dmvX *= 2;
            dmvY *= 2;
        }

        wrap = s.B8Stride;
        xy = s.BlockIndex[n];

        if (s.MbIntra != 0)
        {
            s.Mv[n * 2] = s.CurPic.MotionVal[0][(xy + v.BlocksOff) * 2] = 0;
            s.Mv[n * 2 + 1] = s.CurPic.MotionVal[0][(xy + v.BlocksOff) * 2 + 1] = 0;
            s.CurPic.MotionVal[1][(xy + v.BlocksOff) * 2] = 0;
            s.CurPic.MotionVal[1][(xy + v.BlocksOff) * 2 + 1] = 0;
            if (mv1 != 0)    // duplicate motion data for 1-MV block
            {
                s.CurPic.MotionVal[0][(xy + 1 + v.BlocksOff) * 2] = 0;
                s.CurPic.MotionVal[0][(xy + 1 + v.BlocksOff) * 2 + 1] = 0;
                s.CurPic.MotionVal[0][(xy + wrap + v.BlocksOff) * 2] = 0;
                s.CurPic.MotionVal[0][(xy + wrap + v.BlocksOff) * 2 + 1] = 0;
                s.CurPic.MotionVal[0][(xy + wrap + 1 + v.BlocksOff) * 2] = 0;
                s.CurPic.MotionVal[0][(xy + wrap + 1 + v.BlocksOff) * 2 + 1] = 0;
                v.LumaMv[s.MbX * 2] = v.LumaMv[s.MbX * 2 + 1] = 0;
                s.CurPic.MotionVal[1][(xy + 1 + v.BlocksOff) * 2] = 0;
                s.CurPic.MotionVal[1][(xy + 1 + v.BlocksOff) * 2 + 1] = 0;
                s.CurPic.MotionVal[1][(xy + wrap + v.BlocksOff) * 2] = 0;
                s.CurPic.MotionVal[1][(xy + wrap + v.BlocksOff) * 2 + 1] = 0;
                s.CurPic.MotionVal[1][(xy + wrap + 1 + v.BlocksOff) * 2] = 0;
                s.CurPic.MotionVal[1][(xy + wrap + 1 + v.BlocksOff) * 2 + 1] = 0;
            }
            return;
        }

        aValid = s.FirstSliceLine == 0 || n == 2 || n == 3;
        bValid = aValid;
        cValid = s.MbX != 0 || n == 1 || n == 3;
        if (mv1 != 0)
        {
            if (v.FieldMode != 0 && mixedmvPic)
                off = s.MbX == s.MbWidth - 1 ? -2 : 2;
            else
                off = s.MbX == s.MbWidth - 1 ? -1 : 2;
            bValid = bValid && s.MbWidth > 1;
        }
        else
        {
            // in 4-MV mode different blocks have different B predictor position
            switch (n)
            {
                case 0:
                    if (v.ResRtmFlag != 0)
                        off = s.MbX != 0 ? -1 : 1;
                    else
                        off = s.MbX != 0 ? -1 : 2 * s.MbWidth - wrap - 1;
                    break;
                case 1:
                    off = s.MbX == s.MbWidth - 1 ? -1 : 1;
                    break;
                case 2:
                    off = 1;
                    break;
                case 3:
                    off = -1;
                    break;
            }
            if (v.FieldMode != 0 && s.MbWidth == 1)
                bValid = bValid && cValid;
        }

        if (v.FieldMode != 0)
        {
            aValid = aValid && isIntra[xy - wrap] == 0;
            bValid = bValid && isIntra[xy - wrap + off] == 0;
            cValid = cValid && isIntra[xy - 1] == 0;
        }

        if (aValid)
        {
            HPtr<short> a = s.CurPic.MotionVal[dir] + ((xy - wrap + v.BlocksOff) * 2);
            aF = v.MvF[dir][xy - wrap + v.BlocksOff];
            numOppfield += aF;
            numSamefield += 1 - aF;
            fieldPredA[0] = a[0];
            fieldPredA[1] = a[1];
        }
        else
        {
            fieldPredA[0] = fieldPredA[1] = 0;
            aF = 0;
        }
        if (bValid)
        {
            HPtr<short> b = s.CurPic.MotionVal[dir] + ((xy - wrap + off + v.BlocksOff) * 2);
            bF = v.MvF[dir][xy - wrap + off + v.BlocksOff];
            numOppfield += bF;
            numSamefield += 1 - bF;
            fieldPredB[0] = b[0];
            fieldPredB[1] = b[1];
        }
        else
        {
            fieldPredB[0] = fieldPredB[1] = 0;
            bF = 0;
        }
        if (cValid)
        {
            HPtr<short> c = s.CurPic.MotionVal[dir] + ((xy - 1 + v.BlocksOff) * 2);
            cF = v.MvF[dir][xy - 1 + v.BlocksOff];
            numOppfield += cF;
            numSamefield += 1 - cF;
            fieldPredC[0] = c[0];
            fieldPredC[1] = c[1];
        }
        else
        {
            fieldPredC[0] = fieldPredC[1] = 0;
            cF = 0;
        }

        if (v.FieldMode != 0)
        {
            if (v.Numref == 0)
            {
                // REFFIELD determines if the last field or the second-last field is
                // to be used as reference
                opposite = 1 - v.Reffield;
            }
            else
            {
                if (numSamefield <= numOppfield)
                    opposite = 1 - predFlag;
                else
                    opposite = predFlag;
            }
        }
        else
            opposite = 0;
        if (opposite != 0)
        {
            v.MvF[dir][xy + v.BlocksOff] = 1;
            v.RefFieldType[dir] = v.CurFieldType == 0 ? 1 : 0;
            if (aValid && aF == 0)
            {
                fieldPredA[0] = (short)Scaleforopp(v, fieldPredA[0], 0, dir);
                fieldPredA[1] = (short)Scaleforopp(v, fieldPredA[1], 1, dir);
            }
            if (bValid && bF == 0)
            {
                fieldPredB[0] = (short)Scaleforopp(v, fieldPredB[0], 0, dir);
                fieldPredB[1] = (short)Scaleforopp(v, fieldPredB[1], 1, dir);
            }
            if (cValid && cF == 0)
            {
                fieldPredC[0] = (short)Scaleforopp(v, fieldPredC[0], 0, dir);
                fieldPredC[1] = (short)Scaleforopp(v, fieldPredC[1], 1, dir);
            }
        }
        else
        {
            v.MvF[dir][xy + v.BlocksOff] = 0;
            v.RefFieldType[dir] = v.CurFieldType;
            if (aValid && aF != 0)
            {
                fieldPredA[0] = (short)Scaleforsame(v, fieldPredA[0], 0, dir);
                fieldPredA[1] = (short)Scaleforsame(v, fieldPredA[1], 1, dir);
            }
            if (bValid && bF != 0)
            {
                fieldPredB[0] = (short)Scaleforsame(v, fieldPredB[0], 0, dir);
                fieldPredB[1] = (short)Scaleforsame(v, fieldPredB[1], 1, dir);
            }
            if (cValid && cF != 0)
            {
                fieldPredC[0] = (short)Scaleforsame(v, fieldPredC[0], 0, dir);
                fieldPredC[1] = (short)Scaleforsame(v, fieldPredC[1], 1, dir);
            }
        }

        if (aValid)
        {
            px = fieldPredA[0];
            py = fieldPredA[1];
        }
        else if (cValid)
        {
            px = fieldPredC[0];
            py = fieldPredC[1];
        }
        else if (bValid)
        {
            px = fieldPredB[0];
            py = fieldPredB[1];
        }
        else
        {
            px = 0;
            py = 0;
        }

        if (numSamefield + numOppfield > 1)
        {
            px = MidPred(fieldPredA[0], fieldPredB[0], fieldPredC[0]);
            py = MidPred(fieldPredA[1], fieldPredB[1], fieldPredC[1]);
        }

        // Pullback MV as specified in 8.3.5.3.4
        if (v.FieldMode == 0)
        {
            int qx = 0, qy = 0, x = 0, y = 0;
            int mv = mv1 != 0 ? -60 : -28;
            qx = (s.MbX << 6) + (n == 1 || n == 3 ? 32 : 0);
            qy = (s.MbY << 6) + (n == 2 || n == 3 ? 32 : 0);
            x = (s.MbWidth << 6) - 4;
            y = (s.MbHeight << 6) - 4;
            if (qx + px < mv)
                px = mv - qx;
            if (qy + py < mv)
                py = mv - qy;
            if (qx + px > x)
                px = x - qx;
            if (qy + py > y)
                py = y - qy;
        }

        if (v.FieldMode == 0 || s.PictType != AV_PICTURE_TYPE_B)
        {
            // Calculate hybrid prediction as specified in 8.3.5.3.5 (also 10.3.5.4.3.5)
            hybridmvThresh = 32;
            if (aValid && cValid)
            {
                if (isIntra[xy - wrap] != 0)
                    sum = Abs(px) + Abs(py);
                else
                    sum = Abs(px - fieldPredA[0]) + Abs(py - fieldPredA[1]);
                if (sum > hybridmvThresh)
                {
                    if (GetBits1(v.Gb) != 0)    // read HYBRIDPRED bit
                    {
                        px = fieldPredA[0];
                        py = fieldPredA[1];
                    }
                    else
                    {
                        px = fieldPredC[0];
                        py = fieldPredC[1];
                    }
                }
                else
                {
                    if (isIntra[xy - 1] != 0)
                        sum = Abs(px) + Abs(py);
                    else
                        sum = Abs(px - fieldPredC[0]) + Abs(py - fieldPredC[1]);
                    if (sum > hybridmvThresh)
                    {
                        if (GetBits1(v.Gb) != 0)
                        {
                            px = fieldPredA[0];
                            py = fieldPredA[1];
                        }
                        else
                        {
                            px = fieldPredC[0];
                            py = fieldPredC[1];
                        }
                    }
                }
            }
        }

        if (v.FieldMode != 0 && v.Numref != 0)
            rY >>= 1;
        if (v.FieldMode != 0 && v.CurFieldType != 0 && v.RefFieldType[dir] == 0)
            yBias = 1;
        // store MV using signed modulus of MV range defined in 4.11
        s.Mv[dir * 8 + n * 2] = s.CurPic.MotionVal[dir][(xy + v.BlocksOff) * 2] = (short)((px + dmvX + rX & (rX << 1) - 1) - rX);
        s.Mv[dir * 8 + n * 2 + 1] = s.CurPic.MotionVal[dir][(xy + v.BlocksOff) * 2 + 1] = (short)((py + dmvY + rY - yBias & (rY << 1) - 1) - rY + yBias);
        if (mv1 != 0)    // duplicate motion data for 1-MV block
        {
            s.CurPic.MotionVal[dir][(xy + 1 + v.BlocksOff) * 2] = s.CurPic.MotionVal[dir][(xy + v.BlocksOff) * 2];
            s.CurPic.MotionVal[dir][(xy + 1 + v.BlocksOff) * 2 + 1] = s.CurPic.MotionVal[dir][(xy + v.BlocksOff) * 2 + 1];
            s.CurPic.MotionVal[dir][(xy + wrap + v.BlocksOff) * 2] = s.CurPic.MotionVal[dir][(xy + v.BlocksOff) * 2];
            s.CurPic.MotionVal[dir][(xy + wrap + v.BlocksOff) * 2 + 1] = s.CurPic.MotionVal[dir][(xy + v.BlocksOff) * 2 + 1];
            s.CurPic.MotionVal[dir][(xy + wrap + 1 + v.BlocksOff) * 2] = s.CurPic.MotionVal[dir][(xy + v.BlocksOff) * 2];
            s.CurPic.MotionVal[dir][(xy + wrap + 1 + v.BlocksOff) * 2 + 1] = s.CurPic.MotionVal[dir][(xy + v.BlocksOff) * 2 + 1];
            v.MvF[dir][xy + 1 + v.BlocksOff] = v.MvF[dir][xy + v.BlocksOff];
            v.MvF[dir][xy + wrap + v.BlocksOff] = v.MvF[dir][xy + wrap + 1 + v.BlocksOff] = v.MvF[dir][xy + v.BlocksOff];
        }
    }

    /// <summary>Predict and set motion vector for interlaced frame picture MBs</summary>
    internal static void Vc1PredMvIntfr(VC1Context v, int n, int dmvX, int dmvY, int mvn, int rX, int rY, int dir)
    {
        MpvCtx s = v.S;
        int xy = 0, wrap = 0, off = 0;
        InlineArray2<int> aBuf = default;
        Span<int> a = aBuf;
        InlineArray2<int> bBuf = default;
        Span<int> b = bBuf;
        InlineArray2<int> cBuf = default;
        Span<int> c = cBuf;
        int px = 0, py = 0;
        bool aValid = false, bValid = false;
        int cValid = 0;
        int fieldA = 0, fieldB = 0, fieldC = 0;    // 0: same, 1: opposite
        int totalValid = 0, numSamefield = 0, numOppfield = 0;
        int posC = 0, posB = 0, nAdj = 0;

        wrap = s.B8Stride;
        xy = s.BlockIndex[n];

        if (s.MbIntra != 0)
        {
            s.Mv[n * 2] = s.CurPic.MotionVal[0][xy * 2] = 0;
            s.Mv[n * 2 + 1] = s.CurPic.MotionVal[0][xy * 2 + 1] = 0;
            s.CurPic.MotionVal[1][xy * 2] = 0;
            s.CurPic.MotionVal[1][xy * 2 + 1] = 0;
            if (mvn == 1)    // duplicate motion data for 1-MV block
            {
                s.CurPic.MotionVal[0][(xy + 1) * 2] = 0;
                s.CurPic.MotionVal[0][(xy + 1) * 2 + 1] = 0;
                s.CurPic.MotionVal[0][(xy + wrap) * 2] = 0;
                s.CurPic.MotionVal[0][(xy + wrap) * 2 + 1] = 0;
                s.CurPic.MotionVal[0][(xy + wrap + 1) * 2] = 0;
                s.CurPic.MotionVal[0][(xy + wrap + 1) * 2 + 1] = 0;
                v.LumaMv[s.MbX * 2] = v.LumaMv[s.MbX * 2 + 1] = 0;
                s.CurPic.MotionVal[1][(xy + 1) * 2] = 0;
                s.CurPic.MotionVal[1][(xy + 1) * 2 + 1] = 0;
                s.CurPic.MotionVal[1][(xy + wrap) * 2] = 0;
                s.CurPic.MotionVal[1][(xy + wrap) * 2 + 1] = 0;
                s.CurPic.MotionVal[1][(xy + wrap + 1) * 2] = 0;
                s.CurPic.MotionVal[1][(xy + wrap + 1) * 2 + 1] = 0;
            }
            return;
        }

        off = n == 0 || n == 1 ? 1 : -1;
        // predict A
        if (s.MbX != 0 || n == 1 || n == 3)
        {
            if (v.BlkMvType[xy] != 0 || (v.BlkMvType[xy] == 0 && v.BlkMvType[xy - 1] == 0))    // or both have frame MV
            {
                a[0] = s.CurPic.MotionVal[dir][(xy - 1) * 2];
                a[1] = s.CurPic.MotionVal[dir][(xy - 1) * 2 + 1];
                aValid = true;
            }
            else
            {
                a[0] = s.CurPic.MotionVal[dir][(xy - 1) * 2] + s.CurPic.MotionVal[dir][(xy - 1 + off * wrap) * 2] + 1 >> 1;
                a[1] = s.CurPic.MotionVal[dir][(xy - 1) * 2 + 1] + s.CurPic.MotionVal[dir][(xy - 1 + off * wrap) * 2 + 1] + 1 >> 1;
                aValid = true;
            }
            if ((n & 1) == 0 && v.IsIntra[s.MbX - 1] != 0)
            {
                aValid = false;
                a[0] = a[1] = 0;
            }
        }
        else
            a[0] = a[1] = 0;
        // Predict B and C
        b[0] = b[1] = c[0] = c[1] = 0;
        if (n == 0 || n == 1 || v.BlkMvType[xy] != 0)
        {
            if (s.FirstSliceLine == 0)
            {
                if (v.IsIntra[s.MbX - s.MbStride] == 0)
                {
                    bValid = true;
                    nAdj = n | 2;
                    posB = s.BlockIndex[nAdj] - 2 * wrap;
                    if (v.BlkMvType[posB] != 0 && v.BlkMvType[xy] != 0)
                        nAdj = n & 2 | n & 1;
                    b[0] = s.CurPic.MotionVal[dir][(s.BlockIndex[nAdj] - 2 * wrap) * 2];
                    b[1] = s.CurPic.MotionVal[dir][(s.BlockIndex[nAdj] - 2 * wrap) * 2 + 1];
                    if (v.BlkMvType[posB] != 0 && v.BlkMvType[xy] == 0)
                    {
                        b[0] = b[0] + s.CurPic.MotionVal[dir][(s.BlockIndex[(nAdj ^ 2)] - 2 * wrap) * 2] + 1 >> 1;
                        b[1] = b[1] + s.CurPic.MotionVal[dir][(s.BlockIndex[(nAdj ^ 2)] - 2 * wrap) * 2 + 1] + 1 >> 1;
                    }
                }
                if (s.MbWidth > 1)
                {
                    if (v.IsIntra[s.MbX - s.MbStride + 1] == 0)
                    {
                        cValid = 1;
                        nAdj = 2;
                        posC = s.BlockIndex[2] - 2 * wrap + 2;
                        if (v.BlkMvType[posC] != 0 && v.BlkMvType[xy] != 0)
                            nAdj = n & 2;
                        c[0] = s.CurPic.MotionVal[dir][(s.BlockIndex[nAdj] - 2 * wrap + 2) * 2];
                        c[1] = s.CurPic.MotionVal[dir][(s.BlockIndex[nAdj] - 2 * wrap + 2) * 2 + 1];
                        if (v.BlkMvType[posC] != 0 && v.BlkMvType[xy] == 0)
                        {
                            c[0] = 1 + c[0] + s.CurPic.MotionVal[dir][(s.BlockIndex[(nAdj ^ 2)] - 2 * wrap + 2) * 2] >> 1;
                            c[1] = 1 + c[1] + s.CurPic.MotionVal[dir][(s.BlockIndex[(nAdj ^ 2)] - 2 * wrap + 2) * 2 + 1] >> 1;
                        }
                        if (s.MbX == s.MbWidth - 1)
                        {
                            if (v.IsIntra[s.MbX - s.MbStride - 1] == 0)
                            {
                                cValid = 1;
                                nAdj = 3;
                                posC = s.BlockIndex[3] - 2 * wrap - 2;
                                if (v.BlkMvType[posC] != 0 && v.BlkMvType[xy] != 0)
                                    nAdj = n | 1;
                                c[0] = s.CurPic.MotionVal[dir][(s.BlockIndex[nAdj] - 2 * wrap - 2) * 2];
                                c[1] = s.CurPic.MotionVal[dir][(s.BlockIndex[nAdj] - 2 * wrap - 2) * 2 + 1];
                                if (v.BlkMvType[posC] != 0 && v.BlkMvType[xy] == 0)
                                {
                                    c[0] = 1 + c[0] + s.CurPic.MotionVal[dir][(s.BlockIndex[1] - 2 * wrap - 2) * 2] >> 1;
                                    c[1] = 1 + c[1] + s.CurPic.MotionVal[dir][(s.BlockIndex[1] - 2 * wrap - 2) * 2 + 1] >> 1;
                                }
                            }
                            else
                                cValid = 0;
                        }
                    }
                }
            }
        }
        else
        {
            posB = s.BlockIndex[1];
            bValid = true;
            b[0] = s.CurPic.MotionVal[dir][posB * 2];
            b[1] = s.CurPic.MotionVal[dir][posB * 2 + 1];
            posC = s.BlockIndex[0];
            cValid = 1;
            c[0] = s.CurPic.MotionVal[dir][posC * 2];
            c[1] = s.CurPic.MotionVal[dir][posC * 2 + 1];
        }

        totalValid = (aValid ? 1 : 0) + (bValid ? 1 : 0) + cValid;
        // check if predictor A is out of bounds
        if (s.MbX == 0 && !(n == 1 || n == 3))
            a[0] = a[1] = 0;
        // check if predictor B is out of bounds
        if ((s.FirstSliceLine != 0 && v.BlkMvType[xy] != 0) || (s.FirstSliceLine != 0 && (n & 2) == 0))
            b[0] = b[1] = c[0] = c[1] = 0;
        if (v.BlkMvType[xy] == 0)
        {
            if (s.MbWidth == 1)
            {
                px = b[0];
                py = b[1];
            }
            else
            {
                if (totalValid >= 2)
                {
                    px = MidPred(a[0], b[0], c[0]);
                    py = MidPred(a[1], b[1], c[1]);
                }
                else if (totalValid != 0)
                {
                    if (aValid)
                    {
                        px = a[0];
                        py = a[1];
                    }
                    else if (bValid)
                    {
                        px = b[0];
                        py = b[1];
                    }
                    else
                    {
                        px = c[0];
                        py = c[1];
                    }
                }
            }
        }
        else
        {
            if (aValid)
                fieldA = (a[1] & 4) != 0 ? 1 : 0;
            else
                fieldA = 0;
            if (bValid)
                fieldB = (b[1] & 4) != 0 ? 1 : 0;
            else
                fieldB = 0;
            if (cValid != 0)
                fieldC = (c[1] & 4) != 0 ? 1 : 0;
            else
                fieldC = 0;

            numOppfield = fieldA + fieldB + fieldC;
            numSamefield = totalValid - numOppfield;
            if (totalValid == 3)
            {
                if (numSamefield == 3 || numOppfield == 3)
                {
                    px = MidPred(a[0], b[0], c[0]);
                    py = MidPred(a[1], b[1], c[1]);
                }
                else if (numSamefield >= numOppfield)
                {
                    // take one MV from same field set depending on priority the check for B may not be necessary
                    px = fieldA == 0 ? a[0] : b[0];
                    py = fieldA == 0 ? a[1] : b[1];
                }
                else
                {
                    px = fieldA != 0 ? a[0] : b[0];
                    py = fieldA != 0 ? a[1] : b[1];
                }
            }
            else if (totalValid == 2)
            {
                if (numSamefield >= numOppfield)
                {
                    if (fieldA == 0 && aValid)
                    {
                        px = a[0];
                        py = a[1];
                    }
                    else if (fieldB == 0 && bValid)
                    {
                        px = b[0];
                        py = b[1];
                    }
                    else
                    {
                        px = c[0];
                        py = c[1];
                    }
                }
                else
                {
                    if (fieldA != 0 && aValid)
                    {
                        px = a[0];
                        py = a[1];
                    }
                    else
                    {
                        px = b[0];
                        py = b[1];
                    }
                }
            }
            else if (totalValid == 1)
            {
                px = aValid ? a[0] : bValid ? b[0] : c[0];
                py = aValid ? a[1] : bValid ? b[1] : c[1];
            }
        }

        // store MV using signed modulus of MV range defined in 4.11
        s.Mv[dir * 8 + n * 2] = s.CurPic.MotionVal[dir][xy * 2] = (short)((px + dmvX + rX & (rX << 1) - 1) - rX);
        s.Mv[dir * 8 + n * 2 + 1] = s.CurPic.MotionVal[dir][xy * 2 + 1] = (short)((py + dmvY + rY & (rY << 1) - 1) - rY);
        if (mvn == 1)    // duplicate motion data for 1-MV block
        {
            s.CurPic.MotionVal[dir][(xy + 1) * 2] = s.CurPic.MotionVal[dir][xy * 2];
            s.CurPic.MotionVal[dir][(xy + 1) * 2 + 1] = s.CurPic.MotionVal[dir][xy * 2 + 1];
            s.CurPic.MotionVal[dir][(xy + wrap) * 2] = s.CurPic.MotionVal[dir][xy * 2];
            s.CurPic.MotionVal[dir][(xy + wrap) * 2 + 1] = s.CurPic.MotionVal[dir][xy * 2 + 1];
            s.CurPic.MotionVal[dir][(xy + wrap + 1) * 2] = s.CurPic.MotionVal[dir][xy * 2];
            s.CurPic.MotionVal[dir][(xy + wrap + 1) * 2 + 1] = s.CurPic.MotionVal[dir][xy * 2 + 1];
        }
        else if (mvn == 2)    // duplicate motion data for 2-Field MV block
        {
            s.CurPic.MotionVal[dir][(xy + 1) * 2] = s.CurPic.MotionVal[dir][xy * 2];
            s.CurPic.MotionVal[dir][(xy + 1) * 2 + 1] = s.CurPic.MotionVal[dir][xy * 2 + 1];
            s.Mv[dir * 8 + (n + 1) * 2] = s.Mv[dir * 8 + n * 2];
            s.Mv[dir * 8 + (n + 1) * 2 + 1] = s.Mv[dir * 8 + n * 2 + 1];
        }
    }

    internal static void Vc1PredBMv(VC1Context v, Ptr<int> dmvX, Ptr<int> dmvY, int direct, int mvtype)
    {
        MpvCtx s = v.S;
        int xy = 0, wrap = 0;
        int px = 0, py = 0;
        int rX = 0, rY = 0;
        HPtr<byte> isIntra = v.MbType;

        rX = v.RangeX;
        rY = v.RangeY;
        // scale MV difference to be quad-pel
        if (s.QuarterSample == 0)
        {
            dmvX[0] *= 2;
            dmvY[0] *= 2;
            dmvX[1] *= 2;
            dmvY[1] *= 2;
        }

        wrap = s.B8Stride;
        xy = s.BlockIndex[0];

        if (s.MbIntra != 0)
        {
            s.CurPic.MotionVal[0][xy * 2] = s.CurPic.MotionVal[0][xy * 2 + 1] = s.CurPic.MotionVal[1][xy * 2] = s.CurPic.MotionVal[1][xy * 2 + 1] = 0;
            return;
        }

        s.Mv[0] = ScaleMv(s.NextPic.MotionVal[1][xy * 2], v.Bfraction, 0, s.QuarterSample);
        s.Mv[1] = ScaleMv(s.NextPic.MotionVal[1][xy * 2 + 1], v.Bfraction, 0, s.QuarterSample);
        s.Mv[8] = ScaleMv(s.NextPic.MotionVal[1][xy * 2], v.Bfraction, 1, s.QuarterSample);
        s.Mv[8 + 1] = ScaleMv(s.NextPic.MotionVal[1][xy * 2 + 1], v.Bfraction, 1, s.QuarterSample);

        // Pullback predicted motion vectors as specified in 8.4.5.4
        s.Mv[0] = Clip(s.Mv[0], -60 - (s.MbX << 6), (s.MbWidth << 6) - 4 - (s.MbX << 6));
        s.Mv[1] = Clip(s.Mv[1], -60 - (s.MbY << 6), (s.MbHeight << 6) - 4 - (s.MbY << 6));
        s.Mv[8] = Clip(s.Mv[8], -60 - (s.MbX << 6), (s.MbWidth << 6) - 4 - (s.MbX << 6));
        s.Mv[8 + 1] = Clip(s.Mv[8 + 1], -60 - (s.MbY << 6), (s.MbHeight << 6) - 4 - (s.MbY << 6));
        if (direct != 0)
        {
            s.CurPic.MotionVal[0][xy * 2] = (short)s.Mv[0];
            s.CurPic.MotionVal[0][xy * 2 + 1] = (short)s.Mv[1];
            s.CurPic.MotionVal[1][xy * 2] = (short)s.Mv[8];
            s.CurPic.MotionVal[1][xy * 2 + 1] = (short)s.Mv[8 + 1];
            return;
        }

        if (mvtype == BMV_TYPE_FORWARD || mvtype == BMV_TYPE_INTERPOLATED)
        {
            HPtr<short> c = s.CurPic.MotionVal[0] + ((xy - 2) * 2);
            HPtr<short> a = s.CurPic.MotionVal[0] + ((xy - wrap * 2) * 2);
            int off = s.MbX == s.MbWidth - 1 ? -2 : 2;
            HPtr<short> b = s.CurPic.MotionVal[0] + ((xy - wrap * 2 + off) * 2);

            if (s.MbX == 0)
                c[0] = c[1] = 0;
            if (s.FirstSliceLine == 0)    // predictor A is not out of bounds
            {
                if (s.MbWidth == 1)
                {
                    px = a[0];
                    py = a[1];
                }
                else
                {
                    px = MidPred(a[0], b[0], c[0]);
                    py = MidPred(a[1], b[1], c[1]);
                }
            }
            else if (s.MbX != 0)    // predictor C is not out of bounds
            {
                px = c[0];
                py = c[1];
            }
            else
                px = py = 0;
            // Pullback MV as specified in 8.3.5.3.4
            {
                int qx = 0, qy = 0, x = 0, y = 0;
                int sh = v.Profile < PROFILE_ADVANCED ? 5 : 6;
                int mv = 4 - (1 << sh);
                qx = s.MbX << sh;
                qy = s.MbY << sh;
                x = (s.MbWidth << sh) - 4;
                y = (s.MbHeight << sh) - 4;
                if (qx + px < mv)
                    px = mv - qx;
                if (qy + py < mv)
                    py = mv - qy;
                if (qx + px > x)
                    px = x - qx;
                if (qy + py > y)
                    py = y - qy;
            }
            // Calculate hybrid prediction as specified in 8.3.5.3.5
            // store MV using signed modulus of MV range defined in 4.11
            s.Mv[0] = (px + dmvX[0] + rX & (rX << 1) - 1) - rX;
            s.Mv[1] = (py + dmvY[0] + rY & (rY << 1) - 1) - rY;
        }
        if (mvtype == BMV_TYPE_BACKWARD || mvtype == BMV_TYPE_INTERPOLATED)
        {
            HPtr<short> c = s.CurPic.MotionVal[1] + ((xy - 2) * 2);
            HPtr<short> a = s.CurPic.MotionVal[1] + ((xy - wrap * 2) * 2);
            int off = s.MbX == s.MbWidth - 1 ? -2 : 2;
            HPtr<short> b = s.CurPic.MotionVal[1] + ((xy - wrap * 2 + off) * 2);

            if (s.MbX == 0)
                c[0] = c[1] = 0;
            if (s.FirstSliceLine == 0)    // predictor A is not out of bounds
            {
                if (s.MbWidth == 1)
                {
                    px = a[0];
                    py = a[1];
                }
                else
                {
                    px = MidPred(a[0], b[0], c[0]);
                    py = MidPred(a[1], b[1], c[1]);
                }
            }
            else if (s.MbX != 0)    // predictor C is not out of bounds
            {
                px = c[0];
                py = c[1];
            }
            else
                px = py = 0;
            // Pullback MV as specified in 8.3.5.3.4
            {
                int qx = 0, qy = 0, x = 0, y = 0;
                int sh = v.Profile < PROFILE_ADVANCED ? 5 : 6;
                int mv = 4 - (1 << sh);
                qx = s.MbX << sh;
                qy = s.MbY << sh;
                x = (s.MbWidth << sh) - 4;
                y = (s.MbHeight << sh) - 4;
                if (qx + px < mv)
                    px = mv - qx;
                if (qy + py < mv)
                    py = mv - qy;
                if (qx + px > x)
                    px = x - qx;
                if (qy + py > y)
                    py = y - qy;
            }
            // Calculate hybrid prediction as specified in 8.3.5.3.5

            // store MV using signed modulus of MV range defined in 4.11
            s.Mv[8] = (px + dmvX[1] + rX & (rX << 1) - 1) - rX;
            s.Mv[8 + 1] = (py + dmvY[1] + rY & (rY << 1) - 1) - rY;
        }
        s.CurPic.MotionVal[0][xy * 2] = (short)s.Mv[0];
        s.CurPic.MotionVal[0][xy * 2 + 1] = (short)s.Mv[1];
        s.CurPic.MotionVal[1][xy * 2] = (short)s.Mv[8];
        s.CurPic.MotionVal[1][xy * 2 + 1] = (short)s.Mv[8 + 1];
    }

    internal static void Vc1PredBMvIntfi(VC1Context v, int n, Ptr<int> dmvX, Ptr<int> dmvY, int mv1, Ptr<int> predFlag)
    {
        int dir = v.Bmvtype == BMV_TYPE_BACKWARD ? 1 : 0;
        MpvCtx s = v.S;
        int mbPos = s.MbX + s.MbY * s.MbStride;

        if (v.Bmvtype == BMV_TYPE_DIRECT)
        {
            int totalOpp = 0, k = 0, f = 0;
            if (s.NextPic.MbType[mbPos + v.MbOff] != (uint)(1 << 0))
            {
                s.Mv[0] = ScaleMv(s.NextPic.MotionVal[1][(s.BlockIndex[0] + v.BlocksOff) * 2], v.Bfraction, 0, s.QuarterSample);
                s.Mv[1] = ScaleMv(s.NextPic.MotionVal[1][(s.BlockIndex[0] + v.BlocksOff) * 2 + 1], v.Bfraction, 0, s.QuarterSample);
                s.Mv[8] = ScaleMv(s.NextPic.MotionVal[1][(s.BlockIndex[0] + v.BlocksOff) * 2], v.Bfraction, 1, s.QuarterSample);
                s.Mv[8 + 1] = ScaleMv(s.NextPic.MotionVal[1][(s.BlockIndex[0] + v.BlocksOff) * 2 + 1], v.Bfraction, 1, s.QuarterSample);

                totalOpp = v.MvFNext[0][s.BlockIndex[0] + v.BlocksOff] + v.MvFNext[0][s.BlockIndex[1] + v.BlocksOff] + v.MvFNext[0][s.BlockIndex[2] + v.BlocksOff] + v.MvFNext[0][s.BlockIndex[3] + v.BlocksOff];
                f = totalOpp > 2 ? 1 : 0;
            }
            else
            {
                s.Mv[0] = s.Mv[1] = 0;
                s.Mv[8] = s.Mv[8 + 1] = 0;
                f = 0;
            }
            v.RefFieldType[0] = v.RefFieldType[1] = v.CurFieldType ^ f;
            for (k = 0; k < 4; k++)
            {
                s.CurPic.MotionVal[0][(s.BlockIndex[k] + v.BlocksOff) * 2] = (short)s.Mv[0];
                s.CurPic.MotionVal[0][(s.BlockIndex[k] + v.BlocksOff) * 2 + 1] = (short)s.Mv[1];
                s.CurPic.MotionVal[1][(s.BlockIndex[k] + v.BlocksOff) * 2] = (short)s.Mv[8];
                s.CurPic.MotionVal[1][(s.BlockIndex[k] + v.BlocksOff) * 2 + 1] = (short)s.Mv[8 + 1];
                v.MvF[0][s.BlockIndex[k] + v.BlocksOff] = (byte)f;
                v.MvF[1][s.BlockIndex[k] + v.BlocksOff] = (byte)f;
            }
            return;
        }
        if (v.Bmvtype == BMV_TYPE_INTERPOLATED)
        {
            Vc1PredMv(v, 0, dmvX[0], dmvY[0], 1, v.RangeX, v.RangeY, v.MbType, predFlag[0], 0);
            Vc1PredMv(v, 0, dmvX[1], dmvY[1], 1, v.RangeX, v.RangeY, v.MbType, predFlag[1], 1);
            return;
        }
        if (dir != 0)    // backward
        {
            Vc1PredMv(v, n, dmvX[1], dmvY[1], mv1, v.RangeX, v.RangeY, v.MbType, predFlag[1], 1);
            if (n == 3 || mv1 != 0)
                Vc1PredMv(v, 0, dmvX[0], dmvY[0], 1, v.RangeX, v.RangeY, v.MbType, 0, 0);
        }
        else
        {
            Vc1PredMv(v, n, dmvX[0], dmvY[0], mv1, v.RangeX, v.RangeY, v.MbType, predFlag[0], 0);
            if (n == 3 || mv1 != 0)
                Vc1PredMv(v, 0, dmvX[1], dmvY[1], 1, v.RangeX, v.RangeY, v.MbType, 0, 1);
        }
    }
}
