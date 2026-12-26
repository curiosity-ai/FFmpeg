// Port of libvpx vp8/encoder/mcomp.c and the prediction of vectors in vp8/encoder/rdopt.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using static SharpFF.Codec.LibVpx.Vp8Const;

namespace SharpFF.Codec.LibVpx;

/// <summary>Search of motion vectors.</summary>
internal sealed partial class Vp8BlockCoder
{
    private const int MaxFullPel = 255, MaxSearchSteps = 8, MaxFirstStep = 128;

    /// <summary>What the vectors of a search are for: a block of the macroblock.</summary>
    private readonly record struct SearchBlock(int Source, int Reference, int Width, int Height);

    /// <summary>A block at <paramref name="block"/>, the number of its first 4x4 block.</summary>
    private SearchBlock BlockAt(int block, int width, int height)
    {
        int row = block & 12, col = 4 * (block & 3);
        return new SearchBlock(row * 16 + col, _preY + row * _pre.YStride + col, width, height);
    }

    // --- costs ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int MvCost(int table, int difference) => _cost[table + difference];

    /// <summary>mvcost of a vector; negative differences cost as much as none, as in C.</summary>
    private int VectorCost(Mv mv, Mv reference) =>
        MvCost(Vp8ModeCosts.MvRow, Math.Clamp(mv.Row - reference.Row >> 1, 0, 2 * MvMax + 1)) + MvCost(Vp8ModeCosts.MvCol, Math.Clamp(mv.Col - reference.Col >> 1, 0, 2 * MvMax + 1));

    /// <summary>vp8_mv_bit_cost.</summary>
    private int MvBitCost(Mv mv, Mv reference, int weight) => VectorCost(mv, reference) * weight >> 7;

    /// <summary>mv_err_cost.</summary>
    private int MvErrorCost(Mv mv, Mv reference) => VectorCost(mv, reference) * ErrorPerBit + 128 >> 8;

    /// <summary>mvsad_err_cost, for vectors in whole samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint MvSadCost(int row, int col, int centerRow, int centerCol, int sadPerBit)
    {
        int[] t = _cost;
        int r = Vp8ModeCosts.SadRow + row - centerRow, c = Vp8ModeCosts.SadCol + col - centerCol;
        // C reads any memory for differences that only occur in very large pictures
        int cost = ((uint)r < (uint)t.Length ? t[r] : 0) + ((uint)c < (uint)t.Length ? t[c] : 0);
        return (uint)(cost * sadPerBit + 128 >> 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Sad(in SearchBlock b, int o) => (uint)VpxDsp.Sad(Mb, b.Source, 16, _pre.Data, o, _pre.YStride, b.Width, b.Height);

    private static Mv ToEighths(int row, int col) => new(Math.Clamp(row * 8, short.MinValue, short.MaxValue), Math.Clamp(col * 8, short.MinValue, short.MaxValue));

    /// <summary>The error that a search in whole samples returns: variance and cost of the vector.</summary>
    private int SearchError(in SearchBlock b, int o, int row, int col, Mv center)
    {
        uint variance = VpxDsp.Variance(Mb, b.Source, 16, _pre.Data, o, _pre.YStride, b.Width, b.Height, out uint sse);
        return (int)(_searchBySse ? sse : variance) + MvErrorCost(ToEighths(row, col), center);
    }

    private Mv ClampFull(Mv mv) => new(Math.Clamp((int)mv.Row, _limits.RowMin, _limits.RowMax), Math.Clamp((int)mv.Col, _limits.ColMin, _limits.ColMax));

    // --- searches in whole samples ---

    private static ReadOnlySpan<sbyte> StepRow => [-1, 1, 0, 0, -1, -1, 1, 1];
    private static ReadOnlySpan<sbyte> StepCol => [0, 0, -1, 1, -1, 1, -1, 1];

    /// <summary>Adds the costs of the vectors to the differences of the eight sites of a step; the first of the best ones, or -1 when none is better than before.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Closest(in Vector256<int> sads, int row, int col, int size, int sadPerBit, ref uint bestSad)
    {
        int[] t = _cost;
        int r = Vp8ModeCosts.SadRow + row, c = Vp8ModeCosts.SadCol + col;
        var parts = Vector256.Create(At(t, r - size), At(t, r), At(t, r + size), 0, At(t, c - size), At(t, c), At(t, c + size), 0);
        var bits = Vector256.Shuffle(parts, Vector256.Create(0, 2, 1, 1, 0, 0, 2, 2)) + Vector256.Shuffle(parts, Vector256.Create(5, 5, 4, 6, 4, 6, 4, 6));
        var sums = sads + (bits * sadPerBit + Vector256.Create(128) >> 8);
        // the number of the site decides between equal ones
        var keys = (sums << 3) + Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7);
        var m = Vector128.Min(keys.GetLower(), keys.GetUpper());
        m = Vector128.Min(m, Vector128.Shuffle(m, Vector128.Create(2, 3, 0, 1)));
        int key = Math.Min(m.ToScalar(), m.GetElement(1));
        if ((uint)(key >> 3) >= bestSad) return -1;
        bestSad = (uint)(key >> 3);
        return key & 7;

        // C reads any memory for differences that only occur in very large pictures
        static int At(int[] t, int i) => (uint)i < (uint)t.Length ? t[i] : 0;
    }

    /// <summary>vp8_diamond_search_sad with the 8 positions of vp8_init3smotion_compensation in each step.</summary>
    /// <param name="start">Is clamped to the picture.</param>
    /// <param name="zeros">Steps that did not move away from the start.</param>
    private int DiamondSearch(in SearchBlock b, ref Mv start, out Mv best, int firstStep, int sadPerBit, out int zeros, Mv center)
    {
        start = ClampFull(start);
        int row = start.Row, col = start.Col, cr = center.Row >> 3, cc = center.Col >> 3, stride = _pre.YStride;
        int origin = b.Reference + row * stride + col, o = origin, bestSite = -1, lastSite = -1;
        uint bestSad = Sad(b, o) + MvSadCost(row, col, cr, cc, sadPerBit);
        var limits = _limits;
        byte[] data = _pre.Data;
        zeros = 0;
        Vector256<int> sads = default;
        // C numbers the sites from the centre of all of them, which is the same as numbering the steps from 0
        for (int step = 0, size = MaxFirstStep >> firstStep; size > 0; step++, size >>= 1)
        {
            int first = 8 * step;
            if (row - size > limits.RowMin && row + size < limits.RowMax && col - size > limits.ColMin && col + size < limits.ColMax)
            {
                int limit = (int)Math.Min(bestSad, int.MaxValue >> 3);
                if (!VpxDsp.SadNear(Mb, b.Source, 16, data, o, stride, size, 1, b.Width, b.Height, ref sads))
                {
                    int up = o - size * stride, down = o + size * stride;
                    var near = VpxDsp.Sad4(Mb, b.Source, 16, data, Vector128.Create(up, down, o - size, o + size), stride, b.Width, b.Height, limit);
                    sads = Vector256.Create(near, VpxDsp.Sad4(Mb, b.Source, 16, data, Vector128.Create(up - size, up + size, down - size, down + size), stride, b.Width, b.Height, limit));
                }
                if (Vector256.LessThanAny(sads, Vector256.Create(limit)))
                {
                    int site = Closest(sads, row - cr, col - cc, size, sadPerBit, ref bestSad);
                    if (site >= 0) bestSite = first + site;
                }
            }
            else
                for (int i = 0; i < 8; i++)
                {
                    int r = row + StepRow[i] * size, c = col + StepCol[i] * size;
                    if (c <= limits.ColMin || c >= limits.ColMax || r <= limits.RowMin || r >= limits.RowMax) continue;
                    uint sad = Sad(b, b.Reference + r * stride + c);
                    if (sad >= bestSad) continue;
                    sad += MvSadCost(r, c, cr, cc, sadPerBit);
                    if (sad >= bestSad) continue;
                    bestSad = sad;
                    bestSite = first + i;
                }
            if (bestSite != lastSite)
            {
                row += StepRow[bestSite - first] * size;
                col += StepCol[bestSite - first] * size;
                o = b.Reference + row * stride + col;
                lastSite = bestSite;
            }
            else if (o == origin) zeros++;
        }
        best = new Mv(row, col);
        return SearchError(b, o, row, col, center);
    }

    /// <summary>
    /// The diamond searches from one step size on, each leaving out those that the one before showed to find nothing; <paramref name="refine"/> tells whether
    /// a refining search makes sense.
    /// </summary>
    private int FullDiamond(in SearchBlock b, ref Mv start, out Mv best, int firstStep, int furtherSteps, int sadPerBit, Mv center, out bool refine)
    {
        int error = DiamondSearch(b, ref start, out best, firstStep, sadPerBit, out int n, center), zeros = 0;
        refine = n <= furtherSteps;
        while (n < furtherSteps)
        {
            n++;
            if (zeros != 0)
            {
                zeros--;
                continue;
            }
            int e = DiamondSearch(b, ref start, out var mv, firstStep + n, sadPerBit, out zeros, center);
            if (zeros > furtherSteps - n) refine = false;
            if (e >= error) continue;
            error = e;
            best = mv;
        }
        return error;
    }

    private static ReadOnlySpan<sbyte> NeighbourRow => [-1, 0, 0, 1];
    private static ReadOnlySpan<sbyte> NeighbourCol => [0, -1, 1, 0];

    /// <summary>vp8_refining_search_sad.</summary>
    private int RefiningSearch(in SearchBlock b, ref Mv mv, int sadPerBit, int range, Mv center)
    {
        int row = mv.Row, col = mv.Col, cr = center.Row >> 3, cc = center.Col >> 3, stride = _pre.YStride, o = b.Reference + row * stride + col;
        uint bestSad = Sad(b, o) + MvSadCost(row, col, cr, cc, sadPerBit);
        for (int i = 0; i < range; i++)
        {
            int site = -1;
            Vector128<int> sads = default;
            bool inside = row - 1 > _limits.RowMin && row + 1 < _limits.RowMax && col - 1 > _limits.ColMin && col + 1 < _limits.ColMax;
            if (inside) sads = VpxDsp.Sad4(Mb, b.Source, 16, _pre.Data, Vector128.Create(o - stride, o - 1, o + 1, o + stride), stride, b.Width, b.Height);
            for (int j = 0; j < 4; j++)
            {
                int r = row + NeighbourRow[j], c = col + NeighbourCol[j];
                if (!inside && (c <= _limits.ColMin || c >= _limits.ColMax || r <= _limits.RowMin || r >= _limits.RowMax)) continue;
                uint sad = inside ? (uint)sads[j] : Sad(b, b.Reference + r * stride + c);
                if (sad >= bestSad) continue;
                sad += MvSadCost(r, c, cr, cc, sadPerBit);
                if (sad >= bestSad) continue;
                bestSad = sad;
                site = j;
            }
            if (site < 0) break;
            row += NeighbourRow[site];
            col += NeighbourCol[site];
            o = b.Reference + row * stride + col;
        }
        mv = new Mv(row, col);
        return SearchError(b, o, row, col, center);
    }

    /// <summary>vp8_full_search_sad.</summary>
    private int FullSearch(in SearchBlock b, Mv start, out Mv best, int sadPerBit, int distance, Mv center)
    {
        int cr = center.Row >> 3, cc = center.Col >> 3, stride = _pre.YStride, bestRow = start.Row, bestCol = start.Col;
        uint bestSad = Sad(b, b.Reference + bestRow * stride + bestCol) + MvSadCost(bestRow, bestCol, cr, cc, sadPerBit);
        int colMin = Math.Max(start.Col - distance, _limits.ColMin), colMax = Math.Min(start.Col + distance, _limits.ColMax);
        int rowMin = Math.Max(start.Row - distance, _limits.RowMin), rowMax = Math.Min(start.Row + distance, _limits.RowMax);
        for (int r = rowMin; r < rowMax; r++)
        {
            int c = colMin, o = b.Reference + r * stride;
            for (; c < colMax; c++)
            {
                Vector128<int> sads = default;
                int n = 1;
                if (c + 4 <= colMax)
                {
                    sads = VpxDsp.Sad4(Mb, b.Source, 16, _pre.Data, Vector128.Create(o + c, o + c + 1, o + c + 2, o + c + 3), stride, b.Width, b.Height, (int)Math.Min(bestSad, int.MaxValue));
                    n = 4;
                }
                else sads = Vector128.CreateScalar((int)Sad(b, o + c));
                for (int i = 0; i < n; i++)
                {
                    uint sad = (uint)sads[i];
                    if (sad >= bestSad) continue;
                    sad += MvSadCost(r, c + i, cr, cc, sadPerBit);
                    if (sad >= bestSad) continue;
                    bestSad = sad;
                    (bestRow, bestCol) = (r, c + i);
                }
                c += n - 1;
            }
        }
        best = new Mv(bestRow, bestCol);
        return SearchError(b, b.Reference + bestRow * stride + bestCol, bestRow, bestCol, center);
    }

    // The hexagon, then for the direction last taken the three points not looked at yet, then the four neighbours.
    private static ReadOnlySpan<sbyte> HexRow => [-1, 1, 2, 1, -1, -2];
    private static ReadOnlySpan<sbyte> HexCol => [-2, -2, 0, 2, 2, 0];

    /// <summary>One round of vp8_hex_search over some of the points; returns the best one or -1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int TryPoints(in SearchBlock b, ReadOnlySpan<sbyte> rows, ReadOnlySpan<sbyte> cols, int first, int count, int row, int col, int cr, int cc, int sadPerBit, ref uint bestSad)
    {
        int site = -1, stride = _pre.YStride;
        if (col - 2 >= _limits.ColMin && col + 2 <= _limits.ColMax && row - 2 >= _limits.RowMin && row + 2 <= _limits.RowMax)
            return TryInside(b, rows, cols, first, count, row, col, cr, cc, sadPerBit, ref bestSad);
        for (int i = 0; i < count; i++)
        {
            int k = first + i;
            if (k >= 6) k -= 6;
            int r = row + rows[k], c = col + cols[k];
            if (c < _limits.ColMin || c > _limits.ColMax || r < _limits.RowMin || r > _limits.RowMax) continue;
            uint sad = Sad(b, b.Reference + r * stride + c);
            if (sad >= bestSad) continue;
            sad += MvSadCost(r, c, cr, cc, sadPerBit);
            if (sad >= bestSad) continue;
            bestSad = sad;
            site = k;
        }
        return site;
    }

    /// <summary>The same where all points can be compared, four at a time.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int TryInside(in SearchBlock b, ReadOnlySpan<sbyte> rows, ReadOnlySpan<sbyte> cols, int first, int count, int row, int col, int cr, int cc, int sadPerBit, ref uint bestSad)
    {
        int site = -1, stride = _pre.YStride, o = b.Reference + row * stride + col;
        for (int i = 0; i < count; i += 4)
        {
            // the last one is repeated when there are fewer than four left
            var at = Vector128.Create(At(rows, cols, i), At(rows, cols, Math.Min(i + 1, count - 1)), At(rows, cols, Math.Min(i + 2, count - 1)), At(rows, cols, Math.Min(i + 3, count - 1)));
            var sads = VpxDsp.Sad4(Mb, b.Source, 16, _pre.Data, at, stride, b.Width, b.Height, (int)Math.Min(bestSad, int.MaxValue));
            uint better = Vector128.LessThan(sads.AsUInt32(), Vector128.Create(bestSad)).ExtractMostSignificantBits();
            for (; better != 0; better &= better - 1)
            {
                int t = BitOperations.TrailingZeroCount(better), k = Site(i + t);
                uint sad = (uint)sads[t];
                if (i + t >= count || sad >= bestSad) continue;
                sad += MvSadCost(row + rows[k], col + cols[k], cr, cc, sadPerBit);
                if (sad >= bestSad) continue;
                bestSad = sad;
                site = k;
            }
        }
        return site;

        int Site(int i) => first + i >= 6 ? first + i - 6 : first + i;

        int At(ReadOnlySpan<sbyte> rows, ReadOnlySpan<sbyte> cols, int i)
        {
            int k = Site(i);
            return o + rows[k] * stride + cols[k];
        }
    }

    private static ReadOnlySpan<sbyte> CrossRow => [0, -1, 1, 0];
    private static ReadOnlySpan<sbyte> CrossCol => [-1, 0, 0, 1];

    /// <summary>vp8_hex_search.</summary>
    private int HexSearch(in SearchBlock b, Mv start, out Mv best, int sadPerBit, Mv center)
    {
        start = ClampFull(start);
        int row = start.Row, col = start.Col, cr = center.Row >> 3, cc = center.Col >> 3;
        uint bestSad = Sad(b, b.Reference + row * _pre.YStride + col) + MvSadCost(row, col, cr, cc, sadPerBit);
        int site = TryPoints(b, HexRow, HexCol, 0, 6, row, col, cr, cc, sadPerBit, ref bestSad);
        for (int j = 1; site >= 0; j++)
        {
            row += HexRow[site];
            col += HexCol[site];
            if (j == 127) break;
            site = TryPoints(b, HexRow, HexCol, site == 0 ? 5 : site - 1, 3, row, col, cr, cc, sadPerBit, ref bestSad);
        }
        for (int j = 0; j < 8; j++)
        {
            site = TryPoints(b, CrossRow, CrossCol, 0, 4, row, col, cr, cc, sadPerBit, ref bestSad);
            if (site < 0) break;
            row += CrossRow[site];
            col += CrossCol[site];
        }
        best = new Mv(row, col);
        return (int)bestSad;
    }

    // --- between samples ---

    /// <summary>vpx_sub_pixel_variance: the variance at a position in eighths, the filter being bilinear.</summary>
    private uint SubPixelVariance(byte[] reference, int o, int stride, int x, int y, byte[] source, int s, int ss, int w, int h, out uint sse)
    {
        if ((x | y) == 0) return VpxDsp.Variance(reference, o, stride, source, s, ss, w, h, out sse);
        VpxDsp.SubpelVariance(reference, o, stride, x, y, source, s, ss, w, h, null, out sse, out int sum);
        return sse - (uint)((long)sum * sum >> BitOperations.Log2((uint)(w * h)));
    }

    /// <summary>The variance for a vector in eighths of a sample.</summary>
    private int VarianceAt(in SearchBlock b, int row, int col, out uint sse) =>
        (int)SubPixelVariance(_pre.Data, b.Reference + (row >> 3) * _pre.YStride + (col >> 3), _pre.YStride, col & 7, row & 7, Mb, b.Source, 16, b.Width, b.Height, out sse);

    /// <summary>The variances <paramref name="step"/> eighths of a sample at the left, at the right, above and below of a position.</summary>
    private void Around(in SearchBlock b, int row, int col, int step, ref Vector128<uint> squares, ref Vector128<uint> variances) =>
        VpxDsp.SubpelCross(_pre.Data, b.Reference + (row >> 3) * _pre.YStride + (col >> 3), _pre.YStride, col & 7, row & 7, step, Mb, b.Source, 16, b.Width, b.Height, 0, ref squares, ref variances);

    /// <summary>The function find_fractional_mv_step points to: from a vector in whole samples to one in eighths. Returns the error.</summary>
    private int RefineFraction(in SearchBlock b, ref Mv mv, Mv reference, ref int distortion, ref uint sse)
    {
        ref var sf = ref _enc.Sf;
        if (_enc.FullPixel || !(sf.IterativeSubPixel || sf.QuarterPixelSearch || sf.HalfPixelSearch))
        {
            mv = ToEighths(mv.Row, mv.Col);
            return 0;
        }
        if (sf.IterativeSubPixel) return RefineIteratively(b, ref mv, reference, ref distortion, ref sse);
        return RefineByStep(b, ref mv, reference, ref distortion, ref sse, sf.QuarterPixelSearch);
    }

    /// <summary>The state of vp8_find_best_sub_pixel_step_iteratively, in quarter samples.</summary>
    private ref struct FractionSearch
    {
        public int Row, Col, ReferenceRow, ReferenceCol, MinRow, MaxRow, MinCol, MaxCol, Distortion;
        public uint Best, Sse;
    }

    /// <summary>CHECK_BETTER.</summary>
    private uint TryFraction(in SearchBlock b, ref FractionSearch f, int row, int col)
    {
        if (col < f.MinCol || col > f.MaxCol || row < f.MinRow || row > f.MaxRow) return uint.MaxValue;
        int variance = VarianceAt(b, row * 2, col * 2, out uint sse);
        return KeepFraction(ref f, row, col, variance, sse);
    }

    private uint KeepFraction(ref FractionSearch f, int row, int col, int variance, uint sse)
    {
        uint error = (uint)(((MvCost(Vp8ModeCosts.MvRow, row - f.ReferenceRow) + MvCost(Vp8ModeCosts.MvCol, col - f.ReferenceCol)) * ErrorPerBit + 128 >> 8) + variance);
        if (error < f.Best) (f.Best, f.Row, f.Col, f.Distortion, f.Sse) = (error, row, col, variance, sse);
        return error;
    }

    private int RefineIteratively(in SearchBlock b, ref Mv mv, Mv reference, ref int distortion, ref uint sse)
    {
        var f = new FractionSearch { Row = mv.Row * 4, Col = mv.Col * 4, ReferenceRow = reference.Row >> 1, ReferenceCol = reference.Col >> 1 };
        f.MinCol = Math.Max(_limits.ColMin * 4, f.ReferenceCol - MvMax);
        f.MaxCol = Math.Min(_limits.ColMax * 4, f.ReferenceCol + MvMax);
        f.MinRow = Math.Max(_limits.RowMin * 4, f.ReferenceRow - MvMax);
        f.MaxRow = Math.Min(_limits.RowMax * 4, f.ReferenceRow + MvMax);
        f.Distortion = VarianceAt(b, mv.Row * 8, mv.Col * 8, out f.Sse);
        f.Best = (uint)(f.Distortion + MvErrorCost(ToEighths(mv.Row, mv.Col), reference));
        int row = f.Row, col = f.Col;
        for (int step = 2; step > 0; step--)
            for (int i = 0; i < 3; i++)
            {
                uint left, right, up, down;
                if (col - step >= f.MinCol && col + step <= f.MaxCol && row - step >= f.MinRow && row + step <= f.MaxRow)
                {
                    Vector128<uint> squares = default, variances = default;
                    Around(b, row * 2, col * 2, step * 2, ref squares, ref variances);
                    left = KeepFraction(ref f, row, col - step, (int)variances.ToScalar(), squares.ToScalar());
                    right = KeepFraction(ref f, row, col + step, (int)variances.GetElement(1), squares.GetElement(1));
                    up = KeepFraction(ref f, row - step, col, (int)variances.GetElement(2), squares.GetElement(2));
                    down = KeepFraction(ref f, row + step, col, (int)variances.GetElement(3), squares.GetElement(3));
                }
                else
                {
                    left = TryFraction(b, ref f, row, col - step);
                    right = TryFraction(b, ref f, row, col + step);
                    up = TryFraction(b, ref f, row - step, col);
                    down = TryFraction(b, ref f, row + step, col);
                }
                TryFraction(b, ref f, up < down ? row - step : row + step, left < right ? col - step : col + step);
                if (row == f.Row && col == f.Col) break;
                (row, col) = (f.Row, f.Col);
            }
        (distortion, sse) = (f.Distortion, f.Sse);
        mv = new Mv(Math.Clamp(f.Row * 2, short.MinValue, short.MaxValue), Math.Clamp(f.Col * 2, short.MinValue, short.MaxValue));
        // too far for being coded
        if (Math.Abs(mv.Col - reference.Col) > MaxFullPel << 3 || Math.Abs(mv.Row - reference.Row) > MaxFullPel << 3) return int.MaxValue;
        return (int)f.Best;
    }

    /// <summary>vp8_find_best_sub_pixel_step and vp8_find_best_half_pixel_step: one step of half a sample and one of a quarter.</summary>
    private int RefineByStep(in SearchBlock b, ref Mv mv, Mv reference, ref int distortion, ref uint sse, bool quarter)
    {
        mv = ToEighths(mv.Row, mv.Col);
        distortion = VarianceAt(b, mv.Row, mv.Col, out sse);
        int best = distortion + MvErrorCost(mv, reference);
        for (int step = 4; step >= (quarter ? 2 : 4); step >>= 1)
        {
            var start = mv;
            Vector128<uint> squares = default, variances = default;
            Around(b, start.Row, start.Col, step, ref squares, ref variances);
            int left = KeepStep((int)variances.ToScalar(), squares.ToScalar(), new Mv(start.Row, start.Col - step), reference, ref best, ref mv, ref distortion, ref sse);
            int right = KeepStep((int)variances.GetElement(1), squares.GetElement(1), new Mv(start.Row, start.Col + step), reference, ref best, ref mv, ref distortion, ref sse);
            int up = KeepStep((int)variances.GetElement(2), squares.GetElement(2), new Mv(start.Row - step, start.Col), reference, ref best, ref mv, ref distortion, ref sse);
            int down = KeepStep((int)variances.GetElement(3), squares.GetElement(3), new Mv(start.Row + step, start.Col), reference, ref best, ref mv, ref distortion, ref sse);
            TryStep(b, new Mv(up < down ? start.Row - step : start.Row + step, left < right ? start.Col - step : start.Col + step), reference, ref best, ref mv, ref distortion, ref sse);
        }
        return best;
    }

    private int TryStep(in SearchBlock b, Mv mv, Mv reference, ref int best, ref Mv bestMv, ref int distortion, ref uint sse)
    {
        int variance = VarianceAt(b, mv.Row, mv.Col, out uint s);
        return KeepStep(variance, s, mv, reference, ref best, ref bestMv, ref distortion, ref sse);
    }

    private int KeepStep(int variance, uint s, Mv mv, Mv reference, ref int best, ref Mv bestMv, ref int distortion, ref uint sse)
    {
        int error = variance + MvErrorCost(mv, reference);
        if (error < best) (best, bestMv, distortion, sse) = (error, mv, variance, s);
        return error;
    }

    // --- prediction of the vector ---

    /// <summary>vp8_cal_sad: which macroblock around this one, in this and in the last picture, looks most like it.</summary>
    private void SortNeighbours(Span<int> order)
    {
        const int none = int.MaxValue;
        Span<int> sad = stackalloc int[8];
        var e = _enc;
        int stride = _dst.YStride;
        int Of(VpxFrame f, int o) => VpxDsp.Sad(Mb, 0, 16, f.Data, o, f.YStride, 16, 16);
        sad[0] = _haveTop ? Of(_dst, _dstY - 16 * stride) : none;
        sad[1] = _haveLeft ? Of(_dst, _dstY - 16) : none;
        sad[2] = _haveTop && _haveLeft ? Of(_dst, _dstY - 16 * stride - 16) : none;
        int count = 3;
        if (e.LastFrameType != KeyFrame)
        {
            var last = e.Frames[e.LastIndex];
            int o = last.YOff + 16 * (_row * last.YStride + _col);
            sad[3] = Of(last, o);
            sad[4] = _haveTop ? Of(last, o - 16 * last.YStride) : none;
            sad[5] = _haveLeft ? Of(last, o - 16) : none;
            sad[6] = _col < e.MbCols - 1 ? Of(last, o + 16) : none;
            sad[7] = _row < e.MbRows - 1 ? Of(last, o + 16 * last.YStride) : none;
            count = 8;
        }
        for (int i = 0; i < 8; i++) order[i] = i;
        for (int i = 1; i < count; i++)
        {
            int s = sad[i], n = order[i], j = i;
            for (; j > 0 && sad[j - 1] > s; j--) (sad[j], order[j]) = (sad[j - 1], order[j - 1]);
            (sad[j], order[j]) = (s, n);
        }
    }

    /// <summary>vp8_mv_pred; <paramref name="range"/> is the first step for the search.</summary>
    private Mv PredictMv(int reference, ReadOnlySpan<int> order, ref int range)
    {
        Span<Mv> mvs = stackalloc Mv[8];
        Span<int> refs = stackalloc int[8];
        mvs.Clear();
        refs.Clear();
        var e = _enc;
        int[] bias = e.SignBias;
        int own = bias[reference], count = 3;
        for (int i = 0; i < 3; i++)
        {
            var m = e.Modes[i switch { 0 => _modeIndex - e.ModeStride, 1 => _modeIndex - 1, _ => _modeIndex - e.ModeStride - 1 }];
            if (m.RefFrame == IntraFrame) continue;
            refs[i] = m.RefFrame;
            mvs[i] = bias[m.RefFrame] != own ? -m.Mv : m.Mv;
        }
        if (e.LastFrameType != KeyFrame)
        {
            count = 8;
            int stride = e.ModeStride + 1, at = (_row + 1) * stride + _col + 1;
            for (int i = 3; i < 8; i++)
            {
                int o = at + i switch { 3 => 0, 4 => -stride, 5 => -1, 6 => 1, _ => stride };
                if (e.LfRefFrame[o] == IntraFrame) continue;
                refs[i] = e.LfRefFrame[o];
                mvs[i] = e.LfRefFrameSignBias[o] != own ? -e.LfMv[o] : e.LfMv[o];
            }
        }
        for (int i = 0; i < count; i++)
        {
            if (refs[order[i]] != reference) continue;
            range = i < 3 ? 3 : 2;
            return _edges.Clamp(mvs[order[i]]);
        }
        // the median of all
        Span<int> rows = stackalloc int[8], cols = stackalloc int[8];
        for (int i = 0; i < count; i++) (rows[i], cols[i]) = (mvs[i].Row, mvs[i].Col);
        rows[..count].Sort();
        cols[..count].Sort();
        range = 0;
        return _edges.Clamp(new Mv(rows[count / 2], cols[count / 2]));
    }

    // --- what both mode decisions share ---

    private readonly Vp8CodedNeighbours _near = new();
    /// <summary>For each sign bias the vectors of the modes, and the reference of the new ones.</summary>
    private readonly Mv[] _modeMvs = new Mv[2 * 10], _bestRefMvs = new Mv[2];
    private int _signBias;
    private Mv _bestRef;
    private readonly int[] _references = new int[4];

    /// <summary>get_reference_search_order and vp8_find_near_mvs_bias.</summary>
    private void FindReferences()
    {
        int n = 0, flags = _enc.RefFrameFlags;
        _references[n++] = IntraFrame;
        if ((flags & LastFlag) != 0) _references[n++] = LastFrame;
        if ((flags & GoldFlag) != 0) _references[n++] = GoldenFrame;
        if ((flags & AltFlag) != 0) _references[n++] = AltrefFrame;
        for (; n < 4; n++) _references[n] = -1;
        Array.Clear(_modeMvs);
        _signBias = 0;
        _bestRef = default;
        if (_references[1] <= 0) return;
        _near.Find(_enc, _modeIndex, _references[1]);
        int bias = _enc.SignBias[_references[1]], own = 10 * bias, other = 10 - own;
        _modeMvs[own + NearestMv] = _edges.Clamp(_near.Nearest);
        _modeMvs[own + NearMv] = _edges.Clamp(_near.Near);
        _bestRefMvs[bias] = _edges.Clamp(_near.Best);
        _modeMvs[other + NearestMv] = _edges.Clamp(-_near.Nearest);
        _modeMvs[other + NearMv] = _edges.Clamp(-_near.Near);
        _bestRefMvs[1 - bias] = _edges.Clamp(-_near.Best);
        _signBias = bias;
        _bestRef = _bestRefMvs[bias];
    }

    private void SelectBias(int reference)
    {
        if (_signBias == _enc.SignBias[reference]) return;
        _signBias = _enc.SignBias[reference];
        _bestRef = _bestRefMvs[_signBias];
    }

    /// <summary>vp8_cost_mv_ref.</summary>
    private int ModeCost(int mode)
    {
        var counts = _near.Counts;
        var contexts = Vp8EncTables.ModeContexts;
        int p0 = contexts[4 * counts[0]], p1 = contexts[4 * counts[1] + 1], p2 = contexts[4 * counts[2] + 2], p3 = contexts[4 * counts[3] + 3];
        if (mode == ZeroMv) return Vp8Cost.Zero(p0);
        if (mode == NearestMv) return Vp8Cost.One(p0) + Vp8Cost.Zero(p1);
        if (mode == NearMv) return Vp8Cost.One(p0) + Vp8Cost.One(p1) + Vp8Cost.Zero(p2);
        return Vp8Cost.One(p0) + Vp8Cost.One(p1) + Vp8Cost.One(p2) + (mode == NewMv ? Vp8Cost.Zero(p3) : Vp8Cost.One(p3));
    }

    /// <summary>The limits for new vectors, which must not be too far from the reference for being coded; returns the limits to restore.</summary>
    private MvLimits LimitTo(Mv reference)
    {
        var keep = _limits;
        _limits.ColMin = Math.Max(_limits.ColMin, (reference.Col + 7 >> 3) - MaxFullPel);
        _limits.ColMax = Math.Min(_limits.ColMax, (reference.Col >> 3) + MaxFullPel);
        _limits.RowMin = Math.Max(_limits.RowMin, (reference.Row + 7 >> 3) - MaxFullPel);
        _limits.RowMax = Math.Min(_limits.RowMax, (reference.Row >> 3) + MaxFullPel);
        return keep;
    }

    private bool InPicture(Mv mv) => (mv.Row >> 3) >= _limits.RowMin && (mv.Row >> 3) <= _limits.RowMax && (mv.Col >> 3) >= _limits.ColMin && (mv.Col >> 3) <= _limits.ColMax;

    private void CountMv(Mv mv, Mv reference)
    {
        int row = MvMax + (mv.Row - reference.Row >> 1), col = MvMax + (mv.Col - reference.Col >> 1);
        if (row is < 0 or > 2 * MvMax || col is < 0 or > 2 * MvMax) return;
        MvCount[0][row]++;
        MvCount[1][col]++;
    }

    /// <summary>VP8_UVSSE: the squared error of chroma.</summary>
    private uint ChromaError()
    {
        int row = _mi.Mv.Row, col = _mi.Mv.Col;
        row = (row < 0 ? row - 1 : row + 1) / 2;
        col = (col < 0 ? col - 1 : col + 1) / 2;
        int o = (row >> 3) * _pre.UvStride + (col >> 3);
        SubPixelVariance(_pre.Data, _preU + o, _pre.UvStride, col & 7, row & 7, _src.Data, _srcU, _src.UvStride, 8, 8, out uint u);
        SubPixelVariance(_pre.Data, _preV + o, _pre.UvStride, col & 7, row & 7, _src.Data, _srcV, _src.UvStride, 8, 8, out uint v);
        return u + v;
    }

    /// <summary>What a macroblock that is chosen now costs; MB_MODE_INFO without the vectors of its blocks.</summary>
    private struct Decision
    {
        public int Mode, UvMode, RefFrame, Partitioning, SegmentId;
        public bool SkipCoeff;
        public Mv Mv;

        public Decision(Vp8ModeInfo m) => (Mode, UvMode, RefFrame, Partitioning, SegmentId, SkipCoeff, Mv) = (m.Mode, m.UvMode, m.RefFrame, m.Partitioning, m.SegmentId, m.SkipCoeff, m.Mv);

        public readonly void To(Vp8ModeInfo m) => (m.Mode, m.UvMode, m.RefFrame, m.Partitioning, m.SegmentId, m.SkipCoeff, m.Mv) = (Mode, UvMode, RefFrame, Partitioning, SegmentId, SkipCoeff, Mv);
    }

    /// <summary>MODE_: which mode each of the THR_ entries is about, and which of the references in use (0 for intra prediction).</summary>
    private static ReadOnlySpan<byte> ModeOrder =>
        [ZeroMv, DcPred, NearestMv, NearMv, ZeroMv, NearestMv, ZeroMv, NearestMv, NearMv, NearMv, VPred, HPred, TmPred, NewMv, NewMv, NewMv, SplitMv, SplitMv, SplitMv, BPred];
    private static ReadOnlySpan<byte> ReferenceOrder => [1, 0, 1, 1, 2, 2, 3, 3, 2, 3, 0, 0, 0, 1, 2, 3, 1, 2, 3, 0];

    private void SetThreshold(int i) => RdThresholds[i] = (_enc.RdBaselineThresh[i] >> 7) * RdThreshMult[i];

    /// <summary>A mode that lost must be more promising the next time.</summary>
    private void RaiseThreshold(int i)
    {
        RdThreshMult[i] = Math.Min(RdThreshMult[i] + 4, MaxThreshMult);
        SetThreshold(i);
    }

    private void LowerThreshold(int i, int by)
    {
        RdThreshMult[i] = Math.Max(RdThreshMult[i] - by, MinThreshMult);
        SetThreshold(i);
    }

    /// <summary>Modes that rarely win are not tried for every macroblock.</summary>
    private bool SkipByFrequency(int i)
    {
        int frequency = _enc.ModeCheckFreq[i];
        if (ModeTestHits[i] != 0 && frequency > 1 && TestedSoFar <= frequency * ModeTestHits[i])
        {
            RaiseThreshold(i);
            return true;
        }
        ModeTestHits[i]++;
        return false;
    }

    /// <summary>The last adjustment, for the mode that was chosen.</summary>
    private void FavourMode(int i, int shift)
    {
        if (_enc.RdBaselineThresh[i] is > 0 and < int.MaxValue >> 2) LowerThreshold(i, RdThreshMult[i] >> shift);
    }

    /// <summary>A picture that is the alternate reference again needs nothing else.</summary>
    private void UseAltRef()
    {
        (_mi.Mode, _mi.RefFrame, _mi.Mv, _mi.UvMode, _mi.SkipCoeff, _mi.Partitioning) = (ZeroMv, AltrefFrame, default, DcPred, true, 0);
    }

    /// <summary>What the mode decision found for the denoiser.</summary>
    public struct NoiseInfo
    {
        public int BestReference, BestZeroMvReference, BestMode;
        public Mv BestMv;
    }

    public NoiseInfo Noise;
    public bool IsSkin, IncreaseDenoising, DenoiseZeroMv;
}
