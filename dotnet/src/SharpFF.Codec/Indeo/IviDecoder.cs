// Port of libavcodec/ivi.c (LGPL-2.1-or-later).
using SharpFF.Codec.Images;
using SharpFF.Codec.MiscVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Indeo;

/// <summary>
/// What Indeo Video Interactive 4 and 5 have in common: planes of one band or four wavelet bands, each split into tiles of macroblocks with
/// transformed blocks and motion compensation. The two differ in the headers and in the order of the pictures.
/// </summary>
internal abstract class IviDecoder : PictureDecoder
{
    protected readonly IviPlane?[] Planes = new IviPlane?[3];
    protected IviLayout Layout;
    protected IviCodebookChoice MacroBlockCodebook;
    /// <summary>The indices of the buffers for the picture and for its references.</summary>
    protected int Target, Reference, SecondReference;
    /// <summary>Whether macroblocks of the first band have a quantizer although they are empty.</summary>
    protected bool EmptyBlocksHaveQuant;
    private readonly bool[] _damaged = new bool[4];
    private readonly byte[] _endSymbols = IviTables.EndSymbols.ToArray(), _escapeSymbols = IviTables.EscapeSymbols.ToArray(), _runs = IviTables.Runs.ToArray();
    private readonly sbyte[] _values = IviTables.Values.ToArray();
    /// <summary>The coefficients of a block; zero in between.</summary>
    private readonly int[] _coefficients = new int[64];
    private readonly IviOutput _output = new();

    protected IviDecoder(CodecParameters par, CodecOptions options) : base(par, options) => Par.PixelFormat = PixelFormat.Yuv410p;

    protected abstract bool IsIndeo4 { get; }
    protected abstract void ReadBandHeader(ref BitReaderLE r, IviBand band);
    /// <summary>The factors of the coefficients.</summary>
    protected abstract ReadOnlySpan<ushort> QuantMatrix(in IviBandHeader header, bool intra);
    protected abstract int QuantFactor(in IviBandHeader header, int quant, bool intra);
    /// <summary>Whether blocks of the picture never have a reference.</summary>
    protected abstract bool IsIntra { get; }
    /// <summary>Whether the picture may not have empty macroblocks either.</summary>
    protected abstract bool IsKeyPicture { get; }
    protected virtual bool IsBidirectional => false;

    // ---------------------------------------------------------------- Setup

    /// <summary>ff_ivi_init_planes.</summary>
    protected void CreatePlanes(IviLayout layout)
    {
        Array.Clear(Planes);
        if (!ImageUtil.SizeOk(layout.Width, layout.Height) || layout.LumaBands < 1 || layout.ChromaBands < 1) throw SharpFFException.InvalidData("Couldn't reallocate color planes!");
        for (int i = 0; i < 3; i++)
            Planes[i] = i == 0 ? new(i, layout.Width, layout.Height, layout.LumaBands) : new(i, layout.Width + 3 >> 2, layout.Height + 3 >> 2, layout.ChromaBands);
        Layout = layout;
    }

    /// <summary>ff_ivi_init_tiles, after the macroblock sizes are known.</summary>
    protected void CreateTiles(int tileWidth, int tileHeight)
    {
        var first = Planes[0]!.Bands[0];
        for (int p = 0; p < 3; p++)
        {
            int width = p == 0 ? tileWidth : tileWidth + 3 >> 2, height = p == 0 ? tileHeight : tileHeight + 3 >> 2;
            if (p == 0 && Planes[0]!.Bands.Length == 4)
            {
                if (((width | height) & 1) != 0) throw SharpFFException.NotSupported("Odd tiles");
                width >>= 1;
                height >>= 1;
            }
            if (width <= 0 || height <= 0) throw SharpFFException.InvalidData("invalid tile size");
            foreach (var band in Planes[p]!.Bands) CreateTiles(band, width, height, band == first ? null : first.Tiles);
        }
    }

    private static void CreateTiles(IviBand band, int width, int height, IviTile[]? references)
    {
        int count = (band.Width + width - 1) / width * ((band.Height + height - 1) / height), size = band.Header.MacroBlockSize, i = 0;
        band.Tiles = new IviTile[count];
        for (int t = 0; t < count; t++) band.Tiles[t] = new();
        for (int y = 0; y < band.Height; y += height)
        {
            for (int x = 0; x < band.Width; x += width, i++)
            {
                var tile = band.Tiles[i];
                (tile.X, tile.Y, tile.Width, tile.Height, tile.MacroBlockSize) = (x, y, Math.Min(band.Width - x, width), Math.Min(band.Height - y, height), size);
                tile.MacroBlocks = new IviMacroBlock[IviTile.Count(tile.Width, tile.Height, size)];
                if (references is null) continue;
                if (i >= references.Length || references[i].MacroBlocks.Length != tile.MacroBlocks.Length) throw SharpFFException.InvalidData("ref_tile mismatch");
                tile.Reference = references[i];
            }
        }
    }

    // ---------------------------------------------------------------- Pictures

    /// <summary>The part of ff_ivi_decode_frame between the picture header and the output.</summary>
    protected void DecodePlanes(ref BitReaderLE r)
    {
        _damaged[Target] = true;
        foreach (var plane in Planes)
            foreach (var band in plane!.Bands) DecodeBand(ref r, band);
        _damaged[Target] = false;
    }

    /// <summary>Checks that there is a picture to repeat in a packet without data.</summary>
    protected void CheckEmptyPicture()
    {
        if (Layout.IsScalable) throw SharpFFException.InvalidData("empty picture with several bands");
        foreach (var plane in Planes)
            if (plane!.Bands[0].Current is null) throw SharpFFException.InvalidData("empty picture without a picture before");
        if (_damaged[Target]) throw SharpFFException.InvalidData("the picture to repeat is damaged");
    }

    protected void OutputPlanes(Frame frame, bool haar)
    {
        ImageUtil.SetDimensions(Par, Planes[0]!.Width, Planes[0]!.Height);
        ImageUtil.GetBuffer(frame, Par, Pictures);
        if (!Layout.IsScalable) IviOutput.CopyPlane(Planes[0]!, frame, 0);
        else if (haar) IviOutput.RecomposeHaar(Planes[0]!, frame);
        else _output.Recompose53(Planes[0]!, frame);
        IviOutput.CopyPlane(Planes[2]!, frame, 1);
        IviOutput.CopyPlane(Planes[1]!, frame, 2);
    }

    private short[] Buffer(IviBand band, int i) =>
        i == 2 && Layout.LumaBands <= 1 ? throw SharpFFException.InvalidData("Band buffer points to no data!") : band.Buffer(i);

    private void DecodeBand(ref BitReaderLE r, IviBand band)
    {
        band.Current = Buffer(band, Target);
        band.Reference = Buffer(band, IsBidirectional ? SecondReference : Reference);
        band.SecondReference = IsBidirectional ? Buffer(band, Reference) : null;
        ReadBandHeader(ref r, band);
        if (band.Header.IsEmpty) throw SharpFFException.InvalidData("Empty band encountered!");
        ref readonly var header = ref band.Header;
        for (int i = 0; i < header.Corrections; i++) ExchangeSymbols(header.RunValueMap, band.Corrections[2 * i], band.Corrections[2 * i + 1]);
        try
        {
            DecodeTiles(ref r, band);
        }
        finally
        {
            for (int i = header.Corrections - 1; i >= 0; i--) ExchangeSymbols(header.RunValueMap, band.Corrections[2 * i], band.Corrections[2 * i + 1]);
        }
        r.AlignToByte();
    }

    private void ExchangeSymbols(int map, int a, int b)
    {
        var runs = _runs.AsSpan(256 * map, 256);
        var values = _values.AsSpan(256 * map, 256);
        (runs[a], runs[b]) = (runs[b], runs[a]);
        (values[a], values[b]) = (values[b], values[a]);
        Exchange(ref _endSymbols[map]);
        Exchange(ref _escapeSymbols[map]);

        void Exchange(ref byte symbol)
        {
            if (symbol == a || symbol == b) symbol ^= (byte)(a ^ b);
        }
    }

    private void DecodeTiles(ref BitReaderLE r, IviBand band)
    {
        int position = Position(r), size = band.Header.MacroBlockSize, firstSize = Planes[0]!.Bands[0].Header.MacroBlockSize;
        int vectorShift = (firstSize >> 3) - (size >> 3);
        foreach (var tile in band.Tiles)
        {
            if (tile.MacroBlockSize != size || firstSize < size) throw SharpFFException.InvalidData("MB sizes mismatch");
            if (r.ReadBit())
            {
                FillEmptyTile(band, tile, vectorShift);
                continue;
            }
            int bytes = 0;
            if (r.ReadBit())
            {
                bytes = (int)r.Read(8);
                if (bytes == 255) bytes = (int)r.Read(24);
            }
            r.AlignToByte();
            if (bytes == 0) throw SharpFFException.InvalidData("Tile data size is zero!");
            ReadMacroBlocks(ref r, band, tile, vectorShift);
            DecodeBlocks(ref r, band, tile);
            r.AlignToByte();
            if (Position(r) - position >> 3 != bytes) throw SharpFFException.InvalidData("Tile data_size mismatch!");
            position += bytes << 3;
        }
    }

    /// <summary>The position in bits. The reader of C does not go far beyond the end.</summary>
    private static int Position(in BitReaderLE r) => Math.Min(r.Position, r.SizeInBits + 8);

    // ---------------------------------------------------------------- Macroblocks

    private static int ReadSymbol(ref BitReaderLE r, ushort[] table)
    {
        int entry = table[(int)r.Peek(IviCodebook.Bits)];
        r.SkipUnchecked(entry & 15);
        return entry == 0 ? -1 : entry >> 4;
    }

    /// <summary>IVI_TOSIGNED: the sign is the lowest bit.</summary>
    private static int ToSigned(int v) => -(v >> 1 ^ -(v & 1));

    private static sbyte ReadQuantDelta(ref BitReaderLE r, ushort[] table) => (sbyte)ToSigned((sbyte)ReadSymbol(ref r, table));

    private static sbyte ScaleVector(int v, int shift) => shift == 0 ? (sbyte)v : (sbyte)(v + (v > 0 ? 1 : 0) + (shift - 1) >> shift);

    /// <summary>decode_mb_info of both decoders.</summary>
    private void ReadMacroBlocks(ref BitReaderLE r, IviBand band, IviTile tile, int vectorShift)
    {
        ref readonly var header = ref band.Header;
        int size = header.MacroBlockSize, half = header.HalfVectors, codedBits = size != header.BlockSize ? 4 : 1, typeBits = IsBidirectional ? 2 : 1;
        var references = tile.Reference?.MacroBlocks;
        bool isFirst = band is { Plane: 0, Number: 0 };
        bool lacksReference = references is null && header.InheritsVectors;
        if (!IsIndeo4 && (lacksReference || references is null && header is { InheritsQuant: true, HasQuantDeltas: true }) || !tile.HasBlocksOf(size)) throw SharpFFException.InvalidData("macroblocks do not match the reference");
        var table = MacroBlockCodebook.Selected!.Table;
        int vectorX = 0, vectorY = 0, i = 0;
        for (int y = tile.Y; y < tile.Y + tile.Height; y += size)
        {
            for (int x = tile.X; x < tile.X + tile.Width; x += size, i++)
            {
                if (IsIndeo4 && r.BitsLeft < 1) throw SharpFFException.InvalidData("Insufficient input for mb info");
                ref var mb = ref tile.MacroBlocks[i];
                var reference = references is null ? default : references[i];
                mb = new() { X = (short)x, Y = (short)y, Position = y * band.Pitch + x };
                if (r.ReadBit())
                {
                    if (IsKeyPicture) throw SharpFFException.InvalidData("Empty macroblock in an INTRA picture!");
                    mb.Type = 1;
                    if (isFirst && EmptyBlocksHaveQuant) mb.QuantDelta = ReadQuantDelta(ref r, table);
                    if (header.InheritsVectors) (mb.VectorX, mb.VectorY) = (ScaleVector(reference.VectorX, vectorShift), ScaleVector(reference.VectorY, vectorShift));
                }
                else
                {
                    if (lacksReference) throw SharpFFException.InvalidData("ref_mb unavailable");
                    mb.Type = header.InheritsVectors ? reference.Type : IsIntra ? (byte)0 : (byte)r.Read(typeBits);
                    mb.Coded = (byte)r.Read(codedBits);
                    if (!IsIndeo4 && !header.HasQuantDeltas) mb.QuantDelta = 0;
                    else if (header.InheritsQuant) mb.QuantDelta = reference.QuantDelta;
                    else if (mb.Coded != 0 || isFirst && EmptyBlocksHaveQuant) mb.QuantDelta = ReadQuantDelta(ref r, table);
                    if (mb.Type != 0)
                    {
                        if (header.InheritsVectors) (mb.VectorX, mb.VectorY) = (ScaleVector(reference.VectorX, vectorShift), ScaleVector(reference.VectorY, vectorShift));
                        else
                        {
                            vectorY += ToSigned(ReadSymbol(ref r, table));
                            vectorX += ToSigned(ReadSymbol(ref r, table));
                            (mb.VectorX, mb.VectorY) = ((sbyte)vectorX, (sbyte)vectorY);
                            if (mb.Type == 3)
                            {
                                vectorY += ToSigned(ReadSymbol(ref r, table));
                                vectorX += ToSigned(ReadSymbol(ref r, table));
                                (mb.SecondX, mb.SecondY) = ((sbyte)-vectorX, (sbyte)-vectorY);
                            }
                        }
                        if (mb.Type == 2) (mb.SecondX, mb.SecondY, mb.VectorX, mb.VectorY) = ((sbyte)-mb.VectorX, (sbyte)-mb.VectorY, 0, 0);
                    }
                }
                if (mb.Type != 0 && (x + (mb.VectorX >> half) + (y + (mb.VectorY >> half)) * band.Pitch < 0
                    || x + (mb.VectorX + half >> half) + size - 1 + (y + size - 1 + (mb.VectorY + half >> half)) * band.Pitch > band.Size - 1))
                    throw SharpFFException.InvalidData("motion vector outside reference");
            }
        }
        r.AlignToByte();
    }

    /// <summary>Whether the block that a vector points to is in the buffer.</summary>
    private static bool IsInside(IviBand band, in IviMacroBlock mb, int vectorX, int vectorY)
    {
        int half = band.Header.HalfVectors, size = band.Header.MacroBlockSize, x = mb.X + (vectorX >> half), y = mb.Y + (vectorY >> half);
        return x >= 0 && x + size + (vectorX & half) <= band.Pitch && y >= 0 && y + size + (vectorY & half) <= band.AlignedHeight;
    }

    /// <summary>ivi_process_empty_tile: copies a tile without data from the reference, with the vectors of the first band.</summary>
    private static void FillEmptyTile(IviBand band, IviTile tile, int vectorShift)
    {
        ref readonly var header = ref band.Header;
        int size = header.MacroBlockSize, pitch = band.Pitch, half = header.HalfVectors, i = 0;
        if (!tile.HasBlocksOf(size)) throw SharpFFException.InvalidData("Allocated tile size mismatches parameters");
        bool reset = !header.HasQuantDeltas && band is { Plane: 0, Number: 0 }, moves = false;
        for (int y = tile.Y; y < tile.Y + tile.Height; y += size)
        {
            for (int x = tile.X; x < tile.X + tile.Width; x += size, i++)
            {
                ref var mb = ref tile.MacroBlocks[i];
                (mb.X, mb.Y, mb.Position, mb.Type, mb.Coded) = ((short)x, (short)y, y * pitch + x, 1, 0);
                if (reset) (mb.QuantDelta, mb.VectorX, mb.VectorY) = ((sbyte)header.Quant, 0, 0);
                if (tile.Reference is null) continue;
                ref readonly var reference = ref tile.Reference.MacroBlocks[i];
                if (header.InheritsQuant) mb.QuantDelta = reference.QuantDelta;
                if (!header.InheritsVectors) continue;
                (mb.VectorX, mb.VectorY) = (ScaleVector(reference.VectorX, vectorShift), ScaleVector(reference.VectorY, vectorShift));
                moves |= (mb.VectorX | mb.VectorY) != 0;
                if (!IsInside(band, mb, mb.VectorX, mb.VectorY)) throw SharpFFException.InvalidData("MV out of bounds");
            }
        }

        Span<short> to = band.Current;
        ReadOnlySpan<short> from = band.Reference;
        if (moves)
        {
            foreach (ref readonly var mb in tile.MacroBlocks.AsSpan())
            {
                int reference = mb.Position + (mb.VectorY >> half) * pitch + (mb.VectorX >> half);
                IviPrediction.Predict(to[mb.Position..], from[reference..], pitch, size, (mb.VectorY & half) << 1 | mb.VectorX & half, false);
            }
            return;
        }
        for (int y = 0; y < tile.Height; y++)
        {
            int at = (tile.Y + y) * pitch + tile.X;
            from.Slice(at, tile.Width).CopyTo(to[at..]);
        }
    }

    // ---------------------------------------------------------------- Blocks

    /// <summary>Which references a macroblock has. The interpolation (see <see cref="IviPrediction"/>) is -1 without the reference.</summary>
    private struct Motion
    {
        public int Offset, SecondOffset, Half, SecondHalf;
    }

    /// <summary>ivi_decode_blocks.</summary>
    private void DecodeBlocks(ref BitReaderLE r, IviBand band, IviTile tile)
    {
        ref readonly var header = ref band.Header;
        int size = header.BlockSize, count = header.MacroBlockSize != size ? 4 : 1, pitch = band.Pitch, dc = 0;
        // C keeps the interpolation of the macroblock before if there are only whole vectors, so it stays -1 once it was
        var motion = new Motion { SecondHalf = -1 };
        foreach (ref readonly var mb in tile.MacroBlocks.AsSpan())
        {
            bool intra = mb.Type == 0;
            if (!intra) SetMotion(band, mb, ref motion);
            int at = mb.Position, coded = mb.Coded, quant = coded == 0 ? 0 : QuantFactor(header, header.Quant + mb.QuantDelta, intra);
            if (coded == 0 && !intra)
            {
                Predict(band, motion, at, header.MacroBlockSize, false);
                continue;
            }
            for (int i = 0; i < count; i++, coded >>= 1)
            {
                int block = at + (i & 1) * size + (i >> 1) * size * pitch;
                if (block + (size - 1) * pitch + size > band.Size) throw SharpFFException.InvalidData("block outside the picture");
                if ((coded & 1) != 0) DecodeBlock(ref r, band, block, intra, quant, ref dc);
                else if (intra) IviTransform.ApplyDc(header.Transform, dc, band.Current.AsSpan(block), pitch);
                if (!intra) Predict(band, motion, block, size, (coded & 1) != 0);
            }
        }
    }

    private static void SetMotion(IviBand band, in IviMacroBlock mb, ref Motion motion)
    {
        int half = band.Header.HalfVectors, pitch = band.Pitch;
        if (half != 0) (motion.Half, motion.SecondHalf) = ((mb.VectorY & 1) << 1 | mb.VectorX & 1, (mb.SecondY & 1) << 1 | mb.SecondX & 1);
        if (mb.Type == 2) motion.Half = -1;
        if (mb.Type < 2) motion.SecondHalf = -1;
        motion.Offset = (mb.VectorY >> half) * pitch + (mb.VectorX >> half);
        motion.SecondOffset = (mb.SecondY >> half) * pitch + (mb.SecondX >> half);
        if (!IsInside(band, mb, mb.VectorX, mb.VectorY) || mb.Type >= 2 && !IsInside(band, mb, mb.SecondX, mb.SecondY)) throw SharpFFException.InvalidData("motion vector outside the picture");
    }

    /// <summary>ivi_mc.</summary>
    private static void Predict(IviBand band, in Motion motion, int at, int size, bool add)
    {
        var to = band.Current.AsSpan(at);
        if (motion.SecondHalf < 0)
        {
            if (motion.Half >= 0) IviPrediction.Predict(to, band.Reference.AsSpan(at + motion.Offset), band.Pitch, size, motion.Half, add);
            return;
        }
        if (band.SecondReference is null) throw SharpFFException.InvalidData("no second reference");
        var second = band.SecondReference.AsSpan(at + motion.SecondOffset);
        if (motion.Half < 0) IviPrediction.Predict(to, second, band.Pitch, size, motion.SecondHalf, add);
        else IviPrediction.PredictBoth(to, band.Reference.AsSpan(at + motion.Offset), second, band.Pitch, size, motion.Half, motion.SecondHalf, add);
    }

    /// <summary>ivi_decode_coded_blocks up to the inverse transform.</summary>
    private void DecodeBlock(ref BitReaderLE reader, IviBand band, int at, bool intra, int quant, ref int dc)
    {
        ref readonly var header = ref band.Header;
        int count = header.BlockSize * header.BlockSize;
        var coefficients = _coefficients.AsSpan(0, count);
        int used = ReadCoefficients(ref reader, band, QuantMatrix(header, intra), quant, coefficients);
        if (intra && header.PredictsDc) coefficients[0] = dc += coefficients[0];
        var to = band.Current.AsSpan(at);
        if (used == 0 && header.Transform is (IviTransformType.Slant8 or IviTransformType.Slant4))
        {   // there is only the DC coefficient
            IviTransform.ApplyDc(header.Transform, coefficients[0], to, band.Pitch);
            coefficients[0] = 0;
            return;
        }
        IviTransform.Apply(header.Transform, coefficients, to, band.Pitch);
        coefficients.Clear();
    }

    /// <summary>Reads runs and values up to the end of the block. Returns the bits of all positions with a coefficient.</summary>
    private int ReadCoefficients(ref BitReaderLE reader, IviBand band, ReadOnlySpan<ushort> matrix, int quant, Span<int> coefficients)
    {
        ref readonly var header = ref band.Header;
        ReadOnlySpan<byte> scan = header.Scan, runs = _runs.AsSpan(256 * header.RunValueMap, 256);
        ReadOnlySpan<sbyte> values = _values.AsSpan(256 * header.RunValueMap, 256);
        ReadOnlySpan<ushort> table = band.Codebook.Selected!.Table.AsSpan(0, 1 << IviCodebook.Bits);
        int end = _endSymbols[header.RunValueMap], escape = _escapeSymbols[header.RunValueMap], used = 0, index = -1;
        var r = reader;
        while (true)
        {
            int entry = table[(int)r.Peek(IviCodebook.Bits) & (1 << IviCodebook.Bits) - 1], symbol = entry >> 4, run, value;
            r.SkipUnchecked(entry & 15);
            if (entry == 0) symbol = -1;
            if (symbol == end) break;
            if (symbol == escape)
            {
                run = ReadSymbol(ref r, band.Codebook.Selected.Table) + 1;
                uint low = (uint)ReadSymbol(ref r, band.Codebook.Selected.Table), all = (uint)ReadSymbol(ref r, band.Codebook.Selected.Table) << 6 | low;
                value = -(int)(all >> 1 ^ (uint)-(int)(all & 1));
            }
            else
            {
                if (symbol < 0) throw Damaged();
                run = runs[symbol];
                value = values[symbol];
            }
            index += run;
            if ((uint)index >= (uint)scan.Length) throw Damaged();
            int position = scan[index];
            uint q = matrix[position] * (uint)quant >> 9;
            if (q > 1)
            {
                int half = (int)((q ^ 1) - 1 >> 1);
                value = (int)((uint)value * q) + (value > 0 ? half : -half);
            }
            coefficients[position] = value;
            used |= position;
        }
        reader = r;
        if (index < 0) throw Damaged();
        return used;
    }

    private SharpFFException Damaged()
    {
        _coefficients.AsSpan().Clear();
        return SharpFFException.InvalidData("Corrupted block data");
    }
}
