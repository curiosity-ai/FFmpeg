// Port of libavfilter/af_dialoguenhance.c, dialoguenhance_template.c, af_adrc.c, af_apsyclip.c, af_aspectralstats.c and af_afftfilt.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Numerics.Tensors;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Filter;

/// <summary>A filter that works on blocks of <see cref="Hop"/> samples; the last one may be shorter.</summary>
public abstract class BlockFilter : ActivateAudioFilter
{
    protected int Hop;

    protected abstract void Block(Frame f);

    protected override bool Activate()
    {
        if (TakeSamples(0, Hop) is { } f)
        {
            Block(f);
            return true;
        }
        ForwardStatus();
        return false;
    }

    /// <summary>Moves <paramref name="window"/> on by a hop and appends the samples of the frame.</summary>
    private protected void Append(float[] window, Frame f, int channel)
    {
        window.AsSpan(Hop).CopyTo(window);
        int offset = window.Length - Hop, n = Math.Min(f.SampleCount, Hop);
        Samples<float>.Read(f.AudioData(channel), window, offset, n);
        window.AsSpan(offset + n).Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected static float Hypot(float x, float y) => (float)Math.Sqrt((double)x * x + (double)y * y);

    private protected static float[][] Buffers(int channels, int length)
    {
        var r = new float[channels][];
        for (int i = 0; i < r.Length; i++) r[i] = new float[length];
        return r;
    }

    /// <summary>The periodic Hann window of adrc and apsyclip.</summary>
    private protected static float[] Hann(int n)
    {
        var r = new float[n];
        for (int i = 0; i < n; i++) r[i] = 0.5f * (1f - MathF.Cos((float)(2f * Math.PI * i / n)));
        return r;
    }

    private protected static int FftSize(int rate, int min) => rate > 100000 ? min * 4 : rate > 50000 ? min * 2 : min;
}

public sealed class DialogueEnhanceFilter : BlockFilter
{
    private int _size;
    private object? _state;

    protected override bool InternalTimeline => true;

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.FltP, SampleFormat.DblP);
        In.In.Layouts = ValueSet<ChannelLayout>.Of(ChannelLayout.Stereo);
        Out.Out.Layouts = ValueSet<ChannelLayout>.Of(ChannelLayout.FromMask(0x7));
    }

    protected internal override void ConfigureOutput(Link link)
    {
        _size = FftSize(In.SampleRate, 2048);
        Hop = _size / 4;
        _state = In.SampleFormat == SampleFormat.FltP ? new State<float>(_size) : new State<double>(_size);
    }

    protected override void Block(Frame f)
    {
        var o = NewAudio(Out, f.SampleCount);
        (o.Pts, o.Duration, o.Metadata) = (f.Pts, f.Duration, f.Metadata);
        if (_state is State<float> s) s.Process(f, o, this);
        else ((State<double>)_state!).Process(f, o, this);
        Graph.Recycle(f);
        Send(0, o);
    }

    private sealed class State<T> where T : struct, IBinaryFloatingPointIeee754<T>
    {
        private readonly int _n, _bins;
        private readonly ExactRdft<T> _fft, _ifft;
        private readonly T[] _window, _windowed, _centre, _prevCentre, _out;
        private readonly T[][] _in, _freq, _prev;
        private T _vad;

        public State(int n)
        {
            (_n, _bins) = (n, n / 2 + 1);
            (_fft, _ifft) = (new(n, false), new(n, true, typeof(T) == typeof(float) ? 1f / (n * 1.5f) : 1.0 / (n * 1.5f)));
            (_window, _windowed, _centre, _prevCentre, _out) = (new T[n], new T[n], new T[n + 2], new T[n + 2], new T[n]);
            (_in, _freq, _prev) = ([new T[n], new T[n]], [new T[n + 2], new T[n + 2]], [new T[n + 2], new T[n + 2]]);
            for (int i = 0; i < n; i++) _window[i] = T.Sin(FMath<T>.C(Math.PI * i / (n - 1)));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static T Abs(T x, T y) => typeof(T) == typeof(float) ? T.CreateTruncating(Hypot(float.CreateTruncating(x), float.CreateTruncating(y)))
            : T.CreateTruncating(CMath.Hypot(double.CreateTruncating(x), double.CreateTruncating(y)));

        // methods of their own: in Process the compiler gives up inlining the operators

        private static void Analyse(ReadOnlySpan<T> l, ReadOnlySpan<T> r, Span<T> m, ReadOnlySpan<T> lp, ReadOnlySpan<T> rp, ReadOnlySpan<T> mp, T eps, ref T centre, ref T sides)
        {
            T half = FMath<T>.C(0.5), fc = T.Zero, flr = T.Zero;
            r = r[..l.Length];
            m = m[..l.Length];
            lp = lp[..l.Length];
            rp = rp[..l.Length];
            mp = mp[..l.Length];
            for (int i = 0; i < l.Length - 1; i += 2)
            {
                T lre = l[i], lim = l[i + 1], rre = r[i], rim = r[i + 1], dr = lre - rre, di = lim - rim, sr = lre + rre, si = lim + rim;
                T a = half * (T.One - T.Sqrt((dr * dr + di * di) / (sr * sr + si * si + eps)));
                m[i] = a * sr;
                m[i + 1] = a * si;
                T d = Abs(m[i], m[i + 1]) - Abs(mp[i], mp[i + 1]);
                fc += d * d;
                d = Abs(dr, di) - Abs(lp[i] - rp[i], lp[i + 1] - rp[i + 1]);
                flr += d * d;
            }
            (centre, sides) = (fc, flr);
        }

        private static void Amplify(ReadOnlySpan<T> l, ReadOnlySpan<T> r, Span<T> m, T original, T vad, T enhance, T eps)
        {
            r = r[..l.Length];
            m = m[..l.Length];
            for (int i = 0; i < l.Length - 1; i += 2)
            {
                T re = m[i], im = m[i + 1], dr = l[i] - r[i], di = l[i + 1] - r[i + 1], cp = re * re + im * im, lrp = dr * dr + di * di;
                T g = original + vad * (cp / (cp + lrp + eps)) * enhance;
                m[i] = re * g;
                m[i + 1] = im * g;
            }
        }

        public void Process(Frame f, Frame o, DialogueEnhanceFilter filter)
        {
            int overlap = _n / 4, offset = _n - overlap, count = Math.Min(f.SampleCount, overlap), bins = _bins;
            for (int c = 0; c < 2; c++)
            {
                _in[c].AsSpan(overlap).CopyTo(_in[c]);
                Samples<T>.Read(f.AudioData(c), _in[c], offset, count);
                TensorPrimitives.Multiply(_in[c], _window, _windowed);
                _fft.Transform(_windowed, _freq[c]);
            }
            _out.AsSpan(overlap).CopyTo(_out);
            _out.AsSpan(offset).Clear();

            Span<T> l = _freq[0].AsSpan(0, 2 * bins), r = _freq[1].AsSpan(0, 2 * bins), m = _centre.AsSpan(0, 2 * bins), lp = _prev[0].AsSpan(0, 2 * bins), rp = _prev[1].AsSpan(0, 2 * bins), mp = _prevCentre.AsSpan(0, 2 * bins);
            T half = FMath<T>.C(0.5), eps = FMath<T>.C(typeof(T) == typeof(float) ? 1.1920928955078125e-7 : 2.2204460492503131e-16), fc = T.Zero, flr = T.Zero;
            Analyse(l, r, m, lp, rp, mp, eps, ref fc, ref flr);
            T vad = FMath<T>.Clip(FMath<T>.C(filter.Options.D("voice")) * (fc / (fc + flr) - half), T.Zero, T.One);
            vad = FMath<T>.C(FMath<T>.D(vad) * 0.1 + 0.9 * FMath<T>.D(_vad));
            _vad = vad;
            // C leaves out the last bin
            m[.._n].CopyTo(mp);
            l[.._n].CopyTo(lp);
            r[.._n].CopyTo(rp);

            T original = FMath<T>.C(filter.Options.D("original")), enhance = FMath<T>.C(filter.Options.D("enhance"));
            Amplify(l, r, m, original, vad, enhance, eps);
            _ifft.Transform(_centre, _windowed);
            TensorPrimitives.Multiply(_windowed, _window, _windowed);
            TensorPrimitives.Add(_out, _windowed, _out);
            int k = o.SampleCount;
            Samples<T>.Write(_in[0], 0, k, o.AudioData(0));
            Samples<T>.Write(_in[1], 0, k, o.AudioData(1));
            if (filter.Enabled) Samples<T>.Write(_out, 0, k, o.AudioData(2));
            else o.AudioData(2)[..(k * filter.Out.SampleFormat.BytesPerSample)].Clear();
        }
    }
}

public sealed class AdrcFilter : BlockFilter
{
    private int _size;
    private float _fx;
    private float[] _window = [], _time = [], _freq = [], _energy = [], _gain = [];
    private float[][] _in = [], _out = [], _envelope = [];
    private ExactRdft<float>? _fft, _ifft;
    private Expr? _expr;
    private readonly double[] _vars = new double[7];
    private long _samples;
    private ChannelChoice _choice;

    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP);

    protected override void OnOptionsChanged()
    {
        _expr = Expr.Parse(Options.Str("transfer"), ["ch", "sn", "nb_channels", "t", "sr", "p", "f"]);
        _choice.Reset();
    }

    protected internal override void ConfigureInput(Link link)
    {
        int n = _size = FftSize(link.SampleRate, 256), c = link.Layout.Channels;
        _fx = link.SampleRate * 0.5f / (n / 2 + 1);
        Hop = n / 4;
        _window = Hann(n);
        (_in, _out, _envelope) = (Buffers(c, n), Buffers(c, n), Buffers(c, n / 2 + 1));
        (_time, _freq, _energy, _gain) = (new float[n], new float[n + 2], new float[n / 2 + 1], new float[n / 2 + 1]);
        (_fft, _ifft) = (new(n, false, 1f / n), new(n, true));
        (_vars[4], _vars[2]) = (link.SampleRate, c);
        OnOptionsChanged();
    }

    protected override void Block(Frame f)
    {
        float attack = MathF.Exp((float)(-1f / (Options.D("attack") * In.SampleRate / 1000f))), release = MathF.Exp((float)(-1f / (Options.D("release") * In.SampleRate / 1000f)));
        _vars[1] = _samples;
        _vars[3] = _samples * 1.0 / Out.SampleRate;
        var bypass = _choice.Bypass(In.Layout, Options.Str("channels"));
        var o = AudioUtil.Target(this, f, out bool same);
        for (int c = 0; c < _in.Length; c++) Feed(c, f, o, bypass[c], attack, release);
        if (!same) Graph.Recycle(f);
        _samples += o.SampleCount;
        Send(0, o);
    }

    private void Feed(int c, Frame f, Frame o, bool bypass, float attack, float release)
    {
        Append(_in[c], f, c);
        var acc = _out[c];
        acc.AsSpan(Hop).CopyTo(acc);
        acc.AsSpan(_size - Hop).Clear();
        TensorPrimitives.Multiply(_in[c], _window, _time);
        _fft!.Transform(_time, _freq);
        for (int i = 0; i < _energy.Length; i++)
        {
            float e = 10f * MathF.Log10(_freq[2 * i] * _freq[2 * i] + _freq[2 * i + 1] * _freq[2 * i + 1]);
            _energy[i] = float.IsNormal(e) ? e : -351f;
        }
        if (bypass) _energy.CopyTo(_gain, 0);
        else
        {
            _vars[0] = c;
            for (int i = 0; i < _gain.Length; i++)
            {
                _vars[5] = _energy[i];
                _vars[6] = i * _fx;
                _gain[i] = (float)_expr!.Eval(_vars);
            }
        }
        var env = _envelope[c];
        for (int i = 0; i < env.Length; i++)
        {
            float b = _gain[i] - _energy[i], v = env[i];
            v = b > v ? attack * v + (1f - attack) * b : b <= v ? release * v + (1f - release) * b : 0f;
            env[i] = v;
            v = MathF.Sqrt(CMath.Exp10(v / 10f));
            _freq[2 * i] *= v;
            _freq[2 * i + 1] *= v;
        }
        _ifft!.Transform(_freq, _time);
        TensorPrimitives.Multiply(_time, _window, _time);
        TensorPrimitives.Add(acc, _time, acc);
        if (!Enabled)
        {
            Samples<float>.Write(_in[c], 0, o.SampleCount, o.AudioData(c));
            return;
        }
        TensorPrimitives.Divide(acc.AsSpan(0, Hop), 1.5f, _time);
        Samples<float>.Write(_time, 0, o.SampleCount, o.AudioData(c));
    }
}

public sealed class PsyClipFilter : BlockFilter
{
    private static ReadOnlySpan<int> MarginPoints => [0, 14, 125, 14, 250, 16, 500, 18, 1000, 20, 2000, 20, 4000, 20, 8000, 17, 16000, 14, 20000, -10];

    private int _size, _psyBins;
    private int[] _spreadIndex = [];
    private (int Start, int End)[] _spreadRange = [];
    private float[] _window = [], _inverseWindow = [], _spread = [], _margin = [], _time = [], _delta = [], _cplx = [], _freq = [], _mask = [], _limit = [], _magnitudes = [];
    private float[][] _in = [], _out = [];
    private ExactFft<float>? _fft, _ifft;
    private double _levelIn, _clip, _adaptive;
    private float _levelOut;
    private bool _auto, _diff;
    private int _iterations;

    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP);

    protected override void OnOptionsChanged()
    {
        (_levelIn, _levelOut, _clip, _adaptive, _auto, _diff, _iterations) = (Options.D("level_in"), (float)Options.D("level_out"),
            Options.D("clip"), Options.D("adaptive"), Options.B("level"), Options.B("diff"), Options.I("iterations"));
        SetLimit();
    }

    protected internal override void ConfigureInput(Link link)
    {
        OnOptionsChanged();
        int rate = link.SampleRate, n = _size = FftSize(rate, 256), c = link.Layout.Channels;
        Hop = n / 4;
        _psyBins = n / (rate <= 50000 ? 2 : rate <= 100000 ? 4 : 8);
        _window = Hann(n);
        _inverseWindow = new float[n];
        for (int i = 0; i < n; i++) _inverseWindow[i] = _window[i] > 0.1f ? 1f / _window[i] : 0f;
        (_in, _out, _time, _delta, _cplx, _freq, _mask) = (Buffers(c, n), Buffers(c, n), new float[n], new float[n], new float[2 * n], new float[2 * n], new float[n / 2 + 1]);
        (_fft, _ifft) = (new(n), new(n, true));
        _magnitudes = new float[n / 2 + 1];
        SetLimit();
        SetMargin(rate);
        SetSpread();
    }

    private void SetLimit()
    {
        _limit = new float[_window.Length];
        for (int i = 0; i < _limit.Length; i++) _limit[i] = (float)(_clip * _window[i]);
    }

    private void SetMargin(int rate)
    {
        var p = MarginPoints;
        _margin = new float[_size / 2 + 1];
        int j = 0;
        for (int i = 0; i < p.Length - 2; i += 2)
            for (; j < _margin.Length && j * rate / _size < p[i + 2]; j++) _margin[j] = p[i + 1] + (j * rate / _size - p[i]) * (p[i + 3] - p[i + 1]) / (p[i + 2] - p[i]);
        for (; j < _margin.Length; j++) _margin[j] = p[^1];
        for (j = 0; j < _margin.Length; j++) _margin[j] = MathF.Pow(10f, _margin[j] / 20f);
    }

    private void SetSpread()
    {
        int bins = _psyBins, rows = BitOperations.Log2((uint)bins) * 2;
        (_spread, _spreadRange, _spreadIndex) = (new float[rows * bins], new (int, int)[rows], new int[bins]);
        for (int row = 0, bin = 0, step = 1; bin < bins; row++)
        {
            float sum = 0;
            int start = bin * 3 / 4, end = Math.Min(bins, ((bin + 1) * 4 + 2) / 3);
            var d = _spread.AsSpan(row * bins, bins).Slice(bins / 2 + start - bin, end - start);
            for (int j = start; j < end; j++) sum += d[j - start] = MathF.Exp(-MathF.Abs(MathF.Log((j + 0.5f) / (bin + 0.5f))) * (j >= bin ? 40f : 80f));
            foreach (ref float v in d) v /= sum;
            _spreadRange[row] = (start - bin, end - bin);
            if (bin > 1 && BitOperations.IsPow2(bin)) step = bin / 2;
            int next = bin + (bin <= 1 ? 1 : step);
            for (; bin < next; bin++) _spreadIndex[bin] = row;
        }
    }

    protected override void Block(Frame f)
    {
        var o = AudioUtil.Target(this, f, out bool same);
        for (int c = 0; c < _in.Length; c++) Feed(c, f, o);
        if (!same) Graph.Recycle(f);
        Send(0, o);
    }

    private void Forward(float[] real)
    {
        SpectrumMath.FromReal(real, _cplx);
        _fft!.Transform(_cplx, _freq);
    }

    private void Mask()
    {
        int half = _size / 2, bins = _psyBins;
        Array.Clear(_mask);
        var magnitudes = _magnitudes;
        SpectrumMath.Magnitudes(_freq, magnitudes);
        for (int i = 0; i <= half; i++)
        {
            float m = i == 0 || i == half ? MathF.Abs(_freq[2 * i]) : magnitudes[i] * 2;
            if (i >= bins)
            {
                _mask[i] = m;
                continue;
            }
            int row = _spreadIndex[i], start = Math.Max(0, i + _spreadRange[row].Start), end = Math.Min(bins, i + _spreadRange[row].End);
            Dsp<float>.AddScaled(_mask.AsSpan(start, end - start), _spread.AsSpan(row * bins + bins / 2 + start - i, end - start), m);
        }
        TensorPrimitives.Divide(_mask, _margin, _mask);
    }

    /// <summary>The highest level without the window.</summary>
    private float Peak(ReadOnlySpan<float> a)
    {
        float r = 0;
        ReadOnlySpan<float> w = _inverseWindow.AsSpan(0, a.Length);
        int i = 0;
        if (a.Length >= 32)
        {
            Vector256<float> m0 = default, m1 = default, m2 = default, m3 = default;
            for (; i <= a.Length - 32; i += 32)
            {
                ReadOnlySpan<float> p = a.Slice(i, 32), q = w.Slice(i, 32);
                m0 = Max(m0, Vector256.Create(p) * Vector256.Create(q));
                m1 = Max(m1, Vector256.Create(p[8..]) * Vector256.Create(q[8..]));
                m2 = Max(m2, Vector256.Create(p[16..]) * Vector256.Create(q[16..]));
                m3 = Max(m3, Vector256.Create(p[24..]) * Vector256.Create(q[24..]));
            }
            m0 = Max(Max(m0, m1), Max(m2, m3));
            for (int k = 0; k < 8; k++) r = CMath.FFMax(r, m0[k]);
        }
        for (; i < a.Length; i++) r = CMath.FFMax(r, MathF.Abs(a[i] * w[i]));
        return r;

        static Vector256<float> Max(Vector256<float> m, Vector256<float> v)
        {
            v = Vector256.Abs(v);
            return Vector256.ConditionalSelect(Vector256.GreaterThan(m, v), m, v);
        }
    }

    private void ClipToWindow(float boost)
    {
        Span<float> d = _delta, w = _limit.AsSpan(0, d.Length), t = _time.AsSpan(0, d.Length);
        int i = 0;
        for (; i <= d.Length - 8; i += 8)
        {
            Vector256<float> limit = Vector256.Create<float>(w.Slice(i, 8)), x = Vector256.Create<float>(d.Slice(i, 8)), v = Vector256.Create<float>(t.Slice(i, 8)) + x;
            Vector256<float> above = Vector256.GreaterThan(v, limit), below = Vector256.AndNot(Vector256.LessThan(v, -limit), above);
            if ((above | below) == default) continue;
            var y = x + (Vector256.ConditionalSelect(above, limit, -limit) - v) * boost;
            Vector256.ConditionalSelect(above | below, y, x).CopyTo(d.Slice(i, 8));
        }
        for (; i < d.Length; i++)
        {
            float limit = w[i], v = t[i] + d[i];
            if (v > limit) d[i] += (limit - v) * boost;
            else if (v < -limit) d[i] += (-limit - v) * boost;
        }
    }

    private void LimitSpectrum()
    {
        var s = _freq;
        int n = _size;
        float level = MathF.Abs(s[0]) / _mask[0];
        if (level > 1f) s[0] /= level;
        int i = 1;
        if (Avx2.IsSupported)
        {
            ReadOnlySpan<float> mask = _mask;
            var twice = Vector256.Create(0, 0, 1, 1, 2, 2, 3, 3);
            for (; i <= n / 2 - 4; i += 4)
            {
                Span<float> p = s.AsSpan(2 * i, 8), q = s.AsSpan(2 * n - 2 * i - 6, 8);
                var v = Vector256.Create<float>(p);
                var l = SpectrumMath.Hypot(v) * 2 / Vector128.Create(mask.Slice(i, 4));
                var high = Vector128.GreaterThan(l, Vector128<float>.One);
                if (high == default) continue;
                l = Vector128.ConditionalSelect(high, l, Vector128<float>.One);
                (v / Vector256.Shuffle(l.ToVector256(), twice)).CopyTo(p);
                (Vector256.Create<float>(q) / Vector256.Shuffle(l.ToVector256(), Vector256.Create(3, 3, 2, 2, 1, 1, 0, 0))).CopyTo(q);
            }
        }
        for (; i < n / 2; i++)
        {
            level = Hypot(s[2 * i], s[2 * i + 1]) * 2 / _mask[i];
            if (!(level > 1f)) continue;
            s[2 * i] /= level;
            s[2 * i + 1] /= level;
            s[2 * n - 2 * i] /= level;
            s[2 * n - 2 * i + 1] /= level;
        }
        level = MathF.Abs(s[n]) / _mask[n / 2];
        if (level > 1f) s[n] /= level;
    }

    private void Feed(int c, Frame f, Frame o)
    {
        int n = _size, count = Math.Min(f.SampleCount, Hop);
        float[] input = _in[c], acc = _out[c];
        float clipInverse = (float)(1f / _clip);
        input.AsSpan(Hop).CopyTo(input);
        Samples<float>.Read(f.AudioData(c), input, n - Hop, count);
        foreach (ref float v in input.AsSpan(n - Hop, count)) v = (float)(v * _levelIn);
        input.AsSpan(n - Hop + count).Clear();
        acc.AsSpan(Hop).CopyTo(acc);
        acc.AsSpan(n - Hop).Clear();
        TensorPrimitives.Multiply(input, _window, _time);
        Forward(_time);
        Mask();
        float original = Peak(_time) * clipInverse, peak = original;
        Array.Clear(_delta);
        for (int i = 0; i < _iterations; i++)
        {
            float shift = 1.122f, boost = i >= _iterations - _iterations / 3 && peak < 2f ? 2f : 1f;
            ClipToWindow(boost);
            Forward(_delta);
            LimitSpectrum();
            _ifft!.Transform(_freq, _cplx);
            SpectrumMath.Real(_cplx, _delta, 1f / n); // n is a power of two
            TensorPrimitives.Add(_time, _delta, _cplx);
            peak = Peak(_cplx.AsSpan(0, n)) * clipInverse;
            if (original > 1f && peak > 1f)
            {
                float achieved = original - peak;
                shift = i + 1 < _iterations - _iterations / 3 && achieved > 0 ? CMath.FFMax(shift, CMath.FFMin((original - 1f) / achieved, peak)) : CMath.FFMax(shift, peak);
            }
            shift = (float)(1f + (shift - 1f) * _adaptive);
            TensorPrimitives.Multiply(_mask, shift, _mask);
        }
        TensorPrimitives.Multiply(_delta, _window, _delta);
        TensorPrimitives.Add(acc, _delta, acc);
        if (!Enabled)
        {
            Samples<float>.Write(input, 0, o.SampleCount, o.AudioData(c));
            return;
        }
        for (int i = 0; i < Hop; i++)
        {
            float v = acc[i] / 1.5f;
            if (!_diff) v += input[i];
            if (_auto) v *= clipInverse;
            _delta[i] = v * _levelOut;
        }
        Samples<float>.Write(_delta, 0, o.SampleCount, o.AudioData(c));
    }
}

public sealed class SpectralStatsFilter : BlockFilter
{
    private const float Eps = 1.1920928955078125e-7f;
    private static readonly string[] s_names = ["mean", "variance", "centroid", "spread", "skewness", "kurtosis", "entropy", "flatness", "crest", "flux", "slope", "decrease", "rolloff"];

    private int _size;
    private uint _measure;
    private float[] _lut = [], _cplx = [], _freq = [];
    private float[][] _in = [], _mag = [], _prev = [];
    private string[][] _keys = [];
    private ExactFft<float>? _fft;
    private readonly float[] _stats = new float[13];

    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP);

    protected internal override void ConfigureOutput(Link link)
    {
        int n = _size = Options.I("win_size"), c = link.Layout.Channels;
        _measure = (uint)Options.L("measure");
        _lut = new float[n];
        float overlap = WindowFunctions.Generate(_lut, Options.I("win_func")), o = Options.F("overlap");
        Hop = (int)(n * (1f - (o == 1f ? overlap : o)));
        if (Hop <= 0) throw SharpFFException.InvalidArgument("aspectralstats: invalid overlap");
        _fft = new(n);
        (_in, _mag, _prev, _cplx, _freq) = (Buffers(c, n), Buffers(c, n / 2), Buffers(c, n / 2), new float[2 * n], new float[2 * n]);
        _keys = new string[c][];
        for (int i = 0; i < c; i++) _keys[i] = Array.ConvertAll(s_names, name => string.Create(CultureInfo.InvariantCulture, $"lavfi.aspectralstats.{i + 1}.{name}"));
    }

    protected override void Block(Frame f)
    {
        var meta = f.Metadata ??= [];
        for (int c = 0; c < _in.Length; c++)
        {
            Append(_in[c], f, c);
            Measure(_in[c], ref _mag[c], ref _prev[c], In.SampleRate / 2);
            for (int i = 0; i < _stats.Length; i++) if ((_measure >> i & 1) != 0) meta[_keys[c][i]] = CFormat.G(_stats[i], 6);
        }
        Send(0, f);
    }

    private bool Want(int a, int b, int c = 0, int d = 0) => (_measure & (a | b | c | d)) != 0;

    private void Measure(float[] window, ref float[] mag, ref float[] prev, int maxFreq)
    {
        int size = _size / 2;
        for (int i = 0; i < window.Length; i++) (_cplx[2 * i], _cplx[2 * i + 1]) = (window[i] * _lut[i], 0);
        _fft!.Transform(_cplx, _freq);
        (mag, prev) = (prev, mag);
        float inverse = 1f / _size, scale = maxFreq / (float)size;
        ReadOnlySpan<float> freq = _freq.AsSpan(0, 2 * size), p = prev.AsSpan(0, size);
        Span<float> m = mag.AsSpan(0, size);
        for (int i = 0; i < m.Length; i++) m[i] = Hypot(freq[2 * i] * inverse, freq[2 * i + 1] * inverse);
        ReadOnlySpan<float> s = m;
        float sum = 0, centroid = 0, spread = 0;
        foreach (float v in s) sum += v;
        float mean = sum / size;
        _stats[0] = mean;
        if (Want(2, 0))
        {
            float d = 0;
            foreach (float v in s) d += (v - mean) * (v - mean);
            _stats[1] = d / size;
        }
        if (Want(4, 8, 16, 32))
        {
            float num = 0;
            for (int i = 0; i < s.Length; i++) num += s[i] * i * scale;
            _stats[2] = centroid = sum <= Eps ? 1f : num / sum;
        }
        if (Want(8, 16, 32))
        {
            float num = 0;
            for (int i = 0; i < s.Length; i++)
            {
                float d = i * scale - centroid;
                num += s[i] * (d * d);
            }
            _stats[3] = spread = sum <= Eps ? 1f : MathF.Sqrt(num / sum);
        }
        if (Want(16, 0))
        {
            float num = 0, den = sum * (spread * spread * spread);
            for (int i = 0; i < s.Length; i++)
            {
                float d = i * scale - centroid;
                num += s[i] * (d * d * d);
            }
            _stats[4] = den <= Eps ? 1f : num / den;
        }
        if (Want(32, 0))
        {
            float num = 0, sq = spread * spread, den = sum * (sq * sq);
            for (int i = 0; i < s.Length; i++)
            {
                float d = i * scale - centroid;
                d *= d;
                num += s[i] * (d * d);
            }
            _stats[5] = den <= Eps ? 1f : num / den;
        }
        if (Want(64, 0))
        {
            float num = 0, den = MathF.Log(size);
            foreach (float v in s) num += v * MathF.Log(v + Eps);
            _stats[6] = den <= Eps ? 1f : -num / den;
        }
        if (Want(128, 0))
        {
            float num = 0, den = 0;
            foreach (float x in s)
            {
                float v = Eps + x;
                num += MathF.Log(v);
                den += v;
            }
            num = MathF.Exp(num / size);
            den /= size;
            _stats[7] = den <= Eps ? 0 : num / den;
        }
        if (Want(256, 0))
        {
            float max = 0;
            foreach (float v in s) max = v > max || float.IsNaN(max) ? v : max;
            _stats[8] = mean <= Eps ? 0 : max / mean;
        }
        if (Want(512, 0))
        {
            float d = 0;
            for (int i = 0; i < s.Length; i++) d += (s[i] - p[i]) * (s[i] - p[i]);
            _stats[9] = MathF.Sqrt(d);
        }
        if (Want(1024, 0))
        {
            float middle = size * 0.5f, num = 0, den = 0;
            for (int i = 0; i < s.Length; i++)
            {
                float x = (i - middle) / middle;
                num += x * (s[i] - mean);
                den += x * x;
            }
            _stats[10] = MathF.Abs(den) <= Eps ? 0 : num / den;
        }
        if (Want(2048, 0))
        {
            float num = 0, den = 0;
            for (int i = 1; i < s.Length; i++)
            {
                num += (s[i] - s[0]) / i;
                den += s[i];
            }
            _stats[11] = den <= Eps ? 0 : num / den;
        }
        if (Want(4096, 0))
        {
            float norm = sum * 0.85f, t = 0;
            int i = 0;
            for (; i < s.Length; i++) if ((t += s[i]) >= norm) break;
            _stats[12] = (i == s.Length ? 0 : i) * scale;
        }
    }
}

public sealed class FftFilterFilter : BlockFilter
{
    private int _size;
    private float _gain;
    private float[] _lut = [], _cplx = [], _temp = [];
    private float[][] _in = [], _acc = [], _freq = [];
    private Expr[] _real = [], _imag = [];
    private ExactFft<float>? _fft, _ifft;
    private readonly double[] _vars = new double[8];

    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP);

    private Expr[] Parse(string s)
    {
        var items = s.Split('|', StringSplitOptions.RemoveEmptyEntries);
        var r = new Expr[In.Layout.Channels];
        for (int i = 0; i < r.Length; i++)
            r[i] = i > 0 && i >= items.Length ? r[i - 1] : Expr.Parse(items.Length == 0 ? "1" : items[i], ["sr", "b", "nb", "ch", "chs", "pts", "re", "im"], null, [("real", (x, c) => Bin(x, c, 0)), ("imag", (x, c) => Bin(x, c, 1))]);
        return r;
    }

    private double Bin(double x, double channel, int part) => _freq[Math.Clamp(CMath.ToInt(channel), 0, _freq.Length - 1)][2 * Math.Clamp(CMath.ToInt(x), 0, _size / 2) + part];

    protected internal override void ConfigureInput(Link link)
    {
        int n = _size = Options.I("win_size"), c = link.Layout.Channels;
        (_fft, _ifft) = (new(n), new(n, true));
        (_freq, _in, _acc, _cplx, _temp) = (Buffers(c, 2 * n), Buffers(c, n), Buffers(c, n), new float[2 * n], new float[2 * n]);
        (_real, _imag) = (Parse(Options.Str("real")), Parse(Options.Str("imag")));
        _lut = new float[n];
        float overlap = WindowFunctions.Generate(_lut, Options.I("win_func")), o = Options.F("overlap");
        for (int i = 0; i < n; i++) _lut[i] = MathF.Sqrt(_lut[i] / n);
        if (o == 1) o = overlap;
        Hop = (int)(n * (1 - o));
        if (Hop <= 0) throw SharpFFException.InvalidArgument("afftfilt: invalid overlap");
        _gain = MathF.Sqrt(1f - o);
        (_vars[0], _vars[2], _vars[4]) = (link.SampleRate, n / 2, c);
    }

    protected override void Block(Frame f)
    {
        for (int c = 0; c < _in.Length; c++)
        {
            Append(_in[c], f, c);
            var w = _in[c];
            for (int i = 0; i < w.Length; i++) (_cplx[2 * i], _cplx[2 * i + 1]) = (w[i] * _lut[i], 0);
            _fft!.Transform(_cplx, _freq[c]);
        }
        _vars[5] = f.Pts;
        var o = AudioUtil.Target(this, f, out bool same);
        for (int c = 0; c < _in.Length; c++)
        {
            Filter(c);
            Samples<float>.Write(_acc[c], 0, o.SampleCount, o.AudioData(c));
        }
        if (!same) Graph.Recycle(f);
        Send(0, o);
    }

    private void Filter(int c)
    {
        int n = _size;
        float[] freq = _freq[c], temp = _temp, acc = _acc[c];
        if (!Enabled) freq.CopyTo(temp, 0);
        else
        {
            _vars[3] = c;
            Expr re = _real[c], im = _imag[c];
            for (int i = 0; i <= n / 2; i++)
            {
                (_vars[1], _vars[6], _vars[7]) = (i, freq[2 * i], freq[2 * i + 1]);
                float r = (float)re.Eval(_vars), m = (float)im.Eval(_vars);
                (temp[2 * i], temp[2 * i + 1]) = (r, m);
            }
            for (int i = n / 2 + 1, x = n / 2 - 1; i < n; i++, x--) (temp[2 * i], temp[2 * i + 1]) = (temp[2 * x], -temp[2 * x + 1]);
        }
        _ifft!.Transform(temp, freq);
        acc.AsSpan(Hop).CopyTo(acc);
        acc.AsSpan(n - Hop).Clear();
        for (int i = 0; i < acc.Length; i++) acc[i] += freq[2 * i] * _lut[i] * _gain;
    }
}
