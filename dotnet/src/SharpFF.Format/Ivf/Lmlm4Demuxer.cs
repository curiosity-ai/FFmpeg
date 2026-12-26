// Port of libavformat/lmlm4.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Ivf;

/// <summary>Linux Media Labs MPEG-4 capture files: MPEG-4 pictures and MP2 frames in 512 byte blocks.</summary>
internal sealed class Lmlm4Demuxer : Demuxer
{
    private const int MpegAudio = 4, Invalid = 3, MaxPacketSize = 1024 * 1024;

    public static int Probe(ReadOnlySpan<byte> d)
    {
        if (d.Length < 11 || d[0] != 0 || d[1] != 0) return 0;
        int type = BinaryPrimitives.ReadUInt16BigEndian(d[2..]);
        uint size = BinaryPrimitives.ReadUInt32BigEndian(d[4..]);
        if (type > MpegAudio || type == Invalid || size is 0 or > MaxPacketSize) return 0;
        if (type == MpegAudio) return (BinaryPrimitives.ReadUInt16BigEndian(d[8..]) & 0xfffe) == 0xfffc ? 33 : 0;
        return d[8] == 0 && d[9] == 0 && d[10] == 1 ? 20 : 0;
    }

    public override void ReadHeader()
    {
        var video = NewStream();
        (video.Par.CodecType, video.Par.CodecId, video.NeedParsing) = (MediaType.Video, CodecId.Mpeg4, ParseMode.Headers);
        video.SetTimeBase(1001, 30000);
        var audio = NewStream();
        (audio.Par.CodecType, audio.Par.CodecId, audio.NeedParsing) = (MediaType.Audio, CodecId.Mp2, ParseMode.Headers);
    }

    public override bool ReadPacket(Packet pkt)
    {
        IO.ReadU16BE(); // channel number
        int type = IO.ReadU16BE();
        uint size = IO.ReadU32BE();
        if (type is > MpegAudio or Invalid) throw SharpFFException.InvalidData("invalid or unsupported frame_type");
        if (size is > MaxPacketSize or <= 8)
        {
            if (IO.Eof) return false;
            throw SharpFFException.InvalidData($"packet size {size} is invalid");
        }
        if (!IO.ReadPacket(pkt, (int)size - 8)) return false;
        IO.Skip(-size & 511);
        if (type == 0) pkt.Flags = PacketFlags.Key;
        pkt.StreamIndex = type == MpegAudio ? 1 : 0;
        return true;
    }
}
