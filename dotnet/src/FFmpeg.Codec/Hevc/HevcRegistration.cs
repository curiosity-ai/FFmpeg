using FFmpeg.Codec.Hevc;

namespace FFmpeg.Codec;

internal static partial class Registration
{
    static partial void RegisterHevc() => CodecRegistry.Add(new DecoderInfo("hevc", CodecId.Hevc, static (p, o) => new HevcDecoder(p, o)));
    static partial void ParseHevc() => ParserRegistry.Add(CodecId.Hevc, static () => new HevcParser());
}
