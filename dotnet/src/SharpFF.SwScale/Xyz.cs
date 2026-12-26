// Port of the XYZ conversion of libswscale/swscale.c, utils.c and csputils.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.SwScale;

/// <summary>Conversion between 12-bit DCI X'Y'Z' (SMPTE 428) and gamma 2.2 RGB, stored like RGB48.</summary>
internal sealed class Xyz
{
    private const double DciL = 48.00, DciP = 52.37;
    private static readonly Lazy<(Xyz ToRgb, Xyz ToXyz)> s_tables = new(Create);
    public static Xyz ToRgb => s_tables.Value.ToRgb;
    public static Xyz ToXyz => s_tables.Value.ToXyz;

    private readonly ushort[] _in = new ushort[4096], _out = new ushort[65536];
    private readonly int[] _m = new int[9];

    private Xyz(Func<double, double> toLinear, Func<double, double> fromLinear, double peakIn, double peakOut, ReadOnlySpan<double> m, double scale)
    {
        for (int i = 0; i < 4096; i++) _in[i] = (ushort)Math.Round(toLinear(i / 4095.0) / peakIn * 65535.0);
        for (int i = 0; i < 65536; i++) _out[i] = (ushort)Math.Round(fromLinear(i / 65535.0 * peakOut) * 4095.0);
        for (int i = 0; i < 9; i++) _m[i] = (int)Math.Round(m[i] * scale * 4096.0);
    }

    private static (Xyz, Xyz) Create()
    {
        static double Gamma22(double v) => 0.0 > v ? 0.0 : Math.Pow(v, 1.0 / 2.2);
        static double Gamma22Inv(double v) => 0.0 > v ? 0.0 : Math.Pow(v, 2.2);
        static double St428(double v) => 0.0 > v ? 0.0 : Math.Pow(DciL / DciP * v, 1.0 / 2.6);
        static double St428Inv(double v) => 0.0 > v ? 0.0 : DciP / DciL * Math.Pow(v, 2.6);
        double peakXyz = St428Inv(1.0), peakRgb = Gamma22Inv(1.0), peak = peakXyz / peakRgb;
        double[] toXyz = Rgb2XyzBt709(), toRgb = Invert(toXyz);
        return (new Xyz(St428Inv, Gamma22, peakXyz, peakRgb, toRgb, peak), new Xyz(Gamma22Inv, St428, peakRgb, peakXyz, toXyz, 1.0 / peak));
    }

    /// <summary>ff_sws_rgb2xyz for the BT.709 primaries; the intermediate values are single precision like in C.</summary>
    private static double[] Rgb2XyzBt709()
    {
        static double Q(int n) => n / 100000.0;
        float[] x = [(float)Q(64000), (float)Q(30000), (float)Q(15000)], y = [(float)Q(33000), (float)Q(60000), (float)Q(6000)], z = new float[3], s = new float[3];
        for (int i = 0; i < 3; i++) z[i] = 1.0f - x[i] - y[i];
        float xw = (float)(31270 / 32900.0), zw = (float)((100000 - 31270 - 32900) / 32900.0);
        var inv = Invert([x[0], x[1], x[2], y[0], y[1], y[2], z[0], z[1], z[2]]);
        for (int i = 0; i < 3; i++) s[i] = (float)(inv[3 * i] * xw + inv[3 * i + 1] + inv[3 * i + 2] * zw);
        var m = new double[9];
        for (int i = 0; i < 3; i++) (m[i], m[3 + i], m[6 + i]) = (s[i] * x[i], s[i] * y[i], s[i] * z[i]);
        return m;
    }

    private static double[] Invert(double[] m)
    {
        double a00 = m[4] * m[8] - m[7] * m[5], a01 = -(m[1] * m[8] - m[7] * m[2]), a02 = m[1] * m[5] - m[4] * m[2];
        double a10 = -(m[3] * m[8] - m[6] * m[5]), a11 = m[0] * m[8] - m[6] * m[2], a12 = -(m[0] * m[5] - m[3] * m[2]);
        double a20 = m[3] * m[7] - m[6] * m[4], a21 = -(m[0] * m[7] - m[6] * m[1]), a22 = m[0] * m[4] - m[3] * m[1];
        double det = 1.0 / (m[0] * a00 + m[3] * a01 + m[6] * a02);
        return [det * a00, det * a01, det * a02, det * a10, det * a11, det * a12, det * a20, det * a21, det * a22];
    }

    /// <summary>xyz12Torgb48 / rgb48Toxyz12 for one row; source and destination may be the same.</summary>
    public void Row(ReadOnlySpan<byte> s, Span<byte> d, int w, bool be)
    {
        ReadOnlySpan<ushort> gin = _in.AsSpan(0, 4096), gout = _out.AsSpan(0, 65536);
        ReadOnlySpan<int> m = _m;
        int m0 = m[0], m1 = m[1], m2 = m[2], m3 = m[3], m4 = m[4], m5 = m[5], m6 = m[6], m7 = m[7], m8 = m[8];
        s = s[..(6 * w)];
        d = d[..s.Length];
        // a vector clips without the unpredictable branches of Math.Clamp
        var (c0, c1, c2) = (Vector128.Create(m0, m3, m6, 0), Vector128.Create(m1, m4, m7, 0), Vector128.Create(m2, m5, m8, 0));
        for (int i = 0; i + 6 <= s.Length; i += 6)
        {
            var p = s.Slice(i, 6);
            uint q = BinaryPrimitives.ReadUInt32LittleEndian(p);
            uint a = q & 0xffff, b = q >> 16, c = BinaryPrimitives.ReadUInt16LittleEndian(p[4..]);
            if (be) (a, b, c) = (BinaryPrimitives.ReverseEndianness((ushort)a), BinaryPrimitives.ReverseEndianness((ushort)b), BinaryPrimitives.ReverseEndianness((ushort)c));
            int x = gin[(int)(a >> 4 & 0xfff)], y = gin[(int)(b >> 4 & 0xfff)], z = gin[(int)(c >> 4 & 0xfff)];
            var v = Vector128.Clamp(c0 * x + c1 * y + c2 * z >> 12, Vector128<int>.Zero, Vector128.Create(65535));
            ulong rg = v.AsUInt64().ToScalar();
            uint r0 = (uint)gout[(ushort)rg] << 4, r1 = (uint)gout[(ushort)(rg >> 32)] << 4, r2 = (uint)gout[(ushort)v[2]] << 4;
            if (be) (r0, r1, r2) = (BinaryPrimitives.ReverseEndianness((ushort)r0), BinaryPrimitives.ReverseEndianness((ushort)r1), BinaryPrimitives.ReverseEndianness((ushort)r2));
            var o = d.Slice(i, 6);
            BinaryPrimitives.WriteUInt32LittleEndian(o, r0 | r1 << 16);
            BinaryPrimitives.WriteUInt16LittleEndian(o[4..], (ushort)r2);
        }
    }

    /// <summary>round_xyz12: scaled codes are rounded back to 12 bits.</summary>
    public static void Round12(Span<byte> d, bool be)
    {
        for (int i = 0; i + 2 <= d.Length; i += 2)
        {
            var p = d.Slice(i, 2);
            int v = be ? BinaryPrimitives.ReadUInt16BigEndian(p) : BinaryPrimitives.ReadUInt16LittleEndian(p);
            v = Math.Min(v + 8, 65535) & 0xFFF0;
            if (be) BinaryPrimitives.WriteUInt16BigEndian(p, (ushort)v); else BinaryPrimitives.WriteUInt16LittleEndian(p, (ushort)v);
        }
    }
}
