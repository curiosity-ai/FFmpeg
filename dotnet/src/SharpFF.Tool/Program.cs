// sff: fftools/ffmpeg and ffprobe on top of the port.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Transcode;
using SharpFF.Util;

[assembly: InternalsVisibleTo("SharpFF.Tests")]

namespace SharpFF.Tool;

public static class Program
{
    public static int Main(string[] args)
    {
        if (Environment.GetEnvironmentVariable("SHARPFF_NO_HEVC") is null) HevcCodec.Register();
#if GPL_FILTERS
        if (Environment.GetEnvironmentVariable("SHARPFF_NO_GPL") is null) Filter.GplFilters.Register();
#endif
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
        catch (Exception e) when (ExitStatus.Of(e) is not 0 and var code)
        {
            if (Log.Level != LogLevel.Quiet) Console.Error.WriteLine($"Error: {e.Message}");
            return code;
        }
    }
}
