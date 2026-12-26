// Port of libswresample/dither.c and dither_template.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.SwResample;

/// <summary>DitherContext: noise generation and noise shaping before the output conversion.</summary>
internal sealed class Dither<T, TOps> where T : unmanaged where TOps : ISampleOps<T>
{
    private const int MaxTaps = 20, MinNoise = 1 << 16;
    private readonly DitherMethod _method;
    private readonly float _noiseScale, _nsScale, _nsScale1;
    private readonly int _taps;
    private readonly float[] _coeffs = new float[MaxTaps + 3];
    private readonly float[][] _errors;
    private readonly T[][] _noise;
    private readonly float[][] _noiseF;
    private int _nsPos, _pos, _count;

    /// <summary>swri_dither_init; returns null when no dithering is needed.</summary>
    public static Dither<T, TOps>? Create(ResamplerOptions o, SampleFormat outFmt, SampleFormat inFmt, int outRate, int channels)
    {
        var method = o.Dither;
        if (method is > DitherMethod.TriangularHighpass and <= DitherMethod.NoiseShaping or < 0 or > DitherMethod.HighShibata) throw SharpFFException.InvalidArgument("invalid dither method");
        (outFmt, inFmt) = (outFmt.ToPacked(), inFmt.ToPacked());
        double scale = (inFmt, outFmt) switch
        {
            (SampleFormat.Flt or SampleFormat.Dbl, SampleFormat.S32) => 1.0 / (1L << 31),
            (SampleFormat.Flt or SampleFormat.Dbl, SampleFormat.S16) => 1.0 / (1L << 15),
            (SampleFormat.Flt or SampleFormat.Dbl, SampleFormat.U8) => 1.0 / (1L << 7),
            (SampleFormat.S32, SampleFormat.S32) when (o.OutputSampleBits & 31) != 0 => 1,
            (SampleFormat.S32, SampleFormat.S16) => 1 << 16,
            (SampleFormat.S32, SampleFormat.U8) => 1 << 24,
            (SampleFormat.S16, SampleFormat.U8) => 1 << 8,
            _ => 0,
        };
        scale *= o.DitherScale;
        if (outFmt == SampleFormat.S32 && o.OutputSampleBits != 0) scale *= 1 << (32 - o.OutputSampleBits);
        return scale == 0 || method == DitherMethod.None ? null : new(method, scale, outFmt, outRate, channels);
    }

    private Dither(DitherMethod method, double scale, SampleFormat outFmt, int outRate, int channels)
    {
        _noiseScale = _nsScale = (float)scale;
        _nsScale1 = (float)(1 / scale);
        bool found = false;
        foreach (var f in NoiseShapingData.Filters)
        {
            if (Math.Abs(outRate - f.Rate) * 20L > f.Rate || f.Method != method) continue;
            _taps = f.Taps;
            for (int j = 0; j < _taps; j++) _coeffs[j] = (float)f.Coefs[j];
            _nsScale1 = (float)(_nsScale1 * (1 - Math.Exp(f.GainCb * Math.Log(10) * 0.005) * 2 / (1 << (8 * outFmt.BytesPerSample))));
            found = true;
            break;
        }
        if (!found && method > DitherMethod.NoiseShaping) method = DitherMethod.TriangularHighpass;
        _method = method;
        if (method > DitherMethod.NoiseShaping) _noiseScale = 1;
        _noise = new T[channels][];
        _noiseF = new float[channels][];
        _errors = new float[channels][];
        for (int c = 0; c < channels; c++) _errors[c] = new float[2 * MaxTaps];
    }

    public void Apply(Channel<T>[] ch, int count)
    {
        bool shaping = _method > DitherMethod.NoiseShaping;
        int want = Math.Max(count, MinNoise);
        if (_count < want)
        {
            _count = want * 2;
            for (int c = 0; c < _noise.Length; c++)
            {
                uint seed = (uint)((12345678913579UL * (uint)c + 3141592) % 2718281828U);
                if (shaping) Generate(_noiseF[c] = new float[_count], seed, static v => (float)v);
                else Generate(_noise[c] = new T[_count], seed, TOps.FromDouble);
            }
        }
        if (_pos + count > _count) _pos = 0;
        if (shaping) Shape(ch, count);
        else for (int c = 0; c < _noise.Length; c++) TOps.AddNoise(ch[c].Span(count), _noise[c].AsSpan(_pos, count));
        _pos += count;
    }

    /// <summary>swri_get_dither.</summary>
    private void Generate<TNoise>(TNoise[] dst, uint seed, Func<double, TNoise> convert)
    {
        double scale = _noiseScale;
        var tmp = new double[dst.Length + 2];
        for (int i = 0; i < tmp.Length; i++)
        {
            double v;
            seed = seed * 1664525 + 1013904223;
            if (_method == DitherMethod.Rectangular) v = (double)seed / uint.MaxValue - 0.5;
            else
            {
                v = (double)seed / uint.MaxValue;
                seed = seed * 1664525 + 1013904223;
                v -= (double)seed / uint.MaxValue;
            }
            tmp[i] = v;
        }
        double sqrt6 = Math.Sqrt(6);
        for (int i = 0; i < dst.Length; i++)
        {
            double v = _method == DitherMethod.TriangularHighpass ? (-tmp[i] + 2 * tmp[i + 1] - tmp[i + 2]) / sqrt6 : tmp[i];
            dst[i] = convert(v * scale);
        }
    }

    /// <summary>swri_noise_shaping_*.</summary>
    private void Shape(Channel<T>[] chans, int count)
    {
        int pos = _nsPos, taps = _taps;
        float s = _nsScale, s1 = _nsScale1;
        bool single = typeof(T) == typeof(float);
        double min = typeof(T) == typeof(short) ? short.MinValue : typeof(T) == typeof(int) ? int.MinValue : double.NegativeInfinity;
        double max = typeof(T) == typeof(short) ? short.MaxValue : typeof(T) == typeof(int) ? int.MaxValue : double.PositiveInfinity;
        for (int c = 0; c < _errors.Length; c++)
        {
            var noise = _noiseF[c].AsSpan(_pos, count);
            var data = chans[c].Span(count);
            var err = _errors[c].AsSpan();
            var k = _coeffs.AsSpan();
            pos = _nsPos;
            for (int i = 0; i < data.Length; i++)
            {
                // int, short and float samples are multiplied in single precision, double samples in double precision
                double x = TOps.ToDouble(data[i]);
                double d = typeof(T) == typeof(double) ? x * s1 : (float)x * s1;
                int j;
                for (j = 0; j < taps - 2; j += 4)
                    d -= k[j] * err[pos + j] + k[j + 1] * err[pos + j + 1] + k[j + 2] * err[pos + j + 2] + k[j + 3] * err[pos + j + 3];
                if (j < taps) d -= k[j] * err[pos + j];
                pos = pos != 0 ? pos - 1 : taps - 1;
                double d1 = Math.Round(d + noise[i]);
                err[pos + taps] = err[pos] = (float)(d1 - d);
                d1 *= s;
                data[i] = TOps.FromDouble(Math.Max(Math.Min(d1, max), min));
            }
        }
        _nsPos = pos;
    }
}
