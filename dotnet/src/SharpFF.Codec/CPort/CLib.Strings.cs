// Port of libavutil/dict.c, avstring.c and the string functions of the C library, for translated code (LGPL-2.1-or-later).
#pragma warning disable CS8618, CS8981, IDE1006
using System.Text;
using SharpFF.Util;

namespace SharpFF.Codec.CPort;

internal abstract partial class CLib
{
    /// <summary>UTF-8 text of a C string.</summary>
    public static string Text(PS8 p)
    {
        if (p.IsNull) return "";
        int n = 0;
        while (p[n] != 0) n++;
        return Encoding.UTF8.GetString(p.U8().Bytes(n));
    }

    public static int av_dict_set(ref AVDictionary d, string key, PS8 value, int flags) => Set(ref d, key, value.IsNull ? null : Text(value), flags);
    public static int av_dict_set(ref AVDictionary d, PS8 key, PS8 value, int flags) => Set(ref d, Text(key), value.IsNull ? null : Text(value), flags);
    public static int av_dict_set(ref AVDictionary d, string key, string value, int flags) => Set(ref d, key, value, flags);
    public static int av_dict_set(ref AVDictionary d, PS8 key, string value, int flags) => Set(ref d, Text(key), value, flags);
    public static int av_dict_set_int(ref AVDictionary d, string key, long value, int flags) => Set(ref d, key, value.ToString(System.Globalization.CultureInfo.InvariantCulture), flags);
    public static int av_dict_set_int(ref AVDictionary d, PS8 key, long value, int flags) => av_dict_set_int(ref d, Text(key), value, flags);
    protected static int Set(ref AVDictionary d, string key, string? value, int flags)
    {
        d ??= new();
        int i = d.Items.FindIndex(x => string.Equals(x.Key, key, (flags & 1) != 0 ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && (flags & 16) != 0) return 0; // AV_DICT_DONT_OVERWRITE
        d.Version++;
        if (i >= 0)
        {   // the last entry takes the place of the old one, and the new one goes to the end
            if (value is not null && (flags & 32) != 0) value = d.Items[i].Value + value; // AV_DICT_APPEND
            d.Items[i] = d.Items[^1];
            d.Items.RemoveAt(d.Items.Count - 1);
        }
        if (value is not null) d.Items.Add(new(key, value));
        return 0;
    }
    public static AVDictionaryEntry av_dict_iterate(AVDictionary d, AVDictionaryEntry prev)
    {
        int i = prev is null ? 0 : prev.Index + 1;
        return d is null || i >= d.Items.Count ? null! : new() { key = Utf8(d.Items[i].Key), value = Utf8(d.Items[i].Value), Index = i };
    }
    public static AVDictionaryEntry av_dict_get(AVDictionary d, string key, AVDictionaryEntry? prev, int flags)
    {
        for (var e = av_dict_iterate(d, prev!); e is not null; e = av_dict_iterate(d, e))
        {
            string k = Text(e.key);
            if ((flags & 2) != 0 ? k.StartsWith(key, StringComparison.OrdinalIgnoreCase) : string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return e;
        }
        return null!;
    }
    protected static PS8 Utf8(string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        var p = PS8.New(b.Length + 1);
        b.CopyTo(p.A, 0);
        return p;
    }
    public static int av_match_ext(PS8 file, string ext) => AvMatch(Text(file), ext);
    private static int AvMatch(string file, string ext)
    {
        int i = file.LastIndexOf('.');
        return i >= 0 && ext.Split(',').Contains(file[(i + 1)..], StringComparer.OrdinalIgnoreCase) ? 1 : 0;
    }
    public static PS8 av_basename(PS8 p) => Utf8(Path.GetFileName(Text(p)));

    public static int av_stricmp(string a, string b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    public static int av_strcasecmp(PS8 a, PS8 b) => av_stricmp(Str(a), Str(b));
    public static int av_strcasecmp(PS8 a, string b) => av_stricmp(Str(a), b);
    public static int av_strncasecmp(PS8 a, string b, ulong n) { string x = Str(a); return av_stricmp(x.Length > (int)n ? x[..(int)n] : x, b.Length > (int)n ? b[..(int)n] : b); }
    public static int strncmp(string a, PS8 b, ulong n) => strncmp(b, a, n);
    public static int strncmp(PU8 a, string b, ulong n) => strncmp(a.S8(), b, n);
    public static int strncmp(string a, PU8 b, ulong n) => strncmp(b.S8(), a, n);
    public static ulong av_strlcpy(PS8 d, PS8 s, ulong n)
    {
        ulong i = 0;
        for (; i + 1 < n && s[(int)i] != 0; i++) d[(int)i] = s[(int)i];
        d[(int)i] = 0;
        return strlen(s);
    }
    public static PS8 av_strdup(string s) => Utf8(s);
    public static PS8 av_strdup(PS8 s) => Utf8(Text(s));
    private static PS8 At(PS8 s, int i) => i < 0 ? default : s + i;
    public static PS8 strstr(PS8 s, string t) => At(s, Str(s).IndexOf(t, StringComparison.Ordinal));
    public static PS8 av_stristr(PS8 s, string t) => At(s, Str(s).IndexOf(t, StringComparison.OrdinalIgnoreCase));
    public static PS8 strchr(PS8 s, int c) => At(s, Str(s).IndexOf((char)c));
    public static PS8 strrchr(PS8 s, int c) => At(s, Str(s).LastIndexOf((char)c));
    public static int atoi(PS8 s) => (int)strtol(s, null, 10);
    public static long strtol(PS8 s, object? _, int radix) { PS8 e = default; return strtol(s, ref e, radix); }
    public static long strtol(PS8 s, ref PS8 end, int radix)
    {
        ReadOnlySpan<byte> t = s.A.AsSpan(s.O);
        if (radix == 0)
        {
            int k = 0;
            while (k < t.Length && Space((char)t[k])) k++;
            if (k < t.Length && t[k] is (byte)'-' or (byte)'+') k++;
            radix = k >= t.Length || t[k] != '0' ? 10 : k + 2 < t.Length && (t[k + 1] | 0x20) == 'x' && char.IsAsciiHexDigit((char)t[k + 2]) ? 16 : 8;
        }
        long v = CScan.Strtol(t, radix, out int used);
        end = s + used;
        return v;
    }
    /// <summary>isspace; char.IsWhiteSpace also takes 0x85 and 0xA0.</summary>
    private static bool Space(char c) => c is ' ' or >= '\t' and <= '\r';
    public static double av_strtod(PS8 s, object? _) => Expr.ParseNumber(Str(s).AsSpan().TrimStart(" \t\n\v\f\r"), out int end);
    private static double ScanDouble(string t, int i, out int end)
    {
        while (i < t.Length && Space(t[i])) i++;
        var m = System.Text.RegularExpressions.Regex.Match(t[i..], @"^[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?");
        end = m.Success ? i + m.Length : i;
        return m.Success ? double.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
    }

    /// <summary>The conversions of sscanf that the demuxers use: %d %u %s %lf %*s with widths, and literal text.</summary>
    private static List<object> Scan(string t, string f)
    {
        var r = new List<object>();
        int i = 0;
        for (int k = 0; k < f.Length; k++)
        {
            if (Space(f[k])) { while (i < t.Length && Space(t[i])) i++; continue; }
            if (f[k] != '%') { if (i >= t.Length || t[i] != f[k]) return r; i++; continue; }
            bool skip = f[++k] == '*';
            if (skip) k++;
            int width = 0;
            while (f[k] is >= '0' and <= '9') width = width * 10 + f[k++] - '0';
            while (f[k] == 'l') k++;
            while (i < t.Length && Space(t[i])) i++;
            if (i >= t.Length) return r;
            int s = i;
            object v;
            switch (f[k])
            {
                case 's':
                    while (i < t.Length && !Space(t[i]) && (width == 0 || i - s < width)) i++;
                    v = t[s..i];
                    break;
                case 'f': { double x = ScanDouble(t, i, out i); v = x; break; }
                default:
                {
                    PS8 p = S(width > 0 && width < t.Length - i ? t.Substring(i, width) : t[i..]), e = default;
                    v = strtol(p, ref e, 10);
                    i += e.IsNull ? 0 : e - p;
                    break;
                }
            }
            if (i == s) return r;
            if (!skip) r.Add(v);
        }
        return r;
    }
    private static void Put(PS8 d, object v) { var s = (string)v; for (int i = 0; i < s.Length; i++) d[i] = (sbyte)s[i]; d[s.Length] = 0; }
    public static int sscanf(PS8 s, string f, ref int a) { var r = Scan(Str(s), f); if (r.Count > 0) a = (int)(long)r[0]; return r.Count; }
    public static int sscanf(PS8 s, string f, ref uint a) { var r = Scan(Str(s), f); if (r.Count > 0) a = (uint)(long)r[0]; return r.Count; }
    public static int sscanf(PS8 s, string f, ref long a) { var r = Scan(Str(s), f); if (r.Count > 0) a = (long)r[0]; return r.Count; }
    public static int av_sscanf(PS8 s, string f, ref double a) { var r = Scan(Str(s), f); if (r.Count > 0) a = (double)r[0]; return r.Count; }
    public static int sscanf(PS8 s, string f, ref int a, ref int b, ref int c)
    {
        var r = Scan(Str(s), f);
        if (r.Count > 0) a = (int)(long)r[0];
        if (r.Count > 1) b = (int)(long)r[1];
        if (r.Count > 2) c = (int)(long)r[2];
        return r.Count;
    }
    public static int sscanf(PS8 s, string f, ref long a, ref long b, ref long c)
    {
        var r = Scan(Str(s), f);
        if (r.Count > 0) a = (long)r[0];
        if (r.Count > 1) b = (long)r[1];
        if (r.Count > 2) c = (long)r[2];
        return r.Count;
    }
    public static int sscanf(PS8 s, string f, ref uint a, ref uint b, ref uint c, ref uint d)
    {
        var r = Scan(Str(s), f);
        if (r.Count > 0) a = (uint)(long)r[0];
        if (r.Count > 1) b = (uint)(long)r[1];
        if (r.Count > 2) c = (uint)(long)r[2];
        if (r.Count > 3) d = (uint)(long)r[3];
        return r.Count;
    }
    public static int sscanf(PS8 s, string f, ref int a, ref int b, ref int c, ref int d, ref int e, ref int g)
    {
        var r = Scan(Str(s), f);
        if (r.Count == 6) (a, b, c, d, e, g) = ((int)(long)r[0], (int)(long)r[1], (int)(long)r[2], (int)(long)r[3], (int)(long)r[4], (int)(long)r[5]);
        return r.Count;
    }
    public static int sscanf(PS8 s, string f, ref uint a, ref uint b, ref uint c, ref uint d, ref uint e, ref uint g)
    {
        var r = Scan(Str(s), f);
        if (r.Count == 6) (a, b, c, d, e, g) = ((uint)(long)r[0], (uint)(long)r[1], (uint)(long)r[2], (uint)(long)r[3], (uint)(long)r[4], (uint)(long)r[5]);
        return r.Count;
    }
    public static int sscanf(PS8 s, string f, PU32 a, PU32 b, PU32 c, PU32 d)
    {
        uint w = 0, x = 0, y = 0, z = 0;
        int n = sscanf(s, f, ref w, ref x, ref y, ref z);
        (a.V, b.V, c.V, d.V) = (w, x, y, z);
        return n;
    }
    public static int sscanf(PS8 s, string f, PS8 a) { var r = Scan(Str(s), f); if (r.Count > 0) Put(a, r[0]); return r.Count; }
    public static int sscanf(PS8 s, string f, PS8 a, PS8 b) { var r = Scan(Str(s), f); if (r.Count > 0) Put(a, r[0]); if (r.Count > 1) Put(b, r[1]); return r.Count; }

    /// <summary>%d and %u with optional zero padding, width and precision.</summary>
    public static int snprintf(PS8 d, ulong n, string f, params ReadOnlySpan<long> v)
    {
        var b = new System.Text.StringBuilder();
        for (int i = 0, k = 0; i < f.Length; i++)
        {
            if (f[i] != '%') { b.Append(f[i]); continue; }
            int width = 0, digits = 1;
            bool zero = f[++i] == '0';
            for (; char.IsAsciiDigit(f[i]); i++) width = width * 10 + f[i] - '0';
            if (f[i] == '.') for (i++, digits = 0, zero = false; char.IsAsciiDigit(f[i]); i++) digits = digits * 10 + f[i] - '0';
            bool wide = f[i] == 'l';
            while (f[i] == 'l') i++;
            long x = wide ? v[k++] : f[i] == 'u' ? (uint)v[k++] : (int)v[k++]; // the format decides, not the type of the argument
            b.Append(x.ToString("D" + (zero ? Math.Max(digits, x < 0 ? width - 1 : width) : digits), System.Globalization.CultureInfo.InvariantCulture).PadLeft(width));
        }
        av_strlcpy(d, Utf8(b.ToString()), n);
        return b.Length;
    }
    public static int snprintf(PS8 d, ulong n, string f, double v)
    {
        string number = double.IsInfinity(v) ? v > 0 ? "inf" : "-inf" : double.IsNaN(v) ? "nan" : v.ToString("F6", System.Globalization.CultureInfo.InvariantCulture);
        string s = f.Replace("%f", number);
        av_strlcpy(d, Utf8(s), n);
        return s.Length;
    }
    public static PS8 ff_data_to_hex(PS8 d, PU8 s, int n, int lower)
    {
        for (int i = 0; i < n; i++)
        {
            string h = s[i].ToString(lower != 0 ? "x2" : "X2");
            (d[2 * i], d[2 * i + 1]) = ((sbyte)h[0], (sbyte)h[1]);
        }
        d[2 * n] = 0;
        return d;
    }
    public static uint av_xiphlacing(PU8 s, uint v)
    {
        uint n = 0;
        while (v >= 0xff) { s.Put(0xff); v -= 0xff; n++; }
        s.V = (byte)v;
        return n + 1;
    }
    public static int sscanf(PS8 s, string f, ref float a) { var r = Scan(Str(s), f); if (r.Count > 0) a = (float)(double)r[0]; return r.Count; }
    public static int sscanf(PS8 s, string f, ref int a, ref int b)
    {
        var r = Scan(Str(s), f);
        if (r.Count > 0) a = (int)(long)r[0];
        if (r.Count > 1) b = (int)(long)r[1];
        return r.Count;
    }
    public static int sscanf(PS8 s, string f, ref int a, ref int b, ref int c, ref int d)
    {
        uint w = (uint)a, x = (uint)b, y = (uint)c, z = (uint)d;
        int n = sscanf(s, f, ref w, ref x, ref y, ref z);
        (a, b, c, d) = ((int)w, (int)x, (int)y, (int)z);
        return n;
    }
    public static int sscanf(PS8 s, string f, PS32 a, PS32 b, PS32 c) { int x = 0, y = 0, z = 0, n = sscanf(s, f, ref x, ref y, ref z); (a.V, b.V, c.V) = (x, y, z); return n; }
    /// <summary>av_timecode_make_smpte_tc_string2 for 25 or fewer frames per second.</summary>
    public static PS8 av_timecode_make_smpte_tc_string2(PS8 buf, AVRational rate, uint t, int preventDf, int skipField)
    {
        static uint Bcd(uint v, int tens) => (v >> 4 & (uint)tens) is var t && (t > 9 || (v & 15) > 9) ? 0 : t * 10 + (v & 15);
        uint hh = Bcd(t & 0x3f, 3), mm = Bcd(t >> 8 & 0x7f, 7), ss = Bcd(t >> 16 & 0x7f, 7), ff = Bcd(t >> 24 & 0x3f, 3);
        bool drop = (t & 1u << 30) != 0 && preventDf == 0;
        av_strlcpy(buf, Utf8($"{hh:00}:{mm:00}:{ss:00}{(drop ? ';' : ':')}{ff:00}"), 23);
        return buf;
    }
    /// <summary>qsort of structures (a merge sort in glibc, so equal elements keep their order)</summary>
    public static void qsort<T>(SPtr<T> p, ulong n, ulong size, Func<object, object, int> cmp) where T : class
    {
        for (int i = 1; i < (int)n; i++)
        {
            T v = p[i];
            int k = i;
            for (; k > 0 && cmp(p[k - 1], v) > 0; k--) p[k] = p[k - 1];
            p[k] = v;
        }
    }
}
