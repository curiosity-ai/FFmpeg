// Port of libavcodec/cdxl.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.Games;

/// <summary>Commodore CDXL: pictures in bit planes, with a palette or in the "hold and modify" modes of the Amiga, or plain RGB.</summary>
internal sealed class CdxlDecoder(CodecParameters par, CodecOptions o) : GameVideoDecoder(par, o)
{
    private const int HeaderSize = 32;
    /// <summary>The arrangement of the bits: a plane after the other, a line of all planes after the other, or whole pixels.</summary>
    private const int BitPlanes = 0x00, BitLines = 0x80, Chunky = 0x20;

    private byte[] _line = [];

    protected override bool DecodePicture(Packet pkt, Frame f)
    {
        var data = pkt.Data;
        if (data.Length < HeaderSize) throw SharpFFException.InvalidData("packet too small");
        int type = data[0], encoding = data[1] & 7, format = data[1] & 0xE0, depth = data[19];
        int width = BinaryPrimitives.ReadUInt16BigEndian(data[14..]), height = BinaryPrimitives.ReadUInt16BigEndian(data[16..]), paletteSize = BinaryPrimitives.ReadUInt16BigEndian(data[20..]);
        if (type > 1 || paletteSize > (type == 1 ? 512 : 768) || data.Length < paletteSize + HeaderSize || depth < 1) throw SharpFFException.InvalidData("invalid header");
        if (format is not (BitPlanes or BitLines or Chunky)) throw SharpFFException.NotSupported($"Pixel format 0x{format:x}");
        ImageUtil.SetDimensions(Par, width, height);

        int alignedWidth = format == Chunky ? width : width + 15 & ~15;
        ReadOnlySpan<byte> paletteData = data.Slice(HeaderSize, paletteSize), pixels = data[(HeaderSize + paletteSize)..];
        if (pixels.Length < alignedWidth * height * (long)depth / 8) throw SharpFFException.InvalidData("packet too small");
        if (encoding == 0 && paletteSize != 0 && depth <= 8 && format != Chunky) Par.PixelFormat = PixelFormat.Pal8;
        else if (encoding == 1 && depth is 6 or 8 && format != Chunky)
        {
            if (paletteSize != 1 << depth - 1) throw SharpFFException.InvalidData("invalid palette size");
            Par.PixelFormat = PixelFormat.Bgr24;
        }
        else if (encoding == 0 && depth == 24 && format == Chunky && paletteSize == 0) Par.PixelFormat = PixelFormat.Rgb24;
        else throw SharpFFException.NotSupported($"Encoding {encoding}, bpp {depth} and format 0x{format:x}");
        Allocate(f);

        Span<uint> palette = stackalloc uint[256];
        palette.Clear();
        int colors = ReadPalette(paletteData, type == 1, palette), stride = f.Stride(0);
        var dst = f.Data(0);
        if (Par.PixelFormat == PixelFormat.Rgb24)
        {
            for (int y = 0; y < height; y++) pixels.Slice(y * width * 3, width * 3).CopyTo(dst[(y * stride)..]);
            return true;
        }

        // The distances between lines, and between the planes of a line.
        int lineSize = alignedWidth / 8, lineStep = format == BitLines ? lineSize * depth : lineSize, planeStep = format == BitLines ? lineSize : lineSize * height;
        if (Par.PixelFormat == PixelFormat.Pal8)
        {
            ImageUtil.WritePalette(palette, f.Data(1));
            for (int y = 0; y < height; y++) JoinPlanes(pixels[(y * lineStep)..], planeStep, depth, dst.Slice(y * stride, alignedWidth));
            return true;
        }
        if (_line.Length < alignedWidth) _line = new byte[alignedWidth];
        Span<uint> keep = stackalloc uint[256], set = stackalloc uint[256];
        BuildModifiers(palette, colors, depth, keep, set);
        for (int y = 0; y < height; y++)
        {
            var line = _line.AsSpan(0, alignedWidth);
            JoinPlanes(pixels[(y * lineStep)..], planeStep, depth, line);
            Modify(line[..width], keep, set, palette[0], dst.Slice(y * stride, 3 * width + 1));
        }
        return true;
    }

    /// <summary>import_palette: 12 or 24 bits per colour; returns their number.</summary>
    private static int ReadPalette(ReadOnlySpan<byte> src, bool small, Span<uint> palette)
    {
        int n = src.Length / (small ? 2 : 3);
        for (int i = 0; i < n; i++)
        {
            uint v;
            if (small)
            {
                v = BinaryPrimitives.ReadUInt16BigEndian(src[(2 * i)..]);
                v = ((v & 0xF00) << 8 | (v & 0xF0) << 4 | v & 0xF) * 0x11;
            }
            else v = (uint)(src[3 * i] << 16 | src[3 * i + 1] << 8 | src[3 * i + 2]);
            palette[i] = 0xFF000000 | v;
        }
        return n;
    }

    /// <summary>The bits of a byte in a byte each, the highest one first.</summary>
    private static readonly ulong[] s_spread = [.. Enumerable.Range(0, 256).Select(static v => BinaryPrimitives.ReverseEndianness(Enumerable.Range(0, 8).Aggregate(0UL, (r, i) => r | (ulong)(uint)(v >> i & 1) << 8 * i)))];

    /// <summary>bitplanar2chunky, bitline2chunky: a line whose bits are in planes.</summary>
    private static void JoinPlanes(ReadOnlySpan<byte> src, int planeStep, int depth, Span<byte> dst)
    {
        ReadOnlySpan<ulong> spread = s_spread.AsSpan(0, 256);
        for (int x = 0; dst.Length >= 8; x++, dst = dst[8..])
        {
            ulong v = 0;
            for (int p = 0, o = x; p < depth; p++, o += planeStep) v |= spread[src[o]] << p;
            BinaryPrimitives.WriteUInt64LittleEndian(dst, v);
        }
    }

    /// <summary>What every value does with the colour before it: the bits that stay, and those that it sets. The highest bit marks missing colours.</summary>
    private static void BuildModifiers(ReadOnlySpan<uint> palette, int colors, int depth, Span<uint> keep, Span<uint> set)
    {
        int bits = depth - 2;
        for (int i = 0; i < 1 << depth; i++)
        {
            int index = i & (1 << bits) - 1, operation = i >> bits;
            if (operation == 0)
            {
                (keep[i], set[i]) = (0, index < colors ? palette[index] & 0xFFFFFF : 1u << 31);
                continue;
            }
            // blue, red or green
            int shift = operation switch { 1 => 0, 2 => 16, _ => 8 };
            // With six bits per component, the lowest two stay.
            (keep[i], set[i]) = depth == 6 ? (0xFFFFFF & ~(0xFFu << shift), (uint)index * 0x11 << shift) : (0xFFFFFF & ~(0xFCu << shift), (uint)index << 2 + shift);
        }
    }

    /// <summary>A line of cdxl_decode_ham6 or cdxl_decode_ham8.</summary>
    private static void Modify(ReadOnlySpan<byte> line, ReadOnlySpan<uint> keep, ReadOnlySpan<uint> set, uint color, Span<byte> dst)
    {
        keep = keep[..256];
        set = set[..256];
        uint all = 0;
        color &= 0xFFFFFF;
        for (int x = 0; x < line.Length; x++)
        {
            uint v = set[line[x]];
            color = color & keep[line[x]] | v;
            all |= v;
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(3 * x, 4), color);
        }
        if (all >> 31 != 0) throw SharpFFException.InvalidData("no such color");
    }
}
