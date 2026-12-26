// Port of the codec entries of libavcodec/vc1dec.c (LGPL-2.1-or-later).
using SharpFF.Codec.Mss;
using SharpFF.Codec.Vc1;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterVc1()
    {
        CodecRegistry.Add(new DecoderInfo("vc1", CodecId.Vc1, static (p, o) => new Vc1Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("wmv3", CodecId.Wmv3, static (p, o) => new Vc1Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("vc1image", CodecId.Vc1image, static (p, o) => new Vc1Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("wmv3image", CodecId.Wmv3image, static (p, o) => new Vc1Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("mss1", CodecId.Mss1, static (p, o) => new Mss1Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("mss2", CodecId.Mss2, static (p, o) => new Mss2Decoder(p, o)));
    }

    static partial void ParseVc1() => ParserRegistry.Add(CodecId.Vc1, static () => new Vc1Parser());
}
