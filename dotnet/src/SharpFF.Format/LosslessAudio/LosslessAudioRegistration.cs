using SharpFF.Codec;
using SharpFF.Format.LosslessAudio;
namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterLosslessAudio()
    {
        FormatRegistry.Add(new DemuxerInfo("flac", "flac", FlacDemuxer.Probe, static () => new FlacDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("wv", "wv", WavPackDemuxer.Probe, static () => new WavPackDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("tta", "tta", TtaDemuxer.Probe, static () => new TtaDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("ape", "ape,apl,mac", ApeDemuxer.Probe, static () => new ApeDemuxer()));
        FormatRegistry.Add(new MuxerInfo("flac", "flac", CodecId.Png, CodecId.Flac, static () => new FlacMuxer()));
    }
}
