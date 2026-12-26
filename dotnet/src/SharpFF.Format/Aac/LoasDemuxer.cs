// Port of libavformat/loasdec.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Aac;

/// <summary>LOAS AudioSyncStream ("loas").</summary>
internal sealed class LoasDemuxer() : RawEsDemuxer(MediaType.Audio, CodecId.Aac_latm)
{
    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    public static int Probe(ReadOnlySpan<byte> d)
    {
        int end = d.Length - 3, maxFrames = 0, firstFrames = 0, at2;
        for (int at = 0; at < end; at = at2 + 1)
        {
            // Only the first byte of a header can start a run of frames.
            int skip = d[at..end].IndexOf((byte)0x56), frames = 0;
            if (skip < 0) break;
            at += skip;
            for (at2 = at; at2 < end; frames++)
            {
                int header = d[at2] << 16 | d[at2 + 1] << 8 | d[at2 + 2], size = (header & 0x1fff) + 3;
                if (header >> 13 != 0x2b7 || size < 7) break;
                at2 += Math.Min(size, end - at2);
            }
            maxFrames = Math.Max(maxFrames, frames);
            if (at == 0) firstFrames = frames;
        }
        return firstFrames >= 3 ? 51 : maxFrames > 100 ? 50 : maxFrames >= 3 ? 25 : 0;
    }

    public override void ReadHeader()
    {
        base.ReadHeader();
        Streams[0].StartTime = FFConst.NoPts;
        Streams[0].SetTimeBase(1, 28224000); // LCM of all possible AAC sample rates
    }
}
