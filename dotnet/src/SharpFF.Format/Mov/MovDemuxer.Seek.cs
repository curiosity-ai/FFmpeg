// Port of the seeking of libavformat/mov.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovDemuxer
{
    /// <summary>mov_fragment_seek_time: an MFRA in decode time locates media samples.</summary>
    private long FragmentSeekTime(MovTrack sc, long timestamp, long presentation)
    {
        if (sc.RangeCount == 0 || sc.HasSidx || _useMfraFor != MfraDts) return timestamp;
        if (presentation == FFConst.NoPts) presentation = timestamp;
        long offset = 0;
        if (sc.Elst is not null)
            foreach (ref var e in sc.Elst.AsSpan(0, sc.ElstCount))
            {
                if (e.PresentationStart > presentation) break;
                if (e.Time >= 0) offset = SatSub(e.Time, e.PresentationStart);
            }
        else
            foreach (ref var r in sc.Ranges.AsSpan(0, sc.TailRange))
            {
                if (r.PresentationStart > presentation) break;
                offset = SatSub(r.MediaStart, r.PresentationStart);
            }
        if (sc.TfraUsesEditOffset) offset = SatSub(offset, sc.TimeOffset);
        return SatAdd(timestamp, offset);
    }

    private static SharpFFException EndOfFile() => new(ErrorCode.EndOfFile, "End of file");

    /// <summary>mov_seek_fragment: reads the headers of the fragment holding the time; its position in the fragment index.</summary>
    private int SeekFragment(MediaStream st, MovTrack sc, long timestamp, long presentation)
    {
        if (!_fragsComplete || _frags.Count == 0) return 0;
        if (st.Par.CodecType == MediaType.Video && sc.RangeCount > 0 && sc.Elst is not null && sc.ElstCount == 1 && sc.Elst[0].Duration == 0 && !sc.HasSidx && _useMfraFor > 0)
            timestamp = SatSub(timestamp, sc.MinCorrectedPts + sc.DtsShift);
        else timestamp = FragmentSeekTime(sc, timestamp, presentation);
        int index = Math.Max(SearchFragTimestamp(st, timestamp), 0);
        while (true)
        {
            if (SwitchRoot(-1, index) < 0) throw EndOfFile();
            // the TFDT can put the first audio sample after the requested media time
            if (index == 0 || st.Par.CodecType != MediaType.Audio || sc.RangeCount == 0 || sc.HasSidx || !_useTfdt || _useMfraFor != MfraDts) break;
            int k = FindFragStream(index, sc.Id);
            long mediaTime = sc.TfraUsesEditOffset ? SatAdd(timestamp, sc.TimeOffset) : timestamp;
            if (k < 0 || _frags[index].Streams[k].TfdtDts == FFConst.NoPts || _frags[index].Streams[k].TfdtDts <= mediaTime) break;
            index--;
        }
        return index;
    }

    /// <summary>can_seek_to_key_sample: random access to key frames that are not IDR frames may not be allowed.</summary>
    private static bool CanSeekToKeySample(MediaStream st, MovTrack sc, SampleCursor cursor, long requested)
    {
        if (st.Par.CodecId != CodecId.Hevc || cursor.Index >= sc.SampleOffsetsCount || cursor.Range >= 0 && sc.Ranges[cursor.Range].End == 0) return true;
        if (cursor.Range >= 0) requested = SatSub(requested, sc.Ranges[cursor.Range].DtsOffset);
        return sc.OpenKeySamples is null || Array.BinarySearch(sc.OpenKeySamples, cursor.Index) < 0 || SamplePts(sc, st, cursor.Index) <= requested;
    }

    private static SampleCursor SearchRange(MovTrack sc, StreamIndex index, int range, long timestamp, SeekFlags flags)
    {
        ref var r = ref sc.Ranges[range];
        int end = (int)(r.End != 0 ? r.End : index.Count), start = (int)r.Start;
        int s = StreamIndex.Search(index.Span[start..end], timestamp, flags);
        return new(range, s < 0 ? s : start + s);
    }

    private static SampleCursor SearchEditIndex(MediaStream st, MovTrack sc, long timestamp, long presentation, SeekFlags flags, int count)
    {
        var index = st.PacketIndex;
        if (sc.RangeCount == 0) return new(-1, StreamIndex.Search(index.Span[..count], SatAdd(timestamp, sc.TimeOffset), flags));
        if (index.Count == 0) return new(-1, -1);
        var ranges = sc.Ranges;
        int r = 0, tail = sc.TailRange;
        while (ranges[r].End != 0 && ranges[r + 1].End != 0 && ranges[r + 1].PresentationStart <= presentation) r++;
        if (ranges[r].End == 0 || ranges[r + 1].End == 0 && sc.OpenEdit < 0
            && presentation >= SatAdd(ranges[r].PresentationStart, SatSub(ranges[r].MediaEnd, ranges[r].MediaStart)) && ranges[tail].Start < index.Count)
            return SearchRange(sc, index, tail, SatAdd(timestamp, sc.TimeOffset), flags);
        // a packet decoded before the edit begins may still present its start
        if (presentation == ranges[r].PresentationStart && st.Par.CodecType is MediaType.Audio or MediaType.Video
            && (ranges[r].FirstDts == long.MinValue || (flags & SeekFlags.Any) != 0 || (index[(int)ranges[r].Start].Flags & IndexFlags.Keyframe) != 0))
            return new(r, (int)ranges[r].Start);
        if (st.Par.CodecType == MediaType.Video) timestamp = SatSub(timestamp, SatAdd(sc.MinCorrectedPts, sc.DtsShift));
        timestamp = SatSub(timestamp, ranges[r].DtsOffset);
        if (r == sc.OpenEdit && ranges[tail].Start < index.Count && timestamp >= index[(int)ranges[tail].Start].Timestamp)
        {
            var t = SearchRange(sc, index, tail, timestamp, flags);
            if (t.Index >= 0) return t;
        }
        var found = SearchRange(sc, index, r, timestamp, flags);
        // a continued video edit can share its first GOP with the preceding edit
        while (found.Index < 0 && (flags & SeekFlags.Backward) != 0 && ranges[r].FirstDts != long.MinValue) found = SearchRange(sc, index, --r, long.MaxValue, flags);
        if (found.Index >= 0) return found;
        // before this edit seeks to its start, past it to the next edit
        if ((flags & SeekFlags.Backward) != 0) return new(r, (int)ranges[r].Start);
        r++;
        return new(r, ranges[r].End != 0 ? (int)ranges[r].Start : -1);
    }

    /// <summary>mov_seek_stream: positions the cursor of one stream; the sample found, or -1.</summary>
    private int SeekStream(MediaStream st, long timestamp, long presentation, long target, SeekFlags flags, bool checkPts)
    {
        var sc = Track(st);
        var index = st.PacketIndex;
        bool keySeek = (flags & (SeekFlags.Backward | SeekFlags.Any)) == SeekFlags.Backward && st.Par.CodecType == MediaType.Video && !st.Discard;
        checkPts &= keySeek;
        while (true)
        {
            long dts = SatSub(timestamp, SatAdd(sc.MinCorrectedPts, sc.DtsShift));
            int fragment = SeekFragment(st, sc, sc.RangeCount > 0 ? timestamp : dts, presentation), count = index.Count;
            SampleCursor sample;
        search:
            // rebuild the edit map before searching newly indexed samples
            UpdateEditTimeline(st, sc);
            if (sc.RangeCount == 0) timestamp = dts;
            if (presentation == FFConst.NoPts) presentation = timestamp;
            sample = SearchEditIndex(st, sc, timestamp, presentation, flags, count);
            // an earlier indexed key can hide one in an unread fragment
            while (checkPts && fragment > 0)
            {
                int moof = _frags[fragment].MoofEnd != 0 ? fragment : fragment + 1, k = FindFragStream(moof, sc.Id);
                int start = k >= 0 ? _frags[moof].Streams[k].IndexBase : -1;
                if (start >= 0 && sample.Index >= start) break;
                var info = k >= 0 ? _frags[moof] : null;
                int r = SwitchRoot(-1, --fragment);
                if (r < 0) throw EndOfFile();
                if (r > 0)
                {   // insertion moves the index base past the new samples
                    count = info is not null && info.Streams[k].IndexBase >= 0 ? info.Streams[k].IndexBase : index.Count;
                    goto search;
                }
            }
            if (sample.Index < 0 && sc.RangeCount == 0 && index.Count > 0 && timestamp < index[0].Timestamp) sample.Index = 0;
            if (sample.Index < 0) return -1;

            while (!CanSeekToKeySample(st, sc, sample, presentation))
            {
                long step = Math.Max(sc.MinSampleDuration, 1);
                if (sample.Range == (sc.RangeCount > 0 ? 0 : -1) && sample.Index == FirstSample(sc)) break;
                timestamp = SatSub(timestamp, step);
                presentation = SatSub(presentation, step);
                var previous = SearchEditIndex(st, sc, timestamp, presentation, flags, index.Count);
                if (previous.Index < 0) return -1;
                // keep the original sample if backing up finds another unusable key
                if (previous != sample)
                {
                    if (CanSeekToKeySample(st, sc, previous, presentation)) sample = previous;
                    break;
                }
                if (timestamp == long.MinValue && presentation == long.MinValue) break;
            }

            // a later key can lose leading pictures of the preceding GOP
            if (checkPts && sample.Index > 0)
            {
                int edit = sample.Range >= 0 && sc.Ranges[sample.Range].End != 0 ? sample.Range : sc.OpenEdit;
                long pts = EditDts(sc, edit, SamplePts(sc, st, sample.Index)), before = SatSub(EditDts(sc, edit, index[sample.Index].Timestamp), 1);
                if (pts > target && before < timestamp && before < presentation)
                {
                    timestamp = SatAdd(before, SatAdd(sc.MinCorrectedPts, sc.DtsShift));
                    presentation = before;
                    continue;
                }
            }
            SetCurrent(sc, sample);
            sc.SeekPending = true;
            if (SeekHasPreroll && sample.Index > 0 && keySeek) sc.Current.Index = RecoverySeek(st, sc, sample.Index, target);
            return sc.Current.Index;
        }
    }

    private const int RecoveryMaxSamples = 300, RecoveryMaxBytes = 64 << 20;

    /// <summary>MOVRecoveryProbe.</summary>
    private struct RecoveryProbe
    {
        public Parser? Parser;
        public byte[] Buffer;
        public int Scanned;
        public long Bytes;
    }

    /// <summary>mov_parse_sample: what <see cref="Parser.FullPicture"/> says after the sample; false to give up.</summary>
    private bool ParseSample(MediaStream st, ref RecoveryProbe probe, int sample, out int full)
    {
        full = -1;
        var e = st.PacketIndex[sample];
        if (++probe.Scanned > RecoveryMaxSamples || e.Size > RecoveryMaxBytes - probe.Bytes || e.Size <= 0 || e.Pos < 0) return false;
        probe.Bytes += e.Size;
        var pb = IO;
        pb.Seek(e.Pos);
        if (pb.Position != e.Pos) return false;
        if (probe.Buffer.Length < e.Size + FFConst.InputPadding) probe.Buffer = new byte[e.Size + e.Size / 16 + FFConst.InputPadding];
        if (pb.ReadExact(probe.Buffer.AsSpan(0, e.Size)) != e.Size) return false;
        probe.Buffer.AsSpan(e.Size, FFConst.InputPadding).Clear();
        probe.Parser!.ParseComplete(probe.Buffer.AsSpan(0, e.Size));
        full = probe.Parser.FullPicture;
        return true;
    }

    /// <summary>mov_index_is_contiguous: whether the index holds every sample between two file positions.</summary>
    private bool IsContiguous(long start, long end)
    {
        if (!_fragsComplete) return true;
        for (int i = Math.Max(SearchMoof(start) - 1, 0); i < _frags.Count && _frags[i].MoofOffset < end; i++)
            if (_frags[i].MoofEnd == 0) return false;
        return true;
    }

    /// <summary>mov_recovered_sample: 1 when the pictures decoded from the key sample are whole from the sample <paramref name="recovered"/> on, 0 when that is
    /// after the target or not known, -1 to give up.</summary>
    private int RecoveredSample(MediaStream st, ref RecoveryProbe probe, int key, int end, long target, out int recovered)
    {
        var index = st.PacketIndex;
        recovered = key;
        probe.Parser = ParserRegistry.Create(st.Par.CodecId);
        if (probe.Parser is null) return -1;
        probe.Parser.Configure(st.Par);
        int i = key;
        if (!ParseSample(st, ref probe, key, out int state)) return -1;
        while (state == 0)
        {
            if (++i >= end || index[i].Timestamp > target) break;
            if (!ParseSample(st, ref probe, i, out state)) return -1;
        }
        if (!IsContiguous(index[key].Pos, i < index.Count ? index[i].Pos : long.MaxValue)) return -1;
        recovered = i;
        return i == key || state == 1 ? 1 : 0;
    }

    /// <summary>
    /// mov_recovery_seek: a key sample may be a recovery point, as with the intra refresh of a low latency encoder. Looks back for
    /// one whose recovered picture is presented by the target, and not before the lower bound of the seek.
    /// </summary>
    private int RecoverySeek(MediaStream st, MovTrack sc, int sample, long target)
    {
        var index = st.PacketIndex;
        int first = 0, end = index.Count;
        if (sc.Current.Range >= 0)
        {
            ref var r = ref sc.Ranges[sc.Current.Range];
            (first, end) = ((int)r.Start, r.End != 0 ? (int)r.End : end);
        }
        long offset = SampleDts(sc, 0);
        if (!sc.Readable || !IO.CanSeek || sc.StsdCount != 1 || sc.EncryptionIndex is not null || sc.Encryption is not null) return sample;
        target = SatSub(target, offset);
        var probe = new RecoveryProbe { Buffer = [] };
        for (int key = sample; ;)
        {
            int found = RecoveredSample(st, ref probe, key, end, target, out int recovered);
            if (found < 0 || found > 0 && key == sample && recovered == sample) return sample;
            if (found > 0)
            {
                long pts = SamplePts(sc, st, recovered);
                // looking further back lands earlier
                if (SeekMinTs != long.MinValue && MathUtil.CompareTs(SatAdd(pts, offset), st.TimeBase, SeekMinTs, SeekTimeBase) < 0) return sample;
                if (pts <= target) return key;
            }
            do
            {
                if (key-- <= first || sample - key > RecoveryMaxSamples) return sample;
            }
            while ((index[key].Flags & IndexFlags.Keyframe) == 0);
            if (!IsContiguous(index[key].Pos, index[sample].Pos)) return sample;
        }
    }

    private static int SkipSamplesAt(MediaStream st, MovTrack sc, int sample)
    {
        if (st.Par.CodecType != MediaType.Audio || sc.PacketSkip != 0 || sc.Current.Range != (sc.RangeCount > 0 ? 0 : -1) || st.Par.SampleRate <= 0) return 0;
        var index = st.PacketIndex;
        long off = MathUtil.RescaleQ(SatSub(index[sample].Timestamp, index[FirstSample(sc)].Timestamp), st.TimeBase, new(1, st.Par.SampleRate));
        return (int)Math.Max(st.Par.InitialPadding - off, 0);
    }

    private static long SeekAnchor(MediaStream st, Rational tb, long dts, long pts, bool preroll)
    {
        var par = st.Par;
        long delay = 0;
        if (par.CodecType == MediaType.Audio && pts > dts)
        {   // a seek with explicit preroll has already moved the primary DTS
            if (preroll || par.SeekPreroll <= 0 || par.SampleRate <= 0) pts = dts;
            else delay = MathUtil.RescaleQRnd(par.SeekPreroll, new(1, par.SampleRate), st.TimeBase, Rounding.Up);
        }
        if (pts == dts) return MathUtil.RescaleQ(dts, tb, st.TimeBase);
        // rounding the PTS up can skip a cue still active at the seek point
        return SatSub(MathUtil.RescaleQRnd(pts, tb, st.TimeBase, Rounding.Down), delay);
    }

    public override bool Seek(int streamIndex, long time, SeekFlags flags)
    {
        try { return SeekTo(streamIndex, time, flags); }
        catch (SharpFFException) { return false; }
    }

    private bool SeekTo(int streamIndex, long time, SeekFlags flags)
    {
        while (_iamfPackets.TryDequeue(out var old))
        {
            old.Unref();
            _iamfFree.Push(old);
        }
        if (streamIndex < 0 || streamIndex >= Streams.Count) return false;
        var st = Streams[streamIndex];
        // the pre-roll moved the time back; recovery is due by the request
        long recovery = SeekHasPreroll ? MathUtil.RescaleQ(SeekTs, SeekTimeBase, st.TimeBase) : time;
        int sample = SeekStream(st, time, FFConst.NoPts, recovery, flags, false);
        if (sample < 0) return false;
        // resend sample description side data after flushing queued packets
        foreach (var s in Streams)
        {
            var c = Track(s);
            c.LastEditDts = c.LastShownDts = FFConst.NoPts;
            c.LastStsd = null;
            c.LastPalette = null;
        }
        var sc = Track(st);
        if (!_seekIndividually)
        {
            int range = sc.Current.Range;
            foreach (var s in Streams)
            {
                RewindSamples(Track(s));
                Track(s).SeekPending = true;
            }
            while (true)
            {
                if (FindNextSample() is not { } next) return false;
                var c = Track(next);
                if (c.FfIndex == streamIndex && c.Current.Index == sample && c.Current.Range == range) return true;
                NextSample(c);
            }
        }

        int edit = CurrentEdit(sc);
        long seekDts = EditDts(sc, edit, st.PacketIndex[sample].Timestamp), seekPts = seekDts, root = _nextRootAtom, presentation = FFConst.NoPts;
        var type = st.Par.CodecType;
        if (type == MediaType.Video)
            presentation = Math.Max(edit >= 0 ? sc.Ranges[edit].PresentationStart : long.MinValue, EditDts(sc, edit, SamplePts(sc, st, sample)));
        if ((flags & SeekFlags.Backward) != 0 && presentation != FFConst.NoPts && MathUtil.CompareTs(presentation, st.TimeBase, SeekTs, SeekTimeBase) <= 0) seekPts = presentation;
        st.State.SkipSamples = SkipSamplesAt(st, sc, sample);
        foreach (var s in Streams)
        {
            if (s == st) continue;
            var c = Track(s);
            _nextRootAtom = 0;
            long t = SeekAnchor(s, st.TimeBase, seekDts, seekPts, SeekHasPreroll), editTime = FFConst.NoPts;
            // the video search takes a presentation time, undo its offset
            if (seekPts == seekDts && type == MediaType.Video && s.Par.CodecType == type) t = SatAdd(t, SatAdd(c.MinCorrectedPts, c.DtsShift));
            if (presentation != FFConst.NoPts && s.Par.CodecType is MediaType.Video or MediaType.Audio) editTime = MathUtil.RescaleQ(presentation, st.TimeBase, s.TimeBase);
            long target = MathUtil.RescaleQRnd(SeekTs, SeekTimeBase, s.TimeBase, Rounding.Down);
            // next to seeked audio, its discarded pre-roll must come before
            if (SeekHasPreroll && type == MediaType.Audio && s.Par.CodecType == type && s.Par.SeekPreroll > 0 && s.Par.SampleRate > 0)
                t = SatSub(t, MathUtil.RescaleQ(s.Par.SeekPreroll, new(1, s.Par.SampleRate), s.TimeBase));
            int found;
            try { found = SeekStream(s, t, editTime, target, flags, seekPts != seekDts); }
            catch (SharpFFException) { found = -1; }
            if (found >= 0) s.State.SkipSamples = SkipSamplesAt(s, c, found);
            // reading resumes from the earliest fragment a read stream landed in
            if ((!s.Discard || c.Iamf is not null) && _nextRootAtom != 0 && (root == 0 || _nextRootAtom < root)) root = _nextRootAtom;
        }
        _nextRootAtom = root;
        return true;
    }
}
