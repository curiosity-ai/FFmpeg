using SharpFF.Codec;
using SharpFF.Format.Real;
namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterReal()
    {
        FormatRegistry.Add(new DemuxerInfo("rm", "", RmDemuxer.Probe, static () => new RmDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("ivr", "ivr", IvrDemuxer.Probe, static () => new IvrDemuxer()));
        FormatRegistry.Add(new MuxerInfo("rm", "rm,ra", CodecId.Rv10, CodecId.Ac3, static () => new RmMuxer()));
    }
}
