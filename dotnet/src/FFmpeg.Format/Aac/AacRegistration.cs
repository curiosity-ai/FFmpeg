using FFmpeg.Codec;
using FFmpeg.Format.Aac;

namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterAac()
    {
        FormatRegistry.Add(new DemuxerInfo("aac", "aac", AdtsDemuxer.Probe, static () => new AdtsDemuxer()));
        FormatRegistry.Add(new MuxerInfo("adts", "aac,adts", CodecId.None, CodecId.Aac, static () => new AdtsMuxer()));
    }
}
