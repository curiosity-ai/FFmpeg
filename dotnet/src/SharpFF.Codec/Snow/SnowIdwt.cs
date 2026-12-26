// Port of the inverse transforms of libavcodec/snow_dwt.c and libavcodec/x86/snowdsp_init.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.MpegEncode;

namespace SharpFF.Codec.Snow;

/// <summary>Inverse 9/7 and 5/3 wavelet transforms on 16 bit coefficients.</summary>
internal static class SnowIdwt
{
    public const int MaxDecompositions = 8;

    private struct Level
    {
        public int B0, B1, B2, B3, Y;
    }

    /// <summary>ff_spatial_idwt; type 0 is 9/7 and 1 is 5/3. temp needs 2 * width + 64 entries.</summary>
    public static void Spatial(short[] buf, short[] temp, int width, int height, int stride, int type, int levels)
    {
        Span<Level> cs = stackalloc Level[MaxDecompositions];
        for (int l = levels - 1; l >= 0; l--)
        {
            ref var c = ref cs[l];
            int h = (height >> l) - 1, s = stride << l;
            c.Y = type == 0 ? -3 : -1;
            c.B0 = SnowDwt.Mirror(c.Y - 1, h) * s;
            c.B1 = SnowDwt.Mirror(c.Y, h) * s;
            c.B2 = SnowDwt.Mirror(c.Y + 1, h) * s;
            c.B3 = SnowDwt.Mirror(c.Y + 2, h) * s;
        }
        int support = type == 1 ? 3 : 5;
        for (int y = 0; y < height; y += 4)
            for (int l = levels - 1; l >= 0; l--)
                while (cs[l].Y <= Math.Min((y >> l) + support, height >> l))
                {
                    if (type == 0) Step97(ref cs[l], buf, temp, width >> l, height >> l, stride << l);
                    else Step53(ref cs[l], buf, temp, width >> l, height >> l, stride << l);
                }
    }

    private static void Step97(ref Level c, short[] b, short[] temp, int width, int height, int stride)
    {
        int y = c.Y, b0 = c.B0, b1 = c.B1, b2 = c.B2, b3 = c.B3;
        int b4 = SnowDwt.Mirror(y + 3, height - 1) * stride, b5 = SnowDwt.Mirror(y + 4, height - 1) * stride;
        if (y > 0 && y + 4 < height)
            Vertical97(b.AsSpan(b0, width), b.AsSpan(b1, width), b.AsSpan(b2, width), b.AsSpan(b3, width), b.AsSpan(b4, width), b.AsSpan(b5, width));
        else
        {
            if ((uint)(y + 3) < (uint)height) Lift<L1>(b.AsSpan(b4, width), b.AsSpan(b3, width), b.AsSpan(b5, width));
            if ((uint)(y + 2) < (uint)height) Lift<H1>(b.AsSpan(b3, width), b.AsSpan(b2, width), b.AsSpan(b4, width));
            if ((uint)(y + 1) < (uint)height) Lift<L0>(b.AsSpan(b2, width), b.AsSpan(b1, width), b.AsSpan(b3, width));
            if ((uint)y < (uint)height) Lift<H0>(b.AsSpan(b1, width), b.AsSpan(b0, width), b.AsSpan(b2, width));
        }
        if ((uint)(y - 1) < (uint)height) Horizontal97(b.AsSpan(b0, width), temp);
        if ((uint)y < (uint)height) Horizontal97(b.AsSpan(b1, width), temp);
        (c.B0, c.B1, c.B2, c.B3, c.Y) = (b2, b3, b4, b5, y + 2);
    }

    private static void Step53(ref Level c, short[] b, short[] temp, int width, int height, int stride)
    {
        int y = c.Y, b0 = c.B0, b1 = c.B1;
        int b2 = SnowDwt.Mirror(y + 1, height - 1) * stride, b3 = SnowDwt.Mirror(y + 2, height - 1) * stride;
        if ((uint)(y + 1) < (uint)height) Lift<L53>(b.AsSpan(b2, width), b.AsSpan(b1, width), b.AsSpan(b3, width));
        if ((uint)y < (uint)height) Lift<H53>(b.AsSpan(b1, width), b.AsSpan(b0, width), b.AsSpan(b2, width));
        if ((uint)(y - 1) < (uint)height) Horizontal53(b.AsSpan(b0, width), temp);
        if ((uint)y < (uint)height) Horizontal53(b.AsSpan(b1, width), temp);
        (c.B0, c.B1, c.Y) = (b2, b3, y + 2);
    }

    // ---------------------------------------------------------------- lifting steps

    private interface IStep
    {
        static abstract Vector256<short> Do(Vector256<short> d, Vector256<short> a, Vector256<short> c);
        static abstract short Do(int d, int a, int c);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> MulHigh(Vector256<short> a, short m)
    {
        if (Avx2.IsSupported) return Avx2.MultiplyHigh(a, Vector256.Create(m));
        var (lo, hi) = Vector256.Widen(a);
        var k = Vector256.Create((int)m);
        return Vector256.Narrow((lo * k) >> 16, (hi * k) >> 16);
    }

    /// <summary>(a + b) >> 1 without overflow.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Half(Vector256<short> a, Vector256<short> b) => (a & b) + ((a ^ b) >> 1);

    private readonly struct L1 : IStep
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<short> Do(Vector256<short> d, Vector256<short> a, Vector256<short> c) => d + MulHigh(a + c + Vector256<short>.AllBitsSet, -3 << 13);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static short Do(int d, int a, int c) => (short)(d - ((3 * (a + c) + 4) >> 3));
    }

    private readonly struct H1 : IStep
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<short> Do(Vector256<short> d, Vector256<short> a, Vector256<short> c) => d - (a + c);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static short Do(int d, int a, int c) => (short)(d - (a + c));
    }

    private readonly struct L0 : IStep
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<short> Do(Vector256<short> d, Vector256<short> a, Vector256<short> c) => d + (((Half(a + Vector256.Create((short)8), c) >> 1) + d) >> 2);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static short Do(int d, int a, int c) => (short)(d + ((a + c + 4 * d + 8) >> 4));
    }

    private readonly struct H0 : IStep
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<short> Do(Vector256<short> d, Vector256<short> a, Vector256<short> c)
        {
            var s = a + c;
            return d + s + (s >> 1);
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static short Do(int d, int a, int c) => (short)(d + ((3 * (a + c)) >> 1));
    }

    private readonly struct L53 : IStep
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<short> Do(Vector256<short> d, Vector256<short> a, Vector256<short> c)
        {
            var m = Half(a, c);
            return d - ((m >> 1) + (m & Vector256<short>.One));
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static short Do(int d, int a, int c) => (short)(d - ((a + c + 2) >> 2));
    }

    private readonly struct H53 : IStep
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<short> Do(Vector256<short> d, Vector256<short> a, Vector256<short> c) => d + Half(a, c);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static short Do(int d, int a, int c) => (short)(d + ((a + c) >> 1));
    }

    /// <summary>The horizontal variant of H53, which rounds up.</summary>
    private readonly struct H53Up : IStep
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<short> Do(Vector256<short> d, Vector256<short> a, Vector256<short> c) => d + ((a | c) - ((a ^ c) >> 1));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static short Do(int d, int a, int c) => (short)(d + ((a + c + 1) >> 1));
    }

    /// <summary>d[i] = step(d[i], a[i], c[i]).</summary>
    private static void Lift<T>(Span<short> d, ReadOnlySpan<short> a, ReadOnlySpan<short> c) where T : struct, IStep
    {
        a = a[..d.Length];
        c = c[..d.Length];
        int i = 0;
        for (; i <= d.Length - 16; i += 16)
            T.Do(Vector256.Create<short>(d.Slice(i, 16)), Vector256.Create(a.Slice(i, 16)), Vector256.Create(c.Slice(i, 16))).CopyTo(d.Slice(i, 16));
        for (; i < d.Length; i++) d[i] = T.Do(d[i], a[i], c[i]);
    }

    /// <summary>vertical_compose97i: the four steps in one pass.</summary>
    private static void Vertical97(ReadOnlySpan<short> b0, Span<short> b1, Span<short> b2, Span<short> b3, Span<short> b4, ReadOnlySpan<short> b5)
    {
        int w = b0.Length, i = 0;
        b1 = b1[..w];
        b2 = b2[..w];
        b3 = b3[..w];
        b4 = b4[..w];
        b5 = b5[..w];
        for (; i <= w - 16; i += 16)
        {
            var v3 = Vector256.Create<short>(b3.Slice(i, 16));
            var v4 = L1.Do(Vector256.Create<short>(b4.Slice(i, 16)), v3, Vector256.Create(b5.Slice(i, 16)));
            v4.CopyTo(b4.Slice(i, 16));
            var v2 = Vector256.Create<short>(b2.Slice(i, 16));
            v3 = H1.Do(v3, v2, v4);
            v3.CopyTo(b3.Slice(i, 16));
            var v1 = Vector256.Create<short>(b1.Slice(i, 16));
            v2 = L0.Do(v2, v1, v3);
            v2.CopyTo(b2.Slice(i, 16));
            H0.Do(v1, Vector256.Create(b0.Slice(i, 16)), v2).CopyTo(b1.Slice(i, 16));
        }
        for (; i < w; i++)
        {
            b4[i] = L1.Do(b4[i], b3[i], b5[i]);
            b3[i] = H1.Do(b3[i], b2[i], b4[i]);
            b2[i] = L0.Do(b2[i], b1[i], b3[i]);
            b1[i] = H0.Do(b1[i], b0[i], b2[i]);
        }
    }

    // ---------------------------------------------------------------- rows

    /// <summary>Step for the even samples: neighbours are h[i - 1] and h[i], mirrored at the ends.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Low<T>(Span<short> low, ReadOnlySpan<short> h, int width) where T : struct, IStep
    {
        int n = width >> 1;
        low[0] = T.Do(low[0], h[0], h[0]);
        if (n > 1) Lift<T>(low[1..n], h, h[1..]);
        if ((width & 1) != 0) low[n] = T.Do(low[n], h[n - 1], h[n - 1]);
    }

    /// <summary>Step for the odd samples: neighbours are low[i] and low[i + 1], mirrored at the end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void High<T>(Span<short> h, ReadOnlySpan<short> low, int width) where T : struct, IStep
    {
        int n = ((width + 1) >> 1) - 1;
        if (n > 0) Lift<T>(h[..n], low, low[1..]);
        if ((width & 1) == 0) h[n] = T.Do(h[n], low[n], low[n]);
    }

    private static void Horizontal97(Span<short> b, short[] temp)
    {
        int width = b.Length, w2 = (width + 1) >> 1;
        Span<short> low = temp.AsSpan(0, w2), h = temp.AsSpan(w2 + 16, width >> 1);
        b[..w2].CopyTo(low);
        b[w2..].CopyTo(h);
        Low<L1>(low, h, width);
        High<H1>(h, low, width);
        Low<L0>(low, h, width);
        High<H0>(h, low, width);
        Interleave(b, low, h);
    }

    private static void Horizontal53(Span<short> b, short[] temp)
    {
        int width = b.Length, w2 = (width + 1) >> 1;
        Span<short> low = temp.AsSpan(0, w2), h = temp.AsSpan(w2 + 16, width >> 1);
        b[..w2].CopyTo(low);
        b[w2..].CopyTo(h);
        Low<L53>(low, h, width);
        High<H53Up>(h, low, width);
        Interleave(b, low, h);
    }

    private static void Interleave(Span<short> b, ReadOnlySpan<short> low, ReadOnlySpan<short> h)
    {
        int n = h.Length, i = 0;
        for (; i <= n - 8; i += 8)
        {
            Vector128<short> l = Vector128.Create(low.Slice(i, 8)), x = Vector128.Create(h.Slice(i, 8));
            var d = b.Slice(2 * i, 16);
            Simd.ZipLow(l, x).CopyTo(d);
            Simd.ZipHigh(l, x).CopyTo(d[8..]);
        }
        for (; i < n; i++)
        {
            b[2 * i] = low[i];
            b[2 * i + 1] = h[i];
        }
        if ((b.Length & 1) != 0) b[^1] = low[n];
    }
}
