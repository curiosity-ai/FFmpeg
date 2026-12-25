// Port of the partition searches of libvpx vp9/encoder/vp9_encodeframe.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.CompilerServices;
using static FFmpeg.Codec.LibVpx.Vp9Const;
using static FFmpeg.Codec.LibVpx.Vp9EncTables;

namespace FFmpeg.Codec.LibVpx;

/// <summary>How superblocks are divided: with the rate and distortion of each way, or from cheaper estimates.</summary>
internal sealed partial class Vp9BlockCoder
{
    /// <summary>The entropy and partition contexts of a block.</summary>
    [InlineArray(16 * 3)]
    private struct Contexts48 { private byte _0; }
    [InlineArray(8)]
    private struct Contexts8 { private byte _0; }

    private struct SavedContexts
    {
        public Contexts48 Above, Left;
        public Contexts8 AbovePartition, LeftPartition;
    }

    /// <summary>save_context.</summary>
    private void SaveContext(out SavedContexts s, int miRow, int miCol, int bsize)
    {
        s = default;
        int w = Num4x4BlocksWideLookup[bsize], h = Num4x4BlocksHighLookup[bsize];
        for (int i = 0; i < 3; i++)
        {
            var p = Planes[i];
            p.AboveBase.AsSpan(miCol * 2 >> p.SubX, w >> p.SubX).CopyTo(((Span<byte>)s.Above)[(16 * i)..]);
            p.LeftBase.AsSpan((miRow & 7) * 2 >> p.SubY, h >> p.SubY).CopyTo(((Span<byte>)s.Left)[(16 * i)..]);
        }
        Cm.AboveSegContext.AsSpan(miCol, Num8x8BlocksWideLookup[bsize]).CopyTo(s.AbovePartition);
        LeftSegContext.AsSpan(miRow & 7, Num8x8BlocksHighLookup[bsize]).CopyTo(s.LeftPartition);
    }

    /// <summary>restore_context.</summary>
    private void RestoreContext(in SavedContexts s, int miRow, int miCol, int bsize)
    {
        int w = Num4x4BlocksWideLookup[bsize], h = Num4x4BlocksHighLookup[bsize];
        for (int i = 0; i < 3; i++)
        {
            var p = Planes[i];
            ((ReadOnlySpan<byte>)s.Above).Slice(16 * i, w >> p.SubX).CopyTo(p.AboveBase.AsSpan(miCol * 2 >> p.SubX));
            ((ReadOnlySpan<byte>)s.Left).Slice(16 * i, h >> p.SubY).CopyTo(p.LeftBase.AsSpan((miRow & 7) * 2 >> p.SubY));
        }
        ((ReadOnlySpan<byte>)s.AbovePartition)[..Num8x8BlocksWideLookup[bsize]].CopyTo(Cm.AboveSegContext.AsSpan(miCol));
        ((ReadOnlySpan<byte>)s.LeftPartition)[..Num8x8BlocksHighLookup[bsize]].CopyTo(LeftSegContext.AsSpan(miRow & 7));
    }

    /// <summary>vp9_rd_cost_update.</summary>
    private void Update(int mult, ref RdCost c)
    {
        if (c.Rate == int.MaxValue || c.Dist == long.MaxValue)
        {
            c = RdCost.Invalid;
            return;
        }
        long rate = Math.Abs((long)c.Rate) * mult + 256 >> 9, dist = Math.Abs(c.Dist) << RdDiv;
        c.Cost = c.Rate >= 0 ? c.Dist >= 0 ? rate + dist : rate - dist : c.Dist >= 0 ? dist - rate : -(rate + dist);
    }

    // --- one block ---

    /// <summary>rd_pick_sb_modes: the best way to code a block of a given size.</summary>
    private void RdPickModes(in TileInfo tile, int miRow, int miCol, ref RdCost cost, int bsize, ModeContext ctx, int rateLimit = int.MaxValue, long distLimit = long.MaxValue)
    {
        var aq = Cpi.Oxcf.AqMode;
        long best = long.MaxValue;
        UseLp32x32Fdct = true;
        SetOffsets(tile, miRow, miCol, bsize);
        Mi.SbType = bsize;
        for (int i = 0; i < 3; i++) Planes[i].Use(ctx.Coefs[i]);
        ctx.IsCoded = ctx.Skippable = false;
        ctx.PredPixelReady = 0;
        SkipRecode = false;
        Mi.Skip = 0;
        SourceVariance = PerPixelVariance(Planes[0].Src, bsize);
        int rdmult = RdMult;
        BlockTxDomain = Sf.AllowTxfmDomainDistortion;
        LogBlockSrcVar = 0;
        if (Sf.TxDomainThresh > 0 || Sf.TrellisThresh > 0)
        {
            LogBlockSrcVar = LogBlockVariance(bsize);
            BlockTxDomain &= LogBlockSrcVar >= Sf.TxDomainThresh;
        }
        SetSegmentIndex(miRow, miCol, bsize);
        // set_segment_rdmult
        InitPlaneQuantizers();
        if (aq == AqMode.None)
        {
            if (Sf.EnableTplModel) RdMult = CbRdMult;
        }
        else if (aq != AqMode.CyclicRefresh) RdMult = Cpi.ComputeRdMult(Cm.BaseQIndex + Cm.YDcDeltaQ);
        else if (Boosted(GetSegmentId(ActiveSegmentMap, bsize, miRow, miCol))) RdMult = Cpi.Cyclic!.RdMult;
        if (Cpi.Oxcf.Tuning == VpxTuning.Ssim) RdMult = SsimRdMult(bsize, miRow, miCol, RdMult);
        if (rateLimit < int.MaxValue && distLimit < long.MaxValue)
        {
            var limit = new RdCost { Rate = rateLimit, Dist = distLimit };
            Update(RdMult, ref limit);
            best = limit.Cost;
        }
        if (Cm.IntraOnlyFrame) RdPickIntraMode(ref cost, bsize, ctx, best);
        else if (bsize < Block8x8) RdPickInterModeSub8x8(miRow, miCol, ref cost, bsize, ctx, best);
        else if (Cm.Seg.Active(Mi.SegmentId, SegSkip)) RdPickInterModeSkip(ref cost, bsize, ctx, best);
        else RdPickInterMode(miRow, miCol, ref cost, bsize, ctx, best);
        if (cost.Rate != int.MaxValue && aq == AqMode.Complexity && bsize >= Block16x16
            && (Cm.FrameType == KeyFrame || Cpi.RefreshAltRefFrame || (Cpi.RefreshGoldenFrame && !Cpi.Rc.IsSrcFrameAltRef))) Cpi.SelectComplexitySegment(bsize, miRow, miCol, cost.Rate);
        cost.Cost = cost.Rate == int.MaxValue || cost.Dist == long.MaxValue ? long.MaxValue : RdCostOf(cost.Rate, cost.Dist);
        RdMult = rdmult;
        (ctx.Rate, ctx.Dist) = (cost.Rate, cost.Dist);
    }

    // --- a partition that is already known ---

    /// <summary>rd_use_partition.</summary>
    private void RdUsePartition(in TileInfo tile, int miRow, int miCol, int bsize, ref int rate, ref long dist, bool recon, PartitionTree tree)
    {
        if (miRow >= Cm.MiRows || miCol >= Cm.MiCols) return;
        int grid = GridIndex(miRow, miCol), step = Num8x8BlocksWideLookup[bsize], half = step >> 1, type = Grid[grid]!.SbType, partition = (int)PartitionLookup[BWidthLog2Lookup[bsize] * BlockSizes + type],
            sub = SubsizeLookup[partition * BlockSizes + bsize];
        RdCost last = RdCost.Invalid, none = RdCost.Invalid, chosen = RdCost.Invalid;
        var ctx = tree.None;
        tree.Partitioning = partition;
        SaveContext(out var saved, miRow, miCol, bsize);
        if (bsize == Block16x16 && Cpi.Oxcf.AqMode != AqMode.None)
        {
            SetOffsets(tile, miRow, miCol, bsize);
            MbEnergy = BlockEnergy(bsize);
        }
        bool adjust = Sf.PartitionSearchType == PartitionSearchType.Search && Sf.AdjustPartitioningFromLastFrame;
        if (adjust)
        {
            bool splitsBelow = partition == PartitionSplit && sub > Block8x8;
            if (splitsBelow)
                for (int i = 0; i < 4; i++)
                    if (Grid[grid + (i >> 1) * half * Cm.MiStride + (i & 1) * half] is { } m && m.SbType >= sub - 3) splitsBelow = false;
            if (partition != PartitionNone && !splitsBelow && miRow + half < Cm.MiRows && miCol + half < Cm.MiCols)
            {
                tree.Partitioning = PartitionNone;
                RdPickModes(tile, miRow, miCol, ref none, bsize, ctx);
                if (none.Rate < int.MaxValue)
                {
                    none.Rate += PartitionCost(PartitionContext(miRow, miCol, bsize), PartitionNone);
                    none.Cost = RdCostOf(none.Rate, none.Dist);
                }
                RestoreContext(saved, miRow, miCol, bsize);
                Grid[grid]!.SbType = type;
                tree.Partitioning = partition;
            }
        }
        switch (partition)
        {
            case PartitionNone:
                RdPickModes(tile, miRow, miCol, ref last, bsize, ctx);
                break;
            case PartitionHorz or PartitionVert:
                bool horz = partition == PartitionHorz;
                var pair = horz ? tree.Horizontal : tree.Vertical;
                pair[0].SkipRefFrameMask = 0;
                RdPickModes(tile, miRow, miCol, ref last, sub, pair[0]);
                if (last.Rate == int.MaxValue || (horz ? miRow + half >= Cm.MiRows : miCol + half >= Cm.MiCols)) break;
                var second = default(RdCost);
                UpdateState(pair[0], miRow, miCol, sub, false);
                EncodeBlock(false, miRow, miCol, sub, pair[0]);
                pair[^1].SkipRefFrameMask = 0;
                RdPickModes(tile, horz ? miRow + half : miRow, horz ? miCol : miCol + half, ref second, sub, pair[^1]);
                if (second.Rate == int.MaxValue || second.Dist == long.MaxValue) last = RdCost.Invalid;
                else (last.Rate, last.Dist, last.Cost) = (last.Rate + second.Rate, last.Dist + second.Dist, last.Cost + second.Cost);
                break;
            default:
                if (bsize == Block8x8)
                {
                    RdPickModes(tile, miRow, miCol, ref last, sub, tree.LeafSplit!);
                    break;
                }
                last = default;
                for (int i = 0; i < 4; i++)
                {
                    int r = miRow + (i >> 1) * half, c = miCol + (i & 1) * half, partRate = 0;
                    long partDist = 0;
                    if (r >= Cm.MiRows || c >= Cm.MiCols) continue;
                    RdUsePartition(tile, r, c, sub, ref partRate, ref partDist, i != 3, tree.Split[i]);
                    if (partRate == int.MaxValue || partDist == long.MaxValue)
                    {
                        last = RdCost.Invalid;
                        break;
                    }
                    last.Rate += partRate;
                    last.Dist += partDist;
                }
                break;
        }
        int pl = PartitionContext(miRow, miCol, bsize);
        if (last.Rate < int.MaxValue)
        {
            last.Rate += PartitionCost(pl, partition);
            last.Cost = RdCostOf(last.Rate, last.Dist);
        }
        if (adjust && partition != PartitionSplit && bsize > Block8x8 && (miRow + step < Cm.MiRows || miRow + half == Cm.MiRows) && (miCol + step < Cm.MiCols || miCol + half == Cm.MiCols))
        {
            int quarter = bsize - 3;
            chosen = default(RdCost) with { Cost = long.MaxValue };
            RestoreContext(saved, miRow, miCol, bsize);
            tree.Partitioning = PartitionSplit;
            for (int i = 0; i < 4; i++)
            {
                int r = miRow + (i >> 1) * half, c = miCol + (i & 1) * half;
                if (r >= Cm.MiRows || c >= Cm.MiCols) continue;
                var part = default(RdCost);
                SaveContext(out saved, miRow, miCol, bsize);
                tree.Split[i].Partitioning = PartitionNone;
                RdPickModes(tile, r, c, ref part, quarter, tree.Split[i].None);
                RestoreContext(saved, miRow, miCol, bsize);
                if (part.Rate == int.MaxValue || part.Dist == long.MaxValue)
                {
                    chosen = RdCost.Invalid;
                    break;
                }
                chosen.Rate += part.Rate;
                chosen.Dist += part.Dist;
                if (i != 3) EncodeSb(tile, r, c, false, quarter, tree.Split[i], false);
                chosen.Rate += PartitionCost(PartitionContext(r, c, quarter), PartitionNone);
            }
            if (chosen.Rate < int.MaxValue)
            {
                chosen.Rate += PartitionCost(PartitionContext(miRow, miCol, bsize), PartitionSplit);
                chosen.Cost = RdCostOf(chosen.Rate, chosen.Dist);
            }
        }
        if (last.Cost < chosen.Cost)
        {
            Grid[grid]!.SbType = bsize;
            tree.Partitioning = partition;
            chosen = last;
        }
        if (none.Cost < chosen.Cost)
        {
            tree.Partitioning = PartitionNone;
            chosen = none;
        }
        RestoreContext(saved, miRow, miCol, bsize);
        if (recon) EncodeSb(tile, miRow, miCol, bsize == Block64x64, bsize, tree, false);
        (rate, dist) = (chosen.Rate, chosen.Dist);
    }

    /// <summary>find_partition_size: the largest size not above the given one that fits.</summary>
    private static int FittingSize(int bsize, int rowsLeft, int colsLeft)
    {
        if (rowsLeft <= 0 || colsLeft <= 0) return Math.Min(bsize, Block8x8);
        while (bsize > 0 && (Num8x8BlocksHighLookup[bsize] > rowsLeft || Num8x8BlocksWideLookup[bsize] > colsLeft)) bsize -= 3;
        return bsize;
    }

    private void SetSquare(int row, int col, int bsize)
    {
        int i = GridIndex(row, col);
        Grid[i] = Cm.MiPool[i];
        Cm.MiPool[i].SbType = bsize;
    }

    /// <summary>set_fixed_partitioning and set_partial_b64x64_partition.</summary>
    private void SetFixedPartitioning(in TileInfo tile, int miRow, int miCol, int bsize)
    {
        int rows = tile.MiRowEnd - miRow, cols = tile.MiColEnd - miCol, bh = Num8x8BlocksHighLookup[bsize];
        bool full = rows >= 8 && cols >= 8;
        for (int r = 0; r < 8; r += bh)
            for (int c = 0, bw = Num8x8BlocksWideLookup[bsize]; c < 8; c += bw)
            {
                int size = full ? bsize : FittingSize(bsize, rows - r, cols - c);
                SetSquare(miRow + r, miCol + c, size);
                // blocks outside keep the step of the last one, as find_partition_size leaves it alone for them
                if (full || rows - r <= 0 || cols - c <= 0) continue;
                (bw, bh) = (Num8x8BlocksWideLookup[size], Num8x8BlocksHighLookup[size]);
            }
    }

    // --- the full search ---

    private static ReadOnlySpan<byte> MinPartition => [0, 0, 0, 0, 0, 0, Block8x8, Block8x8, Block8x8, Block16x16, Block16x16, Block16x16, Block16x16];
    private static ReadOnlySpan<byte> MaxPartition =>
        [Block8x8, Block16x16, Block16x16, Block16x16, Block32x32, Block32x32, Block32x32, Block64x64, Block64x64, Block64x64, Block64x64, Block64x64, Block64x64];
    private static ReadOnlySpan<byte> NextSquare => [0, 0, 0, 3, 3, 3, 6, 6, 6, 9, 9, 9, 12];

    /// <summary>get_sb_partition_size_range.</summary>
    private void WidenRange(ModeInfo?[] grid, int pos, int w, int h, int missing, ref int min, ref int max)
    {
        for (int y = 0; y < h; y++)
            foreach (var m in grid.AsSpan(pos + y * Cm.MiStride, w))
            {
                int size = m?.SbType ?? missing;
                min = Math.Min(min, size);
                max = Math.Max(max, size);
            }
    }

    /// <summary>rd_auto_partition_range: limits the search to the sizes that occur nearby.</summary>
    private void SetPartitionRange(in TileInfo tile, int miRow, int miCol)
    {
        int min = Block4x4, max = Block64x64;
        bool key = Cm.FrameType == KeyFrame;
        if (LeftMi != null || AboveMi != null || !key)
        {
            (min, max) = (Block64x64, Block4x4);
            if (!key) WidenRange(Cm.PrevMiGrid, GridPos, 8, 8, 0, ref min, ref max);
            if (LeftMi != null) WidenRange(Grid, GridPos - 8, 8, 8, 0, ref min, ref max);
            if (AboveMi != null) WidenRange(Grid, GridPos - 8 * Cm.MiStride, 8, 8, 0, ref min, ref max);
            if (Sf.AutoMinMaxPartitionSize == AutoMinMaxMode.RelaxedNeighbours) (min, max) = (MinPartition[min], MaxPartition[max]);
        }
        max = FittingSize(max, tile.MiRowEnd - miRow, tile.MiColEnd - miCol);
        min = Cpi.ActiveEdge(miRow, miCol) ? Block4x4 : Math.Min(Sf.RdAutoPartitionMinLimit, Math.Min(min, max));
        if (Sf.UseSquarePartitionOnly && NextSquare[max] < min) min = NextSquare[max];
        (MinPartitionSize, MaxPartitionSize) = (min, max);
    }

    /// <summary>set_partition_range.</summary>
    private void NeighbourRange(int bsize, out int min, out int max)
    {
        int w = Num8x8BlocksWideLookup[bsize], h = Num8x8BlocksHighLookup[bsize];
        (min, max) = (Block64x64, Block4x4);
        WidenRange(Cm.PrevMiGrid, GridPos, w, h, bsize, ref min, ref max);
        if (LeftMi != null) WidenRange(Grid, GridPos - 1, 1, h, bsize, ref min, ref max);
        if (AboveMi != null) WidenRange(Grid, GridPos - Cm.MiStride, w, 1, bsize, ref min, ref max);
        if (min == max) (min, max) = (MinPartition[min], MaxPartition[max]);
    }

    /// <summary>get_rdmult_delta: blocks later frames depend on are worth more bits.</summary>
    private int TplRdMult(int miRow, int miCol, int original)
    {
        var gop = Cpi.TwoPass.GfGroup;
        if (gop.Index >= TplModel.MaxGopSize) return original;
        var frame = Cpi.Tpl.Stats[gop.Index];
        if (!frame.IsValid || gop.LayerDepth[gop.Index] > 1) return original;
        long intra = 0, dependent = 0;
        for (int r = miRow; r < Math.Min(miRow + 8, Cm.MiRows); r++)
            for (int c = miCol; c < Math.Min(miCol + 8, Cm.MiCols); c++)
            {
                ref var s = ref frame.Blocks[r * frame.Stride + c];
                intra += s.IntraCost;
                dependent += s.McDepCost;
            }
        double rk = (double)intra / dependent;
        int dr = Cpi.AdaptiveRdMult(Cpi.Rd.R0 / rk);
        dr = Math.Min(dr, original * 3 / 2);
        return Math.Max(1, Math.Max(dr, original * 1 / 2));
    }

    /// <summary>rd_pick_partition.</summary>
    private bool RdPickPartition(in TileInfo tile, int miRow, int miCol, int bsize, ref RdCost result, RdCost best, PartitionTree tree)
    {
        var ctx = tree.None;
        int half = Num8x8BlocksWideLookup[bsize] / 2, pl = PartitionContext(miRow, miCol, bsize), min = MinPartitionSize, max = MaxPartitionSize, mult = CbRdMult;
        bool forceHorz = miRow + half >= Cm.MiRows, forceVert = miCol + half >= Cm.MiCols, split = true, rect = true, mustSplit = false, encode = false, intra = Cm.IntraOnlyFrame;
        int sx = Planes[1].SubX, sy = Planes[1].SubY;
        bool none = !forceHorz && !forceVert, horz = !forceVert && sy <= sx, vert = !forceHorz && sx <= sy;
        long breakoutDist = Sf.BreakoutDist >> (8 - (BWidthLog2Lookup[bsize] + BHeightLog2Lookup[bsize]));
        int breakoutRate = Sf.BreakoutRate * NumPelsLog2Lookup[bsize];
        Quad<int> refsUsed = default;
        RdCost cost = default, sum = default;
        SetOffsets(tile, miRow, miCol, bsize);
        if (Cpi.Oxcf.Tuning == VpxTuning.Ssim) mult = SsimRdMult(bsize, miRow, miCol, mult);
        Update(mult, ref best);
        if (bsize == Block16x16 && Cpi.Oxcf.AqMode != AqMode.None) MbEnergy = BlockEnergy(bsize);
        if (Sf.CbPartitionSearch && bsize == Block16x16)
        {
            bool control = ((tree.Index is 0 or 3 ? 1 : 0) + Cm.CurrentVideoFrame & 1) != 0;
            if (control && bsize > min && bsize < max) NeighbourRange(bsize, out min, out max);
        }
        if (bsize >= Block16x16)
        {
            SubBlockEnergy(miRow, miCol, bsize, out int low, out int high);
            mustSplit = low < -3 && high - low > 2;
        }
        if (Sf.AutoMinMaxPartitionSize != AutoMinMaxMode.NotInUse)
        {
            bool inside = bsize <= max && bsize > min;
            none &= bsize <= max;
            horz &= inside || forceHorz;
            vert &= inside || forceVert;
            split &= bsize > min;
        }
        if (Sf.UseSquarePartitionOnly && (bsize > Sf.UseSquareOnlyThreshHigh || bsize < Sf.UseSquareOnlyThreshLow))
        {
            // C passes the row for both edges
            if (!Cpi.UseSvc || !Cpi.ActiveHEdge(miRow, half) || Lossless) horz &= forceHorz;
            if (!Cpi.UseSvc || !Cpi.ActiveVEdge(miRow, half) || Lossless) vert &= forceVert;
        }
        SaveContext(out var saved, miRow, miCol, bsize);
        tree.Partitioning = PartitionNone;
        if (Sf.MlVarPruning && !intra)
        {
            if (none && split && miRow + 2 * half <= Cm.MiRows && miCol + 2 * half <= Cm.MiCols) PredictPartitionFromMotion(tree, bsize, miRow, miCol, ref none, ref split);
            else tree.Mv = default;
            foreach (var s in tree.Split) s.Mv = tree.Mv;
        }
        if (none)
        {
            RdPickModes(tile, miRow, miCol, ref cost, bsize, ctx, best.Rate, best.Dist);
            ctx.RdCost = cost.Cost;
            if (cost.Rate != int.MaxValue)
            {
                if (Sf.PruneRefFrameForRectPartitions)
                    for (int i = 0; i < 4; i++) refsUsed[i] |= RefMask(ctx);
                cost.Rate += PartitionCost(pl, PartitionNone);
                Update(mult, ref cost);
                if (cost.Cost < best.Cost)
                {
                    best = cost;
                    encode = true;
                    tree.Partitioning = PartitionNone;
                    if (Sf.MlSearchEarlyTermination && !Lossless && !Cm.Seg.Active(Mi.SegmentId, SegSkip) && ctx.Mic.Mode >= IntraModes && bsize >= Block16x16 && PredictNoSplit(ctx, bsize)) split = rect = false;
                    if ((split || rect) && !Lossless && ctx.Skippable)
                    {
                        if (Sf.MlSearchBreakout && Cm.BaseQIndex >= 100)
                        {
                            if (PredictBreakout(bsize, cost)) split = rect = false;
                        }
                        else if (!Sf.MlSearchEarlyTermination && (best.Dist < breakoutDist >> 2 || (best.Dist < breakoutDist && best.Rate < breakoutRate))) split = rect = false;
                    }
                }
            }
            RestoreContext(saved, miRow, miCol, bsize);
        }
        else
        {
            ctx.PredMv = default;
            ctx.Mic.InterpFilter = EightTap;
        }
        ctx.PredMv = PredMv;
        int predFilter = ctx.Mic.InterpFilter == SwitchableFilters ? EightTap : ctx.Mic.InterpFilter;
        foreach (var s in tree.Split) s.None.RdCost = 0;
        if (split || mustSplit)
        {
            int i = 4, sub = bsize - 3;
            PredMv = ctx.PredMv;
            if (bsize == Block8x8)
            {
                var leaf = tree.LeafSplit!;
                if (Sf.AdaptivePredInterpFilter != 0 && none) leaf.PredInterpFilter = predFilter;
                RdPickModes(tile, miRow, miCol, ref sum, Block4x4, leaf, best.Rate, best.Dist);
                if (sum.Rate == int.MaxValue) sum.Cost = long.MaxValue;
                else if (Sf.PruneRefFrameForRectPartitions)
                    for (int k = 0; k < 4; k++) refsUsed[k] |= RefMask(leaf);
            }
            else
                for (i = 0; i < 4 && (sum.Cost < best.Cost || mustSplit); i++)
                {
                    int r = miRow + (i >> 1) * half, c = miCol + (i & 1) * half;
                    var limit = RdCost.Invalid;
                    if (best.Rate < int.MaxValue && best.Dist < long.MaxValue) (limit.Rate, limit.Dist) = (best.Rate - sum.Rate, best.Dist - sum.Dist);
                    if (r >= Cm.MiRows || c >= Cm.MiCols) continue;
                    var part = tree.Split[i];
                    part.Index = i;
                    if (Sf.PruneRefFrameForRectPartitions) part.None.Rate = int.MaxValue;
                    if (!RdPickPartition(tile, r, c, sub, ref cost, limit, part))
                    {
                        sum.Cost = long.MaxValue;
                        break;
                    }
                    if (Sf.PruneRefFrameForRectPartitions && part.None.Rate != int.MaxValue) refsUsed[i] |= RefMask(part.None);
                    sum.Rate += cost.Rate;
                    sum.Dist += cost.Dist;
                    Update(mult, ref sum);
                }
            if ((sum.Cost < best.Cost || mustSplit) && i == 4)
            {
                sum.Rate += PartitionCost(pl, PartitionSplit);
                Update(mult, ref sum);
                if (sum.Cost < best.Cost || (mustSplit && sum.Dist < best.Dist))
                {
                    best = sum;
                    encode = true;
                    tree.Partitioning = PartitionSplit;
                    if (!Sf.MlSearchEarlyTermination && !Lossless && (best.Dist < breakoutDist >> 2 || (best.Dist < breakoutDist && best.Rate < breakoutRate))) rect = false;
                }
            }
            else if (Sf.LessRectangularCheck && (bsize > Sf.UseSquareOnlyThreshHigh || best.Dist < breakoutDist)) rect &= !none;
            RestoreContext(saved, miRow, miCol, bsize);
        }
        tree.Horizontal[0].SkipRefFrameMask = Unused(refsUsed[0] | refsUsed[1]);
        tree.Horizontal[^1].SkipRefFrameMask = bsize == Block8x8 ? tree.Horizontal[0].SkipRefFrameMask : Unused(refsUsed[2] | refsUsed[3]);
        tree.Vertical[0].SkipRefFrameMask = Unused(refsUsed[0] | refsUsed[2]);
        tree.Vertical[^1].SkipRefFrameMask = bsize == Block8x8 ? tree.Vertical[0].SkipRefFrameMask : Unused(refsUsed[1] | refsUsed[3]);
        if (!intra && !forceHorz && !forceVert && (horz || vert) && bsize > Block8x8) PruneRectangles(bsize, tree, ref horz, ref vert, best.Cost);
        if (horz && (rect || Cpi.ActiveHEdge(miRow, half)))
        {
            if (RdPickRectangle(tile, miRow, miCol, bsize, PartitionHorz, tree, tree.Horizontal, predFilter, none, pl, mult, ref best, ref encode) && Sf.LessRectangularCheck && bsize > Sf.UseSquareOnlyThreshHigh) rect = false;
            RestoreContext(saved, miRow, miCol, bsize);
        }
        if (vert && (rect || Cpi.ActiveVEdge(miCol, half)))
        {
            RdPickRectangle(tile, miRow, miCol, bsize, PartitionVert, tree, tree.Vertical, predFilter, none, pl, mult, ref best, ref encode);
            RestoreContext(saved, miRow, miCol, bsize);
        }
        if (bsize == Block64x64 && best.Cost == long.MaxValue)
        {
            cost = RdCost.Invalid;
            RdPickModes(tile, miRow, miCol, ref cost, bsize, ctx);
            ctx.RdCost = cost.Cost;
            Update(mult, ref cost);
            if (cost.Cost < best.Cost)
            {
                best = cost;
                encode = true;
                tree.Partitioning = PartitionNone;
            }
        }
        result = best;
        if (encode && tree.Index != 3) EncodeSb(tile, miRow, miCol, bsize == Block64x64, bsize, tree, false);
        return encode;
    }

    private static int RefMask(ModeContext c) => 1 << c.Mic.RefFrame[0] | (c.Mic.RefFrame[1] > 0 ? 1 << c.Mic.RefFrame[1] : 0);
    private static int Unused(int used) => used != 0 ? ~used & 0xFF : 0;

    /// <summary>The part of rd_pick_partition for two halves above or beside each other; true when they are the best choice so far.</summary>
    private bool RdPickRectangle(in TileInfo tile, int miRow, int miCol, int bsize, int partition, PartitionTree tree, ModeContext[] halves, int predFilter, bool none, int pl, int mult, ref RdCost best, ref bool encode)
    {
        int modeRate = PartitionCost(pl, partition), sub = SubsizeLookup[partition * BlockSizes + bsize], half = Num8x8BlocksWideLookup[bsize] / 2;
        int row = partition == PartitionHorz ? miRow + half : miRow, col = partition == PartitionHorz ? miCol : miCol + half;
        RdCost sum = default, cost = default;
        PredMv = tree.None.PredMv;
        if (Sf.AdaptivePredInterpFilter != 0 && bsize == Block8x8 && none) halves[0].PredInterpFilter = predFilter;
        RdPickModes(tile, miRow, miCol, ref sum, sub, halves[0], best.Rate - modeRate, best.Dist);
        if (sum.Cost < long.MaxValue)
        {
            sum.Rate += modeRate;
            Update(mult, ref sum);
        }
        if (sum.Cost < best.Cost && row < Cm.MiRows && col < Cm.MiCols && bsize > Block8x8)
        {
            UpdateState(halves[0], miRow, miCol, sub, false);
            EncodeBlock(false, miRow, miCol, sub, halves[0]);
            RdPickModes(tile, row, col, ref cost, sub, halves[1], best.Rate - sum.Rate, best.Dist - sum.Dist);
            if (cost.Rate == int.MaxValue) sum.Cost = long.MaxValue;
            else
            {
                sum.Rate += cost.Rate;
                sum.Dist += cost.Dist;
                Update(mult, ref sum);
            }
        }
        if (sum.Cost >= best.Cost) return false;
        best = sum;
        encode = true;
        tree.Partitioning = partition;
        return true;
    }

    private void ResetFilters(PartitionTree t)
    {
        foreach (var s in t.Split) ResetFilters(s);
        if (t.LeafSplit is not { } leaf) return;
        // only the 8x8 squares; the others keep the value 0 in C
        leaf.PredInterpFilter = t.Horizontal[0].PredInterpFilter = t.Vertical[0].PredInterpFilter = Switchable;
    }

    private static readonly Mv NoPredMv = new(short.MaxValue, short.MaxValue);

    private bool SkippedSegment(int miRow, int miCol) => Cm.Seg.Enabled && Cm.Seg.Active(GetSegmentId(ActiveSegmentMap, Block64x64, miRow, miCol), SegSkip);

    /// <summary>encode_rd_sb_row.</summary>
    private void EncodeRowRd(in TileInfo tile, int miRow)
    {
        Array.Clear(LeftSegContext);
        foreach (var p in Planes) Array.Clear(p.LeftBase);
        for (int miCol = tile.MiColStart; miCol < tile.MiColEnd; miCol += 8)
        {
            int rate = 0, original = Cpi.Rd.RdMult;
            long dist = 0;
            if (Sf.AdaptivePredInterpFilter != 0) ResetFilters(Root);
            for (int i = 0; i < 4; i++) PredMv[i] = NoPredMv;
            Root.Index = 0;
            SourceVariance = uint.MaxValue;
            CbRdMult = original;
            bool skipped = SkippedSegment(miRow, miCol);
            if (Sf.PartitionSearchType == PartitionSearchType.Fixed || skipped)
            {
                SetOffsets(tile, miRow, miCol, Block64x64);
                SetFixedPartitioning(tile, miRow, miCol, skipped ? Block64x64 : Sf.AlwaysThisBlockSize);
                RdUsePartition(tile, miRow, miCol, Block64x64, ref rate, ref dist, true, Root);
            }
            else if (Sf.PartitionSearchType == PartitionSearchType.VarBased && Cm.FrameType != KeyFrame)
            {
                ChoosePartitioning(tile, miRow, miCol);
                RdUsePartition(tile, miRow, miCol, Block64x64, ref rate, ref dist, true, Root);
            }
            else
            {
                if (Cpi.TwoPass.GfGroup.Index > 0 && Sf.EnableTplModel) CbRdMult = TplRdMult(miRow, miCol, original);
                if (Sf.AutoMinMaxPartitionSize != AutoMinMaxMode.NotInUse)
                {
                    SetOffsets(tile, miRow, miCol, Block64x64);
                    SetPartitionRange(tile, miRow, miCol);
                }
                Root.None.RdCost = 0;
                var cost = RdCost.Invalid;
                RdPickPartition(tile, miRow, miCol, Block64x64, ref cost, cost, Root);
            }
        }
    }

    // --- without rate distortion search ---

    /// <summary>set_mode_info_seg_skip.</summary>
    private void SetSkippedMode(int bsize)
    {
        int filter = InterpFilterContext();
        filter = Cm.InterpFilter == Bilinear ? Bilinear : filter == SwitchableFilters ? EightTap : filter;
        (Mi.SbType, Mi.Mode, Mi.Skip, Mi.UvMode, Mi.InterpFilter) = (bsize, ZeroMv, 1, DcPred, filter);
        Mi.TxSize = Math.Min((int)MaxTxsizeLookup[bsize], TxModeToBiggestTxSize[Cm.TxMode]);
        (Mi.RefFrame[0], Mi.RefFrame[1]) = (LastFrame, NoRefFrame);
        Mi.Mv[0] = Mi.Bmi[0].Mv[0] = default;
        Skip = true;
    }

    /// <summary>The search changes the coefficient contexts, which the coding of the block needs as they were.</summary>
    private void PickIntraKeepingContexts(int miRow, int miCol, ref RdCost cost, int bsize, ModeContext ctx)
    {
        int size = Math.Max(bsize, Block8x8);
        SaveContext(out var saved, miRow, miCol, size);
        RdPickIntraMode(ref cost, bsize, ctx, long.MaxValue);
        RestoreContext(saved, miRow, miCol, size);
    }

    /// <summary>nonrd_pick_sb_modes, and the copy of its result into the context that follows every call in C.</summary>
    private void PickModes(in TileInfo tile, int miRow, int miCol, ref RdCost cost, int bsize, ModeContext ctx, bool keep = true)
    {
        SetOffsets(tile, miRow, miCol, bsize);
        SetSegmentIndex(miRow, miCol, bsize);
        SkipRecode = false;
        Mi.SbType = bsize;
        if (Cpi.Oxcf.AqMode == AqMode.CyclicRefresh && Cm.Seg.Enabled && Boosted(Mi.SegmentId)) RdMult = Cpi.Cyclic!.RdMult;
        if (Cm.IntraOnlyFrame)
        {
            if (!Sf.NonrdKeyframe && bsize < Block16x16) PickIntraKeepingContexts(miRow, miCol, ref cost, bsize, ctx);
            else PickIntraMode(ref cost, bsize);
        }
        else if (Cpi.UseSvc && Cpi.Svc.LayerIsKeyFrame)
        {
            if (!Sf.NonrdKeyframe && bsize <= Block8x8) PickIntraKeepingContexts(miRow, miCol, ref cost, bsize, ctx);
            else if (bsize >= Block8x8) PickInterMode(miRow, miCol, ref cost, bsize, ctx);
            else PickInterModeSub8x8(miRow, miCol, ref cost, bsize, ctx);
        }
        else if (Cm.Seg.Active(Mi.SegmentId, SegSkip))
        {
            SetSkippedMode(bsize);
            cost = default;
        }
        else if (bsize < Block8x8) PickInterModeSub8x8(miRow, miCol, ref cost, bsize, ctx);
        else if (Cpi.Rc.HybridIntraSceneChange && !Sf.NonrdKeyframe && bsize <= Block8x8) PickIntraKeepingContexts(miRow, miCol, ref cost, bsize, ctx);
        else PickInterMode(miRow, miCol, ref cost, bsize, ctx);
        ShareModeInfo(miRow, miCol, bsize);
        if (cost.Rate == int.MaxValue) cost = RdCost.Invalid;
        (ctx.Rate, ctx.Dist) = (cost.Rate, cost.Dist);
        if (!keep) return;
        ctx.Mic.CopyFrom(Mi);
        ctx.MiExt.CopyFrom(MiExt);
        ctx.SkipTxfm[0] = SkipTxfm[0];
        ctx.Skip = Skip;
    }

    private void Restore(int miRow, int miCol, int bsize, ModeContext ctx)
    {
        SetModeInfoOffsets(miRow, miCol);
        Mi.CopyFrom(ctx.Mic);
        MiExt.CopyFrom(ctx.MiExt);
        ShareModeInfo(miRow, miCol, bsize);
    }

    /// <summary>fill_mode_info_sb.</summary>
    private void FillModeInfo(int miRow, int miCol, int bsize, PartitionTree tree)
    {
        if (miRow >= Cm.MiRows || miCol >= Cm.MiCols) return;
        int half = Num8x8BlocksWideLookup[bsize] >> 1, sub = SubsizeLookup[tree.Partitioning * BlockSizes + bsize];
        switch (tree.Partitioning)
        {
            case PartitionNone:
                Restore(miRow, miCol, bsize, tree.None);
                break;
            case PartitionVert:
                Restore(miRow, miCol, sub, tree.Vertical[0]);
                if (miCol + half < Cm.MiCols) Restore(miRow, miCol + half, sub, tree.Vertical[1]);
                break;
            case PartitionHorz:
                Restore(miRow, miCol, sub, tree.Horizontal[0]);
                if (miRow + half < Cm.MiRows) Restore(miRow + half, miCol, sub, tree.Horizontal[1]);
                break;
            default:
                for (int i = 0; i < 4; i++) FillModeInfo(miRow + (i >> 1) * half, miCol + (i & 1) * half, sub, tree.Split[i]);
                break;
        }
    }

    /// <summary>pred_pixel_ready_reset.</summary>
    private static void ResetPredPixels(PartitionTree t)
    {
        t.None.PredPixelReady = 0;
        foreach (var c in t.Horizontal) c.PredPixelReady = 0;
        foreach (var c in t.Vertical) c.PredPixelReady = 0;
        foreach (var s in t.Split) ResetPredPixels(s);
    }

    /// <summary>nonrd_pick_partition.</summary>
    private void PickPartition(in TileInfo tile, int miRow, int miCol, int bsize, ref RdCost result, bool recon, long bestRd, PartitionTree tree)
    {
        var ctx = tree.None;
        int half = Num8x8BlocksWideLookup[bsize] / 2, sx = Planes[1].SubX, sy = Planes[1].SubY;
        bool forceHorz = miRow + half >= Cm.MiRows, forceVert = miCol + half >= Cm.MiCols, split = true, rect = Cpi.Oxcf.Speed < 5, ml = Sf.PartitionSearchType == PartitionSearchType.MlBased;
        bool none = !forceHorz && !forceVert, horz = !forceVert && sy <= sx, vert = !forceHorz && sx <= sy;
        RdCost cost = default, sum = default, best = RdCost.Invalid;
        best.Cost = bestRd;
        if (Sf.AutoMinMaxPartitionSize != AutoMinMaxMode.NotInUse)
        {
            bool inside = bsize <= MaxPartitionSize && bsize > MinPartitionSize;
            none &= bsize <= MaxPartitionSize && bsize >= MinPartitionSize;
            horz &= inside || forceHorz;
            vert &= inside || forceVert;
            split &= bsize > MinPartitionSize;
        }
        if (Sf.UseSquarePartitionOnly)
        {
            horz &= forceHorz;
            vert &= forceVert;
        }
        if (ml)
        {
            if (none || split) rect = false;
            if (none && split)
            {
                int p = PredictPartitionFromVariance(bsize, miRow, miCol);
                if (p == PartitionNone) split = false;
                if (p == PartitionSplit) none = false;
            }
        }
        if (!none && !split) rect = true;
        ctx.PredPixelReady = vert || horz || split ? 0 : 1;
        if (none)
        {
            PickModes(tile, miRow, miCol, ref cost, bsize, ctx);
            if (cost.Rate != int.MaxValue)
            {
                cost.Rate += PartitionCost(PartitionContext(miRow, miCol, bsize), PartitionNone);
                cost.Cost = RdCostOf(cost.Rate, cost.Dist);
                if (cost.Cost < best.Cost)
                {
                    best = cost;
                    tree.Partitioning = PartitionNone;
                    if (!ml && !Lossless && cost.Rate < (long)Sf.BreakoutRate * NumPelsLog2Lookup[bsize] && cost.Dist < Sf.BreakoutDist >> (8 - (BWidthLog2Lookup[bsize] + BHeightLog2Lookup[bsize]))) split = rect = false;
                }
            }
        }
        ctx.PredMv = PredMv;
        if (split)
        {
            sum.Rate += PartitionCost(PartitionContext(miRow, miCol, bsize), PartitionSplit);
            sum.Cost = RdCostOf(sum.Rate, sum.Dist);
            for (int i = 0; i < 4 && sum.Cost < best.Cost; i++)
            {
                int r = miRow + (i >> 1) * half, c = miCol + (i & 1) * half;
                if (r >= Cm.MiRows || c >= Cm.MiCols) continue;
                PredMv = ctx.PredMv;
                PickPartition(tile, r, c, bsize - 3, ref cost, false, best.Cost - sum.Cost, tree.Split[i]);
                if (cost.Rate == int.MaxValue) sum = RdCost.Invalid;
                else (sum.Rate, sum.Dist, sum.Cost) = (sum.Rate + cost.Rate, sum.Dist + cost.Dist, sum.Cost + cost.Cost);
            }
            if (sum.Cost < best.Cost)
            {
                best = sum;
                tree.Partitioning = PartitionSplit;
            }
            else if (Sf.LessRectangularCheck) rect &= !none;
        }
        if (horz && rect) PickRectangle(tile, miRow, miCol, bsize, PartitionHorz, tree, tree.Horizontal, ref best);
        if (vert && rect) PickRectangle(tile, miRow, miCol, bsize, PartitionVert, tree, tree.Vertical, ref best);
        result = best;
        if (best.Rate == int.MaxValue)
        {
            result = RdCost.Invalid;
            return;
        }
        FillModeInfo(miRow, miCol, bsize, tree);
        if (best.Dist < long.MaxValue && recon) EncodeSb(tile, miRow, miCol, bsize == Block64x64, bsize, tree, true);
    }

    private void PickRectangle(in TileInfo tile, int miRow, int miCol, int bsize, int partition, PartitionTree tree, ModeContext[] halves, ref RdCost best)
    {
        int half = Num8x8BlocksWideLookup[bsize] / 2, sub = SubsizeLookup[partition * BlockSizes + bsize];
        int row = partition == PartitionHorz ? miRow + half : miRow, col = partition == PartitionHorz ? miCol : miCol + half;
        RdCost sum = default, cost = default;
        PredMv = tree.None.PredMv;
        halves[0].PredPixelReady = 1;
        PickModes(tile, miRow, miCol, ref sum, sub, halves[0]);
        if (sum.Cost < best.Cost && row < Cm.MiRows && col < Cm.MiCols)
        {
            PredMv = tree.None.PredMv;
            halves[1].PredPixelReady = 1;
            PickModes(tile, row, col, ref cost, sub, halves[1]);
            if (cost.Rate == int.MaxValue) sum = RdCost.Invalid;
            else
            {
                sum.Rate += PartitionCost(PartitionContext(miRow, miCol, bsize), partition) + cost.Rate;
                sum.Dist += cost.Dist;
                sum.Cost = RdCostOf(sum.Rate, sum.Dist);
            }
        }
        if (sum.Cost < best.Cost)
        {
            best = sum;
            tree.Partitioning = partition;
        }
        else ResetPredPixels(tree);
    }

    /// <summary>nonrd_select_partition: refines the partition made from variances.</summary>
    private void SelectPartition(in TileInfo tile, int miRow, int miCol, int bsize, PartitionTree tree)
    {
        if (miRow >= Cm.MiRows || miCol >= Cm.MiCols) return;
        // the costs summed up in C are not used
        var cost = RdCost.Invalid;
        int half = Num8x8BlocksWideLookup[bsize] >> 1, sub = Grid[GridIndex(miRow, miCol)]!.SbType, partition = (int)PartitionLookup[BWidthLog2Lookup[bsize] * BlockSizes + sub];
        if (bsize is Block32x32 or Block16x16
            && (bsize == Block16x16 ? partition != PartitionNone : sub == Block32x32 || (partition != PartitionNone && sub >= (Sf.AdaptPartitionSourceSad ? Block8x8 : Block16x16))))
        {
            MaxPartitionSize = bsize;
            MinPartitionSize = bsize == Block32x32 && sub == Block32x32 ? Block16x16 : Block8x8;
            PickPartition(tile, miRow, miCol, bsize, ref cost, false, long.MaxValue, tree);
        }
        else
            switch (partition)
            {
                case PartitionNone:
                    tree.None.PredPixelReady = 1;
                    PickModes(tile, miRow, miCol, ref cost, sub, tree.None);
                    break;
                case PartitionVert or PartitionHorz:
                    var halves = partition == PartitionVert ? tree.Vertical : tree.Horizontal;
                    int row = partition == PartitionHorz ? miRow + half : miRow, col = partition == PartitionHorz ? miCol : miCol + half;
                    halves[0].PredPixelReady = 1;
                    PickModes(tile, miRow, miCol, ref cost, sub, halves[0]);
                    if (row >= Cm.MiRows || col >= Cm.MiCols) break;
                    halves[^1].PredPixelReady = 1;
                    PickModes(tile, row, col, ref cost, sub, halves[^1]);
                    break;
                default:
                    for (int i = 0; i < 4; i++) SelectPartition(tile, miRow + (i >> 1) * half, miCol + (i & 1) * half, bsize - 3, tree.Split[i]);
                    break;
            }
        if (bsize == Block64x64) EncodeSb(tile, miRow, miCol, true, bsize, tree, true);
    }

    /// <summary>nonrd_use_partition: codes with the partition that was made before.</summary>
    private void UsePartition(in TileInfo tile, int miRow, int miCol, int bsize, PartitionTree tree)
    {
        if (miRow >= Cm.MiRows || miCol >= Cm.MiCols) return;
        int half = Num8x8BlocksWideLookup[bsize] >> 1, sub = Grid[GridIndex(miRow, miCol)]!.SbType, partition = (int)PartitionLookup[BWidthLog2Lookup[bsize] * BlockSizes + sub];
        Cm.Counts.Partition[PartitionContext(miRow, miCol, bsize) * 4 + partition]++;
        switch (partition)
        {
            case PartitionNone:
                UseBlock(tile, miRow, miCol, sub, tree.None);
                break;
            case PartitionVert:
                UseBlock(tile, miRow, miCol, sub, tree.Vertical[0]);
                if (miCol + half < Cm.MiCols && bsize > Block8x8) UseBlock(tile, miRow, miCol + half, sub, tree.Vertical[1]);
                break;
            case PartitionHorz:
                UseBlock(tile, miRow, miCol, sub, tree.Horizontal[0]);
                if (miRow + half < Cm.MiRows && bsize > Block8x8) UseBlock(tile, miRow + half, miCol, sub, tree.Horizontal[1]);
                break;
            default:
                if (bsize != Block8x8) for (int i = 0; i < 4; i++) UsePartition(tile, miRow + (i >> 1) * half, miCol + (i & 1) * half, bsize - 3, tree.Split[i]);
                else
                {
                    var cost = RdCost.Invalid;
                    sub = Block4x4;
                    PickModes(tile, miRow, miCol, ref cost, sub, tree.LeafSplit!, false);
                    EncodeBFast(tile, miRow, miCol, true, sub, tree.LeafSplit!);
                }
                break;
        }
        if (partition != PartitionSplit || bsize == Block8x8) UpdatePartitionContext(miRow, miCol, sub, bsize);
    }

    private void UseBlock(in TileInfo tile, int miRow, int miCol, int bsize, ModeContext ctx)
    {
        var cost = RdCost.Invalid;
        ctx.PredPixelReady = 1;
        PickModes(tile, miRow, miCol, ref cost, bsize, ctx);
        EncodeBFast(tile, miRow, miCol, true, bsize, ctx);
    }

    /// <summary>get_estimated_pred: a prediction of the superblock with one vector.</summary>
    private void EstimatePrediction(in TileInfo tile, int miRow, int miCol)
    {
        SetOffsets(tile, miRow, miCol, Block64x64);
        if (Cm.IntraOnlyFrame)
        {
            Array.Fill(EstPred, (byte)128);
            return;
        }
        var p = Planes[0];
        VpxFrame last = RefPicture(LastFrame), golden = RefPicture(GoldenFrame);
        int bsize = Block32x32 + (miCol + 4 < Cm.MiCols ? 2 : 0) + (miRow + 4 < Cm.MiRows ? 1 : 0);
        uint sadGolden = uint.MaxValue;
        if (Cpi.Oxcf.Speed < 8 && golden != last && (Cpi.RefFrameFlags & GoldFlag) != 0) sadGolden = (uint)PlaneSad(p.Src, At(golden, 0, miRow, miCol), bsize);
        Mi.RefFrame[0] = LastFrame;
        if (Cpi.Oxcf.LagInFrames > 0 && Cpi.Oxcf.RcMode == RateControlMode.Vbr && Cpi.Rc.IsSrcFrameAltRef)
        {
            last = RefPicture(AltrefFrame);
            Mi.RefFrame[0] = AltrefFrame;
            sadGolden = uint.MaxValue;
        }
        SetupPre(0, last, miRow, miCol);
        (Mi.RefFrame[1], Mi.SbType, Mi.InterpFilter) = (NoRefFrame, Block64x64, Bilinear);
        Mi.Mv[0] = default;
        uint sad = (uint)IntProMotionEstimation(bsize, default);
        SbUseMvPart = true;
        (SbMvColPart, SbMvRowPart) = (Mi.Mv[0].Col, Mi.Mv[0].Row);
        if (sadGolden < (Sf.ShortCircuitLowTempVar != 0 ? sad * 7 >> 3 : sad))
        {
            SetupPre(0, golden, miRow, miCol);
            Mi.RefFrame[0] = GoldenFrame;
            Mi.Mv[0] = default;
        }
        else PredMv[LastFrame] = Mi.Mv[0];
        p.Dst = new Buf2D(EstPred, 0, 64);
        BuildInterPredictors(Block64x64, 0, 2);
    }

    /// <summary>encode_nonrd_sb_row.</summary>
    private void EncodeRowFast(in TileInfo tile, int miRow)
    {
        ref var rc = ref Cpi.Rc;
        Array.Clear(LeftSegContext);
        foreach (var p in Planes) Array.Clear(p.LeftBase);
        for (int miCol = tile.MiColStart; miCol < tile.MiColEnd; miCol += 8)
        {
            var search = Sf.PartitionSearchType;
            int sb = ((Cm.MiCols + 7) >> 3) * (miRow >> 3) + (miCol >> 3), bsize = Block64x64;
            bool boosted = Cpi.RefreshGoldenFrame || Cpi.RefreshAltRefFrame;
            var cost = default(RdCost);
            if (Cpi.UseSkinDetection) ComputeSkin(miRow, miCol);
            SourceVariance = uint.MaxValue;
            for (int i = 0; i < 4; i++) PredMv[i] = NoPredMv;
            ColorSensitivity0 = ColorSensitivity1 = SbIsSkin = SkipLowSourceSad = LowvarHighSumdiff = ZeroTempSadSource = SbUseMvPart = false;
            ContentStateSb = SbMvColPart = SbMvRowPart = SbPickmodePart = ArfFrameUsage = LastgoldenFrameUsage = 0;
            if (Cpi.ComputeSourceSadOnepass && Sf.UseSourceSad)
            {
                uint sad = AverageSourceSad(miRow, miCol, sb);
                if (Sf.AdaptPartitionSourceSad && Cpi.Oxcf.RcMode == RateControlMode.Vbr && !rc.IsSrcFrameAltRef && sad > Sf.AdaptPartitionThresh && boosted) search = PartitionSearchType.Reference;
            }
            if (Cm.Seg.Enabled)
            {
                bool skipped = SkippedSegment(miRow, miCol);
                if (Cpi.Roi.Enabled && Cpi.Roi.Skip[0] != 0 && rc.FramesSinceKey > Vp9Roi.FramesNoSkippingAfterKey && ContentStateSb > LowSadLowSumdiff)
                {
                    SetModeInfoOffsets(miRow, miCol);
                    for (int y = miRow; y < Math.Min(miRow + 8, Cm.MiRows); y++) Cpi.SegmentationMap.AsSpan(y * Cm.MiCols + miCol, Math.Min(8, Cm.MiCols - miCol)).Clear();
                    SetSegmentIndex(miRow, miCol, Block64x64);
                    skipped = false;
                }
                if (skipped) search = PartitionSearchType.Fixed;
                else if (search == PartitionSearchType.Fixed) bsize = Sf.AlwaysThisBlockSize;
            }
            else if (search == PartitionSearchType.Fixed) bsize = Sf.AlwaysThisBlockSize;
            switch (search)
            {
                case PartitionSearchType.VarBased:
                    ChoosePartitioning(tile, miRow, miCol);
                    UsePartition(tile, miRow, miCol, Block64x64, Root);
                    break;
                case PartitionSearchType.MlBased:
                    EstimatePrediction(tile, miRow, miCol);
                    (MaxPartitionSize, MinPartitionSize, SbPickmodePart) = (Block64x64, Block8x8, 1);
                    PickPartition(tile, miRow, miCol, Block64x64, ref cost, true, long.MaxValue, Root);
                    break;
                case PartitionSearchType.Fixed:
                    SetFixedPartitioning(tile, miRow, miCol, bsize);
                    UsePartition(tile, miRow, miCol, Block64x64, Root);
                    break;
                default:
                    SbPickmodePart = 1;
                    SetOffsets(tile, miRow, miCol, Block64x64);
                    if (Cpi.Oxcf.RcMode == RateControlMode.Vbr && rc.HighSourceSad && Cpi.Oxcf.Speed < 6 && !Cm.IntraOnlyFrame && boosted)
                    {
                        MaxPartitionSize = Cm.Width <= 352 && Cm.Height <= 288 ? Block32x32 : Block64x64;
                        MinPartitionSize = Block8x8;
                        PickPartition(tile, miRow, miCol, Block64x64, ref cost, true, long.MaxValue, Root);
                        break;
                    }
                    ChoosePartitioning(tile, miRow, miCol);
                    if (Cm.IntraOnlyFrame) UsePartition(tile, miRow, miCol, Block64x64, Root);
                    else SelectPartition(tile, miRow, miCol, Block64x64, Root);
                    break;
            }
            if (!rc.IsSrcFrameAltRef && !boosted && rc.AltRefGfGroup && Sf.UseAltrefOnepass)
            {
                if (Cpi.CountArfFrameUsage is { } arf) arf[sb] = (byte)ArfFrameUsage;
                if (Cpi.CountLastgoldenFrameUsage is { } last) last[sb] = (byte)LastgoldenFrameUsage;
            }
        }
    }

    /// <summary>vp9_encode_tile.</summary>
    public void EncodeTile(Vp9TileData tile)
    {
        ForgetVariances();
        TileData = tile;
        Grid = Cm.MiGrid;
        for (int miRow = tile.Tile.MiRowStart, sbRow = 0; miRow < tile.Tile.MiRowEnd; miRow += 8, sbRow++)
        {
            int start = _token = tile.TokenStart(miRow);
            if (Sf.UseNonrdPickMode) EncodeRowFast(tile.Tile, miRow);
            else EncodeRowRd(tile.Tile, miRow);
            tile.TokenRows[sbRow] = (start, _token - start);
        }
    }
}
