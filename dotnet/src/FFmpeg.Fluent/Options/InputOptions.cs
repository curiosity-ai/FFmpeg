namespace FFmpeg.Fluent;

/// <summary>How an input is read.</summary>
public sealed class InputOptions : OptionSet<InputOptions>
{
    internal InputOptions() { }

    /// <summary>What <see cref="Buffered"/> was called with.</summary>
    internal (int Threshold, string? Folder)? Buffer { get; private set; }

    /// <summary>Starts at this time. Exact when the input is decoded; a stream copy starts at the key frame before it.</summary>
    /// <param name="position">Time from the start of the input.</param>
    public InputOptions Seek(TimeSpan position) => Set("ss", position);

    /// <summary>Starts this long before the end.</summary>
    /// <param name="beforeEnd">Time to the end of the input.</param>
    public InputOptions SeekFromEnd(TimeSpan beforeEnd) => Set("sseof", -beforeEnd.Duration());

    /// <summary>Reads only this much.</summary>
    /// <param name="duration">Time from where the input starts.</param>
    public InputOptions Take(TimeSpan duration) => Set("t", duration);

    /// <summary>Stops at this time of the input.</summary>
    /// <param name="position">Time from the start of the input.</param>
    public InputOptions Until(TimeSpan position) => Set("to", position);

    /// <summary>Repeats the input.</summary>
    /// <param name="times">How often it is repeated; null for ever.</param>
    public InputOptions Loop(int? times = null) => Set("stream_loop", times ?? -1);

    /// <summary>Repeats an image file, so that it becomes a video.</summary>
    /// <param name="duration">Length of the video.</param>
    /// <param name="frameRate">Pictures per second.</param>
    public InputOptions Still(TimeSpan duration, double frameRate = 25) => Set("loop", 1).Set("framerate", frameRate).Set("t", duration);

    /// <summary>
    /// Makes any stream work as input, also one that cannot seek, such as an upload: it is read to its end and kept before the job starts, in
    /// memory if it is small and in a temporary file otherwise, which is deleted when the job ends. MP4 and MOV files with their index at the end
    /// need this, and so do <see cref="SeekFromEnd"/> and <see cref="Loop"/>. Streams that can seek and files are read directly, as without this.
    /// Not for streams that do not end.
    /// </summary>
    /// <param name="memoryThreshold">The most bytes that are kept in memory; 0 to use a file always.</param>
    /// <param name="tempFolder">An existing folder for the file; null for the one of the system.</param>
    public InputOptions Buffered(int memoryThreshold = 64 * 1024 * 1024, string? tempFolder = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(memoryThreshold);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(memoryThreshold, Array.MaxLength);
        if (tempFolder is not null) ArgumentException.ThrowIfNullOrWhiteSpace(tempFolder);
        Buffer = (memoryThreshold, tempFolder);
        return this;
    }

    /// <summary>The format, for inputs that do not say it themselves.</summary>
    /// <param name="format">The container.</param>
    public InputOptions Format(Container format) => Set("f", format.Name);

    /// <summary>Uses this frame rate instead of the one in the file.</summary>
    /// <param name="fps">Pictures per second.</param>
    public InputOptions FrameRate(double fps) => Set("r", fps);

    /// <summary>Frame rate of a series of images.</summary>
    /// <param name="fps">Pictures per second.</param>
    public InputOptions ImageRate(double fps) => Set("framerate", fps);

    /// <summary>Moves all timestamps.</summary>
    /// <param name="offset">Positive: later.</param>
    public InputOptions Delay(TimeSpan offset) => Set("itsoffset", offset);

    /// <summary>Uses this decoder for the streams of a kind.</summary>
    /// <param name="kind">Kind of the streams.</param>
    /// <param name="name">Name of the decoder as in FFmpeg.</param>
    public InputOptions Decoder(StreamKind kind, string name) => Set("c:" + kind.Letter(), name);

    /// <summary>Threads of the decoders; without it they choose.</summary>
    /// <param name="count">1 to decode on one thread.</param>
    public InputOptions Threads(int count) => Set("threads", count);

    /// <summary>Does not turn pictures that say how they must be turned.</summary>
    public InputOptions NoAutoRotate() => Set("noautorotate");
}
