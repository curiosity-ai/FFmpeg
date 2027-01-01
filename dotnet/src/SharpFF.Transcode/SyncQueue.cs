// Port of fftools/sync_queue.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>
/// Keeps streams in step: when a limiting stream ends (-shortest, -frames), the others end at the same time.
/// Items are moved in and out of pooled objects.
/// </summary>
internal abstract class SyncQueue<T>(double bufferSeconds) where T : class
{
    public const int Again = -1, Eof = -2;

    private protected sealed class Stream
    {
        public readonly Queue<T> Fifo = new();
        public Rational Tb = new(1, 1);
        public long SamplesQueued, HeadTs = FFConst.NoPts, FramesSent, SamplesSent, FramesMax = long.MaxValue;
        public bool Limiting, Finished;
        public int FrameSamples, CutSampleRate;
    }

    private protected readonly List<Stream> _streams = [];
    private protected readonly Stack<T> _free = new();
    private readonly long _bufferUs = (long)(bufferSeconds * 1_000_000);
    private bool _finished, _haveLimiting;
    private int _head = -1, _headFinished = -1;

    private protected abstract T New();
    private protected abstract void Move(T from, T to);
    private protected abstract Rational TimeBaseOf(T item);
    /// <summary>End time; samples replaces the length of the frame if it is not 0.</summary>
    private protected abstract long EndOf(T item, int samples);
    private protected abstract int SamplesOf(T item);
    private protected virtual void Cut(T item, long samples, long end) { }
    private protected virtual void ReceiveSamples(Stream s, T dst, int samples) => throw new InvalidOperationException();
    private protected virtual long CutPoint(T item, Stream head, Rational tb) => 0;

    public int Add(bool limiting, long maxFrames = long.MaxValue)
    {
        var s = new Stream { Limiting = limiting, FramesMax = maxFrames < 0 ? long.MaxValue : maxFrames };
        _haveLimiting |= limiting;
        _streams.Add(s);
        if (maxFrames == 0) Finish(_streams.Count - 1);
        return _streams.Count - 1;
    }

    public bool IsFinished(int stream) => _streams[stream].Finished;
    /// <summary>True when frames can go straight through.</summary>
    public bool IsTransparent(int stream) => !_haveLimiting && _streams[stream].FrameSamples == 0;
    /// <summary>The number of samples every received frame has (except the last).</summary>
    public void SetFrameSamples(int stream, int samples) => _streams[stream].FrameSamples = samples;
    public void SetCutSampleRate(int stream, int rate) => _streams[stream].CutSampleRate = rate;

    private void Finish(int index)
    {
        var st = _streams[index];
        st.Finished = true;
        if (st.Limiting && st.HeadTs != FFConst.NoPts)
        {
            if (_headFinished < 0 || MathUtil.CompareTs(st.HeadTs, st.Tb, _streams[_headFinished].HeadTs, _streams[_headFinished].Tb) < 0) _headFinished = index;
            st = _streams[_headFinished];
            foreach (var o in _streams)
                if (o != st && o.HeadTs != FFConst.NoPts && MathUtil.CompareTs(st.HeadTs, st.Tb, o.HeadTs, o.Tb) <= 0) o.Finished = true;
        }
        foreach (var o in _streams) if (!o.Finished) return;
        _finished = true;
    }

    private void UpdateHead()
    {
        if (_head < 0)
        {
            int first = -1;
            for (int i = 0; i < _streams.Count; i++)
            {
                if (!_streams[i].Limiting) continue;
                if (_streams[i].HeadTs == FFConst.NoPts) return;
                if (first < 0) first = i;
            }
            _head = first;
        }
        for (int i = 0; i < _streams.Count; i++)
        {
            var (h, o) = (_streams[_head], _streams[i]);
            if (o.Limiting && o.HeadTs != FFConst.NoPts && MathUtil.CompareTs(o.HeadTs, o.Tb, h.HeadTs, h.Tb) < 0) _head = i;
        }
    }

    private void UpdateTs(int index, long ts)
    {
        var st = _streams[index];
        if (ts == FFConst.NoPts || st.HeadTs != FFConst.NoPts && st.HeadTs >= ts) return;
        st.HeadTs = ts;
        if (_headFinished >= 0 && MathUtil.CompareTs(_streams[_headFinished].HeadTs, _streams[_headFinished].Tb, ts, st.Tb) <= 0) Finish(index);
        if (st.Limiting && (_head < 0 || _head == index)) UpdateHead();
    }

    /// <summary>overflow_heartbeat: a stream that lags too far behind gets a new head time.</summary>
    private bool Overflow(int index)
    {
        if (index < 0)
        {
            for (int i = 0; i < _streams.Count; i++)
                if (_streams[i].HeadTs != FFConst.NoPts && (index < 0 || MathUtil.CompareTs(_streams[index].HeadTs, _streams[index].Tb, _streams[i].HeadTs, _streams[i].Tb) < 0)) index = i;
            if (index < 0) return false;
        }
        var st = _streams[index];
        long tail = FFConst.NoPts;
        foreach (var x in st.Fifo)
        {
            tail = EndOf(x, SamplesOf(x) < st.FrameSamples ? st.FrameSamples : 0);
            if (tail != FFConst.NoPts) break;
        }
        if (tail == FFConst.NoPts || tail >= st.HeadTs || MathUtil.RescaleQ(st.HeadTs - tail, st.Tb, Rational.TimeBaseQ) < _bufferUs) return false;
        tail++;
        for (int i = 0; i < _streams.Count; i++)
        {
            var o = _streams[i];
            if (o == st || o.Finished || o.HeadTs != FFConst.NoPts && MathUtil.CompareTs(tail, st.Tb, o.HeadTs, o.Tb) <= 0) continue;
            long ts = MathUtil.RescaleQ(tail, st.Tb, o.Tb);
            if (o.HeadTs != FFConst.NoPts) ts = Math.Max(o.HeadTs + 1, ts);
            UpdateTs(i, ts);
        }
        return true;
    }

    /// <summary>Takes the content of the item; null ends the stream. False when the stream has already ended.</summary>
    public bool Send(int index, T? item)
    {
        var st = _streams[index];
        if (item is null) { Finish(index); return true; }
        if (st.Finished) return false;
        var tb = TimeBaseOf(item);
        if (tb != st.Tb)
        {
            if (st.HeadTs != FFConst.NoPts) st.HeadTs = MathUtil.RescaleQ(st.HeadTs, st.Tb, tb);
            st.Tb = tb;
        }
        int samples = SamplesOf(item);
        long ts = EndOf(item, 0);
        var q = _free.TryPop(out var f) ? f : New();
        Move(item, q);
        st.Fifo.Enqueue(q);
        UpdateTs(index, ts);
        st.SamplesQueued += samples;
        st.SamplesSent += samples;
        st.FramesSent = st.FrameSamples != 0 ? st.SamplesSent / st.FrameSamples : st.FramesSent + 1;
        if (st.FramesSent >= st.FramesMax) Finish(index);
        return true;
    }

    private int ReceiveFor(int index, T dst)
    {
        var head = _head >= 0 ? _streams[_head] : null;
        var st = _streams[index];
        if (st.Fifo.TryPeek(out var peek) && (st.FrameSamples <= st.SamplesQueued || st.Finished))
        {
            int samples = st.Finished ? (int)Math.Min(st.FrameSamples, st.SamplesQueued) : st.FrameSamples;
            long end = 0, cut = 0, ts = EndOf(peek, samples);
            int cmp = 1;
            if (ts != FFConst.NoPts && head is not null)
            {
                cmp = MathUtil.CompareTs(ts, st.Tb, head.HeadTs, head.Tb);
                if (cmp > 0 && head.Finished && st.FrameSamples == 0 && SamplesOf(peek) != 0)
                {
                    end = MathUtil.RescaleQ(head.HeadTs, head.Tb, st.Tb);
                    cut = Math.Min(CutPoint(peek, head, st.Tb), SamplesOf(peek));
                }
                if (cmp > 0 && head.Finished && st.CutSampleRate != 0 && (long)st.Tb.Num * st.CutSampleRate <= st.Tb.Den)
                    cmp = ts > MathUtil.RescaleQ(head.HeadTs, head.Tb, st.Tb) ? 1 : 0;
            }
            if (cmp <= 0 || ts == FFConst.NoPts || !_haveLimiting || cut > 0)
            {
                if (samples != 0 && samples != SamplesOf(peek)) ReceiveSamples(st, dst, samples);
                else
                {
                    st.Fifo.Dequeue();
                    st.SamplesQueued -= SamplesOf(peek);
                    Move(peek, dst);
                    _free.Push(peek);
                    if (cut > 0) Cut(dst, cut, end);
                }
                return index;
            }
        }
        return _finished || st.Finished && st.Fifo.Count == 0 ? Eof : Again;
    }

    private int ReceiveInternal(int index, T dst)
    {
        if (index >= 0) return ReceiveFor(index, dst);
        int eof = 0;
        for (int i = 0; i < _streams.Count; i++)
        {
            int r = ReceiveFor(i, dst);
            if (r >= 0) return r;
            if (r == Eof) eof++;
        }
        return eof == _streams.Count ? Eof : Again;
    }

    /// <summary>sq_receive: the index of the stream that delivered an item, <see cref="Again"/> or <see cref="Eof"/>. index -1: any stream.</summary>
    public int Receive(int index, T dst)
    {
        int r = ReceiveInternal(index, dst);
        return r == Again && Overflow(index) ? ReceiveInternal(index, dst) : r;
    }
}

internal sealed class PacketSyncQueue(double bufferSeconds) : SyncQueue<Packet>(bufferSeconds)
{
    private protected override Packet New() => new();
    private protected override void Move(Packet from, Packet to) => to.MoveFrom(from);
    private protected override Rational TimeBaseOf(Packet p) => p.TimeBase;
    private protected override long EndOf(Packet p, int samples) => p.Pts + p.Duration; // also without pts: then it is a time long ago, not "unknown"
    private protected override int SamplesOf(Packet p) => 0;
}

internal sealed class FrameSyncQueue(double bufferSeconds) : SyncQueue<Frame>(bufferSeconds)
{
    private protected override Frame New() => new();
    private protected override void Move(Frame from, Frame to) => to.MoveFrom(from);
    private protected override Rational TimeBaseOf(Frame f) => f.TimeBase;
    private protected override int SamplesOf(Frame f) => f.IsVideo ? 0 : f.SampleCount;
    private protected override long EndOf(Frame f, int samples)
    {
        if (f.Pts == FFConst.NoPts) return f.Pts;
        if (samples == 0 && !f.IsVideo) samples = f.SampleCount;
        return f.Pts + (samples != 0 ? MathUtil.RescaleQ(samples, new(1, f.SampleRate), f.TimeBase) : f.Duration);
    }
    private protected override void Cut(Frame f, long samples, long end) => (f.SampleCount, f.Duration) = ((int)samples, end - f.Pts);
    private protected override long CutPoint(Frame f, Stream head, Rational tb)
    {
        var s = new Rational(1, f.SampleRate);
        return MathUtil.RescaleQ(head.HeadTs, head.Tb, s) - MathUtil.RescaleQ(f.Pts, tb, s);
    }

    private static void SetDuration(Frame f) => f.Duration = MathUtil.RescaleQ(f.SampleCount, new(1, f.SampleRate), f.TimeBase);

    /// <summary>offset_audio.</summary>
    private static void Skip(Frame f, int samples)
    {
        int bytes = samples * UnitBytes(f);
        foreach (ref var p in f.Planes)
        {
            p.Offset += bytes;
            p.Stride -= bytes;
        }
        f.SampleCount -= samples;
        SetDuration(f);
        if (f.Pts != FFConst.NoPts) f.Pts += MathUtil.RescaleQ(samples, new(1, f.SampleRate), f.TimeBase);
    }

    private static int UnitBytes(Frame f) => f.SampleFormat.BytesPerSample * (f.SampleFormat.IsPlanar ? 1 : f.ChannelLayout.Channels);

    private protected override void ReceiveSamples(Stream s, Frame dst, int samples)
    {
        var src = s.Fifo.Peek();
        if (src.SampleCount > samples)
        {   // a reference to the first samples
            dst.Ref(src);
            dst.SampleCount = samples;
            Skip(src, samples);
            s.SamplesQueued -= samples;
        }
        else
        {
            dst.AllocAudio(src.SampleFormat, src.ChannelLayout, samples, src.SampleRate);
            dst.CopyProps(src);
            for (int done = 0; done < samples;)
            {
                src = s.Fifo.Peek();
                int n = Math.Min(samples - done, src.SampleCount), unit = UnitBytes(src);
                for (int p = 0; p < src.PlaneCount; p++) src.AudioData(p)[..(n * unit)].CopyTo(dst.AudioData(p)[(done * unit)..]);
                if (n < src.SampleCount) Skip(src, n);
                else
                {
                    s.Fifo.Dequeue();
                    src.Unref();
                    _free.Push(src);
                }
                s.SamplesQueued -= n;
                done += n;
            }
        }
        SetDuration(dst);
    }
}
