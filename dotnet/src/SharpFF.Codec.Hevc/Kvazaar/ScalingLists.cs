// Port of kvazaar src/scalinglist.c (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC, project contributors).
// See licences/kvazaar.txt.

namespace SharpFF.Codec.Kvazaar;

/// <summary>Quantiser and dequantiser factors for all block sizes, lists and QP remainders, flat or from the default matrices.</summary>
/// <remarks>
/// Matrices from a file are not supported: kvazaar 2.3.2 reads them as 16 bit numbers although it has stored 32 bit ones, and stops with a
/// division by zero.
/// </remarks>
internal sealed class ScalingLists
{
    /// <summary>What a bit costs in the units of the CABAC state tables.</summary>
    private const int OneBit = 1 << 15;

    public readonly bool Enabled;
    private readonly short[][] _quant = new short[4 * 6 * 6][], _dequant = new short[4 * 6 * 6][];
    private readonly double[][] _errorScale = new double[4 * 6 * 6][];

    public static ReadOnlySpan<short> QuantScales => [26214, 23302, 20560, 18396, 16384, 14564];
    public static ReadOnlySpan<short> DequantScales => [40, 45, 51, 57, 64, 72];

    /// <param name="size">log2 of the block size - 2.</param>
    /// <param name="list">0-2 intra Y, U, V; 3-5 inter Y, U, V.</param>
    /// <param name="rem">QP % 6.</param>
    public short[] Quant(int size, int list, int rem) => _quant[(size * 6 + list) * 6 + rem];
    public short[] Dequant(int size, int list, int rem) => _dequant[(size * 6 + list) * 6 + rem];
    public double[] ErrorScale(int size, int list, int rem) => _errorScale[(size * 6 + list) * 6 + rem];

    public ScalingLists(bool enabled)
    {
        Enabled = enabled;
        for (int size = 0; size < 4; size++)
        {
            for (int list = 0; list < (size == 3 ? 2 : 6); list++)
            {
                for (int rem = 0; rem < 6; rem++)
                {
                    int index = (size * 6 + list) * 6 + rem;
                    Create(size, list, rem, out _quant[index], out _dequant[index], out _errorScale[index]);
                }
            }
        }
        // Blocks of 32x32 have an intra and an inter list; the search looks for the second one at the place of inter luma.
        foreach (Array[] table in (Array[][])[_quant, _dequant, _errorScale]) Array.Copy(table, (3 * 6 + 1) * 6, table, (3 * 6 + 3) * 6, 6);
    }

    private void Create(int sizeIndex, int list, int rem, out short[] quant, out short[] dequant, out double[] errorScale)
    {
        int size = 4 << sizeIndex, ratio = size / Math.Min(8, size), quantScale = QuantScales[rem] << 4, dequantScale = DequantScales[rem];
        (quant, dequant, errorScale) = (new short[size * size], new short[size * size], new double[size * size]);
        ReadOnlySpan<byte> matrix = DefaultMatrix(sizeIndex, list);
        double scale = OneBit * Math.Pow(2.0, -2.0 * (15 - 8 - (sizeIndex + 2)));
        for (int i = 0; i < quant.Length; i++)
        {
            int x = i % size / ratio, y = i / size / ratio, factor = sizeIndex == 0 ? 16 : ratio > 1 && i == 0 ? 16 : matrix[y * 8 + x];
            quant[i] = (short)(Enabled ? quantScale / factor : quantScale >> 4);
            dequant[i] = (short)(Enabled ? dequantScale * factor : dequantScale << 4);
            errorScale[i] = scale / quant[i] / quant[i];
        }
    }

    /// <summary>The 8x8 matrix in raster order that is scaled up for a list.</summary>
    public static ReadOnlySpan<byte> DefaultMatrix(int sizeIndex, int list) => sizeIndex == 3 ? list > 0 ? Inter : Intra : list > 2 ? Inter : Intra;

    private static ReadOnlySpan<byte> Intra =>
    [
        16, 16, 16, 16, 17, 18, 21, 24,
        16, 16, 16, 16, 17, 19, 22, 25,
        16, 16, 17, 18, 20, 22, 25, 29,
        16, 16, 18, 21, 24, 27, 31, 36,
        17, 17, 20, 24, 30, 35, 41, 47,
        18, 19, 22, 27, 35, 44, 54, 65,
        21, 22, 25, 31, 41, 54, 70, 88,
        24, 25, 29, 36, 47, 65, 88, 115,
    ];

    private static ReadOnlySpan<byte> Inter =>
    [
        16, 16, 16, 16, 17, 18, 20, 24,
        16, 16, 16, 17, 18, 20, 24, 25,
        16, 16, 17, 18, 20, 24, 25, 28,
        16, 17, 18, 20, 24, 25, 28, 33,
        17, 18, 20, 24, 25, 28, 33, 41,
        18, 20, 24, 25, 28, 33, 41, 54,
        20, 24, 25, 28, 33, 41, 54, 71,
        24, 25, 28, 33, 41, 54, 71, 91,
    ];
}
