using FFmpeg.Codec;
using FFmpeg.Format.LosslessAudio;
namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterLosslessAudio()
    {
        FormatRegistry.Add(new DemuxerInfo("flac", "flac", FlacDemuxer.Probe, static () => new FlacDemuxer()));
        FormatRegistry.Add(new MuxerInfo("flac", "flac", CodecId.Png, CodecId.Flac, static () => new FlacMuxer()));
    }
}
