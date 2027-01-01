// Port of the option parsing of fftools/cmdutils.c and fftools/ffmpeg_opt.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Filter;
using SharpFF.Format;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>The dictionaries of fftools/cmdutils.c that an option goes to.</summary>
[Flags]
internal enum OptionUse { Codec = 1, Format = 2, Scale = 4, All = 7 }

/// <summary>One option of a file: "name[:specifier] value".</summary>
internal readonly record struct Option(string Name, string Spec, string Value, OptionUse Use = OptionUse.All)
{
    public string Key => Spec.Length > 0 ? Name + ":" + Spec : Name;
}

/// <summary>The options in front of one input or output file.</summary>
internal sealed class FileOptions(bool isInput)
{
    public readonly bool IsInput = isInput;
    public string Url = "";
    /// <summary>Options of the tool itself, in command line order.</summary>
    public readonly List<Option> Options = [];
    /// <summary>Options for codecs, formats, the scaler and the resampler.</summary>
    public readonly List<Option> Library = [];
    /// <summary>The library options of codecs that a stream took.</summary>
    private readonly HashSet<string> _used = [];
    /// <summary>What was given, until <see cref="Apply"/> checks it.</summary>
    internal List<Action<FileOptions>>? Pending;

    /// <summary>parse_optgroup: a bad value is found only when the file is opened.</summary>
    public void Apply()
    {
        if (Pending is { } p) foreach (var a in p) a(this);
        Pending = null;
    }

    /// <summary>av_dict_set as opt_default uses it: the last value counts, flags that start with a sign are added to those given before.</summary>
    public void SetLibrary(Option o, bool isFlags)
    {
        int at = Library.FindIndex(x => x.Name == o.Name && x.Spec == o.Spec);
        if (at >= 0)
        {
            if (isFlags && o.Value.StartsWith('+') | o.Value.StartsWith('-')) o = o with { Value = Library[at].Value + o.Value };
            Library.RemoveAt(at);
        }
        Library.Add(o);
    }

    /// <summary>check_avoptions_used.</summary>
    public void CheckUsed()
    {
        foreach (var o in Library) if ((o.Use & OptionUse.Codec) != 0 && !_used.Contains(o.Key)) AvOptions.CheckUnused(o.Key, IsInput);
    }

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

    /// <summary>filter_codec_opts: the library options that apply to a stream. Without a codec these are all options.</summary>
    public CodecOptions CodecOptions(IReadOnlyList<MediaStream> streams, MediaStream st, string? codec, Demuxer? file = null)
    {
        var d = new CodecOptions();
        if (Flag("bitexact")) d["bitexact"] = "1";
        string? flags = null;
        foreach (var o in Library)
        {
            if ((o.Use & OptionUse.Codec) == 0 || o.Spec.Length > 0 && !StreamSpecifier.Parse(o.Spec).Matches(streams, st, file)) continue;
            if (AvOptions.ForCodec(o.Name, codec, !IsInput, st.Par.CodecType) is not { } name) continue;
            _used.Add(o.Key);
            if (name == "flags") flags = o.Value; else d[name] = o.Value;
        }
        if (flags is not null) AddFlags(d, "flags", flags);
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
            bool analysis = IsInput && o.Name is "err_detect" or "flags2" or "strict" or "apply_defdispwin" or "strict-displaywin"; // setup_find_stream_info_opts
            if (o.Spec.Length > 0 && !(analysis && o.Spec == "v") || (o.Use & ~OptionUse.Codec) == 0 && !analysis && o.Name != "strict") continue;
            if (o.Name == "fflags") AddFlags(d, o.Name, o.Value); else if (o.Name != "flags") d[o.Name] = o.Value;
        }
        return d;
    }

    /// <summary>sws_dict and swr_opts: they get only what opt_default found neither for a codec nor for a container.</summary>
    public string FilterOptions(Func<string, bool> wanted)
    {
        var d = new Dictionary<string, string>();
        foreach (var o in Library) if ((o.Use & OptionUse.Scale) != 0 && o.Spec.Length == 0 && wanted(o.Name)) d[o.Name] = o.Value;
        return string.Join(':', d.Select(static x => $"{x.Key}={x.Value}"));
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
        d[name] = rest;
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
    /// <summary>-abort_on: 1 = empty_output, 2 = empty_output_stream.</summary>
    internal int AbortOn;
    internal float MaxErrorRate = 2f / 3;
    /// <summary>Set by programs that call the engine themselves.</summary>
    internal JobContext? Job;
    internal double DtsDeltaThreshold = 10, DtsErrorThreshold = 3600 * 30, FrameDropThreshold;

    [Flags]
    private enum Kind { Flag = 1, Arg = 2, Global = 4, In = 8, Out = 16, File = In | Out, Missing = 32, Streams = 64, Int = 128, Int64 = 256, Real = 512, Time = 1024 }

    private static readonly Dictionary<string, Kind> s_options = Build();

    private static Dictionary<string, Kind> Build()
    {
        var d = new Dictionary<string, Kind>();
        void Add(Kind k, string names) { foreach (var n in names.Split(' ')) d[n] = k | ((k & (Kind.Int | Kind.Int64 | Kind.Real | Kind.Time)) != 0 ? Kind.Arg : 0); }
        Add(Kind.Global | Kind.Flag, "y n auto_conversion_filters ignore_unknown copy_unknown copyts start_at_zero xerror hide_banner stats stdin");
        Add(Kind.Global | Kind.Arg, "v loglevel filter_complex lavfi filter_threads abort_on");
        Add(Kind.Global | Kind.Real, "max_error_rate dts_delta_threshold dts_error_threshold frame_drop_threshold");
        Add(Kind.Global | Kind.Int, "copytb filter_complex_threads");
        Add(Kind.Global | Kind.Time, "stats_period");
        Add(Kind.Global | Kind.Flag | Kind.Missing, "recast_media benchmark benchmark_all report dump hex debug_ts vstats print_graphs");
        Add(Kind.Global | Kind.Arg | Kind.Missing, "progress timelimit vstats_file vstats_version filter_buffered_frames print_graphs_file print_graphs_format init_hw_device filter_hw_device vaapi_device qsv_device sdp_file cpuflags cpucount max_alloc");
        Add(Kind.Global | Kind.Flag | Kind.Missing, "h ? help -help L license version buildconf formats muxers demuxers devices codecs decoders encoders bsfs protocols filters pix_fmts layouts sample_fmts dispositions colors sources sinks hwaccels");
        Add(Kind.File | Kind.Arg, "f");
        Add(Kind.File | Kind.Time, "t to ss");
        Add(Kind.File | Kind.Arg | Kind.Streams, "c r s pix_fmt sample_fmt ch_layout bsf tag");
        Add(Kind.File | Kind.Int | Kind.Streams, "ar ac");
        Add(Kind.File | Kind.Flag, "bitexact vn an sn dn");
        Add(Kind.In | Kind.Time, "sseof itsoffset");
        Add(Kind.In | Kind.Int, "seek_timestamp stream_loop");
        Add(Kind.In | Kind.Arg | Kind.Streams, "discard apply_cropping");
        Add(Kind.In | Kind.Real | Kind.Streams, "itsscale display_rotation");
        Add(Kind.In | Kind.Int | Kind.Streams, "reinit_filter drop_changed guess_layout_max");
        Add(Kind.In | Kind.Flag, "accurate_seek re");
        Add(Kind.In | Kind.Real, "readrate readrate_initial_burst readrate_catchup");
        Add(Kind.In | Kind.Flag | Kind.Streams, "fix_sub_duration autorotate display_hflip display_vflip");
        Add(Kind.Out | Kind.Arg, "program stream_group target map map_metadata metadata keep_metadata streamid attach timecode timestamp qscale profile b ab");
        Add(Kind.Out | Kind.Int, "thread_queue_size map_chapters");
        Add(Kind.Out | Kind.Int64, "fs");
        Add(Kind.Out | Kind.Real, "shortest_buf_duration muxdelay muxpreload");
        Add(Kind.Out | Kind.Int64 | Kind.Streams, "frames");
        Add(Kind.Out | Kind.Real | Kind.Streams, "q");
        Add(Kind.Out | Kind.Int | Kind.Streams, "copypriorss max_muxing_queue_size muxing_queue_data_threshold bits_per_raw_sample pass");
        Add(Kind.Out | Kind.Arg | Kind.Streams, "filter disposition fpsmax aspect fps_mode time_base enc_time_base force_key_frames passlogfile apad rc_override intra_matrix inter_matrix chroma_intra_matrix");
        Add(Kind.Out | Kind.Flag, "shortest");
        Add(Kind.Out | Kind.Flag | Kind.Streams, "copyinkf force_fps autoscale");
        Add(Kind.File | Kind.Arg | Kind.Missing, "pre isync dump_attachment reinit_opts stereo3d mastering_display content_light hwaccel hwaccel_device hwaccel_output_format canvas_size apre vpre spre fpre stats_enc_pre stats_enc_post stats_mux_pre stats_enc_pre_fmt stats_enc_post_fmt stats_mux_pre_fmt");
        Add(Kind.File | Kind.Flag | Kind.Missing, "fix_sub_duration_heartbeat find_stream_info");
        return d;
    }

    /// <summary>Short forms: canonical name, the specifier they imply, which replaces a given one, and the files they are for, if fewer.</summary>
    private static (string Name, string? Spec, Kind Files) Alias(string n) => n switch
    {
        "codec" => ("c", null, Kind.File), "vcodec" => ("c", "v", Kind.File), "acodec" => ("c", "a", Kind.File), "scodec" => ("c", "s", Kind.File), "dcodec" => ("c", "d", Kind.File),
        "vframes" => ("frames", "v", Kind.Out), "aframes" => ("frames", "a", Kind.Out), "dframes" => ("frames", "d", Kind.Out),
        "vf" => ("filter", "v", Kind.Out), "af" => ("filter", "a", Kind.Out), "aq" => ("q", "a", Kind.Out), "channel_layout" => ("ch_layout", null, Kind.File),
        "vtag" => ("tag", "v", Kind.File), "atag" => ("tag", "a", Kind.Out), "stag" => ("tag", "s", Kind.Out),
        _ => (n, null, Kind.File),
    };

    /// <summary>split_commandline and the global options.</summary>
    public static ToolOptions Parse(ReadOnlySpan<string> a)
    {
        var o = new ToolOptions();
        var pending = new List<Action<FileOptions>>();
        var library = new FileOptions(true);
        var globals = new List<(string Name, string Given, Kind Kind, string Value, bool FromFile)>();
        for (int i = 0; i < a.Length; i++)
        {
            string s = a[i];
            if (s == "--")
            {
                if (++i < a.Length) Finish(false, a[i]); // also when it starts with a dash
                continue;
            }
            if (s.Length < 2 || s[0] != '-')
            {
                Finish(false, s);
                continue;
            }
            string given = s[1..];
            SharpFFException Missing() => SharpFFException.InvalidArgument($"Missing argument for option '{given}'.");
            if (given is "i" or "dec")
            {
                if (++i >= a.Length) throw Missing();
                if (given == "dec") throw SharpFFException.NotSupported("option -dec is not implemented");
                Finish(true, a[i]);
                continue;
            }
            bool fromFile = given[0] == '/';
            string full = fromFile ? given[1..] : given, name = full, spec = "";
            if (name.IndexOf(':') is >= 0 and var c) (name, spec) = (name[..c], name[(c + 1)..]);
            var (canonical, implied, files) = Alias(name);
            bool negate = false;
            if (!s_options.TryGetValue(canonical, out var kind))
            {
                if (i + 1 < a.Length && AddLibrary(library, given, a[i + 1]))
                {
                    i++;
                    continue;
                }
                if (!full.StartsWith("no", StringComparison.Ordinal) || !s_options.TryGetValue(name[2..], out kind) || (kind & Kind.Flag) == 0)
                    throw new SharpFFException(ErrorCode.OptionNotFound, $"Unrecognized option '{given}'.");
                (canonical, negate) = (name[2..], true);
            }
            if ((kind & Kind.Missing) != 0) throw SharpFFException.NotSupported($"option -{name} is not implemented");
            string value = (kind & Kind.Flag) != 0 ? negate ? "0" : "1" : ++i < a.Length ? a[i] : throw Missing();
            if ((kind & Kind.Global) != 0) globals.Add((canonical, given, kind, value, fromFile));
            else pending.Add(f => Set(f, canonical, implied ?? spec, given, kind & ~(Kind.File & ~files), value, fromFile));
        }
        if (pending.Count > 0 || library.Library.Count > 0) Log.Warn("Trailing option(s) found in the command: may be ignored.");
        foreach (var g in globals) if (g.Name is "v" or "loglevel") o.SetGlobal(g.Name, g.Value);
        foreach (var g in globals) o.SetGlobal(g.Name, ReadValue(g.Given, g.Kind, g.Value, g.FromFile));
        return o;

        void Finish(bool isInput, string url)
        {
            var f = new FileOptions(isInput) { Url = url, Pending = pending };
            f.Library.AddRange(library.Library);
            library.Library.Clear();
            pending = [];
            (isInput ? o.Inputs : o.Outputs).Add(f);
        }
    }

    /// <summary>opt_default: false when no library has the option.</summary>
    internal static bool AddLibrary(FileOptions f, string given, string value)
    {
        var (name, spec) = given.IndexOf(':') is >= 0 and var c ? (given[..c], given[(c + 1)..]) : (given, "");
        if (name.Length == 0) return false;
        var (codec, format, flags) = AvOptions.Find(given);
        bool known = IsLibraryOption(name);
        if (!codec && !format) // the scaler, the resampler, codecs that the reference build lacks
        {
            if (known && given is "srcw" or "srch" or "dstw" or "dsth" or "src_format" or "dst_format")
                throw SharpFFException.InvalidArgument("Directly using swscale dimensions/format options is not supported, please use the -s or -pix_fmt options");
            if (spec.Length > 0 && (KnownOptions.Scaler.Contains(name) || FilterRegistry.IsOption("aresample", name))) return false; // without stream specifiers
            if (known && AvOptions.Find(name) == default) f.SetLibrary(new(name, spec, value), flags || name is "sws_flags" or "swr_flags");
            return known && AvOptions.Find(name) == default;
        }
        if (!known && !IsLibraryOption(name[1..])) throw SharpFFException.NotSupported($"option -{given} is not implemented");
        f.SetLibrary(new(name, spec, value, (codec ? OptionUse.Codec : 0) | (format ? OptionUse.Format : 0)), flags);
        return true;
    }

    /// <summary>The checks of write_option.</summary>
    private static string ReadValue(string given, Kind kind, string value, bool fromFile)
    {
        if (fromFile)
        {
            if ((kind & Kind.Flag) != 0) throw SharpFFException.InvalidArgument($"Requested to load an argument from file for an option '{given}' which does not take an argument");
            try { value = File.ReadAllText(value); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { throw SharpFFException.InvalidArgument($"Error reading the value for option '{given}' from file: {value}"); }
        }
        if ((kind & Kind.Time) != 0) ParseUtils.Duration(value);
        if ((kind & (Kind.Int | Kind.Int64 | Kind.Real)) == 0) return value;
        if (value.Length == 0) return "0"; // no error in C
        double v = Expr.ParseNumber(value, out int n);
        if (n != value.Length) throw SharpFFException.InvalidArgument($"Expected number for {given} but found: {value}");
        if ((kind & Kind.Int) != 0 && v is < int.MinValue or > int.MaxValue) throw SharpFFException.InvalidArgument($"The value for {given} was {value} which is not within {int.MinValue} - {int.MaxValue}");
        if ((kind & Kind.Real) == 0 && !(Math.Truncate(v) == v && Math.Abs(v) <= long.MaxValue)) throw SharpFFException.InvalidArgument($"Expected int64 for {given} but found {value}");
        return (kind & Kind.Real) != 0 ? v.ToString("R", CultureInfo.InvariantCulture) : v >= long.MaxValue ? "9223372036854775807" : ((long)v).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>write_option and the opt_... functions.</summary>
    private static void Set(FileOptions f, string name, string spec, string given, Kind kind, string value, bool fromFile)
    {
        if ((kind & (f.IsInput ? Kind.In : Kind.Out)) == 0)
            throw SharpFFException.InvalidArgument($"Option {given} cannot be applied to {(f.IsInput ? "input" : "output")} url {f.Url} -- you are trying to apply an {(f.IsInput ? "output" : "input")} option to an {(f.IsInput ? "input" : "output")} file or vice versa. Move this option before the file it belongs to.");
        value = ReadValue(given, kind, value, fromFile);
        if ((kind & Kind.Streams) != 0) StreamSpecifier.Parse(spec);
        switch (name)
        {
            case "b" or "ab": // opt_bitrate
                f.SetLibrary(given == "ab" ? new("b", "a", value, OptionUse.Codec) : given == "b" ? new("b", "v", value, OptionUse.Codec) : new(name, spec, value, OptionUse.Codec), false);
                return;
            case "profile":
                f.SetLibrary(new("profile", given == "profile" ? "v" : spec, value, OptionUse.Codec), false);
                return;
            case "timecode":
                f.Options.Add(new("metadata", "g", "timecode=" + value)); // parse_option(o, "metadata:g", ...)
                f.SetLibrary(new("gop_timecode", "", value, OptionUse.Codec), false);
                return;
            case "timestamp": // opt_recording_timestamp
                string time = DateTime.UnixEpoch.AddSeconds(ParseUtils.Time(value) / 1_000_000).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
                f.Options.Add(new("metadata", "", $"creation_time={time}+0000"));
                return;
            case "qscale":
                (name, spec) = ("q", given == "qscale" ? "v" : spec);
                value = ReadValue(given, Kind.Real, value, false);
                StreamSpecifier.Parse(spec);
                break;
            case "streamid" when !value.AsSpan(0, Math.Min(value.Length, 15)).Contains(':'):
                throw SharpFFException.InvalidArgument($"Invalid value '{value}' for option '{given}', required syntax is 'index:value'");
        }
        f.Options.Add(new(name, spec, value));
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
            case "abort_on":
                if (v.Length == 0) return;
                foreach (var part in v.Replace("+", "|+").Replace("-", "|-").Split('|', StringSplitOptions.RemoveEmptyEntries))
                {
                    int flag = part.TrimStart('+', '-') switch { "empty_output" => 1, "empty_output_stream" => 2, _ => throw SharpFFException.InvalidArgument($"Failed to set value '{v}' for option 'abort_on'") };
                    AbortOn = part[0] == '-' ? AbortOn & ~flag : part[0] == '+' ? AbortOn | flag : flag;
                }
                break;
            case "ignore_unknown": IgnoreUnknown = on; break;
            case "copy_unknown": CopyUnknown = on; break;
            case "max_error_rate": MaxErrorRate = (float)ParseUtils.Number(v); break;
            case "dts_delta_threshold": DtsDeltaThreshold = ParseUtils.Number(v); break;
            case "dts_error_threshold": DtsErrorThreshold = ParseUtils.Number(v); break;
            case "frame_drop_threshold": FrameDropThreshold = ParseUtils.Number(v); break;
            case "filter_complex" or "lavfi": ComplexFilters.Add(v); break;
            case "v" or "loglevel": Log.Level = ParseLogLevel(v); break;
            case "stats_period" when ParseUtils.Duration(v) <= 0: throw SharpFFException.InvalidArgument($"stats_period {v} must be positive.");
            default: break; // hide_banner, stats, stdin and thread counts do not influence results; copytb has no effect in C either
        }
    }

    /// <summary>opt_loglevel. The flags, for what is printed in front of a message, have no effect.</summary>
    internal static LogLevel ParseLogLevel(string v)
    {
        string t = v;
        for (bool first = true; t.Length > 0; first = false)
        {
            string n = t[0] is '+' or '-' ? t[1..] : t;
            if (!first && n.Length == t.Length) break;
            if (Array.Find(["repeat", "level", "time", "datetime"], x => n.StartsWith(x)) is not { } flag) break;
            t = n[flag.Length..];
        }
        if (t.Length == 0) return Log.Level;
        if (t[0] == '+') t = t[1..];
        int level = t switch
        {
            "quiet" => -8, "panic" => 0, "fatal" => 8, "error" => 16, "warning" => 24, "info" => 32, "verbose" => 40, "debug" => 48, "trace" => 56,
            _ => CScan.Strtol(t, out int used) is var l && used == t.Length ? (int)l : throw SharpFFException.InvalidArgument($"Invalid loglevel \"{v}\"."),
        };
        return level switch { < 0 => LogLevel.Quiet, < 24 => LogLevel.Error, < 32 => LogLevel.Warning, < 40 => LogLevel.Info, < 48 => LogLevel.Verbose, _ => LogLevel.Debug };
    }

    internal static bool IsLibraryOption(string name) => KnownOptions.Contains(name) || FilterRegistry.IsOption("aresample", name);

    internal static int ParseInt(string v) => (int)Math.Clamp(ParseLong(v), int.MinValue, int.MaxValue);
    internal static long ParseLong(string v) => long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long r) ? r : (long)ParseUtils.Number(v);
}
