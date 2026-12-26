using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.Games;

/// <summary>Blocks of two colours: the bits that choose them, as masks for 16 pixels.</summary>
internal static class PixelMasks
{
    /// <summary>The bits of two bytes, the first one in the low half of <paramref name="bits"/>, each from its highest bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> FromHighest(uint bits) => Select(bits, Vector128.Create(0x0102040810204080UL).AsByte());

    /// <summary>The same from the lowest bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> FromLowest(uint bits) => Select(bits, Vector128.Create(0x8040201008040201UL).AsByte());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Select(uint bits, Vector128<byte> places)
    {
        var v = Vector128.Create((bits & 255) * 0x0101010101010101UL, (bits >> 8 & 255) * 0x0101010101010101UL).AsByte();
        return Vector128.Equals(v & places, places);
    }
}
