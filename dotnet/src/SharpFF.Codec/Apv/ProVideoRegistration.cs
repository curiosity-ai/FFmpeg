// Registration of the APV and EVC decoders and parsers (LGPL-2.1-or-later).
using SharpFF.Codec.Apv;
using SharpFF.Codec.Evc;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterProVideo()
    {
        CodecRegistry.Add(new DecoderInfo("apv", CodecId.Apv, static (p, o) => new ApvDecoder(p, o)) { IndependentFrames = true });
        CodecRegistry.Add(new DecoderInfo("av1", CodecId.Av1, static (p, o) => new Av1.Av1Decoder(p, o)));
    }

    static partial void ParseProVideo()
    {
        ParserRegistry.Add(CodecId.Apv, static () => new ApvParser());
        ParserRegistry.Add(CodecId.Evc, static () => new EvcParser());
    }
}
