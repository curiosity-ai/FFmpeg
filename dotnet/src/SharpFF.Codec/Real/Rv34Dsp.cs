// Port of libavcodec/rv34dsp.c, rv30dsp.c and rv40dsp.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.CPort;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.H264;
using static SharpFF.Codec.CPort.Lib;

namespace SharpFF.Codec.Real;

/// <summary>RV34DSPContext.</summary>
internal sealed class Rv34Dsp
{
    private readonly byte[] _tmp = new byte[16 * 24];

    // ---------------------------------------------------------------- transforms

    /// <summary>One pass over the rows of a 4x4 block; the result is transposed.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass(ref Vector128<int> a, ref Vector128<int> b, ref Vector128<int> c, ref Vector128<int> d, int m13, int m7, int m17, int round, int shift)
    {
        var r = Vector128.Create(round);
        var z0 = (a + c) * m13 + r;
        var z1 = (a - c) * m13 + r;
        var z2 = b * m7 - d * m17;
        var z3 = b * m17 + d * m7;
        Vector128<int> t0 = z0 + z3 >> shift, t1 = z1 + z2 >> shift, t2 = z1 - z2 >> shift, t3 = z0 - z3 >> shift;
        Simd.Transpose4(ref t0, ref t1, ref t2, ref t3);
        (a, b, c, d) = (t0, t1, t2, t3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Load(ReadOnlySpan<short> s, out Vector128<int> a, out Vector128<int> b, out Vector128<int> c, out Vector128<int> d)
    {
        var v = Vector256.Create(s);
        (a, b) = Vector128.Widen(v.GetLower());
        (c, d) = Vector128.Widen(v.GetUpper());
    }

    public void Rv34IdctAdd(HPtr<byte> dst, int stride, HPtr<short> block)
    {
        var s = block.Span(16);
        // The rows with 16 bits and saturation like the SSSE3 code of C: too large coefficients of damaged streams differ from the scalar code.
        var v = Vector256.Create<short>(s);
        s.Clear();
        Vector128<short> b0 = v.GetLower(), b1 = Swap(b0), b2 = v.GetUpper(), b3 = Swap(b2), m7 = Vector128.Create((short)7), m13 = Vector128.Create((short)13), m17 = Vector128.Create((short)17);
        Vector128<short> z0 = Vector128.AddSaturate(b0, b2) * m13, z1 = Vector128.SubtractSaturate(b0, b2) * m13;
        Vector128<short> z3 = Vector128.AddSaturate(b1 * m17, b3 * m7), z2 = Vector128.SubtractSaturate(b1 * m7, b3 * m17);
        var lo = Simd.ZipLow(Vector128.AddSaturate(z0, z3), Vector128.AddSaturate(z1, z2)).AsInt32();
        var hi = Simd.ZipLow(Vector128.SubtractSaturate(z1, z2), Vector128.SubtractSaturate(z0, z3)).AsInt32();
        var (a, b) = Vector128.Widen(Simd.ZipLow(lo, hi).AsInt16());
        var (c, d) = Vector128.Widen(Simd.ZipHigh(lo, hi).AsInt16());
        Pass(ref a, ref b, ref c, ref d, 13, 7, 17, 0x200, 10);
        byte[] p = dst.A!;
        int o = dst.O;
        Add4(p, o, a);
        Add4(p, o + stride, b);
        Add4(p, o + 2 * stride, c);
        Add4(p, o + 3 * stride, d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add4(byte[] p, int o, Vector128<int> v)
    {
        var x = Simd.Widen8(Simd.Load4(p, o)) + Simd.PackSs(v, v);
        Simd.Store4(p, o, Simd.PackUs(x, x));
    }

    public void Rv34IdctDcAdd(HPtr<byte> dst, int stride, int dc)
    {
        var v = Vector128.Create((short)(13 * 13 * dc + 0x200 >> 10));
        byte[] p = dst.A!;
        for (int i = 0, o = dst.O; i < 4; i++, o += stride)
        {
            var x = Simd.Widen8(Simd.Load4(p, o)) + v;
            Simd.Store4(p, o, Simd.PackUs(x, x));
        }
    }

    public void Rv34InvTransform(Ptr<short> block)
    {
        var s = block.Span(16);
        Load(s, out var a, out var b, out var c, out var d);
        Pass(ref a, ref b, ref c, ref d, 13, 7, 17, 0, 0);
        Pass(ref a, ref b, ref c, ref d, 39, 21, 51, 0, 11);
        Vector256.Create(Vector128.Narrow(a, b), Vector128.Narrow(c, d)).CopyTo(s);
    }

    public void Rv34InvTransformDc(Ptr<short> block) => block.Span(16).Fill((short)(13 * 13 * 3 * block[0] >> 11));

    // ---------------------------------------------------------------- luma interpolation

    /// <summary>put_pixels_tab and avg_pixels_tab; size 0 is 16x16, 1 is 8x8; dxy is x + 4 * y in quarters or thirds of a sample.</summary>
    public void Luma(bool rv30, bool avg, int size, int dxy, HPtr<byte> dst, HPtr<byte> src, int stride)
    {
        byte[] d = dst.A!, s = src.A!;
        int o = dst.O, i = src.O, n = 16 >> size;
        if (rv30)
        {
            if (dxy == 0) Copy(d, o, s, i, stride, n, avg);
            else if (dxy < 3 || dxy is 4 or 8)
            {
                bool first = dxy is 1 or 4;
                Third1D(d, o, s, i, stride, dxy < 4 ? 1 : stride, first ? 12 : 6, first ? 6 : 12, n, avg);
            }
            else if (dxy == 10) ThirdDiag(d, o, s, i, stride, n, avg);
            else Third2D(d, o, s, i, stride, (dxy & 3) == 1, dxy >> 2 == 1, n, avg);
            return;
        }
        switch (dxy)
        {
            case 0: Copy(d, o, s, i, stride, n, avg); return;
            case 2 or 8:
                if (avg) H264Qpel.Luma<Px8, H264Qpel.AvgOp>(d, o, stride, s, i, stride, n, n, dxy & 3, dxy >> 2);
                else H264Qpel.Luma<Px8, H264Qpel.Put>(d, o, stride, s, i, stride, n, n, dxy & 3, dxy >> 2);
                return;
            case 15:
                if (n == 16)
                    if (avg) HpelTab.AvgPixelsTab(0, 3, dst, src, stride, 16); else HpelTab.PutPixelsTab(0, 3, dst, src, stride, 16);
                else if (avg) HpelTab.AvgPixelsTab(1, 3, dst, src, stride, 8);
                else HpelTab.PutPixelsTab(1, 3, dst, src, stride, 8);
                return;
        }
        int x = dxy & 3, y = dxy >> 2;
        if (y == 0) Quarter(d, o, stride, s, i, stride, 1, x, n, n, avg);
        else if (x == 0) Quarter(d, o, stride, s, i, stride, stride, y, n, n, avg);
        else
        {
            Quarter(_tmp, 0, 16, s, i - 2 * stride, stride, 1, x, n, n + 5, false);
            Quarter(d, o, stride, _tmp, 32, 16, 16, y, n, n, avg);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(byte[] d, int o, Vector128<byte> v, bool avg, int n)
    {
        if (n == 16) Simd.Store16(d, o, avg ? Simd.Average(Simd.Load16(d, o), v) : v);
        else Simd.Store8(d, o, avg ? Simd.Average(Simd.Load8(d, o), v) : v);
    }

    private static void Copy(byte[] d, int o, byte[] s, int i, int stride, int n, bool avg)
    {
        for (int y = 0; y < n; y++, o += stride, i += stride) Store(d, o, n == 16 ? Simd.Load16(s, i) : Simd.Load8(s, i), avg, n);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<short> W(byte[] s, int i) => Simd.Widen16(Simd.Load16(s, i));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector128<short> N(byte[] s, int i) => Simd.Widen8(Simd.Load8(s, i));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector128<byte> Pack(Vector256<short> v) => Simd.PackUs(v.GetLower(), v.GetUpper());

    /// <summary>rv40_qpel_h/v_lowpass: filter 1, -5, c1, c2, -5, 1 in the direction of step for quarter position q.</summary>
    private static void Quarter(byte[] d, int o, int ds, byte[] s, int i, int ss, int step, int q, int w, int h, bool avg)
    {
        short c1 = (short)(q == 1 ? 52 : 20), c2 = (short)(q == 3 ? 52 : 20), rnd = (short)(q == 2 ? 16 : 32);
        int shift = q == 2 ? 5 : 6;
        if (Ssse3.IsSupported && i - 2 + (h - 1) * ss + 16 <= s.Length && (step != 1 || w == 8 || Avx2.IsSupported && i + 3 + (h - 1) * ss + 16 <= s.Length))
        {
            Vector128<short> m0 = Vector128.Create((short)(1 - 5 * 256)), m1 = Vector128.Create((short)(c1 + c2 * 256)), m2 = Vector128.Create((short)(251 + 256));
            Vector128<short> rd = Vector128.Create(rnd);
            if (step != 1) Vertical(d, o, ds, s, i, ss, m0, m1, m2, rd, shift, w, h, avg);
            else if (w == 8) Horizontal8(d, o, ds, s, i, ss, m0, m1, m2, rd, shift, h, avg);
            else Horizontal16(d, o, ds, s, i, ss, m0, m1, m2, rd, shift, h, avg);
            return;
        }
        if (w == 16)
        {
            Vector256<short> f1 = Vector256.Create(c1), f2 = Vector256.Create(c2), r = Vector256.Create(rnd), five = Vector256.Create((short)5);
            for (int y = 0; y < h; y++, o += ds, i += ss)
                Store(d, o, Pack(W(s, i - 2 * step) + W(s, i + 3 * step) - (W(s, i - step) + W(s, i + 2 * step)) * five + W(s, i) * f1 + W(s, i + step) * f2 + r >> shift), avg, 16);
        }
        else
        {
            Vector128<short> f1 = Vector128.Create(c1), f2 = Vector128.Create(c2), r = Vector128.Create(rnd), five = Vector128.Create((short)5);
            for (int y = 0; y < h; y++, o += ds, i += ss)
            {
                var v = N(s, i - 2 * step) + N(s, i + 3 * step) - (N(s, i - step) + N(s, i + 2 * step)) * five + N(s, i) * f1 + N(s, i + step) * f2 + r >> shift;
                Store(d, o, Simd.PackUs(v, v), avg, 8);
            }
        }
    }

    private static ReadOnlySpan<byte> Pairs0 => [0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8];
    private static ReadOnlySpan<byte> Pairs2 => [2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10];
    private static ReadOnlySpan<byte> Pairs4 => [4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12];

    private static void Horizontal8(byte[] d, int o, int ds, byte[] s, int i, int ss, Vector128<short> m0, Vector128<short> m1, Vector128<short> m2, Vector128<short> r, int shift, int h, bool avg)
    {
        Vector128<byte> p0 = Vector128.Create(Pairs0), p2 = Vector128.Create(Pairs2), p4 = Vector128.Create(Pairs4);
        for (i -= 2; h > 0; h--, o += ds, i += ss)
        {
            var x = Simd.Load16(s, i);
            var v = Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(x, p0), m0.AsSByte()) + Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(x, p2), m1.AsSByte())
                + Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(x, p4), m2.AsSByte()) + r >> shift;
            Store(d, o, Simd.PackUs(v, v), avg, 8);
        }
    }

    /// <summary>16 samples in two halves of 13 source samples; the second one is loaded so that it ends where the filter ends.</summary>
    private static void Horizontal16(byte[] d, int o, int ds, byte[] s, int i, int ss, Vector128<short> m0, Vector128<short> m1, Vector128<short> m2, Vector128<short> r, int shift, int h, bool avg)
    {
        Vector128<byte> p0 = Vector128.Create(Pairs0), p2 = Vector128.Create(Pairs2), p4 = Vector128.Create(Pairs4), three = Vector128.Create((byte)3);
        Vector256<byte> q0 = Vector256.Create(p0, p0 + three), q2 = Vector256.Create(p2, p2 + three), q4 = Vector256.Create(p4, p4 + three);
        Vector256<sbyte> n0 = Vector256.Create(m0, m0).AsSByte(), n1 = Vector256.Create(m1, m1).AsSByte(), n2 = Vector256.Create(m2, m2).AsSByte();
        Vector256<short> rr = Vector256.Create(r, r);
        for (i -= 2; h > 0; h--, o += ds, i += ss)
        {
            var x = Vector256.Create(Simd.Load16(s, i), Simd.Load16(s, i + 5));
            var v = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(x, q0), n0) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(x, q2), n1)
                + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(x, q4), n2) + rr >> shift;
            Store(d, o, Pack(v), avg, 16);
        }
    }

    /// <summary>The pairs of neighbouring rows slide down, so that every row is loaded and interleaved once.</summary>
    private static void Vertical(byte[] d, int o, int ds, byte[] s, int i, int ss, Vector128<short> m0, Vector128<short> m1, Vector128<short> m2, Vector128<short> r, int shift, int w, int h, bool avg)
    {
        Vector128<sbyte> n0 = m0.AsSByte(), n1 = m1.AsSByte(), n2 = m2.AsSByte();
        i -= 2 * ss;
        if (w == 8)
        {
            Vector128<byte> x0 = Simd.Load8(s, i), x1 = Simd.Load8(s, i + ss), x2 = Simd.Load8(s, i + 2 * ss), x3 = Simd.Load8(s, i + 3 * ss), x4 = Simd.Load8(s, i + 4 * ss);
            Vector128<byte> a = Simd.ZipLow(x0, x1), b = Simd.ZipLow(x1, x2), c = Simd.ZipLow(x2, x3), e = Simd.ZipLow(x3, x4);
            for (i += 5 * ss; h > 0; h--, o += ds, i += ss)
            {
                var x5 = Simd.Load8(s, i);
                var f = Simd.ZipLow(x4, x5);
                var v = Ssse3.MultiplyAddAdjacent(a, n0) + Ssse3.MultiplyAddAdjacent(c, n1) + Ssse3.MultiplyAddAdjacent(f, n2) + r >> shift;
                Store(d, o, Simd.PackUs(v, v), avg, 8);
                (a, b, c, e, x4) = (b, c, e, f, x5);
            }
            return;
        }
        {
            Vector128<byte> x0 = Simd.Load16(s, i), x1 = Simd.Load16(s, i + ss), x2 = Simd.Load16(s, i + 2 * ss), x3 = Simd.Load16(s, i + 3 * ss), x4 = Simd.Load16(s, i + 4 * ss);
            Vector128<byte> al = Simd.ZipLow(x0, x1), bl = Simd.ZipLow(x1, x2), cl = Simd.ZipLow(x2, x3), el = Simd.ZipLow(x3, x4);
            Vector128<byte> ah = Simd.ZipHigh(x0, x1), bh = Simd.ZipHigh(x1, x2), ch = Simd.ZipHigh(x2, x3), eh = Simd.ZipHigh(x3, x4);
            for (i += 5 * ss; h > 0; h--, o += ds, i += ss)
            {
                var x5 = Simd.Load16(s, i);
                Vector128<byte> fl = Simd.ZipLow(x4, x5), fh = Simd.ZipHigh(x4, x5);
                var vl = Ssse3.MultiplyAddAdjacent(al, n0) + Ssse3.MultiplyAddAdjacent(cl, n1) + Ssse3.MultiplyAddAdjacent(fl, n2) + r >> shift;
                var vh = Ssse3.MultiplyAddAdjacent(ah, n0) + Ssse3.MultiplyAddAdjacent(ch, n1) + Ssse3.MultiplyAddAdjacent(fh, n2) + r >> shift;
                Store(d, o, Simd.PackUs(vl, vh), avg, 16);
                (al, bl, cl, el) = (bl, cl, el, fl);
                (ah, bh, ch, eh) = (bh, ch, eh, fh);
                x4 = x5;
            }
        }
    }

    private static void Third1D(byte[] d, int o, byte[] s, int i, int stride, int step, int c1, int c2, int n, bool avg)
    {
        Vector256<short> f1 = Vector256.Create((short)c1), f2 = Vector256.Create((short)c2), r = Vector256.Create((short)8);
        if (n == 16)
            for (int y = 0; y < 16; y++, o += stride, i += stride)
                Store(d, o, Pack(W(s, i) * f1 + W(s, i + step) * f2 + r - W(s, i - step) - W(s, i + 2 * step) >> 4), avg, 16);
        else
            for (int y = 0; y < 8; y++, o += stride, i += stride)
            {
                var v = N(s, i) * f1.GetLower() + N(s, i + step) * f2.GetLower() + r.GetLower() - N(s, i - step) - N(s, i + 2 * step) >> 4;
                Store(d, o, Simd.PackUs(v, v), avg, 8);
            }
    }

    /// <summary>rv30_tpel_hv, hhv and hvv: the kernel is the product of two third sample filters.</summary>
    private static void Third2D(byte[] d, int o, byte[] s, int i, int stride, bool xFirst, bool yFirst, int n, bool avg)
    {
        Vector128<short> c0 = Vector128.Create((short)(xFirst ? 12 : 6)), c1 = Vector128.Create((short)(xFirst ? 6 : 12));
        int v0 = yFirst ? 12 : 6, v1 = yFirst ? 6 : 12;
        var r = Vector256.Create(128);
        for (int x = 0; x < n; x += 8)
        {
            int p = i + x, q = o + x;
            Vector256<int> a = Row(s, p - stride, c0, c1), b = Row(s, p, c0, c1), c = Row(s, p + stride, c0, c1);
            for (int y = 0; y < n; y++, q += stride)
            {
                var e = Row(s, p + (y + 2) * stride, c0, c1);
                var v = b * v0 + c * v1 - a - e + r >> 8;
                var t = Vector128.Narrow(v.GetLower(), v.GetUpper());
                Store(d, q, Simd.PackUs(t, t), avg, 8);
                (a, b, c) = (b, c, e);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Row(byte[] s, int i, Vector128<short> c0, Vector128<short> c1)
        {
            var v = N(s, i) * c0 + N(s, i + 1) * c1 - N(s, i - 1) - N(s, i + 2);
            var (l, h) = Vector128.Widen(v);
            return Vector256.Create(l, h);
        }
    }

    /// <summary>rv30_tpel_hhvv: the kernel is the product of 6, 9, 1 with itself.</summary>
    private static void ThirdDiag(byte[] d, int o, byte[] s, int i, int stride, int n, bool avg)
    {
        for (int x = 0; x < n; x += 8)
        {
            int p = i + x, q = o + x;
            Vector128<ushort> a = Row(s, p), b = Row(s, p + stride);
            for (int y = 0; y < n; y++, q += stride)
            {
                var c = Row(s, p + (y + 2) * stride);
                var v = (a * 6 + b * 9 + c + Vector128.Create((ushort)128) >>> 8).AsInt16();
                Store(d, q, Simd.PackUs(v, v), avg, 8);
                (a, b) = (b, c);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<ushort> Row(byte[] s, int i) => (N(s, i) * 6 + N(s, i + 1) * 9 + N(s, i + 2)).AsUInt16();
    }

    // ---------------------------------------------------------------- chroma

    private static ReadOnlySpan<byte> Bias => [0, 16, 32, 16, 32, 28, 32, 28, 0, 32, 16, 32, 32, 28, 32, 28];

    public static void Chroma(bool rv30, bool avg, int size, HPtr<byte> dst, HPtr<byte> src, int stride, int h, int x, int y) =>
        H264Chroma.Mc(dst, src, stride, h, x, y, 8 >> size, rv30 ? 32 : Bias[(y >> 1) * 4 + (x >> 1)], avg);

    /// <summary>
    /// rv40_weight_func. Damaged timestamps give weights that do not fit 14 bits: the result is then the one of the SSSE3 code of C, which
    /// differs from the scalar code.
    /// </summary>
    public void Rv40WeightPixelsTab(int scaled, int size, HPtr<byte> dst, HPtr<byte> src1, HPtr<byte> src2, int w1, int w2, int stride)
    {
        if (scaled != 0) (w1, w2) = ((sbyte)w1, (sbyte)w2);
        int n = 16 >> size, o = dst.O, a = src1.O, b = src2.O;
        byte[] d = dst.A!, s1 = src1.A!, s2 = src2.A!;
        Vector128<short> f1 = Vector128.Create((short)w1), f2 = Vector128.Create((short)w2);
        if (n == 16 && Avx2.IsSupported)
        {
            Vector256<short> g1 = Vector256.Create((short)w1), g2 = Vector256.Create((short)w2);
            for (int y = 0; y < 16; y++, o += stride, a += stride, b += stride)
            {
                Vector256<short> p = W(s1, a), q = W(s2, b);
                var v = scaled != 0 ? Avx2.AddSaturate(p * g2, q * g1) : Avx2.MultiplyHigh(p << 7, g2) + Avx2.MultiplyHigh(q << 7, g1);
                Simd.Store16(d, o, Pack((v >> 4) + Vector256<short>.One >> 1));
            }
            return;
        }
        for (int x = 0; x < n; x += 8)
            for (int y = 0, t = x; y < n; y++, t += stride)
            {
                Vector128<short> p = N(s1, a + t), q = N(s2, b + t);
                var v = scaled != 0 ? Vector128.AddSaturate(p * f2, q * f1) : MulHigh(p << 7, f2) + MulHigh(q << 7, f1);
                v = (v >> 4) + Vector128<short>.One >> 1;
                Simd.Store8(d, o + t, Simd.PackUs(v, v));
            }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<short> MulHigh(Vector128<short> a, Vector128<short> b)
        {
            if (Sse2.IsSupported) return Sse2.MultiplyHigh(a, b);
            var (al, ah) = Vector128.Widen(a);
            var (bl, bh) = Vector128.Widen(b);
            return Vector128.Narrow(al * bl >> 16, ah * bh >> 16);
        }
    }

    // ---------------------------------------------------------------- RV40 loop filter; dir 0 filters horizontal edges, 1 vertical ones

    private static ReadOnlySpan<byte> DitherL => [0x40, 0x50, 0x20, 0x60, 0x30, 0x50, 0x40, 0x30, 0x50, 0x40, 0x50, 0x30, 0x60, 0x20, 0x50, 0x40];
    private static ReadOnlySpan<byte> DitherR => [0x40, 0x30, 0x60, 0x20, 0x50, 0x30, 0x30, 0x40, 0x40, 0x40, 0x50, 0x30, 0x20, 0x60, 0x30, 0x40];

    /// <summary>rv40_adaptive_loop_filter: strength decision and both filters for four samples along the edge.</summary>
    public static void Adaptive(HPtr<byte> src, int stride, int dmode, int limQ1, int limP1, int alpha, int beta, int beta2, bool chroma, bool edge, int dir)
    {
        byte[] s = src.A!;
        int o = src.O;
        Vector128<byte> c, d;
        if (dir == 0)
        {
            c = Vector128.Create(R(s, o - 4 * stride), R(s, o - 3 * stride), R(s, o - 2 * stride), R(s, o - stride)).AsByte();
            d = Vector128.Create(R(s, o), R(s, o + stride), R(s, o + 2 * stride), R(s, o + 3 * stride)).AsByte();
        }
        else
        {
            // four bytes at a time: that is how the filter across the other edges has just written them, larger loads would have to wait
            var order = Vector128.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15);
            c = Vector128.Shuffle(Vector128.Create(R(s, o - 4), R(s, o - 4 + stride), R(s, o - 4 + 2 * stride), R(s, o - 4 + 3 * stride)).AsByte(), order);
            d = Vector128.Shuffle(Vector128.Create(R(s, o), R(s, o + stride), R(s, o + 2 * stride), R(s, o + 3 * stride)).AsByte(), order);
        }
        // two lines of four samples per vector, from the outside in
        Vector128<short> p32 = Simd.Widen8(c), q01 = Simd.Widen8(d);
        Vector128<short> p10 = Vector128.WidenUpper(c).AsInt16(), q23 = Vector128.WidenUpper(d).AsInt16();
        Vector128<short> p01 = Swap(p10);
        // [p1 - p0 | q1 - q0]
        var inner = Lows(p10, Swap(q01)) - Lows(p01, q01);
        var sums = Vector128.Abs(Sum4(inner));
        bool fp1 = sums.ToScalar() < beta << 2, fq1 = sums.GetElement(1) < beta << 2;
        if (!fp1 && !fq1) return;
        int lims = (fp1 ? 1 : 0) + (fq1 ? 1 : 0) + (limQ1 + limP1 >> 1) + 1;
        bool both = fp1 && fq1;
        Vector128<short> p1 = p10, p0 = p01, q0 = q01, q1 = Swap(q01), p2 = Swap(p32), q2 = q23;
        var t = q0 - p0;
        var flag = Vector128.Abs(t) * (short)alpha >>> 7;
        if (both && edge)
        {
            sums = Vector128.Abs(Sum4(Lows(p1, q1) - Lows(p2, q2)));
            if (sums.ToScalar() < beta2 && sums.GetElement(1) < beta2)
            {
                var m = ~Vector128.Equals(t, Vector128<short>.Zero) & Vector128.LessThan(flag, Vector128.Create((short)2));
                if ((m.AsInt64().ToScalar()) == 0) return;
                Vector128<short> p3 = p32, q3 = Swap(q23), lim = Vector128.Create((short)lims) | Vector128.Equals(flag, Vector128<short>.Zero) & Vector128.Create((short)255);
                Vector128<short> dl = Dither(DitherL, dmode), dr = Dither(DitherR, dmode);
                var mid = (p1 + p0 + q0) * 26;
                var np0 = Limit(mid + (p2 + q1) * 25 + dl >>> 7, p0, lim);
                var nq0 = Limit((p0 + q0 + q1) * 26 + (p1 + q2) * 25 + dr >>> 7, q0, lim);
                var np1 = Limit((p2 + p1 + np0) * 26 + (p3 + q0) * 25 + dl >>> 7, p1, lim);
                var nq1 = Limit((nq0 + q1 + q2) * 26 + (p0 + q3) * 25 + dr >>> 7, q1, lim);
                if (!chroma)
                {
                    var half = Vector128.Create((short)64);
                    p2 = Vector128.ConditionalSelect(m, np0 * 25 + (np1 + p3) * 26 + p2 * 51 + half >>> 7, p2);
                    q2 = Vector128.ConditionalSelect(m, nq0 * 25 + (nq1 + q3) * 26 + q2 * 51 + half >>> 7, q2);
                }
                p1 = Vector128.ConditionalSelect(m, np1, p1);
                p0 = Vector128.ConditionalSelect(m, np0, p0);
                q0 = Vector128.ConditionalSelect(m, nq0, q0);
                q1 = Vector128.ConditionalSelect(m, nq1, q1);
                c = Simd.PackUs(Lows(p3, p2), Lows(p1, p0));
                d = Simd.PackUs(Lows(q0, q1), Lows(q2, q3));
                Write(s, o, stride, dir, c, d, 3);
                return;
            }
        }
        {
            var m = ~Vector128.Equals(t, Vector128<short>.Zero) & Vector128.LessThan(flag, Vector128.Create((short)(both ? 3 : 4)));
            if ((m.AsInt64().ToScalar()) == 0) return;
            if (!both) (lims, limQ1, limP1) = (lims >> 1, limQ1 >> 1, limP1 >> 1);
            t <<= 2;
            if (both) t += p1 - q1;
            var lim = Vector128.Create((short)lims);
            var diff = Vector128.Min(Vector128.Max(t + Vector128.Create((short)4) >> 3, -lim), lim) & m;
            Vector128<short> np1 = p1, nq1 = q1, b = Vector128.Create((short)beta);
            if (fp1)
            {
                var l = Vector128.Create((short)limP1);
                var e = p1 - p2;
                np1 = p1 - (Vector128.Min(Vector128.Max(p1 - p0 + e - diff >> 1, -l), l) & m & Vector128.LessThanOrEqual(Vector128.Abs(e), b));
            }
            if (fq1)
            {
                var l = Vector128.Create((short)limQ1);
                var e = q1 - q2;
                nq1 = q1 - (Vector128.Min(Vector128.Max(q1 - q0 + e + diff >> 1, -l), l) & m & Vector128.LessThanOrEqual(Vector128.Abs(e), b));
            }
            c = Simd.PackUs(p32, Lows(np1, p0 + diff));
            d = Simd.PackUs(Lows(q0 - diff, nq1), q23);
            Write(s, o, stride, dir, c, d, 2);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static uint R(byte[] s, int o) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(o, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void W4(byte[] s, int o, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(s.AsSpan(o, 4), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector128<short> Swap(Vector128<short> v) => Vector128.Shuffle(v.AsInt64(), Vector128.Create(1L, 0L)).AsInt16();
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector128<short> Lows(Vector128<short> a, Vector128<short> b) => Simd.Low64(a.AsInt32(), b.AsInt32()).AsInt16();
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector128<short> Limit(Vector128<short> v, Vector128<short> p, Vector128<short> lim) => Vector128.Min(Vector128.Max(v, p - lim), p + lim);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector128<short> Dither(ReadOnlySpan<byte> t, int mode) => Simd.Widen8(Vector128.CreateScalar(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(t.Slice(mode, 4))).AsByte());

    /// <summary>The sums of the lower and of the upper four elements.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Sum4(Vector128<short> v)
    {
        var x = Simd.MulAddPairs(v, Vector128<short>.One);
        return Vector128.Shuffle(x, Vector128.Create(0, 2, 0, 2)) + Vector128.Shuffle(x, Vector128.Create(1, 3, 1, 3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Write(byte[] s, int o, int stride, int dir, Vector128<byte> c, Vector128<byte> d, int lines)
    {
        if (dir == 0)
        {
            Vector128<uint> p = c.AsUInt32(), q = d.AsUInt32();
            if (lines == 3)
            {
                W4(s, o - 3 * stride, p.GetElement(1));
                W4(s, o + 2 * stride, q.GetElement(2));
            }
            W4(s, o - 2 * stride, p.GetElement(2));
            W4(s, o - stride, p.GetElement(3));
            W4(s, o, q.ToScalar());
            W4(s, o + stride, q.GetElement(1));
            return;
        }
        var order = Vector128.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15);
        Vector128<int> x = Vector128.Shuffle(c, order).AsInt32(), y = Vector128.Shuffle(d, order).AsInt32();
        Vector128<byte> a = Simd.ZipLow(x, y).AsByte(), b = Simd.ZipHigh(x, y).AsByte();
        Simd.Store8(s, o - 4, a);
        Simd.Store8(s, o - 4 + stride, Vector128.Shuffle(a.AsInt64(), Vector128.Create(1L, 0L)).AsByte());
        Simd.Store8(s, o - 4 + 2 * stride, b);
        Simd.Store8(s, o - 4 + 3 * stride, Vector128.Shuffle(b.AsInt64(), Vector128.Create(1L, 0L)).AsByte());
    }
}

internal static partial class RvPred
{
    /// <summary>pred16x16_plane_compat of h264pred_template.c for SVQ3 and RV40.</summary>
    internal static void Pred16x16PlaneCompat8C(HPtr<byte> dst, int stride, int svq3, int rv40)
    {
        byte[] s = dst.A!;
        int o = dst.O, src0 = o + 7 - stride, src1 = o + 8 * stride - 1, src2 = src1 - 2 * stride;
        int h = s[src0 + 1] - s[src0 - 1], v = s[src1] - s[src2];
        for (int k = 2; k <= 8; k++)
        {
            src1 += stride;
            src2 -= stride;
            h += k * (s[src0 + k] - s[src0 - k]);
            v += k * (s[src1] - s[src2]);
        }
        if (svq3 != 0) (h, v) = (5 * (v / 4) / 16, 5 * (h / 4) / 16);
        else if (rv40 != 0) (h, v) = (h + (h >> 2) >> 4, v + (v >> 2) >> 4);
        else (h, v) = (5 * h + 32 >> 6, 5 * v + 32 >> 6);
        int a = 16 * (s[src1] + s[src2 + 16] + 1) - 7 * (v + h);
        for (int j = 0; j < 16; j++, a += v, o += stride)
            for (int i = 0; i < 16; i++) s[o + i] = ClipUInt8(a + i * h >> 5);
    }

    /// <summary>pred4x4 of ff_h264_pred_init for RV40; the modes from 12 on are DIAG_DOWN_LEFT, HOR_UP and VERT_LEFT without the samples below left.</summary>
    public static void Pred4x4(int mode, HPtr<byte> dst, HPtr<byte> topRight, int stride)
    {
        switch (mode)
        {
            case H264Pred.DownLeft: Pred4x4DownLeftRv40C(dst, topRight, stride); break;
            case H264Pred.VertLeft: Pred4x4VerticalLeftRv40C(dst, topRight, stride); break;
            case H264Pred.HorUp: Pred4x4HorizontalUpRv40C(dst, topRight, stride); break;
            case 12: Pred4x4DownLeftRv40NodownC(dst, topRight, stride); break;
            case 13: Pred4x4HorizontalUpRv40NodownC(dst, topRight, stride); break;
            case 14: Pred4x4VerticalLeftRv40NodownC(dst, topRight, stride); break;
            default: H264Pred.Pred4x4<Px8>(dst.A!, dst.O, stride, mode, -1); break;
        }
    }
    public static void Pred16x16(int mode, HPtr<byte> dst, int stride)
    {
        if (mode == H264Pred.Plane8) Pred16x16PlaneRv40C(dst, stride);
        else H264Pred.Pred16x16<Px8>(dst.A!, dst.O, stride, mode);
    }
    public static void Pred8x8(int mode, HPtr<byte> dst, int stride)
    {
        switch (mode)
        {
            case H264Pred.Dc8: Pred8x8DcRv40C(dst, stride); break;
            case H264Pred.LeftDc8: Pred8x8LeftDcRv40C(dst, stride); break;
            case H264Pred.TopDc8: Pred8x8TopDcRv40C(dst, stride); break;
            default: H264Pred.PredChroma<Px8>(dst.A!, dst.O, stride, 8, mode); break;
        }
    }
}
