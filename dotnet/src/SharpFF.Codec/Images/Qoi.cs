// Ports of libavcodec/qoidec.c and qoienc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.Images;

internal static class Qoi
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Hash(uint px) => (int)((px & 0xFF) * 3 + (px >> 8 & 0xFF) * 5 + (px >> 16 & 0xFF) * 7 + (px >> 24) * 11) & 63;
}

internal sealed class QoiDecoder(CodecParameters par, CodecOptions o) : ImageDecoder(par, o)
{
    protected override bool DecodeImage(Packet pkt, Frame f)
    {
        ReadOnlySpan<byte> d = pkt.Data;
        if (d.Length < 20) throw SharpFFException.InvalidData("QOI packet too small");
        uint w = BinaryPrimitives.ReadUInt32BigEndian(d[4..]), h = BinaryPrimitives.ReadUInt32BigEndian(d[8..]);
        int channels = d[12];
        if (d[13] == 1) Par.ColorTransfer = 8; else if (d[13] != 0) throw SharpFFException.InvalidData("invalid QOI colorspace");
        ImageUtil.SetDimensions(Par, (int)w, (int)h);
        Par.PixelFormat = channels switch { 3 => PixelFormat.Rgb24, 4 => PixelFormat.Rgba, _ => throw SharpFFException.InvalidData("invalid QOI channel count") };
        ImageUtil.GetBuffer(f, Par, Pictures);

        Span<uint> index = stackalloc uint[64];
        index.Clear();
        uint px = 0xFF000000;
        int run = 0, pos = 14, rowBytes = Par.Width * channels;
        bool end = false;
        for (int y = 0; y < Par.Height; y++)
        {
            var row = f.Row(0, y, rowBytes);
            if (end) { row.Clear(); continue; }
            for (int x = 0; x < row.Length; x += channels)
            {
                if (run > 0) run--;
                else if (d.Length - pos > 4)
                {
                    int c = d[pos++];
                    switch (c >> 6)
                    {
                        case 0: px = index[c]; break;
                        case 1:
                            px = AddRgb(px, (c >> 4 & 3) - 2, (c >> 2 & 3) - 2, (c & 3) - 2);
                            break;
                        case 2:
                            int b2 = d[pos++], vg = (c & 0x3f) - 32;
                            px = AddRgb(px, vg - 8 + (b2 >> 4), vg, vg - 8 + (b2 & 15));
                            break;
                        default:
                            if (c == 0xfe)
                            {
                                px = px & 0xFF000000 | BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(pos, 4)) & 0xFFFFFF;
                                pos += 3;
                            }
                            else if (c == 0xff)
                            {
                                px = BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(pos, 4));
                                pos += 4;
                            }
                            else run = c & 0x3f;
                            break;
                    }
                    index[Qoi.Hash(px)] = px;
                }
                else
                {
                    row[x..].Clear();
                    end = true;
                    break;
                }
                if (channels == 4) BinaryPrimitives.WriteUInt32LittleEndian(row.Slice(x, 4), px);
                else
                {
                    var t = row.Slice(x, 3);
                    t[0] = (byte)px;
                    t[1] = (byte)(px >> 8);
                    t[2] = (byte)(px >> 16);
                }
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint AddRgb(uint px, int r, int g, int b) =>
        px & 0xFF000000 | (px + (uint)r) & 0xFF | ((px >> 8) + (uint)g & 0xFF) << 8 | ((px >> 16) + (uint)b & 0xFF) << 16;
}

internal sealed class QoiEncoder(CodecParameters par, Rational tb, CodecOptions o) : Encoder(par, tb, o)
{
    public static readonly PixelFormat[] Formats = [PixelFormat.Rgba, PixelFormat.Rgb24];

    protected override void Encode(Frame f)
    {
        int ch = f.PixelFormat == PixelFormat.Rgba ? 4 : 3, w = f.Width, h = f.Height;
        var pkt = NewPacket();
        var buf = pkt.Alloc(checked(w * h * (ch + 1) + 22));
        "qoif"u8.CopyTo(buf);
        BinaryPrimitives.WriteInt32BigEndian(buf[4..], w);
        BinaryPrimitives.WriteInt32BigEndian(buf[8..], h);
        buf[12] = (byte)ch;
        buf[13] = (byte)(f.ColorTransfer == 8 ? 1 : 0);
        Span<uint> index = stackalloc uint[64];
        index.Clear();
        uint prev = 0xFF000000;
        int run = 0, p = 14;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> row = f.Row(0, y, w * ch);
            for (int x = 0; x < row.Length; x += ch)
            {
                uint px;
                if (ch == 4) px = BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(x, 4));
                else
                {
                    var t = row.Slice(x, 3);
                    px = (uint)(t[0] | t[1] << 8 | t[2] << 16) | 0xFF000000;
                }
                if (px == prev)
                {
                    if (++run == 62) { buf[p++] = 0xc0 | 61; run = 0; }
                    continue;
                }
                if (run > 0) { buf[p++] = (byte)(0xc0 | run - 1); run = 0; }
                int hash = Qoi.Hash(px);
                if (index[hash] == px) buf[p++] = (byte)hash;
                else
                {
                    index[hash] = px;
                    if ((px ^ prev) >> 24 == 0)
                    {
                        int vr = (sbyte)(px - prev), vg = (sbyte)((px >> 8) - (prev >> 8)), vb = (sbyte)((px >> 16) - (prev >> 16));
                        int gr = (sbyte)(vr - vg), gb = (sbyte)(vb - vg);
                        if ((uint)(vr + 2) < 4 && (uint)(vg + 2) < 4 && (uint)(vb + 2) < 4)
                            buf[p++] = (byte)(0x40 | vr + 2 << 4 | vg + 2 << 2 | vb + 2);
                        else if ((uint)(gr + 8) < 16 && (uint)(vg + 32) < 64 && (uint)(gb + 8) < 16)
                        {
                            buf[p++] = (byte)(0x80 | vg + 32);
                            buf[p++] = (byte)(gr + 8 << 4 | gb + 8);
                        }
                        else
                        {
                            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(p, 4), px << 8 | 0xfe);
                            p += 4;
                        }
                    }
                    else
                    {
                        buf[p++] = 0xff;
                        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(p, 4), px);
                        p += 4;
                    }
                }
                prev = px;
            }
        }
        if (run > 0) buf[p++] = (byte)(0xc0 | run - 1);
        BinaryPrimitives.WriteUInt64BigEndian(buf[p..], 1);
        pkt.Shrink(p + 8);
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (f.Pts, f.Pts, f.Duration, PacketFlags.Key);
        Output(pkt);
    }
}
