// Port of libvpx vp9/encoder/vp9_pickmode.c block_yrd and vpx_dsp/{avg,quantize}.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.LibVpx;

/// <summary>Estimate of the cost of a residual from its Hadamard transform, without storing the coefficients.</summary>
internal sealed partial class Vp9Quantizer
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> MulHigh(Vector128<short> a, Vector128<short> b)
    {
        if (Sse2.IsSupported) return Sse2.MultiplyHigh(a, b);
        var (al, ah) = Vector128.Widen(a);
        var (bl, bh) = Vector128.Widen(b);
        return Vector128.Narrow((al * bl) >> 16, (ah * bh) >> 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> MulHigh(Vector256<short> a, Vector256<short> b) =>
        Avx2.IsSupported ? Avx2.MultiplyHigh(a, b) : Vector256.Create(MulHigh(a.GetLower(), b.GetLower()), MulHigh(a.GetUpper(), b.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector256<short> Low, Vector256<short> High) Zip16(Vector256<short> a, Vector256<short> b) => Avx2.IsSupported ? (Avx2.UnpackLow(a, b), Avx2.UnpackHigh(a, b))
        : (Vector256.Create(Simd.ZipLow(a.GetLower(), b.GetLower()), Simd.ZipLow(a.GetUpper(), b.GetUpper())),
            Vector256.Create(Simd.ZipHigh(a.GetLower(), b.GetLower()), Simd.ZipHigh(a.GetUpper(), b.GetUpper())));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector256<short> Low, Vector256<short> High) Zip32(Vector256<short> a, Vector256<short> b) => Avx2.IsSupported
        ? (Avx2.UnpackLow(a.AsInt32(), b.AsInt32()).AsInt16(), Avx2.UnpackHigh(a.AsInt32(), b.AsInt32()).AsInt16())
        : (Vector256.Create(Simd.ZipLow(a.GetLower().AsInt32(), b.GetLower().AsInt32()), Simd.ZipLow(a.GetUpper().AsInt32(), b.GetUpper().AsInt32())).AsInt16(),
            Vector256.Create(Simd.ZipHigh(a.GetLower().AsInt32(), b.GetLower().AsInt32()), Simd.ZipHigh(a.GetUpper().AsInt32(), b.GetUpper().AsInt32())).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector256<short> Low, Vector256<short> High) Zip64(Vector256<short> a, Vector256<short> b) => Avx2.IsSupported
        ? (Avx2.UnpackLow(a.AsInt64(), b.AsInt64()).AsInt16(), Avx2.UnpackHigh(a.AsInt64(), b.AsInt64()).AsInt16())
        : (Vector256.Create(Simd.Low64(a.GetLower().AsInt32(), b.GetLower().AsInt32()), Simd.Low64(a.GetUpper().AsInt32(), b.GetUpper().AsInt32())).AsInt16(),
            Vector256.Create(Simd.High64(a.GetLower().AsInt32(), b.GetLower().AsInt32()), Simd.High64(a.GetUpper().AsInt32(), b.GetUpper().AsInt32())).AsInt16());

    /// <summary>Transposes the 8x8 values in each half.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2, ref Vector256<short> r3, ref Vector256<short> r4, ref Vector256<short> r5,
        ref Vector256<short> r6, ref Vector256<short> r7)
    {
        var (a0, a1) = Zip16(r0, r1);
        var (a2, a3) = Zip16(r2, r3);
        var (a4, a5) = Zip16(r4, r5);
        var (a6, a7) = Zip16(r6, r7);
        var (b0, b1) = Zip32(a0, a2);
        var (b2, b3) = Zip32(a4, a6);
        var (b4, b5) = Zip32(a1, a3);
        var (b6, b7) = Zip32(a5, a7);
        (r0, r1) = Zip64(b0, b2);
        (r2, r3) = Zip64(b1, b3);
        (r4, r5) = Zip64(b4, b6);
        (r6, r7) = Zip64(b5, b7);
    }

    /// <summary>Quantizes 16 coefficients like vp9_quantize_fp and adds the levels and the squared errors.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(Vector256<short> c, Vector256<short> round, Vector256<short> quant, Vector256<short> dequant, ref Vector256<int> levels, ref Vector256<int> errors)
    {
        var a = Vector256.Abs(c);
        var q = MulHigh(Simd.AddSaturate(a, round), quant);
        levels += Simd.MulAddPairs(q, Vector256<short>.One);
        // with the signs taken off on both sides the difference is the same
        var d = a - q * dequant;
        errors += Simd.MulAddPairs(d, d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterflies(ref Vector256<short> x0, ref Vector256<short> x1, ref Vector256<short> x2, ref Vector256<short> x3, ref Vector256<short> x4, ref Vector256<short> x5,
        ref Vector256<short> x6, ref Vector256<short> x7)
    {
        Vector256<short> b0 = x0 + x1, b1 = x0 - x1, b2 = x2 + x3, b3 = x2 - x3, b4 = x4 + x5, b5 = x4 - x5, b6 = x6 + x7, b7 = x6 - x7;
        Vector256<short> c0 = b0 + b2, c1 = b1 + b3, c2 = b0 - b2, c3 = b1 - b3, c4 = b4 + b6, c5 = b5 + b7, c6 = b4 - b6, c7 = b5 - b7;
        (x0, x7, x3, x4, x2, x6, x1, x5) = (c0 + c4, c1 + c5, c2 + c6, c3 + c7, c0 - c4, c1 - c5, c2 - c6, c3 - c7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Row(ReadOnlySpan<byte> s, int i, ReadOnlySpan<byte> p, int j) =>
        Simd.Widen16(Vector128.Create(s.Slice(i, 16))) - Simd.Widen16(Vector128.Create(p.Slice(j, 16)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Row8(ReadOnlySpan<byte> s, int i, ReadOnlySpan<byte> p, int j) =>
        (Vector128.WidenLower(Vector128.CreateScalar(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(i, 8))).AsByte())
            - Vector128.WidenLower(Vector128.CreateScalar(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(p.Slice(j, 8))).AsByte())).AsInt16().ToVector256();

    /// <summary>vpx_hadamard_8x8 of the difference of two blocks, or of two such blocks side by side, one in each half.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Hadamard8(bool two, ReadOnlySpan<byte> s, int i, int ss, ReadOnlySpan<byte> p, int j, int ps, out Vector256<short> a, out Vector256<short> b, out Vector256<short> c,
        out Vector256<short> d, out Vector256<short> e, out Vector256<short> f, out Vector256<short> g, out Vector256<short> h)
    {
        if (two)
        {
            a = Row(s, i, p, j);
            b = Row(s, i += ss, p, j += ps);
            c = Row(s, i += ss, p, j += ps);
            d = Row(s, i += ss, p, j += ps);
            e = Row(s, i += ss, p, j += ps);
            f = Row(s, i += ss, p, j += ps);
            g = Row(s, i += ss, p, j += ps);
            h = Row(s, i + ss, p, j + ps);
        }
        else
        {
            a = Row8(s, i, p, j);
            b = Row8(s, i += ss, p, j += ps);
            c = Row8(s, i += ss, p, j += ps);
            d = Row8(s, i += ss, p, j += ps);
            e = Row8(s, i += ss, p, j += ps);
            f = Row8(s, i += ss, p, j += ps);
            g = Row8(s, i += ss, p, j += ps);
            h = Row8(s, i + ss, p, j + ps);
        }
        Butterflies(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        Transpose(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        Butterflies(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
    }

    /// <summary>
    /// block_yrd for one 8x8 block or two next to each other: adds the levels (vpx_satd) and the errors divided by 4 (vp9_block_error_fp) of each.
    /// </summary>
    public void Residual8x8(bool two, ReadOnlySpan<byte> s, int i, int ss, ReadOnlySpan<byte> p, int j, int ps, ref int levels, ref long error)
    {
        Hadamard8(two, s, i, ss, p, j, ps, out var a, out var b, out var c, out var d, out var e, out var f, out var g, out var h);
        Vector256<short> round = Vector256.Create(RoundFp[1]), quant = Vector256.Create(QuantFp[1]), dequant = Vector256.Create(Dequant[1]);
        Vector256<int> l = default, r = default;
        Add(a, round.WithElement(0, RoundFp[0]).WithElement(8, RoundFp[0]), quant.WithElement(0, QuantFp[0]).WithElement(8, QuantFp[0]),
            dequant.WithElement(0, Dequant[0]).WithElement(8, Dequant[0]), ref l, ref r);
        Add(b, round, quant, dequant, ref l, ref r);
        Add(c, round, quant, dequant, ref l, ref r);
        Add(d, round, quant, dequant, ref l, ref r);
        Add(e, round, quant, dequant, ref l, ref r);
        Add(f, round, quant, dequant, ref l, ref r);
        Add(g, round, quant, dequant, ref l, ref r);
        Add(h, round, quant, dequant, ref l, ref r);
        levels += Vector256.Sum(l);
        error += Vector128.Sum(r.GetLower()) >> 2;
        if (two) error += Vector128.Sum(r.GetUpper()) >> 2;
    }

    /// <summary>The second stage of vpx_hadamard_16x16 for 16 coefficients of each of the four blocks, which are in the halves of the arguments.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Combine(Vector256<short> top, Vector256<short> bottom, Vector256<short> round0, Vector256<short> quant0, Vector256<short> dequant0, Vector256<short> round,
        Vector256<short> quant, Vector256<short> dequant, ref Vector256<int> levels, ref Vector256<int> errors)
    {
        Vector256<short> left = Vector256.Create(top.GetLower(), bottom.GetLower()), right = Vector256.Create(top.GetUpper(), bottom.GetUpper());
        // b0 and b2, b1 and b3; the values of 8 bit video are below 1 << 14 before
        Vector256<short> sum = (left + right) >> 1, difference = (left - right) >> 1;
        Vector256<short> l = Vector256.Create(sum.GetLower(), difference.GetLower()), h = Vector256.Create(sum.GetUpper(), difference.GetUpper());
        Add(l + h, round0, quant0, dequant0, ref levels, ref errors);
        Add(l - h, round, quant, dequant, ref levels, ref errors);
    }

    /// <summary>block_yrd for one 16x16 block.</summary>
    public void Residual16x16(ReadOnlySpan<byte> s, int i, int ss, ReadOnlySpan<byte> p, int j, int ps, ref int levels, ref long error)
    {
        Hadamard8(true, s, i, ss, p, j, ps, out var a, out var b, out var c, out var d, out var e, out var f, out var g, out var h);
        Hadamard8(true, s, i + 8 * ss, ss, p, j + 8 * ps, ps, out var a1, out var b1, out var c1, out var d1, out var e1, out var f1, out var g1, out var h1);
        Vector256<short> round = Vector256.Create(RoundFp[1]), quant = Vector256.Create(QuantFp[1]), dequant = Vector256.Create(Dequant[1]);
        Vector256<int> l = default, r = default;
        Combine(a, a1, round.WithElement(0, RoundFp[0]), quant.WithElement(0, QuantFp[0]), dequant.WithElement(0, Dequant[0]), round, quant, dequant, ref l, ref r);
        Combine(b, b1, round, quant, dequant, round, quant, dequant, ref l, ref r);
        Combine(c, c1, round, quant, dequant, round, quant, dequant, ref l, ref r);
        Combine(d, d1, round, quant, dequant, round, quant, dequant, ref l, ref r);
        Combine(e, e1, round, quant, dequant, round, quant, dequant, ref l, ref r);
        Combine(f, f1, round, quant, dequant, round, quant, dequant, ref l, ref r);
        Combine(g, g1, round, quant, dequant, round, quant, dequant, ref l, ref r);
        Combine(h, h1, round, quant, dequant, round, quant, dequant, ref l, ref r);
        levels += Vector256.Sum(l);
        error += Vector256.Sum(r) >> 2;
    }
}
