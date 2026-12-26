// The printf conversions and libavutil/timestamp.c helpers that filters use in metadata and log lines (LGPL-2.1-or-later).
using System.Globalization;

namespace SharpFF.Util;

public static class CFormat
{
    /// <summary>printf("%.Nf"): exact ties go to the even digit, unlike double.ToString.</summary>
    public static string F(double v, int digits = 6)
    {
        if (!double.IsFinite(v)) return double.IsNaN(v) ? double.IsNegative(v) ? "-nan" : "nan" : v > 0 ? "inf" : "-inf";
        double scale = Math.Pow(10, digits), p = v * scale, whole = Math.Floor(p);
        if (p - whole == 0.5 && Math.Abs(p) < 1L << 52 && Math.FusedMultiplyAdd(v, scale, -p) == 0)
        {
            decimal even = (decimal)(whole % 2 == 0 ? whole : whole + 1) / (decimal)scale;
            return (even == 0 && v < 0 ? "-" : "") + even.ToString("F" + digits, CultureInfo.InvariantCulture);
        }
        return v.ToString("F" + digits, CultureInfo.InvariantCulture);
    }

    /// <summary>printf("%.Ng").</summary>
    public static string G(double v, int digits = 6)
    {
        if (!double.IsFinite(v)) return F(v);
        if (v == 0) return double.IsNegative(v) ? "-0" : "0";
        string e = v.ToString("E" + (digits - 1), CultureInfo.InvariantCulture);
        int x = int.Parse(e.AsSpan(e.IndexOf('E') + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        if (x >= -4 && x < digits)
        {
            string s = F(v, digits - 1 - x);
            return s.Contains('.') ? s.TrimEnd('0').TrimEnd('.') : s;
        }
        string m = e[..e.IndexOf('E')];
        if (m.Contains('.')) m = m.TrimEnd('0').TrimEnd('.');
        return $"{m}e{(x < 0 ? '-' : '+')}{Math.Abs(x):00}";
    }

    /// <summary>av_ts2str.</summary>
    public static string Timestamp(long ts) => ts == FFConst.NoPts ? "NOPTS" : ts.ToString(CultureInfo.InvariantCulture);

    /// <summary>av_ts2timestr.</summary>
    public static string Time(long ts, Rational tb)
    {
        if (ts == FFConst.NoPts) return "NOPTS";
        double val = tb.ToDouble() * ts, log = val == 0 ? double.NegativeInfinity : Math.Floor(Math.Log10(Math.Abs(val)));
        string s = F(val, double.IsFinite(log) && log < 0 ? (int)-log + 5 : 6);
        s = s.TrimEnd('0');
        return s.EndsWith('.') ? s[..^1] : s;
    }
}
