namespace FFmpeg.Codec;

/// <summary>
/// Every codec family implements its own partial method (in its own file, next to its code) and calls CodecRegistry.Add there.
/// Unimplemented partial methods compile to nothing.
/// </summary>
internal static partial class Registration
{
    internal static void RegisterAll()
    {
        RegisterRaw();
        RegisterPcm();
        RegisterLosslessAudio();
        RegisterAac();
        RegisterMpegAudio();
        RegisterMpegVideo();
        RegisterH264();
        RegisterImages();
        RegisterLosslessVideo();
        RegisterSubtitles();
        RegisterAc3();
        RegisterVorbis();
        RegisterOpus();
        RegisterHevc();
        RegisterVpx();
        RegisterProRes();
        RegisterMpeg4();
        RegisterMiscVideo();
    }

    internal static void RegisterParsers()
    {
        ParseLosslessAudio();
        ParseAac();
        ParseMpegAudio();
        ParseMpegVideo();
        ParseH264();
        ParseImages();
        ParseAc3();
        ParseVorbis();
        ParseOpus();
        ParseHevc();
        ParseVpx();
        ParseMpeg4();
        ParseMisc();
    }

    static partial void RegisterRaw();
    static partial void RegisterPcm();
    static partial void RegisterLosslessAudio();
    static partial void RegisterAac();
    static partial void RegisterMpegAudio();
    static partial void RegisterMpegVideo();
    static partial void RegisterH264();
    static partial void RegisterImages();
    static partial void RegisterLosslessVideo();
    static partial void RegisterSubtitles();
    static partial void RegisterAc3();
    static partial void RegisterVorbis();
    static partial void RegisterOpus();
    static partial void RegisterHevc();
    static partial void RegisterVpx();
    static partial void RegisterProRes();
    static partial void RegisterMpeg4();
    static partial void RegisterMiscVideo();
    static partial void ParseLosslessAudio();
    static partial void ParseAac();
    static partial void ParseMpegAudio();
    static partial void ParseMpegVideo();
    static partial void ParseH264();
    static partial void ParseImages();
    static partial void ParseAc3();
    static partial void ParseVorbis();
    static partial void ParseOpus();
    static partial void ParseHevc();
    static partial void ParseVpx();
    static partial void ParseMpeg4();
    static partial void ParseMisc();
}
