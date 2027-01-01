// The container API of the port: a simplified libavformat/avformat.h (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format.Images;
using SharpFF.Format.Protocols;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>AVStreamParseType.</summary>
public enum ParseMode { None, Full, Headers, Timestamps, FullOnce, FullRaw }

[Flags]
public enum Disposition { None = 0, Default = 1, Dub = 2, Original = 4, Comment = 8, Lyrics = 16, Karaoke = 32, Forced = 64, HearingImpaired = 128, VisualImpaired = 256, CleanEffects = 512, AttachedPic = 1024,
    TimedThumbnails = 2048, NonDiegetic = 4096, Captions = 0x10000, Descriptions = 0x20000, Metadata = 0x40000, Dependent = 0x80000, StillImage = 0x100000, Multilayer = 0x200000 }

/// <summary>AVStream.</summary>
public sealed class MediaStream(int index)
{
    public int Index { get; } = index;
    public int Id;
    public CodecParameters Par = new();
    public Rational TimeBase = new(1, 90000);
    public long StartTime = FFConst.NoPts, Duration = FFConst.NoPts, FrameCount;
    public Rational SampleAspectRatio = new(0, 1), AvgFrameRate = new(0, 0), RealFrameRate = new(0, 0);
    public Disposition Disposition;
    public Dictionary<string, string> Metadata = [];
    /// <summary>Set by demuxers whose packets need splitting or inspection by a codec parser.</summary>
    public ParseMode NeedParsing;
    /// <summary>AVSTREAM_EVENT_FLAG_NEW_PACKETS: a packet of the stream has been read.</summary>
    public bool NewPackets { get; internal set; }
    /// <summary>Demuxer private data.</summary>
    public object? Tag;
    /// <summary>AVDISCARD_ALL: the application does not want packets of this stream.</summary>
    public bool Discard;
    /// <summary>AVDiscard below AVDISCARD_ALL (8 nonref, 16 bidir, 24 nointra, 32 nokey); only the FLV, ASF, MOV, NUT and RM demuxers skip frames for it, as in C.</summary>
    public int DiscardLevel;
    /// <summary>Significant bits of the timestamps (33 for MPEG systems streams, 64 = never wraps).</summary>
    public int PtsWrapBits = 33;
    /// <summary>AVStream.attached_pic: queued by the generic layer after opening and after each seek.</summary>
    public Packet? AttachedPic;
    /// <summary>Generic layer state (DemuxPipeline.cs).</summary>
    internal StreamState State = new();
    /// <summary>AVIndexEntry list used for seeking.</summary>
    public StreamIndex PacketIndex => State.Index;

    /// <summary>Muxing: lowest_ts_allowed in TimeBase units.</summary>
    public long LowestTsAllowed;

    /// <summary>avpriv_set_pts_info. Pass the number of significant timestamp bits when it is not 64.</summary>
    /// <summary>avpriv_set_pts_info; an invalid time base is ignored.</summary>
    public void SetTimeBase(long num, long den, int wrapBits = 64)
    {
        var tb = Rational.Reduce(num, den);
        if (tb.Num > 0 && tb.Den > 0) (TimeBase, PtsWrapBits) = (tb, wrapBits);
    }
}

[Flags]
public enum SeekFlags { None = 0, Backward = 1, Byte = 2, Any = 4, Frame = 8, Preroll = 16 }

/// <summary>AVFMT_* input flags and AVFMTCTX_NOHEADER, with the C meaning.</summary>
[Flags]
public enum DemuxerFlags { None = 0, NoTimestamps = 1, GenericIndex = 2, NoBinSearch = 4, NoGenSearch = 8, NoByteSeek = 16, NoHeader = 32, PreferCodecFrameRate = 64, TsDiscont = 128, SeekToPts = 256, ShowIds = 512 }

/// <summary>AVChapter.</summary>
public sealed class Chapter
{
    public long Id, Start, End = FFConst.NoPts;
    public Rational TimeBase;
    public Dictionary<string, string> Metadata = [];
}

/// <summary>AVProgram.</summary>
public sealed class MediaProgram(int id)
{
    public int Id { get; } = id;
    public List<int> StreamIndexes { get; } = [];
    public Dictionary<string, string> Metadata = [];
    public int PmtPid, PcrPid, PmtVersion = -1;
    /// <summary>No stream of the program is wanted, so the demuxer can skip it.</summary>
    public bool Discard;
    public long StartTime = FFConst.NoPts, EndTime = FFConst.NoPts;
    internal long WrapReference = FFConst.NoPts;
    internal int WrapBehavior;
}

public enum StreamGroupType { TrackReference, Lcevc, DolbyVision, TileGrid, Alpha, GainMap, IamfAudioElement, IamfMixPresentation }

/// <summary>AVStreamGroupTileGrid: a picture that consists of the pictures of several streams.</summary>
public sealed class TileGrid
{
    public int CodedWidth, CodedHeight, HorizontalOffset, VerticalOffset, Width, Height;
    /// <summary>For each tile the entry of the group and its position.</summary>
    public (int Index, int X, int Y)[] Tiles = [];
    public uint Background;
}

/// <summary>AVStreamGroup with the parameters of AVStreamGroupLayeredVideo: streams that belong together.</summary>
public sealed class StreamGroup(StreamGroupType type, int id)
{
    public StreamGroupType Type { get; } = type;
    public int Id { get; } = id;
    /// <summary>The entries; -1 is one that is a group (see Children).</summary>
    public List<int> StreamIndexes { get; } = [];
    /// <summary>Entries that are groups, by position.</summary>
    public Dictionary<int, StreamGroup> Children { get; } = [];
    public Dictionary<string, string> Metadata { get; } = [];
    public Disposition Disposition;
    public List<SideData> SideData { get; } = [];
    public TileGrid? Grid;
    public Iamf.IamfAudioElement? Element;
    public Iamf.IamfMixPresentation? Mix;
    /// <summary>AVStreamGroupTREF.metadata_index.</summary>
    public uint MetadataIndex;

    public void Add(StreamGroup g)
    {
        Children[StreamIndexes.Count] = g;
        StreamIndexes.Add(-1);
    }

    /// <summary>Size of the presented picture and position of the enhancement layer in StreamIndexes.</summary>
    public int Width, Height, EnhancementIndex;
}

/// <summary>AVInputFormat instance. Implementations add streams in ReadHeader (or later) and fill packets in ReadPacket.</summary>
public abstract partial class Demuxer : IDisposable
{
    public IOReader IO { get; internal set; } = null!;
    public string Url { get; internal set; } = "";
    public CodecOptions Options { get; internal set { field = value; _formatFlags = null; } } = [];
    private FormatFlags? _formatFlags;
    /// <summary>-fflags.</summary>
    internal FormatFlags FormatFlags => _formatFlags ??= FormatFlagsOption.Get(Options);
    internal bool LegacyId3 => (FormatFlags & FormatFlags.LegacyId3CommKeys) != 0;
    /// <summary>-err_detect; unlike decoders, demuxers check CRCs unless told otherwise.</summary>
    protected ErrorDetection Detect => ErrorDetectionOption.Get(Options, ErrorDetection.CrcCheck);
    protected bool Explode => (Detect & ErrorDetection.Explode) != 0;
    public List<MediaStream> Streams { get; } = [];
    public Dictionary<string, string> Metadata { get; } = [];
    public List<Chapter> Chapters { get; } = [];
    public List<MediaProgram> Programs { get; } = [];
    public List<StreamGroup> StreamGroups { get; } = [];
    /// <summary>Short names of the format (AVInputFormat.name); set by the registry.</summary>
    public string Name { get; internal set; } = "";
    /// <summary>May change while reading (NoHeader is cleared once all streams are known).</summary>
    public virtual DemuxerFlags Flags => DemuxerFlags.None;
    /// <summary>Private options with AV_OPT_FLAG_EXPORT, in the order of the C table. For ffprobe.</summary>
    /// <summary>AVFMT_NOFILE.</summary>
    internal bool NamesFiles { get; set; }
    public virtual (string Name, string Value)[] ExportedOptions => [];
    /// <summary>
    /// The index comes after data that it names, and the input cannot go back to that. As in C this is no error when the file is opened, and a program
    /// that reads on finds the file empty or shorter than it is.
    /// </summary>
    internal bool DataIsBehind { get; set; }
    /// <summary>The error code of C when a seek fails.</summary>
    public virtual ErrorCode SeekError => ErrorCode.Failed;
    /// <summary>FFFormatContext.missing_streams: the header promised streams that did not appear yet, so stream analysis goes on.</summary>
    protected virtual bool MissingStreams => false;
    /// <summary>In AV_TIME_BASE units, or NoPts.</summary>
    public long StartTime = FFConst.NoPts, Duration = FFConst.NoPts;
    public long BitRate;
    /// <summary>AVFormatContext.probe_score: 0 when the format was forced.</summary>
    public int ProbeScore { get; internal set; }
    /// <summary>True until avformat_find_stream_info is done: streams still have AVDISCARD_DEFAULT (ffmpeg then sets AVDISCARD_NONE), which drops empty packets.</summary>
    protected internal bool Probing { get; internal set; }

    /// <summary>ReadPacket returned false because of an error other than the end of the file; demuxers that read several files stop then.</summary>
    protected internal bool EndedWithError;

    /// <summary>avformat_find_stream_info.</summary>
    internal void Analyze()
    {
        Probing = true;
        FindStreamInfo();
        UpdateGroupSizes();
        Probing = false;
    }

    /// <summary>The end of avformat_find_stream_info: the sizes of layered pictures.</summary>
    internal void UpdateGroupSizes()
    {
        foreach (var g in StreamGroups)
        {   // a layered picture has the size of the enhancement layer, one with a gain map that of the picture
            if (g.Width != 0 && g.Height != 0) continue;
            int entry = g.Type == StreamGroupType.Lcevc ? g.EnhancementIndex : g.Type == StreamGroupType.GainMap && g.StreamIndexes.Count == 2 && g.EnhancementIndex < 2 ? 1 - g.EnhancementIndex : -1;
            if (entry >= 0 && entry < g.StreamIndexes.Count && g.StreamIndexes[entry] is >= 0 and var i) (g.Width, g.Height) = (Streams[i].Par.Width, Streams[i].Par.Height);
        }
    }

    private int _maxStreams = -1;
    protected internal MediaStream NewStream() => TryNewStream() ?? throw new SharpFFException(ErrorCode.NoMemory, "No more streams are allowed");

    /// <summary>avformat_new_stream: null when the limit of the option max_streams is reached.</summary>
    protected internal MediaStream? TryNewStream()
    {
        if (_maxStreams < 0) _maxStreams = Options.Int("max_streams", 1000, 0);
        if (Streams.Count >= _maxStreams)
        {
            Log.Error($"Number of streams exceeds max_streams parameter ({_maxStreams}), see the documentation if you wish to increase it");
            return null;
        }
        var st = new MediaStream(Streams.Count);
        st.State.Info = new();
        Streams.Add(st);
        return st;
    }

    /// <summary>Throw SharpFFException on invalid headers.</summary>
    public abstract void ReadHeader();
    /// <summary>Fills an empty packet (timestamps in the stream's TimeBase); false at end of file.</summary>
    public abstract bool ReadPacket(Packet pkt);
    /// <summary>
    /// read_seek: seeks to ts in the time base of the stream; false if unsupported or failed. Applications call SeekFile, which also
    /// flushes the generic layer and falls back to the binary or generic index search.
    /// </summary>
    public virtual bool Seek(int streamIndex, long ts, SeekFlags flags) => false;
    public virtual void Dispose() => IO.Dispose();

    /// <summary>Which protocols may be used for the files that this one names.</summary>
    internal ProtocolLists Lists { get; set; }
    /// <summary>io_open.</summary>
    internal IOReader OpenUrl(string url, CodecOptions? options = null) => IOReader.Open(url, Lists, options is null ? null : new(options));
}

/// <param name="Name">Comma separated short names, as in C.</param>
/// <param name="Extensions">Comma separated, without dots.</param>
/// <param name="Probe">Receives up to 1 MiB from the file start; returns 0..100 with C's scoring.</param>
/// <param name="ProbeFile">Replaces Probe for the few formats that also look at the file name.</param>
public sealed record DemuxerInfo(string Name, string Extensions, Func<ReadOnlySpan<byte>, int>? Probe, Func<Demuxer> Create, bool NoFile = false,
    Func<ReadOnlySpan<byte>, string, int>? ProbeFile = null)
{
    /// <summary>AVERROR(EAGAIN) of a probe function: more data is needed.</summary>
    internal const int Undecided = -11;

    public bool MatchesExtension(string path)
    {
        if (Extensions.Length == 0) return false;
        // Asked of every format when a file is opened, so without a string for each part.
        var extension = Path.GetExtension(path.AsSpan()).TrimStart('.');
        var extensions = Extensions.AsSpan();
        foreach (var part in extensions.Split(','))
            if (extensions[part].Equals(extension, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}

/// <summary>AVOutputFormat instance.</summary>
public abstract class Muxer : IDisposable
{
    public List<MediaProgram> Programs { get; } = [];
    public IOWriter IO { get; internal set; } = null!;
    public string Url { get; internal set; } = "";
    public CodecOptions Options { get; internal set { field = value; _formatFlags = null; } } = [];
    private FormatFlags? _formatFlags;
    /// <summary>-fflags.</summary>
    internal FormatFlags FormatFlags => _formatFlags ??= FormatFlagsOption.Get(Options);
    public List<MediaStream> Streams { get; } = [];
    public Dictionary<string, string> Metadata { get; } = [];
    public List<Chapter> Chapters { get; } = [];
    public List<StreamGroup> StreamGroups { get; } = [];
    /// <summary>avoid_negative_ts: -1 auto, 0 disabled, 1 make_non_negative, 2 make_zero; and whether it looks at pts instead of dts.</summary>
    public int AvoidNegativeTs = -1;
    public bool AvoidNegativeTsUsePts;
    /// <summary>max_interleave_delta in microseconds: how long a stream without packets may hold up the others; 0 = until it has one.</summary>
    public long MaxInterleaveDelta = 10_000_000;
    private bool? _flush;
    /// <summary>
    /// flush_if_needed: what is written cannot be changed any more if the output is not seekable. Without -flush_packets C flushes files when
    /// 256 kB are waiting, which the buffer does here, and everything else after each packet.
    /// </summary>
    internal void FlushIfNeeded()
    {
        if (IO is not { } io) return;
        int option = _flush is null ? Options.Int("flush_packets", -1, -1, 1) : 0;
        if (_flush ??= option == 1 || (FormatFlags & FormatFlags.FlushPackets) != 0 || option != 0 && !io.CanSeek) io.Flush();
    }
    /// <summary>-bitexact / -fflags +bitexact: do not write version strings, random ids or dates.</summary>
    public bool BitExact => Options.BitExact;
    /// <summary>AVFormatContext.duration: the length the output is limited to, in microseconds, or 0. Some headers have it.</summary>
    public long Duration;

    public MediaStream AddStream(CodecParameters par, Rational timeBase)
    {
        var st = new MediaStream(Streams.Count) { Par = par, TimeBase = timeBase };
        Streams.Add(st);
        return st;
    }

    /// <summary>AVFMT_TS_NONSTRICT: equal decoding times of consecutive packets are allowed.</summary>
    public virtual bool TsNonStrict => false;
    /// <summary>AVFMT_NOTIMESTAMPS: packets may come without or in the wrong order of decoding times.</summary>
    internal bool NoTimestamps;
    /// <summary>AVFMT_TS_NEGATIVE: when false, the caller shifts all streams so that the first decoding time is not negative.</summary>
    public virtual bool TsNegative => true;
    /// <summary>check_bitstream: the filter this stream needs, if any. Called for every packet of the stream until done is set.</summary>
    public virtual PacketFilter? CheckBitstream(MediaStream st, Packet pkt, out bool done)
    {
        done = true;
        return null;
    }
    /// <summary>ff_interleaved_peek: pts, dts and flags of the next packet waiting for a stream, with the offset of avoid_negative_ts. Set by the caller that interleaves.</summary>
    public Func<int, (long Pts, long Dts, PacketFlags Flags)?>? PeekQueued;
    /// <summary>interleave_packet: null for the usual order by decoding time. Read after WriteHeader.</summary>
    public virtual Mux.PacketInterleaver? Interleaver => null;
    /// <summary>AVOutputFormat.codec_tag; null when any tag is accepted.</summary>
    internal virtual Riff.CodecTag[][]? TagTables => null;
    /// <summary>AVFMT_NODIMENSIONS: video streams without a size are accepted.</summary>
    public virtual bool NoDimensions => false;
    internal MuxerInfo? RegisteredAs;
    /// <summary>The sanity checks of init_muxer; call before WriteHeader.</summary>
    public void CheckStreams()
    {
        if (Streams.Count == 0) throw SharpFFException.InvalidArgument("No streams to mux were specified");
        Dictionary<MediaType, int> count = [];
        foreach (var st in Streams)
        {
            var par = st.Par;
            if (par.CodecType == MediaType.Audio && par.SampleRate <= 0) throw SharpFFException.InvalidArgument("sample rate not set");
            if (par.CodecType == MediaType.Audio && par.BlockAlign == 0) par.BlockAlign = par.ChannelLayout.Channels * Codec.Pcm.AudioUtil.BitsPerSample(par.CodecId) >> 3;
            if (par.CodecType != MediaType.Video)
            {
                if (RegisteredAs is not null) StreamLimits.Check(RegisteredAs, par, count);
                CheckTag(par);
                continue;
            }
            if ((par.Width <= 0 || par.Height <= 0) && !NoDimensions) throw SharpFFException.InvalidArgument("dimensions not set");
            Rational a = st.SampleAspectRatio, b = par.SampleAspectRatio;
            if (a.Num != 0 && a.Den != 0 && b.Num != 0 && b.Den != 0 && (long)a.Num * b.Den != (long)b.Num * a.Den && Math.Abs(a.ToDouble() - b.ToDouble()) > 0.004 * a.ToDouble())
                throw SharpFFException.InvalidArgument($"Aspect ratio mismatch between muxer ({a.Num}/{a.Den}) and encoder layer ({b.Num}/{b.Den})");
            if (RegisteredAs is not null) StreamLimits.Check(RegisteredAs, par, count);
            CheckTag(par);
        }
    }

    /// <summary>What ffmpeg does to the codec tag of a stream copy: one that means something else here is dropped when there is another for the codec.</summary>
    public void DropForeignTag(CodecParameters par)
    {
        if (TagTables is { } tables && Riff.RiffTags.GetId(tables, par.CodecTag) != par.CodecId && Riff.RiffTags.FindTag(tables, par.CodecId) is not null) par.CodecTag = 0;
    }

    private void CheckTag(CodecParameters par)
    {
        if (TagTables is not { } tables || par.CodecTag == 0 || Riff.RiffTags.IsValid(tables, par, FormatUtil.Strictness(Options) >= 0)) return;
        if (par.CodecId == CodecId.Rawvideo && (Riff.RiffTags.FindTag(tables, par.CodecId) ?? 0) is 0 or 0x20776172) par.CodecTag = 0;
        else throw SharpFFException.InvalidData($"Tag 0x{par.CodecTag:x8} incompatible with output codec id '{(int)par.CodecId}'");
    }

    /// <summary>May change stream TimeBase; the caller rescales packets to the TimeBase in effect after this call.</summary>
    public abstract void WriteHeader();
    /// <summary>Packets arrive interleaved by dts. The muxer must not keep the packet without Ref.</summary>
    public abstract void WritePacket(Packet pkt);
    public virtual void WriteTrailer() { }
    /// <summary>write_packet without a packet (AVFMT_ALLOW_FLUSH): writes what the muxer holds back. False when it must be called again.</summary>
    internal virtual bool FlushPackets() => true;
    /// <summary>mpegts_flags +resend_headers, which muxers that start a new file set on their inner muxer.</summary>
    internal virtual void ResendHeaders() { }
    public virtual void Dispose() => IO.Dispose();
    /// <summary>io_open.</summary>
    internal IOWriter CreateUrl(string url) => IOWriter.Create(url, ProtocolLists.Of(Options));
}

public sealed record MuxerInfo(string Name, string Extensions, CodecId VideoCodec, CodecId AudioCodec, Func<Muxer> Create, bool NoFile = false,
    Func<string, CodecId>? GuessVideoCodec = null, CodecId SubtitleCodec = CodecId.None, bool NoStreams = false)
{
    private readonly Func<Muxer> _create = Create;
    public Func<Muxer> Create => New;
    private Muxer New()
    {
        var m = _create();
        m.RegisteredAs = this;
        return m;
    }

    /// <summary>AVFMT_GLOBALHEADER: encoders must put their headers into the extradata.</summary>
    public bool GlobalHeader => Name is "iamf" or "asf" or "asf_stream" or "mov" or "3gp" or "mp4" or "psp" or "3g2" or "ipod" or "ismv" or "f4v" or "matroska" or "webm"
        or "nut" or "flv" or "smjpeg" or "segment" or "hls" or "dash" or "smoothstreaming" or "hds" or "webm_chunk" or "ass" or "avif" or "lrc" or "mcc" or "rcwt" or "scc" or "ttml";

    private static readonly HashSet<string> s_noTimestamps =
    [
        "ac3", "ac4", "adts", "adx", "amr", "aptx", "aptx_hd", "apv", "ass", "astc", "au", "avs2", "avs3", "cavsvideo", "chromaprint", "codec2", "codec2raw", "crc", "data",
        "daud", "dfpwm", "dirac", "dnxhd", "dts", "eac3", "evc", "ffmetadata", "fits", "flac", "g722", "g723_1", "g726", "g726le", "gsm", "h261", "h263", "h264", "hevc", "iamf",
        "ico", "ilbc", "image2", "image2pipe", "iterm2", "jpeg_mpf", "ktx", "latm", "lc3", "lcevc", "m4v", "microdvd", "mjpeg", "mlp", "mp2", "mp3", "mpeg1video", "mpeg2video",
        "mpjpeg", "mxf", "mxf_d10", "mxf_opatom", "null", "obu", "oma", "pdv", "rawvideo", "rso", "sbc", "sox", "spdif", "truehd", "vc1", "voc", "vvc", "wv",
    ];
    /// <summary>AVFMT_NOTIMESTAMPS.</summary>
    internal bool NoTimestamps => s_noTimestamps.Contains(Name);
}

public static class FormatRegistry
{
    private static volatile List<DemuxerInfo> s_demuxers = [];
    private static readonly List<MuxerInfo> s_muxers = [];
    static FormatRegistry() => Registration.RegisterAll();

    private static readonly Lock s_lock = new();

    /// <summary>Replaces the list, so that formats may be added while other threads probe. The first demuxer of a name wins: two with the same probe would make every file ambiguous.</summary>
    public static void Add(DemuxerInfo d)
    {
        lock (s_lock) if (!s_demuxers.Exists(x => x.Name == d.Name)) s_demuxers = [.. s_demuxers, d];
    }

    public static void Add(MuxerInfo m) => s_muxers.Add(m);
    public static IReadOnlyList<DemuxerInfo> Demuxers => s_demuxers;
    public static IReadOnlyList<MuxerInfo> Muxers => s_muxers;
    public static DemuxerInfo? FindDemuxer(string name) => s_demuxers.Find(d => d.Name.Split(',').Contains(name));
    public static MuxerInfo? FindMuxer(string name) => s_muxers.Find(m => m.Name.Split(',').Contains(name));
    public static MuxerInfo? GuessMuxer(string path)
    {
        var ext = Path.GetExtension(path).TrimStart('.');
        return ext.Length == 0 ? null : s_muxers.Find(m => m.Extensions.Split(',').Contains(ext, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>avformat_open_input: probes (unless a format name is forced), creates the demuxer and reads the header.</summary>
    public static Demuxer Open(string url, string? format = null, CodecOptions? options = null) => Open(url, format, options, default);

    /// <summary>A demuxer that opens files itself passes its access lists on.</summary>
    internal static Demuxer Open(string url, string? format, CodecOptions? options, ProtocolLists lists)
    {
        DemuxerInfo? info = format is null ? null : FindDemuxer(format) ?? throw SharpFFException.InvalidArgument($"unknown input format '{format}'");
        int score = 0;
        if (info is null && ImageProbes.Image2([], url) is > 0 and var named) (info, score) = (s_demuxers.Find(d => d.Name == "image2"), named); // the name of a sequence, before the file is opened
        if (options?.GetLong("probesize", 32) is < 32 and var bad) throw SharpFFException.OutOfRange($"Value {bad} for parameter 'probesize' out of range [32 - {long.MaxValue}]");
        if (info is { NoFile: true }) return Open(new IOReader(Stream.Null), info, url, options, score == 0 ? 25 : score);
        var rest = new UrlOptions(options ??= []);
        var io = IOReader.Open(url, lists.Or(ProtocolLists.Of(options)), rest);
        return Open(io, info, url, rest.Rest(), score, lists);
    }

    /// <summary>Reads from a stream, which stays open. One that can not seek works with the formats that can be read from a pipe.</summary>
    public static Demuxer Open(Stream stream, string? format = null, CodecOptions? options = null) =>
        Open(new IOReader(stream, leaveOpen: true), format is null ? null : FindDemuxer(format) ?? throw SharpFFException.InvalidArgument($"unknown input format '{format}'"), "", options);

    /// <summary>Opens a format that is not registered and does not read a file.</summary>
    public static Demuxer Open(DemuxerInfo info, string url, CodecOptions? options = null) => Open(new IOReader(Stream.Null), info, url, options);

    private static Demuxer Open(IOReader io, DemuxerInfo? info, string url, CodecOptions? options, int score = 0, ProtocolLists lists = default)
    {
        try
        {
            info ??= Probe(io, url, out score) ?? throw SharpFFException.InvalidData($"{url}: Invalid data found when processing input");
            var d = info.Create();
            (d.IO, d.Url, d.Options, d.Name) = (io, url, options ?? [], info.Name);
            d.Lists = lists.Or(ProtocolLists.Of(options)).Or(io.Lists);
            OptionLimits.Check(d.Options, info.Name, false);
            (d.ProbeScore, d.NamesFiles) = (score, info.NoFile);
            d.SetForcedCodecs();
            d.ReadHeader();
            d.HeaderDone();
            d.Probing = true;
            d.FindStreamInfo();
            d.UpdateGroupSizes();
            d.Probing = false;
            d.ThrowIfNoStreams();
            return d;
        }
        catch
        {
            io.Dispose();
            throw;
        }
    }

    /// <summary>avformat_open_input on a reader of a demuxer that contains demuxers. It belongs to the result, also when this fails.</summary>
    internal static Demuxer OpenNested(IOReader io, string url, DemuxerInfo info, CodecOptions options, bool analyze, Action<Demuxer>? prepare = null)
    {
        var d = info.Create();
        (d.IO, d.Url, d.Options, d.Name) = (io, url, options, info.Name);
        try
        {
            prepare?.Invoke(d);
            OptionLimits.Check(d.Options, info.Name, false);
            d.ReadHeader();
            d.HeaderDone();
            if (analyze) d.Analyze();
            return d;
        }
        catch
        {
            d.Dispose();
            throw;
        }
    }

    /// <summary>av_probe_input_format3 with growing buffers.</summary>
    public static DemuxerInfo? Probe(IOReader io, string url) => Probe(io, url, out _);

    private static DemuxerInfo? Probe(IOReader io, string url, out int score)
    {
        for (int size = 2048; ; size *= 2)
        {
            var data = io.Peek(size);
            bool last = data.Length < size || size >= ProbeMax;
            var best = Probe(data, url, out score, out bool undecided);
            if (best is not null && score > (last ? 0 : 25) && (last || !undecided)) return best;
            if (last) return null;
        }
    }

    /// <summary>PROBE_BUF_MAX.</summary>
    private const int ProbeMax = 1 << 20;

    /// <summary>probe_input_format_internal of an opened input.</summary>
    private static DemuxerInfo? Probe(ReadOnlySpan<byte> data, string url, out int bestScore, out bool undecided)
    {
        int extensionScore = 1;
        bool behindId3 = false;
        while (data.Length > 10 && Id3.IsV2(data))
        {
            int tag = Id3.V2TagLength(data);
            if (data.Length > tag + 16)
            {
                if (data.Length < 2L * tag + 16) extensionScore = 24;
                data = data[tag..];
                continue;
            }
            // the tag does not end here, so little is known: the extension counts more
            (extensionScore, behindId3) = tag >= ProbeMax ? (50, false) : (24, true);
            break;
        }
        DemuxerInfo? best = null;
        undecided = false;
        bestScore = 0;
        foreach (var d in s_demuxers)
        {
            if (d.NoFile && d.Name != "image2") continue;
            int score = d.ProbeFile?.Invoke(data, url) ?? d.Probe?.Invoke(data) ?? 0;
            if (score == DemuxerInfo.Undecided) (undecided, score) = (true, 0);
            if (d.Name != "image2" && d.MatchesExtension(url)) score = Math.Max(score, d.Probe is null && d.ProbeFile is null ? 50 : extensionScore);
            if (score > bestScore) (best, bestScore) = (d, score);
            else if (score == bestScore) best = null; // as in C, a tie finds nothing
        }
        if (behindId3) bestScore = Math.Min(24, bestScore);
        return best;
    }

    /// <summary>av_probe_input_format3 on stream payload (no file name).</summary>
    internal static (DemuxerInfo?, int Score) ProbeData(ReadOnlySpan<byte> data) => (Probe(data, "", out int score, out _), score);

    public static Muxer CreateMuxer(string url, string? format = null, CodecOptions? options = null)
    {
        var info = (format is null ? GuessMuxer(url) : FindMuxer(format)) ?? throw new SharpFFException(ErrorCode.MuxerNotFound, $"no muxer for {format ?? url}");
        return CreateMuxer(info, url, options);
    }

    /// <summary>Writes to a stream, which stays open.</summary>
    public static Muxer CreateMuxer(MuxerInfo info, Stream stream, CodecOptions? options = null) =>
        info.NoFile ? throw SharpFFException.InvalidArgument($"The format '{info.Name}' names its files itself and cannot be written to a stream") : CreateMuxer(info, new IOWriter(stream, leaveOpen: true), "", options);

    /// <summary>A format that is not registered, or does not write to one file.</summary>
    public static Muxer CreateMuxer(MuxerInfo info, string url, CodecOptions? options = null)
    {
        if (info.NoFile) return CreateMuxer(info, new IOWriter(Stream.Null), url, options);
        var rest = new UrlOptions(options ??= []);
        var io = IOWriter.Create(url, ProtocolLists.Of(options), rest);
        try { return CreateMuxer(info, io, url, rest.Rest()); }
        catch
        {
            io.Dispose();
            throw;
        }
    }

    private static Muxer CreateMuxer(MuxerInfo info, IOWriter io, string url, CodecOptions? options)
    {
        var m = info.Create();
        (m.IO, m.Url, m.Options, m.NoTimestamps) = (io, url, options ?? [], info.NoTimestamps);
        OptionLimits.Check(m.Options, info.Name, true);
        m.MaxInterleaveDelta = m.Options.Long("max_interleave_delta", m.MaxInterleaveDelta, 0);
        m.AvoidNegativeTs = m.Options.Enum("avoid_negative_ts", -1, ("auto", -1), ("disabled", 0), ("make_non_negative", 1), ("make_zero", 2));
        return m;
    }
}
