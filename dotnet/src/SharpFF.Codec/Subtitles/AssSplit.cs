// Port of libavcodec/ass_split.{c,h} (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Subtitles;

/// <summary>The parts of ASSStyle that encoders use.</summary>
internal sealed class AssStyle
{
    public byte[]? Name, FontName;
    public int FontSize, PrimaryColor, BackColor, Bold, Italic, Underline, Alignment, MarginL, MarginR, MarginV;
}

/// <summary>Receives the text and override codes of an event. Methods that an encoder does not need do nothing.</summary>
internal abstract class AssCallbacks
{
    public abstract void Text(ReadOnlySpan<byte> text);
    public abstract void NewLine();
    /// <param name="close">1 closes, 0 opens, -1 resets to the style.</param>
    public virtual void Style(byte style, int close) { }
    public virtual void Color(uint color, int id) { }
    public virtual void Alpha(int alpha, int id) { }
    /// <param name="name">Empty: reset.</param>
    public virtual void FontName(ReadOnlySpan<byte> name) { }
    public virtual void FontSize(int size) { }
    public virtual void Alignment(int alignment) { }
    public virtual void CancelOverrides(ReadOnlySpan<byte> style) { }
    public virtual void Karaoke(uint duration) { }
    public virtual void End() { }
}

/// <summary>The styles and script info of an ASS header.</summary>
internal sealed class AssHeader
{
    private enum Field { None, PlayResX, PlayResY, Name, FontName, FontSize, Primary, Back, Bold, Italic, Underline, Alignment, SsaAlignment, MarginL, MarginR, MarginV }

    private sealed class Section(string name, string? line, params (string, Field)[] fields)
    {
        public readonly byte[] Name = System.Text.Encoding.ASCII.GetBytes(name);
        public readonly byte[]? Line = line is null ? null : System.Text.Encoding.ASCII.GetBytes(line);
        public readonly (byte[] Name, Field Id)[] Fields = Array.ConvertAll(fields, static f => (System.Text.Encoding.ASCII.GetBytes(f.Item1), f.Item2));
    }

    // Fields without an id are parsed by C, too, but no encoder looks at them.
    private static readonly Section[] s_sections =
    [
        new("Script Info", null, ("ScriptType", 0), ("Collisions", 0), ("PlayResX", Field.PlayResX), ("PlayResY", Field.PlayResY), ("Timer", 0)),
        new("V4+ Styles", "Style", ("Name", Field.Name), ("Fontname", Field.FontName), ("Fontsize", Field.FontSize), ("PrimaryColour", Field.Primary),
            ("SecondaryColour", 0), ("OutlineColour", 0), ("BackColour", Field.Back), ("Bold", Field.Bold), ("Italic", Field.Italic), ("Underline", Field.Underline),
            ("StrikeOut", 0), ("ScaleX", 0), ("ScaleY", 0), ("Spacing", 0), ("Angle", 0), ("BorderStyle", 0), ("Outline", 0), ("Shadow", 0), ("Alignment", Field.Alignment),
            ("MarginL", Field.MarginL), ("MarginR", Field.MarginR), ("MarginV", Field.MarginV), ("Encoding", 0)),
        new("V4 Styles", "Style", ("Name", Field.Name), ("Fontname", Field.FontName), ("Fontsize", Field.FontSize), ("PrimaryColour", Field.Primary),
            ("SecondaryColour", 0), ("TertiaryColour", 0), ("BackColour", Field.Back), ("Bold", Field.Bold), ("Italic", Field.Italic), ("BorderStyle", 0), ("Outline", 0),
            ("Shadow", 0), ("Alignment", Field.SsaAlignment), ("MarginL", Field.MarginL), ("MarginR", Field.MarginR), ("MarginV", Field.MarginV), ("AlphaLevel", 0), ("Encoding", 0)),
        new("Events", "Dialogue"),
    ];

    private readonly List<int>?[] _order = new List<int>?[s_sections.Length];
    private int _section = -1;

    public List<AssStyle> Styles { get; } = [];
    public int PlayResX, PlayResY;

    /// <summary>ff_ass_split.</summary>
    public AssHeader(ReadOnlySpan<byte> header)
    {
        var s = header.CString();
        if (s.StartsWith("\uFEFF"u8)) s = s[3..];
        Span<long> a = stackalloc long[2];
        while (!s.IsEmpty)
        {
            bool found = CScan.Scan(s, "[%15[0-9A-Za-z+ ]]%c"u8, a) == 2;
            var name = found ? CScan.Text(s, a[0]) : default;
            s = NextLine(s);
            for (int i = 0; found && i < s_sections.Length; i++)
            {
                if (!name.SequenceEqual(s_sections[i].Name)) continue;
                _section = i;
                s = ParseSection(s);
            }
        }
    }

    private static ReadOnlySpan<byte> NextLine(ReadOnlySpan<byte> s) => s.From(s.Span("\n"u8) + 1);
    private static ReadOnlySpan<byte> SkipSpace(ReadOnlySpan<byte> s) => s.TrimStart((byte)' ');
    private static bool IsEol(byte c) => c is (byte)'\r' or (byte)'\n' or 0;

    private static int FindField(Section sec, ReadOnlySpan<byte> prefix)
    {
        for (int i = 0; i < sec.Fields.Length; i++) if (sec.Fields[i].Name.AsSpan().StartsWith(prefix)) return i;
        return -1;
    }

    /// <summary>ass_split_section: parses up to the next line that starts with '['.</summary>
    private ReadOnlySpan<byte> ParseSection(ReadOnlySpan<byte> s)
    {
        for (; !s.IsEmpty; s = NextLine(s))
        {
            if (s[0] == '[')
            {
                _section = -1;
                break;
            }
            if (s[0] == ';' || s[0] == '!' && s.At(1) == ':') continue; // comments
            int len = s.Span(":\r\n"u8);
            var key = s[..len];
            bool colon = s.At(len) == ':';
            // a style or event line switches to its section, whatever the headline says
            if (colon && !(s_sections[_section].Line is { } own && own.AsSpan().StartsWith(key)))
                for (int i = 0; i < s_sections.Length; i++)
                    if (s_sections[i].Line is { } l && l.AsSpan().StartsWith(key))
                    {
                        _section = i;
                        break;
                    }
            var sec = s_sections[_section];
            if (sec.Line is null)
            {
                if (colon && FindField(sec, key) is >= 0 and var f) Convert(sec.Fields[f].Id, null, SkipSpace(s[(len + 1)..]));
                continue;
            }
            if (sec.Fields.Length == 0) continue; // events in the header are not used
            ref var order = ref _order[_section];
            if (order is null && s.StartsWith("Format:"u8))
            {
                order = [];
                for (var p = s[7..]; !IsEol(p.At(0));)
                {
                    p = SkipSpace(p);
                    int n = p.Span(", \r\n"u8);
                    order.Add(FindField(sec, p[..n]));
                    p = SkipSpace(p[(n + (p.At(n) == ',' ? 1 : 0))..]);
                }
            }
            else if (colon && key.SequenceEqual(sec.Line))
            {
                var style = new AssStyle();
                Styles.Add(style);
                order ??= [.. Enumerable.Range(0, sec.Fields.Length)];
                var p = s[(len + 1)..];
                for (int i = 0; i < order.Count && !IsEol(p.At(0)); i++)
                {
                    bool last = i == order.Count - 1;
                    p = SkipSpace(p);
                    if (order[i] >= 0) Convert(sec.Fields[order[i]].Id, style, p);
                    p = p[p.Span(last ? "\r\n"u8 : ",\r\n"u8)..];
                    if (!last && !p.IsEmpty) p = p[1..];
                    p = SkipSpace(p);
                }
            }
        }
        return s;
    }

    // Numbers are read with sscanf, which skips line ends; so s is the rest of the file, not of the line.
    private void Convert(Field id, AssStyle? st, ReadOnlySpan<byte> s)
    {
        static void Int(ReadOnlySpan<byte> s, ref int v)
        {
            Span<long> a = stackalloc long[1];
            if (CScan.Scan(s, "%d"u8, a) == 1) v = (int)a[0];
        }
        static void ParseColor(ReadOnlySpan<byte> s, ref int v)
        {
            Span<long> a = stackalloc long[1];
            if (CScan.Scan(s, "&H%8x"u8, a) == 1) v = (int)a[0];
            else Int(s, ref v);
        }
        switch (id)
        {
            case Field.PlayResX: Int(s, ref PlayResX); return;
            case Field.PlayResY: Int(s, ref PlayResY); return;
        }
        if (st is null) return;
        switch (id)
        {
            // only the last field may contain a comma, and names are never last in a sensible file
            case Field.Name: st.Name = s[..s.Span(",\r\n"u8)].ToArray(); break;
            case Field.FontName: st.FontName = s[..s.Span(",\r\n"u8)].ToArray(); break;
            case Field.FontSize: Int(s, ref st.FontSize); break;
            case Field.Primary: ParseColor(s, ref st.PrimaryColor); break;
            case Field.Back: ParseColor(s, ref st.BackColor); break;
            case Field.Bold: Int(s, ref st.Bold); break;
            case Field.Italic: Int(s, ref st.Italic); break;
            case Field.Underline: Int(s, ref st.Underline); break;
            case Field.Alignment: Int(s, ref st.Alignment); break;
            case Field.SsaAlignment:
                int v = int.MinValue;
                Int(s, ref v);
                if (v != int.MinValue) st.Alignment = v + ((v & 4) >> 1) - ((v & 8) != 0 ? 5 : 0);
                break;
            case Field.MarginL: Int(s, ref st.MarginL); break;
            case Field.MarginR: Int(s, ref st.MarginR); break;
            case Field.MarginV: Int(s, ref st.MarginV); break;
        }
    }

    /// <summary>ff_ass_style_get.</summary>
    public AssStyle? Style(ReadOnlySpan<byte> name)
    {
        if (name.IsEmpty) name = "Default"u8;
        foreach (var s in Styles) if (s.Name is not null && name.SequenceEqual(s.Name)) return s;
        return null;
    }

    /// <summary>ff_ass_split_dialog, for the two fields that encoders use.</summary>
    public static void SplitDialog(ReadOnlySpan<byte> s, out ReadOnlySpan<byte> style, out ReadOnlySpan<byte> text)
    {
        s = s.CString();
        style = default;
        for (int i = 0; i < 8; i++)
        {
            s = SkipSpace(s);
            int n = s.Span(","u8);
            if (i == 2) style = s[..n];
            s = s.From(n + 1);
        }
        text = SkipSpace(s);
    }

    /// <summary>ff_ass_split_override_codes; false for an unclosed brace.</summary>
    public static bool SplitOverrides(AssCallbacks cb, ReadOnlySpan<byte> s)
    {
        Span<long> a = stackalloc long[9];
        int start = 0, i = 0;
        while (i < s.Length)
        {
            bool newLine = s[i] == '\\' && s.At(i + 1) is (byte)'n' or (byte)'N', codes = s[i] == '{' && s.At(i + 1) == '\\';
            if (!newLine && !codes)
            {
                i++;
                continue;
            }
            if (i > start) cb.Text(s[start..i]);
            if (newLine)
            {
                cb.NewLine();
                start = i += 2;
                continue;
            }
            i++;
            while (s.At(i) == '\\') i += Code(cb, s[i..], a) - 1;
            if (s.At(i) != '}') return false;
            start = ++i;
        }
        if (i > start) cb.Text(s[start..i]);
        cb.End();
        return true;
    }

    /// <summary>One override code; returns its length including the character that ends it.</summary>
    private static int Code(AssCallbacks cb, ReadOnlySpan<byte> s, Span<long> a)
    {
        if (CScan.Scan(s, "\\%1[bisu]%1[01\\}]%n"u8, a) > 1)
        {
            int close = CScan.Text(s, a[1])[0] switch { (byte)'0' => 1, (byte)'1' => 0, _ => -1 };
            cb.Style(s[1], close);
            return (int)a[2] + (close != -1 ? 1 : 0);
        }
        if (CScan.Scan(s, "\\c%1[\\}]%n"u8, a) > 0) { cb.Color(uint.MaxValue, 0); return (int)a[1]; }
        if (CScan.Scan(s, "\\c&H%X&%1[\\}]%n"u8, a) > 1) { cb.Color((uint)a[0], 0); return (int)a[2]; }
        if (CScan.Scan(s, "\\%1[1234]c%1[\\}]%n"u8, a) > 1) { cb.Color(uint.MaxValue, s[1] - '0'); return (int)a[2]; }
        if (CScan.Scan(s, "\\%1[1234]c&H%X&%1[\\}]%n"u8, a) > 2) { cb.Color((uint)a[1], s[1] - '0'); return (int)a[3]; }
        if (CScan.Scan(s, "\\alpha%1[\\}]%n"u8, a) > 0) { cb.Alpha(-1, 0); return (int)a[1]; }
        if (CScan.Scan(s, "\\alpha&H%2X&%1[\\}]%n"u8, a) > 1) { cb.Alpha((int)a[0], 0); return (int)a[2]; }
        if (CScan.Scan(s, "\\%1[1234]a%1[\\}]%n"u8, a) > 1) { cb.Alpha(-1, s[1] - '0'); return (int)a[2]; }
        if (CScan.Scan(s, "\\%1[1234]a&H%2X&%1[\\}]%n"u8, a) > 2) { cb.Alpha((int)a[1], s[1] - '0'); return (int)a[3]; }
        if (CScan.Scan(s, "\\fn%1[\\}]%n"u8, a) > 0) { cb.FontName(default); return (int)a[1]; }
        if (CScan.Scan(s, "\\fn%127[^\\}]%1[\\}]%n"u8, a) > 1) { cb.FontName(CScan.Text(s, a[0])); return (int)a[2]; }
        if (CScan.Scan(s, "\\fs%1[\\}]%n"u8, a) > 0) { cb.FontSize(-1); return (int)a[1]; }
        if (CScan.Scan(s, "\\fs%u%1[\\}]%n"u8, a) > 1) { cb.FontSize((int)a[0]); return (int)a[2]; }
        if (CScan.Scan(s, "\\a%1[\\}]%n"u8, a) > 0) { cb.Alignment(-1); return (int)a[1]; }
        if (CScan.Scan(s, "\\a%2u%1[\\}]%n"u8, a) > 1)
        {
            int an = (int)a[0];
            if (an != -1) an = (an & 3) + ((an & 4) != 0 ? 6 : (an & 8) != 0 ? 3 : 0);
            cb.Alignment(an);
            return (int)a[2];
        }
        if (CScan.Scan(s, "\\an%1[\\}]%n"u8, a) > 0) { cb.Alignment(-1); return (int)a[1]; }
        if (CScan.Scan(s, "\\an%1u%1[\\}]%n"u8, a) > 1) { cb.Alignment((int)a[0]); return (int)a[2]; }
        if (CScan.Scan(s, "\\r%1[\\}]%n"u8, a) > 0) { cb.CancelOverrides(default); return (int)a[1]; }
        if (CScan.Scan(s, "\\r%127[^\\}]%1[\\}]%n"u8, a) > 1) { cb.CancelOverrides(CScan.Text(s, a[0])); return (int)a[2]; }
        // \move, \pos and \org have no users, but their arguments may not be split at a backslash
        if (CScan.Scan(s, "\\move(%d,%d,%d,%d)%1[\\}]%n"u8, a) > 4) return (int)a[5];
        if (CScan.Scan(s, "\\move(%d,%d,%d,%d,%d,%d)%1[\\}]%n"u8, a) > 6) return (int)a[7];
        if (CScan.Scan(s, "\\pos(%d,%d)%1[\\}]%n"u8, a) > 2) return (int)a[3];
        if (CScan.Scan(s, "\\org(%d,%d)%1[\\}]%n"u8, a) > 2) return (int)a[3];
        if (CScan.Scan(s, "\\kf%u%1[\\}]%n"u8, a) > 1 || CScan.Scan(s, "\\ko%u%1[\\}]%n"u8, a) > 1) { cb.Karaoke((uint)a[0]); return (int)a[2]; }
        if (CScan.Scan(s, "\\%1[kK]%u%1[\\}]%n"u8, a) > 2) { cb.Karaoke((uint)a[1]); return (int)a[3]; }
        return s[1..].Span("\\}"u8) + 2;
    }
}
