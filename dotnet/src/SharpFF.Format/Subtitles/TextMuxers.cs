// Port of libavformat/{srt,ass,webvtt,microdvd,jacosub,lrc,ttml,scc,rcwt}enc.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Subtitles;

/// <summary>Base of the muxers for a single subtitle stream of the given codecs.</summary>
internal abstract class SubtitleMuxer(params CodecId[] codecs) : Muxer
{
    protected readonly ByteBuilder Buf = new();
    public override bool TsNonStrict => true;
    public override bool TsNegative => false;
    protected abstract void Header(MediaStream st);

    public sealed override void WriteHeader()
    {
        if (Streams.Count != 1) throw SharpFFException.InvalidArgument("this subtitle format holds exactly one stream");
        var st = Streams[0];
        if (!codecs.Contains(st.Par.CodecId)) throw SharpFFException.InvalidArgument($"Unsupported subtitles codec: {st.Par.CodecId}");
        Header(st);
        Flush();
    }

    protected void Flush()
    {
        IO.Write(Buf.Span);
        Buf.Clear();
    }

    /// <summary>ffio_write_lines: normalises the line ends.</summary>
    protected void WriteLines(ReadOnlySpan<byte> s)
    {
        while (!s.IsEmpty)
        {
            int n = s.Span("\r\n"u8);
            Buf.Append(s[..n]).Append((byte)'\n');
            bool cr = s.At(n) == '\r';
            s = s.From(n + 1);
            if (cr && s.At(0) == '\n') s = s[1..];
        }
    }
}

internal sealed class SrtMuxer() : SubtitleMuxer(CodecId.Text, CodecId.Subrip)
{
    private int _index = 1;
    protected override void Header(MediaStream st) => st.SetTimeBase(1, 1000);

    private void Time(long t) => Buf.Append($"{(int)(t / 3600000):02}:{(int)(t / 60000) % 60:02}:{(int)(t / 1000) % 60:02},{(int)(t % 1000):03}");

    public override void WritePacket(Packet pkt)
    {
        if (pkt.Pts == FFConst.NoPts || pkt.Duration < 0)
        {
            Log.Warn($"Insufficient timestamps in event number {_index}.");
            return;
        }
        Buf.Append($"{_index++}\n");
        Time(pkt.Pts);
        Buf.Append(" --> "u8);
        Time(pkt.Pts + pkt.Duration);
        if (pkt.GetSideData(PacketSideDataType.SubtitlePosition) is { } p)
        {
            Span<int> v = [-1, -1, -1, -1];
            if (p.Length == 16) Bytes.Read(p, v);
            Buf.Append($"  X1:{v[0]:03} X2:{v[2]:03} Y1:{v[1]:03} Y2:{v[3]:03}");
        }
        Buf.Append((byte)'\n').Append(pkt.Data).Append("\n\n"u8);
        Flush();
    }
}

internal sealed class AssMuxer() : SubtitleMuxer(CodecId.Ass)
{
    private readonly PriorityQueue<byte[], (int Order, long Sequence)> _cache = new();
    private long _sequence;
    private int _expected;
    private bool _ssa, _ignoreOrder;
    private byte[] _trailer = [];
    public override bool TsNegative => true; // AVFMT_NOTIMESTAMPS

    protected override void Header(MediaStream st)
    {
        _ignoreOrder = Options.GetInt("ignore_readorder", 0) != 0;
        st.SetTimeBase(1, 100);
        ReadOnlySpan<byte> x = st.Par.ExtraData;
        if (x.IsEmpty) return;
        var s = x.CString();
        int size = x.Length, events = s.IndexOf("\n[Events]"u8);
        if (events >= 0 && s[events..].IndexOf("Format:"u8) is >= 0 and var f && s[(events + f)..].IndexOf((byte)'\n') is >= 0 and var end)
        {
            size = events + f + end + 1;
            _trailer = x[size..].ToArray();
        }
        WriteLines(x[..size]);
        _ssa = s.IndexOf("\n[V4+ Styles]"u8) < 0;
        if (events < 0) Buf.Append($"[Events]\nFormat: {(_ssa ? "Marked" : "Layer")}, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n");
    }

    private void Purge(bool force)
    {
        while (_cache.TryPeek(out var line, out var key) && (force || key.Order == _expected))
        {
            _cache.Dequeue();
            if (key.Order != _expected) Log.Warn($"ReadOrder gap found between {_expected} and {key.Order}");
            Buf.Append("Dialogue: "u8).Append(line).Append((byte)'\n');
            _expected = key.Order + 1;
        }
        Flush();
    }

    private static (int H, int M, int S, int Cs) Split(long t) =>
        (int)(t / 360000) is var h && h > 9 ? (9, 59, 59, 99) : (h, (int)(t / 6000) % 60, (int)(t / 100) % 60, (int)(t % 100));

    public override void WritePacket(Packet pkt)
    {
        ReadOnlySpan<byte> p = pkt.Data.CString();
        int order = (int)CScan.Strtol(p, 10, out int used);
        if (order < _expected) Log.Warn($"Unexpected ReadOrder {order}");
        p = p[used..];
        if (p.At(0) == ',') p = p[1..];
        if (_ssa && p.StartsWith("Marked="u8)) p = p[7..];
        long layer = CScan.Strtol(p, 10, out used);
        p = p[used..];
        if (p.At(0) == ',') p = p[1..];
        var (h1, m1, s1, c1) = Split(pkt.Pts);
        var (h2, m2, s2, c2) = Split(pkt.Pts + pkt.Duration);
        Buf.Append($"{(_ssa ? "Marked=" : "")}{layer},{h1}:{m1:02}:{s1:02}.{c1:02},{h2}:{m2:02}:{s2:02}.{c2:02},{p.TrimEnd("\r\n"u8)}");
        _cache.Enqueue(Buf.ToArray(), (order, _sequence++));
        Buf.Clear();
        Purge(_ignoreOrder);
    }

    public override void WriteTrailer()
    {
        Purge(true);
        WriteLines(_trailer);
        Flush();
    }
}

internal sealed class WebVttMuxer() : SubtitleMuxer(CodecId.Webvtt)
{
    protected override void Header(MediaStream st)
    {
        st.SetTimeBase(1, 1000);
        Buf.Append("WEBVTT\n"u8);
    }

    private void Time(long t)
    {
        long s = t / 1000, m = s / 60, h = m / 60;
        if (h > 0) Buf.Append($"{h:02}:");
        Buf.Append($"{m - 60 * h:02}:{s - 60 * m:02}.{t - 1000 * s:03}");
    }

    public override void WritePacket(Packet pkt)
    {
        Buf.Append((byte)'\n');
        if (pkt.GetSideData(PacketSideDataType.WebvttIdentifier) is { Length: > 0 } id) Buf.Append(id.CString()).Append((byte)'\n');
        Time(pkt.Pts);
        Buf.Append(" --> "u8);
        Time(pkt.Pts + pkt.Duration);
        if (pkt.GetSideData(PacketSideDataType.WebvttSettings) is { Length: > 0 } settings) Buf.Append((byte)' ').Append(settings.CString());
        Buf.Append((byte)'\n').Append(pkt.Data).Append((byte)'\n');
        Flush();
    }
}

internal sealed class MicroDvdMuxer() : SubtitleMuxer(CodecId.Microdvd)
{
    public override bool TsNegative => true; // AVFMT_NOTIMESTAMPS

    protected override void Header(MediaStream st)
    {
        if (st.Par.ExtraData.Length > 0) Buf.Append("{DEFAULT}{}"u8).Append(st.Par.ExtraData).Append((byte)'\n');
        // like C, which passes the frame rate where the time base is expected and so falls back to the old one if there is none
        if (st.AvgFrameRate is { Num: > 0, Den: > 0 } r) st.SetTimeBase(r.Num, r.Den);
    }

    public override void WritePacket(Packet pkt)
    {
        Buf.Append($"{{{pkt.Pts}}}");
        if (pkt.Duration < 0) Buf.Append("{}"u8);
        else Buf.Append($"{{{pkt.Pts + pkt.Duration}}}");
        Buf.Append(pkt.Data).Append((byte)'\n');
        Flush();
    }
}

internal sealed class JacosubMuxer() : SubtitleMuxer(CodecId.Jacosub)
{
    protected override void Header(MediaStream st) => Buf.Append(st.Par.ExtraData);
    public override void WritePacket(Packet pkt) => IO.Write(pkt.Data);
}

internal sealed class LrcMuxer() : SubtitleMuxer(CodecId.Subrip, CodecId.Text)
{
    private int _precision, _fraction = 1;
    public override bool TsNegative => true;

    protected override void Header(MediaStream st)
    {
        _precision = Options.GetInt("precision", 2);
        if (_precision is < 1 or > 6) throw SharpFFException.InvalidArgument("lrc: precision must be 1 to 6");
        for (int i = 0; i < _precision; i++) _fraction *= 10;
        st.SetTimeBase(1, 1000000);
        if (Meta.Get(Metadata, "creation_time") is { } time && DateTime.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
            Meta.Set(Metadata, "creation_time", date.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture));
        LrcDemuxer.ConvertKeys(Metadata, toNative: true);
        if (BitExact) Meta.Remove(Metadata, "ve");
        else Meta.Set(Metadata, "ve", "63.24.100");
        foreach (var (k, v) in Metadata)
            if (v.Length > 0) Buf.Append($"[{Utf8Text.Encode(k)}:{Utf8Text.Encode(v.Replace('\n', ' ').Replace('\r', ' '))}]\n");
        Buf.Append((byte)'\n');
    }

    public override void WritePacket(Packet pkt)
    {
        if (pkt.Pts == FFConst.NoPts) return;
        var line = pkt.Data.TrimEnd("\r\n"u8).TrimStart("\r\n"u8);
        ulong t = (ulong)(pkt.Pts < 0 ? unchecked(-pkt.Pts) : pkt.Pts);
        long fraction = MathUtil.RescaleQ((long)(t % 1000000), new(1, 1000000), new(1, _fraction));
        while (true)
        {
            int next = line.IndexOf((byte)'\n');
            var l = next < 0 ? line : line[..next];
            if (next > 0 && l[^1] == '\r') l = l[..^1];
            if (l.At(0) == '[') Log.Warn("Subtitle starts with '[', may cause problems with LRC format.");
            Buf.Append(pkt.Pts < 0 ? "[-"u8 : "["u8).Append($"{t / 60000000:02}:{t / 1000000 % 60:02}.");
            for (int digits = _fraction / 10; digits > 1 && fraction < digits; digits /= 10) Buf.Append((byte)'0');
            Buf.Append($"{fraction}]").Append(l).Append((byte)'\n');
            if (next < 0) break;
            line = line[(next + 1)..];
        }
        Flush();
    }
}

internal sealed class TtmlMuxer() : SubtitleMuxer(CodecId.Ttml)
{
    /// <summary>TTMLENC_EXTRADATA_SIGNATURE: set by the TTML encoder, whose packets are paragraphs. Otherwise a packet is a whole document.</summary>
    internal static ReadOnlySpan<byte> Signature => "lavc-ttmlenc"u8;
    private const string DefaultNamespaces = "  xmlns=\"http://www.w3.org/ns/ttml\"\n  xmlns:ttm=\"http://www.w3.org/ns/ttml#metadata\"\n  xmlns:tts=\"http://www.w3.org/ns/ttml#styling\"\n  xmlns:ttp=\"http://www.w3.org/ns/ttml#parameter\"\n";
    private bool _paragraphs, _written;

    protected override void Header(MediaStream st)
    {
        ReadOnlySpan<byte> x = st.Par.ExtraData;
        _paragraphs = x.StartsWith(Signature);
        st.SetTimeBase(1, 1000);
        if (!_paragraphs) return;
        x = x[Signature.Length..];
        ReadOnlySpan<byte> tt = System.Text.Encoding.ASCII.GetBytes(DefaultNamespaces), body = default;
        if (!x.IsEmpty)
        {
            int a = x.IndexOf((byte)0), b = a < 0 ? -1 : x[(a + 1)..].IndexOf((byte)0);
            if (b < 0) throw SharpFFException.InvalidData("Failed to parse TTML header values from extradata");
            tt = x[..a];
            body = x.Slice(a + 1, b);
        }
        Buf.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<tt\n"u8).Append(tt).Append("  xml:lang=\""u8);
        Buf.AppendXml(Utf8Text.Encode(Meta.Get(st.Metadata, "language") ?? ""), doubleQuotes: true).Append("\">\n"u8).Append(body).Append("  <body>\n    <div>\n"u8);
    }

    private void Time(ReadOnlySpan<byte> tag, long t)
    {
        long s = t / 1000, m = s / 60, h = m / 60;
        Buf.Append($"{tag}=\"{h:02}:{m - 60 * h:02}:{s - 60 * m:02}.{t - 1000 * s:03}\"");
    }

    public override void WritePacket(Packet pkt)
    {
        if (_paragraphs)
        {
            Buf.Append("      <p\n"u8);
            Time("        begin"u8, pkt.Pts);
            Buf.Append((byte)'\n');
            Time("        end"u8, pkt.Pts + pkt.Duration);
            Buf.Append((byte)'>').Append(pkt.Data).Append("</p>\n"u8);
            Flush();
            return;
        }
        if (_written) throw SharpFFException.InvalidArgument("Attempting to write multiple TTML documents into a single document! The XML specification forbids this as there has to be a single root tag.");
        IO.Write(pkt.Data);
        _written = true;
    }

    public override void WriteTrailer()
    {
        if (_paragraphs) IO.Write("    </div>\n  </body>\n</tt>\n"u8);
    }
}

internal sealed class SccMuxer() : SubtitleMuxer(CodecId.Eia_608)
{
    private (int, int, int, int) _previous = (-1, -1, -1, -1);
    private bool _inside;
    private int _n;

    protected override void Header(MediaStream st)
    {
        st.SetTimeBase(1, 1000);
        Buf.Append("Scenarist_SCC V1.0\n"u8);
    }

    public override void WritePacket(Packet pkt)
    {
        long pts = pkt.Pts;
        if (pts == FFConst.NoPts)
        {
            Log.Warn("Insufficient timestamps.");
            return;
        }
        var t = (H: (int)(pts / 3600000), M: (int)(pts / 60000) % 60, S: (int)(pts / 1000) % 60, F: (int)(pts % 1000) / 33);
        var d = pkt.Data;
        for (int i = 0; i + 3 <= d.Length; i += 3)
        {
            if (d[i] != 0xfc || d[i + 1] == 0x80 && d[i + 2] == 0x80) continue;
            if (!_inside)
            {
                Buf.Append($"\n{t.H:02}:{t.M:02}:{t.S:02}:{t.F:02}\t");
                _inside = true;
            }
            if (_n++ > 0) Buf.Append((byte)' ');
            Buf.Append($"{d[i + 1]:x2}{d[i + 2]:x2}");
        }
        if (Buf.Length == 0) return;
        if (_previous != t)
        {
            Buf.Append((byte)'\n');
            (_n, _inside) = (0, false);
        }
        _previous = t;
        Flush();
    }
}

internal sealed class RcwtMuxer() : SubtitleMuxer(CodecId.Eia_608)
{
    private const int MaxSize = 65535 * 3;
    private readonly byte[] _cluster = new byte[MaxSize];
    private int _size;
    private long _pts = FFConst.NoPts;

    protected override void Header(MediaStream st)
    {
        st.SetTimeBase(1, 1000);
        // magic number, writing application and its version, format version, reserved
        Buf.Append([0xCC, 0xCC, 0xED, 0xFF, 0, 0x60, 0, 1, 0, 0, 0]);
    }

    private void FlushCluster()
    {
        if (_size > 0)
        {
            IO.WriteU64LE((ulong)_pts);
            IO.WriteU16LE((ushort)(_size / 3));
            IO.Write(_cluster.AsSpan(0, _size));
        }
        (_size, _pts) = (0, FFConst.NoPts);
    }

    public override void WritePacket(Packet pkt)
    {
        var d = pkt.Data;
        if (d.Length < 3) return;
        if (pkt.Pts != _pts)
        {
            FlushCluster();
            _pts = pkt.Pts;
        }
        if (pkt.Pts == FFConst.NoPts)
        {
            Log.Warn("Ignoring CC packet with no PTS");
            return;
        }
        for (int i = 0; i <= d.Length - 3;)
        {
            if (_size == MaxSize) FlushCluster(); // loses the time like C
            if ((d[i] & 4) == 0 && (d[i] & 3) != 3)
            {
                i++;
                continue;
            }
            d.Slice(i, 3).CopyTo(_cluster.AsSpan(_size));
            _size += 3;
            i += 3;
        }
    }

    public override void WriteTrailer() => FlushCluster();
}
