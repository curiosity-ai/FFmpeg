// Port of libavfilter/af_anequalizer.c and af_superequalizer.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using FFmpeg.Util;
using FFmpeg.Util.Tx;

namespace FFmpeg.Filter;

public sealed class NEqualizerFilter : AudioFilter
{
    /// <summary>A fourth-order section and its history.</summary>
    private struct Section
    {
        public double A0, A1, A2, A3, A4, B0, B1, B2, B3, B4;
        public double N0, N1, N2, N3, D0, D1, D2, D3;
    }

    private sealed class Band
    {
        public bool Ignore;
        public int Channel, Type;
        public double Freq, Gain, Width;
        public readonly Section[] Sections = new Section[2];
    }

    private readonly List<Band> _bands = [];
    private readonly Samples<double> _s = new();
    private Frame? _video;

    protected override bool InternalTimeline => true;
    protected override bool NeedsWritable => true;

    protected internal override void Init()
    {
        if (Options.B("curves")) OutputTypes = [MediaType.Audio, MediaType.Video];
    }

    protected internal override void QueryFormats()
    {
        In.In.Formats = Out.Out.Formats = ValueSet<int>.Of((int)SampleFormat.DblP);
        if (Outputs.Length > 1) Outputs[1]!.Out.Formats = ValueSet<int>.Of((int)PixelFormat.Rgba);
    }

    protected internal override void ConfigureInput(Link link)
    {
        Span<long> v = stackalloc long[5];
        foreach (var item in Options.Str("params").Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            v.Clear();
            if (CScan.Scan(Encoding.UTF8.GetBytes(item), "c%d f=%lf w=%lf g=%lf t=%d"u8, v) < 4) throw FFmpegException.InvalidArgument($"Invalid band '{item}'");
            var b = new Band { Channel = (int)v[0], Freq = BitConverter.Int64BitsToDouble(v[1]), Width = BitConverter.Int64BitsToDouble(v[2]), Gain = BitConverter.Int64BitsToDouble(v[3]) };
            b.Type = Math.Clamp((int)v[4], 0, 2);
            b.Ignore = b.Freq < 0 || b.Freq > link.SampleRate / 2.0 || b.Channel < 0 || b.Channel >= link.Layout.Channels;
            Design(b, link.SampleRate);
            _bands.Add(b);
        }
    }

    protected internal override void ConfigureOutput(Link link)
    {
        if (link.Type != MediaType.Video) return;
        (link.Width, link.Height) = ParseUtils.VideoSize(Options.Str("size"));
        link.Sar = new(1, 1);
        _video = NewVideo(link);
        Draw();
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        if (cmd != "change") return false;
        Span<long> v = stackalloc long[4];
        if (CScan.Scan(Encoding.UTF8.GetBytes(arg), "%d|f=%lf|w=%lf|g=%lf"u8, v) != 4) return false;
        double freq = BitConverter.Int64BitsToDouble(v[1]);
        if ((int)v[0] < 0 || (int)v[0] >= _bands.Count || freq < 0 || freq > In.SampleRate / 2.0) return false;
        var b = _bands[(int)v[0]];
        (b.Freq, b.Width, b.Gain) = (freq, BitConverter.Int64BitsToDouble(v[2]), BitConverter.Int64BitsToDouble(v[3]));
        Design(b, In.SampleRate);
        if (_video is not null) Draw();
        return true;
    }

    private void Draw()
    {
        MakeWritable(_video!);
        int w = _video!.Width, h = _video.Height;
        var data = _video.Data(0);
        int stride = _video.Stride(0);
        for (int y = 0; y < h; y++) data.Slice(y * stride, w * 4).Clear();
        var colors = Options.Str("colors").Split([' ', '|'], StringSplitOptions.RemoveEmptyEntries);
        bool log = Options.I("fscale") != 0;
        double mag = Options.D("mgain");
        for (int c = 0; c < In.Layout.Channels; c++)
        {
            uint color = 0xffffffff;
            if (c < colors.Length)
                try { color = ParseUtils.Color(colors[c]); }
                catch (FFmpegException) { }
            int prev = -1;
            for (int x = 0; x < w; x++)
            {
                double m = 1, a = Math.PI * (log ? Math.Pow(w - 1, (double)x / w) : x) / (w - 1);
                double zr = Math.Cos(a), zr2 = zr * zr, zi = -Math.Sin(a), zi2 = zi * zi;
                foreach (var b in _bands)
                {
                    if (b.Channel != c || b.Ignore) continue;
                    foreach (ref var s in b.Sections.AsSpan())
                    {
                        double re = s.B4 * (1 - 8 * zr2 * zi2) + s.B2 * (zr2 - zi2) + zr * (s.B1 + s.B3 * (zr2 - 3 * zi2)) + s.B0;
                        double im = zi * (s.B3 * (3 * zr2 - zi2) + s.B1 + 2 * zr * (2 * s.B4 * (zr2 - zi2) + s.B2));
                        m *= CMath.Hypot(re, im);
                        re = s.A4 * (1 - 8 * zr2 * zi2) + s.A2 * (zr2 - zi2) + zr * (s.A1 + s.A3 * (zr2 - 3 * zi2)) + s.A0;
                        im = zi * (s.A3 * (3 * zr2 - zi2) + s.A1 + 2 * zr * (2 * s.A4 * (zr2 - zi2) + s.A2));
                        m /= CMath.Hypot(re, im);
                    }
                }
                int v = Math.Clamp(CMath.ToInt((1.0 + -20 * Math.Log10(m) / mag) * h / 2), 0, h - 1);
                if (prev == -1) prev = v;
                for (int y = Math.Min(v, prev); y <= Math.Max(v, prev); y++) BinaryPrimitives.WriteUInt32BigEndian(data[(y * stride + x * 4)..], color);
                prev = v;
            }
        }
    }

    // ----- filter design -----

    private static void Design(Band b, double rate)
    {
        const int N = 4;
        double w0 = 2 * Math.PI * b.Freq / rate, wb = 2 * Math.PI * b.Width / rate, gain = b.Gain, bw;
        (double sub, double mul) = b.Type switch { 0 => (3.0, 0.5), 1 => (1.0, 0.9), _ => (0.0, 0.3) };
        if (gain <= -6) bw = b.Type == 2 ? -3 : gain + sub;
        else if (gain > -6 && gain < 6) bw = gain * mul;
        else if (gain >= 6) bw = b.Type == 2 ? 3 : gain - sub;
        else bw = 0;
        if (gain == 0)
        {
            foreach (ref var s in b.Sections.AsSpan()) s.A0 = s.B0 = 1;
            return;
        }
        double G = CMath.Exp10(gain / 20), Gb = CMath.Exp10(bw / 20), G0 = CMath.Exp10(0.0 / 20), epsilon = Math.Sqrt((G * G - Gb * Gb) / (Gb * Gb - G0 * G0));
        double c0 = Math.Cos(w0), tan = Math.Tan(wb / 2), g = Math.Pow(G, 1.0 / N), g0 = Math.Pow(G0, 1.0 / N);
        for (int i = 1; i <= N / 2; i++)
        {
            ref var s = ref b.Sections[i - 1];
            double ui = (2.0 * i - 1) / N, ci = Math.Cos(Math.PI * ui / 2.0), si = Math.Sin(Math.PI * ui / 2.0);
            if (b.Type == 0)
            {
                double beta = Math.Pow(epsilon, -1.0 / N) * tan;
                Butterworth(ref s, beta, si, g, g0, beta * beta + 2 * si * beta + 1, c0);
            }
            else if (b.Type == 1)
            {
                double alfa = Math.Pow(1.0 / epsilon + Math.Sqrt(1 + 1 / (epsilon * epsilon)), 1.0 / N), beta = Math.Pow(G / epsilon + Gb * Math.Sqrt(1 + 1 / (epsilon * epsilon)), 1.0 / N);
                double a = 0.5 * (alfa - 1.0 / alfa), bb = 0.5 * (beta - g0 * g0 * (1 / beta));
                Chebyshev1(ref s, a, ci, tan, g0, si, bb, (a * a + ci * ci) * tan * tan + 2.0 * a * si * tan + 1, c0);
            }
            else
            {
                double eu = Math.Pow(epsilon + Math.Sqrt(1 + epsilon * epsilon), 1.0 / N), ew = Math.Pow(G0 * epsilon + Gb * Math.Sqrt(1 + epsilon * epsilon), 1.0 / N);
                double a = (eu - 1.0 / eu) / 2.0, bb = (ew - g * g / ew) / 2.0;
                Chebyshev2(ref s, a, ci, tan, g, si, bb, tan * tan + 2 * a * si * tan + a * a + ci * ci, c0);
            }
        }
    }

    private static void Butterworth(ref Section s, double beta, double si, double g, double g0, double D, double c0)
    {
        s.A0 = 1;
        if (c0 is 1 or -1)
        {
            s.B0 = (g * g * beta * beta + 2 * g * g0 * si * beta + g0 * g0) / D;
            s.B1 = 2 * c0 * (g * g * beta * beta - g0 * g0) / D;
            s.B2 = (g * g * beta * beta - 2 * g0 * g * beta * si + g0 * g0) / D;
            s.A1 = 2 * c0 * (beta * beta - 1) / D;
            s.A2 = (beta * beta - 2 * beta * si + 1) / D;
            s.B3 = s.B4 = s.A3 = s.A4 = 0;
            return;
        }
        s.B0 = (g * g * beta * beta + 2 * g * g0 * si * beta + g0 * g0) / D;
        s.B1 = -4 * c0 * (g0 * g0 + g * g0 * si * beta) / D;
        s.B2 = 2 * (g0 * g0 * (1 + 2 * c0 * c0) - g * g * beta * beta) / D;
        s.B3 = -4 * c0 * (g0 * g0 - g * g0 * si * beta) / D;
        s.B4 = (g * g * beta * beta - 2 * g * g0 * si * beta + g0 * g0) / D;
        s.A1 = -4 * c0 * (1 + si * beta) / D;
        s.A2 = 2 * (1 + 2 * c0 * c0 - beta * beta) / D;
        s.A3 = -4 * c0 * (1 - si * beta) / D;
        s.A4 = (beta * beta - 2 * si * beta + 1) / D;
    }

    private static void Chebyshev1(ref Section s, double a, double c, double t, double g0, double si, double b, double D, double c0)
    {
        s.A0 = 1;
        if (c0 is 1 or -1)
        {
            s.B0 = (t * t * (b * b + g0 * g0 * c * c) + 2 * g0 * b * si * t * t + g0 * g0) / D;
            s.B1 = 2 * c0 * (t * t * (b * b + g0 * g0 * c * c) - g0 * g0) / D;
            s.B2 = (t * t * (b * b + g0 * g0 * c * c) - 2 * g0 * b * si * t + g0 * g0) / D;
            s.A1 = 2 * c0 * (t * t * (a * a + c * c) - 1) / D;
            s.A2 = (t * t * (a * a + c * c) - 2 * a * si * t + 1) / D;
            s.B3 = s.B4 = s.A3 = s.A4 = 0;
            return;
        }
        s.B0 = ((b * b + g0 * g0 * c * c) * t * t + 2 * g0 * b * si * t + g0 * g0) / D;
        s.B1 = -4 * c0 * (g0 * g0 + g0 * b * si * t) / D;
        s.B2 = 2 * (g0 * g0 * (1 + 2 * c0 * c0) - (b * b + g0 * g0 * c * c) * t * t) / D;
        s.B3 = -4 * c0 * (g0 * g0 - g0 * b * si * t) / D;
        s.B4 = ((b * b + g0 * g0 * c * c) * t * t - 2 * g0 * b * si * t + g0 * g0) / D;
        s.A1 = -4 * c0 * (1 + a * si * t) / D;
        s.A2 = 2 * (1 + 2 * c0 * c0 - (a * a + c * c) * t * t) / D;
        s.A3 = -4 * c0 * (1 - a * si * t) / D;
        s.A4 = ((a * a + c * c) * t * t - 2 * a * si * t + 1) / D;
    }

    private static void Chebyshev2(ref Section s, double a, double c, double t, double g, double si, double b, double D, double c0)
    {
        s.A0 = 1;
        if (c0 is 1 or -1)
        {
            s.B0 = (g * g * t * t + 2 * t * g * b * si + b * b + g * g * c * c) / D;
            s.B1 = 2 * c0 * (g * g * t * t - b * b - g * g * c * c) / D;
            s.B2 = (g * g * t * t - 2 * t * g * b * si + b * b + g * g * c * c) / D;
            s.A1 = 2 * c0 * (t * t - a * a - c * c) / D;
            s.A2 = (t * t - 2 * t * a * si + a * a + c * c) / D;
            s.B3 = s.B4 = s.A3 = s.A4 = 0;
            return;
        }
        s.B0 = (g * g * t * t + 2 * g * b * si * t + b * b + g * g * c * c) / D;
        s.B1 = -4 * c0 * (b * b + g * g * c * c + g * b * si * t) / D;
        s.B2 = 2 * ((b * b + g * g * c * c) * (1 + 2 * c0 * c0) - g * g * t * t) / D;
        s.B3 = -4 * c0 * (b * b + g * g * c * c - g * b * si * t) / D;
        s.B4 = (g * g * t * t - 2 * g * b * si * t + b * b + g * g * c * c) / D;
        s.A1 = -4 * c0 * (a * a + c * c + a * si * t) / D;
        s.A2 = 2 * ((a * a + c * c) * (1 + 2 * c0 * c0) - t * t) / D;
        s.A3 = -4 * c0 * (a * a + c * c - a * si * t) / D;
        s.A4 = (t * t - 2 * a * si * t + a * a + c * c) / D;
    }

    private static void Run(ref Section section, Span<double> d)
    {
        var s = section;
        double n0 = s.N0, n1 = s.N1, n2 = s.N2, n3 = s.N3, d0 = s.D0, d1 = s.D1, d2 = s.D2, d3 = s.D3;
        foreach (ref double v in d)
        {
            double x = v, o = s.B0 * x;
            o += s.B1 * n0 - d0 * s.A1;
            o += s.B2 * n1 - d1 * s.A2;
            o += s.B3 * n2 - d2 * s.A3;
            o += s.B4 * n3 - d3 * s.A4;
            n3 = n2;
            n2 = n1;
            n1 = n0;
            n0 = x;
            d3 = d2;
            d2 = d1;
            d1 = d0;
            d0 = o;
            v = o;
        }
        (section.N0, section.N1, section.N2, section.N3) = (n0, n1, n2, n3);
        (section.D0, section.D1, section.D2, section.D3) = (d0, d1, d2, d3);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (Enabled)
        {
            _s.Load(f);
            foreach (var b in _bands)
            {
                if (b.Gain == 0.0 || b.Ignore) continue;
                Run(ref b.Sections[0], _s.Span(b.Channel));
                Run(ref b.Sections[1], _s.Span(b.Channel));
            }
            _s.Save(f);
        }
        if (_video is not null)
        {
            _video.Pts = f.Pts + Rescale(f.SampleCount, new(1, In.SampleRate), Out.TimeBase);
            Send(1, Clone(_video));
        }
        Send(0, f);
    }

    public override void Dispose()
    {
        if (_video is not null) Graph.Recycle(_video);
    }
}

public sealed class SuperEqualizerFilter : ActivateAudioFilter
{
    private const int Bits = 14, Window = (1 << (Bits - 1)) - 1, Size = 1 << Bits;
    private static readonly float[] s_bands =
    [
        65.406392f, 92.498606f, 130.81278f, 184.99721f, 261.62557f, 369.99442f, 523.25113f, 739.9884f, 1046.5023f,
        1479.9768f, 2093.0045f, 2959.9536f, 4186.0091f, 5919.9072f, 8372.0181f, 11839.814f, 16744.036f,
    ];

    private readonly ExactRdft<float> _rdft = new(Size, false), _irdft = new(Size, true);
    private readonly float[] _response = new float[Size + 2], _time = new float[Size], _freq = new float[Size + 2], _fact = new float[16];
    private readonly Samples<float> _s = new();
    private float[][] _out = [];

    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP);

    private float Bessel(float x)
    {
        float r = 1;
        for (int m = 1; m <= 15; m++)
        {
            float t = (float)(Math.Pow(x / 2, m) / _fact[m]);
            r += t * t;
        }
        return r;
    }

    private static float LowPass(int n, float f, float rate)
    {
        float t = 1 / rate, omega = (float)(2 * Math.PI * f);
        if (n * omega * t == 0) return 2 * f * t;
        return 2 * f * t * MathF.Sin(n * omega * t) / (n * omega * t);
    }

    protected internal override void ConfigureOutput(Link o)
    {
        _out = new float[o.Layout.Channels][];
        for (int i = 0; i < _out.Length; i++) _out[i] = new float[Size];
        for (int i = 0; i <= 15; i++)
        {
            _fact[i] = 1;
            for (int j = 1; j <= i; j++) _fact[i] *= j;
        }
        const float Alpha = .1102f * (96 - 8.7f);
        float iza = Bessel(Alpha), rate = o.SampleRate;
        Span<float> gain = stackalloc float[18], upper = stackalloc float[18];
        for (int i = 0; i < 18; i++) (gain[i], upper[i]) = (Options.F($"{i + 1}b"), i == 17 ? rate : s_bands[i]);
        for (int i = 0; i < Window; i++)
        {
            int n = i - Window / 2, k;
            float last = LowPass(n, upper[0], rate), h = gain[0] * last;
            for (k = 1; k < 18 && upper[k] < rate / 2; k++)
            {
                float next = LowPass(n, upper[k], rate);
                h += gain[k] * (next - last);
                last = next;
            }
            h += gain[k] * ((n == 0 ? 1f : 0f) - last);
            float x = n;
            _time[i] = h * (Bessel(Alpha * MathF.Sqrt(1 - 4 * x * x / ((Window - 1) * (Window - 1)))) / iza);
        }
        _rdft.Transform(_time, _response);
    }

    protected override bool Activate()
    {
        if (TakeSamples(0, Window) is not { } f)
        {
            ForwardStatus();
            return false;
        }
        int count = f.SampleCount;
        _s.Load(f);
        for (int c = 0; c < _s.Planes; c++)
        {
            var s = _s.Span(c);
            s.CopyTo(_time);
            _time.AsSpan(count).Clear();
            _rdft.Transform(_time, _freq);
            ReadOnlySpan<float> r = _response;
            Span<float> x = _freq.AsSpan(0, r.Length);
            for (int i = 0; i + 1 < r.Length; i += 2)
            {
                float re = r[i] * x[i] - r[i + 1] * x[i + 1], im = r[i + 1] * x[i] + r[i] * x[i + 1];
                (x[i], x[i + 1]) = (re, im);
            }
            _irdft.Transform(_freq, _time);
            var d = _out[c];
            for (int i = 0; i < Window; i++) d[i] += _time[i] / Size;
            for (int i = Window; i < Size; i++) d[i] = _time[i] / Size;
            d.AsSpan(0, count).CopyTo(s);
            d.AsSpan(Window, Window).CopyTo(d);
        }
        var o = NewAudio(Out, count);
        o.Pts = f.Pts;
        _s.Save(o);
        Graph.Recycle(f);
        Send(0, o);
        return true;
    }
}
