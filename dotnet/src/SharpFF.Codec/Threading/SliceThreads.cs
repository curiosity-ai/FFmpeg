// Replacement for libavutil/slicethread.c and libavcodec/pthread_slice.c (LGPL-2.1-or-later).
using System.Runtime.ExceptionServices;

namespace SharpFF.Codec.Threading;

/// <summary>Work that can be split into independent (or mutually waiting) parts.</summary>
public interface ISliceWork
{
    /// <param name="index">0 .. count - 1, started in this order.</param>
    /// <param name="thread">0 .. threads - 1; a number is used by one thread at a time, so it can select scratch memory.</param>
    void RunSlice(int index, int thread);
}

/// <summary>
/// Parallel for over persistent workers; the caller takes part. Execute allocates nothing. The exception of the lowest index is
/// rethrown after all parts have ended. Parts may wait for lower indices, which are always started first.
/// </summary>
public sealed class SliceThreads(int threads) : IDisposable
{
    private readonly Lock _errorLock = new();
    private readonly object _start = new(), _end = new();
    private Thread[]? _workers;
    private ISliceWork _work = null!;
    private int _count, _next, _generation, _running, _errorIndex;
    private ExceptionDispatchInfo? _error;
    private bool _stop;

    public int Count => threads;

    public void Execute(ISliceWork work, int count)
    {
        if (count <= 0) return;
        if (count == 1 || threads <= 1)
        {
            for (int i = 0; i < count; i++) work.RunSlice(i, 0);
            return;
        }
        if (_workers is null) Start();
        int helpers = threads - 1; // every worker takes part in every generation, so none can be late for the next one
        (_work, _count, _next, _error, _errorIndex) = (work, count, -1, null, int.MaxValue);
        Volatile.Write(ref _running, helpers);
        lock (_start)
        {
            _generation++;
            Monitor.PulseAll(_start);
        }
        Take(0);
        if (Volatile.Read(ref _running) != 0)
            lock (_end)
                while (_running != 0) Monitor.Wait(_end);
        _work = null!;
        _error?.Throw();
    }

    private void Take(int thread)
    {
        int i;
        while ((i = Interlocked.Increment(ref _next)) < _count)
        {
            try { _work.RunSlice(i, thread); }
            catch (Exception e)
            {
                lock (_errorLock)
                    if (i < _errorIndex) (_errorIndex, _error) = (i, ExceptionDispatchInfo.Capture(e));
            }
        }
    }

    private void Start()
    {
        _workers = new Thread[threads - 1];
        for (int i = 0; i < _workers.Length; i++)
        {
            int number = i + 1;
            _workers[i] = new(() => Work(number)) { IsBackground = true, Name = $"sharpff:sl{number}" };
            _workers[i].UnsafeStart();
        }
    }

    private void Work(int number)
    {
        int seen = 0;
        while (true)
        {
            lock (_start)
            {
                while (_generation == seen && !_stop) Monitor.Wait(_start);
                if (_stop) return;
                seen = _generation;
            }
            Take(number);
            lock (_end)
                if (Interlocked.Decrement(ref _running) == 0) Monitor.Pulse(_end);
        }
    }

    public void Dispose()
    {
        lock (_start)
        {
            _stop = true;
            Monitor.PulseAll(_start);
        }
        if (_workers is null) return;
        foreach (var t in _workers) t.Join();
        _workers = null;
    }
}
