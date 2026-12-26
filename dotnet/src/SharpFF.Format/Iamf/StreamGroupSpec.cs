// Port of of_add_groups of fftools/ffmpeg_mux_init.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format.Core;
using SharpFF.Util;

namespace SharpFF.Format.Iamf;

/// <summary>Creates stream groups from the text of the -stream_group option.</summary>
public static class StreamGroupSpec
{
    private delegate bool Setter(string key, string value);

    private static readonly StreamGroupType?[] s_types =
    [
        null, StreamGroupType.IamfAudioElement, StreamGroupType.IamfMixPresentation, StreamGroupType.TileGrid, StreamGroupType.Lcevc, StreamGroupType.TrackReference, StreamGroupType.DolbyVision,
        StreamGroupType.GainMap, StreamGroupType.Alpha,
    ];

    /// <param name="text">The option.</param>
    /// <param name="groups">The groups so far; the new one is added.</param>
    /// <param name="streams">Number of output streams.</param>
    /// <param name="input">A group of an input file, by the index of the file and of the group.</param>
    /// <param name="disposition">Parses a disposition.</param>
    public static StreamGroup Add(string text, List<StreamGroup> groups, int streams, Func<int, int, StreamGroup> input, Func<string, Disposition> disposition)
    {
        // av_strtok: the first token, then the others without blanks in front
        int p = text.AsSpan().IndexOfAnyExcept(',');
        if (p < 0) throw SharpFFException.InvalidArgument("empty stream group specification");
        int comma = text.IndexOf(',', p);
        string token = comma < 0 ? text[p..] : text[p..comma];
        string? rest = comma < 0 ? null : text[(comma + 1)..];
        var pairs = Pairs(token);
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in pairs) options[k] = v;
        StreamGroup? source = null;
        if (options.TryGetValue("map", out string? map))
        {
            if (rest is not null) throw SharpFFException.InvalidArgument("Unexpected extra parameters when mapping a stream group");
            int at = 0;
            if (Number(map, ref at) is not { } file) throw SharpFFException.InvalidArgument("Invalid input file index");
            if (at < map.Length && map[at] == '=') at++;
            long index = Number(map, ref at) ?? 0;
            if (at < map.Length || index is < 0 or > int.MaxValue || file is < 0 or > int.MaxValue) throw SharpFFException.InvalidArgument($"Invalid input stream group index: {index}.");
            source = input((int)file, (int)index);
        }
        StreamGroupType type;
        if (source is not null) type = source.Type;
        else if (!options.TryGetValue("type", out string? name)) throw SharpFFException.InvalidArgument($"No type specified for Stream Group in \"{token}\"");
        else
        {
            type = name switch
            {
                "iamf_audio_element" => StreamGroupType.IamfAudioElement, "iamf_mix_presentation" => StreamGroupType.IamfMixPresentation, "lcevc" => StreamGroupType.Lcevc, "tref" => StreamGroupType.TrackReference,
                "gain_map" => StreamGroupType.GainMap,
                _ => s_types[(int)IamfOption.Number("type", name, 0, s_types.Length - 1)] ?? throw SharpFFException.InvalidArgument($"Invalid group type \"{name}\""),
            };
        }
        long id = options.TryGetValue("id", out string? t) ? (long)IamfOption.Number("id", t, 0, long.MaxValue) : 0;
        if (source is not null && source.Id != 0) id = source.Id;
        var g = new StreamGroup(type, (int)id);
        if (type == StreamGroupType.IamfAudioElement) g.Element = new();
        if (type == StreamGroupType.IamfMixPresentation) g.Mix = new();
        foreach (var (k, v) in options)
        {
            if (k is "map" or "type" or "st" or "stg" or "id") continue;
            if (k == "disposition") g.Disposition = disposition(v);
            else if (!Set(g, k, v)) throw SharpFFException.InvalidArgument($"Unknown group key {k}.");
        }
        foreach (var (k, v) in pairs) if (k == "st") AddStream(g, Index(v, streams, "stream"));
        foreach (var (k, v) in pairs)
        {
            if (k != "stg") continue;
            foreach (int s in groups[Index(v, groups.Count, "stream group")].StreamIndexes) AddStream(g, s);
        }
        if (source is not null) Copy(source, g, groups);
        else if (g.Element is { } e) Layers(e, Tokens(rest));
        else if (g.Mix is { } mix) Submixes(mix, Tokens(rest), groups);
        groups.Add(g);
        return g;
    }

    /// <summary>av_dict_parse_string with AV_DICT_MULTIKEY.</summary>
    private static List<(string Key, string Value)> Pairs(string s)
    {
        var r = new List<(string, string)>();
        for (int p = 0; p < s.Length;)
        {
            string key = OptionText.GetToken(s, ref p, "=");
            if (key.Length == 0 || p >= s.Length) throw SharpFFException.InvalidArgument($"Error parsing group specification {s}");
            p++;
            string value = OptionText.GetToken(s, ref p, ":");
            if (value.Length == 0) throw SharpFFException.InvalidArgument($"Error parsing group specification {s}");
            r.Add((key, value));
            if (p < s.Length) p++;
        }
        return r;
    }

    private static IEnumerable<string> Tokens(string? s) => s is null ? [] : s.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(static x => x.TrimStart(' ', '\n', '\t', '\r')).Where(static x => x.Length != 0);

    /// <summary>strtoll with base 0.</summary>
    private static long? Number(string s, ref int p)
    {
        while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
        int start = p;
        if (p < s.Length && s[p] is '+' or '-') p++;
        bool hex = p + 2 < s.Length && s[p] == '0' && s[p + 1] is 'x' or 'X' && char.IsAsciiHexDigit(s[p + 2]);
        if (hex) p += 2;
        long v = 0;
        int digits = p, radix = hex ? 16 : p < s.Length && s[p] == '0' ? 8 : 10;
        for (; p < s.Length && char.IsAsciiHexDigit(s[p]) && Convert.ToInt32(s[p].ToString(), 16) is var d && d < radix; p++) v = v > long.MaxValue / 32 ? v : v * radix + d;
        if (p > digits) return s[start] == '-' ? -v : v;
        p = start;
        return null;
    }

    private static int Index(string s, int count, string what)
    {
        int p = 0;
        long v = Number(s, ref p) ?? 0;
        return p == s.Length && v >= 0 && v < count ? (int)v : throw SharpFFException.InvalidArgument($"Invalid {what} index {v}");
    }

    private static void AddStream(StreamGroup g, int stream)
    {
        if (g.StreamIndexes.Contains(stream)) throw SharpFFException.InvalidArgument($"stream {stream} is already in the group");
        g.StreamIndexes.Add(stream);
    }

    /// <summary>Options of the parameters that depend on the type.</summary>
    private static bool Set(StreamGroup g, string k, string v)
    {
        switch (g.Type)
        {
            case StreamGroupType.IamfAudioElement: return g.Element!.Set(k, v);
            case StreamGroupType.IamfMixPresentation: return g.Mix!.Set(k, v);
            case StreamGroupType.TrackReference when k == "metadata_index": g.MetadataIndex = IamfOption.UInt(k, v); return true;
            case StreamGroupType.Lcevc or StreamGroupType.DolbyVision or StreamGroupType.GainMap or StreamGroupType.Alpha:
                if (k is "el_index" or "lcevc_index") g.EnhancementIndex = (int)IamfOption.Number(k, v, 0, int.MaxValue);
                else if (k == "video_size") (g.Width, g.Height) = ParseUtils.VideoSize(v);
                else return false;
                return true;
            default: return false;
        }
    }

    private static void SetAll(string s, string what, Setter set)
    {
        foreach (var (k, v) in OptionText.Dictionary(s)) if (!set(k, v)) throw SharpFFException.InvalidArgument($"Unknown {what} key {k}.");
    }

    private static bool Strip(ref string s, string prefix)
    {
        if (!s.StartsWith(prefix, StringComparison.Ordinal)) return false;
        s = s[prefix.Length..];
        return true;
    }

    /// <summary>of_parse_iamf_audio_element_layers.</summary>
    private static void Layers(IamfAudioElement e, IEnumerable<string> tokens)
    {
        (e.Demixing, e.ReconGain) = (new(IamfParamType.Demixing, 1), new(IamfParamType.ReconGain, 1));
        foreach (string token in tokens)
        {
            string s = token;
            if (Strip(ref s, "layer="))
            {
                var l = new IamfLayer();
                e.Layers.Add(l);
                SetAll(s, "layer", l.Set);
            }
            else if (Strip(ref s, "demixing=")) SetAll(s, "layer", (k, v) => e.Demixing.Set(k, v) || e.Demixing.SetSubblock(0, k, v));
            else if (Strip(ref s, "recon_gain=")) SetAll(s, "layer", (k, v) => e.ReconGain.Set(k, v) || e.ReconGain.SetSubblock(0, k, v));
            else SetAll(s, "layer", static (_, _) => false);
        }
        if (e.Layers.Count == 0) throw SharpFFException.InvalidArgument("No layer in audio element specification");
    }

    /// <summary>of_parse_iamf_submixes.</summary>
    private static void Submixes(IamfMixPresentation mix, IEnumerable<string> tokens, List<StreamGroup> groups)
    {
        foreach (string token in tokens)
        {
            string s = token;
            if (!Strip(ref s, "submix="))
            {
                Log.Error($"No submix in mix presentation specification \"{token}\""); // which is not an error for C
                return;
            }
            var submix = new IamfSubmix { Output = new(IamfParamType.MixGain, 0) };
            mix.Submixes.Add(submix);
            foreach (string part in s.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                string x = part.TrimStart(' ', '\n', '\t', '\r');
                if (Strip(ref x, "element="))
                {
                    var d = OptionText.Dictionary(x);
                    int index = d.Remove("stg", out string? stg) ? Index(stg, groups.Count, "stream group") : -1;
                    if (index < 0 || groups[index].Type != StreamGroupType.IamfAudioElement) throw SharpFFException.InvalidArgument($"Invalid or missing stream group index in submix element specification \"{x}\"");
                    var e = new IamfSubmixElement { AudioElementId = (uint)groups[index].Id, Config = new(IamfParamType.MixGain, 0) };
                    submix.Elements.Add(e);
                    foreach (var (k, v) in d) if (!e.Set(k, v)) throw SharpFFException.InvalidArgument($"Unknown submix key {k}.");
                }
                else if (Strip(ref x, "layout="))
                {
                    var l = new IamfSubmixLayout();
                    submix.Layouts.Add(l);
                    SetAll(x, "submix", l.Set);
                }
                else SetAll(x, "submix", submix.Set);
            }
            if (submix.Elements.Count == 0) throw SharpFFException.InvalidArgument($"No audio elements in submix specification \"{s}\"");
        }
    }

    /// <summary>of_map_group, which writes the group as text and parses that.</summary>
    private static void Copy(StreamGroup from, StreamGroup to, List<StreamGroup> groups)
    {
        if (from.Disposition != 0) to.Disposition = from.Disposition;
        if (from.EnhancementIndex != 0) to.EnhancementIndex = from.EnhancementIndex;
        if ((from.Width | from.Height) != 0) (to.Width, to.Height) = (from.Width, from.Height);
        if (from.MetadataIndex != 0) to.MetadataIndex = from.MetadataIndex;
        if (from.Grid is not null) to.Grid = from.Grid;
        if (from.Element is { } a)
        {
            var b = to.Element!;
            if (a.Type != 0) b.Type = a.Type;
            if (a.DefaultW != 0) b.DefaultW = a.DefaultW;
            (b.Demixing, b.ReconGain) = (Copy(a.Demixing, IamfParamType.Demixing), Copy(a.ReconGain, IamfParamType.ReconGain));
            b.Layers.AddRange(a.Layers);
            if (b.Layers.Count == 0) throw SharpFFException.InvalidArgument("No layer in audio element specification");
        }
        if (from.Mix is not { } m) return;
        if (m.Annotations.Count != 0) to.Mix!.Annotations = m.Annotations;
        foreach (var s in m.Submixes)
        {
            var c = new IamfSubmix { Output = Definition(s.Output), DefaultMixGain = s.DefaultMixGain };
            foreach (var e in s.Elements)
            {
                if (!groups.Exists(x => (uint)x.Id == e.AudioElementId && x.Type == StreamGroupType.IamfAudioElement)) throw SharpFFException.InvalidArgument("Invalid or missing stream group index in submix element");
                c.Elements.Add(new() { AudioElementId = e.AudioElementId, Config = Definition(e.Config), DefaultMixGain = e.DefaultMixGain, HeadphonesMode = e.HeadphonesMode, Annotations = e.Annotations });
            }
            c.Layouts.AddRange(s.Layouts);
            if (c.Elements.Count == 0) throw SharpFFException.InvalidArgument("No audio elements in submix specification");
            to.Mix!.Submixes.Add(c);
        }
    }

    private static IamfParam Copy(IamfParam? p, IamfParamType type)
    {
        var r = new IamfParam(type, 1);
        if (p is null) return r;
        (r.Id, r.Rate, r.Duration, r.ConstantDuration) = (p.Id, p.Rate, p.Duration, p.ConstantDuration);
        foreach (ref var s in p.Subblocks.AsSpan()) (r.Subblocks[0].Duration, r.Subblocks[0].Mode) = (s.Duration, s.Mode);
        return r;
    }

    /// <summary>The subblocks of a mix gain have options that the parser does not know.</summary>
    private static IamfParam Definition(IamfParam? p)
    {
        var r = new IamfParam(IamfParamType.MixGain, 0);
        if (p is null) return r;
        foreach (ref var s in p.Subblocks.AsSpan()) if (s.Duration != 1) throw SharpFFException.InvalidArgument("Unknown submix key subblock_duration.");
        (r.Id, r.Rate, r.Duration, r.ConstantDuration) = (p.Id, p.Rate, p.Duration, p.ConstantDuration);
        return r;
    }
}
