// Port of the movie fragment handling of libavformat/mov.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovDemuxer
{
    // MOVFragment: state of the fragment being parsed
    private bool _foundTfhd;
    private uint _fragTrackId, _fragStsdId, _fragDuration, _fragSize, _fragFlags;
    private long _fragBase, _moofOffset, _implicitOffset;
    private readonly List<TrackExtends> _trex = [];
    // MOVFragmentIndex, sorted by moof offset
    private readonly List<FragIndexItem> _frags = [];
    private int _fragCurrent = -1;
    private bool _fragsComplete, _haveMfraSize, _lookedForMfra;
    private uint _mfraSize;

    private MediaStream? FindTrack(uint id)
    {
        foreach (var st in Streams) if (Track(st).Id == (int)id) return st;
        return null;
    }

    /// <summary>get_frag_stream_info: position in Streams of the item, or -1.</summary>
    private int FindFragStream(int index, int id)
    {
        if ((uint)index >= (uint)_frags.Count) return -1;
        var s = _frags[index].Streams;
        for (int i = 0; i < s.Length; i++) if (s[i].Id == id) return i;
        return -1;
    }

    private bool HasFragStream => (uint)_fragCurrent < (uint)_frags.Count && (uint)_frags[_fragCurrent].Current < (uint)_frags[_fragCurrent].Streams.Length;
    private ref FragStreamInfo FragStream => ref _frags[_fragCurrent].Streams[_frags[_fragCurrent].Current];

    /// <summary>search_frag_moof_offset: first item at or after the offset.</summary>
    private int SearchMoof(long offset)
    {
        int n = _frags.Count;
        if (n == 0 || _frags[n - 1].MoofOffset < offset) return n;
        int a = -1, b = n;
        while (b - a > 1)
        {
            int m = (a + b) >> 1;
            if (_frags[m].MoofOffset >= offset) b = m;
            else a = m;
        }
        return b;
    }

    private long FragTime(MediaStream st, int index)
    {
        var sc = Track(st);
        var item = _frags[index];
        if (sc.HasSidx)
        {
            int k = FindFragStream(index, sc.Id);
            if (k < 0) return FFConst.NoPts;
            ref var f = ref item.Streams[k];
            return f.SidxPts != FFConst.NoPts ? f.SidxPts : f.FirstTfraPts;
        }
        foreach (ref var f in item.Streams.AsSpan())
        {
            if (st.Id != f.Id) continue;
            var src = Streams.FindLast(s => Track(s).Id == st.Id);
            if (src is null) continue;
            long t = f.SidxPts != FFConst.NoPts ? f.SidxPts : f.FirstTfraPts != FFConst.NoPts ? f.FirstTfraPts : f.TfdtDts;
            if (t != FFConst.NoPts) return MathUtil.RescaleQ(t, src.TimeBase, st.TimeBase);
        }
        return FFConst.NoPts;
    }

    private int SearchFragTimestamp(MediaStream st, long timestamp)
    {
        int a = -1, b = _frags.Count;
        while (b - a > 1)
        {
            int m0 = (a + b) >> 1, m = m0;
            long t = FFConst.NoPts;
            while (m < b && (t = FragTime(st, m)) == FFConst.NoPts) m++;
            if (m < b && t <= timestamp) a = m;
            else b = m0;
        }
        return a;
    }

    /// <summary>update_frag_index: index of the item at this offset, inserted if new.</summary>
    private int UpdateFragIndex(long offset)
    {
        int index = SearchMoof(offset);
        if (index < _frags.Count && _frags[index].MoofOffset == offset) return index;
        var info = new FragStreamInfo[Streams.Count];
        for (int i = 0; i < info.Length; i++)
        {
            int id = Track(Streams[i]).Id;
            if (id < 0) return -1; // streams lack track ids
            info[i] = new() { Id = id };
        }
        _frags.Insert(index, new FragIndexItem { MoofOffset = offset, Streams = info });
        if (index <= _fragCurrent) _fragCurrent++;
        return index;
    }

    private void ReadMoof(IOReader pb, MovAtom atom)
    {
        _foundTfhd = false;
        _implicitOffset = _moofOffset;
        if (!_lookedForMfra && _useMfraFor > 0)
        {
            _lookedForMfra = true;
            if (pb.CanSeek) ReadMfra(pb);
        }
        _fragCurrent = UpdateFragIndex(_moofOffset);
        if (_fragCurrent >= 0)
        {
            var item = _frags[_fragCurrent];
            if (item.HeadersRead) return; // its samples are already in the index
            item.MoofEnd = SatAdd(pb.Position, atom.Size);
            item.HeadersRead = true;
        }
        ReadDefault(pb, atom);
    }

    private void ReadTraf(IOReader pb, MovAtom atom)
    {
        _foundTfhd = false;
        ReadDefault(pb, atom);
        _fragTrackId = 0;
    }

    private void ReadTrex(IOReader pb)
    {
        Duration = FFConst.NoPts; // the duration from mvhd does not represent the whole file
        pb.ReadU32BE();
        _trex.Add(new(pb.ReadU32BE(), pb.ReadU32BE(), pb.ReadU32BE(), pb.ReadU32BE(), pb.ReadU32BE()));
    }

    private void ReadTfhd(IOReader pb)
    {
        pb.ReadByte();
        uint flags = pb.ReadU24BE(), id = pb.ReadU32BE();
        if (id == 0) throw SharpFFException.InvalidData("invalid tfhd track id");
        int t = _trex.FindIndex(x => x.TrackId == id);
        if (t < 0)
        {
            Log.Warn($"could not find corresponding trex (id {id})");
            return;
        }
        var trex = _trex[t];
        _foundTfhd = true;
        _fragTrackId = id;
        if ((uint)_fragCurrent < (uint)_frags.Count) _frags[_fragCurrent].Current = FindFragStream(_fragCurrent, (int)id);
        _fragBase = (flags & 1) != 0 ? (long)pb.ReadU64BE() : (flags & 0x20000) != 0 ? _moofOffset : _implicitOffset;
        _fragStsdId = (flags & 2) != 0 ? pb.ReadU32BE() : trex.StsdId;
        _fragDuration = (flags & 8) != 0 ? pb.ReadU32BE() : trex.Duration;
        _fragSize = (flags & 0x10) != 0 ? pb.ReadU32BE() : trex.Size;
        _fragFlags = (flags & 0x20) != 0 ? pb.ReadU32BE() : trex.Flags;
        if (!HasFragStream) return;
        ref var f = ref FragStream;
        f.NextTrunDts = FFConst.NoPts;
        f.StsdId = (int)_fragStsdId;
    }

    private void ReadTfdt(IOReader pb)
    {
        if (FindTrack(_fragTrackId) is not { } st)
        {
            Log.Warn($"could not find corresponding track id {_fragTrackId}");
            return;
        }
        var sc = Track(st);
        if ((uint)(sc.PseudoStreamId + 1) != _fragStsdId && sc.PseudoStreamId != -1) return;
        int version = pb.ReadByte();
        pb.ReadU24BE();
        long t = version != 0 ? (long)pb.ReadU64BE() : pb.ReadU32BE();
        if (HasFragStream) FragStream.TfdtDts = t;
        sc.TrackEnd = t;
    }

    /// <summary>frag_prev_end: end time of the preceding fragment of the track.</summary>
    private long FragPrevEnd(int id)
    {
        for (int i = _fragCurrent - 1; i >= 0 && _frags[i].HeadersRead; i--)
        {
            int k = FindFragStream(i, id);
            if (k >= 0 && _frags[i].Streams[k].IndexBase >= 0) return _frags[i].Streams[k].NextTrunDts;
        }
        return FFConst.NoPts;
    }

    private void ReadTrun(IOReader pb, MovAtom atom)
    {
        const uint dataOffsetFlag = 1, firstFlagsFlag = 4, durationFlag = 0x100, sizeFlag = 0x200, flagsFlag = 0x400, ctsFlag = 0x800;
        if (!_foundTfhd) throw SharpFFException.InvalidData("trun track id unknown, no tfhd was found");
        if (FindTrack(_fragTrackId) is not { } st)
        {
            Log.Warn($"could not find corresponding track id {_fragTrackId}");
            return;
        }
        var sc = Track(st);
        var index = st.PacketIndex;
        if ((uint)(sc.PseudoStreamId + 1) != _fragStsdId && sc.PseudoStreamId != -1) return;
        // later fragments can increase dts_shift but cannot move the first DTS
        long origin = sc.StblIndexEntries != 0 ? Math.Min(index[0].Timestamp, 0) : 0;

        // new entries go before the ones of the next fragment that was read
        int at = index.Count, nextFrag = -1;
        for (int i = _fragCurrent + 1; i < _frags.Count; i++)
        {
            int k = FindFragStream(i, sc.Id);
            if (k < 0 || _frags[i].Streams[k].IndexBase < 0) continue;
            nextFrag = i;
            at = _frags[i].Streams[k].IndexBase;
            break;
        }

        pb.ReadByte();
        uint flags = pb.ReadU24BE(), wanted = pb.ReadU32BE();
        if (wanted != 0 && _fragSize == 0 && (flags & sizeFlag) == 0) throw SharpFFException.InvalidData("trun samples have no size");
        int dataOffset = (flags & dataOffsetFlag) != 0 ? (int)pb.ReadU32BE() : 0;
        uint firstFlags = (flags & firstFlagsFlag) != 0 ? pb.ReadU32BE() : _fragFlags;
        int entrySize = 4 * System.Numerics.BitOperations.PopCount(flags & (durationFlag | sizeFlag | flagsFlag | ctsFlag));
        long fileSize = IO.Length, maxEntries = long.MaxValue;
        if (fileSize > 0) maxEntries = fileSize - index.Count;
        if (entrySize != 0)
        {
            long left = atom.Size - 8 - ((flags & dataOffsetFlag) != 0 ? 4 : 0) - ((flags & firstFlagsFlag) != 0 ? 4 : 0);
            if (pb.Length >= pb.Position) left = Math.Min(left, pb.Length - pb.Position);
            maxEntries = Math.Min(maxEntries, left / entrySize);
        }
        if (wanted > maxEntries || wanted + (long)index.Count >= int.MaxValue / 32) throw SharpFFException.InvalidData($"trun sample count {wanted} exceeds the {maxEntries} samples the input can hold");
        int entries = (int)wanted;

        long dts = FFConst.NoPts, pts = FFConst.NoPts;
        if (HasFragStream)
        {
            ref var f = ref FragStream;
            bool hasTfdt = f.TfdtDts != FFConst.NoPts, hasTfra = f.FirstTfraPts != FFConst.NoPts, hasSidx = f.SidxPts != FFConst.NoPts;
            // a tfra time only places the fragments that have no tfdt
            bool useTfra = hasTfra && !(hasTfdt && _useTfdt);
            if (hasTfdt && _useMfraFor == MfraDts && hasTfra) sc.TfraUsesEditOffset = SatAdd(f.FirstTfraPts, sc.TimeOffset) == f.TfdtDts;
            long prevEnd;
            if (f.NextTrunDts != FFConst.NoPts) dts = f.NextTrunDts;
            else if (useTfra && _useMfraFor == MfraPts) pts = f.FirstTfraPts;
            else if (useTfra && _useMfraFor == MfraDts) dts = hasTfdt && sc.TfraUsesEditOffset ? f.TfdtDts : f.FirstTfraPts;
            else if (hasTfdt && (_useTfdt || !hasSidx)) dts = f.TfdtDts;
            else if (hasSidx) dts = SatAdd(f.SidxPts, sc.TimeOffset);
            else if (f.IndexBase < 0 && (prevEnd = FragPrevEnd((int)_fragTrackId)) != FFConst.NoPts) dts = prevEnd;
            if (dts != FFConst.NoPts) dts = SatAdd(dts, origin);
        }
        if (dts == FFConst.NoPts && pts == FFConst.NoPts)
        {
            dts = SatAdd(sc.TrackEnd, origin);
            if (st.Par.CodecType == MediaType.Video && _foundMoov && HasTiming(sc, at - 1))
            {   // the last stbl sample may now carry a presentation duration
                if (at == sc.StblIndexEntries) dts = sc.StblEnd;
                else if (sc.Tts[at - 1].Duration != 0) dts = SatAdd(index[at - 1].Timestamp, sc.Tts[at - 1].Duration);
            }
        }
        long offset = unchecked(_fragBase + dataOffset);
        if (entries == 0) return;

        bool addStsc = sc.StsdCount > 1 && sc.PseudoStreamId < 0;
        int old = index.Count, total = old + entries, tail = old - at;
        if (sc.Tts.Length < total) Array.Resize(ref sc.Tts, Math.Max(total, (int)Math.Min(total * 3L / 2, int.MaxValue / 32)));
        // samples without time to sample entries get zero valued ones
        if (sc.TtsCount < old) sc.Tts.AsSpan(sc.TtsCount, old - sc.TtsCount).Clear();
        index.Extend(entries);
        var span = index.Span;
        var tts = sc.Tts;
        if (tail > 0)
        {   // make a hole for the new samples
            span.Slice(at, tail).CopyTo(span[(at + entries)..]);
            tts.AsSpan(at, tail).CopyTo(tts.AsSpan(at + entries));
            // preserve a pending seek; otherwise samples inserted at the cursor are the next ones to read
            if (at < sc.Current.Index || at == sc.Current.Index && sc.SeekPending) sc.Current.Index += entries;
            if (sc.TailRange >= 0 && at < sc.Ranges[sc.TailRange].Start) sc.ElstSamples = -1;
        }
        sc.TtsCount = sc.SttsCount = total;
        if ((flags & ctsFlag) != 0) sc.CttsCount = total;
        if (HasFragStream && FragStream.IndexBase < 0) FragStream.IndexBase = at;

        long prevDts = at > 0 ? span[at - 1].Timestamp : FFConst.NoPts;
        int distance = 0, n = 0;
        for (; n < entries && !pb.Eof; n++)
        {
            uint duration = _fragDuration, size = _fragSize, sampleFlags = n != 0 ? _fragFlags : firstFlags;
            int cts = 0;
            if ((flags & durationFlag) != 0) duration = pb.ReadU32BE();
            if ((flags & sizeFlag) != 0) size = pb.ReadU32BE();
            if ((flags & flagsFlag) != 0) sampleFlags = pb.ReadU32BE();
            if ((flags & ctsFlag) != 0) cts = (int)pb.ReadU32BE();
            if (duration > _maxSttsDelta)
            {
                Log.Warn($"Too large sample duration {duration} in trun entry {n} in st:{st.Index}. Clipping to 1.");
                duration = 1;
            }
            UpdateDtsShift(sc, cts);
            if (pts != FFConst.NoPts)
            {
                dts = SatAdd(SatSub(SatAdd(pts, sc.TimeOffset), cts), origin);
                pts = FFConst.NoPts;
            }
            var f = IndexFlags.None;
            if ((sampleFlags & (0x00010000 | 0x01000000)) == 0)
            {
                distance = 0;
                f = IndexFlags.Keyframe;
            }
            // fragments can overlap in time: discard overlapping frames after decoding
            if (prevDts >= dts) f |= IndexFlags.Discard;
            span[at] = new IndexEntry { Pos = offset, Timestamp = dts, Size = (int)(size & 0x3FFFFFFF) << 2 >> 2, MinDistance = distance, Flags = f };
            tts[at] = new TimeToSample { Present = true, RunStart = n == 0, Duration = duration, Offset = cts };
            at++;
            distance++;
            if (dts > long.MaxValue - duration)
            {
                // the entries not filled in are not samples
                CloseGap(sc, index, at, entries - n - 1);
                throw SharpFFException.InvalidData("timestamp overflow in trun");
            }
            dts += duration;
            offset = unchecked(offset + size);
            sc.DataSize = unchecked(sc.DataSize + size);
            if (duration <= long.MaxValue - sc.DurationForFps && sc.FramesForFps < int.MaxValue)
            {
                sc.DurationForFps += duration;
                sc.FramesForFps++;
            }
        }
        dts = SatSub(dts, origin);
        if (HasFragStream) FragStream.NextTrunDts = dts;
        if (n < entries)
        {   // EOF before reading all entries
            CloseGap(sc, index, at, entries - n);
            entries = n;
        }
        if (addStsc && entries > 0)
        {   // keep fragment runs in coded sample order after the initial stsc runs
            int first = at - entries, i = sc.StscCount + sc.StscFragmentCount;
            Slot(ref sc.Stsc, i);
            for (; i > sc.StscCount && sc.Stsc[i - 1].Index >= first; i--)
            {
                sc.Stsc[i] = sc.Stsc[i - 1];
                sc.Stsc[i].Index += entries;
            }
            sc.Stsc[i] = new StscEntry { Index = first, Id = (int)_fragStsdId };
            sc.StscFragmentCount++;
        }
        // the end of this fragment may overlap the start of the next one
        prevDts = at > 0 ? index[at - 1].Timestamp : FFConst.NoPts;
        for (int i = at; i < index.Count && prevDts >= index[i].Timestamp; i++) index[i].Flags |= IndexFlags.Discard;
        for (int i = nextFrag; i >= 0 && i < _frags.Count; i++)
        {   // the entries of later fragments moved
            int k = FindFragStream(i, sc.Id);
            if (k >= 0 && _frags[i].Streams[k].IndexBase >= 0) _frags[i].Streams[k].IndexBase += entries;
        }
        CheckEof(pb, "TRUN");
        if (HasFragStream) FragStream.Samples += entries;
        _implicitOffset = offset;
        sc.TrackEnd = dts;
        sc.MediaDuration = Math.Max(sc.MediaDuration, dts);
        if (sc.RangeCount == 0 || sc.Elst is not null && sc.ElstSamples != int.MaxValue) st.Duration = Math.Max(st.Duration, dts);
        else if (sc.OpenEdit >= 0)
        {   // the last edit presents these samples, up to its authored end
            ref var e = ref sc.Ranges[sc.OpenEdit];
            long end = Math.Min(FragmentPresentationEnd(sc, st, at - entries, at, long.MinValue), EditEnd(sc, sc.OpenEdit));
            st.Duration = Math.Max(st.Duration, SatAdd(e.PresentationStart, SatSub(end, e.MediaStart)));
        }
    }

    private static void CloseGap(MovTrack sc, StreamIndex index, int at, int gap)
    {
        if (gap <= 0) return;
        var span = index.Span;
        span[(at + gap)..].CopyTo(span[at..]);
        sc.Tts.AsSpan(at + gap, sc.TtsCount - (at + gap)).CopyTo(sc.Tts.AsSpan(at));
        index.Truncate(index.Count - gap);
        sc.TtsCount -= gap;
        if (at < sc.Current.Index) sc.Current.Index -= gap;
    }

    private void ReadSidx(IOReader pb, MovAtom atom)
    {
        long streamSize = pb.Length, offset = SatAdd(pb.Position, atom.Size);
        int version = pb.ReadByte();
        if (version > 1)
        {
            Log.Warn($"sidx version {version} is not implemented");
            return;
        }
        pb.ReadU24BE();
        uint id = pb.ReadU32BE();
        if (FindTrack(id) is not { } st)
        {
            Log.Warn($"could not find corresponding track id {id}");
            return;
        }
        var sc = Track(st);
        var tb = new Rational(1, (int)pb.ReadU32BE());
        if (tb.Den <= 0) throw SharpFFException.InvalidData($"Invalid sidx timescale 1/{tb.Den}");
        long pts = version == 0 ? pb.ReadU32BE() : (long)pb.ReadU64BE(), offAdd = version == 0 ? pb.ReadU32BE() : (long)pb.ReadU64BE();
        if (offAdd > 0 ? offset > long.MaxValue - offAdd : offset < long.MinValue - offAdd) throw SharpFFException.InvalidData("invalid sidx offset");
        offset += offAdd;
        pb.ReadU16BE();
        int count = pb.ReadU16BE();
        if (count == 0) throw SharpFFException.InvalidData("empty sidx");
        if (sc.FirstFragOffset == 0 || offset < sc.FirstFragOffset) sc.FirstFragOffset = offset;
        for (int i = 0; i < count; i++)
        {
            uint size = pb.ReadU32BE(), duration = pb.ReadU32BE();
            if ((size & 0x80000000) != 0) throw SharpFFException.NotSupported("sidx reference_type 1");
            pb.ReadU32BE();
            int index = UpdateFragIndex(offset), k = FindFragStream(index, sc.Id);
            if (k >= 0) _frags[index].Streams[k].SidxPts = MathUtil.RescaleQ(pts, tb, st.TimeBase);
            if (offset > long.MaxValue - size || pts > long.MaxValue - duration) throw SharpFFException.InvalidData("invalid sidx entry");
            offset += size;
            pts += duration;
        }
        st.Duration = sc.TrackEnd = MathUtil.RescaleQ(pts, tb, st.TimeBase);
        sc.SidxEnd = Math.Max(sc.SidxEnd, st.Duration);
        sc.HasSidx = true;

        // see if the remaining bytes are just an mfra which we can ignore
        bool complete = offset == streamSize;
        if (!complete && pb.CanSeek && streamSize > 0)
        {
            if (!_haveMfraSize)
            {
                long pos = pb.Position;
                pb.Seek(streamSize - 4);
                _mfraSize = pb.ReadU32BE();
                _haveMfraSize = true;
                pb.Seek(pos);
            }
            complete = offset == streamSize - _mfraSize;
        }
        if (!complete) return;
        MediaStream? reference = null;
        foreach (var item in _frags)
        {
            for (int j = 0; reference is null && j < item.Streams.Length; j++) if (item.Streams[j].SidxPts != FFConst.NoPts) reference = Streams[j];
            if (reference is not null) break;
        }
        if (reference is not null)
            foreach (var s in Streams)
            {
                var c = Track(s);
                if (c.HasSidx) continue;
                s.Duration = c.TrackEnd = MathUtil.Rescale(reference.Duration, c.TimeScale, Track(reference).TimeScale);
                c.MediaDuration = Math.Max(c.MediaDuration, s.Duration);
            }
        if (offAdd == 0) _fragsComplete = true;
    }

    /// <summary>mov_read_mfra: read the random access index at the end of the file into the fragment index.</summary>
    private void ReadMfra(IOReader f)
    {
        long firstMoof = _moofOffset, size = f.Length, pos = f.Position, min = long.MaxValue;
        var entries = new List<(uint Track, long Time, long Offset)>();
        try
        {
            f.Seek(Math.Max(0, size - 4));
            _mfraSize = f.ReadU32BE();
            _haveMfraSize = true;
            if (_mfraSize == 0 || _mfraSize > size) return;
            f.Seek(size - _mfraSize);
            if (f.ReadU32BE() != _mfraSize || f.ReadU32LE() != Bytes.Tag("mfra")) return;
            while (true)
            {
                long start = f.Position;
                uint box = f.ReadU32BE();
                if (f.ReadU32LE() != Bytes.Tag("tfra")) break;
                if (box < 24) return;
                int version = f.ReadByte();
                f.ReadU24BE();
                uint track = f.ReadU32BE(), field = f.ReadU32BE(), items = f.ReadU32BE();
                int extra = 3 + (int)(field >> 4 & 3) + (int)(field >> 2 & 3) + (int)(field & 3);
                if (items > (box - 24) / ((version == 1 ? 16 : 8) + extra)) return;
                for (uint i = 0; i < items; i++)
                {
                    if (f.Eof) return;
                    if (version == 1) entries.Add((track, (long)f.ReadU64BE(), (long)f.ReadU64BE()));
                    else entries.Add((track, f.ReadU32BE(), f.ReadU32BE()));
                    f.Skip(extra);
                }
                f.Seek(start + box);
            }
            if (entries.Count == 0) return;
            foreach (var e in entries)
            {
                if (e.Offset >= size - _mfraSize) return;
                min = Math.Min(min, e.Offset);
            }
            if (min != firstMoof)
            {
                Log.Warn("mfra does not match the fragments or does not list the first one, ignoring it");
                return;
            }
            foreach (var e in entries)
            {
                int index = UpdateFragIndex(e.Offset), k = FindFragStream(index, (int)e.Track);
                if (k >= 0 && _frags[index].Streams[k].FirstTfraPts == FFConst.NoPts) _frags[index].Streams[k].FirstTfraPts = e.Time;
                if (_useMfraFor == MfraDts && FindTrack(e.Track) is { } st && Track(st) is var sc && (sc.FirstFragOffset == 0 || e.Offset < sc.FirstFragOffset))
                    sc.FirstFragOffset = e.Offset;
            }
            _fragsComplete = true;
        }
        finally { f.Seek(pos); }
    }
}
