using SharpFF.Codec.Vvc;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterVvc() => CodecRegistry.Add(new DecoderInfo("vvc", CodecId.Vvc, static (p, o) => new VvcDecoder(p, o)));
    static partial void ParseVvc() => ParserRegistry.Add(CodecId.Vvc, static () => new VvcParser());
}
