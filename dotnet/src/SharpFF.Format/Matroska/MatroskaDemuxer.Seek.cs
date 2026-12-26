// Port of the seeking of libavformat/matroskadec.c (LGPL-2.1-or-later). Locating reads cluster and block headers straight from the input without
// touching the demuxer state; the policy turns the bounds, codec delay, pre-roll and priming of each track into the cluster its read starts from.
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Matroska;

internal sealed partial class MatroskaDemuxer
{
    /// <summary>MKV_SEEK_SPAN: how far a seek reads for one answer.</summary>
    private const long SeekSpan = 64 << 20;
    private const long SeekBackStep = 64 << 10, SeekStartSpan = 4 << 20;
    private const int ProbeHeadElements = 8;

    private struct ElementProbe
    {
        public uint Id;
        /// <summary>End is negative when the size is unknown.</summary>
        public long Data, End;
    }

    private struct BlockProbe
    {
        public ulong Track;
        public int Time;
        public bool Key;
    }

    /// <summary>What a seek asks of one track, on its presented clock.</summary>
    private struct SeekRequest
    {
        public long Min, Ts, Max, Preroll;
        public bool Any;
    }

    private MkvClusterProbe _firstCluster;

    protected override bool HasSeek2 => true;

    /// <summary>mkv_probe_num: the length of the number, 0 when it is not one of at most maxSize bytes.</summary>
    private int ProbeNum(int maxSize, bool keepMarker, out ulong num)
    {
        num = 0;
        uint first = IO.ReadByte();
        int log = MathUtil.Log2(first), size = 8 - log;
        if (first == 0 || size > maxSize) return 0;
        num = keepMarker ? first : first ^ (1u << log);
        for (int i = 1; i < size; i++) num = num << 8 | IO.ReadByte();
        return IO.Eof ? 0 : size;
    }

    private bool ProbeElement(long limit, out ElementProbe e)
    {
        e = default;
        int size;
        if (ProbeNum(4, true, out ulong id) == 0 || (size = ProbeNum(8, false, out ulong length)) == 0) return false;
        e.Id = (uint)id;
        e.Data = IO.Position;
        if (length + 1 == 1UL << 7 * size)
        {
            e.End = -1;
            return true;
        }
        if (length > (ulong)(limit - Math.Min(e.Data, limit))) return false;
        e.End = e.Data + (long)length;
        return true;
    }

    /// <summary>mkv_probe_cluster_at: the Timestamp of the cluster must come before its blocks.</summary>
    private bool ProbeClusterAt(long pos, ref MkvClusterProbe c)
    {
        if (!TrySeek(pos) || !ProbeElement(long.MaxValue, out var e) || e.Id != MkvId.Cluster) return false;
        c.Pos = pos;
        c.End = e.End < 0 ? long.MaxValue : e.End;
        c.Next = e.Data;
        for (int i = 0; i < ProbeHeadElements; i++)
        {
            if (!ProbeElement(c.End, out e) || e.End < 0 || e.Id is MkvId.Simpleblock or MkvId.Blockgroup || IsLevel1(e.Id)) return false;
            if (e.Id == MkvId.Clustertimecode)
            {
                if (e.End - e.Data > 8) return false;
                ReadUInt((int)(e.End - e.Data), out c.Time);
                return !IO.Eof;
            }
            if (!TrySeek(e.End)) return false;
        }
        return false;
    }

    /// <summary>mkv_probe_cluster_boundary: tells a Cluster id found by a scan from the bytes of a payload.</summary>
    private bool ProbeClusterBoundary(in MkvClusterProbe c)
    {
        if (c.End != long.MaxValue)
        {
            if (!TrySeek(c.End)) return false;
            uint id = IO.ReadU32BE();
            return IO.Eof || IsLevel1(id) || id == MkvId.EbmlHeader || id >> 24 == MkvId.EbmlVoid;
        }
        if (!ProbeElement(long.MaxValue, out var e)) return IO.Eof;
        return IsLevel1(e.Id) || e.End >= 0 && e.Id is MkvId.Simpleblock or MkvId.Blockgroup or MkvId.Clustertimecode or MkvId.Clusterposition
            or MkvId.Clusterprevsize or MkvId.EbmlCrc32 or MkvId.EbmlVoid;
    }

    /// <summary>mkv_probe_cluster: the first cluster that starts in [from, limit) and within SeekSpan of from, with a time in [min, max].</summary>
    private bool ProbeCluster(long from, long limit, ulong min, ulong max, ref MkvClusterProbe c)
    {
        if (from >= limit || !TrySeek(from)) return false;
        limit = Math.Min(limit, SatAdd(from, SeekSpan));
        uint id = 0;
        while (IO.Position - 3 < limit && !IO.Eof)
        {
            // skip bytes that cannot start the id, unless one is being matched
            if (id << 8 != MkvId.Cluster - 0x75 && (id & 0xff) != 0x1F && (id & 0xffff) != 0x1F43)
            {
                var ahead = IO.Peek(4096);
                int skip = ahead.IndexOf((byte)0x1F);
                if (skip < 0) skip = ahead.Length;
                skip = (int)Math.Min(skip, limit + 3 - IO.Position);
                if (skip > 0)
                {
                    IO.Skip(skip);
                    id = 0;
                    continue;
                }
            }
            id = id << 8 | IO.ReadByte();
            if (id != MkvId.Cluster) continue;
            long pos = IO.Position - 4;
            if (pos >= from && ProbeClusterAt(pos, ref c) && c.Time >= min && c.Time <= max && ProbeClusterBoundary(c)) return true;
            if (!TrySeek(pos + 4)) return false;
            id = 0;
        }
        return false;
    }

    private bool ProbeFirstCluster(ref MkvClusterProbe c)
    {
        if (_firstCluster.Pos == 0 && !ProbeCluster(DataOffset, long.MaxValue, 0, ulong.MaxValue, ref _firstCluster))
        {
            _firstCluster.Pos = 0;
            return false;
        }
        c = _firstCluster;
        return true;
    }

    private bool ProbeBlockHeader(in ElementProbe e, ref BlockProbe b)
    {
        int size = ProbeNum(8, false, out b.Track);
        if (size == 0 || e.End - e.Data < size + 3) return false;
        b.Time = (short)IO.ReadU16BE();
        b.Key = (IO.ReadByte() & 0x80) != 0;
        return true;
    }

    /// <summary>mkv_probe_blockgroup: a block of a group is a keyframe when the group has no reference.</summary>
    private bool ProbeBlockGroup(in ElementProbe group, ref BlockProbe b)
    {
        bool found = false, reference = false;
        while (IO.Position < group.End && ProbeElement(group.End, out var e) && e.End >= 0)
        {
            if (e.Id == MkvId.Block) found = ProbeBlockHeader(e, ref b);
            else if (e.Id == MkvId.Blockreference) reference = true;
            if (!TrySeek(e.End)) break;
        }
        b.Key = !reference;
        return found;
    }

    /// <summary>mkv_probe_block: the header of the next block of the cluster; false at its end, which sets End, or SeekSpan into it.</summary>
    private bool ProbeBlock(ref MkvClusterProbe c, ref BlockProbe b)
    {
        while (c.Next < c.End && c.Next - c.Pos <= SeekSpan && TrySeek(c.Next) && ProbeElement(Math.Min(c.End, SatAdd(c.Next, SeekSpan)), out var e)
            && e.End >= 0 && !IsLevel1(e.Id))
        {
            c.Next = e.End;
            if (e.Id == MkvId.Simpleblock ? ProbeBlockHeader(e, ref b) : e.Id == MkvId.Blockgroup && ProbeBlockGroup(e, ref b)) return true;
        }
        c.End = c.Next;
        return false;
    }

    /// <summary>mkv_stored_ts: the time of a block as stored, before the codec delay is taken off.</summary>
    private static bool StoredTs(MkvTrack t, ulong clusterTime, int blockTime, out long ts)
    {
        ts = 0;
        if (blockTime < 0 && clusterTime < (ulong)-blockTime) return false;
        ts = unchecked((long)BlockTicks(t, clusterTime, blockTime));
        if (t.ExactAudio) ts = MathUtil.RescaleQ(ts, t.TickTb, t.Stream!.TimeBase);
        return true;
    }

    private static long ClusterTs(MkvTrack t, in MkvClusterProbe c) => StoredTs(t, c.Time, 0, out long ts) ? ts : long.MaxValue;

    private static bool IsLanding(MkvTrack t, in MkvClusterProbe c, in BlockProbe b, bool key, out long ts)
    {
        ts = 0;
        return b.Track == t.Num && (b.Key || !key) && StoredTs(t, c.Time, b.Time, out ts);
    }

    /// <summary>mkv_probe_before: reads the clusters from c on that start before end for the last landing of the track at or before ts.</summary>
    private void ProbeBefore(MkvTrack t, ref MkvClusterProbe c, long end, long ts, bool key, ref MkvSeekPoint before)
    {
        while (true)
        {
            BlockProbe b = default;
            long at;
            while (ProbeBlock(ref c, ref b))
            {
                if (!IsLanding(t, c, b, false, out at)) continue;
                if (at > ts) return;
                if (b.Key || !key) before = new(c.Pos, at);
            }
            MkvClusterProbe next = default;
            // a block is timed up to short.MinValue ticks before its cluster
            if (!ProbeCluster(c.End, end, 0, ulong.MaxValue, ref next) || StoredTs(t, next.Time, short.MinValue, out at) && at > ts) return;
            c = next;
        }
    }

    private bool ProbeAfter(MkvTrack t, ref MkvClusterProbe c, long end, long ts, bool key, ref MkvSeekPoint after)
    {
        while (true)
        {
            BlockProbe b = default;
            while (ProbeBlock(ref c, ref b))
                if (IsLanding(t, c, b, key, out long at) && at > ts)
                {
                    after = new(c.Pos, at);
                    return true;
                }
            MkvClusterProbe next = default;
            if (!ProbeCluster(c.End, end, 0, ulong.MaxValue, ref next)) return false;
            c = next;
        }
    }

    /// <summary>mkv_locate_bisect: moves lo, a cluster at or before ts, to the last such cluster that starts before hi.</summary>
    private void Bisect(MkvTrack t, long ts, ref MkvClusterProbe lo, long hi, ulong timeMax)
    {
        while (true)
        {
            MkvClusterProbe c = default;
            long from = lo.End != long.MaxValue ? lo.End : lo.Pos + 1, mid = Math.Max(lo.Pos + (hi - lo.Pos) / 2, from);
            if (from >= hi) return;
            if (!ProbeCluster(mid, hi, lo.Time, timeMax, ref c)) hi = mid;
            else if (ClusterTs(t, c) <= ts) lo = c;
            else (hi, timeMax) = (c.Pos, c.Time);
        }
    }

    /// <summary>mkv_locate_narrow: narrows [lo, hi) with the index entries of every stream near ts.</summary>
    private void Narrow(MkvTrack t, long ts, ref MkvClusterProbe lo, ref long hi, ref ulong timeMax)
    {
        long presented = SatSub(ts, t.CodecDelayTb);
        foreach (var st in Streams)
        {
            var ix = st.PacketIndex;
            int index = ix.Search(MathUtil.RescaleQ(presented, t.Stream!.TimeBase, st.TimeBase), SeekFlags.Backward);
            for (int j = Math.Max(index, 0); j <= index + 1 && j < ix.Count; j++)
            {
                long pos = ix[j].Pos;
                MkvClusterProbe c = default;
                if (pos <= lo.Pos || pos >= hi || !ProbeClusterAt(pos, ref c) || c.Time < lo.Time || c.Time > timeMax) continue;
                if (ClusterTs(t, c) <= ts) lo = c;
                else (hi, timeMax) = (c.Pos, c.Time);
            }
        }
    }

    /// <summary>mkv_locate_cluster: the last cluster that starts at or before ts, or the first of the file; false when there is none.</summary>
    private bool LocateCluster(MkvTrack t, long ts, out MkvClusterProbe first, out MkvClusterProbe c)
    {
        first = c = default;
        long hi = IO.Length;
        ulong timeMax = ulong.MaxValue;
        if (!ProbeFirstCluster(ref first)) return false;
        c = first;
        if (ClusterTs(t, c) > ts) return true;
        Narrow(t, ts, ref c, ref hi, ref timeMax);
        Bisect(t, ts, ref c, hi, timeMax);
        return true;
    }

    private void SearchBefore(MkvTrack t, long ts, bool key, long low, ref MkvSeekPoint before)
    {
        if (!LocateCluster(t, ts, out var first, out var at)) return;
        var found = MkvSeekPoint.None;
        low = Math.Max(Math.Max(low, first.Pos), at.Pos - SeekSpan);
        long end = at.Pos;
        var c = at;
        // the read goes on past the cluster: a block of the next ones can be timed before their Timestamp
        ProbeBefore(t, ref c, at.Pos + SeekSpan, ts, key, ref found);
        for (long step = SeekBackStep; found.Pos < 0 && end > low; step *= 2)
        {
            long from = Math.Max(end - step, low);
            if (ProbeCluster(from, end, 0, at.Time, ref c)) ProbeBefore(t, ref c, end, ts, key, ref found);
            end = from;
        }
        if (found.Pos >= 0) before = found;
    }

    /// <summary>mkv_searchable: on an input that cannot be repositioned, the index holds the only landings.</summary>
    private bool Searchable => IO.CanSeek && IO.Length > 0;

    /// <summary>mkv_indexed_landing: the index entry of the track at or before ts, or the next one.</summary>
    private static void IndexedLanding(MkvTrack t, long ts, bool after, ref MkvSeekPoint p)
    {
        var ix = t.Stream!.PacketIndex;
        int i = Math.Max(ix.Search(SatSub(ts, t.CodecDelayTb), SeekFlags.Backward), -1) + (after ? 1 : 0);
        if (i >= 0 && i < ix.Count) p = new(ix[i].Pos, SatAdd(ix[i].Timestamp, t.CodecDelayTb));
    }

    private void LocateBefore(MkvTrack t, long ts, bool key, ref MkvSeekPoint before)
    {
        before.Pos = -1;
        IndexedLanding(t, ts, false, ref before);
        if (Searchable) SearchBefore(t, ts, key, before.Pos, ref before);
    }

    private void LocateAfter(MkvTrack t, long ts, bool key, ref MkvSeekPoint after)
    {
        after.Pos = -1;
        if (Searchable && LocateCluster(t, ts, out _, out var c)) ProbeAfter(t, ref c, c.Pos + SeekSpan, ts, key, ref after);
        if (after.Pos < 0) IndexedLanding(t, ts, true, ref after);
    }

    /// <summary>matroska_locate_start: finds the first block of the track and remembers the outcome; false when the start is unknown.</summary>
    private bool LocateStart(MkvTrack t, MkvSeekPoint before)
    {
        var start = MkvSeekPoint.None;
        MkvClusterProbe c = default;
        if (!Searchable) IndexedLanding(t, long.MinValue, true, ref start); // such an input was read from its start
        else if (t.StartSearched) return t.StartLocated;
        else if (ProbeFirstCluster(ref c))
        {
            long end = c.Pos + SeekStartSpan;
            if (before.Pos >= 0) end = Math.Min(end, before.Pos + 1);
            t.StartSearched = true;
            ProbeAfter(t, ref c, end, long.MinValue, false, ref start);
        }
        if (start.Pos < 0) return false;
        t.StartLocated = true;
        (t.StartPos, t.StartTs) = (start.Pos, start.Ts);
        return true;
    }

    private long TrackPreroll(MediaStream st) =>
        !SeekHasPreroll || st.Par is not { CodecType: MediaType.Audio, SeekPreroll: > 0, SampleRate: > 0 } p ? 0
        : MathUtil.RescaleQRnd(p.SeekPreroll, new(1, p.SampleRate), st.TimeBase, Rounding.Up);

    /// <summary>matroska_seek_value: where the output of a landing starts, after the pre-roll and the priming.</summary>
    private static long SeekValue(MkvTrack t, in SeekRequest r, MkvSeekPoint stored)
    {
        long value = SatSub(stored.Ts, t.CodecDelayTb);
        if (!t.StartLocated) return SatAdd(value, r.Preroll);
        return stored.Ts <= t.StartTs ? t.StartTs : Math.Max(SatAdd(value, r.Preroll), t.StartTs);
    }

    private static bool SeekFits(MkvTrack t, in SeekRequest r, MkvSeekPoint stored)
    {
        if (stored.Pos < 0) return false;
        long v = SeekValue(t, r, stored);
        return v >= r.Min && v <= r.Max;
    }

    /// <summary>matroska_seek_track: chooses where the track is read from; false when nothing meets the bounds.</summary>
    private bool SeekTrack(MkvTrack t, in SeekRequest r, ref MkvSeekPoint landing)
    {
        long delay = t.CodecDelayTb, target = SatSub(r.Ts, r.Preroll), stored = SatAdd(target, delay);
        MkvSeekPoint p = MkvSeekPoint.None, next = MkvSeekPoint.None;
        // an index entry that meets the bounds, with a later one past the target, is used as is
        IndexedLanding(t, stored, false, ref p);
        IndexedLanding(t, stored, true, ref next);
        if (r.Any || next.Pos < 0 || target <= p.Ts || !SeekFits(t, r, p)) LocateBefore(t, stored, !r.Any, ref p);
        // past the time of p the target is past the priming, and the start is not needed
        bool fromStart = (p.Pos < 0 || target <= p.Ts) && LocateStart(t, p) && target <= t.StartTs;
        if (fromStart) p = new(t.StartPos, t.StartTs);
        if (r.Any || fromStart && SatAdd(r.Ts, delay) < p.Ts)
        {
            if (p.Pos < 0) return false;
            landing = new(p.Pos, fromStart ? p.Ts - delay : target);
            return true;
        }
        if (!SeekFits(t, r, p)) LocateAfter(t, fromStart ? Math.Max(stored, p.Ts) : stored, true, ref p);
        if (!SeekFits(t, r, p)) return false;
        landing = new(p.Pos, p.Ts - delay);
        return true;
    }

    /// <summary>matroska_seek_track_is_silent: no block of the track is known, and none is where it would start.</summary>
    private bool IsSilent(MkvTrack t) => Searchable && t.Stream!.PacketIndex.Count == 0 && !LocateStart(t, MkvSeekPoint.None);

    /// <summary>matroska_seek_plan: the earliest cluster a track is read from; negative on failure.</summary>
    private long SeekPlan(MediaStream st, long min, long ts, long max, SeekFlags flags)
    {
        if (FindTrack(st) is not { } lead) return -1;
        foreach (var t in Tracks) t.SeekLanding.Pos = -1;
        bool any = (flags & SeekFlags.Any) != 0;
        var r = new SeekRequest { Min = min, Ts = ts, Max = max, Any = any, Preroll = TrackPreroll(st) };
        if (!SeekTrack(lead, r, ref lead.SeekLanding)) return -1;
        long pos = lead.SeekLanding.Pos;
        ts = Math.Min(ts, SeekValue(lead, r, new(pos, SatAdd(lead.SeekLanding.Ts, lead.CodecDelayTb))));
        foreach (var t in Tracks)
        {
            if (t == lead || t.Stream is not { Discard: false } s || t.Type == TypeSubtitle || IsSilent(t)) continue;
            r = new() { Min = long.MinValue, Ts = MathUtil.RescaleQ(ts, st.TimeBase, s.TimeBase), Max = long.MaxValue, Any = any, Preroll = TrackPreroll(s) };
            if (SeekTrack(t, r, ref t.SeekLanding)) pos = Math.Min(pos, t.SeekLanding.Pos);
            else t.SeekLanding.Pos = -1;
        }
        return pos;
    }

    private void ResetTracks()
    {
        foreach (var t in Tracks)
        {
            t.Audio.PktCnt = t.Audio.SubPacketCnt = 0;
            t.Audio.BufTimecode = 1UL << 63;
            t.EndTimecode = 0;
            t.NextPts = FFConst.NoPts;
            t.SeekSkip = false;
            if (t.Stream is not null) t.Stream.State.SkipToKeyframe = false;
        }
    }

    private bool Reposition(long pos)
    {
        if (!TrySeek(pos)) return false;
        _queue.Clear();
        ResetTracks();
        ResetStatus(0, -1);
        _done = false;
        return true;
    }

    /// <summary>matroska_seek_land: reads from pos, each planned track dropping the blocks before its own.</summary>
    private bool SeekLand(MediaStream st, long pos, SeekFlags flags)
    {
        if (!Reposition(pos))
        {
            if (Searchable) return false;
            ResetTracks(); // read on from here, with the packets that are already read
        }
        foreach (var t in Tracks)
        {
            if (t.SeekLanding.Pos < 0) continue;
            t.SeekSkip = true;
            t.SeekSkipTs = t.SeekLanding.Ts;
            var sti = t.Stream!.State;
            sti.SkipToKeyframe = (flags & SeekFlags.Any) == 0;
            // tell the generic code which packet is the first of the stream: it discards the priming from that packet
            if (t.StartLocated && sti.FirstDts == FFConst.NoPts && t.Type == TypeAudio) sti.FirstDts = t.StartTs - t.CodecDelayTb;
            if (t.Stream == st) UpdateCurDts(st, t.SeekLanding.Ts);
        }
        return true;
    }

    private bool SeekByte(long pos)
    {
        long size = IO.Length;
        if (size > 0) pos = Math.Min(pos, size - 1);
        pos = Math.Max(pos, DataOffset);
        if (!Reposition(pos)) return false;
        return Resync(pos - 1) is 0 or ErrEof;
    }

    /// <summary>matroska_seek_read_on: reads until the index of the stream passes ts, for an input that cannot be searched.</summary>
    private void ReadOn(MediaStream st, long ts)
    {
        var ix = st.PacketIndex;
        long past = -1;
        while (!_done && !(ix.Count > 0 && ix[ix.Count - 1].Timestamp >= ts))
        {
            long ns = MathUtil.RescaleQ(ts, st.TimeBase, s_ns);
            if (past < 0 && _cluster.Pos > 0 && (ns < 0 || _cluster.Timecode > (ulong)ns / TimeScale)) past = IO.Position;
            if (past >= 0 && IO.Position - past > SeekSpan) break;
            _queue.Clear();
            if (ParseCluster() >= 0) continue;
            if (_done) break;
            Resync(_resyncPos);
        }
    }

    protected override bool Seek2(int stream, long min, long ts, long max, SeekFlags flags)
    {
        long origin = IO.Position;
        if ((flags & SeekFlags.Byte) != 0) return SeekByte(ts);
        if (stream < 0)
        {
            stream = FindDefaultStreamIndex();
            if (stream < 0) return false;
            RescaleInterval(Rational.TimeBaseQ, Streams[stream].TimeBase, ref min, ref ts, ref max);
        }
        var st = Streams[stream];
        if (SeekHasPreroll)
        {   // undo the move the generic code made for the largest pre-roll: the policy applies the one of each track
            long target = MathUtil.RescaleQ(SeekTs, SeekTimeBase, st.TimeBase);
            if (target > ts)
            {
                if (max != long.MaxValue) max = SatAdd(max, target - ts);
                ts = target;
            }
        }
        if (_cuesDeferred > 0)
        {   // the parser comes back at level 1, so the level is restored for a seek that fails inside a cluster
            int levels = _numLevels;
            _cuesDeferred = 0;
            ParseCues();
            _numLevels = levels;
        }
        if (!Searchable) ReadOn(st, ts);
        long pos = SeekPlan(st, min, ts, max, flags);
        if (pos >= 0) return SeekLand(st, pos, flags);
        if (Searchable) IO.Seek(origin);
        return false;
    }
}
