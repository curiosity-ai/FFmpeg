// Registration of the APV and EVC decoders and parsers (LGPL-2.1-or-later).
using FFmpeg.Codec.Apv;
using FFmpeg.Codec.Evc;

namespace FFmpeg.Codec;

internal static partial class Registration
{
    static partial void RegisterProVideo() => CodecRegistry.Add(new DecoderInfo("apv", CodecId.Apv, static (p, o) => new ApvDecoder(p, o)) { IndependentFrames = true });

    static partial void ParseProVideo()
    {
        ParserRegistry.Add(CodecId.Apv, static () => new ApvParser());
        ParserRegistry.Add(CodecId.Evc, static () => new EvcParser());
    }
}
