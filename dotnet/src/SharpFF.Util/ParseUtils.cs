// Port of libavutil/parseutils.c (LGPL-2.1-or-later).
using System.Collections.Frozen;
using System.Globalization;

namespace SharpFF.Util;

/// <summary>Parsers for sizes, rates, colours and durations as used in option values.</summary>
public static class ParseUtils
{
    private static readonly FrozenDictionary<string, uint> s_colors = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
    {
        ["AliceBlue"] = 0xF0F8FF, ["AntiqueWhite"] = 0xFAEBD7, ["Aqua"] = 0x00FFFF, ["Aquamarine"] = 0x7FFFD4, ["Azure"] = 0xF0FFFF,
        ["Beige"] = 0xF5F5DC, ["Bisque"] = 0xFFE4C4, ["Black"] = 0x000000, ["BlanchedAlmond"] = 0xFFEBCD, ["Blue"] = 0x0000FF,
        ["BlueViolet"] = 0x8A2BE2, ["Brown"] = 0xA52A2A, ["BurlyWood"] = 0xDEB887, ["CadetBlue"] = 0x5F9EA0, ["Chartreuse"] = 0x7FFF00,
        ["Chocolate"] = 0xD2691E, ["Coral"] = 0xFF7F50, ["CornflowerBlue"] = 0x6495ED, ["Cornsilk"] = 0xFFF8DC, ["Crimson"] = 0xDC143C,
        ["Cyan"] = 0x00FFFF, ["DarkBlue"] = 0x00008B, ["DarkCyan"] = 0x008B8B, ["DarkGoldenRod"] = 0xB8860B, ["DarkGray"] = 0xA9A9A9,
        ["DarkGreen"] = 0x006400, ["DarkKhaki"] = 0xBDB76B, ["DarkMagenta"] = 0x8B008B, ["DarkOliveGreen"] = 0x556B2F, ["Darkorange"] = 0xFF8C00,
        ["DarkOrchid"] = 0x9932CC, ["DarkRed"] = 0x8B0000, ["DarkSalmon"] = 0xE9967A, ["DarkSeaGreen"] = 0x8FBC8F, ["DarkSlateBlue"] = 0x483D8B,
        ["DarkSlateGray"] = 0x2F4F4F, ["DarkTurquoise"] = 0x00CED1, ["DarkViolet"] = 0x9400D3, ["DeepPink"] = 0xFF1493, ["DeepSkyBlue"] = 0x00BFFF,
        ["DimGray"] = 0x696969, ["DodgerBlue"] = 0x1E90FF, ["FireBrick"] = 0xB22222, ["FloralWhite"] = 0xFFFAF0, ["ForestGreen"] = 0x228B22,
        ["Fuchsia"] = 0xFF00FF, ["Gainsboro"] = 0xDCDCDC, ["GhostWhite"] = 0xF8F8FF, ["Gold"] = 0xFFD700, ["GoldenRod"] = 0xDAA520,
        ["Gray"] = 0x808080, ["Green"] = 0x008000, ["GreenYellow"] = 0xADFF2F, ["HoneyDew"] = 0xF0FFF0, ["HotPink"] = 0xFF69B4,
        ["IndianRed"] = 0xCD5C5C, ["Indigo"] = 0x4B0082, ["Ivory"] = 0xFFFFF0, ["Khaki"] = 0xF0E68C, ["Lavender"] = 0xE6E6FA,
        ["LavenderBlush"] = 0xFFF0F5, ["LawnGreen"] = 0x7CFC00, ["LemonChiffon"] = 0xFFFACD, ["LightBlue"] = 0xADD8E6, ["LightCoral"] = 0xF08080,
        ["LightCyan"] = 0xE0FFFF, ["LightGoldenRodYellow"] = 0xFAFAD2, ["LightGreen"] = 0x90EE90, ["LightGrey"] = 0xD3D3D3, ["LightPink"] = 0xFFB6C1,
        ["LightSalmon"] = 0xFFA07A, ["LightSeaGreen"] = 0x20B2AA, ["LightSkyBlue"] = 0x87CEFA, ["LightSlateGray"] = 0x778899, ["LightSteelBlue"] = 0xB0C4DE,
        ["LightYellow"] = 0xFFFFE0, ["Lime"] = 0x00FF00, ["LimeGreen"] = 0x32CD32, ["Linen"] = 0xFAF0E6, ["Magenta"] = 0xFF00FF,
        ["Maroon"] = 0x800000, ["MediumAquaMarine"] = 0x66CDAA, ["MediumBlue"] = 0x0000CD, ["MediumOrchid"] = 0xBA55D3, ["MediumPurple"] = 0x9370D8,
        ["MediumSeaGreen"] = 0x3CB371, ["MediumSlateBlue"] = 0x7B68EE, ["MediumSpringGreen"] = 0x00FA9A, ["MediumTurquoise"] = 0x48D1CC, ["MediumVioletRed"] = 0xC71585,
        ["MidnightBlue"] = 0x191970, ["MintCream"] = 0xF5FFFA, ["MistyRose"] = 0xFFE4E1, ["Moccasin"] = 0xFFE4B5, ["NavajoWhite"] = 0xFFDEAD,
        ["Navy"] = 0x000080, ["OldLace"] = 0xFDF5E6, ["Olive"] = 0x808000, ["OliveDrab"] = 0x6B8E23, ["Orange"] = 0xFFA500,
        ["OrangeRed"] = 0xFF4500, ["Orchid"] = 0xDA70D6, ["PaleGoldenRod"] = 0xEEE8AA, ["PaleGreen"] = 0x98FB98, ["PaleTurquoise"] = 0xAFEEEE,
        ["PaleVioletRed"] = 0xD87093, ["PapayaWhip"] = 0xFFEFD5, ["PeachPuff"] = 0xFFDAB9, ["Peru"] = 0xCD853F, ["Pink"] = 0xFFC0CB,
        ["Plum"] = 0xDDA0DD, ["PowderBlue"] = 0xB0E0E6, ["Purple"] = 0x800080, ["Red"] = 0xFF0000, ["RosyBrown"] = 0xBC8F8F,
        ["RoyalBlue"] = 0x4169E1, ["SaddleBrown"] = 0x8B4513, ["Salmon"] = 0xFA8072, ["SandyBrown"] = 0xF4A460, ["SeaGreen"] = 0x2E8B57,
        ["SeaShell"] = 0xFFF5EE, ["Sienna"] = 0xA0522D, ["Silver"] = 0xC0C0C0, ["SkyBlue"] = 0x87CEEB, ["SlateBlue"] = 0x6A5ACD,
        ["SlateGray"] = 0x708090, ["Snow"] = 0xFFFAFA, ["SpringGreen"] = 0x00FF7F, ["SteelBlue"] = 0x4682B4, ["Tan"] = 0xD2B48C,
        ["Teal"] = 0x008080, ["Thistle"] = 0xD8BFD8, ["Tomato"] = 0xFF6347, ["Turquoise"] = 0x40E0D0, ["Violet"] = 0xEE82EE,
        ["Wheat"] = 0xF5DEB3, ["White"] = 0xFFFFFF, ["WhiteSmoke"] = 0xF5F5F5, ["Yellow"] = 0xFFFF00, ["YellowGreen"] = 0x9ACD32,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, (int W, int H)> s_sizes = new Dictionary<string, (int, int)>
    {
        ["ntsc"] = (720, 480), ["pal"] = (720, 576), ["qntsc"] = (352, 240), ["qpal"] = (352, 288), ["sntsc"] = (640, 480), ["spal"] = (768, 576),
        ["film"] = (352, 240), ["ntsc-film"] = (352, 240), ["sqcif"] = (128, 96), ["qcif"] = (176, 144), ["cif"] = (352, 288), ["4cif"] = (704, 576),
        ["16cif"] = (1408, 1152), ["qqvga"] = (160, 120), ["qvga"] = (320, 240), ["vga"] = (640, 480), ["svga"] = (800, 600), ["xga"] = (1024, 768),
        ["uxga"] = (1600, 1200), ["qxga"] = (2048, 1536), ["sxga"] = (1280, 1024), ["qsxga"] = (2560, 2048), ["hsxga"] = (5120, 4096), ["wvga"] = (852, 480),
        ["wxga"] = (1366, 768), ["wsxga"] = (1600, 1024), ["wuxga"] = (1920, 1200), ["woxga"] = (2560, 1600), ["wqhd"] = (2560, 1440), ["wqsxga"] = (3200, 2048),
        ["wquxga"] = (3840, 2400), ["whsxga"] = (6400, 4096), ["whuxga"] = (7680, 4800), ["cga"] = (320, 200), ["ega"] = (640, 350), ["hd480"] = (852, 480),
        ["hd720"] = (1280, 720), ["hd1080"] = (1920, 1080), ["quadhd"] = (2560, 1440), ["2k"] = (2048, 1080), ["2kdci"] = (2048, 1080), ["2kflat"] = (1998, 1080),
        ["2kscope"] = (2048, 858), ["4k"] = (4096, 2160), ["4kdci"] = (4096, 2160), ["4kflat"] = (3996, 2160), ["4kscope"] = (4096, 1716), ["nhd"] = (640, 360),
        ["hqvga"] = (240, 160), ["wqvga"] = (400, 240), ["fwqvga"] = (432, 240), ["hvga"] = (480, 320), ["qhd"] = (960, 540), ["uhd2160"] = (3840, 2160),
        ["uhd4320"] = (7680, 4320),
    }.ToFrozenDictionary();

    /// <summary>A number with av_strtod's prefixes and postfixes.</summary>
    public static double Number(string s) => Expr.ParseNumber(s, out int n) is var v && n == s.Length && n > 0 ? v : throw SharpFFException.InvalidArgument($"Invalid number '{s}'");

    /// <summary>strtol with base 10 stored in an int; 0 if there is no number.</summary>
    private static int Integer(string s, ref int i)
    {
        int p = i;
        while (p < s.Length && CScan.IsSpace(s[p])) p++;
        int start = p;
        if (p < s.Length && s[p] is '+' or '-') p++;
        int digits = p;
        while (p < s.Length && char.IsAsciiDigit(s[p])) p++;
        if (p == digits) return 0;
        i = p;
        return long.TryParse(s.AsSpan(start, p - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v) ? unchecked((int)v) : s[start] == '-' ? 0 : -1;
    }

    /// <summary>av_parse_video_size.</summary>
    public static (int Width, int Height) VideoSize(string s)
    {
        if (s_sizes.TryGetValue(s, out var a)) return a;
        int i = 0;
        int w = Integer(s, ref i);
        if (i < s.Length) i++; // any separator
        int h = Integer(s, ref i);
        if (i == s.Length && w > 0 && h > 0) return (w, h);
        throw SharpFFException.InvalidArgument($"invalid video size '{s}'");
    }

    /// <summary>av_parse_ratio: "a:b" or an expression approximated with terms up to <paramref name="max"/>.</summary>
    public static Rational Ratio(string s, int max)
    {
        int i = 0, n = Integer(s, ref i), colon = i, d = 0;
        bool pair = i > 0 && i < s.Length && s[i++] == ':';
        if (pair) d = Integer(s, ref i);
        if (pair && i > colon + 1 && i == s.Length)
        {
            Rational.Reduce(out var r, n, d, max);
            return r;
        }
        return Rational.FromDouble(Expr.Parse(s).Eval(), max);
    }

    /// <summary>av_parse_video_rate.</summary>
    public static Rational VideoRate(string s)
    {
        switch (s)
        {
            case "ntsc" or "qntsc" or "sntsc": return new(30000, 1001);
            case "pal" or "qpal" or "spal": return new(25, 1);
            case "film": return new(24, 1);
            case "ntsc-film": return new(24000, 1001);
        }
        var r = Ratio(s, 1001000);
        if (r.Num == 0 || r.Den == 0) r = Ratio(s, int.MaxValue);
        return r.Num > 0 && r.Den > 0 ? r : throw SharpFFException.InvalidArgument($"invalid frame rate '{s}'");
    }

    /// <summary>av_parse_color; returns 0xRRGGBBAA.</summary>
    public static uint Color(string s)
    {
        bool hex = false;
        var t = s.AsSpan();
        if (t.StartsWith("#")) { t = t[1..]; hex = true; }
        else if (t.StartsWith("0x")) { t = t[2..]; hex = true; }
        ReadOnlySpan<char> alpha = default;
        int at = t.IndexOf('@');
        if (at >= 0) { alpha = t[(at + 1)..]; t = t[..at]; }
        uint rgba;
        if (t.Equals("random", StringComparison.OrdinalIgnoreCase) || t.Equals("bikeshed", StringComparison.OrdinalIgnoreCase)) rgba = (uint)Random.Shared.NextInt64();
        else if (hex || t.IndexOfAnyExcept("0123456789ABCDEFabcdef") < 0)
        {
            if (t.Length is not (6 or 8) || !uint.TryParse(t, NumberStyles.AllowHexSpecifier, null, out rgba)) throw SharpFFException.InvalidArgument($"Invalid 0xRRGGBB[AA] color string: '{s}'");
            if (t.Length == 6) rgba = rgba << 8 | 255;
        }
        else rgba = s_colors.TryGetValue(t.ToString(), out uint c) ? c << 8 | 255 : throw SharpFFException.InvalidArgument($"Cannot find color '{t}'");
        if (at < 0) return rgba;
        double a;
        if (alpha.StartsWith("0x")) a = uint.TryParse(alpha[2..], NumberStyles.AllowHexSpecifier, null, out uint h) ? h : 256;
        else
        {
            a = Expr.Strtod(alpha, out int len);
            a = len == 0 || len != alpha.Length || a is < 0 or > 1 ? 256 : 255 * a;
        }
        return a is >= 0 and <= 255 ? rgba & ~255u | (byte)a : throw SharpFFException.InvalidArgument($"Invalid alpha value specifier '{alpha}' in '{s}'");
    }

    /// <summary>av_parse_time with duration = 1; microseconds.</summary>
    public static long Duration(string s)
    {
        var bad = SharpFFException.InvalidArgument($"invalid duration '{s}'");
        ReadOnlySpan<char> p = s;
        bool negative = p.StartsWith("-");
        if (negative) p = p[1..];
        Span<int> f = stackalloc int[6];
        long t;
        var q = p;
        if (Scan(ref q, "J:M:S", f)) t = f[3] * 3600L + f[4] * 60 + f[5];
        else if (Scan(ref q, "M:S", f)) t = f[4] * 60 + f[5];
        else
        {
            int i = 0;
            while (i < p.Length && p[i] is ' ' or (>= '\t' and <= '\r')) i++;
            int first = i;
            if (i < p.Length && p[i] is '+' or '-') i++;
            int digits = i;
            while (i < p.Length && char.IsAsciiDigit(p[i])) i++;
            if (i == digits) throw bad;
            if (!long.TryParse(p[first..i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out t)) throw SharpFFException.OutOfRange($"duration '{s}' is out of range");
            q = p[i..];
        }
        long micro = Micros(ref q), suffix = 1000000;
        if (q.StartsWith("ms")) { (suffix, micro) = (1000, micro / 1000); q = q[2..]; }
        else if (q.StartsWith("us")) { (suffix, micro) = (1, 0); q = q[2..]; }
        else if (q.StartsWith("s")) q = q[1..];
        if (!q.IsEmpty) throw bad;
        return Scale(s, t, suffix, micro) * (negative ? -1 : 1);
    }

    /// <summary>av_parse_time with duration = 0: a date and time, or "now"; microseconds since 1970.</summary>
    public static long Time(string s)
    {
        var bad = SharpFFException.InvalidArgument($"invalid date '{s}'");
        if (s.Equals("now", StringComparison.OrdinalIgnoreCase)) return (DateTime.UtcNow - DateTime.UnixEpoch).Ticks / 10;
        Span<int> f = stackalloc int[6]; // what a pattern that fails has read stays, as in C
        ReadOnlySpan<char> q = s;
        bool today = !Scan(ref q, "Y - m - d", f) && !Scan(ref q, "Ymd", f);
        if (q.StartsWith("T") || q.StartsWith("t")) q = q[1..];
        else while (!q.IsEmpty && q[0] is ' ' or (>= '\t' and <= '\r')) q = q[1..];
        if (!Scan(ref q, "H:M:S", f) && !Scan(ref q, "HMS", f)) throw bad;
        long micro = Micros(ref q), offset = 0;
        bool utc = q.StartsWith("Z") || q.StartsWith("z");
        if (utc) q = q[1..];
        if (!today && !utc && (q.StartsWith("+") || q.StartsWith("-")))
        {
            int sign = q[0] == '+' ? -60 : 60;
            q = q[1..];
            Span<int> zone = stackalloc int[6];
            if (!Scan(ref q, "H:M", zone) && !Scan(ref q, "HM", zone) && !Scan(ref q, "H", zone)) throw bad;
            offset = sign * (zone[3] * 60 + zone[4]);
            utc = true;
        }
        if (!q.IsEmpty) throw bad;
        if (today)
        {
            var now = utc ? DateTime.UtcNow : DateTime.Now;
            (f[0], f[1], f[2]) = (now.Year, now.Month, now.Day);
        }
        long y = f[0], m = f[1];
        if (m < 3) (y, m) = (y - 1, m + 12);
        long t = 86400 * (f[2] + (153 * m - 457) / 5 + 365 * y + y / 4 - y / 100 + y / 400 - 719469) + 3600L * f[3] + 60 * f[4] + f[5];
        if (!utc && t > -62135596800 && t < 253402300799) t -= (long)TimeZoneInfo.Local.GetUtcOffset(DateTime.SpecifyKind(DateTime.UnixEpoch.AddSeconds(t), DateTimeKind.Unspecified)).TotalSeconds;
        return Scale(s, t + offset, 1000000, micro);
    }

    private static long Scale(string s, long t, long suffix, long micro) =>
        long.MaxValue / suffix < t || t < long.MinValue / suffix || long.MaxValue - micro < t * suffix ? throw SharpFFException.OutOfRange($"time '{s}' is out of range") : t * suffix + micro;

    /// <summary>The ".m..." part: at most six digits count.</summary>
    private static long Micros(ref ReadOnlySpan<char> q)
    {
        if (!q.StartsWith(".")) return 0;
        q = q[1..];
        long r = 0;
        for (int n = 100000; !q.IsEmpty && char.IsAsciiDigit(q[0]); n /= 10, q = q[1..]) r += n * (q[0] - '0');
        return r;
    }

    /// <summary>av_small_strptime: Y m d H (J: any number of hours) M S go to f[0..5]; other characters stand for themselves, a space for any number of them.</summary>
    private static bool Scan(ref ReadOnlySpan<char> text, string pattern, scoped Span<int> f)
    {
        var p = text;
        foreach (char c in pattern)
        {
            if (c == ' ')
            {
                while (!p.IsEmpty && p[0] is ' ' or (>= '\t' and <= '\r')) p = p[1..];
                continue;
            }
            var (at, min, max, digits) = c switch { 'Y' => (0, 0, 9999, 4), 'm' => (1, 1, 12, 2), 'd' => (2, 1, 31, 2), 'H' => (3, 0, 23, 2), 'J' => (3, 0, 9999, 4), 'M' => (4, 0, 59, 2), 'S' => (5, 0, 59, 2), _ => (-1, 0, 0, 0) };
            if (at < 0)
            {
                if (p.IsEmpty || p[0] != c) return false;
                p = p[1..];
                continue;
            }
            int n = 0, v = 0;
            for (; n < digits && n < p.Length && char.IsAsciiDigit(p[n]); n++) v = v * 10 + p[n] - '0';
            if (n == 0 || v < min || v > max) return false;
            f[at] = v;
            p = p[n..];
        }
        text = p;
        return true;
    }
}
