using SharpFF.Codec.LosslessVideo;
using SharpFF.Util;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterLosslessVideo()
    {
        ParserRegistry.Add(CodecId.Ffv1, static () => new Ffv1Parser());
        CodecRegistry.Add(new DecoderInfo("ffv1", CodecId.Ffv1, static (p, o) => new Ffv1Decoder(p, o)));
        foreach (var (name, id) in new[] { ("huffyuv", CodecId.Huffyuv), ("ffvhuff", CodecId.Ffvhuff), ("hymt", CodecId.Hymt) })
            CodecRegistry.Add(new DecoderInfo(name, id, static (p, o) => new HuffYuvDecoder(p, o)) { IndependentFrames = true });
        CodecRegistry.Add(new DecoderInfo("utvideo", CodecId.Utvideo, static (p, o) => new UtVideoDecoder(p, o)) { IndependentFrames = true });
        CodecRegistry.Add(new DecoderInfo("magicyuv", CodecId.Magicyuv, static (p, o) => new MagicYuvDecoder(p, o)) { IndependentFrames = true });
        CodecRegistry.Add(new DecoderInfo("lagarith", CodecId.Lagarith, static (p, o) => new LagarithDecoder(p, o)) { IndependentFrames = true });
        CodecRegistry.Add(new DecoderInfo("zmbv", CodecId.Zmbv, static (p, o) => new ZmbvDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("cfhd", CodecId.Cfhd, static (p, o) => new CfhdDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("cfhd", CodecId.Cfhd, static (p, o) => new CfhdDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("asv1", CodecId.Asv1, static (p, o) => new AsvDecoder(CodecId.Asv1, p, o)));
        CodecRegistry.Add(new DecoderInfo("asv2", CodecId.Asv2, static (p, o) => new AsvDecoder(CodecId.Asv2, p, o)));
        CodecRegistry.Add(new DecoderInfo("vble", CodecId.Vble, static (p, o) => new VbleDecoder(p, o)) { IndependentFrames = true });
        CodecRegistry.Add(new DecoderInfo("fraps", CodecId.Fraps, static (p, o) => new FrapsDecoder(p, o)) { IndependentFrames = true });
        CodecRegistry.Add(new DecoderInfo("zerocodec", CodecId.Zerocodec, static (p, o) => new ZeroCodecDecoder(p, o)));
        CodecRegistry.Add(new EncoderInfo("huffyuv", CodecId.Huffyuv, static (p, tb, o) => new HuffYuvEncoder(CodecId.Huffyuv, p, tb, o), PixelFormats: HuffYuvEncoder.HuffYuvFormats) { ColorRanges = [ColorRange.Mpeg] });
        CodecRegistry.Add(new EncoderInfo("ffvhuff", CodecId.Ffvhuff, static (p, tb, o) => new HuffYuvEncoder(CodecId.Ffvhuff, p, tb, o), PixelFormats: HuffYuvEncoder.FfvhuffFormats) { ColorRanges = [ColorRange.Mpeg] });
        CodecRegistry.Add(new EncoderInfo("ffv1", CodecId.Ffv1, static (p, tb, o) => new Ffv1Encoder(p, tb, o), PixelFormats: Ffv1Encoder.Formats) { ColorRanges = [ColorRange.Mpeg] });
        CodecRegistry.Add(new EncoderInfo("utvideo", CodecId.Utvideo, static (p, tb, o) => new UtVideoEncoder(p, tb, o), PixelFormats: UtVideoEncoder.Formats) { ColorRanges = [ColorRange.Mpeg] });
    }
}
