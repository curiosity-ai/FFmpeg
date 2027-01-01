// The printf conversions and libavutil/timestamp.c helpers that filters use in metadata and log lines (LGPL-2.1-or-later).
using System.Globalization;

namespace SharpFF.Util;

public static class CFormat
{
    /// <summary>printf("%.Nf"): exact ties go to the even digit, unlike double.ToString.</summary>
    public static string F(double v, int digits = 6)
    {
        if (!double.IsFinite(v)) return double.IsNaN(v) ? double.IsNegative(v) ? "-nan" : "nan" : v > 0 ? "inf" : "-inf";
        string s = v.ToString("F" + digits, CultureInfo.InvariantCulture);
        return Math.ScaleB(v, digits + 1) is var t && Math.Abs(t) < 1L << 53 && t % 2 is 1 or -1 ? Even(s, v.ToString("F" + (digits + 1), CultureInfo.InvariantCulture)) : s;
    }

    /// <summary>Resolves a tie: the result rounded away from zero if the last digit that is kept is odd, else the longer, exact text (ending in 5) cut off.</summary>
    private static string Even(string rounded, string exact)
    {
        int last = exact[^2] == '.' ? exact.Length - 3 : exact.Length - 2;
        return (exact[last] & 1) != 0 ? rounded : exact[..(last + 1)];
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
        // a tie: an integer whose remaining digits are 5000..., or a fraction with exactly one digit more
        string all = v.ToString("E" + Math.Max(digits, 15), CultureInfo.InvariantCulture);
        int dot = all.IndexOf('.'), end = all.IndexOf('E');
        if ((x < 0 ? Math.ScaleB(v, digits - x) is var t && Math.Abs(t) < 1L << 53 && t % 2 is 1 or -1 : Math.Abs(v) < 1L << 53 && v == Math.Floor(v))
            && all.AsSpan(dot + digits, end - dot - digits).TrimEnd('0') is "5" && (all[dot + digits - 1 == dot ? dot - 1 : dot + digits - 1] & 1) == 0)
            e = all[..(digits == 1 ? dot : dot + digits)] + all[end..];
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
