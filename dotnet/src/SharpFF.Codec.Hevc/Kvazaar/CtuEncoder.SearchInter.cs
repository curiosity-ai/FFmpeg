// Port of kvazaar src/search_inter.c (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC, project
// contributors). See licences/kvazaar.txt.
namespace SharpFF.Codec.Kvazaar;

/// <summary>The variants of a block that were tried, with an order by cost (unit_stats_map_t).</summary>
internal sealed class Variants
{
    private const int Capacity = 32;
    public readonly CuInfo[] Cu = new CuInfo[Capacity];
    public readonly double[] Cost = new double[Capacity], Bits = new double[Capacity];
    private readonly byte[] _order = new byte[Capacity];
    public int Count;

    /// <summary>The index of the variant that is at a place of the order.</summary>
    public int this[int place] => _order[place];

    public ref CuInfo Next => ref Cu[Count];

    /// <summary>Adds the variant written to <see cref="Next"/>.</summary>
    public void Add(double cost, double bits)
    {
        (Cost[Count], Bits[Count], _order[Count]) = (cost, bits, (byte)Count);
        Count++;
    }

    public void Sort()
    {
        for (int i = 1; i < Count; i++)
        {
            byte current = _order[i];
            double cost = Cost[current];
            int j = i;
            for (; j > 0 && cost < Cost[_order[j - 1]]; j--) _order[j] = _order[j - 1];
            _order[j] = current;
        }
    }
}

internal sealed partial class CtuEncoder
{
    /// <summary>Variants with a vector of their own from L0, from L1 and from both, and those that take it from a neighbour.</summary>
    private readonly Variants _fromL0 = new(), _fromL1 = new(), _fromBoth = new(), _merged = new();

    private Variants FromList(int list) => list == 0 ? _fromL0 : _fromL1;

    /// <summary>kvz_search_cu_inter: finds the best way to code a block as one unit. No motion was found if the cost is the maximum.</summary>
    private void SearchInter(int x, int y, int depth, Lcu lcu, out double cost, out double bits)
    {
        cost = double.MaxValue;
        bits = int.MaxValue;
        SearchUnit(x, y, depth, PartMode.Size2Nx2N, 0, lcu);
        if (_merged.Count == 1 && _merged.Cu[0].Skipped)
        {
            (cost, bits) = (_merged.Cost[0], _merged.Bits[0]);
            return;
        }
        ref CuInfo cu = ref lcu.At(x & 63, y & 63);
        if (!SelectVariant(ref cu, ref cost, ref bits)) return;
        if (_cfg.RdLevel == 2) ExactInterCost(x, y, depth, ref cu, lcu, ref cost, ref bits);
        PredictInter(lcu, x, y, 64 >> depth, true, true);
    }

    /// <summary>kvz_search_cu_smp: finds motion for a block with several units.</summary>
    private void SearchParts(int x, int y, int depth, PartMode mode, Lcu lcu, out double cost, out double bits)
    {
        cost = bits = 0;
        int size = 64 >> depth, px = x & 63, py = y & 63;
        for (int i = 0; i < Pu.Count(mode); i++)
        {
            double unitCost = double.MaxValue, unitBits = int.MaxValue;
            SearchUnit(x, y, depth, mode, i, lcu);
            int ux = Pu.X(mode, size, px, i), uy = Pu.Y(mode, size, py, i), width = Pu.Width(mode, size, i), height = Pu.Height(mode, size, i);
            ref CuInfo unit = ref lcu.At(ux, uy);
            if (!SelectVariant(ref unit, ref unitCost, ref unitBits))
            {
                cost = double.MaxValue;
                bits = int.MaxValue;
                return;
            }
            cost += unitCost;
            bits += unitBits;
            for (int j = uy; j < uy + height; j += 4)
            {
                for (int k = ux; k < ux + width; k += 4)
                {
                    ref CuInfo to = ref lcu.At(k, j);
                    to.Type = CuType.Inter;
                    (to.Mv, to.Ref, to.MvCandidate, to.MvDir) = (unit.Mv, unit.Ref, unit.MvCandidate, unit.MvDir);
                }
            }
        }
        ref CuInfo cu = ref lcu.At(px, py);
        if (_cfg.RdLevel >= 2)
        {
            ExactInterCost(x, y, depth, ref cu, lcu, ref cost, ref bits);
            return;
        }
        double extra = EncodePartMode(ref _searchCabac, cu, depth);
        _searchCabac.AddBits(Ctx.Skip + SkipContext(lcu, x, y), 0, ref extra);
        // More transform blocks need more flags.
        extra += 6;
        bits += extra;
        cost += S.LambdaSqrt * extra;
    }

    /// <summary>Takes the cheapest variant of all kinds.</summary>
    private bool SelectVariant(ref CuInfo cu, ref double cost, ref double bits)
    {
        Variants? from = null;
        for (int i = 0; i < 4; i++)
        {
            Variants v = i switch { 0 => _fromL0, 1 => _fromL1, 2 => _fromBoth, _ => _merged };
            if (v.Count == 0 || v.Cost[v[0]] >= cost) continue;
            from = v;
            cost = v.Cost[v[0]];
            // The bits of the merge modes are not counted, as in C.
            bits = i == 3 ? 0 : v.Bits[v[0]];
        }
        if (from == null) return false;
        cu = from.Cu[from[0]];
        return true;
    }

    /// <summary>search_pu_inter: fills the four sets of variants for a prediction unit.</summary>
    private void SearchUnit(int cuX, int cuY, int depth, PartMode mode, int index, Lcu lcu)
    {
        int size = 64 >> depth;
        var m = new MotionSearch
        {
            X = Pu.X(mode, size, cuX, index), Y = Pu.Y(mode, size, cuY, index), Width = Pu.Width(mode, size, index), Height = Pu.Height(mode, size, index),
        };
        m.Source = PlaneOf(_source, 0, out m.SourceOffset, out m.SourceStride);
        m.SourceOffset += m.Y * m.SourceStride + m.X;
        SetSimpleRange(ref m);
        ref CuInfo cu = ref lcu.At(m.X & 63, m.Y & 63);
        (cu.Type, cu.PartMode, cu.Depth, cu.Qp, cu.MvCandidate) = (CuType.NotSet, mode, (byte)depth, (byte)S.Qp, default);

        // The second unit does not take over the motion of the first one: that would be a block of one unit.
        GetMergeCandidates(m.X, m.Y, m.Width, m.Height, index == 0 || m.Width >= m.Height, index == 0 || m.Width <= m.Height, _merge, lcu);
        _merged.Count = _fromL0.Count = _fromL1.Count = _fromBoth.Count = 0;
        SearchMerge(m, cuX, cuY, depth, index, ref cu, lcu);
        if (_cfg.EarlySkip && mode == PartMode.Size2Nx2N && _merged.Count > 0 && CanSkip(m, depth, ref cu, lcu)) return;

        for (int i = 0; i < Frame.Refs.Count; i++)
        {
            (m.RefIndex, m.Ref) = (i, Frame.Refs[i]);
            SearchReference(ref m, ref cu, lcu);
        }
        _fromL0.Sort();
        _fromL1.Sort();
        // The best variants of both lists, for the prediction from two pictures. They are not looked up again after the refinement, as in C.
        int first = _fromL0.Count > 0 ? _fromL0[0] : 0, second = _fromL1.Count > 0 ? _fromL1[0] : 0;
        if (_cfg.Bipred && _fromL0.Count > 0 && _fromL1.Count > 0 &&
            Frame.RefLists[0][_fromL0.Cu[first].Ref[0]] == Frame.RefLists[1][_fromL1.Cu[second].Ref[1]])
        {
            // Both use the same picture: drop the one of the list whose second best is better.
            double next0 = _fromL0.Count > 1 ? _fromL0.Cost[_fromL0[1]] : double.MaxValue, next1 = _fromL1.Count > 1 ? _fromL1.Cost[_fromL1[1]] : double.MaxValue;
            if (next0 <= next1) second = DropBest(_fromL1, second);
            else first = DropBest(_fromL0, first);
        }
        Refine(ref m, 0, mode, depth, lcu);
        Refine(ref m, 1, mode, depth, lcu);
        bool exact = _cfg.RdLevel >= 3 && mode == PartMode.Size2Nx2N;
        if (exact && _cfg.SubpelLevel == 0)
        {
            if (_fromL0.Count > 0) ExactInterCost(m.X, m.Y, depth, ref _fromL0.Cu[first], lcu, ref _fromL0.Cost[first], ref _fromL0.Bits[first]);
            if (_fromL1.Count > 0) ExactInterCost(m.X, m.Y, depth, ref _fromL1.Cu[second], lcu, ref _fromL1.Cost[second], ref _fromL1.Bits[second]);
        }
        // The standard does not allow two pictures for 4x8 and 8x4.
        if (Frame.SliceType == SliceType.B && _cfg.Bipred && m.Width + m.Height >= 16)
        {
            if (_fromL0.Count > 0 && _fromL1.Count > 0) CombineLists(ref m, cu, _fromL0.Cu[first], _fromL1.Cu[second], lcu);
            if (!_cfg.FastBipred) CombineMergeCandidates(ref m, lcu);
            _fromBoth.Sort();
            if (exact && _fromBoth.Count > 0)
            {
                int best = _fromBoth[0];
                ExactInterCost(m.X, m.Y, depth, ref _fromBoth.Cu[best], lcu, ref _fromBoth.Cost[best], ref _fromBoth.Bits[best]);
            }
        }
        if (_cfg.RdLevel < 2) AddModeBits(m, lcu);
    }

    private static int DropBest(Variants v, int best)
    {
        v.Cost[best] = double.MaxValue;
        v.Sort();
        v.Count--;
        return v[0];
    }

    private void AddModeBits(in MotionSearch m, Lcu lcu)
    {
        double bits = _searchCabac.Cost(Ctx.Skip + SkipContext(lcu, m.X, m.Y), 0);
        bits += _cfg.Smp || _cfg.Amp ? _searchCabac.Cost(Ctx.PartSize, 1) : 0.0;
        bits += _searchCabac.Cost(Ctx.PredMode, 0);
        for (int i = 0; i < 3; i++)
        {
            Variants v = i == 2 ? _fromBoth : FromList(i);
            if (v.Count == 0) continue;
            v.Bits[v[0]] += bits;
            v.Cost[v[0]] += bits * S.LambdaSqrt;
        }
    }

    private static void SetMotion(ref CuInfo cu, in MergeCandidate c) => (cu.MvDir, cu.Ref, cu.Mv) = (c.Dir, c.Ref, c.Mv);

    /// <summary>Tries the motion of the neighbours.</summary>
    private void SearchMerge(in MotionSearch m, int cuX, int cuY, int depth, int index, ref CuInfo cu, Lcu lcu)
    {
        double flagBits = _searchCabac.Cost(Ctx.MergeFlag, 1);
        int offset = (m.Y & 63) * 64 + (m.X & 63);
        for (int i = 0; i < _cfg.MaxMerge; i++)
        {
            ref MergeCandidate c = ref _merge[i];
            SetMotion(ref cu, c);
            if (c.Dir == 3 && (!_cfg.Bipred || m.Width + m.Height <= 12)) continue;
            if ((c.Dir & 1) != 0 && !IsAllowed(m, c.Mv[0].X, c.Mv[0].Y) || (c.Dir & 2) != 0 && !IsAllowed(m, c.Mv[1].X, c.Mv[1].Y) || IsKnown(c)) continue;
            PredictUnit(lcu, cuX, cuY, 64 >> depth, cu.PartMode, true, false, index);
            ref CuInfo variant = ref _merged.Next;
            variant = cu;
            (variant.Type, variant.MergeIndex, variant.Merged, variant.Skipped) = (CuType.Inter, (byte)i, true, false);
            double bits = flagBits + i + _searchCabac.Cost(Ctx.MergeIndex, i != 0 ? 1 : 0), cost = double.MaxValue;
            if (_cfg.RdLevel >= 3 && cu.PartMode == PartMode.Size2Nx2N) ExactInterCost(m.X, m.Y, depth, ref variant, lcu, ref cost, ref bits);
            else cost = Pixels.Satd(lcu.Rec.Y, offset, 64, lcu.Source.Y, offset, 64, m.Width, m.Height) + bits * S.LambdaSqrt;
            _merged.Add(cost, bits);
        }
        _merged.Sort();
    }

    /// <summary>merge_candidate_in_list.</summary>
    private bool IsKnown(in MergeCandidate c)
    {
        for (int i = 0; i < _merged.Count; i++)
        {
            ref MergeCandidate o = ref _merge[_merged.Cu[i].MergeIndex];
            if (c.Dir == o.Dir && c.Ref[0] == o.Ref[0] && c.Ref[1] == o.Ref[1] && c.Mv[0] == o.Mv[0] && c.Mv[1] == o.Mv[1]) return true;
        }
        return false;
    }

    /// <summary>The early decision to skip a block: if the best neighbour leaves no residual, nothing else is tried.</summary>
    private bool CanSkip(in MotionSearch m, int depth, ref CuInfo cu, Lcu lcu)
    {
        int best = _merged[0];
        if (_cfg.RdLevel >= 3)
        {
            // Goes on with the search; its caller finds that there is only one variant.
            if (!_merged.Cu[best].Skipped) return false;
            (double cost, double bits) = (_merged.Cost[best], _merged.Bits[best]);
            CuInfo variant = _merged.Cu[best];
            _merged.Count = 0;
            _merged.Next = variant;
            _merged.Add(cost, bits);
            return false;
        }
        int index = _merged.Cu[best].MergeIndex;
        SetMotion(ref cu, _merge[index]);
        FillTransformDepth(lcu, m.X, m.Y, depth, Math.Max(1, depth));
        PredictInter(lcu, m.X, m.Y, m.Width, true, false);
        QuantizeLcuResidual(true, false, m.X, m.Y, depth, lcu, true);
        if (Cbf.IsSet(cu.Cbf, depth, 0)) return false;
        PredictInter(lcu, m.X, m.Y, m.Width, false, true);
        QuantizeLcuResidual(false, true, m.X, m.Y, depth, lcu, true);
        if (Cbf.IsSetAny(cu.Cbf, depth)) return false;
        (cu.Type, cu.MergeIndex, cu.Skipped) = (CuType.Inter, (byte)index, true);
        _merged.Count = 0;
        _merged.Next = cu;
        _merged.Add(0, index);
        return true;
    }

    /// <summary>search_pu_inter_ref: searches the vector into one picture, for the lists that have it.</summary>
    private void SearchReference(ref MotionSearch m, ref CuInfo cu, Lcu lcu)
    {
        Span<int> places = [IndexInList(0, m.RefIndex), IndexInList(1, m.RefIndex)];
        int list = places[0] >= 0 ? 0 : 1;
        cu.Ref[list] = (byte)places[list];
        LoadPredictors(ref m, cu, lcu, list);

        // Start where the previous frame moved to.
        int startX = 0, startY = 0;
        ref CuInfo colocated = ref m.Ref.Cus.At(Tile.X + m.X + (m.Width >> 1), Tile.Y + m.Y + (m.Height >> 1));
        if (colocated.Type == CuType.Inter)
        {
            Mv mv = colocated.Mv[(colocated.MvDir & 1) != 0 ? 0 : 1];
            if (Frame.RefCounts[list] > 0)
            {
                int other = list;
                for (int i = 0; i < Frame.Refs.Count; i++)
                {
                    if (Frame.Refs[i].Poc > Frame.Poc) other = 1;
                }
                if ((colocated.MvDir & other + 1) == 0) other = 1 - other;
                int distance = m.Ref.Poc - m.Ref.RefPocs[m.Ref.RefLists[other][colocated.Ref[other]]];
                if (distance != 0) mv = Scale(mv, Frame.Poc - m.Ref.Poc, distance);
            }
            if (IsAllowed(m, mv.X, mv.Y)) (startX, startY) = (mv.X, mv.Y);
        }
        (m.BestX, m.BestY) = (startX, startY);
        SearchWholePixels(ref m, startX, startY);
        if (_cfg.SubpelLevel == 0 && m.Cost < double.MaxValue) SatdCost(ref m);

        for (; list < 2 && places[list] >= 0; list++)
        {
            if (m.Cost == double.MaxValue || !IsAllowed(m, m.BestX, m.BestY)) continue;
            Variants v = FromList(list);
            ref CuInfo variant = ref v.Next;
            variant = cu;
            (variant.Type, variant.Merged, variant.Skipped, variant.MvDir) = (CuType.Inter, false, false, (byte)(list + 1));
            variant.Ref[list] = (byte)places[list];
            variant.Mv[list] = new Mv(m.BestX, m.BestY);
            variant.MvCandidate[list] = (byte)SelectPredictor(m.First, m.Second, m.BestX, m.BestY);
            v.Add(m.Cost, m.Bits);
        }
    }

    private int IndexInList(int list, int reference) => Frame.RefLists[list].AsSpan(0, Frame.RefCounts[list]).IndexOf((byte)reference);

    private void LoadPredictors(ref MotionSearch m, in CuInfo cu, Lcu lcu, int list)
    {
        Span<Mv> two = stackalloc Mv[2];
        GetMvCandidates(m.X, m.Y, m.Width, m.Height, two, cu, lcu, list);
        (m.First, m.Second) = (two[0], two[1]);
    }

    /// <summary>Refines the best vectors of a list to fractions of pixels.</summary>
    private void Refine(ref MotionSearch m, int list, PartMode mode, int depth, Lcu lcu)
    {
        Variants v = FromList(list);
        int count = Math.Min(_cfg.RdLevel >= 4 ? 2 : 1, v.Count);
        if (_cfg.SubpelLevel > 0)
        {
            for (int i = 0; i < count; i++)
            {
                int key = v[i];
                ref CuInfo cu = ref v.Cu[key];
                int place = cu.Ref[list];
                m.RefIndex = Frame.RefLists[list][place];
                m.Ref = Frame.Refs[m.RefIndex];
                LoadPredictors(ref m, cu, lcu, list);
                (m.BestX, m.BestY) = (cu.Mv[list].X, cu.Mv[list].Y);
                // There must be room for a step.
                if (!IsAllowed(m, m.BestX + 3, m.BestY + 3) && !IsAllowed(m, m.BestX - 3, m.BestY - 3)) continue;
                SearchFractions(ref m);
                m.Cost += (list + place) * S.LambdaSqrt;
                m.Bits += list + place;
                if (!IsAllowed(m, m.BestX, m.BestY)) continue;
                cu.Mv[list] = new Mv(m.BestX, m.BestY);
                cu.MvCandidate[list] = (byte)SelectPredictor(m.First, m.Second, m.BestX, m.BestY);
                if (_cfg.RdLevel >= 3 && mode == PartMode.Size2Nx2N) ExactInterCost(m.X, m.Y, depth, ref cu, lcu, ref m.Cost, ref m.Bits);
                (v.Cost[key], v.Bits[key]) = (m.Cost, m.Bits);
            }
            // The others only have costs from SAD.
            for (int i = count; i < v.Count; i++) v.Cost[v[i]] = double.MaxValue;
        }
        v.Sort();
        v.Count = count;
    }

    // ---- Prediction from two pictures ----

    private void PredictTwice(in MotionSearch m, in CuInfo cu, Lcu lcu) => PredictPlaneTwice(ReferencePicture(0, cu.Ref[0]), ReferencePicture(1, cu.Ref[1]), 0,
        m.X, m.Y, m.Width, m.Height, cu.Mv, lcu.Rec.Y, (m.Y & 63) * 64 + (m.X & 63), 64);

    /// <summary>Adds the cost of the vectors to a variant with two pictures. The predictors are those of L1 for both, as in C.</summary>
    private void AddTwice(in MotionSearch m, ref CuInfo cu, double cost, Mv a, Mv b)
    {
        double bitsA = VectorBits(m, a.X, a.Y, 0), bitsB = VectorBits(m, b.X, b.Y, 0);
        cost += bitsA * S.LambdaSqrt;
        cost += bitsB * S.LambdaSqrt;
        int extra = cu.Ref[0] + cu.Ref[1] + 2;
        cost += S.LambdaSqrt * extra;
        for (int list = 0; list < 2; list++) cu.MvCandidate[list] = (byte)SelectPredictor(m.First, m.Second, cu.Mv[list].X, cu.Mv[list].Y);
        _fromBoth.Add(cost, bitsA + bitsB + extra);
    }

    /// <summary>Uses the best vectors of both lists together.</summary>
    private void CombineLists(ref MotionSearch m, in CuInfo cu, in CuInfo first, in CuInfo second, Lcu lcu)
    {
        ref CuInfo variant = ref _fromBoth.Next;
        // C leaves the type open, so that the exact cost does not count the bits of the motion.
        variant = cu;
        (variant.MvDir, variant.Merged, variant.Skipped) = (3, false, false);
        (variant.Ref[0], variant.Ref[1]) = (first.Ref[0], second.Ref[1]);
        (variant.Mv[0], variant.Mv[1]) = (first.Mv[0], second.Mv[1]);
        LoadPredictors(ref m, variant, lcu, 1);
        PredictTwice(m, variant, lcu);
        int offset = (m.Y & 63) * 64 + (m.X & 63);
        double cost = Pixels.Satd(lcu.Rec.Y, offset, 64, lcu.Source.Y, offset, 64, m.Width, m.Height);
        AddTwice(m, ref variant, cost, variant.Mv[0], variant.Mv[1]);
    }

    /// <summary>search_pu_inter_bipred: uses the vectors of all pairs of merge candidates.</summary>
    private void CombineMergeCandidates(ref MotionSearch m, Lcu lcu)
    {
        ReadOnlySpan<byte> firsts = [0, 1, 0, 2, 1, 2, 0, 3, 1, 3, 2, 3], seconds = [1, 0, 2, 0, 2, 1, 3, 0, 3, 1, 3, 2];
        int count = _cfg.MaxMerge, offset = (m.Y & 63) * 64 + (m.X & 63);
        byte[] source = PlaneOf(_source, 0, out int start, out _);
        for (int k = 0; k < Math.Min(count * (count - 1), 12); k++)
        {
            int i = firsts[k], j = seconds[k];
            if (i >= count || j >= count) break;
            ref MergeCandidate a = ref _merge[i], b = ref _merge[j];
            if ((a.Dir & 1) == 0 || (b.Dir & 2) == 0) continue;
            if (Frame.RefLists[0][a.Ref[0]] == Frame.RefLists[1][b.Ref[1]] && a.Mv[0] == b.Mv[1]) continue;
            ref CuInfo variant = ref _fromBoth.Next;
            variant = lcu.At(m.X & 63, m.Y & 63);
            (variant.MvDir, variant.Merged, variant.Skipped, variant.Type) = (3, false, false, CuType.Inter);
            (variant.Ref[0], variant.Ref[1]) = (a.Ref[0], b.Ref[1]);
            (variant.Mv[0], variant.Mv[1]) = (a.Mv[0], b.Mv[1]);
            LoadPredictors(ref m, variant, lcu, 1);
            if (!IsAllowed(m, a.Mv[0].X, a.Mv[0].Y) || !IsAllowed(m, b.Mv[1].X, b.Mv[1].Y)) continue;
            PredictTwice(m, variant, lcu);
            // C takes the width of the tile for the bytes per row of the picture, and the cost of a vector of the wrong candidate.
            double cost = Pixels.Satd(lcu.Rec.Y, offset, 64, source, start + m.Y * Tile.Width + m.X, Tile.Width, m.Width, m.Height);
            AddTwice(m, ref variant, cost, a.Mv[0], a.Mv[1]);
        }
    }

    // ---- Exact costs ----

    /// <summary>
    /// kvz_cu_cost_inter_rd2: codes a block with the given motion and compares it with one without residual. For merged blocks
    /// <paramref name="bits"/> comes with those of the merge index.
    /// </summary>
    private void ExactInterCost(int x, int y, int depth, ref CuInfo cu, Lcu lcu, ref double cost, ref double bits)
    {
        bool whole = cu.PartMode == PartMode.Size2Nx2N, mergedWhole = cu.Merged && whole;
        int transformDepth = whole ? Math.Max(1, depth) : depth + 1, size = 64 >> depth, px = x & 63, py = y & 63;
        FillTransformDepth(lcu, x, y, depth, transformDepth);
        Cabac before = _searchCabac;
        _searchCabac.Update = true;
        ref CuInfo own = ref lcu.At(px, py);
        own = cu;
        PredictInter(lcu, x, y, size, true, true);
        int luma = py * 64 + px, chroma = py / 2 * 32 + px / 2;
        double ssd = Pixels.Ssd(lcu.Source.Y, luma, 64, lcu.Rec.Y, luma, 64, size) * LumaWeight;
        double ssdU = Pixels.Ssd(lcu.Source.U, chroma, 32, lcu.Rec.U, chroma, 32, size / 2), ssdV = Pixels.Ssd(lcu.Source.V, chroma, 32, lcu.Rec.V, chroma, 32, size / 2);
        ssd += (ssdU + ssdV) * ChromaWeight;

        double codedBits = 0, plainBits;
        if (mergedWhole)
        {
            plainBits = _searchCabac.Cost(Ctx.Skip + SkipContext(lcu, x, y), 1) + bits;
            codedBits += CodingUnitBits(ref _searchCabac, x, y, depth, lcu, cu);
        }
        else
        {
            plainBits = CodingUnitBits(ref _searchCabac, x, y, depth, lcu, cu);
            codedBits += plainBits;
            codedBits += _searchCabac.Cost(Ctx.RootCbf, 1);
            plainBits += _searchCabac.Cost(Ctx.RootCbf, 0);
        }
        double plainCost = ssd + plainBits * S.Lambda;
        QuantizeLcuResidual(true, true, x, y, depth, ref cu, lcu);
        if (transformDepth == depth) own.Cbf = cu.Cbf;
        if (!Cbf.IsSetAny(cu.Cbf, depth))
        {
            cu.Cbf = 0;
            (cost, bits) = (plainCost, plainBits);
            _searchCabac = before;
            return;
        }
        cost = LumaRdCost(px, py, depth, cu, cu, lcu);
        cost += ChromaRdCost(px, py, depth, cu, cu, lcu);
        cost += codedBits * S.Lambda;
        bits = codedBits;
        if (plainCost < cost && !_cfg.Lossless)
        {
            cu.Cbf = 0;
            if (mergedWhole) cu.Skipped = true;
            (cost, bits) = (plainCost, plainBits);
        }
        _searchCabac = before;
    }
}
