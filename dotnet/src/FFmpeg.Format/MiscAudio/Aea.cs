// Port of libavformat/aeadec.c and aeaenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using FFmpeg.Codec;
using FFmpeg.Format.Wav;
using FFmpeg.Util;

namespace FFmpeg.Format.MiscAudio;

/// <summary>MD STUDIO audio (ATRAC1).</summary>
internal sealed class AeaDemuxer : PcmDemuxerBase
{
    private const int UnitSize = 212;
    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    public static int Probe(ReadOnlySpan<byte> d)
    {
        if (d.Length <= 2048 + UnitSize || BinaryPrimitives.ReadUInt32LittleEndian(d) != 0x800) return 0;
        int ch = d[264], score = 0;
        if (ch != 1 && ch != 2) return 0;
        int size = ch * UnitSize;
        for (int i = 2048 + size; i + size <= d.Length; i += size)
        {
            // the redundant copy of the block size mode; bytes behind the probe buffer read as zero
            if (At(d, i) != At(d, i + UnitSize) || At(d, i + 1) != At(d, i + UnitSize + 1)) return 0;
            score++;
        }
        return Math.Min(25 + score, 100);

        static byte At(ReadOnlySpan<byte> d, int i) => i < d.Length ? d[i] : (byte)0;
    }

    public override void ReadHeader()
    {
        var st = NewStream();
        IO.ReadU32LE();
        byte[] title = IO.ReadBytes(256);
        if (title.Length < 256) throw FFmpegException.InvalidData("truncated AEA header");
        int n = Array.IndexOf(title, (byte)0);
        if (n < 0) n = 256;
        if (n > 0) st.Metadata["title"] = Encoding.UTF8.GetString(title, 0, n);
        IO.ReadU32LE();
        int channels = IO.ReadByte();
        IO.Skip(1783);
        if (channels is < 1 or > 8) throw FFmpegException.InvalidData($"Channels {channels} not supported!");
        var par = st.Par;
        par.CodecType = MediaType.Audio;
        par.CodecId = CodecId.Atrac1;
        par.SampleRate = 44100;
        par.BitRate = 146000 * channels;
        par.ChannelLayout = ChannelLayout.Default(channels);
        par.BlockAlign = UnitSize * channels;
        st.SetTimeBase(1, 44100);
        DataOffset = IO.Position;
    }

    public override bool ReadPacket(Packet pkt) => ReadChunk(pkt, Streams[0].Par.BlockAlign);
}

internal sealed class AeaMuxer : Muxer
{
    private long _frames;

    public override void WriteHeader()
    {
        var st = Streams[0];
        if (Streams.Count != 1 || st.Par.CodecId != CodecId.Atrac1) throw FFmpegException.InvalidArgument("aea muxer supports exactly one atrac1 stream");
        int channels = st.Par.ChannelLayout.Channels;
        if (channels is not (1 or 2)) throw FFmpegException.InvalidArgument($"Only maximum 2 channels are supported in the audio stream, {channels} channels were found.");
        if (st.Par.SampleRate != 44100) throw FFmpegException.InvalidArgument($"Invalid sample rate ({st.Par.SampleRate}) AEA only supports 44.1kHz.");
        var h = new byte[2048];
        h[1] = 8;
        if (st.Metadata.TryGetValue("title", out var title))
        {
            byte[] t = Encoding.UTF8.GetBytes(title);
            t.AsSpan(0, Math.Min(t.Length, 256)).CopyTo(h.AsSpan(4));
        }
        h[264] = (byte)channels;
        IO.Write(h);
    }

    public override void WritePacket(Packet pkt)
    {
        IO.Write(pkt.Data);
        _frames++;
    }

    public override void WriteTrailer()
    {
        if (!IO.CanSeek) return;
        long end = IO.Position;
        IO.Seek(260);
        IO.WriteU32LE((uint)Math.Min(_frames * Streams[0].Par.ChannelLayout.Channels, uint.MaxValue));
        IO.Seek(end);
    }
}
