// Port of the tables of libavcodec/qdmc.c (LGPL-2.1-or-later).
namespace SharpFF.Codec.QDesign;

internal static class QdmcTables
{
    /// <summary>code_prefix: the starts of ranges; symbol v is followed by v / 4 bits for the position in the range.</summary>
    public static ReadOnlySpan<int> Prefix =>
    [
        0x0, 0x1, 0x2, 0x3, 0x4, 0x6, 0x8, 0xA, 0xC, 0x10, 0x14, 0x18, 0x1C, 0x24, 0x2C, 0x34,
        0x3C, 0x4C, 0x5C, 0x6C, 0x7C, 0x9C, 0xBC, 0xDC, 0xFC, 0x13C, 0x17C, 0x1BC, 0x1FC, 0x27C, 0x2FC, 0x37C,
        0x3FC, 0x4FC, 0x5FC, 0x6FC, 0x7FC, 0x9FC, 0xBFC, 0xDFC, 0xFFC, 0x13FC, 0x17FC, 0x1BFC, 0x1FFC, 0x27FC, 0x2FFC, 0x37FC,
        0x3FFC, 0x4FFC, 0x5FFC, 0x6FFC, 0x7FFC, 0x9FFC, 0xBFFC, 0xDFFC, 0xFFFC, 0x13FFC, 0x17FFC, 0x1BFFC, 0x1FFFC, 0x27FFC, 0x2FFFC, 0x37FFC,
        0x3FFFC,
    ];

    public static ReadOnlySpan<float> Amplitude =>
    [
        1.18750000f, 1.68359380f, 2.37500000f, 3.36718750f, 4.75000000f, 6.73437500f, 9.50000000f, 13.4687500f, 19.0000000f, 26.9375000f,
        38.0000000f, 53.8750000f, 76.0000000f, 107.750000f, 152.000000f, 215.500000f, 304.000000f, 431.000000f, 608.000000f, 862.000000f,
        1216.00000f, 1724.00000f, 2432.00000f, 3448.00000f, 4864.00000f, 6896.00000f, 9728.00000f, 13792.0000f, 19456.0000f, 27584.0000f,
        38912.0000f, 55168.0000f, 77824.0000f, 110336.000f, 155648.000f, 220672.000f, 311296.000f, 441344.000f, 622592.000f, 882688.000f,
        1245184.00f, 1765376.00f, 2490368.00f, 3530752.00f, 4980736.00f, 7061504.00f, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
    ];

    /// <summary>qdmc_nodes: where the triangles of the noise bands start, peak and end, for each of the five band layouts.</summary>
    public static ReadOnlySpan<short> Nodes(int layout) => layout switch
    {
        0 => [0, 1, 2, 4, 6, 8, 12, 16, 24, 32, 48, 56, 64, 80, 96, 120, 144, 176, 208, 240, 256],
        1 => [0, 2, 4, 8, 16, 24, 32, 48, 56, 64, 80, 104, 128, 160, 208, 256],
        2 => [0, 2, 4, 8, 16, 32, 48, 64, 80, 112, 160, 208, 256],
        3 => [0, 4, 8, 16, 32, 48, 64, 96, 144, 208, 256],
        _ => [0, 4, 16, 32, 64, 256],
    };

    public static ReadOnlySpan<byte> BandLayout => [4, 3, 2, 1, 0, 0, 0];

    // symbols and code lengths; symbol 0 stands for an escape
    public static readonly Vlc
        Noise = Create(12, [1, 10, 26, 22, 24, 14, 8, 6, 7, 9, 30, 32, 13, 20, 28, 12, 15, 36, 0, 34, 18, 11, 16, 5, 2, 4, 3],
            [2, 7, 9, 9, 9, 9, 6, 5, 5, 7, 9, 10, 10, 9, 9, 7, 11, 12, 12, 10, 9, 9, 9, 3, 3, 3, 2]),
        NoiseLength = Create(10, [1, 2, 3, 8, 9, 0, 13, 7, 6, 17, 4, 5], [1, 2, 4, 9, 10, 10, 8, 7, 6, 5, 4, 4]),
        ToneAmplitude = Create(12, [18, 16, 22, 8, 4, 3, 2, 23, 10, 11, 21, 20, 1, 7, 5, 9, 6, 25, 26, 27, 0, 24, 12, 13, 14, 19, 15, 17],
            [3, 3, 7, 10, 10, 9, 8, 8, 8, 7, 5, 4, 7, 10, 10, 9, 10, 11, 12, 13, 13, 9, 6, 5, 4, 3, 3, 2]),
        Frequency = Create(12, [2, 14, 26, 31, 32, 35, 7, 10, 22, 27, 19, 20, 4, 13, 17, 15, 8, 5, 28, 33, 36, 38, 42, 45, 44, 0, 46, 43, 40, 37, 39, 41,
                34, 16, 11, 9, 1, 3, 30, 29, 23, 24, 18, 6, 12, 21, 25],
            [4, 6, 7, 8, 9, 9, 5, 5, 7, 7, 7, 7, 5, 5, 6, 6, 5, 4, 7, 9, 11, 12, 14, 16, 18, 18, 17, 15, 13, 11, 12, 12, 8, 6, 5, 4, 2, 4, 7, 7, 6, 6, 6, 4, 5, 6, 6]),
        AmplitudeDifference = Create(8, [1, 3, 4, 5, 6, 7, 8, 0, 2], [2, 3, 4, 5, 6, 7, 8, 8, 1]),
        PhaseDifference = Create(6, [2, 1, 3, 7, 6, 5, 0, 4, 8], [2, 2, 4, 4, 5, 6, 6, 4, 2]);

    private static Vlc Create(int bits, ReadOnlySpan<int> symbols, ReadOnlySpan<sbyte> lengths) => Vlc.FromLengths(bits, lengths, symbols, symbolOffset: -1, littleEndian: true);
}
