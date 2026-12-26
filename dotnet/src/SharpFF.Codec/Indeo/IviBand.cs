// Port of libavcodec/ivi.h and of the setup and codebooks of ivi.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Indeo;

/// <summary>A codebook: every row has codes that begin with as many ones as its number, a zero except in the last row, and some extra bits.</summary>
internal sealed class IviCodebook
{
    public const int Bits = 13;

    /// <summary>For the next bits the symbol * 16 + the length of the code, or 0 for no code.</summary>
    public readonly ushort[] Table = new ushort[1 << Bits];
    private byte[] _rows = [];

    public static readonly IviCodebook[] MacroBlock = Predefined(IviTables.MacroBlockCodes), Block = Predefined(IviTables.BlockCodes);

    private delegate ReadOnlySpan<byte> Rows(int i);

    private static IviCodebook[] Predefined(Rows rows)
    {
        var all = new IviCodebook[8];
        for (int i = 0; i < 8; i++)
        {
            all[i] = new();
            all[i].Set(rows(i));
        }
        return all;
    }

    /// <summary>ivi_create_huff_from_desc.</summary>
    /// <param name="rows">The number of extra bits of each row.</param>
    public void Set(ReadOnlySpan<byte> rows)
    {
        if (rows.SequenceEqual(_rows)) return;
        _rows = [];
        Array.Clear(Table);
        int symbol = 0;
        for (int row = 0; row < rows.Length; row++)
        {
            int extra = rows[row], prefix = row + (row < rows.Length - 1 ? 1 : 0), length = prefix + extra;
            for (int i = 0; i < 1 << extra && symbol < 256; i++, symbol++)
            {
                if (length > Bits) throw SharpFFException.InvalidData("Error while initializing custom vlc table!");
                // The most significant one of the extra bits comes first
                int code = (1 << row) - 1 | Reverse(i, extra) << prefix, used = Math.Max(length, 1);
                for (; code < Table.Length; code += 1 << used) Table[code] = (ushort)(symbol << 4 | used);
            }
        }
        _rows = rows.ToArray();
    }

    private static int Reverse(int v, int bits)
    {
        int r = 0;
        for (; bits > 0; bits--, v >>= 1) r = r << 1 | v & 1;
        return r;
    }
}

/// <summary>A choice of codebooks of the stream: a predefined one or its own.</summary>
internal struct IviCodebookChoice
{
    public IviCodebook? Selected;
    private IviCodebook? _custom;

    /// <summary>ff_ivi_dec_huff_desc.</summary>
    public void Read(ref BitReaderLE r, bool coded, IviCodebook[] predefined)
    {
        int index = coded ? (int)r.Read(3) : -1;
        if (index != 7)
        {
            Selected = predefined[index < 0 ? 7 : index];
            return;
        }
        Span<byte> rows = stackalloc byte[15];
        rows = rows[..(int)r.Read(4)];
        if (rows.IsEmpty) throw SharpFFException.InvalidData("Empty custom Huffman table!");
        foreach (ref byte v in rows) v = (byte)r.Read(4);
        (_custom ??= new()).Set(rows);
        Selected = _custom;
    }
}

internal struct IviMacroBlock
{
    public short X, Y;
    /// <summary>The place in the buffer of the band.</summary>
    public int Position;
    /// <summary>0 for intra blocks, 1-3 for the first, second and both references.</summary>
    public byte Type;
    /// <summary>One bit for each block with coefficients.</summary>
    public byte Coded;
    public sbyte QuantDelta, VectorX, VectorY, SecondX, SecondY;
}

internal sealed class IviTile
{
    public int X, Y, Width, Height, MacroBlockSize;
    public IviMacroBlock[] MacroBlocks = [];
    /// <summary>The tile of the first band of luma, from which others can inherit.</summary>
    public IviTile? Reference;

    public static int Count(int width, int height, int size) => (width + size - 1) / size * ((height + size - 1) / size);

    public bool HasBlocksOf(int size) => MacroBlocks.Length == Count(Width, Height, size);
}

/// <summary>What the header of a band says, and those before it that it does not repeat.</summary>
internal struct IviBandHeader
{
    public int MacroBlockSize, BlockSize;
    /// <summary>1 if vectors have a fractional bit.</summary>
    public int HalfVectors;
    public bool IsEmpty, InheritsVectors, InheritsQuant, HasQuantDeltas;
    public int Quant, QuantMatrix;
    public bool HasTransform;
    public IviTransformType Transform;
    /// <summary>The transform is one that has the DC coefficient of the block before added.</summary>
    public bool PredictsDc;
    public byte[]? Scan;
    public int RunValueMap, Corrections;
}

/// <summary>A wavelet band of a plane, or all of it.</summary>
internal sealed class IviBand(int plane, int number, int width, int height)
{
    /// <summary>More than a row of 8 samples that begins at the last block.</summary>
    private const int Padding = 16;

    public readonly int Plane = plane, Number = number, Width = width, Height = height;
    /// <summary>Whole macroblocks.</summary>
    public readonly int Pitch = Align(width, plane), AlignedHeight = Align(height, plane);
    public IviBandHeader Header;
    /// <summary>Pairs of symbols whose meaning is exchanged.</summary>
    public readonly byte[] Corrections = new byte[61 * 2];
    public IviCodebookChoice Codebook;
    public IviTile[] Tiles = [];
    private readonly short[]?[] _buffers = new short[4][];
    /// <summary>The current picture and the ones that it refers to.</summary>
    public short[]? Current, Reference, SecondReference;

    public int Size => Pitch * AlignedHeight;

    private static int Align(int v, int plane) => plane == 0 ? v + 15 & ~15 : v + 7 & ~7;

    public short[] Buffer(int i) => _buffers[i] ??= new short[Size + Padding];
}

internal sealed class IviPlane
{
    public readonly int Width, Height;
    public readonly IviBand[] Bands;

    public IviPlane(int plane, int width, int height, int bands)
    {
        (Width, Height, Bands) = (width, height, new IviBand[bands]);
        if (bands > 1) (width, height) = (width + 1 >> 1, height + 1 >> 1);
        for (int i = 0; i < bands; i++) Bands[i] = new(plane, i, width, height);
    }
}

/// <summary>The layout of the pictures; new buffers are needed when it changes.</summary>
internal readonly record struct IviLayout(int Width, int Height, int TileWidth, int TileHeight, int LumaBands, int ChromaBands)
{
    public bool IsScalable => LumaBands != 1 || ChromaBands != 1;
}
