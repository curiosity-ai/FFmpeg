// Port of libavfilter/graphparser.c and the format negotiation of libavfilter/avfiltergraph.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.SwScale;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>AVFilterGraph: parses a description, negotiates formats and runs frames through the filters.</summary>
public sealed class FilterGraph : IDisposable
{
    private readonly List<Filter> _filters = [];
    private readonly Stack<Frame> _free = new();
    private readonly List<BufferSource> _inputs = [];
    private readonly List<BufferSink> _outputs = [];
    private readonly List<(Filter F, int Pad, string? Label)> _openInputs = [], _openOutputs = [];
    private int _autoCount;
    internal IReadOnlyList<Filter> Filters => _filters;

    /// <summary>Options for scale filters that do not set them (e.g. "sws_flags=bilinear").</summary>
    public string ScaleOptions { get; set; } = "";
    public string ResampleOptions { get; set; } = "";
    /// <summary>The stereo downmix matrix in the side data of the input, for the conversions of its layout.</summary>
    public double[]? DownmixMatrix { get; set; }
    /// <summary>avfilter_graph_set_auto_convert.</summary>
    public bool AutoConvert { get; set; } = true;
    public IReadOnlyList<BufferSink> Sinks => _outputs;
    public IReadOnlyList<(Filter Filter, int Pad, string? Label)> OpenInputs => _openInputs;
    public IReadOnlyList<(Filter Filter, int Pad, string? Label)> OpenOutputs => _openOutputs;

    /// <summary>ff_load_image: decodes the first picture of a file. Set by the application, as this library has no decoders.</summary>
    public static Func<string, Frame>? ImageLoader { get; set; }
    internal static Frame LoadImage(string file) => ImageLoader?.Invoke(file) ?? throw SharpFFException.InvalidArgument($"cannot load the image {file}");

    /// <summary>Opens files for the movie filters. Set by the application, as this library has no demuxers.</summary>
    public static Func<MovieRequest, IMovieReader>? MovieOpener { get; set; }

    internal Frame NewFrame() => _free.TryPop(out var f) ? f : new Frame();
    internal void Recycle(Frame f)
    {
        f.Unref();
        if (_free.Count < 64) _free.Push(f);
    }

    /// <summary>avfilter_graph_send_command: target is a filter or instance name or "all"; false when no filter took the command.</summary>
    internal bool SendCommand(string target, string cmd, string arg, bool one = false)
    {
        bool any = false;
        foreach (var f in _filters)
            if (target == "all" || target == f.Instance || target == f.Name)
            {
                any |= f.Command(cmd, arg);
                if (any && one) break;
            }
        return any;
    }

    private bool _anyReady, _running;
    /// <summary>The graph has a graphmonitor: filters run in the order of C, one at a time, with a queue at every link.</summary>
    internal bool ShowsQueues;
    /// <summary>In such graphs everything stops once the sink that was asked has a frame.</summary>
    internal BufferSink? Wanted;

    /// <summary>Several requests are made at once: nothing runs in between.</summary>
    internal bool Holding;

    /// <summary>ff_filter_set_ready.</summary>
    internal void SetReady(Filter f, int priority)
    {
        f.Priority = Math.Max(f.Priority, priority);
        _anyReady = true;
    }

    /// <summary>ff_filter_graph_run_once, until no filter is ready.</summary>
    internal void RunReady()
    {
        if (_running || Holding || !_anyReady) return;
        _running = true;
        try
        {
            while (true)
            {
                if (ShowsQueues && Wanted is { Available: true }) return;
                Filter? next = null;
                foreach (var f in _filters) if (f.Priority > (next?.Priority ?? 0)) next = f;
                if (next is null) break;
                next.RunOnce();
            }
            _anyReady = false;
        }
        finally { _running = false; }
    }

    private double[] _scratch = [];
    /// <summary>A work buffer that is valid until the next call.</summary>
    internal Span<double> Scratch(int count)
    {
        if (_scratch.Length < count) _scratch = new double[Math.Max(count, 2 * _scratch.Length)];
        return _scratch.AsSpan(0, count);
    }

    // ----- construction -----

    public Filter Create(string name, string args = "", string? instance = null)
    {
        var f = FilterRegistry.Create(name);
        f.Graph = this;
        f.Instance = instance ?? name;
        if (name == "scale" && ScaleOptions.Length > 0) f.Options.Parse(name, ScaleOptions);
        string? enable = null;
        if (args.Length > 0) ParseArgs(f, args, ref enable);
        f.Init();
        if (enable is not null) f.ParseEnable(enable);
        (f.Inputs, f.Outputs) = (new Link?[f.InputTypes.Length], new Link?[f.OutputTypes.Length]);
        _filters.Add(f);
        return f;
    }

    private static void ParseArgs(Filter f, string args, ref string? enable)
    {
        f.Options.Parse(f.Name, args);
        enable = f.Options.Get("enable");
    }

    public static void Connect(Filter src, int srcPad, Filter dst, int dstPad)
    {
        if (src.OutputTypes[srcPad] != dst.InputTypes[dstPad]) throw SharpFFException.InvalidArgument($"Media type mismatch between the '{src.Name}' filter output pad {srcPad} and the '{dst.Name}' filter input pad {dstPad}");
        var l = new Link { Src = src, SrcPad = srcPad, Dst = dst, DstPad = dstPad, Type = src.OutputTypes[srcPad] };
        src.Outputs[srcPad] = l;
        dst.Inputs[dstPad] = l;
    }

    private sealed record Node(Filter Filter, List<string> In, List<string> Out);

    /// <summary>avfilter_graph_segment_parse and friends. Unconnected pads end up in OpenInputs / OpenOutputs.</summary>
    public void Parse(string s)
    {
        const string blanks = " \n\t\r";
        int p = 0;
        void Skip() { while (p < s.Length && blanks.Contains(s[p])) p++; }
        List<string> Labels()
        {
            var r = new List<string>();
            while (p < s.Length && s[p] == '[')
            {
                p++;
                var n = FilterOptions.GetToken(s, ref p, "]");
                if (n.Length == 0) throw SharpFFException.InvalidArgument($"Bad (empty?) label found in the filter graph '{s}'");
                if (p >= s.Length) throw SharpFFException.InvalidArgument($"Mismatched '[' found in the filter graph '{s}'");
                p++;
                r.Add(n);
                Skip();
            }
            return r;
        }

        Skip();
        if (s.AsSpan(p).StartsWith("sws_flags="))
        {
            int e = s.IndexOf(';', p);
            if (e < 0) throw SharpFFException.InvalidArgument("sws_flags not terminated with ';'");
            ScaleOptions = s[(p + 4)..e];
            p = e + 1;
            Skip();
        }

        var chains = new List<List<Node>>();
        int count = 0;
        while (p < s.Length)
        {
            var chain = new List<Node>();
            while (p < s.Length)
            {
                var inputs = Labels();
                var name = FilterOptions.GetToken(s, ref p, "=,;[");
                string? inst = null;
                if (name.IndexOf('@') is >= 0 and var at) (name, inst) = (name[..at], name);
                string args = "";
                if (p < s.Length && s[p] == '=')
                {
                    p++;
                    args = FilterOptions.GetToken(s, ref p, "[],;");
                }
                var outputs = Labels();
                Skip();
                var f = Create(name, args, inst ?? $"Parsed_{name}_{count}");
                count++;
                chain.Add(new(f, inputs, outputs));
                if (p >= s.Length) break;
                char c = s[p];
                if (c is not (',' or ';')) throw SharpFFException.InvalidArgument($"Trailing garbage after a filter: {s[p..]}");
                p++;
                Skip();
                if (c == ';') break;
            }
            chains.Add(chain);
        }
        if (chains.Count == 0) throw SharpFFException.InvalidArgument("No filters specified in the graph description");
        LinkAll(chains);
    }

    private void LinkAll(List<List<Node>> chains)
    {
        for (int ci = 0; ci < chains.Count; ci++)
            for (int fi = 0; fi < chains[ci].Count; fi++)
            {
                var n = chains[ci][fi];
                var f = n.Filter;
                if (f.Inputs.Length < n.In.Count) throw SharpFFException.InvalidArgument($"More input link labels specified for filter '{f.Name}' than it has inputs: {n.In.Count} > {f.Inputs.Length}");
                if (f.Outputs.Length < n.Out.Count) throw SharpFFException.InvalidArgument($"More output link labels specified for filter '{f.Name}' than it has outputs: {n.Out.Count} > {f.Outputs.Length}");
                for (int i = 0; i < f.Inputs.Length; i++)
                {
                    if (f.Inputs[i] is not null) continue;
                    string? label = i < n.In.Count ? n.In[i] : null;
                    if (label is not null && Find(chains, label, true, ci, fi) is { } o) Connect(o.F, o.Pad, f, i);
                    else _openInputs.Add((f, i, label));
                }
                for (int i = 0; i < f.Outputs.Length; i++)
                {
                    if (f.Outputs[i] is not null) continue;
                    string? label = i < n.Out.Count ? n.Out[i] : null;
                    if (label is not null)
                    {
                        if (Find(chains, label, false, ci, fi) is { } d) Connect(f, i, d.F, d.Pad);
                        else _openOutputs.Add((f, i, label));
                        continue;
                    }
                    bool done = false;
                    if (fi + 1 < chains[ci].Count)
                    {
                        var next = chains[ci][fi + 1];
                        for (int j = 0; j < next.Filter.Inputs.Length && !done; j++)
                            if (next.Filter.Inputs[j] is null && j >= next.In.Count)
                            {
                                Connect(f, i, next.Filter, j);
                                done = true;
                            }
                    }
                    if (!done) _openOutputs.Add((f, i, null));
                }
            }
    }

    private static (Filter F, int Pad)? Find(List<List<Node>> chains, string label, bool output, int ci, int fi)
    {
        for (; ci < chains.Count; ci++, fi = 0)
            for (; fi < chains[ci].Count; fi++)
            {
                var n = chains[ci][fi];
                var names = output ? n.Out : n.In;
                var links = output ? n.Filter.Outputs : n.Filter.Inputs;
                for (int i = 0; i < Math.Min(names.Count, links.Length); i++) if (links[i] is null && names[i] == label) return (n.Filter, i);
            }
        return null;
    }

    /// <summary>Adds a buffer source and connects it to an open input.</summary>
    public BufferSource AddInput(BufferSource src, Filter dst, int pad, string instance = "in")
    {
        src.Graph = this;
        src.Options = new("");
        (src.Name, src.Instance) = (src.OutputTypes[0] == MediaType.Audio ? "abuffer" : "buffer", instance);
        src.Outputs = new Link?[1];
        _filters.Add(src);
        Connect(src, 0, dst, pad);
        _inputs.Add(src);
        return src;
    }

    public int Count => _filters.Count;

    /// <summary>Gives a filter another place in the list, which counts where the filters are shown.</summary>
    public void MoveTo(Filter f, int index)
    {
        _filters.Remove(f);
        _filters.Insert(index, f);
    }

    /// <summary>True when a filter shows the state of the graph.</summary>
    public bool HasMonitor => _filters.Exists(static f => f is GraphMonitorFilter);

    /// <summary>Adds a sink and connects it to an output pad.</summary>
    public BufferSink AddOutput(Filter src, int pad, string instance = "out")
    {
        var s = new BufferSink(src.OutputTypes[pad]) { Graph = this, Options = new(""), Name = src.OutputTypes[pad] == MediaType.Audio ? "abuffersink" : "buffersink", Instance = instance };
        s.Inputs = new Link?[1];
        _filters.Add(s);
        Connect(src, pad, s, 0);
        _outputs.Add(s);
        return s;
    }

    // ----- negotiation -----

    private static void Query(Filter f)
    {
        f.QueryFormats();
        var type = f.Inputs.Length > 0 ? f.Inputs[0]!.Type : f.Outputs.Length > 0 ? f.Outputs[0]!.Type : MediaType.Video;
        f.SetCommon(type == MediaType.Video ? ValueSet<int>.Of(FormatLists.AllPixelFormats) : ValueSet<int>.Of(FormatLists.AllSampleFormats), static (l, s) => l.Formats ??= s);
        f.SetCommon(ValueSet<int>.Of(FormatLists.AllColorSpaces), static (l, s) => l.ColorSpaces ??= s);
        f.SetCommon(ValueSet<int>.Of(FormatLists.AllColorRanges), static (l, s) => l.ColorRanges ??= s);
        f.SetCommon(ValueSet<int>.Of(FormatLists.AllAlphaModes), static (l, s) => l.AlphaModes ??= s);
        f.SetCommon(ValueSet<int>.Of(FormatLists.AllChromaLocations), static (l, s) => l.ChromaLocations ??= s);
        f.SetCommon(ValueSet<int>.All, static (l, s) => l.SampleRates ??= s);
        f.SetCommon(ValueSet<ChannelLayout>.All, static (l, s) => l.Layouts ??= s);
    }

    private static bool TryMerge(ValueSet<int>? a, ValueSet<int>? b, bool apply) => apply ? ValueSet<int>.Merge(a!, b!) : ValueSet<int>.Intersects(a!, b!);

    /// <summary>The lists that scale or aresample can convert.</summary>
    private static bool TryMergeFormats(Link l, bool apply)
    {
        var (a, b) = (l.Out, l.In);
        if (l.Type == MediaType.Video)
            return (apply ? ValueSet<int>.Merge(a.Formats!, b.Formats!) : FormatLists.CanMergePixelFormats(a.Formats!, b.Formats!)) && TryMerge(a.ColorSpaces, b.ColorSpaces, apply) &&
                TryMerge(a.ColorRanges, b.ColorRanges, apply) && TryMerge(a.ChromaLocations, b.ChromaLocations, apply);
        return TryMerge(a.Formats, b.Formats, apply) && TryMerge(a.SampleRates, b.SampleRates, apply) && (apply ? ValueSet<ChannelLayout>.Merge(a.Layouts!, b.Layouts!) : ValueSet<ChannelLayout>.Intersects(a.Layouts!, b.Layouts!));
    }

    private static bool TryMergeAlpha(Link l, bool apply) => l.Type != MediaType.Video || TryMerge(l.Out.AlphaModes, l.In.AlphaModes, apply);

    private void Negotiate()
    {
        var pending = new List<Filter>(_filters);
        while (pending.Count > 0)
        {
            // in graph order: a filter that looks at what its input offers sees what the filters before it offered in the same round
            var ready = new List<Filter>();
            foreach (var f in pending)
            {
                if (f.KnownInputFormats is { } known && f.Inputs[0]!.Out.Formats is not null) f.Inputs[0]!.In.Formats ??= ValueSet<int>.Of(known);
                if (!f.FormatsReady) continue;
                Query(f);
                ready.Add(f);
            }
            pending.RemoveAll(ready.Contains);
            if (!MergeLinks(pending) && ready.Count == 0) throw SharpFFException.NotSupported("The following filters could not choose their formats: " + string.Join(", ", pending.Select(static f => f.Instance)));
        }
    }

    /// <summary>Merges link by link in filter order, inserting converters where the lists have nothing in common. True if a list of a pending filter was merged.</summary>
    private bool MergeLinks(List<Filter> pending)
    {
        bool early = false;
        while (MergeUntilConversion(pending, ref early)) { }
        return early;
    }

    /// <summary>As in C, everything starts again after an insertion: what the converters do not convert is merged then.</summary>
    private bool MergeUntilConversion(List<Filter> pending, ref bool early)
    {
        foreach (var f in _filters)
            foreach (var input in f.Inputs)
            {
                var l = input!;
                if (pending.Count > 0 && (pending.Contains(l.Src) || pending.Contains(l.Dst)))
                {
                    if (l.Out.Formats is { } offered && l.In.Formats is { } taken && offered.Root != taken.Root && FormatLists.CanMergePixelFormats(offered, taken)) early |= ValueSet<int>.Merge(offered, taken);
                    continue;
                }
                bool formats = TryMergeFormats(l, false), alpha = TryMergeAlpha(l, false);
                if (formats && alpha)
                {
                    if (!TryMergeFormats(l, true) || !TryMergeAlpha(l, true)) throw Impossible(l);
                    continue;
                }
                if (!alpha) l = Insert(l, "premultiply_dynamic", "").Inputs[0]!;
                if (!formats) Insert(l, l.Type == MediaType.Video ? "scale" : "aresample", l.Type == MediaType.Video ? "" : ResampleOptions);
                return true;
            }
        return false;
    }

    /// <summary>avfilter_insert_filter with the merging of the lists that the converter is for.</summary>
    private Filter Insert(Link l, string name, string options)
    {
        if (l.Type == MediaType.Audio)
        {
            ValueSet<ChannelLayout>.MergeOpen(l.Out.Layouts!, l.In.Layouts!);
            ValueSet<int>.MergeOpen(l.Out.SampleRates!, l.In.SampleRates!);
        }
        if (!AutoConvert) throw Impossible(l);
        var conv = Create(name, options, $"auto_{name}_{_autoCount++}");
        var (src, dst, dstIn, srcOut) = (l.Src, l.Dst, l.In, l.Out);
        int dstPad = l.DstPad;
        Connect(src, l.SrcPad, conv, 0);
        Connect(conv, 0, dst, dstPad);
        Copy(srcOut, conv.Inputs[0]!.Out);
        Copy(dstIn, conv.Outputs[0]!.In);
        Query(conv);
        foreach (var c in (ReadOnlySpan<Link>)[conv.Inputs[0]!, conv.Outputs[0]!])
            if (name == "premultiply_dynamic" ? !TryMergeAlpha(c, true) : !TryMergeFormats(c, true)) throw Impossible(l);
        return conv;
    }

    private static SharpFFException Impossible(Link l) => SharpFFException.InvalidArgument($"Impossible to convert between the formats supported by the filter '{l.Src.Instance}' and the filter '{l.Dst.Instance}'");

    private static void Copy(LinkFormats a, LinkFormats b)
    {
        (b.Formats, b.ColorSpaces, b.ColorRanges, b.AlphaModes, b.ChromaLocations) = (a.Formats, a.ColorSpaces, a.ColorRanges, a.AlphaModes, a.ChromaLocations);
        (b.SampleRates, b.Layouts) = (a.SampleRates, a.Layouts);
    }

    private void ReduceFormats()
    {
        bool again;
        do
        {
            again = false;
            foreach (var f in _filters)
            {
                again |= Reduce(f, static l => l.Formats);
                again |= Reduce(f, static l => l.SampleRates);
                again |= Reduce(f, static l => l.ColorSpaces);
                again |= Reduce(f, static l => l.ColorRanges);
                again |= Reduce(f, static l => l.AlphaModes);
                again |= Reduce(f, static l => l.ChromaLocations);
                again |= Reduce(f, static l => l.Layouts);
            }
        } while (again);
    }

    private static bool Reduce<T>(Filter f, Func<LinkFormats, ValueSet<T>?> get) where T : IEquatable<T>
    {
        bool any = false;
        foreach (var i in f.Inputs)
        {
            if (get(i!.In)!.Items is not [var v]) continue;
            foreach (var o in f.Outputs) if (o!.Type == i.Type) any |= get(o.Out)!.Reduce(v);
        }
        return any;
    }

    private static void Prefer<T>(ValueSet<T> s, T v) where T : IEquatable<T>
    {
        var l = s.Items!;
        int i = l.IndexOf(v);
        (l[0], l[i]) = (l[i], l[0]);
    }

    /// <summary>swap_sample_fmts, swap_samplerates and swap_channel_layouts.</summary>
    private void SwapAudio()
    {
        foreach (var f in _filters)
            if (Array.Find(f.Inputs, static l => l!.Type == MediaType.Audio && l.In.Formats!.IsSingle) is { } a)
                foreach (var o in f.Outputs)
                    if (o!.Type == MediaType.Audio && o.Out.Formats!.Items is { Count: > 1 } l)
                        Prefer(o.Out.Formats, (int)AudioChoice.Format((SampleFormat)a.In.Formats!.Items![0], [.. l.Select(static x => (SampleFormat)x)]));
        foreach (var f in _filters)
            if (Array.Find(f.Inputs, static l => l!.Type == MediaType.Audio && l.In.SampleRates!.IsSingle) is { } a)
                foreach (var o in f.Outputs)
                    if (o!.Type == MediaType.Audio && o.Out.SampleRates!.Items is { Count: > 1 } l)
                    {
                        int r = a.In.SampleRates!.Items![0];
                        Prefer(o.Out.SampleRates, l.MinBy(x => Math.Abs(x - r)));
                    }
        foreach (var f in _filters)
            if (Array.Find(f.Inputs, static l => l!.Type == MediaType.Audio && l.In.Layouts!.IsSingle) is { } a)
                foreach (var o in f.Outputs)
                    if (o!.Type == MediaType.Audio && o.Out.Layouts!.Items is { Count: > 1 } l)
                        Prefer(o.Out.Layouts, AudioChoice.Layout(a.In.Layouts!.Items![0], [.. l]));
    }

    private static void Pick(Link l, Link? reference)
    {
        if (l.Format >= 0) return;
        var set = l.Out.Formats!;
        if (reference is not null && reference.Type == l.Type)
        {
            if (l.Type == MediaType.Video)
            {
                bool alpha = reference.Desc.NbComponents % 2 == 0;
                var best = PixelFormat.None;
                foreach (int p in set.Items!) best = PixelFormatChoice.BestOf2(best, (PixelFormat)p, reference.PixelFormat, alpha);
                set.Items = [(int)best];
            }
            else
            {
                var best = SampleFormat.None;
                foreach (int p in set.Items!) best = AudioChoice.BestOf2(best, (SampleFormat)p, reference.SampleFormat);
                set.Items = [(int)best];
            }
        }
        l.Format = set.Items![0];
        set.Items = [l.Format];
        if (l.Type != MediaType.Video)
        {
            l.SampleRate = (l.Out.SampleRates!.Items ?? throw SharpFFException.InvalidArgument($"Cannot select sample rate for the link between filters {l.Src.Instance} and {l.Dst.Instance}."))[0];
            l.Layout = (l.Out.Layouts!.Items ?? throw SharpFFException.InvalidArgument($"Cannot select channel layout for the link between filters {l.Src.Instance} and {l.Dst.Instance}."))[0];
            l.Out.SampleRates!.Items = [l.SampleRate];
            l.Out.Layouts!.Items = [l.Layout];
            return;
        }
        var d = l.Desc;
        if (!FormatLists.IsRegularYuv(d))
        {
            l.ColorRange = d.Has(PixFmtFlags.Float) ? ColorRange.Unspecified : ColorRange.Jpeg;
            l.ColorSpace = d.Has(PixFmtFlags.Rgb) || d.Has(PixFmtFlags.Xyz) ? 0 : 2;
        }
        else
        {
            l.ColorSpace = l.Out.ColorSpaces!.Items![0];
            l.Out.ColorSpaces.Items = [l.ColorSpace];
            if (FormatLists.IsForcedFullRange(l.PixelFormat)) l.ColorRange = ColorRange.Jpeg;
            else
            {
                l.ColorRange = (ColorRange)l.Out.ColorRanges!.Items![0];
                l.Out.ColorRanges.Items = [(int)l.ColorRange];
            }
        }
        if (d.Has(PixFmtFlags.Alpha))
        {
            l.AlphaMode = l.Out.AlphaModes!.Items![0];
            l.Out.AlphaModes.Items = [l.AlphaMode];
        }
        if ((d.Log2ChromaW | d.Log2ChromaH) != 0)
        {
            l.ChromaLocation = l.Out.ChromaLocations!.Items![0];
            l.Out.ChromaLocations.Items = [l.ChromaLocation];
        }
    }

    private void PickFormats()
    {
        bool change;
        do
        {
            change = false;
            foreach (var f in _filters)
            {
                foreach (var l in f.Inputs) if (l!.Format < 0 && l.Out.Formats!.IsSingle) { Pick(l, null); change = true; }
                foreach (var l in f.Outputs) if (l!.Format < 0 && l.Out.Formats!.IsSingle) { Pick(l, null); change = true; }
                if (f.Inputs.Length == 0 || f.Inputs[0]!.Format < 0) continue;
                foreach (var l in f.Outputs) if (l!.Format < 0) { Pick(l, f.Inputs[0]); change = true; }
            }
        } while (change);
        foreach (var f in _filters)
        {
            foreach (var l in f.Inputs) Pick(l!, null);
            foreach (var l in f.Outputs) Pick(l!, null);
        }
    }

    /// <summary>avfilter_config_links.</summary>
    private static void ConfigureLinks(Filter f)
    {
        foreach (var l in f.Inputs)
        {
            if (l is null || l.Configured) continue;
            l.Configured = true;
            ConfigureLinks(l.Src);
            if (l.Src.Inputs.Length > 0 && l.Src.Inputs[0] is { } i)
            {
                (l.TimeBase, l.FrameRate) = (i.TimeBase, i.FrameRate);
                if (l.Type == MediaType.Video && i.Type == MediaType.Video) (l.Width, l.Height, l.Sar) = (i.Width, i.Height, i.Sar);
            }
            if (l.Type == MediaType.Audio && l.Src.Inputs.Length > 0) l.TimeBase = l.Src.Inputs[0]!.TimeBase;
            l.Src.ConfigureOutput(l);
            if (l.TimeBase is { Num: 0 }) l.TimeBase = l.Type == MediaType.Audio ? new(1, l.SampleRate) : Rational.TimeBaseQ;
            l.Dst.ConfigureInput(l);
        }
    }

    /// <summary>avfilter_graph_config.</summary>
    public void Configure()
    {
        foreach (var f in _filters)
            if (Array.IndexOf(f.Inputs, null) >= 0 || Array.IndexOf(f.Outputs, null) >= 0) throw SharpFFException.InvalidArgument($"a pad of filter '{f.Instance}' is not connected to any source or destination");
        ShowsQueues = HasMonitor;
        Negotiate();
        ReduceFormats();
        SwapAudio();
        PickFormats();
        foreach (var f in _filters.ToArray()) if (f.Outputs.Length == 0) ConfigureLinks(f);
        if (Log.IsEnabled(LogLevel.Debug)) foreach (var f in _filters) foreach (var l in f.Outputs) Log.Write(LogLevel.Debug, Describe(l!));
    }

    /// <summary>graph_is_meta.</summary>
    public bool IsMetadataOnly => _filters.TrueForAll(static f => f.MetadataOnly);

    private static string Describe(Link l) => $"[{l.Src.Instance}:{l.SrcPad}] -> [{l.Dst.Instance}:{l.DstPad}] " + (l.Type == MediaType.Video
        ? $"{PixelFormats.GetName(l.PixelFormat)} {l.Width}x{l.Height} sar {l.Sar} tb {l.TimeBase} range {l.ColorRange} csp {l.ColorSpace}"
        : $"{l.SampleFormat.Name} {l.SampleRate} {l.Layout} tb {l.TimeBase}");

    public void Dispose()
    {
        foreach (var f in _filters) f.Dispose();
        while (_free.TryPop(out var f)) f.Dispose();
    }
}

/// <summary>swap_sample_fmts_on_filter and swap_channel_layouts_on_filter.</summary>
public static class AudioChoice
{
    public static SampleFormat Format(SampleFormat input, ReadOnlySpan<SampleFormat> allowed)
    {
        int bps = input.BytesPerSample, best = int.MinValue;
        var result = allowed[0];
        foreach (var f in allowed)
        {
            int obps = f.BytesPerSample;
            if (f.ToPacked() == input || f.ToPlanar() == input || bps == 4 && obps == 8) return f;
            int score = -Math.Abs(obps - bps) + (obps >= bps ? int.MaxValue / 2 : 0);
            if (score > best) (best, result) = (score, f);
        }
        return result;
    }

    /// <summary>find_best_sample_fmt_of_2.</summary>
    public static SampleFormat BestOf2(SampleFormat a, SampleFormat b, SampleFormat src)
    {
        return Score(a) < Score(b) ? a : b;
        int Score(SampleFormat d)
        {
            if (d == SampleFormat.None) return int.MaxValue;
            int score = d.IsPlanar != src.IsPlanar ? 1 : 0, diff = d.BytesPerSample - src.BytesPerSample;
            score += diff < 0 ? -100 * diff : 10 * diff;
            if (d.ToPacked() == SampleFormat.S32 && src.ToPacked() == SampleFormat.Flt) score += 20;
            if (d.ToPacked() == SampleFormat.Flt && src.ToPacked() == SampleFormat.S32) score += 2;
            return score;
        }
    }

    private const ulong Front = 0x3, Center = 0xC0, Wide = 0x180000000, FC = 0x4, Side = 0x600, Direct = 0x600000000, Back = 0x30, BC = 0x100, Lfe = 0x8;
    private static readonly (ulong, ulong)[] s_subst =
    [
        (Front, Center), (Front, Wide), (Front, FC), (Center, Front), (Center, Wide), (Center, FC), (Wide, Front), (Wide, Center), (Wide, FC), (FC, Front), (FC, Center), (FC, Wide),
        (Side, Direct), (Side, Back), (Side, BC), (Back, Direct), (Back, Side), (Back, BC), (BC, Back), (BC, Direct), (BC, Side),
    ];

    public static ChannelLayout Layout(ChannelLayout input, ReadOnlySpan<ChannelLayout> allowed)
    {
        int bestScore = int.MinValue, bestDiff = int.MaxValue;
        var best = allowed[0];
        foreach (var l in allowed)
        {
            ulong i = input.Mask, o = l.Mask;
            int score = 100000, diff = l.Channels - input.Channels;
            foreach (var (a, b) in s_subst)
                if ((i & a) != 0 && (o & a) == 0 && (o & b) != 0 && (i & b) == 0)
                {
                    i &= ~a;
                    o &= ~b;
                    score += 10 * BitOperations.PopCount(b) - 2;
                }
            if ((i & o & Lfe) != 0) score += 10;
            i &= ~Lfe;
            o &= ~Lfe;
            score += 10 * BitOperations.PopCount(i & o) - 5 * BitOperations.PopCount(o & ~i);
            if (score > bestScore || diff < bestDiff && score == bestScore) (best, bestScore, bestDiff) = (l, score, diff);
        }
        return best;
    }
}
