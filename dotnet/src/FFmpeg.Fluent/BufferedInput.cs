using System.Buffers;

namespace FFmpeg.Fluent;

/// <summary>A copy of a stream that cannot seek: in memory while it is small, in a file that is deleted when it is closed otherwise.</summary>
internal static class BufferedInput
{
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
}
