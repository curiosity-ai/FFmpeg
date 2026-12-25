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
    private static ulong L8(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(o, 8));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint L4(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(o, 4));

    /// <summary>Four rows, 8 wide.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> Four8(byte[] b, int o, int stride) =>
        Vector256.Create(Two8(b, o, stride), Two8(b, o + 2 * stride, stride));

    /// <summary>Two rows, 8 wide.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Two8(byte[] b, int o, int stride) =>
        Vector128.Create(L8(new ReadOnlySpan<byte>(b, o, 8), 0), L8(new ReadOnlySpan<byte>(b, o + stride, 8), 0)).AsByte();

    /// <summary>Sums of absolute differences in 64-bit lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<long> Psad(Vector256<byte> a, Vector256<byte> b)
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
    public static int Sum(Vector256<long> v) => Sum(v.GetLower() + v.GetUpper());

    /// <summary>SAD of two blocks without gaps between the rows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Sad(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        var sum = Vector256<long>.Zero;
        for (; a.Length >= 32 && b.Length >= 32; a = a[32..], b = b[32..]) sum += Psad(Vector256.Create(a[..32]), Vector256.Create(b[..32]));
        return Sum(sum);
    }

    /// <summary>SAD of a block without gaps and one in a picture, 16 wide.</summary>
    public static int Sad16(ReadOnlySpan<byte> a, byte[] b, int o, int stride)
    {
        var sum = Vector256<long>.Zero;
        for (; a.Length >= 32; a = a[32..], o += 2 * stride)
            sum += Psad(Vector256.Create(a[..32]), Vector256.Create(Simd.Load16(b, o), Simd.Load16(b, o + stride)));
        return Sum(sum);
    }

    /// <summary>The same, 8 wide.</summary>
    public static int Sad8(ReadOnlySpan<byte> a, byte[] b, int o, int stride)
    {
        var sum = Vector256<long>.Zero;
        for (; a.Length >= 32; a = a[32..], o += 4 * stride) sum += Psad(Vector256.Create(a[..32]), Four8(b, o, stride));
        return Sum(sum);
    }

    /// <summary>SAD against the four blocks one pixel above, below, left and right of <paramref name="o"/>, 16 wide.</summary>
    public static Vector128<int> SadAround16(ReadOnlySpan<byte> a, byte[] b, int o, int stride)
    {
        Vector256<long> up = default, down = default, left = default, right = default;
        // Columns -1 to 16 of a row.
        o--;
        var row0 = new ReadOnlySpan<byte>(b, o, 18);
        var above = Vector256.Create(Vector128.Create(new ReadOnlySpan<byte>(b, o - stride + 1, 16)), Vector128.Create(row0.Slice(1, 16)));
        for (; a.Length >= 32; a = a[32..])
        {
            var s = Vector256.Create(a[..32]);
            var row1 = new ReadOnlySpan<byte>(b, o + stride, 18);
            o += 2 * stride;
            var row2 = new ReadOnlySpan<byte>(b, o, 18);
            var below = Vector256.Create(Vector128.Create(row1.Slice(1, 16)), Vector128.Create(row2.Slice(1, 16)));
            up += Psad(s, above);
            down += Psad(s, below);
            left += Psad(s, Vector256.Create(Vector128.Create(row0[..16]), Vector128.Create(row1[..16])));
            right += Psad(s, Vector256.Create(Vector128.Create(row0.Slice(2, 16)), Vector128.Create(row1.Slice(2, 16))));
            above = below;
            row0 = row2;
        }
        return Sum(up, down, left, right);
    }

    /// <summary>The same, 8 wide.</summary>
    public static Vector128<int> SadAround8(ReadOnlySpan<byte> a, byte[] b, int o, int stride)
    {
        Vector256<long> up = default, down = default, left = default, right = default;
        o--;
        var above = new ReadOnlySpan<byte>(b, o - stride, 10);
        var row0 = new ReadOnlySpan<byte>(b, o, 10);
        for (; a.Length >= 32; a = a[32..])
        {
            var s = Vector256.Create(a[..32]);
            var row1 = new ReadOnlySpan<byte>(b, o + stride, 10);
            var row2 = new ReadOnlySpan<byte>(b, o + 2 * stride, 10);
            var row3 = new ReadOnlySpan<byte>(b, o + 3 * stride, 10);
            o += 4 * stride;
            var below = new ReadOnlySpan<byte>(b, o, 10);
            var middle = Vector128.Create(L8(row1, 1), L8(row2, 1));
            up += Psad(s, Vector256.Create(Vector128.Create(L8(above, 1), L8(row0, 1)), middle).AsByte());
            down += Psad(s, Vector256.Create(middle, Vector128.Create(L8(row3, 1), L8(below, 1))).AsByte());
            left += Psad(s, Vector256.Create(Vector128.Create(L8(row0, 0), L8(row1, 0)), Vector128.Create(L8(row2, 0), L8(row3, 0))).AsByte());
            right += Psad(s, Vector256.Create(Vector128.Create(L8(row0, 2), L8(row1, 2)), Vector128.Create(L8(row2, 2), L8(row3, 2))).AsByte());
            above = row3;
            row0 = below;
        }
        return Sum(up, down, left, right);
    }

    /// <summary>The four sums side by side.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Sum(Vector256<long> a, Vector256<long> b, Vector256<long> c, Vector256<long> d)
    {
        // The sums fit into 32 bits: b goes into the upper halves of a.
        var ab = a | (b << 32);
        var cd = c | (d << 32);
        var x = ab.GetLower() + ab.GetUpper();
        var y = cd.GetLower() + cd.GetUpper();
        return (LowHalves(x, y) + HighHalves(x, y)).AsInt32();
    }

    // Vector128.Create of two halves goes through memory.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<long> LowHalves(Vector128<long> a, Vector128<long> b) =>
        Sse2.IsSupported ? Sse2.UnpackLow(a, b) : Vector128.Create(a.GetLower(), b.GetLower());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<long> HighHalves(Vector128<long> a, Vector128<long> b) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(a, b) : Vector128.Create(a.GetUpper(), b.GetUpper());

    /// <summary>Four rows of four pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Block4(byte[] b, int o, int stride)
    {
        var s = new ReadOnlySpan<byte>(b, o, 3 * stride + 4);
        return Vector128.Create(L4(s, 0), L4(s, stride), L4(s, 2 * stride), L4(s, 3 * stride)).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> Widen(Vector128<byte> v) =>
        Avx2.IsSupported ? Avx2.ConvertToVector256Int16(v) : Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v)).AsInt16();

    /// <summary>
    /// Sum of the absolute Hadamard coefficients of 4x4 blocks, halved per block. All coefficients of a block have the same parity,
    /// so the rounding of (sum + 1) >> 1 never matters, and |a + b| + |a - b| = 2 max(|a|, |b|) saves the last step.
    /// </summary>
    /// <param name="a">A block without gaps between the rows.</param>
    public static int Satd(ReadOnlySpan<byte> a, byte[] b, int o, int stride, int width)
    {
        var sum = Vector256<int>.Zero;
        if (width == 16)
        {
            for (; a.Length >= 64; a = a[64..], o += 4 * stride)
            {
                sum += Hadamard(
                    Widen(Vector128.Create(a[..16])) - Widen(Simd.Load16(b, o)),
                    Widen(Vector128.Create(a.Slice(16, 16))) - Widen(Simd.Load16(b, o + stride)),
                    Widen(Vector128.Create(a.Slice(32, 16))) - Widen(Simd.Load16(b, o + 2 * stride)),
                    Widen(Vector128.Create(a.Slice(48, 16))) - Widen(Simd.Load16(b, o + 3 * stride)));
            }
        }
        else
        {
            for (; a.Length >= 64; a = a[64..], o += 8 * stride)
            {
                Rows(a, out var a0, out var a1, out var a2, out var a3);
                sum += Hadamard(a0 - Widen(Two8(b, o, 4 * stride)), a1 - Widen(Two8(b, o + stride, 4 * stride)),
                    a2 - Widen(Two8(b, o + 2 * stride, 4 * stride)), a3 - Widen(Two8(b, o + 3 * stride, 4 * stride)));
            }
        }
        return Vector256.Sum(sum);
    }

    /// <summary>The same against the average of two blocks.</summary>
    public static int Satd(ReadOnlySpan<byte> a, byte[] b, int o, int stride, byte[] c, int co, int cStride, int width)
    {
        var sum = Vector256<int>.Zero;
        if (width == 16)
        {
            for (; a.Length >= 64; a = a[64..], o += 4 * stride, co += 4 * cStride)
            {
                sum += Hadamard(
                    Widen(Vector128.Create(a[..16])) - Widen(Simd.Average(Simd.Load16(b, o), Simd.Load16(c, co))),
                    Widen(Vector128.Create(a.Slice(16, 16))) - Widen(Simd.Average(Simd.Load16(b, o + stride), Simd.Load16(c, co + cStride))),
                    Widen(Vector128.Create(a.Slice(32, 16))) - Widen(Simd.Average(Simd.Load16(b, o + 2 * stride), Simd.Load16(c, co + 2 * cStride))),
                    Widen(Vector128.Create(a.Slice(48, 16))) - Widen(Simd.Average(Simd.Load16(b, o + 3 * stride), Simd.Load16(c, co + 3 * cStride))));
            }
        }
        else
        {
            for (; a.Length >= 64; a = a[64..], o += 8 * stride, co += 8 * cStride)
            {
                Rows(a, out var a0, out var a1, out var a2, out var a3);
                sum += Hadamard(
                    a0 - Widen(Simd.Average(Two8(b, o, 4 * stride), Two8(c, co, 4 * cStride))),
                    a1 - Widen(Simd.Average(Two8(b, o + stride, 4 * stride), Two8(c, co + cStride, 4 * cStride))),
                    a2 - Widen(Simd.Average(Two8(b, o + 2 * stride, 4 * stride), Two8(c, co + 2 * cStride, 4 * cStride))),
                    a3 - Widen(Simd.Average(Two8(b, o + 3 * stride, 4 * stride), Two8(c, co + 3 * cStride, 4 * cStride))));
            }
        }
        return Vector256.Sum(sum);
    }

    /// <summary>An 8x8 block without gaps as rows i and i + 4, widened.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Rows(ReadOnlySpan<byte> a, out Vector256<short> r0, out Vector256<short> r1, out Vector256<short> r2, out Vector256<short> r3)
    {
        var low = Vector256.Create(a[..32]);
        var high = Vector256.Create(a.Slice(32, 32));
        if (Avx2.IsSupported)
        {
            var even = Avx2.UnpackLow(low.AsUInt64(), high.AsUInt64()).AsByte();
            var odd = Avx2.UnpackHigh(low.AsUInt64(), high.AsUInt64()).AsByte();
            r0 = Widen(even.GetLower());
            r1 = Widen(odd.GetLower());
            r2 = Widen(even.GetUpper());
            r3 = Widen(odd.GetUpper());
            return;
        }
        r0 = Widen(Vector128.Create(low.GetLower().GetLower(), high.GetLower().GetLower()));
        r1 = Widen(Vector128.Create(low.GetLower().GetUpper(), high.GetLower().GetUpper()));
        r2 = Widen(Vector128.Create(low.GetUpper().GetLower(), high.GetUpper().GetLower()));
        r3 = Widen(Vector128.Create(low.GetUpper().GetUpper(), high.GetUpper().GetUpper()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Hadamard(Vector256<short> d0, Vector256<short> d1, Vector256<short> d2, Vector256<short> d3)
    {
        var s0 = d0 + d1;
        var s1 = d0 - d1;
        var s2 = d2 + d3;
        var s3 = d2 - d3;
        // The larger of each pair of 16 bit values; the sum of all four fits into them.
        return (Half(s0 + s2, s1 + s3) + Half(s0 - s2, s1 - s3)).AsInt32() & Vector256.Create(0xffff);

        // The horizontal transform of two rows.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Half(Vector256<short> r0, Vector256<short> r1)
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Max(Vector256<short> v) => Vector256.Max(v, (v.AsInt32() >>> 16).AsInt16());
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

    /// <summary>Rounded average of two blocks to a prediction with 16 bytes a row.</summary>
    public static void Average(byte[] pred, int to, byte[] a, int ao, int aStride, byte[] b, int bo, int bStride, int w, int h)
    {
        for (int y = 0; y < h; y++, to += 16, ao += aStride, bo += bStride)
        {
            var v = Simd.Average(Simd.Load16(a, ao), Simd.Load16(b, bo));
            if (w == 16) Simd.Store16(pred, to, v);
            else BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(pred, to, 8), v.AsUInt64().ToScalar());
        }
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Row16(ReadOnlySpan<byte> s) => Simd.Widen16(Vector128.Create(s));

    /// <summary>Half sample positions right of <paramref name="s"/>: w + 1 columns, w is 8 or 16.</summary>
    public static void HalfHorizontal(byte[] dst, int d, int dStride, byte[] src, int s, int sStride, int w, int h)
    {
        s -= 2;
        for (int y = 0; y < h; y++, d += dStride, s += sStride)
        {
            var row = new ReadOnlySpan<byte>(src, s, 22);
            var to = new Span<byte>(dst, d, 17);
            H264.H264Qpel.Round(H264.H264Qpel.TapS(Row16(row[..16]), Row16(row.Slice(1, 16)), Row16(row.Slice(2, 16)), Row16(row.Slice(3, 16)),
                Row16(row.Slice(4, 16)), Row16(row.Slice(5, 16)))).CopyTo(to);
            if (w == 8) continue;
            int sum = row[16] + row[21] - 5 * (row[17] + row[20]) + 20 * (row[18] + row[19]);
            to[16] = (byte)Math.Clamp((sum + 16) >> 5, 0, 255);
        }
    }

    /// <summary>Half sample positions right of and below <paramref name="s"/>: w + 1 columns, w is 8 or 16.</summary>
    /// <param name="sums">Space for h rows of 32.</param>
    public static void HalfCentre(byte[] dst, int d, int dStride, byte[] src, int s, int sStride, int w, int h, Span<short> sums)
    {
        // Vertical sums of the columns -2..13, for a width of 16 of 14..29 as well.
        Columns(sums, src, s - 2, sStride, h);
        if (w == 16) Columns(sums[16..], src, s + 14, sStride, h);
        for (int y = 0; y < h; y++, d += dStride)
        {
            var row = (ReadOnlySpan<short>)sums[..32];
            sums = sums[32..];
            var to = new Span<byte>(dst, d, 17);
            H264.H264Qpel.Center16(Vector256.Create(row[..16]), Vector256.Create(row.Slice(1, 16)), Vector256.Create(row.Slice(2, 16)),
                Vector256.Create(row.Slice(3, 16)), Vector256.Create(row.Slice(4, 16)), Vector256.Create(row.Slice(5, 16))).CopyTo(to);
            if (w == 8) continue;
            int sum = row[16] + row[21] - 5 * (row[17] + row[20]) + 20 * (row[18] + row[19]);
            to[16] = (byte)Math.Clamp((sum + 512) >> 10, 0, 255);
        }
    }

    private static void Columns(Span<short> sums, byte[] src, int s, int stride, int h)
    {
        s -= 2 * stride;
        var r0 = Row16(src, s);
        var r1 = Row16(src, s + stride);
        var r2 = Row16(src, s + 2 * stride);
        var r3 = Row16(src, s + 3 * stride);
        var r4 = Row16(src, s + 4 * stride);
        s += 5 * stride;
        for (int y = 0; y < h; y++, s += stride)
        {
            var r5 = Row16(src, s);
            H264.H264Qpel.TapS(r0, r1, r2, r3, r4, r5).CopyTo(sums.Slice(y * 32, 16));
            r0 = r1;
            r1 = r2;
            r2 = r3;
            r3 = r4;
            r4 = r5;
        }
    }
}
