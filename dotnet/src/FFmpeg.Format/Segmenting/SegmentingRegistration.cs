using FFmpeg.Codec;
using FFmpeg.Format.Segmenting;
namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterSegmenting()
    {
        FormatRegistry.Add(new DemuxerInfo("ffmetadata", "", FFMetadataDemuxer.Probe, static () => new FFMetadataDemuxer()));
        FormatRegistry.Add(new MuxerInfo("ffmetadata", "ffmeta", CodecId.None, CodecId.None, static () => new FFMetadataMuxer(), NoStreams: true));
    }
}
