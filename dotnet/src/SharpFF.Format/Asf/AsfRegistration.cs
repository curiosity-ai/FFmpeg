using SharpFF.Codec;
using SharpFF.Format.Asf;
namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterAsf()
    {
        FormatRegistry.Add(new DemuxerInfo("asf", "", AsfDemuxer.Probe, static () => new AsfDemuxer()));
        FormatRegistry.Add(new MuxerInfo("asf", "asf,wmv,wma", CodecId.Msmpeg4v3, CodecId.Wmav2, static () => new AsfMuxer(false)));
        FormatRegistry.Add(new MuxerInfo("asf_stream", "asf,wmv,wma", CodecId.Msmpeg4v3, CodecId.Wmav2, static () => new AsfMuxer(true)));
        FormatRegistry.Add(new DemuxerInfo("wtv", "", WtvDemuxer.Probe, static () => new WtvDemuxer()));
        FormatRegistry.Add(new MuxerInfo("wtv", "wtv", CodecId.Mpeg2video, CodecId.Ac3, static () => new WtvMuxer()));
    }
}
