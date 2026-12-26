using SharpFF.Codec.Vvc;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void ParseVvc() => ParserRegistry.Add(CodecId.Vvc, static () => new VvcParser());
}
