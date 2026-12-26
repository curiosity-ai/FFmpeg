// Port of libavfilter/af_aecho.c and f_reverse.c (LGPL-2.1-or-later).
using System.Numerics.Tensors;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterEchoTempoBiquads()
    {
        Add("aecho", "in_gain=0.6 out_gain=0.3 delays=1000 decays=0.5", static () => new AEchoFilter());
        Add("areverse", "", static () => new ReverseFilter(MediaType.Audio));
        Add("reverse", "", static () => new ReverseFilter(MediaType.Video));
        RegisterBiquads();
        Add("atempo", "tempo=1", static () => new ATempoFilter());
        Add("loudnorm", "I|i=-24 LRA|lra=7 TP|tp=-2 measured_I|measured_i=0 measured_LRA|measured_lra=0 measured_TP|measured_tp=99 measured_thresh=-70 offset=0 linear=1 dual_mono=0 print_format=none stats_file",
            static () => new LoudNormFilter());
    }
}

public sealed class AEchoFilter : Filter
{
    private float[] _delay = [], _decay = [];
    private int[] _samples = [];
    private double _inGain, _outGain;
    // the C code multiplies in single precision unless the samples are doubles
    private float[][] _history = [];
    private double[][] _historyDbl = [];
    private int _max, _index;
    private long _nextPts = FFConst.NoPts;

    public AEchoFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Audio]);

    protected internal override void Init()
    {
        _inGain = (float)Options.Double("in_gain", 0, 1);
        _outGain = (float)Options.Double("out_gain", 0, 1);
        (_delay, _decay) = (Items("delays"), Items("decays"));
        if (_delay.Length != _decay.Length) throw SharpFFException.InvalidArgument($"Number of delays {_delay.Length} differs from number of decays {_decay.Length}.");
        if (_delay.Length == 0) throw SharpFFException.InvalidArgument("At least one decay & delay must be set.");
        foreach (float d in _delay) if (!(d > 0 && d <= 90000)) throw SharpFFException.InvalidArgument($"aecho delay {d} is out of allowed range: (0, 90000]");
        foreach (float d in _decay) if (!(d > 0 && d <= 1)) throw SharpFFException.InvalidArgument($"aecho decay {d} is out of allowed range: (0, 1]");
    }

    private float[] Items(string option)
    {
        var r = new List<float>();
        foreach (var s in Options.Str(option).Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            double v = Expr.ParseNumber(s.AsSpan().Trim(), out int n);
            if (n > 0) r.Add((float)v);
        }
        return [.. r];
    }

    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.S16P, SampleFormat.S32P, SampleFormat.FltP, SampleFormat.DblP);

    protected internal override void ConfigureOutput(Link o)
    {
        _samples = new int[_delay.Length];
        for (int i = 0; i < _delay.Length; i++)
        {
            _samples[i] = (int)Math.Min(_delay[i] * o.SampleRate / 1000.0, int.MaxValue);
            _max = Math.Max(_max, _samples[i]);
        }
        if (_max <= 0) throw SharpFFException.InvalidArgument("Nothing to echo - missing delay samples.");
        bool dbl = o.SampleFormat == SampleFormat.DblP;
        _history = new float[o.Layout.Channels][];
        _historyDbl = new double[o.Layout.Channels][];
        for (int i = 0; i < _history.Length; i++) (_history[i], _historyDbl[i]) = (new float[dbl ? 0 : _max], new double[dbl ? _max : 0]);
    }

    private void Process(Frame src, Frame dst)
    {
        int index = 0;
        for (int c = 0; c < _history.Length; c++)
            index = src.SampleFormat switch
            {
                SampleFormat.S16P => Channel<SampleS16>(src.AudioData(c), dst.AudioData(c), _history[c], [], short.MinValue, short.MaxValue),
                SampleFormat.S32P => Channel<SampleS32>(src.AudioData(c), dst.AudioData(c), _history[c], [], int.MinValue, int.MaxValue),
                SampleFormat.FltP => Channel<SampleFlt>(src.AudioData(c), dst.AudioData(c), _history[c], [], -1, 1),
                _ => Channel<SampleDbl>(src.AudioData(c), dst.AudioData(c), [], _historyDbl[c], -1, 1),
            };
        _index = index;
    }

    /// <summary>Works on runs that end where any of the ring positions wraps.</summary>
    private int Channel<T>(ReadOnlySpan<byte> src, Span<byte> dst, float[] ring, double[] ringDbl, double min, double max) where T : struct, ISample
    {
        int index = _index, left = src.Length / T.Size, pos = 0, size = _max;
        Span<double> acc = stackalloc double[256];
        Span<double> input = stackalloc double[256];
        while (left > 0)
        {
            int n = Math.Min(Math.Min(left, 256), size - index);
            // an echo shorter than the run would read samples of the same run
            foreach (int s in _samples) n = Math.Min(n, Math.Min(size - Position(index, s), s == 0 ? int.MaxValue : s));
            var o = acc[..n];
            var x = input[..n];
            for (int i = 0; i < x.Length; i++) x[i] = T.Load(src.Slice((pos + i) * T.Size, T.Size));
            TensorPrimitives.Multiply(x, _inGain, o);
            for (int j = 0; j < _samples.Length; j++)
            {
                int ix = Position(index, _samples[j]);
                if (ring.Length > 0) Mix(o, ring.AsSpan(ix, n), _decay[j]);
                else Mix(o, ringDbl.AsSpan(ix, n), _decay[j]);
            }
            var d = dst.Slice(pos * T.Size, n * T.Size);
            for (int i = 0; i < o.Length; i++)
            {
                double v = o[i] * _outGain;
                T.Store(d.Slice(i * T.Size, T.Size), v > min ? v < max ? v : max : min);
            }
            if (ring.Length > 0) Narrow(x, ring.AsSpan(index, n));
            else x.CopyTo(ringDbl.AsSpan(index));
            index = index + n == size ? 0 : index + n;
            pos += n;
            left -= n;
        }
        return index;
    }

    private int Position(int index, int delay) => index - delay < 0 ? index - delay + _max : index - delay;

    private static void Narrow(ReadOnlySpan<double> s, Span<float> d)
    {
        for (; s.Length >= 8; s = s[8..], d = d[8..]) Vector256.Narrow(Vector256.Create(s), Vector256.Create(s[4..])).CopyTo(d);
        for (int i = 0; i < s.Length; i++) d[i] = (float)s[i];
    }

    private static void Mix(Span<double> o, ReadOnlySpan<double> h, double g)
    {
        var vg = Vector256.Create(g);
        for (; h.Length >= 4; h = h[4..], o = o[4..]) (Vector256.Create((ReadOnlySpan<double>)o) + Vector256.Create(h) * vg).CopyTo(o);
        for (int i = 0; i < h.Length; i++) o[i] += h[i] * g;
    }

    private static void Mix(Span<double> o, ReadOnlySpan<float> h, float g)
    {
        var vg = Vector256.Create(g);
        for (; h.Length >= 8; h = h[8..], o = o[8..])
        {
            var (lo, hi) = Vector256.Widen(Vector256.Create(h) * vg);
            (Vector256.Create((ReadOnlySpan<double>)o) + lo).CopyTo(o);
            (Vector256.Create((ReadOnlySpan<double>)o[4..]) + hi).CopyTo(o[4..]);
        }
        for (int i = 0; i < h.Length; i++) o[i] += h[i] * g;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var d = AudioUtil.Target(this, f, out bool same);
        Process(f, d);
        _nextPts = f.Pts == FFConst.NoPts ? FFConst.NoPts : f.Pts + MathUtil.RescaleQ(f.SampleCount, new(1, In.SampleRate), In.TimeBase);
        if (!same) Graph.Recycle(f);
        Send(0, d);
    }

    protected override void OnEof(int pad, long pts)
    {
        for (int left = _max; left > 0 && !Out.Closed;)
        {
            int n = Math.Min(left, 2048);
            left -= n;
            var f = NewAudio(Out, n);
            for (int c = 0; c < f.PlaneCount; c++) f.AudioData(c).Clear();
            Process(f, f);
            f.Pts = _nextPts;
            if (_nextPts != FFConst.NoPts) _nextPts += MathUtil.RescaleQ(n, new(1, Out.SampleRate), Out.TimeBase);
            Send(0, f);
        }
        SendEof(0, _nextPts);
    }
}

/// <summary>reverse and areverse: keeps all frames until the end.</summary>
public sealed class ReverseFilter : Filter
{
    private readonly List<Frame> _frames = [];
    private readonly List<(long Pts, long Duration)> _times = [];
    private readonly bool _audio;

    public ReverseFilter(MediaType type) => (InputTypes, OutputTypes, _audio) = ([type], [type], type == MediaType.Audio);

    protected override bool NeedsWritable => _audio;

    protected override void OnFrame(int pad, Frame f)
    {
        _frames.Add(f);
        _times.Add((f.Pts, f.Duration));
    }

    protected override void OnEof(int pad, long pts)
    {
        long samples = 0;
        for (int i = 0; i < _times.Count && !Out.Closed; i++)
        {
            var f = _frames[^1];
            _frames.RemoveAt(_frames.Count - 1);
            f.Duration = _times[i].Duration;
            f.Pts = _audio ? unchecked(_times[i].Pts - samples) : _times[i].Pts;
            if (_audio)
            {
                if (_frames.Count > 0) samples = unchecked(samples + _times[i + 1].Pts - _times[i].Pts - f.SampleCount);
                int unit = f.SampleFormat.BytesPerSample * (f.SampleFormat.IsPlanar ? 1 : f.ChannelLayout.Channels);
                for (int p = 0; p < f.PlaneCount; p++) Reverse(f.AudioData(p), unit);
            }
            Send(0, f);
        }
        base.OnEof(pad, pts);
    }

    private static void Reverse(Span<byte> d, int unit)
    {
        switch (unit)
        {
            case 1: d.Reverse(); return;
            case 2: Swap<ushort>(d); return;
            case 4: Swap<uint>(d); return;
            case 8: Swap<ulong>(d); return;
        }
        Span<byte> t = unit <= 256 ? stackalloc byte[unit] : new byte[unit];
        for (int i = 0, j = d.Length - unit; i < j; i += unit, j -= unit)
        {
            d.Slice(i, unit).CopyTo(t);
            d.Slice(j, unit).CopyTo(d.Slice(i, unit));
            t.CopyTo(d.Slice(j, unit));
        }
    }

    /// <summary>Reverses elements of 2, 4 or 8 bytes by swapping whole reversed vectors from both ends.</summary>
    private static void Swap<T>(Span<byte> d) where T : struct, System.Numerics.IBinaryInteger<T>
    {
        int size = Vector128<byte>.Count / Vector128<T>.Count;
        Span<byte> m = stackalloc byte[16];
        for (int i = 0; i < 16; i++) m[i] = (byte)((16 / size - 1 - i / size) * size + i % size);
        var mask = Vector128.Create((ReadOnlySpan<byte>)m);
        while (d.Length >= 32)
        {
            var a = Vector128.Create((ReadOnlySpan<byte>)d[..16]);
            var b = Vector128.Create((ReadOnlySpan<byte>)d[^16..]);
            Vector128.Shuffle(b, mask).CopyTo(d);
            Vector128.Shuffle(a, mask).CopyTo(d[^16..]);
            d = d[16..^16];
        }
        for (; d.Length >= 2 * size; d = d[size..^size])
        {
            T a = T.ReadLittleEndian(d[..size], true), b = T.ReadLittleEndian(d[^size..], true);
            b.WriteLittleEndian(d);
            a.WriteLittleEndian(d[^size..]);
        }
    }

    public override void Dispose()
    {
        foreach (var f in _frames) f.Dispose();
        _frames.Clear();
    }
}
