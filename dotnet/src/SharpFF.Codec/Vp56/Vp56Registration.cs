// Port of the VP5 and VP6 codec entries of libavcodec (LGPL-2.1-or-later).
using SharpFF.Codec.Vp56;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterVp56()
    {
        CodecRegistry.Add(new DecoderInfo("vp5", CodecId.Vp5, static (p, o) => new Vp56Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("vp6", CodecId.Vp6, static (p, o) => new Vp56Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("vp6f", CodecId.Vp6f, static (p, o) => new Vp56Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("vp6a", CodecId.Vp6a, static (p, o) => new Vp56Decoder(p, o)));
    }
}
