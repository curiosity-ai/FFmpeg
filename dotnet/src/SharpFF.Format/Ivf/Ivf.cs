// Port of libavformat/ivfdec.c and ivfenc.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Ivf;

internal sealed class IvfDemuxer : Demuxer
{
    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    public static int Probe(ReadOnlySpan<byte> d) => d.Length >= 8 && d.StartsWith("DKIF\0\0\x20\0"u8) ? 98 : 0;

    public override void ReadHeader()
    {
        IO.Skip(8);
        var st = NewStream();
        st.Par.CodecType = MediaType.Video;
        st.Par.CodecTag = IO.ReadU32LE();
        st.Par.CodecId = RiffTags.GetId(RiffTags.Video, st.Par.CodecTag);
        st.Par.Width = IO.ReadU16LE();
        st.Par.Height = IO.ReadU16LE();
        int den = (int)IO.ReadU32LE(), num = (int)IO.ReadU32LE();
        st.FrameCount = IO.ReadU32LE();
        Span<byte> unused = stackalloc byte[4];
        if (IO.ReadExact(unused) is < 4 and var n) throw new SharpFFException(n == 0 ? ErrorCode.EndOfFile : ErrorCode.InvalidData, "truncated IVF header");
        // the time base usually is 1/frame rate, then this is the duration
        st.Duration = st.FrameCount;
        st.NeedParsing = ParseMode.Headers;
        if (den == 0 || num == 0)
        {
            Log.Warn("Invalid time base, assuming 1/25");
            (num, den) = (1, 25);
        }
        if (num < 0 || den < 0) throw SharpFFException.InvalidData("invalid IVF time base");
        st.SetTimeBase(num, den);
    }

    public override bool ReadPacket(Packet pkt)
    {
        int size = (int)IO.ReadU32LE();
        long pts = (long)IO.ReadU64LE();
        if (size < 0 || IO.Eof) return false;
        long pos = IO.Position;
        if (!IO.ReadPacket(pkt, size) && size != 0) return false;
        pkt.StreamIndex = 0;
        pkt.Pts = pts;
        pkt.Position = pos - 12;
        return true;
    }
}

internal sealed class IvfMuxer : Muxer
{
    private static readonly Riff.CodecTag[] s_tags = [new(CodecId.Vp8, 0x30385056), new(CodecId.Vp9, 0x30395056), new(CodecId.Av1, 0x31305641)];
    internal override Riff.CodecTag[][] TagTables => [s_tags];
    public override bool TsNegative => false;

    private uint _frames;
    private Vp9Superframe? _superframe;

    public override void WriteHeader()
    {
        if (Streams.Count != 1) throw SharpFFException.InvalidArgument("ivf muxer supports only one video stream");
        var st = Streams[0];
        uint tag = st.Par.CodecId switch
        {
            CodecId.Vp8 => 0x30385056,
            CodecId.Vp9 => 0x30395056,
            CodecId.Av1 => 0x31305641,
            _ => throw SharpFFException.InvalidArgument("Currently only VP8, VP9 and AV1 are supported!"),
        };
        if (st.Par.CodecId == CodecId.Vp9) _superframe = new();
        IO.WriteTag("DKIF");
        IO.WriteU16LE(0);
        IO.WriteU16LE(32);
        IO.WriteU32LE(tag);
        IO.WriteU16LE((ushort)st.Par.Width);
        IO.WriteU16LE((ushort)st.Par.Height);
        IO.WriteU32LE((uint)st.TimeBase.Den);
        IO.WriteU32LE((uint)st.TimeBase.Num);
        IO.WriteU32LE(0xFFFFFFFF); // number of frames, overwritten at the end
        IO.WriteU32LE(0);
    }

    public override void WritePacket(Packet pkt)
    {
        ReadOnlySpan<byte> data = pkt.Data;
        if (_superframe is not null && !_superframe.Filter(ref data)) return;
        // av1_metadata=td=insert
        bool delimiter = Streams[0].Par.CodecId == CodecId.Av1 && !data.IsEmpty && (data[0] >> 3 & 15) != 2;
        IO.WriteU32LE((uint)data.Length + (delimiter ? 2u : 0));
        IO.WriteU64LE((ulong)pkt.Pts);
        if (delimiter) IO.Write([0x12, 0]);
        IO.Write(data);
        _frames++;
    }

    public override void WriteTrailer()
    {
        if (!IO.CanSeek) return;
        long end = IO.Position;
        IO.Seek(24);
        IO.WriteU32LE(_frames);
        IO.Seek(end);
    }
}
