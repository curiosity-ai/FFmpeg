// Ports of libavcodec/bmp.c, bmpenc.c and the 4/8 bit parts of msrledec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Images;

internal sealed class BmpDecoder(CodecParameters par, CodecOptions o) : ImageDecoder(par, o)
{
    private const uint Rgb = 0, Rle8 = 1, Rle4 = 2, Bitfields = 3;

    protected override bool DecodeImage(Packet pkt, Frame f)
    {
        ReadOnlySpan<byte> data = pkt.Data;
        int size = data.Length;
        if (size < 14) throw SharpFFException.InvalidData($"buf size too small ({size})");
        if (data[0] != 'B' || data[1] != 'M') throw SharpFFException.InvalidData("bad magic number");
        var r = new ByteReader(data) { Position = 2 };
        uint fsize = r.LE32();
        if ((uint)size < fsize)
        {
            Log.Error($"not enough data ({size} < {fsize}), trying to decode anyway");
            fsize = (uint)size;
        }
        r.Skip(4);
        uint hsize = r.LE32(), ihsize = r.LE32();
        if (ihsize + 14L > hsize) throw SharpFFException.InvalidData($"invalid header size {hsize}");
        if (fsize == 14 || fsize == ihsize + 14) fsize = (uint)size - 2;
        if (fsize <= hsize) throw SharpFFException.InvalidData($"Declared file size is less than header size ({fsize} < {hsize})");
        int width, height;
        switch (ihsize)
        {
            case 40 or 56 or 64 or 108 or 124: (width, height) = ((int)r.LE32(), (int)r.LE32()); break;
            case 12: (width, height) = (r.LE16(), r.LE16()); break;
            default: throw SharpFFException.NotSupported($"Information header size {ihsize}");
        }
        if (r.LE16() != 1) throw SharpFFException.InvalidData("invalid BMP header");
        int depth = r.LE16();
        uint comp = ihsize >= 40 ? r.LE32() : Rgb;
        if (comp > Bitfields) throw SharpFFException.InvalidData($"BMP coding {comp} not supported");
        uint m0 = 0, m1 = 0, m2 = 0, alpha = 0;
        if (comp == Bitfields)
        {
            r.Skip(20);
            (m0, m1, m2) = (r.LE32(), r.LE32(), r.LE32());
            if (ihsize > 40) alpha = r.LE32();
        }
        ImageUtil.SetDimensions(Par, width, Math.Abs((long)height));
        int w = Par.Width, h = Par.Height;
        uint palBytes = hsize - ihsize - 14;
        Par.PixelFormat = depth switch
        {
            32 when comp == Bitfields => (m0, m1, m2) switch
            {
                (0xFF000000, 0x00FF0000, 0x0000FF00) => alpha != 0 ? PixelFormat.Abgr : PixelFormat._0bgr,
                (0x00FF0000, 0x0000FF00, 0x000000FF) => alpha != 0 ? PixelFormat.Bgra : PixelFormat.Bgr0,
                (0x0000FF00, 0x00FF0000, 0xFF000000) => alpha != 0 ? PixelFormat.Argb : PixelFormat._0rgb,
                (0x000000FF, 0x0000FF00, 0x00FF0000) => alpha != 0 ? PixelFormat.Rgba : PixelFormat.Rgb0,
                _ => PixelFormat.None,
            },
            32 => PixelFormat.Bgra,
            24 => PixelFormat.Bgr24,
            16 when comp == Rgb => PixelFormat.Rgb555le,
            16 when comp == Bitfields => (m0, m1, m2) switch
            {
                (0xF800, 0x07E0, 0x001F) => PixelFormat.Rgb565le,
                (0x7C00, 0x03E0, 0x001F) => PixelFormat.Rgb555le,
                (0x0F00, 0x00F0, 0x000F) => PixelFormat.Rgb444le,
                _ => PixelFormat.None,
            },
            8 => palBytes > 0 ? PixelFormat.Pal8 : PixelFormat.Gray,
            1 or 4 when palBytes > 0 => PixelFormat.Pal8,
            _ => PixelFormat.None,
        };
        if (Par.PixelFormat == PixelFormat.None) throw SharpFFException.InvalidData("unsupported pixel format");

        var img = data[(int)hsize..];
        bool rle = comp is Rle4 or Rle8;
        long n = (((long)w * depth + 31) / 8) & ~3;
        if (n * h > img.Length && !rle)
        {
            n = ((long)w * depth + 7) / 8;
            if (n * h > img.Length) throw SharpFFException.InvalidData($"not enough data ({img.Length} < {n * h})");
            Log.Error("data size too small, assuming missing line alignment");
        }
        ImageUtil.GetBuffer(f, Par, Pictures);
        if (rle) f.Data(0)[..(h * f.Stride(0))].Clear();
        if (Par.PixelFormat == PixelFormat.Pal8) ReadPalette(data, f, depth, hsize, ihsize);

        if (rle)
        {
            if (depth == 4) MsRle.Decode4(f, img, height < 0);
            else if (depth == 8) MsRle.Decode8(f, img, height < 0);
            else throw SharpFFException.NotSupported($"RLE with depth {depth}");
        }
        else
        {
            for (int i = 0; i < h; i++)
            {
                var src = img.Slice((int)n * i, (int)n);
                int y = height > 0 ? h - 1 - i : i;
                switch (depth)
                {
                    case 1:
                        var d1 = f.Row(0, y, w);
                        for (int x = 0; x < w; x++) d1[x] = (byte)(src[x >> 3] >> (7 - (x & 7)) & 1);
                        break;
                    case 4:
                        var d4 = f.Row(0, y, w);
                        for (int x = 0; x < w; x++) d4[x] = (byte)((x & 1) == 0 ? src[x >> 1] >> 4 : src[x >> 1] & 15);
                        break;
                    default:
                        int used = w * (depth >> 3);
                        src[..used].CopyTo(f.Row(0, y, used));
                        break;
                }
            }
        }
        if (Par.PixelFormat == PixelFormat.Bgra && !HasAlpha(f)) f.PixelFormat = Par.PixelFormat = PixelFormat.Bgr0;
        return true;
    }

    private static bool HasAlpha(Frame f)
    {
        for (int y = 0; y < f.Height; y++)
        {
            var row = f.Row(0, y, f.Width * 4);
            for (int x = 3; x < row.Length; x += 4) if (row[x] != 0) return true;
        }
        return false;
    }

    private static void ReadPalette(ReadOnlySpan<byte> data, Frame f, int depth, uint hsize, uint ihsize)
    {
        var pal = f.Row(1, 0, 1024);
        pal.Clear();
        int colors = 1 << depth;
        int palBytes = (int)(hsize - ihsize - 14);
        if (ihsize >= 36)
        {
            int t = (int)new ByteReader(data) { Position = 46 }.LE32();
            if (t < 0 || t > 1 << depth) Log.Error($"Incorrect number of colors - {t:X} for bitdepth {depth}");
            else if (t != 0) colors = t;
        }
        else colors = Math.Min(256, palBytes / 3);
        var r = new ByteReader(data) { Position = 14 + (int)ihsize };
        bool os2 = palBytes < colors << 2;
        if (os2 && palBytes < colors * 3) throw SharpFFException.InvalidData("palette doesn't fit in packet");
        for (int i = 0; i < colors; i++) BinaryPrimitives.WriteUInt32LittleEndian(pal[(4 * i)..], 0xFF000000u | (os2 ? r.LE24() : r.LE32()));
    }
}

/// <summary>ff_msrle_decode for 8 bit output; errors end the picture early, as in C (the return value is ignored by bmp.c).</summary>
internal static class MsRle
{
    public static void Decode4(Frame f, ReadOnlySpan<byte> data, bool topDown)
    {
        var gb = new ByteReader(data);
        int w = f.Width, h = f.Height, line = h - 1, x = 0;
        while (line >= 0 && x <= w)
        {
            if (gb.Left <= 0) { Log.Error("MS RLE: bytestream overrun"); return; }
            int code = gb.U8();
            var row = f.Row(0, topDown ? h - 1 - line : line, w);
            if (code == 0)
            {
                int b = gb.U8();
                if (b == 0) { line--; x = 0; }
                else if (b == 1) return;
                else if (b == 2) { x += gb.U8(); line -= gb.U8(); }
                else
                {
                    int odd = b & 1, n = (b + 1) / 2;
                    if (x + 2 * n - odd > w || gb.Left < n) { Log.Error("MS RLE: frame/stream ptr just went out of bounds (copy)"); return; }
                    for (int i = 0; i < n; i++)
                    {
                        if (x >= w) break;
                        int v = gb.U8();
                        row[x++] = (byte)(v >> 4);
                        if (i + 1 == n && odd != 0) break;
                        if (x >= w) break;
                        row[x++] = (byte)(v & 15);
                    }
                    if ((n & 1) != 0) gb.Skip(1);
                }
                continue;
            }
            if (x + code > w + 1) { Log.Error("MS RLE: frame ptr just went out of bounds (run)"); return; }
            int p = gb.U8();
            for (int i = 0; i < code && x < w; i++) row[x++] = (byte)((i & 1) == 0 ? p >> 4 : p & 15);
        }
    }

    public static void Decode8(Frame f, ReadOnlySpan<byte> data, bool topDown)
    {
        var gb = new ByteReader(data);
        int stride = Math.Abs(f.Stride(0)), h = f.Height, line = h - 1, x = 0;
        while (gb.Left > 0)
        {
            var row = f.Row(0, topDown ? h - 1 - line : line, stride);
            int p1 = gb.U8();
            if (p1 != 0)
            {
                if (x + p1 > stride) continue;
                row.Slice(x, p1).Fill(gb.U8());
                x += p1;
                continue;
            }
            int p2 = gb.U8();
            if (p2 == 0)
            {
                if (--line < 0)
                {
                    if (gb.BE16() != 1) Log.Error("Next line is beyond picture bounds");
                    return;
                }
                x = 0;
            }
            else if (p2 == 1) return;
            else if (p2 == 2)
            {
                x += gb.U8();
                line -= gb.U8();
                if (line < 0 || x >= stride) { Log.Error("Skip beyond picture bounds"); return; }
            }
            else if (x + p2 > stride) gb.Skip(2);
            else if (gb.Left < p2) { Log.Error("bytestream overrun"); return; }
            else
            {
                gb.Copy(row.Slice(x, p2));
                x += p2;
                if ((p2 & 1) != 0) gb.Skip(1);
            }
        }
        Log.Warn("MS RLE warning: no end-of-picture code");
    }
}

internal sealed class BmpEncoder : Encoder
{
    public static readonly PixelFormat[] Formats = [PixelFormat.Bgra, PixelFormat.Bgr24, PixelFormat.Rgb565le, PixelFormat.Rgb555le, PixelFormat.Rgb444le,
        PixelFormat.Rgb8, PixelFormat.Bgr8, PixelFormat.Rgb4_byte, PixelFormat.Bgr4_byte, PixelFormat.Gray, PixelFormat.Pal8, PixelFormat.Monob];

    public BmpEncoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o) =>
        Par.BitsPerCodedSample = par.PixelFormat switch
        {
            PixelFormat.Bgra => 32,
            PixelFormat.Bgr24 => 24,
            PixelFormat.Rgb555le or PixelFormat.Rgb565le or PixelFormat.Rgb444le => 16,
            PixelFormat.Monob => 1,
            _ => 8,
        };

    protected override void Encode(Frame f)
    {
        Span<uint> pal = stackalloc uint[256];
        int bits = Par.BitsPerCodedSample, entries = 0, w = f.Width, h = f.Height;
        uint compression = 0;
        switch (f.PixelFormat)
        {
            case PixelFormat.Rgb444le: (compression, entries, pal[0], pal[1], pal[2]) = (3, 3, 0x0F00, 0x00F0, 0x000F); break;
            case PixelFormat.Rgb565le: (compression, entries, pal[0], pal[1], pal[2]) = (3, 3, 0xF800, 0x07E0, 0x001F); break;
            case PixelFormat.Pal8: ImageUtil.ReadPalette(f.Row(1, 0, 1024), pal); entries = 256; break;
            case PixelFormat.Monob: (entries, pal[0], pal[1]) = (2, 0, 0xFFFFFF); break;
            default: if (bits == 8) { ImageUtil.SystematicPalette(pal, f.PixelFormat); entries = 256; } break;
        }
        int line = (int)(((long)w * bits + 7) >> 3), pad = (4 - line) & 3, image = checked(h * (line + pad)), hsize = 54 + entries * 4;
        var pkt = NewPacket();
        var b = new ByteWriter(pkt.Alloc(image + hsize));
        b.U8('B');
        b.U8('M');
        b.LE32((uint)(image + hsize));
        b.LE32(0);
        b.LE32((uint)hsize);
        b.LE32(40);
        b.LE32((uint)w);
        b.LE32((uint)h);
        b.LE16(1);
        b.LE16(bits);
        b.LE32(compression);
        b.LE32((uint)image);
        for (int i = 0; i < 4; i++) b.LE32(0);
        for (int i = 0; i < entries; i++) b.LE32(pal[i] & 0xFFFFFF);
        for (int y = h - 1; y >= 0; y--)
        {
            b.Write(f.Row(0, y, line));
            b.Fill(0, pad);
        }
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (f.Pts, f.Pts, f.Duration, PacketFlags.Key);
        Output(pkt);
    }
}
