// Port of libvpx vp9/encoder/vp9_aq_cyclicrefresh.{c,h} (BSD-3-Clause; Copyright (c) 2014 The WebM project authors).
using static SharpFF.Codec.LibVpx.Vp9Const;
using static SharpFF.Codec.LibVpx.Vp9EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>
/// CYCLIC_REFRESH: adaptive quantization of low delay video. A part of each frame, moving from frame to frame, is coded with a finer quantizer, instead of key frames
/// that would need many bits at once. Segments 1 and 2 are refreshed.
/// </summary>
internal sealed class Vp9CyclicRefresh(Vp9Encoder cpi, int units)
{
    public int PercentRefresh, ActualSegment1Blocks, ActualSegment2Blocks, RdMult, CounterMaxQSceneChange;
    public bool Apply;
    private int _maxQDeltaPercent, _sbIndex, _timeForRefresh, _targetBlocks, _rateBoostFactor;
    /// <summary>Per 8x8: 0 may be refreshed, 1 not, and negative for how many frames not.</summary>
    private readonly sbyte[] _map = new sbyte[units];
    private readonly byte[] _lastCodedQ = Filled(units);
    private long _threshRate, _threshDist;
    private int _motionThresh;
    private double _rateRatio, _lowContentAvg, _weightSegment;
    private readonly int[] _qIndexDelta = new int[3];
    private bool _reduceRefresh, _skipFlatStaticBlocks;

    private static byte[] Filled(int n)
    {
        var a = new byte[n];
        Array.Fill(a, (byte)MaxQ);
        return a;
    }

    /// <summary>candidate_refresh_aq.</summary>
    private int Candidate(ModeInfo mi, long rate, long dist, int bsize)
    {
        Mv mv = mi.Mv[0];
        if (dist > _threshDist && (mv.Row > _motionThresh || mv.Row < -_motionThresh || mv.Col > _motionThresh || mv.Col < -_motionThresh || !mi.IsInter)) return 0;
        return bsize >= Block16x16 && rate < _threshRate && mi.IsInter && mv.IsZero && _rateBoostFactor > 10 ? 2 : 1;
    }

    private int DeltaQ(int q, double ratio) => Math.Max(cpi.QDeltaByRate(cpi.Cm.FrameType, q, ratio), -_maxQDeltaPercent * q / 100);

    /// <summary>vp9_cyclic_refresh_estimate_bits_at_q.</summary>
    public int EstimateBitsAtQ(double factor)
    {
        var cm = cpi.Cm;
        int blocks = cm.MbCount << 2;
        double w1 = (double)ActualSegment1Blocks / blocks, w2 = (double)ActualSegment2Blocks / blocks;
        return (int)Math.Round((1.0 - w1 - w2) * cpi.EstimateBitsAtQ(cm.FrameType, cm.BaseQIndex, cm.MbCount, factor)
            + w1 * cpi.EstimateBitsAtQ(cm.FrameType, cm.BaseQIndex + _qIndexDelta[1], cm.MbCount, factor)
            + w2 * cpi.EstimateBitsAtQ(cm.FrameType, cm.BaseQIndex + _qIndexDelta[2], cm.MbCount, factor), MidpointRounding.AwayFromZero);
    }

    /// <summary>vp9_cyclic_refresh_rc_bits_per_mb.</summary>
    public int BitsPerMb(int q, double factor)
    {
        int type = cpi.Cm.FrameType, delta = cpi.Oxcf.Speed < 8 ? DeltaQ(q, _rateRatio) : -(_maxQDeltaPercent * q) / 200;
        return (int)Math.Round((1.0 - _weightSegment) * cpi.BitsPerMb(type, q, factor) + _weightSegment * cpi.BitsPerMb(type, q + delta, factor), MidpointRounding.AwayFromZero);
    }

    /// <summary>vp9_cyclic_refresh_update_segment: which segment a block gets, and when it is refreshed again.</summary>
    public void UpdateSegment(Vp9BlockCoder x, ModeInfo mi, int miRow, int miCol, int bsize, long rate, long dist, bool skip)
    {
        var cm = cpi.Cm;
        int w = Math.Min(cm.MiCols - miCol, Num8x8BlocksWideLookup[bsize]), h = Math.Min(cm.MiRows - miRow, Num8x8BlocksHighLookup[bsize]);
        int index = miRow * cm.MiCols + miCol, refresh = Candidate(mi, rate, dist, bsize), value = _map[index];
        if (refresh == 0 && bsize <= Block16x16 && cpi.UseSkinDetection && Vp9BlockCoder.IsSkinBlock(x.Planes[0].Src, x.Planes[1].Src, x.Planes[2].Src, bsize, 0)) refresh = 1;
        if (cpi.Oxcf.RcMode == RateControlMode.Vbr && mi.RefFrame[0] == GoldenFrame) refresh = 0;
        if (cpi.Sf.UseNonrdPickMode && mi.SegmentId is 1 or 2) mi.SegmentId = skip ? 0 : refresh;
        if (mi.SegmentId is 1 or 2) value = -_timeForRefresh;
        else if (refresh == 0) value = 1;
        else if (value == 1) value = 0;
        for (int y = 0; y < h; y++)
        {
            _map.AsSpan(index + y * cm.MiCols, w).Fill((sbyte)value);
            cpi.SegmentationMap.AsSpan(index + y * cm.MiCols, w).Fill((byte)mi.SegmentId);
        }
    }

    /// <summary>vp9_cyclic_refresh_update_sb_postencode.</summary>
    public void UpdateBlockAfterEncode(ModeInfo mi, int miRow, int miCol, int bsize)
    {
        if (mi.SegmentId > 2) return;
        var cm = cpi.Cm;
        int w = Math.Min(cm.MiCols - miCol, Num8x8BlocksWideLookup[bsize]), h = Math.Min(cm.MiRows - miRow, Num8x8BlocksHighLookup[bsize]);
        byte q = (byte)Math.Clamp(cm.BaseQIndex + _qIndexDelta[mi.SegmentId], 0, MaxQ);
        for (int y = 0; y < h; y++)
        {
            var line = _lastCodedQ.AsSpan((miRow + y) * cm.MiCols + miCol, w);
            if (!mi.IsInter || mi.Skip == 0) line.Fill(q);
            else foreach (ref byte v in line) v = Math.Min(v, q);
        }
    }

    /// <summary>vp9_cyclic_refresh_postencode.</summary>
    public void PostEncode()
    {
        var cm = cpi.Cm;
        ref var rc = ref cpi.Rc;
        int low = 0;
        ActualSegment1Blocks = ActualSegment2Blocks = 0;
        for (int row = 0; row < cm.MiRows; row++)
            for (int col = 0; col < cm.MiCols; col++)
            {
                var mi = cm.MiGrid[cm.MiOrigin + row * cm.MiStride + col]!;
                int segment = cpi.SegmentationMap[row * cm.MiCols + col];
                if (segment == 1) ActualSegment1Blocks++;
                else if (segment == 2) ActualSegment2Blocks++;
                Mv mv = mi.Mv[0];
                if (mi.IsInter && Math.Abs((int)mv.Row) < 16 && Math.Abs((int)mv.Col) < 16) low++;
            }
        if (cpi.UseSvc || cpi.ExtRefreshFrameFlagsPending) return;
        double fraction = (double)low / (cm.MiRows * cm.MiCols);
        _lowContentAvg = (fraction + 3 * _lowContentAvg) / 4;
        if (cpi.RefreshGoldenFrame && rc.FramesSinceKey > rc.FramesSinceGolden + 1)
        {
            if (fraction < 0.65 || _lowContentAvg < 0.6) cpi.RefreshGoldenFrame = false;
            _lowContentAvg = fraction;
        }
    }

    /// <summary>vp9_cyclic_refresh_set_golden_update.</summary>
    public void SetGoldenUpdate()
    {
        ref var rc = ref cpi.Rc;
        rc.BaselineGfInterval = PercentRefresh > 0 ? Math.Min(4 * (100 / PercentRefresh), 40) : 40;
        if (cpi.Oxcf.RcMode == RateControlMode.Vbr) rc.BaselineGfInterval = 20;
        if (rc.AvgFrameLowMotion < 50 && rc.FramesSinceKey > 40) rc.BaselineGfInterval = 10;
    }

    private bool IsSuperblockFlatAndStatic(int row, int col)
    {
        var x = cpi.X;
        var src = x.At(cpi.Source!, 0, row << 3, col << 3);
        var last = x.At(cpi.LastSource!, 0, row << 3, col << 3);
        return x.LumaVariance(src, Block64x64) == 0 && x.Dsp.Sad(src.Buf, src.Off, src.Stride, last.Buf, last.Off, last.Stride, 64, 64) == 0;
    }

    /// <summary>cyclic_refresh_update_map: chooses the superblocks to refresh, from where the last frame stopped.</summary>
    private void UpdateMap()
    {
        var cm = cpi.Cm;
        var map = cpi.SegmentationMap;
        bool screen = cpi.Oxcf.Content == TuneContent.Screen, noisy = cpi.NoiseEstimate.Enabled && cpi.NoiseEstimate.Level >= NoiseLevel.Medium;
        int cols = (cm.MiCols + 7) >> 3, rows = (cm.MiRows + 7) >> 3, total = cols * rows, wanted = PercentRefresh * cm.MiRows * cm.MiCols / 100;
        int still = screen ? 0 : 100, threshold = cm.Seg.QIndex(screen ? 2 : 1, cm.BaseQIndex), selected = 0, all = 0, i = _sbIndex;
        Array.Clear(map);
        _targetBlocks = 0;
        if (noisy)
        {
            still = 60;
            threshold = Math.Max(cm.Seg.QIndex(1, cm.BaseQIndex), cm.BaseQIndex);
        }
        bool content = !cm.HighBitDepth && cpi.LastSource != null;
        do
        {
            int sbRow = i / cols, sbCol = i - sbRow * cols, miRow = sbRow * 8, miCol = sbCol * 8, count = 0;
            int first = miRow * cm.MiCols + miCol, w = Math.Min(cm.MiCols - miCol, 8), h = Math.Min(cm.MiRows - miRow, 8);
            int limit = noisy && (w <= 2 || h <= 2) ? 4 : still;
            for (int y = 0; y < h; y++)
                for (int b = first + y * cm.MiCols, end = b + w; b < end; b++)
                {
                    if (_map[b] == 0)
                    {
                        all++;
                        if (_lastCodedQ[b] <= threshold && cpi.ConsecutiveZeroMv[b] >= limit) continue;
                        count++;
                        selected++;
                    }
                    else if (_map[b] < 0) _map[b]++;
                }
            if (count >= w * h / 2 && !(content && _skipFlatStaticBlocks && IsSuperblockFlatAndStatic(sbRow, sbCol)))
            {
                for (int y = 0; y < h; y++) map.AsSpan(first + y * cm.MiCols, w).Fill(1);
                _targetBlocks += w * h;
            }
            if (++i == total) i = 0;
        }
        while (_targetBlocks < wanted && i != _sbIndex);
        _sbIndex = i;
        _reduceRefresh = !screen && selected < 3 * all >> 2;
    }

    /// <summary>vp9_cyclic_refresh_update_parameters.</summary>
    public void UpdateParameters()
    {
        ref var rc = ref cpi.Rc;
        var cm = cpi.Cm;
        var svc = cpi.Svc;
        bool screen = cpi.Oxcf.Content == TuneContent.Screen;
        int blocks = cm.MbCount << 2, qp = Math.Min(screen ? 35 : 20, rc.BestQuality << 1), qpMax = 117 * MaxQ >> 7;
        Apply = true;
        if (cm.IntraOnlyFrame || svc.TemporalLayerId > 0 || cpi.Oxcf.IsLossless || rc.AvgFrameQIndex[InterFrame] < qp || (cpi.UseSvc && svc.LayerIsKeyFrame)
            || (!cpi.UseSvc && rc.AvgFrameLowMotion < 20 && rc.FramesSinceKey > 40) || (!cpi.UseSvc && rc.AvgFrameQIndex[InterFrame] > qpMax && rc.FramesSinceKey > 20)
            || (cpi.Roi.Enabled && cpi.Roi.Skip[0] != 0 && rc.FramesSinceKey > Vp9Roi.FramesNoSkippingAfterKey))
        {
            Apply = false;
            return;
        }
        PercentRefresh = _reduceRefresh ? 5 : 10;
        _maxQDeltaPercent = 60;
        _timeForRefresh = 0;
        _motionThresh = 32;
        _rateBoostFactor = 15;
        if (rc.FramesSinceKey < 4 * svc.NumberTemporalLayers * (100 / PercentRefresh)) _rateRatio = 3.0;
        else
        {
            _rateRatio = 2.0;
            if (cpi.NoiseEstimate.Enabled && cpi.NoiseEstimate.Level >= NoiseLevel.Medium)
            {
                _rateRatio = 1.7;
                _rateBoostFactor = 13;
            }
        }
        if (screen)
        {
            _skipFlatStaticBlocks = true;
            PercentRefresh = CounterMaxQSceneChange < 30 ? 10 : 5;
            _rateRatio = 2.0;
            _rateBoostFactor = 10;
        }
        if (cm.Width * cm.Height <= 352 * 288)
        {
            if (rc.AvgFrameBandwidth < 3000)
            {
                _motionThresh = 64;
                _rateBoostFactor = 13;
            }
            else
            {
                _maxQDeltaPercent = 70;
                _rateRatio = Math.Max(_rateRatio, 2.5);
            }
        }
        if (cpi.Oxcf.RcMode == RateControlMode.Vbr)
        {
            PercentRefresh = 10;
            _rateRatio = 1.5;
            _rateBoostFactor = 10;
            if (cpi.RefreshGoldenFrame && !cpi.UseSvc)
            {
                PercentRefresh = 0;
                _rateRatio = 1.0;
            }
        }
        int target = PercentRefresh * cm.MiRows * cm.MiCols / 100;
        double weightTarget = (double)target / blocks, weight = (double)(target + ActualSegment1Blocks + ActualSegment2Blocks >> 1) / blocks;
        if (weightTarget < 7 * weight / 8) weight = weightTarget;
        if (screen) weight = (double)(ActualSegment1Blocks + ActualSegment2Blocks) / blocks;
        _weightSegment = weight;
    }

    /// <summary>Begins again at the top after a frame had to be coded with the largest quantizer.</summary>
    public void Restart()
    {
        Array.Clear(cpi.SegmentationMap);
        Array.Fill(_lastCodedQ, (byte)MaxQ);
        _sbIndex = 0;
        cpi.Cm.Seg.Disable();
    }

    /// <summary>vp9_cyclic_refresh_setup.</summary>
    public void Setup()
    {
        var cm = cpi.Cm;
        ref var rc = ref cpi.Rc;
        var seg = cm.Seg;
        bool sceneChange = rc.HighSourceSad || (cpi.UseSvc && cpi.Svc.HighSourceSadSuperframe);
        if (cm.CurrentVideoFrame == 0) _lowContentAvg = 0;
        if (!Apply || cpi.ForceUpdateSegmentation || sceneChange)
        {
            Array.Clear(cpi.SegmentationMap);
            seg.Disable();
            if (cm.FrameType == KeyFrame || sceneChange)
            {
                Array.Fill(_lastCodedQ, (byte)MaxQ);
                _sbIndex = CounterMaxQSceneChange = 0;
                _reduceRefresh = false;
            }
            return;
        }
        double q = cm.QIndexToQ(cm.BaseQIndex);
        CounterMaxQSceneChange++;
        _threshRate = (long)rc.Sb64TargetRate << 10;
        _threshDist = (long)(q * q) << 2;
        seg.Enable();
        seg.ClearAll();
        seg.AbsDelta = false;
        seg.EnableFeature(1, SegAltQ);
        seg.EnableFeature(2, SegAltQ);
        _qIndexDelta[1] = DeltaQ(cm.BaseQIndex, _rateRatio);
        RdMult = cpi.ComputeRdMult(Math.Clamp(cm.BaseQIndex + cm.YDcDeltaQ + _qIndexDelta[1], 0, MaxQ));
        seg.Set(1, SegAltQ, _qIndexDelta[1]);
        _qIndexDelta[2] = DeltaQ(cm.BaseQIndex, Math.Min(4.0, 0.1 * _rateBoostFactor * _rateRatio));
        seg.Set(2, SegAltQ, _qIndexDelta[2]);
        UpdateMap();
    }

    /// <summary>vp9_cyclic_refresh_limit_q.</summary>
    public int LimitQ(int q) => PercentRefresh > 0 && cpi.Rc.Q1Frame - q > 8 ? cpi.Rc.Q1Frame - 8 : q;
}
