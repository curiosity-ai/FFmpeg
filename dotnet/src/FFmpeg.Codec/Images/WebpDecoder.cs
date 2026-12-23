// Port of the container part of libavcodec/webp.c (LGPL-2.1-or-later). Lossless pictures only: VP8 is not ported.
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using FFmpeg.Util;

namespace FFmpeg.Codec.Images;

internal sealed class WebpDecoder(CodecParameters par, CodecOptions o) : ImageDecoder(par, o)
{
    private readonly WebpLossless _lossless = new();

    protected override bool DecodeImage(Packet pkt, Frame f)
    {
        ReadOnlySpan<byte> d = pkt.Data;
        if (d.Length < 12 || BinaryPrimitives.ReadUInt32LittleEndian(d) != 0x46464952) throw FFmpegException.InvalidData("missing RIFF tag");
        if (d.Length - 8 < BinaryPrimitives.ReadUInt32LittleEndian(d[4..])) throw FFmpegException.InvalidData("webp: truncated file");
        if (BinaryPrimitives.ReadUInt32LittleEndian(d[8..]) != 0x50424557) throw FFmpegException.InvalidData("missing WEBP tag");
        int pos = 12;
        bool got = false;
        while (d.Length - pos > 8)
        {
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(d[pos..]), size = BinaryPrimitives.ReadUInt32LittleEndian(d[(pos + 4)..]);
            pos += 8;
            if (size == uint.MaxValue) throw FFmpegException.InvalidData("webp: invalid chunk size");
            size += size & 1;
            if (size > d.Length - pos) break; // trailing junk
            var chunk = d.Slice(pos, (int)size);
            pos += (int)size;
            switch (type)
            {
                case 0x20385056 when !got: // VP8
                    throw FFmpegException.NotSupported("lossy WebP needs the VP8 decoder");
                case 0x4C385056 when !got: // VP8L
                    DecodeLossless(chunk, f);
                    got = true;
                    break;
                case 0x58385056: // VP8X: the picture's own size wins
                    if (got) throw FFmpegException.InvalidData("Canvas dimensions are already set");
                    if (chunk.Length < 10) throw FFmpegException.InvalidData("webp: short VP8X chunk");
                    break;
                case 0x46495845 or 0x50434349 or 0x20504D58: // EXIF, ICCP, XMP
                    Log.Verbose("webp: metadata chunk ignored");
                    break;
            }
        }
        if (!got) throw FFmpegException.InvalidData("image data not found");
        return true;
    }

    private void DecodeLossless(ReadOnlySpan<byte> d, Frame f)
    {
        var (w, h) = WebpLossless.ReadHeader(d);
        ImageUtil.SetDimensions(Par, w, h);
        Par.PixelFormat = PixelFormat.Argb;
        var pixels = _lossless.Decode(d[5..], w, h);
        ImageUtil.GetBuffer(f, Par);
        var swap = Vector256.Create((byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12, 19, 18, 17, 16, 23, 22, 21, 20, 27, 26, 25, 24, 31, 30, 29, 28);
        for (int y = 0; y < h; y++)
        {
            var src = pixels.Slice(y * w, w);
            var dst = f.Row(0, y, w * 4);
            int x = 0;
            for (; x <= w - 8; x += 8) Vector256.Shuffle(Vector256.Create(src.Slice(x, 8)).AsByte(), swap).CopyTo(dst.Slice(x * 4, 32));
            for (; x < w; x++) BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(x * 4, 4), src[x]);
        }
        f.Flags |= FrameFlags.Lossless;
    }
}
