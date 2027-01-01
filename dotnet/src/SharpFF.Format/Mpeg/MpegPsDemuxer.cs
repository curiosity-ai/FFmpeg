// Port of the MPEG program stream demuxer of libavformat/mpeg.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mpeg;

/// <summary>MPEG-1 system streams, MPEG-2 program streams (.mpg, .vob, .evo) and raw PES streams.</summary>
internal sealed class MpegPsDemuxer : Demuxer
{
    private const int MaxSyncSize = 100000;
    private const int PackStart = 0x1ba, SystemHeader = 0x1bb, StreamMap = 0x1bc, Private1 = 0x1bd, Padding = 0x1be, Private2 = 0x1bf;

    private readonly byte[] _esType = new byte[256];
    /// <summary>0 unknown, 1 yes, -1 no.</summary>
    private int _sofdec;
    private bool _dvd, _cctv, _rawAc3;

    public override DemuxerFlags Flags => DemuxerFlags.NoHeader | DemuxerFlags.TsDiscont | DemuxerFlags.ShowIds;
    protected override bool HasReadTimestamp => true;

    // ---------------------------------------------------------------- probing

    private static int At(ReadOnlySpan<byte> b, int i) => (uint)i < (uint)b.Length ? b[i] : 0;

    private static bool CheckPes(ReadOnlySpan<byte> p)
    {
        int p4 = At(p, 4) & 0xC0;
        bool pes2 = (At(p, 3) & 0xC0) == 0x80 && p4 != 0x40 && (p4 == 0 || p4 >> 2 == (At(p, 6) & 0xF0));
        int i = 3;
        while (i < p.Length && p[i] == 0xFF) i++;
        if ((At(p, i) & 0xC0) == 0x40) i += 2;
        int c = At(p, i);
        bool pes1;
        if ((c & 0xF0) == 0x20) pes1 = (c & At(p, i + 2) & At(p, i + 4) & 1) != 0;
        else if ((c & 0xF0) == 0x30) pes1 = (c & At(p, i + 2) & At(p, i + 4) & At(p, i + 5) & At(p, i + 7) & At(p, i + 9) & 1) != 0;
        else pes1 = c == 0x0F;
        return pes1 || pes2;
    }

    public static int Probe(ReadOnlySpan<byte> buf)
    {
        uint code = uint.MaxValue;
        int sys = 0, packs = 0, private1 = 0, video = 0, audio = 0, invalid = 0, endPes = 0;
        for (int i = 0; i < buf.Length; i++)
        {
            code = code << 8 | buf[i];
            if ((code & 0xffffff00) != 0x100) continue;
            int len = At(buf, i + 1) << 8 | At(buf, i + 2);
            bool pes = endPes <= i && CheckPes(buf[i..]);
            bool pack = (At(buf, i + 1) & 0xC0) == 0x40 || (At(buf, i + 1) & 0xF0) == 0x20;
            bool isVideo = (code & 0xf0) == 0xe0, isAudio = (code & 0xe0) == 0xc0;
            if (code == SystemHeader) sys++;
            else if (code == PackStart && pack) packs++;
            else if (isVideo && pes)
            {
                endPes = i + len;
                video++;
            }
            // skip the payload of private and audio streams to avoid start code emulation
            else if (isAudio && pes) { audio++; i += len; }
            else if (code == Private1 && pes) { private1++; i += len; }
            else if (code == 0x1fd && pes) video++; // VC-1
            else if (isVideo || isAudio || code == Private1) invalid++;
        }
        int score = video + audio > invalid + 1 ? 25 : 0; // invalid VDR files and short PES streams
        if (sys > invalid && sys * 9 <= packs * 10) return audio > 12 || video > 3 || packs > 2 ? 52 : 25 + (audio + video + packs > 1 ? 1 : 0);
        if (packs > invalid && (private1 + video + audio) * 10 >= packs * 9) return packs > 2 ? 52 : 25;
        if (video != 0 ^ audio != 0 && (audio > 4 || video > 1) && sys == 0 && packs == 0 && buf.Length > 2048 && video + audio > invalid)
            return audio > 12 || video > 6 + 2 * invalid ? 51 : 25;
        return score;
    }

    // ---------------------------------------------------------------- PES headers

    public override void ReadHeader()
    {
        long pos = IO.Position;
        Span<byte> tag = stackalloc byte[6];
        int n = IO.ReadExact(tag);
        int zero = tag[..n].IndexOf((byte)0);
        if (tag.StartsWith("IMKH"u8)) _cctv = true;
        else if (tag.SequenceEqual("Sofdec"u8)) _sofdec = 1;
        else { IO.Seek(pos); return; }
        if (zero >= 0) IO.Seek(pos + zero + 1); // avio_get_str stops behind a terminating zero
    }

    /// <summary>ff_parse_pes_pts.</summary>
    internal static long ParsePts(ReadOnlySpan<byte> b) =>
        (long)(b[0] & 0x0e) << 29 | (long)(BinaryPrimitives.ReadUInt16BigEndian(b[1..]) >> 1) << 15 | (long)BinaryPrimitives.ReadUInt16BigEndian(b[3..]) >> 1;

    private long ReadPts(int c)
    {
        Span<byte> b = stackalloc byte[5];
        b[0] = c < 0 ? IO.ReadByte() : (byte)c;
        return IO.ReadExact(b[1..]) < 4 ? FFConst.NoPts : ParsePts(b);
    }

    private int FindStartCode(int size)
    {
        uint state = 0xff;
        while (size-- > 0 && !IO.Eof)
        {
            uint v = IO.ReadByte();
            bool found = state == 1;
            state = (state << 8 | v) & 0xffffff;
            if (found) return (int)state;
        }
        return -1;
    }

    private void ParseStreamMap()
    {
        int length = IO.ReadU16BE();
        IO.Skip(2);
        int info = IO.ReadU16BE();
        IO.Skip(info + 2);
        int map = length - info - 10; // the coded map length is not trusted
        while (map >= 4 && !IO.Eof)
        {
            byte type = IO.ReadByte(), id = IO.ReadByte();
            int es = IO.ReadU16BE();
            _esType[id] = type;
            IO.Skip(es);
            map -= 4 + es;
        }
        IO.Skip(4); // CRC
    }

    private static bool BcdTime(ReadOnlySpan<byte> t)
    {
        static int V(int b) => (b >> 4) * 10 + (b & 15);
        return V(t[0]) <= 23 && V(t[1]) <= 59 && V(t[2]) <= 59 && (t[0] & 15) < 10 && (t[1] & 15) < 10 && (t[2] & 15) < 10;
    }

    /// <summary>Inspects a private stream 2 packet: Sofdec marker, or DVD navigation (PCI/DSI). False: drop the packet.</summary>
    private bool CheckPrivate2()
    {
        long start = IO.Position;
        int len = IO.ReadU16BE();
        if (_sofdec != 0) // the first packet decides
        {
            if (_dvd)
            {
                IO.Seek(start);
                return true;
            }
            IO.Skip(len);
            return false;
        }
        var d = IO.Peek(len);
        if (d.Length != len)
        {
            IO.Skip(len);
            return false;
        }
        int s = len >= 6 ? d[..(len - 5)].IndexOf((byte)'S') : -1;
        _sofdec = s >= 0 && d.Slice(s + 1, 5).SequenceEqual("ofdec"u8) ? 1 : -1;
        if (_sofdec < 0)
        {
            if (len == 980 && d[0] == 0)
                _dvd = BcdTime(d[0x19..]) && BinaryPrimitives.ReadUInt32BigEndian(d[0x11..]) >= BinaryPrimitives.ReadUInt32BigEndian(d[0x0d..]);
            else if (len == 1018 && d[0] == 1) _dvd = BcdTime(d[0x1d..]);
        }
        if (_dvd)
        {
            IO.Seek(start);
            return true;
        }
        IO.Skip(len);
        return false;
    }

    /// <summary>mpegps_read_pes_header: returns the payload size, -1 at the end of the file, or also where no start code is near unless <paramref name="patient"/>.</summary>
    internal int ReadPesHeader(out long position, out int startCode, out long pts, out long dts, bool patient = true)
    {
        long lastSync = IO.Position;
        position = 0;
        pts = dts = FFConst.NoPts;
        bool resync = false;
        while (true)
        {
            if (resync) IO.Seek(lastSync);
            resync = false;
            startCode = FindStartCode(MaxSyncSize);
            lastSync = IO.Position;
            if (startCode < 0)
            {
                if (IO.Eof || !patient) return -1;
                continue;
            }
            if (startCode is PackStart or SystemHeader) continue;
            if (startCode == Padding) { IO.Skip(IO.ReadU16BE()); continue; }
            if (startCode == Private2 && !CheckPrivate2()) continue;
            if (startCode == StreamMap) { ParseStreamMap(); continue; }
            if (startCode is not (>= 0x1c0 and <= 0x1ef or Private1 or Private2 or 0x1fd)) continue;

            position = IO.Position - 4;
            int len = IO.ReadU16BE();
            pts = dts = FFConst.NoPts;
            if (startCode != Private2)
            {
                int c = 0xff;
                while (c == 0xff && len >= 1)
                {
                    c = IO.ReadByte();
                    len--;
                }
                if (c == 0xff) { resync = true; continue; }
                if ((c & 0xc0) == 0x40)
                {
                    IO.ReadByte(); // buffer scale and size
                    c = IO.ReadByte();
                    len -= 2;
                }
                if ((c & 0xe0) == 0x20)
                {
                    dts = pts = ReadPts(c);
                    len -= 4;
                    if ((c & 0x10) != 0)
                    {
                        dts = ReadPts(-1);
                        len -= 5;
                    }
                }
                else if ((c & 0xc0) == 0x80)
                {
                    if (!ReadMpeg2Header(ref len, ref startCode, out pts, out dts)) { resync = true; continue; }
                }
                else if (c != 0xf) continue;
            }
            if (startCode == Private1)
            {
                var sub = IO.Peek(2);
                startCode = sub.Length > 0 ? sub[0] : 0;
                _rawAc3 = sub is [0x0b, 0x77];
                if (_rawAc3) startCode = 0x80;
                else
                {
                    IO.ReadByte();
                    if (startCode != 0x0b) len--;
                    // C does not count the byte of an 0x0b sub stream id, which only matters for streams that are dropped anyway
                }
            }
            if (len < 0) { resync = true; continue; }
            if (dts != FFConst.NoPts && IO.CanSeek)
                foreach (var st in Streams)
                {
                    if (st.Id != startCode) continue;
                    st.PacketIndex.Reduce();
                    AddIndexEntry(st, position, dts, 0, 0, IndexFlags.Keyframe);
                }
            return len;
        }
    }

    private bool ReadMpeg2Header(ref int len, ref int startCode, out long pts, out long dts)
    {
        pts = dts = FFConst.NoPts;
        int flags = IO.ReadByte(), header = IO.ReadByte();
        len -= 2;
        if (header > len) return false;
        len -= header;
        if ((flags & 0x80) != 0)
        {
            dts = pts = ReadPts(-1);
            header -= 5;
            if ((flags & 0x40) != 0)
            {
                dts = ReadPts(-1);
                header -= 5;
            }
        }
        if ((flags & 0x3f) != 0 && header == 0) flags &= 0xC0;
        if ((flags & 1) != 0)
        {
            int ext = IO.ReadByte();
            header--;
            // skip private data, the packet sequence counter and the P-STD buffer size
            int skip = ext >> 4 & 0xb;
            skip += skip & 9;
            if ((ext & 0x40) != 0 || skip > header) ext = skip = 0;
            IO.Skip(skip);
            header -= skip;
            if ((ext & 1) != 0)
            {
                int ext2 = IO.ReadByte();
                header--;
                if ((ext2 & 0x7f) > 0)
                {
                    int id = IO.ReadByte();
                    if ((id & 0x80) == 0) startCode = (startCode & 0xff) << 8 | id;
                    header--;
                }
            }
        }
        if (header < 0) return false;
        IO.Skip(header);
        return true;
    }

    // ---------------------------------------------------------------- packets

    public override bool ReadPacket(Packet pkt)
    {
        while (true)
        {
            int len = ReadPesHeader(out long pos, out int code, out long pts, out long dts);
            if (len < 0) return false;
            bool pcmDvd = false, pcmDvda = false, lpcm = code is >= 0xa0 and <= 0xaf;
            if (code is >= 0x80 and <= 0xcf)
            {
                if (len < 4) { IO.Skip(len); continue; }
                if (!_rawAc3)
                {
                    if (lpcm)
                    {
                        if (len < 6) { IO.Skip(len); continue; }
                        var h = IO.Peek(6);
                        if (h.Length != 6) throw SharpFFException.InvalidData("truncated LPCM header");
                        // DVD-Video has the dynamic range control byte here; only 0xa0 carries LPCM in DVD-Audio
                        pcmDvd = h[5] == 0x80;
                        pcmDvda = code == 0xa0 && !pcmDvd;
                    }
                    else
                    {
                        int skip = code is >= 0xb0 and <= 0xbf ? 4 : 3; // MLP/TrueHD has a 4 byte header
                        IO.Skip(skip);
                        len -= skip;
                    }
                }
            }
            var st = StreamById(code) ?? AddStream(code, len, pcmDvd, pcmDvda);
            if (st is null || st.Discard) { IO.Skip(len); continue; }
            if (lpcm)
            {
                int header = st.Par.CodecId == CodecId.Mlp ? _rawAc3 ? 6 : 9 : st.Par.CodecId == CodecId.Pcm_dvd && !_rawAc3 ? 3 : 0;
                if (_rawAc3 ? len < header : len <= header) { IO.Skip(len); continue; }
                IO.Skip(header);
                len -= header;
            }
            if (len == 0) pkt.Alloc(0);
            else if (!IO.ReadPacket(pkt, len)) return false;
            else if (pkt.Size < len) pkt.Flags |= PacketFlags.Corrupt;
            (pkt.Pts, pkt.Dts, pkt.Position, pkt.StreamIndex) = (pts, dts, pos, st.Index);
            return true;
        }
    }

    private MediaStream? AddStream(int code, int len, bool pcmDvd, bool pcmDvda)
    {
        int probe = 0;
        var (id, type) = (CodecId.None, MediaType.Audio);
        switch ((int)_esType[code & 0xff])
        {
            case 0x01 or 0x02: (id, type) = (CodecId.Mpeg2video, MediaType.Video); break;
            case 0x03 or 0x04: id = CodecId.Mp3; break;
            case 0x0f: id = CodecId.Aac; break;
            case 0x10: (id, type) = (CodecId.Mpeg4, MediaType.Video); break;
            case 0x1b: (id, type) = (CodecId.H264, MediaType.Video); break;
            case 0x24: (id, type) = (CodecId.Hevc, MediaType.Video); break;
            case 0x33: (id, type) = (CodecId.Vvc, MediaType.Video); break;
            case 0x81: id = CodecId.Ac3; break;
            case 0x90: id = CodecId.Pcm_alaw; break;
            case 0x91 when _cctv: id = CodecId.Pcm_mulaw; break;
            default:
                switch (code)
                {
                    case >= 0x1e0 and <= 0x1ef:
                        type = MediaType.Video;
                        var b = IO.Peek(8);
                        if (b.Length < 8) throw SharpFFException.InvalidData("truncated video packet");
                        if (b is [0, 0, 1, 0xb0, _, _, _, _] && (b[6] != 0 || b[7] != 1)) id = CodecId.Cavs;
                        else probe = 1;
                        break;
                    case Private2: (id, type) = (CodecId.Dvd_nav_packet, MediaType.Data); break;
                    case >= 0x1c0 and <= 0x1df:
                        if (_sofdec > 0) (id, probe) = (CodecId.Adpcm_adx, 50); // auto-detect AC-3
                        else if (_cctv && code == 0x1c0 && len > 80) (id, probe) = (CodecId.Pcm_alaw, 50);
                        else (id, probe) = (CodecId.Mp2, _cctv ? 25 : 0);
                        break;
                    case >= 0x80 and <= 0x87: id = CodecId.Ac3; break;
                    case >= 0x88 and <= 0x8f or >= 0x98 and <= 0x9f: id = CodecId.Dts; break;
                    case >= 0xa0 and <= 0xaf: id = pcmDvda ? CodecId.Pcm_dvda : pcmDvd ? CodecId.Pcm_dvd : CodecId.Mlp; break;
                    case >= 0xb0 and <= 0xbf: id = CodecId.Truehd; break;
                    case >= 0xc0 and <= 0xcf: id = CodecId.Ac3; break; // both AC-3 and E-AC-3 in EVOB files
                    case >= 0x20 and <= 0x3f: (id, type) = (CodecId.Dvd_subtitle, MediaType.Subtitle); break;
                    case >= 0xfd55 and <= 0xfd5f: (id, type) = (CodecId.Vc1, MediaType.Video); break;
                    case 0x69 or 0x49: (id, type) = (CodecId.Ivtv_vbi, MediaType.Subtitle); break;
                    default: return null;
                }
                break;
        }
        if (TryNewStream() is not { } st) return null;
        st.Id = code;
        (st.Par.CodecType, st.Par.CodecId) = (type, id);
        if (id is CodecId.Pcm_alaw or CodecId.Pcm_mulaw)
        {
            st.Par.ChannelLayout = ChannelLayout.Default(1);
            st.Par.SampleRate = 8000;
        }
        if (probe != 0) RequestCodecProbe(st, probe);
        st.NeedParsing = ParseMode.Full;
        return st;
    }

    /// <summary>mpegps_read_dts.</summary>
    protected override long ReadTimestamp(int streamIndex, ref long pos, long limit)
    {
        IO.Seek(pos);
        while (true)
        {
            int len = ReadPesHeader(out long p, out int code, out _, out long dts, false);
            if (len < 0) return FFConst.NoPts;
            if (code == Streams[streamIndex].Id && dts != FFConst.NoPts)
            {
                pos = p;
                return dts;
            }
            IO.Skip(len);
        }
    }
}
