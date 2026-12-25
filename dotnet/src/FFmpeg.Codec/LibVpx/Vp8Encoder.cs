// Port of libvpx vp8/encoder/onyx_if.c, vp8/common/{alloccommon,generic/systemdependent}.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Diagnostics;
using FFmpeg.Util;
using static FFmpeg.Codec.LibVpx.Vp8Const;

namespace FFmpeg.Codec.LibVpx;

/// <summary>
/// VP8_COMP with VP8_COMMON: the encoder. Block level work is in <see cref="Vp8BlockCoder"/>, of which there is one per thread as in C, because the
/// thresholds of the mode decision that each of them learns change the output. The picture size is fixed.
/// </summary>
internal sealed partial class Vp8Encoder
{
    private const int MaxLagBuffers = 25, DefaultGfInterval = 7, MinGfInterval = 4;
    /// <summary>FRAMEFLAGS_.</summary>
    public const int FlagKey = 1, FlagGolden = 2, FlagAltRef = 4;

    /// <summary>Ticks of time stamps in a second.</summary>
    public const int TicksPerSecond = 10000000;

    private Vp8EncoderConfig _oxcf = new();
    public Vp8EncoderConfig Oxcf => _oxcf;
    public Vp8SpeedFeatures Sf;

    // --- VP8_COMMON ---
    public readonly VpxFrame[] Frames = [new(), new(), new(), new()];
    /// <summary>Which of last, golden and alternate each picture is (1, 2, 4).</summary>
    private readonly int[] _frameUse = new int[4];
    public int NewIndex, LastIndex = 1, GoldenIndex = 2, AltIndex = 3;
    public int FrameType, MbRows, MbCols, Mbs, ModeStride;
    /// <summary>Modes of all macroblocks with a row above and a column that serves as the one to the left of the next row.</summary>
    public Vp8ModeInfo[] Modes = [];
    public int ModeOrigin => ModeStride + 1;
    public bool ShowFrame, RefreshLast, RefreshGolden, RefreshAltRef, RefreshEntropyProbs;
    private int _frameFlags, _copyToGolden, _copyToAltRef;
    public int BaseQIndex, Y2DcDeltaQ, UvDeltaQ, FilterLevel;
    private bool _noLoopFilter;
    public bool SimpleFilter, BilinearPrediction, FullPixel;
    public readonly int[] SignBias = new int[4];
    public Vp8FrameContext Fc = new();
    private readonly Vp8FrameContext _savedContext = new(), _contextLast = new(), _contextGolden = new(), _contextAltRef = new();
    private int _version, _tokenPartitions;
    /// <summary>The type of the previous coded picture.</summary>
    public int LastFrameType;
    private uint _currentVideoFrame;
    public Vp8EntropyContext[] AboveContext = [];

    // --- segments and filter deltas, which C keeps in the MACROBLOCKD of the first thread ---
    public bool SegmentationEnabled, UpdateSegmentationMap, UpdateSegmentationData;
    private bool _lfDeltaUpdate;
    public readonly byte[] SegmentTreeProbs = new byte[3];
    /// <summary>Quantizers then filter levels of the four segments; what was set and what the current picture uses.</summary>
    private readonly sbyte[] _segmentFeature = new sbyte[8];
    public readonly sbyte[] SegmentFeature = new sbyte[8];
    private readonly sbyte[] _refLfDeltas = new sbyte[4], _modeLfDeltas = new sbyte[4], _lastRefLfDeltas = new sbyte[4], _lastModeLfDeltas = new sbyte[4];
    private byte[] _segmentationMap = [], _skinMap = [];
    public byte[] SegmentationMap => _segmentationMap;
    public byte[] SkinMap => _skinMap;
    public readonly uint[] SegmentEncodeBreakout = new uint[4];

    // --- sources ---
    private Vp8Lookahead? _lookahead;
    private LookaheadEntry? _source, _altRefSource, _lastSource;
    public VpxFrame? Source;
    private int _framesTillAltRef;
    private bool _sourceAltRefPending;
    public bool SourceAltRefActive, IsSrcFrameAltRef;
    private bool _goldIsLast, _altIsLast, _goldIsAlt;
    private readonly VpxFrame _filterTrial = new(), _altRefBuffer = new();

    // --- state of the picture ---
    public int FramesSinceKey = 8;
    private int _keyFrameFrequency;
    private bool _thisKeyFrameForced, _nextKeyFrameForced;
    private int _ambientErr;
    private int _projectedFrameSize, _thisFrameTarget;
    public int RefFrameFlags = LastFlag | GoldFlag | AltFlag;
    public int ProbIntraCoded = 63, ProbLastCoded = 128, ProbGfCoded = 128, ProbSkipFalse;
    private readonly int[] _lastSkipFalseProbs = new int[3], _recentRefFrameUsage = [1, 1, 1, 1];
    private readonly int[] _baseSkipFalseProb = Vp8EncTables.BaseSkipFalseProb.ToArray();
    public int ThisFramePercentIntra;
    private int _lastFramePercentIntra;
    private long _lastPredictionError, _lastIntraError;
    private readonly uint[] _currentRefFrames = new uint[4];
    /// <summary>How many pictures ago a reference was coded.</summary>
    public int FramesSinceReference(int reference) => (int)(_currentVideoFrame - _currentRefFrames[reference]);
    public int ClosestReferenceFrame;
    public byte[] GfActiveFlags = [];
    private int _gfActiveCount;
    private int _zeroMvCount;
    public int LfZeroMvPct;
    public byte[] ConsecZeroLast = [], ConsecZeroLastMvBias = [];
    public int[] MbActivity = [];
    public uint ActivityAvg = 90 << 12;
    /// <summary>Motion vectors, reference pictures and their sign bias of the last shown picture.</summary>
    public Mv[] LfMv = [];
    public int[] LfRefFrameSignBias = [], LfRefFrame = [];
    public bool Droppable { get; private set; }
    private bool _forceNextFrameIntra;
    private bool _extRefreshFrameFlagsPending;

    // --- speed ---
    public int Speed, CompressorSpeed, Pass;
    private int _avgEncodeTime, _avgPickModeTime;
    public readonly int[] ModeCheckFreq = new int[MaxModes], ThreshMult = new int[MaxModes], RdBaselineThresh = new int[MaxModes];

    // --- cyclic refresh ---
    public bool CyclicRefreshEnabled;
    private int _cyclicMaxMbs, _cyclicIndex, _cyclicRefreshQ = 32;
    public sbyte[]? CyclicRefreshMap;

    // --- temporal layers ---
    private uint _temporalPatternCounter;
    public int TemporalLayerId = -1, CurrentLayer;
    private readonly Vp8LayerContext[] _layers = [new(), new(), new(), new(), new()];

    public Vp8Denoiser? Denoiser;
    /// <summary>mse_source_denoised: how much the denoiser changed the pictures.</summary>
    public int MseSourceDenoised;
    /// <summary>One for the application's thread, and one for each of the others that C would use.</summary>
    public Vp8BlockCoder[] Coders = [];
    private Vp8BlockCoder X => Coders[0];

    /// <summary>vp8_create_compressor.</summary>
    public Vp8Encoder(Vp8EncoderConfig oxcf)
    {
        Coders = [new Vp8BlockCoder(this)];
        Fc.SetDefaultModeProbs();
        InitConfig(oxcf);
        SignBias[AltrefFrame] = 1;
        _baselineGfInterval = DefaultGfInterval;
        bool cbr = _oxcf.RcMode == RateControlMode.Cbr && _oxcf.Mode <= Vp8Mode.BestQuality;
        CyclicRefreshEnabled = _oxcf.ErrorResilient != 0 || cbr;
        _cyclicMaxMbs = Mbs / (_oxcf.NumberOfLayers switch { 1 => 20, 2 => 10, _ => 7 });
        if (_oxcf.ErrorResilient == 0 && cbr)
        {
            _gfUpdateOnePassCbr = _gfNoBoostOnePassCbr = true;
            _gfIntervalOnePassCbr = Math.Clamp(_cyclicMaxMbs > 0 ? 2 * Mbs / _cyclicMaxMbs : 10, 6, 40);
            _baselineGfInterval = _gfIntervalOnePassCbr;
        }
        if (CyclicRefreshEnabled) CyclicRefreshMap = new sbyte[Mbs];
        _skinMap = new byte[Mbs];
        ConsecZeroLast = new byte[Mbs];
        ConsecZeroLastMvBias = new byte[Mbs];
        _keyFrameFrequency = _oxcf.KeyFreq;
        _niAvQi = _oxcf.WorstAllowedQ;
        Array.Fill(_priorKeyFrameDistance, (int)_outputFramerate);
        _twoPass.EstMaxQCorrection = 1;
        if (Pass == 1) InitFirstPass();
        else if (Pass == 2) InitSecondPass(oxcf.TwoPassStatsIn!);
        SetSpeedFeatures();
        Array.Fill(X.RdThreshMult, 128);
        CreateThreads();
        X.ErrorBins[0] = Mbs;
        InitQuantizer();
        InitLoopFilter();
    }

    /// <summary>init_config.</summary>
    private void InitConfig(Vp8EncoderConfig oxcf)
    {
        _oxcf = oxcf.Clone();
        _version = oxcf.Version;
        SetupVersion();
        _framerate = oxcf.TimeBase.Num > 0 ? (double)oxcf.TimeBase.Den / oxcf.TimeBase.Num : 30;
        if (_framerate > 180) _framerate = 30;
        _refFramerate = _framerate;
        RefreshLast = RefreshEntropyProbs = true;
        ChangeConfig(oxcf);
        _activeWorstQuality = _avgFrameQIndex = _oxcf.WorstAllowedQ;
        _activeBestQuality = _oxcf.BestAllowedQ;
        _bufferLevel = _bitsOffTarget = _oxcf.StartingBufferLevel;
        _rollingTargetBits = _rollingActualBits = _longRollingTargetBits = _longRollingActualBits = _avPerFrameBandwidth;
        if (_oxcf.NumberOfLayers <= 1) return;
        double previous = 0;
        for (int i = 0; i < _oxcf.NumberOfLayers; i++)
        {
            InitLayer(oxcf, i, previous);
            previous = _outputFramerate / _oxcf.RateDecimator[i];
        }
    }

    /// <summary>vp8_setup_version.</summary>
    private void SetupVersion() =>
        (_noLoopFilter, SimpleFilter, BilinearPrediction, FullPixel) = _version switch
        {
            1 => (false, true, true, false), 2 => (true, false, true, false), 3 => (true, true, true, true), _ => (false, false, false, false),
        };

    private static ReadOnlySpan<byte> QTrans =>
    [
        0, 1, 2, 3, 4, 5, 7, 8, 9, 10, 12, 13, 15, 17, 18, 19, 20, 21, 23, 24, 25, 26, 27, 28, 29, 30, 31, 33, 35, 37, 39, 41,
        43, 45, 47, 49, 51, 53, 55, 57, 59, 61, 64, 67, 70, 73, 76, 79, 82, 85, 88, 91, 94, 97, 100, 103, 106, 109, 112, 115, 118, 121, 124, 127,
    ];

    /// <summary>vp8_reverse_trans.</summary>
    public static int ReverseTrans(int q)
    {
        for (int i = 0; i < 64; i++)
            if (QTrans[i] >= q) return i;
        return 63;
    }

    /// <summary>vp8_change_config.</summary>
    public void ChangeConfig(Vp8EncoderConfig oxcf)
    {
        if (_version != oxcf.Version)
        {
            _version = oxcf.Version;
            SetupVersion();
        }
        bool sizeChanged = _oxcf.Width != oxcf.Width || _oxcf.Height != oxcf.Height;
        var o = _oxcf = oxcf.Clone();
        (Pass, CompressorSpeed) = o.Mode switch
        {
            Vp8Mode.Realtime => (0, 2), Vp8Mode.GoodQuality => (0, 1), Vp8Mode.BestQuality => (0, 0), Vp8Mode.FirstPass => (1, 1), Vp8Mode.SecondPass => (2, 1), _ => (2, 0),
        };
        if (o.Mode is Vp8Mode.GoodQuality or Vp8Mode.SecondPass) o.CpuUsed = Math.Clamp(o.CpuUsed, -5, 5);
        if (Pass == 0) _autoWorstQ = true;
        o.WorstAllowedQ = QTrans[oxcf.WorstAllowedQ];
        o.BestAllowedQ = QTrans[oxcf.BestAllowedQ];
        o.CqLevel = QTrans[oxcf.CqLevel];
        _extRefreshFrameFlagsPending = false;
        _baselineGfInterval = o.ErrorResilient == 0 && o.RcMode == RateControlMode.Cbr && o.Mode == Vp8Mode.Realtime ? _gfIntervalOnePassCbr : DefaultGfInterval;
        _tokenPartitions = o.TokenPartitions;
        SetupFeatures();
        Array.Fill(SegmentEncodeBreakout, o.EncodeBreakout);
        if (o.RcMode == RateControlMode.Vbr)
        {
            o.StartingBufferLevel = o.OptimalBufferLevel = o.StartingBufferLevelMs = o.OptimalBufferLevelMs = 60000;
            o.MaximumBufferSize = o.MaximumBufferSizeMs = 240000;
        }
        double raw = (long)o.Width * o.Height * 8 * 3 * _framerate / 1000.0;
        if (o.TargetBandwidth > raw) o.TargetBandwidth = (uint)raw;
        o.TargetBandwidth *= 1000;
        o.StartingBufferLevel = Rescale((int)o.StartingBufferLevel, (int)o.TargetBandwidth, 1000);
        o.OptimalBufferLevel = o.OptimalBufferLevel == 0 ? o.TargetBandwidth / 8 : Rescale((int)o.OptimalBufferLevel, (int)o.TargetBandwidth, 1000);
        o.MaximumBufferSize = o.MaximumBufferSize == 0 ? o.TargetBandwidth / 8 : Rescale((int)o.MaximumBufferSize, (int)o.TargetBandwidth, 1000);
        if (_bitsOffTarget > o.MaximumBufferSize) _bitsOffTarget = _bufferLevel = o.MaximumBufferSize;
        NewFramerate(_framerate);
        _worstQuality = o.WorstAllowedQ;
        _bestQuality = o.BestAllowedQ;
        if (_activeWorstQuality > o.WorstAllowedQ) _activeWorstQuality = o.WorstAllowedQ;
        else if (_activeWorstQuality < o.BestAllowedQ) _activeWorstQuality = o.BestAllowedQ;
        if (_activeBestQuality < o.BestAllowedQ) _activeBestQuality = o.BestAllowedQ;
        else if (_activeBestQuality > o.WorstAllowedQ) _activeBestQuality = o.WorstAllowedQ;
        _bufferedMode = o.OptimalBufferLevel > 0;
        _cqTargetQuality = o.CqLevel;
        _dropFramesAllowed = o.AllowDropFrames && _bufferedMode;
        _targetBandwidth = (int)o.TargetBandwidth;
        _sharpness = o.Sharpness;
        if (sizeChanged) _forceNextFrameIntra = true;
        if (_lookahead == null)
        {
            _lookahead = new Vp8Lookahead(o.Width, o.Height, o.LagInFrames);
            Allocate();
        }
        Speed = o.CpuUsed;
        if (o.LagInFrames == 0) o.AllowLag = false;
        _altRefSource = null;
        IsSrcFrameAltRef = false;
        if (o.NoiseSensitivity != 0) Denoiser ??= new Vp8Denoiser(this, o.NoiseSensitivity);
    }

    /// <summary>vp8_alloc_frame_buffers and vp8_alloc_compressor_data.</summary>
    private void Allocate()
    {
        int width = (_oxcf.Width + 15) & ~15, height = (_oxcf.Height + 15) & ~15;
        foreach (var f in Frames) f.Allocate(width, height, 1, 1, false, Border, 16);
        _filterTrial.Allocate(width, height, 1, 1, false, Border, 16);
        _altRefBuffer.Allocate(width, height, 1, 1, false, Border, 16);
        (_frameUse[1], _frameUse[2], _frameUse[3]) = (0, 0, 0);
        (MbRows, MbCols) = (height >> 4, width >> 4);
        Mbs = MbRows * MbCols;
        ModeStride = MbCols + 1;
        Modes = new Vp8ModeInfo[ModeStride * (MbRows + 1) + 1];
        for (int i = 0; i < Modes.Length; i++) Modes[i] = new Vp8ModeInfo();
        AboveContext = new Vp8EntropyContext[MbCols];
        GfActiveFlags = new byte[Mbs];
        _gfActiveCount = Mbs;
        MbActivity = new int[Mbs];
        int withBorder = (MbRows + 2) * (MbCols + 2);
        LfMv = new Mv[withBorder];
        LfRefFrameSignBias = new int[withBorder];
        LfRefFrame = new int[withBorder];
        _segmentationMap = new byte[Mbs];
        AllocateTokens();
    }

    /// <summary>vp8cx_create_encoder_threads: C's choice of the number of threads.</summary>
    private void CreateThreads()
    {
        int processors = Environment.ProcessorCount, sync = (MbCols * 16) switch { < 640 => 1, <= 1280 => 4, <= 2560 => 8, _ => 16 }, count = 0;
        if (processors > 1 && _oxcf.Threads > 1) count = Math.Min(Math.Min(_oxcf.Threads, processors) - 1, MbCols / sync - 1);
        if (count <= 0) return;
        var first = X;
        Coders = new Vp8BlockCoder[count + 1];
        Coders[0] = first;
        for (int i = 1; i <= count; i++) Coders[i] = new Vp8BlockCoder(this);
    }

    /// <summary>setup_features.</summary>
    private void SetupFeatures()
    {
        UpdateSegmentationMap = UpdateSegmentationData = SegmentationEnabled;
        Array.Clear(_lastRefLfDeltas);
        Array.Clear(_lastModeLfDeltas);
        _lfDeltaUpdate = true;
        (_refLfDeltas[IntraFrame], _refLfDeltas[LastFrame], _refLfDeltas[GoldenFrame], _refLfDeltas[AltrefFrame]) = (2, 0, -2, -2);
        (_modeLfDeltas[0], _modeLfDeltas[1], _modeLfDeltas[2], _modeLfDeltas[3]) = (4, _oxcf.Mode == Vp8Mode.Realtime ? (sbyte)-12 : (sbyte)-2, 2, 4);
    }

    // --- control of the references of a picture ---

    /// <summary>vp8_use_as_reference.</summary>
    public void UseAsReference(int flags) => RefFrameFlags = flags;

    /// <summary>vp8_update_reference.</summary>
    public void UpdateReference(int flags)
    {
        (RefreshLast, RefreshGolden, RefreshAltRef) = ((flags & LastFlag) != 0, (flags & GoldFlag) != 0, (flags & AltFlag) != 0);
        _extRefreshFrameFlagsPending = true;
    }

    public void KeepEntropy() => RefreshEntropyProbs = false;

    public int Quantizer => BaseQIndex;

    public bool ReceiveFrame(Frame frame, int firstPlane, long start, long end, int flags) => _lookahead!.Push(frame, firstPlane, start, end, flags);

    // --- segmentation ---

    private void EnableSegmentation() => SegmentationEnabled = UpdateSegmentationMap = UpdateSegmentationData = true;

    /// <summary>vp8_set_roimap.</summary>
    public bool SetRoiMap(ReadOnlySpan<byte> map, int rows, int cols, ReadOnlySpan<int> deltaQ)
    {
        if (MbRows != rows || MbCols != cols) return false;
        Span<int> delta = stackalloc int[4];
        deltaQ[..Math.Min(deltaQ.Length, 4)].CopyTo(delta);
        foreach (int d in delta)
            if (Math.Abs(d) > 63) return false;
        if (map.IsEmpty || delta.IndexOfAnyExcept(0) < 0)
        {
            SegmentationEnabled = false;
            return true;
        }
        map[..Mbs].CopyTo(_segmentationMap);
        EnableSegmentation();
        for (int i = 0; i < 4; i++)
        {
            _segmentFeature[i] = (sbyte)(delta[i] >= 0 ? QTrans[delta[i]] : -QTrans[-delta[i]]);
            _segmentFeature[4 + i] = 0;
            SegmentEncodeBreakout[i] = 0;
        }
        CyclicRefreshEnabled = false;
        return true;
    }

    /// <summary>cyclic_background_refresh.</summary>
    private void CyclicBackgroundRefresh(int q)
    {
        int count = _cyclicMaxMbs, adjustment = 0;
        _cyclicRefreshQ = q / 2;
        if (_oxcf.ScreenContentMode != 0)
        {
            int threshold = _oxcf.ScreenContentMode == 2 ? 80 : 100;
            if (q >= threshold) _cyclicMaxMbs = Mbs / 10;
            else if (FramesSinceKey > 250 && q < 20 && X.SkipTrueCount > (int)(0.95 * Mbs)) _cyclicMaxMbs = 0;
            else _cyclicMaxMbs = Mbs / 20;
            count = _cyclicMaxMbs;
        }
        Array.Clear(_segmentationMap);
        if (FrameType != KeyFrame && count > 0)
        {
            var refresh = CyclicRefreshMap!;
            int i = _cyclicIndex;
            do
            {
                if (refresh[i] == 0)
                {
                    _segmentationMap[i] = 1;
                    count--;
                }
                else if (refresh[i] < 0) refresh[i]++;
                if (++i == Mbs) i = 0;
            }
            while (count != 0 && i != _cyclicIndex);
            _cyclicIndex = i;
            if (_oxcf.NoiseSensitivity > 0 && Denoiser is { Mode: Vp8Denoiser.OnYuvAggressive } d && q < d.QpThresh && FramesSinceKey > 2 * d.ConsecZeroLast)
            {
                _cyclicRefreshQ = q;
                adjustment = -40;
                for (i = 0; i < Mbs; i++) _segmentationMap[i] = ConsecZeroLast[i] > d.ConsecZeroLast ? (byte)1 : (byte)0;
            }
        }
        EnableSegmentation();
        Array.Clear(_segmentFeature);
        _segmentFeature[1] = (sbyte)(_cyclicRefreshQ - q);
        _segmentFeature[5] = (sbyte)adjustment;
    }

    /// <summary>compute_skin_map.</summary>
    private void ComputeSkinMap()
    {
        var s = Source!;
        bool small = _oxcf.Width * _oxcf.Height <= 352 * 288;
        for (int row = 0, i = 0; row < MbRows; row++)
            for (int col = 0; col < MbCols; col++, i++)
                _skinMap[i] = Vp8Skin.IsSkin(s, 16 * col, 16 * row, small, ConsecZeroLast[i]) ? (byte)1 : (byte)0;
        // drop lone blocks and fill holes
        for (int row = 1; row < MbRows - 1; row++)
            for (int col = 1; col < MbCols - 1; col++)
            {
                int i = row * MbCols + col, neighbours = 0;
                for (int y = -1; y <= 1; y++)
                    for (int x = -1; x <= 1; x++) neighbours += _skinMap[i + y * MbCols + x];
                if (_skinMap[i] != 0 && neighbours < 2) _skinMap[i] = 0;
                if (_skinMap[i] == 0 && neighbours == 8) _skinMap[i] = 1;
            }
    }

    // --- statistics of golden and alternate pictures ---

    private void ResetGfActivity()
    {
        Array.Fill(GfActiveFlags, (byte)1);
        _gfActiveCount = Mbs;
        _framesSinceGolden = 0;
    }

    /// <summary>update_alt_ref_frame_stats.</summary>
    private void UpdateAltRefStats()
    {
        if (Pass != 2 && _framesTillGfUpdateDue != 0)
        {
            _currentGfInterval = _framesTillGfUpdateDue;
            _gfOverspendBits += _projectedFrameSize;
            _nonGfBitrateAdjustment = _gfOverspendBits / _framesTillGfUpdateDue;
        }
        ResetGfActivity();
        _sourceAltRefPending = false;
        SourceAltRefActive = true;
    }

    /// <summary>update_golden_frame_stats.</summary>
    private void UpdateGoldenStats()
    {
        if (RefreshGolden)
        {
            if (Pass != 2 && _framesTillGfUpdateDue > 0)
            {
                _currentGfInterval = _framesTillGfUpdateDue;
                if (FrameType != KeyFrame && !SourceAltRefActive) _gfOverspendBits += _projectedFrameSize - _interFrameTarget;
                _nonGfBitrateAdjustment = _gfOverspendBits / _framesTillGfUpdateDue;
            }
            ResetGfActivity();
            RefreshGolden = false;
            Array.Fill(_recentRefFrameUsage, 1);
            if (!_sourceAltRefPending) SourceAltRefActive = false;
            if (_framesTillGfUpdateDue > 0) _framesTillGfUpdateDue--;
        }
        else if (!RefreshAltRef)
        {
            if (_framesTillGfUpdateDue > 0) _framesTillGfUpdateDue--;
            if (_framesTillAltRef != 0) _framesTillAltRef--;
            if (++_framesSinceGolden > 1)
                for (int i = 0; i < 4; i++) _recentRefFrameUsage[i] += X.RefFrameUsage[i];
        }
    }

    /// <summary>update_rd_ref_frame_probs.</summary>
    private void UpdateRefFrameProbs()
    {
        var usage = X.RefFrameUsage;
        if (FrameType == KeyFrame) (ProbIntraCoded, ProbLastCoded, ProbGfCoded) = (255, 128, 128);
        else if (usage[0] + usage[1] + usage[2] + usage[3] == 0) (ProbIntraCoded, ProbLastCoded, ProbGfCoded) = (63, 128, 128);
        if (_oxcf.NumberOfLayers != 1) return;
        if (RefreshAltRef) (ProbIntraCoded, ProbLastCoded, ProbGfCoded) = (Math.Min(ProbIntraCoded + 40, 255), 200, 1);
        else if (_framesSinceGolden == 0) ProbLastCoded = 214;
        else if (_framesSinceGolden == 1) (ProbLastCoded, ProbGfCoded) = (192, 220);
        else if (SourceAltRefActive) ProbGfCoded = Math.Max(ProbGfCoded - 20, 10);
        if (!SourceAltRefActive) ProbGfCoded = 255;
    }

    /// <summary>vp8_update_gf_usage_maps.</summary>
    private void UpdateGfUsageMaps()
    {
        if (FrameType == KeyFrame || RefreshGolden)
        {
            Array.Fill(GfActiveFlags, (byte)1);
            _gfActiveCount = Mbs;
            return;
        }
        for (int row = 0, k = 0; row < MbRows; row++)
            for (int col = 0; col < MbCols; col++, k++)
            {
                var m = Modes[ModeOrigin + row * ModeStride + col];
                ref byte active = ref GfActiveFlags[k];
                if (m.RefFrame is GoldenFrame or AltrefFrame)
                {
                    if (active != 0) continue;
                    active = 1;
                    _gfActiveCount++;
                }
                else if (m.Mode != ZeroMv && active != 0)
                {
                    active = 0;
                    _gfActiveCount--;
                }
            }
    }

    /// <summary>decide_key_frame.</summary>
    private bool DecideKeyFrame()
    {
        if (Speed > 11) return false;
        if (CompressorSpeed == 2 && Speed >= 5 && !Sf.Rd)
        {
            double change = 1.0 * Math.Abs((int)(X.IntraError - _lastIntraError)) / (1 + _lastIntraError);
            double change2 = 1.0 * Math.Abs((int)(X.PredictionError - _lastPredictionError)) / (1 + _lastPredictionError);
            double minError = Mbs * 256;
            _lastIntraError = X.IntraError;
            _lastPredictionError = X.PredictionError;
            return 10 * X.IntraError / (1 + X.PredictionError) < 15 && X.PredictionError > minError && (change > .25 || change2 > .25);
        }
        int now = ThisFramePercentIntra, last = _lastFramePercentIntra;
        if ((now == 100 && now > last + 2) || (now > 95 && now >= last + 5)) return true;
        return ((now > 60 && now > last * 2) || (now > 75 && now > last * 3 / 2) || (now > 90 && now > last + 10)) && !RefreshGolden;
    }

    /// <summary>recode_loop_test.</summary>
    private bool ShouldRecode(int high, int low, int q, int maxQ, int minQ)
    {
        if (Sf.RecodeLoop != 1 && !(Sf.RecodeLoop == 2 && (FrameType == KeyFrame || RefreshGolden || RefreshAltRef))) return false;
        if ((_projectedFrameSize > high && q < maxQ) || (_projectedFrameSize < low && q > minQ)) return true;
        if (_oxcf.RcMode != RateControlMode.Cq) return false;
        if (q > _cqTargetQuality && _projectedFrameSize < _thisFrameTarget * 7 >> 3) return true;
        if (q <= _oxcf.CqLevel || _projectedFrameSize >= _minFrameBandwidth || _activeBestQuality <= _oxcf.CqLevel) return false;
        _activeBestQuality = _oxcf.CqLevel;
        return true;
    }

    // --- references ---

    private void Assign(ref int index, int flag, int to)
    {
        _frameUse[to] |= flag;
        _frameUse[index] &= ~flag;
        index = to;
    }

    /// <summary>update_reference_frames.</summary>
    private void UpdateReferenceFrames()
    {
        if (FrameType == KeyFrame)
        {
            Assign(ref GoldenIndex, GoldFlag, NewIndex);
            Assign(ref AltIndex, AltFlag, NewIndex);
            _currentRefFrames[GoldenFrame] = _currentRefFrames[AltrefFrame] = _currentVideoFrame;
        }
        else
        {
            if (RefreshAltRef)
            {
                Assign(ref AltIndex, AltFlag, NewIndex);
                _currentRefFrames[AltrefFrame] = _currentVideoFrame;
            }
            else if (_copyToAltRef != 0)
            {
                bool last = _copyToAltRef == 1;
                int from = last ? LastIndex : GoldenIndex;
                if (AltIndex != from)
                {
                    Assign(ref AltIndex, AltFlag, from);
                    _currentRefFrames[AltrefFrame] = _currentRefFrames[last ? LastFrame : GoldenFrame];
                }
            }
            if (RefreshGolden)
            {
                Assign(ref GoldenIndex, GoldFlag, NewIndex);
                _currentRefFrames[GoldenFrame] = _currentVideoFrame;
            }
            else if (_copyToGolden != 0)
            {
                bool last = _copyToGolden == 1;
                int from = last ? LastIndex : AltIndex;
                if (GoldenIndex != from)
                {
                    Assign(ref GoldenIndex, GoldFlag, from);
                    _currentRefFrames[GoldenFrame] = _currentRefFrames[last ? LastFrame : AltrefFrame];
                }
            }
        }
        if (RefreshLast)
        {
            Assign(ref LastIndex, LastFlag, NewIndex);
            _currentRefFrames[LastFrame] = _currentVideoFrame;
        }
        if (_oxcf.NoiseSensitivity != 0)
            Denoiser!.UpdateReferences(FrameType == KeyFrame, RefreshAltRef || _copyToAltRef != 0, RefreshGolden || _copyToGolden != 0, RefreshLast, _oxcf.NoiseSensitivity == 4);
    }

    /// <summary>vp8_calc_ss_err and calc_partial_ssl_err.</summary>
    private static int LumaError(VpxFrame a, VpxFrame b, int top, int rows)
    {
        int total = 0;
        for (int y = top; y < top + rows; y += 16)
            for (int x = 0; x < a.YWidth; x += 16)
            {
                VpxDsp.Variance(a.Data, a.YOff + y * a.YStride + x, a.YStride, b.Data, b.YOff + y * b.YStride + x, b.YStride, 16, 16, out uint sse);
                total += (int)sse;
            }
        return total;
    }

    // --- one picture ---

    /// <summary>encode_frame_to_data_rate; returns the size, 0 when the picture is dropped.</summary>
    private int EncodeFrameToDataRate(byte[] dest, int start, ref int frameFlags)
    {
        var o = _oxcf;
        if (_forceNextFrameIntra)
        {
            FrameType = KeyFrame;
            _forceNextFrameIntra = false;
        }
        if (Pass != 2) _perFrameBandwidth = ToInt(Round(_targetBandwidth / _outputFramerate));
        else if (RefreshAltRef)
        {
            _perFrameBandwidth = _twoPass.GfBits;
            _targetBandwidth = (int)(_twoPass.GfBits * _outputFramerate);
        }
        _copyToGolden = _copyToAltRef = 0;
        X.ZbinOverQuant = X.ZbinModeBoost = 0;
        X.ZbinModeBoostEnabled = Pass != 2 || _gfuBoost > 400;
        SignBias[AltrefFrame] = SourceAltRefActive ? 1 : 0;
        if (_currentVideoFrame == 0 || (_frameFlags & FlagKey) != 0 || (o.AutoKey && (uint)FramesSinceKey % (uint)_keyFrameFrequency == 0))
        {
            FrameType = KeyFrame;
            if (o.NoiseSensitivity == 4) Denoiser!.SetParameters(Vp8Denoiser.OnYuv);
        }
        ClosestReferenceFrame = LastFrame;
        if (FrameType != KeyFrame)
        {
            int closest = (RefFrameFlags & LastFlag) != 0 ? LastFrame : (RefFrameFlags & GoldFlag) != 0 ? GoldenFrame : (RefFrameFlags & AltFlag) != 0 ? AltrefFrame : IntraFrame;
            for (int i = 1; i <= 3; i++)
                if ((RefFrameFlags & (i == 3 ? 4 : i)) != 0 && _currentVideoFrame - _currentRefFrames[i] < _currentVideoFrame - _currentRefFrames[closest]) closest = i;
            ClosestReferenceFrame = closest;
        }
        else
        {
            SetupFeatures();
            SourceAltRefActive = false;
            Array.Fill(X.RdThreshMult, 128);
            Array.Clear(ConsecZeroLast);
            Array.Clear(ConsecZeroLastMvBias);
        }
        UpdateRefFrameProbs();
        if (CheckDropBuffer()) return 0;
        if (!PickFrameSize())
        {
            _currentVideoFrame++;
            FramesSinceKey++;
            _extRefreshFrameFlagsPending = false;
            _temporalPatternCounter++;
            return 0;
        }
        SetQualityRange();
        int q = RegulateQ(_thisFrameTarget), zbinHigh, zbinLow = 0;
        zbinHigh = FrameType == KeyFrame ? 0 : o.NumberOfLayers == 1 && (RefreshAltRef || (RefreshGolden && !SourceAltRefActive)) ? 16 : ZbinOqMax;
        ComputeSkinMap();
        if (CyclicRefreshEnabled)
        {
            bool off = o.ScreenContentMode == 2 && RefreshGolden;
            if (CurrentLayer == 0 && !_forceMaxQp && !off) CyclicBackgroundRefresh(q);
            else SegmentationEnabled = false;
        }
        ComputeFrameSizeBounds(out int underLimit, out int overLimit);
        int bottom = _activeBestQuality, top = _activeWorstQuality, qLow = bottom, qHigh = top;
        SaveCodingContext();

        bool loop, worstQChanged, overshootSeen = false, undershootSeen = false;
        do
        {
            SetQuantizer(q);
            ChooseSkipProb(q);
            if (FrameType == KeyFrame) SetupKeyFrame();
            if (VTrace.On) VTrace.W($"frame {_currentVideoFrame} t{FrameType} q{q} g{(RefreshGolden ? 1 : 0)} a{(RefreshAltRef ? 1 : 0)} l{(RefreshLast ? 1 : 0)} tb{_thisFrameTarget} sp{Speed} rd{RdMult},{RdDiv} pi{ProbIntraCoded} pl{ProbLastCoded} pg{ProbGfCoded} aw{_activeWorstQuality} ab{_activeBestQuality} gd{_framesTillGfUpdateDue} bl{(int)_bufferLevel}"); // VTRACE
            EncodeFrame();
            if (Pass == 0 && o.RcMode == RateControlMode.Cbr)
            {
                if (DropForOvershoot(q)) return 0;
                if (FrameType != KeyFrame) _lastPredErrMb = (int)(X.PredictionError / Mbs);
            }
            _projectedFrameSize = Math.Max(_projectedFrameSize - EstimateEntropySavings(), 0);
            if (Pass != 2 && o.AutoKey && FrameType != KeyFrame && CompressorSpeed != 2 && DecideKeyFrame())
            {
                // code it again as a key picture
                FrameType = KeyFrame;
                PickFrameSize();
                SourceAltRefActive = false;
                SetupFeatures();
                RestoreCodingContext();
                q = RegulateQ(_thisFrameTarget);
                ComputeFrameSizeBounds(out underLimit, out overLimit);
                (bottom, top) = (qLow, qHigh) = (_activeBestQuality, _activeWorstQuality);
                loop = worstQChanged = true;
                continue;
            }
            if (overLimit == 0) overLimit = 1;
            worstQChanged = (Pass != 2 || o.RcMode == RateControlMode.Cbr) && q == _activeWorstQuality && _activeWorstQuality < _worstQuality && _projectedFrameSize > overLimit;
            if (worstQChanged)
            {
                int percent = unchecked((_projectedFrameSize - overLimit) * 100) / overLimit;
                while (_activeWorstQuality < _worstQuality && percent > 0)
                {
                    _activeWorstQuality++;
                    percent = (int)(percent * 0.96);
                }
                top = _activeWorstQuality;
            }
            int lastQ = q;
            if (FrameType == KeyFrame && _thisKeyFrameForced)
            {
                int error = LumaError(Source!, Frames[NewIndex], 0, Source!.YHeight);
                if (error > _ambientErr * 7 >> 3)
                {
                    qHigh = q > qLow ? q - 1 : qLow;
                    q = (qHigh + qLow) >> 1;
                }
                else if (error < _ambientErr >> 1)
                {
                    qLow = q < qHigh ? q + 1 : qHigh;
                    q = (qHigh + qLow + 1) >> 1;
                }
                q = Bound(q, qLow, qHigh);
                loop = q != lastQ;
            }
            else if (ShouldRecode(overLimit, underLimit, q, top, bottom))
            {
                int retries = 0;
                if (_projectedFrameSize > _thisFrameTarget)
                {
                    qLow = q < qHigh ? q + 1 : qHigh;
                    if (X.ZbinOverQuant > 0) zbinLow = X.ZbinOverQuant < zbinHigh ? X.ZbinOverQuant + 1 : zbinHigh;
                    if (undershootSeen)
                    {
                        if (!worstQChanged) UpdateRateCorrectionFactors(1);
                        q = (qHigh + qLow + 1) / 2;
                        if (q < MaxQ) X.ZbinOverQuant = 0;
                        else
                        {
                            zbinLow = X.ZbinOverQuant < zbinHigh ? X.ZbinOverQuant + 1 : zbinHigh;
                            X.ZbinOverQuant = (zbinHigh + zbinLow) / 2;
                        }
                    }
                    else
                    {
                        if (!worstQChanged) UpdateRateCorrectionFactors(0);
                        q = RegulateQ(_thisFrameTarget);
                        while ((q < qLow || X.ZbinOverQuant < zbinLow) && retries++ < 10)
                        {
                            UpdateRateCorrectionFactors(0);
                            q = RegulateQ(_thisFrameTarget);
                        }
                    }
                    overshootSeen = true;
                }
                else
                {
                    if (X.ZbinOverQuant == 0) qHigh = q > qLow ? q - 1 : qLow;
                    else zbinHigh = X.ZbinOverQuant > zbinLow ? X.ZbinOverQuant - 1 : zbinLow;
                    if (overshootSeen)
                    {
                        if (!worstQChanged) UpdateRateCorrectionFactors(1);
                        q = (qHigh + qLow) / 2;
                        X.ZbinOverQuant = q < MaxQ ? 0 : (zbinHigh + zbinLow) / 2;
                    }
                    else
                    {
                        if (!worstQChanged) UpdateRateCorrectionFactors(0);
                        q = RegulateQ(_thisFrameTarget);
                        if (o.RcMode == RateControlMode.Cq && q < qLow) qLow = q;
                        while ((q > qHigh || X.ZbinOverQuant > zbinHigh) && retries++ < 10)
                        {
                            UpdateRateCorrectionFactors(0);
                            q = RegulateQ(_thisFrameTarget);
                        }
                    }
                    undershootSeen = true;
                }
                q = Bound(q, qLow, qHigh);
                X.ZbinOverQuant = X.ZbinOverQuant < zbinLow ? zbinLow : X.ZbinOverQuant > zbinHigh ? zbinHigh : X.ZbinOverQuant;
                loop = q != lastQ;
            }
            else loop = false;
            if (IsSrcFrameAltRef) loop = false;
            if (loop) RestoreCodingContext();
        }
        while (loop);
        return FinishFrame(dest, start, q, worstQChanged, ref frameFlags);
    }

    private static int Bound(int q, int low, int high) => q > high ? high : q < low ? low : q;

    private void ChooseSkipProb(int q)
    {
        ProbSkipFalse = _baseSkipFalseProb[q];
        if (FrameType == KeyFrame) return;
        int last = _lastSkipFalseProbs[RefreshAltRef ? 2 : RefreshGolden ? 1 : 0];
        if (last != 0) ProbSkipFalse = last;
        ProbSkipFalse = Math.Clamp(ProbSkipFalse, 5, 250);
        if (_oxcf.NumberOfLayers == 1 && IsSrcFrameAltRef) ProbSkipFalse = 1;
    }

    /// <summary>The choice of active_best_quality and active_worst_quality in encode_frame_to_data_rate.</summary>
    private void SetQualityRange()
    {
        var o = _oxcf;
        bool cbr = o.RcMode == RateControlMode.Cbr, cq = o.RcMode == RateControlMode.Cq;
        if (cbr && _bufferLevel >= o.OptimalBufferLevel && _bufferedMode)
        {
            int adjustment = _activeWorstQuality / 4;
            if (adjustment != 0)
            {
                if (_bufferLevel < o.MaximumBufferSize)
                {
                    int step = (int)((o.MaximumBufferSize - o.OptimalBufferLevel) / adjustment);
                    adjustment = step != 0 ? (int)((_bufferLevel - o.OptimalBufferLevel) / step) : 0;
                }
                _activeWorstQuality = Math.Max(_activeWorstQuality - adjustment, _activeBestQuality);
            }
        }
        if (Pass == 2 || _niFrames > 150)
        {
            int q = _activeWorstQuality;
            if (FrameType == KeyFrame)
            {
                _activeBestQuality = (Pass == 2 && _gfuBoost > 600 ? Vp8EncTables.KfLowMotionMinQ : Vp8EncTables.KfHighMotionMinQ)[q];
                if (Pass == 2 && _thisKeyFrameForced)
                {
                    if (_activeBestQuality > _avgFrameQIndex * 7 / 8) _activeBestQuality = _avgFrameQIndex * 7 / 8;
                    else if (_activeBestQuality < _avgFrameQIndex >> 2) _activeBestQuality = _avgFrameQIndex >> 2;
                }
            }
            else if (o.NumberOfLayers == 1 && (RefreshGolden || RefreshAltRef))
            {
                if (FramesSinceKey > 1 && _avgFrameQIndex < _activeWorstQuality) q = _avgFrameQIndex;
                if (cq && q < _cqTargetQuality) q = _cqTargetQuality;
                if (Pass == 2)
                {
                    _activeBestQuality = (_gfuBoost > 1000 ? Vp8EncTables.GfLowMotionMinQ : _gfuBoost < 400 ? Vp8EncTables.GfHighMotionMinQ : Vp8EncTables.GfMidMotionMinQ)[q];
                    if (cq) _activeBestQuality = _activeBestQuality * 15 / 16;
                }
                else _activeBestQuality = Vp8EncTables.GfHighMotionMinQ[q];
            }
            else
            {
                _activeBestQuality = Vp8EncTables.InterMinQ[q];
                if (cq && _activeBestQuality < _cqTargetQuality) _activeBestQuality = _rollingActualBits < _minFrameBandwidth ? o.CqLevel : _cqTargetQuality;
            }
            if (cbr)
            {
                if (_bufferLevel >= o.MaximumBufferSize) _activeBestQuality = _bestQuality;
                else if (_bufferLevel > o.OptimalBufferLevel)
                {
                    int fraction = (int)((_bufferLevel - o.OptimalBufferLevel) * 128 / (o.MaximumBufferSize - o.OptimalBufferLevel));
                    _activeBestQuality -= (_activeBestQuality - _bestQuality) * fraction / 128;
                }
            }
        }
        else if (cq)
        {
            if (FrameType == KeyFrame || RefreshGolden || RefreshAltRef) _activeBestQuality = _bestQuality;
            else if (_activeBestQuality < _cqTargetQuality) _activeBestQuality = _cqTargetQuality;
        }
        _activeWorstQuality = Math.Min(_activeWorstQuality, _worstQuality);
        _activeBestQuality = Math.Max(_activeBestQuality, _bestQuality);
        _activeWorstQuality = Math.Max(_activeWorstQuality, _activeBestQuality);
    }

    /// <summary>The part of encode_frame_to_data_rate after its loop.</summary>
    private int FinishFrame(byte[] dest, int start, int q, bool worstQChanged, ref int frameFlags)
    {
        var o = _oxcf;
        bool key = FrameType == KeyFrame;
        if (_nextKeyFrameForced && _twoPass.FramesToKey == 0) _ambientErr = LumaError(Source!, Frames[NewIndex], 0, Source!.YHeight);
        if (ShowFrame && !key)
            for (int row = 0, m = 0; row < MbRows + 1; row++)
                for (int col = 0; col < MbCols + 1; col++, m++)
                {
                    var mi = Modes[m];
                    int i = col + row * (ModeStride + 1);
                    if (mi.RefFrame != IntraFrame) LfMv[i] = mi.Mv;
                    LfRefFrameSignBias[i] = SignBias[mi.RefFrame];
                    LfRefFrame[i] = mi.RefFrame;
                }
        _zeroMvCount = 0;
        if (!key)
            for (int row = 0; row < MbRows; row++)
                foreach (var m in Modes.AsSpan(ModeOrigin + row * ModeStride, MbCols))
                    if (m.Mode == ZeroMv && m.RefFrame == LastFrame) _zeroMvCount++;
        if (o.NumberOfLayers == 1) UpdateGfUsageMaps();
        if (key) RefreshLast = true;
        _copyToAltRef = o.ErrorResilient == 0 && RefreshGolden && !_extRefreshFrameFlagsPending ? 2 : 0;
        if (o.NoiseSensitivity != 0 && o.ScreenContentMode == 0 && FramesSinceKey % 8 == 0 && !key)
        {
            if (o.NoiseSensitivity < 4) MseSourceDenoised = Denoiser!.PartialSourceError(Source!);
            else Denoiser!.ChooseMode(Source!, BaseQIndex, _refFramerate, o.NumberOfLayers > 1 ? _layers[^1].TargetBandwidth : _targetBandwidth);
        }
        LoopFilterFrame();
        UpdateReferenceFrames();
        if (o.ErrorResilient != 0) RefreshEntropyProbs = false;
        int size = PackBitstream(dest, start);
        LastFrameType = FrameType;
        _totalByteCount += size;
        _projectedFrameSize = size << 3;
        for (int i = CurrentLayer + 1; i < o.NumberOfLayers; i++) _layers[i].TotalByteCount += size;
        if (!worstQChanged) UpdateRateCorrectionFactors(2);
        if (key)
        {
            _lastQKey = BaseQIndex;
            AdjustKeyFrameContext();
        }
        else
        {
            _lastQInter = BaseQIndex;
            _avgFrameQIndex = (2 + 3 * _avgFrameQIndex + BaseQIndex) >> 2;
        }
        if (!key && (o.NumberOfLayers > 1 || (!RefreshGolden && !RefreshAltRef)))
        {
            _niFrames++;
            _niTotQi += q;
            _niAvQi = _niTotQi / _niFrames;
            if (Pass != 2)
            {
                if (_niFrames <= 150) _niAvQi = (_niAvQi + _worstQuality + 1) / 2;
                if (q > _niAvQi) _niAvQi = q - 1;
            }
        }
        _bitsOffTarget += ShowFrame ? _avPerFrameBandwidth - _projectedFrameSize : -_projectedFrameSize;
        _bitsOffTarget = Math.Min(_bitsOffTarget, o.MaximumBufferSize);
        if (o.ScreenContentMode != 0 && _bitsOffTarget < -o.MaximumBufferSize) _bitsOffTarget = -o.MaximumBufferSize;
        _rollingTargetBits = (int)(((long)_rollingTargetBits * 3 + _thisFrameTarget + 2) >> 2);
        _rollingActualBits = (int)(((long)_rollingActualBits * 3 + _projectedFrameSize + 2) >> 2);
        _longRollingTargetBits = (int)(((long)_longRollingTargetBits * 31 + _thisFrameTarget + 16) >> 5);
        _longRollingActualBits = (int)(((long)_longRollingActualBits * 31 + _projectedFrameSize + 16) >> 5);
        _totalActualBits += _projectedFrameSize;
        _bufferLevel = _bitsOffTarget;
        for (int i = CurrentLayer + 1; i < o.NumberOfLayers; i++)
        {
            var l = _layers[i];
            l.BitsOffTarget = Math.Min(l.BitsOffTarget + (int)Round(l.TargetBandwidth / l.Framerate - _projectedFrameSize), l.MaximumBufferSize);
            l.TotalActualBits += _projectedFrameSize;
            l.BufferLevel = l.BitsOffTarget;
        }
        if (key) _twoPass.KfGroupBits = Math.Max(_twoPass.KfGroupBits + _thisFrameTarget - _projectedFrameSize, 0);
        else if (RefreshGolden || RefreshAltRef) _twoPass.GfGroupBits = Math.Max(_twoPass.GfGroupBits + _thisFrameTarget - _projectedFrameSize, 0);
        if (!key)
        {
            _lastSkipFalseProbs[RefreshAltRef ? 2 : RefreshGolden ? 1 : 0] = ProbSkipFalse;
            if (!RefreshAltRef && !RefreshGolden) _baseSkipFalseProb[BaseQIndex] = ProbSkipFalse;
        }
        _extRefreshFrameFlagsPending = false;
        _frameFlags = _frameFlags & ~(FlagGolden | FlagAltRef) | (RefreshGolden ? FlagGolden : 0) | (RefreshAltRef ? FlagAltRef : 0);
        if (RefreshLast && RefreshGolden) _goldIsLast = true;
        else if (RefreshLast != RefreshGolden) _goldIsLast = false;
        if (RefreshLast && RefreshAltRef) _altIsLast = true;
        else if (RefreshLast != RefreshAltRef) _altIsLast = false;
        if (RefreshAltRef && RefreshGolden) _goldIsAlt = true;
        else if (RefreshAltRef != RefreshGolden) _goldIsAlt = false;
        RefFrameFlags = LastFlag | GoldFlag | AltFlag;
        if (_goldIsLast) RefFrameFlags &= ~GoldFlag;
        if (_altIsLast || _goldIsAlt) RefFrameFlags &= ~AltFlag;
        if (o.ErrorResilient == 0)
        {
            if (o.PlayAlternate && RefreshAltRef && !key) UpdateAltRefStats();
            else UpdateGoldenStats();
        }
        if (key)
        {
            frameFlags = _frameFlags | FlagKey;
            FrameType = InterFrame;
            _lastFramePercentIntra = 100;
        }
        else
        {
            frameFlags = _frameFlags & ~FlagKey;
            _lastFramePercentIntra = ThisFramePercentIntra;
        }
        UpdateSegmentationMap = UpdateSegmentationData = _lfDeltaUpdate = false;
        if (ShowFrame)
        {
            _currentVideoFrame++;
            FramesSinceKey++;
            _temporalPatternCounter++;
        }
        return size;
    }

    /// <summary>What <see cref="GetCompressedData"/> tells about a picture; its size is 0 when it was dropped.</summary>
    public readonly record struct Coded(int Size, long Start, long End, int Flags);

    public long LastTimeStampSeen => _lastTimeStampSeen;

    /// <summary>vp8_get_compressed_data; null when there is nothing to code.</summary>
    public Coded? GetCompressedData(byte[] dest, int start, bool flush)
    {
        var o = _oxcf;
        VpxFrame? filtered = null;
        _source = null;
        if (o.ErrorResilient == 0 && o.PlayAlternate && _sourceAltRefPending && _lookahead!.PeekForward(_framesTillGfUpdateDue) is { } later)
        {
            _source = _altRefSource = later;
            if (o.ArnrMaxFrames > 0)
            {
                FilterAltRef(_framesTillGfUpdateDue);
                filtered = _altRefBuffer;
            }
            _framesTillAltRef = _framesTillGfUpdateDue;
            (RefreshAltRef, RefreshGolden, RefreshLast, ShowFrame) = (true, false, false, false);
            _sourceAltRefPending = IsSrcFrameAltRef = false;
        }
        if (_source == null)
        {
            if (Pass == 1 && _currentVideoFrame > 0) _lastSource = _lookahead!.PeekBackward();
            _source = _lookahead!.Pop(flush);
            if (_source != null)
            {
                ShowFrame = true;
                IsSrcFrameAltRef = _altRefSource != null && _source == _altRefSource;
                if (IsSrcFrameAltRef) _altRefSource = null;
            }
        }
        if (_source is not { } source)
        {
            if (flush && Pass == 1 && !_firstPassDone)
            {
                EndFirstPass();
                _firstPassDone = true;
            }
            return null;
        }
        Source = filtered ?? source.Image;
        int flags = source.Flags;
        if (source.Start < _firstTimeStampEver) _firstTimeStampEver = _lastEndTimeStampSeen = source.Start;
        if (ShowFrame) UpdateFramerate(source);
        if (o.NumberOfLayers > 1)
        {
            UpdateLayerContexts();
            int layer = TemporalLayerId >= 0 ? TemporalLayerId : o.LayerId[_temporalPatternCounter % (uint)o.Periodicity];
            RestoreLayerContext(layer);
            NewFramerate(_layers[layer].Framerate);
        }
        long began = CompressorSpeed == 2 ? Stopwatch.GetTimestamp() : 0;
        LfZeroMvPct = _zeroMvCount * 100 / Mbs;
        FrameType = InterFrame;
        _frameFlags = flags;
        NewIndex = Array.IndexOf(_frameUse, 0);
        int size = 0;
        if (Pass == 1)
        {
            SetQuantizer(26);
            FirstPass();
        }
        else
        {
            if (Pass == 2 && !RefreshAltRef) SecondPass();
            size = EncodeFrameToDataRate(dest, start, ref flags);
            if (Pass == 2)
            {
                _twoPass.BitsLeft -= 8 * size;
                if (!RefreshAltRef) _twoPass.BitsLeft += (long)((double)(o.TargetBandwidth * (uint)o.TwoPassVbrMinSection / 100) / _framerate);
            }
        }
        if (CompressorSpeed == 2) MeasureTime(began);
        if (!RefreshEntropyProbs) Fc.CopyFrom(_savedContext);
        if (RefreshAltRef) _contextAltRef.CopyFrom(Fc);
        if (RefreshGolden) _contextGolden.CopyFrom(Fc);
        if (RefreshLast) _contextLast.CopyFrom(Fc);
        if (size > 0)
        {
            Droppable = !(FrameType == KeyFrame || RefreshLast || RefreshGolden || RefreshAltRef || _copyToGolden != 0 || _copyToAltRef != 0 || RefreshEntropyProbs || _lfDeltaUpdate
                || UpdateSegmentationMap || UpdateSegmentationData);
            RefreshEntropyProbs = RefreshLast = true;
            RefreshAltRef = RefreshGolden = false;
            FrameType = InterFrame;
        }
        if (o.NumberOfLayers > 1) SaveLayerContext();
        return new Coded(size, source.Start, source.End, flags);
    }

    /// <summary>The time per picture that <see cref="ChooseSpeed"/> looks at.</summary>
    private void MeasureTime(long began)
    {
        int duration = (int)Stopwatch.GetElapsedTime(began).TotalMicroseconds, half = duration / 2;
        if (FrameType != KeyFrame) _avgEncodeTime = _avgEncodeTime == 0 ? duration : (7 * _avgEncodeTime + duration) >> 3;
        if (half != 0) _avgPickModeTime = _avgPickModeTime == 0 ? half : (7 * _avgPickModeTime + half) >> 3;
    }

    /// <summary>The frame rate estimate of vp8_get_compressed_data.</summary>
    private void UpdateFramerate(LookaheadEntry source)
    {
        long duration;
        int step = 0;
        if (source.Start == _firstTimeStampEver)
        {
            duration = source.End - source.Start;
            step = 1;
        }
        else
        {
            duration = Math.Min(source.End - _lastEndTimeStampSeen, long.MaxValue / 10);
            long last = _lastEndTimeStampSeen - _lastTimeStampSeen;
            if (last != 0) step = (int)((duration - last) * 10 / last);
        }
        if (duration != 0)
        {
            if (step != 0) _refFramerate = 10000000.0 / duration;
            else
            {
                double interval = Math.Min((double)(source.End - _firstTimeStampEver), 10000000.0);
                double average = 10000000.0 / _refFramerate;
                average *= interval - average + duration;
                average /= interval;
                _refFramerate = 10000000.0 / average;
            }
            if (_oxcf.NumberOfLayers > 1)
                for (int i = 0; i < _oxcf.NumberOfLayers; i++) _layers[i].Framerate = _refFramerate / _oxcf.RateDecimator[i];
            else NewFramerate(_refFramerate);
        }
        _lastTimeStampSeen = source.Start;
        _lastEndTimeStampSeen = source.End;
    }
}
