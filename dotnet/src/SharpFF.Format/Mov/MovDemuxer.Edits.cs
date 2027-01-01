// Port of the edit list mapping of libavformat/mov.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovDemuxer
{
    /// <summary>mov_join_edits: adjacent unit rate edits with the same mapping are one continuous interval.</summary>
    /// <summary>mov_edit_scale: fitted media edits use the track clock, empty edits the movie clock.</summary>
    private int EditScale(MovTrack sc, long time) => sc.StoredTimeScale != 0 && time >= 0 ? sc.TimeScale : _timeScale;

    private void JoinEdits(MovTrack sc)
    {
        if (sc.ElstCount == 0) return;
        int count = 1;
        var t = sc.Elst!;
        for (int i = 1; i < sc.ElstCount; i++)
        {
            var edit = t[i];
            ref var prev = ref t[count - 1];
            int scale = EditScale(sc, edit.Time);
            bool open = edit.Duration == 0 && i + 1 == sc.ElstCount && !sc.ElstUpdated && sc.StblIndexEntries == 0 && _trex.Count > 0;
            if (prev.Time >= 0 && edit.Time >= 0 && prev.Rate == 1.0f && edit.Rate == 1.0f && prev.Duration > 0 && (edit.Duration > 0 || open)
                && scale > 0 && prev.Duration <= long.MaxValue - edit.Duration
                && MathUtil.CompareTs(edit.Time - prev.Time, new(1, sc.TimeScale), prev.Duration, new(1, scale)) == 0)
                prev.Duration = open ? 0 : prev.Duration + edit.Duration;
            else t[count++] = edit;
        }
        sc.ElstCount = count;
    }

    private static int SkipSamplesOf(MovTrack sc, int rate, long ticks)
    {
        if (rate > 0) ticks = MathUtil.Rescale(ticks, rate, sc.TimeScale);
        return (int)Math.Clamp(ticks, 0, int.MaxValue);
    }

    /// <summary>mov_edit_samples_to_keep: keep partially covered samples when the edit ends between samples.</summary>
    private static long EditSamplesToKeep(long start, long duration, int trackScale, int movieScale, long rate)
    {
        long whole = MathUtil.RescaleRnd(duration, trackScale, movieScale, Rounding.Down);
        long frac = duration % movieScale * trackScale % movieScale;
        long diff = SatSub(whole, start), max = long.MaxValue / movieScale - 1;
        if (frac == 0 || diff > max || diff < -max) return MathUtil.RescaleRnd(diff, rate, trackScale, Rounding.Up);
        return MathUtil.RescaleRnd(diff * movieScale + frac, rate, (long)trackScale * movieScale, Rounding.Up);
    }

    private static bool HasTiming(MovTrack sc, int sample) => (uint)sample < (uint)sc.TtsCount;

    private static long SamplePts(MovTrack sc, MediaStream st, int sample) =>
        SatAdd(st.PacketIndex[sample].Timestamp, SatAdd(sc.DtsShift, HasTiming(sc, sample) ? sc.Tts[sample].Offset : 0));

    private static long MediaEnd(MovTrack sc) => SatSub(sc.TrackEnd, sc.DtsShift);

    /// <summary>mov_edit_shows: a sample starting before the edit is visible only if it survives the leading skip.</summary>
    private static bool EditShows(long pts, long end, long span, long skip, bool partial) => pts < end && (skip <= 0 || partial && skip < span);

    private static long MediaSampleDuration(MediaStream st, MovTrack sc, int sample, long mediaEnd)
    {
        if (HasTiming(sc, sample) && sc.Tts[sample].Present) return sc.Tts[sample].Duration;
        var index = st.PacketIndex;
        long end = sample + 1 < index.Count ? index[sample + 1].Timestamp : mediaEnd;
        return Math.Max(0, SatSub(end, index[sample].Timestamp));
    }

    private static int FirstSample(MovTrack sc) => sc.RangeCount > 0 ? (int)sc.Ranges[0].Start : 0;

    private static void SetCurrent(MovTrack sc, SampleCursor c)
    {
        sc.Current = c;
        sc.VorbisNextIndex = -1;
    }

    private static void RewindSamples(MovTrack sc) => SetCurrent(sc, new(sc.RangeCount > 0 ? 0 : -1, FirstSample(sc)));

    private static long EditEnd(MovTrack sc, int edit) =>
        edit == sc.OpenEdit && sc.Ranges[edit].Duration == 0 && !sc.ElstUpdated ? long.MaxValue : sc.Ranges[edit].MediaEnd;

    private static void NextSample(MovTrack sc)
    {
        var (range, i) = sc.Current;
        i++;
        if (range >= 0 && sc.Ranges[range].End != 0 && i >= sc.Ranges[range].End)
        {
            range++;
            i = (int)sc.Ranges[range].Start;
        }
        sc.Current = new(range, i);
    }

    /// <summary>mov_current_edit; past the edits, the samples indexed later belong to the last one.</summary>
    private static int CurrentEdit(MovTrack sc) => sc.Current.Range >= 0 && sc.Ranges[sc.Current.Range].End != 0 ? sc.Current.Range : sc.OpenEdit;

    private static long EditDts(MovTrack sc, int edit, long dts) => edit >= 0 ? SatAdd(dts, sc.Ranges[edit].DtsOffset) : SatSub(dts, sc.TimeOffset);
    private static long SampleDts(MovTrack sc, long dts) => EditDts(sc, CurrentEdit(sc), dts);

    /// <summary>mov_more_fragments: look past padding and the random access index. On a pipe, more can follow.</summary>
    private bool MoreFragments()
    {
        var pb = IO;
        if (_nextRootAtom == 0 || _trex.Count == 0) return false;
        if (_nextRootAtom == _continuedAt || !pb.CanSeek) return true;
        long pos = pb.Position;
        pb.Seek(_nextRootAtom);
        bool more = true;
        for (long padding = 4096; ;)
        {
            ulong size = pb.ReadU32BE(), header = 8;
            uint type = pb.ReadU32LE();
            if (pb.Eof)
            {
                more = false;
                break;
            }
            if (type != Bytes.Tag("free") && type != Bytes.Tag("skip") && type != Bytes.Tag("mfra"))
            {
                _continuedAt = _nextRootAtom;
                break;
            }
            if (size == 1)
            {
                size = pb.ReadU64BE();
                if (pb.Eof) break;
                header = 16;
            }
            if (size == 0 || size >= header && unchecked((ulong)pb.Position - header + size) == (ulong)pb.Length)
            {
                more = false;
                break;
            }
            if (size < header || size > (ulong)padding)
            {
                _continuedAt = _nextRootAtom;
                break;
            }
            pb.Skip((long)(size - header));
            padding -= (long)size;
        }
        pb.Seek(pos);
        return more;
    }

    /// <summary>mov_fragment_presentation_end: decode order need not put the last presented picture last.</summary>
    private static long FragmentPresentationEnd(MovTrack sc, MediaStream st, int first, int limit, long end)
    {
        for (int i = first; i < limit; i++) end = Math.Max(end, SatAdd(SamplePts(sc, st, i), sc.Tts[i].Duration));
        return end;
    }

    /// <summary>mov_build_edit_timeline: map the edit intervals over the coded index without rewriting it.</summary>
    private void BuildEditTimeline(MediaStream st, MovTrack sc, bool hasMore)
    {
        long mediaEnd = MediaEnd(sc);
        var index = st.PacketIndex;
        int samples = index.Count;
        bool audio = st.Par.CodecType == MediaType.Audio, video = st.Par.CodecType == MediaType.Video;
        bool fragmentMedia = (audio || video) && sc.StblIndexEntries == 0, forwardOnly = !IO.CanSeek;
        long presentation = 0, movieTime = 0, leadingEmpty = 0, interiorEmpty = 0, firstPts = long.MaxValue;
        bool extended = false, continueVideo = false, wait = false;
        var ranges = sc.Ranges;
        int r = 0, continuation = -1, mapped = 0;
        bool fragmented = sc.StblIndexEntries < samples, canOpen = hasMore && fragmented;

        sc.OpenEdit = -1;
        sc.EditReadEnd = long.MinValue;
        if (_timeScale == 0) Log.Warn("Support for mvhd.timescale = 0 with editlists is not implemented");
        var elst = sc.Elst!;
        for (int i = 0; _timeScale != 0 && i < sc.ElstCount; i++)
        {
            ref var edit = ref elst[i];
            bool last = i + 1 == sc.ElstCount, lastMedia = last && edit.Time >= 0 && edit.Rate == 1.0f;
            // a replacement QuickTime edit already covers its fragments
            bool extend = lastMedia && !sc.ElstUpdated && (fragmented || hasMore && forwardOnly);
            long start = edit.Time, target = presentation, authored = edit.Duration;
            bool nextReference = false, ownOrigin = video && r > 0;
            long endPts = FFConst.NoPts, nextStart = -1, minPts = long.MaxValue;

            // keep frames starting before the exact end of a video media edit
            long duration = MathUtil.RescaleRnd(authored, sc.TimeScale, EditScale(sc, start), audio || video && start >= 0 ? Rounding.Up : Rounding.NearInf);
            if (duration < 0 || start > long.MaxValue - duration) duration = 0;
            // a zero duration of the last edit stands for all samples (ISO/IEC 14496-12 8.6.6.1)
            if (authored == 0 && start >= 0 && last) duration = Math.Clamp(sc.TrackEnd, 0, long.MaxValue - start);
            if (extend)
            {   // like QuickTime, the last media edit extends over the fragments
                int from = fragmented ? sc.StblIndexEntries : 0;
                long end = video ? FragmentPresentationEnd(sc, st, from, samples, sc.TrackEnd) : sc.TrackEnd;
                long available = SatSub(end, start);
                if (fragmentMedia || available > duration)
                {
                    duration = Math.Max(available, 0);
                    authored = 0;
                    extended = true;
                }
            }
            // each edit starts at the rounded sum of the ones before it
            if (movieTime > 0) target = Math.Min(target, MathUtil.Rescale(movieTime, sc.TimeScale, _timeScale));
            movieTime = authored > 0 && movieTime >= 0 ? SatAdd(movieTime, authored) : -1;
            presentation = SatAdd(target, duration);
            edit.PresentationStart = target;
            if (lastMedia && (authored == 0 || !extend && sc.StblIndexEntries != 0 && SatAdd(start, duration) <= sc.MediaDuration)) continuation = i;
            if (wait) continue;
            if (start == -1)
            {
                if (r > 0) interiorEmpty = SatAdd(interiorEmpty, duration);
                else leadingEmpty = SatAdd(leadingEmpty, duration);
                continue;
            }
            if (r == 0) leadingEmpty = target;
            // continue decoding the same GOP across forward fragment edits
            if (continueVideo && ranges[r - 1].End == samples)
            {
                wait = true;
                continue;
            }

            long search = start;
            if (audio)
            {
                search = Math.Max(SatSub(search, sc.TimeScale), index[0].Timestamp);
                // forward edits keep decoding from the preceding edit
                if (sc.DtsShift == 0 && sc.CttsCount == 0 && r > 0 && ranges[r - 1].MediaEnd <= start && ranges[r - 1].End < samples
                    && index[(int)ranges[r - 1].End].Timestamp <= start)
                    search = Math.Max(search, index[(int)ranges[r - 1].End].Timestamp);
            }
            search = SatSub(search, sc.DtsShift);
            int first = index.Search(search, SeekFlags.Backward);
            if (first < 0) first = index.Search(search, SeekFlags.Backward | SeekFlags.Any);
            first = Math.Max(first, 0);
            while (first > 0 && sc.CttsCount != 0 && (SamplePts(sc, st, first) > start || (index[first].Flags & IndexFlags.Keyframe) == 0)) first--;
            if (continueVideo) first = (int)(sc.CttsCount != 0 ? ranges[r - 1].End : Math.Max(first, ranges[r - 1].End));

            ref var range = ref ranges[r];
            range = new IndexRange
            {
                Start = first, MediaStart = start, MediaEnd = SatAdd(start, duration), Duration = authored, PresentationStart = target,
                DtsOffset = SatSub(target, start), FirstDts = long.MinValue,
            };
            if ((forwardOnly ? audio || video : video && fragmentMedia) && edit.Rate == 1.0f)
            {
                int next = i + 1;
                while (next < sc.ElstCount && elst[next].Time == -1) next++;
                if (next < sc.ElstCount && elst[next].Rate == 1.0f && elst[next].Time >= range.MediaEnd)
                {
                    if (audio) range.BufferPreroll = true;
                    else nextStart = elst[next].Time;
                }
            }

            for (int j = first; j < samples; j++)
            {
                long pts = SamplePts(sc, st, j), span = MediaSampleDuration(st, sc, j, mediaEnd), skip = Math.Max(SatSub(start, pts), 0);
                // keep decoding from this reference across a forward cut
                if (nextStart >= 0 && sc.CttsCount != 0 && j > first && pts >= range.MediaEnd)
                {
                    nextReference = true;
                    break;
                }
                if (audio && r == 0 && j == first)
                {   // a frame thread cannot carry the skip to the next packet
                    sc.PacketSkip = span > 0 && skip > span ? 1 : 0;
                    if (skip > 0)
                    {
                        var desc = SampleDesc(sc, j);
                        st.Par.InitialPadding = SkipSamplesOf(sc, desc is not null && sc.StsdCount > 1 ? desc.SampleRate : st.Par.SampleRate, skip);
                    }
                    st.State.SkipSamples = sc.PacketSkip != 0 ? 0 : st.Par.InitialPadding;
                }
                if (EditShows(pts, range.MediaEnd, span, skip, audio || video))
                {
                    if (minPts == long.MaxValue && !ownOrigin && (!video || skip == 0) && !(pts > start && j >= sc.StblIndexEntries))
                        range.DtsOffset = SatSub(SatSub(target, sc.DtsShift), SatAdd(index[j].Timestamp, skip));
                    minPts = Math.Min(minPts, video ? Math.Max(pts, start) : pts);
                }
                range.End = j + 1;
                if (span >= SatSub(range.MediaEnd, pts) && (audio || nextStart >= 0 && sc.CttsCount == 0 || (index[j].Flags & IndexFlags.Keyframe) != 0))
                {   // reordered pictures need a second keyframe at a distinct PTS
                    if (audio || sc.CttsCount == 0 || endPts != FFConst.NoPts && pts != endPts) break;
                    endPts = pts;
                }
            }
            // a fragment may start with a later reference picture or a real gap: keep the authored origin
            if (minPts != long.MaxValue && !ownOrigin && !(video && fragmentMedia && minPts > start)) firstPts = Math.Min(firstPts, SatAdd(minPts, range.DtsOffset));
            if (range.End - range.Start > Math.Min(int.MaxValue - samples, samples * 16L + (1 << 16)) - mapped) break;
            // the next edit starts before a frame kept past the end of this one
            if (video && r > 0)
                ranges[r - 1].MediaEnd = Math.Min(ranges[r - 1].MediaEnd, SatAdd(ranges[r - 1].MediaStart, SatSub(target, ranges[r - 1].PresentationStart)));
            mapped += (int)(range.End - range.Start);
            // later samples belong to the last media edit only if every earlier range ended before the samples ran out
            if (canOpen && lastMedia && !(continueVideo && sc.CttsCount != 0 && minPts == long.MaxValue)) sc.OpenEdit = r;
            else if (range.End == samples) canOpen = false;
            continueVideo = nextStart >= 0;
            r++;
            // finish this edit before mapping the next one from partial input
            if (hasMore && (forwardOnly || sc.Iamf is null) && !nextReference && (range.MediaEnd > mediaEnd || range.End == samples && !last && elst[i + 1].Time >= mediaEnd)) wait = true;
        }

        ranges[r] = new IndexRange { Start = samples };
        sc.TailRange = r;
        sc.RangeCount = r + 1;
        sc.MinCorrectedPts = firstPts == long.MaxValue ? 0 : SatSub(firstPts, leadingEmpty);
        for (int e = 0; e < r; e++)
        {
            ref var x = ref ranges[e];
            if (x.Duration != 0) sc.EditReadEnd = Math.Max(sc.EditReadEnd, x.MediaEnd);
            if (video && sc.MinCorrectedPts > 0 && e == 0) x.DtsOffset = SatSub(x.DtsOffset, sc.MinCorrectedPts);
            if (video && e > 0 && ranges[e - 1].End == x.Start && ranges[e - 1].MediaEnd <= x.MediaStart)
            {
                ref var p = ref ranges[e - 1];
                // a preceding range without samples has no last entry to continue from
                long dts = p.End > 0 ? index[(int)p.End - 1].Timestamp : 0;
                x.FirstDts = Math.Max(SatAdd(SatAdd(dts, p.DtsOffset), 1), SatAdd(p.FirstDts, p.End - p.Start));
            }
        }
        // replayed edits trim their boundary packets independently
        if (r > 1)
        {
            sc.PacketSkip = 1;
            st.State.SkipSamples = 0;
        }
        st.StartTime = leadingEmpty;
        if (continuation >= 0 && sc.HasSidx && !sc.ElstUpdated)
        {
            int i = SearchMoof(sc.FirstFragOffset);
            long offset = SatSub(elst[continuation].PresentationStart, elst[continuation].Time), indexed = sc.SidxEnd;
            // only map the index through the edit when it uses media time
            int k = FindFragStream(i, sc.Id);
            if (k >= 0)
            {
                ref var f = ref _frags[i].Streams[k];
                if (f.SidxPts == elst[continuation].Time && f.SidxPts == f.TfdtDts) indexed = SatAdd(indexed, offset);
            }
            st.Duration = Math.Max(indexed, SatAdd(sc.MediaDuration, offset));
        }
        else if (extended) st.Duration = presentation;
        else if (sc.MediaDuration != FFConst.NoPts) st.Duration = Math.Min(SatAdd(sc.MediaDuration, interiorEmpty), presentation);
    }

    /// <summary>mov_update_edit_timeline; true if the sample selection must be retried.</summary>
    private bool UpdateEditTimeline(MediaStream st, MovTrack sc)
    {
        int samples = st.PacketIndex.Count;
        if (sc.Elst is null || sc.ElstSamples >= samples) return false;
        int at = sc.Current.Range, skip = st.State.SkipSamples, sample = sc.Current.Index;
        bool mapped = at >= 0, grown = mapped && sc.ElstSamples >= 0, hasMore = MoreFragments();
        if (samples == 0)
        {   // a track may not have any samples in the opening fragment
            if (!hasMore) sc.Elst = null;
            return false;
        }
        if (sc.ElstSamples < 0)
        {
            JoinEdits(sc);
            // room for a fragment continuation and the terminating range
            if (sc.Ranges.Length < sc.ElstCount + 2) Array.Resize(ref sc.Ranges, sc.ElstCount + 2);
        }
        // past the edits, the position is at the end of the last one, which can grow
        if (grown)
        {
            long mediaEnd = MediaEnd(sc);
            int tail = sc.TailRange;
            if (at == tail && at > 0)
            {
                sample = (int)(sc.Ranges[at - 1].End + (sample - sc.Ranges[at].Start));
                at--;
            }
            ref var a = ref sc.Ranges[at];
            // while a later forward edit is still beyond the available media, append only samples that end before its start
            bool pending = a.Duration == 0 && a.FirstDts != long.MinValue && a.MediaStart == a.MediaEnd;
            if (hasMore && st.Par.CodecType is MediaType.Audio or MediaType.Video && sc.Iamf is null && at + 1 == tail && a.End == sc.Ranges[tail].Start
                && a.End == sc.Current.Index && samples > a.End && samples <= int.MaxValue / 2
                && (pending || a.Duration != 0 && a.MediaEnd > mediaEnd && a.End > 0 && SamplePts(sc, st, (int)a.End - 1) >= a.MediaStart))
            {
                int j = (int)a.End;
                for (; j < samples; j++)
                {
                    long pts = SamplePts(sc, st, j), end = SatAdd(pts, MediaSampleDuration(st, sc, j, mediaEnd));
                    if (pending ? end > a.MediaStart : pts < a.MediaStart || end >= a.MediaEnd || SatAdd(pts, a.DtsOffset) < st.StartTime) break;
                }
                if (j == samples)
                {
                    if (!pending) st.Duration = Math.Max(st.Duration, SatAdd(a.PresentationStart, SatSub(mediaEnd, a.MediaStart)));
                    sc.Ranges[tail - 1].End = sc.Ranges[tail].Start = sc.ElstSamples = samples;
                    sc.Current = sc.Current with { Range = at };
                    return true;
                }
            }
        }
        BuildEditTimeline(st, sc, hasMore);
        if (!mapped && (!sc.ElstUpdated || sample == 0)) RewindSamples(sc);
        else
        {
            int e = 0;
            var ranges = sc.Ranges;
            if (grown)
            {
                e = Math.Min(at, sc.TailRange);
                // new keyframes can move the preroll start of this edit
                if (ranges[e].End != 0 && sample >= ranges[e].End)
                {
                    e++;
                    if (ranges[e].End == 0 || ranges[e].FirstDts == long.MinValue) sample = (int)ranges[e].Start;
                }
            }
            else
            {   // a fragment replaced the edits while the track plays
                while (ranges[e].End != 0 && (mapped && sample < ranges[e].Start || sample >= ranges[e].End)) e++;
                sc.VorbisNextIndex = -1;
            }
            sample = (int)(ranges[e].End != 0 ? Math.Max(sample, ranges[e].Start) : ranges[e].Start);
            sc.Current = new(e, sample);
            st.State.SkipSamples = skip;
        }
        if (sc.Iamf is not null) foreach (var s in Streams) if (s.Tag == sc) (s.StartTime, s.Duration) = (st.StartTime, st.Duration);
        // map the samples indexed later again while an earlier edit can take them
        sc.ElstSamples = hasMore && sc.OpenEdit < 0 ? samples : int.MaxValue;
        if (sc.ElstSamples == int.MaxValue && !_fragsComplete) sc.Elst = null;
        return true;
    }

    private void ReadElst(IOReader pb, MovAtom atom)
    {
        if (Streams.Count < 1 || _ignoreEditList) return;
        int version = pb.ReadByte();
        pb.ReadU24BE();
        int count = (int)pb.ReadU32BE();
        atom.Size -= 8;
        long entry = version == 1 ? 20 : 12;
        if (atom.Size != count * entry)
        {
            count = (int)(atom.Size / entry);
            if (count * entry != atom.Size) Log.Warn($"ELST atom of {atom.Size} bytes, bigger than {count} entries.");
        }
        if (count < 0) throw SharpFFException.InvalidData("invalid ELST size");
        if (count == 0) return;
        MovTrack sc;
        if (_trakIndex < 0)
        {   // a QuickTime fragment carries the complete edit list of its track
            if (_isom || _fragTrackId == 0 || FindTrack(_fragTrackId) is not { } st) return;
            sc = Track(st);
        }
        else sc = Track(Streams[^1]);
        var t = Table<EditEntry>(pb, count, (int)entry);
        int i = 0;
        bool bad = false;
        for (; i < count && atom.Size > 0 && !pb.Eof; i++)
        {
            ref var e = ref Slot(ref t, i);
            if (version == 1) (e.Duration, e.Time) = ((long)pb.ReadU64BE(), (long)pb.ReadU64BE());
            else (e.Duration, e.Time) = (pb.ReadU32BE(), (int)pb.ReadU32BE());
            e.PresentationStart = long.MaxValue;
            e.Rate = (float)(pb.ReadU32BE() / 65536.0);
            if (e.Rate == 0) e.Time = -1; // like QuickTime, present no media during a dwell
            atom.Size -= entry;
            if (e.Duration >= 0) continue;
            Log.Error($"Track {sc.FfIndex}, edit {i}: Invalid edit list duration={e.Duration}");
            bad = true;
            break;
        }
        if (bad) throw SharpFFException.InvalidData("invalid edit list");
        if (i == 0) return;
        (sc.Elst, sc.ElstCount) = (t, i);
        sc.ElstUpdated |= _trakIndex < 0;
        sc.ElstSamples = -1;
    }
}
