// Port of libvpx vp9/encoder/vp9_pickmode.c and vpx_dsp/avg.c (BSD-3-Clause; Copyright (c) 2012, 2014 The WebM project authors).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using static SharpFF.Codec.LibVpx.Vp9Const;
using static SharpFF.Codec.LibVpx.Vp9EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>The fast choice of modes for real time encoding: costs are estimated from variances instead of coding the block.</summary>
internal sealed partial class Vp9BlockCoder
{
    /// <summary>CONTENT_STATE_SB.</summary>
    public const int LowSadLowSumdiff = 1, LowSadHighSumdiff = 2, HighSadLowSumdiff = 3, HighSadHighSumdiff = 4, LowVarHighSumdiff = 5, VeryHighSad = 6;

    /// <summary>PRED_BUFFER.</summary>
    private struct PredBuffer
    {
        public byte[] Data;
        public int Off, Stride;
        public bool InUse;
    }

    private readonly PredBuffer[] _preds = new PredBuffer[4];
    private readonly byte[] _predData = new byte[3 * 64 * 64 * 2];
    private readonly uint[] _sse8 = new uint[64], _var8 = new uint[64], _sse16 = new uint[16], _var16 = new uint[16], _sse32 = new uint[4], _var32 = new uint[4];
    private readonly int[] _sum8 = new int[64], _sum16 = new int[16], _sum32 = new int[4];

    private static ReadOnlySpan<byte> Position16x16 => [9, 10, 13, 14, 11, 12, 15, 16, 17, 18, 21, 22, 19, 20, 23, 24];

    /// <summary>mv_refs_rt: a shorter search for vector candidates; true when no neighbour moves differently.</summary>
    private bool FindMvRefsFast(int refFrame, ref Pair<Mv> list, int miRow, int miCol)
    {
        int counter = 0;
        list = default;
        bool constant = FindMvRefsFast(refFrame, ref list, miRow, miCol, ref counter);
        MiExt.ModeContext[refFrame] = CounterToContext[counter];
        for (int i = 0; i < 2; i++) list[i].Clamp(MbToLeftEdge - MvBorder, MbToRightEdge + MvBorder, MbToTopEdge - MvBorder, MbToBottomEdge + MvBorder);
        return constant;
    }

    private bool FindMvRefsFast(int refFrame, ref Pair<Mv> list, int miRow, int miCol, ref int counter)
    {
        int count = 0, i;
        bool different = false;
        var positions = MvRefBlocks.Slice(Mi.SbType * 16, 16);
        ModeInfo? At(ReadOnlySpan<int> p, int k)
        {
            int r = miRow + p[2 * k], c = miCol + p[2 * k + 1];
            return r >= 0 && c >= Tile.MiColStart && r < Cm.MiRows && c < Tile.MiColEnd ? Grid[GridPos + p[2 * k + 1] + p[2 * k] * Cm.MiStride] : null;
        }
        for (i = 0; i < 2; i++)
        {
            if (At(positions, i) is not { } m) continue;
            counter += Mode2Counter[m.Mode];
            different = true;
            if (m.RefFrame[0] == refFrame && AddCandidate(m.Mv[0], ref list, ref count)) return false;
        }
        for (; i < 8 && count == 0; i++)
        {
            if (At(positions, i) is not { } m) continue;
            different = true;
            if (m.RefFrame[0] == refFrame) AddCandidate(m.Mv[0], ref list, ref count);
        }
        if (!different || count != 0) return true;
        int bias = Cm.SignBias[refFrame];
        for (i = 0; i < 8; i++)
        {
            if (At(positions, i) is not { IsInter: true } m) continue;
            int r0 = m.RefFrame[0], r1 = m.RefFrame[1];
            if (r0 != refFrame && AddCandidate(Cm.SignBias[r0] != bias ? -m.Mv[0] : m.Mv[0], ref list, ref count)) return true;
            if (r1 > IntraFrame && r1 != refFrame && m.Mv[1] != m.Mv[0] && AddCandidate(Cm.SignBias[r1] != bias ? -m.Mv[1] : m.Mv[1], ref list, ref count)) return true;
        }
        return true;
    }

    /// <summary>combined_motion_search: whole sample and, when its rate is not already too high, fractional search.</summary>
    private bool CombinedMotionSearch(int bsize, ref Mv mv, out int rateMv, long bestRd)
    {
        int r = Mi.RefFrame[0], w = 4 * Num4x4BlocksWideLookup[bsize], h = 4 * Num4x4BlocksHighLookup[bsize];
        var refMv = MiExt.RefMvs[r][0];
        Span<int> costList = Zeroed(_newCostList);
        var limits = Limits;
        SetMvSearchRange(ref Limits, refMv);
        if (Cpi.Oxcf.Speed > 5 && LowvarHighSumdiff)
        {
            Limits.ColMin = Math.Max(Limits.ColMin, -10);
            Limits.RowMin = Math.Max(Limits.RowMin, -10);
            Limits.ColMax = Math.Min(Limits.ColMax, 10);
            Limits.RowMax = Math.Min(Limits.RowMax, 10);
        }
        var full = MvBestRefIndex[r] < 2 ? MiExt.RefMvs[r][MvBestRefIndex[r]] : PredMv[r];
        full = new Mv(full.Row >> 3, full.Col >> 3);
        if (SbUseMvPart) mv = new Mv(SbMvRowPart >> 3, SbMvColPart >> 3);
        else FullPixelSearch(bsize, ref full, Sf.Mv.FullpelSearchStepParam, Sf.Mv.SearchMethod, SadPerBit16, CondCosts(costList), refMv, out mv, int.MaxValue, false);
        Limits = limits;
        rateMv = MvBitCost(new Mv(mv.Row * 8, mv.Col * 8), refMv, 108);
        if (RdCostOf(rateMv + InterModeCost(NewMv, MiExt.ModeContext[r]), 0) > bestRd) return false;
        if (Cpi.UseSvc && Cpi.Svc.NonReferenceFrame && mv.IsZero) return true;
        int stop = Sf.Mv.SubpelForceStop;
        if (Sf.Mv.EnableAdaptiveSubpelForceStop)
            stop = Math.Abs((int)mv.Row) >= Sf.Mv.AdaptMvThresh || Math.Abs((int)mv.Col) >= Sf.Mv.AdaptMvThresh ? Sf.Mv.ForceStopAbove : Sf.Mv.ForceStopBelow;
        FindSubpel(SubpelMethod, ref mv, refMv, Cm.AllowHighPrecisionMv, ErrorPerBit, w, h, stop, Sf.Mv.SubpelSearchLevel, CondCosts(costList), true, out _, out uint sse, null, Sf.UseAccurateSubpelSearch);
        PredSse[r] = sse;
        rateMv = MvBitCost(mv, refMv, 108);
        return true;
    }

    private static uint Difference(uint a, uint b) => a > b ? a - b : b - a;

    /// <summary>calculate_variance: joins four values of a level into one of the next.</summary>
    private static void JoinVariances(int nw, int nh, int shift, uint[] sseIn, int[] sumIn, uint[] var, uint[] sse, int[] sum)
    {
        for (int y = 0, k = 0; y < nh; y += 2)
            for (int x = 0; x < nw; x += 2, k++)
            {
                int i = y * nw + x;
                sse[k] = sseIn[i] + sseIn[i + 1] + sseIn[i + nw] + sseIn[i + nw + 1];
                sum[k] = sumIn[i] + sumIn[i + 1] + sumIn[i + nw] + sumIn[i + nw + 1];
                var[k] = Difference(sse[k], (uint)((long)sum[k] * sum[k] >> shift));
            }
    }

    private static bool Boosted(int segment) => segment is 1 or 2;

    /// <summary>calculate_tx_size.</summary>
    private int EstimateTxSize(int bsize, uint var, uint sse, long acThr, bool intra)
    {
        bool cyclic = Cpi.Oxcf.AqMode == AqMode.CyclicRefresh, limit = !(cyclic && (SourceVariance == 0 || var < (intra ? (uint)acThr : 1)));
        int largest = Math.Min((int)MaxTxsizeLookup[bsize], TxModeToBiggestTxSize[Cm.TxMode]);
        if (Cm.TxMode != TxModeSelect) return largest;
        int tx = sse > var << 2 ? largest : Tx8x8;
        if (cyclic && limit && Boosted(Mi.SegmentId)) tx = Tx8x8;
        else if (tx > Tx16x16 && limit) tx = Tx16x16;
        return Cpi.Oxcf.Content == TuneContent.Screen && tx == Tx8x8 && bsize <= Block16x16 && var >> 5 > (uint)acThr ? Tx4x4 : tx;
    }

    /// <summary>The common end of the two estimates for luma.</summary>
    private void ModelParts(int bsize, uint var, uint sse, bool skipDc, out int rate, out long dist)
    {
        int log2 = NumPelsLog2Lookup[bsize], shift = Cm.BitDepth - 5;
        var dequant = Planes[0].Q.Dequant;
        if (skipDc) (rate, dist) = (0, (long)(sse - var) << 4);
        else
        {
            ModelRdFromVar(sse - var, log2, (uint)dequant[0] >> shift, out rate, out dist);
            rate >>= 1;
            dist <<= 3;
        }
        ModelRdFromVar(var, log2, (uint)dequant[1] >> shift, out int r, out long d);
        rate += r;
        dist += d << 4;
    }

    /// <summary>model_rd_for_sb_y_large: also finds blocks of which nothing has to be coded.</summary>
    private void ModelLumaLarge(int bsize, out int rate, out long dist, out uint varY, out uint sseY, ref bool early, ref bool uvDone0, ref bool uvDone1)
    {
        var p = Planes[0];
        int bw = BWidthLog2Lookup[bsize], bh = BHeightLog2Lookup[bsize], w = 4 << bw, h = 4 << bh, sum = 0;
        long dcThr = (uint)(p.Q.Dequant[0] * p.Q.Dequant[0]) >> 6, acThr = (uint)(p.Q.Dequant[1] * p.Q.Dequant[1]) >> 6;
        uint sse = 0;
        for (int y = 0, k = 0; y < h; y += 8)
            for (int x = 0; x < w; x += 8, k++)
            {
                Dsp.Variance(p.Src.Buf, p.Src.Off + y * p.Src.Stride + x, p.Src.Stride, p.Dst.Buf, p.Dst.Off + y * p.Dst.Stride + x, p.Dst.Stride, 8, 8, out _sse8[k], out _sum8[k]);
                sse += _sse8[k];
                sum += _sum8[k];
                _var8[k] = Difference(_sse8[k], (uint)((long)_sum8[k] * _sum8[k] >> 6));
            }
        uint var = Difference(sse, (uint)((long)sum * sum) >> (bw + bh + 4));
        (varY, sseY) = (var, sse);
        if (Cpi.Oxcf.Speed >= 8 && Math.Abs(sum) >> (bw + bh) < 5) acThr *= Cm.Width <= 640 && Cm.Height <= 480 ? 4 : 2;
        int tx = Math.Max(EstimateTxSize(bsize, var, sse, acThr, false), Tx8x8);
        Mi.TxSize = tx;
        if (Cpi.Oxcf.Content == TuneContent.Screen && ZeroTempSadSource && SourceVariance == 0) dcThr <<= 1;
        if (tx >= Tx16x16) JoinVariances(w >> 3, h >> 3, 8, _sse8, _sum8, _var16, _sse16, _sum16);
        if (tx == Tx32x32) JoinVariances(w >> 4, h >> 4, 10, _sse16, _sum16, _var32, _sse32, _sum32);
        int num = 1 << (bw + bh - 2 * tx);
        ReadOnlySpan<uint> sseTx = (tx == Tx8x8 ? _sse8 : tx == Tx16x16 ? _sse16 : _sse32).AsSpan(0, num), varTx = (tx == Tx8x8 ? _var8 : tx == Tx16x16 ? _var16 : _var32).AsSpan(0, num);
        bool ac = true, dc = true;
        for (int k = 0; k < num; k++)
        {
            ac &= varTx[k] < acThr || var == 0;
            dc &= sseTx[k] - varTx[k] < dcThr || sse == var;
        }
        SkipTxfm[0] = (byte)(!ac ? SkipTxfmNone : dc ? SkipTxfmAcDc : SkipTxfmAcOnly);
        if (!ac || !dc)
        {
            ModelParts(bsize, var, sse, !ac && dc, out rate, out dist);
            return;
        }
        (rate, dist) = (0, (long)sse << 4);
        for (int i = 1; i <= 2; i++)
        {
            var uv = Planes[i];
            int bs = uv.BlockSize(bsize), t = uv.UvTxSize(Mi), sf = BWidthLog2Lookup[bs] - t + BHeightLog2Lookup[bs] - t;
            uint dcUv = (uint)(uv.Q.Dequant[0] * uv.Q.Dequant[0] >> (6 - sf)), acUv = (uint)(uv.Q.Dequant[1] * uv.Q.Dequant[1] >> (6 - sf));
            BuildInterPredictors(bsize, i, i);
            if (i == 1) uvDone0 = true;
            else uvDone1 = true;
            uint v = PlaneVariance(uv, bs, out uint s);
            if (!((v < acUv || v == 0) && (s - v < dcUv || s == v))) return;
        }
        early = true;
    }

    private uint PlaneVariance(Vp9Plane p, int bs, out uint sse) =>
        Dsp.Variance(p.Src.Buf, p.Src.Off, p.Src.Stride, p.Dst.Buf, p.Dst.Off, p.Dst.Stride, 4 * Num4x4BlocksWideLookup[bs], 4 * Num4x4BlocksHighLookup[bs], out sse);

    /// <summary>model_rd_for_sb_y.</summary>
    private void ModelLuma(int bsize, out int rate, out long dist, out uint varY, out uint sseY, bool intra)
    {
        var p = Planes[0];
        long dcThr = p.QuantThreshDc >> 6, acThr = p.QuantThreshAc >> 6;
        uint var = PlaneVariance(p, bsize, out uint sse);
        (varY, sseY) = (var, sse);
        int tx = Mi.TxSize = EstimateTxSize(bsize, var, sse, acThr, intra), blocks = BWidthLog2Lookup[bsize] + BHeightLog2Lookup[bsize] - 2 * tx;
        uint sseTx = sse >> blocks, varTx = var >> blocks;
        bool ac = varTx < acThr || var == 0, dc = sseTx - varTx < dcThr || sse == var;
        SkipTxfm[0] = (byte)(!ac ? SkipTxfmNone : dc ? SkipTxfmAcDc : SkipTxfmAcOnly);
        if (ac && dc) (rate, dist) = (0, (long)sse << 4);
        else ModelParts(bsize, var, sse, !ac && dc, out rate, out dist);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Hadamard(ref Vector128<short> x0, ref Vector128<short> x1, ref Vector128<short> x2, ref Vector128<short> x3, ref Vector128<short> x4, ref Vector128<short> x5, ref Vector128<short> x6,
        ref Vector128<short> x7)
    {
        Vector128<short> b0 = x0 + x1, b1 = x0 - x1, b2 = x2 + x3, b3 = x2 - x3, b4 = x4 + x5, b5 = x4 - x5, b6 = x6 + x7, b7 = x6 - x7;
        Vector128<short> c0 = b0 + b2, c1 = b1 + b3, c2 = b0 - b2, c3 = b1 - b3, c4 = b4 + b6, c5 = b5 + b7, c6 = b4 - b6, c7 = b5 - b7;
        (x0, x7, x3, x4, x2, x6, x1, x5) = (c0 + c4, c1 + c5, c2 + c6, c3 + c7, c0 - c4, c1 - c5, c2 - c6, c3 - c7);
    }

    /// <summary>vpx_hadamard_8x8; the order of the other coefficients does not matter, so the result stays transposed.</summary>
    private static void Hadamard8x8(ReadOnlySpan<short> s, int stride, Span<int> o)
    {
        Vector128<short> a = Vector128.Create(s[..8]), b = Vector128.Create(s.Slice(stride, 8)), c = Vector128.Create(s.Slice(2 * stride, 8)), d = Vector128.Create(s.Slice(3 * stride, 8));
        Vector128<short> e = Vector128.Create(s.Slice(4 * stride, 8)), f = Vector128.Create(s.Slice(5 * stride, 8)), g = Vector128.Create(s.Slice(6 * stride, 8)), h = Vector128.Create(s.Slice(7 * stride, 8));
        Hadamard(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        Simd.Transpose8(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        Hadamard(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        o = o[..64];
        Vector256.WidenLower(a.ToVector256()).CopyTo(o);
        Vector256.WidenLower(b.ToVector256()).CopyTo(o[8..]);
        Vector256.WidenLower(c.ToVector256()).CopyTo(o[16..]);
        Vector256.WidenLower(d.ToVector256()).CopyTo(o[24..]);
        Vector256.WidenLower(e.ToVector256()).CopyTo(o[32..]);
        Vector256.WidenLower(f.ToVector256()).CopyTo(o[40..]);
        Vector256.WidenLower(g.ToVector256()).CopyTo(o[48..]);
        Vector256.WidenLower(h.ToVector256()).CopyTo(o[56..]);
    }

    /// <summary>vpx_hadamard_16x16.</summary>
    internal static void Hadamard16x16(ReadOnlySpan<short> s, int stride, Span<int> o)
    {
        o = o[..256];
        for (int i = 0; i < 4; i++) Hadamard8x8(s[((i >> 1) * 8 * stride + (i & 1) * 8)..], stride, o.Slice(64 * i, 64));
        for (int i = 0; i < 64; i += 8)
        {
            Vector256<int> a0 = Vector256.Create(o.Slice(i, 8)), a1 = Vector256.Create(o.Slice(i + 64, 8)), a2 = Vector256.Create(o.Slice(i + 128, 8)), a3 = Vector256.Create(o.Slice(i + 192, 8));
            // the sums wrap at 16 bits, as in all of C's SIMD versions: that happens with more than 8 bits per sample
            Vector256<int> b0 = (a0 + a1) << 16 >> 17, b1 = (a0 - a1) << 16 >> 17, b2 = (a2 + a3) << 16 >> 17, b3 = (a2 - a3) << 16 >> 17;
            (b0 + b2).CopyTo(o.Slice(i, 8));
            (b1 + b3).CopyTo(o.Slice(i + 64, 8));
            (b0 - b2).CopyTo(o.Slice(i + 128, 8));
            (b1 - b3).CopyTo(o.Slice(i + 192, 8));
        }
    }

    /// <summary>vpx_satd and vp9_block_error_fp.</summary>
    private static void SumLevels(ReadOnlySpan<int> coeff, ReadOnlySpan<int> q, ReadOnlySpan<int> dq, out int satd, out long error)
    {
        q = q[..coeff.Length];
        dq = dq[..coeff.Length];
        var s = Vector256<int>.Zero;
        var e = Vector256<long>.Zero;
        for (int i = 0; i < coeff.Length; i += 8)
        {
            s += Vector256.Abs(Vector256.Create(q.Slice(i, 8)));
            // 16 bits, as in C's SIMD versions
            var d = (Vector256.Create(coeff.Slice(i, 8)) - Vector256.Create(dq.Slice(i, 8))) << 16 >> 16;
            var (l, h) = Vector256.Widen(d);
            e += l * l + h * h;
        }
        satd = Vector256.Sum(s);
        error = Vector256.Sum(e);
    }

    /// <summary>block_yrd: rate and distortion of the luma from a Hadamard transform of the residual.</summary>
    private void BlockYrd(ref int rate, ref long dist, ref bool skippable, ref long sse, int bsize, int tx, bool computed, bool intra)
    {
        if (Sf.UseSimpleBlockYrd && Cm.FrameType != KeyFrame && (bsize < Block32x32 || (Cpi.UseSvc && Cpi.Svc.TemporalLayerId > 0)))
        {
            if (!computed) ModelLuma(bsize, out rate, out dist, out _, out _, intra);
            sse = int.MaxValue;
            skippable = false;
            return;
        }
        var p = Planes[0];
        int w = Num4x4BlocksWideLookup[bsize], h = Num4x4BlocksHighLookup[bsize], n = 1 << tx, size = 16 << (2 * tx), bw = 4 * w, coded = 0;
        int wide = w + (MbToRightEdge >= 0 ? 0 : MbToRightEdge >> 5), high = h + (MbToBottomEdge >= 0 ? 0 : MbToBottomEdge >> 5);
        if (tx != Tx4x4 && !Dsp.High)
        {
            // Nothing reads the levels, so they are not stored.
            ReadOnlySpan<byte> src = p.Src.Buf, dst = p.Dst.Buf;
            int levels = 0;
            long error = 0;
            for (int r = 0; r < high; r += n)
                for (int c = 0; c < Math.Min(w, wide); c += n)
                {
                    int i = p.Src.Off + 4 * (r * p.Src.Stride + c), j = p.Dst.Off + 4 * (r * p.Dst.Stride + c);
                    coded++;
                    if (tx == Tx16x16)
                    {
                        p.Q.Residual16x16(src, i, p.Src.Stride, dst, j, p.Dst.Stride, ref levels, ref error);
                        continue;
                    }
                    bool two = c + 2 < Math.Min(w, wide);
                    p.Q.Residual8x8(two, src, i, p.Src.Stride, dst, j, p.Dst.Stride, ref levels, ref error);
                    if (!two) continue;
                    c += n;
                    coded++;
                }
            rate = 0;
            skippable = levels == 0;
            if (sse < long.MaxValue)
            {
                sse = sse << 6 >> 2;
                if (skippable)
                {
                    dist = sse;
                    return;
                }
            }
            dist = error;
            rate = (levels << 2 + Vp9Cost.Shift) + (coded << Vp9Cost.Shift);
            return;
        }
        Dsp.Subtract(4 * h, bw, p.SrcDiff, bw, p.Src.Buf, p.Src.Off, p.Src.Stride, p.Dst.Buf, p.Dst.Off, p.Dst.Stride);
        skippable = true;
        var scan = Vp9Scan.Get(tx, DctDct);
        for (int r = 0, block = 0; r < high; r += n)
            for (int c = 0; c < w; c += n, block += n * n)
            {
                if (c >= wide) continue;
                Span<int> coeff = p.Coeff(16 * block, size), q = p.QCoeff(16 * block, size), dq = p.DQCoeff(16 * block, size);
                ReadOnlySpan<short> diff = p.SrcDiff.AsSpan(4 * (r * bw + c));
                if (tx == Tx16x16) Hadamard16x16(diff, bw, coeff);
                else if (tx == Tx8x8) Hadamard8x8(diff, bw, coeff);
                else Forward(Tx4x4, DctDct, diff, bw, coeff);
                int eob = p.Q.QuantizeFp(coeff, q, dq, scan, false, false);
                p.Eob(block) = (ushort)eob;
                skippable &= eob == 0;
                coded++;
            }
        rate = 0;
        if (sse < long.MaxValue)
        {
            sse = sse << 6 >> 2;
            if (skippable)
            {
                dist = sse;
                return;
            }
        }
        dist = 0;
        for (int r = 0, block = 0; r < high; r += n)
            for (int c = 0; c < w; c += n, block += n * n)
            {
                if (c >= wide) continue;
                int eob = p.Eob(block);
                SumLevels(p.Coeff(16 * block, size), p.QCoeff(16 * block, size), p.DQCoeff(16 * block, size), out int satd, out long error);
                if (eob == 1) rate += Math.Abs(p.Store[p.QCoeffAt + 16 * block]);
                else if (eob > 1) rate += satd;
                dist += error >> 2;
            }
        rate <<= 2 + Vp9Cost.Shift;
        rate += coded << Vp9Cost.Shift;
    }

    private bool ColorSensitive(int plane) => plane == 1 ? ColorSensitivity0 : ColorSensitivity1;

    /// <summary>model_rd_for_sb_uv.</summary>
    private void ModelChroma(int bs, out int rate, out long dist, ref uint varY, ref uint sseY, int first, int last)
    {
        ulong totalVar = varY, totalSse = sseY;
        int log2 = NumPelsLog2Lookup[bs], shift = Cm.BitDepth - 5;
        rate = 0;
        dist = 0;
        for (int i = first; i <= last; i++)
        {
            if (!ColorSensitive(i)) continue;
            var p = Planes[i];
            uint var = PlaneVariance(p, bs, out uint sse);
            totalVar += var;
            totalSse += sse;
            ModelRdFromVar(sse - var, log2, (uint)p.Q.Dequant[0] >> shift, out int r, out long d);
            rate += r >> 1;
            dist += d << 3;
            ModelRdFromVar(var, log2, (uint)p.Q.Dequant[1] >> shift, out r, out d);
            rate += r;
            dist += d << 4;
        }
        varY = (uint)Math.Min(totalVar, uint.MaxValue);
        sseY = (uint)Math.Min(totalSse, uint.MaxValue);
    }

    private int GetPredBuffer()
    {
        for (int i = 0; i < 3; i++)
            if (!_preds[i].InUse)
            {
                _preds[i].InUse = true;
                return i;
            }
        return -1;
    }

    private void FreePredBuffer(int i)
    {
        if (i >= 0) _preds[i].InUse = false;
    }

    private void UsePredBuffer(int i) => Planes[0].Dst.Set(new Buf2D(_preds[i].Data, _preds[i].Off, _preds[i].Stride));

    /// <summary>encode_breakout_test.</summary>
    private void EncodeBreakoutTest(int bsize, int refFrame, int mode, uint var, uint sse, ref int rate, ref long dist, bool uvDone)
    {
        if (Cpi.UseSvc && refFrame == GoldenFrame) return;
        var mv = Mi.Mv[0];
        uint ac = 0, dc = 0;
        var q = Planes[0].Q;
        if (EncodeBreakout > 0 && Math.Abs((int)mv.Row) <= 64 && Math.Abs((int)mv.Col) <= 64)
        {
            const uint Max = 36000;
            int shift = Dsp.High ? 2 * Cm.BitDepth - 16 : 0;
            ac = (uint)(q.Dequant[1] * q.Dequant[1] >> 3);
            dc = (uint)(q.Dequant[0] * q.Dequant[0] >> 6);
            if (shift > 0) (ac, dc) = (ac + (1u << (shift - 1)) >> shift, dc + (1u << (shift - 1)) >> shift);
            ac = Math.Clamp(ac, Math.Min((uint)EncodeBreakout << 4, Max), Max) >> (8 - (BWidthLog2Lookup[bsize] + BHeightLog2Lookup[bsize]));
        }
        if (var > ac || sse - var > dc) return;
        if (SbIsSkin) ac = dc = 0;
        if (!uvDone)
        {
            Planes[1].Pre[0].Set(_refs[refFrame * 3 + 1]);
            Planes[2].Pre[0].Set(_refs[refFrame * 3 + 2]);
            BuildInterPredictors(bsize, 1, 2);
        }
        for (int i = 1; i <= 2; i++)
        {
            uint v = PlaneVariance(Planes[i], Planes[i].BlockSize(bsize), out uint s);
            if (v << 2 > ac || s - v > dc) return;
        }
        Skip = true;
        rate = InterModeCost(mode, MiExt.ModeContext[refFrame]);
        dist = (long)sse << 4;
    }

    /// <summary>compute_intra_yprediction and the prediction of estimate_block_intra for all blocks of a plane, one after the other.</summary>
    private void PredictIntraLuma(int mode, int bsize)
    {
        var p = Planes[0];
        int tx = MaxTxsizeLookup[bsize], n = 1 << tx;
        var b = VisibleBlocks(p, bsize);
        for (int row = 0; row < b.High; row += n)
            for (int col = 0; col < b.Wide; col += n) PredictIntra(0, bsize, tx, mode, SkipEncode ? p.Src : p.Dst, row, col);
    }

    /// <summary>estimate_block_intra for the blocks of a plane.</summary>
    private void EstimateIntra(int plane, int bsize, int mode, ref int rate, ref long dist, ref bool skippable)
    {
        var p = Planes[plane];
        int pb = p.BlockSize(bsize), tx = plane > 0 ? p.UvTxSize(Mi) : Mi.TxSize, n = 1 << tx, unit = TxsizeToBsize[tx];
        var b = VisibleBlocks(p, pb);
        Buf2D src = p.Src, dst = p.Dst;
        for (int row = 0; row < b.High; row += n)
            for (int col = 0; col < b.Wide; col += n)
            {
                PredictIntra(plane, pb, tx, mode, SkipEncode ? src : dst, row, col);
                p.Src.Off = src.Off + 4 * (row * src.Stride + col);
                p.Dst.Off = dst.Off + 4 * (row * dst.Stride + col);
                int r = 0;
                long d = 0;
                if (plane == 0)
                {
                    long sse = long.MaxValue;
                    BlockYrd(ref r, ref d, ref skippable, ref sse, unit, Math.Min(tx, Tx16x16), false, true);
                }
                else
                {
                    uint var = 0, sse = 0;
                    ModelChroma(unit, out r, out d, ref var, ref sse, plane, plane);
                }
                (p.Src, p.Dst) = (src, dst);
                rate += r;
                dist += d;
            }
    }

    /// <summary>mode_idx: the thresholds of the four modes of a reference.</summary>
    private static ReadOnlySpan<byte> ModeIndexOf =>
    [
        RdOptions.Dc, RdOptions.V, RdOptions.H, RdOptions.Tm, RdOptions.NearestLast, RdOptions.NearLast, RdOptions.ZeroLast, RdOptions.NewLast,
        RdOptions.NearestGold, RdOptions.NearGold, RdOptions.ZeroGold, RdOptions.NewGold, RdOptions.NearestAlt, RdOptions.NearAlt, RdOptions.ZeroAlt, RdOptions.NewAlt,
    ];
    private static ReadOnlySpan<byte> FastIntraModes => [DcPred, VPred, HPred, TmPred];
    private static int ModeOffset(int mode) => mode >= NearestMv ? mode - NearestMv : mode == TmPred ? 3 : mode;

    /// <summary>update_thresh_freq_fact.</summary>
    private void UpdateThreshFact(Span<int> facts, int refFrame, int best, int mode)
    {
        int index = ModeIndexOf[refFrame * 4 + ModeOffset(mode)];
        ref int f = ref facts[index];
        if (index == best) f -= f >> 4;
        else f = Math.Min(f + 1, Sf.LimitNewmvEarlyExit && mode == NewMv && refFrame == LastFrame && SourceVariance < 5 ? 32 : Sf.AdaptiveRdThresh * 64);
    }

    /// <summary>vp9_pick_intra_mode: the mode of a block of a key frame.</summary>
    public void PickIntraMode(ref RdCost result, int bsize)
    {
        var best = RdCost.Invalid;
        int tx = Math.Min((int)MaxTxsizeLookup[bsize], TxModeToBiggestTxSize[Cm.TxMode]), skipProb = Cm.Fc.Skip[SkipContext];
        var costs = _yModeCosts.AsSpan((AboveBlockMode(Mi, 0) * 10 + LeftBlockMode(Mi, 0)) * 10, 10);
        (Mi.RefFrame[0], Mi.InterpFilter, Mi.UvMode) = (IntraFrame, SwitchableFilters, DcPred);
        Mi.Mv[0] = Mv.Invalid;
        SkipTxfm = default;
        // C lets the context of the modes see the choice made so far, which the costs above do not
        for (int mode = DcPred; mode <= HPred; mode++)
        {
            var c = default(RdCost);
            bool skippable = true;
            Mi.TxSize = tx;
            EstimateIntra(0, bsize, mode, ref c.Rate, ref c.Dist, ref skippable);
            SkipTxfm[0] = skippable ? (byte)SkipTxfmAcDc : (byte)SkipTxfmNone;
            c.Rate = (skippable ? Vp9Cost.One(skipProb) : c.Rate + Vp9Cost.Zero(skipProb)) + costs[mode];
            c.Cost = RdCostOf(c.Rate, c.Dist);
            if (c.Cost >= best.Cost) continue;
            best = c;
            Mi.Mode = mode;
        }
        result = best;
    }

    /// <summary>find_predictors.</summary>
    private void FindPredictors(int r, Span<Mv> f, Span<bool> constMotion, ref int skipMask, int miRow, int miCol, int bsize, bool lowTempVar, bool compound)
    {
        PredMvSad[r] = int.MaxValue;
        f[NewMv * 4 + r] = Mv.Invalid;
        f[ZeroMv * 4 + r] = default;
        if ((Cpi.RefFrameFlags & 1 << (r - 1)) == 0)
        {
            skipMask |= 1 << r;
            return;
        }
        var picture = RefPicture(r);
        for (int i = 0; i < 3; i++) _refs[r * 3 + i].Set(At(picture, i, miRow, miCol));
        ref var candidates = ref MiExt.RefMvs[r];
        if (Cm.UsePrevFrameMvs || compound) FindMvRefs(Mi, r, out candidates, -1, miRow, miCol, ref MiExt.ModeContext);
        else constMotion[r] = FindMvRefsFast(r, ref candidates, miRow, miCol);
        FindBestRefMvs(Cm.AllowHighPrecisionMv, ref candidates, out f[NearestMv * 4 + r], out f[NearMv * 4 + r]);
        if (bsize >= Block8x8 && !(lowTempVar && r == GoldenFrame)) PredictMv(_refs[r * 3], r, bsize);
    }

    /// <summary>vp9_NEWMV_diff_bias: vectors far from those of the neighbours cost more, still blocks of noise less.</summary>
    private void BiasNewMv(int mode, ref long cost, int bsize, Mv mv, bool last)
    {
        if (mode == NewMv)
        {
            Mv a = AboveMi?.Mv[0] ?? Mv.Invalid, l = LeftMi?.Mv[0] ?? Mv.Invalid;
            int row = 0, col = 0;
            if (a != Mv.Invalid && l != Mv.Invalid) (row, col) = (a.Row + l.Row + 1 >> 1, a.Col + l.Col + 1 >> 1);
            else if (a != Mv.Invalid) (row, col) = (a.Row, a.Col);
            else if (l != Mv.Invalid) (row, col) = (l.Row, l.Col);
            if (Math.Abs(row - mv.Row) > 48 || Math.Abs(col - mv.Col) > 48) cost = bsize > Block32x32 ? cost << 1 : 3 * cost >> 1;
        }
        var ne = Cpi.NoiseEstimate;
        int max = Math.Max(Math.Abs((int)mv.Row), Math.Abs((int)mv.Col));
        if ((ne.Enabled && ne.Level >= NoiseLevel.Medium && bsize >= Block32x32 && last && max < 8) || (LowvarHighSumdiff && !SbIsSkin && bsize >= Block16x16 && last && max < 16)) cost = 7 * (cost >> 3);
    }

    /// <summary>get_force_skip_low_temp_var.</summary>
    private bool LowTemporalVariance(int miRow, int miCol, int bsize)
    {
        var low = VarianceLow;
        int row = miRow & 7, col = miCol & 7, i = (row >> 1) * 4, j = col >> 1;
        return bsize switch
        {
            Block64x64 => low[0] != 0,
            Block64x32 => col == 0 && low[row == 0 ? 1 : 2] != 0,
            Block32x64 => row == 0 && low[col == 0 ? 3 : 4] != 0,
            Block32x32 => low[5 + (col != 0 ? 1 : 0) + (row != 0 ? 2 : 0)] != 0,
            Block16x16 => low[Position16x16[i + j]] != 0,
            Block32x16 => low[Position16x16[i + j]] != 0 && low[Position16x16[i + ((miCol + 2 & 7) >> 1)]] != 0,
            Block16x32 => low[Position16x16[i + j]] != 0 && low[Position16x16[((miRow + 2 & 7) >> 1) * 4 + j]] != 0,
            _ => false,
        };
    }

    /// <summary>What one mode of the fast search costs.</summary>
    private struct FastCost
    {
        public int Rate;
        public long Dist;
        public uint Var, Sse;
        public bool Early, UvDone0, UvDone1;
    }

    private void ModelFast(int bsize, ref FastCost c, bool large)
    {
        if (large) ModelLumaLarge(bsize, out c.Rate, out c.Dist, out c.Var, out c.Sse, ref c.Early, ref c.UvDone0, ref c.UvDone1);
        else ModelLuma(bsize, out c.Rate, out c.Dist, out c.Var, out c.Sse, false);
    }

    /// <summary>search_filter_ref: compares the regular and the smooth filter.</summary>
    private void SearchFilter(int bsize, bool reuse, ref int predIndex, ref FastCost cost, bool forceSmooth, bool large)
    {
        int bestFilter = Switchable, bestTx = 0, current = predIndex;
        long best = long.MaxValue;
        FastCost bestCost = default, c = cost;
        byte skip = SkipTxfmNone;
        for (int filter = forceSmooth ? EightTapSmooth : EightTap; filter <= EightTapSmooth; filter++)
        {
            Mi.InterpFilter = filter;
            BuildInterPredictors(bsize, 0, 0);
            ModelFast(bsize, ref c, large);
            long rd = RdCostOf(c.Rate + SwitchableRate(), c.Dist);
            if (rd >= best) continue;
            (bestFilter, best, bestCost, bestTx, skip) = (filter, rd, c, Mi.TxSize, SkipTxfm[0]);
            if (!reuse) continue;
            if (predIndex != current)
            {
                FreePredBuffer(predIndex);
                predIndex = current;
            }
            if (filter == EightTapSmooth) continue;
            current = GetPredBuffer();
            UsePredBuffer(current);
        }
        if (reuse && predIndex != current) FreePredBuffer(current);
        Mi.InterpFilter = bestFilter;
        Mi.TxSize = bestTx;
        cost = bestCost;
        SkipTxfm[0] = skip;
        if (reuse) UsePredBuffer(predIndex);
        else if (bestFilter < EightTapSmooth) BuildInterPredictors(bsize, 0, 0);
    }

    /// <summary>search_new_mv; false when the mode is not worth it.</summary>
    private bool SearchNewMv(Span<Mv> f, int r, bool goldenIsTemporal, int bsize, int bestPredSad, out int rateMv, long bestRd)
    {
        ref var mv = ref f[NewMv * 4 + r];
        rateMv = 0;
        if (r <= LastFrame || !goldenIsTemporal || Cpi.Oxcf.RcMode != RateControlMode.Cbr) return CombinedMotionSearch(bsize, ref mv, out rateMv, bestRd);
        if (bsize < Block16x16) return false;
        var refMv = MiExt.RefMvs[r][0];
        int sad = IntProMotionEstimation(bsize, refMv);
        if (sad > PredMvSad[LastFrame] || sad + (NumPelsLog2Lookup[bsize] << 4) > bestPredSad) return false;
        mv = Mi.Mv[0];
        rateMv = MvBitCost(mv, refMv, 108);
        mv = new Mv(mv.Row >> 3, mv.Col >> 3);
        Span<int> costs = [int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue];
        FindSubpel(SubpelMethod, ref mv, refMv, Cm.AllowHighPrecisionMv, ErrorPerBit, 4 * Num4x4BlocksWideLookup[bsize], 4 * Num4x4BlocksHighLookup[bsize], Sf.Mv.SubpelForceStop, Sf.Mv.SubpelSearchLevel,
            CondCosts(costs), true, out _, out uint sse, null, Sf.UseAccurateSubpelSearch);
        PredSse[r] = sse;
        return true;
    }

    /// <summary>ref_mode_set and ref_mode_set_svc: reference and mode in the order of the search.</summary>
    private static ReadOnlySpan<byte> FastModes => [1, ZeroMv, 1, NearestMv, 2, ZeroMv, 1, NearMv, 1, NewMv, 2, NearestMv, 2, NearMv, 2, NewMv, 3, ZeroMv, 3, NearestMv, 3, NearMv, 3, NewMv];
    private static ReadOnlySpan<byte> FastModesSvc => [1, ZeroMv, 1, NearestMv, 1, NearMv, 2, ZeroMv, 2, NearestMv, 2, NearMv, 1, NewMv, 2, NewMv];

    /// <summary>vp9_pick_inter_mode. The conditions for spatial layers are left out.</summary>
    public void PickInterMode(int miRow, int miCol, ref RdCost result, int bsize, ModeContext ctx)
    {
        var (rc, oxcf, svc, seg, p) = (Cpi.Rc, Cpi.Oxcf, Cpi.Svc, Cm.Seg, Planes[0]);
        bool useSvc = Cpi.UseSvc, cbr = oxcf.RcMode == RateControlMode.Cbr, laggedVbr = oxcf.LagInFrames > 0 && oxcf.RcMode == RateControlMode.Vbr, screen = oxcf.Content == TuneContent.Screen;
        int refFlags = Cpi.RefFrameFlags, log2 = BWidthLog2Lookup[bsize] + BHeightLog2Lookup[bsize], bw = 4 * Num4x4BlocksWideLookup[bsize], bh = 4 * Num4x4BlocksHighLookup[bsize], pixels = bw * bh;
        int bestMode = ZeroMv, bestRef = LastFrame, bestSecond = NoRefFrame, bestTx = TxSizes, bestIntraTx = TxSizes, bestFilter = EightTap, bestPred = -1;
        byte bestSkipTxfm = SkipTxfmNone;
        Span<Mv> f = Zeroed(_pickF);
        Span<bool> isChecked = Zeroed(_pickIsChecked), constMotion = Zeroed(_pickConstMotion), skipRef = Zeroed(_pickSkipRef);
        Span<int> refCosts = Zeroed(_pickRefCosts);
        f.Fill(Mv.Invalid);
        isChecked.Clear();
        constMotion.Clear();
        skipRef.Clear();
        int intraPenalty = IntraCostPenalty(bsize, Cm.BaseQIndex, Cm.YDcDeltaQ);
        long interThresh = RdCostOf(intraPenalty, 0);
        var threshes = Cpi.Rd.Threshes.AsSpan((Mi.SegmentId * BlockSizes + bsize) * RdOptions.MaxModes, RdOptions.MaxModes);
        var facts = Sf.AdaptiveRdThreshRowMt ? TileData.RowThreshFreqFact.AsSpan(((miRow >> 3) * BlockSizes + bsize) * RdOptions.MaxModes, RdOptions.MaxModes)
            : TileData.ThreshFreqFact.AsSpan(bsize * RdOptions.MaxModes, RdOptions.MaxModes);
        var origDst = p.Dst;
        bool reuse = Sf.ReuseInterPredSby && ctx.PredPixelReady != 0, filterSearch = Cm.InterpFilter == Switchable, bestEarly = false, goldenNonZero, lowVar = false;
        bool sceneChange = rc.HighSourceSad || (useSvc && svc.HighSourceSadSuperframe), goldenIsTemporal = !useSvc || (svc.UseGfTemporalRefCurrentLayer && !svc.LayerIsKeyFrame);
        int skipMask = 0, bestPredSad = int.MaxValue, usable, compModes = 0, pred = -1;
        uint zeroSse = uint.MaxValue, bestSse = uint.MaxValue, skipGolden = useSvc && goldenIsTemporal && rc.AvgFrameLowMotion <= 70 ? 0u : 500u;
        EncodeBreakout = seg.Enabled ? Cpi.SegmentEncodeBreakout[Mi.SegmentId] : Cpi.EncodeBreakout;
        SourceVariance = uint.MaxValue;
        if (Sf.DefaultInterpFilter == Bilinear) bestFilter = Bilinear;
        InitRefFrameCosts(refCosts);
        if (reuse)
        {
            for (int i = 0; i < 3; i++) _preds[i] = new PredBuffer { Data = _predData, Off = pixels * i, Stride = bw };
            _preds[3] = new PredBuffer { Data = origDst.Buf, Off = origDst.Off, Stride = origDst.Stride };
        }
        SkipEncode = Sf.SkipEncodeFrame && QIndex < IndexSkipThresh;
        Skip = false;
        if (Sf.CbPredFilterSearch != 0) filterSearch &= ChessBoard(bsize, miRow, miCol) != 0;
        int filterRef = Cm.InterpFilter;
        if (Sf.DefaultInterpFilter != Bilinear)
        {
            if (AboveMi is { IsInter: true }) filterRef = AboveMi.InterpFilter;
            else if (LeftMi is { IsInter: true }) filterRef = LeftMi.InterpFilter;
        }
        var best = RdCost.Invalid;
        (Mi.SbType, Mi.RefFrame[0], Mi.RefFrame[1]) = (bsize, NoRefFrame, NoRefFrame);
        int largestTx = Mi.TxSize = Math.Min((int)MaxTxsizeLookup[bsize], TxModeToBiggestTxSize[Cm.TxMode]);
        if (Sf.ShortCircuitFlatBlocks || Sf.LimitNewmvEarlyExit)
        {
            SourceVariance = PerPixelVariance(p.Src, bsize);
            if (screen && oxcf.AqMode == AqMode.CyclicRefresh && Mi.SegmentId > 0 && ZeroTempSadSource && SourceVariance == 0)
            {
                Mi.SegmentId = 0;
                InitPlaneQuantizers();
            }
        }
        usable = rc.FramesSinceGolden == 0 && goldenIsTemporal && !rc.AltRefGfGroup && !rc.LastFrameIsSrcAltref ? LastFrame : GoldenFrame;
        if (laggedVbr)
        {
            if (rc.AltRefGfGroup || rc.IsSrcFrameAltRef) usable = AltrefFrame;
            if (!Cm.ShowFrame && rc.FramesSinceKey == 1) usable = LastFrame;
        }
        if (Sf.ShortCircuitLowTempVar != 0)
        {
            lowVar = LowTemporalVariance(miRow, miCol, bsize);
            if (Sf.ShortCircuitLowTempVar is 1 or 3 && lowVar) usable = LastFrame;
        }
        if (Sf.DisableGoldenRef && (ContentStateSb != VeryHighSad || rc.AvgFrameLowMotion < 60)) usable = LastFrame;
        goldenNonZero = (refFlags & GoldFlag) != 0 && !lowVar;
        if (oxcf.Speed >= 8 && !useSvc && (rc.FramesSinceGolden + 1 < LastSbHighContent || LastSbHighContent > 40 || rc.FramesSinceGolden > 120)) usable = LastFrame;
        if (Cm.ReferenceMode == ReferenceModeSelect && Sf.UseCompoundNonrdPickmode && usable == AltrefFrame) compModes = 2;
        bool segRef = seg.Active(Mi.SegmentId, SegRefFrame);
        int segRefFrame = segRef ? seg.Get(Mi.SegmentId, SegRefFrame) : -1;
        if (segRefFrame == GoldenFrame)
        {
            usable = GoldenFrame;
            skipGolden = useSvc ? 0 : skipGolden;
        }
        for (int r = LastFrame; r <= usable; r++)
        {
            skipRef[r] = (refFlags & 1 << (r - 1)) == 0;
            if (!skipRef[r]) FindPredictors(r, f, constMotion, ref skipMask, miRow, miCol, bsize, lowVar, compModes > 0);
        }
        if (useSvc || oxcf.Speed <= 7 || bsize < Block32x32) SbUseMvPart = false;
        bool large = cbr && !Boosted(Mi.SegmentId) && Cm.BaseQIndex != 0
            && (ContentStateSb == VeryHighSad || (SbIsSkin && rc.AvgFrameLowMotion > 70) || oxcf.Speed < 7 ? bsize > Block32x32 : bsize >= Block32x32);
        int interModes = useSvc ? 8 : 12, skipProb = Cm.Fc.Skip[SkipContext], skip0 = Vp9Cost.Zero(skipProb), skip1 = Vp9Cost.One(skipProb);
        FastCost c = new() { Var = uint.MaxValue, Sse = uint.MaxValue };
        for (int index = 0; index < interModes + compModes; index++)
        {
            int rateMv = 0, mode = ZeroMv, r = index == interModes + compModes - 1 ? GoldenFrame : LastFrame, second = NoRefFrame;
            bool compound = index >= interModes, computed;
            if (!compound)
            {
                var set = useSvc ? FastModesSvc : FastModes;
                (r, mode) = (set[2 * index], set[2 * index + 1]);
            }
            else second = AltrefFrame;
            ref var mv = ref f[mode * 4 + r];
            if (r > usable || skipRef[r]) continue;
            if (svc.PreviousFrameIsIntraOnly && (r != LastFrame || !mv.IsZero)) continue;
            if (segRef && segRefFrame != r) continue;
            if (compound && (!Cpi.AllowCompInterInter || (refFlags & 1 << (second - 1)) == 0 || segRef)) continue;
            if (r == GoldenFrame && cbr && zeroSse < skipGolden) continue;
            if (screen)
            {
                if (Cpi.ComputeSourceSadOnepass && Sf.UseSourceSad)
                {
                    if (mv.IsZero ? SourceVariance == 0 && r == LastFrame && !ZeroTempSadSource : ZeroTempSadSource) continue;
                }
                else if (!mv.IsZero && SourceVariance == 0) continue;
            }
            if ((Sf.InterModeMask[bsize] & 1 << mode) == 0) continue;
            if (laggedVbr)
            {
                if (rc.IsSrcFrameAltRef && (r != AltrefFrame || !mv.IsZero)) continue;
                if (!Cm.ShowFrame && r == AltrefFrame && !mv.IsZero) continue;
                if (rc.AltRefGfGroup && Cm.ShowFrame && !mv.IsZero)
                {
                    int half = rc.BaselineGfInterval >> 1;
                    if (rc.FramesSinceGolden > half && r == GoldenFrame) continue;
                    if (rc.FramesSinceGolden > 0 && rc.FramesSinceGolden < half && r == AltrefFrame) continue;
                }
            }
            if (constMotion[r] && mode == NearMv) continue;
            if (lowVar && r == GoldenFrame && !mv.IsZero) continue;
            if (ContentStateSb != VeryHighSad && (Sf.ShortCircuitLowTempVar >= 2 || (Sf.ShortCircuitLowTempVar == 1 && bsize == Block64x64)) && lowVar && r == LastFrame && mode == NewMv) continue;
            if (!segRef)
            {
                if (Sf.ReferenceMasking && !(mv.IsZero && r == LastFrame))
                {
                    if (usable < AltrefFrame)
                    {
                        int i = r == LastFrame ? GoldenFrame : LastFrame;
                        if (!lowVar && usable > LastFrame && (refFlags & 1 << (i - 1)) != 0 && PredMvSad[r] > PredMvSad[i] << 1) skipMask |= 1 << r;
                    }
                    else if (!rc.IsSrcFrameAltRef && !(mv.IsZero && r == AltrefFrame))
                    {
                        int r1 = r == GoldenFrame ? LastFrame : GoldenFrame, r2 = r == AltrefFrame ? LastFrame : AltrefFrame;
                        if (((refFlags & 1 << (r1 - 1)) != 0 && PredMvSad[r] > PredMvSad[r1] << 1) || ((refFlags & 1 << (r2 - 1)) != 0 && PredMvSad[r] > PredMvSad[r2] << 1)) skipMask |= 1 << r;
                    }
                }
                if ((skipMask & 1 << r) != 0) continue;
            }
            UseReferences(r, second);
            (Mi.RefFrame[0], Mi.RefFrame[1]) = (r, second);
            int modeIndex = ModeIndexOf[r * 4 + mode - NearestMv], thresh = bestSkipTxfm != 0 ? threshes[modeIndex] << 1 : threshes[modeIndex];
            if (Sf.BiasGolden && r == GoldenFrame && rc.FramesSinceGolden > 4) thresh <<= 3;
            if (LessThanThresh(best.Cost, thresh, facts[modeIndex]) && !mv.IsZero) continue;
            if (mode == NewMv && !SearchNewMv(f, r, goldenIsTemporal, bsize, bestPredSad, out rateMv, best.Cost)) continue;
            bool again = false;
            for (int m = NearestMv; m <= NewMv; m++) again |= m != mode && !compound && isChecked[m * 4 + r] && mv.IsZero && f[m * 4 + r].IsZero;
            if (again) continue;
            if (goldenNonZero && mode == NewMv && r == LastFrame && mv != Mv.Invalid)
            {
                ref var pre = ref p.Pre[0];
                PredMvSad[LastFrame] = bestPredSad = Dsp.Sad(p.Src.Buf, p.Src.Off, p.Src.Stride, pre.Buf, pre.Off + (mv.Row >> 3) * pre.Stride + (mv.Col >> 3), pre.Stride, bw, bh);
            }
            if (mode != NearestMv && !compound && mv == f[NearestMv * 4 + r]) continue;
            Mi.Mode = mode;
            Mi.Mv[0] = mv;
            Mi.Mv[1] = default;
            if (reuse)
            {
                if (pred < 0) pred = 3;
                else
                {
                    pred = GetPredBuffer();
                    UsePredBuffer(pred);
                }
            }
            c.Early = c.UvDone0 = c.UvDone1 = false;
            bool subpel = ((mv.Row | mv.Col) & 7) != 0;
            if ((mode == NewMv || filterRef == Switchable) && filterSearch && (r == LastFrame || (r == GoldenFrame && (useSvc || oxcf.RcMode == RateControlMode.Vbr))) && subpel)
                SearchFilter(bsize, reuse, ref pred, ref c, Sf.ForceSmoothInterpol, large);
            else
            {
                Mi.InterpFilter = filterRef == Switchable ? EightTap : filterRef;
                BuildInterPredictors(bsize, 0, 0);
                ModelFast(bsize, ref c, large);
                if (r == LastFrame && mv.IsZero) zeroSse = c.Sse >> log2;
                bestSse = Math.Min(bestSse, c.Sse);
            }
            computed = true;
            if (!c.Early)
            {
                long sse = c.Sse;
                bool skippable = false;
                BlockYrd(ref c.Rate, ref c.Dist, ref skippable, ref sse, bsize, Math.Min(Mi.TxSize, Tx16x16), computed, false);
                SkipTxfm[0] = skippable ? (byte)1 : (byte)0;
                if (skippable) c.Rate = skip1;
                else if (RdCostOf(c.Rate, c.Dist) < RdCostOf(0, sse)) c.Rate += skip0;
                else
                {
                    (c.Rate, c.Dist) = (skip1, sse);
                    SkipTxfm[0] = SkipTxfmAcDc;
                }
            }
            else c.Rate += skip1;
            if (Cm.InterpFilter == Switchable && subpel) c.Rate += SwitchableRate();
            if (!c.Early && (ColorSensitivity0 || ColorSensitivity1))
            {
                if (ColorSensitivity0 && !c.UvDone0) BuildInterPredictors(bsize, 1, 1);
                if (ColorSensitivity1 && !c.UvDone1) BuildInterPredictors(bsize, 2, 2);
                c.UvDone0 |= ColorSensitivity0;
                c.UvDone1 |= ColorSensitivity1;
                ModelChroma(Planes[1].BlockSize(bsize), out int uvRate, out long uvDist, ref c.Var, ref c.Sse, 1, 2);
                c.Rate += uvRate;
                c.Dist += uvDist;
            }
            c.Rate += rateMv + InterModeCost(mode, MiExt.ModeContext[r]) + refCosts[r];
            long rd = RdCostOf(c.Rate, c.Dist);
            if (cbr && oxcf.Speed >= 5 && !screen) BiasNewMv(mode, ref rd, bsize, mv, r == LastFrame);
            if (Cpi.AllowEncodeBreakout && !Lossless && !sceneChange && !svc.HighNumBlocksWithMotion)
            {
                EncodeBreakoutTest(bsize, r, mode, c.Var, c.Sse, ref c.Rate, ref c.Dist, c.UvDone0 && c.UvDone1);
                if (Skip)
                {
                    c.Rate += rateMv;
                    rd = RdCostOf(c.Rate, c.Dist);
                }
            }
            if (screen && (sceneChange || svc.HighNumBlocksWithMotion) && r == LastFrame && mv.IsZero && SourceVariance == 0 && c.Sse > 0) rd <<= 2;
            isChecked[mode * 4 + r] = true;
            if (rd < best.Cost || Skip)
            {
                best = new RdCost { Rate = c.Rate, Dist = c.Dist, Cost = rd };
                (bestEarly, bestMode, bestFilter, bestTx, bestRef, bestSkipTxfm, bestSecond) = (c.Early, mode, Mi.InterpFilter, Mi.TxSize, r, SkipTxfm[0], second);
                if (reuse)
                {
                    FreePredBuffer(bestPred);
                    bestPred = pred;
                }
            }
            else if (reuse) FreePredBuffer(pred);
            if (Skip) break;
            if (bestEarly && index > 0 && !sceneChange)
            {
                Skip = true;
                break;
            }
        }
        (Mi.Mode, Mi.InterpFilter, Mi.TxSize, Mi.RefFrame[0], Mi.RefFrame[1]) = (bestMode, bestFilter, bestTx, bestRef, bestSecond);
        Mi.Mv[0] = Mi.Bmi[0].Mv[0] = f[bestMode * 4 + bestRef];
        SkipTxfm[0] = bestSkipTxfm;

        bool intra = !((laggedVbr && rc.IsSrcFrameAltRef) || svc.PreviousFrameIsIntraOnly) && segRefFrame <= 0;
        if (best.Cost == long.MaxValue || (screen && SourceVariance == 0) || (sceneChange && intra)
            || ((!lowVar || bsize < Block32x32 || ContentStateSb == VeryHighSad) && intra && !Skip && best.Cost > interThresh && bsize <= Sf.MaxIntraBsize && !SkipLowSourceSad && !LowvarHighSumdiff))
        {
            long sse = long.MaxValue;
            if (reuse && bestPred == 3)
            {
                bestPred = GetPredBuffer();
                ref var o = ref _preds[bestPred];
                Dsp.Copy(origDst.Buf, origDst.Off, origDst.Stride, o.Data, o.Off, o.Stride, bw, bh);
            }
            p.Dst = origDst;
            for (int i = 0; i < 4; i++)
            {
                int mode = FastIntraModes[i], modeIndex = ModeIndexOf[i];
                if (Sf.ShortCircuitFlatBlocks && SourceVariance == 0 && ((ZeroTempSadSource && mode != DcPred) || i > 2)) continue;
                if ((Sf.IntraYModeBsizeMask[bsize] & 1 << mode) == 0) continue;
                if (Sf.RtIntraDcOnlyLowContent && mode != DcPred && ContentStateSb != VeryHighSad) continue;
                if (LessThanThresh(best.Cost, threshes[modeIndex], facts[modeIndex]) && (!screen || (!sceneChange && !svc.HighNumBlocksWithMotion))) continue;
                (Mi.Mode, Mi.RefFrame[0], Mi.TxSize) = (mode, IntraFrame, largestTx);
                bool skippable = true;
                PredictIntraLuma(mode, bsize);
                ModelLuma(bsize, out int rate, out long dist, out _, out _, true);
                BlockYrd(ref rate, ref dist, ref skippable, ref sse, bsize, Math.Min(Mi.TxSize, Tx16x16), true, true);
                SkipTxfm[0] = skippable ? (byte)SkipTxfmAcDc : (byte)SkipTxfmNone;
                rate = skippable ? skip1 : rate + skip0;
                if (screen)
                {
                    if (ColorSensitivity0) EstimateIntra(1, bsize, mode, ref rate, ref dist, ref skippable);
                    if (ColorSensitivity1) EstimateIntra(2, bsize, mode, ref rate, ref dist, ref skippable);
                }
                rate += _mbModeCost[mode] + refCosts[IntraFrame] + intraPenalty;
                long rd = RdCostOf(rate, dist);
                if (rd >= best.Cost) continue;
                best = new RdCost { Rate = rate, Dist = dist, Cost = rd };
                (bestMode, bestIntraTx, bestRef, bestSecond, bestSkipTxfm) = (mode, Mi.TxSize, IntraFrame, NoRefFrame, SkipTxfm[0]);
                Mi.UvMode = mode;
                Mi.Mv[0] = Mi.Mv[1] = Mv.Invalid;
            }
            Mi.TxSize = bestRef != IntraFrame ? bestTx : bestIntraTx;
        }
        p.Dst = origDst;
        (Mi.Mode, Mi.RefFrame[0], Mi.RefFrame[1]) = (bestMode, bestRef, bestSecond);
        SkipTxfm[0] = bestSkipTxfm;
        if (bestRef == IntraFrame) Mi.InterpFilter = SwitchableFilters;
        if (reuse && bestPred is >= 0 and < 3 && bestMode >= NearestMv)
        {
            ref var o = ref _preds[bestPred];
            Dsp.Copy(o.Data, o.Off, o.Stride, origDst.Buf, origDst.Off, origDst.Stride, bw, bh);
        }
        if (bestRef == AltrefFrame || bestSecond == AltrefFrame) ArfFrameUsage++;
        else if (bestRef != IntraFrame) LastgoldenFrameUsage++;
        if (Sf.AdaptiveRdThresh != 0)
        {
            int bestIndex = ModeIndexOf[bestRef * 4 + ModeOffset(bestMode)];
            if (bestRef == IntraFrame) foreach (int m in FastIntraModes) UpdateThreshFact(facts, IntraFrame, bestIndex, m);
            else if (bestRef <= GoldenFrame) for (int m = NearestMv; m <= NewMv; m++) UpdateThreshFact(facts, bestRef, bestIndex, m);
        }
        result = best;
    }

    /// <summary>init_ref_frame_cost.</summary>
    private void InitRefFrameCosts(Span<int> costs)
    {
        var fc = Cm.Fc;
        int ii = fc.IntraInter[IntraInterContext()], p1 = fc.SingleRef[SingleRefContext1() * 2], p2 = fc.SingleRef[SingleRefContext2() * 2 + 1], inter = Vp9Cost.One(ii);
        costs[IntraFrame] = Vp9Cost.Zero(ii);
        costs[LastFrame] = inter + Vp9Cost.Zero(p1);
        costs[GoldenFrame] = inter + Vp9Cost.One(p1) + Vp9Cost.Zero(p2);
        costs[AltrefFrame] = inter + Vp9Cost.One(p1) + Vp9Cost.One(p2);
    }

    /// <summary>vp9_pick_inter_mode_sub8x8.</summary>
    public void PickInterModeSub8x8(int miRow, int miCol, ref RdCost result, int bsize, ModeContext ctx)
    {
        int wide = Num4x4BlocksWideLookup[bsize], high = Num4x4BlocksHighLookup[bsize], bestRef = NoRefFrame, segment = Mi.SegmentId;
        var p = Planes[0];
        long best = long.MaxValue;
        Span<SubBlockMode> modes = Zeroed(_pick4Modes);
        Span<int> costList = Zeroed(_pick4CostList);
        modes.Clear();
        SkipEncode = Sf.SkipEncodeFrame && QIndex < IndexSkipThresh;
        ctx.PredPixelReady = 0;
        for (int r = LastFrame; r <= GoldenFrame; r++)
        {
            PredMvSad[r] = int.MaxValue;
            if ((Cpi.RefFrameFlags & 1 << (r - 1)) == 0) continue;
            var picture = RefPicture(r);
            for (int i = 0; i < 3; i++) _refs[r * 3 + i].Set(At(picture, i, miRow, miCol));
            FindMvRefs(Mi, r, out MiExt.RefMvs[r], -1, miRow, miCol, ref MiExt.ModeContext);
            FindBestRefMvs(Cm.AllowHighPrecisionMv, ref MiExt.RefMvs[r], out _, out _);
        }
        (Mi.SbType, Mi.TxSize, Mi.UvMode, Mi.RefFrame[0], Mi.RefFrame[1]) = (bsize, Tx4x4, DcPred, LastFrame, NoRefFrame);
        Mi.InterpFilter = Cm.InterpFilter == Switchable ? EightTap : Cm.InterpFilter;
        for (int r = LastFrame; r <= GoldenFrame; r++)
        {
            if ((Cpi.RefFrameFlags & 1 << (r - 1)) == 0 || (Cm.Seg.Active(segment, SegRefFrame) && Cm.Seg.Get(segment, SegRefFrame) != r)) continue;
            long total = 0;
            Mi.RefFrame[0] = r;
            Skip = false;
            UseReferences(r, NoRefFrame);
            var refMv = MiExt.RefMvs[r][0];
            for (int by = 0; by < 2; by += high)
                for (int bx = 0; bx < 2; bx += wide)
                {
                    int i = by * 2 + bx;
                    long blockBest = long.MaxValue;
                    Buf2D src = p.Src, dst = p.Dst, pre = p.Pre[0];
                    Shift(ref p.Src, i);
                    Shift(ref p.Dst, i);
                    Shift(ref p.Pre[0], i);
                    AppendSub8x8Mvs(i, 0, miRow, miCol, out var nearest, out var near, ref MiExt.ModeContext);
                    for (int mode = NearestMv; mode <= NewMv; mode++)
                    {
                        int rate = 0, modeCost = InterModeCost(mode, MiExt.ModeContext[r]);
                        var mv = mode == NearestMv ? nearest : mode == NearMv ? near : mode == ZeroMv ? default : Mv.Invalid;
                        Mi.Bmi[i].Mv[0] = mv;
                        if (mode == NewMv)
                        {
                            var limits = Limits;
                            var from = i == 0 ? nearest : Mi.Bmi[0].Mv[0];
                            var full = new Mv(from.Row >> 3, from.Col >> 3);
                            SetMvSearchRange(ref Limits, refMv);
                            FullPixelSearch(bsize, ref full, Sf.Mv.FullpelSearchStepParam, Sf.Mv.SearchMethod, SadPerBit4, CondCosts(costList), refMv, out mv, int.MaxValue, false);
                            Limits = limits;
                            rate = MvBitCost(new Mv(mv.Row * 8, mv.Col * 8), refMv, 108);
                            if (RdCostOf(rate + modeCost, 0) > blockBest) continue;
                            FindSubpel(SubpelMethod, ref mv, refMv, Cm.AllowHighPrecisionMv, ErrorPerBit, 4 * wide, 4 * high, Sf.Mv.SubpelForceStop, Sf.Mv.SubpelSearchLevel, CondCosts(costList), true, out _,
                                out uint sse, null, Sf.UseAccurateSubpelSearch);
                            PredSse[r] = sse;
                            Mi.Bmi[i].Mv[0] = mv;
                        }
                        ref var b = ref p.Pre[0];
                        Dsp.Inter(b.Buf, b.Off + (mv.Row >> 3) * b.Stride + (mv.Col >> 3), b.Stride, p.Dst.Buf, p.Dst.Off, p.Dst.Stride, 4 * wide, 4 * high, Mi.InterpFilter, (mv.Col & 7) * 2,
                            (mv.Row & 7) * 2, false);
                        ModelLuma(bsize, out int modelRate, out long dist, out _, out _, false);
                        long rd = RdCostOf(modelRate + rate + modeCost, dist);
                        if (rd >= blockBest) continue;
                        blockBest = rd;
                        modes[r * 4 + i].Mode = mode;
                        modes[r * 4 + i].Mv[0] = mv;
                    }
                    (p.Src, p.Dst, p.Pre[0]) = (src, dst, pre);
                    total += blockBest;
                    SetSubBlocks(i, modes[r * 4 + i], wide, high);
                }
            if (total < best) (best, bestRef) = (total, r);
        }
        Mi.TxSize = Tx4x4;
        Mi.RefFrame[0] = bestRef;
        for (int by = 0; by < 2; by += high)
            for (int bx = 0; bx < 2; bx += wide) SetSubBlocks(by * 2 + bx, modes[bestRef * 4 + by * 2 + bx], wide, high);
        Mi.Mode = Mi.Bmi[3].Mode;
        ctx.Mic.CopyFrom(Mi);
        ctx.MiExt.CopyFrom(MiExt);
        ctx.SkipTxfm[0] = SkipTxfmNone;
        ctx.Skip = false;
        result.Cost = best;
    }

    private void SetSubBlocks(int i, in SubBlockMode m, int wide, int high)
    {
        Mi.Bmi[i] = m;
        if (wide > 1) Mi.Bmi[i + 1] = m;
        if (high > 1) Mi.Bmi[i + 2] = m;
    }
}
