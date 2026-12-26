// Port of libavformat/mkvtimestamp_v2.c (LGPL-2.1-or-later).
using System.Buffers.Text;
using SharpFF.Codec;

namespace SharpFF.Format.Segmenting;

internal sealed class MkvTimestampMuxer : Muxer
{
    public override bool TsNegative => false;

    public override void WriteHeader()
    {
        IO.WriteUtf8("# timecode format v2\n");
        Streams[0].SetTimeBase(1, 1000);
    }

    public override void WritePacket(Packet pkt)
    {
        Span<byte> b = stackalloc byte[24];
        Utf8Formatter.TryFormat(pkt.Dts, b, out int n);
        b[n++] = (byte)'\n';
        IO.Write(b[..n]);
    }
}
