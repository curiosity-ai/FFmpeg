using FFmpeg.Fluent;

namespace FFmpeg.Tests;

/// <summary>MP4 files with their index at the end from streams that cannot seek, and InputOptions.Buffered.</summary>
public sealed class FluentBufferedTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ffnet-buffered").FullName;
    private static readonly byte[] s_clip = File.ReadAllBytes(Reference.Media("buffered-clip.mp4", "-f lavfi -i testsrc2=s=320x180:r=25:d=2 -f lavfi -i sine=f=440:d=2 -c:v mpeg4 -c:a aac"));
    private static string Sound => Reference.Media("buffered-sound.m4a", "-f lavfi -i sine=f=440:d=20 -c:a aac");

    public void Dispose() => Directory.Delete(_dir, true);

    /// <summary>Only goes forward and only works asynchronously. The hook gets the number of bytes read so far.</summary>
    private sealed class Upload(byte[] data, Action<long>? reading = null, bool synchronous = false) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => synchronous ? Next(buffer.AsSpan(offset, count)) : throw new InvalidOperationException("Synchronous operations are disallowed.");
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return Next(buffer.Span);
        }

        private int Next(Span<byte> buffer)
        {
            reading?.Invoke(_pos);
            int n = Math.Min(Math.Min(buffer.Length, 10_000), data.Length - _pos);
            data.AsSpan(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }
    }

    private static async Task<byte[]> Convert(Stream input, Action<InputOptions>? configure = null, Action? progress = null)
    {
        var output = new MemoryStream();
        await Media.From(input, configure).To(output, Container.Matroska, o => o.Video(v => v.Codec(VideoCodec.Ffv1)).Option("fflags", "+bitexact"))
            .OnProgress(_ => progress?.Invoke()).RunAsync(TestContext.Current.CancellationToken);
        return output.ToArray();
    }

    /// <summary>With sound alone C, and the tool, write an empty file without an error.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnIndexAtTheEndIsAClearError(bool picture)
    {
        var data = picture ? s_clip : File.ReadAllBytes(Sound);
        foreach (bool copy in (bool[])[true, false])
        {
            var job = Media.From(new Upload(data)).To(new MemoryStream(), Container.Matroska, o => { if (copy) o.CopyStreams(); });
            var e = await Assert.ThrowsAsync<MediaException>(() => job.RunAsync(TestContext.Current.CancellationToken));
            Assert.Equal(MediaError.NotSupported, e.Error);
            Assert.Contains("Buffered()", e.Message);
        }
    }

    /// <summary>As in C, a file that fits into the buffer of the reader needs neither.</summary>
    [Fact]
    public async Task SmallFilesWorkWithoutBuffered()
    {
        var data = File.ReadAllBytes(Reference.Media("buffered-small.mp4", "-f lavfi -i testsrc2=s=96x64:r=25:d=1 -f lavfi -i sine=f=440:d=1 -c:v mpeg4 -c:a aac"));
        Assert.InRange(data.Length, 1000, 65536);
        Assert.Equal(await Convert(new MemoryStream(data)), await Convert(new Upload(data)));
    }

    /// <summary>The check must not refuse what works: the index at the front, and fragments.</summary>
    [Theory]
    [InlineData("+faststart")]
    [InlineData("+frag_keyframe+empty_moov")]
    [InlineData("+frag_keyframe")]
    public async Task OtherLayoutsNeedNoBuffer(string flags)
    {
        var data = File.ReadAllBytes(Reference.Media($"buffered{flags}.mp4", $"-f lavfi -i testsrc2=s=320x180:r=25:d=2 -f lavfi -i sine=f=440:d=2 -c:v mpeg4 -c:a aac -movflags {flags}"));
        var output = new MemoryStream();
        var r = await Media.From(new Upload(data)).To(output, Container.Matroska, o => o.CopyStreams()).RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal(50, r.VideoFrames);
    }

    [Fact]
    public async Task SmallInputsStayInMemory()
    {
        var expected = await Convert(new MemoryStream(s_clip));
        int files = 0;
        Assert.Equal(expected, await Convert(new Upload(s_clip), i => i.Buffered(s_clip.Length, _dir), () => files += Directory.GetFiles(_dir).Length));
        Assert.Equal(expected, await Convert(new Upload(s_clip), static i => i.Buffered()));
        Assert.Equal(0, files);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task LargeInputsGoToAFileThatIsDeleted(int threshold)
    {
        if (threshold < 0) threshold = s_clip.Length - 1;
        int files = 0;
        string? name = null;
        var actual = await Convert(new Upload(s_clip), i => i.Buffered(threshold, _dir), () => { files = Math.Max(files, Directory.GetFiles(_dir).Length); name ??= Directory.GetFiles(_dir).FirstOrDefault(); });
        Assert.Equal(await Convert(new MemoryStream(s_clip)), actual);
        Assert.Equal(1, files);
        Assert.StartsWith("ffmpeg-fluent-", Path.GetFileName(name));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void WorksWithSynchronousRun()
    {
        var output = new MemoryStream();
        var r = Media.From(new Upload(s_clip, synchronous: true), i => i.Buffered(1000, _dir)).To(output, Container.Matroska).Run();
        Assert.Equal(50, r.VideoFrames);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    /// <summary>Things that also need to go back.</summary>
    [Fact]
    public async Task SeeksInWhatIsBuffered()
    {
        var r = await Media.From(new Upload(s_clip), static i => i.Buffered().SeekFromEnd(TimeSpan.FromSeconds(1))).ToNothing(static o => o.NoAudio()).RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal(25, r.VideoFrames);
        r = await Media.From(new Upload(s_clip), static i => i.Buffered().Loop(1)).ToNothing(static o => o.NoAudio()).RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal(100, r.VideoFrames);
    }

    [Fact]
    public async Task StreamsThatCanSeekAreNotCopied()
    {
        int files = 0;
        await Convert(new MemoryStream(s_clip), i => i.Buffered(0, _dir), () => files += Directory.GetFiles(_dir).Length);
        Assert.Equal(0, files);
    }

    [Fact]
    public async Task NothingStaysAfterCancellationOrAnError()
    {
        using var cancel = new CancellationTokenSource();
        int files = 0;
        var input = new Upload(s_clip, n => { if (n < 50_000) return; files = Directory.GetFiles(_dir).Length; cancel.Cancel(); });
        var e = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Media.From(input, i => i.Buffered(1000, _dir)).ToNothing().RunAsync(cancel.Token));
        Assert.Equal(cancel.Token, e.CancellationToken);
        Assert.Equal(1, files);
        Assert.Empty(Directory.GetFiles(_dir));

        input = new Upload(s_clip, static n => { if (n >= 50_000) throw new IOException("connection lost"); });
        var error = await Assert.ThrowsAsync<MediaException>(() => Media.From(input, i => i.Buffered(1000, _dir)).ToNothing().RunAsync(TestContext.Current.CancellationToken));
        Assert.Equal(MediaError.InputOutput, error.Error);
        Assert.Empty(Directory.GetFiles(_dir));

        await Assert.ThrowsAsync<MediaException>(() => Media.From(new Upload([.. new byte[5000]]), i => i.Buffered(1000, _dir)).ToNothing().RunAsync(TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task WrongArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(static () => Media.From(new MemoryStream(), static i => i.Buffered(-1)));
        Assert.Throws<ArgumentException>(static () => Media.From(new MemoryStream(), static i => i.Buffered(tempFolder: " ")));
        await Assert.ThrowsAsync<MediaException>(() => Media.From(new Upload(s_clip), i => i.Buffered(0, Path.Combine(_dir, "missing"))).ToNothing().RunAsync(TestContext.Current.CancellationToken));
    }
}
