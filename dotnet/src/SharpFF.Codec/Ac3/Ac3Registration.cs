using SharpFF.Codec.Ac3;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void ParseAc3()
    {
        ParserRegistry.Add(CodecId.Ac3, static () => new Ac3Parser(CodecId.Ac3));
        ParserRegistry.Add(CodecId.Eac3, static () => new Ac3Parser(CodecId.Eac3));
    }
}
