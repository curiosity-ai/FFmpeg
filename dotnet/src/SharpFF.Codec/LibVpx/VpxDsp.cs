// Port of libvpx vpx_dsp/{sad,variance,subtract,avg}.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.LibVpx;

/// <summary>Comparisons of blocks of 8 bit samples, for both encoders. Widths are 4, 8, 16, 32 or 64.</summary>
internal static partial class VpxDsp
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> Load32(byte[] a, int i) => Vector256.Create(new ReadOnlySpan<byte>(a, i, 32));

    /// <summary>Two rows of 16 samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> Rows16(byte[] a, int i, int stride) => Vector256.Create(Simd.Load16(a, i), Simd.Load16(a, i + stride));

    /// <summary>Two rows of 8 samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Rows8(byte[] a, int i, int stride) =>
        Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(a, i, 8)), BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(a, i + stride, 8))).AsByte();

    /// <summary>Four rows of 4 samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Rows4(byte[] a, int i, int stride) => Vector128.Create(
        BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(a, i, 4)), BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(a, i + stride, 4)),
        BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(a, i + 2 * stride, 4)), BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(a, i + 3 * stride, 4))).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Sad(Vector128<byte> a, Vector128<byte> b)
    {
        if (Sse2.IsSupported) return Sse2.SumAbsoluteDifferences(a, b).AsInt32();
        var d = Vector128.Max(a, b) - Vector128.Min(a, b);
        // one sum for each half, as the instruction gives them
        var s = (d.AsUInt16() & Vector128.Create((ushort)255)) + (d.AsUInt16() >> 8);
        var t = (s.AsUInt32() & Vector128.Create(65535u)) + (s.AsUInt32() >> 16);
        return ((t.AsUInt64() & Vector128.Create((ulong)uint.MaxValue)) + (t.AsUInt64() >> 32)).AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Sad(Vector256<byte> a, Vector256<byte> b) =>
        Avx2.IsSupported ? Avx2.SumAbsoluteDifferences(a, b).AsInt32() : Vector256.Create(Sad(a.GetLower(), b.GetLower()), Sad(a.GetUpper(), b.GetUpper()));

    private static bool Wide => Vector512.IsHardwareAccelerated && Avx512BW.IsSupported;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> Load64(byte[] a, int i) => Vector512.Create(new ReadOnlySpan<byte>(a, i, 64));

    public static int Sad(byte[] a, int ao, int asx, byte[] b, int bo, int bs, int w, int h)
    {
        switch (w)
        {
            case 64:
            {
                if (Wide)
                {
                    var z = Vector512<int>.Zero;
                    for (int y = 0; y < h; y++, ao += asx, bo += bs) z += Avx512BW.SumAbsoluteDifferences(Load64(a, ao), Load64(b, bo)).AsInt32();
                    return Vector512.Sum(z);
                }
                var s = Vector256<int>.Zero;
                for (int y = 0; y < h; y++, ao += asx, bo += bs) s += Sad(Load32(a, ao), Load32(b, bo)) + Sad(Load32(a, ao + 32), Load32(b, bo + 32));
                return Vector256.Sum(s);
            }
            case 32:
            {
                var s = Vector256<int>.Zero;
                for (int y = 0; y < h; y++, ao += asx, bo += bs) s += Sad(Load32(a, ao), Load32(b, bo));
                return Vector256.Sum(s);
            }
            case 16:
            {
                var s = Vector256<int>.Zero;
                for (int y = 0; y < h; y += 2, ao += 2 * asx, bo += 2 * bs) s += Sad(Rows16(a, ao, asx), Rows16(b, bo, bs));
                return Vector256.Sum(s);
            }
            case 8:
            {
                var s = Vector128<int>.Zero;
                for (int y = 0; y < h; y += 2, ao += 2 * asx, bo += 2 * bs) s += Sad(Rows8(a, ao, asx), Rows8(b, bo, bs));
                return Vector128.Sum(s);
            }
            default:
            {
                if (h < 4)
                {
                    int t = 0;
                    for (int y = 0; y < h; y++, ao += asx, bo += bs)
                        for (int x = 0; x < w; x++) t += Math.Abs(a[ao + x] - b[bo + x]);
                    return t;
                }
                var s = Vector128<int>.Zero;
                for (int y = 0; y < h; y += 4, ao += 4 * asx, bo += 4 * bs) s += Sad(Rows4(a, ao, asx), Rows4(b, bo, bs));
                return Vector128.Sum(s);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> Madd(Vector256<short> a, Vector256<short> b)
    {
        if (Avx2.IsSupported) return Avx2.MultiplyAddAdjacent(a, b);
        return Vector256.Create(Simd.MulAddPairs(a.GetLower(), b.GetLower()), Simd.MulAddPairs(a.GetUpper(), b.GetUpper()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Accumulate(Vector128<byte> a, Vector128<byte> b, ref Vector256<int> sse, ref Vector256<short> sum)
    {
        var d = Simd.Widen16(a) - Simd.Widen16(b);
        sum += d;
        sse += Madd(d, d);
    }

    /// <summary>variance: sum of the differences and of their squares.</summary>
    public static void Variance(byte[] a, int ao, int asx, byte[] b, int bo, int bs, int w, int h, out uint sse, out int sum)
    {
        if (w >= 32 && Wide) VarianceOf32(a, ao, asx, b, bo, bs, w, h, out sse, out sum);
        else if (w >= 16) VarianceOf16(a, ao, asx, b, bo, bs, w, h, out sse, out sum);
        else if (w == 8) VarianceOf8(a, ao, asx, b, bo, bs, h, out sse, out sum);
        else VarianceOf4(a, ao, asx, b, bo, bs, h, out sse, out sum);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VarianceOf32(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, int bo, int bs, int w, int h, out uint sse, out int sum)
    {
        Vector512<int> z2 = default, z1 = default;
        for (int x = 0; x < w; x += 32)
        {
            // at most 64 differences of 9 bits for each element
            Vector512<short> acc = default;
            for (int y = 0, i = ao + x, j = bo + x; y < h; y++, i += asx, j += bs)
            {
                var d = Avx512BW.ConvertToVector512Int16(Load32(a, i)) - Avx512BW.ConvertToVector512Int16(Load32(b, j));
                acc += d;
                z2 += Avx512BW.MultiplyAddAdjacent(d, d);
            }
            z1 += Avx512BW.MultiplyAddAdjacent(acc, Vector512<short>.One);
        }
        (sse, sum) = ((uint)Vector512.Sum(z2), Vector512.Sum(z1));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VarianceOf16(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, int bo, int bs, int w, int h, out uint sse, out int sum)
    {
        Vector256<int> s2 = default, s1 = default;
        for (int x = 0; x < w; x += 16)
        {
            Vector256<short> run = default;
            for (int y = 0, i = ao + x, j = bo + x; y < h; y++, i += asx, j += bs) Accumulate(Load16(a, i), Load16(b, j), ref s2, ref run);
            s1 += Madd(run, Vector256<short>.One);
        }
        (sse, sum) = ((uint)Vector256.Sum(s2), Vector256.Sum(s1));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VarianceOf8(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, int bo, int bs, int h, out uint sse, out int sum)
    {
        Vector256<int> s2 = default;
        Vector256<short> run = default;
        for (; h > 0; h -= 2, ao += 2 * asx, bo += 2 * bs) Accumulate(Rows8(a, ao, asx), Rows8(b, bo, bs), ref s2, ref run);
        (sse, sum) = ((uint)Vector256.Sum(s2), Vector256.Sum(Madd(run, Vector256<short>.One)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VarianceOf4(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, int bo, int bs, int h, out uint sse, out int sum)
    {
        Vector256<int> s2 = default;
        Vector256<short> run = default;
        for (; h > 0; h -= 4, ao += 4 * asx, bo += 4 * bs) Accumulate(Rows4(a, ao, asx), Rows4(b, bo, bs), ref s2, ref run);
        (sse, sum) = ((uint)Vector256.Sum(s2), Vector256.Sum(Madd(run, Vector256<short>.One)));
    }

    public static uint Variance(byte[] a, int ao, int asx, byte[] b, int bo, int bs, int w, int h, out uint sse)
    {
        Variance(a, ao, asx, b, bo, bs, w, h, out sse, out int sum);
        return sse - (uint)((long)sum * sum >> BitOperations.Log2((uint)(w * h)));
    }

    /// <summary>One pass of the bilinear filter: (a * (8 - f) + b * f + 4) >> 3, where b is <paramref name="step"/> samples behind a.</summary>
    public static void Bilinear(byte[] src, int s, int ss, int step, byte[] dst, int d, int ds, int w, int h, int f)
    {
        if (f == 4)
        {
            for (int y = 0; y < h; y++, s += ss, d += ds)
            {
                if (w >= 32) for (int x = 0; x < w; x += 32) Avg(Load32(src, s + x), Load32(src, s + x + step)).CopyTo(new Span<byte>(dst, d + x, 32));
                else if (w == 16) Simd.Store16(dst, d, Simd.Average(Simd.Load16(src, s), Simd.Load16(src, s + step)));
                else if (w == 8) Simd.Store8(dst, d, Simd.Average(Simd.Load8(src, s), Simd.Load8(src, s + step)));
                else Simd.Store4(dst, d, Simd.Average(Simd.Load4(src, s), Simd.Load4(src, s + step)));
            }
            return;
        }
        if (w >= 32 && Avx2.IsSupported)
        {
            var k = Vector256.Create((short)(8 - f | f << 8)).AsSByte();
            var r = Vector256.Create((short)4);
            for (int y = 0; y < h; y++, s += ss, d += ds)
                for (int x = 0; x < w; x += 32)
                {
                    Vector256<byte> a = Load32(src, s + x), b = Load32(src, s + x + step);
                    var lo = (Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), k) + r) >> 3;
                    var hi = (Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), k) + r) >> 3;
                    Avx2.PackUnsignedSaturate(lo, hi).CopyTo(new Span<byte>(dst, d + x, 32));
                }
            return;
        }
        Vector256<short> f0 = Vector256.Create((short)(8 - f)), f1 = Vector256.Create((short)f), half = Vector256.Create((short)4);
        for (int y = 0; y < h; y++, s += ss, d += ds)
        {
            if (w >= 16)
                for (int x = 0; x < w; x += 16)
                    Simd.Store16(dst, d + x, Simd.PackUs((Simd.Widen16(Simd.Load16(src, s + x)) * f0 + Simd.Widen16(Simd.Load16(src, s + x + step)) * f1 + half) >> 3));
            else
            {
                var v = (Simd.Widen8(Simd.Load8(src, s)) * f0.GetLower() + Simd.Widen8(Simd.Load8(src, s + step)) * f1.GetLower() + half.GetLower()) >> 3;
                if (w == 8) Simd.Store8(dst, d, Simd.PackUs(v, v)); else Simd.Store4(dst, d, Simd.PackUs(v, v));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Avg(Vector256<byte> a, Vector256<byte> b) =>
        Avx2.IsSupported ? Avx2.Average(a, b) : Vector256.Create(Simd.Average(a.GetLower(), b.GetLower()), Simd.Average(a.GetUpper(), b.GetUpper()));

    /// <summary>vpx_comp_avg_pred: the average with another prediction, stored without gaps.</summary>
    public static void Average(byte[] dst, byte[] pred, int w, int h, byte[] src, int s, int ss)
    {
        for (int y = 0, d = 0; y < h; y++, d += w, s += ss)
        {
            if (w >= 32) for (int x = 0; x < w; x += 32) Avg(Load32(pred, d + x), Load32(src, s + x)).CopyTo(new Span<byte>(dst, d + x, 32));
            else if (w == 16) Simd.Store16(dst, d, Simd.Average(Simd.Load16(pred, d), Simd.Load16(src, s)));
            else if (w == 8) Simd.Store8(dst, d, Simd.Average(Simd.Load8(pred, d), Simd.Load8(src, s)));
            else Simd.Store4(dst, d, Simd.Average(Simd.Load4(pred, d), Simd.Load4(src, s)));
        }
    }

    /// <summary>vpx_subtract_block.</summary>
    public static void Subtract(int h, int w, Span<short> diff, int stride, byte[] a, int ao, int asx, byte[] b, int bo, int bs)
    {
        if (w == 4) Subtract4(h, diff, stride, a, ao, asx, b, bo, bs);
        else if (w == 8) Subtract8(h, diff, stride, a, ao, asx, b, bo, bs);
        else if (w == 16 || !Wide) Subtract16(h, w, diff, stride, a, ao, asx, b, bo, bs);
        else Subtract32(h, w, diff, stride, a, ao, asx, b, bo, bs);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Subtract4(int h, Span<short> diff, int stride, ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, int bo, int bs)
    {
        for (int d = 0; h > 0; h -= 4, d += 4 * stride, ao += 4 * asx, bo += 4 * bs)
        {
            var v = Simd.Widen16(Rows4(a, ao, asx)) - Simd.Widen16(Rows4(b, bo, bs));
            Vector128<ulong> l = v.GetLower().AsUInt64(), u = v.GetUpper().AsUInt64();
            Store4(diff.Slice(d, 4), l.ToScalar());
            Store4(diff.Slice(d + stride, 4), l.GetElement(1));
            Store4(diff.Slice(d + 2 * stride, 4), u.ToScalar());
            Store4(diff.Slice(d + 3 * stride, 4), u.GetElement(1));
        }

        static void Store4(Span<short> d, ulong v) => Vector64.CreateScalar(v).AsInt16().CopyTo(d);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Subtract8(int h, Span<short> diff, int stride, ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, int bo, int bs)
    {
        for (int d = 0; h > 0; h--, d += stride, ao += asx, bo += bs) (Simd.Widen8(Row8(a, ao)) - Simd.Widen8(Row8(b, bo))).CopyTo(diff.Slice(d, 8));

        static Vector128<byte> Row8(ReadOnlySpan<byte> s, int i) => Vector128.CreateScalar(Load8(s, i)).AsByte();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Subtract16(int h, int w, Span<short> diff, int stride, ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, int bo, int bs)
    {
        for (; h > 0; h--, ao += asx, bo += bs)
        {
            for (int x = 0; x < w; x += 16) (Simd.Widen16(Load16(a, ao + x)) - Simd.Widen16(Load16(b, bo + x))).CopyTo(diff.Slice(x, 16));
            if (h > 1) diff = diff[stride..];
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Subtract32(int h, int w, Span<short> diff, int stride, ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, int bo, int bs)
    {
        for (; h > 0; h--, ao += asx, bo += bs)
        {
            for (int x = 0; x < w; x += 32) (Avx512BW.ConvertToVector512Int16(Load32(a, ao + x)) - Avx512BW.ConvertToVector512Int16(Load32(b, bo + x))).CopyTo(diff.Slice(x, 32));
            if (h > 1) diff = diff[stride..];
        }
    }

    /// <summary>vpx_minmax_8x8: the smallest and the largest difference.</summary>
    public static void MinMax8x8(ReadOnlySpan<byte> a, int ao, int asx, ReadOnlySpan<byte> b, int bo, int bs, out int min, out int max)
    {
        Vector128<byte> lo = Vector128<byte>.AllBitsSet, hi = default;
        for (int y = 0; y < 8; y += 2, ao += 2 * asx, bo += 2 * bs)
        {
            Vector128<byte> s = Rows8(a, ao, asx), r = Rows8(b, bo, bs), d = Vector128.Max(s, r) - Vector128.Min(s, r);
            lo = Vector128.Min(lo, d);
            hi = Vector128.Max(hi, d);
        }
        // the largest is 255 minus the smallest of the complements
        (min, max) = (Smallest(lo), 255 - Smallest(~hi));

        static int Smallest(Vector128<byte> v)
        {
            v = Vector128.Min(v, (v.AsUInt64() >> 32).AsByte());
            v = Vector128.Min(v, Vector128.Shuffle(v.AsInt64(), Vector128.Create(1L, 0)).AsByte());
            v = Vector128.Min(v, (v.AsUInt32() >> 16).AsByte());
            return Vector128.Min(v, (v.AsUInt16() >> 8).AsByte()).ToScalar();
        }
    }

    /// <summary>Sum of 8x8 samples.</summary>
    public static int Sum8x8(byte[] a, int i, int stride)
    {
        Vector128<int> s = default;
        for (int y = 0; y < 8; y += 2, i += 2 * stride) s += Sad(Rows8(a, i, stride), Vector128<byte>.Zero);
        return Vector128.Sum(s);
    }

    /// <summary>vp9_block_error: squared differences of coefficients and squares of the original ones.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long BlockError(ReadOnlySpan<int> a, ReadOnlySpan<int> b, out long ssz)
    {
        b = b[..a.Length];
        if (Avx2.IsSupported)
        {
            Vector256<long> e = default, z = default;
            for (int i = 0; i < a.Length; i += 8)
            {
                Vector256<int> x = Vector256.Create(a.Slice(i, 8)), d = x - Vector256.Create(b.Slice(i, 8));
                Vector256<int> dh = (d.AsUInt64() >> 32).AsInt32(), xh = (x.AsUInt64() >> 32).AsInt32();
                e += Avx2.Multiply(d, d) + Avx2.Multiply(dh, dh);
                z += Avx2.Multiply(x, x) + Avx2.Multiply(xh, xh);
            }
            ssz = Vector256.Sum(z);
            return Vector256.Sum(e);
        }
        long error = 0;
        ssz = 0;
        for (int i = 0; i < a.Length; i++)
        {
            long x = a[i], d = x - b[i];
            error += d * d;
            ssz += x * x;
        }
        return error;
    }

    /// <summary>vp8_block_error of any number of blocks. The differences fit in 16 bits, as the second value is the first one quantized.</summary>
    public static int BlockError(ReadOnlySpan<short> a, ReadOnlySpan<short> b)
    {
        b = b[..a.Length];
        Vector256<int> sum = default;
        for (int i = 0; i + 16 <= a.Length; i += 16)
        {
            var d = Vector256.Create(a.Slice(i, 16)) - Vector256.Create(b.Slice(i, 16));
            sum += Vector256.Create(Simd.MulAddPairs(d.GetLower(), d.GetLower()), Simd.MulAddPairs(d.GetUpper(), d.GetUpper()));
        }
        return Vector256.Sum(sum);
    }

    /// <summary>vp8_mbblock_error without the first coefficient of each block.</summary>
    public static int BlockErrorAc(ReadOnlySpan<short> a, ReadOnlySpan<short> b)
    {
        b = b[..a.Length];
        Vector256<int> sum = default;
        var mask = Vector256.Create(0, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, (short)-1);
        for (int i = 0; i + 16 <= a.Length; i += 16)
        {
            var d = Vector256.Create(a.Slice(i, 16)) - Vector256.Create(b.Slice(i, 16)) & mask;
            sum += Vector256.Create(Simd.MulAddPairs(d.GetLower(), d.GetLower()), Simd.MulAddPairs(d.GetUpper(), d.GetUpper()));
        }
        return Vector256.Sum(sum);
    }

    /// <summary>The sum of squared differences.</summary>
    public static uint Mse(byte[] a, int ao, int asx, byte[] b, int bo, int bs, int w, int h)
    {
        Variance(a, ao, asx, b, bo, bs, w, h, out uint sse);
        return sse;
    }

    /// <summary>vpx_sum_squares_2d_i16 for differences of up to 13 bits and at most 32x32 samples; the width is a multiple of 4.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long SumSquares(ReadOnlySpan<short> a, int o, int stride, int w, int h)
    {
        if (w == 0 || h == 0) return 0;
        if (w == 4)
        {
            Vector128<int> t = default;
            for (; h > 0; h -= 2, o += 2 * stride)
            {
                var v = Vector128.Create(Vector64.Create(a.Slice(o, 4)).AsUInt64().ToScalar(), Vector64.Create(a.Slice(o + stride, 4)).AsUInt64().ToScalar()).AsInt16();
                t += Simd.MulAddPairs(v, v);
            }
            return Vector128.Sum(t.AsUInt32());
        }
        Vector256<int> s = default;
        // each element gets the squares of at most 128 differences
        for (; h > 0; h--, o += stride)
        {
            int x = 0;
            for (; x + 16 <= w; x += 16)
            {
                var v = Vector256.Create(a.Slice(o + x, 16));
                s += Madd(v, v);
            }
            if ((w & 8) != 0)
            {
                var v = Vector128.Create(a.Slice(o + x, 8));
                s += Simd.MulAddPairs(v, v).ToVector256();
                x += 8;
            }
            if ((w & 4) != 0)
            {
                var v = Vector128.CreateScalar(Vector64.Create(a.Slice(o + x, 4)).AsUInt64().ToScalar()).AsInt16();
                s += Simd.MulAddPairs(v, v).ToVector256();
            }
        }
        return (long)Vector256.Sum(Vector256.WidenLower(s.AsUInt32()) + Vector256.WidenUpper(s.AsUInt32()));
    }

    /// <summary>Squared differences of a row of bytes.</summary>
    public static long RowSse8(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        long sum = 0;
        int i = 0;
        b = b[..a.Length];
        if (Avx2.IsSupported)
        {
            // rows of up to 65536 samples do not overflow the sums
            Vector256<int> s = default;
            for (; i + 32 <= a.Length; i += 32)
            {
                Vector256<byte> x = Vector256.Create(a.Slice(i, 32)), y = Vector256.Create(b.Slice(i, 32)), d = Vector256.Max(x, y) - Vector256.Min(x, y);
                Vector256<short> l = Avx2.UnpackLow(d, Vector256<byte>.Zero).AsInt16(), h = Avx2.UnpackHigh(d, Vector256<byte>.Zero).AsInt16();
                s += Madd(l, l) + Madd(h, h);
            }
            sum = (uint)Vector256.Sum(s);
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            Vector128<int> s = default;
            for (; i + 16 <= a.Length; i += 16)
            {
                Vector128<byte> x = Vector128.Create(a.Slice(i, 16)), y = Vector128.Create(b.Slice(i, 16)), d = Vector128.Max(x, y) - Vector128.Min(x, y);
                Vector128<short> l = Simd.Widen8(d), h = Simd.ZipHigh(d, Vector128<byte>.Zero).AsInt16();
                s += Simd.MulAddPairs(l, l) + Simd.MulAddPairs(h, h);
            }
            sum = (uint)Vector128.Sum(s);
        }
        for (; i < a.Length; i++) sum += (a[i] - b[i]) * (a[i] - b[i]);
        return sum;
    }

    /// <summary>Squared differences of a row of 16 bit samples.</summary>
    public static long RowSse16(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        long sum = 0;
        int i = 0;
        b = b[..a.Length];
        if (Vector256.IsHardwareAccelerated)
        {
            var s = Vector256<ulong>.Zero;
            for (; i + 32 <= a.Length; i += 32)
            {
                var d = Vector256.Create(a.Slice(i, 32)).AsInt16() - Vector256.Create(b.Slice(i, 32)).AsInt16();
                var (l, h) = Vector256.Widen(d);
                var q = (l * l + h * h).AsUInt32();
                s += Vector256.WidenLower(q) + Vector256.WidenUpper(q);
            }
            sum = (long)Vector256.Sum(s);
        }
        for (; i < a.Length; i += 2)
        {
            long d = (a[i] | a[i + 1] << 8) - (b[i] | b[i + 1] << 8);
            sum += d * d;
        }
        return sum;
    }
}
