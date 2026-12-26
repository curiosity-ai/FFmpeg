// Port of libavcodec/vc1dec.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;
using static SharpFF.Codec.Vc1.Vc1Tables;

namespace SharpFF.Codec.Vc1;

internal static partial class Vc1Dec
{
    internal static int GetFpVal(BitCtx gb)
    {
        return (int)(GetBitsLong(gb, 30) - (uint)(1 << 29) << 1);
    }

    internal static void Vc1SpriteParseTransform(BitCtx gb, HPtr<int> c)
    {
        c[1] = c[3] = 0;

        switch (GetBits(gb, 2))
        {
            case 0u:
                c[0] = 1 << 16;
                c[2] = GetFpVal(gb);
                c[4] = 1 << 16;
                break;
            case 1u:
                c[0] = c[4] = GetFpVal(gb);
                c[2] = GetFpVal(gb);
                break;
            case 2u:
                c[0] = GetFpVal(gb);
                c[2] = GetFpVal(gb);
                c[4] = GetFpVal(gb);
                break;
            case 3u:
                c[0] = GetFpVal(gb);
                c[1] = GetFpVal(gb);
                c[2] = GetFpVal(gb);
                c[3] = GetFpVal(gb);
                c[4] = GetFpVal(gb);
                break;
        }
        c[5] = GetFpVal(gb);
        if (GetBits1(gb) != 0)
            c[6] = GetFpVal(gb);
        else
            c[6] = 1 << 16;
    }

    internal static int Vc1ParseSprites(VC1Context v, BitCtx gb, SpriteData sd)
    {
        AvCtx avctx = v.S.Avctx;
        int sprite = 0, i = 0;

        for (sprite = 0; sprite <= v.TwoSprites; sprite++)
        {
            Vc1SpriteParseTransform(gb, sd.Coefs.H(sprite * 7));
            for (i = 0; i < 7; i++)
            {
            }
        }

        SkipBits(gb, 2);
        if ((sd.EffectType = (int)GetBitsLong(gb, 30)) != 0)
        {
            switch (sd.EffectPcount1 = (int)GetBits(gb, 4))
            {
                case 7:
                    Vc1SpriteParseTransform(gb, sd.EffectParams1.H());
                    break;
                case 14:
                    Vc1SpriteParseTransform(gb, sd.EffectParams1.H());
                    Vc1SpriteParseTransform(gb, sd.EffectParams1.H(7));
                    break;
                default:
                    for (i = 0; i < sd.EffectPcount1; i++)
                        sd.EffectParams1[i] = GetFpVal(gb);
                    break;
            }
            if (sd.EffectType != 13 || sd.EffectParams1[0] != sd.Coefs[6])
            {
                // effect 13 is simple alpha blending and matches the opacity above
                for (i = 0; i < sd.EffectPcount1; i++)
                {
                }
            }

            sd.EffectPcount2 = (int)GetBits(gb, 16);
            if (sd.EffectPcount2 > 10)
                return ErrInvalidData;
            else if (sd.EffectPcount2 != 0)
            {
                i = -1;
                while (++i < sd.EffectPcount2)
                    sd.EffectParams2[i] = GetFpVal(gb);
            }
        }
        if ((sd.EffectFlag = (int)GetBits1(gb)) != 0)
        {
        }

        if (GetBitsCount(gb) >= gb.SizeInBits + (avctx.CodecId == AV_CODEC_ID_WMV3IMAGE ? 64 : 0))
            return ErrInvalidData;
        if (GetBitsCount(gb) < gb.SizeInBits - 8)
        {
        }

        return 0;
    }

    internal static void Vc1DrawSprites(VC1Context v, SpriteData sd)
    {
        int i = 0, plane = 0, row = 0, sprite = 0;
        Span<int> srCache = [-1, -1, -1, -1];
        HPtr<byte>[] srcH = new HPtr<byte>[4];
        Span<int> xoff = stackalloc int[2], xadv = stackalloc int[2], yoff = stackalloc int[2], yadv = stackalloc int[2];
        int alpha = 0;
        Span<int> ysub = stackalloc int[2];
        MpvCtx s = v.S;

        for (i = 0; i <= v.TwoSprites; i++)
        {
            xoff[i] = Clip(sd.Coefs[i * 7 + 2], 0, v.SpriteWidth - 1 << 16);
            xadv[i] = sd.Coefs[i * 7];
            if (xadv[i] != 1 << 16 || (v.SpriteWidth << 16) - (v.OutputWidth << 16) - xoff[i] != 0)
                xadv[i] = Clip(xadv[i], 0, ((v.SpriteWidth << 16) - xoff[i] - 1) / v.OutputWidth);

            yoff[i] = Clip(sd.Coefs[i * 7 + 5], 0, v.SpriteHeight - 1 << 16);
            yadv[i] = Clip(sd.Coefs[i * 7 + 4], 0, ((v.SpriteHeight << 16) - yoff[i]) / v.OutputHeight);
        }
        alpha = ClipUInt16(sd.Coefs[7 + 6]);

        for (plane = 0; plane < (false ? 1 : 3); plane++)
        {
            int width = v.OutputWidth >> (plane != 0 ? 1 : 0);

            for (row = 0; row < v.OutputHeight >> (plane != 0 ? 1 : 0); row++)
            {
                HPtr<byte> dst = v.SpriteOutputFrame!.Data[plane] + v.SpriteOutputFrame!.Linesize[plane] * row;

                for (sprite = 0; sprite <= v.TwoSprites; sprite++)
                {
                    HPtr<byte> iplane = s.CurPic.Data[plane];
                    int iline = s.CurPic.Linesize[plane];
                    int ycoord = yoff[sprite] + yadv[sprite] * row;
                    int yline = ycoord >> 16;
                    int nextLine = 0;
                    ysub[sprite] = ycoord & 65535;
                    if (sprite != 0)
                    {
                        iplane = s.LastPic.Data[plane];
                        iline = s.LastPic.Linesize[plane];
                    }
                    nextLine = Min(yline + 1, (v.SpriteHeight >> (plane != 0 ? 1 : 0)) - 1) * iline;
                    if ((xoff[sprite] & 65535) == 0 && xadv[sprite] == 1 << 16)
                    {
                        srcH[sprite * 2] = iplane + ((xoff[sprite] >> 16) + yline * iline);
                        if (ysub[sprite] != 0)
                            srcH[sprite * 2 + 1] = iplane + ((xoff[sprite] >> 16) + nextLine);
                    }
                    else
                    {
                        if (srCache[sprite * 2] != yline)
                        {
                            if (srCache[sprite * 2 + 1] == yline)
                            {
                                (v.SrRows[sprite * 2], v.SrRows[sprite * 2 + 1]) = (v.SrRows[sprite * 2 + 1], v.SrRows[sprite * 2]);
                                (srCache[sprite * 2], srCache[sprite * 2 + 1]) = (srCache[sprite * 2 + 1], srCache[sprite * 2]);
                            }
                            else
                            {
                                v.Vc1dsp.SpriteH(v.SrRows[sprite * 2], iplane + yline * iline, xoff[sprite], xadv[sprite], width);
                                srCache[sprite * 2] = yline;
                            }
                        }
                        if (ysub[sprite] != 0 && srCache[sprite * 2 + 1] != yline + 1)
                        {
                            v.Vc1dsp.SpriteH(v.SrRows[sprite * 2 + 1], iplane + nextLine, xoff[sprite], xadv[sprite], width);
                            srCache[sprite * 2 + 1] = yline + 1;
                        }
                        srcH[sprite * 2] = v.SrRows[sprite * 2];
                        srcH[sprite * 2 + 1] = v.SrRows[sprite * 2 + 1];
                    }
                }

                if (v.TwoSprites == 0)
                {
                    if (ysub[0] != 0)
                        v.Vc1dsp.SpriteVSingle(dst, srcH[0], srcH[1], ysub[0], width);
                    else
                        dst.CopyFrom(srcH[0], width);
                }
                else
                {
                    if (ysub[0] != 0 && ysub[1] != 0)
                        v.Vc1dsp.SpriteVDoubleTwoscale(dst, srcH[0], srcH[1], ysub[0], srcH[2], srcH[2 + 1], ysub[1], alpha, width);
                    else if (ysub[0] != 0)
                        v.Vc1dsp.SpriteVDoubleOnescale(dst, srcH[0], srcH[1], ysub[0], srcH[2], alpha, width);
                    else if (ysub[1] != 0)
                        v.Vc1dsp.SpriteVDoubleOnescale(dst, srcH[2], srcH[2 + 1], ysub[1], srcH[0], (1 << 16) - 1 - alpha, width);
                    else
                        v.Vc1dsp.SpriteVDoubleNoscale(dst, srcH[0], srcH[2], alpha, width);
                }
            }

            if (plane == 0)
            {
                for (i = 0; i <= v.TwoSprites; i++)
                {
                    xoff[i] >>= 1;
                    yoff[i] >>= 1;
                }
            }
        }
    }

    internal static void Vc1InitTransposedScantables(VC1Context v)
    {
        int i = 0;
        for (i = 0; i < 64; i++)
        {
            v.Zz8x8[i] = (byte)(Wmv1Scantable[i] >> 3 | (Wmv1Scantable[i] & 7) << 3);
            v.Zz8x8[64 + i] = (byte)(Wmv1Scantable[64 + i] >> 3 | (Wmv1Scantable[64 + i] & 7) << 3);
            v.Zz8x8[128 + i] = (byte)(Wmv1Scantable[128 + i] >> 3 | (Wmv1Scantable[128 + i] & 7) << 3);
            v.Zz8x8[192 + i] = (byte)(Wmv1Scantable[192 + i] >> 3 | (Wmv1Scantable[192 + i] & 7) << 3);
            v.Zzi8x8[i] = (byte)(Vc1AdvInterlaced8x8Zz[i] >> 3 | (Vc1AdvInterlaced8x8Zz[i] & 7) << 3);
        }
        v.LeftBlkSh = 0;
        v.TopBlkSh = 3;
    }
}
