// Port of the codec entries of H.261, IPU, Sorenson Video and CAVS in libavcodec (LGPL-2.1-or-later).
using SharpFF.Codec.Cavs;
using SharpFF.Codec.LegacyVideo;
using SharpFF.Codec.MpegVideo;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterLegacyVideo()
    {
        CodecRegistry.Add(new DecoderInfo("cavs", CodecId.Cavs, static (p, o) => new CavsDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("h261", CodecId.H261, static (p, o) => new H261Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("ipu", CodecId.Ipu, static (p, o) => new Mpeg12Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("mpegvideo", CodecId.Mpeg2video, static (p, o) => new Mpeg12Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("svq1", CodecId.Svq1, static (p, o) => new Svq1Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("svq3", CodecId.Svq3, static (p, o) => new Svq3Decoder(p, o)));
    }

    static partial void ParseLegacyVideo()
    {
        ParserRegistry.Add(CodecId.H261, static () => new H261Parser());
        ParserRegistry.Add(CodecId.Ipu, static () => new IpuParser());
    }
}
