using FFmpeg.Codec.Raw;
namespace FFmpeg.Codec;

internal static partial class Registration
{
    static partial void RegisterRaw()
    {
        CodecRegistry.Add(new DecoderInfo("rawvideo", CodecId.Rawvideo, static (p, o) => new RawVideoDecoder(p, o)));
        CodecRegistry.Add(new EncoderInfo("rawvideo", CodecId.Rawvideo, static (p, tb, o) => new RawVideoEncoder(p, tb, o)));
    }
}
