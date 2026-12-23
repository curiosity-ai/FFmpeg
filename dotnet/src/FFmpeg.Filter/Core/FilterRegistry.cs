using FFmpeg.Util;

namespace FFmpeg.Filter;

/// <summary>Known filters: name, option specification (C order; first name is canonical) and constructor.</summary>
public static partial class FilterRegistry
{
    private static readonly Dictionary<string, (string? Spec, Func<Filter> Create)> s_filters = [];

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

    private static void Add(string name, string spec, Func<Filter> create) => s_filters.Add(name, (spec, create));
    /// <summary>A filter whose options come from <see cref="FilterOptionTable"/>.</summary>
    private static void Add(string name, Func<Filter> create) => s_filters.Add(name, (null, create));
    private static FilterOptions MakeOptions(string name, string? spec) =>
        spec is null ? new(OptionInfo.ParseTable(FilterOptionTable.Get(name) ?? throw new InvalidOperationException(name))) : new(spec + " enable");
    public static IEnumerable<string> Names => s_filters.Keys;

    /// <summary>True when the filter has an option of that name.</summary>
    public static bool IsOption(string filter, string option) => s_filters.TryGetValue(filter, out var e) && MakeOptions(filter, e.Spec).IsKnown(option);

    public static Filter Create(string name)
    {
        if (!s_filters.TryGetValue(name, out var e)) throw new FFmpegException(ErrorCode.FilterNotFound, $"No such filter: '{name}'");
        var f = e.Create();
        f.Name = name;
        f.Options = MakeOptions(name, e.Spec);
        return f;
    }
}
