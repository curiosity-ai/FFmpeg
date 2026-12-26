// Port of libavformat/mlpdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Mlp;

namespace SharpFF.Format.MiscAudio;

internal sealed class MlpDemuxer(CodecId id) : RawAudioDemuxer(id)
{
    public static int Probe(ReadOnlySpan<byte> d, uint sync)
    {
        int last = 0, valid = 0, size = 0, sub = 0;
        for (int i = 0; i + 8 <= d.Length; i++)
        {
            if (BinaryPrimitives.ReadUInt32BigEndian(d[(i + 4)..]) == sync)
            {
                if (last + size == i) valid += 1 + sub / 8;
                (sub, last) = (0, i);
                size = (BinaryPrimitives.ReadUInt16BigEndian(d[i..]) & 0xfff) * 2;
            }
            else if (i - last == size)
            {
                sub++;
                size += (BinaryPrimitives.ReadUInt16BigEndian(d[i..]) & 0xfff) * 2;
            }
        }
        return valid >= 100 ? 100 : 0;
    }

    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex | DemuxerFlags.NoTimestamps;

    public override void ReadHeader()
    {
        base.ReadHeader();
        var d = IO.Peek(10);
        if (d.Length < 10) return;
        int rate = d[7] switch { 0xba => MlpCommon.SampleRate(d[8] >> 4), 0xbb => MlpCommon.SampleRate(d[9] >> 4), _ => 0 };
        if (rate != 0) Streams[0].SetTimeBase(1, rate);
    }
}
