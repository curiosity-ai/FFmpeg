using FFmpeg.Transcode;

namespace FFmpeg.Fluent;

/// <summary>What jobs and probes have in common when they run asynchronously or are cancelled.</summary>
internal static class Work
{
    /// <summary>Runs something long on a thread of its own, not of the thread pool. What awaits the task does not continue on that thread.</summary>
    public static Task<T> Start<T>(Func<T> work, CancellationToken token) =>
        token.IsCancellationRequested ? Task.FromCanceled<T>(token) : Task.Factory.StartNew(work, token,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach | TaskCreationOptions.RunContinuationsAsynchronously, TaskScheduler.Default);

    /// <summary>Whether an error is the result of cancelling: some streams report a cancelled call as an error, or name another token.</summary>
    public static bool IsCancellation(Exception e, CancellationToken token) =>
        token.IsCancellationRequested && (e is OperationCanceledException or ObjectDisposedException || ExitStatus.Of(e) != 0);

    public static OperationCanceledException Cancelled(Exception e, CancellationToken token) => new("The work was cancelled.", e, token);
}
