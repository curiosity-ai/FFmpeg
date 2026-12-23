using FFmpeg.Format.MpegAudio;

namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterMpegAudio() =>
        FormatRegistry.Add(new DemuxerInfo("mp3", "mp2,mp3,m2a,mpa", Mp3Demuxer.Probe, static () => new Mp3Demuxer()));
}
