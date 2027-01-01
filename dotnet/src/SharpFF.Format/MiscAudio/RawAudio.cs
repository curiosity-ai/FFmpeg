// Port of the audio parts of libavformat/rawdec.c and rawenc.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.MiscAudio;

/// <summary>ff_raw_audio_read_header with ff_raw_read_partial_packet.</summary>
internal class RawAudioDemuxer(CodecId id) : Demuxer
{
    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    public override void ReadHeader()
    {
        var st = NewStream();
        st.Par.CodecType = MediaType.Audio;
        st.Par.CodecId = id;
        st.NeedParsing = ParseMode.FullRaw;
        st.StartTime = 0;
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (!IO.ReadPacket(pkt, Options.GetInt("raw_packet_size", 1024, 1, int.MaxValue))) return false;
        pkt.StreamIndex = 0;
        pkt.Flags &= ~PacketFlags.Corrupt;
        return true;
    }
}

/// <summary>ff_raw_write_packet for a muxer that takes exactly one stream of one codec.</summary>
internal sealed class RawAudioMuxer(CodecId id) : Muxer
{
    public override void WriteHeader()
    {
        if (Streams.Count != 1 || Streams[0].Par.CodecId != id) throw SharpFFException.InvalidArgument($"this muxer supports exactly one {CodecDescriptors.GetName(id)} stream");
    }

    public override void WritePacket(Packet pkt) => IO.Write(pkt.Data);

    public static MuxerInfo Info(string name, string extensions, CodecId id) => new(name, extensions, CodecId.None, id, () => new RawAudioMuxer(id));
}
