// Port of the motion estimation of kvazaar src/search_inter.c and src/rdo.c (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC, project
// contributors). See licences/kvazaar.txt.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.Kvazaar;

internal sealed partial class CtuEncoder
{
    /// <summary>The prediction unit that is searched and the best vector so far (inter_search_info_t).</summary>
    private struct MotionSearch
    {
        /// <summary>Position in the tile.</summary>
        public int X, Y;
        public int Width, Height;
        public CodedPicture Ref;
        public int RefIndex;
        /// <summary>The predictors of the vector.</summary>
        public Mv First, Second;
        public byte[] Source;
        public int SourceOffset, SourceStride;
        public double Cost, Bits;
        /// <summary>The best vector in quarter pixels.</summary>
        public int BestX, BestY;
        /// <summary>Vectors in whole pixels from here on, and how many more, are allowed and stay inside of the picture.</summary>
        public int FirstX, FirstY;
        public uint MoreX, MoreY;
        public double LambdaSqrt;
    }

    private readonly MergeCandidate[] _merge = new MergeCandidate[MaxMergeCandidates];

    // ---- Costs of vectors ----

    private const double Tolerance = 0.001;

    /// <summary>
    /// fracmv_within_tile: whether a vector may be used. Frames that are encoded at the same time can only refer to finished pixels, a limit that
    /// also changes the output with one thread.
    /// </summary>
    private bool IsAllowed(in MotionSearch m, int x, int y)
    {
        bool luma = ((x | y) & 3) != 0, chroma = ((x | y) & 7) != 0;
        if (_control.Owf != 0 && _cfg.Wpp)
        {
            int extra = luma ? 4 : chroma ? 2 : 0;
            if (_cfg.Sao != SaoModes.None) extra += 10;
            else if (_cfg.Deblock) extra += 8;
            int right = ((m.X + m.Width + extra) * 4 + x) / 256 - m.X / 64, down = ((m.Y + m.Height + extra) * 4 + y) / 256 - m.Y / 64;
            if (down > EncoderControl.MaxInterRefLcu || right + down > 2 * EncoderControl.MaxInterRefLcu) return false;
        }
        if (_cfg.MvConstraint == MvConstraint.None) return true;
        int margin = _cfg.MvConstraint != MvConstraint.FrameAndTileMargin ? 0 : luma ? 16 : chroma ? 8 : 0;
        int left = m.X * 4 + x, top = m.Y * 4 + y;
        return left >= margin && top >= margin && Tile.Width * 4 - left - m.Width * 4 >= margin && Tile.Height * 4 - top - m.Height * 4 >= margin;
    }

    /// <summary>get_mvd_coding_cost: a fast estimate of the bits of a difference.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EstimateDifference(int x, int y)
    {
        x = Math.Abs(x);
        y = Math.Abs(y);
        return 4 + (x == 1 ? 1 : 0) + (y == 1 ? 1 : 0) + 2 * Math.Min(BitOperations.Log2((uint)x), 15) + 2 * Math.Min(BitOperations.Log2((uint)y), 15);
    }

    private static double DifferenceBits(in Cabac c, int x, int y)
    {
        Cabac copy = c;
        copy.OnlyCount = true;
        double bits = 0;
        EncodeMvDifference(ref copy, x, y, ref bits);
        return bits;
    }

    /// <summary>select_mv_cand: which predictor makes the vector cheaper.</summary>
    private int SelectPredictor(Mv first, Mv second, int x, int y)
    {
        if (first == second) return 0;
        if (!_cfg.MvRdo) return EstimateDifference(x - second.X, y - second.Y) < EstimateDifference(x - first.X, y - first.Y) ? 1 : 0;
        return DifferenceBits(S.Cabac, x - second.X, y - second.Y) < DifferenceBits(S.Cabac, x - first.X, y - first.Y) ? 1 : 0;
    }

    /// <summary>calc_mvd_cost and kvz_calc_mvd_cost_cabac: the bits of a vector in quarter pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double VectorBits(in MotionSearch m, int x, int y, int refIndex) => _cfg.MvRdo
        ? ExactVectorBits(m, x, y, refIndex)
        : EstimateVectorBits(m, x, y);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EstimateVectorBits(in MotionSearch m, int x, int y) =>
        Math.Min(EstimateDifference(x - m.First.X, y - m.First.Y), EstimateDifference(x - m.Second.X, y - m.Second.Y));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private double ExactVectorBits(in MotionSearch m, int x, int y, int refIndex)
    {
        Cabac c = _searchCabac;
        c.OnlyCount = true;
        double bits = 0;
        bool second = DifferenceBits(c, x - m.Second.X, y - m.Second.Y) < DifferenceBits(c, x - m.First.X, y - m.First.Y);
        Mv predictor = second ? m.Second : m.First;
        c.AddBits(Ctx.MergeFlag, 0, ref bits);
        int before = 0;
        for (int i = 0; i < Frame.Refs.Count; i++) before += Frame.Refs[i].Poc < Frame.Poc ? 1 : 0;
        EncodeReferenceIndex(ref c, refIndex, before, ref bits);
        EncodeMvDifference(ref c, x - predictor.X, y - predictor.Y, ref bits);
        c.AddUnaryMax(Ctx.MvpIndex, second ? 1u : 0, 1, 1, ref bits);
        return bits;
    }

    // ---- Search with whole pixels ----

    /// <summary>Finds the vectors that need no closer look.</summary>
    private void SetSimpleRange(ref MotionSearch m)
    {
        int firstX = -(m.X + Tile.X), firstY = -(m.Y + Tile.Y), lastX = _control.Width - m.Width + firstX, lastY = _control.Height - m.Height + firstY;
        if (_control.Owf != 0 && _cfg.Wpp)
        {
            // Both neighbours to the right and below may be used, see IsAllowed.
            int extra = 2 + (_cfg.Sao != SaoModes.None ? 10 : _cfg.Deblock ? 8 : 0);
            lastX = Math.Min(lastX, (m.X / 64 + 2) * 64 - 1 - m.X - m.Width - extra);
            lastY = Math.Min(lastY, (m.Y / 64 + 2) * 64 - 1 - m.Y - m.Height - extra);
        }
        bool none = _cfg.MvConstraint != MvConstraint.None || lastX < firstX || lastY < firstY;
        (m.FirstX, m.FirstY, m.LambdaSqrt) = (none ? int.MaxValue : firstX, firstY, S.LambdaSqrt);
        (m.MoreX, m.MoreY) = (none ? 0 : (uint)(lastX - firstX), none ? 0 : (uint)(lastY - firstY));
    }

    /// <summary>check_mv_cost: tries a vector in whole pixels.</summary>
    private bool Try(ref MotionSearch m, int x, int y)
    {
        CodedPicture picture = m.Ref;
        byte[] from = picture.Y;
        int at = m.X + Tile.X + x, row = m.Y + Tile.Y + y, stride = picture.Stride, offset = row * stride + at;
        if ((uint)(x - m.FirstX) > m.MoreX || (uint)(y - m.FirstY) > m.MoreY)
        {
            if (!IsAllowed(m, x * 4, y * 4)) return false;
            from = ReferenceBlock(picture, 0, at, row, m.Width, m.Height, 0, 0, out offset, out stride);
        }
        if (_cfg.MvRdo) return TryExact(ref m, x, y, from, offset, stride);
        double bits = EstimateVectorBits(m, x * 4, y * 4), vectorCost = bits * m.LambdaSqrt, room = m.Cost - vectorCost;
        if (room <= 0) return false;
        // No need to go on once the sum is above what is left for it.
        int limit = room >= int.MaxValue ? int.MaxValue : (int)room + 1;
        int sad = Pixels.Sad(m.Source, m.SourceOffset, m.SourceStride, from, offset, stride, m.Width, m.Height, limit);
        if (sad >= limit) return false;
        double cost = sad + vectorCost;
        if (cost + Tolerance >= m.Cost) return false;
        (m.BestX, m.BestY, m.Cost, m.Bits) = (x * 4, y * 4, cost, bits);
        return true;
    }

    private bool TryExact(ref MotionSearch m, int x, int y, byte[] from, int offset, int stride)
    {
        double cost = Pixels.Sad(m.Source, m.SourceOffset, m.SourceStride, from, offset, stride, m.Width, m.Height, int.MaxValue);
        if (cost + Tolerance >= m.Cost) return false;
        double bits = ExactVectorBits(m, x * 4, y * 4, m.RefIndex);
        cost += bits * m.LambdaSqrt;
        if (cost + Tolerance >= m.Cost) return false;
        (m.BestX, m.BestY, m.Cost, m.Bits) = (x * 4, y * 4, cost, bits);
        return true;
    }

    /// <summary>The vector of a merge candidate rounded to whole pixels; candidates with two vectors are not used.</summary>
    private static bool WholePixels(in MergeCandidate c, int round, out int x, out int y)
    {
        x = y = 0;
        if (c.Dir == 3) return false;
        Mv mv = c.Mv[c.Dir - 1];
        (x, y) = (mv.X + round >> 2, mv.Y + round >> 2);
        return true;
    }

    private bool IsInMerge(int x, int y)
    {
        for (int i = 0; i < _cfg.MaxMerge; i++)
        {
            if (WholePixels(_merge[i], 2, out int mx, out int my) && mx == x && my == y) return true;
        }
        return false;
    }

    /// <summary>select_starting_point: tries zero, a given vector and those of the merge candidates.</summary>
    private void SearchStart(ref MotionSearch m, int extraX, int extraY)
    {
        Try(ref m, 0, 0);
        extraX >>= 2;
        extraY >>= 2;
        if ((extraX != 0 || extraY != 0) && !IsInMerge(extraX, extraY)) Try(ref m, extraX, extraY);
        for (int i = 0; i < _cfg.MaxMerge; i++)
        {
            if (WholePixels(_merge[i], 2, out int x, out int y) && (x != 0 || y != 0)) Try(ref m, x, y);
        }
    }

    /// <summary>early_terminate: two rounds of a small diamond; true if they gain too little for a longer search.</summary>
    private bool EndsEarly(ref MotionSearch m)
    {
        ReadOnlySpan<sbyte> dx = [0, -1, 0, 1, 0, -1, 0], dy = [-1, 0, 1, 0, -1, 0, 0];
        int x = m.BestX >> 2, y = m.BestY >> 2, first = 0, last = 3;
        for (int round = 0; round < 2; round++)
        {
            double threshold = _cfg.EarlyTermination == EarlyTermination.Sensitive ? m.Cost * 0.95 : m.Cost;
            int best = 6;
            for (int i = first; i <= last; i++)
            {
                if (Try(ref m, x + dx[i], y + dy[i])) best = i;
            }
            x += dx[best];
            y += dy[best];
            if (m.Cost >= threshold) return true;
            first = (best + 3) % 4;
            last = first + 2;
        }
        return false;
    }

    /// <summary>kvz_tz_pattern_search with the diamond, the only pattern in use. Returns the distance if a point was better.</summary>
    private int TryDiamond(ref MotionSearch m, int distance, int x, int y, int bestDistance)
    {
        int half = distance / 2;
        ReadOnlySpan<int> dx = [0, distance, 0, -distance, half, half, -half, -half], dy = [distance, 0, -distance, 0, half, -half, -half, half];
        bool any = false;
        for (int i = 0; i < (distance == 1 ? 4 : 8); i++) any |= Try(ref m, x + dx[i], y + dy[i]);
        return any ? distance : bestDistance;
    }

    private void SearchTestZone(ref MotionSearch m)
    {
        const int Range = 96;
        int best = 0, startX = m.BestX >> 2, startY = m.BestY >> 2;
        for (int distance = 1, failed = 0; distance <= Range && failed < 3; distance *= 2)
        {
            best = TryDiamond(ref m, distance, startX, startY, best);
            if (best != distance) failed++;
        }
        if (startX != 0 || startY != 0)
        {
            for (int distance = 1, failed = 0; distance <= Range / 2 && failed < 3; distance *= 2)
            {
                best = TryDiamond(ref m, distance, 0, 0, best);
                if (best != distance) failed++;
            }
        }
        while (best > 0)
        {
            best = 0;
            (startX, startY) = (m.BestX >> 2, m.BestY >> 2);
            for (int distance = 1; distance <= Range; distance *= 2) best = TryDiamond(ref m, distance, startX, startY, best);
        }
    }

    private void SearchHexagon(ref MotionSearch m, uint steps)
    {
        // The first points come again at the end, so that three points in a row can start anywhere.
        ReadOnlySpan<sbyte> largeX = [0, 1, 2, 1, -1, -2, -1, 1, 2], largeY = [0, -2, 0, 2, 2, 0, -2, -2, 0];
        ReadOnlySpan<sbyte> smallX = [0, 0, -1, 1, 0, -1, 1, -1, 1], smallY = [0, -1, 0, 0, 1, -1, -1, 1, 1];
        int x = m.BestX >> 2, y = m.BestY >> 2, best = 0;
        for (int i = 1; i < 7; i++)
        {
            if (Try(ref m, x + largeX[i], y + largeY[i])) best = i;
        }
        while (best != 0 && steps != 0)
        {
            steps--;
            int start = best == 1 ? 6 : best == 8 ? 1 : best - 1;
            x += largeX[best];
            y += largeY[best];
            best = 0;
            for (int i = start; i < start + 3; i++)
            {
                if (Try(ref m, x + largeX[i], y + largeY[i])) best = i;
            }
        }
        for (int i = 1; i < 9; i++) Try(ref m, x + smallX[i], y + smallY[i]);
    }

    private void SearchDiamond(ref MotionSearch m, uint steps)
    {
        const int Centre = 4;
        ReadOnlySpan<sbyte> dx = [0, 1, 0, -1, 0], dy = [-1, 0, 1, 0, 0];
        int x = m.BestX >> 2, y = m.BestY >> 2, best = Centre;
        for (int i = 0; i < 5; i++)
        {
            if (Try(ref m, x + dx[i], y + dy[i])) best = i;
        }
        if (best == Centre) return;
        x += dx[best];
        y += dy[best];
        int from = Centre;
        bool found;
        do
        {
            found = false;
            if (steps > 0) steps--;
            for (int i = 0; i < 4; i++)
            {
                if (i == from || !Try(ref m, x + dx[i], y + dy[i])) continue;
                best = i;
                found = true;
            }
            if (!found) break;
            x += dx[best];
            y += dy[best];
            from = best ^ 3;
        }
        while (steps != 0);
    }

    /// <summary>search_mv_full: all vectors around zero, around the given vector and around the merge candidates.</summary>
    private void SearchFull(ref MotionSearch m, int range, int extraX, int extraY)
    {
        TryAround(ref m, 0, 0, range);
        extraX >>= 2;
        extraY >>= 2;
        if (!IsInMerge(extraX, extraY)) TryAround(ref m, extraX, extraY, range);
        for (int i = 0; i < _cfg.MaxMerge; i++)
        {
            if (!WholePixels(_merge[i], 0, out int cx, out int cy) || cx == 0 && cy == 0) continue;
            for (int y = cy - range; y <= cy + range; y++)
            {
                for (int x = cx - range; x <= cx + range; x++)
                {
                    if (!IsAllowed(m, x * 4, y * 4)) continue;
                    // Skip the areas that were searched already.
                    bool tested = false;
                    for (int j = -1; j < i && !tested; j++)
                    {
                        int ox = 0, oy = 0;
                        if (j >= 0 && !WholePixels(_merge[j], 0, out ox, out oy)) continue;
                        if (x < ox - range || x > ox + range || y < oy - range || y > oy + range) continue;
                        tested = true;
                        x = ox + range;
                    }
                    if (!tested) Try(ref m, x, y);
                }
            }
        }
    }

    private void TryAround(ref MotionSearch m, int cx, int cy, int range)
    {
        for (int y = cy - range; y <= cy + range; y++)
        {
            for (int x = cx - range; x <= cx + range; x++) Try(ref m, x, y);
        }
    }

    private void SearchWholePixels(ref MotionSearch m, int extraX, int extraY)
    {
        m.Cost = double.MaxValue;
        m.Bits = int.MaxValue;
        SearchStart(ref m, extraX, extraY);
        if (EndsEarly(ref m) && _cfg.EarlyTermination != EarlyTermination.Off) return;
        switch (_cfg.Search)
        {
            case SearchAlgorithm.TestZone: SearchTestZone(ref m); break;
            case SearchAlgorithm.Full64: SearchFull(ref m, 64, m.BestX, m.BestY); break;
            case SearchAlgorithm.Full or SearchAlgorithm.Full32: SearchFull(ref m, 32, m.BestX, m.BestY); break;
            case SearchAlgorithm.Full16: SearchFull(ref m, 16, m.BestX, m.BestY); break;
            case SearchAlgorithm.Full8: SearchFull(ref m, 8, m.BestX, m.BestY); break;
            case SearchAlgorithm.Diamond: SearchDiamond(ref m, _cfg.MaxSearchSteps); break;
            default: SearchHexagon(ref m, _cfg.MaxSearchSteps); break;
        }
    }

    /// <summary>Recalculates the cost with SATD if there is no search with fractions, which does it otherwise.</summary>
    private void SatdCost(ref MotionSearch m)
    {
        byte[] from = ReferenceBlock(m.Ref, 0, m.X + Tile.X + (m.BestX >> 2), m.Y + Tile.Y + (m.BestY >> 2), m.Width, m.Height, 0, 0, out int offset, out int stride);
        m.Cost = Pixels.Satd(m.Source, m.SourceOffset, m.SourceStride, from, offset, stride, m.Width, m.Height);
        m.Cost += m.Bits * S.LambdaSqrt;
    }

    // ---- Search with fractions ----

    private readonly byte[] _fractional = new byte[64 * 64 + 32];
    private readonly FractionalPlanes _planes = new();

    /// <summary>search_frac: refines the vector in up to four steps, half pixels and then quarter pixels, each first straight and then diagonal.</summary>
    private void SearchFractions(ref MotionSearch m)
    {
        ReadOnlySpan<sbyte> dx = [0, -1, 1, 0, 0, -1, 1, -1, 1], dy = [0, 0, 0, -1, 1, -1, -1, 1, 1];
        int level = _cfg.SubpelLevel, x = m.BestX >> 2, y = m.BestY >> 2, best = 0, next = 1;
        int left = m.X + Tile.X, top = m.Y + Tile.Y;

        byte[] from = ReferenceBlock(m.Ref, 0, left + x, top + y, m.Width, m.Height, 0, 0, out int offset, out int stride);
        // C adds the cost of the vector to an unsigned number, which cuts off the fraction.
        double bits = VectorBits(m, x * 4, y * 4, m.RefIndex);
        double cost = (uint)(Pixels.Satd(m.Source, m.SourceOffset, m.SourceStride, from, offset, stride, m.Width, m.Height) + bits * S.LambdaSqrt);
        int wholeX = x * 4, wholeY = y * 4;
        bool shared = Avx2.IsSupported;
        if (shared)
        {
            from = ReferenceBlock(m.Ref, 0, left + x, top + y, m.Width, m.Height, FractionalPlanes.Margin, FractionalPlanes.Margin, out offset, out stride);
            _planes.Start(from, offset, stride, m.Width, m.Height);
        }
        x *= 2;
        y *= 2;
        for (int step = 0; step < level; step++)
        {
            int unit = step < 2 ? 2 : 1;
            if (shared) _planes.Prepare(step, x * unit - wholeX, y * unit - wholeY);
            for (int i = next; i < next + 4; i++)
            {
                int qx = (x + dx[i]) * unit, qy = (y + dy[i]) * unit;
                if (!IsAllowed(m, qx, qy)) continue;
                if (shared) (from, stride) = (_planes.Get(step, dx[i], dy[i], out offset), FractionalPlanes.Stride);
                else
                {
                    from = ReferenceBlock(m.Ref, 0, left + (qx >> 2), top + (qy >> 2), m.Width, m.Height, 3, 4, out offset, out stride);
                    _dsp.Predict(_fractional, 0, 64, from, offset, stride, m.Width, m.Height, qx & 3, qy & 3, true);
                    (from, offset, stride) = (_fractional, 0, 64);
                }
                double tryBits = VectorBits(m, qx, qy, m.RefIndex);
                double tryCost = (uint)(Pixels.SatdOfQuad(from, offset, stride, m.Source, m.SourceOffset, m.SourceStride, m.Width, m.Height) + tryBits * S.LambdaSqrt);
                if (tryCost < cost) (cost, bits, best) = (tryCost, tryBits, i);
            }
            next += 4;
            if (step != 1 && step != level - 1) continue;
            x += dx[best];
            y += dy[best];
            if (step != Math.Min(level - 1, 1)) continue;
            x *= 2;
            y *= 2;
            (best, next) = (0, 1);
        }
        (m.BestX, m.BestY, m.Cost, m.Bits) = (x, y, cost, bits);
    }
}
