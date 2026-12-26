// Port of libavcodec/indeo5.c (LGPL-2.1-or-later).
using SharpFF.Codec.MiscVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Indeo;

/// <summary>Intel Indeo Video Interactive 5. Key pictures have a header for the group of pictures that they begin.</summary>
internal sealed class Indeo5Decoder : IviDecoder
{
    private enum PictureKind { Intra, Inter, Scalable, Droppable, Empty }

    private PictureKind _kind, _kindBefore;
    private bool _groupIsValid, _wasScalable, _isProtected;
    /// <summary>The buffer for the pictures that others refer to, 0 or 1, and the one for scalable pictures.</summary>
    private int _mainBuffer, _scalableBuffer;

    public Indeo5Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        CreatePlanes(new(Par.Width, Par.Height, Par.Width, Par.Height, 1, 1));
    }

    protected override bool IsIndeo4 => false;
    protected override bool IsIntra => _kind == PictureKind.Intra;
    protected override bool IsKeyPicture => IsIntra;

    protected override bool DecodePicture(Packet packet, Frame frame)
    {
        var r = new BitReaderLE(packet.Data);
        ReadPictureHeader(ref r);
        if (!_groupIsValid) throw SharpFFException.InvalidData("no key picture");
        if (_isProtected) throw SharpFFException.NotSupported("Password-protected clip");
        if (Planes[0] is null) throw SharpFFException.InvalidData("Color planes not initialized yet");
        SwitchBuffers();
        if (_kind == PictureKind.Empty)
        {
            CheckEmptyPicture();
            return false;
        }
        DecodePlanes(ref r);
        OutputPlanes(frame, haar: false);
        return true;
    }

    private void ReadPictureHeader(ref BitReaderLE r)
    {
        if (r.Read(5) != 0x1F) throw SharpFFException.InvalidData("Invalid picture start code!");
        _kindBefore = _kind;
        _kind = (PictureKind)r.Read(3);
        if (_kind > PictureKind.Empty)
        {
            _kind = PictureKind.Intra;
            throw SharpFFException.InvalidData("Invalid frame type");
        }
        r.Skip(8); // the number of the picture
        if (_kind == PictureKind.Intra)
        {
            bool wasValid = _groupIsValid;
            _groupIsValid = false;
            ReadGroupHeader(ref r, wasValid);
            _groupIsValid = true;
        }
        if (_kind == PictureKind.Scalable && !Layout.IsScalable)
        {
            _kind = PictureKind.Inter;
            throw SharpFFException.InvalidData("Scalable inter frame in non scalable stream");
        }
        if (_kind != PictureKind.Empty)
        {
            int flags = (int)r.Read(8);
            EmptyBlocksHaveQuant = (flags & 8) != 0;
            _bandsHaveSize = (flags & 0x80) != 0;
            if ((flags & 1) != 0) r.Skip(24); // the size of the header
            if ((flags & 0x10) != 0) r.Skip(16); // the checksum
            if ((flags & 0x20) != 0) SkipExtension(ref r);
            MacroBlockCodebook.Read(ref r, (flags & 0x40) != 0, IviCodebook.MacroBlock);
            r.Skip(3);
        }
        r.AlignToByte();
    }

    private bool _bandsHaveSize;

    private static void SkipExtension(ref BitReaderLE r)
    {
        int length;
        do
        {
            length = (int)r.Read(8);
            if (8 * length > r.BitsLeft) return;
            r.Skip(8 * length);
        }
        while (length != 0);
    }

    private void ReadGroupHeader(ref BitReaderLE r, bool layoutIsValid)
    {
        int flags = (int)r.Read(8);
        if ((flags & 1) != 0) r.Skip(16); // the size of the header
        _isProtected = (flags & 0x20) != 0;
        if (_isProtected) r.Skip(32);
        int tileSize = (flags & 0x40) != 0 ? 64 << (int)r.Read(2) : 0;
        if (tileSize > 256) throw SharpFFException.InvalidData($"Invalid tile size: {tileSize}");
        int luma = (int)r.Read(2) * 3 + 1, chroma = (int)r.Read(1) * 3 + 1;
        if ((luma, chroma) is not ((1, 1) or (4, 1))) throw SharpFFException.InvalidData($"Scalability: unsupported subdivision! Luma bands: {luma}, chroma bands: {chroma}");

        const int ExplicitSize = 15;
        int size = (int)r.Read(4), height, width;
        if (size == ExplicitSize) (height, width) = ((int)r.Read(13), (int)r.Read(13));
        else (width, height) = (IviTables.PictureSizes5[2 * size] << 2, IviTables.PictureSizes5[2 * size + 1] << 2);
        if ((flags & 2) != 0) throw SharpFFException.NotSupported("YV12 picture format");
        var layout = new IviLayout(width, height, tileSize != 0 ? tileSize : width, tileSize != 0 ? tileSize : height, luma, chroma);
        if (layout != Layout || !layoutIsValid) CreatePlanes(layout);

        bool changed = false;
        for (int p = 0; p < 2; p++)
            foreach (var band in Planes[p]!.Bands) changed = ReadBandParameters(ref r, band);
        for (int i = 0; i < chroma; i++) Planes[2]!.Bands[i].Header = CopyParameters(Planes[1]!.Bands[i].Header, Planes[2]!.Bands[i].Header);
        if (changed) CreateTiles(layout.TileWidth, layout.TileHeight);

        if ((flags & 8) != 0)
        {
            if (r.Read(3) != 0) throw SharpFFException.InvalidData("Alignment bits are not zero!");
            if (r.ReadBit()) r.Skip(24); // the transparent color
        }
        r.AlignToByte();
        r.Skip(23);
        if (r.ReadBit())
            while ((r.Read(16) & 0x8000) != 0) { }
        r.AlignToByte();
    }

    private static IviBandHeader CopyParameters(in IviBandHeader from, IviBandHeader to)
    {
        (to.MacroBlockSize, to.BlockSize, to.HalfVectors, to.QuantMatrix) = (from.MacroBlockSize, from.BlockSize, from.HalfVectors, from.QuantMatrix);
        (to.Scan, to.Transform, to.PredictsDc) = (from.Scan, from.Transform, from.PredictsDc);
        return to;
    }

    private static readonly byte[] s_zigzag = IviTables.ZigzagScan8.ToArray(), s_vertical = IviTables.VerticalScan8.ToArray(), s_horizontal = IviTables.HorizontalScan8.ToArray(), s_direct = IviTables.DirectScan4.ToArray();

    /// <summary>The part of the group header for a band. True if the blocks have another size than before.</summary>
    private bool ReadBandParameters(ref BitReaderLE r, IviBand band)
    {
        ref var h = ref band.Header;
        h.HalfVectors = (int)r.Read(1);
        bool single = r.ReadBit();
        int blockSize = 8 >> (int)r.Read(1), size = single ? blockSize : 2 * blockSize;
        if (band.Plane == 0 && blockSize == 4) throw SharpFFException.NotSupported("4x4 luma blocks are unsupported!");
        bool changed = size != h.MacroBlockSize || blockSize != h.BlockSize;
        (h.MacroBlockSize, h.BlockSize) = (size, blockSize);
        if (r.ReadBit()) throw SharpFFException.NotSupported("Extended transform info");
        (h.Transform, h.Scan) = band.Plane != 0 ? (IviTransformType.Slant4, s_direct) : band.Number switch
        {
            0 => (IviTransformType.Slant8, s_zigzag),
            1 => (IviTransformType.SlantRows8, s_vertical),
            2 => (IviTransformType.SlantColumns8, s_horizontal),
            _ => (IviTransformType.None8, s_horizontal),
        };
        h.PredictsDc = h.Transform is IviTransformType.Slant8 or IviTransformType.Slant4;
        if (h.Scan.Length != blockSize * blockSize) throw SharpFFException.InvalidData("transform and block size mismatch");
        h.QuantMatrix = Layout.LumaBands > 1 ? band.Number + 1 : 0;
        if (r.Read(2) != 0) throw SharpFFException.InvalidData("End marker missing!");
        return changed;
    }

    protected override void ReadBandHeader(ref BitReaderLE r, IviBand band)
    {
        ref var h = ref band.Header;
        int flags = (int)r.Read(8);
        if ((flags & 1) != 0)
        {
            h.IsEmpty = true;
            return;
        }
        if (_bandsHaveSize) r.Skip(24);
        h.InheritsVectors = (flags & 2) != 0;
        h.HasQuantDeltas = (flags & 4) != 0;
        h.InheritsQuant = (flags & 8) != 0 || !h.HasQuantDeltas;
        h.Corrections = (flags & 0x10) != 0 ? (int)r.Read(8) : 0;
        if (h.Corrections > 61) throw SharpFFException.InvalidData($"Too many corrections: {h.Corrections}");
        for (int i = 0; i < h.Corrections * 2; i++) band.Corrections[i] = (byte)r.Read(8);
        h.RunValueMap = (flags & 0x40) != 0 ? (int)r.Read(3) : 8;
        band.Codebook.Read(ref r, (flags & 0x80) != 0, IviCodebook.Block);
        if (r.ReadBit()) r.Skip(16); // the checksum
        h.Quant = (int)r.Read(5);
        if ((flags & 0x20) != 0)
        {
            r.AlignToByte();
            SkipExtension(ref r);
        }
        r.AlignToByte();
    }

    protected override ReadOnlySpan<ushort> QuantMatrix(in IviBandHeader header, bool intra) => header.BlockSize == 4
        ? intra ? IviTables.Quant5Intra4 : IviTables.Quant5Inter4
        : (intra ? IviTables.Quant5Intra8 : IviTables.Quant5Inter8).Slice(64 * header.QuantMatrix, 64);

    protected override int QuantFactor(in IviBandHeader header, int quant, bool intra)
    {
        quant = Math.Clamp(quant, 0, 23);
        if (header.BlockSize == 4) return intra ? IviTables.Scale5Intra4[quant] : IviTables.Scale5Inter4[quant];
        return (intra ? IviTables.Scale5Intra8 : IviTables.Scale5Inter8)[24 * header.QuantMatrix + quant];
    }

    private void SwitchBuffers()
    {
        switch (_kindBefore)
        {
            case PictureKind.Intra or PictureKind.Inter:
                _mainBuffer ^= 1;
                (Target, Reference) = (_mainBuffer, _mainBuffer ^ 1);
                break;
            case PictureKind.Scalable:
                if (!_wasScalable) (_scalableBuffer, _wasScalable) = (2, true);
                (Target, _scalableBuffer) = (_scalableBuffer, Target);
                Reference = _scalableBuffer;
                break;
        }
        if (_kind is not (PictureKind.Intra or PictureKind.Inter)) return;
        if (_kind == PictureKind.Intra) _mainBuffer = 0;
        _wasScalable = false;
        (Target, Reference) = (_mainBuffer, _mainBuffer ^ 1);
    }
}
