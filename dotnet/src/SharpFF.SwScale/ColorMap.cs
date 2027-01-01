// Port of libswscale/cms.c, csputils.c, lut3d.c, the colour part of format.c and the EOTFs of libavutil/csp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.SwScale;

/// <summary>SwsIntent: what happens to colours that the output cannot show.</summary>
public enum SwsIntent { Perceptual, RelativeColorimetric, Saturation, AbsoluteColorimetric }

/// <summary>x and y of the red, green and blue primaries.</summary>
internal readonly record struct ColorGamut(Rational Rx, Rational Ry, Rational Gx, Rational Gy, Rational Bx, Rational By)
{
    public bool Same(in ColorGamut o) => Same(Rx, o.Rx) && Same(Ry, o.Ry) && Same(Gx, o.Gx) && Same(Gy, o.Gy) && Same(Bx, o.Bx) && Same(By, o.By);

    internal static bool Same(Rational a, Rational b) => a is { Num: 0, Den: 0 } && b is { Num: 0, Den: 0 } || Rational.Compare(a, b) == 0;

    /// <summary>av_csp_primaries_desc_from_id.</summary>
    public static (ColorGamut Gamut, Rational Wx, Rational Wy)? Of(int primaries)
    {
        return primaries switch
        {
            1 => D65(64000, 33000, 30000, 60000, 15000, 6000),
            4 => (New(67000, 33000, 21000, 71000, 14000, 8000), Q(31000), Q(31600)),
            5 => D65(64000, 33000, 29000, 60000, 15000, 6000),
            6 or 7 => D65(63000, 34000, 31000, 59500, 15500, 7000),
            8 => (New(68100, 31900, 24300, 69200, 14500, 4900), Q(31000), Q(31600)),
            9 => D65(70800, 29200, 17000, 79700, 13100, 4600),
            10 => (New(100000, 0, 0, 100000, 0, 0), new(1, 3), new(1, 3)),
            11 => (New(68000, 32000, 26500, 69000, 15000, 6000), Q(31400), Q(35100)),
            12 => D65(68000, 32000, 26500, 69000, 15000, 6000),
            22 => D65(63000, 34000, 29500, 60500, 15500, 7700),
            256 => D65(73000, 28000, 16500, 84000, 10000, -2999),
            _ => null,
        };

        static Rational Q(int v) => new(v, 100000);
        static ColorGamut New(int rx, int ry, int gx, int gy, int bx, int by) => new(Q(rx), Q(ry), Q(gx), Q(gy), Q(bx), Q(by));
        static (ColorGamut, Rational, Rational) D65(int rx, int ry, int gx, int gy, int bx, int by) => (New(rx, ry, gx, gy, bx, by), Q(31270), Q(32900));
    }

    /// <summary>ff_prim_superset: whether the triangle contains the other one.</summary>
    public bool Contains(in ColorGamut o) => Contains(o.Rx, o.Ry) && Contains(o.Gx, o.Gy) && Contains(o.Bx, o.By);

    private bool Contains(Rational x, Rational y)
    {
        int a = Line(x, y, Rx, Ry, Gx, Gy), b = Line(x, y, Gx, Gy, Bx, By), c = Line(x, y, Bx, By, Rx, Ry);
        return !((a < 0 || b < 0 || c < 0) && (a > 0 || b > 0 || c > 0));

        static int Line(Rational px, Rational py, Rational ax, Rational ay, Rational bx, Rational by) => Rational.Compare((px - bx) * (ay - by), (ax - bx) * (py - by));
    }
}

/// <summary>SwsColor: the colours and the brightness that a picture can contain.</summary>
public readonly record struct ScalerColor
{
    /// <summary>AVColorPrimaries and AVColorTransferCharacteristic.</summary>
    public int Primaries { get; private init; }
    public int Transfer { get; private init; }
    /// <summary>What the mastering display could show.</summary>
    internal ColorGamut Gamut { get; private init; }
    /// <summary>In nits; the frame values are 0/0 when unknown.</summary>
    internal Rational MinLuma { get; private init; }
    internal Rational MaxLuma { get; private init; }
    internal Rational FramePeak { get; private init; }
    internal Rational FrameAverage { get; private init; }

    public static ScalerColor Unspecified => Create(2, 2);

    private static ScalerColor Create(int primaries, int transfer) => new()
    {
        Primaries = primaries, Transfer = transfer, MinLuma = new(0, 1), MaxLuma = new(transfer == 16 ? 10000 : transfer == 18 ? 1000 : 203, 1),
        Gamut = ColorGamut.Of(primaries)?.Gamut ?? default,
    };

    /// <summary>The colour part of ff_fmt_from_frame.</summary>
    public static ScalerColor Of(PixelFormat format, int primaries, int transfer, int colorSpace, List<SideData>? sideData)
    {
        var d = PixelFormats.Get(format);
        bool rgb = d.Has(PixFmtFlags.Rgb) || d.Has(PixFmtFlags.Palette) || d.Has(PixFmtFlags.Bayer);
        if (rgb) colorSpace = 0;
        else if (d.Has(PixFmtFlags.Xyz)) (primaries, transfer, colorSpace) = (1, 17, 2);
        else if (d.NbComponents < 3) (primaries, colorSpace) = (2, 2);
        var c = Create(primaries, transfer);
        if (sideData is null) return c;
        foreach (var s in sideData)
        {
            if (s.Type != 11 || s.Data.Length < 88) continue;
            if (Int(s.Data, 84) != 0) c = c with { MinLuma = Q(s.Data, 64), MaxLuma = Q(s.Data, 72) };
            if (Int(s.Data, 80) != 0) c = c with { Gamut = new(Q(s.Data, 0), Q(s.Data, 8), Q(s.Data, 16), Q(s.Data, 24), Q(s.Data, 32), Q(s.Data, 40)) };
            break;
        }
        foreach (var s in sideData)
        {
            if (s.Type != 17 || s.Data.Length < HdrParams + 264) continue;
            c = c.WithHdrPlus(s.Data, colorSpace);
            break;
        }
        // PQ always goes down to absolute zero
        return transfer == 16 ? c with { MinLuma = new(0, 1) } : c;
    }

    // offsets in AVDynamicHDRPlus and in its first AVHDRPlusColorTransformParams
    private const int HdrVersion = 1, HdrWindows = 2, HdrParams = 4, MaxScl = 48, AverageMaxRgb = 72, PercentileCount = 80, Percentiles = 84;

    private ScalerColor WithHdrPlus(byte[] data, int colorSpace)
    {
        if (data[HdrWindows] == 0 || data[HdrVersion] > 1) return this;
        var p = data.AsSpan(HdrParams);
        Rational r = Q(p, MaxScl), g = Q(p, MaxScl + 8), b = Q(p, MaxScl + 16), max = r, average = Q(p, AverageMaxRgb), nits = new(10000, 1), peak = FramePeak, mean = FrameAverage;
        if (Rational.Compare(g, max) > 0) max = g;
        if (Rational.Compare(b, max) > 0) max = b;
        if (max.Num > 0)
        {
            (int R, int G, int B) = colorSpace switch
            {
                0 => (100000, 100000, 100000), 1 => (21260, 71520, 7220), 4 => (30000, 59000, 11000), 5 or 6 => (29900, 58700, 11400), 7 => (21200, 70100, 8700),
                8 => (25000, 50000, 25000), 9 or 10 => (26270, 67800, 5930), _ => default,
            };
            if (R == 0) return this;
            peak = new Rational(R, 100000) * r + (new Rational(G, 100000) * g + new Rational(B, 100000) * b);
            mean = average * (peak / max);
        }
        else
            for (int i = 0; i < Math.Min((int)p[PercentileCount], 15); i++)
            {
                // C takes the last value seen, not the brightest window
                var v = Q(p, Percentiles + 12 * i + 4);
                if (Rational.Compare(v, max) > 0) max = v;
                (peak, mean) = (max, average);
            }
        return this with { FramePeak = nits * peak, FrameAverage = nits * mean };
    }

    private static int Int(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadInt32LittleEndian(d[at..]);
    private static Rational Q(ReadOnlySpan<byte> d, int at) => new(Int(d, at), Int(d, at + 4));

    /// <summary>Whether everything but the values of the single frame is equal.</summary>
    public bool SameStatic(in ScalerColor o) =>
        Primaries == o.Primaries && Transfer == o.Transfer && ColorGamut.Same(MinLuma, o.MinLuma) && ColorGamut.Same(MaxLuma, o.MaxLuma) && Gamut.Same(o.Gamut);

    internal ScalerColor WithFrame(in ScalerColor o) => this with { FramePeak = o.FramePeak, FrameAverage = o.FrameAverage };

    /// <summary>ff_infer_colors.</summary>
    internal static void Infer(ref ScalerColor src, ref ScalerColor dst)
    {
        InferPrimaries(ref dst, src);
        InferPrimaries(ref src, dst);
        InferTransfer(ref dst, src);
        InferTransfer(ref src, dst);

        static void InferPrimaries(ref ScalerColor c, in ScalerColor other)
        {
            if (c.Primaries != 2) return;
            c = other.Primaries is 1 or 4 or 5 or 6 or 7 ? c with { Primaries = other.Primaries, Gamut = other.Gamut } : c with { Primaries = 1, Gamut = ColorGamut.Of(1)!.Value.Gamut };
        }

        static void InferTransfer(ref ScalerColor c, in ScalerColor other)
        {
            if (c.Transfer != 2) return;
            c = other.Transfer is 2 or 16 or 18 ? c with { Transfer = 1, MinLuma = new(0, 1), MaxLuma = new(203, 1) } : c with { Transfer = other.Transfer, MinLuma = other.MinLuma, MaxLuma = other.MaxLuma };
        }
    }

    /// <summary>ff_sws_color_map_noop.</summary>
    internal static bool IsNoop(in ScalerColor src, in ScalerColor dst, SwsIntent intent)
    {
        if (src.Primaries != dst.Primaries || src.Transfer != dst.Transfer || Rational.Compare(src.MinLuma, dst.MinLuma) != 0) return false;
        int max = Rational.Compare(src.MaxLuma, dst.MaxLuma);
        return intent is SwsIntent.AbsoluteColorimetric or SwsIntent.RelativeColorimetric ? dst.Gamut.Contains(src.Gamut) && max <= 0 : dst.Gamut.Same(src.Gamut) && max == 0;
    }
}

/// <summary>SwsLut3D: converts rgba64le pictures between two colour spaces.</summary>
internal sealed class Lut3D
{
    private const int InBits = 6, InSize = (1 << InBits) + 1, ToneBits = 8, ToneSize = (1 << ToneBits) + 1, OutBitsI = 6, OutBitsPt = 7, OutSizeI = (1 << OutBitsI) + 1, OutSizePt = (1 << OutBitsPt) + 1;
    public const int ToneShift = 15;

    internal struct Entry
    {
        public ushort X, Y, Z;
    }

    private readonly Entry[] _input = new Entry[InSize * InSize * InSize], _output;
    /// <summary>The new brightness and the loss of saturation.</summary>
    private readonly (ushort I, ushort S)[] _tone;
    private readonly ScalerColor _dst;
    private readonly SwsIntent _intent;
    private ScalerColor _src;
    private readonly bool _dynamic;

    public Lut3D(in ScalerColor src, in ScalerColor dst, SwsIntent intent)
    {
        (_src, _dst, _intent, _dynamic) = (src, dst, intent, src.FramePeak.Num > 0);
        _output = _dynamic ? new Entry[OutSizePt * OutSizePt * OutSizeI] : [];
        _tone = _dynamic ? new (ushort, ushort)[ToneSize + 1] : [];
        ColorMap.Generate(_input, InSize, _output, OutSizeI, OutSizePt, src, dst, intent);
        if (_dynamic) Tone();
    }

    /// <summary>ff_sws_lut3d_update.</summary>
    public void Update(in ScalerColor src)
    {
        if (!_dynamic || _src.FramePeak == src.FramePeak && _src.FrameAverage == src.FrameAverage) return;
        _src = _src.WithFrame(src);
        Tone();
    }

    private void Tone()
    {
        ColorMap.ToneMap(_tone.AsSpan(0, ToneSize), _src, _dst, _intent);
        _tone[ToneSize] = _tone[ToneSize - 1];
    }

    public void Apply(Frame src, Frame dst, int w, int h)
    {
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = src.Row(0, y, 8 * w);
            var d = dst.Row(0, y, 8 * w);
            for (; s.Length >= 8 && d.Length >= 8; s = s[8..], d = d[8..])
            {
                ulong v = BinaryPrimitives.ReadUInt64LittleEndian(s);
                var c = Input((int)v & 0xffff, (int)(v >> 16) & 0xffff, (int)(v >> 32) & 0xffff);
                if (_dynamic) c = Output(c);
                BinaryPrimitives.WriteUInt64LittleEndian(d, c.X | (ulong)c.Y << 16 | (ulong)c.Z << 32 | v & 0xffff000000000000);
            }
        }
    }

    /// <summary>tetrahedral.</summary>
    private Entry Input(int r, int g, int b)
    {
        const int shift = 16 - InBits, mask = (1 << shift) - 1;
        int rf = r & mask, gf = g & mask, bf = b & mask;
        // an index is at most 63, so the next entry always exists
        int p0 = ((b >> shift) * InSize + (g >> shift)) * InSize + (r >> shift), p1, p2;
        const int dr = 1, dg = InSize, db = InSize * InSize;
        int x, y, z;
        if (rf > gf)
        {
            if (gf > bf) (x, y, z, p1, p2) = (rf, gf, bf, dr, dr + dg);
            else if (rf > bf) (x, y, z, p1, p2) = (rf, bf, gf, dr, dr + db);
            else (x, y, z, p1, p2) = (bf, rf, gf, db, dr + db);
        }
        else if (bf > gf) (x, y, z, p1, p2) = (bf, gf, rf, db, dg + db);
        else if (bf > rf) (x, y, z, p1, p2) = (gf, bf, rf, dg, dg + db);
        else (x, y, z, p1, p2) = (gf, rf, bf, dg, dr + dg);
        ReadOnlySpan<Entry> t = _input.AsSpan(p0, dr + dg + db + 1);
        ref readonly Entry v0 = ref t[0], v1 = ref t[p1], v2 = ref t[p2], v3 = ref t[dr + dg + db];
        int a = (1 << shift) - x;
        x -= y;
        y -= z;
        return new()
        {
            X = (ushort)(a * v0.X + x * v1.X + y * v2.X + z * v3.X >> shift), Y = (ushort)(a * v0.Y + x * v1.Y + y * v2.Y + z * v3.Y >> shift), Z = (ushort)(a * v0.Z + x * v1.Z + y * v2.Z + z * v3.Z >> shift),
        };
    }

    /// <summary>apply_tone_map and lookup_output.</summary>
    private Entry Output(Entry c)
    {
        const int shift = 16 - ToneBits, ishift = 16 - OutBitsI, cshift = 16 - OutBitsPt;
        var (i0, s0) = _tone[c.X >> shift];
        var (i1, s1) = _tone[(c.X >> shift) + 1];
        int f = c.X & (1 << shift) - 1, e = (1 << shift) - f, s = (ushort)(s0 * e + s1 * f >> shift), center = (1 << ToneShift) - s;
        int i = (ushort)(i0 * e + i1 * f >> shift), p = (ushort)(center + (c.Y * s >> ToneShift)), t = (ushort)(center + (c.Z * s >> ToneShift));
        int at = ((t >> cshift) * OutSizePt + (p >> cshift)) * OutSizeI + (i >> ishift), pf = p & (1 << cshift) - 1, tf = t & (1 << cshift) - 1, ix = i & (1 << ishift) - 1;
        const int dp = OutSizeI, dt = OutSizePt * OutSizeI;
        var o = _output;
        var a = Lerp(Lerp(o[at], o[at + dt], tf, cshift), Lerp(o[at + dp], o[at + dp + dt], tf, cshift), pf, cshift);
        var b = Lerp(Lerp(o[at + 1], o[at + 1 + dt], tf, cshift), Lerp(o[at + 1 + dp], o[at + 1 + dp + dt], tf, cshift), pf, cshift);
        return Lerp(a, b, ix, ishift);

        static Entry Lerp(Entry a, Entry b, int x, int shift)
        {
            int k = (1 << shift) - x;
            return new() { X = (ushort)(a.X * k + b.X * x >> shift), Y = (ushort)(a.Y * k + b.Y * x >> shift), Z = (ushort)(a.Z * k + b.Z * x >> shift) };
        }
    }
}

/// <summary>Gamut and tone mapping. All floats are computed in the order of the C code.</summary>
internal static partial class ColorMap
{
    // cms.h
    private const float KneeMin = 0.10f, KneeMax = 0.80f, KneeDefault = 0.40f, Adaptation = 0.40f, DeadZone = 0.30f, Contrast = 0.50f, SlopeTuning = 1.50f, SlopeOffset = 0.20f, Strength = 0.80f,
        SoftClipKnee = 0.70f, ColorimetricGamma = 1.80f, MaxDelta = 5e-5f;
    // csputils.h
    private const float PqM1 = (float)(2610.0 / 4096 * 1.0 / 4), PqM2 = (float)(2523.0 / 4096 * 128), PqC1 = (float)(3424.0 / 4096), PqC2 = (float)(2413.0 / 4096 * 32), PqC3 = (float)(2392.0 / 4096 * 32);

    private static float Min(float a, float b) => float.IsNaN(a) ? b : b < a ? b : a;
    private static float Max(float a, float b) => float.IsNaN(a) ? b : b > a ? b : a;
    private static float Clip(float v, float lo, float hi) => Min(Max(v, lo), hi);
    private static float Mix(float a, float b, float x) => b * x + a * (1 - x);

    private static float SmoothStep(float e0, float e1, float x)
    {
        if (e0 == e1) return x >= e0 ? 1 : 0;
        x = (x - e0) / (e1 - e0);
        x = Clip(x, 0f, 1f);
        return x * x * (3f - 2f * x);
    }

    private static float FromPq(float x)
    {
        float at = Clip(x, 0f, 1f) * 1023;
        int i = (int)at;
        float f = at - i;
        return PqEotf[i + 1] * f + PqEotf[i] * (1 - f);
    }

    private static float ToPq(float x)
    {
        x = MathF.Pow(Max(x * 1e-4f, 0f), PqM1);
        x = (PqC1 + PqC2 * x) / (1f + PqC3 * x);
        return MathF.Pow(x, PqM2);
    }

    /// <summary>SwsMatrix3x3.</summary>
    private readonly record struct Matrix(float M00, float M01, float M02, float M10, float M11, float M12, float M20, float M21, float M22)
    {
        /// <summary>ff_sws_matrix3x3_mul(this, b).</summary>
        public Matrix Mul(in Matrix b) => new(
            M00 * b.M00 + M01 * b.M10 + M02 * b.M20, M00 * b.M01 + M01 * b.M11 + M02 * b.M21, M00 * b.M02 + M01 * b.M12 + M02 * b.M22,
            M10 * b.M00 + M11 * b.M10 + M12 * b.M20, M10 * b.M01 + M11 * b.M11 + M12 * b.M21, M10 * b.M02 + M11 * b.M12 + M12 * b.M22,
            M20 * b.M00 + M21 * b.M10 + M22 * b.M20, M20 * b.M01 + M21 * b.M11 + M22 * b.M21, M20 * b.M02 + M21 * b.M12 + M22 * b.M22);

        public Matrix Invert()
        {
            double m00 = M00, m01 = M01, m02 = M02, m10 = M10, m11 = M11, m12 = M12, m20 = M20, m21 = M21, m22 = M22;
            double a00 = m11 * m22 - m21 * m12, a01 = -(m01 * m22 - m21 * m02), a02 = m01 * m12 - m11 * m02;
            double a10 = -(m10 * m22 - m20 * m12), a11 = m00 * m22 - m20 * m02, a12 = -(m00 * m12 - m10 * m02);
            double a20 = m10 * m21 - m20 * m11, a21 = -(m00 * m21 - m20 * m01), a22 = m00 * m11 - m10 * m01;
            double det = 1.0 / (m00 * a00 + m10 * a01 + m20 * a02);
            return new((float)(det * a00), (float)(det * a01), (float)(det * a02), (float)(det * a10), (float)(det * a11), (float)(det * a12), (float)(det * a20), (float)(det * a21), (float)(det * a22));
        }

        public (float, float, float) Apply(float x, float y, float z) => (M00 * x + M01 * y + M02 * z, M10 * x + M11 * y + M12 * z, M20 * x + M21 * y + M22 * z);
    }

    private static (float X, float Z) White(Rational x, Rational y) => ((float)(x / y).ToDouble(), (float)((new Rational(1, 1) - x - y) / y).ToDouble());

    /// <summary>ff_sws_rgb2xyz.</summary>
    private static Matrix RgbToXyz(in ColorGamut g, Rational wx, Rational wy)
    {
        float rx = (float)g.Rx.ToDouble(), gx = (float)g.Gx.ToDouble(), bx = (float)g.Bx.ToDouble(), ry = (float)g.Ry.ToDouble(), gy = (float)g.Gy.ToDouble(), by = (float)g.By.ToDouble();
        float rz = 1f - rx - ry, gz = 1f - gx - gy, bz = 1f - bx - by;
        var (xw, zw) = White(wx, wy);
        var i = new Matrix(rx, gx, bx, ry, gy, by, rz, gz, bz).Invert();
        float s0 = i.M00 * xw + i.M01 + i.M02 * zw, s1 = i.M10 * xw + i.M11 + i.M12 * zw, s2 = i.M20 * xw + i.M21 + i.M22 * zw;
        return new(s0 * rx, s1 * gx, s2 * bx, s0 * ry, s1 * gy, s2 * by, s0 * rz, s1 * gz, s2 * bz);
    }

    private static readonly Matrix s_cat16 = new(0.401288f, 0.650173f, -0.051461f, -0.250268f, 1.204414f, 0.045854f, -0.002079f, 0.048952f, 0.953127f);
    private static readonly Matrix s_cat16Inverse = new(1.862068f, -1.011255f, 0.149187f, 0.387527f, 0.621447f, -0.008974f, -0.015841f, -0.034123f, 1.049964f);
    /// <summary>XYZ to LMS.</summary>
    private static readonly Matrix s_hpe = new(0.40024f, 0.70760f, -0.08081f, -0.22630f, 1.16532f, 0.04570f, 0f, 0f, 0.91822f);

    /// <summary>apply_chromatic_adaptation.</summary>
    private static Matrix Adapt(in Matrix m, Rational sx, Rational sy, Rational dx, Rational dy)
    {
        if (ColorGamut.Same(sx, dx) && ColorGamut.Same(sy, dy)) return m;
        var (srcX, srcZ) = White(sx, sy);
        var (dstX, dstZ) = White(dx, dy);
        var c = s_cat16;
        float t0 = (c.M00 * dstX + c.M01 * 1 + c.M02 * dstZ) / (c.M00 * srcX + c.M01 * 1 + c.M02 * srcZ);
        float t1 = (c.M10 * dstX + c.M11 * 1 + c.M12 * dstZ) / (c.M10 * srcX + c.M11 * 1 + c.M12 * srcZ);
        float t2 = (c.M20 * dstX + c.M21 * 1 + c.M22 * dstZ) / (c.M20 * srcX + c.M21 * 1 + c.M22 * srcZ);
        return m.Mul(s_cat16Inverse).Mul(new Matrix(t0, 0, 0, 0, t1, 0, 0, 0, t2).Mul(c));
    }

    /// <summary>ff_sws_ipt_rgb2lms.</summary>
    private static Matrix RgbToLms(in ColorGamut g, Rational wx, Rational wy)
    {
        const float c = 0.04f;
        var m = new Matrix(1 - 2 * c, c, c, c, 1 - 2 * c, c, c, c, 1 - 2 * c).Mul(s_hpe);
        return Adapt(m, wx, wy, new(3127, 10000), new(3290, 10000)).Mul(RgbToXyz(g, wx, wy));
    }

    private record struct Rgb(float R, float G, float B);
    private record struct Ipt(float I, float P, float T);
    private record struct Ich(float I, float C, float H);

    private static Ich ToIch(Ipt c) => new(c.I, MathF.Sqrt(c.P * c.P + c.T * c.T), MathF.Atan2(c.T, c.P));
    private static Ipt FromIch(Ich c) => new(c.I, c.C * MathF.Cos(c.H), c.C * MathF.Sin(c.H));

    private static Ipt ToIpt(Rgb c, in Matrix m)
    {
        float l = ToPq(m.M00 * c.R + m.M01 * c.G + m.M02 * c.B), n = ToPq(m.M10 * c.R + m.M11 * c.G + m.M12 * c.B), s = ToPq(m.M20 * c.R + m.M21 * c.G + m.M22 * c.B);
        return new(0.4000f * l + 0.4000f * n + 0.2000f * s, 4.4550f * l - 4.8510f * n + 0.3960f * s, 0.8056f * l + 0.3572f * n - 1.1628f * s);
    }

    private static Rgb ToRgb(Ipt c, in Matrix m)
    {
        float l = FromPq(c.I + 0.0975689f * c.P + 0.205226f * c.T), n = FromPq(c.I - 0.1138760f * c.P + 0.133217f * c.T), s = FromPq(c.I + 0.0326151f * c.P - 0.676887f * c.T);
        return new(m.M00 * l + m.M01 * n + m.M02 * s, m.M10 * l + m.M11 * n + m.M12 * s, m.M20 * l + m.M21 * n + m.M22 * s);
    }

    /// <summary>A gamut with values computed once (struct Gamut).</summary>
    private sealed class Space
    {
        public Matrix ToLms, FromLms, ContentFromLms, ContentToLms;
        public int Transfer;
        public float FrameAverage, FramePeak, IMin, IMax, Lb, Lw;
        public Rational Wx, Wy;

        public Space(in ScalerColor c)
        {
            var e = ColorGamut.Of(c.Primaries) ?? throw SharpFFException.InvalidArgument($"sws: no such primaries: {c.Primaries}");
            (Wx, Wy, Transfer) = (e.Wx, e.Wy, c.Transfer);
            (Lw, Lb) = ((float)c.MaxLuma.ToDouble(), (float)c.MinLuma.ToDouble());
            (IMin, IMax) = (ToPq(Lb), ToPq(Lw));
            ToLms = RgbToLms(e.Gamut, Wx, Wy);
            FromLms = ToLms.Invert();
            ContentToLms = RgbToLms(c.Gamut, Wx, Wy);
            ContentFromLms = ContentToLms.Invert();
            FramePeak = c.FramePeak.Den != 0 ? ToPq((float)c.FramePeak.ToDouble()) : IMax;
            FrameAverage = c.FrameAverage.Den != 0 ? ToPq((float)c.FrameAverage.ToDouble()) : 0f;
        }

        /// <summary>The space after tone mapping: that of the source with the range of the destination.</summary>
        public Space With(Space range)
        {
            var s = (Space)MemberwiseClone();
            (s.Lb, s.Lw, s.IMin, s.IMax) = (range.Lb, range.Lw, range.IMin, range.IMax);
            return s;
        }

        public bool Contains(Ipt c)
        {
            float lo = Lb - 1e-4f, hi = Lw + 1e-2f;
            float l = c.I + 0.0975689f * c.P + 0.205226f * c.T, m = c.I - 0.1138760f * c.P + 0.133217f * c.T, s = c.I + 0.0326151f * c.P - 0.676887f * c.T;
            if (l < IMin || l > IMax || m < IMin || m > IMax || s < IMin || s > IMax) return false;
            (l, m, s) = (FromPq(l), FromPq(m), FromPq(s));
            float r = ContentFromLms.M00 * l + ContentFromLms.M01 * m + ContentFromLms.M02 * s;
            if (!(r >= lo && r <= hi)) return false;
            float g = ContentFromLms.M10 * l + ContentFromLms.M11 * m + ContentFromLms.M12 * s;
            if (!(g >= lo && g <= hi)) return false;
            float b = ContentFromLms.M20 * l + ContentFromLms.M21 * m + ContentFromLms.M22 * s;
            return b >= lo && b <= hi;
        }

        /// <summary>desat_bounded.</summary>
        public Ich Desaturate(float i, float h, float min, float max)
        {
            if (i <= IMin) return new(IMin, 0, h);
            if (i >= IMax) return new(IMax, 0, h);
            float delta = i * MaxDelta, c = (min + max) / 2, cos = MathF.Cos(h), sin = MathF.Sin(h);
            do
            {
                if (Contains(new(i, c * cos, c * sin))) min = c; else max = c;
                c = (min + max) / 2;
            } while (max - min > delta);
            return new(i, c, h);
        }

        /// <summary>saturate: the colour of a hue with the highest chroma.</summary>
        public Ich Peak(float hue)
        {
            const float phi = 0.6180339887498948f, phi2 = 0.38196601125010515f;
            Ich lo = new(IMin, 0, hue), hi = new(IMax, 0, hue);
            float d = hi.I - lo.I;
            var a = Desaturate(lo.I + phi2 * d, hue, 0f, 0.5f);
            var b = Desaturate(lo.I + phi * d, hue, 0f, 0.5f);
            while (d > MaxDelta)
            {
                d *= phi;
                if (a.C > b.C)
                {
                    (hi, b) = (b, a);
                    a = Desaturate(lo.I + phi2 * d, hue, lo.C - MaxDelta, 0.5f);
                }
                else
                {
                    (lo, a) = (a, b);
                    b = Desaturate(lo.I + phi * d, hue, hi.C - MaxDelta, 0.5f);
                }
            }
            return a.C > b.C ? a : b;
        }
    }

    private static float SoftClip(float value, float source, float target)
    {
        const float j = SoftClipKnee;
        if (target == 0) return 0f;
        float peak = source / target, x = Min(value / target, peak);
        if (x <= j || peak <= 1f) return value;
        float a = -j * j * (peak - 1f) / (j * j - 2f * j + peak);
        float b = (j * j - 2f * j * peak + peak) / Max(1e-6f, peak - 1f);
        float scale = (b * b + 2f * b * j + j * j) / (b - a);
        return scale * (x + a) / (x + b) * target;
    }

    /// <summary>clip_gamma and mix_exp: moves a colour along a curve to the most saturated one of its hue until it is in the gamut.</summary>
    private static Ipt ClipGamma(Ipt c, float gamma, Space s, Ich peak)
    {
        float lo = 0f, hi = 1f, x = 0.5f, delta = Max(c.I * MaxDelta, 1e-7f);
        if (c.I <= s.IMin) return new(s.IMin, 0, 0);
        if (s.Contains(c)) return c;
        var h = ToIch(c);
        float relative = Max((h.I - s.IMin) / (peak.I - s.IMin), 0f);
        gamma = gamma * MathF.Pow(relative, 3) * Min(h.C / peak.C, 1f);
        float cos = MathF.Cos(h.H), sin = MathF.Sin(h.H);
        do
        {
            if (s.Contains(At(x))) lo = x; else hi = x;
            x = (lo + hi) / 2f;
        } while (hi - lo > delta);
        return At(x);

        Ipt At(float x) => new(peak.I + (h.I - peak.I) * MathF.Pow(x, gamma), h.C * x * cos, h.C * x * sin);
    }

    /// <summary>The curve of tone_map_setup.</summary>
    private readonly struct Curve
    {
        private readonly float _qa, _qb, _qc, _pa, _pb, _srcKnee, _dstKnee, _scale, _offset;
        private readonly bool _perceptual;

        public Curve(Space src, Space dst, SwsIntent intent, bool dynamic)
        {
            float dmin = dst.IMin, dmax = dst.IMax, smin = src.IMin, smax = dynamic ? src.FramePeak : src.IMax, average = dynamic ? src.FrameAverage : 0f;
            switch (intent)
            {
                case SwsIntent.Perceptual:
                    _perceptual = true;
                    // st2094_pick_knee
                    _srcKnee = average != 0 ? average : Mix(smin, smax, KneeDefault);
                    _srcKnee = Clip(_srcKnee, Mix(smin, smax, KneeMin), Mix(smin, smax, KneeMax));
                    float target = (_srcKnee - smin) / (smax - smin), adapted = Mix(dmin, dmax, target);
                    float tuning = SmoothStep(KneeMax, KneeDefault, target) * SmoothStep(KneeMin, KneeDefault, target);
                    _dstKnee = Mix(_srcKnee, adapted, Mix(1f, Adaptation, tuning));
                    _dstKnee = Clip(_dstKnee, Mix(dmin, dmax, KneeMin), Mix(dmin, dmax, KneeMax));

                    float slope = (_dstKnee - dmin) / (_srcKnee - smin), ratio = smax / dmax - 1f;
                    ratio = Clip(SlopeTuning * ratio, SlopeOffset, 1f + SlopeOffset);
                    slope = MathF.Pow(slope, (1f - Contrast) * ratio);
                    float i0 = smin - _srcKnee, i1 = smax - _srcKnee, o0 = dmin - _dstKnee, o1 = dmax - _dstKnee;
                    _pa = (o0 - slope * i0) / (i0 * i0);
                    _pb = slope;
                    float t = 2 * i1 * i1;
                    _qa = (slope * i1 - o1) / (i1 * t);
                    _qb = -3 * (slope * i1 - o1) / t;
                    _qc = slope;
                    break;
                case SwsIntent.Saturation:
                    _scale = (dmax - dmin) / (smax - smin);
                    _offset = dmin - smin * _scale;
                    break;
                case SwsIntent.RelativeColorimetric:
                    _scale = smax / (smax - smin) / (dmax / (dmax - dmin));
                    _offset = dmin - smin * _scale;
                    break;
                default:
                    _scale = 1f;
                    break;
            }
        }

        public Ipt Apply(Ipt c)
        {
            float i = c.I;
            if (_perceptual)
            {
                i -= _srcKnee;
                i = i > 0 ? ((_qa * i + _qb) * i + _qc) * i : (_pa * i + _pb) * i;
                i += _dstKnee;
            }
            else i = _scale * i + _offset;
            float s = Min(c.I / i, Hull(i) / Hull(c.I));
            return new(i, c.P * s, c.T * s);
        }

        private static float Hull(float i) => ((i - 6f) * i + 9f) * i;
    }

    /// <summary>One conversion (CmsCtx).</summary>
    private sealed class Mapper(Space src, Space dst, SwsIntent intent, Matrix adaptation)
    {
        public readonly Space Src = src, Tmp = src.With(dst), Dst = dst;
        private readonly SwsIntent _intent = intent;

        /// <summary>update_hue_peaks.</summary>
        public void Peaks(float p, float t, out Ich tmp, out Ich dst)
        {
            tmp = dst = default;
            if (_intent == SwsIntent.Saturation) return;
            float hue = MathF.Atan2(t, p);
            if (_intent == SwsIntent.Perceptual) tmp = Tmp.Peak(hue);
            dst = Dst.Peak(hue);
        }

        /// <summary>The adapt_colors functions.</summary>
        public Ipt Adapt(Ipt c, Ich tmpPeak, Ich dstPeak)
        {
            switch (_intent)
            {
                case SwsIntent.Perceptual:
                    float chroma = MathF.Sqrt(c.P * c.P + c.T * c.T);
                    var mapped = ToIpt(ToRgb(c, Tmp.ContentFromLms), Dst.ContentToLms);
                    float k = SmoothStep(DeadZone, 1f, chroma / Max(tmpPeak.C, dstPeak.C));
                    k *= Strength;
                    c = new(Mix(c.I, mapped.I, k), Mix(c.P, mapped.P, k), Mix(c.T, mapped.T, k));
                    var rgb = ToRgb(c, Dst.ContentFromLms);
                    float max = Max(rgb.R, Max(rgb.G, rgb.B));
                    rgb = new(Max(SoftClip(rgb.R, max, Dst.Lw), Dst.Lb), Max(SoftClip(rgb.G, max, Dst.Lw), Dst.Lb), Max(SoftClip(rgb.B, max, Dst.Lw), Dst.Lb));
                    return ToIpt(rgb, Dst.ContentToLms);
                case SwsIntent.Saturation:
                    return ToIpt(ToRgb(c, Tmp.ContentFromLms), Dst.ContentToLms);
                case SwsIntent.AbsoluteColorimetric:
                    var e = ToRgb(c, Dst.FromLms);
                    var (r, g, b) = adaptation.Apply(e.R, e.G, e.B);
                    c = ToIpt(new(r, g, b), Dst.ToLms);
                    break;
            }
            return ClipGamma(c, ColorimetricGamma, Dst, dstPeak);
        }

        public Lut3D.Entry Encode(Ipt c)
        {
            var rgb = ToRgb(c, Dst.FromLms);
            double r = rgb.R, g = rgb.G, b = rgb.B;
            EotfInverse(Dst.Transfer, Dst.Lw, Dst.Lb, ref r, ref g, ref b);
            return new() { X = Unorm((float)r), Y = Unorm((float)g), Z = Unorm((float)b) };
        }
    }

    private static ushort Clip16(float v) => (ushort)Math.Clamp(float.ConvertToIntegerNative<int>(v), 0, 65535);
    private static ushort Unorm(float x) => Clip16(x * 65535 + 0.5f);
    private static ushort Chroma(float x) => Clip16(x * 65536 + 0.5f);

    /// <summary>ff_sws_color_map_generate_dynamic, and ff_sws_color_map_generate_static if there is no output table.</summary>
    public static void Generate(Lut3D.Entry[] input, int size, Lut3D.Entry[] output, int sizeI, int sizePt, in ScalerColor from, in ScalerColor to, SwsIntent intent)
    {
        Space src = new(from), dst = new(to);
        var adaptation = default(Matrix);
        if (intent == SwsIntent.AbsoluteColorimetric)
        {
            var xyz = RgbToXyz(to.Gamut, dst.Wx, dst.Wy);
            adaptation = Adapt(xyz.Invert(), dst.Wx, dst.Wy, src.Wx, src.Wy).Mul(xyz);
        }
        var m = new Mapper(src, dst, intent, adaptation);
        bool dynamic = output.Length != 0;
        var curve = dynamic ? default : new Curve(src, dst, intent, false);
        float scale = 1f / (size - 1);
        // like C, which uses all processors here whatever the number of threads is
        Parallel.For(0, size, bx =>
        {
            float iScale = 1f / (src.IMax - src.IMin), iOffset = -src.IMin * iScale, bf = scale * bx;
            for (int gx = 0; gx < size; gx++)
            {
                var row = input.AsSpan((bx * size + gx) * size, size);
                float gf = scale * gx;
                for (int rx = 0; rx < row.Length; rx++)
                {
                    double r = scale * rx, g = gf, b = bf;
                    Eotf(src.Transfer, src.Lw, src.Lb, ref r, ref g, ref b);
                    var c = ToIpt(new((float)r, (float)g, (float)b), src.ToLms);
                    if (dynamic)
                    {
                        row[rx] = new() { X = Unorm(iScale * c.I + iOffset), Y = Chroma(c.P + 0.5f), Z = Chroma(c.T + 0.5f) };
                        continue;
                    }
                    m.Peaks(c.P, c.T, out var tmpPeak, out var dstPeak);
                    row[rx] = m.Encode(m.Adapt(curve.Apply(c), tmpPeak, dstPeak));
                }
            }
        });
        if (!dynamic) return;
        float ptScale = 1f / (sizePt - 1), outScale = (m.Tmp.IMax - m.Tmp.IMin) / (sizeI - 1);
        Parallel.For(0, sizePt, tx =>
        {
            float t = ptScale * tx - 0.5f;
            for (int px = 0; px < sizePt; px++)
            {
                float p = ptScale * px - 0.5f;
                m.Peaks(p, t, out var tmpPeak, out var dstPeak);
                var row = output.AsSpan((tx * sizePt + px) * sizeI, sizeI);
                for (int ix = 0; ix < row.Length; ix++) row[ix] = m.Encode(m.Adapt(new(outScale * ix + m.Tmp.IMin, p, t), tmpPeak, dstPeak));
            }
        });
    }

    /// <summary>ff_sws_tone_map_generate.</summary>
    public static void ToneMap(Span<(ushort, ushort)> table, in ScalerColor from, in ScalerColor to, SwsIntent intent)
    {
        Space src = new(from), dst = new(to);
        float srcScale = (src.IMax - src.IMin) / (table.Length - 1), dstScale = 1f / (dst.IMax - dst.IMin), dstOffset = -dst.IMin * dstScale;
        var curve = new Curve(src, dst, intent, true);
        for (int i = 0; i < table.Length; i++)
        {
            var c = curve.Apply(new(srcScale * i + src.IMin, 1f, 0f));
            table[i] = (Unorm(dstScale * c.I + dstOffset), Clip16(c.P * (1 << Lut3D.ToneShift) + 0.5f));
        }
    }

    /// <summary>av_csp_itu_eotf: whether there is a function for a transfer characteristic.</summary>
    public static bool HasEotf(int transfer) => transfer is 1 or >= 4 and <= 8 or >= 11 and <= 18;

    /// <summary>av_csp_itu_eotf: encoded values to nits.</summary>
    private static void Eotf(int transfer, double lw, double lb, ref double r, ref double g, ref double b)
    {
        switch (transfer)
        {
            case 4 or 5 or 8 or 13 or 17:
                (r, g, b) = ((lw - lb) * Decode(transfer, r) + lb, (lw - lb) * Decode(transfer, g) + lb, (lw - lb) * Decode(transfer, b) + lb);
                break;
            case 16:
                (r, g, b) = (Pq(r), Pq(g), Pq(b));
                break;
            case 18:
                double gamma = HlgGamma(lw), beta = Math.Sqrt(3 * Math.Pow(lb / lw, 1.0 / gamma));
                (r, g, b) = (Hlg((1 - beta) * r + beta), Hlg((1 - beta) * g + beta), Hlg((1 - beta) * b + beta));
                double luma = 0.2627 * r + 0.6780 * g + 0.0593 * b;
                luma = Math.Pow(Math.Max(luma, 0.0), gamma - 1.0);
                (r, g, b) = (r * (lw * luma), g * (lw * luma), b * (lw * luma));
                break;
            case 1 or 6 or 7 or 11 or 12 or 14 or 15:
                Bt1886(lw, lb, out double a, out double o);
                (r, g, b) = (Power(r, a, o), Power(g, a, o), Power(b, a, o));
                break;
            default:
                throw SharpFFException.InvalidArgument($"sws: no such transfer characteristic: {transfer}");
        }

        static double Power(double e, double a, double b) => -b > e ? 0.0 : a * Math.Pow(e + b, 2.4);

        static double Decode(int transfer, double e) => transfer == 8 ? e : 0.0 > e ? 0.0 : transfer switch
        {
            4 => Math.Pow(e, 2.2), 5 => Math.Pow(e, 2.8), 17 => 52.37 / 48.00 * Math.Pow(e, 2.6),
            _ => 12.92 * 0.0031308 > e ? e / 12.92 : Math.Pow((e + (1.055 - 1.0)) / 1.055, 2.4),
        };

        static double Pq(double e)
        {
            double m = Math.Pow(e, 1.0 / PqM);
            return PqC1D > m ? 0.0 : 10000.0 * Math.Pow((m - PqC1D) / (PqC2D - PqC3D * m), 1.0 / PqN);
        }

        static double Hlg(double e) => 0.0 > e ? 0.0 : e <= 0.5 ? e * e / 3.0 : (Math.Exp((e - HlgC) / HlgA) + HlgB) / 12.0;
    }

    private const double PqC1D = 3424.0 / 4096.0, PqC2D = 32.0 * 2413.0 / 4096.0, PqC3D = 32.0 * 2392.0 / 4096.0, PqM = 128.0 * 2523.0 / 4096.0, PqN = 0.25 * 2610.0 / 4096.0;
    private const double HlgA = 0.17883277, HlgB = 0.28466892, HlgC = 0.55991073;

    private static double HlgGamma(double lw) => Math.Max(1.2 + 0.42 * Math.Log10(lw / 1000.0), 1.0);

    private static void Bt1886(double lw, double lb, out double a, out double b)
    {
        double w = Math.Pow(lw, 1.0 / 2.4), k = Math.Pow(lb, 1.0 / 2.4);
        a = Math.Pow(w - k, 2.4);
        b = k / (w - k);
    }

    /// <summary>av_csp_itu_eotf_inv: nits to encoded values.</summary>
    private static void EotfInverse(int transfer, double lw, double lb, ref double r, ref double g, ref double b)
    {
        switch (transfer)
        {
            case 4 or 5 or 8 or 13 or 17:
                (r, g, b) = (Encode(transfer, (r - lb) / (lw - lb)), Encode(transfer, (g - lb) / (lw - lb)), Encode(transfer, (b - lb) / (lw - lb)));
                break;
            case 16:
                (r, g, b) = (Pq(r), Pq(g), Pq(b));
                break;
            case 18:
                double gamma = HlgGamma(lw), beta = Math.Sqrt(3 * Math.Pow(lb / lw, 1 / gamma)), luma = 0.2627 * r + 0.6780 * g + 0.0593 * b;
                if (luma > 0.0)
                {
                    luma = Math.Pow(luma / lw, (1 - gamma) / gamma);
                    (r, g, b) = (r * (luma / lw), g * (luma / lw), b * (luma / lw));
                }
                else r = g = b = 0.0;
                (r, g, b) = ((Hlg(r) - beta) / (1 - beta), (Hlg(g) - beta) / (1 - beta), (Hlg(b) - beta) / (1 - beta));
                break;
            case 1 or 6 or 7 or 11 or 12 or 14 or 15:
                Bt1886(lw, lb, out double a, out double o);
                (r, g, b) = (Power(r, a, o), Power(g, a, o), Power(b, a, o));
                break;
            default:
                throw SharpFFException.InvalidArgument($"sws: no such transfer characteristic: {transfer}");
        }

        static double Power(double l, double a, double b) => 0.0 > l ? 0.0 : Math.Pow(l / a, 1.0 / 2.4) - b;

        static double Encode(int transfer, double l) => transfer == 8 ? l : 0.0 > l ? 0.0 : transfer switch
        {
            4 => Math.Pow(l, 1.0 / 2.2), 5 => Math.Pow(l, 1.0 / 2.8), 17 => Math.Pow(48.00 / 52.37 * l, 1.0 / 2.6),
            _ => 0.0031308 > l ? 12.92 * l : 1.055 * Math.Pow(l, 1.0 / 2.4) - (1.055 - 1.0),
        };

        static double Pq(double l)
        {
            double n = Math.Pow(l / 10000.0, PqN);
            return 0.0 > l ? 0.0 : Math.Pow((PqC1D + PqC2D * n) / (1.0 + PqC3D * n), PqM);
        }

        static double Hlg(double l) => 0.0 > l ? 0.0 : l <= 1.0 / 12.0 ? Math.Sqrt(3.0 * l) : HlgA * Math.Log(12.0 * l - HlgB) + HlgC;
    }
}
