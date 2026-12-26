namespace FFmpeg.Fluent;

/// <summary>
/// A stream of the program, read and written with its asynchronous methods and the token of the job. A read that waits for data can so be
/// cancelled, and streams that refuse synchronous calls work. The thread of the job waits for each call to end.
/// </summary>
internal sealed class CallerStream(Stream stream, CancellationToken token) : Stream
{
    private readonly byte[] _buffer = new byte[1 << 16];

    public override bool CanRead => stream.CanRead;
    public override bool CanWrite => stream.CanWrite;
    public override bool CanSeek => stream.CanSeek;
    public override long Length => stream.Length;
    public override long Position { get => stream.Position; set => stream.Position = value; }
    public override long Seek(long offset, SeekOrigin origin) => stream.Seek(offset, origin);
    public override void SetLength(long value) => stream.SetLength(value);

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int n = Wait(static (s, m, t) => s.ReadAsync(m, t), Math.Min(buffer.Length, _buffer.Length));
        _buffer.AsSpan(0, n).CopyTo(buffer);
        return n;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            int n = Math.Min(buffer.Length, _buffer.Length);
            buffer[..n].CopyTo(_buffer);
            Wait(static async (s, m, t) => { await s.WriteAsync(m, t).ConfigureAwait(false); return 0; }, n);
            buffer = buffer[n..];
        }
    }

    public override void Flush() => Wait(static async (s, _, t) => { await s.FlushAsync(t).ConfigureAwait(false); return 0; }, 0);

    /// <summary>Without the synchronization context of the caller of Run: a stream that wants to go on there would wait for this thread for ever.</summary>
    private int Wait(Func<Stream, Memory<byte>, CancellationToken, ValueTask<int>> call, int count)
    {
        token.ThrowIfCancellationRequested();
        var context = SynchronizationContext.Current;
        if (context is not null) SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            var task = call(stream, _buffer.AsMemory(0, count), token);
            return task.IsCompletedSuccessfully ? task.Result : task.AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            if (context is not null) SynchronizationContext.SetSynchronizationContext(context);
        }
    }
}
