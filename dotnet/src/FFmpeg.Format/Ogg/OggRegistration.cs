namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterOgg()
    {
        FormatRegistry.Add(new DemuxerInfo("ogg", "ogg", Ogg.OggDemuxer.Probe, static () => new Ogg.OggDemuxer()));
    }
}
