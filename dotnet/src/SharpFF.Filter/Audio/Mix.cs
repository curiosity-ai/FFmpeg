// Port of libavfilter/af_amix.c and af_pan.c (LGPL-2.1-or-later).
using SharpFF.SwResample;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class AMixFilter : Filter
{
    private const int On = 1, Eof = 2;

    private int _count, _duration;
    private float _transition, _weightSum;
    private bool _normalize, _running, _again;
    private float[] _weights = [], _norm = [], _scale = [];
    private byte[] _state = [];
    private AudioFifo[] _fifos = [];
    private Queue<Frame>[] _pending = [];
    private long[] _eofPts = [];
    private readonly Queue<(int Samples, long Pts)> _frames = new();
    private (int Samples, long Pts) _head;
    private bool _hasHead;
    private long _nextPts = FFConst.NoPts;

    public AMixFilter() => OutputTypes = [MediaType.Audio];

    protected internal override void Init()
    {
        _count = Options.Int("inputs", 1, short.MaxValue);
        InputTypes = new MediaType[_count];
        Array.Fill(InputTypes, MediaType.Audio);
        _duration = Options.Int("duration", 0, 2, ("longest", 0), ("shortest", 1), ("first", 2));
        _transition = (float)Options.Double("dropout_transition", 0, int.MaxValue);
        _normalize = Options.Bool("normalize");
        _weights = new float[_count];
        ParseWeights();
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        if (cmd is not ("weights" or "normalize")) return false;
        Options.Set(Name, cmd, arg);
        _normalize = Options.Bool("normalize");
        ParseWeights();
        for (int i = 0; i < _count; i++) _norm[i] = _weightSum / MathF.Abs(_weights[i]);
        CalculateScales(0);
        return true;
    }

    private void ParseWeights()
    {
        _weightSum = 0;
        ReadOnlySpan<char> s = Options.Get("weights") ?? "1 1";
        float last = 1;
        int i = 0;
        while (i < _count)
        {
            last = (float)Expr.ParseNumber(s, out int n);
            _weights[i++] = last;
            _weightSum += MathF.Abs(last);
            s = s[n..];
            if (s.IsEmpty) break;
            s = s[1..];
        }
        for (; i < _count; i++) _weightSum += MathF.Abs(_weights[i] = last);
    }

    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.Flt, SampleFormat.FltP, SampleFormat.Dbl, SampleFormat.DblP);

    protected internal override void ConfigureOutput(Link o)
    {
        o.TimeBase = new(1, o.SampleRate);
        (_norm, _scale, _state, _eofPts) = (new float[_count], new float[_count], new byte[_count], new long[_count]);
        (_fifos, _pending) = (new AudioFifo[_count], new Queue<Frame>[_count]);
        for (int i = 0; i < _count; i++)
        {
            _fifos[i] = new(o.SampleFormat, o.Layout.Channels);
            _pending[i] = new();
            _state[i] = On;
            _norm[i] = _weightSum / MathF.Abs(_weights[i]);
        }
        CalculateScales(0);
    }

    private void CalculateScales(int samples)
    {
        float sum = 0;
        for (int i = 0; i < _count; i++) if ((_state[i] & On) != 0) sum += MathF.Abs(_weights[i]);
        for (int i = 0; i < _count; i++)
        {
            if ((_state[i] & On) == 0) { _scale[i] = 0; continue; }
            float w = MathF.Abs(_weights[i]);
            if (_norm[i] > sum / w)
            {
                _norm[i] -= _weightSum / w / _count * samples / (_transition * Out.SampleRate);
                _norm[i] = Math.Max(_norm[i], sum / w);
            }
            _scale[i] = !_normalize ? w : 1.0f / _norm[i] * (_weights[i] > 0 ? 1 : -1);
        }
    }

    private bool NextFrame()
    {
        if (!_hasHead) _hasHead = _frames.TryDequeue(out _head);
        return _hasHead;
    }

    private void RemoveSamples(int n)
    {
        while (n > 0 && NextFrame())
        {
            int k = Math.Min(n, _head.Samples);
            n -= k;
            _head = (_head.Samples - k, unchecked(_head.Pts + k));
            _hasHead = _head.Samples > 0;
        }
    }

    private void Output()
    {
        int n;
        if ((_state[0] & On) != 0)
        {
            n = NextFrame() ? _head.Samples : 0;
            for (int i = 1; i < _count; i++)
                if ((_state[i] & On) != 0 && _fifos[i].Count is var have && have < n)
                {
                    if ((_state[i] & Eof) == 0) return;
                    n = have;
                }
            if (_hasHead) _nextPts = _head.Pts;
        }
        else
        {
            n = int.MaxValue;
            for (int i = 1; i < _count; i++) if ((_state[i] & On) != 0) n = Math.Min(n, _fifos[i].Count);
            if (n == int.MaxValue) { SendEof(0, _nextPts); return; }
        }
        RemoveSamples(n);
        CalculateScales(n);
        if (n == 0) return;
        var f = NewAudio(Out, n);
        for (int p = 0; p < f.PlaneCount; p++) f.AudioData(p).Clear();
        bool dbl = Out.SampleFormat.BytesPerSample == 8;
        for (int i = 0; i < _count; i++)
        {
            if ((_state[i] & On) == 0) continue;
            for (int p = 0; p < f.PlaneCount; p++)
                if (dbl) AudioMath.MacDouble(f.AudioData(p), _fifos[i].Peek(p, n), _scale[i]);
                else AudioMath.MacFloat(f.AudioData(p), _fifos[i].Peek(p, n), _scale[i]);
            _fifos[i].Skip(n);
        }
        (f.Pts, f.Duration) = (_nextPts, n);
        if (_nextPts != FFConst.NoPts) _nextPts += n;
        Send(0, f);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _pending[pad].Enqueue(f);
        Activate();
    }

    protected override void OnEof(int pad, long pts)
    {
        _eofPts[pad] = pts;
        Activate();
    }

    /// <summary>activate, run until nothing changes.</summary>
    private void Activate()
    {
        _again = true;
        if (_running) return;
        _running = true;
        while (_again && !Out.Eof && !Out.Closed)
        {
            _again = false;
            Step();
        }
        _running = false;
    }

    private void Step()
    {
        for (int i = 0; i < _count; i++)
        {
            if (!_pending[i].TryDequeue(out var f)) continue;
            _again = true;
            if (i == 0) _frames.Enqueue((f.SampleCount, Rescale(f.Pts, Inputs[0]!.TimeBase, Out.TimeBase)));
            _fifos[i].Write(f);
            Graph.Recycle(f);
            Output();
        }
        for (int i = 0; i < _count; i++)
        {
            if (!Inputs[i]!.Eof || _pending[i].Count > 0 || (_state[i] & On) == 0) continue;
            if ((_state[i] & Eof) == 0) { _state[i] |= Eof; _again = true; }
            if (_fifos[i].Count > 0) continue;
            _state[i] &= unchecked((byte)~On);
            _again = true;
            if (_count == 1) { SendEof(0, Rescale(_eofPts[0], In.TimeBase, Out.TimeBase)); return; }
        }
        int active = _state.Count(static s => (s & On) != 0);
        if (active == 0 || _duration == 2 && (_state[0] & On) == 0 || _duration == 1 && active != _count) { Finish(); return; }
        // request_samples when no input has to be asked first
        if ((_state[0] & On) != 0 && !NextFrame()) return;
        int wanted = (_state[0] & On) != 0 ? _head.Samples : _duration == 2 ? _fifos[0].Count : 1;
        for (int i = 1; i < _count; i++) if ((_state[i] & (On | Eof)) == On && _fifos[i].Count < wanted) return;
        int left = _fifos.Sum(static x => x.Count);
        if (_count > 1) Output();
        _again |= Out.Eof || _fifos.Sum(static x => x.Count) != left;
    }

    private void Finish()
    {
        SendEof(0, _nextPts);
        for (int i = 0; i < _count; i++) CloseInput(i);
    }

    protected internal override bool Request()
    {
        if (Out.Eof) return false;
        int wanted = 1;
        if ((_state[0] & On) != 0)
        {
            if (!NextFrame()) return Ask(0);
            wanted = _head.Samples;
        }
        for (int i = 1; i < _count; i++) if ((_state[i] & (On | Eof)) == On && _fifos[i].Count < wanted) return Ask(i);
        Activate();
        return Out.Eof;
    }

    private bool Ask(int i) => Inputs[i] is { Eof: false } l && l.Src.Request();

    public override void Dispose()
    {
        foreach (var f in _fifos) f.Dispose();
        foreach (var q in _pending) while (q.TryDequeue(out var f)) f.Dispose();
    }
}

public sealed class PanFilter : Filter
{
    private const int MaxChannels = 64;
    private readonly double[,] _gain = new double[MaxChannels, MaxChannels];
    private ChannelLayout _layout;
    private ulong _renorm;
    private bool _named, _pure;
    private Resampler? _swr;

    public PanFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Audio]);

    private static void Skip(ref ReadOnlySpan<char> s) => s = s.TrimStart();

    private static int Channel(ref ReadOnlySpan<char> s, string what, out bool named)
    {
        Skip(ref s);
        int n = 0;
        while (n < s.Length && n < 7 && s[n] is >= 'A' and <= 'Z') n++;
        named = n > 0;
        int ch = -1;
        if (named) ch = ChannelLayout.ChannelFromName(s[..n].ToString());
        else if (s.Length > 0 && s[0] == 'c')
        {
            for (n = 1; n < s.Length && char.IsAsciiDigit(s[n]); n++) { }
            if (!int.TryParse(s[1..n], out ch) || ch >= MaxChannels) ch = -1;
        }
        if (ch < 0) throw SharpFFException.InvalidArgument($"Expected {what} channel name, got \"{s}\"");
        s = s[n..];
        return ch;
    }

    protected internal override void Init()
    {
        var parts = Options.Str("args").Split('|', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw SharpFFException.InvalidArgument("pan filter needs a channel layout and a set of channel definitions as parameter");
        if (!ChannelLayout.TryParse(parts[0], out _layout)) throw SharpFFException.InvalidArgument($"Invalid channel layout '{parts[0]}'");
        if (_layout.Channels > MaxChannels) throw SharpFFException.NotSupported($"af_pan supports a maximum of {MaxChannels} channels.");
        ulong used = 0;
        bool numbered = false;
        for (int k = 1; k < parts.Length; k++)
        {
            ReadOnlySpan<char> a = parts[k];
            int o = Channel(ref a, "out", out bool named);
            if (named && (o = _layout.IndexOf(o)) < 0) throw SharpFFException.InvalidArgument($"Channel \"{parts[k]}\" does not exist in the chosen layout");
            if (o >= _layout.Channels) throw SharpFFException.InvalidArgument($"Invalid out channel name \"{parts[k]}\"");
            if ((used >> o & 1) != 0) throw SharpFFException.InvalidArgument($"Can not reference out channel {o} twice");
            used |= 1UL << o;
            Skip(ref a);
            if (a.Length > 0 && a[0] == '<') _renorm |= 1UL << o;
            else if (a.Length == 0 || a[0] != '=') throw SharpFFException.InvalidArgument($"Syntax error after channel name in \"{parts[k]}\"");
            a = a[1..];
            ulong usedIn = 0;
            double sign = 1;
            while (true)
            {
                double gain = 1;
                Skip(ref a);
                double v = Expr.Strtod(a, out int n);
                if (n > 0)
                {
                    gain = v;
                    a = a[n..];
                    var b = a;
                    Skip(ref b);
                    if (b.Length > 0 && b[0] == '*') a = b[1..];
                }
                int i = Channel(ref a, "in", out named);
                if (named) _named = true; else numbered = true;
                if (_named && numbered) throw SharpFFException.InvalidArgument("Can not mix named and numbered channels");
                if (i >= MaxChannels) throw SharpFFException.NotSupported($"Input channel id {i} is not supported");
                if ((usedIn >> i & 1) != 0) throw SharpFFException.InvalidArgument($"Can not reference in channel {i} twice");
                usedIn |= 1UL << i;
                _gain[o, i] = sign * gain;
                Skip(ref a);
                if (a.IsEmpty) break;
                sign = a[0] switch { '-' => -1, '+' => 1, _ => throw SharpFFException.InvalidArgument($"Syntax error near \"{a}\"") };
                a = a[1..];
            }
        }
        _pure = true;
        for (int o = 0; o < MaxChannels; o++)
        {
            int count = 0;
            for (int i = 0; i < MaxChannels; i++)
            {
                if (_gain[o, i] is not (0.0 or 1.0)) _pure = false;
                if (_gain[o, i] != 0 && count++ > 0) _pure = false;
            }
        }
    }

    protected internal override void QueryFormats()
    {
        In.In.Layouts = ValueSet<ChannelLayout>.All;
        Out.Out.Layouts = ValueSet<ChannelLayout>.Of(_layout);
    }

    protected internal override void ConfigureInput(Link l)
    {
        int channels = l.Layout.Channels, outs = _layout.Channels;
        if (channels > MaxChannels) throw SharpFFException.NotSupported($"af_pan supports a maximum of {MaxChannels} channels.");
        if (_named)
            for (int i = 0, j = 0; i < MaxChannels; i++)
                if (l.Layout.IndexOf(i) >= 0)
                {
                    for (int k = 0; k < outs; k++) _gain[k, j] = _gain[k, i];
                    j++;
                }
        ResamplerOptions opts;
        if (_pure)
        {
            var map = new int[outs];
            for (int o = 0; o < outs; o++)
            {
                map[o] = -1;
                for (int j = channels - 1; j >= 0; j--) if (_gain[o, j] != 0) map[o] = j;
            }
            opts = new() { ChannelMap = map, UsedLayout = _layout };
        }
        else
        {
            var m = new double[outs * channels];
            for (int o = 0; o < outs; o++)
            {
                double t = 0;
                if ((_renorm >> o & 1) != 0) for (int j = 0; j < channels; j++) t += Math.Abs(_gain[o, j]);
                if (t is > -1E-5 and < 1E-5) t = 1;
                for (int j = 0; j < channels; j++) m[o * channels + j] = _gain[o, j] / t;
            }
            opts = new() { Matrix = m };
        }
        _swr = new(l.Layout, l.SampleFormat, l.SampleRate, _layout, l.SampleFormat, l.SampleRate, opts);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = Graph.NewFrame();
        long pts = f.Pts;
        _swr!.Convert(f, o, f.SampleCount);
        (o.Pts, o.ChannelLayout) = (pts, Out.Layout);
        Graph.Recycle(f);
        Send(0, o);
    }

    public override void Dispose() => _swr?.Dispose();
}
