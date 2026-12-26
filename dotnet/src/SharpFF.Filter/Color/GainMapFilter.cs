// Port of libavfilter/vf_gainmap.c and the EOTFs of libavutil/csp.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics;
using System.Runtime.CompilerServices;
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterColorLast()
    {
        Add("gainmap", static () => new GainMapFilter());
        RegisterColorFinal();
    }

    static partial void RegisterColorFinal();
}

public sealed class GainMapFilter : SyncFilter
{
    private const double White = 203.0;
    private const int LutSize = 1025;

    private sealed class Curve
    {
        public int Transfer = -1;
        public double Peak;
        public bool Table;
        public readonly float[] Lut = new float[LutSize + 1];

        public void Set(int trc, double peak)
        {
            if (trc == Transfer && peak == Peak) return;
            (Transfer, Peak, Table) = (trc, peak, trc is not (18 or 17));
            if (!Table) return;
            for (int i = 0; i < LutSize; i++)
            {
                double x = i / (LutSize - 1.0), y = 0, z = 0;
                Eotf(trc, peak, ref x, ref y, ref z);
                Lut[i] = (float)(x / White);
            }
            Lut[LutSize] = Lut[LutSize - 1];
        }
    }

    private readonly Curve _base = new(), _alt = new();
    private readonly float[] _scale = new float[3], _offset = new float[3], _gamma = new float[3], _y = new float[3], _matrix = new float[9];
    private readonly byte[] _params = new byte[24 + 3 * 40 + 4];
    private Rational? _min, _max, _gammaOption;
    private int _channels, _sign;
    private bool _convert;

    /// <summary>av_csp_itu_eotf with a black level of 0.</summary>
    private static bool Eotf(int trc, double lw, ref double r, ref double g, ref double b)
    {
        switch (trc)
        {
            case 1 or 6 or 7 or 11 or 12 or 14 or 15:
                double a = Math.Pow(Math.Pow(lw, 1.0 / 2.4), 2.4);
                double Bt1886(double e) => -0.0 > e ? 0 : a * Math.Pow(e + 0.0, 2.4);
                (r, g, b) = (Bt1886(r), Bt1886(g), Bt1886(b));
                return true;
            case 4 or 5 or 13 or 17:
                double Inverse(double e) => trc switch
                {
                    _ when 0.0 > e => 0,
                    4 => Math.Pow(e, 2.2),
                    5 => Math.Pow(e, 2.8),
                    17 => 52.37 / 48.00 * Math.Pow(e, 2.6),
                    _ => 12.92 * 0.0031308 > e ? e / 12.92 : Math.Pow((e + (1.055 - 1.0)) / 1.055, 2.4),
                };
                (r, g, b) = (lw * Inverse(r), lw * Inverse(g), lw * Inverse(b));
                return true;
            case 8:
                (r, g, b) = (lw * r, lw * g, lw * b);
                return true;
            case 16:
                static double Pq(double e)
                {
                    const double c1 = 3424.0 / 4096.0, c2 = 32.0 * 2413.0 / 4096.0, c3 = 32.0 * 2392.0 / 4096.0, m = 128.0 * 2523.0 / 4096.0, n = 0.25 * 2610.0 / 4096.0;
                    double t = Math.Pow(e, 1.0 / m);
                    return c1 > t ? 0 : 10000.0 * Math.Pow((t - c1) / (c2 - c3 * t), 1.0 / n);
                }
                (r, g, b) = (Pq(r), Pq(g), Pq(b));
                return true;
            case 18:
                static double Hlg(double e) => 0.0 > e ? 0 : e <= 0.5 ? e * e / 3.0 : (Math.Exp((e - 0.55991073) / 0.17883277) + 0.28466892) / 12.0;
                double gamma = Math.Max(1.2 + 0.42 * Math.Log10(lw / 1000.0), 1.0);
                (r, g, b) = (Hlg(r), Hlg(g), Hlg(b));
                double luma = Math.Pow(Math.Max(0.2627 * r + 0.6780 * g + 0.0593 * b, 0.0), gamma - 1.0);
                (r, g, b) = (r * (lw * luma), g * (lw * luma), b * (lw * luma));
                return true;
            default: return false;
        }
    }

    private Rational? Ratio(string name) => Options.Str(name) == "nan" ? null : Options.Ratio(name);

    protected internal override void Init()
    {
        SetInputs(2);
        (_min, _max, _gammaOption) = (Ratio("min"), Ratio("max"), Ratio("gamma"));
        if (_min is { } a && _max is { } b && a.CompareTo(b) >= 0) throw Invalid("Minimum gain is greater than the maximum gain");
        _channels = Options.I("mode") == 0 ? 3 : 1;
        Write(4, Options.I("colorspace") == 0 ? 1 : 0);
        for (int c = 0; c < _channels; c++)
        {
            Write(24 + 40 * c + 24, Options.Ratio("base_offset"));
            Write(24 + 40 * c + 32, Options.Ratio("alt_offset"));
            if (_min is { } lo && _max is { } hi) Range(c, lo, hi);
            if (_gammaOption is { } g) Gamma(c, g);
        }
        Write(24 + 3 * 40, _channels);
    }

    /// <summary>AVGainMapParams: version, use_base_color_space, two headrooms; three channels with min, max, gamma, base and alternate offset; nb_channels.</summary>
    private void Write(int at, int v) => BinaryPrimitives.WriteInt32LittleEndian(_params.AsSpan(at), v);
    private void Write(int at, Rational q)
    {
        Write(at, q.Num);
        Write(at + 4, q.Den);
    }

    protected internal override void QueryFormats()
    {
        In.In.Formats = Inputs[1]!.In.Formats = ValueSet<int>.Of((int)PixelFormat.Gbrpf32le);
        Out.Out.Formats = ValueSet<int>.Of((int)(Options.I("mode") == 0 ? PixelFormat.Gbrpf32le : PixelFormat.Grayf32le));
    }

    protected internal override void ConfigureOutput(Link o)
    {
        var a = Inputs[1]!;
        if (In.Width != a.Width || In.Height != a.Height) throw Invalid($"Input dimensions must match ({In.Width}x{In.Height} != {a.Width}x{a.Height})");
        (o.Width, o.Height, o.ColorSpace, o.ColorRange) = (In.Width, In.Height, 2, ColorRange.Jpeg);
        Sync.ConfigureDual(In, a, Options);
    }

    private void Range(int c, Rational min, Rational max)
    {
        if (max.CompareTo(min) <= 0)
        {
            _scale[c] = _offset[c] = 0;
            max = min;
        }
        else
        {
            float a = (float)min.ToDouble(), b = (float)max.ToDouble();
            _scale[c] = 1f / (b - a);
            _offset[c] = -a * _scale[c];
        }
        Write(16 + 8 + 40 * c, min);
        Write(16 + 16 + 40 * c, max);
    }

    private void Gamma(int c, Rational g)
    {
        _gamma[c] = (float)g.ToDouble();
        Write(24 + 40 * c + 16, g);
    }

    private static Rational Quantize(double x, Func<double, double> round)
    {
        const int scale = 1 << 22;
        Rational.Reduce(out var q, (long)round(x * scale), scale, int.MaxValue);
        return q;
    }

    private static double Nearest(double x) => Math.Round(x, MidpointRounding.AwayFromZero);

    private static double Luminance(Frame f)
    {
        foreach (var s in f.SideData ?? [])
            if (s.Type == 11 && s.Data.Length >= 88 && BinaryPrimitives.ReadInt32LittleEndian(s.Data.AsSpan(84)) != 0 && BinaryPrimitives.ReadInt32LittleEndian(s.Data.AsSpan(72)) is > 0 and var n)
                return n / (double)BinaryPrimitives.ReadInt32LittleEndian(s.Data.AsSpan(76));
        return f.ColorTransfer switch { 16 => 10000.0, 18 => 1000.0, _ => White };
    }

    private void Colors(Frame b, Frame a)
    {
        double x = 0, y = 0, z = 0;
        if (!Eotf(b.ColorTransfer, 1, ref x, ref y, ref z) || !Eotf(a.ColorTransfer, 1, ref x, ref y, ref z)) throw Invalid("Unsupported transfer characteristics");
        if (Primaries.Of(b.ColorPrimaries) is not { } pb || Primaries.Of(a.ColorPrimaries) is not { } pa) throw Invalid("Unsupported color primaries");
        double lb = Ratio("base_nits")?.ToDouble() ?? Luminance(b), la = Ratio("alt_nits")?.ToDouble() ?? Luminance(a);
        double hb = Math.Max(Math.Log2(lb / White), 0), ha = Math.Max(Math.Log2(la / White), 0);
        Write(8, Quantize(hb, Nearest));
        Write(16, Quantize(ha, Nearest));
        _sign = ha.CompareTo(hb);
        if (_sign == 0)
        {
            for (int c = 0; c < _channels; c++)
            {
                Range(c, new(0, 1), new(0, 1));
                Gamma(c, new(1, 1));
            }
            return;
        }
        _base.Set(b.ColorTransfer, lb);
        _alt.Set(a.ColorTransfer, la);
        if (Options.I("colorspace") == 1) (pb, pa) = (pa, pb);
        var xyz = ColorScience.RgbToXyz(pb);
        for (int i = 0; i < 3; i++) _y[i] = (float)(xyz[1, i] / pb.Wy);
        _convert = b.ColorPrimaries != a.ColorPrimaries;
        if (!_convert) return;
        var m = ColorScience.Mul(ColorScience.RgbToXyz(pa), ColorScience.Invert(xyz));
        for (int i = 0; i < 9; i++) _matrix[i] = (float)m[i / 3, i % 3];
    }

    private void Pixel(Curve c, ref float r, ref float g, ref float b, bool convert)
    {
        if (c.Table)
        {
            ReadOnlySpan<float> lut = c.Lut;
            r = Look(lut, r);
            g = Look(lut, g);
            b = Look(lut, b);
        }
        else
        {
            double x = r, y = g, z = b;
            Eotf(c.Transfer, c.Peak, ref x, ref y, ref z);
            (r, g, b) = ((float)(x / White), (float)(y / White), (float)(z / White));
        }
        if (convert)
        {
            ReadOnlySpan<float> m = _matrix;
            float u = r * m[0] + g * m[1] + b * m[2], v = r * m[3] + g * m[4] + b * m[5], w = r * m[6] + g * m[7] + b * m[8];
            (r, g, b) = (u, v, w);
        }
        (r, g, b) = (float.MaxNumber(r, 0), float.MaxNumber(g, 0), float.MaxNumber(b, 0));
    }

    private static float Look(ReadOnlySpan<float> lut, float v)
    {
        float f = (v > 0 ? v < 1 ? v : 1 : 0) * (LutSize - 1);
        int i = (int)f;
        float lo = lut[i], hi = lut[i + 1];
        return lo + (f - i) * (hi - lo);
    }

    /// <summary><see cref="Pixel"/> for eight pixels and curves with a table.</summary>
    private (Vector256<float> R, Vector256<float> G, Vector256<float> B) Pixels(Curve c, ReadOnlySpan<byte> r, ReadOnlySpan<byte> g, ReadOnlySpan<byte> b, int x, bool convert)
    {
        ReadOnlySpan<float> lut = c.Lut;
        Vector256<float> vr = Look(lut, Vector256.Create(r.Slice(4 * x, 32)).AsSingle()), vg = Look(lut, Vector256.Create(g.Slice(4 * x, 32)).AsSingle()), vb = Look(lut, Vector256.Create(b.Slice(4 * x, 32)).AsSingle());
        if (convert)
        {
            ReadOnlySpan<float> m = _matrix;
            (vr, vg, vb) = (vr * m[0] + vg * m[1] + vb * m[2], vr * m[3] + vg * m[4] + vb * m[5], vr * m[6] + vg * m[7] + vb * m[8]);
        }
        return (Positive(vr), Positive(vg), Positive(vb));

        // also turns NaN into 0
        static Vector256<float> Positive(Vector256<float> v) => v & Vector256.GreaterThan(v, Vector256<float>.Zero);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Look(ReadOnlySpan<float> lut, Vector256<float> v)
    {
        v &= Vector256.GreaterThan(v, Vector256<float>.Zero);
        var f = Vector256.Min(v, Vector256<float>.One) * (LutSize - 1);
        var i = Vector256.ConvertToInt32(f);
        // pairs of neighbours, then all first and all second ones
        Vector128<int> l = i.GetLower(), h = i.GetUpper();
        Vector256<float> a = Vector256.Create(Two(lut, l[0], l[1]), Two(lut, h[0], h[1])), b = Vector256.Create(Two(lut, l[2], l[3]), Two(lut, h[2], h[3]));
        Vector256<float> lo, hi;
        if (Avx.IsSupported) (lo, hi) = (Avx.Shuffle(a, b, 0x88), Avx.Shuffle(a, b, 0xDD));
        else
        {
            lo = Vector256.Create(a[0], a[2], b[0], b[2], a[4], a[6], b[4], b[6]);
            hi = Vector256.Create(a[1], a[3], b[1], b[3], a[5], a[7], b[5], b[7]);
        }
        return lo + (f - Vector256.ConvertToSingle(i)) * (hi - lo);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Two(ReadOnlySpan<float> lut, int i, int j) => Vector128.Create(Vector64.Create(lut.Slice(i, 2)), Vector64.Create(lut.Slice(j, 2)));

    protected override void OnEvent()
    {
        Frame b = Sync.Peek(0)!, a = Sync.Peek(1) ?? throw Invalid("no frame of the alternate rendition");
        Colors(b, a);
        var o = NewVideo(Out);
        o.CopyProps(b);
        (o.Pts, o.ColorTransfer, o.ColorPrimaries, o.ColorSpace, o.ColorRange) = (SyncPts, 2, 2, 2, ColorRange.Jpeg);
        o.SideData = o.SideData?.FindAll(static s => s.Type is not (11 or 14 or 15 or 17 or 23 or 24 or 25 or 32 or 36 or 38));
        if (_sign == 0)
        {
            for (int p = 0; p < _channels; p++) for (int y = 0; y < o.Height; y++) o.Row(p, y, 4 * o.Width).Clear();
        }
        else Map(b, a, o);
        (o.SideData ??= []).Add(new(38, [.. _params]));
        Send(0, o);
    }

    private static int Order(int c) => c == 0 ? 2 : c - 1;

    private void Map(Frame fb, Frame fa, Frame o)
    {
        int w = o.Width, h = o.Height, n = 4 * w, mode = Options.I("mode");
        bool measure = _min == null || _max == null || _gammaOption == null, alternate = Options.I("colorspace") == 1;
        float bo = (float)Options.Ratio("base_offset").ToDouble(), ao = (float)Options.Ratio("alt_offset").ToDouble(), sign = _sign;
        Span<float> min = [float.MaxValue, float.MaxValue, float.MaxValue], max = [-float.MaxValue, -float.MaxValue, -float.MaxValue], gain = stackalloc float[3];
        Span<double> sum = stackalloc double[3];
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> br = fb.Row(2, y, n), bg = fb.Row(0, y, n), bb = fb.Row(1, y, n), ar = fa.Row(2, y, n), ag = fa.Row(0, y, n), ab = fa.Row(1, y, n);
            Span<byte> d0 = o.Row(_channels == 1 ? 0 : 2, y, n), d1 = _channels == 1 ? default : o.Row(0, y, n), d2 = _channels == 1 ? default : o.Row(1, y, n);
            int x = 0;
            if (_base.Table && _alt.Table && measure)
                for (; x <= w - 8; x += 8)
                {
                    var (r0, g0, b0) = Pixels(_base, br, bg, bb, x, _convert && alternate);
                    var (r1, g1, b1) = Pixels(_alt, ar, ag, ab, x, _convert && !alternate);
                    if (mode == 0)
                    {
                        Gains(r0, r1, d0, x, ref min[0], ref max[0], ref sum[0]);
                        Gains(g0, g1, d1, x, ref min[1], ref max[1], ref sum[1]);
                        Gains(b0, b1, d2, x, ref min[2], ref max[2], ref sum[2]);
                    }
                    else if (mode == 2) Gains(Vector256.Max(Vector256.Max(r0, g0), b0), Vector256.Max(Vector256.Max(r1, g1), b1), d0, x, ref min[0], ref max[0], ref sum[0]);
                    else Gains(_y[0] * r0 + _y[1] * g0 + _y[2] * b0, _y[0] * r1 + _y[1] * g1 + _y[2] * b1, d0, x, ref min[0], ref max[0], ref sum[0]);
                }
            for (; x < w; x++)
            {
                float r0 = Pix.F32(br, x), g0 = Pix.F32(bg, x), b0 = Pix.F32(bb, x), r1 = Pix.F32(ar, x), g1 = Pix.F32(ag, x), b1 = Pix.F32(ab, x);
                Pixel(_base, ref r0, ref g0, ref b0, _convert && alternate);
                Pixel(_alt, ref r1, ref g1, ref b1, _convert && !alternate);
                if (mode == 0)
                {
                    gain[0] = sign * MathF.Log2((r1 + ao) / (r0 + bo));
                    gain[1] = sign * MathF.Log2((g1 + ao) / (g0 + bo));
                    gain[2] = sign * MathF.Log2((b1 + ao) / (b0 + bo));
                }
                else
                {
                    float u = mode == 2 ? float.MaxNumber(float.MaxNumber(r1, g1), b1) : _y[0] * r1 + _y[1] * g1 + _y[2] * b1;
                    float v = mode == 2 ? float.MaxNumber(float.MaxNumber(r0, g0), b0) : _y[0] * r0 + _y[1] * g0 + _y[2] * b0;
                    gain[0] = sign * MathF.Log2((u + ao) / (v + bo));
                }
                for (int c = 0; c < _channels; c++)
                {
                    float v = gain[c];
                    if (measure)
                    {
                        min[c] = float.MinNumber(min[c], v);
                        max[c] = float.MaxNumber(max[c], v);
                        sum[c] += v;
                    }
                    else v = Quantize(v, c);
                    Pix.F32(c == 0 ? d0 : c == 1 ? d1 : d2, x, v);
                }
            }
        }

        // the logarithm stays scalar: it must round like the one of the C library
        void Gains(Vector256<float> v, Vector256<float> u, Span<byte> d, int x, ref float min, ref float max, ref double sum)
        {
            var q = (u + Vector256.Create(ao)) / (v + Vector256.Create(bo));
            d = d.Slice(4 * x, 32);
            for (int i = 0; i < 8; i++)
            {
                float g = sign * MathF.Log2(q.GetElement(i));
                min = float.MinNumber(min, g);
                max = float.MaxNumber(max, g);
                sum += g;
                BinaryPrimitives.WriteSingleLittleEndian(d[(4 * i)..], g);
            }
        }

        if (!measure) return;
        for (int c = 0; c < _channels; c++)
        {
            if (_min == null || _max == null) Range(c, _min ?? Quantize(min[c], Math.Floor), _max ?? Quantize(max[c], Math.Ceiling));
            if (_gammaOption != null) continue;
            double mean = _scale[c] * (sum[c] / ((long)w * h)) + _offset[c];
            double gamma = Math.Log(0.5) / Math.Log(FilterUtil.Clip(mean, 0.01, 0.99));
            Gamma(c, Quantize(FilterUtil.Clip(gamma, 1 / 8.0, 8.0), Nearest));
        }
        for (int c = 0; c < _channels; c++)
            for (int y = 0; y < h; y++)
            {
                var d = o.Row(_channels == 1 ? 0 : Order(c), y, n);
                for (int x = 0; x < w; x++) Pix.F32(d, x, Quantize(Pix.F32(d, x), c));
            }
    }

    private float Quantize(float gain, int c)
    {
        float v = _scale[c] * gain + _offset[c];
        v = v > 0 ? v < 1 ? v : 1 : 0;
        return _gamma[c] == 1 ? v : MathF.Pow(v, _gamma[c]);
    }
}
