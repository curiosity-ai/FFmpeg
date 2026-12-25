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
        RegisterAptx();
        RegisterDirac();
        RegisterLosslessAudio();
        RegisterAac();
        RegisterMpegAudio();
        RegisterMpegVideo();
        RegisterH264();
        RegisterOpenH264();
        RegisterKvazaar();
        RegisterImages();
        RegisterLosslessVideo();
        RegisterSubtitles();
        RegisterAc3();
        RegisterVorbis();
        RegisterOpus();
        RegisterHevc();
        RegisterVpx();
        RegisterLibVpx();
        RegisterProRes();
        RegisterMpeg4();
        RegisterVc1();
        RegisterReal();
        RegisterVp56();
        RegisterLegacyVideo();
        RegisterVvc();
        RegisterJpeg2000();
        RegisterMpegEncoders();
        RegisterDesktopVideo();
        RegisterGameVideo();
        RegisterGames();
        RegisterProVideo();
        RegisterMoreImages();
        RegisterGameAudio();
        RegisterWma();
        RegisterDca();
        RegisterMlp();
        RegisterAtrac();
        RegisterSpeech();
        RegisterMiscAudio();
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
        ParseSubtitles();
        ParseVc1();
        ParseReal();
        ParseLegacyVideo();
        ParseVvc();
        ParseProVideo();
        ParseDca();
        ParseMlp();
        ParseSpeech();
        ParseMiscAudio();
        ParseMisc();
        ParseSmallFormats();
    }

    static partial void RegisterRaw();
    static partial void RegisterPcm();
    static partial void RegisterAptx();
    static partial void RegisterDirac();
    static partial void RegisterLosslessAudio();
    static partial void RegisterAac();
    static partial void RegisterMpegAudio();
    static partial void RegisterMpegVideo();
    static partial void RegisterH264();
    static partial void RegisterOpenH264();
    static partial void RegisterKvazaar();
    static partial void RegisterImages();
    static partial void RegisterLosslessVideo();
    static partial void RegisterSubtitles();
    static partial void RegisterAc3();
    static partial void RegisterVorbis();
    static partial void RegisterOpus();
    static partial void RegisterHevc();
    static partial void RegisterVpx();
    static partial void RegisterLibVpx();
    static partial void RegisterProRes();
    static partial void RegisterMpeg4();
    static partial void RegisterVc1();
    static partial void RegisterReal();
    static partial void RegisterVp56();
    static partial void RegisterLegacyVideo();
    static partial void RegisterVvc();
    static partial void RegisterJpeg2000();
    static partial void RegisterMpegEncoders();
    static partial void RegisterDesktopVideo();
    static partial void RegisterGameVideo();
    static partial void RegisterGames();
    static partial void RegisterProVideo();
    static partial void RegisterMoreImages();
    static partial void RegisterGameAudio();
    static partial void RegisterWma();
    static partial void RegisterDca();
    static partial void RegisterMlp();
    static partial void RegisterAtrac();
    static partial void RegisterSpeech();
    static partial void RegisterMiscAudio();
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
    static partial void ParseSubtitles();
    static partial void ParseVc1();
    static partial void ParseReal();
    static partial void ParseLegacyVideo();
    static partial void ParseVvc();
    static partial void ParseProVideo();
    static partial void ParseDca();
    static partial void ParseMlp();
    static partial void ParseSpeech();
    static partial void ParseMiscAudio();
    static partial void ParseMisc();
    static partial void ParseSmallFormats();
}
