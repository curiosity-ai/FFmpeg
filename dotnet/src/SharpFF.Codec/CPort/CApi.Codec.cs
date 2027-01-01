// The parts of libavcodec/avcodec.h, codec_internal.h and libavutil/frame.h that translated codecs use (LGPL-2.1-or-later).
#pragma warning disable CS8618, CS0649
using SharpFF.Util;

namespace SharpFF.Codec.CPort;

internal delegate int CodecInit(AVCodecContext avctx);
internal delegate int CodecDecode(AVCodecContext avctx, AVFrame frame, ref int got, AVPacket pkt);
internal delegate int CodecReceiveFrame(AVCodecContext avctx, AVFrame frame);
internal delegate int CodecEncode(AVCodecContext avctx, AVPacket pkt, AVFrame frame, ref int got);
internal delegate void CodecFlush(AVCodecContext avctx);

internal sealed class AVCodec { public string name, long_name; public int type, id, capabilities, max_lowres; internal bool IsEncoder; public AVOption[]? options; }
internal sealed class FFCodec_cb { public CodecDecode decode; public CodecReceiveFrame receive_frame; public CodecEncode encode; }
internal sealed class FFCodecDefault : ICStruct { public string? key, value; public void Clear() { } }

internal sealed class FFCodec
{
    public AVCodec p;
    public uint caps_internal, is_decoder, color_ranges, alpha_modes, cb_type;
    public Func<object> new_priv;
    public SPtr<FFCodecDefault> defaults;
    public CodecInit init, close;
    public FFCodec_cb cb;
    public CodecFlush flush;
    public string bsfs;
    public PU32 codec_tags;
    public PS32 pix_fmts, supported_samplerates, sample_fmts, chroma_locations;
    public SPtr<AVRational> supported_framerates;
    public SPtr<AVChannelLayout> ch_layouts;
    public AVOption[] options;
    public Delegate? update_thread_context, get_supported_config;
}

internal struct OptionValue { public long i64; public double dbl; public string? str; public AVRational q; }

/// <summary>AVOption with a setter instead of a field offset. Rows of type CONST name the values of a unit.</summary>
internal sealed record AVOption(string Name, string Type, object? Default, string? Unit, Action<object, OptionValue>? Set)
{
    /// <summary>The range, if it is checked.</summary>
    public double Min { get; init; } = double.NegativeInfinity;
    public double Max { get; init; } = double.PositiveInfinity;

    public static void Apply(AVOption[]? table, object priv, IReadOnlyDictionary<string, string> given)
    {
        if (table is null) return;
        foreach (var o in table)
        {
            if (o.Set is null) continue;
            var v = new OptionValue();
            if (given.TryGetValue(o.Name, out var s))
            {
                v = Parse(table, o, s);
                double n = o.Type == "VIDEO_RATE" ? (double)v.q.num / v.q.den : v.dbl;
                if (o.Type is not ("STRING" or "BINARY" or "COLOR" or "IMAGE_SIZE" or "FLAGS" or "BOOL") && !(n >= o.Min && n <= o.Max)) throw new SharpFFException(ErrorCode.OutOfRange, $"Value {s} for parameter '{o.Name}' out of range [{o.Min} - {o.Max}]");
            }
            else if (o.Default is string d) v = o.Type is "STRING" or "BINARY" or "COLOR" ? new() { str = d } : Parse(table, o, d);
            else v = new() { i64 = o.Default is double x ? (long)x : Convert.ToInt64(o.Default ?? 0), dbl = Convert.ToDouble(o.Default ?? 0) };
            o.Set(priv, v);
        }
    }

    private static OptionValue Parse(AVOption[] table, AVOption o, string s)
    {
        switch (o.Type)
        {
            case "STRING" or "BINARY" or "COLOR" or "CHLAYOUT": return new() { str = s };
            case "IMAGE_SIZE": return new() { q = ParseUtils.VideoSize(s) is var (w, h) ? new(w, h) : default };
            case "VIDEO_RATE": return new() { q = (AVRational)ParseUtils.VideoRate(s) };
            case "RATIONAL" when s.AsSpan().IndexOfAny('/', ':') is > 0 and var at && int.TryParse(s.AsSpan(0, at), out int n) && int.TryParse(s.AsSpan(at + 1), out int m):
                return new() { q = new(n, m), dbl = m == 0 ? double.NaN : (double)n / m };
            case "RATIONAL":
            {
                double d = Number(table, o, s);
                return new() { dbl = d, q = (int)d == d ? new((int)d, 1) : Rational.FromDouble(d, 1 << 24) is { Num: not 0, Den: not 0 } q ? (AVRational)q : (AVRational)Rational.FromDouble(d, int.MaxValue) };
            }
            case "DURATION":
            {
                long us = ParseUtils.Duration(s);
                return new() { i64 = us, dbl = us };
            }
            case "PIXEL_FMT": return new() { i64 = int.TryParse(s, out int f) ? f : (int)PixelFormats.FromName(s) };
            case "SAMPLE_FMT": return new() { i64 = (int)SampleFormats.FromName(s) };
        }
        if (o.Type == "BOOL")
        {
            int b = new CodecOptions { [o.Name] = s }.GetBool(o.Name, 0, o.Min < 0);
            return new() { i64 = b, dbl = b };
        }
        if (o.Type != "FLAGS")
        {
            if (o.Type == "INT64" && long.TryParse(s, out long exact)) return new() { i64 = exact, dbl = exact };
            double d = Number(table, o, s);
            return new() { i64 = (long)Math.Round(d), dbl = d };
        }
        // a list: "a+b-c", and "+a" or "-a" change the default
        long flags = o.Default is string ? 0 : Convert.ToInt64(o.Default ?? 0);
        for (int i = 0; i < s.Length;)
        {
            char cmd = s[i] is '+' or '-' ? s[i++] : '\0';
            int n = s.AsSpan(i).IndexOfAny('+', '-');
            var item = n < 0 ? s[i..] : s.Substring(i, n);
            i += item.Length;
            double d = Number(table, o, item);
            if (!(d >= -1.5 && d <= uint.MaxValue + 0.5) || ((long)Math.Round(d * 256) & 255) != 0)
                throw new SharpFFException(ErrorCode.OutOfRange, $"Value {item} for parameter '{o.Name}' is not a valid set of 32bit integer flags");
            long bits = (uint)(long)Math.Round(d);
            flags = cmd == '+' ? flags | bits : cmd == '-' ? flags & ~bits : bits;
        }
        return new() { i64 = flags, dbl = flags };
    }

    /// <summary>A name of the unit or an expression of them, as set_string_number.</summary>
    private static double Number(AVOption[] table, AVOption o, string s)
    {
        var names = new List<string>();
        var values = new List<double>();
        foreach (var c in table)
        {
            if (c.Set is not null || o.Unit is null || c.Unit != o.Unit) continue;
            if (c.Name == s) return Convert.ToDouble(c.Default); // also a name that is a number: codec2 has modes such as 1300
            names.Add(c.Name);
            values.Add(Convert.ToDouble(c.Default));
        }
        names.AddRange("default", "max", "min", "none", "all");
        values.AddRange(o.Default is string or null ? 0 : Convert.ToDouble(o.Default), o.Max, o.Min, 0, -1);
        return Expr.Evaluate(s, names.ToArray(), values.ToArray());
    }
}

internal sealed class AVChannelLayout_u { public ulong mask; }
internal sealed class AVChannelLayout : ICStruct<AVChannelLayout>
{
    public int order, nb_channels;
    public AVChannelLayout_u u = new();
    public void CopyFrom(AVChannelLayout o) => (order, nb_channels, u.mask) = (o.order, o.nb_channels, o.u.mask);
    public void Clear() { order = nb_channels = 0; u.mask = 0; }
    internal ChannelLayout Layout => order == 1 ? ChannelLayout.FromMask(u.mask) : ChannelLayout.Unspecified(nb_channels);
    internal void Set(ChannelLayout l) => (order, nb_channels, u.mask) = (l.Order == ChannelOrder.Native ? 1 : 0, l.Channels, l.Order == ChannelOrder.Native ? l.Mask : 0);
}

internal sealed class AVDictionary { public readonly List<KeyValuePair<string, string>> Items = []; public int Version; }
internal sealed class AVDictionaryEntry { public PS8 key, value; public int Index; }

internal sealed class AVBufferRef
{
    public PU8 data;
    public ulong size;
    internal RefBuffer? Ref;
    /// <summary>Coded bitstream fragments that point into the buffer.</summary>
    internal int Users;

    [ThreadStatic] private static Stack<AVBufferRef>? t_free;
    [ThreadStatic] private static Stack<RefBuffer>? t_dead;
    private const int Kept = 256;

    /// <summary>A reference to a pooled buffer; the count of <paramref name="b"/> goes to it.</summary>
    internal static AVBufferRef Take(RefBuffer? b, PU8 data, ulong size)
    {
        if (t_free is null || !t_free.TryPop(out var r)) r = new();
        (r.Ref, r.data, r.size) = (b, data, size);
        return r;
    }

    /// <summary>av_buffer_unref. As in C, every reference has one owner, so the object can be used again.</summary>
    internal static void Drop(ref AVBufferRef r)
    {
        if (r is { Ref: { } b } x)
        {
            x.Ref = null;
            Release(b);
            Free(x);
        }
        r = null!;
    }

    /// <summary>Keeps an object that nothing refers to any more.</summary>
    internal static void Free(AVBufferRef r)
    {
        (r.Ref, r.data, r.size, r.Users) = (null, default, 0, 0);
        if ((t_free ??= new()).Count < Kept) t_free.Push(r);
    }

    internal static RefBuffer Rent(int size)
    {
        var dead = Spare();
        return RefBuffer.Rent(size, ref dead);
    }
    internal static void Release(RefBuffer b)
    {
        if (b.ReleaseLast()) Keep(b);
    }
    internal static RefBuffer? Spare() => t_dead is not null && t_dead.TryPop(out var b) ? b : null;
    internal static void Keep(RefBuffer b) { if ((t_dead ??= new()).Count < Kept) t_dead.Push(b); }
}

internal sealed class AVFrame : ICStruct
{
    public SPtr<PU8> data = SPtr<PU8>.New(8), extended_data;
    public PS32 linesize = PS32.New(8);
    public RefBuffer?[] Buffers = new RefBuffer?[8];
    public int width, height, nb_samples, format, pict_type, flags, repeat_pict, quality, sample_rate, color_range, color_primaries, color_trc, colorspace, chroma_location, alpha_mode, decode_error_flags;
    public ulong crop_top, crop_bottom, crop_left, crop_right;
    public AVRational sample_aspect_ratio, time_base;
    public long pts, pkt_dts, best_effort_timestamp, duration;
    /// <summary>Position and size of the packet, which C programs pass on with AV_CODEC_FLAG_COPY_OPAQUE.</summary>
    internal long PacketPosition = -1;
    internal int PacketSize = -1;
    public AVChannelLayout ch_layout = new();
    public AVDictionary metadata;
    public object opaque;
    internal List<AVFrameSideData>? Side;
    /// <summary>The frame that an encoder was given.</summary>
    internal Frame? Source;
    public AVDownmixInfo? Downmix;
    /// <summary>AV_FRAME_DATA_SKIP_SAMPLES.</summary>
    public byte[]? Trim;
    internal bool IsClone;
    public AVFrame() { extended_data = data; Reset(); }
    public void Clear() => CLib.av_frame_unref(this);

    internal void Reset()
    {
        width = height = nb_samples = pict_type = flags = repeat_pict = quality = sample_rate = color_range = chroma_location = alpha_mode = 0;
        crop_top = crop_bottom = crop_left = crop_right = 0;
        color_primaries = color_trc = colorspace = 2;
        format = -1;
        sample_aspect_ratio = time_base = new(0, 1);
        pts = pkt_dts = best_effort_timestamp = FFConst.NoPts;
        duration = 0;
        PacketPosition = PacketSize = -1;
        (Side, Downmix, Trim) = (null, null, null);
        ch_layout.Clear();
        data.Clear(data.A.Length);
        linesize.Clear(8);
        metadata = null!;
        opaque = null!;
        Source = null;
    }

    internal void CopyProps(AVFrame s)
    {
        (Trim, alpha_mode, PacketPosition, PacketSize) = (s.Trim, s.alpha_mode, s.PacketPosition, s.PacketSize);
        (pict_type, flags, repeat_pict, quality, sample_rate, color_range, color_primaries, color_trc, colorspace, chroma_location) =
            (s.pict_type, s.flags, s.repeat_pict, s.quality, s.sample_rate, s.color_range, s.color_primaries, s.color_trc, s.colorspace, s.chroma_location);
        (crop_top, crop_bottom, crop_left, crop_right) = (s.crop_top, s.crop_bottom, s.crop_left, s.crop_right);
        (sample_aspect_ratio, time_base, pts, pkt_dts, best_effort_timestamp, duration, metadata, opaque) =
            (s.sample_aspect_ratio, s.time_base, s.pts, s.pkt_dts, s.best_effort_timestamp, s.duration, s.metadata, s.opaque);
        Side = s.Side is null ? null : [.. s.Side];
    }

    internal void Planes(int n)
    {
        if (data.A.Length < n) { data = SPtr<PU8>.New(n); Buffers = new RefBuffer?[n]; }
        extended_data = data;
    }
}

internal sealed class AVPacketSideData { public PU8 data; public ulong size; public int type; }

internal sealed class AVPacket : ICStruct
{
    public PU8 data;
    public int size, flags, stream_index;
    public long pts = FFConst.NoPts, dts = FFConst.NoPts, duration, pos = -1;
    public AVRational time_base = new(0, 1);
    public SPtr<AVPacketSideData> side_data;
    public int side_data_elems;
    public object opaque;
    /// <summary>Set by bitstream filters.</summary>
    public AVBufferRef buf;
    /// <summary>av_new_packet takes the data from the buffer pool.</summary>
    internal bool Pooled;
    public List<SideData>? Side;
    /// <summary>Set for the packet of a demuxer adapter: av_new_packet may reuse this buffer, because the adapter copies the data out.</summary>
    public byte[]? Spare;
    /// <summary>The data belongs to this packet alone and goes back to the heap with it.</summary>
    public bool Owned;
    /// <summary>An encoder's output packet, from which ff_get_encode_buffer takes the memory.</summary>
    internal Packet? Target;
    /// <summary>The packet of the port that owns the data, if any.</summary>
    public Packet? Owner;
    public void Clear() => CLib.av_packet_unref(this);
    public void CopyFrom(AVPacket o) { CLib.av_packet_copy_props(this, o); (data, size, Owner) = (o.data, o.size, o.Owner); Owned = false; }
}

internal sealed class AVCodecInternal { public AVPacket in_pkt = new(), last_pkt_props = new(); public object pool; public int pad_samples, skip_samples, draining; public byte[]? Trim; }

internal sealed class AVCodecContext
{
    public object priv_data, opaque;
    public AVCodec codec;
    public FFCodec FF;
    public AVCodecInternal @internal = new();
    public int codec_type, codec_id;
    public uint codec_tag;
    public PU8 extradata;
    public int extradata_size;
    public int width, height, coded_width, coded_height, pix_fmt = -1, sw_pix_fmt = -1, lowres, has_b_frames, profile = -99, level = -99, flags, flags2, err_recognition, skip_frame, skip_loop_filter, skip_idct, skip_alpha;
    public int bits_per_coded_sample, bits_per_raw_sample, block_align, frame_size, sample_rate, sample_fmt = -1, request_sample_fmt = -1, thread_count = 1, active_thread_type, thread_type, slices, debug, idct_algo, dct_algo,
        strict_std_compliance, workaround_bugs, initial_padding, seek_preroll, field_order, color_range, color_primaries = 2, color_trc = 2, colorspace = 2, chroma_sample_location, alpha_mode, ticks_per_frame = 1, delay,
        gop_size = 12, max_b_frames, qmin = 2, qmax = 31, max_qdiff = 3, global_quality, compression_level = -1, trellis, mb_decision, me_cmp, me_sub_cmp, me_range, dia_size, keyint_min = 25, refs = 1, cutoff, skip_top, skip_bottom,
        discard_damaged_percentage = 95, mb_lmin, mb_lmax, properties, audio_service_type;
    public readonly AVPacket Queued = new();
    public long bit_rate, rc_max_rate, bit_rate_tolerance, max_pixels = int.MaxValue, max_samples = int.MaxValue, frame_num;
    public AVRational time_base = new(0, 1), pkt_timebase = new(0, 1), framerate = new(0, 1), sample_aspect_ratio = new(0, 1);
    public AVChannelLayout ch_layout = new();
    public Stack<byte[]>?[] Pools = new Stack<byte[]>?[4];
    public (int, int, int) PoolKey;
    /// <summary>The decoder of the port behind a context that a codec opened itself.</summary>
    public Decoder? Inner;
    public Packet? InnerPacket;
    public Frame? InnerFrame;
    public bool InnerEof;
    internal CodecOptions? InnerOptions;
    public int apply_cropping;

    public int execute<T>(AVCodecContext c, Func<AVCodecContext, object, int> f, SPtr<T> arg, PS32 ret, int count, int size) where T : class
    {
        for (int i = 0; i < count; i++) { int r = f(c, arg[i]); if (!ret.IsNull) ret[i] = r; }
        return 0;
    }
    public int execute2(AVCodecContext c, Func<AVCodecContext, object, int, int, int> f, object? arg, PS32 ret, int count)
    {
        for (int i = 0; i < count; i++) { int r = f(c, arg!, i, 0); if (!ret.IsNull) ret[i] = r; }
        return 0;
    }
}

internal sealed class AVComponentDescriptor { public int plane, step, offset, shift, depth; }
internal sealed class AVPixFmtDescriptor
{
    public string name = "";
    public int nb_components, log2_chroma_w, log2_chroma_h;
    public ulong flags;
    public SPtr<AVComponentDescriptor> comp;
}
