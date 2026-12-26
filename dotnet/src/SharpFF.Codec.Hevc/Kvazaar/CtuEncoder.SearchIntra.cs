// Port of kvazaar src/search_intra.c (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC,
// project contributors). See licences/kvazaar.txt.
namespace SharpFF.Codec.Kvazaar;

internal sealed partial class CtuEncoder
{
    /// <summary>How much better the SAD has to be than the SATD for a 4x4 block to be a candidate for transform skip.</summary>
    private const double TransformSkipRatio = 1.7;
    private const int IntraModes = 35;

    // A prediction for each depth of the transform tree, kept while trying to split it.
    private readonly LcuPixels[] _unsplit = [new(), new(), new(), new(), new()];
    private readonly IntraPredictor _intraV = new();

    // The block that is searched, without gaps between the rows.
    private readonly byte[] _blockSource = new byte[32 * 32 + 32], _transposedSource = new byte[32 * 32 + 32];

    /// <summary>get_cost: SATD, or for 4x4 blocks that may skip the transform the SAD if that looks better.</summary>
    private double IntraCost(int mode, bool filter, int size, in Cabac contexts)
    {
        // Rows and columns may be exchanged in both.
        _intra.PredictSimple(mode, _prediction, 0, filter);
        byte[] source = IntraPredictor.IsTransposed(mode) ? _transposedSource : _blockSource;
        double satd = Pixels.SatdSquare(_prediction, 0, size, source, 0, size, size);
        if (size != 4 || !_cfg.TransformSkip) return satd;
        double bits = contexts.Cost(Ctx.TransformSkipLuma, 1) - contexts.Cost(Ctx.TransformSkipLuma, 0);
        bits += 2.0 * (contexts.Cost(Ctx.TransformSkipChroma, 1) - contexts.Cost(Ctx.TransformSkipChroma, 0));
        double sad = TransformSkipRatio * Pixels.Sad(_prediction, 0, 4, source, 0, 4, 4, 4, int.MaxValue) + S.LambdaSqrt * bits;
        return sad < satd ? sad : satd;
    }

    /// <summary>kvz_luma_mode_bits.</summary>
    private double LumaModeBits(int mode, ReadOnlySpan<sbyte> predictors)
    {
        double bits = 0;
        bool predicted = predictors[..3].Contains((sbyte)mode);
        _searchCabac.AddBits(Ctx.IntraMode, predicted ? 1 : 0, ref bits);
        return bits + (predicted ? mode == predictors[0] ? 1 : 2 : 5);
    }

    /// <summary>kvz_chroma_mode_bits.</summary>
    private double ChromaModeBits(int mode, int lumaMode)
    {
        double bits = 0;
        _searchCabac.AddBits(Ctx.ChromaMode, mode != lumaMode ? 1 : 0, ref bits);
        return mode != lumaMode ? bits + 2.0 : bits;
    }

    /// <summary>Sorts modes by cost and keeps the order of equal ones.</summary>
    private static void SortModes(Span<sbyte> modes, Span<double> costs, int count)
    {
        for (int i = 1; i < count; i++)
        {
            double cost = costs[i];
            sbyte mode = modes[i];
            int j = i;
            for (; j > 0 && cost < costs[j - 1]; j--) (costs[j], modes[j]) = (costs[j - 1], modes[j - 1]);
            (costs[j], modes[j]) = (cost, mode);
        }
    }

    private static int BestIndex(ReadOnlySpan<double> costs)
    {
        int best = 0;
        for (int i = 1; i < costs.Length; i++)
        {
            if (costs[i] < costs[best]) best = i;
        }
        return best;
    }

    /// <summary>kvz_search_cu_intra: the best luma mode of a block and its cost.</summary>
    private int SearchIntra(int x, int y, int depth, Lcu lcu, out double cost)
    {
        int px = x & 63, py = y & 63;
        int left = x >= 4 ? NeighbourMode(lcu.At(px - 1, py)) : NoMode, above = y >= 4 && py > 0 ? NeighbourMode(lcu.At(px, py - 1)) : NoMode;
        Span<sbyte> predictors = stackalloc sbyte[3], modes = stackalloc sbyte[IntraModes + 5];
        Span<double> costs = stackalloc double[IntraModes + 5];
        GetModePredictors(y, left, above, predictors);
        int count = IntraModes, level = _cfg.RdLevel;
        bool rough = depth != 0 && level < 5;
        if (rough) count = SearchIntraRough(x, y, depth, predictors, modes, costs, lcu);
        else
        {
            for (int i = 0; i < count; i++) (modes[i], costs[i]) = ((sbyte)i, int.MaxValue);
        }

        // No transform splits.
        FillTransformDepth(lcu, x, y, depth, depth);
        if (level >= 2 || !rough)
        {
            int check = level switch
            {
                5 => IntraModes,
                >= 4 => depth switch { < 3 => 5, 3 => 6, _ => 7 },
                >= 2 => depth == 4 ? 3 : 2,
                _ => 0,
            };
            SortModes(modes, costs, count);
            count = SearchIntraRdo(x, y, depth, predictors, Math.Min(count, check), modes, costs, lcu);
        }
        int best = BestIndex(costs[..count]);
        cost = costs[best];
        return modes[best];
    }

    /// <summary>search_intra_rough: compares the modes by the SATD of the prediction. Tries some of them, then the ones around the best.</summary>
    private int SearchIntraRough(int x, int y, int depth, ReadOnlySpan<sbyte> predictors, Span<sbyte> modes, Span<double> costs, Lcu lcu)
    {
        int log2 = 6 - depth, size = 1 << log2, count = 0, source = (x & 63) + (y & 63) * 64;
        bool filter = !(_cfg.Lossless && _cfg.ImplicitRdpcm);
        Pixels.Copy(lcu.Source.Y, source, 64, _blockSource, 0, size, size, size);
        IntraPredictor.Transpose(_blockSource, _transposedSource, 0, size);
        _intra.Prepare(lcu, 0, x, y, log2, Tile.Width, Tile.Height);

        int step = _cfg.FullIntraSearch ? 1 : log2 switch { 2 => 2, 3 => 4, _ => 8 };
        // Integers, as in C.
        int minimum = int.MaxValue, maximum = int.MinValue;
        ref readonly Cabac coder = ref S.Cabac;
        for (int mode = 2; mode <= 34; mode += step)
        {
            double cost = IntraCost(mode, filter, size, coder);
            (modes[count], costs[count]) = ((sbyte)mode, cost);
            count++;
            if (cost < minimum) minimum = (int)cost;
            if (cost > maximum) maximum = (int)cost;
        }
        int bestMode = modes[BestIndex(costs[..count])];
        double bestCost = minimum;
        if (minimum != maximum)
        {
            while (step > 1)
            {
                step >>= 1;
                int centre = bestMode;
                for (int mode = centre - step; mode <= centre + step; mode += 2 * step)
                {
                    if (mode is < 2 or > 34) continue;
                    double cost = IntraCost(mode, filter, size, coder);
                    (modes[count], costs[count]) = ((sbyte)mode, cost);
                    count++;
                    if (cost < bestCost) (bestCost, bestMode) = (cost, mode);
                }
            }
        }

        ReadOnlySpan<sbyte> more = [predictors[0], predictors[1], predictors[2], 0, 1];
        foreach (sbyte mode in more)
        {
            if (modes[..count].Contains(mode)) continue;
            (modes[count], costs[count]) = (mode, IntraCost(mode, filter, size, _searchCabac));
            count++;
        }
        for (int i = 0; i < count; i++) costs[i] += S.LambdaSqrt * LumaModeBits(modes[i], predictors);
        return count;
    }

    /// <summary>search_intra_rdo: codes the block with each mode.</summary>
    private int SearchIntraRdo(int x, int y, int depth, ReadOnlySpan<sbyte> predictors, int count, Span<sbyte> modes, Span<double> costs, Lcu lcu)
    {
        int transformDepth = Math.Clamp(depth + _cfg.TrDepthIntra, 1, 4);
        if (count < IntraModes)
        {
            foreach (sbyte mode in predictors)
            {
                if (!modes[..count].Contains(mode)) modes[count++] = mode;
            }
        }
        var cu = new CuInfo { Depth = (byte)depth, Type = CuType.Intra, PartMode = depth == 4 ? PartMode.SizeNxN : PartMode.Size2Nx2N };
        for (int i = 0; i < count; i++)
        {
            double cost = LumaModeBits(modes[i], predictors) * S.Lambda;
            cu.IntraMode = cu.IntraModeChroma = modes[i];
            cu.Cbf = 0;
            FillTransformDepth(lcu, x, y, depth, depth);
            costs[i] = cost + SearchTransformDepth(x, y, depth, transformDepth, modes[i], int.MaxValue, ref cu, lcu);
            if (_cfg.IntraRdoTermination && !Cbf.IsSetAny(cu.Cbf, depth))
            {
                count = i + 1;
                break;
            }
        }
        SortModes(modes, costs, count);
        // The best splits were not kept, so this has to search them again.
        if (transformDepth != depth)
        {
            cu.IntraMode = cu.IntraModeChroma = modes[0];
            cu.Cbf = 0;
            SearchTransformDepth(x, y, depth, transformDepth, modes[0], int.MaxValue, ref cu, lcu);
        }
        return count;
    }

    /// <summary>search_intra_trdepth: codes a block with and without splitting the transform. The threshold of the cost is an integer in C.</summary>
    private double SearchTransformDepth(int x, int y, int depth, int maximumDepth, int mode, double threshold, ref CuInfo cu, Lcu lcu)
    {
        int size = 64 >> depth, half = size / 2, chromaSize = size > 4 ? half : size, px = x & 63, py = y & 63;
        int limit = threshold >= int.MaxValue ? int.MaxValue : (int)threshold;
        bool chroma = (x & 4) == 0 && (y & 4) == 0;
        double splitCost = int.MaxValue, wholeCost = int.MaxValue;
        ushort wholeCbf = 0;
        LcuPixels whole = _unsplit[depth];
        if (depth > 0)
        {
            lcu.At(px, py).TransformDepth = (byte)depth;
            cu.TransformDepth = (byte)depth;
            Cbf.Clear(ref cu.Cbf, depth, 0);
            if (chroma)
            {
                Cbf.Clear(ref cu.Cbf, depth, 1);
                Cbf.Clear(ref cu.Cbf, depth, 2);
            }
            ReconstructIntra(x, y, depth, mode, chroma ? mode : -1, ref cu, false, lcu);
            wholeCost = LumaRdCost(px, py, depth, cu, cu, lcu);
            if (chroma) wholeCost += ChromaRdCost(px, py, depth, cu, cu, lcu);
            // If one of four parts already costs more than all together, splitting is a bad idea.
            if (wholeCost >= limit) return wholeCost;
            if (depth >= maximumDepth || depth >= 4)
            {
                FillTransformDepth(lcu, x, y, depth, depth);
                return wholeCost;
            }
            wholeCbf = cu.Cbf;
            // C keeps and restores the pixels at the start of the CTU, not those of the block.
            Pixels.Copy(lcu.Rec.Y, 0, 64, whole.Y, 0, 64, size, size);
            if (chroma)
            {
                Pixels.Copy(lcu.Rec.U, 0, 32, whole.U, 0, 32, chromaSize, chromaSize);
                Pixels.Copy(lcu.Rec.V, 0, 32, whole.V, 0, 32, chromaSize, chromaSize);
            }
        }

        if (depth < maximumDepth && depth < 4)
        {
            splitCost = SearchTransformDepth(x, y, depth + 1, maximumDepth, mode, wholeCost, ref cu, lcu);
            if (splitCost < wholeCost) splitCost += SearchTransformDepth(x + half, y, depth + 1, maximumDepth, mode, wholeCost, ref cu, lcu);
            if (splitCost < wholeCost) splitCost += SearchTransformDepth(x, y + half, depth + 1, maximumDepth, mode, wholeCost, ref cu, lcu);
            if (splitCost < wholeCost) splitCost += SearchTransformDepth(x + half, y + half, depth + 1, maximumDepth, mode, wholeCost, ref cu, lcu);
            double splitBits = 0, cbfBits = 0;
            if (depth is >= 1 and <= 3) _searchCabac.AddBits(Ctx.TransformSplit + depth - 1, 1, ref splitBits);
            int transformDepth = depth - cu.Depth;
            for (int plane = 1; plane < 3; plane++)
            {
                if (transformDepth == 0 || Cbf.IsSet(cu.Cbf, depth - 1, plane))
                    _searchCabac.AddBits(Ctx.CbfChroma + transformDepth, Cbf.IsSet(cu.Cbf, depth, plane) ? 1 : 0, ref cbfBits);
            }
            splitCost += (splitBits + cbfBits) * S.Lambda;
        }
        if (depth == 0 || splitCost < wholeCost) return splitCost;

        FillTransformDepth(lcu, x, y, depth, depth);
        cu.Cbf = wholeCbf;
        Pixels.Copy(whole.Y, 0, 64, lcu.Rec.Y, 0, 64, size, size);
        if (chroma)
        {
            Pixels.Copy(whole.U, 0, 32, lcu.Rec.U, 0, 32, chromaSize, chromaSize);
            Pixels.Copy(whole.V, 0, 32, lcu.Rec.V, 0, 32, chromaSize, chromaSize);
        }
        return wholeCost;
    }

    /// <summary>kvz_search_cu_intra_chroma: the best chroma mode for a block whose luma mode is known.</summary>
    private int SearchIntraChroma(int x, int y, int depth, Lcu lcu)
    {
        int lumaMode = lcu.At(x & 63, y & 63).IntraMode;
        Span<sbyte> modes = [0, 26, 10, 1, 34];
        if (lumaMode is not (0 or 26 or 10 or 1)) modes[4] = (sbyte)lumaMode;
        int count = _cfg.RdLevel >= 5 || _cfg.RdLevel >= 4 && depth == 4 ? 5 : 2;
        if (count == 2) SortChromaModes(x, y, depth, lumaMode, modes, lcu);
        if ((x & 4) != 0 || (y & 4) != 0) return 100;

        ref CuInfo cu = ref lcu.At(x & 63, y & 63);
        double best = int.MaxValue;
        int bestMode = 0;
        foreach (sbyte mode in modes[..count])
        {
            ReconstructIntra(x, y, depth, -1, mode, lcu);
            double cost = ChromaRdCost(x & 63, y & 63, depth, cu, cu, lcu);
            cost += ChromaModeBits(mode, lumaMode) * S.Lambda;
            if (cost < best) (best, bestMode) = (cost, mode);
        }
        return bestMode;
    }

    /// <summary>search_intra_chroma_rough: sorts the modes by SATD; the luma mode comes first.</summary>
    private void SortChromaModes(int x, int y, int depth, int lumaMode, Span<sbyte> modes, Lcu lcu)
    {
        Span<double> costs = stackalloc double[5];
        int log2 = Math.Max(5 - depth, 2), size = 1 << log2, offset = ((y & 63) >> 1) * 32 + ((x & 63) >> 1);
        _intra.Prepare(lcu, 1, x, y, log2, Tile.Width, Tile.Height);
        _intraV.Prepare(lcu, 2, x, y, log2, Tile.Width, Tile.Height);
        for (int i = 0; i < 5; i++)
        {
            costs[i] = 0;
            if (modes[i] == lumaMode) continue;
            _intra.Predict(modes[i], _prediction, 0, false);
            costs[i] = Pixels.SatdSquare(_prediction, 0, size, lcu.Source.U, offset, 32, size);
            _intraV.Predict(modes[i], _prediction, 0, false);
            costs[i] += Pixels.SatdSquare(_prediction, 0, size, lcu.Source.V, offset, 32, size);
        }
        SortModes(modes, costs, 5);
    }
}
