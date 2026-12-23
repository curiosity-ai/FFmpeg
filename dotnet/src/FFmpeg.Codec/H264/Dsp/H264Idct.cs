// Port of libavcodec/h264idct_template.c and h264addpx_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.H264;

/// <summary>Inverse transforms on 32 bit coefficients. Every function clears the coefficients it used.</summary>
internal static class H264Idct
{
    public static void Add4<P>(byte[] dst, int o, int stride, int[] coef, int c) where P : struct, IPixel
    {
        var blk = coef.AsSpan(c, 16);
        blk[0] += 32;
        var r0 = Vector128.Create<int>(blk);
        var r1 = Vector128.Create<int>(blk.Slice(4, 4));
        var r2 = Vector128.Create<int>(blk.Slice(8, 4));
        var r3 = Vector128.Create<int>(blk.Slice(12, 4));
        blk.Clear();
        Butterfly4(ref r0, ref r1, ref r2, ref r3);
        Simd.Transpose4(ref r0, ref r1, ref r2, ref r3);
        Butterfly4(ref r0, ref r1, ref r2, ref r3);
        P.Store4(dst, o, P.Load4(dst, o) + (r0 >> 6));
        o += stride;
        P.Store4(dst, o, P.Load4(dst, o) + (r1 >> 6));
        o += stride;
        P.Store4(dst, o, P.Load4(dst, o) + (r2 >> 6));
        o += stride;
        P.Store4(dst, o, P.Load4(dst, o) + (r3 >> 6));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly4(ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
    {
        var z0 = r0 + r2;
        var z1 = r0 - r2;
        var z2 = (r1 >> 1) - r3;
        var z3 = r1 + (r3 >> 1);
        r0 = z0 + z3;
        r1 = z1 + z2;
        r2 = z1 - z2;
        r3 = z0 - z3;
    }

    public static void Dc4<P>(byte[] dst, int o, int stride, int[] coef, int c) where P : struct, IPixel
    {
        var dc = Vector128.Create((coef[c] + 32) >> 6);
        coef[c] = 0;
        for (int i = 0; i < 4; i++, o += stride) P.Store4(dst, o, P.Load4(dst, o) + dc);
    }

    public static void Dc8<P>(byte[] dst, int o, int stride, int[] coef, int c) where P : struct, IPixel
    {
        var dc = Vector256.Create((coef[c] + 32) >> 6);
        coef[c] = 0;
        for (int i = 0; i < 8; i++, o += stride) P.Store8(dst, o, P.Load8(dst, o) + dc);
    }

    public static void Add8<P>(byte[] dst, int o, int stride, int[] coef, int c) where P : struct, IPixel
    {
        var blk = coef.AsSpan(c, 64);
        blk[0] += 32;
        var r0 = Vector256.Create<int>(blk);
        var r1 = Vector256.Create<int>(blk.Slice(8, 8));
        var r2 = Vector256.Create<int>(blk.Slice(16, 8));
        var r3 = Vector256.Create<int>(blk.Slice(24, 8));
        var r4 = Vector256.Create<int>(blk.Slice(32, 8));
        var r5 = Vector256.Create<int>(blk.Slice(40, 8));
        var r6 = Vector256.Create<int>(blk.Slice(48, 8));
        var r7 = Vector256.Create<int>(blk.Slice(56, 8));
        blk.Clear();
        Butterfly8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Butterfly8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        P.Store8(dst, o, P.Load8(dst, o) + (r0 >> 6));
        o += stride;
        P.Store8(dst, o, P.Load8(dst, o) + (r1 >> 6));
        o += stride;
        P.Store8(dst, o, P.Load8(dst, o) + (r2 >> 6));
        o += stride;
        P.Store8(dst, o, P.Load8(dst, o) + (r3 >> 6));
        o += stride;
        P.Store8(dst, o, P.Load8(dst, o) + (r4 >> 6));
        o += stride;
        P.Store8(dst, o, P.Load8(dst, o) + (r5 >> 6));
        o += stride;
        P.Store8(dst, o, P.Load8(dst, o) + (r6 >> 6));
        o += stride;
        P.Store8(dst, o, P.Load8(dst, o) + (r7 >> 6));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly8(ref Vector256<int> r0, ref Vector256<int> r1, ref Vector256<int> r2, ref Vector256<int> r3,
        ref Vector256<int> r4, ref Vector256<int> r5, ref Vector256<int> r6, ref Vector256<int> r7)
    {
        var a0 = r0 + r4;
        var a2 = r0 - r4;
        var a4 = (r2 >> 1) - r6;
        var a6 = (r6 >> 1) + r2;
        var b0 = a0 + a6;
        var b2 = a2 + a4;
        var b4 = a2 - a4;
        var b6 = a0 - a6;
        var a1 = r5 - r3 - r7 - (r7 >> 1);
        var a3 = r1 + r7 - r3 - (r3 >> 1);
        var a5 = r7 - r1 + r5 + (r5 >> 1);
        var a7 = r3 + r5 + r1 + (r1 >> 1);
        var b1 = (a7 >> 2) + a1;
        var b3 = a3 + (a5 >> 2);
        var b5 = (a3 >> 2) - a5;
        var b7 = a7 - (a1 >> 2);
        r0 = b0 + b7;
        r7 = b0 - b7;
        r1 = b2 + b5;
        r6 = b2 - b5;
        r2 = b4 + b3;
        r5 = b4 - b3;
        r3 = b6 + b1;
        r4 = b6 - b1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8(ref Vector256<int> r0, ref Vector256<int> r1, ref Vector256<int> r2, ref Vector256<int> r3,
        ref Vector256<int> r4, ref Vector256<int> r5, ref Vector256<int> r6, ref Vector256<int> r7)
    {
        if (Avx2.IsSupported)
        {
            var t0 = Avx2.UnpackLow(r0, r1).AsInt64();
            var t1 = Avx2.UnpackHigh(r0, r1).AsInt64();
            var t2 = Avx2.UnpackLow(r2, r3).AsInt64();
            var t3 = Avx2.UnpackHigh(r2, r3).AsInt64();
            var t4 = Avx2.UnpackLow(r4, r5).AsInt64();
            var t5 = Avx2.UnpackHigh(r4, r5).AsInt64();
            var t6 = Avx2.UnpackLow(r6, r7).AsInt64();
            var t7 = Avx2.UnpackHigh(r6, r7).AsInt64();
            var u0 = Avx2.UnpackLow(t0, t2).AsInt32();
            var u1 = Avx2.UnpackHigh(t0, t2).AsInt32();
            var u2 = Avx2.UnpackLow(t1, t3).AsInt32();
            var u3 = Avx2.UnpackHigh(t1, t3).AsInt32();
            var u4 = Avx2.UnpackLow(t4, t6).AsInt32();
            var u5 = Avx2.UnpackHigh(t4, t6).AsInt32();
            var u6 = Avx2.UnpackLow(t5, t7).AsInt32();
            var u7 = Avx2.UnpackHigh(t5, t7).AsInt32();
            r0 = Avx2.Permute2x128(u0, u4, 0x20);
            r1 = Avx2.Permute2x128(u1, u5, 0x20);
            r2 = Avx2.Permute2x128(u2, u6, 0x20);
            r3 = Avx2.Permute2x128(u3, u7, 0x20);
            r4 = Avx2.Permute2x128(u0, u4, 0x31);
            r5 = Avx2.Permute2x128(u1, u5, 0x31);
            r6 = Avx2.Permute2x128(u2, u6, 0x31);
            r7 = Avx2.Permute2x128(u3, u7, 0x31);
            return;
        }
        Vector128<int> a0 = r0.GetLower(), a1 = r1.GetLower(), a2 = r2.GetLower(), a3 = r3.GetLower();
        Vector128<int> b0 = r0.GetUpper(), b1 = r1.GetUpper(), b2 = r2.GetUpper(), b3 = r3.GetUpper();
        Vector128<int> c0 = r4.GetLower(), c1 = r5.GetLower(), c2 = r6.GetLower(), c3 = r7.GetLower();
        Vector128<int> d0 = r4.GetUpper(), d1 = r5.GetUpper(), d2 = r6.GetUpper(), d3 = r7.GetUpper();
        Simd.Transpose4(ref a0, ref a1, ref a2, ref a3);
        Simd.Transpose4(ref b0, ref b1, ref b2, ref b3);
        Simd.Transpose4(ref c0, ref c1, ref c2, ref c3);
        Simd.Transpose4(ref d0, ref d1, ref d2, ref d3);
        r0 = Vector256.Create(a0, c0);
        r1 = Vector256.Create(a1, c1);
        r2 = Vector256.Create(a2, c2);
        r3 = Vector256.Create(a3, c3);
        r4 = Vector256.Create(b0, d0);
        r5 = Vector256.Create(b1, d1);
        r6 = Vector256.Create(b2, d2);
        r7 = Vector256.Create(b3, d3);
    }

    /// <summary>ff_h264_add_pixels4/8: adds the residual without clipping.</summary>
    public static void AddPixels<P>(byte[] dst, int o, int stride, int[] coef, int c, int n) where P : struct, IPixel
    {
        var blk = coef.AsSpan(c, n * n);
        for (int y = 0; y < n; y++, o += stride)
            for (int x = 0; x < n; x++)
                P.Set(dst, o + x * P.Size, P.Get(dst, o + x * P.Size) + blk[y * n + x]);
        blk.Clear();
    }

    private static int Wrap(int v, bool wide) => wide ? v : (short)v;

    /// <summary>ff_h264_luma_dc_dequant_idct: writes the DC of 16 blocks of 16 coefficients.</summary>
    public static void LumaDc(Span<int> output, ReadOnlySpan<int> input, int qmul, bool wide)
    {
        Span<int> t = stackalloc int[16];
        input = input[..16];
        output = output[..256];
        for (int i = 0; i < 16; i += 4)
        {
            int z0 = input[i] + input[i + 1], z1 = input[i] - input[i + 1], z2 = input[i + 2] - input[i + 3], z3 = input[i + 2] + input[i + 3];
            t[i] = z0 + z3;
            t[i + 1] = z0 - z3;
            t[i + 2] = z1 - z2;
            t[i + 3] = z1 + z2;
        }
        for (int i = 0; i < 4; i++)
        {
            int o = ((i & 1) * 2 + (i >> 1) * 8) * 16;
            int z0 = t[i] + t[8 + i], z1 = t[i] - t[8 + i], z2 = t[4 + i] - t[12 + i], z3 = t[4 + i] + t[12 + i];
            output[o] = Wrap(((z0 + z3) * qmul + 128) >> 8, wide);
            output[o + 16] = Wrap(((z1 + z2) * qmul + 128) >> 8, wide);
            output[o + 64] = Wrap(((z1 - z2) * qmul + 128) >> 8, wide);
            output[o + 80] = Wrap(((z0 - z3) * qmul + 128) >> 8, wide);
        }
    }

    public static void ChromaDc422(Span<int> b, int qmul, bool wide)
    {
        Span<int> t = stackalloc int[8];
        for (int i = 0; i < 4; i++)
        {
            t[2 * i] = b[32 * i] + b[32 * i + 16];
            t[2 * i + 1] = b[32 * i] - b[32 * i + 16];
        }
        for (int i = 0; i < 2; i++)
        {
            int o = i * 16;
            int z0 = t[i] + t[4 + i], z1 = t[i] - t[4 + i], z2 = t[2 + i] - t[6 + i], z3 = t[2 + i] + t[6 + i];
            b[o] = Wrap(((z0 + z3) * qmul + 128) >> 8, wide);
            b[32 + o] = Wrap(((z1 + z2) * qmul + 128) >> 8, wide);
            b[64 + o] = Wrap(((z1 - z2) * qmul + 128) >> 8, wide);
            b[96 + o] = Wrap(((z0 - z3) * qmul + 128) >> 8, wide);
        }
    }

    public static void ChromaDc(Span<int> s, int qmul, bool wide)
    {
        int a = s[0], b = s[16], c = s[32], d = s[48];
        int e = a - b;
        a += b;
        b = c - d;
        c += d;
        s[0] = Wrap(((a + c) * qmul) >> 7, wide);
        s[16] = Wrap(((e + b) * qmul) >> 7, wide);
        s[32] = Wrap(((a - c) * qmul) >> 7, wide);
        s[48] = Wrap(((e - b) * qmul) >> 7, wide);
    }
}
