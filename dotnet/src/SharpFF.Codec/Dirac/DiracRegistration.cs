// Port of the entry of libavcodec/diracdec.c in libavcodec/allcodecs.c (LGPL-2.1-or-later).
using SharpFF.Codec.Dirac;
using SharpFF.Util;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterDirac() =>
        CodecRegistry.Add(new DecoderInfo("dirac", CodecId.Dirac, static (p, o) => new DiracDecoder(p, o)));
}
