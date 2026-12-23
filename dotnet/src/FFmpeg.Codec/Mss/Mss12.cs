// Port of libavcodec/mss12.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using FFmpeg.Codec.CPort;
using FFmpeg.Util;
using static FFmpeg.Codec.CPort.Lib;

namespace FFmpeg.Codec.Mss;

internal static partial class Mss12
{
    internal static int ModelCalcThreshold(Model m)
    {
        int thr = 0;

        thr = 2 * m.Weights[m.NumSyms] - 1;
        thr = ((thr >> 1) + 4 * m.CumProb[0]) / thr;

        return Min(thr, 16383);
    }

    internal static void ModelReset(Model m)
    {
        int i = 0;

        for (i = 0; i <= m.NumSyms; i++)
        {
            m.Weights[i] = 1;
            m.CumProb[i] = (short)(m.NumSyms - i);
        }
        m.Weights[0] = 0;
        for (i = 0; i < m.NumSyms; i++)
            m.Idx2sym[i + 1] = (byte)i;
    }

    internal static void ModelInit(Model m, int numSyms, int thrWeight)
    {
        m.NumSyms = numSyms;
        m.ThrWeight = thrWeight;
        m.Threshold = numSyms * thrWeight;
    }

    internal static void ModelRescaleWeights(Model m)
    {
        int i = 0;
        int cumProb = 0;

        if (m.ThrWeight == THRESH_ADAPTIVE)
            m.Threshold = ModelCalcThreshold(m);
        while (m.CumProb[0] > m.Threshold)
        {
            cumProb = 0;
            for (i = m.NumSyms; i >= 0; i--)
            {
                m.CumProb[i] = (short)cumProb;
                m.Weights[i] = (short)(m.Weights[i] + 1 >> 1);
                cumProb += m.Weights[i];
            }
        }
    }

    internal static void Mss12ModelUpdate(Model m, int val)
    {
        int i = 0;

        if (m.Weights[val] == m.Weights[val - 1])
        {
            for (i = val; m.Weights[i - 1] == m.Weights[val]; i--)
            {
            }
            if (i != val)
            {
                int sym1 = 0, sym2 = 0;

                sym1 = m.Idx2sym[val];
                sym2 = m.Idx2sym[i];

                m.Idx2sym[val] = (byte)sym2;
                m.Idx2sym[i] = (byte)sym1;

                val = i;
            }
        }
        m.Weights[val]++;
        for (i = val - 1; i >= 0; i--)
            m.CumProb[i]++;
        ModelRescaleWeights(m);
    }

    internal static void PixctxReset(PixContext ctx)
    {
        int i = 0, j = 0;

        if (ctx.SpecialInitialCache == 0)
        {
            for (i = 0; i < ctx.CacheSize; i++)
                ctx.Cache[i] = (byte)i;
        }
        else
        {
            ctx.Cache[0] = 1;
            ctx.Cache[1] = 2;
            ctx.Cache[2] = 4;
        }

        ModelReset(ctx.CacheModel);
        ModelReset(ctx.FullModel);

        for (i = 0; i < 15; i++)
        {
            for (j = 0; j < 4; j++)
                ModelReset(ctx.SecModels[i * 4 + j]);
        }
    }

    internal static void PixctxInit(PixContext ctx, int cacheSize, int fullModelSyms, int specialInitialCache)
    {
        int i = 0, j = 0, k = 0, idx = 0;

        ctx.CacheSize = cacheSize + 4;
        ctx.NumSyms = cacheSize;
        ctx.SpecialInitialCache = specialInitialCache;

        ModelInit(ctx.CacheModel, ctx.NumSyms + 1, THRESH_LOW);
        ModelInit(ctx.FullModel, fullModelSyms, THRESH_HIGH);

        for (i = 0, idx = 0; i < 4; i++)
        {
            for (j = 0; j < SecOrderSizes[i]; j++, idx++)
            {
                for (k = 0; k < 4; k++)
                    ModelInit(ctx.SecModels[idx * 4 + k], 2 + i, i != 0 ? THRESH_LOW : THRESH_ADAPTIVE);
            }
        }
    }

    internal static int DecodePixel(ArithCoder acoder, PixContext pctx, Ptr<byte> ngb, int numNgb, int anyNgb)
    {
        int i = 0, val = 0, pix = 0;

        if (acoder.Overread > MAX_OVERREAD)
            return ErrInvalidData;
        val = AcGetModelSym(acoder, pctx.CacheModel);
        if (val < pctx.NumSyms)
        {
            if (anyNgb != 0)
            {
                int idx = 0, j = 0;

                idx = 0;
                for (i = 0; i < pctx.CacheSize; i++)
                {
                    for (j = 0; j < numNgb; j++)
                    {
                        if (pctx.Cache[i] == ngb[j])
                            break;
                    }
                    if (j == numNgb)
                    {
                        if (idx == val)
                            break;
                        idx++;
                    }
                }
                val = Min(i, pctx.CacheSize - 1);
            }
            pix = pctx.Cache[val];
        }
        else
        {
            pix = AcGetModelSym(acoder, pctx.FullModel);
            for (i = 0; i < pctx.CacheSize - 1; i++)
            {
                if (pctx.Cache[i] == pix)
                    break;
            }
            val = i;
        }
        if (val != 0)
        {
            for (i = val; i > 0; i--)
                pctx.Cache[i] = pctx.Cache[i - 1];
            pctx.Cache[0] = (byte)pix;
        }

        return pix;
    }

    internal static int DecodePixelInContext(ArithCoder acoder, PixContext pctx, HPtr<byte> src, int stride, int x, int y, int hasRight)
    {
        Span<byte> neighbours = stackalloc byte[4];
        Span<byte> refPix = stackalloc byte[4];
        int nlen = 0;
        int layer = 0, sub = 0;
        int pix = 0;
        int i = 0, j = 0;

        if (y == 0)
            neighbours.P().Fill((byte)src[-1], 4);
        else
        {
            neighbours[1] = src[-stride];
            if (x == 0)
                neighbours[0] = neighbours[3] = neighbours[1];
            else
            {
                neighbours[0] = src[-stride - 1];
                neighbours[3] = src[-1];
            }
            if (hasRight != 0)
                neighbours[2] = src[-stride + 1];
            else
                neighbours[2] = neighbours[1];
        }

        sub = 0;
        if (x >= 2 && src[-2] == neighbours[3])
            sub = 1;
        if (y >= 2 && src[-2 * stride] == neighbours[1])
            sub |= 2;

        nlen = 1;
        refPix[0] = neighbours[0];
        for (i = 1; i < 4; i++)
        {
            for (j = 0; j < nlen; j++)
            {
                if (refPix[j] == neighbours[i])
                    break;
            }
            if (j == nlen)
                refPix[nlen++] = neighbours[i];
        }

        switch (nlen)
        {
            case 1:
                layer = 0;
                break;
            case 2:
                if (neighbours[1] == neighbours[0])
                {
                    if (neighbours[2] == neighbours[0])
                        layer = 1;
                    else if (neighbours[3] == neighbours[0])
                        layer = 2;
                    else
                        layer = 3;
                }
                else if (neighbours[2] == neighbours[0])
                {
                    if (neighbours[3] == neighbours[0])
                        layer = 4;
                    else
                        layer = 5;
                }
                else if (neighbours[3] == neighbours[0])
                    layer = 6;
                else
                    layer = 7;
                break;
            case 3:
                if (neighbours[1] == neighbours[0])
                    layer = 8;
                else if (neighbours[2] == neighbours[0])
                    layer = 9;
                else if (neighbours[3] == neighbours[0])
                    layer = 10;
                else if (neighbours[2] == neighbours[1])
                    layer = 11;
                else if (neighbours[1] == neighbours[3])
                    layer = 12;
                else
                    layer = 13;
                break;
            case 4:
                layer = 14;
                break;
        }

        pix = AcGetModelSym(acoder, pctx.SecModels[layer * 4 + sub]);
        if (pix < nlen)
            return refPix[pix];
        else
            return DecodePixel(acoder, pctx, refPix.P(), nlen, 1);
    }

    internal static int DecodeRegion(ArithCoder acoder, HPtr<byte> dst, HPtr<byte> rgbDst, int x, int y, int width, int height, int stride, int rgbStride, PixContext pctx, HPtr<uint> pal)
    {
        int i = 0, j = 0, p = 0;

        rgbStride = !rgbDst.IsNull ? rgbStride : 0;
        rgbDst = (!rgbDst.IsNull ? rgbDst + (x * 3 + y * rgbStride) : default);
        dst += x + y * stride;

        for (j = 0; j < height; j++)
        {
            for (i = 0; i < width; i++)
            {
                if (i == 0 && j == 0)
                    p = DecodePixel(acoder, pctx, default, 0, 0);
                else
                    p = DecodePixelInContext(acoder, pctx, dst + i, stride, i, j, width - i - 1);
                if (p < 0)
                    return p;
                dst[i] = (byte)p;

                if (!rgbDst.IsNull)
                {
                    rgbDst[i * 3 + 2] = (byte)pal[p];
                    rgbDst[i * 3 + 1] = (byte)(pal[p] >> 8);
                    rgbDst[i * 3] = (byte)(pal[p] >> 16);
                }
            }
            dst += stride;
            rgbDst = (rgbStride != 0 ? rgbDst + rgbStride : rgbDst);
        }

        return 0;
    }

    internal static void CopyRectangles(MSS12Context c, int x, int y, int width, int height)
    {
        int j = 0;

        if (!c.LastRgbPic.IsNull)
        {
            for (j = y; j < y + height; j++)
            {
                (c.RgbPic + (j * c.RgbStride + x * 3)).CopyFrom(c.LastRgbPic + (j * c.RgbStride + x * 3), width * 3);
                (c.PalPic + (j * c.PalStride + x)).CopyFrom(c.LastPalPic + (j * c.PalStride + x), width);
            }
        }
    }

    internal static int MotionCompensation(MSS12Context c, int x, int y, int width, int height)
    {
        if (x + c.MvX < 0 || x + c.MvX + width > c.Avctx.Width || y + c.MvY < 0 || y + c.MvY + height > c.Avctx.Height || c.RgbPic.IsNull)
            return -1;
        else
        {
            HPtr<byte> dst = c.PalPic + (x + y * c.PalStride);
            HPtr<byte> rgbDst = c.RgbPic + (x * 3 + y * c.RgbStride);
            HPtr<byte> src = default;
            HPtr<byte> rgbSrc = default;
            int j = 0;
            x += c.MvX;
            y += c.MvY;
            if (!c.LastRgbPic.IsNull)
            {
                src = c.LastPalPic + (x + y * c.PalStride);
                rgbSrc = c.LastRgbPic + (x * 3 + y * c.RgbStride);
            }
            else
            {
                src = c.PalPic + (x + y * c.PalStride);
                rgbSrc = c.RgbPic + (x * 3 + y * c.RgbStride);
            }
            for (j = 0; j < height; j++)
            {
                dst.CopyFrom(src, width);
                rgbDst.CopyFrom(rgbSrc, width * 3);
                dst += c.PalStride;
                src += c.PalStride;
                rgbDst += c.RgbStride;
                rgbSrc += c.RgbStride;
            }
        }
        return 0;
    }

    internal static int DecodeRegionMasked(MSS12Context c, ArithCoder acoder, HPtr<byte> dst, int stride, HPtr<byte> mask, int maskStride, int x, int y, int width, int height, PixContext pctx)
    {
        int i = 0, j = 0, p = 0;
        HPtr<byte> rgbDst = c.RgbPic + (x * 3 + y * c.RgbStride);

        dst += x + y * stride;
        mask += x + y * maskStride;

        for (j = 0; j < height; j++)
        {
            for (i = 0; i < width; i++)
            {
                if (mask[i] == 2)
                    CopyRectangles(c, x + i, y + j, 1, 1);
                else if (mask[i] == 4)
                {
                    if (MotionCompensation(c, x + i, y + j, 1, 1) != 0)
                        return -1;
                }
                else if (mask[i] != 128)
                {
                    if (i == 0 && j == 0)
                        p = DecodePixel(acoder, pctx, default, 0, 0);
                    else
                        p = DecodePixelInContext(acoder, pctx, dst + i, stride, i, j, width - i - 1);
                    if (p < 0)
                        return p;
                    dst[i] = (byte)p;
                    if (!c.RgbPic.IsNull)
                    {
                        rgbDst[i * 3 + 2] = (byte)c.Pal[p];
                        rgbDst[i * 3 + 1] = (byte)(c.Pal[p] >> 8);
                        rgbDst[i * 3] = (byte)(c.Pal[p] >> 16);
                    }
                }
            }
            dst += stride;
            mask += maskStride;
            rgbDst += c.RgbStride;
        }

        return 0;
    }

    internal static void SlicecontextInit(SliceContext sc, int version, int fullModelSyms)
    {
        ModelInit(sc.IntraRegion, 2, THRESH_ADAPTIVE);
        ModelInit(sc.InterRegion, 2, THRESH_ADAPTIVE);
        ModelInit(sc.SplitMode, 3, THRESH_HIGH);
        ModelInit(sc.EdgeMode, 2, THRESH_HIGH);
        ModelInit(sc.Pivot, 3, THRESH_LOW);

        PixctxInit(sc.IntraPixCtx, 8, fullModelSyms, 0);

        PixctxInit(sc.InterPixCtx, version != 0 ? 3 : 2, fullModelSyms, version != 0 ? 1 : 0);
    }

    internal static void Mss12SlicecontextReset(SliceContext sc)
    {
        ModelReset(sc.IntraRegion);
        ModelReset(sc.InterRegion);
        ModelReset(sc.SplitMode);
        ModelReset(sc.EdgeMode);
        ModelReset(sc.Pivot);
        PixctxReset(sc.IntraPixCtx);
        PixctxReset(sc.InterPixCtx);
    }

    internal static int DecodePivot(SliceContext sc, ArithCoder acoder, int @base)
    {
        int val = 0, inv = 0;

        inv = AcGetModelSym(acoder, sc.EdgeMode);
        val = AcGetModelSym(acoder, sc.Pivot) + 1;

        if (val > 2)
        {
            if ((@base + 1) / 2 - 2 <= 0)
                return -1;

            val = AcGetNumber(acoder, (@base + 1) / 2 - 2) + 3;
        }

        if ((uint)val >= (uint)@base)
            return -1;

        return inv != 0 ? @base - val : val;
    }

    internal static int DecodeRegionIntra(SliceContext sc, ArithCoder acoder, int x, int y, int width, int height)
    {
        MSS12Context c = sc.C;
        int mode = 0;

        mode = AcGetModelSym(acoder, sc.IntraRegion);

        if (mode == 0)
        {
            int i = 0, j = 0, pix = 0, rgbPix = 0;
            int stride = c.PalStride;
            int rgbStride = c.RgbStride;
            HPtr<byte> dst = c.PalPic + (x + y * stride);
            HPtr<byte> rgbDst = (!c.RgbPic.IsNull ? c.RgbPic + (x * 3 + y * rgbStride) : default);

            pix = DecodePixel(acoder, sc.IntraPixCtx, default, 0, 0);
            if (pix < 0)
                return pix;
            rgbPix = (int)c.Pal[pix];
            for (i = 0; i < height; i++, dst += stride)
            {
                dst.Fill((byte)pix, width);
                if (!rgbDst.IsNull)
                {
                    for (j = 0; j < width * 3; j += 3)
                    {
                        rgbDst[j + 2] = (byte)rgbPix;
                        rgbDst[j + 1] = (byte)(rgbPix >> 8);
                        rgbDst[j] = (byte)(rgbPix >> 16);
                    }
                    rgbDst += rgbStride;
                }
            }
        }
        else
            return DecodeRegion(acoder, c.PalPic, c.RgbPic, x, y, width, height, c.PalStride, c.RgbStride, sc.IntraPixCtx, c.Pal.H());

        return 0;
    }

    internal static int DecodeRegionInter(SliceContext sc, ArithCoder acoder, int x, int y, int width, int height)
    {
        MSS12Context c = sc.C;
        int mode = 0;

        mode = AcGetModelSym(acoder, sc.InterRegion);

        if (mode == 0)
        {
            mode = DecodePixel(acoder, sc.InterPixCtx, default, 0, 0);
            if (mode < 0)
                return mode;

            if (mode == 2)
                CopyRectangles(c, x, y, width, height);
            else if (mode == 4)
                return MotionCompensation(c, x, y, width, height);
            else if (mode != 128)
                return DecodeRegionIntra(sc, acoder, x, y, width, height);
        }
        else
        {
            if (DecodeRegion(acoder, c.Mask, default, x, y, width, height, c.MaskStride, 0, sc.InterPixCtx, c.Pal.H()) < 0)
                return -1;
            return DecodeRegionMasked(c, acoder, c.PalPic, c.PalStride, c.Mask, c.MaskStride, x, y, width, height, sc.IntraPixCtx);
        }

        return 0;
    }

    internal static int Mss12DecodeRect(SliceContext sc, ArithCoder acoder, int x, int y, int width, int height)
    {
        int mode = 0, pivot = 0;
        if (acoder.Overread > MAX_OVERREAD)
            return ErrInvalidData;

        mode = AcGetModelSym(acoder, sc.SplitMode);

        switch (mode)
        {
            case SPLIT_VERT:
                if ((pivot = DecodePivot(sc, acoder, height)) < 1)
                    return -1;
                if (Mss12DecodeRect(sc, acoder, x, y, width, pivot) != 0)
                    return -1;
                if (Mss12DecodeRect(sc, acoder, x, y + pivot, width, height - pivot) != 0)
                    return -1;
                break;
            case SPLIT_HOR:
                if ((pivot = DecodePivot(sc, acoder, width)) < 1)
                    return -1;
                if (Mss12DecodeRect(sc, acoder, x, y, pivot, height) != 0)
                    return -1;
                if (Mss12DecodeRect(sc, acoder, x + pivot, y, width - pivot, height) != 0)
                    return -1;
                break;
            case SPLIT_NONE:
                if (sc.C.Keyframe != 0)
                    return DecodeRegionIntra(sc, acoder, x, y, width, height);
                else
                    return DecodeRegionInter(sc, acoder, x, y, width, height);
            default:
                return -1;
        }

        return 0;
    }
}
