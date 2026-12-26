using SharpFF.Codec.H264;
using SharpFF.Codec.OpenH264;
using SharpFF.Util;

namespace SharpFF.Codec;

/// <summary>What the registry of SharpFF.Codec looks for by name when this package is there.</summary>
internal static class H264Package
{
    public static void Register()
    {
        CodecRegistry.Add(new DecoderInfo("h264", CodecId.H264, static (p, o) => new H264Decoder(p, o)));
        CodecRegistry.Add(new EncoderInfo("libopenh264", CodecId.H264, static (p, t, o) => new LibOpenH264Encoder(p, t, o), [PixelFormat.Yuv420p, PixelFormat.Yuvj420p])
        {
            ColorRanges = [ColorRange.Mpeg, ColorRange.Jpeg],
        });
    }
}
