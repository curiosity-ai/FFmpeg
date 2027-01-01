// Ports of libavcodec/targa.c, targaenc.c and rle.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Images;

internal sealed class TargaDecoder(CodecParameters par, CodecOptions o) : ImageDecoder(par, o)
{
    private const int Rle = 8, Bw = 3;

    /// <summary>advance_line: next row index in file order, or -1.</summary>
    private static int Advance(int y, int h, int interleave)
    {
        y += interleave;
        if (y < h) return y;
        y = (y + 1) & (interleave - 1);
        return y != 0 && y < h ? y : -1;
    }

    protected override bool DecodeImage(Packet pkt, Frame f)
    {
        var gb = new ByteReader(pkt.Data);
        int idLen = gb.U8(), pal = gb.U8(), compr = gb.U8(), first = gb.LE16(), colors = gb.LE16(), csize = gb.U8();
        gb.Skip(4);
        int w = gb.LE16(), h = gb.LE16(), bpp = gb.U8(), flags = gb.U8();
        if (pal == 0 && (first | colors | csize) != 0) first = colors = csize = 0;
        if (gb.Left < idLen + 2 * colors) throw SharpFFException.InvalidData("Not enough data to read header");
        gb.Skip(idLen);
        Par.PixelFormat = bpp switch
        {
            8 => (compr & ~Rle) == Bw ? PixelFormat.Gray : PixelFormat.Pal8,
            15 or 16 => PixelFormat.Rgb555le,
            24 => PixelFormat.Bgr24,
            32 => PixelFormat.Bgra,
            _ => throw SharpFFException.InvalidData($"Bit depth {bpp} is not supported"),
        };
        if (colors != 0 && colors + first > 256) throw SharpFFException.InvalidData($"Incorrect palette: {colors} colors with offset {first}");
        ImageUtil.SetDimensions(Par, w, h);
        if ((compr & ~Rle) == 0) return false;
        int depth = (bpp + 1) >> 3, line = w * depth;
        if ((compr & Rle) == 0 && gb.Left < (long)line * h) throw SharpFFException.InvalidData("Not enough data available for image");
        ImageUtil.GetBuffer(f, Par, Pictures);
        bool topDown = (flags & 0x20) != 0;
        int interleave = (flags & 0x40) != 0 ? 2 : (flags & 0x80) != 0 ? 4 : 1;
        if (Par.PixelFormat == PixelFormat.Pal8) f.Row(1, 0, 1024).Clear();
        if (colors != 0) ReadPalette(ref gb, f, first, colors, csize);

        if ((compr & Rle) != 0) DecodeRle(ref gb, f, w, h, depth, topDown, interleave);
        else
        {
            if (gb.Left < (long)line * h) throw SharpFFException.InvalidData("Not enough data available for image");
            for (int y = 0; y >= 0; y = Advance(y, h, interleave)) gb.Copy(f.Row(0, topDown ? y : h - 1 - y, line));
        }
        if ((flags & 0x10) != 0 && bpp != 15)
            for (int y = 0; y < h; y++)
            {
                var row = f.Row(0, y, line);
                row.Reverse();
                if (depth == 2) for (int x = 0; x < line; x += 2) (row[x], row[x + 1]) = (row[x + 1], row[x]);
                else if (depth == 3) for (int x = 0; x < line; x += 3) (row[x], row[x + 2]) = (row[x + 2], row[x]);
                else if (depth == 4) for (int x = 0; x < line; x += 4) row.Slice(x, 4).Reverse();
            }
        return true;
    }

    private void ReadPalette(ref ByteReader gb, Frame f, int first, int colors, int csize)
    {
        int size = csize switch { 32 => 4, 24 => 3, 16 or 15 => 2, _ => throw SharpFFException.InvalidData($"Palette entry size {csize} bits is not supported") };
        if (Par.PixelFormat != PixelFormat.Pal8) { gb.Skip(colors * size); return; }
        if (gb.Left < colors * size) throw SharpFFException.InvalidData("Not enough data to read palette");
        var pal = f.Row(1, 0, 1024)[(first * 4)..];
        for (int i = 0; i < colors; i++)
        {
            uint v;
            if (size == 4) v = gb.LE32();
            else if (size == 3) v = 0xFF000000 | gb.LE24();
            else
            {
                v = gb.LE16();
                v = (v & 0x7C00) << 9 | (v & 0x03E0) << 6 | (v & 0x001F) << 3;
                v |= (v & 0xE0E0E0) >> 5 | 0xFF000000;
            }
            BinaryPrimitives.WriteUInt32LittleEndian(pal[(4 * i)..], v);
        }
    }

    private static void DecodeRle(ref ByteReader gb, Frame f, int w, int h, int depth, bool topDown, int interleave)
    {
        int y = 0, x = 0, count = 0, line = w * depth;
        Span<byte> tmp = stackalloc byte[depth];
        while (y >= 0)
        {
            if (gb.Left <= 0) throw SharpFFException.InvalidData("Ran out of data before end-of-image");
            int type = gb.U8();
            count = (type & 0x7F) + 1;
            bool rep = (type & 0x80) != 0;
            if (rep && gb.Copy(tmp) != depth) throw SharpFFException.InvalidData("Not enough data for RLE pixel");
            do
            {
                int n = Math.Min(count, w - x);
                var dst = f.Row(0, topDown ? y : h - 1 - y, line).Slice(x * depth, n * depth);
                if (rep)
                {
                    if (depth == 1) dst.Fill(tmp[0]);
                    else if (depth == 3) { byte a = tmp[0], b = tmp[1], c = tmp[2]; for (var d = dst; d.Length >= 3; d = d[3..]) (d[0], d[1], d[2]) = (a, b, c); }
                    else if (depth == 4) { uint v = BinaryPrimitives.ReadUInt32LittleEndian(tmp); for (var d = dst; d.Length >= 4; d = d[4..]) BinaryPrimitives.WriteUInt32LittleEndian(d, v); }
                    else for (int i = 0; i < dst.Length; i += depth) tmp.CopyTo(dst.Slice(i, depth));
                }
                else
                {
                    if (gb.Left < n * depth) throw SharpFFException.InvalidData("Not enough data for raw RLE packet");
                    gb.Copy(dst);
                }
                count -= n;
                x += n;
                if (x == w) { x = 0; y = Advance(y, h, interleave); }
            } while (y >= 0 && count > 0);
        }
        if (count != 0) throw SharpFFException.InvalidData("Packet went out of bounds");
    }
}

internal sealed class TargaEncoder : Encoder
{
    public static readonly PixelFormat[] Formats = [PixelFormat.Bgr24, PixelFormat.Bgra, PixelFormat.Rgb555le, PixelFormat.Gray, PixelFormat.Pal8];
    private readonly bool _rle;

    public TargaEncoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        if (par.Width > 0xffff || par.Height > 0xffff) throw SharpFFException.InvalidArgument("image dimensions too large");
        _rle = o.GetInt("rle", 1, 0, 1) != 0;
    }

    protected override void Encode(Frame f)
    {
        int w = f.Width, h = f.Height;
        var (bpp, kind, coded) = f.PixelFormat switch
        {
            PixelFormat.Pal8 => (1, 1, 8),
            PixelFormat.Gray => (1, 3, 0x28),
            PixelFormat.Rgb555le => (2, 2, 16),
            PixelFormat.Bgr24 => (3, 2, 24),
            PixelFormat.Bgra => (4, 2, 32),
            _ => throw SharpFFException.InvalidArgument("Pixel format not supported"),
        };
        Par.BitsPerCodedSample = coded;
        int size = PixelFormats.GetBufferSize(f.PixelFormat, w, h);
        var pkt = NewPacket();
        var d = pkt.Alloc(size + 45 + 1024);
        d[..18].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(d[12..], (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(d[14..], (ushort)h);
        d[2] = (byte)kind;
        d[16] = (byte)(bpp * 8);
        d[17] = (byte)(f.PixelFormat == PixelFormat.Bgra ? 0x28 : 0x20);
        int pos = 18;
        if (f.PixelFormat == PixelFormat.Pal8)
        {
            var pal = f.Row(1, 0, 1024);
            int entry = 3;
            for (int i = 3; i < 1024; i += 4) if (pal[i] != 0xFF) { entry = 4; break; }
            (d[1], d[6], d[7]) = (1, 1, (byte)(entry * 8));
            for (int i = 0; i < 256; i++) pal.Slice(4 * i, entry).CopyTo(d[(18 + entry * i)..]);
            pos += 256 * entry;
        }
        int data = _rle ? EncodeRle(d.Slice(pos, size), f, bpp, w, h) : -1;
        if (data >= 0) d[2] |= 8;
        else
        {
            data = 0;
            for (int y = 0; y < h; y++, data += w * bpp) f.Row(0, y, w * bpp).CopyTo(d[(pos + data)..]);
        }
        pos += data;
        "\0\0\0\0\0\0\0\0TRUEVISION-XFILE.\0"u8.CopyTo(d[pos..]);
        pkt.Shrink(pos + 26);
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (f.Pts, f.Pts, f.Duration, PacketFlags.Key);
        Output(pkt);
    }

    private static int EncodeRle(Span<byte> dst, Frame f, int bpp, int w, int h)
    {
        int o = 0;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> row = f.Row(0, y, w * bpp);
            for (int x = 0, count; x < w; x += count)
            {
                count = Count(row[(x * bpp)..], w - x, bpp, true);
                if (count > 1)
                {
                    if (o + bpp + 1 > dst.Length) return -1;
                    dst[o++] = (byte)(count + 0x7f);
                    row.Slice(x * bpp, bpp).CopyTo(dst[o..]);
                    o += bpp;
                }
                else
                {
                    count = Count(row[(x * bpp)..], w - x, bpp, false);
                    if (o + bpp * count >= dst.Length) return -1;
                    dst[o++] = (byte)(count - 1);
                    row.Slice(x * bpp, bpp * count).CopyTo(dst[o..]);
                    o += bpp * count;
                }
            }
        }
        return o;
    }

    /// <summary>ff_rle_count_pixels.</summary>
    private static int Count(ReadOnlySpan<byte> s, int len, int bpp, bool same)
    {
        int count = 1, max = Math.Min(127, len);
        for (int pos = bpp; count < max; pos += bpp, count++)
        {
            bool eq = bpp switch
            {
                1 => s[pos - 1] == s[pos],
                4 => BinaryPrimitives.ReadUInt32LittleEndian(s[(pos - 4)..]) == BinaryPrimitives.ReadUInt32LittleEndian(s[pos..]),
                3 => s[pos - 3] == s[pos] && s[pos - 2] == s[pos + 1] && s[pos - 1] == s[pos + 2],
                _ => s[pos - 2] == s[pos] && s[pos - 1] == s[pos + 1],
            };
            if (same == eq) continue;
            if (!same)
            {
                if (bpp == 1 && count + 1 < max && s[pos] != s[pos + 1]) continue;
                count--;
            }
            break;
        }
        return count;
    }
}
