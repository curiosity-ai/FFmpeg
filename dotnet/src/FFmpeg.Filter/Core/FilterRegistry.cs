using System.Collections.Concurrent;
using FFmpeg.Util;

namespace FFmpeg.Filter;

/// <summary>Known filters: name, option specification (C order; first name is canonical) and constructor.</summary>
public static partial class FilterRegistry
{
    private static readonly ConcurrentDictionary<string, (string? Spec, Func<Filter> Create)> s_filters = [];

    /// <summary>What the package FFmpeg.Filter.Gpl adds, to say so when one of them is missing.</summary>
    private static readonly string[] s_gpl =
    [
        "blackframe", "boxblur", "codecview", "colormatrix", "cover_rect", "cropdetect", "delogo", "eq", "find_rect", "fspp", "histeq", "hqdn3d", "interlace", "kerndeint", "mcdeint", "mpdecimate", "mptestsrc",
        "nnedi", "owdenoise", "perlin", "perspective", "phase", "pp7", "pullup", "repeatfields", "sab", "signature", "smartblur", "spp", "stereo3d", "super2xsai", "tinterlace", "uspp", "vaguedenoiser",
    ];

    static FilterRegistry()
    {
        RegisterBasic();
        RegisterVideo();
        RegisterAudio();
        RegisterSources();
        RegisterAudioEffects();
        RegisterAudioDynamics();
        RegisterAudioAnalysis();
        RegisterColor();
        RegisterFields();
        RegisterDenoise();
        RegisterQuality();
        RegisterMulti();
        RegisterTemporal();
        RegisterTransform();
        RegisterStylize();
        RegisterShow();
        FilterSpec.AddTables(IndependentFilterTables.Filters, "");
        RegisterIndependent();
    }

    static partial void RegisterBasic();
    static partial void RegisterVideo();
    static partial void RegisterAudio();
    static partial void RegisterSources();
    static partial void RegisterAudioEffects();
    static partial void RegisterAudioDynamics();
    static partial void RegisterAudioAnalysis();
    static partial void RegisterColor();
    static partial void RegisterFields();
    static partial void RegisterDenoise();
    static partial void RegisterQuality();
    static partial void RegisterMulti();
    static partial void RegisterTemporal();
    static partial void RegisterTransform();
    static partial void RegisterStylize();
    static partial void RegisterShow();
    static partial void RegisterIndependent();

    internal static void Add(string name, string spec, Func<Filter> create) => Add(name, (spec, create));
    /// <summary>A filter whose options, flags and formats are described by FilterTables.g.cs.</summary>
    internal static void Add(string name, Func<Filter> create) => Add(name, (null, create));
    private static void Add(string name, (string?, Func<Filter>) e)
    {
        if (!s_filters.TryAdd(name, e)) throw new ArgumentException($"Filter '{name}' exists twice");
    }
    /// <summary>Adds a filter of the GPL package. It takes the place of the independent implementation of the same name, if there is one.</summary>
    internal static void AddOrReplace(string name, string? spec, Func<Filter> create) => s_filters[name] = (spec, create);
    private static FilterOptions NewOptions(string name, string? spec) => spec is null ? new(FilterSpec.Get(name)) : new(spec + " enable");
    public static IEnumerable<string> Names => s_filters.Keys;

    /// <summary>True when the filter has an option of that name.</summary>
    public static bool IsOption(string filter, string option) => s_filters.TryGetValue(filter, out var e) && NewOptions(filter, e.Spec).IsKnown(option);

    public static Filter Create(string name)
    {
        if (!s_filters.TryGetValue(name, out var e)) throw new FFmpegException(ErrorCode.FilterNotFound, $"No such filter: '{name}'"
            + (s_gpl.AsSpan().Contains(name) ? ". It is under the GPL and in the package FFmpeg.Filter.Gpl: add that and call GplFilters.Register()" : ""));
        var f = e.Create();
        f.Name = name;
        f.Options = NewOptions(name, e.Spec);
        return f;
    }
}
