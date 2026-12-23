// Registration of the MPEG system stream formats (LGPL-2.1-or-later).
using FFmpeg.Format.Mpeg;

namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterMpegPsTs()
    {
        FormatRegistry.Add(new DemuxerInfo("mpeg", "", MpegPsDemuxer.Probe, static () => new MpegPsDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("mpegts", "", MpegTsDemuxer.Probe, static () => new MpegTsDemuxer()));
    }
}
