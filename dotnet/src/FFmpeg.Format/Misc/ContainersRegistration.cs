using FFmpeg.Codec;
using FFmpeg.Format.Misc;
namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterMiscVideo()
    {
        FormatRegistry.Add(new DemuxerInfo("lxf", "", LxfDemuxer.Probe, static () => new LxfDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("nsv", "", null, static () => new NsvDemuxer(), ProbeFile: NsvDemuxer.Probe));
    }
}
