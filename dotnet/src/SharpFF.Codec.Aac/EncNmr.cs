// Port of libavcodec/aaccoder_nmr.h (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using static SharpFF.Codec.Aac.EncMath;

namespace SharpFF.Codec.Aac;

/// <summary>NMRSlot with its bank of candidate curves: the trellis state of one channel for one solve.</summary>
internal sealed class NmrSlot
{
    public const int Cand = 96;
    public EncChannel Sce = null!;
    public int CurCh, NBnd, NAct;
    public bool Is8;
    public readonly int[] Bidx = new int[128], Bw = new int[128], Bg = new int[128], Bst = new int[128], Blo = new int[128], Bnc = new int[128];
    public readonly int[] Chosen = new int[128], Act = new int[128], MinSf = new int[128];
    public readonly float[] MaxVals = new float[128], Thr = new float[128], ThrReal = new float[128], TnsG = new float[128];
    public readonly float[] PEner = new float[128], PSpread = new float[128];
    public readonly bool[] IsPns = new bool[128], Hftx = new bool[128];
    /// <summary>Distortion / threshold and spectral bits per band and candidate (the bits also as floats).</summary>
    public readonly float[] Nd = new float[128 * Cand], NbF = new float[128 * Cand];
    public readonly int[] Nb = new int[128 * Cand];
    public float ChosenNd(int b) => Nd[b * Cand + Chosen[b]];
}

/// <summary>AACNMRCurves: the rate control and decision state that is carried from frame to frame.</summary>
internal sealed class NmrState
{
    public readonly NmrSlot[] Slot = [new(), new()];
    public bool Pair, RcGl, RcFillSeeded, Pending;
    public readonly bool[] ZeroPrev = new bool[16 * 128];
    public readonly int[] ZeroNw = new int[16];
    public readonly float[] ThrPrev = new float[16 * 64];
    public readonly bool[] ThrPrevOk = new bool[16], PnsPrev = new bool[16 * 128];
    public readonly byte[] PnsRunOn = new byte[16 * 128], PnsRunOff = new byte[16 * 128];
    public readonly byte[] SMode = new byte[16 * 128], SModeBand = new byte[8 * 128];
    public readonly bool[] Tns8Prev = new bool[16], SInit = new bool[16];
    public readonly float[] SemaEs = new float[16 * 128], SemaEm = new float[16 * 128], SemaImg = new float[16 * 128];
    public readonly float[] Lam = new float[16], LamSlewCh = new float[16], VbrInfl = new float[16];
    public readonly int[] Counted = new int[16];
    public float SideEma;
    public bool SideInited, PrevWasShort, RcSatFrame, AbrBooted;
    public long RcFrameNum, WinFrameNum, AbrFrameNum;
    public float LamRc, RunBurst, LamSlew, NdEma, Press, LamShortEma, LamLongEma, LamFloor;
    public int RcFill, RcSatRun, FramesSinceShort;
    public float AbrT, AbrGlide, AbrEma, AbrAcc, AbrAllocEma;
    public int AbrHold, AbrBoots, AbrLongs;
}

/// <summary>What the scalefactor searches share: the input of one channel and the scratch spectrum |x|^(3/4).</summary>
internal sealed class EncSearchContext(EncConfig cfg, EncPsy psy, EncQuant quant)
{
    public readonly EncConfig Cfg = cfg;
    public readonly EncPsy Psy = psy;
    public readonly EncQuant Quant = quant;
    public readonly float[] Scoefs = new float[1024];
    public int CurChannel, LastFrameBits;
    /// <summary>The current element is a channel pair.</summary>
    public bool IsPair;
    public long FrameNum;
    public float Lambda;
}

/// <summary>The noise-to-mask ratio coder: a Viterbi search over the scalefactors with global-lambda rate control.</summary>
internal sealed class EncNmr(EncSearchContext s, NmrState n)
{
    private const int Cand = NmrSlot.Cand, Coarse = 8, Pad = 512;
    private const int CIters = 7, CWarm = 5, Iters = 14, IFine = 9, RcIters = 8, RcCIters = 3, RcFIters = 4;
    private const int PnsBits = 9, ShortGap = 10, CbrBuf = 1536;
    private const float VbrAnchor = -0.75f, Slew = 1.6f, SlewRun = 1.15f, RcCorr = 1.5f, RcCapK = 3.0f;
    private const float AbrTMin = -3.0f, AbrTMax = 2.5f, AbrStep = 0.15f;

    private readonly EncConfig _cfg = s.Cfg;
    private readonly float[] _dp = new float[Cand], _dpp = new float[Cand], _node = new float[Cand];
    private readonly byte[] _bp = new byte[128 * Cand];
    /// <summary>lambda times the scalefactor code length, surrounded by infinities; and its samples on the coarse grid.</summary>
    private readonly float[] _lamSf = Infinities(2 * Pad + 121), _grid = Infinities(2 * Cand);
    private static readonly float[] s_sfBits = MakeSfBits();
    private readonly NmrSlot[] _group = new NmrSlot[2];
    private int _groupCount;
    /// <summary>The channel whose spectrum the scratch buffer holds.</summary>
    private EncChannel? _scoefsOf;

    private static float[] Infinities(int count)
    {
        var a = new float[count];
        a.AsSpan().Fill(float.PositiveInfinity);
        return a;
    }

    private static float[] MakeSfBits()
    {
        var a = new float[121];
        for (int i = 0; i < a.Length; i++) a[i] = AacTables.ScalefactorBits[i];
        return a;
    }

    private static int SfBits(int d) => AacTables.ScalefactorBits[Math.Clamp(d + ScaleDiffZero, 0, 2 * ScaleMaxDiff)];

    /// <summary>nmr_solve for one lambda: the cheapest legal path through the active bands.</summary>
    private void Solve(NmrSlot t, int step, float lam)
    {
        ReadOnlySpan<int> act = t.Act.AsSpan(0, t.NAct);
        Span<float> lamSf = _lamSf.AsSpan(Pad, 121);
        for (int i = 0; i < lamSf.Length; i++) lamSf[i] = lam * s_sfBits[i];
        Node(t, act[0], lam, _dp);
        for (int k = 1; k < act.Length; k++)
        {
            int b = act[k], pb = act[k - 1], nCur = t.Bnc[b], nPrev = t.Bnc[pb], origin = Pad + ScaleMaxDiff + t.Blo[b] - t.Blo[pb];
            _dp.AsSpan().CopyTo(_dpp);
            Node(t, b, lam, _node);
            // edge[nPrev - 1 + o - op] is the cost of going from candidate op to candidate o
            ReadOnlySpan<float> edge;
            if (step == 1) edge = _lamSf.AsSpan(origin - (nPrev - 1), nPrev - 1 + Math.Max(nCur + 7 & ~7, 8));
            else
            {
                Span<float> grid = _grid;
                int from = origin - (nPrev - 1) * step;
                for (int i = 0; i < nPrev - 1 + nCur; i++) grid[i] = _lamSf[from + i * step];
                edge = grid[..(nPrev - 1 + (nCur + 7 & ~7))];
            }
            Step(_dp, _bp.AsSpan(k * Cand, Cand), _dpp.AsSpan(0, nPrev), _node, edge, nCur);
        }
        int best = 0, last = act[^1];
        float cost = FltMax;
        for (int o = 0; o < t.Bnc[last]; o++)
            if (_dp[o] < cost) (cost, best) = (_dp[o], o);
        t.Chosen[last] = best;
        for (int k = act.Length - 1; k > 0; k--) t.Chosen[act[k - 1]] = best = _bp[k * Cand + best];
    }

    /// <summary>Distortion plus weighted bits of every candidate of a band.</summary>
    private static void Node(NmrSlot t, int b, float lam, Span<float> dst)
    {
        int count = t.Bnc[b];
        ReadOnlySpan<float> nd = t.Nd.AsSpan(b * Cand, Cand), nb = t.NbF.AsSpan(b * Cand, Cand);
        var l = Vector256.Create(lam);
        for (int o = 0; o < count; o += 8) (Vector256.Create(nd.Slice(o, 8)) + l * Vector256.Create(nb.Slice(o, 8))).CopyTo(dst.Slice(o, 8));
    }

    /// <summary>nmr_trellis_step: the first cheapest predecessor of every candidate.</summary>
    private static void Step(Span<float> dp, Span<byte> bp, ReadOnlySpan<float> dpp, ReadOnlySpan<float> node, ReadOnlySpan<float> edge, int nCur)
    {
        var max = Vector256.Create(FltMax);
        int o = 0, last = dpp.Length - 1;
        for (; o < nCur; o += 8)
        {
            Vector256<float> best = max;
            var from = Vector256<int>.Zero;
            if (o + 8 < nCur)
            {
                // two blocks at a time
                Vector256<float> best2 = max;
                var from2 = Vector256<int>.Zero;
                ReadOnlySpan<float> e = edge.Slice(o, last + 16);
                for (int op = 0; op < dpp.Length; op++)
                {
                    var d = Vector256.Create(dpp[op]);
                    var i = Vector256.Create(op);
                    var c = d + Vector256.Create(e.Slice(last - op, 8));
                    var c2 = d + Vector256.Create(e.Slice(last - op + 8, 8));
                    var lt = Vector256.LessThan(c, best);
                    var lt2 = Vector256.LessThan(c2, best2);
                    best = Vector256.ConditionalSelect(lt, c, best);
                    best2 = Vector256.ConditionalSelect(lt2, c2, best2);
                    from = Vector256.ConditionalSelect(lt.AsInt32(), i, from);
                    from2 = Vector256.ConditionalSelect(lt2.AsInt32(), i, from2);
                }
                Finish(best, from, node, dp, bp, o);
                o += 8;
                Finish(best2, from2, node, dp, bp, o);
                continue;
            }
            ReadOnlySpan<float> e1 = edge.Slice(o, last + 8);
            for (int op = 0; op < dpp.Length; op++)
            {
                var c = Vector256.Create(dpp[op]) + Vector256.Create(e1.Slice(last - op, 8));
                var lt = Vector256.LessThan(c, best);
                best = Vector256.ConditionalSelect(lt, c, best);
                from = Vector256.ConditionalSelect(lt.AsInt32(), Vector256.Create(op), from);
            }
            Finish(best, from, node, dp, bp, o);
        }

        static void Finish(Vector256<float> best, Vector256<int> from, ReadOnlySpan<float> node, Span<float> dp, Span<byte> bp, int o)
        {
            var max = Vector256.Create(FltMax);
            Vector256.ConditionalSelect(Vector256.LessThan(best, max), Vector256.Create(node.Slice(o, 8)) + best, max).CopyTo(dp.Slice(o, 8));
            var s = Vector256.Narrow(from.AsUInt32(), Vector256<uint>.Zero);
            Vector128.Narrow(s.GetLower(), Vector128<ushort>.Zero).GetLower().CopyTo(bp.Slice(o, 8));
        }
    }

    /// <summary>nmr_band_curve: the cost curve of a band for sf = lo + o * step.</summary>
    private int BandCurve(NmrSlot t, int w, int g, int start, int lo, int step, int maxn, float invthr, float maxval, int b)
    {
        var sce = t.Sce;
        int size = sce.SwbSizes[g], gl = sce.GroupLen[w], n = 0;
        Span<float> nd = t.Nd.AsSpan(b * Cand, Cand), nbf = t.NbF.AsSpan(b * Cand, Cand);
        Span<int> nb = t.Nb.AsSpan(b * Cand, Cand);
        for (int o = 0; o < maxn && lo + o * step <= ScaleMaxPos; o++)
        {
            int sf = lo + o * step, bits = 0, cb = FindMinBook(maxval, sf);
            if (cb <= 0) break;
            float dist = 0;
            for (int w2 = 0; w2 < gl; w2++)
            {
                dist += s.Quant.Cost(sce.Coeffs.AsSpan(start + w2 * 128, size), s.Scoefs.AsSpan(start + w2 * 128, size), sf, cb, 1.0f, out int bb);
                bits += bb;
            }
            nd[n] = (dist - bits) * invthr;
            nb[n] = bits;
            nbf[n] = bits;
            n++;
        }
        return n;
    }

    /// <summary>nmr_drop_band</summary>
    private static void DropBand(NmrSlot t, int b)
    {
        for (int w2 = 0; w2 < t.Sce.GroupLen[t.Bw[b]]; w2++) t.Sce.Zeroes[(t.Bw[b] + w2) * 16 + t.Bg[b]] = true;
    }

    /// <summary>nmr_chain_repair: drops the bands that no legal scalefactor chain can reach.</summary>
    private static void RepairChain(NmrSlot t, int step)
    {
        Span<int> rlo = stackalloc int[128], rhi = stackalloc int[128];
        int n = 0;
        for (int k = 0; k < t.NAct; k++)
        {
            int b = t.Act[k], lo = t.Blo[b], hi = lo + (t.Bnc[b] - 1) * step, clo = lo, chi = hi;
            bool keep = true;
            while (n != 0)
            {
                int p = t.Act[n - 1];
                clo = Math.Max(lo, rlo[n - 1] - ScaleMaxDiff);
                chi = Math.Min(hi, rhi[n - 1] + ScaleMaxDiff);
                clo = lo + (clo - lo + step - 1) / step * step;
                if (clo <= chi)
                {
                    chi = lo + (chi - lo) / step * step;
                    break;
                }
                if (t.MaxVals[t.Bidx[p]] > t.MaxVals[t.Bidx[b]])
                {
                    keep = false;
                    break;
                }
                DropBand(t, p);
                n--;
            }
            if (!keep)
            {
                DropBand(t, b);
                continue;
            }
            if (n == 0) (clo, chi) = (lo, hi);
            t.Act[n] = b;
            (rlo[n], rhi[n]) = (clo, chi);
            n++;
        }
        t.NAct = n;
    }

    /// <summary>nmr_setup_channel; returns whether anything is codeable.</summary>
    private bool Setup(EncChannel sce, NmrSlot t)
    {
        int cur = s.CurChannel, ci = cur & 15, nw = sce.NumWindows, numSwb = sce.NumSwb;
        Span<bool> zprev = n.ZeroPrev.AsSpan(ci * 128, 128);
        if (n.ZeroNw[ci] != nw)
        {
            zprev.Fill(true);
            n.ZeroNw[ci] = nw;
        }
        (t.Sce, t.CurCh, t.Is8, t.NBnd, t.NAct) = (sce, cur, sce.Is8, 0, 0);
        int cutoff = _cfg.Bandwidth * 2 * (1024 / nw) / _cfg.SampleRate;
        Span<PsyBand> psy = s.Psy.Bands[cur];

        if (sce.Is8) ShapeShort(psy, nw, numSwb);

        float aAe = 0.50f, aAt = 0.18f;
        if (nw == 8)
        {
            aAe += (0.35f - aAe) * n.Press;
            aAt += (0.3f - aAt) * n.Press;
        }
        bool allz = false;
        for (int w = 0; w < nw; w += sce.GroupLen[w])
        {
            int start = 0, gl = sce.GroupLen[w];
            for (int g = 0; g < numSwb; start += sce.SwbSizes[g++])
            {
                int bi = w * 16 + g;
                float uplim = 0, ener = 0, spread = 2.0f;
                bool nz = false;
                if (sce.BandType[bi] is BandType.Intensity or BandType.Intensity2)
                {
                    for (int w2 = 0; w2 < gl; w2++) sce.Zeroes[bi + w2 * 16] = false;
                    continue;
                }
                float zthrMul = zprev[bi] ? 1.0f : 0.5f;
                if ((cur & 1) != 0 && n.Pair && n.SModeBand[(cur >> 1 & 7) * 128 + bi] == 1)
                {
                    float eside = 0;
                    for (int w2 = 0; w2 < gl; w2++) eside += psy[bi + w2 * 16].Energy;
                    float ratio = eside / Max(s.Psy.Bands[cur - 1][bi].Energy * gl, 1e-9f);
                    zthrMul *= 0.25f + 0.75f * Clip(ratio / 0.3f, 0.0f, 1.0f);
                }
                float bfreq = start * (_cfg.SampleRate * (nw == 8 ? 4.0f : 0.5f)) / 1024.0f;
                float kk = Max(0.0f, bfreq - 8000.0f) / 1000.0f;
                float hftdb = 0.08f * kk * kk;
                t.Hftx[bi] = false;
                for (int w2 = 0; w2 < gl; w2++)
                {
                    ref readonly PsyBand band = ref psy[bi + w2 * 16];
                    ener += band.Energy;
                    spread = Min(spread, band.Spread);
                    if (start >= cutoff || band.Energy <= band.Threshold * zthrMul || band.Threshold == 0.0f)
                    {
                        sce.Zeroes[bi + w2 * 16] = true;
                        continue;
                    }
                    uplim += band.Threshold;
                    nz = true;
                }
                if (nz && gl > 1)
                    for (int w2 = 0; w2 < gl; w2++)
                    {
                        ref readonly PsyBand band = ref psy[bi + w2 * 16];
                        if (sce.Zeroes[bi + w2 * 16] && start < cutoff && band.Threshold > 0.0f && band.Energy > band.Threshold * zthrMul * 0.25f)
                        {
                            sce.Zeroes[bi + w2 * 16] = false;
                            uplim += band.Threshold;
                        }
                    }
                zprev[bi] = !nz;
                sce.Zeroes[bi] = !nz;
                t.ThrReal[bi] = uplim;
                if (nz && ener > 0.0f && uplim > 0.0f)
                {
                    uplim = MathF.Exp(aAe * MathF.Log(ener) + aAt * MathF.Log(uplim));
                    if (hftdb != 0.0f)
                    {
                        uplim *= MathF.Pow(10.0f, hftdb * 0.1f);
                        if (hftdb > 2.0f) t.Hftx[bi] = true;
                    }
                }
                t.Thr[bi] = uplim;
                t.PEner[bi] = ener;
                t.PSpread[bi] = spread;
                allz |= nz;
            }
        }
        if (!allz) return false;

        if (nw == 1)
        {
            Span<float> prev = n.ThrPrev.AsSpan(ci * 64, 64);
            int bands = Math.Min(numSwb, 64);
            if (sce.Window == WindowSequence.LongStart && n.ThrPrevOk[ci])
                for (int g = 0; g < bands; g++)
                    if (t.Thr[g] > 0.0f && prev[g] > 0.0f) t.Thr[g] = Min(t.Thr[g], prev[g] * 2.0f);
            t.Thr.AsSpan(0, bands).CopyTo(prev);
            n.ThrPrevOk[ci] = true;
        }
        else n.ThrPrevOk[ci] = false;

        EncQuant.AbsPow34(s.Scoefs, sce.Coeffs);
        _scoefsOf = sce;
        TnsGain(sce, t, psy);

        int nbnd = 0;
        for (int w = 0; w < nw; w += sce.GroupLen[w])
        {
            int start = w * 128;
            for (int g = 0; g < numSwb; start += sce.SwbSizes[g++])
            {
                int bi = w * 16 + g;
                float maxval = t.MaxVals[bi] = EncQuant.MaxVal(sce.GroupLen[w], sce.SwbSizes[g], s.Scoefs.AsSpan(start));
                t.MinSf[bi] = maxval > 0 ? CoefToMinSf(maxval) : 0;
                if (sce.Zeroes[bi] || !(maxval > 0) || nbnd >= 128) continue;
                int lo = t.MinSf[bi], count = BandCurve(t, w, g, start, lo, Coarse, Cand, 1.0f / Max(t.Thr[bi], 1e-9f), maxval, nbnd);
                ScaleCurve(t, nbnd, bi, count);
                if (count == 0)
                {
                    for (int w2 = 0; w2 < sce.GroupLen[w]; w2++) sce.Zeroes[bi + w2 * 16] = true;
                    continue;
                }
                (t.Bidx[nbnd], t.Bw[nbnd], t.Bg[nbnd], t.Bst[nbnd], t.Blo[nbnd], t.Bnc[nbnd]) = (bi, w, g, start, lo, count);
                t.Act[nbnd] = nbnd;
                t.IsPns[nbnd] = false;
                nbnd++;
            }
        }
        t.NBnd = t.NAct = nbnd;
        RepairChain(t, Coarse);
        return nbnd != 0;
    }

    private static void ScaleCurve(NmrSlot t, int b, int bi, int count)
    {
        float gain = t.TnsG[bi];
        if (gain > 1.0f)
            foreach (ref float d in t.Nd.AsSpan(b * Cand, count)) d *= gain;
    }

    /// <summary>Temporal premask and per-window threshold flattening of short blocks.</summary>
    private static void ShapeShort(Span<PsyBand> psy, int nw, int numSwb)
    {
        for (int g = 0; g < numSwb; g++)
        {
            float t1 = FltMax, t2 = FltMax;
            for (int w = 0; w < nw; w++)
            {
                ref float thr = ref psy[w * 16 + g].Threshold;
                float th = thr, c = Min(th, Min(t1 * 2.0f, t2 * 4.0f));
                thr = Max(c, th * 0.1f);
                (t2, t1) = (t1, th);
            }
        }
        for (int w = 0; w < nw; w++)
        {
            float sum = 0, esum = 0;
            int cnt = 0;
            Span<PsyBand> b = psy.Slice(w * 16, numSwb);
            foreach (ref readonly PsyBand p in b)
                if (p.Energy > p.Threshold && p.Threshold > 0.0f)
                {
                    sum += p.Threshold;
                    esum += p.Energy;
                    cnt++;
                }
            if (cnt == 0) continue;
            float mean = Min(sum / cnt, esum / cnt * MathF.Exp(-12.0f * (float)2.30258509299404568402 / 10.0f));
            foreach (ref PsyBand p in b)
                if (p.Energy > p.Threshold && p.Threshold > 0.0f) p.Threshold = Min(mean, p.Threshold * 1e9f);
        }
    }

    /// <summary>TNS synthesis gain per band (short blocks only).</summary>
    private static void TnsGain(EncChannel sce, NmrSlot t, ReadOnlySpan<PsyBand> psy)
    {
        t.TnsG.AsSpan().Fill(1.0f);
        var tns = sce.Tns;
        if (sce.NumWindows != 8 || !tns.Present) return;
        int mmm = Math.Min(sce.TnsMaxBands, sce.MaxSfb != 0 ? sce.MaxSfb : sce.NumSwb);
        for (int w = 0; w < 8; w++)
        {
            int bottom = sce.NumSwb;
            for (int filt = 0; filt < tns.NFilt[w]; filt++)
            {
                int top = bottom;
                bottom = Math.Max(0, top - tns.Length[w * 4 + filt]);
                if (tns.Order[w * 4 + filt] == 0) continue;
                for (int g = Math.Min(bottom, mmm); g < Math.Min(top, mmm); g++)
                {
                    float eres = 0;
                    foreach (float c in sce.Coeffs.AsSpan((sce.SwbOffset[g] + w * 128)..(sce.SwbOffset[g + 1] + w * 128))) eres += c * c;
                    t.TnsG[w * 16 + g] = Clip(psy[w * 16 + g].Energy / Max(eres, 1e-12f), 1.0f, 64.0f);
                }
            }
        }
    }

    /// <summary>nmr_slot_bits</summary>
    private static int SlotBits(NmrSlot t, int step)
    {
        int tot = 0, prev = 0;
        for (int k = 0; k < t.NAct; k++)
        {
            int b = t.Act[k], sf = t.Blo[b] + t.Chosen[b] * step;
            tot += t.Nb[b * Cand + t.Chosen[b]];
            if (k > 0) tot += SfBits(sf - prev);
            prev = sf;
        }
        return tot;
    }

    private ReadOnlySpan<NmrSlot> Group => _group.AsSpan(0, _groupCount);

    private int GroupBits(int step)
    {
        int tot = 0;
        foreach (var t in Group) tot += SlotBits(t, step);
        return tot;
    }

    /// <summary>nmr_eval_slots</summary>
    private int Eval(int step, float lam)
    {
        int total = 0;
        foreach (var t in Group)
        {
            if (t.NAct == 0) continue;
            Solve(t, step, MathF.Sqrt(lam * lam));
            total += SlotBits(t, step);
        }
        return total;
    }

    /// <summary>nmr_solve_slots: bisects one lambda for a bit budget.</summary>
    private float SolveBits(int step, int destbits, float lo, float hi, int iters)
    {
        float lam = 1.0f;
        for (int it = 0; it < iters; it++)
        {
            lam = MathF.Sqrt(lo * hi);
            int total = Eval(step, lam);
            if (it == iters - 1) break;
            if (total > destbits) lo = lam; else hi = lam;
        }
        return lam;
    }

    /// <summary>nmr_nd_stat: the mean log2 of the achieved distortion over the real mask.</summary>
    private float NdStat()
    {
        float sum = 0;
        int cnt = 0;
        foreach (var t in Group)
            for (int k = 0; k < t.NAct; k++)
            {
                int b = t.Act[k], bi = t.Bidx[b];
                if (!(t.ThrReal[bi] > 0.0f && t.Thr[bi] > 0.0f)) continue;
                sum += Max(MathF.Log2(Max(t.ChosenNd(b) * t.Thr[bi] / t.ThrReal[bi], 1e-6f)), -4.0f);
                cnt++;
            }
        return cnt != 0 ? sum / cnt : float.NaN;
    }

    /// <summary>nmr_solve_slots_nd: bisects one lambda for a noise-to-mask target.</summary>
    private float SolveNd(int step, float target, float lo, float hi, int iters)
    {
        float lam = 1.0f;
        for (int it = 0; it < iters; it++)
        {
            lam = MathF.Sqrt(lo * hi);
            Eval(step, lam);
            float st = NdStat();
            if (float.IsNaN(st) || it == iters - 1) break;
            if (st > target) hi = lam; else lo = lam;
        }
        return lam;
    }

    /// <summary>nmr_commit_channel</summary>
    private void Commit(NmrSlot t)
    {
        var sce = t.Sce;
        for (int b = 0; b < t.NBnd; b++)
        {
            int bi = t.Bidx[b];
            if (t.IsPns[b])
            {
                sce.BandType[bi] = BandType.Noise;
                sce.Zeroes[bi] = false;
                sce.PnsEner[bi] = t.PEner[bi] * Min(1.0f, t.PSpread[bi] * t.PSpread[bi]);
            }
            else sce.SfIdx[bi] = Math.Clamp(t.Blo[b] + t.Chosen[b], 0, ScaleMaxPos);
        }
        n.Counted[t.CurCh] = SlotBits(t, 1);

        Span<byte> next = stackalloc byte[128];
        sce.InitNextBand(next);
        int prev = -1;
        for (int w = 0; w < sce.NumWindows; w += sce.GroupLen[w])
            for (int g = 0; g < sce.NumSwb; g++)
            {
                int bi = w * 16 + g;
                if (sce.BandType[bi] is BandType.Noise or BandType.Intensity or BandType.Intensity2) continue;
                if (sce.Zeroes[bi])
                {
                    sce.BandType[bi] = 0;
                    continue;
                }
                if (prev != -1) sce.SfIdx[bi] = Math.Clamp(sce.SfIdx[bi], prev - ScaleMaxDiff, prev + ScaleMaxDiff);
                sce.BandType[bi] = (byte)FindMinBook(t.MaxVals[bi], sce.SfIdx[bi]);
                if (sce.BandType[bi] == 0)
                {
                    if (sce.CanRemoveBand(next, prev, bi))
                    {
                        for (int w2 = 0; w2 < sce.GroupLen[w]; w2++) sce.Zeroes[bi + w2 * 16] = true;
                        continue;
                    }
                    sce.BandType[bi] = 1;
                }
                if (prev == -1) sce.SfIdx[0] = sce.SfIdx[bi];
                prev = sce.SfIdx[bi];
            }
        if (prev == -1) return;
        int last = sce.SfIdx[0];
        for (int w = 0; w < sce.NumWindows; w += sce.GroupLen[w])
            for (int g = 0; g < sce.NumSwb; g++)
            {
                int bi = w * 16 + g;
                if (sce.BandType[bi] >= BandType.Reserved) continue;
                if (!sce.Zeroes[bi]) last = sce.SfIdx[bi];
                else if (bi > 0) sce.SfIdx[bi] = last;
            }
    }

    /// <summary>A clamp of lambda against the slew state; re-evaluates at the clamped value.</summary>
    private float SlewClamp(float lam, float lo, float hi, int step)
    {
        if (!(lam > hi || lam < lo)) return lam;
        lam = Clip(lam, lo, hi);
        Eval(step, lam);
        return lam;
    }

    /// <summary>nmr_solve_group: one channel, or a pair pooled under one lambda and budget; then PNS and commit.</summary>
    private void SolveGroup(float lambda, int chans, bool rcEligible, bool rcGlobal, int rcRate, int rcBmax)
    {
        int channels = _cfg.Channels, rate = _cfg.SampleRate, quality = _cfg.Quality, firstCh = _group[0].CurCh, alloc = s.Psy.ReservoirAlloc;
        int bch = _cfg.QScale ? 2 : channels;
        int destbits = (int)(_cfg.BitRate * 1024.0 / rate / bch * (lambda / 120.0f) * chans);
        float lam, rcOff = 1.0f, lamDem;
        float lamRef = _cfg.QScale && _cfg.GlobalQuality > 0 ? _cfg.GlobalQuality : 120.0f;
        bool is8 = false;
        foreach (var t in Group) is8 |= t.Is8;

        bool slewPerCh = _groupCount == 1 && channels > 1;
        ref float vslew = ref (slewPerCh ? ref n.LamSlewCh[firstCh & 15] : ref n.LamSlew);
        if (slewPerCh && vslew <= 0.0f) vslew = n.LamSlew;

        if (alloc >= 0) destbits = (int)(alloc * (lambda / quality) * chans);
        if (rcGlobal && alloc >= 0)
        {
            double rr = _cfg.BitRate * 1024.0 / rate;
            destbits = (int)((rr + Math.Clamp(n.RcFill / 2.0, -0.3 * rr, 0.3 * rr)) * chans / channels);
        }
        else if (rcEligible && alloc >= 0) destbits = (int)(_cfg.BitRate * 1024.0 / rate * chans / channels);
        destbits = Math.Min(destbits, 5800 * chans);
        if (n.SideInited) destbits = Math.Clamp(destbits - (int)(n.SideEma * chans / channels), 64, 5800 * chans);
        if (n.RunBurst > 1.0f)
        {
            int extra = (int)(destbits * (n.RunBurst - 1.0f));
            int avail = Math.Max(0, (int)((n.RcFill + rcBmax / 2) * (long)chans / channels));
            destbits = Math.Clamp(destbits + Math.Min(extra, avail), 64, 6800 * chans);
        }

        bool vbr = _cfg.QScale, abr = !vbr && _cfg.Rc == 1 && _cfg.BitRate > 0, vbrSubst = true;
        float vbrT = 0;
        if (abr)
        {
            vbrT = n.AbrT;
            vbr = true;
        }
        else if (vbr) vbrT = Max(VbrAnchor - 1.2f * MathF.Log2(_cfg.GlobalQuality > 0 ? _cfg.GlobalQuality / 118.0f : 1.0f), -3.8f);

        // PASS 1: the lambda search on the coarse grid
        if (vbr && is8)
        {
            float lam0 = vslew > 0.0f ? Min(vslew, 1e4f) : 0.0f;
            ref float infl = ref n.VbrInfl[firstCh & 15];
            if (lam0 > 0.0f)
            {
                Eval(Coarse, lam0);
                float st0 = NdStat(), ehf = 0, etot = 0;
                foreach (var t in Group)
                    for (int k = 0; k < t.NAct; k++)
                    {
                        int b = t.Act[k], bin = t.Bst[b] - t.Bw[b] * 128;
                        float en = t.PEner[t.Bidx[b]];
                        etot += en;
                        if (bin * (rate * 4.0f) / 1024.0f > 6000.0f) ehf += en;
                    }
                float hfw = etot > 0.0f ? Clip(ehf / (etot * 0.10f), 0.0f, 1.0f) : 1.0f;
                infl = float.IsNaN(st0) ? 0.0f : Clip(st0 - vbrT, 0.0f, 4.0f) * hfw;
                lam = SolveNd(Coarse, vbrT + infl, lam0 / 32.0f, Min(lam0 * 32.0f, 1e4f), CWarm + 2);
                lam = SlewClamp(lam, lam0 / 4.0f, lam0 * (n.PrevWasShort ? SlewRun : Slew), Coarse);
            }
            else lam = SolveNd(Coarse, vbrT, 1e-9f, 1e4f, Iters);
            vbrSubst = false;
        }
        else if (vbr)
        {
            float lam0 = n.Lam[firstCh];
            lam = 1.0f;
            if (lam0 > 0.0f)
            {
                lam0 = Min(lam0, 1e4f);
                lam = SolveNd(Coarse, vbrT, lam0 / 32.0f, Min(lam0 * 32.0f, 1e4f), CWarm + 2);
                if (lam < lam0 / 16.0f || lam > lam0 * 16.0f) lam0 = 0.0f;
            }
            if (lam0 <= 0.0f) lam = SolveNd(Coarse, vbrT, 1e-9f, 1e4f, Iters);
        }
        else if (rcGlobal)
        {
            float r = (float)(_cfg.BitRate * 1024.0 / rate);
            rcOff = Exp2(-0.5f * n.RcFill / r);
            float cen = n.LamRc * rcOff, lo = cen / RcCorr;
            if (is8 && n.RunBurst > 1.0f) lo /= n.RunBurst;
            lam = SolveBits(Coarse, destbits, lo, cen * RcCorr, RcCIters);
            int tot = GroupBits(Coarse), hardcap = HardCap(lambda / 120.0f, chans);
            int rcCap = Math.Min(hardcap, (n.RcFill + rcRate + rcBmax) * chans / channels);
            if (tot > rcCap)
            {
                lam = SolveBits(Coarse, rcCap, lam, lam * RcCapK, CIters);
                tot = GroupBits(Coarse);
                if (tot > rcCap && n.RcFill <= -(rcBmax * 9 / 10))
                {
                    float ek = RcCapK * (1 + Math.Min(n.RcSatRun, 8));
                    lam = SolveBits(Coarse, rcCap, lam, lam * ek, CIters);
                    n.RcSatFrame = true;
                    tot = GroupBits(Coarse);
                }
                if (tot > hardcap) lam = SolveBits(Coarse, hardcap, lam, 1e4f, CIters);
            }
        }
        else
        {
            float lam0 = n.Lam[firstCh];
            lam = 1.0f;
            if (lam0 > 0.0f)
            {
                lam = SolveBits(Coarse, destbits, lam0 / 32.0f, lam0 * 32.0f, CWarm);
                if (lam < lam0 / 16.0f || lam > lam0 * 16.0f) lam0 = 0.0f;
            }
            if (lam0 <= 0.0f) lam = SolveBits(Coarse, destbits, 1e-9f, 1e4f, CIters);
        }

        // PASS 2: full granularity around the coarse pick
        int win = Coarse - Math.Clamp(_cfg.NmrSpeed, 0, 4);
        foreach (var t in Group) Refine(t, win);
        if (vbr && !vbrSubst)
            lam = SolveNd(1, vbrT + (is8 ? n.VbrInfl[firstCh & 15] : 0.0f), lam / 32.0f, Min(lam * 32.0f, 1e4f), IFine);
        else if (vbr) lam = SolveNd(1, vbrT, lam / 32.0f, Min(lam * 32.0f, 1e4f), IFine);
        else if (rcGlobal) lam = SolveBits(1, destbits, lam / 2.0f, lam * 2.0f, RcFIters);
        else lam = SolveBits(1, destbits, lam / 16.0f, lam * 16.0f, IFine);
        lamDem = lam;

        if (vbr)
        {
            float stFin = NdStat();
            int act = 0;
            foreach (var t in Group) act += t.NAct;
            bool subst = vbrSubst && act >= 8 && !float.IsNaN(stFin) && stFin > vbrT - 0.5f && stFin < vbrT + 0.5f;
            if (subst)
            {
                if (vslew > 0.0f) lam = SlewClamp(lam, vslew / Slew, vslew * Slew, 1);
                vslew = n.LamSlew = lam;
            }
            else if (is8 && vslew > 0.0f)
            {
                float lam0 = Min(vslew, 1e4f);
                lam = SlewClamp(lam, lam0 / 4.0f, lam0 * (n.PrevWasShort ? SlewRun : Slew), 1);
            }
            vbrSubst = subst;

            // legality
            int hardcap = HardCap(lambda / lamRef, chans);
            if (n.SideInited) hardcap = Math.Max(hardcap - (int)(Max(n.SideEma, 0.0f) * chans / channels), 256);
            int tot = GroupBits(1);
            if (abr && n.AbrEma < rcRate)
            {
                float dshape = 1.0f;
                if (alloc > 0)
                {
                    if (n.AbrAllocEma <= 0.0f) n.AbrAllocEma = alloc;
                    else n.AbrAllocEma += 0.01f * (alloc - n.AbrAllocEma);
                    dshape = Clip(alloc / n.AbrAllocEma, 0.6f, 1.7f);
                }
                int fill = (int)((rcRate + (rcRate - (int)n.AbrEma)) * dshape) * chans / channels;
                fill = Math.Min(Math.Min(fill, 3 * rcRate * chans / channels / 2), hardcap);
                if (tot < fill)
                {
                    float flo = lam / 64.0f;
                    if (vslew > 0.0f) flo = Min(Max(flo, vslew / Slew), lam);
                    lam = SolveBits(1, fill, flo, lam, RcIters);
                    if (!is8) vslew = n.LamSlew = lam;
                    tot = GroupBits(1);
                }
            }
            if (tot > hardcap)
            {
                lam = SolveBits(1, hardcap, lam, 1e4f, RcIters);
                tot = GroupBits(1);
                while (tot > hardcap && Shed()) tot = Eval(1, lam);
            }
        }

        int headroom = rcBmax - Math.Clamp(n.RcFill, -rcBmax, rcBmax);
        int fbits = (rcRate - headroom) * chans / channels;
        if (rcGlobal)
        {
            int hardcap = HardCap(lambda / 120.0f, chans), tot = GroupBits(1);
            int rcCap = Math.Min(hardcap, (n.RcFill + rcRate + rcBmax) * chans / channels);
            if (tot > rcCap) lam = SolveBits(1, rcCap, lam, 1e4f, RcIters);
            if (tot < fbits) lam = SolveBits(1, fbits, lam / 64.0f, lam, RcIters);
            if (n.LamSlew > 0.0f)
            {
                float kup = is8 && n.PrevWasShort ? SlewRun : Slew;
                float kdn = is8 && n.RunBurst > 1.0f ? Slew * n.RunBurst : kup;
                if (lam > n.LamSlew * kup || lam < n.LamSlew / kdn)
                {
                    lam = Clip(lam, n.LamSlew / kdn, n.LamSlew * kup);
                    if (Eval(1, lam) > rcCap) lam = SolveBits(1, rcCap, lam, 1e4f, RcIters);
                }
            }
            n.LamSlew = lam;
        }
        else if (rcEligible && !vbr && GroupBits(1) < fbits) lam = SolveBits(1, fbits, lam / 64.0f, lam, RcIters);

        if (!vbr || vbrSubst)
            foreach (var t in Group) n.Lam[t.CurCh] = lam;
        TrackState(lam, is8);
        if (rcGlobal)
        {
            float c = n.LamRc * MathF.Pow(lamDem / rcOff / n.LamRc, 0.1f);
            n.LamRc = Clip(c, 1e-6f, 1e4f);
        }
        else if (rcEligible)
        {
            int most = 0;
            foreach (var t in Group) most = Math.Max(most, t.NBnd);
            if (most >= 8) n.LamSlew = n.LamRc = Clip(lam, 1e-4f, 1e4f);
        }

        int pns = 0;
        foreach (var t in Group) pns += DecidePns(t, lam);
        if (pns != 0)
        {
            if (rcGlobal || vbr) Eval(1, lam);
            else SolveBits(1, destbits - pns * PnsBits, 1e-9f, 1e4f, Iters);
        }
        foreach (var t in Group)
        {
            Span<bool> prev = n.PnsPrev.AsSpan((t.CurCh & 15) * 128, 128);
            prev.Clear();
            for (int b = 0; b < t.NBnd; b++)
                if (t.IsPns[b]) prev[t.Bidx[b]] = true;
        }
        foreach (var t in Group) Commit(t);
    }

    private static int HardCap(float ratio, int chans) => Math.Clamp((int)(5800.0f * Min(1.0f, ratio)), 256, 5800) * chans;

    /// <summary>The fine candidate curves around the coarse solution.</summary>
    private void Refine(NmrSlot t, int win)
    {
        if (t.NAct == 0) return;
        if (_scoefsOf != t.Sce) EncQuant.AbsPow34(s.Scoefs, t.Sce.Coeffs);
        _scoefsOf = t.Sce;
        for (int b = 0; b < t.NBnd; b++)
        {
            int bi = t.Bidx[b], center = t.Blo[b] + t.Chosen[b] * Coarse;
            int flo = Math.Clamp(center - win, t.MinSf[bi], ScaleMaxPos);
            int count = BandCurve(t, t.Bw[b], t.Bg[b], t.Bst[b], flo, 1, Math.Min(Cand, 2 * win + 1), 1.0f / Max(t.Thr[bi], 1e-9f), t.MaxVals[bi], b);
            ScaleCurve(t, b, bi, count);
            t.Blo[b] = flo;
            t.Bnc[b] = Math.Max(1, count);
        }
    }

    /// <summary>Drops the highest band of every slot from a frame that cannot fit the decoder buffer.</summary>
    private bool Shed()
    {
        bool dropped = false;
        foreach (var t in Group)
        {
            int hi = 1;
            if (t.NAct <= 1) continue;
            for (int k = 2; k < t.NAct; k++)
                if (t.Bg[t.Act[k]] >= t.Bg[t.Act[hi]]) hi = k;
            DropBand(t, t.Act[hi]);
            t.Act.AsSpan(hi + 1, t.NAct - hi - 1).CopyTo(t.Act.AsSpan(hi));
            t.NAct--;
            RepairChain(t, 1);
            dropped = true;
        }
        return dropped;
    }

    /// <summary>The smoothed distortion, lambda and rate pressure statistics.</summary>
    private void TrackState(float lam, bool is8)
    {
        float ndsum = 0;
        int ndn = 0;
        foreach (var t in Group)
            for (int k = 0; k < t.NAct; k++)
            {
                int b = t.Act[k], bi = t.Bidx[b];
                if (!(t.ThrReal[bi] > 0.0f && t.Thr[bi] > 0.0f) || t.Hftx[bi]) continue;
                ndsum += t.ChosenNd(b) * t.Thr[bi] / t.ThrReal[bi];
                ndn++;
            }
        if (ndn >= 8 && !is8)
        {
            float nd = ndsum / ndn;
            n.NdEma = n.NdEma > 0.0f ? 0.95f * n.NdEma + 0.05f * nd : nd;
        }
        ref float ema = ref (is8 ? ref n.LamShortEma : ref n.LamLongEma);
        ema = ema > 0.0f ? 0.9f * ema + 0.1f * lam : lam;
        n.LamFloor = n.LamFloor > 0.0f ? MathF.Min(n.LamFloor * 1.02f, lam) : lam;

        float scale = 1.0f + Clip(n.NdEma / 50.0f, 0.0f, 8.0f);
        float ramp = n.LamLongEma > 0.0f ? Clip((n.LamLongEma - 120.0f * scale) / (350.0f * scale - 120.0f * scale), 0.0f, 1.0f) : 0.0f;
        if (n.NdEma > 0.0f) ramp *= Clip((n.LamLongEma * n.NdEma - 60.0f) / (120.0f - 60.0f), 0.0f, 1.0f);
        n.Press = ramp;
    }

    /// <summary>Offers noise substitution to the noise-like bands; returns how many took it.</summary>
    private int DecidePns(NmrSlot t, float lam)
    {
        int count = 0, state = (t.CurCh & 15) * 128;
        for (int b = 1; b < t.NBnd; b++)
        {
            int bi = t.Bidx[b];
            if (!t.Sce.CanPns[bi] || t.Sce.Zeroes[bi]) continue;
            float spread = t.PSpread[bi], pener = t.PEner[bi], thrReal = t.ThrReal[bi], dist = t.ChosenNd(b) * t.Thr[bi];
            bool was = n.PnsPrev[state + bi], want = false, forceExit = false;
            if (pener > 8.0f * thrReal) forceExit = true;
            else if (lam > 20.0f && dist / Max(pener, 1e-9f) > 0.5f * (was ? 0.7f : 1.0f) && spread > 0.5f) want = true;
            else if (lam > 100.0f && dist > 4.0f * thrReal * (was ? 0.5f : 1.0f))
            {
                float nmrPns = Max(0.0f, pener * (1.0f - spread * spread)) / Max(t.Thr[bi], 1e-9f);
                float keep = t.ChosenNd(b) + lam * t.Nb[b * Cand + t.Chosen[b]];
                want = nmrPns + lam * PnsBits < keep * (was ? 1.4f : 0.7f);
            }
            ref byte on = ref n.PnsRunOn[state + bi];
            ref byte off = ref n.PnsRunOff[state + bi];
            bool near = pener < 2.0f * thrReal;
            if (want)
            {
                if (on < 255) on++;
                off = 0;
            }
            else
            {
                if (off < 255) off++;
                on = 0;
            }
            if (forceExit) want = was && off < 2;
            else if (!was) want = on >= (near ? 2 : 8);
            else want = near || off < 4;
            if (!want) continue;
            t.IsPns[b] = true;
            count++;
        }
        if (count == 0) return 0;
        int kept = 0;
        for (int k = 0; k < t.NAct; k++)
            if (!t.IsPns[t.Act[k]]) t.Act[kept++] = t.Act[k];
        t.NAct = kept;
        RepairChain(t, 1);
        return count;
    }

    /// <summary>The ABR servo: integrates the rate error into the noise-to-mask set-point, once per frame.</summary>
    private void AbrServo(EncChannel sce, int rcRate)
    {
        if (n.AbrFrameNum == 0 && n.AbrEma <= 0.0f)
        {
            n.AbrT = Clip(VbrAnchor - 2.5f * MathF.Log2(_cfg.BitRate / (81500.0f * _cfg.Channels)), AbrTMin, AbrTMax);
            n.AbrEma = rcRate;
        }
        else if (s.LastFrameBits > 0)
        {
            if (n.AbrEma <= 0.0f) n.AbrEma = rcRate;
            n.AbrEma += (n.AbrBooted ? 0.0023f : 0.02f) * (s.LastFrameBits - n.AbrEma);
            n.AbrHold++;
            if (!n.AbrBooted)
            {
                if (!sce.Is8) n.AbrLongs++;
                if ((n.AbrHold >= 86 && n.AbrLongs >= n.AbrHold / 2) || n.AbrHold >= 400)
                {
                    n.AbrGlide = 1.2f * MathF.Log2(n.AbrEma / rcRate) / 0.24f;
                    n.AbrBooted = true;
                    n.AbrBoots++;
                    n.AbrHold = 0;
                }
            }
            else if (n.AbrBoots < 6 && n.AbrGlide == 0.0f && n.AbrHold >= 100 && MathF.Abs(MathF.Log2(n.AbrEma / rcRate)) > 0.02f)
            {
                n.AbrBooted = false;
                n.AbrEma = rcRate;
                n.AbrAcc = 0.0f;
                n.AbrHold = 0;
                n.AbrLongs = 0;
            }
            else
            {
                n.AbrAcc = Clip(n.AbrAcc + 0.003f * MathF.Log2(n.AbrEma / rcRate), -4.0f * AbrStep, 4.0f * AbrStep);
                if (MathF.Abs(n.AbrAcc) >= AbrStep && n.AbrHold >= 120 && (n.FramesSinceShort >= 12 || n.AbrHold >= 3 * 120))
                {
                    float ms = AbrStep * (MathF.Abs(n.AbrAcc) > 3.0f * AbrStep ? 2.0f : 1.0f);
                    float step = Clip(n.AbrAcc, -ms, ms);
                    n.AbrGlide += step;
                    n.AbrAcc -= step;
                    n.AbrHold = 0;
                }
            }
            if (n.AbrGlide != 0.0f)
            {
                float d = Clip(n.AbrGlide, -0.012f, 0.012f);
                n.AbrT = Clip(n.AbrT + d, AbrTMin, AbrTMax);
                n.AbrGlide -= d;
                if (MathF.Abs(n.AbrGlide) < 1e-4f) n.AbrGlide = 0.0f;
            }
        }
        n.AbrFrameNum = s.FrameNum;
    }

    /// <summary>The window history: the transient burst factor is set at the start of a short run and held through it.</summary>
    private void TrackWindows(EncChannel sce)
    {
        n.WinFrameNum = s.FrameNum;
        if (sce.Is8)
        {
            if (!n.PrevWasShort)
            {
                if (n.FramesSinceShort >= ShortGap) n.RunBurst = 8.0f;
                else
                {
                    float imb = 0;
                    if (n.LamLongEma > 0.0f && n.LamShortEma > 0.0f) imb = Clip(n.LamShortEma / n.LamLongEma - 1.0f, 0.0f, 1.0f);
                    n.RunBurst = 1.0f + (2.0f - 1.0f) * imb * n.FramesSinceShort / ShortGap;
                }
            }
            n.FramesSinceShort = 0;
        }
        else
        {
            n.RunBurst = n.PrevWasShort ? MathF.Sqrt(n.RunBurst) : 1.0f;
            n.FramesSinceShort++;
        }
        n.PrevWasShort = sce.Is8;
    }

    /// <summary>search_for_quantizers_nmr</summary>
    public void Search(EncChannel sce, float lambda)
    {
        bool rcEligible = !_cfg.QScale && _cfg.BitRate > 0 && _cfg.BitRateTolerance != 0 && _cfg.Rc == 0;
        int channels = _cfg.Channels, rcRate = (int)(_cfg.BitRate * 1024.0 / _cfg.SampleRate);
        int rcBmax = Math.Min(Math.Max(6144 * channels - rcRate, 256), CbrBuf * channels);
        n.Counted[s.CurChannel] = 0;
        if (_cfg.Rc == 1 && !_cfg.QScale && _cfg.BitRate > 0 && s.FrameNum != n.AbrFrameNum) AbrServo(sce, rcRate);
        if (rcEligible && !n.RcFillSeeded)
        {
            n.RcFill = rcBmax;
            n.RcFillSeeded = true;
        }
        if (rcEligible && s.FrameNum != n.RcFrameNum)
        {
            if (n.RcFrameNum > 0 && n.LamRc > 0.0f) n.RcFill = Math.Clamp(n.RcFill + rcRate - s.LastFrameBits, -rcBmax, rcBmax);
            n.RcFrameNum = s.FrameNum;
            n.Pending = false;
            n.RcSatRun = n.RcSatFrame ? n.RcSatRun + 1 : 0;
            n.RcSatFrame = false;
            n.RcGl = n.LamRc > 0.0f;
        }
        if (s.FrameNum != n.WinFrameNum) TrackWindows(sce);

        bool rcGlobal = rcEligible && n.RcGl, defer = n.Pair && rcGlobal, second = defer && n.Pending;
        var t = n.Slot[second ? 1 : 0];
        if (!Setup(sce, t))
        {
            // nmr_bail_channel
            for (int i = 0; i < 128; i++)
                if (sce.BandType[i] is not (BandType.Intensity or BandType.Intensity2)) (sce.Zeroes[i], sce.BandType[i]) = (true, 0);
            t.NBnd = t.NAct = 0;
        }
        if (defer && !second)
        {
            n.Pending = true;
            return;
        }
        _groupCount = 0;
        if (second)
        {
            n.Pending = false;
            if (n.Slot[0].NAct != 0) _group[_groupCount++] = n.Slot[0];
            if (n.Slot[1].NAct != 0) _group[_groupCount++] = n.Slot[1];
        }
        else if (t.NAct != 0) _group[_groupCount++] = t;
        if (_groupCount != 0) SolveGroup(lambda, second ? 2 : 1, rcEligible, rcGlobal, rcRate, rcBmax);
    }
}
