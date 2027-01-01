// Port of libvpx vp9/vp9_cx_iface.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.InteropServices;
using SharpFF.Util;

namespace SharpFF.Codec.LibVpx;

/// <summary>vpx_codec_vp9_cx: checks the settings, converts time stamps and joins hidden frames with the shown one after them.</summary>
internal sealed class Vp9Codec : VpxCodec
{
    private const int TicksPerSecond = 10000000, MaxLag = 25, MaxAltRefLayers = 6;

    /// <summary>struct vp9_extracfg with default_extra_cfg.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct ExtraConfig()
    {
        public int CpuUsed, AutoAltRef = 1, Sharpness, StaticThreshold, TileColumns = 6, TileRows, Tpl = 1, ArnrMaxFrames = 7, ArnrStrength = 5, MinGfInterval, CqLevel = 10, MaxIntraBitratePct,
            Lossless, TargetLevel = Vp9Level.Max, FrameParallel = 1, AqMode, Content, ColorSpace, ColorRange, RowMt;
        public VpxTuning Tuning;
    }

    private readonly VpxConfig _config;
    private readonly Vp9Encoder _encoder;
    private ExtraConfig _extra = new();
    private Vp9EncoderConfig _encoderConfig;
    private readonly long _ticksNum, _ticksDen;
    private long? _ptsOffset;
    private int _fixedKeyCounter;
    private byte[] _buffer = [];
    /// <summary>cx_data_sz: the library leaves its loop once half of its buffer is used.</summary>
    private int _bufferSize;
    private VpxPacket? _pending;
    private readonly int[] _pendingSizes = new int[8];
    private int _pendingCount, _pendingMagnitude;
    private bool _firstPassDone;

    /// <summary>encoder_init.</summary>
    public Vp9Codec(VpxConfig config)
    {
        _config = config;
        long num = (long)config.TimeBase.Num * TicksPerSecond, den = config.TimeBase.Den, gcd = (long)System.Numerics.BigInteger.GreatestCommonDivisor(num, den);
        (_ticksNum, _ticksDen) = (num / gcd, den / gcd);
        if (Validate(config, _extra) is { } error) throw Invalid(error);
        if (config.TsNumberLayers > 1 && config.Pass != 0) throw new SharpFFException(ErrorCode.NotImplemented, "libvpx-vp9: temporal layers with two passes are not supported");
        _encoderConfig = CreateConfig();
        _encoder = new(_encoderConfig);
        if (config.TsNumberLayers <= 1) return;
        _encoder.UseSvc = true;
        _encoder.SetRowMt();
    }

    public override int LastQuantizer
    {
        get
        {
            int q = _encoder.Cm.BaseQIndex;
            return q <= 244 ? (q + 3) >> 2 : q <= 249 ? 62 : 63;
        }
    }

    public override int? Level => _encoder.CurrentLevel;

    /// <summary>validate_config.</summary>
    private static string? Validate(VpxConfig c, in ExtraConfig x)
    {
        static string? Range(string name, long v, long min, long max) => v < min || v > max ? $"{name} out of range [{min}..{max}]" : null;
        string? error = Range("g_w", c.Width, 1, 65536) ?? Range("g_h", c.Height, 1, 65536)
            ?? Range("g_timebase.den", c.TimeBase.Den, 1, 1000000000) ?? Range("g_timebase.num", c.TimeBase.Num, 1, 1000000000)
            ?? Range("g_profile", c.Profile, 0, 3) ?? Range("rc_max_quantizer", c.MaxQuantizer, 0, 63) ?? Range("rc_min_quantizer", c.MinQuantizer, 0, c.MaxQuantizer)
            ?? Range("aq_mode", x.AqMode, 0, 6) ?? Range("g_lag_in_frames", c.LagInFrames, 0, MaxLag)
            ?? Range("rc_undershoot_pct", c.UndershootPct, 0, 100) ?? Range("rc_overshoot_pct", c.OvershootPct, 0, 100)
            ?? Range("rc_2pass_vbr_bias_pct", c.VbrBiasPct, 0, 100) ?? Range("rc_2pass_vbr_corpus_complexity", c.VbrCorpusComplexity, 0, 10000)
            ?? Range("rc_dropframe_thresh", c.DropFrameThreshold, 0, 100) ?? Range("min_gf_interval", x.MinGfInterval, 0, MaxLag - 1)
            ?? Range("ts_number_layers", c.TsNumberLayers, 1, 5);
        if (error != null) return error;
        if (x.TargetLevel is not (0 or Vp9Level.Auto or Vp9Level.Max or 10 or 11 or 20 or 21 or 30 or 31 or 40 or 41 or 50 or 51 or 52 or 60 or 61 or 62)) return "target_level is invalid";
        if (c.TsNumberLayers > 1)
        {
            if (c.TsRateDecimator[c.TsNumberLayers - 1] != 1) return "ts_rate_decimator[cfg->ts_number_layers - 1] out of range [1..1]";
            for (int i = c.TsNumberLayers - 2; i > 0; i--)
                if (c.TsRateDecimator[i - 1] != 2 * c.TsRateDecimator[i]) return "ts_rate_decimator factors are not powers of 2";
        }
        if (c.KeyMinDistance != c.KeyMaxDistance && c.KeyMinDistance > 0) return "kf_min_dist not supported in auto mode, use 0 or kf_max_dist instead.";
        error = Range("enable_auto_alt_ref", x.AutoAltRef, 0, MaxAltRefLayers) ?? Range("cpu_used", x.CpuUsed, -9, 9) ?? Range("tile_columns", x.TileColumns, 0, 6)
            ?? Range("tile_rows", x.TileRows, 0, 2) ?? Range("sharpness", x.Sharpness, 0, 7) ?? Range("arnr_max_frames", x.ArnrMaxFrames, 0, 15) ?? Range("arnr_strength", x.ArnrStrength, 0, 6)
            ?? Range("cq_level", x.CqLevel, 0, 63) ?? Range("content", x.Content, 0, 2);
        if (error != null) return error;
        if (c.Pass == 2)
        {
            if (c.Statistics is not { } s) return "rc_twopass_stats_in.buf not set.";
            if (s.Length % Vp9FirstPassStats.Size != 0) return "rc_twopass_stats_in.sz indicates truncated packet.";
            int packets = s.Length / Vp9FirstPassStats.Size;
            if (packets == 0) return "rc_twopass_stats_in.buf not set.";
            if (packets < 2) return "rc_twopass_stats_in requires at least two packets.";
            if ((int)(Vp9FirstPassStats.Read(s.AsSpan((packets - 1) * Vp9FirstPassStats.Size)).Count + 0.5) != packets - 1) return "rc_twopass_stats_in missing EOS stats packet";
        }
        if (c.Profile <= 1 && c.BitDepth > 8) return "Codec high bit-depth not supported in profile < 2";
        if (c.Profile > 1 && c.BitDepth == 8) return "Codec bit-depth 8 not supported in profile > 1";
        return null;
    }

    /// <summary>set_encoder_config.</summary>
    private Vp9EncoderConfig CreateConfig()
    {
        var c = _config;
        ref readonly var x = ref _extra;
        double framerate = (double)c.TimeBase.Den / c.TimeBase.Num;
        if (framerate > 180) framerate = 30;
        bool vbr = c.RcMode == RateControlMode.Vbr, lossless = x.Lossless != 0;
        long raw = (uint)(long)((long)c.Width * c.Height * c.BitDepth * 3 * framerate / 1000);
        c.TargetBitrate = Math.Min(Math.Min(raw, c.TargetBitrate), 1000000);
        var o = new Vp9EncoderConfig
        {
            Profile = c.Profile, BitDepth = c.BitDepth, Width = c.Width, Height = c.Height, HighBitDepth = c.BitDepth > 8, SubX = c.SubX, SubY = c.SubY,
            InitFramerate = framerate, TimebaseInTsNum = _ticksNum, TimebaseInTsDen = _ticksDen,
            Mode = EncodeMode.Good, Pass = c.Pass, LagInFrames = c.Pass == 1 ? 0 : c.LagInFrames, RcMode = c.RcMode, TargetBandwidth = 1000 * c.TargetBitrate,
            RcMaxIntraBitratePct = x.MaxIntraBitratePct,
            BestAllowedQ = lossless ? 0 : Vp9Encoder.QuantizerToQIndex(c.MinQuantizer), WorstAllowedQ = lossless ? 0 : Vp9Encoder.QuantizerToQIndex(c.MaxQuantizer),
            CqLevel = Vp9Encoder.QuantizerToQIndex(x.CqLevel), FixedQ = -1, UnderShootPct = c.UndershootPct, OverShootPct = c.OvershootPct,
            MaximumBufferSizeMs = vbr ? 240000 : c.BufferSize, StartingBufferLevelMs = vbr ? 60000 : c.BufferInitial, OptimalBufferLevelMs = vbr ? 60000 : c.BufferOptimal,
            DropFramesWaterMark = c.DropFrameThreshold, TwoPassVbrBias = c.VbrBiasPct, TwoPassVbrMinSection = c.VbrMinSectionPct, TwoPassVbrMaxSection = c.VbrMaxSectionPct,
            VbrCorpusComplexity = c.VbrCorpusComplexity, AutoKey = c.KeyMinDistance != c.KeyMaxDistance, KeyFreq = c.KeyMaxDistance, Speed = Math.Abs(x.CpuUsed),
            EncodeBreakout = x.StaticThreshold, EnableAutoArf = x.AutoAltRef, Sharpness = x.Sharpness, TwoPassStatsIn = c.Statistics, ColorSpace = x.ColorSpace, ColorRange = x.ColorRange,
            ArnrMaxFrames = x.ArnrMaxFrames, ArnrStrength = x.ArnrStrength, MinGfInterval = x.MinGfInterval, Tuning = x.Tuning, Content = (TuneContent)x.Content,
            TileColumns = x.TileColumns, TileRows = c.Threads > 1 && x.TileColumns > 0 ? 0 : x.TileRows, EnableTplModel = x.Tpl != 0, MaxThreads = c.Threads,
            ErrorResilientMode = c.ErrorResilient != 0, FrameParallelDecodingMode = x.FrameParallel != 0, AqMode = (AqMode)x.AqMode, TsNumberLayers = c.TsNumberLayers,
            TemporalLayeringMode = c.TemporalLayeringMode, TargetLevel = x.TargetLevel, RowMt = x.RowMt != 0,
        };
        for (int i = 0; i < c.TsNumberLayers; i++) o.LayerTargetBitrate[i] = c.LayerTargetBitrate[i] > int.MaxValue / 1000 ? int.MaxValue : 1000 * c.LayerTargetBitrate[i];
        if (o.Pass != 0) o.SsTargetBitrate = (int)o.TargetBandwidth;
        for (int i = 0; i < 5; i++) o.TsRateDecimator[i] = c.TsNumberLayers > 1 && c.TsRateDecimator[i] != 0 ? c.TsRateDecimator[i] : 1;
        ApplyLevel(o);
        return o;
    }

    /// <summary>config_target_level.</summary>
    private static void ApplyLevel(Vp9EncoderConfig o)
    {
        int i = Vp9Level.IndexOf(o.TargetLevel);
        if (i < 0) return;
        var level = Vp9Level.Specs[i];
        double most = level.AverageBitrate * 800.0;
        if (o.TargetBandwidth > most) o.TargetBandwidth = (long)most;
        if (o.Pass != 0) o.SsTargetBitrate = (int)o.TargetBandwidth;
        o.OverShootPct = Math.Min(o.OverShootPct, (int)((most * 1.10 - o.TargetBandwidth) * 100 / o.TargetBandwidth));
        o.WorstAllowedQ = 255;
        if (o.MinGfInterval <= (int)level.MinAltRefDistance) o.MinGfInterval = (int)level.MinAltRefDistance + 1;
        while (o.TileColumns > 0 && level.MaxColTiles < 1 << o.TileColumns) o.TileColumns--;
    }

    public override string? Control(VpxControl id, int value)
    {
        var x = _extra;
        switch (id)
        {
            case VpxControl.CpuUsed: x.CpuUsed = Math.Clamp(value, -9, 9); break;
            case VpxControl.EnableAutoAltRef: x.AutoAltRef = value; break;
            case VpxControl.ArnrMaxFrames: x.ArnrMaxFrames = value; break;
            case VpxControl.ArnrStrength: x.ArnrStrength = value; break;
            case VpxControl.ArnrType: return null;
            case VpxControl.Tuning: x.Tuning = (VpxTuning)value; break;
            case VpxControl.Sharpness: x.Sharpness = value; break;
            case VpxControl.StaticThreshold: x.StaticThreshold = value; break;
            case VpxControl.CqLevel: x.CqLevel = value; break;
            case VpxControl.MaxIntraBitratePct: x.MaxIntraBitratePct = value; break;
            case VpxControl.Lossless: x.Lossless = value; break;
            case VpxControl.TileColumns: x.TileColumns = value; break;
            case VpxControl.TileRows: x.TileRows = value; break;
            case VpxControl.FrameParallelDecoding: x.FrameParallel = value; break;
            case VpxControl.AqMode: x.AqMode = value; break;
            case VpxControl.ColorSpace: x.ColorSpace = value; break;
            case VpxControl.ColorRange: x.ColorRange = value; break;
            case VpxControl.TargetLevel: x.TargetLevel = value; break;
            case VpxControl.RowMt: x.RowMt = value; break;
            case VpxControl.TuneContent: x.Content = value; break;
            case VpxControl.Tpl: x.Tpl = value; break;
            case VpxControl.MinGfInterval: x.MinGfInterval = value; break;
            default: return "Unsupported control";
        }
        if (Validate(_config, x) is { } error) return error;
        _extra = x;
        _encoder.ChangeConfig(_encoderConfig = CreateConfig());
        return null;
    }

    public override string? SetTemporalLayer(int layer)
    {
        bool valid = layer >= 0 && layer < _config.TsNumberLayers;
        // C takes the number before it looks at it, and so a stream without layers loses what only the lowest layer has
        if (valid || _config.TsNumberLayers == 1 && layer is > 0 and < Vp9Svc.MaxTemporalLayers) _encoder.Svc.TemporalLayerId = _encoder.Svc.NextTemporalLayerId = layer;
        return valid ? null : $"no temporal layer {layer}";
    }

    /// <summary>VP9E_SET_SVC_REF_FRAME_CONFIG.</summary>
    public override VpxReferenceConfig UseReferenceConfig()
    {
        _encoder.Svc.UseRefFrameConfig = true;
        return _encoder.Svc;
    }

    public override bool SetRoiMap(ReadOnlySpan<byte> map, int rows, int cols, ReadOnlySpan<int> deltaQ) =>
        _encoder.SetRoiMap(map, rows, cols, deltaQ, stackalloc int[8], stackalloc int[8], [-1, -1, -1, -1, -1, -1, -1, -1]);

    /// <summary>pick_quickcompress_mode.</summary>
    private void ChooseMode(long duration, int deadline)
    {
        var mode = EncodeMode.Best;
        int pass = _encoderConfig.Pass;
        if (_config.Pass == 0)
        {
            if (deadline != 0) mode = (ulong)(long)deadline > (ulong)duration * (ulong)_ticksNum / ((ulong)_ticksDen * (TicksPerSecond / 1000000)) ? EncodeMode.Good : EncodeMode.Realtime;
        }
        else if (_config.Pass == 2) mode = deadline != 0 ? EncodeMode.Good : EncodeMode.Best;
        if (deadline == DeadlineRealtime) (pass, mode) = (0, EncodeMode.Realtime);
        if (_encoderConfig.Mode == mode) return;
        _encoderConfig = CreateConfig();
        (_encoderConfig.Mode, _encoderConfig.Pass) = (mode, pass);
        _encoder.ChangeConfig(_encoderConfig);
    }

    /// <summary>encoder_encode.</summary>
    public override void Encode(Frame? frame, int firstPlane, long pts, long duration, int flags, int deadline)
    {
        if (frame != null)
        {
            // grows at the second picture: only coding the first one finds out about more than one layer of alternate references
            int bits = (_config.SubX, _config.SubY) switch { (1, 1) => 12, (0, 0) => 24, _ => 16 } * (_config.BitDepth > 8 ? 2 : 1);
            int size = Math.Max(_config.Width * _config.Height * bits / 8 * (_encoder.MultiLayerArf ? 8 : 2), 8192);
            if (_bufferSize < size) _buffer = new byte[_bufferSize = size];
        }
        ChooseMode(duration, deadline);
        if ((flags & VpxFlags.NoUpdateGolden) != 0 && (flags & VpxFlags.ForceGolden) != 0 || (flags & VpxFlags.NoUpdateAltRef) != 0 && (flags & VpxFlags.ForceAltRef) != 0)
            throw new SharpFFException(ErrorCode.InvalidData, "Error encoding frame: Conflicting flags.");
        _encoder.ApplyFlags(flags);
        if (_config.KeyMinDistance == _config.KeyMaxDistance && ++_fixedKeyCounter > _config.KeyMinDistance)
        {
            flags |= VpxFlags.ForceKeyFrame;
            _fixedKeyCounter = 1;
        }
        if (frame != null)
        {
            _ptsOffset ??= pts;
            if (pts < _ptsOffset) throw new SharpFFException(ErrorCode.InvalidData, "Error encoding frame: pts is smaller than initial pts");
            pts -= _ptsOffset.Value;
            _encoder.ReceiveFrame(frame, firstPlane, pts * _ticksNum / _ticksDen, (pts + duration) * _ticksNum / _ticksDen, flags & VpxFlags.ForceKeyFrame);
        }
        if (_encoderConfig.Pass == 1 && !_encoder.UseSvc)
        {
            Span<byte> stats = stackalloc byte[Vp9FirstPassStats.Size];
            if (frame != null)
            {
                _encoder.GetCompressedData(_buffer, false);
                _encoder.TwoPass.ThisFrameStats.Write(stats);
            }
            else
            {
                if (_firstPassDone) return;
                _firstPassDone = true;
                _encoder.TwoPass.TotalStats.Write(stats);
            }
            Statistics.Write(stats);
            return;
        }
        int left = _bufferSize - (_pending?.Size ?? 0);
        if (left < _bufferSize / 2) throw new SharpFFException(ErrorCode.InvalidData, "Error encoding frame: Compressed data buffer too small");
        while (_bufferSize != 0 && left >= _bufferSize / 2 && _encoder.GetCompressedData(_buffer, frame == null) is { } coded)
        {
            if (coded.Size == 0) continue;
            left -= coded.Size;
            var data = _buffer.AsSpan(0, coded.Size);
            if (!_encoder.Cm.ShowFrame)
            {
                (_pending ??= NewPacket()).Append(data);
                AddPending(coded.Size);
                continue;
            }
            var packet = _pending ?? NewPacket();
            packet.Append(data);
            if (_pending != null)
            {
                AddPending(coded.Size);
                left -= WriteSuperframeIndex(packet);
                (_pending, _pendingCount, _pendingMagnitude) = (null, 0, 0);
            }
            long round = Math.Max(_ticksNum / 2 - 1, 0);
            packet.Pts = (coded.Start * _ticksDen + round) / _ticksNum + _ptsOffset!.Value;
            packet.Key = _encoder.Cm.FrameType == Vp9Const.KeyFrame || _encoder.UseSvc && _encoder.Svc.LayerIsKeyFrame;
            Packets.Enqueue(packet);
            if (_encoder.IsOnePassSvc) break;
        }
    }

    private void AddPending(int size)
    {
        _pendingSizes[_pendingCount++] = size;
        _pendingMagnitude |= size;
    }

    /// <summary>write_superframe_index.</summary>
    private int WriteSuperframeIndex(VpxPacket packet)
    {
        int bytes = 1;
        while (bytes < 4 && (uint)_pendingMagnitude >= (uint)((1L << 8 * bytes) - 1)) bytes++;
        Span<byte> index = stackalloc byte[2 + bytes * _pendingCount];
        index[0] = index[^1] = (byte)(0xc0 | (bytes - 1) << 3 | (_pendingCount - 1));
        for (int i = 0, o = 1; i < _pendingCount; i++)
            for (int k = 0; k < bytes; k++) index[o++] = (byte)(_pendingSizes[i] >> 8 * k);
        packet.Append(index);
        return index.Length;
    }
}
