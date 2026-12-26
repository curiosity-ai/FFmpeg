using SharpFF.Codec.Aac;
using SharpFF.Util;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void ParseAac()
    {
        ParserRegistry.Add(CodecId.Aac, static () => new AacParser());
        ParserRegistry.Add(CodecId.Aac_latm, static () => new LatmParser());
    }
}
