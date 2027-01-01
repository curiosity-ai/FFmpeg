// Port of libavcodec/rscc.c (LGPL-2.1-or-later).
using System.Buffers;
using System.IO.Compression;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>innoHeim/Rsupport Screen Capture Codec: rectangles, stored bottom-up, optionally deflated.</summary>
public sealed class RsccDecoder : KeptFrameDecoder
{
    private const int TileSize = 8;
    private readonly record struct Tile(int X, int Y, int W, int H);

    private readonly int _bpp;
    private readonly byte[] _inflated;
    private Tile[] _tiles = [];
    private byte[] _tileData = [];
    private long _validPixels;

    public RsccDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        int w = Par.Width, h = Par.Height;
        if (!ImageUtil.SizeOk(w, h)) throw SharpFFException.InvalidData($"Invalid image size {w}x{h}");
        if (Par.CodecTag == Bytes.Tag("ISCC"))
            (Par.PixelFormat, _bpp) = Par.ExtraData.Length == 4 && (Par.ExtraData[0] & 2) == 0 ? (PixelFormat.Bgr24, 3) : (PixelFormat.Bgra, 4);
        else if (Par.CodecTag == Bytes.Tag("RSCC"))
            (Par.PixelFormat, _bpp) = Par.BitsPerCodedSample switch
            {
                8 => (PixelFormat.Pal8, 1),
                16 => (PixelFormat.Rgb555le, 2),
                24 => (PixelFormat.Bgr24, 3),
                32 => (PixelFormat.Bgr0, 4),
                _ => throw SharpFFException.InvalidData($"Invalid bits per pixel value ({Par.BitsPerCodedSample})"),
            };
        else (Par.PixelFormat, _bpp) = (PixelFormat.Bgr0, 4);
        _inflated = new byte[checked(w * h * _bpp)];
    }

    protected override void ResetState() { } // no flush function in C

    protected override void Decode(Packet pkt)
    {
        var gb = new ByteReader(pkt.Data);
        int w = Par.Width, h = Par.Height;
        if (gb.Left < 12) throw SharpFFException.InvalidData($"Packet too small ({pkt.Size})");
        int count = gb.LE16();
        if (count == 0) return;
        if (_tiles.Length < count) _tiles = new Tile[count];

        var tiles = gb;
        bool separate = false;
        if (count > 5)
        {
            int packed = count < 32 ? gb.U8() : gb.LE16(), length = count * TileSize;
            tiles = gb;
            if (packed != length)
            {
                if (gb.Left < packed) throw SharpFFException.InvalidData("rscc: tile data missing");
                if (_tileData.Length < length) _tileData = new byte[length];
                length = Uncompress(gb.Rest[..packed], _tileData.AsSpan(0, length));
                gb.Skip(packed);
                tiles = new ByteReader(_tileData.AsSpan(0, length));
                separate = true;
            }
        }
        long pixelSize = 0;
        for (int i = 0; i < count; i++)
        {
            int x = tiles.LE16(), tw = tiles.LE16(), y = tiles.LE16(), th = tiles.LE16();
            pixelSize += (long)tw * th * _bpp;
            if (pixelSize > int.MaxValue) throw SharpFFException.InvalidData("Invalid tile dimensions");
            if (tw == 0 || th == 0) throw SharpFFException.InvalidData($"invalid tile {i} at ({x}.{y}) with size {tw}x{th}.");
            if (x + tw > w || y + th > h) throw SharpFFException.InvalidData($"out of bounds tile {i} at ({x}.{y}) with size {tw}x{th}.");
            _tiles[i] = new(x, y, tw, th);
        }
        if (!separate) gb = tiles;

        uint size = pixelSize < 0x100 ? gb.U8() : pixelSize < 0x10000 ? gb.LE16() : pixelSize < 0x1000000 ? gb.LE24() : gb.LE32();
        if (size > int.MaxValue) throw SharpFFException.InvalidData($"Invalid tile size {(int)size}");
        if (gb.Left < size) throw SharpFFException.InvalidData($"Insufficient input for {size}");
        ReadOnlySpan<byte> pixels = gb.Rest;
        if (size != pixelSize)
        {
            if (_inflated.Length < pixelSize) throw SharpFFException.InvalidData("rscc: tiles overlap");
            int len = Uncompress(gb.Rest[..(int)size], _inflated);
            if (len < pixelSize)
            {
                Log.Warn($"Deflated {len} bytes, but {pixelSize} are needed");
                _inflated.AsSpan(len, (int)pixelSize - len).Clear();
                pixelSize = len;
            }
            pixels = _inflated;
        }

        Reget();
        for (int i = 0; i < count; i++)
        {
            var t = _tiles[i];
            int line = t.W * _bpp;
            for (int y = 0; y < t.H; y++)
            {
                pixels[..line].CopyTo(Kept.Row(0, h - 1 - t.Y - y, w * _bpp)[(t.X * _bpp)..]);
                pixels = pixels[line..];
            }
        }
        if (Par.PixelFormat == PixelFormat.Pal8)
        {
            CopyPalette(pkt);
            Palette.CopyTo(Kept.Data(1));
        }
        // nearly broken pictures are not returned (discard_damaged_percentage)
        if (_validPixels < _inflated.Length) _validPixels += pixelSize;
        bool key = pixelSize == _inflated.Length;
        if (_validPixels >= _inflated.Length * (100L - Options.DiscardDamaged) / 100) OutputKept(pkt, key, key ? PictureType.I : PictureType.P);
    }

    /// <summary>uncompress of zlib: the whole stream must fit into <paramref name="dst"/>; returns its length.</summary>
    private static int Uncompress(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int n = 0;
        using var z = new ZLibDecoder();
        while (true)
        {
            var st = z.Decompress(src, dst[n..], out int used, out int written);
            src = src[used..];
            n += written;
            if (st == OperationStatus.Done) return n;
            if (st != OperationStatus.DestinationTooSmall || n == dst.Length || used == 0 && written == 0) throw SharpFFException.InvalidData("deflate error");
        }
    }
}
