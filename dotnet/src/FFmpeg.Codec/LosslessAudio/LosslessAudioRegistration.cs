using FFmpeg.Codec.LosslessAudio;
using FFmpeg.Util;
namespace FFmpeg.Codec;

internal static partial class Registration
{
    static partial void RegisterLosslessAudio()
    {
        CodecRegistry.Add(new DecoderInfo("flac", CodecId.Flac, static (p, o) => new FlacDecoder(p, o)));
        CodecRegistry.Add(new EncoderInfo("flac", CodecId.Flac, static (p, tb, o) => new FlacEncoder(p, tb, o),
            SampleFormats: [SampleFormat.S16, SampleFormat.S32]) { FrameSizeFromInput = true });
    }

    static partial void ParseLosslessAudio()
    {
        ParserRegistry.Add(CodecId.Flac, static () => new FlacParser());
    }
}
