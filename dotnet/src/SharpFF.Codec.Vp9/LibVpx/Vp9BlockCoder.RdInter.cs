// Port of libvpx vp9/encoder/vp9_rdopt.c, inter searches (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Numerics;
using System.Runtime.CompilerServices;
using static SharpFF.Codec.LibVpx.Vp9Const;
using static SharpFF.Codec.LibVpx.Vp9EncTables;

namespace SharpFF.Codec.LibVpx;

internal sealed partial class Vp9BlockCoder
{
    private const int SecondRefMask = 1 << AltrefFrame | 1, IndexSkipThresh = 115, MinEarlyTermIndex = 3, LastNewMvIndex = 6;
    private const int InterNearestNearZero = 1 << NearestMv | 1 << NearMv | 1 << ZeroMv;

    /// <summary>vp9_mode_order: mode and references.</summary>
    private static ReadOnlySpan<sbyte> ModeOrder =>
    [
        NearestMv, 1, -1, NearestMv, 3, -1, NearestMv, 2, -1, DcPred, 0, -1, NewMv, 1, -1, NewMv, 3, -1, NewMv, 2, -1, NearMv, 1, -1, NearMv, 3, -1, NearMv, 2, -1,
        ZeroMv, 1, -1, ZeroMv, 2, -1, ZeroMv, 3, -1, NearestMv, 1, 3, NearestMv, 2, 3, TmPred, 0, -1, NearMv, 1, 3, NewMv, 1, 3, NearMv, 2, 3, NewMv, 2, 3, ZeroMv, 1, 3, ZeroMv, 2, 3,
        HPred, 0, -1, VPred, 0, -1, D135Pred, 0, -1, D207Pred, 0, -1, D153Pred, 0, -1, D63Pred, 0, -1, D117Pred, 0, -1, D45Pred, 0, -1,
    ];
    /// <summary>vp9_ref_order.</summary>
    private static ReadOnlySpan<sbyte> RefOrder => [1, -1, 2, -1, 3, -1, 1, 3, 2, 3, 0, -1];

    /// <summary>What a mode costs while it is examined.</summary>
    private struct ModeCost
    {
        public int Rate2, RateY, RateUv;
        public long Dist, TotalSse;
        public bool Skippable, DisableSkip;
    }

    /// <summary>The positions of the block in the references, by reference and plane.</summary>
    private readonly Buf2D[] _refs = new Buf2D[4 * 3];
    private readonly byte[] _interTmp = new byte[3 * 64 * 64 * 2], _filmRecon = new byte[64 * 64 * 2], _secondPred = new byte[64 * 64 * 2];
    private readonly ModeInfo _bestMode = new(), _tmpBestMode = new();
    private int MvStepParam => Cpi.MvStepParam;

    private int InterModeCost(int mode, int ctx) => _interModeCost[ctx * 4 + mode - NearestMv];

    /// <summary>check_best_zero_mv: a zero vector is tried only with the cheapest mode that has it.</summary>
    private bool CheckBestZeroMv(ReadOnlySpan<Mv> f, int mode, int ref0, int ref1)
    {
        if (mode == NewMv || !f[mode * 4 + ref0].IsZero || (ref1 > IntraFrame && !f[mode * 4 + ref1].IsZero)) return true;
        int ctx = MiExt.ModeContext[ref0], near = InterModeCost(NearMv, ctx), nearest = InterModeCost(NearestMv, ctx), zero = InterModeCost(ZeroMv, ctx);
        if (mode == NearMv) return near <= zero;
        if (mode == NearestMv) return nearest <= zero;
        bool Zero(ReadOnlySpan<Mv> v, int m) => v[m * 4 + ref0].IsZero && (ref1 <= IntraFrame || v[m * 4 + ref1].IsZero);
        return !((zero >= nearest && Zero(f, NearestMv)) || (zero >= near && Zero(f, NearMv)));
    }

    private static bool CloseAndCheaper(Mv a, Mv b, int rate, int otherRate) => Math.Abs(b.Col - a.Col) + Math.Abs(b.Row - a.Row) <= 3 && otherRate < rate;

    /// <summary>skip_single_mode_based_on_mode_rate.</summary>
    private static bool SkipSingleMode(ReadOnlySpan<Mv> f, ReadOnlySpan<int> rates, int mode, int ref0, int rate, int bestIndex)
    {
        if (mode is NearestMv or NewMv || (bestIndex > 0 && ref0 == ModeOrder[bestIndex * 3 + 1])) return false;
        var mv = f[mode * 4 + ref0];
        return CloseAndCheaper(mv, f[NearestMv * 4 + ref0], rate, rates[0]) || CloseAndCheaper(mv, f[NewMv * 4 + ref0], rate, rates[NewMv - NearestMv])
            || (mode != NearMv && CloseAndCheaper(mv, f[NearMv * 4 + ref0], rate, rates[NearMv - NearestMv]));
    }

    private static bool HasSubpel(Mv mv) => ((mv.Row | mv.Col) & 15) != 0;
    /// <summary>mv_check_bounds.</summary>
    private bool OutOfBounds(Mv mv) => !Limits.Contains(new Mv(mv.Row >> 3, mv.Col >> 3));

    /// <summary>get_joint_search_iters.</summary>
    private static int JointSearchIterations(int level, int bsize) => level >= 2 ? 0 : level == 1 ? bsize < Block8x8 ? 0 : bsize <= Block16x16 ? 2 : 4 : 4;

    /// <summary>The list of costs around the best whole sample position, when the method for the fractions uses it.</summary>
    public Span<int> CondCosts(Span<int> costs) => SubpelMethod != SubpelMethod.Tree ? costs : default;

    /// <summary>joint_motion_search: improves the two vectors of a compound prediction in turn.</summary>
    private void JointMotionSearch(int bsize, Span<Mv> frameMv, ReadOnlySpan<Mv> newMv, out int rateMv, int iterations)
    {
        int pw = 4 * Num4x4BlocksWideLookup[bsize], ph = 4 * Num4x4BlocksHighLookup[bsize];
        Span<int> refs = [Mi.RefFrame[0], Math.Max(Mi.RefFrame[1], 0)];
        Span<Mv> refMv = [MiExt.RefMvs[refs[0]][0], MiExt.RefMvs[refs[1]][0]];
        Span<Mv> iter = Zeroed(_jointIter);
        Span<uint> last = [uint.MaxValue, uint.MaxValue];
        for (int r = 0; r < 2; r++) frameMv[refs[r]] = iter[r] = newMv[refs[r]];
        var p = Planes[0];
        for (int i = 0; i < iterations; i++)
        {
            int id = i & 1;
            if (i >= 2 && iter[(i - 2) * 2 + 1 - id] == iter[i * 2 + 1 - id])
            {
                Mv a = iter[i * 2 + id], b = iter[(i - 2) * 2 + id];
                if (a.Row >> 3 == b.Row >> 3 && a.Col >> 3 == b.Col >> 3) break;
            }
            var saved = p.Pre[0];
            var other = p.Pre[1 - id];
            var mv = frameMv[refs[1 - id]];
            Dsp.Inter(other.Buf, other.Off + (mv.Row >> 3) * other.Stride + (mv.Col >> 3), other.Stride, _secondPred, 0, pw, pw, ph, Mi.InterpFilter, (mv.Col & 7) * 2, (mv.Row & 7) * 2, false);
            if (id != 0) p.Pre[0] = p.Pre[1];
            var limits = Limits;
            SetMvSearchRange(ref Limits, refMv[id]);
            var tmp = frameMv[refs[id]];
            tmp = new Mv(tmp.Row >> 3, tmp.Col >> 3);
            uint best = (uint)RefiningSearch8(ref tmp, SadPerBit16, 3, bsize, refMv[id], _secondPred);
            if (best < uint.MaxValue) best = (uint)GetMvPredAvgVar(tmp, refMv[id], _secondPred, bsize);
            Limits = limits;
            if (best < uint.MaxValue)
                best = FindSubpel(SubpelMethod, ref tmp, refMv[id], Cm.AllowHighPrecisionMv, ErrorPerBit, pw, ph, 0, Sf.Mv.SubpelSearchLevel, default, true, out _, out _, _secondPred,
                    Sf.UseAccurateSubpelSearch);
            if (id != 0) p.Pre[0] = saved;
            if (best >= last[id]) break;
            frameMv[refs[id]] = tmp;
            last[id] = best;
            if (i < iterations - 1) (iter[i * 2 + 2], iter[i * 2 + 3]) = (frameMv[refs[0]], frameMv[refs[1]]);
        }
        rateMv = 0;
        for (int r = 0; r < 2; r++) rateMv += MvBitCost(frameMv[refs[r]], MiExt.RefMvs[refs[r]][0], 108);
    }

    // --- blocks smaller than 8x8 ---

    /// <summary>SEG_RDSTAT.</summary>
    private struct SegmentStats
    {
        public int Eobs, Rate, RateY;
        public long Dist, Sse, Cost;
        public Pair<Mv> Mvs;
        public Pair<byte> Above, Left;
    }

    /// <summary>The statistics of BEST_SEG_INFO for the three filters: [filter][block][mode].</summary>
    private readonly SegmentStats[] _segments = new SegmentStats[3 * 16];
    private readonly Mv[] _segMvs = new Mv[4 * 4];

    /// <summary>set_and_cost_bmi_mvs.</summary>
    private int SetSubBlockMvs(int i, int mode, Span<Mv> thisMv, ReadOnlySpan<Mv> f, ReadOnlySpan<Mv> segMvs)
    {
        int cost = 0, refs = Mi.HasSecondRef ? 2 : 1;
        for (int r = 0; r < refs; r++)
        {
            int rf = Mi.RefFrame[r];
            thisMv[r] = mode == NewMv ? segMvs[rf] : mode == ZeroMv ? default : f[mode * 4 + rf];
            if (mode == NewMv) cost += MvBitCost(thisMv[r], MiExt.RefMvs[rf][0], 120);
            Mi.Bmi[i].Mv[r] = thisMv[r];
        }
        Mi.Bmi[i].Mode = mode;
        if (Num4x4BlocksWideLookup[Mi.SbType] > 1) Mi.Bmi[i + 1] = Mi.Bmi[i];
        if (Num4x4BlocksHighLookup[Mi.SbType] > 1) Mi.Bmi[i + 2] = Mi.Bmi[i];
        return InterModeCost(mode, MiExt.ModeContext[Mi.RefFrame[0]]) + cost;
    }

    /// <summary>encode_inter_mb_segment.</summary>
    private long EncodeSegment(long bestYrd, int i, ref SegmentStats s)
    {
        var p = Planes[0];
        int w = 4 * Num4x4BlocksWideLookup[Mi.SbType], h = 4 * Num4x4BlocksHighLookup[Mi.SbType], x = 4 * (i & 1), y = 4 * (i >> 1);
        int d = p.Dst.Off + y * p.Dst.Stride + x;
        for (int r = 0, n = Mi.HasSecondRef ? 2 : 1; r < n; r++)
        {
            ref var pre = ref p.Pre[r];
            var mv = Mi.Bmi[i].Mv[r];
            Dsp.Inter(pre.Buf, pre.Off + (y + (mv.Row >> 3)) * pre.Stride + x + (mv.Col >> 3), pre.Stride, p.Dst.Buf, d, p.Dst.Stride, w, h, Mi.InterpFilter, (mv.Col & 7) * 2, (mv.Row & 7) * 2, r != 0);
        }
        Dsp.Subtract(h, w, p.SrcDiff.AsSpan(8 * y + x), 8, p.Src.Buf, p.Src.Off + y * p.Src.Stride + x, p.Src.Stride, p.Dst.Buf, d, p.Dst.Stride);
        long dist = 0, sse = 0;
        int rate = 0, k = i;
        var so = Vp9Scan.Get(Tx4x4, DctDct);
        for (int row = 0; row < h / 4; row++)
            for (int col = 0; col < w / 4; col++)
            {
                k += row * 2 + col;
                Span<int> coeff = p.Coeff(16 * k, 16), dq = p.DQCoeff(16 * k, 16);
                Forward(Tx4x4, DctDct, p.SrcDiff.AsSpan(4 * ((k >> 1) * 8 + (k & 1))), 8, coeff);
                // C always uses the function for deeper video here; it differs only for coefficients that 8 bit video cannot have
                p.Eob(k) = (ushort)p.Q.QuantizeB(coeff, p.QCoeff(16 * k, 16), dq, so, false, Dsp.High);
                dist += BlockError(coeff, dq, out long ssz);
                sse += ssz;
                rate += CostCoeffs(0, k, Tx4x4, s.Above[k & 1] + s.Left[k >> 1], so);
                s.Above[k & 1] = s.Left[k >> 1] = p.Eob(k) > 0 ? (byte)1 : (byte)0;
                if (Math.Min(RdCostOf(rate, dist >> 2), RdCostOf(0, sse >> 2)) >= bestYrd) return long.MaxValue;
            }
        (s.Dist, s.RateY, s.Sse) = (dist >> 2, rate, sse >> 2);
        return RdCostOf(rate, dist >> 2);
    }

    private static void Shift(ref Buf2D b, int i) => b.Off += 4 * ((i >> 1) * b.Stride + (i & 1));

    /// <summary>rd_pick_best_sub8x8_mode.</summary>
    private long PickSub8x8(long bestSoFar, ref RdStats y, ref int rateY, int mvThresh, int filter, int miRow, int miCol)
    {
        int bsize = Mi.SbType, wide = Num4x4BlocksWideLookup[bsize], high = Num4x4BlocksHighLookup[bsize], refs = Mi.HasSecondRef ? 2 : 1;
        int ref0 = Mi.RefFrame[0], ref1 = Mi.RefFrame[1], modeMask = Sf.InterModeMask[bsize], mvThreshBlock = mvThresh / 4;
        var stats = _segments.AsSpan(filter * 16, 16);
        stats.Clear();
        var bestRef = MiExt.RefMvs[ref0][0];
        var mvp = bestRef;
        var p = Planes[0];
        Pair<byte> above = default, left = default;
        for (int i = 0; i < 2; i++) (above[i], left[i]) = (p.Above[i], p.Left[i]);
        Span<Mv> modeMv = _subModeMv, f = _subF;
        Span<int> costList = Zeroed(_subCostList);
        long totalRd = 0, dist = 0, sse = 0;
        int rate = 0, totalRateY = 0;
        for (int by = 0; by < 2; by += high)
            for (int bx = 0; bx < 2; bx += wide)
            {
                int block = by * 2 + bx, selected = ZeroMv;
                long best = long.MaxValue;
                var segMvs = _segMvs.AsSpan(block * 4, 4);
                modeMv.Clear();
                f.Clear();
                for (int r = 0; r < refs; r++)
                    AppendSub8x8Mvs(block, r, miRow, miCol, out f[NearestMv * 4 + Mi.RefFrame[r]], out f[NearMv * 4 + Mi.RefFrame[r]], ref MiExt.ModeContext);
                for (int mode = NearestMv; mode <= NewMv; mode++)
                {
                    int m = mode - NearestMv;
                    ref var s = ref stats[block * 4 + m];
                    s.Cost = long.MaxValue;
                    if ((modeMask & 1 << mode) == 0 || !CheckBestZeroMv(f, mode, ref0, ref1)) continue;
                    var src = p.Src;
                    var pre = p.Pre;
                    (s.Above, s.Left) = (above, left);
                    if (refs == 1 && mode == NewMv && segMvs[ref0] == Mv.Invalid)
                    {
                        if (best < mvThreshBlock) break;
                        if (Cpi.Oxcf.Mode != EncodeMode.Best && block > 0) mvp = Mi.Bmi[block == 2 ? 0 : block - 1].Mv[0];
                        int maxMv = block == 0 ? MaxMvContext[ref0] : Math.Max(Math.Abs((int)mvp.Row), Math.Abs((int)mvp.Col)) >> 3;
                        int step = Sf.Mv.AutoMvStepSize && Cm.ShowFrame ? (InitSearchRange(maxMv) + MvStepParam) / 2 : MvStepParam;
                        var start = new Mv(mvp.Row >> 3, mvp.Col >> 3);
                        if (Sf.AdaptiveMotionSearch)
                        {
                            var pred = PredMv[ref0];
                            if (pred.Row != short.MaxValue && pred.Col != short.MaxValue) start = new Mv(pred.Row >> 3, pred.Col >> 3);
                            step = Math.Max(step, 8);
                        }
                        Shift(ref p.Src, block);
                        Shift(ref p.Pre[0], block);
                        var limits = Limits;
                        SetMvSearchRange(ref Limits, bestRef);
                        int e = FullPixelSearch(bsize, ref start, step, Sf.Mv.SearchMethod, SadPerBit4, CondCosts(costList), bestRef, out var mv, int.MaxValue, true);
                        Limits = limits;
                        if ((uint)e < uint.MaxValue)
                        {
                            FindSubpel(SubpelMethod, ref mv, bestRef, Cm.AllowHighPrecisionMv, ErrorPerBit, 4 * wide, 4 * high, Sf.Mv.SubpelForceStop, Sf.Mv.SubpelSearchLevel, CondCosts(costList), true,
                                out _, out uint predSse, null, Sf.UseAccurateSubpelSearch);
                            PredSse[ref0] = predSse;
                            segMvs[ref0] = mv;
                        }
                        PredMv[ref0] = mv;
                        (p.Src, p.Pre) = (src, pre);
                    }
                    if (refs == 2 && (segMvs[ref1] == Mv.Invalid || segMvs[ref0] == Mv.Invalid)) continue;
                    if (refs == 2 && mode == NewMv && Mi.InterpFilter == EightTap)
                    {
                        int iterations = JointSearchIterations(Sf.CompInterJointSearchIterLevel, bsize);
                        if (iterations != 0)
                        {
                            Shift(ref p.Src, block);
                            Shift(ref p.Pre[0], block);
                            Shift(ref p.Pre[1], block);
                            JointMotionSearch(bsize, f.Slice(mode * 4, 4), segMvs, out _, iterations);
                            segMvs[ref0] = f[mode * 4 + ref0];
                            segMvs[ref1] = f[mode * 4 + ref1];
                            (p.Src, p.Pre) = (src, pre);
                        }
                    }
                    var mvs = modeMv.Slice(mode * 2, 2);
                    s.Rate = SetSubBlockMvs(block, mode, mvs, f, segMvs);
                    for (int r = 0; r < refs; r++)
                    {
                        s.Mvs[r] = mvs[r];
                        if (wide > 1) stats[(block + 1) * 4 + m].Mvs[r] = mvs[r];
                        if (high > 1) stats[(block + 2) * 4 + m].Mvs[r] = mvs[r];
                    }
                    if (OutOfBounds(mvs[0]) || (refs == 2 && OutOfBounds(mvs[1]))) continue;
                    if (filter > 0)
                    {
                        // whole sample vectors give the same prediction with every filter
                        bool subpel = HasSubpel(mvs[0]) || (refs == 2 && HasSubpel(mvs[1]));
                        int from = 0;
                        bool Same(ref SegmentStats o, ReadOnlySpan<Mv> v) => v[0] == o.Mvs[0] && (refs == 1 || v[1] == o.Mvs[1]);
                        bool have = Same(ref _segments[block * 4 + m], mvs);
                        if (filter > 1 && !subpel && !have)
                        {
                            from = 1;
                            have = Same(ref _segments[16 + block * 4 + m], mvs);
                        }
                        if (!subpel && have && _segments[from * 16 + block * 4 + m].Cost < long.MaxValue)
                        {
                            s = _segments[from * 16 + block * 4 + m];
                            if (wide > 1) stats[(block + 1) * 4 + m].Eobs = _segments[from * 16 + (block + 1) * 4 + m].Eobs;
                            if (high > 1) stats[(block + 2) * 4 + m].Eobs = _segments[from * 16 + (block + 2) * 4 + m].Eobs;
                            if (s.Cost < best) (selected, best) = (mode, s.Cost);
                            continue;
                        }
                    }
                    s.Cost = EncodeSegment(bestSoFar - totalRd, block, ref s);
                    if (s.Cost < long.MaxValue)
                    {
                        s.Cost += RdCostOf(s.Rate, 0);
                        s.Rate += s.RateY;
                        s.Eobs = p.Eob(block);
                        if (wide > 1) stats[(block + 1) * 4 + m].Eobs = p.Eob(block + 1);
                        if (high > 1) stats[(block + 2) * 4 + m].Eobs = p.Eob(block + 2);
                    }
                    if (s.Cost < best) (selected, best) = (mode, s.Cost);
                }
                if (best != long.MaxValue)
                {
                    ref var s = ref stats[block * 4 + selected - NearestMv];
                    (above, left) = (s.Above, s.Left);
                    SetSubBlockMvs(block, selected, modeMv.Slice(selected * 2, 2), f, segMvs);
                    rate += s.Rate;
                    dist += s.Dist;
                    sse += s.Sse;
                    totalRateY += s.RateY;
                    totalRd += s.Cost;
                }
                if (best == long.MaxValue || totalRd > bestSoFar)
                {
                    foreach (ref var s in stats[((block + 1) * 4)..]) s.Cost = long.MaxValue;
                    return long.MaxValue;
                }
            }
        for (int i = 0; i < 4; i++)
        {
            ref var s = ref stats[i * 4 + Mi.Bmi[i].Mode - NearestMv];
            Mi.Bmi[i].Mv[0] = s.Mvs[0];
            if (refs == 2) Mi.Bmi[i].Mv[1] = s.Mvs[1];
            p.Eob(i) = (ushort)s.Eobs;
        }
        y = new RdStats { Rate = rate, Dist = dist, Sse = sse, Skippable = IsSkippableInPlane(Block8x8, 0) };
        rateY = totalRateY;
        Mi.Mode = Mi.Bmi[3].Mode;
        return totalRd;
    }

    // --- costs and candidates ---

    /// <summary>estimate_ref_frame_costs; returns the probability of compound prediction.</summary>
    private int EstimateRefFrameCosts(int segment, Span<int> single, Span<int> comp)
    {
        single.Clear();
        comp.Clear();
        if (Cm.Seg.Active(segment, SegRefFrame)) return 128;
        var fc = Cm.Fc;
        int intraInter = fc.IntraInter[IntraInterContext()], compProb = 128, baseCost = Vp9Cost.One(intraInter);
        bool select = Cm.ReferenceMode == ReferenceModeSelect;
        if (select) compProb = fc.CompInter[ReferenceModeContext()];
        single[IntraFrame] = Vp9Cost.Zero(intraInter);
        if (Cm.ReferenceMode != CompoundReference)
        {
            int p1 = fc.SingleRef[SingleRefContext1() * 2], p2 = fc.SingleRef[SingleRefContext2() * 2 + 1], c = baseCost + (select ? Vp9Cost.Zero(compProb) : 0);
            single[LastFrame] = c + Vp9Cost.Zero(p1);
            single[GoldenFrame] = c + Vp9Cost.One(p1) + Vp9Cost.Zero(p2);
            single[AltrefFrame] = c + Vp9Cost.One(p1) + Vp9Cost.One(p2);
        }
        else single[LastFrame] = single[GoldenFrame] = single[AltrefFrame] = 512;
        if (Cm.ReferenceMode != SingleReference)
        {
            int p = fc.CompRef[CompRefContext()], c = baseCost + (select ? Vp9Cost.One(compProb) : 0);
            comp[LastFrame] = c + Vp9Cost.Zero(p);
            comp[GoldenFrame] = c + Vp9Cost.One(p);
        }
        else comp[LastFrame] = comp[GoldenFrame] = 512;
        return compProb;
    }

    /// <summary>store_coding_context.</summary>
    private void StoreCodingContext(ModeContext ctx, int index, ReadOnlySpan<long> predDiff, ReadOnlySpan<long> filterDiff, bool skippable)
    {
        (ctx.Skip, ctx.Skippable, ctx.BestModeIndex) = (Skip, skippable, index);
        ctx.Mic.CopyFrom(Mi);
        ctx.MiExt.CopyFrom(MiExt);
        (ctx.SinglePredDiff, ctx.CompPredDiff, ctx.HybridPredDiff) = ((int)predDiff[SingleReference], (int)predDiff[CompoundReference], (int)predDiff[ReferenceModeSelect]);
        for (int i = 0; i < 4; i++) ctx.BestFilterDiff[i] = filterDiff[i];
    }

    /// <summary>setup_buffer_inter.</summary>
    private void SetupBufferInter(int refFrame, int bsize, int miRow, int miCol, Span<Mv> f)
    {
        var picture = RefPicture(refFrame);
        for (int i = 0; i < 3; i++) _refs[refFrame * 3 + i].Set(At(picture, i, miRow, miCol));
        ref var candidates = ref MiExt.RefMvs[refFrame];
        FindMvRefs(Mi, refFrame, out candidates, -1, miRow, miCol, ref MiExt.ModeContext);
        FindBestRefMvs(Cm.AllowHighPrecisionMv, ref candidates, out f[NearestMv * 4 + refFrame], out f[NearMv * 4 + refFrame]);
        if (bsize >= Block8x8) PredictMv(_refs[refFrame * 3], refFrame, bsize);
    }

    /// <summary>single_motion_search.</summary>
    private void SingleMotionSearch(int bsize, out Mv result, out int rateMv)
    {
        int r = Mi.RefFrame[0], bestPred = MvBestRefIndex[r];
        var refMv = MiExt.RefMvs[r][0];
        Span<Mv> pred = [refMv, MiExt.RefMvs[r][1], PredMv[r]];
        Span<int> costList = Zeroed(_singleCostList);
        rateMv = 0;
        int step = Sf.Mv.AutoMvStepSize && Cm.ShowFrame ? (InitSearchRange(MaxMvContext[r]) + MvStepParam) / 2 : MvStepParam;
        int bw = BWidthLog2Lookup[bsize], bh = BHeightLog2Lookup[bsize];
        if (Sf.AdaptiveMotionSearch)
        {
            if (bsize < Block64x64) step = Math.Max(step, 2 * (4 - Math.Min(bh, bw)));
            if (PredMvSad[r] >> (bw + bh + 4) < 5) step += 2;
            for (int i = LastFrame; i <= AltrefFrame && Cm.ShowFrame; i++)
                if (PredMvSad[r] >> 3 > PredMvSad[i])
                {
                    PredMv[r] = new Mv(short.MaxValue, short.MaxValue);
                    result = Mv.Invalid;
                    return;
                }
        }
        var limits = Limits;
        SetMvSearchRange(ref Limits, refMv);
        var start = new Mv(pred[bestPred].Row >> 3, pred[bestPred].Col >> 3);
        int best = FullPixelSearch(bsize, ref start, step, Sf.Mv.SearchMethod, SadPerBit16, CondCosts(costList), refMv, out result, int.MaxValue, true);
        if (Sf.EnhancedFullPixelMotionSearch)
            for (int i = 0; i < 3; i++)
            {
                if (pred[i].Row == short.MaxValue || pred[i].Col == short.MaxValue || i == bestPred) continue;
                var before = pred[i > 0 ? i - 1 : bestPred];
                int dr = pred[i].Row - before.Row >> 3, dc = pred[i].Col - before.Col >> 3;
                if (dr == 0 && dc == 0) continue;
                int s = BitOperations.Log2((uint)(Math.Abs(dr) + Math.Abs(dc) + 1 >> 1));
                if (s <= 0) continue;
                start = new Mv(pred[i].Row >> 3, pred[i].Col >> 3);
                int e = FullPixelSearch(bsize, ref start, Math.Max(step, MaxMvSearchSteps - s), Sf.Mv.SearchMethod, SadPerBit16, CondCosts(costList), refMv, out var mv, int.MaxValue, true);
                if (e < best) (result, best) = (mv, e);
            }
        Limits = limits;
        if (best < int.MaxValue)
        {
            FindSubpel(SubpelMethod, ref result, refMv, Cm.AllowHighPrecisionMv, ErrorPerBit, 4 << bw, 4 << bh, Sf.Mv.SubpelForceStop, Sf.Mv.SubpelSearchLevel, CondCosts(costList), true, out _,
                out uint sse, null, Sf.UseAccurateSubpelSearch);
            PredSse[r] = sse;
        }
        rateMv = MvBitCost(result, refMv, 108);
        PredMv[r] = result;
    }

    private static bool ZeroOrInvalid(Mv mv) => mv.IsZero || mv == Mv.Invalid;
    /// <summary>discount_newmv_test: the start of a new motion is made cheaper.</summary>
    private bool DiscountNewMv(int mode, Mv mv, ReadOnlySpan<Mv> f, int r) =>
        !Cpi.Rc.IsSrcFrameAltRef && mode == NewMv && !mv.IsZero && ZeroOrInvalid(f[NearestMv * 4 + r]) && ZeroOrInvalid(f[NearMv * 4 + r]);

    private void UseTemporaryDst()
    {
        for (int i = 0; i < 3; i++) Planes[i].Dst.Set(new Buf2D(_interTmp, i * 64 * 64, 64));
    }

    private void RestoreDst(in Triple<Buf2D> dst)
    {
        for (int i = 0; i < 3; i++) Planes[i].Dst.Set(dst[i]);
    }

    /// <summary>What handle_inter_mode keeps over the modes of a block.</summary>
    private struct FilterSearch
    {
        public long Mask;
        public Quad<long> Cache;
    }

    private int ChessBoard(int bsize, int miRow, int miCol) => (miRow + miCol >> MiWidthLog2Lookup[bsize]) + (Cm.CurrentVideoFrame & 1) & 1;

    /// <summary>handle_inter_mode; false when the mode is out of the question.</summary>
    private bool HandleInterMode(int bsize, ref ModeCost cost, byte[]? recon, Span<Mv> f, int miRow, int miCol, Span<Mv> singleNewMv, Span<byte> singleFilter, Span<bool> singleSkippable,
        Span<int> singleModeRate, long refBestRd, ref FilterSearch filters, int bestIndex)
    {
        bool compound = Mi.HasSecondRef;
        int mode = Mi.Mode, ref0 = Mi.RefFrame[0], ref1 = Math.Max(Mi.RefFrame[1], 0), bestFilter = Switchable, parity = ChessBoard(bsize, miRow, miCol), modeCtx = MiExt.ModeContext[ref0];
        var frameMv = f.Slice(mode * 4, 4);
        if (Sf.CbPredFilterSearch >= 2 && parity != 0)
        {
            int af = AboveMi is { IsInter: true } ? AboveMi.InterpFilter : Switchable, lf = LeftMi is { IsInter: true } ? LeftMi.InterpFilter : Switchable;
            if (mode != NewMv || af == lf) bestFilter = af;
        }
        if (compound)
        {
            if (frameMv[ref0] == Mv.Invalid || frameMv[ref1] == Mv.Invalid) return false;
            if (Sf.AdaptiveModeSearch && singleFilter[mode * 4 + ref0] == singleFilter[mode * 4 + ref1]) bestFilter = singleFilter[mode * 4 + ref0];
        }
        if (mode == NewMv)
        {
            int rateMv;
            if (compound)
            {
                int iterations = JointSearchIterations(Sf.CompInterJointSearchIterLevel, bsize);
                (frameMv[ref0], frameMv[ref1]) = (singleNewMv[ref0], singleNewMv[ref1]);
                if (iterations != 0) JointMotionSearch(bsize, frameMv, singleNewMv, out rateMv, iterations);
                else rateMv = MvBitCost(frameMv[ref0], MiExt.RefMvs[ref0][0], 108) + MvBitCost(frameMv[ref1], MiExt.RefMvs[ref1][0], 108);
                cost.Rate2 += rateMv;
            }
            else
            {
                SingleMotionSearch(bsize, out var mv, out rateMv);
                if (mv == Mv.Invalid) return false;
                frameMv[ref0] = Mi.Bmi[0].Mv[0] = singleNewMv[ref0] = mv;
                cost.Rate2 += DiscountNewMv(mode, mv, f, ref0) ? Math.Max(rateMv / 8, 1) : rateMv;
            }
        }
        for (int i = 0; i < (compound ? 2 : 1); i++)
        {
            var mv = frameMv[i == 0 ? ref0 : ref1];
            if (mode != NewMv) ClampMv2(ref mv);
            if (OutOfBounds(mv)) return false;
            Mi.Mv[i] = mv;
        }
        Triple<Buf2D> dst = default;
        for (int i = 0; i < 3; i++) dst[i] = Planes[i].Dst;
        int modeRate = InterModeCost(mode, modeCtx);
        cost.Rate2 += DiscountNewMv(mode, frameMv[ref0], f, ref0) ? Math.Min(modeRate, InterModeCost(NearestMv, modeCtx)) : modeRate;
        if (!compound && Sf.PruneSingleModeByMvDiff)
        {
            singleModeRate[mode - NearestMv] = cost.Rate2;
            if (SkipSingleMode(f, singleModeRate, mode, ref0, cost.Rate2, bestIndex)) return false;
        }
        if (RdCostOf(cost.Rate2, 0) > refBestRd && mode != NearestMv) return false;

        bool whole = !HasSubpel(Mi.Mv[0]) && !(compound && HasSubpel(Mi.Mv[1])), skipSb = false, needsCopy = false;
        long skipSse = long.MaxValue, rd, tmpRd = long.MaxValue, bestRd = long.MaxValue;
        Twelve<byte> skipTxfm = default;
        Twelve<long> bsse = default;
        for (int i = 0; i < 4; i++) filters.Cache[i] = long.MaxValue;
        int frameFilter = Cm.InterpFilter, rs;
        bool select = frameFilter == Switchable;
        if (frameFilter != Bilinear)
        {
            bool enable = Sf.CbPredFilterSearch == 0 || select || parity != 0;
            if (SourceVariance < Sf.DisableFilterSearchVarThresh) bestFilter = EightTap;
            else if (bestFilter == Switchable && enable)
            {
                int firstRate = 0;
                long firstDist = 0;
                for (int i = 0; i < SwitchableFilters; i++)
                {
                    bool tmpSkip = false;
                    long tmpSkipSse = long.MaxValue;
                    Mi.InterpFilter = i;
                    long rsRd = RdCostOf(SwitchableRate(), 0);
                    int rate;
                    long dist;
                    if (i > 0 && whole) (rate, dist) = (firstRate, firstDist);
                    else
                    {
                        if (i > 0 && Sf.AdaptiveInterpFilterSearch && (Sf.InterpFilterSearchMask & 1 << i) != 0) continue;
                        if (select ? i == 0 || needsCopy : frameFilter == i || (i == 0 && whole)) RestoreDst(dst);
                        else UseTemporaryDst();
                        if (!PredictAndModel(bsize, out rate, out dist, ref tmpSkip, ref tmpSkipSse, Sf.EarlyTermInterpSearchPlaneRd && frameFilter != i, select ? bestRd - rsRd : bestRd))
                        {
                            filters.Cache[i] = long.MaxValue;
                            continue;
                        }
                        if (i == 0 && whole) (firstRate, firstDist) = (rate, dist);
                    }
                    rd = RdCostOf(rate, dist);
                    filters.Cache[i] = rd;
                    filters.Cache[SwitchableFilters] = Math.Min(filters.Cache[SwitchableFilters], rd + rsRd);
                    if (select) rd += rsRd;
                    filters.Mask = Math.Max(filters.Mask, rd);
                    if (i == 0 && Sf.UseRdBreakout && refBestRd < long.MaxValue && rd / 2 > refBestRd)
                    {
                        RestoreDst(dst);
                        return false;
                    }
                    bool newBest = i == 0 || rd < bestRd;
                    if (newBest)
                    {
                        bestRd = rd;
                        bestFilter = i;
                        if (select && i != 0 && !whole) needsCopy = !needsCopy;
                    }
                    if (select ? newBest : frameFilter == i)
                    {
                        (tmpRd, skipSb, skipSse) = (bestRd, tmpSkip, tmpSkipSse);
                        skipTxfm = SkipTxfm;
                        bsse = Bsse;
                    }
                }
                RestoreDst(dst);
            }
        }
        Mi.InterpFilter = select ? bestFilter : frameFilter;
        rs = select ? SwitchableRate() : 0;
        if (tmpRd != long.MaxValue)
        {
            if (needsCopy) UseTemporaryDst();
            rd = tmpRd + RdCostOf(rs, 0);
        }
        else
        {
            PredictAndModel(bsize, out int rate, out long dist, ref skipSb, ref skipSse, false, long.MaxValue);
            rd = RdCostOf(rs + rate, dist);
            skipTxfm = SkipTxfm;
            bsse = Bsse;
        }
        if (!compound) singleFilter[mode * 4 + ref0] = (byte)Mi.InterpFilter;
        else if (Sf.AdaptiveModeSearch && singleSkippable[mode * 4 + ref0] && singleSkippable[mode * 4 + ref1]) ((Span<byte>)skipTxfm).Fill(SkipTxfmAcDc);
        if (Sf.UseRdBreakout && refBestRd < long.MaxValue && rd / 2 > refBestRd)
        {
            RestoreDst(dst);
            return false;
        }
        if (select) cost.Rate2 += rs;
        SkipTxfm = skipTxfm;
        Bsse = bsse;
        if (!skipSb || Lossless)
        {
            SubtractPlane(bsize, 0);
            var y = RdLuma(bsize, refBestRd, recon, 64);
            (cost.RateY, cost.TotalSse) = (y.Rate, y.Sse);
            if (y.Rate == int.MaxValue)
            {
                RestoreDst(dst);
                return false;
            }
            cost.Rate2 += y.Rate;
            cost.Dist += y.Dist;
            long rdY = Math.Min(RdCostOf(cost.Rate2, cost.Dist), RdCostOf(0, y.Sse));
            if (!RdChroma(out var uv, bsize, refBestRd - rdY))
            {
                RestoreDst(dst);
                return false;
            }
            cost.RateUv = uv.Rate;
            cost.TotalSse += uv.Sse;
            cost.Rate2 += uv.Rate;
            cost.Dist += uv.Dist;
            cost.Skippable = y.Skippable && uv.Skippable;
        }
        else
        {
            Skip = cost.DisableSkip = true;
            cost.Rate2 += Vp9Cost.One(Cm.Fc.Skip[SkipContext]);
            cost.Dist = skipSse;
        }
        if (!compound) singleSkippable[mode * 4 + ref0] = cost.Skippable;
        RestoreDst(dst);
        return true;
    }

    /// <summary>vp9_rd_pick_intra_mode_sb.</summary>
    public void RdPickIntraMode(ref RdCost cost, int bsize, ModeContext ctx, long bestRd)
    {
        SkipEncode = false;
        ctx.Skip = false;
        (Mi.RefFrame[0], Mi.RefFrame[1], Mi.InterpFilter) = (IntraFrame, NoRefFrame, SwitchableFilters);
        int rateY = 0, tokensY = 0, rateUv = 0;
        long distY = 0;
        bool skipY = false;
        long rd = bsize >= Block8x8 ? PickIntraLuma(ref rateY, ref tokensY, ref distY, ref skipY, bsize, bestRd) : PickIntraSub8x8(ref rateY, ref tokensY, ref distY, bestRd);
        if (rd >= bestRd)
        {
            cost.Rate = int.MaxValue;
            return;
        }
        RdStats uv = default;
        int maxTx = UvTxsizeLookup[((bsize * 4 + Mi.TxSize) * 2 + Planes[1].SubX) * 2 + Planes[1].SubY], skipProb = Cm.Fc.Skip[SkipContext];
        PickIntraChromaFull(ctx, ref rateUv, ref uv, Math.Max(Block8x8, bsize), maxTx);
        cost.Rate = rateY + rateUv + (skipY && uv.Skippable ? Vp9Cost.One(skipProb) - tokensY - uv.Rate : Vp9Cost.Zero(skipProb));
        cost.Dist = distY + uv.Dist;
        ctx.Mic.CopyFrom(Mi);
        ctx.MiExt.CopyFrom(MiExt);
        cost.Cost = RdCostOf(cost.Rate, cost.Dist);
    }

    /// <summary>rd_variance_adjustment, for film.</summary>
    private void AdjustForVariance(int bsize, ref long rd, byte[] recon, int refFrame, int second, int mode)
    {
        if (rd == long.MaxValue) return;
        uint units = (uint)(Num8x8BlocksWideLookup[bsize] * Num8x8BlocksHighLookup[bsize]);
        uint rec = LumaVariance(new Buf2D(recon, 0, 64), bsize) / units, src = LumaVariance(Planes[0].Src, bsize) / units, low = 250;
        if (Cpi.Oxcf.Pass == 2)
        {
            low = (uint)(low * ((double)Cpi.TwoPass.GfGroup.GroupNoiseEnergy / 250));
            if (refFrame == IntraFrame) low *= mode == DcPred ? 10u : 2u;
            else if (second > IntraFrame) low *= 2;
        }
        if (Math.Min(src, rec) > low) return;
        uint diff = src > rec ? (src - rec) * 2 : (rec - src) / 2, factor = Math.Min(250, (uint)(250L * diff) / Math.Max(1, src));
        if (refFrame == IntraFrame || second > IntraFrame) factor *= 2;
        rd += rd * factor / 100;
    }

    private void UseReferences(int refFrame, int second)
    {
        for (int i = 0; i < 3; i++)
        {
            Planes[i].Pre[0].Set(_refs[refFrame * 3 + i]);
            if (second > IntraFrame) Planes[i].Pre[1].Set(_refs[second * 3 + i]);
        }
    }

    /// <summary>What <see cref="ReadMotionField"/> found: the reference of all blocks around this one when their vectors are the same, too; the reference they share for leaving out others.</summary>
    private int _constantRef, _sharedRef;
    private const int AnyRef = -2, NoSharedRef = -3;

    /// <summary>Looks at the motion of the blocks next to this one, which decides which references and modes are tried.</summary>
    private void ReadMotionField(int bsize, int miRow, int miCol)
    {
        int w = Math.Min((int)Num8x8BlocksWideLookup[bsize], Tile.MiColEnd - miCol), h = Math.Min((int)Num8x8BlocksHighLookup[bsize], Tile.MiRowEnd - miRow), stride = Cm.MiStride;
        bool above = miRow - 1 >= Tile.MiRowStart, left = miCol - 1 >= Tile.MiColStart, constant = true, shared = true;
        (_constantRef, _sharedRef) = (AnyRef, NoSharedRef);
        if (!above && !left) return;
        var grid = Grid;
        var first = grid[above ? GridPos - stride : GridPos - 1]!;
        Mv mv = first.Mv[0];
        int rf = first.RefFrame[0];
        if (above)
        {
            for (int i = 0; i < w; i++) Compare(grid[GridPos - stride + i]!);
            // what is not valid above is taken from the left, as in C
            if (left && mv == Mv.Invalid) mv = grid[GridPos - 1]!.Mv[0];
            if (left && rf == NoRefFrame) (constant, rf) = (false, grid[GridPos - 1]!.RefFrame[0]);
        }
        if (left)
            for (int i = 0; i < h; i++) Compare(grid[GridPos + i * stride - 1]!);
        _constantRef = constant && shared ? rf : NoSharedRef;
        if (shared && rf > IntraFrame && ChessBoard(bsize, miRow, miCol) == 0) _sharedRef = rf;

        void Compare(ModeInfo m)
        {
            constant &= mv == m.Mv[0];
            shared &= rf == m.RefFrame[0];
        }
    }

    /// <summary>Adds the rate of the skip flag, or gives up the coefficients when that is better; true when it does.</summary>
    private bool AddSkipCost(ref ModeCost c, int refFrame, bool useSkippable, bool sharpness)
    {
        int p = Cm.Fc.Skip[SkipContext], s0 = Vp9Cost.Zero(p), s1 = Vp9Cost.One(p);
        if (useSkippable && c.Skippable) c.Rate2 += s1 - (c.RateY + c.RateUv);
        else if (refFrame != IntraFrame && !Lossless && !(sharpness && Sharpness != 0) && RdCostOf(c.RateY + c.RateUv + s0, c.Dist) >= RdCostOf(s1, c.TotalSse))
        {
            c.Rate2 += s1 - (c.RateY + c.RateUv);
            c.Dist = c.TotalSse;
            return true;
        }
        else c.Rate2 += s0;
        return false;
    }

    private bool TerminateEarly(int refFrame, long dist)
    {
        int q = Planes[0].Q.Dequant[1];
        if (Dsp.High) q >>= Cm.BitDepth - 8;
        return refFrame > IntraFrame && dist * (SourceVariance < 16 ? 3 : 4) < q * q;
    }

    /// <summary>Updates the best costs of single, compound and mixed prediction and of the filters.</summary>
    private void UpdateBestOfKinds(in ModeCost c, int compModeCost, bool compound, bool excluded, long rd, Span<long> predRd, Span<long> filterRd, in FilterSearch filters)
    {
        bool select = Cm.ReferenceMode == ReferenceModeSelect;
        long single = RdCostOf(select ? c.Rate2 - compModeCost : c.Rate2, c.Dist), hybrid = RdCostOf(select ? c.Rate2 : c.Rate2 + compModeCost, c.Dist);
        ref long kind = ref predRd[compound ? CompoundReference : SingleReference];
        kind = Math.Min(kind, single);
        predRd[ReferenceModeSelect] = Math.Min(predRd[ReferenceModeSelect], hybrid);
        if (excluded || Cm.InterpFilter == Bilinear) return;
        long r = filters.Cache[Cm.InterpFilter == Switchable ? SwitchableFilters : Cm.InterpFilter];
        for (int i = 0; i < 4; i++)
        {
            long a = r == long.MaxValue ? 0 : filters.Cache[i] == long.MaxValue ? filters.Mask - r + 10 : filters.Cache[i] - r;
            filterRd[i] = Math.Min(filterRd[i], a + rd);
        }
    }

    private static void Differences(long best, Span<long> predRd, Span<long> filterRd, bool skip)
    {
        for (int i = 0; i < 3; i++) predRd[i] = predRd[i] == long.MaxValue ? int.MinValue : best - predRd[i];
        for (int i = 0; i < 4; i++) filterRd[i] = skip || filterRd[i] == long.MaxValue ? 0 : best - filterRd[i];
    }

    /// <summary>Keeps the coefficients and end positions of the best mode.</summary>
    private void KeepCoefficients(ModeContext ctx, int planes, int tx)
    {
        if (!SelectTxSize) SwapBlockBuffers(ctx, 1, 0, 0, planes);
        ZcoeffBlk.AsSpan(tx * 256, ctx.Units).CopyTo(ctx.ZcoeffBlk);
        ctx.SumYEobs = SumYEobs[tx];
    }

    /// <summary>The modes, by their number, that use one of the references of a mask.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint LeftOut(int references)
    {
        uint modes = 0;
        for (int i = 0; i < RdOptions.MaxModes; i++)
        {
            int second = ModeOrder[i * 3 + 2];
            if ((references & 1 << ModeOrder[i * 3 + 1]) != 0 || (second > 0 && (references & 1 << second) != 0)) modes |= 1u << i;
        }
        return modes;
    }

    /// <summary>Bits for the numbers of the modes with each first and each second reference, where C takes none for intra prediction, and with each first reference and mode.</summary>
    private static readonly uint[] s_modesOfFirst = new uint[4], s_modesOfSecond = new uint[4], s_modesOf = MakeModesOf();

    private static uint[] MakeModesOf()
    {
        var modes = new uint[4 * 32];
        for (int i = 0; i < RdOptions.MaxModes; i++)
        {
            int first = ModeOrder[i * 3 + 1];
            s_modesOfFirst[first] |= 1u << i;
            s_modesOfSecond[Math.Max(0, (int)ModeOrder[i * 3 + 2])] |= 1u << i;
            modes[first * 32 + ModeOrder[i * 3]] |= 1u << i;
        }
        return modes;
    }

    /// <summary>The modes, by their number, whose references are both left out, or that are left out for their first one.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint LeftOut(int first, int second, ReadOnlySpan<int> modeSkip)
    {
        uint a = 0, b = 0, modes = 0;
        for (int r = 0; r < 4; r++)
        {
            if ((first >> r & 1) != 0) a |= s_modesOfFirst[r];
            if ((second >> r & 1) != 0) b |= s_modesOfSecond[r];
            // there are 14 modes
            for (int skip = modeSkip[r] & 0x3FFF; skip != 0; skip &= skip - 1) modes |= s_modesOf[r * 32 + BitOperations.TrailingZeroCount(skip)];
        }
        return a & b | modes;
    }

    /// <summary>vp9_rd_pick_inter_mode_sb.</summary>
    public void RdPickInterMode(int miRow, int miCol, ref RdCost result, int bsize, ModeContext ctx, long bestSoFar)
    {
        ref var rc = ref Cpi.Rc;
        int segment = Mi.SegmentId, skipFlags = Sf.ModeSearchSkipFlags, bestIndex = -1, refFlags = Cpi.RefFrameFlags;
        bool rect = Num4x4BlocksWideLookup[bsize] != Num4x4BlocksHighLookup[bsize], bestSkippable = false, bestSkip2 = false, select = Cm.ReferenceMode == ReferenceModeSelect;
        long bestRd = bestSoFar, bestIntraRd = long.MaxValue;
        uint bestPredSse = uint.MaxValue;
        int bestIntraMode = DcPred, intraPenalty = IntraCostPenalty(bsize, Cm.BaseQIndex, Cm.YDcDeltaQ), refSkip0 = 0, refSkip1 = 1;
        Span<Mv> f = _rdF, singleNewMv = Zeroed(_rdSingleNewMv);
        Span<byte> singleFilter = _rdSingleFilter;
        Span<bool> singleSkippable = Zeroed(_rdSingleSkippable);
        Span<int> singleModeRate = Zeroed(_rdSingleModeRate), modeSkip = Zeroed(_rdModeSkip), costsSingle = _rdCostsSingle, costsComp = _rdCostsComp, rateUvIntra = _rdRateUvIntra, modeUv = Zeroed(_rdModeUv);
        Span<RdStats> uvIntra = Zeroed(_rdUvIntra);
        Span<long> predRd = _rdPredRd, filterRd = _rdFilterRd, threshold = Zeroed(_rdThreshold);
        singleFilter.Fill(Switchable);
        predRd.Fill(long.MaxValue);
        filterRd.Fill(long.MaxValue);
        rateUvIntra.Fill(int.MaxValue);
        f.Fill(Mv.Invalid);
        FilterSearch filters = default;
        for (int i = 0; i < 4; i++) (filters.Cache[i], PredSse[i]) = (long.MaxValue, int.MaxValue);
        var film = Cpi.Oxcf.Content == TuneContent.Film ? _filmRecon : null;
        _bestMode.Clear();
        SkipEncode = Sf.SkipEncodeFrame && QIndex < IndexSkipThresh;
        int compProb = EstimateRefFrameCosts(segment, costsSingle, costsComp);
        result.Rate = int.MaxValue;
        for (int r = LastFrame; r <= AltrefFrame; r++)
        {
            PredMvSad[r] = int.MaxValue;
            if ((refFlags & 1 << (r - 1)) != 0 && !(rect && (ctx.SkipRefFrameMask & 1 << r) != 0)) SetupBufferInter(r, bsize, miRow, miCol, f);
            f[NewMv * 4 + r] = Mv.Invalid;
            f[ZeroMv * 4 + r] = default;
        }
        bool segRef = Cm.Seg.Active(segment, SegRefFrame);
        for (int r = LastFrame; r <= AltrefFrame; r++)
        {
            if ((refFlags & 1 << (r - 1)) == 0)
            {
                refSkip0 |= 1 << r;
                refSkip1 |= SecondRefMask;
            }
            else if (Sf.ReferenceMasking)
                for (int i = LastFrame; i <= AltrefFrame; i++)
                    if (PredMvSad[r] >> 2 > PredMvSad[i])
                    {
                        modeSkip[r] |= InterNearestNearZero;
                        break;
                    }
            if (segRef && Cm.Seg.Get(segment, SegRefFrame) != r)
            {
                refSkip0 |= 1 << r;
                refSkip1 |= SecondRefMask;
            }
        }
        if (!segRef && rc.IsSrcFrameAltRef && Cpi.Oxcf.ArnrMaxFrames == 0)
        {
            // the picture is the alt-ref frame itself
            refSkip0 = 1 << LastFrame | 1 << GoldenFrame;
            refSkip1 = SecondRefMask;
            modeSkip[AltrefFrame] = ~InterNearestNearZero;
            if (!f[NearMv * 4 + AltrefFrame].IsZero) modeSkip[AltrefFrame] |= 1 << NearMv;
            if (!f[NearestMv * 4 + AltrefFrame].IsZero) modeSkip[AltrefFrame] |= 1 << NearestMv;
        }
        if (Sf.AltRefSearchFp)
        {
            if (rc.IsSrcFrameAltRef)
            {
                modeSkip[AltrefFrame] = 0;
                refSkip0 = ~(1 << AltrefFrame) & 0xff;
                refSkip1 = SecondRefMask;
            }
            if (!Cm.ShowFrame && PredMvSad[GoldenFrame] < int.MaxValue && PredMvSad[AltrefFrame] > PredMvSad[GoldenFrame] << 1) modeSkip[AltrefFrame] |= Vp9SpeedFeatures.InterAll;
        }
        if (Sf.AdaptiveModeSearch && Cm.ShowFrame && !rc.IsSrcFrameAltRef && rc.FramesSinceGolden >= 3 && PredMvSad[GoldenFrame] > PredMvSad[LastFrame] << 1)
            modeSkip[GoldenFrame] |= Vp9SpeedFeatures.InterAll;
        if (bsize > Sf.MaxIntraBsize && refFlags != 0)
        {
            refSkip0 |= 1;
            refSkip1 |= 1;
        }
        modeSkip[IntraFrame] |= ~Sf.IntraYModeMask[MaxTxsizeLookup[bsize]];

        var threshes = Cpi.Rd.Threshes.AsSpan((segment * BlockSizes + bsize) * RdOptions.MaxModes, RdOptions.MaxModes);
        var facts = TileData.ThreshFreqFact.AsSpan(bsize * RdOptions.MaxModes, RdOptions.MaxModes);
        for (int i = LastNewMvIndex + 1; i < threshold.Length; i++) threshold[i] = (long)threshes[i] * facts[i] >> 5;
        var tileMap = TileData.ModeMap.AsSpan(bsize * RdOptions.MaxModes, RdOptions.MaxModes);
        int skipStart = Sf.ModeSkipStart + 1;
        for (int m = Sf.ScheduleModeSearch ? skipStart : 0; m > 4;)
        {
            int end = 0;
            for (int i = 5; i < m; i++)
                if (threshold[tileMap[i - 1]] > threshold[tileMap[i]])
                {
                    (tileMap[i], tileMap[i - 1]) = (tileMap[i - 1], tileMap[i]);
                    end = i;
                }
            m = end;
        }

        bool prune = Sf.PruneSingleModeByMvDiff, schedule = Sf.ScheduleModeSearch, motionField = Sf.MotionFieldModeSearch;
        if (motionField) ReadMotionField(bsize, miRow, miCol);
        uint rectOut = rect ? LeftOut(ctx.SkipRefFrameMask) : 0, leftOut = LeftOut(refSkip0, refSkip1, modeSkip);
        for (int m = 0; m < RdOptions.MaxModes; m++)
        {
            int index = tileMap[m];
            if (prune && ModeOrder[index * 3 + 2] <= IntraFrame && ModeOrder[index * 3 + 1] != IntraFrame) singleModeRate[ModeOrder[index * 3 + 1] * 4 + ModeOrder[index * 3] - NearestMv] = int.MaxValue;
            if ((rectOut >> index & 1) != 0) continue;
            if (m == skipStart && bestIndex >= 0 && _bestMode.RefFrame[0] > IntraFrame) leftOut = LeftOut(refSkip0 | 0b1111 & ~(1 << _bestMode.RefFrame[0]), refSkip1, modeSkip);
            if ((leftOut >> index & 1) != 0) continue;
            if (bestSkippable && schedule) threshold[index] <<= 1;
            if (bestRd < threshold[index]) continue;
            int mode = ModeOrder[index * 3], refFrame = ModeOrder[index * 3 + 1], second = ModeOrder[index * 3 + 2], compModeCost = 0;
            if (motionField)
            {
                if (_sharedRef != NoSharedRef && refFrame != _sharedRef && mode != NearestMv && mode != NewMv) continue;
                if (mode is NearMv or ZeroMv && (_constantRef == AnyRef || _constantRef == refFrame)) continue;
            }
            bool compound = second > IntraFrame, excluded = false, skip2 = false;
            long rd = long.MaxValue;
            ModeCost c = default;
            c.TotalSse = long.MaxValue;
            Array.Clear(SumYEobs);
            if (compound)
            {
                if (!Cpi.AllowCompInterInter || Cm.SignBias[refFrame] == Cm.SignBias[second] || (refFlags & 1 << (second - 1)) == 0 || segRef) continue;
                if ((skipFlags & Vp9SpeedFeatures.FlagSkipCompBestIntra) != 0 && bestIndex >= 0 && _bestMode.RefFrame[0] == IntraFrame) continue;
                excluded = Cm.ReferenceMode == SingleReference;
            }
            else if (refFrame != IntraFrame) excluded = Cm.ReferenceMode == CompoundReference;
            if (refFrame == IntraFrame)
            {
                if (Sf.AdaptiveModeSearch && SourceVariance << NumPelsLog2Lookup[bsize] > bestPredSse) continue;
                if (mode != DcPred)
                {
                    if ((skipFlags & Vp9SpeedFeatures.FlagSkipIntraLowVar) != 0 && SourceVariance < (film != null ? 0 : 64)) continue;
                    if ((skipFlags & Vp9SpeedFeatures.FlagSkipIntraBestInter) != 0 && mode >= D45Pred && bestIndex >= 0 && _bestMode.RefFrame[0] > IntraFrame) continue;
                    if ((skipFlags & Vp9SpeedFeatures.FlagSkipIntraDirMismatch) != 0 && ConditionalSkipIntra(mode, bestIntraMode)) continue;
                }
            }
            else if (!CheckBestZeroMv(f, mode, refFrame, second)) continue;

            (Mi.Mode, Mi.UvMode, Mi.RefFrame[0], Mi.RefFrame[1]) = (mode, DcPred, refFrame, second);
            Mi.InterpFilter = Cm.InterpFilter == Switchable ? EightTap : Cm.InterpFilter;
            Mi.Mv = default;
            Skip = false;
            UseReferences(refFrame, second);
            if (refFrame == IntraFrame)
            {
                SkipTxfm = default;
                var y = RdLuma(bsize, bestRd, film, 64);
                if (y.Rate == int.MaxValue) continue;
                int uvTx = UvTxsizeLookup[((bsize * 4 + Mi.TxSize) * 2 + Planes[1].SubX) * 2 + Planes[1].SubY];
                if (rateUvIntra[uvTx] == int.MaxValue)
                {
                    PickIntraChroma(ctx, ref rateUvIntra[uvTx], ref uvIntra[uvTx], bsize, uvTx);
                    modeUv[uvTx] = Mi.UvMode;
                }
                ref var uv = ref uvIntra[uvTx];
                (c.RateY, c.RateUv, c.Skippable, c.Dist) = (y.Rate, uv.Rate, y.Skippable && uv.Skippable, y.Dist + uv.Dist);
                Mi.UvMode = modeUv[uvTx];
                c.Rate2 = y.Rate + _mbModeCost[mode] + rateUvIntra[uvTx] + (mode is DcPred or TmPred ? 0 : intraPenalty);
            }
            else
            {
                if (!HandleInterMode(bsize, ref c, film, f, miRow, miCol, singleNewMv, singleFilter, singleSkippable, singleModeRate.Slice(refFrame * 4, 4), bestRd, ref filters, bestIndex)) continue;
                rd = 0;
                compModeCost = Vp9Cost.Bit(compProb, compound ? 1 : 0);
                if (select) c.Rate2 += compModeCost;
            }
            c.Rate2 += compound ? costsComp[refFrame] : costsSingle[refFrame];
            if (!c.DisableSkip)
            {
                skip2 = AddSkipCost(ref c, refFrame, true, true);
                rd = RdCostOf(c.Rate2, c.Dist);
            }
            if (film != null)
            {
                if (bsize >= Block16x16)
                {
                    SubBlockEnergy(miRow, miCol, bsize, out int min, out int max);
                    if (max > min)
                    {
                        if (refFrame == IntraFrame) rd += mode == DcPred ? rd * (max - min) : rd * (max - min) / 4;
                        else if (compound) rd += rd / 4;
                    }
                }
                AdjustForVariance(bsize, ref rd, film, refFrame, second, mode);
            }
            if (refFrame == IntraFrame && rd < bestIntraRd) (bestIntraRd, bestIntraMode) = (rd, Mi.Mode);
            if (!c.DisableSkip && refFrame == IntraFrame)
            {
                foreach (ref long v in predRd) v = Math.Min(v, rd);
                foreach (ref long v in filterRd) v = Math.Min(v, rd);
            }
            bool early = false;
            if ((rd < bestRd || Skip) && !excluded)
            {
                bestIndex = index;
                if (refFrame == IntraFrame)
                {
                    Mi.Mv[0] = default;
                    Mi.InterpFilter = SwitchableFilters;
                }
                else bestPredSse = PredSse[refFrame];
                (result.Rate, result.Dist, result.Cost) = (c.Rate2, c.Dist, rd);
                (bestRd, bestSkip2, bestSkippable) = (rd, skip2, c.Skippable);
                _bestMode.CopyFrom(Mi);
                KeepCoefficients(ctx, refFrame == IntraFrame ? 1 : 3, Mi.TxSize);
                early = (skipFlags & Vp9SpeedFeatures.FlagEarlyTerminate) != 0 && index > MinEarlyTermIndex && TerminateEarly(refFrame, c.Dist);
            }
            if (!c.DisableSkip && refFrame != IntraFrame) UpdateBestOfKinds(c, compModeCost, compound, excluded, rd, predRd, filterRd, filters);
            if (early || (Skip && !compound)) break;
        }

        if (_bestMode.Mode == NewMv)
        {
            int r0 = _bestMode.RefFrame[0], r1 = _bestMode.RefFrame[1];
            Mv m0 = _bestMode.Mv[0], m1 = _bestMode.Mv[1];
            bool both = r1 > IntraFrame;
            if (f[NearestMv * 4 + r0] == m0 && (!both || f[NearestMv * 4 + r1] == m1)) _bestMode.Mode = NearestMv;
            else if (f[NearMv * 4 + r0] == m0 && (!both || f[NearMv * 4 + r1] == m1)) _bestMode.Mode = NearMv;
            else if (m0.IsZero && (!both || m1.IsZero)) _bestMode.Mode = ZeroMv;
        }
        if (bestIndex < 0 || bestRd >= bestSoFar)
        {
            if (bsize == Block8x8) ctx.Mic.CopyFrom(Mi);
            (result.Rate, result.Cost) = (int.MaxValue, long.MaxValue);
            return;
        }
        if (Sf.UseUvIntraRdEstimate && _bestMode.RefFrame[0] == IntraFrame)
        {
            Mi.CopyFrom(_bestMode);
            int tx = Planes[1].UvTxSize(Mi);
            PickIntraChromaFull(ctx, ref rateUvIntra[tx], ref uvIntra[tx], Math.Max(bsize, Block8x8), tx);
        }
        if (!rc.IsSrcFrameAltRef) RdOptions.UpdateThreshFact(TileData.ThreshFreqFact, Sf.AdaptiveRdThresh, bsize, bestIndex);
        // as in C, the chroma mode of that last search is not used
        Mi.CopyFrom(_bestMode);
        Skip |= bestSkip2;
        Differences(bestRd, predRd, filterRd, Skip);
        Skip |= bestSkippable;
        if (!Skip && !SelectTxSize)
        {
            bool high = false;
            int coded = Mi.IsInter ? 3 : 1;
            for (int i = 0; i < 3; i++)
            {
                Planes[i].EobsAt = ctx.Coefs[(i < coded ? 1 : 2) * 3 + i].First;
                high |= HasHighFrequency(bsize, i);
            }
            bestSkippable |= !high;
        }
        StoreCodingContext(ctx, bestIndex, predRd, filterRd, bestSkippable);
    }

    /// <summary>vp9_rd_pick_inter_mode_sb_seg_skip: the mode of a block in a segment without residual.</summary>
    public void RdPickInterModeSkip(ref RdCost result, int bsize, ModeContext ctx, long bestSoFar)
    {
        SkipEncode = Sf.SkipEncodeFrame && QIndex < IndexSkipThresh;
        Span<int> single = _rateSingle, comp = _rateComp;
        int compProb = EstimateRefFrameCosts(Mi.SegmentId, single, comp), best = Switchable, rate = 0;
        for (int i = 0; i < 4; i++) PredSse[i] = int.MaxValue;
        for (int i = LastFrame; i < 4; i++) PredMvSad[i] = int.MaxValue;
        (Mi.Mode, Mi.UvMode, Mi.RefFrame[0], Mi.RefFrame[1]) = (ZeroMv, DcPred, LastFrame, NoRefFrame);
        Mi.Mv[0] = default;
        Skip = true;
        ctx.SumYEobs = 0;
        if (Cm.InterpFilter != Bilinear)
        {
            best = EightTap;
            if (Cm.InterpFilter == Switchable && SourceVariance >= Sf.DisableFilterSearchVarThresh)
                for (int i = 0, bestRate = int.MaxValue; i < SwitchableFilters; i++)
                {
                    Mi.InterpFilter = i;
                    int r = SwitchableRate();
                    if (r < bestRate) (bestRate, best) = (r, i);
                }
        }
        if (Cm.InterpFilter == Switchable)
        {
            Mi.InterpFilter = best;
            rate += SwitchableRate();
        }
        else Mi.InterpFilter = Cm.InterpFilter;
        if (Cm.ReferenceMode == ReferenceModeSelect) rate += Vp9Cost.Zero(compProb);
        rate += single[LastFrame];
        result = new RdCost { Rate = rate, Dist = 0, Cost = RdCostOf(rate, 0) };
        if (result.Cost >= bestSoFar)
        {
            (result.Rate, result.Cost) = (int.MaxValue, long.MaxValue);
            return;
        }
        RdOptions.UpdateThreshFact(TileData.ThreshFreqFact, Sf.AdaptiveRdThresh, bsize, RdOptions.ZeroLast);
        if (!SelectTxSize) SwapBlockBuffers(ctx, 1, 0, 0, 3);
        Span<long> zero = Zeroed(_skipZero);
        StoreCodingContext(ctx, RdOptions.ZeroLast, zero, zero, false);
    }

    private int CountSubBlockEobs()
    {
        int sum = 0;
        var p = Planes[0];
        for (int i = 0; i < 4; i++)
        {
            ZcoeffBlk[i] = p.Eob(i) == 0;
            sum += p.Eob(i);
        }
        return SumYEobs[Tx4x4] = sum;
    }

    /// <summary>vp9_rd_pick_inter_mode_sub8x8.</summary>
    public void RdPickInterModeSub8x8(int miRow, int miCol, ref RdCost result, int bsize, ModeContext ctx, long bestSoFar)
    {
        ref var rc = ref Cpi.Rc;
        int segment = Mi.SegmentId, bestIndex = 0, refFlags = Cpi.RefFrameFlags, refSkip0 = 0, refSkip1 = 0, filter = Switchable, rateUvIntra = int.MaxValue, modeUv = DcPred;
        int intraPenalty = IntraCostPenalty(bsize, Cm.BaseQIndex, Cm.YDcDeltaQ);
        long bestRd = bestSoFar, bestYrd = bestSoFar;
        bool bestSkip2 = false, select = Cm.ReferenceMode == ReferenceModeSelect, switchable = Cm.InterpFilter == Switchable;
        RdStats uvIntra = default;
        Span<Mv> f = _rd4F;
        Span<int> costsSingle = _rd4CostsSingle, costsComp = _rd4CostsComp;
        Span<long> predRd = _rd4PredRd, filterRd = _rd4FilterRd;
        predRd.Fill(long.MaxValue);
        filterRd.Fill(long.MaxValue);
        f.Clear();
        Array.Fill(_segMvs, Mv.Invalid);
        FilterSearch filters = default;
        for (int i = 0; i < 4; i++) filters.Cache[i] = long.MaxValue;
        bool activeEdge = Cpi.ActiveEdge(miRow, miCol) && Cpi.InternalImageEdge();
        SkipEncode = Sf.SkipEncodeFrame && QIndex < IndexSkipThresh;
        ZcoeffBlk.AsSpan(0, 4).Clear();
        _bestMode.Clear();
        int compProb = EstimateRefFrameCosts(segment, costsSingle, costsComp);
        result.Rate = int.MaxValue;
        for (int r = LastFrame; r <= AltrefFrame; r++)
        {
            if ((refFlags & 1 << (r - 1)) != 0) SetupBufferInter(r, bsize, miRow, miCol, f);
            else
            {
                refSkip0 |= 1 << r;
                refSkip1 |= SecondRefMask;
            }
        }
        var threshes = Cpi.Rd.Threshes.AsSpan((segment * BlockSizes + bsize) * RdOptions.MaxModes, RdOptions.MaxRefs);
        var facts = TileData.ThreshFreqFact.AsSpan(bsize * RdOptions.MaxModes, RdOptions.MaxRefs);
        bool segRef = Cm.Seg.Active(segment, SegRefFrame);
        for (int index = 0; index < RdOptions.MaxRefs; index++)
        {
            int refFrame = RefOrder[index * 2], second = RefOrder[index * 2 + 1], compModeCost = 0;
            bool compound = second > IntraFrame, excluded = false;
            ModeCost c = default;
            c.TotalSse = int.MaxValue;
            long distUv = 0;
            Array.Clear(SumYEobs);
            if (index == 3 && Sf.ModeSkipStart < RdOptions.MaxModes && _bestMode.RefFrame[0] > IntraFrame)
            {
                refSkip0 |= 0b1110 & ~(1 << _bestMode.RefFrame[0]);
                if (_bestMode.RefFrame[0] != AltrefFrame) refSkip1 |= SecondRefMask;
            }
            if ((refSkip0 & 1 << refFrame) != 0 && (refSkip1 & 1 << Math.Max(0, second)) != 0) continue;
            if (!activeEdge && LessThanThresh(bestRd, threshes[index], facts[index])) continue;
            if (compound)
            {
                if (!Cpi.AllowCompInterInter || Cm.SignBias[refFrame] == Cm.SignBias[second] || (refFlags & 1 << (second - 1)) == 0 || segRef) continue;
                if ((Sf.ModeSearchSkipFlags & Vp9SpeedFeatures.FlagSkipCompBestIntra) != 0 && _bestMode.RefFrame[0] == IntraFrame) continue;
                excluded = Cm.ReferenceMode == SingleReference;
            }
            else if (refFrame != IntraFrame) excluded = Cm.ReferenceMode == CompoundReference;
            if (segRef ? Cm.Seg.Get(segment, SegRefFrame) != refFrame : rc.IsSrcFrameAltRef && Cpi.Oxcf.ArnrMaxFrames == 0) continue;
            (Mi.TxSize, Mi.UvMode, Mi.RefFrame[0], Mi.RefFrame[1]) = (Tx4x4, DcPred, refFrame, second);
            Mi.InterpFilter = switchable ? EightTap : Cm.InterpFilter;
            Skip = false;
            UseReferences(refFrame, second);
            if (refFrame == IntraFrame)
            {
                int rate = 0;
                if (PickIntraSub8x8(ref rate, ref c.RateY, ref c.Dist, bestRd) >= bestRd) continue;
                if (rateUvIntra == int.MaxValue)
                {
                    PickIntraChroma(ctx, ref rateUvIntra, ref uvIntra, Block8x8, Tx4x4);
                    modeUv = Mi.UvMode;
                }
                c.Rate2 = rate + intraPenalty + rateUvIntra;
                c.RateUv = uvIntra.Rate;
                c.Dist += uvIntra.Dist;
                distUv = uvIntra.Dist;
                Mi.UvMode = modeUv;
            }
            else
            {
                long tmpBest = long.MaxValue, tmpBestU = long.MaxValue;
                RdStats y = default, bestY = default;
                int rateY = 0, bestRateY = 0, thresh = threshes[refFrame == LastFrame ? Vp9SpeedFeatures.ThrLast : refFrame == GoldenFrame ? Vp9SpeedFeatures.ThrGold : Vp9SpeedFeatures.ThrAltr];
                bool exists = false;
                for (int i = 0; i < 4; i++) filters.Cache[i] = long.MaxValue;
                if (Cm.InterpFilter != Bilinear)
                {
                    filter = EightTap;
                    if (SourceVariance < Sf.DisableFilterSearchVarThresh) { }
                    else if (Sf.AdaptivePredInterpFilter == 1 && ctx.PredInterpFilter < Switchable) filter = ctx.PredInterpFilter;
                    else if (Sf.AdaptivePredInterpFilter == 2) filter = ctx.PredInterpFilter < Switchable ? ctx.PredInterpFilter : 0;
                    else
                        for (int i = 0; i < SwitchableFilters; i++)
                        {
                            Mi.InterpFilter = i;
                            long rd2 = PickSub8x8(bestYrd, ref y, ref rateY, thresh, i, miRow, miCol);
                            if (rd2 == long.MaxValue) continue;
                            long rsRd = RdCostOf(SwitchableRate(), 0);
                            filters.Cache[i] = rd2;
                            filters.Cache[SwitchableFilters] = Math.Min(filters.Cache[SwitchableFilters], rd2 + rsRd);
                            if (switchable) rd2 += rsRd;
                            filters.Mask = Math.Max(filters.Mask, rd2);
                            bool newBest = rd2 < tmpBest;
                            if (newBest) (filter, tmpBest) = (i, rd2);
                            if (!(switchable ? newBest : Cm.InterpFilter == i)) continue;
                            (tmpBestU, bestY, bestRateY, exists) = (rd2, y, rateY, true);
                            _tmpBestMode.CopyFrom(Mi);
                            CountSubBlockEobs();
                            if (i == 0 && Sf.UseRdBreakout && bestRd < long.MaxValue && tmpBestU / 2 > bestRd)
                            {
                                tmpBestU = long.MaxValue;
                                break;
                            }
                        }
                }
                if (tmpBestU == long.MaxValue && exists) continue;
                Mi.InterpFilter = switchable ? filter : Cm.InterpFilter;
                if (!exists)
                {
                    if (PickSub8x8(bestYrd, ref y, ref rateY, thresh, 0, miRow, miCol) == long.MaxValue) continue;
                    CountSubBlockEobs();
                }
                else
                {
                    (y, rateY) = (bestY, bestRateY);
                    Mi.CopyFrom(_tmpBestMode);
                }
                (c.TotalSse, c.RateY, c.Skippable, c.Dist) = (y.Sse, rateY, y.Skippable, y.Dist);
                c.Rate2 = y.Rate + (switchable ? SwitchableRate() : 0);
                compModeCost = Vp9Cost.Bit(compProb, compound ? 1 : 0);
                long left = bestRd - Math.Min(RdCostOf(c.Rate2, c.Dist), RdCostOf(0, c.TotalSse));
                if (left > 0)
                {
                    BuildInterPredictors(Block8x8, 1, 2);
                    SkipTxfm = default;
                    if (!RdChroma(out var uv, Block8x8, left)) continue;
                    c.RateUv = uv.Rate;
                    c.Rate2 += uv.Rate;
                    c.Dist += uv.Dist;
                    distUv = uv.Dist;
                    c.Skippable &= uv.Skippable;
                    c.TotalSse += uv.Sse;
                }
            }
            if (select) c.Rate2 += compModeCost;
            c.Rate2 += compound ? costsComp[refFrame] : costsSingle[refFrame];
            bool skip2 = AddSkipCost(ref c, refFrame, false, false), early = false;
            if (skip2) c.RateY = c.RateUv = 0;
            long rd = RdCostOf(c.Rate2, c.Dist);
            if (refFrame == IntraFrame)
            {
                foreach (ref long v in predRd) v = Math.Min(v, rd);
                foreach (ref long v in filterRd) v = Math.Min(v, rd);
            }
            if ((rd < bestRd || Skip) && !excluded)
            {
                bestIndex = index;
                if (refFrame == IntraFrame)
                {
                    Mi.Mv[0] = default;
                    Mi.InterpFilter = SwitchableFilters;
                }
                (result.Rate, result.Dist, result.Cost) = (c.Rate2, c.Dist, rd);
                (bestRd, bestSkip2) = (rd, skip2);
                // the macro RDCOST lacks parentheses, so that C adds the distortion
                bestYrd = bestRd - RdCostOf(c.RateUv, 0) + (distUv << RdDiv);
                _bestMode.CopyFrom(Mi);
                KeepCoefficients(ctx, refFrame == IntraFrame ? 1 : 3, Tx4x4);
                early = (Sf.ModeSearchSkipFlags & Vp9SpeedFeatures.FlagEarlyTerminate) != 0 && index > MinEarlyTermIndex && TerminateEarly(refFrame, c.Dist);
            }
            if (refFrame != IntraFrame) UpdateBestOfKinds(c, compModeCost, compound, excluded, rd, predRd, filterRd, filters);
            if (early || (Skip && !compound)) break;
        }
        if (bestRd >= bestSoFar)
        {
            (result.Rate, result.Cost) = (int.MaxValue, long.MaxValue);
            return;
        }
        if (Sf.UseUvIntraRdEstimate && _bestMode.RefFrame[0] == IntraFrame)
        {
            Mi.CopyFrom(_bestMode);
            PickIntraChromaFull(ctx, ref rateUvIntra, ref uvIntra, Block8x8, Tx4x4);
        }
        RdOptions.UpdateThreshFact(TileData.ThreshFreqFact, Sf.AdaptiveRdThresh, bsize, bestIndex);
        Mi.CopyFrom(_bestMode);
        Skip |= bestSkip2;
        if (Mi.IsInter) Mi.Mv = Mi.Bmi[3].Mv;
        if (Mi.RefFrame[1] == NoRefFrame)
        {
            Mi.Mv[1] = default;
            for (int i = 0; i < 4; i++) Mi.Bmi[i].Mv[1] = default;
        }
        Differences(bestRd, predRd, filterRd, Skip);
        StoreCodingContext(ctx, bestIndex, predRd, filterRd, false);
    }
}
