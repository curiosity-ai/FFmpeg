using FFmpeg.Codec;
using FFmpeg.Format.Flv;

namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterFlv()
    {
        FormatRegistry.Add(new DemuxerInfo("flv", "flv", FlvDemuxer.Probe, static () => new FlvDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("live_flv", "flv", FlvDemuxer.ProbeLive, static () => new FlvDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("kux", "kux", FlvDemuxer.ProbeKux, static () => new FlvDemuxer()));
        FormatRegistry.Add(new MuxerInfo("flv", "flv", CodecId.Flv1, CodecId.Adpcm_swf, static () => new FlvMuxer()));
    }
}
