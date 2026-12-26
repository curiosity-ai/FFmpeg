using SharpFF.Codec.Hevc;
using SharpFF.Codec.Kvazaar;
using SharpFF.Util;

namespace SharpFF.Codec;

/// <summary>
/// The decoder "hevc" and the encoder "libkvazaar" for H.265 (HEVC). They are in a package of their own, because their use may need patent
/// licences. Without it, files with HEVC streams can still be probed and their packets copied.
/// </summary>
public static class HevcCodec
{
    private static readonly Lock s_lock = new();
    private static bool s_done;

    /// <summary>Adds the decoder and the encoder. Call it once when the program starts, before other calls; more calls do nothing.</summary>
    public static void Register()
    {
        lock (s_lock)
        {
            if (s_done) return;
            s_done = true;
            CodecRegistry.Add(new DecoderInfo("hevc", CodecId.Hevc, static (p, o) => new HevcDecoder(p, o)));
            CodecRegistry.Add(new EncoderInfo("libkvazaar", CodecId.Hevc, static (p, t, o) => new LibKvazaarEncoder(p, t, o), [PixelFormat.Yuv420p])
            {
                ColorRanges = [ColorRange.Mpeg, ColorRange.Jpeg],
            });
        }
    }
}
