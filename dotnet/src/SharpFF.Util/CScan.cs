// The parts of the C library that the text parsers rely on: sscanf, strtol, string searches (semantics of ISO C, see libavutil/avsscanf.c, LGPL-2.1-or-later).
using System.Globalization;

namespace SharpFF.Util;

/// <summary>C string functions on byte spans. A string ends at the end of its span or at a zero byte.</summary>
public static class CScan
{
    /// <summary>The byte at i, or 0 past the end.</summary>
    public static byte At(this ReadOnlySpan<byte> s, int i) => (uint)i < (uint)s.Length ? s[i] : (byte)0;
    public static byte At(this Span<byte> s, int i) => (uint)i < (uint)s.Length ? s[i] : (byte)0;
    /// <summary>Rest of the string from i; empty past the end.</summary>
    public static ReadOnlySpan<byte> From(this ReadOnlySpan<byte> s, int i) => (uint)i < (uint)s.Length ? s[i..] : default;
    /// <summary>The bytes before the first zero.</summary>
    public static ReadOnlySpan<byte> CString(this ReadOnlySpan<byte> s) => s.IndexOf((byte)0) is >= 0 and var n ? s[..n] : s;
    public static ReadOnlySpan<byte> CString(this Span<byte> s) => CString((ReadOnlySpan<byte>)s);
    /// <summary>strcspn.</summary>
    public static int Span(this ReadOnlySpan<byte> s, ReadOnlySpan<byte> stop) => s.IndexOfAny(stop) is >= 0 and var n ? n : s.Length;
    public static bool IsSpace(int c) => c is ' ' or >= '\t' and <= '\r';
    public static bool IsDigit(int c) => c is >= '0' and <= '9';
    public static byte Lower(byte c) => c is >= (byte)'A' and <= (byte)'Z' ? (byte)(c ^ 0x20) : c;
    public static byte Upper(byte c) => c is >= (byte)'a' and <= (byte)'z' ? (byte)(c ^ 0x20) : c;

    /// <summary>av_strncasecmp(s, prefix, strlen(prefix)) == 0.</summary>
    public static bool StartsWithNoCase(this ReadOnlySpan<byte> s, ReadOnlySpan<byte> prefix) =>
        s.Length >= prefix.Length && System.Text.Ascii.EqualsIgnoreCase(s[..prefix.Length], prefix);

    /// <summary>av_stristr; -1 when absent.</summary>
    public static int IndexOfNoCase(this ReadOnlySpan<byte> s, ReadOnlySpan<byte> needle)
    {
        ReadOnlySpan<byte> first = [Lower(needle[0]), Upper(needle[0])];
        for (int i = 0; ; i++)
        {
            int n = s[i..].IndexOfAny(first);
            if (n < 0) return -1;
            i += n;
            if (s[i..].StartsWithNoCase(needle)) return i;
        }
    }

    /// <summary>strtoll with saturation; used is 0 when there is no number.</summary>
    public static long Strtol(ReadOnlySpan<byte> s, int radix, out int used) => (long)Integer(s, radix, int.MaxValue, false, out used);
    /// <summary>strtol with base 0: decimal, 0x hexadecimal or 0 octal.</summary>
    public static long Strtol(ReadOnlySpan<char> s, out int used)
    {
        int p = 0;
        used = 0;
        while (p < s.Length && s[p] is ' ' or (>= '\t' and <= '\r')) p++;
        bool negative = p < s.Length && s[p] == '-';
        if (p < s.Length && s[p] is '+' or '-') p++;
        uint radix = 10;
        if (p < s.Length && s[p] == '0')
        {
            radix = 8;
            if (p + 2 < s.Length && s[p + 1] is 'x' or 'X' && char.IsAsciiHexDigit(s[p + 2])) (radix, p) = (16, p + 2);
        }
        ulong v = 0, limit = negative ? 1UL << 63 : long.MaxValue;
        for (; p < s.Length && char.IsAsciiHexDigit(s[p]) && (uint)(s[p] <= '9' ? s[p] - '0' : (s[p] | 0x20) - 'a' + 10) is var d && d < radix; used = ++p)
            v = v > (limit - d) / radix ? limit : v * radix + d;
        return negative ? -(long)v : (long)v;
    }

    public static long Strtol(ReadOnlySpan<byte> s, int radix = 10) => Strtol(s, radix, out _);

    private static ulong Integer(ReadOnlySpan<byte> s, int radix, int width, bool unsigned, out int used)
    {
        int i = 0;
        used = 0;
        while (IsSpace(s.At(i))) i++;
        int end = (int)Math.Min(s.Length, (long)i + width);
        s = s[..end];
        bool neg = s.At(i) == '-';
        if (neg || s.At(i) == '+') i++;
        if (radix == 16 && s.At(i) == '0' && (s.At(i + 1) | 0x20) == 'x' && Digit(s.At(i + 2)) < 16) i += 2;
        ulong v = 0;
        bool over = false;
        for (; i < s.Length; i++)
        {
            int d = Digit(s[i]);
            if (d >= radix) break;
            used = i + 1;
            if (v > (ulong.MaxValue - (ulong)d) / (ulong)radix) over = true;
            else v = v * (ulong)radix + (ulong)d;
        }
        if (unsigned) return over ? ulong.MaxValue : neg ? 0 - v : v;
        if (neg) return over || v > 1UL << 63 ? 1UL << 63 : 0 - v;
        return over || v > long.MaxValue ? long.MaxValue : v;
    }

    private static int Digit(int c) => c switch { >= '0' and <= '9' => c - '0', >= 'a' and <= 'f' => c - 'a' + 10, >= 'A' and <= 'F' => c - 'A' + 10, _ => 99 };

    /// <summary>strtod for decimal numbers; used is 0 when there is no number.</summary>
    public static double Strtod(ReadOnlySpan<byte> s, out int used, int width = int.MaxValue)
    {
        int i = 0, digits = 0;
        used = 0;
        while (IsSpace(s.At(i))) i++;
        s = s[..(int)Math.Min(s.Length, (long)i + width)];
        int start = i;
        if (s.At(i) is (byte)'-' or (byte)'+') i++;
        for (; IsDigit(s.At(i)); i++) digits++;
        if (s.At(i) == '.') for (i++; IsDigit(s.At(i)); i++) digits++;
        if (digits == 0) return 0;
        if ((s.At(i) | 0x20) == 'e')
        {
            int e = i + 1;
            if (s.At(e) is (byte)'-' or (byte)'+') e++;
            if (IsDigit(s.At(e)))
            {
                while (IsDigit(s.At(e))) e++;
                i = e;
            }
        }
        used = i;
        return double.Parse(s[start..i], NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// sscanf with %d %u %x %f %c %s %[set] %n, widths, length modifiers (ignored) and %*. Results go to args in order: integers and %n as they
    /// are, %f as the bits of a double, %c as the byte, %s and %[ as start position &lt;&lt; 32 | length (see <see cref="Text"/>).
    /// Returns the number of conversions like C (-1 if the input ends before the first one). Unreached arguments keep their value.
    /// </summary>
    public static int Scan(ReadOnlySpan<byte> s, ReadOnlySpan<byte> format, Span<long> args)
    {
        int i = 0, count = 0, a = 0;
        for (int f = 0; f < format.Length; f++)
        {
            byte c = format[f];
            if (IsSpace(c))
            {
                while (IsSpace(s.At(i))) i++;
                continue;
            }
            if (c != '%' || format[f + 1] == '%')
            {
                if (c == '%') f++;
                if (s.At(i) != c) return Fail(s, i, count);
                i++;
                continue;
            }
            f++;
            bool skip = format[f] == '*';
            if (skip) f++;
            int width = 0;
            while (IsDigit(format[f])) width = width * 10 + format[f++] - '0';
            while (format[f] is (byte)'l' or (byte)'h') f++;
            long value;
            c = format[f];
            if (c == 'n')
            {
                args[a++] = i;
                continue;
            }
            if (c is not ((byte)'c' or (byte)'[')) while (IsSpace(s.At(i))) i++;
            if (s.At(i) == 0) return Fail(s, i, count);
            int start = i;
            switch (c)
            {
                case (byte)'c':
                    value = s[i++];
                    break;
                case (byte)'s' or (byte)'[':
                    ReadOnlySpan<byte> set = default;
                    bool not = true;
                    if (c == '[')
                    {
                        not = format[f + 1] == '^';
                        if (not) f++;
                        int from = ++f;
                        while (format[f] != ']' || f == from) f++;
                        set = format[from..f];
                    }
                    if (width == 0) width = int.MaxValue;
                    while (s.At(i) != 0 && i - start < width && (c == 's' ? !IsSpace(s[i]) : InSet(set, s[i]) != not)) i++;
                    if (i == start) return count;
                    value = (long)start << 32 | (uint)(i - start);
                    break;
                default:
                    int used;
                    if (width == 0) width = int.MaxValue;
                    value = c == 'f' ? BitConverter.DoubleToInt64Bits(Strtod(s[i..], out used, width))
                        : (long)Integer(s[i..], (c | 0x20) == 'x' ? 16 : 10, width, c != 'd', out used);
                    if (used == 0) return count;
                    i += used;
                    break;
            }
            if (skip) continue;
            args[a++] = value;
            count++;
        }
        return count;
    }

    /// <summary>The text of a %s or %[ conversion.</summary>
    public static ReadOnlySpan<byte> Text(ReadOnlySpan<byte> s, long arg) => s.Slice((int)(arg >> 32), (int)arg);

    private static int Fail(ReadOnlySpan<byte> s, int i, int count) => count == 0 && s.At(i) == 0 ? -1 : count;

    private static bool InSet(ReadOnlySpan<byte> set, byte c)
    {
        for (int i = 0; i < set.Length; i++)
        {
            if (i + 2 < set.Length && set[i + 1] == '-')
            {
                if (c >= set[i] && c <= set[i + 2]) return true;
                i += 2;
            }
            else if (set[i] == c) return true;
        }
        return false;
    }
}
