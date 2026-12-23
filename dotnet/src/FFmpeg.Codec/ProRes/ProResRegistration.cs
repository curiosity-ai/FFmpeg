// Registration of the ProRes codecs (LGPL-2.1-or-later).
using FFmpeg.Codec.ProRes;

namespace FFmpeg.Codec;

internal static partial class Registration
{
    static partial void RegisterProRes()
    {
        CodecRegistry.Add(new DecoderInfo("prores", CodecId.Prores, static (p, o) => new ProResDecoder(p, o)));
    }
}
