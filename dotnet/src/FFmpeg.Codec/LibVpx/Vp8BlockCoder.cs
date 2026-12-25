// Port of libvpx vp8/encoder/encodeframe.c and the parts of vp8/encoder/ethreading.c about one thread (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.InteropServices;
using FFmpeg.Codec.Vpx;
using static FFmpeg.Codec.LibVpx.Vp8Const;

namespace FFmpeg.Codec.LibVpx;

/// <summary>
/// MACROBLOCK with MACROBLOCKD: codes macroblocks. Each thread of C has one of its own, and as what they learn about the modes is not shared before the
/// end of a picture, the number of them changes the output.
/// </summary>
internal sealed partial class Vp8BlockCoder
{
    private const int MinThreshMult = 32, MaxThreshMult = 512, ErrorBinCount = 1024;
    /// <summary>What a dead zone grows by when the vector is 0 (in the golden or alternate picture, in the last one) or not.</summary>
    private const int GfZeroMvBoost = 12, LfZeroMvBoost = 6, MvBoost = 4;

    private readonly Vp8Encoder _enc;
    private readonly Vp8ModeCosts _costs;
    private readonly int[] _cost;
    private readonly Vp8QuantTables _tables;

    // --- thresholds and statistics ---
    public readonly int[] RdThresholds = new int[MaxModes], RdThreshMult = new int[MaxModes], ModeTestHits = new int[MaxModes], ErrorBins = new int[ErrorBinCount], ReferenceCost = new int[4];
    public int TestedSoFar, DotSuppressCount;
    public int SkipTrueCount, TotalRate;
    public readonly int[] SegmentCounts = new int[4], RefFrameUsage = new int[4];
    public readonly uint[] CoefCounts = new uint[CoefContexts * EntropyTokens], YModeCount = new uint[5], UvModeCount = new uint[4];
    public readonly uint[][] MvCount = [new uint[2 * MvMax + 1], new uint[2 * MvMax + 1]];
    public long PredictionError, IntraError;

    // --- weights ---
    public int ErrorPerBit, SadPerBit16, SadPerBit4;
    private int _rdMult, _rdDiv;
    public int ZbinOverQuant, ZbinModeBoost;
    public bool ZbinModeBoostEnabled;
    private int _activityZbin, _lastZbinOverQuant, _lastZbinModeBoost, _lastActivityZbin;
    private int _qIndex, _zbinY, _zbinY2, _zbinUv;
    public bool RegularQuantizer;
    private uint _encodeBreakout;

    // --- the macroblock ---
    private int _row, _col, _mbIndex, _modeIndex;
    private Vp8ModeInfo _mi = new();
    private Vp8Edges _edges;
    private MvLimits _limits;
    private bool _haveLeft, _haveTop;
    private Vp8EntropyContext _left;
    private int _token;
    /// <summary>The luma of the source, 16 bytes a row. The denoiser changes it, but not the picture.</summary>
    public readonly byte[] Mb = new byte[256];
    private VpxFrame _src = new(), _dst = new();
    private int _srcU, _srcV, _dstY, _dstU, _dstV;
    /// <summary>The reference; that of the macroblock before is used, if this one has not chosen any.</summary>
    private VpxFrame _pre = new();
    private int _preY, _preU, _preV;
    /// <summary>Residual: luma with 16 a row, chroma with 8 from 256 and 320 on, second order block from 384 on.</summary>
    private readonly short[] _diff = new short[400];
    private readonly short[] _coeff = new short[400], _qcoeff = new short[400], _dqcoeff = new short[400];
    private readonly byte[] _eobs = new byte[25];
    /// <summary>A prediction: luma with 16 a row, chroma with 8 from 256 and 320 on.</summary>
    private readonly byte[] _pred = new byte[384 + 32];
    private readonly Vp8Mc _mc = new();
    /// <summary>The macroblock needs no residual.</summary>
    private bool _skip;
    private bool _zeroLastDotSuppress;

    public Vp8BlockCoder(Vp8Encoder enc)
    {
        _enc = enc;
        _costs = enc.Costs;
        _cost = enc.Costs.All;
        _tables = enc.Quant;
    }

    // --- pictures ---

    public void InitPicture(VpxFrame source, VpxFrame dest)
    {
        _src = source;
        _dst = dest;
        _pre = _enc.Frames[_enc.LastIndex];
        (_preY, _preU, _preV) = (_pre.YOff, _pre.UOff, _pre.VOff);
        _activityZbin = 0;
    }

    public void ClearCounts()
    {
        SkipTrueCount = TotalRate = 0;
        PredictionError = IntraError = 0;
        Array.Clear(MvCount[0]);
        Array.Clear(MvCount[1]);
        Array.Clear(CoefCounts);
        Array.Clear(YModeCount);
        Array.Clear(UvModeCount);
        Array.Clear(RefFrameUsage);
        Array.Clear(SegmentCounts);
    }

    /// <summary>
    /// vp8cx_init_mbrthread_data. As in C the threads do not get the costs of the references, nor the current dead zones, and their counts of modes
    /// are never cleared.
    /// </summary>
    public void InitThread(Vp8BlockCoder first, VpxFrame source, VpxFrame dest)
    {
        InitPicture(source, dest);
        (ErrorPerBit, SadPerBit16, SadPerBit4, RegularQuantizer) = (first.ErrorPerBit, first.SadPerBit16, first.SadPerBit4, first.RegularQuantizer);
        (_qIndex, _activityZbin, _lastActivityZbin) = (first._qIndex, first._activityZbin, first._lastActivityZbin);
        first.RdThresholds.CopyTo(RdThresholds, 0);
        first.RdThreshMult.CopyTo(RdThreshMult, 0);
        (ZbinOverQuant, ZbinModeBoostEnabled, ZbinModeBoost) = (first.ZbinOverQuant, first.ZbinModeBoostEnabled, first.ZbinModeBoost);
        Array.Clear(ErrorBins);
        SkipTrueCount = TotalRate = 0;
        PredictionError = IntraError = 0;
        TestedSoFar = DotSuppressCount = 0;
        Array.Clear(MvCount[0]);
        Array.Clear(MvCount[1]);
        Array.Clear(CoefCounts);
        Array.Clear(RefFrameUsage);
        Array.Clear(SegmentCounts);
    }

    private static void Add(uint[] to, uint[] from)
    {
        for (int i = 0; i < to.Length; i++) to[i] += from[i];
    }

    private static void Add(int[] to, int[] from)
    {
        for (int i = 0; i < to.Length; i++) to[i] += from[i];
    }

    /// <summary>What vp8_encode_frame adds up after the threads are done; the ends of blocks are not among it.</summary>
    public void AddCounts(Vp8BlockCoder o)
    {
        if (_enc.SegmentationEnabled) Add(SegmentCounts, o.SegmentCounts);
        TotalRate += o.TotalRate;
        SkipTrueCount += o.SkipTrueCount;
        Add(YModeCount, o.YModeCount);
        Add(UvModeCount, o.UvModeCount);
        Add(MvCount[0], o.MvCount[0]);
        Add(MvCount[1], o.MvCount[1]);
        PredictionError += o.PredictionError;
        IntraError += o.IntraError;
        Add(RefFrameUsage, o.RefFrameUsage);
        Add(ErrorBins, o.ErrorBins);
        for (int i = 0; i < CoefCounts.Length; i++)
            if (i % EntropyTokens < EntropyNodes) CoefCounts[i] += o.CoefCounts[i];
    }

    // --- quantizer ---

    /// <summary>vp8cx_mb_init_quantizer.</summary>
    public void InitQuantizer(bool okToSkip)
    {
        int q = _enc.BaseQIndex;
        if (_enc.SegmentationEnabled) q = Math.Clamp(q + _enc.SegmentFeature[_mi.SegmentId], 0, MaxQ);
        if (!okToSkip || q != _qIndex) _qIndex = q;
        else if (_lastZbinOverQuant == ZbinOverQuant && _lastZbinModeBoost == ZbinModeBoost && _lastActivityZbin == _activityZbin) return;
        UpdateZbin();
        (_lastZbinOverQuant, _lastZbinModeBoost, _lastActivityZbin) = (ZbinOverQuant, ZbinModeBoost, _activityZbin);
    }

    /// <summary>For the first macroblock of a picture, before its rows are coded.</summary>
    public void InitFrameQuantizer()
    {
        ZbinModeBoost = 0;
        _mi = _enc.Modes[_enc.ModeOrigin];
        InitQuantizer(false);
    }

    private int Dequant(int kind, int i) => _tables.Dequant[Vp8QuantTables.Offset(kind, _qIndex) + i];

    /// <summary>vp8_update_zbin_extra.</summary>
    private void UpdateZbin()
    {
        int extra = ZbinModeBoost + _activityZbin;
        _zbinY = (short)(Dequant(Vp8QuantTables.Luma, 1) * (ZbinOverQuant + extra) >> 7);
        _zbinUv = (short)(Dequant(Vp8QuantTables.Chroma, 1) * (ZbinOverQuant + extra) >> 7);
        _zbinY2 = (short)(Dequant(Vp8QuantTables.SecondOrder, 1) * (ZbinOverQuant / 2 + extra) >> 7);
    }

    // --- activity of the picture, for the structural similarity ---

    private void SetMacroblock(int row, int col)
    {
        (_row, _col) = (row, col);
        _haveTop = row > 0;
        _haveLeft = col > 0;
        _mbIndex = row * _enc.MbCols + col;
        _modeIndex = _enc.ModeOrigin + row * _enc.ModeStride + col;
        _mi = _enc.Modes[_modeIndex];
        int y = 16 * (row * _dst.YStride + col), uv = 8 * (row * _dst.UvStride + col);
        (_dstY, _dstU, _dstV) = (_dst.YOff + y, _dst.UOff + uv, _dst.VOff + uv);
        uv = 8 * (row * _src.UvStride + col);
        (_srcU, _srcV) = (_src.UOff + uv, _src.VOff + uv);
        Vp8Mc.Copy(Mb, 0, 16, _src.Data, _src.YOff + 16 * (row * _src.YStride + col), _src.YStride, 16, 16);
    }

    /// <summary>build_activity_map.</summary>
    public void BuildActivityMap()
    {
        // the modes of the first macroblock stand in for those of all
        var keep = _mi;
        for (int row = 0; row < _enc.MbRows; row++)
        {
            for (int col = 0; col < _enc.MbCols; col++)
            {
                SetMacroblock(row, col);
                _mi = _enc.Modes[_enc.ModeOrigin];
                bool dc = (col > 0 || row > 0) && (col == 0 || row == 0);
                _enc.MbActivity[_mbIndex] = (int)Math.Max((uint)EncodeIntraForStatistics(dc), 64);
            }
            ExtendRow();
        }
        _enc.ActivityAvg = 100000;
        _mi = keep;
    }

    /// <summary>vp8_encode_intra; returns the energy of the residual.</summary>
    public int EncodeIntraForStatistics(bool dc)
    {
        if (dc)
        {
            (_mi.Mode, _mi.UvMode, _mi.RefFrame) = (DcPred, DcPred, IntraFrame);
            EncodeIntraLuma();
            ReconstructLuma();
        }
        else
            for (int i = 0; i < 16; i++) EncodeIntraBlock(i, BDcPred);
        return (int)VpxDsp.SumSquares(_diff.AsSpan(0, 256));
    }

    /// <summary>vp8_activity_masking.</summary>
    private void MaskActivity()
    {
        long activity = _enc.MbActivity[_mbIndex], average = _enc.ActivityAvg, a = activity + 2 * average, b = 2 * activity + average;
        _rdMult = (int)(uint)((_rdMult * b + (a >> 1)) / a);
        ErrorPerBit = Math.Max(_rdMult * 100 / (110 * _rdDiv), 1);
        AdjustActivityZbin();
    }

    /// <summary>adjust_act_zbin.</summary>
    private void AdjustActivityZbin()
    {
        long activity = _enc.MbActivity[_mbIndex], average = _enc.ActivityAvg, a = activity + 4 * average, b = 4 * activity + average;
        _activityZbin = activity > average ? (int)((b + (a >> 1)) / a) - 1 : 1 - (int)((a + (b >> 1)) / b);
    }

    // --- rows ---

    /// <summary>vp8_extend_mb_row: what the prediction of the next row needs to the right of the picture.</summary>
    private void ExtendRow()
    {
        byte[] d = _dst.Data;
        for (int i = 14; i < 16; i++) d.AsSpan(_dstY + i * _dst.YStride + 16, 4).Fill(d[_dstY + i * _dst.YStride + 15]);
        for (int i = 6; i < 8; i++)
        {
            d.AsSpan(_dstU + i * _dst.UvStride + 8, 4).Fill(d[_dstU + i * _dst.UvStride + 7]);
            d.AsSpan(_dstV + i * _dst.UvStride + 8, 4).Fill(d[_dstV + i * _dst.UvStride + 7]);
        }
    }

    /// <summary>encode_mb_row.</summary>
    public void CodeRow(int row)
    {
        var e = _enc;
        bool key = e.FrameType == KeyFrame, ssim = e.Oxcf.Tuning == VpxTuning.Ssim;
        _token = row * e.TokensPerRow;
        _left = default;
        for (int col = 0; col < e.MbCols; col++)
        {
            SetMacroblock(row, col);
            _edges = new Vp8Edges(e, row, col);
            _limits = new MvLimits { ColMin = -(16 * col + 16), ColMax = 16 * (e.MbCols - 1 - col) + 16, RowMin = -(16 * row + 16), RowMax = 16 * (e.MbRows - 1 - row) + 16 };
            (_rdMult, _rdDiv) = (e.RdMult, e.RdDiv);
            if (ssim) MaskActivity();
            _mi.SegmentId = 0;
            if (e.SegmentationEnabled)
            {
                int segment = e.SegmentationMap[_mbIndex];
                _mi.SegmentId = segment <= 3 ? segment : 0;
                InitQuantizer(true);
            }
            int rate = key ? CodeIntraMacroblock(ssim) : CodeInterMacroblock(ssim);
            // C has a limit in the first thread only, which a picture does not reach
            TotalRate = (int)Math.Min((long)TotalRate + rate, int.MaxValue);
            if (!key && e.CurrentLayer == 0) UpdateMaps();
            SegmentCounts[_mi.SegmentId]++;
            if (VTrace.On) // VTRACE
            { // VTRACE
                uint h = 1; for (int y = 0; y < 16; y++) for (int x = 0; x < 16; x++) h = h * 31 + _dst.Data[_dstY + y * _dst.YStride + x]; // VTRACE
                for (int y = 0; y < 8; y++) for (int x = 0; x < 8; x++) h = h * 31 + _dst.Data[_dstU + y * _dst.UvStride + x]; // VTRACE
                for (int y = 0; y < 8; y++) for (int x = 0; x < 8; x++) h = h * 31 + _dst.Data[_dstV + y * _dst.UvStride + x]; // VTRACE
                VTrace.W($"mb {row} {col} m{(int)_mi.Mode} uv{(_mi.RefFrame != 0 ? 0 : _mi.UvMode)} r{(int)_mi.RefFrame} mv{(_mi.RefFrame != 0 ? _mi.Mv.Row : 0)},{(_mi.RefFrame != 0 ? _mi.Mv.Col : 0)} sk{(_mi.SkipCoeff ? 1 : 0)} seg{_mi.SegmentId} n{_token - row * e.TokensPerRow} {h:x8} rate{TotalRate} pe{PredictionError}"); // VTRACE
            } // VTRACE
        }
        e.TokenEnd[row] = _token;
        ExtendRow();
    }

    /// <summary>The end of encode_mb_row's loop: for how long a macroblock did not change, and which to refresh.</summary>
    private void UpdateMaps()
    {
        var e = _enc;
        ref byte zero = ref e.ConsecZeroLast[_mbIndex], bias = ref e.ConsecZeroLastMvBias[_mbIndex];
        bool still = _mi.Mode == ZeroMv && _mi.RefFrame == LastFrame;
        if (still)
        {
            if (zero < 255) zero++;
            if (bias < 255) bias++;
        }
        else zero = bias = 0;
        if (_zeroLastDotSuppress) bias = 0;
        if (!e.CyclicRefreshEnabled || !e.SegmentationEnabled) return;
        e.SegmentationMap[_mbIndex] = (byte)_mi.SegmentId;
        ref sbyte refresh = ref e.CyclicRefreshMap![_mbIndex];
        if (_mi.SegmentId != 0) refresh = -1;
        else if (!still) refresh = 1;
        else if (refresh == 1) refresh = 0;
    }

    // --- macroblocks ---

    /// <summary>vp8cx_encode_intra_macroblock.</summary>
    private int CodeIntraMacroblock(bool ssim)
    {
        int rate = _enc.Sf.Rd && _enc.CompressorSpeed != 2 ? RdPickIntraMode() : PickIntraMode();
        if (ssim)
        {
            AdjustActivityZbin();
            UpdateZbin();
        }
        if (_mi.Mode == BPred) EncodeIntraBlocks();
        else EncodeIntraLuma();
        EncodeIntraChroma();
        YModeCount[_mi.Mode]++;
        UvModeCount[_mi.UvMode]++;
        TokenizeAndReconstruct();
        return rate;
    }

    /// <summary>vp8cx_encode_inter_macroblock.</summary>
    private int CodeInterMacroblock(bool ssim)
    {
        var e = _enc;
        _skip = false;
        _encodeBreakout = e.SegmentationEnabled ? e.SegmentEncodeBreakout[_mi.SegmentId] : e.Oxcf.EncodeBreakout;
        Noise = default;
        int rate = 0, distortion = 0, intraError = 0;
        if (e.Sf.Rd)
        {
            bool enabled = ZbinModeBoostEnabled;
            if (e.Sf.UseFastQuantForPick) RegularQuantizer = ZbinModeBoostEnabled = false;
            RdPickInterMode(ref rate, ref distortion, ref intraError);
            if (e.Sf.ImprovedQuant) RegularQuantizer = true;
            ZbinModeBoostEnabled = enabled;
        }
        else PickInterMode(ref rate, ref distortion, ref intraError);
        PredictionError += distortion;
        IntraError += intraError;
        if (ssim) AdjustActivityZbin();
        if (e.SegmentationEnabled && e.CurrentLayer == 0 && e.CyclicRefreshEnabled && _mi.SegmentId == 1 && (_mi.RefFrame != LastFrame || _mi.Mode != ZeroMv))
        {
            _mi.SegmentId = 0;
            InitQuantizer(true);
        }
        ZbinModeBoost = 0;
        if (ZbinModeBoostEnabled && _mi.RefFrame != IntraFrame && _mi.Mode != SplitMv)
            ZbinModeBoost = _mi.Mode != ZeroMv ? MvBoost : _mi.RefFrame != LastFrame && e.Oxcf.NumberOfLayers == 1 ? GfZeroMvBoost : LfZeroMvBoost;
        if (e.Sf.ImprovedQuant) UpdateZbin();
        RefFrameUsage[_mi.RefFrame]++;
        if (_mi.RefFrame == IntraFrame)
        {
            EncodeIntraChroma();
            if (_mi.Mode == BPred) EncodeIntraBlocks();
            else EncodeIntraLuma();
            YModeCount[_mi.Mode]++;
            UvModeCount[_mi.UvMode]++;
        }
        else
        {
            SetReference(_mi.RefFrame);
            if (_skip) PredictWhole(_dst.Data, _dstY, _dstU, _dstV, _dst.YStride, _dst.UvStride);
            else EncodeInter();
        }
        if (!_skip)
        {
            TokenizeAndReconstruct();
            return rate;
        }
        _mi.SkipCoeff = true;
        SkipTrueCount++;
        ClearContexts();
        return rate;
    }

    private void SetReference(int reference)
    {
        var e = _enc;
        _pre = e.Frames[reference == LastFrame ? e.LastIndex : reference == GoldenFrame ? e.GoldenIndex : e.AltIndex];
        int y = 16 * (_row * _pre.YStride + _col), uv = 8 * (_row * _pre.UvStride + _col);
        (_preY, _preU, _preV) = (_pre.YOff + y, _pre.UOff + uv, _pre.VOff + uv);
    }

    private void ClearContexts()
    {
        _enc.AboveContext[_col].Clear(_mi.HasY2);
        _left.Clear(_mi.HasY2);
    }
}
