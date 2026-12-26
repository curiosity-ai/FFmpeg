using FFmpeg.Codec;
using FFmpeg.Filter;
using FFmpeg.Fluent.Filters;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Fluent;

/// <summary>
/// Where everything starts: <c>Media.From("in.mkv").To("out.mp4").Run()</c>. The other methods here are ready-made jobs, which can be
/// changed before they run, and <see cref="Probe(string, CancellationToken)"/> tells what is in a file.
/// </summary>
public static partial class Media
{
    /// <summary>A job with an input file.</summary>
    /// <param name="path">A file, or a pattern such as "image%03d.png".</param>
    /// <param name="configure">Sets options.</param>
    public static MediaJob From(string path, Action<InputOptions>? configure = null) => new MediaJob().And(path, configure);

    /// <summary>A job that reads a stream, which is not closed.</summary>
    /// <param name="stream">Some formats must be able to seek in it.</param>
    /// <param name="configure">Sets options.</param>
    public static MediaJob From(Stream stream, Action<InputOptions>? configure = null) => new MediaJob().And(stream, configure);

    /// <summary>A job with an input that a filter makes.</summary>
    /// <param name="source">One of <see cref="Sources"/>, with filters if needed.</param>
    /// <param name="configure">Sets options.</param>
    public static MediaJob From(FilterNode source, Action<InputOptions>? configure = null) => new MediaJob().And(source, configure);

    /// <summary>A job with pictures of the program.</summary>
    /// <param name="width">In pixels.</param>
    /// <param name="height">In pixels.</param>
    /// <param name="frameRate">Pictures per second.</param>
    /// <param name="pixelFormat">Such as "bgra" or "yuv420p".</param>
    /// <param name="frames">All planes of a picture one after the other, without padding. The memory may be used again for the next picture.</param>
    public static MediaJob FromFrames(int width, int height, double frameRate, string pixelFormat, IEnumerable<ReadOnlyMemory<byte>> frames)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentNullException.ThrowIfNull(frames);
        if (!(frameRate > 0) || double.IsInfinity(frameRate)) throw new ArgumentOutOfRangeException(nameof(frameRate));
        var format = PixelFormats.FromName(pixelFormat);
        if (format == PixelFormat.None) throw new ArgumentException($"There is no pixel format '{pixelFormat}'.", nameof(pixelFormat));
        return new MediaJob().And(FrameSource.Format(width, height, ParseUtils.VideoRate(Text.Of(frameRate)), format, frames));
    }

    /// <summary>A job with sound of the program.</summary>
    /// <param name="sampleRate">Samples per second.</param>
    /// <param name="channels">Number of channels.</param>
    /// <param name="blocks">Interleaved samples between -1 and 1, in blocks of any length. The memory may be used again for the next block.</param>
    public static MediaJob FromSamples(int sampleRate, int channels, IEnumerable<ReadOnlyMemory<float>> blocks)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        ArgumentNullException.ThrowIfNull(blocks);
        return new MediaJob().And(SampleSource.Format(sampleRate, channels, blocks));
    }

    // ----- files -----

    /// <summary>Tells what is in a file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="cancellationToken">Gives up as soon as possible.</param>
    /// <exception cref="MediaException">The file cannot be read.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static MediaInfo Probe(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return MediaInfo.Read(() => FormatRegistry.Open(path), cancellationToken);
    }

    /// <summary>Tells what is in a stream, which is not closed. One that can seek is put back to where it was.</summary>
    /// <param name="stream">Some formats must be able to seek in it; see <see cref="Buffer"/>. One that cannot is used up.</param>
    /// <param name="cancellationToken">Gives up as soon as possible, also while the stream waits for data.</param>
    /// <exception cref="MediaException">The stream cannot be read.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static MediaInfo Probe(Stream stream, CancellationToken cancellationToken = default) => Probe(stream, cancellationToken.CanBeCanceled, cancellationToken);

    private static MediaInfo Probe(Stream stream, bool asynchronous, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(stream);
        long start = stream.CanSeek ? stream.Position : 0;
        try { return MediaInfo.Read(() => FormatRegistry.Open(asynchronous ? new CallerStream(stream, token) : stream), token); }
        finally { if (stream.CanSeek) stream.Position = start; }
    }

    /// <summary>Tells what is in a file, on a thread of its own, so that neither the caller nor the thread pool is blocked.</summary>
    /// <param name="path">The file.</param>
    /// <param name="cancellationToken">Gives up as soon as possible.</param>
    /// <exception cref="MediaException">The file cannot be read.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static Task<MediaInfo> ProbeAsync(string path, CancellationToken cancellationToken = default) => Work.Start(() => Probe(path, cancellationToken), cancellationToken);

    /// <summary>
    /// Tells what is in a stream, on a thread of its own, so that neither the caller nor the thread pool is blocked. The stream is only read
    /// with its asynchronous methods and is not closed. One that can seek is put back to where it was.
    /// </summary>
    /// <param name="stream">Some formats must be able to seek in it; see <see cref="Buffer"/>. One that cannot is used up.</param>
    /// <param name="cancellationToken">Gives up as soon as possible, also while the stream waits for data.</param>
    /// <exception cref="MediaException">The stream cannot be read.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static Task<MediaInfo> ProbeAsync(Stream stream, CancellationToken cancellationToken = default) =>
        Work.Start(() => Probe(stream, true, cancellationToken), cancellationToken);

    // ----- streams that cannot seek -----

    /// <summary>
    /// Makes a stream that can seek of one that cannot, such as an upload, to probe it and to use it for any number of jobs. It is read to its
    /// end and kept in memory if it is small and in a temporary file otherwise, which is deleted when the result is closed. A stream that can seek
    /// is not copied. For a single job, <see cref="InputOptions.Buffered"/> does the same.
    /// </summary>
    /// <param name="stream">Is not closed, and must stay open if it can seek.</param>
    /// <param name="memoryThreshold">The most bytes that are kept in memory; 0 to use a file always.</param>
    /// <param name="tempFolder">An existing folder for the file; null for the one of the system.</param>
    /// <param name="cancellationToken">Gives up as soon as possible, also while the stream waits for data. No file is left behind.</param>
    /// <returns>A stream to read from, which the caller must close.</returns>
    /// <exception cref="IOException">The stream cannot be read or the file not be written.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static Stream Buffer(Stream stream, int memoryThreshold = BufferedInput.DefaultThreshold, string? tempFolder = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        BufferedInput.Check(memoryThreshold, tempFolder);
        return BufferedInput.Open(stream, memoryThreshold, tempFolder, cancellationToken.CanBeCanceled, cancellationToken);
    }

    /// <summary>
    /// As <see cref="Buffer"/>, on a thread of its own, so that neither the caller nor the thread pool is blocked. The stream is only read with its
    /// asynchronous methods.
    /// </summary>
    /// <param name="stream">Is not closed, and must stay open if it can seek.</param>
    /// <param name="memoryThreshold">The most bytes that are kept in memory; 0 to use a file always.</param>
    /// <param name="tempFolder">An existing folder for the file; null for the one of the system.</param>
    /// <param name="cancellationToken">Gives up as soon as possible, also while the stream waits for data. No file is left behind.</param>
    /// <returns>A stream to read from, which the caller must close.</returns>
    /// <exception cref="IOException">The stream cannot be read or the file not be written.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static Task<Stream> BufferAsync(Stream stream, int memoryThreshold = BufferedInput.DefaultThreshold, string? tempFolder = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        BufferedInput.Check(memoryThreshold, tempFolder);
        return Work.Start(() => BufferedInput.Open(stream, memoryThreshold, tempFolder, true, cancellationToken), cancellationToken);
    }

    // ----- what there is -----

    private static IReadOnlyList<string> Encoders(MediaType type) => [.. CodecRegistry.Encoders.Where(e => CodecDescriptors.TryGet(e.Id)?.Type == type).Select(static e => e.Name).Order(StringComparer.Ordinal)];

    /// <summary>Names of all video encoders.</summary>
    public static IReadOnlyList<string> VideoEncoders => Encoders(MediaType.Video);
    /// <summary>Names of all audio encoders.</summary>
    public static IReadOnlyList<string> AudioEncoders => Encoders(MediaType.Audio);
    /// <summary>Names of all subtitle encoders.</summary>
    public static IReadOnlyList<string> SubtitleEncoders => [.. Codec.SubtitleRegistry.Encoders.Select(static e => e.Name).Order(StringComparer.Ordinal)];
    /// <summary>Names of all decoders.</summary>
    public static IReadOnlyList<string> Decoders =>
        [.. CodecRegistry.Decoders.Select(static d => d.Name).Concat(Codec.SubtitleRegistry.Decoders.Select(static d => d.Name)).Distinct().Order(StringComparer.Ordinal)];
    /// <summary>Names of all containers that can be written.</summary>
    public static IReadOnlyList<string> OutputFormats => [.. FormatRegistry.Muxers.SelectMany(static m => m.Name.Split(',')).Distinct().Order(StringComparer.Ordinal)];
    /// <summary>Names of all containers that can be read.</summary>
    public static IReadOnlyList<string> InputFormats => [.. FormatRegistry.Demuxers.SelectMany(static m => m.Name.Split(',')).Distinct().Order(StringComparer.Ordinal)];
    /// <summary>Names of all filters.</summary>
    public static IReadOnlyList<string> Filters => [.. FilterRegistry.Names.Order(StringComparer.Ordinal)];
}
