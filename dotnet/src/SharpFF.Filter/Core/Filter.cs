// A compact push/pull version of libavfilter/avfilter.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>AVFilterLink: connects output pad SrcPad of Src with input pad DstPad of Dst.</summary>
public sealed class Link
{
    public Filter Src = null!, Dst = null!;
    public int SrcPad, DstPad;
    public MediaType Type;
    /// <summary>What the source can produce and what the destination accepts.</summary>
    public readonly LinkFormats Out = new(), In = new();
    internal bool Configured;

    // negotiated properties
    public PixelFormat PixelFormat = PixelFormat.None;
    public int Width, Height, ColorSpace = 2, ChromaLocation, AlphaMode;
    public ColorRange ColorRange;
    public Rational Sar = new(0, 1), TimeBase = new(0, 1), FrameRate = new(0, 0);
    public SampleFormat SampleFormat = SampleFormat.None;
    public int SampleRate;
    public ChannelLayout Layout;
    /// <summary>AVFilterLink.side_data: what the source says about the downmix of all its frames (set before ConfigureOutput).</summary>
    public List<SideData>? SideData;

    /// <summary>Frames that have passed, not counting the one being processed.</summary>
    public long FrameCount;
    /// <summary>Frames and samples that were sent through the link.</summary>
    internal long FramesIn, SamplesIn;
    /// <summary>current_pts_us: time of the frame that the destination took last.</summary>
    internal long CurrentTime = FFConst.NoPts;
    internal void SetTime(long pts) { if (pts != FFConst.NoPts) CurrentTime = MathUtil.RescaleQ(pts, TimeBase, Rational.TimeBaseQ); }
    /// <summary>The source has signalled the end; <see cref="EofPts"/> in TimeBase units.</summary>
    public bool Eof;
    public long EofPts = FFConst.NoPts;
    /// <summary>The destination does not want more frames.</summary>
    public bool Closed;
    /// <summary>Frames that wait for the destination, in graphs that show their queues (<see cref="FilterGraph.ShowsQueues"/>).</summary>
    internal readonly Queue<Frame> Waiting = new();
    internal bool EofTaken;

    public PixFmtDescriptor Desc => PixelFormats.Get(PixelFormat);
    internal int Format { get => Type == MediaType.Video ? (int)PixelFormat : (int)SampleFormat; set { if (Type == MediaType.Video) PixelFormat = (PixelFormat)value; else SampleFormat = (SampleFormat)value; } }
}

/// <summary>AVFilterContext. Frames are pushed through <see cref="Receive"/>; sources and stalled inputs are pulled with <see cref="Request"/>.</summary>
public abstract class Filter : IDisposable
{
    private Expr? _enable;
    private readonly double[] _enableVars = new double[4];

    public string Name { get; internal set; } = "";
    public string Instance { get; internal set; } = "";
    public FilterGraph Graph { get; internal set; } = null!;
    public FilterOptions Options { get; internal set; } = null!;
    public MediaType[] InputTypes { get; protected set; } = [MediaType.Video];
    public MediaType[] OutputTypes { get; protected set; } = [MediaType.Video];
    public Link?[] Inputs { get; internal set; } = [];
    public Link?[] Outputs { get; internal set; } = [];
    protected Link In => Inputs[0]!;
    protected Link Out => Outputs[0]!;

    /// <summary>AVFILTER_FLAG_SUPPORT_TIMELINE_GENERIC / _INTERNAL.</summary>
    protected virtual bool GenericTimeline => false;
    protected virtual bool InternalTimeline => false;
    internal bool IsDisabled => !Enabled;
    /// <summary>For internal timelines: whether 'enable' holds for the current main frame.</summary>
    protected bool Enabled { get; private set; } = true;
    /// <summary>The filter's <see cref="FrameSync"/> evaluates 'enable' when it takes a frame.</summary>
    protected virtual bool UsesFrameSync => false; // also for filters that evaluate it themselves
    /// <summary>AVFILTER_FLAG_METADATA_ONLY: sample data passes unchanged.</summary>
    protected internal virtual bool MetadataOnly => false;
    /// <summary>AVFILTERPAD_FLAG_NEEDS_WRITABLE.</summary>
    protected virtual bool NeedsWritable => false;

    /// <summary>The filter indexes planes with row * stride from their first byte: bottom-up frames (vflip) are copied for it.</summary>
    protected virtual bool NeedsTopDown => false;

    /// <summary>Reads the options; may change the pad types.</summary>
    protected internal virtual void Init() { }
    /// <summary>False while the formats of this filter still depend on lists of its neighbours (AVERROR(EAGAIN)).</summary>
    protected internal virtual bool FormatsReady => true;
    /// <summary>What the first input takes, for a filter that may not be ready: this list is merged with what the input offers before the next attempt.</summary>
    protected internal virtual int[]? KnownInputFormats => null;
    /// <summary>query_formats: fills the link lists; what is left unset becomes "anything, same on all pads".</summary>
    protected internal virtual void QueryFormats() { }
    /// <summary>config_props of an input pad.</summary>
    protected internal virtual void ConfigureInput(Link link) { }
    /// <summary>config_props of an output pad; the defaults were copied from the first input.</summary>
    protected internal virtual void ConfigureOutput(Link link) { }
    /// <summary>filter_frame; takes ownership of the frame.</summary>
    protected abstract void OnFrame(int pad, Frame f);

    /// <summary>End of one input. Default: ends all outputs.</summary>
    protected virtual void OnEof(int pad, long pts)
    {
        for (int i = 0; i < Outputs.Length; i++) SendEof(i, Rescale(pts, Inputs[pad]!.TimeBase, Outputs[i]!.TimeBase));
    }

    /// <summary>Asks for progress upstream; false when nothing can be produced now (external input needed, or finished).</summary>
    protected internal virtual bool Request()
    {
        bool any = false;
        foreach (var l in Inputs) if (l is { Eof: false, Closed: false }) any |= l.Src.Request();
        return any;
    }

    internal void ParseEnable(string s)
    {
        if (!GenericTimeline && !InternalTimeline) throw SharpFFException.NotSupported($"Timeline ('enable' option) not supported with filter '{Name}'");
        _enable = Expr.Parse(s, ["t", "n", "w", "h"]);
    }

    /// <summary>avfilter_process_command; false when the filter does not know the command.</summary>
    internal bool Command(string cmd, string arg)
    {
        if (cmd == "ping") return true;
        if (cmd == "enable")
        {
            ParseEnable(arg);
            return true;
        }
        return OnCommand(cmd, arg);
    }

    /// <summary>process_command. Default: sets options that may change at run time.</summary>
    protected virtual bool OnCommand(string cmd, string arg)
    {
        if (!Options.SetRuntime(Name, cmd, arg)) return false;
        OnOptionsChanged();
        return true;
    }

    /// <summary>A command has changed an option: read the options again.</summary>
    protected virtual void OnOptionsChanged() { }

    /// <summary>av_log(ctx, AV_LOG_INFO).</summary>
    protected void Info(string message) => Log.Write(LogLevel.Info, $"[{Instance} @ 0x0] {message}");

    /// <summary>Evaluates 'enable' for a frame of the first input.</summary>
    internal void UpdateEnabled(Link link, Frame f, long count)
    {
        if (_enable is null) return;
        _enableVars[0] = f.Pts == FFConst.NoPts ? double.NaN : f.Pts * link.TimeBase.ToDouble();
        _enableVars[1] = count;
        _enableVars[2] = link.Width;
        _enableVars[3] = link.Height;
        Enabled = Math.Abs(_enable.Eval(_enableVars)) >= 0.5;
    }

    /// <summary>Has no queues of its own.</summary>
    private bool Queues => this is not (ActivateFilter or BufferSink { Discards: false });

    internal void Receive(Link link, Frame f)
    {
        link.FramesIn++;
        link.SamplesIn += f.SampleCount;
        if (Graph.ShowsQueues && Queues)
        {
            link.Waiting.Enqueue(f);
            Graph.SetReady(this, 300);
            return;
        }
        Process(link, f);
    }

    /// <summary>The filter's ready field in C: the one with the highest value runs next.</summary>
    internal int Priority;

    /// <summary>filter_activate_default, only used in graphs that show their queues. Elsewhere frames run through these filters at once.</summary>
    internal virtual void RunOnce()
    {
        Priority = 0;
        bool done = Outputs.Length > 0 && AllOutputsDone;
        foreach (var l in Inputs)
        {
            if (done) while (l!.Waiting.TryDequeue(out var old)) Graph.Recycle(old);
            if (!l!.Waiting.TryDequeue(out var f)) continue;
            Process(l, f);
            Graph.SetReady(this, 300);
            return;
        }
        if (done) return;
        foreach (var l in Inputs)
            if (l is { Eof: true, EofTaken: false })
            {
                l.EofTaken = true;
                l.SetTime(l.EofPts);
                OnEof(l.DstPad, l.EofPts);
                Graph.SetReady(this, 200);
                return;
            }
    }

    private void Process(Link link, Frame f)
    {
        if (this is not ActivateFilter && !(Graph.ShowsQueues && this is BufferSink { Discards: false })) link.SetTime(f.Pts);
        if (link.DstPad == 0 && !UsesFrameSync) UpdateEnabled(link, f, link.FrameCount);
        if (NeedsTopDown && IsBottomUp(f)) Copy(f);
        if (NeedsWritable) MakeWritable(f);
        if (!Enabled && GenericTimeline) Send(0, f);
        else OnFrame(link.DstPad, f);
        link.FrameCount++;
    }

    internal void ReceiveEof(Link link, long pts)
    {
        if (Graph.ShowsQueues && Queues)
        {
            Graph.SetReady(this, 200);
            return;
        }
        link.SetTime(pts);
        OnEof(link.DstPad, pts);
    }

    /// <summary>ff_filter_frame: passes ownership of the frame downstream.</summary>
    protected void Send(int pad, Frame f)
    {
        var l = Outputs[pad]!;
        if (l.Closed || l.Eof) { Graph.Recycle(f); return; }
        l.Dst.Receive(l, f);
    }

    /// <summary>ff_outlink_set_status(EOF).</summary>
    protected void SendEof(int pad, long pts = FFConst.NoPts)
    {
        var l = Outputs[pad]!;
        if (l.Eof) return;
        (l.Eof, l.EofPts) = (true, pts);
        if (!l.Closed) l.Dst.ReceiveEof(l, pts);
    }

    /// <summary>ff_inlink_set_status(EOF): no more frames are wanted from this input.</summary>
    protected void CloseInput(int pad)
    {
        var l = Inputs[pad]!;
        if (l.Closed) return;
        l.Closed = true;
        l.Src.OutputClosed();
    }

    private void OutputClosed()
    {
        if (Array.TrueForAll(Outputs, static o => o!.Closed || o.Eof)) for (int i = 0; i < Inputs.Length; i++) CloseInput(i);
    }

    /// <summary>True once nobody downstream wants frames any more (for sources).</summary>
    protected bool AllOutputsDone => Array.TrueForAll(Outputs, static o => o!.Closed || o.Eof);

    protected static long Rescale(long pts, Rational from, Rational to) => pts == FFConst.NoPts || from == to ? pts : MathUtil.RescaleQ(pts, from, to);

    /// <summary>ff_get_video_buffer: a frame with the properties of the link.</summary>
    protected Frame NewVideo(Link l)
    {
        var f = NewVideo(l.PixelFormat, l.Width, l.Height);
        (f.SampleAspectRatio, f.ColorSpace, f.ColorRange, f.AlphaMode, f.ChromaLocation) = (l.Sar, l.ColorSpace, l.ColorRange, l.AlphaMode, l.ChromaLocation);
        return f;
    }
    protected Frame NewVideo(PixelFormat fmt, int w, int h)
    {
        var f = Graph.NewFrame();
        f.AllocVideo(fmt, w, h);
        if (fmt == PixelFormat.Pal8) SystematicPalette(f.Row(1, 0, 1024));
        return f;
    }

    /// <summary>avpriv_set_systematic_pal2 for BGR8, the first palette of every new PAL8 frame.</summary>
    private protected static void SystematicPalette(Span<byte> pal)
    {
        for (int i = 0; i < 256; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(pal.Slice(4 * i, 4), 0xff000000 | (uint)((i & 7) * 36) << 16 | (uint)((i >> 3 & 7) * 36) << 8 | (uint)((i >> 6) * 85));
    }

    protected Frame NewAudio(Link l, int samples)
    {
        var f = Graph.NewFrame();
        f.AllocAudio(l.SampleFormat, l.Layout, samples, l.SampleRate);
        return f;
    }

    protected Frame Clone(Frame f)
    {
        var r = Graph.NewFrame();
        r.Ref(f);
        return r;
    }

    protected void MakeWritable(Frame f)
    {
        foreach (ref var p in f.Planes)
            if (!p.Buffer!.IsWritable)
            {
                Copy(f);
                return;
            }
    }

    /// <summary>Gives the frame new buffers with the same samples.</summary>
    private void Copy(Frame f)
    {
        var c = Graph.NewFrame();
        if (f.IsVideo) c.AllocVideo(f.PixelFormat, f.Width, f.Height);
        else c.AllocAudio(f.SampleFormat, f.ChannelLayout, f.SampleCount);
        f.CopyDataTo(c);
        c.CopyProps(f);
        f.MoveFrom(c);
        Graph.Recycle(c);
    }

    private static bool IsBottomUp(Frame f)
    {
        if (f.IsVideo)
            foreach (ref var p in f.Planes)
                if (p.Stride < 0) return true;
        return false;
    }

    // ----- helpers for QueryFormats -----

    /// <summary>ff_set_common_formats.</summary>
    protected void SetFormats(params ReadOnlySpan<int> formats) => SetCommon(ValueSet<int>.Of(formats), static (l, s) => l.Formats ??= s);
    protected void SetSampleFormats(params ReadOnlySpan<SampleFormat> formats)
    {
        Span<int> t = stackalloc int[formats.Length];
        for (int i = 0; i < t.Length; i++) t[i] = (int)formats[i];
        SetFormats(t);
    }
    /// <summary>ff_set_common_channel_layouts and ff_set_common_samplerates.</summary>
    protected void SetLayouts(params ReadOnlySpan<ChannelLayout> layouts) => SetCommon(ValueSet<ChannelLayout>.Of(layouts), static (l, s) => l.Layouts ??= s);
    protected void SetSampleRates(params ReadOnlySpan<int> rates) => SetCommon(ValueSet<int>.Of(rates), static (l, s) => l.SampleRates ??= s);
    internal void SetCommon<TSet>(TSet set, Action<LinkFormats, TSet> assign)
    {
        foreach (var l in Inputs) assign(l!.In, set);
        foreach (var l in Outputs) assign(l!.Out, set);
    }

    public virtual void Dispose() { }
}

/// <summary>A filter without inputs that produces one frame per request.</summary>
public abstract class SourceFilter : Filter
{
    private bool _busy;

    internal sealed override void RunOnce()
    {
        Priority = 0;
        if (!AllOutputsDone) Produce();
    }

    /// <summary>Sends one frame or the end of the stream.</summary>
    protected abstract void Produce();

    /// <summary>Never re-entered: a frame must reach all branches of the graph before the next one starts.</summary>
    protected internal sealed override bool Request()
    {
        if (_busy || AllOutputsDone) return false;
        if (Graph.ShowsQueues)
        {   // two branches that ask before it is its turn get one frame
            Graph.SetReady(this, 100);
            Graph.RunReady();
            return true;
        }
        _busy = true;
        try
        {
            Produce();
            Graph.RunReady();
        }
        finally { _busy = false; }
        return true;
    }

    protected override void OnFrame(int pad, Frame f) => throw new InvalidOperationException();
}
