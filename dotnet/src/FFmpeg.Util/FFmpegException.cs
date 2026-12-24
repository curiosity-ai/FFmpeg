namespace FFmpeg.Util;

public enum ErrorCode
{
    InvalidData, EndOfFile, NotSupported, InvalidArgument, IO,
    DecoderNotFound, EncoderNotFound, DemuxerNotFound, MuxerNotFound, FilterNotFound, StreamNotFound, OptionNotFound, ProtocolNotFound,
    Bug,
    /// <summary>ENOSYS, ERANGE, EPERM (what "return -1" means), ENOTSUP and EISDIR.</summary>
    NotImplemented, OutOfRange, Failed, OperationNotSupported, IsDirectory,
}

/// <summary>Library error. Use <see cref="InvalidData"/> for corrupt input. Never throw in a per-block/per-sample hot path of valid streams.</summary>
public sealed class FFmpegException(ErrorCode code, string message, Exception? inner = null) : Exception(message, inner)
{
    public ErrorCode Code { get; } = code;
    public static FFmpegException InvalidData(string message) => new(ErrorCode.InvalidData, message);
    public static FFmpegException NotSupported(string message) => new(ErrorCode.NotSupported, message);
    public static FFmpegException InvalidArgument(string message) => new(ErrorCode.InvalidArgument, message);
    /// <summary>ERANGE: what the option parser returns for a number outside the limits of an option.</summary>
    public static FFmpegException OutOfRange(string message) => new(ErrorCode.OutOfRange, message);
}

public enum LogLevel { Quiet, Error, Warning, Info, Verbose, Debug }

/// <summary>Minimal av_log. Check <see cref="IsEnabled"/> before formatting on hot paths.</summary>
public static class Log
{
    public static LogLevel Level { get; set; } = LogLevel.Warning;
    public static Action<LogLevel, string> Sink { get; set; } = static (_, m) => Console.Error.WriteLine(m);
    public static bool IsEnabled(LogLevel l) => l <= Level;
    public static void Write(LogLevel l, string message) { if (IsEnabled(l)) Sink(l, message); }
    public static void Error(string m) => Write(LogLevel.Error, m);
    public static void Warn(string m) => Write(LogLevel.Warning, m);
    public static void Verbose(string m) => Write(LogLevel.Verbose, m);
}
