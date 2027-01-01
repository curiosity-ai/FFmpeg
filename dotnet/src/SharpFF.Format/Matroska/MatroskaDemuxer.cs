// Port of libavformat/matroskadec.c (LGPL-2.1-or-later): probing, header, tags, seek head, cues.
using System.Buffers.Binary;
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Format.Mov;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Matroska;

/// <summary>Matroska and WebM demuxer.</summary>
internal sealed partial class MatroskaDemuxer : Demuxer
{
    // filled by the EBML parser
    internal ulong TimeScale;
    internal double SegmentDuration;
    internal string? Title, MuxingApp;
    internal byte[]? DateUtc;
    internal readonly List<MkvTrack> Tracks = [];
    internal readonly List<MkvAttachment> Attachments = [];
    internal readonly List<MkvEdition> Editions = [];
    internal readonly MkvCues Cues = new();
    internal readonly List<MkvTags> TagSets = [];
    internal readonly List<MkvSeekHead> SeekHeads = [];

    private bool _isWebM, _bestFit, _strict;
    /// <summary>1: the cues are parsed at the first seek; 0: read; -1: broken.</summary>
    private int _cuesDeferred;

    internal static int Probe(ReadOnlySpan<byte> p)
    {
        if (p.Length < 5 || BinaryPrimitives.ReadUInt32BigEndian(p) != MkvId.EbmlHeader) return 0;
        ulong total = p[4];
        int mask = 0x80, size = 1;
        while (size <= 8 && (total & (uint)mask) == 0)
        {
            size++;
            mask >>= 1;
        }
        if (size > 8) return 0;
        total &= (uint)mask - 1;
        for (int n = 1; n < size; n++) total = total << 8 | (4 + n < p.Length ? p[4 + n] : 0u);
        if (total + 1 == 1UL << (7 * size)) total = (ulong)Math.Max(0, p.Length - 4 - size);
        else if ((ulong)p.Length < 4 + (ulong)size + total) return 0;
        var header = p.Slice(Math.Min(4 + size, p.Length), (int)total);
        return header.IndexOf("matroska"u8) >= 0 || header.IndexOf("webm"u8) >= 0 ? 100 : 50;
    }

    public override void ReadHeader()
    {
        try { ReadFileHeader(); }
        catch (SharpFFException x) when (Manifest) { throw new SharpFFException(ErrorCode.Failed, $"Failed to read file headers: {x.Message}"); }
        if (Manifest) DescribeManifest();
    }

    private void ReadFileHeader()
    {
        _cuesDeferred = 1;
        _live = Manifest && Options.GetInt("live", 0) != 0;
        _bestFit = Options.GetInt("best_fit_ts", 0) != 0;
        _strict = FormatUtil.Strictness(Options) >= 1;
        var ebml = new EbmlHeader();
        if (Parse(MkvSyntax.Ebml, ebml) != 0 || ebml.DocType is null) throw SharpFFException.InvalidData("EBML header parsing failed");
        if (ebml.Version > 1 || ebml.MaxSize > 8 || ebml.IdLength > 4 || ebml.DocTypeVersion > 3)
            throw SharpFFException.NotSupported($"EBML version {ebml.Version}, doctype {ebml.DocType}, doc version {ebml.DocTypeVersion}");
        if (ebml.DocType is not ("matroska" or "webm"))
        {
            if (Explode) throw SharpFFException.InvalidData($"Unknown EBML doctype '{ebml.DocType}'");
            Log.Warn($"Unknown EBML doctype '{ebml.DocType}'");
        }
        _isWebM = ebml.DocType == "webm";

        long pos = IO.Position;
        int res = Parse(MkvSyntax.Segments, this);
        while (res != 1)
        {   // try resyncing until a cluster is found
            if ((res = Resync(pos)) < 0) throw Error(res);
            pos = IO.Position;
            res = Parse(MkvSyntax.Segment, this);
            if (res == ErrIO) throw Error(res);
        }
        if (_currentId == MkvId.Cluster) DataOffset = IO.Position - 4;
        ExecuteSeekHead();

        if (TimeScale == 0) TimeScale = 1000000;
        if (!(SegmentDuration >= 0) || SegmentDuration >= (double)long.MaxValue / TimeScale) SegmentDuration = 0;
        if (SegmentDuration != 0) Duration = (long)(SegmentDuration * TimeScale * 1000 / FFConst.TimeBase);
        if (Title is not null) Meta.Set(Metadata, "title", Title);
        if (MuxingApp is not null) Meta.Set(Metadata, "encoder", MuxingApp);
        if (DateUtc is { Length: 8 })
        {   // nanoseconds since 2001-01-01
            long us = BinaryPrimitives.ReadInt64BigEndian(DateUtc) / 1000 + 978307200000000;
            if (us is > -62135596800000000 and < 253402300800000000)
                Meta.Set(Metadata, "creation_time", DateTime.UnixEpoch.AddTicks(us * 10).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture));
        }

        ParseTracks();
        AddAttachments();
        AddChapters();
        AddIndexEntries();
        ConvertTags();
        AddDolbyVisionGroup();
    }

    /// <summary>matroska_parse_dovi_streams: one profile 7 enhancement layer and one other HEVC track belong together.</summary>
    private void AddDolbyVisionGroup()
    {
        if (Streams.Count <= 1) return;
        MediaStream? bl = null, el = null;
        foreach (var st in Streams)
        {
            if (st.Par.CodecId != CodecId.Hevc) continue;
            bool enhancement = st.Par.SideData.Find(static s => s.Type == PacketSideDataType.DoviConf) is { Data: [_, _, 7, _, _, not 0, ..] };
            if ((enhancement ? el : bl) is not null) return;
            if (enhancement) el = st; else bl = st;
        }
        if (bl is null || el is null) return;
        StreamGroups.Add(new StreamGroup(StreamGroupType.DolbyVision, el.Id) { StreamIndexes = { bl.Index, el.Index }, EnhancementIndex = 1, Width = bl.Par.Width, Height = bl.Par.Height });
    }

    private void AddAttachments()
    {
        foreach (var a in Attachments)
        {
            if (a.FileName is null || a.Mime is null || a.Data is not { Length: > 0 })
            {
                Log.Warn("incomplete attachment");
                continue;
            }
            var st = NewStream();
            Meta.Set(st.Metadata, "filename", a.FileName);
            Meta.Set(st.Metadata, "mimetype", a.Mime);
            if (a.Description is not null) Meta.Set(st.Metadata, "title", a.Description);
            a.Stream = st;
            bool Is(string mime) => a.Mime.StartsWith(mime, StringComparison.Ordinal);
            st.Par.CodecId = Is("image/gif") ? CodecId.Gif : Is("image/jpeg") ? CodecId.Mjpeg : Is("image/png") ? CodecId.Png : Is("image/tiff") ? CodecId.Tiff : CodecId.None;
            if (st.Par.CodecId != CodecId.None)
            {
                var pic = new Packet();
                pic.CopyFrom(a.Data);
                (pic.StreamIndex, pic.Flags) = (st.Index, PacketFlags.Key);
                st.AttachedPic = pic;
                st.Disposition |= Disposition.AttachedPic;
                st.Par.CodecType = MediaType.Video;
                a.Data = null;
                continue;
            }
            st.Par.CodecType = MediaType.Attachment;
            st.Par.ExtraData = a.Data;
            st.Par.CodecId = Is("application/x-truetype-font") || Is("application/x-font") ? CodecId.Ttf : Is("application/vnd.ms-opentype") ? CodecId.Otf :
                Is("binary") ? CodecId.Bin_data : CodecId.None;
        }
    }

    private void AddChapters()
    {
        // the first non-ordered, non-hidden edition flagged as default, else the first non-ordered, non-hidden one
        var edition = Editions.Find(static e => e.FlagHidden == 0 && e.FlagDefault != 0 && e.FlagOrdered == 0)
            ?? Editions.Find(static e => e.FlagHidden == 0 && e.FlagOrdered == 0);
        ulong maxStart = 0;
        foreach (var c in edition?.Chapters ?? [])
        {
            if (c.Start == 1UL << 63 || c.Uid == 0 || c.FlagHidden != 0 || maxStart != 0 && c.Start <= maxStart) continue;
            c.Chapter = NewChapter((long)c.Uid, new(1, 1000000000), (long)c.Start, (long)c.End, c.Title);
            maxStart = c.Start;
        }
    }

    // ---------------------------------------------------------------- tags

    private static void ConvertTag(List<MkvTag> list, Dictionary<string, string> meta, string? prefix)
    {
        foreach (var t in list)
        {
            if (t.Name is null) continue;
            string? lang = t.Lang is not null && t.Lang != "und" ? t.Lang : null;
            string key = Limit(prefix is null ? t.Name : prefix + "/" + t.Name);
            if (t.Default != 0 || lang is null)
            {
                SetTag(meta, key, t.String);
                if (t.Sub.Count > 0) ConvertTag(t.Sub, meta, key);
            }
            if (lang is not null)
            {
                key = Limit(key + "-" + lang);
                SetTag(meta, key, t.String);
                if (t.Sub.Count > 0) ConvertTag(t.Sub, meta, key);
            }
        }
        RiffTags.ToGeneric(meta, MkvCodecTags.MetadataConv);

        static string Limit(string s) => s.Length > 1023 ? s[..1023] : s;
        // av_dict_set: a null value deletes the entry
        static void SetTag(Dictionary<string, string> meta, string key, string? value)
        {
            if (value is not null) Meta.Set(meta, key, value);
            else if (Meta.Get(meta, key) is not null) meta.Remove(meta.Keys.First(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)));
        }
    }

    private void ConvertTags()
    {
        foreach (var t in TagSets)
        {
            if (t.AttachUid != 0)
            {
                foreach (var a in Attachments) if (a.Uid == t.AttachUid && a.Stream is not null) ConvertTag(t.Tags, a.Stream.Metadata, null);
            }
            else if (t.ChapterUid != 0)
            {
                foreach (var e in Editions)
                    foreach (var c in e.Chapters) if (c.Uid == t.ChapterUid && c.Chapter is not null) ConvertTag(t.Tags, c.Chapter.Metadata, null);
            }
            else if (t.TrackUid != 0)
            {
                foreach (var k in Tracks) if (k.Uid == t.TrackUid && k.Stream is not null) ConvertTag(t.Tags, k.Stream.Metadata, null);
            }
            else ConvertTag(t.Tags, Metadata, t.TargetType);
        }
    }

    // ---------------------------------------------------------------- seek head and cues

    private MkvTrack? FindTrack(ulong num)
    {
        foreach (var t in Tracks) if (t.Num == num) return t;
        return null;
    }

    private MkvTrack? FindTrack(MediaStream st)
    {
        foreach (var t in Tracks) if (t.Stream == st) return t;
        return null;
    }

    private int ParseSeekHeadEntry(long pos)
    {
        uint savedId = _currentId;
        long before = IO.Position;
        int ret = 0;
        if (TrySeek(pos))
        {
            if (_numLevels == MaxDepth) ret = ErrInvalid;
            else
            {   // a dummy level keeps the level of the caller
                _levels[_numLevels++] = new() { Start = 0, Length = UnknownLength };
                _currentId = 0;
                ret = Parse(MkvSyntax.Segment, this);
                if (ret == LevelEnded) ret = ErrEof; // the seek went beyond the end of the file
            }
        }
        // in all instances where this is used it is safe to set the level to 1
        int ret2 = ResetStatus(savedId, before);
        return ret >= 0 ? ret2 : ret;
    }

    private void ExecuteSeekHead()
    {
        if (!IO.CanSeek) return;
        for (int i = 0; i < SeekHeads.Count; i++) // parsing an entry can add further ones
        {
            var s = SeekHeads[i];
            uint id = (uint)s.Id;
            long pos = unchecked((long)s.Pos + _segmentStart);
            if (id != s.Id || pos < _segmentStart) continue;
            int e = FindLevel1(id, pos);
            if (e < 0 || _level1[e].Parsed) continue;
            _level1[e].Pos = pos;
            if (id == MkvId.Cues) continue; // deferred until the cues are needed
            if (ParseSeekHeadEntry(pos) < 0)
            {
                _cuesDeferred = -1;
                break;
            }
            _level1[e].Parsed = true;
        }
    }

    private void AddIndexEntries()
    {
        if (Cues.Count < 2 || (FormatFlags & FormatFlags.IgnoreIndex) != 0) return;
        if (Cues.Times[1] > 1E14 / TimeScale)
        {
            Log.Warn("Dropping apparently-broken index.");
            return;
        }
        foreach (ref var p in Cues.Positions.AsSpan(0, Cues.PositionCount))
        {
            if (FindTrack(p.Track) is not { Stream: { } st } track) continue;
            long ts = (long)Cues.Times[p.Cue];
            if (track.ExactAudio) ts = MathUtil.RescaleQ(ts, track.TickTb, st.TimeBase);
            st.PacketIndex.Add(unchecked((long)p.Pos + _segmentStart), SatSub(ts, track.CodecDelayTb), 0, 0, IndexFlags.Keyframe);
        }
    }

    private void ParseCues()
    {
        if ((FormatFlags & FormatFlags.IgnoreIndex) != 0) return;
        for (int i = 0; i < _numLevel1; i++)
        {
            if (_level1[i].Id != MkvId.Cues || _level1[i].Parsed) continue;
            if (ParseSeekHeadEntry(_level1[i].Pos) < 0) _cuesDeferred = -1;
            _level1[i].Parsed = true;
            break;
        }
        AddIndexEntries();
    }

    public override void Dispose()
    {
        _queue.Clear();
        _cluster.ResetBlock();
        _pkt.Unref();
        base.Dispose();
    }
}
