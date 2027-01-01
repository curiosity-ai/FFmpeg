// Port of the option parsing of fftools/cmdutils.c and fftools/ffmpeg_opt.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Filter;
using SharpFF.Format;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>One option of a file: "name[:specifier] value".</summary>
internal readonly record struct Option(string Name, string Spec, string Value);

/// <summary>The options in front of one input or output file.</summary>
internal sealed class FileOptions(bool isInput)
{
    public readonly bool IsInput = isInput;
    public string Url = "";
    /// <summary>Options of the tool itself, in command line order.</summary>
    public readonly List<Option> Options = [];
    /// <summary>Options for codecs, formats, the scaler and the resampler.</summary>
    public readonly List<Option> Library = [];

    public string? Get(string name)
    {
        for (int i = Options.Count - 1; i >= 0; i--) if (Options[i].Name == name) return Options[i].Value;
        return null;
    }

    public bool Flag(string name, bool def = false) => Get(name) is { } v ? v != "0" : def;
    public long Time(string name) => Get(name) is { } v ? ParseUtils.Duration(v) : FFConst.NoPts;
    public double Number(string name, double def) => Get(name) is { } v ? ParseUtils.Number(v) : def;
    public IEnumerable<Option> All(string name)
    {
        foreach (var o in Options) if (o.Name == name) yield return o;
    }

    /// <summary>opt_match_per_stream: the value of the last option whose specifier matches the stream.</summary>
    public string? ForStream(string name, IReadOnlyList<MediaStream> streams, MediaStream st, Demuxer? file = null)
    {
        for (int i = Options.Count - 1; i >= 0; i--)
            if (Options[i] is var o && o.Name == name && StreamSpecifier.Parse(o.Spec).Matches(streams, st, file)) return o.Value;
        return null;
    }

    /// <summary>opt_match_per_stream_group.</summary>
    public string? ForGroup(string name, Demuxer file, StreamGroup g, int index)
    {
        for (int i = Options.Count - 1; i >= 0; i--)
            if (Options[i] is var o && o.Name == name && StreamSpecifier.Parse(o.Spec).MatchesGroup(file, g, index)) return o.Value;
        return null;
    }

    public bool FlagForStream(string name, bool def, IReadOnlyList<MediaStream> streams, MediaStream st) => ForStream(name, streams, st) is { } v ? v != "0" : def;

    /// <summary>filter_codec_opts: the library options that apply to a stream.</summary>
    public CodecOptions CodecOptions(IReadOnlyList<MediaStream> streams, MediaStream st, Demuxer? file = null)
    {
        var d = new CodecOptions();
        if (Flag("bitexact")) d["bitexact"] = "1";
        foreach (var o in Library)
        {
            if (o.Name == "fflags" || o.Spec.Length > 0 && !StreamSpecifier.Parse(o.Spec).Matches(streams, st, file)) continue;
            if (o.Name == "flags") AddFlags(d, o.Name, o.Value); else d[o.Name] = o.Value;
        }
        _ = (d.Threads, d.ErrorConcealment); // report bad values, also for codecs that do not use them
        return d;
    }

    /// <summary>Options for the container and for the scaler and resampler.</summary>
    public CodecOptions FormatOptions()
    {
        var d = new CodecOptions();
        if (Flag("bitexact")) d["bitexact"] = "1";
        foreach (var o in Library)
        {
            if (o.Spec.Length > 0) continue;
            if (o.Name == "fflags") AddFlags(d, o.Name, o.Value); else if (o.Name != "flags") d[o.Name] = o.Value;
        }
        return d;
    }

    private static readonly HashSet<string> s_codecFlags =
    [
        "unaligned", "mv4", "qpel", "loop", "qscale", "recon_frame", "copy_opaque", "frame_duration", "pass1", "pass2", "gray", "psnr", "ildct",
        "low_delay", "global_header", "bitexact", "aic", "ilme", "cgop", "output_corrupt",
    ];
    private static readonly HashSet<string> s_formatFlags =
    [
        "flush_packets", "ignidx", "genpts", "nofillin", "noparse", "igndts", "discardcorrupt", "sortdts", "fastseek", "nobuffer", "bitexact",
        "autobsf", "legacy_id3v2_comm_keys",
    ];

    private static void AddFlags(CodecOptions d, string name, string value)
    {
        foreach (string s in value.Split('+', '-'))
            if (s.Length > 0 && !(name == "flags" ? s_codecFlags : s_formatFlags).Contains(s) && !int.TryParse(s, out _))
                throw SharpFFException.InvalidArgument($"Unable to parse \"{name}\" option value \"{value}\"");
        if (value.Contains("-bitexact")) d.Remove("bitexact");
        else if (value.Contains("bitexact")) d["bitexact"] = "1";
        var rest = name == "fflags" ? value : value.Replace("+bitexact", "").Replace("-bitexact", "").Replace("bitexact", "");
        if (rest.Length == 0) return;
        d[name] = rest[0] is '+' or '-' && d.TryGetValue(name, out var old) ? old + rest : rest;
    }
}

/// <summary>Command line: [global options] {[input options] -i FILE}... {[output options] FILE}... with the option names and rules of ffmpeg.</summary>
public sealed class ToolOptions
{
    internal readonly List<FileOptions> Inputs = [], Outputs = [];
    internal readonly List<string> ComplexFilters = [];
    internal bool CopyTs, StartAtZero, ExitOnError, IgnoreUnknown, CopyUnknown, AutoConversion = true;
    /// <summary>-y: true, -n: false, else null.</summary>
    internal bool? Overwrite;
    internal float MaxErrorRate = 2f / 3;
    /// <summary>Set by programs that call the engine themselves.</summary>
    internal JobContext? Job;
    internal double DtsDeltaThreshold = 10, DtsErrorThreshold = 3600 * 30, FrameDropThreshold;

    [Flags]
    private enum Kind { Flag = 1, Arg = 2, Global = 4, In = 8, Out = 16, File = In | Out, Missing = 32 }

    private static readonly Dictionary<string, Kind> s_options = Build();

    private static Dictionary<string, Kind> Build()
    {
        var d = new Dictionary<string, Kind>();
        void Add(Kind k, string names) { foreach (var n in names.Split(' ')) d[n] = k; }
        Add(Kind.Global | Kind.Flag, "y n auto_conversion_filters ignore_unknown copy_unknown copyts start_at_zero xerror hide_banner stats stdin");
        Add(Kind.Global | Kind.Arg, "v loglevel max_error_rate dts_delta_threshold dts_error_threshold frame_drop_threshold copytb stats_period filter_complex lavfi filter_threads filter_complex_threads");
        Add(Kind.Global | Kind.Flag | Kind.Missing, "recast_media benchmark benchmark_all report dump hex debug_ts vstats print_graphs find_stream_info");
        Add(Kind.Global | Kind.Arg | Kind.Missing, "progress timelimit abort_on vstats_file vstats_version filter_buffered_frames print_graphs_file print_graphs_format init_hw_device filter_hw_device vaapi_device qsv_device sdp_file cpuflags");
        Add(Kind.File | Kind.Arg, "f c t to ss r s pix_fmt ar ac ch_layout bsf");
        Add(Kind.File | Kind.Flag, "bitexact vn an sn dn");
        Add(Kind.In | Kind.Arg, "sseof seek_timestamp itsoffset itsscale stream_loop reinit_filter drop_changed discard display_rotation guess_layout_max apply_cropping");
        Add(Kind.In | Kind.Flag, "accurate_seek fix_sub_duration autorotate display_hflip display_vflip");
        Add(Kind.Out | Kind.Arg, "thread_queue_size program target max_muxing_queue_size muxing_queue_data_threshold map map_metadata map_chapters fs metadata shortest_buf_duration copypriorss frames tag q qscale profile filter disposition fpsmax aspect fps_mode sample_fmt time_base enc_time_base stream_group muxdelay muxpreload timecode streamid bits_per_raw_sample force_key_frames attach pass passlogfile intra_matrix inter_matrix chroma_intra_matrix");
        Add(Kind.Out | Kind.Flag, "shortest copyinkf force_fps autoscale");
        Add(Kind.File | Kind.Arg | Kind.Missing, "pre isync timestamp readrate readrate_initial_burst readrate_catchup keep_metadata dump_attachment reinit_opts stereo3d mastering_display content_light rc_override hwaccel hwaccel_device hwaccel_output_format canvas_size apad apre vpre spre fpre stats_enc_pre stats_enc_post stats_mux_pre stats_enc_pre_fmt stats_enc_post_fmt stats_mux_pre_fmt");
        Add(Kind.File | Kind.Flag | Kind.Missing, "re fix_sub_duration_heartbeat hwaccels");
        return d;
    }

    /// <summary>Short forms: canonical name and the specifier they imply.</summary>
    private static (string Name, string? Spec) Alias(string n) => n switch
    {
        "codec" => ("c", null), "vcodec" => ("c", "v"), "acodec" => ("c", "a"), "scodec" => ("c", "s"), "dcodec" => ("c", "d"),
        "vframes" => ("frames", "v"), "aframes" => ("frames", "a"), "dframes" => ("frames", "d"), "vf" => ("filter", "v"), "af" => ("filter", "a"),
        "vtag" => ("tag", "v"), "atag" => ("tag", "a"), "stag" => ("tag", "s"), "ab" => ("b", "a"), "aq" => ("q", "a"), "channel_layout" => ("ch_layout", null),
        _ => (n, null),
    };

    public static ToolOptions Parse(ReadOnlySpan<string> a)
    {
        var o = new ToolOptions();
        FileOptions input = new(true), output = new(false);
        var pending = new List<(Option O, Kind K, bool Known)>();
        for (int i = 0; i < a.Length; i++)
        {
            string s = a[i];
            if (s.Length < 2 || s[0] != '-')
            {
                o.Add(false, s, pending);
                continue;
            }
            string name = s[1..], spec = "";
            if (name[0] == '-' && name.Length > 1) name = name[1..];
            bool fromFile = name[0] == '/' && name.Length > 1;
            if (fromFile) name = name[1..];
            if (name.IndexOf(':') is > 0 and var c) (name, spec) = (name[..c], name[(c + 1)..]);
            if (name is "i")
            {
                if (++i >= a.Length) throw SharpFFException.InvalidArgument("Missing argument for option 'i'.");
                o.Add(true, a[i], pending);
                continue;
            }
            var (canonical, implied) = Alias(name);
            if (implied is not null) spec = spec.Length > 0 ? implied + ":" + spec : implied;
            bool negate = false;
            if (!s_options.TryGetValue(canonical, out var kind) && canonical.StartsWith("no", StringComparison.Ordinal) && s_options.TryGetValue(canonical[2..], out kind) && (kind & Kind.Flag) != 0)
                (canonical, negate) = (canonical[2..], true);
            if (kind != 0 && (kind & Kind.Missing) != 0) throw SharpFFException.NotSupported($"option -{name} is not implemented");
            string value;
            if ((kind & Kind.Flag) != 0)
            {
                if (fromFile) throw SharpFFException.InvalidArgument($"Requested to load an argument from file for an option '{name}' which does not take an argument");
                value = negate ? "0" : "1";
            }
            else if (++i < a.Length) value = a[i];
            else if (kind == 0 && canonical is not "b") throw new SharpFFException(ErrorCode.OptionNotFound, $"Unrecognized option '{name}'.");
            else throw SharpFFException.InvalidArgument($"Missing argument for option '{name}'.");
            if (fromFile)
            {
                try { value = File.ReadAllText(value); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw SharpFFException.InvalidArgument($"Error reading the value for option '{name}' from file: {value}"); }
            }
            if ((kind & Kind.Global) != 0) { o.SetGlobal(canonical, value); continue; }
            if (canonical is "qscale") (canonical, spec) = ("q", spec.Length > 0 ? spec : "v");
            if (canonical is "profile" or "b" && spec.Length == 0) spec = "v";
            if (kind == 0 && !IsLibraryOption(canonical)) throw new SharpFFException(ErrorCode.OptionNotFound, $"Unrecognized or unsupported option '{name}'.");
            pending.Add((new(canonical, spec, value), kind, kind != 0));
        }
        if (pending.Count > 0) Log.Warn("Trailing option(s) found in the command: may be ignored.");
        return o;
    }

    private void Add(bool isInput, string url, List<(Option O, Kind K, bool Known)> pending)
    {
        var f = new FileOptions(isInput) { Url = url };
        foreach (var (o, k, known) in pending)
        {
            if (!known) { f.Library.Add(o); continue; }
            if ((k & (isInput ? Kind.In : Kind.Out)) == 0)
                throw SharpFFException.InvalidArgument($"Option {o.Name} cannot be applied to {(isInput ? "input" : "output")} url {url} -- you are trying to apply an {(isInput ? "output" : "input")} option to an {(isInput ? "input" : "output")} file or vice versa. Move this option before the file it belongs to.");
            f.Options.Add(o);
        }
        pending.Clear();
        (isInput ? Inputs : Outputs).Add(f);
    }

    private void SetGlobal(string name, string v)
    {
        bool on = v != "0";
        switch (name)
        {
            case "auto_conversion_filters": AutoConversion = on; break;
            case "y" or "n":
                if (Overwrite == (name == "n")) throw SharpFFException.InvalidArgument("Error, both -y and -n supplied. Exiting.");
                Overwrite = name == "y";
                break;
            case "copyts": CopyTs = on; break;
            case "start_at_zero": StartAtZero = on; break;
            case "xerror": ExitOnError = on; break;
            case "ignore_unknown": IgnoreUnknown = on; break;
            case "copy_unknown": CopyUnknown = on; break;
            case "max_error_rate": MaxErrorRate = (float)ParseUtils.Number(v); break;
            case "dts_delta_threshold": DtsDeltaThreshold = ParseUtils.Number(v); break;
            case "dts_error_threshold": DtsErrorThreshold = ParseUtils.Number(v); break;
            case "frame_drop_threshold": FrameDropThreshold = ParseUtils.Number(v); break;
            case "filter_complex" or "lavfi": ComplexFilters.Add(v); break;
            case "v" or "loglevel": Log.Level = ParseLogLevel(v); break;
            default: break; // hide_banner, stats, stdin and thread counts do not influence results; copytb has no effect in C either
        }
    }

    internal static LogLevel ParseLogLevel(string v)
    {
        v = v[(v.LastIndexOf('+') + 1)..];
        return v switch
        {
            "quiet" or "-8" => LogLevel.Quiet, "panic" or "fatal" or "error" or "0" or "8" or "16" => LogLevel.Error, "warning" or "24" => LogLevel.Warning,
            "info" or "32" => LogLevel.Info, "verbose" or "40" => LogLevel.Verbose, "debug" or "trace" or "48" or "56" => LogLevel.Debug,
            _ => throw SharpFFException.InvalidArgument($"Invalid loglevel \"{v}\"."),
        };
    }

    internal static bool IsLibraryOption(string name) => KnownOptions.Contains(name) || FilterRegistry.IsOption("aresample", name);

    internal static int ParseInt(string v) => (int)Math.Clamp(ParseLong(v), int.MinValue, int.MaxValue);
    internal static long ParseLong(string v) => long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long r) ? r : (long)ParseUtils.Number(v);
}
