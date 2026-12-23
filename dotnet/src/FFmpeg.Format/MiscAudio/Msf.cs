// Port of libavformat/msf.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Codec;
using FFmpeg.Codec.Pcm;
using FFmpeg.Util;

namespace FFmpeg.Format.MiscAudio;

/// <summary>Sony PS3 MSF.</summary>
internal sealed class MsfDemuxer : Demuxer
{
    private int _size;

    public static int Probe(ReadOnlySpan<byte> d)
    {
        if (d.Length < 20 || !d.StartsWith("MSF"u8) || BinaryPrimitives.ReadUInt32BigEndian(d[8..]) == 0 || BinaryPrimitives.ReadUInt32BigEndian(d[16..]) == 0) return 0;
        return BinaryPrimitives.ReadUInt32BigEndian(d[4..]) > 16 ? 20 : 66;
    }

    public override void ReadHeader()
    {
        IO.Skip(4);
        var st = NewStream();
        var par = st.Par;
        par.CodecType = MediaType.Audio;
        uint codec = IO.ReadU32BE();
        int channels = (int)IO.ReadU32BE();
        if (channels is <= 0 or >= int.MaxValue / 1024) throw FFmpegException.InvalidData("invalid channel count");
        par.ChannelLayout = ChannelLayout.Unspecified(channels);
        uint size = IO.ReadU32BE();
        par.SampleRate = (int)IO.ReadU32BE();
        if (par.SampleRate <= 0) throw FFmpegException.InvalidData("invalid sample rate");
        switch (codec)
        {
            case 0: par.CodecId = CodecId.Pcm_s16be; break;
            case 1: par.CodecId = CodecId.Pcm_s16le; break;
            case 3:
                par.BlockAlign = 16 * channels;
                par.CodecId = CodecId.Adpcm_psx;
                break;
            case 4 or 5 or 6:
            {
                par.BlockAlign = (codec == 4 ? 96 : codec == 5 ? 152 : 192) * channels;
                if (channels > ushort.MaxValue / 2048) throw FFmpegException.InvalidData("invalid channel count");
                var x = new byte[14];
                x[0] = 1;
                BinaryPrimitives.WriteUInt16LittleEndian(x.AsSpan(2), (ushort)(2048 * channels));
                x[6] = x[8] = (byte)(codec == 4 ? 1 : 0);
                x[10] = 1;
                par.ExtraData = x;
                par.CodecId = CodecId.Atrac3;
                break;
            }
            case 7:
                st.NeedParsing = ParseMode.FullRaw;
                par.CodecId = CodecId.Mp3;
                break;
            default: throw FFmpegException.NotSupported($"Codec {codec}");
        }
        _size = par.BlockAlign != 0 ? par.BlockAlign : 1024 * channels;
        st.Duration = AudioUtil.FrameDuration(par, (int)size);
        IO.Skip(0x40 - IO.Position);
        st.SetTimeBase(1, par.SampleRate);
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (!IO.ReadPacket(pkt, _size)) return false;
        pkt.StreamIndex = 0;
        return true;
    }
}
