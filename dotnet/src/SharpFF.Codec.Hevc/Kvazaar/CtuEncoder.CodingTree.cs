// Port of kvazaar src/encode_coding_tree.c (BSD-3-Clause; Copyright (c)
// 2021, Tampere University, ITU/ISO/IEC, project contributors). See licences/kvazaar.txt.
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Kvazaar;

/// <summary>Writes the syntax of a CTU, or (with a counting CABAC) adds up what a coding unit would cost.</summary>
internal sealed partial class CtuEncoder
{
    /// <summary>The block at a position of the tile, from the working copy of the CTU during the search.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref CuInfo CuAt(Lcu? lcu, int x, int y) => ref lcu != null ? ref lcu.At(x & 63, y & 63) : ref Cu(x, y);

    private void EncodeTransformUnit(ref Cabac c, int x, int y, int depth)
    {
        double none = 0;
        ref CuInfo pu = ref Cu(x, y);
        if (Cbf.IsSet(pu.Cbf, depth, 0))
        {
            ScanOrder scan = ScanFor(pu.Type, pu.IntraMode, depth);
            EncodeCoefficients(ref c, _coeff.Y.AsSpan(Tables.ZOrder(x & 63, y & 63)), 6 - depth, true, scan, pu.TransformSkip, ref none);
        }
        if (depth == 4)
        {
            // The chroma of four 4x4 luma blocks is one 4x4 block, coded after the last of them.
            if ((x & 7) == 0 || (y & 7) == 0) return;
            x -= 4;
            y -= 4;
            pu = ref Cu(x, y);
        }
        bool u = Cbf.IsSet(pu.Cbf, depth, 1), v = Cbf.IsSet(pu.Cbf, depth, 2);
        if (!u && !v) return;
        int z = Tables.ZOrder((x & 63) >> 1, (y & 63) >> 1), log2 = depth == 4 ? 2 : 5 - depth;
        ScanOrder order = ScanFor(pu.Type, pu.IntraModeChroma, depth);
        if (u) EncodeCoefficients(ref c, _coeff.U.AsSpan(z), log2, false, order, false, ref none);
        if (v) EncodeCoefficients(ref c, _coeff.V.AsSpan(z), log2, false, order, false, ref none);
    }

    private void EncodeTransformTree(ref Cabac c, int x, int y, int depth, int transformDepth, bool parentU, bool parentV)
    {
        ref CuInfo pu = ref Cu(x, y);
        ref CuInfo cu = ref Cu(x & ~7, y & ~7);
        // The four units of an NxN block split it without a flag.
        bool intra = cu.Type == CuType.Intra, implicitSplit = intra && cu.PartMode == PartMode.SizeNxN;
        int maxDepth = intra ? _cfg.TrDepthIntra + (implicitSplit ? 1 : 0) : EncoderControl.TrDepthInter;
        bool split = cu.TransformDepth > depth;
        bool cbfY = Cbf.IsSet(pu.Cbf, depth, 0), cbfU = Cbf.IsSet(cu.Cbf, depth, 1), cbfV = Cbf.IsSet(cu.Cbf, depth, 2);

        if (depth is > 0 and < 4 && transformDepth < maxDepth && !(implicitSplit && transformDepth == 0)) c.EncodeBin(Ctx.TransformSplit + depth - 1, split);
        if (depth < 4)
        {
            if (transformDepth == 0 || parentU) c.EncodeBin(Ctx.CbfChroma + transformDepth, cbfU);
            if (transformDepth == 0 || parentV) c.EncodeBin(Ctx.CbfChroma + transformDepth, cbfV);
        }
        if (split)
        {
            int half = 32 >> depth;
            EncodeTransformTree(ref c, x, y, depth + 1, transformDepth + 1, cbfU, cbfV);
            EncodeTransformTree(ref c, x + half, y, depth + 1, transformDepth + 1, cbfU, cbfV);
            EncodeTransformTree(ref c, x, y + half, depth + 1, transformDepth + 1, cbfU, cbfV);
            EncodeTransformTree(ref c, x + half, y + half, depth + 1, transformDepth + 1, cbfU, cbfV);
            return;
        }
        if (intra || transformDepth > 0 || cbfU || cbfV) c.EncodeBin(Ctx.CbfLuma + (transformDepth == 0 ? 1 : 0), cbfY);
        if (!(cbfY || cbfU || cbfV)) return;
        if (S.MustCodeQpDelta)
        {
            // A quantisation group is a whole CTU, so that the last QP is the only predictor.
            EncodeQpDelta(ref c, cu.Qp - S.LastQp);
            S.MustCodeQpDelta = false;
        }
        EncodeTransformUnit(ref c, x, y, depth);
    }

    private static void EncodeQpDelta(ref Cabac c, int delta)
    {
        double none = 0;
        int size = Math.Abs(delta);
        c.AddUnaryMax(Ctx.QpDelta, (uint)Math.Min(size, 5), 1, 5, ref none);
        if (size >= 5) c.EncodeExpGolomb((uint)(size - 5), 0);
        if (delta != 0) c.EncodeBypass(delta < 0);
    }

    private void EncodeMergeIndex(ref Cabac c, int index, ref double bits)
    {
        for (int i = 0; i < _cfg.MaxMerge - 1; i++)
        {
            bool more = i != index;
            if (i == 0) c.AddBits(Ctx.MergeIndex, more ? 1 : 0, ref bits);
            else
            {
                c.EncodeBypass(more);
                bits += 1;
            }
            if (!more) break;
        }
    }

    /// <summary>kvz_encode_inter_prediction_unit. The bits are only valid when counting.</summary>
    private void EncodeInterUnit(ref Cabac c, in CuInfo cu, int x, int y, int width, int height, int depth, Lcu? lcu, ref double bits)
    {
        double sum = 0;
        c.AddBits(Ctx.MergeFlag, cu.Merged ? 1 : 0, ref sum);
        if (cu.Merged)
        {
            EncodeMergeIndex(ref c, cu.MergeIndex, ref sum);
            bits += sum;
            return;
        }
        if (Frame.SliceType == SliceType.B)
        {
            int direction = cu.MvDir - 1;
            if (cu.PartMode == PartMode.Size2Nx2N || depth != 3) c.AddBits(Ctx.InterDir + depth, direction == 2 ? 1 : 0, ref sum);
            if (direction < 2) c.AddBits(Ctx.InterDir + 4, direction, ref sum);
        }
        Span<Mv> candidates = stackalloc Mv[2];
        for (int list = 0; list < 2; list++)
        {
            if ((cu.MvDir & 1 << list) == 0) continue;
            EncodeReferenceIndex(ref c, cu.Ref[list], Frame.RefCounts[list], ref sum);
            GetMvCandidates(x, y, width, height, candidates, cu, lcu, list);
            Mv mv = cu.Mv[list], predicted = candidates[cu.MvCandidate[list]];
            EncodeMvDifference(ref c, mv.X - predicted.X, mv.Y - predicted.Y, ref bits);
            c.AddUnaryMax(Ctx.MvpIndex, cu.MvCandidate[list], 1, 1, ref bits);
        }
        bits += sum;
    }

    private static void EncodeReferenceIndex(ref Cabac c, int index, int count, ref double bits)
    {
        if (count <= 1) return;
        c.AddBits(Ctx.RefPic, index != 0 ? 1 : 0, ref bits);
        if (index <= 0) return;
        index--;
        for (int i = 0; i < count - 2; i++)
        {
            bool more = i != index;
            if (i == 0) c.AddBits(Ctx.RefPic + 1, more ? 1 : 0, ref bits);
            else
            {
                c.EncodeBypass(more);
                bits += 1;
            }
            if (!more) break;
        }
    }

    /// <summary>kvz_encode_mvd.</summary>
    private static void EncodeMvDifference(ref Cabac c, int x, int y, ref double bits)
    {
        int absX = Math.Abs(x), absY = Math.Abs(y);
        c.AddBits(Ctx.Mvd, x != 0 ? 1 : 0, ref bits);
        c.AddBits(Ctx.Mvd, y != 0 ? 1 : 0, ref bits);
        if (x != 0) c.AddBits(Ctx.Mvd + 1, absX > 1 ? 1 : 0, ref bits);
        if (y != 0) c.AddBits(Ctx.Mvd + 1, absY > 1 ? 1 : 0, ref bits);
        if (x != 0)
        {
            if (absX > 1) bits += c.EncodeExpGolomb((uint)(absX - 2), 1);
            c.EncodeBypass(x < 0);
            bits += 1;
        }
        if (y != 0)
        {
            if (absY > 1) bits += c.EncodeExpGolomb((uint)(absY - 2), 1);
            c.EncodeBypass(y < 0);
            bits += 1;
        }
    }

    private void EncodeIntraUnit(ref Cabac c, in CuInfo cu, int x, int y, int depth, Lcu? lcu, ref double bits)
    {
        Span<sbyte> predictors = stackalloc sbyte[12];
        Span<int> found = stackalloc int[4], modes = stackalloc int[4];
        int count = Pu.Count(cu.PartMode), width = 64 >> depth;
        for (int i = 0; i < count; i++)
        {
            int px = Pu.X(cu.PartMode, width, x, i), py = Pu.Y(cu.PartMode, width, y, i);
            // C masks the position to the left, so that the working copy gives the last column of this CTU instead of the CTU to the left.
            int left = px > 0 ? NeighbourMode(CuAt(lcu, px - 1, py)) : NoMode, above = (py & 63) > 0 ? NeighbourMode(CuAt(lcu, px, py - 1)) : NoMode;
            Span<sbyte> three = predictors.Slice(i * 3, 3);
            GetModePredictors(py, left, above, three);
            modes[i] = CuAt(lcu, px, py).IntraMode;
            found[i] = three.IndexOf((sbyte)modes[i]);
        }
        for (int i = 0; i < count; i++) c.AddBits(Ctx.IntraMode, found[i] >= 0 ? 1 : 0, ref bits);
        for (int i = 0; i < count; i++)
        {
            if (found[i] >= 0)
            {
                c.EncodeBypass(found[i] != 0);
                bits += 1;
                if (found[i] == 0) continue;
                c.EncodeBypass(found[i] != 1);
                bits += 1;
                continue;
            }
            // The other 32 modes without a gap.
            int mode = modes[i];
            foreach (sbyte p in predictors.Slice(i * 3, 3)) mode -= modes[i] > p ? 1 : 0;
            c.EncodeBypass((uint)mode, 5);
            bits += 5;
        }

        if (cu.IntraModeChroma == modes[0]) c.AddBits(Ctx.ChromaMode, 0, ref bits);
        else
        {
            // Mode 34 stands for the one in the list that is the same as the luma mode.
            uint index = (cu.IntraModeChroma == 34 ? modes[0] : cu.IntraModeChroma) switch { 0 => 0, 26 => 1, 10 => 2, _ => 3 };
            c.AddBits(Ctx.ChromaMode, 1, ref bits);
            c.EncodeBypass(index, 2);
            bits += 2;
        }
        if (!c.OnlyCount) EncodeTransformTree(ref c, x, y, depth, 0, false, false);
    }

    /// <summary>kvz_encode_part_mode.</summary>
    private double EncodePartMode(ref Cabac c, in CuInfo cu, int depth)
    {
        double bits = 0;
        PartMode mode = cu.PartMode;
        if (cu.Type == CuType.Intra)
        {
            if (depth == 3) c.AddBits(Ctx.PartSize, mode == PartMode.Size2Nx2N ? 1 : 0, ref bits);
            return bits;
        }
        c.AddBits(Ctx.PartSize, mode == PartMode.Size2Nx2N ? 1 : 0, ref bits);
        if (mode == PartMode.Size2Nx2N) return bits;
        c.AddBits(Ctx.PartSize + 1, mode is PartMode.Size2NxN or PartMode.Size2NxnU or PartMode.Size2NxnD ? 1 : 0, ref bits);
        if (!_cfg.Amp || depth >= 3) return bits;
        bool symmetric = mode is PartMode.Size2NxN or PartMode.SizeNx2N;
        c.AddBits(Ctx.PartSize + 3, symmetric ? 1 : 0, ref bits);
        if (symmetric) return bits;
        c.EncodeBypass(mode is not (PartMode.Size2NxnU or PartMode.SizenLx2N));
        if (c.OnlyCount) bits += 1;
        return bits;
    }

    /// <summary>kvz_encode_coding_tree.</summary>
    private void EncodeCodingTree(ref Cabac c, int x, int y, int depth)
    {
        ref CuInfo cu = ref Cu(x, y);
        int width = 64 >> depth, half = width >> 1, right = _control.Width - (x + Tile.X), bottom = _control.Height - (y + Tile.Y);
        bool borderX = right < width, borderY = bottom < width;
        if (depth == 0 && Frame.HasQpDeltas) S.MustCodeQpDelta = true;
        if (depth != 3)
        {
            bool split = cu.Depth > depth;
            if (!borderX && !borderY)
            {
                int model = (x > 0 && Cu(x - 1, y).Depth > depth ? 1 : 0) + (y > 0 && Cu(x, y - 1).Depth > depth ? 1 : 0);
                c.EncodeBin(Ctx.SplitFlag + model, split);
            }
            if (split || borderX || borderY)
            {
                bool splitX = !borderX || right >= 8 + half, splitY = !borderY || bottom >= 8 + half;
                EncodeCodingTree(ref c, x, y, depth + 1);
                if (splitX) EncodeCodingTree(ref c, x + half, y, depth + 1);
                if (splitY) EncodeCodingTree(ref c, x, y + half, depth + 1);
                if (splitX && splitY) EncodeCodingTree(ref c, x + half, y + half, depth + 1);
                return;
            }
        }
        EncodeCodingUnit(ref c, cu, x, y, depth);
        if (IsLastInQpGroup(x, y, depth)) S.LastQp = cu.Qp;
    }

    private void EncodeCodingUnit(ref Cabac c, in CuInfo cu, int x, int y, int depth)
    {
        double none = 0;
        if (_cfg.Lossless) c.EncodeBin(Ctx.TransquantBypass, true);
        if (Frame.SliceType != SliceType.I)
        {
            int model = (x > 0 && Cu(x - 1, y).Skipped ? 1 : 0) + (y > 0 && Cu(x, y - 1).Skipped ? 1 : 0);
            c.EncodeBin(Ctx.Skip + model, cu.Skipped);
            if (cu.Skipped)
            {
                EncodeMergeIndex(ref c, cu.MergeIndex, ref none);
                return;
            }
            c.EncodeBin(Ctx.PredMode, cu.Type == CuType.Intra);
        }
        EncodePartMode(ref c, cu, depth);
        if (cu.Type == CuType.Intra)
        {
            EncodeIntraUnit(ref c, cu, x, y, depth, null, ref none);
            return;
        }
        int width = 64 >> depth;
        for (int i = 0; i < Pu.Count(cu.PartMode); i++)
        {
            int px = Pu.X(cu.PartMode, width, x, i), py = Pu.Y(cu.PartMode, width, y, i);
            EncodeInterUnit(ref c, Cu(px, py), px, py, Pu.Width(cu.PartMode, width, i), Pu.Height(cu.PartMode, width, i), depth, null, ref none);
        }
        bool any = Cbf.IsSetAny(cu.Cbf, depth);
        if (cu.PartMode != PartMode.Size2Nx2N || !cu.Merged) c.EncodeBin(Ctx.RootCbf, any);
        if (any) EncodeTransformTree(ref c, x, y, depth, 0, false, false);
    }

    /// <summary>kvz_mock_encode_coding_unit: the cost of a coding unit of the working copy without its coefficients.</summary>
    private double CodingUnitBits(ref Cabac c, int x, int y, int depth, Lcu lcu, in CuInfo cu)
    {
        double bits = 0;
        int width = 64 >> depth, lx = x & 63, ly = y & 63;
        bool border = _control.Width < x + Tile.X + width || _control.Height < y + Tile.Y + width;
        if (depth == 0 && Frame.HasQpDeltas) S.MustCodeQpDelta = true;
        if (depth != 3 && !border)
        {
            int model = (x > 0 && lcu.At(lx - 1, ly).Depth > depth ? 1 : 0) + (y > 0 && lcu.At(lx, ly - 1).Depth > depth ? 1 : 0);
            c.AddBits(Ctx.SplitFlag + model, 0, ref bits);
        }
        if (Frame.SliceType != SliceType.I)
        {
            int model = (x > 0 && lcu.At(lx - 1, ly).Skipped ? 1 : 0) + (y > 0 && lcu.At(lx, ly - 1).Skipped ? 1 : 0);
            c.AddBits(Ctx.Skip + model, cu.Skipped ? 1 : 0, ref bits);
            if (cu.Skipped)
            {
                EncodeMergeIndex(ref c, cu.MergeIndex, ref bits);
                return bits;
            }
            c.AddBits(Ctx.PredMode, cu.Type == CuType.Intra ? 1 : 0, ref bits);
        }
        bits += EncodePartMode(ref c, cu, depth);
        if (cu.Type == CuType.Intra) EncodeIntraUnit(ref c, cu, x, y, depth, lcu, ref bits);
        else if (cu.Type == CuType.Inter)
        {
            for (int i = 0; i < Pu.Count(cu.PartMode); i++)
            {
                int px = Pu.X(cu.PartMode, width, x, i), py = Pu.Y(cu.PartMode, width, y, i);
                EncodeInterUnit(ref c, lcu.At(px & 63, py & 63), px, py, Pu.Width(cu.PartMode, width, i), Pu.Height(cu.PartMode, width, i), depth, lcu, ref bits);
            }
        }
        return bits;
    }

    private bool IsLastInQpGroup(int x, int y, int depth)
    {
        if (!Frame.HasQpDeltas) return false;
        int right = x + (64 >> depth), bottom = y + (64 >> depth);
        return ((right & 63) == 0 || right >= Tile.Width) && ((bottom & 63) == 0 || bottom >= Tile.Height);
    }
}
