// Port of libavfilter/af_mcompand.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class MultibandCompandFilter : AudioFilter
{
    private const int N = 4;

    private sealed class Band
    {
        public TransferFunction Curve = null!;
        public double[] Attack = [], Decay = [], Volume = [];
        public double Top;
        public double[][] Delay = [];
        // shared by all channels, as in C
        public int DelayIndex, DelayCount, Pos;
        public readonly double[] Coefs = new double[3 * (N + 1)];
        /// <summary>Per channel: input, low and high output for 2 * N positions.</summary>
        public double[][] Previous = [];
    }

    private Band[] _bands = [];
    private int _delay;
    private readonly Samples<double> _in = new(), _out = new(), _b1 = new(), _b2 = new(), _b3 = new();

    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.DblP);

    private static double Number(string s) => Expr.Strtod(s, out int n) is var v && n > 0 ? v : 0;

    protected internal override void ConfigureOutput(Link o)
    {
        const double Ln10 = 2.30258509299404568402;
        int ch = o.Layout.Channels, rate = o.SampleRate, used = 0, maxDelay = 0;
        string args = Options.Str("args");
        var items = args.Split('|', StringSplitOptions.RemoveEmptyEntries);
        _bands = new Band[1 + args.Count(static c => c == '|')];
        if (items.Length < _bands.Length) throw SharpFFException.InvalidArgument("mcompand: empty band");
        for (int i = 0; i < _bands.Length; i++)
        {
            var b = _bands[i] = new();
            var t = items[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (t.Length < 4) throw SharpFFException.InvalidArgument($"mcompand: band {i} needs attacks and decays, a curve, points and a crossover frequency");
            var rates = t[0].Split(',', StringSplitOptions.RemoveEmptyEntries);
            int count = 1 + t[0].Count(static c => c == ',');
            if ((count & 1) != 0) throw SharpFFException.InvalidArgument("number of attacks rate plus decays rate must be even");
            (b.Attack, b.Decay, b.Volume) = (new double[ch], new double[ch], new double[ch]);
            int k = 0;
            for (; k < Math.Min(count / 2, ch); k++)
            {
                if (2 * k + 1 >= rates.Length) throw SharpFFException.InvalidArgument("attack rate or decay rate missing");
                b.Attack[k] = Coefficient(Number(rates[2 * k]), rate);
                b.Decay[k] = Coefficient(Number(rates[2 * k + 1]), rate);
            }
            for (int c = k; c < ch; c++) (b.Attack[c], b.Decay[c]) = (b.Attack[k - 1], b.Decay[k - 1]);
            double curve = Number(t[1]);
            b.Curve = new(t[2], [','], curve, curve * Ln10 / 20.0, 0); // the gain at the end of the arguments is read too late to have an effect
            b.Top = Expr.Strtod(t[3], out int n);
            if (n > 0) used++;
            if (!(b.Top >= 0 && b.Top < rate / 2.0)) throw SharpFFException.InvalidArgument($"crossover_frequency: {b.Top}, should be >=0 and lower than half of sample rate: {rate / 2}.");
            if (b.Top != 0) Crossover(b, b.Top, rate, ch);
            if (t.Length < 5) continue;
            double delay = Number(t[4]) * rate;
            if (!(delay <= 100_000_000)) throw SharpFFException.InvalidArgument($"invalid delay: {t[4]}");
            maxDelay = Math.Max(maxDelay, CMath.ToInt(delay));
            if (t.Length < 6) continue;
            double volume = Expr.Strtod(t[5], out n);
            if (n == 0) throw SharpFFException.InvalidArgument($"invalid initial volume: {t[5]}");
            Array.Fill(b.Volume, Math.Pow(10.0, volume / 20));
        }
        Array.Resize(ref _bands, used);
        _delay = maxDelay;
        if (maxDelay <= 0) return;
        foreach (var b in _bands)
        {
            b.Delay = new double[ch][];
            for (int c = 0; c < ch; c++) b.Delay[c] = new double[maxDelay];
        }
    }

    private static double Coefficient(double t, int rate) => t > 1.0 / rate ? 1.0 - Math.Exp(-1.0 / (rate * t)) : 1.0;

    private static void Crossover(Band b, double frequency, int rate, int channels)
    {
        double w0 = 2 * Math.PI * frequency / rate, alpha = Math.Sin(w0) / (2 * Math.Sqrt(.5)), cos = Math.Cos(w0);
        if (w0 > Math.PI) throw SharpFFException.InvalidArgument("invalid crossover frequency");
        Span<double> x = [(1 - cos) / 2, 1 - cos, (1 - cos) / 2, (1 + cos) / 2, -(1 + cos), (1 + cos) / 2, 1 + alpha, -2 * cos, 1 - alpha];
        double norm = x[6];
        for (int i = 0; i < 9; i++) x[i] /= norm;
        for (int i = 0; i < 3; i++)
        {
            var s = x.Slice(3 * i, 3);
            var y = b.Coefs.AsSpan(5 * i, 5);
            y[0] = s[0] * s[0];
            y[1] = 2 * s[0] * s[1];
            y[2] = 2 * s[0] * s[2] + s[1] * s[1];
            y[3] = 2 * s[1] * s[2];
            y[4] = s[2] * s[2];
        }
        b.Previous = new double[channels][];
        for (int c = 0; c < channels; c++) b.Previous[c] = new double[N * 2 * 3];
    }

    private static void Split(Band b, int ch, ReadOnlySpan<double> s, Span<double> low, Span<double> high)
    {
        ReadOnlySpan<double> k = b.Coefs.AsSpan(0, 15);
        var prev = b.Previous[ch].AsSpan(0, N * 2 * 3);
        int pos = b.Pos;
        for (int i = 0; i < s.Length; i++)
        {
            pos = pos > 0 ? pos - 1 : N - 1;
            ReadOnlySpan<double> p = prev.Slice((pos + 1) * 3, N * 3);
            double x = s[i], l = k[0] * x, h = k[N + 1] * x;
            l += k[1] * p[0] - k[11] * p[1];
            l += k[2] * p[3] - k[12] * p[4];
            l += k[3] * p[6] - k[13] * p[7];
            l += k[4] * p[9] - k[14] * p[10];
            h += k[6] * p[0] - k[11] * p[2];
            h += k[7] * p[3] - k[12] * p[5];
            h += k[8] * p[6] - k[13] * p[8];
            h += k[9] * p[9] - k[14] * p[11];
            low[i] = l;
            high[i] = h;
            Span<double> n = prev.Slice(pos * 3, 3), q = prev.Slice((pos + N) * 3, 3);
            n[0] = q[0] = x;
            n[1] = q[1] = l;
            n[2] = q[2] = h;
        }
        b.Pos = pos;
    }

    private void Compress(Band b, ReadOnlySpan<double> s, Span<double> d, int ch)
    {
        double volume = b.Volume[ch], attack = b.Attack[ch], decay = b.Decay[ch];
        for (int i = 0; i < s.Length; i++)
        {
            double x = s[i], delta = Math.Abs(x) - volume;
            volume += delta * (delta > 0.0 ? attack : decay);
            double level = b.Curve.Gain(volume, true);
            if (_delay <= 0)
            {
                d[i] = x * level;
                continue;
            }
            var delay = b.Delay[ch];
            delay[b.DelayIndex] *= level;
            if (b.DelayCount >= _delay) d[i] = delay[b.DelayIndex]; // until the delay is filled, d keeps what it had
            else b.DelayCount++;
            delay[b.DelayIndex] = x;
            if (++b.DelayIndex >= _delay) b.DelayIndex = 0;
        }
        b.Volume[ch] = volume;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int n = f.SampleCount;
        _in.Load(f);
        _out.AllocLike(_in).Clear();
        foreach (var t in (ReadOnlySpan<Samples<double>>)[_b1, _b2, _b3])
        {
            bool fresh = t.Planes == 0 || t[0].Length < n;
            t.AllocLike(_in);
            if (fresh) for (int c = 0; c < t.Planes; c++) Array.Clear(t[c]);
        }
        for (int c = 0; c < _in.Planes; c++)
        {
            Samples<double> a = _in, b = _b2, h = _b1;
            foreach (var band in _bands)
            {
                if (band.Top != 0) Split(band, c, a.Span(c), b.Span(c), h.Span(c));
                else (b, a) = (a, h);
                if (a == _in) a = _b3;
                Compress(band, b.Span(c), a.Span(c), c);
                Dsp<double>.AddScaled(_out.Span(c), a.Span(c), 1.0);
                (a, h) = (h, a);
            }
        }
        var o = NewAudio(Out, n);
        o.Pts = f.Pts;
        _out.Save(o);
        Graph.Recycle(f);
        Send(0, o);
    }
}
