// Port of libavfilter/avf_showcqt.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.SwScale;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Filter;

public sealed class ShowCqtFilter : ActivateFilter
{
    private const double BaseFrequency = 20.01523126408007475, EndFrequency = 20495.59681441799654;

    private readonly record struct Coefficients(int Start, float[] Values);
    private readonly record struct Color(float X, float Y, float Z);

    private int _w, _h, _barH, _axisH, _sonoH, _perPixel, _length, _fftLength, _space;
    private PixelFormat _format;
    private double[] _frequencies = [];
    private Coefficients[] _coefficients = [];
    private float[] _data = [], _in = [], _out = [], _result = [], _attack = [], _heights = [], _inverse = [], _sonoVolume = [], _barVolume = [];
    private Color[] _colors = [];
    private readonly float[] _scheme = new float[6], _matrix = new float[9];
    private ExactFft<float>? _fft;
    private Frame? _axis, _sono;
    private readonly Samples<float> _samples = new();
    private int _sonoCount, _sonoIndex, _fill, _fillMax, _fraction, _step;
    private Rational _stepFraction, _rate;
    private long _next;

    public ShowCqtFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Video]);

    protected internal override void Init()
    {
        (_w, _h) = ParseUtils.VideoSize(Options.Str("size"));
        if (!Options.B("fullhd"))
        {
            Log.Warn($"[{Instance} @ 0x0] fullhd option is deprecated, use size/s option instead.");
            if (_w != 1920 || _h != 1080) throw SharpFFException.InvalidArgument("fullhd set to 0 but with custom dimension");
            (_w, _h) = (960, 540);
        }
        (_barH, _axisH, _sonoH) = (Options.I("bar_h"), Options.I("axis_h"), Options.I("sono_h"));
        if (_axisH < 0)
        {
            _axisH = _w / 60;
            if ((_axisH & 1) != 0) _axisH++;
            if (_barH >= 0 && _sonoH >= 0) _axisH = _h - _barH - _sonoH;
            if (_barH >= 0 && _sonoH < 0) _axisH = Math.Min(_axisH, _h - _barH);
            if (_barH < 0 && _sonoH >= 0) _axisH = Math.Min(_axisH, _h - _sonoH);
        }
        if (_barH < 0)
        {
            _barH = (_h - _axisH) / 2;
            if ((_barH & 1) != 0) _barH--;
            if (_sonoH >= 0) _barH = _h - _sonoH - _axisH;
        }
        if (_sonoH < 0) _sonoH = _h - _axisH - _barH;
        if (((_w | _h | _barH | _axisH | _sonoH) & 1) != 0 || _barH < 0 || _axisH < 0 || _sonoH < 0 || _barH > _h || _axisH > _h || _sonoH > _h
            || _barH + _axisH + _sonoH != _h) throw SharpFFException.InvalidArgument("invalid dimension.");
        _perPixel = Options.I("fcount");
        if (_perPixel == 0) do _perPixel++; while (_perPixel * _w < 1920 && _perPixel < 10);
        InitMatrix();
        var parts = Options.Str("cscheme").Split('|');
        if (parts.Length != 6) throw SharpFFException.InvalidArgument("invalid cscheme.");
        for (int i = 0; i < 6; i++)
        {
            string p = parts[i].Trim();
            double v = Expr.Strtod(p, out int used);
            _scheme[i] = (float)v;
            if (used == 0 || used != p.Length || !(_scheme[i] is >= 0 and <= 1)) throw SharpFFException.InvalidArgument("invalid cscheme.");
        }
    }

    private void InitMatrix()
    {
        double kr, kb;
        _space = Options.I("csp");
        switch (_space)
        {
            case 1: (kr, kb) = (0.2126, 0.0722); break;
            case 4: (kr, kb) = (0.30, 0.11); break;
            case 7: (kr, kb) = (0.212, 0.087); break;
            case 9: (kr, kb) = (0.2627, 0.0593); break;
            default:
                if (_space is not (2 or 5 or 6))
                {
                    Log.Warn($"[{Instance} @ 0x0] unsupported colorspace, setting it to unspecified.");
                    _space = 2;
                }
                (kr, kb) = (0.299, 0.114);
                break;
        }
        double kg = 1.0 - kr - kb;
        ReadOnlySpan<double> m = [219.0 * kr, 219.0 * kg, 219.0 * kb, -112.0 * kr / (1.0 - kb), -112.0 * kg / (1.0 - kb), 112.0, 112.0, -112.0 * kg / (1.0 - kr), -112.0 * kb / (1.0 - kr)];
        for (int i = 0; i < 9; i++) _matrix[i] = (float)m[i];
    }

    protected internal override void QueryFormats()
    {
        In.In.Formats = ValueSet<int>.Of((int)SampleFormat.Flt);
        In.In.Layouts = ValueSet<ChannelLayout>.Of(ChannelLayout.Stereo, ChannelLayout.FromMask(0x60000000));
        Out.Out.Formats = ValueSet<int>.Of((int)PixelFormat.Yuv420p, (int)PixelFormat.Yuv422p, (int)PixelFormat.Yuv444p, (int)PixelFormat.Rgb24);
    }

    private static double[] Table(double from, double to, int n)
    {
        double a = Math.Log(from), b = Math.Log(to), inverse = 1.0 / n;
        var r = new double[n];
        for (int x = 0; x < n; x++) r[x] = Math.Exp(a + (x + 0.5) * (b - a) * inverse);
        return r;
    }

    private double Limit(string name, double v, double min, double max, double nan, int index)
    {
        string? text = double.IsNaN(v) ? "is nan" : v < min ? "is too low" : v > max ? "it too high" : null;
        if (text is null) return v;
        double r = double.IsNaN(v) ? nan : v < min ? min : max;
        Log.Warn($"[{Instance} @ 0x0] [{index}] {name} {text}{(double.IsNaN(v) ? "" : $" ({CFormat.G(v)})")}, setting it to {CFormat.G(r)}.");
        return r;
    }

    private static double AWeighting(double f) => 12200.0 * 12200.0 * (f * f * f * f) / ((f * f + 20.6 * 20.6) * (f * f + 12200.0 * 12200.0) * Math.Sqrt((f * f + 107.7 * 107.7) * (f * f + 737.9 * 737.9)));
    private static double BWeighting(double f) => 12200.0 * 12200.0 * (f * f * f) / ((f * f + 20.6 * 20.6) * (f * f + 12200.0 * 12200.0) * Math.Sqrt(f * f + 158.5 * 158.5));
    private static double CWeighting(double f) => 12200.0 * 12200.0 * (f * f) / ((f * f + 20.6 * 20.6) * (f * f + 12200.0 * 12200.0));

    private void InitVolume(double clamp)
    {
        (string, Func<double, double>)[] functions = [("a_weighting", AWeighting), ("b_weighting", BWeighting), ("c_weighting", CWeighting)];
        var sono = Expr.Parse(Options.Str("sono_v"), ["timeclamp", "tc", "frequency", "freq", "f", "bar_v"], functions);
        var bar = Expr.Parse(Options.Str("bar_v"), ["timeclamp", "tc", "frequency", "freq", "f", "sono_v"], functions);
        (_sonoVolume, _barVolume) = (new float[_length], new float[_length]);
        Span<double> v = stackalloc double[6];
        for (int x = 0; x < _length; x++)
        {
            v[0] = v[1] = clamp;
            v[2] = v[3] = v[4] = _frequencies[x];
            v[5] = 0;
            v[5] = Limit("sono_v", sono.Eval(v), 0, 100, 0, x);
            double vol = v[5] = Limit("bar_v", bar.Eval(v), 0, 100, 0, x);
            _barVolume[x] = (float)(vol * vol);
            vol = Limit("sono_v", sono.Eval(v), 0, 100, 0, x);
            _sonoVolume[x] = (float)(vol * vol);
        }
    }

    private static double Window(double y) => 0.355768 + 0.487396 * Math.Cos(y) + 0.144232 * Math.Cos(2 * y) + 0.012604 * Math.Cos(3 * y);

    private void InitTransform(double clamp, int rate)
    {
        var expr = Expr.Parse(Options.Str("tlength"), ["timeclamp", "tc", "frequency", "freq", "f"]);
        _coefficients = new Coefficients[_length];
        Array.Fill(_coefficients, new(0, []));
        Span<double> v = stackalloc double[5];
        v[0] = v[1] = clamp;
        for (int k = 0; k < _length; k++)
        {
            double f = v[2] = v[3] = v[4] = _frequencies[k];
            if (f > 0.5 * rate) continue;
            double time = Limit("tlength", expr.Eval(v), 0.001, clamp, clamp, k), length = 8.0 * _fftLength / (time * rate), center = f * _fftLength / rate;
            int start = (int)Math.Max(0, Math.Ceiling(center - 0.5 * length)), end = (int)Math.Min(_fftLength, Math.Floor(center + 0.5 * length));
            // The length is a multiple of eight for the vector loop.
            var w = new float[MathUtil.Align(Math.Max(0, end - start + 1), 8)];
            for (int x = start; x <= end; x++) w[x - start] = (float)(Window(2.0 * Math.PI * (x - center) * (1.0 / length)) * (((x & 1) != 0 ? -1 : 1) * (1.0 / _fftLength)));
            _coefficients[k] = new(start, w);
        }
    }

    protected internal override void ConfigureOutput(Link link)
    {
        int rate = In.SampleRate;
        double clamp = Options.D("timeclamp"), attack = Options.D("attack");
        _format = link.PixelFormat;
        _rate = ParseUtils.VideoRate(Options.Str("fps"));
        (link.Width, link.Height, link.Sar, link.FrameRate, link.TimeBase) = (_w, _h, new(1, 1), _rate, _rate.Invert());
        _length = _w * _perPixel;
        _frequencies = Table(Options.D("basefreq"), Options.D("endfreq"), _length);
        InitVolume(clamp);
        _fftLength = 1 << (int)Math.Max(Math.Ceiling(Math.Log2(rate * clamp)), 4);
        _fft = new(_fftLength);
        _data = new float[2 * _fftLength];
        _in = new float[2 * _fftLength];
        _out = new float[2 * _fftLength + 128];
        _result = new float[2 * _length];
        _fillMax = _fftLength / 2;
        if (attack > 0)
        {
            _fillMax = (int)Math.Min(_fillMax, Math.Ceiling(rate * attack));
            _attack = new float[_fillMax];
            for (int k = 0; k < _fillMax; k++) _attack[k] = (float)Window(Math.PI * k / (rate * attack));
        }
        InitTransform(clamp, rate);
        if (_axisH > 0) _axis = CreateAxis();
        if (_sonoH > 0) _sono = Empty(_format == PixelFormat.Yuv420p ? PixelFormat.Yuv422p : _format, _w, _sonoH);
        (_heights, _inverse, _colors) = (new float[_length], new float[_w], new Color[_w]);
        _fill = _fillMax;
        var step = new Rational(rate, Options.I("count")) / _rate;
        _step = step.Num / step.Den;
        _stepFraction = new(step.Num % step.Den, step.Den);
        if (_step < 1 && _stepFraction.Num == 0) throw SharpFFException.InvalidArgument("showcqt: the frame rate is too high");
    }

    private static Frame Empty(PixelFormat format, int w, int h)
    {
        var f = new Frame();
        f.AllocVideo(format, w, h);
        bool rgb = format is PixelFormat.Rgb24 or PixelFormat.Rgba;
        for (int p = 0; p < f.PlaneCount; p++) f.Data(p).Fill((byte)(rgb || p == 3 ? 0 : p == 0 ? 16 : 128));
        return f;
    }

    private PixelFormat AxisFormat => _format == PixelFormat.Rgb24 ? PixelFormat.Rgba : PixelFormat.Yuva444p;

    private Frame CreateAxis()
    {
        if (!Options.B("axis")) return Empty(AxisFormat, _w, _axisH);
        if (Options.Str("axisfile") is { Length: > 0 } file)
        {
            try
            {
                using var image = FilterGraph.LoadImage(file);
                return ScaleAxis(image, image.Width, image.Height);
            }
            catch (SharpFFException e)
            {
                Log.Error(e.Message);
                Log.Warn($"[{Instance} @ 0x0] loading axis image failed, fallback to font rendering.");
            }
        }
        if (Options.Str("fontfile").Length > 0) Log.Warn($"[{Instance} @ 0x0] freetype is not available, ignoring fontfile option.");
        if (Options.Str("font").Length > 0) Log.Warn($"[{Instance} @ 0x0] fontconfig is not available, ignoring font option.");
        if (Options.D("basefreq") == BaseFrequency && Options.D("endfreq") == EndFrequency)
        {
            using var text = DrawText();
            return ScaleAxis(text, text.Width, text.Height);
        }
        Log.Warn($"[{Instance} @ 0x0] font axis rendering is not implemented in non-default frequency range, please use axisfile option instead.");
        Log.Warn($"[{Instance} @ 0x0] loading axis font failed, disable text drawing.");
        return Empty(AxisFormat, _w, _axisH);
    }

    private Frame ScaleAxis(Frame s, int w, int h)
    {
        var d = Empty(AxisFormat, _w, _axisH);
        using var scaler = new Scaler(w, h, s.PixelFormat, _w, _axisH, d.PixelFormat);
        scaler.Scale(s, d);
        return d;
    }

    /// <summary>The names of the notes in the built-in font.</summary>
    private Frame DrawText()
    {
        const int w = 960, h = 16;
        const string names = "EF G A BC D ";
        static double Level(double x) => Math.Round(CMath.Clip(x, 0.0, 1.0) * 255.0, MidpointRounding.ToEven);
        var expr = Expr.Parse(Options.Str("fontcolor"), ["timeclamp", "tc", "frequency", "freq", "f"],
            [("midi", static f => Math.Log2(f / 440.0) * 12.0 + 69.0), ("r", static x => Level(x) * 65536), ("g", static x => Level(x) * 256), ("b", static x => Level(x))]);
        var t = _length == 1920 ? _frequencies : Table(BaseFrequency, EndFrequency, 1920);
        var f = Empty(PixelFormat.Rgba, w, h);
        Span<double> v = stackalloc double[5];
        v[0] = v[1] = Options.D("timeclamp");
        for (int x = 0; x < w; x++)
        {
            v[2] = v[3] = v[4] = t[2 * x];
            int color = CMath.ToInt(expr.Eval(v)), bit = 0x80 >> (x % 96 & 7), c = names[x % 96 / 8] * 16;
            for (int y = 0; y < h; y++)
            {
                var p = f.Row(0, y, 4 * w).Slice(4 * x, 4);
                (p[0], p[1], p[2], p[3]) = ((byte)(color >> 16), (byte)(color >> 8), (byte)color, (byte)((VgaFont.Vga16[c + y] & bit) != 0 ? 255 : 0));
            }
        }
        return f;
    }

    /// <summary>cqt_calc: the powers of the left and right channel per frequency.</summary>
    private static void Calculate(Span<float> d, ReadOnlySpan<float> s, Coefficients[] coefficients, int length)
    {
        for (int k = 0; k < coefficients.Length; k++)
        {
            var (start, u) = coefficients[k];
            float ar = 0, ai = 0, br = 0, bi = 0;
            int x = 0, last = 2 * (length - start) + 2;
            if (Vector256.IsHardwareAccelerated && last - 2 * u.Length >= 0)
            {
                Vector256<float> a = default, b = default;
                for (; x <= u.Length - 8; x += 8)
                {
                    var v = Vector256.Create<float>(u.AsSpan(x, 8));
                    Vector256<float> l = Vector256.Shuffle(v, Vector256.Create(0, 0, 1, 1, 2, 2, 3, 3)), h = Vector256.Shuffle(v, Vector256.Create(4, 4, 5, 5, 6, 6, 7, 7));
                    var i = s.Slice(2 * (start + x), 16);
                    var j = s.Slice(last - 2 * x - 16, 16);
                    a = Vector256.MultiplyAddEstimate(l, Vector256.Create(i), a);
                    a = Vector256.MultiplyAddEstimate(h, Vector256.Create(i[8..]), a);
                    b = Vector256.MultiplyAddEstimate(Vector256.Shuffle(l.AsDouble(), Vector256.Create(3L, 2, 1, 0)).AsSingle(), Vector256.Create(j[8..]), b);
                    b = Vector256.MultiplyAddEstimate(Vector256.Shuffle(h.AsDouble(), Vector256.Create(3L, 2, 1, 0)).AsSingle(), Vector256.Create(j), b);
                }
                Vector128<float> p = a.GetLower() + a.GetUpper(), q = b.GetLower() + b.GetUpper();
                (ar, ai, br, bi) = (p[0] + p[2], p[1] + p[3], q[0] + q[2], q[1] + q[3]);
            }
            for (; x < u.Length; x++)
            {
                int i = 2 * (start + x), j = 2 * (length - start - x);
                if (j < 0) break;
                ar += u[x] * s[i];
                ai += u[x] * s[i + 1];
                br += u[x] * s[j];
                bi += u[x] * s[j + 1];
            }
            float lr = ar + br, li = ai - bi, rr = bi + ai, ri = br - ar;
            d[2 * k] = lr * lr + li * li;
            d[2 * k + 1] = rr * rr + ri * ri;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Gamma(float v, float g)
    {
        if (g == 1f) return v;
        if (g == 2f) return MathF.Sqrt(v);
        if (g == 3f) return MathF.Cbrt(v);
        return g == 4f ? MathF.Sqrt(MathF.Sqrt(v)) : MathF.Exp(MathF.Log(v) / g);
    }

    private void Process()
    {
        int w = _w, n = _perPixel;
        float inverse = 1f / n;
        var r = _result;
        if (_sonoCount == 0)
        {
            var h = _heights;
            for (int x = 0; x < h.Length; x++) h[x] = _barVolume[x] * 0.5f * (r[2 * x] + r[2 * x + 1]);
            if (n > 1)
                for (int x = 0; x < w; x++)
                {
                    float sum = 0;
                    for (int i = 0; i < n; i++) sum += h[n * x + i];
                    h[x] = inverse * sum;
                }
            float g = Options.F("bar_g");
            for (int x = 0; x < w; x++)
            {
                h[x] = Gamma(h[x], g);
                _inverse[x] = 1f / (h[x] + 0.0001f);
            }
        }
        for (int x = 0; x < _length; x++)
        {
            r[2 * x] *= _sonoVolume[x];
            r[2 * x + 1] *= _sonoVolume[x];
        }
        float gamma = Options.F("sono_g");
        ReadOnlySpan<float> c = _scheme, m = _matrix;
        bool rgb = _format == PixelFormat.Rgb24;
        for (int x = 0; x < w; x++)
        {
            float re = r[2 * x], im = r[2 * x + 1];
            if (n > 1)
            {
                re = im = 0;
                for (int i = 0; i < n; i++)
                {
                    re += r[2 * (n * x + i)];
                    im += r[2 * (n * x + i) + 1];
                }
                re = inverse * re;
                im = inverse * im;
            }
            float red = Gamma(CMath.FFMin(1f, c[0] * re + c[3] * im), gamma), green = Gamma(CMath.FFMin(1f, c[1] * re + c[4] * im), gamma);
            float blue = Gamma(CMath.FFMin(1f, c[2] * re + c[5] * im), gamma);
            _colors[x] = rgb ? new(255f * red, 255f * green, 255f * blue)
                : new(m[0] * red + m[1] * green + m[2] * blue, m[3] * red + m[4] * green + m[5] * blue, m[6] * red + m[7] * green + m[8] * blue);
        }
    }

    /// <summary>lrintf for small values.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Round(float v) => System.Runtime.Intrinsics.X86.Sse.IsSupported
        ? (byte)System.Runtime.Intrinsics.X86.Sse.ConvertToInt32(Vector128.CreateScalar(v)) : (byte)(int)MathF.Round(v, MidpointRounding.ToEven);

    private void DrawBar(Frame o)
    {
        int w = _w;
        float scale = 1f / _barH, t = Options.F("bar_t"), inverse = 1f / t;
        ReadOnlySpan<float> h = _heights.AsSpan(0, w), rh = _inverse.AsSpan(0, w);
        ReadOnlySpan<Color> c = _colors.AsSpan(0, w);
        bool rgb = _format == PixelFormat.Rgb24, half = _format == PixelFormat.Yuv420p;
        int step = _format == PixelFormat.Yuv444p ? 0 : 1;
        for (int y = 0; y < _barH; y++)
        {
            float ht = (_barH - y) * scale;
            var d0 = o.Row(0, y, rgb ? 3 * w : w);
            if (rgb)
            {
                for (int x = 0; x < w; x++, d0 = d0[3..])
                {
                    if (h[x] <= ht)
                    {
                        d0[..3].Clear();
                        continue;
                    }
                    float mul = (h[x] - ht) * rh[x];
                    mul = mul < t ? mul * inverse : 1f;
                    (d0[0], d0[1], d0[2]) = (Round(mul * c[x].X), Round(mul * c[x].Y), Round(mul * c[x].Z));
                }
                continue;
            }
            bool chroma = !half || (y & 1) == 0;
            Span<byte> d1 = chroma ? o.Row(1, half ? y / 2 : y, w >> step) : default, d2 = chroma ? o.Row(2, half ? y / 2 : y, w >> step) : default;
            for (int x = 0; x < w; x++)
            {
                bool two = chroma && (x & step) == 0;
                if (h[x] <= ht)
                {
                    d0[x] = 16;
                    if (two) d1[x >> step] = d2[x >> step] = 128;
                    continue;
                }
                float mul = (h[x] - ht) * rh[x];
                mul = mul < t ? mul * inverse : 1f;
                d0[x] = Round(mul * c[x].X + 16f);
                if (two) (d1[x >> step], d2[x >> step]) = (Round(mul * c[x].Y + 128f), Round(mul * c[x].Z + 128f));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Blend(byte axis, byte alpha, float color)
    {
        if (alpha == 0) return Round(color);
        if (alpha == 255) return axis;
        float a = 1f / 255f * alpha;
        return Round(a * axis + (1f - a) * color);
    }

    private void DrawAxis(Frame o)
    {
        int w = _w;
        var axis = _axis!;
        ReadOnlySpan<Color> c = _colors.AsSpan(0, w);
        for (int y = 0; y < _axisH; y++)
        {
            if (_format == PixelFormat.Rgb24)
            {
                var d = o.Row(0, _barH + y, 3 * w);
                ReadOnlySpan<byte> s = axis.Row(0, y, 4 * w);
                for (int x = 0; x < w; x++, d = d[3..], s = s[4..])
                    (d[0], d[1], d[2]) = (Blend(s[0], s[3], c[x].X), Blend(s[1], s[3], c[x].Y), Blend(s[2], s[3], c[x].Z));
                continue;
            }
            Span<byte> dy = o.Row(0, _barH + y, w);
            ReadOnlySpan<byte> sy = axis.Row(0, y, w), su = axis.Row(1, y, w), sv = axis.Row(2, y, w), sa = axis.Row(3, y, w);
            for (int x = 0; x < w; x++) dy[x] = Blend(sy[x], sa[x], c[x].X + 16f);
            if (_format == PixelFormat.Yuv444p)
            {
                Span<byte> d1 = o.Row(1, _barH + y, w), d2 = o.Row(2, _barH + y, w);
                for (int x = 0; x < w; x++) (d1[x], d2[x]) = (Blend(su[x], sa[x], c[x].Y + 128f), Blend(sv[x], sa[x], c[x].Z + 128f));
                continue;
            }
            bool half = _format == PixelFormat.Yuv420p;
            if (half && (y & 1) != 0) continue;
            int line = half ? (_barH + y) / 2 : _barH + y, next = half ? y + 1 : y;
            Span<byte> du = o.Row(1, line, w / 2), dv = o.Row(2, line, w / 2);
            ReadOnlySpan<byte> su2 = axis.Row(1, next, w), sv2 = axis.Row(2, next, w), sa2 = axis.Row(3, next, w);
            for (int x = 0; x < w; x += 2)
            {
                int a = sa[x], b = sa[x + 1], a2 = half ? sa2[x] : a, b2 = half ? sa2[x + 1] : b;
                float u = c[x].Y + 128f, v = c[x].Z + 128f;
                if ((a | b | a2 | b2) == 0) (du[x / 2], dv[x / 2]) = (Round(u), Round(v));
                else if ((a & b & a2 & b2) == 255) (du[x / 2], dv[x / 2]) = (su[x], sv[x]);
                else if (!half)
                {
                    float a0 = 0.5f / 255f * a, a1 = 0.5f / 255f * b, rest = 1f - a0 - a1;
                    du[x / 2] = Round(a0 * su[x] + a1 * su[x + 1] + rest * u);
                    dv[x / 2] = Round(a0 * sv[x] + a1 * sv[x + 1] + rest * v);
                }
                else
                {
                    float a0 = 0.25f / 255f * a, a1 = 0.25f / 255f * b, a3 = 0.25f / 255f * a2, a4 = 0.25f / 255f * b2, rest = 1f - a0 - a1 - a3 - a4;
                    du[x / 2] = Round(a0 * su[x] + a1 * su[x + 1] + a3 * su2[x] + a4 * su2[x + 1] + rest * u);
                    dv[x / 2] = Round(a0 * sv[x] + a1 * sv[x + 1] + a3 * sv2[x] + a4 * sv2[x + 1] + rest * v);
                }
            }
        }
    }

    private void UpdateSono()
    {
        var o = _sono!;
        int w = _w, y = _sonoIndex;
        ReadOnlySpan<Color> c = _colors.AsSpan(0, w);
        if (_format == PixelFormat.Rgb24)
        {
            var d = o.Row(0, y, 3 * w);
            for (int x = 0; x < w; x++, d = d[3..]) (d[0], d[1], d[2]) = (Round(c[x].X), Round(c[x].Y), Round(c[x].Z));
            return;
        }
        int step = _format == PixelFormat.Yuv444p ? 0 : 1;
        Span<byte> d0 = o.Row(0, y, w), d1 = o.Row(1, y, w >> step), d2 = o.Row(2, y, w >> step);
        for (int x = 0; x < w; x++) d0[x] = Round(c[x].X + 16f);
        for (int x = 0; x < w; x += 1 + step) (d1[x >> step], d2[x >> step]) = (Round(c[x].Y + 128f), Round(c[x].Z + 128f));
    }

    private void DrawSono(Frame o)
    {
        int offset = _barH + _axisH, h = _sonoH;
        var s = _sono!;
        for (int p = 0; p < s.PlaneCount; p++)
        {
            int bytes = p == 0 ? _format == PixelFormat.Rgb24 ? 3 * _w : _w : _format == PixelFormat.Yuv444p ? _w : _w / 2, half = p > 0 && _format == PixelFormat.Yuv420p ? 1 : 0;
            for (int y = 0; y < h; y += 1 + half) s.Row(p, (_sonoIndex + y) % h, bytes).CopyTo(o.Row(p, offset + y >> half, bytes));
        }
    }

    /// <summary>plot_cqt; returns the picture when one is due.</summary>
    private Frame? Plot()
    {
        _data.CopyTo(_in, 0);
        for (int k = 0; k < _attack.Length; k++)
        {
            _in[_fftLength + 2 * k] *= _attack[k];
            _in[_fftLength + 2 * k + 1] *= _attack[k];
        }
        _fft!.Transform(_in, _out.AsSpan(0, 2 * _fftLength));
        Calculate(_result, _out, _coefficients, _fftLength);
        Process();
        if (_sonoH > 0) UpdateSono();
        Frame? o = null;
        if (_sonoCount == 0)
        {
            o = NewVideo(Out);
            (o.ColorRange, o.ColorSpace) = (ColorRange.Mpeg, _space);
            if (_barH > 0) DrawBar(o);
            if (_axisH > 0) DrawAxis(o);
            if (_sonoH > 0) DrawSono(o);
            o.Duration = 1;
        }
        _sonoCount = (_sonoCount + 1) % Options.I("count");
        if (_sonoH > 0) _sonoIndex = (_sonoIndex + _sonoH - 1) % _sonoH;
        return o;
    }

    private int NextStep => _step + (_stepFraction.Num + _fraction) / _stepFraction.Den;

    /// <summary>Moves the samples on by a step, which is returned.</summary>
    private int Shift()
    {
        int step = NextStep, end = _fftLength / 2 + _fillMax;
        _fraction = (_stepFraction.Num + _fraction) % _stepFraction.Den;
        if (step < end) _data.AsSpan(2 * step, 2 * (end - step)).CopyTo(_data);
        return step;
    }

    private void Take(Frame f)
    {
        var s = _samples.Load(f).Span(0);
        int count = f.SampleCount, left = count, end = _fftLength / 2 + _fillMax;
        while (left > 0)
        {
            int i = count - left, j = end - _fill, n = Math.Min(left, _fill), skip = Math.Max(0, -j);
            if (n > skip) s.Slice(2 * (i + skip), 2 * (n - skip)).CopyTo(_data.AsSpan(2 * (j + skip)));
            left -= n;
            if (n < _fill)
            {
                _fill -= n;
                break;
            }
            if (Plot() is { } o)
            {
                long pts = MathUtil.RescaleQ(count - left - _fillMax, new(1, In.SampleRate), In.TimeBase);
                o.Pts = f.Pts == FFConst.NoPts ? f.Pts : Rescale(f.Pts + pts, In.TimeBase, Out.TimeBase);
                Send(0, o);
            }
            _fill = Shift();
        }
    }

    private void Finish()
    {
        while (_fill < _fillMax)
        {
            _data.AsSpan(_fftLength + 2 * (_fillMax - _fill), 2 * _fill).Clear();
            var o = Plot();
            _fill += Shift();
            _next++;
            if (o is null) continue;
            o.Pts = _next;
            Send(0, o);
            return;
        }
    }

    protected override bool Activate()
    {
        if (TakeSamples(0, Math.Max(1, NextStep)) is { } f)
        {
            Take(f);
            Graph.Recycle(f);
            return true;
        }
        if (!Ended(0, out long pts)) return false;
        _next = Rescale(pts, In.TimeBase, Out.TimeBase);
        Finish();
        SendEof(0, _next);
        return true;
    }

    public override void Dispose()
    {
        base.Dispose();
        _axis?.Dispose();
        _sono?.Dispose();
    }
}
