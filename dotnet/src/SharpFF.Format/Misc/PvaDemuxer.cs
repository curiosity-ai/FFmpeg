// Port of libavformat/pva.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Misc;

/// <summary>TechnoTrend PVA.</summary>
internal sealed class PvaDemuxer : Demuxer
{
    private const int MaxPayload = 0x17f8, Magic = 'A' << 8 | 'V';
    private int _continuePes;

    private static int Check(ReadOnlySpan<byte> p)
    {
        if (p.Length < 8) return -1;
        int length = p[6] << 8 | p[7];
        return (p[0] << 8 | p[1]) != Magic || p[2] is 0 or > 2 || p[4] != 0x55 || (p[5] & 0xe0) != 0 || length > MaxPayload ? -1 : length + 8;
    }

    public static int Probe(ReadOnlySpan<byte> d)
    {
        int len = Check(d);
        return len < 0 ? 0 : d.Length >= len + 8 && Check(d[len..]) >= 0 ? 50 : 25;
    }

    public override void ReadHeader()
    {
        foreach (var (type, id, wrap) in (ReadOnlySpan<(MediaType, CodecId, int)>)[(MediaType.Video, CodecId.Mpeg2video, 32), (MediaType.Audio, CodecId.Mp2, 33)])
        {
            var st = NewStream();
            (st.Par.CodecType, st.Par.CodecId, st.NeedParsing) = (type, id, ParseMode.Full);
            st.SetTimeBase(1, 90000, wrap);
            AddIndexEntry(st, 0, 0, 0, 0, IndexFlags.Keyframe);
        }
    }

    /// <summary>read_part_of_packet: 0, or negative on error.</summary>
    private int ReadPart(out long pts, out int length, out int id, bool readPacket)
    {
        while (true)
        {
            pts = FFConst.NoPts;
            long start = IO.Position;
            int sync = IO.ReadU16BE();
            id = IO.ReadByte();
            IO.ReadByte();
            IO.ReadByte();
            int flags = IO.ReadByte();
            length = IO.ReadU16BE();
            if (sync != Magic || id is not (1 or 2) || length > MaxPayload) return -1;
            if (id == 1)
            {
                if ((flags & 0x10) != 0)
                {
                    pts = IO.ReadU32BE();
                    length -= 4;
                }
            }
            else
            {
                if (_continuePes == 0)
                {
                    uint signal = IO.ReadU24BE();
                    IO.ReadByte();
                    int pesLength = IO.ReadU16BE(), pesFlags = IO.ReadU16BE(), header = IO.ReadByte();
                    if (IO.Eof) return -1;
                    if (signal != 1 || header == 0)
                    {
                        IO.Skip(length - 9);
                        if (!readPacket) return -1;
                        continue;
                    }
                    Span<byte> h = stackalloc byte[256];
                    h = h[..header];
                    if (IO.ReadExact(h) < header) return -1;
                    length -= 9 + header;
                    _continuePes = pesLength - 3 - header;
                    if ((pesFlags & 0x80) != 0 && (h[0] & 0xf0) == 0x20)
                    {
                        if (header < 5)
                        {
                            IO.Skip(length);
                            return -1;
                        }
                        pts = (long)(h[0] & 0x0e) << 29 | (long)((h[1] << 8 | h[2]) >> 1) << 15 | (uint)(h[3] << 8 | h[4]) >> 1;
                    }
                }
                _continuePes = Math.Max(_continuePes - length, 0);
            }
            if (pts != FFConst.NoPts) AddIndexEntry(Streams[id - 1], start, pts, 0, 0, IndexFlags.Keyframe);
            return 0;
        }
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (ReadPart(out long pts, out int length, out int id, true) < 0 || length <= 0 || !IO.ReadPacket(pkt, length))
            return IO.Eof ? false : throw SharpFFException.InvalidData("invalid PVA packet");
        (pkt.StreamIndex, pkt.Pts) = (id - 1, pts);
        return true;
    }

    protected override bool HasReadTimestamp => true;

    protected override long ReadTimestamp(int streamIndex, ref long pos, long limit)
    {
        long end = (long)Math.Min((ulong)(pos + MaxPayload * 8), (ulong)pos + (ulong)limit), res = FFConst.NoPts;
        while (pos < end)
        {
            IO.Seek(pos);
            _continuePes = 0;
            if (ReadPart(out res, out int length, out int id, false) != 0)
            {
                res = FFConst.NoPts;
                pos++;
                continue;
            }
            if (id - 1 == streamIndex && res != FFConst.NoPts) break;
            pos = IO.Position + length;
        }
        _continuePes = 0;
        return res;
    }
}
