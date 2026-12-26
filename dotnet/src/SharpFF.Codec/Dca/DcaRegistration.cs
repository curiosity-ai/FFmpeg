using SharpFF.Codec.Dca;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void ParseDca() => ParserRegistry.Add(CodecId.Dts, static () => new DcaParser());
}
