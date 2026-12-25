// Port of the frame level of libvpx vp9/encoder/vp9_encodeframe.c, of vp9_quantize.c, vp9_rd.c and of the segment and context model functions of
// vp9_encoder.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using static FFmpeg.Codec.LibVpx.Vp9Const;

namespace FFmpeg.Codec.LibVpx;

/// <summary>vpx_roi_map_t: quantizer, filter level, skipping and reference of the segments an application marks.</summary>
internal sealed class Vp9Roi
{
    /// <summary>FRAMES_NO_SKIPPING_AFTER_KEY.</summary>
    public const int FramesNoSkippingAfterKey = 20;
    public bool Enabled;
    public byte[] Map = [];
    public readonly int[] DeltaQ = new int[MaxSegments], DeltaLf = new int[MaxSegments], Skip = new int[MaxSegments], RefFrame = new int[MaxSegments];
}

internal sealed partial class Vp9Encoder
{
    private readonly Vp9Quantizer[] _lumaQuantizers = new Vp9Quantizer[QIndexRange], _chromaQuantizers = new Vp9Quantizer[QIndexRange];

    // --- quantizers and rate distortion ---

    public Vp9Quantizer Quantizer(int plane, int q) => (plane == 0 ? _lumaQuantizers : _chromaQuantizers)[q];

    public int AcDequant(int q) => _lumaQuantizers[q].Dequant[1];

    /// <summary>vp9_init_quantizer.</summary>
    private void InitQuantizers()
    {
        for (int q = 0; q < QIndexRange; q++)
        {
            (_lumaQuantizers[q] ??= new()).Set(q, Cm.DcQuant(q, Cm.YDcDeltaQ), Cm.AcQuant(q, 0), Cm.BitDepth, Oxcf.Sharpness);
            (_chromaQuantizers[q] ??= new()).Set(q, Cm.DcQuant(q, Cm.UvDcDeltaQ), Cm.AcQuant(q, Cm.UvAcDeltaQ), Cm.BitDepth, Oxcf.Sharpness);
        }
    }

    /// <summary>vp9_set_quantizer.</summary>
    private void SetQuantizer(int q)
    {
        Cm.BaseQIndex = q;
        Cm.YDcDeltaQ = Cm.UvDcDeltaQ = Cm.UvAcDeltaQ = 0;
        if (Oxcf.DeltaQUv == 0) return;
        Cm.UvDcDeltaQ = Cm.UvAcDeltaQ = Oxcf.DeltaQUv;
        InitQuantizers();
    }

    /// <summary>vp9_quantizer_to_qindex.</summary>
    public static int QuantizerToQIndex(int quantizer) => quantizer <= 61 ? 4 * quantizer : quantizer == 62 ? 249 : 255;

    /// <summary>vp9_compute_rd_mult_based_on_qindex.</summary>
    public int RdMultOfQIndex(int q)
    {
        int dc = Cm.DcQuant(q, 0), mult = dc * dc;
        double factor = Cm.FrameType == KeyFrame ? 4.35 + 0.001 * q : !Rc.IsSrcFrameAltRef && (RefreshGoldenFrame || RefreshAltRefFrame) ? 4.25 + 0.001 * q : 4.15 + 0.001 * q;
        mult = (int)((double)mult * factor * 1.0);
        if (Cm.BitDepth == 10) mult = (mult + 8) >> 4;
        else if (Cm.BitDepth == 12) mult = (mult + 128) >> 8;
        return Math.Max(mult, 1);
    }

    /// <summary>modulate_rdmult.</summary>
    private int ModulateRdMult(int mult)
    {
        if (Oxcf.Pass != 2 || Cm.FrameType == KeyFrame) return mult;
        ReadOnlySpan<byte> typeFactor = [128, 144, 128, 128, 144, 144], boostFactor = [64, 32, 32, 32, 24, 16, 12, 12, 8, 8, 4, 4, 2, 2, 1, 0];
        var gf = TwoPass.GfGroup;
        int boost = Math.Min(15, (MultiLayerArf ? gf.GfuBoost[gf.Index] : Rc.GfuBoost) / 100);
        long m = (long)mult * typeFactor[gf.Update[gf.Index]] >> 7;
        m += m * boostFactor[boost] >> 7;
        return (int)m;
    }

    /// <summary>vp9_compute_rd_mult.</summary>
    public int ComputeRdMult(int q)
    {
        if (VTrace.On) VTrace.W($"rm q{q} {RdMultOfQIndex(q)} ty{(Cm.FrameType == KeyFrame ? 0 : 1)} ov{(Rc.IsSrcFrameAltRef ? 1 : 0)} g{(RefreshGoldenFrame ? 1 : 0)} a{(RefreshAltRefFrame ? 1 : 0)} i{TwoPass.GfGroup.Index} ut{(int)TwoPass.GfGroup.Update[TwoPass.GfGroup.Index]} gb{Rc.GfuBoost}"); // VTRACE
        return ModulateRdMult(RdMultOfQIndex(q));
    }

    /// <summary>vp9_get_adaptive_rdmult.</summary>
    public int AdaptiveRdMult(double beta)
    {
        int mult = RdMultOfQIndex(Cm.BaseQIndex);
        return ModulateRdMult(Math.Max((int)((double)mult / beta), 1));
    }

    // --- the area of a letterboxed picture ---

    /// <summary>vp9_internal_image_edge.</summary>
    public bool InternalImageEdge() => Oxcf.Pass == 2 && (TwoPass.ThisFrameStats.InactiveZoneRows > 0 || TwoPass.ThisFrameStats.InactiveZoneCols > 0);

    /// <summary>vp9_active_h_edge.</summary>
    public bool ActiveHEdge(int miRow, int step) => ActiveEdge(miRow, step, Cm.MiRows, TwoPass.ThisFrameStats.InactiveZoneRows);

    /// <summary>vp9_active_v_edge.</summary>
    public bool ActiveVEdge(int miCol, int step) => ActiveEdge(miCol, step, Cm.MiCols, TwoPass.ThisFrameStats.InactiveZoneCols);

    /// <summary>vp9_active_edge_sb.</summary>
    public bool ActiveEdge(int miRow, int miCol) => ActiveHEdge(miRow, MiBlockSize) || ActiveVEdge(miCol, MiBlockSize);

    private bool ActiveEdge(int pos, int step, int size, double inactive)
    {
        int first = 0, last = size;
        if (Oxcf.Pass == 2)
        {
            first += (int)(inactive * 2);
            last -= (int)(inactive * 2);
            last = Math.Max(first, last);
        }
        return (first >= pos && first < pos + step) || (last >= pos && last < pos + step);
    }

    // --- segments an application asked for ---

    /// <summary>apply_active_map: there is never one, but C still clears the segment it would use on every intra frame.</summary>
    private void ApplyActiveMap()
    {
        const int inactive = 7;
        if (Cm.IntraOnlyFrame) _activeMapUpdate = true;
        if (!_activeMapUpdate) return;
        var seg = Cm.Seg;
        seg.DisableFeature(inactive, SegSkip);
        seg.DisableFeature(inactive, SegAltLf);
        if (seg.Enabled) seg.UpdateData = seg.UpdateMap = true;
        _activeMapUpdate = false;
    }

    private bool _activeMapUpdate;

    /// <summary>vp9_set_roi_map; false when the values are out of range.</summary>
    public bool SetRoiMap(ReadOnlySpan<byte> map, int rows, int cols, ReadOnlySpan<int> deltaQ, ReadOnlySpan<int> deltaLf, ReadOnlySpan<int> skip, ReadOnlySpan<int> refFrame)
    {
        if (rows != Cm.MiRows || cols != Cm.MiCols) return false;
        if (deltaQ.ContainsAnyExceptInRange(-63, 63) || deltaLf.ContainsAnyExceptInRange(-63, 63) || refFrame.ContainsAnyExceptInRange(-3, 3) || skip.ContainsAnyExceptInRange(-1, 1)) return false;
        if (map.IsEmpty || (!deltaQ.ContainsAnyExcept(0) && !deltaLf.ContainsAnyExcept(0) && !skip.ContainsAnyExcept(0) && !refFrame.ContainsAnyExcept(-1)))
        {
            Cm.Seg.Disable();
            Roi.Enabled = false;
            return true;
        }
        if (Roi.Map.Length != rows * cols) Roi.Map = new byte[rows * cols];
        map[..(rows * cols)].CopyTo(Roi.Map);
        deltaQ.CopyTo(Roi.DeltaQ);
        deltaLf.CopyTo(Roi.DeltaLf);
        skip.CopyTo(Roi.Skip);
        refFrame.CopyTo(Roi.RefFrame);
        Roi.Enabled = true;
        return true;
    }

    /// <summary>apply_roi_map.</summary>
    private void ApplyRoiMap()
    {
        if (Oxcf.Mode != EncodeMode.Realtime || Oxcf.Speed < 5 || !Roi.Enabled) return;
        var seg = Cm.Seg;
        seg.Enable();
        seg.ClearAll();
        seg.AbsDelta = false;
        Roi.Map.CopyTo(SegmentationMap.AsSpan());
        for (int i = 0; i < MaxSegments; i++)
        {
            int q = Math.Sign(Roi.DeltaQ[i]) * QuantizerToQIndex(Math.Abs(Roi.DeltaQ[i])), r = Roi.RefFrame[i];
            if (q != 0) SetFeature(i, SegAltQ, q);
            if (Roi.DeltaLf[i] != 0) SetFeature(i, SegAltLf, Roi.DeltaLf[i]);
            if (Roi.Skip[i] != 0) SetFeature(i, SegSkip, 0);
            if (r < 0 || (r == AltrefFrame && Sf.UseNonrdPickMode) || (r == GoldenFrame && (RefFrameFlags & GoldFlag) == 0)) continue;
            SetFeature(i, SegRefFrame, r == GoldenFrame && Rc.FramesSinceGolden == 0 ? LastFrame : r);
        }

        void SetFeature(int segment, int feature, int value)
        {
            seg.EnableFeature(segment, feature);
            seg.Set(segment, feature, value);
        }
    }

    // --- does backward adaptation pay? ---

    /// <summary>compute_context_model_thresh.</summary>
    private int ContextModelThreshold()
    {
        int size = (Cm.Width * Cm.Height) >> 10, bitrate = (int)(Oxcf.TargetBandwidth >> 10);
        return ((128 * size - 8 * bitrate) * (Cm.BaseQIndex + (MaxQ >> 1))) >> 9;
    }

    /// <summary>compute_context_model_diff.</summary>
    private int ContextModelDifference()
    {
        var (pre, cur, n) = (Cm.FrameContexts[Cm.FrameContextIdx], Cm.Fc, Cm.Counts);
        int diff = Difference(n.YMode, pre.YMode, cur.YMode, 10) + Difference(n.UvMode, pre.UvMode, cur.UvMode, 10) + Difference(n.Partition, pre.Partition, cur.Partition, 4)
            + Difference(n.Coef, pre.Coef, cur.Coef, 4) + Difference(n.SwitchableInterp, pre.SwitchableInterp, cur.SwitchableInterp, 3)
            + Difference(n.InterMode, pre.InterMode, cur.InterMode, 4) + Difference(n.IntraInter, pre.IntraInter, cur.IntraInter, 2)
            + Difference(n.CompInter, pre.CompInter, cur.CompInter, 2) + Difference(n.SingleRef, pre.SingleRef, cur.SingleRef, 2) + Difference(n.CompRef, pre.CompRef, cur.CompRef, 2)
            + Difference(n.Tx32, pre.Tx32, cur.Tx32, 4) + Difference(n.Tx16, pre.Tx16, cur.Tx16, 3) + Difference(n.Tx8, pre.Tx8, cur.Tx8, 2) + Difference(n.Skip, pre.Skip, cur.Skip, 2);
        diff += MvPart(MvProb.Joints, 0, 1, 4);
        for (int i = 0; i < 2; i++)
        {
            int p = MvProb.Comp + i * MvProb.CompSize, c = MvProb.CComp + i * MvProb.CCompSize;
            diff += MvPart(p + MvProb.Sign, c + MvProb.CSign, 1, 2) + MvPart(p + MvProb.Class, c + MvProb.CClass, 1, MvProb.Classes) + MvPart(p + MvProb.Class0, c + MvProb.CClass0, 1, 2)
                + MvPart(p + MvProb.Bits, c + MvProb.CBits, MvProb.OffsetBits, 2) + MvPart(p + MvProb.Class0Fp, c + MvProb.CClass0Fp, 2, 4) + MvPart(p + MvProb.Fp, c + MvProb.CFp, 1, 4)
                + MvPart(p + MvProb.Class0Hp, c + MvProb.CClass0Hp, 1, 2) + MvPart(p + MvProb.Hp, c + MvProb.CHp, 1, 2);
        }
        return -diff;

        int MvPart(int prob, int count, int sets, int symbols) =>
            Difference(n.Mv.AsSpan(count, sets * symbols), pre.Mv.AsSpan(prob, sets * (symbols - 1)), cur.Mv.AsSpan(prob, sets * (symbols - 1)), symbols);
    }

    /// <summary>For sets of <paramref name="symbols"/> counts: each count times the change of its probability; the last symbol has 255 less the last one.</summary>
    private static int Difference(ReadOnlySpan<uint> counts, ReadOnlySpan<byte> pre, ReadOnlySpan<byte> cur, int symbols)
    {
        int diff = 0;
        for (; counts.Length >= symbols; counts = counts[symbols..], pre = pre[(symbols - 1)..], cur = cur[(symbols - 1)..])
        {
            for (int i = 0; i < symbols - 1; i++) diff += (int)counts[i] * (pre[i] - cur[i]);
            diff += (int)counts[symbols - 1] * (cur[symbols - 2] - pre[symbols - 2]);
        }
        return diff;
    }

    // --- a frame ---

    /// <summary>vp9_init_tile_data.</summary>
    private void InitTileData()
    {
        int rows = 1 << Cm.Log2TileRows, cols = 1 << Cm.Log2TileCols;
        if (TileData.Length < rows * cols)
        {
            TileData = new Vp9TileData[rows * cols];
            foreach (ref var t in TileData.AsSpan())
            {
                t = new();
                Array.Fill(t.ThreshFreqFact, 32);
                Array.Fill(t.ThreshFreqFactPrev, 32);
                for (int i = 0; i < t.ModeMap.Length; i++) t.ModeMap[i] = (sbyte)(i % Vp9TileData.MaxModes);
            }
        }
        for (int row = 0; row < rows; row++)
            for (int col = 0; col < cols; col++)
            {
                var t = TileData[row * cols + col];
                t.Tile = Cm.Tile(row, col);
                t.AllocateTokens();
                if (!Sf.AdaptiveRdThreshRowMt) continue;
                int size = (((t.Tile.MiRowEnd - t.Tile.MiRowStart + 7) >> 3) + 1) * BlockSizes * Vp9TileData.MaxModes;
                if (t.RowThreshFreqFact.Length >= size) continue;
                t.RowThreshFreqFact = new int[size];
                Array.Fill(t.RowThreshFreqFact, 32);
            }
    }

    private int SelectTxMode()
    {
        if (X.Lossless) return Only4x4;
        if (Cm.FrameType == KeyFrame && Sf.UseNonrdPickMode) return Allow16x16;
        return Sf.TxSizeSearchMethod == Vp9SpeedFeatures.UseLargestAll ? Allow32x32 : TxModeSelect;
    }

    /// <summary>encode_frame_internal.</summary>
    private void EncodeFrameInternal()
    {
        var x = X;
        var cm = Cm;
        x.Grid = cm.MiGrid;
        x.GridPos = cm.MiOrigin;
        x.Grid[cm.MiOrigin] = x.Mi = cm.MiPool[cm.MiOrigin];
        cm.Counts.Clear();
        Array.Clear(x.CoefCounts);
        Array.Clear(x.CompPredDiff);
        Array.Clear(x.FilterDiff);
        x.Lossless = cm.BaseQIndex == 0 && cm.YDcDeltaQ == 0 && cm.UvDcDeltaQ == 0 && cm.UvAcDeltaQ == 0;
        x.Optimize = Sf.OptimizeCoefficients && Oxcf.Pass != 1 && !x.Lossless;
        x.Sharpness = Oxcf.Sharpness;
        x.AdjustRdMultBySegment = Oxcf.AqMode == AqMode.Variance;
        cm.TxMode = SelectTxMode();
        x.InitPlaneQuantizers();
        x.InitializeRdConsts();
        x.InitializeMeConsts(cm.BaseQIndex);
        x.SetupSource(Source!, 0, 0);
        if (VTrace.On) VTrace.W($"ef mode{(int)cm.ReferenceMode} comp{(AllowCompInterInter ? 1 : 0)} if{cm.InterpFilter} ip{cm.Fc.IntraInter[0]},{cm.Fc.SingleRef[0]},{cm.Fc.CompInter[0]},{cm.Fc.SwitchableInterp[0]} sk{cm.Fc.Skip[0]} sb{cm.SignBias[1]}{cm.SignBias[2]}{cm.SignBias[3]} ctx{cm.FrameContextIdx} tx{cm.TxMode}"); // VTRACE
        foreach (var c in cm.AboveContext) Array.Clear(c);
        Array.Clear(cm.AboveSegContext);
        cm.UsePrevFrameMvs = !cm.ErrorResilient && cm.Width == cm.LastWidth && cm.Height == cm.LastHeight && !cm.IntraOnly && cm.LastShowFrame;
        cm.HasPrevMi = cm.UsePrevFrameMvs;
        x.QuantFp = Sf.UseQuantFp;
        x.SkipTxfm = default;
        int gop = TwoPass.GfGroup.Index;
        if (Sf.UseNonrdPickMode)
        {
            for (int i = 0; i < 3; i++) x.Planes[i].Use(x.Root.None.Coefs[i]);
            Array.Clear(x.ZcoeffBlk);
            if (cm.FrameType != KeyFrame && Rc.FramesSinceGolden == 0 && !(Oxcf.LagInFrames > 0 && Oxcf.RcMode == RateControlMode.Vbr) && !UseSvc) RefFrameFlags &= ~GoldFlag;
        }
        else if (gop != 0 && gop < TplModel.MaxGopSize && Sf.EnableTplModel && Tpl.Stats[gop].IsValid)
        {
            var tpl = Tpl.Stats[gop];
            long intra = 0, dependent = 0;
            for (int row = 0; row < cm.MiRows; row++)
                foreach (ref var b in tpl.Blocks.AsSpan(row * tpl.Stride, cm.MiCols))
                {
                    intra += b.IntraCost;
                    dependent += b.McDepCost;
                }
            Rd.R0 = (double)intra / dependent;
        }
        InitTileData();
        for (int i = 0; i < 1 << (cm.Log2TileRows + cm.Log2TileCols); i++) x.EncodeTile(TileData[i]);
        Sf.SkipEncodeFrame = false;
        if (Sf.SkipEncodeSb)
        {
            uint intra = 0, inter = 0;
            for (int i = 0; i < 4; i++)
            {
                intra += cm.Counts.IntraInter[2 * i];
                inter += cm.Counts.IntraInter[2 * i + 1];
            }
            Sf.SkipEncodeFrame = intra << 2 < inter && cm.FrameType != KeyFrame && cm.ShowFrame;
        }
    }

    /// <summary>vp9_encode_frame.</summary>
    private void EncodeFrame()
    {
        var cm = Cm;
        Rd.PredictionTypeThreshesPrev.CopyTo(Rd.PredictionTypeThreshes);
        Rd.FilterThreshesPrev.CopyTo(Rd.FilterThreshes);
        foreach (var t in TileData) t.ThreshFreqFactPrev.CopyTo(t.ThreshFreqFact);
        cm.InterpFilter = Sf.DefaultInterpFilter;
        if (!cm.IntraOnlyFrame)
        {
            AllowCompInterInter = cm.SignBias[GoldenFrame] != cm.SignBias[LastFrame] || cm.SignBias[AltrefFrame] != cm.SignBias[LastFrame];
            if (AllowCompInterInter) cm.SetupCompoundReferences();
        }
        if (Sf.FrameParameterUpdate)
        {
            int type = cm.IntraOnlyFrame ? IntraFrame : Rc.IsSrcFrameAltRef && RefreshGoldenFrame ? AltrefFrame : RefreshGoldenFrame || RefreshAltRefFrame ? GoldenFrame : LastFrame;
            var modes = Rd.PredictionTypeThreshes.AsSpan(type * 3, 3);
            var filters = Rd.FilterThreshes.AsSpan(type * 4, 4);
            bool altRef = type == AltrefFrame;
            cm.ReferenceMode = altRef || !AllowCompInterInter || modes[SingleReference] > modes[ReferenceModeSelect] ? SingleReference : ReferenceModeSelect;
            if (cm.InterpFilter == Switchable)
            {
                if (!altRef && filters[1] > filters[0] && filters[1] > filters[2] && filters[1] > filters[3]) cm.InterpFilter = EightTapSmooth;
                else if (filters[2] > filters[0] && filters[2] > filters[3]) cm.InterpFilter = EightTapSharp;
                else if (filters[0] > filters[3]) cm.InterpFilter = EightTap;
            }
            EncodeFrameInternal();
            for (int i = 0; i < 3; i++) modes[i] = (modes[i] + X.CompPredDiff[i] / cm.MbCount) / 2;
            for (int i = 0; i < 4; i++) filters[i] = (filters[i] + X.FilterDiff[i] / cm.MbCount) / 2;
            DropUnusedReferenceMode();
            if (cm.TxMode == TxModeSelect) NarrowTxMode();
        }
        else
        {
            cm.ReferenceMode = AllowCompInterInter && Sf.UseCompoundNonrdPickmode && Rc.AltRefGfGroup && !Rc.IsSrcFrameAltRef && cm.FrameType != KeyFrame ? ReferenceModeSelect : SingleReference;
            EncodeFrameInternal();
            DropUnusedReferenceMode();
        }
        var seg = cm.Seg;
        if (seg.Enabled && Oxcf.AqMode != AqMode.None && (seg.UpdateMap || seg.UpdateData))
        {
            int sum = 0;
            for (int row = 0; row < cm.MiRows; row++)
                foreach (var mi in cm.MiGrid.AsSpan(cm.MiOrigin + row * cm.MiStride, cm.MiCols)) sum += seg.Get(mi!.SegmentId, SegAltQ);
            seg.AqAvOffset = sum / (cm.MiRows * cm.MiCols);
        }
    }

    private void DropUnusedReferenceMode()
    {
        if (Cm.ReferenceMode != ReferenceModeSelect) return;
        uint single = 0, compound = 0;
        var counts = Cm.Counts.CompInter;
        for (int i = 0; i < 5; i++)
        {
            single += counts[2 * i];
            compound += counts[2 * i + 1];
        }
        if (compound == 0) Cm.ReferenceMode = SingleReference;
        else if (single == 0) Cm.ReferenceMode = CompoundReference;
        else return;
        Array.Clear(counts);
    }

    /// <summary>Signals one transform size limit for the frame when the blocks used no more than that.</summary>
    private void NarrowTxMode()
    {
        var (t8, t16, t32) = (Cm.Counts.Tx8, Cm.Counts.Tx16, Cm.Counts.Tx32);
        uint n4 = 0, n8 = 0, n8Limited = 0, n16 = 0, n16Limited = 0, n32 = 0;
        for (int i = 0; i < 2; i++)
        {
            n4 += t32[4 * i] + t16[3 * i] + t8[2 * i];
            n8Limited += t32[4 * i + 1] + t16[3 * i + 1];
            n8 += t8[2 * i + 1];
            n16 += t16[3 * i + 2];
            n16Limited += t32[4 * i + 2];
            n32 += t32[4 * i + 3];
        }
        if (n4 == 0 && n16Limited == 0 && n16 == 0 && n32 == 0) Limit(Allow8x8, Tx8x8);
        else if (n8 == 0 && n16 == 0 && n8Limited == 0 && n16Limited == 0 && n32 == 0) Limit(Only4x4, Tx4x4);
        else if (n8Limited == 0 && n16Limited == 0 && n4 == 0) Cm.TxMode = Allow32x32;
        else if (n32 == 0 && n8Limited == 0 && n4 == 0) Limit(Allow16x16, Tx16x16);

        void Limit(int mode, int max)
        {
            Cm.TxMode = mode;
            for (int row = 0; row < Cm.MiRows; row++)
                foreach (var mi in Cm.MiGrid.AsSpan(Cm.MiOrigin + row * Cm.MiStride, Cm.MiCols)) mi!.TxSize = Math.Min(mi.TxSize, max);
        }
    }
}
