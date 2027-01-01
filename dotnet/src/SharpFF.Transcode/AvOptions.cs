// The option look-ups of fftools/cmdutils.c and fftools/ffmpeg.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>Which option of the C libraries belongs to what: a letter for decoding (D), encoding (E), video (V), audio (A), subtitles (S) and flags (F).</summary>
internal static partial class AvOptions
{
    private static Dictionary<string, string> Table(string options)
    {
        var d = new Dictionary<string, string>();
        foreach (string s in options.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (s.LastIndexOf(':') is var c && c < s.Length - 1) d.TryAdd(s[..c], s[(c + 1)..]); // without flags an option cannot be set from outside
        return d;
    }

    private static (Dictionary<string, Dictionary<string, string>> ByName, Dictionary<string, string> All) Load((string Names, string Options)[] table)
    {
        var byName = new Dictionary<string, Dictionary<string, string>>();
        var all = new Dictionary<string, string>();
        foreach (var (names, options) in table)
        {
            var t = Table(options);
            foreach (string n in names.Split(',')) byName.TryAdd(n, t);
            byName.TryAdd(names, t);
            foreach (var (k, v) in t) all.TryAdd(k, v);
        }
        return (byName, all);
    }

    private static readonly Dictionary<string, string> s_codec = Table(Codec), s_format = Table(Format);
    private static readonly (Dictionary<string, Dictionary<string, string>> ByName, Dictionary<string, string> All)
        s_codecs = Load(Codecs()), s_demuxers = Load(Demuxers()), s_muxers = Load(Muxers()), s_protocols = Load(Protocols());

    /// <summary>An option of any codec; what is private to a codec comes first.</summary>
    private static string? CodecOption(string name) => s_codecs.All.GetValueOrDefault(name) ?? s_codec.GetValueOrDefault(name);
    private static string? FormatOption(string name) => s_protocols.All.GetValueOrDefault(name) ?? s_muxers.All.GetValueOrDefault(name) ?? s_demuxers.All.GetValueOrDefault(name) ?? s_format.GetValueOrDefault(name);

    private static string Stem(string name) => name.IndexOf(':') is >= 0 and var c ? name[..c] : name;

    /// <summary>opt_default: what an option "name[:specifier]" is for; flags have values that can be added up.</summary>
    public static (bool Codec, bool Format, bool Flags) Find(string option)
    {
        string name = Stem(option);
        string? codec = CodecOption(name) ?? (option[0] is 'v' or 'a' or 's' && option.Length > 1 ? s_codec.GetValueOrDefault(option[1..]) : null), format = FormatOption(option);
        return (codec is not null, format is not null, (format ?? codec)?.EndsWith('F') == true);
    }

    /// <summary>filter_codec_opts: the name that a codec knows an option by, or null. No codec takes all of them.</summary>
    public static string? ForCodec(string name, string? codec, bool encoder, MediaType type)
    {
        char prefix = type switch { MediaType.Video => 'v', MediaType.Audio => 'a', MediaType.Subtitle => 's', _ => '\0' };
        bool Fits(string? flags) => flags is not null && flags.Contains(encoder ? 'E' : 'D') && (prefix == 0 || flags.Contains(char.ToUpperInvariant(prefix)));
        if (Fits(s_codec.GetValueOrDefault(name)) || codec is null || Fits(s_codecs.ByName.GetValueOrDefault((encoder ? "E:" : "D:") + codec)?.GetValueOrDefault(name))) return name;
        if (codec.StartsWith("lib", StringComparison.Ordinal) && !s_codecs.ByName.ContainsKey((encoder ? "E:" : "D:") + codec)) return name; // the reference build lacks it
        if (name[0] == prefix && Fits(s_codec.GetValueOrDefault(name[1..]))) return name[1..];
        return CodecOption(name) is null ? name : null; // what the reference build lacks, for example the options of libvpx
    }

    /// <summary>check_avoptions_used, for one option that no stream took.</summary>
    public static void CheckUnused(string option, bool decode)
    {
        string name = Stem(option);
        if (CodecOption(name) is not { } flags || FormatOption(name) is not null) return;
        if (!flags.Contains(decode ? 'D' : 'E')) throw SharpFFException.InvalidArgument($"Codec AVOption {option} is not a {(decode ? "decoding" : "encoding")} option.");
        Log.Warn($"Codec AVOption {option} has not been used for any stream. The most likely reason is either wrong type (e.g. a video option with no video streams) or that it is a private option of some decoder which was not actually used for any stream.");
    }

    /// <summary>check_avoptions for an input: options that neither the demuxer nor the protocols of the URL took.</summary>
    public static void CheckInput(IEnumerable<string> options, string demuxer, IEnumerable<string> protocols)
    {
        var own = s_demuxers.ByName.GetValueOrDefault(demuxer);
        foreach (string o in options)
            if (!s_format.ContainsKey(o) && own?.ContainsKey(o) != true && !protocols.Any(p => s_protocols.ByName.GetValueOrDefault(p)?.ContainsKey(o) == true) && FormatOption(o) is not null)
                throw new SharpFFException(ErrorCode.OptionNotFound, $"Option {o} not found.");
    }

    public static bool IsDemuxerOption(string demuxer, string name) => s_demuxers.ByName.GetValueOrDefault(demuxer)?.ContainsKey(name) == true;
}
