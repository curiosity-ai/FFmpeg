// Port of libavcodec/libvpxenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using SharpFF.Codec.MpegEncode;
using SharpFF.Util;

namespace SharpFF.Codec
{
    using LibVpx;

    static partial class Registration
    {
        static partial void RegisterLibVpx()
        {
            CodecRegistry.Add(new EncoderInfo("libvpx", CodecId.Vp8, static (p, t, o) => new LibVpxEncoder(p, t, o), [PixelFormat.Yuv420p, PixelFormat.Yuva420p])
                { ColorRanges = [ColorRange.Mpeg, ColorRange.Jpeg] });
            CodecRegistry.Add(new EncoderInfo("libvpx-vp9", CodecId.Vp9, static (p, t, o) => new LibVpxEncoder(p, t, o),
            [
                PixelFormat.Yuv420p, PixelFormat.Yuva420p, PixelFormat.Yuv422p, PixelFormat.Yuva422p, PixelFormat.Yuv440p, PixelFormat.Yuv444p, PixelFormat.Yuva444p,
                PixelFormat.Yuv420p10le, PixelFormat.Yuva420p10le, PixelFormat.Yuv422p10le, PixelFormat.Yuva422p10le, PixelFormat.Yuv440p10le, PixelFormat.Yuv444p10le, PixelFormat.Yuva444p10le,
                PixelFormat.Yuv420p12le, PixelFormat.Yuv422p12le, PixelFormat.Yuv440p12le, PixelFormat.Yuv444p12le, PixelFormat.Yuva444p12le,
                PixelFormat.Gbrp, PixelFormat.Gbrap, PixelFormat.Gbrp10le, PixelFormat.Gbrap10le, PixelFormat.Gbrp12le, PixelFormat.Gbrap12le,
            ]) { ColorRanges = [ColorRange.Mpeg, ColorRange.Jpeg] });
        }
    }
}

namespace SharpFF.Codec.LibVpx
{
    /// <summary>The encoders "libvpx" (VP8) and "libvpx-vp9": the options of FFmpeg's wrapper around the port of the library.</summary>
    internal sealed class LibVpxEncoder : Encoder
    {
        private const int MaxThreads = 16, DefaultCrf = 32, QpToLambda = 118;
        /// <summary>AV_FRAME_DATA_REGIONS_OF_INTEREST, AV_FRAME_DATA_DYNAMIC_HDR_PLUS and AV_FRAME_DATA_DYNAMIC_HDR_SMPTE_2094_APP5.</summary>
        private const int FrameRegions = 18, FrameHdr10Plus = 17, FrameSmpte2094 = 32;

        private readonly record struct FrameData(long Pts, long Duration, byte[]? Hdr10Plus, byte[]? Smpte2094);

        private readonly OptionReader _options;
        private readonly VpxCodec _codec;
        /// <summary>Codes the transparency as the luma of a second stream.</summary>
        private readonly VpxCodec? _alpha;
        private readonly bool _vp9, _firstPass;
        private readonly int _deadline, _cpuUsed, _aqMode, _dropThreshold, _screenContentMode;
        private readonly Queue<FrameData> _frames = new();
        private bool _roiWarned, _levelReported;
        private string? _statistics;

        // temporal layers
        private readonly VpxConfig _config;
        private int[]? _layerFlags;
        private int _temporalIndex;

        public override string? StatsOut => _statistics;

        public LibVpxEncoder(CodecParameters par, Rational timeBase, CodecOptions options) : base(par, timeBase, options)
        {
            _vp9 = par.CodecId == CodecId.Vp9;
            var reader = _options = new OptionReader(options);
            var flags = reader.CodecFlags();
            _firstPass = (flags & Flag.Pass1) != 0;
            if ((flags & Flag.Psnr) != 0) throw new SharpFFException(ErrorCode.NotImplemented, "libvpx: -flags +psnr is not supported");
            var format = PixelFormats.Get(Par.PixelFormat);
            bool hasAlpha = format.Has(PixFmtFlags.Alpha);
            if (hasAlpha && Par.PixelFormat != PixelFormat.Yuva420p &&
                reader.Int("strict", 0, int.MinValue, int.MaxValue, ("very", 2), ("strict", 1), ("normal", 0), ("unofficial", -1), ("experimental", -2)) > -2)
                throw SharpFFException.InvalidArgument($"Pixel format '{format.Name}' is not widely supported. Use -strict experimental to use it anyway, or use 'yuva420p' pixel format instead.");

            long bitrate = reader.Long("b", 0, 0), maxRate = reader.Long("maxrate", 0, 0, int.MaxValue), minRate = reader.Long("minrate", 0, int.MinValue, int.MaxValue);
            int bufferSize = reader.Int("bufsize", 0), occupancy = reader.Int("rc_init_occupancy", 0);
            if (occupancy == 0) occupancy = (int)(bufferSize * 3L / 4); // encode_preinit
            if (bitrate == 0 && (maxRate != 0 || bufferSize != 0 || occupancy != 0)) throw SharpFFException.InvalidArgument("Rate control parameters set without a bitrate");
            int crf = reader.Int("crf", -1, -1, 63), lossless = _vp9 ? reader.Int("lossless", -1, -1, 1) : -1;
            int gop = reader.Int("g", -1), keyMin = reader.Int("keyint_min", -1), qmin = reader.Int("qmin", -1, -1, 69), qmax = reader.Int("qmax", -1, -1, 1024);
            _dropThreshold = reader.Int("drop-threshold", 0);
            int legacy = reader.Flags("vp8flags", 0, ("error_resilient", 1), ("altref", 2));

            var c = _config = _vp9 ? new() : new()
            {
                LagInFrames = 0, MinQuantizer = 4, UndershootPct = 100, OvershootPct = 100, VbrMaxSectionPct = 400,
            };
            (c.Width, c.Height, c.TimeBase) = (Par.Width, Par.Height, timeBase);
            if (_vp9)
            {
                bool subsampled = format.Log2ChromaW != 0 || format.Log2ChromaH != 0;
                (c.BitDepth, c.SubX, c.SubY) = (format.Comp[0].Depth, format.Log2ChromaW, format.Log2ChromaH);
                c.Profile = (c.BitDepth > 8 ? 2 : 0) + (subsampled && c.SubX == 1 && c.SubY == 1 ? 0 : 1);
            }
            c.Threads = options.TryGetValue("threads", out var threads) && threads is not ("auto" or "0") ? Math.Max(1, int.Parse(threads, CultureInfo.InvariantCulture)) : Environment.ProcessorCount;
            c.Threads = Math.Min(c.Threads, MaxThreads);
            c.LagInFrames = reader.Has("lag-in-frames") ? reader.Int("lag-in-frames", 25, -1) : reader.Int("rc_lookahead", 25, 0, 25);
            c.Pass = _firstPass ? 1 : (flags & Flag.Pass2) != 0 ? 2 : 0;
            if (minRate == maxRate && minRate == bitrate && bitrate != 0) c.RcMode = RateControlMode.Cbr;
            else if (crf >= 0) c.RcMode = bitrate == 0 && _vp9 ? RateControlMode.Q : RateControlMode.Cq;
            if (bitrate != 0) c.TargetBitrate = (bitrate + 500) / 1000;
            else crf = SetDefaults(crf, lossless, ref bitrate);
            if (lossless == 1) c.MinQuantizer = c.MaxQuantizer = 0;
            else
            {
                if (qmin >= 0) c.MinQuantizer = qmin;
                if (qmax >= 0) c.MaxQuantizer = qmax;
            }
            if (c.RcMode is RateControlMode.Cq or RateControlMode.Q && (crf < c.MinQuantizer || crf > c.MaxQuantizer))
                throw SharpFFException.InvalidArgument($"CQ level {crf} must be between minimum and maximum quantizer value ({c.MinQuantizer}-{c.MaxQuantizer})");
            c.DropFrameThreshold = _dropThreshold;
            c.VbrBiasPct = (int)Math.Round((float)reader.Flt("qcomp", 0.5) * 100, MidpointRounding.ToEven);
            if (bitrate != 0) c.VbrMinSectionPct = (int)(minRate * 100 / bitrate);
            if (maxRate != 0) c.VbrMaxSectionPct = (int)(maxRate * 100 / bitrate);
            if (_vp9 && reader.Int("corpus-complexity", -1, -1, 10000) is >= 0 and var corpus) c.VbrCorpusComplexity = corpus;
            if (bufferSize != 0) c.BufferSize = bufferSize * 1000L / bitrate;
            if (occupancy != 0) c.BufferInitial = occupancy * 1000L / bitrate;
            c.BufferOptimal = c.BufferSize * 5 / 6;
            if (reader.Int("undershoot-pct", -1, -1, 100) is >= 0 and var under) c.UndershootPct = under;
            if (reader.Int("overshoot-pct", -1, -1, 1000) is >= 0 and var over) c.OvershootPct = over;
            if (keyMin >= 0 && keyMin == gop) c.KeyMinDistance = keyMin;
            if (gop >= 0) c.KeyMaxDistance = gop;
            if (c.Pass == 1) c.LagInFrames = 0;
            else if (c.Pass == 2)
            {
                if (reader.Str("stats_in") is not { } text) throw new SharpFFException(ErrorCode.InvalidData, "No stats file for second pass");
                try { c.Statistics = Convert.FromBase64String(text.Trim()); }
                catch (FormatException) { throw new SharpFFException(ErrorCode.InvalidData, "Stat buffer decode failed"); }
            }
            if (reader.Int("profile", -99) is not -99 and var profile) c.Profile = profile;
            // both values mean the same: FFmpeg passes a truth value to the library, which has a second mode for "partitions"
            c.ErrorResilient = reader.Flags("error-resilient", 0, ("default", 1), ("partitions", 2)) != 0 || (legacy & 1) != 0 ? 1 : 0;
            ReadTemporalLayers(reader.Str("ts-parameters"));
            if (hasAlpha && c.TsNumberLayers > 1) throw new SharpFFException(ErrorCode.NotImplemented, "libvpx: temporal layers with transparency are not supported");

            _codec = Open(c);
            if (hasAlpha)
            {
                var a = c.Clone();
                (a.Profile, a.SubX, a.SubY) = (c.BitDepth > 8 ? 2 : 0, 1, 1);
                _alpha = Open(a);
            }

            _cpuUsed = reader.Has("cpu-used") ? reader.Int("cpu-used", 1, _vp9 ? -8 : -16, _vp9 ? 8 : 16) : reader.Int("speed", 1, -16, 16);
            Set(VpxControl.CpuUsed, _cpuUsed);
            int altRef = reader.Int("auto-alt-ref", -1, -1, _vp9 ? 6 : 2);
            if ((legacy & 2) != 0) altRef = 1;
            if (altRef >= 0) Set(VpxControl.EnableAutoAltRef, _vp9 ? altRef : Math.Min(altRef, 1));
            Set(VpxControl.ArnrMaxFrames, reader.Has("arnr-maxframes") ? reader.Int("arnr-maxframes", 0, -1) : reader.Int("arnr_max_frames", 0, 0, 15), optional: true);
            Set(VpxControl.ArnrStrength, reader.Has("arnr-strength") ? reader.Int("arnr-strength", 3, -1) : reader.Int("arnr_strength", 3, 0, 6), optional: true);
            Set(VpxControl.ArnrType, reader.Has("arnr-type") ? reader.Int("arnr-type", 3, -1, int.MaxValue, ("backward", 1), ("forward", 2), ("centered", 3)) : reader.Int("arnr_type", 3, 1, 3), optional: true);
            Set(VpxControl.Tuning, reader.Int("tune", -1, -1, int.MaxValue, ("psnr", 0), ("ssim", 1)), optional: true);
            if (altRef != 0 && hasAlpha && !_vp9) throw SharpFFException.InvalidArgument("Transparency encoding with auto_alt_ref does not work");
            Set(VpxControl.Sharpness, reader.Int("sharpness", -1, -1, 7), optional: true);
            if (!_vp9)
            {
                Set(VpxControl.NoiseSensitivity, reader.Int("noise-sensitivity", 0, 0, 4));
                Set(VpxControl.TokenPartitions, int.Log2(Math.Max(1, reader.Int("slices", 0, 0))));
            }
            Set(VpxControl.StaticThreshold, reader.Int("static-thresh", 0, 0));
            Set(VpxControl.CqLevel, crf, optional: true);
            Set(VpxControl.MaxIntraBitratePct, reader.Int("max-intra-rate", -1, -1), optional: true);
            _aqMode = -1;
            _screenContentMode = -1;
            if (_vp9)
            {
                Set(VpxControl.Lossless, lossless, optional: true);
                Set(VpxControl.TileColumns, reader.Int("tile-columns", -1, -1, 6), optional: true);
                Set(VpxControl.TileRows, reader.Int("tile-rows", -1, -1, 2), optional: true);
                Set(VpxControl.FrameParallelDecoding, Tristate("frame-parallel"), optional: true);
                Set(VpxControl.AqMode, _aqMode = reader.Int("aq-mode", -1, -1, 4, ("none", 0), ("variance", 1), ("complexity", 2), ("cyclic", 3), ("equator360", 4)), optional: true);
                SetColours();
                float level = reader.Flt("level", -1, -1, 6.2);
                Set(VpxControl.TargetLevel, level < 0 ? 255 : (int)Math.Round(level * 10, MidpointRounding.ToEven));
                _levelReported = level < 0 || _firstPass;
                Set(VpxControl.RowMt, Tristate("row-mt"), optional: true);
                Set(VpxControl.TuneContent, reader.Int("tune-content", -1, -1, 2, ("default", 0), ("screen", 1), ("film", 2)), optional: true);
                Set(VpxControl.Tpl, Tristate("enable-tpl"), optional: true);
                Set(VpxControl.MinGfInterval, reader.Int("min-gf-interval", -1, -1), optional: true);
            }
            else
            {
                _screenContentMode = reader.Int("screen-content-mode", -1, -1, 2);
                if (_screenContentMode == 2 && hasAlpha) throw SharpFFException.InvalidArgument("Transparency encoding with screen mode with aggressive rate control not supported");
                Set(VpxControl.ScreenContentMode, _screenContentMode, optional: true);
            }
            _deadline = reader.Int(reader.Has("deadline") ? "deadline" : "quality", VpxCodec.DeadlineGood, int.MinValue, int.MaxValue,
                ("best", VpxCodec.DeadlineBest), ("good", VpxCodec.DeadlineGood), ("realtime", VpxCodec.DeadlineRealtime));

            Par.BitRate = bitrate;
            var cpb = new byte[40];
            if (c.RcMode == RateControlMode.Cbr || c.Pass != 0)
            {
                BinaryPrimitives.WriteInt64LittleEndian(cpb, maxRate);
                BinaryPrimitives.WriteInt64LittleEndian(cpb.AsSpan(8), minRate);
                BinaryPrimitives.WriteInt64LittleEndian(cpb.AsSpan(16), bitrate);
            }
            BinaryPrimitives.WriteInt64LittleEndian(cpb.AsSpan(24), bufferSize);
            BinaryPrimitives.WriteUInt64LittleEndian(cpb.AsSpan(32), ulong.MaxValue);
            Par.SideData.RemoveAll(static d => d.Type == PacketSideDataType.CpbProperties);
            Par.SideData.Add(new(PacketSideDataType.CpbProperties, cpb));
        }

        /// <summary>set_vp8_defaults and set_vp9_defaults: what happens without a bitrate. Returns the crf.</summary>
        private int SetDefaults(int crf, int lossless, ref long bitrate)
        {
            var c = _config;
            if (_vp9)
            {
                if (c.RcMode == RateControlMode.Q || lossless >= 0) return crf;
                c.RcMode = RateControlMode.Q;
                Log.Warn($"Neither bitrate nor constrained quality specified, using default CRF of {DefaultCrf}");
                return DefaultCrf;
            }
            bitrate = c.TargetBitrate * 1000;
            if (c.RcMode == RateControlMode.Cq)
            {
                Log.Warn($"Bitrate not specified for constrained quality mode, using default of {c.TargetBitrate}kbit/sec");
                return crf;
            }
            c.RcMode = RateControlMode.Cq;
            Log.Warn($"Neither bitrate nor constrained quality specified, using default CRF of {DefaultCrf} and bitrate of {c.TargetBitrate}kbit/sec");
            return DefaultCrf;
        }

        private VpxCodec Open(VpxConfig config) => _vp9 ? new Vp9Codec(config) : new Vp8Codec(config);

        private int Tristate(string name) => _options.Str(name) is null or "auto" ? -1 : _options.Bool(name) ? 1 : 0;

        /// <summary>codecctl_int: a value that the library refuses is reported and left out. Optional ones are set from 0 on.</summary>
        private void Set(VpxControl id, int value, bool optional = false)
        {
            if (optional && value < 0) return;
            string? error = _codec.Control(id, value);
            if (error == null && _alpha != null && id != VpxControl.ColorSpace) error = _alpha.Control(id, value);
            if (error != null) Log.Warn($"Failed to set {id} codec control: {error}");
        }

        /// <summary>set_colorspace and set_color_range.</summary>
        private void SetColours()
        {
            bool rgb = PixelFormats.Get(Par.PixelFormat).Has(PixFmtFlags.Rgb) || Par.ColorSpace == 0 && _config is { SubX: 0, SubY: 0 };
            if (!rgb && Par.ColorSpace == 0) throw SharpFFException.InvalidArgument($"RGB colorspace is not compatible with pixel format {PixelFormats.Get(Par.PixelFormat).Name}.");
            int space = rgb ? Vp9EncoderConfig.ColorSpaceSrgb : Par.ColorSpace switch { 1 => 2, 2 => 0, 3 => 6, 5 => 1, 6 => 3, 7 => 4, 9 => 5, _ => -1 };
            if (space < 0) Log.Warn($"Unsupported colorspace ({Par.ColorSpace})");
            Set(VpxControl.ColorSpace, space, optional: true);
            Set(VpxControl.ColorRange, Par.ColorRange == ColorRange.Jpeg ? 1 : 0);
        }

        // --- temporal layers ---

        /// <summary>vpx_ts_param_parse: key=value pairs separated by colons.</summary>
        private void ReadTemporalLayers(string? text)
        {
            if (text == null) return;
            var c = _config;
            foreach (var pair in text.Split(':', StringSplitOptions.RemoveEmptyEntries))
            {
                int split = pair.IndexOf('=');
                if (split < 0) throw SharpFFException.InvalidArgument($"Unable to parse \"{text}\" as ts-parameters");
                string key = pair[..split], value = pair[(split + 1)..];
                if (value.Length == 0)
                {
                    Log.Warn($"Error parsing option '{key} = {value}'.");
                    continue;
                }
                int mode = 0;
                switch (key)
                {
                    case "ts_number_layers": c.TsNumberLayers = ParseNumber(value); break;
                    case "ts_target_bitrate": ParseNumbers(value, _vp9 ? c.LayerTargetBitrate.AsSpan(0, 5) : c.TsTargetBitrate); break;
                    case "ts_rate_decimator": ParseNumbers(value, c.TsRateDecimator); break;
                    case "ts_periodicity": c.TsPeriodicity = ParseNumber(value); break;
                    case "ts_layer_id": ParseNumbers(value, c.TsLayerId); break;
                    case "ts_layering_mode": mode = ParseNumber(value); break;
                }
                c.TemporalLayeringMode = Vp9Svc.Bypass;
                if (mode != 0) SetLayerPattern(mode);
            }
        }

        /// <summary>strtoul.</summary>
        private static int ParseNumber(ReadOnlySpan<char> s)
        {
            s = s.TrimStart();
            int end = s.StartsWith('+') || s.StartsWith('-') ? 1 : 0;
            while (end < s.Length && char.IsAsciiDigit(s[end])) end++;
            return long.TryParse(s[..end], CultureInfo.InvariantCulture, out long v) ? (int)v : 0;
        }

        private static void ParseNumbers(string s, Span<int> to)
        {
            int i = 0;
            foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries))
                if (i < to.Length) to[i++] = ParseNumber(part);
        }

        /// <summary>set_temporal_layer_pattern.</summary>
        private void SetLayerPattern(int mode)
        {
            const int noOther = VpxFlags.NoRefGolden | VpxFlags.NoRefAltRef, noUpdateOther = VpxFlags.NoUpdateGolden | VpxFlags.NoUpdateAltRef;
            var c = _config;
            _layerFlags = new int[16];
            if (mode is < 2 or > 4) return;
            if (mode == 2)
            {
                (c.TsPeriodicity, c.TsNumberLayers) = (2, 2);
                (c.TsRateDecimator[0], c.TsRateDecimator[1]) = (2, 1);
                (c.TsLayerId[0], c.TsLayerId[1]) = (0, 1);
                _layerFlags[0] = noOther | noUpdateOther;
                _layerFlags[1] = noOther | noUpdateOther | VpxFlags.NoUpdateLast;
                return;
            }
            (c.TsPeriodicity, c.TsNumberLayers) = (4, 3);
            (c.TsRateDecimator[0], c.TsRateDecimator[1], c.TsRateDecimator[2]) = (4, 2, 1);
            (c.TsLayerId[0], c.TsLayerId[1], c.TsLayerId[2], c.TsLayerId[3]) = (0, 2, 1, 2);
            _layerFlags[0] = noOther | noUpdateOther;
            _layerFlags[1] = noOther | VpxFlags.NoUpdateLast | VpxFlags.NoUpdateGolden | (mode == 3 ? VpxFlags.NoUpdateAltRef : 0);
            _layerFlags[2] = noOther | VpxFlags.NoUpdateLast | VpxFlags.NoUpdateAltRef;
            _layerFlags[3] = VpxFlags.NoRefLast | VpxFlags.NoUpdateLast | noUpdateOther | (mode == 3 ? VpxFlags.NoRefAltRef : 0);
        }

        /// <summary>vpx_parse_ref_frame_config: which references a frame uses and replaces.</summary>
        private void ReadReferences(string text)
        {
            if (!_vp9)
            {
                Log.Warn("Ignoring ref-frame-config for a non-VP9 codec");
                return;
            }
            var svc = ((Vp9Codec)_codec).UseReferenceConfig();
            foreach (var pair in text.Split(':'))
            {
                int split = pair.IndexOf('=');
                if (split <= 0 || split == pair.Length - 1) throw SharpFFException.InvalidArgument($"Error parsing ref_frame_config option {text}.");
                int value = ParseNumber(pair.AsSpan(split + 1));
                switch (pair[..split])
                {
                    case "rfc_update_buffer_slot": svc.UpdateBufferSlot = value; break;
                    case "rfc_lst_fb_idx": svc.LastIdx = value; break;
                    case "rfc_gld_fb_idx": svc.GoldenIdx = value; break;
                    case "rfc_alt_fb_idx": svc.AltRefIdx = value; break;
                    case "rfc_reference_last": svc.ReferenceLast = value != 0; break;
                    case "rfc_reference_golden": svc.ReferenceGolden = value != 0; break;
                    case "rfc_reference_alt_ref": svc.ReferenceAltRef = value != 0; break;
                    case "rfc_reference_duration": svc.Duration = value; break;
                }
            }
        }

        // --- regions of interest ---

        /// <summary>vp8_encode_set_roi and vp9_encode_set_roi.</summary>
        private void SetRegions(ReadOnlySpan<byte> regions)
        {
            if (_vp9 && !_roiWarned && (_aqMode > 0 || _cpuUsed < 5 || _deadline != VpxCodec.DeadlineRealtime))
            {
                // C leaves the first frame alone and then goes on nevertheless
                _roiWarned = true;
                Log.Warn("ROI is only enabled when aq_mode is 0, cpu_used >= 5 and deadline is REALTIME, so skipping ROI.");
                return;
            }
            const int maxDelta = 63;
            int block = _vp9 ? 8 : 16, segments = _vp9 ? 8 : 4, size = regions.Length < 4 ? 0 : BinaryPrimitives.ReadInt32LittleEndian(regions);
            if (size == 0 || regions.Length % size != 0)
            {
                Log.Warn("Invalid AVRegionOfInterest.self_size.");
                return;
            }
            Span<int> mapping = stackalloc int[2 * maxDelta + 1], deltaQ = stackalloc int[8];
            mapping.Clear();
            deltaQ.Clear();
            mapping[maxDelta] = 1;
            int segment = 1, count = regions.Length / size;
            for (int i = 0; i < count; i++)
            {
                var r = regions.Slice(i * size, size);
                if (BinaryPrimitives.ReadInt32LittleEndian(r[24..]) == 0)
                {
                    Log.Warn("AVRegionOfInterest.qoffset.den must not be zero.");
                    return;
                }
                int delta = Delta(r);
                if (mapping[delta + maxDelta] != 0) continue;
                if (segment == segments)
                {
                    Log.Warn($"ROI only supports {segments} segments (and segment 0 is reserved for non-ROIs), skipping the left ones.");
                    break;
                }
                mapping[delta + maxDelta] = segment + 1;
                deltaQ[segment++] = delta;
            }
            int rows = (Par.Height + block - 1) / block, cols = (Par.Width + block - 1) / block;
            if (_roiMap.Length != rows * cols) _roiMap = new byte[rows * cols];
            Array.Clear(_roiMap);
            for (int i = count - 1; i >= 0; i--)
            {
                var r = regions.Slice(i * size, size);
                int value = mapping[Delta(r) + maxDelta];
                if (value == 0) continue;
                int top = Math.Clamp(Field(r, 1) / block, 0, rows), bottom = Math.Clamp((Field(r, 2) + block - 1) / block, 0, rows);
                int left = Math.Clamp(Field(r, 3) / block, 0, cols), right = Math.Clamp((Field(r, 4) + block - 1) / block, 0, cols);
                for (int y = top; y < bottom && left < right; y++) _roiMap.AsSpan(y * cols + left, right - left).Fill((byte)(value - 1));
            }
            if (!_codec.SetRoiMap(_roiMap, rows, cols, deltaQ[..segments])) Log.Warn("Failed to set the ROI map codec control.");

            static int Field(ReadOnlySpan<byte> r, int i) => BinaryPrimitives.ReadInt32LittleEndian(r[(4 * i)..]);
            static int Delta(ReadOnlySpan<byte> r) => Math.Clamp((int)(Field(r, 5) * 1.0f / Field(r, 6) * maxDelta), -maxDelta, maxDelta);
        }

        private byte[] _roiMap = [];

        // --- frames ---

        protected override void Encode(Frame frame)
        {
            int flags = frame.PictureType == PictureType.I ? VpxFlags.ForceKeyFrame : 0, layer = -1;
            if (frame.Metadata is { } metadata)
            {
                if (metadata.TryGetValue("vp8-flags", out var text)) flags |= ParseNumber(text);
                if (metadata.TryGetValue("temporal_id", out text)) layer = ParseNumber(text);
                if (metadata.TryGetValue("ref-frame-config", out text)) ReadReferences(text);
            }
            byte[]? hdr10Plus = null, smpte2094 = null;
            if (frame.SideData is { } sideData)
            {
                foreach (var s in sideData)
                {
                    if (s.Type == FrameRegions) SetRegions(s.Data);
                    else if (s.Type == FrameHdr10Plus && _vp9 && _config.BitDepth > 8 && Par.ColorTransfer == 16) hdr10Plus = s.Data;
                    else if (s.Type == FrameSmpte2094) smpte2094 = s.Data;
                }
            }
            if (!_firstPass) _frames.Enqueue(new(frame.Pts, frame.Duration, hdr10Plus, smpte2094));
            Encode(frame, flags, layer);
        }

        /// <summary>vpx_encode; returns whether it made a packet.</summary>
        private bool Encode(Frame? frame, int flags, int layer)
        {
            if (_config.TsNumberLayers > 1 && _layerFlags != null)
            {
                flags &= VpxFlags.ForceKeyFrame;
                if (flags != 0) _temporalIndex = 0;
                flags |= _layerFlags[_temporalIndex];
                layer = _config.TsLayerId[_temporalIndex];
            }
            if (layer >= 0) _codec.SetTemporalLayer(layer);
            long pts = frame?.Pts ?? 0, duration = frame?.Duration ?? 0;
            if (duration == 0) duration = Par.FrameRate is { Num: > 0, Den: > 0 } rate ? MathUtil.RescaleQ(1, new(rate.Den, rate.Num), TimeBase) : 1;
            _codec.Encode(frame, 0, pts, duration, flags, _deadline);
            _alpha?.Encode(frame, 3, pts, duration, flags, _deadline);
            bool coded = _codec.Packets.Count != 0 && _alpha is not { Packets.Count: 0 };
            if (coded) Store();
            if ((frame != null || !_firstPass) && _config.TsNumberLayers > 1 && _layerFlags != null) _temporalIndex = (_temporalIndex + 1) % Math.Max(1, _config.TsPeriodicity);
            return coded;
        }

        /// <summary>storeframe.</summary>
        private void Store()
        {
            var source = _codec.Packets.Dequeue();
            var packet = NewPacket();
            packet.CopyFrom(source.Data.AsSpan(0, source.Size));
            packet.Pts = packet.Dts = source.Pts;
            packet.Duration = 0;
            packet.Flags = source.Key ? PacketFlags.Key : PacketFlags.None;
            _codec.Recycle(source);
            var quality = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(quality, _codec.LastQuantizer * QpToLambda);
            quality[4] = (byte)(source.Key ? PictureType.I : PictureType.P);
            packet.SetSideData(PacketSideDataType.QualityStats, quality);
            if (_alpha != null)
            {
                var alpha = _alpha.Packets.Dequeue();
                var data = new byte[8 + alpha.Size];
                BinaryPrimitives.WriteInt64BigEndian(data, 1);
                alpha.Data.AsSpan(0, alpha.Size).CopyTo(data.AsSpan(8));
                packet.SetSideData(PacketSideDataType.MatroskaBlockadditional, data);
                _alpha.Recycle(alpha);
            }
            while (_frames.TryDequeue(out var f))
            {
                if (f.Pts != packet.Pts)
                {
                    if (_dropThreshold > 0 || _screenContentMode == 2) continue;
                    Log.Warn($"Mismatching timestamps: libvpx {packet.Pts} queued {f.Pts}; this is a bug, please report it");
                    break;
                }
                packet.Duration = f.Duration;
                if (f.Hdr10Plus != null) packet.SetSideData(PacketSideDataType.DynamicHdr10Plus, f.Hdr10Plus);
                if (f.Smpte2094 != null) packet.SetSideData(PacketSideDataType.DynamicHdrSmpte2094App5, f.Smpte2094);
                break;
            }
            Output(packet);
        }

        protected override void Drain()
        {
            while (Encode(null, 0, -1)) { }
            if (_firstPass) _statistics = Convert.ToBase64String(_codec.Statistics.GetBuffer().AsSpan(0, (int)_codec.Statistics.Length));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_levelReported && _codec is Vp9Codec vp9)
            {
                _levelReported = true;
                Log.Write(LogLevel.Info, string.Create(CultureInfo.InvariantCulture, $"Encoded level {vp9.Level * 0.1:F1}"));
            }
            base.Dispose(disposing);
        }
    }
}
