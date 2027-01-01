// Port of small shared helpers of libavformat/aviobuf.c, riffdec.c, metadata.c and demux_utils.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format;

internal static class FormatUtil
{
    /// <summary>%g.</summary>
    public static string G(double v) => v.ToString("G6", System.Globalization.CultureInfo.InvariantCulture).Replace('E', 'e');

    /// <summary>ff_get_guid: the 16 bytes as they are in the file.</summary>
    public static Guid ReadGuid(this IOReader io)
    {
        Span<byte> b = stackalloc byte[16];
        return io.ReadExact(b) == 16 ? new Guid(b) : default;
    }

    public static void WriteGuid(this IOWriter io, Guid g)
    {
        Span<byte> b = stackalloc byte[16];
        g.TryWriteBytes(b);
        io.Write(b);
    }

    /// <summary>avio_get_str16le: reads up to maxLen bytes, stopping after a terminator; the result has at most bufLen - 1 bytes of UTF-8.</summary>
    public static int ReadStr16LE(this IOReader io, int maxLen, int bufLen, out string text) => ReadStr16(io, maxLen, bufLen, false, out text);
    public static int ReadStr16BE(this IOReader io, int maxLen, int bufLen, out string text) => ReadStr16(io, maxLen, bufLen, true, out text);

    private static int ReadStr16(IOReader io, int maxLen, int bufLen, bool be, out string text)
    {
        var sb = new StringBuilder();
        int ret = 0, bytes = 0;
        uint Unit() => (ret += 2) <= maxLen ? be ? io.ReadU16BE() : io.ReadU16LE() : 0u;
        while (ret + 1 < maxLen && !io.Eof)
        {
            uint ch = Unit(), hi = ch - 0xD800;
            if (hi < 0x800)
            {
                uint lo = Unit() - 0xDC00;
                if (lo > 0x3FF || hi > 0x3FF) break;
                ch = lo + (hi << 10) + 0x10000;
            }
            if (ch == 0) break;
            var r = new Rune(ch);
            if ((bytes += r.Utf8SequenceLength) < bufLen) sb.Append(r); else bytes = bufLen;
        }
        text = sb.ToString();
        return ret;
    }

    /// <summary>avio_put_str16le: UTF-16 with terminator; returns the bytes written.</summary>
    public static int WriteStr16LE(this IOWriter io, string s) => WriteStr16(io, s, false);
    public static int WriteStr16BE(this IOWriter io, string s) => WriteStr16(io, s, true);

    private static int WriteStr16(IOWriter io, string s, bool be)
    {
        foreach (char c in s) if (be) io.WriteU16BE(c); else io.WriteU16LE(c);
        io.WriteU16LE(0);
        return s.Length * 2 + 2;
    }

    /// <summary>avio_put_str: UTF-8 with terminator; returns the bytes written.</summary>
    public static int WriteStr(this IOWriter io, string s)
    {
        long start = io.Position;
        io.WriteUtf8(s);
        io.WriteByte(0);
        return (int)(io.Position - start);
    }

    /// <summary>avio_get_str: reads until a terminator or maxLen bytes.</summary>
    public static string ReadStr(this IOReader io, int maxLen)
    {
        var buf = ArrayPool<byte>.Shared.Rent(256);
        int n = 0;
        for (int i = 0; i < maxLen; i++)
        {
            byte b = io.ReadByte();
            if (b == 0) break;
            if (n == buf.Length)
            {
                var nb = ArrayPool<byte>.Shared.Rent(n * 2);
                buf.CopyTo(nb, 0);
                ArrayPool<byte>.Shared.Return(buf);
                buf = nb;
            }
            buf[n++] = b;
        }
        string s = Utf8Text.Decode(buf.AsSpan(0, n));
        ArrayPool<byte>.Shared.Return(buf);
        return s;
    }

    /// <summary>avio_get_str with a buffer of bufLen bytes: longer text is cut, but read to its terminator or maxLen. Returns the bytes consumed.</summary>
    public static long ReadStr(this IOReader io, long maxLen, int bufLen, out string text)
    {
        Span<byte> buf = stackalloc byte[Math.Min(bufLen, 1024)];
        int n = 0;
        long used = 0;
        while (used < maxLen)
        {
            byte b = io.ReadByte();
            used++;
            if (b == 0) break;
            if (n < buf.Length - 1) buf[n++] = b;
        }
        text = Utf8Text.Decode(buf[..n]);
        return used;
    }

    /// <summary>A field of a length known from the stream: text, then what is left of the field is skipped.</summary>
    public static string ReadStrField(this IOReader io, uint len, int bufLen)
    {
        io.Skip(len - io.ReadStr(len, bufLen, out string text));
        return text;
    }

    /// <summary>A field of a fixed size: UTF-8 text up to the first NUL.</summary>
    public static string ReadFixed(this IOReader io, int size)
    {
        Span<byte> b = size <= 512 ? stackalloc byte[size] : io.ReadBytes(size);
        if (size <= 512) b = b[..io.ReadExact(b)];
        return RiffReader.CString(b);
    }

    /// <summary>ffio_fill.</summary>
    public static void Fill(this IOWriter io, byte value, long count)
    {
        Span<byte> b = stackalloc byte[256];
        b.Fill(value);
        for (; count > 0; count -= 256) io.Write(b[..(int)Math.Min(count, 256)]);
    }

    /// <summary>Overwrites a value at an earlier position and returns to the current one.</summary>
    public static void PatchU32LE(this IOWriter io, long pos, uint value)
    {
        long cur = io.Position;
        io.Seek(pos);
        io.WriteU32LE(value);
        io.Seek(cur);
    }

    /// <summary>ffio_limit: no more than what is left of the input.</summary>
    public static int Limit(this IOReader io, int size) => (int)Math.Max(Math.Min(size, io.Remaining(size)), 0);

    /// <summary>ff_get_extradata: a short read is an error.</summary>
    public static void ReadExtraData(this IOReader io, CodecParameters par, int size) => par.ExtraData = RiffReader.ReadExtraData(io, size);

    /// <summary>ff_dict_set_timestamp: microseconds since 1970.</summary>
    public static void SetTimestamp(Dictionary<string, string> d, string key, long timestamp)
    {
        if (timestamp < -DateTime.UnixEpoch.Ticks / 10 || timestamp > (DateTime.MaxValue - DateTime.UnixEpoch).Ticks / 10) return; // C goes beyond the years 1 to 9999
        long ticks = timestamp * 10 + DateTime.UnixEpoch.Ticks;
        var date = new DateTime(ticks, DateTimeKind.Utc);
        Meta.Set(d, key, string.Create(CultureInfo.InvariantCulture, $"{date.Year}-{date:MM-dd'T'HH:mm:ss.ffffff'Z'}"));
    }

    /// <summary>ff_parse_creation_time_metadata: microseconds since 1970, or null.</summary>
    public static long? CreationTime(Dictionary<string, string> d)
    {
        if (Meta.Get(d, "creation_time") is not { } text) return null;
        if (ParseDate(text) is { } time) return time;
        Log.Warn($"Failed to parse creation_time {text}");
        return null;
    }

    /// <summary>ff_standardize_creation_time.</summary>
    public static void StandardizeCreationTime(Dictionary<string, string> d)
    {
        if (CreationTime(d) is { } time) SetTimestamp(d, "creation_time", time);
    }

    /// <summary>av_parse_time for dates: microseconds since 1970, or null. A missing date is today; without a time zone it is local time.</summary>
    public static long? ParseDate(string text)
    {
        if (text.Equals("now", StringComparison.OrdinalIgnoreCase)) return (DateTime.UtcNow - DateTime.UnixEpoch).Ticks / 10;
        int p = 0, year = 0, month = 0, day = 0, hour = 0, minute = 0, second = 0;
        bool today = !(Year(0) && Separator() && Number(1, 12, 2, out month) && Separator() && Number(1, 31, 2, out day)
            || Year(0) && Number(1, 12, 2, out month) && Number(1, 31, 2, out day));
        if (today) p = 0;
        if (At('T') || At('t')) p++;
        else SkipSpace();
        int start = p;
        if (!Time(':') && !(Back(start) && Time('\0'))) return null;
        int micro = 0;
        if (At('.'))
        {
            p++;
            for (int n = 100000; n >= 1 && IsDigit(); n /= 10, p++) micro += n * (text[p] - '0');
            while (IsDigit()) p++;
        }
        bool utc = At('Z') || At('z');
        if (utc) p++;
        long offset = 0;
        if (!today && !utc && (At('+') || At('-')))
        {
            int sign = text[p++] == '+' ? -1 : 1;
            start = p;
            if (!(Number(0, 23, 2, out int h) && At(':') && Number(0, 59, 2, out int m, 1)) && !(Back(start) && Number(0, 23, 2, out h) && Number(0, 59, 2, out m)))
            {
                m = 0;
                if (!Back(start) || !Number(0, 23, 2, out h)) return null;
            }
            (offset, utc) = (sign * (h * 60 + m) * 60L, true);
        }
        if (today)
        {
            var now = utc ? DateTime.UtcNow : DateTime.Now;
            (year, month, day) = (now.Year, now.Month, now.Day);
        }
        if (p != text.Length) return null;
        // av_timegm, which takes days that a month does not have as days of the next one
        int y = month < 3 ? year - 1 : year, mon = month < 3 ? month + 12 : month;
        long t = 86400L * (day + (153 * mon - 457) / 5 + 365 * y + y / 4 - y / 100 + y / 400 - 719469) + 3600 * hour + 60 * minute + second + offset;
        if (!utc && t > -62135596800 + 86400 && t < 253402300800 - 86400)
            t -= (long)TimeZoneInfo.Local.GetUtcOffset(DateTime.SpecifyKind(DateTime.UnixEpoch.AddSeconds(t), DateTimeKind.Unspecified)).TotalSeconds;
        return t * 1000000 + micro;

        bool At(char c) => p < text.Length && text[p] == c;
        bool IsDigit() => p < text.Length && char.IsAsciiDigit(text[p]);
        bool Back(int to) { p = to; return true; }
        bool SkipSpace()
        {
            while (p < text.Length && text[p] is ' ' or (>= '\t' and <= '\r')) p++;
            return true;
        }
        bool Year(int from) => Back(from) && Number(0, 9999, 4, out year);
        bool Separator()
        {
            SkipSpace();
            if (!At('-')) return false;
            p++;
            return SkipSpace();
        }
        bool Number(int min, int max, int digits, out int value, int skip = 0)
        {
            value = 0;
            p += skip;
            int from = p;
            for (; p - from < digits && IsDigit(); p++) value = value * 10 + text[p] - '0';
            return p > from && value >= min && value <= max;
        }
        bool Time(char separator)
        {
            int skip = separator == 0 ? 0 : 1;
            return Number(0, 23, 2, out hour) && (skip == 0 || At(separator)) && Number(0, 59, 2, out minute, skip) && (skip == 0 || At(separator)) && Number(0, 59, 2, out second, skip);
        }
    }

    /// <summary>-strict: 2 very ... -2 experimental.</summary>
    public static int Strictness(CodecOptions o) => o.GetValueOrDefault("strict") switch
    {
        null or "normal" => 0, "very" => 2, "strict" => 1, "unofficial" => -1, "experimental" => -2,
        var s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : throw SharpFFException.InvalidArgument("invalid value for option strict"),
    };

    /// <summary>A rational option: num/den, num:den or a number.</summary>
    public static Rational ParseRational(string s)
    {
        int slash = s.AsSpan().IndexOfAny('/', ':');
        if (slash > 0 && int.TryParse(s[..slash], CultureInfo.InvariantCulture, out int n) && int.TryParse(s[(slash + 1)..], CultureInfo.InvariantCulture, out int d)) return Rational.Reduce(n, d, int.MaxValue);
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? Rational.FromDouble(v, int.MaxValue) : throw SharpFFException.InvalidArgument($"invalid number {s}");
    }

    /// <summary>ff_metadata_conv: demuxing renames native keys to generic ones, muxing the opposite.</summary>
    public static void Convert(Dictionary<string, string> d, ReadOnlySpan<(string Native, string Generic)> conv, bool toNative)
    {
        KeyValuePair<string, string>[] old = [.. d];
        d.Clear();
        foreach (var (k, v) in old)
        {
            string key = k;
            foreach (var (n, g) in conv)
                if (k.Equals(toNative ? g : n, StringComparison.OrdinalIgnoreCase)) { key = toNative ? n : g; break; }
            Meta.Set(d, key, v);
        }
    }

    /// <summary>ff_check_h264_startcode and ff_check_hevc_startcode; only a bad first packet of the stream (counted in FrameCount here) is an error.</summary>
    public static void CheckStartCode(MediaStream st, Packet pkt)
    {
        long n = st.FrameCount++;
        if (pkt.Size >= 5 && (BinaryPrimitives.ReadUInt32BigEndian(pkt.Data) is var c && c == 1 || c >> 8 == 1)) return;
        string codec = CodecDescriptors.GetName(st.Par.CodecId);
        if (n == 0) throw SharpFFException.InvalidData($"{codec} bitstream malformed, no startcode found, use the video bitstream filter '{codec}_mp4toannexb' to fix it");
        Log.Warn($"{codec} bitstream error, startcode missing, size {pkt.Size}");
    }

    public static CodecTag[] Concat(params ReadOnlySpan<CodecTag[]> tables)
    {
        var l = new List<CodecTag>();
        foreach (var t in tables) l.AddRange(t);
        return [.. l];
    }
}
