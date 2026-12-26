// Port of libavcodec/lscrdec.c (LGPL-2.1-or-later).
using System.Buffers;
using System.IO.Compression;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>LEAD Screen Capture: every packet has PNG image data for some rectangles of the picture, which is upside down.</summary>
internal sealed class LscrDecoder : KeptFrameDecoder
{
    private const int PixelSize = 3, RectangleSize = 12;
    /// <summary>Length, type and checksum of a chunk, and the 4 bytes that C counts with them.</summary>
    private const int ChunkOverhead = 16;
    private const uint ImageData = 'I' | 'D' << 8 | 'A' << 16 | 'T' << 24;

    private readonly ZLibDecoder _inflate = new();
    /// <summary>A filter type and the filtered row.</summary>
    private byte[] _row = [];
    /// <summary>The row before the first one.</summary>
    private byte[] _zeros = [];
    private bool _isKey;

    public LscrDecoder(CodecParameters par, CodecOptions options) : base(par, options) =>
        (Par.PixelFormat, Par.ColorRange) = (PixelFormat.Bgr24, ColorRange.Jpeg);

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inflate.Dispose();
        base.Dispose(disposing);
    }

    protected override void ResetState()
    {
        _isKey = false;
        base.ResetState();
    }

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size is 0 or 2) return;
        if (pkt.Size < 2) throw SharpFFException.InvalidData("packet too short");
        var r = new ByteReader(pkt.Data);
        int count = r.LE16();
        if (r.Left < 2 + count * (RectangleSize + 8)) throw SharpFFException.InvalidData("packet too short");
        if (count > 0 || !Kept.HasBuffers) Reget();
        long offset = 2 + count * RectangleSize;
        for (int i = 0; i < count; i++)
        {
            r.Position = 2 + i * RectangleSize;
            int x = r.LE16(), y = r.LE16(), w = r.LE16() - x, h = r.LE16() - y;
            if (w <= 0 || h <= 0 || x + w > Par.Width || y + h > Par.Height) throw SharpFFException.InvalidData("bad rectangle");
            int size = (int)r.LE32();
            _isKey = count == 1 && w == Par.Width && h == Par.Height;
            r.Position = (int)Math.Clamp(offset, 0, pkt.Size);
            offset = (int)(offset + size);
            DecodeRectangle(ref r, x, y, w, h, size);
        }
        OutputKept(pkt, _isKey, _isKey ? PictureType.I : PictureType.P);
    }

    private void DecodeRectangle(ref ByteReader r, int x, int y, int width, int height, int left)
    {
        int size = width * PixelSize;
        if (_row.Length < size + 1) (_row, _zeros) = (new byte[size + 1], new byte[size]);
        _inflate.Reset();
        int length = ReadChunkHeader(ref r);
        var row = _row.AsSpan(0, size + 1);
        int filled = 0, line = 0;
        while (left > ChunkOverhead)
        {
            if (length <= 0) throw SharpFFException.InvalidData("empty chunk");
            var src = r.Rest[..Math.Min(length, r.Left)];
            r.Skip(length);
            // Row by row like C, so that damaged data leaves the same rows in the picture.
            while (src.Length > 0)
            {
                var status = _inflate.Decompress(src, row[filled..], out int used, out int written);
                if (status == OperationStatus.InvalidData || (used | written) == 0 && status != OperationStatus.Done) throw SharpFFException.InvalidData("inflate returned an error");
                src = src[used..];
                filled += written;
                if (filled == row.Length)
                {
                    if (line < height)
                    {
                        int target = Par.Height - 1 - y - line;
                        ReadOnlySpan<byte> last = line == 0 ? _zeros : Line(target + 1, x, size);
                        PngDsp.FilterRow(Line(target, x, size), row[0], row[1..], last[..size], PixelSize);
                        line++;
                    }
                    filled = 0;
                }
                if (status == OperationStatus.Done) break;
            }
            left -= length + ChunkOverhead;
            if (left <= ChunkOverhead) break;
            r.Skip(4);
            length = ReadChunkHeader(ref r);
        }
    }

    private Span<byte> Line(int y, int x, int size) => Kept.Row(0, y, x * PixelSize + size)[(x * PixelSize)..];

    private static int ReadChunkHeader(ref ByteReader r)
    {
        int length = (int)r.BE32();
        if (r.LE32() != ImageData) throw SharpFFException.InvalidData("not an IDAT chunk");
        return length;
    }
}
