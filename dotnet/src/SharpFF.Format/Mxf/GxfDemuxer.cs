// Port of libavformat/gxf.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Util;

namespace SharpFF.Format.Mxf;

internal enum GxfPacket { Map = 0xbc, Media = 0xbf, Eos = 0xfb, Flt = 0xfc, Umf = 0xfd }

/// <summary>General eXchange Format (SMPTE 360M).</summary>
internal sealed class GxfDemuxer : Demuxer
{
    private static readonly Rational[] s_rates = [new(60, 1), new(60000, 1001), new(50, 1), new(30, 1), new(30000, 1001), new(25, 1), new(24, 1), new(24000, 1001), new(0, 0)];
    private static readonly Rational[] s_umfRates = [new(50, 1), new(60000, 1001), new(24, 1), new(25, 1), new(30000, 1001)];
    private long _first, _last, _aux;
    private Rational _rate;
    private int _fieldsPerFrame;

    public static int Probe(ReadOnlySpan<byte> d) => d.StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 0, 1, 0xbc]) && d.Length >= 16 && d.Slice(10, 6).SequenceEqual((ReadOnlySpan<byte>)[0, 0, 0, 0, 0xe1, 0xe2]) ? 100 : 0;

    private void AddTimecode(string key, uint tc)
    {
        if (tc >> 31 != 0) return;
        int field = (int)(tc & 0xff), frame = _fieldsPerFrame != 0 ? field / _fieldsPerFrame : field;
        Meta.Set(Metadata, key, $"{tc >> 24 & 0x1f:00}:{tc >> 16 & 0xff:00}:{tc >> 8 & 0xff:00}{((tc >> 29 & 1) != 0 ? ';' : ':')}{frame:00}");
    }

    private bool PacketHeader(out GxfPacket type, out int length)
    {
        (type, length) = (0, 0);
        if (IO.ReadU32BE() != 0 || IO.ReadByte() != 1) return false;
        type = (GxfPacket)IO.ReadByte();
        length = IO.ReadU32BE() is var l && l >> 24 != 0 ? 0 : (int)l;
        if (length < 16) return false;
        length -= 16;
        return IO.ReadU32BE() == 0 && IO.ReadByte() == 0xe1 && IO.ReadByte() == 0xe2;
    }

    private MediaStream GetStream(int id, int format)
    {
        foreach (var s in Streams) if (s.Id == id) return s;
        var st = NewStream();
        st.Id = id;
        var p = st.Par;
        (p.CodecType, p.CodecId) = format switch
        {
            3 or 4 => (MediaType.Video, CodecId.Mjpeg),
            13 or 14 or 15 or 16 or 25 => (MediaType.Video, CodecId.Dvvideo),
            11 or 12 or 20 => (MediaType.Video, CodecId.Mpeg2video),
            22 or 23 => (MediaType.Video, CodecId.Mpeg1video),
            9 => (MediaType.Audio, CodecId.Pcm_s24le),
            10 => (MediaType.Audio, CodecId.Pcm_s16le),
            17 => (MediaType.Audio, CodecId.Ac3),
            26 or 29 => (MediaType.Video, CodecId.H264),
            7 or 8 or 24 => (MediaType.Data, CodecId.None),
            30 => (MediaType.Video, CodecId.Dnxhd),
            _ => (MediaType.Unknown, CodecId.None),
        };
        if (p.CodecId is CodecId.Mpeg1video or CodecId.Mpeg2video or CodecId.H264) st.NeedParsing = ParseMode.Headers;
        if (p.CodecType != MediaType.Audio) return st;
        p.SampleRate = 48000;
        p.ChannelLayout = ChannelLayout.Default(p.CodecId == CodecId.Ac3 ? 2 : 1);
        if (p.CodecId == CodecId.Ac3) return st;
        p.BlockAlign = format == 9 ? 3 : 2;
        p.BitsPerCodedSample = 8 * p.BlockAlign;
        p.BitRate = 48000 * p.BitsPerCodedSample;
        return st;
    }

    /// <summary>The values of the tags of a track or of the material.</summary>
    private void ReadTags(ref int len, bool track)
    {
        if (track) (_rate, _fieldsPerFrame, _aux) = (new(0, 0), 0, 0x80000000);
        else _first = _last = FFConst.NoPts;
        while (len >= 2)
        {
            int tag = IO.ReadByte(), size = IO.ReadByte();
            len -= 2;
            if (size > len) return;
            len -= size;
            if (size == 4)
            {
                uint v = IO.ReadU32BE();
                if (!track && tag == 0x41) _first = v;
                else if (!track && tag == 0x42) _last = v;
                else if (track && tag == 0x50) _rate = s_rates[(int)v is >= 1 and <= 9 and var f ? f - 1 : 8];
                else if (track && tag == 0x52 && v is 1 or 2 && track && tag == 0x52) _fieldsPerFrame = (int)v;
            }
            else if (track && size == 8 && tag == 0x4d) _aux = (long)IO.ReadU64LE();
            else IO.Skip(size);
        }
    }

    private void ReadIndex(int len)
    {
        if (len < 8) return;
        uint perMap = IO.ReadU32LE(), count = Math.Min(IO.ReadU32LE(), 1000);
        len -= 8;
        if ((FormatFlags & FormatFlags.IgnoreIndex) != 0 || Streams.Count == 0 || len < 4 * count)
        {
            IO.Skip(len);
            return;
        }
        AddIndexEntry(Streams[0], 0, 0, 0, 0, 0);
        for (uint i = 0; i < count; i++) AddIndexEntry(Streams[0], IO.ReadU32LE() * 1024L, i * (long)perMap + 1, 0, 0, 0);
        IO.Skip(len - 4 * count);
    }

    public override void ReadHeader()
    {
        Rational tb = new(0, 0);
        if (!PacketHeader(out var type, out int mapLen) || type != GxfPacket.Map || IO.ReadByte() != 0xe0 || IO.ReadByte() != 0xff) return;
        mapLen -= 4;
        int len = IO.ReadU16BE();
        if (len > mapLen) return;
        mapLen -= len;
        ReadTags(ref len, false);
        IO.Skip(len);
        mapLen -= 2;
        len = IO.ReadU16BE();
        if (len > mapLen) return;
        mapLen -= len;
        while (len > 0)
        {
            int trackType = IO.ReadByte(), id = IO.ReadByte(), trackLen = IO.ReadU16BE();
            len -= 4 + trackLen;
            if ((trackType & 0x80) == 0 || (id & 0xc0) != 0xc0) continue;
            trackType &= 0x7f;
            ReadTags(ref trackLen, true);
            if (trackType is 7 or 8 or 24) AddTimecode("timecode", (uint)_aux);
            IO.Skip(trackLen);
            var st = GetStream(id & 0x3f, trackType);
            if (tb.Num == 0 || tb.Den == 0) tb = new(_rate.Den, _rate.Num * 2);
            st.StartTime = _first;
            if (_first != FFConst.NoPts && _last != FFConst.NoPts) st.Duration = _last - _first;
        }
        if (mapLen > 0) IO.Skip(mapLen);
        if (!PacketHeader(out type, out len)) throw SharpFFException.InvalidData("sync lost in header");
        if (type == GxfPacket.Flt)
        {
            ReadIndex(len);
            if (!PacketHeader(out type, out len)) throw SharpFFException.InvalidData("sync lost in header");
        }
        if (type == GxfPacket.Umf && len >= 0x39)
        {
            len -= 0x39;
            IO.Skip(5 + 0x30);
            var fps = s_umfRates[BitOperations.Log2(IO.ReadU32LE() >> 6 & 31 | 1)];
            if (tb.Num == 0 || tb.Den == 0) tb = new(fps.Den, fps.Num * 2);
            if (len >= 0x18)
            {
                len -= 0x18;
                IO.Skip(0x10);
                AddTimecode("timecode_at_mark_in", IO.ReadU32LE());
                AddTimecode("timecode_at_mark_out", IO.ReadU32LE());
            }
        }
        IO.Skip(len);
        if (tb.Num == 0 || tb.Den == 0) tb = new(1001, 60000);
        foreach (var st in Streams) st.SetTimeBase(tb.Num, tb.Den, 32);
    }

    public override bool ReadPacket(Packet pkt)
    {
        while (!IO.Eof)
        {
            if (!PacketHeader(out var type, out int len))
            {
                if (!IO.Eof) Log.Error("GXF: sync lost");
                EndedWithError = true; // also at the end of the file, as in C
                return false;
            }
            if (type == GxfPacket.Flt)
            {
                ReadIndex(len);
                continue;
            }
            if (type != GxfPacket.Media)
            {
                IO.Skip(len);
                continue;
            }
            if (len < 16) continue;
            len -= 16;
            int format = IO.ReadByte();
            var st = GetStream(IO.ReadByte(), format);
            uint field = IO.ReadU32BE(), info = IO.ReadU32BE();
            IO.Skip(6);
            int skip = 0;
            if (st.Par.CodecId is CodecId.Pcm_s24le or CodecId.Pcm_s16le)
            {
                int first = (int)(info >> 16), last = (int)(info & 0xffff), bps = AudioUtil.BitsPerSample(st.Par.CodecId) >> 3;
                if (first <= last && last * bps <= len)
                {
                    IO.Skip(first * bps);
                    skip = len - last * bps;
                    len = (last - first) * bps;
                }
                else Log.Error("invalid first and last sample values");
            }
            bool ok = IO.ReadPacket(pkt, len);
            if (skip != 0) IO.Skip(skip);
            if (!ok && len != 0) return false;
            (pkt.StreamIndex, pkt.Dts) = (st.Index, (int)field);
            if (st.Par.CodecId == CodecId.Dvvideo) pkt.Duration = _fieldsPerFrame;
            return true;
        }
        return false;
    }

    /// <summary>Goes to the next media packet at or after the timestamp and returns its timestamp.</summary>
    private long Resync(ulong interval, long timestamp)
    {
        long found = 0, current = FFConst.NoPts;
        uint tmp = IO.ReadU32BE();
        while (true)
        {
            bool ok = true;
            while (tmp != 0 && (ok = One())) { }
            if (!ok || !One()) break;
            if (tmp != 1) continue;
            long last = IO.Position;
            IO.Seek(last - 5);
            if (!PacketHeader(out var type, out _) || type != GxfPacket.Media)
            {
                IO.Seek(last);
                continue;
            }
            IO.Skip(2);
            current = (int)IO.ReadU32BE();
            found = IO.Position - 22;
            if (timestamp < 0 || timestamp <= current) break;
            IO.Seek(last);
        }
        if (found != 0) IO.Seek(found);
        return current;

        bool One()
        {
            if (interval-- == 0 || IO.Eof) return false;
            tmp = tmp << 8 | IO.ReadByte();
            return true;
        }
    }

    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        long start = Streams[streamIndex].StartTime;
        if (ts < start) ts = start;
        var index = Streams[0].PacketIndex;
        int i = index.Search(ts - start, SeekFlags.Any | SeekFlags.Backward);
        if (i < 0) return false;
        long pos = index[i].Pos, max = i < index.Count - 2 ? index[i + 2].Pos - pos : 100 << 20;
        IO.Seek(pos);
        return Math.Abs(Resync((ulong)Math.Max(max, 200 * 1024), (int)ts) - ts) <= 4;
    }

    protected override bool HasReadTimestamp => true;

    protected override long ReadTimestamp(int streamIndex, ref long pos, long limit)
    {
        IO.Seek(pos);
        long ts = Resync((ulong)(limit - pos), -1);
        pos = IO.Position;
        return ts;
    }
}
