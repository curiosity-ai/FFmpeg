// Port of the parts of libavformat/{demux,mux,allformats}.c around the callbacks of FFInputFormat and FFOutputFormat, for translated formats (LGPL-2.1-or-later).
#pragma warning disable CS8618
using SharpFF.Codec;
using SharpFF.Codec.CPort;
using SharpFF.Util;

namespace SharpFF.Format.CPort;

/// <summary>Runs a translated demuxer behind the Demuxer API.</summary>
internal sealed class CDemuxer(FFInputFormat f) : Demuxer
{
    private const int Eagain = -11, Redo = -0x4F444552;
    private readonly FFFormatContext _s = new();
    private readonly AVPacket _pkt = new() { Spare = [] };
    private bool _open;
    private int _metaVersion;

    /// <summary>Errors that damaged input can cause in translated code, where C reads or writes out of bounds.</summary>
    private static bool IsDataError(Exception e) => e is IndexOutOfRangeException or ArgumentException or NullReferenceException or OverflowException or DivideByZeroException or OutOfMemoryException;

    public override DemuxerFlags Flags
    {
        get
        {
            int c = f.p.flags;
            var r = DemuxerFlags.None;
            if ((c & 0x80) != 0) r |= DemuxerFlags.NoTimestamps;
            if ((c & 0x100) != 0) r |= DemuxerFlags.GenericIndex;
            if ((c & 0x200) != 0) r |= DemuxerFlags.TsDiscont;
            if ((c & 0x2000) != 0) r |= DemuxerFlags.NoBinSearch;
            if ((c & 0x4000) != 0) r |= DemuxerFlags.NoGenSearch;
            if ((c & 0x8000) != 0) r |= DemuxerFlags.NoByteSeek;
            if ((c & 0x4000000) != 0) r |= DemuxerFlags.SeekToPts;
            if ((c & 8) != 0) r |= DemuxerFlags.ShowIds;
            if ((_s.ctx_flags & 1) != 0) r |= DemuxerFlags.NoHeader;
            return r;
        }
    }

    internal FFInputFormat Input => f;
    internal MediaStream AddStream() => NewStream();
    private readonly List<(AVProgram, MediaProgram)> _programs = [];
    internal AVProgram AddProgram(int id)
    {
        foreach (var (a, b) in _programs) if (b.Id == id) return a;
        var m = new MediaProgram(id);
        Programs.Add(m);
        _programs.Add((new() { id = id }, m));
        return _programs[^1].Item1;
    }
    internal void AddChapter(long id, Rational tb, long start, long end, string? title) => NewChapter(id, tb, start, end, title);

    public override void ReadHeader()
    {
        var s = _s;
        (s.Demuxer, s.iformat, s.pb, s.probesize) = (this, f.p, new FFIOContext { R = IO, seekable = IO.CanSeek ? 1 : 0 }, ProbeSize);
        var url = System.Text.Encoding.UTF8.GetBytes(Url + "\0");
        s.url = PS8.New(url.Length);
        url.CopyTo(s.url.A, 0);
        s.flags |= (int)FormatFlags;
        if (Options.BitExact) s.flags |= 0x400;
        if (f.new_priv is not null) s.priv_data = f.new_priv();
        AVOption.Apply(f.p.options, s.priv_data, Options);
        if (f.p.name is "acm" or "adx" or "amr" or "amrnb" or "amrwb" or "apac" or "bonk" or "dra" or "osq" or "sbc" or "shn" or "tak" or "wsd") s.RawPacketSize = Options.GetInt("raw_packet_size", 1024, 1, int.MaxValue);
        _open = true;
        int ret;
        try { ret = f.read_header(s); }
        catch (Exception e) when (IsDataError(e)) { Log.Verbose($"{f.p.name}: {e}"); ret = -1094995529; }
        if (ret < 0)
            throw new SharpFFException(CodeOf(ret, ErrorCode.InvalidData), $"{f.p.name}: reading the header failed ({ret})");
        Sync();
    }

    /// <summary>The code of an AVERROR; what has none of its own becomes <paramref name="other"/>.</summary>
    internal static ErrorCode CodeOf(int error, ErrorCode other) => error switch
    {
        -1 => ErrorCode.Failed, -5 => ErrorCode.IO, -12 => ErrorCode.NoMemory, -22 => ErrorCode.InvalidArgument, -27 => ErrorCode.FileTooLarge, -34 => ErrorCode.OutOfRange, -38 => ErrorCode.NotImplemented, -95 => ErrorCode.OperationNotSupported,
        -1094995529 => ErrorCode.InvalidData, -1163346256 => ErrorCode.NotSupported, -541478725 => ErrorCode.EndOfFile, -558323010 => ErrorCode.Bug, -733130664 => ErrorCode.Experimental, _ => other,
    };

    /// <summary>Passes the changes that the translated code made to its structures on to the port's objects.</summary>
    private void Sync()
    {
        var s = _s;
        for (int i = 0; i < s.nb_streams; i++) s.streams[i].Store();
        if (s.duration != FFConst.NoPts) { Duration = s.duration; s.duration = FFConst.NoPts; }
        if (s.start_time != FFConst.NoPts) { StartTime = s.start_time; s.start_time = FFConst.NoPts; }
        if (s.bit_rate != 0) { BitRate = s.bit_rate; s.bit_rate = 0; }
        if (s.packet_size != 0) PacketSize = (int)s.packet_size;
        if (s.metadata is not null && s.metadata.Version != _metaVersion)
        {
            _metaVersion = s.metadata.Version;
            CLibFormat.StoreMetadata(s.metadata, Metadata);
        }
        foreach (var (from, to) in _programs)
            if (from.metadata is not null && from.metadata.Items.Count != to.Metadata.Count) CLibFormat.StoreMetadata(from.metadata, to.Metadata);
    }

    /// <summary>AVFormatContext.packet_size.</summary>
    public int PacketSize { get; private set; }

    public override bool ReadPacket(Packet pkt)
    {
        var p = _pkt;
        var s = _s;
        for (int i = 0; i < s.nb_streams; i++) s.streams[i].discard = Streams[i].Discard ? 48 : 0;
        for (int stalled = 0; ;)
        {
            CLib.av_packet_unref(p);
            int ret;
            long pos = IO.Position;
            try { ret = f.read_packet(s, p); }
            catch (Exception e) when (IsDataError(e)) { Log.Verbose($"{f.p.name}: {e}"); ret = -1094995529; }
            Sync();
            if (ret is Redo or Eagain)
            {
                if (IO.Position == pos && ++stalled > 1000) return false;
                continue;
            }
            if (ret < 0) // the error only matters to avformat_find_stream_info without streams
                return Streams.Count == 0 && CodeOf(ret, ErrorCode.InvalidData) is not ErrorCode.EndOfFile and var code ? throw new SharpFFException(code, $"{f.p.name}: reading the first packet failed ({ret})") : false;
            break;
        }
        if ((uint)p.stream_index >= (uint)Streams.Count) return false;
        if (p.size > 0) p.data.Bytes(p.size).CopyTo(pkt.Alloc(p.size)); else pkt.Alloc(0);
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Position, pkt.StreamIndex, pkt.Flags, pkt.SideData) = (p.pts, p.dts, p.duration, p.pos, p.stream_index, (PacketFlags)p.flags, p.Side);
        p.Side = null;
        return true;
    }

    private protected override bool HasSeek => f.read_seek is not null;
    private protected override void Repositioned() => _s.io_repositioned = 1;

    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        if (f.read_seek is null) return false;
        try
        {
            bool ok = f.read_seek(_s, streamIndex, ts, (int)flags) >= 0;
            Sync();
            return ok;
        }
        catch (Exception e) when (IsDataError(e)) { Log.Verbose($"{f.p.name}: {e}"); return false; }
    }

    protected override bool HasSeek2 => f.read_seek2 is not null;
    protected override bool Seek2(int streamIndex, long min, long ts, long max, SeekFlags flags) => f.read_seek2(_s, streamIndex, min, ts, max, (int)flags) >= 0;
    protected override bool HasReadTimestamp => f.read_timestamp is not null;
    protected override long ReadTimestamp(int streamIndex, ref long pos, long limit) => f.read_timestamp(_s, streamIndex, ref pos, limit);

    public override void Dispose()
    {
        if (_open && f.read_close is not null)
            try { f.read_close(_s); }
            catch (Exception e) when (IsDataError(e)) { }
        _open = false;
        base.Dispose();
    }

    [ThreadStatic] private static byte[]? t_probe;
    [ThreadStatic] private static int t_probeSize;

    private static int Probe(FFInputFormat f, ReadOnlySpan<byte> d, string? file)
    {
        // The same bytes are offered to all formats: copy them once
        if (t_probe is null || t_probeSize != d.Length || !t_probe.AsSpan(0, d.Length).SequenceEqual(d))
        {
            if (t_probe is null || t_probe.Length < d.Length + 32) t_probe = new byte[d.Length + 32];
            d.CopyTo(t_probe);
            t_probe.AsSpan(d.Length).Clear();
            t_probeSize = d.Length;
        }
        var p = new AVProbeData { buf = new(t_probe), buf_size = d.Length, filename = CLib.S(file ?? ""), mime_type = default };
        // one instance for all threads: what C has on the stack are fields of it
        try { lock (f) return f.read_probe(p); }
        catch (Exception e) when (IsDataError(e)) { return 0; }
    }

    /// <summary>Registers a translated demuxer. file: its probe function looks at the file name.</summary>
    public static void Add(Func<FFInputFormat> create, bool file = false)
    {
        var f = create();
        string ext = f.p.extensions ?? "";
        FormatRegistry.Add(new DemuxerInfo(f.p.name, ext, f.read_probe is null || file ? null : d => Probe(f, d, null), () => new CDemuxer(create()), (f.p.flags & 1) != 0,
            file && f.read_probe is not null ? (d, name) => Probe(f, d, name) : null));
    }
}

/// <summary>Runs a translated muxer behind the Muxer API.</summary>
internal sealed class CMuxer(FFOutputFormat f) : Muxer
{
    private readonly FFFormatContext _s = new();
    private readonly AVPacket _pkt = new();
    private bool _open;

    public override bool TsNonStrict => (f.p.flags & 0x20000) != 0;
    public override bool TsNegative => (f.p.flags & (0x40000 | 0x80)) != 0;
    public override bool NoDimensions => (f.p.flags & 0x800) != 0;

    public override PacketFilter? CheckBitstream(MediaStream st, Packet pkt, out bool done) { done = true; return _s.streams[st.Index].Filter; }

    private void Run(string what, FmtCall c)
    {
        int ret;
        try { ret = c(_s); }
        catch (Exception e) when (e is IndexOutOfRangeException or NullReferenceException) { Log.Verbose($"{f.p.name}: {e}"); ret = -22; }
        if (ret < 0) throw new SharpFFException(CDemuxer.CodeOf(ret, ErrorCode.InvalidArgument), $"{f.p.name}: {what} failed ({ret})");
    }

    private void LoadStream(AVStream st, MediaStream m)
    {
        st.codecpar.Load(m.Par);
        (st.id, st.time_base, st.sample_aspect_ratio, st.avg_frame_rate, st.r_frame_rate, st.start_time, st.duration, st.nb_frames, st.disposition) =
            (m.Id, m.TimeBase, m.SampleAspectRatio, m.AvgFrameRate, m.RealFrameRate, m.StartTime, m.Duration, m.FrameCount, (int)m.Disposition);
        st.metadata = CLibFormat.LoadMetadata(m.Metadata);
    }

    public override void WriteHeader()
    {
        var s = _s;
        (s.Muxer, s.oformat, s.pb) = (this, f.p, new FFIOContext { W = IO, seekable = IO.CanSeek ? 1 : 0 });
        var url = System.Text.Encoding.UTF8.GetBytes(Url + "\0");
        s.url = PS8.New(url.Length);
        url.CopyTo(s.url.A, 0);
        if (BitExact) s.flags |= 0x400;
        s.metadata = CLibFormat.LoadMetadata(Metadata);
        s.streams = SPtr<AVStream>.New(Streams.Count);
        s.nb_streams = (uint)Streams.Count;
        Span<int> count = stackalloc int[16];
        for (int i = 0; i < Streams.Count; i++)
        {
            var m = Streams[i];
            var st = s.streams[i] = new FFStream { index = i, M = m };
            LoadStream(st, m);
            var par = st.codecpar;
            if (par.codec_type == 1 && par.block_align == 0) par.block_align = par.ch_layout.nb_channels * CLibFormat.av_get_bits_per_sample(par.codec_id) >> 3;
            if ((f.flags_internal & 12) != 0) // FF_OFMT_FLAG_MAX_ONE_OF_EACH, FF_OFMT_FLAG_ONLY_DEFAULT_CODECS
            {
                int def = par.codec_type switch { 0 => f.p.video_codec, 1 => f.p.audio_codec, 3 => f.p.subtitle_codec, _ => 0 };
                if (def == 0 || (f.flags_internal & 8) != 0 && def != par.codec_id) throw SharpFFException.InvalidArgument($"{f.p.name} does not support codec {(CodecId)par.codec_id}");
                if (++count[par.codec_type] > 1 && (f.flags_internal & 4) != 0) throw SharpFFException.InvalidArgument($"{f.p.name} supports only one stream of each type");
            }
            if (par.codec_tag == 0 && TagTables is { } tables) par.codec_tag = Riff.RiffTags.FindTag(tables, m.Par.CodecId) ?? 0;
        }
        if (f.new_priv is not null) s.priv_data = f.new_priv();
        AVOption.Apply(f.p.options, s.priv_data, Options);
        _open = true;
        if (f.init is not null) Run("init", f.init);
        if (f.write_header is not null) Run("write_header", f.write_header);
        for (int i = 0; i < Streams.Count; i++)
        {
            Streams[i].TimeBase = s.streams[i].time_base;
            Streams[i].Par.CodecTag = s.streams[i].codecpar.codec_tag;
        }
    }

    private Riff.CodecTag[][]? _tags;
    internal override Riff.CodecTag[][]? TagTables
    {
        get
        {
            if (_tags is not null || f.p.codec_tag.IsNull) return _tags;
            var tables = new List<Riff.CodecTag[]>();
            for (int n = 0; !f.p.codec_tag[n].IsNull; n++)
            {
                var table = new List<Riff.CodecTag>();
                for (var t = f.p.codec_tag[n]; t.V.id != 0; t++) table.Add(new((CodecId)t.V.id, t.V.tag));
                tables.Add([.. table]);
            }
            return _tags = [.. tables];
        }
    }

    public override void WritePacket(Packet pkt)
    {
        var p = _pkt;
        var seg = pkt.Size > 0 ? pkt.Storage : default;
        (p.data, p.size, p.pts, p.dts, p.duration, p.flags, p.pos, p.Side, p.stream_index) =
            (pkt.Size > 0 ? new(seg.Array!, seg.Offset) : default, pkt.Size, pkt.Pts, pkt.Dts, pkt.Duration, (int)pkt.Flags, pkt.Position, pkt.SideData, pkt.StreamIndex);
        p.Owner = pkt;
        var st = _s.streams[p.stream_index];
        Run("write_packet", s => f.write_packet(s, p));
        st.nb_frames++;
    }

    public override void WriteTrailer()
    {
        for (int i = 0; i < Streams.Count; i++) _s.streams[i].duration = Streams[i].Duration;
        if (f.write_trailer is not null) Run("write_trailer", f.write_trailer);
    }

    public override void Dispose()
    {
        if (_open) f.deinit?.Invoke(_s);
        _open = false;
        base.Dispose();
    }

    /// <summary>Registers a translated muxer.</summary>
    public static void Add(Func<FFOutputFormat> create)
    {
        var f = create();
        FormatRegistry.Add(new MuxerInfo(f.p.name, f.p.extensions ?? "", (CodecId)f.p.video_codec, (CodecId)f.p.audio_codec, () => new CMuxer(create()), (f.p.flags & 1) != 0, null, (CodecId)f.p.subtitle_codec));
    }
}
