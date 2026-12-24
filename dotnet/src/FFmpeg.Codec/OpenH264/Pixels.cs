// Port of openh264 codec/encoder/core/src/{sample,encoder_data_tables}.cpp, codec/common/src/{sad_common,copy_mb,mc}.cpp
// (BSD-2-Clause; Copyright (c) 2013, Cisco Systems). See licences/openh264.txt.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.OpenH264;

/// <summary>Block comparison, copies and half sample interpolation. Widths are 16 or 8.</summary>
internal static class Pixels
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> L16(ReadOnlySpan<byte> s, int o) => Vector128.Create(s.Slice(o, 16));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong L8(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(o, 8));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint L4(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(o, 4));

    /// <summary>Two rows, 16 wide.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Two16(ReadOnlySpan<byte> s, int o, int stride) => Vector256.Create(L16(s, o), L16(s, o + stride));

    /// <summary>Four rows, 8 wide.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Four8(ReadOnlySpan<byte> s, int o, int stride) =>
        Vector256.Create(Vector128.Create(L8(s, o), L8(s, o + stride)), Vector128.Create(L8(s, o + 2 * stride), L8(s, o + 3 * stride))).AsByte();

    /// <summary>Sums of absolute differences in 64-bit lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<long> Psad(Vector256<byte> a, Vector256<byte> b)
    {
        if (Avx2.IsSupported) return Avx2.SumAbsoluteDifferences(a, b).AsInt64();
        return Vector256.Create(Psad(a.GetLower(), b.GetLower()), Psad(a.GetUpper(), b.GetUpper()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<long> Psad(Vector128<byte> a, Vector128<byte> b)
    {
        if (Sse2.IsSupported) return Sse2.SumAbsoluteDifferences(a, b).AsInt64();
        var d = Vector128.Max(a, b) - Vector128.Min(a, b);
        return Vector128.Create((long)Vector128.Sum(Vector128.WidenLower(d)), Vector128.Sum(Vector128.WidenUpper(d)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Sum(Vector128<long> v) => (int)v.ToScalar() + (int)v.GetElement(1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Sum(Vector256<long> v) => Sum(v.GetLower() + v.GetUpper());

    public static int Sad(byte[] a, int ao, int aStride, byte[] b, int bo, int bStride, int w, int h) =>
        w == 16 ? Sad16(a, ao, aStride, b, bo, bStride, h) : Sad8(a, ao, aStride, b, bo, bStride, h);

    public static int Sad16(byte[] a, int ao, int aStride, byte[] b, int bo, int bStride, int h)
    {
        var p = new ReadOnlySpan<byte>(a, ao, (h - 1) * aStride + 16);
        var q = new ReadOnlySpan<byte>(b, bo, (h - 1) * bStride + 16);
        var sum = Vector256<long>.Zero;
        for (int y = 0, i = 0, j = 0; y < h; y += 2, i += 2 * aStride, j += 2 * bStride) sum += Psad(Two16(p, i, aStride), Two16(q, j, bStride));
        return Sum(sum);
    }

    public static int Sad8(byte[] a, int ao, int aStride, byte[] b, int bo, int bStride, int h)
    {
        var p = new ReadOnlySpan<byte>(a, ao, (h - 1) * aStride + 8);
        var q = new ReadOnlySpan<byte>(b, bo, (h - 1) * bStride + 8);
        var sum = Vector256<long>.Zero;
        for (int y = 0, i = 0, j = 0; y < h; y += 4, i += 4 * aStride, j += 4 * bStride) sum += Psad(Four8(p, i, aStride), Four8(q, j, bStride));
        return Sum(sum);
    }

    /// <summary>SAD against the four blocks one pixel above, below, left and right of <paramref name="bo"/>.</summary>
    public static Vector128<int> SadAround(byte[] a, int ao, int aStride, byte[] b, int bo, int bStride, int w, int h)
    {
        Vector256<long> up = default, down = default, left = default, right = default;
        var q = new ReadOnlySpan<byte>(b, bo - bStride, (h + 1) * bStride + 17);
        if (w == 16)
        {
            var p = new ReadOnlySpan<byte>(a, ao, (h - 1) * aStride + 16);
            for (int y = 0, i = 0, j = 0; y < h; y += 2, i += 2 * aStride, j += 2 * bStride)
            {
                var s = Two16(p, i, aStride);
                var middle = L16(q, j + bStride);
                up += Psad(s, Vector256.Create(L16(q, j), middle));
                down += Psad(s, Two16(q, j + 2 * bStride, bStride));
                left += Psad(s, Two16(q, j + bStride - 1, bStride));
                right += Psad(s, Two16(q, j + bStride + 1, bStride));
            }
        }
        else
        {
            var p = new ReadOnlySpan<byte>(a, ao, (h - 1) * aStride + 8);
            for (int y = 0, i = 0, j = 0; y < h; y += 4, i += 4 * aStride, j += 4 * bStride)
            {
                var s = Four8(p, i, aStride);
                up += Psad(s, Four8(q, j, bStride));
                down += Psad(s, Four8(q, j + 2 * bStride, bStride));
                left += Psad(s, Four8(q, j + bStride - 1, bStride));
                right += Psad(s, Four8(q, j + bStride + 1, bStride));
            }
        }
        return Vector128.Create(Sum(up), Sum(down), Sum(left), Sum(right));
    }

    /// <summary>Four rows of four pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Block4(byte[] b, int o, int stride)
    {
        var s = new ReadOnlySpan<byte>(b, o, 3 * stride + 4);
        return Vector128.Create(L4(s, 0), L4(s, stride), L4(s, 2 * stride), L4(s, 3 * stride)).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Widen(Vector128<byte> v) =>
        Avx2.IsSupported ? Avx2.ConvertToVector256Int16(v) : Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v)).AsInt16();

    /// <summary>
    /// Sum of the absolute Hadamard coefficients of 4x4 blocks, halved per block. All coefficients of a block have the same parity,
    /// so the rounding of (sum + 1) >> 1 never matters, and |a + b| + |a - b| = 2 max(|a|, |b|) saves the last step.
    /// </summary>
    public static int Satd(byte[] a, int ao, int aStride, byte[] b, int bo, int bStride, int w, int h)
    {
        var p = new ReadOnlySpan<byte>(a, ao, (h - 1) * aStride + w);
        var q = new ReadOnlySpan<byte>(b, bo, (h - 1) * bStride + w);
        var sum = Vector256<int>.Zero;
        if (w == 16)
        {
            for (int y = 0, i = 0, j = 0; y < h; y += 4, i += 4 * aStride, j += 4 * bStride)
            {
                sum += Hadamard(
                    Widen(L16(p, i)) - Widen(L16(q, j)),
                    Widen(L16(p, i + aStride)) - Widen(L16(q, j + bStride)),
                    Widen(L16(p, i + 2 * aStride)) - Widen(L16(q, j + 2 * bStride)),
                    Widen(L16(p, i + 3 * aStride)) - Widen(L16(q, j + 3 * bStride)));
            }
        }
        else
        {
            for (int y = 0, i = 0, j = 0; y < h; y += 8, i += 8 * aStride, j += 8 * bStride)
            {
                sum += Hadamard(
                    Rows(p, i, aStride) - Rows(q, j, bStride),
                    Rows(p, i + aStride, aStride) - Rows(q, j + bStride, bStride),
                    Rows(p, i + 2 * aStride, aStride) - Rows(q, j + 2 * bStride, bStride),
                    Rows(p, i + 3 * aStride, aStride) - Rows(q, j + 3 * bStride, bStride));
            }
        }
        return Vector256.Sum(sum);
    }

    /// <summary>Rows i and i + 4, 8 wide.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Rows(ReadOnlySpan<byte> s, int o, int stride) => Widen(Vector128.Create(L8(s, o), L8(s, o + 4 * stride)).AsByte());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Hadamard(Vector256<short> d0, Vector256<short> d1, Vector256<short> d2, Vector256<short> d3)
    {
        var s0 = d0 + d1;
        var s1 = d0 - d1;
        var s2 = d2 + d3;
        var s3 = d2 - d3;
        return Half(s0 + s2, s1 + s3) + Half(s0 - s2, s1 - s3);

        // The horizontal transform of two rows.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Half(Vector256<short> r0, Vector256<short> r1)
        {
            // Pairs [a b c d] of both rows to [a b] and [c d].
            var low = Vector256.Create(0xffffffffL);
            var x = r0.AsInt64();
            var y = r1.AsInt64();
            var ab = ((x & low) | (y << 32)).AsInt16();
            var cd = ((x >>> 32) | Vector256.AndNot(y, low)).AsInt16();
            var sum = Vector256.Abs(ab + cd);
            var difference = Vector256.Abs(ab - cd);
            return Max(sum) + Max(difference);
        }

        // Of each pair of 16 bit values, widened.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Max(Vector256<short> v) =>
            Vector256.Max(v, (v.AsInt32() >>> 16).AsInt16()).AsInt32() & Vector256.Create(0xffff);
    }

    public static void Copy(byte[] dst, int d, int dStride, byte[] src, int s, int sStride, int w, int h)
    {
        if (w == 16)
        {
            for (int y = 0; y < h; y++, d += dStride, s += sStride) Simd.Store16(dst, d, Simd.Load16(src, s));
        }
        else
        {
            for (int y = 0; y < h; y++, d += dStride, s += sStride)
                BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(dst, d, 8), BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(src, s, 8)));
        }
    }

    /// <summary>Rounded average of two blocks. May write 16 columns for a width of 8.</summary>
    public static void Average(byte[] dst, int d, int dStride, byte[] a, int ao, int aStride, byte[] b, int bo, int bStride, int h)
    {
        for (int y = 0; y < h; y++, d += dStride, ao += aStride, bo += bStride)
            Simd.Store16(dst, d, Simd.Average(Simd.Load16(a, ao), Simd.Load16(b, bo)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Row16(byte[] b, int o) => Simd.Widen16(Simd.Load16(b, o));

    /// <summary>Half sample positions below <paramref name="s"/>, 16 columns.</summary>
    public static void HalfVertical(byte[] dst, int d, int dStride, byte[] src, int s, int sStride, int h)
    {
        s -= 2 * sStride;
        var r0 = Row16(src, s);
        var r1 = Row16(src, s + sStride);
        var r2 = Row16(src, s + 2 * sStride);
        var r3 = Row16(src, s + 3 * sStride);
        var r4 = Row16(src, s + 4 * sStride);
        s += 5 * sStride;
        for (int y = 0; y < h; y++, d += dStride, s += sStride)
        {
            var r5 = Row16(src, s);
            Simd.Store16(dst, d, H264.H264Qpel.Round(H264.H264Qpel.TapS(r0, r1, r2, r3, r4, r5)));
            r0 = r1;
            r1 = r2;
            r2 = r3;
            r3 = r4;
            r4 = r5;
        }
    }

    /// <summary>Half sample positions right of <paramref name="s"/>: w + 1 columns, w is 8 or 16.</summary>
    public static void HalfHorizontal(byte[] dst, int d, int dStride, byte[] src, int s, int sStride, int w, int h)
    {
        for (int y = 0; y < h; y++, d += dStride, s += sStride)
        {
            Simd.Store16(dst, d, H264.H264Qpel.Round(H264.H264Qpel.H16(src, s)));
            if (w == 8) continue;
            int sum = src[s + 14] + src[s + 19] - 5 * (src[s + 15] + src[s + 18]) + 20 * (src[s + 16] + src[s + 17]);
            dst[d + 16] = (byte)Math.Clamp((sum + 16) >> 5, 0, 255);
        }
    }

    /// <summary>Half sample positions right of and below <paramref name="s"/>: w + 1 columns, w is 8 or 16.</summary>
    public static void HalfCentre(byte[] dst, int d, int dStride, byte[] src, int s, int sStride, int w, int h)
    {
        // Vertical sums of the columns -2..29.
        Span<short> t = stackalloc short[32];
        for (int y = 0; y < h; y++, d += dStride, s += sStride)
        {
            Column(src, s - 2, sStride).CopyTo(t);
            Column(src, s + 14, sStride).CopyTo(t[16..]);
            var row = (ReadOnlySpan<short>)t;
            Simd.Store16(dst, d, H264.H264Qpel.Center16(Vector256.Create(row[..16]), Vector256.Create(row.Slice(1, 16)), Vector256.Create(row.Slice(2, 16)),
                Vector256.Create(row.Slice(3, 16)), Vector256.Create(row.Slice(4, 16)), Vector256.Create(row.Slice(5, 16))));
            if (w == 8) continue;
            int sum = row[16] + row[21] - 5 * (row[17] + row[20]) + 20 * (row[18] + row[19]);
            dst[d + 16] = (byte)Math.Clamp((sum + 512) >> 10, 0, 255);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Column(byte[] src, int s, int stride) => H264.H264Qpel.TapS(Row16(src, s - 2 * stride), Row16(src, s - stride), Row16(src, s),
            Row16(src, s + stride), Row16(src, s + 2 * stride), Row16(src, s + 3 * stride));
    }
}
