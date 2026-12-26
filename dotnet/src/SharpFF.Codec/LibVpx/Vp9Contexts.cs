// Port of libvpx vp9/encoder/vp9_context_tree.{c,h} and struct TileDataEnc of vp9_encoder.h (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using static SharpFF.Codec.LibVpx.Vp9Const;

namespace SharpFF.Codec.LibVpx;

/// <summary>PICK_MODE_CONTEXT: the decision for a block of one size and place in the partition search, with its coefficients.</summary>
internal sealed class ModeContext
{
    /// <summary>The coefficients of a plane, in one of the three buffers a context has: the first 4x4 unit and their number in the store of the planes.</summary>
    public struct Buffers
    {
        public int First, Units;
    }

    public readonly ModeInfo Mic = new();
    public readonly ModeInfoExt MiExt = new();
    public readonly bool[] ZcoeffBlk;
    /// <summary>[buffer * 3 + plane]: buffer 0 is for the first encoding, 1 for the best mode found, 2 for the search of intra modes.</summary>
    public readonly Buffers[] Coefs = new Buffers[9];
    public readonly int Units;
    public bool IsCoded, Skip, Skippable;
    public int PredPixelReady;
    public Twelve<byte> SkipTxfm;
    public int BestModeIndex, HybridPredDiff, CompPredDiff, SinglePredDiff;
    public Quad<long> BestFilterDiff;
    public int Rate;
    public long Dist, RdCost;
    public Quad<Mv> PredMv;
    public int PredInterpFilter, SumYEobs, SkipRefFrameMask;

    /// <param name="units">4x4 units of the block.</param>
    /// <param name="used">Units of the store that are taken.</param>
    public ModeContext(int units, ref int used)
    {
        Units = Math.Max(units, 4);
        ZcoeffBlk = new bool[Units];
        for (int i = 0; i < Coefs.Length; i++, used += Units) Coefs[i] = new Buffers { First = used, Units = Units };
    }

    public void SwapBuffers(int a, int b, int planes)
    {
        for (int i = 0; i < planes; i++) (Coefs[a * 3 + i], Coefs[b * 3 + i]) = (Coefs[b * 3 + i], Coefs[a * 3 + i]);
    }
}

/// <summary>PC_TREE: a square of the partition search.</summary>
internal sealed class PartitionTree
{
    public int Index, Partitioning;
    public readonly int BlockSize;
    public readonly ModeContext None;
    public readonly ModeContext[] Horizontal, Vertical;
    /// <summary>The four quarters; an 8x8 block has one context for its 4x4 blocks instead.</summary>
    public readonly PartitionTree[] Split = [];
    public readonly ModeContext? LeafSplit;
    public Mv Mv;

    public PartitionTree(int bsize, ref int used)
    {
        BlockSize = bsize;
        int units = Vp9EncTables.Num4x4BlocksWideLookup[bsize] * Vp9EncTables.Num4x4BlocksHighLookup[bsize];
        None = new ModeContext(units, ref used);
        if (bsize == Block8x8)
        {
            Horizontal = [new ModeContext(units / 2, ref used)];
            Vertical = [new ModeContext(units / 2, ref used)];
            LeafSplit = new ModeContext(1, ref used);
            return;
        }
        Horizontal = [new ModeContext(units / 2, ref used), new ModeContext(units / 2, ref used)];
        Vertical = [new ModeContext(units / 2, ref used), new ModeContext(units / 2, ref used)];
        Split = new PartitionTree[4];
        for (int i = 0; i < 4; i++) Split[i] = new PartitionTree(bsize - 3, ref used);
    }
}

/// <summary>TOKENEXTRA: a coefficient token, the context its probabilities come from, and its extra bits with the sign.</summary>
internal struct Token(int context, int token, int extra)
{
    /// <summary>EOSB_TOKEN: the end of a block.</summary>
    public const byte EndOfBlock = 127;
    public ushort Context = (ushort)context;
    public byte Value = (byte)token;
    public int Extra = extra;
}

/// <summary>TileDataEnc.</summary>
internal sealed class Vp9TileData
{
    public const int MaxModes = 30;

    public TileInfo Tile;
    public readonly int[] ThreshFreqFact = new int[BlockSizes * MaxModes], ThreshFreqFactPrev = new int[BlockSizes * MaxModes];
    public readonly sbyte[] ModeMap = new sbyte[BlockSizes * MaxModes];
    /// <summary>Thresholds of each row of superblocks: rows are independent with row multi-threading.</summary>
    public int[] RowThreshFreqFact = [];
    public Token[] Tokens = [];
    /// <summary>First token and number of tokens of every row of superblocks.</summary>
    public (int Start, int Count)[] TokenRows = [];

    /// <summary>get_token_alloc: room for the tokens of some rows of macroblocks.</summary>
    public static int TokenAlloc(int mbRows, int mbCols) => ((mbRows + 3) & ~3) * ((mbCols + 3) & ~3) * (16 * 16 * 3 + 4);

    public int TokenStart(int miRow) => TokenAlloc((miRow - Tile.MiRowStart) >> 1, (Tile.MiColEnd - Tile.MiColStart + 1) >> 1);

    public void AllocateTokens()
    {
        int size = TokenAlloc((Tile.MiRowEnd - Tile.MiRowStart + 1) >> 1, (Tile.MiColEnd - Tile.MiColStart + 1) >> 1), rows = (Tile.MiRowEnd - Tile.MiRowStart + 7) >> 3;
        if (Tokens.Length < size) Tokens = new Token[size];
        if (TokenRows.Length < rows) TokenRows = new (int, int)[rows];
    }
}
