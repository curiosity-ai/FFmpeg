// Port of kvazaar src/cu.h, src/cu.c and parts of src/global.h and src/tables.h (BSD-3-Clause; Copyright (c) 2021, Tampere University,
// ITU/ISO/IEC, project contributors). See licences/kvazaar.txt.
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Kvazaar;

/// <summary>Slice types with the numbers of the slice header, which also order the initial CABAC contexts.</summary>
internal enum SliceType : byte { B = 0, P = 1, I = 2 }

internal enum CuType : byte { NotSet, Intra, Inter }

internal enum PartMode : byte { Size2Nx2N, Size2NxN, SizeNx2N, SizeNxN, Size2NxnU, Size2NxnD, SizenLx2N, SizenRx2N }

internal enum ScanOrder : byte { Diagonal, Horizontal, Vertical }

/// <summary>A motion vector in quarter pixels.</summary>
internal struct Mv(int x, int y) : IEquatable<Mv>
{
    public short X = (short)x, Y = (short)y;
    public readonly bool Equals(Mv o) => X == o.X && Y == o.Y;
    public override readonly bool Equals(object? o) => o is Mv m && Equals(m);
    public override readonly int GetHashCode() => X * 65537 ^ Y;
    public static bool operator ==(Mv a, Mv b) => a.Equals(b);
    public static bool operator !=(Mv a, Mv b) => !a.Equals(b);
}

[InlineArray(2)] internal struct MvPair { private Mv _first; }
[InlineArray(2)] internal struct BytePair { private byte _first; }

/// <summary>What is known of a 4x4 block (cu_info_t).</summary>
internal struct CuInfo
{
    public MvPair Mv;
    /// <summary>Index into the reference list L0 or L1, 255 = unused.</summary>
    public BytePair Ref;
    /// <summary>Selected predictor of each list.</summary>
    public BytePair MvCandidate;
    /// <summary>Bit 0: L0 is used, bit 1: L1 is used.</summary>
    public byte MvDir;
    public CuType Type;
    public byte Depth;
    public PartMode PartMode;
    public byte TransformDepth;
    public bool Skipped, Merged, TransformSkip;
    public byte MergeIndex;
    public byte Qp;
    public sbyte IntraMode, IntraModeChroma;
    /// <summary>Coded block flags, see <see cref="Cbf"/>.</summary>
    public ushort Cbf;
}

/// <summary>Coded block flags: five bits per plane, one per transform depth. A plane has coefficients at a depth if any bit from there down is set.</summary>
internal static class Cbf
{
    private const int Depths = 5;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsSet(int cbf, int depth, int plane) => (cbf >> Depths * plane & 0x1f >> depth) != 0;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsSetAny(int cbf, int depth) => (cbf & (0x1f >> depth) * 0b1_00001_00001) != 0;
    public static void Set(ref ushort cbf, int depth, int plane) => cbf |= (ushort)(0x10 >> depth << Depths * plane);
    public static void Clear(ref ushort cbf, int depth, int plane) => cbf &= (ushort)~(0x1f >> depth << Depths * plane);
    public static void Copy(ref ushort cbf, int source, int plane)
    {
        Clear(ref cbf, 0, plane);
        cbf |= (ushort)(source & 0x1f << Depths * plane);
    }
    /// <summary>Sets the flag of a split block if one of its other three children has it.</summary>
    public static void SetFromChildren(ref ushort cbf, int a, int b, int c, int depth, int plane)
    {
        if (IsSet(a | b | c, depth + 1, plane)) Set(ref cbf, depth, plane);
    }
}

/// <summary>Geometry of prediction units.</summary>
internal static class Pu
{
    private static ReadOnlySpan<byte> Parts => [1, 2, 2, 4, 2, 2, 2, 2];
    /// <summary>x, y, width and height of up to four units per mode, in quarters of the block.</summary>
    private static ReadOnlySpan<byte> Geometry =>
    [
        0, 0, 4, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 4, 2, 0, 2, 4, 2, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 2, 4, 2, 0, 2, 4, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 2, 2, 2, 0, 2, 2, 0, 2, 2, 2, 2, 2, 2, 2,
        0, 0, 4, 1, 0, 1, 4, 3, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 4, 3, 0, 3, 4, 1, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 1, 4, 1, 0, 3, 4, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 3, 4, 3, 0, 1, 4, 0, 0, 0, 0, 0, 0, 0, 0,
    ];
    public static int Count(PartMode mode) => Parts[(int)mode];
    public static int X(PartMode mode, int cuWidth, int cuX, int i) => cuX + Geometry[(int)mode * 16 + i * 4] * cuWidth / 4;
    public static int Y(PartMode mode, int cuWidth, int cuY, int i) => cuY + Geometry[(int)mode * 16 + i * 4 + 1] * cuWidth / 4;
    public static int Width(PartMode mode, int cuWidth, int i) => Geometry[(int)mode * 16 + i * 4 + 2] * cuWidth / 4;
    public static int Height(PartMode mode, int cuWidth, int i) => Geometry[(int)mode * 16 + i * 4 + 3] * cuWidth / 4;
}

/// <summary>The block information of a picture, one element per 4x4 pixels, rounded up to whole CTUs.</summary>
internal sealed class CuArray
{
    public readonly CuInfo[] Data;
    /// <summary>Elements per row.</summary>
    public readonly int Stride;
    public readonly int Width, Height;

    public CuArray(int width, int height)
    {
        (Width, Height) = ((width + 63) & ~63, (height + 63) & ~63);
        Stride = Width >> 2;
        Data = new CuInfo[Stride * (Height >> 2)];
    }

    public ref CuInfo At(int x, int y) => ref Data[(x >> 2) + (y >> 2) * Stride];
}

/// <summary>Coefficients of a CTU: one array per plane, blocks one after the other in z-order.</summary>
internal sealed class LcuCoefficients
{
    public readonly short[] Y = new short[64 * 64], U = new short[32 * 32], V = new short[32 * 32];
    public short[] Plane(int plane) => plane == 0 ? Y : plane == 1 ? U : V;
}

/// <summary>Pixels around a CTU: [0] is the corner, then those above it or to its left.</summary>
internal sealed class LcuBorder
{
    public const int Size = 96;
    public readonly byte[] Y = new byte[Size + 1], U = new byte[Size / 2 + 1], V = new byte[Size / 2 + 1];
    public byte[] Plane(int plane) => plane == 0 ? Y : plane == 1 ? U : V;
}

internal sealed class LcuPixels
{
    public readonly byte[] Y = new byte[64 * 64], U = new byte[32 * 32], V = new byte[32 * 32];
    public byte[] Plane(int plane) => plane == 0 ? Y : plane == 1 ? U : V;
}

/// <summary>
/// The working copy of a CTU (lcu_t). The search has one per depth; what does not change during the search (source and border) is shared.
/// </summary>
internal sealed class Lcu(LcuPixels source, LcuBorder top, LcuBorder left)
{
    /// <summary>Elements per row of <see cref="Cu"/>, which has a column to the left and a row above the CTU.</summary>
    public const int CuStride = 17, CuOffset = 18, TopRight = 17 * 17;

    public readonly LcuPixels Source = source, Rec = new();
    public readonly LcuBorder Top = top, Left = left;
    public readonly LcuCoefficients Coeff = new();
    public readonly CuInfo[] Cu = new CuInfo[17 * 17 + 1];

    /// <summary>The block at a position inside the CTU, or (with -1) next to it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref CuInfo At(int x, int y) => ref Cu[CuOffset + (x >> 2) + (y >> 2) * CuStride];
}

internal static class Tables
{
    /// <summary>Position in z-order, in coefficients, of the 4x4 block at x, y.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ZOrder(int x, int y) => Spread(x >> 2) + 2 * Spread(y >> 2) << 4;
    private static int Spread(int v) => v & 1 | (v & 2) << 1 | (v & 4) << 2 | (v & 8) << 3;

    /// <summary>Scan orders of whole blocks: [order][log2 of the size].</summary>
    private static readonly ushort[][][] s_scans = CreateScans(1);
    /// <summary>Scan orders of the 4x4 groups of a block: [order][log2 of the block size].</summary>
    private static readonly ushort[][][] s_groupScans = CreateScans(4);

    public static ushort[] Scan(ScanOrder order, int log2Size) => s_scans[(int)order][log2Size];
    public static ushort[] GroupScan(ScanOrder order, int log2Size) => s_groupScans[(int)order][log2Size];

    private static ushort[][][] CreateScans(int unit)
    {
        var all = new ushort[3][][];
        for (int order = 0; order < 3; order++)
        {
            all[order] = new ushort[6][];
            for (int log2 = 0; log2 < 6; log2++)
            {
                int size = Math.Max(1, (1 << log2) / unit);
                all[order][log2] = unit == 1 && size > 4 ? Grouped((ScanOrder)order, size) : Plain((ScanOrder)order, size, size);
            }
        }
        return all;

        static ushort[] Grouped(ScanOrder order, int size)
        {
            ushort[] groups = Plain(order, size / 4, size / 4), inner = Plain(order, 4, size);
            var scan = new ushort[size * size];
            for (int i = 0; i < groups.Length; i++)
            {
                int start = groups[i] / (size / 4) * 4 * size + groups[i] % (size / 4) * 4;
                for (int j = 0; j < 16; j++) scan[i * 16 + j] = (ushort)(start + inner[j]);
            }
            return scan;
        }

        static ushort[] Plain(ScanOrder order, int size, int stride)
        {
            var scan = new ushort[size * size];
            int n = 0;
            if (order == ScanOrder.Diagonal)
            {
                for (int d = 0; d < 2 * size - 1; d++)
                {
                    for (int x = Math.Max(0, d - size + 1); x <= Math.Min(d, size - 1); x++) scan[n++] = (ushort)((d - x) * stride + x);
                }
                return scan;
            }
            for (int i = 0; i < size; i++)
            {
                for (int j = 0; j < size; j++) scan[n++] = (ushort)(order == ScanOrder.Horizontal ? i * stride + j : j * stride + i);
            }
            return scan;
        }
    }

    /// <summary>Prefix of last_sig_coeff_x/y by position.</summary>
    public static ReadOnlySpan<byte> GroupIndex => [0, 1, 2, 3, 4, 4, 5, 5, 6, 6, 6, 6, 7, 7, 7, 7, 8, 8, 8, 8, 8, 8, 8, 8, 9, 9, 9, 9, 9, 9, 9, 9];
    public static ReadOnlySpan<byte> MinInGroup => [0, 1, 2, 3, 4, 6, 8, 12, 16, 24];

    public static int Log2(int v) => BitOperations.Log2((uint)v);
    public static int CeilLog2(int v) => v <= 1 ? 0 : BitOperations.Log2((uint)v - 1) + 1;
}
