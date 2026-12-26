// Port of libvpx vp8/vp8_cx_iface.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.InteropServices;
using SharpFF.Util;

namespace SharpFF.Codec.LibVpx;

/// <summary>vpx_codec_vp8_cx: checks the settings and converts time stamps.</summary>
internal sealed class Vp8Codec : VpxCodec
{
    private const int MaxLag = 25;

    /// <summary>struct vp8_extracfg with default_extracfg.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct ExtraConfig()
    {
        public int CpuUsed, AutoAltRef, NoiseSensitivity, Sharpness, StaticThreshold, TokenPartitions, ArnrMaxFrames, ArnrStrength = 3, ArnrType = 3, CqLevel = 10, MaxIntraBitratePct, ScreenContentMode;
        public VpxTuning Tuning;
    }

    private readonly VpxConfig _config;
    private readonly Vp8Encoder _encoder;
    private ExtraConfig _extra = new();
    private Vp8EncoderConfig _encoderConfig;
    private readonly long _ticksNum, _ticksDen;
    private long? _ptsOffset;
    private int _fixedKeyCounter;
    private readonly byte[] _buffer;

    /// <summary>vp8e_init.</summary>
    public Vp8Codec(VpxConfig config)
    {
        _config = config;
        if (Validate(config, _extra, false) is { } error) throw Invalid(error);
        long num = (long)config.TimeBase.Num * Vp8Encoder.TicksPerSecond, den = config.TimeBase.Den, gcd = (long)System.Numerics.BigInteger.GreatestCommonDivisor(num, den);
        (_ticksNum, _ticksDen) = (num / gcd, den / gcd);
        _buffer = new byte[Math.Max(config.Width * config.Height * 3 / 2 * 2, 32768)];
        _encoderConfig = CreateConfig();
        _encoder = new Vp8Encoder(_encoderConfig.Clone());
    }

    public override int LastQuantizer => Vp8Encoder.ReverseTrans(_encoder.Quantizer);

    /// <summary>validate_config.</summary>
    private static string? Validate(VpxConfig c, in ExtraConfig x, bool final)
    {
        static string? Range(string name, long v, long min, long max) => v < min || v > max ? $"{name} out of range [{min}..{max}]" : null;
        static string? Most(string name, long v, long max) => v < 0 || v > max ? $"{name} out of range [..{max}]" : null;
        string? error = Range("cfg->g_w", c.Width, 1, 16383) ?? Range("cfg->g_h", c.Height, 1, 16383)
            ?? Range("g_timebase.den", c.TimeBase.Den, 1, 1000000000) ?? Range("g_timebase.num", c.TimeBase.Num, 1, 1000000000) ?? Most("g_profile", c.Profile, 3)
            ?? Most("rc_max_quantizer", c.MaxQuantizer, 63) ?? (c.MinQuantizer > c.MaxQuantizer ? "rc_min_quantizer out of range [..cfg->rc_max_quantizer]" : null)
            ?? Most("g_threads", c.Threads, 64) ?? Most("g_lag_in_frames", c.LagInFrames, MaxLag)
            ?? Most("rc_undershoot_pct", c.UndershootPct, 100) ?? Most("rc_overshoot_pct", c.OvershootPct, 100) ?? Most("rc_2pass_vbr_bias_pct", c.VbrBiasPct, 100)
            ?? Most("rc_dropframe_thresh", c.DropFrameThreshold, 100);
        if (error != null) return error;
        if (c.KeyMinDistance != c.KeyMaxDistance && c.KeyMinDistance > 0) return "kf_min_dist not supported in auto mode, use 0 or kf_max_dist instead.";
        if (x.AutoAltRef is not (0 or 1)) return "enable_auto_alt_ref expected boolean";
        error = Range("cpu_used", x.CpuUsed, -16, 16) ?? Most("noise_sensitivity", x.NoiseSensitivity, 6) ?? Range("token_partitions", x.TokenPartitions, 0, 3) ?? Most("Sharpness", x.Sharpness, 7)
            ?? Range("arnr_max_frames", x.ArnrMaxFrames, 0, 15) ?? Most("arnr_strength", x.ArnrStrength, 6) ?? Range("arnr_type", x.ArnrType, 1, 3) ?? Range("cq_level", x.CqLevel, 0, 63)
            ?? Most("screen_content_mode", x.ScreenContentMode, 2);
        if (error != null) return error;
        if (final && c.RcMode is RateControlMode.Cq or RateControlMode.Q && (x.CqLevel < c.MinQuantizer || x.CqLevel > c.MaxQuantizer)) return "cq_level out of range [cfg->rc_min_quantizer..cfg->rc_max_quantizer]";
        if (c.Pass == 2)
        {
            if (c.Statistics is not { } s) return "rc_twopass_stats_in.buf not set.";
            if (s.Length % Vp8FirstPassStats.Size != 0) return "rc_twopass_stats_in.sz indicates truncated packet.";
            int packets = s.Length / Vp8FirstPassStats.Size;
            if (packets < 2) return packets == 0 ? "rc_twopass_stats_in.buf not set." : "rc_twopass_stats_in requires at least two packets.";
            if ((int)(Vp8FirstPassStats.Read(s.AsSpan((packets - 1) * Vp8FirstPassStats.Size)).Count + 0.5) != packets - 1) return "rc_twopass_stats_in missing EOS stats packet";
        }
        if (Range("ts_number_layers", c.TsNumberLayers, 1, 5) is { } layers) return layers;
        if (c.TsNumberLayers == 1) return null;
        if (Most("ts_periodicity", c.TsPeriodicity, 16) is { } periodicity) return periodicity;
        for (int i = 1; i < c.TsNumberLayers; i++)
            if (c.TsTargetBitrate[i] <= c.TsTargetBitrate[i - 1] && c.TargetBitrate > 0) return "ts_target_bitrate entries are not strictly increasing";
        if (c.TsRateDecimator[c.TsNumberLayers - 1] != 1) return "ts_rate_decimator[cfg->ts_number_layers - 1] out of range [1..1]";
        for (int i = c.TsNumberLayers - 2; i > 0; i--)
            if (c.TsRateDecimator[i - 1] != 2 * c.TsRateDecimator[i]) return "ts_rate_decimator factors are not powers of 2";
        return c.TsLayerId[0] > c.TsNumberLayers - 1 ? "ts_layer_id[i] out of range [..cfg->ts_number_layers - 1]" : null;
    }

    /// <summary>set_vp8e_config.</summary>
    private Vp8EncoderConfig CreateConfig()
    {
        var c = _config;
        ref readonly var x = ref _extra;
        var o = new Vp8EncoderConfig
        {
            Threads = c.Threads, Version = c.Profile, Width = c.Width, Height = c.Height, TimeBase = c.TimeBase, ErrorResilient = c.ErrorResilient,
            Mode = c.Pass switch { 0 => Vp8Mode.BestQuality, 1 => Vp8Mode.FirstPass, _ => Vp8Mode.SecondPassBest },
            AllowLag = c.Pass == 2 && c.LagInFrames > 0, LagInFrames = c.Pass == 2 ? c.LagInFrames : 0, AllowDropFrames = c.DropFrameThreshold > 0, DropFramesWaterMark = c.DropFrameThreshold,
            RcMode = c.RcMode, TargetBandwidth = (uint)Math.Min(c.TargetBitrate, 1000000), MaxIntraBitratePct = (uint)x.MaxIntraBitratePct,
            BestAllowedQ = c.MinQuantizer, WorstAllowedQ = c.MaxQuantizer, CqLevel = x.CqLevel, UnderShootPct = c.UndershootPct, OverShootPct = c.OvershootPct,
            MaximumBufferSizeMs = c.BufferSize, StartingBufferLevelMs = c.BufferInitial, OptimalBufferLevelMs = c.BufferOptimal,
            MaximumBufferSize = c.BufferSize, StartingBufferLevel = c.BufferInitial, OptimalBufferLevel = c.BufferOptimal,
            TwoPassVbrBias = c.VbrBiasPct, TwoPassVbrMinSection = c.VbrMinSectionPct, TwoPassVbrMaxSection = c.VbrMaxSectionPct,
            AutoKey = c.KeyMinDistance != c.KeyMaxDistance, KeyFreq = c.KeyMaxDistance, NumberOfLayers = c.TsNumberLayers, Periodicity = c.TsPeriodicity,
            CpuUsed = c.Pass == 1 ? Math.Max(4, x.CpuUsed) : x.CpuUsed, EncodeBreakout = (uint)x.StaticThreshold, PlayAlternate = x.AutoAltRef != 0, NoiseSensitivity = x.NoiseSensitivity,
            Sharpness = x.Sharpness, TokenPartitions = x.TokenPartitions, TwoPassStatsIn = c.Statistics, ArnrMaxFrames = x.ArnrMaxFrames, ArnrStrength = x.ArnrStrength, ArnrType = x.ArnrType,
            Tuning = x.Tuning, ScreenContentMode = x.ScreenContentMode,
        };
        if (c.TsNumberLayers > 1)
        {
            c.TsTargetBitrate.CopyTo(o.TargetBitrate, 0);
            c.TsRateDecimator.CopyTo(o.RateDecimator, 0);
            c.TsLayerId.CopyTo(o.LayerId, 0);
        }
        return o;
    }

    public override string? Control(VpxControl id, int value)
    {
        var x = _extra;
        switch (id)
        {
            case VpxControl.CpuUsed: x.CpuUsed = Math.Clamp(value, -16, 16); break;
            case VpxControl.EnableAutoAltRef: x.AutoAltRef = value; break;
            case VpxControl.ArnrMaxFrames: x.ArnrMaxFrames = value; break;
            case VpxControl.ArnrStrength: x.ArnrStrength = value; break;
            case VpxControl.ArnrType: x.ArnrType = value; break;
            case VpxControl.Tuning: x.Tuning = (VpxTuning)value; break;
            case VpxControl.Sharpness: x.Sharpness = value; break;
            case VpxControl.NoiseSensitivity: x.NoiseSensitivity = value; break;
            case VpxControl.TokenPartitions: x.TokenPartitions = value; break;
            case VpxControl.StaticThreshold: x.StaticThreshold = value; break;
            case VpxControl.CqLevel: x.CqLevel = value; break;
            case VpxControl.MaxIntraBitratePct: x.MaxIntraBitratePct = value; break;
            case VpxControl.ScreenContentMode: x.ScreenContentMode = value; break;
            default: return "Unsupported control";
        }
        if (Validate(_config, x, false) is { } error) return error;
        _extra = x;
        _encoder.ChangeConfig((_encoderConfig = CreateConfig()).Clone());
        return null;
    }

    public override void SetTemporalLayer(int layer)
    {
        if (layer < 0 || layer >= _config.TsNumberLayers) throw SharpFFException.InvalidArgument($"Failed to set VP8E_SET_TEMPORAL_LAYER_ID codec control: no temporal layer {layer}");
        _encoder.TemporalLayerId = layer;
    }

    public override bool SetRoiMap(ReadOnlySpan<byte> map, int rows, int cols, ReadOnlySpan<int> deltaQ) => _encoder.SetRoiMap(map, rows, cols, deltaQ);

    /// <summary>pick_quickcompress_mode.</summary>
    private void ChooseMode(long duration, int deadline)
    {
        var mode = Vp8Mode.BestQuality;
        if (deadline != 0) mode = (ulong)deadline > (ulong)duration * (ulong)_ticksNum / ((ulong)_ticksDen * (Vp8Encoder.TicksPerSecond / 1000000)) ? Vp8Mode.GoodQuality : Vp8Mode.Realtime;
        if (deadline == DeadlineRealtime) mode = Vp8Mode.Realtime;
        else if (_config.Pass == 1) mode = Vp8Mode.FirstPass;
        else if (_config.Pass == 2) mode = mode == Vp8Mode.BestQuality ? Vp8Mode.SecondPassBest : Vp8Mode.SecondPass;
        if (_encoderConfig.Mode == mode) return;
        _encoderConfig.Mode = mode;
        _encoder.ChangeConfig(_encoderConfig.Clone());
    }

    /// <summary>set_reference_and_update.</summary>
    private void ApplyFlags(int flags)
    {
        const int force = VpxFlags.ForceGolden | VpxFlags.ForceAltRef, noUpdate = VpxFlags.NoUpdateLast | VpxFlags.NoUpdateGolden | VpxFlags.NoUpdateAltRef;
        if ((flags & VpxFlags.NoUpdateGolden) != 0 && (flags & VpxFlags.ForceGolden) != 0 || (flags & VpxFlags.NoUpdateAltRef) != 0 && (flags & VpxFlags.ForceAltRef) != 0)
            throw new SharpFFException(ErrorCode.InvalidData, "Error encoding frame: Conflicting flags.");
        int reference = 7, update = 7;
        if ((flags & VpxFlags.NoRefLast) != 0) reference ^= Vp8Const.LastFlag;
        if ((flags & VpxFlags.NoRefGolden) != 0) reference ^= Vp8Const.GoldFlag;
        if ((flags & VpxFlags.NoRefAltRef) != 0) reference ^= Vp8Const.AltFlag;
        if (reference != 7) _encoder.UseAsReference(reference);
        if ((flags & VpxFlags.NoUpdateLast) != 0) update ^= Vp8Const.LastFlag;
        if ((flags & VpxFlags.NoUpdateGolden) != 0) update ^= Vp8Const.GoldFlag;
        if ((flags & VpxFlags.NoUpdateAltRef) != 0) update ^= Vp8Const.AltFlag;
        if ((flags & (force | noUpdate)) != 0) _encoder.UpdateReference(update);
        if ((flags & VpxFlags.NoUpdateEntropy) != 0) _encoder.KeepEntropy();
    }

    /// <summary>vp8e_encode.</summary>
    public override void Encode(Frame? frame, int firstPlane, long pts, long duration, int flags, int deadline)
    {
        if (_config.TargetBitrate == 0) return;
        if (Validate(_config, _extra, true) is { } error) throw SharpFFException.InvalidArgument($"Error encoding frame: Invalid parameter ({error})");
        ChooseMode(duration, deadline);
        ApplyFlags(flags);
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
            _encoder.ReceiveFrame(frame, firstPlane, pts * _ticksNum / _ticksDen, (pts + duration) * _ticksNum / _ticksDen, (flags & VpxFlags.ForceKeyFrame) != 0 ? Vp8Encoder.FlagKey : 0);
        }
        long round = Math.Max(_ticksNum / 2 - 1, 0);
        // the library stops once half of its buffer is used
        for (int used = 0; used <= _buffer.Length - _buffer.Length / 2;)
        {
            var coded = _encoder.GetCompressedData(_buffer, 0, frame == null);
            if (_config.Pass == 1) _encoder.TakeStatistics(Statistics);
            if (coded is not { } c) break;
            if (c.Size == 0) continue;
            used += c.Size;
            var packet = NewPacket();
            packet.Append(_buffer.AsSpan(0, c.Size));
            packet.Key = (c.Flags & Vp8Encoder.FlagKey) != 0;
            packet.Invisible = !_encoder.ShowFrame;
            packet.Pts = ((packet.Invisible ? _encoder.LastTimeStampSeen : c.Start) * _ticksDen + round) / _ticksNum + _ptsOffset!.Value + (packet.Invisible ? 1 : 0);
            Packets.Enqueue(packet);
        }
    }
}
