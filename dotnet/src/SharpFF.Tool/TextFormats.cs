// Port of fftools/textformat/tf_default.c, tf_compact.c, tf_flat.c, tf_ini.c, tf_json.c and tf_xml.c (LGPL-2.1-or-later).
using SharpFF.Transcode;
using SharpFF.Util;

namespace SharpFF.Tool;

/// <summary>[SECTION] key=value lines [/SECTION].</summary>
internal sealed class DefaultFormat : TextFormat
{
    private bool _noWrappers, _noKey;

    protected override bool Set(string key, string value)
    {
        if (key is "noprint_wrappers" or "nw") _noWrappers = Bool(key, value);
        else if (key is "nokey" or "nk") _noKey = Bool(key, value);
        else return false;
        return true;
    }

    private bool Nested => Parent is { IsContainer: false };

    /// <summary>upcase_string into a 32 byte buffer.</summary>
    private static void Upper(CharBuffer b, string s)
    {
        foreach (char c in s.AsSpan(0, Math.Min(31, s.Length))) b.Add(char.ToUpperInvariant(c));
    }

    protected override void Header(string? type)
    {
        var b = Prefix[Level];
        b.Clear();
        if (Nested)
        {
            b.Add(Prefix[Level - 1].Span);
            Upper(b, Section.ElementName ?? Section.Name);
            b.Add(':');
        }
        else Wrapper("[");
    }

    protected override void Footer()
    {
        if (!Nested) Wrapper("[/");
    }

    private void Wrapper(string open)
    {
        if (_noWrappers || Section.IsContainer) return;
        Out.Add(open);
        Upper(Out, Section.Name);
        Out.Add("]\n");
    }

    private void Key(ReadOnlySpan<char> key)
    {
        if (_noKey) return;
        Out.Add(Prefix[Level].Span);
        Out.Add(key);
        Out.Add('=');
    }

    protected override void Integer(string key, long value)
    {
        Key(key);
        Out.Add(value);
        Out.Add('\n');
    }

    protected override void Text(ReadOnlySpan<char> key, ReadOnlySpan<char> value)
    {
        Key(key);
        Out.Add(value);
        Out.Add('\n');
    }
}

/// <summary>compact and csv: one line per row. Rows nested in a row follow its line.</summary>
internal sealed class CompactFormat(bool csv) : TextFormat
{
    private string _separator = csv ? "," : "|", _escape = csv ? "csv" : "c";
    private bool _noKey = csv, _printSection = true;
    private char _sep;
    private readonly Dictionary<int, (CharBuffer Line, CharBuffer Rows)> _rows = [];
    private readonly int[] _rowLevel = new int[16], _fields = new int[16];

    protected override bool Set(string key, string value)
    {
        switch (key)
        {
            case "item_sep" or "s": _separator = value; break;
            case "nokey" or "nk": _noKey = Bool(key, value); break;
            case "escape" or "e": _escape = value; break;
            case "print_section" or "p": _printSection = Bool(key, value); break;
            default: return false;
        }
        return true;
    }

    protected override void Init()
    {
        if (_separator.Length != 1) throw SharpFFException.InvalidArgument($"Item separator '{_separator}' specified, but must contain a single character");
        if (_escape is not ("c" or "csv" or "none")) throw SharpFFException.InvalidArgument($"Unknown escape mode '{_escape}'");
        _sep = _separator[0];
    }

    private (CharBuffer Line, CharBuffer Rows) Row(int level)
    {
        if (!_rows.TryGetValue(level, out var r)) _rows[level] = r = (new(), new());
        return r;
    }

    protected override void Header(string? type)
    {
        var b = Prefix[Level];
        b.Clear();
        _rowLevel[Level] = Level > 0 ? _rowLevel[Level - 1] : -1;
        if (Parent is { } parent && (Section.HasType || !Section.IsArray && !parent.IsContainer))
        {
            b.Add(Prefix[Level - 1].Span);
            b.Add(Section.ElementName ?? Section.Name);
            if (Section.HasType)
            {
                b.Add('/');
                foreach (char c in type ?? "unknown") b.Add(char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_');
            }
            b.Add(':');
            return;
        }
        if (Section.IsContainer) return;
        (_rowLevel[Level], _fields[Level]) = (Level, 0);
        var (line, rows) = Row(Level);
        line.Clear();
        rows.Clear();
        if (_printSection) line.Add(Section.Name);
    }

    protected override void Footer()
    {
        if (_rowLevel[Level] != Level) return;
        var (line, rows) = Row(Level);
        int parent = Level > 0 ? _rowLevel[Level - 1] : -1;
        var to = parent >= 0 ? Row(parent).Rows : Out;
        to.Add(line.Span);
        to.Add('\n');
        to.Add(rows.Span);
    }

    private CharBuffer Field(ReadOnlySpan<char> key)
    {
        int row = _rowLevel[Level];
        var line = Out;
        if (row >= 0)
        {
            line = Row(row).Line;
            if (_fields[row]++ > 0 || _printSection) line.Add(_sep);
        }
        if (!_noKey)
        {
            line.Add(Prefix[Level].Span);
            line.Add(key);
            line.Add('=');
        }
        return line;
    }

    protected override void Integer(string key, long value) => Field(key).Add(value);

    protected override void Text(ReadOnlySpan<char> key, ReadOnlySpan<char> value)
    {
        var o = Field(key);
        if (_escape == "none") { o.Add(value); return; }
        if (_escape == "csv")
        {
            bool quote = value.IndexOfAny(['"', '\n', '\r', _sep]) >= 0;
            if (quote) o.Add('"');
            foreach (char c in value)
            {
                if (c == '"') o.Add('"');
                o.Add(c);
            }
            if (quote) o.Add('"');
            return;
        }
        foreach (char c in value)
        {
            switch (c)
            {
                case '\b': o.Add("\\b"); break;
                case '\f': o.Add("\\f"); break;
                case '\n': o.Add("\\n"); break;
                case '\r': o.Add("\\r"); break;
                case '\\': o.Add("\\\\"); break;
                default:
                    if (c == _sep) o.Add('\\');
                    o.Add(c);
                    break;
            }
        }
    }
}

/// <summary>streams.stream.0.key="value" lines, usable in a shell.</summary>
internal sealed class FlatFormat : TextFormat
{
    private string _separator = ".";
    private bool _hierarchical = true;
    public override bool SupportsMixedArrays => true;

    protected override bool Set(string key, string value)
    {
        if (key is "sep_char" or "s") _separator = value;
        else if (key is "hierarchical" or "h") _hierarchical = Bool(key, value);
        else return false;
        return true;
    }

    protected override void Init()
    {
        if (_separator.Length != 1) throw SharpFFException.InvalidArgument($"Item separator '{_separator}' specified, but must contain a single character");
    }

    protected override void Header(string? type)
    {
        var b = Prefix[Level];
        b.Clear();
        if (Parent is not { } parent) return;
        b.Add(Prefix[Level - 1].Span);
        if (!_hierarchical && Section.IsContainer) return;
        b.Add(Section.Name);
        b.Add(_separator);
        if (!parent.IsArray) return;
        b.Add(Number);
        b.Add(_separator);
    }

    protected override void Integer(string key, long value)
    {
        Out.Add(Prefix[Level].Span);
        Out.Add(key);
        Out.Add('=');
        Out.Add(value);
        Out.Add('\n');
    }

    protected override void Text(ReadOnlySpan<char> key, ReadOnlySpan<char> value)
    {
        Out.Add(Prefix[Level].Span);
        // The C code works on bytes: every byte of a longer UTF-8 sequence becomes one '_'.
        foreach (char c in key) if (char.IsAsciiLetterOrDigit(c)) Out.Add(c); else Out.Fill('_', c < 0x80 ? 1 : c < 0x800 || char.IsSurrogate(c) ? 2 : 3);
        Out.Add("=\"");
        foreach (char c in value)
        {
            switch (c)
            {
                case '\n': Out.Add("\\n"); break;
                case '\r': Out.Add("\\r"); break;
                case '\\' or '"' or '`' or '$': Out.Add('\\'); Out.Add(c); break;
                default: Out.Add(c); break;
            }
        }
        Out.Add("\"\n");
    }
}

/// <summary>[section.path] headers and key=value lines.</summary>
internal sealed class IniFormat : TextFormat
{
    private bool _hierarchical = true;
    public override bool SupportsMixedArrays => true;

    protected override bool Set(string key, string value)
    {
        if (key is not ("hierarchical" or "h")) return false;
        _hierarchical = Bool(key, value);
        return true;
    }

    protected override void Header(string? type)
    {
        var b = Prefix[Level];
        b.Clear();
        if (Parent is not { } parent) { Out.Add("# ffprobe output\n\n"); return; }
        if (Items[Level - 1] > 0) Out.Add('\n');
        b.Add(Prefix[Level - 1].Span);
        if (_hierarchical || !Section.IsContainer)
        {
            if (b.Length > 0) b.Add('.');
            b.Add(Section.Name);
            if (parent.IsArray) { b.Add('.'); b.Add(Number); }
        }
        if (Section.IsContainer) return;
        Out.Add('[');
        Out.Add(b.Span);
        Out.Add("]\n");
    }

    private void Escape(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            switch (c)
            {
                case '\b': Out.Add("\\b"); break;
                case '\f': Out.Add("\\f"); break;
                case '\n': Out.Add("\\n"); break;
                case '\r': Out.Add("\\r"); break;
                case '\t': Out.Add("\\t"); break;
                case '\\' or '#' or '=' or ':': Out.Add('\\'); Out.Add(c); break;
                case < ' ': Out.Add("\\x00"); Out.Add("0123456789abcdef"[c >> 4]); Out.Add("0123456789abcdef"[c & 15]); break;
                default: Out.Add(c); break;
            }
        }
    }

    protected override void Integer(string key, long value)
    {
        Out.Add(key);
        Out.Add('=');
        Out.Add(value);
        Out.Add('\n');
    }

    protected override void Text(ReadOnlySpan<char> key, ReadOnlySpan<char> value)
    {
        Escape(key);
        Out.Add('=');
        Escape(value);
        Out.Add('\n');
    }
}

internal sealed class JsonFormat : TextFormat
{
    private bool _compact;
    private int _indent;
    private string _separator = ",\n", _startEnd = "\n";
    protected override bool SupportsOptionalFields => false;
    public override bool SupportsMixedArrays => true;

    protected override bool Set(string key, string value)
    {
        if (key is not ("compact" or "c")) return false;
        _compact = Bool(key, value);
        return true;
    }

    protected override void Init()
    {
        if (_compact) (_separator, _startEnd) = (", ", " ");
    }

    private void Indent() => Out.Fill(' ', Math.Max(1, _indent * 4));

    protected override void Header(string? type)
    {
        if (Level > 0 && Items[Level - 1] > 0) Out.Add(",\n");
        if (Section.IsWrapper)
        {
            Out.Add("{\n");
            _indent++;
            return;
        }
        Indent();
        _indent++;
        if (Section.IsArray || Parent is { IsArray: false })
        {
            Out.Add('"');
            Out.Add(Section.Name);
            Out.Add(Section.IsArray ? "\": [\n" : "\": {");
            if (!Section.IsArray) Out.Add(_startEnd);
            return;
        }
        Out.Add('{');
        Out.Add(_startEnd);
        if (Parent is not { NumberingByType: true }) return;
        if (!_compact) Indent();
        Out.Add("\"type\": \"");
        Out.Add(Section.Name);
        Out.Add('"');
        Items[Level]++;
    }

    protected override void Footer()
    {
        if (Level == 0)
        {
            _indent--;
            Out.Add("\n}\n");
        }
        else if (Section.IsArray)
        {
            Out.Add('\n');
            _indent--;
            Indent();
            Out.Add(']');
        }
        else
        {
            Out.Add(_startEnd);
            _indent--;
            if (!_compact) Indent();
            Out.Add('}');
        }
    }

    private void Key(ReadOnlySpan<char> key)
    {
        if (Items[Level] > 0 || Parent is { NumberingByType: true }) Out.Add(_separator);
        if (!_compact) Indent();
        Out.Add('"');
        Escape(key);
        Out.Add("\": ");
    }

    private void Escape(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            int i = "\"\\\b\f\n\r\t".IndexOf(c);
            if (i >= 0) { Out.Add('\\'); Out.Add("\"\\bfnrt"[i]); }
            else if (c < 32) { Out.Add("\\u00"); Out.Add("0123456789abcdef"[c >> 4]); Out.Add("0123456789abcdef"[c & 15]); }
            else Out.Add(c);
        }
    }

    protected override void Integer(string key, long value)
    {
        Key(key);
        Out.Add(value);
    }

    protected override void Text(ReadOnlySpan<char> key, ReadOnlySpan<char> value)
    {
        Key(key);
        Out.Add('"');
        Escape(value);
        Out.Add('"');
    }
}

internal sealed class XmlFormat : TextFormat
{
    private bool _qualified, _strict, _inTag;
    private int _indent;
    protected override bool SupportsOptionalFields => false;
    public override bool SupportsMixedArrays => true;

    protected override bool Set(string key, string value)
    {
        if (key is "fully_qualified" or "q") _qualified = Bool(key, value);
        else if (key is "xsd_strict" or "x") _strict = Bool(key, value);
        else return false;
        return true;
    }

    protected override void Init()
    {
        if (!_strict) return;
        _qualified = true;
        if (HasUnitOrPrefix) throw SharpFFException.InvalidArgument("XSD-compliant output selected but option 'unit' or 'prefix' was selected, XML output may be non-compliant.");
    }

    private void Indent() => Out.Fill(' ', Math.Max(1, _indent * 4));

    private void Escape(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            switch (c)
            {
                case '&': Out.Add("&amp;"); break;
                case '<': Out.Add("&lt;"); break;
                case '>': Out.Add("&gt;"); break;
                case '"': Out.Add("&quot;"); break;
                default: Out.Add(c); break;
            }
        }
    }

    protected override void Header(string? type)
    {
        if (Level == 0)
        {
            Out.Add("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
            Out.Add(!_qualified ? "<ffprobe>\n" : "<ffprobe:ffprobe xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:ffprobe=\"http://www.ffmpeg.org/schema/ffprobe\" " +
                "xsi:schemaLocation=\"http://www.ffmpeg.org/schema/ffprobe ffprobe.xsd\">\n");
            return;
        }
        if (_inTag)
        {
            _inTag = false;
            Out.Add(">\n");
        }
        if (Parent!.IsWrapper && Items[Level - 1] > 0) Out.Add('\n');
        _indent++;
        Indent();
        Out.Add('<');
        Out.Add(Section.Name);
        if (!Section.IsArray && !Section.HasVariableFields)
        {
            Out.Add(' ');
            _inTag = true;
            return;
        }
        if (Section.HasType)
        {
            Out.Add(" type=\"");
            Escape(type ?? "unknown");
            Out.Add('"');
        }
        Out.Add(">\n");
    }

    protected override void Footer()
    {
        if (Level == 0) { Out.Add(_qualified ? "</ffprobe:ffprobe>\n" : "</ffprobe>\n"); return; }
        if (_inTag)
        {
            _inTag = false;
            Out.Add("/>\n");
        }
        else
        {
            Indent();
            Out.Add("</");
            Out.Add(Section.Name);
            Out.Add(">\n");
        }
        _indent--;
    }

    /// <summary>What precedes a value; the caller writes the value and calls Close.</summary>
    private void Open(ReadOnlySpan<char> key)
    {
        if (Section.HasVariableFields)
        {
            _indent++;
            Indent();
            _indent--;
            Out.Add('<');
            Out.Add(Section.ElementName);
            Out.Add(" key=\"");
            Escape(key);
            Out.Add("\" value=\"");
            return;
        }
        if (Items[Level] > 0) Out.Add(' ');
        Out.Add(key);
        Out.Add("=\"");
    }

    private void Close() => Out.Add(Section.HasVariableFields ? "\"/>\n" : "\"");

    protected override void Integer(string key, long value)
    {
        Open(key);
        Out.Add(value);
        Close();
    }

    protected override void Text(ReadOnlySpan<char> key, ReadOnlySpan<char> value)
    {
        Open(key);
        Escape(value);
        Close();
    }
}
