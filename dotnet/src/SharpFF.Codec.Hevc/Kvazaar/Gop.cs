// Port of kvazaar src/gop.h (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC, project contributors).

namespace SharpFF.Codec.Kvazaar;

/// <summary>One picture of a GOP (kvz_gop_config).</summary>
/// <param name="PocOffset">Display position, 1..GOP length.</param>
/// <param name="ModelOffset">Offset of the linear model that maps the QP to a QP offset.</param>
/// <param name="RefNeg">Distances to earlier references.</param>
/// <param name="RefPos">Distances to later references.</param>
internal sealed record GopPicture(int PocOffset, int Layer, int QpOffset, double QpFactor, double ModelOffset, double ModelScale,
    bool IsRef, int[] RefNeg, int[] RefPos)
{
    /// <summary>Used for every low-delay GOP of four pictures with four references.</summary>
    public static readonly GopPicture[] LowDelay4 =
    [
        new(1, 1, 5, 1.0, -6.5, 0.2590, true, [1, 5, 9, 13], []),
        new(2, 1, 4, 1.0, -6.5, 0.2590, true, [1, 2, 6], []),
        new(3, 1, 5, 1.0, -6.5, 0.2590, true, [1, 3, 7], []),
        new(4, 1, 1, 1.0, 0, 0, true, [1, 4, 8], []),
    ];

    public static readonly GopPicture[] RandomAccess8 =
    [
        new(8, 1, 0, 1.0, 0, 0, true, [8, 12, 16], []),
        new(4, 2, 3, 1.0, -6.25, 0.25, true, [4, 8], [4]),
        new(2, 3, 4, 1.0, -6.25, 0.25, true, [2, 6], [2, 6]),
        new(1, 4, 8, 1.0, -7.0, 0.245, false, [1], [1, 3, 7]),
        new(3, 4, 8, 1.0, -7.0, 0.245, false, [1, 3], [1, 5]),
        new(6, 3, 4, 1.0, -6.25, 0.25, true, [2, 6], [2]),
        new(5, 4, 8, 1.0, -7.0, 0.245, false, [1, 5], [1, 3]),
        new(7, 4, 8, 1.0, -7.0, 0.245, false, [1, 3, 7], [1]),
    ];

    public static readonly GopPicture[] RandomAccess16 =
    [
        new(16, 1, 1, 1.0, 0, 0, true, [16, 24, 32], []),
        new(8, 2, 1, 1.0, -4.8848, 0.2061, true, [8, 16], [8]),
        new(4, 3, 4, 1.0, -5.7476, 0.2286, true, [4, 12], [4, 12]),
        new(2, 4, 5, 1.0, -5.90, 0.2333, true, [2, 10], [2, 6, 14]),
        new(1, 5, 6, 1.0, -7.1444, 0.3, false, [1], [1, 3, 7, 15]),
        new(3, 5, 6, 1.0, -7.1444, 0.3, false, [1, 3], [1, 5, 13]),
        new(6, 4, 5, 1.0, -5.90, 0.2333, true, [2, 6], [2, 10]),
        new(5, 5, 6, 1.0, -7.1444, 0.3, false, [1, 5], [1, 3, 11]),
        new(7, 5, 6, 1.0, -7.1444, 0.3, false, [1, 3, 7], [1, 9]),
        new(12, 3, 4, 1.0, -5.7476, 0.2286, true, [4, 12], [4]),
        new(10, 4, 5, 1.0, -5.90, 0.2333, true, [2, 10], [2, 6]),
        new(9, 5, 6, 1.0, -7.1444, 0.3, false, [1, 9], [1, 3, 7]),
        new(11, 5, 6, 1.0, -7.1444, 0.3, false, [1, 3, 11], [1, 5]),
        new(14, 4, 5, 1.0, -5.90, 0.2333, true, [2, 6, 14], [2]),
        new(13, 5, 6, 1.0, -7.1444, 0.3, false, [1, 5, 13], [1, 3]),
        new(15, 5, 6, 1.0, -7.1444, 0.3, false, [1, 3, 7, 15], [1]),
    ];
}
