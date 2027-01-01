// Port of libavformat/hls.c (LGPL-2.1-or-later). Local files only; SAMPLE-AES is missing.
using SharpFF.Codec;
using SharpFF.Format.Core;
using SharpFF.Util;

namespace SharpFF.Format.Segmenting;

/// <summary>HTTP Live Streaming playlists: every media playlist is read by its own demuxer, and their packets are merged by dts.</summary>
internal sealed partial class HlsDemuxer : Demuxer
{
    private const long NoPts = FFConst.NoPts;
    private const string DefaultExtensions =
        "3gp,aac,avi,ac3,eac3,flac,mkv,m3u8,m4a,m4s,m4v,mpg,mov,mp2,mp3,mp4,mpeg,mpegts,ogg,ogv,oga,ts,vob,vtt,wav,webvtt,cmfv,cmfa,ec3,fmp4";
    private static readonly Rational s_us = Rational.TimeBaseQ, s_mpeg = new(1, 90000);

    private int _liveStart, _maxReload, _maxHold, _maxRetry;
    private bool _preferStart, _first = true, _firstLocked;
    private long _curSeq, _firstTimestamp = NoPts, _curTimestamp = NoPts;
    private Playlist? _firstPlaylist;
    private CodecOptions _segmentOptions = [];
    private bool _noHeader;

    public override DemuxerFlags Flags =>
        DemuxerFlags.NoGenSearch | DemuxerFlags.TsDiscont | DemuxerFlags.NoByteSeek | DemuxerFlags.ShowIds | (_noHeader ? DemuxerFlags.NoHeader : 0);

    public static int Probe(ReadOnlySpan<byte> d, string url) =>
        d.StartsWith("#EXTM3U"u8) && (d.IndexOf("#EXT-X-STREAM-INF:"u8) >= 0 || d.IndexOf("#EXT-X-TARGETDURATION:"u8) >= 0 || d.IndexOf("#EXT-X-MEDIA-SEQUENCE:"u8) >= 0)
        && OptionText.HasExtension(url, "m3u8,m3u") ? 100 : 0;

    private bool FindTimestamp(Playlist p, long ts, out long seq, out long start)
    {
        long pos = _firstTimestamp == NoPts ? 0 : _firstTimestamp;
        (seq, start) = (p.StartSeq, pos);
        if (ts < pos) return true;
        for (int i = 0; i < p.Segments.Count; i++)
        {
            (seq, start) = (p.StartSeq + i, pos);
            pos += p.Segments[i].Duration;
            if (pos - ts > 0) return true;
        }
        seq = p.StartSeq + p.Segments.Count - 1;
        return !p.Finished && p.Segments.Count > 0;
    }

    private long SelectSequence(Playlist p)
    {
        if (!p.Finished && !_first && p.ReloadDue)
            try { ParsePlaylist(p.Url, p, null); }
            catch (Exception e) when (e is IOException or SharpFFException) { }
        long seq;
        if (p.Finished)
        {
            if (_curTimestamp == NoPts) return p.StartSeq;
            FindTimestamp(p, _curTimestamp, out seq, out _);
            return seq;
        }
        if (!_first && _curSeq >= p.StartSeq && _curSeq < p.StartSeq + p.Segments.Count) return _curSeq;
        seq = p.StartSeq + (_liveStart < 0 ? Math.Max(p.Segments.Count + _liveStart, 0) : Math.Min(_liveStart, p.Segments.Count - 1));
        if (!p.HasTimeOffset || !_preferStart) return seq;
        long total = p.TotalDuration, cur = _curTimestamp == NoPts ? 0 : _curTimestamp, o = p.TimeOffset;
        long start = o >= 0 ? cur + Math.Min(o, total) : o > -total ? cur + total + o : cur;
        FindTimestamp(p, start, out seq, out _);
        return seq;
    }

    public override void ReadHeader()
    {
        var o = Options;
        (_liveStart, _preferStart, _picky) = (o.Int("live_start_index", -3), o.Bool("prefer_x_start"), o.Bool("extension_picky", true));
        (_allowed, _allowedSegments) = (o.GetValueOrDefault("allowed_extensions", DefaultExtensions), o.GetValueOrDefault("allowed_segment_extensions", DefaultExtensions + ",html"));
        (_maxReload, _maxHold, _maxRetry) = (o.Int("max_reload", 100, 0), o.Int("m3u8_hold_counters", 1000, 0), o.Int("seg_max_retry", 0, 0));
        _segmentOptions = OptionText.Dictionary(o.Text("seg_format_options"));
        ParsePlaylist(Url, null, IO);
        if (_variants.Count == 0) throw new SharpFFException(ErrorCode.EndOfFile, "Empty playlist");
        if (_playlists.Count > 1 || _playlists[0].Segments.Count == 0)
            foreach (var p in _playlists.ToArray())
            {
                try { ParsePlaylist(p.Url, p, null); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or SharpFFException)
                {
                    Log.Warn($"parse_playlist error {e.Message} [{p.Url}]");
                    p.Broken = true;
                    if (_playlists.Count == 1) throw e as SharpFFException ?? new SharpFFException(ErrorCode.IO, e.Message, e);
                }
            }
        foreach (var p in _playlists) if (p.Segments.Count == 0) p.Broken = true;
        var first = _variants[0].Playlists[0];
        if (first.Finished || first.Type == PlaylistType.Event) Duration = first.TotalDuration;
        foreach (var v in _variants)
        {
            AddRenditions(v, MediaType.Audio, v.Audio);
            AddRenditions(v, MediaType.Video, v.Video);
            AddRenditions(v, MediaType.Subtitle, v.Subtitles);
        }
        AddRenditionsToPlaylists(MediaType.Audio);
        AddRenditionsToPlaylists(MediaType.Video);
        for (int i = 0; i < _variants.Count; i++)
        {
            var program = new MediaProgram(i);
            Meta.Set(program.Metadata, "variant_bitrate", _variants[i].Bandwidth.ToString());
            Programs.Add(program);
        }
        long highest = 0;
        foreach (var p in _playlists)
        {
            if (p.Segments.Count == 0) continue;
            p.CurSeq = SelectSequence(p);
            highest = Math.Max(highest, p.CurSeq);
        }
        _segmentOptions["timestamp_map"] = "1";
        _segmentOptions.TryAdd("scan_all_pmts", "0"); // only the tools turn it on
        if (o.TryGetValue("probesize", out var probe)) _segmentOptions.TryAdd("probesize", probe);
        _segmentOptions.TryAdd("analyzeduration", o.GetValueOrDefault("analyzeduration", "0") is var a and not "0" ? a : "4000000");
        for (int i = 0; i < _playlists.Count; i++) if (_playlists[i].Segments.Count > 0) Open(_playlists[i], i, highest);
        UpdateNoHeader();
    }

    private void Open(Playlist p, int index, long highest)
    {
        (p.Index, p.Needed) = (index, true);
        if (!p.Finished && p.CurSeq == highest - 1 && highest < p.StartSeq + p.Segments.Count) p.CurSeq = highest;
        string url = p.Segments[0].Url;
        var io = p.IsSubtitle ? new IOReader(new MemoryStream("WEBVTT\n"u8.ToArray())) : new IOReader(p, 32768, true);
        try
        {
            if (Sampled(p) && p.Renditions.Count > 0 && p.Renditions[0].Type == MediaType.Audio) p.ReadAudioSetup();
            if (Sampled(p) && p.IdTimestamped != 0 && p.AudioSetup is { Codec: not CodecId.None } setup) p.Format = FormatRegistry.FindDemuxer(setup.Format);
            else
            {
                p.Format = FormatRegistry.Probe(io, url) ?? throw p.Failure ?? SharpFFException.InvalidData($"Error when loading first segment '{url}'");
                if (p.Failure is not null) throw p.Failure;
                p.Rewind();
                foreach (var s in p.Segments) TestSegment(p.Format, s);
            }
        }
        catch
        {
            io.Dispose();
            throw;
        }
        var options = ChildMuxer.Copy(_segmentOptions);
        if (Sampled(p) && IsMov(p)) options.TryAdd("decryption_key", Convert.ToHexStringLower(p.Key));
        var d = p.Inner = FormatRegistry.OpenNested(io, url, p.Format!, options, false, x => { foreach (var (k, v) in p.IdMetadata) Meta.Set(x.Metadata, k, v); });
        if (p.DeferredExtra is { } extra)
        {
            p.DeferredExtra = null;
            if (d.Name is not ("aac" or "ac3" or "eac3" or "mp3") || d.Streams.Count != 1) extra.Pictures.Clear();
            extra.Chapters.Clear();
            Id3.Apply(extra, d, d.NewStream);
            d.QueueAttachedPictures();
        }
        if (p.IdTimestamped == -1) Log.Warn("No expected HTTP requests have been made");
        if (p.IdTimestamped != 0 || p.Renditions.Count > 0 && p.Renditions[0].Type == MediaType.Audio)
        {
            if (Sampled(p) && d.Streams.Count == 1 && p.AudioSetup is { HasData: true } info) info.Apply(d.Streams[0]);
            else d.Analyze();
        }
        p.HasNoHeader = (d.Flags & DemuxerFlags.NoHeader) != 0;
        UpdateStreams(p);
        if (p.Outer.Count > 0) foreach (var (k, v) in d.Metadata) Meta.Set(p.Outer[0].Metadata, k, v);
        if (p.IsSubtitle)
        {
            p.CloseSubtitle();
            p.Needed = false;
            p.Outer[0].Discard = true;
        }
        foreach (var t in (ReadOnlySpan<MediaType>)[MediaType.Audio, MediaType.Video, MediaType.Subtitle]) AddRenditionMetadata(p, t);
    }

    private static bool Sampled(Playlist p) => p.Current?.KeyType == KeyType.SampleAes;
    private static bool IsMov(Playlist p) => p.Format!.Name.Contains("mov");

    private static void AddRenditionMetadata(Playlist p, MediaType type)
    {
        int n = 0;
        foreach (var st in p.Outer)
        {
            if (st.Par.CodecType != type) continue;
            for (; n < p.Renditions.Count; n++)
            {
                var r = p.Renditions[n];
                if (r.Type != type) continue;
                if (r.Language.Length > 0) Meta.Set(st.Metadata, "language", r.Language);
                if (r.Name.Length > 0) Meta.Set(st.Metadata, "comment", r.Name);
                st.Disposition |= r.Disposition;
            }
            if (n >= p.Renditions.Count) break;
        }
    }

    private static void CopyStream(MediaStream st, Playlist p, MediaStream ist)
    {
        st.Par = ist.Par.Clone();
        if (p.IdTimestamped != 0) st.SetTimeBase(1, 90000, 33); else st.SetTimeBase(ist.TimeBase.Num, ist.TimeBase.Den, ist.PtsWrapBits);
        st.Disposition |= ist.Disposition;
        foreach (var (k, v) in ist.Metadata) Meta.Set(st.Metadata, k, v);
        ParametersChanged(st);
    }

    /// <summary>update_streams_from_subdemuxer.</summary>
    private void UpdateStreams(Playlist p)
    {
        while (p.Outer.Count < p.Inner!.Streams.Count)
        {
            var ist = p.Inner.Streams[p.Outer.Count];
            var st = NewStream();
            st.Id = p.Index;
            p.Outer.Add(st);
            Variant? first = null;
            bool same = true;
            for (int i = 0; i < _variants.Count; i++)
                foreach (var x in _variants[i].Playlists)
                {
                    if (x != p) continue;
                    if (!Programs[i].StreamIndexes.Contains(st.Index)) Programs[i].StreamIndexes.Add(st.Index);
                    first ??= _variants[i];
                    same &= first.Bandwidth == _variants[i].Bandwidth;
                }
            if (first is not null && same) Meta.Set(st.Metadata, "variant_bitrate", first.Bandwidth.ToString());
            CopyStream(st, p, ist);
            if (_firstTimestamp != NoPts) st.StartTime = MathUtil.RescaleQ(_firstTimestamp, s_us, st.TimeBase);
        }
    }

    private void UpdateNoHeader() => _noHeader = _playlists.Exists(static p => p.HasNoHeader);

    // ----- packets -----

    private static Rational TimeBaseOf(Playlist p) => p.IdTimestamped != 0 ? s_mpeg : p.Inner!.Streams[p.Pkt.StreamIndex].TimeBase;

    private void CheckDiscard()
    {
        foreach (var p in _playlists)
        {
            if (p.Broken) continue;
            bool needed = p.IsNeeded();
            if (needed && !p.Needed)
            {
                p.Needed = true;
                p.CurSeq = SelectSequence(p);
                p.Reset();
                foreach (var st in p.Outer) FlushStream(st);
                if (_curTimestamp != NoPts) (p.SeekTimestamp, p.SeekFlags, p.SeekStream) = (SatAdd(_curTimestamp, p.TsOffset != NoPts ? p.TsOffset : 0), SeekFlags.Any, -1);
            }
            else if (!needed && p.Needed)
            {
                p.Reset();
                p.Needed = false;
            }
        }
    }

    /// <summary>fill_timing_for_id3_timestamped_stream.</summary>
    private static void SetId3Timing(Playlist p)
    {
        var k = p.Pkt;
        var tb = p.Inner!.Streams[k.StreamIndex].TimeBase;
        if (p.IdOffset >= 0)
        {
            k.Dts = SatAdd(p.IdTimestamp, MathUtil.RescaleQ(p.IdOffset, tb, s_mpeg));
            p.IdOffset = k.Duration != 0 ? SatAdd(p.IdOffset, k.Duration) : -1;
        }
        else k.Dts = NoPts;
        if (k.Duration != 0) k.Duration = MathUtil.RescaleQ(k.Duration, tb, s_mpeg);
        k.Pts = NoPts;
    }

    private long MediaPosition()
    {
        if (_curTimestamp != NoPts) return _curTimestamp;
        foreach (var p in _playlists)
            if (!p.IsSubtitle && p.Needed && p.HasPacket && p.Pkt.Dts != NoPts) return MathUtil.RescaleQ(p.Pkt.Dts, TimeBaseOf(p), s_us);
        return NoPts;
    }

    private static void Unwrap(Packet p, Rational tb, long reference)
    {
        if (p.Pts == NoPts) return;
        long pts = MathUtil.RescaleQ(p.Pts, tb, s_mpeg), d = pts - reference;
        pts -= (d >= 0 ? d + (1L << 32) : d - (1L << 32)) / (1L << 33) * (1L << 33);
        p.Pts = p.Dts = MathUtil.RescaleQ(pts, s_mpeg, tb);
    }

    private void UnwrapCue(Playlist p)
    {
        var tb = p.Inner!.Streams[p.Pkt.StreamIndex].TimeBase;
        long r = MediaPosition();
        if (r != NoPts)
        {
            r = MathUtil.RescaleQ(r, s_us, s_mpeg);
            if (p.Unanchored)
            {
                foreach (var c in p.PrevCues) Unwrap(c, tb, r);
                foreach (var c in p.CurCues) Unwrap(c, tb, r);
                (p.PrevCuePos, p.Unanchored) = (0, false);
            }
            Unwrap(p.Pkt, tb, r);
        }
        else
        {
            p.Unanchored = true;
            if (p.LastCuePts != NoPts) Unwrap(p.Pkt, tb, MathUtil.RescaleQ(p.LastCuePts, tb, s_mpeg));
        }
        p.LastCuePts = p.Pkt.Pts;
    }

    private static bool IsRepeated(Playlist p)
    {
        while (p.PrevCuePos < p.PrevCues.Count && p.PrevCues[p.PrevCuePos].Pts < p.Pkt.Pts) p.PrevCuePos++;
        for (int i = p.PrevCuePos; i < p.PrevCues.Count && p.PrevCues[i].Pts == p.Pkt.Pts; i++)
        {
            var c = p.PrevCues[i];
            if (c.Duration != p.Pkt.Duration || !c.Data.SequenceEqual(p.Pkt.Data)) continue;
            byte[] a = c.GetSideData(PacketSideDataType.WebvttSettings) ?? [], b = p.Pkt.GetSideData(PacketSideDataType.WebvttSettings) ?? [];
            if (a.AsSpan().SequenceEqual(b)) return true;
        }
        return false;
    }

    /// <summary>read_subtitle_packet: every segment is a file of its own.</summary>
    private bool ReadCue(Playlist p)
    {
        while (true)
        {
            if (p.Inner is null)
            {
                if (!p.PrepareSubtitle() || p.Current is not { } seg) return false;
                if (seg.Discontinuity != p.CueDiscontinuity)
                {
                    p.ForgetCues();
                    p.CueDiscontinuity = seg.Discontinuity;
                }
                p.Inner = FormatRegistry.OpenNested(new(p, 32768, true), seg.Url, FormatRegistry.FindDemuxer("webvtt")!, ChildMuxer.Copy(_segmentOptions), false);
            }
            while (p.Inner.ReadFrame(p.Pkt))
            {
                UnwrapCue(p);
                bool repeated = IsRepeated(p);
                var cue = new Packet();
                cue.Ref(p.Pkt);
                p.CurCues.Add(cue);
                if (!repeated) return true;
                p.Pkt.Unref();
            }
            p.CloseSubtitle();
            _curSeq = ++p.CurSeq;
            foreach (var c in p.PrevCues) c.Dispose();
            p.PrevCues.Clear();
            (p.PrevCues, p.CurCues, p.PrevCuePos) = (p.CurCues, p.PrevCues, 0);
        }
    }

    /// <summary>The first timestamp of the presentation, and how far this playlist is from it.</summary>
    private void Anchor(Playlist p)
    {
        if (p.IsSubtitle)
        {
            if (p.TsOffset == NoPts) p.TsOffset = 0;
            return;
        }
        if (p.Pkt.Dts == NoPts || p.TsOffset != NoPts && (_firstLocked || _firstPlaylist != p || p.CurSeq > p.FirstReadSeq + 1)) return;
        bool adjusted = false;
        long skipped = p.FirstReadSeq - p.StartSeq, ts = MathUtil.RescaleQ(p.Pkt.Pts != NoPts ? p.Pkt.Pts : p.Pkt.Dts, TimeBaseOf(p), s_us);
        for (int k = 0; k < skipped && k < p.Segments.Count; k++) ts = SatSub(ts, p.Segments[k].Duration);
        if (_firstTimestamp == NoPts) (_firstTimestamp, _firstPlaylist, adjusted) = (ts, p, true);
        else if (_firstPlaylist == p)
        {
            long delta = SatSub(_firstTimestamp, ts);
            if (delta > 0 && delta <= p.TargetDuration)
            {
                _firstTimestamp = ts;
                foreach (var x in _playlists) if (x.TsOffset != NoPts && !x.IsSubtitle) x.TsOffset = SatAdd(x.TsOffset, delta);
                adjusted = true;
            }
        }
        if (p.TsOffset == NoPts) p.TsOffset = SatSub(ts, _firstTimestamp);
        if (adjusted) foreach (var st in Streams) st.StartTime = MathUtil.RescaleQ(_firstTimestamp, s_us, st.TimeBase);
    }

    /// <summary>Reads until the packet for the seek target is there. It may be empty, as some cues are.</summary>
    private void Fill(Playlist p) => p.HasPacket = Read(p);

    private bool Read(Playlist p)
    {
        while (true)
        {
            if (!(p.IsSubtitle ? ReadCue(p) : p.Inner!.ReadFrame(p.Pkt)))
            {
                p.Pkt.Unref();
                return false;
            }
            if (p.IdTimestamped != 0 && p.Pkt.StreamIndex == 0) SetId3Timing(p);
            Anchor(p);
            if (Sampled(p) && !IsMov(p)) (_decryptor ??= new()).Decrypt(p.Inner!.Streams[p.Pkt.StreamIndex].Par.CodecId, p.Pkt, p.Key, p.Current!.Iv);
            if (p.SeekTimestamp == NoPts) return true;
            if (p.SeekStream < 0 || p.SeekStream == p.Pkt.StreamIndex)
            {
                if (p.Pkt.Dts == NoPts)
                {
                    p.SeekTimestamp = NoPts;
                    return true;
                }
                var tb = TimeBaseOf(p);
                if (MathUtil.RescaleQRnd(p.Pkt.Dts, tb, s_us, Rounding.Down) >= p.SeekTimestamp && ((p.SeekFlags & SeekFlags.Any) != 0 || p.Pkt.IsKey))
                {
                    p.SeekTimestamp = NoPts;
                    return true;
                }
                if (p.IsSubtitle && p.Pkt.Duration > 0 && MathUtil.RescaleQRnd(p.Pkt.Dts + p.Pkt.Duration, tb, s_us, Rounding.Down) > p.SeekTimestamp) return true;
            }
            p.Pkt.Unref();
        }
    }

    private HlsSampleDecryptor? _decryptor;

    private static bool IsBefore(Playlist a, Playlist b)
    {
        if (a.Pkt.Dts == NoPts) return true;
        if (b.Pkt.Dts == NoPts) return false;
        long c = (MathUtil.RescaleQ(a.Pkt.Dts, TimeBaseOf(a), s_mpeg) - MathUtil.RescaleQ(b.Pkt.Dts, TimeBaseOf(b), s_mpeg)) & (1L << 33) - 1;
        return c > 1L << 32; // av_compare_mod
    }

    public override bool ReadPacket(Packet pkt)
    {
        CheckDiscard();
        _first = false;
        Playlist? min = null;
        for (bool unanchored = false; ; unanchored = true)
        {
            bool deferred = false;
            foreach (var p in _playlists)
            {
                if (!p.Needed || p.HasPacket || p.Broken) continue;
                if (p.IsSubtitle && !unanchored && MediaPosition() == NoPts) deferred = true;
                else Fill(p);
            }
            foreach (var p in _playlists)
            {
                if (!p.HasPacket) continue;
                if (p.IsSubtitle) UnwrapCue(p);
                if (min is null || IsBefore(p, min)) min = p;
            }
            if (min is not null) break;
            if (!deferred) return false;
        }
        UpdateStreams(min);
        if (min.HasNoHeader && (min.Inner!.Flags & DemuxerFlags.NoHeader) == 0)
        {
            min.HasNoHeader = false;
            UpdateNoHeader();
        }
        var ist = min.Inner!.Streams[min.Pkt.StreamIndex];
        var st = min.Outer[min.Pkt.StreamIndex];
        // timed ID3 tags, and those between ADTS frames
        if (ist.Par.CodecId == CodecId.Timed_id3) foreach (var (k, v) in ist.Metadata) Meta.Set(st.Metadata, k, v);
        if (min.Inner.Name == "aac") foreach (var (k, v) in min.Inner.Metadata) Meta.Set(min.Outer[0].Metadata, k, v);
        pkt.MoveFrom(min.Pkt);
        min.HasPacket = false;
        pkt.StreamIndex = st.Index;
        if (pkt.Dts != NoPts && (!min.IsSubtitle || _firstTimestamp != NoPts)) _curTimestamp = MathUtil.RescaleQ(pkt.Dts, ist.TimeBase, s_us);
        if (ist.Par.CodecId != st.Par.CodecId) CopyStream(st, min, ist);
        return true;
    }

    public override bool Seek(int stream, long timestamp, SeekFlags flags)
    {
        if ((flags & SeekFlags.Byte) != 0 || _unseekable) return false;
        var target = Streams[stream];
        long ts = MathUtil.RescaleQRnd(timestamp, target.TimeBase, s_us, Rounding.Down);
        if (_playlists.Find(p => p.Outer.Contains(target)) is not { } sp) return false;
        long first = _firstTimestamp == NoPts ? 0 : _firstTimestamp;
        if (!sp.Finished)
        {
            long elapsed = Now - sp.LoadTime;
            if ((ts >= first + sp.TotalDuration || sp.Type == PlaylistType.Unspecified && ts < first + elapsed + sp.TargetDuration) && sp.ReloadDue)
                try { ParsePlaylist(sp.Url, sp, null); }
                catch (Exception e) when (e is IOException or SharpFFException) { }
            first = _firstTimestamp == NoPts ? 0 : _firstTimestamp;
        }
        else if (Duration > 0 && Duration < ts - first) return false;
        if (!FindTimestamp(sp, ts, out long seq, out long start)) return false;
        bool snapped = false;
        if (target.Par.CodecType == MediaType.Video && (flags & SeekFlags.Backward) != 0 && (flags & SeekFlags.Any) == 0) (ts, snapped) = (start, true);
        _firstLocked = true;
        (sp.CurSeq, sp.SeekStream) = (seq, sp.Outer.IndexOf(target));
        foreach (var st in Streams) st.State.PtsWrapReference = NoPts;
        foreach (var p in _playlists)
        {
            p.Reset();
            p.SeekTimestamp = p.TsOffset != NoPts ? SatAdd(ts, p.TsOffset) : ts;
            p.SeekFlags = flags;
            if (p == sp && snapped && seq - p.StartSeq is >= 0 and var i && i < p.Segments.Count) p.SeekTimestamp = SatSub(p.SeekTimestamp, p.Segments[(int)i].Duration);
            if (p != sp)
            {
                FindTimestamp(p, ts, out long other, out _);
                p.CurSeq = other;
                p.SeekStream = -1;
                p.SeekFlags |= SeekFlags.Any;
            }
            p.ResetSequence();
        }
        _curTimestamp = ts;
        return true;
    }

    public override void Dispose()
    {
        foreach (var p in _playlists) p.Dispose();
        _decryptor?.Dispose();
        base.Dispose();
    }
}
