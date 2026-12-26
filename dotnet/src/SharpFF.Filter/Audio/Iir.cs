// Port of libavfilter/af_aiir.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>An IIR filter of any order, given by coefficients or by zeros and poles.</summary>
public sealed class IirFilter : AudioFilter
{
    private const int Lattice = -2, Analog = -1, Transfer = 0;

    private struct Biquad
    {
        public double A1, A2, B0, B1, B2, W1, W2;
    }

    private sealed class Channel
    {
        public readonly int[] Count = new int[2];
        public readonly double[][] Coeffs = [[], []], Cache = [[], []];
        public double Gain, Fir;
        public Biquad[] Biquads = [];
        public int Clippings;
        public int BiquadCount => (Math.Max(Count[0], Count[1]) + 1) / 2;
    }

    private Channel[] _iir = [];
    private int _format, _process;
    private double _dry, _wet, _mix;
    private bool _response;
    private int _width, _height;
    private Frame? _video;
    private readonly Samples<short> _s16 = new(), _d16 = new();
    private readonly Samples<int> _s32 = new(), _d32 = new();
    private readonly Samples<float> _flt = new(), _dflt = new();
    private readonly Samples<double> _dbl = new(), _ddbl = new();

    protected internal override void Init()
    {
        (_format, _process, _dry, _wet, _mix, _response) = (Options.I("format"), Options.I("process"), Options.D("dry"), Options.D("wet"), Options.D("mix"), Options.B("response"));
        if (_response) OutputTypes = [MediaType.Audio, MediaType.Video];
    }

    protected internal override void QueryFormats()
    {
        if (_response) Outputs[1]!.Out.Formats = ValueSet<int>.Of((int)PixelFormat.Rgb0);
        SampleFormat f = Options.I("precision") switch { 0 => SampleFormat.DblP, 1 => SampleFormat.FltP, 2 => SampleFormat.S32P, _ => SampleFormat.S16P };
        In.In.Formats = Out.Out.Formats = ValueSet<int>.Of((int)f);
    }

    private void Warn(string s) => Log.Write(LogLevel.Warning, $"[{Instance} @ 0x0] {s}");

    // ----- parsing -----

    private static double Number(ref ReadOnlySpan<byte> s, string what)
    {
        while (s.Length > 0 && CScan.IsSpace(s[0])) s = s[1..];
        double v = CScan.Strtod(s, out int n);
        if (n == 0 || !double.IsFinite(v)) throw SharpFFException.InvalidArgument($"Invalid {what} supplied");
        s = s[n..];
        return v;
    }

    private static string[] Items(string s, int channels)
    {
        var items = s.Split('|', StringSplitOptions.RemoveEmptyEntries);
        if (items.Length == 0) throw SharpFFException.InvalidArgument("aiir: missing coefficients");
        var r = new string[channels];
        for (int i = 0; i < channels; i++) r[i] = items[Math.Min(i, items.Length - 1)];
        return r;
    }

    private void Read(string text, int ab)
    {
        var items = Items(text, _iir.Length);
        for (int c = 0; c < items.Length; c++)
        {
            int n = items[c].AsSpan().Count(' ') + 1;
            var d = new double[n * (_format != Transfer ? 2 : 1)];
            var parts = items[c].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                ReadOnlySpan<byte> s = Encoding.UTF8.GetBytes(parts[i]);
                if (_format <= 0) d[i] = Number(ref s, "coefficients");
                else (d[2 * i], d[2 * i + 1]) = (Number(ref s, "coefficients"), Number(ref s, "coefficients"));
            }
            (_iir[c].Count[ab], _iir[c].Coeffs[ab], _iir[c].Cache[ab]) = (n, d, new double[n + 1]);
        }
    }

    // ----- conversions -----

    /// <summary>The polynomial with the given roots.</summary>
    private static double[] Expand(ReadOnlySpan<double> roots, int n)
    {
        var c = new double[2 * n + 2];
        c[2 * n] = 1;
        for (int i = 1; i <= n; i++)
            for (int j = n - i; j < n; j++)
            {
                double re = c[2 * j + 2], im = c[2 * j + 3], re2 = roots[2 * i - 2], im2 = roots[2 * i - 1];
                c[2 * j] -= re * re2 - im * im2;
                c[2 * j + 1] -= re * im2 + re2 * im;
            }
        for (int i = 0; i <= n; i++)
            if (Math.Abs(c[2 * i + 1]) > 1.1920928955078125e-7)
                throw SharpFFException.InvalidArgument($"coefs: {CFormat.F(c[2 * i + 1])} of z^{i} is not real; poles/zeros are not complex conjugates.");
        return c;
    }

    private void Normalize(Channel c)
    {
        if (!Options.B("normalize")) return;
        double den = 0, num = 0;
        for (int i = 0; i < c.Count[1]; i++) den += c.Coeffs[1][i];
        if (!(den > 1e-6)) return;
        for (int i = 0; i < c.Count[0]; i++) num += c.Coeffs[0][i];
        double factor = num / den;
        for (int i = 0; i < c.Count[1]; i++) c.Coeffs[1][i] *= factor;
    }

    private void ToTransfer(Channel c)
    {
        var expanded = new[] { Expand(c.Coeffs[0], c.Count[0]), Expand(c.Coeffs[1], c.Count[1]) };
        for (int ab = 0; ab < 2; ab++)
        {
            int n = c.Count[ab];
            for (int i = 0; i <= n; i++) c.Coeffs[ab][i] = expanded[ab][2 * (n - i)];
            c.Count[ab]++;
        }
        Normalize(c);
    }

    /// <summary>The conjugate of root <paramref name="k"/>, or -1. NaN marks a root that is used up.</summary>
    private static int Conjugate(ReadOnlySpan<double> z, int n, int k)
    {
        if (k < 0) return -1;
        for (int i = 0; i < n; i++) if (z[2 * i] == z[2 * k] && z[2 * i + 1] == -z[2 * k + 1]) return i;
        return -1;
    }

    private void ToBiquads(Channel c)
    {
        double[] p = c.Coeffs[0], z = c.Coeffs[1];
        int np = c.Count[0], nz = c.Count[1];
        c.Biquads = new Biquad[c.BiquadCount];
        for (int k = 0; k < c.Biquads.Length; k++)
        {
            double max = 0, min = double.MaxValue;
            int pa = -1, za = -1;
            for (int i = 0; i < np; i++)
            {
                if (double.IsNaN(p[2 * i]) || double.IsNaN(p[2 * i + 1])) continue;
                double mag = CMath.Hypot(p[2 * i], p[2 * i + 1]);
                if (mag > max) (max, pa) = (mag, i);
            }
            int pb = Conjugate(p, np, pa);
            if (Log.IsEnabled(LogLevel.Verbose)) Log.Verbose($"[{Instance} @ 0x0] outmost_pole is {pa}.{pb}");
            if (pa < 0 || pb < 0) throw SharpFFException.InvalidArgument("aiir: no pair of poles");
            for (int i = 0; i < nz; i++)
            {
                if (double.IsNaN(z[2 * i]) || double.IsNaN(z[2 * i + 1])) continue;
                double d = CMath.Hypot(p[2 * pa] - z[2 * i], p[2 * pa + 1] - z[2 * i + 1]);
                if (d < min) (min, za) = (d, i);
            }
            int zb = Conjugate(z, nz, za);
            if (Log.IsEnabled(LogLevel.Verbose)) Log.Verbose($"[{Instance} @ 0x0] nearest_zero is {za}.{zb}");
            if (za < 0 || zb < 0) throw SharpFFException.InvalidArgument("aiir: no pair of zeros");
            bool single = za == zb && pa == pb;
            var b = Expand([z[2 * za], z[2 * za + 1], single ? 0 : z[2 * zb], single ? 0 : z[2 * zb + 1]], 2);
            var a = Expand([p[2 * pa], p[2 * pa + 1], single ? 0 : p[2 * pb], single ? 0 : p[2 * pb + 1]], 2);
            foreach (int i in (ReadOnlySpan<int>)[pa, pb]) p[2 * i] = p[2 * i + 1] = double.NaN;
            foreach (int i in (ReadOnlySpan<int>)[za, zb]) z[2 * i] = z[2 * i + 1] = double.NaN;
            ref var q = ref c.Biquads[k];
            (q.A1, q.A2, q.B0, q.B1, q.B2) = (a[2] / a[4], a[0] / a[4], b[4] / a[4], b[2] / a[4], b[0] / a[4]);
            if (Options.B("normalize") && Math.Abs(q.B0 + q.B1 + q.B2) > 1e-6)
            {
                double factor = (1.0 + q.A1 + q.A2) / (q.B0 + q.B1 + q.B2);
                if (Log.IsEnabled(LogLevel.Verbose)) Log.Verbose($"[{Instance} @ 0x0] factor={CFormat.F(factor)}");
                q.B0 *= factor;
                q.B1 *= factor;
                q.B2 *= factor;
            }
            if (k == 0)
            {
                q.B0 *= c.Gain;
                q.B1 *= c.Gain;
                q.B2 *= c.Gain;
            }
            if (Log.IsEnabled(LogLevel.Verbose))
                Log.Verbose($"[{Instance} @ 0x0] a={CFormat.F(1)} {CFormat.F(q.A1)} {CFormat.F(q.A2)}:b={CFormat.F(q.B0)} {CFormat.F(q.B1)} {CFormat.F(q.B2)}");
        }
    }

    private static void Run(ReadOnlySpan<double> x, Span<double> y, double b0, double b1, double b2, double a1, double a2)
    {
        double w1 = 0, w2 = 0;
        a1 = -a1;
        a2 = -a2;
        for (int n = 0; n < y.Length; n++)
        {
            double v = x[n], o = v * b0 + w1;
            y[n] = o;
            w1 = b1 * v + w2 + a1 * o;
            w2 = b2 * v + a2 * o;
        }
    }

    private static void Solve(ReadOnlySpan<double> m, ReadOnlySpan<double> v, int n, Span<double> y, Span<double> x)
    {
        var lu = new double[n * n];
        for (int i = 0; i < n; i++)
        {
            for (int j = i; j < n; j++)
            {
                double sum = 0;
                for (int k = 0; k < i; k++) sum += lu[i * n + k] * lu[k * n + j];
                lu[i * n + j] = m[j * n + i] - sum;
            }
            for (int j = i + 1; j < n; j++)
            {
                double sum = 0;
                for (int k = 0; k < i; k++) sum += lu[j * n + k] * lu[k * n + i];
                lu[j * n + i] = 1.0 / lu[i * n + i] * (m[i * n + j] - sum);
            }
        }
        for (int i = 0; i < n; i++)
        {
            double sum = 0;
            for (int k = 0; k < i; k++) sum += lu[i * n + k] * y[k];
            y[i] = v[i] - sum;
        }
        for (int i = n - 1; i >= 0; i--)
        {
            double sum = 0;
            for (int k = i + 1; k < n; k++) sum += lu[i * n + k] * x[k];
            x[i] = 1 / lu[i * n + i] * (y[i] - sum);
        }
    }

    private static void ToParallel(Channel c)
    {
        int count = c.Biquads.Length, n = 2 * count;
        if (n > 8192) throw SharpFFException.InvalidArgument("aiir: too many poles");
        double[] impulse = new double[n + 1], y = new double[n + 1], x = new double[n + 1], m = new double[n * n + 1];
        impulse[0] = 1;
        for (int i = 0; i < count; i++)
        {
            ref var q = ref c.Biquads[i];
            Run(i == 0 ? impulse : y, y, q.B0, q.B1, q.B2, q.A1, q.A2);
        }
        for (int i = 0; i < count; i++)
        {
            ref var q = ref c.Biquads[i];
            var row = m.AsSpan(2 * i * n, n);
            Run(impulse, row, 1, 0, 0, q.A1, q.A2);
            row[..(n - 1)].CopyTo(m.AsSpan((2 * i + 1) * n + 1));
        }
        Solve(m, y.AsSpan(1), n, impulse.AsSpan(1), x);
        c.Fir = y[0];
        for (int i = 0; i < count; i++) (c.Biquads[i].B0, c.Biquads[i].B1, c.Biquads[i].B2) = (0, x[2 * i], x[2 * i + 1]);
    }

    private static double Factorial(double i) => i <= 0 ? 1 : i * Factorial(i - 1);

    private static double[] FromAnalog(double[] a, int count)
    {
        if (count > 1024) throw SharpFFException.InvalidArgument("aiir: too many coefficients");
        var r = new double[a.Length];
        int last = count - 1;
        for (int n = 0; n < count; n++)
        {
            double z = 0;
            for (int i = 0; i <= last; i++)
            {
                double acc = 0;
                for (int k = Math.Max(n - last + i, 0); k <= Math.Min(i, n); k++)
                    acc += Factorial(i) * Factorial(last - i) / (Factorial(k) * Factorial(i - k) * Factorial(n - k) * Factorial(last - i - n + k)) * ((k & 1) != 0 ? -1.0 : 1.0);
                z += a[i] * Math.Pow(2, i) * acc;
            }
            r[n] = z;
        }
        return r;
    }

    private void ToPlane(double[] v, int count)
    {
        for (int i = 0; i < count; i++)
        {
            double r = v[2 * i], angle = v[2 * i + 1];
            if (_format == 3) angle = Math.PI * angle / 180.0;
            else if (_format == 4) r = Math.Exp(r);
            (v[2 * i], v[2 * i + 1]) = (r * Math.Cos(angle), r * Math.Sin(angle));
        }
    }

    private void ConfigureVideo(Link link)
    {
        var (w, h) = ParseUtils.VideoSize(Options.Str("size"));
        var rate = ParseUtils.VideoRate(Options.Str("rate"));
        (link.Width, link.Height, link.Sar, link.FrameRate, link.TimeBase) = (w, h, new(1, 1), rate, new(rate.Den, rate.Num));
        (_width, _height) = (w, h);
    }

    protected internal override void ConfigureOutput(Link link)
    {
        if (link.Type == MediaType.Video)
        {
            ConfigureVideo(link);
            return;
        }
        _format = Options.I("format");
        var iir = new Channel[In.Layout.Channels];
        for (int i = 0; i < iir.Length; i++) iir[i] = new();
        _iir = iir;
        var gains = Items(Options.Str("gains"), iir.Length);
        for (int i = 0; i < iir.Length; i++)
        {
            ReadOnlySpan<byte> s = Encoding.UTF8.GetBytes(gains[i]);
            iir[i].Gain = Number(ref s, "gains");
        }
        Read(Options.Str("poles"), 0);
        Read(Options.Str("zeros"), 1);
        foreach (var c in iir)
            for (int ab = 0; ab < 2; ab++)
                if (_format == Analog) c.Coeffs[ab] = FromAnalog(c.Coeffs[ab], c.Count[ab]);
                else if (_format > 1) ToPlane(c.Coeffs[ab], c.Count[ab]);
        if (_format == Analog) _format = Transfer;
        if (_format > 0)
            for (int c = 0; c < iir.Length; c++)
                for (int n = 0; n < iir[c].Count[0]; n++)
                    if (CMath.Hypot(iir[c].Coeffs[0][2 * n], iir[c].Coeffs[0][2 * n + 1]) >= 1)
                    {
                        Warn($"pole {n} at channel {c} is unstable");
                        break;
                    }
        if (_response)
        {
            // before the coefficients are converted
            ConfigureVideo(Outputs[1]!);
            Draw(Outputs[1]!);
        }
        if (_format == Transfer) Warn("transfer function coefficients format is not recommended for too high number of zeros/poles.");
        if (_format <= 0 && _process > 0)
            throw SharpFFException.NotSupported(_format == Lattice ? "Only direct processing is implemented for lattice-ladder function."
                : _process == 1 ? "Serial processing is not implemented for transfer function." : "Parallel processing is not implemented for transfer function.");
        if (_format > 0 && _process == 0)
        {
            Warn("Direct processing is not recommended for zp coefficients format.");
            foreach (var c in iir) ToTransfer(c);
        }
        else if (_format > 0)
        {
            if (_process == 2 && Options.I("precision") > 1) Warn("Parallel processing is not recommended for fixed-point precisions.");
            foreach (var c in iir) ToBiquads(c);
            if (_process == 2) foreach (var c in iir) ToParallel(c);
        }
        foreach (var c in iir)
        {
            if (_format == Lattice && c.Count[0] != c.Count[1] + 1)
                throw SharpFFException.InvalidArgument("Number of ladder coefficients must be one more than number of reflection coefficients.");
            if (_format != Transfer) continue;
            double[] a = c.Coeffs[0], b = c.Coeffs[1];
            for (int i = 1; i < c.Count[0]; i++) a[i] /= a[0];
            a[0] = 1;
            for (int i = 0; i < c.Count[1]; i++) b[i] *= c.Gain;
            Normalize(c);
        }
    }

    // ----- filtering -----

    private static T Store<T>(double v, ref int clippings) where T : struct
    {
        if (typeof(T) == typeof(double)) return (T)(object)v;
        if (typeof(T) == typeof(float)) return (T)(object)(float)v;
        double min = typeof(T) == typeof(short) ? short.MinValue : int.MinValue, max = typeof(T) == typeof(short) ? short.MaxValue : int.MaxValue;
        if (v < min || v > max)
        {
            clippings++;
            v = v < min ? min : max;
        }
        return Convert<T>(v);
    }

    /// <summary>The C conversion without clipping.</summary>
    private static T Convert<T>(double v) where T : struct
    {
        if (typeof(T) == typeof(short)) return (T)(object)(short)CMath.ToInt(v);
        if (typeof(T) == typeof(int)) return (T)(object)CMath.ToInt(v);
        return typeof(T) == typeof(float) ? (T)(object)(float)v : (T)(object)v;
    }

    private static double Get<T>(T v) where T : struct
    {
        if (typeof(T) == typeof(short)) return (short)(object)v;
        if (typeof(T) == typeof(int)) return (int)(object)v;
        return typeof(T) == typeof(float) ? (float)(object)v : (double)(object)v;
    }

    private void Direct<T>(Channel c, ReadOnlySpan<T> src, Span<T> dst) where T : struct
    {
        int na = c.Count[0], nb = c.Count[1], clippings = c.Clippings;
        Span<double> a = c.Coeffs[0].AsSpan(0, na), b = c.Coeffs[1].AsSpan(0, nb), oc = c.Cache[0].AsSpan(0, a.Length), ic = c.Cache[1].AsSpan(0, b.Length);
        double gain = _wet * c.Gain, mix = _mix;
        for (int n = 0; n < src.Length; n++)
        {
            double input = Get(src[n]) * _dry, sum = 0;
            // the delay lines move by one place while they are read
            double v = input;
            for (int x = 0; x < b.Length; x++)
            {
                (v, ic[x]) = (ic[x], v);
                sum += b[x] * ic[x];
            }
            v = 0;
            for (int x = 0; x < a.Length; x++)
            {
                if (x > 0) sum -= a[x] * v;
                (v, oc[x]) = (oc[x], v);
            }
            oc[0] = sum;
            sum *= gain;
            dst[n] = Store<T>(sum * mix + input * (1.0 - mix), ref clippings);
        }
        c.Clippings = clippings;
    }

    private void Serial<T>(Channel c, Span<T> s) where T : struct
    {
        double ig = _dry, gain = _wet * c.Gain, mix = _mix, imix = 1.0 - mix;
        int clippings = c.Clippings;
        for (int i = c.Biquads.Length - 1; i >= 0; i--)
        {
            var q = c.Biquads[i];
            double a1 = -q.A1, a2 = -q.A2, b0 = q.B0, b1 = q.B1, b2 = q.B2, w1 = q.W1, w2 = q.W2;
            for (int n = 0; n < s.Length; n++)
            {
                double i0 = ig * Get(s[n]), o0 = i0 * b0 + w1;
                w1 = b1 * i0 + w2 + a1 * o0;
                w2 = b2 * i0 + a2 * o0;
                o0 *= gain;
                s[n] = Store<T>(o0 * mix + imix * i0, ref clippings);
            }
            (c.Biquads[i].W1, c.Biquads[i].W2) = (w1, w2);
        }
        c.Clippings = clippings;
    }

    private void Parallel<T>(Channel c, ReadOnlySpan<T> src, Span<T> dst) where T : struct
    {
        double ig = _dry, gain = _wet * c.Gain, mix = _mix, imix = 1.0 - mix;
        int clippings = c.Clippings;
        dst = dst[..src.Length];
        dst.Clear();
        for (int i = 0; i < c.Biquads.Length; i++)
        {
            var q = c.Biquads[i];
            double a1 = -q.A1, a2 = -q.A2, b1 = q.B1, b2 = q.B2, w1 = q.W1, w2 = q.W2;
            for (int n = 0; n < src.Length; n++)
            {
                double i0 = ig * Get(src[n]), o0 = w1;
                w1 = b1 * i0 + w2 + a1 * o0;
                w2 = b2 * i0 + a2 * o0;
                dst[n] = Store<T>(o0 * gain + Get(dst[n]), ref clippings);
            }
            (c.Biquads[i].W1, c.Biquads[i].W2) = (w1, w2);
        }
        for (int n = 0; n < src.Length; n++)
        {
            double x = Get(src[n]);
            T d = Convert<T>(Get(dst[n]) + c.Fir * x);
            dst[n] = Convert<T>(Get(d) * mix + imix * x);
        }
        c.Clippings = clippings;
    }

    private void Ladder<T>(Channel c, Span<T> s) where T : struct
    {
        int stages = c.Count[1], clippings = c.Clippings;
        Span<double> x = c.Cache[0], v = c.Coeffs[0].AsSpan(0, stages + 1), k = c.Coeffs[1].AsSpan(0, stages);
        double gain = _wet * c.Gain, mix = _mix;
        for (int n = 0; n < s.Length; n++)
        {
            double input = Get(s[n]) * _dry, output = 0, n1 = input;
            for (int i = k.Length - 1; i >= 0; i--)
            {
                n1 -= k[i] * x[i];
                double p = n1 * k[i] + x[i];
                output += p * v[i + 1];
                x[i] = p;
            }
            output += n1 * v[0];
            x[..stages].CopyTo(x[1..]);
            x[0] = n1;
            output *= gain;
            s[n] = Store<T>(output * mix + input * (1.0 - mix), ref clippings);
        }
        c.Clippings = clippings;
    }

    private void Process<T>(Frame f, Samples<T> s, Samples<T> d) where T : struct
    {
        s.Load(f);
        if (_process == 2) d.AllocLike(s);
        for (int i = 0; i < _iir.Length; i++)
        {
            var c = _iir[i];
            var x = s.Span(i);
            if (_format == Lattice) Ladder(c, x);
            else if (_process == 0) Direct<T>(c, x, x);
            else if (_process == 1) Serial(c, x);
            else Parallel<T>(c, x, d.Span(i));
            if (c.Clippings > 0) Warn($"Channel {i} clipping {c.Clippings} times. Please reduce gain.");
            c.Clippings = 0;
        }
        if (_video is not null)
        {
            long pts = f.Pts == FFConst.NoPts ? f.Pts : Rescale(f.Pts, In.TimeBase, Outputs[1]!.TimeBase);
            if (pts > _video.Pts)
            {
                _video.Pts = pts;
                Send(1, Clone(_video));
            }
        }
        Send(f, _process == 2 ? d : s);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (f.SampleFormat == SampleFormat.DblP) Process(f, _dbl, _ddbl);
        else if (f.SampleFormat == SampleFormat.FltP) Process(f, _flt, _dflt);
        else if (f.SampleFormat == SampleFormat.S32P) Process(f, _s32, _d32);
        else Process(f, _s16, _d16);
    }

    // ----- picture of the frequency response -----

    private void Response(double w, Channel c, out double magnitude, out double phase)
    {
        double[] b = c.Coeffs[0], a = c.Coeffs[1];
        int nb = c.Count[0], na = c.Count[1];
        if (_format == Transfer)
        {
            double realz = 0, realp = 0, imagz = 0, imagp = 0;
            for (int x = 0; x < na; x++)
            {
                realz += Math.Cos(-x * w) * a[x];
                imagz += Math.Sin(-x * w) * a[x];
            }
            for (int x = 0; x < nb; x++)
            {
                realp += Math.Cos(-x * w) * b[x];
                imagp += Math.Sin(-x * w) * b[x];
            }
            double div = realp * realp + imagp * imagp, real = (realz * realp + imagz * imagp) / div, imag = (imagz * realp - imagp * realz) / div;
            (magnitude, phase) = (CMath.Hypot(real, imag), Math.Atan2(imag, real));
            return;
        }
        double p = 1, z = 1, acc = 0, cos = Math.Cos(w), sin = Math.Sin(w);
        for (int x = 0; x < na; x++)
        {
            z *= CMath.Hypot(cos - a[2 * x], sin - a[2 * x + 1]);
            acc += Math.Atan2(sin - a[2 * x + 1], cos - a[2 * x]);
        }
        for (int x = 0; x < nb; x++)
        {
            p *= CMath.Hypot(cos - b[2 * x], sin - b[2 * x + 1]);
            acc -= Math.Atan2(sin - b[2 * x + 1], cos - b[2 * x]);
        }
        (magnitude, phase) = (z / p, acc);
    }

    private void Draw(Link link)
    {
        int w = _width, h = _height;
        if (w < 2) throw SharpFFException.InvalidArgument("aiir: picture too small");
        double[] mag = new double[w], phase = new double[w], temp = new double[w], delay = new double[w];
        double min = double.MaxValue, max = double.MinValue, minDelay = min, maxDelay = max;
        var c = _iir[Math.Clamp(Options.I("channel"), 0, _iir.Length - 1)];
        for (int i = 0; i < w; i++)
        {
            Response(i * Math.PI / (w - 1), c, out double m, out phase[i]);
            mag[i] = c.Gain * m;
            min = FMath<double>.Min(min, mag[i]);
            max = FMath<double>.Max(max, mag[i]);
        }
        for (int i = 0; i < w - 1; i++)
        {
            double d = phase[i] - phase[i + 1];
            temp[i + 1] = Math.Ceiling(Math.Abs(d) / (2.0 * Math.PI)) * 2.0 * Math.PI * ((d > Math.PI ? 1 : 0) - (d < -Math.PI ? 1 : 0));
        }
        double minPhase = phase[0], maxPhase = phase[0];
        for (int i = 1; i < w; i++)
        {
            temp[i] += temp[i - 1];
            phase[i] += temp[i];
            minPhase = FMath<double>.Min(minPhase, phase[i]);
            maxPhase = FMath<double>.Max(maxPhase, phase[i]);
        }
        for (int i = 0; i < w - 1; i++)
        {
            delay[i + 1] = -(phase[i] - phase[i + 1]) / (w / (double)In.SampleRate);
            minDelay = FMath<double>.Min(minDelay, delay[i + 1]);
            maxDelay = FMath<double>.Max(maxDelay, delay[i + 1]);
        }
        delay[0] = delay[1];
        var f = _video = NewVideo(link);
        f.Pts = FFConst.NoPts;
        f.SampleAspectRatio = new(0, 1); // C allocates the picture before it sets the ratio of the link
        for (int y = 0; y < h; y++) f.Row(0, y, 4 * w).Clear();
        Span<int> prev = [-1, -1, -1], cur = stackalloc int[3];
        ReadOnlySpan<uint> colors = [0xFFFF00FF, 0xFF00FF00, 0xFF00FFFF];
        for (int i = 0; i < w; i++)
        {
            cur[0] = CMath.ToInt(mag[i] / max * (h - 1));
            cur[1] = CMath.ToInt((phase[i] - minPhase) / (maxPhase - minPhase) * (h - 1));
            cur[2] = CMath.ToInt((delay[i] - minDelay) / (maxDelay - minDelay) * (h - 1));
            for (int k = 0; k < 3; k++)
            {
                cur[k] = h - 1 - Math.Clamp(cur[k], 0, h - 1);
                if (prev[k] < 0) prev[k] = cur[k];
                Line(f, i, cur[k], Math.Max(i - 1, 0), prev[k], colors[k]);
                prev[k] = cur[k];
            }
        }
        if (w <= 400 || h <= 100) return;
        ReadOnlySpan<double> values = [max, min, maxPhase, minPhase, maxDelay, minDelay];
        string[] names = ["Max Magnitude:", "Min Magnitude:", "Max Phase:", "Min Phase:", "Max Delay:", "Min Delay:"];
        for (int i = 0; i < 6; i++)
        {
            Text(f, 2, 2 + 10 * i, names[i]);
            string s = CFormat.F(values[i], 2);
            Text(f, (i < 4 ? 15 : 11) * 8 + 2, 2 + 10 * i, s.Length > 31 ? s[..31] : s);
        }
    }

    private static void Pixel(Frame f, int x, int y, uint color)
    {
        if ((uint)x < (uint)f.Width && (uint)y < (uint)f.Height) BinaryPrimitives.WriteUInt32LittleEndian(f.Row(0, y, 4 * f.Width)[(4 * x)..], color);
    }

    private static void Line(Frame f, int x0, int y0, int x1, int y1, uint color)
    {
        int dx = Math.Abs(x1 - x0), dy = Math.Abs(y1 - y0), sy = y0 < y1 ? 1 : -1, err = (dx > dy ? dx : -dy) / 2;
        while (true)
        {
            Pixel(f, x0, y0, color);
            if (x0 == x1 && y0 == y1) return;
            int e = err;
            if (e > -dx)
            {
                err -= dy;
                x0--;
            }
            if (e < dy)
            {
                err += dx;
                y0 += sy;
            }
        }
    }

    private static void Text(Frame f, int x, int y, string s)
    {
        for (int i = 0; i < s.Length; i++)
            for (int cy = 0; cy < 8; cy++)
                for (int cx = 0; cx < 8; cx++)
                    if ((VgaFont.Cga[(s[i] & 255) * 8 + cy] & 0x80 >> cx) != 0) Pixel(f, x + i * 8 + cx, y + cy, 0xDDDDDDDD);
    }

    public override void Dispose()
    {
        if (_video is not null) Graph.Recycle(_video);
        _video = null;
    }
}
