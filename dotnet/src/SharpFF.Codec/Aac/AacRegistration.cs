using SharpFF.Codec.Aac;
using SharpFF.Util;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterAac()
    {
        CodecRegistry.Add(new DecoderInfo("aac", CodecId.Aac, static (p, o) => new AacDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("aac_latm", CodecId.Aac_latm, static (p, o) => AacDecoder.CreateLatm(p, o)));
        CodecRegistry.Add(new EncoderInfo("aac", CodecId.Aac, static (p, t, o) => new AacEncoder(p, t, o),
            SampleFormats: [SampleFormat.FltP], SampleRates: AacEncoder.SampleRates));
    }

    static partial void ParseAac()
    {
        ParserRegistry.Add(CodecId.Aac, static () => new AacParser());
        ParserRegistry.Add(CodecId.Aac_latm, static () => new LatmParser());
    }
}
