// Port of libavcodec/rv34.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;
using static SharpFF.Codec.Real.RvTables;

namespace SharpFF.Codec.Real;

internal static partial class Rv34
{
    /// <summary>Decode coded block pattern.</summary>
    internal static int Rv34DecodeCbp(BitCtx gb, RV34VLC vlc, int table)
    {
        int pattern = 0, code = 0, cbp = 0;
        int ones = 0;
        HPtr<int> curshift = Rv34DecodeCbpShifts.H();
        int i = 0, t = 0, mask = 0;

        code = GetVlc2(gb, vlc.Cbppattern[table], 9, 2);
        pattern = code & 15;
        code >>= 4;

        ones = Rv34CountOnes[pattern];

        for (mask = 8; mask != 0; mask >>= 1, curshift++)
        {
            if ((pattern & mask) != 0)
                cbp |= GetVlc2(gb, vlc.Cbp[table * 4 + ones], 9, 2) << curshift[0];
        }

        for (i = 0; i < 4; i++)
        {
            t = code >> 6 - 2 * i & 3;
            if (t == 1)
                cbp |= Rv34DecodeCbpCbpMasks[(int)GetBits1(gb)] << i;
            if (t == 2)
                cbp |= Rv34DecodeCbpCbpMasks[2] << i;
        }
        return cbp;
    }

    /// <summary>Get one coefficient value from the bitstream and store it.</summary>
    internal static void DecodeCoeff(Ptr<short> dst, int coef, int esc, BitCtx gb, Vlc vlc, int q)
    {
        if (coef != 0)
        {
            if (coef == esc)
            {
                coef = GetVlc2(gb, vlc, 9, 2);
                if (coef > 23)
                {
                    coef -= 23;
                    coef = (int)(22u + ((uint)(1 << coef) | GetBits(gb, coef)));
                }
                coef += esc;
            }
            if (GetBits1(gb) != 0)
                coef = -coef;
            dst[0] = (short)(coef * q + 8 >> 4);
        }
    }

    /// <summary>Decode 2x2 subblock of coefficients.</summary>
    internal static void DecodeSubblock(Ptr<short> dst, int flags, int isBlock2, BitCtx gb, Vlc vlc, int q)
    {
        DecodeCoeff(dst, flags >> 6, 3, gb, vlc, q);
        if (isBlock2 != 0)
        {
            DecodeCoeff(dst + 4, flags >> 4 & 3, 2, gb, vlc, q);
            DecodeCoeff(dst + 1, flags >> 2 & 3, 2, gb, vlc, q);
        }
        else
        {
            DecodeCoeff(dst + 1, flags >> 4 & 3, 2, gb, vlc, q);
            DecodeCoeff(dst + 4, flags >> 2 & 3, 2, gb, vlc, q);
        }
        DecodeCoeff(dst + (4 + 1), flags >> 0 & 3, 2, gb, vlc, q);
    }

    /// <summary>Decode a single coefficient.</summary>
    internal static void DecodeSubblock1(Ptr<short> dst, int flags, BitCtx gb, Vlc vlc, int q)
    {
        int coeff = flags >> 6;
        DecodeCoeff(dst, coeff, 3, gb, vlc, q);
    }

    internal static void DecodeSubblock3(Ptr<short> dst, int flags, BitCtx gb, Vlc vlc, int qDc, int qAc1, int qAc2)
    {
        DecodeCoeff(dst, flags >> 6, 3, gb, vlc, qDc);
        DecodeCoeff(dst + 1, flags >> 4 & 3, 2, gb, vlc, qAc1);
        DecodeCoeff(dst + 4, flags >> 2 & 3, 2, gb, vlc, qAc1);
        DecodeCoeff(dst + (4 + 1), flags >> 0 & 3, 2, gb, vlc, qAc2);
    }

    internal static int Rv34DecodeBlock(Ptr<short> dst, BitCtx gb, RV34VLC rvlc, int fc, int sc, int qDc, int qAc1, int qAc2)
    {
        int flags = GetVlc2(gb, rvlc.FirstPattern[fc], 9, 2);

        int pattern = flags & 7;

        flags >>= 3;

        if ((flags & 63) != 0)
            DecodeSubblock3(dst, flags, gb, rvlc.Coefficient, qDc, qAc1, qAc2);
        else
        {
            DecodeSubblock1(dst, flags, gb, rvlc.Coefficient, qDc);
            if (pattern == 0)
                return 0;
        }

        if ((pattern & 4) != 0)
        {
            flags = GetVlc2(gb, rvlc.SecondPattern[sc], 9, 2);
            DecodeSubblock(dst + 2, flags, 0, gb, rvlc.Coefficient, qAc2);
        }
        if ((pattern & 2) != 0)    // Looks like coefficients 1 and 2 are swapped for this block
        {
            flags = GetVlc2(gb, rvlc.SecondPattern[sc], 9, 2);
            DecodeSubblock(dst + 8, flags, 1, gb, rvlc.Coefficient, qAc2);
        }
        if ((pattern & 1) != 0)
        {
            flags = GetVlc2(gb, rvlc.ThirdPattern[sc], 9, 2);
            DecodeSubblock(dst + (8 + 2), flags, 0, gb, rvlc.Coefficient, qAc2);
        }
        return 1;
    }

    /// <summary>Decode starting slice position. @todo Maybe replace with ff_h263_decode_mba() ?</summary>
    internal static int Rv34GetStartOffset(BitCtx gb, int mbSize)
    {
        int i = 0;
        for (i = 0; i < 5; i++)
        {
            if (Rv34MbMaxSizes[i] >= mbSize - 1)
                break;
        }
        return (int)GetBits(gb, Rv34MbBitsSizes[i]);
    }

    /// <summary>Select VLC set for decoding from current quantizer, modifier and frame type.</summary>
    internal static RV34VLC ChooseVlcSet(int quant, int mod, int type)
    {
        if (mod == 2 && quant < 19)
            quant += 10;
        else if (mod != 0 && quant < 26)
            quant += 5;
        return type != 0 ? InterVlcs[Rv34QuantToVlcSet[32 + quant]] : IntraVlcs[Rv34QuantToVlcSet[quant]];
    }

    /// <summary>Decode intra macroblock header and return CBP in case of success, -1 otherwise.</summary>
    internal static int Rv34DecodeIntraMbHeader(RV34DecContext r, HPtr<sbyte> intraTypes)
    {
        MpvCtx s = r.S;
        BitCtx gb = r.Gb;
        int mbPos = s.MbX + s.MbY * s.MbStride;
        int t = 0;

        r.Is16 = (int)GetBits1(gb);
        if (r.Is16 != 0)
        {
            s.CurPic.MbType[mbPos] = (uint)(1 << 1);
            r.BlockType = RV34_MB_TYPE_INTRA16x16;
            t = (int)GetBits(gb, 2);
            FillRectangle(intraTypes, 4, 4, r.IntraTypesStride, (uint)t, 1);
            r.LumaVlc = 2;
        }
        else
        {
            if (r.Rv30 == 0)
            {
                if (GetBits1(gb) == 0)
                {
                }
            }
            s.CurPic.MbType[mbPos] = (uint)(1 << 0);
            r.BlockType = RV34_MB_TYPE_INTRA;
            if (RvdDecodeIntraTypes(r, gb, intraTypes) < 0)
                return -1;
            r.LumaVlc = 1;
        }

        r.ChromaVlc = 0;
        r.CurVlcs = ChooseVlcSet(r.Si.Quant, r.Si.VlcSet, 0);

        return Rv34DecodeCbp(gb, r.CurVlcs, r.Is16);
    }

    /// <summary>Decode inter macroblock header and return CBP in case of success, -1 otherwise.</summary>
    internal static int Rv34DecodeInterMbHeader(RV34DecContext r, HPtr<sbyte> intraTypes)
    {
        MpvCtx s = r.S;
        BitCtx gb = r.Gb;
        int mbPos = s.MbX + s.MbY * s.MbStride;
        int t = 0;

        r.BlockType = RvdDecodeMbInfo(r);
        if (r.BlockType == -1)
            return -1;
        s.CurPic.MbType[mbPos] = (uint)Rv34MbTypeToLavc[r.BlockType];
        r.MbType[mbPos] = r.BlockType;
        if (r.BlockType == RV34_MB_SKIP)
        {
            if (s.PictType == AV_PICTURE_TYPE_P)
                r.MbType[mbPos] = RV34_MB_P_16x16;
            if (s.PictType == AV_PICTURE_TYPE_B)
                r.MbType[mbPos] = RV34_MB_B_DIRECT;
        }
        r.Is16 = (s.CurPic.MbType[mbPos] & (uint)(1 << 1)) != 0 ? 1 : 0;
        if (Rv34DecodeMv(r, r.BlockType) < 0)
            return -1;
        if (r.BlockType == RV34_MB_SKIP)
        {
            FillRectangle(intraTypes, 4, 4, r.IntraTypesStride, 0u, 1);
            return 0;
        }
        r.ChromaVlc = 1;
        r.LumaVlc = 0;

        if ((s.CurPic.MbType[mbPos] & 7u) != 0)
        {
            if (r.Is16 != 0)
            {
                t = (int)GetBits(gb, 2);
                FillRectangle(intraTypes, 4, 4, r.IntraTypesStride, (uint)t, 1);
                r.LumaVlc = 2;
            }
            else
            {
                if (RvdDecodeIntraTypes(r, gb, intraTypes) < 0)
                    return -1;
                r.LumaVlc = 1;
            }
            r.ChromaVlc = 0;
            r.CurVlcs = ChooseVlcSet(r.Si.Quant, r.Si.VlcSet, 0);
        }
        else
        {
            FillRectangle(intraTypes, 4, 4, r.IntraTypesStride, 0u, 1);
            r.CurVlcs = ChooseVlcSet(r.Si.Quant, r.Si.VlcSet, 1);
            if (r.MbType[mbPos] == RV34_MB_P_MIX16x16)
            {
                r.Is16 = 1;
                r.ChromaVlc = 1;
                r.LumaVlc = 2;
                r.CurVlcs = ChooseVlcSet(r.Si.Quant, r.Si.VlcSet, 0);
            }
        }

        return Rv34DecodeCbp(gb, r.CurVlcs, r.Is16);
    }

    /// <summary>
    /// motion vector prediction Motion prediction performed for the block by using median prediction of motion vectors from the left,
    /// top and right top blocks but in corner cases some other vectors may be used instead.
    /// </summary>
    internal static void Rv34PredMv(RV34DecContext r, int blockType, int subblockNo, int dmvNo)
    {
        MpvCtx s = r.S;
        int mvPos = s.MbX * 2 + s.MbY * 2 * s.B8Stride;
        InlineArray2<int> aBuf = default;
        Span<int> a = aBuf;
        InlineArray2<int> bBuf = default;
        Span<int> b = bBuf;
        InlineArray2<int> cBuf = default;
        Span<int> c = cBuf;
        int i = 0, j = 0;
        int mx = 0, my = 0;
        HPtr<int> avail = r.AvailCache.H(AvailIndexes[subblockNo]);
        int cOff = PartSizesW[blockType];
        HPtr<short> motionVal = s.CurPic.MotionVal[0];

        mvPos += (subblockNo & 1) + (subblockNo >> 1) * s.B8Stride;
        if (subblockNo == 3)
            cOff = -1;

        if (avail[-1] != 0)
        {
            a[0] = motionVal[(mvPos - 1) * 2];
            a[1] = motionVal[(mvPos - 1) * 2 + 1];
        }
        if (avail[-4] != 0)
        {
            b[0] = motionVal[(mvPos - s.B8Stride) * 2];
            b[1] = motionVal[(mvPos - s.B8Stride) * 2 + 1];
        }
        else
        {
            b[0] = a[0];
            b[1] = a[1];
        }
        if (avail[cOff - 4] == 0)
        {
            if (avail[-4] != 0 && (avail[-1] != 0 || r.Rv30 != 0))
            {
                c[0] = motionVal[(mvPos - s.B8Stride - 1) * 2];
                c[1] = motionVal[(mvPos - s.B8Stride - 1) * 2 + 1];
            }
            else
            {
                c[0] = a[0];
                c[1] = a[1];
            }
        }
        else
        {
            c[0] = motionVal[(mvPos - s.B8Stride + cOff) * 2];
            c[1] = motionVal[(mvPos - s.B8Stride + cOff) * 2 + 1];
        }
        mx = MidPred(a[0], b[0], c[0]);
        my = MidPred(a[1], b[1], c[1]);
        mx += r.Dmv[dmvNo * 2];
        my += r.Dmv[dmvNo * 2 + 1];
        for (j = 0; j < PartSizesH[blockType]; j++)
        {
            for (i = 0; i < PartSizesW[blockType]; i++)
            {
                motionVal[(mvPos + i + j * s.B8Stride) * 2] = (short)mx;
                motionVal[(mvPos + i + j * s.B8Stride) * 2 + 1] = (short)my;
            }
        }
    }

    /// <summary>Calculate motion vector component that should be added for direct blocks.</summary>
    internal static int CalcAddMv(RV34DecContext r, int dir, int val)
    {
        int mul = dir != 0 ? -r.MvWeight2 : r.MvWeight1;

        return (int)((uint)val * (uint)mul + 8192u) >> 14;
    }

    /// <summary>Predict motion vector for B-frame macroblock.</summary>
    internal static void Rv34PredBVector(Ptr<int> a, Ptr<int> b, Ptr<int> c, int aAvail, int bAvail, int cAvail, Ptr<int> mx, Ptr<int> my)
    {
        if (aAvail + bAvail + cAvail != 3)
        {
            mx[0] = a[0] + b[0] + c[0];
            my[0] = a[1] + b[1] + c[1];
            if (aAvail + bAvail + cAvail == 2)
            {
                mx[0] /= 2;
                my[0] /= 2;
            }
        }
        else
        {
            mx[0] = MidPred(a[0], b[0], c[0]);
            my[0] = MidPred(a[1], b[1], c[1]);
        }
    }

    /// <summary>motion vector prediction for B-frames</summary>
    internal static void Rv34PredMvB(RV34DecContext r, int blockType, int dir)
    {
        MpvCtx s = r.S;
        int mbPos = s.MbX + s.MbY * s.MbStride;
        int mvPos = s.MbX * 2 + s.MbY * 2 * s.B8Stride;
        InlineArray2<int> aBuf = default;
        Span<int> a = aBuf;
        InlineArray2<int> bBuf = default;
        Span<int> b = bBuf;
        InlineArray2<int> cBuf = default;
        Span<int> c = cBuf;
        int hasA = 0, hasB = 0, hasC = 0;
        int mx = 0, my = 0;
        int i = 0, j = 0;
        MpvWorkPic curPic = s.CurPic;
        int mask = dir != 0 ? 1 << 13 : 1 << 12;
        int type = (int)curPic.MbType[mbPos];

        if ((r.AvailCache[5] & type & mask) != 0)
        {
            a[0] = curPic.MotionVal[dir][(mvPos - 1) * 2];
            a[1] = curPic.MotionVal[dir][(mvPos - 1) * 2 + 1];
            hasA = 1;
        }
        if ((r.AvailCache[2] & type & mask) != 0)
        {
            b[0] = curPic.MotionVal[dir][(mvPos - s.B8Stride) * 2];
            b[1] = curPic.MotionVal[dir][(mvPos - s.B8Stride) * 2 + 1];
            hasB = 1;
        }
        if (r.AvailCache[2] != 0 && (r.AvailCache[4] & type & mask) != 0)
        {
            c[0] = curPic.MotionVal[dir][(mvPos - s.B8Stride + 2) * 2];
            c[1] = curPic.MotionVal[dir][(mvPos - s.B8Stride + 2) * 2 + 1];
            hasC = 1;
        }
        else if (s.MbX + 1 == s.MbWidth && (r.AvailCache[1] & type & mask) != 0)
        {
            c[0] = curPic.MotionVal[dir][(mvPos - s.B8Stride - 1) * 2];
            c[1] = curPic.MotionVal[dir][(mvPos - s.B8Stride - 1) * 2 + 1];
            hasC = 1;
        }

        Rv34PredBVector(a.P(), b.P(), c.P(), hasA, hasB, hasC, new Ptr<int>(ref mx), new Ptr<int>(ref my));

        mx += r.Dmv[dir * 2];
        my += r.Dmv[dir * 2 + 1];

        for (j = 0; j < 2; j++)
        {
            for (i = 0; i < 2; i++)
            {
                curPic.MotionVal[dir][(mvPos + i + j * s.B8Stride) * 2] = (short)mx;
                curPic.MotionVal[dir][(mvPos + i + j * s.B8Stride) * 2 + 1] = (short)my;
            }
        }
        if (blockType == RV34_MB_B_BACKWARD || blockType == RV34_MB_B_FORWARD)
            ZERO8x2(curPic.MotionVal[(dir == 0 ? 1 : 0)] + mvPos * 2, s.B8Stride);
    }

    /// <summary>motion vector prediction - RV3 version</summary>
    internal static void Rv34PredMvRv3(RV34DecContext r, int blockType, int dir)
    {
        MpvCtx s = r.S;
        int mvPos = s.MbX * 2 + s.MbY * 2 * s.B8Stride;
        InlineArray2<int> aBuf = default;
        Span<int> a = aBuf;
        InlineArray2<int> bBuf = default;
        Span<int> b = bBuf;
        InlineArray2<int> cBuf = default;
        Span<int> c = cBuf;
        int i = 0, j = 0, k = 0;
        int mx = 0, my = 0;
        HPtr<int> avail = r.AvailCache.H(AvailIndexes[0]);

        if (avail[-1] != 0)
        {
            a[0] = s.CurPic.MotionVal[0][(mvPos - 1) * 2];
            a[1] = s.CurPic.MotionVal[0][(mvPos - 1) * 2 + 1];
        }
        if (avail[-4] != 0)
        {
            b[0] = s.CurPic.MotionVal[0][(mvPos - s.B8Stride) * 2];
            b[1] = s.CurPic.MotionVal[0][(mvPos - s.B8Stride) * 2 + 1];
        }
        else
        {
            b[0] = a[0];
            b[1] = a[1];
        }
        if (avail[-2] == 0)
        {
            if (avail[-4] != 0 && avail[-1] != 0)
            {
                c[0] = s.CurPic.MotionVal[0][(mvPos - s.B8Stride - 1) * 2];
                c[1] = s.CurPic.MotionVal[0][(mvPos - s.B8Stride - 1) * 2 + 1];
            }
            else
            {
                c[0] = a[0];
                c[1] = a[1];
            }
        }
        else
        {
            c[0] = s.CurPic.MotionVal[0][(mvPos - s.B8Stride + 2) * 2];
            c[1] = s.CurPic.MotionVal[0][(mvPos - s.B8Stride + 2) * 2 + 1];
        }
        mx = MidPred(a[0], b[0], c[0]);
        my = MidPred(a[1], b[1], c[1]);
        mx += r.Dmv[0];
        my += r.Dmv[1];
        for (j = 0; j < 2; j++)
        {
            for (i = 0; i < 2; i++)
            {
                for (k = 0; k < 2; k++)
                {
                    s.CurPic.MotionVal[k][(mvPos + i + j * s.B8Stride) * 2] = (short)mx;
                    s.CurPic.MotionVal[k][(mvPos + i + j * s.B8Stride) * 2 + 1] = (short)my;
                }
            }
        }
    }

    /// <summary>
    /// generic motion compensation function @param r decoder context @param block_type type of the current block @param xoff
    /// horizontal offset from the start of the current block @param yoff vertical offset from the start of the current block @param
    /// mv_off offset to the motion vector information @param width width of the current partition in 8x8 blocks @param height height
    /// of the current partition in 8x8 blocks @param dir motion compensation direction (i.e. from the last or the next reference
    /// frame) @param thirdpel motion vectors are specified in 1/3 of pixel @param qpel_mc a set of functions used to perform luma
    /// motion compensation @param chroma_mc a set of functions used to perform chroma motion compensation
    /// </summary>
    internal static void Rv34Mc(RV34DecContext r, int blockType, int xoff, int yoff, int mvOff, int width, int height, int dir, int thirdpel, int weighted, int avg)
    {
        MpvCtx s = r.S;
        HPtr<byte> y = default, u = default, v = default;
        HPtr<byte> srcY = default, srcU = default, srcV = default;
        int dxy = 0, mx = 0, my = 0, umx = 0, umy = 0, lx = 0, ly = 0, uvmx = 0, uvmy = 0, srcX = 0, srcY2 = 0, uvsrcX = 0, uvsrcY = 0;
        int mvPos = s.MbX * 2 + s.MbY * 2 * s.B8Stride + mvOff;
        bool is16x16 = true;
        bool emu = false;
        HPtr<short> motionVal = s.CurPic.MotionVal[dir] + mvPos * 2;

        if (thirdpel != 0)
        {
            int chromaMx = 0, chromaMy = 0;
            mx = (motionVal[0] + (3 << 24)) / 3 - (1 << 24);
            my = (motionVal[1] + (3 << 24)) / 3 - (1 << 24);
            lx = (motionVal[0] + (3 << 24)) % 3;
            ly = (motionVal[1] + (3 << 24)) % 3;
            chromaMx = motionVal[0] / 2;
            chromaMy = motionVal[1] / 2;
            umx = (chromaMx + (3 << 24)) / 3 - (1 << 24);
            umy = (chromaMy + (3 << 24)) / 3 - (1 << 24);
            uvmx = ChromaCoeffs[(chromaMx + (3 << 24)) % 3];
            uvmy = ChromaCoeffs[(chromaMy + (3 << 24)) % 3];
        }
        else
        {
            int cx = 0, cy = 0;
            mx = motionVal[0] >> 2;
            my = motionVal[1] >> 2;
            lx = motionVal[0] & 3;
            ly = motionVal[1] & 3;
            cx = motionVal[0] / 2;
            cy = motionVal[1] / 2;
            umx = cx >> 2;
            umy = cy >> 2;
            uvmx = (cx & 3) << 1;
            uvmy = (cy & 3) << 1;
            // due to some flaw RV40 uses the same MC compensation routine for H2V2 and H3V3
            if (uvmx == 6 && uvmy == 6)
                uvmx = uvmy = 4;
        }

        // wait for the referenced mb row to be finished
        dxy = ly * 4 + lx;
        srcY = (dir != 0 ? s.NextPic.Data[0] : s.LastPic.Data[0]);
        srcU = (dir != 0 ? s.NextPic.Data[1] : s.LastPic.Data[1]);
        srcV = (dir != 0 ? s.NextPic.Data[2] : s.LastPic.Data[2]);
        srcX = s.MbX * 16 + xoff + mx;
        srcY2 = s.MbY * 16 + yoff + my;
        uvsrcX = s.MbX * 8 + (xoff >> 1) + umx;
        uvsrcY = s.MbY * 8 + (yoff >> 1) + umy;
        srcY += srcY2 * s.Linesize + srcX;
        srcU += uvsrcY * s.Uvlinesize + uvsrcX;
        srcV += uvsrcY * s.Uvlinesize + uvsrcX;
        if (s.HEdgePos - (width << 3) < 6 || s.VEdgePos - (height << 3) < 6 || (uint)(srcX - (lx != 0 ? 1 : 0) * 2) > (uint)(s.HEdgePos - (lx != 0 ? 1 : 0) * 2 - (width << 3) - 4) || (uint)(srcY2 - (ly != 0 ? 1 : 0) * 2) > (uint)(s.VEdgePos - (ly != 0 ? 1 : 0) * 2 - (height << 3) - 4))
        {
            srcY -= 2 + 2 * s.Linesize;
            Lib.EmulatedEdgeMc(s.Sc.EdgeEmuBuffer, srcY, s.Linesize, s.Linesize, (width << 3) + 6, (height << 3) + 5, srcX - 2, srcY2 - 2, s.HEdgePos, s.VEdgePos);
            srcY = s.Sc.EdgeEmuBuffer + (2 + 2 * s.Linesize);
            emu = true;
        }
        if (weighted == 0)
        {
            y = s.Dest[0] + (xoff + yoff * s.Linesize);
            u = s.Dest[1] + ((xoff >> 1) + (yoff >> 1) * s.Uvlinesize);
            v = s.Dest[2] + ((xoff >> 1) + (yoff >> 1) * s.Uvlinesize);
        }
        else
        {
            y = r.TmpBBlockY[dir] + (xoff + yoff * s.Linesize);
            u = r.TmpBBlockUv[dir * 2] + ((xoff >> 1) + (yoff >> 1) * s.Uvlinesize);
            v = r.TmpBBlockUv[dir * 2 + 1] + ((xoff >> 1) + (yoff >> 1) * s.Uvlinesize);
        }

        if (blockType == RV34_MB_P_16x8)
        {
            RvLumaMc(r, avg, 1, dxy, y, srcY, s.Linesize);
            y += 8;
            srcY += 8;
        }
        else if (blockType == RV34_MB_P_8x16)
        {
            RvLumaMc(r, avg, 1, dxy, y, srcY, s.Linesize);
            y += 8 * s.Linesize;
            srcY += 8 * s.Linesize;
        }
        is16x16 = blockType != RV34_MB_P_8x8 && blockType != RV34_MB_P_16x8 && blockType != RV34_MB_P_8x16;
        RvLumaMc(r, avg, !is16x16 ? 1 : 0, dxy, y, srcY, s.Linesize);
        if (emu)
        {
            HPtr<byte> uvbuf = s.Sc.EdgeEmuBuffer;

            Lib.EmulatedEdgeMc(uvbuf, srcU, s.Uvlinesize, s.Uvlinesize, (width << 2) + 1, (height << 2) + 1, uvsrcX, uvsrcY, s.HEdgePos >> 1, s.VEdgePos >> 1);
            srcU = uvbuf;
            uvbuf += 9 * s.Uvlinesize;

            Lib.EmulatedEdgeMc(uvbuf, srcV, s.Uvlinesize, s.Uvlinesize, (width << 2) + 1, (height << 2) + 1, uvsrcX, uvsrcY, s.HEdgePos >> 1, s.VEdgePos >> 1);
            srcV = uvbuf;
        }
        RvChromaMc(r, avg, 2 - width, u, srcU, s.Uvlinesize, height * 4, uvmx, uvmy);
        RvChromaMc(r, avg, 2 - width, v, srcV, s.Uvlinesize, height * 4, uvmx, uvmy);
    }

    internal static void Rv34Mc1mv(RV34DecContext r, int blockType, int xoff, int yoff, int mvOff, int width, int height, int dir)
    {
        Rv34Mc(r, blockType, xoff, yoff, mvOff, width, height, dir, r.Rv30, 0, 0);
    }

    internal static void Rv4Weight(RV34DecContext r)
    {
        r.Rdsp.Rv40WeightPixelsTab(r.ScaledWeight, 0, r.S.Dest[0], r.TmpBBlockY[0], r.TmpBBlockY[1], r.Weight1, r.Weight2, r.S.Linesize);
        r.Rdsp.Rv40WeightPixelsTab(r.ScaledWeight, 1, r.S.Dest[1], r.TmpBBlockUv[0], r.TmpBBlockUv[2], r.Weight1, r.Weight2, r.S.Uvlinesize);
        r.Rdsp.Rv40WeightPixelsTab(r.ScaledWeight, 1, r.S.Dest[2], r.TmpBBlockUv[1], r.TmpBBlockUv[3], r.Weight1, r.Weight2, r.S.Uvlinesize);
    }

    internal static void Rv34Mc2mv(RV34DecContext r, int blockType)
    {
        int weighted = r.Rv30 == 0 && blockType != RV34_MB_B_BIDIR && r.Weight1 != 8192 ? 1 : 0;

        Rv34Mc(r, blockType, 0, 0, 0, 2, 2, 0, r.Rv30, weighted, 0);
        if (weighted == 0)
            Rv34Mc(r, blockType, 0, 0, 0, 2, 2, 1, r.Rv30, 0, 1);
        else
        {
            Rv34Mc(r, blockType, 0, 0, 0, 2, 2, 1, r.Rv30, 1, 0);
            Rv4Weight(r);
        }
    }

    internal static void Rv34Mc2mvSkip(RV34DecContext r)
    {
        int i = 0, j = 0;
        int weighted = r.Rv30 == 0 && r.Weight1 != 8192 ? 1 : 0;

        for (j = 0; j < 2; j++)
        {
            for (i = 0; i < 2; i++)
            {
                Rv34Mc(r, RV34_MB_P_8x8, i * 8, j * 8, i + j * r.S.B8Stride, 1, 1, 0, r.Rv30, weighted, 0);
                Rv34Mc(r, RV34_MB_P_8x8, i * 8, j * 8, i + j * r.S.B8Stride, 1, 1, 1, r.Rv30, weighted, weighted == 0 ? 1 : 0);
            }
        }
        if (weighted != 0)
            Rv4Weight(r);
    }

    /// <summary>Decode motion vector differences and perform motion vector reconstruction and motion compensation.</summary>
    internal static int Rv34DecodeMv(RV34DecContext r, int blockType)
    {
        MpvCtx s = r.S;
        BitCtx gb = r.Gb;
        int i = 0, j = 0, k = 0, l = 0;
        int mvPos = s.MbX * 2 + s.MbY * 2 * s.B8Stride;
        int nextBt = 0;

        r.Dmv.H().Clear(8);
        for (i = 0; i < NumMvs[blockType]; i++)
        {
            r.Dmv[i * 2] = GetInterleavedSeGolomb(gb);
            r.Dmv[i * 2 + 1] = GetInterleavedSeGolomb(gb);
            if ((uint)r.Dmv[i * 2] == 2147483648u || (uint)r.Dmv[i * 2 + 1] == 2147483648u)
            {
                r.Dmv[i * 2] = r.Dmv[i * 2 + 1] = 0;
                return ErrInvalidData;
            }
        }
        switch (blockType)
        {
            case RV34_MB_TYPE_INTRA:
            case RV34_MB_TYPE_INTRA16x16:
                ZERO8x2(s.CurPic.MotionVal[0] + ((s.MbX * 2 + s.MbY * 2 * s.B8Stride) * 2), s.B8Stride);
                return 0;
            case RV34_MB_SKIP:
                if (s.PictType == AV_PICTURE_TYPE_P)
                {
                    ZERO8x2(s.CurPic.MotionVal[0] + ((s.MbX * 2 + s.MbY * 2 * s.B8Stride) * 2), s.B8Stride);
                    Rv34Mc1mv(r, blockType, 0, 0, 0, 2, 2, 0);
                    break;
                }
                goto case RV34_MB_B_DIRECT;
            // surprisingly, it uses motion scheme from next reference frame
            // wait for the current mb row to be finished
            case RV34_MB_B_DIRECT:
                nextBt = (int)s.NextPic.MbType[s.MbX + s.MbY * s.MbStride];
                if ((nextBt & 7) != 0 || (nextBt & 1 << 17) != 0)
                {
                    ZERO8x2(s.CurPic.MotionVal[0] + ((s.MbX * 2 + s.MbY * 2 * s.B8Stride) * 2), s.B8Stride);
                    ZERO8x2(s.CurPic.MotionVal[1] + ((s.MbX * 2 + s.MbY * 2 * s.B8Stride) * 2), s.B8Stride);
                }
                else
                {
                    for (j = 0; j < 2; j++)
                    {
                        for (i = 0; i < 2; i++)
                        {
                            for (k = 0; k < 2; k++)
                            {
                                for (l = 0; l < 2; l++)
                                    s.CurPic.MotionVal[l][(mvPos + i + j * s.B8Stride) * 2 + k] = (short)CalcAddMv(r, l, s.NextPic.MotionVal[0][(mvPos + i + j * s.B8Stride) * 2 + k]);
                            }
                        }
                    }
                }
                if (!((nextBt & 1 << 4) != 0 || (nextBt & 1 << 5) != 0 || (nextBt & 1 << 6) != 0))    // we can use whole macroblock MC
                    Rv34Mc2mv(r, blockType);
                else
                    Rv34Mc2mvSkip(r);
                ZERO8x2(s.CurPic.MotionVal[0] + ((s.MbX * 2 + s.MbY * 2 * s.B8Stride) * 2), s.B8Stride);
                break;
            case RV34_MB_P_16x16:
            case RV34_MB_P_MIX16x16:
                Rv34PredMv(r, blockType, 0, 0);
                Rv34Mc1mv(r, blockType, 0, 0, 0, 2, 2, 0);
                break;
            case RV34_MB_B_FORWARD:
            case RV34_MB_B_BACKWARD:
                r.Dmv[2] = r.Dmv[0];
                r.Dmv[2 + 1] = r.Dmv[1];
                if (r.Rv30 != 0)
                    Rv34PredMvRv3(r, blockType, blockType == RV34_MB_B_BACKWARD ? 1 : 0);
                else
                    Rv34PredMvB(r, blockType, blockType == RV34_MB_B_BACKWARD ? 1 : 0);
                Rv34Mc1mv(r, blockType, 0, 0, 0, 2, 2, blockType == RV34_MB_B_BACKWARD ? 1 : 0);
                break;
            case RV34_MB_P_16x8:
            case RV34_MB_P_8x16:
                Rv34PredMv(r, blockType, 0, 0);
                Rv34PredMv(r, blockType, 1 + (blockType == RV34_MB_P_16x8 ? 1 : 0), 1);
                if (blockType == RV34_MB_P_16x8)
                {
                    Rv34Mc1mv(r, blockType, 0, 0, 0, 2, 1, 0);
                    Rv34Mc1mv(r, blockType, 0, 8, s.B8Stride, 2, 1, 0);
                }
                if (blockType == RV34_MB_P_8x16)
                {
                    Rv34Mc1mv(r, blockType, 0, 0, 0, 1, 2, 0);
                    Rv34Mc1mv(r, blockType, 8, 0, 1, 1, 2, 0);
                }
                break;
            case RV34_MB_B_BIDIR:
                Rv34PredMvB(r, blockType, 0);
                Rv34PredMvB(r, blockType, 1);
                Rv34Mc2mv(r, blockType);
                break;
            case RV34_MB_P_8x8:
                for (i = 0; i < 4; i++)
                {
                    Rv34PredMv(r, blockType, i, i);
                    Rv34Mc1mv(r, blockType, (i & 1) << 3, (i & 2) << 2, (i & 1) + (i >> 1) * s.B8Stride, 1, 1, 0);
                }
                break;
        }

        return 0;
    }

    /// <summary>Perform 4x4 intra prediction.</summary>
    internal static void Rv34Pred4x4Block(RV34DecContext r, HPtr<byte> dst, int stride, int itype, int up, int left, int down, int right)
    {
        HPtr<byte> prev = dst + (-stride + 4);

        if (up == 0 && left == 0)
            itype = 11;
        else if (up == 0)
        {
            if (itype == 0)
                itype = 1;
            if (itype == 2)
                itype = 9;
        }
        else if (left == 0)
        {
            if (itype == 1)
                itype = 0;
            if (itype == 2)
                itype = 10;
            if (itype == 3)
                itype = 12;
        }
        if (down == 0)
        {
            if (itype == 3)
                itype = 12;
            if (itype == 8)
                itype = 13;
            if (itype == 7)
                itype = 14;
        }
        if (right == 0 && up != 0)
        {
            prev = r.Topright.H();
            for (int i = 0; i < 4; i++)
                prev[i] = dst[-stride + 3];
        }
        RvPred.Pred4x4(itype, dst, prev, stride);
    }

    internal static int AdjustPred16(int itype, int up, int left)
    {
        if (up == 0 && left == 0)
            itype = 6;
        else if (up == 0)
        {
            if (itype == 3)
                itype = 1;
            if (itype == 2)
                itype = 1;
            if (itype == 0)
                itype = 4;
        }
        else if (left == 0)
        {
            if (itype == 3)
                itype = 2;
            if (itype == 1)
                itype = 2;
            if (itype == 0)
                itype = 5;
        }
        return itype;
    }

    internal static void Rv34ProcessBlock(RV34DecContext r, HPtr<byte> pdst, int stride, int fc, int sc, int qDc, int qAc)
    {
        HPtr<short> ptr = r.Block.H();
        int hasAc = Rv34DecodeBlock(ptr, r.Gb, r.CurVlcs, fc, sc, qDc, qAc, qAc);
        if (hasAc != 0)
            r.Rdsp.Rv34IdctAdd(pdst, stride, ptr);
        else
        {
            r.Rdsp.Rv34IdctDcAdd(pdst, stride, ptr[0]);
            ptr[0] = 0;
        }
    }

    internal static void Rv34OutputI16x16(RV34DecContext r, HPtr<sbyte> intraTypes, int cbp)
    {
        InlineArray16<short> laBlock16Buf = default;
        Span<short> laBlock16 = laBlock16Buf;
        Ptr<short> block16 = laBlock16.P();
        MpvCtx s = r.S;
        BitCtx gb = r.Gb;
        int qDc = Rv34QscaleTab[r.LumaDcQuantI[s.Qscale]], qAc = Rv34QscaleTab[s.Qscale];
        HPtr<byte> dst = s.Dest[0];
        HPtr<short> ptr = r.Block.H();
        int i = 0, j = 0, itype = 0, hasAc = 0;

        block16.Clear(16);

        hasAc = Rv34DecodeBlock(block16, gb, r.CurVlcs, 3, 0, qDc, qDc, qAc);
        if (hasAc != 0)
            r.Rdsp.Rv34InvTransform(block16);
        else
            r.Rdsp.Rv34InvTransformDc(block16);

        itype = Ittrans16[intraTypes[0]];
        itype = AdjustPred16(itype, r.AvailCache[2], r.AvailCache[5]);
        RvPred.Pred16x16(itype, dst, s.Linesize);

        for (j = 0; j < 4; j++)
        {
            for (i = 0; i < 4; i++, cbp >>= 1)
            {
                int dc = block16[i + j * 4];

                if ((cbp & 1) != 0)
                    hasAc = Rv34DecodeBlock(ptr, gb, r.CurVlcs, r.LumaVlc, 0, qAc, qAc, qAc);
                else
                    hasAc = 0;

                if (hasAc != 0)
                {
                    ptr[0] = (short)dc;
                    r.Rdsp.Rv34IdctAdd(dst + 4 * i, s.Linesize, ptr);
                }
                else
                    r.Rdsp.Rv34IdctDcAdd(dst + 4 * i, s.Linesize, dc);
            }

            dst += 4 * s.Linesize;
        }

        itype = Ittrans16[intraTypes[0]];
        if (itype == 3)
            itype = 0;
        itype = AdjustPred16(itype, r.AvailCache[2], r.AvailCache[5]);

        qDc = Rv34QscaleTab[Rv34ChromaQuant[32 + s.Qscale]];
        qAc = Rv34QscaleTab[Rv34ChromaQuant[s.Qscale]];

        for (j = 1; j < 3; j++)
        {
            dst = s.Dest[j];
            RvPred.Pred8x8(itype, dst, s.Uvlinesize);
            for (i = 0; i < 4; i++, cbp >>= 1)
            {
                HPtr<byte> pdst = default;
                if ((cbp & 1) == 0)
                    continue;
                pdst = dst + ((i & 1) * 4 + (i & 2) * 2 * s.Uvlinesize);

                Rv34ProcessBlock(r, pdst, s.Uvlinesize, r.ChromaVlc, 1, qDc, qAc);
            }
        }
    }

    internal static void Rv34OutputIntra(RV34DecContext r, HPtr<sbyte> intraTypes, int cbp)
    {
        MpvCtx s = r.S;
        HPtr<byte> dst = s.Dest[0];
        Stack48<int> availBuf = default;
        Span<int> avail = availBuf;
        int i = 0, j = 0, k = 0;
        int idx = 0, qAc = 0, qDc = 0;

        // Set neighbour information.
        if (r.AvailCache[1] != 0)
            avail[0] = 1;
        if (r.AvailCache[2] != 0)
            avail[1] = avail[2] = 1;
        if (r.AvailCache[3] != 0)
            avail[3] = avail[4] = 1;
        if (r.AvailCache[4] != 0)
            avail[5] = 1;
        if (r.AvailCache[5] != 0)
            avail[8] = avail[16] = 1;
        if (r.AvailCache[9] != 0)
            avail[24] = avail[32] = 1;

        qAc = Rv34QscaleTab[s.Qscale];
        for (j = 0; j < 4; j++)
        {
            idx = 9 + j * 8;
            for (i = 0; i < 4; i++, cbp >>= 1, dst += 4, idx++)
            {
                Rv34Pred4x4Block(r, dst, s.Linesize, Ittrans[intraTypes[i]], avail[idx - 8], avail[idx - 1], avail[idx + 7], avail[idx - 7]);
                avail[idx] = 1;
                if ((cbp & 1) == 0)
                    continue;

                Rv34ProcessBlock(r, dst, s.Linesize, r.LumaVlc, 0, qAc, qAc);
            }
            dst += s.Linesize * 4 - 4 * 4;
            intraTypes += r.IntraTypesStride;
        }

        intraTypes -= r.IntraTypesStride * 4;

        qDc = Rv34QscaleTab[Rv34ChromaQuant[32 + s.Qscale]];
        qAc = Rv34QscaleTab[Rv34ChromaQuant[s.Qscale]];

        for (k = 0; k < 2; k++)
        {
            dst = s.Dest[1 + k];
            FillRectangle(r.AvailCache.H(6), 2, 2, 4, 0u, 4);

            for (j = 0; j < 2; j++)
            {
                HPtr<int> acache = r.AvailCache.H(6 + j * 4);
                for (i = 0; i < 2; i++, cbp >>= 1, acache++)
                {
                    int itype = Ittrans[intraTypes[i * 2 + j * 2 * r.IntraTypesStride]];
                    Rv34Pred4x4Block(r, dst + 4 * i, s.Uvlinesize, itype, acache[-4], acache[-1], i == 0 && j == 0 ? 1 : 0, acache[-3]);
                    acache[0] = 1;

                    if ((cbp & 1) == 0)
                        continue;

                    Rv34ProcessBlock(r, dst + 4 * i, s.Uvlinesize, r.ChromaVlc, 1, qDc, qAc);
                }

                dst += 4 * s.Uvlinesize;
            }
        }
    }

    internal static int IsMvDiffGt3(HPtr<short> motionVal, int step)
    {
        int d = 0;
        d = motionVal[0] - motionVal[-step * 2];
        if (d < -3 || d > 3)
            return 1;
        d = motionVal[1] - motionVal[-step * 2 + 1];
        if (d < -3 || d > 3)
            return 1;
        return 0;
    }

    internal static int Rv34SetDeblockCoef(RV34DecContext r)
    {
        MpvCtx s = r.S;
        int hmvmask = 0, vmvmask = 0, i = 0, j = 0;
        int midx = s.MbX * 2 + s.MbY * 2 * s.B8Stride;
        HPtr<short> motionVal = s.CurPic.MotionVal[0] + midx * 2;
        for (j = 0; j < 16; j += 8)
        {
            for (i = 0; i < 2; i++)
            {
                if (IsMvDiffGt3(motionVal + i * 2, 1) != 0)
                    vmvmask |= 17 << j + i * 2;
                if ((j != 0 || s.MbY != 0) && IsMvDiffGt3(motionVal + i * 2, s.B8Stride) != 0)
                    hmvmask |= 3 << j + i * 2;
            }
            motionVal += s.B8Stride * 2;
        }
        if (s.FirstSliceLine != 0)
            hmvmask &= ~15;
        if (s.MbX == 0)
            vmvmask &= ~4369;
        if (r.Rv30 != 0)    // RV30 marks both subblocks on the edge for filtering
        {
            vmvmask |= (vmvmask & 17476) >> 1;
            hmvmask |= (hmvmask & 3840) >> 4;
            if (s.MbX != 0)
                r.DeblockCoefs[s.MbX - 1 + s.MbY * s.MbStride] |= (ushort)((vmvmask & 4369) << 3);
            if (s.FirstSliceLine == 0)
                r.DeblockCoefs[s.MbX + (s.MbY - 1) * s.MbStride] |= (ushort)((hmvmask & 15) << 12);
        }
        return hmvmask | vmvmask;
    }

    /// <summary>The luma residual of RV34_MB_P_MIX16x16.</summary>
    private static void Rv34DecodeMix16x16(RV34DecContext r, int cbp)
    {
        MpvCtx s = r.S;
        BitCtx gb = r.Gb;
        HPtr<byte> dst = s.Dest[0];
        HPtr<short> ptr = r.Block.H();
        int qDc = 0, qAc = 0, hasAc = 0, i = 0, j = 0;
        InlineArray16<short> laBlock16Buf = default;
        Span<short> laBlock16 = laBlock16Buf;
        Ptr<short> block16 = laBlock16.P();
        block16.Clear(16);
        qDc = Rv34QscaleTab[r.LumaDcQuantP[s.Qscale]];
        qAc = Rv34QscaleTab[s.Qscale];
        if (Rv34DecodeBlock(block16, gb, r.CurVlcs, 3, 0, qDc, qDc, qAc) != 0)
            r.Rdsp.Rv34InvTransform(block16);
        else
            r.Rdsp.Rv34InvTransformDc(block16);

        qAc = Rv34QscaleTab[s.Qscale];

        for (j = 0; j < 4; j++)
        {
            for (i = 0; i < 4; i++, cbp >>= 1)
            {
                int dc = block16[i + j * 4];

                if ((cbp & 1) != 0)
                    hasAc = Rv34DecodeBlock(ptr, gb, r.CurVlcs, r.LumaVlc, 0, qAc, qAc, qAc);
                else
                    hasAc = 0;

                if (hasAc != 0)
                {
                    ptr[0] = (short)dc;
                    r.Rdsp.Rv34IdctAdd(dst + 4 * i, s.Linesize, ptr);
                }
                else
                    r.Rdsp.Rv34IdctDcAdd(dst + 4 * i, s.Linesize, dc);
            }

            dst += 4 * s.Linesize;
        }
    }

    internal static int Rv34DecodeInterMacroblock(RV34DecContext r, HPtr<sbyte> intraTypes)
    {
        MpvCtx s = r.S;
        BitCtx gb = r.Gb;
        HPtr<byte> dst = s.Dest[0];
        int mbPos = s.MbX + s.MbY * s.MbStride;
        int cbp = 0, cbp2 = 0;
        int qDc = 0, qAc = 0;
        int j = 0;
        int dist = 0;

        // Calculate which neighbours are available. Maybe it's worth optimizing too.
        r.AvailCache.H().Clear(12);
        FillRectangle(r.AvailCache.H(6), 2, 2, 4, 1u, 4);
        dist = s.MbX - s.ResyncMbX + (s.MbY - s.ResyncMbY) * s.MbWidth;
        if (s.MbX != 0 && dist != 0)
            r.AvailCache[5] = r.AvailCache[9] = (int)s.CurPic.MbType[mbPos - 1];
        if (dist >= s.MbWidth)
            r.AvailCache[2] = r.AvailCache[3] = (int)s.CurPic.MbType[mbPos - s.MbStride];
        if (s.MbX + 1 < s.MbWidth && dist >= s.MbWidth - 1)
            r.AvailCache[4] = (int)s.CurPic.MbType[mbPos - s.MbStride + 1];
        if (s.MbX != 0 && dist > s.MbWidth)
            r.AvailCache[1] = (int)s.CurPic.MbType[mbPos - s.MbStride - 1];

        s.Qscale = r.Si.Quant;
        cbp = cbp2 = Rv34DecodeInterMbHeader(r, intraTypes);
        r.CbpLuma[mbPos] = (ushort)cbp;
        r.CbpChroma[mbPos] = (byte)(cbp >> 16);
        r.DeblockCoefs[mbPos] = (ushort)(Rv34SetDeblockCoef(r) | r.CbpLuma[mbPos]);
        s.CurPic.QscaleTable[mbPos] = (sbyte)s.Qscale;

        if (cbp == -1)
            return -1;

        if ((s.CurPic.MbType[mbPos] & 7u) != 0)
        {
            if (r.Is16 != 0)
                Rv34OutputI16x16(r, intraTypes, cbp);
            else
                Rv34OutputIntra(r, intraTypes, cbp);
            return 0;
        }

        if (r.Is16 != 0)
        {
            Rv34DecodeMix16x16(r, cbp);
            r.CurVlcs = ChooseVlcSet(r.Si.Quant, r.Si.VlcSet, 1);
        }
        else
        {
            qAc = Rv34QscaleTab[s.Qscale];

            for (uint left = (uint)cbp & 65535; left != 0; left &= left - 1)
            {
                int n = BitOperations.TrailingZeroCount(left);
                Rv34ProcessBlock(r, dst + ((n & 3) * 4 + (n & 12) * s.Linesize), s.Linesize, r.LumaVlc, 0, qAc, qAc);
            }
        }

        qDc = Rv34QscaleTab[Rv34ChromaQuant[32 + s.Qscale]];
        qAc = Rv34QscaleTab[Rv34ChromaQuant[s.Qscale]];

        for (j = 1; j < 3; j++)
        {
            dst = s.Dest[j];
            for (uint left = (uint)cbp >> 12 + 4 * j & 15; left != 0; left &= left - 1)
            {
                int n = BitOperations.TrailingZeroCount(left);
                Rv34ProcessBlock(r, dst + ((n & 1) * 4 + (n & 2) * 2 * s.Uvlinesize), s.Uvlinesize, r.ChromaVlc, 1, qDc, qAc);
            }
        }

        return 0;
    }

    internal static int Rv34DecodeIntraMacroblock(RV34DecContext r, HPtr<sbyte> intraTypes)
    {
        MpvCtx s = r.S;
        int cbp = 0, dist = 0;
        int mbPos = s.MbX + s.MbY * s.MbStride;

        // Calculate which neighbours are available. Maybe it's worth optimizing too.
        r.AvailCache.H().Clear(12);
        FillRectangle(r.AvailCache.H(6), 2, 2, 4, 1u, 4);
        dist = s.MbX - s.ResyncMbX + (s.MbY - s.ResyncMbY) * s.MbWidth;
        if (s.MbX != 0 && dist != 0)
            r.AvailCache[5] = r.AvailCache[9] = (int)s.CurPic.MbType[mbPos - 1];
        if (dist >= s.MbWidth)
            r.AvailCache[2] = r.AvailCache[3] = (int)s.CurPic.MbType[mbPos - s.MbStride];
        if (s.MbX + 1 < s.MbWidth && dist >= s.MbWidth - 1)
            r.AvailCache[4] = (int)s.CurPic.MbType[mbPos - s.MbStride + 1];
        if (s.MbX != 0 && dist > s.MbWidth)
            r.AvailCache[1] = (int)s.CurPic.MbType[mbPos - s.MbStride - 1];

        s.Qscale = r.Si.Quant;
        cbp = Rv34DecodeIntraMbHeader(r, intraTypes);
        r.CbpLuma[mbPos] = (ushort)cbp;
        r.CbpChroma[mbPos] = (byte)(cbp >> 16);
        r.DeblockCoefs[mbPos] = 65535;
        s.CurPic.QscaleTable[mbPos] = (sbyte)s.Qscale;

        if (cbp == -1)
            return -1;

        if (r.Is16 != 0)
        {
            Rv34OutputI16x16(r, intraTypes, cbp);
            return 0;
        }

        Rv34OutputIntra(r, intraTypes, cbp);
        return 0;
    }

    internal static int CheckSliceEnd(RV34DecContext r, MpvCtx s)
    {
        int bits = 0;
        if (s.MbY >= s.MbHeight)
            return 1;
        if (r.MbNumLeft == 0)
            return 1;
        if (r.MbSkipRun > 1)
            return 0;
        bits = GetBitsLeft(r.Gb);
        if (bits <= 0 || (bits < 8 && ShowBits(r.Gb, bits) == 0))
            return 1;
        return 0;
    }

    internal static int Rv34DecodeSlice(RV34DecContext r, int end, HPtr<byte> buf, int bufSize)
    {
        MpvCtx s = r.S;
        BitCtx gb = r.Gb;
        int mbPos = 0, sliceType = 0;
        int res = 0;

        res = InitGetBits8(gb, buf, bufSize);
        if (res < 0)
            return res;
        res = RvdParseSliceHeader(r, gb, r.Si);
        if (res < 0)
            return -1;

        sliceType = r.Si.Type != 0 ? r.Si.Type : AV_PICTURE_TYPE_I;
        if (sliceType != s.PictType)
            return ErrInvalidData;
        if (s.Width != r.Si.Width || s.Height != r.Si.Height)
            return ErrInvalidData;

        r.Si.End = end;
        s.Qscale = r.Si.Quant;
        r.MbNumLeft = r.Si.End - r.Si.Start;
        r.MbSkipRun = 0;

        mbPos = s.MbX + s.MbY * s.MbWidth;
        if (r.Si.Start != mbPos)
        {
            s.MbX = r.Si.Start % s.MbWidth;
            s.MbY = r.Si.Start / s.MbWidth;
        }
        r.IntraTypesHist.Fill(-1, (int)((ulong)(r.IntraTypesStride * 4 * 2) * 1UL));
        s.FirstSliceLine = 1;
        s.ResyncMbX = s.MbX;
        s.ResyncMbY = s.MbY;

        MpvInitBlockIndex(s);
        while (CheckSliceEnd(r, s) == 0)
        {
            s.Dest[0] += 16;
            s.Dest[1] += 8;
            s.Dest[2] += 8;

            if (r.Si.Type != 0)
                res = Rv34DecodeInterMacroblock(r, r.IntraTypes + (s.MbX * 4 + 4));
            else
                res = Rv34DecodeIntraMacroblock(r, r.IntraTypes + (s.MbX * 4 + 4));
            if (res < 0)
            {
                ErAddSlice(s.Er, s.ResyncMbX, s.ResyncMbY, s.MbX - 1, s.MbY, 2 | 4 | 8);
                return -1;
            }
            if (++s.MbX == s.MbWidth)
            {
                s.MbX = 0;
                s.MbY++;
                MpvInitBlockIndex(s);

                r.IntraTypesHist.CopyFrom(r.IntraTypes, (int)((ulong)(r.IntraTypesStride * 4) * 1UL));
                r.IntraTypes.Fill(-1, (int)((ulong)(r.IntraTypesStride * 4) * 1UL));

                if (s.MbY >= 2)
                    RvdLoopFilter(r, s.MbY - 2);

            }
            if (s.MbX == s.ResyncMbX)
                s.FirstSliceLine = 0;
            r.MbNumLeft--;
        }
        ErAddSlice(s.Er, s.ResyncMbX, s.ResyncMbY, s.MbX - 1, s.MbY, 16 | 32 | 64);

        return s.MbY == s.MbHeight ? 1 : 0;
    }
}
