// Port of libavfilter/af_silencedetect.c, af_silenceremove.c, silenceremove_template.c and af_volumedetect.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class VolumeDetectFilter : AudioFilter
{
    private readonly long[] _histogram = new long[0x10001];
    protected internal override bool MetadataOnly => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.S16, SampleFormat.S16P);

    protected override void OnFrame(int pad, Frame f)
    {
        var h = _histogram.AsSpan(0, 0x10000);
        for (int p = 0; p < f.PlaneCount; p++)
            for (var s = f.AudioData(p); s.Length >= 2; s = s[2..]) h[(ushort)(s[0] | s[1] << 8) ^ 0x8000]++;
        Send(0, f);
    }

    private static double LogDb(ulong v) => v == 0 ? 91 : -Math.Log10(v / (double)(0x8000 * 0x8000)) * 10;

    public override void Dispose()
    {
        var h = _histogram;
        ulong n = 0, shifted = 0, power = 0;
        foreach (long v in h) n += (ulong)v;
        Info($"n_samples: {n}");
        if (n == 0) return;
        int shift = BitOperations.Log2(n >> 33);
        for (int i = 0; i < 0x10000; i++)
        {
            ulong c = (ulong)h[i] >> shift;
            shifted += c;
            power += (ulong)((long)(i - 0x8000) * (i - 0x8000)) * c;
        }
        if (shifted == 0) return;
        power = (power + shifted / 2) / shifted;
        Info($"mean_volume: {CFormat.F(-LogDb(power), 1)} dB");
        int max = 0x8000;
        while (max > 0 && h[0x8000 + max] == 0 && h[0x8000 - max] == 0) max--;
        Info($"max_volume: {CFormat.F(-LogDb((ulong)((long)max * max)), 1)} dB");
        var db = new ulong[92];
        for (int i = 0; i < 0x10000; i++) db[(int)LogDb((ulong)((long)(i - 0x8000) * (i - 0x8000)))] += (ulong)h[i];
        int k = 0;
        while (k < db.Length && db[k] == 0) k++;
        for (ulong sum = 0; k < db.Length && sum < n / 1000; sum += db[k++]) Info($"histogram_{k}db: {db[k]}");
    }
}

public sealed class SilenceDetectFilter : AudioFilter
{
    private long[] _null = [], _start = [];
    private long _duration, _frameEnd;
    private double _noise;
    private bool _mono;
    protected internal override bool MetadataOnly => true;

    protected internal override void QueryFormats() =>
        SetSampleFormats(SampleFormat.Dbl, SampleFormat.DblP, SampleFormat.Flt, SampleFormat.FltP, SampleFormat.S32, SampleFormat.S32P, SampleFormat.S16, SampleFormat.S16P);

    protected internal override void ConfigureInput(Link l)
    {
        _duration = MathUtil.Rescale(Options.L("duration"), l.SampleRate, 1000000);
        _mono = Options.B("mono");
        _noise = Options.D("noise");
        var f = l.SampleFormat.ToPacked();
        if (f == SampleFormat.S32) _noise = (int)Math.Min(_noise * int.MaxValue, int.MaxValue);
        else if (f == SampleFormat.S16) _noise = (short)(int)Math.Min(_noise * short.MaxValue, int.MaxValue);
        else if (f == SampleFormat.Flt) _noise = (float)_noise;
        (_null, _start) = (new long[_mono ? l.Layout.Channels : 1], new long[_mono ? l.Layout.Channels : 1]);
        Array.Fill(_start, long.MinValue);
    }

    private void Meta(Frame f, int channel, string key, string value) => (f.Metadata ??= [])[_mono ? $"lavfi.{key}.{channel + 1}" : $"lavfi.{key}"] = value;

    protected override void OnFrame(int pad, Frame f)
    {
        _frameEnd = unchecked(f.Pts + MathUtil.RescaleQ(f.SampleCount, new(1, In.SampleRate), In.TimeBase));
        switch (f.SampleFormat.ToPacked())
        {
            case SampleFormat.S16: Run<SampleS16>(f); break;
            case SampleFormat.S32: Run<SampleS32>(f); break;
            case SampleFormat.Flt: Run<SampleFlt>(f); break;
            default: Run<SampleDbl>(f); break;
        }
        Send(0, f);
    }

    private void Run<T>(Frame f) where T : struct, ISample
    {
        int ch = In.Layout.Channels;
        long notify = _duration * (_mono ? 1 : ch);
        bool planar = f.SampleFormat.IsPlanar;
        double noise = _noise;
        for (int c0 = 0; c0 < 1; c0++)
        {
            ReadOnlySpan<byte> packed = planar ? default : f.AudioData(0);
            for (int i = 0; i < f.SampleCount; i++)
                for (int c = 0; c < ch; c++)
                {
                    double v = planar ? T.Load(f.AudioData(c)[(i * T.Size)..]) : T.Load(packed[((i * ch + c) * T.Size)..]);
                    bool silent = v < noise && v > -noise;
                    int k = _mono ? c : 0;
                    if (silent)
                    {
                        if (_start[k] == long.MinValue && ++_null[k] >= notify) Begin(f, k, i, notify);
                        continue;
                    }
                    if (_start[k] > long.MinValue) End(f, k, i);
                    _null[k] = 0;
                    _start[k] = long.MinValue;
                }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Begin(Frame f, int k, int i, long notify)
    {
        _start[k] = unchecked(f.Pts + MathUtil.RescaleQ(i + 1 - notify * _start.Length / In.Layout.Channels, new(1, In.SampleRate), In.TimeBase));
        string t = CFormat.Time(_start[k], In.TimeBase);
        Meta(f, k, "silence_start", t);
        Info((_mono ? $"channel: {k} | " : "") + $"silence_start: {t}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void End(Frame? f, int k, int i)
    {
        long end = f is null ? _frameEnd : unchecked(f.Pts + MathUtil.RescaleQ(i, new(1, In.SampleRate), In.TimeBase));
        string t = CFormat.Time(end, In.TimeBase), d = CFormat.Time(unchecked(end - _start[k]), In.TimeBase);
        if (f is not null)
        {
            Meta(f, k, "silence_end", t);
            Meta(f, k, "silence_duration", d);
        }
        Info((_mono ? $"channel: {k} | " : "") + $"silence_end: {t} | silence_duration: {d}");
    }

    public override void Dispose()
    {
        for (int k = 0; k < _start.Length; k++) if (_start[k] > long.MinValue) End(null, k, 0);
    }
}

public sealed class SilenceRemoveFilter : ActivateAudioFilter
{
    private Remover<float>? _f;
    private Remover<double>? _d;

    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.Flt, SampleFormat.Dbl);

    protected internal override void ConfigureOutput(Link o)
    {
        if (o.SampleFormat == SampleFormat.Flt) _f = new(Options, In);
        else _d = new(Options, In);
    }

    protected override bool Activate()
    {
        var f = TakeFrame(0);
        if (f is null) return ForwardStatus();
        if (_f is { } x) Run(x, f);
        else Run(_d!, f);
        return true;
    }

    private void Run<T>(Remover<T> r, Frame f) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        bool write = Options.I("timestamp") == 0;
        if (r.StartPeriods == 1 && r.StopPeriods == 0 && r.StartFound < 0)
        {
            if (write) f.Pts = r.Next;
            r.Next += f.SampleCount;
            Send(0, f);
            return;
        }
        if (r.StartPeriods == 0 && r.StopPeriods == 0) { Send(0, f); return; }
        if (r.Next == FFConst.NoPts) r.Next = f.Pts;
        int n = r.Run(f, Enabled);
        if (n > 0)
        {
            var o = NewAudio(Out, n);
            o.Pts = write ? r.Next : f.Pts;
            Samples<T>.Write(r.Output, 0, n * Out.Layout.Channels, o.AudioData(0));
            r.Next += n;
            Graph.Recycle(f);
            Send(0, o);
        }
        else Graph.Recycle(f);
    }

    private sealed class Detector<T>(int channels, int window, int cache, int queue) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        public readonly T[] Window = new T[window * channels], Queue = new T[queue * channels], Cache = new T[channels * cache];
        public readonly int[] Front = new int[channels], Back = new int[channels];
        public readonly int WindowLength = window, QueueLength = queue, CacheSize = cache;
        public int WindowPos, WindowSize, QueuePos, Samples, Silence;
    }

    private sealed class Remover<T> where T : struct, IBinaryFloatingPointIeee754<T>
    {
        public readonly int StartPeriods, StopPeriods;
        public int StartFound, StopFound;
        public long Next = FFConst.NoPts;
        public T[] Output = [];
        private readonly Samples<T> _in = new();
        private readonly bool _restart;
        private readonly FilterOptions _o;
        private readonly int _detection, _channels, _startDuration, _stopDuration, _startSilence, _stopSilence;
        private readonly Detector<T> _start, _stop;
        private bool _found;

        public Remover(FilterOptions o, Link l)
        {
            _o = o;
            (StartPeriods, StopPeriods, _detection, _channels) = (o.I("start_periods"), Math.Abs(o.I("stop_periods")), o.I("detection"), l.Layout.Channels);
            _restart = o.I("stop_periods") < 0;
            long Samples(string name) => MathUtil.Rescale(o.L(name), l.SampleRate, 1000000);
            long window = Math.Max(1, Samples("window"));
            (_startDuration, _stopDuration, _startSilence, _stopSilence) = ((int)Samples("start_duration"), (int)Samples("stop_duration"), (int)Samples("start_silence"), (int)Samples("stop_silence"));
            if (Math.Max(window, Math.Max((long)_startSilence, _stopSilence)) * _channels > 1 << 27 || _startSilence < 0 || _stopSilence < 0) throw SharpFFException.InvalidArgument("silenceremove: too long window or silence");
            int cache = _detection switch { 0 or 1 => 1, 5 => 2, _ => (int)window };
            _start = new(_channels, (int)window, cache, _startSilence + 1);
            _stop = new(_channels, (int)window, cache, _stopSilence + 1);
        }

        public int Run(Frame f, bool enabled)
        {
            int n = f.SampleCount, ch = _channels;
            _in.Load(f);
            int need = checked((n + _startSilence + _stopSilence + 1) * ch);
            if (Output.Length < need) Output = new T[need];
            ReadOnlySpan<T> src = _in.Span(0);
            int count = 0;
            if (StartPeriods > 0 && (StopPeriods == 0 || StartFound >= 0))
            {
                T threshold = FMath<T>.C(_o.D("start_threshold"));
                bool all = _o.I("start_mode") != 0;
                for (int i = 0; i < n; i++) count = Start(src.Slice(i * ch, ch), count, threshold, all, enabled);
                n = count;
                src = Output;
            }
            if (StopPeriods > 0)
            {
                T threshold = FMath<T>.C(_o.D("stop_threshold"));
                bool all = _o.I("stop_mode") != 0;
                count = 0;
                for (int i = 0; i < n; i++) count = Stop(src.Slice(i * ch, ch), count, threshold, all, enabled);
            }
            return count;
        }

        /// <summary>queue_sample and the detection; true when the channels are above the threshold (<paramref name="below"/>: at or below it).</summary>
        private bool Detect(Detector<T> d, ReadOnlySpan<T> src, T threshold, bool all, bool below, bool compute, out int pos)
        {
            int ch = _channels, wpos = d.WindowPos * ch;
            pos = d.QueuePos * ch;
            src.CopyTo(d.Queue.AsSpan(pos));
            if (++d.QueuePos >= d.QueueLength) d.QueuePos = 0;
            if (d.WindowSize < d.WindowLength) d.WindowSize++;
            if (++d.WindowPos >= d.WindowLength) d.WindowPos = 0;
            if (!compute) return false;
            int size = _detection is 2 or 3 or 4 ? d.WindowLength : d.WindowSize;
            bool r = all;
            for (int c = 0; c < ch; c++)
            {
                T v = Compute(d.Cache.AsSpan(c * d.CacheSize, d.CacheSize), src[c], d.Window[wpos + c], size, ref d.Front[c], ref d.Back[c]);
                d.Window[wpos + c] = src[c];
                bool hit = below ? v <= threshold : v > threshold;
                r = all ? r & hit : r | hit;
            }
            return r;
        }

        private int Start(ReadOnlySpan<T> src, int count, T threshold, bool all, bool enabled)
        {
            var s = _start;
            int ch = _channels;
            // the queue holds the sample from here on, so the output may be the input
            bool hit = Detect(s, src, threshold, all, false, StartFound >= 0, out int pos);
            if (StartFound >= 0)
            {
                if (_startSilence > 0) s.Silence = Math.Min(s.Silence + 1, _startSilence);
                if (hit) s.Samples++;
                if (s.Samples > _startDuration)
                {
                    if (++StartFound >= StartPeriods)
                    {
                        if (enabled)
                        {
                            int from = s.QueuePos;
                            for (int k = s.Silence - 1; k >= 0; k--)
                            {
                                s.Queue.AsSpan(from * ch, ch).CopyTo(Output.AsSpan((count + k) * ch));
                                if (--from < 0) from = s.QueueLength - 1;
                            }
                            count += Math.Max(s.Silence, 0);
                        }
                        s.Silence = 0;
                        StartFound = -1;
                    }
                    s.Samples = 0;
                }
            }
            if (StartFound < 0 || !enabled) s.Queue.AsSpan(pos, ch).CopyTo(Output.AsSpan(count++ * ch));
            return count;
        }

        private int Stop(ReadOnlySpan<T> src, int count, T threshold, bool all, bool enabled)
        {
            var s = _stop;
            int ch = _channels;
            bool hit = Detect(s, src, threshold, all, true, true, out int pos);
            _found |= !hit;
            if (_restart && !hit) StopFound = 0;
            if (StopFound >= 0 || !enabled)
            {
                if (_found) s.Samples = hit ? s.Samples + 1 : 0;
            }
            else if (s.Silence > 0)
            {
                s.Queue.AsSpan(pos, ch).CopyTo(Output.AsSpan(count++ * ch));
                s.Silence--;
            }
            if (s.Samples > _stopDuration)
            {
                if (++StopFound >= StopPeriods)
                {
                    StopFound = -1;
                    s.Silence = _stopSilence;
                }
                s.Samples = 0;
            }
            if (StopFound >= 0 || !enabled) s.Queue.AsSpan(pos, ch).CopyTo(Output.AsSpan(count++ * ch));
            return count;
        }

        private T Compute(Span<T> ss, T x, T px, int n, ref int front, ref int back)
        {
            T size = T.CreateTruncating(n);
            switch (_detection)
            {
                case 0:
                    ss[0] += T.Abs(x);
                    ss[0] -= T.Abs(px);
                    return (ss[0] = FMath<T>.Max(ss[0], T.Zero)) / size;
                case 1:
                    ss[0] += x * x;
                    ss[0] -= px * px;
                    return T.Sqrt((ss[0] = FMath<T>.Max(ss[0], T.Zero)) / size);
                case 5:
                    ss[0] += x;
                    ss[0] -= px;
                    ss[1] += x * x;
                    ss[1] -= px * px;
                    ss[1] = FMath<T>.Max(ss[1], T.Zero);
                    return T.Sqrt(FMath<T>.Max(ss[1] - ss[0] * ss[0] / size, T.Zero) / size);
                case 2:
                    x = T.Abs(x);
                    Peaks(ss, T.Zero, false, x, T.Abs(px), n, ref front, ref back);
                    return ss[front];
                case 3:
                    x = T.Abs(x);
                    Peaks(ss, -T.One, true, x, T.Abs(px), n, ref front, ref back);
                    int i = back <= front ? back + (front - back + 1) / 2 : back + (n + front - back + 1) / 2;
                    return ss[i >= n ? i - n : i];
                default:
                    Peaks(ss, FMath<T>.Lowest, false, x, px, n, ref front, ref back);
                    return T.Abs(x) + T.Abs(ss[front] - x);
            }
        }

        /// <summary>A descending queue of the maxima of the window.</summary>
        private static void Peaks(Span<T> ss, T nothing, bool strict, T x, T px, int n, ref int f, ref int b)
        {
            int front = f, back = b;
            bool empty = front == back && ss[front] == nothing;
            if (!empty && px == ss[front])
            {
                ss[front] = nothing;
                if (back != front && --front < 0) front = n - 1;
                empty = front == back;
            }
            if (!empty && (strict ? x > ss[front] : x >= ss[front]))
                while (true)
                {
                    ss[front] = nothing;
                    if (back == front) { empty = true; break; }
                    if (--front < 0) front = n - 1;
                }
            while (!empty && (strict ? x > ss[back] : x >= ss[back]))
            {
                ss[back] = nothing;
                if (back == front) { empty = true; break; }
                if (++back >= n) back = 0;
            }
            if (!empty && --back < 0) back = n - 1;
            ss[back] = x;
            (f, b) = (front, back);
        }
    }
}
