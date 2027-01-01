// Port of decode_simple_internal (libavcodec/decode.c) and encode_simple_internal (encode.c) for translated codecs (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.CPort;

/// <summary>Runs a translated decoder behind the Decoder API.</summary>
internal sealed class CDecoder : Decoder
{
    private readonly AVCodecContext _c = new();
    private readonly CHeap _heap = new();
    private readonly AVFrame _f = new();
    private readonly AVPacket _pkt = new();
    private readonly bool _intra, _delay, _audio, _ownTrim;
    private readonly int _initialType;
    private long _lastPts = long.MinValue, _lastDts = long.MinValue, _badPts, _badDts;
    private int _drainErrors;
    private bool _open;

    /// <summary>Errors that damaged input can cause in translated code, where C reads or writes out of bounds.</summary>
    internal static bool IsDataError(Exception e) => e is IndexOutOfRangeException or ArgumentException or NullReferenceException or OverflowException or DivideByZeroException or InvalidDataException or OutOfMemoryException;

    public CDecoder(FFCodec codec, CodecParameters par, CodecOptions o) : base(par, o)
    {
        var c = _c;
        (c.FF, c.codec, c.codec_id, c.codec_type, _audio) = (codec, codec.p, (int)par.CodecId, codec.p.type, codec.p.type == 1);
        if (c.codec_id == 0) c.codec_id = codec.p.id;
        c.codec_tag = par.CodecTag;
        c.extradata = PU8.Alloc(par.ExtraData.Length);
        par.ExtraData.CopyTo(c.extradata.A, 0);
        c.extradata_size = par.ExtraData.Length;
        if (c.extradata_size == 0) c.extradata = default;
        (c.bit_rate, c.bits_per_coded_sample, c.bits_per_raw_sample, c.profile, c.level) = (par.BitRate, par.BitsPerCodedSample, par.BitsPerRawSample, par.Profile, par.Level);
        (c.width, c.height, c.coded_width, c.coded_height, c.pix_fmt) = (par.Width, par.Height, par.Width, par.Height, (int)par.PixelFormat);
        (c.sample_aspect_ratio, c.framerate, c.field_order) = (par.SampleAspectRatio, par.FrameRate, (int)par.FieldOrder);
        (c.color_range, c.color_primaries, c.color_trc, c.colorspace, c.chroma_sample_location) = ((int)par.ColorRange, par.ColorPrimaries, par.ColorTransfer, par.ColorSpace, par.ChromaLocation);
        c.alpha_mode = par.AlphaMode;
        (c.sample_rate, c.block_align, c.frame_size, c.sample_fmt) = (par.SampleRate, par.BlockAlign, par.FrameSize, (int)par.SampleFormat);
        c.ch_layout.Set(par.ChannelLayout);
        c.flags = o.GetFlags("flags", 0, GenericOptions.Flags);
        c.flags2 = o.GetFlags("flags2", 0, GenericOptions.Flags2);
        if (o.BitExact) c.flags |= 1 << 23;
        (c.skip_frame, c.skip_loop_filter, c.skip_idct) = (SkipFrame, o.Discard("skip_loop_filter"), o.Discard("skip_idct"));
        (c.err_recognition, c.strict_std_compliance) = ((int)Detect, o.Strict);
        if (!_audio)
        {
            c.idct_algo = GenericOptions.Idct(o);
            c.discard_damaged_percentage = o.DiscardDamaged;
        }
        c.pkt_timebase = PacketTimeBase;
        if (codec.new_priv is not null) c.priv_data = codec.new_priv();
        if (_audio && o.TryGetValue("request_sample_fmt", out var rf)) c.request_sample_fmt = (int)SampleFormats.FromName(rf);
        AVOption.Apply(codec.p.options, c.priv_data, o);
        _intra = CodecDescriptors.TryGet(par.CodecId) is { } d && (d.Props & CodecProps.IntraOnly) != 0;
        _initialType = _intra && !_audio ? 1 : 0;
        _delay = (codec.p.capabilities & (1 << 5)) != 0;
        _ownTrim = _audio && _delay && (codec.caps_internal & 4) != 0;
        if (!_audio && (c.width != 0 || c.height != 0) && CLib.av_image_check_size2((uint)c.width, (uint)c.height, c.max_pixels, -1, 0, null) < 0) (c.width, c.height, c.coded_width, c.coded_height) = (0, 0, 0, 0);
        if (codec.init is not null) Check(Guard(codec, static (f, c) => f.init(c)), "init");
        _open = true;
        Sync();
    }

    protected override bool HandlesSkipFrame => true;

    public override bool ParametersOnly
    {
        set
        {
            if ((_c.FF.caps_internal & CapSkipFrameFillParam) != 0) _c.skip_frame = value ? DiscardAll : SkipFrame;
        }
    }

    public override bool SetsBestEffortTimestamps => true;

    private const int CapSkipFrameFillParam = 1 << 3, DiscardAll = 48;

    private int Guard(FFCodec f, Func<FFCodec, AVCodecContext, int> run)
    {
        try { return run(f, _c); }
        catch (Exception e) when (IsDataError(e)) { Log.Verbose($"{f.p.name}: {e.GetType().Name} {e.StackTrace}"); return -1094995529; }
    }

    internal static void Check(int ret, string what)
    {
        if (ret >= 0) return;
        throw new SharpFFException(ret switch { -1094995529 => ErrorCode.InvalidData, -22 => ErrorCode.InvalidArgument, -1163346256 => ErrorCode.NotSupported, -1 => ErrorCode.Failed,
            -1128613112 => ErrorCode.DecoderNotFound, -558323010 => ErrorCode.Bug, -34 => ErrorCode.OutOfRange, -38 => ErrorCode.NotImplemented, _ => ErrorCode.InvalidData }, $"{what} failed ({ret})");
    }

    /// <summary>avcodec_parameters_from_context for what a decoder may change.</summary>
    private void Sync()
    {
        var c = _c;
        (Par.BitsPerRawSample, Par.Profile, Par.Level, Par.BitsPerCodedSample) = (c.bits_per_raw_sample, c.profile, c.level, c.bits_per_coded_sample);
        if (_audio)
        {
            (Par.SampleFormat, Par.SampleRate, Par.FrameSize, Par.BlockAlign, Par.BitRate) = ((SampleFormat)c.sample_fmt, c.sample_rate, c.frame_size, c.block_align, c.bit_rate);
            if (c.ch_layout.nb_channels != Par.ChannelLayout.Channels || Par.ChannelLayout.Order is ChannelOrder.Native or ChannelOrder.Unspecified || c.ch_layout.order == 1) Par.ChannelLayout = c.ch_layout.Layout;
            return;
        }
        (Par.PixelFormat, Par.Width, Par.Height, Par.SampleAspectRatio, Par.FieldOrder) = ((PixelFormat)c.pix_fmt, c.width, c.height, c.sample_aspect_ratio, (FieldOrder)c.field_order);
        (Par.FrameRate, Par.AlphaMode) = (c.framerate, c.alpha_mode);
        (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation, Par.VideoDelay) = ((ColorRange)c.color_range, c.color_primaries, c.color_trc, c.colorspace, c.chroma_sample_location, c.has_b_frames);
    }

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size == 0) return;
        using var heap = _heap.Enter();
        var seg = pkt.Storage;
        var p = _pkt;
        (p.data, p.size, p.pts, p.dts, p.duration, p.flags, p.pos, p.Side, p.Owner, p.stream_index) =
            (new(seg.Array, seg.Offset), pkt.Size, pkt.Pts, pkt.Dts, pkt.Duration, (int)pkt.Flags, pkt.Position, pkt.SideData, pkt, pkt.StreamIndex);
        p.side_data_elems = pkt.SideData?.Count ?? 0;
        p.side_data = default;
        if (p.side_data_elems > 0)
        {
            p.side_data = SPtr<AVPacketSideData>.New(p.side_data_elems);
            for (int i = 0; i < p.side_data_elems; i++) p.side_data[i] = new() { data = new(pkt.SideData![i].Data), size = (ulong)pkt.SideData[i].Data.Length, type = pkt.SideData[i].Type };
        }
        _c.pkt_timebase = PacketTimeBase;
        var last = _c.@internal.last_pkt_props;
        (last.pts, last.dts, last.duration, last.flags, last.size, last.pos) = (p.pts, p.dts, p.duration, p.flags, p.size, p.pos);
        if (_c.FF.cb.receive_frame is not null) { _c.InnerEof = false; CLib.av_packet_ref(_c.Queued, p); Receive(); return; }
        if (_ownTrim) _c.@internal.Trim = pkt.GetSideData(PacketSideDataType.SkipSamples)?.AsSpan().ToArray();
        if (!DecodeStep()) p.Owner = null;
        else
        {
            _rest.Ref(pkt); // the caller may release the packet before it takes all frames
            p.Owner = _rest;
        }
    }

    private readonly Packet _rest = new();

    /// <summary>One call of the decoder; true when a part of the packet is left.</summary>
    private bool DecodeStep()
    {
        var p = _pkt;
        bool got = Run(out int consumed);
        if (consumed < 0)
        {
            Sync(); // the context may already have the values of the header
            Check(consumed, _c.codec.name);
        }
        if (_c.skip_frame != 0) Sync(); // no frame brings the parameters
        if (!_audio || consumed >= p.size || consumed == 0 && !got) return false;
        p.data.O += consumed;
        p.size -= consumed;
        var last = _c.@internal.last_pkt_props;
        p.pts = p.dts = last.pts = last.dts = FFConst.NoPts;
        return true;
    }

    protected override bool DecodeRest()
    {
        if (_rest.Size == 0) return false;
        bool more = false;
        try { more = DecodeStep(); }
        finally { if (!more) DropRest(); }
        return true;
    }

    private void DropRest()
    {
        if (_rest.Size == 0) return;
        _rest.Unref();
        _pkt.Owner = null;
    }

    private void Receive()
    {
        while (true)
        {
            _f.pict_type = _initialType;
            _f.flags |= _intra ? 2 : 0;
            int ret = Guard(_c.FF, (f, c) => f.cb.receive_frame(c, _f));
            if (ret == -11 || ret == -541478725)
            {
                if (_c.skip_frame != 0) Sync();
                return;
            }
            if (ret < 0) { CLib.av_frame_unref(_f); CLib.av_packet_unref(_c.Queued); Sync(); Check(ret, _c.codec.name); }
            Emit();
        }
    }

    private bool Run(out int consumed)
    {
        int got = 0;
        _f.pict_type = _initialType;
        _f.flags |= _intra ? 2 : 0;
        try { consumed = _c.FF.cb.decode(_c, _f, ref got, _pkt); }
        catch (Exception e) when (IsDataError(e))
        {
            Log.Verbose($"{_c.codec.name}: {e}");
            (consumed, got) = (-1094995529, 0); // where C reads out of bounds
        }
        if ((_c.FF.caps_internal & 4) == 0) _f.pkt_dts = _pkt.dts; // FF_CODEC_CAP_SETS_PKT_DTS
        if (got == 0 || (_f.flags & 4) != 0 && !_audio) { CLib.av_frame_unref(_f); return got != 0; }
        // The leading skip is already attached to this frame.
        if (_f.Trim is not null && consumed < _pkt.size && _c.@internal.Trim is { Length: >= 10 } t) { t = (byte[])t.Clone(); t.AsSpan(0, 4).Clear(); _c.@internal.Trim = t; }
        // As in decode_simple_internal, a frame that comes with an error is delivered too, but without the properties of the context.
        Emit(consumed < 0);
        return true;
    }

    private void Emit(bool failed = false)
    {
        var a = _f; var c = _c;
        if (!_audio)
        {
            if (a.width == 0) a.width = c.width;
            if (a.height == 0) a.height = c.height;
        }
        if (!failed || a.format == -1) CLib.FillProps(c, a);
        Sync();
        var f = NewFrame();
        if (_audio)
        {
            (f.SampleFormat, f.SampleCount, f.SampleRate, f.ChannelLayout) = ((SampleFormat)a.format, a.nb_samples, a.sample_rate, Par.ChannelLayout.Order is ChannelOrder.Native or ChannelOrder.Unspecified || a.ch_layout.nb_channels != Par.ChannelLayout.Channels ? a.ch_layout.Layout : Par.ChannelLayout);
            if (a.Downmix is not null) (f.SideData ??= new(2)).Add(a.Downmix.ToSideData());
            int planes = f.SampleFormat.IsPlanar ? a.ch_layout.nb_channels : 1;
            for (int i = 0; i < planes; i++) f.SetPlane(i, new() { Buffer = a.Buffers[i]!.AddRef(), Offset = a.data[i].O, Stride = a.linesize[0] });
        }
        else
        {
            (f.PixelFormat, f.Width, f.Height, f.PictureType, f.SampleAspectRatio, f.RepeatPict) = ((PixelFormat)a.format, a.width, a.height, (PictureType)a.pict_type, a.sample_aspect_ratio, a.repeat_pict);
            f.AlphaMode = a.alpha_mode;
            (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) = ((ColorRange)a.color_range, a.color_primaries, a.color_trc, a.colorspace, a.chroma_location);
            for (int i = 0; i < 4 && !a.data[i].IsNull; i++)
            {
                var b = a.Buffers[i];
                if (b is null || b.Array != a.data[i].A) b = Array.Find(a.Buffers, x => x is not null && x.Array == a.data[i].A) ?? throw SharpFFException.InvalidData("frame data without a buffer");
                f.SetPlane(i, new() { Buffer = b.AddRef(), Offset = a.data[i].O, Stride = a.linesize[i] });
            }
            (f.CropLeft, f.CropRight, f.CropTop, f.CropBottom) = ((int)a.crop_left, (int)a.crop_right, (int)a.crop_top, (int)a.crop_bottom);
            f.ApplyCropping(AlignedCropping);
        }
        f.Flags = (FrameFlags)a.flags;
        f.HasDecodeErrors = a.decode_error_flags != 0;
        if (a.Side is { } side) foreach (var sd in side) (f.SideData ??= []).Add(new(sd.type, sd.data.A));
        if (a.metadata is { } md) foreach (var (k, v) in md.Items) (f.Metadata ??= [])[k] = v;
        (f.Pts, f.PktDts, f.Duration, f.PacketPosition, f.PacketSize) = (a.pts, a.pkt_dts, a.duration, a.PacketPosition, a.PacketSize);
        f.BestEffortTimestamp = failed ? FFConst.NoPts : GuessPts(a.pts, a.pkt_dts);
        MoreInPacket = _audio && _pkt.size > 0 && false;
        var (trim, discard) = (a.Trim, (a.flags & 4) != 0);
        CLib.av_frame_unref(a);
        c.frame_num++;
        if (_ownTrim)
        {
            PacketTrim = (trim, discard);
            if (c.@internal.skip_samples != 0) SkipNextSamples(c.@internal.skip_samples);
            c.@internal.skip_samples = 0;
        }
        Output(f);
    }

    private long GuessPts(long pts, long dts)
    {
        if (dts != FFConst.NoPts) { if (dts <= _lastDts) _badDts++; _lastDts = dts; }
        else if (pts != FFConst.NoPts) _lastDts = pts;
        if (pts != FFConst.NoPts) { if (pts <= _lastPts) _badPts++; _lastPts = pts; }
        else if (dts != FFConst.NoPts) _lastPts = dts;
        return (_badPts <= _badDts || dts == FFConst.NoPts) && pts != FFConst.NoPts ? pts : dts;
    }

    protected override void Drain()
    {
        using var heap = _heap.Enter();
        if (_c.FF.cb.receive_frame is not null) { _c.InnerEof = true; Receive(); return; }
        if (!_delay) return;
        _c.@internal.draining = 1;
        _c.@internal.Trim = null;
        while (true)
        {
            CLib.av_packet_unref(_pkt);
            CLib.av_packet_unref(_c.@internal.last_pkt_props);
            bool got = Run(out int r);
            if (!got && (r >= 0 || ++_drainErrors > 20)) return;
        }
    }

    protected override void ResetState()
    {
        DropRest();
        (_lastPts, _lastDts, _badPts, _badDts) = (long.MinValue, long.MinValue, 0, 0);
        (_c.@internal.draining, _c.@internal.skip_samples) = (0, 0);
        _c.FF.flush?.Invoke(_c);
    }

    protected override void Dispose(bool disposing)
    {
        if (_open && _c.FF.close is not null) Guard(_c.FF, static (f, c) => f.close(c));
        _open = false;
        CLib.av_frame_unref(_f);
        DropRest();
        base.Dispose(disposing);
    }

    /// <summary>Registers a translated decoder.</summary>
    private static readonly HashSet<string> s_options = [];

    /// <summary>Whether a registered translated codec has a private option with this name.</summary>
    public static bool HasOption(string name) => CodecRegistry.Decoders.Count > 0 && s_options.Contains(name);

    internal static void AddOptions(AVCodec c)
    {
        foreach (var o in c.options ?? []) if (o.Type != "CONST") s_options.Add(o.Name);
    }

    public static void Add(Func<FFCodec> create)
    {
        var c = create();
        AddOptions(c.p);
        CodecRegistry.Add(new DecoderInfo(c.p.name, (CodecId)c.p.id, (p, o) => new CDecoder(create(), p, o))
        {
            // AV_CODEC_CAP_FRAME_THREADS; with state between the packets, C copies it from thread to thread
            IndependentFrames = (c.p.capabilities & (1 << 12)) != 0 && c.update_thread_context is null && c.p.type == 0,
        });
    }
}

/// <summary>The names of options_table.h that translated codecs need.</summary>
internal static class GenericOptions
{
    public static readonly (string, int)[] Flags =
    [
        ("unaligned", 1), ("qscale", 1 << 1), ("mv4", 1 << 2), ("output_corrupt", 1 << 3), ("qpel", 1 << 4), ("recon_frame", 1 << 6), ("copy_opaque", 1 << 7),
        ("frame_duration", 1 << 8), ("pass1", 1 << 9), ("pass2", 1 << 10), ("loop", 1 << 11), ("gray", 1 << 13), ("psnr", 1 << 15), ("ildct", 1 << 18),
        ("low_delay", 1 << 19), ("global_header", 1 << 22), ("bitexact", 1 << 23), ("aic", 1 << 24), ("ilme", 1 << 29), ("cgop", 1 << 31),
    ];

    public static readonly (string, int)[] Flags2 =
    [
        ("fast", 1), ("noout", 1 << 2), ("local_header", 1 << 3), ("chunks", 1 << 15), ("ignorecrop", 1 << 16), ("showall", 1 << 22), ("export_mvs", 1 << 28),
        ("skip_manual", 1 << 29), ("ass_ro_flush_noop", 1 << 30), ("icc_profiles", 1 << 31), ("fixed_frame_size", 1 << 17),
    ];

    public static int Idct(CodecOptions o) => o.GetInt("idct", 0, 0, int.MaxValue, ("auto", 0), ("int", 1), ("simple", 2), ("simplemmx", 3), ("arm", 7), ("altivec", 8),
        ("simplearm", 10), ("simplearmv5te", 16), ("simplearmv6", 17), ("simpleneon", 22), ("xvid", 14), ("xvidmmx", 14), ("faani", 20), ("simpleauto", 128));

    public static int Dct(CodecOptions o) => o.GetInt("dct", 0, 0, int.MaxValue, ("auto", 0), ("fastint", 1), ("int", 2), ("mmx", 3), ("altivec", 5), ("faan", 6), ("neon", 7));
}

/// <summary>Runs a translated encoder behind the Encoder API.</summary>
internal sealed class CEncoder : Encoder
{
    private readonly AVCodecContext _c = new();
    private readonly CHeap _heap = new();
    private readonly AVFrame _f = new();
    private readonly AVPacket _pkt = new();
    private readonly bool _delay, _audio;
    private bool _open;
    private int _padding;
    private long _next = FFConst.NoPts;
    private const int FFCodecCapEofFlush = 1 << 10;

    public CEncoder(FFCodec codec, CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        var c = _c;
        codec.p.IsEncoder = true;
        Par.CodecId = (CodecId)codec.p.id;
        (c.FF, c.codec, c.codec_id, c.codec_type, _audio) = (codec, codec.p, codec.p.id, codec.p.type, codec.p.type == 1);
        (c.codec_tag, c.width, c.height, c.coded_width, c.coded_height, c.pix_fmt, c.sample_aspect_ratio) = (par.CodecTag, par.Width, par.Height, par.Width, par.Height, (int)par.PixelFormat, par.SampleAspectRatio);
        (c.sample_rate, c.sample_fmt, c.frame_size, c.block_align, c.bits_per_raw_sample) = (par.SampleRate, (int)par.SampleFormat, par.FrameSize, 0, par.BitsPerRawSample);
        (c.color_range, c.color_primaries, c.color_trc, c.colorspace, c.chroma_sample_location, c.field_order) = ((int)par.ColorRange, par.ColorPrimaries, par.ColorTransfer, par.ColorSpace, par.ChromaLocation, (int)par.FieldOrder);
        c.ch_layout.Set(par.ChannelLayout);
        c.time_base = tb;
        c.framerate = par.FrameRate;
        c.bit_rate = _audio ? 128000 : 200000;
        if (o.BitExact) c.flags |= 1 << 23;
        if (!codec.defaults.IsNull)
            for (int i = 0; i < codec.defaults.A.Length && codec.defaults[i].key is not null; i++) Generic(codec.defaults[i].key!, codec.defaults[i].value!);
        if (par.BitRate > 0) c.bit_rate = par.BitRate;
        foreach (var (k, v) in o) Generic(k, v);
        if (codec.new_priv is not null) c.priv_data = codec.new_priv();
        AVOption.Apply(codec.p.options, c.priv_data, o);
        _delay = (codec.p.capabilities & (1 << 5)) != 0;
        if (_audio && c.bits_per_raw_sample == 0) c.bits_per_raw_sample = Pcm.AudioUtil.ExactBitsPerSample((CodecId)codec.p.id);
        if (_audio && c.bits_per_raw_sample == 0) c.bits_per_raw_sample = 8 * ((SampleFormat)c.sample_fmt).BytesPerSample;
        if (codec.init is not null)
        {
            int ret;
            try { ret = codec.init(c); }
            catch (Exception e) when (CDecoder.IsDataError(e)) { Log.Verbose($"{codec.p.name}: {e}"); ret = -22; }
            CDecoder.Check(ret, codec.p.name + " init");
        }
        _open = true;
        (Par.CodecTag, Par.BitRate, Par.BitsPerCodedSample, Par.BitsPerRawSample, Par.FrameSize, Par.BlockAlign, Par.InitialPadding, Par.VideoDelay) =
            (c.codec_tag, c.bit_rate, c.bits_per_coded_sample, c.bits_per_raw_sample, c.frame_size, c.block_align, c.initial_padding, c.has_b_frames);
        (Par.Profile, Par.Level, Par.FieldOrder) = (c.profile, c.level, (FieldOrder)c.field_order);
        (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation) = ((ColorRange)c.color_range, c.color_primaries, c.color_trc, c.colorspace, c.chroma_sample_location);
        if (c.extradata_size > 0) Par.ExtraData = c.extradata.Bytes(c.extradata_size).ToArray();
    }

    /// <summary>Generic options (options_table.h).</summary>
    private void Generic(string k, string v)
    {
        var c = _c;
        switch (k)
        {
            case "b" or "ab" or "b:v" or "b:a": c.bit_rate = Options.ContainsKey(k) ? Options.GetLong(k, 0) : Bits(v); break;
            case "g": c.gop_size = Options.GetInt(k, 0); break;
            case "qscale" or "q" when double.TryParse(v, out double q): c.flags |= 2; c.global_quality = (int)(q * 118); break;
            case "global_quality": c.global_quality = Options.GetInt(k, 0); break;
            case "flags":
                c.flags |= Options.GetFlags(k, 0, GenericOptions.Flags);
                break;
            case "cutoff": c.cutoff = Options.GetInt(k, 0); break;
            case "qmin": c.qmin = Options.GetInt(k, 0); break;
            case "qmax": c.qmax = Options.GetInt(k, 0); break;
            case "keyint_min": c.keyint_min = Options.GetInt(k, 0); break;
            case "trellis": c.trellis = Options.GetInt(k, 0); break;
            case "compression_level": c.compression_level = Options.GetInt(k, 0); break;
            case "audio_service_type": c.audio_service_type = int.TryParse(v, out int st) ? st : Math.Max(0, Array.IndexOf(["ma", "ef", "vi", "hi", "di", "co", "em", "vo", "ka"], v)); break;
            case "bf": c.max_b_frames = Options.GetInt(k, 0); break;
            case "strict": c.strict_std_compliance = Options.Strict; break;
            case "slices" when !_audio: c.slices = Options.GetInt(k, 0, 0, int.MaxValue); break;
            case "profile" or "level":
                int value = v == "unknown" ? -99 : Array.Find(c.codec.options ?? [], x => x.Set is null && x.Unit == "avctx." + k && x.Name == v) is { } named ? Convert.ToInt32(named.Default) : Options.GetInt(k, -99);
                if (k == "level") c.level = value;
                else c.profile = value;
                break;
            case "me_range" when !_audio: c.me_range = Options.GetInt(k, 0); break;
            case "dct" when !_audio: c.dct_algo = GenericOptions.Dct(Options); break;
        }
        static long Bits(string v) => v.EndsWith('k') ? (long)(double.Parse(v[..^1]) * 1000) : v.EndsWith('M') ? (long)(double.Parse(v[..^1]) * 1000000) : (long)double.Parse(v);
    }

    internal override void SetSampleAspectRatio(Rational sar) => _c.sample_aspect_ratio = Par.SampleAspectRatio = sar;

    protected override void Encode(Frame f)
    {
        using var heap = _heap.Enter();
        var a = _f;
        (a.width, a.height, a.nb_samples, a.format) = (f.Width, f.Height, f.SampleCount, _audio ? (int)f.SampleFormat : (int)f.PixelFormat);
        (a.pts, a.duration, a.flags, a.sample_aspect_ratio, a.quality) = (f.Pts, f.Duration, (int)f.Flags, f.SampleAspectRatio, FrameQuality ?? _c.global_quality);
        if (_audio) { a.sample_rate = f.SampleRate; a.ch_layout.CopyFrom(_c.ch_layout); }
        a.Source = f;
        a.Side = f.SideData?.ConvertAll(static s => new AVFrameSideData { type = s.Type, data = new(s.Data), size = (ulong)s.Data.Length, Name = s.Name });
        (a.color_range, a.color_primaries, a.color_trc, a.colorspace, a.chroma_location) = ((int)f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation);
        a.Planes(f.PlaneCount);
        for (int i = 0; i < f.PlaneCount; i++)
        {
            ref var p = ref f.Planes[i];
            (a.Buffers[i], a.data[i]) = (p.Buffer!.AddRef(), new(p.Buffer.Array, p.Offset));
            if (i < 8) a.linesize[i] = p.Stride;
        }
        _padding = 0;
        if (_audio && _c.frame_size > 0 && a.nb_samples < _c.frame_size && (_c.codec.capabilities & (1 << 6)) == 0)
        {
            int unit = _c.@internal.pad_samples > 0 ? _c.@internal.pad_samples : _c.frame_size;
            _padding = (a.nb_samples + unit - 1) / unit * unit - a.nb_samples;
            if (_padding > 0)
            {
                Pad(a, a.nb_samples + _padding);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian((a.Trim = new byte[10]).AsSpan(4), _padding);
            }
        }
        Run(a);
        _c.frame_num++; // counts the frames sent, not the packets
        CLib.av_frame_unref(a);
    }

    /// <summary>pad_last_frame</summary>
    private static void Pad(AVFrame a, int total)
    {
        int n = a.nb_samples, planes = ((SampleFormat)a.format).IsPlanar ? a.ch_layout.nb_channels : 1, bytes = ((SampleFormat)a.format).BytesPerSample * (planes > 1 ? 1 : ((SampleFormat)a.format).IsPlanar ? 1 : a.ch_layout.nb_channels);
        for (int i = 0; i < planes; i++)
        {
            var d = PU8.Alloc(total * bytes);
            CLib.memcpy(d, a.data[i], n * bytes);
            if (a.format is 0 or 5) CLib.memset(d + n * bytes, 0x80, (total - n) * bytes);
            a.data[i] = d;
        }
        a.nb_samples = total;
    }

    private bool Run(AVFrame? a)
    {
        int got = 0, ret;
        var p = _pkt;
        p.Target ??= NewPacket();
        (p.data, p.size, p.pts, p.dts, p.duration, p.flags, p.Side) = (default, 0, FFConst.NoPts, FFConst.NoPts, 0, 0, null);
        try { ret = _c.FF.cb.encode(_c, p, a!, ref got); }
        catch (Exception e) when (CDecoder.IsDataError(e)) { Log.Verbose($"{_c.codec.name}: {e}"); ret = -22; }
        CDecoder.Check(ret, _c.codec.name);
        if (got == 0) return false;
        if (!_delay || a is not null && (_c.FF.caps_internal & FFCodecCapEofFlush) != 0)
        {
            SetProps(p, a!);
            if (p.pts != FFConst.NoPts) _next = p.pts + (_audio ? Samples(a!.nb_samples) : p.duration);
        }
        else if (CodecDescriptors.TryGet(Par.CodecId) is { } d && (d.Props & CodecProps.Reorder) == 0) p.dts = p.pts;
        if (a is null && _audio && p.pts == FFConst.NoPts) p.pts = p.dts = _next; // C leaves this to the muxing layer
        var o = p.Target;
        p.Target = null;
        var (array, offset) = o.Storage;
        if (p.data.A == array && !p.data.IsNull && (uint)(p.data.O - offset) + (uint)p.size <= (uint)o.Size)
        {
            o.TrimStart(p.data.O - offset);
            o.Shrink(p.size);
        }
        else p.data.Bytes(p.size).CopyTo(o.Alloc(p.size));
        (o.Pts, o.Dts, o.Duration, o.Flags, o.SideData) = (p.pts, p.dts, p.duration, (PacketFlags)p.flags, p.Side);
        if (CodecDescriptors.TryGet(Par.CodecId) is { } e2 && (e2.Props & CodecProps.IntraOnly) != 0) o.Flags |= PacketFlags.Key;
        Output(o);
        return true;
    }

    /// <summary>encode_set_packet_props</summary>
    private void SetProps(AVPacket p, AVFrame a)
    {
        (p.pts, p.duration) = (a.pts, a.duration);
        if (_audio)
        {
            if (p.pts != FFConst.NoPts) p.pts -= Samples(_c.initial_padding);
            if (p.duration == 0) p.duration = Samples(a.nb_samples - _padding);
            if (_padding > 0)
            {
                p.duration = Math.Min(p.duration + Samples(_c.initial_padding), Samples(a.nb_samples));
                int discard = Math.Max(0, _padding - _c.initial_padding);
                if (discard > 0)
                {
                    var sd = new byte[10];
                    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(sd.AsSpan(4), discard);
                    (p.Side ??= []).Add(new((int)PacketSideDataType.SkipSamples, sd));
                }
            }
        }
        p.dts = p.pts;
    }
    private long Samples(int n) => MathUtil.RescaleQ(n, new(1, _c.sample_rate), TimeBase);

    protected override void Drain() { if (_delay) while (Run(null)) { } }

    protected override void Dispose(bool disposing)
    {
        if (_open) _c.FF.close?.Invoke(_c);
        _open = false;
        base.Dispose(disposing);
    }

    /// <summary>Registers a translated encoder.</summary>
    public static void Add(Func<FFCodec> create)
    {
        var c = create();
        CDecoder.AddOptions(c.p);
        CodecRegistry.Add(new EncoderInfo(c.p.name, (CodecId)c.p.id, (p, tb, o) => new CEncoder(create(), p, tb, o),
            c.pix_fmts.IsNull ? null : [.. List(c.pix_fmts, -1).Select(static x => (PixelFormat)x)], c.sample_fmts.IsNull ? null : [.. List(c.sample_fmts, -1).Select(static x => (SampleFormat)x)],
            c.supported_samplerates.IsNull ? null : [.. List(c.supported_samplerates, 0)], c.ch_layouts.IsNull ? null : [.. c.ch_layouts.A.Select(static l => l.Value).Where(static l => l.nb_channels > 0).Select(static l => l.Layout)])
            {
                FrameSizeFromInput = c.p.type == 1 && (c.p.capabilities & 1 << 16) == 0,
                ColorRanges = c.color_ranges switch { 1 => [ColorRange.Mpeg], 2 => [ColorRange.Jpeg], 3 => [ColorRange.Mpeg, ColorRange.Jpeg], _ => null }, // both still exclude an unknown one
                AlphaModes = c.alpha_modes is 1 or 2 ? [(int)c.alpha_modes] : null,
            });
    }

    private static List<int> List(PS32 p, int end)
    {
        var r = new List<int>();
        for (; p.V != end; p++) r.Add(p.V);
        return r;
    }
}
