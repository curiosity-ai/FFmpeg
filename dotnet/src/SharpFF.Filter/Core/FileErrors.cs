using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>Errors of the files that filters read and write. The cause stays attached: it decides the exit status (ENOENT, EACCES, EIO).</summary>
internal static class FileErrors
{
    /// <summary>Also the exceptions for names that cannot exist, such as an empty one.</summary>
    public static bool Is(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    public static SharpFFException Of(string message, Exception e) =>
        new(ErrorCode.InvalidArgument, $"{message}: {e.Message}", e is ArgumentException or NotSupportedException ? new FileNotFoundException(e.Message) : e);
}
