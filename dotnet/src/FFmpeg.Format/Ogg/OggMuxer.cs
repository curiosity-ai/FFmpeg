// Port of libavformat/ogg/muxer.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Codec;
using FFmpeg.Util;

namespace FFmpeg.Format.Ogg;

/// <summary>The ogg, oga, ogv, spx and opus muxers.</summary>
public sealed class OggMuxer(bool nonStrict) : Muxer
{
    private readonly List<OggPage> _pages = [];
    private readonly Stack<OggPage> _free = new();
    private OggMuxStream[] _os = [];
    private long _prefDuration, _startPreroll;
    private int _serialOffset;
    private bool _failed;
    /// <summary>A new link could not be started, the packets that follow are dropped.</summary>
    private bool _ended;

    public override bool TsNonStrict => nonStrict;

    // ---------------------------------------------------------------- pages

    private OggPage NewPage(int stream)
    {
        var p = _free.TryPop(out var f) ? f : new OggPage();
        p.Stream = stream;
        ResetPage(p);
        return p;
    }

    private static void ResetPage(OggPage p)
    {
        p.Granule = -1;
        p.Flags = p.SegCount = p.Size = 0;
        p.Header = false;
    }

    private void WritePage(OggPage p, int extraFlags)
    {
        var os = _os[p.Stream];
        Span<byte> h = stackalloc byte[27 + 255];
        "OggS\0"u8.CopyTo(h);
        h[5] = (byte)(p.Flags | extraFlags);
        BinaryPrimitives.WriteInt64LittleEndian(h[6..], p.Granule);
        BinaryPrimitives.WriteUInt32LittleEndian(h[14..], os.Serial);
        BinaryPrimitives.WriteUInt32LittleEndian(h[18..], os.PageCounter++);
        h.Slice(22, 4).Clear();
        h[26] = (byte)p.SegCount;
        p.Segments.AsSpan(0, p.SegCount).CopyTo(h[27..]);
        h = h[..(27 + p.SegCount)];
        var data = p.Data.AsSpan(0, p.Size);
        BinaryPrimitives.WriteUInt32BigEndian(h[22..], Crc.Crc32Ieee.Update(Crc.Crc32Ieee.Update(0, h), data));
        IO.Write(h);
        IO.Write(data);
        os.PageCount--;
    }

    private long ToUs(int stream, long granuleTs) => MathUtil.RescaleQ(granuleTs, Streams[stream].TimeBase, Rational.TimeBaseQ);

    /// <summary>ogg_compare_granule: next is later than page.</summary>
    private bool IsLater(OggPage next, OggPage page) => next.Granule != -1 && page.Granule != -1 &&
        ToUs(next.Stream, _os[next.Stream].ToTimestamp(next.Granule)) > ToUs(page.Stream, _os[page.Stream].ToTimestamp(page.Granule));

    /// <summary>ogg_buffer_page: queues the current page of the stream and starts a new one; returns the queued page.</summary>
    private OggPage BufferPage(OggMuxStream os)
    {
        var l = os.Page;
        int earlier = os.PageCount++;
        os.Page = NewPage(l.Stream);
        os.Page.StartGranule = os.ToTimestamp(l.Granule);
        // A page with no completed packet has no granule to sort by: keep each stream's pages in packet order across such pages
        int i = 0;
        for (; i < _pages.Count; i++)
        {
            var p = _pages[i];
            if (p.Stream == l.Stream) earlier--;
            else if (earlier == 0 && !p.Header && IsLater(p, l)) break;
        }
        _pages.Insert(i, l);
        return l;
    }

    /// <summary>ogg_buffer_data; keepOpen leaves the page completing the packet open until the caller ends it.</summary>
    private void BufferData(MediaStream st, OggMuxStream os, ReadOnlySpan<byte> p, long granule, bool header, bool keepOpen)
    {
        int total = p.Length / 255 + 1;
        bool flush = false;
        // Frames after a gap and keyframes need a timestamp of their own
        if (st.Par.CodecType == MediaType.Video && !header &&
            (os.ToTimestamp(granule) > os.ToTimestamp(os.LastGranule) + 1 || os.GranuleKeyMask != 0 && (granule & os.GranuleKeyMask) == 0))
        {
            if (os.Page.Granule != -1) BufferPage(os);
            flush = true;
        }
        // A page kept open can be full. Otherwise avoid a continued page
        if (os.Page.SegCount == 255 || !header && os.Page.Size > 0 && OggPage.MaxSize - os.Page.Size < p.Length) BufferPage(os);

        for (int i = 0; i < total;)
        {
            var page = os.Page;
            int segments = Math.Min(total - i, 255 - page.SegCount);
            if (i > 0 && page.SegCount == 0) page.Flags |= 1; // continued packet
            page.Header |= header;
            page.Segments.AsSpan(page.SegCount, segments - 1).Fill(255);
            page.SegCount += segments - 1;
            int len = Math.Min(p.Length, segments * 255);
            page.Segments[page.SegCount++] = (byte)(len - (segments - 1) * 255);
            p[..len].CopyTo(page.Data.AsSpan(page.Size));
            p = p[len..];
            i += segments;
            page.Size += len;
            if (i == total) page.Granule = granule;

            if (page.SegCount == 255)
            {
                if (!keepOpen || i < total) BufferPage(os);
            }
            else if (!header && !keepOpen && _prefDuration > 0 &&
                unchecked(ToUs(page.Stream, os.ToTimestamp(page.Granule)) - ToUs(page.Stream, page.StartGranule)) >= _prefDuration) BufferPage(os);
        }
        if (flush && os.Page.Granule != -1) BufferPage(os);
    }

    /// <summary>ogg_write_pages; flush: 0 keeps the last page of each stream, 1 ends the link, 2 writes everything.</summary>
    private void WritePages(int flush)
    {
        int n = 0;
        for (; n < _pages.Count; n++)
        {
            var p = _pages[n];
            var os = _os[p.Stream];
            if (os.HeadersHeld && flush != 1) break;
            // The last data page of a stream waits for EOS; a page still being filled is later than any queued one
            if (os.PageCount < 2 && os.Page.SegCount == 0 && flush == 0 && !p.Header) break;
            WritePage(p, flush == 1 && os.PageCount == 1 ? 4 : 0);
            _free.Push(p);
        }
        _pages.RemoveRange(0, n);
    }

    // ---------------------------------------------------------------- links

    private void SetSerial(int index)
    {
        var os = _os[index];
        uint serial;
        if (BitExact && _serialOffset >= 0) serial = (uint)(index + _serialOffset);
        else if (BitExact)
        {   // derived from the headers, so links muxed apart are unlikely to share one
            serial = (uint)index;
            foreach (var h in os.Header) if (h is not null) serial = Crc.Crc32Ieee.Update(serial, h);
        }
        else serial = (uint)Random.Shared.NextInt64(1L << 32);
        while (Array.Exists(_os, o => o is not null && o != os && o.Serial == serial)) serial++;
        os.Serial = serial;
    }

    /// <summary>ogg_init.</summary>
    private void Init()
    {
        foreach (var o in _os) o?.Primer?.Dispose();
        _os = new OggMuxStream[Streams.Count];
        for (int i = 0; i < _os.Length; i++)
        {
            var st = Streams[i];
            bool audio = st.Par.CodecType == MediaType.Audio;
            if (audio) OggDemuxer.SetPts(st, 1, (uint)st.Par.SampleRate);
            var m = OggMuxMapping.Create(st.Par.CodecId) ?? throw FFmpegException.InvalidArgument($"Unsupported codec id in stream {i}");
            if (st.Par.ExtraData.Length == 0 && !m.OptionalExtraData) throw FFmpegException.InvalidData("No extradata present");
            var os = _os[i] = new(m) { StartPending = audio, HeadersHeld = audio && m.HasStartTrim && Streams.Count == 1, Page = NewPage(i) };
            os.Page.Granule = os.Page.StartGranule = 0;
            foreach (var (k, v) in Metadata) Meta.Set(st.Metadata, k, v, overwrite: false);
            m.Init(this, st, os);
            SetSerial(i);
        }
    }

    public override void WriteHeader()
    {
        _serialOffset = Options.GetInt("serial_offset", -1);
        _prefDuration = Options.TryGetValue("page_duration", out var d) ? long.Parse(d) : 1000000;
        _startPreroll = Options.TryGetValue("start_preroll", out var r) ? ParseDuration(r) : -1;
        Init();
        WriteLinkHeader();
    }

    /// <summary>AV_OPT_TYPE_DURATION: seconds, or a number with a unit.</summary>
    private static long ParseDuration(string s)
    {
        var (n, scale) = s.EndsWith("us", StringComparison.Ordinal) ? (s[..^2], 1m) : s.EndsWith("ms", StringComparison.Ordinal) ? (s[..^2], 1000m) :
            (s.EndsWith('s') ? s[..^1] : s, 1000000m);
        return decimal.TryParse(n, System.Globalization.CultureInfo.InvariantCulture, out var v) ? (long)(v * scale) : throw FFmpegException.InvalidArgument($"invalid start_preroll '{s}'");
    }

    private void WriteLinkHeader()
    {
        for (int j = 0; j < _os.Length; j++)
        {
            var os = _os[j];
            os.Page.Flags |= 2; // bos
            BufferData(Streams[j], os, os.Header[0], 0, true, false);
            if (os.Page.SegCount > 0) BufferPage(os);
        }
        for (int j = 0; j < _os.Length; j++)
        {
            var os = _os[j];
            for (int i = 1; i < 3; i++) if (os.Header[i] is { Length: > 0 } h) BufferData(Streams[j], os, h, 0, true, false);
            os.Page.Header = true;
            BufferPage(os);
        }
        _os[^1].Page.StartGranule = FFConst.NoPts;
        WritePages(2);
    }

    /// <summary>ogg_skip_new_link: new metadata is dropped, but new extradata ends the output, as the packets that follow need its headers.</summary>
    private void SkipNewLink(byte[]? newExtraData, string reason)
    {
        Log.Warn(newExtraData is null ? $"{reason}: new metadata ignored" : $"{reason}: ending the output at the current link");
        _ended |= newExtraData is not null;
    }

    private void CheckNewLink(Packet pkt)
    {
        if (pkt.SideData is null) return;
        var st = Streams[pkt.StreamIndex];
        var os = _os[pkt.StreamIndex];
        byte[]? meta = pkt.GetSideData(PacketSideDataType.StringsMetadata), extra = pkt.GetSideData(PacketSideDataType.NewExtradata);
        if (extra is not null && extra.AsSpan().SequenceEqual(st.Par.ExtraData)) extra = null;
        if (meta is null && extra is null) return;
        // The headers of the first link are written from the stream parameters before any packet
        if (!os.PacketSeen)
        {
            if (extra is not null) Log.Warn("New extradata on the first packet ignored: the stream headers are already written!");
            return;
        }
        if (Streams.Count > 1)
        {
            SkipNewLink(extra, "Multiple streams present");
            return;
        }
        if (!os.Mapping.NewLinks)
        {
            SkipNewLink(extra, "This codec does not support starting a new Ogg link");
            return;
        }
        if (os.Mapping.NewLinkRefused(st, pkt, extra) is { } refused)
        {
            SkipNewLink(extra, refused);
            return;
        }
        // A link of which nothing is written yet is replaced, keeping its timing
        bool replaced = os.HeadersHeld && os.StartPending, rebased = !replaced || os.Rebased;
        _failed = true;
        if (replaced)
        {
            foreach (var p in _pages) _free.Push(p);
            _pages.Clear();
        }
        else WriteTrailer();
        if (meta is not null)
        {
            st.Metadata = [];
            Unpack(meta, st.Metadata);
        }
        if (extra is not null) st.Par.ExtraData = [.. extra];
        Init();
        os = _os[0];
        // Each link restarts its timestamps, the input packets do not
        os.Rebased = rebased;
        os.LinkStartPending = rebased && st.Par.CodecType == MediaType.Audio;
        WriteLinkHeader();
        _failed = false;
    }

    /// <summary>av_packet_unpack_dictionary.</summary>
    private static void Unpack(ReadOnlySpan<byte> d, Dictionary<string, string> m)
    {
        if (d.IsEmpty) return;
        if (d[^1] != 0) throw FFmpegException.InvalidData("invalid metadata side data");
        while (!d.IsEmpty)
        {
            string key = Next(ref d);
            if (d.IsEmpty || key.Length == 0) throw FFmpegException.InvalidData("invalid metadata side data");
            Meta.Set(m, key, Next(ref d));
        }

        static string Next(ref ReadOnlySpan<byte> d)
        {
            int n = d.IndexOf((byte)0);
            string s = System.Text.Encoding.UTF8.GetString(d[..n]);
            d = d[(n + 1)..];
            return s;
        }
    }

    // ---------------------------------------------------------------- packets

    private static long SkipSideData(Packet p, int offset) =>
        p.GetSideData(PacketSideDataType.SkipSamples) is { Length: >= 10 } s ? BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(offset)) : 0;

    /// <summary>ogg_buffer_packet.</summary>
    private void BufferPacket(MediaStream st, OggMuxStream os, Packet pkt, long linkPts, bool keepOpen)
    {
        bool own = os.Mapping.HasPacketGranule;
        long granule = own ? os.Mapping.PacketGranule(os, pkt, linkPts) : linkPts + pkt.Duration + os.PacketGranuleOffset;
        if (os.Page.StartGranule == FFConst.NoPts) os.Page.StartGranule = own ? linkPts : linkPts + os.PacketGranuleOffset;
        BufferData(st, os, pkt.Data, granule, false, keepOpen);
        os.LastGranule = granule;
    }

    /// <summary>ogg_set_start_trim: into the held header packets and the page of the identification header.</summary>
    private void SetStartTrim(int index, OggMuxStream os, long trim)
    {
        os.Mapping.SetStartTrim(os, trim);
        if (_pages.Find(p => p.Stream == index && (p.Flags & 2) != 0) is { } p)
            os.Header[0].AsSpan(0, Math.Min(os.Header[0]!.Length, p.Size)).CopyTo(p.Data);
        if (BitExact && _serialOffset < 0) SetSerial(index);
    }

    /// <summary>Largest error of timestamps rounded by the input: Matroska rounds them to the millisecond.</summary>
    private static long Rounding(MediaStream st) => MathUtil.RescaleQ(1, new(1, 1000), st.TimeBase);

    private static long DecoderStartSkip(OggMuxStream os, Packet pkt) => SkipSideData(pkt, 0) is not 0 and var s ? s : os.CodecStartTrim;

    private long StartPreroll(MediaStream st, OggMuxStream os) => os.Mapping.StartPreroll != OggStartPreroll.Duration ? 0 :
        MathUtil.RescaleQ(_startPreroll >= 0 ? _startPreroll : os.Mapping.StartPrerollUs, Rational.TimeBaseQ, st.TimeBase);

    /// <summary>ogg_preroll_packet_start: link timestamp of the first coded sample of a packet before the start of the link.</summary>
    private static long PrerollPacketStart(MediaStream st, OggMuxStream os, Packet pkt, long linkPts)
    {
        if (os.CodedStart == FFConst.NoPts)
        {
            os.StartSkip = DecoderStartSkip(os, pkt);
            // Matroska rounds the timestamp, the pre-skip is exact
            return os.Mapping.HasStartTrim && Math.Abs(linkPts + os.StartSkip) < Rounding(st) ? -os.StartSkip : linkPts;
        }
        if (SkipSideData(pkt, 0) is not 0 and var skip) os.StartSkip = skip; // replaces the skip left
        // Duplicate Opus timestamps do not undo the progress made by the dropped packet
        return os.Mapping.HasPacketSamples && linkPts == os.LastDroppedPts || Math.Abs(linkPts - os.CodedStart) <= Rounding(st) ? os.CodedStart : linkPts;
    }

    /// <summary>ogg_write_start_trim: returns the start trim written.</summary>
    private long WriteStartTrim(MediaStream st, OggMuxStream os, long trim)
    {
        var m = os.Mapping;
        long converge = StartPreroll(st, os), written = !m.HasStartTrim ? 0 : !os.HeadersHeld ? os.CodecStartTrim : Math.Min(trim, m.MaxStartTrim);
        if (trim > written) Log.Warn($"Stream {st.Index}: {trim - written} samples before the start cannot be trimmed and are played");
        else if (trim < written) Log.Warn($"Stream {st.Index}: the headers were written before the first packet, they skip {written - trim} presented samples");
        else if (trim < converge && (trim != os.CodecStartTrim || os.DroppedPackets > 0))
            Log.Warn($"Stream {st.Index}: the link starts mid-stream with {trim} samples of pre-roll, less than the {converge} needed to converge");
        if (m.HasStartTrim && os.HeadersHeld) SetStartTrim(st.Index, os, written);
        return written;
    }

    private void WritePrimer(MediaStream st, OggMuxStream os, long end)
    {
        BufferPacket(st, os, os.Primer!, end - os.Primer!.Duration, true);
        os.Primer.Dispose();
        os.Primer = null;
    }

    /// <summary>ogg_commit_primer: a primer held when no presented packet follows starts its link.</summary>
    private void CommitPrimer(MediaStream st, OggMuxStream os)
    {
        if (os.Primer is null) return;
        long end = Math.Max(os.CodedStart, 0); // a page completing only the primer cannot have a negative granule
        os.StartPending = false;
        os.LinkPtsOffset = os.Primer.Pts + os.Primer.Duration - end;
        os.NextLinkPts = end;
        WritePrimer(st, os, end);
    }

    /// <summary>
    /// ogg_start_primed_link: the last packet ending before the start is held as the primer, earlier ones are dropped. The packet after
    /// it is the first presented: both go on the first page, whose granule trims the start (Vorbis I A.2). True when pkt is to be written.
    /// </summary>
    private bool StartPrimedLink(MediaStream st, OggMuxStream os, Packet pkt, long linkPts)
    {
        long coded = PrerollPacketStart(st, os, pkt, linkPts), trim = Math.Max(os.StartSkip, -coded);
        if (os.Primer is not { } primer || pkt.Duration > 0 && trim >= pkt.Duration)
        {   // the decoder outputs nothing for the first packet it is given
            if (os.Primer is not null)
            {
                os.DroppedPackets++;
                os.DroppedSamples += os.Primer.Duration;
            }
            os.Primer ??= new();
            os.Primer.Unref();
            os.Primer.Ref(pkt);
            os.StartSkip = Math.Max(os.StartSkip - pkt.Duration, 0);
            os.CodedStart = coded + pkt.Duration;
            os.LastDroppedPts = linkPts < 0 ? linkPts : FFConst.NoPts;
            return false;
        }
        if (os.Rebased) coded = -trim; // a later link restarts its timestamps where its decoder starts output
        if (trim > 0 && coded > -trim)
        {
            long written = Math.Max(-coded, 0);
            Log.Warn($"Stream {st.Index}: {trim - written} samples skipped by the input cannot be trimmed at this Vorbis start timestamp and are played");
            trim = written;
        }
        if (trim > 0 && (primer.Size / 255 + pkt.Size / 255 + 2 > 255 || primer.Size + pkt.Size > OggPage.MaxSize))
        {
            Log.Warn($"Stream {st.Index}: the primer and the first presented packet do not fit in one page, {trim} samples before the start are played");
            coded = trim = 0;
        }
        os.StartPending = false;
        os.LinkPtsOffset = pkt.Pts - coded;
        os.StartPageTrim = trim;
        os.StartOffset = Math.Max(coded, 0);
        WritePrimer(st, os, coded);
        return true;
    }

    /// <summary>
    /// ogg_start_link: packets presenting no sample are dropped once the pre-roll kept covers what the decoder needs; the first packet
    /// kept sets the start trim. True when pkt is to be written.
    /// </summary>
    private bool StartLink(MediaStream st, OggMuxStream os, Packet pkt, long linkPts)
    {
        var m = os.Mapping;
        if (m.StartPreroll == OggStartPreroll.Primer) return StartPrimedLink(st, os, pkt, linkPts);
        long preroll = Math.Max(StartPreroll(st, os), os.CodecStartTrim), maxTrim = os.HeadersHeld ? m.MaxStartTrim : os.CodecStartTrim;
        long coded = PrerollPacketStart(st, os, pkt, linkPts), trim = Math.Max(os.StartSkip, -coded);
        long next = Math.Max(os.StartSkip - pkt.Duration, -(coded + pkt.Duration));
        // A packet of unknown duration may hold presented samples
        if (pkt.Duration > 0 && trim >= pkt.Duration &&
            (next >= preroll || m.HasStartTrim && trim > maxTrim && (os.HeadersHeld || next >= maxTrim)))
        {
            os.DroppedPackets++;
            os.DroppedSamples += pkt.Duration;
            os.StartSkip = Math.Max(os.StartSkip - pkt.Duration, 0);
            os.CodedStart = coded + pkt.Duration;
            os.LastDroppedPts = linkPts;
            return false;
        }
        os.StartPending = false;
        long written = WriteStartTrim(st, os, trim);
        coded = Math.Max(coded, coded + trim - written); // what the start trim cannot skip is presented from the start
        os.LinkPtsOffset = pkt.Pts - coded;
        // A start in the granules must not share its page with the end trim (RFC 7845 4.5)
        if (m.HasStartTrim) os.StartOffset = Math.Max(coded + os.PacketGranuleOffset, 0);
        return true;
    }

    public override void WritePacket(Packet pkt)
    {
        if (pkt.Size == 0 && pkt.SideData is { Count: > 0 }) return;
        if (_failed) throw FFmpegException.InvalidData("an earlier link could not be written");
        if (_ended) return;
        CheckNewLink(pkt);
        if (_ended) return;
        var st = Streams[pkt.StreamIndex];
        var os = _os[pkt.StreamIndex];
        var m = os.Mapping;
        os.PacketSeen = true;

        // Keep a start page open until the next packet needs its own page
        if (os.StartOffset != 0 || os.StartPageTrim != 0)
        {
            if (os.Page.SegCount > 0) BufferPage(os);
            os.StartOffset = os.StartPageTrim = os.StartPrimerSegments = 0;
        }
        long endTrim = SkipSideData(pkt, 4);
        bool signalled = true, newLink = false;
        int samples = -1;
        if (m.HasPacketSamples)
        {
            samples = m.PacketSamples(pkt);
            // Without explicit end padding, a duration shorter than the coded samples ends the presentation early, as MP4 does
            if (samples >= 0 && pkt.Duration > 0 && samples - pkt.Duration > Rounding(st) && endTrim == 0)
            {
                endTrim = samples - pkt.Duration;
                signalled = false;
            }
            if (samples >= 0) pkt.Duration = samples;
        }
        bool starting = os.StartPending || os.LinkStartPending;
        if (os.LinkStartPending)
        {
            os.LinkPtsOffset = pkt.Pts + DecoderStartSkip(os, pkt);
            os.LinkStartPending = false;
            newLink = true;
        }
        long linkPts = pkt.Pts - os.LinkPtsOffset;
        if (os.StartPending)
        {
            if (!StartLink(st, os, pkt, linkPts)) return;
            linkPts = pkt.Pts - os.LinkPtsOffset;
            // If a positive-start Vorbis link ends on this packet, its end trim needs a page of its own
            if (os.StartOffset != 0 && endTrim != 0 && m.StartPreroll == OggStartPreroll.Primer)
            {
                int primer = os.Page.SegCount;
                if (primer + pkt.Size / 255 + 1 <= 255) os.StartPrimerSegments = primer;
                else BufferPage(os);
            }
        }
        // The first packet of a later link may carry the timestamps of the previous link
        if (os.LinkAnchor != FFConst.NoPts)
        {
            if (Math.Abs(linkPts - os.LinkAnchor) > Rounding(st))
            {
                os.LinkPtsOffset = pkt.Pts - os.LinkAnchor;
                linkPts = os.LinkAnchor;
            }
            os.LinkAnchor = FFConst.NoPts;
        }
        // Audio granules count samples: durations are followed while the timestamps agree with them, and always when read from the packets
        if (os.NextLinkPts != FFConst.NoPts && (samples >= 0 || Math.Abs(linkPts - os.NextLinkPts) <= Rounding(st))) linkPts = os.NextLinkPts;

        BufferPacket(st, os, pkt, linkPts, os.StartOffset != 0 || os.StartPageTrim != 0);
        if (m.HasPacketSamples)
        {
            if (os.EndTrim != 0 && os.EndTrimSignalled) Log.Warn($"Stream {st.Index}: {os.EndTrim} samples discarded inside the link cannot be signalled and are played");
            os.EndTrim = Math.Max(0, Math.Min(endTrim, pkt.Duration));
            os.EndTrimSignalled = signalled;
            // An end trim can put this packet wholly before the presentation
            if (os.LastGranule - os.EndTrim > os.PacketGranuleOffset || pkt.Duration <= 0) os.HeadersHeld = false;
            if (!starting && SkipSideData(pkt, 0) != 0)
                Log.Warn($"Stream {st.Index}: {SkipSideData(pkt, 0)} samples skipped inside the link cannot be signalled and are played");
        }
        if (newLink && pkt.Duration > 0) os.LinkAnchor = linkPts + pkt.Duration;
        if (st.Par.CodecType == MediaType.Audio) os.NextLinkPts = pkt.Duration > 0 ? linkPts + pkt.Duration : FFConst.NoPts;
        WritePages(0);
    }

    // ---------------------------------------------------------------- the end of a link

    /// <summary>ogg_apply_end_trim: takes the end trim of the last packet off the granule of the page it completes on.</summary>
    private void ApplyEndTrim(int index, OggMuxStream os)
    {
        long trim = os.EndTrim;
        os.EndTrim = 0;
        if (trim == 0) return;
        var last = os.Page.Granule == os.LastGranule ? os.Page : _pages.Find(p => p.Stream == index && p.Granule == os.LastGranule);
        if (last is null)
        {
            Log.Warn($"Stream {index}: the last page was flushed before the end of the link, its end trim of {trim} samples is played");
            return;
        }
        last.Granule -= trim;
        // A single Opus page cannot carry both a start offset and an end trim
        if (os.StartOffset == 0 || os.Mapping.StartPreroll == OggStartPreroll.Primer) return;
        last.Granule = Math.Max(last.Granule - os.StartOffset, os.PacketGranuleOffset);
        Log.Warn($"Stream {index}: keeping the end trim, the positive start offset of {os.StartOffset} samples is lost");
    }

    /// <summary>ogg_split_primer_page: the primer gets a page of its own, so the EOS page can trim the following packet.</summary>
    private void SplitPrimerPage(OggMuxStream os)
    {
        var page = os.Page;
        int primerSegs = os.StartPrimerSegments, primerSize = (primerSegs - 1) * 255 + page.Segments[primerSegs - 1];
        int segs = page.SegCount - primerSegs, size = page.Size - primerSize;
        long granule = page.Granule;
        (page.SegCount, page.Size, page.Granule) = (primerSegs, primerSize, os.StartOffset);
        BufferPage(os);
        var rest = os.Page;
        page.Segments.AsSpan(primerSegs, segs).CopyTo(rest.Segments);
        page.Data.AsSpan(primerSize, size).CopyTo(rest.Data);
        (rest.SegCount, rest.Size, rest.Granule) = (segs, size, granule);
        os.StartPrimerSegments = 0;
    }

    public override void WriteTrailer()
    {
        for (int i = 0; i < _os.Length; i++)
        {
            var os = _os[i];
            CommitPrimer(Streams[i], os);
            if (os.StartPrimerSegments != 0 && os.EndTrim != 0) SplitPrimerPage(os);
            // An EOS granule only trims the end (Vorbis I A.2): the samples before the start are played, then all of the link
            if (os.StartPageTrim != 0 && os.Page.SegCount > 0)
            {
                Log.Warn($"Stream {i}: the link ends on its first page, {os.StartPageTrim} samples before the start are played");
                os.Page.Granule += os.StartPageTrim;
                os.LastGranule = os.Page.Granule;
            }
            os.StartPageTrim = 0;
            // ogg_end_preroll_link: a link ending inside its pre-roll presents nothing
            long end = os.LastGranule - os.EndTrim;
            if (os.HeadersHeld && !os.StartPending && end < os.PacketGranuleOffset) SetStartTrim(i, os, end);
            ApplyEndTrim(i, os);
            if (os.Page.SegCount > 0) BufferPage(os);
        }
        WritePages(1);
    }

    public override void Dispose()
    {
        foreach (var o in _os) o?.Primer?.Dispose();
        base.Dispose();
    }
}
