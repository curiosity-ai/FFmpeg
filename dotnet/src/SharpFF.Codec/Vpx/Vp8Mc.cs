// Port of the motion compensation functions of libavcodec/vp8dsp.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Vpx;

/// <summary>Six-tap and bilinear subpixel prediction for blocks 16, 8 or 4 samples wide.</summary>
internal sealed class Vp8Mc
{
    // rows (16 + 5) of up to 16 samples, stride 16, plus room for full vector loads
    private readonly byte[] _tmp = new byte[24 * 16 + 32];

    /// <summary>Absolute filter taps for eighth positions 1-7; taps 1 and 4 are subtracted.</summary>
    private static ReadOnlySpan<byte> Filters =>
    [
        0, 6, 123, 12, 1, 0,
        2, 11, 108, 36, 8, 1,
        0, 9, 93, 50, 6, 0,
        3, 16, 77, 77, 16, 3,
        0, 6, 50, 93, 9, 0,
        1, 8, 36, 108, 11, 2,
        0, 1, 12, 123, 6, 0,
    ];

    public static void Copy(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h)
    {
        if (w == 16)
            for (; h > 0; h--, d += ds, s += ss) Simd.Store16(dst, d, Simd.Load16(src, s));
        else if (w == 8)
            for (; h > 0; h--, d += ds, s += ss) new ReadOnlySpan<byte>(src, s, 8).CopyTo(new Span<byte>(dst, d, 8));
        else
            for (; h > 0; h--, d += ds, s += ss) new ReadOnlySpan<byte>(src, s, 4).CopyTo(new Span<byte>(dst, d, 4));
    }

    /// <summary>put_vp8_epel_pixels_tab. Odd positions use four taps, even ones six.</summary>
    public void Epel(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int mx, int my)
    {
        if (my == 0)
        {
            if (mx == 0) Copy(dst, d, ds, src, s, ss, w, h);
            else Filter(dst, d, ds, src, s, ss, w, h, mx, 0);
            return;
        }
        if (mx == 0)
        {
            Filter(dst, d, ds, src, s, ss, w, h, my, ss);
            return;
        }
        int above = (my & 1) != 0 ? 1 : 2;
        Filter(_tmp, 0, 16, src, s - above * ss, ss, w, h + (above == 1 ? 3 : 5), mx, 0);
        Filter(dst, d, ds, _tmp, above * 16, 16, w, h, my, 16);
    }

    /// <param name="vs">Stride for vertical filtering, 0 for horizontal.</param>
    private static void Filter(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int m, int vs)
    {
        if (!Ssse3.IsSupported) FilterScalar(dst, d, ds, src, s, ss, w, h, m, vs == 0 ? 1 : vs);
        else if (vs == 0)
        {
            if (w == 16 && Avx2.IsSupported) H16(dst, d, ds, src, s, ss, h, m);
            else
            {
                H8(dst, d, ds, src, s, ss, w, h, m);
                if (w == 16) H8(dst, d + 8, ds, src, s + 8, ss, 8, h, m);
            }
        }
        else if (w == 16 && Avx2.IsSupported) V16(dst, d, ds, src, s, ss, h, m);
        else
        {
            V8(dst, d, ds, src, s, ss, w, h, m);
            if (w == 16) V8(dst, d + 8, ds, src, s + 8, ss, 8, h, m);
        }
    }

    private static void FilterScalar(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int m, int st)
    {
        var f = Filters.Slice((m - 1) * 6, 6);
        bool six = (m & 1) == 0;
        for (; h > 0; h--, d += ds, s += ss)
            for (int x = 0; x < w; x++)
            {
                int p = s + x, v = f[2] * src[p] - f[1] * src[p - st] + f[3] * src[p + st] - f[4] * src[p + 2 * st] + 64;
                if (six) v += f[0] * src[p - 2 * st] + f[5] * src[p + 3 * st];
                dst[d + x] = MathUtil.ClipUInt8(v >> 7);
            }
    }

    // Taps are paired so that no pmaddubsw overflows: (2, 1), (3, 4) and (0, 5). The sum saturates only where the result clips to 255 anyway.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> Pair(int m, int a, int b, bool negB)
    {
        var f = Filters.Slice((m - 1) * 6, 6);
        return Vector128.Create((short)(f[a] | (byte)(negB ? -f[b] : f[b]) << 8)).AsSByte();
    }

    private static void H16(byte[] dst, int d, int ds, byte[] src, int s, int ss, int h, int m)
    {
        var c0 = Vector256.Create(Pair(m, 2, 1, true));
        var c1 = Vector256.Create(Pair(m, 3, 4, true));
        var c2 = Vector256.Create(Pair(m, 0, 5, false));
        var round = Vector256.Create((short)256);
        var s0 = Vector256.Create(Vector128.Create((byte)2, 1, 3, 2, 4, 3, 5, 4, 6, 5, 7, 6, 8, 7, 9, 8));
        var s1 = Vector256.Create(Vector128.Create((byte)3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11));
        var s2 = Vector256.Create(Vector128.Create((byte)0, 5, 1, 6, 2, 7, 3, 8, 4, 9, 5, 10, 6, 11, 7, 12));
        bool six = (m & 1) == 0;
        for (; h > 0; h--, d += ds, s += ss)
        {
            var v = Vector256.Create(Simd.Load16(src, s - 2), Simd.Load16(src, s + 6));
            var r = Avx2.AddSaturate(Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s0), c0), Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s1), c1));
            if (six) r = Avx2.AddSaturate(r, Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s2), c2));
            r = Avx2.MultiplyHighRoundScale(r, round);
            Simd.Store16(dst, d, Sse2.PackUnsignedSaturate(r.GetLower(), r.GetUpper()));
        }
    }

    private static void H8(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int m)
    {
        Vector128<sbyte> c0 = Pair(m, 2, 1, true), c1 = Pair(m, 3, 4, true), c2 = Pair(m, 0, 5, false);
        var round = Vector128.Create((short)256);
        var s0 = Vector128.Create((byte)2, 1, 3, 2, 4, 3, 5, 4, 6, 5, 7, 6, 8, 7, 9, 8);
        var s1 = Vector128.Create((byte)3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11);
        var s2 = Vector128.Create((byte)0, 5, 1, 6, 2, 7, 3, 8, 4, 9, 5, 10, 6, 11, 7, 12);
        bool six = (m & 1) == 0;
        for (; h > 0; h--, d += ds, s += ss)
        {
            var v = Simd.Load16(src, s - 2);
            var r = Sse2.AddSaturate(Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(v, s0), c0), Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(v, s1), c1));
            if (six) r = Sse2.AddSaturate(r, Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(v, s2), c2));
            r = Ssse3.MultiplyHighRoundScale(r, round);
            var o = Sse2.PackUnsignedSaturate(r, r);
            if (w >= 8) Simd.Store8(dst, d, o); else Simd.Store4(dst, d, o);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Zip(Vector128<byte> a, Vector128<byte> b) => Vector256.Create(Sse2.UnpackLow(a, b), Sse2.UnpackHigh(a, b));

    private static void V16(byte[] dst, int d, int ds, byte[] src, int s, int ss, int h, int m)
    {
        var c0 = Vector256.Create(Pair(m, 2, 1, true));
        var c1 = Vector256.Create(Pair(m, 3, 4, true));
        var c2 = Vector256.Create(Pair(m, 0, 5, false));
        var round = Vector256.Create((short)256);
        bool six = (m & 1) == 0;
        Vector128<byte> r0 = default, r1 = Simd.Load16(src, s - ss), r2 = Simd.Load16(src, s), r3 = Simd.Load16(src, s + ss), r4 = Simd.Load16(src, s + 2 * ss);
        if (six) r0 = Simd.Load16(src, s - 2 * ss);
        for (; h > 0; h--, d += ds, s += ss)
        {
            var r = Avx2.AddSaturate(Avx2.MultiplyAddAdjacent(Zip(r2, r1), c0), Avx2.MultiplyAddAdjacent(Zip(r3, r4), c1));
            Vector128<byte> r5;
            if (six)
            {
                r5 = Simd.Load16(src, s + 3 * ss);
                r = Avx2.AddSaturate(r, Avx2.MultiplyAddAdjacent(Zip(r0, r5), c2));
            }
            else r5 = h > 1 ? Simd.Load16(src, s + 3 * ss) : default;
            r = Avx2.MultiplyHighRoundScale(r, round);
            Simd.Store16(dst, d, Sse2.PackUnsignedSaturate(r.GetLower(), r.GetUpper()));
            (r0, r1, r2, r3, r4) = (r1, r2, r3, r4, r5);
        }
    }

    private static void V8(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int m)
    {
        Vector128<sbyte> c0 = Pair(m, 2, 1, true), c1 = Pair(m, 3, 4, true), c2 = Pair(m, 0, 5, false);
        var round = Vector128.Create((short)256);
        bool six = (m & 1) == 0;
        Vector128<byte> r0 = default, r1 = Simd.Load8(src, s - ss), r2 = Simd.Load8(src, s), r3 = Simd.Load8(src, s + ss), r4 = Simd.Load8(src, s + 2 * ss);
        if (six) r0 = Simd.Load8(src, s - 2 * ss);
        for (; h > 0; h--, d += ds, s += ss)
        {
            var r = Sse2.AddSaturate(Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(r2, r1), c0), Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(r3, r4), c1));
            Vector128<byte> r5;
            if (six)
            {
                r5 = Simd.Load8(src, s + 3 * ss);
                r = Sse2.AddSaturate(r, Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(r0, r5), c2));
            }
            else r5 = h > 1 ? Simd.Load8(src, s + 3 * ss) : default;
            r = Ssse3.MultiplyHighRoundScale(r, round);
            var o = Sse2.PackUnsignedSaturate(r, r);
            if (w >= 8) Simd.Store8(dst, d, o); else Simd.Store4(dst, d, o);
            (r0, r1, r2, r3, r4) = (r1, r2, r3, r4, r5);
        }
    }

    /// <summary>put_vp8_bilinear_pixels_tab.</summary>
    public void Bilinear(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int mx, int my)
    {
        if (my == 0)
        {
            if (mx == 0) Copy(dst, d, ds, src, s, ss, w, h);
            else Bilin(dst, d, ds, src, s, ss, w, h, mx, 1);
        }
        else if (mx == 0) Bilin(dst, d, ds, src, s, ss, w, h, my, ss);
        else
        {
            Bilin(_tmp, 0, 16, src, s, ss, w, h + 1, mx, 1);
            Bilin(dst, d, ds, _tmp, 0, 16, w, h, my, 16);
        }
    }

    private static void Bilin(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int m, int step)
    {
        if (w == 16)
        {
            Vector256<short> a = Vector256.Create((short)(8 - m)), b = Vector256.Create((short)m), four = Vector256.Create((short)4);
            for (; h > 0; h--, d += ds, s += ss)
                Simd.Store16(dst, d, Simd.PackUs((Simd.Widen16(Simd.Load16(src, s)) * a + Simd.Widen16(Simd.Load16(src, s + step)) * b + four) >> 3));
        }
        else
        {
            Vector128<short> a = Vector128.Create((short)(8 - m)), b = Vector128.Create((short)m), four = Vector128.Create((short)4);
            for (; h > 0; h--, d += ds, s += ss)
            {
                var v = (Simd.Widen8(Simd.Load8(src, s)) * a + Simd.Widen8(Simd.Load8(src, s + step)) * b + four) >> 3;
                var o = Simd.PackUs(v, v);
                if (w >= 8) Simd.Store8(dst, d, o); else Simd.Store4(dst, d, o);
            }
        }
    }
}
