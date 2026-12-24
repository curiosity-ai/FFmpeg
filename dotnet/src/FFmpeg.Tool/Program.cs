// ffmpeg-net: fftools/ffmpeg and ffprobe on top of the port.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;

[assembly: InternalsVisibleTo("FFmpeg.Tests")]

namespace FFmpeg.Tool;

public static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            if (args.Length > 0 && args[0] == "bench") return Bench.Run(args.AsSpan(1));
            if (args.Length > 0 && args[0] == "list") return ComponentList.Run(args.AsSpan(1));
            if (args.Length > 0 && args[0] == "sweep") return Sweep.Run(args.AsSpan(1));
            if (args.Length > 0 && args[0] == "probe")
            {
                using var stdout = Console.OpenStandardOutput();
                return Probe.Run(args.AsSpan(1), stdout);
            }
            if (args.Length > 0 && args[0] == "codecs")
            {
                LavfiDemuxer.Register();
                foreach (var d in CodecRegistry.Decoders) Console.WriteLine($"D {d.Name}");
                foreach (var e in CodecRegistry.Encoders) Console.WriteLine($"E {e.Name}");
                foreach (var d in SubtitleRegistry.Decoders) Console.WriteLine($"D {d.Name}");
                foreach (var e in SubtitleRegistry.Encoders) Console.WriteLine($"E {e.Name}");
                foreach (var f in FormatRegistry.Demuxers) Console.WriteLine($"< {f.Name}");
                foreach (var f in FormatRegistry.Muxers) Console.WriteLine($"> {f.Name}");
                return 0;
            }
            return Transcoder.Run(ToolOptions.Parse(args));
        }
        catch (Exception e) when (ExitCode(e) is not 0 and var code)
        {
            if (Log.Level != LogLevel.Quiet) Console.Error.WriteLine($"Error: {e.Message}");
            return code;
        }
    }

    /// <summary>The exit status of ffmpeg for an error: the low byte of the negative AVERROR code. 0 when the exception is a bug.</summary>
    internal static int ExitCode(Exception e) => e switch
    {
        FFmpegException { InnerException: (IOException or UnauthorizedAccessException) and var inner } => ExitCode(inner),
        FFmpegException f => f.Code switch
        {
            ErrorCode.InvalidData => 183, ErrorCode.NotSupported => 176, ErrorCode.InvalidArgument => 234, ErrorCode.IO => 251, ErrorCode.Bug => 190, ErrorCode.EndOfFile => 187,
            ErrorCode.NotImplemented => 218, ErrorCode.OperationNotSupported => 161, ErrorCode.OutOfRange => 222, ErrorCode.Failed => 255, ErrorCode.IsDirectory => 235,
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
