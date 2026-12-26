using FFmpeg.Codec.Hevc;

namespace FFmpeg.Codec;

internal static partial class Registration
{
    // decoder and encoder: HevcCodec.Register in the package FFmpeg.Codec.Hevc
    static partial void ParseHevc() => ParserRegistry.Add(CodecId.Hevc, static () => new HevcParser());
}
