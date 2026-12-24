// Port of the entry of libavcodec/diracdec.c in libavcodec/allcodecs.c (LGPL-2.1-or-later).
using FFmpeg.Codec.Dirac;
using FFmpeg.Util;

namespace FFmpeg.Codec;

internal static partial class Registration
{
    static partial void RegisterDirac() =>
        CodecRegistry.Add(new DecoderInfo("dirac", CodecId.Dirac, static (p, o) => new DiracDecoder(p, o)));
}
