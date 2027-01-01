// Port of libavformat/{srt,ass,webvtt,sami,realtext,jacosub,lrc,scc,rcwt}dec.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;
using static SharpFF.Format.Subtitles.SubtitleText;

namespace SharpFF.Format.Subtitles;

internal sealed class SrtDemuxer : SubtitleDemuxer
{
    private struct EventInfo
    {
        public long Pts, Pos;
        public int Duration, X1, X2, Y1, Y2;
    }

    public static int Probe(ReadOnlySpan<byte> p)
    {
        var t = Decode(p, stackalloc byte[512], true);
        // at most 63 bytes of each line count, the rest would be the next line; a zero byte means binary data
        int n = Math.Min(63, t.Span("\r\n"u8));
        if (t[..n].Contains((byte)0)) return 0;
        if (CScan.Strtol(t[..n], 10, out int used) < 0 || used == 0) return 0;
        // ends the line, and then any '\r' and one '\n' more, so that an empty line after '\n' is skipped
        t = t.From(n < 63 ? n + 1 : n).TrimStart((byte)'\r');
        if (t.At(0) == '\n') t = t[1..];
        t = t[..Math.Min(63, t.Span("\r\n"u8))];
        if (t.Contains((byte)0)) return 0;
        Span<long> a = stackalloc long[1];
        return CScan.IsDigit(t.At(t.At(0) == '-' ? 1 : 0)) && t.IndexOf(" --> "u8) >= 0 && CScan.Scan(t, "%*d:%*d:%*d%*1[,.]%*d --> %*d:%*d:%*d%*1[,.]%d"u8, a) == 1 ? 100 : 0;
    }

    private static bool ParseTimes(ReadOnlySpan<byte> line, out EventInfo e)
    {
        Span<long> a = stackalloc long[12];
        a[8..].Fill(-1);
        e = default;
        if (CScan.Scan(line, "%d:%d:%d%*1[,.]%d --> %d:%d:%d%*1[,.]%d%*[ ]X1:%d X2:%d Y1:%d Y2:%d"u8, a) < 8) return false;
        long start = ((int)a[0] * 3600L + (int)a[1] * 60L + (int)a[2]) * 1000 + (int)a[3], end = ((int)a[4] * 3600L + (int)a[5] * 60L + (int)a[6]) * 1000 + (int)a[7];
        (e.Pts, e.Duration, e.X1, e.X2, e.Y1, e.Y2) = (start, (int)(end - start), (int)a[8], (int)a[9], (int)a[10], (int)a[11]);
        return true;
    }

    private void AddEvent(ByteBuilder buf, ByteBuilder cache, in EventInfo e, bool appendCache)
    {
        if (appendCache && cache.Length > 0) buf.Append(cache.Span).Append((byte)'\n');
        cache.Clear();
        buf.Truncate(buf.Span.TrimEnd((byte)'\n').Length);
        if (buf.Length == 0) return;
        var sub = Queue.Insert(buf.Span);
        buf.Clear();
        (sub.Position, sub.Pts, sub.Duration) = (e.Pos, e.Pts, e.Duration);
        if (e.X1 == -1) return;
        var pos = new byte[16];
        Bytes.Write((ReadOnlySpan<int>)[e.X1, e.Y1, e.X2, e.Y2], pos);
        sub.SideData = [new SideData((int)PacketSideDataType.SubtitlePosition, pos)];
    }

    public override void ReadHeader()
    {
        var reader = new TextReader(IO);
        AddSubtitles(CodecId.Subrip, 1, 1000);
        ByteBuilder buf = new(), cache = new();
        bool open = false;
        EventInfo current = default;
        Span<byte> line = stackalloc byte[4096];
        while (!reader.Eof)
        {
            long pos = reader.Position;
            int n = reader.ReadLine(line);
            if (n < 0) break;
            if (n == 0) continue;
            var l = line[..n];
            if (!ParseTimes(l, out var e))
            {
                if (!open) continue;
                if (cache.Length > 0)
                {   // the number was not directly before a time line, so it is text
                    buf.Append(cache.Span).Append((byte)'\n');
                    cache.Clear();
                }
                if (CScan.Strtol(l, 10, out int used) < 0 || used == 0) buf.Append(l).Append((byte)'\n');
                else cache.Append(l); // may be the number of the next event
                continue;
            }
            if (open)
            {
                bool number = CScan.Strtol(cache.Span, 10, out int used) >= 0 && used == cache.Length;
                AddEvent(buf, cache, current, buf.Length == 0 && !number);
            }
            open = true;
            e.Pos = pos;
            current = e;
        }
        if (open) AddEvent(buf, cache, current, true);
        Queue.Finish();
    }
}

internal sealed class AssDemuxer : SubtitleDemuxer
{
    public static int Probe(ReadOnlySpan<byte> p) => Decode(p, stackalloc byte[512], true).StartsWith("[Script Info]"u8) ? 100 : 0;

    public override void ReadHeader()
    {
        var reader = new TextReader(IO);
        var st = AddSubtitles(CodecId.Ass, 1, 100);
        ByteBuilder header = new(), line = new();
        uint order = 0;
        Span<long> a = stackalloc long[9];
        Queue.KeepDuplicates = true;
        while (true)
        {
            long pos = reader.Position;
            line.Clear();
            while (reader.Read() is not 0 and var c)
            {
                line.Append(c);
                if (c == '\n') break;
            }
            if (line.Length == 0) break;
            a[8] = 0;
            if (CScan.Scan(line.Span, "Dialogue: %*[^,],%d:%d:%d%*c%d,%d:%d:%d%*c%d,%n"u8, a) >= 8 && a[8] > 0)
            {
                long start = ((int)a[0] * 3600L + (int)a[1] * 60L + (int)a[2]) * 100 + (int)a[3], end = ((int)a[4] * 3600L + (int)a[5] * 60L + (int)a[6]) * 100 + (int)a[7];
                int duration = (int)(end - start);
                if (duration > 0)
                {
                    var data = new ByteBuilder(line.Length + 16).Append($"{order++},{(int)CScan.Strtol(line.Span[10..])},{line.Span[(int)a[8]..].TrimEnd("\r\n"u8)}");
                    var e = Queue.Insert(data);
                    (e.Position, e.Pts, e.Duration) = (pos, start, duration);
                    continue;
                }
            }
            header.Append(line.Span);
        }
        st.Par.ExtraData = header.ToArray();
        Queue.Finish();
    }
}

internal sealed class WebVttDemuxer : SubtitleDemuxer
{
    public static int Probe(ReadOnlySpan<byte> p)
    {
        p = SkipBom(p);
        return p.StartsWith("WEBVTT"u8) && p.At(6) is 0 or (byte)'\n' or (byte)'\r' or (byte)'\t' or (byte)' ' ? 100 : 0;
    }

    private static long ReadTime(ReadOnlySpan<byte> s)
    {
        Span<long> a = stackalloc long[4];
        if (CScan.Scan(s, "%u:%u:%u.%u"u8, a) == 4) return ((int)a[0] * 3600L + (int)a[1] * 60L + (int)a[2]) * 1000 + (int)a[3];
        if (CScan.Scan(s, "%u:%u.%u"u8, a) == 3) return ((int)a[0] * 60L + (int)a[1]) * 1000 + (int)a[2];
        return FFConst.NoPts;
    }

    /// <summary>parse_timestamp_map: the offset that X-TIMESTAMP-MAP gives, or the old one when there is none.</summary>
    private static long ParseTimestampMap(ReadOnlySpan<byte> p, Rational tb, long offset)
    {
        long local = FFConst.NoPts, mpegts = FFConst.NoPts;
        while (!p.IsEmpty && !p.StartsWith("X-TIMESTAMP-MAP="u8)) p = p[p.Span("\r\n"u8)..].TrimStart("\r\n"u8);
        if (p.IsEmpty) return offset;
        p = p[16..];
        while (p.At(0) is not (0 or (byte)'\r' or (byte)'\n'))
        {
            if (p.StartsWith("LOCAL:"u8)) local = ReadTime(p[6..]);
            else if (p.StartsWith("MPEGTS:"u8))
            {
                mpegts = CScan.Strtol(p[7..], 10, out int used);
                if (used == 0 || p.At(7 + used) is not (0 or (byte)',' or (byte)'\r' or (byte)'\n') || mpegts is < 0 or >= 1L << 33) mpegts = FFConst.NoPts;
            }
            p = p[p.Span(",\r\n"u8)..];
            if (p.At(0) == ',') p = p[1..];
        }
        if (local == FFConst.NoPts || mpegts == FFConst.NoPts)
        {
            Log.Warn("Invalid X-TIMESTAMP-MAP header");
            return offset;
        }
        return MathUtil.RescaleQ(mpegts, new(1, 90000), tb) - MathUtil.RescaleQ(local, new(1, 1000), tb);
    }

    private static int LineEnd(ReadOnlySpan<byte> p)
    {
        int n = p.Span("\r\n"u8);
        if (p.At(n) == '\r') n++;
        return p.At(n) == '\n' ? n + 1 : n;
    }

    public override void ReadHeader()
    {
        bool map = Options.GetBool("timestamp_map", 0) != 0;
        var st = AddSubtitles(CodecId.Webvtt, 1, map ? 90000 : 1000);
        st.Disposition |= Options.GetValueOrDefault("kind", "0") switch
        {
            "subtitles" => 0, "captions" => Disposition.Captions, "descriptions" => Disposition.Descriptions, "metadata" => Disposition.Metadata,
            _ => (Disposition)Options.GetInt("kind", 0, 0, int.MaxValue),
        };
        var reader = new TextReader(IO, detect: false);
        var cue = new ByteBuilder();
        var ms = new Rational(1, 1000);
        long offset = 0;
        while (true)
        {
            reader.ReadChunk(cue);
            if (cue.Length == 0) break;
            ReadOnlySpan<byte> p = cue.Span;
            long pos = IO.Position;
            if (SkipBom(p).StartsWith("WEBVTT"u8) || p.StartsWith("X-TIMESTAMP-MAP="u8) && p.IndexOf("-->"u8) < 0)
            {
                if (map) offset = ParseTimestampMap(p, st.TimeBase, offset);
                continue;
            }
            if (p.StartsWith("STYLE"u8) || p.StartsWith("REGION"u8) || p.StartsWith("NOTE"u8)) continue;
            var identifier = p[..p.Span("\r\n"u8)];
            // the arrow may start in the first line and end behind it only if the line contains it completely
            if (identifier.IndexOf("-->"u8) >= 0) identifier = default;
            else p = p[LineEnd(p)..];

            long start = ReadTime(p), end;
            int arrow = p.IndexOf("-->"u8);
            if (start == FFConst.NoPts || arrow < 0) break;
            p = p[(arrow + 3)..].TrimStart(" \t"u8);
            if ((end = ReadTime(p)) == FFConst.NoPts) break;
            p = p[p.Span("\n\r\t "u8)..].TrimStart(" \t"u8);
            var settings = p[..p.Span("\r\n"u8)];
            var e = Queue.Insert(p[LineEnd(p)..]);
            (e.Position, e.Pts, e.Duration) = (pos, unchecked(MathUtil.RescaleQ(start, ms, st.TimeBase) + offset), MathUtil.RescaleQ(end - start, ms, st.TimeBase));
            if (!identifier.IsEmpty) (e.SideData ??= []).Add(new SideData((int)PacketSideDataType.WebvttIdentifier, identifier.ToArray()));
            if (!settings.IsEmpty) (e.SideData ??= []).Add(new SideData((int)PacketSideDataType.WebvttSettings, settings.ToArray()));
        }
        Queue.Finish();
    }
}

/// <summary>ff_smil_*: SAMI and RealText are split into tags and the text between them.</summary>
internal static class Smil
{
    /// <summary>ff_smil_extract_next_text_chunk; false at the end. next holds the first character of the following chunk.</summary>
    public static bool NextChunk(TextReader r, ByteBuilder buf, ref byte next)
    {
        buf.Clear();
        if (next == 0) next = r.Read();
        if (next == 0) return false;
        bool tag = next == '<';
        do
        {
            buf.Append(next);
            next = r.Read();
        }
        while (next != 0 && next != (tag ? '>' : '<'));
        if (tag)
        {
            buf.Append((byte)'>');
            next = 0;
        }
        return true;
    }

    /// <summary>ff_smil_get_attr_ptr: the text from the value of the attribute on; -1 if there is no such attribute.</summary>
    public static int Attribute(ReadOnlySpan<byte> s, ReadOnlySpan<byte> name)
    {
        bool quoted = false;
        for (int i = 0; i < s.Length;)
        {
            for (; i < s.Length && (quoted || !CScan.IsSpace(s[i])); i++) quoted ^= s[i] == '"';
            while (CScan.IsSpace(s.At(i))) i++;
            if (s[i..].StartsWithNoCase(name) && s.At(i + name.Length) == '=')
            {
                i += name.Length + 1;
                return s.At(i) == '"' ? i + 1 : i;
            }
        }
        return -1;
    }
}

internal sealed class SamiDemuxer : SubtitleDemuxer
{
    public static int Probe(ReadOnlySpan<byte> p) => Decode(p, stackalloc byte[64], false).StartsWith("<SAMI>"u8) ? 100 : 0;

    public override void ReadHeader()
    {
        var reader = new TextReader(IO);
        var st = AddSubtitles(CodecId.Sami, 1, 1000);
        ByteBuilder buf = new(), header = new();
        byte c = 0;
        bool started = false;
        while (!reader.Eof)
        {
            long pos = reader.Position - (c != 0 ? 1 : 0);
            if (!Smil.NextChunk(reader, buf, ref c)) break;
            ReadOnlySpan<byte> s = buf.Span;
            if (s.StartsWithNoCase("</BODY"u8)) break;
            bool sync = s.StartsWithNoCase("<SYNC"u8);
            started |= sync;
            if (!started)
            {
                header.Append(s);
                continue;
            }
            var e = Queue.Insert(s, !sync);
            if (!sync) continue;
            int a = Smil.Attribute(s, "Start"u8);
            (e.Position, e.Pts, e.Duration) = (pos, a < 0 ? 0 : CScan.Strtol(s[a..]), -1);
            if (e.Pts is <= long.MinValue / 2 or >= long.MaxValue / 2) throw SharpFFException.InvalidData("sami: timestamp out of range");
        }
        st.Par.ExtraData = header.ToArray();
        Queue.Finish();
    }
}

internal sealed class RealTextDemuxer : SubtitleDemuxer
{
    public static int Probe(ReadOnlySpan<byte> p) => Decode(p, stackalloc byte[64], false).StartsWithNoCase("<window"u8) ? 50 : 0;

    private static long ReadTime(ReadOnlySpan<byte> s)
    {
        Span<long> a = stackalloc long[4];
        if (CScan.Scan(s, "%u:%u:%u.%u"u8, a) == 4) return ((int)a[0] * 3600L + (int)a[1] * 60L + (int)a[2]) * 100 + (int)a[3];
        if (CScan.Scan(s, "%u:%u:%u"u8, a) == 3) return ((int)a[0] * 3600L + (int)a[1] * 60L + (int)a[2]) * 100;
        if (CScan.Scan(s, "%u:%u.%u"u8, a) == 3) return ((int)a[0] * 60L + (int)a[1]) * 100 + (int)a[2];
        if (CScan.Scan(s, "%u:%u"u8, a) == 2) return ((int)a[0] * 60L + (int)a[1]) * 100;
        if (CScan.Scan(s, "%u.%u"u8, a) == 2) return (int)a[0] * 100L + (int)a[1];
        return unchecked(CScan.Strtol(s) * 100);
    }

    public override void ReadHeader()
    {
        var reader = new TextReader(IO);
        var st = AddSubtitles(CodecId.Realtext, 1, 100);
        var buf = new ByteBuilder();
        byte c = 0;
        long duration = 6000; // 60 seconds
        while (!reader.Eof)
        {
            long pos = reader.Position - (c != 0 ? 1 : 0);
            if (!Smil.NextChunk(reader, buf, ref c)) break;
            ReadOnlySpan<byte> s = buf.Span;
            if (s.StartsWithNoCase("<window"u8))
            {
                if (st.Par.ExtraData.Length > 0) throw SharpFFException.InvalidData("realtext: second <window> tag");
                int a = Smil.Attribute(s, "duration"u8);
                if (a >= 0) duration = ReadTime(s[a..]);
                st.Par.ExtraData = [.. s, 0];
                continue;
            }
            bool merge = !s.StartsWithNoCase("<time"u8);
            var e = Queue.Insert(s, merge);
            if (merge) continue;
            int begin = Smil.Attribute(s, "begin"u8), end = Smil.Attribute(s, "end"u8);
            long endTime = end < 0 ? 0 : ReadTime(s[end..]);
            (e.Position, e.Pts) = (pos, begin < 0 ? 0 : ReadTime(s[begin..]));
            e.Duration = end >= 0 && endTime > e.Pts && unchecked(endTime - e.Pts) >= 0 ? endTime - e.Pts : duration;
        }
        Queue.Finish();
    }
}

internal sealed class JacosubDemuxer : SubtitleDemuxer
{
    private int _shift;
    private uint _timeRes = 30;

    private static bool IsTimed(ReadOnlySpan<byte> s)
    {
        Span<long> a = stackalloc long[3];
        return CScan.Scan(s, "%*u:%*u:%*u.%*u %*u:%*u:%*u.%*u %c"u8, a) == 1 || CScan.Scan(s, "@%u @%u %c"u8, a) == 3 && (int)a[0] < (int)a[1];
    }

    private static ReadOnlySpan<byte> SkipSpace(ReadOnlySpan<byte> s) => s.TrimStart(" \t\n\v\f\r"u8);

    public static int Probe(ReadOnlySpan<byte> p)
    {
        p = SkipBom(p);
        while (!(p = SkipSpace(p)).IsEmpty)
        {
            if (p[0] != '#') return IsTimed(p) ? 51 : 0;
            p = p[NextLine(p)..];
        }
        return 0;
    }

    private void SetTimes(SubtitleEvent e)
    {
        Span<long> a = stackalloc long[9];
        int start, end;
        if (CScan.Scan(e.Data.Span, "%u:%u:%u.%u %u:%u:%u.%u %n"u8, a) == 8)
        {
            start = (int)(((uint)a[0] * 3600 + (uint)a[1] * 60 + (uint)a[2]) * _timeRes + (uint)a[3]);
            end = (int)(((uint)a[4] * 3600 + (uint)a[5] * 60 + (uint)a[6]) * _timeRes + (uint)a[7]);
        }
        else if (CScan.Scan(e.Data.Span, "@%u @%u %n"u8, a) == 2) (start, end) = ((int)a[0], (int)a[1]);
        else return;
        e.Pts = (start + (long)_shift) * 100 / _timeRes;
        e.Duration = (end + (long)_shift) * 100 / _timeRes - e.Pts;
    }

    private static int ParseShift(uint timeRes, ReadOnlySpan<byte> s)
    {
        Span<long> a = stackalloc long[4];
        a.Clear();
        int n = CScan.Scan(s, "%d%*1[.:]%d%*1[.:]%d%*1[.:]%d"u8, a);
        int h = (int)a[0], m = (int)a[1], sec = (int)a[2], d = (int)a[3], sign = 1;
        if (h == int.MinValue) return 0;
        if (s.At(0) == '-' || h < 0) (sign, h) = (-1, Math.Abs(h));
        // fewer fields: the last ones are given
        if (n == 1) h = 0;
        if (n is 1 or 2) (sec, m, h) = (m, h, 0);
        if (n is >= 1 and <= 3) (d, sec, m, h) = (sec, m, h, 0);
        long r = h * 3600L + m * 60L + sec;
        if (Math.Abs(r) > (long.MaxValue - Math.Abs((long)d)) / timeRes) return 0;
        r = unchecked(sign * (r * timeRes + d));
        return (int)r == r ? (int)r : 0;
    }

    public override void ReadHeader()
    {
        var st = AddSubtitles(CodecId.Jacosub, 1, 100);
        var header = new ByteBuilder { MaxLength = 4095 };
        bool shiftSet = false, merge = false;
        Span<byte> buf = stackalloc byte[512];
        while (!IO.Eof)
        {
            long pos = IO.Position;
            var line = GetLine(IO, buf);
            var p = SkipSpace(line);
            if (merge || IsTimed(p))
            {
                Queue.Insert(line, merge).Position = pos;
                merge = line.EndsWith("\\\n"u8);
                continue;
            }
            if (p.At(0) != '#') continue;
            p = p[1..];
            byte k = CScan.Upper(p.At(0));
            if ("CDFHIPQRST"u8.IndexOf(k) < 0) continue;
            if (k is not ((byte)'S' or (byte)'T')) continue; // only these two matter to the demuxer
            var name = k == 'S' ? "SHIFT"u8 : "TIMERES"u8;
            p = SkipSpace(p[(p.StartsWithNoCase(name) ? name.Length : 1)..]);
            if (k == 'S')
            {
                if (!shiftSet) _shift = ParseShift(_timeRes, p);
                shiftSet = true;
                header.Append($"#S {p}");
            }
            else if (CScan.Strtol(p) is > 0 and <= uint.MaxValue and var res)
            {
                _timeRes = (uint)res;
                header.Append($"#T {p}");
            }
            else _timeRes = 30;
        }
        if (!header.IsComplete) throw SharpFFException.InvalidData("jacosub: header too long");
        st.Par.ExtraData = header.Length == 0 ? new byte[0] : header.ToArray(); // not null in C
        foreach (var e in Queue.Events) SetTimes(e); // SHIFT and TIMERES may follow the events
        Queue.Finish();
    }
}

internal sealed class LrcDemuxer : SubtitleDemuxer
{
    /// <summary>ff_lrc_metadata_conv.</summary>
    internal static readonly (string Native, string Generic)[] Keys = [("ti", "title"), ("al", "album"), ("ar", "artist"), ("au", "author"), ("by", "creator"), ("re", "encoder"), ("ve", "encoder_version")];

    public static int Probe(ReadOnlySpan<byte> p)
    {
        p = SkipBom(p).TrimStart("\r\n"u8);
        if (p.At(0) != '[') return 0;
        p = p[1..];
        if (p.StartsWith("offset:"u8)) return 40;
        if (CScan.Scan(p, "%lld:%llu.%llu]"u8, stackalloc long[3]) == 3) return 50;
        foreach (var (native, _) in Keys) if (p.At(2) == ':' && p[0] == native[0] && p[1] == native[1]) return 40;
        return 5;
    }

    /// <summary>read_ts: length of the time tag, 0 if there is none.</summary>
    private static int ReadTime(ReadOnlySpan<byte> p, ref long start)
    {
        int i = p.IndexOfAnyExcept(" \t"u8);
        if (i < 0 || p[i] != '[') return 0;
        Span<long> a = stackalloc long[3];
        if (CScan.Scan(p, "%2[[-]%u:%lf]"u8, a) != 3 || p[0] != '[') return 0;
        double s = BitConverter.Int64BitsToDouble(a[2]);
        if (s is not (>= 0 and <= 60)) return 0;
        start = (long)Math.Round((unchecked((uint)a[1] * 60) + s) * 1000000, MidpointRounding.ToEven);
        if ((int)a[0] > 1 && p[1] == '-') start = -start;
        int n = p[i..].IndexOf((byte)']');
        return n < 0 ? p.Length : i + n + 1;
    }

    private static int CountTimes(ReadOnlySpan<byte> p)
    {
        int i = 0, depth = 0;
        for (; ; i++)
        {
            byte c = p.At(i);
            if (c is (byte)' ' or (byte)'\t') continue;
            if (c == '[') depth++;
            else if (c == ']' && depth > 0) depth--;
            else if (depth == 0 || c is not ((byte)':' or (byte)'.' or (byte)'-' or >= (byte)'0' and <= (byte)'9')) return i;
        }
    }

    public override void ReadHeader()
    {
        AddSubtitles(CodecId.Text, 1, 1000000);
        long offset = 0;
        var line = new ByteBuilder();
        Span<long> value = stackalloc long[1];
        while (!IO.Eof)
        {
            long pos = IO.Position;
            line.Clear();
            while (!IO.Eof)
            {
                byte c = IO.ReadByte(); // C also stores the zero that it reads at the end of the file
                if (c != '\r') line.Append(c);
                if (c == '\n') break;
            }
            ReadOnlySpan<byte> l = line.Span, s = l.CString();
            int i = s.IndexOfAnyExcept(" \t"u8);
            if (i >= 0 && s[i] == '[' && s.At(i + 1) is >= (byte)'a' and <= (byte)'z')
            {
                int colon = s.IndexOf((byte)':'), end = s.IndexOf((byte)']');
                if (colon < 0 || end < 0) continue;
                int first = Math.Min(colon, end);
                var key = first < 1 ? default : s[1..first];
                var text = end > colon ? s[(colon + 1)..end] : s[(colon + 1)..];
                if (!key.SequenceEqual("offset"u8) || CScan.Scan(text, "%lld"u8, value) != 1) Meta.Set(Metadata, Utf8Text.Decode(key), Utf8Text.Decode(text));
                else offset = value[0];
                offset = Math.Clamp(offset, long.MinValue / 4, long.MaxValue / 4);
                continue;
            }
            long start = 0;
            int text0 = CountTimes(s);
            ByteBuilder? data = null; // all repetitions of a line share its text
            for (int at = 0; ReadTime(s[at..], ref start) is > 0 and var n; at += n)
            {
                var e = Queue.Insert(data ??= new ByteBuilder(l.Length - text0).Append(l[text0..]));
                (e.Position, e.Pts, e.Duration) = (pos, Math.Clamp(start, long.MinValue / 4, long.MaxValue / 4) - offset, -1);
            }
        }
        Queue.Finish();
        ConvertKeys(Metadata, toNative: false);
    }

    /// <summary>ff_metadata_conv with the table of LRC.</summary>
    internal static void ConvertKeys(Dictionary<string, string> d, bool toNative)
    {
        var old = d.ToArray();
        d.Clear();
        foreach (var (k, v) in old)
        {
            string key = k;
            foreach (var (native, generic) in Keys)
                if (k.Equals(toNative ? generic : native, StringComparison.OrdinalIgnoreCase))
                {
                    key = toNative ? native : generic;
                    break;
                }
            d.TryAdd(key, v);
        }
    }
}

internal sealed class SccDemuxer : SubtitleDemuxer
{
    public static int Probe(ReadOnlySpan<byte> p) => Decode(p, stackalloc byte[512], true).StartsWith("Scenarist_SCC V1.0"u8) ? 100 : 0;

    private static byte Hex(byte x) => (byte)(x >= 'a' ? x - 'a' + 10 : x >= 'A' ? x - 'A' + 10 : x - '0');

    public override void ReadHeader()
    {
        var reader = new TextReader(IO);
        AddSubtitles(CodecId.Eia_608, 1, 1000);
        SubtitleEvent? sub = null;
        Span<byte> buf = stackalloc byte[4096], data = stackalloc byte[4096];
        Span<long> a = stackalloc long[4];
        while (true)
        {
            long pos = reader.Position;
            int len = reader.ReadLine(buf);
            if (len <= 13)
            {
                if (reader.Eof) break;
                continue;
            }
            ReadOnlySpan<byte> line = buf[..len];
            if (CScan.Scan(line, "%d:%d:%d%*[:;]%d"u8, a) != 4) continue;
            long ts = ((int)a[0] * 3600L + (int)a[1] * 60L + (int)a[2]) * 1000 + (int)a[3] * 33L;
            if (sub is not null) sub.Duration = ts - sub.Pts;
            line = line[12..];
            int i = 0;
            for (; i < 4095; i += 3)
            {
                line = line.TrimStart((byte)' ');
                int n = line.Span(" "u8);
                if (n < 4) break;
                byte o1 = (byte)(Hex(line[1]) | Hex(line[0]) << 4), o2 = (byte)(Hex(line[3]) | Hex(line[2]) << 4);
                line = line.From(n + 1);
                if (i > 12 && o1 == 0x94 && o2 == 0x20 && line.StartsWithNoCase("942c"u8))
                {   // a new caption starts in the middle of the line
                    sub = Queue.Insert(data[..i]);
                    (sub.Position, sub.Pts, sub.Duration) = (pos, ts, i * 11);
                    pos += i;
                    ts += sub.Duration;
                    i = 0;
                }
                (data[i], data[i + 1], data[i + 2]) = (0xfc, o1, o2);
            }
            sub = Queue.Insert(data[..i]);
            (sub.Position, sub.Pts) = (pos, ts);
        }
        Queue.Finish();
    }
}

internal sealed class RcwtDemuxer : SubtitleDemuxer
{
    public static int Probe(ReadOnlySpan<byte> p) => p.Length > 11 && p.StartsWith((ReadOnlySpan<byte>)[0xCC, 0xCC, 0xED]) && p[6] == 0 && p[7] == 1 ? 50 : 0;
    public override DemuxerFlags Flags => DemuxerFlags.TsDiscont;

    public override void ReadHeader()
    {
        Span<byte> h = stackalloc byte[11];
        if (IO.ReadExact(h) < 11 || h[6] != 0 || h[7] != 1) throw SharpFFException.InvalidData("RCWT format version is not compatible (only version 0.001 is known)");
        AddSubtitles(CodecId.Eia_608, 1, 1000);
        while (!IO.Eof)
        {
            long pos = IO.Position, pts = (long)IO.ReadU64LE();
            int size = IO.ReadU16LE() * 3;
            if (size == 0) continue;
            var data = new ByteBuilder(size);
            int n = IO.ReadExact(data.Take(size));
            if (n == 0) throw new SharpFFException(ErrorCode.EndOfFile, "rcwt: truncated file");
            data.Truncate(n);
            var e = Queue.Insert(data);
            (e.Position, e.Pts) = (pos, pts);
            if (n < size) e.Flags |= PacketFlags.Corrupt;
        }
        Queue.Finish();
    }
}
