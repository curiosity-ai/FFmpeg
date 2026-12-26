// Port of libavformat/spdifdec.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Misc;

/// <summary>IEC 61937: compressed audio packed into 16 bit stereo PCM. Also used by the WAV demuxer.</summary>
internal sealed class SpdifDemuxer : Demuxer
{
    private const int MaxOffset = 16384;
    private const uint Sync = 0x72F81F4E;

    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex | DemuxerFlags.NoHeader;

    /// <summary>spdif_get_offset_and_codec; payload has at least 7 bytes unless the data is truncated.</summary>
    private static bool Describe(int type, ReadOnlySpan<byte> payload, out int offset, out CodecId id)
    {
        (offset, id) = (type & 0xff) switch
        {
            1 => (6144, CodecId.Ac3),
            4 => (1536, CodecId.Mp1),
            5 => (1536, CodecId.Mp3),
            6 => (4608, CodecId.Mp3),
            7 => (AdtsSamples(payload) << 2, CodecId.Aac),
            8 => (3072, CodecId.Mp1),
            9 => (9216, CodecId.Mp2),
            10 => (4608, CodecId.Mp3),
            11 => (2048, CodecId.Dts),
            12 => (4096, CodecId.Dts),
            13 => (8192, CodecId.Dts),
            0x15 => (24576, CodecId.Eac3),
            _ => (0, CodecId.None),
        };
        return offset > 0;
    }

    /// <summary>av_adts_header_parse; 0 when invalid.</summary>
    private static int AdtsSamples(ReadOnlySpan<byte> d) =>
        d.Length < 7 || d[0] != 0xFF || (d[1] & 0xF0) != 0xF0 || (d[2] >> 2 & 15) > 12 || ((d[3] & 3) << 11 | d[4] << 3 | d[5] >> 5) < 7 ? 0 : ((d[6] & 3) + 1) * 1024;

    public static int Probe(ReadOnlySpan<byte> d) => Probe(d, out _);

    /// <summary>ff_spdif_probe.</summary>
    public static int Probe(ReadOnlySpan<byte> d, out CodecId id)
    {
        id = CodecId.None;
        int end = Math.Min(2 * MaxOffset, d.Length - 1), expected = 7, syncs = 0, consecutive = 0;
        uint state = 0;
        for (int i = 0; i < end; i++)
        {
            state = state << 8 | d[i];
            if (state != Sync || d[i + 1] >= 0x37) continue;
            syncs++;
            if (i != expected) consecutive = 0;
            else if (++consecutive >= 2) return 100;
            if (i + 5 + 7 > d.Length) break;
            end = Math.Min(i + MaxOffset, d.Length - 1);
            if (!Describe(d[i + 2] << 8 | d[i + 1], d[(i + 5)..], out int offset, out var found)) continue;
            id = found;
            if (i + offset >= d.Length) break;
            expected = i + offset;
            i = expected - 7;
        }
        return syncs == 0 ? 0 : syncs >= 6 ? 50 : 12;
    }

    public override void ReadHeader() { }

    public override bool ReadPacket(Packet pkt)
    {
        if (!Read(IO, pkt, out var id)) return false;
        if (Streams.Count == 0)
        {
            var st = NewStream();
            (st.Par.CodecType, st.Par.CodecId) = (MediaType.Audio, id);
            st.NeedParsing = id == CodecId.Eac3 ? ParseMode.Full : ParseMode.Headers;
        }
        else if (id != Streams[0].Par.CodecId) throw SharpFFException.NotSupported("codec change in IEC 61937");
        if (BitRate == 0) BitRate = 32L * Streams[0].Par.SampleRate; // that of 16 bit stereo PCM
        pkt.StreamIndex = 0;
        return true;
    }

    /// <summary>ff_spdif_read_packet without the stream handling.</summary>
    public static bool Read(IOReader io, Packet pkt, out CodecId id)
    {
        id = CodecId.None;
        for (uint state = 0; state != Sync;)
        {
            if (io.Peek(1).IsEmpty)
            {
                io.ReadByte(); // sets Eof
                return false;
            }
            state = state << 8 | io.ReadByte();
        }
        int type = io.ReadU16LE(), bits = io.ReadU16LE();
        if ((type & 0xff) == 0x15) bits <<= 3;
        long pos = io.Position - 8;
        var data = pkt.Alloc((bits + 15 & ~15) >> 3);
        pkt.Position = pos;
        if (io.ReadExact(data) < data.Length) return false;
        for (int i = 0; i + 1 < data.Length; i += 2) (data[i], data[i + 1]) = (data[i + 1], data[i]);
        if (!Describe(type, data, out int offset, out id)) throw SharpFFException.InvalidData($"data type 0x{type:x4} in IEC 61937 is not supported");
        io.Skip(offset - data.Length - 8);
        return true;
    }
}
