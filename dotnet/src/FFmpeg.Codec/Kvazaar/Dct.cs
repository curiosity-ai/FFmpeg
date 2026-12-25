// Port of kvazaar src/strategies/generic/dct-generic.c (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC, project
// contributors). See licences/kvazaar.txt.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;
using FFmpeg.Codec.Hevc;

namespace FFmpeg.Codec.Kvazaar;

/// <summary>
/// The forward transforms of HEVC in place. The results are those of the partial butterflies of C, which round only at the end of a pass,
/// so the sums may be computed in any order.
/// </summary>
internal static class Dct
{
    /// <summary>With inputs below this, two levels of butterflies fit into 16 bits.</summary>
    private const int ButterflyLimit = 8191;

    /// <summary>Pairs of matrix elements per log2 size: rows of the matrix, each with its first size elements.</summary>
    private static readonly int[][] s_pairs = [[], [], Pairs(2), Pairs(3), Pairs(4), Pairs(5)];
    private static readonly int[] s_dst4 = [Pair(29, 55), Pair(74, 84), Pair(74, 74), Pair(0, -74), Pair(84, -29), Pair(-74, 55), Pair(55, -84), Pair(74, -29)];

    private static int Pair(int a, int b) => a & 0xffff | b << 16;

    private static int[] Pairs(int log2)
    {
        int size = 1 << log2, step = 32 >> log2;
        var pairs = new int[size * size / 2];
        for (int k = 0; k < size; k++)
        {
            for (int j = 0; j < size; j += 2) pairs[(k * size + j) / 2] = Pair(HevcTables.Transform[k * step * 32 + j], HevcTables.Transform[k * step * 32 + j + 1]);
        }
        return pairs;
    }

    public static void Forward(short[] block, short[] temp, int log2, bool dst)
    {
        if (log2 == 2)
        {
            Forward4(block, dst ? s_dst4 : s_pairs[2]);
            return;
        }
        int size = 1 << log2, count = size * size;
        Transpose(block, temp, size);
        for (int x = 0; x < size; x += 8) Pass(temp, block, x, log2, log2 - 1);
        Transpose(block, temp, size);
        bool small = InRange(temp.AsSpan(0, count));
        for (int x = 0; x < size; x += 8)
        {
            if (small) Pass(temp, block, x, log2, log2 + 6);
            else PassWide(temp, block, x, log2, log2 + 6);
        }
    }

    private static bool InRange(ReadOnlySpan<short> values)
    {
        var limit = Vector256.Create((short)ButterflyLimit);
        for (; values.Length >= 16; values = values[16..])
        {
            Vector256<short> v = Vector256.Create(values);
            if (Vector256.GreaterThanAny(v, limit) || Vector256.LessThanAny(v, -limit)) return false;
        }
        return true;
    }

    private static void Transpose(short[] src, short[] dst, int size)
    {
        for (int y = 0; y < size; y += 8)
        {
            for (int x = 0; x < size; x += 8)
            {
                Vector128<short> r0 = Row(src, y * size + x), r1 = Row(src, (y + 1) * size + x), r2 = Row(src, (y + 2) * size + x), r3 = Row(src, (y + 3) * size + x);
                Vector128<short> r4 = Row(src, (y + 4) * size + x), r5 = Row(src, (y + 5) * size + x), r6 = Row(src, (y + 6) * size + x), r7 = Row(src, (y + 7) * size + x);
                Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
                Span<short> d = dst.AsSpan(x * size + y, 7 * size + 8);
                r0.CopyTo(d);
                r1.CopyTo(d[size..]);
                r2.CopyTo(d[(2 * size)..]);
                r3.CopyTo(d[(3 * size)..]);
                r4.CopyTo(d[(4 * size)..]);
                r5.CopyTo(d[(5 * size)..]);
                r6.CopyTo(d[(6 * size)..]);
                r7.CopyTo(d[(7 * size)..]);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Row(short[] a, int i) => Vector128.Create(new ReadOnlySpan<short>(a, i, 8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Zip(Vector128<short> a, Vector128<short> b) => Vector256.Create(Simd.ZipLow(a, b), Simd.ZipHigh(a, b));

    /// <summary>Transforms eight columns; every output needs a quarter of the size in multiplications of pairs, half of them even fewer.</summary>
    private static void Pass(short[] src, short[] dst, int x, int log2, int shift)
    {
        int size = 1 << log2, half = size / 2, quarter = size / 4;
        Span<Vector256<short>> odd = stackalloc Vector256<short>[8], evenOdd = stackalloc Vector256<short>[4], evenEven = stackalloc Vector256<short>[4];
        Span<Vector128<short>> even = stackalloc Vector128<short>[16];
        for (int j = 0; j < half; j += 2)
        {
            Vector128<short> a = Row(src, j * size + x), b = Row(src, (size - 1 - j) * size + x);
            Vector128<short> c = Row(src, (j + 1) * size + x), d = Row(src, (size - 2 - j) * size + x);
            odd[j / 2] = Zip(a - b, c - d);
            even[j] = a + b;
            even[j + 1] = c + d;
        }
        for (int j = 0; j < quarter; j += 2)
        {
            Vector128<short> a = even[j], b = even[half - 1 - j], c = even[j + 1], d = even[half - 2 - j];
            evenOdd[j / 2] = Zip(a - b, c - d);
            evenEven[j / 2] = Zip(a + b, c + d);
        }
        ReadOnlySpan<int> pairs = s_pairs[log2];
        var round = Vector256.Create(1 << shift - 1);
        for (int k = 0; k < size; k++)
        {
            ReadOnlySpan<Vector256<short>> input = (k & 1) != 0 ? odd[..quarter] : (k & 2) != 0 ? evenOdd[..(quarter / 2)] : evenEven[..(quarter / 2)];
            Store(dst, k * size + x, Sum(input, pairs.Slice(k * half, input.Length), round), shift);
        }
    }

    /// <summary>The same without butterflies, for large inputs.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PassWide(short[] src, short[] dst, int x, int log2, int shift)
    {
        int size = 1 << log2, half = size / 2;
        Span<Vector256<short>> input = stackalloc Vector256<short>[16];
        input = input[..half];
        for (int j = 0; j < half; j++) input[j] = Zip(Row(src, 2 * j * size + x), Row(src, (2 * j + 1) * size + x));
        ReadOnlySpan<int> pairs = s_pairs[log2];
        var round = Vector256.Create(1 << shift - 1);
        for (int k = 0; k < size; k++) Store(dst, k * size + x, Sum(input, pairs.Slice(k * half, half), round), shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Sum(ReadOnlySpan<Vector256<short>> input, ReadOnlySpan<int> pairs, Vector256<int> sum)
    {
        for (int i = 0; i < input.Length && i < pairs.Length; i++) sum += Pixels.MulAddPairs(input[i], Vector256.Create(pairs[i]).AsInt16());
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(short[] dst, int i, Vector256<int> v, int shift)
    {
        v = Avx2.IsSupported ? Avx2.ShiftRightArithmetic(v, Vector128.CreateScalar(shift)) : v >> shift;
        Simd.PackSs(v.GetLower(), v.GetUpper()).CopyTo(new Span<short>(dst, i, 8));
    }

    private static void Forward4(short[] block, int[] matrix)
    {
        Vector128<short> a = Row(block, 0), b = Row(block, 8);
        Pass4(ref a, ref b, matrix, 1);
        Pass4(ref a, ref b, matrix, 8);
        a.CopyTo(block);
        b.CopyTo(block.AsSpan(8));
    }

    /// <summary>Transforms the rows of a 4x4 block and stores the results as columns.</summary>
    private static void Pass4(ref Vector128<short> r01, ref Vector128<short> r23, int[] matrix, int shift)
    {
        // Pairs (0, 1) of all rows, then pairs (2, 3).
        Vector128<int> lo = Simd.ZipLow(r01.AsInt32(), r23.AsInt32()), hi = Simd.ZipHigh(r01.AsInt32(), r23.AsInt32()); // 0a 2a 0b 2b | 1a 3a 1b 3b
        Vector128<short> first = Simd.ZipLow(lo, hi).AsInt16(), second = Simd.ZipHigh(lo, hi).AsInt16();
        var round = Vector128.Create(1 << shift - 1);
        r01 = Simd.PackSs(Output(0, matrix), Output(1, matrix));
        r23 = Simd.PackSs(Output(2, matrix), Output(3, matrix));

        Vector128<int> Output(int k, int[] matrix) =>
            Simd.MulAddPairs(first, Vector128.Create(matrix[2 * k]).AsInt16()) + Simd.MulAddPairs(second, Vector128.Create(matrix[2 * k + 1]).AsInt16()) + round >> shift;
    }
}
