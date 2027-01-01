// Port of libavcodec/vp5dsp.c, vp6dsp.c, vp56dsp.h and the filters of vp6.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.CPort;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Vpx;

namespace SharpFF.Codec.Vp56;

internal static class Vp56Dsp
{
    public static void IdctPut(HPtr<byte> d, int stride, HPtr<short> b) => Vp3Dsp.Idct(d.A!, d.O, stride, b.Span(64), false);
    public static void IdctAdd(HPtr<byte> d, int stride, HPtr<short> b) => Vp3Dsp.Idct(d.A!, d.O, stride, b.Span(64), true);
    public static void Idct10Put(HPtr<byte> d, int stride, HPtr<short> b) => Vp3Dsp.Idct10(d.A!, d.O, stride, b.Span(64), false);
    public static void Idct10Add(HPtr<byte> d, int stride, HPtr<short> b) => Vp3Dsp.Idct10(d.A!, d.O, stride, b.Span(64), true);
    public static void IdctDcAdd(HPtr<byte> d, int stride, HPtr<short> b)
    {
        Vp3Dsp.DcAdd(d.A!, d.O, stride, b[0]);
        b[0] = 0;
    }

    // strides may be negative
    public static void Copy8(HPtr<byte> d, HPtr<byte> s, int stride) => Vp3Dsp.Copy8(d.A!, d.O, stride, s.A!, s.O, stride);
    public static void Copy16(HPtr<byte> d, HPtr<byte> s, int stride, int h)
    {
        for (int i = 0; i < h; i++, d += stride, s += stride) Simd.Store16(d.A!, d.O, Simd.Load16(s.A!, s.O));
    }

    public static void PutNoRndPixelsL2(HPtr<byte> d, HPtr<byte> s1, HPtr<byte> s2, int stride, int h) => Vp3Dsp.Average8(d.A!, d.O, stride, s1.A!, s1.O, s2.O, stride);

    /// <summary>Filters the vertical edge left of p, 12 rows. VP5 and VP6 (as VP3) apply the same correction.</summary>
    public static void EdgeFilterHor(HPtr<byte> p, int stride, int limit)
    {
        Vp3Dsp.FilterH(p.A!, p.O, stride, limit);
        Vp3Dsp.FilterH4(p.A!, p.O + 8 * stride, stride, limit);
    }

    /// <summary>Filters the horizontal edge above p, 12 columns.</summary>
    public static void EdgeFilterVer(HPtr<byte> p, int stride, int limit)
    {
        Vp3Dsp.FilterV(p.A!, p.O, stride, limit);
        Vp3Dsp.FilterV4(p.A!, p.O + 8, stride, limit);
    }

    public static int Variance(HPtr<byte> src, int stride)
    {
        int sum = 0, square = 0;
        for (int y = 0; y < 8; y += 2, src += 2 * stride)
        {
            var s = src.Span(7);
            for (int x = 0; x < 7; x += 2)
            {
                int v = s[x];
                sum += v;
                square += v * v;
            }
        }
        return 16 * square - sum * sum >> 8;
    }

    /// <summary>The outer weights are never positive, the inner ones never negative: adding in this order saturates only to values that clip anyway.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Filter(Vector128<short> a, Vector128<short> b, Vector128<short> c, Vector128<short> d, Vector128<short> w0, Vector128<short> w1, Vector128<short> w2, Vector128<short> w3)
    {
        var r = Vector128.Create((short)64) + a * w0 + d * w3;
        r = Vector128.AddSaturate(Vector128.AddSaturate(r, b * w1), c * w2);
        return r >> 7;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Row(byte[] s, int o) => Simd.Widen8(Simd.Load8(s, o));

    public static void FilterHv4(HPtr<byte> dst, HPtr<byte> src, int stride, int delta, HPtr<short> w)
    {
        Vector128<short> w0 = Vector128.Create(w[0]), w1 = Vector128.Create(w[1]), w2 = Vector128.Create(w[2]), w3 = Vector128.Create(w[3]);
        byte[] s = src.A!, d = dst.A!;
        int so = src.O, o = dst.O;
        for (int y = 0; y < 8; y++, so += stride, o += stride)
        {
            var r = Filter(Row(s, so - delta), Row(s, so), Row(s, so + delta), Row(s, so + 2 * delta), w0, w1, w2, w3);
            Simd.Store8(d, o, Simd.PackUs(r, r));
        }
    }

    public static void Vp6FilterDiag4(HPtr<byte> dst, HPtr<byte> src, int stride, HPtr<short> h, HPtr<short> v)
    {
        Vector128<short> w0 = Vector128.Create(h[0]), w1 = Vector128.Create(h[1]), w2 = Vector128.Create(h[2]), w3 = Vector128.Create(h[3]);
        Vector128<short> v0 = Vector128.Create(v[0]), v1 = Vector128.Create(v[1]), v2 = Vector128.Create(v[2]), v3 = Vector128.Create(v[3]);
        var (zero, max) = (Vector128<short>.Zero, Vector128.Create((short)255));
        byte[] s = src.A!, d = dst.A!;
        int so = src.O - stride, o = dst.O;
        Vector128<short> a = zero, b = zero, c = zero;
        for (int y = 0; y < 11; y++, so += stride)
        {
            var n = Vector128.Min(Vector128.Max(Filter(Row(s, so - 1), Row(s, so), Row(s, so + 1), Row(s, so + 2), w0, w1, w2, w3), zero), max);
            if (y >= 3)
            {
                var r = Filter(a, b, c, n, v0, v1, v2, v3);
                Simd.Store8(d, o, Simd.PackUs(r, r));
                o += stride;
            }
            (a, b, c) = (b, c, n);
        }
    }
}
