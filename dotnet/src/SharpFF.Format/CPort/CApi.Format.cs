// The libavformat structures that translated demuxers and muxers use, after avformat.h, internal.h, demux.h, mux.h and avio_internal.h (LGPL-2.1-or-later).
#pragma warning disable CS8618, CS8981, IDE1006
using SharpFF.Codec;
using SharpFF.Codec.CPort;
using SharpFF.Util;

namespace SharpFF.Format.CPort;

internal delegate int FmtProbe(AVProbeData p);
internal delegate int FmtCall(AVFormatContext s);
internal delegate void FmtVoid(AVFormatContext s);
internal delegate int FmtPacket(AVFormatContext s, AVPacket pkt);
internal delegate int FmtSeek(AVFormatContext s, int stream, long ts, int flags);
internal delegate int FmtSeek2(AVFormatContext s, int stream, long min, long ts, long max, int flags);
internal delegate long FmtTimestamp(AVFormatContext s, int stream, ref long pos, long limit);

internal sealed class AVInputFormat { public string name, long_name, extensions, mime_type; public int flags; public SPtr<SPtr<AVCodecTag>> codec_tag; public AVOption[]? options; }
internal sealed class FFInputFormat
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

internal sealed class AVOutputFormat { public string name, long_name, extensions, mime_type; public int flags, audio_codec, video_codec, subtitle_codec; public SPtr<SPtr<AVCodecTag>> codec_tag; public AVOption[]? options; }
internal sealed class FFOutputFormat
{
    public AVOutputFormat p;
    public int flags_internal;
    public Func<object> new_priv;
    public FmtCall write_header, write_trailer, init;
    public FmtPacket write_packet;
    public FmtVoid deinit;
}

internal sealed class AVCodecTag : ICStruct { public int id; public uint tag; public void Clear() => (id, tag) = (0, 0); }
internal sealed class AVChapter : ICStruct { public long id, start, end; public AVRational time_base; public AVDictionary metadata; public void Clear() { } }
internal sealed class AVProbeData { public PS8 filename; public PU8 buf; public int buf_size; public PS8 mime_type; }
internal sealed class AVIndexEntry : ICStruct { public long pos, timestamp; public int flags, min_distance; private int _size; /* int size:30 */ public int size { get => _size; set => _size = value << 2 >> 2; } public void Clear() => (pos, timestamp, flags, size, min_distance) = (0, 0, 0, 0, 0); }

/// <summary>AVIOContext over the reader or writer of the port.</summary>
internal class AVIOContext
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
internal sealed class FFIOContext : AVIOContext, ICStruct<FFIOContext>
{
    public void Clear() => (R, W, Memory, error) = (null!, null!, null, 0);
    public void CopyFrom(FFIOContext o) => (R, W, Memory, error, seekable) = (o.R, o.W, o.Memory, o.error, o.seekable);
}

internal class AVStream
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
    private (int Id, int Disp, AVRational Tb, int Wrap, AVRational Sar, AVRational Avg, AVRational R, long Start, long Dur, long Frames, int Parse, int Meta) _last = (0, 0, default, 0, default, default, default, long.MinValue + 1, long.MinValue + 1, 0, 0, 0); // 0 as start or duration is a change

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

internal sealed class FFStream : AVStream
{
    public AVStream pub => this;
    public int need_parsing, need_context_update, request_probe;
    public long cur_dts { get => M.State.CurDts; set => M.State.CurDts = value; }
    public long first_dts { get => M.State.FirstDts; set => M.State.FirstDts = value; }
    public long start_skip_samples { get => M.State.StartSkipSamples; set => M.State.StartSkipSamples = value; }
    public long first_discard_sample { get => M.State.FirstDiscardSample; set => M.State.FirstDiscardSample = value; }
    public long last_discard_sample { get => M.State.LastDiscardSample; set => M.State.LastDiscardSample = value; }
    public int skip_samples { get => M.State.SkipSamples; set => M.State.SkipSamples = value; }

    private Cell<AVIndexEntry>[] _ix = [];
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
            if (_n > ix.Count || _n > 0 && (_ix[_n - 1].Value.timestamp != ix[_n - 1].Timestamp || _ix[_n - 1].Value.pos != ix[_n - 1].Pos)) _n = 0;
            if (_ix.Length < ix.Count) Array.Resize(ref _ix, ix.Count + ix.Count / 2 + 16);
            for (; _n < ix.Count; _n++)
            {
                ref var e = ref ix[_n];
                var o = _ix[_n].Value ??= new();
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
        for (int i = 0; i < _count; i++) e[i] = new() { Pos = _ix[i].Value.pos, Timestamp = _ix[i].Value.timestamp, Size = _ix[i].Value.size, MinDistance = _ix[i].Value.min_distance, Flags = (IndexFlags)_ix[i].Value.flags };
        M.State.Index.Set(e, _count);
    }
}

/// <summary>CDemuxer passes the metadata on.</summary>
internal sealed class AVProgram { public int id; public AVDictionary metadata; }

internal class AVFormatContext
{
    /// <summary>Opened by another demuxer: its streams do not go to the user.</summary>
    internal bool Nested;
    /// <summary>FFRawDemuxerContext.raw_packet_size</summary>
    internal int RawPacketSize = 1024;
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
internal sealed class FFFormatContext : AVFormatContext
{
    public AVFormatContext pub => this;
    public AVPacket parse_pkt = new();
    public long data_offset { get => Demuxer.DataOffset; set => Demuxer.DataOffset = value; }
}
