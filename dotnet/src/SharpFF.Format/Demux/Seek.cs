// Port of libavformat/seek.c (LGPL-2.1-or-later): av_seek_frame, avformat_seek_file, ff_seek_frame_binary, seek_frame_generic.
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format;

public abstract partial class Demuxer
{
    /// <summary>True when <see cref="Seek2"/> replaces <see cref="Seek"/>.</summary>
    protected virtual bool HasSeek2 => false;
    /// <summary>False when the demuxer has no read_seek, so that a failed seek does not drop the packets read for the stream analysis.</summary>
    private protected virtual bool HasSeek => true;
    /// <summary>AVFormatContext.io_repositioned: the position changes without the demuxer.</summary>
    private protected virtual void Repositioned() { }
    /// <summary>read_seek2: seeks to ts within [min, max], in the time base of the stream, or in AV_TIME_BASE units for stream -1.</summary>
    protected virtual bool Seek2(int streamIndex, long min, long ts, long max, SeekFlags flags) => false;

    /// <summary>ff_rescale_interval.</summary>
    protected static void RescaleInterval(Rational from, Rational to, ref long min, ref long ts, ref long max)
    {
        ts = MathUtil.RescaleQ(ts, from, to);
        min = MathUtil.RescaleQRnd(min, from, to, Rounding.Up | Rounding.PassMinMax);
        max = MathUtil.RescaleQRnd(max, from, to, Rounding.Down | Rounding.PassMinMax);
        ts = Math.Max(Math.Min(ts, max), min); // rounding to the nearest can take the target out of the interval
    }

    /// <summary>True when <see cref="ReadTimestamp"/> is implemented (enables the binary search seek).</summary>
    protected virtual bool HasReadTimestamp => false;
    /// <summary>read_timestamp: finds the next timestamp of the stream at or after pos (before limit), updating pos; NoPts if none.</summary>
    protected virtual long ReadTimestamp(int streamIndex, ref long pos, long limit) => FFConst.NoPts;

    // seek_has_preroll_flag, seek_ts, seek_min_ts, seek_time_base: what the application asked for while a pre-roll seek is in progress
    private protected bool SeekHasPreroll;
    private protected long SeekTs, SeekMinTs;
    private protected Rational SeekTimeBase = new(0, 1);

    private void FlushPacketQueues()
    {
        ParseQueue.Clear();
        PacketBuffer.Clear();
        RawQueue.Clear();
        _rawQueueBytes = 0;
    }

    /// <summary>ff_read_frame_flush: drops buffered packets and parser state.</summary>
    protected internal void FlushReader()
    {
        FlushPacketQueues();
        foreach (var st in Streams) FlushStream(st);
    }

    private protected static void FlushStream(MediaStream st)
    {
        var sti = st.State;
        sti.CloseParser();
        sti.ParsePkt.Unref();
        sti.LastIpPts = sti.LastDtsForOrderCheck = FFConst.NoPts;
        sti.CurDts = sti.FirstDts == FFConst.NoPts ? RelativeTsBase : FFConst.NoPts;
        sti.ProbePackets = 2500;
        Array.Fill(sti.PtsBuffer, FFConst.NoPts);
        sti.SkipSamples = 0;
        sti.SeekDiscard = false;
    }

    /// <summary>avpriv_update_cur_dts.</summary>
    protected void UpdateCurDts(MediaStream reference, long ts)
    {
        foreach (var st in Streams)
            st.State.CurDts = MathUtil.Rescale(ts, st.TimeBase.Den * (long)reference.TimeBase.Num, st.TimeBase.Num * (long)reference.TimeBase.Den);
    }

    /// <summary>av_find_default_stream_index.</summary>
    protected int FindDefaultStreamIndex()
    {
        int best = 0, bestScore = int.MinValue;
        if (Streams.Count == 0) return -1;
        foreach (var st in Streams)
        {
            int score = 0;
            if (st.Par.CodecType == MediaType.Video)
            {
                if ((st.Disposition & Disposition.AttachedPic) != 0) score -= 400;
                if (st.Par.Width != 0 && st.Par.Height != 0) score += 50;
                score += 25;
            }
            if (st.Par.CodecType == MediaType.Audio && st.Par.SampleRate != 0) score += 50;
            if (st.State.CodecInfoNbFrames != 0) score += 12;
            if (!st.Discard) score += 200;
            if (score > bestScore) (best, bestScore) = (st.Index, score);
        }
        return best;
    }

    private long ReadWrappedTimestamp(int stream, ref long pos, long limit)
    {
        long ts = ReadTimestamp(stream, ref pos, limit);
        return stream >= 0 ? WrapTimestamp(Streams[stream], ts) : ts;
    }

    /// <summary>ff_seek_frame_binary.</summary>
    protected bool SeekBinary(int stream, long target, SeekFlags flags)
    {
        if (stream < 0) return false;
        long posMin = 0, posMax = 0, posLimit = -1, tsMin = FFConst.NoPts, tsMax = FFConst.NoPts;
        var st = Streams[stream];
        var ix = st.State.Index;
        if (ix.Count > 0)
        {
            ref var e = ref ix[Math.Max(ix.Search(target, flags | SeekFlags.Backward), 0)];
            if (e.Timestamp <= target || e.Pos == e.MinDistance) (posMin, tsMin) = (e.Pos, e.Timestamp);
            int i = ix.Search(target, flags & ~SeekFlags.Backward);
            if (i >= 0)
            {
                e = ref ix[i];
                (posMax, tsMax, posLimit) = (e.Pos, e.Timestamp, e.Pos - e.MinDistance);
            }
        }
        long pos = GenSearch(stream, target, posMin, posMax, posLimit, tsMin, tsMax, flags, out long ts);
        if (pos < 0) return false;
        IO.Seek(pos);
        FlushReader();
        UpdateCurDts(st, ts);
        return true;
    }

    /// <summary>ff_find_last_ts.</summary>
    protected bool FindLastTimestamp(int stream, out long ts, out long pos)
    {
        long step = 1024, size = IO.Length, limit;
        pos = size - 1;
        do
        {
            limit = pos;
            pos = Math.Max(0, pos - step);
            ts = ReadWrappedTimestamp(stream, ref pos, limit);
            step += step;
        }
        while (ts == FFConst.NoPts && 2 * limit > step);
        if (ts == FFConst.NoPts) return false;
        while (true)
        {
            long p = pos + 1, t = ReadWrappedTimestamp(stream, ref p, long.MaxValue);
            if (t == FFConst.NoPts || p <= pos) break;
            (ts, pos) = (t, p);
            if (p >= size) break;
        }
        return true;
    }

    /// <summary>ff_gen_search; -1 on failure.</summary>
    protected long GenSearch(int stream, long target, long posMin, long posMax, long posLimit, long tsMin, long tsMax, SeekFlags flags, out long tsRet)
    {
        tsRet = FFConst.NoPts;
        if (tsMin == FFConst.NoPts)
        {
            posMin = DataOffset;
            tsMin = ReadWrappedTimestamp(stream, ref posMin, long.MaxValue);
            if (tsMin == FFConst.NoPts) return -1;
        }
        if (tsMin >= target) { tsRet = tsMin; return posMin; }
        if (tsMax == FFConst.NoPts)
        {
            if (!FindLastTimestamp(stream, out tsMax, out posMax)) return -1;
            posLimit = posMax;
        }
        if (tsMax <= target) { tsRet = tsMax; return posMax; }
        int noChange = 0;
        while (posMin < posLimit)
        {
            long pos = noChange switch
            {
                0 => MathUtil.Rescale(target - tsMin, posMax - posMin, tsMax - tsMin) + posMin - (posMax - posLimit),
                1 => (posMin + posLimit) >> 1,
                _ => posMin,
            };
            if (pos <= posMin) pos = posMin + 1;
            else if (pos > posLimit) pos = posLimit;
            long start = pos;
            long ts = ReadWrappedTimestamp(stream, ref pos, long.MaxValue);
            noChange = pos == posMax ? noChange + 1 : 0;
            if (ts == FFConst.NoPts) return -1;
            if (target <= ts) (posLimit, posMax, tsMax) = (start - 1, pos, ts);
            if (target >= ts) (posMin, tsMin) = (pos, ts);
        }
        bool back = (flags & SeekFlags.Backward) != 0;
        tsRet = back ? tsMin : tsMax;
        return back ? posMin : posMax;
    }

    /// <summary>A read error ends the search for a position like the end of the file.</summary>
    private bool ReadOn(Packet pkt)
    {
        try { return ReadFrame(pkt); }
        catch (SharpFFException e)
        {
            Log.Verbose($"reading ahead stopped: {e.Message}");
            pkt.Unref();
            return false;
        }
    }

    private bool SeekGeneric(int stream, long ts, SeekFlags flags)
    {
        var st = Streams[stream];
        var ix = st.State.Index;
        int index = ix.Search(ts, flags);
        if (index < 0 && ix.Count > 0 && ts < ix[0].Timestamp) return false;
        if (index < 0 || index == ix.Count - 1)
        {
            if (ix.Count > 0)
            {
                if (!IO.TrySkip(ix[ix.Count - 1].Pos - IO.Position)) return false;
                UpdateCurDts(st, ix[ix.Count - 1].Timestamp);
            }
            else IO.Seek(DataOffset);
            int nonKey = 0;
            using var pkt = new Packet();
            while (ReadOn(pkt))
            {
                if (pkt.StreamIndex == stream && pkt.Dts > ts && (pkt.IsKey || nonKey++ > 1000 && st.Par.CodecId != CodecId.Cdgraphics)) break;
                pkt.Unref();
            }
            index = ix.Search(ts, flags);
        }
        if (index < 0) return false;
        FlushReader();
        if (Seek(stream, ts, flags)) return true;
        if (!IO.TrySkip(ix[index].Pos - IO.Position)) return false;
        UpdateCurDts(st, ix[index].Timestamp);
        return true;
    }

    private bool SeekInternal(int stream, long ts, SeekFlags flags)
    {
        if ((flags & SeekFlags.Byte) != 0)
        {
            if ((Flags & DemuxerFlags.NoByteSeek) != 0) return false;
            FlushReader();
            IO.Seek(Math.Max(DataOffset, Math.Min(ts, IO.Length - 1)));
            return true;
        }
        if (stream < 0)
        {
            stream = FindDefaultStreamIndex();
            if (stream < 0) return false;
            ts = MathUtil.Rescale(ts, Streams[stream].TimeBase.Den, AvTimeBase * Streams[stream].TimeBase.Num);
        }
        if (HasSeek)
        {
            FlushReader();
            if (Seek(stream, ts, flags)) return true;
        }
        Repositioned();
        if (HasReadTimestamp && (Flags & DemuxerFlags.NoBinSearch) == 0)
        {
            FlushReader();
            return SeekBinary(stream, ts, flags);
        }
        if ((Flags & DemuxerFlags.NoGenSearch) != 0) return false;
        FlushReader();
        return SeekGeneric(stream, ts, flags);
    }

    private long PrerollTarget(int stream, long min, long ts)
    {
        var unit = stream >= 0 ? Streams[stream].TimeBase : Rational.TimeBaseQ;
        long preroll = 0, start = stream >= 0 ? Streams[stream].StartTime : StartTime;
        foreach (var st in Streams)
            if (!st.Discard && st.Par is { CodecType: MediaType.Audio, SeekPreroll: > 0, SampleRate: > 0 } p)
                preroll = Math.Max(preroll, MathUtil.RescaleQRnd(p.SeekPreroll, new(1, p.SampleRate), unit, Rounding.Up));
        long target = Math.Max(SatSub(ts, preroll), min);
        return start != FFConst.NoPts ? Math.Max(target, Math.Min(start, ts)) : target;
    }

    private void RequestSeekDiscard(int stream, long ts, SeekFlags flags)
    {
        var tb = stream >= 0 ? Streams[stream].TimeBase : Rational.TimeBaseQ;
        foreach (var st in Streams)
        {
            var sti = st.State;
            sti.SeekDiscard = true;
            sti.SeekPreroll = (flags & SeekFlags.Preroll) != 0;
            sti.SeekToStart = (flags & (SeekFlags.Byte | SeekFlags.Frame)) == 0 && st.StartTime != FFConst.NoPts &&
                MathUtil.CompareTs(ts, tb, st.StartTime, st.TimeBase) <= 0;
        }
    }

    /// <summary>-seek_flags and -seek2any: flags added to every seek.</summary>
    private SeekFlags SeekOption =>
        (SeekFlags)Options.Flags("seek_flags", 0, ("any", (int)SeekFlags.Any), ("preroll", (int)SeekFlags.Preroll)) & (SeekFlags.Any | SeekFlags.Preroll) | (Options.Bool("seek2any") ? SeekFlags.Any : 0);

    /// <summary>av_seek_frame: stream -1 means the default stream with ts in AV_TIME_BASE units.</summary>
    public bool SeekFrame(int stream, long ts, SeekFlags flags)
    {
        if (stream < -1 || stream >= Streams.Count) return false;
        if (HasSeek2)
        {
            long lo = long.MinValue, hi = long.MaxValue;
            if ((flags & SeekFlags.Backward) != 0) hi = ts;
            else if (((flags | SeekOption) & SeekFlags.Preroll) != 0 && (flags & (SeekFlags.Byte | SeekFlags.Frame)) == 0) lo = PrerollTarget(stream, long.MinValue, ts);
            else lo = ts;
            return SeekFile(stream, lo, ts, hi, flags & ~SeekFlags.Backward);
        }
        bool preroll = (flags & SeekFlags.Preroll) != 0, saved = SeekHasPreroll;
        var (savedTs, savedMin, savedTb) = (SeekTs, SeekMinTs, SeekTimeBase);
        long target = ts;
        if (!SeekHasPreroll) (SeekTs, SeekTimeBase) = (ts, stream < 0 ? Rational.TimeBaseQ : Streams[stream].TimeBase);
        flags &= ~SeekFlags.Preroll;
        if (preroll && (flags & (SeekFlags.Byte | SeekFlags.Frame)) == 0)
        {
            target = PrerollTarget(stream, long.MinValue, ts);
            if (!SeekHasPreroll) (SeekHasPreroll, SeekMinTs) = (true, long.MinValue);
        }
        bool ok = SeekInternal(stream, target, flags);
        if (!ok && target != ts) ok = SeekInternal(stream, target = ts, flags);
        (SeekHasPreroll, SeekTs, SeekMinTs, SeekTimeBase) = (saved, savedTs, savedMin, savedTb);
        if (ok && preroll) RequestSeekDiscard(stream, target, flags | SeekFlags.Preroll);
        if (ok) QueueAttachedPictures();
        return ok;
    }

    private bool SeekFileInternal(int stream, long min, long ts, long max, SeekFlags flags)
    {
        if (HasSeek2)
        {
            FlushReader();
            if (stream == -1 && Streams.Count == 1 && (flags & SeekFlags.Byte) == 0)
            {
                RescaleInterval(Rational.TimeBaseQ, Streams[0].TimeBase, ref min, ref ts, ref max);
                stream = 0;
            }
            if (!Seek2(stream, min, ts, max, flags)) return false;
            QueueAttachedPictures();
            return true;
        }
        var dir = unchecked((ulong)ts - (ulong)min > (ulong)max - (ulong)ts) ? SeekFlags.Backward : 0;
        bool ok = SeekFrame(stream, ts, flags | dir);
        if (!ok && ts != min && max != ts)
        {
            ok = SeekFrame(stream, dir != 0 ? max : min, flags | dir);
            if (ok) ok = SeekFrame(stream, ts, flags | (dir ^ SeekFlags.Backward));
        }
        return ok;
    }

    /// <summary>avformat_seek_file: seeks to the keyframe closest to ts within [min, max].</summary>
    public bool SeekFile(int stream, long min, long ts, long max, SeekFlags flags)
    {
        if (min > ts || max < ts || stream < -1 || stream >= Streams.Count) return false;
        flags = (flags | SeekOption) & ~SeekFlags.Backward;
        var preroll = flags & SeekFlags.Preroll;
        flags &= ~SeekFlags.Preroll;
        long target = ts, targetMax = max;
        if (preroll != 0 && (flags & (SeekFlags.Byte | SeekFlags.Frame)) == 0)
        {
            target = PrerollTarget(stream, min, ts);
            if (max != long.MaxValue) targetMax = SatSub(max, SatSub(ts, target));
            (SeekHasPreroll, SeekTs, SeekMinTs, SeekTimeBase) = (true, ts, min, stream < 0 ? Rational.TimeBaseQ : Streams[stream].TimeBase);
        }
        bool ok = SeekFileInternal(stream, min, target, targetMax, flags);
        if (!ok && target != ts) ok = SeekFileInternal(stream, min, target = ts, max, flags);
        SeekHasPreroll = false;
        if (ok) RequestSeekDiscard(stream, target, flags | preroll);
        return ok;
    }
}
