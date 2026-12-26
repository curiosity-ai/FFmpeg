// Port of libvpx vp9/encoder/vp9_block.h, vp9/common/vp9_blockd.{c,h}, vp9_pred_common.{c,h} and vp9_mvref_common.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using static SharpFF.Codec.LibVpx.Vp9Const;
using static SharpFF.Codec.LibVpx.Vp9EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>macroblock_plane and macroblockd_plane.</summary>
internal sealed class Vp9Plane
{
    /// <summary>The residual, with room behind it for reads of whole vectors.</summary>
    public readonly short[] SrcDiff = new short[64 * 64 + 16];
    /// <summary>
    /// The coefficients and end positions of all mode contexts. One array for each, because the header of an array of a context that was not used for a while is not in
    /// the cache, and its length is needed for every access.
    /// </summary>
    public int[] Store = [];
    public ushort[] EobStore = [];
    /// <summary>Coefficients of the block, 16 per 4x4 unit; they belong to the mode context the block is coded with.</summary>
    public int CoeffAt, QCoeffAt, DQCoeffAt, EobsAt;
    public Buf2D Src, Dst;
    public Pair<Buf2D> Pre;
    public int SubX, SubY;
    public Vp9Quantizer Q = null!;
    public long QuantThreshDc, QuantThreshAc;
    public byte[] AboveBase = [];
    public readonly byte[] LeftBase = new byte[16 + 16];
    public int AboveOff, LeftOff;

    public Span<byte> Above => AboveBase.AsSpan(AboveOff);
    public Span<byte> Left => LeftBase.AsSpan(LeftOff);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public Span<int> Coeff(int at, int n) => new(Store, CoeffAt + at, n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public Span<int> QCoeff(int at, int n) => new(Store, QCoeffAt + at, n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public Span<int> DQCoeff(int at, int n) => new(Store, DQCoeffAt + at, n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public ref ushort Eob(int block) => ref EobStore[EobsAt + block];

    /// <summary>Codes into the buffers of a mode context.</summary>
    public void Use(in ModeContext.Buffers b)
    {
        CoeffAt = 3 * 16 * b.First;
        QCoeffAt = CoeffAt + 16 * b.Units;
        DQCoeffAt = QCoeffAt + 16 * b.Units;
        EobsAt = b.First;
    }

    /// <summary>get_plane_block_size.</summary>
    public int BlockSize(int bsize) => SsSizeLookup[(bsize * 2 + SubX) * 2 + SubY];
    /// <summary>get_uv_tx_size.</summary>
    public int UvTxSize(ModeInfo mi) => UvTxsizeLookup[((mi.SbType * 4 + mi.TxSize) * 2 + SubX) * 2 + SubY];
}

/// <summary>
/// MACROBLOCK, MACROBLOCKD and ThreadData: everything that concerns the block being coded. The parts of the class follow the C files that work on them.
/// </summary>
internal sealed partial class Vp9BlockCoder
{
    // Arrays of single methods. They are not on the stack because the JIT compiles methods with stackalloc only once, without a profile.
    private readonly Mv[] _jointIter = new Mv[8], _subModeMv = new Mv[ModeCount * 2], _subF = new Mv[ModeCount * 4], _rdF = new Mv[ModeCount * 4];
    private readonly Mv[] _rdSingleNewMv = new Mv[4], _rd4F = new Mv[ModeCount * 4], _pickF = new Mv[ModeCount * 4];
    private readonly int[] _subCostList = new int[5], _singleCostList = new int[5], _rdSingleModeRate = new int[4 * 4], _rdModeSkip = new int[4];
    private readonly int[] _rdCostsSingle = new int[4], _rdCostsComp = new int[4], _rdRateUvIntra = new int[4], _rdModeUv = new int[4], _rateSingle = new int[4];
    private readonly int[] _rateComp = new int[4], _rd4CostsSingle = new int[4], _rd4CostsComp = new int[4], _partAvg16 = new int[4], _partMax16 = new int[4];
    private readonly int[] _partMin16 = new int[4], _newCostList = new int[5], _pickRefCosts = new int[4], _pick4CostList = new int[5];
    private readonly byte[] _rdSingleFilter = new byte[ModeCount * 4], _i4Ta = new byte[2], _i4Tl = new byte[2], _i4Oa = new byte[2], _i4Ol = new byte[2];
    private readonly bool[] _rdSingleSkippable = new bool[ModeCount * 4], _partDownsample = new bool[16], _pickIsChecked = new bool[ModeCount * 4];
    private readonly bool[] _pickConstMotion = new bool[4], _pickSkipRef = new bool[4];
    private readonly RdStats[] _rdUvIntra = new RdStats[4];
    private readonly long[] _rdPredRd = new long[3], _rdFilterRd = new long[4], _rdThreshold = new long[RdOptions.MaxModes], _skipZero = new long[4];
    private readonly long[] _rd4PredRd = new long[3], _rd4FilterRd = new long[4], _partT = new long[4];
    private readonly SubBlockMode[] _pick4Modes = new SubBlockMode[4 * 4];
    private readonly float[] _modelHidden = new float[24];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Span<T> Zeroed<T>(T[] a)
    {
        var s = a.AsSpan();
        s.Clear();
        return s;
    }

    public readonly Vp9Encoder Cpi;
    public readonly Vp9Common Cm;
    public readonly Vp9SpeedFeatures Sf;
    public Vp9Dsp Dsp = null!;

    public readonly Vp9Plane[] Planes = [new(), new(), new()];
    public TileInfo Tile;
    public Vp9TileData TileData = null!;
    /// <summary>The grid of blocks and the position of the current one; Mi is xd->mi[0].</summary>
    public ModeInfo?[] Grid = [];
    public int GridPos;
    public ModeInfo Mi = null!;
    public ModeInfo? AboveMi, LeftMi;
    public int MbToLeftEdge, MbToRightEdge, MbToTopEdge, MbToBottomEdge;
    public readonly byte[] LeftSegContext = new byte[8 + 8];
    public bool Lossless;
    public ModeInfoExt MiExt = null!;

    public bool SkipBlock, SelectTxSize, SkipRecode, SkipOptimize, BlockTxDomain, SkipEncode, FpSrcPred, QuantFp, Optimize, UseLp32x32Fdct;
    /// <summary>MACROBLOCK::skip: the residue of the block is not coded.</summary>
    public bool Skip;
    public int QIndex;
    public double LogBlockSrcVar;
    public int ErrorPerBit, SadPerBit16, SadPerBit4, RdDiv, RdMult, CbRdMult, SegmentId, MbEnergy, MinPartitionSize, MaxPartitionSize;
    public Quad<int> MvBestRefIndex, MaxMvContext, PredMvSad;
    public Quad<uint> PredSse;
    public uint SourceVariance;
    public int Sharpness;
    public bool AdjustRdMultBySegment;
    public MvLimits Limits;
    public readonly bool[] ZcoeffBlk = new bool[4 * 256];
    public readonly int[] SumYEobs = new int[4];
    public int EncodeBreakout;
    public Twelve<byte> SkipTxfm;
    public Twelve<long> Bsse;
    public Quad<Mv> PredMv;
    public bool ColorSensitivity0, ColorSensitivity1;
    public bool SbIsSkin, SkipLowSourceSad, LowvarHighSumdiff;
    public int ContentStateSb, LastSbHighContent;
    public bool SbUseMvPart;
    public int SbMvColPart, SbMvRowPart, SbPickmodePart;
    public bool ZeroTempSadSource;
    public readonly byte[] VarianceLow = new byte[25];
    public int ArfFrameUsage, LastgoldenFrameUsage;
    public readonly byte[] EstPred = new byte[64 * 64 * 2];

    public Vp9BlockCoder(Vp9Encoder cpi)
    {
        (Cpi, Cm, Sf) = (cpi, cpi.Cm, cpi.Sf);
        int units = 0;
        Root = new PartitionTree(Block64x64, ref units);
        var store = new int[units * 3 * 16];
        var eobs = new ushort[units];
        foreach (var p in Planes) (p.Store, p.EobStore) = (store, eobs);
        InitContexts();
    }

    /// <summary>Grid position of a unit of the frame.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GridIndex(int miRow, int miCol) => Cm.MiOrigin + miRow * Cm.MiStride + miCol;

    /// <summary>set_mi_row_col.</summary>
    public void SetMiRowCol(int miRow, int bh, int miCol, int bw)
    {
        MbToTopEdge = -(miRow * 64);
        MbToBottomEdge = (Cm.MiRows - bh - miRow) * 64;
        MbToLeftEdge = -(miCol * 64);
        MbToRightEdge = (Cm.MiCols - bw - miCol) * 64;
        AboveMi = miRow != 0 ? Grid[GridPos - Cm.MiStride] : null;
        LeftMi = miCol > Tile.MiColStart ? Grid[GridPos - 1] : null;
    }

    /// <summary>set_skip_context.</summary>
    public void SetSkipContext(int miRow, int miCol)
    {
        foreach (var p in Planes)
        {
            p.AboveOff = miCol * 2 >> p.SubX;
            p.LeftOff = (miRow * 2 & 15) >> p.SubY;
        }
    }

    /// <summary>reset_skip_context.</summary>
    public void ResetSkipContext(int bsize)
    {
        foreach (var p in Planes)
        {
            int b = p.BlockSize(bsize);
            p.Above[..Num4x4BlocksWideLookup[b]].Clear();
            p.Left[..Num4x4BlocksHighLookup[b]].Clear();
        }
    }

    /// <summary>vp9_setup_dst_planes.</summary>
    public void SetupDst(VpxFrame f, int miRow, int miCol)
    {
        for (int i = 0; i < 3; i++) Planes[i].Dst.Set(At(f, i, miRow, miCol));
    }

    /// <summary>vp9_setup_pre_planes.</summary>
    public void SetupPre(int index, VpxFrame f, int miRow, int miCol)
    {
        for (int i = 0; i < 3; i++) Planes[i].Pre[index].Set(At(f, i, miRow, miCol));
    }

    /// <summary>setup_pred_plane.</summary>
    public Buf2D At(VpxFrame f, int plane, int miRow, int miCol)
    {
        var b = f.Plane(plane);
        var p = Planes[plane];
        b.Off += (8 * miRow >> p.SubY) * b.Stride + (8 * miCol >> p.SubX);
        return b;
    }

    /// <summary>set_ref_ptrs and the picture of a reference: frames never change their size, so references are never scaled.</summary>
    public VpxFrame RefPicture(int refFrame) => Cm.FrameRefs[Math.Max(refFrame, LastFrame) - LastFrame];

    // --- transform blocks ---

    /// <summary>The transform blocks of a plane that are (partly) inside the picture.</summary>
    public readonly struct Blocks(int wide, int high, int fullWide)
    {
        public readonly int Wide = wide, High = high, FullWide = fullWide;
    }

    public Blocks VisibleBlocks(Vp9Plane p, int planeBsize)
    {
        int w = Num4x4BlocksWideLookup[planeBsize], h = Num4x4BlocksHighLookup[planeBsize];
        return new Blocks(w + (MbToRightEdge >= 0 ? 0 : MbToRightEdge >> (5 + p.SubX)), h + (MbToBottomEdge >= 0 ? 0 : MbToBottomEdge >> (5 + p.SubY)), w);
    }

    /// <summary>vp9_set_contexts.</summary>
    public void SetContexts(Vp9Plane p, int planeBsize, int tx, bool hasEob, int col, int row)
    {
        int n = 1 << tx;
        Span<byte> a = p.Above.Slice(col, n), l = p.Left.Slice(row, n);
        byte v = hasEob ? (byte)1 : (byte)0;
        switch (tx)
        {
            case 0:
                a[0] = l[0] = v;
                break;
            case 1:
                BinaryPrimitives.WriteUInt16LittleEndian(a, (ushort)(v * 0x101));
                BinaryPrimitives.WriteUInt16LittleEndian(l, (ushort)(v * 0x101));
                break;
            case 2:
                BinaryPrimitives.WriteUInt32LittleEndian(a, v * 0x1010101u);
                BinaryPrimitives.WriteUInt32LittleEndian(l, v * 0x1010101u);
                break;
            default:
                BinaryPrimitives.WriteUInt64LittleEndian(a, v * 0x101010101010101u);
                BinaryPrimitives.WriteUInt64LittleEndian(l, v * 0x101010101010101u);
                break;
        }
        if (!hasEob) return;
        if (MbToRightEdge < 0)
        {
            int wide = Num4x4BlocksWideLookup[planeBsize] + (MbToRightEdge >> (5 + p.SubX));
            if (n + col > wide) a[Math.Max(wide - col, 0)..].Clear();
        }
        if (MbToBottomEdge < 0)
        {
            int high = Num4x4BlocksHighLookup[planeBsize] + (MbToBottomEdge >> (5 + p.SubY));
            if (n + row > high) l[Math.Max(high - row, 0)..].Clear();
        }
    }

    /// <summary>get_entropy_context.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int EntropyContext(int tx, ReadOnlySpan<byte> above, ReadOnlySpan<byte> left)
    {
        if (tx == 0) return above[0] + left[0];
        if (tx == 1) return (BinaryPrimitives.ReadUInt16LittleEndian(above) != 0 ? 1 : 0) + (BinaryPrimitives.ReadUInt16LittleEndian(left) != 0 ? 1 : 0);
        if (tx == 2) return (BinaryPrimitives.ReadUInt32LittleEndian(above) != 0 ? 1 : 0) + (BinaryPrimitives.ReadUInt32LittleEndian(left) != 0 ? 1 : 0);
        return (BinaryPrimitives.ReadUInt64LittleEndian(above) != 0 ? 1 : 0) + (BinaryPrimitives.ReadUInt64LittleEndian(left) != 0 ? 1 : 0);
    }

    private static ReadOnlySpan<byte> IntraTxType => [DctDct, AdstDct, DctAdst, DctDct, AdstAdst, AdstDct, DctAdst, DctAdst, AdstDct, AdstAdst];

    /// <summary>get_tx_type and get_tx_type_4x4; 32x32 blocks always use the DCT.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int TxType(int plane, int tx, int block) =>
        plane > 0 || Lossless || tx == Tx32x32 || Mi.IsInter ? DctDct : IntraTxType[tx == 0 ? Mi.YMode(block) : Mi.Mode];

    // --- partition context ---

    /// <summary>update_partition_context.</summary>
    public void UpdatePartitionContext(int miRow, int miCol, int subsize, int bsize)
    {
        int bs = Num8x8BlocksWideLookup[bsize];
        Cm.AboveSegContext.AsSpan(miCol, bs).Fill(PartitionContextLookup[2 * subsize]);
        LeftSegContext.AsSpan(miRow & MiMask, bs).Fill(PartitionContextLookup[2 * subsize + 1]);
    }

    /// <summary>partition_plane_context.</summary>
    public int PartitionContext(int miRow, int miCol, int bsize)
    {
        int bsl = MiWidthLog2Lookup[bsize];
        int above = Cm.AboveSegContext[miCol] >> bsl & 1, left = LeftSegContext[miRow & MiMask] >> bsl & 1;
        return left * 2 + above + bsl * 4;
    }

    /// <summary>set_partition_probs, get_partition_probs.</summary>
    public ReadOnlySpan<byte> PartitionProbs(int ctx) => Cm.IntraOnlyFrame ? KfPartitionProbs.Slice(ctx * 3, 3) : Cm.Fc.Partition.AsSpan(ctx * 3, 3);

    // --- contexts from the neighbours ---

    /// <summary>vp9_above_block_mode, vp9_left_block_mode and the probabilities they select: get_y_mode_probs.</summary>
    public int AboveBlockMode(ModeInfo mi, int b) => b >= 2 ? mi.Bmi[b - 2].Mode : AboveMi == null || AboveMi.IsInter ? DcPred : AboveMi.YMode(b + 2);
    public int LeftBlockMode(ModeInfo mi, int b) => (b & 1) != 0 ? mi.Bmi[b - 1].Mode : LeftMi == null || LeftMi.IsInter ? DcPred : LeftMi.YMode(b + 1);
    public ReadOnlySpan<byte> KfYModeProbs(ModeInfo mi, int b) => KfYModeProb.Slice((AboveBlockMode(mi, b) * 10 + LeftBlockMode(mi, b)) * 9, 9);

    public int SegmentPredContext => (AboveMi?.SegIdPredicted ?? 0) + (LeftMi?.SegIdPredicted ?? 0);
    public int SkipContext => (AboveMi?.Skip ?? 0) + (LeftMi?.Skip ?? 0);

    /// <summary>get_segment_id: the smallest identifier in the area of a block.</summary>
    public int GetSegmentId(byte[] map, int bsize, int miRow, int miCol)
    {
        int xs = Math.Min(Cm.MiCols - miCol, Num8x8BlocksWideLookup[bsize]), ys = Math.Min(Cm.MiRows - miRow, Num8x8BlocksHighLookup[bsize]), id = MaxSegments;
        for (int y = 0; y < ys; y++)
            foreach (byte v in map.AsSpan((miRow + y) * Cm.MiCols + miCol, xs)) id = Math.Min(id, v);
        return id;
    }

    /// <summary>get_pred_context_switchable_interp.</summary>
    public int InterpFilterContext()
    {
        int left = LeftMi?.InterpFilter ?? SwitchableFilters, above = AboveMi?.InterpFilter ?? SwitchableFilters;
        return left == above ? left : left == SwitchableFilters ? above : above == SwitchableFilters ? left : SwitchableFilters;
    }

    /// <summary>get_intra_inter_context.</summary>
    public int IntraInterContext()
    {
        if (AboveMi != null && LeftMi != null) return !AboveMi.IsInter && !LeftMi.IsInter ? 3 : AboveMi.IsInter && LeftMi.IsInter ? 0 : 1;
        var edge = AboveMi ?? LeftMi;
        return edge != null && !edge.IsInter ? 2 : 0;
    }

    /// <summary>get_tx_size_context.</summary>
    public int TxSizeContext()
    {
        int max = MaxTxsizeLookup[Mi.SbType];
        int above = AboveMi is { Skip: 0 } ? AboveMi.TxSize : max, left = LeftMi is { Skip: 0 } ? LeftMi.TxSize : max;
        if (LeftMi == null) left = above;
        if (AboveMi == null) above = left;
        return above + left > max ? 1 : 0;
    }

    /// <summary>vp9_get_reference_mode_context.</summary>
    public int ReferenceModeContext()
    {
        int fix = Cm.CompFixedRef;
        if (AboveMi is { } a && LeftMi is { } l)
        {
            if (!a.HasSecondRef && !l.HasSecondRef) return (a.RefFrame[0] == fix) != (l.RefFrame[0] == fix) ? 1 : 0;
            if (!a.HasSecondRef) return 2 + (a.RefFrame[0] == fix || !a.IsInter ? 1 : 0);
            if (!l.HasSecondRef) return 2 + (l.RefFrame[0] == fix || !l.IsInter ? 1 : 0);
            return 4;
        }
        var edge = AboveMi ?? LeftMi;
        return edge == null ? 1 : edge.HasSecondRef ? 3 : edge.RefFrame[0] == fix ? 1 : 0;
    }

    /// <summary>vp9_get_pred_context_comp_ref_p.</summary>
    public int CompRefContext()
    {
        int varIdx = Cm.SignBias[Cm.CompFixedRef] == 0 ? 1 : 0, var0 = Cm.CompVarRef0, var1 = Cm.CompVarRef1, fix = Cm.CompFixedRef;
        if (AboveMi is { } a && LeftMi is { } l)
        {
            if (!a.IsInter && !l.IsInter) return 2;
            if (!a.IsInter || !l.IsInter)
            {
                var e = a.IsInter ? a : l;
                return 1 + 2 * ((e.HasSecondRef ? e.RefFrame[varIdx] : e.RefFrame[0]) != var1 ? 1 : 0);
            }
            bool leftSingle = !l.HasSecondRef, aboveSingle = !a.HasSecondRef;
            int va = aboveSingle ? a.RefFrame[0] : a.RefFrame[varIdx], vl = leftSingle ? l.RefFrame[0] : l.RefFrame[varIdx];
            if (va == vl && var1 == va) return 0;
            if (leftSingle && aboveSingle)
                return (va == fix && vl == var0) || (vl == fix && va == var0) ? 4 : va == vl ? 3 : 1;
            if (leftSingle || aboveSingle)
            {
                int comp = leftSingle ? va : vl, single = aboveSingle ? va : vl;
                return comp == var1 && single != var1 ? 1 : single == var1 && comp != var1 ? 2 : 4;
            }
            return va == vl ? 4 : 2;
        }
        var edge = AboveMi ?? LeftMi;
        if (edge is not { IsInter: true }) return 2;
        return edge.HasSecondRef ? (edge.RefFrame[varIdx] != var1 ? 4 : 0) : edge.RefFrame[0] != var1 ? 3 : 0;
    }

    private static bool Uses(ModeInfo m, int r) => m.RefFrame[0] == r || m.RefFrame[1] == r;

    /// <summary>vp9_get_pred_context_single_ref_p1.</summary>
    public int SingleRefContext1()
    {
        if (AboveMi is { IsInter: true } a && LeftMi is { IsInter: true } l)
        {
            if (a.HasSecondRef && l.HasSecondRef) return Uses(a, LastFrame) || Uses(l, LastFrame) ? 2 : 1;
            if (a.HasSecondRef || l.HasSecondRef)
            {
                var (single, comp) = a.HasSecondRef ? (l, a) : (a, l);
                return (single.RefFrame[0] == LastFrame ? 3 : 0) + (Uses(comp, LastFrame) ? 1 : 0);
            }
            return (a.RefFrame[0] == LastFrame ? 2 : 0) + (l.RefFrame[0] == LastFrame ? 2 : 0);
        }
        var edge = AboveMi is { IsInter: true } ? AboveMi : LeftMi;
        if (edge is not { IsInter: true }) return 2;
        return edge.HasSecondRef ? (Uses(edge, LastFrame) ? 2 : 1) : edge.RefFrame[0] == LastFrame ? 4 : 0;
    }

    /// <summary>vp9_get_pred_context_single_ref_p2.</summary>
    public int SingleRefContext2()
    {
        if (AboveMi is { } a && LeftMi is { } l)
        {
            if (!a.IsInter && !l.IsInter) return 2;
            if (!a.IsInter || !l.IsInter)
            {
                var e = a.IsInter ? a : l;
                if (!e.HasSecondRef) return e.RefFrame[0] == LastFrame ? 3 : e.RefFrame[0] == GoldenFrame ? 4 : 0;
                return Uses(e, GoldenFrame) ? 3 : 1;
            }
            int above0 = a.RefFrame[0], left0 = l.RefFrame[0];
            if (a.HasSecondRef && l.HasSecondRef)
                return above0 != left0 || a.RefFrame[1] != l.RefFrame[1] ? 2 : Uses(a, GoldenFrame) || Uses(l, GoldenFrame) ? 3 : 0;
            if (a.HasSecondRef || l.HasSecondRef)
            {
                var (single, comp) = a.HasSecondRef ? (l, a) : (a, l);
                int golden = Uses(comp, GoldenFrame) ? 1 : 0;
                return single.RefFrame[0] == GoldenFrame ? 3 + golden : single.RefFrame[0] == AltrefFrame ? golden : 1 + 2 * golden;
            }
            if (above0 == LastFrame && left0 == LastFrame) return 3;
            if (above0 == LastFrame || left0 == LastFrame) return (above0 == LastFrame ? left0 : above0) == GoldenFrame ? 4 : 0;
            return (above0 == GoldenFrame ? 2 : 0) + (left0 == GoldenFrame ? 2 : 0);
        }
        var edge = AboveMi ?? LeftMi;
        if (edge is not { IsInter: true } || (edge.RefFrame[0] == LastFrame && !edge.HasSecondRef)) return 2;
        return edge.HasSecondRef ? (Uses(edge, GoldenFrame) ? 3 : 0) : edge.RefFrame[0] == GoldenFrame ? 4 : 0;
    }

    // --- vector candidates ---

    private static ReadOnlySpan<byte> SubBlockOf => [1, 2, 1, 3, 3, 2, 3, 3];

    /// <summary>ADD_MV_REF_LIST: true when both candidates are found.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AddCandidate(Mv mv, ref Pair<Mv> list, ref int count)
    {
        if (count != 0)
        {
            if (mv == list[0]) return false;
            list[1] = mv;
            return true;
        }
        list[count++] = mv;
        return false;
    }

    /// <summary>find_mv_refs_idx; <paramref name="block"/> is -1 for blocks of 8x8 and more.</summary>
    public void FindMvRefs(ModeInfo mi, int refFrame, out Pair<Mv> list, int block, int miRow, int miCol, ref Quad<int> modeContext)
    {
        list = default;
        modeContext[refFrame] = CounterToContext[FindMvRefs(mi, refFrame, ref list, block, miRow, miCol)];
        for (int i = 0; i < 2; i++) list[i].Clamp(MbToLeftEdge - MvBorder, MbToRightEdge + MvBorder, MbToTopEdge - MvBorder, MbToBottomEdge + MvBorder);
    }

    /// <summary>MV_BORDER: 16 samples, in eighths.</summary>
    private const int MvBorder = 16 << 3;

    private int FindMvRefs(ModeInfo mi, int refFrame, ref Pair<Mv> list, int block, int miRow, int miCol)
    {
        int count = 0, counter = 0;
        bool different = false;
        var positions = MvRefBlocks.Slice(mi.SbType * 16, 16);
        var grid = Grid;
        // which neighbours exist
        int inside = 0;
        // no neighbour is further away than that
        if (miRow >= 8 && miRow + 8 < Cm.MiRows && miCol >= Tile.MiColStart + 8 && miCol + 8 < Tile.MiColEnd) inside = 0xFF;
        else for (int i = 0; i < 8; i++)
        {
            int r = positions[2 * i], c = positions[2 * i + 1];
            if (miRow + r >= 0 && miCol + c >= Tile.MiColStart && miRow + r < Cm.MiRows && miCol + c < Tile.MiColEnd) inside |= 1 << i;
        }
        for (int i = 0; i < 2; i++)
        {
            if ((inside & 1 << i) == 0) continue;
            int c = positions[2 * i + 1];
            var cand = grid[GridPos + c + positions[2 * i] * Cm.MiStride]!;
            counter += Mode2Counter[cand.Mode];
            different = true;
            int which = cand.RefFrame[0] == refFrame ? 0 : cand.RefFrame[1] == refFrame ? 1 : -1;
            if (which < 0) continue;
            var mv = block >= 0 && cand.SbType < Block8x8 ? cand.Bmi[SubBlockOf[block * 2 + (c == 0 ? 1 : 0)]].Mv[which] : cand.Mv[which];
            if (AddCandidate(mv, ref list, ref count)) return counter;
        }
        for (int i = 2; i < 8; i++)
        {
            if ((inside & 1 << i) == 0) continue;
            var cand = grid[GridPos + positions[2 * i + 1] + positions[2 * i] * Cm.MiStride]!;
            different = true;
            int which = cand.RefFrame[0] == refFrame ? 0 : cand.RefFrame[1] == refFrame ? 1 : -1;
            if (which >= 0 && AddCandidate(cand.Mv[which], ref list, ref count)) return counter;
        }
        ref readonly var prev = ref (Cm.UsePrevFrameMvs ? ref Cm.PrevFrame!.Mvs[miRow * Cm.MiCols + miCol] : ref NoMvs[0]);
        if (Cm.UsePrevFrameMvs)
        {
            int which = prev.Ref0 == refFrame ? 0 : prev.Ref1 == refFrame ? 1 : -1;
            if (which >= 0 && AddCandidate(prev.Mv[which], ref list, ref count)) return counter;
        }
        int bias = Cm.SignBias[refFrame];
        if (different)
            for (int i = 0; i < 8; i++)
            {
                if ((inside & 1 << i) == 0) continue;
                var cand = grid[GridPos + positions[2 * i + 1] + positions[2 * i] * Cm.MiStride]!;
                if (!cand.IsInter) continue;
                int r0 = cand.RefFrame[0], r1 = cand.RefFrame[1];
                if (r0 != refFrame && AddCandidate(Cm.SignBias[r0] != bias ? -cand.Mv[0] : cand.Mv[0], ref list, ref count)) return counter;
                if (r1 > IntraFrame && r1 != refFrame && cand.Mv[1] != cand.Mv[0]
                    && AddCandidate(Cm.SignBias[r1] != bias ? -cand.Mv[1] : cand.Mv[1], ref list, ref count)) return counter;
            }
        if (Cm.UsePrevFrameMvs)
        {
            if (prev.Ref0 != refFrame && prev.Ref0 > IntraFrame
                && AddCandidate(Cm.SignBias[prev.Ref0] != bias ? -prev.Mv[0] : prev.Mv[0], ref list, ref count)) return counter;
            if (prev.Ref1 > IntraFrame && prev.Ref1 != refFrame && prev.Mv[1] != prev.Mv[0])
                AddCandidate(Cm.SignBias[prev.Ref1] != bias ? -prev.Mv[1] : prev.Mv[1], ref list, ref count);
        }
        return counter;
    }

    private static readonly MvRef[] NoMvs = new MvRef[1];

    /// <summary>lower_mv_precision.</summary>
    public static void LowerPrecision(ref Mv mv, bool allowHp)
    {
        if (allowHp && MvProb.UseHp(mv)) return;
        if ((mv.Row & 1) != 0) mv.Row += (short)(mv.Row > 0 ? -1 : 1);
        if ((mv.Col & 1) != 0) mv.Col += (short)(mv.Col > 0 ? -1 : 1);
    }

    /// <summary>clamp_mv2.</summary>
    public void ClampMv2(ref Mv mv)
    {
        const int margin = (Border - InterpExtend) << 3;
        mv.Clamp(MbToLeftEdge - margin, MbToRightEdge + margin, MbToTopEdge - margin, MbToBottomEdge + margin);
    }

    /// <summary>vp9_find_best_ref_mvs.</summary>
    public void FindBestRefMvs(bool allowHp, ref Pair<Mv> list, out Mv nearest, out Mv near)
    {
        for (int i = 0; i < 2; i++)
        {
            LowerPrecision(ref list[i], allowHp);
            ClampMv2(ref list[i]);
        }
        (nearest, near) = (list[0], list[1]);
    }

    /// <summary>vp9_append_sub8x8_mvs_for_idx.</summary>
    public void AppendSub8x8Mvs(int block, int r, int miRow, int miCol, out Mv nearest, out Mv near, ref Quad<int> modeContext)
    {
        FindMvRefs(Mi, Mi.RefFrame[r], out var list, block, miRow, miCol, ref modeContext);
        ref var bmi = ref Mi.Bmi;
        near = default;
        switch (block)
        {
            case 0:
                (nearest, near) = (list[0], list[1]);
                break;
            case 1 or 2:
                nearest = bmi[0].Mv[r];
                near = nearest != list[0] ? list[0] : nearest != list[1] ? list[1] : default;
                break;
            default:
                nearest = bmi[2].Mv[r];
                near = nearest != bmi[1].Mv[r] ? bmi[1].Mv[r] : nearest != bmi[0].Mv[r] ? bmi[0].Mv[r] : nearest != list[0] ? list[0] : nearest != list[1] ? list[1] : default;
                break;
        }
    }
}
