// Port of libavformat/m4vdec.c, h263dec.c, dnxhddec.c and the m4v, h263 and dnxhd parts of rawenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Dnxhd;
using SharpFF.Format.Mpeg;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>Raw MPEG-4 part 2 and H.263 elementary streams.</summary>
internal static class RawMpeg4
{
    /// <summary>mpeg4video_probe.</summary>
    private static int ProbeM4v(ReadOnlySpan<byte> buf)
    {
        uint code = uint.MaxValue;
        int vo = 0, vol = 0, vop = 0, viso = 0, res = 0, resMain = 0;
        foreach (byte b in buf)
        {
            code = (code << 8) + b;
            if ((code & 0xfffffe00) != 0 || code < 2) continue;
            if (code == 0x1B6) vop++;
            else if (code == 0x1B5) viso++;
            else if (code is >= 0x100 and < 0x120) vo++;
            else if (code is >= 0x120 and < 0x130) vol++;
            else if (code is 0x1B7 or 0x1B8) resMain++;
            else if (code is not (> 0x1AF and < 0x1B7) and not (> 0x1B9 and < 0x1C4)) res++;
        }
        if (resMain != 0 && 2 * resMain < vop) res += resMain;
        if (vop < viso || vop < vol || vo < vol || vol <= 0) return 0;
        if (res == 0) return vop + vo > 4 ? 50 : 25;
        return vop + vo > 4 ? 5 : 0;
    }

    /// <summary>h263_probe.</summary>
    private static int ProbeH263(ReadOnlySpan<byte> buf)
    {
        ulong code = ulong.MaxValue;
        int valid = 0, invalid = 0, change = 0, lastFormat = -1, lastGn = 0, lastTr = -1;
        foreach (byte b in buf)
        {
            code = (code << 8) + b;
            if ((code & 0xfffffc000000) == 0x80000000)
            {
                int tr = (int)(code >> 18) & 0xFF, format = (int)(code >> 10) & 7;
                if (format != lastFormat && lastFormat is > 0 and < 6 && format < 6) change++;
                if (tr == lastTr || format != 7 && (code & 1 << 9) == 0 && (code & 1 << 5) != 0)
                {
                    invalid++;
                    continue;
                }
                if ((code & 0x30000) == 0x20000 && format != 0)
                {
                    valid++;
                    lastGn = 0;
                }
                else invalid++;
                (lastFormat, lastTr) = (format, tr);
            }
            else if ((code & 0xffff80000000) == 0x80000000)
            {
                int gn = (int)(code >> 26) & 0x1F;
                if (gn < lastGn) invalid++;
                else lastGn = gn;
            }
        }
        return valid > 2 * invalid + 2 * change + 3 ? 50 : valid > 2 * invalid ? 25 : 0;
    }

    /// <summary>dnxhd_probe.</summary>
    private static int ProbeDnxhd(ReadOnlySpan<byte> d)
    {
        if (d.Length < 0x2c || !DnxhdTables.IsPrefix(DnxhdTables.Prefix(d))) return 0;
        if (BinaryPrimitives.ReadUInt16BigEndian(d[0x18..]) == 0 || BinaryPrimitives.ReadUInt16BigEndian(d[0x1a..]) == 0) return 0;
        return BinaryPrimitives.ReadUInt32BigEndian(d[0x28..]) is (>= 1235 and <= 1260) or (>= 1270 and <= 1274) ? 100 : 0;
    }

    public static void Register()
    {
        FormatRegistry.Add(new DemuxerInfo("dnxhd", "", ProbeDnxhd, static () => new RawEsDemuxer(MediaType.Video, CodecId.Dnxhd)));
        FormatRegistry.Add(new MuxerInfo("dnxhd", "dnxhd,dnxhr", CodecId.Dnxhd, CodecId.None, static () => new RawVideoEsMuxer()));
        FormatRegistry.Add(new DemuxerInfo("m4v", "m4v", ProbeM4v, static () => new RawEsDemuxer(MediaType.Video, CodecId.Mpeg4, more: DemuxerFlags.TsDiscont)));
        FormatRegistry.Add(new DemuxerInfo("h263", "", ProbeH263, static () => new RawEsDemuxer(MediaType.Video, CodecId.H263)));
        FormatRegistry.Add(new MuxerInfo("m4v", "m4v", CodecId.Mpeg4, CodecId.None, static () => new RawVideoEsMuxer()));
        FormatRegistry.Add(new MuxerInfo("h263", "h263", CodecId.H263, CodecId.None, static () => new RawVideoEsMuxer()));
    }
}

internal static partial class Registration
{
    static partial void RegisterIvf()
    {
        RawMpeg4.Register();
        FormatRegistry.Add(new DemuxerInfo("ivf", "", Ivf.IvfDemuxer.Probe, static () => new Ivf.IvfDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("dv", "dv,dif", Dv.DvDemuxer.Probe, static () => new Dv.DvDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("lmlm4", "", Ivf.Lmlm4Demuxer.Probe, static () => new Ivf.Lmlm4Demuxer()));
        FormatRegistry.Add(new MuxerInfo("ivf", "ivf", CodecId.Vp8, CodecId.None, static () => new Ivf.IvfMuxer()));
    }
}
