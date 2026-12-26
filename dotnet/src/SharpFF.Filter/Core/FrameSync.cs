// Port of libavfilter/framesync.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

public enum SyncExtend { Stop, Null, Infinity }

/// <summary>Synchronises several inputs by timestamp and raises <see cref="OnEvent"/> for every output instant.</summary>
public sealed class FrameSync(Filter parent, int count, Func<int, bool> request, Action onEvent, Action<long> onEof)
{
    public enum State { Bof, Run, Eof }

    public sealed class Input
    {
        internal readonly Queue<Frame> Queue = new();
        internal bool Finished, HaveNext;
        internal long EofPts;
        internal State State;
        internal Frame? Frame, FrameNext;
        internal long Pts = FFConst.NoPts, PtsNext = FFConst.NoPts;
        internal bool Nearest;
        /// <summary>frame_count_out of the link.</summary>
        public long Consumed { get; internal set; }
        public Rational TimeBase;
        public SyncExtend Before, After;
        public uint Sync;
    }

    private readonly Input[] _in = [.. Enumerable.Range(0, count).Select(static _ => new Input())];
    private uint _level = uint.MaxValue;
    private bool _ready, _eof, _busy;
    public Rational TimeBase;
    public long Pts { get; private set; }
    public Input this[int i] => _in[i];

    public const string OptionSpec = " eof_action=repeat shortest=0 repeatlast=1 ts_sync_mode=default";

    /// <summary>ff_framesync_init_dualinput + ff_framesync_configure with the common options.</summary>
    public void ConfigureDual(Link a, Link b, FilterOptions? o)
    {
        (_in[0].TimeBase, _in[1].TimeBase) = (a.TimeBase, b.TimeBase);
        (_in[0].Sync, _in[0].Before, _in[0].After) = (2, SyncExtend.Stop, SyncExtend.Infinity);
        (_in[1].Sync, _in[1].Before, _in[1].After) = (1, SyncExtend.Null, SyncExtend.Infinity);
        Configure(o);
    }

    public void Configure(FilterOptions? o)
    {
        int eof = o?.Int("eof_action", 0, 2, ("repeat", 0), ("endall", 1), ("pass", 2)) ?? 0;
        bool shortest = o?.Bool("shortest") ?? false, repeat = o?.Bool("repeatlast") ?? true;
        bool nearest = o?.Int("ts_sync_mode", 0, 1, ("default", 0), ("nearest", 1)) == 1;
        if (!repeat || eof == 2) (repeat, eof) = (false, 2);
        if (shortest || eof == 1) shortest = true;
        if (!repeat) for (int i = 1; i < _in.Length; i++) (_in[i].After, _in[i].Sync) = (SyncExtend.Null, 0);
        if (shortest) foreach (var x in _in) x.After = SyncExtend.Stop;
        if (TimeBase.Num == 0)
        {
            foreach (var x in _in)
                if (x.Sync != 0) TimeBase = TimeBase.Num != 0 ? GcdQ(TimeBase, x.TimeBase) : x.TimeBase;
            if (TimeBase.Num == 0) throw SharpFFException.InvalidArgument("Impossible to set time base");
        }
        _nearest = nearest;
        UpdateLevel(FFConst.NoPts);
    }

    private bool _nearest;

    /// <summary>av_gcd_q with max_den = AV_TIME_BASE / 2 and AV_TIME_BASE_Q as default.</summary>
    internal static Rational GcdQ(Rational a, Rational b)
    {
        long gcd = MathUtil.Gcd(a.Den, b.Den), lcm = a.Den / gcd * b.Den;
        return lcm < 500000 ? Rational.Reduce(MathUtil.Gcd(a.Num, b.Num), lcm) : Rational.TimeBaseQ;
    }

    private void UpdateLevel(long eofPts)
    {
        uint level = 0;
        foreach (var x in _in) if (x.State != State.Eof) level = Math.Max(level, x.Sync);
        if (_nearest) foreach (var x in _in) x.Nearest = x.Sync < level;
        if (level != 0) _level = level;
        else SetEof(eofPts);
    }

    private void SetEof(long pts)
    {
        if (_eof) return;
        (_eof, _ready) = (true, false);
        onEof(pts);
    }

    public bool Finished => _eof;

    public void Push(int i, Frame f)
    {
        if (_eof) { parent.Graph.Recycle(f); return; }
        _in[i].Queue.Enqueue(f);
        Run();
    }

    public void PushEof(int i, long pts)
    {
        (_in[i].Finished, _in[i].EofPts) = (true, pts);
        Run();
    }

    /// <summary>Asks the inputs that are still missing for frames; false when none of them can deliver.</summary>
    public bool Request()
    {
        if (_busy) return false;
        bool any = false;
        parent.Graph.Holding = parent.Graph.ShowsQueues;
        for (int i = 0; i < _in.Length; i++)
            if (_in[i] is { HaveNext: false, Finished: false, State: not State.Eof } x && x.Queue.Count == 0) any |= request(i);
        if (parent.Graph.Holding)
        {
            parent.Graph.Holding = false;
            parent.Graph.RunReady();
        }
        Run();
        return any || _eof;
    }

    private void Run()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            while (Advance())
            {
                onEvent();
                _ready = false;
            }
        }
        finally { _busy = false; }
    }

    private bool Advance()
    {
        while (!_ready && !_eof)
        {
            if (!Consume()) return false;
            long pts = long.MaxValue;
            foreach (var x in _in) if (x.HaveNext && x.PtsNext < pts) pts = x.PtsNext;
            if (_eof) return false;
            if (pts == long.MaxValue) { SetEof(FFConst.NoPts); return false; }
            foreach (var x in _in)
            {
                if (x.PtsNext != pts && !(x.Nearest && x.HaveNext && x.PtsNext != long.MaxValue && x.Pts != FFConst.NoPts && x.PtsNext - pts < pts - x.Pts) &&
                    !(x.Before == SyncExtend.Infinity && x.State == State.Bof)) continue;
                if (x.Frame is not null) parent.Graph.Recycle(x.Frame);
                (x.Frame, x.Pts, x.FrameNext, x.PtsNext, x.HaveNext) = (x.FrameNext, x.PtsNext, null, FFConst.NoPts, false);
                x.State = x.Frame is not null ? State.Run : State.Eof;
                if (x.Sync == _level && x.Frame is not null) _ready = true;
                if (x.State == State.Eof && x.After == SyncExtend.Stop) SetEof(FFConst.NoPts);
            }
            if (_ready) foreach (var x in _in) if (x.State == State.Bof && x.Before == SyncExtend.Stop) _ready = false;
            Pts = pts;
        }
        return _ready && !_eof;
    }

    /// <summary>consume_from_fifos; false while an input is still missing.</summary>
    private bool Consume()
    {
        bool missing = false;
        for (int i = 0; i < _in.Length; i++)
        {
            var x = _in[i];
            if (x.HaveNext || x.State == State.Eof) continue;
            if (parent.Graph.ShowsQueues && x.Queue.Count == 0 && !x.Finished)
            {   // the frame arrives when it is the turn of the other filters
                missing = true;
                request(i);
                continue;
            }
            while (x.Queue.Count == 0 && !x.Finished) if (!request(i)) return false;
            if (x.Queue.TryDequeue(out var f))
            {
                if (i == 0) parent.UpdateEnabled(parent.Inputs[0]!, f, x.Consumed);
                x.Consumed++;
                f.Pts = MathUtil.RescaleQRnd(f.Pts, x.TimeBase, TimeBase, Rounding.NearInf | Rounding.PassMinMax);
                (x.FrameNext, x.PtsNext) = (f, f.Pts);
            }
            else
            {
                x.Sync = 0;
                UpdateLevel(x.EofPts == FFConst.NoPts ? x.EofPts : MathUtil.RescaleQ(x.EofPts, x.TimeBase, TimeBase));
                (x.FrameNext, x.PtsNext) = (null, x.State != State.Run || x.After == SyncExtend.Infinity ? long.MaxValue : x.Pts + 1);
            }
            x.HaveNext = true;
        }
        return !missing;
    }

    /// <summary>ff_framesync_get_frame with get = 0: stays owned by the synchroniser.</summary>
    public Frame? Peek(int i) => _in[i].Frame;

    /// <summary>ff_framesync_get_frame with get = 1: a frame the caller owns.</summary>
    public Frame? Take(int i)
    {
        var x = _in[i];
        if (x.Frame is not { } f) return null;
        long next = x.HaveNext ? x.PtsNext : long.MaxValue;
        for (int j = 0; j < _in.Length; j++)
            if (j != i && _in[j].Sync != 0 && (!_in[j].HaveNext || _in[j].PtsNext < next))
            {
                var c = parent.Graph.NewFrame();
                c.Ref(f);
                return c;
            }
        x.Frame = null;
        return f;
    }

    public void Dispose()
    {
        foreach (var x in _in)
        {
            x.Frame?.Dispose();
            x.FrameNext?.Dispose();
            while (x.Queue.TryDequeue(out var f)) f.Dispose();
        }
    }
}
