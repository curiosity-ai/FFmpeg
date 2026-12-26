using System.Diagnostics;
using FFmpeg.Fluent.Filters;
using FFmpeg.Transcode;
using FFmpeg.Util;

namespace FFmpeg.Fluent;

/// <summary>
/// Inputs, filters and outputs, and what to do with them. Made by <see cref="Media"/>. Nothing happens before <see cref="Run"/> or
/// <see cref="RunAsync"/>; a job may run several times, unless it reads a stream that cannot go back.
/// </summary>
public sealed class MediaJob
{
    private readonly List<(string Url, InputOptions Options)> _inputs = [];
    private readonly List<(string Url, OutputOptions Options)> _outputs = [];
    private readonly List<string> _graphs = [], _global = [];
    private readonly List<Action<JobContext>> _bindings = [];
    private readonly List<Action> _before = [], _after = [];
    private bool _overwrite;
    private Action<MediaProgress>? _progress;
    private Action<MediaMessage>? _log;
    private MediaLogLevel _level = MediaLogLevel.Warning;
    private CancellationToken _stop;

    internal MediaJob() { }

    // ----- inputs -----

    /// <summary>Adds an input file.</summary>
    /// <param name="path">A file, or a pattern such as "image%03d.png".</param>
    /// <param name="configure">Sets options.</param>
    public MediaJob And(string path, Action<InputOptions>? configure = null) => AddInput(Text.File(path), configure);

    /// <summary>Adds an input that is read from a stream, which is not closed. One that can seek is put back to where it was after the job.</summary>
    /// <param name="stream">Some formats must be able to seek in it; see <see cref="InputOptions.Buffered"/>.</param>
    /// <param name="configure">Sets options.</param>
    public MediaJob And(Stream stream, Action<InputOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        string url = $"input-stream:{Text.Of(_inputs.Count)}";
        if (stream.CanSeek)
        {
            long start = stream.Position;
            _before.Add(() => stream.Position = start);
            _after.Add(() => { if (stream.CanSeek) stream.Position = start; });
        }
        _bindings.Add(c => c.Streams[url] = stream);
        return AddInput(url, configure);
    }

    /// <summary>Adds an input that a filter makes.</summary>
    /// <param name="source">One of <see cref="Sources"/>, with filters if needed.</param>
    /// <param name="configure">Sets options.</param>
    public MediaJob And(FilterNode source, Action<InputOptions>? configure = null) =>
        AddInput(GraphText.Simple(source) ?? throw new ArgumentException("The source needs a filter.", nameof(source)), o => { o.Format("lavfi"); configure?.Invoke(o); });

    internal MediaJob And(FFmpeg.Format.DemuxerInfo source)
    {
        string url = $"input-data:{Text.Of(_inputs.Count)}";
        _bindings.Add(c => c.Sources[url] = source);
        return AddInput(url, null);
    }

    private MediaJob AddInput(string url, Action<InputOptions>? configure)
    {
        var o = new InputOptions();
        configure?.Invoke(o);
        _inputs.Add((url, o));
        return this;
    }

    // ----- filters -----

    /// <summary>Adds a filter graph with one output, which goes into the first output file.</summary>
    /// <param name="build">Takes streams of the inputs from the graph and returns what is encoded.</param>
    public MediaJob Graph(Func<FilterGraph, FilterNode> build)
    {
        ArgumentNullException.ThrowIfNull(build);
        _graphs.Add(GraphText.Complex([(build(new()), null)]));
        return this;
    }

    /// <summary>Adds a filter graph with any number of outputs. Each needs <see cref="FilterGraph.Output"/> and <see cref="OutputOptions.Map(string)"/>.</summary>
    /// <param name="build">Takes streams of the inputs from the graph and gives it outputs.</param>
    public MediaJob Graph(Action<FilterGraph> build)
    {
        ArgumentNullException.ThrowIfNull(build);
        var g = new FilterGraph();
        build(g);
        if (g.Outputs.Count == 0) throw new InvalidOperationException("The graph has no output.");
        _graphs.Add(GraphText.Complex(g.Outputs));
        return this;
    }

    // ----- outputs -----

    /// <summary>Adds an output file. The extension decides the container and, with it, the codecs.</summary>
    /// <param name="path">A file, or a pattern such as "image%03d.png".</param>
    /// <param name="configure">Sets options.</param>
    public MediaJob To(string path, Action<OutputOptions>? configure = null) => AddOutput(Text.File(path), configure);

    /// <summary>Adds an output that is written to a stream, which is not closed.</summary>
    /// <param name="stream">MP4 and some other formats must be able to seek in it; see <see cref="OutputOptions.Fragmented"/>.</param>
    /// <param name="format">The container.</param>
    /// <param name="configure">Sets options.</param>
    public MediaJob To(Stream stream, Container format, Action<OutputOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        string url = $"output-stream:{Text.Of(_outputs.Count)}";
        _bindings.Add(c => c.Streams[url] = stream);
        return AddOutput(url, o => { o.Format(format); configure?.Invoke(o); });
    }

    /// <summary>Decodes and filters without writing anything, to check a file or to read what filters report in the log.</summary>
    /// <param name="configure">Sets options.</param>
    public MediaJob ToNothing(Action<OutputOptions>? configure = null) => AddOutput("-", o => { o.Format("null"); configure?.Invoke(o); });

    /// <summary>Gives every picture to the program.</summary>
    /// <param name="handler">The picture is only valid until it returns.</param>
    /// <param name="pixelFormat">Such as "bgra"; null for the format of the video.</param>
    /// <param name="configure">Sets options, such as filters.</param>
    public MediaJob ToFrames(Action<VideoFrame> handler, string? pixelFormat = null, Action<OutputOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return ToSink(FrameSink.Format(handler), o =>
        {
            o.NoAudio().NoSubtitles();
            if (pixelFormat is not null) o.Video(v => v.PixelFormat(pixelFormat));
            configure?.Invoke(o);
        });
    }

    /// <summary>Gives the sound to the program as interleaved 32-bit floating point.</summary>
    /// <param name="handler">The samples are only valid until it returns.</param>
    /// <param name="sampleRate">Null for the rate of the sound.</param>
    /// <param name="channels">Null for the channels of the sound.</param>
    /// <param name="configure">Sets options, such as filters.</param>
    public MediaJob ToSamples(Action<AudioBlock> handler, int? sampleRate = null, int? channels = null, Action<OutputOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return ToSink(SampleSink.Format(handler), o =>
        {
            o.NoVideo().NoSubtitles();
            o.Audio(a =>
            {
                if (sampleRate is { } r) a.SampleRate(r);
                if (channels is { } c) a.Channels(c);
            });
            configure?.Invoke(o);
        });
    }

    /// <summary>Changes the options of the last output, for example of a ready-made job. An option that is set again gets the new value.</summary>
    /// <param name="configure">Sets options.</param>
    public MediaJob WithOutput(Action<OutputOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (_outputs.Count == 0) throw new InvalidOperationException("The job has no output yet.");
        configure(_outputs[^1].Options);
        return this;
    }

    private MediaJob ToSink(FFmpeg.Format.MuxerInfo sink, Action<OutputOptions> configure)
    {
        string url = $"output-data:{Text.Of(_outputs.Count)}";
        _bindings.Add(c => c.Sinks[url] = sink);
        return AddOutput(url, configure);
    }

    private MediaJob AddOutput(string url, Action<OutputOptions>? configure)
    {
        var o = new OutputOptions();
        configure?.Invoke(o);
        _outputs.Add((url, o));
        return this;
    }

    // ----- the run -----

    /// <summary>Replaces output files that exist. Without it they are an error.</summary>
    public MediaJob Overwrite()
    {
        _overwrite = true;
        return this;
    }

    /// <summary>An option of FFmpeg that belongs to no file, without the leading "-".</summary>
    /// <param name="name">Such as "max_error_rate".</param>
    /// <param name="value">Null for an option without a value.</param>
    public MediaJob GlobalOption(string name, object? value = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        name = name.TrimStart('-');
        if (name is "v" or "loglevel") throw new ArgumentException("Use OnLog: this option would change the log of the whole program.", nameof(name));
        _global.Add("-" + name);
        if (value is not null) _global.Add(Text.Of(value));
        return this;
    }

    /// <summary>Reports how far the job is, about ten times a second and at the end, on the thread that does the work.</summary>
    /// <param name="handler">Should return soon.</param>
    public MediaJob OnProgress(Action<MediaProgress> handler)
    {
        _progress = handler;
        return this;
    }

    /// <summary>Gets the messages while the job runs. They are also in the result.</summary>
    /// <param name="handler">Called on the thread that has the message.</param>
    /// <param name="level">The least important messages that are wanted.</param>
    public MediaJob OnLog(Action<MediaMessage>? handler, MediaLogLevel level = MediaLogLevel.Warning)
    {
        (_log, _level) = (handler, level);
        return this;
    }

    /// <summary>Ends the inputs early and completes the outputs, as "q" does in ffmpeg. To give up instead, cancel the token of <see cref="Run"/> or <see cref="RunAsync"/>.</summary>
    /// <param name="token">When it is cancelled, the job ends.</param>
    public MediaJob StopWhen(CancellationToken token)
    {
        _stop = token;
        return this;
    }

    /// <summary>The same job as arguments of the ffmpeg program. Streams and data of the program have a name in place of a file.</summary>
    public IReadOnlyList<string> ToArguments()
    {
        var a = new List<string>(_global);
        if (_overwrite) a.Add("-y");
        foreach (var (url, o) in _inputs)
        {
            a.AddRange(o.Arguments);
            a.Add("-i");
            a.Add(url);
        }
        foreach (var g in _graphs)
        {
            a.Add("-filter_complex");
            a.Add(g);
        }
        foreach (var (url, o) in _outputs)
        {
            a.AddRange(o.Arguments);
            a.Add(url);
        }
        return a;
    }

    /// <summary>Does the work on this thread, which waits until it is done.</summary>
    /// <param name="cancellationToken">
    /// Gives up as soon as possible, wherever the job is: opening the inputs, waiting for a stream, or completing the outputs. Files that
    /// were begun stay, but are not complete.
    /// </param>
    /// <exception cref="MediaException">Something is wrong with the files or the options.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public MediaResult Run(CancellationToken cancellationToken = default) => Execute(cancellationToken.CanBeCanceled, cancellationToken);

    private MediaResult Execute(bool asynchronous, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_inputs.Count == 0 && _graphs.Count == 0) throw new InvalidOperationException("The job has no input.");
        if (_outputs.Count == 0) throw new InvalidOperationException("The job has no output: call one of the To methods.");
        var arguments = ToArguments();
        var messages = new List<MediaMessage>();
        var last = default(JobProgress);
        long started = Stopwatch.GetTimestamp();
        var context = new JobContext { Cancel = cancellationToken, Stop = _stop };
        context.Progress = p =>
        {
            last = p;
            _progress?.Invoke(new(p.Time, context.Expected, p.VideoFrames, p.Bytes, Stopwatch.GetElapsedTime(started)));
        };
        foreach (var b in _bindings) b(context);
        if (asynchronous) foreach (var (url, stream) in context.Streams.ToArray()) context.Streams[url] = new CallerStream(stream, cancellationToken);
        var copies = new List<Stream>();
        using (Log.Capture((LogLevel)_level, (l, text) =>
        {
            var m = new MediaMessage((MediaLogLevel)l, text);
            lock (messages) messages.Add(m);
            _log?.Invoke(m);
        }))
        {
            try
            {
                foreach (var b in _before) b();
                foreach (var (url, o) in _inputs)
                    if (o.Buffer is { } buffer && context.Streams.TryGetValue(url, out var stream) && !stream.CanSeek)
                    {
                        copies.Add(BufferedInput.Copy(stream, buffer.Threshold, buffer.Folder, cancellationToken));
                        context.Streams[url] = copies[^1];
                    }
                var options = ToolOptions.Parse([.. arguments]);
                options.Job = context;
                int status = Transcoder.Run(options);
                cancellationToken.ThrowIfCancellationRequested(); // the last bytes may be missing
                if (status != 0) throw new MediaException(messages.FindLast(static m => m.Level == MediaLogLevel.Error)?.Text ?? $"The job failed with status {status}.", MediaError.Failed, arguments, messages, null);
            }
            catch (Exception e) when (Work.IsCancellation(e, cancellationToken)) { throw Work.Cancelled(e, cancellationToken); }
            catch (Exception e) when (ExitStatus.Of(e) != 0)
            {
                throw new MediaException(e.Message, MediaErrors.Of(e), arguments, messages, e);
            }
            finally
            {
                foreach (var c in copies) c.Dispose();
                foreach (var a in _after) a();
            }
        }
        return new(last.Time, last.VideoFrames, last.Bytes, Stopwatch.GetElapsedTime(started), messages);
    }

    /// <summary>
    /// Does the work on a thread of its own, so that neither the caller nor the thread pool is blocked. Streams of the program are only read,
    /// written and flushed with their asynchronous methods. Handlers are called on the thread of the job.
    /// </summary>
    /// <param name="cancellationToken">
    /// Gives up as soon as possible, wherever the job is: opening the inputs, waiting for a stream, or completing the outputs. Files that
    /// were begun stay, but are not complete. The task ends as cancelled when the job no longer uses its files and streams.
    /// </param>
    /// <exception cref="MediaException">Something is wrong with the files or the options.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public Task<MediaResult> RunAsync(CancellationToken cancellationToken = default) =>
        Work.Start(() => Execute(true, cancellationToken), cancellationToken);
}
