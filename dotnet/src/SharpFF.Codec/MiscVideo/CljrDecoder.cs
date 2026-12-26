// Port of libavcodec/cljrdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>Cirrus Logic AccuPak.</summary>
public sealed class CljrDecoder : Decoder
{
    public CljrDecoder(CodecParameters par, CodecOptions o) : base(par, o) => Par.PixelFormat = PixelFormat.Yuv411p;

    protected override void Decode(Packet pkt)
    {
        var src = pkt.Data;
        int w = Par.Width, h = Par.Height, cw = (w + 3) / 4;
        if (w <= 0 || h <= 0) throw SharpFFException.InvalidData("Invalid width or height");
        if (src.Length / h < w) throw SharpFFException.InvalidData("Resolution larger than buffer size. Invalid header?");
        var f = NewFrame();
        try
        {
            ImageUtil.GetBuffer(f, Par, Pictures);
            for (int y = 0; y < h; y++)
            {
                Span<byte> luma = f.Row(0, y, cw * 4), cb = f.Row(1, y, cw), cr = f.Row(2, y, cw);
                for (int x = 0; x < cw; x++)
                {
                    uint v = 0;
                    if (src.Length >= 4)
                    {
                        v = BinaryPrimitives.ReadUInt32BigEndian(src);
                        src = src[4..];
                    }
                    var p = luma.Slice(4 * x, 4);
                    p[3] = (byte)((v >> 27) * 33 >> 2);
                    p[2] = (byte)((v >> 22 & 31) * 33 >> 2);
                    p[1] = (byte)((v >> 17 & 31) * 33 >> 2);
                    p[0] = (byte)((v >> 12 & 31) * 33 >> 2);
                    cb[x] = (byte)((v >> 6 & 63) << 2);
                    cr[x] = (byte)((v & 63) << 2);
                }
            }
        }
        catch
        {
            Recycle(f);
            throw;
        }
        f.IsKey = true;
        f.PictureType = PictureType.I;
        SetTiming(f, pkt);
        Output(f);
    }
}
