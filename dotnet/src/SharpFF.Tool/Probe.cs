// Port of fftools/ffprobe.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Transcode;
using SharpFF.Util;
using FileOptions = SharpFF.Transcode.FileOptions;

namespace SharpFF.Tool;

/// <summary>
/// "sff probe ARGUMENTS" takes the arguments of ffprobe and prints the same text. Side data and private options that
/// the port does not extract are missing; stream groups are never reported.
/// </summary>
internal sealed partial class Probe
{
    private sealed class Selection
    {
        public bool All, Explicit;
        public HashSet<string>? Entries;
    }

    private readonly record struct Interval(string Text, long? Start, bool StartIsOffset, long? End, bool EndIsOffset, bool Frames);

    private readonly Selection[] _selected = new Selection[ProbeSection.All.Length];
    private readonly bool[] _show = new bool[ProbeSection.All.Length];
    private readonly FileOptions _file = new(true);
    private readonly Dictionary<char, string> _decoders = [];
    private readonly List<Interval> _intervals = [];
    private string _format = "default", _output = "";
    private string? _input, _printName, _select, _forced;
    private bool _showData, _showPrivate = true, _countFrames, _countPackets, _analyze, _bitexact;
    private TextFormat _t = null!;

    private bool ShowPackets => _show[(int)SectionId.Packets];
    private bool ShowFrames => _show[(int)SectionId.Frames];

    private Probe()
    {
        for (int i = 0; i < _selected.Length; i++) _selected[i] = new();
    }

    public static int Run(ReadOnlySpan<string> args, Stream output) => new Probe().Main(args, output);

    // ----- options -----

    private void Select(SectionId id, HashSet<string>? entries = null, bool all = true, bool @explicit = true)
    {
        var s = _selected[(int)id];
        s.All = all;
        s.Explicit |= @explicit;
        if (all) foreach (var c in ProbeSection.All[(int)id].Children) Select(c, entries, true, @explicit);
        else if (entries is { Count: > 0 }) (s.Entries ??= new(StringComparer.OrdinalIgnoreCase)).UnionWith(entries);
    }

    /// <summary>opt_show_entries: SECTION[=KEY[,KEY...]][:SECTION...].</summary>
    private void SelectEntries(string arg)
    {
        for (int p = 0; p < arg.Length; p++)
        {
            string name = TextFormat.Token(arg, ref p, "=:");
            HashSet<string>? entries = null;
            if (p < arg.Length && arg[p] == '=')
            {
                entries = [];
                for (p++; p < arg.Length && arg[p] != ':';)
                {
                    entries.Add(TextFormat.Token(arg, ref p, ",:"));
                    if (p < arg.Length && arg[p] == ',') p++;
                }
            }
            bool found = false;
            foreach (var s in ProbeSection.All)
            {
                if (s.Name != name && s.UniqueName != name) continue;
                found = true;
                Select(s.Id, entries, entries is null, s.UniqueName is null || s.UniqueName == name);
            }
            if (!found) throw SharpFFException.InvalidArgument($"No match for section '{name}'");
        }
    }

    /// <summary>check_section_show_entries.</summary>
    private bool IsShown(SectionId id, bool needExplicit = false)
    {
        // A shared stream section must not implicitly enable programs or groups.
        needExplicit |= id is SectionId.ProgramStreams or SectionId.StreamGroupStreams;
        var s = _selected[(int)id];
        if ((!needExplicit || s.Explicit) && (s.All || s.Entries is not null)) return true;
        foreach (var c in ProbeSection.All[(int)id].Children) if (IsShown(c, needExplicit)) return true;
        return false;
    }

    private bool IsSelected(SectionId id, string key) => _selected[(int)id] is var s && (s.All || s.Entries is not null && s.Entries.Contains(key));

    private static Interval ParseInterval(string s)
    {
        if (s.Length == 0) throw SharpFFException.InvalidArgument("Invalid empty interval specification");
        int cut = s.IndexOf('%');
        string a = cut < 0 ? s : s[..cut], b = cut < 0 ? "" : s[(cut + 1)..];
        bool startOffset = a.StartsWith('+'), endOffset = b.StartsWith('+'), frames = b.StartsWith("+#", StringComparison.Ordinal);
        long? start = a.Length > 0 ? ParseUtils.Duration(a[(startOffset ? 1 : 0)..]) : null, end = null;
        if (frames) end = long.TryParse(b.AsSpan(2), out long n) && n >= 0 ? n : throw SharpFFException.InvalidArgument($"Invalid or negative value '{b[2..]}' for duration number of frames");
        else if (b.Length > 0) end = ParseUtils.Duration(b[(endOffset ? 1 : 0)..]);
        return new(s, start, startOffset, end, endOffset, frames);
    }

    /// <summary>Boolean options and sections; false when the name is not one of them.</summary>
    private bool Flag(string name, TextFormatOptions o)
    {
        bool on = true;
        if (name.StartsWith("no", StringComparison.Ordinal)) (name, on) = (name[2..], false);
        switch (name)
        {
            case "unit": o.Unit = on; return true;
            case "prefix": o.Prefix = on; return true;
            case "byte_binary_prefix": o.ByteBinaryPrefix = on; return true;
            case "sexagesimal": o.Sexagesimal = on; return true;
            case "show_data": _showData = on; return true;
            case "count_frames": _countFrames = on; return true;
            case "count_packets": _countPackets = on; return true;
            case "show_private_data" or "private": _showPrivate = on; return true;
            case "analyze_frames": _analyze = on; return true;
            case "bitexact": _bitexact = on; return true;
            case "hide_banner": return true;
            case "find_stream_info": return on ? true : throw SharpFFException.NotSupported("-nofind_stream_info is not implemented");
        }
        if (!on) return false;
        switch (name)
        {
            case "pretty": o.Unit = o.Prefix = o.ByteBinaryPrefix = o.Sexagesimal = true; return true;
            case "show_versions": Select(SectionId.ProgramVersion); Select(SectionId.LibraryVersion); return true;
            case "show_chapters": Select(SectionId.Chapters); return true;
            case "show_error": Select(SectionId.Error); return true;
            case "show_format": Select(SectionId.Format); return true;
            case "show_frames": Select(SectionId.Frames); return true;
            case "show_library_versions": Select(SectionId.LibraryVersions); return true;
            case "show_packets": Select(SectionId.Packets); return true;
            case "show_pixel_formats": Select(SectionId.PixelFormats); return true;
            case "show_program_version": Select(SectionId.ProgramVersion); return true;
            case "show_streams": Select(SectionId.Streams); return true;
            case "show_programs": Select(SectionId.Programs); return true;
            case "show_stream_groups": Select(SectionId.StreamGroups); return true;
        }
        return false;
    }

    private void SetInput(string v) => _input = _input is null ? v : throw SharpFFException.InvalidArgument($"Argument '{v}' provided as input filename, but '{_input}' was already specified.");

    private bool ParseOptions(ReadOnlySpan<string> args, TextFormatOptions o, Stream stdout)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string name = args[i], spec = "";
            if (name.Length < 2 || name[0] != '-') { SetInput(name); continue; }
            name = name[1..];
            if (name.IndexOf(':') is > 0 and var c) (name, spec) = (name[..c], name[(c + 1)..]);
            if (name == "sections") { PrintSections(stdout); return false; }
            if (Flag(name, o)) continue;
            if (name is "show_log" or "report" or "cpuflags" or "cpucount" or "max_alloc") throw SharpFFException.NotSupported($"-{name} is not implemented");
            string v = ++i < args.Length ? args[i] : throw SharpFFException.InvalidArgument($"Missing argument for option '{name}'.");
            switch (name)
            {
                case "v" or "loglevel": Log.Level = ToolOptions.ParseLogLevel(v); break;
                case "f": _forced = v; break;
                case "i": SetInput(v); break;
                case "o": _output = v; break;
                case "output_format" or "print_format" or "of": _format = v; break;
                case "select_streams": _select = v; break;
                case "data_dump_format": o.Base64 = v switch { "xxd" => false, "base64" => true, _ => throw SharpFFException.InvalidArgument($"Unknown data dump format with name '{v}'") }; break;
                case "show_data_hash": o.DataHash = v; break;
                case "show_entries": SelectEntries(v); break;
                case "show_optional_fields": o.OptionalFields = v.ToLowerInvariant() switch { "auto" or "-1" => -1, "never" or "0" => 0, "always" or "1" => 1, _ => throw SharpFFException.InvalidArgument($"Invalid value '{v}' for show_optional_fields") }; break;
                case "read_intervals":
                    _intervals.Clear();
                    foreach (string s in v.Split(',')) _intervals.Add(ParseInterval(s));
                    break;
                case "print_filename": _printName = v; break;
                case "c" or "codec":
                    if (spec.Length == 0 || !"advs".Contains(spec[0])) throw SharpFFException.InvalidArgument($"No media specifier, or an invalid one, was specified for '{v}' in option '-{name}'");
                    _decoders[spec[0]] = v;
                    break;
                default:
                    if (!ToolOptions.AddLibrary(_file, args[i - 1][1..], v)) throw new SharpFFException(ErrorCode.OptionNotFound, $"Unrecognized or unsupported option '{name}'.");
                    break;
            }
        }
        return true;
    }

    private static void PrintSections(Stream stdout)
    {
        var text = new System.Text.StringBuilder("Sections:\nW... = Section is a wrapper (contains other sections, no local entries)\n.A.. = Section contains an array of elements of the same type\n" +
            "..V. = Section may contain a variable number of fields with variable keys\n...T = Section contain a unique type\nFLAGS NAME/UNIQUE_NAME\n----\n");
        void Print(SectionId id, int level)
        {
            var s = ProbeSection.All[(int)id];
            text.Append($"{(s.IsWrapper ? 'W' : '.')}{(s.IsArray ? 'A' : '.')}{(s.HasVariableFields ? 'V' : '.')}{(s.HasType ? 'T' : '.')}{new string(' ', Math.Max(1, level * 4))}  {s.Name}{(s.UniqueName is { } u ? "/" + u : "")}\n");
            foreach (var c in s.Children) Print(c, level + 1);
        }
        Print(SectionId.Root, 0);
        stdout.Write(System.Text.Encoding.ASCII.GetBytes(text.ToString()));
    }

    // ----- main -----

    private int Main(ReadOnlySpan<string> args, Stream stdout)
    {
        Stream? created = null;
        try
        {
            var o = new TextFormatOptions { IsSelected = IsSelected };
            if (!ParseOptions(args, o, stdout)) return 0;
            foreach (var s in ProbeSection.All) _show[(int)s.Id] = IsShown(s.Id);
            bool versions = _show[(int)SectionId.ProgramVersion], libraries = _show[(int)SectionId.LibraryVersions], pixelFormats = _show[(int)SectionId.PixelFormats];
            if (_bitexact && (versions || libraries)) throw SharpFFException.InvalidArgument("-bitexact and -show_program_version or -show_library_versions options are incompatible");
            if (_output is not ("" or "-")) stdout = created = File.Create(_output);
            _t = TextFormat.Create(_format, stdout, o);
            _t.Begin(SectionId.Root);
            int ret = 0;
            if (versions) ShowVersion();
            if (libraries) ShowLibraries();
            if (pixelFormats) ShowPixelFormats();
            bool needInput = false;
            foreach (var id in new[] { SectionId.Format, SectionId.Programs, SectionId.StreamGroups, SectionId.Streams, SectionId.Chapters, SectionId.Packets, SectionId.Error }) needInput |= _show[(int)id];
            if (_input is null && (needInput || !versions && !libraries && !pixelFormats))
            {
                Log.Error("You have to specify one input file.");
                ret = 1;
            }
            else if (_input is not null)
            {
                try { ProbeFile(); }
                catch (ExitException)
                {
                    _t.Flush();
                    return 1;
                }
                catch (Exception e) when (ExitStatus.Of(e) != 0)
                {
                    ret = 1;
                    Log.Error($"{_input}: {e.Message}");
                    if (_show[(int)SectionId.Error]) ShowError(e);
                }
            }
            _t.End();
            _t.Flush();
            return ret;
        }
        catch (Exception e) when (ExitStatus.Of(e) != 0)
        {
            Log.Error(e.Message);
            return 1;
        }
        finally { created?.Dispose(); }
    }

    private void ShowError(Exception e)
    {
        static int Tag(int a, char b, char c, char d) => -(a | b << 8 | c << 16 | d << 24);
        var (code, text) = e switch
        {
            FileNotFoundException or DirectoryNotFoundException => (-2, "No such file or directory"),
            UnauthorizedAccessException => (-13, "Permission denied"),
            SharpFFException { Code: ErrorCode.InvalidData } => (Tag('I', 'N', 'D', 'A'), "Invalid data found when processing input"),
            SharpFFException { Code: ErrorCode.InvalidArgument } => (-22, "Invalid argument"),
            SharpFFException { Code: ErrorCode.EndOfFile } => (Tag('E', 'O', 'F', ' '), "End of file"),
            SharpFFException { Code: ErrorCode.NotSupported } => (Tag('P', 'A', 'W', 'E'), "Not yet implemented in FFmpeg, patches welcome"),
            SharpFFException { Code: ErrorCode.DecoderNotFound } => (Tag(0xF8, 'D', 'E', 'C'), "Decoder not found"),
            SharpFFException { Code: ErrorCode.DemuxerNotFound } => (Tag(0xF8, 'D', 'E', 'M'), "Demuxer not found"),
            SharpFFException { Code: ErrorCode.StreamNotFound } => (Tag(0xF8, 'S', 'T', 'R'), "Stream not found"),
            SharpFFException { Code: ErrorCode.OptionNotFound } => (Tag(0xF8, 'O', 'P', 'T'), "Option not found"),
            _ => (-5, "Input/output error"),
        };
        _t.Begin(SectionId.Error);
        _t.Int("code", code);
        _t.Str("string", text);
        _t.End();
    }

    /// <summary>The versions of the C tree this is a port of; the compiler and configuration are those of the port.</summary>
    private void ShowVersion()
    {
        _t.Begin(SectionId.ProgramVersion);
        _t.Str("version", $"sff, port of {ProbeTables.Libraries[2]}");
        _t.Str("copyright", "Copyright (c) 2007-2026 the FFmpeg developers");
        _t.Str("compiler_ident", $".NET {Environment.Version}");
        _t.Str("configuration", "");
        _t.End();
    }

    private void ShowLibraries()
    {
        _t.Begin(SectionId.LibraryVersions);
        foreach (string name in ProbeTables.Libraries)
        {
            // libNAME MAJOR.MINOR.MICRO IDENT
            var f = name.Split(' ');
            var v = Array.ConvertAll(f[1].Split('.'), int.Parse);
            _t.Begin(SectionId.LibraryVersion);
            _t.Str("name", f[0]);
            _t.Int("major", v[0]);
            _t.Int("minor", v[1]);
            _t.Int("micro", v[2]);
            _t.Int("version", v[0] << 16 | v[1] << 8 | v[2]);
            _t.Str("ident", f[2]);
            _t.End();
        }
        _t.End();
    }

    private void ShowPixelFormats()
    {
        ReadOnlySpan<(string, PixFmtFlags)> flags = [("big_endian", PixFmtFlags.BigEndian), ("palette", PixFmtFlags.Palette), ("bitstream", PixFmtFlags.Bitstream),
            ("hwaccel", PixFmtFlags.HwAccel), ("planar", PixFmtFlags.Planar), ("rgb", PixFmtFlags.Rgb), ("alpha", PixFmtFlags.Alpha)];
        _t.Begin(SectionId.PixelFormats);
        foreach (var id in Enum.GetValues<PixelFormat>())
        {
            if (PixelFormats.TryGet(id) is not { } d) continue;
            _t.Begin(SectionId.PixelFormat);
            _t.Str("name", d.Name);
            _t.Int("nb_components", d.NbComponents);
            if (d.NbComponents >= 3 && !d.Has(PixFmtFlags.Rgb))
            {
                _t.Int("log2_chroma_w", d.Log2ChromaW);
                _t.Int("log2_chroma_h", d.Log2ChromaH);
            }
            else
            {
                _t.Opt("log2_chroma_w", "N/A");
                _t.Opt("log2_chroma_h", "N/A");
            }
            if (d.BitsPerPixel != 0) _t.Int("bits_per_pixel", d.BitsPerPixel); else _t.Opt("bits_per_pixel", "N/A");
            if (_show[(int)SectionId.PixelFormatFlags])
            {
                _t.Begin(SectionId.PixelFormatFlags);
                foreach (var (name, f) in flags) _t.Int(name, d.Has(f));
                _t.End();
            }
            if (_show[(int)SectionId.PixelFormatComponents] && d.NbComponents > 0)
            {
                _t.Begin(SectionId.PixelFormatComponents);
                for (int i = 0; i < d.NbComponents; i++)
                {
                    _t.Begin(SectionId.PixelFormatComponent);
                    _t.Int("index", i + 1);
                    _t.Int("bit_depth", d.Comp[i].Depth);
                    _t.End();
                }
                _t.End();
            }
            _t.End();
        }
        _t.End();
    }
}
