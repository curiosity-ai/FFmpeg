// Port of libavcodec/adpcm_data.c (LGPL-2.1-or-later).
namespace FFmpeg.Codec.Pcm;

internal static class AdpcmTables
{
    public static ReadOnlySpan<sbyte> Index => [-1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8];

    public static ReadOnlySpan<short> Step =>
    [
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118,
        130, 143, 157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
        876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358,
        5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767,
    ];

    public static ReadOnlySpan<short> OkiStep =>
    [
        16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143, 157, 173, 190, 209, 230, 253,
        279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552,
    ];

    public static ReadOnlySpan<short> Adaptation => [230, 230, 230, 230, 307, 409, 512, 614, 768, 614, 512, 409, 307, 230, 230, 230];
    public static ReadOnlySpan<short> AdaptCoeff1 => [64, 128, 0, 48, 60, 115, 98];
    public static ReadOnlySpan<short> AdaptCoeff2 => [0, -64, 0, 16, 0, -52, -58];
    public static ReadOnlySpan<short> YamahaScale => [230, 230, 230, 230, 307, 409, 512, 614, 230, 230, 230, 230, 307, 409, 512, 614];
    public static ReadOnlySpan<sbyte> YamahaDiff => [1, 3, 5, 7, 9, 11, 13, 15, -1, -3, -5, -7, -9, -11, -13, -15];

    /// <summary>Index adjustments for 2, 3, 4 and 5 bit codes without their sign bit (adpcm_index_table2..5 and swf_index_tables).</summary>
    public static ReadOnlySpan<sbyte> IndexFor(int bits, bool swf) => bits switch
    {
        2 => [-1, 2],
        3 => swf ? [-1, -1, 2, 4] : [-1, -1, 1, 2],
        4 => [-1, -1, -1, -1, 2, 4, 6, 8],
        _ => [-1, -1, -1, -1, -1, -1, -1, -1, 1, 2, 4, 6, 8, 10, 13, 16],
    };
}

/// <summary>
/// The IMA step tables multiplied out: for each step index and code the signed predictor change and the next state.
/// A state is the step index times 32; entry = state + code. The size is a power of two so that masked accesses need no bounds check.
/// </summary>
internal sealed class ImaTable
{
    public const int Shift = 5, Mask = Size - 1;
    private const int Size = 4096;
    public readonly int[] Diff = new int[Size];
    public readonly short[] Next = new short[Size];

    /// <summary>Sum of truncated step fractions (the reference decoder), for any code size.</summary>
    public static readonly ImaTable Bits2 = Sums(2, false), Bits3 = Sums(3, false), Bits4 = Sums(4, false), Bits5 = Sums(5, false), Swf3 = Sums(3, true);
    /// <summary>((2 * delta + 1) * step) >> 3.</summary>
    public static readonly ImaTable Multiply = new(AdpcmTables.Step, 4, false, static (d, step) => (2 * d + 1) * step >> 3);
    public static readonly ImaTable Oki = new(AdpcmTables.OkiStep, 4, false, static (d, step) => (2 * d + 1) * step >> 3);

    public static ImaTable For(int bits) => bits switch { 2 => Bits2, 3 => Bits3, 4 => Bits4, _ => Bits5 };

    private static ImaTable Sums(int bits, bool swf) => new(AdpcmTables.Step, bits, swf, (delta, step) =>
    {
        int diff = step >> (bits - 1);
        for (int i = 0; i < bits - 1; i++) if ((delta & 1 << i) != 0) diff += step >> (bits - 2 - i);
        return diff;
    });

    private ImaTable(ReadOnlySpan<short> steps, int bits, bool swf, Func<int, int, int> diff)
    {
        int sign = 1 << (bits - 1);
        var index = AdpcmTables.IndexFor(bits, swf);
        for (int s = 0; s < steps.Length; s++)
            for (int code = 0; code < 2 * sign; code++)
            {
                int delta = code & (sign - 1), d = diff(delta, steps[s]);
                Diff[s << Shift | code] = (code & sign) != 0 ? -d : d;
                Next[s << Shift | code] = (short)(Math.Clamp(s + index[delta], 0, steps.Length - 1) << Shift);
            }
    }
}
