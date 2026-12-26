// Port of libavcodec/xfacedec.c and ff_xface_generate_face of xface.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>
/// X-Face mail header pictures: 48x48 black and white pixels, as quadtrees whose nodes were pushed onto one large integer, written in base 94.
/// Decoded pixels are corrections of a guess made from the pixels to the left and above.
/// </summary>
internal sealed class XFaceDecoder : PictureDecoder
{
    private const int Size = 48, Pixels = Size * Size;
    private const int MaxDigits = 666, FirstDigit = '!', LastDigit = '~', Base = LastDigit - FirstDigit + 1;
    private const int DigitsPerLimb = 9; // 94^9 < 2^64

    /// <summary>The integer in 64-bit limbs, the lowest first. 94^666 is less than 2^4366.</summary>
    private readonly ulong[] _limbs = new ulong[69];
    private int _limbCount;
    private readonly byte[] _pixels = new byte[Pixels];

    public XFaceDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        if ((par.Width | par.Height) != 0 && (par.Width != Size || par.Height != Size))
            throw SharpFFException.InvalidArgument($"Size value {par.Width}x{par.Height} not supported, only accepts a size of {Size}x{Size}");
        (Par.Width, Par.Height, Par.PixelFormat) = (Size, Size, PixelFormat.Monow);
    }

    protected override bool DecodePicture(Packet packet, Frame frame)
    {
        ImageUtil.GetBuffer(frame, Par, Pictures);
        ReadNumber(packet.Data);
        Array.Clear(_pixels);
        for (int y = 0; y < Size; y += 16)
            for (int x = 0; x < Size; x += 16) DecodeBlock(y * Size + x, 16, 0);
        CorrectGuesses(_pixels);
        for (int y = 0; y < Size; y++) PackBits(_pixels.AsSpan(y * Size, Size), frame.Row(0, y, Size / 8));
        return true;
    }

    /// <summary>All printable characters up to a 0 are digits, others do not count.</summary>
    private void ReadNumber(ReadOnlySpan<byte> text)
    {
        _limbCount = 0;
        ulong value = 0, scale = 1;
        int digits = 0;
        foreach (byte c in text)
        {
            if (c == 0) break;
            if (c is < FirstDigit or > LastDigit) continue;
            if (++digits > MaxDigits) break;
            value = value * Base + (ulong)(c - FirstDigit);
            scale *= Base;
            if (digits % DigitsPerLimb != 0) continue;
            MultiplyAdd(scale, value);
            (value, scale) = (0, 1);
        }
        MultiplyAdd(scale, value);
    }

    private void MultiplyAdd(ulong factor, ulong carry)
    {
        var limbs = _limbs.AsSpan(0, _limbCount);
        for (int i = 0; i < limbs.Length; i++)
        {
            ulong high = Math.BigMul(limbs[i], factor, out ulong low);
            limbs[i] = low += carry;
            carry = high + (low < carry ? 1UL : 0);
        }
        if (carry != 0) _limbs[_limbCount++] = carry;
    }

    /// <summary>The lowest byte tells which of the ranges it is in; the rest, with the place in the range as new lowest digit, is the next number.</summary>
    /// <param name="ranges">Pairs of size and start that cover 0-255</param>
    private int Pop(ReadOnlySpan<byte> ranges)
    {
        var limbs = _limbs.AsSpan(0, _limbCount);
        int symbol = 0, low = limbs.Length > 0 ? (byte)limbs[0] : 0;
        while ((uint)(low - ranges[2 * symbol + 1]) >= ranges[2 * symbol]) symbol++;
        uint range = ranges[2 * symbol];
        ulong carry = (uint)low - ranges[2 * symbol + 1];
        // n = (n >> 8) * range + carry
        ulong limb = limbs.Length > 0 ? limbs[0] : 0;
        for (int i = 0; i < limbs.Length; i++)
        {
            ulong next = i + 1 < limbs.Length ? limbs[i + 1] : 0;
            ulong high = Math.BigMul(limb >> 8 | next << 56, range, out ulong product);
            limbs[i] = product += carry;
            carry = high + (product < carry ? 1UL : 0);
            limb = next;
        }
        if (limbs.Length > 0 && limbs[^1] == 0) _limbCount--;
        else if (limbs.Length == 0 && carry != 0) _limbs[_limbCount++] = carry;
        return symbol;
    }

    /// <summary>Black, divided or white: a line for each size, from 16 to 2.</summary>
    private static ReadOnlySpan<byte> NodeRanges => [1, 255, 251, 0, 4, 251, 1, 255, 200, 0, 55, 200, 33, 223, 159, 0, 64, 159, 131, 0, 0, 0, 125, 131];

    /// <summary>The 16 values of 2x2 pixels in a black node, of which at least one is black.</summary>
    private static ReadOnlySpan<byte> PixelRanges =>
        [0, 0, 38, 0, 38, 38, 13, 152, 38, 76, 13, 165, 13, 178, 6, 230, 38, 114, 13, 191, 13, 204, 6, 236, 13, 217, 6, 242, 5, 248, 3, 253];

    private void DecodeBlock(int at, int size, int level)
    {
        int node = Pop(NodeRanges.Slice(6 * level, 6));
        if (node == 0) DecodePixels(at, size);
        if (node != 1) return;
        size /= 2;
        DecodeBlock(at, size, level + 1);
        DecodeBlock(at + size, size, level + 1);
        DecodeBlock(at + size * Size, size, level + 1);
        DecodeBlock(at + size * Size + size, size, level + 1);
    }

    private void DecodePixels(int at, int size)
    {
        if (size > 2)
        {
            size /= 2;
            DecodePixels(at, size);
            DecodePixels(at + size, size);
            DecodePixels(at + size * Size, size);
            DecodePixels(at + size * Size + size, size);
            return;
        }
        int bits = Pop(PixelRanges);
        _pixels[at] = (byte)(bits & 1);
        _pixels[at + 1] = (byte)(bits >> 1 & 1);
        _pixels[at + Size] = (byte)(bits >> 2 & 1);
        _pixels[at + Size + 1] = (byte)(bits >> 3);
    }

    /// <summary>
    /// The guess depends on up to 12 pixels: two to the left, and five of each of the two lines above. Column 0 and line 0 do not count,
    /// but column 48 does, which is column 0 of the next line. Their bits are ordered by column, then by line.
    /// </summary>
    private static void CorrectGuesses(Span<byte> pixels)
    {
        for (int y = 0; y < Size; y++)
        {
            int above = Math.Clamp(y - 1, 0, 2), row = y * Size; // the lines above that count
            ReadOnlySpan<byte> inner = Table(0, y), first = Table(2, y), second = Table(1, y), last = Table(4, y);
            int left = 0, leftMask = y == 0 ? 0 : (1 << 2 * (above + 1)) - 1;
            int right = Above(pixels, row + 1, above), rightMask = (1 << 3 * above) - 1;
            for (int x = 0; x < Size; x++)
            {
                int columns = Math.Min(3, Size + 1 - x);
                if (columns == 3) right = (right << above | Above(pixels, row + x + 2, above)) & rightMask;
                else right &= (1 << columns * above) - 1;
                int context = left << columns * above | right;
                var table = x switch { 1 => first, 2 => second, Size - 1 => last, _ => inner };
                int pixel = pixels[row + x] ^= (byte)(table[context >> 3] >> 7 - (context & 7) & 1);
                if (x > 0) left = (left << above + 1 | Above(pixels, row + x, above) << 1 | pixel) & leftMask;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Above(ReadOnlySpan<byte> pixels, int at, int lines) =>
        lines == 2 ? pixels[at - 2 * Size] << 1 | pixels[at - Size] : lines == 1 ? pixels[at - Size] : 0;

    private static ReadOnlySpan<byte> Table(int column, int y) => (column, y) switch
    {
        (0, 1) => CPort.Dsp.g_02, (0, 2) => CPort.Dsp.g_01, (0, _) => CPort.Dsp.g_00,
        (1, 1) => CPort.Dsp.g_12, (1, 2) => CPort.Dsp.g_11, (1, _) => CPort.Dsp.g_10,
        (2, 1) => CPort.Dsp.g_22, (2, 2) => CPort.Dsp.g_21, (2, _) => CPort.Dsp.g_20,
        (_, 1) => CPort.Dsp.g_42, (_, 2) => CPort.Dsp.g_41, _ => CPort.Dsp.g_40,
    };

    private static void PackBits(ReadOnlySpan<byte> pixels, Span<byte> to)
    {
        for (int i = 0; i < to.Length; i++, pixels = pixels[8..])
        {
            int bits = 0;
            for (int k = 0; k < 8; k++) bits = bits << 1 | pixels[k];
            to[i] = (byte)bits;
        }
    }
}
