// Port of libavcodec/vvc/inter.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using FFmpeg.Codec.CPort;
using FFmpeg.Util;
using static FFmpeg.Codec.CPort.Lib;
using static FFmpeg.Codec.CPort.MpvConst;

namespace FFmpeg.Codec.Vvc;

internal static partial class Vvc
{
    internal static void SubpicGetRect(ref VvcRect r, VvcFrame srcFrame, int subpicIdx, int isChroma)
    {
        VvcSps sps = srcFrame.Sps;
        VvcPps pps = srcFrame.Pps;
        int hs = sps.Hshift[isChroma];
        int vs = sps.Vshift[isChroma];

        r.L = pps.SubpicX[subpicIdx] >> hs;
        r.T = pps.SubpicY[subpicIdx] >> vs;
        r.R = r.L + (pps.SubpicWidth[subpicIdx] >> hs);
        r.B = r.T + (pps.SubpicHeight[subpicIdx] >> vs);
    }

    /// <summary>clip to subblock and subpicture process in 8.5.6.3.2 Luma sample interpolation filtering process</summary>
    internal static void ClipToSubpic(ref int xOff, ref int yOff, ref int picWidth, ref int picHeight, ref VvcRect subpic, ref VvcRect sb, int dmvrClip)
    {
        int l = dmvrClip != 0 ? Min(Max(subpic.L, sb.L), subpic.R - 1) : subpic.L;
        int t = dmvrClip != 0 ? Min(Max(subpic.T, sb.T), subpic.B - 1) : subpic.T;
        int r = dmvrClip != 0 ? Max(Min(subpic.R, sb.R), subpic.L + 1) : subpic.R;
        int b = dmvrClip != 0 ? Max(Min(subpic.B, sb.B), subpic.T + 1) : subpic.B;

        xOff -= l;
        yOff -= t;
        picWidth = r - l;
        picHeight = b - t;
    }

    internal static int EmulatedEdgeStride(int width, int pixelShift)
    {
        return Min(width + 32 + 31 & ~31, EDGE_EMU_BUFFER_STRIDE) << pixelShift;
    }

    internal static void EmulatedEdgePad(VvcLocal lc, HPtr<byte> dst, ref HPtr<byte> src, ref int srcStride, int x, int y, int blockW, int blockH, int before, int after, int width, int height)
    {
        VvcFrameCtx fc = lc.Fc;
        int ps = fc.Ps.Sps.PixelShift;
        int extra = before + after;
        int w = blockW + extra;
        int stride = EmulatedEdgeStride(w, ps);
        int offset = before * srcStride + (before << ps);
        int bufOffset = before * stride + (before << ps);

        fc.Vdsp.EmulatedEdgeMc(dst, src - offset, stride, srcStride, w, blockH + extra, x - before, y - before, width, height);

        src = dst + bufOffset;
        srcStride = stride;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static void EmulatedEdgeNoWrap(VvcLocal lc, HPtr<byte> dst, ref HPtr<byte> src, ref int srcStride, int xOff, int yOff, int blockW, int blockH, int extraBefore, int extraAfter, ref VvcRect subpic, ref VvcRect sb, int dmvrClip)
    {
        int ps = lc.Fc.Ps.Sps.PixelShift;
        int picWidth = 0, picHeight = 0;

        src += yOff * srcStride + xOff * (1 << ps);
        ClipToSubpic(ref xOff, ref yOff, ref picWidth, ref picHeight, ref subpic, ref sb, dmvrClip);
        if (dmvrClip != 0 || xOff < extraBefore || yOff < extraBefore || xOff >= picWidth - blockW - extraAfter || yOff >= picHeight - blockH - extraAfter)
            EmulatedEdgePad(lc, dst, ref src, ref srcStride, xOff, yOff, blockW, blockH, extraBefore, extraAfter, picWidth, picHeight);
    }

    internal static void EmulatedHalf(VvcLocal lc, HPtr<byte> dst, int dstStride, HPtr<byte> src, int srcStride, int ps, int xOff, int yOff, int blockW, int blockH, ref VvcRect subpic, ref VvcRect halfSb, int dmvrClip)
    {
        VvcFrameCtx fc = lc.Fc;
        int picWidth = 0, picHeight = 0;

        src += yOff * srcStride + xOff * (1 << ps);

        ClipToSubpic(ref xOff, ref yOff, ref picWidth, ref picHeight, ref subpic, ref halfSb, dmvrClip);

        fc.Vdsp.EmulatedEdgeMc(dst, src, dstStride, srcStride, blockW, blockH, xOff, yOff, picWidth, picHeight);
    }

    internal static void SbSetLr(ref VvcRect sb, int l, int r)
    {
        sb.L = l;
        sb.R = r;
    }

    internal static void SbWrap(ref VvcRect sb, int wrap)
    {
        SbSetLr(ref sb, sb.L + wrap, sb.R + wrap);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static void EmulatedEdgeFull(VvcLocal lc, HPtr<byte> dst, ref HPtr<byte> src, ref int srcStride, VvcFrame srcFrame, int xSb, int ySb, int xOff, int yOff, int blockW, int blockH, int wrapEnabled, int isChroma, int extraBefore, int extraAfter)
    {
        VvcSps sps = srcFrame.Sps;
        VvcPps pps = srcFrame.Pps;
        int ps = sps.PixelShift;
        int subpicIdx = lc.Sc.Sh.R.CurrSubpicIdx;
        int extra = extraBefore + extraAfter;
        int dmvrClip = xSb != xOff || ySb != yOff ? 1 : 0;
        int dmvrLeft = Max(xOff, xSb) - extraBefore;
        int dmvrRight = Min(xOff, xSb) + blockW + extraAfter;
        int left = xOff - extraBefore;
        int top = yOff - extraBefore;
        int picWidth = pps.Width >> sps.Hshift[isChroma];
        int wrap = pps.RefWraparoundOffset << sps.MinCbLog2SizeY - sps.Hshift[isChroma];
        int dstStride = EmulatedEdgeStride(blockW + extra, ps);
        VvcRect sb = new VvcRect { L = xSb - extraBefore, T = ySb - extraBefore, R = xSb + blockW + extraAfter, B = ySb + blockH + extraAfter };
        VvcRect subpic = default;

        SubpicGetRect(ref subpic, srcFrame, subpicIdx, isChroma);

        if (wrapEnabled == 0 || (dmvrLeft >= 0 && dmvrRight <= picWidth))
        {
            EmulatedEdgeNoWrap(lc, dst, ref src, ref srcStride, xOff, yOff, blockW, blockH, extraBefore, extraAfter, ref subpic, ref sb, dmvrClip);
            return;
        }
        if (dmvrRight <= 0)
        {
            SbWrap(ref sb, wrap);
            EmulatedEdgeNoWrap(lc, dst, ref src, ref srcStride, xOff + wrap, yOff, blockW, blockH, extraBefore, extraAfter, ref subpic, ref sb, dmvrClip);
            return;
        }
        if (dmvrLeft >= picWidth)
        {
            SbWrap(ref sb, -wrap);
            EmulatedEdgeNoWrap(lc, dst, ref src, ref srcStride, xOff - wrap, yOff, blockW, blockH, extraBefore, extraAfter, ref subpic, ref sb, dmvrClip);
            return;
        }

        blockW += extra;
        blockH += extra;

        // half block are wrapped
        if (dmvrLeft < 0)
        {
            int w = -left;
            VvcRect halfSb = new VvcRect { L = sb.L + wrap, T = sb.T, R = 0 + wrap, B = sb.B };
            EmulatedHalf(lc, dst, dstStride, src, srcStride, ps, left + wrap, top, w, blockH, ref subpic, ref halfSb, dmvrClip);

            SbSetLr(ref halfSb, 0, sb.R);
            EmulatedHalf(lc, dst + (w << ps), dstStride, src, srcStride, ps, 0, top, blockW - w, blockH, ref subpic, ref halfSb, dmvrClip);
        }
        else
        {
            int w = picWidth - left;
            VvcRect halfSb = new VvcRect { L = sb.L, T = sb.T, R = picWidth, B = sb.B };
            EmulatedHalf(lc, dst, dstStride, src, srcStride, ps, left, top, w, blockH, ref subpic, ref halfSb, dmvrClip);

            SbSetLr(ref halfSb, picWidth - wrap, sb.R - wrap);
            EmulatedHalf(lc, dst + (w << ps), dstStride, src, srcStride, ps, picWidth - wrap, top, blockW - w, blockH, ref subpic, ref halfSb, dmvrClip);
        }

        src = dst + (extraBefore * dstStride + (extraBefore << ps));
        srcStride = dstStride;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static void EmulatedEdge(VvcLocal lc, HPtr<byte> dst, ref HPtr<byte> src, ref int srcStride, VvcFrame srcFrame, int xSb, int ySb, int xOff, int yOff, int blockW, int blockH, int wrapEnabled, int isChroma, int extraBefore, int extraAfter)
    {
        if (wrapEnabled != 0)
        {
            EmulatedEdgeFull(lc, dst, ref src, ref srcStride, srcFrame, xSb, ySb, xOff, yOff, blockW, blockH, wrapEnabled, isChroma, extraBefore, extraAfter);
            return;
        }
        var pps = srcFrame.Pps;
        var sps = srcFrame.Sps;
        int i = lc.Sc.Sh.R.CurrSubpicIdx, hs = sps.Hshift[isChroma], vs = sps.Vshift[isChroma], ps = sps.PixelShift, stride = srcStride;
        int l = pps.SubpicX[i] >> hs, t = pps.SubpicY[i] >> vs, r = l + (pps.SubpicWidth[i] >> hs), b = t + (pps.SubpicHeight[i] >> vs);
        int x = xOff - extraBefore, y = yOff - extraBefore, w = blockW + extraBefore + extraAfter, h = blockH + extraBefore + extraAfter;
        bool clip = xSb != xOff || ySb != yOff;
        // the common case first: the block does not touch a border
        if (!clip && x >= l && y >= t && x + w < r && y + h < b)
        {
            src += yOff * stride + (xOff << ps);
            return;
        }
        if (clip)
        {
            // samples outside of the block before the refinement are not available
            int left = xSb - extraBefore, top = ySb - extraBefore;
            (l, r) = (Min(Max(l, left), r - 1), Max(Min(r, left + w), l + 1));
            (t, b) = (Min(Max(t, top), b - 1), Max(Min(b, top + h), t + 1));
        }
        int dstStride = EmulatedEdgeStride(w, ps);
        lc.Fc.Vdsp.EmulatedEdgeMc(dst, src + (y * stride + x * (1 << ps)), dstStride, stride, w, h, x - l, y - t, r - l, b - t);
        src = dst + (extraBefore * dstStride + (extraBefore << ps));
        srcStride = dstStride;
    }

    internal static HPtr<byte> AffineSrc(VvcLocal lc, VvcFrame @ref, ref VvcRect bounds, HPtr<byte> src, ref int stride, int x, int y, int w, int h, int isChroma)
    {
        VvcFrameCtx fc = lc.Fc;
        int wrapEnabled = fc.Ps.Pps.R.PpsRefWraparoundEnabledFlag;

        if (wrapEnabled == 0 && x >= bounds.L && y >= bounds.T && x < bounds.R && y < bounds.B)
            return src + (y * stride + x * (1 << fc.Ps.Sps.PixelShift));

        EmulatedEdgeFull(lc, lc.Pred.EdgeEmuBuffer.H(), ref src, ref stride, @ref, x, y, x, y, w, h, wrapEnabled, isChroma, isChroma != 0 ? CHROMA_EXTRA_BEFORE : LUMA_EXTRA_BEFORE, isChroma != 0 ? CHROMA_EXTRA_AFTER : LUMA_EXTRA_AFTER);

        return src;
    }

    /// <summary>part of 8.5.6.6 Weighted sample prediction process</summary>
    internal static int DeriveWeightUni(ref int denom, ref int wx, ref int ox, VvcLocal lc, ref MvField mvf, int cIdx)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcPps pps = fc.Ps.Pps;
        VvcSh sh = lc.Sc.Sh;
        int weightFlag = (sh.R.ShSliceType == VVC_SLICE_TYPE_P && pps.R.PpsWeightedPredFlag != 0) || (sh.R.ShSliceType == VVC_SLICE_TYPE_B && pps.R.PpsWeightedBipredFlag != 0) ? 1 : 0;
        if (weightFlag != 0)
        {
            int lx = mvf.PredFlag - PF_L0;
            PredWeightTable w = pps.R.PpsWpInfoInPhFlag != 0 ? fc.Ps.Ph.Pwt : sh.Pwt;

            denom = w.Log2Denom[(cIdx > 0 ? 1 : 0)];
            wx = w.Weight[lx * 45 + cIdx * 15 + mvf.RefIdx[lx]];
            ox = w.Offset[lx * 45 + cIdx * 15 + mvf.RefIdx[lx]];
        }
        return weightFlag;
    }

    /// <summary>part of 8.5.6.6 Weighted sample prediction process</summary>
    internal static int DeriveWeightBi(ref int denom, ref int w0, ref int w1, ref int o, VvcLocal lc, ref MvField mvf, int cIdx, int dmvrFlag)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcPps pps = fc.Ps.Pps;
        VvcSh sh = lc.Sc.Sh;
        int bcwIdx = mvf.BcwIdx;
        bool weightFlag = pps.R.PpsWeightedBipredFlag != 0 && dmvrFlag == 0;
        if ((!weightFlag && bcwIdx == 0) || (bcwIdx != 0 && lc.Cu.CiipFlag != 0))
            return 0;

        if (bcwIdx != 0)
        {
            denom = 2;
            w1 = BcwWLut[bcwIdx];
            w0 = 8 - w1;
            o = 0;
        }
        else
        {
            PredWeightTable w = pps.R.PpsWpInfoInPhFlag != 0 ? fc.Ps.Ph.Pwt : sh.Pwt;

            denom = w.Log2Denom[(cIdx > 0 ? 1 : 0)];
            w0 = w.Weight[cIdx * 15 + mvf.RefIdx[0]];
            w1 = w.Weight[45 + cIdx * 15 + mvf.RefIdx[1]];
            o = w.Offset[cIdx * 15 + mvf.RefIdx[0]] + w.Offset[45 + cIdx * 15 + mvf.RefIdx[1]];
        }
        return 1;
    }

    internal static void AffineAverage(VvcDsp p, HPtr<byte> dst, int dstStride, Span<HPtr<short>> tmp, int w, int h, int weighted, int denom, int w0, int w1, int offset)
    {
        if (weighted != 0)
            p.WAvg(dst, dstStride, tmp[0], tmp[1], w, h, denom, w0, w1, offset);
        else
            p.Avg(dst, dstStride, tmp[0], tmp[1], w, h);
    }

    internal static void ApplyAveraging(HPtr<byte> dst, int dstStride, HPtr<short> src0, HPtr<short> src1, int width, int height, VvcLocal lc, ref MvField mvf, int cIdx, int dmvrFlag)
    {
        VvcDsp inter = lc.Fc.Vvcdsp.Inter;
        int denom = 0, w0 = 0, w1 = 0, o = 0;

        if (DeriveWeightBi(ref denom, ref w0, ref w1, ref o, lc, ref mvf, cIdx, dmvrFlag) != 0)
            inter.WAvg(dst, dstStride, src0, src1, width, height, denom, w0, w1, o);
        else
            inter.Avg(dst, dstStride, src0, src1, width, height);
    }

    internal static void Mc(VvcLocal lc, HPtr<short> dst, VvcFrame @ref, ref Mv mv, int xOff, int yOff, int blockW, int blockH, int cIdx)
    {
        VvcFrameCtx fc = lc.Fc;
        PredictionUnit pu = lc.Cu.Pu;
        HPtr<byte> src = @ref.Frame.Data[cIdx];
        int srcStride = @ref.Frame.Linesize[cIdx];
        bool isChroma = cIdx != 0;
        int hs = fc.Ps.Sps.Hshift[cIdx];
        int vs = fc.Ps.Sps.Vshift[cIdx];
        int idx = 31 - BitOperations.LeadingZeroCount((uint)(uint)(blockW | 1)) - 1;
        long mx = (long)(ModUIntP2((uint)mv.X, (uint)(4 + hs)) << (isChroma ? 1 : 0) - hs);
        long my = (long)(ModUIntP2((uint)mv.Y, (uint)(4 + vs)) << (isChroma ? 1 : 0) - vs);
        int hpelIfIdx = isChroma || pu.MergeGpmFlag != 0 ? 0 : pu.Mi.HpelIfIdx;
        HPtr<sbyte> hf = (isChroma ? VvcInterChromaFilters.H(hpelIfIdx * 128 + (int)mx * 4) : VvcInterLumaFilters.H(hpelIfIdx * 128 + (int)mx * 8));
        HPtr<sbyte> vf = (isChroma ? VvcInterChromaFilters.H(hpelIfIdx * 128 + (int)my * 4) : VvcInterLumaFilters.H(hpelIfIdx * 128 + (int)my * 8));
        int wrapEnabled = fc.Ps.Pps.R.PpsRefWraparoundEnabledFlag;

        xOff += mv.X >> 4 + hs;
        yOff += mv.Y >> 4 + vs;

        EmulatedEdge(lc, lc.Pred.EdgeEmuBuffer.H(), ref src, ref srcStride, @ref, xOff, yOff, xOff, yOff, blockW, blockH, wrapEnabled, isChroma ? 1 : 0, isChroma ? CHROMA_EXTRA_BEFORE : LUMA_EXTRA_BEFORE, isChroma ? CHROMA_EXTRA_AFTER : LUMA_EXTRA_AFTER);
        fc.Vvcdsp.Inter.Put(isChroma ? 1 : 0, idx, my != 0 ? 1 : 0, mx != 0 ? 1 : 0, dst, src, srcStride, blockH, hf, vf, blockW);
    }

    internal static void McUni(VvcLocal lc, HPtr<byte> dst, int dstStride, VvcFrame @ref, ref MvField mvf, int xOff, int yOff, int blockW, int blockH, int cIdx)
    {
        VvcFrameCtx fc = lc.Fc;
        PredictionUnit pu = lc.Cu.Pu;
        HPtr<byte> src = @ref.Frame.Data[cIdx];
        int srcStride = @ref.Frame.Linesize[cIdx];
        int lx = mvf.PredFlag - PF_L0;
        int hs = fc.Ps.Sps.Hshift[cIdx];
        int vs = fc.Ps.Sps.Vshift[cIdx];
        int idx = 31 - BitOperations.LeadingZeroCount((uint)(uint)(blockW | 1)) - 1;
        ref Mv mv = ref mvf.Mv[lx];
        int isChroma = cIdx != 0 ? 1 : 0;
        long mx = (long)(ModUIntP2((uint)mv.X, (uint)(4 + hs)) << isChroma - hs);
        long my = (long)(ModUIntP2((uint)mv.Y, (uint)(4 + vs)) << isChroma - vs);
        int hpelIfIdx = isChroma != 0 ? 0 : pu.Mi.HpelIfIdx;
        HPtr<sbyte> hf = (isChroma != 0 ? VvcInterChromaFilters.H(hpelIfIdx * 128 + (int)mx * 4) : VvcInterLumaFilters.H(hpelIfIdx * 128 + (int)mx * 8));
        HPtr<sbyte> vf = (isChroma != 0 ? VvcInterChromaFilters.H(hpelIfIdx * 128 + (int)my * 4) : VvcInterLumaFilters.H(hpelIfIdx * 128 + (int)my * 8));
        int wrapEnabled = fc.Ps.Pps.R.PpsRefWraparoundEnabledFlag;
        int denom = 0, wx = 0, ox = 0;

        xOff += mv.X >> 4 + hs;
        yOff += mv.Y >> 4 + vs;

        EmulatedEdge(lc, lc.Pred.EdgeEmuBuffer.H(), ref src, ref srcStride, @ref, xOff, yOff, xOff, yOff, blockW, blockH, wrapEnabled, isChroma, isChroma != 0 ? CHROMA_EXTRA_BEFORE : LUMA_EXTRA_BEFORE, isChroma != 0 ? CHROMA_EXTRA_AFTER : LUMA_EXTRA_AFTER);
        if (DeriveWeightUni(ref denom, ref wx, ref ox, lc, ref mvf, cIdx) != 0)
            fc.Vvcdsp.Inter.PutUniW(isChroma, idx, my != 0 ? 1 : 0, mx != 0 ? 1 : 0, dst, dstStride, src, srcStride, blockH, denom, wx, ox, hf, vf, blockW);
        else
            fc.Vvcdsp.Inter.PutUni(isChroma, idx, my != 0 ? 1 : 0, mx != 0 ? 1 : 0, dst, dstStride, src, srcStride, blockH, hf, vf, blockW);
    }

    internal static void McBi(VvcLocal lc, HPtr<byte> dst, int dstStride, VvcFrame ref0, VvcFrame ref1, ref MvField mvf, ref MvField origMv, int xOff, int yOff, int blockW, int blockH, int cIdx, int sbBdofFlag)
    {
        VvcFrameCtx fc = lc.Fc;
        PredictionUnit pu = lc.Cu.Pu;
        int hs = fc.Ps.Sps.Hshift[cIdx];
        int vs = fc.Ps.Sps.Vshift[cIdx];
        int idx = 31 - BitOperations.LeadingZeroCount((uint)(uint)(blockW | 1)) - 1;
        int mult = fc.Ps.Sps.BitDepth + 2 >> 3;
        Span<VvcFrame> refs = [ref0, ref1];
        Span<HPtr<short>> tmp = [lc.Pred.Tmp.H(sbBdofFlag * PROF_TEMP_OFFSET * mult), lc.Pred.Tmp1.H(sbBdofFlag * PROF_TEMP_OFFSET * mult)];
        HPtr<byte> int0 = default;
        int stride0 = 0;
        bool isChroma = cIdx != 0;
        int hpelIfIdx = isChroma ? 0 : pu.Mi.HpelIfIdx;

        for (int i = 0; i <= L1; i++)
        {
            ref Mv mv = ref mvf.Mv[i];
            int mx = (int)(ModUIntP2((uint)mv.X, (uint)(4 + hs)) << (isChroma ? 1 : 0) - hs);
            int my = (int)(ModUIntP2((uint)mv.Y, (uint)(4 + vs)) << (isChroma ? 1 : 0) - vs);
            int ox = xOff + (mv.X >> 4 + hs);
            int oy = yOff + (mv.Y >> 4 + vs);
            VvcFrame @ref = refs[i];
            int srcStride = @ref.Frame.Linesize[cIdx];
            HPtr<byte> src = @ref.Frame.Data[cIdx];
            // BDOF needs the integer samples of both references
            var edge = lc.Pred.EdgeEmuBuffer.H(i * sbBdofFlag << 16);
            HPtr<sbyte> hf = (isChroma ? VvcInterChromaFilters.H(hpelIfIdx * 128 + mx * 4) : VvcInterLumaFilters.H(hpelIfIdx * 128 + mx * 8));
            HPtr<sbyte> vf = (isChroma ? VvcInterChromaFilters.H(hpelIfIdx * 128 + my * 4) : VvcInterLumaFilters.H(hpelIfIdx * 128 + my * 8));
            int wrapEnabled = fc.Ps.Pps.R.PpsRefWraparoundEnabledFlag;

            if (pu.DmvrFlag != 0)
            {
                int xSb = xOff + (origMv.Mv[i].X >> 4 + hs);
                int ySb = yOff + (origMv.Mv[i].Y >> 4 + vs);

                EmulatedEdge(lc, edge, ref src, ref srcStride, @ref, xSb, ySb, ox, oy, blockW, blockH, wrapEnabled, isChroma ? 1 : 0, isChroma ? CHROMA_EXTRA_BEFORE : LUMA_EXTRA_BEFORE, isChroma ? CHROMA_EXTRA_AFTER : LUMA_EXTRA_AFTER);
            }
            else
                EmulatedEdge(lc, edge, ref src, ref srcStride, @ref, ox, oy, ox, oy, blockW, blockH, wrapEnabled, isChroma ? 1 : 0, isChroma ? CHROMA_EXTRA_BEFORE : LUMA_EXTRA_BEFORE, isChroma ? CHROMA_EXTRA_AFTER : LUMA_EXTRA_AFTER);
            fc.Vvcdsp.Inter.Put(isChroma ? 1 : 0, idx, my != 0 ? 1 : 0, mx != 0 ? 1 : 0, tmp[i], src, srcStride, blockH, hf, vf, blockW);
            if (sbBdofFlag == 0) continue;
            src += (mx >> 3) * (1 << fc.Ps.Sps.PixelShift) + (my >> 3) * srcStride;
            if (i == 0) (int0, stride0) = (src, srcStride);
            else fc.Vvcdsp.Inter.ApplyBdof(dst, dstStride, tmp[0], tmp[1], blockW, blockH, int0, stride0, src, srcStride);
        }
        if (sbBdofFlag == 0)
            ApplyAveraging(dst, dstStride, tmp[0], tmp[1], blockW, blockH, lc, ref mvf, cIdx, pu.DmvrFlag);
    }

    internal static HPtr<sbyte> InterFilterScaled(int scale, int isChroma, int isAffine)
    {
        int i = (scale > SCALE_THRESHOLD_2 ? 1 : 0) + (scale > SCALE_THRESHOLD_1 ? 1 : 0);

        if (isChroma == 0)
        {
            if (isAffine == 0)
            {
                return VvcInterLumaFilters.H((i + (i != 0 ? 1 : 0)) * 128);    // hpel 1 is not needed for scaled
            }
            return VvcInterLumaFilters.H((VVC_INTER_LUMA_FILTER_TYPE_AFFINE + i) * 128);
        }

        return VvcInterChromaFilters.H(i * 128);
    }

    internal static void ScaledRefYAndStep(VvcLocal lc, VvcRefPic refp, ref Mv mv, int yOff, int cIdx, ref long y, ref int dy)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        int isChroma = cIdx != 0 ? 1 : 0;
        int vs = sps.Vshift[cIdx];
        int topOffset = fc.Ref.ScalingWin.TopOffset;
        int addy = isChroma != 0 ? sps.R.SpsChromaVerticalCollocatedFlag != 0 ? 0 : 8 * (refp.Scale[1] - (1 << 14)) : 0;
        long refySb = (((long)yOff << 4 + vs) - (long)(topOffset * (1 << 4)) + (long)mv.Y) * (long)refp.Scale[1] + (long)addy;

        y = Sign(refySb) * (Abs(refySb) + (long)(128 << vs) >> 8 + vs) + (long)(refp.Ref.ScalingWin.TopOffset * (1 << 10 - vs)) + (long)(32 >> isChroma);
        dy = refp.Scale[1] + 8 >> 4;
    }

    internal static void ScaledRefPosAndStep(VvcLocal lc, VvcRefPic refp, ref Mv mv, int xOff, int yOff, int cIdx, ref int x, ref int y, ref int dx, ref int dy)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        int isChroma = cIdx != 0 ? 1 : 0;
        int hs = sps.Hshift[cIdx];
        int leftOffset = fc.Ref.ScalingWin.LeftOffset;
        int addx = isChroma != 0 ? sps.R.SpsChromaHorizontalCollocatedFlag != 0 ? 0 : 8 * (refp.Scale[0] - (1 << 14)) : 0;
        long refxSb = (((long)xOff << 4 + hs) - (long)(leftOffset * (1 << 4)) + (long)mv.X) * (long)refp.Scale[0] + (long)addx;
        long refY = 0;

        x = (int)(Sign(refxSb) * (Abs(refxSb) + (long)(128 << hs) >> 8 + hs) + (long)(refp.Ref.ScalingWin.LeftOffset * (1 << 10 - hs)) + (long)(32 >> isChroma));
        dx = refp.Scale[0] + 8 >> 4;
        ScaledRefYAndStep(lc, refp, ref mv, yOff, cIdx, ref refY, ref dy);
        y = (int)refY;
    }

    internal static long ScaledRefEnd(long pos, int size, int step)
    {
        long end = pos + (long)size * (long)step >> 10;
        long last = pos + (long)(size - 1) * (long)step >> 10;
        return end + (long)(end == last ? 1 : 0);
    }

    internal static void EmulatedEdgeScaled(VvcLocal lc, ref HPtr<byte> src, ref int srcStride, ref int srcHeight, VvcFrame @ref, int x, int y, int dx, int dy, int w, int h, int isChroma)
    {
        int xOff = x >> 10;
        int yOff = y >> 10;
        int blockW = (int)(ScaledRefEnd((long)x, w, dx) - (long)xOff);
        int blockH = srcHeight = (int)(ScaledRefEnd((long)y, h, dy) - (long)yOff);
        int wrapEnabled = 0;

        EmulatedEdge(lc, lc.Pred.EdgeEmuBuffer.H(), ref src, ref srcStride, @ref, xOff, yOff, xOff, yOff, blockW, blockH, wrapEnabled, isChroma, isChroma != 0 ? CHROMA_EXTRA_BEFORE : LUMA_EXTRA_BEFORE, isChroma != 0 ? CHROMA_EXTRA_AFTER : LUMA_EXTRA_AFTER);
    }

    internal static void McScaled(VvcLocal lc, HPtr<short> dst, VvcRefPic refp, ref Mv mv, int xOff, int yOff, int blockW, int blockH, int cIdx)
    {
        VvcFrameCtx fc = lc.Fc;
        PredictionUnit pu = lc.Cu.Pu;
        HPtr<byte> src = refp.Ref.Frame.Data[cIdx];
        int srcStride = refp.Ref.Frame.Linesize[cIdx];
        int isAffine = pu.InterAffineFlag;
        int isChroma = cIdx != 0 ? 1 : 0;
        int idx = 31 - BitOperations.LeadingZeroCount((uint)(uint)(blockW | 1)) - 1;
        HPtr<sbyte> hf = InterFilterScaled(refp.Scale[0], isChroma, isAffine);
        HPtr<sbyte> vf = InterFilterScaled(refp.Scale[1], isChroma, isAffine);
        int x = 0, y = 0, dx = 0, dy = 0, srcHeight = 0;

        ScaledRefPosAndStep(lc, refp, ref mv, xOff, yOff, cIdx, ref x, ref y, ref dx, ref dy);
        EmulatedEdgeScaled(lc, ref src, ref srcStride, ref srcHeight, refp.Ref, x, y, dx, dy, blockW, blockH, isChroma);
        fc.Vvcdsp.Inter.PutScaled(isChroma, idx, dst, src, srcStride, srcHeight, x, y, dx, dy, blockH, hf, vf, blockW);
    }

    internal static void McUniScaled(VvcLocal lc, HPtr<byte> dst, int dstStride, VvcRefPic refp, ref MvField mvf, int xOff, int yOff, int blockW, int blockH, int cIdx)
    {
        VvcFrameCtx fc = lc.Fc;
        PredictionUnit pu = lc.Cu.Pu;
        HPtr<byte> src = refp.Ref.Frame.Data[cIdx];
        int srcStride = refp.Ref.Frame.Linesize[cIdx];
        int lx = mvf.PredFlag - PF_L0;
        ref Mv mv = ref mvf.Mv[lx];
        int isAffine = pu.InterAffineFlag;
        int isChroma = cIdx != 0 ? 1 : 0;
        int idx = 31 - BitOperations.LeadingZeroCount((uint)(uint)(blockW | 1)) - 1;
        HPtr<sbyte> hf = InterFilterScaled(refp.Scale[0], isChroma, isAffine);
        HPtr<sbyte> vf = InterFilterScaled(refp.Scale[1], isChroma, isAffine);
        int denom = 0, wx = 0, ox = 0, x = 0, y = 0, dx = 0, dy = 0, srcHeight = 0;

        ScaledRefPosAndStep(lc, refp, ref mv, xOff, yOff, cIdx, ref x, ref y, ref dx, ref dy);
        EmulatedEdgeScaled(lc, ref src, ref srcStride, ref srcHeight, refp.Ref, x, y, dx, dy, blockW, blockH, isChroma);

        if (DeriveWeightUni(ref denom, ref wx, ref ox, lc, ref mvf, cIdx) != 0)
            fc.Vvcdsp.Inter.PutUniWScaled(isChroma, idx, dst, dstStride, src, srcStride, srcHeight, x, y, dx, dy, blockH, denom, wx, ox, hf, vf, blockW);
        else
            fc.Vvcdsp.Inter.PutUniScaled(isChroma, idx, dst, dstStride, src, srcStride, srcHeight, x, y, dx, dy, blockH, hf, vf, blockW);
    }

    internal static void McBiScaled(VvcLocal lc, HPtr<byte> dst, int dstStride, VvcRefPic refp0, VvcRefPic refp1, ref MvField mvf, int xOff, int yOff, int blockW, int blockH, int cIdx)
    {
        Span<VvcRefPic> refps = [refp0, refp1];
        Span<HPtr<short>> tmp = [lc.Pred.Tmp.H(), lc.Pred.Tmp1.H()];

        for (int i = 0; i <= L1; i++)
        {
            ref Mv mv = ref mvf.Mv[i];
            VvcRefPic refp = refps[i];

            if (refp.IsScaled != 0)
                McScaled(lc, tmp[i], refp, ref mv, xOff, yOff, blockW, blockH, cIdx);
            else
                Mc(lc, tmp[i], refp.Ref, ref mv, xOff, yOff, blockW, blockH, cIdx);
        }
        ApplyAveraging(dst, dstStride, tmp[0], tmp[1], blockW, blockH, lc, ref mvf, cIdx, lc.Cu.Pu.DmvrFlag);
    }

    internal static void LumaProfUni(VvcLocal lc, HPtr<byte> dst, int dstStride, HPtr<short> profTmp, VvcFrame @ref, ref Mv mv, ref VvcRect bounds, HPtr<byte> src, int stride, int x, int y, int w, int h, int idx, int lx, int weighted, int denom, int weight, int offset)
    {
        VvcDsp p = lc.Fc.Vvcdsp.Inter;
        PredictionUnit pu = lc.Cu.Pu;
        int mx = mv.X & 15;
        int my = mv.Y & 15;
        HPtr<sbyte> hf = VvcInterLumaFilters.H(512 + mx * 8);
        HPtr<sbyte> vf = VvcInterLumaFilters.H(512 + my * 8);

        src = AffineSrc(lc, @ref, ref bounds, src, ref stride, x + (mv.X >> 4), y + (mv.Y >> 4), w, h, 0);
        if (pu.CbProfFlag[lx] != 0)
        {
            p.ProfFetch(profTmp, src, stride, hf, vf, mx, my);
            if (weighted != 0)
                p.ApplyProfUniW(dst, dstStride, profTmp, pu.DiffMvX.H(lx * 16), pu.DiffMvY.H(lx * 16), denom, weight, offset);
            else
                p.ApplyProfUni(dst, dstStride, profTmp, pu.DiffMvX.H(lx * 16), pu.DiffMvY.H(lx * 16));
        }
        else if (weighted != 0)
            p.PutUniW(0, idx, my != 0 ? 1 : 0, mx != 0 ? 1 : 0, dst, dstStride, src, stride, h, denom, weight, offset, hf, vf, w);
        else
            p.PutUni(0, idx, my != 0 ? 1 : 0, mx != 0 ? 1 : 0, dst, dstStride, src, stride, h, hf, vf, w);
    }

    internal static void LumaProf(VvcLocal lc, HPtr<short> dst, HPtr<short> profTmp, VvcFrame @ref, ref Mv mv, ref VvcRect bounds, HPtr<byte> src, int stride, int x, int y, int w, int h, int idx, int lx)
    {
        VvcDsp p = lc.Fc.Vvcdsp.Inter;
        PredictionUnit pu = lc.Cu.Pu;
        int mx = mv.X & 15;
        int my = mv.Y & 15;
        HPtr<sbyte> hf = VvcInterLumaFilters.H(512 + mx * 8);
        HPtr<sbyte> vf = VvcInterLumaFilters.H(512 + my * 8);

        src = AffineSrc(lc, @ref, ref bounds, src, ref stride, x + (mv.X >> 4), y + (mv.Y >> 4), w, h, 0);
        if (pu.CbProfFlag[lx] != 0)
        {
            p.ProfFetch(profTmp, src, stride, hf, vf, mx, my);
            p.ApplyProf(dst, profTmp, pu.DiffMvX.H(lx * 16), pu.DiffMvY.H(lx * 16));
        }
        else
            p.Put(0, idx, my != 0 ? 1 : 0, mx != 0 ? 1 : 0, dst, src, stride, h, hf, vf, w);
    }

    internal static void LumaProfBi(VvcLocal lc, HPtr<byte> dst, int dstStride, Span<HPtr<short>> tmp, HPtr<short> profTmp, Span<VvcRefPic> refp, HPtr<MvField> mvf, Span<VvcRect> bounds, Span<HPtr<byte>> src, Span<int> stride, int x, int y, int w, int h, int idx, int weighted, int denom, int w0, int w1, int offset)
    {
        for (int lx = 0; lx <= L1; lx++)
        {
            VvcRefPic @ref = refp[lx];
            ref Mv mv = ref mvf.V.Mv[lx];

            if (@ref.IsScaled != 0)
                McScaled(lc, tmp[lx], @ref, ref mv, x, y, w, h, 0);
            else
                LumaProf(lc, tmp[lx], profTmp, @ref.Ref, ref mv, ref bounds[lx], src[lx], stride[lx], x, y, w, h, idx, lx);
        }

        AffineAverage(lc.Fc.Vvcdsp.Inter, dst, dstStride, tmp, w, h, weighted, denom, w0, w1, offset);
    }

    internal static int PredGetRefs(VvcLocal lc, Span<VvcRefPic> refp, ref MvField mv)
    {
        RefPicList[] rpl = lc.Sc.Rpl;

        for (int mask = PF_L0; mask <= PF_L1; mask++)
        {
            if ((mv.PredFlag & mask) != 0)
            {
                int lx = mask - PF_L0;
                refp[lx] = rpl[lx].Refs[mv.RefIdx[lx]];
                if (refp[lx].Ref == null)
                    return ErrInvalidData;
            }
        }
        return 0;
    }

    internal static void PredGpmBlk(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        PredictionUnit pu = cu.Pu;

        byte angleIdx = VvcGpmAngleIdx[pu.GpmPartitionIdx];
        byte weightsIdx = VvcGpmAngleToWeightsIdx[angleIdx];
        int w = 31 - BitOperations.LeadingZeroCount((uint)(uint)(cu.CbWidth | 1)) - 3;
        int h = 31 - BitOperations.LeadingZeroCount((uint)(uint)(cu.CbHeight | 1)) - 3;
        byte offX = VvcGpmWeightsOffsetX[pu.GpmPartitionIdx * 16 + h * 4 + w];
        byte offY = VvcGpmWeightsOffsetY[pu.GpmPartitionIdx * 16 + h * 4 + w];
        byte mirrorType = VvcGpmAngleToMirror[angleIdx];
        HPtr<byte> weights = default;

        int cEnd = fc.Ps.Sps.R.SpsChromaFormatIdc != 0 ? 3 : 1;

        Span<HPtr<short>> tmp = [lc.Pred.Tmp.H(), lc.Pred.Tmp1.H()];

        for (int cIdx = 0; cIdx < cEnd; cIdx++)
        {
            int hs = fc.Ps.Sps.Hshift[cIdx];
            int vs = fc.Ps.Sps.Vshift[cIdx];
            int x = lc.Cu.X0 >> hs;
            int y = lc.Cu.Y0 >> vs;
            int width = cu.CbWidth >> hs;
            int height = cu.CbHeight >> vs;
            HPtr<byte> dst = fc.Frame.Data[cIdx] + ((lc.Cu.Y0 >> fc.Ps.Sps.Vshift[cIdx]) * fc.Frame.Linesize[cIdx] + (lc.Cu.X0 >> fc.Ps.Sps.Hshift[cIdx] << fc.Ps.Sps.PixelShift));
            int dstStride = fc.Frame.Linesize[cIdx];

            int stepX = 1 << hs;
            int stepY = VVC_GPM_WEIGHT_SIZE << vs;
            if (mirrorType == 0)
                weights = VvcGpmWeights.H(weightsIdx * 12544 + offY * VVC_GPM_WEIGHT_SIZE + offX);
            else if (mirrorType == 1)
            {
                stepX = -stepX;
                weights = VvcGpmWeights.H(weightsIdx * 12544 + offY * VVC_GPM_WEIGHT_SIZE + VVC_GPM_WEIGHT_SIZE - 1 - offX);
            }
            else
            {
                stepY = -stepY;
                weights = VvcGpmWeights.H(weightsIdx * 12544 + (VVC_GPM_WEIGHT_SIZE - 1 - offY) * VVC_GPM_WEIGHT_SIZE + offX);
            }

            for (int i = 0; i < 2; i++)
            {
                HPtr<MvField> mv = pu.GpmMv.H(i);
                int lx = mv.V.PredFlag - PF_L0;
                VvcRefPic refp = lc.Sc.Rpl[lx].Refs[mv.V.RefIdx[lx]];

                if (refp.Ref == null)
                    return;
                if (refp.IsScaled != 0)
                    McScaled(lc, tmp[i], refp, ref mv.V.Mv[lx], x, y, width, height, cIdx);
                else
                    Mc(lc, tmp[i], refp.Ref, ref mv.V.Mv[lx], x, y, width, height, cIdx);
            }
            fc.Vvcdsp.Inter.PutGpm(dst, dstStride, width, height, tmp[0], tmp[1], weights, stepX, stepY);
        }
        return;
    }

    internal static int CiipDeriveIntraWeight(VvcLocal lc, int x0, int y0, int width, int height)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        int x0b = (int)ModUIntP2((uint)x0, (uint)sps.CtbLog2SizeY);
        int y0b = (int)ModUIntP2((uint)y0, (uint)sps.CtbLog2SizeY);
        bool availableL = lc.CtbLeftFlag != 0 || x0b != 0;
        bool availableU = lc.CtbUpFlag != 0 || y0b != 0;
        int minPuWidth = fc.Ps.Pps.MinPuWidth;
        int w = 1;

        if (availableU && fc.Tab.Mvf[(y0 - 1 >> MIN_PU_LOG2) * minPuWidth + (x0 - 1 + width >> MIN_PU_LOG2)].PredFlag == PF_INTRA)
            w++;

        if (availableL && fc.Tab.Mvf[(y0 - 1 + height >> MIN_PU_LOG2) * minPuWidth + (x0 - 1 >> MIN_PU_LOG2)].PredFlag == PF_INTRA)
            w++;

        return w;
    }

    internal static void PredRegular(VvcLocal lc, ref MvField srcMvf, ref MvField origMvf, int x0, int y0, int sbw, int sbh, int sbBdofFlag, int cStart)
    {
        scoped ref MvField mvf = ref srcMvf;
        VvcFrameCtx fc = lc.Fc;
        int cEnd = fc.Ps.Sps.R.SpsChromaFormatIdc != 0 ? CR : 0;
        Span<VvcRefPic> refp = [default!, default!];
        MvField mv = default;

        if (PredGetRefs(lc, refp, ref mvf) < 0)
            return;

        if (mvf.PredFlag == PF_BI && lc.Sc.Sh.R.ShSliceType == VVC_SLICE_TYPE_B && fc.Ps.Pps.R.PpsWeightedBipredFlag == 0 && lc.Cu.Pu.DmvrFlag == 0 && sbBdofFlag == 0 && refp[0].Ref == refp[1].Ref && refp[0].IsScaled == 0 && refp[1].IsScaled == 0 && SameMv(mvf.Mv[0], mvf.Mv[1]))
        {
            mv = mvf;
            mv.PredFlag = PF_L0;
            mvf = ref mv;
        }

        for (int cIdx = cStart; cIdx <= cEnd; cIdx++)
        {
            HPtr<byte> dst = fc.Frame.Data[cIdx] + ((y0 >> fc.Ps.Sps.Vshift[cIdx]) * fc.Frame.Linesize[cIdx] + (x0 >> fc.Ps.Sps.Hshift[cIdx] << fc.Ps.Sps.PixelShift));
            int dstStride = fc.Frame.Linesize[cIdx];
            int hs = fc.Ps.Sps.Hshift[cIdx];
            int vs = fc.Ps.Sps.Vshift[cIdx];
            int x = x0 >> hs;
            int y = y0 >> vs;
            int w = sbw >> hs;
            int h = sbh >> vs;
            bool isLuma = cIdx == 0;
            bool doCiip = lc.Cu.CiipFlag != 0 && (isLuma || w > 2);
            HPtr<byte> inter = (doCiip ? lc.Pred.CiipTmp.H() : dst);
            int interStride = (int)(doCiip ? (ulong)MAX_PB_SIZE * 2UL : (ulong)dstStride);
            int doBdof = isLuma && sbBdofFlag != 0 ? 1 : 0;

            if (mvf.PredFlag != PF_BI)
            {
                int lx = mvf.PredFlag - PF_L0;

                if (refp[lx].IsScaled != 0)
                    McUniScaled(lc, inter, interStride, refp[lx], ref mvf, x, y, w, h, cIdx);
                else
                    McUni(lc, inter, interStride, refp[lx].Ref, ref mvf, x, y, w, h, cIdx);
            }
            else
            {
                if (refp[0].IsScaled != 0 || refp[1].IsScaled != 0)
                    McBiScaled(lc, inter, interStride, refp[0], refp[1], ref mvf, x, y, w, h, cIdx);
                else
                    McBi(lc, inter, interStride, refp[0].Ref, refp[1].Ref, ref mvf, ref origMvf, x, y, w, h, cIdx, doBdof);
            }
            if (doCiip)
            {
                int intraWeight = CiipDeriveIntraWeight(lc, x0, y0, sbw, sbh);
                fc.Vvcdsp.Intra.IntraPred(lc, x0, y0, sbw, sbh, cIdx);
                if (cIdx == 0 && lc.Sc.Sh.R.ShLmcsUsedFlag != 0)
                    fc.Vvcdsp.Lmcs.LmcsMap(inter, interStride, w, h, fc.Ps.Lmcs, false);
                fc.Vvcdsp.Inter.PutCiip(dst, dstStride, w, h, inter, interStride, intraWeight);
            }
        }
    }

    /// <summary>8.5.3.5 Parametric motion vector refinement process</summary>
    internal static int ParametricMvRefine(Ptr<int> sad, int stride)
    {
        int sadMinus = sad[-stride];
        int sadCenter = sad[0];
        int sadPlus = sad[stride];
        int dmvc = 0;
        int denom = sadMinus + sadPlus - (sadCenter << 1) << 3;
        if (denom == 0)
            dmvc = 0;
        else
        {
            if (sadMinus == sadCenter)
                dmvc = -8;
            else if (sadPlus == sadCenter)
                dmvc = 8;
            else
            {
                int num = (sadMinus - sadPlus) * (1 << 4);
                int signNum = 0;
                int quotient = 0;
                int counter = 3;
                if (num < 0)
                {
                    num = -num;
                    signNum = 1;
                }
                while (counter > 0)
                {
                    counter = counter - 1;
                    quotient = quotient << 1;
                    if (num >= denom)
                    {
                        num = num - denom;
                        quotient = quotient + 1;
                    }
                    denom = denom >> 1;
                }
                if (signNum == 1)
                    dmvc = -quotient;
                else
                    dmvc = quotient;
            }
        }
        return dmvc;
    }

    /// <summary>8.5.3 Decoder-side motion vector refinement process</summary>
    internal static void DmvrMvRefine(VvcLocal lc, ref MvField mvf, ref MvField origMv, ref int sbBdofFlag, VvcFrame ref0, VvcFrame ref1, int xOff, int yOff, int blockW, int blockH)
    {
        VvcFrameCtx fc = lc.Fc;
        int srRange = 2;
        Span<VvcFrame> refs = [ref0, ref1];
        Span<HPtr<short>> tmp = [lc.Pred.Tmp.H(), lc.Pred.Tmp1.H()];
        Stack25<int> sadBuf = default;
        Span<int> sad = sadBuf;
        int minDx = 0, minDy = 0, minSad = 0, dx = 0, dy = 0;

        origMv = mvf;
        minDx = minDy = dx = dy = 2;

        for (int i = 0; i <= L1; i++)
        {
            int predW = blockW + 2 * srRange;
            int predH = blockH + 2 * srRange;
            ref Mv mv = ref mvf.Mv[i];
            int mx = mv.X & 15;
            int my = mv.Y & 15;
            int ox = xOff + (mv.X >> 4) - srRange;
            int oy = yOff + (mv.Y >> 4) - srRange;
            VvcFrame @ref = refs[i];
            int srcStride = @ref.Frame.Linesize[0];
            HPtr<byte> src = @ref.Frame.Data[0];
            int wrapEnabled = fc.Ps.Pps.R.PpsRefWraparoundEnabledFlag;

            EmulatedEdge(lc, lc.Pred.EdgeEmuBuffer.H(), ref src, ref srcStride, @ref, ox, oy, ox, oy, predW, predH, wrapEnabled, 0, 0, BILINEAR_EXTRA_AFTER);
            fc.Vvcdsp.Inter.Dmvr(my != 0 ? 1 : 0, mx != 0 ? 1 : 0, tmp[i], src, srcStride, predH, (long)mx, (long)my, predW);
        }

        minSad = fc.Vvcdsp.Inter.Sad(tmp[0], tmp[1], dx, dy, blockW, blockH);
        minSad -= minSad >> 2;
        sad[dy * 5 + dx] = minSad;

        if (minSad >= blockW * blockH)
        {
            InlineArray2<int> dmvBuf = default;
            Span<int> dmv = dmvBuf;
            fc.Vvcdsp.Inter.SadSearch(tmp[0], tmp[1], blockW, blockH, sad);
            // 8.5.3.4 Array entry selection process
            for (dy = 0; dy < SAD_ARRAY_SIZE; dy++)
            {
                for (dx = 0; dx < SAD_ARRAY_SIZE; dx++)
                {
                    if (dx != srRange || dy != srRange)
                    {
                        if (sad[dy * 5 + dx] < minSad)
                        {
                            minSad = sad[dy * 5 + dx];
                            minDx = dx;
                            minDy = dy;
                        }
                    }
                }
            }
            dmv[0] = (minDx - srRange) * (1 << 4);
            dmv[1] = (minDy - srRange) * (1 << 4);
            if (minDx != 0 && minDx != 4 && minDy != 0 && minDy != 4)
            {
                dmv[0] += ParametricMvRefine(sad.P(minDy * 5 + minDx), 1);
                dmv[1] += ParametricMvRefine(sad.P(minDy * 5 + minDx), SAD_ARRAY_SIZE);
            }

            for (int i = 0; i <= L1; i++)
            {
                ref Mv mv = ref mvf.Mv[i];
                mv.X += (1 - 2 * i) * dmv[0];
                mv.Y += (1 - 2 * i) * dmv[1];
                VvcClipMv(new Ptr<Mv>(ref mv));
            }
        }
        if (minSad < 2 * blockW * blockH)
            sbBdofFlag = 0;
    }

    internal static void SetDmvrInfo(VvcFrameCtx fc, int x0, int y0, int width, int height, ref MvField mvf)
    {
        int stride = CeilRShift(fc.Ps.Pps.Width, COL_MVF_LOG2);
        int x1 = CeilRShift(x0 + width, COL_MVF_LOG2);
        int y1 = CeilRShift(y0 + height, COL_MVF_LOG2);

        for (int y = CeilRShift(y0, COL_MVF_LOG2); y < y1; y++)
        {
            for (int x = CeilRShift(x0, COL_MVF_LOG2); x < x1; x++)
                fc.Ref.TabDmvrMvf[y * stride + x] = mvf;
        }
    }

    internal static void DeriveSbMv(VvcLocal lc, ref MvField mv, ref MvField origMv, ref int sbBdofFlag, int x0, int y0, int sbw, int sbh)
    {
        VvcFrameCtx fc = lc.Fc;
        PredictionUnit pu = lc.Cu.Pu;

        origMv = mv = VvcGetMvf(fc, x0, y0)[0];
        if (pu.BdofFlag != 0)
            sbBdofFlag = 1;
        if (pu.DmvrFlag != 0)
        {
            Span<VvcRefPic> refp = [default!, default!];
            if (PredGetRefs(lc, refp, ref mv) < 0)
                return;
            DmvrMvRefine(lc, ref mv, ref origMv, ref sbBdofFlag, refp[0].Ref, refp[1].Ref, x0, y0, sbw, sbh);
            SetDmvrInfo(fc, x0, y0, sbw, sbh, ref mv);
        }
    }

    internal static int SameSubblockMotion(HPtr<MvField> a, HPtr<MvField> b)
    {
        if (a.V.PredFlag != b.V.PredFlag || a.V.BcwIdx != b.V.BcwIdx || a.V.HpelIfIdx != b.V.HpelIfIdx || a.V.CiipFlag != b.V.CiipFlag)
            return 0;
        for (int i = 0; i <= L1; i++)
        {
            if ((a.V.PredFlag & i + 1) != 0)
            {
                if (a.V.RefIdx[i] != b.V.RefIdx[i] || !SameMv(a.V.Mv[i], b.V.Mv[i]))
                    return 0;
            }
        }
        return 1;
    }

    internal static int CanMergeSubblocks(VvcLocal lc, int sbw, int sbh)
    {
        CodingUnit cu = lc.Cu;
        PredictionUnit pu = cu.Pu;
        RefPicList[] rpl = lc.Sc.Rpl;

        if (pu.MergeSubblockFlag == 0 || pu.DmvrFlag != 0 || pu.BdofFlag != 0 || cu.CiipFlag != 0 || sbw != 8 || sbh != 8 || (pu.Mi.NumSbX == 1 && pu.Mi.NumSbY == 1) || lc.Fc.Ps.Pps.R.PpsRefWraparoundEnabledFlag != 0)
            return 0;

        return rpl[0].Refs[0].Ref != null && rpl[0].Refs[0].IsScaled == 0 && (!(lc.Sc.Sh.R.ShSliceType == VVC_SLICE_TYPE_B) || (rpl[1].Refs[0].Ref != null && rpl[1].Refs[0].IsScaled == 0)) ? 1 : 0;
    }

    internal static void PredMergedSubblocks(VvcLocal lc, int sbw, int sbh)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        MotionInfo mi = cu.Pu.Mi;
        bool vertical = cu.CbHeight > cu.CbWidth;
        int outer = vertical ? mi.NumSbX : mi.NumSbY;
        int inner = vertical ? mi.NumSbY : mi.NumSbX;
        int stride = fc.Ps.Pps.MinPuWidth;
        int @base = (cu.Y0 >> MIN_PU_LOG2) * stride + (cu.X0 >> MIN_PU_LOG2);
        int outerStep = vertical ? sbw >> MIN_PU_LOG2 : (sbh >> MIN_PU_LOG2) * stride;
        int innerStep = vertical ? (sbh >> MIN_PU_LOG2) * stride : sbw >> MIN_PU_LOG2;

        for (int i = 0; i < outer; i++)
        {
            for (int j = 0; j < inner;)
            {
                int row = @base + i * outerStep;
                HPtr<MvField> cur = fc.Tab.Mvf + (row + j * innerStep);
                int x = cu.X0 + (vertical ? i : j) * sbw;
                int y = cu.Y0 + (vertical ? j : i) * sbh;
                int end = j + 1;

                while (end < inner && SameSubblockMotion(cur, fc.Tab.Mvf + (row + end * innerStep)) != 0)
                    end++;

                if (vertical)
                {
                    int length = (end - j) * sbh;
                    int height = length > 16 && (length & 15) != 0 ? length & ~15 : length;

                    PredRegular(lc, ref cur.V, ref cur.V, x, y, sbw, height, 0, 0);
                    if (height != length)
                        PredRegular(lc, ref cur.V, ref cur.V, x, y + height, sbw, length - height, 0, 0);
                }
                else
                {
                    int length = (end - j) * sbw;

                    while (length != 0)
                    {
                        int width = 1 << 31 - BitOperations.LeadingZeroCount((uint)(uint)(length | 1));
                        PredRegular(lc, ref cur.V, ref cur.V, x, y, width, sbh, 0, 0);
                        x += width;
                        length -= width;
                    }
                }
                j = end;
            }
        }
    }

    /// <summary>
    /// Reads one byte of every cache line that the prediction of the coding unit is going to need, of all planes and both references. These
    /// loads do not depend on each other, so the processor waits for all of them at once instead of for each row when it is filtered.
    /// </summary>
    private static void TouchReferences(VvcLocal lc, CodingUnit cu)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        // with several motion vectors the one in the middle stands for all
        MvField mvf = VvcGetMvf(fc, cu.X0 + (cu.CbWidth >> 1), cu.Y0 + (cu.CbHeight >> 1))[0];
        int planes = sps.R.SpsChromaFormatIdc != 0 ? 3 : 1, ps = sps.PixelShift, sum = 0;
        RefPicList[] rpl = lc.Sc.Rpl;
        for (int lx = 0; lx < 2; lx++)
        {
            if ((mvf.PredFlag & lx + 1) == 0) continue;
            VvcRefPic pic = rpl[lx].Refs[mvf.RefIdx[lx]];
            if (pic.Ref == null || pic.IsScaled != 0) continue;
            Mv mv = mvf.Mv[lx];
            for (int c = 0; c < planes; c++)
            {
                int hs = sps.Hshift[c], vs = sps.Vshift[c], before = c == 0 ? 3 : 1, extra = c == 0 ? 7 : 3;
                byte[]? a = pic.Ref.Frame.Data[c].A;
                int stride = pic.Ref.Frame.Linesize[c], width = (cu.CbWidth >> hs) + extra << ps, rows = (cu.CbHeight >> vs) + extra;
                int o = pic.Ref.Frame.Data[c].O + ((cu.Y0 >> vs) + (mv.Y >> 4 + vs) - before) * stride + ((cu.X0 >> hs) + (mv.X >> 4 + hs) - before << ps);
                // outside of the picture: that takes the slow way anyway
                if (a is null || o < 0 || (long)o + (long)(rows - 1) * stride + width > a.Length) continue;
                sum += Touch(a, o, stride, width, rows);
            }
        }
        lc.Touched = sum;
    }

    private static int Touch(byte[] a, int o, int stride, int width, int rows)
    {
        int sum = 0;
        if (width <= 64)
            for (; rows > 0; rows--, o += stride) sum += a[o] + a[o + width - 1];
        else
            for (; rows > 0; rows--, o += stride)
            {
                for (int x = 0; x < width; x += 64) sum += a[o + x];
                sum += a[o + width - 1];
            }
        return sum;
    }

    internal static void PredRegularBlk(VvcLocal lc, int skipCiip)
    {
        CodingUnit cu = lc.Cu;
        PredictionUnit pu = lc.Cu.Pu;
        MotionInfo mi = pu.Mi;
        MvField mv = default, origMv = default;
        int sbw = 0, sbh = 0, sbBdofFlag = 0;

        if (cu.CiipFlag != 0 && skipCiip != 0)
            return;

        sbw = cu.CbWidth / mi.NumSbX;
        sbh = cu.CbHeight / mi.NumSbY;
        if (CanMergeSubblocks(lc, sbw, sbh) != 0)
        {
            PredMergedSubblocks(lc, sbw, sbh);
            return;
        }

        for (int sby = 0; sby < mi.NumSbY; sby++)
        {
            for (int sbx = 0; sbx < mi.NumSbX; sbx++)
            {
                int x0 = cu.X0 + sbx * sbw;
                int y0 = cu.Y0 + sby * sbh;

                if (cu.CiipFlag != 0)
                    VvcSetNeighbourAvailable(lc, x0, y0, sbw, sbh);

                DeriveSbMv(lc, ref mv, ref origMv, ref sbBdofFlag, x0, y0, sbw, sbh);
                PredRegular(lc, ref mv, ref origMv, x0, y0, sbw, sbh, sbBdofFlag, 0);
            }
        }
    }

    internal static void DeriveAffineMvc(ref MvField mvc, VvcFrameCtx fc, HPtr<MvField> mv, int x0, int y0, int sbw, int sbh)
    {
        int hs = fc.Ps.Sps.Hshift[1];
        int vs = fc.Ps.Sps.Vshift[1];
        HPtr<MvField> mv2 = VvcGetMvf(fc, x0 + hs * sbw, y0 + vs * sbh);
        mvc = mv[0];

        // Due to different pred_flag, one of the motion vectors may have an invalid value.
        // Cast them to an unsigned type to avoid undefined behavior.
        mvc.Mv[0].X += (int)(uint)mv2.V.Mv[0].X;
        mvc.Mv[0].Y += (int)(uint)mv2.V.Mv[0].Y;
        mvc.Mv[1].X += (int)(uint)mv2.V.Mv[1].X;
        mvc.Mv[1].Y += (int)(uint)mv2.V.Mv[1].Y;
        VvcRoundMv(((Span<Mv>)mvc.Mv).P(), 0, 1);
        VvcRoundMv(((Span<Mv>)mvc.Mv).P(1), 0, 1);
    }

    internal static int IdenticalAffineMotion(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        MotionInfo mi = lc.Cu.Pu.Mi;
        VvcRefPic ref0 = null!, ref1 = null!;

        if (mi.PredFlag != PF_BI || !(lc.Sc.Sh.R.ShSliceType == VVC_SLICE_TYPE_B) || fc.Ps.Pps.R.PpsWeightedBipredFlag != 0)
            return 0;

        ref0 = lc.Sc.Rpl[0].Refs[mi.RefIdx[0]];
        ref1 = lc.Sc.Rpl[1].Refs[mi.RefIdx[1]];
        if (ref0.Ref == null || ref0.Ref != ref1.Ref || ref0.IsScaled != 0 || ref1.IsScaled != 0)
            return 0;

        return SameMvs(mi.Mv, mi.Mv.AsSpan(3), mi.MotionModelIdc + 1) ? 1 : 0;
    }

    internal static void PredAffinePlane(VvcLocal lc, Span<VvcRefPic> refp, ref MvField first, int cIdx, int sbw, int sbh)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        PredictionUnit pu = cu.Pu;
        MotionInfo mi = pu.Mi;
        VvcSps sps = fc.Ps.Sps;
        VvcDsp inter = fc.Vvcdsp.Inter;
        bool isChroma = cIdx != 0;
        int hs = sps.Hshift[cIdx];
        int vs = sps.Vshift[cIdx];
        int mvShiftX = 4 + hs;
        int mvShiftY = 4 + vs;
        int maskX = (1 << mvShiftX) - 1;
        int maskY = (1 << mvShiftY) - 1;
        int idx = 31 - BitOperations.LeadingZeroCount((uint)(uint)(sbw | 1)) - 1;
        int before = isChroma ? CHROMA_EXTRA_BEFORE : LUMA_EXTRA_BEFORE;
        int after = isChroma ? CHROMA_EXTRA_AFTER : LUMA_EXTRA_AFTER;
        int subpicIdx = lc.Sc.Sh.R.CurrSubpicIdx;
        int pixelSize = 1 << sps.PixelShift;
        bool isBi = first.PredFlag == PF_BI;
        int firstLx = isBi ? 0 : first.PredFlag - PF_L0;
        int lastLx = isBi ? L1 : firstLx;
        int dstStride = fc.Frame.Linesize[cIdx];
        HPtr<byte> dstBase = fc.Frame.Data[cIdx];
        int mvStride = fc.Ps.Pps.MinPuWidth;
        Span<HPtr<short>> tmp = [lc.Pred.Tmp.H(), lc.Pred.Tmp1.H()];
        HPtr<short> profTmp = (isBi ? lc.Pred.ProfTmp.H() : tmp[0]) + (PROF_TEMP_OFFSET * (sps.BitDepth + 2 >> 3));
        Span<HPtr<byte>> srcBase = [default!, default!];
        InlineArray2<int> srcStrideBuf = default;
        Span<int> srcStride = srcStrideBuf;
        InlineArray2<VvcRect> boundsBuf = default;
        Span<VvcRect> bounds = boundsBuf;
        int denom = 0, w0 = 0, w1 = 0, offset = 0;
        int weighted = isBi ? DeriveWeightBi(ref denom, ref w0, ref w1, ref offset, lc, ref first, cIdx, 0) : DeriveWeightUni(ref denom, ref w0, ref offset, lc, ref first, cIdx);

        for (int lx = firstLx; lx <= lastLx; lx++)
        {
            if (refp[lx].IsScaled == 0)
            {
                VvcFrame @ref = refp[lx].Ref;
                srcBase[lx] = @ref.Frame.Data[cIdx];
                srcStride[lx] = @ref.Frame.Linesize[cIdx];

                SubpicGetRect(ref bounds[lx], @ref, subpicIdx, isChroma ? 1 : 0);
                bounds[lx].L += before;
                bounds[lx].T += before;
                bounds[lx].R -= sbw + after;
                bounds[lx].B -= sbh + after;
            }
        }

        for (int sby = 0; sby < mi.NumSbY; sby += 1 << vs)
        {
            int y0 = cu.Y0 + sby * sbh;
            int y = y0 >> vs;
            HPtr<MvField> row = fc.Tab.Mvf + (y0 >> MIN_PU_LOG2) * mvStride;

            for (int sbx = 0; sbx < mi.NumSbX; sbx += 1 << hs)
            {
                int x0 = cu.X0 + sbx * sbw;
                int x = x0 >> hs;
                HPtr<MvField> mvf = row + (x0 >> MIN_PU_LOG2);
                HPtr<byte> dst = dstBase + (y * dstStride + x * pixelSize);
                MvField mvc = default;

                if (!isChroma)
                {
                    if (isBi)
                        LumaProfBi(lc, dst, dstStride, tmp, profTmp, refp, mvf, bounds, srcBase, srcStride, x, y, sbw, sbh, idx, weighted, denom, w0, w1, offset);
                    else if (refp[firstLx].IsScaled != 0)
                        McUniScaled(lc, dst, dstStride, refp[firstLx], ref mvf.V, x, y, sbw, sbh, 0);
                    else
                        LumaProfUni(lc, dst, dstStride, profTmp, refp[firstLx].Ref, ref mvf.V.Mv[firstLx], ref bounds[firstLx], srcBase[firstLx], srcStride[firstLx], x, y, sbw, sbh, idx, firstLx, weighted, denom, w0, offset);
                    continue;
                }

                DeriveAffineMvc(ref mvc, fc, mvf, x0, y0, sbw, sbh);

                for (int lx = firstLx; lx <= lastLx; lx++)
                {
                    ref Mv mv = ref mvc.Mv[lx];
                    int mx = (int)(((uint)mv.X & (uint)maskX) << 1 - hs);
                    int my = (int)(((uint)mv.Y & (uint)maskY) << 1 - vs);
                    int ox = x + (mv.X >> mvShiftX);
                    int oy = y + (mv.Y >> mvShiftY);
                    HPtr<sbyte> hf = VvcInterChromaFilters.H(mx * 4);
                    HPtr<sbyte> vf = VvcInterChromaFilters.H(my * 4);
                    int stride = srcStride[lx];
                    HPtr<byte> src = AffineSrc(lc, refp[lx].Ref, ref bounds[lx], srcBase[lx], ref stride, ox, oy, sbw, sbh, 1);

                    if (isBi)
                        inter.Put(CHROMA, idx, my != 0 ? 1 : 0, mx != 0 ? 1 : 0, tmp[lx], src, stride, sbh, hf, vf, sbw);
                    else if (weighted != 0)
                        inter.PutUniW(CHROMA, idx, my != 0 ? 1 : 0, mx != 0 ? 1 : 0, dst, dstStride, src, stride, sbh, denom, w0, offset, hf, vf, sbw);
                    else
                        inter.PutUni(CHROMA, idx, my != 0 ? 1 : 0, mx != 0 ? 1 : 0, dst, dstStride, src, stride, sbh, hf, vf, sbw);
                }

                if (isBi)
                    AffineAverage(inter, dst, dstStride, tmp, sbw, sbh, weighted, denom, w0, w1, offset);
            }
        }
    }

    internal static void PredAffineBlk(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        PredictionUnit pu = cu.Pu;
        MotionInfo mi = pu.Mi;
        VvcSps sps = fc.Ps.Sps;
        int sbw = cu.CbWidth / mi.NumSbX;
        int sbh = cu.CbHeight / mi.NumSbY;
        MvField first = VvcGetMvf(fc, cu.X0, cu.Y0)[0];
        Span<VvcRefPic> refp = [default!, default!];

        if (PredGetRefs(lc, refp, ref first) < 0)
            return;

        if (IdenticalAffineMotion(lc) != 0)
            first.PredFlag = PF_L0;

        PredAffinePlane(lc, refp, ref first, 0, sbw, sbh);

        if (sps.R.SpsChromaFormatIdc == 0)
            return;

        if (cu.CiipFlag != 0 || pu.DmvrFlag != 0 || ((first.PredFlag & PF_L0) != 0 && refp[0].IsScaled != 0) || ((first.PredFlag & PF_L1) != 0 && refp[1].IsScaled != 0))
        {
            int hs = sps.Hshift[1];
            int vs = sps.Vshift[1];

            for (int sby = 0; sby < mi.NumSbY; sby += 1 << vs)
            {
                for (int sbx = 0; sbx < mi.NumSbX; sbx += 1 << hs)
                {
                    int x = cu.X0 + sbx * sbw;
                    int y = cu.Y0 + sby * sbh;
                    HPtr<MvField> mv = VvcGetMvf(fc, x, y);
                    MvField mvc = default;

                    DeriveAffineMvc(ref mvc, fc, mv, x, y, sbw, sbh);
                    mvc.PredFlag = first.PredFlag;
                    PredRegular(lc, ref mvc, ref mvc, x, y, sbw << hs, sbh << vs, 0, CB);
                }
            }
        }
        else
        {
            for (int cIdx = CB; cIdx <= CR; cIdx++)
                PredAffinePlane(lc, refp, ref first, cIdx, sbw, sbh);
        }
    }

    internal static void PredictInter(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        PredictionUnit pu = cu.Pu;

        if (pu.MergeGpmFlag != 0)
            PredGpmBlk(lc);
        else if (pu.InterAffineFlag != 0)
            PredAffineBlk(lc);
        else
        {
            PredRegularBlk(lc, 1);    // intra block is not ready yet, skip ciip
        }

        if (lc.Sc.Sh.R.ShLmcsUsedFlag != 0 && cu.CiipFlag == 0)
        {
            HPtr<byte> dst0 = fc.Frame.Data[0] + ((cu.Y0 >> fc.Ps.Sps.Vshift[0]) * fc.Frame.Linesize[0] + (cu.X0 >> fc.Ps.Sps.Hshift[0] << fc.Ps.Sps.PixelShift));
            fc.Vvcdsp.Lmcs.LmcsMap(dst0, fc.Frame.Linesize[0], cu.CbWidth, cu.CbHeight, fc.Ps.Lmcs, false);
        }
    }

    internal static int VvcPredictInter(VvcLocal lc, int rs)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = fc.Tab.Units[rs].Head;

        for (CodingUnit next = cu; next != null; next = next.Next)
            if (IsInterLuma(next)) TouchReferences(lc, next);
        while (cu != null)
        {
            lc.Cu = cu;
            if (IsInterLuma(cu))
                PredictInter(lc);
            cu = cu.Next;
        }

        return 0;
    }

    internal static void VvcPredictCiip(VvcLocal lc)
    {
        // todo: refact out ciip from pred_regular_blk
        PredRegularBlk(lc, 0);
    }
}
