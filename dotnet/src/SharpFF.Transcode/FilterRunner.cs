// Port of the graph handling of fftools/ffmpeg_filter.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Filter;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>Takes frames of one stream. False when it does not want any more.</summary>
internal interface IFrameTarget
{
    bool Finished { get; }
    /// <summary>Takes over the content of the frame (Pts and Duration in its TimeBase).</summary>
    void SendFrame(Frame f);
    /// <summary>The end of the stream; pts is the end time of the last frame, if known.</summary>
    void SendEof(long pts, Rational timeBase);
}

/// <summary>The filters that turn or mirror a picture as its display matrix says (configure_input_video_filter).</summary>
internal static class AutoRotation
{
    /// <summary>The filters that apply the matrix.</summary>
    public static IEnumerable<(string Name, string Args)> Filters(byte[] m)
    {
        double theta = DisplayMatrix.Rotation(m);
        if (Math.Abs(theta - 90) < 1) yield return ("transpose", DisplayMatrix.At(m, 3) > 0 ? "cclock_flip" : "clock");
        else if (Math.Abs(theta - 180) < 1)
        {
            if (DisplayMatrix.At(m, 0) < 0) yield return ("hflip", "");
            if (DisplayMatrix.At(m, 4) < 0) yield return ("vflip", "");
        }
        else if (Math.Abs(theta - 270) < 1) yield return ("transpose", DisplayMatrix.At(m, 3) < 0 ? "clock_flip" : "cclock");
        else if (Math.Abs(theta) > 1) yield return ("rotate", FormattableString.Invariant($"{theta:F6}*PI/180"));
        else if (DisplayMatrix.At(m, 4) < 0) yield return ("vflip", "");
    }
}

/// <summary>InputFilterPriv: one input of a graph, fed by a decoder or by an output of another graph.</summary>
internal sealed class FilterInput(FilterRunner runner, MediaType type, string? label) : IFrameTarget
{
    public readonly FilterRunner Runner = runner;
    public readonly MediaType Type = type;
    public readonly string? Label = label;

    // InputFilterOptions
    /// <summary>Set for constant frame rate input (-r): the time base becomes its inverse.</summary>
    public bool ConstantRate;
    public Rational FrameRate = new(0, 0);
    /// <summary>Cropping (top, bottom, left, right) from the container.</summary>
    public (int Top, int Bottom, int Left, int Right) Crop;
    public bool AutoRotate, Reinit = true, DropChanged;
    public long TrimStart = FFConst.NoPts, TrimDuration = long.MaxValue;
    /// <summary>Decoder parameters, used when no frame ever arrives.</summary>
    public CodecParameters? Fallback;
    /// <summary>What the decoder said about its samples; kept while the graph does not touch them.</summary>
    public int BitsPerRawSample;
    /// <summary>Time base of the frames when they came out of the decoder.</summary>
    public Rational DecoderTimeBase;
    public bool Bound;
    /// <summary>What feeds the input, "file:stream" or the output of another graph ("fg:graph:input").</summary>
    public string Name = "";

    // state
    internal BufferSource? Source;
    /// <summary>An empty frame with the current parameters.</summary>
    internal Frame? Format;
    internal byte[]? Matrix, Downmix, DownmixMatrix;
    internal bool MatrixApplied, Eof;
    internal Rational TimeBase;
    internal readonly Queue<Frame> Queued = new();
    internal ITrim? Trim;
    internal (long Ts, Rational Tb)? TrimEnd;
    internal long EofPts = FFConst.NoPts;
    internal Rational EofTimeBase = new(1, 1);

    public bool Finished => Runner.Finished || Eof || Source is { } s && s.Outputs[0] is { Closed: true };
    public void SendFrame(Frame f) => Runner.Send(this, f);
    public void SendEof(long pts, Rational timeBase) => Runner.SendEof(this, pts, timeBase);
}

/// <summary>OutputFilterPriv: one output of a graph with the constraints of its encoder and the frame rate conversion.</summary>
internal sealed class FilterOutput(FilterRunner runner, MediaType type, string? label)
{
    public readonly FilterRunner Runner = runner;
    public readonly MediaType Type = type;
    public readonly string? Label = label;
    public IFrameTarget? Target;
    /// <summary>The output stream, "#file:stream".</summary>
    public string Name = "";

    // OutputFilterOptions
    public int[]? Formats, SampleRates, ColorRanges, ColorSpaces, AlphaModes, ChromaLocations;
    public ChannelLayout[]? Layouts;
    public int Width, Height;
    public bool AutoScale = true;
    /// <summary>-pix_fmt +x or -noauto_conversion_filters: a format that does not fit is an error.</summary>
    public bool NoConversion;
    public long TrimStart = FFConst.NoPts, TrimDuration = long.MaxValue;
    /// <summary>-ss of the output file, subtracted from all timestamps.</summary>
    public long TsOffset;
    public string EncoderTimeBase = "";
    public string ScaleOptions = "";
    public FrameRateSync? Sync;
    // of graphs that stand for a stream group
    public (int Top, int Bottom, int Left, int Right)? Crop;
    public bool AutoRotate;
    /// <summary>Side data of the whole picture (frame types).</summary>
    public List<SideData>? SideData;

    // state
    internal BufferSink? Sink;
    public Link Link => Sink!.Link;
    internal bool Done, EofSent, Locked;
    public Rational TimeBase = new(0, 1);
    internal long NextPts;
    internal long LastPts = long.MinValue;
}

/// <summary>VSYNC_*.</summary>
internal enum VideoSync { Auto, PassThrough, ConstantRate, VariableRate, VariableStartConstantRate }

/// <summary>FPSConvContext: duplicates and drops frames to reach the output frame rate (video_sync_process).</summary>
internal sealed class FrameRateSync
{
    public VideoSync Method;
    public Rational FrameRate = new(0, 0), MaxFrameRate = new(0, 0);
    public double DropThreshold, ErrorThreshold = 3600 * 30;
    /// <summary>framerate_supported (frame rates of the encoder; null = any) and framerate_clip.</summary>
    public Rational[]? Supported;
    public int Clip;
    public readonly Frame Last = new();
    private long _h0, _h1, _h2;
    private long _frames;
    private bool _lastDropped, _droppedKey;

    /// <summary>Sets Pts to the exact value in the output time base; the result has a higher precision.</summary>
    private static double AdjustPts(Frame f, Rational dst, long start)
    {
        if (f.Pts == FFConst.NoPts) return FFConst.NoPts;
        int extra = Math.Clamp(29 - System.Numerics.BitOperations.Log2((uint)Math.Max(dst.Den, 1)), 0, 16);
        var tb = new Rational(dst.Num, dst.Den << extra);
        double pts = MathUtil.RescaleQ(f.Pts, f.TimeBase, tb) - MathUtil.RescaleQ(start, Rational.TimeBaseQ, tb);
        pts /= 1 << extra;
        if (pts != Math.Round(pts, MidpointRounding.ToEven)) pts += (pts > 0 ? 1 : pts < 0 ? -1 : 0) * 1.0 / (1 << 17);
        f.Pts = MathUtil.RescaleQ(f.Pts, f.TimeBase, dst) - MathUtil.RescaleQ(start, Rational.TimeBaseQ, dst);
        f.TimeBase = dst;
        return pts;
    }

    private static long Round(double d) => (long)Math.Round(d, MidpointRounding.ToEven);
    private static long RoundF(double d) => (long)MathF.Round((float)d, MidpointRounding.ToEven);

    /// <summary>Decides how often to send the previous frame and in total how many frames to send.</summary>
    public (long Frames, long Previous) Process(FilterOutput o, Frame? f)
    {
        long frames, prev;
        if (f is null) frames = prev = Math.Max(Math.Min(_h0, _h1), Math.Min(Math.Max(_h0, _h1), _h2));
        else
        {
            double duration = f.Duration * f.TimeBase.ToDouble() / o.TimeBase.ToDouble();
            double ipts = AdjustPts(f, o.TimeBase, o.TsOffset), delta0 = ipts - o.NextPts, delta = delta0 + duration;
            (frames, prev) = (1, 0);
            if (delta0 < 0 && delta > 0 && Method != VideoSync.PassThrough)
            {
                ipts = o.NextPts;
                duration += delta0;
                delta0 = 0;
            }
            switch (Method)
            {
                case VideoSync.VariableStartConstantRate or VideoSync.ConstantRate:
                    if (Method == VideoSync.VariableStartConstantRate && _frames == 0 && delta0 >= 0.5)
                    {
                        delta = duration;
                        delta0 = 0;
                        o.NextPts = Round(ipts);
                    }
                    if (DropThreshold != 0 && delta < DropThreshold && _frames != 0 || delta < -1.1) frames = 0;
                    else if (delta > 1.1)
                    {
                        frames = RoundF(delta);
                        if (delta0 > 1.1) prev = RoundF(delta0 - 0.6);
                    }
                    f.Duration = 1;
                    break;
                case VideoSync.VariableRate:
                    if (delta <= -0.6) frames = 0;
                    else if (delta > 0.6) o.NextPts = Round(ipts);
                    f.Duration = Round(duration);
                    break;
                default:
                    o.NextPts = Round(ipts);
                    f.Duration = Round(duration);
                    break;
            }
        }
        (_h2, _h1, _h0) = (_h1, _h0, prev);
        if (frames > (prev != 0 && _lastDropped ? 1 : 0) + (frames > prev ? 1 : 0) && frames > ErrorThreshold * 30)
        {
            Log.Error($"{frames - 1} frame duplication too large, skipping");
            return (0, prev);
        }
        _lastDropped = frames == prev && f is not null;
        _droppedKey |= _lastDropped && f!.IsKey;
        return (frames, prev);
    }

    public void Sent() => _frames++;
    public bool TakeDroppedKey()
    {
        bool r = _droppedKey;
        _droppedKey = false;
        return r;
    }
}

/// <summary>
/// FilterGraphPriv: runs a simple graph (one stream to one encoder) or a complex one. It is built when the parameters of all inputs
/// are known and built again when they change.
/// </summary>
internal sealed class FilterRunner : IDisposable
{
    private readonly string _description;
    private readonly bool _simple;
    private readonly string _resample;
    private FilterGraph? _graph;
    private bool _gotFrame, _meta;
    private readonly Frame _frame = new(), _enc = new();

    public readonly List<FilterInput> Inputs = [];
    public readonly List<FilterOutput> Outputs = [];
    public bool Finished { get; private set; }
    /// <summary>The graph makes one picture of a stream group; it is not used if nobody wants that.</summary>
    public bool IsInternal, Bound;
    /// <summary>Number of a complex graph; -1 for simple ones.</summary>
    public int Index = -1;
    /// <summary>bits_per_raw_sample of the frames, if the graph only passes them on.</summary>
    public int BitsPerRawSample => _meta && Inputs.Count > 0 ? Inputs[0].BitsPerRawSample : 0;

    /// <summary>Parses the description once to learn its inputs and outputs (fg_create).</summary>
    public FilterRunner(string description, bool simple, string resampleOptions = "")
    {
        (_description, _simple, _resample) = (description, simple, resampleOptions);
        using var g = new FilterGraph();
        g.Parse(description);
        foreach (var (f, pad, label) in g.OpenInputs) Inputs.Add(new(this, f.InputTypes[pad], label));
        foreach (var (f, pad, label) in g.OpenOutputs) Outputs.Add(new(this, f.OutputTypes[pad], label));
        if (Outputs.Count == 0) throw SharpFFException.InvalidArgument($"Filtergraph '{description}' has no outputs");
        if (simple && (Inputs.Count != 1 || Outputs.Count != 1))
            throw SharpFFException.InvalidArgument($"Simple filtergraph '{description}' was expected to have exactly 1 input and 1 output. However, it had {Inputs.Count} input(s) and {Outputs.Count} output(s). Please adjust, or use a complex filtergraph (-filter_complex) instead.");
    }

    // ----- configuration -----

    /// <summary>ifilter_parameters_from_frame.</summary>
    private static void SetParameters(FilterInput i, Frame f, byte[]? matrix, byte[]? downmix)
    {
        var p = i.Format ??= new();
        if (f.IsVideo) (p.PixelFormat, p.Width, p.Height, p.SampleAspectRatio, p.ColorSpace, p.ColorRange, p.ChromaLocation, p.AlphaMode) = (f.PixelFormat, f.Width, f.Height, f.SampleAspectRatio, f.ColorSpace, f.ColorRange, f.ChromaLocation, f.AlphaMode);
        else (p.SampleFormat, p.SampleRate, p.ChannelLayout) = (f.SampleFormat, f.SampleRate, f.ChannelLayout);
        i.TimeBase = !f.IsVideo ? new(1, f.SampleRate) : i.ConstantRate ? i.FrameRate.Invert() : f.TimeBase;
        (i.Matrix, i.Downmix, i.DownmixMatrix) = (matrix, downmix, DownmixOf(f, DownmixInfo.MatrixSideDataType));
    }

    private static byte[]? DownmixOf(Frame f, int type = DownmixInfo.SideDataType)
    {
        if (f.SideData is { } l) foreach (var s in l) if (s.Type == type) return s.Data;
        return null;
    }

    private static bool SameData(byte[]? a, byte[]? b) => ReferenceEquals(a, b) || a is not null && b is not null && a.AsSpan().SequenceEqual(b);

    private static bool Changed(FilterInput i, Frame f, byte[]? matrix, byte[]? downmix)
    {
        if (i.Format is not { } p) return true;
        return (f.IsVideo
            ? p.PixelFormat != f.PixelFormat || p.Width != f.Width || p.Height != f.Height || p.ColorSpace != f.ColorSpace || p.ColorRange != f.ColorRange || p.ChromaLocation != f.ChromaLocation || p.AlphaMode != f.AlphaMode
            : p.SampleFormat != f.SampleFormat || p.SampleRate != f.SampleRate || p.ChannelLayout != f.ChannelLayout) || !SameData(i.Matrix, matrix) || !SameData(i.Downmix, downmix) || !SameData(i.DownmixMatrix, DownmixOf(f, DownmixInfo.MatrixSideDataType));
    }

    private static void Append(FilterGraph g, ref Filter.Filter f, ref int pad, string name, string args, string? instance = null)
    {
        var n = g.Create(name, args, instance);
        FilterGraph.Connect(f, pad, n, 0);
        (f, pad) = (n, 0);
    }

    private static void Append(FilterGraph g, ref Filter.Filter? head, ref Filter.Filter? last, string name, string args, string? instance = null)
    {
        var n = g.Create(name, args, instance);
        if (last is null) head = n; else FilterGraph.Connect(last, 0, n, 0);
        last = n;
    }

    /// <summary>What the encoder and the options allow, as options of aformat.</summary>
    private static string AudioFormatArgs(FilterOutput o)
    {
        var parts = new List<string>();
        if (o.Formats is { Length: > 0 } f) parts.Add("sample_fmts=" + string.Join('|', f.Select(static x => ((SampleFormat)x).Name)));
        if (o.SampleRates is { Length: > 0 } r) parts.Add("sample_rates=" + string.Join('|', r));
        if (o.Layouts is { Length: > 0 } l) parts.Add("channel_layouts=" + string.Join('|', l.Select(static x => x.Describe())));
        return string.Join(':', parts);
    }

    /// <summary>The same for format; the order of the options is that of configure_output_video_filter.</summary>
    private static string VideoFormatArgs(FilterOutput o)
    {
        var parts = new List<string>();
        if (o.Formats is { Length: > 0 } f) parts.Add("pix_fmts=" + string.Join('|', f.Select(static x => PixelFormats.GetName((PixelFormat)x))));
        if (o.ColorSpaces is { Length: > 0 } s) parts.Add("color_spaces=" + string.Join('|', s.Select(ProbeTables.ColorSpace)));
        if (o.ColorRanges is { Length: > 0 } r) parts.Add("color_ranges=" + string.Join('|', r.Select(ProbeTables.ColorRange)));
        if (o.AlphaModes is { Length: > 0 } a) parts.Add("alpha_modes=" + string.Join('|', a.Select(static x => x switch { 1 => "premultiplied", 2 => "straight", _ => "unspecified" })));
        if (o.ChromaLocations is { Length: > 0 } c) parts.Add("chroma_locations=" + string.Join('|', c.Select(ProbeTables.ChromaLocation)));
        return string.Join(':', parts);
    }

    private static string? TrimArgs(long start, long duration, bool force)
    {
        if (duration == long.MaxValue && start == FFConst.NoPts && !force) return null;
        string args = start != FFConst.NoPts ? $"start={start}us" : "";
        if (duration != long.MaxValue) args += (args.Length > 0 ? ":" : "") + $"duration={duration}us";
        return args;
    }

    /// <summary>configure_filtergraph.</summary>
    private void Configure()
    {
        foreach (var i in Inputs)
            if (i.TrimEnd is null && i.Trim is { DurationEndPts: not FFConst.NoPts and var end } t) i.TrimEnd = (end, t.LimitTimeBase);
        _graph?.Dispose();
        var g = _graph = new FilterGraph { AutoConvert = !Outputs.Exists(static x => x.NoConversion) };
        if (_simple) (g.ScaleOptions, g.ResampleOptions) = (Outputs[0].ScaleOptions, _resample);
        ApplyDownmix(g);
        g.Parse(_description);
        var (inputs, outputs) = (g.OpenInputs, g.OpenOutputs);
        bool shown = g.HasMonitor; // then the graph must have the same filters under the same names as in C
        for (int k = 0; k < Inputs.Count; k++)
        {
            var i = Inputs[k];
            // built backwards: the buffer comes last because the graph connects it when it is added
            var chain = new List<(string Name, string Args)>();
            i.MatrixApplied = false;
            if (i.Type == MediaType.Video)
            {
                if (i.Crop is var (top, bottom, left, right) && (top | bottom | left | right) != 0) chain.Add(("crop", $"w=iw-{left}-{right}:h=ih-{top}-{bottom}:x={left}:y={top}"));
                if (i.AutoRotate)
                {
                    if (i.Matrix is { } m) chain.AddRange(AutoRotation.Filters(m));
                    i.MatrixApplied = true;
                }
            }
            var (dst, dstPad, _) = inputs[k];
            Filter.Filter? head = null, last = null;
            int count = g.Count;
            foreach (var (n, args) in chain) Append(g, ref head, ref last, n, args);
            string? trim = TrimArgs(i.TrimStart, i.TrimEnd is null ? i.TrimDuration : long.MaxValue, i.TrimEnd is not null);
            if (trim is not null) Append(g, ref head, ref last, i.Type == MediaType.Video ? "trim" : "atrim", trim, (i.Type == MediaType.Video ? "trim_in_" : "trim for input stream ") + i.Name);
            i.Trim = trim is null ? null : (ITrim)last!;
            if (last is not null) FilterGraph.Connect(last, 0, dst, dstPad);
            i.Source = g.AddInput(new(i.Format!, i.TimeBase, i.FrameRate), head ?? dst, head is null ? dstPad : 0,
                i.Type == MediaType.Video ? $"graph {Index} input from stream {i.Name}" : $"graph_{Index}_in_{i.Name}");
            if (shown) g.MoveTo(i.Source, count);
        }
        for (int k = 0; k < Outputs.Count; k++)
        {
            var o = Outputs[k];
            var (last, pad, _) = outputs[k];
            int count = g.Count;
            if (o.Crop is var (top, bottom, left, right)) Append(g, ref last, ref pad, "crop", $"w=iw-{left}-{right}:h=ih-{top}-{bottom}:x={left}:y={top}");
            if (o.AutoRotate && o.SideData?.Find(static s => s.Type == DisplayMatrix.FrameSideDataType) is { } matrix)
            {
                foreach (var (n, args) in AutoRotation.Filters(matrix.Data)) Append(g, ref last, ref pad, n, args);
                o.SideData.Remove(matrix);
            }
            if (o.Type == MediaType.Video && (o.Width | o.Height) != 0 && o.AutoScale) Append(g, ref last, ref pad, "scale", $"{o.Width}:{o.Height}" + (o.ScaleOptions.Length > 0 ? ":" + o.ScaleOptions : ""), "scaler_out_" + o.Name);
            string? trim = TrimArgs(o.TrimStart, o.TrimDuration, false);
            if (shown && o.Type == MediaType.Video && VideoFormatArgs(o) is { Length: > 0 } video) Append(g, ref last, ref pad, "format", video);
            if (trim is not null || shown)
            {
                // converted before the cut (configure_output_audio_filter): the resampler must not see the end of the stream there
                if (o.Type == MediaType.Audio && AudioFormatArgs(o) is { Length: > 0 } format) Append(g, ref last, ref pad, "aformat", format, "format_out_" + o.Name);
                if (trim is not null) Append(g, ref last, ref pad, o.Type == MediaType.Video ? "trim" : "atrim", trim, (o.Type == MediaType.Video ? "trim_out_" : "trim for output ") + o.Name);
            }
            var s = o.Sink = g.AddOutput(last, pad, "out_" + o.Name);
            if (shown) g.MoveTo(s, count);
            (s.Formats, s.SampleRates, s.Layouts) = (o.Formats, o.SampleRates, o.Layouts);
            (s.ColorRanges, s.ColorSpaces, s.AlphaModes, s.ChromaLocations) = (o.ColorRanges, o.ColorSpaces, o.AlphaModes, o.ChromaLocations);
        }
        g.Configure();
        foreach (var i in Inputs)
            if (i is { TrimEnd: var (ts, tb), Trim: { } trim }) trim.SetEndPts(MathUtil.RescaleQRnd(ts, tb, trim.LimitTimeBase, Rounding.Up));
        _meta = g.IsMetadataOnly;
        foreach (var o in Outputs)
        {   // graphs that are built again deliver what the first one did
            var l = o.Link;
            if (!o.Locked && o.TimeBase.Num == 0) o.TimeBase = l.TimeBase;
            if (o.Type == MediaType.Audio)
            {
                (o.Formats, o.SampleRates, o.Layouts) = ([(int)l.SampleFormat], [l.SampleRate], [l.Layout]);
                continue;
            }
            (o.Width, o.Height, o.Formats) = (l.Width, l.Height, [(int)l.PixelFormat]);
            if (l.ColorRange != 0) o.ColorRanges = [(int)l.ColorRange];
            if (l.ColorSpace != 2) o.ColorSpaces = [l.ColorSpace]; // 2 = unspecified
            if (l.AlphaMode != 0) o.AlphaModes = [l.AlphaMode];
            if (l.ChromaLocation != 0) o.ChromaLocations = [l.ChromaLocation];
        }
        foreach (var i in Inputs)
        {
            while (i.Queued.TryDequeue(out var f))
            {
                Push(i, f);
                f.Dispose();
            }
            if (i.Eof) i.Source!.Close(i.EofPts == FFConst.NoPts ? i.EofPts : MathUtil.RescaleQRnd(i.EofPts, i.EofTimeBase, i.TimeBase, Rounding.Up));
        }
    }

    /// <summary>The mix levels of the source, as config_output of af_aresample.c applies them to a stereo or mono output.</summary>
    private void ApplyDownmix(FilterGraph g)
    {
        if (_simple && Inputs[0] is { Type: MediaType.Audio, DownmixMatrix: { } m }) g.DownmixMatrix = DownmixInfo.Matrix(m);
        if (!_simple || Inputs[0] is not { Type: MediaType.Audio, Downmix: { } data }) return;
        var list = new List<SideData> { new(DownmixInfo.SideDataType, data) };
        if (DownmixInfo.From(list) is not { } d) return;
        bool stereo = Outputs[0].Layouts is [var l, ..] && l == ChannelLayout.Stereo, ltrt = stereo && d.Preferred is (DownmixType.LtRt or DownmixType.ProLogic2);
        string s = FormattableString.Invariant($"center_mix_level={(ltrt ? d.CenterLtRt : d.Center):R}:surround_mix_level={(ltrt ? d.SurroundLtRt : d.Surround):R}:lfe_mix_level={d.Lfe:R}");
        if (ltrt) s += d.Preferred == DownmixType.LtRt ? ":matrix_encoding=dolby" : ":matrix_encoding=dplii";
        g.ResampleOptions = _resample.Length > 0 ? s + ":" + _resample : s;
    }

    // ----- frames -----

    public void Send(FilterInput i, Frame f)
    {
        if (i.Finished) { f.Unref(); return; }
        var (matrix, downmix) = (DisplayMatrix.Of(f), DownmixOf(f));
        bool changed = Changed(i, f, matrix, downmix);
        if (changed && _graph is not null && i.DropChanged) { f.Unref(); return; }
        if (!i.Reinit && _graph is not null) changed = false;
        if (changed) SetParameters(i, f, matrix, downmix);
        if (changed || _graph is null)
        {
            if (Inputs.Exists(static x => x.Format is null))
            {
                var q = new Frame();
                q.MoveFrom(f);
                i.Queued.Enqueue(q);
                return;
            }
            if (_graph is not null) Drain();
            Configure();
        }
        Push(i, f);
        Drain();
    }

    private static void Push(FilterInput i, Frame f)
    {
        if (f.TimeBase != i.TimeBase)
        {
            if (f.Pts != FFConst.NoPts) f.Pts = MathUtil.RescaleQ(f.Pts, f.TimeBase, i.TimeBase);
            f.Duration = MathUtil.RescaleQ(f.Duration, f.TimeBase, i.TimeBase);
            f.TimeBase = i.TimeBase;
        }
        if (i.MatrixApplied) f.SideData?.RemoveAll(static s => s.Type == DisplayMatrix.FrameSideDataType);
        if (f.IsVideo && f.SampleAspectRatio.Den <= 0) f.SampleAspectRatio = new(0, 1);
        i.Source!.Push(f);
    }

    /// <summary>send_eof.</summary>
    public void SendEof(FilterInput i, long pts, Rational tb)
    {
        if (i.Eof) return;
        (i.Eof, i.EofPts, i.EofTimeBase) = (true, pts, tb);
        if (Finished) return; // all outputs have what they need: like C, do not make the filters deliver the rest
        if (_graph is null)
        {
            if (i.Format is null && i.Fallback is { } p)
            {   // the filtergraph was never configured: use the parameters of the decoder
                using var f = new Frame { TimeBase = i.DecoderTimeBase };
                if (i.Type == MediaType.Video)
                    (f.PixelFormat, f.Width, f.Height, f.SampleAspectRatio, f.ColorSpace, f.ColorRange, f.ChromaLocation, f.AlphaMode) = (p.PixelFormat, p.Width, p.Height, p.SampleAspectRatio, p.ColorSpace, p.ColorRange, p.ChromaLocation, p.AlphaMode);
                else
                    (f.SampleFormat, f.SampleRate, f.ChannelLayout) = (p.SampleFormat, p.SampleRate, p.ChannelLayout);
                if (f.PixelFormat == PixelFormat.None && f.SampleFormat == SampleFormat.None || i.Type == MediaType.Audio && f.SampleRate <= 0 || i.Type == MediaType.Video && f.Width <= 0)
                    throw SharpFFException.InvalidData($"Cannot determine format of input {i.Label ?? "stream"} after EOF");
                SetParameters(i, f, null, null);
                if (i.DecoderTimeBase is { Num: > 0, Den: > 0 }) i.TimeBase = i.DecoderTimeBase;
            }
            if (Inputs.Exists(static x => x.Format is null)) return;
            Configure();
        }
        else i.Source!.Close(pts == FFConst.NoPts ? pts : MathUtil.RescaleQRnd(pts, tb, i.TimeBase, Rounding.Up));
        Drain();
    }

    /// <summary>Lets a graph without inputs produce one frame. False when it has ended.</summary>
    public bool Step()
    {
        if (Finished) return false;
        if (_graph is null) Configure();
        FilterOutput? best = null;
        foreach (var o in Outputs) if (!o.Done && (best is null || o.LastPts < best.LastPts)) best = o;
        if (best is not null && !Pull(best) && !best.Done) Finish(best);
        return !Finished;
    }

    /// <summary>The time the output that is furthest behind has reached (AV_TIME_BASE).</summary>
    public long Progress
    {
        get
        {
            long t = long.MaxValue;
            foreach (var o in Outputs) if (!o.Done) t = Math.Min(t, o.LastPts);
            return t;
        }
    }

    /// <summary>read_frames: everything the graph can deliver now.</summary>
    private void Drain()
    {
        bool any = true;
        while (any)
        {
            any = false;
            foreach (var o in Outputs) if (!o.Done) any |= Pull(o);
        }
    }

    /// <summary>fg_output_step: one frame, or the end of the output.</summary>
    private bool Pull(FilterOutput o)
    {
        if (!o.Sink!.Pull(_frame))
        {
            if (o.Sink.Finished) Finish(o);
            return false;
        }
        var f = _frame;
        var l = o.Link;
        f.TimeBase = l.TimeBase;
        if (f.Pts != FFConst.NoPts) o.LastPts = MathUtil.RescaleQ(f.Pts, l.TimeBase, Rational.TimeBaseQ);
        if (!o.Locked) ChooseTimeBase(o, f);
        if (o.SideData is { Count: > 0 } global)
        {
            f.SideData ??= [];
            foreach (var s in global)
            {
                f.SideData.RemoveAll(x => x.Type == s.Type);
                f.SideData.Add(s);
            }
        }
        if (o.Type == MediaType.Video && f.Duration == 0 && l.FrameRate is { Num: > 0, Den: > 0 } fr) f.Duration = MathUtil.RescaleQ(1, fr.Invert(), f.TimeBase);
        Output(o, f);
        f.Unref();
        return true;
    }

    /// <summary>choose_out_timebase.</summary>
    private void ChooseTimeBase(FilterOutput o, Frame f)
    {
        var tb = o.EncoderTimeBase switch
        {
            "" or "0" or "0:1" or "0/1" => new Rational(0, 0),
            "demux" => !IsInternal && Inputs.Count > 0 && Inputs[0].DecoderTimeBase is { Num: > 0, Den: > 0 } d ? d : throw SharpFFException.InvalidArgument("Demuxing timebase not available - cannot use it for encoding"),
            "filter" => f.TimeBase,
            var s => ParseUtils.Ratio(s.Replace('/', ':'), int.MaxValue),
        };
        o.Locked = true;
        if (o.Type == MediaType.Audio)
        {
            o.TimeBase = tb.Num != 0 ? tb : new(1, f.SampleRate);
            return;
        }
        var y = o.Sync!;
        var fr = y.FrameRate;
        if (fr.Num == 0 && o.Link.FrameRate is { Num: > 0, Den: > 0 } sink) fr = sink;
        if (y.Method is VideoSync.ConstantRate or VideoSync.VariableStartConstantRate)
        {
            if (fr.Num == 0 && y.MaxFrameRate.Num == 0)
            {
                fr = new(25, 1);
                Log.Warn("No information about the input framerate is available. Falling back to a default value of 25fps. Use the -r option if you want a different framerate.");
            }
            if (y.MaxFrameRate.Num != 0 && (fr.Den == 0 || fr.ToDouble() > y.MaxFrameRate.ToDouble())) fr = y.MaxFrameRate;
        }
        if (fr.Num > 0)
        {
            if (y.Supported is { Length: > 0 } rates)
            {
                var target = fr;
                fr = rates[0];
                foreach (var r in rates) if (Rational.Nearer(target, r, fr) > 0) fr = r;
            }
            if (y.Clip != 0) Rational.Reduce(out fr, fr.Num, fr.Den, y.Clip);
        }
        if (tb is not { Num: > 0, Den: > 0 }) tb = fr.Num > 0 && fr.Den > 0 ? fr.Invert() : f.TimeBase;
        y.FrameRate = fr;
        o.TimeBase = tb;
    }

    /// <summary>fg_output_frame.</summary>
    private void Output(FilterOutput o, Frame? f)
    {
        var target = o.Target!;
        if (o.Type == MediaType.Audio)
        {
            if (f is null) return;
            f.Pts = f.Pts == FFConst.NoPts ? o.NextPts : MathUtil.RescaleQ(f.Pts, f.TimeBase, o.TimeBase) - MathUtil.RescaleQ(o.TsOffset, Rational.TimeBaseQ, o.TimeBase);
            f.TimeBase = o.TimeBase;
            f.Duration = MathUtil.RescaleQ(f.SampleCount, new(1, f.SampleRate), o.TimeBase);
            o.NextPts = f.Pts + f.Duration;
            Deliver(o, target, f);
            return;
        }
        if (f is null && !_gotFrame) return;
        var sync = o.Sync!;
        var (frames, prev) = sync.Process(o, f);
        for (long n = 0; n < frames; n++)
        {
            var from = n < prev && sync.Last.HasBuffers ? sync.Last : f;
            if (from is null) break;
            _enc.Ref(from);
            _enc.Pts = o.NextPts;
            _enc.TimeBase = o.TimeBase;
            if (sync.TakeDroppedKey()) _enc.IsKey = true;
            Deliver(o, target, _enc);
            if (o.Done) return;
            sync.Sent();
            o.NextPts++;
            if (n == prev && f is not null) f.IsKey = false;
        }
        if (f is null) return;
        if (sync.Method is VideoSync.ConstantRate or VideoSync.VariableStartConstantRate) sync.Last.MoveFrom(f);
        else sync.Last.Unref();
    }

    private void Deliver(FilterOutput o, IFrameTarget target, Frame f)
    {
        if (!target.Finished) target.SendFrame(f);
        _gotFrame = true;
        f.Unref();
        if (target.Finished) SetDone(o);
    }

    private void SetDone(FilterOutput o)
    {
        o.Done = true;
        o.Sync?.Last.Unref();
        Finished = Outputs.TrueForAll(static x => x.Done);
    }

    /// <summary>close_output.</summary>
    private void Finish(FilterOutput o)
    {
        if (o.Done) return;
        Output(o, null);
        if (o.Done) return;
        if (!_gotFrame && o.Target is OutputStream s) s.OpenWithoutFrame(o);
        SetDone(o);
        o.Target!.SendEof(FFConst.NoPts, new(0, 1));
    }

    public void Dispose()
    {
        _graph?.Dispose();
        _frame.Dispose();
        _enc.Dispose();
        foreach (var o in Outputs) o.Sync?.Last.Dispose();
        foreach (var i in Inputs) while (i.Queued.TryDequeue(out var f)) f.Dispose();
    }
}
