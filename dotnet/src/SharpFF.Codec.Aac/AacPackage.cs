using SharpFF.Codec.Aac;
using SharpFF.Codec.CPort;
using SharpFF.Util;

namespace SharpFF.Codec;

/// <summary>What the registry of SharpFF.Codec looks for by name when this package is there.</summary>
internal static class AacPackage
{
    public static void Register()
    {
        CodecRegistry.Add(new DecoderInfo("aac", CodecId.Aac, static (p, o) => new AacDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("aac_latm", CodecId.Aac_latm, static (p, o) => AacDecoder.CreateLatm(p, o)));
        CodecRegistry.Add(new EncoderInfo("aac", CodecId.Aac, static (p, t, o) => new AacEncoder(p, t, o),
            SampleFormats: [SampleFormat.FltP], SampleRates: AacEncoder.SampleRates));
        CDecoder.Add(AacFixed.ff_aac_fixed_decoder);
        CDecoder.Add(Ftr.ff_ftr_decoder);
        CodecRegistry.CreateStereoReader = static rate => new SbrContext(ElementType.Sce) { SampleRate = rate };
    }
}
