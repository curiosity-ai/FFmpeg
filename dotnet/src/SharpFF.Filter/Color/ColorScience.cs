// Port of libavfilter/colorspace.c and the primaries of libavutil/csp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>x and y of the white point and of the red, green and blue primaries.</summary>
internal readonly record struct Primaries(double Wx, double Wy, double Rx, double Ry, double Gx, double Gy, double Bx, double By)
{
    /// <summary>av_csp_primaries_desc_from_id.</summary>
    public static Primaries? Of(int id)
    {
        static Primaries D65(double rx, double ry, double gx, double gy, double bx, double by) => new(0.3127, 0.3290, rx, ry, gx, gy, bx, by);
        return id switch
        {
            1 => D65(0.640, 0.330, 0.300, 0.600, 0.150, 0.060),
            4 => new(0.3100, 0.3160, 0.670, 0.330, 0.210, 0.710, 0.140, 0.080),
            5 => D65(0.640, 0.330, 0.290, 0.600, 0.150, 0.060),
            6 or 7 => D65(0.630, 0.340, 0.310, 0.595, 0.155, 0.070),
            8 => new(0.3100, 0.3160, 0.681, 0.319, 0.243, 0.692, 0.145, 0.049),
            9 => D65(0.708, 0.292, 0.170, 0.797, 0.131, 0.046),
            10 => new(1.0 / 3, 1.0 / 3, 1, 0, 0, 1, 0, 0),
            11 => new(0.3140, 0.3510, 0.680, 0.320, 0.265, 0.690, 0.150, 0.060),
            12 => D65(0.680, 0.320, 0.265, 0.690, 0.150, 0.060),
            22 => D65(0.630, 0.340, 0.295, 0.605, 0.155, 0.077),
            256 => D65(0.730, 0.280, 0.165, 0.840, 0.100, -0.02999) /* the macro of C rounds up */,
            _ => null,
        };
    }
}

internal static class ColorScience
{
    public const double ReferenceWhite = 100.0;

    public static double[,] Invert(double[,] m)
    {
        double m00 = m[0, 0], m01 = m[0, 1], m02 = m[0, 2], m10 = m[1, 0], m11 = m[1, 1], m12 = m[1, 2], m20 = m[2, 0], m21 = m[2, 1], m22 = m[2, 2];
        double[,] o =
        {
            { m11 * m22 - m21 * m12, -(m01 * m22 - m21 * m02), m01 * m12 - m11 * m02 },
            { -(m10 * m22 - m20 * m12), m00 * m22 - m20 * m02, -(m00 * m12 - m10 * m02) },
            { m10 * m21 - m20 * m11, -(m00 * m21 - m20 * m01), m00 * m11 - m10 * m01 },
        };
        double det = 1.0 / (m00 * o[0, 0] + m10 * o[0, 1] + m20 * o[0, 2]);
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) o[i, j] *= det;
        return o;
    }

    /// <summary>ff_matrix_mul_3x3: b * a.</summary>
    public static double[,] Mul(double[,] a, double[,] b)
    {
        var d = new double[3, 3];
        for (int m = 0; m < 3; m++) for (int n = 0; n < 3; n++) d[m, n] = b[m, 0] * a[0, n] + b[m, 1] * a[1, n] + b[m, 2] * a[2, n];
        return d;
    }

    public static double[,] RgbToXyz(Primaries p)
    {
        double[,] m = { { p.Rx, p.Gx, p.Bx }, { p.Ry, p.Gy, p.By }, { 1.0 - p.Rx - p.Ry, 1.0 - p.Gx - p.Gy, 1.0 - p.Bx - p.By } };
        var i = Invert(m);
        double zw = 1.0 - p.Wx - p.Wy;
        for (int c = 0; c < 3; c++)
        {
            double s = i[c, 0] * p.Wx + i[c, 1] * p.Wy + i[c, 2] * zw;
            for (int r = 0; r < 3; r++) m[r, c] *= s;
        }
        return m;
    }

    public static double[,] RgbToYuv((double R, double G, double B) c)
    {
        if (c == (0.25, 0.5, 0.25)) return new[,] { { 0.25, 0.5, 0.25 }, { -0.25, 0.5, -0.25 }, { 0.5, 0, -0.5 } };
        if (c == (1, 1, 1)) return new[,] { { 0, 1.0, 0 }, { 0, -0.5, 0.5 }, { 0.5, -0.5, 0 } };
        double bs = 0.5 / (c.B - 1.0), rs = 0.5 / (c.R - 1.0);
        return new[,] { { c.R, c.G, c.B }, { bs * c.R, bs * c.G, 0.5 }, { 0.5, rs * c.G, rs * c.B } };
    }

    /// <summary>ff_determine_signal_peak.</summary>
    public static double SignalPeak(Frame f)
    {
        double peak = 0;
        foreach (var s in f.SideData ?? []) if (s.Type == 14 && s.Data.Length >= 4) peak = BinaryPrimitives.ReadUInt32LittleEndian(s.Data) / 100f;
        if (peak == 0)
            foreach (var s in f.SideData ?? [])
                if (s.Type == 11 && s.Data.Length >= 88 && BinaryPrimitives.ReadInt32LittleEndian(s.Data.AsSpan(84)) != 0)
                    peak = BinaryPrimitives.ReadInt32LittleEndian(s.Data.AsSpan(72)) / (double)BinaryPrimitives.ReadInt32LittleEndian(s.Data.AsSpan(76)) / ReferenceWhite;
        return peak != 0 ? peak : f.ColorTransfer == 16 ? 100 : 10;
    }

    /// <summary>ff_update_hdr_metadata.</summary>
    public static void UpdateHdr(Frame f, double peak)
    {
        if (f.SideData is not { } list) return;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Type == 14 && list[i].Data.Length >= 4)
            {
                byte[] d = [.. list[i].Data];
                BinaryPrimitives.WriteUInt32LittleEndian(d, (uint)(peak * ReferenceWhite));
                list[i] = new(14, d);
            }
            else if (list[i].Type == 11 && list[i].Data.Length >= 88 && BinaryPrimitives.ReadInt32LittleEndian(list[i].Data.AsSpan(84)) != 0)
            {
                byte[] d = [.. list[i].Data];
                var q = Rational.FromDouble(peak * ReferenceWhite, 10000);
                BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(72), q.Num);
                BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(76), q.Den);
                list[i] = new(11, d);
            }
        }
    }
}
