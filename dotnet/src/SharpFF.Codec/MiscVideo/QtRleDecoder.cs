// Port of libavcodec/qtrle.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>QuickTime Animation (RLE) with 1, 2, 4, 8, 16, 24 and 32 bits per pixel.</summary>
public sealed class QtRleDecoder : KeptFrameDecoder
{
    private bool _palettePending;

    public QtRleDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        Par.PixelFormat = Par.BitsPerCodedSample switch
        {
            1 or 2 or 4 or 8 or 33 or 34 or 36 or 40 => PixelFormat.Pal8,
            16 => PixelFormat.Rgb555le,
            24 => PixelFormat.Rgb24,
            32 => PixelFormat.Argb,
            _ => throw SharpFFException.InvalidData($"Unsupported colorspace: {Par.BitsPerCodedSample} bits/sample?"),
        };
    }

    protected override void Decode(Packet pkt)
    {
        var g = new ByteReader(pkt.Data);
        bool pal8 = Par.PixelFormat == PixelFormat.Pal8;
        // the container sends each palette once: keep it even if the packet is rejected or does not change the picture
        if (pal8 && CopyPalette(pkt)) _palettePending = true;

        bool duplicate = pkt.Size < 8, update;
        if (!duplicate)
        {
            int size = (int)(g.BE32() & 0x3FFFFFFF), start = 0, height = Par.Height;
            if (size - pkt.Size > size * 95L / 100) throw SharpFFException.InvalidData("qtrle: packet too small"); // discard_damaged_percentage
            if ((g.BE16() & 8) != 0)
            {
                if (pkt.Size < 14) duplicate = true;
                else
                {
                    start = g.BE16();
                    g.Skip(2);
                    height = g.BE16();
                    g.Skip(2);
                    duplicate = height > Par.Height - start;
                }
            }
            if (!duplicate)
            {
                Reget();
                int stride = Kept.Stride(0);
                var pixels = Kept.Data(0)[..(stride * Par.Height)];
                switch (Par.BitsPerCodedSample & 31)
                {
                    case 1: Decode1(ref g, pixels, stride, start, height); break;
                    case 0 or 8: DecodeRuns4(g.Rest, pixels, stride, start, height, partial: pal8); break;
                    case var bpp: DecodeRuns(ref g, pixels, stride, start, height, bpp); break;
                }
            }
        }
        if (!Kept.HasBuffers) throw SharpFFException.InvalidData("qtrle: no picture yet");
        update = duplicate ? _palettePending && !Kept.Data(1)[..1024].SequenceEqual(Palette) : pal8;
        if (duplicate && update) Reget(); // the picture stays, the palette does not
        if (update) Palette.CopyTo(Kept.Data(1));
        _palettePending = false;
        // the bitstream has no frame type, so trust the sync samples of the container
        bool key = (pkt.Flags & PacketFlags.Key) != 0;
        OutputKept(pkt, key, key ? PictureType.I : PictureType.P);
    }

    private static bool Outside(int pos, int n, int limit)
    {
        if (pos + n <= limit && pos + n >= 0) return false;
        Log.Error($"Problem: pixel_ptr = {pos + n}, pixel_limit = {limit}");
        return true;
    }

    private static void Unpack(Span<byte> dst, int v, int bits)
    {
        int mask = (1 << bits) - 1;
        for (int i = 0, s = 8 - bits; i < dst.Length; i++, s -= bits) dst[i] = (byte)(v >> s & mask);
    }

    private static void Decode1(ref ByteReader g, Span<byte> pixels, int stride, int start, int lines)
    {
        // a set top bit of skip is taken as "go to the next line", also in front of the first line, hence one line more
        int row = stride * start - stride, pos = row;
        Span<byte> pair = stackalloc byte[16];
        for (lines++; lines != 0;)
        {
            int skip = g.U8(), code = (sbyte)g.U8();
            if (code == 0) break;
            if ((skip & 0x80) != 0)
            {
                lines--;
                row += stride;
                pos = row + 16 * (skip & 0x7F);
            }
            else pos += 16 * skip;
            if (Outside(pos, 0, pixels.Length)) return;
            if (code == -1) continue;
            int n = Math.Abs(code);
            if (code < 0)
            {
                Unpack(pair[..8], g.U8(), 1);
                Unpack(pair[8..], g.U8(), 1);
            }
            if (Outside(pos, 16 * n, pixels.Length)) return;
            for (; n > 0; n--, pos += 16)
            {
                if (code > 0)
                {
                    Unpack(pair[..8], g.U8(), 1);
                    Unpack(pair[8..], g.U8(), 1);
                }
                pair.CopyTo(pixels[pos..]);
            }
        }
    }

    /// <summary>qtrle_decode_2n4bpp, 16 and 24bpp: runs and copies of 4 bytes of pixels of 2 or 4 bits, or of one larger pixel.</summary>
    private static void DecodeRuns(ref ByteReader g, Span<byte> pixels, int stride, int start, int lines, int bpp)
    {
        int unit = bpp switch { 2 => 16, 4 => 8, _ => bpp >> 3 }; // bytes in the picture
        Span<byte> pattern = stackalloc byte[16];
        pattern = pattern[..unit];
        for (int row = stride * start; lines > 0; lines--, row += stride)
        {
            int pos = row + unit * (g.U8() - 1);
            if (Outside(pos, 0, pixels.Length)) return;
            for (int code; (code = (sbyte)g.U8()) != -1;)
            {
                if (g.Left < 1) return;
                if (code == 0)
                {
                    pos += unit * (g.U8() - 1);
                    if (Outside(pos, 0, pixels.Length)) return;
                    continue;
                }
                int n = unit * Math.Abs(code);
                if (code < 0) Read(ref g, pattern, bpp);
                if (Outside(pos, n, pixels.Length)) return;
                var dst = pixels.Slice(pos, n);
                pos += n;
                if (code < 0)
                {
                    pattern.CopyTo(dst);
                    for (int done = unit; done < n; done *= 2) dst[..Math.Min(done, n - done)].CopyTo(dst[done..]);
                }
                else if (bpp > 8 && g.Left >= n)
                {
                    g.Copy(dst);
                    if (bpp == 16) Swap(dst);
                }
                else for (; dst.Length > 0; dst = dst[unit..]) Read(ref g, dst[..unit], bpp);
            }
        }
    }

    /// <summary>The same for units of 4 bytes, which are one pixel or four of a palette. Most runs and copies are short.</summary>
    private static void DecodeRuns4(ReadOnlySpan<byte> data, Span<byte> pixels, int stride, int start, int lines, bool partial)
    {
        const int Unit = 4;
        int at = 0;
        for (int row = stride * start; lines > 0; lines--, row += stride)
        {
            int pos = row + Unit * ((at < data.Length ? data[at++] : 0) - 1);
            if (Outside(pos, 0, pixels.Length)) return;
            while (true)
            {
                int code = at < data.Length ? (sbyte)data[at++] : 0;
                if (code == -1) break;
                if (at >= data.Length) return;
                if (code == 0)
                {
                    pos += Unit * (data[at++] - 1);
                    if (Outside(pos, 0, pixels.Length)) return;
                    continue;
                }
                int size = Unit * Math.Abs(code), needed = code < 0 ? Unit : size;
                if ((uint)(pos + size) > (uint)pixels.Length)
                {
                    Outside(pos, size, pixels.Length);
                    return;
                }
                var to = pixels.Slice(pos, size);
                pos += size;
                if (needed > data.Length - at)
                {
                    if (code < 0) to.Clear();
                    else CopyEnd(data[at..], to, partial);
                    at = data.Length;
                }
                else if (code < 0)
                {
                    uint value = BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
                    for (int i = 0; i <= to.Length - 4; i += 4) BinaryPrimitives.WriteUInt32LittleEndian(to[i..], value);
                    at += Unit;
                }
                else
                {
                    var from = data.Slice(at, size);
                    at += size;
                    if (size > 64) from.CopyTo(to);
                    else
                        for (int i = 0; i <= from.Length - 4; i += 4) BinaryPrimitives.WriteUInt32LittleEndian(to[i..], BinaryPrimitives.ReadUInt32LittleEndian(from[i..]));
                }
            }
        }
    }

    /// <summary>At the end of the data the rest stays as it is with a palette, else whole pixels are copied and the others are 0.</summary>
    private static void CopyEnd(ReadOnlySpan<byte> data, Span<byte> to, bool partial)
    {
        if (!partial)
        {
            data = data[..(data.Length & ~3)];
            to[data.Length..].Clear();
        }
        data.CopyTo(to);
    }

    private static void Read(ref ByteReader g, scoped Span<byte> dst, int bpp)
    {
        if (bpp < 8)
        {
            for (int per = 8 / bpp; dst.Length > 0; dst = dst[per..]) Unpack(dst[..per], g.U8(), bpp);
            return;
        }
        if (g.Left < dst.Length)
        {
            g.Skip(dst.Length);
            dst.Clear();
            return;
        }
        g.Copy(dst);
        if (bpp == 16) Swap(dst);
    }

    private static void Swap(Span<byte> d)
    {
        for (; d.Length >= 2; d = d[2..]) BinaryPrimitives.WriteUInt16LittleEndian(d, BinaryPrimitives.ReadUInt16BigEndian(d));
    }
}
