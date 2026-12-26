// Port of libavfilter/af_adynamicequalizer.c and adynamicequalizer_template.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>Math that differs between float and double in the C templates.</summary>
internal static class FMath<T> where T : struct, IBinaryFloatingPointIeee754<T>
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T C(double v) => T.CreateTruncating(v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double D(T v) => double.CreateTruncating(v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Exp2(T v) => typeof(T) == typeof(float) ? T.CreateTruncating(CMath.Exp2(float.CreateTruncating(v))) : T.CreateTruncating(CMath.Exp2(double.CreateTruncating(v)));
    public static T Log2(T v) => typeof(T) == typeof(float) ? T.CreateTruncating(MathF.Log2(float.CreateTruncating(v))) : T.CreateTruncating(Math.Log2(double.CreateTruncating(v)));
    public static T Exp10(T v) => typeof(T) == typeof(float) ? T.CreateTruncating(CMath.Exp10(float.CreateTruncating(v))) : T.CreateTruncating(CMath.Exp10(double.CreateTruncating(v)));
    /// <summary>-FLT_MAX or -DBL_MAX.</summary>
    public static readonly T Lowest = T.CreateTruncating(typeof(T) == typeof(float) ? float.MinValue : double.MinValue);
    /// <summary>av_clipf and av_clipd.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Clip(T v, T min, T max)
    {
        v = v > min ? v : min;
        return v > max ? max : v;
    }
    /// <summary>fmax and fmin: a NaN counts as missing.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Max(T a, T b) => a > b || T.IsNaN(b) ? a : b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Min(T a, T b) => a < b || T.IsNaN(b) ? a : b;
}

public sealed class DynamicEqualizerFilter : AudioFilter
{
    private Filter<float>? _f;
    private Filter<double>? _d;

    protected override bool InternalTimeline => true;

    protected internal override void QueryFormats()
    {
        switch (Options.I("precision"))
        {
            case 0: SetSampleFormats(SampleFormat.FltP, SampleFormat.DblP); break;
            case 1: SetSampleFormats(SampleFormat.FltP); break;
            default: SetSampleFormats(SampleFormat.DblP); break;
        }
    }

    protected internal override void ConfigureInput(Link l)
    {
        if (l.SampleFormat == SampleFormat.FltP) _f = new(l.Layout.Channels, l.SampleRate);
        else _d = new(l.Layout.Channels, l.SampleRate);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_f is { } a)
        {
            a.Run(Options, a.S.Load(f), In.SampleRate, Enabled);
            Send(f, a.S);
        }
        else
        {
            _d!.Run(Options, _d.S.Load(f), In.SampleRate, Enabled);
            Send(f, _d.S);
        }
    }

    [InlineArray(3)]
    private struct Three<T> { private T _v; }

    private sealed class Channel<T> where T : struct
    {
        public Three<T> Fa, Fm;
        public T D0, D1, F0, F1, T0, T1;
        public T LinGain, Detect, Threshold, NewThreshold, LogSum, Sum;
        public T[] Peaks = [], Queue = [];
        public int Position, Size, Front, Back, Detection;
        public bool Init;
    }

    private sealed class Filter<T>(int channels, int rate) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        private const int Disabled = 1, Off = 2, On = 3, Adaptive = 4;
        public readonly Samples<T> S = new();
        private readonly Channel<T>[] _cc = [.. Enumerable.Range(0, channels).Select(_ => new Channel<T> { Peaks = new T[rate], Queue = new T[rate] })];

        private static T Lin2Log(T v) => FMath<T>.C(20.0 * double.CreateTruncating(T.Log10(v)));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static T Svf(T v0, in Three<T> m, in Three<T> a, ref T b0, ref T b1)
        {
            T two = T.CreateTruncating(2), v3 = v0 - b1, v1 = a[0] * b0 + a[1] * v3, v2 = b1 + a[1] * b0 + a[2] * v3;
            b0 = two * v1 - b0;
            b1 = two * v2 - b1;
            return m[0] * v0 + m[1] * v1 + m[2] * v2;
        }

        private static Three<T> Make(T a, T b, T c)
        {
            Three<T> r = default;
            (r[0], r[1], r[2]) = (a, b, c);
            return r;
        }

        private static Three<T> Coefficients(T g, T k)
        {
            T a = T.One / (T.One + g * (g + k)), b = g * a;
            return Make(a, b, g * b);
        }

        /// <summary>queue_sample: sums over a window and a queue of its maxima.</summary>
        private static void Push(Channel<T> c, T x, int size)
        {
            var (ss, qq) = (c.Peaks, c.Queue);
            int front = c.Front, back = c.Back, pos = c.Position;
            T px = qq[pos];
            c.Sum += x;
            c.LogSum += FMath<T>.Log2(x);
            if (c.Size >= size)
            {
                c.Sum -= px;
                c.LogSum -= FMath<T>.Log2(px);
            }
            qq[pos] = x;
            if (++pos >= size) pos = 0;
            c.Position = pos;
            if (c.Size < size) c.Size++;
            int n = c.Size;
            bool empty = front == back && ss[front] == T.Zero;
            if (!empty && px == ss[front])
            {
                ss[front] = T.Zero;
                if (back != front && --front < 0) front = n - 1;
                empty = front == back;
            }
            if (!empty && x > ss[front])
                while (true)
                {
                    ss[front] = T.Zero;
                    if (back == front) { empty = true; break; }
                    if (--front < 0) front = n - 1;
                }
            while (!empty && x > ss[back])
            {
                ss[back] = T.Zero;
                if (back == front) { empty = true; break; }
                if (++back >= n) back = 0;
            }
            if (!empty && --back < 0) back = n - 1;
            ss[back] = x;
            (c.Front, c.Back) = (front, back);
        }

        private static double Coefficient(double x, double sr) => 1.0 - Math.Exp(-1.0 / (0.001 * x * sr));

        public void Run(FilterOptions o, Samples<T> s, int rate, bool enabled)
        {
            T one = T.One, zero = T.Zero, sr = T.CreateTruncating(rate), half = FMath<T>.C(double.CreateTruncating(sr) * 0.5);
            static T Min(double a, double b) => T.CreateTruncating(typeof(T) == typeof(float) ? FMath<float>.Min((float)a, (float)b) : FMath<double>.Min(a, b));
            double nyquist = rate * 0.5;
            T dfreq = Min(o.D("dfrequency"), nyquist), dg = T.Tan(FMath<T>.C(Math.PI * FMath<T>.D(dfreq) / rate)), k = one / FMath<T>.C(o.D("dqfactor"));
            var da = Coefficients(dg, k);
            var dm = o.I("dftype") switch { 0 => Make(zero, k, zero), 1 => Make(zero, zero, one), 2 => Make(zero, -k, -one), _ => Make(one, -k, -T.CreateTruncating(2)) };
            double thresholdLog = 20.0 * Log10(o.D("threshold"));
            double attack = Coefficient(o.D("attack"), FMath<T>.D(sr)), release = Coefficient(o.D("release"), FMath<T>.D(sr));
            T gattack = FMath<T>.C(attack * 0.25), grelease = FMath<T>.C(release * 0.25), dattack = FMath<T>.C(attack), drelease = FMath<T>.C(release);
            T makeup = FMath<T>.C(o.D("makeup")), ratio = FMath<T>.C(o.D("ratio")), range = FMath<T>.C(o.D("range"));
            int mode = o.I("mode"), detection = o.I("auto"), type = o.I("tftype");
            T power = mode is 0 or 1 ? -one : one, iq = one / FMath<T>.C(o.D("tqfactor"));
            T fg = T.Tan(FMath<T>.C(Math.PI * FMath<T>.D(Min(o.D("tfrequency"), nyquist)) / rate));
            for (int ch = 0; ch < s.Planes; ch++)
            {
                var c = _cc[ch];
                var x = s.Span(ch);
                Detect(c, x, detection, in dm, in da, FMath<T>.C(thresholdLog), rate);
                T threshold = c.Threshold, detect = c.Detect, gain = c.LinGain, f0 = c.F0, f1 = c.F1, d0 = c.D0, d1 = c.D1;
                var (fa, fm) = (c.Fa, c.Fm);
                bool init = c.Init;
                for (int n = 0; n < x.Length; n++)
                {
                    T v = x[n], newGain = one, listen = Svf(v, in dm, in da, ref d0, ref d1);
                    if (mode >= 0)
                    {
                        T a = T.Abs(listen), w = a > detect ? dattack : a <= detect ? drelease : zero;
                        detect = w * a + (one - w) * detect;
                        T ld = Lin2Log(detect);
                        bool above = (mode & 1) != 0;
                        if (above ? ld > threshold : ld < threshold)
                        {
                            T log = FMath<T>.Clip(makeup + (above ? ld - threshold : threshold - ld) * ratio, zero, range) * power;
                            newGain = FMath<T>.Exp10(FMath<T>.C(double.CreateTruncating(log) / 20.0));
                        }
                    }
                    T g = newGain > gain ? gattack : newGain <= gain ? grelease : zero;
                    newGain = g * newGain + (one - g) * gain;
                    if (gain != newGain || !init)
                    {
                        init = true;
                        gain = newGain;
                        switch (type)
                        {
                            case 0:
                                k = iq / gain;
                                fa = Coefficients(fg, k);
                                fm = Make(one, k * (gain * gain - one), zero);
                                break;
                            case 1:
                                fa = Coefficients(fg / T.Sqrt(gain), iq);
                                fm = Make(one, iq * (gain - one), gain * gain - one);
                                break;
                            default:
                                fa = Coefficients(fg * T.Sqrt(gain), iq);
                                fm = Make(gain * gain, iq * (one - gain) * gain, one - gain * gain);
                                break;
                        }
                    }
                    T r = Svf(v, in fm, in fa, ref f0, ref f1);
                    if (enabled) x[n] = mode < 0 ? listen : r;
                }
                (c.Fa, c.Fm, c.D0, c.D1, c.F0, c.F1, c.Detect, c.LinGain, c.Init) = (fa, fm, d0, d1, f0, f1, detect, gain, true);
            }
        }

        /// <summary>LIN2LOG on an option value: the float version narrows it first.</summary>
        private static double Log10(double v) => typeof(T) == typeof(float) ? MathF.Log10((float)v) : Math.Log10(v);

        private static void Detect(Channel<T> c, ReadOnlySpan<T> x, int detection, in Three<T> dm, in Three<T> da, T thresholdLog, int rate)
        {
            T eps = FMath<T>.C(typeof(T) == typeof(float) ? 1.0 / (1 << 23) : 1.0 / (1L << 53));
            switch (detection)
            {
                case On:
                    if (c.Detection != detection) c.NewThreshold = Lin2Log(eps);
                    T max = T.Zero;
                    foreach (T v in x) max = FMath<T>.Max(max, T.Abs(Svf(v, in dm, in da, ref c.T0, ref c.T1)));
                    c.NewThreshold = FMath<T>.Max(c.NewThreshold, Lin2Log(max));
                    break;
                case Adaptive:
                    foreach (T v in x) Push(c, FMath<T>.Max(T.Abs(Svf(v, in dm, in da, ref c.T0, ref c.T1)), eps), rate);
                    T size = T.CreateTruncating(c.Size);
                    if (Lin2Log(FMath<T>.Exp2(c.LogSum / size) / (c.Sum / size)) >= FMath<T>.C(-3.5)) c.Threshold = Lin2Log(c.Peaks[c.Front]);
                    else if (c.Detection == 0) c.Threshold = thresholdLog;
                    break;
                case Disabled:
                    c.Threshold = thresholdLog;
                    break;
                case Off:
                    if (c.Detection == On) c.Threshold = c.NewThreshold;
                    else if (c.Detection == 0) c.Threshold = thresholdLog;
                    break;
            }
            c.Detection = detection;
        }
    }
}
