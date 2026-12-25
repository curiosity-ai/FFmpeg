// Port of libvpx vpx_dsp/{sad,variance,subtract,avg}.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.LibVpx;

/// <summary>Comparisons of blocks of 8 bit samples, for both encoders. Widths are 4, 8, 16, 32 or 64.</summary>
internal static class VpxDsp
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
        var s = Vector128.WidenLower(d) + Vector128.WidenUpper(d);
        return (Vector128.WidenLower(s) + Vector128.WidenUpper(s)).AsInt32();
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
    private static Quad<int> Sums(Vector256<int> a, Vector256<int> b, Vector256<int> c, Vector256<int> d)
    {
        // the sums are in the even elements
        var ab = a | (b.AsInt64() << 32).AsInt32();
        var cd = c | (d.AsInt64() << 32).AsInt32();
        Vector128<int> l = ab.GetLower() + ab.GetUpper(), h = cd.GetLower() + cd.GetUpper();
        var r = Simd.Low64(l, h) + Simd.High64(l, h);
        Quad<int> q = default;
        r.CopyTo(q);
        return q;
    }

    /// <summary>vpx_sad*x4d: the differences from four blocks of one picture.</summary>
    public static Quad<int> Sad4(byte[] a, int ao, int asx, byte[] b, int b0, int b1, int b2, int b3, int bs, int w, int h)
    {
        if (w >= 32)
        {
            if (w == 64 && Wide)
            {
                Vector512<int> z0 = default, z1 = default, z2 = default, z3 = default;
                for (int y = 0; y < h; y++, ao += asx, b0 += bs, b1 += bs, b2 += bs, b3 += bs)
                {
                    var s = Load64(a, ao);
                    z0 += Avx512BW.SumAbsoluteDifferences(s, Load64(b, b0)).AsInt32();
                    z1 += Avx512BW.SumAbsoluteDifferences(s, Load64(b, b1)).AsInt32();
                    z2 += Avx512BW.SumAbsoluteDifferences(s, Load64(b, b2)).AsInt32();
                    z3 += Avx512BW.SumAbsoluteDifferences(s, Load64(b, b3)).AsInt32();
                }
                return Sums(z0.GetLower() + z0.GetUpper(), z1.GetLower() + z1.GetUpper(), z2.GetLower() + z2.GetUpper(), z3.GetLower() + z3.GetUpper());
            }
            Vector256<int> s0 = default, s1 = default, s2 = default, s3 = default;
            for (int y = 0; y < h; y++, ao += asx, b0 += bs, b1 += bs, b2 += bs, b3 += bs)
                for (int x = 0; x < w; x += 32)
                {
                    var s = Load32(a, ao + x);
                    s0 += Sad(s, Load32(b, b0 + x));
                    s1 += Sad(s, Load32(b, b1 + x));
                    s2 += Sad(s, Load32(b, b2 + x));
                    s3 += Sad(s, Load32(b, b3 + x));
                }
            return Sums(s0, s1, s2, s3);
        }
        if (w == 16)
        {
            Vector256<int> s0 = default, s1 = default, s2 = default, s3 = default;
            for (int y = 0; y < h; y += 2, ao += 2 * asx, b0 += 2 * bs, b1 += 2 * bs, b2 += 2 * bs, b3 += 2 * bs)
            {
                var s = Rows16(a, ao, asx);
                s0 += Sad(s, Rows16(b, b0, bs));
                s1 += Sad(s, Rows16(b, b1, bs));
                s2 += Sad(s, Rows16(b, b2, bs));
                s3 += Sad(s, Rows16(b, b3, bs));
            }
            return Sums(s0, s1, s2, s3);
        }
        Quad<int> q = default;
        q[0] = Sad(a, ao, asx, b, b0, bs, w, h);
        q[1] = Sad(a, ao, asx, b, b1, bs, w, h);
        q[2] = Sad(a, ao, asx, b, b2, bs, w, h);
        q[3] = Sad(a, ao, asx, b, b3, bs, w, h);
        return q;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Madd(Vector256<short> a, Vector256<short> b)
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
        Vector256<int> s2 = default, s1 = default;
        Vector256<short> run = default;
        var one = Vector256<short>.One;
        if (w >= 16)
        {
            if (w >= 32 && Wide)
            {
                Vector512<int> z2 = default, z1 = default;
                Vector512<short> acc = default;
                for (int y = 0; y < h; y++, ao += asx, bo += bs)
                {
                    for (int x = 0; x < w; x += 32)
                    {
                        var d = Avx512BW.ConvertToVector512Int16(Load32(a, ao + x)) - Avx512BW.ConvertToVector512Int16(Load32(b, bo + x));
                        acc += d;
                        z2 += Avx512BW.MultiplyAddAdjacent(d, d);
                    }
                    // up to 64 differences of 9 bits per lane
                    if ((y & 31) == 31)
                    {
                        z1 += Avx512BW.MultiplyAddAdjacent(acc, Vector512<short>.One);
                        acc = default;
                    }
                }
                z1 += Avx512BW.MultiplyAddAdjacent(acc, Vector512<short>.One);
                (sse, sum) = ((uint)Vector512.Sum(z2), Vector512.Sum(z1));
                return;
            }
            for (int y = 0; y < h; y++, ao += asx, bo += bs)
            {
                for (int x = 0; x < w; x += 16) Accumulate(Simd.Load16(a, ao + x), Simd.Load16(b, bo + x), ref s2, ref run);
                // up to 128 differences of 9 bits fit into 16
                if ((y & 15) != 15) continue;
                s1 += Madd(run, one);
                run = default;
            }
        }
        else if (w == 8)
            for (int y = 0; y < h; y += 2, ao += 2 * asx, bo += 2 * bs) Accumulate(Rows8(a, ao, asx), Rows8(b, bo, bs), ref s2, ref run);
        else
            for (int y = 0; y < h; y += 4, ao += 4 * asx, bo += 4 * bs) Accumulate(Rows4(a, ao, asx), Rows4(b, bo, bs), ref s2, ref run);
        s1 += Madd(run, one);
        (sse, sum) = ((uint)Vector256.Sum(s2), Vector256.Sum(s1));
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
        for (int y = 0, d = 0; y < h; y++, d += stride, ao += asx, bo += bs)
        {
            if (w >= 16)
                for (int x = 0; x < w; x += 16) (Simd.Widen16(Simd.Load16(a, ao + x)) - Simd.Widen16(Simd.Load16(b, bo + x))).CopyTo(diff.Slice(d + x, 16));
            else if (w == 8) (Simd.Widen8(Simd.Load8(a, ao)) - Simd.Widen8(Simd.Load8(b, bo))).CopyTo(diff.Slice(d, 8));
            else (Simd.Widen8(Simd.Load4(a, ao)) - Simd.Widen8(Simd.Load4(b, bo))).GetLower().CopyTo(diff.Slice(d, 4));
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

    /// <summary>A row of vpx_sum_squares_2d_i16.</summary>
    public static long SumSquares(ReadOnlySpan<short> a)
    {
        long sum = 0;
        int i = 0;
        if (a.Length >= 8 && Vector128.IsHardwareAccelerated)
        {
            Vector128<long> s = default;
            for (; i + 8 <= a.Length; i += 8)
            {
                var v = Vector128.Create(a.Slice(i, 8));
                var (l, h) = Vector128.Widen(v);
                // the squares of 13 bit differences fit
                var q = l * l + h * h;
                s += Vector128.WidenLower(q) + Vector128.WidenUpper(q);
            }
            sum = Vector128.Sum(s);
        }
        for (; i < a.Length; i++) sum += a[i] * a[i];
        return sum;
    }

    /// <summary>Squared differences of a row of bytes.</summary>
    public static long RowSse8(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        long sum = 0;
        int i = 0;
        b = b[..a.Length];
        if (Vector256.IsHardwareAccelerated)
        {
            var s = Vector256<uint>.Zero;
            for (; i + 16 <= a.Length; i += 16)
            {
                var d = Vector256.WidenLower(Vector256.Create(Vector128.Create(a.Slice(i, 16)), default)).AsInt16() - Vector256.WidenLower(Vector256.Create(Vector128.Create(b.Slice(i, 16)), default)).AsInt16();
                var (l, h) = Vector256.Widen(d);
                s += (l * l + h * h).AsUInt32();
            }
            var t = Vector256.WidenLower(s) + Vector256.WidenUpper(s);
            sum = (long)Vector256.Sum(t);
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
