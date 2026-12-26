using SharpFF.Codec;
using SharpFF.Format.Avi;
namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterAvi()
    {
        FormatRegistry.Add(new DemuxerInfo("avi", "avi", AviDemuxer.Probe, static () => new AviDemuxer()));
        FormatRegistry.Add(new MuxerInfo("avi", "avi", CodecId.Mpeg4, CodecId.Ac3, static () => new AviMuxer()));
    }
}
