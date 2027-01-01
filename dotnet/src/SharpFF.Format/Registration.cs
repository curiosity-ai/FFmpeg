namespace SharpFF.Format;

/// <summary>Same scheme as SharpFF.Codec.Registration: each family implements its partial method in its own file.</summary>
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
        RegisterMpegMuxers(); // before the elementary streams: the first format with an extension is the one that is guessed
        RegisterRawVideoEs();
        RegisterH264();
        RegisterImages();
        RegisterOgg();
        RegisterFlv();
        RegisterAc3();
        RegisterIvf();
        RegisterHevc();
        RegisterSubtitles();
        RegisterAsf();
        RegisterMxf();
        RegisterNut();
        RegisterReal();
        RegisterSegmenting();
        RegisterGameFormats();
        RegisterMiscAudio();
        RegisterMiscVideo();
        RegisterSmallFormats();
        RegisterMoreVideo();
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
    static partial void RegisterAsf();
    static partial void RegisterMxf();
    static partial void RegisterNut();
    static partial void RegisterReal();
    static partial void RegisterMpegMuxers();
    static partial void RegisterSegmenting();
    static partial void RegisterGameFormats();
    static partial void RegisterMiscAudio();
    static partial void RegisterMiscVideo();
    static partial void RegisterSmallFormats();
    static partial void RegisterMoreVideo();
    static partial void RegisterMisc();
}
