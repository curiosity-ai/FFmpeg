// Port of libvpx vp9/encoder/vp9_encodemb.c and vp9/common/vp9_reconinter.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.CompilerServices;
using static FFmpeg.Codec.LibVpx.Vp9Const;
using static FFmpeg.Codec.LibVpx.Vp9EncTables;

namespace FFmpeg.Codec.LibVpx;

internal sealed partial class Vp9BlockCoder
{
    private readonly Vp9ForwardTransform _fdct = new();
    /// <summary>Entropy contexts of the block as the trellis sees them.</summary>
    private readonly byte[] _ta = new byte[16 + 16], _tl = new byte[16 + 16];

    // --- inter prediction ---

    private static int Round4(int v) => (v < 0 ? v - 2 : v + 2) / 4;
    private static int Round2(int v) => (v < 0 ? v - 1 : v + 1) / 2;

    private static Mv Average2(ModeInfo mi, int r, int a, int b)
    {
        Mv x = mi.Bmi[a].Mv[r], y = mi.Bmi[b].Mv[r];
        return new Mv(Round2(x.Row + y.Row), Round2(x.Col + y.Col));
    }

    /// <summary>average_split_mvs: the vector of a chroma block that covers several 4x4 luma blocks.</summary>
    private static Mv AverageSplitMvs(Vp9Plane p, ModeInfo mi, int r, int block)
    {
        if (p.SubX == 0 && p.SubY == 0) return mi.Bmi[block].Mv[r];
        if (p.SubX == 0) return Average2(mi, r, block, block + 2);
        if (p.SubY == 0) return Average2(mi, r, block, block + 1);
        Mv a = mi.Bmi[0].Mv[r], b = mi.Bmi[1].Mv[r], c = mi.Bmi[2].Mv[r], d = mi.Bmi[3].Mv[r];
        return new Mv(Round4(a.Row + b.Row + c.Row + d.Row), Round4(a.Col + b.Col + c.Col + d.Col));
    }

    /// <summary>clamp_mv_to_umv_border_sb; the result is in sixteenths of a sample.</summary>
    private Mv ClampToBorder(Mv mv, int bw, int bh, int subX, int subY)
    {
        int left = (InterpExtend + bw) << 4, top = (InterpExtend + bh) << 4, sx = 1 - subX, sy = 1 - subY;
        var q = new Mv(mv.Row << sy, mv.Col << sx);
        q.Clamp((MbToLeftEdge << sx) - left, (MbToRightEdge << sx) + left - 16, (MbToTopEdge << sy) - top, (MbToBottomEdge << sy) + top - 16);
        return q;
    }

    private void BuildInter(Vp9Plane p, int block, int bw, int bh, int x, int y, int w, int h)
    {
        for (int r = 0, n = Mi.HasSecondRef ? 2 : 1; r < n; r++)
        {
            var mv = ClampToBorder(Mi.SbType < Block8x8 ? AverageSplitMvs(p, Mi, r, block) : Mi.Mv[r], bw, bh, p.SubX, p.SubY);
            ref var pre = ref p.Pre[r];
            Dsp.Inter(pre.Buf, pre.Off + (y + (mv.Row >> 4)) * pre.Stride + x + (mv.Col >> 4), pre.Stride, p.Dst.Buf, p.Dst.Off + y * p.Dst.Stride + x, p.Dst.Stride,
                w, h, Mi.InterpFilter, mv.Col & 15, mv.Row & 15, r != 0);
        }
    }

    /// <summary>build_inter_predictors_for_planes.</summary>
    public void BuildInterPredictors(int bsize, int from, int to)
    {
        for (int i = from; i <= to; i++)
        {
            var p = Planes[i];
            int pb = p.BlockSize(bsize), wide = Num4x4BlocksWideLookup[pb], high = Num4x4BlocksHighLookup[pb];
            if (Mi.SbType >= Block8x8) BuildInter(p, 0, 4 * wide, 4 * high, 0, 0, 4 * wide, 4 * high);
            else
                for (int y = 0, b = 0; y < high; y++)
                    for (int x = 0; x < wide; x++) BuildInter(p, b++, 4 * wide, 4 * high, 4 * x, 4 * y, 4, 4);
        }
    }

    // --- residual ---

    /// <summary>vp9_subtract_plane.</summary>
    public void SubtractPlane(int bsize, int plane)
    {
        var p = Planes[plane];
        int pb = p.BlockSize(bsize), w = 4 * Num4x4BlocksWideLookup[pb], h = 4 * Num4x4BlocksHighLookup[pb];
        Dsp.Subtract(h, w, p.SrcDiff, w, p.Src.Buf, p.Src.Off, p.Src.Stride, p.Dst.Buf, p.Dst.Off, p.Dst.Stride);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Rd(int rm, int dm, long rate, long dist) => ((rate * rm + (1 << (Vp9Cost.Shift - 1))) >> Vp9Cost.Shift) + (dist << dm);

    /// <summary>Costs of the tokens: [tx size][plane type][inter][band][after a zero][context][token].</summary>
    public readonly int[] TokenCosts = new int[4 * 2 * 2 * 6 * 2 * 6 * EntropyTokens];
    public const int TokenCostTx = 2 * 2 * 6 * 2 * 6 * EntropyTokens, TokenCostType = 6 * 2 * 6 * EntropyTokens, TokenCostBand = 2 * 6 * EntropyTokens;

    /// <summary>vp9_get_high_cost_table.</summary>
    private ReadOnlySpan<ushort> HighCost => Cm.BitDepth == 8 ? Cat6HighCost : Cm.BitDepth == 10 ? Cat6High10HighCost : Cat6High12HighCost;

    /// <summary>vp9_get_token_cost: the bits behind a token.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ExtraCost(int a, out int token, ReadOnlySpan<ushort> high)
    {
        if (a < Cat6MinVal)
        {
            token = TokenOfAbs[a];
            return CostOfAbs[a];
        }
        token = Category6;
        a -= Cat6MinVal;
        return Cat6LowCost[a & 255] + high[a >> 8];
    }

    private static int ShiftTowardsZero(int v, int s) => v >= 0 ? v >> s : -(-v >> s);

    /// <summary>vp9_optimize_b: tries for each coefficient whether the next smaller level is better, and where to end the block.</summary>
    public int OptimizeBlock(int plane, int block, int tx, int ctx)
    {
        var p = Planes[plane];
        int inter = Mi.IsInter ? 1 : 0, type = plane > 0 ? 1 : 0, size = 16 << (2 * tx), eob = p.Eobs[block], shift = tx == Tx32x32 ? 1 : 0;
        ReadOnlySpan<int> coeff = p.Coeff.AsSpan(16 * block, size);
        Span<int> qcoeff = p.QCoeff.AsSpan(16 * block, size), dqcoeff = p.DQCoeff.AsSpan(16 * block, size);
        var so = Vp9Scan.Get(tx, TxType(plane, tx, block));
        ReadOnlySpan<short> scan = so.Order.AsSpan(0, size), nb = so.Neighbors;
        var band = Vp9Scan.Bands(tx);
        ReadOnlySpan<int> costs = TokenCosts.AsSpan(((tx * 2 + type) * 2 + inter) * TokenCostType, TokenCostType);
        var high = HighCost;
        var cache = _tokenCache.AsSpan();
        int depth = Dsp.High ? Cm.BitDepth - 8 : 0;
        int dcDequant = p.Q.Dequant[0], acDequant = p.Q.Dequant[1];
        long adjusted = (long)RdMult * (inter != 0 ? type != 0 ? 5 : 8 : type != 0 ? 6 : 10);
        long rm = Sharpness == 0 ? adjusted >> 1 : adjusted * (8 - Sharpness + Mi.SegmentId) >> 4;
        int dm = RdDiv;
        for (int i = 0; i < eob; i++) cache[scan[i]] = EnergyOf(qcoeff[scan[i]]);
        if (VTrace.On) { int hc = 0, hq = 0, n = 4 << tx; for (int i = 0; i < size; i++) { int t = i / n + i % n * n; hc = hc * 31 + coeff[t]; hq = hq * 31 + qcoeff[t]; } VTrace.W($"in p{plane} b{block} tx{tx} {hc:x8} {hq:x8} {coeff[0]} {coeff[1]} {coeff[n]} q{p.Q.QuantFp[1]},{p.Q.Dequant[1]} cost{costs[0]},{costs[13]}"); } // VTRACE

        long rate = 0, error = 1L << 50;
        long best = RdLong(rm, dm, costs[ctx * EntropyTokens + EobToken], error);
        int final = 0, previous = 1, bestQ = 0, bestDq = 0, highAfterEnd = 0;
        for (int i = 0; i < eob; i++)
        {
            int rc = scan[i], x = qcoeff[rc], c = i == 0 ? ctx : Vp9Scan.Context(nb, cache, i);
            var cur = costs.Slice((band[i] * 2 + (previous == 0 ? 1 : 0)) * 6 * EntropyTokens + c * EntropyTokens, EntropyTokens);
            if (x == 0)
            {
                rate += cur[0];
                previous = 0;
                continue;
            }
            int dequant = rc != 0 ? acDequant : dcDequant;
            int zero = -coeff[rc] << shift, d0 = (dqcoeff[rc] - coeff[rc]) << shift, step = dequant >> depth;
            if (depth != 0) (zero, d0) = (ShiftTowardsZero(zero, depth), ShiftTowardsZero(d0, depth));
            long distZero = (long)zero * zero, dist0 = (long)d0 * d0, dist1 = distZero;
            int a = Math.Abs(x);
            if (a != 1)
            {
                int d1 = x < 0 ? d0 + step : d0 - step;
                dist1 = (long)d1 * d1;
            }
            long rate0 = ExtraCost(a, out int t0, high), rate1 = ExtraCost(a - 1, out int t1, high);
            rate0 += cur[t0];
            rate1 += cur[t1];
            long next0 = 0, next1 = 0, end0 = 0, end1 = 0;
            if (i < size - 1)
            {
                var next = costs.Slice(band[i + 1] * TokenCostBand, TokenCostBand);
                int tokenNext = i + 1 != eob ? TokenOf(qcoeff[scan[i + 1]]) : EobToken;
                cache[rc] = PtEnergyClass[t0];
                int o = Vp9Scan.Context(nb, cache, i + 1) * EntropyTokens;
                next0 = next[o + tokenNext];
                end0 = next[o + EobToken];
                cache[rc] = PtEnergyClass[t1];
                o = Vp9Scan.Context(nb, cache, i + 1) * EntropyTokens + (a == 1 ? 6 * EntropyTokens : 0);
                next1 = next[o + tokenNext];
                if (a != 1) end1 = next[o + EobToken];
            }
            bool better = RdLong(rm, dm, rate1 + next1, dist1) < RdLong(rm, dm, rate0 + next0, dist0);
            long cost0 = RdLong(rm, dm, rate + rate0 + end0, error + dist0 - distZero), cost1 = cost0;
            bool betterEnd = false;
            if (a != 1)
            {
                cost1 = RdLong(rm, dm, rate + rate1 + end1, error + dist1 - distZero);
                betterEnd = cost1 < cost0;
            }
            int dq0 = dqcoeff[rc], x1 = x < 0 ? x + 1 : x - 1, dq1 = a != 1 ? ShiftTowardsZero(x1 * dequant, shift) : 0;
            if (better)
            {
                qcoeff[rc] = x1;
                dqcoeff[rc] = dq1;
                rate += rate1;
                error += dist1 - distZero;
                cache[rc] = PtEnergyClass[t1];
            }
            else
            {
                rate += rate0;
                error += dist0 - distZero;
                cache[rc] = PtEnergyClass[t0];
            }
            if (Sharpness > 0 && Math.Abs(qcoeff[rc]) > 1) highAfterEnd++;
            previous = qcoeff[rc];
            long bestHere = betterEnd ? cost1 : cost0;
            if (bestHere < best)
            {
                best = bestHere;
                final = i + 1;
                highAfterEnd = 0;
                (bestQ, bestDq) = betterEnd ? (x1, dq1) : (x, dq0);
            }
        }
        if (highAfterEnd > 0)
        {
            final = eob - 1;
            while (final >= 0 && qcoeff[scan[final]] == 0) final--;
            final++;
        }
        else
        {
            if (final > 0)
            {
                qcoeff[scan[final - 1]] = bestQ;
                dqcoeff[scan[final - 1]] = bestDq;
            }
            for (int i = final; i < eob; i++) qcoeff[scan[i]] = dqcoeff[scan[i]] = 0;
        }
        if (VTrace.On) VTrace.W($"opt p{plane} b{block} tx{tx} ctx{ctx} eob{eob} final{final} rd{rm},{dm} best{best} rate{rate}"); // VTRACE
        p.Eobs[block] = (ushort)final;
        return final;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long RdLong(long rm, int dm, long rate, long dist) => ((rate * rm + (1 << (Vp9Cost.Shift - 1))) >> Vp9Cost.Shift) + (dist << dm);

    /// <summary>The forward transform of a block of residuals.</summary>
    private void Forward(int tx, int type, ReadOnlySpan<short> diff, int stride, Span<int> coeff)
    {
        switch (tx)
        {
            case Tx4x4:
                if (Lossless) Vp9ForwardTransform.Walsh4x4(diff, stride, coeff);
                else _fdct.Forward4x4(diff, stride, coeff, type, Dsp.High);
                break;
            case Tx8x8: _fdct.Forward8x8(diff, stride, coeff, type, Dsp.High); break;
            case Tx16x16: _fdct.Forward16x16(diff, stride, coeff, type, Dsp.High); break;
            default: _fdct.Forward32x32(diff, stride, coeff, UseLp32x32Fdct, Dsp.High); break;
        }
    }

    private static ReadOnlySpan<short> DiffAt(Vp9Plane p, int row, int col, int stride) => p.SrcDiff.AsSpan(4 * (row * stride + col));

    /// <summary>vp9_xform_quant and vp9_xform_quant_fp.</summary>
    public void TransformQuant(Vp9Plane p, int block, int row, int col, int planeBsize, int tx, bool fast)
    {
        int size = 16 << (2 * tx), stride = 4 * Num4x4BlocksWideLookup[planeBsize];
        Span<int> coeff = p.Coeff.AsSpan(16 * block, size), q = p.QCoeff.AsSpan(16 * block, size), dq = p.DQCoeff.AsSpan(16 * block, size);
        Forward(tx, DctDct, DiffAt(p, row, col, stride), stride, coeff);
        var scan = Vp9Scan.Get(tx, DctDct);
        p.Eobs[block] = (ushort)(fast ? p.Q.QuantizeFp(coeff, q, dq, scan, tx == Tx32x32, Dsp.High) : p.Q.QuantizeB(coeff, q, dq, scan, tx == Tx32x32, Dsp.High));
    }

    /// <summary>vp9_xform_quant_dc.</summary>
    public void TransformQuantDc(Vp9Plane p, int block, int row, int col, int planeBsize, int tx)
    {
        int size = 16 << (2 * tx), stride = 4 * Num4x4BlocksWideLookup[planeBsize];
        var coeff = p.Coeff.AsSpan(16 * block, size);
        var diff = DiffAt(p, row, col, stride);
        if (tx == Tx4x4) Forward(tx, DctDct, diff, stride, coeff);
        else coeff[0] = Vp9ForwardTransform.DcOnly(diff, stride, tx);
        p.Eobs[block] = (ushort)p.Q.QuantizeDc(coeff[0], p.QCoeff.AsSpan(16 * block, size), p.DQCoeff.AsSpan(16 * block, size), tx == Tx32x32, Dsp.High);
    }

    /// <summary>Adds the coded residual to the prediction.</summary>
    public void Reconstruct(Vp9Plane p, int block, int row, int col, int tx, int type) =>
        Dsp.InverseAdd(tx == Tx4x4 && Lossless ? 4 : tx, type, p.Dst.Buf, p.Dst.Off + 4 * (row * p.Dst.Stride + col), p.Dst.Stride, p.DQCoeff, 16 * block, p.Eobs[block]);

    /// <summary>encode_block.</summary>
    private void EncodeInterBlock(int plane, int block, int row, int col, int planeBsize, int tx)
    {
        var p = Planes[plane];
        ref byte a = ref _ta[col];
        ref byte l = ref _tl[row];
        if (plane == 0 && ZcoeffBlk[tx * 256 + block])
        {
            p.Eobs[block] = 0;
            a = l = 0;
            return;
        }
        if (!SkipRecode)
        {
            bool none = false;
            if (QuantFp)
            {
                none = SkipTxfm[0] == SkipTxfmAcDc && plane == 0;
                if (!none) TransformQuant(p, block, row, col, planeBsize, tx, true);
            }
            else if (MaxTxsizeLookup[planeBsize] == tx)
            {
                int skip = SkipTxfm[(plane << 2) + (block >> (2 * tx))];
                if (skip == SkipTxfmNone) TransformQuant(p, block, row, col, planeBsize, tx, false);
                else if (skip == SkipTxfmAcOnly) TransformQuantDc(p, block, row, col, planeBsize, tx);
                else none = true;
            }
            else TransformQuant(p, block, row, col, planeBsize, tx, false);
            if (none)
            {
                p.Eobs[block] = 0;
                a = l = 0;
                return;
            }
        }
        if (Optimize && (!SkipRecode || !SkipOptimize)) a = l = OptimizeBlock(plane, block, tx, a + l) > 0 ? (byte)1 : (byte)0;
        else a = l = p.Eobs[block] > 0 ? (byte)1 : (byte)0;
        if (p.Eobs[block] == 0) return;
        Mi.Skip = 0;
        if (!SkipEncode) Reconstruct(p, block, row, col, tx, DctDct);
    }

    /// <summary>vp9_encode_sb.</summary>
    public void EncodeInter(int bsize)
    {
        Mi.Skip = 1;
        if (Skip) return;
        for (int plane = 0; plane < 3; plane++)
        {
            if (!SkipRecode) SubtractPlane(bsize, plane);
            var p = Planes[plane];
            int pb = p.BlockSize(bsize), tx = plane > 0 ? p.UvTxSize(Mi) : Mi.TxSize, step = 1 << tx;
            if (Optimize && (!SkipRecode || !SkipOptimize)) GetEntropyContexts(p, pb, tx, _ta, _tl);
            var b = VisibleBlocks(p, pb);
            int skipped = ((b.FullWide - b.Wide) >> tx) << (2 * tx);
            for (int row = 0, block = 0; row < b.High; row += step, block += skipped)
                for (int col = 0; col < b.Wide; col += step, block += step * step) EncodeInterBlock(plane, block, row, col, pb, tx);
        }
    }

    /// <summary>vp9_encode_sby_pass1.</summary>
    public void EncodeLumaPass1(int bsize)
    {
        SubtractPlane(bsize, 0);
        var p = Planes[0];
        var b = VisibleBlocks(p, bsize);
        int skipped = b.FullWide - b.Wide;
        for (int row = 0, block = 0; row < b.High; row++, block += skipped)
            for (int col = 0; col < b.Wide; col++, block++)
            {
                TransformQuant(p, block, row, col, bsize, Tx4x4, false);
                if (p.Eobs[block] > 0) Reconstruct(p, block, row, col, Tx4x4, DctDct);
            }
    }

    /// <summary>vp9_get_entropy_contexts: one flag per transform block, at its first position.</summary>
    public static void GetEntropyContexts(Vp9Plane p, int planeBsize, int tx, byte[] ta, byte[] tl)
    {
        int w = Num4x4BlocksWideLookup[planeBsize], h = Num4x4BlocksHighLookup[planeBsize], n = 1 << tx;
        ReadOnlySpan<byte> above = p.Above, left = p.Left;
        if (tx == 0)
        {
            above[..w].CopyTo(ta);
            left[..h].CopyTo(tl);
            return;
        }
        for (int i = 0; i < w; i += n) ta[i] = above.Slice(i, n).ContainsAnyExcept((byte)0) ? (byte)1 : (byte)0;
        for (int i = 0; i < h; i += n) tl[i] = left.Slice(i, n).ContainsAnyExcept((byte)0) ? (byte)1 : (byte)0;
    }

    /// <summary>vp9_predict_intra_block; the edges come from <paramref name="r"/>.</summary>
    public void PredictIntra(int plane, int planeBsize, int tx, int mode, in Buf2D r, int row, int col)
    {
        var p = Planes[plane];
        int bw = Num4x4BlocksWideLookup[planeBsize], o = 4 * (row * p.Dst.Stride + col);
        // the picture ends at a multiple of eight luma samples
        var e = new IntraEdges
        {
            Top = row != 0 || AboveMi != null, Left = col != 0 || LeftMi != null, Right = col + (1 << tx) < bw,
            Cols = (4 * bw) + (MbToRightEdge >> (3 + p.SubX)) - 4 * col,
            Rows = (4 * Num4x4BlocksHighLookup[planeBsize]) + (MbToBottomEdge >> (3 + p.SubY)) - 4 * row,
        };
        if (MbToRightEdge >= 0) e.Cols = 128;
        if (MbToBottomEdge >= 0) e.Rows = 128;
        Dsp.Intra(mode, tx, r.Buf, r.Off + 4 * (row * r.Stride + col), r.Stride, p.Dst.Buf, p.Dst.Off + o, p.Dst.Stride, e);
    }

    /// <summary>num_4x4_to_edge for a transform block: its visible part in units of 4 samples.</summary>
    private void VisiblePart(Vp9Plane p, int planeBsize, int row, int col, int tx, out int w, out int h)
    {
        int n = 1 << tx;
        w = h = n;
        if (MbToRightEdge < 0) w = Math.Clamp(Num4x4BlocksWideLookup[planeBsize] + (MbToRightEdge >> (5 + p.SubX)) - col, 0, n);
        if (MbToBottomEdge < 0) h = Math.Clamp(Num4x4BlocksHighLookup[planeBsize] + (MbToBottomEdge >> (5 + p.SubY)) - row, 0, n);
    }

    /// <summary>sum_squares_visible.</summary>
    private long SumSquaresVisible(Vp9Plane p, int planeBsize, int row, int col, int tx, out int w, out int h)
    {
        VisiblePart(p, planeBsize, row, col, tx, out w, out h);
        if (tx == Tx4x4) w = h = 1;
        w *= 4;
        h *= 4;
        int stride = 4 * Num4x4BlocksWideLookup[planeBsize];
        long sum = 0;
        for (int y = 0, o = 4 * (row * stride + col); y < h; y++, o += stride) sum += VpxDsp.SumSquares(p.SrcDiff.AsSpan(o, w));
        return sum;
    }

    /// <summary>What a transform block of the search was measured with: encode_b_args.</summary>
    public struct TrellisArgs
    {
        public TrellisMethod Method;
        public double Thresh;
        /// <summary>Whether the caller can use the energy of the residual, and that energy when it is known.</summary>
        public bool WantSse, SseDone;
        public long Sse;
    }

    /// <summary>do_trellis_opt.</summary>
    private bool DoTrellis(Vp9Plane p, int planeBsize, int row, int col, int tx, ref TrellisArgs a)
    {
        switch (a.Method)
        {
            case TrellisMethod.Disabled: return false;
            case TrellisMethod.SourceVariance: return a.Thresh <= 0 || LogBlockSrcVar <= a.Thresh;
            case TrellisMethod.ResidualMse:
                if (Dsp.High || !a.WantSse) return true;
                int qstep = p.Q.Dequant[1] >> 3;
                a.Sse = SumSquaresVisible(p, planeBsize, row, col, tx, out int w, out int h);
                a.SseDone = true;
                return a.Sse <= (long)w * h * qstep * qstep * a.Thresh;
            default: return true;
        }
    }

    /// <summary>vp9_encode_block_intra.</summary>
    public void EncodeIntraBlock(int plane, int block, int row, int col, int planeBsize, int tx, ref TrellisArgs args, byte[] ta, byte[] tl)
    {
        var p = Planes[plane];
        int stride = 4 * Num4x4BlocksWideLookup[planeBsize], n = 4 << tx, type = TxType(plane, tx, block);
        int mode = plane > 0 ? Mi.UvMode : tx == Tx4x4 ? Mi.YMode(block) : Mi.Mode;
        PredictIntra(plane, planeBsize, tx, mode, SkipEncode || FpSrcPred ? p.Src : p.Dst, row, col);
        bool trellis = false;
        if (!SkipRecode)
        {
            int size = 16 << (2 * tx);
            var diff = p.SrcDiff.AsSpan(4 * (row * stride + col));
            Dsp.Subtract(n, n, diff, stride, p.Src.Buf, p.Src.Off + 4 * (row * p.Src.Stride + col), p.Src.Stride, p.Dst.Buf, p.Dst.Off + 4 * (row * p.Dst.Stride + col), p.Dst.Stride);
            trellis = DoTrellis(p, planeBsize, row, col, tx, ref args);
            var coeff = p.Coeff.AsSpan(16 * block, size);
            Forward(tx, type, diff, stride, coeff);
            p.Eobs[block] = (ushort)p.Q.QuantizeB(coeff, p.QCoeff.AsSpan(16 * block, size), p.DQCoeff.AsSpan(16 * block, size), Vp9Scan.Get(tx, type), tx == Tx32x32, Dsp.High);
        }
        if (trellis) ta[col] = tl[row] = OptimizeBlock(plane, block, tx, ta[col] + tl[row]) > 0 ? (byte)1 : (byte)0;
        if (p.Eobs[block] == 0) return;
        if (!SkipEncode) Reconstruct(p, block, row, col, tx, type);
        Mi.Skip = 0;
    }

    /// <summary>vp9_encode_intra_block_plane.</summary>
    public void EncodeIntraPlane(int bsize, int plane, bool trellis)
    {
        var p = Planes[plane];
        int pb = p.BlockSize(bsize), tx = plane > 0 ? p.UvTxSize(Mi) : Mi.TxSize, step = 1 << tx;
        trellis &= Optimize && (!SkipRecode || !SkipOptimize);
        var args = new TrellisArgs { Method = trellis ? TrellisMethod.Enabled : TrellisMethod.Disabled };
        if (trellis) GetEntropyContexts(p, pb, tx, _ta, _tl);
        else
        {
            Array.Clear(_ta);
            Array.Clear(_tl);
        }
        var b = VisibleBlocks(p, pb);
        int skipped = ((b.FullWide - b.Wide) >> tx) << (2 * tx);
        for (int row = 0, block = 0; row < b.High; row += step, block += skipped)
            for (int col = 0; col < b.Wide; col += step, block += step * step) EncodeIntraBlock(plane, block, row, col, pb, tx, ref args, _ta, _tl);
    }
}
