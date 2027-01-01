// Port of the essentials of libavfilter/buffersrc.c and buffersink.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>Feeds external frames into a graph.</summary>
public sealed class BufferSource : Filter
{
    protected internal override bool MetadataOnly => true;
    private readonly MediaType _type;
    public PixelFormat PixelFormat = PixelFormat.None;
    public int Width, Height, ColorSpace = 2, ChromaLocation, AlphaMode;
    public ColorRange ColorRange;
    public Rational Sar = new(0, 1), TimeBase, FrameRate = new(0, 0);
    public SampleFormat SampleFormat = SampleFormat.None;
    public int SampleRate;
    public ChannelLayout Layout;
    /// <summary>Downmix levels and matrix of the input.</summary>
    public List<SideData>? SideData;

    /// <summary>Takes the link properties from the first frame.</summary>
    public BufferSource(Frame f, Rational timeBase, Rational frameRate)
    {
        TimeBase = timeBase;
        FrameRate = frameRate;
        _type = f.IsVideo ? MediaType.Video : MediaType.Audio;
        if (f.IsVideo) (PixelFormat, Width, Height, Sar, ColorSpace, ColorRange, ChromaLocation, AlphaMode) = (f.PixelFormat, f.Width, f.Height, f.SampleAspectRatio, f.ColorSpace, f.ColorRange, f.ChromaLocation, f.AlphaMode);
        else (SampleFormat, SampleRate, Layout) = (f.SampleFormat, f.SampleRate, f.ChannelLayout);
        InputTypes = [];
        OutputTypes = [_type];
    }

    /// <summary>True while frames like this need no new graph (ifilter_parameters_change).</summary>
    public bool Matches(Frame f) => f.IsVideo
        ? f.PixelFormat == PixelFormat && f.Width == Width && f.Height == Height && f.ColorSpace == ColorSpace && f.ColorRange == ColorRange && f.ChromaLocation == ChromaLocation
        : f.SampleFormat == SampleFormat && f.SampleRate == SampleRate && (f.ChannelLayout == Layout || f.ChannelLayout.Order == ChannelOrder.Unspecified && f.ChannelLayout.Channels == Layout.Channels);

    protected internal override void QueryFormats()
    {
        var o = Out.Out;
        if (_type == MediaType.Audio)
        {
            o.Formats = ValueSet<int>.Of((int)SampleFormat);
            o.SampleRates = ValueSet<int>.Of(SampleRate);
            o.Layouts = ValueSet<ChannelLayout>.Of(Layout);
            return;
        }
        var d = PixelFormats.Get(PixelFormat);
        o.Formats = ValueSet<int>.Of((int)PixelFormat);
        if (FormatLists.IsRegularYuv(d))
        {
            o.ColorSpaces = ValueSet<int>.Of(ColorSpace);
            o.ColorRanges = FormatLists.IsForcedFullRange(PixelFormat) ? ValueSet<int>.Of(2) : ColorRange == ColorRange.Unspecified ? ValueSet<int>.Of(0, 1) : ValueSet<int>.Of((int)ColorRange);
        }
        // unspecified alpha counts as straight where that is asked for
        if (d.Has(PixFmtFlags.Alpha)) o.AlphaModes = AlphaMode == 0 ? ValueSet<int>.Of(0, 2) : ValueSet<int>.Of(AlphaMode);
        if ((d.Log2ChromaW | d.Log2ChromaH) != 0 && ChromaLocation != 0) o.ChromaLocations = ValueSet<int>.Of(ChromaLocation);
    }

    protected internal override void ConfigureOutput(Link link) =>
        (link.Width, link.Height, link.Sar, link.TimeBase, link.FrameRate, link.SideData) = (Width, Height, Sar, TimeBase, FrameRate, SideData);

    private const int ColorSpaceUnspecified = 2;

    /// <summary>CHECK_AUDIO_PARAM_CHANGE: a layout that is not known takes the one of the link.</summary>
    public bool Accepts(Frame f) => f.SampleFormat == SampleFormat && f.SampleRate == SampleRate &&
        (f.ChannelLayout == Layout || f.ChannelLayout.Order == ChannelOrder.Unspecified && f.ChannelLayout.Channels == Layout.Channels);

    /// <summary>Moves the frame into the graph.</summary>
    public void Push(Frame f)
    {
        var r = Graph.NewFrame();
        r.MoveFrom(f);
        if (!r.IsVideo) r.ChannelLayout = Layout;
        else
        {
            // what the input does not say is what the graph settled on
            if (r.ColorSpace == ColorSpaceUnspecified) r.ColorSpace = Out.ColorSpace;
            if (r.ColorRange == ColorRange.Unspecified) r.ColorRange = Out.ColorRange;
            if (r.AlphaMode == 0) r.AlphaMode = Out.AlphaMode;
            if (r.ChromaLocation == 0) r.ChromaLocation = Out.ChromaLocation;
        }
        Send(0, r);
        Graph.RunReady();
    }

    public void Close(long pts = FFConst.NoPts)
    {
        SendEof(0, pts);
        Graph.RunReady();
    }
    protected override void OnFrame(int pad, Frame f) => throw new InvalidOperationException();
    protected internal override bool Request() => false;
}

/// <summary>Collects the output of a graph.</summary>
public sealed class BufferSink : Filter
{
    protected internal override bool MetadataOnly => true;
    private readonly Queue<Frame> _queue = new();
    /// <summary>Accepted formats, null for any.</summary>
    public int[]? Formats, SampleRates, ColorRanges, ColorSpaces, AlphaModes, ChromaLocations;
    public ChannelLayout[]? Layouts;

    private readonly bool _discard;
    internal bool Discards => _discard;
    /// <param name="discard">nullsink: frames are dropped.</param>
    public BufferSink(MediaType type, bool discard = false) => (_discard, InputTypes, OutputTypes) = (discard, [type], []);

    /// <summary>Properties of the output stream (valid after Configure).</summary>
    public Link Link => In;
    public bool Finished { get; private set; }

    protected internal override void QueryFormats()
    {
        if (Formats is { Length: > 0 } f) In.In.Formats = ValueSet<int>.Of(f);
        if (ColorRanges is { Length: > 0 } c) In.In.ColorRanges = ValueSet<int>.Of(c);
        if (ColorSpaces is { Length: > 0 } cs) In.In.ColorSpaces = ValueSet<int>.Of(cs);
        if (AlphaModes is { Length: > 0 } am) In.In.AlphaModes = ValueSet<int>.Of(am);
        if (ChromaLocations is { Length: > 0 } cl) In.In.ChromaLocations = ValueSet<int>.Of(cl);
        if (SampleRates is { Length: > 0 } r) In.In.SampleRates = ValueSet<int>.Of(r);
        if (Layouts is { Length: > 0 } l) In.In.Layouts = ValueSet<ChannelLayout>.Of(l);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_discard) Graph.Recycle(f);
        else _queue.Enqueue(f);
    }
    protected override void OnEof(int pad, long pts) => Finished = true;

    internal bool Available => _queue.Count > 0 || Finished;
    /// <summary>A frame that was looked at has left the link.</summary>
    internal (int Frames, int Samples) Waiting => _peeked ? (_queue.Count - 1, _queue.Skip(1).Sum(static f => f.SampleCount)) : (_queue.Count, _queue.Sum(static f => f.SampleCount));
    private bool _peeked;

    public bool TryReceive(Frame f)
    {
        if (!_queue.TryDequeue(out var r)) return false;
        _peeked = false;
        if (Graph.ShowsQueues) In.SetTime(r.Pts);
        f.MoveFrom(r);
        Graph.Recycle(r);
        return true;
    }

    private bool Ask()
    {
        Graph.Wanted = this;
        try
        {
            Graph.RunReady();
            if (_queue.Count > 0 || Finished) return true;
            bool any = base.Request();
            Graph.RunReady();
            return any || _queue.Count > 0 || Finished;
        }
        finally { Graph.Wanted = null; }
    }

    /// <summary>Pulls until a frame is available; false when sources need input or everything ended.</summary>
    public bool Pull(Frame f)
    {
        while (_queue.Count == 0 && !Finished) if (!Ask()) break;
        return TryReceive(f);
    }

    /// <summary>The next frame, which stays queued; null at the end.</summary>
    public Frame? Peek()
    {
        while (_queue.Count == 0 && !Finished) if (!Ask()) break;
        if (!_queue.TryPeek(out var f)) return null;
        _peeked = true;
        if (Graph.ShowsQueues) In.SetTime(f.Pts);
        return f;
    }

    public override void Dispose() { while (_queue.TryDequeue(out var f)) f.Dispose(); }
}
