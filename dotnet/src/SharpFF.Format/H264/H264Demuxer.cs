// Port of libavformat/h264dec.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format;

internal static class H264Probe
{
    /// <summary>What nal_ref_idc must be for each NAL type: 1 zero, -1 non-zero, 0 anything, 2 reserved type.</summary>
    private static ReadOnlySpan<sbyte> RefZero =>
    [
        2, 0, 0, 0, 0, -1, 1, -1, -1, 1, 1, 1, 1, -1, 2, 2,
        2, 2, 2, 0, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
    ];

    /// <summary>get_ue_golomb_long, reading zeros past the end; position in bits.</summary>
    private static uint Ue(ReadOnlySpan<byte> b, ref int pos)
    {
        int zeros = 0;
        while (zeros < 32 && Bit(b, pos + zeros) == 0) zeros++;
        if (zeros == 32) { pos += 32; return uint.MaxValue; }
        pos += zeros;
        ulong v = 0;
        for (int i = 0; i <= zeros; i++) v = v << 1 | (uint)Bit(b, pos++);
        return (uint)(v - 1);
    }

    private static int Bit(ReadOnlySpan<byte> b, int pos) => pos >> 3 < b.Length ? b[pos >> 3] >> (7 - (pos & 7)) & 1 : 0;

    public static int Probe(ReadOnlySpan<byte> buf)
    {
        int sps = 0, pps = 0, idr = 0, res = 0, sli = 0;
        Span<bool> ppsIds = stackalloc bool[257], spsIds = stackalloc bool[33];
        ppsIds.Clear();
        spsIds.Clear();
        for (int i = 3; i + 2 < buf.Length; i++)
        {
            int z = buf[(i - 3)..^3].IndexOf("\0\0\x01"u8);
            if (z < 0) break;
            i += z;
            if (i + 2 >= buf.Length) break;
            int c = buf[i], refIdc = c >> 5 & 3, type = c & 31, rz = RefZero[type];
            if ((c & 0x80) != 0 || (rz == 1 && refIdc != 0) || (rz == -1 && refIdc == 0)) return 0;
            if (rz == 2 && !(c == 0 && buf[i + 1] == 0 && buf[i + 2] == 0)) res++;
            var b = buf[(i + 1)..];
            int pos = 0;
            uint id, sid;
            switch (type)
            {
                case 1 or 5:
                    Ue(b, ref pos);
                    if (Ue(b, ref pos) > 9) return 0;
                    if ((id = Ue(b, ref pos)) > 256) return 0;
                    if (!ppsIds[(int)id]) break;
                    if (type == 1) sli++;
                    else idr++;
                    break;
                case 7:
                    if (b.Length < 2 || (b[1] & 3) != 0) return 0;
                    pos = 24;
                    if ((id = Ue(b, ref pos)) > 32) return 0;
                    spsIds[(int)id] = true;
                    sps++;
                    break;
                case 8:
                    if ((id = Ue(b, ref pos)) > 256) return 0;
                    if ((sid = Ue(b, ref pos)) > 32) return 0;
                    if (!spsIds[(int)sid]) break;
                    ppsIds[(int)id] = true;
                    pps++;
                    break;
            }
        }
        return sps > 0 && pps > 0 && (idr > 0 || sli > 3) && res < sps + pps + idr ? 51 : 0;
    }
}

internal static partial class Registration
{
    static partial void RegisterH264() =>
        FormatRegistry.Add(new DemuxerInfo("h264", "h26l,h264,264,avc", H264Probe.Probe, static () => new RawEsDemuxer(MediaType.Video, CodecId.H264)));
}
