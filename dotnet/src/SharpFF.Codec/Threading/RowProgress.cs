// Port of the progress reporting of libavcodec/pthread_frame.c (ff_thread_report_progress/await_progress) (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Threading;

/// <summary>
/// How far a picture (or one row of a wavefront) has been decoded. One thread reports increasing values, any number may wait.
/// The owner must finally call <see cref="Complete"/>, also after an error, or the waiting threads never continue.
/// </summary>
public sealed class RowProgress
{
    public const int Done = int.MaxValue;
    private int _value = -1, _waiters;

    public int Value { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Volatile.Read(ref _value); }

    /// <summary>Only when nobody can be waiting.</summary>
    public void Reset(int value = -1) => Volatile.Write(ref _value, value);

    public void Report(int value)
    {
        if (value <= _value) return;
        Interlocked.Exchange(ref _value, value); // full fence: either we see the waiter or it sees the value
        if (Volatile.Read(ref _waiters) == 0) return;
        lock (this) Monitor.PulseAll(this);
    }

    public void Complete() => Report(Done);

    /// <summary>Waits until at least <paramref name="value"/> has been reported.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Await(int value)
    {
        if (Volatile.Read(ref _value) < value) AwaitSlow(value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AwaitSlow(int value)
    {
        // short waits are common; more spinning would only steal time from the thread we wait for
        for (int i = 0; i < 8; i++)
        {
            Thread.SpinWait(30);
            if (Volatile.Read(ref _value) >= value) return;
        }
        lock (this)
        {
            Interlocked.Increment(ref _waiters);
            while (Volatile.Read(ref _value) < value) Monitor.Wait(this);
            Interlocked.Decrement(ref _waiters);
        }
    }
}
