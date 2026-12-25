// Port of libvpx vp9/encoder/vp9_bitstream.c, vp9_encodemv.c and vp9_segmentation.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Buffers.Binary;
using FFmpeg.Util;
using static FFmpeg.Codec.LibVpx.Vp9Const;
using static FFmpeg.Codec.LibVpx.Vp9EncTables;

namespace FFmpeg.Codec.LibVpx;

internal sealed partial class Vp9Encoder
{
    // --- blocks ---

    /// <summary>Value and length of the codes in the trees of intra modes, interpolation filters, partitions and inter modes.</summary>
    private static ReadOnlySpan<byte> IntraModeCode => [0, 1, 6, 3, 28, 5, 30, 5, 58, 6, 59, 6, 126, 7, 127, 7, 62, 6, 2, 2];
    private static ReadOnlySpan<byte> InterpFilterCode => [0, 1, 2, 2, 3, 2];
    private static ReadOnlySpan<byte> PartitionCode => [0, 1, 2, 2, 6, 3, 7, 3];
    private static ReadOnlySpan<byte> InterModeCode => [2, 2, 6, 3, 0, 1, 7, 3];
    private static ReadOnlySpan<byte> MvJointCode => [0, 1, 2, 2, 6, 3, 7, 3];
    private static ReadOnlySpan<sbyte> SegmentTree => [2, 4, 6, 8, 10, 12, 0, -1, -2, -3, -4, -5, -6, -7];
    /// <summary>vp9_coef_con_tree: the tokens above ONE.</summary>
    private static ReadOnlySpan<sbyte> LargeTokenTree => [2, 6, -2, 4, -3, -4, 8, 10, -5, -6, 12, 14, -7, -8, -9, -10];
    /// <summary>Probabilities of the extra bits of the categories 1 to 5, five entries for each.</summary>
    private static ReadOnlySpan<byte> CategoryProbs =>
        [159, 0, 0, 0, 0, 165, 145, 0, 0, 0, 173, 148, 140, 0, 0, 176, 155, 140, 135, 0, 180, 157, 141, 134, 130];

    private static readonly (byte Value, byte Length)[] MvClassCode = CodesOf(MvClassTree, 11);

    private static (byte, byte)[] CodesOf(ReadOnlySpan<sbyte> tree, int symbols)
    {
        var codes = new (byte, byte)[symbols];
        Walk(tree, codes, 0, 0, 0);
        return codes;

        static void Walk(ReadOnlySpan<sbyte> tree, (byte, byte)[] codes, int i, int v, int len)
        {
            for (int b = 0; b < 2; b++)
            {
                int j = tree[i + b], code = 2 * v + b;
                if (j <= 0) codes[-j] = ((byte)code, (byte)(len + 1));
                else Walk(tree, codes, j, code, len + 1);
            }
        }
    }

    private static void WriteIntraMode(ref BoolWriter w, int mode, ReadOnlySpan<byte> probs) =>
        Vp9Cost.WriteTree(ref w, IntraModeTree, probs, IntraModeCode[2 * mode], IntraModeCode[2 * mode + 1]);

    private static void WriteInterMode(ref BoolWriter w, int mode, ReadOnlySpan<byte> probs)
    {
        int m = mode - NearestMv;
        Vp9Cost.WriteTree(ref w, InterModeTree, probs, InterModeCode[2 * m], InterModeCode[2 * m + 1]);
    }

    /// <summary>pack_mb_tokens; returns the position behind the block's tokens.</summary>
    private int PackTokens(ref BoolWriter writer, Token[] tokens, int t, int stop)
    {
        var w = writer;
        var probs = Cm.Fc.Coef;
        var cat6 = Cm.BitDepth == 8 ? Cat6Prob : Cat6ProbHigh12[(Cm.BitDepth == 10 ? 2 : 0)..];
        bool afterZero = false;
        for (; t < stop; t++)
        {
            var token = tokens[t];
            int v = token.Value;
            if (v == Token.EndOfBlock)
            {
                t++;
                break;
            }
            var p = new ReadOnlySpan<byte>(probs, token.Context * 3, 3);
            if (!afterZero)
            {
                bool more = v != Vp9BlockCoder.EobToken;
                w.Write(more ? 1 : 0, p[0]);
                if (!more) continue;
            }
            afterZero = v == 0;
            w.Write(v == 0 ? 0 : 1, p[1]);
            if (v == 0) continue;
            w.Write(v == 1 ? 0 : 1, p[2]);
            if (v > 1)
            {
                Vp9Cost.WriteTree(ref w, LargeTokenTree, Pareto8Full.Slice((p[2] - 1) * 8, 8), CoefEncodings[2 * v], CoefEncodings[2 * v + 1] - 3);
                if (v >= 5)
                {
                    var pb = v == Vp9BlockCoder.Category6 ? cat6 : CategoryProbs.Slice((v - 5) * 5, v - 4);
                    int bits = token.Extra >> 1;
                    for (int i = 0; i < pb.Length; i++) w.Write(bits >> (pb.Length - 1 - i) & 1, pb[i]);
                }
            }
            w.Write(token.Extra & 1, 128);
        }
        writer = w;
        return t;
    }

    private void WriteSegmentId(ref BoolWriter w, int segment)
    {
        if (Cm.Seg.Enabled && Cm.Seg.UpdateMap) Vp9Cost.WriteTree(ref w, SegmentTree, Cm.Seg.TreeProbs, segment, 3);
    }

    private bool WriteSkip(ref BoolWriter w, ModeInfo mi)
    {
        if (Cm.Seg.Active(mi.SegmentId, SegSkip)) return true;
        w.Write(mi.Skip, Cm.Fc.Skip[X.SkipContext]);
        return mi.Skip != 0;
    }

    private void WriteTxSize(ref BoolWriter w, ModeInfo mi)
    {
        int max = MaxTxsizeLookup[mi.SbType], tx = mi.TxSize;
        var probs = Cm.Fc.TxProbs(max).AsSpan(X.TxSizeContext() * max, max);
        w.Write(tx != 0, probs[0]);
        if (tx == 0 || max < Tx16x16) return;
        w.Write(tx != Tx8x8, probs[1]);
        if (tx != Tx8x8 && max == Tx32x32) w.Write(tx != Tx16x16, probs[2]);
    }

    private void WriteRefFrames(ref BoolWriter w, ModeInfo mi)
    {
        if (Cm.Seg.Active(mi.SegmentId, SegRefFrame)) return;
        bool compound = mi.HasSecondRef;
        if (Cm.ReferenceMode == ReferenceModeSelect) w.Write(compound, Cm.Fc.CompInter[X.ReferenceModeContext()]);
        if (compound)
        {
            int fix = Cm.SignBias[Cm.CompFixedRef];
            w.Write(mi.RefFrame[fix == 0 ? 1 : 0] == Cm.CompVarRef1, Cm.Fc.CompRef[X.CompRefContext()]);
            return;
        }
        w.Write(mi.RefFrame[0] != LastFrame, Cm.Fc.SingleRef[2 * X.SingleRefContext1()]);
        if (mi.RefFrame[0] != LastFrame) w.Write(mi.RefFrame[0] != GoldenFrame, Cm.Fc.SingleRef[2 * X.SingleRefContext2() + 1]);
    }

    private static void WriteMvComponent(ref BoolWriter w, int v, ReadOnlySpan<byte> p, bool useHp)
    {
        int c = MvProb.Class_(Math.Abs(v) - 1, out int offset), d = offset >> 3, fr = offset >> 1 & 3;
        w.Write(v < 0, p[MvProb.Sign]);
        var (code, length) = MvClassCode[c];
        Vp9Cost.WriteTree(ref w, MvClassTree, p[MvProb.Class..], code, length);
        if (c == 0) w.Write(d, p[MvProb.Class0]);
        else
            for (int i = 0; i < c; i++) w.Write(d >> i & 1, p[MvProb.Bits + i]);
        Vp9Cost.WriteTree(ref w, MvFpTree, c == 0 ? p.Slice(MvProb.Class0Fp + 3 * d, 3) : p.Slice(MvProb.Fp, 3), fr == 0 ? 0 : fr == 1 ? 2 : fr + 4, fr == 0 ? 1 : fr == 1 ? 2 : 3);
        if (useHp) w.Write(offset & 1, p[c == 0 ? MvProb.Class0Hp : MvProb.Hp]);
    }

    /// <summary>vp9_encode_mv.</summary>
    private void WriteMv(ref BoolWriter w, Mv mv, Mv reference)
    {
        int row = mv.Row - reference.Row, col = mv.Col - reference.Col, j = MvProb.Joint(row, col);
        bool useHp = Cm.AllowHighPrecisionMv && MvProb.UseHp(reference);
        ReadOnlySpan<byte> p = Cm.Fc.Mv;
        Vp9Cost.WriteTree(ref w, MvJointTree, p, MvJointCode[2 * j], MvJointCode[2 * j + 1]);
        if (row != 0) WriteMvComponent(ref w, row, p.Slice(MvProb.Comp, MvProb.CompSize), useHp);
        if (col != 0) WriteMvComponent(ref w, col, p.Slice(MvProb.Comp + MvProb.CompSize, MvProb.CompSize), useHp);
        if (Sf.Mv.AutoMvStepSize) MaxMvMagnitude = Math.Max(MaxMvMagnitude, Math.Max(Math.Abs((int)mv.Row), Math.Abs((int)mv.Col)) >> 3);
    }

    /// <summary>pack_inter_mode_mvs.</summary>
    private void WriteInterFrameModes(ref BoolWriter w, ModeInfo mi, ModeInfoExt ext)
    {
        var seg = Cm.Seg;
        int bsize = mi.SbType;
        if (seg.UpdateMap)
        {
            if (seg.TemporalUpdate) w.Write(mi.SegIdPredicted, seg.PredProbs[X.SegmentPredContext]);
            if (!seg.TemporalUpdate || mi.SegIdPredicted == 0) WriteSegmentId(ref w, mi.SegmentId);
        }
        bool skip = WriteSkip(ref w, mi), inter = mi.IsInter;
        if (!seg.Active(mi.SegmentId, SegRefFrame)) w.Write(inter, Cm.Fc.IntraInter[X.IntraInterContext()]);
        if (bsize >= Block8x8 && Cm.TxMode == TxModeSelect && !(inter && skip)) WriteTxSize(ref w, mi);
        int stepX = bsize < Block8x8 ? Num4x4BlocksWideLookup[bsize] : 2, stepY = bsize < Block8x8 ? Num4x4BlocksHighLookup[bsize] : 2;
        if (!inter)
        {
            if (bsize >= Block8x8) WriteIntraMode(ref w, mi.Mode, Cm.Fc.YMode.AsSpan(SizeGroupLookup[bsize] * 9, 9));
            else
                for (int y = 0; y < 2; y += stepY)
                    for (int x = 0; x < 2; x += stepX) WriteIntraMode(ref w, mi.Bmi[y * 2 + x].Mode, Cm.Fc.YMode.AsSpan(0, 9));
            WriteIntraMode(ref w, mi.UvMode, Cm.Fc.UvMode.AsSpan(mi.Mode * 9, 9));
            return;
        }
        var probs = Cm.Fc.InterMode.AsSpan(ext.ModeContext[mi.RefFrame[0]] * 3, 3);
        int refs = mi.HasSecondRef ? 2 : 1;
        WriteRefFrames(ref w, mi);
        if (bsize >= Block8x8 && !seg.Active(mi.SegmentId, SegSkip)) WriteInterMode(ref w, mi.Mode, probs);
        if (Cm.InterpFilter == Switchable)
        {
            int f = mi.InterpFilter;
            Vp9Cost.WriteTree(ref w, SwitchableInterpTree, Cm.Fc.SwitchableInterp.AsSpan(X.InterpFilterContext() * 2, 2), InterpFilterCode[2 * f], InterpFilterCode[2 * f + 1]);
            InterpFilterSelected[f]++;
        }
        if (bsize < Block8x8)
        {
            for (int y = 0; y < 2; y += stepY)
                for (int x = 0; x < 2; x += stepX)
                {
                    ref var b = ref mi.Bmi[y * 2 + x];
                    WriteInterMode(ref w, b.Mode, probs);
                    if (b.Mode != NewMv) continue;
                    for (int r = 0; r < refs; r++) WriteMv(ref w, b.Mv[r], ext.RefMvs[mi.RefFrame[r]][0]);
                }
        }
        else if (mi.Mode == NewMv)
            for (int r = 0; r < refs; r++) WriteMv(ref w, mi.Mv[r], ext.RefMvs[mi.RefFrame[r]][0]);
    }

    /// <summary>write_mb_modes_kf.</summary>
    private void WriteIntraFrameModes(ref BoolWriter w, ModeInfo mi)
    {
        if (Cm.Seg.UpdateMap) WriteSegmentId(ref w, mi.SegmentId);
        WriteSkip(ref w, mi);
        int bsize = mi.SbType;
        if (bsize >= Block8x8 && Cm.TxMode == TxModeSelect) WriteTxSize(ref w, mi);
        if (bsize >= Block8x8) WriteIntraMode(ref w, mi.Mode, X.KfYModeProbs(mi, 0));
        else
            for (int y = 0; y < 2; y += Num4x4BlocksHighLookup[bsize])
                for (int x = 0; x < 2; x += Num4x4BlocksWideLookup[bsize]) WriteIntraMode(ref w, mi.Bmi[y * 2 + x].Mode, X.KfYModeProbs(mi, y * 2 + x));
        WriteIntraMode(ref w, mi.UvMode, KfUvModeProb.Slice(mi.Mode * 9, 9));
    }

    private int WriteBlock(ref BoolWriter w, Token[] tokens, int t, int stop, int miRow, int miCol)
    {
        X.GridPos = X.GridIndex(miRow, miCol);
        var mi = Cm.MiGrid[X.GridPos]!;
        X.Mi = mi;
        X.SetMiRowCol(miRow, Num8x8BlocksHighLookup[mi.SbType], miCol, Num8x8BlocksWideLookup[mi.SbType]);
        if (VTrace.On) VTrace.W($"b {miRow} {miCol} bs{mi.SbType} m{mi.Mode} uv{mi.UvMode} tx{mi.TxSize} s{mi.Skip} r{mi.RefFrame[0]},{mi.RefFrame[1]} mv{mi.Mv[0].Row},{mi.Mv[0].Col} {(mi.RefFrame[1] > 0 ? mi.Mv[1].Row : 0)},{(mi.RefFrame[1] > 0 ? mi.Mv[1].Col : 0)} f{mi.InterpFilter} seg{mi.SegmentId} [{(mi.SbType < 3 ? mi.Bmi[0].Mode : 0)} {(mi.SbType < 3 ? mi.Bmi[1].Mode : 0)} {(mi.SbType < 3 ? mi.Bmi[2].Mode : 0)} {(mi.SbType < 3 ? mi.Bmi[3].Mode : 0)}] tok0"); // VTRACE
        if (Cm.IntraOnlyFrame) WriteIntraFrameModes(ref w, mi);
        else WriteInterFrameModes(ref w, mi, MiExtBase[miRow * Cm.MiCols + miCol]);
        return PackTokens(ref w, tokens, t, stop);
    }

    private int WriteSuperblock(ref BoolWriter w, Token[] tokens, int t, int stop, int miRow, int miCol, int bsize)
    {
        if (miRow >= Cm.MiRows || miCol >= Cm.MiCols) return t;
        int bsl = BWidthLog2Lookup[bsize], bs = (1 << bsl) / 4;
        int partition = (int)PartitionLookup[bsl * 13 + Cm.MiGrid[X.GridIndex(miRow, miCol)]!.SbType], subsize = SubsizeLookup[partition * 13 + bsize];
        bool hasRows = miRow + bs < Cm.MiRows, hasCols = miCol + bs < Cm.MiCols;
        var probs = X.PartitionProbs(X.PartitionContext(miRow, miCol, bsize));
        if (hasRows && hasCols) Vp9Cost.WriteTree(ref w, Vp9EncTables.PartitionTree, probs, PartitionCode[2 * partition], PartitionCode[2 * partition + 1]);
        else if (hasCols) w.Write(partition == PartitionSplit, probs[1]);
        else if (hasRows) w.Write(partition == PartitionSplit, probs[2]);
        if (subsize < Block8x8 || partition == PartitionNone) t = WriteBlock(ref w, tokens, t, stop, miRow, miCol);
        else if (partition == PartitionHorz)
        {
            t = WriteBlock(ref w, tokens, t, stop, miRow, miCol);
            if (hasRows) t = WriteBlock(ref w, tokens, t, stop, miRow + bs, miCol);
        }
        else if (partition == PartitionVert)
        {
            t = WriteBlock(ref w, tokens, t, stop, miRow, miCol);
            if (hasCols) t = WriteBlock(ref w, tokens, t, stop, miRow, miCol + bs);
        }
        else
        {
            t = WriteSuperblock(ref w, tokens, t, stop, miRow, miCol, subsize);
            t = WriteSuperblock(ref w, tokens, t, stop, miRow, miCol + bs, subsize);
            t = WriteSuperblock(ref w, tokens, t, stop, miRow + bs, miCol, subsize);
            t = WriteSuperblock(ref w, tokens, t, stop, miRow + bs, miCol + bs, subsize);
        }
        if (bsize == Block8x8 || partition != PartitionSplit) X.UpdatePartitionContext(miRow, miCol, subsize, bsize);
        return t;
    }

    /// <summary>write_modes.</summary>
    private void WriteTile(ref BoolWriter w, Vp9TileData data)
    {
        X.Tile = data.Tile;
        X.Grid = Cm.MiGrid;
        for (int miRow = data.Tile.MiRowStart, row = 0; miRow < data.Tile.MiRowEnd; miRow += 8, row++)
        {
            var (t, count) = data.TokenRows[row];
            int stop = t + count;
            Array.Clear(X.LeftSegContext);
            for (int miCol = data.Tile.MiColStart; miCol < data.Tile.MiColEnd; miCol += 8) t = WriteSuperblock(ref w, data.Tokens, t, stop, miRow, miCol, Block64x64);
        }
    }

    // --- compressed header ---

    /// <summary>Counts of the decisions at each of the 11 nodes of the coefficient tree, for all contexts of a transform size.</summary>
    private readonly uint[] _coefBranch = new uint[Vp9FrameCounts.CoefTx * 22];
    private readonly byte[] _newCoefProbs = new byte[Vp9FrameCounts.CoefTx * 3];

    /// <summary>build_tree_distribution.</summary>
    private void BuildTreeDistribution(int tx)
    {
        for (int i = 0; i < Vp9FrameCounts.CoefTx; i++)
        {
            if (i % 36 is >= 3 and < 6) continue;
            var b = _coefBranch.AsSpan(i * 22, 22);
            int c = tx * Vp9FrameCounts.CoefTx + i;
            Vp9Cost.BranchCounts(CoefTree, b, X.CoefCounts.AsSpan(c * Vp9BlockCoder.EntropyTokens, Vp9BlockCoder.EntropyTokens));
            b[1] = Cm.Counts.EobBranch[c] - b[0];
            for (int m = 0; m < 3; m++) _newCoefProbs[3 * i + m] = (byte)Vp9Prob.Binary(b[2 * m], b[2 * m + 1]);
        }
    }

    private long SearchCoefUpdate(int i, int node, int oldP, ref int newP)
    {
        var b = _coefBranch.AsSpan(i * 22, 22);
        return node == 2 ? Vp9Cost.SearchModelUpdate(b, oldP, ref newP, Sf.CoeffProbAppxStep) : Vp9Cost.SearchUpdate(b[2 * node], b[2 * node + 1], oldP, ref newP);
    }

    /// <summary>update_coef_probs_common.</summary>
    private void UpdateCoefProbs(ref BoolWriter w, int tx)
    {
        const int updateProb = 252;
        var old = Cm.Fc.Coef.AsSpan(tx * Vp9FrameContext.CoefTx, Vp9FrameContext.CoefTx);
        if (VTrace.On) for (int i = 0; i < Vp9FrameCounts.CoefTx; i++) if (!(i % 36 is >= 3 and < 6)) VTrace.W($"cp tx{tx} {i} fast{(Sf.FastCoefUpdates ? 1 : 0)} new{_newCoefProbs[3 * i]},{_newCoefProbs[3 * i + 1]},{_newCoefProbs[3 * i + 2]} old{old[3 * i]},{old[3 * i + 1]},{old[3 * i + 2]} ct {_coefBranch[22 * i]} {_coefBranch[22 * i + 1]} {_coefBranch[22 * i + 2]} {_coefBranch[22 * i + 3]} {_coefBranch[22 * i + 4]} {_coefBranch[22 * i + 5]}"); // VTRACE
        if (!Sf.FastCoefUpdates)
        {
            long savings = 0;
            int zero = Vp9Cost.Zero(updateProb);
            bool any = false;
            for (int i = 0; i < Vp9FrameCounts.CoefTx; i++)
            {
                if (i % 36 is >= 3 and < 6) continue;
                for (int t = 0; t < 3; t++)
                {
                    int newP = _newCoefProbs[3 * i + t], oldP = old[3 * i + t];
                    long s = SearchCoefUpdate(i, t, oldP, ref newP);
                    bool u = s > 0 && newP != oldP;
                    savings += u ? s - zero : -zero;
                    any |= u;
                }
            }
            if (!any || savings < 0)
            {
                w.WriteBit(0);
                return;
            }
            w.WriteBit(1);
        }
        int before = 0;
        bool started = !Sf.FastCoefUpdates;
        for (int i = 0; i < Vp9FrameCounts.CoefTx; i++)
        {
            if (i % 36 is >= 3 and < 6) continue;
            for (int t = 0; t < 3; t++)
            {
                ref byte oldP = ref old[3 * i + t];
                int newP = _newCoefProbs[3 * i + t];
                bool u = SearchCoefUpdate(i, t, oldP, ref newP) > 0 && newP != oldP;
                if (!started)
                {
                    if (!u)
                    {
                        before++;
                        continue;
                    }
                    started = true;
                    w.WriteBit(1);
                    for (int v = 0; v < before; v++) w.Write(0, updateProb);
                }
                w.Write(u, updateProb);
                if (!u) continue;
                Vp9Cost.WriteDiffUpdate(ref w, newP, oldP);
                oldP = (byte)newP;
            }
        }
        if (!started) w.WriteBit(0);
    }

    /// <summary>encode_txfm_probs.</summary>
    private void WriteTxProbs(ref BoolWriter w)
    {
        w.WriteLiteral(Math.Min(Cm.TxMode, Allow32x32), 2);
        if (Cm.TxMode >= Allow32x32) w.WriteBit(Cm.TxMode == TxModeSelect ? 1 : 0);
        if (Cm.TxMode != TxModeSelect) return;
        var (k, fc) = (Cm.Counts, Cm.Fc);
        for (int i = 0; i < 2; i++) Vp9Cost.UpdateProb(ref w, ref fc.Tx8[i], k.Tx8[2 * i], k.Tx8[2 * i + 1]);
        for (int i = 0; i < 2; i++)
        {
            uint a = k.Tx16[3 * i], b = k.Tx16[3 * i + 1], c = k.Tx16[3 * i + 2];
            Vp9Cost.UpdateProb(ref w, ref fc.Tx16[2 * i], a, b + c);
            Vp9Cost.UpdateProb(ref w, ref fc.Tx16[2 * i + 1], b, c);
        }
        for (int i = 0; i < 2; i++)
        {
            uint a = k.Tx32[4 * i], b = k.Tx32[4 * i + 1], c = k.Tx32[4 * i + 2], d = k.Tx32[4 * i + 3];
            Vp9Cost.UpdateProb(ref w, ref fc.Tx32[3 * i], a, b + c + d);
            Vp9Cost.UpdateProb(ref w, ref fc.Tx32[3 * i + 1], b, c + d);
            Vp9Cost.UpdateProb(ref w, ref fc.Tx32[3 * i + 2], c, d);
        }
    }

    private static void UpdateMvProb(ref BoolWriter w, ref byte prob, uint c0, uint c1)
    {
        const int updateProb = 252;
        int p = Vp9Prob.Binary(c0, c1) | 1;
        bool update = Vp9Cost.Branch(c0, c1, prob) + Vp9Cost.Zero(updateProb) > Vp9Cost.Branch(c0, c1, p) + Vp9Cost.One(updateProb) + (7 << Vp9Cost.Shift);
        w.Write(update, updateProb);
        if (!update) return;
        prob = (byte)p;
        w.WriteLiteral(p >> 1, 7);
    }

    private static void UpdateMvTree(ref BoolWriter w, ReadOnlySpan<sbyte> tree, Span<byte> probs, ReadOnlySpan<uint> counts, int symbols)
    {
        Span<uint> branch = stackalloc uint[2 * symbols];
        Vp9Cost.BranchCounts(tree, branch, counts);
        for (int i = 0; i < symbols - 1; i++) UpdateMvProb(ref w, ref probs[i], branch[2 * i], branch[2 * i + 1]);
    }

    /// <summary>vp9_write_nmv_probs.</summary>
    private void WriteMvProbs(ref BoolWriter w)
    {
        var (probs, counts) = (Cm.Fc.Mv, Cm.Counts.Mv);
        UpdateMvTree(ref w, MvJointTree, probs, counts, 4);
        for (int i = 0; i < 2; i++)
        {
            var p = probs.AsSpan(MvProb.Comp + i * MvProb.CompSize, MvProb.CompSize);
            var c = counts.AsSpan(MvProb.CComp + i * MvProb.CCompSize, MvProb.CCompSize);
            UpdateMvProb(ref w, ref p[MvProb.Sign], c[MvProb.CSign], c[MvProb.CSign + 1]);
            UpdateMvTree(ref w, MvClassTree, p[MvProb.Class..], c[MvProb.CClass..], MvProb.Classes);
            UpdateMvProb(ref w, ref p[MvProb.Class0], c[MvProb.CClass0], c[MvProb.CClass0 + 1]);
            for (int j = 0; j < MvProb.OffsetBits; j++) UpdateMvProb(ref w, ref p[MvProb.Bits + j], c[MvProb.CBits + 2 * j], c[MvProb.CBits + 2 * j + 1]);
        }
        for (int i = 0; i < 2; i++)
        {
            var p = probs.AsSpan(MvProb.Comp + i * MvProb.CompSize, MvProb.CompSize);
            var c = counts.AsSpan(MvProb.CComp + i * MvProb.CCompSize, MvProb.CCompSize);
            for (int j = 0; j < 2; j++) UpdateMvTree(ref w, MvFpTree, p[(MvProb.Class0Fp + 3 * j)..], c[(MvProb.CClass0Fp + 4 * j)..], 4);
            UpdateMvTree(ref w, MvFpTree, p[MvProb.Fp..], c[MvProb.CFp..], 4);
        }
        if (!Cm.AllowHighPrecisionMv) return;
        for (int i = 0; i < 2; i++)
        {
            var p = probs.AsSpan(MvProb.Comp + i * MvProb.CompSize, MvProb.CompSize);
            var c = counts.AsSpan(MvProb.CComp + i * MvProb.CCompSize, MvProb.CCompSize);
            UpdateMvProb(ref w, ref p[MvProb.Class0Hp], c[MvProb.CClass0Hp], c[MvProb.CClass0Hp + 1]);
            UpdateMvProb(ref w, ref p[MvProb.Hp], c[MvProb.CHp], c[MvProb.CHp + 1]);
        }
    }

    /// <summary>write_compressed_header.</summary>
    private int WriteCompressedHeader(byte[] data, int start)
    {
        var w = new BoolWriter(data, start);
        w.WriteBit(0);
        var (fc, k) = (Cm.Fc, Cm.Counts);
        if (X.Lossless) Cm.TxMode = Only4x4;
        else WriteTxProbs(ref w);
        int maxTx = TxModeToBiggestTxSize[Cm.TxMode];
        for (int tx = 0; tx <= maxTx; tx++)
        {
            if (k.TxTotals[tx] <= 20 || (tx >= Tx16x16 && Sf.TxSizeSearchMethod == Vp9SpeedFeatures.UseTx8x8)) w.WriteBit(0);
            else
            {
                BuildTreeDistribution(tx);
                UpdateCoefProbs(ref w, tx);
            }
        }
        Vp9Cost.UpdateBinary(ref w, fc.Skip, k.Skip);
        if (!Cm.IntraOnlyFrame)
        {
            Vp9Cost.UpdateTrees(ref w, InterModeTree, 4, fc.InterMode, k.InterMode);
            if (Cm.InterpFilter == Switchable) Vp9Cost.UpdateTrees(ref w, SwitchableInterpTree, 3, fc.SwitchableInterp, k.SwitchableInterp);
            Vp9Cost.UpdateBinary(ref w, fc.IntraInter, k.IntraInter);
            if (AllowCompInterInter)
            {
                w.WriteBit(Cm.ReferenceMode != SingleReference ? 1 : 0);
                if (Cm.ReferenceMode != SingleReference)
                {
                    w.WriteBit(Cm.ReferenceMode == ReferenceModeSelect ? 1 : 0);
                    if (Cm.ReferenceMode == ReferenceModeSelect) Vp9Cost.UpdateBinary(ref w, fc.CompInter, k.CompInter);
                }
            }
            if (Cm.ReferenceMode != CompoundReference) Vp9Cost.UpdateBinary(ref w, fc.SingleRef, k.SingleRef);
            if (Cm.ReferenceMode != SingleReference) Vp9Cost.UpdateBinary(ref w, fc.CompRef, k.CompRef);
            Vp9Cost.UpdateTrees(ref w, IntraModeTree, 10, fc.YMode, k.YMode);
            Vp9Cost.UpdateTrees(ref w, Vp9EncTables.PartitionTree, 4, fc.Partition, k.Partition);
            WriteMvProbs(ref w);
        }
        return w.FinishVp9();
    }

    // --- uncompressed header ---

    private void WriteLoopFilter(ref RawBitWriter w)
    {
        var lf = Cm.Lf;
        w.Literal(lf.FilterLevel, 6);
        w.Literal(lf.SharpnessLevel, 3);
        w.Bit(lf.DeltaEnabled);
        if (!lf.DeltaEnabled) return;
        w.Bit(lf.DeltaUpdate);
        if (!lf.DeltaUpdate) return;
        Deltas(ref w, lf.RefDeltas, lf.LastRefDeltas);
        Deltas(ref w, lf.ModeDeltas, lf.LastModeDeltas);

        static void Deltas(ref RawBitWriter w, sbyte[] deltas, sbyte[] last)
        {
            for (int i = 0; i < deltas.Length; i++)
            {
                w.Bit(deltas[i] != last[i]);
                if (deltas[i] == last[i]) continue;
                last[i] = deltas[i];
                w.SignedLiteral(deltas[i], 6);
            }
        }
    }

    private static void WriteDeltaQ(ref RawBitWriter w, int delta)
    {
        w.Bit(delta != 0);
        if (delta != 0) w.SignedLiteral(delta, 4);
    }

    private void WriteSegmentation(ref RawBitWriter w)
    {
        var seg = Cm.Seg;
        w.Bit(seg.Enabled);
        if (!seg.Enabled) return;
        w.Bit(seg.UpdateMap);
        if (seg.UpdateMap)
        {
            ChooseSegmentMapCoding();
            foreach (byte p in seg.TreeProbs) Probability(ref w, p);
            w.Bit(seg.TemporalUpdate);
            if (seg.TemporalUpdate)
                foreach (byte p in seg.PredProbs) Probability(ref w, p);
        }
        w.Bit(seg.UpdateData);
        if (!seg.UpdateData) return;
        w.Bit(seg.AbsDelta);
        ReadOnlySpan<byte> bits = [8, 6, 2, 0];
        for (int i = 0; i < MaxSegments; i++)
            for (int j = 0; j < 4; j++)
            {
                bool active = seg.Active(i, j);
                w.Bit(active);
                if (!active) continue;
                if (j < 2) w.SignedLiteral(seg.Get(i, j), bits[j]);
                else w.Literal(seg.Get(i, j), bits[j]);
            }

        static void Probability(ref RawBitWriter w, byte p)
        {
            w.Bit(p != 255);
            if (p != 255) w.Literal(p, 8);
        }
    }

    private void WriteColourConfig(ref RawBitWriter w)
    {
        if (Cm.Profile >= 2) w.Bit(Cm.BitDepth != 10);
        w.Literal(Cm.ColorSpace, 3);
        bool odd = (Cm.Profile & 1) != 0;
        if (Cm.ColorSpace != Vp9EncoderConfig.ColorSpaceSrgb)
        {
            w.Bit(Cm.ColorRange);
            if (!odd) return;
            w.Bit(Cm.SubX);
            w.Bit(Cm.SubY);
        }
        w.Bit(0);
    }

    private void WriteRenderSize(ref RawBitWriter w)
    {
        bool scaled = Cm.Width != Cm.RenderWidth || Cm.Height != Cm.RenderHeight;
        w.Bit(scaled);
        if (!scaled) return;
        w.Literal(Cm.RenderWidth - 1, 16);
        w.Literal(Cm.RenderHeight - 1, 16);
    }

    private void WriteFrameSize(ref RawBitWriter w)
    {
        w.Literal(Cm.Width - 1, 16);
        w.Literal(Cm.Height - 1, 16);
        WriteRenderSize(ref w);
    }

    /// <summary>fix_interp_filter: a frame in which all blocks use one filter says so in its header.</summary>
    private void FixInterpFilter()
    {
        if (Cm.InterpFilter != Switchable) return;
        int used = 0, last = 0;
        for (int i = 2; i >= 0; i--)
        {
            uint n = 0;
            for (int j = 0; j < 4; j++) n += Cm.Counts.SwitchableInterp[j * 3 + i];
            if (n == 0) continue;
            used++;
            last = i;
        }
        if (used == 1) Cm.InterpFilter = last;
    }

    /// <summary>write_uncompressed_header.</summary>
    private void WriteUncompressedHeader(ref RawBitWriter w)
    {
        w.Literal(2, 2);
        w.Bit(Cm.Profile & 1);
        w.Bit(Cm.Profile >> 1);
        if (Cm.Profile == 3) w.Bit(0);
        w.Bit(Cm.ShowExistingFrame);
        if (Cm.ShowExistingFrame)
        {
            w.Literal(AltFbIdx, 3);
            return;
        }
        w.Bit(Cm.FrameType);
        w.Bit(Cm.ShowFrame);
        w.Bit(Cm.ErrorResilient);
        if (Cm.FrameType == KeyFrame)
        {
            w.Literal(0x498342, 24);
            WriteColourConfig(ref w);
            WriteFrameSize(ref w);
        }
        else
        {
            if (!Cm.ShowFrame) w.Bit(Cm.IntraOnly);
            if (!Cm.ErrorResilient) w.Literal(Cm.ResetFrameContext, 2);
            if (Cm.IntraOnly)
            {
                w.Literal(0x498342, 24);
                if (Cm.Profile > 0) WriteColourConfig(ref w);
                w.Literal(GetRefreshMask(), 8);
                WriteFrameSize(ref w);
            }
            else
            {
                w.Literal(GetRefreshMask(), 8);
                for (int r = LastFrame; r <= AltrefFrame; r++)
                {
                    w.Literal(RefFrameMapIndex(r), 3);
                    w.Bit(Cm.SignBias[r]);
                }
                WriteFrameSizeWithRefs(ref w);
                w.Bit(Cm.AllowHighPrecisionMv);
                FixInterpFilter();
                w.Bit(Cm.InterpFilter == Switchable);
                if (Cm.InterpFilter != Switchable) w.Literal(Cm.InterpFilter switch { EightTap => 1, EightTapSmooth => 0, var f => f }, 2);
            }
        }
        if (!Cm.ErrorResilient)
        {
            w.Bit(Cm.RefreshFrameContext);
            w.Bit(Cm.FrameParallel);
        }
        w.Literal(Cm.FrameContextIdx, 2);
        WriteLoopFilter(ref w);
        w.Literal(Cm.BaseQIndex, 8);
        WriteDeltaQ(ref w, Cm.YDcDeltaQ);
        WriteDeltaQ(ref w, Cm.UvDcDeltaQ);
        WriteDeltaQ(ref w, Cm.UvAcDeltaQ);
        WriteSegmentation(ref w);
        var (min, max) = Cm.TileColumnBits();
        for (int i = min; i < Cm.Log2TileCols; i++) w.Bit(1);
        if (Cm.Log2TileCols < max) w.Bit(0);
        w.Bit(Cm.Log2TileRows != 0);
        if (Cm.Log2TileRows != 0) w.Bit(Cm.Log2TileRows != 1);
    }

    /// <summary>write_frame_size_with_refs: all frames have one size, but temporal layers at constant bit rate always write it.</summary>
    private void WriteFrameSizeWithRefs(ref RawBitWriter w)
    {
        bool found = false;
        for (int r = LastFrame; r <= AltrefFrame && !found; r++)
        {
            found = !(UseSvc && Svc.NumberTemporalLayers > 1 && Oxcf.RcMode == RateControlMode.Cbr) && RefFrameBufIndex(r) >= 0;
            w.Bit(found);
        }
        if (!found)
        {
            w.Literal(Cm.Width - 1, 16);
            w.Literal(Cm.Height - 1, 16);
        }
        WriteRenderSize(ref w);
    }

    /// <summary>vp9_get_refresh_mask: the slots the decoder stores this frame in.</summary>
    private int GetRefreshMask()
    {
        static int Slot(bool refresh, int index) => refresh ? 1 << index : 0;
        if (PreserveExistingGolden()) return Slot(RefreshLastFrame, LstFbIdx) | Slot(RefreshGoldenFrame, AltFbIdx);
        int arf = AltFbIdx;
        var gf = TwoPass.GfGroup;
        if (MultiLayerArf)
            for (arf = 0; arf < Vp9Common.RefFrames; arf++)
                if (arf != AltFbIdx && arf != LstFbIdx && arf != GldFbIdx && !gf.ArfIndexStack.AsSpan(0, gf.StackSize).Contains(arf)) break;
        gf.TopArfIdx = arf;
        return Slot(RefreshLastFrame, LstFbIdx) | Slot(RefreshGoldenFrame, GldFbIdx) | Slot(RefreshAltRefFrame, arf);
    }

    // --- the segment map ---

    private struct SegmentCounts
    {
        public Eight<int> Plain, Unpredicted;
        public Eight<int> Predictor;
    }

    private static void SegmentTreeProbs(ReadOnlySpan<int> c, Span<byte> probs)
    {
        uint c01 = (uint)(c[0] + c[1]), c23 = (uint)(c[2] + c[3]), c45 = (uint)(c[4] + c[5]), c67 = (uint)(c[6] + c[7]);
        probs[0] = (byte)Vp9Prob.Binary(c01 + c23, c45 + c67);
        probs[1] = (byte)Vp9Prob.Binary(c01, c23);
        probs[2] = (byte)Vp9Prob.Binary(c45, c67);
        for (int i = 0; i < 4; i++) probs[3 + i] = (byte)Vp9Prob.Binary((uint)c[2 * i], (uint)c[2 * i + 1]);
    }

    private static int SegmentMapCost(ReadOnlySpan<int> c, ReadOnlySpan<byte> probs)
    {
        static int Cost(int a, int b, int p) => a + b > 0 ? a * Vp9Cost.Zero(p) + b * Vp9Cost.One(p) : 0;
        int c01 = c[0] + c[1], c23 = c[2] + c[3], c45 = c[4] + c[5], c67 = c[6] + c[7];
        return Cost(c01 + c23, c45 + c67, probs[0]) + Cost(c01, c23, probs[1]) + Cost(c45, c67, probs[2])
            + Cost(c[0], c[1], probs[3]) + Cost(c[2], c[3], probs[4]) + Cost(c[4], c[5], probs[5]) + Cost(c[6], c[7], probs[6]);
    }

    private void CountSegment(ref SegmentCounts k, int bw, int bh, int miRow, int miCol)
    {
        if (miRow >= Cm.MiRows || miCol >= Cm.MiCols) return;
        X.GridPos = X.GridIndex(miRow, miCol);
        var mi = X.Mi = Cm.MiGrid[X.GridPos]!;
        X.SetMiRowCol(miRow, bh, miCol, bw);
        k.Plain[mi.SegmentId]++;
        if (Cm.FrameType == KeyFrame) return;
        int flag = X.GetSegmentId(Cm.LastSegMap, mi.SbType, miRow, miCol) == mi.SegmentId ? 1 : 0, context = X.SegmentPredContext;
        mi.SegIdPredicted = flag;
        k.Predictor[2 * context + flag]++;
        if (flag == 0) k.Unpredicted[mi.SegmentId]++;
    }

    private void CountSegments(ref SegmentCounts k, int miRow, int miCol, int bsize)
    {
        if (miRow >= Cm.MiRows || miCol >= Cm.MiCols) return;
        int type = Cm.MiGrid[X.GridIndex(miRow, miCol)]!.SbType, bs = Num8x8BlocksWideLookup[bsize], hbs = bs / 2;
        int bw = Num8x8BlocksWideLookup[type], bh = Num8x8BlocksHighLookup[type];
        if (bw == bs && bh == bs) CountSegment(ref k, bs, bs, miRow, miCol);
        else if (bw == bs)
        {
            CountSegment(ref k, bs, hbs, miRow, miCol);
            CountSegment(ref k, bs, hbs, miRow + hbs, miCol);
        }
        else if (bh == bs)
        {
            CountSegment(ref k, hbs, bs, miRow, miCol);
            CountSegment(ref k, hbs, bs, miRow, miCol + hbs);
        }
        else
            for (int n = 0; n < 4; n++) CountSegments(ref k, miRow + hbs * (n >> 1), miCol + hbs * (n & 1), bsize - 3);
    }

    /// <summary>vp9_choose_segmap_coding_method: whether to predict the map from the last frame's.</summary>
    private void ChooseSegmentMapCoding()
    {
        var seg = Cm.Seg;
        SegmentCounts k = default;
        Array.Fill(seg.TreeProbs, (byte)255);
        Array.Fill(seg.PredProbs, (byte)255);
        X.Grid = Cm.MiGrid;
        for (int col = 0; col < 1 << Cm.Log2TileCols; col++)
        {
            X.Tile = Cm.Tile(0, col);
            for (int miRow = 0; miRow < Cm.MiRows; miRow += 8)
                for (int miCol = X.Tile.MiColStart; miCol < X.Tile.MiColEnd; miCol += 8) CountSegments(ref k, miRow, miCol, Block64x64);
        }
        Span<byte> plain = stackalloc byte[7], temporal = stackalloc byte[7], pred = stackalloc byte[3];
        SegmentTreeProbs(k.Plain, plain);
        int plainCost = SegmentMapCost(k.Plain, plain), temporalCost = int.MaxValue;
        if (!Cm.IntraOnlyFrame)
        {
            SegmentTreeProbs(k.Unpredicted, temporal);
            temporalCost = SegmentMapCost(k.Unpredicted, temporal);
            for (int i = 0; i < 3; i++)
            {
                int c0 = k.Predictor[2 * i], c1 = k.Predictor[2 * i + 1];
                pred[i] = (byte)Vp9Prob.Binary((uint)c0, (uint)c1);
                temporalCost += c0 * Vp9Cost.Zero(pred[i]) + c1 * Vp9Cost.One(pred[i]);
            }
        }
        seg.TemporalUpdate = temporalCost < plainCost;
        (seg.TemporalUpdate ? temporal : plain).CopyTo(seg.TreeProbs);
        if (seg.TemporalUpdate) pred.CopyTo(seg.PredProbs);
    }

    // --- frames ---

    /// <summary>vp9_pack_bitstream; returns the size.</summary>
    private int PackBitstream(byte[] data, int start)
    {
        var w = new RawBitWriter(data, start);
        if (VTrace.On) // VTRACE
        { // VTRACE
            var cm = Cm; var n = cm.NewFrame; // VTRACE
            uint P(VpxFrame f, int i) => VTrace.Sum(f.Data, f.Plane(i).Off, f.Plane(i).Stride, f.CropWidth(i), f.CropHeight(i), f.High); // VTRACE
            VTrace.W($"frame {cm.CurrentVideoFrame} type{cm.FrameType} show{(cm.ShowFrame ? 1 : 0)} q{cm.BaseQIndex} lf{cm.Lf.FilterLevel} sh{0} txm{cm.TxMode} if{cm.InterpFilter} refm{(int)cm.ReferenceMode} rdm{Rd.RdMult} tgt{Rc.ThisFrameTarget} src{P(Source!, 0):x8} rec{P(n, 0):x8},{P(n, 1):x8},{P(n, 2):x8}"); // VTRACE
        } // VTRACE
        WriteUncompressedHeader(ref w);
        if (Cm.ShowExistingFrame) return w.Bytes;
        var sizeField = w;
        w.Literal(0, 16);
        int pos = start + w.Bytes, size = WriteCompressedHeader(data, pos);
        if (size > ushort.MaxValue) throw new FFmpegException(ErrorCode.Bug, "compressed_hdr_size > 16 bits");
        sizeField.Literal(size, 16);
        pos += size;
        Array.Clear(Cm.AboveSegContext);
        for (int i = 0, tiles = 1 << (Cm.Log2TileCols + Cm.Log2TileRows); i < tiles; i++)
        {
            int body = i < tiles - 1 ? pos + 4 : pos;
            var tile = new BoolWriter(data, body);
            tile.WriteBit(0);
            WriteTile(ref tile, TileData[i]);
            size = tile.FinishVp9();
            if (i < tiles - 1) BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(pos), size);
            pos = body + size;
        }
        return pos - start;
    }
}
