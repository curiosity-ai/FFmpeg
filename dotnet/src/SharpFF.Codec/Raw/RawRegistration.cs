using SharpFF.Codec.Raw;
namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterRaw()
    {
        CodecRegistry.Add(new DecoderInfo("rawvideo", CodecId.Rawvideo, static (p, o) => new RawVideoDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("wrapped_avframe", CodecId.Wrapped_avframe, static (p, o) => new WrappedFrameDecoder(p, o)));
        CodecRegistry.Add(new EncoderInfo("rawvideo", CodecId.Rawvideo, static (p, tb, o) => new RawVideoEncoder(p, tb, o)));
        CodecRegistry.Add(new EncoderInfo("wrapped_avframe", CodecId.Wrapped_avframe, static (p, tb, o) => new WrappedFrameEncoder(p, tb, o)));
        foreach (var (name, id) in new[] { ("vnull", CodecId.Vnull), ("anull", CodecId.Anull) })
        {
            CodecRegistry.Add(new DecoderInfo(name, id, static (p, o) => new NullDecoder(p, o)));
            CodecRegistry.Add(new EncoderInfo(name, id, (p, tb, o) => new NullEncoder(id, p, tb, o)));
        }
    }
}
