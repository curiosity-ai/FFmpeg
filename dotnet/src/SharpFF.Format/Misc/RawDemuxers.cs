// Port of libavformat/{avs2dec,avs3dec,dfpwmdec,diracdec,dvbtxt,mj2kdec,rawdec}.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Format.Wav;
using SharpFF.Util;

namespace SharpFF.Format.Misc;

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
        Video("lcevc", "lcevc", CodecId.Lcevc, Lcevc);
        FormatRegistry.Add(new DemuxerInfo("dvbtxt", "", Dvbtxt, static () => new RawDataDemuxer(MediaType.Subtitle, CodecId.Dvb_teletext)));
        FormatRegistry.Add(new DemuxerInfo("data", "", null, static () => new RawDataDemuxer(MediaType.Data, CodecId.None)));
        FormatRegistry.Add(new DemuxerInfo("dfpwm", "dfpwm", null, static () => new DfpwmDemuxer()));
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

    private static int Lcevc(ReadOnlySpan<byte> d)
    {
        bool key = false;
        for (int p = 0; p < d.Length - 4;)
        {
            int i = d[p..].IndexOf("\0\0\u0001"u8);
            if (i < 0 || (p += i + 3) >= d.Length - 1) break;
            if ((d[p] & 0xC1) != 0x41 || d[p + 1] != 0xff) return 0;
            key |= (d[p] >> 1 & 31) == 29;
        }
        return key ? Ext + 1 : 0;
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
        if (!IO.ReadPacket(pkt, Options.GetInt("raw_packet_size", 1024, 1, int.MaxValue))) return false;
        pkt.Flags &= ~PacketFlags.Corrupt;
        pkt.StreamIndex = 0;
        return true;
    }
}

/// <summary>DFPWM1a, one bit per sample.</summary>
internal sealed class DfpwmDemuxer : PcmDemuxerBase
{
    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    private int _size;

    public override void ReadHeader()
    {
        var par = NewStream().Par;
        (par.CodecType, par.CodecId, par.SampleRate, par.ChannelLayout) = (MediaType.Audio, CodecId.Dfpwm, Options.GetInt("sample_rate", 48000, 0, int.MaxValue), ChannelLayout.Mono);
        if (Options.TryGetValue("ch_layout", out var s) && !ChannelLayout.TryParse(s, out par.ChannelLayout)) throw SharpFFException.InvalidArgument($"invalid channel layout '{s}'");
        if (par.SampleRate <= 0) throw SharpFFException.InvalidArgument("invalid sample rate");
        (par.BitsPerCodedSample, par.BlockAlign) = (1, 1);
        Streams[0].SetTimeBase(1, par.SampleRate);
        _size = DefaultPacketSize(par);
        DataOffset = IO.Position;
    }

    public override bool ReadPacket(Packet pkt) => ReadChunk(pkt, _size, true);
}
