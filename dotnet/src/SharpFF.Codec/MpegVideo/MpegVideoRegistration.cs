// Registration of the MPEG-1/2 video codecs (LGPL-2.1-or-later).
using SharpFF.Codec.MpegVideo;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterMpegVideo()
    {
        CodecRegistry.Add(new DecoderInfo("mpeg1video", CodecId.Mpeg1video, static (p, o) => new Mpeg12Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("mpeg2video", CodecId.Mpeg2video, static (p, o) => new Mpeg12Decoder(p, o)));
    }

    static partial void ParseMpegVideo()
    {
        ParserRegistry.Add(CodecId.Mpeg1video, static () => new MpegVideoParser());
        ParserRegistry.Add(CodecId.Mpeg2video, static () => new MpegVideoParser());
        ParserRegistry.Add(CodecId.Dvd_subtitle, static () => new DvdSubParser());
    }
}
