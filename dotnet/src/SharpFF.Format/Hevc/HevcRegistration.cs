// Port of libavformat/hevcdec.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterHevc() =>
        FormatRegistry.Add(new DemuxerInfo("hevc", "hevc,h265,265", HevcProbe.Probe, static () => new RawEsDemuxer(MediaType.Video, CodecId.Hevc)));
}

internal static class HevcProbe
{
    /// <summary>hevc_probe: needs all three parameter sets and a random access picture.</summary>
    public static int Probe(ReadOnlySpan<byte> buf)
    {
        int vps = 0, sps = 0, pps = 0, irap = 0;
        uint code = uint.MaxValue;
        for (int i = 0; i < buf.Length - 1; i++)
        {
            code = code << 8 | buf[i];
            if ((code & 0xffffff00) != 0x100) continue;
            byte next = buf[i + 1];
            if ((code & 0x81) != 0 || (next & 0xf8) != 0) return 0;
            switch ((code & 0x7E) >> 1)
            {
                case 32: vps++; break;
                case 33: sps++; break;
                case 34: pps++; break;
                case >= 16 and <= 21: irap++; break;
            }
        }
        return vps > 0 && sps > 0 && pps > 0 && irap > 0 ? 51 : 0;
    }
}
