using FFmpeg.Codec.LosslessVideo;
namespace FFmpeg.Codec;

internal static partial class Registration
{
    static partial void RegisterLosslessVideo()
    {
        CodecRegistry.Add(new DecoderInfo("ffv1", CodecId.Ffv1, static (p, o) => new Ffv1Decoder(p, o)));
        foreach (var (name, id) in new[] { ("huffyuv", CodecId.Huffyuv), ("ffvhuff", CodecId.Ffvhuff), ("hymt", CodecId.Hymt) })
            CodecRegistry.Add(new DecoderInfo(name, id, static (p, o) => new HuffYuvDecoder(p, o)));
        CodecRegistry.Add(new EncoderInfo("ffv1", CodecId.Ffv1, static (p, tb, o) => new Ffv1Encoder(p, tb, o), PixelFormats: Ffv1Encoder.Formats));
    }
}
