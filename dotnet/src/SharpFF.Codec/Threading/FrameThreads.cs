// Replacement for the worker threads of libavcodec/pthread_frame.c (LGPL-2.1-or-later).
// The design differs from C: a decoder is not copied once per thread. It parses headers and manages its reference pictures on the
// calling thread, in bitstream order, exactly as without threads, and queues only the reconstruction of the pictures as jobs.
using System.Runtime.ExceptionServices;

namespace SharpFF.Codec.Threading;

/// <summary>The part of a packet that is decoded by a worker thread. Jobs are reused, so they allocate nothing.</summary>
public abstract class FrameJob
{
    internal bool Finished = true;
    internal ExceptionDispatchInfo? Error;

    /// <summary>Runs on a worker. It may wait only for the progress of jobs that were submitted earlier.</summary>
    protected internal abstract void Run();
    /// <summary>Always called on the worker after Run, even if that threw: completes all progress and releases all references.</summary>
    protected internal abstract void Finish();
    /// <summary>Called on the thread of the decoder's user when the packet's frames are handed out, in packet order.</summary>
    protected internal virtual void Collect() { }

    internal void Wait()
    {
        if (Volatile.Read(ref Finished)) return;
        lock (this)
            while (!Finished) Monitor.Wait(this);
    }
}

/// <summary>
/// N persistent workers that start jobs in the order of submission. As a job waits only for older ones, which have all been started
/// or finished, there is always one that can continue.
/// </summary>
internal sealed class FrameThreads(int count) : IDisposable
{
    private readonly Queue<FrameJob> _queue = new();
    private Thread[]? _threads;
    private bool _stop;

    public int Count => count;

    public void Submit(FrameJob job)
    {
        job.Error = null;
        job.Finished = false;
        if (_threads is null) Start();
        lock (_queue)
        {
            _queue.Enqueue(job);
            Monitor.Pulse(_queue);
        }
    }

    private void Start()
    {
        _threads = new Thread[count];
        for (int i = 0; i < count; i++)
        {
            _threads[i] = new(Work) { IsBackground = true, Name = $"sharpff:df{i}" };
            _threads[i].UnsafeStart();
        }
    }

    private void Work()
    {
        while (true)
        {
            FrameJob? job;
            lock (_queue)
            {
                while (!_queue.TryDequeue(out job))
                {
                    if (_stop) return;
                    Monitor.Wait(_queue);
                }
            }
            try { job.Run(); }
            catch (Exception e) { job.Error = ExceptionDispatchInfo.Capture(e); }
            try { job.Finish(); }
            catch (Exception e) { job.Error ??= ExceptionDispatchInfo.Capture(e); }
            lock (job)
            {
                Volatile.Write(ref job.Finished, true);
                Monitor.PulseAll(job);
            }
        }
    }

    /// <summary>Finishes the queued jobs, then ends the threads.</summary>
    public void Dispose()
    {
        lock (_queue)
        {
            _stop = true;
            Monitor.PulseAll(_queue);
        }
        if (_threads is null) return;
        foreach (var t in _threads) t.Join();
        _threads = null;
    }
}
