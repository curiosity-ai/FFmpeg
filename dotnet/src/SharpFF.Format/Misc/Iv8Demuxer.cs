// Port of libavformat/iv8.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Misc;

/// <summary>IndigoVision 8000 video.</summary>
internal sealed class Iv8Demuxer : Demuxer
{
    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    public static int Probe(ReadOnlySpan<byte> b) => b.StartsWith((ReadOnlySpan<byte>)[1, 1, 3, 0xB8, 0x80, 0x60]) ? 98 : 0;

    public override void ReadHeader()
    {
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId) = (MediaType.Video, CodecId.Mpeg4);
        st.NeedParsing = ParseMode.Full;
        st.SetTimeBase(1, 90000, 64);
    }

    private byte[] _frame = new byte[1 << 16];

    public override bool ReadPacket(Packet packet)
    {
        int used = 0, framePts = 0;
        long framePos = -1;
        bool complete = false, truncated = false;
        while (!complete && !truncated)
        {
            long pos = IO.Position;
            int type = IO.ReadU16BE(), size = IO.ReadU16BE() - 12, flags = IO.ReadU16BE();
            IO.ReadU16BE(); // packet number
            int pts = (int)IO.ReadU32BE();
            IO.ReadU32BE();
            if (size < 1) return false;
            if (type == 258)
            {
                IO.Skip(size);
                continue;
            }
            if (framePos < 0) (framePos, framePts) = (pos, pts);
            if (_frame.Length - used < size) Array.Resize(ref _frame, _frame.Length * 2);
            int n = IO.ReadExact(_frame.AsSpan(used, size));
            if (n == 0) return false;
            used += n;
            truncated = n < size;
            complete = (flags & 0x80) != 0;
        }
        packet.CopyFrom(_frame.AsSpan(0, used));
        if (truncated)
        {
            Log.Error("Truncated packet!");
            packet.Flags |= PacketFlags.Corrupt;
        }
        (packet.StreamIndex, packet.Pts, packet.Position) = (0, framePts, framePos);
        return true;
    }
}
