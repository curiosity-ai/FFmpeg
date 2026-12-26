// Port of libavfilter/f_segment.c, libavfilter/f_interleave.c and libavfilter/f_streamselect.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>segment and asegment: splits a stream over several outputs.</summary>
public sealed class SegmentFilter : ActivateFilter
{
    private readonly MediaType _type;
    private bool _useTime;
    private long[] _points = [];
    private int _current;
    private long _last, _samples;

    public SegmentFilter(MediaType t) => (InputTypes, _type) = ([t], t);
    protected internal override bool MetadataOnly => true;

    protected internal override void Init()
    {
        string times = Options.Str("timestamps"), counts = Options.Str(_type == MediaType.Video ? "frames" : "samples");
        if (times.Length > 0 && counts.Length > 0) throw SharpFFException.InvalidArgument("Both timestamps and counts supplied.");
        _useTime = times.Length > 0;
        string s = _useTime ? times : counts;
        if (s.Length == 0) throw SharpFFException.InvalidArgument("Neither timestamps nor durations nor counts supplied.");
        var items = s.Split('|', StringSplitOptions.RemoveEmptyEntries);
        if (items.Length != s.AsSpan().Count('|') + 1) throw SharpFFException.InvalidArgument($"Invalid splits supplied: {s}");
        _points = new long[items.Length + 1];
        long cur = 0;
        for (int i = 0; i < items.Length; i++)
        {
            string a = items[i];
            long reference = 0;
            if (a[0] == '+') (reference, a) = (cur, a[1..]);
            if (_useTime) cur = ParseUtils.Duration(a);
            else if (!TryLeadingInteger(a, out cur)) throw SharpFFException.InvalidArgument($"Invalid splits supplied: {items[i]}");
            _points[i] = unchecked(cur + reference);
        }
        _points[^1] = long.MaxValue;
        OutputTypes = new MediaType[_points.Length];
        Array.Fill(OutputTypes, _type);
    }

    /// <summary>sscanf("%ld").</summary>
    private static bool TryLeadingInteger(string s, out long v)
    {
        s = s.TrimStart();
        int n = s.Length > 0 && s[0] is '+' or '-' ? 1 : 0;
        while (n < s.Length && char.IsAsciiDigit(s[n])) n++;
        return long.TryParse(s.AsSpan(0, n), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out v);
    }

    protected internal override void ConfigureInput(Link link)
    {
        if (_useTime) for (int i = 0; i < _points.Length - 1; i++) _points[i] = MathUtil.RescaleQ(_points[i], Rational.TimeBaseQ, link.TimeBase);
    }

    private void Next(long pts)
    {
        SendEof(_current, pts);
        _current++;
    }

    protected override bool Activate()
    {
        for (int i = _current; i < _points.Length; i++)
            if (Outputs[i]!.Closed)
            {
                CloseInput(0);
                for (int j = _current; j < _points.Length; j++) SendEof(j);
                return false;
            }
        Frame? f;
        if (_type == MediaType.Video) f = TakeFrame(0);
        else
        {
            long diff;
            while ((diff = _points[_current] - _samples) <= 0)
            {
                Next(_last);
                if (_current >= _points.Length) throw SharpFFException.InvalidArgument("asegment: no segment left");
            }
            long max = _useTime ? MathUtil.RescaleQ(diff, new(1, In.SampleRate), In.TimeBase) : Math.Clamp(diff, 1, int.MaxValue);
            f = max is <= 0 or > int.MaxValue ? TakeFrame(0) : TakeSamples(0, 1, (int)max);
        }
        if (f is not null)
        {
            _last = f.Pts;
            while (_current < _points.Length - 1 && (_useTime ? f.Pts : _type == MediaType.Video ? TakenFrames(0) - 1 : _samples) >= _points[_current]) Next(f.Pts);
            _samples += f.SampleCount;
            Send(_current, f);
        }
        if (Ended(0, out long pts)) for (int i = _current; i < _points.Length; i++) SendEof(i, pts);
        return f is not null;
    }
}

/// <summary>interleave and ainterleave: merges the frames of several inputs by time.</summary>
public sealed class InterleaveFilter : ActivateFilter
{
    private readonly MediaType _type;
    private int _mode;
    private long _pts;

    public InterleaveFilter(MediaType t) => (OutputTypes, _type) = ([t], t);

    protected internal override void Init()
    {
        if (Options.I("nb_inputs") is > 65536 and var n) throw SharpFFException.InvalidArgument($"interleave: {n} inputs");
        InputTypes = new MediaType[Options.I("nb_inputs")];
        Array.Fill(InputTypes, _type);
        _mode = Options.I("duration");
    }

    protected internal override void ConfigureOutput(Link o)
    {
        if (_type != MediaType.Video) return;
        (o.TimeBase, o.Width, o.Height, o.Sar, o.FrameRate) = (Rational.TimeBaseQ, In.Width, In.Height, In.Sar, new(1, 0));
        for (int i = 1; i < Inputs.Length; i++)
            if (Inputs[i] is { } l && (l.Width != In.Width || l.Height != In.Height || l.Sar.Num != In.Sar.Num || l.Sar.Den != In.Sar.Den))
                throw SharpFFException.InvalidArgument($"Parameters for input link input{i} (size {l.Width}x{l.Height}, SAR {l.Sar.Num}:{l.Sar.Den}) " +
                    $"do not match the corresponding output link parameters ({In.Width}x{In.Height}, SAR {In.Sar.Num}:{In.Sar.Den})");
    }

    protected override bool Activate()
    {
        int ended = 0, ready = 0, best = -1;
        for (int i = 0; i < Inputs.Length; i++)
            if (Ended(i)) ended++;
            else if (QueuedFrames(i) > 0) ready++;
        if (_mode == 1 && ended > 0 || _mode == 0 && ended == Inputs.Length || _mode == 2 && Ended(0))
        {
            SendEof(0, _pts);
            return false;
        }
        if (ready >= Inputs.Length - ended)
        {
            long min = long.MaxValue;
            for (int i = 0; i < Inputs.Length; i++)
            {
                if (QueuedFrames(i) == 0) continue;
                long pts = Peek(i).Pts;
                if (pts == FFConst.NoPts) throw SharpFFException.InvalidData("NOPTS value for input frame cannot be accepted");
                pts = MathUtil.RescaleQ(pts, Inputs[i]!.TimeBase, Rational.TimeBaseQ);
                if (pts < min) (min, best) = (pts, i);
            }
            if (best >= 0)
            {
                var f = TakeFrame(best)!;
                f.Pts = _pts = min;
                Send(0, f);
                return true;
            }
        }
        for (int i = 0; i < Inputs.Length; i++)
            if (QueuedFrames(i) == 0 && !Inputs[i]!.Eof)
            {
                Want(i);
                break;
            }
        return false;
    }
}

/// <summary>streamselect and astreamselect.</summary>
public sealed class StreamSelectFilter : Filter
{
    private readonly MediaType _type;
    private FrameSync? _sync;
    private int[] _map = [];
    private long[] _last = [];

    public StreamSelectFilter(MediaType t) => _type = t;
    protected override bool UsesFrameSync => true;

    protected internal override void Init()
    {
        if (Options.I("inputs") is > 65536 and var n) throw SharpFFException.InvalidArgument($"streamselect: {n} inputs");
        InputTypes = new MediaType[Options.I("inputs")];
        Array.Fill(InputTypes, _type);
        var map = Integers(Options.Str("map"));
        OutputTypes = new MediaType[map.Count];
        Array.Fill(OutputTypes, _type);
        _last = new long[InputTypes.Length];
        SetMap(map);
        _sync = new(this, InputTypes.Length, i => Inputs[i]!.Src.Request(), Process, pts =>
        {
            for (int i = 0; i < Outputs.Length; i++) SendEof(i, Rescale(pts, _sync!.TimeBase, Outputs[i]!.TimeBase));
        });
    }

    /// <summary>strtol with base 0, repeated until it finds no number.</summary>
    private static List<long> Integers(string s)
    {
        var r = new List<long>();
        for (int p = 0; ;)
        {
            while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
            bool negative = p < s.Length && s[p] == '-';
            if (p < s.Length && s[p] is '+' or '-') p++;
            int radix = 10;
            if (p < s.Length && s[p] == '0')
                (radix, p) = p + 2 < s.Length && s[p + 1] is 'x' or 'X' && char.IsAsciiHexDigit(s[p + 2]) ? (16, p + 2) : (8, p);
            int start = p;
            long v = 0;
            for (; p < s.Length; p++)
            {
                int d = char.IsAsciiHexDigit(s[p]) ? Convert.ToInt32(s[p..(p + 1)], 16) : 99;
                if (d >= radix) break;
                v = Math.Min(v * radix + d, uint.MaxValue);
            }
            if (p == start) return r;
            r.Add(negative ? -v : v);
        }
    }

    private void SetMap(List<long> map)
    {
        if (map.Count > InputTypes.Length) throw SharpFFException.InvalidArgument($"Unable to map more than the {InputTypes.Length} input pads available");
        foreach (long n in map) if (n < 0 || n >= InputTypes.Length) throw SharpFFException.InvalidArgument($"Input stream index {n} doesn't exist (there is only {InputTypes.Length} input streams defined)");
        if (map.Count == 0 || map.Count > OutputTypes.Length) throw SharpFFException.InvalidArgument("invalid mapping");
        _map = [.. map.Select(static n => (int)n)];
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        if (cmd != "map") return false;
        SetMap(Integers(arg));
        return true;
    }

    protected internal override void ConfigureOutput(Link o)
    {
        var l = Inputs[_map[o.SrcPad]]!;
        (o.Width, o.Height, o.Sar, o.FrameRate, o.TimeBase) = (l.Width, l.Height, l.Sar, l.FrameRate, l.TimeBase);
        if (_sync!.TimeBase.Num != 0) return;
        for (int i = 0; i < Inputs.Length; i++)
            (_sync[i].TimeBase, _sync[i].Sync, _sync[i].Before, _sync[i].After) = (Inputs[i]!.TimeBase, 1, SyncExtend.Stop, SyncExtend.Stop);
        _sync.Configure(null);
    }

    protected override void OnFrame(int pad, Frame f) => _sync!.Push(pad, f);
    protected override void OnEof(int pad, long pts) => _sync!.PushEof(pad, pts);
    protected internal override bool Request() => !_sync!.Finished && _sync.Request();

    private void Process()
    {
        for (int j = 0; j < Inputs.Length; j++)
            for (int i = 0; i < _map.Length; i++)
            {
                if (_map[i] != j) continue;
                var o = Outputs[i]!;
                var f = _sync!.Peek(j)!;
                if (_type == MediaType.Audio && _last[j] == f.Pts && o.FramesIn > 0) continue;
                _last[j] = f.Pts;
                var c = Clone(f);
                c.Pts = Rescale(_sync.Pts, _sync.TimeBase, o.TimeBase);
                Send(i, c);
            }
    }

    public override void Dispose() => _sync?.Dispose();
}
