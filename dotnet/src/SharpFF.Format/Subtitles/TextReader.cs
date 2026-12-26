// Port of libavformat/subtitles.c: FFTextReader and the line helpers (LGPL-2.1-or-later).
using System.Text;
using SharpFF.Util;

namespace SharpFF.Format.Subtitles;

/// <summary>FFTextReader: reads text byte by byte, converting UTF-16 with a byte order mark to UTF-8.</summary>
internal sealed class TextReader
{
    private readonly IOReader _io;
    private readonly byte[] _buf = new byte[4];
    private int _pos, _len;
    private readonly bool _utf16, _be;

    /// <param name="detect">False reads the bytes as they are, without looking for a byte order mark.</param>
    public TextReader(IOReader io, bool detect = true)
    {
        _io = io;
        if (!detect) return;
        _buf[_len++] = io.ReadByte();
        _buf[_len++] = io.ReadByte();
        _be = _buf[0] == 0xFE && _buf[1] == 0xFF;
        _utf16 = _be || _buf[0] == 0xFF && _buf[1] == 0xFE;
        if (_utf16) _pos = 2;
        else
        {
            _buf[_len++] = io.ReadByte();
            if (_buf.AsSpan(0, 3).SequenceEqual("\uFEFF"u8)) _pos = 3;
        }
    }

    /// <summary>ff_text_pos.</summary>
    public long Position => _io.Position - _len + _pos;
    /// <summary>ff_text_eof.</summary>
    public bool Eof => _pos >= _len && _io.Eof;

    /// <summary>ff_text_r8: 0 at the end of the file and for invalid UTF-16.</summary>
    public byte Read()
    {
        if (_pos < _len) return _buf[_pos++];
        if (!_utf16) return _io.ReadByte();
        int c = Unit();
        if (c is >= 0xD800 and < 0xE000)
        {
            int low = Unit() - 0xDC00;
            if (c >= 0xDC00 || low is < 0 or > 0x3FF) return 0;
            c = ((c - 0xD800) << 10) + low + 0x10000;
        }
        if (c == 0) return 0;
        _len = new Rune(c).EncodeToUtf8(_buf);
        _pos = 1;
        return _buf[0];
    }

    private int Unit() => _be ? _io.ReadU16BE() : _io.ReadU16LE();

    /// <summary>ff_text_peek_r8. Like in C, peeking at a UTF-16 character that needs several bytes in UTF-8 drops all but the first of them.</summary>
    public byte Peek()
    {
        if (_pos < _len) return _buf[_pos];
        byte c = Read();
        if (!_io.Eof) (_buf[0], _pos, _len) = (c, 0, 1);
        return c;
    }

    /// <summary>ff_subtitles_read_line: at most buf.Length - 1 bytes without the line end; -1 for binary data.</summary>
    public int ReadLine(Span<byte> buf)
    {
        int n = 0;
        while (n + 1 < buf.Length)
        {
            byte c = Read();
            if (c == 0) return Eof ? n : -1;
            if (c is (byte)'\r' or (byte)'\n') break;
            buf[n++] = c;
        }
        while (Peek() == '\r') Read();
        if (Peek() == '\n') Read();
        return n;
    }

    /// <summary>ff_subtitles_read_text_chunk: the lines up to the next empty line.</summary>
    public void ReadChunk(ByteBuilder buf)
    {
        Span<byte> eol = stackalloc byte[4];
        int pending = 0, lines = 0;
        bool any = false, lastCr = false;
        buf.Clear();
        while (Read() is not 0 and var c)
        {
            if (c is (byte)'\r' or (byte)'\n')
            {
                if (!any) continue;
                if (c == '\n' || lastCr) lines++;
                if (lines == 2) break;
                eol[pending++] = c;
                if (pending == 4) break;
                lastCr = c == '\r';
                continue;
            }
            buf.Append(eol[..pending]);
            pending = lines = 0;
            buf.Append(c);
            any = true;
        }
    }
}

internal static class SubtitleText
{
    /// <summary>ff_get_line: at most buf.Length - 1 bytes, including the first byte of the line end.</summary>
    public static ReadOnlySpan<byte> GetLine(IOReader io, Span<byte> buf)
    {
        int n = 0;
        byte c;
        do
        {
            c = io.ReadByte();
            if (c != 0 && n < buf.Length - 1) buf[n++] = c;
        }
        while (c is not ((byte)'\n' or (byte)'\r' or 0));
        if (c == '\r' && io.ReadByte() != '\n' && !io.Eof) io.Skip(-1);
        return buf[..n];
    }

    public static ReadOnlySpan<byte> Chomp(ReadOnlySpan<byte> line) => line[..line.Span("\r\n"u8)];

    /// <summary>ff_subtitles_next_line: offset of the next line.</summary>
    public static int NextLine(ReadOnlySpan<byte> s)
    {
        int n = s.Span("\r\n\0"u8);
        while (s.At(n) == '\r') n++;
        return s.At(n) == '\n' ? n + 1 : n;
    }

    public static ReadOnlySpan<byte> SkipBom(ReadOnlySpan<byte> s) => s.StartsWith("\uFEFF"u8) ? s[3..] : s;

    /// <summary>Skips a UTF-8 byte order mark.</summary>
    public static void SkipBom(IOReader io)
    {
        if (io.ReadU24BE() != 0xEFBBBF && io.Position >= 3) io.Skip(-3);
    }

    /// <summary>The start of a file as FFTextReader sees it, for probing. scratch receives converted UTF-16.</summary>
    public static ReadOnlySpan<byte> Decode(ReadOnlySpan<byte> d, Span<byte> scratch, bool skipEmptyLines)
    {
        bool be = d.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]);
        if (be || d.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
        {
            int n = 0;
            for (int i = 2; i + 1 < d.Length && n + 4 <= scratch.Length; i += 2)
            {
                int c = be ? d[i] << 8 | d[i + 1] : d[i + 1] << 8 | d[i];
                if (c is 0 or >= 0xD800 and < 0xE000) break; // no surrogate pairs in the signatures that are looked for
                if (n == 0 && skipEmptyLines && c is '\r' or '\n') continue;
                n += new Rune(c).EncodeToUtf8(scratch[n..]);
            }
            return scratch[..n];
        }
        d = SkipBom(d);
        return skipEmptyLines ? d.TrimStart("\r\n"u8) : d;
    }
}
