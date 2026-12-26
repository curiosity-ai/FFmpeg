// Port of libavfilter/af_arnndn.c (BSD-2-Clause, see that file for the copyright notices).
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.Intrinsics;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Filter;

/// <summary>Reduces noise in speech with a recurrent neural network.</summary>
public sealed class RnnDenoiseFilter : BlockFilter
{
    private const int FrameSize = 480, WindowSize = 960, Bins = 481, MinPeriod = 60, MaxPeriod = 768, PitchFrame = 960, PitchSize = MaxPeriod + PitchFrame;
    private const int Bands = 22, PaddedBands = 24, Memory = 8, Deltas = 6, FeatureCount = Bands + 3 * Deltas + 2, MaxNeurons = 128;
    private const float WeightScale = 1f / 256;
    private static ReadOnlySpan<byte> Edges => [0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 12, 14, 16, 20, 24, 28, 34, 40, 48, 60, 78, 100];
    private static ReadOnlySpan<byte> SecondCheck => [0, 0, 3, 2, 3, 2, 5, 2, 3, 2, 3, 2, 5, 2, 3, 2];
    private static ReadOnlySpan<float> TanhTable =>
    [
        0.000000f, 0.039979f, 0.079830f, 0.119427f, 0.158649f, 0.197375f, 0.235496f, 0.272905f, 0.309507f, 0.345214f, 0.379949f, 0.413644f, 0.446244f, 0.477700f, 0.507977f, 0.537050f, 0.564900f, 0.591519f, 0.616909f, 0.641077f,
        0.664037f, 0.685809f, 0.706419f, 0.725897f, 0.744277f, 0.761594f, 0.777888f, 0.793199f, 0.807569f, 0.821040f, 0.833655f, 0.845456f, 0.856485f, 0.866784f, 0.876393f, 0.885352f, 0.893698f, 0.901468f, 0.908698f, 0.915420f,
        0.921669f, 0.927473f, 0.932862f, 0.937863f, 0.942503f, 0.946806f, 0.950795f, 0.954492f, 0.957917f, 0.961090f, 0.964028f, 0.966747f, 0.969265f, 0.971594f, 0.973749f, 0.975743f, 0.977587f, 0.979293f, 0.980869f, 0.982327f,
        0.983675f, 0.984921f, 0.986072f, 0.987136f, 0.988119f, 0.989027f, 0.989867f, 0.990642f, 0.991359f, 0.992020f, 0.992631f, 0.993196f, 0.993718f, 0.994199f, 0.994644f, 0.995055f, 0.995434f, 0.995784f, 0.996108f, 0.996407f,
        0.996682f, 0.996937f, 0.997172f, 0.997389f, 0.997590f, 0.997775f, 0.997946f, 0.998104f, 0.998249f, 0.998384f, 0.998508f, 0.998623f, 0.998728f, 0.998826f, 0.998916f, 0.999000f, 0.999076f, 0.999147f, 0.999213f, 0.999273f,
        0.999329f, 0.999381f, 0.999428f, 0.999472f, 0.999513f, 0.999550f, 0.999585f, 0.999617f, 0.999646f, 0.999673f, 0.999699f, 0.999722f, 0.999743f, 0.999763f, 0.999781f, 0.999798f, 0.999813f, 0.999828f, 0.999841f, 0.999853f,
        0.999865f, 0.999875f, 0.999885f, 0.999893f, 0.999902f, 0.999909f, 0.999916f, 0.999923f, 0.999929f, 0.999934f, 0.999939f, 0.999944f, 0.999948f, 0.999952f, 0.999956f, 0.999959f, 0.999962f, 0.999965f, 0.999968f, 0.999970f,
        0.999973f, 0.999975f, 0.999977f, 0.999978f, 0.999980f, 0.999982f, 0.999983f, 0.999984f, 0.999986f, 0.999987f, 0.999988f, 0.999989f, 0.999990f, 0.999990f, 0.999991f, 0.999992f, 0.999992f, 0.999993f, 0.999994f, 0.999994f,
        0.999994f, 0.999995f, 0.999995f, 0.999996f, 0.999996f, 0.999996f, 0.999997f, 0.999997f, 0.999997f, 0.999997f, 0.999997f, 0.999998f, 0.999998f, 0.999998f, 0.999998f, 0.999998f, 0.999998f, 0.999999f, 0.999999f, 0.999999f,
        0.999999f, 0.999999f, 0.999999f, 0.999999f, 0.999999f, 0.999999f, 0.999999f, 0.999999f, 0.999999f, 0.999999f, 1.000000f, 1.000000f, 1.000000f, 1.000000f, 1.000000f, 1.000000f, 1.000000f, 1.000000f, 1.000000f, 1.000000f,
        1.000000f,
    ];

    // ----- model -----

    private sealed class Layer
    {
        public int Inputs, Neurons, Activation, PaddedInputs, PaddedNeurons;
        public float[] Weights = [], Recurrent = [], Bias = [];
    }

    private sealed class Model
    {
        public readonly Layer Dense, Vad, Noise, Denoise, Gains;

        public Model(string file)
        {
            byte[] data;
            try
            {
                data = File.ReadAllBytes(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw SharpFFException.InvalidArgument($"Failed to open model file: {file}");
            }
            ReadOnlySpan<byte> s = data, magic = "rnnoise-nu model file version "u8;
            if (!s.StartsWith(magic)) throw SharpFFException.InvalidData("arnndn: not a model file");
            s = s[magic.Length..];
            if (Number(ref s) != 1) throw SharpFFException.InvalidData("arnndn: not a model file");
            Dense = Read(ref s, false);
            Vad = Read(ref s, true);
            Noise = Read(ref s, true);
            Denoise = Read(ref s, true);
            Gains = Read(ref s, false);
            var output = Read(ref s, false);
            if (Dense.Inputs != FeatureCount || Vad.Inputs != Dense.Neurons || Noise.Inputs != Dense.Neurons + Vad.Neurons + FeatureCount ||
                Denoise.Inputs != Vad.Neurons + Noise.Neurons + FeatureCount || Gains.Inputs != Denoise.Neurons || Gains.Neurons != Bands ||
                output.Inputs != Vad.Neurons || output.Neurons != 1)
                throw SharpFFException.InvalidArgument("arnndn: the layers do not fit");
        }

        private static int Number(ref ReadOnlySpan<byte> s)
        {
            int i = 0;
            while (i < s.Length && CScan.IsSpace(s[i])) i++;
            bool minus = i < s.Length && s[i] == '-';
            if (i < s.Length && s[i] is (byte)'-' or (byte)'+') i++;
            int start = i;
            uint v = 0;
            for (; i < s.Length && char.IsAsciiDigit((char)s[i]); i++) v = v * 10 + (uint)(s[i] - '0');
            if (i == start) throw SharpFFException.InvalidArgument("arnndn: number expected in model file");
            s = s[i..];
            return minus ? -(int)v : (int)v;
        }

        private static int Size(ref ReadOnlySpan<byte> s, int min) =>
            Number(ref s) is var v && v >= min && v <= 128 ? v : throw SharpFFException.InvalidArgument($"arnndn: {v} in model file is out of range");

        private static void EndLine(ref ReadOnlySpan<byte> s) => s = s.IndexOf((byte)'\n') is var i and >= 0 ? s[(i + 1)..] : [];

        private static float[] Numbers(ref ReadOnlySpan<byte> s, int count)
        {
            var r = new float[count];
            for (int i = 0; i < count; i++) r[i] = Number(ref s);
            EndLine(ref s);
            return r;
        }

        private static float[] Numbers3(ref ReadOnlySpan<byte> s, int inputs, int neurons)
        {
            int padded = MathUtil.Align(inputs, 4);
            var r = new float[padded * neurons * 3];
            for (int k = 0; k < inputs; k++)
                for (int i = 0; i < 3; i++)
                    for (int j = 0; j < neurons; j++) r[(j * 3 + i) * padded + k] = Number(ref s);
            EndLine(ref s);
            return r;
        }

        private static Layer Read(ref ReadOnlySpan<byte> s, bool recurrent)
        {
            var l = new Layer { Inputs = Size(ref s, 1), Neurons = Size(ref s, 1), Activation = Size(ref s, 0) };
            EndLine(ref s);
            (l.PaddedInputs, l.PaddedNeurons) = (MathUtil.Align(l.Inputs, 4), MathUtil.Align(l.Neurons, 4));
            l.Weights = recurrent ? Numbers3(ref s, l.Inputs, l.Neurons) : Numbers(ref s, l.Inputs * l.Neurons);
            if (recurrent) l.Recurrent = Numbers3(ref s, l.Neurons, l.Neurons);
            l.Bias = Numbers(ref s, l.Neurons * (recurrent ? 3 : 1));
            return l;
        }
    }

    private static float Tanh(float x)
    {
        if (!(x < 8)) return 1;
        if (!(x > -8)) return -1;
        float sign = 1;
        if (x < 0) (x, sign) = (-x, -1);
        int i = (int)(.5f + 25 * x);
        x -= .04f * i;
        float y = TanhTable[i], dy = 1 - y * y;
        y += x * dy * (1 - y * x);
        return sign * y;
    }

    private static float Sigmoid(float x) => .5f + .5f * Tanh(.5f * x);
    private static float Activate(int kind, float x) => kind switch { 1 => Sigmoid(x), 2 => 0 > x ? 0 : x, _ => Tanh(x) };

    private static void RunDense(Layer l, Span<float> output, ReadOnlySpan<float> input)
    {
        output = output[..l.Neurons];
        l.Bias.CopyTo(output);
        for (int j = 0; j < l.Inputs; j++) Dsp<float>.AddScaled(output, l.Weights.AsSpan(j * output.Length, output.Length), input[j]);
        for (int i = 0; i < output.Length; i++) output[i] = Activate(l.Activation, WeightScale * output[i]);
    }

    private static void RunGru(Layer l, float[] state, ReadOnlySpan<float> input)
    {
        Span<float> z = stackalloc float[MaxNeurons], r = stackalloc float[MaxNeurons], h = stackalloc float[MaxNeurons];
        int n = l.Neurons, pi = l.PaddedInputs, pn = l.PaddedNeurons;
        input = input[..pi];
        ReadOnlySpan<float> s = state.AsSpan(0, pn);
        for (int g = 0; g < 2; g++)
        {
            var d = g == 0 ? z : r;
            for (int i = 0; i < n; i++)
            {
                float sum = l.Bias[g * n + i];
                sum += Dsp<float>.Dot(l.Weights.AsSpan((3 * i + g) * pi, pi), input);
                sum += Dsp<float>.Dot(l.Recurrent.AsSpan((3 * i + g) * pn, pn), s);
                d[i] = Sigmoid(WeightScale * sum);
            }
        }
        for (int i = 0; i < n; i++)
        {
            float sum = l.Bias[2 * n + i];
            sum += Dsp<float>.Dot(l.Weights.AsSpan((3 * i + 2) * pi, pi), input);
            var w = l.Recurrent.AsSpan((3 * i + 2) * pn, n);
            for (int j = 0; j < w.Length; j++) sum += w[j] * s[j] * r[j];
            h[i] = z[i] * s[i] + (1f - z[i]) * Activate(l.Activation, WeightScale * sum);
        }
        h[..n].CopyTo(state);
    }

    // ----- channels -----

    private sealed class Channel
    {
        public readonly float[] Analysis = new float[FrameSize], Synthesis = new float[FrameSize], Pitch = new float[PitchSize], LastGains = new float[Bands], History = new float[FrameSize];
        public readonly float[] Cepstrum = new float[Memory * Bands], HighPass = new float[2];
        public int Index, LastPeriod;
        public float LastGain;
        public float[] Vad = [], Noise = [], Denoise = [];

        public void Reset(Model m) => (Vad, Noise, Denoise) = (new float[MathUtil.Align(m.Vad.Neurons, 16)], new float[MathUtil.Align(m.Noise.Neurons, 16)], new float[MathUtil.Align(m.Denoise.Neurons, 16)]);
    }

    private Model _model = null!;
    private Channel[] _ch = [];
    private readonly float[] _window = new float[WindowSize], _dct = new float[PaddedBands * PaddedBands];
    private readonly ExactFft<float> _fft = new(WindowSize), _ifft = new(WindowSize, true);
    private readonly float[] _in = new float[2 * WindowSize], _out = new float[2 * WindowSize], _x = new float[2 * Bins], _p = new float[2 * Bins], _block = new float[FrameSize], _time = new float[WindowSize];
    private readonly float[] _lp = new float[PitchSize / 2], _x4 = new float[WindowSize], _y4 = new float[WindowSize], _corr = new float[WindowSize], _energy = new float[MaxPeriod + 1];
    private readonly float[] _noiseInput = new float[3 * MaxNeurons], _denoiseInput = new float[3 * MaxNeurons], _denseOutput = new float[MaxNeurons];
    private readonly Samples<float> _s = new(), _d = new();

    protected override bool InternalTimeline => true;

    protected internal override void Init()
    {
        Hop = FrameSize;
        _model = new(Options.Str("model"));
        for (int i = 0; i < FrameSize; i++)
        {
            double s = Math.Sin(.5 * Math.PI * (i + .5) / FrameSize);
            _window[i] = _window[WindowSize - 1 - i] = (float)Math.Sin(.5 * Math.PI * s * s);
        }
        for (int i = 0; i < Bands; i++)
            for (int j = 0; j < Bands; j++)
            {
                float v = MathF.Cos((float)((i + .5f) * j * Math.PI / Bands));
                _dct[j * PaddedBands + i] = j == 0 ? v * MathF.Sqrt(.5f) : v;
            }
    }

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.FltP);
        SetSampleRates(48000);
    }

    protected internal override void ConfigureInput(Link link)
    {
        _ch = new Channel[link.Layout.Channels];
        for (int i = 0; i < _ch.Length; i++) (_ch[i] = new()).Reset(_model);
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        if (!Options.SetRuntime(Name, cmd, arg)) return false;
        try
        {
            _model = new(Options.Str("model"));
        }
        catch (SharpFFException e)
        {
            Log.Error($"[{Instance} @ 0x0] {e.Message}");
            return true;
        }
        foreach (var c in _ch) c.Reset(_model);
        return true;
    }

    private void Forward(ReadOnlySpan<float> s, Span<float> d)
    {
        for (int i = 0; i < WindowSize; i++) (_in[2 * i], _in[2 * i + 1]) = (s[i], 0);
        _fft.Transform(_in, _out);
        _out.AsSpan(0, 2 * Bins).CopyTo(d);
    }

    /// <summary>compute_band_energy, or compute_band_corr when the spectra differ.</summary>
    private static void Correlate(Span<float> e, ReadOnlySpan<float> x, ReadOnlySpan<float> p)
    {
        e[..Bands].Clear();
        for (int i = 0; i < Bands - 1; i++)
        {
            int size = Edges[i + 1] - Edges[i] << 2, start = Edges[i] << 3;
            var a = x.Slice(start, 2 * size);
            var b = p.Slice(start, 2 * size);
            float s0 = e[i], s1 = e[i + 1];
            for (int j = 0; j < size; j++)
            {
                float frac = (float)j / size, tmp = a[2 * j] * b[2 * j];
                tmp += a[2 * j + 1] * b[2 * j + 1];
                s0 += (1f - frac) * tmp;
                s1 += frac * tmp;
            }
            (e[i], e[i + 1]) = (s0, s1);
        }
        e[0] *= 2;
        e[Bands - 1] *= 2;
    }

    /// <summary>Multiplies the bins with gains interpolated between the bands.</summary>
    private static void ApplyGains(Span<float> x, ReadOnlySpan<float> gains, ReadOnlySpan<float> add)
    {
        for (int i = 0; i < Bands - 1; i++)
        {
            int size = Edges[i + 1] - Edges[i] << 2, start = Edges[i] << 3;
            for (int j = 0; j < size; j++)
            {
                float frac = (float)j / size, g = (1f - frac) * gains[i] + frac * gains[i + 1];
                int k = start + 2 * j;
                if (add.IsEmpty)
                {
                    x[k] *= g;
                    x[k + 1] *= g;
                }
                else
                {
                    x[k] += g * add[k];
                    x[k + 1] += g * add[k + 1];
                }
            }
        }
        if (!add.IsEmpty) return;
        x[800..(2 * Bins)].Clear();
    }

    private void Dct(Span<float> output, ReadOnlySpan<float> input)
    {
        for (int i = 0; i < Bands; i++) output[i] = Dsp<float>.Dot(input[..PaddedBands], _dct.AsSpan(i * PaddedBands, PaddedBands)) * MathF.Sqrt(2f / 22);
    }

    // ----- pitch -----

    private static float Inner(ReadOnlySpan<float> x, ReadOnlySpan<float> y)
    {
        y = y[..x.Length];
        float sum = 0;
        for (int i = 0; i < x.Length; i++) sum += x[i] * y[i];
        return sum;
    }

    /// <summary>Two inner products at once: x with y[a..] and with y[b..].</summary>
    private static (float A, float B) Inner(ReadOnlySpan<float> x, ReadOnlySpan<float> ya, ReadOnlySpan<float> yb)
    {
        ya = ya[..x.Length];
        yb = yb[..x.Length];
        float a = 0, b = 0;
        for (int i = 0; i < x.Length; i++)
        {
            a += x[i] * ya[i];
            b += x[i] * yb[i];
        }
        return (a, b);
    }

    private static void CrossCorrelate(ReadOnlySpan<float> x, ReadOnlySpan<float> y, Span<float> corr)
    {
        int i = 0;
        for (; i + 16 <= corr.Length; i += 16)
        {
            var t = y.Slice(i, x.Length + 15);
            Vector256<float> a = default, b = default;
            for (int j = 0; j < x.Length; j++)
            {
                var v = Vector256.Create(x[j]);
                a += v * Vector256.Create(t.Slice(j, 8));
                b += v * Vector256.Create(t.Slice(j + 8, 8));
            }
            a.CopyTo(corr[i..]);
            b.CopyTo(corr[(i + 8)..]);
        }
        for (; i < corr.Length; i++) corr[i] = Inner(x, y[i..]);
    }

    private void Downsample(ReadOnlySpan<float> x)
    {
        var d = _lp.AsSpan();
        for (int i = 1; i < d.Length; i++) d[i] = .5f * (.5f * (x[2 * i - 1] + (2 * i + 1 < x.Length ? x[2 * i + 1] : 0)) + x[2 * i]);
        d[0] = .5f * (.5f * x[1] + x[0]);
        Span<float> ac = stackalloc float[5], lpc = stackalloc float[4], f = stackalloc float[5];
        int n = d.Length, fast = n - 4;
        CrossCorrelate(d[..fast], d, ac);
        for (int k = 0; k <= 4; k++)
        {
            float sum = 0;
            for (int i = k + fast; i < n; i++) sum += d[i] * d[i - k];
            ac[k] += sum;
        }
        ac[0] *= 1.0001f;
        for (int i = 1; i <= 4; i++) ac[i] -= ac[i] * (.008f * i) * (.008f * i);
        lpc.Clear();
        float error = ac[0];
        if (ac[0] != 0)
            for (int i = 0; i < 4; i++)
            {
                float rr = 0;
                for (int j = 0; j < i; j++) rr += lpc[j] * ac[i - j];
                rr += ac[i + 1];
                float r = -rr / error;
                lpc[i] = r;
                for (int j = 0; j < i + 1 >> 1; j++)
                {
                    float a = lpc[j], b = lpc[i - 1 - j];
                    lpc[j] = a + r * b;
                    lpc[i - 1 - j] = b + r * a;
                }
                error -= r * r * error;
                if (error < .001f * ac[0]) break;
            }
        float tmp = 1;
        for (int i = 0; i < 4; i++)
        {
            tmp = .9f * tmp;
            lpc[i] *= tmp;
        }
        (f[0], f[1], f[2], f[3], f[4]) = (lpc[0] + .8f, lpc[1] + .8f * lpc[0], lpc[2] + .8f * lpc[1], lpc[3] + .8f * lpc[2], .8f * lpc[3]);
        float m0 = 0, m1 = 0, m2 = 0, m3 = 0, m4 = 0, f0 = f[0], f1 = f[1], f2 = f[2], f3 = f[3], f4 = f[4];
        foreach (ref float v in d)
        {
            float sum = v;
            sum += f0 * m0;
            sum += f1 * m1;
            sum += f2 * m2;
            sum += f3 * m3;
            sum += f4 * m4;
            (m4, m3, m2, m1, m0) = (m3, m2, m1, m0, v);
            v = sum;
        }
    }

    private static (int A, int B) BestPitch(ReadOnlySpan<float> corr, ReadOnlySpan<float> y, int len)
    {
        float num0 = -1, num1 = -1, den0 = 0, den1 = 0, energy = 1;
        int best0 = 0, best1 = 1;
        for (int j = 0; j < len; j++) energy += y[j] * y[j];
        for (int i = 0; i < corr.Length; i++)
        {
            if (corr[i] > 0)
            {
                float c = corr[i] * 1e-12f, num = c * c;
                if (num * den1 > num1 * energy)
                {
                    if (num * den0 > num0 * energy) (num1, den1, best1, num0, den0, best0) = (num0, den0, best0, num, energy, i);
                    else (num1, den1, best1) = (num, energy, i);
                }
            }
            energy += y[i + len] * y[i + len] - y[i] * y[i];
            energy = 1 > energy ? 1 : energy;
        }
        return (best0, best1);
    }

    private int SearchPitch()
    {
        const int len = PitchFrame, max = MaxPeriod - 3 * MinPeriod;
        ReadOnlySpan<float> y = _lp, x = _lp.AsSpan(MaxPeriod / 2);
        for (int j = 0; j < len >> 2; j++) _x4[j] = x[2 * j];
        for (int j = 0; j < len + max >> 2; j++) _y4[j] = y[2 * j];
        var corr = _corr.AsSpan(0, max >> 2);
        CrossCorrelate(_x4.AsSpan(0, len >> 2), _y4, corr);
        var (a, b) = BestPitch(corr, _y4, len >> 2);
        corr = _corr.AsSpan(0, max >> 1);
        corr.Clear();
        for (int i = 0; i < corr.Length; i++)
        {
            if (Math.Abs(i - 2 * a) > 2 && Math.Abs(i - 2 * b) > 2) continue;
            float sum = Inner(x[..(len >> 1)], y[i..]);
            corr[i] = -1 > sum ? -1 : sum;
        }
        (a, _) = BestPitch(corr, y, len >> 1);
        int offset = 0;
        if (a > 0 && a < corr.Length - 1)
        {
            float l = corr[a - 1], c = corr[a], r = corr[a + 1];
            offset = r - l > .7f * (c - l) ? 1 : l - r > .7f * (c - r) ? -1 : 0;
        }
        return 2 * a - offset;
    }

    private static float PitchGain(float xy, float xx, float yy) => xy / MathF.Sqrt(1f + xx * yy);

    private float RemoveDoubling(ref int pitch, int previousPeriod, float previousGain)
    {
        const int max = MaxPeriod / 2, min = MinPeriod / 2, n = PitchFrame / 2;
        previousPeriod /= 2;
        ReadOnlySpan<float> s = _lp, x = s.Slice(max, n);
        int t0 = Math.Min(pitch / 2, max - 1), best = t0;
        var (xx, xy) = Inner(x, x, s[(max - t0)..]);
        _energy[0] = xx;
        float yy = xx;
        for (int i = 1; i <= max; i++)
        {
            yy = yy + s[max - i] * s[max - i] - s[max + n - i] * s[max + n - i];
            _energy[i] = 0 > yy ? 0 : yy;
        }
        yy = _energy[t0];
        float bestXy = xy, bestYy = yy, g0 = PitchGain(xy, xx, yy), g = g0;
        for (int k = 2; k <= 15; k++)
        {
            int t1 = (2 * t0 + k) / (2 * k);
            if (t1 < min) break;
            int t2 = k == 2 ? t1 + t0 > max ? t0 : t0 + t1 : (2 * SecondCheck[k] * t0 + k) / (2 * k);
            (xy, float xy2) = Inner(x, s[(max - t1)..], s[(max - t2)..]);
            xy = .5f * (xy + xy2);
            yy = .5f * (_energy[t1] + _energy[t2]);
            float g1 = PitchGain(xy, xx, yy);
            int distance = Math.Abs(t1 - previousPeriod);
            float cont = distance <= 1 ? previousGain : distance <= 2 && 5 * k * k < t0 ? previousGain * .5f : 0;
            float threshold = CMath.FFMax(.3f, .7f * g0 - cont);
            if (t1 < 3 * min) threshold = CMath.FFMax(.4f, .85f * g0 - cont);
            else if (t1 < 2 * min) threshold = CMath.FFMax(.5f, .9f * g0 - cont);
            if (g1 > threshold) (bestXy, bestYy, best, g) = (xy, yy, t1, g1);
        }
        bestXy = 0 > bestXy ? 0 : bestXy;
        float gain = bestYy <= bestXy ? 1 : bestXy / (bestYy + 1);
        float c0 = Inner(x, s[(max - best + 1)..]), c1 = Inner(x, s[(max - best)..]), c2 = Inner(x, s[(max - best - 1)..]);
        int offset = c2 - c0 > .7f * (c1 - c0) ? 1 : c0 - c2 > .7f * (c1 - c2) ? -1 : 0;
        pitch = Math.Max(2 * best + offset, MinPeriod);
        return gain > g ? g : gain;
    }

    // ----- frames -----

    private static void Window(Span<float> s, float[] w) => TensorPrimitives.Multiply(s, w, s);

    /// <summary>compute_frame_features; false when the input is silent.</summary>
    private bool Analyse(Channel c, Span<float> ex, Span<float> ep, Span<float> exp, Span<float> features)
    {
        c.Analysis.CopyTo(_time, 0);
        _block.CopyTo(_time, FrameSize);
        _block.CopyTo(c.Analysis, 0);
        Window(_time, _window);
        Forward(_time, _x);
        Correlate(ex, _x, _x);
        c.Pitch.AsSpan(FrameSize).CopyTo(c.Pitch);
        _block.CopyTo(c.Pitch, PitchSize - FrameSize);
        Downsample(c.Pitch);
        int pitch = MaxPeriod - SearchPitch();
        c.LastGain = RemoveDoubling(ref pitch, c.LastPeriod, c.LastGain);
        c.LastPeriod = pitch;
        c.Pitch.AsSpan(PitchSize - WindowSize - pitch, WindowSize).CopyTo(_time);
        Window(_time, _window);
        Forward(_time, _p);
        Correlate(ep, _p, _p);
        Correlate(exp, _x, _p);
        for (int i = 0; i < Bands; i++) exp[i] /= MathF.Sqrt(.001f + ex[i] * ep[i]);
        exp[Bands..].Clear();
        Span<float> tmp = stackalloc float[Bands], ly = stackalloc float[PaddedBands];
        Dct(tmp, exp);
        tmp[..Deltas].CopyTo(features[(Bands + 2 * Deltas)..]);
        features[Bands + 2 * Deltas] = (float)(features[Bands + 2 * Deltas] - 1.3);
        features[Bands + 2 * Deltas + 1] = (float)(features[Bands + 2 * Deltas + 1] - 0.9);
        features[Bands + 3 * Deltas] = (float)(.01 * (pitch - 300));
        float max = -2, follow = -2, energy = 0;
        for (int i = 0; i < Bands; i++)
        {
            float l = MathF.Log10(1e-2f + ex[i]);
            ly[i] = (float)CMath.FFMax(max - 7, CMath.FFMax(follow - 1.5, l));
            max = CMath.FFMax(max, ly[i]);
            follow = (float)CMath.FFMax(follow - 1.5, ly[i]);
            energy += ex[i];
        }
        if (energy < 0.04f) return false;
        ly[Bands..].Clear();
        Dct(features, ly);
        features[0] -= 12;
        features[1] -= 4;
        int m = c.Index;
        Span<float> all = c.Cepstrum, c0 = all.Slice(m * Bands, Bands), c1 = all.Slice((m + Memory - 1) % Memory * Bands, Bands), c2 = all.Slice((m + Memory - 2) % Memory * Bands, Bands);
        features[..Bands].CopyTo(c0);
        c.Index = (m + 1) % Memory;
        for (int i = 0; i < Deltas; i++)
        {
            features[i] = c0[i] + c1[i] + c2[i];
            features[Bands + i] = c0[i] - c2[i];
            features[Bands + Deltas + i] = c0[i] - 2 * c1[i] + c2[i];
        }
        float variability = 0;
        for (int i = 0; i < Memory; i++)
        {
            float min = 1e15f;
            for (int j = 0; j < Memory; j++)
            {
                if (j == i) continue;
                float dist = 0;
                Span<float> a = all.Slice(i * Bands, Bands), b = all.Slice(j * Bands, Bands);
                for (int k = 0; k < Bands; k++) dist += (a[k] - b[k]) * (a[k] - b[k]);
                min = min > dist ? dist : min;
            }
            variability += min;
        }
        features[Bands + 3 * Deltas + 1] = (float)(variability / Memory - 2.1);
        return true;
    }

    private void RunNetwork(Channel c, Span<float> gains, ReadOnlySpan<float> features)
    {
        var m = _model;
        int d = m.Dense.Neurons, v = m.Vad.Neurons, n = m.Noise.Neurons;
        Array.Clear(_denseOutput);
        Array.Clear(_noiseInput);
        Array.Clear(_denoiseInput);
        RunDense(m.Dense, _denseOutput, features);
        RunGru(m.Vad, c.Vad, _denseOutput);
        _denseOutput.AsSpan(0, d).CopyTo(_noiseInput);
        c.Vad.AsSpan(0, v).CopyTo(_noiseInput.AsSpan(d));
        features.CopyTo(_noiseInput.AsSpan(d + v));
        RunGru(m.Noise, c.Noise, _noiseInput);
        c.Vad.AsSpan(0, v).CopyTo(_denoiseInput);
        c.Noise.AsSpan(0, n).CopyTo(_denoiseInput.AsSpan(v));
        features.CopyTo(_denoiseInput.AsSpan(v + n));
        RunGru(m.Denoise, c.Denoise, _denoiseInput);
        RunDense(m.Gains, gains, c.Denoise);
    }

    private static float Square(float v) => v * v;

    private void FilterPitch(ReadOnlySpan<float> ex, ReadOnlySpan<float> ep, ReadOnlySpan<float> exp, ReadOnlySpan<float> g)
    {
        Span<float> e = stackalloc float[Bands], r = stackalloc float[Bands];
        for (int i = 0; i < Bands; i++)
        {
            float v = exp[i] > g[i] ? 1 : (float)(Square(exp[i]) * (1 - Square(g[i])) / (.001 + Square(g[i]) * (1 - Square(exp[i]))));
            r[i] = MathF.Sqrt(CMath.Clip(v, 0f, 1f)) * MathF.Sqrt((float)(ex[i] / (1e-8 + ep[i])));
        }
        ApplyGains(_x, r, _p);
        Correlate(e, _x, _x);
        for (int i = 0; i < Bands; i++) r[i] = MathF.Sqrt((float)(ex[i] / (1e-8 + e[i])));
        ApplyGains(_x, r, default);
    }

    private void Process(Channel c, ReadOnlySpan<float> src, Span<float> dst)
    {
        Span<float> ex = stackalloc float[Bands], ep = stackalloc float[Bands], exp = stackalloc float[PaddedBands], features = stackalloc float[FeatureCount], g = stackalloc float[Bands];
        const float a0 = (float)-1.99599, a1 = (float)0.99600, b0 = -2, b1 = 1;
        float m0 = c.HighPass[0], m1 = c.HighPass[1];
        for (int i = 0; i < FrameSize; i++)
        {
            float x = src[i], y = x + m0;
            m0 = m1 + (b0 * x - a0 * y);
            m1 = b1 * x - a1 * y;
            _block[i] = y;
        }
        (c.HighPass[0], c.HighPass[1]) = (m0, m1);
        features.Clear();
        if (Analyse(c, ex, ep, exp, features) && Enabled)
        {
            RunNetwork(c, g, features);
            FilterPitch(ex, ep, exp, g);
            for (int i = 0; i < Bands; i++) c.LastGains[i] = g[i] = CMath.FFMax(g[i], .6f * c.LastGains[i]);
            ApplyGains(_x, g, default);
        }
        _x.CopyTo(_in, 0);
        for (int i = Bins; i < WindowSize; i++) (_in[2 * i], _in[2 * i + 1]) = (_in[2 * (WindowSize - i)], -_in[2 * (WindowSize - i) + 1]);
        _ifft.Transform(_in, _out);
        for (int i = 0; i < WindowSize; i++) _time[i] = _out[2 * i] / WindowSize;
        Window(_time, _window);
        float mix = Options.F("mix"), imix = 1f - CMath.FFMax(mix, 0f);
        for (int i = 0; i < FrameSize; i++) dst[i] = (_time[i] + c.Synthesis[i]) * mix + c.History[i] * imix;
        _time.AsSpan(FrameSize).CopyTo(c.Synthesis);
        src[..FrameSize].CopyTo(c.History);
    }

    protected override void Block(Frame f)
    {
        _s.Load(f);
        if (_s.Length < FrameSize) _s.Pad(FrameSize);
        _d.AllocLike(_s);
        for (int i = 0; i < _ch.Length; i++) Process(_ch[i], _s.Span(i), _d.Span(i));
        var o = NewAudio(Out, FrameSize);
        o.CopyProps(f);
        Graph.Recycle(f);
        _d.Save(o);
        Send(0, o);
    }
}
