using SharpFF.Codec;
using SharpFF.Format.Aac;

namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterAac()
    {
        FormatRegistry.Add(new DemuxerInfo("aac", "aac", AdtsDemuxer.Probe, static () => new AdtsDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("loas", "", LoasDemuxer.Probe, static () => new LoasDemuxer()));
        FormatRegistry.Add(new MuxerInfo("latm", "latm,loas", CodecId.None, CodecId.Aac, static () => new LatmMuxer()));
        FormatRegistry.Add(new MuxerInfo("adts", "aac,adts", CodecId.None, CodecId.Aac, static () => new AdtsMuxer()));
    }
}
