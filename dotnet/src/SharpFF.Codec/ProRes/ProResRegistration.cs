// Registration of the ProRes codecs (LGPL-2.1-or-later).
using SharpFF.Codec.ProRes;
using SharpFF.Util;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterProRes()
    {
        CodecRegistry.Add(new DecoderInfo("prores", CodecId.Prores, static (p, o) => new ProResDecoder(p, o)) { IndependentFrames = true });
        PixelFormat[] formats = [PixelFormat.Yuv422p10le, PixelFormat.Yuv444p10le, PixelFormat.Yuva444p10le];
        CodecRegistry.Add(new EncoderInfo("prores", CodecId.Prores, static (p, t, o) => new ProResAwEncoder(p, t, o), formats) { ColorRanges = [ColorRange.Mpeg] });
        CodecRegistry.Add(new EncoderInfo("prores_aw", CodecId.Prores, static (p, t, o) => new ProResAwEncoder(p, t, o), formats) { ColorRanges = [ColorRange.Mpeg] });
        CodecRegistry.Add(new EncoderInfo("prores_ks", CodecId.Prores, static (p, t, o) => new ProResKsEncoder(p, t, o), formats) { ColorRanges = [ColorRange.Mpeg] });
    }
}
