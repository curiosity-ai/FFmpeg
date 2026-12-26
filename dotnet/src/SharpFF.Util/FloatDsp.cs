// Port of libavutil/float_dsp.c (LGPL-2.1-or-later).
using System.Numerics.Tensors;
using System.Runtime.Intrinsics;
using SharpFF.Util.Tx;

namespace SharpFF.Util;

/// <summary>AVFloatDSPContext. Lengths come from dst (or the first span); the other spans must be at least that long.</summary>
public static class FloatDsp
{
    /// <summary>vector_fmul: dst = a * b.</summary>
    public static void Mul(Span<float> dst, ReadOnlySpan<float> a, ReadOnlySpan<float> b) =>
        TensorPrimitives.Multiply(a[..dst.Length], b[..dst.Length], dst);
    /// <summary>vector_fmul_scalar: dst = src * mul.</summary>
    public static void MulScalar(Span<float> dst, ReadOnlySpan<float> src, float mul) =>
        TensorPrimitives.Multiply(src[..dst.Length], mul, dst);

    /// <summary>vector_fmac_scalar: dst += src * mul.</summary>
    public static void MacScalar(Span<float> dst, ReadOnlySpan<float> src, float mul)
    {
        src = src[..dst.Length];
        var m = Vector256.Create(mul);
        while (dst.Length >= 8)
        {
            Vector256.MultiplyAddEstimate(Vector256.Create(src), m, Vector256.Create((ReadOnlySpan<float>)dst)).CopyTo(dst);
            dst = dst[8..];
            src = src[8..];
        }
        for (int i = 0; i < dst.Length; i++) dst[i] += src[i] * mul;
    }

    /// <summary>vector_fmul_add: dst = a * b + c.</summary>
    public static void MulAdd(Span<float> dst, ReadOnlySpan<float> a, ReadOnlySpan<float> b, ReadOnlySpan<float> c)
    {
        a = a[..dst.Length];
        b = b[..dst.Length];
        c = c[..dst.Length];
        int i = 0;
        for (; i + 8 <= dst.Length; i += 8)
            Vector256.MultiplyAddEstimate(Vector256.Create(a.Slice(i, 8)), Vector256.Create(b.Slice(i, 8)), Vector256.Create(c.Slice(i, 8))).CopyTo(dst.Slice(i, 8));
        for (; i < dst.Length; i++) dst[i] = a[i] * b[i] + c[i];
    }

    /// <summary>vector_fmul_reverse: dst[i] = a[i] * b[n-1-i].</summary>
    public static void MulReverse(Span<float> dst, ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int n = dst.Length, i = 0;
        a = a[..n];
        b = b[..n];
        for (; i + 8 <= n; i += 8)
            (Vector256.Create(a.Slice(i, 8)) * TxUtil.Reverse(Vector256.Create(b.Slice(n - 8 - i, 8)))).CopyTo(dst.Slice(i, 8));
        for (; i < n; i++) dst[i] = a[i] * b[n - 1 - i];
    }

    /// <summary>
    /// vector_fmul_window: overlap-adds two half blocks of len samples with a window of 2*len into 2*len output samples.
    /// dst may alias src0 or src1 exactly like in C (dst == src0 start).
    /// </summary>
    public static void MulWindow(Span<float> dst, ReadOnlySpan<float> src0, ReadOnlySpan<float> src1, ReadOnlySpan<float> win, int len)
    {
        dst = dst[..(2 * len)];
        win = win[..(2 * len)];
        src0 = src0[..len];
        src1 = src1[..len];
        int i = 0;
        for (; i + 8 <= len; i += 8)
        {
            var s0 = Vector256.Create(src0.Slice(i, 8));
            var s1 = TxUtil.Reverse(Vector256.Create(src1.Slice(len - 8 - i, 8)));
            var wi = Vector256.Create(win.Slice(i, 8));
            var wj = TxUtil.Reverse(Vector256.Create(win.Slice(2 * len - 8 - i, 8)));
            Vector256.MultiplyAddEstimate(-s1, wi, s0 * wj).CopyTo(dst.Slice(i, 8));
            TxUtil.Reverse(Vector256.MultiplyAddEstimate(s1, wj, s0 * wi)).CopyTo(dst.Slice(2 * len - 8 - i, 8));
        }
        for (; i < len; i++)
        {
            float s0 = src0[i], s1 = src1[len - 1 - i], wi = win[i], wj = win[2 * len - 1 - i];
            dst[i] = s0 * wj - s1 * wi;
            dst[2 * len - 1 - i] = s0 * wi + s1 * wj;
        }
    }

    /// <summary>butterflies_float: (a, b) = (a + b, a - b).</summary>
    public static void Butterflies(Span<float> a, Span<float> b)
    {
        b = b[..a.Length];
        while (a.Length >= 8)
        {
            Vector256<float> x = Vector256.Create((ReadOnlySpan<float>)a), y = Vector256.Create((ReadOnlySpan<float>)b);
            (x + y).CopyTo(a);
            (x - y).CopyTo(b);
            a = a[8..];
            b = b[8..];
        }
        for (int i = 0; i < a.Length; i++) (a[i], b[i]) = (a[i] + b[i], a[i] - b[i]);
    }

    /// <summary>scalarproduct_float.</summary>
    public static float ScalarProduct(ReadOnlySpan<float> a, ReadOnlySpan<float> b) => TensorPrimitives.Dot(a, b[..a.Length]);
}
