// Port of libavcodec/msvideo1.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>Microsoft Video 1 (CRAM, MSVC): 4x4 blocks with 1, 2 or 8 colours.</summary>
public sealed class MsVideo1Decoder : KeptFrameDecoder
{
    private readonly bool _pal8;

    public MsVideo1Decoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        if (Par.Width < 4 || Par.Height < 4) throw SharpFFException.InvalidData("msvideo1: picture too small");
        _pal8 = Par.BitsPerCodedSample == 8;
        Par.PixelFormat = _pal8 ? PixelFormat.Pal8 : PixelFormat.Rgb555le;
        if (_pal8 && Par.ExtraData.Length >= 1024) Par.ExtraData.AsSpan(0, 1024).CopyTo(Palette);
    }

    protected override void ResetState() { } // no flush function in C

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size < Par.Width / 4 * (Par.Height / 4) / 512) throw SharpFFException.InvalidData("Packet is too small");
        Reget();
        if (_pal8) CopyPalette(pkt);
        bool complete = _pal8 ? Decode8(pkt.Data) : Decode16(pkt.Data);
        if (!complete) Log.Error("MS Video-1 warning: stream_ptr out of bounds");
        else if (_pal8) Palette.CopyTo(Kept.Data(1));
        OutputKept(pkt);
    }

    private bool Decode8(ReadOnlySpan<byte> buf)
    {
        int pos = 0, skip = 0, wide = Par.Width / 4, stride = Kept.Stride(0);
        var pixels = Kept.Data(0);
        Span<byte> map = stackalloc byte[16];
        for (int by = Par.Height / 4 - 1; by >= 0; by--)
            for (int bx = 0; bx < wide; bx++)
            {
                if (skip > 0) { skip--; continue; }
                if (pos + 2 > buf.Length) return false;
                int a = buf[pos], b = buf[pos + 1], flags = b << 8 | a;
                pos += 2;
                if ((b & 0xFC) == 0x84)
                {
                    skip = ((b - 0x84) << 8) + a - 1;
                    if (skip < 0) skip = int.MaxValue; // as in C, where any value but 0 skips
                    continue;
                }
                if (b is >= 0x80 and < 0x90) map.Fill((byte)a);
                else
                {
                    int n = b < 0x80 ? 2 : 8;
                    if (pos + n > buf.Length) return false;
                    var c = buf.Slice(pos, n);
                    pos += n;
                    for (int i = 0; i < 16; i++) map[i] = c[(n == 8 ? i >> 1 & 4 | i & 2 : 0) + (~flags >> i & 1)];
                }
                for (int y = 0, p = (by * 4 + 3) * stride + bx * 4; y < 4; y++, p -= stride) map.Slice(4 * y, 4).CopyTo(pixels[p..]);
            }
        return true;
    }

    private bool Decode16(ReadOnlySpan<byte> buf)
    {
        int pos = 0, skip = 0, wide = Par.Width / 4, stride = Kept.Stride(0);
        var pixels = Kept.Data(0);
        Span<byte> map = stackalloc byte[32];
        for (int by = Par.Height / 4 - 1; by >= 0; by--)
            for (int bx = 0; bx < wide; bx++)
            {
                if (skip > 0) { skip--; continue; }
                if (pos + 2 > buf.Length) return false;
                int a = buf[pos], b = buf[pos + 1], flags = b << 8 | a;
                pos += 2;
                if ((b & 0xFC) == 0x84)
                {
                    skip = ((b - 0x84) << 8) + a - 1;
                    if (skip < 0) skip = int.MaxValue;
                    continue;
                }
                if (b >= 0x80)
                    for (int i = 0; i < 16; i++) BinaryPrimitives.WriteUInt16LittleEndian(map[(2 * i)..], (ushort)(flags & 0x7FFF));
                else
                {
                    if (pos + 4 > buf.Length) return false;
                    bool eight = (buf[pos + 1] & 0x80) != 0;
                    int n = eight ? 16 : 4;
                    if (pos + n > buf.Length) return false;
                    var c = buf.Slice(pos, n);
                    pos += n;
                    for (int i = 0; i < 16; i++) c.Slice(2 * ((eight ? i >> 1 & 4 | i & 2 : 0) + (~flags >> i & 1)), 2).CopyTo(map[(2 * i)..]);
                }
                for (int y = 0, p = (by * 4 + 3) * stride + bx * 8; y < 4; y++, p -= stride) map.Slice(8 * y, 8).CopyTo(pixels[p..]);
            }
        return true;
    }
}
