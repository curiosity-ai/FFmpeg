// Port of libvpx vp8/encoder/dct.c, of the quantizers of vp8/encoder/vp8_quantize.c and of vp8/common/idctllm.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Vpx;

namespace SharpFF.Codec.LibVpx;

/// <summary>Forward transforms and quantizers.</summary>
internal static class Vp8Transform
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Rotate(Vector128<short> x, Vector128<short> y, Vector128<short> factors, int round, [System.Diagnostics.CodeAnalysis.ConstantExpected] int shift)
    {
        var r = Vector128.Create(round);
        var low = Simd.MulAddPairs(Simd.ZipLow(x, y), factors) + r >> shift;
        var high = Simd.MulAddPairs(Simd.ZipHigh(x, y), factors) + r >> shift;
        return Simd.PackSs(low, high);
    }

    /// <summary>vp8_short_fdct8x4: two blocks side by side; the results are 32 values, block after block.</summary>
    public static void Forward2(ReadOnlySpan<short> diff, int stride, Span<short> coeff)
    {
        Vector128<short> r0 = Vector128.Create(diff), r1 = Vector128.Create(diff[stride..]), r2 = Vector128.Create(diff[(2 * stride)..]), r3 = Vector128.Create(diff[(3 * stride)..]);
        Transform(ref r0, ref r1, ref r2, ref r3);
        coeff = coeff[..32];
        Vector128<int> a = r0.AsInt32(), b = r1.AsInt32(), c = r2.AsInt32(), d = r3.AsInt32();
        // stored in one piece because the quantizer reads them so
        Vector256.Create(Simd.Low64(a, b), Simd.Low64(c, d)).AsInt16().CopyTo(coeff);
        Vector256.Create(Simd.High64(a, b), Simd.High64(c, d)).AsInt16().CopyTo(coeff[16..]);
    }

    /// <summary>vp8_short_fdct4x4.</summary>
    public static void Forward(ReadOnlySpan<short> diff, int stride, Span<short> coeff)
    {
        Vector128<short> r0 = Load4(diff), r1 = Load4(diff[stride..]), r2 = Load4(diff[(2 * stride)..]), r3 = Load4(diff[(3 * stride)..]);
        Transform(ref r0, ref r1, ref r2, ref r3);
        Vector256.Create(Simd.Low64(r0.AsInt32(), r1.AsInt32()), Simd.Low64(r2.AsInt32(), r3.AsInt32())).AsInt16().CopyTo(coeff);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load4(ReadOnlySpan<short> s) => Vector128.CreateScalar(Vector64.Create(s).AsUInt64().ToScalar()).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transform(ref Vector128<short> r0, ref Vector128<short> r1, ref Vector128<short> r2, ref Vector128<short> r3)
    {
        Vector128<short> f1 = Vector128.Create(2217, 5352, 2217, 5352, 2217, 5352, 2217, 5352), f2 = Vector128.Create(-5352, 2217, -5352, 2217, -5352, 2217, -5352, 2217);
        Vp8Dsp.Transpose(ref r0, ref r1, ref r2, ref r3);
        Vector128<short> a = r0 + r3 << 3, b = r1 + r2 << 3, c = r1 - r2 << 3, d = r0 - r3 << 3;
        r0 = a + b;
        r2 = a - b;
        r1 = Rotate(c, d, f1, 14500, 12);
        r3 = Rotate(c, d, f2, 7500, 12);
        Vp8Dsp.Transpose(ref r0, ref r1, ref r2, ref r3);
        var seven = Vector128.Create((short)7);
        (a, b, c, d) = (r0 + r3, r1 + r2, r1 - r2, r0 - r3);
        r0 = a + b + seven >> 4;
        r2 = a - b + seven >> 4;
        r1 = Rotate(c, d, f1, 12000, 16) + Vector128<short>.One + Vector128.Equals(d, default);
        r3 = Rotate(c, d, f2, 51000, 16);
    }

    /// <summary>vp8_short_walsh4x4 of the first coefficients of the 16 luma blocks.</summary>
    public static void Walsh(ReadOnlySpan<short> luma, Span<short> output)
    {
        Span<int> t = stackalloc int[16];
        for (int i = 0; i < 4; i++)
        {
            int p0 = luma[64 * i], p1 = luma[64 * i + 16], p2 = luma[64 * i + 32], p3 = luma[64 * i + 48];
            int a = p0 + p2 << 2, d = p1 + p3 << 2, c = p1 - p3 << 2, b = p0 - p2 << 2;
            t[4 * i] = (short)(a + d + (a != 0 ? 1 : 0));
            t[4 * i + 1] = (short)(b + c);
            t[4 * i + 2] = (short)(b - c);
            t[4 * i + 3] = (short)(a - d);
        }
        Vector128<int> r0 = Vector128.Create(t), r1 = Vector128.Create(t[4..]), r2 = Vector128.Create(t[8..]), r3 = Vector128.Create(t[12..]);
        Vector128<int> va = r0 + r2, vd = r1 + r3, vc = r1 - r3, vb = r0 - r2;
        Simd.PackSs(Round(va + vd), Round(vb + vc)).CopyTo(output);
        Simd.PackSs(Round(vb - vc), Round(va - vd)).CopyTo(output[8..]);
    }

    /// <summary>Adds one to negative values, then rounds the division by 8.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Round(Vector128<int> v) => v + (v >>> 31) + Vector128.Create(3) >> 3;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> MulHigh(Vector256<short> a, Vector256<short> b)
    {
        if (Avx2.IsSupported) return Avx2.MultiplyHigh(a, b);
        return Vector256.Narrow(Vector256.WidenLower(a) * Vector256.WidenLower(b) >> 16, Vector256.WidenUpper(a) * Vector256.WidenUpper(b) >> 16);
    }

    /// <summary>One bit for every value that is not zero, in the order in which they are coded.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint NonZero(Vector256<short> v)
    {
        var zero = Vector256.Equals(v, default).AsInt16();
        var bytes = Vector128.Narrow(zero.GetLower(), zero.GetUpper()).AsByte();
        var order = Vector128.Create((byte)0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15);
        bytes = Ssse3.IsSupported ? Ssse3.Shuffle(bytes, order) : Vector128.Shuffle(bytes, order);
        return ~bytes.ExtractMostSignificantBits() & 0xffff;
    }

    /// <summary>vp8_fast_quantize_b; returns the position after the last coefficient that is not zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int QuantizeFast(ReadOnlySpan<short> coeff, Vp8QuantTables t, int table, Span<short> q, Span<short> dq)
    {
        var z = Vector256.Create(coeff);
        var sign = z >> 15;
        var x = (z ^ sign) - sign;
        var y = MulHigh(x + Vector256.Create(new ReadOnlySpan<short>(t.Round, table, 16)), Vector256.Create(new ReadOnlySpan<short>(t.QuantFast, table, 16)));
        uint bits = NonZero(y);
        y = (y ^ sign) - sign;
        y.CopyTo(q);
        (y * Vector256.Create(new ReadOnlySpan<short>(t.Dequant, table, 16))).CopyTo(dq);
        return 32 - BitOperations.LeadingZeroCount(bits);
    }

    /// <summary>vp8_regular_quantize_b: the dead zone grows with the run of zeros before a coefficient.</summary>
    public static int QuantizeRegular(ReadOnlySpan<short> coeff, Vp8QuantTables t, int table, int zbinExtra, Span<short> q, Span<short> dq)
    {
        var z = Vector256.Create(coeff);
        var sign = z >> 15;
        var x = (z ^ sign) - sign;
        var zbin = Vector256.Create(new ReadOnlySpan<short>(t.Zbin, table, 16)) + Vector256.Create((short)zbinExtra);
        var r = x + Vector256.Create(new ReadOnlySpan<short>(t.Round, table, 16));
        var y = MulHigh(MulHigh(r, Vector256.Create(new ReadOnlySpan<short>(t.Quant, table, 16))) + r, Vector256.Create(new ReadOnlySpan<short>(t.Shift, table, 16)));
        y = Vector256.AndNot(y, Vector256.LessThan(x, zbin));
        uint bits = NonZero(y);
        if (bits == 0)
        {
            Vector256<short>.Zero.CopyTo(q);
            Vector256<short>.Zero.CopyTo(dq);
            return 0;
        }
        y = (y ^ sign) - sign;
        q = q[..16];
        dq = dq[..16];
        coeff = coeff[..16];
        y.CopyTo(q);
        (y * Vector256.Create(new ReadOnlySpan<short>(t.Dequant, table, 16))).CopyTo(dq);
        var boost = new ReadOnlySpan<short>(t.RunBoost, table, 16);
        var bins = new ReadOnlySpan<short>(t.Zbin, table, 16);
        int eob = 0;
        for (; bits != 0; bits &= bits - 1)
        {
            int i = BitOperations.TrailingZeroCount(bits) & 15, run = i - eob;
            // no boost for runs of up to one
            if (run > 1)
            {
                int rc = Vp8Const.ZigZag[i];
                if (Math.Abs((int)coeff[rc]) < bins[rc] + boost[run & 15] + zbinExtra)
                {
                    q[rc] = dq[rc] = 0;
                    continue;
                }
            }
            eob = i + 1;
        }
        return eob;
    }
}
