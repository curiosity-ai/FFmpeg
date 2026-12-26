// Port of libavcodec/aic.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Images;
using SharpFF.Codec.MiscVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Intermediate;

/// <summary>
/// Apple Intermediate Codec: slices of up to 32 macroblocks. A slice has four bands of coefficients, the 4x4 lowest ones of all
/// blocks and the rest, for luma and chroma.
/// </summary>
internal sealed class AicDecoder : PictureDecoder
{
    private const int HeaderSize = 24, BlocksPerMacroblock = 6, BlockSize = 64, MacroblockSize = BlocksPerMacroblock * BlockSize;
    private const int Bands = 4;
    /// <summary>Coefficient bands: the low and high frequencies of luma and chroma.</summary>
    private const int Luma = 0, Chroma = 1, LumaHigh = 2, ChromaHigh = 3;

    private static ReadOnlySpan<byte> BandSizes => [64, 32, 192, 96];

    /// <summary>Column by column, as the blocks are stored for the transform.</summary>
    private static ReadOnlySpan<byte> QuantMatrix =>
    [
        8, 16, 19, 22, 22, 26, 26, 27,
        16, 16, 22, 22, 26, 27, 27, 29,
        19, 22, 26, 26, 27, 29, 29, 35,
        22, 24, 27, 27, 29, 32, 34, 38,
        26, 27, 29, 29, 32, 35, 38, 46,
        27, 29, 34, 34, 35, 40, 46, 56,
        29, 34, 34, 37, 40, 48, 56, 69,
        34, 37, 38, 40, 48, 58, 69, 83,
    ];

    /// <summary>Orders of the coefficients in the bands: for interlaced luma, and for everything else.</summary>
    private static ReadOnlySpan<byte> InterlacedScan =>
    [
        0, 4, 1, 2, 5, 8, 12, 9,
        6, 3, 7, 10, 13, 14, 11, 15,
        47, 43, 46, 45, 42, 39, 35, 38,
        41, 44, 40, 37, 34, 33, 36, 32,
        16, 20, 17, 18, 21, 24, 28, 25,
        22, 19, 23, 26, 29, 30, 27, 31,
        63, 59, 62, 61, 58, 55, 51, 54,
        57, 60, 56, 53, 50, 49, 52, 48,
    ];

    private static ReadOnlySpan<byte> InterlacedHighScan =>
    [
        64, 72, 65, 66, 73, 80, 88, 81,
        74, 67, 75, 82, 89, 90, 83, 91,
        0, 4, 1, 2, 5, 8, 12, 9,
        6, 3, 7, 10, 13, 14, 11, 15,
        16, 20, 17, 18, 21, 24, 28, 25,
        22, 19, 23, 26, 29, 30, 27, 31,
        155, 147, 154, 153, 146, 139, 131, 138,
        145, 152, 144, 137, 130, 129, 136, 128,
        47, 43, 46, 45, 42, 39, 35, 38,
        41, 44, 40, 37, 34, 33, 36, 32,
        63, 59, 62, 61, 58, 55, 51, 54,
        57, 60, 56, 53, 50, 49, 52, 48,
        96, 104, 97, 98, 105, 112, 120, 113,
        106, 99, 107, 114, 121, 122, 115, 123,
        68, 76, 69, 70, 77, 84, 92, 85,
        78, 71, 79, 86, 93, 94, 87, 95,
        100, 108, 101, 102, 109, 116, 124, 117,
        110, 103, 111, 118, 125, 126, 119, 127,
        187, 179, 186, 185, 178, 171, 163, 170,
        177, 184, 176, 169, 162, 161, 168, 160,
        159, 151, 158, 157, 150, 143, 135, 142,
        149, 156, 148, 141, 134, 133, 140, 132,
        191, 183, 190, 189, 182, 175, 167, 174,
        181, 188, 180, 173, 166, 165, 172, 164,
    ];

    private static ReadOnlySpan<byte> Scan =>
    [
        0, 4, 1, 2, 5, 8, 12, 9,
        6, 3, 7, 10, 13, 14, 11, 15,
        31, 27, 30, 29, 26, 23, 19, 22,
        25, 28, 24, 21, 18, 17, 20, 16,
        32, 36, 33, 34, 37, 40, 44, 41,
        38, 35, 39, 42, 45, 46, 43, 47,
        63, 59, 62, 61, 58, 55, 51, 54,
        57, 60, 56, 53, 50, 49, 52, 48,
    ];

    private static ReadOnlySpan<byte> HighScan =>
    [
        16, 24, 17, 18, 25, 32, 40, 33,
        26, 19, 27, 34, 41, 42, 35, 43,
        0, 4, 1, 2, 5, 8, 12, 9,
        6, 3, 7, 10, 13, 14, 11, 15,
        20, 28, 21, 22, 29, 36, 44, 37,
        30, 23, 31, 38, 45, 46, 39, 47,
        95, 87, 94, 93, 86, 79, 71, 78,
        85, 92, 84, 77, 70, 69, 76, 68,
        63, 59, 62, 61, 58, 55, 51, 54,
        57, 60, 56, 53, 50, 49, 52, 48,
        91, 83, 90, 89, 82, 75, 67, 74,
        81, 88, 80, 73, 66, 65, 72, 64,
        112, 120, 113, 114, 121, 128, 136, 129,
        122, 115, 123, 130, 137, 138, 131, 139,
        96, 100, 97, 98, 101, 104, 108, 105,
        102, 99, 103, 106, 109, 110, 107, 111,
        116, 124, 117, 118, 125, 132, 140, 133,
        126, 119, 127, 134, 141, 142, 135, 143,
        191, 183, 190, 189, 182, 175, 167, 174,
        181, 188, 180, 173, 166, 165, 172, 164,
        159, 155, 158, 157, 154, 151, 147, 150,
        153, 156, 152, 149, 146, 145, 148, 144,
        187, 179, 186, 185, 178, 171, 163, 170,
        177, 184, 176, 169, 162, 161, 168, 160,
    ];

    /// <summary>For the number of a coefficient in a band of a macroblock its place in the six blocks; progressive, then interlaced.</summary>
    private static readonly ushort[][] s_places = Places();

    private readonly int _slicesPerRow, _sliceWidth, _rows, _columns;
    /// <summary>The blocks of a slice; zero between the slices.</summary>
    private readonly short[] _blocks;
    private readonly ushort[] _factors = new ushort[BlockSize];

    public AicDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        (Par.PixelFormat, Par.BitsPerRawSample) = (PixelFormat.Yuv420p, 0);
        (_columns, _rows) = (Par.Width + 15 >> 4, Par.Height + 15 >> 4);
        (_slicesPerRow, _sliceWidth) = (_columns + 15 >> 4, 16);
        for (int i = 1; i < _columns; i++)
        {
            if (_columns % i != 0 || _columns / i > 32) continue;
            (_slicesPerRow, _sliceWidth) = (i, _columns / i);
            break;
        }
        _blocks = new short[_sliceWidth * MacroblockSize];
    }

    private static ushort[][] Places()
    {
        var places = new ushort[2 * Bands][];
        for (int band = 0; band < Bands; band++)
        {
            places[band] = Table(band, false);
            places[Bands + band] = Table(band, true);
        }
        return places;

        static ushort[] Table(int band, bool interlaced)
        {
            bool high = band >= LumaHigh, chroma = (band & 1) != 0;
            var scan = high ? interlaced && !chroma ? InterlacedHighScan : HighScan : interlaced && !chroma ? InterlacedScan : Scan;
            var table = new ushort[BandSizes[band]];
            for (int i = 0; i < table.Length; i++)
            {
                var (block, x, y) = interlaced && !chroma ? InterlacedPlace(scan[i], high) : Place(scan[i], high);
                table[i] = (ushort)((block + (chroma ? 4 : 0)) * BlockSize + 8 * x + y);
            }
            return table;
        }

        // recombine_block
        static (int Block, int X, int Y) Place(int i, bool high)
        {
            if (!high) return (i >> 4, i & 3, i >> 2 & 3);
            var (block, rest) = Math.DivRem(i, 48);
            return rest < 16 ? (block, 4 + (rest & 3), rest >> 2) : (block, rest & 7, 4 + (rest - 16 >> 3));
        }

        // recombine_block_il
        static (int Block, int X, int Y) InterlacedPlace(int i, bool high) =>
            i < 64 ? (i >> 5, (i & 3) + (high ? 4 : 0), i >> 2 & 7) : (1 + (i >> 6), i & 7, i >> 3 & 7);
    }

    protected override bool DecodePicture(Packet packet, Frame frame)
    {
        ReadOnlySpan<byte> data = packet.Data, padded = packet.PaddedData;
        int offset = HeaderSize + _slicesPerRow * _rows * 2 + 3 & ~3;
        if (data.Length < offset) throw SharpFFException.InvalidData("Too small frame");
        if (data[0] != 1 || data[1] != HeaderSize - 2 || BinaryPrimitives.ReadUInt32BigEndian(data[2..]) > data.Length)
            throw SharpFFException.InvalidData("Invalid header");
        if (BinaryPrimitives.ReadUInt16BigEndian(data[6..]) != Par.Width || BinaryPrimitives.ReadUInt16BigEndian(data[8..]) != Par.Height)
            throw SharpFFException.InvalidData("Picture dimension changed");
        int quant = data[15];
        for (int i = 0; i < BlockSize; i++) _factors[i] = (ushort)(QuantMatrix[i] * quant);
        bool interlaced = data[16] >> 4 == 3;
        ImageUtil.GetBuffer(frame, Par, Pictures);

        var sizes = data[HeaderSize..];
        for (int row = 0; row < _rows; row++)
            for (int column = 0; column < _columns; column += _sliceWidth)
            {
                int size = BinaryPrimitives.ReadUInt16LittleEndian(sizes) * 4;
                sizes = sizes[2..];
                if (size == 0 || size > data.Length - offset) throw SharpFFException.InvalidData($"Incorrect slice size {size} at {column}.{row}");
                int width = Math.Min(_sliceWidth, _columns - column);
                bool ok = DecodeSlice(padded[offset..], size, width, interlaced);
                if (ok) Reconstruct(frame, column, row, width, interlaced);
                _blocks.AsSpan(0, width * MacroblockSize).Clear();
                if (!ok) throw SharpFFException.InvalidData($"Error decoding slice at {column}.{row}");
                offset += size;
            }
        return true;
    }

    private bool DecodeSlice(ReadOnlySpan<byte> data, int size, int width, bool interlaced)
    {
        int position = 0;
        for (int band = 0; band < Bands; band++)
        {
            position = DecodeBand(data, position, 8 * size, s_places[band + (interlaced ? Bands : 0)], width);
            if (position < 0) return false;
        }
        return true;
    }

    /// <summary>aic_decode_coeffs: magnitudes with the sign in the lowest bit, with or without counts of the zeros between them.</summary>
    /// <param name="end">Bits of the slice. The position stops 8 bits after it, as in get_bits.h.</param>
    /// <returns>The new position, negative for damaged data.</returns>
    private int DecodeBand(ReadOnlySpan<byte> data, int position, int end, ReadOnlySpan<ushort> places, int width)
    {
        if (end - position < 5) return -1;
        int header = ReadBits(data, position, 9);
        bool skips = (header & 0x100) != 0, golomb = (header & 0x80) != 0, skipGolomb = (header & 8) != 0;
        int bits = header >> 4 & 7, skipBits = header & 7;
        position = Math.Min(position + (skips ? 9 : 5), end + 8);
        for (int i = 0; i < width; i++)
        {
            var blocks = _blocks.AsSpan(i * MacroblockSize, MacroblockSize);
            if (!skips)
            {
                foreach (ushort place in places)
                {
                    uint v = ReadCode(data, ref position, end, golomb, bits);
                    if (v >= 0x10000) return -1;
                    blocks[place] = (short)v;
                }
                continue;
            }
            int index = -1;
            do
            {
                uint v = ReadCode(data, ref position, end, skipGolomb, skipBits);
                if (v >= 0x10000) return -1;
                index += (int)v + 1;
                if ((uint)index >= (uint)places.Length) break;
                v = ReadCode(data, ref position, end, golomb, bits) + 1;
                if (v - 1 >= 0xFFFF) return -1;
                blocks[places[index]] = (short)v;
            } while (index < places.Length - 1);
        }
        return position;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Window(ReadOnlySpan<byte> data, int position) => BinaryPrimitives.ReadUInt64BigEndian(data.Slice(position >> 3, 8)) << (position & 7);

    private static int ReadBits(ReadOnlySpan<byte> data, int position, int count) => (int)(Window(data, position) >> 64 - count);

    /// <summary>GET_CODE: an exponential Golomb code or a count of zero bits, followed by some low bits. Too large if damaged.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadCode(ReadOnlySpan<byte> data, ref int position, int end, bool golomb, int bits)
    {
        ulong window = Window(data, position);
        int zeros = BitOperations.LeadingZeroCount(window), length = (golomb ? 2 * zeros : zeros) + 1;
        if (zeros > MaxZeros || position + length + bits > end) return ReadCodeSlowly(data, ref position, end, golomb, bits);
        position += length + bits;
        // The bits from the first 1 on, less that bit and more its value - 1
        uint value = golomb ? (uint)(window >> 64 - length) - 1 : (uint)zeros;
        return (value << bits) + (uint)(window << length >> 1 >> 63 - bits);
    }

    private const int MaxZeros = 12;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ReadCodeSlowly(ReadOnlySpan<byte> data, ref int position, int end, bool golomb, int bits)
    {
        uint value = 0;
        if (golomb)
        {
            int zeros = BitOperations.LeadingZeroCount(Window(data, position));
            if (zeros > MaxZeros) return uint.MaxValue;
            value = (uint)ReadBits(data, position, 2 * zeros + 1) - 1;
            position = Math.Min(position + 2 * zeros + 1, end + 8);
        }
        else
        {
            for (int bit = 0; value < 31; value++)
            {
                bit = ReadBits(data, position, 1);
                position = Math.Min(position + 1, end + 8);
                if (bit != 0) break;
            }
        }
        if (bits == 0) return value;
        value = (value << bits) + (uint)ReadBits(data, position, bits);
        position = Math.Min(position + bits, end + 8);
        return value;
    }

    private void Reconstruct(Frame frame, int column, int row, int width, bool interlaced)
    {
        // The last row ends with the picture, and covers a part of the row above it.
        bool last = row > 0 && row == _rows - 1;
        int y = last ? Par.Height - 16 : row * 16, chromaY = last ? (Par.Height + 1) / 2 - 8 : row * 8;
        int stride = frame.Stride(0), strideU = frame.Stride(1), strideV = frame.Stride(2);
        Span<byte> luma = frame.Row(0, y)[(column * 16)..], u = frame.Row(1, chromaY)[(column * 8)..], v = frame.Row(2, chromaY)[(column * 8)..];
        int below = interlaced ? stride : 8 * stride, step = interlaced ? 2 * stride : stride;
        for (int i = 0; i < width; i++)
        {
            var blocks = _blocks.AsSpan(i * MacroblockSize, MacroblockSize);
            Unquantize(blocks);
            SimpleIdct.PutSignedTransposed(blocks[..64], luma[(16 * i)..], step);
            SimpleIdct.PutSignedTransposed(blocks.Slice(64, 64), luma[(16 * i + 8)..], step);
            SimpleIdct.PutSignedTransposed(blocks.Slice(128, 64), luma[(16 * i + below)..], step);
            SimpleIdct.PutSignedTransposed(blocks.Slice(192, 64), luma[(16 * i + below + 8)..], step);
            SimpleIdct.PutSignedTransposed(blocks.Slice(256, 64), u[(8 * i)..], strideU);
            SimpleIdct.PutSignedTransposed(blocks.Slice(320, 64), v[(8 * i)..], strideV);
        }
    }

    /// <summary>unquant_block for all blocks: the magnitude is (v + 1) / 2, negative for odd v.</summary>
    private void Unquantize(Span<short> blocks)
    {
        ReadOnlySpan<ushort> factors = _factors.AsSpan(0, BlockSize);
        if (!Avx2.IsSupported)
        {
            for (int i = 0; i < blocks.Length; i++)
            {
                int v = (ushort)blocks[i], magnitude = (v + 1 >> 1) * factors[i & 63] >> 4;
                blocks[i] = (short)((v & 1) != 0 ? -magnitude : magnitude);
            }
            return;
        }
        for (int i = 0; i <= blocks.Length - 16; i += 16)
        {
            var v = Vector256.Create<short>(blocks.Slice(i, 16)).AsUInt16();
            Vector256<ushort> odd = v & Vector256<ushort>.One, magnitude = (v >> 1) + odd, factor = Vector256.Create(factors.Slice(i & 48, 16));
            var product = (magnitude * factor >> 4) | (Avx2.MultiplyHigh(magnitude, factor) << 12);
            var sign = Vector256<ushort>.Zero - odd;
            ((product ^ sign) - sign).AsInt16().CopyTo(blocks.Slice(i, 16));
        }
    }
}
