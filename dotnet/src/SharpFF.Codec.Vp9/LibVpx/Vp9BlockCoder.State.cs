// Port of the coding of blocks of libvpx vp9/encoder/vp9_encodeframe.c, and of vp9_{aq_variance,skin_detection}.c (BSD-3-Clause; Copyright (c) 2010, 2013, 2017 The WebM project authors).
using static SharpFF.Codec.LibVpx.Vp9Const;
using static SharpFF.Codec.LibVpx.Vp9EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>Where the block coder is in the frame, and the final coding of the blocks the searches chose.</summary>
internal sealed partial class Vp9BlockCoder
{
    /// <summary>QIDX_SKIP_THRESH.</summary>

    public readonly PartitionTree Root;
    /// <summary>Number of tokens of the tile so far.</summary>
    private int _token;
    /// <summary>RD_COUNTS: gains of the prediction types and filters, summed over the frame.</summary>
    public readonly long[] CompPredDiff = new long[3], FilterDiff = new long[4];

    /// <summary>vp9_setup_pc_tree and what else has to exist before the first frame.</summary>
    private void InitContexts()
    {
        Root.None.BestModeIndex = 2;
        InitMvSadCosts();
    }

    /// <summary>Settings of the sequence: format of the samples.</summary>
    public void Configure(Vp9Dsp dsp)
    {
        Dsp = dsp;
        for (int i = 1; i < 3; i++) (Planes[i].SubX, Planes[i].SubY) = (Cm.SubX, Cm.SubY);
        for (int i = 0; i < 3; i++) Planes[i].AboveBase = Cm.AboveContext[i];
        if (!dsp.High) _flat.AsSpan().Fill(128);
        else for (int i = 0; i < _flat.Length; i += 2) (_flat[i], _flat[i + 1]) = (0, (byte)(1 << (Cm.BitDepth - 9)));
    }

    /// <summary>set_mode_info_offsets.</summary>
    private void SetModeInfoOffsets(int miRow, int miCol)
    {
        GridPos = GridIndex(miRow, miCol);
        Grid[GridPos] = Mi = Cm.MiPool[GridPos];
        MiExt = Cpi.MiExtBase[miRow * Cm.MiCols + miCol];
    }

    /// <summary>vp9_setup_src_planes.</summary>
    public void SetupSource(VpxFrame f, int miRow, int miCol)
    {
        for (int i = 0; i < 3; i++) Planes[i].Src.Set(At(f, i, miRow, miCol));
    }

    /// <summary>set_ssim_rdmult.</summary>
    private int SsimRdMult(int bsize, int miRow, int miCol, int rdmult)
    {
        int cols = (Cm.MiCols + 1) / 2, rows = (Cm.MiRows + 1) / 2, bc = (Num8x8BlocksWideLookup[bsize] + 1) / 2, br = (Num8x8BlocksHighLookup[bsize] + 1) / 2;
        double n = 0, mean = 0;
        for (int row = miRow / 2; row < rows && row < miRow / 2 + br; row++)
            for (int col = miCol / 2; col < cols && col < miCol / 2 + bc; col++)
            {
                mean += Math.Log(Cpi.SsimRdMultScaling[row * cols + col]);
                n += 1.0;
            }
        rdmult = Math.Max((int)(rdmult * Math.Exp(mean / n)), 0);
        SetErrorPerBit(rdmult);
        return rdmult;
    }

    /// <summary>set_offsets.</summary>
    public void SetOffsets(in TileInfo tile, int miRow, int miCol, int bsize)
    {
        int w = Num8x8BlocksWideLookup[bsize], h = Num8x8BlocksHighLookup[bsize];
        SetSkipContext(miRow, miCol);
        SetModeInfoOffsets(miRow, miCol);
        SetupDst(Cm.NewFrame, miRow, miCol);
        Limits.RowMin = -((miRow + h) * 8 + InterpExtend);
        Limits.ColMin = -((miCol + w) * 8 + InterpExtend);
        Limits.RowMax = (Cm.MiRows - miRow) * 8 + InterpExtend;
        Limits.ColMax = (Cm.MiCols - miCol) * 8 + InterpExtend;
        Tile = tile;
        SetMiRowCol(miRow, h, miCol, w);
        SetupSource(Cpi.Source!, miRow, miCol);
        (RdDiv, RdMult) = (Cpi.Rd.RdDiv, Cpi.Rd.RdMult);
        if (Cpi.Oxcf.Tuning == VpxTuning.Ssim) RdMult = SsimRdMult(bsize, miRow, miCol, RdMult);
    }

    private byte[] ActiveSegmentMap => Cm.Seg.UpdateMap ? Cpi.SegmentationMap : Cm.LastSegMap;

    /// <summary>set_segment_index.</summary>
    private void SetSegmentIndex(int miRow, int miCol, int bsize)
    {
        Mi.SegmentId = 0;
        if (!Cm.Seg.Enabled) return;
        bool fresh = Cm.FrameType == KeyFrame || Cpi.ForceUpdateSegmentation;
        switch (Cpi.Oxcf.AqMode)
        {
            case AqMode.None or AqMode.Complexity:
                break;
            case AqMode.Variance when fresh || Cpi.RefreshAltRefFrame || (Cpi.RefreshGoldenFrame && !Cpi.Rc.IsSrcFrameAltRef):
                int energy = MbEnergy;
                if (bsize >= Block32x32) SubBlockEnergy(miRow, miCol, bsize, out energy, out _);
                else if (bsize > Block16x16) energy = BlockEnergy(bsize);
                Mi.SegmentId = SegmentOfEnergy(energy);
                break;
            case AqMode.Equator360 when fresh:
                Mi.SegmentId = Vp9Encoder.Segment360(miRow, Cm.MiRows);
                break;
            default:
                Mi.SegmentId = GetSegmentId(ActiveSegmentMap, bsize, miRow, miCol);
                break;
        }
        if (Cpi.Roi.Enabled) Mi.SegmentId = GetSegmentId(ActiveSegmentMap, bsize, miRow, miCol);
        InitPlaneQuantizers();
    }

    /// <summary>vp9_init_plane_quantizers.</summary>
    public void InitPlaneQuantizers()
    {
        int q = Cm.Seg.QIndex(Mi.SegmentId, Cm.BaseQIndex);
        for (int i = 0; i < 3; i++)
        {
            var p = Planes[i];
            p.Q = Cpi.Quantizer(i, q);
            p.QuantThreshDc = (long)p.Q.Zbin[0] * p.Q.Zbin[0];
            p.QuantThreshAc = (long)p.Q.Zbin[1] * p.Q.Zbin[1];
        }
        SkipBlock = Cm.Seg.Active(Mi.SegmentId, SegSkip);
        QIndex = q;
        SetErrorPerBit(Cpi.ComputeRdMult(q + Cm.YDcDeltaQ));
        InitializeMeConsts(q);
    }

    /// <summary>duplicate_mode_info_in_sb.</summary>
    private void ShareModeInfo(int miRow, int miCol, int bsize)
    {
        int w = Math.Min(Num8x8BlocksWideLookup[bsize], Cm.MiCols - miCol), h = Math.Min(Num8x8BlocksHighLookup[bsize], Cm.MiRows - miRow);
        var mi = Mi;
        for (int y = 0; y < h; y++)
            foreach (ref var g in Grid.AsSpan(GridPos + y * Cm.MiStride, w))
                if (g != mi) g = mi;
    }

    // --- variance based adaptive quantization ---

    private static ReadOnlySpan<byte> SegmentOf => [0, 1, 1, 2, 3, 4];

    /// <summary>vp9_vaq_segment_id: energies are -4 to 1.</summary>
    public static int SegmentOfEnergy(int energy) => SegmentOf[energy + 4];

    /// <summary>block_variance: variance of the visible part of the source block.</summary>
    private uint SourceBlockVariance(int bsize)
    {
        ref var s = ref Planes[0].Src;
        int w = 8 * Num8x8BlocksWideLookup[bsize], h = 8 * Num8x8BlocksHighLookup[bsize], right = MbToRightEdge < 0 ? -MbToRightEdge >> 3 : 0, bottom = MbToBottomEdge < 0 ? -MbToBottomEdge >> 3 : 0;
        if (right == 0 && bottom == 0) return (uint)(256ul * Dsp.Variance(s.Buf, s.Off, s.Stride, _zero, 0, 0, 4 * Num4x4BlocksWideLookup[bsize], 4 * Num4x4BlocksHighLookup[bsize], out _) >> NumPelsLog2Lookup[bsize]);
        (w, h) = (w - right, h - bottom);
        ulong sse = 0;
        long sum = 0;
        int shift = Cm.BitDepth - 8;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int v = Dsp.Get(s.Buf, s.Off + y * s.Stride + x);
                sum += v;
                sse += (ulong)(v * v);
            }
        uint total = (uint)(sse >> (2 * shift));
        long average = (int)(sum >> shift);
        return (uint)(256ul * (total - (uint)(average * average / (w * h))) / (uint)(w * h));
    }

    private readonly byte[] _zero = new byte[64 * 2 + 64];

    /// <summary>vp9_log_block_var.</summary>
    public double LogBlockVariance(int bsize) => Math.Log(SourceBlockVariance(bsize) + 1.0);

    /// <summary>vp9_block_energy.</summary>
    public int BlockEnergy(int bsize)
    {
        double energy = LogBlockVariance(bsize) - (Cpi.Oxcf.Pass == 2 ? Cpi.TwoPass.MbAvEnergy : 10.0);
        return Math.Clamp((int)Math.Round(energy, MidpointRounding.AwayFromZero), -4, 1);
    }

    /// <summary>vp9_get_sub_block_energy: the smallest and largest energy of the 8x8 blocks.</summary>
    private void SubBlockEnergy(int miRow, int miCol, int bsize, out int min, out int max)
    {
        int w = Num8x8BlocksWideLookup[bsize], h = Num8x8BlocksHighLookup[bsize];
        if (miRow + h > Cm.MiRows || miCol + w > Cm.MiCols)
        {
            SetupSource(Cpi.Source!, miRow, miCol);
            min = max = BlockEnergy(bsize);
            return;
        }
        (min, max) = (1, -4);
        SetupSource(Cpi.Source!, miRow, miCol);
        ref var s = ref Planes[0].Src;
        int off = s.Off;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                s.Off = off + 8 * (y * s.Stride + x);
                int e = BlockEnergy(Block8x8);
                min = Math.Min(min, e);
                max = Math.Max(max, e);
            }
        s.Off = off;
    }

    // --- skin ---

    private static int SkinDifference(int cb, int cr, int i)
    {
        int b = (cb << 6) - SkinMean[2 * i], r = (cr << 6) - SkinMean[2 * i + 1];
        int bb = b * b + (1 << 9) >> 10, br = b * r + (1 << 9) >> 10, rr = r * r + (1 << 9) >> 10;
        return 4107 * bb + 2 * 1663 * br + 2157 * rr;
    }

    private static ReadOnlySpan<short> SkinMean => [7463, 9614, 6400, 10240, 7040, 10240, 8320, 9280, 6800, 9614];
    private static ReadOnlySpan<int> SkinThreshold => [1400000, 800000, 800000, 800000, 800000];

    /// <summary>vpx_skin_pixel.</summary>
    private static bool IsSkin(int y, int cb, int cr, bool motion)
    {
        if (y is < 40 or > 220 || (cb == 128 && cr == 128) || (cb > 150 && cr < 110)) return false;
        for (int i = 0; i < 5; i++)
        {
            int d = SkinDifference(cb, cr, i), t = SkinThreshold[i];
            if (d < t) return !(y < 60 && d > 3 * (t >> 2)) && (motion || d <= t >> 1);
            if (d > t << 3) return false;
        }
        return false;
    }

    /// <summary>vp9_compute_skin_block: looks at the sample in the middle of the block.</summary>
    public static bool IsSkinBlock(in Buf2D y, in Buf2D u, in Buf2D v, int bsize, int consecutiveZeroMv)
    {
        if (consecutiveZeroMv > 60) return false;
        int w = 2 * Num4x4BlocksWideLookup[bsize], h = 2 * Num4x4BlocksHighLookup[bsize];
        return IsSkin(y.Buf[y.Off + h * y.Stride + w], u.Buf[u.Off + (h >> 1) * u.Stride + (w >> 1)], v.Buf[v.Off + (h >> 1) * v.Stride + (w >> 1)], consecutiveZeroMv <= 25);
    }

    /// <summary>vp9_compute_skin_sb for blocks of 16x16.</summary>
    private void ComputeSkin(int miRow, int miCol)
    {
        int rowEnd = Math.Min(miRow + 8, Cm.MiRows - 2), colEnd = Math.Min(miCol + 8, Cm.MiCols - 2), cols = Cm.MiCols;
        var map = Cpi.SkinMap;
        var zero = Cpi.ConsecutiveZeroMv;
        var f = Cpi.Source!;
        for (int i = miRow, line = 0; i < rowEnd; i += 2, line++)
            // C leaves out the first column of the frame without moving its position in the picture
            for (int j = miCol, n = 0; j < colEnd; j += 2)
            {
                if (i == 0 || j == 0) continue;
                int b = i * cols + j, still = Math.Min(Math.Min(zero[b], zero[b + 1]), Math.Min(zero[b + cols], zero[b + cols + 1]));
                Buf2D y = f.Plane(0), u = f.Plane(1), v = f.Plane(2);
                int uv = (miRow * 4 + line * 8) * u.Stride + miCol * 4 + n * 8;
                y.Off += (miRow * 8 + line * 16) * y.Stride + miCol * 8 + n * 16;
                u.Off += uv;
                v.Off += uv;
                map[b] = IsSkinBlock(y, u, v, Block16x16, still) ? (byte)1 : (byte)0;
                n++;
            }
        for (int i = miRow; i < rowEnd; i += 2)
            for (int j = miCol; j < colEnd; j += 2)
            {
                bool edgeRow = i == miRow || i == rowEnd - 2, edgeCol = j == miCol || j == colEnd - 2;
                if (edgeRow && edgeCol) continue;
                int b = i * cols + j, near = 0;
                for (int r = -2; r <= 2; r += 2)
                    for (int c = -2; c <= 2; c += 2)
                        if (i + r >= miRow && i + r < rowEnd && j + c >= miCol && j + c < colEnd && map[b + r * cols + c] != 0) near++;
                if (map[b] != 0 && near < 2) map[b] = 0;
                if (map[b] == 0 && near == (edgeRow || edgeCol ? 5 : 8)) map[b] = 1;
            }
    }

    // --- coding of the chosen modes ---

    private void CopyMvs(int miRow, int miCol, int bsize, ModeInfo mi)
    {
        int w = Math.Min(Num8x8BlocksWideLookup[bsize], Cm.MiCols - miCol), h = Math.Min(Num8x8BlocksHighLookup[bsize], Cm.MiRows - miRow);
        var v = new MvRef { Mv = mi.Mv, Ref0 = (sbyte)mi.RefFrame[0], Ref1 = (sbyte)mi.RefFrame[1] };
        for (int y = 0; y < h; y++) Cm.CurFrame.Mvs.AsSpan((miRow + y) * Cm.MiCols + miCol, w).Fill(v);
    }

    /// <summary>vp9_update_mv_count.</summary>
    private void CountMvs()
    {
        if (Mi.SbType >= Block8x8)
        {
            if (Mi.Mode == NewMv) CountMvs(Mi.Mv);
            return;
        }
        for (int y = 0; y < 2; y += Num4x4BlocksHighLookup[Mi.SbType])
            for (int x = 0; x < 2; x += Num4x4BlocksWideLookup[Mi.SbType])
                if (Mi.Bmi[2 * y + x].Mode == NewMv) CountMvs(Mi.Bmi[2 * y + x].Mv);
    }

    private void CountMvs(in Pair<Mv> mvs)
    {
        for (int i = 0, n = Mi.HasSecondRef ? 2 : 1; i < n; i++)
        {
            var r = MiExt.RefMvs[Mi.RefFrame[i]][0];
            MvProb.Count(Cm.Counts.Mv, mvs[i].Row - r.Row, mvs[i].Col - r.Col);
        }
    }

    private void CountVectorsAndFilter()
    {
        CountMvs();
        if (Cm.InterpFilter == Switchable) Cm.Counts.SwitchableInterp[InterpFilterContext() * 3 + Mi.InterpFilter]++;
    }

    /// <summary>update_state: makes the decisions of a search current.</summary>
    private void UpdateState(ModeContext ctx, int miRow, int miCol, int bsize, bool output)
    {
        var seg = Cm.Seg;
        Mi.CopyFrom(ctx.Mic);
        MiExt.CopyFrom(ctx.MiExt);
        if (seg.Enabled)
        {
            if (Cpi.Oxcf.AqMode == AqMode.Complexity) Mi.SegmentId = GetSegmentId(ActiveSegmentMap, bsize, miRow, miCol);
            if (Cpi.Oxcf.AqMode == AqMode.CyclicRefresh) Cpi.Cyclic!.UpdateSegment(this, Mi, miRow, miCol, bsize, ctx.Rate, ctx.Dist, Skip);
        }
        for (int i = 0; i < 3; i++) Planes[i].Use(ctx.Coefs[(i == 0 || Mi.IsInter ? 1 : 2) * 3 + i]);
        ShareModeInfo(miRow, miCol, bsize);
        if (Cpi.Oxcf.AqMode != AqMode.None) InitPlaneQuantizers();
        if (Mi.IsInter && Mi.SbType < Block8x8) Mi.Mv = Mi.Bmi[3].Mv;
        Skip = ctx.Skip;
        ctx.ZcoeffBlk.CopyTo(ZcoeffBlk.AsSpan(Mi.TxSize * 256));
        if (!output) return;
        if (!Cm.IntraOnlyFrame)
        {
            if (Mi.IsInter) CountVectorsAndFilter();
            CompPredDiff[0] += ctx.SinglePredDiff;
            CompPredDiff[1] += ctx.CompPredDiff;
            CompPredDiff[2] += ctx.HybridPredDiff;
            for (int i = 0; i < 4; i++) FilterDiff[i] += ctx.BestFilterDiff[i];
        }
        CopyMvs(miRow, miCol, ctx.Mic.SbType, ctx.Mic);
    }

    /// <summary>update_state_rt.</summary>
    private void UpdateStateFast(ModeContext ctx, int miRow, int miCol, int bsize)
    {
        // C takes the size of the area from the block before it copies the new mode
        int area = Mi.SbType;
        Mi.CopyFrom(ctx.Mic);
        MiExt.CopyFrom(ctx.MiExt);
        if (Cm.Seg.Enabled && (Cpi.Oxcf.AqMode != AqMode.None || Cpi.Roi.Enabled))
        {
            if (Cpi.Oxcf.AqMode == AqMode.CyclicRefresh) Cpi.Cyclic!.UpdateSegment(this, Mi, miRow, miCol, bsize, ctx.Rate, ctx.Dist, Skip);
            else Mi.SegmentId = GetSegmentId(ActiveSegmentMap, bsize, miRow, miCol);
            InitPlaneQuantizers();
        }
        if (Mi.IsInter)
        {
            CountVectorsAndFilter();
            if (Mi.SbType < Block8x8) Mi.Mv = Mi.Bmi[3].Mv;
        }
        if (Cm.UsePrevFrameMvs || !Cm.ErrorResilient) CopyMvs(miRow, miCol, area, Mi);
        Skip = ctx.Skip;
        SkipTxfm[0] = Mi.SegmentId != 0 || Lossless ? (byte)0 : ctx.SkipTxfm[0];
    }

    /// <summary>update_stats.</summary>
    private void CountReferencesAndModes()
    {
        if (Cm.IntraOnlyFrame) return;
        var counts = Cm.Counts;
        int inter = Mi.IsInter ? 1 : 0;
        if (!Cm.Seg.Active(Mi.SegmentId, SegRefFrame))
        {
            counts.IntraInter[IntraInterContext() * 2 + inter]++;
            if (inter != 0)
            {
                int ref0 = Mi.RefFrame[0];
                if (Cm.ReferenceMode == ReferenceModeSelect) counts.CompInter[ReferenceModeContext() * 2 + (Mi.HasSecondRef ? 1 : 0)]++;
                if (Mi.HasSecondRef) counts.CompRef[CompRefContext() * 2 + (Mi.RefFrame[Cm.SignBias[Cm.CompFixedRef] == 0 ? 1 : 0] == Cm.CompVarRef1 ? 1 : 0)]++;
                else
                {
                    counts.SingleRef[SingleRefContext1() * 4 + (ref0 != LastFrame ? 1 : 0)]++;
                    if (ref0 != LastFrame) counts.SingleRef[SingleRefContext2() * 4 + 2 + (ref0 != GoldenFrame ? 1 : 0)]++;
                }
            }
        }
        if (inter == 0 || Cm.Seg.Active(Mi.SegmentId, SegSkip)) return;
        var modes = counts.InterMode.AsSpan(MiExt.ModeContext[Mi.RefFrame[0]] * 4, 4);
        if (Mi.SbType >= Block8x8) modes[Mi.Mode - NearestMv]++;
        else
            for (int y = 0; y < 2; y += Num4x4BlocksHighLookup[Mi.SbType])
                for (int x = 0; x < 2; x += Num4x4BlocksWideLookup[Mi.SbType]) modes[Mi.Bmi[2 * y + x].Mode - NearestMv]++;
    }

    /// <summary>sum_intra_stats.</summary>
    private void CountIntraModes()
    {
        if (Mi.SbType >= Block8x8) Cm.Counts.YMode[SizeGroupLookup[Mi.SbType] * 10 + Mi.Mode]++;
        else
            for (int y = 0; y < 2; y += Num4x4BlocksHighLookup[Mi.SbType])
                for (int x = 0; x < 2; x += Num4x4BlocksWideLookup[Mi.SbType]) Cm.Counts.YMode[Mi.Bmi[2 * y + x].Mode]++;
        Cm.Counts.UvMode[Mi.Mode * 10 + Mi.UvMode]++;
    }

    /// <summary>update_zeromv_cnt.</summary>
    private void CountZeroMvs(int miRow, int miCol, int bsize)
    {
        if (Mi.RefFrame[0] != LastFrame || Mi.SegmentId > 2) return;
        bool still = Math.Abs((int)Mi.Mv[0].Row) < 8 && Math.Abs((int)Mi.Mv[0].Col) < 8;
        int w = Math.Min(Num8x8BlocksWideLookup[bsize], Cm.MiCols - miCol), h = Math.Min(Num8x8BlocksHighLookup[bsize], Cm.MiRows - miRow);
        for (int y = 0; y < h; y++)
            foreach (ref byte n in Cpi.ConsecutiveZeroMv.AsSpan((miRow + y) * Cm.MiCols + miCol, w))
                n = !still ? (byte)0 : n < 255 ? (byte)(n + 1) : n;
    }

    /// <summary>encode_superblock: predicts, transforms and tokenizes one block.</summary>
    private void EncodeBlock(bool output, int miRow, int miCol, int bsize, ModeContext ctx)
    {
        var oxcf = Cpi.Oxcf;
        bool segSkip = Cm.Seg.Active(Mi.SegmentId, SegSkip);
        int size = Math.Max(bsize, Block8x8);
        SkipRecode = !SelectTxSize && Mi.SbType >= Block8x8 && oxcf.AqMode is not (AqMode.Complexity or AqMode.CyclicRefresh) && Sf.AllowSkipRecode;
        if (!SkipRecode && !Sf.UseNonrdPickMode) SkipTxfm = default;
        SkipOptimize = ctx.IsCoded;
        ctx.IsCoded = true;
        UseLp32x32Fdct = Sf.UseLp32x32Fdct;
        SkipEncode = !output && Sf.SkipEncodeFrame && QIndex < IndexSkipThresh;
        if (SkipEncode) return;
        if (!Mi.IsInter)
        {
            Mi.Skip = 1;
            for (int plane = 0; plane < 3; plane++) EncodeIntraPlane(size, plane, true);
            if (output) CountIntraModes();
        }
        else
        {
            for (int r = 0, n = Mi.HasSecondRef ? 2 : 1; r < n; r++) SetupPre(r, RefPicture(Mi.RefFrame[r]), miRow, miCol);
            BuildInterPredictors(size, !(Sf.ReuseInterPredSby && ctx.PredPixelReady != 0) || segSkip ? 0 : 1, 2);
            EncodeInter(size);
        }
        _token = TokenizeSb(TileData.Tokens, _token, !output, segSkip, size);
        if (!output) return;
        var counts = Cm.Counts;
        int max = MaxTxsizeLookup[bsize];
        if (Cm.TxMode == TxModeSelect && Mi.SbType >= Block8x8 && !(Mi.IsInter && Mi.Skip != 0)) counts.TxCounts(max)[TxSizeContext() * (max + 1) + Mi.TxSize]++;
        else if (Mi.IsInter) Mi.TxSize = Math.Min((int)TxModeToBiggestTxSize[Cm.TxMode], max);
        else if (bsize < Block8x8) Mi.TxSize = Tx4x4;
        counts.TxTotals[Mi.TxSize]++;
        counts.TxTotals[Planes[1].UvTxSize(Mi)]++;
        if (Cm.Seg.Enabled && oxcf.AqMode == AqMode.CyclicRefresh) Cpi.Cyclic!.UpdateBlockAfterEncode(Mi, miRow, miCol, bsize);
        if (oxcf.Pass == 0 && Cpi.Svc.TemporalLayerId == 0 && !(Cpi.UseSvc && Cpi.Svc.LayerIsKeyFrame)) CountZeroMvs(miRow, miCol, bsize);
    }

    private void EndBlock()
    {
        CountReferencesAndModes();
        TileData.Tokens[_token++] = new Token(0, Token.EndOfBlock, 0);
    }

    /// <summary>encode_b.</summary>
    private void EncodeB(in TileInfo tile, int miRow, int miCol, bool output, int bsize, ModeContext ctx)
    {
        SetOffsets(tile, miRow, miCol, bsize);
        if (Sf.EnableTplModel && Cpi.Oxcf.AqMode == AqMode.None) RdMult = Cpi.Oxcf.Tuning == VpxTuning.Ssim ? SsimRdMult(bsize, miRow, miCol, CbRdMult) : CbRdMult;
        UpdateState(ctx, miRow, miCol, bsize, output);
        EncodeBlock(output, miRow, miCol, bsize, ctx);
        if (output) EndBlock();
    }

    /// <summary>encode_b_rt.</summary>
    private void EncodeBFast(in TileInfo tile, int miRow, int miCol, bool output, int bsize, ModeContext ctx)
    {
        SetOffsets(tile, miRow, miCol, bsize);
        UpdateStateFast(ctx, miRow, miCol, bsize);
        EncodeBlock(output, miRow, miCol, bsize, ctx);
        EndBlock();
    }

    /// <summary>encode_sb and encode_sb_rt: codes a square with the partition of the tree.</summary>
    private void EncodeSb(in TileInfo tile, int miRow, int miCol, bool output, int bsize, PartitionTree tree, bool fast)
    {
        if (miRow >= Cm.MiRows || miCol >= Cm.MiCols) return;
        int half = Num8x8BlocksWideLookup[bsize] >> 1, ctx = PartitionContext(miRow, miCol, bsize), sub, partition;
        if (fast)
        {
            sub = Grid[GridIndex(miRow, miCol)]!.SbType;
            partition = (int)PartitionLookup[BWidthLog2Lookup[bsize] * BlockSizes + sub];
        }
        else
        {
            partition = tree.Partitioning;
            sub = SubsizeLookup[partition * BlockSizes + bsize];
        }
        if (output) Cm.Counts.Partition[ctx * 4 + partition]++;
        switch (partition)
        {
            case PartitionNone:
                EncodeOne(tile, miRow, miCol, output, sub, tree.None, fast);
                break;
            case PartitionVert:
                EncodeOne(tile, miRow, miCol, output, sub, tree.Vertical[0], fast);
                if (miCol + half < Cm.MiCols && bsize > Block8x8) EncodeOne(tile, miRow, miCol + half, output, sub, tree.Vertical[1], fast);
                break;
            case PartitionHorz:
                EncodeOne(tile, miRow, miCol, output, sub, tree.Horizontal[0], fast);
                if (miRow + half < Cm.MiRows && bsize > Block8x8) EncodeOne(tile, miRow + half, miCol, output, sub, tree.Horizontal[1], fast);
                break;
            default:
                if (bsize == Block8x8)
                {
                    EncodeOne(tile, miRow, miCol, output, Block4x4, tree.LeafSplit!, fast);
                    sub = Block4x4;
                }
                else for (int i = 0; i < 4; i++) EncodeSb(tile, miRow + (i >> 1) * half, miCol + (i & 1) * half, output, bsize - 3, tree.Split[i], fast);
                break;
        }
        if (partition != PartitionSplit || bsize == Block8x8) UpdatePartitionContext(miRow, miCol, sub, bsize);
    }

    private void EncodeOne(in TileInfo tile, int miRow, int miCol, bool output, int bsize, ModeContext ctx, bool fast)
    {
        if (fast) EncodeBFast(tile, miRow, miCol, output, bsize, ctx);
        else EncodeB(tile, miRow, miCol, output, bsize, ctx);
    }
}
