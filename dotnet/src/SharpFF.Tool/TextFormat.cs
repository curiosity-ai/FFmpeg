// Port of fftools/textformat/avtextformat.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SharpFF.Format;
using SharpFF.Transcode;
using SharpFF.Util;

namespace SharpFF.Tool;

[Flags]
internal enum SectionFlags { None = 0, IsWrapper = 1, IsArray = 2, HasVariableFields = 4, HasType = 8, NumberingByType = 16 }

/// <summary>AVTextFormatSection.</summary>
internal sealed partial class ProbeSection(SectionId id, string name, SectionFlags flags, SectionId[] children, string? uniqueName, string? elementName)
{
    public readonly SectionId Id = id;
    public readonly string Name = name;
    public readonly SectionFlags Flags = flags;
    public readonly SectionId[] Children = children;
    public readonly string? UniqueName = uniqueName, ElementName = elementName;

    public bool IsArray => (Flags & SectionFlags.IsArray) != 0;
    public bool IsWrapper => (Flags & SectionFlags.IsWrapper) != 0;
    public bool IsContainer => (Flags & (SectionFlags.IsArray | SectionFlags.IsWrapper)) != 0;
    public bool HasType => (Flags & SectionFlags.HasType) != 0;
    public bool HasVariableFields => (Flags & SectionFlags.HasVariableFields) != 0;
    public bool NumberingByType => (Flags & SectionFlags.NumberingByType) != 0;
}

/// <summary>Growable text buffer, reused for all sections and rows.</summary>
internal sealed class CharBuffer
{
    private char[] _d = new char[256];
    public int Length { get; private set; }
    public ReadOnlySpan<char> Span => _d.AsSpan(0, Length);
    public void Clear() => Length = 0;

    private Span<char> Grow(int n)
    {
        if (_d.Length - Length < n) Array.Resize(ref _d, Math.Max(_d.Length * 2, checked(Length + n)));
        return _d.AsSpan(Length);
    }

    public void Add(char c)
    {
        Grow(1)[0] = c;
        Length++;
    }

    public void Add(ReadOnlySpan<char> s)
    {
        s.CopyTo(Grow(s.Length));
        Length += s.Length;
    }

    public void Add(long v)
    {
        v.TryFormat(Grow(24), out int n, default, CultureInfo.InvariantCulture);
        Length += n;
    }

    public void Fill(char c, int n)
    {
        if (n <= 0) return;
        Grow(n)[..n].Fill(c);
        Length += n;
    }
}

/// <summary>AVTextFormatOptions and the options of the context itself.</summary>
internal sealed class TextFormatOptions
{
    /// <summary>-1 auto, 0 never, 1 always.</summary>
    public int OptionalFields = -1;
    public bool Unit, Prefix, ByteBinaryPrefix, Sexagesimal, Base64;
    public string? DataHash;
    /// <summary>Which keys of a section are printed.</summary>
    public required Func<SectionId, string, bool> IsSelected;
}

internal enum ValueFormat { Integer, Byte, Second, Decibel }

/// <summary>AVTextFormatContext: the section stack and value formatting. The derived classes are the writers.</summary>
internal abstract class TextFormat
{
    private const int MaxLevels = 12;
    private readonly ProbeSection[] _section = new ProbeSection[MaxLevels];
    private readonly int[] _items = new int[MaxLevels];
    private readonly int[][] _itemsByType = new int[MaxLevels][];
    private readonly CharBuffer _data = new();
    private byte[] _bytes = [];
    private Stream _stream = null!;
    private TextFormatOptions _opts = null!;
    private IncrementalHash? _hash;
    private int _validation = 1;
    private string _replacement = "\uFFFD";

    protected readonly CharBuffer Out = new();
    /// <summary>section_pbuf: what precedes the keys of the section at each level.</summary>
    protected readonly CharBuffer[] Prefix = new CharBuffer[MaxLevels];
    protected int Level { get; private set; } = -1;
    protected int[] Items => _items;
    protected ProbeSection Section => _section[Level];
    protected ProbeSection? Parent => Level > 0 ? _section[Level - 1] : null;
    protected bool HasUnitOrPrefix => _opts.Unit || _opts.Prefix;

    protected virtual bool SupportsOptionalFields => true;
    public virtual bool SupportsMixedArrays => false;

    protected abstract void Header(string? type);
    protected virtual void Footer() { }
    protected abstract void Integer(string key, long value);
    protected abstract void Text(ReadOnlySpan<char> key, ReadOnlySpan<char> value);
    /// <summary>Sets a private option; false when unknown.</summary>
    protected abstract bool Set(string key, string value);
    protected virtual void Init() { }

    /// <summary>avtext_context_open. <paramref name="spec"/> is NAME[=KEY=VALUE[:...]].</summary>
    public static TextFormat Create(string spec, Stream output, TextFormatOptions options)
    {
        int eq = spec.IndexOf('=');
        string name = eq < 0 ? spec : spec[..eq];
        TextFormat f = name switch
        {
            "default" => new DefaultFormat(), "compact" => new CompactFormat(false), "csv" => new CompactFormat(true), "flat" => new FlatFormat(),
            "ini" => new IniFormat(), "json" => new JsonFormat(), "xml" => new XmlFormat(),
            _ => throw SharpFFException.InvalidArgument($"Unknown output format with name '{name}'"),
        };
        (f._stream, f._opts) = (output, options);
        for (int i = 0; i < MaxLevels; i++) (f.Prefix[i], f._itemsByType[i]) = (new(), new int[ProbeSection.All.Length]);
        if (eq >= 0 && eq + 1 < spec.Length)
        {
            foreach (var (k, v) in Pairs(spec[(eq + 1)..]))
            {
                if (k is "string_validation" or "sv") f._validation = v switch { "ignore" => 2, "replace" => 1, "fail" => 0, _ => throw Bad(k, v) };
                else if (k is "string_validation_replacement" or "svr") f._replacement = v;
                else if (!f.Set(k, v)) throw new SharpFFException(ErrorCode.OptionNotFound, $"Failed to set option '{k}' with value '{v}' provided to textformat context");
            }
        }
        f._hash = options.DataHash is null ? null : HashOf(ref options.DataHash);
        f.Init();
        return f;
    }

    private static SharpFFException Bad(string k, string v) => SharpFFException.InvalidArgument($"Failed to set option '{k}' with value '{v}' provided to textformat context");

    protected static bool Bool(string key, string v) =>
        v switch { "1" or "true" or "y" or "yes" or "enable" or "enabled" or "on" => true, "0" or "false" or "n" or "no" or "disable" or "disabled" or "off" => false, _ => throw Bad(key, v) };

    /// <summary>av_dict_parse_string with "=" and ":", values may be escaped or quoted.</summary>
    private static IEnumerable<(string, string)> Pairs(string s)
    {
        for (int p = 0; p < s.Length;)
        {
            string key = Token(s, ref p, "=");
            if (p >= s.Length || key.Length == 0) throw SharpFFException.InvalidArgument($"Failed to parse option string '{s}' provided to textformat context");
            p++;
            string value = Token(s, ref p, ":");
            if (p < s.Length) p++;
            yield return (key, value);
        }
    }

    /// <summary>av_get_token.</summary>
    internal static string Token(string s, ref int p, string terminators)
    {
        var b = new StringBuilder();
        while (p < s.Length && s[p] is ' ' or '\n' or '\t' or '\r') p++;
        int keep = 0;
        while (p < s.Length && !terminators.Contains(s[p]))
        {
            char c = s[p++];
            if (c == '\\' && p < s.Length) { b.Append(s[p++]); keep = b.Length; }
            else if (c == '\'')
            {
                while (p < s.Length && s[p] != '\'') b.Append(s[p++]);
                if (p < s.Length) { p++; keep = b.Length; }
            }
            else b.Append(c);
        }
        while (b.Length > keep && b[^1] is ' ' or '\n' or '\t' or '\r') b.Length--;
        return b.ToString();
    }

    private static IncrementalHash? HashOf(ref string? name)
    {
        string n = name!;
        name = new[] { "MD5", "SHA160", "SHA256", "SHA384", "SHA512", "CRC32", "adler32" }.FirstOrDefault(x => x.Equals(n, StringComparison.OrdinalIgnoreCase))
            ?? throw SharpFFException.InvalidArgument($"Unknown or unsupported hash algorithm '{n}'. Known algorithms: MD5 SHA160 SHA256 SHA384 SHA512 CRC32 adler32");
        return name switch
        {
            "MD5" => IncrementalHash.CreateHash(HashAlgorithmName.MD5), "SHA160" => IncrementalHash.CreateHash(HashAlgorithmName.SHA1), "SHA256" => IncrementalHash.CreateHash(HashAlgorithmName.SHA256),
            "SHA384" => IncrementalHash.CreateHash(HashAlgorithmName.SHA384), "SHA512" => IncrementalHash.CreateHash(HashAlgorithmName.SHA512), _ => null,
        };
    }

    // ----- sections -----

    public void Begin(SectionId id, string? type = null)
    {
        if (++Level >= MaxLevels) throw SharpFFException.InvalidArgument("too many nested sections");
        _items[Level] = 0;
        _itemsByType[Level].AsSpan().Clear();
        _section[Level] = ProbeSection.All[(int)id];
        Header(type);
    }

    public void End()
    {
        if (Level > 0)
        {
            _items[Level - 1]++;
            _itemsByType[Level - 1][(int)Section.Id]++;
        }
        Footer();
        Level--;
        if (Out.Length > 1 << 15) Flush();
    }

    /// <summary>The position of the current section in its parent.</summary>
    protected int Number => Parent!.NumberingByType ? _itemsByType[Level - 1][(int)Section.Id] : _items[Level - 1];

    public void Flush()
    {
        // "ignore" keeps invalid bytes of the input.
        if (_validation == 2) _stream.Write(Utf8Text.Encode(Out.Span.ToString()));
        else
        {
            int max = Encoding.UTF8.GetMaxByteCount(Out.Length);
            if (_bytes.Length < max) _bytes = new byte[max];
            _stream.Write(_bytes.AsSpan(0, Encoding.UTF8.GetBytes(Out.Span, _bytes)));
        }
        _stream.Flush();
        Out.Clear();
    }

    // ----- values -----

    private bool Shown(string key, bool optional) =>
        _opts.OptionalFields != 0 && !(_opts.OptionalFields < 0 && optional && !SupportsOptionalFields) && _opts.IsSelected(Section.Id, key);

    public void Int(string key, long value, bool optional = false)
    {
        if (!Shown(key, optional)) return;
        Integer(key, value);
        _items[Level]++;
    }

    public void Int(string key, bool value) => Int(key, value ? 1 : 0);

    public void Str(string key, ReadOnlySpan<char> value, bool optional = false)
    {
        if (!Shown(key, optional)) return;
        Text(key, value);
        _items[Level]++;
    }

    /// <summary>print_str_opt: the text for an unknown value.</summary>
    public void Opt(string key, string value) => Str(key, value, true);

    /// <summary>A name, or the optional field with a fallback when it is null.</summary>
    public void Name(string key, string? value, string fallback = "unknown") => Str(key, value ?? fallback, value is null);

    /// <summary>print_fmt of one integer: a number printed as text.</summary>
    public void Num(string key, long value)
    {
        Span<char> b = stackalloc char[24];
        value.TryFormat(b, out int n, default, CultureInfo.InvariantCulture);
        Str(key, b[..n]);
    }

    public void Ratio(string key, Rational q, char separator)
    {
        Span<char> b = stackalloc char[44];
        q.Num.TryFormat(b, out int n, default, CultureInfo.InvariantCulture);
        b[n++] = separator;
        q.Den.TryFormat(b[n..], out int m, default, CultureInfo.InvariantCulture);
        Str(key, b[..(n + m)]);
    }

    /// <summary>print_str_validate: metadata, whose key and value may be invalid.</summary>
    public void Tag(string key, string value)
    {
        if (!Shown(key, false)) return;
        Text(Validate(key), Validate(value));
        _items[Level]++;
    }

    public void Ts(string key, long ts, bool isDuration = false)
    {
        if (ts == (isDuration ? 0 : FFConst.NoPts)) Opt(key, "N/A"); else Int(key, ts);
    }

    public void Time(string key, long ts, Rational tb, bool isDuration = false)
    {
        if (ts == (isDuration ? 0 : FFConst.NoPts)) Opt(key, "N/A"); else Value(key, tb.Num / (double)tb.Den * ts, 0, ValueFormat.Second, "s");
    }

    public void Value(string key, long value, string unit, ValueFormat f = ValueFormat.Integer) => Value(key, value, value, f, unit);
    public void Decibel(string key, double value) => Value(key, 20 * Math.Log10(value), 0, ValueFormat.Decibel, "");

    private static readonly double[] s_binary = [1, 1.024e3, 1.048576e6, 1.073741824e9, 1.099511627776e12, 1.125899906842624e15], s_decimal = [1, 1e3, 1e6, 1e9, 1e12, 1e15];
    private static readonly string[] s_binaryNames = ["", "Ki", "Mi", "Gi", "Ti", "Pi"], s_decimalNames = ["", "K", "M", "G", "T", "P"];

    /// <summary>value_string.</summary>
    private void Value(string key, double d, long i, ValueFormat f, string unit)
    {
        Span<char> b = stackalloc char[400];
        int n = 0, m;
        if (f == ValueFormat.Second && _opts.Sexagesimal)
        {
            int minutes = (int)d / 60;
            double seconds = d - minutes * 60;
            (minutes / 60).TryFormat(b, out n, default, CultureInfo.InvariantCulture);
            b[n++] = ':';
            (minutes % 60).TryFormat(b[n..], out m, "00", CultureInfo.InvariantCulture);
            n += m;
            b[n++] = ':';
            if (seconds is >= 0 and < 9.9999995) b[n++] = '0';
            n += Fixed(b[n..], seconds, 6);
            Str(key, b[..n]);
            return;
        }
        string prefix = "";
        if (_opts.Prefix && d > 1)
        {
            bool binary = f == ValueFormat.Byte && _opts.ByteBinaryPrefix;
            int index = Math.Clamp((int)(binary ? Math.Log2(d) / 10 : Math.Log10(d) / 3), 0, 5);
            d /= (binary ? s_binary : s_decimal)[index];
            prefix = (binary ? s_binaryNames : s_decimalNames)[index];
            i = (long)d;
        }
        if (f == ValueFormat.Decibel) n = Fixed(b, d, 1);
        else if (f == ValueFormat.Second || _opts.Prefix && d != (long)d) n = Fixed(b, d, 6);
        else i.TryFormat(b, out n, default, CultureInfo.InvariantCulture);
        if (!_opts.Unit) unit = "";
        if (prefix.Length > 0 || unit.Length > 0) b[n++] = ' ';
        prefix.CopyTo(b[n..]);
        n += prefix.Length;
        unit.CopyTo(b[n..]);
        Str(key, b[..(n + unit.Length)]);
    }

    /// <summary>printf("%.Nf"): exact ties go to the even digit, unlike double.ToString.</summary>
    internal static int Fixed(Span<char> b, double d, int digits)
    {
        int n;
        if (!double.IsFinite(d))
        {
            ReadOnlySpan<char> s = double.IsNaN(d) ? "nan" : d > 0 ? "inf" : "-inf";
            s.CopyTo(b);
            return s.Length;
        }
        double scale = digits == 1 ? 10 : 1e6, p = d * scale, whole = Math.Floor(p);
        if (p - whole == 0.5 && Math.FusedMultiplyAdd(d, scale, -p) == 0 && Math.Abs(p) < 1L << 52)
        {
            // Exactly representable, so the decimal division is exact.
            decimal even = (decimal)(whole % 2 == 0 ? whole : whole + 1) / (decimal)scale;
            if (even == 0 && d < 0) { b[0] = '-'; even.TryFormat(b[1..], out n, digits == 1 ? "F1" : "F6", CultureInfo.InvariantCulture); return n + 1; }
            even.TryFormat(b, out n, digits == 1 ? "F1" : "F6", CultureInfo.InvariantCulture);
            return n;
        }
        d.TryFormat(b, out n, digits == 1 ? "F1" : "F6", CultureInfo.InvariantCulture);
        return n;
    }

    /// <summary>print_integers for 32 bit values, three in a row.</summary>
    public void Matrix(string key, ReadOnlySpan<byte> d)
    {
        _data.Clear();
        _data.Add('\n');
        Span<char> b = stackalloc char[12];
        for (int i = 0; i < d.Length / 4; i++)
        {
            if (i % 3 == 0) Hex((uint)(i / 3), 8, ": ");
            BinaryPrimitives.ReadInt32LittleEndian(d[(4 * i)..]).TryFormat(b, out int n, default, CultureInfo.InvariantCulture);
            _data.Fill(' ', 12 - n);
            _data.Add(b[..n]);
            if (i % 3 == 2) _data.Add('\n');
        }
        Str(key, _data.Span);
    }

    private void Hex(uint v, int digits, string tail)
    {
        for (int i = digits - 1; i >= 0; i--) _data.Add("0123456789abcdef"[(int)(v >> (4 * i)) & 15]);
        _data.Add(tail);
    }

    /// <summary>avtext_print_data.</summary>
    public void Data(string key, ReadOnlySpan<byte> d)
    {
        if (!Shown(key, false)) return;
        _data.Clear();
        _data.Add('\n');
        if (_opts.Base64)
        {
            Span<char> b = stackalloc char[80];
            for (; !d.IsEmpty; d = d[Math.Min(60, d.Length)..])
            {
                Convert.TryToBase64Chars(d[..Math.Min(60, d.Length)], b, out int n);
                _data.Add(b[..n]);
                _data.Add('\n');
            }
        }
        for (uint offset = 0; !d.IsEmpty; offset += 16)
        {
            var line = d[..Math.Min(16, d.Length)];
            Hex(offset, 8, ": ");
            for (int i = 0; i < line.Length; i++) Hex(line[i], 2, (i & 1) != 0 ? " " : "");
            _data.Fill(' ', 41 - 2 * line.Length - line.Length / 2);
            foreach (byte c in line) _data.Add(c - 32u < 95 ? (char)c : '.');
            _data.Add('\n');
            d = d[line.Length..];
        }
        Str(key, _data.Span);
    }

    /// <summary>avtext_print_data_hash.</summary>
    public void DataHash(string key, ReadOnlySpan<byte> d)
    {
        if (_opts.DataHash is not { } name || !Shown(key, false)) return;
        Span<byte> h = stackalloc byte[64];
        int n = 4;
        if (_hash is not null)
        {
            _hash.AppendData(d);
            n = _hash.GetHashAndReset(h);
        }
        else BinaryPrimitives.WriteUInt32BigEndian(h, name == "CRC32" ? ~Crc.Crc32IeeeLe.Update(uint.MaxValue, d) : Adler32.Update(1, d));
        _data.Clear();
        _data.Add(name);
        _data.Add(':');
        foreach (byte b in h[..n]) Hex(b, 2, "");
        Str(key, _data.Span);
    }

    /// <summary>validate_string: most text has no invalid bytes and is returned as it is.</summary>
    private string Validate(string s)
    {
        bool xml = this is XmlFormat;
        if (_validation == 2) return s;
        bool suspect = false;
        foreach (char c in s) suspect |= c is >= '\uD800' and <= '\uDFFF' or >= '\uFFFE' || xml && c < 32 && c is not ('\t' or '\n' or '\r');
        if (!suspect) return s;
        var d = Utf8Text.Encode(s).AsSpan();
        var o = new MemoryStream();
        int invalid = 0;
        while (!d.IsEmpty)
        {
            int n = DecodeUtf8(d, xml, out bool ok);
            if (ok) o.Write(d[..n]);
            else
            {
                invalid++;
                o.Write(Encoding.UTF8.GetBytes(_replacement));
            }
            d = d[n..];
        }
        if (invalid > 0 && _validation == 0) throw SharpFFException.InvalidData($"Invalid UTF-8 sequence found in string '{s}'");
        if (invalid > 0) Log.Warn($"{invalid} invalid UTF-8 sequence(s) found in string '{s}', replaced with '{_replacement}'");
        return Encoding.UTF8.GetString(o.GetBuffer().AsSpan(0, (int)o.Length));
    }

    /// <summary>av_utf8_decode: returns the bytes used.</summary>
    private static int DecodeUtf8(ReadOnlySpan<byte> d, bool xml, out bool ok)
    {
        ok = false;
        int p = 1, tail = 0;
        ulong code = d[0];
        if ((code & 0xC0) == 0x80 || code >= 0xFE) return 1;
        uint top = (uint)(code & 128) >> 1;
        while ((code & top) != 0)
        {
            tail++;
            if (p >= d.Length || (d[p] & 0xC0) != 0x80) return 1;
            code = (code << 6) + (ulong)(d[p++] - 128);
            top <<= 5;
        }
        code &= (top << 1) - 1;
        ReadOnlySpan<uint> min = [0, 0x80, 0x800, 0x10000, 0x200000, 0x4000000];
        ok = code >= min[tail] && code <= 0x10FFFF && !(xml && code < 0x20 && code is not (9 or 10 or 13)) && code is not (>= 0xD800 and <= 0xDFFF or 0xFFFE or 0xFFFF);
        return p;
    }
}
