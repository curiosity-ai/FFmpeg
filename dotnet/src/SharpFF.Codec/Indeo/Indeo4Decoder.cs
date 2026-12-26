// Port of libavcodec/indeo4.c (LGPL-2.1-or-later).
using SharpFF.Codec.MiscVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Indeo;

/// <summary>Intel Indeo Video Interactive 4. Bidirectional pictures come before the one that they refer to, which is in the packet of the key picture.</summary>
internal sealed class Indeo4Decoder : IviDecoder
{
    private enum PictureKind { Intra, Intra1, Inter, Bidirectional, Droppable, EmptyFirst, EmptyLast }

    private PictureKind _kind, _kindBefore;
    private IviCodebookChoice _blockCodebook;
    /// <summary>The picture after a key picture in the same packet, to be shown for an empty packet later.</summary>
    private readonly Frame _delayed = new();
    private bool _hasDelayed;

    public Indeo4Decoder(CodecParameters par, CodecOptions options) : base(par, options) => (Target, Reference, SecondReference) = (0, 1, 3); // 2 is for several bands

    protected override bool IsIndeo4 => true;
    protected override bool IsIntra => _kind is PictureKind.Intra or PictureKind.Intra1;
    protected override bool IsKeyPicture => _kind == PictureKind.Intra;
    protected override bool IsBidirectional => _kind == PictureKind.Bidirectional;

    protected override void Dispose(bool disposing)
    {
        if (disposing) _delayed.Unref();
        base.Dispose(disposing);
    }

    protected override bool DecodePicture(Packet packet, Frame frame) => DecodePicture(packet.Data, packet, frame);

    private bool DecodePicture(ReadOnlySpan<byte> data, Packet packet, Frame frame)
    {
        var r = new BitReaderLE(data);
        ReadPictureHeader(ref r);
        if (_kind == PictureKind.EmptyLast)
        {
            if (!_hasDelayed) return false;
            _hasDelayed = false;
            frame.Ref(_delayed);
            _delayed.Unref();
            return true;
        }
        if (Planes[0] is null) throw SharpFFException.InvalidData("Color planes not initialized yet");
        SwitchBuffers();
        if (_kind >= PictureKind.EmptyFirst)
        {
            CheckEmptyPicture();
            return false;
        }
        DecodePlanes(ref r);
        OutputPlanes(frame, haar: true);
        if (_kind == PictureKind.Intra) DecodeDelayed(ref r, data, packet);
        return true;
    }

    /// <summary>A delayed picture has the time of the packet that it was in.</summary>
    protected override void SetPictureTiming(Frame frame, Packet packet)
    {
        if (_kind == PictureKind.EmptyLast) frame.PktDts = packet.Dts;
        else base.SetPictureTiming(frame, packet);
    }

    /// <summary>With bidirectional pictures the packet of a key picture has the next one that is not bidirectional too.</summary>
    private void DecodeDelayed(ref BitReaderLE r, ReadOnlySpan<byte> data, Packet packet)
    {
        while (r.Read(8) != 0) // the version
            if (r.BitsLeft < 8) throw SharpFFException.InvalidData("no end of the version");
        r.Skip(64 - (r.Position & 0x18));
        if (r.BitsLeft <= 18 || r.Peek(21) != 0xBFFF8) return;
        _delayed.Unref();
        _hasDelayed = false;
        try
        {
            if (!DecodePicture(data[(r.Position >> 3)..], packet, _delayed)) return;
            SetTiming(_delayed, packet);
            _hasDelayed = true;
        }
        catch (Exception e) when (e is SharpFFException or IndexOutOfRangeException or ArgumentException) { }
    }

    /// <summary>One band, or four of them with the code 2, 3, 3, 3, 3. Anything else is not supported.</summary>
    private static int ReadBandCount(ref BitReaderLE r)
    {
        int code = (int)r.Read(2);
        if (code == 3) return 1;
        if (code != 2) return 0;
        for (int i = 0; i < 4; i++)
            if (r.Read(2) != 3) return 0;
        return 4;
    }

    private void ReadPictureHeader(ref BitReaderLE r)
    {
        if (r.Read(18) != 0x3FFF8) throw SharpFFException.InvalidData("Invalid picture start code!");
        _kindBefore = _kind;
        _kind = (PictureKind)r.Read(3);
        if ((int)_kind == 7) throw SharpFFException.InvalidData("Invalid frame type: 7");
        r.Skip(1); // transparency
        if (r.ReadBit()) throw SharpFFException.InvalidData("Sync bit is set!");
        if (r.ReadBit()) r.Skip(24); // the size of the data
        if (_kind >= PictureKind.EmptyFirst) return;
        if (r.ReadBit()) r.Skip(32); // the password, which is not needed

        const int ExplicitSize = 7;
        int size = (int)r.Read(3), height, width;
        if (size == ExplicitSize) (height, width) = ((int)r.Read(16), (int)r.Read(16));
        else (width, height) = (IviTables.PictureSizes4[2 * size], IviTables.PictureSizes4[2 * size + 1]);
        int tileHeight = height, tileWidth = width;
        if (r.ReadBit())
        {
            tileHeight = ReadTileSize(ref r, height);
            tileWidth = ReadTileSize(ref r, width);
        }
        if (r.Read(2) != 0) throw SharpFFException.InvalidData("Only YVU9 picture format is supported!");
        int luma = ReadBandCount(ref r), chroma = luma != 0 ? ReadBandCount(ref r) : 0;
        if (!Images.ImageUtil.SizeOk(width, height)) throw SharpFFException.InvalidData($"picture dimensions {width} {height} cannot be decoded");
        var layout = new IviLayout(width, height, tileWidth, tileHeight, luma, chroma);
        if (layout.IsScalable && (luma != 4 || chroma != 1)) throw SharpFFException.InvalidData($"Scalability: unsupported subdivision! Luma bands: {luma}, chroma bands: {chroma}");
        if (layout != Layout) ChangeLayout(layout);

        if (r.ReadBit()) r.Skip(20); // the number of the picture
        if (r.ReadBit()) r.Skip(8); // the estimated time for decoding
        MacroBlockCodebook.Read(ref r, r.ReadBit(), IviCodebook.MacroBlock);
        _blockCodebook.Read(ref r, r.ReadBit(), IviCodebook.Block);
        if (r.ReadBit()) r.Skip(3); // the run-value map
        r.Skip(1);
        EmptyBlocksHaveQuant = r.ReadBit();
        r.Skip(5); // the quantizer
        if (r.ReadBit()) r.Skip(3);
        if (r.ReadBit()) r.Skip(16); // the checksum
        while (r.ReadBit())
        {
            if (r.BitsLeft < 10) throw SharpFFException.InvalidData("endless picture header");
            r.Skip(8);
        }
        if (r.ReadBit()) Log.Error("Bad blocks bits encountered!");
        r.AlignToByte();
    }

    private static int ReadTileSize(ref BitReaderLE r, int whole)
    {
        int factor = (int)r.Read(4);
        return factor == 15 ? whole : factor + 1 << 5;
    }

    private void ChangeLayout(IviLayout layout)
    {
        Layout = default;
        CreatePlanes(layout);
        for (int p = 0; p < 3; p++)
            foreach (var band in Planes[p]!.Bands) (band.Header.MacroBlockSize, band.Header.BlockSize) = p != 0 ? (4, 4) : (layout.IsScalable ? 8 : 16, 8);
        CreateTiles(layout.TileWidth, layout.TileHeight);
    }

    protected override void ReadBandHeader(ref BitReaderLE r, IviBand band)
    {
        var h = band.Header; // stays as it was if this one is damaged
        int plane = (int)r.Read(2), number = (int)r.Read(4);
        if (plane != band.Plane || number != band.Number) throw SharpFFException.InvalidData("Invalid band header sequence!");
        h.IsEmpty = r.ReadBit();
        if (!h.IsEmpty)
        {
            int blockSizeBefore = h.BlockSize;
            if (r.ReadBit()) r.Skip(16); // the size of the header
            h.HalfVectors = (int)r.Read(2);
            if (h.HalfVectors >= 2) throw SharpFFException.InvalidData($"Invalid/unsupported mv resolution: {h.HalfVectors}!");
            if (r.ReadBit()) r.Skip(16); // the checksum
            int size = (int)r.Read(2);
            if (size == 3) throw SharpFFException.InvalidData("Invalid block size!");
            (h.MacroBlockSize, h.BlockSize) = (16 >> size, 8 >> (size >> 1));
            h.InheritsVectors = r.ReadBit();
            h.InheritsQuant = r.ReadBit();
            h.Quant = (int)r.Read(5);
            if (!r.ReadBit() || _kind == PictureKind.Intra) ReadTransform(ref r, ref h);
            else if (blockSizeBefore != h.BlockSize) throw SharpFFException.InvalidData("The band block size does not match the configuration inherited");
            if (h.QuantMatrix > 4 && h.BlockSize == 4) throw SharpFFException.InvalidData("Invalid quant matrix for 4x4 block encountered!");
            if (h.Scan is null || h.Scan.Length != h.BlockSize * h.BlockSize) throw SharpFFException.InvalidData("mismatching scan table!");
            if (!r.ReadBit()) band.Codebook.Selected = _blockCodebook.Selected;
            else band.Codebook.Read(ref r, true, IviCodebook.Block);
            h.RunValueMap = r.ReadBit() ? (int)r.Read(3) : 8;
            h.Corrections = r.ReadBit() ? (int)r.Read(8) : 0;
            if (h.Corrections > 61) throw SharpFFException.InvalidData($"Too many corrections: {h.Corrections}");
            for (int i = 0; i < h.Corrections * 2; i++) band.Corrections[i] = (byte)r.Read(8);
        }
        r.AlignToByte();
        if (h.Scan is null) throw SharpFFException.InvalidData("band->scan not set");
        band.Header = h;
    }

    private static readonly byte[][] s_scans8 = [IviTables.ZigzagScan8.ToArray(), IviTables.AlternateScan8.ToArray(), IviTables.HorizontalScan8.ToArray(), IviTables.VerticalScan8.ToArray()];
    private static readonly byte[][] s_scans4 = [IviTables.DirectScan4.ToArray(), IviTables.AlternateScan4.ToArray(), IviTables.VerticalScan4.ToArray(), IviTables.HorizontalScan4.ToArray()];

    private static void ReadTransform(ref BitReaderLE r, ref IviBandHeader h)
    {
        var transform = (IviTransformType)r.Read(5);
        if (!Enum.IsDefined(transform)) throw SharpFFException.NotSupported($"Transform {transform}");
        if (h.BlockSize != (transform >= IviTransformType.Haar4 ? 4 : 8)) throw SharpFFException.InvalidData("transform and block size mismatch");
        h.Transform = transform;
        h.PredictsDc = transform is not (IviTransformType.HaarRows8 or IviTransformType.HaarColumns8 or >= IviTransformType.HaarRows4);
        int scan = (int)r.Read(4);
        if (scan == 15) throw SharpFFException.InvalidData("Custom scan pattern encountered!");
        if (scan is > 4 and < 10 != (h.BlockSize == 4)) throw SharpFFException.InvalidData("mismatching scan table!");
        h.Scan = scan switch
        {
            < 4 => s_scans8[scan],
            4 => s_scans8[0],
            < 9 => s_scans4[scan - 5],
            9 => s_scans4[0],
            _ => s_scans8[2],
        };
        int matrix = (int)r.Read(5);
        if (matrix >= IviTables.Quant4Matrices.Length) throw SharpFFException.InvalidData($"Quantization matrix {matrix}");
        h.QuantMatrix = IviTables.Quant4Matrices[matrix];
    }

    protected override ReadOnlySpan<ushort> QuantMatrix(in IviBandHeader header, bool intra) => header.BlockSize == 8
        ? (intra ? IviTables.Quant4Intra8 : IviTables.Quant4Inter8).Slice(64 * header.QuantMatrix, 64)
        : (intra ? IviTables.Quant4Intra4 : IviTables.Quant4Inter4).Slice(16 * header.QuantMatrix, 16);

    protected override int QuantFactor(in IviBandHeader header, int quant, bool intra) => Math.Clamp(quant, 0, 31);

    private void SwitchBuffers()
    {
        if (_kindBefore > PictureKind.Inter) return;
        if (_kind > PictureKind.Inter) (Reference, SecondReference) = (SecondReference, Reference);
        (Target, Reference) = (Reference, Target);
    }
}
