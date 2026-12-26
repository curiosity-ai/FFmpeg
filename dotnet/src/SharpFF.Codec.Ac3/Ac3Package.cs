using SharpFF.Codec.Ac3;
using SharpFF.Codec.CPort;
using SharpFF.Util;

namespace SharpFF.Codec;

/// <summary>What the registry of SharpFF.Codec looks for by name when this package is there.</summary>
internal static class Ac3Package
{
    public static void Register()
    {
        CodecRegistry.Add(new DecoderInfo("ac3", CodecId.Ac3, static (p, o) => new Ac3Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("eac3", CodecId.Eac3, static (p, o) => new Ac3Decoder(p, o)));
        CodecRegistry.Add(Ac3Encoders.Info("ac3", CodecId.Ac3));
        CodecRegistry.Add(Ac3Encoders.Info("eac3", CodecId.Eac3));
        CDecoder.Add(Ac3Fixed.ff_ac3_fixed_decoder);
        CEncoder.Add(Ac3EncFixed.ff_ac3_fixed_encoder);
    }
}
