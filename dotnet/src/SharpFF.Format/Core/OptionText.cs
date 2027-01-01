// Port of the text helpers of libavutil/{avstring,dict,opt}.c and libavformat/tee_common.c that muxers inside muxers need (LGPL-2.1-or-later).
using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>Reads typed values out of the option dictionary of a format, and option lists out of a string.</summary>
public static class OptionText
{
    private const string Blanks = " \n\t\r";

    /// <summary>av_get_token: up to one of <paramref name="term"/>; quotes and backslashes are resolved, blanks around it are removed.</summary>
    public static string GetToken(string s, ref int p, string term)
    {
        var b = new StringBuilder();
        int end = 0;
        while (p < s.Length && Blanks.Contains(s[p])) p++;
        while (p < s.Length && !term.Contains(s[p]))
        {
            char c = s[p++];
            if (c == '\\' && p < s.Length)
            {
                b.Append(s[p++]);
                end = b.Length;
            }
            else if (c == '\'')
            {
                while (p < s.Length && s[p] != '\'') b.Append(s[p++]);
                if (p >= s.Length) continue;
                p++;
                end = b.Length;
            }
            else b.Append(c);
        }
        while (b.Length > end && Blanks.Contains(b[^1])) b.Length--;
        return b.ToString();
    }

    private static bool IsKey(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '/' or '.';

    /// <summary>av_opt_get_key_value.</summary>
    public static (string Key, string Value) KeyValue(string s, ref int p, string separator, string pairs)
    {
        while (p < s.Length && Blanks.Contains(s[p])) p++;
        int start = p;
        while (p < s.Length && IsKey(s[p])) p++;
        string key = s[start..p];
        while (p < s.Length && Blanks.Contains(s[p])) p++;
        if (p >= s.Length || !separator.Contains(s[p])) throw SharpFFException.InvalidArgument($"No option found near \"{s[start..]}\"");
        p++;
        return (key, GetToken(s, ref p, pairs));
    }

    /// <summary>av_dict_parse_string.</summary>
    public static CodecOptions Dictionary(string? s, string separator = "=", string pairs = ":")
    {
        var d = new CodecOptions();
        if (s is null) return d;
        for (int p = 0; p < s.Length;)
        {
            string key = GetToken(s, ref p, separator);
            if (key.Length == 0 || p >= s.Length) throw SharpFFException.InvalidArgument($"Missing key or no key/value separator found after key '{key}'");
            p++;
            string value = GetToken(s, ref p, pairs);
            if (value.Length == 0) throw SharpFFException.InvalidArgument($"No value for key '{key}'");
            d[key] = value;
            if (p < s.Length) p++;
        }
        return d;
    }

    /// <summary>ff_tee_parse_slave_options: "[key=value:key=value]file name".</summary>
    public static CodecOptions Slave(string s, out string url)
    {
        var d = new CodecOptions();
        url = s;
        if (!s.StartsWith('[')) return d;
        int p = 1;
        if (p < s.Length && s[p] == ']') { url = s[2..]; return d; }
        while (true)
        {
            var (key, value) = KeyValue(s, ref p, "=", ":]");
            d[key] = value;
            if (p >= s.Length) throw SharpFFException.InvalidArgument($"Missing ] in '{s}'");
            if (s[p++] == ']') break;
        }
        url = s[p..];
        return d;
    }

    /// <summary>av_escape in the backslash mode with AV_ESCAPE_FLAG_WHITESPACE.</summary>
    public static string EscapeBlanks(string s)
    {
        var b = new StringBuilder();
        foreach (char c in s)
        {
            if (c is '\'' or '\\' || Blanks.Contains(c)) b.Append('\\');
            b.Append(c);
        }
        return b.ToString();
    }

    /// <summary>av_escape in the XML mode.</summary>
    public static string EscapeXml(string s, bool quotes = false)
    {
        s = s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        return quotes ? s.Replace("'", "&apos;").Replace("\"", "&quot;") : s;
    }

    /// <summary>av_basename.</summary>
    public static string BaseName(string path) => path.Length == 0 ? "." : path[(path.LastIndexOf('/') + 1)..];
    /// <summary>av_match_ext.</summary>
    public static bool HasExtension(string path, string extensions) =>
        path.LastIndexOf('.') is >= 0 and var i && extensions.Split(',').Contains(path[(i + 1)..], StringComparer.OrdinalIgnoreCase);

    public static string? Text(this CodecOptions o, string name) => o.GetValueOrDefault(name);
    public static bool Bool(this CodecOptions o, string name, bool def = false, bool auto = false) => o.GetValueOrDefault(name)?.ToLowerInvariant() switch
    {
        null => def,
        "1" or "true" or "y" or "yes" or "enable" or "enabled" or "on" => true,
        "0" or "" or "false" or "n" or "no" or "disable" or "disabled" or "off" => false,
        "auto" or "-1" when auto => def,
        var s => throw SharpFFException.InvalidArgument($"Unable to parse \"{name}\" option value \"{s}\" as boolean"),
    };

    public static long Long(this CodecOptions o, string name, long def, long min = long.MinValue, long max = long.MaxValue)
    {
        if (!o.TryGetValue(name, out var s)) return def;
        if (!long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v)) v = (long)Math.Round(Expr.Parse(s).Eval());
        return v >= min && v <= max ? v : throw SharpFFException.OutOfRange($"Value {v} for parameter '{name}' out of range [{min} - {max}]");
    }

    public static int Int(this CodecOptions o, string name, int def, int min = int.MinValue, int max = int.MaxValue) => (int)o.Long(name, def, min, max);
    /// <summary>AV_OPT_TYPE_DURATION: microseconds.</summary>
    public static long Duration(this CodecOptions o, string name, long def, long min = 0, long max = long.MaxValue)
    {
        if (!o.TryGetValue(name, out var s)) return def;
        long v = ParseUtils.Duration(s);
        return v >= min && v <= max ? v : throw SharpFFException.OutOfRange($"Value {v} for parameter '{name}' out of range [{min} - {max}]");
    }

    /// <summary>AV_OPT_TYPE_FLAGS: "a+b" replaces the default, "+a-b" changes it. Names are "name=value" pairs separated by blanks.</summary>
    public static int Flags(this CodecOptions o, string name, int def, params ReadOnlySpan<(string Name, int Value)> names)
    {
        if (!o.TryGetValue(name, out var s)) return def;
        int v = def;
        for (int p = 0; p < s.Length;)
        {
            char op = s[p] is '+' or '-' ? s[p++] : '\0';
            int start = p;
            while (p < s.Length && s[p] is not ('+' or '-')) p++;
            string word = s[start..p];
            int bits = 0;
            bool found = false;
            foreach (var (n, value) in names)
                if (n == word) (bits, found) = (value, true);
            if (!found) bits = Constant(word);
            v = op switch { '+' => v | bits, '-' => v & ~bits, _ => bits };
        }
        return v;
    }

    /// <summary>The value of a name, or a number from the lowest to the highest value of the names and the default.</summary>
    public static int Enum(this CodecOptions o, string name, int def, params ReadOnlySpan<(string Name, int Value)> names)
    {
        var (min, max) = (def, def);
        foreach (var (_, value) in names) (min, max) = (Math.Min(min, value), Math.Max(max, value));
        return o.Enum(name, def, (min, max), names);
    }

    public static int Enum(this CodecOptions o, string name, int def, (int Min, int Max) range, params ReadOnlySpan<(string Name, int Value)> names)
    {
        if (!o.TryGetValue(name, out var s)) return def;
        foreach (var (n, value) in names) if (n == s) return value;
        int v = Constant(s);
        return v >= range.Min && v <= range.Max ? v : throw SharpFFException.OutOfRange($"Value {v} for parameter '{name}' out of range [{range.Min} - {range.Max}]");
    }

    /// <summary>The value of an option with named constants that is not one of the names: a number in any form that av_expr_parse reads.</summary>
    internal static int Constant(string s)
    {
        try { return (int)Math.Round(Expr.Parse(s).Eval()); }
        catch (SharpFFException) { throw SharpFFException.InvalidArgument($"Undefined constant or missing '(' in '{s}'"); }
    }
}
