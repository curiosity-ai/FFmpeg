// Port of the output stream parts of fftools/ffmpeg_mux_init.c, ffmpeg_enc.c and ffmpeg_mux.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Filter;
using SharpFF.Format;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>OutputStream, MuxStream and EncoderPriv: a stream copy, or an encoder fed by a filter graph.</summary>
internal sealed class OutputStream : IFrameTarget, IDisposable
{
    public readonly OutputFile File;
    public readonly MediaType Type;
    public readonly InputStream? Input;
    /// <summary>Null for a stream copy and for subtitles.</summary>
    public readonly EncoderInfo? EncoderInfo;
    private readonly SubtitleEncoderInfo? _subtitleInfo;
    private SubtitleWriter? _subtitles;
    private readonly Action<Packet> _writeSubtitle = null!;
    public bool Encodes => EncoderInfo is not null || _subtitleInfo is not null;
    /// <summary>The stream as described to the muxer; the muxer's own stream object once its header is written.</summary>
    public MediaStream St;
    public Encoder? Encoder { get; private set; }
    public readonly CodecOptions Options;
    public readonly long MaxFrames = long.MaxValue;
    private readonly bool _copyInitialNonKeyFrames, _copyPriorStart;
    private readonly long _copyStart;
    private readonly string? _filterSpec;
    private readonly uint _tag;
    private readonly int _bitsPerRawSample;
    /// <summary>With -pass: the number of the stream among those of all files.</summary>
    private readonly int _globalIndex = -1;
    /// <summary>-force_key_frames.</summary>
    public ForcedKeyFrames? KeyFrames;
    private readonly Rational _aspect = new(0, 1);
    private FilterRunner? _runner;
    private bool _copyStarted, _encoderDone;
    private readonly Packet _pkt = new(), _filtered = new();

    /// <summary>Complete description, ready for the header.</summary>
    public bool Ready { get; private set; }
    /// <summary>Nothing more is accepted from upstream.</summary>
    public bool Finished { get; set; }
    /// <summary>The muxer has seen the end of this stream.</summary>
    public bool MuxDone { get; set; }
    /// <summary>A packet of this stream reached the file.</summary>
    public bool Written { get; set; }
    public int EncoderQueueIndex = -1, MuxQueueIndex = -1;
    /// <summary>Packets that wait for the header, with their estimated dts; the last one may be null (end of stream).</summary>
    public readonly Queue<(Packet? P, long Dts)> Pending = new();
    public BitstreamFilterChain? Filters { get; private set; }
    private readonly ViewSpecifier _view;

    private string? For(string name) => File.Options.ForStream(name, File.Descriptions, St);

    /// <summary>ost_add.</summary>
    public OutputStream(OutputFile file, MediaType type, InputStream? input, FilterOutput? graph, byte[]? attachment = null, ViewSpecifier view = default)
    {
        (File, Type, Input, _view) = (file, type, input, view);
        if (view.Type != ViewSpecifierType.None && type != MediaType.Video)
            throw SharpFFException.InvalidArgument($"View specifier given for mapping a {type.ToString().ToLowerInvariant()} input stream");
        St = new MediaStream(file.Streams.Count) { TimeBase = new(0, 1) };
        St.Par.CodecType = type;
        if (type == MediaType.Video && input is not null) St.Disposition = input.St.Disposition & Disposition.AttachedPic;
        file.Descriptions.Add(St);
        file.Streams.Add(this);
        var o = file.Options;
        foreach (var id in o.All("streamid"))
            if (id.Value.IndexOf(':') is >= 0 and var c && id.Value[..c] == St.Index.ToString()) St.Id = (int)CScan.Strtol(id.Value.AsSpan(c + 1, Math.Min(id.Value.Length, 15) - c - 1), out _);

        if (type == MediaType.Subtitle) _subtitleInfo = ChooseSubtitleEncoder(); else EncoderInfo = ChooseEncoder();
        if (!Encodes && graph is not null)
            throw SharpFFException.InvalidArgument("Streamcopy requested for output stream fed from a complex filtergraph. Filtering and streamcopy cannot be used together.");
        Options = o.CodecOptions(file.Descriptions, St, EncoderInfo?.Name ?? _subtitleInfo?.Name);
        FixedFrameSize = file.Info.Name == "iamf";
        if (EncoderInfo is not null)
        {
            if (file.Info.GlobalHeader) Options["flags"] = Options.GetValueOrDefault("flags") + "+global_header";
            if (For("passlogfile") is { } log) Options["passlogfile"] = log;
            if (For("pass") is { } given && (ToolOptions.ParseInt(given) & 3) is not 0 and var pass)
            {
                if (EncoderInfo.Id is CodecId.Ffv1 or CodecId.Huffyuv or CodecId.Ffvhuff) throw SharpFFException.NotSupported($"-pass is not implemented for {EncoderInfo.Name}");
                Options["pass"] = pass.ToString();
                _globalIndex = file.FirstStream + St.Index;
                TwoPass.ReadLog(Options, _globalIndex);
                TwoPass.WriteLog(Options, _globalIndex, "");
            }
        }
        if (Encodes) St.Metadata["encoder"] = "Lavc " + (EncoderInfo?.Name ?? _subtitleInfo!.Name);
        if (For("time_base") is { } tb)
        {
            var q = ParseUtils.Ratio(tb.Replace('/', ':'), int.MaxValue);
            St.TimeBase = q.Num > 0 && q.Den > 0 ? q : throw SharpFFException.InvalidArgument($"Invalid time base: {tb}");
        }
        if (For("frames") is { } n) MaxFrames = ToolOptions.ParseLong(n);
        if (type != MediaType.Video && o.All("frames").Any(static x => x.Spec.Length == 0)) Log.Warn("Applying unspecific -frames to non video streams, maybe you meant -vframes ?");
        _filterSpec = For("bsf");
        if (For("tag") is { } tag) _tag = StreamSetup.ParseTag(tag);
        if (For("q") is { } qs && !(double.TryParse(qs, CultureInfo.InvariantCulture, out double quality) && quality < 0)) Options["q"] = qs; // a negative value is the default, no quality scale
        foreach (string name in (ReadOnlySpan<string>)["passlogfile", "intra_matrix", "inter_matrix", "chroma_intra_matrix", "rc_override"])
            if (For(name) is { } v) Options[name] = v;
        if (For("bits_per_raw_sample") is { } bits) _bitsPerRawSample = ToolOptions.ParseInt(bits);
        if (type == MediaType.Video && For("aspect") is { } aspect)
        {
            _aspect = ParseUtils.Ratio(aspect, 255);
            if (_aspect.Num <= 0 || _aspect.Den <= 0) throw SharpFFException.InvalidArgument($"Invalid aspect ratio: {aspect}");
        }
        if (EncoderInfo is not null)
        {
            SetUpFilter(graph);
            return;
        }
        if (attachment is not null)
        {   // has no source
            St.Par.ExtraData = attachment;
            Finished = MuxDone = Ready = true;
            return;
        }
        if (_subtitleInfo is not null)
        {
            _writeSubtitle = p => File.Mux(this, p, FFConst.NoPts);
            SetUpSubtitles(input!, _subtitleInfo);
            return;
        }
        if (For("filter") is { } filter) throw SharpFFException.InvalidArgument($"Filtergraph '{filter}' was specified, but codec copy was selected. Filtering and streamcopy cannot be used together.");
        _copyInitialNonKeyFrames = For("copyinkf") is { } k && k != "0";
        _copyPriorStart = For("copypriorss") is not { } pr || pr != "0";
        _copyStart = file.StartTime == FFConst.NoPts ? 0 : file.StartTime;
        if (input!.File.CopyTs && input.File.StartTime != FFConst.NoPts) _copyStart = Math.Max(_copyStart, input.File.StartTime + input.File.TsOffset);
        SetUpCopy(input);
        input.AddCopy(this);
    }

    /// <summary>choose_encoder: null for a stream copy.</summary>
    private EncoderInfo? ChooseEncoder()
    {
        string? name = For("c");
        if (name == "copy" || Type is not (MediaType.Video or MediaType.Audio)) return null;
        if (name is null)
        {
            var id = File.DefaultCodec(Type);
            if (id == CodecId.None) throw new SharpFFException(ErrorCode.EncoderNotFound, $"Automatic encoder selection failed. Default encoder for format {File.Info.Name} is probably disabled. Please choose an encoder manually.");
            return CodecRegistry.FindEncoder(id) ?? throw new SharpFFException(ErrorCode.EncoderNotFound, $"Automatic encoder selection failed. Default encoder for format {File.Info.Name} (codec {CodecDescriptors.GetName(id)}) is not available. Please choose an encoder manually.");
        }
        var e = CodecRegistry.FindEncoder(name) ?? (CodecDescriptors.FromName(name) is { } d ? CodecRegistry.FindEncoder(d.Id) : null)
            ?? throw new SharpFFException(ErrorCode.EncoderNotFound, $"Unknown encoder '{name}'{CodecRegistry.MissingHint(name)}");
        if (CodecDescriptors.TryGet(e.Id)?.Type is { } type && type != Type) throw SharpFFException.InvalidArgument($"Invalid encoder type '{name}'");
        return e;
    }

    // ----- subtitles -----

    private SubtitleEncoderInfo? ChooseSubtitleEncoder()
    {
        string? name = For("c");
        if (name == "copy") return null;
        if (name is not null) return SubtitleRegistry.FindEncoder(name) ?? throw new SharpFFException(ErrorCode.EncoderNotFound, $"Unknown encoder '{name}'");
        var id = File.DefaultCodec(Type);
        if (id == CodecId.None) throw new SharpFFException(ErrorCode.EncoderNotFound, $"Automatic encoder selection failed. Default encoder for format {File.Info.Name} is probably disabled. Please choose an encoder manually.");
        return SubtitleRegistry.FindEncoder(id) ?? throw new SharpFFException(ErrorCode.EncoderNotFound, $"Automatic encoder selection failed. Default encoder for format {File.Info.Name} (codec {CodecDescriptors.GetName(id)}) is not available. Please choose an encoder manually.");
    }

    /// <summary>new_stream_subtitle and enc_open.</summary>
    private void SetUpSubtitles(InputStream input, SubtitleEncoderInfo enc)
    {
        static CodecProps Kind(CodecId id) => (CodecDescriptors.TryGet(id)?.Props ?? 0) & (CodecProps.TextSub | CodecProps.BitmapSub);
        var par = new CodecParameters { CodecType = MediaType.Subtitle, CodecId = enc.Id, CodecTag = _tag };
        if (For("s") is { } size) (par.Width, par.Height) = ParseUtils.VideoSize(size);
        if (Kind(input.Par.CodecId) is not 0 and var a && Kind(enc.Id) is not 0 and var b && a != b)
            throw SharpFFException.InvalidArgument("Subtitle encoding currently only possible from text to text or bitmap to bitmap");
        byte[] header = input.AddSubtitles(this);
        if (par.Width == 0) (par.Width, par.Height) = (input.Par.Width, input.Par.Height);
        _subtitles = new(enc.Create(par, header, Options), enc.Id, File.StartTime, File.RecordingTime);
        if (St.TimeBase.Num <= 0 || St.TimeBase.Den <= 0) St.TimeBase = Rational.TimeBaseQ;
        if (_tag != 0) _subtitles.Par.CodecTag = _tag;
        Complete(_subtitles.Par);
    }

    public void SendSubtitle(Subtitle s)
    {
        if (!Finished && !_subtitles!.Encode(s, _writeSubtitle, File.Global.ExitOnError)) SendPacketEof();
    }

    // ----- filtering -----

    /// <summary>new_stream_video, new_stream_audio and the creation of the simple graph.</summary>
    private void SetUpFilter(FilterOutput? graph)
    {
        var (enc, o) = (EncoderInfo!, File.Options);
        if (graph is null)
        {
            string resample = o.FilterOptions(static k => k != "flags" && FilterRegistry.IsOption("aresample", k));
            _runner = new(For("filter") ?? (Type == MediaType.Video ? "null" : "anull"), true, resample);
            graph = _runner.Outputs[0];
            if (_runner.Inputs[0].Type != Type || graph.Type != Type) throw SharpFFException.InvalidArgument($"Media type mismatch between the filtergraph and the {Type} stream");
        }
        else if (For("filter") is { } filter)
            throw SharpFFException.InvalidArgument($"Filtergraph '{filter}' was specified through the -vf/-af/-filter option for output stream {File.Index}:{St.Index}, which is fed from a complex filtergraph. -vf/-af/-filter and -filter_complex cannot be used together for the same stream.");
        else _runner = graph.Runner;
        graph.ScaleOptions = o.FilterOptions(KnownOptions.Scaler.Contains);
        (graph.Target, graph.Name) = (this, $"#{File.Index}:{St.Index}");
        (graph.TrimStart, graph.TrimDuration) = (File.StartTime, File.RecordingTime);
        graph.TsOffset = File.StartTime == FFConst.NoPts ? 0 : File.StartTime;
        graph.EncoderTimeBase = For("enc_time_base") ?? "";
        if (graph.EncoderTimeBase is not ("" or "demux" or "filter") && ParseUtils.Ratio(graph.EncoderTimeBase.Replace('/', ':'), int.MaxValue) is { Den: <= 0 } or { Num: < 0 })
            throw SharpFFException.InvalidArgument($"Invalid time base: {graph.EncoderTimeBase}");
        if (Type == MediaType.Audio && File.Options.Flag("shortest") && For("apad") is { } pad) (_padTarget, _pad) = (graph, pad);
        graph.NoConversion = !File.Global.AutoConversion;
        graph.AutoScale = For("autoscale") is not { } a || a != "0";
        if (Type == MediaType.Video) SetUpVideo(graph, enc); else SetUpAudio(graph, enc);
        if (Input is not null) Input.AddFilter(_runner.Inputs[0], _view);
    }

    private FilterOutput? _padTarget;
    private string? _pad;
    /// <summary>-apad has an effect if the file has video too.</summary>
    public void PadAudio() => _padTarget?.Pad = _pad;

    private void SetUpVideo(FilterOutput g, EncoderInfo enc)
    {
        if (For("s") is { } size) (g.Width, g.Height) = ParseUtils.VideoSize(size);
        string? name = For("pix_fmt");
        if (name?.StartsWith('+') == true) (g.NoConversion, name) = (true, name.Length > 1 ? name[1..] : null);
        if (name is not null)
        {
            var fmt = PixelFormats.FromName(name);
            if (fmt == PixelFormat.None) throw SharpFFException.InvalidArgument($"Unknown pixel format requested: {name}.");
            if (enc.PixelFormats is { Length: > 0 } allowed && !allowed.Contains(fmt))
            {
                // the name without the byte order means that of the machine, but the encoder may only have the other one
                var other = name == PixelFormats.GetName(fmt) ? PixelFormat.None : PixelFormats.FromName(name + (PixelFormats.GetName(fmt).EndsWith("le") ? "be" : "le"));
                if (other == PixelFormat.None || !allowed.Contains(other))
                {
                    other = PixelFormatChoice.BestOf(allowed, fmt, PixelFormats.Get(fmt).NbComponents % 2 == 0);
                    Log.Warn($"Incompatible pixel format '{PixelFormats.GetName(fmt)}' for codec '{enc.Name}', auto-selecting format '{PixelFormats.GetName(other)}'");
                }
                fmt = other;
            }
            g.Formats = [(int)fmt];
        }
        else if (enc.PixelFormats is { Length: > 0 } p) g.Formats = [.. p.Select(static x => (int)x)];
        if ((enc.ColorRangesFor?.Invoke(Options) ?? enc.ColorRanges) is { } r) g.ColorRanges = [.. r.Select(static x => (int)x)];
        if (ColorOptions.Get(Options, "color_range") is > 0 and var range) g.ColorRanges = [range];
        if (ColorOptions.Get(Options, "colorspace") is { } space and not 2) g.ColorSpaces = [space]; // 2 = unspecified
        g.AlphaModes = ColorOptions.Get(Options, "alpha_mode") is > 0 and var alpha ? [alpha] : enc.AlphaModes;
        g.ChromaLocations = ColorOptions.Get(Options, "chroma_sample_location") is > 0 and var location ? [location] : enc.ChromaLocationsFor is { } locations ? locations(name is null ? PixelFormat.None : (PixelFormat)g.Formats![0]) : enc.ChromaLocations;
        var sync = g.Sync = new() { DropThreshold = File.Global.FrameDropThreshold, ErrorThreshold = File.Global.DtsErrorThreshold, Supported = enc.FrameRates, Clip = enc.Id == CodecId.Mpeg4 ? 65535 : 0 };
        if (For("r") is { } rate) sync.FrameRate = ParseUtils.VideoRate(rate);
        if (For("fpsmax") is { } max) sync.MaxFrameRate = ParseUtils.VideoRate(max);
        if (sync.FrameRate.Num != 0 && sync.MaxFrameRate.Num != 0) throw SharpFFException.InvalidArgument("Only one of -fpsmax and -r can be set for a stream.");
        bool rated = sync.FrameRate.Num != 0 || sync.MaxFrameRate.Num != 0;
        var mode = For("fps_mode")?.ToLowerInvariant() switch
        {
            null or "auto" => VideoSync.Auto, "cfr" => VideoSync.ConstantRate, "vfr" => VideoSync.VariableRate, "passthrough" => VideoSync.PassThrough,
            var x => throw SharpFFException.InvalidArgument($"Invalid value {x} specified for fps_mode"),
        };
        if (rated && mode is VideoSync.VariableRate or VideoSync.PassThrough && rated) throw SharpFFException.InvalidArgument("One of -r/-fpsmax was specified together a non-CFR -vsync/-fps_mode. This is contradictory.");
        if (mode == VideoSync.Auto)
        {
            mode = rated ? VideoSync.ConstantRate : File.Info.Name == "avi" ? VideoSync.VariableRate :
                !File.VariableFrameRate ? VideoSync.ConstantRate : File.Info.Name == "null" ? VideoSync.PassThrough : VideoSync.VariableRate;
            if (mode == VideoSync.ConstantRate && (Input is { File: { InputTsOffset: 0, Streams.Count: 1 } } || File.Global.CopyTs)) mode = VideoSync.VariableStartConstantRate;
        }
        sync.Method = mode;
    }

    private void SetUpAudio(FilterOutput g, EncoderInfo enc)
    {
        if (For("sample_fmt") is { } name)
        {
            var fmt = SampleFormats.FromName(name);
            if (fmt == SampleFormat.None) throw SharpFFException.InvalidArgument($"Invalid sample format '{name}'");
            if (enc.SampleFormats is { Length: > 0 } allowed && !allowed.Contains(fmt)) throw SharpFFException.InvalidArgument($"Specified sample format {name} is not supported by the {enc.Name} encoder");
            g.Formats = [(int)fmt];
        }
        else if (enc.SampleFormats is { Length: > 0 } f) g.Formats = [.. f.Select(static x => (int)x)];
        if (For("ar") is { } ar && ToolOptions.ParseInt(ar) is > 0 and var rate)
        {
            if (enc.SampleRates is { Length: > 0 } allowed && !allowed.Contains(rate)) throw SharpFFException.InvalidArgument($"Specified sample rate {rate} is not supported by the {enc.Name} encoder");
            g.SampleRates = [rate];
        }
        else if (enc.SampleRates is { Length: > 0 } r) g.SampleRates = r;
        ChannelLayout wanted = default; // set_channel_layout
        if (For("ch_layout") is { } cl) { if (!ChannelLayout.TryParse(cl, out wanted)) throw SharpFFException.InvalidArgument($"Unknown channel layout: {cl}"); }
        else if (For("ac") is { } ac && ToolOptions.ParseInt(ac) is > 0 and var n) wanted = ChannelLayout.Unspecified(n);
        if (wanted.Channels > 0)
        {
            if (wanted.Order == ChannelOrder.Unspecified)
                wanted = enc.ChannelLayouts is { } a && Array.Find(a, x => x.Channels == wanted.Channels) is { Channels: > 0 } known ? known : ChannelLayout.Default(wanted.Channels);
            g.Layouts = [wanted];
        }
        else if (enc.ChannelLayouts is { Length: > 0 } e) g.Layouts = e;
    }

    // ----- encoding -----

    void IFrameTarget.SendFrame(Frame f)
    {
        if (Encoder is null) Open(f);
        File.SendToEncoder(this, f);
    }

    void IFrameTarget.SendEof(long pts, Rational timeBase) => File.SendToEncoder(this, null);

    /// <summary>The end was reached without any filtered frame: the encoder is opened with the parameters of the graph.</summary>
    public void OpenWithoutFrame(FilterOutput o)
    {
        if (Encoder is not null) return;
        Log.Warn("No filtered frames for output stream, trying to initialize anyway.");
        var l = o.Link;
        using var f = new Frame { TimeBase = o.TimeBase, SampleAspectRatio = l.Sar };
        if (Type == MediaType.Video) (f.PixelFormat, f.Width, f.Height) = (l.PixelFormat, l.Width, l.Height);
        else (f.SampleFormat, f.SampleRate, f.ChannelLayout) = (l.SampleFormat, l.SampleRate, l.Layout);
        Open(f);
    }

    /// <summary>avcodec_open2 drops aspect ratios that av_image_check_sar refuses.</summary>
    private static Rational CheckedSar(int w, int h, Rational sar)
    {
        if (sar.Den <= 0 || sar.Num < 0) return new(0, 1);
        if (sar.Num == 0 || sar.Num == sar.Den) return sar;
        long scaled = sar.Num < sar.Den ? MathUtil.RescaleRnd(w, sar.Num, sar.Den, Rounding.Zero) : MathUtil.RescaleRnd(h, sar.Den, sar.Num, Rounding.Zero);
        return scaled > 0 ? sar : new(0, 1);
    }

    /// <summary>enc_open: creates the encoder for frames like this one.</summary>
    private void Open(Frame f)
    {
        var enc = EncoderInfo!;
        var p = new CodecParameters { CodecType = Type, CodecId = enc.Id, CodecTag = _tag };
        int bits = _bitsPerRawSample != 0 ? _bitsPerRawSample : _runner!.BitsPerRawSample;
        if (Type == MediaType.Audio)
        {
            (p.SampleFormat, p.SampleRate, p.ChannelLayout) = (f.SampleFormat, f.SampleRate, f.ChannelLayout);
            p.BitsPerRawSample = _bitsPerRawSample != 0 ? bits : Math.Min(bits, f.SampleFormat.BytesPerSample * 8);
            if (enc.FrameSizeFromInput) p.FrameSize = Options.GetInt("frame_size", f.SampleCount);
        }
        else
        {
            var output = _runner!.Outputs.Find(x => x.Target == this)!;
            var sar = _aspect.Num != 0 ? Rational.Reduce((long)_aspect.Num * f.Height, (long)_aspect.Den * f.Width) : f.SampleAspectRatio;
            (p.PixelFormat, p.Width, p.Height, p.SampleAspectRatio, p.FrameRate) = (f.PixelFormat, f.Width, f.Height, CheckedSar(f.Width, f.Height, sar), output.Sync!.FrameRate);
            (p.ColorRange, p.ColorPrimaries, p.ColorTransfer, p.ColorSpace, p.ChromaLocation) = (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation);
            p.AlphaMode = f.AlphaMode;
            if (enc.AlphaModes is { } modes && p.AlphaMode != 0 && !modes.Contains(p.AlphaMode) && PixelFormats.Get(p.PixelFormat).Has(PixFmtFlags.Alpha))
                throw SharpFFException.InvalidArgument($"Specified alpha mode '{(p.AlphaMode == 1 ? "premultiplied" : "straight")}' is not supported by the {enc.Name} encoder.");
            ColorOptions.ApplyTags(p, Options);
            p.BitsPerRawSample = _bitsPerRawSample != 0 ? bits : Math.Min(bits, PixelFormats.Get(f.PixelFormat).Comp[0].Depth);
            bool tff = (f.Flags & FrameFlags.TopFieldFirst) != 0;
            bool interlaced = (f.Flags & FrameFlags.Interlaced) != 0 || Options.TryGetValue("flags", out var fl) && (fl.Contains("ilme") || fl.Contains("ildct"));
            p.FieldOrder = !interlaced ? FieldOrder.Progressive : enc.Id == CodecId.Mjpeg ? (tff ? FieldOrder.TT : FieldOrder.BB) : tff ? FieldOrder.TB : FieldOrder.BT;
            if (DisplayMatrix.Of(f) is { } m) p.SideData.Add(new(PacketSideDataType.Displaymatrix, m));
        }
        if (File.Info.GlobalHeader) Options["flags"] = Options.GetValueOrDefault("flags") + "+global_header";
        Encoder = enc.Create(p, f.TimeBase, Options);
        _sar = p.SampleAspectRatio;
        var par = Encoder.Par;
        // the default of AVCodecContext: most encoders do not use it, but containers write it
        if (par.BitRate == 0 && Type == MediaType.Video && !enc.Name.StartsWith("lib", StringComparison.Ordinal)) par.BitRate = Options.GetLong("b", 200000);
        if (_tag != 0) par.CodecTag = _tag;
        if (FixedFrameSize && Type == MediaType.Audio && Encoder.FrameSize == 0) par.FrameSize = f.SampleCount;
        if (Encoder.FrameSize > 0 && Type == MediaType.Audio) File.SetFrameSize(this, Encoder.FrameSize);
        if (Type == MediaType.Video) (St.AvgFrameRate, St.SampleAspectRatio) = (p.FrameRate, par.SampleAspectRatio);
        if (St.TimeBase.Num <= 0 || St.TimeBase.Den <= 0) St.TimeBase = Rational.Reduce(f.TimeBase.Num, f.TimeBase.Den);
        if (Type == MediaType.Audio && Encoder.FrameSize == 0) File.SetCutSampleRate(this, par.SampleRate);
        Complete(par);
    }

    /// <summary>AV_CODEC_FLAG2_FIXED_FRAME_SIZE: silence completes the last audio frame.</summary>
    public bool FixedFrameSize;
    private Frame? _padded;

    /// <summary>pad_last_frame of libavcodec/encode.c.</summary>
    private Frame Pad(Frame f, int samples)
    {
        var r = _padded = new Frame();
        r.AllocAudio(f.SampleFormat, f.ChannelLayout, samples);
        r.CopyProps(f);
        r.SampleCount = samples;
        for (int p = 0; p < f.PlaneCount; p++)
        {
            Span<byte> src = f.AudioData(p), dst = r.AudioData(p);
            src.CopyTo(dst);
            dst[src.Length..].Fill(f.SampleFormat.BytesPerSample == 1 ? (byte)0x80 : (byte)0);
        }
        var side = new byte[10];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(side.AsSpan(4), samples - f.SampleCount);
        (r.SideData ??= []).Add(new(FrameSkipSamples, side));
        return r;
    }

    private const int FrameSkipSamples = 9;

    /// <summary>encode_set_packet_props, for encoders without a delay.</summary>
    private void SetPadding(Packet p)
    {
        if (p.Pts != _padded!.Pts || p.GetSideData(PacketSideDataType.SkipSamples) is not null) return;
        var side = _padded.SideData!.Find(static x => x.Type == FrameSkipSamples)!.Data;
        p.Duration = MathUtil.RescaleQ(_padded.SampleCount - System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(side.AsSpan(4)), new(1, _padded.SampleRate), p.TimeBase);
        p.SetSideData(PacketSideDataType.SkipSamples, side);
    }

    /// <summary>encode_set_packet_props, for a frame that holds samples to skip (-flags2 skip_manual).</summary>
    private static void CopySkip(Frame f, Packet p)
    {
        if (f.SideData!.Find(static x => x.Type == FrameSkipSamples)?.Data is not { Length: >= 10 } d || p.Pts != f.Pts) return;
        if (System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(d) <= 0 && System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(4)) <= 0) return;
        if (p.GetSideData(PacketSideDataType.SkipSamples) is null) p.SetSideData(PacketSideDataType.SkipSamples, d[..10]);
    }

    private Rational _sar;

    /// <summary>encode_frame: unlike at the start the aspect ratio is not checked. The muxer keeps the first one.</summary>
    private void ChangeAspect(Rational sar)
    {
        _sar = sar;
        // with frame threads (ff_frame_thread_encoder_init) the contexts that encode are copies made at the start
        if (EncoderInfo!.Id is CodecId.Exr or CodecId.Hdr or CodecId.Mjpeg or CodecId.Ljpeg or CodecId.Png or CodecId.Apng or CodecId.Tiff or CodecId.Dvvideo && Options.GetInt("threads", 0) != 1) return;
        if (ReferenceEquals(St.Par, Encoder!.Par)) St.Par = Encoder.Par.Clone();
        Encoder.SetSampleAspectRatio(sar);
    }

    /// <summary>frame_encode, after the sync queue. Null flushes the encoder.</summary>
    public void Encode(Frame? f)
    {
        if (_encoderDone) return;
        if (f is not null && File.RecordingTime != long.MaxValue && MathUtil.CompareTs(f.Pts, f.TimeBase, File.RecordingTime, Rational.TimeBaseQ) >= 0) f = null;
        if (f is not null)
        {
            if (f.IsVideo)
            {
                f.PictureType = KeyFrames?.Apply(f) ?? PictureType.None;
                if (f.SampleAspectRatio != _sar && f.SampleAspectRatio.Num != 0 && _aspect.Num == 0) ChangeAspect(f.SampleAspectRatio);
            }
            if (FixedFrameSize && Type == MediaType.Audio && f.SampleCount < Encoder!.FrameSize) f = Pad(f, Encoder.FrameSize);
            Encoder!.Send(f);
        }
        else Encoder!.SendEof();
        while (Encoder.TryReceive(_pkt))
        {
            File.Global.Job?.Cancel.ThrowIfCancellationRequested();
            _pkt.TimeBase = Encoder.TimeBase;
            if (_padded is not null) SetPadding(_pkt);
            else if (f?.SideData is not null && Type == MediaType.Audio && Encoder.FrameSize == 0) CopySkip(f, _pkt);
            File.Mux(this, _pkt, FFConst.NoPts);
            _pkt.Unref();
        }
        if (f is not null) return;
        _encoderDone = Finished = true;
        if (_globalIndex >= 0) TwoPass.WriteLog(Options, _globalIndex, Encoder.StatsOut);
        File.Mux(this, null, FFConst.NoPts);
    }

    // ----- stream copy -----

    /// <summary>A stream copy without -tag.</summary>
    public bool CopiesTag { get; private set; }

    /// <summary>streamcopy_init.</summary>
    private void SetUpCopy(InputStream ist)
    {
        var par = StreamSetup.CopyParameters(ist.Par);
        if (_tag != 0) par.CodecTag = _tag; else CopiesTag = true;
        var fr = For("r") is { } r && Type == MediaType.Video ? ParseUtils.VideoRate(r) : ist.FrameRate;
        St.AvgFrameRate = fr.Num != 0 ? fr : ist.St.AvgFrameRate;
        if (St.TimeBase.Num <= 0 || St.TimeBase.Den <= 0) St.TimeBase = fr.Num != 0 ? fr.Invert() : Rational.Reduce(ist.St.TimeBase.Num, ist.St.TimeBase.Den);
        if (Type == MediaType.Video)
        {
            if (_aspect.Num != 0) par.SampleAspectRatio = Rational.Reduce((long)_aspect.Num * par.Height, (long)_aspect.Den * par.Width);
            else if (ist.St.SampleAspectRatio.Num != 0) par.SampleAspectRatio = ist.St.SampleAspectRatio;
            St.SampleAspectRatio = par.SampleAspectRatio;
            St.RealFrameRate = ist.St.RealFrameRate;
        }
        Complete(par);
    }

    public void SendCopy(Packet p, long dts)
    {
        _pkt.Ref(p);
        _pkt.TimeBase = p.TimeBase;
        File.Mux(this, _pkt, dts);
        _pkt.Unref();
    }

    public void SendPacketEof()
    {
        if (Finished) return;
        Finished = true;
        File.Mux(this, null, FFConst.NoPts);
    }

    public enum CopyResult { Pass, Skip, End }

    /// <summary>of_streamcopy.</summary>
    public CopyResult StreamCopy(Packet p, long dts)
    {
        long start = File.StartTime == FFConst.NoPts ? 0 : File.StartTime;
        if (File.RecordingTime != long.MaxValue && dts >= File.RecordingTime + start) return CopyResult.End;
        if (!_copyStarted)
        {
            if (!p.IsKey && !_copyInitialNonKeyFrames) return CopyResult.Skip;
            if (!_copyPriorStart && (p.Pts == FFConst.NoPts ? dts < _copyStart : p.Pts < MathUtil.RescaleQ(_copyStart, Rational.TimeBaseQ, p.TimeBase))) return CopyResult.Skip;
            if (File.StartTime != FFConst.NoPts && dts < File.StartTime) return CopyResult.Skip;
        }
        long offset = MathUtil.RescaleQ(start, Rational.TimeBaseQ, p.TimeBase);
        if (p.Pts != FFConst.NoPts) p.Pts -= offset;
        if (p.Dts == FFConst.NoPts) p.Dts = MathUtil.RescaleQ(dts, Rational.TimeBaseQ, p.TimeBase);
        else if (Type == MediaType.Audio) p.Pts = p.Dts - offset;
        p.Dts -= offset;
        _copyStarted = true;
        return CopyResult.Pass;
    }

    /// <summary>of_stream_init and bsf_init.</summary>
    private void Complete(CodecParameters par)
    {
        if (_filterSpec is { Length: > 0 })
        {
            Filters = BitstreamFilters.Create(_filterSpec, par, St.TimeBase);
            (par, St.TimeBase) = (Filters.OutputParameters, Filters.OutputTimeBase);
        }
        St.Par = par;
        if (St.Duration == FFConst.NoPts && Input is not null && Input.St.Duration != FFConst.NoPts) St.Duration = MathUtil.RescaleQ(Input.St.Duration, Input.St.TimeBase, St.TimeBase);
        Ready = true;
        File.StreamReady();
    }

    public Packet FilteredPacket => _filtered;

    public void Dispose()
    {
        Encoder?.Dispose();
        _subtitles?.Dispose();
        Filters?.Dispose();
        if (Input is not null) _runner?.Dispose();
        _pkt.Dispose();
        _filtered.Dispose();
        while (Pending.TryDequeue(out var p)) p.P?.Dispose();
    }
}
