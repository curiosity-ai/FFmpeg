// Port of libavformat/{microdvd,subviewer1,subviewer,mpl2,mpsub,pjs,vplayer,stl,aqtitle}dec.c (LGPL-2.1-or-later).
using FFmpeg.Codec;
using FFmpeg.Util;
using static FFmpeg.Format.Subtitles.SubtitleText;

namespace FFmpeg.Format.Subtitles;

internal sealed class MicroDvdDemuxer : SubtitleDemuxer
{
    public static int Probe(ReadOnlySpan<byte> p)
    {
        p = SkipBom(p);
        Span<long> a = stackalloc long[1];
        for (int i = 0; i < 3; i++)
        {
            if (CScan.Scan(p, "{%*d}{}%c"u8, a) != 1 && CScan.Scan(p, "{%*d}{%*d}%c"u8, a) != 1 && CScan.Scan(p, "{DEFAULT}{}%c"u8, a) != 1) return 0;
            p = p[NextLine(p)..];
        }
        return 100;
    }

    public override void ReadHeader()
    {
        var rate = new Rational(2997, 125);
        bool real = false;
        var st = AddSubtitles(CodecId.Microdvd, 1, 1);
        Span<byte> buf = stackalloc byte[2048];
        Span<long> a = stackalloc long[2];
        for (int i = 0; !IO.Eof;)
        {
            long pos = IO.Position;
            var raw = GetLine(IO, buf);
            if (raw.IsEmpty) break;
            var line = Chomp(SkipBom(raw));
            if (line.IsEmpty) continue;
            if (i++ < 3)
            {
                double fps;
                if ((CScan.Scan(line, "{%d}{}%6lf"u8, a) == 2 || CScan.Scan(line, "{%d}{%*d}%6lf"u8, a) == 2) && (int)a[0] <= 1 &&
                    (fps = BitConverter.Int64BitsToDouble(a[1])) > 3 && fps < 100)
                {
                    rate = Rational.FromDouble(fps, 100000);
                    real = true;
                    continue;
                }
                if (st.Par.ExtraData.Length == 0 && CScan.Scan(line, "{DEFAULT}{}%c"u8, a) == 1)
                {
                    st.Par.ExtraData = line[11..].ToArray();
                    continue;
                }
            }
            int p = line.IndexOf((byte)'}') + 1;
            int q = p == 0 ? 0 : line[p..].IndexOf((byte)'}') + 1;
            if (q == 0)
            {
                Log.Warn($"Invalid event at line {i}");
                continue;
            }
            var text = line[(p + q)..];
            if (text.IsEmpty || CScan.Scan(line, "{%d}{%c"u8, a) != 2) continue;
            var e = Queue.Insert(text);
            (e.Position, e.Pts) = (pos, (int)a[0]);
            e.Duration = CScan.Scan(line, "{%d}{%d}"u8, a) == 2 ? (int)a[1] - (long)(int)a[0] : -1;
        }
        Queue.Finish();
        if (!real && Options.TryGetValue("subfps", out var s) && ParseUtils.Ratio(s, int.MaxValue) is { Num: > 0, Den: > 0 } user) rate = user;
        st.SetTimeBase(rate.Den, rate.Num);
    }
}

internal sealed class SubViewer1Demuxer : SubtitleDemuxer
{
    public static int Probe(ReadOnlySpan<byte> p) => p.IndexOf("******** START SCRIPT ********"u8) >= 0 ? 50 : 0;

    public override void ReadHeader()
    {
        AddSubtitles(CodecId.Subviewer1, 1, 1);
        int delay = 0;
        SubtitleEvent? sub = null;
        Span<byte> buf = stackalloc byte[4096];
        Span<long> a = stackalloc long[3];
        while (!IO.Eof)
        {
            var line = GetLine(IO, buf);
            if (line.IsEmpty) break;
            if (line.StartsWith("[DELAY]"u8))
            {
                line = GetLine(IO, buf);
                if (CScan.Scan(line, "%d"u8, a) == 1) delay = (int)a[0];
            }
            if (CScan.Scan(line, "[%d:%d:%d]"u8, a) != 3) continue;
            long pos = IO.Position, start = (int)a[0] * 3600L + (int)a[1] * 60L + (int)a[2] + delay;
            int n = GetLine(IO, buf).Length;
            int text = Chomp(buf[..n]).Length;
            if (text == 0)
            {
                if (sub is not null) sub.Duration = start - sub.Pts;
                continue;
            }
            if (text < n) buf[text] = 0; // the line end is part of the packet, as a terminator
            sub = Queue.Insert(buf[..n]);
            (sub.Position, sub.Pts, sub.Duration) = (pos, start, -1);
        }
        Queue.Finish();
    }
}

internal sealed class SubViewerDemuxer : SubtitleDemuxer
{
    public static int Probe(ReadOnlySpan<byte> p)
    {
        p = SkipBom(p);
        Span<long> a = stackalloc long[1];
        return CScan.Scan(p, "%*u:%*u:%*u.%*u,%*u:%*u:%*u.%*u%c"u8, a) == 1 ? 50 : p.StartsWith("[INFORMATION]"u8) ? 33 : 0;
    }

    private static bool ReadTimes(ReadOnlySpan<byte> s, ref long start, ref int duration)
    {
        Span<long> a = stackalloc long[12];
        if (CScan.Scan(s, "%u:%u:%u.%n%u%n,%u:%u:%u.%n%u%n"u8, a) != 8) return false;
        static int Multiplier(long digits) => digits switch { 1 => 100, 2 => 10, 3 => 1, _ => 0 };
        int m1 = Multiplier(a[5] - a[3]), m2 = Multiplier(a[11] - a[9]);
        if (m1 == 0 || m2 == 0) return false;
        long end = ((int)a[6] * 3600L + (int)a[7] * 60L + (int)a[8]) * 1000 + (int)a[10] * m2;
        start = ((int)a[0] * 3600L + (int)a[1] * 60L + (int)a[2]) * 1000 + (int)a[4] * m1;
        duration = (int)(end - start);
        return true;
    }

    public override void ReadHeader()
    {
        var st = AddSubtitles(CodecId.Subviewer, 1, 1000);
        SkipBom(IO);
        var header = new ByteBuilder();
        bool newEvent = true, headerDone = false;
        long start = FFConst.NoPts, pos = 0;
        int duration = -1;
        Span<byte> buf = stackalloc byte[2048];
        while (!IO.Eof)
        {
            var line = GetLine(IO, buf);
            if (line.IsEmpty) break;
            line = Chomp(line);
            if (line.At(0) == '[' && !line.StartsWith("[br]"u8))
            {
                if (line.IndexOf("[COLF]"u8) >= 0 || line.IndexOf("[SIZE]"u8) >= 0 || line.IndexOf("[FONT]"u8) >= 0 || line.IndexOf("[STYLE]"u8) >= 0) continue;
                if (headerDone) continue;
                header.Append(line).Append((byte)'\n');
                if (line.StartsWith("[END INFORMATION]"u8) || line.StartsWith("[SUBTITLE]"u8))
                {
                    st.Par.ExtraData = header.ToArray();
                    headerDone = true;
                }
                else if (!line.StartsWith("[INFORMATION]"u8)) AddMetadata(line);
            }
            else if (ReadTimes(line, ref start, ref duration))
            {
                newEvent = true;
                pos = IO.Position;
            }
            else if (!line.IsEmpty)
            {
                if (start == FFConst.NoPts) throw FFmpegException.InvalidData("subviewer: text without time");
                if (!newEvent) Queue.Insert("\n"u8, true);
                var e = Queue.Insert(line, !newEvent);
                // the position is only known for text that directly follows its time line
                if (newEvent) (e.Position, e.Pts, e.Duration) = (0, start, duration);
                newEvent = false;
            }
        }
        _ = pos;
        Queue.Finish();
    }

    private void AddMetadata(ReadOnlySpan<byte> line)
    {
        int i = 1;
        while (i < 31 && line.At(i) is not (0 or (byte)']')) i++;
        var key = new byte[i - 1];
        for (int k = 0; k < key.Length; k++) key[k] = CScan.Lower(line[k + 1]);
        if (line.At(i) == ']') i++;
        while (line.At(i) == ' ') i++;
        var value = line.From(i);
        value = value[..Math.Min(127, value.Span("]"u8))];
        Meta.Set(Metadata, Utf8Text.Decode(key), Utf8Text.Decode(value));
    }
}

internal sealed class Mpl2Demuxer : SubtitleDemuxer
{
    public static int Probe(ReadOnlySpan<byte> p)
    {
        p = SkipBom(p);
        Span<long> a = stackalloc long[3];
        for (int i = 0; i < 2; i++)
        {
            if (CScan.Scan(p, "[%ld][%ld]%c"u8, a) != 3 && CScan.Scan(p, "[%ld][]%c"u8, a) != 2) return 0;
            p = p[NextLine(p)..];
            if (p.IsEmpty) return 0;
        }
        return 100;
    }

    public override void ReadHeader()
    {
        AddSubtitles(CodecId.Mpl2, 1, 10);
        SkipBom(IO);
        Span<byte> buf = stackalloc byte[4096];
        Span<long> a = stackalloc long[4];
        while (!IO.Eof)
        {
            long pos = IO.Position, duration = -1;
            var line = GetLine(IO, buf);
            if (line.IsEmpty) break;
            line = Chomp(line);
            int text;
            if (CScan.Scan(line, "[%ld][]%c%n"u8, a) >= 2) text = (int)a[2] - 1;
            else if (CScan.Scan(line, "[%ld][%ld]%c%n"u8, a) >= 3)
            {
                text = (int)a[3] - 1;
                if (a[1] >= a[0] && unchecked(a[1] - a[0]) >= 0) duration = a[1] - a[0];
            }
            else continue;
            var e = Queue.Insert(line[text..]);
            (e.Position, e.Pts, e.Duration) = (pos, a[0], duration);
        }
        Queue.Finish();
    }
}

internal sealed class MpSubDemuxer : SubtitleDemuxer
{
    private const int TsBase = 10000000;

    public static int Probe(ReadOnlySpan<byte> p)
    {
        while (!p.IsEmpty)
        {
            if (p.StartsWith("FORMAT=TIME"u8)) return 50;
            if (p.StartsWith("FORMAT="u8)) return 16;
            int n = NextLine(p);
            if (n == 0) break;
            p = p[n..];
        }
        return 0;
    }

    private static bool ParseLine(ReadOnlySpan<byte> line, Span<long> values)
    {
        Span<long> a = stackalloc long[4];
        for (int i = 0; i < 2; i++)
        {
            a.Clear();
            int n = CScan.Scan(line, "%lld%n.%lld%n"u8, a);
            long v = a[0], f = a[2];
            if (n <= 0 || v < long.MinValue / TsBase || v > long.MaxValue / TsBase) return false;
            v *= TsBase;
            if (n == 2)
            {
                if (f < 0) return false;
                long digits = a[3] - a[1] - 1;
                for (; digits < 7; digits++) f *= 10;
                for (; digits > 7; digits--) f /= 10;
                v = (long)Int128.Clamp(v > 0 ? (Int128)v + f : (Int128)v - f, long.MinValue, long.MaxValue);
                line = line[(int)a[3]..];
            }
            else line = line[(int)a[1]..];
            values[i] = v;
        }
        return true;
    }

    public override void ReadHeader()
    {
        int rate = TsBase, common = 0;
        long current = 0;
        var chunk = new ByteBuilder();
        var reader = new TextReader(IO, detect: false);
        Span<byte> buf = stackalloc byte[1024];
        Span<long> a = stackalloc long[2];
        while (!IO.Eof)
        {
            var line = GetLine(IO, buf);
            if (line.IsEmpty) break;
            line = Chomp(line);
            if (CScan.Scan(line, "FORMAT=%d"u8, a) == 1 && (int)a[0] is > 3 and < 100 and var fps) rate = TsBase * fps;
            else if (ParseLine(line, a))
            {
                long pos = IO.Position;
                reader.ReadChunk(chunk);
                if (chunk.Length == 0) continue;
                var e = Queue.Insert(chunk.Span);
                try
                {
                    e.Pts = checked(current + a[0]);
                    if (a[1] < 0) throw FFmpegException.InvalidData("mpsub: negative duration");
                    current = checked(e.Pts + a[1]);
                }
                catch (OverflowException) { throw FFmpegException.InvalidData("mpsub: timestamp overflow"); }
                (e.Duration, e.Position) = (a[1], pos);
                common = unchecked((int)MathUtil.Gcd(e.Duration, common));
                common = unchecked((int)MathUtil.Gcd(Math.Max(e.Pts, -long.MaxValue), common));
            }
        }
        if (common > 1)
        {
            common = (int)MathUtil.Gcd(rate, common);
            foreach (var e in Queue.Events) (e.Pts, e.Duration) = (e.Pts / common, e.Duration / common);
            rate /= common;
        }
        AddSubtitles(CodecId.Text, 1, rate);
        Queue.Finish();
    }
}

internal sealed class PjsDemuxer : SubtitleDemuxer
{
    public static int Probe(ReadOnlySpan<byte> p)
    {
        Span<long> a = stackalloc long[3];
        if (CScan.Scan(p, "%ld,%ld,%c"u8, a) != 3) return 0;
        int q1 = p.Span("\"\0"u8), q2 = q1 + p.From(q1 + 1).Span("\"\0"u8) + 1;
        return p.Span("\r\n\0"u8) > q2 ? 100 : 0;
    }

    public override void ReadHeader()
    {
        AddSubtitles(CodecId.Pjs, 1, 10);
        Span<byte> buf = stackalloc byte[4096];
        Span<long> a = stackalloc long[2];
        while (!IO.Eof)
        {
            long pos = IO.Position;
            var line = GetLine(IO, buf);
            if (line.IsEmpty) break;
            line = Chomp(line);
            if (CScan.Scan(line, "%ld,%ld"u8, a) != 2) continue;
            long d = unchecked(a[1] - a[0]);
            if (a[1] < a[0] || d is < 0 or > int.MaxValue || a[0] == FFConst.NoPts) continue;
            line = line.From(line.Span("\""u8) + 1);
            var e = Queue.Insert(line[..line.Span("\""u8)]);
            (e.Position, e.Pts, e.Duration) = (pos, a[0], d);
        }
        Queue.Finish();
    }
}

internal sealed class VPlayerDemuxer : SubtitleDemuxer
{
    public static int Probe(ReadOnlySpan<byte> p)
    {
        Span<long> a = stackalloc long[1];
        return (CScan.Scan(p, "%*3d:%*2d:%*2d.%*2d%c"u8, a) == 1 || CScan.Scan(p, "%*3d:%*2d:%*2d%c"u8, a) == 1) && a[0] is ':' or ' ' or '=' ? 100 : 0;
    }

    public override void ReadHeader()
    {
        AddSubtitles(CodecId.Vplayer, 1, 100);
        Span<byte> buf = stackalloc byte[4096];
        Span<long> a = stackalloc long[6];
        while (!IO.Eof)
        {
            long pos = IO.Position;
            var line = GetLine(IO, buf);
            if (line.IsEmpty) break;
            line = Chomp(line);
            int ms = 0, i = 5;
            if (CScan.Scan(line, "%d:%d:%d.%d%c%n"u8, a) >= 5) ms = (int)a[3];
            else if (CScan.Scan(line, "%d:%d:%d%c%n"u8, a) >= 4) i = 4;
            else continue;
            if (a[i - 1] is not (':' or ' ' or '=')) continue;
            var e = Queue.Insert(line[(int)a[i]..]);
            (e.Position, e.Pts, e.Duration) = (pos, ((int)a[0] * 3600L + (int)a[1] * 60L + (int)a[2]) * 100 + ms, -1);
        }
        Queue.Finish();
    }
}

internal sealed class StlDemuxer : SubtitleDemuxer
{
    public static int Probe(ReadOnlySpan<byte> p)
    {
        p = SkipBom(p);
        while (p.At(0) is (byte)'\r' or (byte)'\n' or (byte)'$' || p.StartsWith("//"u8)) p = p[NextLine(p)..];
        Span<long> a = stackalloc long[1];
        return CScan.Scan(p, "%*d:%*d:%*d:%*d , %*d:%*d:%*d:%*d , %c"u8, a) == 1 ? 100 : 0;
    }

    public override void ReadHeader()
    {
        AddSubtitles(CodecId.Stl, 1, 100);
        Span<byte> buf = stackalloc byte[4096];
        Span<long> a = stackalloc long[9];
        while (!IO.Eof)
        {
            long pos = IO.Position;
            var line = GetLine(IO, buf);
            if (line.IsEmpty) break;
            line = Chomp(line);
            a[8] = 0;
            if (CScan.Scan(line, "%2d:%2d:%2d:%2d , %2d:%2d:%2d:%2d , %n"u8, a) < 8 || a[8] <= 0) continue;
            long start = (a[0] * 3600 + a[1] * 60 + a[2]) * 100 + a[3], end = (a[4] * 3600 + a[5] * 60 + a[6]) * 100 + a[7];
            var e = Queue.Insert(line[(int)a[8]..]);
            (e.Position, e.Pts, e.Duration) = (pos, start, end - start);
        }
        Queue.Finish();
    }
}

internal sealed class AqTitleDemuxer : SubtitleDemuxer
{
    public static int Probe(ReadOnlySpan<byte> p) => CScan.Scan(p, "-->> %d"u8, stackalloc long[1]) == 1 ? 50 : 0;

    public override void ReadHeader()
    {
        var rate = Options.TryGetValue("subfps", out var s) ? ParseUtils.Ratio(s, int.MaxValue) : new Rational(25, 1);
        AddSubtitles(CodecId.Text, rate.Den, rate.Num);
        bool newEvent = true;
        long pos = 0;
        SubtitleEvent? sub = null;
        Span<byte> buf = stackalloc byte[4096];
        Span<long> frame = [FFConst.NoPts];
        while (!IO.Eof)
        {
            var line = GetLine(IO, buf);
            if (line.IsEmpty) break;
            line = Chomp(line);
            if (CScan.Scan(line, "-->> %ld"u8, frame) == 1)
            {
                newEvent = true;
                pos = IO.Position;
                if (sub is not null && frame[0] >= sub.Pts && unchecked(frame[0] - sub.Pts) is >= 0 and < long.MaxValue and var d) sub.Duration = d;
                sub = null;
            }
            else if (!line.IsEmpty)
            {
                if (!newEvent) Queue.Insert("\n"u8, true);
                sub = Queue.Insert(line, !newEvent);
                if (newEvent) (sub.Pts, sub.Duration, sub.Position) = (frame[0], -1, pos);
                newEvent = false;
            }
        }
        Queue.Finish();
    }
}
