// Port of the run length encoders of libavcodec/sgienc.c, pcxenc.c, hdrenc.c, sunrastenc.c, aliaspixenc.c, qtrleenc.c, the rows of fitsenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.CPort;

internal partial class ImgBase
{
    public int ff_rle_count_pixels(PU8 start, int len, int bpp, int same)
    {
        int max = Math.Min(127, len), count = 1;
        if (max <= 1) return 1;
        var s = start.A.AsSpan(start.O, max * bpp);
        for (int pos = bpp; count < max; pos += bpp, count++)
        {
            bool equal = bpp switch
            {
                1 => s[pos - 1] == s[pos],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(s[(pos - 2)..]) == BinaryPrimitives.ReadUInt16LittleEndian(s[pos..]),
                _ => s.Slice(pos - bpp, bpp).SequenceEqual(s.Slice(pos, bpp)),
            };
            if (equal == (same != 0)) continue;
            if (same == 0)
            {
                // 0 1 1 0 is shorter as one group of single bytes; with larger pixels a run is as good or better
                if (bpp == 1 && count + 1 < max && s[pos] != s[pos + 1]) continue;
                count--;
            }
            break;
        }
        return count;
    }
}

internal partial class SgiEnc
{
    private byte[] _line = [], _equal = [];

    /// <summary>One channel of a row with 8 bits. Returns the length, or 0 if it does not fit.</summary>
    private int c2cs_rle_row(PutByteContext pb, PU8 src, int width, int depth)
    {
        if (_line.Length != width) (_line, _equal) = (new byte[width], new byte[ByteRuns.BitmapSize(width)]);
        ByteRuns.Channel(src.A.AsSpan(src.O, (width - 1) * depth + 1), _line, depth);
        // The packet has room for twice the size
        int left = (int)(pb.buffer_end - pb.buffer);
        if (left < 2 * width) return 0;
        int length = ByteRuns.Encode(_line, pb.buffer.Bytes(left), _equal, runXor: 0, runAdd: 0, rawAdd: 0x80);
        pb.buffer += length;
        return length;
    }
}

internal partial class PcxEnc
{
    private byte[] _line = [], _equal = [];

    public int pcx_rle_encode(PU8 dst, int dst_size, PU8 src, int src_plane_size, int nplanes)
    {
        int pad = src_plane_size & 1;
        if (dst_size < 2L * (src_plane_size + pad) * nplanes || src_plane_size <= 0) return -EINVAL;
        if (_line.Length != src_plane_size) (_line, _equal) = (new byte[src_plane_size], new byte[ByteRuns.BitmapSize(src_plane_size)]);
        var d = dst.Bytes(dst_size);
        int o = 0;
        for (int p = 0; p < nplanes; p++) o += EncodePlane(src.A.AsSpan(src.O + p, (src_plane_size - 1) * nplanes + 1), d[o..], nplanes, pad != 0);
        return o;
    }

    private int EncodePlane(ReadOnlySpan<byte> src, Span<byte> d, int planes, bool pad)
    {
        const int maxCount = 0x3f;
        ByteRuns.Channel(src, _line, planes);
        ByteRuns.FindEqual(_line, _equal);
        ReadOnlySpan<byte> line = _line, equal = _equal;
        int o = 0, literals = pad ? line.Length - 1 : line.Length;
        for (int x = 0; x < line.Length;)
        {
            // Single bytes below 0xC0 stay as they are
            int next = NextSpecial(line, equal, x, literals);
            if (next > x)
            {
                ByteRuns.Copy(line, x, d, o, next - x);
                o += next - x;
                x = next;
                continue;
            }
            int count = ByteRuns.Length(equal, x, Math.Min(maxCount, line.Length - x));
            byte value = line[x];
            x += count;
            // A zero for the padding may join the last run
            if (pad && x == line.Length && value == 0 && count < maxCount) (count, pad) = (count + 1, false);
            if (count != 1 || value >= 0xC0) d[o++] = (byte)(0xC0 | count);
            d[o++] = value;
        }
        if (pad) d[o++] = 0;
        return o;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int NextSpecial(ReadOnlySpan<byte> src, ReadOnlySpan<byte> equal, int x, int end)
    {
        while (x + 32 <= end)
        {
            uint special = (uint)ByteRuns.Window(equal, x) | Vector256.GreaterThanOrEqual(Vector256.Create(src.Slice(x, 32)), Vector256.Create((byte)0xC0)).ExtractMostSignificantBits();
            if (special != 0) return x + BitOperations.TrailingZeroCount(special);
            x += 32;
        }
        for (; x < end; x++)
            if (src[x] >= 0xC0 || (ByteRuns.Window(equal, x) & 1) != 0) break;
        return x;
    }
}

internal partial class HdrEnc
{
    private byte[] _equal = [];
    private readonly PU8 _one = PU8.Alloc(4);

    /// <summary>float2rgbe of a row; the scanline gets the mantissas of the three colours and the exponents one after the other.</summary>
    private void c2cs_rgbe_row(PU8 dst, PF32 red, PF32 green, PF32 blue, int width)
    {
        ReadOnlySpan<byte> r = red.A.AsSpan(red.O, 4 * width), g = green.A.AsSpan(green.O, 4 * width), b = blue.A.AsSpan(blue.O, 4 * width);
        Span<byte> dr = dst.Bytes(width), dg = (dst + width).Bytes(width), db = (dst + 2 * width).Bytes(width), de = (dst + 3 * width).Bytes(width);
        PU8 one = _one;
        for (int x = 0; x < width;)
        {
            if (x + 16 <= width)
            {
                var (lowR, lowG, lowB, lowE, ok0) = Convert(Load(r, x), Load(g, x), Load(b, x));
                var (highR, highG, highB, highE, ok1) = Convert(Load(r, x + 8), Load(g, x + 8), Load(b, x + 8));
                if (ok0 && ok1)
                {
                    Pack(lowR, highR).CopyTo(dr.Slice(x, 16));
                    Pack(lowG, highG).CopyTo(dg.Slice(x, 16));
                    Pack(lowB, highB).CopyTo(db.Slice(x, 16));
                    Pack(lowE, highE).CopyTo(de.Slice(x, 16));
                    x += 16;
                    continue;
                }
            }
            // The last ones, infinity and NaN
            for (int end = Math.Min(x + 16, width); x < end; x++)
            {
                float2rgbe(one, BinaryPrimitives.ReadSingleLittleEndian(r[(4 * x)..]), BinaryPrimitives.ReadSingleLittleEndian(g[(4 * x)..]), BinaryPrimitives.ReadSingleLittleEndian(b[(4 * x)..]));
                (dr[x], dg[x], db[x], de[x]) = (one[0], one[1], one[2], one[3]);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Load(ReadOnlySpan<byte> s, int i) => Vector256.Create(s.Slice(4 * i, 32)).AsSingle();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Pack(Vector256<int> low, Vector256<int> high) =>
        Simd.PackUs(Simd.PackSs(low.GetLower(), low.GetUpper()), Simd.PackSs(high.GetLower(), high.GetUpper()));

    /// <summary>The scale for the mantissas is 256 / 2^e, with the exponent e of the largest colour for a mantissa from 0.5 to 1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector256<int> R, Vector256<int> G, Vector256<int> B, Vector256<int> E, bool Finite) Convert(Vector256<float> r, Vector256<float> g, Vector256<float> b)
    {
        // FFMAX3 also for NaN
        var v = Vector256.ConditionalSelect(Vector256.GreaterThan(r, g), r, g);
        v = Vector256.ConditionalSelect(Vector256.GreaterThan(v, b), v, b);
        bool finite = Vector256.LessThanAll(v, Vector256.Create(float.PositiveInfinity));
        // All zero below the limit. Negative numbers are there as well
        var used = Vector256.GreaterThanOrEqual(v, Vector256.Create(1e-32f)).AsInt32();
        var e = (v.AsInt32() >>> 23) - Vector256.Create(126);
        var scale = ((Vector256.Create(127 + 8) - e) << 23 & used).AsSingle();
        return (Vector256.ConvertToInt32Native(r * scale), Vector256.ConvertToInt32Native(g * scale), Vector256.ConvertToInt32Native(b * scale), e + Vector256.Create(128) & used, finite);
    }

    /// <summary>
    /// rle of a plane: runs of at least 4 equal bytes, and what is between them in groups of up to 128 bytes, but as a run too if these are
    /// two or three equal bytes.
    /// </summary>
    private void c2cs_rle(ref PU8 buffer, PU8 data, int width)
    {
        if (_equal.Length != ByteRuns.BitmapSize(width)) _equal = new byte[ByteRuns.BitmapSize(width)];
        ReadOnlySpan<byte> src = data.Bytes(width), equal = _equal;
        ByteRuns.FindEqual(src, _equal);
        var dst = buffer.A.AsSpan(buffer.O);
        int o = 0;
        for (int x = 0; x < width;)
        {
            int run = ByteRuns.Next(equal, x, width, four: true), before = run - x;
            if (before is 2 or 3 && ByteRuns.Length(equal, x, before) == before)
            {
                (dst[o], dst[o + 1]) = ((byte)(128 + before), src[x]);
                o += 2;
                x = run;
            }
            while (x < run)
            {
                int n = Math.Min(128, run - x);
                dst[o] = (byte)n;
                ByteRuns.Copy(src, x, dst, o + 1, n);
                o += n + 1;
                x += n;
            }
            if (x >= width) break;
            int count = ByteRuns.Length(equal, x, Math.Min(127, width - x));
            (dst[o], dst[o + 1]) = ((byte)(128 + count), src[x]);
            o += 2;
            x += count;
        }
        buffer += o;
    }
}

internal partial class SunrastEnc
{
    private const byte Trigger = 0x80;
    private byte[] _image = [], _equal = [];

    /// <summary>RT_BYTE_ENCODED: runs may go on in the next row, so it works on the whole image, with rows padded to an even length.</summary>
    private void c2cs_rle(PutByteContext pb, PU8 pixels, int linesize, int length, int padded, int height)
    {
        int size = padded * height;
        if (_image.Length != size) (_image, _equal) = (new byte[size], new byte[ByteRuns.BitmapSize(size)]);
        for (int y = 0; y < height; y++)
        {
            var row = _image.AsSpan(y * padded, padded);
            pixels.A.AsSpan(pixels.O + y * linesize, length).CopyTo(row);
            if (padded > length) row[length] = row[length - 1];
        }
        ByteRuns.FindEqual(_image, _equal);
        ReadOnlySpan<byte> src = _image, equal = _equal;
        var dst = pb.buffer.A.AsSpan(pb.buffer.O, (int)(pb.buffer_end - pb.buffer));
        int o = 0;
        for (int x = 0; x < size;)
        {
            // Bytes that are neither 0x80 nor in a run of more than 2 stay as they are
            int next = NextSpecial(src, equal, x);
            if (next > x)
            {
                ByteRuns.Copy(src, x, dst, o, next - x);
                o += next - x;
                x = next;
                continue;
            }
            int run = ByteRuns.Length(equal, x, Math.Min(256, size - x));
            dst[o] = Trigger;
            dst[o + 1] = (byte)(run - 1);
            o += 2;
            if (run > 1) dst[o++] = src[x];
            x += run;
        }
        pb.buffer += o;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int NextSpecial(ReadOnlySpan<byte> src, ReadOnlySpan<byte> equal, int x)
    {
        while (x + 32 <= src.Length)
        {
            ulong bits = ByteRuns.Window(equal, x);
            uint special = (uint)(bits & bits >> 1) | Vector256.Equals(Vector256.Create(src.Slice(x, 32)), Vector256.Create(Trigger)).ExtractMostSignificantBits();
            if (special != 0) return x + BitOperations.TrailingZeroCount(special);
            x += 32;
        }
        for (; x < src.Length; x++)
            if (src[x] == Trigger || (ByteRuns.Window(equal, x) & 3) == 3) break;
        return x;
    }
}

internal partial class AliasPixEnc
{
    /// <summary>A row of BGR: the count and the pixel for each run.</summary>
    private static void c2cs_row24(ref PU8 buf, PU8 src, int width)
    {
        var s = src.Bytes(3 * width);
        var d = buf.Bytes(4 * width);
        int o = 0;
        uint pixel = Pixel(s, 0);
        for (int x = 0; x < width; o += 4)
        {
            int start = x;
            uint next;
            do next = ++x < width ? Pixel(s, x) : ~0u;
            while (next == pixel && x - start < 255);
            BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(o, 4), pixel << 8 | (uint)(x - start));
            pixel = next;
        }
        buf += o;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Pixel(ReadOnlySpan<byte> s, int x) =>
        x > 0 ? BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(3 * x - 1, 4)) >> 8 : BinaryPrimitives.ReadUInt16LittleEndian(s) | (uint)s[2] << 16;
}

internal partial class FitsEnc
{
    /// <summary>16 bit big endian samples with the first bit flipped.</summary>
    private static void c2cs_row16(PU8 dst, PU8 src, int width)
    {
        var s = src.Bytes(2 * width);
        var d = dst.Bytes(2 * width);
        while (s.Length >= 32 && d.Length >= 32)
        {
            (Vector256.Create(s[..32]) ^ Vector256.Create((ushort)0x80).AsByte()).CopyTo(d);
            s = s[32..];
            d = d[32..];
        }
        for (int i = 0; i + 1 < s.Length; i += 2) (d[i], d[i + 1]) = ((byte)(s[i] ^ 0x80), s[i + 1]);
    }
}

internal partial class QtrleEnc
{
    private interface IPixel
    {
        static abstract int Size { get; }
        static abstract uint Read(ReadOnlySpan<byte> s, int x);
    }

    private readonly struct Pixel16 : IPixel
    {
        public static int Size => 2;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Read(ReadOnlySpan<byte> s, int x) => BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(2 * x, 2));
    }

    private readonly struct Pixel24 : IPixel
    {
        public static int Size => 3;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Read(ReadOnlySpan<byte> s, int x) =>
            x > 0 ? BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(3 * x - 1, 4)) >> 8 : BinaryPrimitives.ReadUInt16LittleEndian(s) | (uint)s[2] << 16;
    }

    private readonly struct Pixel32 : IPixel
    {
        public static int Size => 4;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Read(ReadOnlySpan<byte> s, int x) => BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(4 * x, 4));
    }

    /// <summary>The best code for the rest of the line from each pixel on, from the last pixel to the first.</summary>
    private static void c2cs_plan_line(QtrleEncContext s, PU8 line, PU8 previous)
    {
        int width = s.logical_width, size = s.pixel_size;
        ReadOnlySpan<byte> now = line.Bytes(width * size), before = s.key_frame != 0 ? default : previous.Bytes(width * size);
        var lengths = s.length_table.A.AsSpan(s.length_table.O, 4 * (width + 1));
        var codes = s.rlecode_table.A.AsSpan(s.rlecode_table.O, width);
        var skips = s.skip_table.Bytes(width);
        if (size == 2) Plan<Pixel16>(now, before, lengths, codes, skips);
        else if (size == 3) Plan<Pixel24>(now, before, lengths, codes, skips);
        else Plan<Pixel32>(now, before, lengths, codes, skips);
    }

    private static void Plan<T>(ReadOnlySpan<byte> now, ReadOnlySpan<byte> before, Span<byte> lengths, Span<byte> codes, Span<byte> skips) where T : struct, IPixel
    {
        const int none = int.MaxValue / 2;
        int width = codes.Length, skip = 0, repeat = 0, bulkCost = 1 + T.Size;
        // The best place for the end of a group of single pixels, and the next one for when that gets too far away
        int best = none, bestEnd = width, second = none, secondEnd = width;
        int length = 0; // of the code for the pixels after this one
        uint next = 0;
        BinaryPrimitives.WriteInt32LittleEndian(lengths[(4 * width)..], 0);
        for (int i = width - 1; i >= 0; i--)
        {
            if (i + 127 < bestEnd) (best, bestEnd, second, secondEnd) = (second, secondEnd, none, width);
            if (i == 0)
            {
                bulkCost++;
                best++;
                second++;
            }
            int cost = length + bulkCost;
            if (cost <= second)
            {
                if (cost <= best) (best, bestEnd, second) = (cost, i + 1, none);
                else (second, secondEnd) = (cost, i + 1);
            }

            uint pixel = T.Read(now, i);
            skip = before.Length != 0 && pixel == T.Read(before, i) ? Math.Min(skip + 1, 254) : 0;
            skips[i] = (byte)skip;
            repeat = pixel == next && i < width - 1 ? Math.Min(repeat + 1, 128) : 1;
            next = pixel;

            int code;
            if (skip == 0 && repeat == 1) (length, code) = (best, bestEnd - i);
            else
            {
                // The code for a skip is there anyway at the first pixel; the others need one byte more
                int first = i == 0 ? 1 : 0;
                int skipCost = BinaryPrimitives.ReadInt32LittleEndian(lengths.Slice(4 * (i + skip), 4)) + 2 - first;
                int repeatCost = BinaryPrimitives.ReadInt32LittleEndian(lengths.Slice(4 * (i + repeat), 4)) + 1 + T.Size + first;
                (length, code) = repeat > 1 && (skip == 0 || repeatCost < skipCost) ? (repeatCost, -repeat) : (skipCost, 0);
            }
            BinaryPrimitives.WriteInt32LittleEndian(lengths.Slice(4 * i, 4), length);
            codes[i] = (byte)code;
            best += T.Size;
            second += T.Size;
        }
    }
}
