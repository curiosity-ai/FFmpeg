// Port of kvazaar src/strategies/generic/picture-generic.c, src/strategies/strategies-picture.h and the block comparisons of src/image.c
// (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC, project contributors). See licences/kvazaar.txt.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Kvazaar;

/// <summary>Distances between blocks of 8 bit samples, and copies.</summary>
internal static class Pixels
{
    public static void Copy(byte[] src, int so, int srcStride, byte[] dst, int d, int dstStride, int width, int height)
    {
        switch (width)
        {
            case 4:
                for (; height > 0; height--, so += srcStride, d += dstStride) Simd.Store4(dst, d, Simd.Load4(src, so));
                break;
            case 8:
                for (; height > 0; height--, so += srcStride, d += dstStride) Simd.Store8(dst, d, Simd.Load8(src, so));
                break;
            case 16:
                for (; height > 0; height--, so += srcStride, d += dstStride) Simd.Store16(dst, d, Simd.Load16(src, so));
                break;
            case 32 or 64:
                for (; height > 0; height--, so += srcStride, d += dstStride)
                {
                    ReadOnlySpan<byte> s = src.AsSpan(so, width);
                    Span<byte> t = dst.AsSpan(d, width);
                    for (int x = 0; x < width; x += 32) Vector256.Create(s[x..]).CopyTo(t[x..]);
                }
                break;
            default:
                for (; height > 0; height--, so += srcStride, d += dstStride) src.AsSpan(so, width).CopyTo(dst.AsSpan(d, width));
                break;
        }
    }

    public static void Fill(byte[] dst, int d, int stride, int width, int height, byte value)
    {
        for (; height > 0; height--, d += stride) dst.AsSpan(d, width).Fill(value);
    }

    /// <summary>The average of two blocks, rounded up.</summary>
    public static void Average(byte[] a, int ao, int aStride, byte[] b, int bo, int bStride, byte[] to, int at, int stride, int width, int height)
    {
        for (; height > 0; height--, ao += aStride, bo += bStride, at += stride)
        {
            int x = 0;
            for (; x + 16 <= width; x += 16) Simd.Store16(to, at + x, Simd.Average(Simd.Load16(a, ao + x), Simd.Load16(b, bo + x)));
            if (x + 8 <= width)
            {
                Simd.Store8(to, at + x, Simd.Average(Simd.Load8(a, ao + x), Simd.Load8(b, bo + x)));
                x += 8;
            }
            if (x + 4 <= width)
            {
                Simd.Store4(to, at + x, Simd.Average(Simd.Load4(a, ao + x), Simd.Load4(b, bo + x)));
                x += 4;
            }
            for (; x < width; x++) to[at + x] = (byte)(a[ao + x] + b[bo + x] + 1 >> 1);
        }
    }

    /// <summary>Sum of absolute differences. It may stop with any sum from <paramref name="limit"/> on.</summary>
    public static int Sad(byte[] a, int ao, int aStride, byte[] b, int bo, int bStride, int width, int height, int limit)
    {
        int sum = 0;
        if (width == 32)
        {
            for (; height > 0; height -= 4, ao += 4 * aStride, bo += 4 * bStride)
            {
                ReadOnlySpan<byte> s = new(a, ao, 3 * aStride + 32), t = new(b, bo, 3 * bStride + 32);
                Vector256<long> total = Sad32(Vector256.Create(s), Vector256.Create(t)) + Sad32(Vector256.Create(s[aStride..]), Vector256.Create(t[bStride..])) +
                    Sad32(Vector256.Create(s[(2 * aStride)..]), Vector256.Create(t[(2 * bStride)..])) + Sad32(Vector256.Create(s[(3 * aStride)..]), Vector256.Create(t[(3 * bStride)..]));
                sum += Sum(total);
                if (sum >= limit) return sum;
            }
            return sum;
        }
        if (width == 64)
        {
            for (; height > 0; height -= 2, ao += 2 * aStride, bo += 2 * bStride)
            {
                ReadOnlySpan<byte> s = new(a, ao, aStride + 64), t = new(b, bo, bStride + 64);
                if (Avx512BW.IsSupported)
                {
                    Vector512<long> wide = Avx512BW.SumAbsoluteDifferences(Vector512.Create(s), Vector512.Create(t)).AsInt64() +
                        Avx512BW.SumAbsoluteDifferences(Vector512.Create(s[aStride..]), Vector512.Create(t[bStride..])).AsInt64();
                    sum += Sum(wide.GetLower() + wide.GetUpper());
                }
                else
                {
                    sum += Sum(Sad32(Vector256.Create(s), Vector256.Create(t)) + Sad32(Vector256.Create(s[32..]), Vector256.Create(t[32..])) +
                        Sad32(Vector256.Create(s[aStride..]), Vector256.Create(t[bStride..])) + Sad32(Vector256.Create(s[(aStride + 32)..]), Vector256.Create(t[(bStride + 32)..])));
                }
                if (sum >= limit) return sum;
            }
            return sum;
        }
        if (width == 16)
        {
            for (; height > 0; height -= 4)
            {
                Vector128<long> total = Sad16(Simd.Load16(a, ao), Simd.Load16(b, bo)) + Sad16(Simd.Load16(a, ao + aStride), Simd.Load16(b, bo + bStride)) +
                    Sad16(Simd.Load16(a, ao + 2 * aStride), Simd.Load16(b, bo + 2 * bStride)) + Sad16(Simd.Load16(a, ao + 3 * aStride), Simd.Load16(b, bo + 3 * bStride));
                ao += 4 * aStride;
                bo += 4 * bStride;
                sum += (int)Vector128.Sum(total);
                if (sum >= limit) return sum;
            }
            return sum;
        }
        return SadOther(a, ao, aStride, b, bo, bStride, width, height);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Sum(Vector256<long> v)
    {
        Vector128<long> half = v.GetLower() + v.GetUpper();
        return (int)(half.ToScalar() + half.GetElement(1));
    }

    private static int SadOther(byte[] a, int ao, int aStride, byte[] b, int bo, int bStride, int width, int height)
    {
        int sum = 0;
        if (width >= 32)
        {
            int count = width >> 5, rest = width & 31;
            var total = Vector256<long>.Zero;
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<byte> s = a.AsSpan(ao + y * aStride, count * 32), t = b.AsSpan(bo + y * bStride, count * 32);
                for (int x = 0; x < s.Length; x += 32) total += Sad32(Vector256.Create(s.Slice(x, 32)), Vector256.Create(t.Slice(x, 32)));
            }
            sum = (int)Vector256.Sum(total);
            if (rest == 0) return sum;
            (ao, bo, width) = (ao + count * 32, bo + count * 32, rest);
        }
        if (width >= 16)
        {
            var total = Vector128<long>.Zero;
            for (int y = 0, p = ao, q = bo; y < height; y++, p += aStride, q += bStride) total += Sad16(Simd.Load16(a, p), Simd.Load16(b, q));
            sum += (int)Vector128.Sum(total);
            (ao, bo, width) = (ao + 16, bo + 16, width - 16);
        }
        if (width >= 8)
        {
            var total = Vector128<long>.Zero;
            for (int y = 0, p = ao, q = bo; y < height; y++, p += aStride, q += bStride) total += Sad16(Simd.Load8(a, p), Simd.Load8(b, q));
            sum += (int)Vector128.Sum(total);
            (ao, bo, width) = (ao + 8, bo + 8, width - 8);
        }
        if (width >= 4)
        {
            var total = Vector128<long>.Zero;
            for (int y = 0, p = ao, q = bo; y < height; y++, p += aStride, q += bStride) total += Sad16(Simd.Load4(a, p), Simd.Load4(b, q));
            sum += (int)Vector128.Sum(total);
            (ao, bo, width) = (ao + 4, bo + 4, width - 4);
        }
        for (int y = 0; width > 0 && y < height; y++, ao += aStride, bo += bStride)
        {
            for (int x = 0; x < width; x++) sum += Math.Abs(a[ao + x] - b[bo + x]);
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<long> Sad32(Vector256<byte> a, Vector256<byte> b) => Avx2.IsSupported
        ? Avx2.SumAbsoluteDifferences(a, b).AsInt64()
        : Vector256.Create(Sad16(a.GetLower(), b.GetLower()), Sad16(a.GetUpper(), b.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<long> Sad16(Vector128<byte> a, Vector128<byte> b)
    {
        if (Sse2.IsSupported) return Sse2.SumAbsoluteDifferences(a, b).AsInt64();
        Vector128<byte> d = Vector128.Max(a, b) - Vector128.Min(a, b);
        Vector128<ushort> s = Vector128.WidenLower(d) + Vector128.WidenUpper(d);
        Vector128<uint> i = Vector128.WidenLower(s) + Vector128.WidenUpper(s);
        return (Vector128.WidenLower(i) + Vector128.WidenUpper(i)).AsInt64();
    }

    /// <summary>Sum of squared differences of a square block.</summary>
    public static int Ssd(byte[] a, int ao, int aStride, byte[] b, int bo, int bStride, int size)
    {
        if (size >= 16)
        {
            var sum = Vector256<int>.Zero;
            for (int y = 0; y < size; y++)
            {
                ReadOnlySpan<byte> s = a.AsSpan(ao + y * aStride, size), t = b.AsSpan(bo + y * bStride, size);
                for (int x = 0; x < s.Length; x += 16)
                {
                    Vector256<short> d = Simd.Widen16(Vector128.Create(s.Slice(x, 16))) - Simd.Widen16(Vector128.Create(t.Slice(x, 16)));
                    sum += MulAddPairs(d, d);
                }
            }
            return Vector256.Sum(sum);
        }
        var total = Vector128<int>.Zero;
        for (int y = 0; y < size; y++, ao += aStride, bo += bStride)
        {
            Vector128<short> d = size == 8
                ? Simd.Widen8(Simd.Load8(a, ao)) - Simd.Widen8(Simd.Load8(b, bo))
                : Simd.Widen8(Simd.Load4(a, ao)) - Simd.Widen8(Simd.Load4(b, bo));
            total += Simd.MulAddPairs(d, d);
        }
        return Vector128.Sum(total);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> MulAddPairs(Vector256<short> a, Vector256<short> b) => Avx2.IsSupported
        ? Avx2.MultiplyAddAdjacent(a, b)
        : Vector256.Create(Simd.MulAddPairs(a.GetLower(), b.GetLower()), Simd.MulAddPairs(a.GetUpper(), b.GetUpper()));

    /// <summary>Sum of the absolute values of a 4x4 Hadamard transform, halved.</summary>
    public static int Satd4x4(byte[] a, int ao, int aStride, byte[] b, int bo, int bStride)
    {
        Vector128<short> r01 = Diff(a, ao, aStride, b, bo, bStride), r23 = Diff(a, ao + 2 * aStride, aStride, b, bo + 2 * bStride, bStride);
        Vector128<short> s = r01 + r23, d = r01 - r23;
        (r01, r23) = (Low64(s, d), High64(s, d));
        (s, d) = (r01 + r23, r01 - r23); // columns are done: 0, 1 | 2, 3
        Vector128<short> lo = Simd.ZipLow(s, d), hi = Simd.ZipHigh(s, d); // 00 20 01 21 02 22 03 23 | 10 30 ..
        (r01, r23) = (Simd.ZipLow(lo, hi), Simd.ZipHigh(lo, hi)); // column 0, column 1 | column 2, column 3
        (s, d) = (r01 + r23, r01 - r23);
        // |x + y| + |x - y| = 2 max(|x|, |y|), and the 2 cancels the halving.
        Vector128<short> x = Vector128.Abs(Low64(s, d)), y = Vector128.Abs(High64(s, d));
        return Vector128.Sum(Simd.MulAddPairs(Vector128.Max(x, y), Vector128<short>.One));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<short> Diff(byte[] a, int ao, int aStride, byte[] b, int bo, int bStride) =>
            Simd.Widen8(Rows(a, ao, aStride)) - Simd.Widen8(Rows(b, bo, bStride));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<byte> Rows(byte[] a, int o, int stride) => Simd.ZipLow(Simd.Load4(a, o).AsInt32(), Simd.Load4(a, o + stride).AsInt32()).AsByte();
    }

    private static Vector128<short> Low64(Vector128<short> a, Vector128<short> b) => Simd.Low64(a.AsInt32(), b.AsInt32()).AsInt16();
    private static Vector128<short> High64(Vector128<short> a, Vector128<short> b) => Simd.High64(a.AsInt32(), b.AsInt32()).AsInt16();

    /// <summary>Sum of the absolute values of an 8x8 Hadamard transform, divided by 4.</summary>
    public static int Satd8x8(byte[] a, int ao, int aStride, byte[] b, int bo, int bStride)
    {
        Vector128<short> r0 = Row(a, ref ao, aStride, b, ref bo, bStride), r1 = Row(a, ref ao, aStride, b, ref bo, bStride);
        Vector128<short> r2 = Row(a, ref ao, aStride, b, ref bo, bStride), r3 = Row(a, ref ao, aStride, b, ref bo, bStride);
        Vector128<short> r4 = Row(a, ref ao, aStride, b, ref bo, bStride), r5 = Row(a, ref ao, aStride, b, ref bo, bStride);
        Vector128<short> r6 = Row(a, ref ao, aStride, b, ref bo, bStride), r7 = Row(a, ref ao, aStride, b, ref bo, bStride);
        (r0, r4, r1, r5, r2, r6, r3, r7) = (r0 + r4, r0 - r4, r1 + r5, r1 - r5, r2 + r6, r2 - r6, r3 + r7, r3 - r7);
        (r0, r2, r1, r3, r4, r6, r5, r7) = (r0 + r2, r0 - r2, r1 + r3, r1 - r3, r4 + r6, r4 - r6, r5 + r7, r5 - r7);
        (r0, r1, r2, r3, r4, r5, r6, r7) = (r0 + r1, r0 - r1, r2 + r3, r2 - r3, r4 + r5, r4 - r5, r6 + r7, r6 - r7);
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        (r0, r4, r1, r5, r2, r6, r3, r7) = (r0 + r4, r0 - r4, r1 + r5, r1 - r5, r2 + r6, r2 - r6, r3 + r7, r3 - r7);
        (r0, r2, r1, r3, r4, r6, r5, r7) = (r0 + r2, r0 - r2, r1 + r3, r1 - r3, r4 + r6, r4 - r6, r5 + r7, r5 - r7);
        Vector128<short> sum = Vector128.Max(Vector128.Abs(r0), Vector128.Abs(r1)) + Vector128.Max(Vector128.Abs(r2), Vector128.Abs(r3)) +
            Vector128.Max(Vector128.Abs(r4), Vector128.Abs(r5)) + Vector128.Max(Vector128.Abs(r6), Vector128.Abs(r7)); // at most 4 * 255 * 32
        return Vector128.Sum(Simd.MulAddPairs(sum, Vector128<short>.One)) + 1 >> 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<short> Row(byte[] a, ref int ao, int aStride, byte[] b, ref int bo, int bStride)
        {
            Vector128<short> d = Simd.Widen8(Simd.Load8(a, ao)) - Simd.Widen8(Simd.Load8(b, bo));
            ao += aStride;
            bo += bStride;
            return d;
        }
    }

    /// <summary>The sum of two horizontally adjacent <see cref="Satd8x8"/>, one per 128 bit lane.</summary>
    private static int Satd16x8(byte[] a, int ao, int aStride, byte[] b, int bo, int bStride)
    {
        if (!Avx2.IsSupported) return Satd8x8(a, ao, aStride, b, bo, bStride) + Satd8x8(a, ao + 8, aStride, b, bo + 8, bStride);
        Vector256<short> r0 = Row(a, ref ao, aStride, b, ref bo, bStride), r1 = Row(a, ref ao, aStride, b, ref bo, bStride);
        Vector256<short> r2 = Row(a, ref ao, aStride, b, ref bo, bStride), r3 = Row(a, ref ao, aStride, b, ref bo, bStride);
        Vector256<short> r4 = Row(a, ref ao, aStride, b, ref bo, bStride), r5 = Row(a, ref ao, aStride, b, ref bo, bStride);
        Vector256<short> r6 = Row(a, ref ao, aStride, b, ref bo, bStride), r7 = Row(a, ref ao, aStride, b, ref bo, bStride);
        (r0, r4, r1, r5, r2, r6, r3, r7) = (r0 + r4, r0 - r4, r1 + r5, r1 - r5, r2 + r6, r2 - r6, r3 + r7, r3 - r7);
        (r0, r2, r1, r3, r4, r6, r5, r7) = (r0 + r2, r0 - r2, r1 + r3, r1 - r3, r4 + r6, r4 - r6, r5 + r7, r5 - r7);
        (r0, r1, r2, r3, r4, r5, r6, r7) = (r0 + r1, r0 - r1, r2 + r3, r2 - r3, r4 + r5, r4 - r5, r6 + r7, r6 - r7);

        Vector256<short> a0 = Avx2.UnpackLow(r0, r1), a1 = Avx2.UnpackHigh(r0, r1), a2 = Avx2.UnpackLow(r2, r3), a3 = Avx2.UnpackHigh(r2, r3);
        Vector256<short> a4 = Avx2.UnpackLow(r4, r5), a5 = Avx2.UnpackHigh(r4, r5), a6 = Avx2.UnpackLow(r6, r7), a7 = Avx2.UnpackHigh(r6, r7);
        Vector256<int> b0 = Avx2.UnpackLow(a0.AsInt32(), a2.AsInt32()), b1 = Avx2.UnpackHigh(a0.AsInt32(), a2.AsInt32());
        Vector256<int> b2 = Avx2.UnpackLow(a1.AsInt32(), a3.AsInt32()), b3 = Avx2.UnpackHigh(a1.AsInt32(), a3.AsInt32());
        Vector256<int> b4 = Avx2.UnpackLow(a4.AsInt32(), a6.AsInt32()), b5 = Avx2.UnpackHigh(a4.AsInt32(), a6.AsInt32());
        Vector256<int> b6 = Avx2.UnpackLow(a5.AsInt32(), a7.AsInt32()), b7 = Avx2.UnpackHigh(a5.AsInt32(), a7.AsInt32());
        r0 = Avx2.UnpackLow(b0.AsInt64(), b4.AsInt64()).AsInt16();
        r1 = Avx2.UnpackHigh(b0.AsInt64(), b4.AsInt64()).AsInt16();
        r2 = Avx2.UnpackLow(b1.AsInt64(), b5.AsInt64()).AsInt16();
        r3 = Avx2.UnpackHigh(b1.AsInt64(), b5.AsInt64()).AsInt16();
        r4 = Avx2.UnpackLow(b2.AsInt64(), b6.AsInt64()).AsInt16();
        r5 = Avx2.UnpackHigh(b2.AsInt64(), b6.AsInt64()).AsInt16();
        r6 = Avx2.UnpackLow(b3.AsInt64(), b7.AsInt64()).AsInt16();
        r7 = Avx2.UnpackHigh(b3.AsInt64(), b7.AsInt64()).AsInt16();

        (r0, r4, r1, r5, r2, r6, r3, r7) = (r0 + r4, r0 - r4, r1 + r5, r1 - r5, r2 + r6, r2 - r6, r3 + r7, r3 - r7);
        (r0, r2, r1, r3, r4, r6, r5, r7) = (r0 + r2, r0 - r2, r1 + r3, r1 - r3, r4 + r6, r4 - r6, r5 + r7, r5 - r7);
        Vector256<short> sum = Vector256.Max(Vector256.Abs(r0), Vector256.Abs(r1)) + Vector256.Max(Vector256.Abs(r2), Vector256.Abs(r3)) +
            Vector256.Max(Vector256.Abs(r4), Vector256.Abs(r5)) + Vector256.Max(Vector256.Abs(r6), Vector256.Abs(r7));
        Vector256<int> pairs = MulAddPairs(sum, Vector256<short>.One);
        return (Vector128.Sum(pairs.GetLower()) + 1 >> 1) + (Vector128.Sum(pairs.GetUpper()) + 1 >> 1);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Row(byte[] a, ref int ao, int aStride, byte[] b, ref int bo, int bStride)
        {
            Vector256<short> d = Simd.Widen16(Simd.Load16(a, ao)) - Simd.Widen16(Simd.Load16(b, bo));
            ao += aStride;
            bo += bStride;
            return d;
        }
    }

    /// <summary>Sum of the transform costs of the 8x8 blocks; the size must be a multiple of 8.</summary>
    private static int Satd8(byte[] a, int ao, int aStride, byte[] b, int bo, int bStride, int width, int height)
    {
        int sum = 0;
        for (int y = 0; y < height; y += 8, ao += 8 * aStride, bo += 8 * bStride)
        {
            int x = 0;
            for (; x + 16 <= width; x += 16) sum += Satd16x8(a, ao + x, aStride, b, bo + x, bStride);
            if (x < width) sum += Satd8x8(a, ao + x, aStride, b, bo + x, bStride);
        }
        return sum;
    }

    /// <summary>kvz_satd_any_size: for a size that is not a multiple of 8, the first column or row is made of 4x4 blocks.</summary>
    public static int Satd(byte[] a, int ao, int aStride, byte[] b, int bo, int bStride, int width, int height)
    {
        int sum = 0;
        if ((width & 7) != 0)
        {
            for (int y = 0; y < height; y += 4) sum += Satd4x4(a, ao + y * aStride, aStride, b, bo + y * bStride, bStride);
            (ao, bo, width) = (ao + 4, bo + 4, width - 4);
        }
        if ((height & 7) != 0)
        {
            for (int x = 0; x < width; x += 4) sum += Satd4x4(a, ao + x, aStride, b, bo + x, bStride);
            (ao, bo, height) = (ao + 4 * aStride, bo + 4 * bStride, height - 4);
        }
        return sum + Satd8(a, ao, aStride, b, bo, bStride, width, height);
    }

    /// <summary>
    /// One prediction of kvz_satd_any_size_quad. It differs from <see cref="Satd"/>: with a height that is not a multiple of 8, the 8x8 blocks
    /// start at the first row instead of the fifth.
    /// </summary>
    public static int SatdOfQuad(byte[] pred, int p, int predStride, byte[] orig, int o, int origStride, int width, int height)
    {
        int sum = 0;
        if ((width & 7) != 0)
        {
            for (int y = 0; y < height; y += 4) sum += Satd4x4(orig, o + y * origStride, origStride, pred, p + y * predStride, predStride);
            (o, p, width) = (o + 4, p + 4, width - 4);
        }
        if ((height & 7) != 0)
        {
            for (int x = 0; x < width; x += 4) sum += Satd4x4(orig, o + x, origStride, pred, p + x, predStride);
            height -= 4;
        }
        return sum + Satd8(orig, o, origStride, pred, p, predStride, width, height);
    }

    /// <summary>Transform cost of a square block (satd_NxN).</summary>
    public static int SatdSquare(byte[] a, int ao, int aStride, byte[] b, int bo, int bStride, int size) =>
        size == 4 ? Satd4x4(a, ao, aStride, b, bo, bStride) : Satd8(a, ao, aStride, b, bo, bStride, size, size);

    /// <summary>pixel_var: the variance of contiguous samples.</summary>
    public static double Variance(ReadOnlySpan<byte> samples)
    {
        double sum = 0, variance = 0;
        foreach (byte s in samples) sum += s;
        double mean = sum / samples.Length;
        foreach (byte s in samples)
        {
            double d = s - mean;
            variance += d * d;
        }
        return variance / samples.Length;
    }

    /// <summary>The sum of squared differences of a row of any length.</summary>
    public static int Ssd(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int sum = 0;
        for (; a.Length >= 16 && b.Length >= 16; a = a[16..], b = b[16..])
        {
            Vector256<short> d = Vector256.WidenLower(Vector128.Create(a).ToVector256()).AsInt16() - Vector256.WidenLower(Vector128.Create(b).ToVector256()).AsInt16();
            sum += Vector256.Sum(MulAddPairs(d, d));
        }
        for (int i = 0; i < a.Length && i < b.Length; i++) sum += (a[i] - b[i]) * (a[i] - b[i]);
        return sum;
    }

    /// <summary>Average of two predictions with 14 bits of precision (bipred_average).</summary>
    public static void Average(short[] a, short[] b, int stride, byte[] dst, int d, int dstStride, int width, int height)
    {
        var round = Vector256.Create((short)64);
        for (int y = 0, s = 0; y < height; y++, s += stride, d += dstStride)
        {
            int x = 0;
            for (; x + 16 <= width; x += 16)
            {
                Vector256<short> sum = AddSaturate(AddSaturate(Vector256.Create(a.AsSpan(s + x, 16)), Vector256.Create(b.AsSpan(s + x, 16))), round);
                Simd.Store16(dst, d + x, Simd.PackUs(sum >> 7));
            }
            for (; x + 8 <= width; x += 8)
            {
                Vector128<short> sum = Vector128.AddSaturate(Vector128.AddSaturate(Vector128.Create(a.AsSpan(s + x, 8)), Vector128.Create(b.AsSpan(s + x, 8))), round.GetLower()) >> 7;
                Simd.Store8(dst, d + x, Simd.PackUs(sum, sum));
            }
            for (; x < width; x++) dst[d + x] = (byte)Math.Clamp(a[s + x] + b[s + x] + 64 >> 7, 0, 255);
        }
    }

    private static Vector256<short> AddSaturate(Vector256<short> a, Vector256<short> b) => Vector256.AddSaturate(a, b);
}
