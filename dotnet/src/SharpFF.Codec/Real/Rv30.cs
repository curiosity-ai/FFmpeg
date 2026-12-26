// Port of libavcodec/rv30.c (LGPL-2.1-or-later).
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
    internal static int Rv30ParseSliceHeader(RV34DecContext r, BitCtx gb, SliceInfo si)
    {
        AvCtx avctx = r.S.Avctx;
        int w = r.S.Width, h = r.S.Height;
        int mbSize = 0;
        int rpr = 0;

        si.Reset();
        if (GetBits(gb, 3) != 0)
            return -1;
        si.Type = (int)GetBits(gb, 2);
        if (si.Type == 1)
            si.Type = 0;
        if (GetBits1(gb) != 0)
            return -1;
        si.Quant = (int)GetBits(gb, 5);
        SkipBits1(gb);
        si.Pts = (int)GetBits(gb, 13);
        rpr = (int)GetBits(gb, 31 - BitOperations.LeadingZeroCount((uint)(uint)(r.MaxRpr | 1)) + 1);
        if (rpr != 0)
        {
            if (rpr > r.MaxRpr)
                return ErrInvalidData;

            if (r.ExtradataSize < rpr * 2 + 8)
                return ErrInval;

            w = r.Extradata[6 + rpr * 2] << 2;
            h = r.Extradata[7 + rpr * 2] << 2;
        }
        else
        {
            w = r.OrigWidth;
            h = r.OrigHeight;
        }
        si.Width = w;
        si.Height = h;
        mbSize = (w + 15 >> 4) * (h + 15 >> 4);
        si.Start = Rv34GetStartOffset(gb, mbSize);
        SkipBits1(gb);
        return 0;
    }

    /// <summary>Decode 4x4 intra types array.</summary>
    internal static int Rv30DecodeIntraTypes(RV34DecContext r, BitCtx gb, HPtr<sbyte> dst)
    {
        int i = 0, j = 0, k = 0;

        for (i = 0; i < 4; i++, dst += r.IntraTypesStride - 4)
        {
            for (j = 0; j < 4; j += 2)
            {
                uint code = GetInterleavedUeGolomb(gb) << 1;
                if (code > 80u * 2u)
                    return -1;
                for (k = 0; k < 2; k++)
                {
                    int a = dst[-r.IntraTypesStride] + 1;
                    int b = dst[-1] + 1;
                    dst.Next() = (sbyte)Rv30ItypeFromContext[a * 90 + b * 9 + Rv30ItypeCode[(int)(code + (uint)k)]];
                    if (dst[-1] == 9)
                        return -1;
                }
            }
        }
        return 0;
    }

    /// <summary>Decode macroblock information.</summary>
    internal static int Rv30DecodeMbInfo(RV34DecContext r)
    {
        MpvCtx s = r.S;
        BitCtx gb = r.Gb;
        uint code = GetInterleavedUeGolomb(gb);

        if (code > 11u)
            return -1;
        if (code > 5u)
            code -= 6u;
        if (s.PictType != AV_PICTURE_TYPE_B)
            return Rv30DecodeMbInfoRv30PTypes[(int)code];
        else
            return Rv30DecodeMbInfoRv30BTypes[(int)code];
    }

    internal static void Rv30WeakLoopFilter(HPtr<byte> src, int step, int stride, int lim)
    {
        int i = 0, diff = 0;

        for (i = 0; i < 4; i++)
        {
            diff = src[-2 * step] - src[1 * step] - (src[-1 * step] - src[0 * step]) * 4 >> 3;
            diff = Clip(diff, -lim, lim);
            src[-1 * step] = ClipUInt8(src[-1 * step] + diff);
            src[0 * step] = ClipUInt8(src[0 * step] - diff);
            src += stride;
        }
    }

    internal static void Rv30LoopFilter(RV34DecContext r, int row)
    {
        MpvCtx s = r.S;
        int mbPos = 0, mbX = 0;
        int i = 0, j = 0, k = 0;
        HPtr<byte> y = default, c = default;
        int locLim = 0, curLim = 0, leftLim = 0, topLim = 0;

        mbPos = row * s.MbStride;
        for (mbX = 0; mbX < s.MbWidth; mbX++, mbPos++)
        {
            int mbtype = (int)s.CurPic.MbType[mbPos];
            if ((mbtype & 7) != 0 || (mbtype & MB_TYPE_SEPARATE_DC) != 0)
                r.DeblockCoefs[mbPos] = 65535;
            if ((mbtype & 7) != 0)
                r.CbpChroma[mbPos] = 255;
        }
        // all vertical edges are filtered first and horizontal edges are filtered on the next iteration
        mbPos = row * s.MbStride;
        for (mbX = 0; mbX < s.MbWidth; mbX++, mbPos++)
        {
            curLim = Rv30LoopFiltLim[s.CurPic.QscaleTable[mbPos]];
            if (mbX != 0)
                leftLim = Rv30LoopFiltLim[s.CurPic.QscaleTable[mbPos - 1]];
            for (j = 0; j < 16; j += 4)
            {
                y = s.CurPic.Data[0] + (mbX * 16 + (row * 16 + j) * s.Linesize + 4 * (mbX == 0 ? 1 : 0));
                for (i = mbX == 0 ? 1 : 0; i < 4; i++, y += 4)
                {
                    int ij = i + j;
                    locLim = 0;
                    if ((r.DeblockCoefs[mbPos] & 1 << ij) != 0)
                        locLim = curLim;
                    else if (i == 0 && (r.DeblockCoefs[mbPos - 1] & 1 << ij + 3) != 0)
                        locLim = leftLim;
                    else if (i != 0 && (r.DeblockCoefs[mbPos] & 1 << ij - 1) != 0)
                        locLim = curLim;
                    if (locLim != 0)
                        Rv30WeakLoopFilter(y, 1, s.Linesize, locLim);
                }
            }
            for (k = 0; k < 2; k++)
            {
                int curCbp = 0, leftCbp = 0;
                curCbp = r.CbpChroma[mbPos] >> k * 4 & 15;
                if (mbX != 0)
                    leftCbp = r.CbpChroma[mbPos - 1] >> k * 4 & 15;
                for (j = 0; j < 8; j += 4)
                {
                    c = s.CurPic.Data[k + 1] + (mbX * 8 + (row * 8 + j) * s.Uvlinesize + 4 * (mbX == 0 ? 1 : 0));
                    for (i = mbX == 0 ? 1 : 0; i < 2; i++, c += 4)
                    {
                        int ij = i + (j >> 1);
                        locLim = 0;
                        if ((curCbp & 1 << ij) != 0)
                            locLim = curLim;
                        else if (i == 0 && (leftCbp & 1 << ij + 1) != 0)
                            locLim = leftLim;
                        else if (i != 0 && (curCbp & 1 << ij - 1) != 0)
                            locLim = curLim;
                        if (locLim != 0)
                            Rv30WeakLoopFilter(c, 1, s.Uvlinesize, locLim);
                    }
                }
            }
        }
        mbPos = row * s.MbStride;
        for (mbX = 0; mbX < s.MbWidth; mbX++, mbPos++)
        {
            curLim = Rv30LoopFiltLim[s.CurPic.QscaleTable[mbPos]];
            if (row != 0)
                topLim = Rv30LoopFiltLim[s.CurPic.QscaleTable[mbPos - s.MbStride]];
            for (j = 4 * (row == 0 ? 1 : 0); j < 16; j += 4)
            {
                y = s.CurPic.Data[0] + (mbX * 16 + (row * 16 + j) * s.Linesize);
                for (i = 0; i < 4; i++, y += 4)
                {
                    int ij = i + j;
                    locLim = 0;
                    if ((r.DeblockCoefs[mbPos] & 1 << ij) != 0)
                        locLim = curLim;
                    else if (j == 0 && (r.DeblockCoefs[mbPos - s.MbStride] & 1 << ij + 12) != 0)
                        locLim = topLim;
                    else if (j != 0 && (r.DeblockCoefs[mbPos] & 1 << ij - 4) != 0)
                        locLim = curLim;
                    if (locLim != 0)
                        Rv30WeakLoopFilter(y, s.Linesize, 1, locLim);
                }
            }
            for (k = 0; k < 2; k++)
            {
                int curCbp = 0, topCbp = 0;
                curCbp = r.CbpChroma[mbPos] >> k * 4 & 15;
                if (row != 0)
                    topCbp = r.CbpChroma[mbPos - s.MbStride] >> k * 4 & 15;
                for (j = 4 * (row == 0 ? 1 : 0); j < 8; j += 4)
                {
                    c = s.CurPic.Data[k + 1] + (mbX * 8 + (row * 8 + j) * s.Uvlinesize);
                    for (i = 0; i < 2; i++, c += 4)
                    {
                        int ij = i + (j >> 1);
                        locLim = 0;
                        if ((r.CbpChroma[mbPos] & 1 << ij) != 0)
                            locLim = curLim;
                        else if (j == 0 && (topCbp & 1 << ij + 2) != 0)
                            locLim = topLim;
                        else if (j != 0 && (curCbp & 1 << ij - 2) != 0)
                            locLim = curLim;
                        if (locLim != 0)
                            Rv30WeakLoopFilter(c, s.Uvlinesize, 1, locLim);
                    }
                }
            }
        }
    }
}
