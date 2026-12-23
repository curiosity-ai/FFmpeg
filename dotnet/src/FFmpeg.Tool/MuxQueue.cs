// Port of mux_fixup_ts (fftools/ffmpeg_mux.c) and ff_interleave_packet_per_dts (libavformat/mux.c) (LGPL-2.1-or-later).
using FFmpeg.Codec;
using FFmpeg.Codec.Pcm;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tool;

/// <summary>Makes timestamps monotonic and writes the packets of all streams in decoding order.</summary>
internal sealed class MuxQueue : IDisposable
{
    private const long MaxInterleaveDelta = 10_000_000;
    private static readonly Rational s_us = new(1, 1_000_000);

    private readonly Muxer _mux;
    private readonly State[] _st;
    private readonly Stack<Packet> _free = new();
    private readonly int _interleaved;
    private bool _offsetKnown;

    private sealed class State(MediaStream stream, bool copied)
    {
        public readonly MediaStream Stream = stream;
        /// <summary>Stream copied audio: rescaled without accumulating the error of a coarse input time base.</summary>
        public readonly bool CopiedAudio = copied && stream.Par.CodecType == MediaType.Audio && stream.Par.SampleRate > 0;
        public readonly bool IntraOnly = CodecDescriptors.TryGet(stream.Par.CodecId) is { } d && (d.Type is not (MediaType.Video or MediaType.Audio) || (d.Props & CodecProps.IntraOnly) != 0);
        public readonly Queue<Packet> Queue = new();
        public long LastQueued, LastMuxDts = FFConst.NoPts, RescaleLast = FFConst.NoPts, Offset;
        /// <summary>-output_ts_offset in the time base of the stream.</summary>
        public long Shift;
        public PacketFilter? Filter;
        public bool Checked;
        public long[]? PtsBuffer;
    }

    /// <param name="mux">Its header is written.</param>
    /// <param name="copied">Whether the output stream is a stream copy.</param>
    /// <param name="shift">-output_ts_offset in microseconds.</param>
    public MuxQueue(Muxer mux, Func<MediaStream, bool> copied, long shift = 0)
    {
        _mux = mux;
        _st = [.. mux.Streams.Select(s => new State(s, copied(s)))];
        foreach (var s in _st) s.Shift = MathUtil.RescaleQ(shift, s_us, s.Stream.TimeBase);
        _interleaved = mux.Streams.Count(static s => s.Par.CodecType != MediaType.Attachment && s.Par.CodecId != CodecId.Smpte_2038);
        _offsetKnown = mux.AvoidNegativeTs == 0 || mux.AvoidNegativeTs < 0 && mux.TsNegative;
        mux.PeekQueued = i => !_st[i].Queue.TryPeek(out var p) ? null
            : (p.Pts == FFConst.NoPts ? p.Pts : p.Pts + _st[i].Offset + _st[i].Shift, p.Dts == FFConst.NoPts ? p.Dts : p.Dts + _st[i].Offset + _st[i].Shift, p.Flags);
    }

    /// <summary>av_interleaved_write_frame. Takes the content of the packet; its StreamIndex is the output stream.</summary>
    public void Write(Packet p)
    {
        var s = _st[p.StreamIndex];
        FixTimestamps(s, p);
        if (s.IntraOnly) p.Flags |= PacketFlags.Key;
        if (!s.Checked && s.Filter is null)
        {
            s.Filter = _mux.CheckBitstream(s.Stream, p, out s.Checked);
            if (s.Filter?.OutputParameters is { } par) s.Stream.Par.ExtraData = par.ExtraData;
        }
        if (s.Filter is null)
        {
            Interleave(s, p);
            return;
        }
        bool more = Apply(s.Filter, p, false);
        while (more)
        {
            (p.StreamIndex, p.TimeBase) = (s.Stream.Index, s.Stream.TimeBase);
            Interleave(s, p);
            more = Apply(s.Filter, p, true);
        }
    }

    /// <summary>A packet that the filter does not understand is lost, as in write_packets_from_bsfs.</summary>
    private static bool Apply(PacketFilter f, Packet p, bool next)
    {
        try { return next ? f.Next(p) : f.Filter(p); }
        catch (FFmpegException e)
        {
            Log.Error($"Error applying bitstream filters to an output packet: {e.Message}");
            p.Unref();
            return false;
        }
    }

    private void Interleave(State s, Packet p)
    {
        GuessDuration(s.Stream, p);
        ComputeDts(s, p);
        if (_interleaved <= 1)
        {
            Send(s, p);
            return;
        }
        var q = _free.TryPop(out var f) ? f : new Packet();
        q.MoveFrom(p);
        s.LastQueued = q.Dts;
        s.Queue.Enqueue(q);
        while (CanWrite()) WriteFirst();
    }

    public void Flush()
    {
        using (var p = new Packet())
            foreach (var s in _st)
                while (s.Filter?.Flush(p) == true)
                {
                    (p.StreamIndex, p.TimeBase) = (s.Stream.Index, s.Stream.TimeBase);
                    Interleave(s, p);
                }
        while (Array.Exists(_st, static s => s.Queue.Count > 0)) WriteFirst();
    }

    /// <summary>mux_fixup_ts.</summary>
    private void FixTimestamps(State s, Packet p)
    {
        var st = s.Stream;
        if (p.TimeBase.Num == 0) p.TimeBase = st.TimeBase;
        if (s.CopiedAudio && p.Dts != FFConst.NoPts)
        {
            int duration = AudioUtil.FrameDuration(st.Par, p.Size);
            if (duration == 0) duration = st.Par.FrameSize;
            p.Dts = p.Pts = MathUtil.RescaleDelta(p.TimeBase, p.Dts, new(1, st.Par.SampleRate), duration, ref s.RescaleLast, st.TimeBase);
            p.Duration = MathUtil.RescaleQ(p.Duration, p.TimeBase, st.TimeBase);
        }
        else if (p.TimeBase != st.TimeBase) p.RescaleTs(p.TimeBase, st.TimeBase);
        p.TimeBase = st.TimeBase;
        ref long last = ref s.LastMuxDts;
        if (p.Dts != FFConst.NoPts && p.Pts != FFConst.NoPts && p.Dts > p.Pts)
        {
            Log.Warn($"Invalid DTS: {p.Dts} PTS: {p.Pts}, replacing by guess");
            long lo = p.Pts - 1, hi = p.Dts - 1;
            p.Pts = p.Dts = (last > hi ? hi : last < lo ? lo : last) + 1;
        }
        if (st.Par.CodecType is MediaType.Audio or MediaType.Video or MediaType.Subtitle && p.Dts != FFConst.NoPts && last != FFConst.NoPts)
        {
            long max = last + (_mux.TsNonStrict ? 0 : 1);
            if (p.Dts < max)
            {
                if (max - p.Dts > 2 || st.Par.CodecType == MediaType.Video) Log.Warn($"Non-monotonic DTS; previous: {last}, current: {p.Dts}; changing to {max}");
                if (p.Pts >= p.Dts) p.Pts = Math.Max(p.Pts, max);
                p.Dts = max;
            }
        }
        last = p.Dts;
    }

    private static void GuessDuration(MediaStream st, Packet p)
    {
        if (p.Duration < 0 && st.Par.CodecType != MediaType.Subtitle) p.Duration = 0;
        if (p.Duration != 0) return;
        if (st.Par.CodecType == MediaType.Video)
        {
            if (st.AvgFrameRate is { Num: > 0, Den: > 0 }) p.Duration = MathUtil.RescaleQ(1, st.AvgFrameRate.Invert(), st.TimeBase);
            else if (st.TimeBase.Num * 1000L > st.TimeBase.Den) p.Duration = 1;
        }
        else if (st.Par.CodecType == MediaType.Audio && st.Par.SampleRate > 0 && AudioUtil.FrameDuration(st.Par, p.Size) is not 0 and var n)
            p.Duration = MathUtil.RescaleQ(n, new(1, st.Par.SampleRate), st.TimeBase);
    }

    /// <summary>compute_muxer_pkt_fields.</summary>
    private static void ComputeDts(State s, Packet p)
    {
        int delay = s.Stream.Par.VideoDelay;
        if (p.Pts == FFConst.NoPts && p.Dts != FFConst.NoPts && delay == 0) p.Pts = p.Dts;
        if (p.Pts != FFConst.NoPts && p.Dts == FFConst.NoPts && delay <= 16)
        {
            if (s.PtsBuffer is null) Array.Fill(s.PtsBuffer = new long[17], FFConst.NoPts);
            var b = s.PtsBuffer;
            b[0] = p.Pts;
            for (int i = 1; i <= delay && b[i] == FFConst.NoPts; i++) b[i] = p.Pts + (i - delay - 1) * p.Duration;
            for (int i = 0; i < delay && b[i] > b[i + 1]; i++) (b[i], b[i + 1]) = (b[i + 1], b[i]);
            p.Dts = b[0];
        }
    }

    /// <summary>handle_avoid_negative_ts, then the muxer.</summary>
    private void Send(State s, Packet p)
    {
        if (s.Shift != 0)
        {
            if (p.Dts != FFConst.NoPts) p.Dts += s.Shift;
            if (p.Pts != FFConst.NoPts) p.Pts += s.Shift;
        }
        long ts = _mux.AvoidNegativeTsUsePts ? p.Pts : p.Dts;
        if (!_offsetKnown && ts != FFConst.NoPts)
        {
            _offsetKnown = true;
            ts -= s.Stream.LowestTsAllowed;
            var tb = s.Stream.TimeBase;
            foreach (var o in _st)
                foreach (var q in o.Queue)
                {
                    long t = _mux.AvoidNegativeTsUsePts ? q.Pts : q.Dts;
                    if (t == FFConst.NoPts) continue;
                    t += o.Shift - o.Stream.LowestTsAllowed;
                    if (MathUtil.CompareTs(t, o.Stream.TimeBase, ts, tb) < 0) (ts, tb) = (t, o.Stream.TimeBase);
                }
            if (ts < 0 || ts > 0 && _mux.AvoidNegativeTs == 2)
                foreach (var o in _st) o.Offset = MathUtil.RescaleQRnd(-ts, tb, o.Stream.TimeBase, Rounding.Up);
        }
        if (s.Offset != 0)
        {
            if (p.Dts != FFConst.NoPts) p.Dts += s.Offset;
            if (p.Pts != FFConst.NoPts) p.Pts += s.Offset;
        }
        _mux.WritePacket(p);
    }

    private int FindFirst()
    {
        int best = -1;
        for (int i = 0; i < _st.Length; i++)
            if (_st[i].Queue.TryPeek(out var p) && (best < 0 || _st[best].Queue.Peek() is var b && MathUtil.CompareTs(p.Dts, p.TimeBase, b.Dts, b.TimeBase) < 0)) best = i;
        return best;
    }

    private bool CanWrite()
    {
        bool allowDelta = true;
        int waiting = 0;
        foreach (var s in _st)
        {
            if (s.Queue.Count > 0) waiting++;
            else allowDelta &= s.Stream.Par.CodecType == MediaType.Attachment || s.Stream.Par.CodecId is not (CodecId.Vp8 or CodecId.Vp9 or CodecId.Smpte_2038);
        }
        if (waiting == _interleaved) return true;
        int first = FindFirst();
        if (first < 0 || !allowDelta || _st[first].Queue.Peek() is not { Dts: not FFConst.NoPts } top) return false;
        long start = MathUtil.RescaleQ(top.Dts, top.TimeBase, s_us), delta = long.MinValue;
        foreach (var s in _st)
            if (s.Queue.Count > 0 && s.Stream.Par.CodecType != MediaType.Subtitle)
                delta = Math.Max(delta, MathUtil.RescaleQ(s.LastQueued, s.Stream.TimeBase, s_us) - start);
        return delta > MaxInterleaveDelta;
    }

    private void WriteFirst()
    {
        var s = _st[FindFirst()];
        var p = s.Queue.Dequeue();
        Send(s, p);
        p.Unref();
        _free.Push(p);
    }

    public void Dispose()
    {
        foreach (var s in _st)
        {
            while (s.Queue.TryDequeue(out var p)) p.Dispose();
            s.Filter?.Dispose();
        }
    }
}
