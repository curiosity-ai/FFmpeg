using FFmpeg.Codec.LosslessVideo;
namespace FFmpeg.Codec;

internal static partial class Registration
{
    static partial void RegisterLosslessVideo()
    {
        CodecRegistry.Add(new DecoderInfo("ffv1", CodecId.Ffv1, static (p, o) => new Ffv1Decoder(p, o)));
        foreach (var (name, id) in new[] { ("huffyuv", CodecId.Huffyuv), ("ffvhuff", CodecId.Ffvhuff), ("hymt", CodecId.Hymt) })
            CodecRegistry.Add(new DecoderInfo(name, id, static (p, o) => new HuffYuvDecoder(p, o)));
        CodecRegistry.Add(new EncoderInfo("huffyuv", CodecId.Huffyuv, static (p, tb, o) => new HuffYuvEncoder(CodecId.Huffyuv, p, tb, o), PixelFormats: HuffYuvEncoder.HuffYuvFormats));
        CodecRegistry.Add(new EncoderInfo("ffvhuff", CodecId.Ffvhuff, static (p, tb, o) => new HuffYuvEncoder(CodecId.Ffvhuff, p, tb, o), PixelFormats: HuffYuvEncoder.FfvhuffFormats));
        CodecRegistry.Add(new EncoderInfo("ffv1", CodecId.Ffv1, static (p, tb, o) => new Ffv1Encoder(p, tb, o), PixelFormats: Ffv1Encoder.Formats));
    }
}
