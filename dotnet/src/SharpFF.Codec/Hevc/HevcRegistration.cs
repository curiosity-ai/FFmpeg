using SharpFF.Codec.Hevc;

namespace SharpFF.Codec;

internal static partial class Registration
{
    // decoder and encoder: HevcCodec.Register in the package SharpFF.Codec.Hevc
    static partial void ParseHevc() => ParserRegistry.Add(CodecId.Hevc, static () => new HevcParser());
}
