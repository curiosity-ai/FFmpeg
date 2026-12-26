using SharpFF.Codec;
using SharpFF.Format.Mxf;
namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterMxf()
    {
        FormatRegistry.Add(new DemuxerInfo("mxf", "", MxfDemuxer.Probe, static () => new MxfDemuxer()));
        MxfMuxer.Register();
        FormatRegistry.Add(new DemuxerInfo("gxf", "", GxfDemuxer.Probe, static () => new GxfDemuxer()));
        FormatRegistry.Add(new MuxerInfo("gxf", "gxf", CodecId.Mpeg2video, CodecId.Pcm_s16le, static () => new GxfMuxer()));
    }
}
