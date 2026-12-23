using FFmpeg.Format.Aac;

namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterAac() =>
        FormatRegistry.Add(new DemuxerInfo("aac", "aac", AdtsDemuxer.Probe, static () => new AdtsDemuxer()));
}
