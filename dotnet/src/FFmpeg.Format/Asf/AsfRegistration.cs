using FFmpeg.Codec;
using FFmpeg.Format.Asf;
namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterAsf()
    {
        FormatRegistry.Add(new DemuxerInfo("asf", "", AsfDemuxer.Probe, static () => new AsfDemuxer()));
        FormatRegistry.Add(new MuxerInfo("asf", "asf,wmv,wma", CodecId.Msmpeg4v3, CodecId.Wmav2, static () => new AsfMuxer(false)));
        FormatRegistry.Add(new MuxerInfo("asf_stream", "asf,wmv,wma", CodecId.Msmpeg4v3, CodecId.Wmav2, static () => new AsfMuxer(true)));
    }
}
