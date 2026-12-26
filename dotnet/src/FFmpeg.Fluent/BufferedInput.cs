using System.Buffers;

namespace FFmpeg.Fluent;

/// <summary>A copy of a stream that cannot seek: in memory while it is small, in a file that is deleted when it is closed otherwise.</summary>
internal static class BufferedInput
{
    public const int DefaultThreshold = 64 * 1024 * 1024;

    public static void Check(int threshold, string? folder)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(threshold, "memoryThreshold");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(threshold, Array.MaxLength, "memoryThreshold");
        if (folder is not null) ArgumentException.ThrowIfNullOrWhiteSpace(folder, "tempFolder");
    }

    /// <summary>For <see cref="Media.Buffer"/>: the copy, or the stream itself when it can seek, behind something that does not close it.</summary>
    public static Stream Open(Stream source, int threshold, string? folder, bool asynchronous, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source.CanSeek) return new Borrowed(source);
        try { return Copy(asynchronous ? new CallerStream(source, token) : source, threshold, folder, token); }
        catch (Exception e) when (Work.IsCancellation(e, token)) { throw Work.Cancelled(e, token); }
    }

    /// <summary>Reads the whole stream. The result starts at its first byte.</summary>
    /// <param name="source">Is not closed.</param>
    /// <param name="threshold">The most bytes that are kept in memory.</param>
    /// <param name="folder">Where the file goes; null for the folder of the system.</param>
    /// <param name="token">Ends the copy; nothing is left behind.</param>
    public static Stream Copy(Stream source, int threshold, string? folder, CancellationToken token)
    {
        Stream copy = new MemoryStream();
        var block = ArrayPool<byte>.Shared.Rent(1 << 17);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int n = source.Read(block);
                if (n <= 0) break;
                if (copy is MemoryStream memory && memory.Length + n > threshold)
                {
                    copy = CreateFile(folder);
                    memory.WriteTo(copy);
                    memory.Dispose();
                }
                copy.Write(block, 0, n);
            }
            copy.Position = 0;
            return copy;
        }
        catch
        {
            copy.Dispose();
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(block); }
    }

    private static FileStream CreateFile(string? folder)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, BufferSize = 0, Options = FileOptions.DeleteOnClose,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; // the folder may be shared
        return new(Path.Combine(folder ?? Path.GetTempPath(), "ffmpeg-fluent-" + Path.GetRandomFileName()), options);
    }

    /// <summary>A stream of the program that stays open.</summary>
    private sealed class Borrowed(Stream stream) : Stream
    {
        private bool _closed;
        private Stream Inner => _closed ? throw new ObjectDisposedException(nameof(Stream)) : stream;

        public override bool CanRead => !_closed && stream.CanRead;
        public override bool CanSeek => !_closed && stream.CanSeek;
        public override bool CanWrite => false;
        public override long Length => Inner.Length;
        public override long Position { get => Inner.Position; set => Inner.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => Inner.Seek(offset, origin);
        public override int Read(byte[] buffer, int offset, int count) => Inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => Inner.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => Inner.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }
        protected override void Dispose(bool disposing) => _closed = true;
    }
}
