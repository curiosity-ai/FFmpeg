using SharpFF.Codec.Aptx;
using SharpFF.Util;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterAptx()
    {
        foreach (bool hd in (ReadOnlySpan<bool>)[false, true])
        {
            var (name, id) = hd ? ("aptx_hd", CodecId.Aptx_hd) : ("aptx", CodecId.Aptx);
            CodecRegistry.Add(new DecoderInfo(name, id, (p, o) => new AptxDecoder(p, o, hd)));
            CodecRegistry.Add(new EncoderInfo(name, id, (p, tb, o) => new AptxEncoder(p, tb, o, hd), SampleFormats: [SampleFormat.S32P],
                SampleRates: AptxEncoder.Rates, ChannelLayouts: [ChannelLayout.Stereo]) { FrameSizeFromInput = true });
        }
    }
}
