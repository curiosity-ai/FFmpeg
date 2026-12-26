// Port of libavcodec/mss12.c (LGPL-2.1-or-later).
using System.Buffers.Binary;

namespace SharpFF.Codec.Mss;

/// <summary>A picture with one component that begins with the lowest line, so that the stride is negative.</summary>
/// <param name="Data">Its bytes.</param>
/// <param name="Start">Where the first line begins.</param>
/// <param name="Stride">The distance of two lines.</param>
internal readonly record struct Plane(byte[]? Data, int Start, int Stride)
{
    public bool IsEmpty => Data is null;
    public Span<byte> Line(int x, int y, int bytes) => Data.AsSpan(Start + y * Stride + x, bytes);
}

/// <summary>MSS12Context: what the slices of a picture have in common.</summary>
internal sealed class MssPicture(int width, int height)
{
    public readonly int Width = width, Height = height;
    public readonly uint[] Palette = new uint[256];
    /// <summary>The numbers of the colours, in this picture and in the one that motion vectors refer to.</summary>
    public Plane Indices, LastIndices;
    /// <summary>For MSS2: the colours, in three bytes, R first.</summary>
    public Plane Rgb, LastRgb;
    /// <summary>What to do with each pixel: one of the kinds in <see cref="RegionDecoder"/>.</summary>
    public Plane Mask;
    public bool IsKey;
    public int MotionX, MotionY;
    /// <summary>How many of the last colours can be changed.</summary>
    public int FreeColors;
    /// <summary>The line where the second slice begins, 0: there is none, negative: it is in the packets.</summary>
    public int SliceSplit;
    public bool IsDamaged = true;

    /// <summary>Gives pixels the colours of the palette.</summary>
    public static void Colorize(ReadOnlySpan<byte> indices, ReadOnlySpan<uint> palette, Span<byte> rgb)
    {
        for (; indices.Length > 1; indices = indices[1..], rgb = rgb[3..]) BinaryPrimitives.WriteUInt32BigEndian(rgb, palette[indices[0]] << 8);
        if (indices.IsEmpty) return;
        uint color = palette[indices[0]];
        BinaryPrimitives.WriteUInt16BigEndian(rgb, (ushort)(color >> 8));
        rgb[2] = (byte)color;
    }
}

/// <summary>SliceContext: decodes one slice, which is split into ever smaller rectangles. The methods return false if the data is damaged.</summary>
internal sealed class RegionDecoder
{
    /// <summary>Which rectangles come out of one: two above each other, two next to each other, or itself.</summary>
    private const int SplitVertically = 0, SplitHorizontally = 1;
    /// <summary>The kinds of rectangles and pixels between key pictures. All others are new.</summary>
    private const int CopyLast = 0x02, CopyMoved = 0x04, Same = 0x80;

    private readonly MssPicture _picture;
    private readonly ArithModel _intraRegion = new(2, ArithModel.Adaptive), _interRegion = new(2, ArithModel.Adaptive);
    private readonly ArithModel _split = new(3, ArithModel.High), _edge = new(2, ArithModel.High), _pivot = new(3, ArithModel.Low);
    private readonly PixelContext _pixels, _masks;

    /// <param name="picture">The picture.</param>
    /// <param name="version">0: MSS1, 1: MSS2.</param>
    /// <param name="colors">The number of colours.</param>
    public RegionDecoder(MssPicture picture, int version, int colors)
    {
        _picture = picture;
        _pixels = new(8, colors, false);
        _masks = new(version != 0 ? 3 : 2, colors, version != 0);
    }

    /// <summary>ff_mss12_slicecontext_reset.</summary>
    public void Reset()
    {
        _intraRegion.Reset();
        _interRegion.Reset();
        _split.Reset();
        _edge.Reset();
        _pivot.Reset();
        _pixels.Reset();
        _masks.Reset();
    }

    /// <summary>ff_mss12_decode_rect.</summary>
    public bool Decode(ArithCoder coder, int x, int y, int width, int height)
    {
        if (coder.IsAtEnd) return false;
        switch (coder.ReadSymbol(_split))
        {
            case SplitVertically:
                int line = ReadPivot(coder, height);
                return line >= 1 && Decode(coder, x, y, width, line) && Decode(coder, x, y + line, width, height - line);
            case SplitHorizontally:
                int column = ReadPivot(coder, width);
                return column >= 1 && Decode(coder, x, y, column, height) && Decode(coder, x + column, y, width - column, height);
            default:
                return _picture.IsKey ? DecodeIntra(coder, x, y, width, height) : DecodeInter(coder, x, y, width, height);
        }
    }

    /// <summary>decode_pivot: where to split, from one side or the other.</summary>
    private int ReadPivot(ArithCoder coder, int size)
    {
        bool fromEnd = coder.ReadSymbol(_edge) != 0;
        int v = coder.ReadSymbol(_pivot) + 1;
        if (v > 2)
        {
            int numbers = (size + 1) / 2 - 2;
            if (numbers <= 0) return -1;
            v = coder.ReadNumber(numbers) + 3;
        }
        return (uint)v >= (uint)size ? -1 : fromEnd ? size - v : v;
    }

    /// <summary>decode_region_intra: one colour or many.</summary>
    private bool DecodeIntra(ArithCoder coder, int x, int y, int width, int height)
    {
        var p = _picture;
        if (coder.ReadSymbol(_intraRegion) != 0)
        {
            if (!DecodeRegion(coder, _pixels, p.Indices, x, y, width, height)) return false;
            if (!p.Rgb.IsEmpty)
                for (int i = y; i < y + height; i++) MssPicture.Colorize(p.Indices.Line(x, i, width), p.Palette, p.Rgb.Line(3 * x, i, 3 * width));
            return true;
        }
        int color = _pixels.ReadPixel(coder);
        if (color < 0) return false;
        for (int i = y; i < y + height; i++) p.Indices.Line(x, i, width).Fill((byte)color);
        if (p.Rgb.IsEmpty) return true;
        var first = p.Rgb.Line(3 * x, y, 3 * width);
        MssPicture.Colorize(p.Indices.Line(x, y, width), p.Palette, first);
        for (int i = y + 1; i < y + height; i++) first.CopyTo(p.Rgb.Line(3 * x, i, 3 * width));
        return true;
    }

    /// <summary>decode_region.</summary>
    private static bool DecodeRegion(ArithCoder coder, PixelContext context, Plane plane, int x, int y, int width, int height)
    {
        ReadOnlySpan<byte> above = default, above2 = default;
        for (int i = y; i < y + height; i++)
        {
            var line = plane.Line(x, i, width);
            if (!context.ReadLine(coder, line, above, above2)) return false;
            above2 = above;
            above = line;
        }
        return true;
    }

    /// <summary>decode_region_inter.</summary>
    private bool DecodeInter(ArithCoder coder, int x, int y, int width, int height)
    {
        if (coder.ReadSymbol(_interRegion) != 0)
            return DecodeRegion(coder, _masks, _picture.Mask, x, y, width, height) && DecodeMasked(coder, x, y, width, height);
        switch (_masks.ReadPixel(coder))
        {
            case < 0: return false;
            case CopyLast:
                Copy(x, y, width, height);
                return true;
            case CopyMoved: return CopyWithMotion(x, y, width, height);
            case Same: return true;
            default: return DecodeIntra(coder, x, y, width, height);
        }
    }

    /// <summary>decode_region_masked: every pixel has its own kind.</summary>
    private bool DecodeMasked(ArithCoder coder, int x, int y, int width, int height)
    {
        var p = _picture;
        ReadOnlySpan<byte> above = default, above2 = default;
        for (int i = y; i < y + height; i++)
        {
            var line = p.Indices.Line(x, i, width);
            var mask = p.Mask.Line(x, i, width);
            for (int k = 0; k < line.Length; k++)
            {
                switch (mask[k])
                {
                    case CopyLast:
                        Copy(x + k, i, 1, 1);
                        break;
                    case CopyMoved:
                        if (!CopyWithMotion(x + k, i, 1, 1)) return false;
                        break;
                    case Same: break;
                    default:
                        int pixel = _pixels.ReadPixel(coder, line, above, above2, k);
                        if (pixel < 0) return false;
                        line[k] = (byte)pixel;
                        if (!p.Rgb.IsEmpty) MssPicture.Colorize(line.Slice(k, 1), p.Palette, p.Rgb.Line(3 * (x + k), i, 3));
                        break;
                }
            }
            above2 = above;
            above = line;
        }
        return true;
    }

    /// <summary>copy_rectangles: from the same place of the last picture.</summary>
    private void Copy(int x, int y, int width, int height)
    {
        var p = _picture;
        if (p.LastRgb.IsEmpty) return;
        for (; height > 0; height--, y++)
        {
            p.LastRgb.Line(3 * x, y, 3 * width).CopyTo(p.Rgb.Line(3 * x, y, 3 * width));
            p.LastIndices.Line(x, y, width).CopyTo(p.Indices.Line(x, y, width));
        }
    }

    /// <summary>motion_compensation: from another place of the last picture, or of this one if there is none.</summary>
    private bool CopyWithMotion(int x, int y, int width, int height)
    {
        var p = _picture;
        int fromX = x + p.MotionX, fromY = y + p.MotionY;
        if (fromX < 0 || fromX + width > p.Width || fromY < 0 || fromY + height > p.Height || p.Rgb.IsEmpty) return false;
        var (indices, rgb) = p.LastRgb.IsEmpty ? (p.Indices, p.Rgb) : (p.LastIndices, p.LastRgb);
        for (; height > 0; height--, y++, fromY++)
        {
            indices.Line(fromX, fromY, width).CopyTo(p.Indices.Line(x, y, width));
            rgb.Line(3 * fromX, fromY, 3 * width).CopyTo(p.Rgb.Line(3 * x, y, 3 * width));
        }
        return true;
    }
}
