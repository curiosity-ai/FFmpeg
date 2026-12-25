// Port of openh264 codec/encoder/core/src/deblocking.cpp (BSD-2-Clause; Copyright (c) 2013, Cisco Systems). See licences/openh264.txt.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Codec.H264;

namespace FFmpeg.Codec.OpenH264;

/// <summary>Deblocks a whole picture, across slices, without offsets.</summary>
internal static class LoopFilter
{
    /// <summary>The tables start 52 entries before QP 0.</summary>
    private const int TableOffset = 52;

    public static void Run(Picture picture, Mb[] mbs, int mbWidth)
    {
        for (int i = 0; i < mbs.Length; i++)
        {
            var mb = mbs[i];
            int y = picture.Y + (mb.Y * picture.Stride + mb.X) * 16;
            int uv = (mb.Y * picture.StrideUv + mb.X) * 8;
            var left = mb.X > 0 ? mbs[i - 1] : null;
            var top = mb.Y > 0 ? mbs[i - mbWidth] : null;
            if (mb.IsIntra) FilterIntra(picture, mb, left, top, y, uv);
            else FilterInter(picture, mb, left, top, y, uv);
        }
    }

    private static void FilterIntra(Picture picture, Mb mb, Mb? left, Mb? top, int y, int uv)
    {
        const uint three = 0x03030303;
        int stride = picture.Stride, strideUv = picture.StrideUv;
        if (left != null) Edge(picture, false, y, uv, 0x04040404, Average(mb.LumaQp, left.LumaQp), Average(mb.ChromaQp, left.ChromaQp), true);
        for (int i = 1; i < 4; i++) Edge(picture, false, y + i * 4, uv + i * 2, three, mb.LumaQp, mb.ChromaQp, i == 2);
        if (top != null) Edge(picture, true, y, uv, 0x04040404, Average(mb.LumaQp, top.LumaQp), Average(mb.ChromaQp, top.ChromaQp), true);
        for (int i = 1; i < 4; i++) Edge(picture, true, y + i * 4 * stride, uv + i * 2 * strideUv, three, mb.LumaQp, mb.ChromaQp, i == 2);
    }

    private static int Average(int a, int b) => (a + b + 1) >> 1;

    private static void FilterInter(Picture picture, Mb mb, Mb? left, Mb? top, int y, int uv)
    {
        int stride = picture.Stride, strideUv = picture.StrideUv;
        ReadOnlySpan<sbyte> counts = mb.Counts;
        ReadOnlySpan<Mv> mvs = mb.Mvs;
        // Skipped macroblocks have one vector and no coefficients.
        bool inside = mb.Type != MbType.Skip;
        Vector128<uint> columns = default, rows = default;
        bool single = mb.Type == MbType.Inter16x16;
        if (single)
        {
            // One vector: only the coefficients matter for the edges inside.
            if ((mb.Cbp & 15) == 0)
            {
                inside = false;
            }
            else
            {
                var coded = Vector128.GreaterThan(Vector128.Create(counts[..16]), Vector128<sbyte>.Zero).AsByte() & Vector128.Create((byte)2);
                columns = Vector128.Shuffle(coded | (coded.AsUInt32() << 8).AsByte(), Vector128.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15)).AsUInt32();
                rows = coded.AsUInt32() | Vector128.Shuffle(coded.AsUInt32(), Vector128.Create(0u, 0, 1, 2));
            }
        }
        if (left != null)
        {
            uint bs = left.IsIntra ? 0x04040404 : Strengths(counts, mvs, 0, left.Counts, left.Mvs, 3, 4);
            if (bs != 0) Edge(picture, false, y, uv, bs, Average(mb.LumaQp, left.LumaQp), Average(mb.ChromaQp, left.ChromaQp), true);
        }
        for (int i = 1; inside && i < 4; i++)
        {
            uint bs = single ? columns.GetElement(i) : Strengths(counts, mvs, i, counts, mvs, i - 1, 4);
            if (bs != 0) Edge(picture, false, y + i * 4, uv + i * 2, bs, mb.LumaQp, mb.ChromaQp, i == 2);
        }
        if (top != null)
        {
            uint bs = top.IsIntra ? 0x04040404 : Strengths(counts, mvs, 0, top.Counts, top.Mvs, 12, 1);
            if (bs != 0) Edge(picture, true, y, uv, bs, Average(mb.LumaQp, top.LumaQp), Average(mb.ChromaQp, top.ChromaQp), true);
        }
        for (int i = 1; inside && i < 4; i++)
        {
            uint bs = single ? rows.GetElement(i) : Strengths(counts, mvs, i * 4, counts, mvs, i * 4 - 4, 1);
            if (bs != 0) Edge(picture, true, y + i * 4 * stride, uv + i * 2 * strideUv, bs, mb.LumaQp, mb.ChromaQp, i == 2);
        }
    }

    /// <summary>Strengths of the four parts of an edge as bytes: 2 with coefficients, 1 when the motion differs by a pixel or more.</summary>
    private static uint Strengths(ReadOnlySpan<sbyte> counts, ReadOnlySpan<Mv> mvs, int at, ReadOnlySpan<sbyte> otherCounts, ReadOnlySpan<Mv> otherMvs, int other, int step)
    {
        uint result = 0;
        for (int i = 0; i < 4; i++, at += step, other += step)
        {
            uint bs = 0;
            if ((counts[at] | otherCounts[other]) != 0)
            {
                bs = 2;
            }
            else if (mvs[at].Bits != otherMvs[other].Bits)
            {
                if (Differs(mvs[at].X, otherMvs[other].X) || Differs(mvs[at].Y, otherMvs[other].Y)) bs = 1;
            }
            result |= bs << (8 * i);
        }
        return result;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool Differs(int a, int b) => (uint)(a - b + 3) > 6;
    }

    private static void Edge(Picture picture, bool horizontal, int y, int uv, uint bs, int lumaQp, int chromaQp, bool chroma)
    {
        int alpha = H264Tables.Alpha[TableOffset + lumaQp], beta = H264Tables.Beta[TableOffset + lumaQp];
        bool intra = (bs & 255) == 4;
        byte[] d = picture.Data;
        if (alpha != 0)
        {
            if (intra)
            {
                if (horizontal) H264DeblockSimd.LumaIntraV(d, y, picture.Stride, alpha, beta);
                else H264DeblockSimd.LumaIntraH(d, y, picture.Stride, alpha, beta);
            }
            else if (horizontal)
            {
                H264DeblockSimd.LumaV(d, y, picture.Stride, alpha, beta, Tc(lumaQp, bs));
            }
            else
            {
                H264DeblockSimd.LumaH(d, y, picture.Stride, alpha, beta, Tc(lumaQp, bs));
            }
        }
        if (!chroma) return;
        alpha = H264Tables.Alpha[TableOffset + chromaQp];
        if (alpha == 0) return;
        beta = H264Tables.Beta[TableOffset + chromaQp];
        uint ab = (uint)(alpha | beta << 8);
        ab |= ab << 16;
        ulong tc = intra ? 0 : IncrementBytes(Tc(chromaQp, bs));
        tc |= tc << 32;
        if (horizontal) H264DeblockSimd.ChromaV(d, picture.U + uv, d, picture.V + uv, picture.StrideUv, ab, tc, intra);
        else H264DeblockSimd.ChromaH(d, picture.U + uv, d, picture.V + uv, picture.StrideUv, ab, tc, intra, 2);
    }

    /// <summary>tC0 of the four parts, 255 (-1) for strength 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Tc(int qp, uint bs)
    {
        var t = H264Tables.Tc0.Slice((TableOffset + qp) * 4, 4);
        return (byte)t[(int)bs & 3] | (uint)(byte)t[(int)(bs >> 8) & 3] << 8 | (uint)(byte)t[(int)(bs >> 16) & 3] << 16 | (uint)(byte)t[(int)(bs >> 24) & 3] << 24;
    }

    /// <summary>Adds 1 to every byte without carries between them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint IncrementBytes(uint v) => ((v & 0x7f7f7f7f) + 0x01010101) ^ (v & 0x80808080);
}
