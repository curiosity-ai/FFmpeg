// Port of libavformat/{supdec,supenc,dvbsub}.c and the VobSub demuxer of mpeg.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Format.Mpeg;
using SharpFF.Util;
using static SharpFF.Format.Subtitles.SubtitleText;

namespace SharpFF.Format.Subtitles;

/// <summary>Raw HDMV Presentation Graphic Stream subtitles.</summary>
internal sealed class SupDemuxer : Demuxer
{
    public const int Magic = 0x5047;
    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    public static int Probe(ReadOnlySpan<byte> p)
    {
        int n = 0;
        for (; n < 10; n++)
        {
            if (p.Length < 13) break;
            if (BinaryPrimitives.ReadUInt16BigEndian(p) != Magic) return 0;
            int size = BinaryPrimitives.ReadUInt16BigEndian(p[11..]) + 13;
            if (p.Length < size) break;
            p = p[size..];
        }
        return n switch { 0 => 0, 1 => 12, < 4 => 25, < 10 => 50, _ => 100 };
    }

    public override void ReadHeader()
    {
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId) = (MediaType.Subtitle, CodecId.Hdmv_pgs_subtitle);
        st.SetTimeBase(1, 90000, 32);
    }

    public override bool ReadPacket(Packet pkt)
    {
        long pos = IO.Position;
        if (IO.ReadU16BE() != Magic) return IO.Eof ? false : throw SharpFFException.InvalidData("sup: segment without the PG signature");
        uint pts = IO.ReadU32BE(), dts = IO.ReadU32BE();
        var h = IO.Peek(3);
        int size = h.Length < 3 ? 3 : 3 + BinaryPrimitives.ReadUInt16BigEndian(h[1..]);
        if (size > 3 && IO.Remaining(4) <= 3 || !IO.ReadPacket(pkt, size)) return false;
        (pkt.StreamIndex, pkt.Position, pkt.Pts) = (0, pos, pts);
        pkt.Dts = dts != 0 ? dts : FFConst.NoPts; // many files have a DTS of 0 in all packets
        pkt.Flags |= PacketFlags.Key;
        return true;
    }
}

internal sealed class SupMuxer() : SubtitleMuxer(CodecId.Hdmv_pgs_subtitle)
{
    protected override void Header(MediaStream st) => st.SetTimeBase(1, 90000, 32);

    public override void WritePacket(Packet pkt)
    {
        ReadOnlySpan<byte> d = pkt.Data;
        uint pts = pkt.Pts == FFConst.NoPts ? 0 : (uint)pkt.Pts, dts = pkt.Dts == FFConst.NoPts ? 0 : (uint)pkt.Dts;
        while (d.Length > 2)
        {
            int len = BinaryPrimitives.ReadUInt16BigEndian(d[1..]) + 3;
            if (len > d.Length) throw SharpFFException.InvalidData($"sup: not enough data, skipping {d.Length} bytes");
            IO.WriteU16BE(SupDemuxer.Magic);
            IO.WriteU32BE(pts);
            IO.WriteU32BE(dts);
            IO.Write(d[..len]);
            d = d[len..];
        }
        if (d.Length > 0) throw SharpFFException.InvalidData($"sup: skipping {d.Length} bytes after the last segment in the frame");
    }
}

/// <summary>DVB subtitle segments without a container.</summary>
internal sealed class DvbSubDemuxer : Demuxer
{
    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    public static int Probe(ReadOnlySpan<byte> p)
    {
        int best = 0, budget = 1 << 23; // C has no limit here, which takes quadratic time on made-up input
        Span<byte> histogram = stackalloc byte[5];
        for (int i = 0; i < p.Length && budget > 0; i++)
        {
            if (p[i] != 0x0f)
            {
                int skip = p[i..].IndexOf((byte)0x0f);
                if (skip < 0) break;
                i += skip;
            }
            var q = p[i..];
            int n = 0;
            histogram.Clear();
            for (; q.Length > 6 && q[0] == 0x0f; n++)
            {
                int type = q[1], len = BinaryPrimitives.ReadUInt16BigEndian(q[4..]);
                if (type is >= 0x10 and <= 0x14) histogram[type - 0x10]++;
                else if (type != 0x80) break;
                if (6 + len > q.Length) break;
                q = q[(6 + len)..];
                budget--;
            }
            if (n > best && histogram[..4].IndexOf((byte)0) < 0) best = n;
        }
        return best > 5 ? 50 : 0;
    }

    public override void ReadHeader()
    {
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId, st.StartTime) = (MediaType.Subtitle, CodecId.Dvb_subtitle, 0);
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (!IO.ReadPacket(pkt, 1024)) return false;
        pkt.Flags &= ~PacketFlags.Corrupt;
        pkt.StreamIndex = 0;
        return true;
    }
}

/// <summary>VobSub: an .idx text file with the times and positions of the subtitles in an MPEG program stream (.sub).</summary>
internal sealed class VobSubDemuxer : Demuxer
{
    private const int MaxStreams = 32;
    private readonly List<SubtitleQueue> _queues = [];
    private MpegPsDemuxer? _ps;

    public override DemuxerFlags Flags => DemuxerFlags.ShowIds;
    protected override bool HasSeek2 => true;

    public static int Probe(ReadOnlySpan<byte> p) => p.StartsWith("# VobSub index file,"u8) ? 100 : 0;

    public override void Dispose()
    {
        _ps?.Dispose();
        base.Dispose();
    }

    private void OpenSub()
    {
        if (!Options.TryGetValue("sub_name", out var name))
        {
            if (Url.Length < 4 || Url[^4] != '.') throw SharpFFException.InvalidData("The input index filename is too short to guess the associated .SUB file");
            name = Url[..^3] + (Url.EndsWith("IDX", StringComparison.Ordinal) ? "SUB" : "sub");
        }
        _ps = new MpegPsDemuxer { IO = OpenUrl(name), Url = name, Lists = Lists };
        _ps.ReadHeader();
    }

    public override void ReadHeader()
    {
        OpenSub();
        var header = new ByteBuilder();
        bool inHeader = true;
        int langIdx = 0, id = -1;
        long delay = 0;
        string language = "", alt = "";
        MediaStream? st = null;
        Span<byte> buf = stackalloc byte[2048];
        Span<long> a = stackalloc long[5];
        while (!IO.Eof)
        {
            var line = GetLine(IO, buf);
            if (line.IsEmpty) break;
            line = Chomp(line);
            if (line.StartsWith("id:"u8))
            {
                // C scans into id and stream_id even when only the first one is there, and then replaces both
                if (CScan.Scan(line, "id: %63[^,], index: %u"u8, a) != 2)
                {
                    Log.Warn($"Unable to parse index line '{Utf8Text.Decode(line)}', assuming 'id: und, index: 0'");
                    (language, id) = ("und", 0);
                }
                else (language, id) = (Utf8Text.Decode(CScan.Text(line, a[0])), (int)a[1]);
                if ((uint)id >= MaxStreams) throw SharpFFException.InvalidArgument("Maximum number of subtitles streams reached");
                inHeader = false;
                alt = "";
            }
            else if (line.StartsWith("timestamp:"u8))
            {
                if (id == -1) throw SharpFFException.InvalidData("Timestamp declared before any stream");
                if (st is null || st.Id != id) st = Streams.Find(s => s.Id == id);
                if (st is null)
                {
                    st = NewStream();
                    _queues.Add(new SubtitleQueue { SortByPosition = true, KeepDuplicates = true });
                    (st.Id, st.Par.CodecType, st.Par.CodecId) = (id, MediaType.Subtitle, CodecId.Dvd_subtitle);
                    st.SetTimeBase(1, 1000);
                    Meta.Set(st.Metadata, "language", language);
                    if (alt.Length > 0) Meta.Set(st.Metadata, "title", alt);
                }
                if (CScan.Scan(line[10..], "%02d:%02d:%02d:%03d, filepos: %llx"u8, a) != 5) throw SharpFFException.InvalidData($"Unable to parse timestamp line '{Utf8Text.Decode(line)}', abort parsing");
                var e = _queues[st.Index].Insert(default(ReadOnlySpan<byte>));
                (e.Position, e.Pts, e.StreamIndex) = (a[4], (a[0] * 3600 + a[1] * 60 + a[2]) * 1000 + a[3] + delay, st.Index);
            }
            else if (line.StartsWith("alt:"u8))
            {
                alt = Utf8Text.Decode(line[4..].TrimStart((byte)' '));
                inHeader = false;
            }
            else if (line.StartsWith("delay:"u8))
            {
                var p = line[6..].TrimStart((byte)' ');
                bool negative = p.At(0) == '-';
                if (negative || p.At(0) == '+') p = p[1..];
                a.Clear();
                _ = CScan.Scan(p, "%d:%d:%d:%d"u8, a);
                delay = ((int)a[0] * 3600L + (int)a[1] * 60L + (int)a[2]) * 1000 + (int)a[3];
                if (negative) delay = -delay;
            }
            else if (line.StartsWith("langidx:"u8))
            {
                if (CScan.Scan(line[8..], "%d"u8, a) == 1) langIdx = (int)a[0];
                else Log.Error("Invalid langidx specified");
            }
            else if (inHeader && line.At(0) is not (0 or (byte)'#')) header.Append(line).Append((byte)'\n');
        }
        if ((uint)langIdx < (uint)Streams.Count) Streams[langIdx].Disposition |= Disposition.Default;
        foreach (var q in _queues) q.Finish();
        foreach (var s in Streams) s.Par.ExtraData = header.ToArray();
    }

    public override bool ReadPacket(Packet pkt)
    {
        SubtitleQueue? q = null;
        foreach (var c in _queues) if (c.Next is { } n && (q is null || n.Pts < q.Next!.Pts)) q = c;
        if (q?.Next is not { } sub) return false;
        q.Advance();
        var io = _ps!.IO;
        long pos = sub.Position;
        // the distance to the next packet limits the size, which helps when the length in the header is nonsense
        int max = (int)((q.Next?.Position ?? (io.Length < 0 ? pos + 0xffff : io.Length)) - pos), total = 0, stored = 0;
        if (pos >= 0) io.Seek(pos);
        byte[] data = [];
        do
        {
            long start = io.Position;
            int len = _ps.ReadPesHeader(out _, out int code, out _, out _);
            if (len < 0)
            {
                if (stored > 0) break; // raise the packet even if it is incomplete
                return false;
            }
            len &= 0xffff;
            int size = len + (int)(io.Position - start);
            if (total + size > max) break;
            total += size;
            if ((code & 0x1f) != Streams[sub.StreamIndex].Id) break;
            if (stored + len > data.Length) Array.Resize(ref data, Math.Max(2 * data.Length, stored + len));
            stored += io.ReadExact(data.AsSpan(stored, len));
        }
        while (total < max);
        pkt.CopyFrom(data.AsSpan(0, stored));
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Position, pkt.StreamIndex, pkt.Flags) = (sub.Pts, sub.Pts, sub.Duration, pos, sub.StreamIndex, sub.Flags);
        return true;
    }

    protected override bool Seek2(int streamIndex, long min, long ts, long max, SeekFlags flags)
    {
        if (streamIndex >= 0) return _queues[streamIndex].Seek(streamIndex, min, ts, max, flags);
        if (Streams.Count != 1) RescaleInterval(new(1, FFConst.TimeBase), Streams[0].TimeBase, ref min, ref ts, ref max);
        bool ok = true;
        foreach (var q in _queues) ok &= q.Seek(-1, min, ts, max, flags);
        return ok;
    }
}
