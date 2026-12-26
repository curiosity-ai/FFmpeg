// Port of the RealVideo codec entries of libavcodec (LGPL-2.1-or-later).
using SharpFF.Codec.Real;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterReal()
    {
        CodecRegistry.Add(new DecoderInfo("rv10", CodecId.Rv10, static (p, o) => new Rv10Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("rv20", CodecId.Rv20, static (p, o) => new Rv10Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("rv30", CodecId.Rv30, static (p, o) => new Rv34Decoder(p, o, true)));
        CodecRegistry.Add(new DecoderInfo("rv40", CodecId.Rv40, static (p, o) => new Rv34Decoder(p, o, false)));
        CodecRegistry.Add(new DecoderInfo("rv60", CodecId.Rv60, static (p, o) => new Rv60Decoder(p, o)));
    }

    static partial void ParseReal()
    {
        ParserRegistry.Add(CodecId.Rv30, static () => new Rv34Parser(true));
        ParserRegistry.Add(CodecId.Rv40, static () => new Rv34Parser(false));
    }
}
