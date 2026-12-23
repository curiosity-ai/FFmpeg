// Port of libavformat/{av1dec,avs2dec,avs3dec,dfpwmdec,diracdec,dvbtxt,mj2kdec,rawdec}.c and libavcodec/bsf/av1_frame_merge.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Codec;
using FFmpeg.Format.Wav;
using FFmpeg.Util;

namespace FFmpeg.Format.Misc;

/// <summary>Raw streams with a probe function of their own.</summary>
internal static class RawDemuxers
{
    private const int Max = 100, Ext = 50;

    public static void Register()
    {
        Video("dirac", "", CodecId.Dirac, Dirac);
        Video("avs2", "avs,avs2", CodecId.Avs2, Avs2);
        FormatRegistry.Add(new DemuxerInfo("avs3", "avs3", null, static () => new RawEsDemuxer(MediaType.Video, CodecId.Avs3), ProbeFile: Avs3));
        Video("mjpeg_2000", "j2k", CodecId.Jpeg2000, Mjpeg2000);
        FormatRegistry.Add(new DemuxerInfo("dvbtxt", "", Dvbtxt, static () => new RawDataDemuxer(MediaType.Subtitle, CodecId.Dvb_teletext)));
        FormatRegistry.Add(new DemuxerInfo("data", "", null, static () => new RawDataDemuxer(MediaType.Data, CodecId.None)));
        FormatRegistry.Add(new DemuxerInfo("dfpwm", "dfpwm", null, static () => new DfpwmDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("obu", "obu", ObuDemuxer.ProbeObu, static () => new ObuDemuxer(false)));
        FormatRegistry.Add(new DemuxerInfo("av1", "obu", ObuDemuxer.ProbeAnnexB, static () => new ObuDemuxer(true)));
    }

    private static void Video(string name, string extensions, CodecId id, Func<ReadOnlySpan<byte>, int> probe) =>
        FormatRegistry.Add(new DemuxerInfo(name, extensions, probe, () => new RawEsDemuxer(MediaType.Video, id)));

    private static int Dirac(ReadOnlySpan<byte> d)
    {
        if (!d.StartsWith("BBCD"u8) || d.Length < 9) return 0;
        uint size = BinaryPrimitives.ReadUInt32BigEndian(d[5..]);
        if (size < 13) return 0;
        if (size + 13L > d.Length) return Max / 4;
        return d[(int)size..].StartsWith("BBCD"u8) ? Max : 0;
    }

    /// <summary>The position behind the next start code, or the end. code is only valid if found.</summary>
    private static bool Next(ReadOnlySpan<byte> d, ref int p, out int code)
    {
        code = -1;
        int i = d[p..].IndexOf("\0\0\u0001"u8);
        if (i < 0 || p + i + 3 >= d.Length) { p = d.Length; return false; }
        p += i + 4;
        code = d[p - 1];
        return true;
    }

    private static int Avs2(ReadOnlySpan<byte> d)
    {
        if (!d.StartsWith("\0\0\u0001"u8) || d.Length < 4 || d[3] != 0xb0) return 0;
        int header = 0, pictures = 0, sequences = 0, start = -1, p = 0;
        while (p < d.Length)
        {
            if (!Next(d, ref p, out int c)) break;
            if (c is not (0xb0 or 0xb1 or 0xb2 or 0xb3 or 0xb5 or 0xb6 or 0xb7)) continue;
            if (start >= 0 && header == 0) header = p - start;
            if (c == 0xb0)
            {
                if (p >= d.Length || d[p] is not (0x20 or 0x22 or 0x30 or 0x32)) return 0;
                start = p;
                sequences++;
            }
            else if (c is 0xb3 or 0xb6) pictures++;
            else if (c == 0xb1) break;
        }
        return sequences > 0 && header >= 21 && pictures > 0 ? Ext + 2 : 0;
    }

    private static int Avs3(ReadOnlySpan<byte> d, string url)
    {
        int slice = 0, pictures = 0, sequences = 0, p = 0;
        if (!url.EndsWith(".avs3", StringComparison.OrdinalIgnoreCase)) return 0;
        while (p < d.Length && Next(d, ref p, out int c))
        {
            if (c < 0xb0)
            {
                if ((0x100 | c) < slice) return 0;
                slice = 0x100 | c;
            }
            else slice = 0;
            if (c == 0xb0)
            {
                sequences++;
                if (p < d.Length && d[p] is not (0x20 or 0x22)) return 0;
            }
            else if (c is 0xb3 or 0xb6) pictures++;
            else if (c is 0xb4 or > 0xb7) return 0;
        }
        return sequences > 0 && pictures > 0 ? Max : 0;
    }

    private static int Mjpeg2000(ReadOnlySpan<byte> d)
    {
        int frames = 0, invalid = 0;
        for (int i = 0; i < d.Length - 5; i++)
        {
            int k = d[i..].IndexOf((ReadOnlySpan<byte>)[0xff, 0x4f, 0xff, 0x51]);
            if (k < 0 || (i += k) >= d.Length - 5) break;
            int size = BinaryPrimitives.ReadUInt16BigEndian(d[(i + 4)..]);
            if (size + i >= d.Length - 4) continue;
            if (d[i + 4 + size] == 0xff) frames++; else invalid++;
        }
        return invalid * 4 + 1 >= frames ? 0 : invalid == 0 && frames > 2 ? Ext / 2 : Ext / 4;
    }

    private static int Dvbtxt(ReadOnlySpan<byte> d)
    {
        if ((d.Length + 45) % 184 != 0 || d[0] is not (>= 0x10 and <= 0x1f or >= 0x99 and <= 0x9b)) return 0;
        for (int i = 1; i < d.Length; i += 46)
            if (d[i] is not (2 or 3 or 0xff) || i + 1 < d.Length && d[i + 1] != 0x2c) return 0;
        return Max / 2;
    }
}

/// <summary>ff_raw_subtitle_read_header and raw_data_read_header: chunks without a parser.</summary>
internal sealed class RawDataDemuxer(MediaType type, CodecId id) : Demuxer
{
    public override DemuxerFlags Flags => type == MediaType.Data ? DemuxerFlags.NoTimestamps : 0;

    public override void ReadHeader()
    {
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId, st.StartTime) = (type, id, 0);
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (!IO.ReadPacket(pkt, Options.GetInt("raw_packet_size", 1024))) return false;
        pkt.Flags &= ~PacketFlags.Corrupt;
        pkt.StreamIndex = 0;
        return true;
    }
}

/// <summary>DFPWM1a, one bit per sample.</summary>
internal sealed class DfpwmDemuxer : PcmDemuxerBase
{
    private int _size;

    public override void ReadHeader()
    {
        var par = NewStream().Par;
        (par.CodecType, par.CodecId, par.SampleRate, par.ChannelLayout) = (MediaType.Audio, CodecId.Dfpwm, Options.GetInt("sample_rate", 48000), ChannelLayout.Mono);
        if (Options.TryGetValue("ch_layout", out var s) && !ChannelLayout.TryParse(s, out par.ChannelLayout)) throw FFmpegException.InvalidArgument($"invalid channel layout '{s}'");
        if (par.SampleRate <= 0) throw FFmpegException.InvalidArgument("invalid sample rate");
        (par.BitsPerCodedSample, par.BlockAlign) = (1, 1);
        Streams[0].SetTimeBase(1, par.SampleRate);
        _size = DefaultPacketSize(par);
        DataOffset = IO.Position;
    }

    public override bool ReadPacket(Packet pkt) => ReadChunk(pkt, _size, true);
}

/// <summary>AV1 units with a size field, or the length delimited format of Annex B. One packet is a temporal unit.</summary>
internal sealed class ObuDemuxer(bool annexB) : Demuxer
{
    private const int MaxHeader = 2 + 8, Delimiter = 2;
    private byte[] _unit = new byte[4096], _next = [];
    private int _size;        // of the temporal unit under construction, already in the output format
    private long _unitPos = -1, _pos;
    private uint _temporal, _frame;

    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex | DemuxerFlags.NoByteSeek | DemuxerFlags.NoTimestamps;

    public override void ReadHeader()
    {
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId, st.NeedParsing) = (MediaType.Video, CodecId.Av1, ParseMode.Headers);
        st.AvgFrameRate = Options.TryGetValue("framerate", out var s) ? ParseUtils.VideoRate(s) : new Rational(25, 1);
        st.SetTimeBase(1, 1200000);
    }

    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        (_size, _temporal, _frame, _pos) = (0, 0, 0, -1);
        return false;
    }

    /// <summary>The type of the unit at the start of the data; the size of its header and payload, -1 if it is not valid.</summary>
    private static long Header(ReadOnlySpan<byte> d, bool needSize, out int type, out int start, out long payload)
    {
        (type, start, payload) = (0, 1, 0);
        if (d.IsEmpty || (d[0] & 0x80) != 0) return -1;
        type = d[0] >> 3 & 15;
        if ((d[0] & 4) != 0) start++;
        if ((d[0] & 2) == 0)
        {
            if (needSize || d.Length < start) return -1;
            payload = d.Length - start;
            return d.Length;
        }
        for (int i = 0; i < 8; i++)
        {
            if (start >= d.Length) return -1;
            byte b = d[start++];
            payload |= (long)(b & 127) << i * 7;
            if ((b & 128) == 0) break;
        }
        return payload + start > int.MaxValue ? -1 : payload + start;
    }

    /// <summary>Adds a unit with the shortest size field, as ff_cbs_write_packet does.</summary>
    private void Append(ReadOnlySpan<byte> d, int start, int payload)
    {
        int need = _size + payload + MaxHeader;
        if (need > _unit.Length) Array.Resize(ref _unit, need + need / 2);
        _unit[_size++] = (byte)(d[0] | 2);
        if ((d[0] & 4) != 0) _unit[_size++] = d[1];
        for (uint n = (uint)payload; ; n >>= 7)
        {
            _unit[_size++] = (byte)(n & 127 | (n > 127 ? 128u : 0));
            if (n <= 127) break;
        }
        d.Slice(start, payload).CopyTo(_unit.AsSpan(_size));
        _size += payload;
    }

    private bool Emit(Packet pkt)
    {
        if (_size == 0) return false;
        _unit.AsSpan(0, _size).CopyTo(pkt.Alloc(_size));
        (pkt.StreamIndex, pkt.Position, _size) = (0, annexB ? _pos : _unitPos, 0);
        return true;
    }

    /// <summary>leb: -1 at the end of the input if that is allowed.</summary>
    private int Leb(out uint value, bool eof)
    {
        value = 0;
        for (int i = 0; ; i++)
        {
            int b = IO.ReadByte();
            if (IO.Eof) return eof && i == 0 ? -1 : throw FFmpegException.InvalidData("truncated AV1 unit size");
            uint bits = (uint)b & 127;
            if (i <= 3 || i == 4 && bits < 16) value |= bits << i * 7;
            else if (bits != 0) throw FFmpegException.InvalidData("AV1 unit size out of range");
            if ((b & 128) == 0) return i + 1;
            if (i == 7) throw FFmpegException.InvalidData("AV1 unit size out of range");
        }
    }

    /// <summary>Reads the next unit into _next; -1 at the end.</summary>
    private int ReadUnit(ref long temporalPos)
    {
        if (!annexB)
        {
            _unitPosNext = IO.Position;
            Span<byte> head = stackalloc byte[MaxHeader];
            int n = IO.ReadExact(head);
            if (n == 0) return -1;
            long size = Header(head[..n], true, out _, out _, out _);
            if (size < 0) throw FFmpegException.InvalidData("Failed to read obu");
            IO.Seek(_unitPosNext);
            return Fill((int)size);
        }
        if (IO.Eof) return _temporal != 0 || _frame != 0 ? throw FFmpegException.InvalidData("truncated temporal unit") : -1;
        if (_temporal == 0)
        {
            temporalPos = IO.Position;
            do if (Leb(out _temporal, true) < 0) return -1; while (_temporal == 0);
        }
        int len;
        if (_frame == 0)
        {
            len = Leb(out _frame, false);
            if ((long)_frame + len > _temporal) throw FFmpegException.InvalidData("frame unit larger than its temporal unit");
            _temporal -= (uint)len;
        }
        len = Leb(out uint unit, false);
        if ((long)unit + len > _frame) throw FFmpegException.InvalidData("unit larger than its frame unit");
        int r = Fill((int)unit);
        (_temporal, _frame) = (_temporal - unit - (uint)len, _frame - unit - (uint)len);
        return r;
    }
    private long _unitPosNext;

    private int Fill(int size)
    {
        if (size > IO.Remaining(size)) throw FFmpegException.InvalidData("Failed to get packet for obu");
        if (_next.Length < size) _next = new byte[size + size / 2];
        if (IO.ReadExact(_next.AsSpan(0, size)) != size) throw FFmpegException.InvalidData("Failed to get packet for obu");
        return size;
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (_pos < 0) _pos = IO.Position;
        long temporalPos = _pos;
        while (true)
        {
            int n = ReadUnit(ref temporalPos);
            if (n < 0) return Emit(pkt);
            var d = _next.AsSpan(0, n);
            if (Header(d, false, out int type, out int start, out long payload) is var size && (size < 0 || size > n)) throw FFmpegException.InvalidData("invalid AV1 unit");
            if (_size == 0 && type != Delimiter) throw FFmpegException.InvalidData("Missing Temporal Delimiter.");
            bool output = type == Delimiter && Emit(pkt);
            if (_size == 0) _unitPos = _unitPosNext;
            Append(d, start, (int)payload);
            if (output) { _pos = temporalPos; return true; }
        }
    }

    // --- probes ---------------------------------------------------------------------------------------------------

    private static int Score(int type, ref bool sequence)
    {
        switch (type)
        {
            case 1: sequence = true; return -1;
            case 3 or 6: return sequence ? 52 : 0;
            case 5 or 15: return -1;
            default: return 0;
        }
    }

    public static int ProbeObu(ReadOnlySpan<byte> d)
    {
        bool sequence = false;
        long n = Header(d[..Math.Min(d.Length, MaxHeader)], true, out int type, out _, out long payload);
        if (n < 0 || type != Delimiter || payload != 0) return 0;
        for (int p = (int)n; p < d.Length;)
        {
            n = Header(d.Slice(p, Math.Min(d.Length - p, MaxHeader)), true, out type, out _, out payload);
            if (n < 0 || payload <= 0) return 0;
            p += (int)Math.Min(n, d.Length - p);
            if (Score(type, ref sequence) is >= 0 and var s) return s;
        }
        return 0;
    }

    private static int Leb(ReadOnlySpan<byte> d, ref int p, out uint value)
    {
        value = 0;
        for (int i = 0; ; i++)
        {
            if (p >= d.Length) return -1;
            int b = d[p++];
            uint bits = (uint)b & 127;
            if (i <= 3 || i == 4 && bits < 16) value |= bits << i * 7;
            else if (bits != 0) return -1;
            if ((b & 128) == 0) return i + 1;
            if (i == 7) return -1;
        }
    }

    public static int ProbeAnnexB(ReadOnlySpan<byte> d)
    {
        int p = 0;
        bool sequence = false;
        if (Leb(d, ref p, out uint temporal) < 0) return 0;
        int n = Leb(d, ref p, out uint frame);
        if (n < 0 || (long)frame + n > temporal) return 0;
        n = Leb(d, ref p, out uint unit);
        if (n < 0 || (long)unit + n >= frame) return 0;
        frame -= unit + (uint)n;
        if (p + (long)unit > d.Length || Header(d.Slice(p, (int)unit), false, out int type, out _, out long payload) < 0 || type != Delimiter || payload > 0) return 0;
        p += (int)unit;
        do
        {
            n = Leb(d, ref p, out unit);
            if (n < 0 || (long)unit + n > frame || p + (long)unit > d.Length) return 0;
            long size = Header(d.Slice(p, (int)unit), false, out type, out _, out _);
            if (size < 0 || size > unit) return 0;
            p += (int)unit;
            int s = Score(type, ref sequence);
            if (s >= 0) return s;
            frame -= unit + (uint)n;
        } while (frame != 0);
        return 0;
    }
}
