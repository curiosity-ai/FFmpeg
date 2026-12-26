// Port of libavformat/vc1dec.c, vc1test.c and vc1testenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.MoreVideo;

internal static class Vc1Probe
{
    /// <summary>vc1_probe.</summary>
    public static int Probe(ReadOnlySpan<byte> b)
    {
        int seq = 0, entry = 0, invalid = 0, frame = 0;
        for (int i = 0; i < b.Length; i++)
        {
            int skip = b[i..].IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
            if (skip < 0) break;
            i += skip;
            if ((At(b, i + 3) & 0xe0) != 0) continue;
            int type = At(b, i + 3);
            i += 4;
            switch (type)
            {
                case 0x0F:
                    int v = At(b, i);
                    if (v >> 6 != 3 || (v >> 3 & 7) >= 5 || (v >> 1 & 3) != 1)
                    {
                        seq = 0;
                        invalid++;
                        continue;
                    }
                    seq++;
                    i += 6;
                    break;
                case 0x0E:
                    if (seq == 0)
                    {
                        invalid++;
                        continue;
                    }
                    entry++;
                    i += 2;
                    break;
                case 0x0D or 0x0C or 0x0B:
                    if (seq != 0 && entry != 0) frame++;
                    break;
            }
        }
        return frame > 1 && frame >> 1 > invalid ? 26 : frame >= 1 ? 12 : 0;

        static int At(ReadOnlySpan<byte> b, int i) => i < b.Length ? b[i] : 0;
    }
}

/// <summary>vc1test: the .rcv files of the reference decoder.</summary>
internal sealed class Vc1TestDemuxer : Demuxer
{
    private bool _milliseconds;
    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    public static int Probe(ReadOnlySpan<byte> d)
    {
        if (d.Length < 24) return 0;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(d[4..]);
        return d[3] == 0xC5 && size >= 4 && size <= d.Length - 20 && BinaryPrimitives.ReadUInt32LittleEndian(d[((int)size + 16)..]) == 0xC ? 50 : 0;
    }

    public override void ReadHeader()
    {
        uint frames = IO.ReadU32LE(), size = IO.ReadU32LE();
        if (frames >> 24 != 0xC5 || size < 4) throw SharpFFException.InvalidData("invalid RCV header");
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId) = (MediaType.Video, CodecId.Wmv3);
        var x = new byte[4];
        if (IO.ReadExact(x) < 4) throw SharpFFException.InvalidData("truncated RCV header");
        st.Par.ExtraData = x;
        IO.Skip(size - 4);
        st.Par.Height = (int)IO.ReadU32LE();
        st.Par.Width = (int)IO.ReadU32LE();
        if (IO.ReadU32LE() != 0xC) throw SharpFFException.InvalidData("invalid RCV header");
        IO.Skip(8);
        uint fps = IO.ReadU32LE();
        if (fps == uint.MaxValue)
        {
            _milliseconds = true;
            st.SetTimeBase(1, 1000, 32);
            return;
        }
        if (fps == 0)
        {
            Log.Error("Zero FPS specified, defaulting to 1 FPS");
            fps = 1;
        }
        st.SetTimeBase(1, (int)fps, 24);
        _milliseconds = fps == 1000;
        st.Duration = frames & 0xffffff;
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (IO.Eof) return false;
        long pos = IO.Position;
        uint size = IO.ReadU32LE(), pts = IO.ReadU32LE();
        if (IO.Eof) return false;
        if ((size & 0xffffff) == 0) pkt.Alloc(0);
        else if (!IO.ReadPacket(pkt, (int)(size & 0xffffff))) return false;
        pkt.StreamIndex = 0;
        if (_milliseconds) pkt.Pts = pts;
        if (size >> 31 != 0) pkt.Flags |= PacketFlags.Key;
        pkt.Position = pos;
        return true;
    }
}

internal sealed class Vc1TestMuxer : Muxer
{
    public override bool TsNegative => false;

    private int _frames;

    public override void WriteHeader()
    {
        if (Streams.Count != 1) throw SharpFFException.InvalidArgument("vc1test muxer supports only one video stream");
        var st = Streams[0];
        IO.WriteU32LE(0xC5000000); // the number of frames will be here
        IO.WriteU32LE(4);
        Span<byte> x = stackalloc byte[4];
        x.Clear();
        st.Par.ExtraData.AsSpan(0, Math.Min(4, st.Par.ExtraData.Length)).CopyTo(x);
        IO.Write(x);
        IO.WriteU32LE((uint)st.Par.Height);
        IO.WriteU32LE((uint)st.Par.Width);
        IO.WriteU32LE(0xC);
        IO.WriteU32LE(0x80000000); // hrd_buffer, level|cbr|res1
        IO.WriteU32LE(0); // hrd_rate
        IO.WriteU32LE(st.AvgFrameRate.Den != 0 && st.AvgFrameRate.Num == 1 ? (uint)st.AvgFrameRate.Den : uint.MaxValue);
        st.TimeBase = new(1, 1000);
    }

    public override void WritePacket(Packet pkt)
    {
        if (pkt.Size == 0) return;
        IO.WriteU32LE((uint)pkt.Size | ((pkt.Flags & PacketFlags.Key) != 0 ? 0x80000000 : 0));
        IO.WriteU32LE((uint)pkt.Pts);
        IO.Write(pkt.Data);
        _frames++;
    }

    public override void WriteTrailer()
    {
        if (!IO.CanSeek) return;
        long end = IO.Position;
        IO.Seek(0);
        IO.Write([(byte)_frames, (byte)(_frames >> 8), (byte)(_frames >> 16)]);
        IO.Seek(end);
    }
}
