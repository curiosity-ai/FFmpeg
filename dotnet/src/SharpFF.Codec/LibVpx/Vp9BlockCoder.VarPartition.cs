// Port of the partitioning by variances of libvpx vp9/encoder/vp9_encodeframe.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using static SharpFF.Codec.LibVpx.Vp9Const;
using static SharpFF.Codec.LibVpx.Vp9EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>choose_partitioning: divides a superblock by the variances of its averaged difference to the prediction, without coding anything.</summary>
internal sealed partial class Vp9BlockCoder
{
    /// <summary>Var.</summary>
    private struct Var
    {
        public uint Sse;
        public int Sum, Log2Count, Variance;

        public void Set(uint sse, int sum, int log2) => (Sse, Sum, Log2Count) = (sse, sum, log2);

        public void Compute() => Variance = (int)(256u * (Sse - (uint)((long)Sum * Sum >> Log2Count)) >> Log2Count);

        public static Var operator +(in Var a, in Var b) => new() { Sse = a.Sse + b.Sse, Sum = a.Sum + b.Sum, Log2Count = a.Log2Count + 1 };
    }

    /// <summary>partition_variance.</summary>
    private struct VarNode
    {
        public Var None, Horz0, Horz1, Vert0, Vert1;
    }

    /// <summary>
    /// The nested structures v64x64 to v4x4 as a heap: the quarters of node i are nodes 4i+1 to 4i+4. The second tree is for 16x16 blocks that are looked at
    /// again with averages of 4x4 samples.
    /// </summary>
    private readonly VarNode[] _tree = new VarNode[1 + 4 + 16 + 64 + 256], _tree4x4 = new VarNode[1 + 4 + 16 + 64 + 256];
    private readonly bool[] _forceSplit = new bool[21];

    /// <summary>fill_variance_tree.</summary>
    private static void FillVarianceTree(VarNode[] tree, int i)
    {
        ref var n = ref tree[i];
        ref readonly Var a = ref tree[4 * i + 1].None, b = ref tree[4 * i + 2].None, c = ref tree[4 * i + 3].None, d = ref tree[4 * i + 4].None;
        int variance = n.None.Variance;
        n.Horz0 = a + b;
        n.Horz1 = c + d;
        n.Vert0 = a + c;
        n.Vert1 = b + d;
        n.None = n.Vert0 + n.Vert1;
        n.None.Variance = variance;
    }

    /// <summary>set_block_size.</summary>
    private void SetBlockSize(int miRow, int miCol, int bsize)
    {
        if (Cm.MiCols <= miCol || Cm.MiRows <= miRow) return;
        SetModeInfoOffsets(miRow, miCol);
        Mi.SbType = bsize;
    }

    /// <summary>set_vt_partitioning.</summary>
    private bool SetPartitioning(VarNode[] tree, int index, int bsize, int miRow, int miCol, long threshold, int bsizeMin, bool forceSplit)
    {
        ref var n = ref tree[index];
        int half = Num8x8BlocksWideLookup[bsize] / 2;
        bool rows = miRow + half < Cm.MiRows, cols = miCol + half < Cm.MiCols, intra = Cm.IntraOnlyFrame;
        if (forceSplit || bsize < bsizeMin) return false;
        if (intra) n.None.Compute();
        if (bsize > bsizeMin && intra && (bsize > Block32x32 || n.None.Variance > threshold << 4)) return false;
        if (cols && rows && n.None.Variance < threshold)
        {
            SetBlockSize(miRow, miCol, bsize);
            return true;
        }
        if (bsize == bsizeMin) return false;
        if (rows)
        {
            int sub = bsize - 2;
            n.Vert0.Compute();
            n.Vert1.Compute();
            if (n.Vert0.Variance < threshold && n.Vert1.Variance < threshold && Planes[1].BlockSize(sub) < BlockInvalid)
            {
                SetBlockSize(miRow, miCol, sub);
                SetBlockSize(miRow, miCol + half, sub);
                return true;
            }
        }
        if (cols)
        {
            int sub = bsize - 1;
            n.Horz0.Compute();
            n.Horz1.Compute();
            if (n.Horz0.Variance < threshold && n.Horz1.Variance < threshold && Planes[1].BlockSize(sub) < BlockInvalid)
            {
                SetBlockSize(miRow, miCol, sub);
                SetBlockSize(miRow + half, miCol, sub);
                return true;
            }
        }
        return false;
    }

    /// <summary>set_vbp_thresholds.</summary>
    private void SetVarianceThresholds(Span<long> t, int q, int contentState)
    {
        int speed = Cpi.Oxcf.Speed, ac = Cpi.AcDequant(q);
        long b = (Cm.IntraOnlyFrame ? 20 : Sf.VariancePartThreshMult) * ac;
        if (Cm.IntraOnlyFrame)
        {
            (t[0], t[1], t[2], t[3]) = (b, b >> 2, b >> 2, b << 2);
            return;
        }
        if (Cpi.NoiseEstimate.Enabled && Cm.Width >= 640 && Cm.Height >= 480)
        {
            var level = Cpi.NoiseEstimate.ExtractLevel();
            b = level == NoiseLevel.High ? 3 * b : level == NoiseLevel.Medium ? b << 1 : level < NoiseLevel.Low ? 7 * b >> 3 : b;
        }
        // scale_part_thresh_sumdiff
        bool still = contentState is LowSadLowSumdiff or HighSadLowSumdiff or LowVarHighSumdiff;
        if ((speed >= 8 && Cm.Width <= 640 && Cm.Height <= 480) || (speed >= 7 && still)) b = 5 * b >> 2;
        t[0] = b;
        t[2] = b << speed;
        if (Cm.Width >= 1280 && Cm.Height >= 720 && speed < 7) t[2] <<= 1;
        if (Cm.Width <= 352 && Cm.Height <= 288)
        {
            (t[0], t[1], t[2]) = (b >> 3, b >> 1, b << 3);
            int average = Cpi.Rc.AvgFrameQIndex[InterFrame];
            if (average > 220) t[2] <<= 2;
            else if (average > 200) t[2] <<= 1;
        }
        else if (Cm.Width < 1280 && Cm.Height < 720) t[1] = 5 * b >> 2;
        else if (Cm.Width < 1920 && Cm.Height < 1080) t[1] = b << 1;
        else t[1] = 5 * b >> 1;
        if (Sf.Disable16x16PartNonkey) t[2] = long.MaxValue;
    }

    /// <summary>vp9_set_variance_partition_thresholds.</summary>
    public void SetVariancePartitionThresholds(int q, int contentState)
    {
        if (Sf.PartitionSearchType is not (PartitionSearchType.VarBased or PartitionSearchType.Reference)) return;
        SetVarianceThresholds(Cpi.VbpThresholds, q, contentState);
        if (Cm.IntraOnlyFrame) (Cpi.VbpThresholdSad, Cpi.VbpThresholdCopy, Cpi.VbpBsizeMin) = (0, 0, Block8x8);
        else
        {
            int ac = Cpi.AcDequant(q);
            bool small = Cm.Width <= 352 && Cm.Height <= 288;
            Cpi.VbpThresholdSad = small ? 10 : Math.Max(ac << 1, 1000);
            Cpi.VbpBsizeMin = Block16x16;
            Cpi.VbpThresholdCopy = small ? 4000 : Cm.Width <= 640 && Cm.Height <= 360 ? 8000 : Math.Max(ac << 3, 8000);
            if (Cpi.Rc.HighSourceSad || (Cpi.UseSvc && Cpi.Svc.HighSourceSadSuperframe)) Cpi.VbpThresholdSad = Cpi.VbpThresholdCopy = 0;
        }
        Cpi.VbpThresholdMinmax = 15 + (q >> 3);
    }

    /// <summary>compute_minmax_8x8: how much the largest differences of four 8x8 blocks vary.</summary>
    private int MinMaxSpread(in Buf2D s, in Buf2D d, int x16, int y16, int wide, int high)
    {
        int max = 0, min = 255;
        for (int k = 0; k < 4; k++)
        {
            int x = x16 + ((k & 1) << 3), y = y16 + ((k >> 1) << 3), lo = 0, hi = 0;
            if (x >= wide || y >= high) continue;
            Dsp.MinMax8x8(s.Buf, s.Off + y * s.Stride + x, s.Stride, d.Buf, d.Off + y * d.Stride + x, d.Stride, out lo, out hi);
            max = Math.Max(max, hi - lo);
            min = Math.Min(min, hi - lo);
        }
        return max - min;
    }

    /// <summary>fill_variance_4x4avg and fill_variance_8x8avg: the leaves of a node are differences of the averages of squares of n samples.</summary>
    private void FillAverages(VarNode[] tree, int index, int n, in Buf2D s, in Buf2D d, int x0, int y0, int wide, int high, bool key)
    {
        if (n == 8 && !key && !Dsp.High && x0 + 8 < wide && y0 + 8 < high)
        {
            var differences = VpxDsp.AverageDifferences(s.Buf, s.Off + y0 * s.Stride + x0, s.Stride, d.Buf, d.Off + y0 * d.Stride + x0, d.Stride);
            for (int k = 0; k < 4; k++)
            {
                int v = differences[k];
                tree[4 * index + 1 + k].None.Set((uint)(v * v), v, 0);
            }
            return;
        }
        for (int k = 0; k < 4; k++)
        {
            int x = x0 + (k & 1) * n, y = y0 + (k >> 1) * n, sum = 0;
            if (x < wide && y < high)
            {
                int so = s.Off + y * s.Stride + x, dO = d.Off + y * d.Stride + x;
                sum = n == 8 ? Dsp.Avg8x8(s.Buf, so, s.Stride) - (key ? 128 : Dsp.Avg8x8(d.Buf, dO, d.Stride)) : Dsp.Avg4x4(s.Buf, so, s.Stride) - (key ? 128 : Dsp.Avg4x4(d.Buf, dO, d.Stride));
            }
            tree[4 * index + 1 + k].None.Set((uint)(sum * sum), sum, 0);
        }
    }

    /// <summary>skin_sb_split.</summary>
    private bool SplitSkin(bool lowRes, int miRow, int miCol)
    {
        if (Cm.HighBitDepth || lowRes || miCol < 8 || miCol + 8 >= Cm.MiCols || miRow < 8 || miRow + 8 >= Cm.MiRows) return false;
        int skin = 0, other = 0;
        for (int i = 0; i < 8 && other <= 3; i += 2)
            for (int j = 0; j < 8 && other <= 3; j += 2)
                if (Cpi.SkinMap[(miRow + i) * Cm.MiCols + miCol + j] != 0) skin++;
                else other++;
        return skin > 12 && (_forceSplit[0] = true);
    }

    /// <summary>set_low_temp_var_flag.</summary>
    private void SetLowTemporalVariance(ReadOnlySpan<long> t, int refFrame, int miCol, int miRow)
    {
        int limit = Cm.Width > 640 ? 8 : 4, circuit = Sf.ShortCircuitLowTempVar;
        var mv = Mi.Mv[0];
        if (refFrame != LastFrame || !(circuit == 1 || (Math.Abs((int)mv.Col) < limit && Math.Abs((int)mv.Row) < limit))) return;
        ref var root = ref _tree[0];
        switch (Mi.SbType)
        {
            case Block64x64:
                if (root.None.Variance < t[0] >> 1) VarianceLow[0] = 1;
                break;
            case Block64x32:
                if (root.Horz0.Variance < t[0] >> 2) VarianceLow[1] = 1;
                if (root.Horz1.Variance < t[0] >> 2) VarianceLow[2] = 1;
                break;
            case Block32x64:
                if (root.Vert0.Variance < t[0] >> 2) VarianceLow[3] = 1;
                if (root.Vert1.Variance < t[0] >> 2) VarianceLow[4] = 1;
                break;
            default:
                for (int i = 0; i < 4; i++)
                {
                    int r = miRow + (i >> 1) * 4, c = miCol + (i & 1) * 4;
                    if (Cm.MiCols <= c || Cm.MiRows <= r) continue;
                    int size = Grid[GridIndex(r, c)]!.SbType;
                    if (size == Block32x32)
                    {
                        if (_tree[1 + i].None.Variance < (circuit is 1 or 3 ? 5 * t[1] >> 3 : t[1] >> 1)) VarianceLow[i + 5] = 1;
                    }
                    else if (circuit >= 2 && size is Block16x16 or Block32x16 or Block16x32 && circuit >= 2)
                        for (int j = 0; j < 4; j++)
                            if (_tree[5 + 4 * i + j].None.Variance < t[2] >> 8) VarianceLow[(i << 2) + j + 9] = 1;
                }
                break;
        }
    }

    /// <summary>copy_partitioning_helper.</summary>
    private void CopyPartition(byte[] previous, int bsize, int miRow, int miCol)
    {
        if (miRow >= Cm.MiRows || miCol >= Cm.MiCols) return;
        int bs = Num8x8BlocksWideLookup[bsize] >> 1, partition = (int)PartitionLookup[BWidthLog2Lookup[bsize] * BlockSizes + previous[miRow * Cm.MiStride + miCol]], sub = SubsizeLookup[partition * BlockSizes + bsize];
        if (sub < Block8x8 || partition == PartitionNone) SetBlockSize(miRow, miCol, bsize);
        else if (partition == PartitionSplit)
        {
            CopyPartition(previous, sub, miRow, miCol);
            CopyPartition(previous, sub, miRow + bs, miCol);
            CopyPartition(previous, sub, miRow, miCol + bs);
            CopyPartition(previous, sub, miRow + bs, miCol + bs);
        }
        else
        {
            SetBlockSize(miRow, miCol, sub);
            if (partition == PartitionHorz) SetBlockSize(miRow + bs, miCol, sub);
            else SetBlockSize(miRow, miCol + bs, sub);
        }
    }

    /// <summary>copy_partitioning: uses the partition of the last frame.</summary>
    private bool CopyPartitioning(int miRow, int miCol, int segment, int sb)
    {
        int limit = 1;
        if (Cpi.UseSvc)
        {
            if (Cpi.Svc.LayerIsKeyFrame || !Cpi.Svc.NonReferenceFrame) return false;
            limit = 2;
        }
        if (Cpi.Rc.FramesSinceKey <= limit || segment != 0 || Cpi.PrevPartition is not { } previous || Cpi.PrevSegmentId![sb] != 0 || Cpi.CopiedFrameCount![sb] >= Cpi.MaxCopiedFrame) return false;
        CopyPartition(previous, Block64x64, miRow, miCol);
        Cpi.CopiedFrameCount![sb]++;
        Cpi.PrevVarianceLow.AsSpan(sb * 25, 25).CopyTo(VarianceLow);
        return true;
    }

    private void StorePartition(byte[] store, int bsize, int miRow, int miCol)
    {
        if (miRow >= Cm.MiRows || miCol >= Cm.MiCols) return;
        int pos = miRow * Cm.MiStride + miCol, bs = Num8x8BlocksWideLookup[bsize] >> 1;
        int partition = (int)PartitionLookup[BWidthLog2Lookup[bsize] * BlockSizes + Grid[GridIndex(miRow, miCol)]!.SbType], sub = SubsizeLookup[partition * BlockSizes + bsize];
        if (sub < Block8x8 || partition == PartitionNone) store[pos] = (byte)bsize;
        else if (partition == PartitionSplit)
        {
            StorePartition(store, sub, miRow, miCol);
            StorePartition(store, sub, miRow + bs, miCol);
            StorePartition(store, sub, miRow, miCol + bs);
            StorePartition(store, sub, miRow + bs, miCol + bs);
        }
        else
        {
            store[pos] = (byte)sub;
            if (partition == PartitionHorz)
            {
                if (miRow + bs < Cm.MiRows) store[pos + bs * Cm.MiStride] = (byte)sub;
            }
            else if (miCol + bs < Cm.MiCols) store[pos + bs] = (byte)sub;
        }
    }

    /// <summary>update_prev_partition.</summary>
    private void StorePartitioning(int segment, int miRow, int miCol, int sb)
    {
        StorePartition(Cpi.PrevPartition!, Block64x64, miRow, miCol);
        Cpi.PrevSegmentId![sb] = (sbyte)segment;
        VarianceLow.CopyTo(Cpi.PrevVarianceLow.AsSpan(sb * 25, 25));
        Cpi.CopiedFrameCount![sb] = 0;
    }

    /// <summary>chroma_check.</summary>
    private void CheckChroma(int bsize, uint sad, bool key, bool sceneChange)
    {
        if (key) return;
        if (Cpi.Oxcf.Speed > 8 && sad > Cpi.VbpThresholds[1] && (!Cpi.NoiseEstimate.Enabled || Cpi.NoiseEstimate.ExtractLevel() < NoiseLevel.Medium)) return;
        uint limit = sad >> (Cpi.Oxcf.Content == TuneContent.Screen && sceneChange ? 5 : 2);
        for (int i = 1; i <= 2; i++)
        {
            var p = Planes[i];
            int bs = p.BlockSize(bsize);
            uint uv = bs == BlockInvalid ? uint.MaxValue : (uint)PlaneSad(p.Src, p.Dst, bs);
            if (i == 1) ColorSensitivity0 = uv > limit;
            else ColorSensitivity1 = uv > limit;
        }
    }

    private int PlaneSad(in Buf2D a, in Buf2D b, int bs) => Dsp.Sad(a.Buf, a.Off, a.Stride, b.Buf, b.Off, b.Stride, 4 * Num4x4BlocksWideLookup[bs], 4 * Num4x4BlocksHighLookup[bs]);

    /// <summary>avg_source_sad: the change of a superblock from the last source picture.</summary>
    private uint AverageSourceSad(int miRow, int miCol, int sb)
    {
        if (Cm.HighBitDepth) return 0;
        Buf2D s = At(Cpi.Source!, 0, miRow, miCol), l = At(Cpi.LastSource!, 0, miRow, miCol);
        uint sad = (uint)PlaneSad(s, l, Block64x64), var = Dsp.Variance(s.Buf, s.Off, s.Stride, l.Buf, l.Off, l.Stride, 64, 64, out uint sse), sum = sse - var;
        ContentStateSb = sad < 10000 ? sum < 25 ? LowSadLowSumdiff : LowSadHighSumdiff : sum < 25 ? HighSadLowSumdiff : HighSadHighSumdiff;
        if (Cpi.Oxcf.Content != TuneContent.Screen && Cpi.Oxcf.RcMode == RateControlMode.Cbr && var < sse >> 3 && sum > 10000) ContentStateSb = LowVarHighSumdiff;
        else if (sad > 20000) ContentStateSb = VeryHighSad;
        if (Cpi.ContentStateSbFd is { } fd)
        {
            if (sad >= 12000) fd[sb] = 0;
            else if (fd[sb] < 255) fd[sb]++;
        }
        if (sad == 0) ZeroTempSadSource = true;
        return sad;
    }

    /// <summary>choose_partitioning.</summary>
    private void ChoosePartitioning(in TileInfo tile, int miRow, int miCol)
    {
        var (rc, oxcf, svc) = (Cpi.Rc, Cpi.Oxcf, Cpi.Svc);
        Span<int> avg16 = Zeroed(_partAvg16), max16 = Zeroed(_partMax16), min16 = Zeroed(_partMin16);
        Span<bool> downsample = Zeroed(_partDownsample);
        Span<long> t = Zeroed(_partT);
        int max32 = 0, min32 = int.MaxValue, contentState = 0, bsize = Block64x64, refFrame = LastFrame, wide = 64, high = 64;
        bool minmax = true, key = Cm.IntraOnlyFrame, intra = key, screen = oxcf.Content == TuneContent.Screen, sceneChange = rc.HighSourceSad || (Cpi.UseSvc && svc.HighSourceSadSuperframe);
        bool split64 = sceneChange || (screen && Cpi.ComputeSourceSadOnepass && Sf.UseSourceSad && !ZeroTempSadSource), lowRes = Cm.Width <= 352 && Cm.Height <= 288;
        uint sad = uint.MaxValue;
        Buf2D d;
        int sb = (Cm.MiStride >> 3) * (miRow >> 3) + (miCol >> 3);
        SetOffsets(tile, miRow, miCol, Block64x64);
        SetSegmentIndex(miRow, miCol, Block64x64);
        int segment = Mi.SegmentId;
        if (oxcf.Speed >= 8 || (Cpi.UseSvc && svc.NonReferenceFrame)) minmax = false;
        Array.Clear(VarianceLow);
        if (Sf.UseSourceSad && !key)
        {
            contentState = ContentStateSb;
            SkipLowSourceSad = contentState is LowSadLowSumdiff or LowSadHighSumdiff;
            LowvarHighSumdiff = contentState == LowVarHighSumdiff;
            if (Cpi.ContentStateSbFd is { } fd) LastSbHighContent = fd[((Cm.MiCols + 7) >> 3) * (miRow >> 3) + (miCol >> 3)];
            if (SkipLowSourceSad && Sf.CopyPartition && !split64 && CopyPartitioning(miRow, miCol, segment, sb))
            {
                SbUseMvPart = true;
                return;
            }
        }
        SetVarianceThresholds(t, oxcf.AqMode == AqMode.CyclicRefresh && Cm.Seg.Enabled && Boosted(segment) ? Cm.Seg.QIndex(segment, Cm.BaseQIndex) : Cm.BaseQIndex, contentState);
        if (screen && split64) t[1] = 3 * t[1] >> 2;
        long threshold4x4 = oxcf.Speed < 8 ? t[1] << 1 : long.MaxValue;
        if (MbToRightEdge < 0) wide += MbToRightEdge >> 3;
        if (MbToBottomEdge < 0) high += MbToBottomEdge >> 3;
        var p = Planes[0];
        var s = p.Src;
        _forceSplit[0] = split64;
        if (key) d = new Buf2D(_flat, 0, 0);
        else
        {
            var last = RefPicture(LastFrame);
            var golden = RefPicture(GoldenFrame);
            bsize = Block32x32 + (miCol + 4 < Cm.MiCols ? 2 : 0) + (miRow + 4 < Cm.MiRows ? 1 : 0);
            uint sadGolden = uint.MaxValue;
            if (oxcf.Speed < 8 && golden != last && (Cpi.RefFrameFlags & GoldFlag) != 0) sadGolden = (uint)PlaneSad(s, At(golden, 0, miRow, miCol), bsize);
            Mi.RefFrame[0] = LastFrame;
            if (oxcf.LagInFrames > 0 && oxcf.RcMode == RateControlMode.Vbr && rc.IsSrcFrameAltRef)
            {
                last = RefPicture(AltrefFrame);
                Mi.RefFrame[0] = AltrefFrame;
                sadGolden = uint.MaxValue;
            }
            SetupPre(0, last, miRow, miCol);
            (Mi.RefFrame[1], Mi.SbType, Mi.InterpFilter) = (NoRefFrame, Block64x64, Bilinear);
            Mi.Mv[0] = default;
            if (oxcf.Speed >= 8 && !lowRes && ContentStateSb != VeryHighSad) sad = (uint)PlaneSad(s, p.Pre[0], bsize);
            else
            {
                sad = (uint)IntProMotionEstimation(bsize, default);
                SbUseMvPart = true;
                (SbMvColPart, SbMvRowPart) = (Mi.Mv[0].Col, Mi.Mv[0].Row);
                if (screen && svc.HighNumBlocksWithMotion && !ZeroTempSadSource && Cm.Width > 640 && Cm.Height > 480)
                {
                    int r = Math.Abs(SbMvRowPart), c = Math.Abs(SbMvColPart);
                    if (((r >= 48 && c <= 8) || (c >= 48 && r <= 8)) && sad < 100000)
                    {
                        minmax = false;
                        t[2] = long.MaxValue;
                    }
                }
            }
            uint sadLast = sad;
            if (sadGolden < (Sf.ShortCircuitLowTempVar != 0 ? sad * 7 >> 3 : sad))
            {
                SetupPre(0, golden, miRow, miCol);
                Mi.RefFrame[0] = refFrame = GoldenFrame;
                Mi.Mv[0] = default;
                sad = sadGolden;
            }
            else PredMv[LastFrame] = Mi.Mv[0];
            BuildInterPredictors(Block64x64, 0, 2);
            if (Cpi.UseSkinDetection) SbIsSkin = SplitSkin(lowRes, miRow, miCol);
            d = p.Dst;
            if (segment == 0 && sad < Cpi.VbpThresholdSad && miCol + 4 < Cm.MiCols && miRow + 4 < Cm.MiRows)
            {
                SetBlockSize(miRow, miCol, Block64x64);
                VarianceLow[0] = 1;
                CheckChroma(bsize, sad, key, sceneChange);
                if (Sf.CopyPartition) StorePartitioning(segment, miRow, miCol, sb);
                return;
            }
            if (Sf.CopyPartition && sadLast < Cpi.VbpThresholdCopy && CopyPartitioning(miRow, miCol, segment, sb))
            {
                CheckChroma(bsize, sad, key, sceneChange);
                return;
            }
        }
        for (int i = 0; i < 4; i++)
        {
            _forceSplit[i + 1] = false;
            (avg16[i], max16[i], min16[i]) = (0, 0, int.MaxValue);
            for (int j = 0; j < 4; j++)
            {
                int x = ((i & 1) << 5) + ((j & 1) << 4), y = ((i >> 1) << 5) + ((j >> 1) << 4), ij = 4 * i + j, node = 5 + ij;
                _forceSplit[node] = downsample[ij] = false;
                ref var n = ref _tree[node].None;
                if (!key)
                {
                    FillAverages(_tree, node, 8, s, d, x, y, wide, high, key);
                    FillVarianceTree(_tree, node);
                    n.Compute();
                    avg16[i] += n.Variance;
                    min16[i] = Math.Min(min16[i], n.Variance);
                    max16[i] = Math.Max(max16[i], n.Variance);
                    if (n.Variance > t[2] || (minmax && n.Variance > t[1] && !Boosted(segment)
                        && MinMaxSpread(s, d, x, y, wide, high) > (ContentStateSb == VeryHighSad ? Cpi.VbpThresholdMinmax << 1 : Cpi.VbpThresholdMinmax)))
                        _forceSplit[node] = _forceSplit[i + 1] = _forceSplit[0] = true;
                }
                if (key || (lowRes && n.Variance > threshold4x4))
                {
                    _forceSplit[node] = false;
                    downsample[ij] = true;
                    var tree = key ? _tree : _tree4x4;
                    for (int k = 0; k < 4; k++) FillAverages(tree, 4 * node + 1 + k, 4, s, d, x + ((k & 1) << 3), y + ((k >> 1) << 3), wide, high, key);
                }
            }
        }
        var noise = Cpi.NoiseEstimate.Enabled ? Cpi.NoiseEstimate.ExtractLevel() : NoiseLevel.Low;
        int avg32 = 0;
        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                int node = 5 + 4 * i + j;
                if (!downsample[4 * i + j]) continue;
                var tree = key ? _tree : _tree4x4;
                for (int m = 0; m < 4; m++) FillVarianceTree(tree, 4 * node + 1 + m);
                FillVarianceTree(tree, node);
                tree[node].None.Compute();
                if (tree[node].None.Variance > t[2]) _forceSplit[node] = _forceSplit[i + 1] = _forceSplit[0] = true;
            }
            FillVarianceTree(_tree, i + 1);
            if (_forceSplit[i + 1]) continue;
            ref var n = ref _tree[i + 1].None;
            n.Compute();
            max32 = Math.Max(max32, n.Variance);
            min32 = Math.Min(min32, n.Variance);
            if (n.Variance > t[1] || (!key && n.Variance > t[1] >> 1 && n.Variance > avg16[i] >> 1)
                || (!key && noise < NoiseLevel.Low && Cm.Height <= 360 && max16[i] - min16[i] > t[1] >> 1 && max16[i] > t[1]))
                _forceSplit[i + 1] = _forceSplit[0] = true;
            avg32 += n.Variance;
        }
        if (!_forceSplit[0])
        {
            FillVarianceTree(_tree, 0);
            ref var n = ref _tree[0].None;
            n.Compute();
            if (!key && (noise >= NoiseLevel.Medium ? n.Variance > 9 * avg32 >> 5 : max32 - min32 > 3 * (t[0] >> 3) && max32 > t[0] >> 1)) _forceSplit[0] = true;
        }
        if (miCol + 8 > Cm.MiCols || miRow + 8 > Cm.MiRows || !SetPartitioning(_tree, 0, Block64x64, miRow, miCol, t[0], Block16x16, _forceSplit[0]))
            for (int i = 0; i < 4; i++)
            {
                int r32 = miRow + ((i >> 1) << 2), c32 = miCol + ((i & 1) << 2);
                if (SetPartitioning(_tree, 1 + i, Block32x32, r32, c32, t[1], Block16x16, _forceSplit[i + 1])) continue;
                for (int j = 0; j < 4; j++)
                {
                    int r16 = r32 + ((j >> 1) << 1), c16 = c32 + ((j & 1) << 1), node = 5 + 4 * i + j;
                    var tree = !key && downsample[4 * i + j] ? _tree4x4 : _tree;
                    if (SetPartitioning(tree, node, Block16x16, r16, c16, t[2], Cpi.VbpBsizeMin, _forceSplit[node])) continue;
                    for (int k = 0; k < 4; k++)
                    {
                        int r8 = r16 + (k >> 1), c8 = c16 + (k & 1);
                        if (!intra) SetBlockSize(r8, c8, Block8x8);
                        else if (!SetPartitioning(tree, 4 * node + 1 + k, Block8x8, r8, c8, t[3], Block8x8, false)) SetBlockSize(r8, c8, Block4x4);
                    }
                }
            }
        if (!intra && Sf.CopyPartition) StorePartitioning(segment, miRow, miCol, sb);
        // C sees the block set last here, as this does
        if (Sf.ShortCircuitLowTempVar != 0) SetLowTemporalVariance(t, refFrame, miCol, miRow);
        CheckChroma(bsize, sad, key, sceneChange);
    }
}
