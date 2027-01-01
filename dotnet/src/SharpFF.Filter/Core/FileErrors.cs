using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>Errors of the files that filters read and write. The cause stays attached: it decides the exit status (ENOENT, EACCES, EIO).</summary>
internal static class FileErrors
{
    /// <summary>Also the exceptions for names that cannot exist, such as an empty one.</summary>
    public static bool Is(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    /// <param name="file">If this is a directory, the error is <paramref name="directory"/>: what C says depends on how it reads (fopen, av_file_map) or writes the file.</param>
    public static SharpFFException Of(string message, Exception e, string? file = null, ErrorCode directory = ErrorCode.IsDirectory) => e is UnauthorizedAccessException && Directory.Exists(file)
        ? new(directory, $"{message}: Is a directory") : new(ErrorCode.InvalidArgument, $"{message}: {e.Message}", e is ArgumentException or NotSupportedException ? new FileNotFoundException(e.Message) : e);
}
