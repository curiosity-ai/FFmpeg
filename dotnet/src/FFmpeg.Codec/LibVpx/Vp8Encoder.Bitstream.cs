// Port of libvpx vp8/encoder/bitstream.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.CompilerServices;
using static FFmpeg.Codec.LibVpx.Vp8Const;
using static FFmpeg.Codec.LibVpx.Vp8EncTables;

namespace FFmpeg.Codec.LibVpx;

/// <summary>Writes a coded picture.</summary>
internal sealed partial class Vp8Encoder
{
    /// <summary>
    /// The coefficient tokens, those of each row of macroblocks at its own place: the token in the low 4 bits, bit 4 when it cannot be the end of the block, the
    /// probabilities (kind of block, band and context) from bit 8 on, sign and extra bits in the upper half.
    /// </summary>
    public uint[] Tokens = [];
    public int[] TokenEnd = [];
    private readonly byte[] _newCoefProbs = new byte[CoefContexts * EntropyNodes];
    private readonly uint[] _coefBranches = new uint[2 * CoefContexts * EntropyNodes];
    private readonly Vp8CodedNeighbours _packNeighbours = new();

    /// <summary>Tokens a row may take: 25 blocks of up to 16.</summary>
    public int TokensPerRow => MbCols * 400;

    private void AllocateTokens()
    {
        Tokens = new uint[MbRows * TokensPerRow];
        TokenEnd = new int[MbRows];
    }

    private static ReadOnlySpan<byte> CatProbs => [159, 165, 145, 173, 148, 140, 176, 155, 140, 135, 180, 157, 141, 134, 130, 254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129];
    /// <summary>First probability and number of extra bits of the tokens from 5 on.</summary>
    private static ReadOnlySpan<byte> CatStart => [0, 1, 3, 6, 10, 15];
    private static ReadOnlySpan<byte> CatLength => [1, 2, 3, 4, 5, 11];

    /// <summary>vp8_pack_tokens.</summary>
    private void PackTokens(ref BoolWriter writer, int row)
    {
        var w = writer;
        var probs = new ReadOnlySpan<byte>(Fc.Coef);
        int start = row * TokensPerRow;
        foreach (uint t in Tokens.AsSpan(start, TokenEnd[row] - start))
        {
            int token = (int)(t & 15);
            var p = probs.Slice((int)(t >> 8 & 255) * EntropyNodes, EntropyNodes);
            if ((t & 16) == 0)
            {
                if (token == EobToken)
                {
                    w.Write(0, p[0]);
                    continue;
                }
                w.Write(1, p[0]);
            }
            if (token == 0)
            {
                w.Write(0, p[1]);
                continue;
            }
            w.Write(1, p[1]);
            int extra = (int)(t >> 16);
            if (token == 1) w.Write(0, p[2]);
            else
            {
                w.Write(1, p[2]);
                if (token <= 4)
                {
                    w.Write(0, p[3]);
                    if (token == 2) w.Write(0, p[4]);
                    else
                    {
                        w.Write(1, p[4]);
                        w.Write(token - 3, p[5]);
                    }
                }
                else
                {
                    w.Write(1, p[3]);
                    if (token <= 6)
                    {
                        w.Write(0, p[6]);
                        w.Write(token - 5, p[7]);
                    }
                    else
                    {
                        w.Write(1, p[6]);
                        w.Write(token - 7 >> 1, p[8]);
                        w.Write((token - 7) & 1, p[9 + (token - 7 >> 1)]);
                    }
                    int n = CatLength[token - 5], v = extra >> 1;
                    foreach (byte q in CatProbs.Slice(CatStart[token - 5], n)) w.Write(v >> --n & 1, q);
                }
            }
            w.WriteBit(extra & 1);
        }
        writer = w;
    }

    // --- probabilities ---

    private static void UpdateModeProbs(ref BoolWriter w, ReadOnlySpan<sbyte> tree, Span<byte> current, ReadOnlySpan<uint> counts)
    {
        int n = current.Length;
        Span<byte> next = stackalloc byte[n];
        Span<uint> branch = stackalloc uint[2 * n];
        Vp8Cost.TreeProbs(tree, next, branch, counts);
        uint newBits = 0, oldBits = 0;
        for (int i = 0; i < n; i++)
        {
            newBits += Vp8Cost.Branch(branch[2 * i], branch[2 * i + 1], next[i]);
            oldBits += Vp8Cost.Branch(branch[2 * i], branch[2 * i + 1], current[i]);
        }
        bool update = newBits + (uint)(n << 8) < oldBits;
        w.WriteBit(update ? 1 : 0);
        if (!update) return;
        next.CopyTo(current);
        foreach (byte p in next) w.WriteLiteral(p, 8);
    }

    /// <summary>vp8_write_mvprobs.</summary>
    private void WriteMvProbs(ref BoolWriter w)
    {
        for (int i = 0; i < 2; i++)
        {
            var probs = Fc.Mv.AsSpan(i * Vp8Cost.MvProbs, Vp8Cost.MvProbs);
            if (Vp8Cost.WriteMvProbs(ref w, probs, DefaultMvContext.Slice(i * Vp8Cost.MvProbs, Vp8Cost.MvProbs), MvUpdateProbs.Slice(i * Vp8Cost.MvProbs, Vp8Cost.MvProbs), X.MvCount[i]))
                Costs.BuildMv(i, probs);
        }
    }

    /// <summary>vp8_convert_rfct_to_prob.</summary>
    private void ConvertReferenceCounts()
    {
        var c = X.RefFrameUsage;
        var (intra, last, golden) = ReferenceProbs(c);
        // the estimate of the savings does not have the last two limits
        (ProbIntraCoded, ProbLastCoded, ProbGfCoded) = (intra, Math.Max(last, 1), Math.Max(golden, 1));
    }

    private static (int Intra, int Last, int Golden) ReferenceProbs(ReadOnlySpan<int> c)
    {
        int intra = c[0], golden = c[2] + c[3], inter = c[1] + golden;
        return (Math.Max(intra * 255 / (intra + inter), 1), inter != 0 ? c[1] * 255 / inter : 128, golden != 0 ? c[2] * 255 / golden : 128);
    }

    /// <summary>vp8_calc_ref_frame_costs.</summary>
    private static void ReferenceCosts(Span<int> cost, int intra, int last, int golden)
    {
        cost[IntraFrame] = Vp8Cost.Zero(intra);
        cost[LastFrame] = Vp8Cost.One(intra) + Vp8Cost.Zero(last);
        cost[GoldenFrame] = Vp8Cost.One(intra) + Vp8Cost.One(last) + Vp8Cost.Zero(golden);
        cost[AltrefFrame] = Vp8Cost.One(intra) + Vp8Cost.One(last) + Vp8Cost.One(golden);
    }

    /// <summary>prob_update_savings.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Savings(int i, int oldP, int newP, int update)
    {
        uint c0 = _coefBranches[2 * i], c1 = _coefBranches[2 * i + 1];
        return (int)Vp8Cost.Branch(c0, c1, oldP) - (int)Vp8Cost.Branch(c0, c1, newP) - (8 + (int)((uint)(Vp8Cost.One(update) - Vp8Cost.Zero(update)) >> 8));
    }

    /// <summary>vp8_estimate_entropy_savings.</summary>
    private int EstimateEntropySavings()
    {
        int savings = 0;
        bool key = FrameType == KeyFrame;
        if (!key)
        {
            var usage = X.RefFrameUsage;
            var (intra, last, golden) = ReferenceProbs(usage);
            Span<int> cost = stackalloc int[4];
            ReferenceCosts(cost, intra, last, golden);
            int total = 0;
            for (int i = 0; i < 4; i++) total -= usage[i] * cost[i];
            ReferenceCosts(cost, ProbIntraCoded, ProbLastCoded, ProbGfCoded);
            for (int i = 0; i < 4; i++) total += usage[i] * cost[i];
            savings = total / 256;
        }
        return savings + ((_oxcf.ErrorResilient & 2) != 0 ? IndependentContextSavings(key) : DefaultContextSavings());
    }

    /// <summary>default_coef_context_savings.</summary>
    private int DefaultContextSavings()
    {
        int savings = 0;
        for (int c = 0; c < CoefContexts; c++)
        {
            Vp8Cost.TreeProbs(CoefTree, _newCoefProbs.AsSpan(EntropyNodes * c, EntropyNodes), _coefBranches.AsSpan(2 * EntropyNodes * c, 2 * EntropyNodes), X.CoefCounts.AsSpan(EntropyTokens * c, EntropyTokens));
            for (int i = EntropyNodes * c; i < EntropyNodes * (c + 1); i++) savings += Math.Max(Savings(i, Fc.Coef[i], _newCoefProbs[i], CoefUpdateProbs[i]), 0);
        }
        return savings;
    }

    /// <summary>independent_coef_context_savings: the probabilities do not depend on the preceding token, so that a lost partition does no harm.</summary>
    private int IndependentContextSavings(bool key)
    {
        int savings = 0;
        Span<uint> sum = stackalloc uint[EntropyTokens];
        Span<int> gain = stackalloc int[EntropyTokens];
        for (int band = 0; band < CoefContexts / 3; band++)
        {
            sum.Clear();
            gain.Clear();
            for (int i = 0; i < 3 * EntropyTokens; i++)
            {
                int n = band * 3 * EntropyTokens + i;
                sum[i % EntropyTokens] = uint.CreateSaturating((ulong)sum[i % EntropyTokens] + (key ? DefaultCoefCounts[n] : X.CoefCounts[n]));
            }
            for (int c = 3 * band; c < 3 * band + 3; c++)
            {
                Vp8Cost.TreeProbs(CoefTree, _newCoefProbs.AsSpan(EntropyNodes * c, EntropyNodes), _coefBranches.AsSpan(2 * EntropyNodes * c, 2 * EntropyNodes), sum);
                for (int t = 0; t < EntropyNodes; t++)
                {
                    int i = EntropyNodes * c + t;
                    if (!key || _newCoefProbs[i] != Fc.Coef[i]) gain[t] += Savings(i, Fc.Coef[i], _newCoefProbs[i], CoefUpdateProbs[i]);
                }
            }
            foreach (int g in gain[..EntropyNodes])
                if (g > 0 || key) savings += g;
        }
        return savings;
    }

    /// <summary>vp8_update_coef_probs.</summary>
    private void UpdateCoefProbs(ref BoolWriter w)
    {
        bool independent = (_oxcf.ErrorResilient & 2) != 0, key = FrameType == KeyFrame;
        Span<int> gain = stackalloc int[EntropyNodes];
        for (int band = 0; band < CoefContexts / 3; band++)
        {
            int first = band * 3 * EntropyNodes;
            if (independent)
            {
                gain.Clear();
                for (int i = 0; i < 3 * EntropyNodes; i++)
                    gain[i % EntropyNodes] += Savings(first + i, Fc.Coef[first + i], _newCoefProbs[first + i], CoefUpdateProbs[first + i]);
            }
            for (int i = first; i < first + 3 * EntropyNodes; i++)
            {
                byte next = _newCoefProbs[i];
                ref byte old = ref Fc.Coef[i];
                int upd = CoefUpdateProbs[i];
                bool update = independent ? gain[(i - first) % EntropyNodes] > 0 || (key && next != old) : Savings(i, old, next, upd) > 0;
                w.Write(update, upd);
                if (!update) continue;
                old = next;
                w.WriteLiteral(next, 8);
            }
        }
    }

    // --- modes ---

    /// <summary>write_mb_features.</summary>
    private void WriteSegment(ref BoolWriter w, int segment)
    {
        if (!SegmentationEnabled) return;
        w.Write(segment >> 1, SegmentTreeProbs[0]);
        w.Write(segment & 1, SegmentTreeProbs[1 + (segment >> 1)]);
    }

    /// <summary>The part of write_kfmodes and pack_inter_mode_mvs that codes how many macroblocks have no coefficients.</summary>
    private void WriteSkipProb(ref BoolWriter w)
    {
        ProbSkipFalse = Math.Clamp((Mbs - X.SkipTrueCount) * 256 / Mbs, 1, 255);
        w.WriteLiteral(ProbSkipFalse, 8);
    }

    /// <summary>write_kfmodes.</summary>
    private void WriteKeyModes(ref BoolWriter w)
    {
        WriteSkipProb(ref w);
        for (int row = 0; row < MbRows; row++)
            for (int col = 0; col < MbCols; col++)
            {
                int index = ModeOrigin + row * ModeStride + col;
                var m = Modes[index];
                if (UpdateSegmentationMap) WriteSegment(ref w, m.SegmentId);
                w.Write(m.SkipCoeff, ProbSkipFalse);
                Vp8Cost.Write(ref w, KfYModeTree, KfYModeCode, KfYModeProb, m.Mode);
                if (m.Mode == BPred)
                    for (int i = 0; i < 16; i++)
                        Vp8Cost.Write(ref w, BModeTree, BModeCode, KfBModeProb[(90 * AboveBlockMode(index, i) + 9 * LeftBlockMode(index, i))..], m.BModes[i]);
                Vp8Cost.Write(ref w, UvModeTree, UvModeCode, KfUvModeProb, m.UvMode);
            }
    }

    private static int BlockModeOf(Vp8ModeInfo m, int block) =>
        m.Mode switch { BPred => m.BModes[block], VPred => BVePred, HPred => BHePred, TmPred => BTmPred, _ => BDcPred };

    /// <summary>above_block_mode and left_block_mode.</summary>
    public int AboveBlockMode(int index, int i) => i < 4 ? BlockModeOf(Modes[index - ModeStride], i + 12) : Modes[index].BModes[i - 4];
    public int LeftBlockMode(int index, int i) => (i & 3) == 0 ? BlockModeOf(Modes[index - 1], i + 3) : Modes[index].BModes[i - 1];

    private static Mv BlockMvOf(Vp8ModeInfo m, int block) => m.Mode == SplitMv ? m.BMvs[block] : m.Mv;

    /// <summary>above_block_mv and left_block_mv.</summary>
    public Mv AboveBlockMv(int index, int i) => i < 4 ? BlockMvOf(Modes[index - ModeStride], i + 12) : Modes[index].BMvs[i - 4];
    public Mv LeftBlockMv(int index, int i) => (i & 3) == 0 ? BlockMvOf(Modes[index - 1], i + 3) : Modes[index].BMvs[i - 1];

    /// <summary>vp8_mv_cont, as the offset of the probabilities in vp8_sub_mv_ref_prob2.</summary>
    public static int SubMvContext(Mv left, Mv above) =>
        3 * (left == above ? above.IsZero ? 4 : 3 : above.IsZero ? 2 : left.IsZero ? 1 : 0);

    /// <summary>pack_inter_mode_mvs.</summary>
    private void WriteInterModes(ref BoolWriter w)
    {
        ConvertReferenceCounts();
        WriteSkipProb(ref w);
        w.WriteLiteral(ProbIntraCoded, 8);
        w.WriteLiteral(ProbLastCoded, 8);
        w.WriteLiteral(ProbGfCoded, 8);
        if (VTrace.On) VTrace.W($"hd sk{ProbSkipFalse} pi{ProbIntraCoded} pl{ProbLastCoded} pg{ProbGfCoded} fl{FilterLevel} sh{_sharpness} cg{_copyToGolden} ca{_copyToAltRef} sb{SignBias[2]}{SignBias[3]} re{(RefreshEntropyProbs ? 1 : 0)} dq{Y2DcDeltaQ},{UvDeltaQ}"); // VTRACE
        UpdateModeProbs(ref w, YModeTree, Fc.YMode, X.YModeCount);
        UpdateModeProbs(ref w, UvModeTree, Fc.UvMode, X.UvModeCount);
        WriteMvProbs(ref w);
        var near = _packNeighbours;
        Span<byte> refProbs = stackalloc byte[4];
        for (int row = 0; row < MbRows; row++)
            for (int col = 0; col < MbCols; col++)
            {
                int index = ModeOrigin + row * ModeStride + col;
                var m = Modes[index];
                if (UpdateSegmentationMap) WriteSegment(ref w, m.SegmentId);
                w.Write(m.SkipCoeff, ProbSkipFalse);
                if (m.RefFrame == IntraFrame)
                {
                    w.Write(0, ProbIntraCoded);
                    Vp8Cost.Write(ref w, YModeTree, YModeCode, Fc.YMode, m.Mode);
                    if (m.Mode == BPred)
                        for (int i = 0; i < 16; i++) Vp8Cost.Write(ref w, BModeTree, BModeCode, Fc.BMode, m.BModes[i]);
                    Vp8Cost.Write(ref w, UvModeTree, UvModeCode, Fc.UvMode, m.UvMode);
                    continue;
                }
                w.Write(1, ProbIntraCoded);
                w.Write(m.RefFrame != LastFrame, ProbLastCoded);
                if (m.RefFrame != LastFrame) w.Write(m.RefFrame != GoldenFrame, ProbGfCoded);
                near.Find(this, index, m.RefFrame);
                var edges = new Vp8Edges(this, row, col);
                var best = edges.Clamp(near.Best);
                for (int i = 0; i < 4; i++) refProbs[i] = ModeContexts[4 * near.Counts[i] + i];
                Vp8Cost.Write(ref w, MvRefTree, MvRefCode, refProbs, m.Mode - NearestMv);
                if (m.Mode == NewMv) Vp8Cost.WriteMv(ref w, m.Mv, best, Fc.Mv);
                else if (m.Mode == SplitMv) WriteSplit(ref w, index, m, best);
            }
    }

    private void WriteSplit(ref BoolWriter w, int index, Vp8ModeInfo m, Mv best)
    {
        Vp8Cost.Write(ref w, MbSplitTree, MbSplitCode, MbSplitProbs, m.Partitioning);
        var offsets = MbSplitOffset.Slice(16 * m.Partitioning, MbSplitCount[m.Partitioning]);
        foreach (byte k in offsets)
        {
            Vp8Cost.Write(ref w, SubMvRefTree, SubMvRefCode, SubMvRefProb2[SubMvContext(LeftBlockMv(index, k), AboveBlockMv(index, k))..], m.BModes[k] - Left4x4);
            if (m.BModes[k] == New4x4) Vp8Cost.WriteMv(ref w, m.BMvs[k], best, Fc.Mv);
        }
    }

    // --- the picture ---

    private static void WriteDeltaQ(ref BoolWriter w, int delta) => WriteSigned(ref w, delta, 4);

    private static void WriteSigned(ref BoolWriter w, int value, int bits)
    {
        w.WriteBit(value != 0 ? 1 : 0);
        if (value == 0) return;
        w.WriteLiteral(Math.Abs(value), bits);
        w.WriteBit(value < 0 ? 1 : 0);
    }

    private void WriteSegmentation(ref BoolWriter w)
    {
        w.WriteBit(SegmentationEnabled ? 1 : 0);
        if (!SegmentationEnabled) return;
        w.WriteBit(UpdateSegmentationMap ? 1 : 0);
        w.WriteBit(UpdateSegmentationData ? 1 : 0);
        if (UpdateSegmentationData)
        {
            // the values are differences to those of the picture
            w.WriteBit(0);
            for (int i = 0; i < 8; i++) WriteSigned(ref w, SegmentFeature[i], i < 4 ? 7 : 6);
        }
        if (!UpdateSegmentationMap) return;
        foreach (byte p in SegmentTreeProbs)
        {
            w.WriteBit(p != 255 ? 1 : 0);
            if (p != 255) w.WriteLiteral(p, 8);
        }
    }

    private void WriteFilterDeltas(ref BoolWriter w, sbyte[] deltas, sbyte[] last)
    {
        for (int i = 0; i < 4; i++)
        {
            bool update = deltas[i] != last[i] || _oxcf.ErrorResilient != 0;
            w.WriteBit(update ? 1 : 0);
            if (!update) continue;
            last[i] = deltas[i];
            w.WriteLiteral(Math.Abs(deltas[i]) & 63, 6);
            w.WriteBit(deltas[i] > 0 ? 0 : 1);
        }
    }

    /// <summary>vp8_pack_bitstream; returns the size.</summary>
    private int PackBitstream(byte[] dest, int start)
    {
        bool key = FrameType == KeyFrame;
        int data = start + 3;
        if (key)
        {
            var h = dest.AsSpan(data, 7);
            (h[0], h[1], h[2]) = (0x9d, 1, 0x2a);
            (h[3], h[4], h[5], h[6]) = ((byte)_oxcf.Width, (byte)(_oxcf.Width >> 8), (byte)_oxcf.Height, (byte)(_oxcf.Height >> 8));
            data += 7;
        }
        var w = new BoolWriter(dest, data);
        if (key) w.WriteLiteral(0, 2);
        WriteSegmentation(ref w);
        w.WriteBit(SimpleFilter ? 1 : 0);
        w.WriteLiteral(FilterLevel, 6);
        w.WriteLiteral(_sharpness, 3);
        w.WriteBit(1);
        bool deltas = _lfDeltaUpdate || _oxcf.ErrorResilient != 0;
        w.WriteBit(deltas ? 1 : 0);
        if (deltas)
        {
            WriteFilterDeltas(ref w, _refLfDeltas, _lastRefLfDeltas);
            WriteFilterDeltas(ref w, _modeLfDeltas, _lastModeLfDeltas);
        }
        w.WriteLiteral(_tokenPartitions, 2);
        w.WriteLiteral(BaseQIndex, 7);
        WriteDeltaQ(ref w, 0);
        WriteDeltaQ(ref w, Y2DcDeltaQ);
        WriteDeltaQ(ref w, 0);
        WriteDeltaQ(ref w, UvDeltaQ);
        WriteDeltaQ(ref w, UvDeltaQ);
        if (!key)
        {
            w.WriteBit(RefreshGolden ? 1 : 0);
            w.WriteBit(RefreshAltRef ? 1 : 0);
            if (!RefreshGolden) w.WriteLiteral(_copyToGolden, 2);
            if (!RefreshAltRef) w.WriteLiteral(_copyToAltRef, 2);
            w.WriteBit(SignBias[GoldenFrame]);
            w.WriteBit(SignBias[AltrefFrame]);
        }
        if ((_oxcf.ErrorResilient & 2) != 0) RefreshEntropyProbs = key;
        w.WriteBit(RefreshEntropyProbs ? 1 : 0);
        if (!key) w.WriteBit(RefreshLast ? 1 : 0);
        if (!RefreshEntropyProbs) _savedContext.CopyFrom(Fc);
        UpdateCoefProbs(ref w);
        w.WriteBit(1);
        if (key) WriteKeyModes(ref w);
        else WriteInterModes(ref w);
        int size = w.Finish();
        int header = size << 5 | (ShowFrame ? 16 : 0) | _version << 1 | FrameType;
        (dest[start], dest[start + 1], dest[start + 2]) = ((byte)header, (byte)(header >> 8), (byte)(header >> 16));
        data += size;

        int partitions = 1 << _tokenPartitions, sizes = data;
        data += 3 * (partitions - 1);
        for (int i = 0; i < partitions; i++)
        {
            var t = new BoolWriter(dest, data);
            for (int row = i; row < MbRows; row += partitions) PackTokens(ref t, row);
            size = t.Finish();
            data += size;
            if (i == partitions - 1) break;
            (dest[sizes], dest[sizes + 1], dest[sizes + 2]) = ((byte)size, (byte)(size >> 8), (byte)(size >> 16));
            sizes += 3;
        }
        return data - start;
    }
}

/// <summary>vp8_find_near_mvs: the vectors of the macroblocks around one, and how often each occurs.</summary>
internal sealed class Vp8CodedNeighbours
{
    public Mv Nearest, Near, Best;
    /// <summary>Index into the mode contexts for each decision of the mode.</summary>
    public readonly int[] Counts = new int[4];

    public void Find(Vp8Encoder enc, int index, int refFrame)
    {
        var modes = enc.Modes;
        Vp8ModeInfo above = modes[index - enc.ModeStride], left = modes[index - 1], corner = modes[index - enc.ModeStride - 1];
        Quad<Mv> mvs = default;
        int n = 0, c0 = 0;
        Span<int> counts = Counts;
        counts.Clear();
        int bias = enc.SignBias[refFrame];
        if (above.RefFrame != IntraFrame)
        {
            if (!above.Mv.IsZero) mvs[++n] = enc.SignBias[above.RefFrame] != bias ? -above.Mv : above.Mv;
            counts[n] += 2;
        }
        for (int i = 0; i < 2; i++)
        {
            var m = i == 0 ? left : corner;
            if (m.RefFrame == IntraFrame) continue;
            if (m.Mv.IsZero)
            {
                c0 += 2 - i;
                continue;
            }
            var mv = enc.SignBias[m.RefFrame] != bias ? -m.Mv : m.Mv;
            if (mv != mvs[n]) mvs[++n] = mv;
            counts[n] += 2 - i;
        }
        counts[0] += c0;
        // three different ones and the last like the first
        if (counts[3] != 0 && mvs[n] == mvs[1]) counts[1]++;
        counts[3] = ((above.Mode == SplitMv ? 1 : 0) + (left.Mode == SplitMv ? 1 : 0)) * 2 + (corner.Mode == SplitMv ? 1 : 0);
        if (counts[2] > counts[1])
        {
            (counts[1], counts[2]) = (counts[2], counts[1]);
            (mvs[1], mvs[2]) = (mvs[2], mvs[1]);
        }
        if (counts[1] >= counts[0]) mvs[0] = mvs[1];
        (Best, Nearest, Near) = (mvs[0], mvs[1], mvs[2]);
    }
}

/// <summary>How far a macroblock is from the edges of the picture, in eighths of a sample.</summary>
internal readonly struct Vp8Edges
{
    public readonly int Left, Right, Top, Bottom;

    public Vp8Edges(Vp8Encoder enc, int row, int col) =>
        (Left, Right, Top, Bottom) = (-(col * 128), (enc.MbCols - 1 - col) * 128, -(row * 128), (enc.MbRows - 1 - row) * 128);

    /// <summary>vp8_clamp_mv2.</summary>
    public Mv Clamp(Mv mv) => new(Math.Clamp((int)mv.Row, Top - 128, Bottom + 128), Math.Clamp((int)mv.Col, Left - 128, Right + 128));

}
