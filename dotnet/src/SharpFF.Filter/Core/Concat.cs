// Port of libavfilter/avf_concat.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    private static void RegisterConcat() => Add("concat", "n=2 v=1 a=0 unsafe=0", static () => new ConcatFilter());
}

/// <summary>Input pads are ordered by segment, then by output.</summary>
public sealed class ConcatFilter : Filter
{
    private struct Input
    {
        public long Pts, Frames, EofPts;
        public bool Ended, Done;
        public Queue<Frame>? Queue;
    }

    private int _segments, _outputs, _videos, _current, _active;
    private long _delta;
    private Input[] _in = [];
    private bool _running, _again;

    protected internal override void Init()
    {
        _segments = Options.Int("n", 1);
        _videos = Options.Int("v", 0);
        int audios = Options.Int("a", 0);
        long total = ((long)_videos + audios) * _segments;
        if (total is 0 or > 65536) throw SharpFFException.InvalidArgument($"concat: invalid number of streams ({total})");
        _outputs = _active = _videos + audios;
        OutputTypes = new MediaType[_outputs];
        Array.Fill(OutputTypes, MediaType.Audio);
        OutputTypes.AsSpan(0, _videos).Fill(MediaType.Video);
        InputTypes = new MediaType[total];
        for (int i = 0; i < total; i++) InputTypes[i] = OutputTypes[i % _outputs];
        _in = new Input[total];
    }

    protected internal override void QueryFormats()
    {
        for (int i = 0; i < _outputs; i++)
        {
            bool audio = i >= _videos;
            var formats = audio ? ValueSet<int>.Of(FormatLists.AllSampleFormats) : ValueSet<int>.Of(FormatLists.AllPixelFormats);
            var (rates, layouts) = (ValueSet<int>.All, ValueSet<ChannelLayout>.All);
            Set(Outputs[i]!.Out);
            for (int k = i; k < Inputs.Length; k += _outputs) Set(Inputs[k]!.In);

            void Set(LinkFormats l)
            {
                l.Formats = formats;
                if (audio) (l.SampleRates, l.Layouts) = (rates, layouts);
            }
        }
    }

    protected internal override void ConfigureOutput(Link o)
    {
        int n = o.SrcPad;
        var a = Inputs[n]!;
        (o.TimeBase, o.Width, o.Height, o.Sar, o.FrameRate) = (Rational.TimeBaseQ, a.Width, a.Height, a.Sar, a.FrameRate);
        bool safe = !Options.Bool("unsafe");
        for (int k = n + _outputs; k < Inputs.Length; k += _outputs)
        {
            var b = Inputs[k]!;
            if (b.FrameRate.Num != a.FrameRate.Num || b.FrameRate.Den != a.FrameRate.Den) o.FrameRate = new(1, 0);
            if (o.Type != MediaType.Video) continue;
            if (o.Sar.Num == 0) o.Sar = b.Sar;
            if (safe && (o.Width != b.Width || o.Height != b.Height || o.Sar.Num != b.Sar.Num && b.Sar.Num != 0 || o.Sar.Den != b.Sar.Den))
                throw SharpFFException.InvalidArgument($"Input link in{k / _outputs}:v{n} parameters (size {b.Width}x{b.Height}, SAR {b.Sar.Num}:{b.Sar.Den}) " +
                    $"do not match the corresponding output link parameters ({o.Width}x{o.Height}, SAR {o.Sar.Num}:{o.Sar.Den})");
        }
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        if (cmd != "next") return false;
        if (_current + _outputs >= _in.Length) throw SharpFFException.InvalidArgument("There is no next segment");
        NextSegment();
        Activate();
        return true;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (pad < _current) { Graph.Recycle(f); return; }
        if (pad / _outputs * _outputs == _current && !_running && _in[pad].Queue is not { Count: > 0 }) Push(pad, f);
        else
        {
            (_in[pad].Queue ??= new()).Enqueue(f);
            Activate();
        }
    }

    protected override void OnEof(int pad, long pts)
    {
        (_in[pad].Ended, _in[pad].EofPts) = (true, pts);
        Activate();
    }

    private void Push(int pad, Frame f)
    {
        ref var s = ref _in[pad];
        var (i, o) = (Inputs[pad]!, Outputs[pad % _outputs]!);
        f.Pts = MathUtil.RescaleQ(f.Pts, i.TimeBase, o.TimeBase);
        f.Duration = MathUtil.RescaleQ(f.Duration, i.TimeBase, o.TimeBase);
        s.Pts = f.Pts;
        s.Frames++;
        if (i.Type == MediaType.Audio) s.Pts = unchecked(s.Pts + MathUtil.RescaleQ(f.SampleCount, new(1, i.SampleRate), o.TimeBase));
        else if (s.Frames >= 2) s.Pts = MathUtil.Rescale(s.Pts, s.Frames, s.Frames - 1); // mean duration
        f.Pts = unchecked(f.Pts + _delta);
        Send(pad % _outputs, f);
    }

    private void Activate()
    {
        _again = true;
        if (_running) return;
        _running = true;
        while (_again)
        {
            _again = false;
            Step();
        }
        _running = false;
    }

    private void Step()
    {
        if (_current >= _in.Length) return;
        for (int k = _current; k < _current + _outputs; k++)
        {
            if (_in[k].Queue is not { Count: > 0 } q) continue;
            Push(k, q.Dequeue());
            _again = true;
            return;
        }
        for (int k = _current; k < _current + _outputs; k++)
        {
            if (!_in[k].Ended || _in[k].Done) continue;
            _in[k].Done = true;
            _active--;
            if (_current + _outputs >= _in.Length) SendEof(k - _current, _in[k].EofPts == FFConst.NoPts ? FFConst.NoPts : unchecked(_delta + Rescale(_in[k].EofPts, Inputs[k]!.TimeBase, Outputs[k - _current]!.TimeBase)));
            if (_active == 0) NextSegment();
            _again = true;
            return;
        }
    }

    private void NextSegment()
    {
        long length = _in[_current].Pts;
        for (int k = _current + 1; k < _current + _outputs; k++) length = Math.Max(length, _in[k].Pts);
        _delta += length;
        int last = _current;
        (_current, _active) = (_current + _outputs, _outputs);
        if (_current >= _in.Length) return;
        for (int o = _videos; o < _outputs; o++) Silence(last + o, o, length);
    }

    /// <summary>Pads an audio stream of the finished segment to the length of the segment.</summary>
    private void Silence(int pad, int output, long length)
    {
        var o = Outputs[output]!;
        Rational rate = new(1, o.SampleRate);
        if (length < _in[pad].Pts || _in[pad].Pts < long.MinValue + length) throw SharpFFException.InvalidData("concat: invalid timestamps");
        long left = MathUtil.RescaleQ(length - _in[pad].Pts, o.TimeBase, new(1, Inputs[pad]!.SampleRate));
        while (left > 0 && !o.Closed)
        {
            int n = (int)Math.Min(Math.Max(9600, o.SampleRate / 5), left);
            var f = NewAudio(o, n);
            for (int p = 0; p < f.PlaneCount; p++) AudioUtil.Silence(f.AudioData(p), f.SampleFormat);
            f.Pts = _delta - MathUtil.RescaleQ(left, rate, o.TimeBase);
            left -= n;
            Send(output, f);
        }
    }

    protected internal override bool Request()
    {
        bool any = false;
        for (int k = _current; k < Math.Min(_in.Length, _current + _outputs); k++)
            if (!_in[k].Ended && Inputs[k] is { Closed: false } l) any |= l.Src.Request();
        return any;
    }

    public override void Dispose()
    {
        foreach (var i in _in) while (i.Queue is { Count: > 0 } q) q.Dequeue().Dispose();
    }
}
