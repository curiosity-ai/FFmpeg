// Port of openh264 codec/encoder/core/inc/{svc_enc_macroblock,mb_cache,picture}.h and codec/common/inc/wels_common_defs.h
// (BSD-2-Clause; Copyright (c) 2013, Cisco Systems). See licences/openh264.txt.
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.OpenH264;

/// <summary>A motion vector in quarter pixels, packed so that it compares and copies as one integer.</summary>
internal readonly struct Mv(int bits)
{
    public readonly int Bits = bits;

    public Mv(int x, int y) : this((x & 0xffff) | (y << 16)) { }

    public int X => (short)Bits;
    public int Y => Bits >> 16;

    public static Mv operator -(Mv a, Mv b) => new(a.X - b.X, a.Y - b.Y);
}

[InlineArray(16)]
internal struct Mv16
{
    private Mv _first;
}

[InlineArray(24)]
internal struct Counts24
{
    private sbyte _first;
}

[InlineArray(8)]
internal struct Modes8
{
    private sbyte _first;
}

/// <summary>Macroblock types; bits so that groups can be tested with a mask.</summary>
internal static class MbType
{
    public const int Intra4x4 = 1, Intra16x16 = 2, Inter16x16 = 8, Inter16x8 = 0x10, Inter8x16 = 0x20, Inter8x8 = 0x40, Skip = 0x100,
        Background = 0x10000;

    public const int IntraMask = Intra4x4 | Intra16x16;

    /// <summary>Background is not in it: it only exists until the macroblock is written, as skip.</summary>
    public const int InterMask = Inter16x16 | Inter16x8 | Inter8x16 | Inter8x8 | Skip;
}

/// <summary>Bits of <see cref="Mb.Neighbours"/>.</summary>
internal static class Neighbour
{
    public const int Left = 1, Top = 2, TopRight = 4, TopLeft = 8;
}

/// <summary>What stays known of a macroblock for its neighbours, the loop filter and the next picture.</summary>
internal sealed class Mb
{
    public int Type;
    public int Index, X, Y;
    public int Slice;
    public int Neighbours;
    public int Cbp;
    /// <summary>Bit 0: luma DC of Intra16x16, bits 1 and 2: chroma DC have coefficients (CABAC contexts).</summary>
    public int CbpDc;
    public int LumaQp, ChromaQp, LumaDeltaQp;
    public int ChromaMode;
    public int Sad;
    public Mv Mv16x16;
    /// <summary>Per 4x4 block in raster order.</summary>
    public Mv16 Mvs;
    public Mv16 Mvds;
    /// <summary>Coefficients per 4x4 block: 16 luma in raster order, then two rows of [Cb Cb Cr Cr].</summary>
    public Counts24 Counts;
    /// <summary>The Intra4x4 modes a neighbour needs: bottom row [0..3], right column [4..6].</summary>
    public Modes8 Modes;

    public bool IsIntra => (Type & MbType.IntraMask) != 0;
}

/// <summary>A 4:2:0 picture with a border of 32 luma pixels, all planes in one array.</summary>
internal sealed class Picture
{
    public const int Border = 32;

    public readonly byte[] Data;
    public readonly int Stride, StrideUv;
    /// <summary>Offsets of the first pixel of Y, Cb and Cr.</summary>
    public readonly int Y, U, V;
    public readonly int Width, Height;

    public bool IsIntra;

    // Per macroblock, only used in reconstructed pictures.
    public readonly int[] MbTypes;
    public readonly byte[] MbQp;
    public readonly Mv[] Mvs;
    public readonly int[] SkipSad;

    public Picture(int width, int height)
    {
        Width = width;
        Height = height;
        Stride = (width + 2 * Border + 31) & ~31;
        StrideUv = ((width >> 1) + Border + 15) & ~15;
        int luma = Stride * (height + 2 * Border);
        int chroma = StrideUv * ((height >> 1) + Border);
        // Kernels may read a few pixels more than they need after the last row.
        Data = new byte[luma + 2 * chroma + 64];
        Y = Border * Stride + Border;
        U = luma + (Border / 2) * StrideUv + Border / 2;
        V = U + chroma;
        int mbs = (width >> 4) * (height >> 4);
        MbTypes = new int[mbs];
        MbQp = new byte[mbs];
        Mvs = new Mv[mbs];
        SkipSad = new int[mbs];
    }

    /// <summary>Repeats the edge pixels into the border, for motion vectors that point outside.</summary>
    public void ExtendBorders()
    {
        Extend(Y, Stride, Width, Height, Border);
        Extend(U, StrideUv, Width >> 1, Height >> 1, Border / 2);
        Extend(V, StrideUv, Width >> 1, Height >> 1, Border / 2);
    }

    private void Extend(int origin, int stride, int width, int height, int border)
    {
        for (int y = 0, o = origin; y < height; y++, o += stride)
        {
            Data.AsSpan(o - border, border).Fill(Data[o]);
            Data.AsSpan(o + width, border).Fill(Data[o + width - 1]);
        }
        int row = width + 2 * border;
        var top = Data.AsSpan(origin - border, row);
        var bottom = Data.AsSpan(origin - border + (height - 1) * stride, row);
        for (int y = 1; y <= border; y++)
        {
            top.CopyTo(Data.AsSpan(origin - border - y * stride, row));
            bottom.CopyTo(Data.AsSpan(origin - border + (height - 1 + y) * stride, row));
        }
    }
}
