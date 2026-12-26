using SharpFF.Codec.LibVpx;
using SharpFF.Codec.Vpx;
using SharpFF.Util;

namespace SharpFF.Codec;

/// <summary>What the registry of SharpFF.Codec looks for by name when this package is there.</summary>
internal static class Vp9Package
{
    public static void Register()
    {
        CodecRegistry.Add(new DecoderInfo("vp9", CodecId.Vp9, static (p, o) => new Vp9Decoder(p, o)));
        CodecRegistry.Add(new EncoderInfo("libvpx-vp9", CodecId.Vp9, static (p, t, o) => new LibVpxEncoder(p, t, o, static c => new Vp9Codec(c)),
        [
            PixelFormat.Yuv420p, PixelFormat.Yuva420p, PixelFormat.Yuv422p, PixelFormat.Yuva422p, PixelFormat.Yuv440p, PixelFormat.Yuv444p, PixelFormat.Yuva444p,
            PixelFormat.Yuv420p10le, PixelFormat.Yuva420p10le, PixelFormat.Yuv422p10le, PixelFormat.Yuva422p10le, PixelFormat.Yuv440p10le, PixelFormat.Yuv444p10le, PixelFormat.Yuva444p10le,
            PixelFormat.Yuv420p12le, PixelFormat.Yuv422p12le, PixelFormat.Yuv440p12le, PixelFormat.Yuv444p12le, PixelFormat.Yuva444p12le,
            PixelFormat.Gbrp, PixelFormat.Gbrap, PixelFormat.Gbrp10le, PixelFormat.Gbrap10le, PixelFormat.Gbrp12le, PixelFormat.Gbrap12le,
        ]) { ColorRanges = [ColorRange.Mpeg, ColorRange.Jpeg] });
    }
}
