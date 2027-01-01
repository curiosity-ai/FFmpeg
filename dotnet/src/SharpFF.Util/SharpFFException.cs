namespace SharpFF.Util;

public enum ErrorCode
{
    InvalidData, EndOfFile, NotSupported, InvalidArgument, IO,
    DecoderNotFound, EncoderNotFound, DemuxerNotFound, MuxerNotFound, FilterNotFound, StreamNotFound, OptionNotFound, ProtocolNotFound,
    Bug,
    /// <summary>ENOSYS, ERANGE, EPERM (what "return -1" means), ENOTSUP and EISDIR.</summary>
    NotImplemented, OutOfRange, Failed, OperationNotSupported, IsDirectory,
    /// <summary>The program does not allow this codec.</summary>
    CodecBlocked,
    /// <summary>ENOMEM, which damaged files cause with sizes that no packet can have.</summary>
    NoMemory,
    /// <summary>AVERROR_UNKNOWN.</summary>
    Unknown,
    /// <summary>AVERROR_EXPERIMENTAL and EFBIG.</summary>
    Experimental, FileTooLarge,
    /// <summary>EBADF.</summary>
    BadDescriptor,
    /// <summary>ENODEV: a directory where a file is mapped.</summary>
    NoDevice,
}

/// <summary>Library error. Use <see cref="InvalidData"/> for corrupt input. Never throw in a per-block/per-sample hot path of valid streams.</summary>
public sealed class SharpFFException(ErrorCode code, string message, Exception? inner = null) : Exception(message, inner)
{
    public ErrorCode Code { get; } = code;
    public static SharpFFException InvalidData(string message) => new(ErrorCode.InvalidData, message);
    public static SharpFFException NotSupported(string message) => new(ErrorCode.NotSupported, message);
    public static SharpFFException InvalidArgument(string message) => new(ErrorCode.InvalidArgument, message);
    /// <summary>ERANGE: what the option parser returns for a number outside the limits of an option.</summary>
    public static SharpFFException OutOfRange(string message) => new(ErrorCode.OutOfRange, message);
}

public enum LogLevel { Quiet, Error, Warning, Info, Verbose, Debug }

/// <summary>Minimal av_log. Check <see cref="IsEnabled"/> before formatting on hot paths.</summary>
public static class Log
{
    public static LogLevel Level { get; set; } = LogLevel.Warning;
    public static Action<LogLevel, string> Sink { get; set; } = static (_, m) => Console.Error.WriteLine(m);

    private sealed record Scope(LogLevel Level, Action<LogLevel, string> Sink);
    private static readonly AsyncLocal<Scope?> s_scope = new();
    /// <summary>Whether <see cref="Capture"/> was ever used; without it nothing looks for a scope.</summary>
    private static bool s_scoped;

    /// <summary>Sends the messages of the current thread and of what it starts to another sink until the result is disposed.</summary>
    public static IDisposable Capture(LogLevel level, Action<LogLevel, string> sink)
    {
        s_scoped = true;
        var r = new Restore(s_scope.Value);
        s_scope.Value = new(level, sink);
        return r;
    }
    private sealed class Restore(Scope? before) : IDisposable { public void Dispose() => s_scope.Value = before; }

    public static bool IsEnabled(LogLevel l) => l <= (s_scoped && s_scope.Value is { } s ? s.Level : Level);
    public static void Write(LogLevel l, string message)
    {
        if (!IsEnabled(l)) return;
        (s_scoped && s_scope.Value is { } s ? s.Sink : Sink)(l, message);
    }
    public static void Error(string m) => Write(LogLevel.Error, m);
    public static void Warn(string m) => Write(LogLevel.Warning, m);
    public static void Verbose(string m) => Write(LogLevel.Verbose, m);
}
