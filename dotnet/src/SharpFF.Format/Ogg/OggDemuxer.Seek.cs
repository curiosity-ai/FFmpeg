// Port of the seeking part of libavformat/ogg/demuxer.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Ogg;

/// <remarks>
/// A landing is a page, judged by the timestamp and duration of the first packet that starts on it, or of its first keyframe, as a
/// read from the page before gives them. SeekAnchor searches page headers and touches no stream; SeekRefine reads the landings from
/// the anchor on, SeekChoose applies the bounds and SeekLand repositions on the page before the landing and drops its packets.
/// </remarks>
public sealed partial class OggDemuxer
{
    private const int SeekMaxSteps = 32, SeekBackStep = 4096, SeekSpan = 8192, SeekSpanPages = 4;

    /// <summary>struct ogg_seek_candidate.</summary>
    private struct Candidate
    {
        public long Pos, From, Pts, Duration;
        public readonly bool Valid => Pts != FFConst.NoPts;
    }

    /// <summary>struct ogg_seek: a search inside one link, [Lo, Hi), for the pages of one stream.</summary>
    private struct Search
    {
        public int Stream;
        public uint Serial;
        public long Lo, Hi, Ts;
        public bool Keyframes;
    }

    /// <summary>struct ogg_seek_bracket.</summary>
    private struct Bracket
    {
        public long Begin, End, LoTs, HiTs, HiPos, Span;
        public int Stall;
        public bool Below;
    }

    protected override bool HasSeek2 => true;

    private long SeekValue(int stream, in Candidate c)
    {
        long v = c.Pts;
        if (v == FFConst.NoPts) return v;
        if (SeekHasPreroll && _st[stream].Mapping is { PrimingPackets: > 0 }) v = SatAdd(v, c.Duration);
        return Math.Max(v, Streams[stream].StartTime);
    }

    /// <summary>ogg_seek_scan_pages: the first valid page of the stream starting in [pos, end), with a timestamp if wantKey; -1 if none.</summary>
    private long ScanPages(in Search k, long pos, long end, bool wantKey, out long key, out long pageEnd)
    {
        key = pageEnd = 0;
        if (_seekError is not null) return -1;
        try
        {
            IO.Seek(pos);
            _pagePos = -1;
            while (true)
            {
                if (!ReadPageHeader(out var page, true) || page.Pos >= end) return -1;
                var body = PageBody(page.Size);
                if (IO.ReadExact(body) < body.Length) return -1;
                if (!CheckPage(page, body) || page.Serial != k.Serial) continue;
                pageEnd = IO.Position;
                if (!wantKey) return page.Pos;
                // The granule of an end page is no hint: OGM muxers count their last pages from zero
                if (page.Granule == -1 || (page.Flags & OggStream.FlagEos) != 0) continue;
                key = ToPts(k.Stream, page.Granule);
                if (key != FFConst.NoPts) return page.Pos;
            }
        }
        catch (SharpFFException e)
        {
            _seekError ??= e;
            return -1;
        }
    }

    /// <summary>ogg_seek_probe_pos.</summary>
    private static long ProbePos(in Bracket b, long aim)
    {
        long size = b.End - b.Begin;
        if (size <= b.Span) return b.Begin;
        if (b.Stall >= 2 || b.LoTs == FFConst.NoPts || b.HiTs == FFConst.NoPts || b.HiTs <= b.LoTs ||
            unchecked((ulong)b.HiTs - (ulong)b.LoTs) > long.MaxValue || b.HiPos <= b.Begin)
            return b.Begin + size / 2;
        long pos = MathUtil.Rescale(Math.Clamp(aim, b.LoTs, b.HiTs) - b.LoTs, b.HiPos - b.Begin, b.HiTs - b.LoTs);
        pos = SatAdd(SatAdd(b.Begin, pos), (b.Below ? b.Span : -b.Span) / 2);
        return Math.Clamp(pos, b.Begin, b.End - 1);
    }

    /// <summary>ogg_seek_anchor: the last page whose key is at most aim, or the start of the link.</summary>
    private long SeekAnchor(in Search k, long aim)
    {
        var st = Streams[k.Stream];
        if (k.Hi == long.MaxValue)
        {   // ogg_seek_indexed: without a size there is no page to bisect to
            int i = st.PacketIndex.Search(aim, SeekFlags.Backward);
            return i < 0 ? k.Lo : Math.Max(st.PacketIndex[i].Pos, k.Lo);
        }
        var b = new Bracket { Begin = k.Lo, End = k.Hi, LoTs = st.StartTime, HiTs = FFConst.NoPts, HiPos = k.Hi, Span = SeekSpan };
        long anchor = k.Lo;
        if (st.StartTime != FFConst.NoPts && st.Duration != FFConst.NoPts) b.HiTs = SatAdd(st.StartTime, st.Duration);
        while (b.Begin < b.End)
        {
            long size = b.End - b.Begin, probe = ProbePos(b, aim);
            long pos = ScanPages(k, probe, b.End, true, out long key, out long pageEnd);
            if (pos < 0)
            {
                if (probe == b.Begin) break;
                b.End = probe;
                b.Below = false;
            }
            else
            {
                b.Span = Math.Clamp(SeekSpanPages * (pageEnd - pos), SeekSpan / 8, MaxPageSize);
                b.Below = key <= aim;
                if (b.Below)
                {
                    anchor = pos;
                    b.Begin = pageEnd;
                    b.LoTs = key;
                }
                else
                {
                    b.End = probe;
                    b.HiPos = pos;
                    b.HiTs = key;
                }
            }
            b.Stall = b.End - b.Begin > size / 2 ? b.Stall + 1 : 0;
        }
        return anchor;
    }

    /// <summary>ogg_seek_starts_link: whether a landing at pts can be read from the start of the link.</summary>
    private bool StartsLink(MediaStream st, long pts)
    {
        if (pts > st.StartTime) return false;
        foreach (var o in Streams)
            if (o.StartTime == FFConst.NoPts || MathUtil.CompareTs(o.StartTime, o.TimeBase, st.StartTime, st.TimeBase) < 0) return false;
        return true;
    }

    /// <summary>
    /// ogg_seek_linear: reads up to the first page that starts at end or later; back is the last landing worth at most ts, forw the one
    /// after it. True if the read stopped on SeekMaxSteps landings.
    /// </summary>
    private bool SeekLinear(in Search k, long from, long end, out Candidate back, out Candidate forw)
    {
        back = forw = new() { Pts = FFConst.NoPts };
        if (_seekError is not null) return false;
        long follow = FFConst.NoPts, first = -1, page = -1, prev = -1;
        int pages = 0;
        bool capped = false, landed = false;
        try
        {
            IO.Seek(from);
            Reset();
            _seekProbe = true;
            while (NextPacket(out var p))
            {
                int i = p.Stream;
                if (i != k.Stream) continue;
                if (p.Pos != page && page >= end) break;
                var os = _st[i];
                long dts = 0;
                var c = new Candidate { Pos = p.Pos, Pts = CalcPts(i, ref dts) };
                if (c.Pts == FFConst.NoPts) c.Pts = follow; // follows the packet before it
                follow = c.Pts == FFConst.NoPts ? c.Pts : SatAdd(c.Pts, os.PDuration);
                if (k.Keyframes) ValidateKeyframe(i, p.Start, p.Size);
                if (c.Pos != page)
                {
                    if (first < 0) first = c.Pos;
                    (prev, page, landed) = (page, c.Pos, false);
                }
                if (!landed && (!k.Keyframes || (os.PFlags & PacketFlags.Key) != 0))
                {
                    landed = true;
                    c.From = prev < 0 ? from : prev;
                    c.Duration = os.PDuration;
                    if (c.Valid && (c.Pos != first || from <= k.Lo))
                    {
                        if (SeekValue(k.Stream, c) > k.Ts)
                        {
                            forw = c;
                            break;
                        }
                        back = c;
                        if (k.Keyframes && c.Pts == k.Ts && StartsLink(Streams[i], c.Pts)) break;
                        if (++pages == SeekMaxSteps && end == long.MaxValue && k.Hi != long.MaxValue)
                        {
                            capped = true;
                            break;
                        }
                    }
                }
                if ((os.Flags & OggStream.FlagEos) != 0 && os.PageEnd) break;
            }
        }
        catch (SharpFFException e)
        {
            _seekError ??= e;
            if (!_seekProbe) return false; // could not reposition
        }
        _seekProbe = false;
        Reset();
        return capped;
    }

    /// <summary>ogg_seek_walk.</summary>
    private bool SeekWalk(in Search k, long aim, out Candidate back, out Candidate forw)
    {
        var after = new Candidate { Pts = FFConst.NoPts };
        long q = SeekAnchor(k, aim), end = long.MaxValue, reach = q;
        while (true)
        {
            bool capped = SeekLinear(k, q, end, out back, out forw);
            // A read that ends where the one before began keeps what that one found past it
            if (!forw.Valid) forw = after;
            after = forw;
            if (capped) return true;
            if (back.Valid || q <= k.Lo) return false;
            // Look back as far as was read: the span doubles each time
            reach = Math.Max(reach, IO.Position);
            end = q;
            q = Math.Max(k.Lo, SatSub(q, Math.Max(reach - q, SeekBackStep)));
        }
    }

    private void SeekRefine(in Search k, out Candidate back, out Candidate forw)
    {
        if (!SeekWalk(k, k.Ts, out back, out forw) || !back.Valid || ScanPages(k, back.Pos, k.Hi, true, out long key, out _) < 0) return;
        SeekWalk(k, SatAdd(k.Ts, SatSub(key, back.Pts)), out back, out forw);
    }

    private bool SeekFits(int stream, in Candidate c, long min, long max)
    {
        long v = SeekValue(stream, c);
        return v != FFConst.NoPts && v >= min && v <= max;
    }

    /// <summary>ogg_seek_choose: false if no landing fits the bounds; c is null when the stream has no timestamped packet.</summary>
    private bool SeekChoose(int stream, in Candidate back, in Candidate forw, long min, long max, out Candidate? c)
    {
        c = null;
        if (SeekFits(stream, back, min, max)) c = back;
        else if (!back.Valid && forw.Valid || SeekFits(stream, forw, min, max)) c = forw;
        else if (back.Valid) return false;
        return true;
    }

    /// <summary>ogg_seek_land: repositions on c, or on the start of the link when there is no landing.</summary>
    private void SeekLand(in Search k, Candidate? c)
    {
        var st = Streams[k.Stream];
        if (c is { } x && StartsLink(st, x.Pts)) c = null;
        IO.Seek(c?.From ?? k.Lo);
        Reset();
        _landPos = c?.Pos ?? k.Lo;
        if (c is { } y) UpdateCurDts(st, y.Pts);
        else
            foreach (var s in Streams) if (s.State.FirstDts != FFConst.NoPts) s.State.CurDts = s.State.FirstDts;
        for (int i = 0; i < _st.Count; i++)
        {
            _st[i].KeyframeSeek = i == k.Stream && k.Keyframes;
            _st[i].LandDts = Streams[i].State.CurDts;
        }
    }

    /// <summary>ogg_seek_resume: goes on after a failed seek from the first page that had not been read.</summary>
    private void SeekResume(long from, long resumePos, long landPos)
    {
        bool ok = true;
        try { IO.Seek(from); }
        catch (SharpFFException) { ok = false; }
        Reset();
        if (!ok) return;
        (_landPos, _resumePos) = (landPos, resumePos);
        if (landPos == 0) return;
        for (int i = 0; i < _st.Count; i++) if (_st[i].LandDts != FFConst.NoPts) Streams[i].State.CurDts = _st[i].LandDts;
    }

    private bool SeekByte(long pos)
    {
        long size = IO.Length;
        if (size > 0) pos = Math.Min(pos, size - 1);
        try { IO.Seek(Math.Max(pos, DataOffset)); }
        catch (SharpFFException) { return false; }
        Reset();
        foreach (var os in _st) os.KeyframeSeek = false;
        return true;
    }

    protected override bool Seek2(int stream, long min, long ts, long max, SeekFlags flags)
    {
        long from = IO.Position, resumePos = Math.Max(from, _resumePos), landPos = _landPos;
        _seekError = null;
        if ((flags & SeekFlags.Byte) != 0) return SeekByte(ts);
        if (stream < 0)
        {
            stream = FindDefaultStreamIndex();
            if (stream < 0) return false;
            RescaleInterval(Rational.TimeBaseQ, Streams[stream].TimeBase, ref min, ref ts, ref max);
        }
        if (stream >= _st.Count) return false;
        long size = IO.CanSeek ? IO.Length : -1;
        var k = new Search { Stream = stream, Serial = _st[stream].Serial, Lo = DataOffset, Hi = size < 0 ? long.MaxValue : size, Ts = ts };
        // A seek that fails reads again the page each stream was on, unless the stream has ended
        foreach (var os in _st)
            if (os.ReplayPos >= k.Lo && (os.Flags & OggStream.FlagEos) == 0) from = Math.Min(from, os.ReplayPos);

        bool ok = min <= max;
        if (ok)
        {
            Reset();
            if (IO.CanSeek && Streams[stream].StartTime == FFConst.NoPts)
            {   // ogg_seek_stream_start: only a read from the start of the stream sets the start time
                var first = k with { Ts = long.MinValue };
                SeekLinear(first, k.Lo, long.MaxValue, out _, out _);
                ok = _seekError is null;
            }
        }
        if (ok)
        {
            k.Keyframes = (flags & SeekFlags.Any) == 0 && Streams[stream].Par.CodecType == MediaType.Video;
            SeekRefine(k, out var back, out var forw);
            ok = SeekChoose(stream, back, forw, min, max, out var c);
            if (ok && c is null && k.Keyframes)
            {   // no keyframe has a timestamp: land on any packet
                k.Keyframes = false;
                SeekRefine(k, out back, out forw);
                ok = SeekChoose(stream, back, forw, min, max, out c);
            }
            if (_seekError is not null) ok = false;
            else if (ok)
            {
                try { SeekLand(k, c); }
                catch (SharpFFException) { ok = false; }
            }
        }
        if (!ok) SeekResume(from, resumePos, landPos);
        return ok;
    }
}
