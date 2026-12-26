// Port of libavfilter/f_perms.c, libavfilter/f_realtime.c, libavfilter/f_cue.c and libavfilter/f_latency.c (LGPL-2.1-or-later).
using System.Diagnostics;
using System.Security.Cryptography;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>perms and aperms: controls whether frames are writable.</summary>
public sealed class PermissionsFilter : Filter
{
    private Lfg _random = null!;
    private int _mode;

    public PermissionsFilter(MediaType t) => (InputTypes, OutputTypes) = ([t], [t]);
    protected override bool GenericTimeline => true;
    protected internal override bool MetadataOnly => true;

    protected internal override void Init()
    {
        long seed = Options.L("seed");
        uint s = seed == -1 ? (uint)RandomNumberGenerator.GetInt32(int.MaxValue) : (uint)seed;
        Info($"random seed: 0x{s:x8}");
        _random = new(s);
        OnOptionsChanged();
    }

    protected override void OnOptionsChanged() => _mode = Options.I("mode");

    protected override void OnFrame(int pad, Frame f)
    {
        bool writable = true;
        foreach (ref var p in f.Planes) writable &= p.Buffer!.IsWritable;
        bool wanted = _mode switch { 1 => false, 2 => true, 3 => !writable, 4 => (_random.Next() & 1) != 0, _ => writable };
        if (Log.IsEnabled(LogLevel.Verbose)) Log.Verbose($"[{Instance} @ 0x0] {(writable ? "RW" : "RO")} -> {(wanted ? "RW" : "RO")}{(writable == wanted ? " (no-op)" : "")}");
        if (writable && !wanted)
        {
            Send(0, Clone(f));
            Graph.Recycle(f);
            return;
        }
        if (wanted) MakeWritable(f);
        Send(0, f);
    }
}

/// <summary>realtime and arealtime.</summary>
public sealed class RealtimeFilter : Filter
{
    private long _delta, _limit;
    private double _speed;
    private bool _started;

    public RealtimeFilter(MediaType t) => (InputTypes, OutputTypes) = ([t], [t]);
    protected internal override bool MetadataOnly => true;
    protected internal override void Init() => OnOptionsChanged();
    protected override void OnOptionsChanged() => (_limit, _speed) = (Options.L("limit"), Options.D("speed"));

    protected override void OnFrame(int pad, Frame f)
    {
        if (f.Pts != FFConst.NoPts)
        {
            long pts = (long)(MathUtil.RescaleQ(f.Pts, In.TimeBase, Rational.TimeBaseQ) / _speed), now = (long)Stopwatch.GetElapsedTime(0).TotalMicroseconds;
            long sleep = pts - now + _delta;
            if (!_started) (_started, sleep, _delta) = (true, 0, now - pts);
            if (Math.Abs((double)sleep) > _limit / _speed)
            {
                Log.Warn($"[{Instance} @ 0x0] time discontinuity detected: {sleep} us, resetting");
                (sleep, _delta) = (0, now - pts);
            }
            for (; sleep > 600_000_000; sleep -= 600_000_000) Thread.Sleep(600_000);
            if (sleep > 0) Thread.Sleep(TimeSpan.FromMicroseconds(sleep));
        }
        Send(0, f);
    }
}

/// <summary>cue and acue: holds frames back until a wall clock time.</summary>
public sealed class CueFilter : ActivateFilter
{
    private long _first, _cue, _preroll, _buffer;
    private int _status;

    public CueFilter(MediaType t) => (InputTypes, OutputTypes, _audio) = ([t], [t], t == MediaType.Audio);
    private readonly bool _audio;
    protected internal override bool MetadataOnly => _audio;
    protected internal override void Init() => (_cue, _preroll, _buffer) = (Options.L("cue"), Options.L("preroll"), Options.L("buffer"));

    protected override bool Activate()
    {
        if (QueuedFrames(0) == 0)
        {
            ForwardStatus();
            return false;
        }
        long pts = MathUtil.RescaleQ(Peek(0).Pts, In.TimeBase, Rational.TimeBaseQ);
        if (_status == 0) (_first, _status) = (pts, 1);
        if (_status == 1)
        {
            if (pts - _first < _preroll) return Forward();
            (_first, _status) = (pts, 2);
        }
        if (_status == 2)
        {
            pts = MathUtil.RescaleQ(Peek(0, QueuedFrames(0) - 1).Pts, In.TimeBase, Rational.TimeBaseQ);
            if (pts - _first < _buffer && BenchFilter.Now < _cue && !In.Eof) return false;
            _status = 3;
        }
        if (_status == 3)
        {
            for (long d; (d = BenchFilter.Now - _cue) < 0;) Thread.Sleep(TimeSpan.FromMicroseconds(Math.Clamp(-(d / 2), 100, 1000000)));
            _status = 4;
        }
        return Forward();
    }

    private bool Forward()
    {
        Send(0, TakeFrame(0)!);
        return true;
    }
}

/// <summary>latency and alatency: reports how far the output of the filter before it is behind its input.</summary>
public sealed class LatencyFilter : ActivateFilter
{
    private long _min = long.MaxValue, _max = long.MinValue;

    public LatencyFilter(MediaType t) => (InputTypes, OutputTypes, _video) = ([t], [t], t == MediaType.Video);
    private readonly bool _video;
    protected override bool InternalTimeline => true;
    protected internal override bool MetadataOnly => _video;

    protected override bool Activate()
    {
        if (Enabled && In.Src.Inputs.Length > 0)
        {
            var p = In.Src.Inputs[0]!;
            long delta = p.Type == MediaType.Audio ? p.SamplesIn - (In.SamplesIn - QueuedSamples(0)) : p.FramesIn - TakenFrames(0);
            if (delta > 0) (_min, _max) = (Math.Min(_min, delta), Math.Max(_max, delta));
        }
        if (TakeFrame(0) is { } f)
        {
            Send(0, f);
            return true;
        }
        ForwardStatus();
        return false;
    }

    public override void Dispose()
    {
        if (_min != long.MaxValue) Info($"Min latency: {_min}");
        if (_max != long.MinValue) Info($"Max latency: {_max}");
        base.Dispose();
    }
}
