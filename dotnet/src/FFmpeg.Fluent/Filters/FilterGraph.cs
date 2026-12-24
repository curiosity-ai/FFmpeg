namespace FFmpeg.Fluent.Filters;

/// <summary>A filter graph with any number of inputs and outputs.</summary>
public sealed class FilterGraph
{
    internal readonly List<(FilterNode Node, string? Name)> Outputs = [];

    internal FilterGraph() { }

    /// <summary>A video stream of an input.</summary>
    /// <param name="input">0 for the first input.</param>
    /// <param name="index">Which video stream; null for the first.</param>
    public VideoNode Video(int input, int? index = null) => new($"{Text.Of(input)}:v" + (index is { } i ? ":" + Text.Of(i) : ""));

    /// <summary>An audio stream of an input.</summary>
    /// <param name="input">0 for the first input.</param>
    /// <param name="index">Which audio stream; null for the first.</param>
    public AudioNode Audio(int input, int? index = null) => new($"{Text.Of(input)}:a" + (index is { } i ? ":" + Text.Of(i) : ""));

    /// <summary>Makes a node an output of the graph. Give the name to <see cref="OutputOptions.Map(string)"/>.</summary>
    /// <param name="node">What is encoded.</param>
    /// <param name="name">Letters, digits and underscores.</param>
    public FilterGraph Output(FilterNode node, string name)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentException.ThrowIfNullOrEmpty(name);
        foreach (char c in name) if (!char.IsAsciiLetterOrDigit(c) && c != '_') throw new ArgumentException($"'{name}' may only have letters, digits and underscores.", nameof(name));
        Outputs.Add((node, name));
        return this;
    }

    /// <summary>Joins parts with video and audio one after the other. The parts must have the same size and sample rate.</summary>
    /// <param name="parts">Video and audio of each part.</param>
    public (VideoNode Video, AudioNode Audio) Concat(params (VideoNode Video, AudioNode Audio)[] parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var c = FilterNode.MakeCall("concat", [.. parts.SelectMany(static p => new FilterNode[] { p.Video, p.Audio })], 2, [("n", parts.Length), ("v", 1), ("a", 1)]);
        return (new(c, 0), new(c, 1));
    }
}

/// <summary>Pictures and sound that come from a filter and not from an input.</summary>
public static class Sources
{
    private static VideoNode Video(string name, params ReadOnlySpan<(string, object?)> options) => new(FilterNode.MakeCall(name, [], 1, options), 0);

    /// <summary>One colour.</summary>
    /// <param name="color">A name or "#RRGGBB".</param>
    /// <param name="width">In pixels.</param>
    /// <param name="height">In pixels.</param>
    /// <param name="duration">Null for ever.</param>
    /// <param name="frameRate">Pictures per second.</param>
    public static VideoNode Color(string color, int width, int height, TimeSpan? duration = null, double frameRate = 25) =>
        Video("color", ("c", color), ("s", $"{Text.Of(width)}x{Text.Of(height)}"), ("r", frameRate), ("d", duration));

    /// <summary>A moving test picture.</summary>
    /// <param name="width">In pixels.</param>
    /// <param name="height">In pixels.</param>
    /// <param name="duration">Null for ever.</param>
    /// <param name="frameRate">Pictures per second.</param>
    public static VideoNode TestPattern(int width, int height, TimeSpan? duration = null, double frameRate = 25) =>
        Video("testsrc2", ("s", $"{Text.Of(width)}x{Text.Of(height)}"), ("r", frameRate), ("d", duration));

    /// <summary>The first video of a file: an image for a watermark, for example.</summary>
    /// <param name="path">The file.</param>
    public static VideoNode File(string path) => Video("movie", ("filename", path));

    /// <summary>The first audio of a file.</summary>
    /// <param name="path">The file.</param>
    public static AudioNode AudioFile(string path) => new(FilterNode.MakeCall("amovie", [], 1, [("filename", path)]), 0);

    /// <summary>A sine tone.</summary>
    /// <param name="frequency">In hertz.</param>
    /// <param name="duration">Null for ever.</param>
    /// <param name="sampleRate">Samples per second.</param>
    public static AudioNode Tone(double frequency, TimeSpan? duration = null, int sampleRate = 44100) =>
        new(FilterNode.MakeCall("sine", [], 1, [("f", frequency), ("d", duration), ("r", sampleRate)]), 0);

    /// <summary>Silence.</summary>
    /// <param name="duration">Its length.</param>
    /// <param name="sampleRate">Samples per second.</param>
    /// <param name="layout">Such as "stereo".</param>
    public static AudioNode Silence(TimeSpan duration, int sampleRate = 44100, string layout = "stereo") =>
        new(FilterNode.MakeCall("anullsrc", [], 1, [("cl", layout), ("r", sampleRate), ("d", duration)]), 0);
}
