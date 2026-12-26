// Port of libvpx vp9/encoder/vp9_rdopt.c, transform and intra searches (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
using static SharpFF.Codec.LibVpx.Vp9Const;
using static SharpFF.Codec.LibVpx.Vp9EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>What a way of coding costs: bits, distortion, energy of the residual, and whether nothing is left to code.</summary>
internal struct RdStats
{
    public int Rate;
    public long Dist, Sse;
    public bool Skippable;

    public static RdStats Invalid => new() { Rate = int.MaxValue, Dist = long.MaxValue, Sse = long.MaxValue };
}

internal sealed partial class Vp9BlockCoder
{
    private readonly byte[] _rdAbove = new byte[16 + 16], _rdLeft = new byte[16 + 16];
    private readonly byte[] _recon = new byte[32 * 32 * 2];
    private readonly byte[][] _reconOfTx = [new byte[64 * 64 * 2], new byte[64 * 64 * 2], new byte[64 * 64 * 2], new byte[64 * 64 * 2]];
    private readonly byte[] _bestDst4 = new byte[8 * 8 * 2];

    /// <summary>RDCOST with the multipliers of the block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long RdCostOf(long rate, long dist) => Rd(RdMult, RdDiv, rate, dist);

    /// <summary>swap_block_ptr: keeps the coefficients of the best mode by exchanging buffers.</summary>
    private void SwapBlockBuffers(ModeContext ctx, int m, int n, int first, int last)
    {
        for (int i = first; i < last; i++)
        {
            (ctx.Coefs[m * 3 + i], ctx.Coefs[n * 3 + i]) = (ctx.Coefs[n * 3 + i], ctx.Coefs[m * 3 + i]);
            Planes[i].Use(ctx.Coefs[n * 3 + i]);
        }
    }

    private int DequantShift => Dsp.High ? Cm.BitDepth - 5 : 3;

    /// <summary>
    /// build_inter_pred_model_rd_earlyterm: predicts the block and estimates its cost from the energy of the residual; false when it is already worse than the best.
    /// </summary>
    private bool PredictAndModel(int bsize, out int rate, out long dist, ref bool skip, ref long skipSse, bool early, long bestRd)
    {
        long rateSum = 0, distSum = 0, totalSse = 0;
        bool allSkip = true;
        int r = Mi.RefFrame[0], shift = DequantShift;
        rate = 0;
        dist = 0;
        PredSse[r] = 0;
        for (int i = 0; i < 3; i++)
        {
            var p = Planes[i];
            int bs = p.BlockSize(bsize), tx = MaxTxsizeLookup[bs], unit = TxsizeToBsize[tx];
            long dcThr = p.QuantThreshDc >> 6, acThr = p.QuantThreshAc >> 6, lowDc = Math.Min(50, dcThr >> 2), lowAc = Math.Min(80, acThr >> 2);
            int bw = 1 << (BWidthLog2Lookup[bs] - tx), bh = 1 << (BHeightLog2Lookup[bs] - tx), n = 4 << tx;
            uint sum = 0;
            BuildInterPredictors(bsize, i, i);
            for (int y = 0; y < bh; y++)
                for (int x = 0; x < bw; x++)
                {
                    int b = (i << 2) + (y << 1) + x;
                    bool low = false;
                    uint var = Dsp.Variance(p.Src.Buf, p.Src.Off + n * (y * p.Src.Stride + x), p.Src.Stride, p.Dst.Buf, p.Dst.Off + n * (y * p.Dst.Stride + x), p.Dst.Stride, n, n, out uint sse);
                    Bsse[b] = sse;
                    sum += sse;
                    SkipTxfm[b] = SkipTxfmNone;
                    if (!SelectTxSize && (var < acThr || var == 0))
                    {
                        SkipTxfm[b] = SkipTxfmAcOnly;
                        if (sse - var < dcThr || sse == var)
                        {
                            SkipTxfm[b] = SkipTxfmAcDc;
                            low = sse == 0 || (var < lowAc && sse - var < lowDc);
                        }
                    }
                    allSkip &= low;
                    if (i == 0) PredSse[r] += sse;
                }
            totalSse += sum;
            uint qstep = (uint)(p.Q.Dequant[1] >> shift);
            if (Sf.SimpleModelRdFromVar)
            {
                rateSum += qstep < 120 ? (long)sum * (280 - qstep) >> (16 - Vp9Cost.Shift) : 0;
                distSum += (long)sum * qstep >> 8;
            }
            else
            {
                ModelRdFromVar(sum, NumPelsLog2Lookup[bs], qstep, out int rr, out long dd);
                rateSum += rr;
                distSum += dd;
            }
            if (early && RdCostOf(rateSum, distSum << 4) >= bestRd) return false;
        }
        skip = allSkip;
        skipSse = totalSse << 4;
        rate = (int)rateSum;
        dist = distSum << 4;
        return true;
    }

    /// <summary>vp9_highbd_block_error_dispatch.</summary>
    private long BlockError(ReadOnlySpan<int> a, ReadOnlySpan<int> b, out long ssz)
    {
        long e = VpxDsp.BlockError(a, b, out ssz);
        if (!Dsp.High) return e;
        int shift = 2 * (Cm.BitDepth - 8), round = shift > 0 ? 1 << (shift - 1) : 0;
        ssz = ssz + round >> shift;
        return e + round >> shift;
    }

    /// <summary>cost_coeffs.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int CostCoeffs(int plane, int block, int tx, int pt, Vp9Scan so)
    {
        var p = Planes[plane];
        int eob = p.Eob(block), type = plane > 0 ? 1 : 0;
        ReadOnlySpan<int> costs = TokenCosts.AsSpan(((tx * 2 + type) * 2 + (Mi.IsInter ? 1 : 0)) * TokenCostType, TokenCostType);
        if (eob == 0) return costs[pt * EntropyTokens + EobToken];
        if (eob == 1)
        {
            // just the constant term, and the end of the block behind it
            int dc = ExtraCost(Math.Abs(p.Store[p.QCoeffAt + 16 * block]), out int first, HighCost);
            return dc + costs[pt * EntropyTokens + first] + costs[TokenCostBand + (Sf.UseFastCoefCosting ? 0 : PtEnergyClass[first] * EntropyTokens) + EobToken];
        }
        if (Avx2.IsSupported) return CostOfTokens(costs, p.QCoeff(16 * block, so.Extent(eob)), so.Steps, eob, pt, tx == Tx4x4 ? 3 : 11);
        int size = 16 << (2 * tx);
        ReadOnlySpan<int> qcoeff = p.QCoeff(16 * block, size);
        ReadOnlySpan<short> scan = so.Order.AsSpan(0, size);
        ReadOnlySpan<byte> band = Vp9Scan.Bands(tx)[..size];
        var high = HighCost;
        int cost = ExtraCost(Math.Abs(qcoeff[0]), out int token, high);
        cost += costs[pt * EntropyTokens + token];
        if (Sf.UseFastCoefCosting)
        {
            for (int c = 1; c < eob; c++)
            {
                int z = token == 0 ? 1 : 0;
                cost += ExtraCost(Math.Abs(qcoeff[scan[c]]), out token, high);
                cost += costs[band[c] * TokenCostBand + z * 7 * EntropyTokens + token];
            }
            if (eob < size) cost += costs[band[eob] * TokenCostBand + (token == 0 ? 1 : 0) * EntropyTokens + EobToken];
            return cost;
        }
        return cost + AddCosts(costs, so.Steps, qcoeff, _tokenCache, _levelInfo, eob, token, tx == Tx4x4 ? 3 : 11, high);
    }

    /// <summary>
    /// For levels below 67 the token, from bit 4 on its class for the contexts, from bit 8 on the distance of the costs after a zero if it is one, and from bit 16 on
    /// the cost of the bits behind it. The last entry is for larger levels, without this cost.
    /// </summary>
    private readonly uint[] _levelInfo = MakeLevelInfo();

    private static uint[] MakeLevelInfo()
    {
        var t = new uint[Cat6MinVal + 1];
        for (int i = 0; i < t.Length; i++)
        {
            int token = i < Cat6MinVal ? TokenOfAbs[i] : Category6, cost = i < Cat6MinVal ? CostOfAbs[i] : 0;
            t[i] = (uint)(token | PtEnergyClass[token] << 4 | (token == 0 ? AfterZero : 0) << 8 | cost << 16);
        }
        return t;
    }

    private const int AfterZero = 6 * EntropyTokens;

    /// <summary>The costs of all coefficients but the first one and of the end of the block. <paramref name="band4"/> is the size of the fifth band.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int AddCosts(ReadOnlySpan<int> costs, ReadOnlySpan<ulong> steps, ReadOnlySpan<int> qcoeff, Span<byte> cache, ReadOnlySpan<uint> levels, int eob, int token, int band4,
        ReadOnlySpan<ushort> high)
    {
        cache = cache[..1024];
        cache[0] = PtEnergyClass[token];
        int cost = 0, afterZero = token == 0 ? AfterZero : 0;
        ulong sizes = 2 | 3 << 16 | 4UL << 32 | (ulong)band4 << 48;
        var rest = steps[1..];
        int left = eob - 1;
        for (costs = costs[TokenCostBand..]; ; costs = costs[TokenCostBand..], sizes >>= 16)
        {
            // the last band has no end
            int size = sizes != 0 ? (int)(sizes & 0xFFFF) : rest.Length, n = Math.Min(size, left);
            if (n > 0) cost += AddBand(costs[..TokenCostBand], rest[..n], qcoeff, cache, levels, high, ref afterZero);
            rest = rest[n..];
            left -= n;
            if (left == 0 && (n < size || sizes == 0)) break;
        }
        if (rest.IsEmpty) return cost;
        ulong last = rest[0];
        return cost + costs[(1 + cache[(int)(last >> 16) & 1023] + cache[(int)(last >> 32) & 1023] >> 1) * EntropyTokens + EobToken];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AddBand(ReadOnlySpan<int> costs, ReadOnlySpan<ulong> steps, ReadOnlySpan<int> qcoeff, Span<byte> cache, ReadOnlySpan<uint> levels, ReadOnlySpan<ushort> high,
        ref int afterZero)
    {
        levels = levels[..(Cat6MinVal + 1)];
        int cost = 0, after = afterZero;
        foreach (ulong step in steps)
        {
            int at = (int)step & 1023, v = qcoeff[at], sign = v >> 31;
            v = (v ^ sign) - sign;
            if (v >= Cat6MinVal)
            {
                cost += ExtraCost(v, out _, high);
                v = Cat6MinVal;
            }
            uint info = levels[v];
            int context = 1 + cache[(int)(step >> 16) & 1023] + cache[(int)(step >> 32) & 1023] >> 1;
            cost += (int)(info >> 16) + costs[after + context * EntropyTokens + (int)(info & 15)];
            cache[at] = (byte)(info >> 4 & 15);
            after = (int)(info >> 8 & 255);
        }
        afterZero = after;
        return cost;
    }

    /// <summary>copy_block_visible.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CopyVisible(Vp9Plane p, byte[] src, int s, int ss, byte[] dst, int d, int ds, int planeBsize, int row, int col, int tx)
    {
        VisiblePart(p, planeBsize, row, col, tx, out int w, out int h);
        if (tx == Tx4x4) w = h = 1;
        int n = w * 4 << Dsp.SampleShift, z = Dsp.SampleShift;
        for (int y = 0; y < 4 * h; y++) src.AsSpan(s + y * ss << z, n).CopyTo(dst.AsSpan(d + y * ds << z));
    }

    /// <summary>pixel_sse: what lies behind the end of the picture does not count.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private uint PixelSse(Vp9Plane p, byte[] dst, int d, int ds, int planeBsize, int row, int col, int tx)
    {
        VisiblePart(p, planeBsize, row, col, tx, out int w, out int h);
        ref var src = ref p.Src;
        int s = src.Off + 4 * (row * src.Stride + col), n = 1 << tx;
        uint sse;
        if (tx == Tx4x4 || (w == n && h == n))
        {
            Dsp.Variance(src.Buf, s, src.Stride, dst, d, ds, 4 * n, 4 * n, out sse, out _);
            return sse;
        }
        uint sum = 0;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                Dsp.Variance(src.Buf, s + 4 * (y * src.Stride + x), src.Stride, dst, d + 4 * (y * ds + x), ds, 4, 4, out sse, out _);
                sum += sse;
            }
        return sum;
    }

    /// <summary>dist_block.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DistBlock(int plane, int planeBsize, int block, int row, int col, int tx, out long dist, ref long sse, byte[]? recon, int reconStride, bool sseDone)
    {
        var p = Planes[plane];
        int eob = p.Eob(block), size = 16 << (2 * tx);
        if (recon == null && BlockTxDomain && eob != 0)
        {
            int shift = tx == Tx32x32 ? 0 : 2;
            dist = BlockError(p.Coeff(16 * block, size), p.DQCoeff(16 * block, size), out long ssz) >> shift;
            sse = ssz >> shift;
            if (SkipEncode && !Mi.IsInter)
            {
                long mean = p.Q.Dequant[1] * p.Q.Dequant[1] * (1 << (2 * tx)) >> (shift + 2 + (Dsp.High ? Cm.BitDepth - 8 : 0) * 2);
                dist += mean >> 4;
                sse += mean;
            }
            return;
        }
        int n = 4 << tx, d = p.Dst.Off + 4 * (row * p.Dst.Stride + col), r = 4 * (row * reconStride + col);
        uint v = sseDone ? (uint)sse : PixelSse(p, p.Dst.Buf, d, p.Dst.Stride, planeBsize, row, col, tx);
        sse = (long)v * 16;
        if (recon != null) CopyVisible(p, p.Dst.Buf, d, p.Dst.Stride, recon, r, reconStride, planeBsize, row, col, tx);
        if (eob != 0)
        {
            Dsp.Copy(p.Dst.Buf, d, p.Dst.Stride, _recon, 0, 32, n, n);
            Dsp.InverseAdd(tx == Tx4x4 && Lossless ? 4 : tx, DctDct, _recon, 0, 32, p.Store, p.DQCoeffAt + 16 * block, eob);
            v = PixelSse(p, _recon, 0, 32, planeBsize, row, col, tx);
            if (recon != null) CopyVisible(p, _recon, 0, 32, recon, r, reconStride, planeBsize, row, col, tx);
        }
        dist = (long)v * 16;
    }

    /// <summary>block_rd_txfm: codes one transform block; false when the block is worse than the best so far.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool RdBlock(int plane, int block, int row, int col, int planeBsize, int tx, Vp9Scan so, ref RdStats stats, ref long thisRd, long bestRd, byte[]? recon, int reconStride)
    {
        var p = Planes[plane];
        int ctx = _rdAbove[col] + _rdLeft[row];
        var args = new TrellisArgs { Method = Sf.TrellisMethod, Thresh = Sf.TrellisThresh, WantSse = true, Sse = long.MaxValue };
        long dist, sse;
        if (!Mi.IsInter)
        {
            EncodeIntraBlock(plane, block, row, col, planeBsize, tx, ref args, _rdAbove, _rdLeft);
            int d = p.Dst.Off + 4 * (row * p.Dst.Stride + col);
            if (recon != null) CopyVisible(p, p.Dst.Buf, d, p.Dst.Stride, recon, 4 * (row * reconStride + col), reconStride, planeBsize, row, col, tx);
            sse = args.Sse;
            if (BlockTxDomain) DistBlock(plane, planeBsize, block, row, col, tx, out dist, ref sse, null, 0, args.SseDone);
            else
            {
                if (!args.SseDone) sse = SumSquaresVisible(p, planeBsize, row, col, tx, out _, out _);
                if (Dsp.High) sse = sse + (1L << (2 * Cm.BitDepth - 17)) >> (2 * (Cm.BitDepth - 8));
                sse *= 16;
                dist = (long)PixelSse(p, p.Dst.Buf, d, p.Dst.Stride, planeBsize, row, col, tx) * 16;
            }
        }
        else
        {
            int skip = MaxTxsizeLookup[planeBsize] == tx ? SkipTxfm[(plane << 2) + (block >> (2 * tx))] : SkipTxfmNone;
            // skipping both the constant and the other coefficients is never allowed here
            if (skip != SkipTxfmAcOnly || recon != null)
            {
                bool trellis = DoTrellis(p, planeBsize, row, col, tx, ref args);
                TransformQuant(p, block, row, col, planeBsize, tx, false);
                if (trellis) OptimizeBlock(plane, block, tx, ctx);
                sse = args.Sse;
                DistBlock(plane, planeBsize, block, row, col, tx, out dist, ref sse, recon, reconStride, args.SseDone);
            }
            else
            {
                TransformQuantDc(p, block, row, col, planeBsize, tx);
                dist = sse = Bsse[(plane << 2) + (block >> (2 * tx))] << 4;
                if (p.Eob(block) != 0)
                {
                    long c = p.Store[p.CoeffAt + 16 * block], e = c - p.Store[p.DQCoeffAt + 16 * block], correct = c * c - e * e >> (Cm.BitDepth - 8) * 2;
                    if (tx != Tx32x32) correct >>= 2;
                    dist = Math.Max(0, sse - correct);
                }
            }
        }
        if (thisRd + RdCostOf(0, dist) > bestRd) return false;
        int rate = CostCoeffs(plane, block, tx, ctx, so), eob = p.Eob(block);
        _rdAbove[col] = _rdLeft[row] = eob > 0 ? (byte)1 : (byte)0;
        long rd1 = RdCostOf(rate, dist), rd2 = RdCostOf(0, sse);
        if (plane == 0)
        {
            ZcoeffBlk[tx * 256 + block] = eob == 0 || (Sharpness == 0 && rd1 > rd2 && !Lossless);
            SumYEobs[tx] += eob;
        }
        stats.Rate += rate;
        stats.Dist += dist;
        stats.Sse += sse;
        thisRd += Math.Min(rd1, rd2);
        if (thisRd > bestRd) return false;
        stats.Skippable &= eob == 0;
        return true;
    }

    /// <summary>txfm_rd_in_plane.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RdPlane(long bestRd, int plane, int bsize, int tx, out RdStats stats, byte[]? recon = null, int reconStride = 0)
    {
        var p = Planes[plane];
        if (plane == 0) Mi.TxSize = tx;
        int pb = p.BlockSize(bsize), step = 1 << tx;
        GetEntropyContexts(p, pb, tx, _rdAbove, _rdLeft);
        var so = Vp9Scan.Get(tx, TxType(plane, tx, 0));
        stats = new RdStats { Skippable = true };
        long rd = 0;
        var b = VisibleBlocks(p, pb);
        int skipped = ((b.FullWide - b.Wide) >> tx) << (2 * tx);
        for (int row = 0, block = 0; row < b.High; row += step, block += skipped)
            for (int col = 0; col < b.Wide; col += step, block += step * step)
                if (!RdBlock(plane, block, row, col, pb, tx, so, ref stats, ref rd, bestRd, recon, reconStride))
                {
                    stats = RdStats.Invalid;
                    return;
                }
    }

    /// <summary>choose_tx_size_from_rd.</summary>
    private RdStats ChooseTxSize(long refBestRd, int bs, byte[]? recon, int reconStride)
    {
        int max = MaxTxsizeLookup[bs], skipProb = Cm.Fc.Skip[SkipContext], s0 = Vp9Cost.Zero(skipProb), s1 = Vp9Cost.One(skipProb);
        bool select = Cm.TxMode == TxModeSelect;
        long best = refBestRd, before = long.MaxValue;
        int bestTx = max, ctx = TxSizeContext(), start, end, bestRate = 0;
        if (select)
        {
            start = max;
            end = Math.Max(start - Sf.TxSizeSearchDepth, 0);
            if (bs > Block32x32) end = Math.Min(end + 1, start);
        }
        else start = end = Math.Min(max, TxModeToBiggestTxSize[Cm.TxMode]);
        // when no size is good enough the result is that of the largest one
        RdStats result = default;
        bool inter = Mi.IsInter;
        for (int n = start; n >= end; n--)
        {
            int txRate = _txSizeCost[((max - 1) * 2 + ctx) * 4 + n];
            RdPlane(best, 0, bs, n, out var s, recon != null ? _reconOfTx[n] : null, reconStride);
            int rate = s.Rate;
            if (rate < int.MaxValue) rate += txRate;
            long rd;
            if (s.Dist == long.MaxValue || s.Rate == int.MaxValue) rd = long.MaxValue;
            else if (s.Skippable)
            {
                rd = RdCostOf(inter ? s1 : s1 + txRate, s.Sse);
                if (inter) rate -= txRate;
            }
            else rd = RdCostOf(rate + s0, s.Dist);
            if (inter && !Lossless && !s.Skippable && s.Sse != long.MaxValue) rd = Math.Min(rd, RdCostOf(s1, s.Sse));
            if (n == max) (result, bestRate) = (s, rate);
            if (Sf.TxSizeSearchBreakout && (rd == long.MaxValue || (n < max && rd > before) || s.Skippable)) break;
            before = rd;
            if (rd < best) (bestTx, best, result, bestRate) = (n, rd, s, rate);
        }
        Mi.TxSize = bestTx;
        if (select) result.Rate = bestRate;
        if (recon != null) _reconOfTx[bestTx].AsSpan(0, 64 * 64 << Dsp.SampleShift).CopyTo(recon);
        return result;
    }

    /// <summary>super_block_yrd.</summary>
    private RdStats RdLuma(int bs, long bestRd, byte[]? recon = null, int reconStride = 0)
    {
        if (Sf.TxSizeSearchMethod != Vp9SpeedFeatures.UseLargestAll && !Lossless) return ChooseTxSize(bestRd, bs, recon, reconStride);
        RdPlane(bestRd, 0, bs, Math.Min((int)MaxTxsizeLookup[bs], TxModeToBiggestTxSize[Cm.TxMode]), out var stats, recon, reconStride);
        return stats;
    }

    /// <summary>conditional_skipintra.</summary>
    private static bool ConditionalSkipIntra(int mode, int best) => mode switch
    {
        D117Pred => best != VPred && best != D135Pred,
        D63Pred => best != VPred && best != D45Pred,
        D207Pred => best != HPred && best != D45Pred,
        D153Pred => best != HPred && best != D135Pred,
        _ => false,
    };

    /// <summary>rd_pick_intra4x4block: the best mode of a 4x4, 4x8 or 8x4 block.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private long PickIntra4x4(int row, int col, ref int bestMode, ReadOnlySpan<int> modeCosts, out int bestRate, out int bestRateY, out long bestDist, int bsize, long thresh)
    {
        var p = Planes[0];
        ref var src = ref p.Src;
        ref var dst = ref p.Dst;
        int s0 = src.Off + 4 * (row * src.Stride + col), d0 = dst.Off + 4 * (row * dst.Stride + col), wide = Num4x4BlocksWideLookup[bsize], high = Num4x4BlocksHighLookup[bsize], z = Dsp.SampleShift;
        long best = thresh;
        Span<byte> a = p.Above.Slice(col, wide), l = p.Left.Slice(row, high), ta = _i4Ta, tl = _i4Tl, oa = _i4Oa, ol = _i4Ol;
        a.CopyTo(oa);
        l.CopyTo(ol);
        Mi.TxSize = Tx4x4;
        bestRate = bestRateY = int.MaxValue;
        bestDist = long.MaxValue;
        for (int mode = DcPred; mode <= TmPred; mode++)
        {
            int rateY = 0;
            long dist = 0;
            if ((Sf.IntraYModeMask[Tx4x4] & 1 << mode) == 0) continue;
            if ((Sf.ModeSearchSkipFlags & Vp9SpeedFeatures.FlagSkipIntraDirMismatch) != 0 && ConditionalSkipIntra(mode, bestMode)) continue;
            oa.CopyTo(ta);
            ol.CopyTo(tl);
            bool worse = false;
            for (int y = 0; y < high && !worse; y++)
                for (int x = 0; x < wide; x++)
                {
                    int block = (row + y) * 2 + col + x, d = d0 + 4 * (x + y * dst.Stride);
                    Mi.Bmi[block].Mode = mode;
                    PredictIntra(0, Block8x8, Tx4x4, mode, SkipEncode ? src : dst, row + y, col + x);
                    var diff = p.SrcDiff.AsSpan(4 * ((block >> 1) * 8 + (block & 1)));
                    Dsp.Subtract(4, 4, diff, 8, src.Buf, s0 + 4 * (x + y * src.Stride), src.Stride, dst.Buf, d, dst.Stride);
                    int type = TxType(0, Tx4x4, block);
                    var so = Vp9Scan.Get(Tx4x4, type);
                    Span<int> coeff = p.Coeff(16 * block, 16), dq = p.DQCoeff(16 * block, 16);
                    Forward(Tx4x4, type, diff, 8, coeff);
                    p.Eob(block) = (ushort)p.Q.QuantizeB(coeff, p.QCoeff(16 * block, 16), dq, so, false, Dsp.High);
                    rateY += CostCoeffs(0, block, Tx4x4, ta[x] + tl[y], so);
                    ta[x] = tl[y] = p.Eob(block) > 0 ? (byte)1 : (byte)0;
                    if (!Lossless) dist += BlockError(coeff, dq, out _) >> 2;
                    if (RdCostOf(rateY, dist) >= best)
                    {
                        worse = true;
                        break;
                    }
                    if (p.Eob(block) != 0) Dsp.InverseAdd(Lossless ? 4 : Tx4x4, type, dst.Buf, d, dst.Stride, p.Store, p.DQCoeffAt + 16 * block, p.Eob(block));
                }
            if (worse) continue;
            int rate = modeCosts[mode] + rateY;
            long rd = RdCostOf(rate, dist);
            if (rd >= best) continue;
            (bestRate, bestRateY, bestDist, best, bestMode) = (rate, rateY, dist, rd, mode);
            ta[..wide].CopyTo(a);
            tl[..high].CopyTo(l);
            for (int y = 0; y < 4 * high; y++) dst.Buf.AsSpan(d0 + y * dst.Stride << z, 4 * wide << z).CopyTo(_bestDst4.AsSpan(8 * y << z));
        }
        if (best >= thresh || SkipEncode) return best;
        for (int y = 0; y < 4 * high; y++) _bestDst4.AsSpan(8 * y << z, 4 * wide << z).CopyTo(dst.Buf.AsSpan(d0 + y * dst.Stride << z));
        return best;
    }

    /// <summary>rd_pick_intra_sub_8x8_y_mode.</summary>
    private long PickIntraSub8x8(ref int rate, ref int rateY, ref long distortion, long bestRd)
    {
        int bsize = Mi.SbType, wide = Num4x4BlocksWideLookup[bsize], high = Num4x4BlocksHighLookup[bsize], cost = 0, costY = 0;
        long totalDist = 0, totalRd = 0;
        for (int y = 0; y < 2; y += high)
            for (int x = 0; x < 2; x += wide)
            {
                int mode = DcPred, i = y * 2 + x;
                ReadOnlySpan<int> costs = Cm.FrameType == KeyFrame ? _yModeCosts.AsSpan((AboveBlockMode(Mi, i) * 10 + LeftBlockMode(Mi, i)) * 10, 10) : _mbModeCost;
                long rd = PickIntra4x4(y, x, ref mode, costs, out int r, out int ry, out long d, bsize, bestRd - totalRd);
                if (rd >= bestRd - totalRd) return long.MaxValue;
                totalRd += rd;
                cost += r;
                totalDist += d;
                costY += ry;
                for (int j = 0; j < high; j++)
                    for (int k = 0; k < wide; k++)
                        if (j == 0 || k == 0) Mi.Bmi[i + 2 * j + k].Mode = mode;
                if (totalRd >= bestRd) return long.MaxValue;
            }
        rate = cost;
        rateY = costY;
        distortion = totalDist;
        Mi.Mode = Mi.Bmi[3].Mode;
        return RdCostOf(cost, totalDist);
    }

    /// <summary>rd_pick_intra_sby_mode.</summary>
    private long PickIntraLuma(ref int rate, ref int rateTokens, ref long distortion, ref bool skippable, int bsize, long best)
    {
        int selected = DcPred, bestTx = Tx4x4;
        var costs = _yModeCosts.AsSpan((AboveBlockMode(Mi, 0) * 10 + LeftBlockMode(Mi, 0)) * 10, 10);
        SkipTxfm = default;
        for (int mode = DcPred; mode <= TmPred; mode++)
        {
            if (Sf.UseNonrdPickMode)
            {
                if (ConditionalSkipIntra(mode, selected)) continue;
                if (skippable) break;
            }
            Mi.Mode = mode;
            var s = RdLuma(bsize, best);
            if (s.Rate == int.MaxValue) continue;
            int r = s.Rate + costs[mode];
            long rd = RdCostOf(r, s.Dist);
            if (rd >= best) continue;
            (selected, best, bestTx) = (mode, rd, Mi.TxSize);
            (rate, rateTokens, distortion, skippable) = (r, s.Rate, s.Dist, s.Skippable);
        }
        Mi.Mode = selected;
        Mi.TxSize = bestTx;
        return best;
    }

    /// <summary>super_block_uvrd.</summary>
    private bool RdChroma(out RdStats stats, int bsize, long bestRd)
    {
        int tx = Planes[1].UvTxSize(Mi);
        bool valid = bestRd >= 0;
        if (Mi.IsInter && valid)
        {
            SubtractPlane(bsize, 1);
            SubtractPlane(bsize, 2);
        }
        stats = new RdStats { Skippable = true };
        for (int plane = 1; plane < 3; plane++)
        {
            RdPlane(bestRd, plane, bsize, tx, out var s);
            if (s.Rate == int.MaxValue)
            {
                valid = false;
                break;
            }
            stats.Rate += s.Rate;
            stats.Dist += s.Dist;
            stats.Sse += s.Sse;
            stats.Skippable &= s.Skippable;
        }
        if (!valid) stats = RdStats.Invalid;
        return valid;
    }

    private int UvModeCost(int mode) => _uvModeCost[((Cm.FrameType == KeyFrame ? 0 : 10) + Mi.Mode) * 10 + mode];

    /// <summary>choose_intra_uv_mode: rd_pick_intra_sbuv_mode, or rd_sbuv_dcpred when just one mode is tried.</summary>
    private long PickIntraChroma(ModeContext ctx, ref int rate, ref RdStats tokens, int bsize, int maxTx)
    {
        bsize = Math.Max(bsize, Block8x8);
        if (Sf.UseUvIntraRdEstimate)
        {
            SkipTxfm = default;
            Mi.UvMode = DcPred;
            RdChroma(out tokens, bsize, long.MaxValue);
            rate = tokens.Rate + UvModeCost(DcPred);
            return RdCostOf(rate, tokens.Dist);
        }
        return PickIntraChromaFull(ctx, ref rate, ref tokens, bsize, maxTx);
    }

    private long PickIntraChromaFull(ModeContext ctx, ref int rate, ref RdStats tokens, int bsize, int maxTx)
    {
        SkipTxfm = default;
        long best = long.MaxValue;
        int selected = DcPred;
        for (int mode = DcPred; mode <= TmPred; mode++)
        {
            if ((Sf.IntraUvModeMask[maxTx] & 1 << mode) == 0) continue;
            Mi.UvMode = mode;
            if (!RdChroma(out var s, bsize, best)) continue;
            int r = s.Rate + UvModeCost(mode);
            long rd = RdCostOf(r, s.Dist);
            if (rd >= best) continue;
            (selected, best, rate, tokens) = (mode, rd, r, s);
            if (!SelectTxSize) SwapBlockBuffers(ctx, 2, 0, 1, 3);
        }
        Mi.UvMode = selected;
        return best;
    }
}
