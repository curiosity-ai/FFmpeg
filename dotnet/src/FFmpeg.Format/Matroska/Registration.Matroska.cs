using FFmpeg.Format.Matroska;

namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterMatroska()
    {
        FormatRegistry.Add(new DemuxerInfo("matroska,webm", "mkv,mk3d,mka,mks,webm", MatroskaDemuxer.Probe, static () => new MatroskaDemuxer()));
    }
}
