using FFmpeg.Codec;
using FFmpeg.Format.Nut;
namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterNut()
    {
        FormatRegistry.Add(new DemuxerInfo("nut", "nut", NutDemuxer.Probe, static () => new NutDemuxer()));
        FormatRegistry.Add(new MuxerInfo("nut", "nut", CodecId.Mpeg4, CodecId.Mp2, static () => new NutMuxer()));
    }
}
