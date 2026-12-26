// Port of libavcodec/rv60dsp.c and of the motion compensation of rv60dec.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.CPort;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Real;

internal static partial class Rv60
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector256<int> a, ref Vector256<int> b, ref Vector256<int> c, ref Vector256<int> d, ref Vector256<int> e, ref Vector256<int> f, ref Vector256<int> g, ref Vector256<int> h)
    {
        Vector128<int> a0 = a.GetLower(), b0 = b.GetLower(), c0 = c.GetLower(), d0 = d.GetLower(), a1 = a.GetUpper(), b1 = b.GetUpper(), c1 = c.GetUpper(), d1 = d.GetUpper();
        Vector128<int> e0 = e.GetLower(), f0 = f.GetLower(), g0 = g.GetLower(), h0 = h.GetLower(), e1 = e.GetUpper(), f1 = f.GetUpper(), g1 = g.GetUpper(), h1 = h.GetUpper();
        Simd.Transpose4(ref a0, ref b0, ref c0, ref d0);
        Simd.Transpose4(ref a1, ref b1, ref c1, ref d1);
        Simd.Transpose4(ref e0, ref f0, ref g0, ref h0);
        Simd.Transpose4(ref e1, ref f1, ref g1, ref h1);
        a = Vector256.Create(a0, e0);
        b = Vector256.Create(b0, f0);
        c = Vector256.Create(c0, g0);
        d = Vector256.Create(d0, h0);
        e = Vector256.Create(a1, e1);
        f = Vector256.Create(b1, f1);
        g = Vector256.Create(c1, g1);
        h = Vector256.Create(d1, h1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass4(ref Vector128<int> a, ref Vector128<int> b, ref Vector128<int> c, ref Vector128<int> d)
    {
        var r = Vector128.Create(16);
        Vector128<int> t0 = (a + c) * 13 + r, t1 = (a - c) * 13 + r, t2 = b * 7 - d * 17, t3 = d * 7 + b * 17;
        a = t0 + t3 >> 5;
        b = t1 + t2 >> 5;
        c = t1 - t2 >> 5;
        d = t0 - t3 >> 5;
    }

    internal static void Rv60Idct4x4Add(HPtr<short> block, HPtr<byte> dst, int stride)
    {
        var v = Vector256.Create(block.Span(16));
        var (a, b) = Vector128.Widen(v.GetLower());
        var (c, d) = Vector128.Widen(v.GetUpper());
        Pass4(ref a, ref b, ref c, ref d);
        Simd.Transpose4(ref a, ref b, ref c, ref d);
        Pass4(ref a, ref b, ref c, ref d);
        Simd.Transpose4(ref a, ref b, ref c, ref d);
        byte[] p = dst.A!;
        int o = dst.O;
        Add(p, o, a);
        Add(p, o + stride, b);
        Add(p, o + 2 * stride, c);
        Add(p, o + 3 * stride, d);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Add(byte[] p, int o, Vector128<int> v)
        {
            var x = Vector128.AddSaturate(Simd.Widen8(Simd.Load4(p, o)), Simd.PackSs(v, v));
            Simd.Store4(p, o, Simd.PackUs(x, x));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass8(ref Vector256<int> a, ref Vector256<int> b, ref Vector256<int> c, ref Vector256<int> d, ref Vector256<int> e, ref Vector256<int> f, ref Vector256<int> g, ref Vector256<int> h)
    {
        var r = Vector256.Create(64);
        Vector256<int> t0 = (a + e) * 37 + r, t1 = (a - e) * 37 + r, t2 = c * 48 + g * 20, t3 = c * 20 - g * 48;
        Vector256<int> t4 = t0 + t2, t5 = t0 - t2, t6 = t1 + t3, t7 = t1 - t3;
        Vector256<int> t8 = b * 51 + d * 43 + f * 29 + h * 10, t9 = b * 43 - d * 10 - f * 51 - h * 29, ta = b * 29 - d * 51 + f * 10 + h * 43, tb = b * 10 - d * 29 + f * 43 - h * 51;
        a = t4 + t8 >> 7;
        b = t6 + t9 >> 7;
        c = t7 + ta >> 7;
        d = t5 + tb >> 7;
        e = t5 - tb >> 7;
        f = t7 - ta >> 7;
        g = t6 - t9 >> 7;
        h = t4 - t8 >> 7;
    }

    internal static void Rv60Idct8x8Add(HPtr<short> block, HPtr<byte> dst, int stride)
    {
        var s = block.Span(64);
        Vector256<int> a = L(s, 0), b = L(s, 8), c = L(s, 16), d = L(s, 24), e = L(s, 32), f = L(s, 40), g = L(s, 48), h = L(s, 56);
        Pass8(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        Transpose(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        Pass8(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        Transpose(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
        byte[] p = dst.A!;
        int o = dst.O;
        Add8(p, o, a);
        Add8(p, o + stride, b);
        Add8(p, o + 2 * stride, c);
        Add8(p, o + 3 * stride, d);
        Add8(p, o + 4 * stride, e);
        Add8(p, o + 5 * stride, f);
        Add8(p, o + 6 * stride, g);
        Add8(p, o + 7 * stride, h);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> L(ReadOnlySpan<short> s, int i)
    {
        var v = Vector128.Create(s.Slice(i, 8));
        if (Avx2.IsSupported) return Avx2.ConvertToVector256Int32(v);
        var (l, h) = Vector128.Widen(v);
        return Vector256.Create(l, h);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add8(byte[] p, int o, Vector256<int> v)
    {
        var x = Vector128.AddSaturate(Simd.Widen8(Simd.Load8(p, o)), Simd.PackSs(v.GetLower(), v.GetUpper()));
        Simd.Store8(p, o, Simd.PackUs(x, x));
    }

    /// <summary>One dimension of the 16 point transform for eight columns; the result is saturated to 16 bits as in the first pass of C.</summary>
    private static void Pass16(ReadOnlySpan<short> s, int at, Span<int> o)
    {
        s = s.Slice(at, 15 * 16 + 8);
        Vector256<int> a = L(s, 0), i = L(s, 128), e = L(s, 64), m = L(s, 192);
        Vector256<int> t0 = (a + i) * 26 + Vector256.Create(64), t1 = (a - i) * 26 + Vector256.Create(64), t2 = e * 14 - m * 34, t3 = e * 34 + m * 14;
        Vector256<int> t4 = t0 + t3, t5 = t0 - t3, t6 = t1 + t2, t7 = t1 - t2;
        Vector256<int> c = L(s, 32), g = L(s, 96), k = L(s, 160), q = L(s, 224);
        Vector256<int> u0 = c * 31 - g * 7 - k * 36 - q * 20, u1 = c * 36 + g * 31 + k * 20 + q * 7, u2 = c * 20 - g * 36 + k * 7 + q * 31, u3 = c * 7 - g * 20 + k * 31 - q * 36;
        Vector256<int> m0 = t4 + u1, m1 = t4 - u1, m2 = t5 + u3, m3 = t5 - u3, m4 = t6 + u0, m5 = t6 - u0, m6 = t7 + u2, m7 = t7 - u2;
        Vector256<int> b = L(s, 16), d = L(s, 48), f = L(s, 80), h = L(s, 112), j = L(s, 144), l = L(s, 176), n = L(s, 208), p = L(s, 240);
        o = o[..128];
        Out(o, 0, m0, b * 37 + d * 35 + f * 32 + h * 28 + j * 23 + l * 17 + n * 11 + p * 4);
        Out(o, 1, m4, b * 35 + d * 23 + f * 4 - h * 17 - j * 32 - l * 37 - n * 28 - p * 11);
        Out(o, 2, m6, b * 32 + d * 4 - f * 28 - h * 35 - j * 11 + l * 23 + n * 37 + p * 17);
        Out(o, 3, m2, b * 28 - d * 17 - f * 35 + h * 4 + j * 37 + l * 11 - n * 32 - p * 23);
        Out(o, 4, m3, b * 23 - d * 32 - f * 11 + h * 37 - j * 4 - l * 35 + n * 17 + p * 28);
        Out(o, 5, m7, b * 17 - d * 37 + f * 23 + h * 11 - j * 35 + l * 28 + n * 4 - p * 32);
        Out(o, 6, m5, b * 11 - d * 28 + f * 37 - h * 32 + j * 17 + l * 4 - n * 23 + p * 35);
        Out(o, 7, m1, b * 4 - d * 11 + f * 17 - h * 23 + j * 28 - l * 32 + n * 35 - p * 37);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Out(Span<int> o, int i, Vector256<int> m, Vector256<int> t)
        {
            (m + t >> 7).CopyTo(o.Slice(i * 8));
            (m - t >> 7).CopyTo(o.Slice(120 - i * 8));
        }
    }

    internal static void Rv60Idct16x16Add(HPtr<short> block, HPtr<byte> dst, int stride)
    {
        Stack256<short> tmpBuf = default;
        Span<short> tmp = tmpBuf;
        Stack128<int> rBuf = default;
        Span<int> r = rBuf;
        var s = block.Span(256);
        Pass16(s, 0, r);
        Turn(r, tmp, 0);
        Pass16(s, 8, r);
        Turn(r, tmp, 128);
        Pass16(tmp, 0, r);
        Add(r, dst, stride);
        Pass16(tmp, 8, r);
        Add(r, dst + 8 * stride, stride);

        // [k][x] with 16 lines of 8 columns to column x at line x of the output, saturated
        static void Turn(ReadOnlySpan<int> r, Span<short> o, int at)
        {
            for (int k = 0; k < 16; k += 8)
            {
                var t = r.Slice(k * 8, 64);
                Vector256<int> a = I(t, 0), b = I(t, 8), c = I(t, 16), d = I(t, 24), e = I(t, 32), f = I(t, 40), g = I(t, 48), h = I(t, 56);
                Transpose(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
                var q = o.Slice(at + k, 7 * 16 + 8);
                P(a).CopyTo(q);
                P(b).CopyTo(q.Slice(16));
                P(c).CopyTo(q.Slice(32));
                P(d).CopyTo(q.Slice(48));
                P(e).CopyTo(q.Slice(64));
                P(f).CopyTo(q.Slice(80));
                P(g).CopyTo(q.Slice(96));
                P(h).CopyTo(q.Slice(112));
            }
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static Vector128<short> P(Vector256<int> v) => Simd.PackSs(v.GetLower(), v.GetUpper());
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static Vector256<int> I(ReadOnlySpan<int> t, int i) => Vector256.Create(t.Slice(i, 8));
        static void Add(ReadOnlySpan<int> r, HPtr<byte> dst, int stride)
        {
            for (int k = 0; k < 16; k += 8)
            {
                var t = r.Slice(k * 8, 64);
                Vector256<int> a = I(t, 0), b = I(t, 8), c = I(t, 16), d = I(t, 24), e = I(t, 32), f = I(t, 40), g = I(t, 48), h = I(t, 56);
                Transpose(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
                byte[] p = dst.A!;
                int o = dst.O + k;
                Add8(p, o, a);
                Add8(p, o + stride, b);
                Add8(p, o + 2 * stride, c);
                Add8(p, o + 3 * stride, d);
                Add8(p, o + 4 * stride, e);
                Add8(p, o + 5 * stride, f);
                Add8(p, o + 6 * stride, g);
                Add8(p, o + 7 * stride, h);
            }
        }
    }

    // ---------------------------------------------------------------- motion compensation

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<short> W(byte[] s, int i) => Simd.Widen16(Simd.Load16(s, i));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector128<short> N(byte[] s, int i) => Simd.Widen8(Simd.Load8(s, i));

    private static void CopyBlock(byte[] d, int o, int ds, byte[] s, int i, int ss, int w, int h)
    {
        for (int y = 0; y < h; y++, o += ds, i += ss) s.AsSpan(i, w).CopyTo(d.AsSpan(o, w));
    }

    /// <summary>FILTER_BLOCK.</summary>
    private static void Filter(byte[] d, int o, int ds, byte[] s, int i, int ss, int w, int h, int pos, int step)
    {
        short c1 = (short)(pos == 1 ? 52 : 20), c2 = (short)(pos == 3 ? 52 : 20);
        int shift = pos == 2 ? 5 : 6;
        Vector256<short> f1 = Vector256.Create(c1), f2 = Vector256.Create(c2), r = Vector256.Create((short)(1 << shift - 1)), five = Vector256.Create((short)5);
        for (int y = 0; y < h; y++, o += ds, i += ss)
        {
            int x = 0;
            for (; x <= w - 16; x += 16)
            {
                int p = i + x;
                var v = W(s, p - 2 * step) + W(s, p + 3 * step) - (W(s, p - step) + W(s, p + 2 * step)) * five + W(s, p) * f1 + W(s, p + step) * f2 + r >> shift;
                Simd.Store16(d, o + x, Simd.PackUs(v));
            }
            for (; x < w; x += 8)
            {
                int p = i + x;
                var v = N(s, p - 2 * step) + N(s, p + 3 * step) - (N(s, p - step) + N(s, p + 2 * step)) * five.GetLower() + N(s, p) * f1.GetLower() + N(s, p + step) * f2.GetLower() + r.GetLower() >> shift;
                var b = Simd.PackUs(v, v);
                if (w - x >= 8) Simd.Store8(d, o + x, b);
                else Simd.Store4(d, o + x, b);
            }
        }
    }

    [ThreadStatic] private static byte[]? t_buffer;

    internal static void LumaMc(HPtr<byte> dst, int ds, HPtr<byte> src, int ss, int w, int h, int cx, int cy)
    {
        byte[] d = dst.A!, s = src.A!;
        int o = dst.O, i = src.O;
        if ((cx | cy) == 0) CopyBlock(d, o, ds, s, i, ss, w, h);
        else if (cy == 0) Filter(d, o, ds, s, i, ss, w, h, cx, 1);
        else if (cx == 0) Filter(d, o, ds, s, i, ss, w, h, cy, ss);
        else if (cx != 3 || cy != 3)
        {
            byte[] t = t_buffer ??= new byte[70 * 64 + 16];
            Filter(t, 0, 64, s, i - 2 * ss, ss, w, h + 5, cx, 1);
            Filter(d, o, ds, t, 128, 64, w, h, cy, 64);
        }
        else Bilinear(d, o, ds, s, i, ss, w, h, 1, 1, 1, 1, 2);
    }

    /// <summary>Weighted mean of the four samples around each position.</summary>
    private static void Bilinear(byte[] d, int o, int ds, byte[] s, int i, int ss, int w, int h, int a, int b, int c, int e, int shift)
    {
        Vector128<short> va = Vector128.Create((short)a), vb = Vector128.Create((short)b), vc = Vector128.Create((short)c), ve = Vector128.Create((short)e), r = Vector128.Create((short)(1 << shift - 1));
        for (int y = 0; y < h; y++, o += ds, i += ss)
        {
            int x = 0;
            for (; x <= w - 8; x += 8)
            {
                int p = i + x;
                var v = N(s, p) * va + N(s, p + 1) * vb + N(s, p + ss) * vc + N(s, p + ss + 1) * ve + r >> shift;
                Simd.Store8(d, o + x, Vector128.Narrow(v.AsUInt16(), v.AsUInt16()));
            }
            for (; x < w; x++) d[o + x] = (byte)(a * s[i + x] + b * s[i + x + 1] + c * s[i + x + ss] + e * s[i + x + ss + 1] + (1 << shift - 1) >> shift);
        }
    }

    internal static void ChromaMc(HPtr<byte> dst, int ds, HPtr<byte> src, int ss, int w, int h, int x, int y)
    {
        byte[] d = dst.A!, s = src.A!;
        int o = dst.O, i = src.O;
        if ((x | y) == 0)
        {
            CopyBlock(d, o, ds, s, i, ss, w, h);
            return;
        }
        if (x == 3 && y == 3) y = 2; // as in the original decoder
        Bilinear(d, o, ds, s, i, ss, w, h, (4 - x) * (4 - y), x * (4 - y), (4 - x) * y, x * y, 4);
    }

    internal static void AvgPlane(HPtr<byte> dst, int ds, HPtr<byte> src, int ss, int w, int h)
    {
        byte[] d = dst.A!, s = src.A!;
        int o = dst.O, i = src.O;
        for (int y = 0; y < h; y++, o += ds, i += ss)
        {
            int x = 0;
            for (; x <= w - 8; x += 8)
            {
                Vector128<byte> a = Simd.Load8(d, o + x), b = Simd.Load8(s, i + x);
                Simd.Store8(d, o + x, (a & b) + ((a ^ b) >>> 1));
            }
            for (; x < w; x++) d[o + x] = (byte)(d[o + x] + s[i + x] >> 1);
        }
    }
}
