// Port of libavformat/ffmetadec.c and ffmetaenc.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Segmenting;

public sealed class FFMetadataDemuxer : Demuxer
{
    private readonly ArrayBufferWriter<byte> _line = new();

    public static int Probe(ReadOnlySpan<byte> d) => d.StartsWith(";FFMETADATA"u8) ? 100 : 0;

    /// <summary>get_bprint_line: the next line that is no comment; escapes are kept.</summary>
    private ReadOnlySpan<byte> GetLongLine()
    {
        do
        {
            _line.ResetWrittenCount();
            byte prev = (byte)' ', c;
            while (true)
            {
                c = IO.ReadByte();
                if (prev != '\\' && (c is (byte)'\r' or (byte)'\n' or 0)) break;
                if (c == 0 && IO.Eof) break;
                _line.GetSpan(1)[0] = c;
                _line.Advance(1);
                prev = c;
            }
            if (c == '\r' && IO.ReadByte() != '\n' && !IO.Eof) IO.Skip(-1);
        }
        while (!IO.Eof && (_line.WrittenCount == 0 || _line.WrittenSpan[0] is (byte)';' or (byte)'#' or 0));
        return _line.WrittenSpan;
    }

    /// <summary>get_line: at most 255 characters.</summary>
    private string GetLine()
    {
        var buf = new byte[255];
        int i;
        do
        {
            i = 0;
            byte c;
            while ((c = IO.ReadByte()) != 0)
            {
                if (c == '\\')
                {
                    if (i < buf.Length) buf[i++] = c;
                    c = IO.ReadByte();
                }
                else if (c == '\n') break;
                if (i < buf.Length) buf[i++] = c;
            }
        }
        while (!IO.Eof && (i == 0 || buf[0] is (byte)';' or (byte)'#' or 0));
        return Encoding.Latin1.GetString(buf, 0, i);
    }

    /// <summary>scanf %d / %lld after a literal prefix; null when it does not match.</summary>
    private static long? Scan(string s, string prefix, out string rest)
    {
        rest = "";
        if (!s.StartsWith(prefix, StringComparison.Ordinal)) return null;
        int i = prefix.Length;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        int start = i;
        if (i < s.Length && s[i] is '-' or '+') i++;
        int digits = i;
        while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
        rest = s[i..];
        if (i == digits) return null;
        return long.TryParse(s.AsSpan(start, i - start), out long v) ? v : s[start] == '-' ? long.MinValue : long.MaxValue;
    }

    private Chapter ReadChapter()
    {
        var tb = new Rational(1, 1000000000);
        string line = GetLine();
        if (line.StartsWith("TIMEBASE=", StringComparison.Ordinal))
        {
            if (Scan(line, "TIMEBASE=", out string rest) is { } num) tb = new((int)num, (int)(Scan(rest, "/", out _) ?? tb.Den));
            line = GetLine();
        }
        long start = Chapters.Count > 0 && Chapters[^1].End != FFConst.NoPts ? Chapters[^1].End : 0;
        if (Scan(line, "START=", out _) is { } s)
        {
            start = s;
            line = GetLine();
        }
        long end = Scan(line, "END=", out _) ?? FFConst.NoPts;
        return new() { Id = Chapters.Count, TimeBase = tb, Start = start, End = end };
    }

    private static string Unescape(ReadOnlySpan<byte> s)
    {
        var o = new byte[s.Length];
        int n = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && ++i == s.Length) break;
            o[n++] = s[i];
        }
        return Utf8Text.Decode(o.AsSpan(0, n));
    }

    private static void ReadTag(ReadOnlySpan<byte> line, Dictionary<string, string> m)
    {
        int zero = line.IndexOf((byte)0);
        if (zero >= 0) line = line[..zero];
        for (int p = 0; p < line.Length; p++)
        {
            if (line[p] == '\\') { p++; continue; }
            if (line[p] != '=') continue;
            string key = Unescape(line[..p]), value = Unescape(line[(p + 1)..]);
            Meta.Set(m, key, value);
            return;
        }
    }

    public override void ReadHeader()
    {
        var m = Metadata;
        while (!IO.Eof)
        {
            var line = GetLongLine();
            if (line.SequenceEqual("[STREAM]"u8))
            {
                var st = NewStream();
                (st.Par.CodecType, st.Par.CodecId) = (MediaType.Data, (CodecId)0x21000); // AV_CODEC_ID_FFMETADATA has no descriptor
                m = st.Metadata;
            }
            else if (line.SequenceEqual("[CHAPTER]"u8))
            {
                var ch = ReadChapter();
                if (ch.TimeBase.Den == 0) throw SharpFFException.InvalidData("invalid chapter time base");
                Chapters.Add(ch);
                m = ch.Metadata;
            }
            else ReadTag(line, m);
        }
        StartTime = 0;
        if (Chapters.Count > 0) Duration = MathUtil.RescaleQ(Chapters[^1].End, Chapters[^1].TimeBase, Rational.TimeBaseQ);
    }

    public override bool ReadPacket(Packet pkt) => false;
}

public sealed class FFMetadataMuxer : Muxer
{
    private void WriteEscaped(string s)
    {
        foreach (byte b in Utf8Text.Encode(s))
        {
            if (b is (byte)'#' or (byte)';' or (byte)'=' or (byte)'\\' or (byte)'\n') IO.WriteByte((byte)'\\');
            IO.WriteByte(b);
        }
    }

    private void WriteTags(Dictionary<string, string> m)
    {
        foreach (var (k, v) in m)
        {
            WriteEscaped(k);
            IO.WriteByte((byte)'=');
            WriteEscaped(v);
            IO.WriteByte((byte)'\n');
        }
    }

    public override void WriteHeader() => IO.WriteUtf8(";FFMETADATA1\n");
    public override void WritePacket(Packet pkt) { }

    public override void WriteTrailer()
    {
        WriteTags(Metadata);
        foreach (var st in Streams)
        {
            IO.WriteUtf8("[STREAM]\n");
            WriteTags(st.Metadata);
        }
        foreach (var ch in Chapters)
        {
            IO.WriteUtf8($"[CHAPTER]\nTIMEBASE={ch.TimeBase.Num}/{ch.TimeBase.Den}\nSTART={ch.Start}\nEND={ch.End}\n");
            WriteTags(ch.Metadata);
        }
    }
}
