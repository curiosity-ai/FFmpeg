// Port of libavcodec/motionpixels.c and motionpixels_tablegen.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>
/// Motion Pixels: RGB555 pictures in which rectangles stay as they were or get one colour. The other pixels are differences to
/// their left neighbours in a colour space with luma; the two chroma components have a quarter of the size in both directions.
/// </summary>
internal sealed class MotionPixelsDecoder : KeptFrameDecoder
{
    private const int MaxCodes = 16;
    /// <summary>The differences are around this value.</summary>
    private const int NoChange = 7, LargestDifference = 14;

    /// <summary>mp_rgb_yuv_table.</summary>
    private static readonly Yuv[] s_fromRgb = CreateFromRgb();
    /// <summary>A colour component from -64 to 63, clipped to 0 to 31, at each of its three places in a pixel.</summary>
    private static readonly ushort[] s_red = CreateClip(10), s_green = CreateClip(5), s_blue = CreateClip(0);

    /// <summary>A colour: luma from 0 to 31, chroma from -32 to 31.</summary>
    private readonly record struct Yuv(sbyte Y, sbyte V, sbyte U);

    /// <summary>For every pixel the width of the rectangle of known pixels that begins there, or 0.</summary>
    private readonly byte[] _known;
    private readonly int _offsetBits;
    /// <summary>The colours of the left column.</summary>
    private readonly Yuv[] _left;
    /// <summary>The colours whose chroma the three following lines use as well.</summary>
    private readonly Yuv[] _above;
    private readonly byte[] _lengths = new byte[MaxCodes], _differences = new byte[MaxCodes];
    /// <summary>For the next bits: the length of the code and, above 4 bits, the difference.</summary>
    private readonly byte[] _codes = new byte[1 << 15];
    private int _codeCount, _maxLength, _codeBits;
    private byte[] _swapped = [];

    public MotionPixelsDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        if (Par.ExtraData.Length < 2) throw SharpFFException.InvalidData("extradata too small");
        int width = Par.Width, height4 = Par.Height + 3 & ~3;
        _known = new byte[width * height4];
        _offsetBits = BitOperations.Log2((uint)(width * Par.Height) | 1) + 1;
        _left = new Yuv[Par.Height];
        _above = new Yuv[height4 / 4 * ((width + 3) / 4)];
        Par.PixelFormat = PixelFormat.Rgb555le;
    }

    private static ushort[] CreateClip(int shift)
    {
        var t = new ushort[128];
        for (int i = 0; i < t.Length; i++) t[i] = (ushort)(Math.Clamp(i - 64, 0, 31) << shift);
        return t;
    }

    /// <summary>motionpixels_tableinit: first the colours that some YUV colour has exactly, then the others from their neighbours.</summary>
    private static Yuv[] CreateFromRgb()
    {
        var t = new Yuv[1 << 15];
        for (int y = 0; y <= 31; y++)
            for (int v = -31; v <= 31; v++)
                for (int u = -31; u <= 31; u++)
                {
                    int r = (1000 * y + 701 * v) / 1000, g = (1000 * y - 357 * v - 172 * u) / 1000, b = (1000 * y + 886 * u) / 1000;
                    if ((uint)r > 31 || (uint)g > 31 || (uint)b > 31) continue;
                    ref var c = ref t[r << 10 | g << 5 | b];
                    if (c == default) c = new((sbyte)y, (sbyte)v, (sbyte)u);
                }
        for (int i = 0; i < t.Length; i += 32)
        {
            var line = t.AsSpan(i, 32);
            for (int k = 0; k < 31; k++)
            {
                for (int j = 31; j > k; j--) if (line[j] == default) line[j] = line[j - 1];
                for (int j = 0; j < 31 - k; j++) if (line[j] == default) line[j] = line[j + 1];
            }
        }
        return t;
    }

    /// <summary>C keeps the picture.</summary>
    protected override void ResetState() => ResetTimestamps();

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size == 0) return;
        Reget();
        var r = new BitReader(Swap(pkt.Data));
        _known.AsSpan(0, Par.Width * Par.Height).Clear();
        for (int i = (Par.ExtraData[1] & 2) != 0 ? 0 : 1; i < 2; i++)
        {
            int large = (int)r.Read(12), small = (int)r.Read(12);
            ReadRectangles(ref r, large, 8, i == 1);
            ReadRectangles(ref r, small, 4, i == 1);
        }
        // C shows the picture whatever happens from here on.
        if (ReadCodes(ref r)) DecodePixels(r);
        OutputKept(pkt);
    }

    /// <summary>The bits are in little-endian words of 32 bits.</summary>
    private ReadOnlySpan<byte> Swap(ReadOnlySpan<byte> src)
    {
        if (_swapped.Length < src.Length) _swapped = new byte[src.Length * 5 / 4];
        int words = src.Length & ~3;
        Games.EaBlocks.SwapBytes(src[..words], _swapped, 4);
        src[words..].CopyTo(_swapped.AsSpan(words));
        return _swapped.AsSpan(0, src.Length);
    }

    /// <summary>mp_read_changes_map.</summary>
    private void ReadRectangles(ref BitReader r, int count, int sizeBits, bool hasColor)
    {
        int width = Par.Width, height = Par.Height, stride = Kept.Stride(0);
        var picture = Kept.Data(0);
        for (; count > 0; count--)
        {
            int offset = (int)r.Read(_offsetBits), w = (int)r.Read(sizeBits) + 1, h = (int)r.Read(sizeBits) + 1;
            uint color = hasColor ? r.Read(15) : 0;
            var (y, x) = Math.DivRem(offset, width);
            if (y >= height) continue;
            w = Math.Min(w, width - x);
            h = Math.Min(h, height - y);
            for (; h > 0; h--, y++, offset += width)
            {
                _known[offset] = (byte)w;
                if (!hasColor) continue;
                var line = picture.Slice(y * stride + 2 * x, 2 * w);
                for (; line.Length >= 8; line = line[8..]) BinaryPrimitives.WriteUInt64LittleEndian(line, color * 0x0001000100010001UL);
                for (; line.Length >= 2; line = line[2..]) BinaryPrimitives.WriteUInt16LittleEndian(line, (ushort)color);
            }
        }
    }

    /// <summary>The start of the pixel data. False: there is none.</summary>
    private bool ReadCodes(ref BitReader r)
    {
        _codeCount = (int)r.Read(4);
        if (_codeCount == 0) return false;
        if (_known[0] == 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(Kept.Data(0), (ushort)r.Read(15));
            _known[0] = 1;
        }
        if (_codeCount == 1) _differences[0] = (byte)r.Read(4);
        else
        {
            _maxLength = (int)r.Read(4);
            for (int i = 0; i < _codeCount; i++) _differences[i] = (byte)r.Read(4);
            int count = 0;
            if (!ReadLengths(ref r, 0, ref count) || count < _codeCount) return false;
        }
        uint size = r.Read(18);
        if (Par.ExtraData[0] != 5) size += r.Read(18);
        if (size == 0) return false;
        CreateCodes();
        return true;
    }

    /// <summary>mp_get_code: the tree of the codes, from the right to the left.</summary>
    private bool ReadLengths(ref BitReader r, int length, ref int count)
    {
        while (r.ReadBit())
        {
            length++;
            if (length > _maxLength || !ReadLengths(ref r, length, ref count)) return false;
        }
        if (count >= _codeCount) return false;
        _lengths[count++] = (byte)length;
        return true;
    }

    private void CreateCodes()
    {
        if (_codeCount == 1)
        {
            _codeBits = 1;
            _codes.AsSpan(0, 2).Fill((byte)(_differences[0] << 4));
            return;
        }
        _codeBits = 0;
        foreach (byte l in _lengths.AsSpan(0, _codeCount)) _codeBits = Math.Max(_codeBits, l);
        // The tree is always complete.
        int at = 0;
        for (int i = _codeCount - 1; i >= 0; i--)
        {
            int n = 1 << _codeBits - _lengths[i];
            _codes.AsSpan(at, n).Fill((byte)(_differences[i] << 4 | _lengths[i]));
            at += n;
        }
    }

    /// <summary>The bits, their codes, and which differences count twice: those after an extreme one.</summary>
    private ref struct Differences(BitReader reader, ReadOnlySpan<byte> codes, int bits)
    {
        private BitReader _reader = reader;
        private readonly ReadOnlySpan<byte> _codes = codes;
        private readonly int _bits = bits;
        public int ScaleY = 1, ScaleV = 1, ScaleU = 1;

        public void ResetScales() => ScaleY = ScaleV = ScaleU = 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Next(ref int scale)
        {
            int c = _codes[(int)_reader.Peek(_bits)], v = c >> 4, difference = (v - NoChange) * scale;
            _reader.SkipUnchecked(c & 15);
            scale = v is 0 or LargestDifference ? 2 : 1;
            return difference;
        }
    }

    /// <summary>mp_decode_frame_helper: the left column, the even lines and then the odd ones.</summary>
    private void DecodePixels(BitReader r)
    {
        var d = new Differences(r, _codes.AsSpan(0, 1 << _codeBits), _codeBits);
        int width = Par.Width, height = Par.Height, stride = Kept.Stride(0);
        var picture = Kept.Data(0);
        int py = 0, pv = 0, pu = 0;
        for (int y = 0; y < height; y++)
        {
            var pixel = picture.Slice(y * stride, 2);
            if (_known[y * width] != 0)
            {
                d.ResetScales();
                (py, pv, pu) = FromRgb(pixel);
                continue;
            }
            py = Math.Clamp(py + d.Next(ref d.ScaleY), 0, 31);
            if ((y & 3) == 0)
            {
                pv = Math.Clamp(pv + d.Next(ref d.ScaleV), -32, 31);
                pu = Math.Clamp(pu + d.Next(ref d.ScaleU), -32, 31);
            }
            _left[y] = new((sbyte)py, (sbyte)pv, (sbyte)pu);
            var (red, green, blue) = Offsets(pv, pu);
            BinaryPrimitives.WriteUInt16LittleEndian(pixel, (ushort)(s_red[py + red] | s_green[py + green] | s_blue[py + blue]));
        }
        for (int first = 0; first < 2; first++)
            for (int y = first; y < height; y += 2) DecodeLine(ref d, y, picture.Slice(y * stride, 2 * width));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int Y, int V, int U) FromRgb(ReadOnlySpan<byte> pixel)
    {
        var c = s_fromRgb[BinaryPrimitives.ReadUInt16LittleEndian(pixel) & 0x7FFF];
        return (c.Y, c.V, c.U);
    }

    /// <summary>
    /// mp_yuv_to_rgb without its luma part: what to add to luma for the index in the clip tables. C rounds the sum towards zero, but a negative
    /// one becomes 0 anyway.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int Red, int Green, int Blue) Offsets(int v, int u) =>
        ((64000 + 701 * v) / 1000, (64000 - 357 * v - 172 * u) / 1000, (64000 + 886 * u) / 1000);

    /// <summary>mp_decode_line.</summary>
    private void DecodeLine(ref Differences differences, int y, Span<byte> line)
    {
        var d = differences;
        int width = line.Length / 2, start = y * width, chroma = y / 4 * width;
        var known = _known.AsSpan(start, width);
        ReadOnlySpan<ushort> reds = s_red.AsSpan(0, 128), greens = s_green.AsSpan(0, 128), blues = s_blue.AsSpan(0, 128);
        int x = 0;
        int py = _left[y].Y, pv = _left[y].V, pu = _left[y].U;
        if (known[0] == 0)
        {
            d.ResetScales();
            x = 1;
        }
        var (red, green, blue) = Offsets(pv, pu);
        while (x < known.Length)
        {
            int w = known[x];
            if (w != 0)
            {
                // A rectangle that ends within the next three lines leaves pixels that need its chroma.
                if ((y & 3) == 0 && (_known[start + x + width] < w || _known[start + x + 2 * width] < w || _known[start + x + 3 * width] < w))
                    for (int i = x + 3 & ~3; i < x + w; i += 4)
                    {
                        var c = FromRgb(line.Slice(2 * i, 2));
                        _above[(chroma + i) / 4] = new((sbyte)c.Y, (sbyte)c.V, (sbyte)c.U);
                    }
                x += w;
                d.ResetScales();
                (py, pv, pu) = FromRgb(line.Slice(2 * (x - 1), 2));
                (red, green, blue) = Offsets(pv, pu);
                continue;
            }
            py = Math.Clamp(py + d.Next(ref d.ScaleY), 0, 31);
            if ((x & 3) == 0)
            {
                ref var c = ref _above[(chroma + x) / 4];
                if ((y & 3) == 0)
                {
                    pv = Math.Clamp(pv + d.Next(ref d.ScaleV), -32, 31);
                    pu = Math.Clamp(pu + d.Next(ref d.ScaleU), -32, 31);
                    c = new((sbyte)py, (sbyte)pv, (sbyte)pu);
                }
                else (pv, pu) = (c.V, c.U);
                (red, green, blue) = Offsets(pv, pu);
            }
            BinaryPrimitives.WriteUInt16LittleEndian(line.Slice(2 * x, 2), (ushort)(reds[py + red & 127] | greens[py + green & 127] | blues[py + blue & 127]));
            x++;
        }
        differences = d;
    }
}
