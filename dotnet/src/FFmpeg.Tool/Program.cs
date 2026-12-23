// ffmpeg-net: a small subset of fftools/ffmpeg used to validate the port against the C tool.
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
        catch (FFmpegException e)
        {
            Console.Error.WriteLine($"Error: {e.Message}");
            return 1;
        }
        catch (IOException e)
        {
            Console.Error.WriteLine($"Error: {e.Message}");
            return 1;
        }
    }
}

/// <summary>Command line: [input options] -i FILE [output options] OUT. Same option names as ffmpeg.</summary>
public sealed class ToolOptions
{
    public string Input = "", Output = "-";
    public string? InputFormat, OutputFormat;
    public CodecOptions InputOptions = [], OutputOptions = [];
    public string? VideoCodec, AudioCodec, SubtitleCodec, VideoFilter, AudioFilter;
    public string? InputVideoCodec, InputAudioCodec, InputSubtitleCodec;
    /// <summary>key=value of the -metadata options.</summary>
    public readonly List<string> Metadata = [];
    public List<string> Maps = [];
    public bool NoVideo, NoAudio, NoSubtitle, SubtitleCodecSet, CopyInitialNonKeyFrames;
    public PixelFormat PixelFormat = PixelFormat.None;
    public SampleFormat SampleFormat = SampleFormat.None;
    public int SampleRate, Channels;
    public string? ChannelLayout;
    public long MaxVideoFrames = long.MaxValue;

    public static ToolOptions Parse(ReadOnlySpan<string> a)
    {
        var o = new ToolOptions();
        bool afterInput = false;
        for (int i = 0; i < a.Length; i++)
        {
            string s = a[i];
            if (s.Length < 2 || s[0] != '-') { o.Output = s; continue; }
            string Next(ReadOnlySpan<string> x) => ++i < x.Length ? x[i] : throw FFmpegException.InvalidArgument($"missing argument for {s}");
            var opts = afterInput ? o.OutputOptions : o.InputOptions;
            switch (s)
            {
                case "-i": o.Input = Next(a); afterInput = true; break;
                case "-y" or "-hide_banner" or "-nostdin" or "-copyts" or "-n": break;
                case "-v" or "-loglevel":
                    Log.Level = Next(a) switch { "quiet" => LogLevel.Quiet, "error" or "fatal" => LogLevel.Error, "warning" => LogLevel.Warning, "info" => LogLevel.Info, "verbose" => LogLevel.Verbose, _ => LogLevel.Debug };
                    break;
                case "-f": if (afterInput) o.OutputFormat = Next(a); else o.InputFormat = Next(a); break;
                case "-map": o.Maps.Add(Next(a)); break;
                case "-metadata": o.Metadata.Add(Next(a)); break;
                case "-copyinkf": o.CopyInitialNonKeyFrames = true; break;
                case "-vn": o.NoVideo = true; break;
                case "-an": o.NoAudio = true; break;
                case "-sn": o.NoSubtitle = true; break;
                case "-dn": break;
                case "-c" or "-codec": o.VideoCodec = o.AudioCodec = o.SubtitleCodec = Next(a); break;
                case "-c:v" or "-vcodec": if (afterInput) o.VideoCodec = Next(a); else opts["video_codec"] = o.InputVideoCodec = Next(a); break;
                case "-c:a" or "-acodec": if (afterInput) o.AudioCodec = Next(a); else o.InputAudioCodec = Next(a); break;
                case "-c:s" or "-scodec": if (afterInput) (o.SubtitleCodec, o.SubtitleCodecSet) = (Next(a), true); else o.InputSubtitleCodec = Next(a); break;
                case "-fix_sub_duration": opts["fix_sub_duration"] = "1"; break;
                case "-pix_fmt":
                    if (afterInput) o.PixelFormat = PixelFormats.FromName(Next(a)); else opts["pixel_format"] = Next(a);
                    break;
                case "-noautoscale": opts["autoscale"] = "0"; break;
                case "-autoscale": opts["autoscale"] = Next(a); break;
                case "-sample_fmt": o.SampleFormat = SampleFormats.FromName(Next(a)); break;
                case "-ar": if (afterInput) o.SampleRate = int.Parse(Next(a)); else opts["sample_rate"] = Next(a); break;
                case "-ac": if (afterInput) o.Channels = int.Parse(Next(a)); else opts["channels"] = Next(a); break;
                case "-channel_layout" or "-ch_layout": o.ChannelLayout = Next(a); break;
                case "-vf" or "-filter:v": o.VideoFilter = Next(a); break;
                case "-af" or "-filter:a": o.AudioFilter = Next(a); break;
                case "-frames:v" or "-vframes": o.MaxVideoFrames = long.Parse(Next(a)); break;
                case "-s" when !afterInput: opts["video_size"] = Next(a); break;
                case "-r" when !afterInput: opts["framerate"] = Next(a); break;
                case "-bitexact": opts["bitexact"] = "1"; break;
                case "-strict": opts["strict"] = Next(a); break;
                case "-fps_mode" or "-enc_time_base": Next(a); break; // passthrough / demux time base are the only behaviour
                case "-ss" or "-sseof" or "-t" or "-to" or "-itsoffset" or "-stream_loop":
                    throw FFmpegException.NotSupported($"option {s} is not implemented"); // never ignore silently
                case "-flags" or "-fflags":
                    string fl = Next(a);
                    if (fl.Contains("bitexact")) opts["bitexact"] = "1";
                    opts[s[1..]] = fl[0] is '+' or '-' && opts.TryGetValue(s[1..], out var old) ? old + fl : fl;
                    break;
                default:
                    int colon = s.IndexOf(':');
                    opts[s[1..]] = Next(a); // encoders look for "b:v" first, then "b"
                    if (colon > 0) opts[s[1..colon]] = opts[s[1..]];
                    break;
            }
        }
        if (!afterInput) throw FFmpegException.InvalidArgument("usage: ffmpeg-net [options] -i INPUT [options] OUTPUT");
        return o;
    }
}
