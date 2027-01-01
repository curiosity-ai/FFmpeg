// Port of libavformat/fifo.c (LGPL-2.1-or-later).
using System.Diagnostics;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Segmenting;

/// <summary>Runs another muxer on its own thread, behind a queue of packets, and may restart it after an error.</summary>
internal sealed class FifoMuxer : Muxer
{
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _items = new(0);
    private SemaphoreSlim _room = null!;
    private readonly Queue<Packet?> _queue = new();
    private readonly Stack<Packet> _free = new();
    private ChildMuxer _child = null!;
    private MuxerInfo _info = null!;
    private CodecOptions _formatOptions = [];
    private Thread? _thread;
    private Exception? _error;
    private bool _drop, _recover, _recoverAny, _keyRestart, _waitStreamTime, _overflow, _hasVideo, _dropUntilKey;
    private volatile bool _skipShift, _ended;
    private int _maxAttempts, _attempts;
    private long _wait, _shift, _queued, _lastSent = FFConst.NoPts, _lastReceived = FFConst.NoPts, _lastRecovery;

    private static bool IsFailure(Exception e) => e is SharpFFException or IOException or UnauthorizedAccessException;
    private static long Now => Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1_000_000);

    public override void WriteHeader()
    {
        var o = Options;
        _formatOptions = OptionText.Dictionary(o.Text("format_opts"));
        (_drop, _recover, _recoverAny, _keyRestart) = (o.Bool("drop_pkts_on_overflow"), o.Bool("attempt_recovery"), o.Bool("recover_any_error"), o.Bool("restart_with_keyframe"));
        (_waitStreamTime, _maxAttempts, _wait, _shift) = (o.Bool("recovery_wait_streamtime"), o.Int("max_recovery_attempts", 0, 0), o.Duration("recovery_wait_time", 5000000), o.Duration("timeshift", 0));
        if (_waitStreamTime && !_drop) throw SharpFFException.InvalidArgument("The 'recovery_wait_streamtime' option can be turned on only when fifo muxer is used in combination with 'drop_pkts_on_overflow'.");
        _room = new(o.Int("queue_size", 60, 1));
        _info = ChildMuxer.Guess(o.Text("fifo_format"), Url);
        _hasVideo = Streams.Exists(static s => s.Par.CodecType == MediaType.Video);
        CreateChild();
        _thread = new(Consume) { IsBackground = true, Name = "fifo-consumer" };
        _thread.Start();
    }

    private void CreateChild()
    {
        _child = new(this, _info, Url, _formatOptions);
        _child.CloneAll(this);
    }

    private long NextDuration(Packet p, ref long last)
    {
        long dts = MathUtil.RescaleQ(p.Dts, Streams[p.StreamIndex].TimeBase, Rational.TimeBaseQ), d = last == FFConst.NoPts ? 0 : dts - last;
        last = dts;
        return d;
    }

    public override void WritePacket(Packet pkt)
    {
        if (!_drop) _room.Wait();
        else if (!_room.Wait(0))
        {
            lock (_lock)
            {
                if (!_overflow) Log.Warn("FIFO queue full");
                _overflow = true;
            }
            return;
        }
        if (_error is { } e) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e);
        Packet? q;
        lock (_lock)
        {
            if (!_free.TryPop(out q)) q = new();
            q.Ref(pkt);
            _queue.Enqueue(q);
        }
        if (_shift != 0 && pkt.Dts != FFConst.NoPts) Interlocked.Add(ref _queued, NextDuration(pkt, ref _lastSent));
        _items.Release();
    }

    internal override bool FlushPackets()
    {
        if (!_drop) _room.Wait();
        else if (!_room.Wait(0)) return true;
        lock (_lock) _queue.Enqueue(null);
        _items.Release();
        return true;
    }

    // ----- the thread -----

    private void Dispatch(Packet? p, bool header)
    {
        if (!_child.HeaderWritten)
        {
            if (_child.Mux.Streams.Count == 0) _child.CloneAll(this);
            _child.OpenFile();
            _child.WriteHeader();
            _child.CheckOptions(_formatOptions);
        }
        if (header) return;
        if (p is null) { _child.Flush(); return; }
        if (_shift != 0 && p.Dts != FFConst.NoPts) Interlocked.Add(ref _queued, -NextDuration(p, ref _lastReceived));
        if (_dropUntilKey)
        {
            if (!p.IsKey || _hasVideo && Streams[p.StreamIndex].Par.CodecType != MediaType.Video) return;
            _dropUntilKey = false;
        }
        _child.Writer.WriteChained(p.StreamIndex, p, Streams[p.StreamIndex].TimeBase, false);
    }

    private void Trailer()
    {
        if (!_child.HeaderWritten) return;
        try { _child.WriteTrailer(); }
        finally { _child.Close(); }
    }

    private bool Recoverable(Exception e) => _recover && (_recoverAny || e is not SharpFFException { Code: ErrorCode.InvalidArgument or ErrorCode.NotSupported or ErrorCode.NotImplemented or ErrorCode.EndOfFile });

    /// <summary>fifo_thread_recover: restarts the muxer until the packet is written; throws when it gives up.</summary>
    private void Recover(Packet? p, bool header, Exception error)
    {
        while (true)
        {
            if (!Recoverable(error)) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
            if (_child.HeaderWritten)
                try { Trailer(); }
                catch (Exception e) when (IsFailure(e)) { }
            if (_attempts == 0) _lastRecovery = _waitStreamTime ? FFConst.NoPts : 0;
            else
            {
                // as in C, stream time counts from the first failure only
                long since = !_waitStreamTime ? Now - _lastRecovery : _wait;
                if (since < _wait)
                {
                    if (_drop) return;
                    if (_ended) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
                    Thread.Sleep((int)Math.Clamp((_wait - since) / 1000, 1, 10));
                    continue;
                }
            }
            _attempts++;
            Log.Verbose($"Recovery attempt #{_attempts}");
            if (_keyRestart && _drop) _dropUntilKey = true;
            _child.Dispose();
            CreateChild();
            try
            {
                Dispatch(p, header);
                _attempts = 0;
                return;
            }
            catch (Exception e) when (IsFailure(e))
            {
                error = e;
                if (!Recoverable(e)) throw;
                _lastRecovery = _waitStreamTime ? p?.Pts ?? FFConst.NoPts : Now;
                if (_maxAttempts != 0 && _attempts >= _maxAttempts) throw;
                if (_drop) return;
            }
        }
    }

    private void Consume()
    {
        try
        {
            if (_shift == 0) Handle(null, true);
            while (true)
            {
                bool flushed = false;
                lock (_lock)
                    if (_overflow)
                    {
                        while (_queue.TryDequeue(out var old))
                        {
                            _items.Wait(0);
                            if (old is not null) { old.Unref(); _free.Push(old); }
                            _room.Release();
                        }
                        if (_keyRestart) _dropUntilKey = true;
                        (_overflow, flushed) = (false, true);
                    }
                if (flushed) Log.Warn("FIFO queue flushed");
                if (_shift != 0) while (!_skipShift && Interlocked.Read(ref _queued) < _shift) Thread.Sleep(10);
                _items.Wait();
                Packet? p;
                lock (_lock)
                {
                    if (_queue.Count == 0)
                    {
                        if (_ended) break;
                        continue;
                    }
                    p = _queue.Dequeue();
                }
                Handle(p, false);
                if (p is not null)
                {
                    p.Unref();
                    lock (_lock) _free.Push(p);
                }
                _room.Release();
            }
            Trailer();
        }
        catch (Exception e) when (IsFailure(e))
        {
            _error = e;
            try { Trailer(); }
            catch (Exception x) when (IsFailure(x)) { }
            _room.Release(1 << 20); // nobody waits for room any more
        }
    }

    private void Handle(Packet? p, bool header)
    {
        try
        {
            if (_attempts > 0) Recover(p, header, new IOException("fifo recovery"));
            else Dispatch(p, header);
        }
        catch (Exception e) when (IsFailure(e) && _attempts == 0) { Recover(p, header, e); }
    }

    public override void WriteTrailer()
    {
        _ended = true;
        _items.Release();
        if (_shift != 0)
        {
            for (long start = Now, last = start; Now - start <= _shift && _thread!.IsAlive; Thread.Sleep(10))
            {
                long now = Now;
                Interlocked.Add(ref _queued, now - last);
                last = now;
            }
            _skipShift = true;
        }
        _thread!.Join();
        _thread = null;
        if (_error is { } e) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e);
    }

    public override void Dispose()
    {
        if (_thread is not null)
        {
            _ended = _skipShift = true;
            _items.Release();
            _thread.Join();
        }
        _child?.Dispose();
        while (_queue.TryDequeue(out var p)) p?.Dispose();
        base.Dispose();
    }
}
