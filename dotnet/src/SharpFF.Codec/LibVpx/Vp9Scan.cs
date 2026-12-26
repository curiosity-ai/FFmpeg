// Port of libvpx vp9/common/vp9_scan.{c,h} (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.LibVpx;

/// <summary>
/// The order of coefficients of a transform size and type. Unlike C, the port stores blocks of coefficients transposed (column by column), as the
/// decoder does: the second pass of a transform then needs no transposition. Positions here are of that layout.
/// </summary>
internal sealed class Vp9Scan
{
    public readonly short[] Order, Neighbors, Inverse;
    /// <summary>For each step of the scan its position and, from bits 16 and 32 on, those of its two neighbours.</summary>
    public readonly ulong[] Steps;

    /// <summary>The largest end positions for which all coefficients are in the first 8 and 16 columns.</summary>
    private readonly int _in8, _in16;

    /// <summary>The number of values from the start of a block that can be other than zero, given its end position.</summary>
    public int Extent(int eob) => Order.Length <= 64 ? Order.Length : eob <= _in8 ? 8 * _size : eob <= _in16 ? 16 * _size : Order.Length;
    private readonly int _size;

    /// <summary>[tx size * 4 + tx type].</summary>
    private static readonly Vp9Scan[] All = MakeAll();

    private Vp9Scan(int n, ReadOnlySpan<short> order, ReadOnlySpan<short> neighbors)
    {
        Order = Transpose(n, order);
        Neighbors = Transpose(n, neighbors);
        Inverse = new short[n * n];
        _size = n;
        while (_in8 < Order.Length && Order[_in8] < 8 * n) _in8++;
        while (_in16 < Order.Length && Order[_in16] < 16 * n) _in16++;
        for (int i = 0; i < Order.Length; i++) Inverse[Order[i]] = (short)i;
        Steps = new ulong[n * n];
        for (int i = 0; i < Steps.Length; i++) Steps[i] = (ushort)Order[i] | (ulong)(ushort)Neighbors[2 * i] << 16 | (ulong)(ushort)Neighbors[2 * i + 1] << 32;
    }

    private static short[] Transpose(int n, ReadOnlySpan<short> t)
    {
        var o = new short[t.Length];
        for (int i = 0; i < o.Length; i++) o[i] = (short)(t[i] % n * n + t[i] / n);
        return o;
    }

    private static Vp9Scan[] MakeAll()
    {
        Vp9Scan d4 = new(4, Vp9EncTables.DefaultScan4x4, Vp9EncTables.DefaultScan4x4Neighbors), d8 = new(8, Vp9EncTables.DefaultScan8x8, Vp9EncTables.DefaultScan8x8Neighbors);
        Vp9Scan d16 = new(16, Vp9EncTables.DefaultScan16x16, Vp9EncTables.DefaultScan16x16Neighbors), d32 = new(32, Vp9EncTables.DefaultScan32x32, Vp9EncTables.DefaultScan32x32Neighbors);
        return
        [
            d4, new(4, Vp9EncTables.RowScan4x4, Vp9EncTables.RowScan4x4Neighbors), new(4, Vp9EncTables.ColScan4x4, Vp9EncTables.ColScan4x4Neighbors), d4,
            d8, new(8, Vp9EncTables.RowScan8x8, Vp9EncTables.RowScan8x8Neighbors), new(8, Vp9EncTables.ColScan8x8, Vp9EncTables.ColScan8x8Neighbors), d8,
            d16, new(16, Vp9EncTables.RowScan16x16, Vp9EncTables.RowScan16x16Neighbors), new(16, Vp9EncTables.ColScan16x16, Vp9EncTables.ColScan16x16Neighbors), d16,
            d32, d32, d32, d32,
        ];
    }

    public static Vp9Scan Get(int tx, int type) => All[tx * 4 + type];

    /// <summary>get_band_translate.</summary>
    public static ReadOnlySpan<byte> Bands(int tx) => tx == 0 ? Vp9EncTables.CoefbandTrans4x4 : Vp9EncTables.CoefbandTrans8x8plus;

    /// <summary>get_coef_context.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Context(ReadOnlySpan<short> neighbors, ReadOnlySpan<byte> cache, int i) => 1 + cache[neighbors[2 * i]] + cache[neighbors[2 * i + 1]] >> 1;
}
