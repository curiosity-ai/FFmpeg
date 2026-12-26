// Registration of the H.264 decoder and parser (LGPL-2.1-or-later).
using SharpFF.Codec.H264;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterH264() => CodecRegistry.Add(new DecoderInfo("h264", CodecId.H264, static (p, o) => new H264Decoder(p, o)));
    static partial void ParseH264() => ParserRegistry.Add(CodecId.H264, static () => new H264Parser());
}
