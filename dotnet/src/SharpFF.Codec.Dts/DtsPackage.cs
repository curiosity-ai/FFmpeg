using SharpFF.Codec.Dca;
using SharpFF.Util;

namespace SharpFF.Codec;

/// <summary>What the registry of SharpFF.Codec looks for by name when this package is there.</summary>
internal static class DtsPackage
{
    public static void Register()
    {
        CodecRegistry.Add(new DecoderInfo("dca", CodecId.Dts, static (p, o) => new DcaDecoder(p, o)));
        CodecRegistry.Add(new EncoderInfo("dca", CodecId.Dts, static (p, t, o) => new DcaEncoder(p, t, o),
            SampleFormats: [SampleFormat.S32], SampleRates: DcaEncoder.Rates, ChannelLayouts: DcaEncoder.Layouts));
    }
}
