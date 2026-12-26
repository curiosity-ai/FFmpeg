using FFmpeg.Transcode;
using FFmpeg.Util;

namespace FFmpeg.Fluent;

/// <summary>How far a job is.</summary>
/// <param name="Time">The end of what was written so far.</param>
/// <param name="Expected">How long the output will probably be; null when the inputs do not say it. Filters that change the speed are not considered.</param>
/// <param name="VideoFrames">Pictures in the first output.</param>
/// <param name="Bytes">Size of the streams in all outputs.</param>
/// <param name="Elapsed">Since the start.</param>
public sealed record MediaProgress(TimeSpan Time, TimeSpan? Expected, long VideoFrames, long Bytes, TimeSpan Elapsed)
{
    /// <summary>0 to 100; null when the length is not known.</summary>
    public double? Percent => Expected is { Ticks: > 0 } e ? Math.Clamp(100.0 * Time.Ticks / e.Ticks, 0, 100) : null;
    /// <summary>Seconds of output for each second of work.</summary>
    public double Speed => Elapsed.Ticks > 0 ? (double)Time.Ticks / Elapsed.Ticks : 0;
}

/// <summary>What a job has done.</summary>
/// <param name="Duration">Length of the longest output.</param>
/// <param name="VideoFrames">Pictures in the first output.</param>
/// <param name="Bytes">Size of the streams in all outputs, without the containers.</param>
/// <param name="Elapsed">Time it took.</param>
/// <param name="Messages">What was logged.</param>
public sealed record MediaResult(TimeSpan Duration, long VideoFrames, long Bytes, TimeSpan Elapsed, IReadOnlyList<MediaMessage> Messages);

/// <summary>Importance of a message.</summary>
public enum MediaLogLevel
{
    /// <summary>Nothing is logged.</summary>
    Quiet,
    /// <summary>Something is wrong.</summary>
    Error,
    /// <summary>Something may be wrong.</summary>
    Warning,
    /// <summary>What filters such as volumedetect report.</summary>
    Info,
    /// <summary>More details.</summary>
    Verbose,
    /// <summary>For looking for errors in the library.</summary>
    Debug,
}

/// <summary>A message of the log.</summary>
/// <param name="Level">Its importance.</param>
/// <param name="Text">What it says.</param>
public sealed record MediaMessage(MediaLogLevel Level, string Text);

/// <summary>Kinds of errors.</summary>
public enum MediaError
{
    /// <summary>Anything else.</summary>
    Failed,
    /// <summary>The input is damaged or of an unknown format.</summary>
    InvalidData,
    /// <summary>An option or a combination of options is wrong.</summary>
    InvalidArgument,
    /// <summary>The port, or FFmpeg itself, cannot do it.</summary>
    NotSupported,
    /// <summary>There is no codec, format or filter with this name.</summary>
    UnknownComponent,
    /// <summary>An input file does not exist.</summary>
    FileNotFound,
    /// <summary>An output file exists; see <see cref="MediaJob.Overwrite"/>.</summary>
    FileExists,
    /// <summary>Reading or writing failed.</summary>
    InputOutput,
    /// <summary>The codec was blocked with <see cref="MediaPatents"/>.</summary>
    CodecBlocked,
}

/// <summary>A job or a probe has failed.</summary>
public sealed class MediaException : Exception
{
    internal MediaException(string message, MediaError error, IReadOnlyList<string> arguments, IReadOnlyList<MediaMessage> messages, Exception? inner) : base(message, inner) =>
        (Error, Arguments, Messages) = (error, arguments, messages);

    /// <summary>Kind of the error.</summary>
    public MediaError Error { get; }
    /// <summary>The job as arguments of the ffmpeg program.</summary>
    public IReadOnlyList<string> Arguments { get; }
    /// <summary>What was logged before.</summary>
    public IReadOnlyList<MediaMessage> Messages { get; }
}

internal static class MediaErrors
{
    public static MediaError Of(Exception e) => e switch
    {
        FFmpegException { InnerException: (IOException or UnauthorizedAccessException) and var inner } => Of(inner),
        FFmpegException f => f.Code switch
        {
            ErrorCode.InvalidData or ErrorCode.EndOfFile => MediaError.InvalidData,
            ErrorCode.InvalidArgument or ErrorCode.OutOfRange => MediaError.InvalidArgument,
            ErrorCode.NotSupported or ErrorCode.NotImplemented or ErrorCode.OperationNotSupported => MediaError.NotSupported,
            ErrorCode.IO or ErrorCode.IsDirectory => MediaError.InputOutput,
            ErrorCode.Bug or ErrorCode.Failed => MediaError.Failed,
            ErrorCode.CodecBlocked => MediaError.CodecBlocked,
            _ => MediaError.UnknownComponent,
        },
        FileExistsException => MediaError.FileExists,
        FileNotFoundException or DirectoryNotFoundException => MediaError.FileNotFound,
        IOException or UnauthorizedAccessException => MediaError.InputOutput,
        FormatException or OverflowException => MediaError.InvalidArgument,
        _ => MediaError.Failed,
    };
}
