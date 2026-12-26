// Port of libavcodec/htmlsubtitles.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Subtitles;

/// <summary>ff_htmlmarkup_to_ass: the HTML-like tags of SubRip and SAMI.</summary>
internal static class HtmlMarkup
{
    private struct Font
    {
        public byte[]? Face;
        public uint Size, Color;
    }

    private static int ParseColor(ReadOnlySpan<byte> s)
    {
        int sharps = s.IndexOfAnyExcept((byte)'#');
        if (sharps > 1) s = s[(sharps - 1)..];
        s = s[..Math.Min(127, s.Span("\" >"u8))];
        try
        {
            uint c = ParseUtils.Color(System.Text.Encoding.Latin1.GetString(s));
            return (int)(c >> 24 | (c >> 16 & 0xff) << 8 | (c >> 8 & 0xff) << 16);
        }
        catch (SharpFFException e)
        {
            Log.Warn(e.Message);
            return -1;
        }
    }

    private static bool IsTagChar(byte c) => char.IsAsciiLetterOrDigit((char)c) || c is (byte)'_' or (byte)'/';

    public static void ToAss(ByteBuilder dst, ReadOnlySpan<byte> s)
    {
        // "\an" tags: a second one makes all braces with a backslash disappear
        int an = 0, depth = 0;
        bool lineStart = true, unclosedBrace = false;
        Font[]? stack = null;
        for (int i = 0; i < s.Length; i++)
        {
            byte c = s[i];
            switch (c)
            {
                case (byte)'\r': break;
                case (byte)'\n':
                    if (lineStart)
                    {
                        i = s.Length;
                        continue;
                    }
                    TrimSpaces(dst);
                    dst.Append("\\N"u8);
                    lineStart = true;
                    break;
                case (byte)' ':
                    if (!lineStart) dst.Append(c);
                    break;
                case (byte)'{':
                    var b = s[i..];
                    if (b.StartsWith("{\\an"u8) && CScan.IsDigit(b.At(4)) && b.At(5) == '}') an++;
                    if (!unclosedBrace && (an != 1 && b.At(1) == '\\' || b.At(2) == ':' && "CcFfoPSsYy"u8.IndexOf(b.At(1)) >= 0))
                    {
                        int close = b[2..].IndexOf((byte)'}');
                        if (close >= 0)
                        {
                            i += 2 + close;
                            lineStart = false;
                            continue;
                        }
                        unclosedBrace = true;
                    }
                    dst.Append(c);
                    break;
                case (byte)'<':
                    i = Tag(dst, s, i, ref stack, ref depth);
                    break;
                default:
                    dst.Append(c);
                    break;
            }
            if (s[i] is not ((byte)' ' or (byte)'\r' or (byte)'\n')) lineStart = false;
        }
        if (!dst.IsComplete) throw SharpFFException.InvalidData("subtitle text too long");
        while (dst.Span.EndsWith("\\N"u8)) dst.Truncate(dst.Length - 2);
        TrimSpaces(dst);
    }

    private static void TrimSpaces(ByteBuilder b)
    {
        if (b.IsComplete) b.Truncate(b.Span.TrimEnd((byte)' ').Length);
    }

    /// <summary>Handles the '&lt;' at i; returns the position of the last byte that was used.</summary>
    private static int Tag(ByteBuilder dst, ReadOnlySpan<byte> s, int i, ref Font[]? stack, ref int depth)
    {
        bool likely = true;
        for (; s.At(i + 1) == '<'; i++)
        {
            dst.Append((byte)'<');
            likely = false;
        }
        int slash = s.At(i + 1) == '/' ? 1 : 0;
        if (slash != 0) likely = true;
        var t = s.From(i + 1 + slash);
        t = t[..Math.Min(128, t.Length)];
        int len = t.IndexOfAny((byte)'<', (byte)'>');
        if (len < 0 || t[len] == '<')
        {
            dst.Append((byte)'<');
            return i;
        }
        t = t[..len];
        int end = i + len + 1 + slash;
        var name = t.TrimStart((byte)' ');
        if (name.Length < t.Length) likely = false;
        int space = name.IndexOf((byte)' ');
        var param = space < 0 ? default : name[(space + 1)..];
        if (space >= 0) name = name[..space];
        foreach (byte c in name) likely &= IsTagChar(c);

        if (System.Text.Ascii.EqualsIgnoreCase(name, "font"u8))
        {
            stack ??= new Font[16];
            if (slash != 0 && depth > 0) CloseFont(dst, stack[depth], stack[--depth]);
            else if (slash == 0 && depth < stack.Length - 1)
            {
                stack[depth + 1] = stack[depth];
                OpenFont(dst, ref stack[++depth], param, space >= 0);
            }
        }
        else if (name.Length == 1 && CScan.Lower(name[0]) is (byte)'b' or (byte)'i' or (byte)'s' or (byte)'u')
            dst.Append($"{{\\{(char)CScan.Lower(name[0])}{1 - slash}}}");
        else if (System.Text.Ascii.EqualsIgnoreCase(name, "br"u8) || System.Text.Ascii.EqualsIgnoreCase(name, "br/"u8)) dst.Append("\\N"u8);
        else if (likely)
        {
            if (slash == 0) Log.Warn($"Unrecognized tag {System.Text.Encoding.UTF8.GetString(name)}");
        }
        else
        {
            dst.Append((byte)'<');
            return i;
        }
        return end;
    }

    private static void CloseFont(ByteBuilder dst, in Font cur, in Font last)
    {
        if (cur.Size != 0)
        {
            if (last.Size == 0) dst.Append("{\\fs}"u8);
            else if (last.Size != cur.Size) dst.Append($"{{\\fs{(int)last.Size}}}");
        }
        if ((cur.Color & 0xff000000) != 0)
        {
            if ((last.Color & 0xff000000) == 0) dst.Append("{\\c}"u8);
            else if (last.Color != cur.Color) dst.Append($"{{\\c&H{last.Color & 0xffffff:X}&}}");
        }
        if (cur.Face is { Length: > 0 } face)
        {
            if (last.Face is not { Length: > 0 } old) dst.Append("{\\fn}"u8);
            else if (!old.AsSpan().SequenceEqual(face)) dst.Append($"{{\\fn{old}}}");
        }
    }

    private static void OpenFont(ByteBuilder dst, ref Font f, ReadOnlySpan<byte> p, bool any)
    {
        Span<long> a = stackalloc long[1];
        while (any)
        {
            bool size = p.StartsWithNoCase("size="u8), color = p.StartsWithNoCase("color="u8), face = p.StartsWithNoCase("face="u8);
            if (size || color || face)
            {
                p = p[(color ? 6 : 5)..];
                bool quoted = p.At(0) == '"';
                if (quoted) p = p[1..];
                if (size)
                {
                    if (CScan.Scan(p, "%u"u8, a) == 1) dst.Append($"{{\\fs{f.Size = (uint)a[0]}}}");
                }
                else if (color)
                {
                    if (ParseColor(p) is >= 0 and var c)
                    {
                        f.Color = 0xff000000 | (uint)c;
                        dst.Append($"{{\\c&H{c:X}&}}");
                    }
                }
                else
                {
                    int n = p.Span(quoted ? "\""u8 : " "u8);
                    f.Face = p[..Math.Min(127, n)].ToArray();
                    p = p[n..];
                    dst.Append($"{{\\fn{f.Face}}}");
                }
            }
            int next = p.IndexOf((byte)' ');
            any = next >= 0;
            if (any) p = p[(next + 1)..];
        }
    }
}
