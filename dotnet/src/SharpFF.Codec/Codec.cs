// The codec API of the port: a simplified libavcodec/avcodec.h send/receive model (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Util;

namespace SharpFF.Codec;

/// <summary>String options ("compression_level" = "8", "threads" = "1" ...), named exactly as in the C AVOption tables.</summary>
public sealed class CodecOptions : Dictionary<string, string>
{
    /// <summary>Whether a decoder has a private option with this name (translated decoders register theirs).</summary>
    public static bool IsDecoderOption(string name) => CPort.CDecoder.HasOption(name);

    public int GetInt(string name, int def) =>
        !TryGetValue(name, out var s) ? def : int.TryParse(s, CultureInfo.InvariantCulture, out int v) ? v
        : Evaluate(name, s, def) is var d && Math.Abs(d) <= uint.MaxValue ? (int)(long)Math.Round(d) : throw OutOfRange(name, s);
    public long GetLong(string name, long def) =>
        !TryGetValue(name, out var s) ? def : long.TryParse(s, CultureInfo.InvariantCulture, out long v) ? v
        : Evaluate(name, s, def) is var d && Math.Abs(d) < 9.3e18 ? (long)Math.Round(d) : throw OutOfRange(name, s);
    public double GetDouble(string name, double def) =>
        !TryGetValue(name, out var s) ? def : double.TryParse(s, CultureInfo.InvariantCulture, out double v) ? v : Evaluate(name, s, def);
    /// <summary>An option with limits.</summary>
    public int GetInt(string name, int def, int min, int max) => GetInt(name, def, min, max, default(ReadOnlySpan<string>));
    /// <summary>An option with limits and named values; the names stand for 0, 1, 2...</summary>
    public int GetInt(string name, int def, int min, int max, params ReadOnlySpan<string> names)
    {
        if (!TryGetValue(name, out var s)) return def;
        int v = names.IndexOf(s);
        double d = v >= 0 ? v : Number(name, s, def, min, max);
        return d >= min && d <= max ? (int)Math.Round(d) : throw SharpFFException.OutOfRange($"Value {s} for parameter '{name}' out of range [{min} - {max}]");
    }
    /// <summary>An option with limits whose names stand for the given values.</summary>
    public int GetInt(string name, int def, int min, int max, params ReadOnlySpan<(string Name, int Value)> names)
    {
        if (!TryGetValue(name, out var s)) return def;
        double d = double.NaN;
        foreach (var (n, v) in names) if (n == s) d = v;
        if (double.IsNaN(d)) d = Number(name, s, def, min, max);
        return d >= min && d <= max ? (int)Math.Round(d) : throw SharpFFException.OutOfRange($"Value {s} for parameter '{name}' out of range [{min} - {max}]");
    }
    /// <summary>The value of a numeric option as in set_string_number (libavutil/opt.c), without the names of its unit.</summary>
    internal static double Number(string name, string s, double def, double min, double max)
    {
        if (double.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double v)) return v;
        try { return Expr.Parse(s, ["default", "max", "min", "none", "all"]).Eval([def, max, min, 0, -1]); }
        catch (SharpFFException) { throw Unparsable(name, s); }
    }

    /// <summary>-discard_damaged_percentage: pictures of which more is missing are not returned.</summary>
    internal int DiscardDamaged => GetInt("discard_damaged_percentage", 95, 0, 100);

    /// <summary>AV_OPT_TYPE_BOOL; -1 stands for "auto" and is an error unless <paramref name="auto"/> is set.</summary>
    public int GetBool(string name, int def, bool auto = false)
    {
        if (!TryGetValue(name, out var s)) return def;
        int v = s.ToLowerInvariant() switch
        {
            "auto" => -1,
            "true" or "y" or "yes" or "enable" or "enabled" or "on" => 1,
            "false" or "n" or "no" or "disable" or "disabled" or "off" or "" => 0,
            _ => int.TryParse(s, CultureInfo.InvariantCulture, out int n) ? n : throw Unparsable(name, s),
        };
        return v is 0 or 1 || v == -1 && auto ? v : throw Unparsable(name, s);
    }
    /// <summary>Like C, options take expressions and SI postfixes: 4M, 64*1024.</summary>
    private static double Evaluate(string name, string s, double def)
    {
        try
        {
            // max and min hide the functions; their values, the range of the option, are not known here
            var e = Expr.Parse(s, ["default", "none", "all", "max", "min"]);
            if (!e.UsesConstant(3) && !e.UsesConstant(4)) return e.Eval([def, 0, -1, 0, 0]);
        }
        catch (SharpFFException) { }
        throw Unparsable(name, s);
    }
    /// <summary>A flags option: names or numbers with + and - between them; a leading sign changes the default.</summary>
    public int GetFlags(string name, int def, params ReadOnlySpan<(string Name, int Value)> names)
    {
        if (!TryGetValue(name, out var s)) return def;
        if (s.Length == 0) throw Unparsable(name, s);
        int r = s[0] is '+' or '-' ? def : 0;
        for (int i = 0; i < s.Length;)
        {
            bool remove = s[i] == '-';
            if (s[i] is '+' or '-') i++;
            int end = s.AsSpan(i).IndexOfAny('+', '-') is >= 0 and var n ? i + n : s.Length;
            var flag = s[i..end];
            int v = 0, k = 0;
            while (k < names.Length && names[k].Name != flag) k++;
            if (k < names.Length) v = names[k].Value;
            else if (!int.TryParse(flag, CultureInfo.InvariantCulture, out v)) v = (int)(long)Evaluate(name, flag, def);
            r = remove ? r & ~v : r | v;
            i = end;
        }
        return r;
    }
    /// <summary>-ec, the FF_EC_* flags.</summary>
    public int ErrorConcealment => GetFlags("ec", 3, ("guess_mvs", 1), ("deblock", 2), ("favor_inter", 256));

    /// <summary>-flags2 +chunks: packets may hold parts of a picture.</summary>
    public bool Chunks => TryGetValue("flags2", out var f) && f.Contains("chunks") && !f.Contains("-chunks");

    public bool LowDelay => HasFlag("flags", "low_delay") || (TryGetValue("flags", out var s) && int.TryParse(s, CultureInfo.InvariantCulture, out int v) && (v & 1 << 19) != 0);
    /// <summary>AV_CODEC_FLAG_GRAY: only the decoders of which the C version looks at it without CONFIG_GRAY.</summary>
    internal bool Gray => HasFlag("flags", "gray") || (TryGetValue("flags", out var s) && int.TryParse(s, CultureInfo.InvariantCulture, out int v) && (v & 1 << 13) != 0);

    /// <summary>AVDISCARD_* of -skip_frame, -skip_idct and -skip_loop_filter.</summary>
    internal const int DiscardNonRef = 8, DiscardNonIntra = 24, DiscardNonKey = 32, DiscardAll = 48;
    internal int Discard(string name) => !TryGetValue(name, out var s) ? 0
        : s switch { "none" => -16, "default" => 0, "noref" => DiscardNonRef, "bidir" => 16, "nointra" => DiscardNonIntra, "nokey" => DiscardNonKey, "all" => DiscardAll, _ => GetInt(name, 0) };

    /// <summary>-export_side_data, the AV_CODEC_EXPORT_DATA_* flags.</summary>
    internal int ExportSideData => GetFlags("export_side_data", 0, ("mvs", 1), ("prft", 2), ("venc_params", 4), ("film_grain", 8), ("enhancements", 16));
    /// <summary>AV_CODEC_FLAG2_EXPORT_MVS.</summary>
    internal bool ExportVectors => HasFlag("flags2", "export_mvs") || (Flags2 & 1 << 28) != 0 || (ExportSideData & 1) != 0;

    private bool HasFlag(string name, string flag)
    {
        if (!TryGetValue(name, out var s)) return false;
        // the other names are checked elsewhere
        int i = s.LastIndexOf(flag, StringComparison.Ordinal);
        return i >= 0 && (i == 0 || s[i - 1] != '-');
    }
    private int Flags2 => TryGetValue("flags2", out var s) && int.TryParse(s, CultureInfo.InvariantCulture, out int v) ? v : 0;
    /// <summary>AV_CODEC_FLAG2_SHOW_ALL.</summary>
    public bool ShowAll => HasFlag("flags2", "showall") || (Flags2 & 1 << 22) != 0;
    /// <summary>AV_CODEC_FLAG_OUTPUT_CORRUPT or AV_CODEC_FLAG2_SHOW_ALL.</summary>
    public bool OutputCorrupt => HasFlag("flags", "output_corrupt") || ShowAll || (TryGetValue("flags", out var s) && int.TryParse(s, CultureInfo.InvariantCulture, out int v) && (v & 8) != 0);
    /// <summary>AV_CODEC_FLAG2_IGNORE_CROP.</summary>
    public bool IgnoreCrop => HasFlag("flags2", "ignorecrop") || (Flags2 & 1 << 16) != 0;

    /// <summary>strict_std_compliance.</summary>
    public int Strict => !TryGetValue("strict", out var s) ? 0 : s switch { "very" => 2, "strict" => 1, "normal" => 0, "unofficial" => -1, "experimental" => -2, _ => GetInt("strict", 0) };

    private static SharpFFException OutOfRange(string name, string s) => SharpFFException.OutOfRange($"Value {s} for parameter '{name}' out of range");
    private static SharpFFException Unparsable(string name, string s) => SharpFFException.InvalidArgument($"Unable to parse \"{name}\" option value \"{s}\"");
    /// <summary>-threads: 1 = single threaded (default, and what benchmarks use); "auto" or 0 = one more than there are processors.</summary>
    public int Threads
    {
        get
        {
            if (!TryGetValue("threads", out var s)) return 1;
            int n = s == "auto" ? 0 : GetInt("threads", 1);
            if (n != 0) return Math.Clamp(n, 1, 128);
            return Environment.ProcessorCount > 1 ? Math.Min(Environment.ProcessorCount + 1, 16) : 1;
        }
    }
    /// <summary>-thread_type: "frame" and/or "slice" (default both; frame threading is preferred when a decoder has it).</summary>
    public bool FrameThreads => !TryGetValue("thread_type", out var t) || t.Contains("frame");
    public bool SliceThreads => !TryGetValue("thread_type", out var t) || t.Contains("slice");
    /// <summary>-bitexact.</summary>
    public bool BitExact => GetInt("bitexact", 0) != 0;
}

/// <summary>
/// Base decoder. Implementations override <see cref="Decode"/> and call <see cref="Output"/> for each finished frame, in
/// presentation order. The base class owns queueing. Corrupt packets: throw SharpFFException(InvalidData); the caller logs and
/// continues with the next packet, like fftools does.
/// </summary>
public abstract partial class Decoder : IDisposable
{
    private readonly Queue<Frame> _ready = new();
    private readonly Stack<Frame> _free = new();

    protected Decoder(CodecParameters par, CodecOptions options)
    {
        (Par, Options) = (par.Clone(), options);
        Detect = ErrorDetectionOption.Get(options, ErrorDetection.None);
        SkipFrame = options.Discard("skip_frame");
        if (SkipFrame >= CodecOptions.DiscardNonRef && !HandlesSkipFrame && (par.CodecId is CodecId.H264 or CodecId.Hevc or CodecId.Av1
            or CodecId.Svq3 or CodecId.Vp3 or CodecId.Theora or CodecId.Vp4 or CodecId.Vp8)) throw SharpFFException.NotSupported($"skip_frame for {par.CodecId}");
        if (options.Discard("skip_loop_filter") >= CodecOptions.DiscardNonRef && par.CodecId is CodecId.H264 or CodecId.Hevc or CodecId.Mss2
            or CodecId.Vp3 or CodecId.Theora or CodecId.Vp4 or CodecId.Vp8) throw SharpFFException.NotSupported($"skip_loop_filter for {par.CodecId}");
        if (options.GetInt("lowres", 0) > 0 && par.CodecId is CodecId.Mpeg1video or CodecId.Mpeg2video or CodecId.Mpeg4 or CodecId.H261 or CodecId.H263 or CodecId.H263p or CodecId.Flv1
            or CodecId.Msmpeg4v1 or CodecId.Msmpeg4v2 or CodecId.Msmpeg4v3 or CodecId.Wmv1 or CodecId.Rv10 or CodecId.Rv20 or CodecId.Mjpeg or CodecId.Mjpegb
            or CodecId.Mxpeg or CodecId.Sp5x or CodecId.Amv or CodecId.Thp or CodecId.Jpeg2000) throw SharpFFException.NotSupported($"lowres for {par.CodecId}");
        AllKeyFrames = ((CodecDescriptors.TryGet(par.CodecId)?.Props ?? 0) & CodecProps.IntraOnly) != 0;
    }

    /// <summary>
    /// Private copy of the stream parameters. The decoder updates it (format, size, layout, ...) once known. With frame threads the
    /// caller sees the state of the packet whose frames it is receiving.
    /// </summary>
    public CodecParameters Par { get; private set; }
    protected CodecOptions Options { get; }
    /// <summary>skip_frame; decoders of which the C version looks at it override <see cref="HandlesSkipFrame"/>.</summary>
    protected int SkipFrame { get; }
    protected virtual bool HandlesSkipFrame => false;
    /// <summary>The test of most decoders with B-frames.</summary>
    protected bool Skips(PictureType type) => SkipFrame >= CodecOptions.DiscardNonRef
        && (type == PictureType.B || SkipFrame >= CodecOptions.DiscardNonKey && type != PictureType.I || SkipFrame >= CodecOptions.DiscardAll);
    /// <summary>err_recognition.</summary>
    protected internal ErrorDetection Detect { get; }
    /// <summary>-export_side_data film_grain: the parameters become side data and are not applied.</summary>
    protected bool ExportFilmGrain => _exportFilmGrain ??= (Options.ExportSideData & 8) != 0;
    private bool? _exportFilmGrain;
    protected internal bool Explode => (Detect & ErrorDetection.Explode) != 0;
    /// <summary>Time base of packet timestamps; set by the caller before the first packet.</summary>
    public Rational PacketTimeBase { get; set; } = new(0, 1);

    /// <summary>
    /// Without AV_CODEC_FLAG_UNALIGNED: the left border of a picture stays when cutting it off would leave the lines unaligned. ffprobe
    /// decodes like this, ffmpeg does not.
    /// </summary>
    public bool AlignedCropping { get; set; }

    /// <summary>
    /// avpriv_h264_has_num_reorder_frames: num_reorder_frames of the active H.264 SPS, or -1 when the stream does not signal it.
    /// Lets avformat_find_stream_info trust Par.VideoDelay without decoding more frames.
    /// </summary>
    public virtual int NumReorderFrames => -1;
    /// <summary>AVCodecContext.refs and coded_width/height when the decoder sets them; a zero size stands for that of Par. For ffprobe.</summary>
    public virtual int References => 1;
    public virtual (int Width, int Height) CodedSize => default;
    /// <summary>Private options with AV_OPT_FLAG_EXPORT, in the order of the C table. For ffprobe.</summary>
    public virtual (string Name, string Value)[] ExportedOptions => [];

    /// <summary>
    /// AVDISCARD_ALL while avformat_find_stream_info looks for the parameters: a decoder with FF_CODEC_CAP_SKIP_FRAME_FILL_PARAM reads the
    /// headers into <see cref="Par"/> and leaves the picture out. The others decode as usual.
    /// </summary>
    public virtual bool ParametersOnly { set { } }

    /// <summary>A video frame without <see cref="Frame.BestEffortTimestamp"/> has none, as the frames that C delivers together with an error.</summary>
    public virtual bool SetsBestEffortTimestamps => false;

    /// <summary>The decoder can output several views of a frame (options view_ids, view_ids_available); each has view ID side data.</summary>
    public virtual bool HasViews => false;
    /// <summary>
    /// Called at the start of a sequence with the available view IDs and their positions (AVStereo3DView); both can be empty. Returns the
    /// views to decode, a single -1 for all, nothing for the base view. Without it the option view_ids counts.
    /// </summary>
    public Func<int[], int[], int[]>? SelectViews { get; set; }

    /// <summary>Decodes one packet, calling Output zero or more times.</summary>
    protected abstract void Decode(Packet packet);
    /// <summary>End of stream: output all delayed frames.</summary>
    protected virtual void Drain() { }
    /// <summary>
    /// Decodes on in a packet of which <see cref="Decode"/> has used only a part; false when there is none. For codecs with many frames
    /// per packet, so that they do not wait in the queue: called when the queue is empty. Errors surface in TryReceive, as in C.
    /// </summary>
    protected virtual bool DecodeRest() => false;
    /// <summary>Called on seek; must drop all inter-frame state.</summary>
    protected virtual void ResetState() { }

    public void Send(Packet packet)
    {
        while (DecodeRest()) { }
        _skipData = packet.SideData is null ? null : packet.GetSideData(PacketSideDataType.SkipSamples);
        _discard = (packet.Flags & PacketFlags.Discard) != 0;
        _skipUsed = MoreInPacket = false;
        if (_frameThreads is null) Decode(packet);
        else SendThreaded(packet);
    }
    public void SendEof()
    {
        while (DecodeRest()) { }
        if (_frameThreads is null) Drain();
        else DrainThreaded();
    }
    public void Flush()
    {
        if (_frameThreads is not null) FlushThreaded();
        while (_ready.TryDequeue(out var f)) Recycle(f);
        _skipSamples = 0;
        _skipData = null;
        ResetState();
        if (_frameThreads is not null) EndFlushThreaded();
    }

    /// <summary>Every frame of a codec without prediction between frames is a key frame.</summary>
    /// <summary>Set for intra-only codecs. Decoders that decide themselves which pictures are key frames clear it.</summary>
    protected bool AllKeyFrames { get; set; }

    /// <summary>Moves the next frame into <paramref name="frame"/>; false when more input is needed.</summary>
    public bool TryReceive(Frame frame)
    {
        Frame? f;
        while (!_ready.TryDequeue(out f)) if (!DecodeRest()) return false;
        if (AllKeyFrames) f.Flags |= FrameFlags.Key;
        frame.MoveFrom(f);
        Recycle(f);
        return true;
    }

    /// <summary>An empty recycled Frame object to fill and pass to Output.</summary>
    protected Frame NewFrame() => _free.TryPop(out var f) ? f : new Frame();
    protected void Recycle(Frame f)
    {
        f.Unref();
        if (_free.Count < 32) _free.Push(f);
    }

    /// <summary>The pool for all pictures of this decoder (<see cref="Frame.AllocVideo"/>).</summary>
    protected internal PicturePool Pictures { get; } = new();

    /// <summary>Queues a frame obtained from NewFrame; ownership moves to the queue.</summary>
    protected void Output(Frame frame)
    {
        if (Par.CodecType == MediaType.Audio && (_skipSamples > 0 || _discard || _skipData is not null) && !DiscardSamples(frame))
        {
            Recycle(frame);
            return;
        }
        if (frame.AlphaMode == 0) frame.AlphaMode = Par.AlphaMode;
        if (Par.CodecType == MediaType.Video && (frame.Flags & FrameFlags.Discard) != 0) Recycle(frame); // decoded only for its followers
        else if (_open is null) _ready.Enqueue(frame);
        else _open.Frames.Enqueue(frame);
    }

    /// <summary>fill_frame_props: what the picture was not given at its start, but the stream knows when it comes out.</summary>
    protected void FillColorProperties(Frame f)
    {
        if (f.ColorPrimaries == 2) f.ColorPrimaries = Par.ColorPrimaries;
        if (f.ColorTransfer == 2) f.ColorTransfer = Par.ColorTransfer;
        if (f.ColorSpace == 2) f.ColorSpace = Par.ColorSpace;
        if (f.ColorRange == ColorRange.Unspecified) f.ColorRange = Par.ColorRange;
        if (f.ChromaLocation == 0) f.ChromaLocation = Par.ChromaLocation;
        if (f.SampleAspectRatio.Num == 0) f.SampleAspectRatio = Par.SampleAspectRatio;
    }

    /// <summary>
    /// AV_PKT_FLAG_DISCARD of the current packet. Video decoders pass it on as FrameFlags.Discard with the other packet properties
    /// (SetTiming does it); Output then drops the frame. Frames that will be dropped must not take part in the timestamp correction.
    /// </summary>
    protected FrameFlags PacketDiscardFlag => _discard ? FrameFlags.Discard : FrameFlags.None;

    /// <summary>
    /// Set before Output when more frames of the current packet follow (the packet was only partly consumed): the encoder padding
    /// signalled by the packet belongs to its last frame, the encoder delay to its first.
    /// </summary>
    protected bool MoreInPacket { get; set; }

    /// <summary>-flags2 skip_manual: the samples to skip become side data of the frames and stay in them.</summary>
    protected bool SkipManual => _skipManual ??= Options.TryGetValue("flags2", out var s) && s.Contains("skip_manual");

    private const int FrameSkipSamples = 9;
    private bool? _skipManual;
    private byte[]? _skipData;
    private int _skipSamples;
    private bool _discard, _skipUsed;

    /// <summary>Trimming (skip samples data, discard flag) applied to the next Output; decoders that delay frames save and restore it.</summary>
    protected (byte[]? Skip, bool Discard) PacketTrim { get => (_skipData, _discard); set => (_skipData, _discard, _skipUsed) = (value.Skip, value.Discard, false); }
    /// <summary>AVCodecInternal.skip_samples: samples to drop from the start of the following output.</summary>
    protected void SkipNextSamples(int count) => _skipSamples = count;
    /// <summary>AVCodecInternal.skip_samples: what is still to be dropped.</summary>
    protected int PendingSkipSamples => _skipSamples;

    /// <summary>discard_samples of decode.c: applies encoder delay and padding; false when nothing remains of the frame.</summary>
    private bool DiscardSamples(Frame f)
    {
        uint padding = 0;
        if (_skipData is { Length: >= 10 } && f.SideData is { Count: > 1 } side && side.FindIndex(static s => s.Type is 28 or >= 33 and <= 35) is >= 0 and var first && first < side.Count - 1)
        {   // C removes the skip data, which comes before these, and puts the last entry in its place
            var last = side[^1];
            side.RemoveAt(side.Count - 1);
            side.Insert(first, last);
        }
        int total = f.SampleCount;
        if (_skipData is { Length: >= 10 } d)
        {
            int skip = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(d);
            int rate = Par.SampleRate > 0 ? Par.SampleRate : f.SampleRate;
            if (skip != 0 && !_skipUsed) _skipSamples = (int)MathUtil.Rescale(skip, f.SampleRate, rate);
            _skipUsed = true;
            _skipSamples = Math.Max(0, _skipSamples);
            if (!MoreInPacket) padding = (uint)MathUtil.Rescale(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(4)), f.SampleRate, rate);
        }
        if (SkipManual)
        {
            if (_skipSamples > 0 || padding > 0 || _skipData is { Length: >= 10 })
            {
                var data = new byte[10];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(data, _skipSamples);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), padding);
                _skipData?.AsSpan(8, 2).CopyTo(data.AsSpan(8));
                (f.SideData ??= []).Add(new(FrameSkipSamples, data));
                _skipSamples = 0;
            }
            return true;
        }
        if (_discard)
        {
            _skipSamples = Math.Max(0, _skipSamples - total);
            return false;
        }
        bool timed = PacketTimeBase.Num != 0 && f.SampleRate > 0;
        if (_skipSamples > 0)
        {
            if (total <= _skipSamples)
            {
                _skipSamples -= total;
                return false;
            }
            int bytes = _skipSamples * f.SampleFormat.BytesPerSample * (f.SampleFormat.IsPlanar ? 1 : f.ChannelLayout.Channels);
            foreach (ref var p in f.Planes) p.Offset += bytes;
            if (timed)
            {
                long diff = MathUtil.RescaleQ(_skipSamples, new(1, f.SampleRate), PacketTimeBase);
                if (f.Pts != FFConst.NoPts) f.Pts += diff;
                if (f.PktDts != FFConst.NoPts) f.PktDts += diff;
                if (f.BestEffortTimestamp != FFConst.NoPts) f.BestEffortTimestamp += diff;
                if (f.Duration >= diff) f.Duration -= diff;
            }
            f.SampleCount -= _skipSamples;
            _skipSamples = 0;
        }
        if (padding == 0 || padding > total) return true;
        if (padding >= f.SampleCount) return false;
        f.SampleCount -= (int)padding;
        if (timed) f.Duration = MathUtil.RescaleQ(f.SampleCount, new(1, f.SampleRate), PacketTimeBase);
        return true;
    }

    /// <summary>Copies timing from the packet for codecs without reordering (Pts, PktDts, Duration, BestEffortTimestamp).</summary>
    protected void SetTiming(Frame f, Packet p)
    {
        f.Pts = p.Pts;
        f.PktDts = p.Dts;
        f.BestEffortTimestamp = p.Pts != FFConst.NoPts ? p.Pts : p.Dts;
        f.Duration = p.Duration;
        if ((p.Flags & PacketFlags.Discard) != 0) f.Flags |= FrameFlags.Discard;
        else f.Flags &= ~FrameFlags.Discard;
        (f.PacketPosition, f.PacketSize) = (p.Position, p.Size);
        CopySideData(f, p);
    }

    /// <summary>ff_sd_global_map and the map of ff_decode_frame_props_from_pkt: types of packets and frames. Skipped samples are handled by Output.</summary>
    private const int GlobalTypes = 12;

    private static ReadOnlySpan<byte> SideDataMap =>
    [
        PacketSideDataType.Replaygain, 5, PacketSideDataType.Displaymatrix, 6, PacketSideDataType.Spherical, 13, PacketSideDataType.Stereo3d, 2, PacketSideDataType.AudioServiceType, 10,
        PacketSideDataType.MasteringDisplayMetadata, 11, PacketSideDataType.ContentLightLevel, 14, PacketSideDataType.IccProfile, 15, PacketSideDataType.AmbientViewingEnvironment, 26,
        PacketSideDataType.ReferenceDisplays3d, 30, PacketSideDataType.Exif, 31, PacketSideDataType.GainMapParams, GainMapParams.FrameSideDataType,
        PacketSideDataType.A53Cc, 1, PacketSideDataType.Afd, 7, PacketSideDataType.DynamicHdr10Plus, 17, PacketSideDataType.DynamicHdrSmpte2094App5, 32, PacketSideDataType.S12mTimecode, 16,
        PacketSideDataType.Lcevc, 28, PacketSideDataType.IamfMixGainParam, 33, PacketSideDataType.IamfDemixingInfoParam, 34, PacketSideDataType.IamfReconGainInfoParam, 35,
    ];

    /// <summary>The frame side data type of packet side data in ff_sd_global_map, or -1.</summary>
    internal static int FrameSideDataType(int packetType)
    {
        for (int i = 0; i < 2 * GlobalTypes; i += 2) if (SideDataMap[i] == packetType) return SideDataMap[i + 1];
        return -1;
    }

    /// <summary>avctx->decoded_side_data: frame side data from the extradata, for all frames.</summary>
    protected List<SideData>? DecodedSideData { get; set; }

    /// <summary>The side data of ff_decode_frame_props: what the stream and the packet say about the picture or the samples.</summary>
    protected void CopySideData(Frame f, Packet p)
    {
        if (Par.SideData.Count > 0) CopySideData(f, Par.SideData, SideDataMap[..(2 * GlobalTypes)]);
        if (DecodedSideData is { } decoded)
            foreach (var s in decoded)
                if (f.SideData is null || !f.SideData.Exists(x => x.Type == s.Type)) (f.SideData ??= []).Add(s);
        if (p.SideData is not { Count: > 0 } list) return;
        CopySideData(f, list, SideDataMap);
        if (p.GetSideData(PacketSideDataType.StringsMetadata) is { } strings) f.Metadata = Packet.UnpackDictionary(strings);
    }

    /// <summary>side_data_map.</summary>
    private static void CopySideData(Frame f, List<SideData> list, ReadOnlySpan<byte> map)
    {
        for (int i = 0; i < map.Length; i += 2)
        {
            foreach (var s in list)
            {
                if (s.Type != map[i]) continue;
                byte type = map[i + 1];
                if (f.SideData is null || !f.SideData.Exists(x => x.Type == type)) (f.SideData ??= []).Add(new(type, s.Data));
                break;
            }
        }
    }

    protected virtual void Dispose(bool disposing)
    {
        while (_ready.TryDequeue(out var f)) f.Dispose();
        Pictures.Dispose();
    }

    public void Dispose()
    {
        StopThreads();
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}

/// <summary>Base encoder: override <see cref="Encode"/> / <see cref="Drain"/> and call Output per packet.</summary>
public abstract class Encoder : IDisposable
{
    private readonly Queue<Packet> _ready = new();
    private readonly Stack<Packet> _free = new();

    protected Encoder(CodecParameters par, Rational timeBase, CodecOptions options)
    {
        (Par, TimeBase, Options) = (par.Clone(), timeBase, options);
        if (par.CodecType != MediaType.Audio || par.BitsPerRawSample != 0) return;
        int bits = Pcm.AudioUtil.ExactBitsPerSample(par.CodecId); // encode_preinit_audio
        Par.BitsPerRawSample = bits != 0 ? bits : 8 * par.SampleFormat.BytesPerSample;
    }

    /// <summary>Output stream parameters: the constructor must complete CodecId, ExtraData, FrameSize, BlockAlign, BitRate...</summary>
    public CodecParameters Par { get; }
    public Rational TimeBase { get; }
    protected CodecOptions Options { get; }
    /// <summary>Samples per frame the caller must deliver (0 = any). The last frame may be shorter.</summary>
    public int FrameSize => Par.FrameSize;
    /// <summary>AVFrame.quality of the following frames, for filters that use an encoder; null = the global quality.</summary>
    internal int? FrameQuality { get; set; }
    /// <summary>All AVCodecContext.stats_out text so far, of an encoder running with -pass 1.</summary>
    public virtual string? StatsOut => null;

    protected abstract void Encode(Frame frame);
    protected virtual void Drain() { }
    /// <summary>AVCodecContext.sample_aspect_ratio changes after the encoder was opened.</summary>
    internal virtual void SetSampleAspectRatio(Rational sar) => Par.SampleAspectRatio = sar;

    public void Send(Frame frame) => Encode(frame);
    public void SendEof() => Drain();
    public bool TryReceive(Packet packet)
    {
        if (!_ready.TryDequeue(out var p)) return false;
        packet.MoveFrom(p);
        if (_free.Count < 32) _free.Push(p);
        return true;
    }

    protected Packet NewPacket() => _free.TryPop(out var p) ? p : new Packet();
    protected void Output(Packet packet) => _ready.Enqueue(packet);

    protected virtual void Dispose(bool disposing)
    {
        while (_ready.TryDequeue(out var p)) p.Dispose();
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}

public sealed record DecoderInfo(string Name, CodecId Id, Func<CodecParameters, CodecOptions, Decoder> Create)
{
    /// <summary>Opens the decoder, unless <see cref="CodecPolicy"/> blocks the codec.</summary>
    public Func<CodecParameters, CodecOptions, Decoder> Create { get; } = (par, options) =>
    {
        CodecPolicy.Demand(Id);
        if (par.CodecType == MediaType.Audio && par.ChannelLayout.Channels == 0 && !s_channelsFromStream.Contains(Name))
            throw SharpFFException.InvalidArgument("Decoder requires channel layout to be set");
        return Create(par, options);
    };

    /// <summary>The decoders with AV_CODEC_CAP_CHANNEL_CONF, which find the number of channels in the data.</summary>
    private static readonly HashSet<string> s_channelsFromStream =
    [
        "aac", "aac_fixed", "aac_latm", "ac3", "ac3_fixed", "adpcm_adx", "g722", "g726", "g726le", "adpcm_vima", "ahx", "alac", "amrnb", "amrwb",
        "atrac9", "bmv_audio", "comfortnoise", "dolby_e", "ds2", "dsicinaudio", "dss_sp", "dca", "eac3", "evrc", "flac", "g728", "gsm", "gsm_ms",
        "ilbc", "imc", "metasound", "misc4", "mlp", "mp1", "mp1float", "mp2", "mp2float", "mp3float", "mp3", "mp3adufloat", "mp3adu", "mp3on4float",
        "mp3on4", "als", "msnsiren", "mpc8", "nellymoser", "opus", "osq", "pcm_bluray", "pcm_dvd", "pcm_dvda", "qcelp", "qdm2", "qdmc", "qoa",
        "real_144", "real_288", "ralf", "rka", "s302m", "sbc", "shorten", "sipr", "siren", "speex", "tak", "truehd", "tta", "twinvq", "vorbis",
        "wavpack", "ws_snd1",
    ];
    internal bool FindsChannels => s_channelsFromStream.Contains(Name);

    /// <summary>
    /// No packet depends on another one and the C decoder has AV_CODEC_CAP_FRAME_THREADS: with -threads N, N instances take turns.
    /// </summary>
    public bool IndependentFrames { get; init; }
    /// <summary>With <see cref="IndependentFrames"/>, for codecs that may need the packet before after all.</summary>
    internal Func<CodecParameters, Threading.IPacketAnalyzer>? Analyzer { get; init; }
}

/// <param name="PixelFormats">Supported input formats in C order of preference (video), else empty.</param>
/// <param name="SampleFormats">Supported input formats in C order of preference (audio), else empty.</param>
/// <param name="SampleRates">Supported sample rates in C order; null = any.</param>
/// <param name="ChannelLayouts">Supported channel layouts in C order; null = any.</param>
public sealed record EncoderInfo(string Name, CodecId Id, Func<CodecParameters, Rational, CodecOptions, Encoder> Create,
    PixelFormat[]? PixelFormats = null, SampleFormat[]? SampleFormats = null, int[]? SampleRates = null, ChannelLayout[]? ChannelLayouts = null)
{
    /// <summary>Opens the encoder, unless <see cref="CodecPolicy"/> blocks the codec.</summary>
    public Func<CodecParameters, Rational, CodecOptions, Encoder> Create { get; } = (par, timeBase, options) =>
    {
        CodecPolicy.Demand(Id);
        return Create(par, timeBase, options);
    };

    /// <summary>Audio encoders whose block size defaults to the first input frame's size (they honour Par.FrameSize on creation).</summary>
    public bool FrameSizeFromInput { get; init; }
    /// <summary>FFCodec.color_ranges; null = any.</summary>
    public ColorRange[]? ColorRanges { get; init; }
    /// <summary>Codec.get_supported_config: colour ranges that depend on the options; replaces <see cref="ColorRanges"/>.</summary>
    public Func<CodecOptions, ColorRange[]?>? ColorRangesFor { get; init; }
    /// <summary>FFCodec.alpha_modes (1 premultiplied, 2 straight); null = any.</summary>
    public int[]? AlphaModes { get; init; }
    /// <summary>AVCodec chroma_locations (AVCHROMA_LOC_*); null = any.</summary>
    public int[]? ChromaLocations { get; init; }
    /// <summary>Chroma locations for the pixel format that was asked for (None if there was none); replaces <see cref="ChromaLocations"/>.</summary>
    public Func<PixelFormat, int[]?>? ChromaLocationsFor { get; init; }
    /// <summary>FFCodec.supported_framerates; null = any.</summary>
    public Rational[]? FrameRates { get; init; }
}

/// <summary>Codec lookup. Each codec family adds itself in its own Register method, called from <see cref="Registration"/>.</summary>
public static class CodecRegistry
{
    private static readonly List<DecoderInfo> s_decoders = [];
    private static readonly List<EncoderInfo> s_encoders = [];

    static CodecRegistry()
    {
        Registration.RegisterAll();
        CodecPackages.Register();
    }

    /// <summary>Set by the AAC package, for the parser of DRA, which can have the same extension.</summary>
    internal static Func<int, Aac.IStereoReader>? CreateStereoReader { get; set; }

    public static void Add(DecoderInfo d) => s_decoders.Add(d);
    public static void Add(EncoderInfo e) => s_encoders.Add(e);
    public static IReadOnlyList<DecoderInfo> Decoders => s_decoders;
    public static IReadOnlyList<EncoderInfo> Encoders => s_encoders;
    public static DecoderInfo? FindDecoder(CodecId id) => s_decoders.Find(d => d.Id == id);
    public static DecoderInfo? FindDecoder(string name) => s_decoders.Find(d => d.Name == name);
    public static EncoderInfo? FindEncoder(CodecId id) => s_encoders.Find(e => e.Id == id);
    public static EncoderInfo? FindEncoder(string name) => s_encoders.Find(e => e.Name == name);

    /// <summary>The end of an error message about a codec that is not there: names the package that has it.</summary>
    internal static string MissingHint(CodecId id) =>
        CodecPackages.Of(id) is { } package ? $". It is in the package {package}: add that{(id == CodecId.Hevc ? " and call HevcCodec.Register()" : "")}" : "";
    internal static string MissingHint(string name) => MissingHint(name switch
    {
        "libkvazaar" => CodecId.Hevc, "libopenh264" => CodecId.H264, "libvpx-vp9" => CodecId.Vp9, "dca" => CodecId.Dts, "aac_fixed" => CodecId.Aac, "ac3_fixed" => CodecId.Ac3,
        _ => CodecDescriptors.FromName(name)?.Id ?? CodecId.None,
    });

    public static Decoder CreateDecoder(CodecParameters par, CodecOptions? options = null)
    {
        var d = FindDecoder(par.CodecId) ?? throw new SharpFFException(ErrorCode.DecoderNotFound, $"no decoder for {CodecDescriptors.GetName(par.CodecId)}{MissingHint(par.CodecId)}");
        options ??= [];
        return d.IndependentFrames && options.FrameThreads && options.Threads > 1
            ? new Threading.IndependentFrameDecoder(d, par, options) : d.Create(par, options);
    }
}
