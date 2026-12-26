// Port of encode_frame of libavcodec/msvideo1enc.c, with what avpriv_elbg_do of libavcodec/elbg.c does for one and two colours (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.CPort;

internal partial class MsVideo1Enc
{
    private const int SkipPrefix = 0x8400, MaxSkips = 0x03FF, Quality = 24;
    /// <summary>The previous picture as it is decoded, 15 bits per pixel.</summary>
    private ushort[] _previous = [];

    /// <summary>
    /// A group of pixels with one colour. The colour is the mean, as the only step of ELBG gives; its moves of cells never happen with two
    /// colours, so its random numbers have no effect.
    /// </summary>
    private struct Group
    {
        public int R, G, B;
        /// <summary>The sum of the squared errors less that of the squared samples.</summary>
        public int Error;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Group(int r, int g, int b, int n)
        {
            // (sum + n / 2) / n; an empty group is black
            uint inverse = Inverse[n];
            (R, G, B) = ((int)((uint)(r + (n >> 1)) * inverse >> 16), (int)((uint)(g + (n >> 1)) * inverse >> 16), (int)((uint)(b + (n >> 1)) * inverse >> 16));
            Error = n * (R * R + G * G + B * B) - 2 * (R * r + G * g + B * b);
        }

        public readonly int Color => R << 10 | G << 5 | B;
    }

    /// <summary>65536 / n rounded up; exact for sums of up to 16 samples of 5 bits.</summary>
    private static ReadOnlySpan<uint> Inverse => [0, 65536, 32768, 21846, 16384, 13108, 10923, 9363, 8192, 7282, 6554, 5958, 5462, 5042, 4682, 4370, 4096];

    public int encode_frame(AVCodecContext avctx, AVPacket pkt, AVFrame pict, ref int got_packet)
    {
        var c = (Msvideo1EncContext)avctx.priv_data;
        int width = avctx.width, height = avctx.height;
        int ret = ff_alloc_packet(avctx, pkt, width * height * 9 + 16384);
        if (ret < 0) return ret;
        if (_previous.Length != width * height) _previous = new ushort[width * height];
        bool key = c.keyint >= avctx.keyint_min;
        int stride = pict.linesize[0], length = 0, skips = 0;
        bool anySkip = false;
        var dst = pkt.data.Bytes(pkt.size);

        // From the bottom up, rows of blocks as well as the rows in them
        for (int y = 0; y < height; y += 4)
        {
            int bottom = height - 1 - y;
            ReadOnlySpan<byte> row0 = Row(pict, stride, bottom, width), row1 = Row(pict, stride, bottom - 1, width), row2 = Row(pict, stride, bottom - 2, width), row3 = Row(pict, stride, bottom - 3, width);
            var previous = _previous.AsSpan(y * width, 4 * width);
            for (int x = 0; x + 4 <= width; x += 4)
            {
                var pixels = Vector256.Create(BinaryPrimitives.ReadUInt64LittleEndian(row0.Slice(2 * x, 8)), BinaryPrimitives.ReadUInt64LittleEndian(row1.Slice(2 * x, 8)),
                    BinaryPrimitives.ReadUInt64LittleEndian(row2.Slice(2 * x, 8)), BinaryPrimitives.ReadUInt64LittleEndian(row3.Slice(2 * x, 8))).AsInt16();
                // The previous picture is stored block by block
                int n = EncodeBlock(pixels, previous.Slice(4 * x, 16), key, dst[(skips != 0 ? length + 2 : length)..]);
                if (n == 0)
                {
                    anySkip = true;
                    if (++skips != MaxSkips) continue;
                }
                if (skips != 0)
                {
                    // The place for it was left free
                    BinaryPrimitives.WriteUInt16LittleEndian(dst[length..], (ushort)(skips | SkipPrefix));
                    length += 2;
                    skips = 0;
                }
                length += n;
            }
        }
        if (skips != 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dst[length..], (ushort)(skips | SkipPrefix));
            length += 2;
        }
        dst[length++] = 0;
        dst[length++] = 0;

        if (!anySkip) key = true;
        c.keyint = key ? 0 : c.keyint + 1;
        if (key) pkt.flags |= 1 /* AV_PKT_FLAG_KEY */;
        pkt.size = length;
        got_packet = 1;
        return 0;
    }

    private static ReadOnlySpan<byte> Row(AVFrame f, int stride, int y, int width) => f.data[0].A.AsSpan(f.data[0].O + y * stride, 2 * width);

    /// <summary>Writes the best code for a block and updates the previous picture. Returns the number of bytes, 0 for a block to skip.</summary>
    private static int EncodeBlock(Vector256<short> pixels, Span<ushort> previous, bool key, Span<byte> dst)
    {
        var five = Vector256.Create((short)31);
        Vector256<short> r = pixels >> 10 & five, g = pixels >> 5 & five, b = pixels & five;
        int bestScore = int.MaxValue;
        if (!key)
        {
            var p = Vector256.Create<ushort>(previous).AsInt16();
            bestScore = Squares((p >> 10) - r, (p >> 5 & five) - g, (p & five) - b) / Quality;
        }
        int squares = Squares(r, g, b), sumR = Vector256.Sum(r), sumG = Vector256.Sum(g), sumB = Vector256.Sum(b);

        // One colour
        var fill = new Group(sumR, sumG, sumB, 16);
        if (fill.R == 1)
        {
            // It would be read as the code for skipped blocks
            fill.R = 0;
            fill.Error = 16 * (fill.G * fill.G + fill.B * fill.B) - 2 * (fill.G * sumG + fill.B * sumB);
        }
        int mode = 0, score = (squares + fill.Error) / Quality + 2;
        if (score < bestScore) (bestScore, mode) = (score, 1);

        // Two colours: pixels nearer to pixel 5 than to pixel 0
        uint two = Nearer(r, g, b, r[0], g[0], b[0], r[5], g[5], b[5], out uint same);
        while (true)
        {
            // The same distance to both: the colour of the pixel before
            uint more = two | same & two << 1;
            if (more == two) break;
            two = more;
        }
        var mask = Expand(two);
        int r1 = Vector256.Sum(r & mask), g1 = Vector256.Sum(g & mask), b1 = Vector256.Sum(b & mask), n = BitOperations.PopCount(two);
        Group first = new(sumR - r1, sumG - g1, sumB - b1, 16 - n), second = new(r1, g1, b1, n);
        score = (squares + first.Error + second.Error) / Quality + 6;
        if (score < bestScore) (bestScore, mode) = (score, 2);

        // Two colours for each quarter
        Quarters q = default;
        uint eight = q.Split(r, g, b);
        score = (squares + q.Error()) / Quality + 18;
        if (score < bestScore) mode = 3;

        switch (mode)
        {
            case 0: return 0;
            case 1:
                Vector256.Create((ushort)fill.Color).CopyTo(previous);
                BinaryPrimitives.WriteUInt16LittleEndian(dst, (ushort)(fill.Color | 0x8000));
                return 2;
            case 2:
                Vector256.ConditionalSelect(mask, Vector256.Create((short)second.Color), Vector256.Create((short)first.Color)).AsUInt16().CopyTo(previous);
                // The last pixel has always the second colour
                if ((two & 0x8000) == 0) (first, second, two) = (second, first, ~two);
                BinaryPrimitives.WriteUInt16LittleEndian(dst, (ushort)~two);
                BinaryPrimitives.WriteUInt32LittleEndian(dst[2..], (uint)(first.Color | second.Color << 16));
                return 6;
            default:
                return q.Write(eight, previous, dst);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Squares(Vector256<short> r, Vector256<short> g, Vector256<short> b) => Vector256.Sum(Simd.MulAddPairs(r, r) + Simd.MulAddPairs(g, g) + Simd.MulAddPairs(b, b));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Nearer(Vector256<short> r, Vector256<short> g, Vector256<short> b, short r0, short g0, short b0, short r1, short g1, short b1, out uint same) =>
        Nearer(r, g, b, Vector256.Create(r0), Vector256.Create(g0), Vector256.Create(b0), Vector256.Create(r1), Vector256.Create(g1), Vector256.Create(b1), out same);

    /// <summary>A bit for each pixel that is nearer to the second colour, and one where both are equally far.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Nearer(Vector256<short> r, Vector256<short> g, Vector256<short> b, Vector256<short> r0, Vector256<short> g0, Vector256<short> b0,
        Vector256<short> r1, Vector256<short> g1, Vector256<short> b1, out uint same)
    {
        r0 -= r;
        g0 -= g;
        b0 -= b;
        r1 -= r;
        g1 -= g;
        b1 -= b;
        Vector256<short> d0 = r0 * r0 + g0 * g0 + b0 * b0, d1 = r1 * r1 + g1 * g1 + b1 * b1;
        // Both masks as bytes at once
        Vector256<short> less = Vector256.LessThan(d1, d0), equal = Vector256.Equals(d1, d0);
        uint bits = Vector256.Create(Vector128.Narrow(less.GetLower(), less.GetUpper()), Vector128.Narrow(equal.GetLower(), equal.GetUpper())).ExtractMostSignificantBits();
        same = bits >> 16;
        return bits & 0xffff;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Expand(uint bits)
    {
        var bit = Vector256.Create((ushort)1, 2, 4, 8, 16, 32, 64, 128, 256, 512, 1024, 2048, 4096, 8192, 16384, 32768);
        return Vector256.Equals(Vector256.Create((ushort)bits) & bit, bit).AsInt16();
    }

    /// <summary>The colours of the four 2x2 blocks: left and right below, left and right above.</summary>
    private struct Quarters
    {
        [InlineArray(8)]
        private struct Groups { private Group _0; }

        private Groups _groups;

        public uint Split(Vector256<short> r, Vector256<short> g, Vector256<short> b)
        {
            // The first two pixels of each quarter are the colours to start with
            var (r0, r1) = Start(r);
            var (g0, g1) = Start(g);
            var (b0, b1) = Start(b);
            uint bits = Nearer(r, g, b, r0, g0, b0, r1, g1, b1, out uint same);
            // The order of pixels in a quarter is left, right, left above, right above
            bits |= same & (bits & 0x0505) << 1;
            bits |= same & (bits & 0x0a0a) << 3;
            bits |= same & (bits & 0x5050) << 1;

            var mask = Expand(bits);
            Vector128<int> allR = Sums(r), allG = Sums(g), allB = Sums(b), oneR = Sums(r & mask), oneG = Sums(g & mask), oneB = Sums(b & mask);
            for (int i = 0; i < 4; i++)
            {
                int n = BitOperations.PopCount(bits & Pixels[i]);
                _groups[2 * i] = new(allR[i] - oneR[i], allG[i] - oneG[i], allB[i] - oneB[i], 4 - n);
                _groups[2 * i + 1] = new(oneR[i], oneG[i], oneB[i], n);
            }
            return bits;
        }

        private static ReadOnlySpan<uint> Pixels => [0x0033, 0x00cc, 0x3300, 0xcc00];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static (Vector256<short>, Vector256<short>) Start(Vector256<short> v)
        {
            // Pixels 0, 2, 8, 10 for two columns and two rows each
            Vector256<int> pairs = v.AsInt32();
            var even = pairs & Vector256.Create(0xffff);
            even |= even << 16;
            var odd = pairs >>> 16;
            odd |= odd << 16;
            var rows = Vector256.Create(0, 1, 0, 1, 4, 5, 4, 5);
            return (Vector256.Shuffle(even, rows).AsInt16(), Vector256.Shuffle(odd, rows).AsInt16());
        }

        /// <summary>The sums of the quarters.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<int> Sums(Vector256<short> v)
        {
            var pairs = Simd.MulAddPairs(v, Vector256.Create((short)1)).AsInt64(); // two pairs of a row in each
            Vector128<long> low = pairs.GetLower(), high = pairs.GetUpper();
            return Vector128.Create(low[0] + low[1], high[0] + high[1]).AsInt32();
        }

        public readonly int Error()
        {
            int sum = 0;
            foreach (ref readonly var g in (ReadOnlySpan<Group>)_groups) sum += g.Error;
            return sum;
        }

        public int Write(uint bits, Span<ushort> previous, Span<byte> dst)
        {
            // The last pixel has always the second colour
            if ((bits & 0x8000) == 0)
            {
                (_groups[6], _groups[7]) = (_groups[7], _groups[6]);
                bits ^= 0xcc00;
            }
            BinaryPrimitives.WriteUInt16LittleEndian(dst, (ushort)~bits);
            for (int i = 0; i < 8; i++) BinaryPrimitives.WriteUInt16LittleEndian(dst[(2 * i + 2)..], (ushort)(_groups[i].Color | (i == 0 ? 0x8000 : 0)));
            for (int i = 0; i < 16; i++) previous[i] = (ushort)_groups[(int)((i >> 1 & 1) * 2 + (i >> 3) * 4 + (bits >> i & 1))].Color;
            return 18;
        }
    }
}
