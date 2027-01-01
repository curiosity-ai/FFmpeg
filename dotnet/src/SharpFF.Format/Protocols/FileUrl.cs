// Port of libavformat/file.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Format.Protocols;

/// <summary>The options of the protocols file, pipe and fd.</summary>
internal readonly struct FileUrlOptions
{
    public readonly bool Keep, Follow, Streamed;
    public readonly int BlockSize = int.MaxValue, Descriptor = -1;

    public FileUrlOptions(string protocol, UrlOptions? o)
    {
        if (o is null) return;
        BlockSize = (int)o.Number("blocksize", int.MaxValue, 1, int.MaxValue);
        if (protocol != "file")
        {
            Descriptor = (int)o.Number("fd", -1, -1, int.MaxValue);
            return;
        }
        Keep = !o.Flag("truncate", true);
        Follow = o.Number("follow", 0, 0, 1) != 0;
        Streamed = o.Number("seekable", -1, -1, 0) == 0;
        o.Number("pkt_size", 0, 0, int.MaxValue); // the size of the buffer, which the result does not show
    }

    /// <summary>Nothing differs from a plain file.</summary>
    public bool Plain => !Follow && !Streamed && BlockSize is 0 or int.MaxValue;
}

internal static class FileUrl
{
    public static Stream OpenFile(string path, bool write, in FileUrlOptions o)
    {
        if (Directory.Exists(path)) throw new SharpFFException(ErrorCode.IsDirectory, $"{path}: Is a directory");
        if (path.Length == 0) throw new FileNotFoundException("No such file or directory");
        var f = write ? new FileStream(path, o.Keep ? FileMode.OpenOrCreate : FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite, 1)
            : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.SequentialScan);
        return o.Plain ? f : new FileUrlStream(f, o, !o.Streamed && f.CanSeek, true);
    }

    /// <summary>pipe_open: never seekable, also when the standard input is a file.</summary>
    public static Stream OpenPipe(string rest, bool write, in FileUrlOptions o)
    {
        int fd = o.Descriptor;
        if (fd < 0)
        {
            fd = write ? 1 : 0;
            if (rest.Length > 0 && !int.TryParse(rest, System.Globalization.NumberStyles.AllowLeadingSign | System.Globalization.NumberStyles.AllowLeadingWhite, System.Globalization.CultureInfo.InvariantCulture, out fd))
                throw SharpFFException.InvalidArgument($"pipe:{rest}: not a file descriptor");
        }
        var s = Handle(fd, write, false);
        return o.Plain && !s.CanSeek && s is not FileStream ? s : new FileUrlStream(s, o, false, false);
    }

    /// <summary>fd_open: a file that is redirected to the standard input can be searched, unlike with the pipe protocol.</summary>
    public static Stream OpenDescriptor(string rest, bool write, in FileUrlOptions o)
    {
        if (rest.Length > 0) throw SharpFFException.InvalidArgument("Doesn't support pass file descriptor via URL, please set it via -fd {num}");
        var s = Handle(o.Descriptor >= 0 ? o.Descriptor : write ? 1 : 0, write, true);
        return o.Plain ? s : new FileUrlStream(s, o, s.CanSeek, true);
    }

    private static Stream Handle(int fd, bool write, bool seek)
    {
        if (!OperatingSystem.IsWindows() && (seek || fd > 2 || fd < 0 || write != fd > 0))
        {
            FileStream? f = null;
            try { f = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(fd, false), write ? FileAccess.Write : FileAccess.Read, 1); }
            catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { } // another kind of handle
            if (f is not null && (f.CanSeek || fd > 2)) return f;
            f?.Dispose();
        }
        return (fd, write) switch
        {
            (0, false) => Console.OpenStandardInput(),
            (1, true) => Console.OpenStandardOutput(),
            (2, true) => Console.OpenStandardError(),
            _ => throw new SharpFFException(ErrorCode.BadDescriptor, "Bad file descriptor"),
        };
    }
}

/// <summary>A file, pipe or descriptor with options that change how it is read or written.</summary>
internal sealed class FileUrlStream(Stream inner, in FileUrlOptions o, bool seekable, bool hasSeek) : UrlStream
{
    private readonly int _block = Math.Max(o.BlockSize, 1);
    private readonly bool _follow = o.Follow;
    private readonly CancellationToken _cancel = IOCancellation.Current;

    public override bool CanWrite => inner.CanWrite;
    public override bool CanSeek => seekable;
    public override long Size => _follow || !hasSeek ? -1 : inner.CanSeek ? inner.Length : 0;

    public override bool TrySeek(long pos)
    {
        if (!hasSeek || !inner.CanSeek) return false;
        inner.Position = pos;
        return true;
    }

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length > _block) buffer = buffer[.._block];
        while (true)
        {
            int n = inner.Read(buffer);
            if (n > 0 || !_follow) return n;
            // the file is still being written: only the program ends this
            _cancel.ThrowIfCancellationRequested();
            Thread.Sleep(1);
        }
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        for (; buffer.Length > _block; buffer = buffer[_block..]) inner.Write(buffer[.._block]);
        inner.Write(buffer);
    }

    public override void Flush() => inner.Flush();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); }
}
