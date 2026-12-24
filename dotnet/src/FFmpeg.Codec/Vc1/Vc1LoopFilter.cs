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

    /// <summary>
    /// vc1_p_h_loop_filter for the six blocks of the macroblock dx columns to the left and dy rows above the current one: the vertical
    /// edges inside, and the right one unless the macroblock is the last of the row. Bits n * 4 .. n * 4 + 3 of a word belong to block n.
    /// </summary>
    private static void Vc1PHLoopFilter(VC1Context v, int dx, int dy, bool rightEdge)
    {
        MpvCtx s = v.S;
        int pos = s.MbX - dy * s.MbStride - dx, pq = v.Pq;
        uint cbp = v.Cbp[pos], next = cbp >> 4 & 0x0F0F;
        int intra = v.IsIntra[pos], tt = v.Ttblk[pos], outer = rightEdge ? 5 : 0x3F;
        intra |= intra >> 1 & 5;
        if (!rightEdge)
        {
            uint c = v.Cbp[pos + 1];
            int n = v.IsIntra[pos + 1];
            next |= c << 4 & 0xF0F0 | c & 0xFF0000;
            intra |= n << 1 & 10 | n & 0x30;
        }
        intra &= outer;
        int moved = Moved(v, pos, dx, dy, outer, 1, 1);
        uint edges = (cbp | next >> 1) & 0x555555;
        intra |= moved;
        if ((intra | (int)(cbp | edges)) == 0) return;
        for (int p = 0; p < 3; p++)
        {
            int n0 = p == 2 ? 4 : p, n1 = p == 2 ? 5 : p + 2;
            bool both = (intra >> n0 & intra >> n1 & 1) != 0;
            if (both)
            {
                HPtr<byte> d0 = BlockOf(s, n0, dx, dy, out int linesize) + 8, d1 = BlockOf(s, n1, dx, dy, out _) + 8;
                Vc1Dsp.Vc1HLoopFilter8x2(d0, d1, linesize, pq);
            }
            for (int k = 0; k < 2; k++)
            {
                int i = k == 0 ? n0 : n1;
                uint c = cbp >> 4 * i, e = edges >> 4 * i;
                bool all = !both && (intra >> i & 1) != 0, part = !both && !all && (outer >> i & 1) != 0 && (e & 5) != 0;
                bool half = (c & 15) != 0 && (tt >> 4 * i & 15) is TT_4X4 or TT_4X8;
                if (!(all | half | part)) continue;
                var dst = BlockOf(s, i, dx, dy, out int linesize);
                if (all) v.Vc1dsp.Vc1HLoopFilter8(dst + 8, linesize, pq);
                if (part)
                {
                    if ((e & 1) != 0) v.Vc1dsp.Vc1HLoopFilter4(dst + (4 * linesize + 8), linesize, pq);
                    if ((e & 4) != 0) v.Vc1dsp.Vc1HLoopFilter4(dst + 8, linesize, pq);
                }
                if (!half) continue;
                if ((c & 3) != 0) v.Vc1dsp.Vc1HLoopFilter4(dst + (4 * linesize + 4), linesize, pq);
                if ((c & 12) != 0) v.Vc1dsp.Vc1HLoopFilter4(dst + 4, linesize, pq);
            }
        }
    }

    /// <summary>vc1_p_v_loop_filter for the six blocks of a macroblock: the horizontal edges inside, and the lower one.</summary>
    private static void Vc1PVLoopFilter(VC1Context v, int dx, int dy, bool bottomEdge)
    {
        MpvCtx s = v.S;
        int pos = s.MbX - dy * s.MbStride - dx, pq = v.Pq;
        uint cbp = v.Cbp[pos], next = cbp >> 8 & 0xFF;
        int intra = v.IsIntra[pos], tt = v.Ttblk[pos], outer = bottomEdge ? 3 : 0x3F;
        intra |= intra >> 2 & 3;
        if (!bottomEdge)
        {
            uint c = v.Cbp[pos + s.MbStride];
            int n = v.IsIntra[pos + s.MbStride];
            next |= c << 8 & 0xFF00 | c & 0xFF0000;
            intra |= n << 2 & 12 | n & 0x30;
        }
        intra &= outer;
        int moved = Moved(v, pos, dx, dy, outer, s.B8Stride, s.MbStride);
        uint edges = (cbp | next >> 2) & 0x333333;
        intra |= moved;
        if ((intra | (int)(cbp | edges)) == 0) return;
        for (int p = 0; p < 3; p++)
        {
            int n0 = 2 * p, n1 = 2 * p + 1;
            bool both = (intra >> n0 & intra >> n1 & 1) != 0;
            if (both)
            {
                HPtr<byte> d0 = BlockOf(s, n0, dx, dy, out int linesize), d1 = BlockOf(s, n1, dx, dy, out _);
                Vc1Dsp.Vc1VLoopFilter8x2(d0 + 8 * linesize, d1 + 8 * linesize, linesize, pq);
            }
            for (int k = 0; k < 2; k++)
            {
                int i = k == 0 ? n0 : n1;
                uint c = cbp >> 4 * i, e = edges >> 4 * i;
                bool all = !both && (intra >> i & 1) != 0, part = !both && !all && (outer >> i & 1) != 0 && (e & 3) != 0;
                bool half = (c & 15) != 0 && (tt >> 4 * i & 15) is TT_4X4 or TT_8X4;
                if (!(all | half | part)) continue;
                var dst = BlockOf(s, i, dx, dy, out int linesize);
                if (all) v.Vc1dsp.Vc1VLoopFilter8(dst + 8 * linesize, linesize, pq);
                if (part)
                {
                    if ((e & 1) != 0) v.Vc1dsp.Vc1VLoopFilter4(dst + (8 * linesize + 4), linesize, pq);
                    if ((e & 2) != 0) v.Vc1dsp.Vc1VLoopFilter4(dst + 8 * linesize, linesize, pq);
                }
                if (!half) continue;
                if ((c & 5) != 0) v.Vc1dsp.Vc1VLoopFilter4(dst + (4 * linesize + 4), linesize, pq);
                if ((c & 10) != 0) v.Vc1dsp.Vc1VLoopFilter4(dst + 4 * linesize, linesize, pq);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static HPtr<byte> BlockOf(MpvCtx s, int i, int dx, int dy, out int linesize)
    {
        if (i > 3)
        {
            linesize = s.Uvlinesize;
            return s.Dest[i - 3] - (8 * dy * linesize + 8 * dx);
        }
        linesize = s.Linesize;
        return s.Dest[0] + (((i & 2) * 4 - 16 * dy) * linesize + (i & 1) * 8 - 16 * dx);
    }

    /// <summary>Bit n: block n and the one behind its edge have different motion vectors, or refer to different fields.</summary>
    private static int Moved(VC1Context v, int pos, int dx, int dy, int blocks, int lumaStep, int chromaStep)
    {
        MpvCtx s = v.S;
        int r = 0, shift = v.BlocksOff - 2 * dy * s.B8Stride - 2 * dx;
        var mv = s.CurPic.MotionVal[0].Rest();
        bool fields = v.Fcm == ILACE_FIELD;
        for (int i = 0; i < 4; i++)
        {
            if ((blocks >> i & 1) == 0) continue;
            int o = s.BlockIndex[i] + shift, p = o + lumaStep;
            if (mv[2 * o] != mv[2 * p] || mv[2 * o + 1] != mv[2 * p + 1] || fields && v.MvF[0][o] != v.MvF[0][p]) r |= 1 << i;
        }
        if ((blocks & 0x30) == 0) return r;
        int c = pos, d = c + chromaStep;
        if (v.LumaMv[2 * c] != v.LumaMv[2 * d] || v.LumaMv[2 * c + 1] != v.LumaMv[2 * d + 1]) return r | 0x30;
        if (!fields) return r;
        for (int i = 4; i < 6; i++)
        {
            int o = s.BlockIndex[i] - dy * s.MbStride - dx + v.MbOff;
            if (v.MvF[0][o] != v.MvF[0][o + chromaStep]) r |= 1 << i;
        }
        return r;
    }

    /// <summary>
    /// Within a MB, the vertical loop filter always runs before the horizontal. To accomplish that, we run the V loop filter on all
    /// applicable horizontal borders of the MB above the last overlap filtered MB. Then, we wait for the next loop filter iteration to do
    /// H loop filter on all applicable vertical borders of this MB. Therefore, the loop filter trails by one row and one column relative
    /// to the overlap filter and two rows and two columns relative to the decoding loop.
    /// </summary>
    internal static void Vc1PLoopFilter(VC1Context v)
    {
        MpvCtx s = v.S;
        int x = s.MbX, row = s.MbY - s.StartMbY;
        bool last = x == s.MbWidth - 1, end = s.MbY == s.EndMbY - 1;
        if (row >= 2)
        {
            if (x != 0) Vc1PVLoopFilter(v, 1, 2, false);
            if (last) Vc1PVLoopFilter(v, 0, 2, false);
        }
        if (end)
        {
            for (int dx = x != 0 ? 1 : 0; dx >= (last ? 0 : 1); dx--)
            {
                if (row >= 1) Vc1PVLoopFilter(v, dx, 1, false);
                Vc1PVLoopFilter(v, dx, 0, true);
            }
        }
        for (int dy = 2; dy >= (end ? 0 : 2); dy--)
        {
            if (row < dy) continue;
            if (x >= 2) Vc1PHLoopFilter(v, 2, dy, false);
            if (!last) continue;
            if (x >= 1) Vc1PHLoopFilter(v, 1, dy, false);
            Vc1PHLoopFilter(v, 0, dy, true);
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
