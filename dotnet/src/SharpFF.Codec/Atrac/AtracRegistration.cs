// Registration of the ATRAC decoders (LGPL-2.1-or-later).
using SharpFF.Codec.Atrac;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterAtrac()
    {
        CodecRegistry.Add(new DecoderInfo("atrac1", CodecId.Atrac1, static (p, o) => new Atrac1Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("atrac3", CodecId.Atrac3, static (p, o) => new Atrac3Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("atrac3al", CodecId.Atrac3al, static (p, o) => new Atrac3Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("atrac3plus", CodecId.Atrac3p, static (p, o) => new Atrac3PlusDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("atrac3plusal", CodecId.Atrac3pal, static (p, o) => new Atrac3PlusDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("atrac9", CodecId.Atrac9, static (p, o) => new Atrac9Decoder(p, o)));
    }
}
