// The scheduling of filters with an activate callback, see libavfilter/avfilter.c (LGPL-2.1-or-later).
using FFmpeg.Util;

namespace FFmpeg.Filter;

/// <summary>
/// A filter that queues its input frames and decides itself when to use them. <see cref="Activate"/> does one step and is called until
/// it returns false. As in C, filters do not run while another one is running: the graph picks the next one.
/// </summary>
public abstract class ActivateFilter : Filter
{
    private SampleQueue[] _q = [];
    private long[] _taken = [];
    private bool[] _wanted = [];
    private bool _again;
    private int _progress;

    protected sealed override bool UsesFrameSync => true;

    /// <summary>One step; true when something was consumed or sent.</summary>
    protected abstract bool Activate();

    private SampleQueue Q(int pad)
    {
        if (_q.Length == 0)
        {
            (_q, _taken, _wanted) = (new SampleQueue[Inputs.Length], new long[Inputs.Length], new bool[Inputs.Length]);
            for (int i = 0; i < _q.Length; i++) _q[i] = new(Graph, Inputs[i]!);
        }
        return _q[pad];
    }

    /// <summary>ff_inlink_queued_samples.</summary>
    protected int QueuedSamples(int pad) => Q(pad).Count;
    /// <summary>ff_inlink_queued_frames.</summary>
    protected int QueuedFrames(int pad) => Q(pad).Frames;
    internal (int Frames, int Samples) Queued(int pad) => _q.Length == 0 ? (0, 0) : (_q[pad].Frames, _q[pad].Count);
    /// <summary>ff_inlink_peek_frame.</summary>
    protected Frame Peek(int pad, int index = 0) => Q(pad).Peek(index);
    /// <summary>frame_count_out of the input.</summary>
    protected long TakenFrames(int pad) => _taken.Length == 0 ? 0 : _taken[pad];

    private Frame? Consumed(int pad, Frame? f)
    {
        if (f is null) return null;
        if (pad == 0) UpdateEnabled(Inputs[0]!, f, _taken[0]);
        _taken[pad]++;
        Inputs[pad]!.SetTime(f.Pts);
        _again = true;
        return f;
    }

    /// <summary>ff_inlink_consume_frame.</summary>
    protected Frame? TakeFrame(int pad) => Consumed(pad, Q(pad).TakeFrame());

    /// <summary>ff_inlink_consume_samples; the last frame may be shorter.</summary>
    protected Frame? TakeSamples(int pad, int min, int max) => Consumed(pad, Q(pad).Take(min, max, Inputs[pad]!.Eof));
    protected Frame? TakeSamples(int pad, int n) => TakeSamples(pad, n, n);

    /// <summary>ff_inlink_acknowledge_status: the input has ended and its queue is empty.</summary>
    protected bool Ended(int pad, out long pts)
    {
        pts = Inputs[pad]!.EofPts;
        return Inputs[pad]!.Eof && Q(pad).Frames == 0;
    }
    protected bool Ended(int pad) => Ended(pad, out _);

    /// <summary>ff_inlink_request_frame. When a step names no input, all of them are asked.</summary>
    protected void Want(int pad) => _wanted[pad] = true;

    /// <summary>Asks for another step.</summary>
    protected void Again() => _again = true;

    /// <summary>For filters that can go on forever: a frame was sent, the next one is due when it is asked for.</summary>
    protected void Produced() => _progress++;

    protected override void OnFrame(int pad, Frame f)
    {
        Q(pad).Add(f);
        Graph.SetReady(this, 300);
    }

    protected override void OnEof(int pad, long pts) => Graph.SetReady(this, 200);

    /// <summary>The filter's ready field in C: the one with the highest value runs next.</summary>
    internal int Ready;

    /// <summary>ff_filter_activate.</summary>
    internal void Step()
    {
        Ready = 0;
        if (AllOutputsDone) return;
        _again = false;
        Q(0);
        Array.Clear(_wanted);
        if (!(Activate() | _again)) return;
        _progress++;
        Graph.SetReady(this, 100);
    }

    protected internal override bool Request()
    {
        if (AllOutputsDone) return false;
        int before = _progress;
        Graph.SetReady(this, 100);
        Graph.RunReady();
        if (_progress != before) return true;
        bool any = false, some = Array.IndexOf(_wanted, true) >= 0;
        for (int i = 0; i < Inputs.Length; i++) if ((!some || _wanted[i]) && Inputs[i] is { Eof: false, Closed: false } l) any |= l.Src.Request();
        Graph.RunReady();
        return any || _progress != before;
    }

    /// <summary>FF_FILTER_FORWARD_STATUS for one input and one output.</summary>
    protected bool ForwardStatus()
    {
        if (!Ended(0, out long pts)) return false;
        SendEof(0, Rescale(pts, In.TimeBase, Out.TimeBase));
        return true;
    }

    public override void Dispose()
    {
        foreach (var q in _q) q.Dispose();
    }
}

/// <summary>An <see cref="ActivateFilter"/> with audio inputs and one audio output.</summary>
public abstract class ActivateAudioFilter : ActivateFilter
{
    protected ActivateAudioFilter(int inputs = 1)
    {
        InputTypes = new MediaType[inputs];
        Array.Fill(InputTypes, MediaType.Audio);
        OutputTypes = [MediaType.Audio];
    }

    protected int Channels => In.Layout.Channels;

    /// <summary>Sends <paramref name="s"/> with the properties of the frame, which is consumed.</summary>
    internal void Send<T>(Frame f, Samples<T> s, int pad = 0) where T : struct
    {
        var d = AudioUtil.Target(this, f, out bool same);
        if (!same) Graph.Recycle(f);
        s.Save(d);
        Send(pad, d);
    }
}
