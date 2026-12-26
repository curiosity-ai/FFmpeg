// Frame threading half of the decoder base class; replaces ff_thread_receive_frame of libavcodec/pthread_frame.c (LGPL-2.1-or-later).
using System.Runtime.ExceptionServices;
using SharpFF.Codec.Threading;
using SharpFF.Util;

namespace SharpFF.Codec;

public abstract partial class Decoder
{
    /// <summary>What one packet produced, waiting for its job.</summary>
    private sealed class InFlight
    {
        public readonly Queue<Frame> Frames = new();
        public readonly CodecParameters Par = new();
        public FrameJob? Job;
        public ExceptionDispatchInfo? Error;
    }

    private FrameThreads? _frameThreads;
    private readonly Queue<InFlight> _inFlight = new();
    private readonly Stack<InFlight> _freeInFlight = new();
    private InFlight? _open;
    /// <summary>The parameters the decoder works on, and those shown to the caller.</summary>
    private CodecParameters _live = null!, _visible = null!;

    /// <summary>
    /// Called by the constructor of a decoder that supports frame threading: from now on Decode only parses, and hands the slow part
    /// of the packet to <see cref="SubmitJob"/>. Like in C the frames of a packet come out when count - 1 more packets have been sent.
    /// </summary>
    protected void UseFrameThreads(int count)
    {
        if (count <= 1) return;
        _frameThreads = new(count);
        _live = Par;
        _visible = new();
        _visible.CopyFrom(_live);
        Par = _live;
    }

    protected bool HasFrameThreads => _frameThreads is not null;
    /// <summary>Number of packets that are worked on at the same time.</summary>
    protected int FrameThreadCount => _frameThreads?.Count ?? 1;

    /// <summary>Queues the job of the packet being decoded; at most one per packet.</summary>
    protected void SubmitJob(FrameJob job)
    {
        _open!.Job = job;
        _frameThreads!.Submit(job);
    }

    /// <summary>Waits until every submitted job has ended, for the rare case that parsing needs finished pictures.</summary>
    protected void WaitForJobs()
    {
        foreach (var f in _inFlight) f.Job?.Wait();
        _open?.Job?.Wait();
    }

    private InFlight Open()
    {
        Par = _live;
        return _open = _freeInFlight.TryPop(out var f) ? f : new();
    }

    private void Close(InFlight f)
    {
        f.Par.CopyFrom(_live);
        _open = null;
        _inFlight.Enqueue(f);
    }

    private void SendThreaded(Packet packet)
    {
        var f = Open();
        try { Decode(packet); }
        catch (Exception e) { f.Error = ExceptionDispatchInfo.Capture(e); }
        Close(f);
        ExceptionDispatchInfo? error = null;
        if (_inFlight.Count >= _frameThreads!.Count) error = Collect();
        Par = _visible;
        error?.Throw();
    }

    /// <summary>Hands out the frames of the oldest packet; returns its error.</summary>
    private ExceptionDispatchInfo? Collect()
    {
        var f = _inFlight.Dequeue();
        f.Job?.Wait();
        var error = f.Error ?? f.Job?.Error;
        _visible.CopyFrom(f.Par);
        Par = _visible;
        if (f.Job is not null)
        {
            f.Job.Collect();
            f.Job.Error = null;
        }
        while (f.Frames.TryDequeue(out var frame)) _ready.Enqueue(frame);
        (f.Job, f.Error) = (null, null);
        _freeInFlight.Push(f);
        return error;
    }

    private void DrainThreaded()
    {
        var f = Open();
        try { Drain(); }
        catch (Exception e) { f.Error = ExceptionDispatchInfo.Capture(e); }
        Close(f);
        ExceptionDispatchInfo? error = null;
        while (_inFlight.Count > 0) error = Collect() is { } e ? error ?? e : error;
        Par = _visible;
        error?.Throw();
    }

    private void FlushThreaded()
    {
        while (_inFlight.Count > 0) Collect();
        Par = _live;
    }

    private void EndFlushThreaded()
    {
        _visible.CopyFrom(_live);
        Par = _visible;
    }

    private void StopThreads()
    {
        if (_frameThreads is null) return;
        _frameThreads.Dispose();
        while (_inFlight.Count > 0) Collect();
        Par = _live;
        _frameThreads = null;
    }
}
