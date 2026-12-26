// Port of the DXT block encoder of libavcodec/texturedspenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.CPort;

internal partial class Dsp
{
    public int dxt1_block_texturedspenc(PU8 dst, long stride, PU8 block)
    {
        DxtEncoder.Color(new(block, (int)stride), dst.Bytes(8));
        return 8;
    }

    public int dxt5_block_texturedspenc(PU8 dst, long stride, PU8 block)
    {
        var t = new DxtEncoder.Texels(block, (int)stride);
        var d = dst.Bytes(16);
        DxtEncoder.Alpha(t.A, d);
        DxtEncoder.Color(t, d[8..]);
        return 16;
    }

    public int dxt5ys_block_texturedspenc(PU8 dst, long stride, PU8 block)
    {
        var t = new DxtEncoder.Texels(block, (int)stride).ToYCoCg();
        var d = dst.Bytes(16);
        DxtEncoder.Alpha(t.A, d);
        DxtEncoder.Color(t, d[8..]);
        return 16;
    }
}

/// <summary>Compresses blocks of 4x4 RGBA pixels as S3TC; all integers and the few floats are those of the C code.</summary>
internal static class DxtEncoder
{
    /// <summary>The 16 pixels by channel.</summary>
    public readonly struct Texels
    {
        public readonly Vector256<short> R, G, B, A;

        private Texels(Vector256<short> r, Vector256<short> g, Vector256<short> b, Vector256<short> a) => (R, G, B, A) = (r, g, b, a);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Texels(PU8 block, int stride)
        {
            Vector128<byte> r0 = Row(block, 0), r1 = Row(block, stride), r2 = Row(block, 2 * stride), r3 = Row(block, 3 * stride);
            // R and B, G and A of each pixel, 8 pixels in a vector; then the 32 bit pairs to one vector per channel
            Vector256<int> low = Vector256.Create(r0, r1).AsInt32(), high = Vector256.Create(r2, r3).AsInt32();
            var mask = Vector256.Create(255);
            R = Vector256.Narrow(low & mask, high & mask);
            G = Vector256.Narrow(low >> 8 & mask, high >> 8 & mask);
            B = Vector256.Narrow(low >> 16 & mask, high >> 16 & mask);
            A = Vector256.Narrow(low >>> 24, high >>> 24);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Row(PU8 p, int offset) => Vector128.Create(p.A.AsSpan(p.O + offset, 16));

        /// <summary>Whether all pixels are the same, alpha as well.</summary>
        public bool IsConstant
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => ((R ^ Vector256.Create(R[0])) | (G ^ Vector256.Create(G[0])) | (B ^ Vector256.Create(B[0])) | (A ^ Vector256.Create(A[0]))) == Vector256<short>.Zero;
        }

        /// <summary>rgba2ycocg: Co, Cg, 0, Y.</summary>
        public Texels ToYCoCg()
        {
            Vector256<short> one = Vector256.Create((short)1), half = Vector256.Create((short)128), zero = Vector256<short>.Zero, max = Vector256.Create((short)255);
            var g = (G + one) >> 1;
            var t = (R + B + Vector256.Create((short)2)) >> 2;
            return new(Vector256.Min(Vector256.Max(half + ((R - B + one) >> 1), zero), max), Vector256.Min(Vector256.Max(half + g - t, zero), max), zero,
                Vector256.Min(Vector256.Max(g + t, zero), max));
        }
    }

    /// <summary>compress_color</summary>
    public static void Color(in Texels t, Span<byte> dst)
    {
        uint mask;
        int max, min;
        if (t.IsConstant)
        {
            (max, min) = Single(t.R[0], t.G[0], t.B[0]);
            mask = 0xAAAAAAAA;
        }
        else
        {
            (max, min) = FindColors(t);
            var weights = Vector256.Create((short)3);
            mask = max != min ? Match(t, max, min, out weights) : 0;
            var (newMax, newMin) = Refine(t, mask, weights);
            if (newMax != max || newMin != min)
            {
                (max, min) = (newMax, newMin);
                mask = max != min ? Match(t, max, min, out _) : 0;
            }
        }
        if (max < min)
        {
            (max, min) = (min, max);
            mask ^= 0x55555555;
        }
        BinaryPrimitives.WriteUInt64LittleEndian(dst, (uint)max | (uint)min << 16 | (ulong)mask << 32);
    }

    /// <summary>The two colours whose mix comes closest to one colour.</summary>
    private static (int Max, int Min) Single(int r, int g, int b)
    {
        ReadOnlySpan<byte> match5 = Dsp.match5, match6 = Dsp.match6;
        return (match5[2 * r] << 11 | match6[2 * g] << 5 | match5[2 * b], match5[2 * r + 1] << 11 | match6[2 * g + 1] << 5 | match5[2 * b + 1]);
    }

    /// <summary>r * x + g * y + b * z of the even and of the odd pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector256<int>, Vector256<int>) Dot(in Texels t, int x, int y, int z)
    {
        Vector256<short> xy = Vector256.Create(x & 0xffff | y << 16).AsInt16(), z0 = Vector256.Create(z & 0xffff).AsInt16();
        var (rg0, rg1) = Pairs(t.R, t.G);
        var (b0, b1) = Pairs(t.B, default);
        return (Simd.MulAddPairs(rg0, xy) + Simd.MulAddPairs(b0, z0), Simd.MulAddPairs(rg1, xy) + Simd.MulAddPairs(b1, z0));
    }

    /// <summary>a and b of a pixel side by side; both are not negative.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector256<short>, Vector256<short>) Pairs(Vector256<short> a, Vector256<short> b)
    {
        // As 32 bit numbers: the even pixels, then the odd ones
        Vector256<int> x = a.AsInt32(), y = b.AsInt32();
        var low = Vector256.Create(0xffff);
        return ((x & low | y << 16).AsInt16(), (x >>> 16 | y & ~low).AsInt16());
    }

    /// <summary>One bit for each pixel from a comparison of what Dot returns: its even pixels are in the first vector and the odd ones in the second.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Bits(Vector256<int> even, Vector256<int> odd) => Spread(even.ExtractMostSignificantBits()) | Spread(odd.ExtractMostSignificantBits()) << 1;

    /// <summary>16 bits to every second place.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Spread(uint v)
    {
        v = (v | v << 8) & 0x00ff00ff;
        v = (v | v << 4) & 0x0f0f0f0f;
        v = (v | v << 2) & 0x33333333;
        return (v | v << 1) & 0x55555555;
    }

    private static (int R, int G, int B) Expand(int v) => (Dsp.expand5[v >> 11 & 31], Dsp.expand6[v >> 5 & 63], Dsp.expand5[v & 31]);

    /// <summary>
    /// match_colors: the nearest of the four colours on the line through the end points for each pixel, two bits each, and the weight of the
    /// first colour in it in thirds.
    /// </summary>
    private static uint Match(in Texels t, int c0, int c1, out Vector256<short> weights)
    {
        var (r0, g0, b0) = Expand(c0);
        var (r1, g1, b1) = Expand(c1);
        int r = r0 - r1, g = g0 - g1, b = b0 - b1;
        int stop0 = r0 * r + g0 * g + b0 * b, stop1 = r1 * r + g1 * g + b1 * b;
        int stop2 = (2 * r0 + r1) / 3 * r + (2 * g0 + g1) / 3 * g + (2 * b0 + b1) / 3 * b, stop3 = (2 * r1 + r0) / 3 * r + (2 * g1 + g0) / 3 * g + (2 * b1 + b0) / 3 * b;
        Vector256<int> c0Point = Vector256.Create((stop1 + stop3) >> 1), middle = Vector256.Create((stop3 + stop2) >> 1), c3Point = Vector256.Create((stop2 + stop0) >> 1);

        var (even, odd) = Dot(t, r, g, b);
        // The numbers of the colours: 0 and 2 above the middle, 1 and 3 below
        Vector256<int> below0 = Vector256.LessThan(even, middle), below1 = Vector256.LessThan(odd, middle);
        var inner0 = Vector256.ConditionalSelect(below0, ~Vector256.LessThan(even, c0Point), Vector256.LessThan(even, c3Point));
        var inner1 = Vector256.ConditionalSelect(below1, ~Vector256.LessThan(odd, c0Point), Vector256.LessThan(odd, c3Point));
        // Weights 3 (0), 0 (1), 2 (2), 1 (3)
        Vector256<int> three = Vector256.Create(3), low = Vector256.Create(0xffff);
        var w0 = (below0 & three) ^ three; // 0 below, else 3
        var w1 = (below1 & three) ^ three;
        w0 = w0 - inner0 + (~below0 & inner0) + (~below0 & inner0);
        w1 = w1 - inner1 + (~below1 & inner1) + (~below1 & inner1);
        weights = (w0 & low | w1 << 16).AsInt16();
        return Spread(Bits(below0, below1)) | Spread(Bits(inner0, inner1)) << 1;
    }

    /// <summary>optimize_colors: the pixels at the ends of the principal axis of the colours.</summary>
    private static (int Max, int Min) FindColors(in Texels t)
    {
        // C counts the first pixel twice
        int meanR = (Vector256.Sum(t.R) + t.R[0] + 8) >> 4, meanG = (Vector256.Sum(t.G) + t.G[0] + 8) >> 4, meanB = (Vector256.Sum(t.B) + t.B[0] + 8) >> 4;
        Vector256<short> r = t.R - Vector256.Create((short)meanR), g = t.G - Vector256.Create((short)meanG), b = t.B - Vector256.Create((short)meanB);
        // The covariances
        float rr = Sum(r, r) / 255.0f, rg = Sum(r, g) / 255.0f, rb = Sum(r, b) / 255.0f, gg = Sum(g, g) / 255.0f, gb = Sum(g, b) / 255.0f, bb = Sum(b, b) / 255.0f;

        float x = Range(t.R), y = Range(t.G), z = Range(t.B);
        for (int i = 0; i < 4; i++)
        {
            float nx = x * rr + y * rg + z * rb, ny = x * rg + y * gg + z * gb, nz = x * rb + y * gb + z * bb;
            (x, y, z) = (nx, ny, nz);
        }
        double size = Math.Abs(x);
        if (Math.Abs(y) > size) size = Math.Abs(y);
        if (Math.Abs(z) > size) size = Math.Abs(z);
        int vr = 299, vg = 587, vb = 114; // the luma
        if (!(size < 4.0f))
        {
            size = 512.0 / size;
            (vr, vg, vb) = ((int)(x * size), (int)(y * size), (int)(z * size));
        }

        var (even, odd) = Dot(t, vr, vg, vb);
        return (Pixel(t, Extreme(even, odd, Vector256.Max(even, odd), true)), Pixel(t, Extreme(even, odd, Vector256.Min(even, odd), false)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Sum(Vector256<short> a, Vector256<short> b) => Vector256.Sum(Simd.MulAddPairs(a, b));

    /// <summary>The first pixel with the largest or smallest value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Extreme(Vector256<int> even, Vector256<int> odd, Vector256<int> v, bool max)
    {
        Vector128<int> a = v.GetLower(), b = v.GetUpper();
        a = max ? Vector128.Max(a, b) : Vector128.Min(a, b);
        b = Vector128.Shuffle(a, Vector128.Create(2, 3, 0, 1));
        a = max ? Vector128.Max(a, b) : Vector128.Min(a, b);
        b = Vector128.Shuffle(a, Vector128.Create(1, 0, 3, 2));
        a = max ? Vector128.Max(a, b) : Vector128.Min(a, b);
        var value = Vector256.Create(a[0]);
        return BitOperations.TrailingZeroCount(Bits(Vector256.Equals(even, value), Vector256.Equals(odd, value)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Range(Vector256<short> v)
    {
        Vector128<short> max = Vector128.Max(v.GetLower(), v.GetUpper()), min = Vector128.Min(v.GetLower(), v.GetUpper());
        // Both as bytes, the minimum as 255 - min
        var m = Vector128.Narrow(max, Vector128.Create((short)255) - min).AsByte();
        m = Vector128.Max(m, (m.AsUInt64() >>> 32).AsByte());
        m = Vector128.Max(m, (m.AsUInt64() >>> 16).AsByte());
        m = Vector128.Max(m, (m.AsUInt64() >>> 8).AsByte());
        return m[0] - (255 - m[8]);
    }

    /// <summary>A pixel as RGB565.</summary>
    private static int Pixel(in Texels t, int i)
    {
        i &= 15;
        return Scale(t.R[i], 31) << 11 | Scale(t.G[i], 63) << 5 | Scale(t.B[i], 31);
    }

    /// <summary>mul8: a * b / 255, rounded.</summary>
    private static int Scale(int a, int b)
    {
        a = a * b + 128;
        return a + (a >> 8) >> 8;
    }

    /// <summary>refine_colors: the best end points for the numbers in the mask by least squares.</summary>
    private static (int Max, int Min) Refine(in Texels t, uint mask, Vector256<short> weights)
    {
        int sumR = Vector256.Sum(t.R), sumG = Vector256.Sum(t.G), sumB = Vector256.Sum(t.B);
        // One number for all: there is no solution, so take the best match for the average
        if ((mask ^ mask << 2) < 4) return Single(sumR + 8 >> 4, sumG + 8 >> 4, sumB + 8 >> 4);

        int r1 = Sum(t.R, weights), g1 = Sum(t.G, weights), b1 = Sum(t.B, weights);
        int r2 = 3 * sumR - r1, g2 = 3 * sumG - g1, b2 = 3 * sumB - b1;
        // Sums of w * w, w * (3 - w), (3 - w) * (3 - w)
        int sum = Vector256.Sum(weights), xx = Sum(weights, weights), xy = 3 * sum - xx, yy = 16 * 9 - 6 * sum + xx;
        float f5 = 3f * 31f / 255f / (float)(xx * yy - xy * xy), f6 = f5 * 63f / 31f;
        return (Solve(r1 * yy - r2 * xy, f5, 31) << 11 | Solve(g1 * yy - g2 * xy, f6, 63) << 5 | Solve(b1 * yy - b2 * xy, f5, 31),
            Solve(r2 * xx - r1 * xy, f5, 31) << 11 | Solve(g2 * xx - g1 * xy, f6, 63) << 5 | Solve(b2 * xx - b1 * xy, f5, 31));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Solve(int v, float factor, int max) => Math.Clamp((int)((float)v * factor + 0.5f), 0, max);

    /// <summary>compress_alpha: the extremes, and three bits for each pixel for its place between them.</summary>
    public static void Alpha(Vector256<short> a, Span<byte> dst)
    {
        Vector128<short> high = Vector128.Max(a.GetLower(), a.GetUpper()), low = Vector128.Min(a.GetLower(), a.GetUpper());
        int max = 0, min = 255;
        for (int i = 0; i < 8; i++) (max, min) = (Math.Max(max, high[i]), Math.Min(min, low[i]));
        ulong bits = (uint)max | (uint)min << 8;
        if (max != min)
        {
            int dist = max - min, bias = (dist < 8 ? dist - 1 : dist / 2 + 2) - min * 7;
            // The place from 0 (min) to 7 (max), one bit after the other
            var v = a * Vector256.Create((short)7) + Vector256.Create((short)bias);
            Vector256<short> d4 = Vector256.Create((short)(4 * dist)), d2 = Vector256.Create((short)(2 * dist)), d1 = Vector256.Create((short)dist);
            var above4 = Vector256.GreaterThanOrEqual(v, d4);
            v -= d4 & above4;
            var above2 = Vector256.GreaterThanOrEqual(v, d2);
            v -= d2 & above2;
            var place = (above4 & Vector256.Create((short)4)) + (above2 & Vector256.Create((short)2)) - Vector256.GreaterThanOrEqual(v, d1);
            // 0 and 1 stand for the extremes
            var index = -place & Vector256.Create((short)7);
            index ^= Vector256.LessThan(index, Vector256.Create((short)2)) & Vector256.Create((short)1);
            var bytes = Vector128.Narrow(index.GetLower(), index.GetUpper()).AsUInt64();
            bits |= Join(bytes[0]) << 16 | Join(bytes[1]) << 40;
        }
        BinaryPrimitives.WriteUInt64LittleEndian(dst, bits);
    }

    /// <summary>3 bits in each byte to 24 bits.</summary>
    private static ulong Join(ulong v)
    {
        v = v & 0x0007000700070007 | v >> 5 & 0x0038003800380038;
        v = v & 0x0000003f0000003f | v >> 10 & 0x00000fc000000fc0;
        return v & 0xfff | v >> 20 & 0xfff000;
    }
}
