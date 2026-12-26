// Port of libavcodec/cbs_apv.c, cbs_apv_syntax_template.c and apv.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Apv;

/// <summary>PBU types (section 5.3.3).</summary>
public static class ApvUnit
{
    public const int PrimaryFrame = 1, NonPrimaryFrame = 2, PreviewFrame = 25, DepthFrame = 26, AlphaFrame = 27, AccessUnitInformation = 65, Metadata = 66, Filler = 67;

    public static bool IsFrame(int type) => type is PrimaryFrame or NonPrimaryFrame or >= PreviewFrame and <= AlphaFrame;
}

/// <summary>frame_header() of an APV frame and the places of its tiles.</summary>
public sealed class ApvFrameHeader
{
    public const uint Signature = 0x61507631;
    private const int MaxTileCols = 20, MaxTileRows = 20;

    public int Profile, Level, Band, Width, Height, ChromaFormat, BitDepth, CaptureTimeDistance;
    public bool ColorDescription, FullRange;
    public int ColorPrimaries, TransferCharacteristics, MatrixCoefficients;
    /// <summary>[component * 64 + x * 8 + y] with the index order of the C code.</summary>
    internal readonly byte[] QMatrix = new byte[4 * 64];
    internal int TileWidth, TileHeight;
    internal int Components, TileCols, TileRows;
    /// <summary>[tile * 4 + component]; offsets count from the start of the unit.</summary>
    internal readonly int[] TileOffset = new int[MaxTileCols * MaxTileRows * 4], TileSize = new int[MaxTileCols * MaxTileRows * 4];
    internal readonly byte[] TileQp = new byte[MaxTileCols * MaxTileRows * 4];

    private static SharpFFException Bad(string what) => SharpFFException.InvalidData($"APV: invalid {what}");

    /// <summary>
    /// cbs_apv_split_fragment for the unit at the start of <paramref name="rest"/>, which moves on to the next one. The access unit
    /// starts with its signature.
    /// </summary>
    public static ReadOnlySpan<byte> NextUnit(ref ReadOnlySpan<byte> rest, out int type)
    {
        if (rest.Length < 8) throw Bad("PBU: fragment too short");
        uint size = BinaryPrimitives.ReadUInt32BigEndian(rest);
        if (size < 8 || size > rest.Length - 4) throw Bad("PBU size");
        var unit = rest.Slice(4, (int)size);
        type = unit[0];
        if (unit[3] != 0) throw Bad("PBU header");
        rest = rest[(int)(4 + size)..];
        return unit;
    }

    /// <summary>Skips the signature and checks the sizes of all units.</summary>
    public static ReadOnlySpan<byte> Open(ReadOnlySpan<byte> accessUnit)
    {
        if (accessUnit.IsEmpty) return default;
        if (accessUnit.Length < 4 || BinaryPrimitives.ReadUInt32BigEndian(accessUnit) != Signature) throw Bad("access unit: bad signature");
        var rest = accessUnit[4..];
        while (!rest.IsEmpty) NextUnit(ref rest, out _);
        return accessUnit[4..];
    }

    /// <summary>cbs_apv_read_frame.</summary>
    public void Read(ReadOnlySpan<byte> unit)
    {
        var br = new BitReader(unit);
        br.Skip(32); // pbu_header
        Profile = (int)br.Read(8);
        Level = (int)br.Read(8);
        Band = (int)br.Read(3);
        if (br.Read(5) != 0) throw Bad("reserved bits");
        Width = (int)br.Read(24);
        Height = (int)br.Read(24);
        if (Width == 0 || Height == 0) throw Bad("frame size");
        ChromaFormat = (int)br.Read(4);
        if (ChromaFormat is 1 or > 4) throw Bad("chroma_format_idc");
        BitDepth = (int)br.Read(4) + 8;
        if (BitDepth is < 10 or > 16) throw Bad("bit depth");
        CaptureTimeDistance = (int)br.Read(8);
        if (br.Read(16) != 0) throw Bad("reserved bits");

        ColorDescription = br.ReadBit();
        (ColorPrimaries, TransferCharacteristics, MatrixCoefficients, FullRange) = (2, 2, 2, false);
        if (ColorDescription)
        {
            ColorPrimaries = (int)br.Read(8);
            TransferCharacteristics = (int)br.Read(8);
            MatrixCoefficients = (int)br.Read(8);
            FullRange = br.ReadBit();
        }
        Components = ChromaFormat switch { 0 => 1, 4 => 4, _ => 3 };
        if (br.ReadBit())
        {
            for (int c = 0; c < Components; c++)
                for (int y = 0; y < 8; y++)
                    for (int x = 0; x < 8; x++)
                        if ((QMatrix[c * 64 + x * 8 + y] = (byte)br.Read(8)) == 0) throw Bad("quantisation matrix");
        }
        else QMatrix.AsSpan().Fill(16);

        int mbWidth = (Width + 15) / 16, mbHeight = (Height + 15) / 16;
        TileWidth = (int)br.Read(20);
        TileHeight = (int)br.Read(20);
        if (TileWidth < (mbWidth + MaxTileCols - 1) / MaxTileCols || TileHeight < (mbHeight + MaxTileRows - 1) / MaxTileRows) throw Bad("tile size");
        bool sizes = br.ReadBit();
        TileCols = (mbWidth + TileWidth - 1) / TileWidth;
        TileRows = (mbHeight + TileHeight - 1) / TileHeight;
        int tiles = TileCols * TileRows;
        if (sizes)
            for (int i = 0; i < tiles; i++)
                if (br.Read(32) < 10) throw Bad("tile size");
        if (br.Read(8) != 0) throw Bad("reserved bits");
        while ((br.Position & 7) != 0)
            if (br.ReadBit()) throw Bad("alignment");
        if (br.BitsLeft < 0) throw Bad("frame header: truncated");

        var d = unit[(br.Position >> 3)..];
        int headerSize = 4 + Components * 5 + 1;
        for (int t = 0; t < tiles; t++)
        {
            if (d.Length < 4 + headerSize) throw Bad("tile: truncated");
            uint size = BinaryPrimitives.ReadUInt32BigEndian(d);
            d = d[4..];
            if (size is < 10 or > int.MaxValue || size < headerSize || BinaryPrimitives.ReadUInt16BigEndian(d) != headerSize || BinaryPrimitives.ReadUInt16BigEndian(d[2..]) != t)
                throw Bad("tile header");
            uint remaining = size - (uint)headerSize;
            var qp = d.Slice(4 + 4 * Components, Components + 1);
            var data = d[headerSize..];
            for (int c = 0; c < Components; c++)
            {
                uint n = BinaryPrimitives.ReadUInt32BigEndian(d[(4 + 4 * c)..]);
                if (n == 0 || n > remaining || qp[c] > 3 + BitDepth * 6) throw Bad("tile header");
                if (n > data.Length) throw Bad("tile: truncated");
                remaining -= n;
                (TileOffset[t * 4 + c], TileSize[t * 4 + c], TileQp[t * 4 + c]) = (unit.Length - data.Length, (int)n, qp[c]);
                data = data[(int)n..];
            }
            if (qp[Components] != 0) throw Bad("reserved bits");
            if (remaining > data.Length) throw Bad("tile: truncated");
            d = data[(int)remaining..];
        }
    }
}
