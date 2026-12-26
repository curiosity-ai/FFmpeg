using SharpFF.Codec.Vvc;
using SharpFF.Util;

namespace SharpFF.Codec;

/// <summary>What the registry of SharpFF.Codec looks for by name when this package is there.</summary>
internal static class VvcPackage
{
    public static void Register()
    {
        CodecRegistry.Add(new DecoderInfo("vvc", CodecId.Vvc, static (p, o) => new VvcDecoder(p, o)));
    }
}
