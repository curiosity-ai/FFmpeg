// Port of libavformat/lxfdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Misc;

/// <summary>VR native stream (LXF).</summary>
internal sealed class LxfDemuxer : Demuxer
{
    private const int SampleRate = 48000;
    private int _frame;
    private uint _videoFormat, _packetType, _extended;

    private static ReadOnlySpan<byte> Ident => "LEITCH\0\0"u8;

    public static int Probe(ReadOnlySpan<byte> d) => d.StartsWith(Ident) ? 100 : 0;

    /// <summary>The size of the payload, or -1 at the end of the file.</summary>
    private int PacketHeader()
    {
        Span<byte> header = stackalloc byte[256];
        header.Clear();
        if (IO.ReadExact(header[..8]) != 8) return -1;
        while (!header[..8].SequenceEqual(Ident))
        {
            if (IO.Eof) return -1;
            header[1..8].CopyTo(header);
            header[7] = IO.ReadByte();
        }
        if (IO.ReadExact(header.Slice(8, 8)) != 8) return -1;
        uint version = L(header, 8), size = L(header, 12);
        if (size < (version != 0 ? 72 : 60) || size > 256 || (size & 3) != 0) throw SharpFFException.InvalidData("invalid LXF header size");
        if (IO.ReadExact(header[16..(int)size]) != size - 16) return -1;
        _packetType = L(header, 16);
        int p = version != 0 ? 40 : 32, ret;
        _extended = 0;
        switch (_packetType)
        {
            case 0:
                _videoFormat = L(header, p);
                ret = (int)L(header, p + 4);
                IO.Skip((long)L(header, p + 12) + L(header, p + 20));
                break;
            case 1:
                if (Streams.Count < 2) return 0;
                if (version == 0) p += 8;
                uint format = L(header, p), channels = L(header, p + 4);
                int track = (int)L(header, p + 8);
                var par = Streams[1].Par;
                var old = par.CodecId;
                par.BitsPerCodedSample = (int)(format >> 6 & 0x3f);
                if (par.BitsPerCodedSample != (format & 0x3f)) throw SharpFFException.NotSupported("Not tightly packed PCM");
                par.CodecId = par.BitsPerCodedSample switch
                {
                    16 => CodecId.Pcm_s16le_planar, 20 => CodecId.Pcm_lxf, 24 => CodecId.Pcm_s24le_planar, 32 => CodecId.Pcm_s32le_planar,
                    _ => throw SharpFFException.NotSupported("LXF PCM size"),
                };
                if (par.CodecId != old) ParametersChanged(Streams[1]);
                if ((int)(track * 8L / par.BitsPerCodedSample) == SampleRate * 5005 / 30000) Streams[0].SetTimeBase(1001, 30000);
                else Streams[0].SetTimeBase(1, 25);
                long total = BitOperations.PopCount(channels) * (long)track;
                if (total is < 0 or > int.MaxValue) throw SharpFFException.InvalidData("invalid LXF track size");
                ret = (int)total;
                break;
            default:
                ret = (int)L(header, p + 4);
                if (L(header, p) == 1) _extended = L(header, p + 8);
                break;
        }
        return ret >= 0 ? ret : throw SharpFFException.InvalidData("invalid LXF packet size");
    }

    private static uint L(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadUInt32LittleEndian(d[at..]);

    public override void ReadHeader()
    {
        int size = PacketHeader();
        if (size < 0) throw new SharpFFException(ErrorCode.EndOfFile, "end of file in the LXF header");
        if (size != 120) throw SharpFFException.InvalidData("expected 120 B size header");
        Span<byte> h = stackalloc byte[120];
        if (IO.ReadExact(h) != 120) throw new SharpFFException(ErrorCode.EndOfFile, "truncated LXF header");
        var st = NewStream();
        uint video = L(h, 40), disk = L(h, 116);
        st.Duration = L(h, 32);
        var par = st.Par;
        par.CodecType = MediaType.Video;
        par.BitRate = 1000000 * (video >> 14 & 0xff);
        par.CodecTag = video & 15;
        par.CodecId = par.CodecTag switch
        {
            0 => CodecId.Mjpeg, 1 => CodecId.Mpeg1video, 2 or 3 or 9 => CodecId.Mpeg2video, 4 or 5 or 6 => CodecId.Dvvideo, 7 or 8 => CodecId.Rawvideo, _ => CodecId.None,
        };
        st.NeedParsing = ParseMode.Headers;
        st = NewStream();
        (st.Par.CodecType, st.Par.SampleRate) = (MediaType.Audio, SampleRate);
        st.Par.ChannelLayout = ChannelLayout.Unspecified(1 << (int)(disk >> 4 & 3) + 1);
        st.SetTimeBase(1, SampleRate);
        IO.Skip(_extended);
    }

    public override bool ReadPacket(Packet pkt)
    {
        int size;
        do if ((size = PacketHeader()) < 0) return false;
        while (_packetType > 1);
        if (IO.Remaining(size) < size) return false;
        if (IO.ReadExact(pkt.Alloc(size)) != size) return false;
        pkt.StreamIndex = (int)_packetType;
        if (_packetType != 0) return true;
        if ((_videoFormat >> 22 & 3) < 2) pkt.Flags |= PacketFlags.Key;
        pkt.Dts = _frame++;
        return true;
    }
}
