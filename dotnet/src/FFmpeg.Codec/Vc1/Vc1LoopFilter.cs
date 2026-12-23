// Port of libavcodec/vc1_loopfilter.c (LGPL-2.1-or-later).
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
    internal static void Vc1HOverlapFilter(VC1Context v, HPtr<short> leftBlock, HPtr<short> rightBlock, int leftFieldtx, int rightFieldtx, int blockNum)
    {
        switch (blockNum)
        {
            case 0:
                v.Vc1dsp.Vc1HSOverlap(leftBlock + 128, rightBlock, (leftFieldtx ^ rightFieldtx) != 0 ? 16 - 8 * leftFieldtx : 8, (leftFieldtx ^ rightFieldtx) != 0 ? 16 - 8 * rightFieldtx : 8, leftFieldtx != 0 || rightFieldtx != 0 ? 0 : 1);
                break;
            case 1:
                v.Vc1dsp.Vc1HSOverlap(rightBlock, rightBlock + 128, 8, 8, rightFieldtx != 0 ? 0 : 1);
                break;
            case 2:
                v.Vc1dsp.Vc1HSOverlap((leftFieldtx == 0 && rightFieldtx != 0 ? leftBlock + (128 + 8) : leftBlock + 192), (leftFieldtx != 0 && rightFieldtx == 0 ? rightBlock + 8 : rightBlock + 64), (leftFieldtx ^ rightFieldtx) != 0 ? 16 - 8 * leftFieldtx : 8, (leftFieldtx ^ rightFieldtx) != 0 ? 16 - 8 * rightFieldtx : 8, leftFieldtx != 0 || rightFieldtx != 0 ? 2 : 1);
                break;
            case 3:
                v.Vc1dsp.Vc1HSOverlap(rightBlock + 64, rightBlock + 192, 8, 8, rightFieldtx != 0 ? 2 : 1);
                break;
            case 4:
            case 5:
                v.Vc1dsp.Vc1HSOverlap(leftBlock + blockNum * 64, rightBlock + blockNum * 64, 8, 8, 1);
                break;
        }
    }

    internal static void Vc1VOverlapFilter(VC1Context v, HPtr<short> topBlock, HPtr<short> bottomBlock, int blockNum)
    {
        switch (blockNum)
        {
            case 0:
                v.Vc1dsp.Vc1VSOverlap(topBlock + 64, bottomBlock);
                break;
            case 1:
                v.Vc1dsp.Vc1VSOverlap(topBlock + 192, bottomBlock + 128);
                break;
            case 2:
                v.Vc1dsp.Vc1VSOverlap(bottomBlock, bottomBlock + 64);
                break;
            case 3:
                v.Vc1dsp.Vc1VSOverlap(bottomBlock + 128, bottomBlock + 192);
                break;
            case 4:
            case 5:
                v.Vc1dsp.Vc1VSOverlap(topBlock + blockNum * 64, bottomBlock + blockNum * 64);
                break;
        }
    }

    internal static void Vc1IOverlapFilter(VC1Context v)
    {
        MpvCtx s = v.S;
        HPtr<short> topleftBlk = default, topBlk = default, leftBlk = default, curBlk = default;
        int blockCount = false ? 4 : 6;
        int mbPos = s.MbX + s.MbY * s.MbStride;
        int i = 0;

        topleftBlk = v.Block + v.TopleftBlkIdx * 384;
        topBlk = v.Block + v.TopBlkIdx * 384;
        leftBlk = v.Block + v.LeftBlkIdx * 384;
        curBlk = v.Block + v.CurBlkIdx * 384;
        // Within a MB, the horizontal overlap always runs before the vertical. To accomplish that, we run the H on the left and internal
        // vertical borders of the currently decoded MB. Then, we wait for the next overlap iteration to do H overlap on the right edge of
        // this MB, before moving over and running the V overlap on the top and internal horizontal borders. Therefore, the H overlap trails
        // by one MB col and the V overlap trails by one MB row. This is reflected in the time at which we run the put_pixels loop, i.e.
        // delayed by one row and one column.
        for (i = 0; i < blockCount; i++)
        {
            if (s.MbX == 0 && (i & 5) != 1)
                continue;

            if (v.Pq >= 9 || (v.Profile == PROFILE_ADVANCED && (v.Condover == CONDOVER_ALL || (v.OverFlagsPlane[mbPos] != 0 && ((i & 5) == 1 || v.OverFlagsPlane[mbPos - 1] != 0)))))
                Vc1HOverlapFilter(v, (s.MbX != 0 ? leftBlk : curBlk), curBlk, v.Fcm == ILACE_FRAME && s.MbX != 0 && v.FieldtxPlane[mbPos - 1] != 0 ? 1 : 0, v.Fcm == ILACE_FRAME && v.FieldtxPlane[mbPos] != 0 ? 1 : 0, i);
        }

        if (v.Fcm != ILACE_FRAME)
        {
            for (i = 0; i < blockCount; i++)
            {
                if (s.FirstSliceLine != 0 && (i & 2) == 0)
                    continue;

                if (s.MbX != 0 && (v.Pq >= 9 || (v.Profile == PROFILE_ADVANCED && (v.Condover == CONDOVER_ALL || (v.OverFlagsPlane[mbPos - 1] != 0 && ((i & 2) != 0 || v.OverFlagsPlane[mbPos - 1 - s.MbStride] != 0))))))
                    Vc1VOverlapFilter(v, (s.FirstSliceLine != 0 ? leftBlk : topleftBlk), leftBlk, i);
                if (s.MbX == s.MbWidth - 1 && (v.Pq >= 9 || (v.Profile == PROFILE_ADVANCED && (v.Condover == CONDOVER_ALL || (v.OverFlagsPlane[mbPos] != 0 && ((i & 2) != 0 || v.OverFlagsPlane[mbPos - s.MbStride] != 0))))))
                    Vc1VOverlapFilter(v, (s.FirstSliceLine != 0 ? curBlk : topBlk), curBlk, i);
            }
        }
    }

    internal static void Vc1POverlapFilter(VC1Context v)
    {
        MpvCtx s = v.S;
        HPtr<short> topleftBlk = default, topBlk = default, leftBlk = default, curBlk = default;
        int blockCount = false ? 4 : 6;
        int mbPos = s.MbX + s.MbY * s.MbStride;
        int i = 0;

        topleftBlk = v.Block + v.TopleftBlkIdx * 384;
        topBlk = v.Block + v.TopBlkIdx * 384;
        leftBlk = v.Block + v.LeftBlkIdx * 384;
        curBlk = v.Block + v.CurBlkIdx * 384;

        for (i = 0; i < blockCount; i++)
        {
            if (s.MbX == 0 && (i & 5) != 1)
                continue;

            if (v.MbType[s.BlockIndex[i]] != 0 && v.MbType[s.BlockIndex[i] - 1] != 0)
                Vc1HOverlapFilter(v, (s.MbX != 0 ? leftBlk : curBlk), curBlk, v.Fcm == ILACE_FRAME && s.MbX != 0 && v.FieldtxPlane[mbPos - 1] != 0 ? 1 : 0, v.Fcm == ILACE_FRAME && v.FieldtxPlane[mbPos] != 0 ? 1 : 0, i);
        }

        if (v.Fcm != ILACE_FRAME)
        {
            for (i = 0; i < blockCount; i++)
            {
                if (s.FirstSliceLine != 0 && (i & 2) == 0)
                    continue;

                if (s.MbX != 0 && v.MbType[s.BlockIndex[i] - 2 + (i > 3 ? 1 : 0)] != 0 && v.MbType[s.BlockIndex[i] - s.BlockWrap[i] - 2 + (i > 3 ? 1 : 0)] != 0)
                    Vc1VOverlapFilter(v, (s.FirstSliceLine != 0 ? leftBlk : topleftBlk), leftBlk, i);
                if (s.MbX == s.MbWidth - 1)
                {
                    if (v.MbType[s.BlockIndex[i]] != 0 && v.MbType[s.BlockIndex[i] - s.BlockWrap[i]] != 0)
                        Vc1VOverlapFilter(v, (s.FirstSliceLine != 0 ? curBlk : topBlk), curBlk, i);
                }
            }
        }
    }

    internal static void Vc1IHLoopFilter(VC1Context v, HPtr<byte> dest, uint flags, int blockNum)
    {
        MpvCtx s = v.S;
        int pq = v.Pq;
        HPtr<byte> dst = default;

        if ((blockNum & 2) != 0)
            return;

        if ((flags & (uint)LEFT_EDGE) == 0 || (blockNum & 5) == 1)
        {
            if (blockNum > 3)
                dst = dest;
            else
                dst = dest + ((blockNum & 2) * 4 * s.Linesize + (blockNum & 1) * 8);

            if (v.Fcm == ILACE_FRAME)
            {
                if (blockNum > 3)
                {
                    v.Vc1dsp.Vc1HLoopFilter4(dst, 2 * s.Uvlinesize, pq);
                    v.Vc1dsp.Vc1HLoopFilter4(dst + (int)s.Uvlinesize, 2 * s.Uvlinesize, pq);
                }
                else
                {
                    v.Vc1dsp.Vc1HLoopFilter8(dst, 2 * s.Linesize, pq);
                    v.Vc1dsp.Vc1HLoopFilter8(dst + (int)s.Linesize, 2 * s.Linesize, pq);
                }
            }
            else if (blockNum > 3)
                v.Vc1dsp.Vc1HLoopFilter8(dst, s.Uvlinesize, pq);
            else
                v.Vc1dsp.Vc1HLoopFilter16(dst, s.Linesize, pq);
        }
    }

    internal static void Vc1IVLoopFilter(VC1Context v, HPtr<byte> dest, uint flags, byte fieldtx, int blockNum)
    {
        MpvCtx s = v.S;
        int pq = v.Pq;
        HPtr<byte> dst = default;

        if ((blockNum & 5) == 1)
            return;

        if ((flags & (uint)TOP_EDGE) == 0 || (blockNum & 2) != 0)
        {
            if (blockNum > 3)
                dst = dest;
            else
                dst = dest + ((blockNum & 2) * 4 * s.Linesize + (blockNum & 1) * 8);

            if (v.Fcm == ILACE_FRAME)
            {
                if (blockNum > 3)
                {
                    v.Vc1dsp.Vc1VLoopFilter8(dst, 2 * s.Uvlinesize, pq);
                    v.Vc1dsp.Vc1VLoopFilter8(dst + (int)s.Uvlinesize, 2 * s.Uvlinesize, pq);
                }
                else if (blockNum < 2 || fieldtx == 0)
                {
                    v.Vc1dsp.Vc1VLoopFilter16(dst, 2 * s.Linesize, pq);
                    v.Vc1dsp.Vc1VLoopFilter16(dst + (int)s.Linesize, 2 * s.Linesize, pq);
                }
            }
            else if (blockNum > 3)
                v.Vc1dsp.Vc1VLoopFilter8(dst, s.Uvlinesize, pq);
            else
                v.Vc1dsp.Vc1VLoopFilter16(dst, s.Linesize, pq);
        }
    }

    internal static void Vc1ILoopFilter(VC1Context v)
    {
        MpvCtx s = v.S;
        int blockCount = false ? 4 : 6;
        int mbPos = s.MbX + s.MbY * s.MbStride;
        HPtr<byte> dest = default;
        byte fieldtx = 0;
        uint flags = 0u;
        int i = 0;
        // Within a MB, the vertical loop filter always runs before the horizontal. To accomplish that, we run the V loop filter on top and
        // internal horizontal borders of the last overlap filtered MB. Then, we wait for the loop filter iteration on the next row to do V
        // loop filter on the bottom edge of this MB, before moving over and running the H loop filter on the left and internal vertical
        // borders. Therefore, the loop filter trails by one row and one column relative to the overlap filter and two rows and two columns
        // relative to the decoding loop.
        if (s.FirstSliceLine == 0)
        {
            dest = s.Dest[0] + (-(16 * s.Linesize) - 16);
            flags = (uint)(s.MbY == s.StartMbY + 1 ? TOP_EDGE : 0);
            if (s.MbX != 0)
            {
                fieldtx = v.FieldtxPlane[mbPos - s.MbStride - 1];
                for (i = 0; i < blockCount; i++)
                    Vc1IVLoopFilter(v, (i > 3 ? s.Dest[i - 3] + (-(8 * s.Uvlinesize) - 8) : dest), flags, fieldtx, i);
            }
            if (s.MbX == v.EndMbX - 1)
            {
                dest += 16;
                fieldtx = v.FieldtxPlane[mbPos - s.MbStride];
                for (i = 0; i < blockCount; i++)
                    Vc1IVLoopFilter(v, (i > 3 ? s.Dest[i - 3] + -(8 * s.Uvlinesize) : dest), flags, fieldtx, i);
            }
        }
        if (s.MbY == s.EndMbY - 1)
        {
            dest = s.Dest[0] - 16;
            flags = (uint)(s.FirstSliceLine != 0 ? TOP_EDGE | BOTTOM_EDGE : BOTTOM_EDGE);
            if (s.MbX != 0)
            {
                fieldtx = v.FieldtxPlane[mbPos - 1];
                for (i = 0; i < blockCount; i++)
                    Vc1IVLoopFilter(v, (i > 3 ? s.Dest[i - 3] - 8 : dest), flags, fieldtx, i);
            }
            if (s.MbX == v.EndMbX - 1)
            {
                dest += 16;
                fieldtx = v.FieldtxPlane[mbPos];
                for (i = 0; i < blockCount; i++)
                    Vc1IVLoopFilter(v, (i > 3 ? s.Dest[i - 3] : dest), flags, fieldtx, i);
            }
        }

        if (s.MbY >= s.StartMbY + 2)
        {
            dest = s.Dest[0] + (-(32 * s.Linesize) - 16);
            if (s.MbX != 0)
            {
                flags = (uint)(s.MbX == 1 ? LEFT_EDGE : 0);
                for (i = 0; i < blockCount; i++)
                    Vc1IHLoopFilter(v, (i > 3 ? s.Dest[i - 3] + (-(16 * s.Uvlinesize) - 8) : dest), flags, i);
            }
            if (s.MbX == v.EndMbX - 1)
            {
                dest += 16;
                flags = (uint)(s.MbX == 0 ? LEFT_EDGE | RIGHT_EDGE : RIGHT_EDGE);
                for (i = 0; i < blockCount; i++)
                    Vc1IHLoopFilter(v, (i > 3 ? s.Dest[i - 3] + -(16 * s.Uvlinesize) : dest), flags, i);
            }
        }
        if (s.MbY == s.EndMbY - 1)
        {
            if (s.MbY >= s.StartMbY + 1)
            {
                dest = s.Dest[0] + (-(16 * s.Linesize) - 16);
                if (s.MbX != 0)
                {
                    flags = (uint)(s.MbX == 1 ? LEFT_EDGE : 0);
                    for (i = 0; i < blockCount; i++)
                        Vc1IHLoopFilter(v, (i > 3 ? s.Dest[i - 3] + (-(8 * s.Uvlinesize) - 8) : dest), flags, i);
                }
                if (s.MbX == v.EndMbX - 1)
                {
                    flags = (uint)(s.MbX == 0 ? LEFT_EDGE | RIGHT_EDGE : RIGHT_EDGE);
                    dest += 16;
                    for (i = 0; i < blockCount; i++)
                        Vc1IHLoopFilter(v, (i > 3 ? s.Dest[i - 3] + -(8 * s.Uvlinesize) : dest), flags, i);
                }
            }
            dest = s.Dest[0] - 16;
            if (s.MbX != 0)
            {
                flags = (uint)(s.MbX == 1 ? LEFT_EDGE : 0);
                for (i = 0; i < blockCount; i++)
                    Vc1IHLoopFilter(v, (i > 3 ? s.Dest[i - 3] - 8 : dest), flags, i);
            }
            if (s.MbX == v.EndMbX - 1)
            {
                dest += 16;
                flags = (uint)(s.MbX == 0 ? LEFT_EDGE | RIGHT_EDGE : RIGHT_EDGE);
                for (i = 0; i < blockCount; i++)
                    Vc1IHLoopFilter(v, (i > 3 ? s.Dest[i - 3] : dest), flags, i);
            }
        }
    }

    internal static void Vc1PHLoopFilter(VC1Context v, HPtr<byte> dest, HPtr<uint> cbp, HPtr<byte> isIntra, HPtr<short> mv, HPtr<byte> mvF, HPtr<int> ttblk, uint flags, int blockNum)
    {
        MpvCtx s = v.S;
        int pq = v.Pq;
        uint leftCbp = cbp[0] >> blockNum * 4, rightCbp = 0;
        byte leftIsIntra = 0, rightIsIntra = 0;
        int tt = 0;
        int idx = 0, linesize = blockNum > 3 ? s.Uvlinesize : s.Linesize;
        HPtr<byte> dst = default;

        if (blockNum > 3)
            dst = dest;
        else
            dst = dest + ((blockNum & 2) * 4 * s.Linesize + (blockNum & 1) * 8);

        if ((flags & (uint)RIGHT_EDGE) == 0 || (blockNum & 5) == 0)
        {
            leftIsIntra = (byte)(isIntra[0] & 1 << blockNum);

            if (blockNum > 3)
            {
                rightIsIntra = (byte)(isIntra[1] & 1 << blockNum);
                rightCbp = cbp[1] >> blockNum * 4;
            }
            else if ((blockNum & 1) != 0)
            {
                rightIsIntra = (byte)(isIntra[1] & 1 << blockNum - 1);
                rightCbp = cbp[1] >> (blockNum - 1) * 4;
            }
            else
            {
                rightIsIntra = (byte)(isIntra[0] & 1 << blockNum + 1);
                rightCbp = cbp[0] >> (blockNum + 1) * 4;
            }

            if (leftIsIntra != 0 || rightIsIntra != 0 || mv[0] != mv[2] || mv[1] != mv[2 + 1] || (v.Fcm == ILACE_FIELD && mvF[0] != mvF[1]))
                v.Vc1dsp.Vc1HLoopFilter8(dst + 8, linesize, pq);
            else
            {
                idx = (int)((leftCbp | rightCbp >> 1) & 5u);
                if ((idx & 1) != 0)
                    v.Vc1dsp.Vc1HLoopFilter4(dst + (4 * linesize + 8), linesize, pq);
                if ((idx & 4) != 0)
                    v.Vc1dsp.Vc1HLoopFilter4(dst + 8, linesize, pq);
            }
        }

        tt = ttblk[0] >> blockNum * 4 & 15;
        if (tt == TT_4X4 || tt == TT_4X8)
        {
            if ((leftCbp & 3u) != 0)
                v.Vc1dsp.Vc1HLoopFilter4(dst + (4 * linesize + 4), linesize, pq);
            if ((leftCbp & 12u) != 0)
                v.Vc1dsp.Vc1HLoopFilter4(dst + 4, linesize, pq);
        }
    }

    internal static void Vc1PVLoopFilter(VC1Context v, HPtr<byte> dest, HPtr<uint> cbp, HPtr<byte> isIntra, HPtr<short> mv, HPtr<byte> mvF, HPtr<int> ttblk, uint flags, int blockNum)
    {
        MpvCtx s = v.S;
        int pq = v.Pq;
        uint topCbp = cbp[0] >> blockNum * 4, bottomCbp = 0;
        byte topIsIntra = 0, bottomIsIntra = 0;
        int tt = 0;
        int idx = 0, linesize = blockNum > 3 ? s.Uvlinesize : s.Linesize;
        HPtr<byte> dst = default;

        if (blockNum > 3)
            dst = dest;
        else
            dst = dest + ((blockNum & 2) * 4 * s.Linesize + (blockNum & 1) * 8);

        if ((flags & (uint)BOTTOM_EDGE) == 0 || blockNum < 2)
        {
            topIsIntra = (byte)(isIntra[0] & 1 << blockNum);

            if (blockNum > 3)
            {
                bottomIsIntra = (byte)(isIntra[s.MbStride] & 1 << blockNum);
                bottomCbp = cbp[s.MbStride] >> blockNum * 4;
            }
            else if (blockNum < 2)
            {
                bottomIsIntra = (byte)(isIntra[0] & 1 << blockNum + 2);
                bottomCbp = cbp[0] >> (blockNum + 2) * 4;
            }
            else
            {
                bottomIsIntra = (byte)(isIntra[s.MbStride] & 1 << blockNum - 2);
                bottomCbp = cbp[s.MbStride] >> (blockNum - 2) * 4;
            }

            if (topIsIntra != 0 || bottomIsIntra != 0 || mv[0] != mv[(blockNum > 3 ? s.MbStride : s.B8Stride) * 2] || mv[1] != mv[(blockNum > 3 ? s.MbStride : s.B8Stride) * 2 + 1] || (v.Fcm == ILACE_FIELD && mvF[0] != mvF[(blockNum > 3 ? s.MbStride : s.B8Stride)]))
                v.Vc1dsp.Vc1VLoopFilter8(dst + 8 * linesize, linesize, pq);
            else
            {
                idx = (int)((topCbp | bottomCbp >> 2) & 3u);
                if ((idx & 1) != 0)
                    v.Vc1dsp.Vc1VLoopFilter4(dst + (8 * linesize + 4), linesize, pq);
                if ((idx & 2) != 0)
                    v.Vc1dsp.Vc1VLoopFilter4(dst + 8 * linesize, linesize, pq);
            }
        }

        tt = ttblk[0] >> blockNum * 4 & 15;
        if (tt == TT_4X4 || tt == TT_8X4)
        {
            if ((topCbp & 5u) != 0)
                v.Vc1dsp.Vc1VLoopFilter4(dst + (4 * linesize + 4), linesize, pq);
            if ((topCbp & 10u) != 0)
                v.Vc1dsp.Vc1VLoopFilter4(dst + 4 * linesize, linesize, pq);
        }
    }

    internal static void Vc1PLoopFilter(VC1Context v)
    {
        MpvCtx s = v.S;
        int blockCount = false ? 4 : 6;
        HPtr<byte> dest = default;
        HPtr<uint> cbp = default;
        HPtr<byte> isIntra = default;
        HPtr<short> uvmv = default;
        HPtr<int> ttblk = default;
        uint flags = 0;
        int i = 0;
        // Within a MB, the vertical loop filter always runs before the horizontal. To accomplish that, we run the V loop filter on all
        // applicable horizontal borders of the MB above the last overlap filtered MB. Then, we wait for the next loop filter iteration to do
        // H loop filter on all applicable vertical borders of this MB. Therefore, the loop filter trails by one row and one column relative
        // to the overlap filter and two rows and two columns relative to the decoding loop.
        if (s.MbY >= s.StartMbY + 2)
        {
            if (s.MbX != 0)
            {
                dest = s.Dest[0] + (-(32 * s.Linesize) - 16);
                cbp = v.Cbp + (s.MbX - 2 * s.MbStride - 1);
                isIntra = v.IsIntra + (s.MbX - 2 * s.MbStride - 1);
                uvmv = v.LumaMv + ((s.MbX - 2 * s.MbStride - 1) * 2);
                ttblk = v.Ttblk + (s.MbX - 2 * s.MbStride - 1);
                flags = (uint)(s.MbY == s.StartMbY + 2 ? TOP_EDGE : 0);
                for (i = 0; i < blockCount; i++)
                    Vc1PVLoopFilter(v, (i > 3 ? s.Dest[i - 3] + (-(16 * s.Uvlinesize) - 8) : dest), cbp, isIntra, (i > 3 ? uvmv : s.CurPic.MotionVal[0] + ((s.BlockIndex[i] - 4 * s.B8Stride - 2 + v.BlocksOff) * 2)), (i > 3 ? v.MvF[0] + (s.BlockIndex[i] - 2 * s.MbStride - 1 + v.MbOff) : v.MvF[0] + (s.BlockIndex[i] - 4 * s.B8Stride - 2 + v.BlocksOff)), ttblk, flags, i);
            }
            if (s.MbX == s.MbWidth - 1)
            {
                dest = s.Dest[0] + -(32 * s.Linesize);
                cbp = v.Cbp + (s.MbX - 2 * s.MbStride);
                isIntra = v.IsIntra + (s.MbX - 2 * s.MbStride);
                uvmv = v.LumaMv + ((s.MbX - 2 * s.MbStride) * 2);
                ttblk = v.Ttblk + (s.MbX - 2 * s.MbStride);
                flags = (uint)(s.MbY == s.StartMbY + 2 ? TOP_EDGE : 0);
                for (i = 0; i < blockCount; i++)
                    Vc1PVLoopFilter(v, (i > 3 ? s.Dest[i - 3] + -(16 * s.Uvlinesize) : dest), cbp, isIntra, (i > 3 ? uvmv : s.CurPic.MotionVal[0] + ((s.BlockIndex[i] - 4 * s.B8Stride + v.BlocksOff) * 2)), (i > 3 ? v.MvF[0] + (s.BlockIndex[i] - 2 * s.MbStride + v.MbOff) : v.MvF[0] + (s.BlockIndex[i] - 4 * s.B8Stride + v.BlocksOff)), ttblk, flags, i);
            }
        }
        if (s.MbY == s.EndMbY - 1)
        {
            if (s.MbX != 0)
            {
                if (s.MbY >= s.StartMbY + 1)
                {
                    dest = s.Dest[0] + (-(16 * s.Linesize) - 16);
                    cbp = v.Cbp + (s.MbX - s.MbStride - 1);
                    isIntra = v.IsIntra + (s.MbX - s.MbStride - 1);
                    uvmv = v.LumaMv + ((s.MbX - s.MbStride - 1) * 2);
                    ttblk = v.Ttblk + (s.MbX - s.MbStride - 1);
                    flags = (uint)(s.MbY == s.StartMbY + 1 ? TOP_EDGE : 0);
                    for (i = 0; i < blockCount; i++)
                        Vc1PVLoopFilter(v, (i > 3 ? s.Dest[i - 3] + (-(8 * s.Uvlinesize) - 8) : dest), cbp, isIntra, (i > 3 ? uvmv : s.CurPic.MotionVal[0] + ((s.BlockIndex[i] - 2 * s.B8Stride - 2 + v.BlocksOff) * 2)), (i > 3 ? v.MvF[0] + (s.BlockIndex[i] - s.MbStride - 1 + v.MbOff) : v.MvF[0] + (s.BlockIndex[i] - 2 * s.B8Stride - 2 + v.BlocksOff)), ttblk, flags, i);
                }
                dest = s.Dest[0] - 16;
                cbp = v.Cbp + (s.MbX - 1);
                isIntra = v.IsIntra + (s.MbX - 1);
                uvmv = v.LumaMv + ((s.MbX - 1) * 2);
                ttblk = v.Ttblk + (s.MbX - 1);
                flags = (uint)(s.MbY == s.StartMbY ? TOP_EDGE | BOTTOM_EDGE : BOTTOM_EDGE);
                for (i = 0; i < blockCount; i++)
                    Vc1PVLoopFilter(v, (i > 3 ? s.Dest[i - 3] - 8 : dest), cbp, isIntra, (i > 3 ? uvmv : s.CurPic.MotionVal[0] + ((s.BlockIndex[i] - 2 + v.BlocksOff) * 2)), (i > 3 ? v.MvF[0] + (s.BlockIndex[i] - 1 + v.MbOff) : v.MvF[0] + (s.BlockIndex[i] - 2 + v.BlocksOff)), ttblk, flags, i);
            }
            if (s.MbX == s.MbWidth - 1)
            {
                if (s.MbY >= s.StartMbY + 1)
                {
                    dest = s.Dest[0] + -(16 * s.Linesize);
                    cbp = v.Cbp + (s.MbX - s.MbStride);
                    isIntra = v.IsIntra + (s.MbX - s.MbStride);
                    uvmv = v.LumaMv + ((s.MbX - s.MbStride) * 2);
                    ttblk = v.Ttblk + (s.MbX - s.MbStride);
                    flags = (uint)(s.MbY == s.StartMbY + 1 ? TOP_EDGE : 0);
                    for (i = 0; i < blockCount; i++)
                        Vc1PVLoopFilter(v, (i > 3 ? s.Dest[i - 3] + -(8 * s.Uvlinesize) : dest), cbp, isIntra, (i > 3 ? uvmv : s.CurPic.MotionVal[0] + ((s.BlockIndex[i] - 2 * s.B8Stride + v.BlocksOff) * 2)), (i > 3 ? v.MvF[0] + (s.BlockIndex[i] - s.MbStride + v.MbOff) : v.MvF[0] + (s.BlockIndex[i] - 2 * s.B8Stride + v.BlocksOff)), ttblk, flags, i);
                }
                dest = s.Dest[0];
                cbp = v.Cbp + s.MbX;
                isIntra = v.IsIntra + s.MbX;
                uvmv = v.LumaMv + s.MbX * 2;
                ttblk = v.Ttblk + s.MbX;
                flags = (uint)(s.MbY == s.StartMbY ? TOP_EDGE | BOTTOM_EDGE : BOTTOM_EDGE);
                for (i = 0; i < blockCount; i++)
                    Vc1PVLoopFilter(v, (i > 3 ? s.Dest[i - 3] : dest), cbp, isIntra, (i > 3 ? uvmv : s.CurPic.MotionVal[0] + ((s.BlockIndex[i] + v.BlocksOff) * 2)), (i > 3 ? v.MvF[0] + (s.BlockIndex[i] + v.MbOff) : v.MvF[0] + (s.BlockIndex[i] + v.BlocksOff)), ttblk, flags, i);
            }
        }

        if (s.MbY >= s.StartMbY + 2)
        {
            if (s.MbX >= 2)
            {
                dest = s.Dest[0] + (-(32 * s.Linesize) - 32);
                cbp = v.Cbp + (s.MbX - 2 * s.MbStride - 2);
                isIntra = v.IsIntra + (s.MbX - 2 * s.MbStride - 2);
                uvmv = v.LumaMv + ((s.MbX - 2 * s.MbStride - 2) * 2);
                ttblk = v.Ttblk + (s.MbX - 2 * s.MbStride - 2);
                flags = (uint)(s.MbX == 2 ? LEFT_EDGE : 0);
                for (i = 0; i < blockCount; i++)
                    Vc1PHLoopFilter(v, (i > 3 ? s.Dest[i - 3] + (-(16 * s.Uvlinesize) - 16) : dest), cbp, isIntra, (i > 3 ? uvmv : s.CurPic.MotionVal[0] + ((s.BlockIndex[i] - 4 * s.B8Stride - 4 + v.BlocksOff) * 2)), (i > 3 ? v.MvF[0] + (s.BlockIndex[i] - 2 * s.MbStride - 2 + v.MbOff) : v.MvF[0] + (s.BlockIndex[i] - 4 * s.B8Stride - 4 + v.BlocksOff)), ttblk, flags, i);
            }
            if (s.MbX == s.MbWidth - 1)
            {
                if (s.MbX >= 1)
                {
                    dest = s.Dest[0] + (-(32 * s.Linesize) - 16);
                    cbp = v.Cbp + (s.MbX - 2 * s.MbStride - 1);
                    isIntra = v.IsIntra + (s.MbX - 2 * s.MbStride - 1);
                    uvmv = v.LumaMv + ((s.MbX - 2 * s.MbStride - 1) * 2);
                    ttblk = v.Ttblk + (s.MbX - 2 * s.MbStride - 1);
                    flags = (uint)(s.MbX == 1 ? LEFT_EDGE : 0);
                    for (i = 0; i < blockCount; i++)
                        Vc1PHLoopFilter(v, (i > 3 ? s.Dest[i - 3] + (-(16 * s.Uvlinesize) - 8) : dest), cbp, isIntra, (i > 3 ? uvmv : s.CurPic.MotionVal[0] + ((s.BlockIndex[i] - 4 * s.B8Stride - 2 + v.BlocksOff) * 2)), (i > 3 ? v.MvF[0] + (s.BlockIndex[i] - 2 * s.MbStride - 1 + v.MbOff) : v.MvF[0] + (s.BlockIndex[i] - 4 * s.B8Stride - 2 + v.BlocksOff)), ttblk, flags, i);
                }
                dest = s.Dest[0] + -(32 * s.Linesize);
                cbp = v.Cbp + (s.MbX - 2 * s.MbStride);
                isIntra = v.IsIntra + (s.MbX - 2 * s.MbStride);
                uvmv = v.LumaMv + ((s.MbX - 2 * s.MbStride) * 2);
                ttblk = v.Ttblk + (s.MbX - 2 * s.MbStride);
                flags = (uint)(s.MbX != 0 ? RIGHT_EDGE : LEFT_EDGE | RIGHT_EDGE);
                for (i = 0; i < blockCount; i++)
                    Vc1PHLoopFilter(v, (i > 3 ? s.Dest[i - 3] + -(16 * s.Uvlinesize) : dest), cbp, isIntra, (i > 3 ? uvmv : s.CurPic.MotionVal[0] + ((s.BlockIndex[i] - 4 * s.B8Stride + v.BlocksOff) * 2)), (i > 3 ? v.MvF[0] + (s.BlockIndex[i] - 2 * s.MbStride + v.MbOff) : v.MvF[0] + (s.BlockIndex[i] - 4 * s.B8Stride + v.BlocksOff)), ttblk, flags, i);
            }
        }
        if (s.MbY == s.EndMbY - 1)
        {
            if (s.MbY >= s.StartMbY + 1)
            {
                if (s.MbX >= 2)
                {
                    dest = s.Dest[0] + (-(16 * s.Linesize) - 32);
                    cbp = v.Cbp + (s.MbX - s.MbStride - 2);
                    isIntra = v.IsIntra + (s.MbX - s.MbStride - 2);
                    uvmv = v.LumaMv + ((s.MbX - s.MbStride - 2) * 2);
                    ttblk = v.Ttblk + (s.MbX - s.MbStride - 2);
                    flags = (uint)(s.MbX == 2 ? LEFT_EDGE : 0);
                    for (i = 0; i < blockCount; i++)
                        Vc1PHLoopFilter(v, (i > 3 ? s.Dest[i - 3] + (-(8 * s.Uvlinesize) - 16) : dest), cbp, isIntra, (i > 3 ? uvmv : s.CurPic.MotionVal[0] + ((s.BlockIndex[i] - 2 * s.B8Stride - 4 + v.BlocksOff) * 2)), (i > 3 ? v.MvF[0] + (s.BlockIndex[i] - s.MbStride - 2 + v.MbOff) : v.MvF[0] + (s.BlockIndex[i] - 2 * s.B8Stride - 4 + v.BlocksOff)), ttblk, flags, i);
                }
                if (s.MbX == s.MbWidth - 1)
                {
                    if (s.MbX >= 1)
                    {
                        dest = s.Dest[0] + (-(16 * s.Linesize) - 16);
                        cbp = v.Cbp + (s.MbX - s.MbStride - 1);
                        isIntra = v.IsIntra + (s.MbX - s.MbStride - 1);
                        uvmv = v.LumaMv + ((s.MbX - s.MbStride - 1) * 2);
                        ttblk = v.Ttblk + (s.MbX - s.MbStride - 1);
                        flags = (uint)(s.MbX == 1 ? LEFT_EDGE : 0);
                        for (i = 0; i < blockCount; i++)
                            Vc1PHLoopFilter(v, (i > 3 ? s.Dest[i - 3] + (-(8 * s.Uvlinesize) - 8) : dest), cbp, isIntra, (i > 3 ? uvmv : s.CurPic.MotionVal[0] + ((s.BlockIndex[i] - 2 * s.B8Stride - 2 + v.BlocksOff) * 2)), (i > 3 ? v.MvF[0] + (s.BlockIndex[i] - s.MbStride - 1 + v.MbOff) : v.MvF[0] + (s.BlockIndex[i] - 2 * s.B8Stride - 2 + v.BlocksOff)), ttblk, flags, i);
                    }
                    dest = s.Dest[0] + -(16 * s.Linesize);
                    cbp = v.Cbp + (s.MbX - s.MbStride);
                    isIntra = v.IsIntra + (s.MbX - s.MbStride);
                    uvmv = v.LumaMv + ((s.MbX - s.MbStride) * 2);
                    ttblk = v.Ttblk + (s.MbX - s.MbStride);
                    flags = (uint)(s.MbX != 0 ? RIGHT_EDGE : LEFT_EDGE | RIGHT_EDGE);
                    for (i = 0; i < blockCount; i++)
                        Vc1PHLoopFilter(v, (i > 3 ? s.Dest[i - 3] + -(8 * s.Uvlinesize) : dest), cbp, isIntra, (i > 3 ? uvmv : s.CurPic.MotionVal[0] + ((s.BlockIndex[i] - 2 * s.B8Stride + v.BlocksOff) * 2)), (i > 3 ? v.MvF[0] + (s.BlockIndex[i] - s.MbStride + v.MbOff) : v.MvF[0] + (s.BlockIndex[i] - 2 * s.B8Stride + v.BlocksOff)), ttblk, flags, i);
                }
            }
            if (s.MbX >= 2)
            {
                dest = s.Dest[0] - 32;
                cbp = v.Cbp + (s.MbX - 2);
                isIntra = v.IsIntra + (s.MbX - 2);
                uvmv = v.LumaMv + ((s.MbX - 2) * 2);
                ttblk = v.Ttblk + (s.MbX - 2);
                flags = (uint)(s.MbX == 2 ? LEFT_EDGE : 0);
                for (i = 0; i < blockCount; i++)
                    Vc1PHLoopFilter(v, (i > 3 ? s.Dest[i - 3] - 16 : dest), cbp, isIntra, (i > 3 ? uvmv : s.CurPic.MotionVal[0] + ((s.BlockIndex[i] - 4 + v.BlocksOff) * 2)), (i > 3 ? v.MvF[0] + (s.BlockIndex[i] - 2 + v.MbOff) : v.MvF[0] + (s.BlockIndex[i] - 4 + v.BlocksOff)), ttblk, flags, i);
            }
            if (s.MbX == s.MbWidth - 1)
            {
                if (s.MbX >= 1)
                {
                    dest = s.Dest[0] - 16;
                    cbp = v.Cbp + (s.MbX - 1);
                    isIntra = v.IsIntra + (s.MbX - 1);
                    uvmv = v.LumaMv + ((s.MbX - 1) * 2);
                    ttblk = v.Ttblk + (s.MbX - 1);
                    flags = (uint)(s.MbX == 1 ? LEFT_EDGE : 0);
                    for (i = 0; i < blockCount; i++)
                        Vc1PHLoopFilter(v, (i > 3 ? s.Dest[i - 3] - 8 : dest), cbp, isIntra, (i > 3 ? uvmv : s.CurPic.MotionVal[0] + ((s.BlockIndex[i] - 2 + v.BlocksOff) * 2)), (i > 3 ? v.MvF[0] + (s.BlockIndex[i] - 1 + v.MbOff) : v.MvF[0] + (s.BlockIndex[i] - 2 + v.BlocksOff)), ttblk, flags, i);
                }
                dest = s.Dest[0];
                cbp = v.Cbp + s.MbX;
                isIntra = v.IsIntra + s.MbX;
                uvmv = v.LumaMv + s.MbX * 2;
                ttblk = v.Ttblk + s.MbX;
                flags = (uint)(s.MbX != 0 ? RIGHT_EDGE : LEFT_EDGE | RIGHT_EDGE);
                for (i = 0; i < blockCount; i++)
                    Vc1PHLoopFilter(v, (i > 3 ? s.Dest[i - 3] : dest), cbp, isIntra, (i > 3 ? uvmv : s.CurPic.MotionVal[0] + ((s.BlockIndex[i] + v.BlocksOff) * 2)), (i > 3 ? v.MvF[0] + (s.BlockIndex[i] + v.MbOff) : v.MvF[0] + (s.BlockIndex[i] + v.BlocksOff)), ttblk, flags, i);
            }
        }
    }

    internal static void Vc1PHIntfrLoopFilter(VC1Context v, HPtr<byte> dest, HPtr<int> ttblk, uint flags, byte fieldtx, int blockNum)
    {
        MpvCtx s = v.S;
        int pq = v.Pq;
        int tt = 0;
        int linesize = blockNum > 3 ? s.Uvlinesize : s.Linesize;
        HPtr<byte> dst = default;

        if (blockNum > 3)
            dst = dest;
        else
            dst = dest + ((blockNum & 2) * 4 * s.Linesize + (blockNum & 1) * 8);

        tt = ttblk[0] >> blockNum * 4 & 15;
        if (blockNum < 4)
        {
            if (fieldtx != 0)
            {
                if (blockNum < 2)
                {
                    if (tt == TT_4X4 || tt == TT_4X8)
                        v.Vc1dsp.Vc1HLoopFilter8(dst + 4, 2 * linesize, pq);
                    if ((flags & (uint)RIGHT_EDGE) == 0 || blockNum == 0)
                        v.Vc1dsp.Vc1HLoopFilter8(dst + 8, 2 * linesize, pq);
                }
                else
                {
                    if (tt == TT_4X4 || tt == TT_4X8)
                        v.Vc1dsp.Vc1HLoopFilter8(dst + (-(7 * linesize) + 4), 2 * linesize, pq);
                    if ((flags & (uint)RIGHT_EDGE) == 0 || blockNum == 2)
                        v.Vc1dsp.Vc1HLoopFilter8(dst + (-(7 * linesize) + 8), 2 * linesize, pq);
                }
            }
            else
            {
                if (tt == TT_4X4 || tt == TT_4X8)
                {
                    v.Vc1dsp.Vc1HLoopFilter4(dst + 4, 2 * linesize, pq);
                    v.Vc1dsp.Vc1HLoopFilter4(dst + (linesize + 4), 2 * linesize, pq);
                }
                if ((flags & (uint)RIGHT_EDGE) == 0 || (blockNum & 5) == 0)
                {
                    v.Vc1dsp.Vc1HLoopFilter4(dst + 8, 2 * linesize, pq);
                    v.Vc1dsp.Vc1HLoopFilter4(dst + (linesize + 8), 2 * linesize, pq);
                }
            }
        }
        else
        {
            if (tt == TT_4X4 || tt == TT_4X8)
            {
                v.Vc1dsp.Vc1HLoopFilter4(dst + 4, 2 * linesize, pq);
                v.Vc1dsp.Vc1HLoopFilter4(dst + (linesize + 4), 2 * linesize, pq);
            }
            if ((flags & (uint)RIGHT_EDGE) == 0)
            {
                v.Vc1dsp.Vc1HLoopFilter4(dst + 8, 2 * linesize, pq);
                v.Vc1dsp.Vc1HLoopFilter4(dst + (linesize + 8), 2 * linesize, pq);
            }
        }
    }

    internal static void Vc1PVIntfrLoopFilter(VC1Context v, HPtr<byte> dest, HPtr<int> ttblk, uint flags, byte fieldtx, int blockNum)
    {
        MpvCtx s = v.S;
        int pq = v.Pq;
        int tt = 0;
        int linesize = blockNum > 3 ? s.Uvlinesize : s.Linesize;
        HPtr<byte> dst = default;

        if (blockNum > 3)
            dst = dest;
        else
            dst = dest + ((blockNum & 2) * 4 * s.Linesize + (blockNum & 1) * 8);

        tt = ttblk[0] >> blockNum * 4 & 15;
        if (blockNum < 4)
        {
            if (fieldtx != 0)
            {
                if (blockNum < 2)
                {
                    if (tt == TT_4X4 || tt == TT_8X4)
                        v.Vc1dsp.Vc1VLoopFilter8(dst + 8 * linesize, 2 * linesize, pq);
                    if ((flags & (uint)BOTTOM_EDGE) == 0)
                        v.Vc1dsp.Vc1VLoopFilter8(dst + 16 * linesize, 2 * linesize, pq);
                }
                else
                {
                    if (tt == TT_4X4 || tt == TT_8X4)
                        v.Vc1dsp.Vc1VLoopFilter8(dst + linesize, 2 * linesize, pq);
                    if ((flags & (uint)BOTTOM_EDGE) == 0)
                        v.Vc1dsp.Vc1VLoopFilter8(dst + 9 * linesize, 2 * linesize, pq);
                }
            }
            else
            {
                if (blockNum < 2)
                {
                    if ((flags & (uint)TOP_EDGE) == 0 && (tt == TT_4X4 || tt == TT_8X4))
                    {
                        v.Vc1dsp.Vc1VLoopFilter8(dst + 4 * linesize, 2 * linesize, pq);
                        v.Vc1dsp.Vc1VLoopFilter8(dst + 5 * linesize, 2 * linesize, pq);
                    }
                    v.Vc1dsp.Vc1VLoopFilter8(dst + 8 * linesize, 2 * linesize, pq);
                    v.Vc1dsp.Vc1VLoopFilter8(dst + 9 * linesize, 2 * linesize, pq);
                }
                else if ((flags & (uint)BOTTOM_EDGE) == 0)
                {
                    if (tt == TT_4X4 || tt == TT_8X4)
                    {
                        v.Vc1dsp.Vc1VLoopFilter8(dst + 4 * linesize, 2 * linesize, pq);
                        v.Vc1dsp.Vc1VLoopFilter8(dst + 5 * linesize, 2 * linesize, pq);
                    }
                    v.Vc1dsp.Vc1VLoopFilter8(dst + 8 * linesize, 2 * linesize, pq);
                    v.Vc1dsp.Vc1VLoopFilter8(dst + 9 * linesize, 2 * linesize, pq);
                }
            }
        }
        else
        {
            if ((flags & (uint)BOTTOM_EDGE) == 0)
            {
                if ((flags & (uint)TOP_EDGE) == 0 && (tt == TT_4X4 || tt == TT_8X4))
                {
                    v.Vc1dsp.Vc1VLoopFilter8(dst + 4 * linesize, 2 * linesize, pq);
                    v.Vc1dsp.Vc1VLoopFilter8(dst + 5 * linesize, 2 * linesize, pq);
                }
                v.Vc1dsp.Vc1VLoopFilter8(dst + 8 * linesize, 2 * linesize, pq);
                v.Vc1dsp.Vc1VLoopFilter8(dst + 9 * linesize, 2 * linesize, pq);
            }
        }
    }

    internal static void Vc1PIntfrLoopFilter(VC1Context v)
    {
        MpvCtx s = v.S;
        int blockCount = false ? 4 : 6;
        int mbPos = s.MbX + s.MbY * s.MbStride;
        HPtr<byte> dest = default;
        HPtr<int> ttblk = default;
        uint flags = 0;
        byte fieldtx = 0;
        int i = 0;
        // Within a MB, the vertical loop filter always runs before the horizontal. To accomplish that, we run the V loop filter on all
        // applicable horizontal borders of the MB above the last overlap filtered MB. Then, we wait for the loop filter iteration on the next
        // row and next column to do H loop filter on all applicable vertical borders of this MB. Therefore, the loop filter trails by two
        // rows and one column relative to the overlap filter and two rows and two columns relative to the decoding loop.
        if (s.MbX != 0)
        {
            if (s.MbY >= s.StartMbY + 1)
            {
                dest = s.Dest[0] + (-(16 * s.Linesize) - 16);
                ttblk = v.Ttblk + (s.MbX - s.MbStride - 1);
                flags = (uint)(s.MbY == s.StartMbY + 1 ? TOP_EDGE : 0);
                fieldtx = v.FieldtxPlane[mbPos - s.MbStride - 1];
                for (i = 0; i < blockCount; i++)
                    Vc1PVIntfrLoopFilter(v, (i > 3 ? s.Dest[i - 3] + (-(8 * s.Uvlinesize) - 8) : dest), ttblk, flags, fieldtx, i);
            }
        }
        if (s.MbX == s.MbWidth - 1)
        {
            if (s.MbY >= s.StartMbY + 1)
            {
                dest = s.Dest[0] + -(16 * s.Linesize);
                ttblk = v.Ttblk + (s.MbX - s.MbStride);
                flags = (uint)(s.MbY == s.StartMbY + 1 ? TOP_EDGE : 0);
                fieldtx = v.FieldtxPlane[mbPos - s.MbStride];
                for (i = 0; i < blockCount; i++)
                    Vc1PVIntfrLoopFilter(v, (i > 3 ? s.Dest[i - 3] + -(8 * s.Uvlinesize) : dest), ttblk, flags, fieldtx, i);
            }
        }
        if (s.MbY == s.EndMbY - 1)
        {
            if (s.MbX != 0)
            {
                dest = s.Dest[0] - 16;
                ttblk = v.Ttblk + (s.MbX - 1);
                flags = (uint)(s.MbY == s.StartMbY ? TOP_EDGE | BOTTOM_EDGE : BOTTOM_EDGE);
                fieldtx = v.FieldtxPlane[mbPos - 1];
                for (i = 0; i < blockCount; i++)
                    Vc1PVIntfrLoopFilter(v, (i > 3 ? s.Dest[i - 3] - 8 : dest), ttblk, flags, fieldtx, i);
            }
            if (s.MbX == s.MbWidth - 1)
            {
                dest = s.Dest[0];
                ttblk = v.Ttblk + s.MbX;
                flags = (uint)(s.MbY == s.StartMbY ? TOP_EDGE | BOTTOM_EDGE : BOTTOM_EDGE);
                fieldtx = v.FieldtxPlane[mbPos];
                for (i = 0; i < blockCount; i++)
                    Vc1PVIntfrLoopFilter(v, (i > 3 ? s.Dest[i - 3] : dest), ttblk, flags, fieldtx, i);
            }
        }

        if (s.MbY >= s.StartMbY + 2)
        {
            if (s.MbX >= 2)
            {
                dest = s.Dest[0] + (-(32 * s.Linesize) - 32);
                ttblk = v.Ttblk + (s.MbX - 2 * s.MbStride - 2);
                flags = (uint)(s.MbX == 2 ? LEFT_EDGE : 0);
                fieldtx = v.FieldtxPlane[mbPos - 2 * s.MbStride - 2];
                for (i = 0; i < blockCount; i++)
                    Vc1PHIntfrLoopFilter(v, (i > 3 ? s.Dest[i - 3] + (-(16 * s.Uvlinesize) - 16) : dest), ttblk, flags, fieldtx, i);
            }
            if (s.MbX == s.MbWidth - 1)
            {
                if (s.MbX >= 1)
                {
                    dest = s.Dest[0] + (-(32 * s.Linesize) - 16);
                    ttblk = v.Ttblk + (s.MbX - 2 * s.MbStride - 1);
                    flags = (uint)(s.MbX == 1 ? LEFT_EDGE : 0);
                    fieldtx = v.FieldtxPlane[mbPos - 2 * s.MbStride - 1];
                    for (i = 0; i < blockCount; i++)
                        Vc1PHIntfrLoopFilter(v, (i > 3 ? s.Dest[i - 3] + (-(16 * s.Uvlinesize) - 8) : dest), ttblk, flags, fieldtx, i);
                }
                dest = s.Dest[0] + -(32 * s.Linesize);
                ttblk = v.Ttblk + (s.MbX - 2 * s.MbStride);
                flags = (uint)(s.MbX != 0 ? RIGHT_EDGE : LEFT_EDGE | RIGHT_EDGE);
                fieldtx = v.FieldtxPlane[mbPos - 2 * s.MbStride];
                for (i = 0; i < blockCount; i++)
                    Vc1PHIntfrLoopFilter(v, (i > 3 ? s.Dest[i - 3] + -(16 * s.Uvlinesize) : dest), ttblk, flags, fieldtx, i);
            }
        }
        if (s.MbY == s.EndMbY - 1)
        {
            if (s.MbY >= s.StartMbY + 1)
            {
                if (s.MbX >= 2)
                {
                    dest = s.Dest[0] + (-(16 * s.Linesize) - 32);
                    ttblk = v.Ttblk + (s.MbX - s.MbStride - 2);
                    flags = (uint)(s.MbX == 2 ? LEFT_EDGE : 0);
                    fieldtx = v.FieldtxPlane[mbPos - s.MbStride - 2];
                    for (i = 0; i < blockCount; i++)
                        Vc1PHIntfrLoopFilter(v, (i > 3 ? s.Dest[i - 3] + (-(8 * s.Uvlinesize) - 16) : dest), ttblk, flags, fieldtx, i);
                }
                if (s.MbX == s.MbWidth - 1)
                {
                    if (s.MbX >= 1)
                    {
                        dest = s.Dest[0] + (-(16 * s.Linesize) - 16);
                        ttblk = v.Ttblk + (s.MbX - s.MbStride - 1);
                        flags = (uint)(s.MbX == 1 ? LEFT_EDGE : 0);
                        fieldtx = v.FieldtxPlane[mbPos - s.MbStride - 1];
                        for (i = 0; i < blockCount; i++)
                            Vc1PHIntfrLoopFilter(v, (i > 3 ? s.Dest[i - 3] + (-(8 * s.Uvlinesize) - 8) : dest), ttblk, flags, fieldtx, i);
                    }
                    dest = s.Dest[0] + -(16 * s.Linesize);
                    ttblk = v.Ttblk + (s.MbX - s.MbStride);
                    flags = (uint)(s.MbX != 0 ? RIGHT_EDGE : LEFT_EDGE | RIGHT_EDGE);
                    fieldtx = v.FieldtxPlane[mbPos - s.MbStride];
                    for (i = 0; i < blockCount; i++)
                        Vc1PHIntfrLoopFilter(v, (i > 3 ? s.Dest[i - 3] + -(8 * s.Uvlinesize) : dest), ttblk, flags, fieldtx, i);
                }
            }
            if (s.MbX >= 2)
            {
                dest = s.Dest[0] - 32;
                ttblk = v.Ttblk + (s.MbX - 2);
                flags = (uint)(s.MbX == 2 ? LEFT_EDGE : 0);
                fieldtx = v.FieldtxPlane[mbPos - 2];
                for (i = 0; i < blockCount; i++)
                    Vc1PHIntfrLoopFilter(v, (i > 3 ? s.Dest[i - 3] - 16 : dest), ttblk, flags, fieldtx, i);
            }
            if (s.MbX == s.MbWidth - 1)
            {
                if (s.MbX >= 1)
                {
                    dest = s.Dest[0] - 16;
                    ttblk = v.Ttblk + (s.MbX - 1);
                    flags = (uint)(s.MbX == 1 ? LEFT_EDGE : 0);
                    fieldtx = v.FieldtxPlane[mbPos - 1];
                    for (i = 0; i < blockCount; i++)
                        Vc1PHIntfrLoopFilter(v, (i > 3 ? s.Dest[i - 3] - 8 : dest), ttblk, flags, fieldtx, i);
                }
                dest = s.Dest[0];
                ttblk = v.Ttblk + s.MbX;
                flags = (uint)(s.MbX != 0 ? RIGHT_EDGE : LEFT_EDGE | RIGHT_EDGE);
                fieldtx = v.FieldtxPlane[mbPos];
                for (i = 0; i < blockCount; i++)
                    Vc1PHIntfrLoopFilter(v, (i > 3 ? s.Dest[i - 3] : dest), ttblk, flags, fieldtx, i);
            }
        }
    }

    internal static void Vc1BHIntfiLoopFilter(VC1Context v, HPtr<byte> dest, HPtr<uint> cbp, HPtr<int> ttblk, uint flags, int blockNum)
    {
        MpvCtx s = v.S;
        int pq = v.Pq;
        HPtr<byte> dst = default;
        uint blockCbp = cbp[0] >> blockNum * 4;
        int tt = 0;
        int idx = 0, linesize = blockNum > 3 ? s.Uvlinesize : s.Linesize;

        if (blockNum > 3)
            dst = dest;
        else
            dst = dest + ((blockNum & 2) * 4 * s.Linesize + (blockNum & 1) * 8);

        if ((flags & (uint)RIGHT_EDGE) == 0 || (blockNum & 5) == 0)
            v.Vc1dsp.Vc1HLoopFilter8(dst + 8, linesize, pq);

        tt = ttblk[0] >> blockNum * 4 & 15;
        if (tt == TT_4X4 || tt == TT_4X8)
        {
            idx = (int)((blockCbp | blockCbp >> 1) & 5u);
            if ((idx & 1) != 0)
                v.Vc1dsp.Vc1HLoopFilter4(dst + (4 * linesize + 4), linesize, pq);
            if ((idx & 4) != 0)
                v.Vc1dsp.Vc1HLoopFilter4(dst + 4, linesize, pq);
        }
    }

    internal static void Vc1BVIntfiLoopFilter(VC1Context v, HPtr<byte> dest, HPtr<uint> cbp, HPtr<int> ttblk, uint flags, int blockNum)
    {
        MpvCtx s = v.S;
        int pq = v.Pq;
        HPtr<byte> dst = default;
        uint blockCbp = cbp[0] >> blockNum * 4;
        int tt = 0;
        int idx = 0, linesize = blockNum > 3 ? s.Uvlinesize : s.Linesize;

        if (blockNum > 3)
            dst = dest;
        else
            dst = dest + ((blockNum & 2) * 4 * s.Linesize + (blockNum & 1) * 8);

        if ((flags & (uint)BOTTOM_EDGE) == 0 || blockNum < 2)
            v.Vc1dsp.Vc1VLoopFilter8(dst + 8 * linesize, linesize, pq);

        tt = ttblk[0] >> blockNum * 4 & 15;
        if (tt == TT_4X4 || tt == TT_8X4)
        {
            idx = (int)((blockCbp | blockCbp >> 2) & 3u);
            if ((idx & 1) != 0)
                v.Vc1dsp.Vc1VLoopFilter4(dst + (4 * linesize + 4), linesize, pq);
            if ((idx & 2) != 0)
                v.Vc1dsp.Vc1VLoopFilter4(dst + 4 * linesize, linesize, pq);
        }
    }

    internal static void Vc1BIntfiLoopFilter(VC1Context v)
    {
        MpvCtx s = v.S;
        int blockCount = false ? 4 : 6;
        HPtr<byte> dest = default;
        HPtr<uint> cbp = default;
        HPtr<int> ttblk = default;
        uint flags = 0u;
        int i = 0;
        // Within a MB, the vertical loop filter always runs before the horizontal. To accomplish that, we run the V loop filter on all
        // applicable horizontal borders of the MB above the currently decoded MB. Then, we wait for the next loop filter iteration to do H
        // loop filter on all applicable vertical borders of this MB. Therefore, the loop filter trails by one row and one column relative to
        // the decoding loop.
        if (s.FirstSliceLine == 0)
        {
            dest = s.Dest[0] + -(16 * s.Linesize);
            cbp = v.Cbp + (s.MbX - s.MbStride);
            ttblk = v.Ttblk + (s.MbX - s.MbStride);
            flags = (uint)(s.MbY == s.StartMbY + 1 ? TOP_EDGE : 0);
            for (i = 0; i < blockCount; i++)
                Vc1BVIntfiLoopFilter(v, (i > 3 ? s.Dest[i - 3] + -(8 * s.Uvlinesize) : dest), cbp, ttblk, flags, i);
        }
        if (s.MbY == s.EndMbY - 1)
        {
            dest = s.Dest[0];
            cbp = v.Cbp + s.MbX;
            ttblk = v.Ttblk + s.MbX;
            flags = (uint)(s.FirstSliceLine != 0 ? TOP_EDGE | BOTTOM_EDGE : BOTTOM_EDGE);
            for (i = 0; i < blockCount; i++)
                Vc1BVIntfiLoopFilter(v, (i > 3 ? s.Dest[i - 3] : dest), cbp, ttblk, flags, i);
        }

        if (s.FirstSliceLine == 0)
        {
            dest = s.Dest[0] + (-(16 * s.Linesize) - 16);
            cbp = v.Cbp + (s.MbX - s.MbStride - 1);
            ttblk = v.Ttblk + (s.MbX - s.MbStride - 1);
            if (s.MbX != 0)
            {
                flags = (uint)(s.MbX == 1 ? LEFT_EDGE : 0);
                for (i = 0; i < blockCount; i++)
                    Vc1BHIntfiLoopFilter(v, (i > 3 ? s.Dest[i - 3] + (-(8 * s.Uvlinesize) - 8) : dest), cbp, ttblk, flags, i);
            }
            if (s.MbX == s.MbWidth - 1)
            {
                dest += 16;
                cbp++;
                ttblk++;
                flags = (uint)(s.MbX == 0 ? LEFT_EDGE | RIGHT_EDGE : RIGHT_EDGE);
                for (i = 0; i < blockCount; i++)
                    Vc1BHIntfiLoopFilter(v, (i > 3 ? s.Dest[i - 3] + -(8 * s.Uvlinesize) : dest), cbp, ttblk, flags, i);
            }
        }
        if (s.MbY == s.EndMbY - 1)
        {
            dest = s.Dest[0] - 16;
            cbp = v.Cbp + (s.MbX - 1);
            ttblk = v.Ttblk + (s.MbX - 1);
            if (s.MbX != 0)
            {
                flags = (uint)(s.MbX == 1 ? LEFT_EDGE : 0);
                for (i = 0; i < blockCount; i++)
                    Vc1BHIntfiLoopFilter(v, (i > 3 ? s.Dest[i - 3] - 8 : dest), cbp, ttblk, flags, i);
            }
            if (s.MbX == s.MbWidth - 1)
            {
                dest += 16;
                cbp++;
                ttblk++;
                flags = (uint)(s.MbX == 0 ? LEFT_EDGE | RIGHT_EDGE : RIGHT_EDGE);
                for (i = 0; i < blockCount; i++)
                    Vc1BHIntfiLoopFilter(v, (i > 3 ? s.Dest[i - 3] : dest), cbp, ttblk, flags, i);
            }
        }
    }
}
