namespace FFmpeg.Fluent;

/// <summary>What an output contains and how it is encoded. Without any option the container chooses the codecs, and the best stream of each kind is taken.</summary>
public sealed class OutputOptions : OptionSet<OutputOptions>
{
    private int _attached;

    internal OutputOptions() { }

    private OutputOptions Append(List<string> more)
    {
        Arguments.AddRange(more);
        return this;
    }

    // ----- streams -----

    /// <summary>Options for all video streams.</summary>
    /// <param name="configure">Sets the options.</param>
    public OutputOptions Video(Action<VideoOptions> configure) => Configure(new VideoOptions(null), configure);
    /// <summary>Options for one video stream.</summary>
    /// <param name="index">0 for the first video stream of the output.</param>
    /// <param name="configure">Sets the options.</param>
    public OutputOptions Video(int index, Action<VideoOptions> configure) => Configure(new VideoOptions(index), configure);
    /// <summary>Options for all audio streams.</summary>
    /// <param name="configure">Sets the options.</param>
    public OutputOptions Audio(Action<AudioOptions> configure) => Configure(new AudioOptions(null), configure);
    /// <summary>Options for one audio stream.</summary>
    /// <param name="index">0 for the first audio stream of the output.</param>
    /// <param name="configure">Sets the options.</param>
    public OutputOptions Audio(int index, Action<AudioOptions> configure) => Configure(new AudioOptions(index), configure);
    /// <summary>Options for all subtitle streams.</summary>
    /// <param name="configure">Sets the options.</param>
    public OutputOptions Subtitles(Action<SubtitleOptions> configure) => Configure(new SubtitleOptions(null), configure);
    /// <summary>Options for one subtitle stream.</summary>
    /// <param name="index">0 for the first subtitle stream of the output.</param>
    /// <param name="configure">Sets the options.</param>
    public OutputOptions Subtitles(int index, Action<SubtitleOptions> configure) => Configure(new SubtitleOptions(index), configure);

    private OutputOptions Configure<T>(T options, Action<T> configure) where T : OptionSet<T>
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(options);
        return Append(options.Arguments);
    }

    /// <summary>Leaves the video out.</summary>
    public OutputOptions NoVideo() => Set("vn");
    /// <summary>Leaves the audio out.</summary>
    public OutputOptions NoAudio() => Set("an");
    /// <summary>Leaves the subtitles out.</summary>
    public OutputOptions NoSubtitles() => Set("sn");
    /// <summary>Takes all packets over without encoding them again.</summary>
    public OutputOptions CopyStreams() => Set("c", "copy");

    /// <summary>Takes every stream of an input, not only the best of each kind.</summary>
    /// <param name="input">0 for the first input.</param>
    public OutputOptions Map(int input) => Set("map", Text.Of(input));
    /// <summary>Takes the streams of one kind.</summary>
    /// <param name="input">0 for the first input.</param>
    /// <param name="kind">Kind of the streams.</param>
    /// <param name="index">Which of them, from 0; null for all.</param>
    /// <param name="optional">No error when there is none.</param>
    public OutputOptions Map(int input, StreamKind kind, int? index = null, bool optional = false) => Set("map", Spec(input, kind, index) + (optional ? "?" : ""));
    /// <summary>Takes a named output of <see cref="MediaJob.Graph(Action{Filters.FilterGraph})"/>.</summary>
    /// <param name="name">The name given to <see cref="Filters.FilterGraph.Output"/>.</param>
    public OutputOptions Map(string name) => Set("map", $"[{name.Trim('[', ']')}]");
    /// <summary>Leaves out streams that an earlier Map has taken.</summary>
    /// <param name="input">0 for the first input.</param>
    /// <param name="kind">Kind of the streams.</param>
    /// <param name="index">Which of them, from 0; null for all.</param>
    public OutputOptions Exclude(int input, StreamKind kind, int? index = null) => Set("map", "-" + Spec(input, kind, index));

    private static string Spec(int input, StreamKind kind, int? index) => $"{Text.Of(input)}:{kind.Letter()}" + (index is { } i ? ":" + Text.Of(i) : "");

    // ----- container -----

    /// <summary>The container; without it the extension of the file decides.</summary>
    /// <param name="format">One of <see cref="Container"/> or the name of a format.</param>
    public OutputOptions Format(Container format) => Set("f", format.Name);
    /// <summary>Puts the index of an MP4 or MOV file at its start, so that it plays while it is loaded.</summary>
    public OutputOptions FastStart() => Set("movflags", "+faststart");
    /// <summary>Writes an MP4 or MOV in fragments, which also works for streams that cannot seek.</summary>
    public OutputOptions Fragmented() => Set("movflags", "+frag_keyframe+empty_moov+default_base_moof");
    /// <summary>Drops the start of the output up to this time. Seeking in the input is faster.</summary>
    /// <param name="duration">Time from the start.</param>
    public OutputOptions Skip(TimeSpan duration) => Set("ss", duration);
    /// <summary>Ends the output after this time.</summary>
    /// <param name="duration">Time from its start.</param>
    public OutputOptions Take(TimeSpan duration) => Set("t", duration);
    /// <summary>Ends the output when it has about this size.</summary>
    /// <param name="bytes">Size of the file.</param>
    public OutputOptions MaxSize(long bytes) => Set("fs", bytes);
    /// <summary>Ends the output with its shortest stream.</summary>
    public OutputOptions Shortest() => Set("shortest");

    /// <summary>A tag of the file.</summary>
    /// <param name="key">Such as "title" or "artist".</param>
    /// <param name="value">Empty to remove it.</param>
    public OutputOptions Metadata(string key, string value) => Set("metadata", $"{key}={value}");
    /// <summary>Takes the tags of this input.</summary>
    /// <param name="input">0 for the first input.</param>
    public OutputOptions MetadataFrom(int input) => Set("map_metadata", Text.Of(input));
    /// <summary>Drops all tags of the inputs.</summary>
    public OutputOptions NoMetadata() => Set("map_metadata", "-1");
    /// <summary>Takes the chapters of this input.</summary>
    /// <param name="input">0 for the first input.</param>
    public OutputOptions ChaptersFrom(int input) => Set("map_chapters", Text.Of(input));
    /// <summary>Drops the chapters.</summary>
    public OutputOptions NoChapters() => Set("map_chapters", "-1");
    /// <summary>Attaches a file, such as a font to a Matroska file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="mimeType">Such as "font/ttf".</param>
    public OutputOptions Attach(string path, string mimeType) => Set("attach", path).Set($"metadata:s:t:{Text.Of(_attached++)}", $"mimetype={mimeType}");
    /// <summary>Writes no version names, dates or random numbers, so that the same input gives the same file.</summary>
    public OutputOptions Reproducible() => Set("bitexact");
}
