// Port of libvpx vp9/encoder/vp9_mcomp.{c,h} (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using static SharpFF.Codec.LibVpx.Vp9Const;
using static SharpFF.Codec.LibVpx.Vp9EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>SEARCH_METHODS.</summary>
internal enum SearchMethod { Diamond, Nstep, Hex, BigDiamond, Square, FastHex, FastDiamond, Mesh }

/// <summary>SUBPEL_SEARCH_METHODS, plus the two functions the motion vector tests use.</summary>
internal enum SubpelMethod { Tree, TreePruned, TreePrunedMore, TreePrunedEvenMore, None, Max, Min }

internal sealed partial class Vp9BlockCoder
{
    public const int MaxMvSearchSteps = 11, MaxFullPelVal = (1 << (MaxMvSearchSteps - 1)) - 1;
    private const int MaxFirstStep = 1 << (MaxMvSearchSteps - 1);

    /// <summary>Costs of vectors: joints, and components with zero in the middle. The first set is for the mode decision, the second for full sample searches.</summary>
    public readonly int[] JointCost = new int[4], JointSadCost = new int[4];
    public readonly int[][] MvCostLow = [new int[2 * MvMax + 1], new int[2 * MvMax + 1]], MvCostHp = [new int[2 * MvMax + 1], new int[2 * MvMax + 1]];
    public int[][] MvCost = null!;
    public readonly int[] MvSadCost = new int[2 * MvMax + 1];

    /// <summary>search_site_config: eight directions, or four for the diamond.</summary>
    private Mv[] _sites = [];
    private int _sitesPerStep;

    public void SetSearchSites(bool diamond)
    {
        ReadOnlySpan<sbyte> d = [-1, 0, 1, 0, 0, -1, 0, 1, -1, -1, -1, 1, 1, -1, 1, 1];
        _sitesPerStep = diamond ? 4 : 8;
        _sites = new Mv[_sitesPerStep * MaxMvSearchSteps];
        for (int len = MaxFirstStep, n = 0; len > 0; len /= 2)
            for (int i = 0; i < _sitesPerStep; i++) _sites[n++] = new Mv(d[2 * i] * len, d[2 * i + 1] * len);
    }

    // --- limits and costs ---

    /// <summary>vp9_set_mv_search_range.</summary>
    public static void SetMvSearchRange(ref MvLimits l, Mv mv)
    {
        int colMin = Math.Max((mv.Col >> 3) - MaxFullPelVal + ((mv.Col & 7) != 0 ? 1 : 0), (MvLow >> 3) + 1);
        int rowMin = Math.Max((mv.Row >> 3) - MaxFullPelVal + ((mv.Row & 7) != 0 ? 1 : 0), (MvLow >> 3) + 1);
        int colMax = Math.Min((mv.Col >> 3) + MaxFullPelVal, (MvUpp >> 3) - 1), rowMax = Math.Min((mv.Row >> 3) + MaxFullPelVal, (MvUpp >> 3) - 1);
        l.ColMin = Math.Max(l.ColMin, colMin);
        l.ColMax = Math.Min(l.ColMax, colMax);
        l.RowMin = Math.Max(l.RowMin, rowMin);
        l.RowMax = Math.Min(l.RowMax, rowMax);
    }

    /// <summary>vp9_set_subpel_mv_search_range.</summary>
    public static MvLimits SubpelLimits(in MvLimits l, Mv r) => new()
    {
        ColMin = Math.Max(MvLow + 1, Math.Max(l.ColMin * 8, r.Col - MaxFullPelVal * 8)),
        ColMax = Math.Min(MvUpp - 1, Math.Min(l.ColMax * 8, r.Col + MaxFullPelVal * 8)),
        RowMin = Math.Max(MvLow + 1, Math.Max(l.RowMin * 8, r.Row - MaxFullPelVal * 8)),
        RowMax = Math.Min(MvUpp - 1, Math.Min(l.RowMax * 8, r.Row + MaxFullPelVal * 8)),
    };

    /// <summary>vp9_init_search_range.</summary>
    public static int InitSearchRange(int size)
    {
        int sr = 0;
        size = Math.Max(16, size);
        while (size << sr < MaxFullPelVal) sr++;
        return Math.Min(sr, MaxMvSearchSteps - 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int MvCostOf(int row, int col) => JointCost[MvProb.Joint(row, col)] + MvCost[0][row + MvMax] + MvCost[1][col + MvMax];

    /// <summary>vp9_mv_bit_cost.</summary>
    public int MvBitCost(Mv mv, Mv r, int weight) => MvCostOf(mv.Row - r.Row, mv.Col - r.Col) * weight + 64 >> 7;

    /// <summary>mv_err_cost.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int MvErrCost(int row, int col, Mv r, int errorPerBit) => (int)((long)MvCostOf(row - r.Row, col - r.Col) * errorPerBit + (1 << 13) >> 14);

    /// <summary>mvsad_err_cost.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int MvSadErrCost(int row, int col, Mv r, int sadPerBit)
    {
        row -= r.Row;
        col -= r.Col;
        uint cost = (uint)(JointSadCost[MvProb.Joint(row, col)] + MvSadCost[row + MvMax] + MvSadCost[col + MvMax]);
        return (int)(cost * (uint)sadPerBit + 256 >> Vp9Cost.Shift);
    }

    // --- comparisons of the source with a position in the reference ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int SadAt(int row, int col, int w, int h)
    {
        ref var s = ref Planes[0].Src;
        ref var p = ref Planes[0].Pre[0];
        return Dsp.Sad(s.Buf, s.Off, s.Stride, p.Buf, p.Off + row * p.Stride + col, p.Stride, w, h);
    }

    private int SadSkipAt(int row, int col, int w, int h) => SadEverySecond(0, row, col, w, h);

    /// <summary>Twice the sum of absolute differences of every second row.</summary>
    private int SadEverySecond(int first, int row, int col, int w, int h)
    {
        ref var s = ref Planes[0].Src;
        ref var p = ref Planes[0].Pre[0];
        return Dsp.Sad(s.Buf, s.Off + first * s.Stride, 2 * s.Stride, p.Buf, p.Off + (row + first) * p.Stride + col, 2 * p.Stride, w, h / 2, 2);
    }

    private uint VarianceAt(int row, int col, int w, int h)
    {
        ref var s = ref Planes[0].Src;
        ref var p = ref Planes[0].Pre[0];
        return Dsp.Variance(s.Buf, s.Off, s.Stride, p.Buf, p.Off + row * p.Stride + col, p.Stride, w, h, out _);
    }

    /// <summary>
    /// The variances of the last positions a search compared. Several searches of a block often end at the same position, where the search between samples then starts.
    /// </summary>
    private Quad<(uint Vector, uint Variance, uint Sse)> _known;
    private uint _knownCount;
    /// <summary>The blocks and the size they belong to.</summary>
    private byte[] _knownBuffer = [], _knownSource = [];
    private (int Source, int Reference, int Size) _knownBlock;

    /// <summary>To be called when the samples of the pictures can have changed.</summary>
    public void ForgetVariances() => _knownCount = 0;

    private uint KnownVariance(Mv mv, int w, int h, out uint sse)
    {
        ref var s = ref Planes[0].Src;
        ref var p = ref Planes[0].Pre[0];
        uint vector = mv.AsInt;
        int size = w << 8 | h;
        if (_knownBlock.Source != s.Off || _knownBlock.Reference != p.Off || _knownBlock.Size != size || _knownBuffer != p.Buf || _knownSource != s.Buf)
        {
            _knownBlock = (s.Off, p.Off, size);
            (_knownBuffer, _knownSource) = (p.Buf, s.Buf);
            _knownCount = 0;
        }
        for (int i = 0; i < 4 && (uint)i < _knownCount; i++)
        {
            ref var k = ref _known[i];
            if (k.Vector != vector) continue;
            sse = k.Sse;
            return k.Variance;
        }
        uint v = Dsp.Variance(s.Buf, s.Off, s.Stride, p.Buf, p.Off + mv.Row * p.Stride + mv.Col, p.Stride, w, h, out sse);
        _known[(int)(_knownCount++ & 3)] = (vector, v, sse);
        return v;
    }

    /// <summary>vp9_get_mvpred_var.</summary>
    private int GetMvPredVar(Mv best, Mv center, int bsize, bool useCost)
    {
        long err = KnownVariance(best, 4 * Num4x4BlocksWideLookup[bsize], 4 * Num4x4BlocksHighLookup[bsize], out _);
        if (useCost) err += MvErrCost(best.Row * 8, best.Col * 8, center, ErrorPerBit);
        return (int)Math.Min(err, int.MaxValue);
    }

    /// <summary>vp9_get_mvpred_av_var.</summary>
    public int GetMvPredAvgVar(Mv best, Mv center, byte[] second, int bsize)
    {
        ref var s = ref Planes[0].Src;
        ref var p = ref Planes[0].Pre[0];
        return (int)Dsp.SubpelVariance(p.Buf, p.Off + best.Row * p.Stride + best.Col, p.Stride, 0, 0, s.Buf, s.Off, s.Stride,
            4 * Num4x4BlocksWideLookup[bsize], 4 * Num4x4BlocksHighLookup[bsize], out _, second) + MvErrCost(best.Row * 8, best.Col * 8, center, ErrorPerBit);
    }

    // --- searches between samples ---

    private ref struct Subpel
    {
        public MvLimits Limits;
        public Mv Ref;
        public int Br, Bc, W, H, ErrorPerBit, Accurate, Tr, Tc, Step, Dir;
        public uint Best, Distortion, Sse;
        public bool UseCost;
        public byte[]? Second;
    }

    private readonly byte[] _accurate = new byte[64 * 64 * 2];

    [MethodImpl(MethodImplOptions.NoInlining)]
    private uint SubpelError(ref Subpel s, int r, int c, out uint sse)
    {
        ref var src = ref Planes[0].Src;
        ref var pre = ref Planes[0].Pre[0];
        int at = pre.Off + (r >> 3) * pre.Stride + (c >> 3);
        if (s.Accurate == 0) return Dsp.SubpelVariance(pre.Buf, at, pre.Stride, c & 7, r & 7, src.Buf, src.Off, src.Stride, s.W, s.H, out sse, s.Second);
        int filter = s.Accurate == Vp9SpeedFeatures.Use4Taps ? FourTap : s.Accurate == Vp9SpeedFeatures.Use8Taps ? EightTap : EightTapSharp;
        Dsp.Inter(pre.Buf, at, pre.Stride, _accurate, 0, s.W, s.W, s.H, filter, (c & 7) * 2, (r & 7) * 2, false);
        return Dsp.SubpelVariance(_accurate, 0, s.W, 0, 0, src.Buf, src.Off, src.Stride, s.W, s.H, out sse, s.Second);
    }

    /// <summary>CHECK_BETTER.</summary>
    private uint Check(ref Subpel s, int r, int c)
    {
        if (c < s.Limits.ColMin || c > s.Limits.ColMax || r < s.Limits.RowMin || r > s.Limits.RowMax) return int.MaxValue;
        uint error = SubpelError(ref s, r, c, out uint sse);
        return Keep(ref s, r, c, error, sse);
    }

    /// <summary>Whether <see cref="SubpelCross"/> can compare the four positions around one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CrossInside(ref Subpel s, int r, int c, int step) => s.Accurate == 0 && s.Second == null
        && c - step >= s.Limits.ColMin && c + step <= s.Limits.ColMax && r - step >= s.Limits.RowMin && r + step <= s.Limits.RowMax;

    /// <summary>The errors at the left, at the right, above and below.</summary>
    private void SubpelCross(ref Subpel s, int r, int c, int step, ref Vector128<uint> sse, ref Vector128<uint> error)
    {
        ref var src = ref Planes[0].Src;
        ref var pre = ref Planes[0].Pre[0];
        VpxDsp.SubpelCross(pre.Buf, pre.Off + (r >> 3) * pre.Stride + (c >> 3), pre.Stride, c & 7, r & 7, step, src.Buf, src.Off, src.Stride, s.W, s.H, Dsp.Depth - 8, ref sse, ref error);
    }

    private uint Keep(ref Subpel s, int r, int c, uint error, uint sse)
    {
        long total = (int)error + (s.UseCost ? MvErrCost(r, c, s.Ref, s.ErrorPerBit) : 0);
        if (total >= int.MaxValue) return int.MaxValue;
        if ((uint)total < s.Best) (s.Best, s.Br, s.Bc, s.Distortion, s.Sse) = ((uint)total, r, c, error, sse);
        return (uint)total;
    }

    /// <summary>FIRST_LEVEL_CHECKS.</summary>
    private void FirstLevel(ref Subpel s)
    {
        int tr = s.Tr, tc = s.Tc, h = s.Step;
        uint left, right, up, down;
        if (CrossInside(ref s, tr, tc, h))
        {
            Vector128<uint> sse = default, error = default;
            SubpelCross(ref s, tr, tc, h, ref sse, ref error);
            left = Keep(ref s, tr, tc - h, error.ToScalar(), sse.ToScalar());
            right = Keep(ref s, tr, tc + h, error.GetElement(1), sse.GetElement(1));
            up = Keep(ref s, tr - h, tc, error.GetElement(2), sse.GetElement(2));
            down = Keep(ref s, tr + h, tc, error.GetElement(3), sse.GetElement(3));
        }
        else (left, right, up, down) = (Check(ref s, tr, tc - h), Check(ref s, tr, tc + h), Check(ref s, tr - h, tc), Check(ref s, tr + h, tc));
        s.Dir = (left < right ? 0 : 1) + (up < down ? 0 : 2);
        Check(ref s, (s.Dir & 2) == 0 ? tr - h : tr + h, (s.Dir & 1) == 0 ? tc - h : tc + h);
    }

    /// <summary>SECOND_LEVEL_CHECKS.</summary>
    private void SecondLevel(ref Subpel s)
    {
        int tr = s.Tr, tc = s.Tc, h = s.Step, kr = s.Br - tr, kc = s.Bc - tc;
        if (kr != 0 && kc != 0)
        {
            Check(ref s, tr + kr, tc + 2 * kc);
            Check(ref s, tr + 2 * kr, tc + kc);
        }
        else if (kc != 0)
        {
            Check(ref s, tr + h, tc + 2 * kc);
            Check(ref s, tr - h, tc + 2 * kc);
            Check(ref s, (s.Dir & 2) == 0 ? tr + h : tr - h, tc + kc);
        }
        else if (kr != 0)
        {
            Check(ref s, tr + 2 * kr, tc + h);
            Check(ref s, tr + 2 * kr, tc - h);
            Check(ref s, tr + kr, (s.Dir & 1) == 0 ? tc + h : tc - h);
        }
    }

    private void Levels(ref Subpel s, int iterations)
    {
        FirstLevel(ref s);
        if (iterations > 1) SecondLevel(ref s);
    }

    private static int DivideAndRound(long n, long d) => (int)(n < 0 ^ d < 0 ? (n - d / 2) / d : (n + d / 2) / d);

    /// <summary>
    /// The functions of type fractional_mv_step_fp. <paramref name="best"/> is in whole samples on entry and in eighths afterwards; an empty
    /// <paramref name="costs"/> stands for none.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public uint FindSubpel(SubpelMethod method, ref Mv best, Mv r, bool allowHp, int errorPerBit, int w, int h, int forcedStop, int iterations, ReadOnlySpan<int> costs,
        bool useCost, out uint distortion, out uint sse, byte[]? second, int accurate)
    {
        Subpel s = default;
        s.Limits = SubpelLimits(Limits, r);
        (s.Ref, s.Br, s.Bc, s.W, s.H, s.ErrorPerBit, s.UseCost, s.Second) = (r, best.Row * 8, best.Col * 8, w, h, errorPerBit, useCost, second);
        s.Step = 4;
        bool hp = allowHp && MvProb.UseHp(r);
        if (method is SubpelMethod.Max or SubpelMethod.Min)
        {
            best = method == SubpelMethod.Max ? new Mv(s.Limits.RowMax, s.Limits.ColMax) : new Mv(s.Limits.RowMin, s.Limits.ColMin);
            LowerPrecision(ref best, hp);
            distortion = sse = 0;
            return 0;
        }
        // setup_center_error
        ref var src = ref Planes[0].Src;
        ref var pre = ref Planes[0].Pre[0];
        // the rounding of more than 8 bits depends on which block is subtracted
        if (second == null && !Dsp.High) s.Distortion = KnownVariance(best, w, h, out s.Sse);
        else s.Distortion = Dsp.SubpelVariance(pre.Buf, pre.Off + best.Row * pre.Stride + best.Col, pre.Stride, 0, 0, src.Buf, src.Off, src.Stride, w, h, out s.Sse, second);
        s.Best = (uint)Math.Min((long)s.Distortion + (useCost ? MvErrCost(best.Row * 8, best.Col * 8, r, errorPerBit) : 0), uint.MaxValue);
        (s.Tr, s.Tc) = (s.Br, s.Bc);
        if (method == SubpelMethod.Tree)
        {
            s.Accurate = accurate;
            SubpelTree(ref s, hp ? 3 - forcedStop : Math.Min(3 - forcedStop, 2), iterations);
        }
        else if (method != SubpelMethod.None)
        {
            bool known = costs.Length > 0 && !costs.Contains(int.MaxValue);
            if (method == SubpelMethod.TreePruned)
            {
                if (known)
                {
                    bool right = costs[1] >= costs[3], up = costs[2] >= costs[4];
                    int dc = right ? s.Step : -s.Step, dr = up ? -s.Step : s.Step;
                    Check(ref s, s.Tr, s.Tc + dc);
                    Check(ref s, s.Tr + dr, s.Tc);
                    Check(ref s, s.Tr + dr, s.Tc + dc);
                }
                else Levels(ref s, iterations);
            }
            else
            {
                known = known && costs[0] < costs[1] && costs[0] < costs[2] && costs[0] < costs[3] && costs[0] < costs[4];
                bool evenMore = method == SubpelMethod.TreePrunedEvenMore;
                if (known)
                {
                    // the minimum of a parabola through the costs, in quarter or half samples
                    int b = evenMore ? 2 : 1, unit = evenMore ? 2 : 4;
                    int ic = DivideAndRound(((long)costs[1] - costs[3]) * b, costs[1] - 2L * costs[0] + costs[3]);
                    int ir = DivideAndRound(((long)costs[4] - costs[2]) * b, costs[4] - 2L * costs[0] + costs[2]);
                    if ((ir | ic) != 0) Check(ref s, s.Tr + unit * ir, s.Tc + unit * ic);
                }
                else Levels(ref s, iterations);
                if (evenMore)
                {
                    if (!known && forcedStop != 2)
                    {
                        (s.Tr, s.Tc, s.Step) = (s.Br, s.Bc, 2);
                        Levels(ref s, iterations);
                    }
                    (s.Tr, s.Tc) = (s.Br, s.Bc);
                    if (hp && forcedStop == 0)
                    {
                        s.Step >>= 1;
                        Levels(ref s, iterations);
                    }
                    goto done;
                }
            }
            if (forcedStop != 2)
            {
                (s.Tr, s.Tc, s.Step) = (s.Br, s.Bc, 2);
                Levels(ref s, iterations);
            }
            if (hp && forcedStop == 0)
            {
                (s.Tr, s.Tc, s.Step) = (s.Br, s.Bc, 1);
                Levels(ref s, iterations);
            }
        }
        done:
        best = new Mv(s.Br, s.Bc);
        (distortion, sse) = (s.Distortion, s.Sse);
        return s.Best;
    }

    /// <summary>vp9_find_best_sub_pixel_tree.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SubpelTree(ref Subpel s, int rounds, int iterations)
    {
        Eight<uint> cost = default;
        for (int step = 4; rounds > 0; rounds--, step >>= 1)
        {
            int bestIndex = -1, tr = 0, tc = 0, kr, kc, first = 0;
            if (CrossInside(ref s, s.Br, s.Bc, step))
            {
                Vector128<uint> sses = default, errors = default;
                SubpelCross(ref s, s.Br, s.Bc, step, ref sses, ref errors);
                var costs = errors;
                if (s.UseCost)
                    costs += Vector128.Create(MvErrCost(s.Br, s.Bc - step, s.Ref, s.ErrorPerBit), MvErrCost(s.Br, s.Bc + step, s.Ref, s.ErrorPerBit), MvErrCost(s.Br - step, s.Bc, s.Ref, s.ErrorPerBit),
                        MvErrCost(s.Br + step, s.Bc, s.Ref, s.ErrorPerBit)).AsUInt32();
                (cost[0], cost[1], cost[2], cost[3]) = (costs.ToScalar(), costs.GetElement(1), costs.GetElement(2), costs.GetElement(3));
                for (; first < 4; first++)
                {
                    if (cost[first] >= s.Best) continue;
                    bestIndex = first;
                    (s.Best, s.Distortion, s.Sse) = (cost[first], errors[first], sses[first]);
                }
            }
            for (int i = first; i < 5; i++)
            {
                if (i < 4) (tr, tc) = (s.Br + (i == 2 ? -step : i == 3 ? step : 0), s.Bc + (i == 0 ? -step : i == 1 ? step : 0));
                else (tr, tc) = (s.Br + (cost[2] <= cost[3] ? -step : step), s.Bc + (cost[0] <= cost[1] ? -step : step));
                if (tc < s.Limits.ColMin || tc > s.Limits.ColMax || tr < s.Limits.RowMin || tr > s.Limits.RowMax)
                {
                    cost[i] = uint.MaxValue;
                    continue;
                }
                uint error = SubpelError(ref s, tr, tc, out uint sse);
                cost[i] = error + (uint)(s.UseCost ? MvErrCost(tr, tc, s.Ref, s.ErrorPerBit) : 0);
                if (cost[i] >= s.Best) continue;
                bestIndex = i;
                (s.Best, s.Distortion, s.Sse) = (cost[i], error, sse);
            }
            // the direction of the diagonal, for the case that neither coordinate differs below
            (kr, kc) = (tr - s.Br, tc - s.Bc);
            if (bestIndex == 4) (s.Br, s.Bc) = (tr, tc);
            else if (bestIndex >= 2) s.Br += bestIndex == 2 ? -step : step;
            else if (bestIndex >= 0) s.Bc += bestIndex == 0 ? -step : step;
            if (iterations <= 0 || bestIndex == -1) continue;
            int br = s.Br, bc = s.Bc;
            if (tr == br && tc != bc)
            {
                kc = bc - tc;
                if (iterations == 1) Check(ref s, br, bc + kc);
            }
            else if (tr != br && tc == bc)
            {
                kr = br - tr;
                if (iterations == 1) Check(ref s, br + kr, bc);
            }
            if (iterations <= 1) continue;
            Check(ref s, br + kr, bc);
            Check(ref s, br, bc + kc);
            if (s.Br != br || s.Bc != bc) Check(ref s, br + kr, bc + kc);
        }
    }

    // --- searches of whole samples ---

    /// <summary>
    /// The points of a pattern of scale 0 and of scale 1, which is doubled for every further one. The first three points are there again at the end,
    /// so that up to four of them starting anywhere are neighbours in memory.
    /// </summary>
    private sealed class Pattern
    {
        public static readonly Pattern Hex = new(8, [-1, -1, 0, -1, 1, -1, 1, 0, 1, 1, 0, 1, -1, 1, -1, 0, -1, -2, 1, -2, 2, 0, 1, 2, -1, 2, -2, 0]);
        public static readonly Pattern Diamond = new(4, [0, -1, 1, 0, 0, 1, -1, 0, -1, -1, 0, -2, 1, -1, 2, 0, 1, 1, 0, 2, -1, 1, -2, 0]);
        public static readonly Pattern Square = new(8, [-1, -1, 0, -1, 1, -1, 1, 0, 1, 1, 0, 1, -1, 1, -1, 0, -2, -2, 0, -2, 2, -2, 2, 0, 2, 2, 0, 2, -2, 2, -2, 0]);

        public readonly int First, Others;
        private readonly int[] _points;
        private const int Room = 12;

        private Pattern(int first, ReadOnlySpan<sbyte> offsets)
        {
            First = first;
            Others = offsets.Length / 2 - first;
            _points = new int[4 * Room];
            for (int s = 0; s < 2; s++)
                for (int i = 0, n = s == 0 ? First : Others; i < Room; i++)
                {
                    int k = 2 * (s * First + i % n);
                    _points[2 * s * Room + i] = offsets[k];
                    _points[(2 * s + 1) * Room + i] = offsets[k + 1];
                }
        }

        public int Count(int scale) => scale == 0 ? First : Others;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Four(int scale, int at, out Vector128<int> rows, out Vector128<int> cols)
        {
            var points = _points.AsSpan((scale == 0 ? 0 : 2 * Room) + at, Room + 4);
            int shift = Math.Max(scale - 1, 0);
            rows = Vector128.Create<int>(points) << shift;
            cols = Vector128.Create<int>(points.Slice(Room, 4)) << shift;
        }

        public (int Row, int Col) Offset(int scale, int i)
        {
            int k = (scale == 0 ? 0 : 2 * Room) + i, shift = Math.Max(scale - 1, 0);
            return (_points[k] << shift, _points[k + Room] << shift);
        }
    }

    /// <summary>What a pattern search works with, and the best position so far.</summary>
    private struct PatternState
    {
        public Pattern Points;
        public byte[] Src, Pre;
        public int SrcAt, SrcStride, PreAt, PreStride, W, H, SadPerBit, BestSad, Br, Bc, CenterRow, CenterCol;
    }

    /// <summary>True when all points that are up to <paramref name="reach"/> away can be compared.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool AllInside(int row, int col, int reach) => col - reach >= Limits.ColMin && col + reach <= Limits.ColMax && row - reach >= Limits.RowMin && row + reach <= Limits.RowMax;

    /// <summary>One comparison of a pattern search; true when it is the best so far.</summary>
    private bool Try(ref PatternState p, int scale, int i, out int sad)
    {
        var (row, col) = p.Points.Offset(scale, i);
        row += p.Br;
        col += p.Bc;
        if (col < Limits.ColMin || col > Limits.ColMax || row < Limits.RowMin || row > Limits.RowMax)
        {
            sad = int.MaxValue;
            return false;
        }
        sad = SadAt(row, col, p.W, p.H);
        return IsBetter(ref p, sad, row, col);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsBetter(ref PatternState p, int sad, int row, int col)
    {
        if (sad >= p.BestSad) return false;
        row -= p.CenterRow;
        col -= p.CenterCol;
        uint cost = (uint)(JointSadCost[MvProb.Joint(row, col)] + MvSadCost[row + MvMax] + MvSadCost[col + MvMax]);
        sad += (int)(cost * (uint)p.SadPerBit + 256 >> Vp9Cost.Shift);
        if (sad >= p.BestSad) return false;
        p.BestSad = sad;
        return true;
    }

    /// <summary>
    /// Compares <paramref name="count"/> points of a pattern in the order of C, starting with <paramref name="first"/> and going round, four at a time where none can
    /// lie outside of the picture. Returns the best one, or -1 when none is better than what was known before.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int TryPoints(ref PatternState p, int scale, int first, int count)
    {
        int site = -1, n = p.Points.Count(scale);
        if (!AllInside(p.Br, p.Bc, 2 << Math.Max(scale - 1, 0)))
        {
            for (int t = 0, i = first; t < count; t++, i = i == n - 1 ? 0 : i + 1)
                if (Try(ref p, scale, i, out _)) site = i;
            return site;
        }
        for (; count > 0; count -= 4, first += 4)
        {
            p.Points.Four(scale, first, out var rows, out var cols);
            int stride = p.PreStride;
            var sads = Dsp.Sad4(p.Src, p.SrcAt, p.SrcStride, p.Pre, rows * stride + cols + Vector128.Create(p.PreAt + p.Br * stride + p.Bc), stride, p.W, p.H, p.BestSad);
            if (count < 4) sads |= Vector128.GreaterThanOrEqual(Vector128.Create(0, 1, 2, 3), Vector128.Create(count)) & Vector128.Create(int.MaxValue);
            // mostly nothing is better
            if (Vector128.LessThanAny(sads, Vector128.Create(p.BestSad))) site = Best(ref p, sads, rows, cols, first, n, site);
        }
        return site;
    }

    /// <summary>Adds the costs of the vectors, and takes the first one of the smallest sums if that is better.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Best(ref PatternState p, Vector128<int> sads, Vector128<int> rows, Vector128<int> cols, int first, int n, int site)
    {
        rows += Vector128.Create(p.Br - p.CenterRow);
        cols += Vector128.Create(p.Bc - p.CenterCol);
        // the class of a vector: which of the parts are not zero
        var joints = (Vector128<int>.One + Vector128.Equals(cols, Vector128<int>.Zero)) + (Vector128.Create(2) & ~Vector128.Equals(rows, Vector128<int>.Zero));
        rows += Vector128.Create(MvMax);
        cols += Vector128.Create(MvMax);
        ReadOnlySpan<int> parts = MvSadCost, kinds = JointSadCost;
        var costs = Vector128.Create(parts[rows[0]], parts[rows[1]], parts[rows[2]], parts[rows[3]]) + Vector128.Create(parts[cols[0]], parts[cols[1]], parts[cols[2]], parts[cols[3]])
            + Vector128.Create(kinds[joints[0]], kinds[joints[1]], kinds[joints[2]], kinds[joints[3]]);
        sads = Vector128.Min(sads, Vector128.Create(int.MaxValue >> 1)) + (costs * p.SadPerBit + Vector128.Create(256) >>> Vp9Cost.Shift);
        var least = Vector128.Min(sads, Vector128.Shuffle(sads, Vector128.Create(2, 3, 0, 1)));
        least = Vector128.Min(least, Vector128.Shuffle(least, Vector128.Create(1, 0, 3, 2)));
        int sad = least.ToScalar();
        if (sad >= p.BestSad) return site;
        p.BestSad = sad;
        first += BitOperations.TrailingZeroCount(Vector128.Equals(sads, least).ExtractMostSignificantBits());
        return first >= n ? first - n : first;
    }

    private int TryAll(ref PatternState p, int scale) => TryPoints(ref p, scale, 0, p.Points.Count(scale));

    private static void Move(ref PatternState p, int scale, int i)
    {
        var (row, col) = p.Points.Offset(scale, i);
        p.Br += row;
        p.Bc += col;
    }

    /// <summary>The three points of a pattern around the last direction, until none is better.</summary>
    private void Follow(ref PatternState p, int s, ref int k)
    {
        for (int n = p.Points.Count(s); ;)
        {
            int next = TryPoints(ref p, s, k == 0 ? n - 1 : k - 1, 3);
            if (next == -1) break;
            k = next;
            Move(ref p, s, k);
        }
    }

    /// <summary>vp9_pattern_search and vp9_pattern_search_sad (<paramref name="sadCosts"/>).</summary>
    private int PatternSearch(Pattern points, bool sadCosts, ref Mv start, int searchParam, int sadPerBit, bool initSearch, Span<int> costs,
        int bsize, Mv center, out Mv best)
    {
        var full = new Mv(center.Row >> 3, center.Col >> 3);
        start.Clamp(Limits.ColMin, Limits.ColMax, Limits.RowMin, Limits.RowMax);
        PatternState p;
        ref var src = ref Planes[0].Src;
        ref var pre = ref Planes[0].Pre[0];
        (p.Src, p.SrcAt, p.SrcStride) = (src.Buf, src.Off, src.Stride);
        (p.Pre, p.PreAt, p.PreStride) = (pre.Buf, pre.Off, pre.Stride);
        (p.Points, p.W, p.H, p.SadPerBit) = (points, 4 * Num4x4BlocksWideLookup[bsize], 4 * Num4x4BlocksHighLookup[bsize], sadPerBit);
        (p.CenterRow, p.CenterCol, p.Br, p.Bc) = (full.Row, full.Col, start.Row, start.Col);
        p.BestSad = SadAt(p.Br, p.Bc, p.W, p.H) + MvSadErrCost(p.Br, p.Bc, full, sadPerBit);
        if (sadCosts) costs.Fill(int.MaxValue);
        int k = -1, scale = MaxMvSearchSteps - 1 - searchParam;
        if (initSearch)
        {
            int last = scale;
            scale = -1;
            for (int t = 0; t <= last; t++)
            {
                int site = TryAll(ref p, t);
                if (site != -1) (scale, k) = (t, site);
            }
            if (scale != -1) Move(ref p, scale, k);
        }
        // the last step of the small diamond also collects the costs of the neighbours
        bool collect = sadCosts && points.First == 4 && costs.Length > 0;
        for (int s = scale; s >= (collect ? 1 : 0); s--)
        {
            if (!initSearch || s != scale)
            {
                int site = TryAll(ref p, s);
                if (site == -1) continue;
                k = site;
                Move(ref p, s, k);
            }
            Follow(ref p, s, ref k);
        }
        if (collect && scale >= 0) CollectCosts(ref p, k, !initSearch || scale != 0, costs);
        best = new Mv(p.Br, p.Bc);
        if (costs.Length == 0) return p.BestSad;
        if (!sadCosts) CalcIntCostList(full, sadPerBit, p.W, p.H, best, costs);
        else if (costs[0] == int.MaxValue)
        {
            costs[0] = p.BestSad;
            if (AllInside(p.Br, p.Bc, 1)) SadsAround(p, costs);
            else for (int i = 0; i < 4; i++)
            {
                int row = p.Br + Neighbours[2 * i], col = p.Bc + Neighbours[2 * i + 1];
                costs[i + 1] = Limits.Contains(new Mv(row, col)) ? SadAt(row, col, p.W, p.H) : int.MaxValue;
            }
        }
        else
            for (int i = 0; i < 4; i++)
                if (costs[i + 1] != int.MaxValue) costs[i + 1] += MvSadErrCost(p.Br + Neighbours[2 * i], p.Bc + Neighbours[2 * i + 1], full, sadPerBit);
        return p.BestSad;
    }

    private static ReadOnlySpan<sbyte> Neighbours => [0, -1, 1, 0, 0, 1, -1, 0];

    /// <summary>The sums at the four neighbours of the best position, for <paramref name="costs"/>[1..5].</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SadsAround(in PatternState p, Span<int> costs)
    {
        int stride = p.PreStride, at = p.PreAt + p.Br * stride + p.Bc;
        Dsp.Sad4(p.Src, p.SrcAt, p.SrcStride, p.Pre, Vector128.Create(at - 1, at + stride, at + 1, at - stride), stride, p.W, p.H).CopyTo(costs[1..]);
    }

    private void CollectCosts(ref PatternState p, int k, bool all, Span<int> costs)
    {
        costs[0] = p.BestSad;
        int site = -1;
        if (all)
        {
            if (AllInside(p.Br, p.Bc, 1))
            {
                SadsAround(p, costs);
                for (int i = 0; i < 4; i++)
                    if (IsBetter(ref p, costs[i + 1], p.Br + Neighbours[2 * i], p.Bc + Neighbours[2 * i + 1])) site = i;
            }
            else for (int i = 0; i < 4; i++)
                if (Try(ref p, 0, i, out costs[i + 1])) site = i;
            if (site != -1)
            {
                k = site;
                Move(ref p, 0, k);
            }
        }
        while (site != -1)
        {
            site = -1;
            costs[1..].Fill(int.MaxValue);
            costs[(k + 2) % 4 + 1] = costs[0];
            costs[0] = p.BestSad;
            int before = (k + 3) & 3, after = (k + 1) & 3;
            if (Try(ref p, 0, before, out costs[before + 1])) site = before;
            if (Try(ref p, 0, k, out costs[k + 1])) site = k;
            if (Try(ref p, 0, after, out costs[after + 1])) site = after;
            if (site == -1) break;
            k = site;
            Move(ref p, 0, k);
        }
    }

    /// <summary>calc_int_cost_list: the errors at the best position and its four neighbours.</summary>
    private void CalcIntCostList(Mv r, int sadPerBit, int w, int h, Mv best, Span<int> costs)
    {
        var full = new Mv(r.Row >> 3, r.Col >> 3);
        costs[0] = (int)KnownVariance(best, w, h, out _) + MvSadErrCost(best.Row, best.Col, full, sadPerBit);
        if (best.Row > Limits.RowMin && best.Row < Limits.RowMax && best.Col > Limits.ColMin && best.Col < Limits.ColMax)
        {
            ref var src = ref Planes[0].Src;
            ref var pre = ref Planes[0].Pre[0];
            Vector128<uint> sse = default, var = default;
            VpxDsp.VarianceCross(pre.Buf, pre.Off + best.Row * pre.Stride + best.Col, pre.Stride, src.Buf, src.Off, src.Stride, w, h, Dsp.Depth - 8, ref sse, ref var);
            costs[1] = (int)var.ToScalar() + MvErrCost(best.Row, best.Col - 1, full, ErrorPerBit);
            costs[2] = (int)var.GetElement(3) + MvErrCost(best.Row + 1, best.Col, full, ErrorPerBit);
            costs[3] = (int)var.GetElement(1) + MvErrCost(best.Row, best.Col + 1, full, ErrorPerBit);
            costs[4] = (int)var.GetElement(2) + MvErrCost(best.Row - 1, best.Col, full, ErrorPerBit);
            return;
        }
        for (int i = 0; i < 4; i++)
        {
            int row = best.Row + Neighbours[2 * i], col = best.Col + Neighbours[2 * i + 1];
            costs[i + 1] = Limits.Contains(new Mv(row, col)) ? (int)VarianceAt(row, col, w, h) + MvErrCost(row, col, full, ErrorPerBit) : int.MaxValue;
        }
    }

    /// <summary>vp9_diamond_search_sad; <paramref name="skip"/> compares only every second row.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int DiamondSearch(Mv start, int startSad, out Mv best, int searchParam, int sadPerBit, out int num00, int w, int h, bool skip, Mv center)
    {
        int bestSad = startSad, n = _sitesPerStep, still = 0;
        ref var src = ref Planes[0].Src;
        ref var pre = ref Planes[0].Pre[0];
        byte[] a = src.Buf, b = pre.Buf;
        int ao = src.Off, asx = src.Stride, stride = pre.Stride, times = 1;
        if (skip) (asx, h, times) = (2 * asx, h / 2, 2);
        int row = start.Row, col = start.Col, at = pre.Off + row * stride + col, origin = at;
        int fullRow = center.Row >> 3, fullCol = center.Col >> 3;
        var dsp = Dsp;
        var limits = Limits;
        Vector256<int> sads = default;
        // C can come here without having set up any sites, and then does not count steps either
        for (int i = searchParam * n, len = MaxFirstStep >> searchParam; i < _sites.Length; i += n, len >>= 1)
        {
            int site;
            if (n == 8 && row - len > limits.RowMin && row + len < limits.RowMax && col - len > limits.ColMin && col + len < limits.ColMax)
            {
                dsp.SadAround(a, ao, asx, b, at, stride, len, times, w, h, bestSad, ref sads);
                if (Vector256.GreaterThanOrEqualAll(sads, Vector256.Create(bestSad))) site = -1;
                else site = Closest(sads, row - fullRow, col - fullCol, len, sadPerBit, ref bestSad);
            }
            else site = ClosestInside(i, row, col, at, w, h, times, new Mv(fullRow, fullCol), sadPerBit, ref bestSad);
            if (site >= 0)
            {
                var m = _sites[i + site];
                row += m.Row;
                col += m.Col;
                at += m.Row * stride + m.Col;
            }
            else if (at == origin) still++;
        }
        num00 = still;
        best = new Mv(row, col);
        return bestSad;
    }

    /// <summary>Adds the costs of the vectors to the differences of the eight sites of a step; the first of the best ones, or -1 when none is better than before.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Closest(in Vector256<int> sads, int row, int col, int len, int sadPerBit, ref int bestSad)
    {
        // costs of the three rows and columns of the sites, whose distance to the middle of the table is the same
        ReadOnlySpan<int> table = MvSadCost;
        var rows = Vector256.Create(table[row - len + MvMax], table[row + MvMax], table[row + len + MvMax], 0, table[col - len + MvMax], table[col + MvMax], table[col + len + MvMax], 0);
        var bits = Vector256.Shuffle(rows, Vector256.Create(0, 2, 1, 1, 0, 0, 2, 2)) + Vector256.Shuffle(rows, Vector256.Create(5, 5, 4, 6, 4, 6, 4, 6));
        // the joint costs 600 for a vector of zero, whose components cost nothing, and 300 for others
        bits += Vector256.Create(300) + (Vector256.Equals(bits, Vector256<int>.Zero) & Vector256.Create(300));
        var sums = sads + (bits * sadPerBit + Vector256.Create(1 << Vp9Cost.Shift - 1) >>> Vp9Cost.Shift);
        // the number of the site decides between equal ones
        var keys = (sums << 3) + Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7);
        var m = Vector128.Min(keys.GetLower(), keys.GetUpper());
        m = Vector128.Min(m, Vector128.Shuffle(m, Vector128.Create(2, 3, 0, 1)));
        int key = Math.Min(m[0], m[1]);
        if (key >= bestSad << 3) return -1;
        bestSad = key >> 3;
        return key & 7;
    }

    /// <summary>The same for a step that may leave the picture, or has just four sites.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ClosestInside(int first, int row, int col, int at, int w, int h, int times, Mv full, int sadPerBit, ref int bestSad)
    {
        int site = -1, n = _sitesPerStep, len = MaxFirstStep >> first / n;
        // the sites are above, below, left, right, and diagonally in the order of the rows; all have the distance len
        int up = row - len >= Limits.RowMin && row - len <= Limits.RowMax ? 0b00110001 : 0, down = row + len <= Limits.RowMax && row + len >= Limits.RowMin ? 0b11000010 : 0;
        int left = col - len >= Limits.ColMin && col - len <= Limits.ColMax ? 0b01010100 : 0, right = col + len <= Limits.ColMax && col + len >= Limits.ColMin ? 0b10101000 : 0;
        int here = (row >= Limits.RowMin && row <= Limits.RowMax ? 0b00001100 : 0) | (col >= Limits.ColMin && col <= Limits.ColMax ? 0b00000011 : 0);
        int inside = (up | down | here & 0b1100) & (left | right | here & 0b0011) & (1 << n) - 1;
        ref var src = ref Planes[0].Src;
        ref var pre = ref Planes[0].Pre[0];
        for (; inside != 0; inside &= inside - 1)
        {
            int j = BitOperations.TrailingZeroCount(inside);
            var m = _sites[first + j];
            int sad = Dsp.Sad(src.Buf, src.Off, src.Stride * times, pre.Buf, at + m.Row * pre.Stride + m.Col, pre.Stride * times, w, h, times);
            if (sad >= bestSad) continue;
            sad += MvSadErrCost(row + m.Row, col + m.Col, full, sadPerBit);
            if (sad >= bestSad) continue;
            bestSad = sad;
            site = j;
        }
        return site;
    }

    /// <summary>get_start_mv_sad.</summary>
    public int StartMvSad(Mv start, Mv full, int sadPerBit, int w, int h) => SadAt(start.Row, start.Col, w, h) + MvSadErrCost(start.Row, start.Col, full, sadPerBit);

    private int FullPixelDiamond(int bsize, ref Mv start, int stepParam, int sadPerBit, int furtherSteps, bool refine, bool downsample, Span<int> costs, Mv r, out Mv result)
    {
        int w = 4 * Num4x4BlocksWideLookup[bsize], h = 4 * Num4x4BlocksHighLookup[bsize];
        var full = new Mv(r.Row >> 3, r.Col >> 3);
        start.Clamp(Limits.ColMin, Limits.ColMax, Limits.RowMin, Limits.RowMax);
        int even = SadEverySecond(0, start.Row, start.Col, w, h), odd = SadEverySecond(1, start.Row, start.Col, w, h);
        int startSad = (even + odd >> 1) + MvSadErrCost(start.Row, start.Col, full, sadPerBit);
        bool skip = downsample && h >= 8 && Math.Abs(even - odd) * 10 < even;
        int num00 = 0;
        DiamondSearch(start, startSad, out result, stepParam, sadPerBit, out int n, w, h, skip, r);
        int best = GetMvPredVar(result, r, bsize, true);
        if (n > furtherSteps) refine = false;
        while (n < furtherSteps)
        {
            n++;
            if (num00 != 0)
            {
                num00--;
                continue;
            }
            DiamondSearch(start, startSad, out var mv, stepParam + n, sadPerBit, out num00, w, h, skip, r);
            int error = GetMvPredVar(mv, r, bsize, true);
            if (num00 > furtherSteps - n) refine = false;
            if (error < best) (best, result) = (error, mv);
        }
        if (refine)
        {
            var mv = result;
            RefiningSearch(ref mv, sadPerBit, 8, w, h, skip, r);
            int error = GetMvPredVar(mv, r, bsize, true);
            if (error < best) (best, result) = (error, mv);
        }
        if (skip)
        {
            int sad = SadAt(result.Row, result.Col, w, h), skipSad = SadSkipAt(result.Row, result.Col, w, h);
            // repeats the search when the skipped rows are quite different
            if (sad > 1 << (BWidthLog2Lookup[bsize] + BHeightLog2Lookup[bsize]) && Math.Abs(skipSad - sad) * 10 >= Math.Max(sad, 1) * 9)
                return FullPixelDiamond(bsize, ref start, stepParam, sadPerBit, furtherSteps, refine, false, costs, r, out result);
        }
        if (costs.Length > 0) CalcIntCostList(r, sadPerBit, w, h, result, costs);
        return best;
    }

    /// <summary>vp9_refining_search_sad.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int RefiningSearch(ref Mv mv, int sadPerBit, int range, int w, int h, bool skip, Mv center)
    {
        var full = new Mv(center.Row >> 3, center.Col >> 3);
        int best = (skip ? SadSkipAt(mv.Row, mv.Col, w, h) : SadAt(mv.Row, mv.Col, w, h)) + MvSadErrCost(mv.Row, mv.Col, full, sadPerBit);
        ReadOnlySpan<sbyte> neighbours = [-1, 0, 0, -1, 0, 1, 1, 0];
        for (int i = 0; i < range; i++)
        {
            int site = -1;
            if (mv.Row > Limits.RowMin && mv.Row < Limits.RowMax && mv.Col > Limits.ColMin && mv.Col < Limits.ColMax)
            {
                ref var src = ref Planes[0].Src;
                ref var pre = ref Planes[0].Pre[0];
                int f = skip ? 1 : 0, at = pre.Off + mv.Row * pre.Stride + mv.Col;
                var sads = Dsp.Sad4(src.Buf, src.Off, src.Stride << f, pre.Buf, Vector128.Create(at - pre.Stride, at - 1, at + 1, at + pre.Stride), pre.Stride << f, w, h >> f, best, 1 << f);
                uint better = Vector128.LessThan(sads, Vector128.Create(best)).ExtractMostSignificantBits();
                for (; better != 0; better &= better - 1)
                {
                    int j = BitOperations.TrailingZeroCount(better), sad = sads[j];
                    if (sad >= best) continue;
                    sad += MvSadErrCost(mv.Row + neighbours[2 * j], mv.Col + neighbours[2 * j + 1], full, sadPerBit);
                    if (sad < best) (best, site) = (sad, j);
                }
            }
            else
                for (int j = 0; j < 4; j++)
                {
                    int row = mv.Row + neighbours[2 * j], col = mv.Col + neighbours[2 * j + 1];
                    if (!Limits.Contains(new Mv(row, col))) continue;
                    int sad = skip ? SadSkipAt(row, col, w, h) : SadAt(row, col, w, h);
                    if (sad >= best) continue;
                    sad += MvSadErrCost(row, col, full, sadPerBit);
                    if (sad >= best) continue;
                    (best, site) = (sad, j);
                }
            if (site == -1) break;
            mv = new Mv(mv.Row + neighbours[2 * site], mv.Col + neighbours[2 * site + 1]);
        }
        return best;
    }

    /// <summary>vp9_refining_search_8p_c: for the average with a second prediction.</summary>
    public int RefiningSearch8(ref Mv mv, int errorPerBit, int range, int bsize, Mv center, byte[] second)
    {
        int w = 4 * Num4x4BlocksWideLookup[bsize], h = 4 * Num4x4BlocksHighLookup[bsize];
        var full = new Mv(center.Row >> 3, center.Col >> 3);
        mv.Clamp(Limits.ColMin, Limits.ColMax, Limits.RowMin, Limits.RowMax);
        int best = AvgSad(mv.Row, mv.Col) + MvSadErrCost(mv.Row, mv.Col, full, errorPerBit);
        ReadOnlySpan<sbyte> neighbours = [-1, 0, 0, -1, 0, 1, 1, 0, -1, -1, 1, -1, -1, 1, 1, 1];
        for (int i = 0; i < range; i++)
        {
            int site = -1;
            for (int j = 0; j < 8; j++)
            {
                int row = mv.Row + neighbours[2 * j], col = mv.Col + neighbours[2 * j + 1];
                if (!Limits.Contains(new Mv(row, col))) continue;
                int sad = AvgSad(row, col);
                if (sad >= best) continue;
                sad += MvSadErrCost(row, col, full, errorPerBit);
                if (sad >= best) continue;
                (best, site) = (sad, j);
            }
            if (site == -1) break;
            mv = new Mv(mv.Row + neighbours[2 * site], mv.Col + neighbours[2 * site + 1]);
        }
        return best;

        int AvgSad(int row, int col)
        {
            ref var s = ref Planes[0].Src;
            ref var p = ref Planes[0].Pre[0];
            return Dsp.SadAvg(s.Buf, s.Off, s.Stride, p.Buf, p.Off + row * p.Stride + col, p.Stride, w, h, second);
        }
    }

    /// <summary>exhaustive_mesh_search.</summary>
    private int MeshSearch(Mv r, ref Mv best, int range, int step, int sadPerBit, int w, int h)
    {
        var center = best;
        center.Clamp(Limits.ColMin, Limits.ColMax, Limits.RowMin, Limits.RowMax);
        best = center;
        int bestSad = SadAt(center.Row, center.Col, w, h) + MvSadErrCost(center.Row, center.Col, r, sadPerBit), colStep = step > 1 ? step : 4;
        int startRow = Math.Max(-range, Limits.RowMin - center.Row), startCol = Math.Max(-range, Limits.ColMin - center.Col);
        int endRow = Math.Min(range, Limits.RowMax - center.Row), endCol = Math.Min(range, Limits.ColMax - center.Col);
        ref var src = ref Planes[0].Src;
        ref var pre = ref Planes[0].Pre[0];
        for (int row = startRow; row <= endRow; row += step)
            for (int col = startCol; col <= endCol; col += colStep)
            {
                if (step == 1 && col + 3 <= endCol)
                {
                    int at = pre.Off + (center.Row + row) * pre.Stride + center.Col + col;
                    var sads = Dsp.Sad4(src.Buf, src.Off, src.Stride, pre.Buf, Vector128.Create(at, at + 1, at + 2, at + 3), pre.Stride, w, h, bestSad);
                    for (int i = 0; i < 4; i++) Consider(sads[i], center.Row + row, center.Col + col + i, ref best);
                    continue;
                }
                // C leaves out the last column when fewer than four are left
                int n = step > 1 ? 1 : endCol - col;
                for (int i = 0; i < n; i++) Consider(SadAt(center.Row + row, center.Col + col + i, w, h), center.Row + row, center.Col + col + i, ref best);
            }
        return bestSad;

        void Consider(int sad, int row, int col, ref Mv best)
        {
            if (sad >= bestSad) return;
            sad += MvSadErrCost(row, col, r, sadPerBit);
            if (sad >= bestSad) return;
            bestSad = sad;
            best = new Mv(row, col);
        }
    }

    private int FullPixelExhaustive(int bsize, Mv centre, int sadPerBit, Span<int> costs, Mv r, out Mv result)
    {
        const int minRange = 7, maxRange = 256;
        int w = 4 * Num4x4BlocksWideLookup[bsize], h = 4 * Num4x4BlocksHighLookup[bsize];
        var (range, interval) = Sf.MeshPatterns[0];
        result = centre;
        if (range < minRange || range > maxRange || interval < 1 || interval > range) return int.MaxValue;
        var full = new Mv(r.Row >> 3, r.Col >> 3);
        int divisor = range / interval;
        range = Math.Min(Math.Max(range, 5 * Math.Max(Math.Abs((int)centre.Row), Math.Abs((int)centre.Col)) / 4), maxRange);
        interval = Math.Max(interval, range / divisor);
        MeshSearch(full, ref result, range, interval, sadPerBit, w, h);
        if (interval > 1 && range > minRange)
            for (int i = 1; i < Sf.MeshPatterns.Length; i++)
            {
                MeshSearch(full, ref result, Sf.MeshPatterns[i].Range, Sf.MeshPatterns[i].Interval, sadPerBit, w, h);
                if (Sf.MeshPatterns[i].Interval == 1) break;
            }
        int best = GetMvPredVar(result, r, bsize, true);
        if (costs.Length > 0) CalcIntCostList(r, sadPerBit, w, h, result, costs);
        return best;
    }

    /// <summary>vp9_full_pixel_search.</summary>
    public int FullPixelSearch(int bsize, ref Mv start, int stepParam, SearchMethod method, int errorPerBit, Span<int> costs, Mv r, out Mv best, int varMax, bool rd)
    {
        costs.Fill(int.MaxValue);
        int var = 0;
        const int fast = MaxMvSearchSteps - 2;
        switch (method)
        {
            case SearchMethod.FastDiamond: var = PatternSearch(Pattern.Diamond, true, ref start, Math.Max(fast, stepParam), errorPerBit, false, costs, bsize, r, out best); break;
            case SearchMethod.FastHex: var = PatternSearch(Pattern.Hex, false, ref start, Math.Max(fast, stepParam), errorPerBit, false, costs, bsize, r, out best); break;
            case SearchMethod.Hex: var = PatternSearch(Pattern.Hex, false, ref start, stepParam, errorPerBit, true, costs, bsize, r, out best); break;
            case SearchMethod.Square: var = PatternSearch(Pattern.Square, false, ref start, stepParam, errorPerBit, true, costs, bsize, r, out best); break;
            case SearchMethod.BigDiamond: var = PatternSearch(Pattern.Diamond, true, ref start, stepParam, errorPerBit, true, costs, bsize, r, out best); break;
            default: var = FullPixelDiamond(bsize, ref start, stepParam, errorPerBit, MaxMvSearchSteps - 1 - stepParam, true, Sf.Mv.UseDownsampledSad, costs, r, out best); break;
        }
        bool exhaustive = method == SearchMethod.Mesh;
        if (method == SearchMethod.Nstep && Sf.ExhaustiveSearchesThresh < int.MaxValue && !Cpi.Rc.IsSrcFrameAltRef)
            exhaustive = var > Sf.ExhaustiveSearchesThresh >> (8 - (BWidthLog2Lookup[bsize] + BHeightLog2Lookup[bsize]));
        if (exhaustive)
        {
            int error = FullPixelExhaustive(bsize, best, errorPerBit, costs, r, out var mv);
            if (error < var) (var, best) = (error, mv);
        }
        if (method is not (SearchMethod.Nstep or SearchMethod.Mesh) && rd && var < varMax) var = GetMvPredVar(best, r, bsize, true);
        return var;
    }

    // --- projections ---

    private readonly short[] _hbuf = new short[128 + 16], _vbuf = new short[128], _srcHbuf = new short[64 + 16], _srcVbuf = new short[64];

    /// <summary>vpx_int_pro_row: averages of 16 columns.</summary>
    private static void ProjectColumns(Span<short> o, byte[] a, int i, int stride, int width, int height)
    {
        // the divisor height / 2 is a power of two
        int x = 0, shift = BitOperations.Log2((uint)height >> 1);
        for (; x <= width - 32; x += 32)
        {
            Vector256<short> s = default, t = default;
            for (int y = 0, p = i + x; y < height; y++, p += stride)
            {
                s += Simd.Widen16(Simd.Load16(a, p));
                t += Simd.Widen16(Simd.Load16(a, p + 16));
            }
            (s.AsUInt16() >> shift).AsInt16().CopyTo(o.Slice(x, 16));
            (t.AsUInt16() >> shift).AsInt16().CopyTo(o.Slice(x + 16, 16));
        }
        for (; x < width; x += 16)
        {
            Vector256<short> s = default;
            for (int y = 0, p = i + x; y < height; y++, p += stride) s += Simd.Widen16(Simd.Load16(a, p));
            (s.AsUInt16() >> shift).AsInt16().CopyTo(o.Slice(x, 16));
        }
    }

    /// <summary>The sums of <paramref name="count"/> rows, which are 8, 16, 32 or 64 samples wide.</summary>
    private static void ProjectRows(Span<short> o, byte[] a, int i, int stride, int width, int count, int shift)
    {
        o = o[..count];
        if (width < 16)
            for (int y = 0; y < o.Length; y++, i += stride)
            {
                int s = 0;
                foreach (byte v in a.AsSpan(i, width)) s += v;
                o[y] = (short)(s >> shift);
            }
        else
            for (int y = 0; y < o.Length; y++, i += stride) o[y] = (short)(VpxDsp.SumOfRow(a, i, width) >> shift);
    }

    private static int VectorVar(ReadOnlySpan<short> r, ReadOnlySpan<short> s, int bwl)
    {
        int width = 4 << bwl;
        Vector256<int> sse = default, mean = default;
        r = r[..width];
        s = s[..width];
        for (int i = 0; i < width; i += 16)
        {
            var d = Vector256.Create(r.Slice(i, 16)) - Vector256.Create(s.Slice(i, 16));
            mean += VpxDsp.Madd(d, Vector256<short>.One);
            sse += VpxDsp.Madd(d, d);
        }
        int m = Vector256.Sum(mean);
        return Vector256.Sum(sse) - (m * m >> (bwl + 2));
    }

    private static int VectorMatch(ReadOnlySpan<short> r, ReadOnlySpan<short> s, int bwl)
    {
        int bw = 4 << bwl, best = int.MaxValue, offset = 0;
        for (int d = 0; d <= bw; d += 16)
        {
            int sad = VectorVar(r[d..], s, bwl);
            if (sad < best) (best, offset) = (sad, d);
        }
        for (int step = 8; step > 0; step >>= 1)
        {
            int center = offset;
            for (int d = -step; d <= step; d += 2 * step)
            {
                int pos = offset + d;
                if (pos < 0 || pos > bw) continue;
                int sad = VectorVar(r[pos..], s, bwl);
                if (sad < best) (best, center) = (sad, pos);
            }
            offset = center;
        }
        return offset - (bw >> 1);
    }

    /// <summary>vp9_int_pro_motion_estimation: a vector from the sums of rows and columns; it is stored in the block.</summary>
    public int IntProMotionEstimation(int bsize, Mv r)
    {
        int bwl = BWidthLog2Lookup[bsize], bhl = BHeightLog2Lookup[bsize], bw = 4 << bwl, bh = 4 << bhl;
        ref var mv = ref Mi.Mv[0];
        if (Cm.BitDepth != 8)
        {
            mv = default;
            return SadAt(0, 0, bw, bh);
        }
        var (src, pre) = (Planes[0].Src, Planes[0].Pre[0]);
        int norm = 3 + (bw >> 5);
        ProjectColumns(_hbuf, pre.Buf, pre.Off - (bw >> 1), pre.Stride, 2 * bw, bh);
        ProjectRows(_vbuf, pre.Buf, pre.Off - (bh >> 1) * pre.Stride, pre.Stride, bw, 2 * bh, norm);
        ProjectColumns(_srcHbuf, src.Buf, src.Off, src.Stride, bw, bh);
        ProjectRows(_srcVbuf, src.Buf, src.Off, src.Stride, bw, bh, norm);
        int col = VectorMatch(_hbuf, _srcHbuf, bwl), row = VectorMatch(_vbuf, _srcVbuf, bhl);
        int best = SadAt(row, col, bw, bh), at = pre.Off + row * pre.Stride + col;
        mv = new Mv(row, col);
        var sads = Dsp.Sad4(src.Buf, src.Off, src.Stride, pre.Buf, Vector128.Create(at - pre.Stride, at - 1, at + 1, at + pre.Stride), pre.Stride, bw, bh);
        ReadOnlySpan<sbyte> pos = [-1, 0, 0, -1, 0, 1, 1, 0];
        for (int i = 0; i < 4; i++)
        {
            if (sads[i] >= best) continue;
            best = sads[i];
            mv = new Mv(row + pos[2 * i], col + pos[2 * i + 1]);
        }
        row += sads[0] < sads[3] ? -1 : 1;
        col += sads[1] < sads[2] ? -1 : 1;
        int sad = SadAt(row, col, bw, bh);
        if (best > sad)
        {
            mv = new Mv(row, col);
            best = sad;
        }
        mv = new Mv(mv.Row * 8, mv.Col * 8);
        var l = SubpelLimits(Limits, r);
        mv.Clamp(l.ColMin, l.ColMax, l.RowMin, l.RowMax);
        return best;
    }
}
