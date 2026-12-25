// Port of openh264 codec/encoder/core/inc/{slice,mb_cache}.h (BSD-2-Clause; Copyright (c) 2013, Cisco Systems).
// See licences/openh264.txt.
namespace FFmpeg.Codec.OpenH264;

/// <summary>Working state of the macroblock being coded, with the neighbours' values around it.</summary>
internal sealed class MbCache
{
    public const sbyte NotAvailable = -2, NotInList = -1;

    // 6 wide, the macroblock's 4x4 blocks start at 7; row 0 and column 0 belong to the neighbours.
    public readonly Mv[] Mvs = new Mv[30];
    public readonly sbyte[] Refs = new sbyte[30];

    // 8 wide: luma from 9, Cb from 14, Cr from 38.
    public readonly sbyte[] Counts = new sbyte[48];
    public readonly sbyte[] Modes = new sbyte[48];

    /// <summary>SAD of the neighbours: top left, top, top right, left.</summary>
    public readonly int[] Sad = new int[4];
    public readonly int[] SkipSad = new int[4];
    public readonly bool[] IsSkip = new bool[4];

    /// <summary>Predictors of the coded partitions.</summary>
    public readonly Mv[] Mvps = new Mv[16];

    /// <summary>The source without gaps between the rows: luma, luma as two columns 8 wide, Cb and Cr at 64.</summary>
    public readonly byte[] SourceY = new byte[256], SourceColumns = new byte[256], SourceUv = new byte[128];

    /// <summary>Two luma predictions of 256 bytes that change places while modes are compared.</summary>
    public readonly byte[] PredY0 = new byte[256], PredY1 = new byte[256];
    public byte[] PredY;
    /// <summary>Cb, then Cr at 64. The second one is only used to compare intra modes.</summary>
    public readonly byte[] PredUv0 = new byte[128], PredUv1 = new byte[128];
    /// <summary>The skip candidate: Y, Cb at 256, Cr at 320.</summary>
    public readonly byte[] Skip = new byte[384];
    /// <summary>Residual and dequantised coefficients: 16 luma, 4 Cb, 4 Cr blocks in coding order, each in raster order.</summary>
    public readonly short[] Coefs = new short[384];
    /// <summary>Quantised levels in zigzag order, same block order.</summary>
    public readonly short[] Levels = new short[384];
    public readonly short[] LumaDc = new short[16];
    public readonly short[] ChromaDc = new short[8];

    public int NeighbourIntra;
    public int LumaMode, ChromaMode;
    public readonly bool[] ModePredicted = new bool[16];
    public readonly byte[] ModeRemaining = new byte[16];

    public int RefMbType;
    public bool Collocated;

    public MbCache()
    {
        PredY = PredY0;
    }
}

/// <summary>One slice of the picture being coded.</summary>
internal sealed class Slice(MbCache cache)
{
    public int FirstMb, MbCount;
    public bool IsIntra;
    public readonly MbCache Cache = cache;

    /// <summary>Space the reference has for the slice; a macroblock is coded again with a higher QP when it runs out.</summary>
    public int Capacity;
    public BitWriter Bits;
    public CabacWriter Cabac;
    public readonly byte[] Contexts = new byte[CabacWriter.ContextCount];

    public int SkipRun;
    /// <summary>QP of the macroblock before, which the next one is coded relative to.</summary>
    public int LastQp;

    // Rate control: the group of macroblocks inside the slice, sums over the slice and over the group.
    public int Gom;
    public int CalculatedQp;
    public int TotalQp, TotalMbs;
    public int TargetBits, FrameBits;
    public int GomBits, GomTargetBits;
    public int BitPosition;
}
