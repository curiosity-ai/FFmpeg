// Port of the packet part of libavformat/mux.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Util;

namespace SharpFF.Format.Mux;

/// <summary>av_write_frame and av_interleaved_write_frame: bitstream filters, missing durations and timestamps, interleaving, negative timestamps.</summary>
public sealed class PacketWriter : IDisposable
{
    private static readonly Rational s_us = new(1, 1_000_000);

    private readonly Muxer _mux;
    private readonly State[] _st;
    private readonly Stack<Packet> _free = new();
    private readonly Packet _local = new();
    private readonly int _interleaved;
    private bool _offsetKnown;

    private sealed class State(MediaStream stream)
    {
        public readonly MediaStream Stream = stream;
        public readonly bool IntraOnly = CodecDescriptors.TryGet(stream.Par.CodecId) is { } d && (d.Type is not (MediaType.Video or MediaType.Audio) || (d.Props & CodecProps.IntraOnly) != 0);
        public readonly Queue<Packet> Queue = new();
        public long LastQueued, Offset;
        /// <summary>-output_ts_offset in the time base of the stream.</summary>
        public long Shift;
        public PacketFilter? Filter;
        public bool Checked;
        public long[]? PtsBuffer;
        /// <summary>The timestamp of a packet without one, with a numerator in units of 1 / FracDen: priv_pts.</summary>
        public long Next, Frac, FracDen;
        /// <summary>cur_dts.</summary>
        public long Last;
    }

    /// <param name="mux">Its header is written.</param>
    /// <param name="shift">-output_ts_offset in microseconds.</param>
    /// <param name="filters">False when an outer muxer runs the bitstream filters, like -fflags -autobsf.</param>
    public PacketWriter(Muxer mux, long shift = 0, bool filters = true)
    {
        _mux = mux;
        filters &= (mux.FormatFlags & FormatFlags.AutoBsf) != 0;
        _st = [.. mux.Streams.Select(static s => new State(s))];
        foreach (var s in _st)
        {
            (s.Checked, s.Shift) = (!filters, MathUtil.RescaleQ(shift, s_us, s.Stream.TimeBase));
            var (st, tb) = (s.Stream, s.Stream.TimeBase);
            s.FracDen = st.Par.CodecType switch { MediaType.Audio => (long)tb.Num * st.Par.SampleRate, MediaType.Video => (long)tb.Num * tb.Den, _ => 0 };
            s.Frac = s.FracDen >> 1;
        }
        _interleaved = mux.Streams.Count(static s => s.Par.CodecType != MediaType.Attachment && s.Par.CodecId != CodecId.Smpte_2038);
        _offsetKnown = mux.AvoidNegativeTs == 0 || mux.AvoidNegativeTs < 0 && mux.TsNegative;
        mux.PeekQueued = i => !_st[i].Queue.TryPeek(out var p) ? null
            : (p.Pts == FFConst.NoPts ? p.Pts : p.Pts + _st[i].Offset + _st[i].Shift, p.Dts == FFConst.NoPts ? p.Dts : p.Dts + _st[i].Offset + _st[i].Shift, p.Flags);
    }

    /// <summary>ff_get_muxer_ts_offset.</summary>
    internal long TsOffset(int stream) => _st[stream].Offset + _st[stream].Shift;

    /// <summary>av_interleaved_write_frame. Takes the content of the packet; its StreamIndex is the output stream.</summary>
    public void WriteInterleaved(Packet p) => Write(p, true);
    /// <summary>av_write_frame. Takes the content of the packet.</summary>
    public void Write(Packet p) => Write(p, false);

    /// <summary>ff_write_chained: another reference of the packet of an outer muxer.</summary>
    public void WriteChained(int stream, Packet p, Rational timeBase, bool interleave)
    {
        _local.Unref();
        _local.Ref(p);
        _local.StreamIndex = stream;
        var tb = _st[stream].Stream.TimeBase;
        if (timeBase != tb) _local.RescaleTs(timeBase, tb);
        _local.TimeBase = tb;
        Write(_local, interleave);
        _local.Unref();
    }

    private void Write(Packet p, bool interleave)
    {
        var s = _st[p.StreamIndex];
        if (s.IntraOnly) p.Flags |= PacketFlags.Key;
        if (!s.Checked && s.Filter is null)
        {
            s.Filter = _mux.CheckBitstream(s.Stream, p, out s.Checked);
        }
        if (s.Filter is null)
        {
            Common(s, p, interleave);
            return;
        }
        bool more = Apply(s.Filter, p, false);
        while (more)
        {
            (p.StreamIndex, p.TimeBase) = (s.Stream.Index, s.Stream.TimeBase);
            Common(s, p, interleave);
            more = Apply(s.Filter, p, true);
        }
    }

    /// <summary>A packet that the filter does not understand is lost, as in write_packets_from_bsfs.</summary>
    private static bool Apply(PacketFilter f, Packet p, bool next)
    {
        try { return next ? f.Next(p) : f.Filter(p); }
        catch (SharpFFException e)
        {
            Log.Error($"Error applying bitstream filters to an output packet: {e.Message}");
            p.Unref();
            return false;
        }
    }

    private void Common(State s, Packet p, bool interleave)
    {
        GuessDuration(s.Stream, p);
        if (!ComputeDts(s, p, out string error) && !_mux.NoTimestamps) throw SharpFFException.InvalidArgument(error);
        if (!interleave)
        {
            Send(s, p);
            return;
        }
        if (p.Dts == FFConst.NoPts && !_mux.NoTimestamps) throw SharpFFException.InvalidArgument($"A packet of stream {p.StreamIndex} has no decoding time");
        if (_mux.Interleaver is { } own)
        {
            own.Add(p);
            while (own.TryGet(p, false)) Send(_st[p.StreamIndex], p);
            return;
        }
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

    /// <summary>What av_write_trailer does before the trailer. An error of one stream is reported when the others are done.</summary>
    public void Flush()
    {
        SharpFFException? error = null;
        using (var p = new Packet())
            foreach (var s in _st)
                try
                {
                    while (s.Filter?.Flush(p) == true)
                    {
                        (p.StreamIndex, p.TimeBase) = (s.Stream.Index, s.Stream.TimeBase);
                        Common(s, p, true);
                    }
                }
                catch (SharpFFException e)
                {
                    error ??= e;
                    p.Unref();
                }
        if (_mux.Interleaver is { } own)
        {
            using var p = new Packet();
            while (own.TryGet(p, true)) Send(_st[p.StreamIndex], p);
        }
        while (Array.Exists(_st, static s => s.Queue.Count > 0)) WriteFirst();
        if (error is not null) throw error;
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

    /// <summary>compute_muxer_pkt_fields. False with a message when the decoding time does not increase or is behind the presentation time.</summary>
    private bool ComputeDts(State s, Packet p, out string error)
    {
        error = "";
        int delay = s.Stream.Par.VideoDelay;
        if (p.Pts == FFConst.NoPts && p.Dts != FFConst.NoPts && delay == 0) p.Pts = p.Dts;
        if (p.Pts is 0 or FFConst.NoPts && p.Dts == FFConst.NoPts && delay == 0) p.Dts = p.Pts = s.Next;
        if (p.Pts != FFConst.NoPts && p.Dts == FFConst.NoPts && delay <= 16)
        {
            if (s.PtsBuffer is null) Array.Fill(s.PtsBuffer = new long[17], FFConst.NoPts);
            var b = s.PtsBuffer;
            b[0] = p.Pts;
            for (int i = 1; i <= delay && b[i] == FFConst.NoPts; i++) b[i] = p.Pts + (i - delay - 1) * p.Duration;
            for (int i = 0; i < delay && b[i] > b[i + 1]; i++) (b[i], b[i + 1]) = (b[i + 1], b[i]);
            p.Dts = b[0];
        }
        bool mayRepeat = _mux.TsNonStrict || s.Stream.Par.CodecType is MediaType.Subtitle or MediaType.Data;
        if (s.Last is not (0 or FFConst.NoPts) && (s.Last > p.Dts || s.Last == p.Dts && !mayRepeat))
        {
            error = $"Application provided invalid, non monotonically increasing dts to muxer in stream {p.StreamIndex}: {s.Last} >= {p.Dts}";
            return false;
        }
        if (p.Dts != FFConst.NoPts && p.Pts != FFConst.NoPts && p.Pts < p.Dts)
        {
            error = $"pts ({p.Pts}) < dts ({p.Dts}) in stream {p.StreamIndex}";
            return false;
        }
        s.Last = s.Next = p.Dts;
        if (s.FracDen <= 0) return true;
        long add;
        if (s.Stream.Par.CodecType == MediaType.Video) add = (long)s.Stream.TimeBase.Den * s.Stream.TimeBase.Num;
        else
        {
            int n = AudioUtil.FrameDuration(s.Stream.Par, p.Size);
            // the first packets of an encoder may be empty
            if (n < 0 || p.Size == 0 && s.Frac == s.FracDen >> 1 && s.Next == 0) return true;
            add = (long)s.Stream.TimeBase.Den * n;
        }
        s.Next += Math.DivRem(s.Frac + add, s.FracDen, out s.Frac);
        return true;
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
        _mux.FlushIfNeeded();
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
        int waiting = 0, others = 0;
        foreach (var s in _st)
            if (s.Queue.Count > 0) waiting++;
            else if (s.Stream.Par.CodecType != MediaType.Attachment && s.Stream.Par.CodecId is not (CodecId.Vp8 or CodecId.Vp9 or CodecId.Smpte_2038)) others++;
        if (waiting == _interleaved) return waiting > 0;
        int first = FindFirst();
        if (first < 0 || _interleaved != waiting + others || _st[first].Queue.Peek() is not { Dts: not FFConst.NoPts } top) return false;
        long start = MathUtil.RescaleQ(top.Dts, top.TimeBase, s_us), delta = long.MinValue;
        foreach (var s in _st)
            if (s.Queue.Count > 0 && s.Stream.Par.CodecType != MediaType.Subtitle)
                delta = Math.Max(delta, MathUtil.RescaleQ(s.LastQueued, s.Stream.TimeBase, s_us) - start);
        return _mux.MaxInterleaveDelta > 0 && delta > _mux.MaxInterleaveDelta;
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
        _local.Dispose();
    }
}
