// Registration of the MPEG system stream formats (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format.Mpeg;

namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterMpegPsTs()
    {
        FormatRegistry.Add(new DemuxerInfo("mpeg", "", MpegPsDemuxer.Probe, static () => new MpegPsDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("mpegts", "", MpegTsDemuxer.Probe, static () => new MpegTsDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("mpegtsraw", "", null, static () => new MpegTsDemuxer(true)));
        FormatRegistry.Add(new MuxerInfo("mpegts", "ts,m2t,m2ts,mts", CodecId.Mpeg2video, CodecId.Mp2, static () => new MpegTsMuxer()));
    }
}
