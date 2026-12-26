using SharpFF.Format;

namespace SharpFF.Transcode;

/// <summary>How far a run is.</summary>
/// <param name="Time">The end of what was written so far, the largest of all outputs.</param>
/// <param name="VideoFrames">Video packets in the first output.</param>
/// <param name="Bytes">Size of the packets in all outputs.</param>
internal readonly record struct JobProgress(TimeSpan Time, long VideoFrames, long Bytes);

/// <summary>What a program that calls <see cref="Transcoder"/> can give to a run and a command line can not.</summary>
internal sealed class JobContext
{
    /// <summary>Stops the run with an <see cref="OperationCanceledException"/>. The outputs are not completed.</summary>
    public CancellationToken Cancel;
    /// <summary>Ends the inputs, as "q" does in ffmpeg. The outputs are completed.</summary>
    public CancellationToken Stop;
    public Action<JobProgress>? Progress;
    /// <summary>How long the longest output will probably be; null when an input does not say how long it is. Set before the first report.</summary>
    public TimeSpan? Expected;
    public TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>Streams of the caller by the URL that stands for them. They are not closed.</summary>
    public readonly Dictionary<string, Stream> Streams = [];
    /// <summary>Demuxers and muxers of the caller by the URL that stands for them.</summary>
    public readonly Dictionary<string, DemuxerInfo> Sources = [];
    public readonly Dictionary<string, MuxerInfo> Sinks = [];
}
