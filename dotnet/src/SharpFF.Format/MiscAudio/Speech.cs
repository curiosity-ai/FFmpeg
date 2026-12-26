// Port of libavformat/gsmdec.c and g728dec.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.MiscAudio;

internal sealed class GsmDemuxer : Demuxer
{
    private const int BlockSize = 33, BlockSamples = 160, Rate = 8000;

    public static int Probe(ReadOnlySpan<byte> d)
    {
        int valid = 0, invalid = 0;
        for (int i = 0; i < d.Length - 32; i += BlockSize)
            if ((d[i] & 0xf0) == 0xd0) valid++;
            else invalid++;
        return valid >> 5 > invalid ? 51 : 0;
    }

    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    public override void ReadHeader()
    {
        int rate = Options.GetInt("sample_rate", Rate);
        if (rate is < 1 or > int.MaxValue / BlockSize) throw SharpFFException.InvalidArgument($"invalid sample rate {rate}");
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId, st.Par.ChannelLayout, st.Par.SampleRate) = (MediaType.Audio, CodecId.Gsm, ChannelLayout.Mono, rate);
        st.Par.BitRate = BlockSize * 8 * rate / BlockSamples;
        st.SetTimeBase(BlockSamples, Rate);
    }

    public override bool ReadPacket(Packet pkt)
    {
        long pos = IO.Position;
        if (!IO.ReadPacket(pkt, BlockSize)) return false;
        if (pkt.Size < BlockSize) throw SharpFFException.InvalidData("truncated GSM block");
        (pkt.StreamIndex, pkt.Position, pkt.Duration, pkt.Pts) = (0, pos, 1, pos / BlockSize);
        return true;
    }
}

internal sealed class G728Demuxer : Demuxer
{
    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    public override void ReadHeader()
    {
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId, st.Par.ChannelLayout, st.Par.SampleRate) = (MediaType.Audio, CodecId.G728, ChannelLayout.Mono, 8000);
        (st.Par.BitRate, st.Par.BlockAlign) = (16000, 5);
        st.SetTimeBase(1, 8000);
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (!IO.ReadPacket(pkt, 1020)) return false;
        pkt.StreamIndex = 0;
        pkt.Flags &= ~PacketFlags.Corrupt;
        pkt.Duration = pkt.Size / 5 * 20;
        return true;
    }
}
