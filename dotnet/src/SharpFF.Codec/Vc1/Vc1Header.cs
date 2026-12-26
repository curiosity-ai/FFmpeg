// Port of libavcodec/vc1.c (LGPL-2.1-or-later).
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
    /// <summary>
    /// Decode rows by checking if they are skipped @param plane Buffer to store decoded bits @param[in] width Width of this buffer
    /// @param[in] height Height of this buffer @param[in] stride of this buffer
    /// </summary>
    internal static void DecodeRowskip(HPtr<byte> plane, int width, int height, int stride, BitCtx gb)
    {
        int x = 0, y = 0;

        for (y = 0; y < height; y++)
        {
            if (GetBits1(gb) == 0)    // rowskip
                plane.Clear(width);
            else
            {
                for (x = 0; x < width; x++)
                    plane[x] = (byte)GetBits1(gb);
            }
            plane += stride;
        }
    }

    /// <summary>
    /// Decode columns by checking if they are skipped @param plane Buffer to store decoded bits @param[in] width Width of this buffer
    /// @param[in] height Height of this buffer @param[in] stride of this buffer @todo FIXME: Optimize
    /// </summary>
    internal static void DecodeColskip(HPtr<byte> plane, int width, int height, int stride, BitCtx gb)
    {
        int x = 0, y = 0;

        for (x = 0; x < width; x++)
        {
            if (GetBits1(gb) == 0)    // colskip
            {
                for (y = 0; y < height; y++)
                    plane[y * stride] = 0;
            }
            else
            {
                for (y = 0; y < height; y++)
                    plane[y * stride] = (byte)GetBits1(gb);
            }
            plane++;
        }
    }

    /// <summary>
    /// Decode a bitplane's bits @param data bitplane where to store the decode bits @param[out] raw_flag pointer to the flag
    /// indicating that this bitplane is not coded explicitly @param v VC-1 context for bit reading and logging @return Status @todo
    /// FIXME: Optimize
    /// </summary>
    internal static int BitplaneDecoding(HPtr<byte> data, Ptr<int> rawFlag, VC1Context v)
    {
        BitCtx gb = v.Gb;

        int imode = 0, x = 0, y = 0, code = 0, offset = 0;
        byte invert = 0;
        HPtr<byte> planep = data;
        int width = 0, height = 0, stride = 0;

        width = v.S.MbWidth;
        height = v.S.MbHeight >> v.FieldMode;
        stride = v.S.MbStride;
        invert = (byte)GetBits1(gb);
        imode = GetVlc2(gb, Vc1ImodeVlc, 4, 1);

        rawFlag[0] = 0;
        switch (imode)
        {
            // Data is actually read in the MB layer (same for all tests == "raw")
            case IMODE_RAW:
                rawFlag[0] = 1;    // invert ignored
                return invert;
            case IMODE_DIFF2:
            case IMODE_NORM2:
                if ((height * width & 1) != 0)
                {
                    planep.Next() = (byte)GetBits1(gb);
                    y = offset = 1;
                    if (offset == width)
                    {
                        offset = 0;
                        planep += stride - width;
                    }
                }
                else
                    y = offset = 0;
                // decode bitplane as one long line
                for (; y < height * width; y += 2)
                {
                    code = GetVlc2(gb, Vc1Norm2Vlc, 3, 1);
                    planep.Next() = (byte)(code & 1);
                    offset++;
                    if (offset == width)
                    {
                        offset = 0;
                        planep += stride - width;
                    }
                    planep.Next() = (byte)(code >> 1);
                    offset++;
                    if (offset == width)
                    {
                        offset = 0;
                        planep += stride - width;
                    }
                }
                break;
            case IMODE_DIFF6:
            case IMODE_NORM6:
                if (height % 3 == 0 && width % 3 != 0)    // use 2x3 decoding
                {
                    for (y = 0; y < height; y += 3)
                    {
                        for (x = width & 1; x < width; x += 2)
                        {
                            code = GetVlc2(gb, Vc1Norm6Vlc, 9, 2);
                            if (code < 0)
                                return -1;
                            planep[x + 0] = (byte)(code >> 0 & 1);
                            planep[x + 1] = (byte)(code >> 1 & 1);
                            planep[x + 0 + stride] = (byte)(code >> 2 & 1);
                            planep[x + 1 + stride] = (byte)(code >> 3 & 1);
                            planep[x + 0 + stride * 2] = (byte)(code >> 4 & 1);
                            planep[x + 1 + stride * 2] = (byte)(code >> 5 & 1);
                        }
                        planep += stride * 3;
                    }
                    if ((width & 1) != 0)
                        DecodeColskip(data, 1, height, stride, v.Gb);
                }
                else
                {
                    planep += (height & 1) * stride;
                    for (y = height & 1; y < height; y += 2)
                    {
                        for (x = width % 3; x < width; x += 3)
                        {
                            code = GetVlc2(gb, Vc1Norm6Vlc, 9, 2);
                            if (code < 0)
                                return -1;
                            planep[x + 0] = (byte)(code >> 0 & 1);
                            planep[x + 1] = (byte)(code >> 1 & 1);
                            planep[x + 2] = (byte)(code >> 2 & 1);
                            planep[x + 0 + stride] = (byte)(code >> 3 & 1);
                            planep[x + 1 + stride] = (byte)(code >> 4 & 1);
                            planep[x + 2 + stride] = (byte)(code >> 5 & 1);
                        }
                        planep += stride * 2;
                    }
                    x = width % 3;
                    if (x != 0)
                        DecodeColskip(data, x, height, stride, v.Gb);
                    if ((height & 1) != 0)
                        DecodeRowskip(data + x, width - x, 1, stride, v.Gb);
                }
                break;
            case IMODE_ROWSKIP:
                DecodeRowskip(data, width, height, stride, v.Gb);
                break;
            case IMODE_COLSKIP:
                DecodeColskip(data, width, height, stride, v.Gb);
                break;
            default:
                break;
        }

        // Applying diff operator
        if (imode == IMODE_DIFF2 || imode == IMODE_DIFF6)
        {
            planep = data;
            planep[0] ^= (byte)invert;
            for (x = 1; x < width; x++)
                planep[x] ^= (byte)planep[x - 1];
            for (y = 1; y < height; y++)
            {
                planep += stride;
                planep[0] ^= (byte)planep[-stride];
                for (x = 1; x < width; x++)
                {
                    if (planep[x - 1] != planep[x - stride])
                        planep[x] ^= (byte)invert;
                    else
                        planep[x] ^= (byte)planep[x - 1];
                }
            }
        }
        else if (invert != 0)
        {
            planep = data;
            for (x = 0; x < stride * height; x++)
            {
                planep[x] = (byte)(planep[x] == 0 ? 1 : 0);    // FIXME stride
            }
        }
        return (imode << 1) + invert;
    }

    /// <summary>VOP Dquant decoding @param v VC-1 Context</summary>
    internal static int VopDquantDecoding(VC1Context v)
    {
        BitCtx gb = v.Gb;
        int pqdiff = 0;

        // variable size
        if (v.Dquant != 2)
        {
            v.Dquantfrm = (byte)GetBits1(gb);
            if (v.Dquantfrm == 0)
                return 0;

            v.Dqprofile = (byte)GetBits(gb, 2);
            switch (v.Dqprofile)
            {
                case DQPROFILE_SINGLE_EDGE:
                case DQPROFILE_DOUBLE_EDGES:
                    v.Dqsbedge = (byte)GetBits(gb, 2);
                    break;
                case DQPROFILE_ALL_MBS:
                    v.Dqbilevel = (byte)GetBits1(gb);
                    if (v.Dqbilevel == 0)
                    {
                        v.Halfpq = 0;
                        return 0;
                    }
                    break;
                default:
                    break;    // Forbidden ?
            }
        }

        pqdiff = (int)GetBits(gb, 3);
        if (pqdiff == 7)
            v.Altpq = (byte)GetBits(gb, 5);
        else
            v.Altpq = (byte)(v.Pq + pqdiff + 1);

        return 0;
    }

    /// <summary>
    /// Decode Simple/Main Profiles sequence header @see Figure 7-8, p16-17 @param avctx Codec context @param gb GetBit context
    /// initialized from Codec context extra_data @return Status
    /// </summary>
    internal static int Vc1DecodeSequenceHeader(AvCtx avctx, VC1Context v, BitCtx gb)
    {
        v.Profile = (int)GetBits(gb, 2);

        if (v.Profile == PROFILE_ADVANCED)
        {
            v.Zz8x4 = Vc1AdvProgressive8x4Zz.H();
            v.Zz4x8 = Vc1AdvProgressive4x8Zz.H();
            return DecodeSequenceHeaderAdv(v, gb);
        }
        else
        {
            v.Chromaformat = 1;
            v.Zz8x4 = Wmv2ScantableA.H();
            v.Zz4x8 = Wmv2ScantableB.H();
            v.ResY411 = (int)GetBits1(gb);
            v.ResSprite = (int)GetBits1(gb);
            if (v.ResY411 != 0)
                return -1;
        }

        // (fps-2)/4 (->30)
        v.FrmrtqPostproc = (int)GetBits(gb, 3);    // common
        // (bitrate-32kbps)/64kbps
        v.BitrtqPostproc = (int)GetBits(gb, 5);    // common
        v.LoopFilter = (int)GetBits1(gb);    // common
        if (v.S.Avctx.SkipLoopFilter >= AVDISCARD_ALL)
            v.LoopFilter = 0;

        v.ResX8 = (int)GetBits1(gb);    // reserved
        v.Multires = (int)GetBits1(gb);
        v.ResFasttx = (int)GetBits1(gb);

        v.Fastuvmc = (int)GetBits1(gb);    // common
        if (v.Profile == 0 && v.Fastuvmc == 0)
            return -1;
        v.ExtendedMv = (int)GetBits1(gb);    // common
        if (v.Profile == 0 && v.ExtendedMv != 0)
            return -1;
        v.Dquant = (int)GetBits(gb, 2);    // common
        v.Vstransform = (int)GetBits1(gb);    // common

        v.ResTranstab = (int)GetBits1(gb);
        if (v.ResTranstab != 0)
            return -1;

        v.Overlap = (int)GetBits1(gb);    // common

        v.ResyncMarker = (int)GetBits1(gb);
        v.Rangered = (int)GetBits1(gb);

        v.MaxBFrames = avctx.MaxBFrames = (int)GetBits(gb, 3);    // common
        v.QuantizerMode = (int)GetBits(gb, 2);    // common

        v.Finterpflag = (int)GetBits1(gb);    // common

        if (v.ResSprite != 0)
        {
            int w = (int)GetBits(gb, 11);
            int h = (int)GetBits(gb, 11);
            int ret = SetDimensions(v.S.Avctx, w, h);
            if (ret < 0)
                return ret;
            SkipBits(gb, 5);    // frame rate
            v.ResX8 = (int)GetBits1(gb);
            if (GetBits1(gb) != 0)    // something to do with DC VLC selection
                return -1;
            SkipBits(gb, 3);    // slice code
            v.ResRtmFlag = 0;
        }
        else
        {
            v.ResRtmFlag = (int)GetBits1(gb);    // reserved
        }
        // TODO: figure out what they mean (always 0x402F)
        if (v.ResFasttx == 0)
            SkipBits(gb, 16);
        return 0;
    }

    internal static int DecodeSequenceHeaderAdv(VC1Context v, BitCtx gb)
    {
        v.ResRtmFlag = 1;
        v.Level = (int)GetBits(gb, 3);
        v.Chromaformat = (int)GetBits(gb, 2);
        if (v.Chromaformat != 1)
            return -1;

        // (fps-2)/4 (->30)
        v.FrmrtqPostproc = (int)GetBits(gb, 3);    // common
        // (bitrate-32kbps)/64kbps
        v.BitrtqPostproc = (int)GetBits(gb, 5);    // common
        v.Postprocflag = (int)GetBits1(gb);    // common

        v.MaxCodedWidth = (int)(GetBits(gb, 12) + 1u << 1);
        v.MaxCodedHeight = (int)(GetBits(gb, 12) + 1u << 1);
        v.Broadcast = (int)GetBits1(gb);
        v.Interlace = (int)GetBits1(gb);
        v.Tfcntrflag = (int)GetBits1(gb);
        v.Finterpflag = (int)GetBits1(gb);
        SkipBits1(gb);    // reserved

        v.Psf = (int)GetBits1(gb);
        if (v.Psf != 0)    // PsF, 6.1.13
            return -1;
        v.MaxBFrames = v.S.Avctx.MaxBFrames = 7;
        if (GetBits1(gb) != 0)    // Display Info - decoding is not affected by it
        {
            int w = 0, h = 0, ar = 0;
            w = (int)(GetBits(gb, 14) + 1u);
            h = (int)(GetBits(gb, 14) + 1u);
            if (GetBits1(gb) != 0)
                ar = (int)GetBits(gb, 4);
            if (ar != 0 && ar < 14)
                v.S.Avctx.SampleAspectRatio = Vc1PixelAspect[ar];
            else if (ar == 15)
            {
                w = (int)(GetBits(gb, 8) + 1u);
                h = (int)(GetBits(gb, 8) + 1u);
                v.S.Avctx.SampleAspectRatio = new AvRational { Num = w, Den = h };
            }
            else
            {
                if (v.S.Avctx.Width > v.MaxCodedWidth || v.S.Avctx.Height > v.MaxCodedHeight)
                {
                }
                else
                    AvReduce(new Ptr<int>(ref v.S.Avctx.SampleAspectRatio.Num), new Ptr<int>(ref v.S.Avctx.SampleAspectRatio.Den), (long)(v.S.Avctx.Height * w), (long)(v.S.Avctx.Width * h), (long)(1 << 30));
            }
            SetSar(v.S.Avctx, v.S.Avctx.SampleAspectRatio);

            if (GetBits1(gb) != 0)    // framerate stuff
            {
                if (GetBits1(gb) != 0)
                {
                    v.S.Avctx.Framerate.Den = 32;
                    v.S.Avctx.Framerate.Num = (int)(GetBits(gb, 16) + 1u);
                }
                else
                {
                    int nr = 0, dr = 0;
                    nr = (int)GetBits(gb, 8);
                    dr = (int)GetBits(gb, 4);
                    if (nr > 0 && nr < 8 && dr > 0 && dr < 3)
                    {
                        v.S.Avctx.Framerate.Den = Vc1FpsDr[dr - 1];
                        v.S.Avctx.Framerate.Num = Vc1FpsNr[nr - 1] * 1000;
                    }
                }
            }

            if (GetBits1(gb) != 0)
            {
                v.ColorPrim = (int)GetBits(gb, 8);
                v.TransferChar = (int)GetBits(gb, 8);
                v.MatrixCoef = (int)GetBits(gb, 8);
            }
        }

        v.HrdParamFlag = (int)GetBits1(gb);
        if (v.HrdParamFlag != 0)
        {
            int i = 0;
            v.HrdNumLeakyBuckets = (int)GetBits(gb, 5);
            SkipBits(gb, 4);    // bitrate exponent
            SkipBits(gb, 4);    // buffer size exponent
            for (i = 0; i < v.HrdNumLeakyBuckets; i++)
            {
                SkipBits(gb, 16);    // hrd_rate[n]
                SkipBits(gb, 16);    // hrd_buffer[n]
            }
        }
        return 0;
    }

    internal static int Vc1DecodeEntryPoint(AvCtx avctx, VC1Context v, BitCtx gb)
    {
        int i = 0;
        int w = 0, h = 0;
        int ret = 0;

        v.BrokenLink = (byte)GetBits1(gb);
        v.ClosedEntry = (byte)GetBits1(gb);
        v.Panscanflag = (int)GetBits1(gb);
        v.RefdistFlag = (int)GetBits1(gb);
        v.LoopFilter = (int)GetBits1(gb);
        if (v.S.Avctx.SkipLoopFilter >= AVDISCARD_ALL)
            v.LoopFilter = 0;
        v.Fastuvmc = (int)GetBits1(gb);
        v.ExtendedMv = (int)GetBits1(gb);
        v.Dquant = (int)GetBits(gb, 2);
        v.Vstransform = (int)GetBits1(gb);
        v.Overlap = (int)GetBits1(gb);
        v.QuantizerMode = (int)GetBits(gb, 2);

        if (v.HrdParamFlag != 0)
        {
            for (i = 0; i < v.HrdNumLeakyBuckets; i++)
            {
                SkipBits(gb, 8);    // hrd_full[n]
            }
        }

        if (GetBits1(gb) != 0)
        {
            w = (int)(GetBits(gb, 12) + 1u << 1);
            h = (int)(GetBits(gb, 12) + 1u << 1);
        }
        else
        {
            w = v.MaxCodedWidth;
            h = v.MaxCodedHeight;
        }
        if ((ret = SetDimensions(avctx, w, h)) < 0)
            return ret;

        if (v.ExtendedMv != 0)
            v.ExtendedDmv = (int)GetBits1(gb);
        if ((v.RangeMapyFlag = (byte)GetBits1(gb)) != 0)
            v.RangeMapy = (byte)GetBits(gb, 3);
        if ((v.RangeMapuvFlag = (byte)GetBits1(gb)) != 0)
            v.RangeMapuv = (byte)GetBits(gb, 3);

        return 0;
    }

    internal static void RotateLuts(VC1Context v)
    {
        if (v.S.PictType == AV_PICTURE_TYPE_BI || v.S.PictType == AV_PICTURE_TYPE_B)
        {
            v.CurrUseIc = v.AuxUseIc.H();
            v.CurrLuty = v.AuxLuty.H();
            v.CurrLutuv = v.AuxLutuv.H();
        }
        else
        {
            {
                int tmp = 0;
                new Ptr<int>(ref tmp).CopyFrom(v.LastUseIc.H(), 1);
                v.LastUseIc.H().CopyFrom(v.NextUseIc.H(), 1);
                v.NextUseIc.H().CopyFrom(new Ptr<int>(ref tmp), 1);
                v.CurrUseIc = v.NextUseIc.H();
            }
            {
                Span<byte> tmp = stackalloc byte[512];
                tmp.P().CopyFrom(v.LastLuty.H(), 512);
                v.LastLuty.H().CopyFrom(v.NextLuty.H(), 512);
                v.NextLuty.H().CopyFrom(tmp.P(), 512);
                v.CurrLuty = v.NextLuty.H();
            }
            {
                Span<byte> tmp = stackalloc byte[512];
                tmp.P().CopyFrom(v.LastLutuv.H(), 512);
                v.LastLutuv.H().CopyFrom(v.NextLutuv.H(), 512);
                v.NextLutuv.H().CopyFrom(tmp.P(), 512);
                v.CurrLutuv = v.NextLutuv.H();
            }
        }

        {
            int scale = 0, shift = 0, i = 0;
            {
                scale = 32 + 32;
                shift = 0 << 6;
            }
            for (i = 0; i < 256; i++)
            {
                int iy = i;
                int iu = i;
                v.CurrLuty[i] = ClipUInt8(scale * iy + shift + 32 >> 6);
                v.CurrLutuv[i] = ClipUInt8(scale * (iu - 128) + 128 * 64 + 32 >> 6);
            }
        }
        {
            int scale = 0, shift = 0, i = 0;
            {
                scale = 32 + 32;
                shift = 0 << 6;
            }
            for (i = 0; i < 256; i++)
            {
                int iy = i;
                int iu = i;
                v.CurrLuty[256 + i] = ClipUInt8(scale * iy + shift + 32 >> 6);
                v.CurrLutuv[256 + i] = ClipUInt8(scale * (iu - 128) + 128 * 64 + 32 >> 6);
            }
        }
        v.CurrUseIc[0] = 0;
    }

    internal static int ReadBfraction(VC1Context v, BitCtx gb)
    {
        int bfractionLutIndex = (int)GetBits(gb, 3);

        if (bfractionLutIndex == 7)
            bfractionLutIndex = (int)(7u + GetBits(gb, 4));

        if (bfractionLutIndex == 21)
            return ErrInvalidData;
        v.BfractionLutIndex = (byte)bfractionLutIndex;
        v.Bfraction = Vc1BfractionLut[v.BfractionLutIndex];
        return 0;
    }

    internal static int Vc1ParseFrameHeader(VC1Context v, BitCtx gb)
    {
        int pqindex = 0, lowquant = 0, status = 0;

        v.FieldMode = 0;
        v.Fcm = PROGRESSIVE;
        if (v.Finterpflag != 0)
            v.Interpfrm = (byte)GetBits1(gb);
        if (v.S.Avctx.CodecId == AV_CODEC_ID_MSS2)
            v.Respic = (byte)(v.Rangered = v.Multires = GetBits(gb, 2) == 1u ? 1 : 0);
        else
        {
            SkipBits(gb, 2);    // framecnt unused
        }
        v.Rangeredfrm = 0;
        if (v.Rangered != 0)
            v.Rangeredfrm = (byte)GetBits1(gb);
        if (GetBits1(gb) != 0)
            v.S.PictType = AV_PICTURE_TYPE_P;
        else
        {
            if (v.S.Avctx.MaxBFrames != 0 && GetBits1(gb) == 0)
                v.S.PictType = AV_PICTURE_TYPE_B;
            else
                v.S.PictType = AV_PICTURE_TYPE_I;
        }

        v.BiType = 0;
        if (v.S.PictType == AV_PICTURE_TYPE_B)
        {
            if (ReadBfraction(v, gb) < 0)
                return ErrInvalidData;
            if (v.Bfraction == 0)
                v.S.PictType = AV_PICTURE_TYPE_BI;
        }
        if (v.S.PictType == AV_PICTURE_TYPE_I || v.S.PictType == AV_PICTURE_TYPE_BI)
        {
            SkipBits(gb, 7);    // skip buffer fullness
        }

        if (v.ParseOnly != 0)
            return 0;

        // calculate RND
        if (v.S.PictType == AV_PICTURE_TYPE_I || v.S.PictType == AV_PICTURE_TYPE_BI)
            v.Rnd = 1;
        if (v.S.PictType == AV_PICTURE_TYPE_P)
            v.Rnd ^= 1;

        if (GetBitsLeft(gb) < 5)
            return ErrInvalidData;
        // Quantizer stuff
        pqindex = (int)GetBits(gb, 5);
        if (pqindex == 0)
            return -1;
        if (v.QuantizerMode == QUANT_FRAME_IMPLICIT)
            v.Pq = Vc1PquantTable[pqindex];
        else
            v.Pq = Vc1PquantTable[32 + pqindex];
        v.Pqindex = pqindex;
        if (pqindex < 9)
            v.Halfpq = (byte)GetBits1(gb);
        else
            v.Halfpq = 0;
        switch (v.QuantizerMode)
        {
            case QUANT_FRAME_IMPLICIT:
                v.Pquantizer = (byte)(pqindex < 9 ? 1 : 0);
                break;
            case QUANT_NON_UNIFORM:
                v.Pquantizer = 0;
                break;
            case QUANT_FRAME_EXPLICIT:
                v.Pquantizer = (byte)GetBits1(gb);
                break;
            default:
                v.Pquantizer = 1;
                break;
        }
        v.Dquantfrm = 0;
        if (v.ExtendedMv == 1)
            v.Mvrange = (byte)GetUnary(gb, 0, 3);
        v.KX = v.Mvrange + 9 + (v.Mvrange >> 1);    // k_x can be 9 10 12 13
        v.KY = v.Mvrange + 8;    // k_y can be 8 9 10 11
        v.RangeX = 1 << v.KX - 1;
        v.RangeY = 1 << v.KY - 1;
        if (v.Multires != 0 && v.S.PictType != AV_PICTURE_TYPE_B)
            v.Respic = (byte)GetBits(gb, 2);

        if (v.ResX8 != 0 && (v.S.PictType == AV_PICTURE_TYPE_I || v.S.PictType == AV_PICTURE_TYPE_BI))
            v.X8Type = (int)GetBits1(gb);
        else
            v.X8Type = 0;

        if (v.FirstPicHeaderFlag != 0)
            RotateLuts(v);

        switch ((uint)v.S.PictType)
        {
            case (uint)AV_PICTURE_TYPE_P:
                v.TtIndex = (v.Pq > 4 ? 1 : 0) + (v.Pq > 12 ? 1 : 0);

                lowquant = v.Pq > 12 ? 0 : 1;
                v.MvMode = Vc1MvPmodeTable[lowquant * 5 + GetUnary(gb, 1, 4)];
                if (v.MvMode == MV_PMODE_INTENSITY_COMP)
                {
                    v.MvMode2 = Vc1MvPmodeTable2[lowquant * 4 + GetUnary(gb, 1, 3)];
                    v.Lumscale = (byte)GetBits(gb, 6);
                    v.Lumshift = (byte)GetBits(gb, 6);
                    v.LastUseIc[0] = 1;
                    // fill lookup tables for intensity compensation
                    {
                        int scale = 0, shift = 0, i = 0;
                        if (v.Lumscale == 0)
                        {
                            scale = -64;
                            shift = (255 - v.Lumshift * 2) * 64;
                            if (v.Lumshift > 31)
                                shift += 128 << 6;
                        }
                        else
                        {
                            scale = v.Lumscale + 32;
                            if (v.Lumshift > 31)
                                shift = (v.Lumshift - 64) * 64;
                            else
                                shift = v.Lumshift << 6;
                        }
                        for (i = 0; i < 256; i++)
                        {
                            int iy = v.LastLuty[i];
                            int iu = v.LastLutuv[i];
                            v.LastLuty[i] = ClipUInt8(scale * iy + shift + 32 >> 6);
                            v.LastLutuv[i] = ClipUInt8(scale * (iu - 128) + 128 * 64 + 32 >> 6);
                        }
                    }
                    {
                        int scale = 0, shift = 0, i = 0;
                        if (v.Lumscale == 0)
                        {
                            scale = -64;
                            shift = (255 - v.Lumshift * 2) * 64;
                            if (v.Lumshift > 31)
                                shift += 128 << 6;
                        }
                        else
                        {
                            scale = v.Lumscale + 32;
                            if (v.Lumshift > 31)
                                shift = (v.Lumshift - 64) * 64;
                            else
                                shift = v.Lumshift << 6;
                        }
                        for (i = 0; i < 256; i++)
                        {
                            int iy = v.LastLuty[256 + i];
                            int iu = v.LastLutuv[256 + i];
                            v.LastLuty[256 + i] = ClipUInt8(scale * iy + shift + 32 >> 6);
                            v.LastLutuv[256 + i] = ClipUInt8(scale * (iu - 128) + 128 * 64 + 32 >> 6);
                        }
                    }
                }
                if (v.MvMode == MV_PMODE_INTENSITY_COMP)
                {
                    v.S.QuarterSample = v.MvMode2 != MV_PMODE_1MV_HPEL && v.MvMode2 != MV_PMODE_1MV_HPEL_BILIN ? 1 : 0;
                    v.S.Mspel = v.MvMode2 != MV_PMODE_1MV_HPEL_BILIN ? 1 : 0;
                }
                else
                {
                    v.S.QuarterSample = v.MvMode != MV_PMODE_1MV_HPEL && v.MvMode != MV_PMODE_1MV_HPEL_BILIN ? 1 : 0;
                    v.S.Mspel = v.MvMode != MV_PMODE_1MV_HPEL_BILIN ? 1 : 0;
                }

                if ((v.MvMode == MV_PMODE_INTENSITY_COMP && v.MvMode2 == MV_PMODE_MIXED_MV) || v.MvMode == MV_PMODE_MIXED_MV)
                {
                    status = BitplaneDecoding(v.MvTypeMbPlane, new Ptr<int>(ref v.MvTypeIsRaw), v);
                    if (status < 0)
                        return -1;
                }
                else
                {
                    v.MvTypeIsRaw = 0;
                    v.MvTypeMbPlane.Clear(v.S.MbStride * v.S.MbHeight);
                }
                status = BitplaneDecoding(v.S.MbskipTable, new Ptr<int>(ref v.SkipIsRaw), v);
                if (status < 0)
                    return -1;

                if (GetBitsLeft(gb) < 4)
                    return ErrInvalidData;

                // Hopefully this is correct for P-frames
                v.MvTableIndex = (int)GetBits(gb, 2);    // but using ff_vc1_ tables
                v.Cbptab = (int)GetBits(gb, 2);
                v.CbpcyVlc = Vc1CbpcyPVlc[v.Cbptab];

                if (v.Dquant != 0)
                    VopDquantDecoding(v);

                if (v.Vstransform != 0)
                {
                    v.Ttmbf = (byte)GetBits1(gb);
                    if (v.Ttmbf != 0)
                        v.Ttfrm = Vc1TtfrmToTt[(int)GetBits(gb, 2)];
                    else
                    {
                        v.Ttfrm = 0;    // FIXME Is that so ?
                    }
                }
                else
                {
                    v.Ttmbf = 1;
                    v.Ttfrm = TT_8X8;
                }
                break;
            case (uint)AV_PICTURE_TYPE_B:
                v.TtIndex = (v.Pq > 4 ? 1 : 0) + (v.Pq > 12 ? 1 : 0);

                v.MvMode = (byte)(GetBits1(gb) != 0 ? MV_PMODE_1MV : MV_PMODE_1MV_HPEL_BILIN);
                v.S.QuarterSample = v.MvMode == MV_PMODE_1MV ? 1 : 0;
                v.S.Mspel = v.S.QuarterSample;

                status = BitplaneDecoding(v.DirectMbPlane, new Ptr<int>(ref v.DmbIsRaw), v);
                if (status < 0)
                    return -1;
                status = BitplaneDecoding(v.S.MbskipTable, new Ptr<int>(ref v.SkipIsRaw), v);
                if (status < 0)
                    return -1;

                v.MvTableIndex = (int)GetBits(gb, 2);
                v.Cbptab = (int)GetBits(gb, 2);
                v.CbpcyVlc = Vc1CbpcyPVlc[v.Cbptab];

                if (v.Dquant != 0)
                    VopDquantDecoding(v);

                if (v.Vstransform != 0)
                {
                    v.Ttmbf = (byte)GetBits1(gb);
                    if (v.Ttmbf != 0)
                        v.Ttfrm = Vc1TtfrmToTt[(int)GetBits(gb, 2)];
                    else
                        v.Ttfrm = 0;
                }
                else
                {
                    v.Ttmbf = 1;
                    v.Ttfrm = TT_8X8;
                }
                break;
        }

        if (v.X8Type == 0)
        {
            // AC Syntax
            v.CAcTableIndex = Decode012(gb);
            if (v.S.PictType == AV_PICTURE_TYPE_I || v.S.PictType == AV_PICTURE_TYPE_BI)
                v.YAcTableIndex = Decode012(gb);
            // DC Syntax
            v.DcTableIndex = (int)GetBits1(gb);
        }

        if (v.S.PictType == AV_PICTURE_TYPE_BI)
        {
            v.S.PictType = AV_PICTURE_TYPE_B;
            v.BiType = 1;
        }
        return 0;
    }

    internal static int Vc1ParseFrameHeaderAdv(VC1Context v, BitCtx gb)
    {
        int pqindex = 0, lowquant = 0;
        int status = 0;
        int fieldMode = 0, fcm = 0;

        v.Numref = 0;
        v.PFrameSkipped = 0;
        if (v.SecondField != 0)
        {
            if (v.Fcm != ILACE_FIELD || v.FieldMode != 1)
                return -1;
            if ((v.Fptype & 4) != 0)
                v.S.PictType = (v.Fptype & 1) != 0 ? AV_PICTURE_TYPE_BI : AV_PICTURE_TYPE_B;
            else
                v.S.PictType = (v.Fptype & 1) != 0 ? AV_PICTURE_TYPE_P : AV_PICTURE_TYPE_I;
            v.S.CurPic.Ptr.F.PictType = v.S.PictType;
            if (v.PicHeaderFlag == 0)
                goto parseCommonInfo;
        }

        fieldMode = 0;
        if (v.Interlace != 0)
        {
            fcm = Decode012(gb);
            if (fcm != 0)
            {
                if (fcm == ILACE_FIELD)
                    fieldMode = 1;
            }
        }
        else
            fcm = PROGRESSIVE;
        if (v.FirstPicHeaderFlag == 0 && v.FieldMode != fieldMode)
            return ErrInvalidData;
        v.FieldMode = fieldMode;
        v.Fcm = fcm;

        if (v.FieldMode != 0)
        {
            v.S.MbHeight = Align(v.S.Height + 15 >> 4, 2);
            v.Fptype = (int)GetBits(gb, 3);
            if ((v.Fptype & 4) != 0)    // B-picture
                v.S.PictType = (v.Fptype & 2) != 0 ? AV_PICTURE_TYPE_BI : AV_PICTURE_TYPE_B;
            else
                v.S.PictType = (v.Fptype & 2) != 0 ? AV_PICTURE_TYPE_P : AV_PICTURE_TYPE_I;
        }
        else
        {
            v.S.MbHeight = v.S.Height + 15 >> 4;
            switch (GetUnary(gb, 0, 4))
            {
                case 0:
                    v.S.PictType = AV_PICTURE_TYPE_P;
                    break;
                case 1:
                    v.S.PictType = AV_PICTURE_TYPE_B;
                    break;
                case 2:
                    v.S.PictType = AV_PICTURE_TYPE_I;
                    break;
                case 3:
                    v.S.PictType = AV_PICTURE_TYPE_BI;
                    break;
                case 4:
                    v.S.PictType = AV_PICTURE_TYPE_P;    // skipped pic
                    v.PFrameSkipped = 1;
                    break;
            }
        }
        if (v.Tfcntrflag != 0)
            SkipBits(gb, 8);
        if (v.Broadcast != 0)
        {
            if (v.Interlace == 0 || v.Psf != 0)
                v.Rptfrm = (byte)GetBits(gb, 2);
            else
            {
                v.Tff = (byte)GetBits1(gb);
                v.Rff = (byte)GetBits1(gb);
            }
        }
        else
            v.Tff = 1;
        // ...
        if (v.PFrameSkipped != 0)
            return 0;
        v.Rnd = (int)GetBits1(gb);
        if (v.Interlace != 0)
            v.Uvsamp = (byte)GetBits1(gb);
        if (v.FieldMode != 0)
        {
            if (v.RefdistFlag == 0)
                v.Refdist = 0;
            else if (v.S.PictType != AV_PICTURE_TYPE_B && v.S.PictType != AV_PICTURE_TYPE_BI)
            {
                v.Refdist = (int)GetBits(gb, 2);
                if (v.Refdist == 3)
                    v.Refdist += GetUnary(gb, 0, 14);
                if (v.Refdist > 16)
                    return ErrInvalidData;
            }
            if (v.S.PictType == AV_PICTURE_TYPE_B || v.S.PictType == AV_PICTURE_TYPE_BI)
            {
                if (ReadBfraction(v, gb) < 0)
                    return ErrInvalidData;
                v.Frfd = v.Bfraction * v.Refdist >> 8;
                v.Brfd = v.Refdist - v.Frfd - 1;
                if (v.Brfd < 0)
                    v.Brfd = 0;
            }
            goto parseCommonInfo;
        }
        if (v.Fcm == PROGRESSIVE)
        {
            if (v.Finterpflag != 0)
                v.Interpfrm = (byte)GetBits1(gb);
            if (v.S.PictType == AV_PICTURE_TYPE_B)
            {
                if (ReadBfraction(v, gb) < 0)
                    return ErrInvalidData;
                if (v.Bfraction == 0)
                {
                    v.S.PictType = AV_PICTURE_TYPE_BI;    // XXX: should not happen here
                }
            }
        }

    parseCommonInfo:
        if (v.FieldMode != 0)
            v.CurFieldType = (v.Tff ^ v.SecondField) == 0 ? 1 : 0;
        pqindex = (int)GetBits(gb, 5);
        if (pqindex == 0)
            return -1;
        if (v.QuantizerMode == QUANT_FRAME_IMPLICIT)
            v.Pq = Vc1PquantTable[pqindex];
        else
            v.Pq = Vc1PquantTable[32 + pqindex];
        v.Pqindex = pqindex;
        if (pqindex < 9)
            v.Halfpq = (byte)GetBits1(gb);
        else
            v.Halfpq = 0;
        switch (v.QuantizerMode)
        {
            case QUANT_FRAME_IMPLICIT:
                v.Pquantizer = (byte)(pqindex < 9 ? 1 : 0);
                break;
            case QUANT_NON_UNIFORM:
                v.Pquantizer = 0;
                break;
            case QUANT_FRAME_EXPLICIT:
                v.Pquantizer = (byte)GetBits1(gb);
                break;
            default:
                v.Pquantizer = 1;
                break;
        }
        v.Dquantfrm = 0;
        if (v.Postprocflag != 0)
            v.Postproc = (byte)GetBits(gb, 2);

        if (v.ParseOnly != 0)
            return 0;

        if (v.FirstPicHeaderFlag != 0)
            RotateLuts(v);

        switch ((uint)v.S.PictType)
        {
            case (uint)AV_PICTURE_TYPE_I:
            case (uint)AV_PICTURE_TYPE_BI:
                if (v.Fcm == ILACE_FRAME)    // interlace frame picture
                {
                    status = BitplaneDecoding(v.FieldtxPlane, new Ptr<int>(ref v.FieldtxIsRaw), v);
                    if (status < 0)
                        return -1;
                }
                else
                    v.FieldtxIsRaw = 0;
                status = BitplaneDecoding(v.AcpredPlane, new Ptr<int>(ref v.AcpredIsRaw), v);
                if (status < 0)
                    return -1;
                v.Condover = CONDOVER_NONE;
                if (v.Overlap != 0 && v.Pq <= 8)
                {
                    v.Condover = (byte)Decode012(gb);
                    if (v.Condover == CONDOVER_SELECT)
                    {
                        status = BitplaneDecoding(v.OverFlagsPlane, new Ptr<int>(ref v.OverflgIsRaw), v);
                        if (status < 0)
                            return -1;
                    }
                }
                break;
            case (uint)AV_PICTURE_TYPE_P:
                if (v.FieldMode != 0)
                {
                    v.Numref = (int)GetBits1(gb);
                    if (v.Numref == 0)
                    {
                        v.Reffield = (int)GetBits1(gb);
                        v.RefFieldType[0] = v.Reffield ^ (v.CurFieldType == 0 ? 1 : 0);
                    }
                }
                if (v.ExtendedMv != 0)
                    v.Mvrange = (byte)GetUnary(gb, 0, 3);
                else
                    v.Mvrange = 0;
                if (v.Interlace != 0)
                {
                    if (v.ExtendedDmv != 0)
                        v.Dmvrange = (byte)GetUnary(gb, 0, 3);
                    else
                        v.Dmvrange = 0;
                    if (v.Fcm == ILACE_FRAME)    // interlaced frame picture
                    {
                        v.Fourmvswitch = (int)GetBits1(gb);
                        v.Intcomp = (int)GetBits1(gb);
                        if (v.Intcomp != 0)
                        {
                            v.Lumscale = (byte)GetBits(gb, 6);
                            v.Lumshift = (byte)GetBits(gb, 6);
                            {
                                int scale = 0, shift = 0, i = 0;
                                if (v.Lumscale == 0)
                                {
                                    scale = -64;
                                    shift = (255 - v.Lumshift * 2) * 64;
                                    if (v.Lumshift > 31)
                                        shift += 128 << 6;
                                }
                                else
                                {
                                    scale = v.Lumscale + 32;
                                    if (v.Lumshift > 31)
                                        shift = (v.Lumshift - 64) * 64;
                                    else
                                        shift = v.Lumshift << 6;
                                }
                                for (i = 0; i < 256; i++)
                                {
                                    int iy = v.LastLuty[i];
                                    int iu = v.LastLutuv[i];
                                    v.LastLuty[i] = ClipUInt8(scale * iy + shift + 32 >> 6);
                                    v.LastLutuv[i] = ClipUInt8(scale * (iu - 128) + 128 * 64 + 32 >> 6);
                                }
                            }
                            {
                                int scale = 0, shift = 0, i = 0;
                                if (v.Lumscale == 0)
                                {
                                    scale = -64;
                                    shift = (255 - v.Lumshift * 2) * 64;
                                    if (v.Lumshift > 31)
                                        shift += 128 << 6;
                                }
                                else
                                {
                                    scale = v.Lumscale + 32;
                                    if (v.Lumshift > 31)
                                        shift = (v.Lumshift - 64) * 64;
                                    else
                                        shift = v.Lumshift << 6;
                                }
                                for (i = 0; i < 256; i++)
                                {
                                    int iy = v.LastLuty[256 + i];
                                    int iu = v.LastLutuv[256 + i];
                                    v.LastLuty[256 + i] = ClipUInt8(scale * iy + shift + 32 >> 6);
                                    v.LastLutuv[256 + i] = ClipUInt8(scale * (iu - 128) + 128 * 64 + 32 >> 6);
                                }
                            }
                            v.LastUseIc[0] = 1;
                        }
                        status = BitplaneDecoding(v.S.MbskipTable, new Ptr<int>(ref v.SkipIsRaw), v);
                        if (status < 0)
                            return -1;
                        v.Mbmodetab = (int)GetBits(gb, 2);
                        if (v.Fourmvswitch != 0)
                            v.MbmodeVlc = Vc1Intfr4mvMbmodeVlc[v.Mbmodetab];
                        else
                            v.MbmodeVlc = Vc1IntfrNon4mvMbmodeVlc[v.Mbmodetab];
                        v.Imvtab = (int)GetBits(gb, 2);
                        v.ImvVlc = Vc1_1refMvdataVlc[v.Imvtab];
                        // interlaced p-picture cbpcy range is [1, 63]
                        v.Icbptab = (int)GetBits(gb, 3);
                        v.CbpcyVlc = Vc1IcbpcyVlc[v.Icbptab];
                        v.Twomvbptab = (int)GetBits(gb, 2);
                        v.TwomvbpVlc = Vc1_2mvBlockPatternVlc[v.Twomvbptab];
                        if (v.Fourmvswitch != 0)
                        {
                            v.Fourmvbptab = (int)GetBits(gb, 2);
                            v.FourmvbpVlc = Vc1_4mvBlockPatternVlc[v.Fourmvbptab];
                        }
                    }
                }
                v.KX = v.Mvrange + 9 + (v.Mvrange >> 1);    // k_x can be 9 10 12 13
                v.KY = v.Mvrange + 8;    // k_y can be 8 9 10 11
                v.RangeX = 1 << v.KX - 1;
                v.RangeY = 1 << v.KY - 1;

                v.TtIndex = (v.Pq > 4 ? 1 : 0) + (v.Pq > 12 ? 1 : 0);
                if (v.Fcm != ILACE_FRAME)
                {
                    int mvmode = 0;
                    mvmode = GetUnary(gb, 1, 4);
                    lowquant = v.Pq > 12 ? 0 : 1;
                    v.MvMode = Vc1MvPmodeTable[lowquant * 5 + mvmode];
                    if (v.MvMode == MV_PMODE_INTENSITY_COMP)
                    {
                        int mvmode2 = 0;
                        mvmode2 = GetUnary(gb, 1, 3);
                        v.MvMode2 = Vc1MvPmodeTable2[lowquant * 4 + mvmode2];
                        if (v.FieldMode != 0)
                            v.Intcompfield = Decode210(gb) ^ 3;
                        else
                            v.Intcompfield = 3;

                        v.Lumscale2 = v.Lumscale = 32;
                        v.Lumshift2 = v.Lumshift = 0;
                        if ((v.Intcompfield & 1) != 0)
                        {
                            v.Lumscale = (byte)GetBits(gb, 6);
                            v.Lumshift = (byte)GetBits(gb, 6);
                        }
                        if ((v.Intcompfield & 2) != 0 && v.FieldMode != 0)
                        {
                            v.Lumscale2 = (byte)GetBits(gb, 6);
                            v.Lumshift2 = (byte)GetBits(gb, 6);
                        }
                        else if (v.FieldMode == 0)
                        {
                            v.Lumscale2 = v.Lumscale;
                            v.Lumshift2 = v.Lumshift;
                        }
                        if (v.FieldMode != 0 && v.SecondField != 0)
                        {
                            if (v.CurFieldType != 0)
                            {
                                {
                                    int scale = 0, shift = 0, i = 0;
                                    if (v.Lumscale == 0)
                                    {
                                        scale = -64;
                                        shift = (255 - v.Lumshift * 2) * 64;
                                        if (v.Lumshift > 31)
                                            shift += 128 << 6;
                                    }
                                    else
                                    {
                                        scale = v.Lumscale + 32;
                                        if (v.Lumshift > 31)
                                            shift = (v.Lumshift - 64) * 64;
                                        else
                                            shift = v.Lumshift << 6;
                                    }
                                    for (i = 0; i < 256; i++)
                                    {
                                        int iy = i;
                                        int iu = i;
                                        v.CurrLuty[(v.CurFieldType ^ 1) * 256 + i] = ClipUInt8(scale * iy + shift + 32 >> 6);
                                        v.CurrLutuv[(v.CurFieldType ^ 1) * 256 + i] = ClipUInt8(scale * (iu - 128) + 128 * 64 + 32 >> 6);
                                    }
                                }
                                {
                                    int scale = 0, shift = 0, i = 0;
                                    if (v.Lumscale2 == 0)
                                    {
                                        scale = -64;
                                        shift = (255 - v.Lumshift2 * 2) * 64;
                                        if (v.Lumshift2 > 31)
                                            shift += 128 << 6;
                                    }
                                    else
                                    {
                                        scale = v.Lumscale2 + 32;
                                        if (v.Lumshift2 > 31)
                                            shift = (v.Lumshift2 - 64) * 64;
                                        else
                                            shift = v.Lumshift2 << 6;
                                    }
                                    for (i = 0; i < 256; i++)
                                    {
                                        int iy = v.LastLuty[v.CurFieldType * 256 + i];
                                        int iu = v.LastLutuv[v.CurFieldType * 256 + i];
                                        v.LastLuty[v.CurFieldType * 256 + i] = ClipUInt8(scale * iy + shift + 32 >> 6);
                                        v.LastLutuv[v.CurFieldType * 256 + i] = ClipUInt8(scale * (iu - 128) + 128 * 64 + 32 >> 6);
                                    }
                                }
                            }
                            else
                            {
                                {
                                    int scale = 0, shift = 0, i = 0;
                                    if (v.Lumscale2 == 0)
                                    {
                                        scale = -64;
                                        shift = (255 - v.Lumshift2 * 2) * 64;
                                        if (v.Lumshift2 > 31)
                                            shift += 128 << 6;
                                    }
                                    else
                                    {
                                        scale = v.Lumscale2 + 32;
                                        if (v.Lumshift2 > 31)
                                            shift = (v.Lumshift2 - 64) * 64;
                                        else
                                            shift = v.Lumshift2 << 6;
                                    }
                                    for (i = 0; i < 256; i++)
                                    {
                                        int iy = i;
                                        int iu = i;
                                        v.CurrLuty[(v.CurFieldType ^ 1) * 256 + i] = ClipUInt8(scale * iy + shift + 32 >> 6);
                                        v.CurrLutuv[(v.CurFieldType ^ 1) * 256 + i] = ClipUInt8(scale * (iu - 128) + 128 * 64 + 32 >> 6);
                                    }
                                }
                                {
                                    int scale = 0, shift = 0, i = 0;
                                    if (v.Lumscale == 0)
                                    {
                                        scale = -64;
                                        shift = (255 - v.Lumshift * 2) * 64;
                                        if (v.Lumshift > 31)
                                            shift += 128 << 6;
                                    }
                                    else
                                    {
                                        scale = v.Lumscale + 32;
                                        if (v.Lumshift > 31)
                                            shift = (v.Lumshift - 64) * 64;
                                        else
                                            shift = v.Lumshift << 6;
                                    }
                                    for (i = 0; i < 256; i++)
                                    {
                                        int iy = v.LastLuty[v.CurFieldType * 256 + i];
                                        int iu = v.LastLutuv[v.CurFieldType * 256 + i];
                                        v.LastLuty[v.CurFieldType * 256 + i] = ClipUInt8(scale * iy + shift + 32 >> 6);
                                        v.LastLutuv[v.CurFieldType * 256 + i] = ClipUInt8(scale * (iu - 128) + 128 * 64 + 32 >> 6);
                                    }
                                }
                            }
                            v.NextUseIc[0] = v.CurrUseIc[0] = 1;
                        }
                        else
                        {
                            {
                                int scale = 0, shift = 0, i = 0;
                                if (v.Lumscale == 0)
                                {
                                    scale = -64;
                                    shift = (255 - v.Lumshift * 2) * 64;
                                    if (v.Lumshift > 31)
                                        shift += 128 << 6;
                                }
                                else
                                {
                                    scale = v.Lumscale + 32;
                                    if (v.Lumshift > 31)
                                        shift = (v.Lumshift - 64) * 64;
                                    else
                                        shift = v.Lumshift << 6;
                                }
                                for (i = 0; i < 256; i++)
                                {
                                    int iy = v.LastLuty[i];
                                    int iu = v.LastLutuv[i];
                                    v.LastLuty[i] = ClipUInt8(scale * iy + shift + 32 >> 6);
                                    v.LastLutuv[i] = ClipUInt8(scale * (iu - 128) + 128 * 64 + 32 >> 6);
                                }
                            }
                            {
                                int scale = 0, shift = 0, i = 0;
                                if (v.Lumscale2 == 0)
                                {
                                    scale = -64;
                                    shift = (255 - v.Lumshift2 * 2) * 64;
                                    if (v.Lumshift2 > 31)
                                        shift += 128 << 6;
                                }
                                else
                                {
                                    scale = v.Lumscale2 + 32;
                                    if (v.Lumshift2 > 31)
                                        shift = (v.Lumshift2 - 64) * 64;
                                    else
                                        shift = v.Lumshift2 << 6;
                                }
                                for (i = 0; i < 256; i++)
                                {
                                    int iy = v.LastLuty[256 + i];
                                    int iu = v.LastLutuv[256 + i];
                                    v.LastLuty[256 + i] = ClipUInt8(scale * iy + shift + 32 >> 6);
                                    v.LastLutuv[256 + i] = ClipUInt8(scale * (iu - 128) + 128 * 64 + 32 >> 6);
                                }
                            }
                        }
                        v.LastUseIc[0] = 1;
                    }
                    if (v.MvMode == MV_PMODE_INTENSITY_COMP)
                    {
                        v.S.QuarterSample = v.MvMode2 != MV_PMODE_1MV_HPEL && v.MvMode2 != MV_PMODE_1MV_HPEL_BILIN ? 1 : 0;
                        v.S.Mspel = v.MvMode2 != MV_PMODE_1MV_HPEL_BILIN ? 1 : 0;
                    }
                    else
                    {
                        v.S.QuarterSample = v.MvMode != MV_PMODE_1MV_HPEL && v.MvMode != MV_PMODE_1MV_HPEL_BILIN ? 1 : 0;
                        v.S.Mspel = v.MvMode != MV_PMODE_1MV_HPEL_BILIN ? 1 : 0;
                    }
                }
                if (v.Fcm == PROGRESSIVE)    // progressive
                {
                    if ((v.MvMode == MV_PMODE_INTENSITY_COMP && v.MvMode2 == MV_PMODE_MIXED_MV) || v.MvMode == MV_PMODE_MIXED_MV)
                    {
                        status = BitplaneDecoding(v.MvTypeMbPlane, new Ptr<int>(ref v.MvTypeIsRaw), v);
                        if (status < 0)
                            return -1;
                    }
                    else
                    {
                        v.MvTypeIsRaw = 0;
                        v.MvTypeMbPlane.Clear(v.S.MbStride * v.S.MbHeight);
                    }
                    status = BitplaneDecoding(v.S.MbskipTable, new Ptr<int>(ref v.SkipIsRaw), v);
                    if (status < 0)
                        return -1;

                    // Hopefully this is correct for P-frames
                    v.MvTableIndex = (int)GetBits(gb, 2);    // but using ff_vc1_ tables
                    v.Cbptab = (int)GetBits(gb, 2);
                    v.CbpcyVlc = Vc1CbpcyPVlc[v.Cbptab];
                }
                else if (v.Fcm == ILACE_FRAME)    // frame interlaced
                {
                    v.S.QuarterSample = 1;
                    v.S.Mspel = 1;
                }
                else
                {
                    v.Mbmodetab = (int)GetBits(gb, 3);
                    v.Imvtab = (int)GetBits(gb, 2 + v.Numref);
                    if (v.Numref == 0)
                        v.ImvVlc = Vc1_1refMvdataVlc[v.Imvtab];
                    else
                        v.ImvVlc = Vc1_2refMvdataVlc[v.Imvtab];
                    v.Icbptab = (int)GetBits(gb, 3);
                    v.CbpcyVlc = Vc1IcbpcyVlc[v.Icbptab];
                    if ((v.MvMode == MV_PMODE_INTENSITY_COMP && v.MvMode2 == MV_PMODE_MIXED_MV) || v.MvMode == MV_PMODE_MIXED_MV)
                    {
                        v.Fourmvbptab = (int)GetBits(gb, 2);
                        v.FourmvbpVlc = Vc1_4mvBlockPatternVlc[v.Fourmvbptab];
                        v.MbmodeVlc = Vc1IfMmvMbmodeVlc[v.Mbmodetab];
                    }
                    else
                        v.MbmodeVlc = Vc1If1mvMbmodeVlc[v.Mbmodetab];
                }
                if (v.Dquant != 0)
                    VopDquantDecoding(v);

                if (v.Vstransform != 0)
                {
                    v.Ttmbf = (byte)GetBits1(gb);
                    if (v.Ttmbf != 0)
                        v.Ttfrm = Vc1TtfrmToTt[(int)GetBits(gb, 2)];
                    else
                    {
                        v.Ttfrm = 0;    // FIXME Is that so ?
                    }
                }
                else
                {
                    v.Ttmbf = 1;
                    v.Ttfrm = TT_8X8;
                }
                break;
            case (uint)AV_PICTURE_TYPE_B:
                if (v.Fcm == ILACE_FRAME)
                {
                    if (ReadBfraction(v, gb) < 0)
                        return ErrInvalidData;
                    if (v.Bfraction == 0)
                        return -1;
                }
                if (v.ExtendedMv != 0)
                    v.Mvrange = (byte)GetUnary(gb, 0, 3);
                else
                    v.Mvrange = 0;
                v.KX = v.Mvrange + 9 + (v.Mvrange >> 1);    // k_x can be 9 10 12 13
                v.KY = v.Mvrange + 8;    // k_y can be 8 9 10 11
                v.RangeX = 1 << v.KX - 1;
                v.RangeY = 1 << v.KY - 1;

                v.TtIndex = (v.Pq > 4 ? 1 : 0) + (v.Pq > 12 ? 1 : 0);

                if (v.FieldMode != 0)
                {
                    int mvmode = 0;
                    if (v.ExtendedDmv != 0)
                        v.Dmvrange = (byte)GetUnary(gb, 0, 3);
                    mvmode = GetUnary(gb, 1, 3);
                    lowquant = v.Pq > 12 ? 0 : 1;
                    v.MvMode = Vc1MvPmodeTable2[lowquant * 4 + mvmode];
                    v.S.QuarterSample = v.MvMode == MV_PMODE_1MV || v.MvMode == MV_PMODE_MIXED_MV ? 1 : 0;
                    v.S.Mspel = v.MvMode != MV_PMODE_1MV_HPEL_BILIN ? 1 : 0;
                    status = BitplaneDecoding(v.ForwardMbPlane, new Ptr<int>(ref v.FmbIsRaw), v);
                    if (status < 0)
                        return -1;
                    v.Mbmodetab = (int)GetBits(gb, 3);
                    if (v.MvMode == MV_PMODE_MIXED_MV)
                        v.MbmodeVlc = Vc1IfMmvMbmodeVlc[v.Mbmodetab];
                    else
                        v.MbmodeVlc = Vc1If1mvMbmodeVlc[v.Mbmodetab];
                    v.Imvtab = (int)GetBits(gb, 3);
                    v.ImvVlc = Vc1_2refMvdataVlc[v.Imvtab];
                    v.Icbptab = (int)GetBits(gb, 3);
                    v.CbpcyVlc = Vc1IcbpcyVlc[v.Icbptab];
                    if (v.MvMode == MV_PMODE_MIXED_MV)
                    {
                        v.Fourmvbptab = (int)GetBits(gb, 2);
                        v.FourmvbpVlc = Vc1_4mvBlockPatternVlc[v.Fourmvbptab];
                    }
                    v.Numref = 1;    // interlaced field B pictures are always 2-ref
                }
                else if (v.Fcm == ILACE_FRAME)
                {
                    if (v.ExtendedDmv != 0)
                        v.Dmvrange = (byte)GetUnary(gb, 0, 3);
                    if (GetBits1(gb) != 0)    // intcomp - present but shall always be 0
                    {
                    }
                    v.Intcomp = 0;
                    v.MvMode = MV_PMODE_1MV;
                    v.Fourmvswitch = 0;
                    v.S.QuarterSample = 1;
                    v.S.Mspel = 1;
                    status = BitplaneDecoding(v.DirectMbPlane, new Ptr<int>(ref v.DmbIsRaw), v);
                    if (status < 0)
                        return -1;
                    status = BitplaneDecoding(v.S.MbskipTable, new Ptr<int>(ref v.SkipIsRaw), v);
                    if (status < 0)
                        return -1;
                    v.Mbmodetab = (int)GetBits(gb, 2);
                    v.MbmodeVlc = Vc1IntfrNon4mvMbmodeVlc[v.Mbmodetab];
                    v.Imvtab = (int)GetBits(gb, 2);
                    v.ImvVlc = Vc1_1refMvdataVlc[v.Imvtab];
                    // interlaced p/b-picture cbpcy range is [1, 63]
                    v.Icbptab = (int)GetBits(gb, 3);
                    v.CbpcyVlc = Vc1IcbpcyVlc[v.Icbptab];
                    v.Twomvbptab = (int)GetBits(gb, 2);
                    v.TwomvbpVlc = Vc1_2mvBlockPatternVlc[v.Twomvbptab];
                    v.Fourmvbptab = (int)GetBits(gb, 2);
                    v.FourmvbpVlc = Vc1_4mvBlockPatternVlc[v.Fourmvbptab];
                }
                else
                {
                    v.MvMode = (byte)(GetBits1(gb) != 0 ? MV_PMODE_1MV : MV_PMODE_1MV_HPEL_BILIN);
                    v.S.QuarterSample = v.MvMode == MV_PMODE_1MV ? 1 : 0;
                    v.S.Mspel = v.S.QuarterSample;
                    status = BitplaneDecoding(v.DirectMbPlane, new Ptr<int>(ref v.DmbIsRaw), v);
                    if (status < 0)
                        return -1;
                    status = BitplaneDecoding(v.S.MbskipTable, new Ptr<int>(ref v.SkipIsRaw), v);
                    if (status < 0)
                        return -1;
                    v.MvTableIndex = (int)GetBits(gb, 2);
                    v.Cbptab = (int)GetBits(gb, 2);
                    v.CbpcyVlc = Vc1CbpcyPVlc[v.Cbptab];
                }

                if (v.Dquant != 0)
                    VopDquantDecoding(v);

                if (v.Vstransform != 0)
                {
                    v.Ttmbf = (byte)GetBits1(gb);
                    if (v.Ttmbf != 0)
                        v.Ttfrm = Vc1TtfrmToTt[(int)GetBits(gb, 2)];
                    else
                        v.Ttfrm = 0;
                }
                else
                {
                    v.Ttmbf = 1;
                    v.Ttfrm = TT_8X8;
                }
                break;
        }

        // AC Syntax
        v.CAcTableIndex = Decode012(gb);
        if (v.S.PictType == AV_PICTURE_TYPE_I || v.S.PictType == AV_PICTURE_TYPE_BI)
            v.YAcTableIndex = Decode012(gb);
        else if (v.Fcm != PROGRESSIVE && v.S.QuarterSample == 0)
        {
            v.RangeX <<= 1;
            v.RangeY <<= 1;
        }

        // DC Syntax
        v.DcTableIndex = (int)GetBits1(gb);
        if ((v.S.PictType == AV_PICTURE_TYPE_I || v.S.PictType == AV_PICTURE_TYPE_BI) && v.Dquant != 0)
            VopDquantDecoding(v);

        v.BiType = v.S.PictType == AV_PICTURE_TYPE_BI ? 1 : 0;
        if (v.BiType != 0)
            v.S.PictType = AV_PICTURE_TYPE_B;

        return 0;
    }
}
