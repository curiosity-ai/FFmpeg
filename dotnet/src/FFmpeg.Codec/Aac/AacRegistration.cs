using FFmpeg.Codec.Aac;

namespace FFmpeg.Codec;

internal static partial class Registration
{
    static partial void RegisterAac() =>
        CodecRegistry.Add(new DecoderInfo("aac", CodecId.Aac, static (p, o) => new AacDecoder(p, o)));

    static partial void ParseAac() => ParserRegistry.Add(CodecId.Aac, static () => new AacParser());
}
