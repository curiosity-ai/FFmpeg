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

    /// <summary>av_parse_video_size.</summary>
    /// <summary>A number with av_strtod's prefixes and postfixes.</summary>
    public static double Number(string s) => Expr.ParseNumber(s, out int n) is var v && n == s.Length && n > 0 ? v : throw SharpFFException.InvalidArgument($"Invalid number '{s}'");

    public static (int Width, int Height) VideoSize(string s)
    {
        if (s_sizes.TryGetValue(s, out var a)) return a;
        int i = 0;
        while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
        if (i > 0 && i + 1 < s.Length && int.TryParse(s.AsSpan(0, i), out int w) && int.TryParse(s.AsSpan(i + 1), NumberStyles.None, null, out int h) && w > 0 && h > 0) return (w, h);
        throw SharpFFException.InvalidArgument($"invalid video size '{s}'");
    }

    /// <summary>av_parse_ratio: "a:b" or an expression approximated with terms up to <paramref name="max"/>.</summary>
    public static Rational Ratio(string s, int max)
    {
        int c = s.IndexOf(':');
        if (c > 0 && int.TryParse(s.AsSpan(0, c), out int n) && int.TryParse(s.AsSpan(c + 1), out int d))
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
        if (alpha.IsEmpty) return rgba;
        double a;
        if (alpha.StartsWith("0x")) a = uint.TryParse(alpha[2..], NumberStyles.AllowHexSpecifier, null, out uint h) ? h : 256;
        else
        {
            a = Expr.Strtod(alpha, out int len);
            a = len != alpha.Length || a is < 0 or > 1 ? 256 : 255 * a;
        }
        return a is >= 0 and <= 255 ? rgba & ~255u | (byte)a : throw SharpFFException.InvalidArgument($"Invalid alpha value specifier '{alpha}' in '{s}'");
    }

    /// <summary>av_parse_time with duration = 1; microseconds.</summary>
    public static long Duration(string s)
    {
        var bad = SharpFFException.InvalidArgument($"invalid duration '{s}'");
        int i = 0;
        bool negative = s.StartsWith('-');
        if (negative) i++;
        if (i < s.Length && s[i] == '+' && !s.Contains(':')) i++; // strtoll takes a sign
        long Number()
        {
            int b = i;
            while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
            return i > b && long.TryParse(s.AsSpan(b, i - b), out long v) ? v : throw bad;
        }
        long t = Number();
        for (int parts = 0; parts < 2 && i < s.Length && s[i] == ':'; parts++)
        {
            i++;
            long v = Number();
            if (v > 60) throw bad;
            t = t * 60 + v;
        }
        long micro = 0, suffix = 1000000;
        if (i < s.Length && s[i] == '.')
        {
            i++;
            for (int n = 100000; i < s.Length && char.IsAsciiDigit(s[i]); i++, n /= 10) micro += n * (s[i] - '0');
        }
        var rest = s.AsSpan(i);
        if (rest.SequenceEqual("ms")) (suffix, micro) = (1000, micro / 1000);
        else if (rest.SequenceEqual("us")) (suffix, micro) = (1, 0);
        else if (!rest.IsEmpty && !rest.SequenceEqual("s")) throw bad;
        if (t > (long.MaxValue - micro) / suffix) throw bad;
        t = t * suffix + micro;
        return negative ? -t : t;
    }
}
