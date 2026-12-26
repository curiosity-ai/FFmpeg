// Port of kvazaar src/search.c (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC, project
// contributors). See licences/kvazaar.txt.
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Kvazaar;

internal sealed partial class CtuEncoder
{
    private const double LumaWeight = 0.8, ChromaWeight = 1.5;

    /// <summary>With RD level 0, inter blocks that cost less than this per pixel are not tried as intra blocks.</summary>
    private const int IntraThreshold = 8;

    /// <summary>The working copies by depth of the block, from 64x64 to 4x4.</summary>
    private readonly Lcu[] _workTree;
    private readonly LcuPixels _sourcePixels = new();
    private readonly LcuBorder _top = new(), _left = new();
    /// <summary>Follows the choices of the search, so that costs are about those of the real coder.</summary>
    private Cabac _searchCabac;

    // ---- The working copies ----

    private static void CopyInfo(Lcu from, Lcu to, int x, int y, int size)
    {
        for (int i = 0; i < size; i += 4)
        {
            int at = Lcu.CuOffset + (x >> 2) + (y + i >> 2) * Lcu.CuStride;
            from.Cu.AsSpan(at, size >> 2).CopyTo(to.Cu.AsSpan(at));
        }
    }

    private static void CopyPixels(LcuPixels from, LcuPixels to, int x, int y, int size)
    {
        int luma = x + y * 64, chroma = x / 2 + y / 2 * 32;
        Pixels.Copy(from.Y, luma, 64, to.Y, luma, 64, size, size);
        Pixels.Copy(from.U, chroma, 32, to.U, chroma, 32, size / 2, size / 2);
        Pixels.Copy(from.V, chroma, 32, to.V, chroma, 32, size / 2, size / 2);
    }

    private void CopyUp(int x, int y, int depth)
    {
        int size = 64 >> depth, luma = Tables.ZOrder(x, y), chroma = luma >> 2;
        Lcu from = _workTree[depth + 1], to = _workTree[depth];
        CopyInfo(from, to, x, y, size);
        CopyPixels(from.Rec, to.Rec, x, y, size);
        from.Coeff.Y.AsSpan(luma, size * size).CopyTo(to.Coeff.Y.AsSpan(luma));
        from.Coeff.U.AsSpan(chroma, size * size / 4).CopyTo(to.Coeff.U.AsSpan(chroma));
        from.Coeff.V.AsSpan(chroma, size * size / 4).CopyTo(to.Coeff.V.AsSpan(chroma));
    }

    private void CopyDown(int x, int y, int depth)
    {
        for (int i = depth + 1; i < _workTree.Length; i++)
        {
            CopyInfo(_workTree[depth], _workTree[i], x, y, 64 >> depth);
            CopyPixels(_workTree[depth].Rec, _workTree[i].Rec, x, y, 64 >> depth);
        }
    }

    /// <summary>kvz_lcu_fill_trdepth.</summary>
    private static void FillTransformDepth(Lcu lcu, int x, int y, int depth, int transformDepth)
    {
        int size = 64 >> depth;
        for (int j = 0; j < size; j += 4)
        {
            for (int i = 0; i < size; i += 4) lcu.At((x & 63) + i, (y & 63) + j).TransformDepth = (byte)transformDepth;
        }
    }

    private static void FillInfo(Lcu lcu, int x, int y, int width, int height, in CuInfo cu)
    {
        CuInfo from = cu;
        for (int j = y; j < y + height; j += 4)
        {
            for (int i = x; i < x + width; i += 4)
            {
                ref CuInfo to = ref lcu.At(i, j);
                (to.Type, to.Depth, to.PartMode, to.Qp) = (from.Type, from.Depth, from.PartMode, from.Qp);
                if (from.Type == CuType.Intra) (to.IntraMode, to.IntraModeChroma) = (from.IntraMode, from.IntraModeChroma);
                else
                {
                    (to.Skipped, to.Merged, to.MergeIndex) = (from.Skipped, from.Merged, from.MergeIndex);
                    (to.Mv, to.Ref, to.MvCandidate, to.MvDir) = (from.Mv, from.Ref, from.MvCandidate, from.MvDir);
                }
            }
        }
    }

    private static void FillInter(Lcu lcu, int x, int y, int size)
    {
        PartMode mode = lcu.At(x, y).PartMode;
        for (int i = 0; i < Pu.Count(mode); i++)
        {
            int px = Pu.X(mode, size, x, i), py = Pu.Y(mode, size, y, i);
            ref CuInfo pu = ref lcu.At(px, py);
            pu.Type = CuType.Inter;
            FillInfo(lcu, px, py, Pu.Width(mode, size, i), Pu.Height(mode, size, i), pu);
        }
    }

    /// <summary>Spreads the luma flags of the transform blocks over their area, for deblocking.</summary>
    private static void FillCbf(Lcu lcu, int x, int y, int size, in CuInfo cu)
    {
        int mask = -(size >> cu.TransformDepth - cu.Depth);
        for (int j = y; j < y + size; j += 4)
        {
            for (int i = x; i < x + size; i += 4)
            {
                if ((i & mask) != i || (j & mask) != j) Cbf.Copy(ref lcu.At(i, j).Cbf, lcu.At(i & mask, j & mask).Cbf, 0);
            }
        }
    }

    // ---- Costs ----

    private int LumaSsd(int x, int y, int size, Lcu lcu) =>
        _cfg.Lossless ? 0 : Pixels.Ssd(lcu.Source.Y, y * 64 + x, 64, lcu.Rec.Y, y * 64 + x, 64, size);

    private int ChromaSsd(int x, int y, int size, Lcu lcu)
    {
        int offset = y / 2 * 32 + x / 2;
        return _cfg.Lossless ? 0 : Pixels.Ssd(lcu.Source.U, offset, 32, lcu.Rec.U, offset, 32, size) + Pixels.Ssd(lcu.Source.V, offset, 32, lcu.Rec.V, offset, 32, size);
    }

    /// <summary>cu_zero_coeff_cost: the distortion of the prediction, which is kept one level down.</summary>
    private double PredictionDistortion(int x, int y, int depth)
    {
        int px = x & 63, py = y & 63, size = 64 >> depth, offset = py / 2 * 32 + px / 2;
        Lcu lcu = _workTree[depth];
        double sum = 0.0;
        sum += LumaWeight * Pixels.Ssd(lcu.Source.Y, py * 64 + px, 64, lcu.Rec.Y, py * 64 + px, 64, size);
        sum += ChromaWeight * Pixels.Ssd(lcu.Source.U, offset, 32, lcu.Rec.U, offset, 32, size / 2);
        sum += ChromaWeight * Pixels.Ssd(lcu.Source.V, offset, 32, lcu.Rec.V, offset, 32, size / 2);
        CopyPixels(lcu.Rec, _workTree[depth + 1].Rec, px, py, size);
        return sum;
    }

    private bool CodesTransformSplit(in CuInfo cu, in CuInfo tu, int depth)
    {
        if (depth is < 1 or > 3) return false;
        bool split = cu.Type == CuType.Intra && cu.PartMode == PartMode.SizeNxN && depth == 3;
        int maximum = cu.Type == CuType.Intra ? _cfg.TrDepthIntra : EncoderControl.TrDepthInter;
        return !split && Math.Min(tu.TransformDepth, depth) - tu.Depth < maximum;
    }

    /// <summary>kvz_cu_rd_cost_luma. The position is relative to the CTU.</summary>
    private double LumaRdCost(int x, int y, int depth, in CuInfo cu, in CuInfo parent, Lcu lcu)
    {
        int size = 64 >> depth;
        bool noResidual = cu.Skipped || cu.Type == CuType.Inter && parent.Cbf == 0;
        ref CuInfo tu = ref lcu.At(x, y);
        double treeBits = 0, coeffBits = 0;
        bool split = tu.TransformDepth > depth;
        if (!noResidual && CodesTransformSplit(cu, tu, depth)) _searchCabac.AddBits(Ctx.TransformSplit + depth - 1, split ? 1 : 0, ref treeBits);
        if (split)
        {
            int half = size / 2;
            double sum = 0;
            sum += LumaRdCost(x, y, depth + 1, cu, tu, lcu);
            sum += LumaRdCost(x + half, y, depth + 1, cu, tu, lcu);
            sum += LumaRdCost(x, y + half, depth + 1, cu, tu, lcu);
            sum += LumaRdCost(x + half, y + half, depth + 1, cu, tu, lcu);
            return sum + treeBits * S.Lambda;
        }
        bool u = Cbf.IsSet(tu.Cbf, depth, 1), v = Cbf.IsSet(tu.Cbf, depth, 2), set = Cbf.IsSet(tu.Cbf, depth, 0);
        if (_searchCabac.Update && tu.TransformDepth == tu.Depth && !noResidual)
        {
            _searchCabac.AddBits(Ctx.CbfChroma + depth - tu.Depth, u ? 1 : 0, ref treeBits);
            _searchCabac.AddBits(Ctx.CbfChroma + depth - tu.Depth, v ? 1 : 0, ref treeBits);
        }
        bool isSplit = tu.TransformDepth != tu.Depth;
        if (cu.Type == CuType.Intra || isSplit || u || v) _searchCabac.AddBits(Ctx.CbfLuma + (isSplit ? 0 : 1), set ? 1 : 0, ref treeBits);
        int ssd = LumaSsd(x, y, size, lcu);
        if (!noResidual && set) coeffBits += CoeffCost(lcu.Coeff.Y, Tables.ZOrder(x, y), 6 - depth, 0, ScanFor(cu.Type, cu.IntraMode, depth));
        return ssd * LumaWeight + (treeBits + coeffBits) * S.Lambda;
    }

    /// <summary>kvz_cu_rd_cost_chroma. The position is that of luma, relative to the CTU.</summary>
    private double ChromaRdCost(int x, int y, int depth, in CuInfo cu, in CuInfo parent, Lcu lcu)
    {
        if ((x & 7) != 0 || (y & 7) != 0) return 0;
        ref CuInfo tu = ref lcu.At(x, y);
        bool noResidual = cu.Skipped || cu.Type == CuType.Inter && parent.Cbf == 0;
        bool u = Cbf.IsSet(tu.Cbf, depth, 1), v = Cbf.IsSet(tu.Cbf, depth, 2);
        double treeBits = 0, coeffBits = 0;
        if (depth < 4 && (!_searchCabac.Update || tu.TransformDepth != tu.Depth) && !noResidual)
        {
            int transformDepth = depth - cu.Depth;
            if (transformDepth == 0 || Cbf.IsSet(tu.Cbf, depth - 1, 1)) _searchCabac.AddBits(Ctx.CbfChroma + transformDepth, u ? 1 : 0, ref treeBits);
            if (transformDepth == 0 || Cbf.IsSet(tu.Cbf, depth - 1, 2)) _searchCabac.AddBits(Ctx.CbfChroma + transformDepth, v ? 1 : 0, ref treeBits);
        }
        if (tu.TransformDepth > depth)
        {
            int half = 32 >> depth;
            double sum = 0;
            sum += ChromaRdCost(x, y, depth + 1, cu, tu, lcu);
            sum += ChromaRdCost(x + half, y, depth + 1, cu, tu, lcu);
            sum += ChromaRdCost(x, y + half, depth + 1, cu, tu, lcu);
            sum += ChromaRdCost(x + half, y + half, depth + 1, cu, tu, lcu);
            return sum + treeBits * S.Lambda;
        }
        int log2 = depth < 4 ? 5 - depth : 2;
        int ssd = ChromaSsd(x, y, 1 << log2, lcu);
        if (!noResidual) coeffBits = ChromaCoeffCost(x, y, depth, log2, cu, u, v, coeffBits, lcu);
        return ssd * ChromaWeight + (treeBits + coeffBits) * S.Lambda;
    }

    private double ChromaCoeffCost(int x, int y, int depth, int log2, in CuInfo cu, bool u, bool v, double bits, Lcu lcu)
    {
        if (!u && !v) return bits;
        ScanOrder scan = ScanFor(cu.Type, cu.IntraModeChroma, depth);
        int offset = Tables.ZOrder(x, y) >> 2;
        if (u) bits += CoeffCost(lcu.Coeff.U, offset, log2, 1, scan);
        if (v) bits += CoeffCost(lcu.Coeff.V, offset, log2, 2, scan);
        return bits;
    }

    /// <summary>cu_rd_cost_tr_split_accurate: the cost of a transform tree in the order of the bitstream.</summary>
    private double TreeRdCost(int x, int y, int depth, in CuInfo cu, in CuInfo parent, Lcu lcu)
    {
        int size = 64 >> depth;
        bool noResidual = cu.Skipped || cu.Type == CuType.Inter && parent.Cbf == 0;
        ref CuInfo tu = ref lcu.At(x, y);
        bool set = Cbf.IsSet(tu.Cbf, depth, 0), u = Cbf.IsSet(tu.Cbf, depth, 1), v = Cbf.IsSet(tu.Cbf, depth, 2), split = tu.TransformDepth > depth;
        double treeBits = 0, coeffBits = 0;
        if (depth == cu.Depth && cu.Type == CuType.Inter && (cu.PartMode != PartMode.Size2Nx2N || !cu.Merged))
            _searchCabac.AddBits(Ctx.RootCbf, Cbf.IsSetAny(cu.Cbf, depth) ? 1 : 0, ref treeBits);
        if (!noResidual)
        {
            if (CodesTransformSplit(cu, tu, depth)) _searchCabac.AddBits(Ctx.TransformSplit + depth - 1, split ? 1 : 0, ref treeBits);
            if (tu.Depth == depth || Cbf.IsSet(tu.Cbf, depth - 1, 1)) _searchCabac.AddBits(Ctx.CbfChroma + depth - tu.Depth, u ? 1 : 0, ref treeBits);
            if (tu.Depth == depth || Cbf.IsSet(tu.Cbf, depth - 1, 2)) _searchCabac.AddBits(Ctx.CbfChroma + depth - tu.Depth, v ? 1 : 0, ref treeBits);
        }
        if (split)
        {
            int half = size / 2;
            double sum = 0;
            sum += TreeRdCost(x, y, depth + 1, cu, tu, lcu);
            sum += TreeRdCost(x + half, y, depth + 1, cu, tu, lcu);
            sum += TreeRdCost(x, y + half, depth + 1, cu, tu, lcu);
            sum += TreeRdCost(x + half, y + half, depth + 1, cu, tu, lcu);
            return sum + treeBits * S.Lambda;
        }
        bool isSplit = depth != tu.Depth;
        if ((cu.Type == CuType.Intra || isSplit || u || v) && !noResidual) _searchCabac.AddBits(Ctx.CbfLuma + (isSplit ? 0 : 1), set ? 1 : 0, ref treeBits);
        uint lumaSsd = (uint)LumaSsd(x, y, size, lcu), chromaSsd = 0;
        if (!noResidual && set) coeffBits += CoeffCost(lcu.Coeff.Y, Tables.ZOrder(x, y), 6 - depth, 0, ScanFor(cu.Type, cu.IntraMode, depth));
        if ((x & 7) == 0 && (y & 7) == 0)
        {
            int log2 = depth < 4 ? 5 - depth : 2;
            chromaSsd = (uint)ChromaSsd(x, y, 1 << log2, lcu);
            if (!noResidual) coeffBits = ChromaCoeffCost(x, y, depth, log2, cu, u, v, coeffBits, lcu);
        }
        return lumaSsd * LumaWeight + chromaSsd * ChromaWeight + (treeBits + coeffBits) * S.Lambda;
    }

    /// <summary>calc_mode_bits: bits of the prediction modes of an intra block.</summary>
    private double IntraModeBits(Lcu lcu, in CuInfo cu, int x, int y)
    {
        int px = x & 63, py = y & 63;
        Span<sbyte> predictors = stackalloc sbyte[3];
        GetModePredictors(y, x >= 4 ? NeighbourMode(lcu.At(px - 4, py)) : NoMode, y >= 4 ? NeighbourMode(lcu.At(px, py - 4)) : NoMode, predictors);
        double bits = LumaModeBits(cu.IntraMode, predictors);
        if ((x & 7) == 0 && (y & 7) == 0) bits += ChromaModeBits(cu.IntraModeChroma, cu.IntraMode);
        return bits;
    }

    // ---- The search ----

    private static int SplitContext(Lcu lcu, int x, int y, int depth)
    {
        int px = x & 63, py = y & 63;
        return (x >= 8 && lcu.At(px - 1, py).Depth > depth ? 1 : 0) + (y >= 8 && lcu.At(px, py - 1).Depth > depth ? 1 : 0);
    }

    /// <summary>
    /// Whether a prediction type may be tried at a depth. When a CTU reaches out of the picture, so that splits are not optional, blocks may be
    /// larger than allowed otherwise.
    /// </summary>
    private bool IsAllowed(int x, int y, int depth, int minimum, int maximum)
    {
        int size = 64 >> maximum;
        return depth >= minimum && depth <= maximum || (x & -size) + size > Tile.Width || (y & -size) + size > Tile.Height;
    }

    /// <summary>
    /// search_cu: finds the best way to code a block and leaves it in the working copy of its depth, and of all below. Returns the cost.
    /// </summary>
    private double SearchBlock(int x, int y, int depth)
    {
        // Blocks outside of the picture are not coded.
        if (x >= Tile.Width || y >= Tile.Height) return 0;
        Config cfg = _cfg;
        Lcu lcu = _workTree[depth];
        int size = 64 >> depth, px = x & 63, py = y & 63;
        bool intraSlice = Frame.SliceType == SliceType.I;
        double cost = double.MaxValue;
        Cabac before = _searchCabac;

        int layer = cfg.GopLength != 0 ? cfg.Gop[Frame.GopOffset].Layer - 1 : 0;
        int intraMinimum = cfg.IntraDepthMin[cfg.IntraDepthMin[layer] >= 0 ? layer : 0], intraMaximum = cfg.IntraDepthMax[cfg.IntraDepthMax[layer] >= 0 ? layer : 0];
        int interMinimum = cfg.InterDepthMin[cfg.InterDepthMin[layer] >= 0 ? layer : 0], interMaximum = cfg.InterDepthMax[cfg.InterDepthMax[layer] >= 0 ? layer : 0];

        ref CuInfo cu = ref lcu.At(px, py);
        cu.Depth = (byte)Math.Min(depth, 3);
        cu.TransformDepth = (byte)Math.Max(depth, 1);
        cu.Type = CuType.NotSet;
        cu.PartMode = PartMode.Size2Nx2N;
        cu.Qp = (byte)S.Qp;
        bool inside = x + size <= Tile.Width && y + size <= Tile.Height;
        if (inside)
        {
            double interBits = int.MaxValue, zeroCost = double.MaxValue;
            if (!intraSlice && depth <= 3 && IsAllowed(x, y, depth, interMinimum, interMaximum)) cost = SearchInterModes(x, y, depth, ref interBits);

            bool skipIntra = cfg.RdLevel == 0 && cu.Type != CuType.NotSet && cost / (size * size) < IntraThreshold || cfg.EarlySkip && cu.Skipped;
            if (!skipIntra && IsAllowed(x, y, depth, intraMinimum, intraMaximum) && (!cfg.ForceInter || intraSlice))
            {
                int mode = SearchIntra(x, y, depth, lcu, out double intraCost);
                if (intraCost < cost)
                {
                    cost = intraCost;
                    cu.Type = CuType.Intra;
                    cu.PartMode = depth > 3 ? PartMode.SizeNxN : PartMode.Size2Nx2N;
                    cu.IntraMode = (sbyte)mode;
                    cu.Skipped = cu.Merged = false;
                }
            }

            // The search of the next blocks needs the pixels.
            if (cu.Type == CuType.Intra) CodeIntra(x, y, depth, lcu, ref cu);
            else if (cu.Type == CuType.Inter)
            {
                CodeInter(x, y, depth, lcu, ref cu, ref interBits, ref zeroCost);
                FillInter(lcu, px, py, size);
                FillCbf(lcu, px, py, size, cu);
            }
            if (cu.Type != CuType.NotSet) cost = CostOfCoded(x, y, depth, lcu, ref cu, zeroCost);
        }

        bool canSplit = cu.Type == CuType.NotSet || depth < intraMaximum && (!cfg.ForceInter || intraSlice) || !intraSlice && depth < interMaximum;
        if (!canSplit)
        {
            // SMP and AMP use the copies below.
            if (depth < 4) CopyDown(px, py, depth);
            return cost;
        }

        int half = size / 2;
        double splitCost = 0.0;
        Cabac after = _searchCabac;
        _searchCabac = before;
        _searchCabac.Update = true;
        double splitBits = 0;
        if (depth < 3) _searchCabac.AddBits(Ctx.SplitFlag + SplitContext(lcu, x, y, depth), 1, ref splitBits);
        if (cu.Type == CuType.Intra && depth == 3) _searchCabac.AddBits(Ctx.PartSize, 0, ref splitBits);
        _searchCabac.Update = false;
        splitCost += splitBits * S.Lambda;
        // Smaller blocks are not likely to be better than a skipped one.
        if (cu.Type == CuType.NotSet || Cbf.IsSetAny(cu.Cbf, depth) || !cfg.StopSplitAtZero)
        {
            if (splitCost < cost) splitCost += SearchBlock(x, y, depth + 1);
            if (splitCost < cost) splitCost += SearchBlock(x + half, y, depth + 1);
            if (splitCost < cost) splitCost += SearchBlock(x, y + half, depth + 1);
            if (splitCost < cost) splitCost += SearchBlock(x + half, y + half, depth + 1);
        }
        else splitCost = int.MaxValue;

        // Without a search at this depth, this tries the mode of the first block of the next depth.
        if (cu.Type == CuType.NotSet && depth < 4 && inside && cfg.CombineIntraCus)
        {
            ref CuInfo below = ref _workTree[depth + 1].At(px, py);
            if (below.Type == CuType.Intra && below.Depth == depth + 1)
            {
                Cabac split = _searchCabac;
                _searchCabac = before;
                double bits = 0;
                if (depth < 3) _searchCabac.AddBits(Ctx.SplitFlag + SplitContext(lcu, x, y, depth), 0, ref bits);
                (cu.IntraMode, cu.IntraModeChroma, cu.Type, cu.PartMode) = (below.IntraMode, below.IntraModeChroma, CuType.Intra, PartMode.Size2Nx2N);
                FillTransformDepth(lcu, x, y, depth, cu.TransformDepth);
                FillInfo(lcu, px, py, size, size, cu);
                ReconstructIntra(x, y, depth, cu.IntraMode, cu.IntraModeChroma, lcu);
                cost = 0;
                cost += (IntraModeBits(lcu, cu, x, y) + bits) * S.Lambda;
                cost += TreeRdCost(px, py, depth, cu, cu, lcu);
                after = _searchCabac;
                _searchCabac = split;
            }
        }

        if (splitCost < cost)
        {
            CopyUp(px, py, depth);
            return splitCost;
        }
        if (depth > 0)
        {
            // The following blocks look at the copies below.
            _searchCabac = after;
            CopyDown(px, py, depth);
        }
        return cost;
    }

    private double SearchInterModes(int x, int y, int depth, ref double bits)
    {
        int px = x & 63, py = y & 63, size = 64 >> depth;
        Lcu lcu = _workTree[depth], smaller = _workTree[Math.Min(depth + 1, 4)];
        ref CuInfo cu = ref lcu.At(px, py);
        double cost = double.MaxValue;
        SearchInter(x, y, depth, lcu, out double modeCost, out double modeBits);
        if (modeCost < cost)
        {
            (cost, bits) = (modeCost, modeBits);
            cu.Type = CuType.Inter;
        }
        if (_cfg.EarlySkip && cu.Skipped) return cost;
        ReadOnlySpan<PartMode> modes = [PartMode.Size2NxN, PartMode.SizeNx2N, PartMode.Size2NxnU, PartMode.Size2NxnD, PartMode.SizenLx2N, PartMode.SizenRx2N];
        for (int i = _cfg.Smp ? 0 : 2; i < (_cfg.Amp && size >= 16 ? 6 : 2); i++)
        {
            SearchParts(x, y, depth, modes[i], smaller, out modeCost, out modeBits);
            if (modeCost >= cost) continue;
            (cost, bits) = (modeCost, modeBits);
            CopyInfo(smaller, lcu, px, py, size);
        }
        return cost;
    }

    private void CodeIntra(int x, int y, int depth, Lcu lcu, ref CuInfo cu)
    {
        int size = 64 >> depth;
        cu.IntraModeChroma = cu.IntraMode;
        FillInfo(lcu, x & 63, y & 63, size, size, cu);
        ReconstructIntra(x, y, depth, cu.IntraMode, -1, lcu);
        if ((x & 7) != 0 || (y & 7) != 0) return;
        if (_cfg.RdLevel >= 2 && _cfg.IntraChromaSearch)
        {
            cu.IntraModeChroma = (sbyte)SearchIntraChroma(x, y, depth, lcu);
            FillInfo(lcu, x & 63, y & 63, size, size, cu);
        }
        ReconstructIntra(x, y, depth, -1, cu.IntraModeChroma, lcu);
    }

    private void CodeInter(int x, int y, int depth, Lcu lcu, ref CuInfo cu, ref double bits, ref double zeroCost)
    {
        int size = 64 >> depth, px = x & 63, py = y & 63;
        if (!cu.Skipped)
        {
            FillTransformDepth(lcu, x, y, depth, cu.PartMode != PartMode.Size2Nx2N ? depth + 1 : Math.Max(1, depth));
            PredictInter(lcu, x, y, size, true, true);
            if (_cfg.ZeroCoeffRdo && !_cfg.Lossless && !_cfg.Rdoq) zeroCost = PredictionDistortion(x, y, depth) + bits * S.Lambda;
            QuantizeLcuResidual(true, true, x, y, depth, lcu);
            if (cu.Merged && cu.PartMode == PartMode.Size2Nx2N && !Cbf.IsSetAny(cu.Cbf, depth))
            {
                cu.Merged = false;
                cu.Skipped = true;
                bits = _searchCabac.Cost(Ctx.Skip + SkipContext(lcu, x, y), 1);
                bits += _searchCabac.Cost(Ctx.MergeIndex, cu.MergeIndex != 0 ? 1 : 0);
                bits += cu.MergeIndex;
            }
        }
        else if (!_cfg.EarlySkip)
        {
            FillTransformDepth(lcu, x, y, depth, depth);
            PredictInter(lcu, x, y, size, true, true);
            int step = depth == 0 ? 32 : size;
            for (int i = 0; i < size; i += step)
            {
                for (int j = 0; j < size; j += step)
                {
                    ref ushort cbf = ref lcu.At(px + i, py + j).Cbf;
                    for (int plane = 0; plane < 3; plane++) Cbf.Clear(ref cbf, depth, plane);
                }
            }
        }
    }

    /// <summary>The cost of the block as it is in the working copy, or without its coefficients if that is better.</summary>
    private double CostOfCoded(int x, int y, int depth, Lcu lcu, ref CuInfo cu, double zeroCost)
    {
        int size = 64 >> depth, px = x & 63, py = y & 63;
        double bits = 0;
        _searchCabac.Update = true;
        if (cu.Type != CuType.Intra || cu.PartMode == PartMode.Size2Nx2N) bits += CodingUnitBits(ref _searchCabac, x, y, depth, lcu, cu);
        else
        {
            if (Frame.SliceType != SliceType.I) _searchCabac.AddBits(Ctx.PredMode, 1, ref bits);
            bits += IntraModeBits(lcu, cu, x, y);
        }
        double cost = bits * S.Lambda;
        cost += TreeRdCost(px, py, depth, cu, cu, lcu);
        if (_cfg.ZeroCoeffRdo && zeroCost <= cost)
        {
            cost = zeroCost;
            CopyPixels(_workTree[depth + 1].Rec, lcu.Rec, px, py, size);
            if (cu.Merged && cu.PartMode == PartMode.Size2Nx2N)
            {
                cu.Merged = false;
                cu.Skipped = true;
                FillInfo(lcu, px, py, size, size, cu);
            }
            if (cu.TransformDepth != depth) FillTransformDepth(lcu, x, y, depth, depth);
            cu.Cbf = 0;
            FillCbf(lcu, px, py, size, cu);
        }
        _searchCabac.Update = false;
        return cost;
    }

    // ---- A whole CTU ----

    /// <summary>kvz_search_lcu.</summary>
    private void SearchLcu(LcuPosition lcu)
    {
        _searchCabac = S.Cabac;
        _searchCabac.OnlyCount = true;
        Load(lcu);
        double cost = SearchBlock(lcu.Px, lcu.Py, 0);
        if (_cfg.RateAlgorithm == RateAlgorithm.Lambda) Frame.Stats[LcuIdOf(lcu)].Weight = cost * cost;
        Store(lcu);
    }

    private int LcuIdOf(LcuPosition lcu) => Tile.LcuX + lcu.X + (Tile.LcuY + lcu.Y) * _control.WidthInLcu;

    /// <summary>init_lcu_t: gets the source pixels and what is around the CTU.</summary>
    private void Load(LcuPosition position)
    {
        int x = position.Px, y = position.Py;
        Lcu first = _workTree[0];
        Array.Clear(first.Cu);
        int stride = _rec.Cus.Stride;
        CuInfo[] cus = _rec.Cus.Data;
        int at = (Tile.X + x >> 2) + (Tile.Y + y >> 2) * stride;
        if (y > 0) cus.AsSpan(at - stride, 16).CopyTo(first.Cu.AsSpan(1));
        if (x > 0)
        {
            for (int i = 0; i < 16; i++) first.Cu[Lcu.CuStride * (i + 1)] = cus[at - 1 + i * stride];
        }
        if (x > 0 && y > 0) first.Cu[0] = cus[at - stride - 1];
        if (y > 0 && x + 64 < Tile.Width) first.Cu[Lcu.TopRight] = cus[at - stride + 16];
        for (int i = 1; i < _workTree.Length; i++) first.Cu.CopyTo(_workTree[i].Cu, 0);

        TileBorders borders = Tile.SearchBorders;
        for (int plane = 0; plane < 3; plane++)
        {
            int shift = plane == 0 ? 0 : 1, size = 64 >> shift, px = x >> shift, py = y >> shift;
            if (y > 0)
            {
                int corner = x > 0 ? 1 : 0, count = Math.Min(LcuBorder.Size, Tile.Width - x) >> shift;
                borders.Rows[plane].AsSpan(px - corner + (position.Y - 1) * borders.RowStride(plane), count + corner).CopyTo(_top.Plane(plane).AsSpan(1 - corner));
            }
            if (x > 0)
            {
                int corner = y > 0 ? 1 : 0;
                borders.Columns[plane].AsSpan(py - corner + (position.X - 1) * borders.ColumnStride(plane), size + corner).CopyTo(_left.Plane(plane).AsSpan(1 - corner));
            }
            byte[] source = PlaneOf(_source, plane, out int offset, out int pictureStride);
            Pixels.Copy(source, offset + py * pictureStride + px, pictureStride, _sourcePixels.Plane(plane), 0, size, position.Width >> shift, position.Height >> shift);
        }
    }

    /// <summary>copy_lcu_to_cu_data: puts the result into the picture.</summary>
    private void Store(LcuPosition position)
    {
        Lcu lcu = _workTree[0];
        CuArray cus = _rec.Cus;
        for (int i = 0; i < 16; i++)
            lcu.Cu.AsSpan(Lcu.CuOffset + i * Lcu.CuStride, 16).CopyTo(cus.Data.AsSpan((Tile.X + position.Px >> 2) + ((Tile.Y + position.Py >> 2) + i) * cus.Stride));
        for (int plane = 0; plane < 3; plane++)
        {
            int shift = plane == 0 ? 0 : 1;
            byte[] rec = PlaneOf(_rec, plane, out int offset, out int stride);
            Pixels.Copy(lcu.Rec.Plane(plane), 0, 64 >> shift, rec, offset + (position.Py >> shift) * stride + (position.Px >> shift), stride, position.Width >> shift, position.Height >> shift);
        }
    }
}
