// Port of the stream mapping of fftools/ffmpeg_mux_init.c and ffmpeg_opt.c, and of the main loop of fftools/ffmpeg.c and ffmpeg_sched.c (LGPL-2.1-or-later).
using System.Diagnostics;
using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>
/// ffmpeg: connects inputs, filter graphs and outputs. Everything runs on one thread: a packet that is read is pushed through its
/// decoder, graph, encoder and muxer before the next one is read. The input that is furthest behind is read first.
/// </summary>
public static class Transcoder
{
    /// <summary>FFMPEG_ERROR_RATE_EXCEEDED.</summary>
    public const int ErrorRateExceeded = 69;

    /// <summary>Returns the exit status. Errors that stop the run are thrown.</summary>
    public static int Run(ToolOptions o)
    {
        LavfiDemuxer.Register();
        if (o.Outputs.Count == 0)
        {
            Log.Error("At least one output file must be specified");
            return 1;
        }
        var graphs = new List<FilterRunner>();
        var inputs = new List<InputFile>();
        var outputs = new List<OutputFile>();
        var cancel = o.Job?.Cancel ?? default;
        using var io = IOCancellation.Use(cancel);
        try
        {
            foreach (var g in o.ComplexFilters) graphs.Add(new(g, false) { Index = graphs.Count });
            foreach (var i in o.Inputs) inputs.Add(new(o, i, inputs.Count));
            graphs.AddRange(inputs.SelectMany(static i => i.GroupGraphs, static (_, g) => g.Graph));
            foreach (var g in graphs) if (!g.IsInternal) BindInputs(g, graphs, inputs);
            foreach (var f in o.Outputs)
            {
                TargetOption.Expand(f, inputs);
                var file = new OutputFile(o, f, outputs.Count);
                outputs.Add(file);
                file.FirstStream = outputs.Sum(static f => f.Streams.Count);
                CreateStreams(file, graphs, inputs);
                BindInternal(graphs, inputs);
                AddAttachments(file);
                file.Open(inputs);
            }
            foreach (var g in graphs)
                foreach (var x in g.Outputs)
                    if (x.Target is null && !g.IsInternal) throw SharpFFException.InvalidArgument($"Filter output '{x.Label ?? "unlabeled"}' of the complex filtergraph is not connected to anything");
            foreach (var g in graphs) if (g.IsInternal && g.Outputs[0].Target is null) g.Dispose();
            graphs.RemoveAll(static g => g.IsInternal && g.Outputs[0].Target is null);
            foreach (var i in inputs)
            {
                i.CorrectStartTime();
                i.Start();
            }
            if (o.Job is { } context) context.Expected = ExpectedTime(inputs, outputs);
            try { Loop(o.Job, graphs, inputs, outputs); }
            catch (Exception e) when (ExitStatus.Of(e) != 0 && !cancel.IsCancellationRequested)
            {   // as in C, what was written before the error is completed
                foreach (var f in outputs) try { f.Close(); } catch (Exception x) when (ExitStatus.Of(x) != 0) { }
                if (!RateExceeded(o, inputs)) throw;
                Log.Error(e.Message);
                return ErrorRateExceeded; // the first error counts: it stopped the filters
            }
            bool exceeded = RateExceeded(o, inputs);
            Exception? failure = null;
            foreach (var f in outputs)
            {
                cancel.ThrowIfCancellationRequested();
                try { f.Close(); }
                catch (Exception e) when (ExitStatus.Of(e) != 0)
                {
                    if (failure is not null || exceeded) Log.Error(e.Message);
                    failure ??= e;
                }
            }
            if (exceeded) return ErrorRateExceeded;
            if (failure is not null) throw failure;
            if (o.Job is { } job) Report(job, outputs);
            return 0;
        }
        finally
        {
            foreach (var f in outputs) f.Dispose();
            foreach (var g in graphs) g.Dispose();
            foreach (var i in inputs) i.Dispose();
        }
    }

    private static bool RateExceeded(ToolOptions o, List<InputFile> inputs)
    {
        float rate = inputs.Where(static i => i.Finished).SelectMany(static i => i.Streams).Select(static s => s.ErrorRate).DefaultIfEmpty().Max();
        if (rate <= o.MaxErrorRate) return false;
        Log.Error(FormattableString.Invariant($"Decode error rate {rate:G6} exceeds maximum {o.MaxErrorRate:G6}"));
        return true;
    }

    private static void Loop(JobContext? job, List<FilterRunner> graphs, List<InputFile> inputs, List<OutputFile> outputs)
    {
        var sources = graphs.FindAll(static g => g.Inputs.Count == 0);
        long reported = 0;
        bool stopped = false;
        while (!outputs.TrueForAll(static f => f.Finished))
        {
            if (job is not null)
            {
                job.Cancel.ThrowIfCancellationRequested();
                if (!stopped && job.Stop.IsCancellationRequested)
                {
                    stopped = true;
                    sources.Clear();
                    foreach (var i in inputs) i.Finish();
                    continue;
                }
                if (job.Progress is not null && Stopwatch.GetElapsedTime(reported) >= job.ProgressInterval)
                {
                    if (reported != 0) Report(job, outputs);
                    reported = Stopwatch.GetTimestamp();
                }
            }
            InputFile? file = null;
            foreach (var i in inputs) if (!i.Finished && (file is null || i.Progress < file.Progress)) file = i;
            FilterRunner? graph = null;
            foreach (var g in sources) if (!g.Finished && (graph is null || g.Progress < graph.Progress)) graph = g;
            if (graph is not null && (file is null || graph.Progress < file.Progress)) graph.Step();
            else if (file is not null) file.Step();
            else break;
        }
    }

    private static TimeSpan? ExpectedTime(List<InputFile> inputs, List<OutputFile> outputs)
    {
        long longest = 0;
        foreach (var i in inputs)
        {
            long d = i.Demuxer.Duration;
            if (d is > 0 and < long.MaxValue) d = Math.Max(0, d - (i.StartTime == FFConst.NoPts ? 0 : i.StartTime));
            else d = long.MaxValue;
            if (i.Loops != 0 && d != long.MaxValue) d = i.Loops < 0 ? long.MaxValue : (long)Int128.Min((Int128)d * (i.Loops + 1L), long.MaxValue);
            longest = Math.Max(longest, Math.Min(d, i.RecordingTime));
        }
        if (inputs.Count == 0) longest = long.MaxValue;
        long expected = outputs.Max(f => Math.Min(longest == long.MaxValue ? longest : Math.Max(0, longest - (f.StartTime == FFConst.NoPts ? 0 : f.StartTime)), f.RecordingTime));
        return expected is 0 or long.MaxValue ? null : TimeSpan.FromMicroseconds(expected);
    }

    private static void Report(JobContext job, List<OutputFile> outputs) =>
        job.Progress?.Invoke(new(TimeSpan.FromMicroseconds(outputs.Max(static f => f.Time)), outputs[0].VideoPackets, outputs.Sum(static f => f.Bytes)));

    // ----- complex graphs -----

    private static FilterOutput? FindOutput(List<FilterRunner> graphs, FilterRunner? except, string? label)
    {
        foreach (var g in graphs)
            if (g != except)
                foreach (var x in g.Outputs)
                    if (x.Target is null && (label is null ? !g.IsInternal : x.Label == label)) return x;
        return null;
    }

    /// <summary>fg_finalise_bindings for the graphs of stream groups: only those that something needs. The last ones may use the first ones.</summary>
    private static void BindInternal(List<FilterRunner> graphs, List<InputFile> inputs)
    {
        for (int i = graphs.Count - 1; i >= 0; i--)
            if (graphs[i] is { IsInternal: true, Bound: false } g && g.Outputs[0].Target is not null)
            {
                g.Bound = true;
                BindInputs(g, graphs, inputs);
            }
    }

    /// <summary>fg_complex_bind_input.</summary>
    private static void BindInputs(FilterRunner g, List<FilterRunner> graphs, List<InputFile> inputs)
    {
        foreach (var i in g.Inputs)
        {
            if (FindOutput(graphs, g, i.Label) is { } source)
            {
                source.Target = i;
                source.Name = $"fg:{g.Index}:{g.Inputs.IndexOf(i)}";
                i.Name = "(null)"; // C prints the missing name like this
                source.Sync = source.Type == MediaType.Video ? new() { Method = VideoSync.PassThrough } : null;
                source.EncoderTimeBase = "filter";
                i.Bound = true;
                continue;
            }
            InputStream? ist = null;
            if (i.Label is { } label)
            {
                var (file, spec) = SplitFileIndex(label);
                if ((uint)file >= (uint)inputs.Count) throw SharpFFException.InvalidArgument($"Invalid file index {file} in filtergraph description, label [{label}].");
                var d = inputs[file].Demuxer;
                var s = StreamSpecifier.Parse(spec, true);
                string rest = s.Rest;
                var view = i.Type == MediaType.Video ? ViewSpecifier.Parse(ref rest) : default;
                ist = inputs[file].Streams.Find(x => x.Par.CodecType == i.Type && s.Matches(d.Streams, x.St, d))
                    ?? throw SharpFFException.InvalidArgument($"Stream specifier '{spec}' in filtergraph description matches no streams.");
                ist.AddFilter(i, view);
                continue;
            }
            else
            {
                foreach (var f in inputs) ist ??= f.Streams.Find(x => x.Par.CodecType == i.Type && !x.Disabled && !x.Used);
                if (ist is null) throw SharpFFException.InvalidArgument($"Cannot find an unused {i.Type.ToString().ToLowerInvariant()} input stream to feed the unlabeled input pad.");
            }
            ist.AddFilter(i);
        }
    }

    private static (int File, string Spec) SplitFileIndex(string s)
    {
        int n = 0;
        while (n < s.Length && char.IsAsciiDigit(s[n])) n++;
        if (n == 0 || !int.TryParse(s.AsSpan(0, n), out int file)) return (s.StartsWith('-') ? -1 : 0, s);
        return (file, n < s.Length && s[n] == ':' ? s[(n + 1)..] : s[n..]);
    }

    // ----- mapping -----

    /// <summary>create_streams.</summary>
    private static void CreateStreams(OutputFile file, List<FilterRunner> graphs, List<InputFile> inputs)
    {
        var o = file.Options;
        bool video = !o.Flag("vn"), audio = !o.Flag("an"), subtitle = !o.Flag("sn");
        var maps = ParseMaps(o, inputs);
        foreach (var g in graphs)
            foreach (var x in g.Outputs)
            {
                if (x.Label is not null || x.Target is not null || g.IsInternal) continue;
                if (x.Type == MediaType.Video) video = false; else audio = false;
                _ = new OutputStream(file, x.Type, null, x);
            }
        if (maps is null)
        {
            if (video && file.DefaultCodec(MediaType.Video) != CodecId.None && BestVideo(inputs, file.Info.Name == "mp3") is var (v, g) && (v is not null || g is not null))
                _ = new OutputStream(file, MediaType.Video, v, g);
            if (audio && file.DefaultCodec(MediaType.Audio) != CodecId.None && BestAudio(inputs) is { } a) _ = new OutputStream(file, MediaType.Audio, a, null);
            if (subtitle && FirstSubtitle(file, inputs) is { } s) _ = new OutputStream(file, MediaType.Subtitle, s, null);
            return;
        }
        foreach (var (label, ist, view) in maps)
        {
            if (label is not null)
            {
                var x = FindOutput(graphs, null, label) ?? throw SharpFFException.InvalidArgument($"Output with label '{label}' does not exist in any defined filter graph, or was already used elsewhere.");
                _ = new OutputStream(file, x.Type, null, x);
                continue;
            }
            var type = ist!.Par.CodecType;
            if (type switch { MediaType.Subtitle => o.Flag("sn"), MediaType.Audio => o.Flag("an"), MediaType.Video => o.Flag("vn"), MediaType.Data => o.Flag("dn"), _ => false }) continue;
            if (type == MediaType.Unknown && !file.Global.CopyUnknown)
            {
                string message = $"Cannot map stream #{ist.File.Index}:{ist.St.Index} - unsupported type.";
                if (!file.Global.IgnoreUnknown) throw SharpFFException.InvalidArgument(message + " Use -ignore_unknown to ignore such streams, or -copy_unknown to copy them.");
                Log.Warn(message);
                continue;
            }
            _ = new OutputStream(file, type, ist, null, view: view);
        }
    }

    /// <summary>of_add_attachments.</summary>
    private static void AddAttachments(OutputFile file)
    {
        foreach (var o in file.Options.All("attach"))
        {
            byte[] data = File.ReadAllBytes(o.Value);
            if (data.Length == 0) throw SharpFFException.InvalidData($"Could not get size of the attachment {o.Value}.");
            var s = new OutputStream(file, MediaType.Attachment, null, null, data);
            string name = o.Value[(o.Value.LastIndexOf('/') + 1)..];
            Meta.Set(s.St.Metadata, "filename", name.Length > 0 ? name : o.Value, overwrite: false);
        }
    }

    /// <summary>opt_map: null when no -map option named a stream.</summary>
    private static List<(string? Label, InputStream? Stream, ViewSpecifier View)>? ParseMaps(FileOptions o, List<InputFile> inputs)
    {
        var list = new List<(string? Label, InputStream? Stream, ViewSpecifier View)>();
        bool named = false;
        foreach (var m in o.All("map"))
        {
            string s = m.Value;
            bool negative = s.StartsWith('-');
            if (negative) s = s[1..];
            if (s.StartsWith('['))
            {
                int end = s.IndexOf(']');
                list.Add(end > 1 ? (s[1..end], null, default) : throw SharpFFException.InvalidArgument($"Invalid output link label: {s}."));
                named = true;
                continue;
            }
            var (file, rest) = SplitFileIndex(s);
            if ((uint)file >= (uint)inputs.Count) throw SharpFFException.InvalidArgument($"Invalid input file index: {file}.");
            var spec = StreamSpecifier.Parse(rest, true);
            string tail = spec.Rest;
            var view = ViewSpecifier.Parse(ref tail);
            if (tail is not ("" or "?")) throw SharpFFException.InvalidArgument($"Trailing garbage after stream specifier: {tail}");
            var d = inputs[file].Demuxer;
            var matches = inputs[file].Streams.FindAll(x => spec.Matches(d.Streams, x.St, d));
            if (negative)
            {
                bool any = list.Count > 0;
                list.RemoveAll(x => x.Stream is not null && matches.Contains(x.Stream));
                if (!any && tail != "?") throw SharpFFException.InvalidArgument($"Stream map '{m.Value}' matches no streams.");
                continue;
            }
            int count = list.Count;
            foreach (var x in matches) if (!x.Disabled) list.Add((null, x, view));
            if (list.Count == count && tail != "?") throw SharpFFException.InvalidArgument($"Stream map '{m.Value}' matches {(matches.Count > 0 ? "disabled" : "no")} streams. To ignore this, add a trailing '?' to the map.");
            named |= list.Count > count;
        }
        return named ? list : null;
    }

    /// <summary>map_auto_video: the largest picture, with a bonus for default streams of the same file. The picture of a stream group competes too.</summary>
    private static (InputStream? Stream, FilterOutput? Group) BestVideo(List<InputFile> inputs, bool pictures)
    {
        FilterOutput? group = null;
        var stream = Best(inputs, MediaType.Video, x =>
        {
            if (pictures && (x.St.Disposition & Disposition.AttachedPic) == 0) return -1;
            if ((x.File.Streams.Count > 1 || inputs.Count > 1) && CodecDescriptors.TryGet(x.St.Par.CodecId) is { } d && (d.Props & CodecProps.Enhancement) != 0) return -1;
            if (!pictures && (x.St.Disposition & Disposition.AttachedPic) != 0) return 1;
            return x.St.Par.Width * (long)x.St.Par.Height;
        }, BestGroup, g => group = g);
        return (stream, stream is null ? group : null);
    }

    /// <summary>The group of the file with the highest score, and what the score is without the bonus for default groups.</summary>
    private static (FilterOutput? Output, long Score, long Plain) BestGroup(InputFile f)
    {
        (FilterOutput? Output, long Score, long Plain) best = default;
        foreach (var (g, graph) in f.GroupGraphs)
        {
            if (graph.Outputs[0].Target is not null) continue;
            long score = NewPackets(g);
            if (g.Grid is { } t) score += t.Width * (long)t.Height;
            else
            {
                score += g.Width * (long)g.Height;
                for (int i = 0; i < g.StreamIndexes.Count; i++)
                {
                    if (g.Children.TryGetValue(i, out var c)) score += NewPackets(c);
                    score += Bonus(c?.Disposition ?? f.Demuxer.Streams[g.StreamIndexes[i]].Disposition);
                }
            }
            long bonus = Bonus(g.Disposition);
            if (score + bonus > best.Score) best = (graph.Outputs[0], score + bonus, score);
        }
        return best;

        long NewPackets(StreamGroup g) => g.StreamIndexes.Exists(i => i >= 0 && f.Demuxer.Streams[i].NewPackets) ? NewPacketsBonus : 0;
        static long Bonus(Disposition d) => (d & Disposition.Default) != 0 ? DefaultBonus : 0;
    }

    /// <summary>map_auto_audio: the most channels.</summary>
    private static InputStream? BestAudio(List<InputFile> inputs) => Best(inputs, MediaType.Audio, static x => x.St.Par.ChannelLayout.Channels);

    private const long DefaultBonus = 5_000_000, NewPacketsBonus = 100_000_000;

    private static InputStream? Best(List<InputFile> inputs, MediaType type, Func<InputStream, long> score,
        Func<InputFile, (FilterOutput? Output, long Score, long Plain)>? bestGroup = null, Action<FilterOutput>? useGroup = null)
    {
        InputStream? best = null;
        long bestScore = 0;
        foreach (var f in inputs)
        {
            InputStream? fileBest = null;
            var (group, fileScore, plain) = bestGroup?.Invoke(f) ?? default;
            foreach (var s in f.Streams)
            {
                if (s.Disabled || s.St.Par.CodecType != type) continue;
                bool apic = type == MediaType.Video && (s.St.Disposition & Disposition.AttachedPic) != 0;
                if (score(s) is not (>= 0 and var own)) continue;
                long n = own + (!apic && s.St.NewPackets ? NewPacketsBonus : 0), total = n > 0 && !apic && (s.St.Disposition & Disposition.Default) != 0 ? n + DefaultBonus : n;
                if (total > fileScore) (fileBest, fileScore, plain) = (s, total, n);
            }
            if (plain <= bestScore || fileBest is null && group is null) continue;
            (best, bestScore) = (fileBest, plain);
            if (fileBest is null) useGroup!(group!);
        }
        return best;
    }

    /// <summary>map_auto_subtitle: the first one that the default codec of the format can represent, or any if a codec was given.</summary>
    private static InputStream? FirstSubtitle(OutputFile file, List<InputFile> inputs)
    {
        const CodecProps Kinds = CodecProps.TextSub | CodecProps.BitmapSub;
        bool chosen = file.Options.All("c").Any(static c => c.Spec == "s");
        var id = file.DefaultCodec(MediaType.Subtitle);
        if (!chosen && SubtitleRegistry.FindEncoder(id) is null) return null;
        var output = CodecDescriptors.TryGet(id);
        foreach (var f in inputs)
            foreach (var s in f.Streams)
            {
                if (s.Disabled || s.St.Par.CodecType != MediaType.Subtitle) continue;
                var input = CodecDescriptors.TryGet(s.St.Par.CodecId);
                if (chosen || input is not null && output is not null && ((input.Props & output.Props & Kinds) != 0 || input.Props == 0 || output.Props == 0)) return s;
            }
        return null;
    }
}
