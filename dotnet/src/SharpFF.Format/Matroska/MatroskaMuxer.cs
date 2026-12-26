// Port of libavformat/matroskaenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using SharpFF.Codec;
using SharpFF.Codec.HdrMetadata;
using SharpFF.Codec.Pcm;
using SharpFF.Format.Mov;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format.Matroska;

/// <summary>The matroska and webm muxers. Dynamic HDR side data (HDR10+, SMPTE 2094-50) is not written.</summary>
internal sealed partial class MatroskaMuxer(bool webm) : Muxer
{
    private const uint NoTag = 0xFFFFFFFF;
    private static readonly Riff.CodecTag[] s_additionalAudio =
    [
        new(CodecId.Alac, NoTag), new(CodecId.Atrac1, NoTag), new(CodecId.Mlp, NoTag), new(CodecId.Opus, NoTag), new(CodecId.Pcm_s16be, NoTag), new(CodecId.Pcm_s24be, NoTag),
        new(CodecId.Pcm_s32be, NoTag), new(CodecId.Qdmc, NoTag), new(CodecId.Qdm2, NoTag), new(CodecId.Ra_144, NoTag), new(CodecId.Truehd, NoTag),
    ];
    private static readonly Riff.CodecTag[] s_additionalSubtitles =
        [new(CodecId.Dvb_subtitle, NoTag), new(CodecId.Dvd_subtitle, NoTag), new(CodecId.Hdmv_pgs_subtitle, NoTag), new(CodecId.Arib_caption, NoTag)];
    internal override Riff.CodecTag[][]? TagTables => webm ? null : [Riff.RiffTags.Video, Riff.RiffTags.Audio, s_additionalAudio, s_additionalSubtitles];

    private enum Payload { Plain, NalUnits, WavPack, Av1, WebVtt }

    private sealed class Track
    {
        public bool WriteDts, HasCue;
        public ulong Uid, MaxBlockAddId, DefaultDurationLow, DefaultDurationHigh;
        public int Num, NumSize, SampleRate, Offset, CodecPrivateSize;
        public long SampleRateOffset, LastTimestamp, Duration, DurationOffset, MappingOffset, CodecPrivateOffset, TsOffset;
        public Payload Payload;
    }

    private record struct Cue(long Pts, int Stream, long ClusterPos, long RelativePos, long Duration);

    /// <summary>ebml_stored_master: a level 1 element that is written again when the file is complete.</summary>
    private struct Stored
    {
        public DynBuffer? Buffer;
        public long Pos;
    }

    private const int MaxSeekHeadEntries = 7, SeekHeadSize = MaxSeekHeadEntries * 21 + 14, DurationLength = 19, DurationTagSize = 2 + 1 + (2 + 1 + 8) + (2 + 1 + DurationLength);
    private static readonly Rational s_ns = new(1, 1000000000);

    private readonly DynBuffer _tmp = new(), _cluster = new();
    private readonly List<(uint Id, long Pos)> _seekHead = [];
    private readonly List<Cue> _cues = [];
    private readonly Packet _audioPkt = new();
    private readonly List<Range> _units = [];
    private Stored _info, _trackList, _tags;
    private EbmlTree _tree = null!;
    private Track[] _tracks = [];
    private long _segmentOffset, _seekHeadPos, _clusterPos = -1, _clusterPts, _durationOffset, _duration, _cuesPos, _scale, _clusterTimeLimit, _reserveCues;
    private int _clusterSizeLimit, _attachments;
    private bool _haveVideo, _wroteChapters, _wroteTags, _live, _dash, _cuesDropped, _writeCrc, _cuesToFront, _seekable;
    private byte[] _segmentUid = [];

    // the current block
    private Track _blockTrack = null!;
    private Packet _blockPkt = null!;
    private int _blockTime;
    private byte _blockFlags;

    public override bool TsNonStrict => true;
    public override bool TsNegative => false;

    private void Init()
    {
        foreach (var st in Streams)
            if (st.Par.CodecId is CodecId.Atrac3 or CodecId.Cook or CodecId.Ra_288 or CodecId.Sipr or CodecId.Rv10 or CodecId.Rv20 or CodecId.Rv30)
                throw SharpFFException.NotSupported($"The Matroska muxer does not yet support muxing {CodecDescriptors.GetName(st.Par.CodecId)}");
        _live = Options.GetInt("live", 0) != 0;
        _dash = Options.GetInt("dash", 0) != 0;
        _writeCrc = !webm && Options.GetInt("write_crc32", 1) != 0;
        _reserveCues = Options.GetInt("reserve_index_space", 0);
        _cuesToFront = Options.GetInt("cues_to_front", 0) != 0;
        _clusterSizeLimit = Options.GetInt("cluster_size_limit", -1);
        _clusterTimeLimit = Options.GetInt("cluster_time_limit", -1);
        _seekable = IO.CanSeek && !_live;
        if (AvoidNegativeTs < 0) (AvoidNegativeTs, AvoidNegativeTsUsePts) = (1, true);
        _scale = TimestampScale();
        _tree = new(this);
        _tracks = new Track[Streams.Count];
        if (!BitExact) _segmentUid = RandomNumberGenerator.GetBytes(16);
        int count = 0;
        for (int i = 0; i < _tracks.Length; i++)
        {
            var st = Streams[i];
            var par = st.Par;
            var ex = par.ExtraData;
            var t = _tracks[i] = new();
            if (par.CodecType == MediaType.Audio) par.CodecTag = Riff.RiffTags.ResolveMuxTag(Riff.RiffTags.Audio, par);
            else if (par.CodecId == CodecId.Rawvideo) par.CodecTag = Riff.RiffTags.GetId(Riff.RiffTags.Video, par.CodecTag) == CodecId.Rawvideo ? par.CodecTag : 0;
            else if (par.CodecType == MediaType.Video && !webm) par.CodecTag = Riff.RiffTags.ResolveMuxTag(Riff.RiffTags.Video, par);
            switch (par.CodecId)
            {
                case CodecId.Wavpack when !webm: t.Payload = Payload.WavPack; break;
                case CodecId.H264 or CodecId.Hevc or CodecId.Vvc when !webm:
                    if (ex.Length > (par.CodecId switch { CodecId.H264 => 0, CodecId.Hevc => 6, _ => 5 }) && NalUnits.HasStartCode(ex)) t.Payload = Payload.NalUnits;
                    break;
                case CodecId.Prores when !webm: t.Offset = 8; break; // the QuickTime atom is left out
                case CodecId.Av1: t.Payload = Payload.Av1; break;
                case CodecId.Webvtt: t.Payload = Payload.WebVtt; break;
            }
            t.Uid = BitExact ? (ulong)i + 1 : BinaryPrimitives.ReadUInt64LittleEndian(RandomNumberGenerator.GetBytes(8)) | 1;
            st.SetTimeBase(_scale, 1000000000);
            if (par.CodecType == MediaType.Attachment)
            {
                if (webm) Log.Warn($"Stream {i} will be ignored as WebM doesn't support attachments.");
                else if (GetMimeType(st) is null) throw SharpFFException.InvalidArgument($"Attachment stream {i} has no mimetype tag and it cannot be deduced from the codec id.");
                _attachments++;
                continue;
            }
            count++;
            t.Num = _dash ? Options.GetInt("dash_track_number", 1) : count;
            t.NumSize = Ebml.NumSize((ulong)t.Num);
        }
        if (_dash && count != 1) throw SharpFFException.InvalidArgument("DASH needs exactly one stream");
    }

    /// <summary>mkv_timestamp_scale: the coarsest power of ten of a nanosecond, up to 1 ms, finer than half a sample of every audio stream.</summary>
    private long TimestampScale()
    {
        long scale = 1000000, min = 1, maxRate = 0;
        if (Options.GetInt("timestamp_scale", 0) is > 0 and var set) return set;
        if (webm) return scale;
        foreach (var st in Streams)
        {
            if (st.Par.CodecType == MediaType.Video) min = 10000;
            if (st.Par.CodecType != MediaType.Audio) continue;
            maxRate = Math.Max(maxRate, st.Par.CodecId == CodecId.Opus ? Math.Max(st.Par.SampleRate, 48000) : st.Par.SampleRate);
        }
        while (scale > min && scale * maxRate > 500000000) scale /= 10;
        return scale;
    }

    public override void WriteHeader()
    {
        Init();
        bool Has(Dictionary<string, string> m) => Meta.Get(m, "stereo_mode") is not null || Meta.Get(m, "alpha_mode") is not null;
        int version = !webm || Has(Metadata) || Streams.Exists(s => s.Par.CodecId == CodecId.Opus || Has(s.Metadata)) ? 4 : 2;
        _tree.Open(MkvId.EbmlHeader);
        _tree.UInt(MkvId.EbmlEbmlversion, 1);
        _tree.UInt(MkvId.EbmlEbmlreadversion, 1);
        _tree.UInt(MkvId.EbmlEbmlmaxidlength, 4);
        _tree.UInt(MkvId.EbmlEbmlmaxsizelength, 8);
        _tree.String(MkvId.EbmlDoctype, webm ? "webm" : "matroska");
        _tree.UInt(MkvId.EbmlDoctypeversion, (ulong)version);
        _tree.UInt(MkvId.EbmlDoctypereadversion, 2);
        _tree.Write(IO);
        Ebml.Id(IO, MkvId.Segment);
        Ebml.UnknownSize(IO, 8);
        _segmentOffset = _seekHeadPos = IO.Position;
        Ebml.Void(IO, SeekHeadSize);

        WriteInfo();
        WriteTracks();
        WriteChapters();
        if (!webm) WriteAttachments();
        WriteTags();
        if (!_seekable) WriteSeekHead(IO.Position);
        int padding = Options.GetInt("metadata_header_padding", -1);
        if (padding > 0) Ebml.Void(IO, Math.Max(padding, 2));
        if (_reserveCues != 0 || _cuesToFront)
        {
            if (_seekable)
            {
                _cuesPos = IO.Position;
                if (_reserveCues >= 1)
                {
                    _reserveCues = Math.Max(_reserveCues, 2);
                    Ebml.Void(IO, _reserveCues);
                }
            }
            else _reserveCues = -1;
        }
        // a new cluster every 5 MB or 5 s, or 32 kB or 1 s for streaming, or after 4 kB and on a keyframe
        if (_clusterTimeLimit < 0) _clusterTimeLimit = _seekable ? 5000 : 1000;
        if (_clusterSizeLimit < 0) _clusterSizeLimit = _seekable ? 5 * 1024 * 1024 : 32 * 1024;
        _clusterTimeLimit = Math.Min(MathUtil.Rescale(_clusterTimeLimit, 1000000, _scale), short.MaxValue);
    }

    private void WriteInfo()
    {
        var b = StartCrcMaster();
        var io = b.IO;
        Ebml.UInt(io, MkvId.Timecodescale, (ulong)_scale);
        if (Meta.Get(Metadata, "title") is { } title) Ebml.String(io, MkvId.Title, title);
        const string ident = "Lavf";
        Ebml.String(io, MkvId.Muxingapp, ident);
        Ebml.String(io, MkvId.Writingapp, BitExact ? ident : Meta.Get(Metadata, "encoding_tool") ?? ident);
        if (!BitExact && !webm) Ebml.Binary(io, MkvId.Segmentuid, _segmentUid);
        if (Meta.Get(Metadata, "creation_time") is { } time && DateTime.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
            Ebml.Binary(io, MkvId.Dateutc, BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness((date - new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc)).Ticks * 100)));
        _durationOffset = io.Position;
        if (!_live)
        {
            long duration = Duration > 0 ? Duration : MetadataDuration();
            if (duration > 0) Ebml.Float(io, MkvId.Duration, MathUtil.Rescale(duration, 1000000000, 1000000 * _scale));
            else if (IO.CanSeek) Ebml.Void(io, 11);
        }
        _info.Buffer = b;
        EndCrcMasterTentatively(ref _info, MkvId.Info);
    }

    private long MetadataDuration()
    {
        if (Meta.Get(Metadata, "DURATION") is { } d && ParseDuration(d, out long us) && us > 0) return us;
        long max = 0;
        foreach (var st in Streams) if (Meta.Get(st.Metadata, "DURATION") is { } v && ParseDuration(v, out long t)) max = Math.Max(max, t);
        return max;
    }

    /// <summary>av_parse_time with duration = 1: [-][HH:]MM:SS[.frac] or [-]S[.frac][s|ms|us], in microseconds.</summary>
    internal static bool ParseDuration(ReadOnlySpan<char> s, out long us)
    {
        us = 0;
        bool negative = s.StartsWith("-");
        if (negative) s = s[1..];
        long t = 0;
        int parts = 0;
        while (true)
        {
            int n = 0;
            while (n < s.Length && char.IsAsciiDigit(s[n])) n++;
            if (n is 0 or > 15) return false;
            long v = long.Parse(s[..n], CultureInfo.InvariantCulture);
            if (parts > 0 && v > 59 || parts > 2) return false;
            t = t * 60 + v;
            s = s[n..];
            if (!s.StartsWith(":")) break;
            parts++;
            s = s[1..];
        }
        long frac = 0;
        if (s.StartsWith("."))
        {
            s = s[1..];
            for (int n = 100000; s.Length > 0 && char.IsAsciiDigit(s[0]); n /= 10, s = s[1..]) frac += n * (s[0] - '0');
        }
        long unit = 1000000;
        if (parts == 0)
        {
            if (s.StartsWith("ms")) (unit, frac) = (1000, frac / 1000);
            else if (s.StartsWith("us")) (unit, frac) = (1, 0);
            s = s[(unit != 1000000 ? 2 : s.StartsWith("s") ? 1 : 0)..];
        }
        if (s.Length > 0 || t > long.MaxValue / unit - 1) return false;
        us = t * unit + frac;
        if (negative) us = -us;
        return true;
    }

    // Level 1 elements

    private void AddSeekHeadEntry(uint id, long pos) => _seekHead.Add((id, pos - _segmentOffset));

    private DynBuffer StartCrcMaster(DynBuffer? b = null)
    {
        b ??= new();
        if (_writeCrc) Ebml.Void(b.IO, 6);
        return b;
    }

    private void EndCrcMaster(DynBuffer b, uint id, int lengthSize = 0, bool keep = false, bool seekEntry = false)
    {
        var d = b.Data;
        if (seekEntry) AddSeekHeadEntry(id, IO.Position);
        Ebml.Id(IO, id);
        Ebml.Length(IO, (ulong)d.Length, lengthSize);
        if (_writeCrc)
        {   // replaces the void element
            d = d[6..];
            Span<byte> crc = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(crc, ~Crc.Crc32IeeeLe.Update(uint.MaxValue, d));
            Ebml.Binary(IO, MkvId.EbmlCrc32, crc);
        }
        IO.Write(d);
        if (keep) b.Reset();
        else b.Dispose();
    }

    private void EndCrcMasterTentatively(ref Stored m, uint id)
    {
        if (!_seekable)
        {
            EndCrcMaster(m.Buffer!, id, seekEntry: true);
            m.Buffer = null;
            return;
        }
        var d = m.Buffer!.Data;
        m.Pos = IO.Position;
        AddSeekHeadEntry(id, m.Pos);
        Ebml.Binary(IO, id, d);
    }

    private void WriteSeekHead(long destination)
    {
        if (!IO.TrySeek(_seekHeadPos)) return;
        var b = StartCrcMaster();
        foreach (var (id, pos) in _seekHead)
        {
            var entry = Ebml.StartMaster(b.IO, MkvId.Seekentry, 21);
            Ebml.Id(b.IO, MkvId.Seekid);
            Ebml.Length(b.IO, (ulong)Ebml.IdSize(id));
            Ebml.Id(b.IO, id);
            Ebml.UInt(b.IO, MkvId.Seekposition, (ulong)pos);
            Ebml.EndMaster(b.IO, entry);
        }
        EndCrcMaster(b, MkvId.Seekhead);
        Ebml.Void(IO, _seekHeadPos + SeekHeadSize - IO.Position);
        IO.Seek(destination);
    }

    private void WriteAttachments()
    {
        if (_attachments == 0) return;
        var b = StartCrcMaster();
        foreach (var st in Streams)
        {
            if (st.Par.CodecType != MediaType.Attachment) continue;
            _tree.Open(MkvId.Attachedfile);
            if (Meta.Get(st.Metadata, "title") is { } title) _tree.String(MkvId.Filedesc, title);
            _tree.String(MkvId.Filename, Meta.Get(st.Metadata, "filename") ?? throw SharpFFException.InvalidArgument($"Attachment stream {st.Index} has no filename tag."));
            _tree.String(MkvId.Filemimetype, GetMimeType(st)!);
            _tree.Binary(MkvId.Filedata, st.Par.ExtraData);
            _tree.Uid(MkvId.Fileuid, _tracks[st.Index].Uid);
            _tree.Write(b.IO);
        }
        EndCrcMaster(b, MkvId.Attachments, seekEntry: true);
    }

    private static string? GetMimeType(MediaStream st) => Meta.Get(st.Metadata, "mimetype") ?? st.Par.CodecId switch
    {
        CodecId.Mjpeg => "image/jpeg", CodecId.Png or CodecId.Apng => "image/png", CodecId.Bmp => "image/x-ms-bmp", CodecId.Jpeg2000 => "image/jp2",
        CodecId.Targa => "image/x-targa", CodecId.Tiff => "image/tiff", CodecId.Gif => "image/gif", CodecId.Webp => "image/webp", CodecId.Svg => "image/svg+xml",
        CodecId.Ttf => "application/x-truetype-font", CodecId.Otf => "application/vnd.ms-opentype", CodecId.Bin_data => "application/octet-stream",
        CodecId.Text => "text/plain", _ => null,
    };

    // Tags and chapters

    private static bool IsTagWritten(string name, uint target)
    {
        ReadOnlySpan<string> own = ["title", "stereo_mode", "creation_time", "encoding_tool", "duration"];
        foreach (var s in own) if (name.Equals(s, StringComparison.OrdinalIgnoreCase)) return false;
        return !(target == MkvId.TagtargetsTrackuid && name.Equals("language", StringComparison.OrdinalIgnoreCase)
            || target == MkvId.TagtargetsAttachuid && (name.Equals("filename", StringComparison.OrdinalIgnoreCase) || name.Equals("mimetype", StringComparison.OrdinalIgnoreCase)));
    }

    private void WriteTag(Dictionary<string, string> meta, ref DynBuffer? tags, int reserved, uint target, ulong uid)
    {
        var io = _tmp.IO;
        var targets = Ebml.StartMaster(io, MkvId.Tagtargets, 4 + 1 + 8);
        if (target != 0) Ebml.Uid(io, target, uid);
        Ebml.EndMaster(io, targets);
        bool written = false;
        foreach (var (k, v) in meta)
        {
            if (!IsTagWritten(k, target)) continue;
            string key = k;
            string? lang = null;
            int dash = k.LastIndexOf('-');
            if (dash >= 0 && (lang = Languages.ToBibliographic(k[(dash + 1)..])) is not null) key = k[..dash];
            _tree.Open(MkvId.Simpletag);
            _tree.String(MkvId.Tagname, string.Create(key.Length, key, static (d, s) =>
            {
                for (int i = 0; i < d.Length; i++) d[i] = s[i] == ' ' ? '_' : s[i] is >= 'a' and <= 'z' ? (char)(s[i] - 32) : s[i];
            }));
            if (lang is not null) _tree.String(MkvId.Taglang, lang);
            _tree.String(MkvId.Tagstring, v);
            _tree.Write(io);
            written = true;
        }
        if (reserved > 0) Ebml.Void(io, reserved);
        if (reserved > 0 || written)
        {
            tags ??= StartCrcMaster();
            Ebml.Binary(tags.IO, MkvId.Tag, _tmp.Data);
        }
        _tmp.Reset();
    }

    private void WriteTags()
    {
        _wroteTags = true;
        WriteTag(Riff.RiffTags.ToNative(Metadata, MkvCodecTags.MetadataConv), ref _tags.Buffer, 0, 0, 0);
        for (int i = 0; i < _tracks.Length; i++)
        {
            var st = Streams[i];
            if (st.Par.CodecType == MediaType.Attachment) continue;
            WriteTag(Riff.RiffTags.ToNative(st.Metadata, MkvCodecTags.MetadataConv), ref _tags.Buffer, _seekable ? DurationTagSize : 0, MkvId.TagtargetsTrackuid, _tracks[i].Uid);
            if (_seekable) _tracks[i].DurationOffset = _tags.Buffer!.IO.Position - DurationTagSize;
        }
        if (_attachments > 0 && !webm)
            foreach (var st in Streams)
                if (st.Par.CodecType == MediaType.Attachment)
                    WriteTag(Riff.RiffTags.ToNative(st.Metadata, MkvCodecTags.MetadataConv), ref _tags.Buffer, 0, MkvId.TagtargetsAttachuid, _tracks[st.Index].Uid);
        if (_tags.Buffer is not null) EndCrcMasterTentatively(ref _tags, MkvId.Tags);
    }

    private void WriteChapters()
    {
        if (Chapters.Count == 0 || _wroteChapters) return;
        var b = StartCrcMaster();
        DynBuffer? late = null;
        var edition = Ebml.StartMaster(b.IO, MkvId.Editionentry);
        if (!webm) Ebml.UInt(b.IO, MkvId.Editionflagdefault, 1);
        var ids = new HashSet<long>();
        bool newIds = Chapters.Exists(c => c.Id == 0 || !ids.Add(c.Id));
        for (int i = 0; i < Chapters.Count; i++)
        {
            var c = Chapters[i];
            long start = MathUtil.RescaleQ(c.Start, c.TimeBase, s_ns), end = MathUtil.RescaleQ(c.End, c.TimeBase, s_ns);
            ulong uid = newIds ? (ulong)i + 1 : (ulong)c.Id;
            if (start < 0 || start > end || end < 0) throw SharpFFException.InvalidData($"Invalid chapter start ({start}) or end ({end}).");
            _tree.Open(MkvId.Chapteratom);
            _tree.UInt(MkvId.Chapteruid, uid);
            _tree.UInt(MkvId.Chaptertimestart, (ulong)start);
            _tree.UInt(MkvId.Chaptertimeend, (ulong)end);
            if (Meta.Get(c.Metadata, "title") is { } title)
            {
                _tree.Open(MkvId.Chapterdisplay);
                _tree.String(MkvId.Chapstring, title);
                _tree.String(MkvId.Chaplang, "und");
            }
            _tree.Write(b.IO);
            if (webm) continue;
            var meta = Riff.RiffTags.ToNative(c.Metadata, MkvCodecTags.MetadataConv);
            if (_wroteTags) WriteTag(meta, ref late, 0, MkvId.TagtargetsChapteruid, uid);
            else WriteTag(meta, ref _tags.Buffer, 0, MkvId.TagtargetsChapteruid, uid);
        }
        Ebml.EndMaster(b.IO, edition);
        _wroteChapters = true;
        EndCrcMaster(b, MkvId.Chapters, seekEntry: true);
        if (late is not null) EndCrcMaster(late, MkvId.Tags, seekEntry: true);
    }

    // Packets

    public override PacketFilter? CheckBitstream(MediaStream st, Packet pkt, out bool done)
    {
        done = true;
        if (!webm && st.Par.CodecId == CodecId.Aac) return pkt.Size > 2 && (BinaryPrimitives.ReadUInt16BigEndian(pkt.Data) & 0xfff0) == 0xfff0 ? new AdtsToAscFilter(st.Par) : null;
        if (st.Par.CodecId == CodecId.Vp9) return new Vp9SuperframeFilter();
        if (!webm && st.Par.CodecId == CodecId.Hdmv_pgs_subtitle) return new PgsFrameMergeFilter();
        return null;
    }

    /// <summary>ebml_writer_block_len.</summary>
    internal int MeasureBlock()
    {
        var p = _blockPkt;
        var t = _blockTrack;
        int size = t.Payload switch
        {
            Payload.NalUnits => NalUnits.Split(p.Data, _units),
            Payload.WavPack => WriteWavPack(null, p.Data),
            Payload.Av1 => Av1Obus.Filter(null, p.Data),
            Payload.WebVtt => p.Size + 2 + (p.GetSideData(PacketSideDataType.WebvttIdentifier)?.Length ?? 0) + (p.GetSideData(PacketSideDataType.WebvttSettings)?.Length ?? 0),
            _ => t.Offset <= p.Size ? p.Size - t.Offset : p.Size,
        };
        return checked(t.NumSize + 3 + size);
    }

    internal void WriteBlock(IOWriter io)
    {
        var p = _blockPkt;
        var t = _blockTrack;
        Ebml.Num(io, (ulong)t.Num, t.NumSize);
        io.WriteU16BE((ushort)_blockTime);
        io.WriteByte(_blockFlags);
        switch (t.Payload)
        {
            case Payload.NalUnits: NalUnits.Write(io, p.Data, _units); break;
            case Payload.WavPack: WriteWavPack(io, p.Data); break;
            case Payload.Av1: Av1Obus.Filter(io, p.Data); break;
            case Payload.WebVtt:
                io.Write(p.GetSideData(PacketSideDataType.WebvttIdentifier));
                io.WriteByte((byte)'\n');
                io.Write(p.GetSideData(PacketSideDataType.WebvttSettings));
                io.WriteByte((byte)'\n');
                io.Write(p.Data);
                break;
            default: io.Write(t.Offset <= p.Size ? p.Data[t.Offset..] : p.Data); break;
        }
    }

    /// <summary>mkv_reformat_wavpack: strips the block headers.</summary>
    private static int WriteWavPack(IOWriter? io, ReadOnlySpan<byte> d)
    {
        int total = 0;
        while (d.Length >= 32)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(d[4..]), flags = BinaryPrimitives.ReadUInt32LittleEndian(d[24..]);
            if (!d.StartsWith("wvpk"u8) || size is < 24 or > 1048576 || (size -= 24) > d.Length - 32) throw SharpFFException.InvalidData("invalid WavPack block");
            bool initial = (flags & 1 << 11) != 0, whole = initial && (flags & 1 << 12) != 0;
            total += (initial ? 4 : 0) + 8 + (whole ? 0 : 4) + (int)size;
            if (io is not null)
            {
                if (initial) io.Write(d.Slice(20, 4));
                io.Write(d.Slice(24, 8));
                if (!whole) io.WriteU32LE(size);
                io.Write(d.Slice(32, (int)size));
            }
            d = d[(32 + (int)size)..];
        }
        return total;
    }

    /// <summary>ITU-T T.35 messages with dynamic HDR metadata.</summary>
    private byte[]? _t35, _app5;

    private void AddBlockMore(Track t, ReadOnlyMemory<byte> data, ulong id)
    {
        _tree.Open(MkvId.Blockmore);
        _tree.UInt(MkvId.Blockaddid, id);
        _tree.Binary(MkvId.Blockadditional, data);
        _tree.Close();
        t.MaxBlockAddId = Math.Max(t.MaxBlockAddId, id);
    }

    /// <summary>mkv_write_block.</summary>
    private void WriteBlock(IOWriter io, MediaStream st, Track t, Packet pkt, bool key, long ts, long duration, bool forceGroup)
    {
        var par = st.Par;
        (_blockTrack, _blockPkt, _blockTime, _blockFlags) = (t, pkt, (int)(ts - _clusterPts), 0);
        _tree.Open(MkvId.Blockgroup);
        _tree.Block();
        if (duration > 0 && (par.CodecType == MediaType.Subtitle
            || t.DefaultDurationHigh > 0 && (ulong)duration != t.DefaultDurationHigh && (ulong)duration != t.DefaultDurationLow))
            _tree.UInt(MkvId.Blockduration, (ulong)duration);
        else if (par.CodecId == CodecId.Opus && OpusPacket.Samples(pkt.Data) is >= 0 and var samples && MathUtil.RescaleQ(samples, new(1, 48000), st.TimeBase) != duration)
            _tree.UInt(MkvId.Blockduration, (ulong)duration);
        bool disposable = (pkt.Flags & PacketFlags.Disposable) != 0;
        if (pkt.SideData is not null)
        {
            if (pkt.GetSideData(PacketSideDataType.SkipSamples) is { Length: >= 10 } skip && BinaryPrimitives.ReadUInt32LittleEndian(skip.AsSpan(4)) is not 0 and var end)
                _tree.SInt(MkvId.Discardpadding, MathUtil.RescaleQ(end, new(1, par.SampleRate), s_ns));
            _tree.Open(MkvId.Blockadditions);
            if (pkt.GetSideData(PacketSideDataType.MatroskaBlockadditional) is { Length: >= 8 } more && BinaryPrimitives.ReadUInt64BigEndian(more) == 1) AddBlockMore(t, more.AsMemory(8), 1);
            if (par.CodecType == MediaType.Video && pkt.GetSideData(PacketSideDataType.DynamicHdr10Plus) is { } plus)
            {
                _t35 ??= [0xB5, 0, 0x3C, 0, 1, 4, .. new byte[HdrPlus.MaxPayload]];
                AddBlockMore(t, _t35.AsMemory(0, 6 + HdrPlus.Write(plus, _t35.AsSpan(6))), 4);
            }
            if (par.CodecType == MediaType.Video && pkt.GetSideData(PacketSideDataType.DynamicHdrSmpte2094App5) is { } app5)
            {
                _app5 ??= [0xB5, 0, 0x90, 0, 1, .. new byte[HdrApp5.Size]];
                AddBlockMore(t, _app5.AsMemory(0, 5 + HdrApp5.Write(app5, _app5.AsSpan(5))), 4);
            }
            if (par.CodecType == MediaType.Video && pkt.GetSideData(PacketSideDataType.Lcevc) is { } lcevc) AddBlockMore(t, (byte[])[0xB4, 0, 0x50, 0, .. lcevc], 4);
            _tree.CloseOrDiscard();
        }
        if (!forceGroup && _tree.Count == 2)
        {
            _tree.MakeSimpleBlock();
            _blockFlags = (byte)((key ? 0x80 : 0) | (disposable ? 1 : 0));
        }
        else if (!key) _tree.SInt(MkvId.Blockreference, disposable ? 0 : t.LastTimestamp - ts);
        _tree.Write(io);
    }

    private void EndCluster(bool last = false)
    {
        if (!last && !_haveVideo) foreach (var t in _tracks) t.HasCue = false;
        _clusterPos = -1;
        EndCrcMaster(_cluster, MkvId.Cluster, keep: true);
    }

    /// <summary>mkv_check_new_extra_data.</summary>
    private void CheckNewExtraData(Packet pkt)
    {
        var par = Streams[pkt.StreamIndex].Par;
        var t = _tracks[pkt.StreamIndex];
        var io = _trackList.Buffer?.IO;
        var side = pkt.GetSideData(PacketSideDataType.NewExtradata) ?? [];
        switch (par.CodecId)
        {
            case CodecId.Aac when !webm:
                if (side.Length > 0 && io is not null)
                {
                    int output = AacSampleRates(side, ref t.SampleRate);
                    if (output == 0) output = t.SampleRate;
                    UpdateCodecPrivate(side, par, io, t, 0);
                    io.Seek(t.SampleRateOffset);
                    Ebml.Float(io, MkvId.Audiosamplingfreq, t.SampleRate);
                    Ebml.Float(io, MkvId.Audiooutsamplingfreq, output);
                }
                else if (par.ExtraData.Length == 0 && t.SampleRate == 0) throw SharpFFException.InvalidArgument("Error parsing AAC extradata, unable to determine samplerate.");
                break;
            case CodecId.Flac when !webm:
                if (side.Length == 0 || io is null) break;
                if (side.Length != par.ExtraData.Length) throw SharpFFException.InvalidArgument($"Invalid FLAC STREAMINFO metadata for output stream {pkt.StreamIndex}");
                UpdateCodecPrivate(side, par, io, t, 0);
                break;
            case CodecId.Av1:
                if (side.Length > 0 && io is not null && par.ExtraData.Length == 0) UpdateCodecPrivate(side, par, io, t, 4);
                else if (par.ExtraData.Length == 0) throw SharpFFException.InvalidData("AV1 extradata missing");
                break;
        }
    }

    private void WritePacketInternal(Packet pkt)
    {
        var st = Streams[pkt.StreamIndex];
        var par = st.Par;
        var t = _tracks[pkt.StreamIndex];
        bool sub = par.CodecType == MediaType.Subtitle, key = sub || pkt.IsKey;
        long duration = Math.Max(pkt.Duration, 0), ts = t.WriteDts ? pkt.Dts : pkt.Pts;
        if (ts == FFConst.NoPts) throw SharpFFException.InvalidArgument("Can't write packet with unknown timestamp");
        ts += t.TsOffset;
        if (_clusterPos != -1 && ts - _clusterPts is < short.MinValue or > short.MaxValue)
        {
            EndCluster();
            Log.Warn($"Starting new cluster due to timestamp jump in stream {pkt.StreamIndex}");
        }
        if (_clusterPos == -1)
        {
            StartCrcMaster(_cluster);
            _clusterPos = IO.Position;
            _clusterPts = Math.Max(0, ts);
            Ebml.UInt(_cluster.IO, MkvId.Clustertimecode, (ulong)_clusterPts);
        }
        long relative = _cluster.IO.Position;
        WriteBlock(_cluster.IO, st, t, pkt, key, ts, duration, par.CodecId == CodecId.Webvtt);
        if (key && _seekable && (par.CodecType is MediaType.Video or MediaType.Subtitle || !_haveVideo && !t.HasCue))
        {
            if (ts >= 0)
            {   // sorted by time
                int i = _cues.Count;
                while (i > 0 && _cues[i - 1].Pts > ts) i--;
                _cues.Insert(i, new(ts, pkt.StreamIndex, _clusterPos - _segmentOffset, relative, sub ? duration : 0));
            }
            t.HasCue = true;
        }
        if ((pkt.Flags & PacketFlags.Disposable) == 0) t.LastTimestamp = ts;
        _duration = Math.Max(_duration, ts + duration);
        t.Duration = Math.Max(t.Duration, ts + duration);
    }

    public override void WritePacket(Packet pkt)
    {
        var type = Streams[pkt.StreamIndex].Par.CodecType;
        if (type == MediaType.Attachment) return;
        CheckNewExtraData(pkt);
        if (_clusterPos != -1)
        {
            var t = _tracks[pkt.StreamIndex];
            long time = (t.WriteDts ? pkt.Dts : pkt.Pts) - _clusterPts + t.TsOffset, size = _cluster.IO.Position;
            bool start;
            if (_dash && type == MediaType.Video) start = pkt.IsKey;
            else if (_dash) start = type == MediaType.Audio && time > _clusterTimeLimit;
            else start = size > _clusterSizeLimit || time > _clusterTimeLimit || type == MediaType.Video && pkt.IsKey && size > 4 * 1024;
            if (start) EndCluster();
        }
        FlushAudio();
        // an audio packet waits for the next packet, so that the cluster of a video keyframe holds the audio of the same time
        if (type != MediaType.Audio) WritePacketInternal(pkt);
        else if (pkt.Size > 0) _audioPkt.Ref(pkt);
    }

    internal override bool FlushPackets()
    {
        if (_clusterPos != -1) EndCluster();
        return true;
    }

    private void FlushAudio()
    {
        if (_audioPkt.Size == 0) return;
        WritePacketInternal(_audioPkt);
        _audioPkt.Unref();
    }

    public override void WriteTrailer()
    {
        FlushAudio();
        if (_clusterPos != -1) EndCluster(last: true);
        WriteChapters();
        if (!_seekable) return;
        long end = IO.Position;
        if (_cues.Count > 0 && _reserveCues >= 0) WriteCues(ref end);
        IO.Seek(_segmentOffset - 8);
        Ebml.Length(IO, (ulong)(end - _segmentOffset), 8);
        WriteSeekHead(_info.Pos);

        var info = _info.Buffer!;
        info.IO.Seek(_durationOffset);
        Ebml.Float(info.IO, MkvId.Duration, _duration);
        EndCrcMaster(info, MkvId.Info);

        if (_trackList.Buffer is { } tracks)
        {
            foreach (var t in _tracks)
            {
                if (t.MaxBlockAddId == 0) continue;
                tracks.IO.Seek(t.MappingOffset);
                Ebml.UInt(tracks.IO, MkvId.Trackmaxblkaddid, t.MaxBlockAddId);
                if (t.MaxBlockAddId != 4) continue;
                var m = Ebml.StartMaster(tracks.IO, MkvId.Trackblkaddmapping, 8);
                Ebml.UInt(tracks.IO, MkvId.Blkaddidtype, 4);
                Ebml.UInt(tracks.IO, MkvId.Blkaddidvalue, 4);
                Ebml.EndMaster(tracks.IO, m);
            }
            IO.Seek(_trackList.Pos);
            EndCrcMaster(tracks, MkvId.Tracks);
        }
        if (_tags.Buffer is { } tags)
        {
            for (int i = 0; i < _tracks.Length; i++)
            {
                var t = _tracks[i];
                if (t.DurationOffset <= 0) continue;
                double sec = t.Duration * ((double)Streams[i].TimeBase.Num / Streams[i].TimeBase.Den);
                tags.IO.Seek(t.DurationOffset);
                var tag = Ebml.StartMaster(tags.IO, MkvId.Simpletag, 2 + 1 + 8 + 23);
                Ebml.String(tags.IO, MkvId.Tagname, "DURATION");
                string s = $"{(int)sec / 3600:00}:{(int)sec / 60 % 60:00}:{(sec % 60).ToString("F9", CultureInfo.InvariantCulture).PadLeft(12, '0')}";
                Ebml.String(tags.IO, MkvId.Tagstring, s.PadRight(DurationLength, '\0')[..DurationLength]);
                Ebml.EndMaster(tags.IO, tag);
            }
            IO.Seek(_tags.Pos);
            EndCrcMaster(tags, MkvId.Tags);
        }
        IO.Seek(end);
        if (_cuesDropped) throw SharpFFException.InvalidArgument("no space for the Cues");
    }

    private void WriteCues(ref long end)
    {
        long offset = 0, size;
        int lengthSize = 0;
        DynBuffer cues;
        while (true)
        {
            cues = StartCrcMaster();
            AssembleCues(cues.IO, offset);
            size = cues.Length;
            if (_reserveCues == 0 && !_cuesToFront) break;
            lengthSize = Ebml.LengthSize((ulong)size);
            size += 4 + lengthSize;
            if (offset + _reserveCues >= size) break;
            cues.Dispose();
            if (!_cuesToFront)
            {
                _cuesDropped = true;
                Log.Warn($"Insufficient space reserved for Cues: {_reserveCues} < {size}. No Cues will be output.");
                return;
            }
            offset = size - _reserveCues;
        }
        if (_reserveCues != 0 || _cuesToFront)
        {
            if (offset > 0)
            {
                IO.ShiftData(_cuesPos + _reserveCues, offset);
                end += offset;
            }
            IO.Seek(_cuesPos);
            if (_reserveCues == size + 1)
            {   // a void element cannot take a single byte
                lengthSize++;
                size++;
            }
        }
        EndCrcMaster(cues, MkvId.Cues, lengthSize, seekEntry: true);
        if (_reserveCues > 0)
        {
            if (size < _reserveCues) Ebml.Void(IO, _reserveCues - size);
        }
        else if (!_cuesToFront) end = IO.Position;
    }

    private void AssembleCues(IOWriter io, long offset)
    {
        for (int i = 0; i < _cues.Count;)
        {
            long pts = _cues[i].Pts;
            var tmp = _tmp.IO;
            Ebml.UInt(tmp, MkvId.Cuetime, (ulong)pts);
            foreach (var t in _tracks) t.HasCue = false;
            for (; i < _cues.Count && _cues[i].Pts == pts; i++)
            {
                var c = _cues[i];
                var t = _tracks[c.Stream];
                if (t.HasCue && Streams[c.Stream].Par.CodecType != MediaType.Subtitle) continue;
                t.HasCue = true;
                var m = Ebml.StartMaster(tmp, MkvId.Cuetrackposition, 40);
                Ebml.UInt(tmp, MkvId.Cuetrack, (ulong)t.Num);
                Ebml.UInt(tmp, MkvId.Cueclusterposition, (ulong)(c.ClusterPos + offset));
                Ebml.UInt(tmp, MkvId.Cuerelativeposition, (ulong)c.RelativePos);
                if (c.Duration > 0) Ebml.UInt(tmp, MkvId.Cueduration, (ulong)c.Duration);
                Ebml.EndMaster(tmp, m);
            }
            Ebml.Binary(io, MkvId.Pointentry, _tmp.Data);
            _tmp.Reset();
        }
    }

    public override void Dispose()
    {
        _tmp.Dispose();
        _cluster.Dispose();
        _audioPkt.Dispose();
        base.Dispose();
    }
}
