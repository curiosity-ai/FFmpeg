// Port of rpza_encode_stream of libavcodec/rpzaenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.CPort;

internal partial class RpzaEnc
{
    /// <summary>The pixels of a 4x4 block by channel, 5 bits each. Blocks at the edges have less than 16.</summary>
    private struct Block
    {
        /// <summary>The number of the channel is its place in a pixel, from the bottom.</summary>
        public Vector256<short> Blue, Green, Red, Pixels;
        /// <summary>All ones where a pixel is; the others are 0.</summary>
        public Vector256<short> Used;
        public int Width, Height;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly Vector256<short> Channel(int i) => i == 0 ? Blue : i == 1 ? Green : Red;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Block(ReadOnlySpan<byte> p, int stride, int width, int height)
        {
            (Width, Height) = (width, height);
            if (width == 4 && height == 4)
            {
                Pixels = Vector256.Create(BinaryPrimitives.ReadUInt64LittleEndian(p), BinaryPrimitives.ReadUInt64LittleEndian(p[stride..]),
                    BinaryPrimitives.ReadUInt64LittleEndian(p[(2 * stride)..]), BinaryPrimitives.ReadUInt64LittleEndian(p[(3 * stride)..])).AsInt16();
                Used = Vector256<short>.AllBitsSet;
            }
            else (Pixels, Used) = Edge(p, stride, width, height);
            var five = Vector256.Create((short)31);
            Blue = Pixels & five;
            Green = Pixels >> 5 & five;
            Red = Pixels >> 10 & five;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (Vector256<short>, Vector256<short>) Edge(ReadOnlySpan<byte> p, int stride, int width, int height)
        {
            Vector256<short> pixels = default, used = default;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    pixels = pixels.WithElement(4 * y + x, BinaryPrimitives.ReadInt16LittleEndian(p[(y * stride + 2 * x)..]));
                    used = used.WithElement(4 * y + x, (short)-1);
                }
            return (pixels, used);
        }
    }

    /// <summary>The pixels of a run of blocks with one colour.</summary>
    private struct Run
    {
        public int Red, Green, Blue, Count;
        public int MinRed, MinGreen, MinBlue, MaxRed, MaxGreen, MaxBlue;
        public int Average;

        /// <summary>Adds a block if afterwards all pixels are within the threshold of the average colour.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryAdd(in Block b, int threshold)
        {
            int red = Red + Vector256.Sum(b.Red), green = Green + Vector256.Sum(b.Green), blue = Blue + Vector256.Sum(b.Blue), count = Count + b.Width * b.Height;
            var (minRed, maxRed) = Range(b.Red, b.Used);
            (minRed, maxRed) = (Math.Min(minRed, MinRed), Math.Max(maxRed, MaxRed));
            int r = red / count;
            if (maxRed - r > threshold || r - minRed > threshold) return false;
            var (minGreen, maxGreen) = Range(b.Green, b.Used);
            (minGreen, maxGreen) = (Math.Min(minGreen, MinGreen), Math.Max(maxGreen, MaxGreen));
            int g = green / count;
            if (maxGreen - g > threshold || g - minGreen > threshold) return false;
            var (minBlue, maxBlue) = Range(b.Blue, b.Used);
            (minBlue, maxBlue) = (Math.Min(minBlue, MinBlue), Math.Max(maxBlue, MaxBlue));
            int l = blue / count;
            if (maxBlue - l > threshold || l - minBlue > threshold) return false;
            (Red, Green, Blue, Count, Average) = (red, green, blue, count, r << 10 | g << 5 | l);
            (MinRed, MinGreen, MinBlue, MaxRed, MaxGreen, MaxBlue) = (minRed, minGreen, minBlue, maxRed, maxGreen, maxBlue);
            return true;
        }
    }

    /// <summary>The smallest and largest value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int Min, int Max) Range(Vector256<short> v, Vector256<short> used)
    {
        // The maximum of 31 - v is the minimum of v
        var high = Vector128.Max(v.GetLower(), v.GetUpper());
        var inverse = Vector256.Create((short)31) - v & used;
        var low = Vector128.Max(inverse.GetLower(), inverse.GetUpper());
        var m = Vector128.Narrow(high, low).AsUInt64();
        // Both are in 8 bytes now
        var bytes = m.AsByte();
        bytes = Vector128.Max(bytes, (m >>> 32).AsByte());
        bytes = Vector128.Max(bytes, (bytes.AsUInt64() >>> 16).AsByte());
        bytes = Vector128.Max(bytes, (bytes.AsUInt64() >>> 8).AsByte());
        return (31 - bytes[8], bytes[0]);
    }

    private static void rpza_encode_stream(RpzaContext s, AVFrame pict)
    {
        int width = s.frame_width, height = s.frame_height, columns = (width + 3) / 4, total = columns * ((height + 3) / 4);
        int stride = pict.linesize[0], previousStride = s.prev_frame.linesize[0];
        ReadOnlySpan<byte> pixels = pict.data[0].A.AsSpan(pict.data[0].O);
        Span<byte> previous = s.prev_frame.data[0].A.AsSpan(s.prev_frame.data[0].O);
        var pb = s.pb;
        Span<int> min = stackalloc int[3], max = stackalloc int[3];

        for (int at = 0; at < total;)
        {
            int row = at / columns, column = at - row * columns;
            int blockHeight = Math.Min(4, height - 4 * row);
            var line = pixels[(4 * row * stride)..];
            var previousLine = previous[(4 * row * previousStride)..];
            // C ends a run where the offsets of blocks jump, and it takes the offset 0 of the first block for none. With rows of 4
            // pixels or a stride of a few more, runs may go on in the next row.
            bool wraps = stride / 2 * 4 - (columns - 1) * 4 <= 12;

            if (s.first_frame == 0)
            {
                int n = 0;
                while (n < 32 && at + n < total)
                {
                    int c = column + n, r = row;
                    if (c >= columns)
                    {
                        // The first offset of a run is 0 only for the first block of the frame
                        int offset = Offset(at + n, columns, stride), last = Offset(at + n - 1, columns, stride);
                        if (last != 0 && offset - last > 12) break;
                        (r, c) = Math.DivRem(at + n, columns);
                    }
                    if (!Same(pixels[(4 * r * stride + 8 * c)..], stride, previous[(4 * r * previousStride + 8 * c)..], previousStride,
                        Math.Min(4, width - 4 * c), Math.Min(4, height - 4 * r), s.skip_frame_thresh)) break;
                    n++;
                }
                if (n > 0)
                {
                    put_bits(pb, 8, 0x80u | (uint)(n - 1));
                    at += n;
                    continue;
                }
            }

            int blockWidth = Math.Min(4, width - 4 * column);
            var block = new Block(line[(8 * column)..], stride, blockWidth, blockHeight);
            var run = new Run { MinRed = 255, MinGreen = 255, MinBlue = 255 };
            if (run.TryAdd(block, s.start_one_color_thresh))
            {
                Copy(line[(8 * column)..], stride, previousLine[(8 * column)..], previousStride, blockWidth, blockHeight);
                int n = 1;
                while (n < 32 && at + n < total)
                {
                    int c = column + n, r = row;
                    if (c >= columns)
                    {
                        if (!wraps) break;
                        (r, c) = Math.DivRem(at + n, columns);
                    }
                    int w = Math.Min(4, width - 4 * c), h = Math.Min(4, height - 4 * r);
                    var next = pixels[(4 * r * stride + 8 * c)..];
                    if (!run.TryAdd(new Block(next, stride, w, h), s.continue_one_color_thresh)) break;
                    Copy(next, stride, previous[(4 * r * previousStride + 8 * c)..], previousStride, w, h);
                    n++;
                }
                put_bits(pb, 8, 0xa0u | (uint)(n - 1));
                put_bits(pb, 16, (uint)run.Average);
                at += n;
                continue;
            }

            if (FitLine(block, min, max) > s.sixteen_color_thresh) PutPixels(pb, block);
            else PutFourColors(pb, block, min, max);
            at++;
            Copy(line[(8 * column)..], stride, previousLine[(8 * column)..], previousStride, blockWidth, blockHeight);
        }
    }

    /// <summary>get_block_info: the offset of a block in pixels.</summary>
    private static int Offset(int block, int columns, int stride) => block % columns * 4 + block / columns * (stride / 2) * 4;

    /// <summary>compare_blocks: whether all channels of all pixels differ by less than the threshold.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Same(ReadOnlySpan<byte> a, int strideA, ReadOnlySpan<byte> b, int strideB, int width, int height, int threshold)
    {
        Block x = new(a, strideA, width, height), y = new(b, strideB, width, height);
        var difference = Vector256.Max(Vector256.Max(Vector256.Abs(x.Red - y.Red), Vector256.Abs(x.Green - y.Green)), Vector256.Abs(x.Blue - y.Blue));
        return (Vector256.GreaterThanOrEqual(difference, Vector256.Create((short)threshold)) & x.Used) == Vector256<short>.Zero;
    }

    /// <summary>update_block_in_prev_frame</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Copy(ReadOnlySpan<byte> src, int stride, Span<byte> dst, int dstStride, int width, int height)
    {
        if (width == 4 && height == 4)
            for (int y = 0; y < 4; y++) BinaryPrimitives.WriteUInt64LittleEndian(dst[(y * dstStride)..], BinaryPrimitives.ReadUInt64LittleEndian(src[(y * stride)..]));
        else
            for (int y = 0; y < height; y++) src.Slice(y * stride, 2 * width).CopyTo(dst[(y * dstStride)..]);
    }

    /// <summary>
    /// The end points of a line through the colours of the block, from the channel with the largest range; the other channels by
    /// least squares. Returns the largest error of the four colours on it, as C sums it up.
    /// </summary>
    private static int FitLine(in Block b, Span<int> min, Span<int> max)
    {
        var (minRed, maxRed) = Range(b.Red, b.Used);
        var (minGreen, maxGreen) = Range(b.Green, b.Used);
        var (minBlue, maxBlue) = Range(b.Blue, b.Used);
        int r = maxRed - minRed, g = maxGreen - minGreen, l = maxBlue - minBlue;
        var (main, low, high) = r > g && r > l ? (2, minRed, maxRed) : g > l && g >= r ? (1, minGreen, maxGreen) : (0, minBlue, maxBlue);

        var x = b.Channel(main);
        int count = b.Width * b.Height, sumX = Vector256.Sum(x), spread = count * Vector256.Sum(Simd.MulAddPairs(x, x)) - sumX * sumX, worst = 0;
        for (int i = 0; i < 3; i++)
        {
            if (i == main)
            {
                (min[i], max[i]) = (low, high);
                continue;
            }
            var y = b.Channel(i);
            if (count < 2 || spread == 0)
            {
                min[i] = max[i] = y[0];
                continue;
            }
            int sumY = Vector256.Sum(y), slope = (sumX * sumY - Vector256.Sum(Simd.MulAddPairs(x, y))) / spread, intercept = (sumY - slope * sumX) / count;
            // The slope is not negative: sumX * sumY has all products of the other sum
            int from = 1 + low * slope + intercept, to = 1 + high * slope + intercept;
            from = Math.Clamp(from, 0, 255);
            to = Math.Clamp(to, 0, 255);
            worst = Math.Max(worst, FitError(b, x, y, low, high, from, to));
            (min[i], max[i]) = (from, to);
        }
        return worst;
    }

    /// <summary>calc_lsq_max_fit_error</summary>
    private static int FitError(in Block b, Vector256<short> x, Vector256<short> y, int low, int high, int from, int to)
    {
        // The number of the nearest colour, 1 to 3: (x - low) * 3 / (high - low) + 1, at most 3
        var t = (x - Vector256.Create((short)low)) * Vector256.Create((short)3);
        Vector256<short> second = Vector256.GreaterThanOrEqual(t, Vector256.Create((short)(high - low))), third = Vector256.GreaterThanOrEqual(t, Vector256.Create((short)(2 * (high - low))));
        var errorY = Vector256.Abs(Pick(from, to, second, third) - y);
        var errorX = Vector256.Abs(Pick(low, high, second, third) - x);
        Span<short> ys = stackalloc short[16], xs = stackalloc short[16];
        (errorY & b.Used).CopyTo(ys);
        (errorX & b.Used).CopyTo(xs);
        int worst = 0;
        for (int i = 0; i < 16; i++)
        {
            worst = Math.Max(worst, ys[i]);
            if (xs[i] > worst) worst += xs[i]; // sic
        }
        return worst;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Pick(int from, int to, Vector256<short> second, Vector256<short> third)
    {
        int d = to - from;
        var v = Vector256.ConditionalSelect(second, Vector256.Create((short)(from + d * 2 / 3 + 1)), Vector256.Create((short)(from + d / 3 + 1)));
        return Vector256.ConditionalSelect(third, Vector256.Create((short)(from + d + 1)), v);
    }

    private static void PutPixels(PutBitContext pb, in Block b)
    {
        // The most significant bit is 0 in each pixel; the first pixel comes first
        var v = b.Pixels & Vector256.Create((short)0x7fff);
        var order = Vector256.Create((short)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12);
        var rows = Vector256.Shuffle(v, order).AsUInt64();
        for (int y = 0; y < 4; y++)
        {
            ulong row = rows[y];
            put_bits32(pb, (uint)(row >> 32));
            put_bits32(pb, (uint)row);
        }
    }

    /// <summary>encode_four_color_block</summary>
    private static void PutFourColors(PutBitContext pb, in Block b, ReadOnlySpan<int> min, ReadOnlySpan<int> max)
    {
        put_bits(pb, 16, (uint)(max[0] << 10 | max[1] << 5 | max[2]) & 0x7fff);
        put_bits(pb, 16, (uint)(ushort)(min[0] << 10 | min[1] << 5 | min[2]) | 0x8000);

        // The channel 0 is red above and blue here: that is what C does
        Span<int> step = stackalloc int[3];
        for (int i = 0; i < 3; i++) step[i] = (byte)((max[i] - min[i] + 1) / 3);
        var pairs0 = Pairs(b.Blue, b.Green);
        var pairs1 = Pairs(b.Red, default);
        var (best0, best1) = Distances(pairs0, pairs1, min[0], min[1], min[2]);
        Vector256<int> index0 = default, index1 = default;
        for (int k = 1; k < 4; k++)
        {
            var (d0, d1) = k == 1 ? Distances(pairs0, pairs1, (byte)(min[0] + step[0]), (byte)(min[1] + step[1]), (byte)(min[2] + step[2]))
                : k == 2 ? Distances(pairs0, pairs1, (byte)(max[0] - step[0]), (byte)(max[1] - step[1]), (byte)(max[2] - step[2]))
                : Distances(pairs0, pairs1, max[0], max[1], max[2]);
            var number = Vector256.Create(k);
            index0 = Vector256.ConditionalSelect(Vector256.LessThan(d0, best0), number, index0);
            index1 = Vector256.ConditionalSelect(Vector256.LessThan(d1, best1), number, index1);
            best0 = Vector256.Min(best0, d0);
            best1 = Vector256.Min(best1, d1);
        }
        // Pixels 0-7 and 8-15, the first one in the highest bits; one bit of the numbers at a time
        uint low = Reverse(Bits(index0 << 31) | Bits(index1 << 31) << 8), high = Reverse(Bits(index0 << 30) | Bits(index1 << 30) << 8);
        if (b.Width == 4 && b.Height == 4)
        {
            put_bits32(pb, Spread(high) << 1 | Spread(low));
            return;
        }
        for (int y = 0; y < 4; y++)
        {
            uint last = 0;
            for (int x = 0; x < 4; x++)
            {
                int at = 15 - 4 * y - x;
                if (x < b.Width) last = (high >> at & 1) << 1 | low >> at & 1;
                put_bits(pb, 2, y < b.Height ? last : 0);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Bits(Vector256<int> v) => v.ExtractMostSignificantBits();

    /// <summary>16 bits, the first one becomes the highest.</summary>
    private static uint Reverse(uint v)
    {
        v = v >> 8 | v << 8;
        v = (v >> 4 & 0x0f0f) | (v & 0x0f0f) << 4;
        v = (v >> 2 & 0x3333) | (v & 0x3333) << 2;
        return (v >> 1 & 0x5555) | (v & 0x5555) << 1;
    }

    /// <summary>16 bits to every second place.</summary>
    private static uint Spread(uint v)
    {
        v = (v | v << 8) & 0x00ff00ff;
        v = (v | v << 4) & 0x0f0f0f0f;
        v = (v | v << 2) & 0x33333333;
        return (v | v << 1) & 0x55555555;
    }

    /// <summary>a and b of a pixel side by side: pixels 0-7 and 8-15.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector256<short>, Vector256<short>) Pairs(Vector256<short> a, Vector256<short> b)
    {
        var (a0, a1) = Vector256.Widen(a.AsUInt16());
        var (b0, b1) = Vector256.Widen(b.AsUInt16());
        return ((a0 | b0 << 16).AsInt16(), (a1 | b1 << 16).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector256<int>, Vector256<int>) Distances((Vector256<short>, Vector256<short>) first, (Vector256<short>, Vector256<short>) second, int a, int b, int c)
    {
        Vector256<short> ab = Vector256.Create(a | b << 16).AsInt16(), c0 = Vector256.Create(c).AsInt16();
        Vector256<short> d0 = first.Item1 - ab, d1 = first.Item2 - ab, e0 = second.Item1 - c0, e1 = second.Item2 - c0;
        return (Simd.MulAddPairs(d0, d0) + Simd.MulAddPairs(e0, e0), Simd.MulAddPairs(d1, d1) + Simd.MulAddPairs(e1, e1));
    }
}
