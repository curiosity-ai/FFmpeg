// Port of the transforms of libavcodec/vp8dsp.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.Vpx;

/// <summary>Inverse transforms of VP7 and VP8. Coefficients are cleared after use.</summary>
internal static class Vp8Dsp
{
    /// <summary>vp8_luma_dc_wht: spreads the 16 second order coefficients to the DC positions of the luma blocks.</summary>
    public static void LumaDcWht(short[] block, short[] dc)
    {
        var b = block.AsSpan(0, 256);
        var d = dc.AsSpan(0, 16);
        for (int i = 0; i < 4; i++)
        {
            int t0 = d[i] + d[12 + i], t1 = d[4 + i] + d[8 + i], t2 = d[4 + i] - d[8 + i], t3 = d[i] - d[12 + i];
            d[i] = (short)(t0 + t1);
            d[4 + i] = (short)(t3 + t2);
            d[8 + i] = (short)(t0 - t1);
            d[12 + i] = (short)(t3 - t2);
        }
        for (int i = 0; i < 4; i++)
        {
            int t0 = d[i * 4] + d[i * 4 + 3] + 3, t1 = d[i * 4 + 1] + d[i * 4 + 2], t2 = d[i * 4 + 1] - d[i * 4 + 2], t3 = d[i * 4] - d[i * 4 + 3] + 3;
            b[i * 64] = (short)((t0 + t1) >> 3);
            b[i * 64 + 16] = (short)((t3 + t2) >> 3);
            b[i * 64 + 32] = (short)((t0 - t1) >> 3);
            b[i * 64 + 48] = (short)((t3 - t2) >> 3);
        }
        d.Clear();
    }

    public static void LumaDcWhtDc(short[] block, short[] dc, bool vp7)
    {
        int v = vp7 ? (23170 * (23170 * dc[0] >> 14) + 0x20000) >> 18 : (dc[0] + 3) >> 3;
        dc[0] = 0;
        for (int i = 0; i < 256; i += 16) block[i] = (short)v;
    }

    public static void LumaDcWhtVp7(short[] block, short[] dc)
    {
        Span<short> tmp = stackalloc short[16];
        Vp7Rows(dc, tmp);
        for (int i = 0; i < 4; i++)
        {
            var (a, b, c, d) = Vp7Column(tmp, i);
            block[i * 16] = (short)a;
            block[64 + i * 16] = (short)b;
            block[128 + i * 16] = (short)c;
            block[192 + i * 16] = (short)d;
        }
    }

    private static void Vp7Rows(Span<short> d, Span<short> tmp)
    {
        d = d[..16];
        for (int i = 0; i < 16; i += 4)
        {
            int a = (d[i] + d[i + 2]) * 23170, b = (d[i] - d[i + 2]) * 23170;
            int c = d[i + 1] * 12540 - d[i + 3] * 30274, e = d[i + 1] * 30274 + d[i + 3] * 12540;
            tmp[i] = (short)((a + e) >> 14);
            tmp[i + 3] = (short)((a - e) >> 14);
            tmp[i + 1] = (short)((b + c) >> 14);
            tmp[i + 2] = (short)((b - c) >> 14);
        }
        d.Clear();
    }

    private static (int, int, int, int) Vp7Column(Span<short> t, int i)
    {
        int a = (t[i] + t[i + 8]) * 23170, b = (t[i] - t[i + 8]) * 23170;
        int c = t[i + 4] * 12540 - t[i + 12] * 30274, d = t[i + 4] * 30274 + t[i + 12] * 12540;
        return ((a + d + 0x20000) >> 18, (b + c + 0x20000) >> 18, (b - c + 0x20000) >> 18, (a - d + 0x20000) >> 18);
    }

    /// <summary>vp7_idct_add.</summary>
    public static void IdctAddVp7(byte[] dst, int o, int stride, short[] block, int b)
    {
        Span<short> tmp = stackalloc short[16];
        Vp7Rows(block.AsSpan(b, 16), tmp);
        for (int i = 0; i < 4; i++)
        {
            var (r0, r1, r2, r3) = Vp7Column(tmp, i);
            Add(ref dst[o + i], r0);
            Add(ref dst[o + stride + i], r1);
            Add(ref dst[o + 2 * stride + i], r2);
            Add(ref dst[o + 3 * stride + i], r3);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(ref byte p, int v) => p = Util.MathUtil.ClipUInt8(p + v);

    /// <summary>idct_dc_add of both codecs for one block; <paramref name="dc"/> is the already scaled residual.</summary>
    public static void DcAdd(byte[] dst, int o, int stride, int dc)
    {
        var v = Vector128.Create((short)dc);
        for (int i = 0; i < 4; i++, o += stride)
        {
            var r = Simd.Widen8(Simd.Load4(dst, o)) + v;
            Simd.Store4(dst, o, Simd.PackUs(r, r));
        }
    }

    public static int Vp7Dc(int dc) => (23170 * (23170 * dc >> 14) + 0x20000) >> 18;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> MulHigh(Vector128<short> a, short m)
    {
        if (Sse2.IsSupported) return Sse2.MultiplyHigh(a, Vector128.Create(m));
        var k = Vector128.Create((int)m);
        return Vector128.Narrow(Vector128.WidenLower(a) * k >> 16, Vector128.WidenUpper(a) * k >> 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass(ref Vector128<short> r0, ref Vector128<short> r1, ref Vector128<short> r2, ref Vector128<short> r3)
    {
        const short c1 = 20091, c2 = unchecked((short)35468);
        Vector128<short> t0 = r0 + r2, t1 = r0 - r2;
        var t2 = MulHigh(r1, c2) + r1 - (MulHigh(r3, c1) + r3);
        var t3 = MulHigh(r1, c1) + r1 + MulHigh(r3, c2) + r3;
        r0 = t0 + t3;
        r1 = t1 + t2;
        r2 = t1 - t2;
        r3 = t0 - t3;
    }

    /// <summary>Transposes two 4x4 blocks held side by side.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector128<short> r0, ref Vector128<short> r1, ref Vector128<short> r2, ref Vector128<short> r3)
    {
        Vector128<int> a = Simd.ZipLow(r0, r1).AsInt32(), b = Simd.ZipLow(r2, r3).AsInt32(), c = Simd.ZipHigh(r0, r1).AsInt32(), d = Simd.ZipHigh(r2, r3).AsInt32();
        Vector128<int> u0 = Simd.ZipLow(a, b), u1 = Simd.ZipHigh(a, b), u2 = Simd.ZipLow(c, d), u3 = Simd.ZipHigh(c, d);
        r0 = Simd.Low64(u0, u2).AsInt16();
        r1 = Simd.High64(u0, u2).AsInt16();
        r2 = Simd.Low64(u1, u3).AsInt16();
        r3 = Simd.High64(u1, u3).AsInt16();
    }

    /// <summary>vp8_idct_add for two horizontally adjacent blocks (32 coefficients at <paramref name="b"/>).</summary>
    public static void IdctAdd2(byte[] dst, int o, int stride, short[] block, int b)
    {
        var s = block.AsSpan(b, 32);
        Vector128<long> a0 = Vector128.Create(s).AsInt64(), a1 = Vector128.Create(s[8..]).AsInt64(), a2 = Vector128.Create(s[16..]).AsInt64(), a3 = Vector128.Create(s[24..]).AsInt64();
        s.Clear();
        Vector128<short> r0 = Vector128.Create(a0.GetLower(), a2.GetLower()).AsInt16(), r1 = Vector128.Create(a0.GetUpper(), a2.GetUpper()).AsInt16();
        Vector128<short> r2 = Vector128.Create(a1.GetLower(), a3.GetLower()).AsInt16(), r3 = Vector128.Create(a1.GetUpper(), a3.GetUpper()).AsInt16();
        Pass(ref r0, ref r1, ref r2, ref r3);
        Transpose(ref r0, ref r1, ref r2, ref r3);
        r0 += Vector128.Create((short)4);
        Pass(ref r0, ref r1, ref r2, ref r3);
        Transpose(ref r0, ref r1, ref r2, ref r3);
        Add8(dst, o, r0);
        Add8(dst, o + stride, r1);
        Add8(dst, o + 2 * stride, r2);
        Add8(dst, o + 3 * stride, r3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add8(byte[] dst, int o, Vector128<short> r)
    {
        r = (r >> 3) + Simd.Widen8(Simd.Load8(dst, o));
        Simd.Store8(dst, o, Simd.PackUs(r, r));
    }

    /// <summary>vp8_idct_add.</summary>
    public static void IdctAdd(byte[] dst, int o, int stride, short[] block, int b)
    {
        var s = block.AsSpan(b, 16);
        Vector128<short> r0 = Vector128.Create(s), r2 = Vector128.Create(s[8..]);
        s.Clear();
        Vector128<short> r1 = Vector128.Create(r0.GetUpper(), default), r3 = Vector128.Create(r2.GetUpper(), default);
        Pass(ref r0, ref r1, ref r2, ref r3);
        Transpose4(ref r0, ref r1, ref r2, ref r3);
        r0 += Vector128.Create((short)4);
        Pass(ref r0, ref r1, ref r2, ref r3);
        Transpose4(ref r0, ref r1, ref r2, ref r3);
        Add4(dst, o, r0);
        Add4(dst, o + stride, r1);
        Add4(dst, o + 2 * stride, r2);
        Add4(dst, o + 3 * stride, r3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4(ref Vector128<short> r0, ref Vector128<short> r1, ref Vector128<short> r2, ref Vector128<short> r3)
    {
        Vector128<int> a = Simd.ZipLow(r0, r1).AsInt32(), b = Simd.ZipLow(r2, r3).AsInt32();
        Vector128<short> u0 = Simd.ZipLow(a, b).AsInt16(), u1 = Simd.ZipHigh(a, b).AsInt16();
        r0 = u0;
        r1 = Vector128.Create(u0.GetUpper(), default);
        r2 = u1;
        r3 = Vector128.Create(u1.GetUpper(), default);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add4(byte[] dst, int o, Vector128<short> r)
    {
        r = (r >> 3) + Simd.Widen8(Simd.Load4(dst, o));
        Simd.Store4(dst, o, Simd.PackUs(r, r));
    }
}
