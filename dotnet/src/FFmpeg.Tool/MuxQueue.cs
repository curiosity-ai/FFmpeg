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
    private readonly Queue<Packet>[] _queues;
    private readonly long[] _lastQueued, _lastMuxDts;
    private readonly Stack<Packet> _free = new();
    private long[]? _offsets;
    private bool _offsetKnown;

    public MuxQueue(Muxer mux)
    {
        _mux = mux;
        int n = mux.Streams.Count;
        (_queues, _lastQueued, _lastMuxDts) = (new Queue<Packet>[n], new long[n], new long[n]);
        for (int i = 0; i < n; i++) _queues[i] = new();
        Array.Fill(_lastMuxDts, FFConst.NoPts);
    }

    /// <summary>Takes the content of the packet; its StreamIndex is the output stream.</summary>
    public void Write(Packet p)
    {
        FixTimestamps(p);
        GuessDuration(p);
        if (_queues.Length == 1)
        {
            Send(p);
            return;
        }
        var q = _free.TryPop(out var f) ? f : new Packet();
        q.MoveFrom(p);
        _lastQueued[q.StreamIndex] = q.Dts;
        _queues[q.StreamIndex].Enqueue(q);
        while (CanWrite()) WriteFirst();
    }

    public void Flush()
    {
        while (Array.Exists(_queues, static q => q.Count > 0)) WriteFirst();
    }

    private void FixTimestamps(Packet p)
    {
        var st = _mux.Streams[p.StreamIndex];
        ref long last = ref _lastMuxDts[p.StreamIndex];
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
                Log.Warn($"Non-monotonic DTS; previous: {last}, current: {p.Dts}; changing to {max}");
                if (p.Pts >= p.Dts) p.Pts = Math.Max(p.Pts, max);
                p.Dts = max;
            }
        }
        last = p.Dts;
        if (p.Pts == FFConst.NoPts && st.Par.VideoDelay == 0) p.Pts = p.Dts;
    }

    /// <summary>guess_pkt_duration of libavformat/mux.c.</summary>
    private void GuessDuration(Packet p)
    {
        var st = _mux.Streams[p.StreamIndex];
        if (p.Duration < 0 && st.Par.CodecType != MediaType.Subtitle) p.Duration = 0;
        if (p.Duration != 0) return;
        if (st.Par.CodecType == MediaType.Video)
        {
            if (st.AvgFrameRate is { Num: > 0, Den: > 0 } rate) p.Duration = MathUtil.RescaleQ(1, new Rational(rate.Den, rate.Num), st.TimeBase);
            else if (st.TimeBase.Num * 1000L > st.TimeBase.Den) p.Duration = 1;
        }
        else if (st.Par.CodecType == MediaType.Audio && st.Par.SampleRate != 0 && AudioUtil.FrameDuration(st.Par, p.Size) is > 0 and int samples)
            p.Duration = MathUtil.RescaleQ(samples, new Rational(1, st.Par.SampleRate), st.TimeBase);
    }

    /// <summary>handle_avoid_negative_ts, then the muxer.</summary>
    private void Send(Packet p)
    {
        if (!_offsetKnown && p.Dts != FFConst.NoPts)
        {
            _offsetKnown = true;
            if (p.Dts < 0 && !_mux.TsNegative)
            {
                _offsets = new long[_queues.Length];
                for (int i = 0; i < _offsets.Length; i++) _offsets[i] = MathUtil.RescaleQRnd(-p.Dts, _mux.Streams[p.StreamIndex].TimeBase, _mux.Streams[i].TimeBase, Rounding.Up);
            }
        }
        if (_offsets is not null)
        {
            if (p.Dts != FFConst.NoPts) p.Dts += _offsets[p.StreamIndex];
            if (p.Pts != FFConst.NoPts) p.Pts += _offsets[p.StreamIndex];
        }
        _mux.WritePacket(p);
    }

    private int FindFirst()
    {
        int best = -1;
        for (int i = 0; i < _queues.Length; i++)
            if (_queues[i].TryPeek(out var p) && (best < 0 || MathUtil.CompareTs(p.Dts, p.TimeBase, _queues[best].Peek().Dts, _queues[best].Peek().TimeBase) < 0)) best = i;
        return best;
    }

    private bool CanWrite()
    {
        bool missing = false, allowDelta = true;
        for (int i = 0; i < _queues.Length; i++)
        {
            if (_queues[i].Count > 0) continue;
            missing = true;
            allowDelta &= _mux.Streams[i].Par.CodecId is not (CodecId.Vp8 or CodecId.Vp9 or CodecId.Smpte_2038);
        }
        if (!missing) return true;
        int first = FindFirst();
        if (first < 0 || !allowDelta || _queues[first].Peek() is not { Dts: not FFConst.NoPts } top) return false;
        long start = MathUtil.RescaleQ(top.Dts, top.TimeBase, s_us), delta = long.MinValue;
        for (int i = 0; i < _queues.Length; i++)
            if (_queues[i].Count > 0 && _mux.Streams[i].Par.CodecType != MediaType.Subtitle)
                delta = Math.Max(delta, MathUtil.RescaleQ(_lastQueued[i], _mux.Streams[i].TimeBase, s_us) - start);
        return delta > MaxInterleaveDelta;
    }

    private void WriteFirst()
    {
        var p = _queues[FindFirst()].Dequeue();
        Send(p);
        p.Unref();
        _free.Push(p);
    }

    public void Dispose()
    {
        foreach (var q in _queues) while (q.TryDequeue(out var p)) p.Dispose();
    }
}
