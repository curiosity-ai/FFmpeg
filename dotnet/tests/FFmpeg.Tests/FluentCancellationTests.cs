using FFmpeg.Fluent;
using FFmpeg.Fluent.Filters;

namespace FFmpeg.Tests;

/// <summary>Cancelling Run and RunAsync in every phase of a job, and streams that only work asynchronously.</summary>
public sealed class FluentCancellationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ffnet-cancel").FullName;
    private static string Clip => Reference.Media("cancel-clip.mkv", "-f lavfi -i testsrc2=s=160x120:r=25:d=4 -f lavfi -i sine=f=440:d=4 -c:v mpeg4 -g 5 -c:a pcm_s16le");
    /// <summary>A limit that only a hanging job reaches.</summary>
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(60);

    public void Dispose() => Directory.Delete(_dir, true);

    /// <summary>Refuses synchronous calls, as the bodies of ASP.NET Core do. The hooks run before a call and get the number of bytes so far.</summary>
    private sealed class AsyncOnly(Stream inner, bool seekable = false) : Stream
    {
        public Func<long, CancellationToken, Task>? Reading, Writing;
        public long Read_, Written;
        public int Flushes;

        public override bool CanRead => inner.CanRead;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanSeek => seekable;
        public override long Length => seekable ? inner.Length : throw new NotSupportedException();
        public override long Position { get => seekable ? inner.Position : throw new NotSupportedException(); set => inner.Position = seekable ? value : throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Synchronous operations are disallowed.");
        public override void Write(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Synchronous operations are disallowed.");
        public override void Flush() => throw new InvalidOperationException("Synchronous operations are disallowed.");

        // the awaits capture the context of the caller on purpose
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (Reading is not null) await Reading(Read_, cancellationToken);
            int n = await inner.ReadAsync(buffer, cancellationToken);
            Read_ += n;
            return n;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (Writing is not null) await Writing(Written, cancellationToken);
            await inner.WriteAsync(buffer, cancellationToken);
            Written += buffer.Length;
        }

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            await Task.Yield();
            Flushes++;
        }
    }

    /// <summary>A context whose thread is busy with the job, like that of a user interface.</summary>
    private sealed class BusyContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { }
    }

    /// <summary>Runs the job on a thread pool thread with <see cref="MediaJob.Run"/>, or with <see cref="MediaJob.RunAsync"/>.</summary>
    private static Task<MediaResult> Start(MediaJob job, bool asynchronous, CancellationToken token) =>
        asynchronous ? job.RunAsync(token) : Task.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new BusyContext());
            try { return job.Run(token); }
            finally { SynchronizationContext.SetSynchronizationContext(null); }
        });

    private static async Task AssertCancelled(Task<MediaResult> task, CancellationToken token)
    {
        var e = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(s_limit));
        Assert.Equal(token, e.CancellationToken);
        Assert.True(task.IsCanceled || !task.IsCompletedSuccessfully);
    }

    private static MediaJob Encode(Stream input, Stream output) =>
        Media.From(input).To(output, Container.Matroska, o => o.Video(v => v.Codec(VideoCodec.Ffv1)).Option("fflags", "+bitexact"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AsynchronousStreamsGiveTheSameFile(bool asynchronous)
    {
        using var expected = new MemoryStream();
        using (var f = File.OpenRead(Clip)) Encode(new NoSeek(f), new NoSeek(expected)).Run();
        using var cancel = new CancellationTokenSource();
        using var actual = new MemoryStream();
        using var input = File.OpenRead(Clip);
        var output = new AsyncOnly(actual);
        await Start(Encode(new AsyncOnly(input), output), asynchronous, cancel.Token).WaitAsync(s_limit, TestContext.Current.CancellationToken);
        Assert.True(expected.Length > 100_000);
        Assert.Equal(expected.ToArray(), actual.ToArray());
        Assert.True(output.Flushes > 0);
    }

    /// <summary>The same bytes through synchronous calls.</summary>
    private sealed class NoSeek(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Flush() { }
    }

    /// <summary>The input stops sending: at once, so that the job is still opening it, or in the middle.</summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 200_000)]
    [InlineData(false, 200_000)]
    public async Task CancelsAReadThatWaits(bool asynchronous, long after)
    {
        using var cancel = new CancellationTokenSource();
        using var file = File.OpenRead(Clip);
        Assert.True(file.Length > after + 65536);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = new AsyncOnly(file)
        {
            Reading = async (n, t) =>
            {
                if (n < after) return;
                waiting.TrySetResult();
                await Task.Delay(Timeout.Infinite, t);
            },
        };
        var task = Start(Media.From(input).ToNothing(), asynchronous, cancel.Token);
        await waiting.Task.WaitAsync(s_limit, TestContext.Current.CancellationToken);
        Assert.False(task.IsCompleted);
        cancel.Cancel();
        await AssertCancelled(task, cancel.Token);
        if (asynchronous) Assert.True(task.IsCanceled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelsAWriteThatWaits(bool asynchronous)
    {
        using var cancel = new CancellationTokenSource();
        using var input = File.OpenRead(Clip);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new AsyncOnly(new MemoryStream()) { Writing = (_, t) => { waiting.TrySetResult(); return Task.Delay(Timeout.Infinite, t); } };
        var task = Start(Encode(input, output), asynchronous, cancel.Token);
        await waiting.Task.WaitAsync(s_limit, TestContext.Current.CancellationToken);
        cancel.Cancel();
        await AssertCancelled(task, cancel.Token);
        Assert.Equal(0, output.Written);
    }

    /// <summary>Reverse has no output before the input ends, so everything is encoded and written after the main loop. Nothing follows the cancelled write.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelsWhileTheOutputIsCompleted(bool asynchronous)
    {
        using var cancel = new CancellationTokenSource();
        using var input = File.OpenRead(Clip);
        int writes = 0;
        var output = new AsyncOnly(new MemoryStream()) { Writing = (_, _) => { if (++writes == 2) cancel.Cancel(); return Task.CompletedTask; } };
        var job = Media.From(input).To(output, Container.Matroska, o => o.NoAudio().Video(v => v.Codec(VideoCodec.Ffv1).Filter(static f => f.Filter("reverse"))));
        await AssertCancelled(Start(job, asynchronous, cancel.Token), cancel.Token);
        Assert.Equal(2, writes);
    }

    /// <summary>The only time an output is read is when the index moves to the front.</summary>
    [Fact]
    public async Task CancelsWhileTheIndexMoves()
    {
        using var cancel = new CancellationTokenSource();
        using var data = new MemoryStream();
        int reads = 0;
        var output = new AsyncOnly(data, seekable: true) { Reading = (_, _) => { reads++; cancel.Cancel(); return Task.CompletedTask; } };
        var task = Media.From(Clip).To(output, Container.Mp4, o => o.NoAudio().Video(v => v.Codec(VideoCodec.Mpeg4)).FastStart()).RunAsync(cancel.Token);
        await AssertCancelled(task, cancel.Token);
        Assert.Equal(1, reads);
    }

    /// <summary>A socket that is closed by the token reports an error of its own.</summary>
    [Fact]
    public async Task ErrorsOfCancelledStreamsAreCancellation()
    {
        using var cancel = new CancellationTokenSource();
        using var file = File.OpenRead(Clip);
        var input = new AsyncOnly(file) { Reading = (n, _) => { if (n == 0) return Task.CompletedTask; cancel.Cancel(); throw new IOException("closed"); } };
        await AssertCancelled(Media.From(input).ToNothing().RunAsync(cancel.Token), cancel.Token);
        file.Position = 0;
        input = new AsyncOnly(file) { Reading = static (n, _) => n == 0 ? Task.CompletedTask : throw new IOException("closed") };
        await Assert.ThrowsAsync<MediaException>(() => Media.From(input).ToNothing().RunAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FilesAreClosedAfterwards(bool asynchronous)
    {
        using var cancel = new CancellationTokenSource();
        string file = Path.Combine(_dir, "part.mkv");
        var job = Media.From(Sources.TestPattern(320, 180)).To(file, o => o.Video(v => v.Codec(VideoCodec.Ffv1))).OnProgress(_ => cancel.Cancel());
        await AssertCancelled(Start(job, asynchronous, cancel.Token), cancel.Token);
        Assert.True(File.Exists(file));
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    [Fact]
    public void ACancelledTokenStartsNothing()
    {
        string file = Path.Combine(_dir, "none.mkv");
        var job = Media.From(Clip).To(file);
        var cancelled = new CancellationToken(true);
        Assert.True(job.RunAsync(cancelled).IsCanceled);
        Assert.Throws<OperationCanceledException>(() => job.Run(cancelled));
        Assert.False(File.Exists(file));
    }
}
