// The libavformat structures that translated demuxers and muxers use, after avformat.h, internal.h, demux.h, mux.h and avio_internal.h (LGPL-2.1-or-later).
#pragma warning disable CS8618, CS8981, IDE1006
using FFmpeg.Codec;
using FFmpeg.Codec.CPort;
using FFmpeg.Util;

namespace FFmpeg.Format.CPort;

public delegate int FmtProbe(AVProbeData p);
public delegate int FmtCall(AVFormatContext s);
public delegate void FmtVoid(AVFormatContext s);
public delegate int FmtPacket(AVFormatContext s, AVPacket pkt);
public delegate int FmtSeek(AVFormatContext s, int stream, long ts, int flags);
public delegate int FmtSeek2(AVFormatContext s, int stream, long min, long ts, long max, int flags);
public delegate long FmtTimestamp(AVFormatContext s, int stream, ref long pos, long limit);

public sealed class AVInputFormat { public string name, long_name, extensions, mime_type; public int flags; public SPtr<SPtr<AVCodecTag>> codec_tag; public AVOption[]? options; }
public sealed class FFInputFormat
{
    public AVInputFormat p;
    public int raw_codec_id, flags_internal;
    public Func<object> new_priv;
    public FmtProbe read_probe;
    public FmtCall read_header, read_close;
    public FmtPacket read_packet;
    public FmtSeek read_seek;
    public FmtTimestamp read_timestamp;
    public FmtSeek2 read_seek2;
}

public sealed class AVOutputFormat { public string name, long_name, extensions, mime_type; public int flags, audio_codec, video_codec, subtitle_codec; public SPtr<SPtr<AVCodecTag>> codec_tag; public AVOption[]? options; }
public sealed class FFOutputFormat
{
    public AVOutputFormat p;
    public int flags_internal;
    public Func<object> new_priv;
    public FmtCall write_header, write_trailer, init;
    public FmtPacket write_packet;
    public FmtVoid deinit;
}

public sealed class AVCodecTag : ICStruct { public int id; public uint tag; public void Clear() => (id, tag) = (0, 0); }
public sealed class AVChapter : ICStruct { public long id, start, end; public AVRational time_base; public AVDictionary metadata; public void Clear() { } }
public sealed class AVProbeData { public PS8 filename; public PU8 buf; public int buf_size; public PS8 mime_type; }
public sealed class AVIndexEntry : ICStruct { public long pos, timestamp; public int flags, size, min_distance; public void Clear() => (pos, timestamp, flags, size, min_distance) = (0, 0, 0, 0, 0); }

/// <summary>AVIOContext over the reader or writer of the port.</summary>
public class AVIOContext
{
    public IOReader R;
    public IOWriter W;
    public int error, seekable = 1, short_seek_threshold;
    public PU8 buffer;
    public object? opaque;
    public long maxsize = -1;
    internal MemoryStream? Memory;
    public AVIOContext pub => this;
    public int eof_reached { get => R is not null && R.Eof ? 1 : 0; set { } }
}
public sealed class FFIOContext : AVIOContext, ICStruct<FFIOContext>
{
    public void Clear() => (R, W, Memory, error) = (null!, null!, null, 0);
    public void CopyFrom(FFIOContext o) => (R, W, Memory, error, seekable) = (o.R, o.W, o.Memory, o.error, o.seekable);
}

/// <summary>AVCodecParameters. Copied to and from <see cref="CodecParameters"/> when its fields change.</summary>
public sealed class AVCodecParameters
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

    private Values _last;
    private readonly record struct Values(int A, int B, uint C, int D, int E, long F, (int, int, int, int, int, int) G, (int, int, int, int, int, int, int) H, (int, int, int, int, int, int) I, (int, int, int, int) J, (int, int, ulong) K, byte[]? X);

    private Values Now() => new(codec_type, codec_id, codec_tag, extradata_size, format, bit_rate, (bits_per_coded_sample, bits_per_raw_sample, profile, level, width, height),
        (field_order, color_range, color_primaries, color_trc, color_space, chroma_location, video_delay), (sample_rate, block_align, frame_size, initial_padding, trailing_padding, seek_preroll),
        (sample_aspect_ratio.num, sample_aspect_ratio.den, framerate.num, framerate.den), (ch_layout.order, ch_layout.nb_channels, ch_layout.u.mask), extradata.A);

    /// <summary>Copies to the parameters of the port if anything changed since the last call.</summary>
    internal bool Store(CodecParameters p)
    {
        var v = Now();
        if (v == _last) return false;
        _last = v;
        CopyTo(p);
        return true;
    }

    internal void CopyTo(CodecParameters p)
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

    internal void Load(CodecParameters p)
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

public class AVStream
{
    public MediaStream M;
    public int index, id, discard, disposition, pts_wrap_bits = 33;
    public AVCodecParameters codecpar = new();
    public object priv_data;
    public AVRational time_base = new(1, 90000), sample_aspect_ratio = new(0, 1), avg_frame_rate, r_frame_rate;
    public long start_time = FFConst.NoPts, duration = FFConst.NoPts, nb_frames;
    public AVDictionary metadata;
    public AVPacket attached_pic = new();
    /// <summary>The filter that the muxer added in its init function.</summary>
    internal PacketFilter? Filter;
    private (int Id, int Disp, AVRational Tb, int Wrap, AVRational Sar, AVRational Avg, AVRational R, long Start, long Dur, long Frames, int Parse, int Meta) _last;

    private (int, int, AVRational, int, AVRational, AVRational, AVRational, long, long, long, int, int) Now() =>
        (id, disposition, time_base, pts_wrap_bits, sample_aspect_ratio, avg_frame_rate, r_frame_rate, start_time, duration, nb_frames, ((FFStream)this).need_parsing, metadata?.Version ?? 0);

    /// <summary>Passes what the demuxer changed since the last call to the stream of the port.</summary>
    internal void Store()
    {
        var self = (FFStream)this;
        self.StoreIndex();
        codecpar.Store(M.Par);
        if (self.need_context_update != 0) { self.need_context_update = 0; M.State.NeedContextUpdate = true; }
        if (self.request_probe != 0) { M.State.RequestProbe = self.request_probe; self.request_probe = 0; }
        var o = _last; var v = Now();
        if (v.Equals(o)) return;
        _last = v;
        if (id != o.Id) M.Id = id;
        if (disposition != o.Disp) M.Disposition = (Disposition)disposition;
        if (time_base.num != o.Tb.num || time_base.den != o.Tb.den || pts_wrap_bits != o.Wrap) (M.TimeBase, M.PtsWrapBits) = (time_base, pts_wrap_bits);
        if (sample_aspect_ratio.num != o.Sar.num || sample_aspect_ratio.den != o.Sar.den) M.SampleAspectRatio = sample_aspect_ratio;
        if (avg_frame_rate.num != o.Avg.num || avg_frame_rate.den != o.Avg.den) M.AvgFrameRate = avg_frame_rate;
        if (r_frame_rate.num != o.R.num || r_frame_rate.den != o.R.den) M.RealFrameRate = r_frame_rate;
        if (start_time != o.Start) M.StartTime = start_time;
        if (duration != o.Dur) M.Duration = duration;
        if (nb_frames != o.Frames) M.FrameCount = nb_frames;
        if (self.need_parsing != o.Parse) M.NeedParsing = (ParseMode)self.need_parsing;
        if (metadata is not null && metadata.Version != o.Meta) CLibFormat.StoreMetadata(metadata, M.Metadata);
    }
}

public sealed class FFStream : AVStream
{
    public AVStream pub => this;
    public int need_parsing, need_context_update, request_probe;
    public long cur_dts { get => M.State.CurDts; set => M.State.CurDts = value; }
    public long first_dts { get => M.State.FirstDts; set => M.State.FirstDts = value; }
    public long start_skip_samples { get => M.State.StartSkipSamples; set => M.State.StartSkipSamples = value; }
    public long first_discard_sample { get => M.State.FirstDiscardSample; set => M.State.FirstDiscardSample = value; }
    public long last_discard_sample { get => M.State.LastDiscardSample; set => M.State.LastDiscardSample = value; }
    public int skip_samples { get => M.State.SkipSamples; set => M.State.SkipSamples = value; }

    private AVIndexEntry[] _ix = [];
    private int _n;
    private bool _own;

    /// <summary>The index as an array of objects. New entries at the end of the stream's index are appended to it; other changes rebuild it.</summary>
    public SPtr<AVIndexEntry> index_entries
    {
        get
        {
            if (_own) return new(_ix);
            var ix = M.State.Index;
            if (ix.Count == 0) { _n = 0; return default; }
            if (_n > ix.Count || _n > 0 && (_ix[_n - 1].timestamp != ix[_n - 1].Timestamp || _ix[_n - 1].pos != ix[_n - 1].Pos)) _n = 0;
            if (_ix.Length < ix.Count) Array.Resize(ref _ix, ix.Count + ix.Count / 2 + 16);
            for (; _n < ix.Count; _n++)
            {
                ref var e = ref ix[_n];
                var o = _ix[_n] ??= new();
                (o.pos, o.timestamp, o.size, o.min_distance, o.flags) = (e.Pos, e.Timestamp, e.Size, e.MinDistance, (int)e.Flags);
            }
            return new(_ix);
        }
        set { _ix = value.A; _n = _ix.Length; _own = true; }
    }
    private int _count;
    public int nb_index_entries { get => _own ? _count : M.State.Index.Count; set { _count = value; _own = true; } }

    /// <summary>Moves an index that the demuxer built itself into the stream.</summary>
    internal void StoreIndex()
    {
        if (!_own || _ix.Length < _count) return;
        _own = false;
        var e = new IndexEntry[_count];
        for (int i = 0; i < _count; i++) e[i] = new() { Pos = _ix[i].pos, Timestamp = _ix[i].timestamp, Size = _ix[i].size, MinDistance = _ix[i].min_distance, Flags = (IndexFlags)_ix[i].flags };
        M.State.Index.Set(e, _count);
    }
}

/// <summary>CDemuxer passes the metadata on.</summary>
public sealed class AVProgram { public int id; public AVDictionary metadata; }

public class AVFormatContext
{
    /// <summary>Opened by another demuxer: its streams do not go to the user.</summary>
    internal bool Nested;
    internal CDemuxer Demuxer;
    internal CMuxer Muxer;
    public object priv_data;
    public AVIOContext pb;
    public SPtr<AVStream> streams;
    public uint nb_streams, nb_chapters, packet_size;
    public SPtr<AVChapter> chapters;
    public int ctx_flags, flags, event_flags, io_repositioned, strict_std_compliance, error_recognition, max_streams = 1000, audio_codec_id;
    public long duration = FFConst.NoPts, start_time = FFConst.NoPts, bit_rate, probesize = 5000000;
    public AVInputFormat iformat;
    public AVOutputFormat oformat;
    public AVDictionary metadata;
    public PS8 url;
}
public sealed class FFFormatContext : AVFormatContext
{
    public AVFormatContext pub => this;
    public AVPacket parse_pkt = new();
    public long data_offset { get => Demuxer.DataOffset; set => Demuxer.DataOffset = value; }
}
