using SharpFF.Codec.LosslessAudio;
using SharpFF.Util;
namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterLosslessAudio()
    {
        CodecRegistry.Add(new DecoderInfo("flac", CodecId.Flac, static (p, o) => new FlacDecoder(p, o)));
        CodecRegistry.Add(new EncoderInfo("flac", CodecId.Flac, static (p, tb, o) => new FlacEncoder(p, tb, o),
            SampleFormats: [SampleFormat.S16, SampleFormat.S32]) { FrameSizeFromInput = true });
        CodecRegistry.Add(new DecoderInfo("wavpack", CodecId.Wavpack, static (p, o) => new WavPackDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("tta", CodecId.Tta, static (p, o) => new TtaDecoder(p, o)));
        CodecRegistry.Add(new EncoderInfo("tta", CodecId.Tta, static (p, tb, o) => new TtaEncoder(p, tb, o), SampleFormats: [SampleFormat.U8, SampleFormat.S16, SampleFormat.S32]));
        CodecRegistry.Add(new DecoderInfo("ape", CodecId.Ape, static (p, o) => new ApeDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("dst", CodecId.Dst, static (p, o) => new DstDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("tak", CodecId.Tak, static (p, o) => new TakDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("rka", CodecId.Rka, static (p, o) => new RkaDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("alac", CodecId.Alac, static (p, o) => new AlacDecoder(p, o)));
        CodecRegistry.Add(new EncoderInfo("alac", CodecId.Alac, static (p, tb, o) => new AlacEncoder(p, tb, o),
            SampleFormats: [SampleFormat.S32P, SampleFormat.S16P], ChannelLayouts: Alac.Layouts));
    }

    static partial void ParseLosslessAudio()
    {
        ParserRegistry.Add(CodecId.Flac, static () => new FlacParser());
    }
}
