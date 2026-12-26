// Port of kvazaar src/encoderstate.h, src/encoder_state-ctors_dtors.c and src/encoder_state-geometry.c (BSD-3-Clause; Copyright (c) 2021, Tampere University,
// ITU/ISO/IEC, project contributors). See licences/kvazaar.txt.
using SharpFF.Util;

namespace SharpFF.Codec.Kvazaar;

/// <summary>Statistics of a CTU for rate control.</summary>
internal struct LcuStats
{
    public uint Bits, Pixels;
    public double Weight, OriginalWeight, Lambda, Alpha, Beta, Distortion;
    public int IntraCost;
    public sbyte Qp;
    public bool Skipped;
}

/// <summary>A frame that is being encoded (encoder_state_config_frame_t). There are as many as C encodes at the same time.</summary>
internal sealed class FrameState
{
    public double Lambda;
    public int Num = -1, Poc, GopOffset, IrapPoc, Qp;
    public readonly ReferenceList Refs;
    /// <summary>L0 and L1: indexes into <see cref="Refs"/>, 255 = none.</summary>
    public readonly byte[][] RefLists = [new byte[CodedPicture.MaxReferences], new byte[CodedPicture.MaxReferences]];
    public readonly int[] RefCounts = new int[2];
    public bool IsIrap, Prepared, Done = true, FirstNal;
    public NalType NalType;
    public SliceType SliceType;
    /// <summary>Bits of the stream, the GOP and the frame so far.</summary>
    public ulong TotalBits, GopBits, FrameBits;
    public double GopTargetBits, PictureTargetBits;
    public double Alpha = 3.2003, Beta = -1.367;
    /// <summary>Bytes of the last frame that this state encoded.</summary>
    public uint StreamLength;
    public readonly LcuStats[] Stats;
    public FrameState Previous = null!, PreviousOfLayer = null!;
    public readonly double[] AqOffsets, CPara, KPara;
    /// <summary>Whether blocks can have a QP of their own (max_qp_delta_depth, which is 0 or -1).</summary>
    public bool HasQpDeltas = true;
    public double IntraCost, RemainingWeight, IntraBitsLeft;
    public sbyte[]? Roi;
    public int RoiWidth, RoiHeight;

    public Picture? Source;
    public CodedPicture? Rec;
    public readonly BitStream Stream = new();

    public FrameState(EncoderControl control, PicturePool pool)
    {
        Refs = new ReferenceList(pool);
        Qp = control.Config.Qp;
        int count = control.LcuCount;
        (Stats, AqOffsets, CPara, KPara) = (new LcuStats[count], new double[count], new double[count], new double[count]);
        for (int i = 0; i < count; i++)
            Stats[i].Pixels = (uint)(Math.Min(control.Config.Width - i % control.WidthInLcu * 64, 64) * Math.Min(control.Config.Height - i / control.WidthInLcu * 64, 64));
    }
}

/// <summary>A tile of the picture, or the whole picture without tiles.</summary>
internal sealed class Tile
{
    public readonly int Id, X, Y, Width, Height, WidthInLcu, HeightInLcu, FirstTs;
    /// <summary>The bottom row and right column of every CTU before deblocking, which intra prediction reads.</summary>
    public readonly TileBorders SearchBorders;
    /// <summary>Those after deblocking and before SAO.</summary>
    public readonly TileBorders SaoBorders;
    public readonly SaoInfo[] SaoLuma, SaoChroma;

    public int LcuX => X >> 6;
    public int LcuY => Y >> 6;

    public Tile(EncoderControl control, int id, int lcuX, int lcuY, int widthInLcu, int heightInLcu)
    {
        (Id, X, Y, WidthInLcu, HeightInLcu) = (id, lcuX * 64, lcuY * 64, widthInLcu, heightInLcu);
        Width = Math.Min(widthInLcu * 64, control.Width - X);
        Height = Math.Min(heightInLcu * 64, control.Height - Y);
        FirstTs = control.RsToTs[lcuX + lcuY * control.WidthInLcu];
        SearchBorders = new TileBorders(widthInLcu, heightInLcu);
        SaoBorders = new TileBorders(widthInLcu, heightInLcu);
        SaoLuma = new SaoInfo[widthInLcu * heightInLcu];
        SaoChroma = new SaoInfo[widthInLcu * heightInLcu];
    }
}

/// <summary>Rows and columns of pixels per plane: Rows[plane][x + row of CTUs * RowStride], Columns[plane][y + column of CTUs * ColumnStride].</summary>
internal sealed class TileBorders
{
    private readonly int _width, _height;
    public readonly byte[][] Rows, Columns;

    public TileBorders(int widthInLcu, int heightInLcu)
    {
        (_width, _height) = (widthInLcu * 64, heightInLcu * 64);
        // Longer than needed for loading vectors.
        int size = widthInLcu * heightInLcu * 64;
        Rows = [new byte[size + 64], new byte[size / 2 + 64], new byte[size / 2 + 64]];
        Columns = [new byte[size + 64], new byte[size / 2 + 64], new byte[size / 2 + 64]];
    }

    public int RowStride(int plane) => plane == 0 ? _width : _width / 2;
    public int ColumnStride(int plane) => plane == 0 ? _height : _height / 2;
}

/// <summary>Start and end (inclusive) of a slice in tile scan and raster scan.</summary>
internal sealed record SliceRange(int StartTs, int EndTs, int StartRs, int EndRs);

/// <summary>A CTU in the order of encoding. Coordinates are relative to the tile.</summary>
internal sealed class LcuPosition
{
    public int Id, Index, X, Y, Px, Py, Width, Height;
    /// <summary>Whether there is a neighbour that belongs to the same slice and tile.</summary>
    public bool Above, Below, Left, Right;
    /// <summary>At the edge of the slice or tile.</summary>
    public bool FirstRow, LastRow, FirstColumn, LastColumn;
}

internal enum NodeType : byte { Main, Slice, Tile, Row }

/// <summary>
/// The tree of slices, tiles and rows of wavefront processing (encoder_state_t). The leaves encode CTUs into streams of their own, which the
/// parents join.
/// </summary>
internal sealed class StateNode
{
    public readonly NodeType Type;
    public readonly StateNode? Parent;
    public readonly Tile Tile;
    public readonly SliceRange Slice;
    /// <summary>Row of CTUs in the tile.</summary>
    public readonly int Row;
    public readonly List<StateNode> Children = [];
    public readonly LcuPosition[] Lcus = [];
    public readonly BitStream Stream = new();

    public Cabac Cabac;
    public int Qp, LastQp;
    public double Lambda, LambdaSqrt;
    public bool MustCodeQpDelta;

    public bool IsLeaf => Children.Count == 0;

    public StateNode(EncoderControl control) : this(control, NodeType.Main, null,
        new Tile(control, 0, 0, 0, control.WidthInLcu, control.HeightInLcu), Range(control, 0, control.LcuCount - 1), 0)
    {
    }

    private static SliceRange Range(EncoderControl c, int start, int end) => new(start, end, c.TsToRs[start], c.TsToRs[end]);

    private static bool SliceStarts(EncoderControl c, int ts) => ts == 0 || c.SliceAddresses.Contains(ts);
    private static bool SliceEnds(EncoderControl c, int ts) => ts == c.LcuCount - 1 || c.SliceAddresses.Contains(ts + 1);
    private static bool TileStarts(EncoderControl c, int ts) => ts == 0 || c.TileIds[ts - 1] != c.TileIds[ts];
    private static bool TileEnds(EncoderControl c, int ts) => ts == c.LcuCount - 1 || c.TileIds[ts + 1] != c.TileIds[ts];

    private StateNode(EncoderControl control, NodeType type, StateNode? parent, Tile tile, SliceRange slice, int row)
    {
        (Type, Parent, Tile, Slice, Row) = (type, parent, tile, slice, row);
        Cabac.Stream = Stream;
        bool rows = false, slices = false, tiles = false, wpp = control.Config.Wpp;
        int start = 0, end = 0, tileLcus = tile.WidthInLcu * tile.HeightInLcu;
        switch (type)
        {
            case NodeType.Main:
                slices = tiles = true;
                end = tileLcus;
                break;
            case NodeType.Slice:
                tiles = parent!.Type != NodeType.Tile;
                (start, end) = (slice.StartTs, slice.EndTs + 1);
                rows = wpp && (end - start) / tile.WidthInLcu > 1;
                break;
            case NodeType.Tile:
                slices = parent!.Type != NodeType.Slice;
                (start, end) = (tile.FirstTs, tile.FirstTs + tileLcus);
                rows = wpp && tile.HeightInLcu > 1;
                break;
        }

        for (int first = start; first < end && (slices || tiles);)
        {
            int sliceEnd = first, tileEnd = first;
            bool tileHere = tiles && TileStarts(control, first), sliceHere = slices && SliceStarts(control, first);
            while (sliceHere && !SliceEnds(control, sliceEnd)) sliceEnd++;
            while (tileHere && !TileEnds(control, tileEnd)) tileEnd++;
            if (sliceHere && (!tileHere || sliceEnd >= tileEnd)) Children.Add(new StateNode(control, NodeType.Slice, this, tile, Range(control, first, sliceEnd), row));
            else if (tileHere)
            {
                int id = control.TileIds[first], columns = control.Config.TileColumns, tx = id % columns, ty = id / columns;
                int x = control.ColumnBoundaries[tx], y = control.RowBoundaries[ty];
                var child = new Tile(control, id, x, y, control.ColumnBoundaries[tx + 1] - x, control.RowBoundaries[ty + 1] - y);
                Children.Add(new StateNode(control, NodeType.Tile, this, child, slice, row));
            }
            first = Math.Max(sliceEnd, tileEnd) + 1;
        }

        if (rows && Children.Count == 0)
        {
            int firstRow = int.MaxValue, lastRow = 0;
            for (int i = start; i < end; i++)
            {
                firstRow = Math.Min(firstRow, control.TsToRs[i] / control.WidthInLcu);
                lastRow = Math.Max(lastRow, control.TsToRs[i] / control.WidthInLcu);
            }
            if (control.TsToRs[start] % control.WidthInLcu != tile.LcuX && lastRow > firstRow)
                throw Invalid("The first CTU of a slice is not at the edge of the tile, and the slice has more than one row.");
            for (int i = 0; i <= lastRow - firstRow; i++) Children.Add(new StateNode(control, NodeType.Row, this, tile, slice, i));
        }

        if (type == NodeType.Tile && (tile.FirstTs < slice.StartTs || tile.FirstTs + tileLcus - 1 > slice.EndTs)) throw Invalid("A tile is not inside its slice.");
        if (type == NodeType.Slice && (slice.StartTs < tile.FirstTs || slice.EndTs > tile.FirstTs + tileLcus - 1)) throw Invalid("A slice is not inside its tile.");
        if (IsLeaf) Lcus = CreateLcus(control);
        else if (Children[0].Type == NodeType.Row) LinkRows();
    }

    private static SharpFFException Invalid(string message) => new(ErrorCode.InvalidArgument, message);

    private LcuPosition[] CreateLcus(EncoderControl control)
    {
        int width = Tile.WidthInLcu, picture = control.WidthInLcu;
        int start = Math.Max(0, Slice.StartTs - Tile.FirstTs), end = Math.Min(width * Tile.HeightInLcu, Slice.EndTs - Tile.FirstTs + 1);
        if (Type == NodeType.Row) (start, end) = (Math.Max(start, Row * width), Math.Min(end, (Row + 1) * width));
        var lcus = new LcuPosition[Math.Max(0, end - start)];
        for (int i = 0; i < lcus.Length; i++)
        {
            int id = start + i, x = id % width, y = id / width, rs = control.TsToRs[Tile.FirstTs + id], row = rs / picture, column = rs % picture;
            var lcu = new LcuPosition
            {
                Id = id, Index = i, X = x, Y = y, Px = x * 64, Py = y * 64,
                Width = Math.Min(64, control.Width - (Tile.X + x * 64)),
                Height = Math.Min(64, control.Height - (Tile.Y + y * 64)),
                FirstRow = row == Tile.LcuY || row == Slice.StartRs / picture || rs - picture < Slice.StartRs,
                LastRow = row == Tile.LcuY + Tile.HeightInLcu - 1 || row == Slice.EndRs / picture || rs + picture > Slice.EndRs,
                FirstColumn = column == Tile.LcuX || rs == Slice.StartRs,
                LastColumn = column == Tile.LcuX + Tile.WidthInLcu - 1 || rs == Slice.EndRs,
            };
            lcus[i] = lcu;
            if (!lcu.FirstColumn)
            {
                lcu.Left = true;
                lcus[i - 1].Right = true;
            }
            if (!lcu.FirstRow && Type != NodeType.Row)
            {
                lcu.Above = true;
                lcus[i - width].Below = true;
            }
        }
        return lcus;
    }

    private void LinkRows()
    {
        for (int i = 1; i < Children.Count; i++)
        {
            foreach (LcuPosition lcu in Children[i].Lcus)
            {
                if (lcu.FirstRow) continue;
                lcu.Above = true;
                foreach (LcuPosition above in Children[i - 1].Lcus) above.Below |= above.X == lcu.X;
            }
        }
    }
}
