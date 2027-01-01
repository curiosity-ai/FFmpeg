using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>What ffmpeg returns to the shell.</summary>
internal static class ExitStatus
{
    /// <summary>The exit status of ffmpeg for an error: the low byte of the negative AVERROR code. 0 when the exception is a bug.</summary>
    public static int Of(Exception e) => e switch
    {
        SharpFFException { InnerException: (IOException or UnauthorizedAccessException) and var inner } => Of(inner),
        SharpFFException f => f.Code switch
        {
            ErrorCode.InvalidData => 183, ErrorCode.NotSupported => 176, ErrorCode.InvalidArgument => 234, ErrorCode.IO => 251, ErrorCode.Bug => 190, ErrorCode.EndOfFile => 187,
            ErrorCode.NotImplemented => 218, ErrorCode.OperationNotSupported => 161, ErrorCode.OutOfRange => 222, ErrorCode.Failed => 255, ErrorCode.IsDirectory => 235, ErrorCode.NoDevice => 237, ErrorCode.NoMemory => 244, ErrorCode.Unknown => 171, ErrorCode.Experimental => 88, ErrorCode.FileTooLarge => 229, ErrorCode.BadDescriptor => 247,
            _ => 8, // the *_NOT_FOUND codes end with the same byte
        },
        FileExistsException => 239,
        FileNotFoundException or DirectoryNotFoundException => 254,
        UnauthorizedAccessException => 243,
        IOException => 251,
        FormatException or OverflowException => 234, // an option value that is not a number
        _ => 0,
    };
}
