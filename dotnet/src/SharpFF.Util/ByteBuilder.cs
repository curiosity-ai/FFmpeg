// Replacement for libavutil/bprint.{c,h} (LGPL-2.1-or-later).
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace SharpFF.Util;

/// <summary>
/// AVBPrint: a growing byte string. Text stays in the bytes of its source (usually UTF-8, but nothing depends on it), so no character is
/// ever converted. Interpolated strings are formatted straight into the buffer: b.Append($"{{\\fn{name}}}") with a span of bytes as name.
/// </summary>
public sealed class ByteBuilder(int capacity = 256)
{
    private byte[] _buf = new byte[capacity];

    public int Length { get; private set; }
    /// <summary>Longest content that is kept (size_max of av_bprint_init, without the terminator); the rest is dropped like in C.</summary>
    public int MaxLength { get; init; } = int.MaxValue;
    /// <summary>av_bprint_is_complete.</summary>
    public bool IsComplete { get; private set; } = true;
    public Span<byte> Span => _buf.AsSpan(0, Length);
    public byte this[int i] => Span[i];

    public void Clear() => (Length, IsComplete) = (0, true);

    public void Truncate(int length)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)length, (uint)Length);
        Length = length;
    }

    /// <summary>The next n bytes, already counted as content.</summary>
    public Span<byte> Take(int n)
    {
        if (n > _buf.Length - Length) Array.Resize(ref _buf, (int)Math.Clamp(Math.Max(_buf.Length * 2L, (long)Length + n), 64, Array.MaxLength));
        var s = _buf.AsSpan(Length, n);
        Length += n;
        return s;
    }

    public ByteBuilder Append(byte b)
    {
        if (Length < MaxLength) Take(1)[0] = b;
        else IsComplete = false;
        return this;
    }

    public ByteBuilder Append(ReadOnlySpan<byte> d)
    {
        if (d.Length > MaxLength - Length)
        {
            d = d[..(MaxLength - Length)];
            IsComplete = false;
        }
        d.CopyTo(Take(d.Length));
        return this;
    }

    public ByteBuilder Append(string s) => Append(Encoding.UTF8.GetBytes(s));
    public ByteBuilder Append([InterpolatedStringHandlerArgument("")] ref Handler h) => this;

    /// <summary>av_bprint_escape with AV_ESCAPE_MODE_XML.</summary>
    public ByteBuilder AppendXml(ReadOnlySpan<byte> s, bool doubleQuotes)
    {
        foreach (byte c in s)
        {
            if (c == 0) break;
            else if (c == '&') Append("&amp;"u8);
            else if (c == '<') Append("&lt;"u8);
            else if (c == '>') Append("&gt;"u8);
            else if (c == '"' && doubleQuotes) Append("&quot;"u8);
            else Append(c);
        }
        return this;
    }

    public byte[] ToArray() => Span.ToArray();
    public override string ToString() => Encoding.UTF8.GetString(Span);

    /// <summary>Formats in the invariant culture. The format 0N is that of printf (%0Nd); X and x work as in .NET. A char is written as one byte.</summary>
    [InterpolatedStringHandler]
    public readonly ref struct Handler(int literalLength, int formattedCount, ByteBuilder b)
    {
        private readonly int _unused = literalLength + formattedCount;

        public void AppendLiteral(string s)
        {
            Span<byte> t = stackalloc byte[64];
            if (s.Length * 3 <= t.Length) b.Append(t[..Encoding.UTF8.GetBytes(s, t)]);
            else b.Append(Encoding.UTF8.GetBytes(s));
        }

        public void AppendFormatted(ReadOnlySpan<byte> s) => b.Append(s);
        public void AppendFormatted(Span<byte> s) => b.Append(s);
        public void AppendFormatted(byte[] s) => b.Append(s);
        public void AppendFormatted(string s) => b.Append(s);
        public void AppendFormatted(char c) => b.Append((byte)c);

        public void AppendFormatted<T>(T v, string? format = null) where T : struct, IUtf8SpanFormattable
        {
            Span<byte> t = stackalloc byte[64];
            int width = format is ['0', >= '1' and <= '9' and var w] ? w - '0' : 0;
            if (!v.TryFormat(t, out int n, width > 0 ? null : format, CultureInfo.InvariantCulture)) throw new FormatException();
            int sign = width > 0 && t[0] == '-' ? 1 : 0;
            if (sign != 0) b.Append((byte)'-');
            for (int i = n; i < width; i++) b.Append((byte)'0');
            b.Append(t[sign..n]);
        }
    }
}
