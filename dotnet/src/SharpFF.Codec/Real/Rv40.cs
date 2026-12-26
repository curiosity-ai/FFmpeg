// Port of libavcodec/rv40.c (LGPL-2.1-or-later).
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
    /// <summary>
    /// Get stored dimension from bitstream. If the width/height is the standard one then it's coded as a 3-bit index. Otherwise it is
    /// coded as escaped 8-bit portions.
    /// </summary>
    internal static int GetDimension(BitCtx gb, HPtr<int> dim)
    {
        int t = (int)GetBits(gb, 3);
        int val = dim[t];
        if (val < 0)
            val = dim[(int)(GetBits1(gb) - (uint)val)];
        if (val == 0)
        {
            do
            {
                if (GetBitsLeft(gb) < 8)
                    return ErrInvalidData;
                t = (int)GetBits(gb, 8);
                val += t << 2;
            }
            while (t == 255);
        }
        return val;
    }

    /// <summary>Get encoded picture size - usually this is called from rv40_parse_slice_header.</summary>
    internal static void Rv40ParsePictureSize(BitCtx gb, Ptr<int> w, Ptr<int> h)
    {
        w[0] = GetDimension(gb, Rv40StandardWidths.H());
        h[0] = GetDimension(gb, Rv40StandardHeights.H());
    }

    internal static int Rv40ParseSliceHeader(RV34DecContext r, BitCtx gb, SliceInfo si)
    {
        int w = r.S.Width, h = r.S.Height;
        int mbSize = 0;
        int ret = 0;

        si.Reset();
        if (GetBits1(gb) != 0)
            return ErrInvalidData;
        si.Type = (int)GetBits(gb, 2);
        if (si.Type == 1)
            si.Type = 0;
        si.Quant = (int)GetBits(gb, 5);
        if (GetBits(gb, 2) != 0)
            return ErrInvalidData;
        si.VlcSet = (int)GetBits(gb, 2);
        SkipBits1(gb);
        si.Pts = (int)GetBits(gb, 13);
        if (si.Type == 0 || GetBits1(gb) == 0)
            Rv40ParsePictureSize(gb, new Ptr<int>(ref w), new Ptr<int>(ref h));
        if ((ret = AvImageCheckSize((uint)w, (uint)h, 0, r.S.Avctx)) < 0)
            return ret;
        si.Width = w;
        si.Height = h;
        mbSize = (w + 15 >> 4) * (h + 15 >> 4);
        si.Start = Rv34GetStartOffset(gb, mbSize);

        return 0;
    }

    /// <summary>Decode 4x4 intra types array.</summary>
    internal static int Rv40DecodeIntraTypes(RV34DecContext r, BitCtx gb, HPtr<sbyte> dst)
    {
        MpvCtx s = r.S;
        int i = 0, j = 0, k = 0, v = 0;
        int a = 0, b = 0, c = 0;
        int pattern = 0;
        HPtr<sbyte> ptr = default;

        for (i = 0; i < 4; i++, dst += r.IntraTypesStride)
        {
            if (i == 0 && s.FirstSliceLine != 0)
            {
                pattern = GetVlc2(gb, AicTopVlc, AIC_TOP_BITS, 1);
                dst[0] = (sbyte)(pattern >> 2 & 2);
                dst[1] = (sbyte)(pattern >> 1 & 2);
                dst[2] = (sbyte)(pattern & 2);
                dst[3] = (sbyte)(pattern << 1 & 2);
                continue;
            }
            ptr = dst;
            for (j = 0; j < 4; j++)
            {
                // Coefficients are read using VLC chosen by the prediction pattern The first one (used for retrieving a pair of coefficients) is
                // constructed from the top, top right and left coefficients The second one (used for retrieving only one coefficient) is top + 10 *
                // left.
                a = ptr[-r.IntraTypesStride + 1];    // it won't be used for the last coefficient in a row
                b = ptr[-r.IntraTypesStride];
                c = ptr[-1];
                pattern = a + b * (1 << 4) + c * (1 << 8);
                for (k = 0; k < 20; k++)
                {
                    if (pattern == Rv40AicTableIndex[k])
                        break;
                }
                if (j < 3 && k < 20)    // pattern is found, decoding 2 coefficients
                {
                    v = GetVlc2(gb, AicMode2Vlc[k], AIC_MODE2_BITS, 2);
                    ptr[0] = (sbyte)v;
                    ptr[1] = (sbyte)(v >> 8);
                    ptr += 2;
                    j++;
                }
                else
                {
                    if (b != -1 && c != -1)
                        v = GetVlc2(gb, AicMode1Vlc[b + c * 10], AIC_MODE1_BITS, 1);
                    else
                    {
                        v = 0;
                        switch (c)
                        {
                            case -1:
                                if (b < 2)
                                    v = (int)(GetBits1(gb) ^ 1u);
                                break;
                            case 0:
                            case 2:
                                v = (int)((GetBits1(gb) ^ 1u) << 1);
                                break;
                        }
                    }
                    ptr.Next() = (sbyte)v;
                }
            }
        }
        return 0;
    }

    /// <summary>Decode macroblock information.</summary>
    internal static int Rv40DecodeMbInfo(RV34DecContext r)
    {
        MpvCtx s = r.S;
        BitCtx gb = r.Gb;
        int q = 0, i = 0;
        int prevType = 0;
        int mbPos = s.MbX + s.MbY * s.MbStride;

        if (r.MbSkipRun == 0)
        {
            r.MbSkipRun = (int)(GetInterleavedUeGolomb(gb) + 1u);
            if ((uint)r.MbSkipRun > (uint)s.MbNum)
                return -1;
        }

        if (--r.MbSkipRun != 0)
            return RV34_MB_SKIP;

        if (r.AvailCache[2] != 0)
        {
            InlineArray12<int> blocksBuf = default;
            Span<int> blocks = blocksBuf;
            int count = 0;
            if (r.AvailCache[5] != 0)
                blocks[r.MbType[mbPos - 1]]++;
            blocks[r.MbType[mbPos - s.MbStride]]++;
            if (r.AvailCache[4] != 0)
                blocks[r.MbType[mbPos - s.MbStride + 1]]++;
            if (r.AvailCache[1] != 0)
                blocks[r.MbType[mbPos - s.MbStride - 1]]++;
            for (i = 0; i < RV34_MB_TYPES; i++)
            {
                if (blocks[i] > count)
                {
                    count = blocks[i];
                    prevType = i;
                    if (count > 1)
                        break;
                }
            }
        }
        else if (r.AvailCache[5] != 0)
            prevType = r.MbType[mbPos - 1];

        if (s.PictType == AV_PICTURE_TYPE_P)
        {
            prevType = BlockNumToPtypeVlcNum[prevType];
            q = GetVlc2(gb, PtypeVlc[prevType], PTYPE_VLC_BITS, 1);
            if (q < PBTYPE_ESCAPE)
                return q;
            q = GetVlc2(gb, PtypeVlc[prevType], PTYPE_VLC_BITS, 1);
        }
        else
        {
            prevType = BlockNumToBtypeVlcNum[prevType];
            q = GetVlc2(gb, BtypeVlc[prevType], BTYPE_VLC_BITS, 1);
            if (q < PBTYPE_ESCAPE)
                return q;
            q = GetVlc2(gb, BtypeVlc[prevType], BTYPE_VLC_BITS, 1);
        }
        return 0;
    }

    /// <summary>RV40 loop filtering function</summary>
    internal static void Rv40LoopFilter(RV34DecContext r, int row)
    {
        InlineArray2<int> cVDeblockBuf = default;
        Span<int> cVDeblock = cVDeblockBuf;
        InlineArray2<int> cHDeblockBuf = default;
        Span<int> cHDeblock = cHDeblockBuf;
        InlineArray4<int> availBuf = default;
        Span<int> avail = availBuf;
        InlineArray2<int> cToDeblockBuf = default;
        Span<int> cToDeblock = cToDeblockBuf;
        MpvCtx s = r.S;
        int mbPos = 0, mbX = 0;
        int i = 0, j = 0, k = 0;
        HPtr<byte> y = default, c = default;
        int alpha = 0, beta = 0, betaY = 0, betaC = 0;
        int q = 0;
        InlineArray4<int> mbtypeBuf = default;
        Span<int> mbtype = mbtypeBuf;    // current macroblock and its neighbours types
        // flags indicating that macroblock can be filtered with strong filter it is set only for intra coded MB and MB with DCs coded
        // separately
        InlineArray4<int> mbStrongBuf = default;
        Span<int> mbStrong = mbStrongBuf;
        InlineArray4<int> clipBuf = default;
        Span<int> clip = clipBuf;    // MB filter clipping value calculated from filtering strength
        // coded block patterns for luma part of current macroblock and its neighbours Format: LSB corresponds to the top left block, each
        // nibble represents one row of subblocks.
        InlineArray4<int> cbpBuf = default;
        Span<int> cbp = cbpBuf;
        // coded block patterns for chroma part of current macroblock and its neighbours Format is the same as for luma with two subblocks in
        // a row.
        InlineArray8<int> uvcbpBuf = default;
        Span<int> uvcbp = uvcbpBuf;
        // This mask represents the pattern of luma subblocks that should be filtered in addition to the coded ones because they lie at the
        // edge of 8x8 block with different enough motion vectors
        InlineArray4<uint> mvmasksBuf = default;
        Span<uint> mvmasks = mvmasksBuf;

        mbPos = row * s.MbStride;
        for (mbX = 0; mbX < s.MbWidth; mbX++, mbPos++)
        {
            int mbtype2 = (int)s.CurPic.MbType[mbPos];
            if ((mbtype2 & 7) != 0 || (mbtype2 & MB_TYPE_SEPARATE_DC) != 0)
                r.CbpLuma[mbPos] = r.DeblockCoefs[mbPos] = 65535;
            if ((mbtype2 & 7) != 0)
                r.CbpChroma[mbPos] = 255;
        }
        mbPos = row * s.MbStride;
        for (mbX = 0; mbX < s.MbWidth; mbX++, mbPos++)
        {
            int yHDeblock = 0, yVDeblock = 0;
            int clipLeft = 0;
            uint yToDeblock = 0;

            q = s.CurPic.QscaleTable[mbPos];
            alpha = Rv40AlphaTab[q];
            beta = Rv40BetaTab[q];
            betaY = betaC = beta * 3;
            if (s.Width * s.Height <= 176 * 144)
                betaY += beta;

            avail[0] = 1;
            avail[1] = row;
            avail[2] = mbX;
            avail[3] = row < s.MbHeight - 1 ? 1 : 0;
            for (i = 0; i < 4; i++)
            {
                if (avail[i] != 0)
                {
                    int pos = mbPos + NeighbourOffsX[i] + NeighbourOffsY[i] * s.MbStride;
                    mvmasks[i] = (uint)r.DeblockCoefs[pos];
                    mbtype[i] = (int)s.CurPic.MbType[pos];
                    cbp[i] = r.CbpLuma[pos];
                    uvcbp[i * 2] = r.CbpChroma[pos] & 15;
                    uvcbp[i * 2 + 1] = r.CbpChroma[pos] >> 4;
                }
                else
                {
                    mvmasks[i] = 0u;
                    mbtype[i] = mbtype[0];
                    cbp[i] = 0;
                    uvcbp[i * 2] = uvcbp[i * 2 + 1] = 0;
                }
                mbStrong[i] = (mbtype[i] & 7) != 0 || (mbtype[i] & MB_TYPE_SEPARATE_DC) != 0 ? 1 : 0;
                clip[i] = Rv40FilterClipTbl[(mbStrong[i] + 1) * 32 + q];
            }
            yToDeblock = mvmasks[0] | mvmasks[3] << 16;
            // This pattern contains bits signalling that horizontal edges of the current block can be filtered. That happens when either of
            // adjacent subblocks is coded or lies on the edge of 8x8 blocks with motion vectors differing by more than 3/4 pel in any component
            // (any edge orientation for some reason).
            yHDeblock = (int)(yToDeblock | (uint)(cbp[0] << 4 & ~MASK_Y_TOP_ROW) | (uint)((cbp[1] & MASK_Y_LAST_ROW) >> 12));
            // This pattern contains bits signalling that vertical edges of the current block can be filtered. That happens when either of
            // adjacent subblocks is coded or lies on the edge of 8x8 blocks with motion vectors differing by more than 3/4 pel in any component
            // (any edge orientation for some reason).
            yVDeblock = (int)(yToDeblock | (uint)(cbp[0] << 1 & ~MASK_Y_LEFT_COL) | (uint)((cbp[2] & MASK_Y_RIGHT_COL) >> 3));
            if (mbX == 0)
                yVDeblock &= ~MASK_Y_LEFT_COL;
            if (row == 0)
                yHDeblock &= ~MASK_Y_TOP_ROW;
            if (row == s.MbHeight - 1 || (mbStrong[0] | mbStrong[3]) != 0)
                yHDeblock &= ~(MASK_Y_TOP_ROW << 16);
            // Calculating chroma patterns is similar and easier since there is no motion vector pattern for them.
            for (i = 0; i < 2; i++)
            {
                cToDeblock[i] = uvcbp[6 + i] << 4 | uvcbp[i];
                cVDeblock[i] = cToDeblock[i] | uvcbp[i] << 1 & ~MASK_C_LEFT_COL | (uvcbp[4 + i] & MASK_C_RIGHT_COL) >> 1;
                cHDeblock[i] = cToDeblock[i] | (uvcbp[2 + i] & MASK_C_LAST_ROW) >> 2 | uvcbp[i] << 2;
                if (mbX == 0)
                    cVDeblock[i] &= ~MASK_C_LEFT_COL;
                if (row == 0)
                    cHDeblock[i] &= ~MASK_C_TOP_ROW;
                if (row == s.MbHeight - 1 || (mbStrong[0] | mbStrong[3]) != 0)
                    cHDeblock[i] &= ~(MASK_C_TOP_ROW << 4);
            }

            bool strongLeft = (mbStrong[0] | mbStrong[2]) != 0, strongTop = (mbStrong[0] | mbStrong[1]) != 0;
            uint edges = ((uint)yHDeblock >> 4 | (uint)yVDeblock | (strongTop ? (uint)yHDeblock & 15 : 0)) & 65535;
            HPtr<byte> y0 = s.CurPic.Data[0] + (mbX * 16 + row * 16 * s.Linesize);
            for (; edges != 0; edges &= edges - 1)
            {
                int ij = BitOperations.TrailingZeroCount(edges);
                i = ij & 3;
                j = ij & 12;
                y = y0 + (i * 4 + j * s.Linesize);
                int clipCur = (yToDeblock & (uint)(MASK_CUR << ij)) != 0 ? clip[0] : 0;
                int dither = j != 0 ? ij : i * 4;

                // if bottom block is coded then we can filter its top edge
                // (or bottom edge of this block, which is the same)
                if ((yHDeblock & MASK_BOTTOM << ij) != 0)
                    Rv40AdaptiveLoopFilter(r.Rdsp, y + 4 * s.Linesize, s.Linesize, dither, (yToDeblock & (uint)(MASK_BOTTOM << ij)) != 0 ? clip[0] : 0, clipCur, alpha, beta, betaY, 0, 0, 0);
                // filter left block edge in ordinary mode (with low filtering strength)
                if ((yVDeblock & MASK_CUR << ij) != 0 && (i != 0 || !strongLeft))
                {
                    if (i == 0)
                        clipLeft = (mvmasks[2] & (uint)(MASK_RIGHT << j)) != 0 ? clip[2] : 0;
                    else
                        clipLeft = (yToDeblock & (uint)(MASK_CUR << ij - 1)) != 0 ? clip[0] : 0;
                    Rv40AdaptiveLoopFilter(r.Rdsp, y, s.Linesize, dither, clipCur, clipLeft, alpha, beta, betaY, 0, 0, 1);
                }
                // filter top edge of the current macroblock when filtering strength is high
                if (j == 0 && (yHDeblock & MASK_CUR << i) != 0 && strongTop)
                    Rv40AdaptiveLoopFilter(r.Rdsp, y, s.Linesize, dither, clipCur, (mvmasks[1] & (uint)(MASK_TOP << i)) != 0 ? clip[1] : 0, alpha, beta, betaY, 0, 1, 0);
                // filter left block edge in edge mode (with high filtering strength)
                if ((yVDeblock & MASK_CUR << ij) != 0 && i == 0 && strongLeft)
                {
                    clipLeft = (mvmasks[2] & (uint)(MASK_RIGHT << j)) != 0 ? clip[2] : 0;
                    Rv40AdaptiveLoopFilter(r.Rdsp, y, s.Linesize, dither, clipCur, clipLeft, alpha, beta, betaY, 0, 1, 1);
                }
            }
            for (k = 0; k < 2; k++)
            {
                edges = ((uint)cHDeblock[k] >> 2 | (uint)cVDeblock[k] | (strongTop ? (uint)cHDeblock[k] & 3 : 0)) & 15;
                if (edges == 0)
                    continue;
                HPtr<byte> c0 = s.CurPic.Data[k + 1] + (mbX * 8 + row * 8 * s.Uvlinesize);
                for (; edges != 0; edges &= edges - 1)
                {
                    int ij = BitOperations.TrailingZeroCount(edges);
                    i = ij & 1;
                    j = ij >> 1;
                    c = c0 + (i * 4 + j * 4 * s.Uvlinesize);
                    int clipCur = (cToDeblock[k] & MASK_CUR << ij) != 0 ? clip[0] : 0;
                    if ((cHDeblock[k] & MASK_CUR << ij + 2) != 0)
                    {
                        int clipBot = (cToDeblock[k] & MASK_CUR << ij + 2) != 0 ? clip[0] : 0;
                        Rv40AdaptiveLoopFilter(r.Rdsp, c + 4 * s.Uvlinesize, s.Uvlinesize, i * 8, clipBot, clipCur, alpha, beta, betaC, 1, 0, 0);
                    }
                    if ((cVDeblock[k] & MASK_CUR << ij) != 0 && (i != 0 || !strongLeft))
                    {
                        if (i == 0)
                            clipLeft = (uvcbp[4 + k] & MASK_CUR << 2 * j + 1) != 0 ? clip[2] : 0;
                        else
                            clipLeft = (cToDeblock[k] & MASK_CUR << ij - 1) != 0 ? clip[0] : 0;
                        Rv40AdaptiveLoopFilter(r.Rdsp, c, s.Uvlinesize, j * 8, clipCur, clipLeft, alpha, beta, betaC, 1, 0, 1);
                    }
                    if (j == 0 && (cHDeblock[k] & MASK_CUR << ij) != 0 && strongTop)
                    {
                        int clipTop = (uvcbp[2 + k] & MASK_CUR << ij + 2) != 0 ? clip[1] : 0;
                        Rv40AdaptiveLoopFilter(r.Rdsp, c, s.Uvlinesize, i * 8, clipCur, clipTop, alpha, beta, betaC, 1, 1, 0);
                    }
                    if ((cVDeblock[k] & MASK_CUR << ij) != 0 && i == 0 && strongLeft)
                    {
                        clipLeft = (uvcbp[4 + k] & MASK_CUR << 2 * j + 1) != 0 ? clip[2] : 0;
                        Rv40AdaptiveLoopFilter(r.Rdsp, c, s.Uvlinesize, j * 8, clipCur, clipLeft, alpha, beta, betaC, 1, 1, 1);
                    }
                }
            }
        }
    }
}
