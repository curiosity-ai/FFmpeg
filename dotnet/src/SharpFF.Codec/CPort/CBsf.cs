// The libavcodec structures and functions that translated bitstream filters use, after bsf.h, bsf_internal.h, codec_par.h, packet.c and refstruct.h (LGPL-2.1-or-later).
#pragma warning disable CS8618, CS8981, IDE1006
using SharpFF.Util;

namespace SharpFF.Codec.CPort;

/// <summary>AVCodecParameters. Copied to and from <see cref="CodecParameters"/> when its fields change.</summary>
internal sealed class AVCodecParameters : ICStruct
{
    public int codec_type = -1, codec_id;
    public uint codec_tag;
    public PU8 extradata;
    public int extradata_size;
    public int format = -1;
    public long bit_rate;
    public int bits_per_coded_sample, bits_per_raw_sample, profile = -99, level = -99, width, height, field_order, color_range, color_primaries = 2, color_trc = 2, color_space = 2, chroma_location, video_delay,
        sample_rate, block_align, frame_size, initial_padding, trailing_padding, seek_preroll;
    public AVRational sample_aspect_ratio = new(0, 1), framerate = new(0, 1);
    public AVChannelLayout ch_layout = new();
    /// <summary>Only filled for bitstream filters.</summary>
    public SPtr<AVPacketSideData> coded_side_data;
    public int nb_coded_side_data;

    public void Clear() => Load(new());
    private Values _last;
    private readonly record struct Values(int A, int B, uint C, int D, int E, long F, (int, int, int, int, int, int) G, (int, int, int, int, int, int, int) H, (int, int, int, int, int, int) I, (int, int, int, int) J, (int, int, ulong) K, byte[]? X);

    private Values Now() => new(codec_type, codec_id, codec_tag, extradata_size, format, bit_rate, (bits_per_coded_sample, bits_per_raw_sample, profile, level, width, height),
        (field_order, color_range, color_primaries, color_trc, color_space, chroma_location, video_delay), (sample_rate, block_align, frame_size, initial_padding, trailing_padding, seek_preroll),
        (sample_aspect_ratio.num, sample_aspect_ratio.den, framerate.num, framerate.den), (ch_layout.order, ch_layout.nb_channels, ch_layout.u.mask), extradata.A);

    /// <summary>Copies to the parameters of the port if anything changed since the last call.</summary>
    public bool Store(CodecParameters p)
    {
        var v = Now();
        if (v == _last) return false;
        _last = v;
        CopyTo(p);
        return true;
    }

    public void CopyTo(CodecParameters p)
    {
        (p.CodecType, p.CodecId, p.CodecTag, p.BitRate) = ((MediaType)codec_type, (CodecId)codec_id, codec_tag, bit_rate);
        p.ExtraData = extradata.IsNull || extradata_size <= 0 ? [] : extradata.Bytes(extradata_size).ToArray();
        (p.BitsPerCodedSample, p.BitsPerRawSample, p.Profile, p.Level, p.Width, p.Height) = (bits_per_coded_sample, bits_per_raw_sample, profile, level, width, height);
        (p.FieldOrder, p.ColorRange, p.ColorPrimaries, p.ColorTransfer, p.ColorSpace, p.ChromaLocation, p.VideoDelay) = ((FieldOrder)field_order, (ColorRange)color_range, color_primaries, color_trc, color_space, chroma_location, video_delay);
        (p.SampleRate, p.BlockAlign, p.FrameSize, p.InitialPadding, p.TrailingPadding, p.SeekPreroll) = (sample_rate, block_align, frame_size, initial_padding, trailing_padding, seek_preroll);
        (p.SampleAspectRatio, p.FrameRate) = (sample_aspect_ratio, framerate);
        if (codec_type == 1) p.SampleFormat = (SampleFormat)format; else p.PixelFormat = (PixelFormat)format;
        p.ChannelLayout = ch_layout.order == 1 ? ChannelLayout.FromMask(ch_layout.u.mask) : ChannelLayout.Unspecified(ch_layout.nb_channels);
    }

    public void Load(CodecParameters p)
    {
        (codec_type, codec_id, codec_tag, bit_rate) = ((int)p.CodecType, (int)p.CodecId, p.CodecTag, p.BitRate);
        extradata = default;
        extradata_size = p.ExtraData.Length;
        if (extradata_size > 0) { extradata = PU8.Alloc(extradata_size); p.ExtraData.CopyTo(extradata.A, 0); }
        (bits_per_coded_sample, bits_per_raw_sample, profile, level, width, height) = (p.BitsPerCodedSample, p.BitsPerRawSample, p.Profile, p.Level, p.Width, p.Height);
        (field_order, color_range, color_primaries, color_trc, color_space, chroma_location, video_delay) = ((int)p.FieldOrder, (int)p.ColorRange, p.ColorPrimaries, p.ColorTransfer, p.ColorSpace, p.ChromaLocation, p.VideoDelay);
        (sample_rate, block_align, frame_size, initial_padding, trailing_padding, seek_preroll) = (p.SampleRate, p.BlockAlign, p.FrameSize, p.InitialPadding, p.TrailingPadding, p.SeekPreroll);
        (sample_aspect_ratio, framerate) = (p.SampleAspectRatio, p.FrameRate);
        format = codec_type == 1 ? (int)p.SampleFormat : (int)p.PixelFormat;
        (ch_layout.order, ch_layout.nb_channels, ch_layout.u.mask) = p.ChannelLayout.Order == ChannelOrder.Native ? (1, p.ChannelLayout.Channels, p.ChannelLayout.Mask) : (0, p.ChannelLayout.Channels, 0UL);
    }
}

internal delegate int BsfCall(AVBSFContext ctx);
internal delegate int BsfFilter(AVBSFContext ctx, AVPacket pkt);
internal delegate void BsfVoid(AVBSFContext ctx);

internal sealed class AVBitStreamFilter { public string name; public PS32 codec_ids; public AVOption[]? options; }
internal sealed class FFBitStreamFilter
{
    public AVBitStreamFilter p;
    public Func<object> new_priv;
    public BsfCall init;
    public BsfFilter filter;
    public BsfVoid close, flush;
}

internal sealed class AVBSFContext
{
    public AVBitStreamFilter filter;
    public object priv_data;
    public AVCodecParameters par_in = new(), par_out = new();
    public AVRational time_base_in, time_base_out;
    /// <summary>The packet that was sent and not fetched yet.</summary>
    internal readonly AVPacket Input = new() { Pooled = true };
    internal bool HasInput, Eof;
}


/// <summary>
/// Base class of translated bitstream filters. Packets that are made here keep their data in pooled, reference-counted buffers
/// (<see cref="AVPacket.buf"/>), other memory is garbage collected.
/// </summary>
internal abstract partial class CLibBsf : CLib
{
    public static int ff_bsf_get_packet(AVBSFContext c, ref AVPacket pkt)
    {
        pkt = null!;
        if (!c.HasInput) return c.Eof ? AVERROR_EOF : -EAGAIN;
        pkt = av_packet_alloc();
        return ff_bsf_get_packet_ref(c, pkt);
    }
    public static int ff_bsf_get_packet_ref(AVBSFContext c, AVPacket pkt)
    {
        if (!c.HasInput) return c.Eof ? AVERROR_EOF : -EAGAIN;
        av_packet_move_ref(pkt, c.Input);
        c.HasInput = false;
        return 0;
    }
    public const int AVERROR_EOF = -541478725, EAGAIN = 11;

    // ---- packets ----
    [ThreadStatic] private static Stack<AVPacket>? t_packets;
    public new static AVPacket av_packet_alloc() => t_packets is not null && t_packets.TryPop(out var p) ? p : new() { Pooled = true };
    public new static void av_packet_free(ref AVPacket p)
    {
        if (p is not null)
        {
            av_packet_unref(p);
            if (p is { Pooled: true, Spare: null } && (t_packets ??= new()).Count < 256) t_packets.Push(p);
        }
        p = null!;
    }
    public new static void av_packet_unref(AVPacket p)
    {
        AVBufferRef.Drop(ref p.buf);
        CLib.av_packet_unref(p);
    }
    private static void Rent(AVPacket p, int size)
    {
        var b = AVBufferRef.Rent(size + 64);
        (p.buf, p.data, p.size) = (AVBufferRef.Take(b, new(b.Array), (ulong)size + 64), new(b.Array), size);
        b.Array.AsSpan(size, 64).Clear();
    }
    internal static void av_new_packet_copy(AVPacket p, PU8 data, int size)
    {
        var old = p.buf;
        Rent(p, size);
        memcpy(p.data, data, size);
        AVBufferRef.Drop(ref old);
    }
    public new static int av_new_packet(AVPacket p, int size)
    {
        if (size < 0 || size >= int.MaxValue - 64) return -22;
        if (!p.Pooled) return CLib.av_new_packet(p, size);
        av_packet_unref(p);
        Rent(p, size);
        return 0;
    }
    public new static int av_grow_packet(AVPacket p, int by)
    {
        if ((uint)by > int.MaxValue - (p.size + 64)) return -12;
        if (p.data.IsNull) { Rent(p, by); return 0; }
        int size = p.size + by;
        if (p.buf?.Ref is { IsWritable: true } b && p.data.O + size + 64 <= b.Length) p.size = size;
        else
        {
            var (old, d, n) = (p.buf!, p.data, p.size);
            Rent(p, size);
            if (n > 0) memcpy(p.data, d, n);
            AVBufferRef.Drop(ref old);
        }
        p.data.A.AsSpan(p.data.O + size, 64).Clear();
        return 0;
    }
    public new static int av_packet_make_refcounted(AVPacket p) => 0;
    public new static int av_packet_make_writable(AVPacket p)
    {
        if (p.data.IsNull || p.buf?.Ref is { IsWritable: true }) return 0;
        var (old, d, n) = (p.buf!, p.data, p.size);
        Rent(p, n);
        memcpy(p.data, d, n);
        AVBufferRef.Drop(ref old);
        return 0;
    }
    public new static int av_packet_ref(AVPacket d, AVPacket s)
    {
        (d.data, d.size) = (s.data, s.size);
        d.buf = s.buf?.Ref is { } b ? AVBufferRef.Take(b.AddRef(), s.buf.data, s.buf.size) : null!;
        return av_packet_copy_props(d, s);
    }
    public static AVPacket av_packet_clone(AVPacket s) { var d = av_packet_alloc(); av_packet_ref(d, s); return d; }
    public new static void av_packet_move_ref(AVPacket d, AVPacket s)
    {
        AVBufferRef.Drop(ref d.buf);
        (d.data, d.size, d.buf, d.flags, d.stream_index, d.pts, d.dts, d.duration, d.pos, d.time_base, d.Side) =
            (s.data, s.size, s.buf, s.flags, s.stream_index, s.pts, s.dts, s.duration, s.pos, s.time_base, s.Side);
        s.buf = null!;
        CLib.av_packet_unref(s);
    }
    public static void av_packet_side_data_remove(SPtr<AVPacketSideData> sd, ref int n, int type)
    {
        for (int i = n - 1; i >= 0; i--)
        {
            if (sd[i].type != type) continue;
            sd[i] = sd[--n];
            break;
        }
    }
    public static AVPacketSideData av_packet_side_data_get(SPtr<AVPacketSideData> sd, int n, int type)
    {
        for (int i = 0; i < n; i++) if (sd[i].type == type) return sd[i];
        return null!;
    }
    public static AVPacketSideData av_packet_side_data_new(ref SPtr<AVPacketSideData> sd, ref int n, int type, ulong size, int flags)
    {
        var d = av_packet_side_data_get(sd, n, type);
        if (d is null)
        {
            var a = SPtr<AVPacketSideData>.NewRefs(n + 1);
            for (int i = 0; i < n; i++) a[i] = sd[i];
            d = a[n++] = new() { type = type };
            sd = a;
        }
        (d.data, d.size) = (PU8.Alloc((long)size), size);
        return d;
    }

    // ---- refstruct.h: objects are garbage collected ----
    public static object av_refstruct_alloc_ext(Func<object> size, uint flags, object? opaque, object? free) => size();
    public static T av_refstruct_ref<T>(T p) => p;
    public static void av_refstruct_replace<T>(ref T d, object? s) where T : class => d = As<T>(s);
    public static PU8 av_refstruct_allocz(ulong size) => PU8.Alloc((long)size);

    // ---- buffers ----
    public static int av_buffer_is_writable(AVBufferRef b) => b.Users == 0 ? 1 : 0;

    public static int avcodec_parameters_copy(AVCodecParameters d, AVCodecParameters s)
    {
        var t = new CodecParameters();
        s.CopyTo(t);
        d.Load(t);
        (d.coded_side_data, d.nb_coded_side_data) = (s.coded_side_data, s.nb_coded_side_data);
        return 0;
    }
}

internal partial class Bsf_mpeg4_unpack_bframes
{
    // The filter keeps the buffer of a packet that it has given away, so unlike in CLib the reference must count: otherwise
    // the buffer goes back to the pool and somebody else writes into the picture.
    public new static AVBufferRef av_buffer_ref(AVBufferRef b) => AVBufferRef.Take(b.Ref?.AddRef(), b.data, b.size);
    public new static void av_buffer_unref(ref AVBufferRef b) => AVBufferRef.Drop(ref b);
}

/// <summary>Drives a translated bitstream filter (av_bsf_init, av_bsf_send_packet, av_bsf_receive_packet).</summary>
internal sealed class CBsf : IDisposable
{
    private readonly FFBitStreamFilter _f;
    private readonly AVBSFContext _c = new();
    private readonly AVPacket _out = new() { Pooled = true };

    public CodecParameters Parameters { get; }
    public Rational TimeBase => _c.time_base_out;

    /// <summary>The filters of <see cref="Registration"/>, by name.</summary>
    public static IReadOnlyDictionary<string, Func<FFBitStreamFilter>> All { get; } = Load();
    private static Dictionary<string, Func<FFBitStreamFilter>> Load()
    {
        var d = new Dictionary<string, Func<FFBitStreamFilter>>();
        Registration.RegisterBitstreamFilters(f => d[f().p.name] = f);
        foreach (var f in (ReadOnlySpan<Func<FFBitStreamFilter>>)[CLibBsf.ShowInfoFilter, CLibBsf.SideDataFilter, CLibBsf.TraceHeadersFilter, Cbs.Dts2PtsFilter]) d[f().p.name] = f;
        return d;
    }

    public CBsf(Func<FFBitStreamFilter> create, Dictionary<string, string> options, CodecParameters par, Rational tb)
    {
        _f = create();
        string name = _f.p.name;
        if (!_f.p.codec_ids.IsNull)
        {
            var id = _f.p.codec_ids;
            while (id.V != 0 && id.V != (int)par.CodecId) id++;
            if (id.V == 0) throw SharpFFException.InvalidArgument($"Codec '{CodecDescriptors.GetName(par.CodecId)}' ({(int)par.CodecId}) is not supported by the bitstream filter '{name}'.");
        }
        _c.filter = _f.p;
        _c.priv_data = _f.new_priv?.Invoke()!;
        foreach (var k in options.Keys)
            if (_f.p.options is null || !Array.Exists(_f.p.options, o => o.Name == k && o.Set is not null)) throw new SharpFFException(ErrorCode.OptionNotFound, $"Bitstream filter '{name}' has no option '{k}'");
        try { AVOption.Apply(_f.p.options, _c.priv_data, options); }
        catch (Exception e) when (e is FormatException or OverflowException) { throw new SharpFFException(e is OverflowException ? ErrorCode.OutOfRange : ErrorCode.InvalidArgument, $"{name}: {e.Message}"); }
        options.Clear();
        _c.par_in.Load(par);
        _c.par_out.Load(par);
        if (par.SideData.Count > 0)
            foreach (var p in (ReadOnlySpan<AVCodecParameters>)[_c.par_in, _c.par_out])
                (p.coded_side_data, p.nb_coded_side_data) = (SPtr<AVPacketSideData>.Of([.. par.SideData.Select(static s => new AVPacketSideData { type = s.Type, data = new([.. s.Data]), size = (ulong)s.Data.Length })]), par.SideData.Count);
        _c.time_base_in = _c.time_base_out = tb;
        if (_f.init is not null) Check(Guard(() => _f.init(_c)));
        Parameters = par.Clone();
        _c.par_out.CopyTo(Parameters);
        Parameters.SideData = [];
        for (int i = 0; i < _c.par_out.nb_coded_side_data; i++)
        {
            var s = _c.par_out.coded_side_data[i];
            Parameters.SideData.Add(new(s.type, s.data.Bytes((int)s.size).ToArray()));
        }
    }

    private int Guard(Func<int> f)
    {
        try { return f(); }
        catch (Exception e) when (e is IndexOutOfRangeException or NullReferenceException or ArgumentException or OverflowException or OutOfMemoryException or InvalidCastException) { Log.Verbose($"{_f.p.name}: {e}"); return -1094995529; }
    }

    private void Check(int ret)
    {
        if (ret >= 0) return;
        throw new SharpFFException(ret switch { -1094995529 => ErrorCode.InvalidData, -1163346256 or -38 => ErrorCode.NotSupported, -12 => ErrorCode.Failed, _ => ErrorCode.InvalidArgument }, $"{_f.p.name} ({ret})");
    }

    /// <summary>av_bsf_send_packet, which takes the packet; null at the end. Everything must have been received before.</summary>
    public void Send(Packet? p)
    {
        if (p is null) { _c.Eof = true; return; }
        var i = _c.Input;
        CLibBsf.av_packet_unref(i);
        if (p.Size > 0)
        {
            var (a, o) = p.Storage;
            var b = p.TakeBuffer();
            (i.data, i.size, i.buf) = (new(a, o), 0, AVBufferRef.Take(b, new(a), (ulong)b.Length));
        }
        (i.size, i.pts, i.dts, i.duration, i.flags, i.pos, i.stream_index, i.time_base) = (p.Size, p.Pts, p.Dts, p.Duration, (int)p.Flags, p.Position, p.StreamIndex, p.TimeBase);
        i.Side = p.SideData is { Count: > 0 } s ? [.. s] : null;
        _c.HasInput = true;
        p.Unref();
        if (p.NeedsSpare) p.GiveSpare(AVBufferRef.Spare());
    }

    /// <summary>av_bsf_receive_packet: false when more input is needed, or at the end.</summary>
    public bool TryReceive(Packet p)
    {
        while (true)
        {
            var o = _out;
            bool had = _c.HasInput;
            int ret;
            try { ret = _f.filter(_c, o); }
            catch (Exception e) when (e is IndexOutOfRangeException or NullReferenceException or ArgumentException or OverflowException or OutOfMemoryException or InvalidCastException)
            {
                Log.Verbose($"{_f.p.name}: {e}");
                CLibBsf.av_packet_unref(o);
                ret = -1094995529;
            }
            if (ret == -CLibBsf.EAGAIN && had && _c.HasInput) continue;
            if (ret is -CLibBsf.EAGAIN or CLibBsf.AVERROR_EOF) return false;
            Check(ret);
            p.Unref();
            if (o.buf?.Ref is { } b && o.data.A == b.Array && o.data.O + o.size + 64 <= b.Length)
            {
                if (p.TakeSpare() is { } dead) AVBufferRef.Keep(dead);
                p.Attach(b, o.data.O, o.size);
                AVBufferRef.Free(o.buf);
                o.buf = null!;
            }
            else if (o.size > 0) o.data.Bytes(o.size).CopyTo(p.Alloc(o.size));
            else p.Alloc(0);
            (p.Pts, p.Dts, p.Duration, p.Flags, p.Position, p.StreamIndex, p.TimeBase) = (o.pts, o.dts, o.duration, (PacketFlags)o.flags, o.pos, o.stream_index, o.time_base);
            if (o.Side is not null) foreach (var s in o.Side) p.SetSideData(s);
            CLibBsf.av_packet_unref(o);
            return true;
        }
    }

    public void Dispose()
    {
        if (_f.close is not null) Guard(() => { _f.close(_c); return 0; });
        CLibBsf.av_packet_unref(_c.Input);
        CLibBsf.av_packet_unref(_out);
    }
}
