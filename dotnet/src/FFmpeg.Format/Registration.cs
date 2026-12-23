namespace FFmpeg.Format;

/// <summary>Same scheme as FFmpeg.Codec.Registration: each family implements its partial method in its own file.</summary>
internal static partial class Registration
{
    internal static void RegisterAll()
    {
        RegisterCore();
        RegisterWav();
        RegisterLosslessAudio();
        RegisterMpegAudio();
        RegisterAac();
        RegisterMov();
        RegisterMatroska();
        RegisterAvi();
        RegisterMpegPsTs();
        RegisterRawVideoEs();
        RegisterH264();
        RegisterImages();
        RegisterOgg();
        RegisterFlv();
        RegisterAc3();
        RegisterIvf();
        RegisterHevc();
        RegisterSubtitles();
        RegisterMisc();
    }

    static partial void RegisterCore();
    static partial void RegisterWav();
    static partial void RegisterLosslessAudio();
    static partial void RegisterMpegAudio();
    static partial void RegisterAac();
    static partial void RegisterMov();
    static partial void RegisterMatroska();
    static partial void RegisterAvi();
    static partial void RegisterMpegPsTs();
    static partial void RegisterRawVideoEs();
    static partial void RegisterH264();
    static partial void RegisterImages();
    static partial void RegisterOgg();
    static partial void RegisterFlv();
    static partial void RegisterAc3();
    static partial void RegisterIvf();
    static partial void RegisterHevc();
    static partial void RegisterSubtitles();
    static partial void RegisterMisc();
}
