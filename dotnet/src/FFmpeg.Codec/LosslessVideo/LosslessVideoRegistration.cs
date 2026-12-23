using FFmpeg.Codec.LosslessVideo;
namespace FFmpeg.Codec;

internal static partial class Registration
{
    static partial void RegisterLosslessVideo()
    {
        CodecRegistry.Add(new DecoderInfo("ffv1", CodecId.Ffv1, static (p, o) => new Ffv1Decoder(p, o)));
    }
}
