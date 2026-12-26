// Vertical filtering (vscale.c and the planar half of output.c).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.SwScale;

/// <summary>
/// A set of horizontally scaled lines addressed by a list of offsets. Lines are padded so that kernels may
/// process whole vectors past the visible width.
/// </summary>
internal readonly ref struct VLines(ReadOnlySpan<short> s15, ReadOnlySpan<int> s19, ReadOnlySpan<int> offs, ReadOnlySpan<short> coefs)
{
    public readonly ReadOnlySpan<short> S15 = s15;
    public readonly ReadOnlySpan<int> S19 = s19;
    public readonly ReadOnlySpan<int> Offs = offs;
    public readonly ReadOnlySpan<short> Coefs = coefs;
    public int Count => Offs.Length;
}

internal static class Vertical
{
    public const int Pad = 64;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> CoefPair(short a, short b) => Vector256.Create((ushort)a | b << 16).AsInt16();

    /// <summary>dst[i] = ((sum(line_j[i] * coef_j) + bias) >> shift) + post, with 32-bit wrap-around arithmetic.</summary>
    public static void Sum(in VLines l, Span<int> dst, int w, int bias, int shift, int post = 0)
    {
        if (!l.S19.IsEmpty) { Sum19(l, dst, w, bias, shift, post); return; }
        var ring = l.S15;
        var offs = l.Offs;
        var coefs = l.Coefs;
        int i = 0;
        if (Avx2.IsSupported)
        {
            var vb = Vector256.Create(bias);
            var vp = Vector256.Create(post);
            for (; i < w; i += 16)
            {
                var lo = vb;
                var hi = vb;
                int j = 0;
                for (; j + 1 < offs.Length; j += 2)
                {
                    var a = Vector256.Create(ring.Slice(offs[j] + i, 16));
                    var b = Vector256.Create(ring.Slice(offs[j + 1] + i, 16));
                    var c = CoefPair(coefs[j], coefs[j + 1]);
                    lo += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), c);
                    hi += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), c);
                }
                if (j < offs.Length)
                {
                    var a = Vector256.Create(ring.Slice(offs[j] + i, 16));
                    var c = CoefPair(coefs[j], 0);
                    lo += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, Vector256<short>.Zero), c);
                    hi += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, Vector256<short>.Zero), c);
                }
                lo = (lo >> shift) + vp;
                hi = (hi >> shift) + vp;
                Avx2.Permute2x128(lo, hi, 0x20).CopyTo(dst.Slice(i));
                Avx2.Permute2x128(lo, hi, 0x31).CopyTo(dst.Slice(i + 8));
            }
            return;
        }
        for (; i < w; i++)
        {
            int v = bias;
            for (int j = 0; j < offs.Length; j++) v += ring[offs[j] + i] * coefs[j];
            dst[i] = (v >> shift) + post;
        }
    }

    private static void Sum19(in VLines l, Span<int> dst, int w, int bias, int shift, int post)
    {
        var ring = l.S19;
        var offs = l.Offs;
        var coefs = l.Coefs;
        int i = 0;
        var (vb, vp) = (Vector256.Create(bias), Vector256.Create(post));
        if (offs.Length == 1)
        {
            var l0 = ring.Slice(offs[0]);
            var c0 = Vector256.Create((int)coefs[0]);
            if (coefs[0] == 4096)
                for (; i < w; i += 8) (((vb + (Vector256.Create(l0.Slice(i, 8)) << 12)) >> shift) + vp).CopyTo(dst.Slice(i));
            for (; i < w; i += 8) (((vb + Vector256.Create(l0.Slice(i, 8)) * c0) >> shift) + vp).CopyTo(dst.Slice(i));
            return;
        }
        if (offs.Length == 4)
        {
            var l0 = ring.Slice(offs[0]);
            var l1 = ring.Slice(offs[1]);
            var l2 = ring.Slice(offs[2]);
            var l3 = ring.Slice(offs[3]);
            var (c0, c1, c2, c3) = (Vector256.Create((int)coefs[0]), Vector256.Create((int)coefs[1]), Vector256.Create((int)coefs[2]), Vector256.Create((int)coefs[3]));
            for (; i < w; i += 8)
            {
                var v = vb + Vector256.Create(l0.Slice(i, 8)) * c0 + Vector256.Create(l1.Slice(i, 8)) * c1 + Vector256.Create(l2.Slice(i, 8)) * c2 + Vector256.Create(l3.Slice(i, 8)) * c3;
                ((v >> shift) + vp).CopyTo(dst.Slice(i));
            }
            return;
        }
        for (; i < w; i += 8)
        {
            var v = vb;
            for (int j = 0; j < offs.Length; j++) v += Vector256.Create(ring.Slice(offs[j] + i, 8)) * Vector256.Create((int)coefs[j]);
            ((v >> shift) + vp).CopyTo(dst.Slice(i));
        }
    }

    /// <summary>yuv2planeX_8_c / yuv2plane1_8_c: dither is indexed with (i + dOff) &amp; 7.</summary>
    public static void Plane8(in VLines l, Span<byte> dst, int w, ReadOnlySpan<byte> dither, int dOff)
    {
        var ring = l.S15;
        var offs = l.Offs;
        var coefs = l.Coefs;
        int i = 0;
        if (Avx2.IsSupported)
        {
            Span<int> d = stackalloc int[8];
            for (int k = 0; k < 8; k++) d[k] = dither[(k + dOff) & 7];
            var d32 = Vector256.Create<int>(d);
            if (offs.Length == 1 && coefs[0] == 4096)
            {
                // the kernel overwrites past w only inside the destination span
                var vd = Avx2.Permute4x64(Avx2.PackSignedSaturate(d32, d32).AsInt64(), 0xD8).AsInt16();
                vd = Vector256.Create(vd.GetLower(), vd.GetLower());
                var line = ring.Slice(offs[0]);
                for (; i <= w - 32; i += 32)
                {
                    var a = Avx2.AddSaturate(Vector256.Create(line.Slice(i, 16)), vd) >> 7;
                    var b = Avx2.AddSaturate(Vector256.Create(line.Slice(i + 16, 16)), vd) >> 7;
                    Avx2.Permute4x64(Avx2.PackUnsignedSaturate(a, b).AsInt64(), 0xD8).AsByte().CopyTo(dst.Slice(i));
                }
                for (; i < w; i++) dst[i] = MathUtil.ClipUInt8((line[i] + dither[(i + dOff) & 7]) >> 7);
                return;
            }
            d32 <<= 12;
            var dl = Avx2.Permute2x128(d32, d32, 0x00);
            var dh = Avx2.Permute2x128(d32, d32, 0x11);
            if (Avx512BW.IsSupported && w >= 64 && offs.Length <= 12)
            {
                var o = new Plane8Out(dl, dh);
                i = Kernel512(ring, offs, coefs, dst, w, o);
            }
            else if (offs.Length == 2)
            {
                var l0 = ring.Slice(offs[0]);
                var l1 = ring.Slice(offs[1]);
                var c = CoefPair(coefs[0], coefs[1]);
                for (; i <= w - 32; i += 32)
                {
                    var x = Two(l0, l1, i, c, dl, dh);
                    var y = Two(l0, l1, i + 16, c, dl, dh);
                    Avx2.Permute4x64(Avx2.PackUnsignedSaturate(x, y).AsInt64(), 0xD8).AsByte().CopyTo(dst.Slice(i));
                }
            }
            else if (offs.Length is > 2 and <= 4) i = Kernel4(ring, offs, coefs, dst, w, dl, dh);
            else if (offs.Length is > 4 and <= 12) i = Kernel12(ring, offs, coefs, dst, w, dl, dh);
            for (; ; i += 32)
            {
                if (i > w - 32)
                {
                    // the last vector overlaps the one before; it has to start at a multiple of 8 because of the dither
                    if (w < 32 || w - i < 8) break;
                    i = (w - 32) & ~7;
                }
                Vector256<int> a0 = dl, a1 = dh, b0 = dl, b1 = dh;
                int j = 0;
                for (; j + 1 < offs.Length; j += 2)
                {
                    var p = ring.Slice(offs[j] + i, 32);
                    var q = ring.Slice(offs[j + 1] + i, 32);
                    var c = CoefPair(coefs[j], coefs[j + 1]);
                    var x = Vector256.Create(p);
                    var y = Vector256.Create(q);
                    a0 += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(x, y), c);
                    a1 += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(x, y), c);
                    x = Vector256.Create(p.Slice(16));
                    y = Vector256.Create(q.Slice(16));
                    b0 += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(x, y), c);
                    b1 += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(x, y), c);
                }
                if (j < offs.Length)
                {
                    var p = ring.Slice(offs[j] + i, 32);
                    var c = CoefPair(coefs[j], 0);
                    var x = Vector256.Create(p);
                    a0 += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(x, Vector256<short>.Zero), c);
                    a1 += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(x, Vector256<short>.Zero), c);
                    x = Vector256.Create(p.Slice(16));
                    b0 += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(x, Vector256<short>.Zero), c);
                    b1 += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(x, Vector256<short>.Zero), c);
                }
                var r = Avx2.PackUnsignedSaturate(Avx2.PackSignedSaturate(a0 >> 19, a1 >> 19), Avx2.PackSignedSaturate(b0 >> 19, b1 >> 19));
                Avx2.Permute4x64(r.AsInt64(), 0xD8).AsByte().CopyTo(dst.Slice(i));
            }
        }
        for (; i < w; i++)
        {
            int v = dither[(i + dOff) & 7] << 12;
            for (int j = 0; j < offs.Length; j++) v += ring[offs[j] + i] * coefs[j];
            dst[i] = MathUtil.ClipUInt8(v >> 19);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Two(ReadOnlySpan<short> l0, ReadOnlySpan<short> l1, int i, Vector256<short> c, Vector256<int> dl, Vector256<int> dh)
    {
        var x = Vector256.Create(l0.Slice(i, 16));
        var y = Vector256.Create(l1.Slice(i, 16));
        return Avx2.PackSignedSaturate((Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(x, y), c) + dl) >> 19, (Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(x, y), c) + dh) >> 19);
    }

    /// <summary>Up to 4 taps with the line spans and coefficient pairs held in locals.</summary>
    private static int Kernel4(ReadOnlySpan<short> ring, ReadOnlySpan<int> offs, ReadOnlySpan<short> coefs, Span<byte> dst, int w, Vector256<int> dl, Vector256<int> dh)
    {
        Span<int> o = stackalloc int[4];
        Span<short> c = stackalloc short[4];
        o.Fill(offs[0]);
        c.Clear();
        offs.CopyTo(o);
        coefs[..offs.Length].CopyTo(c);
        int n = w & ~31;
        var l0 = ring.Slice(o[0], n);
        var l1 = ring.Slice(o[1], n);
        var l2 = ring.Slice(o[2], n);
        var l3 = ring.Slice(o[3], n);
        var c0 = CoefPair(c[0], c[1]);
        var c1 = CoefPair(c[2], c[3]);
        // copies, since the JIT reloads and stores parameters that came on the stack in every iteration
        Vector256<int> bl = dl + Vector256<int>.Zero, bh = dh + Vector256<int>.Zero;
        dst = dst[..n];
        while (dst.Length >= 32)
        {
            ReadOnlySpan<short> p0 = l0[..32], p1 = l1[..32], p2 = l2[..32], p3 = l3[..32];
            Vector256<int> xl = bl, xh = bh, yl = bl, yh = bh;
            Mad(Vector256.Create(p0), Vector256.Create(p1), c0, ref xl, ref xh);
            Mad(Vector256.Create(p2), Vector256.Create(p3), c1, ref xl, ref xh);
            Mad(Vector256.Create(p0[16..]), Vector256.Create(p1[16..]), c0, ref yl, ref yh);
            Mad(Vector256.Create(p2[16..]), Vector256.Create(p3[16..]), c1, ref yl, ref yh);
            var r = Avx2.PackUnsignedSaturate(Avx2.PackSignedSaturate(xl >> 19, xh >> 19), Avx2.PackSignedSaturate(yl >> 19, yh >> 19));
            Avx2.Permute4x64(r.AsInt64(), 0xD8).AsByte().CopyTo(dst);
            dst = dst[32..];
            l0 = l0[32..];
            l1 = l1[32..];
            l2 = l2[32..];
            l3 = l3[32..];
        }
        return n;
    }

    private static int Kernel12(ReadOnlySpan<short> ring, ReadOnlySpan<int> offs, ReadOnlySpan<short> coefs, Span<byte> dst, int w, Vector256<int> dl, Vector256<int> dh) =>
        ((offs.Length + 1) >> 1) switch
        {
            3 => Kernel12<Taps6>(ring, offs, coefs, dst, w, dl, dh),
            4 => Kernel12<Taps8>(ring, offs, coefs, dst, w, dl, dh),
            _ => Kernel12<Taps12>(ring, offs, coefs, dst, w, dl, dh),
        };

    /// <summary>5 to 12 taps with the line spans and coefficient pairs held in locals.</summary>
    private static int Kernel12<TTaps>(ReadOnlySpan<short> ring, ReadOnlySpan<int> offs, ReadOnlySpan<short> coefs, Span<byte> dst, int w, Vector256<int> dl, Vector256<int> dh)
        where TTaps : struct, ITaps
    {
        Span<int> o = stackalloc int[12];
        Span<short> c = stackalloc short[12];
        o.Fill(offs[0]);
        c.Clear();
        offs.CopyTo(o);
        coefs[..offs.Length].CopyTo(c);
        int n = w & ~31;
        ReadOnlySpan<short> l0 = ring.Slice(o[0], n), l1 = ring.Slice(o[1], n), l2 = ring.Slice(o[2], n), l3 = ring.Slice(o[3], n);
        ReadOnlySpan<short> l4 = ring.Slice(o[4], n), l5 = ring.Slice(o[5], n), l6 = ring.Slice(o[6], n), l7 = ring.Slice(o[7], n);
        ReadOnlySpan<short> l8 = ring.Slice(o[8], n), l9 = ring.Slice(o[9], n), l10 = ring.Slice(o[10], n), l11 = ring.Slice(o[11], n);
        Vector256<short> c0 = CoefPair(c[0], c[1]), c1 = CoefPair(c[2], c[3]), c2 = CoefPair(c[4], c[5]), c3 = CoefPair(c[6], c[7]), c4 = CoefPair(c[8], c[9]), c5 = CoefPair(c[10], c[11]);
        for (int i = 0; i <= n - 32; i += 32)
        {
            Vector256<short> x = default, y = default;
            for (int h = 0; h < 2; h++)
            {
                int k = i + 16 * h;
                Vector256<int> lo = dl, hi = dh;
                Mad(Vector256.Create(l0.Slice(k, 16)), Vector256.Create(l1.Slice(k, 16)), c0, ref lo, ref hi);
                Mad(Vector256.Create(l2.Slice(k, 16)), Vector256.Create(l3.Slice(k, 16)), c1, ref lo, ref hi);
                Mad(Vector256.Create(l4.Slice(k, 16)), Vector256.Create(l5.Slice(k, 16)), c2, ref lo, ref hi);
                if (TTaps.Pairs > 3) Mad(Vector256.Create(l6.Slice(k, 16)), Vector256.Create(l7.Slice(k, 16)), c3, ref lo, ref hi);
                if (TTaps.Pairs > 4)
                {
                    Mad(Vector256.Create(l8.Slice(k, 16)), Vector256.Create(l9.Slice(k, 16)), c4, ref lo, ref hi);
                    Mad(Vector256.Create(l10.Slice(k, 16)), Vector256.Create(l11.Slice(k, 16)), c5, ref lo, ref hi);
                }
                x = y;
                y = Avx2.PackSignedSaturate(lo >> 19, hi >> 19);
            }
            Avx2.Permute4x64(Avx2.PackUnsignedSaturate(x, y).AsInt64(), 0xD8).AsByte().CopyTo(dst.Slice(i));
        }
        return n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Mad(Vector256<short> a, Vector256<short> b, Vector256<short> c, ref Vector256<int> lo, ref Vector256<int> hi)
    {
        lo += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), c);
        hi += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), c);
    }

    // ----- 512-bit kernels for up to 12 taps -----

    private interface ITaps { static abstract int Pairs { get; } }
    private readonly struct Taps2 : ITaps { public static int Pairs => 1; }
    private readonly struct Taps4 : ITaps { public static int Pairs => 2; }
    private readonly struct Taps6 : ITaps { public static int Pairs => 3; }
    private readonly struct Taps8 : ITaps { public static int Pairs => 4; }
    private readonly struct Taps12 : ITaps { public static int Pairs => 6; }

    /// <summary>Rounds and stores the sums of 64 samples in unpack order.</summary>
    private interface IOut
    {
        int BytesPerSample { get; }
        Vector512<int> Low { get; }
        Vector512<int> High { get; }
        void Store(Vector512<int> a, Vector512<int> b, Vector512<int> c, Vector512<int> d, Span<byte> dst);
    }

    private readonly struct Plane8Out(Vector256<int> dl, Vector256<int> dh) : IOut
    {
        public int BytesPerSample => 1;
        public Vector512<int> Low { get; } = Vector512.Create(dl, dl);
        public Vector512<int> High { get; } = Vector512.Create(dh, dh);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Store(Vector512<int> a, Vector512<int> b, Vector512<int> c, Vector512<int> d, Span<byte> dst)
        {
            var r = Avx512BW.PackUnsignedSaturate(Avx512BW.PackSignedSaturate(a >> 19, b >> 19), Avx512BW.PackSignedSaturate(c >> 19, d >> 19));
            Avx512F.PermuteVar8x64(r.AsInt64(), Vector512.Create(0L, 2, 4, 6, 1, 3, 5, 7)).AsByte().CopyTo(dst);
        }
    }

    private readonly struct PlaneNOut(int bias, int shift, int max, int msb) : IOut
    {
        private readonly Vector128<int> _shift = Vector128.CreateScalar(shift);
        private readonly Vector128<ushort> _msb = Vector128.CreateScalar((ushort)msb);
        private readonly Vector512<ushort> _max = Vector512.Create((ushort)max);
        public int BytesPerSample => 2;
        public Vector512<int> Low { get; } = Vector512.Create(bias);
        public Vector512<int> High => Low;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Store(Vector512<int> a, Vector512<int> b, Vector512<int> c, Vector512<int> d, Span<byte> dst)
        {
            Pack(a, b).CopyTo(dst);
            Pack(c, d).CopyTo(dst.Slice(64));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Vector512<byte> Pack(Vector512<int> a, Vector512<int> b) => Avx512BW.ShiftLeftLogical(Vector512.Min(
            Avx512BW.PackUnsignedSaturate(Avx512F.ShiftRightArithmetic(a, _shift), Avx512F.ShiftRightArithmetic(b, _shift)), _max), _msb).AsByte();
    }

    /// <summary>Returns the number of samples done, a multiple of 64.</summary>
    private static int Kernel512<TOut>(ReadOnlySpan<short> ring, ReadOnlySpan<int> offs, ReadOnlySpan<short> coefs, Span<byte> dst, int w, TOut o) where TOut : struct, IOut =>
        ((offs.Length + 1) >> 1) switch
        {
            1 => Kernel512<TOut, Taps2>(ring, offs, coefs, dst, w, o),
            2 => Kernel512<TOut, Taps4>(ring, offs, coefs, dst, w, o),
            3 => Kernel512<TOut, Taps6>(ring, offs, coefs, dst, w, o),
            4 => Kernel512<TOut, Taps8>(ring, offs, coefs, dst, w, o),
            _ => Kernel512<TOut, Taps12>(ring, offs, coefs, dst, w, o),
        };

    private static int Kernel512<TOut, TTaps>(ReadOnlySpan<short> ring, ReadOnlySpan<int> offs, ReadOnlySpan<short> coefs, Span<byte> dst, int w, TOut o)
        where TOut : struct, IOut where TTaps : struct, ITaps
    {
        Span<int> p = stackalloc int[12];
        Span<short> c = stackalloc short[12];
        p.Fill(offs[0]);
        c.Clear();
        offs.CopyTo(p);
        coefs[..offs.Length].CopyTo(c);
        int n = w & ~63;
        ReadOnlySpan<short> l0 = ring.Slice(p[0], n), l1 = ring.Slice(p[1], n), l2 = ring.Slice(p[2], n), l3 = ring.Slice(p[3], n);
        ReadOnlySpan<short> l4 = ring.Slice(p[4], n), l5 = ring.Slice(p[5], n), l6 = ring.Slice(p[6], n), l7 = ring.Slice(p[7], n);
        ReadOnlySpan<short> l8 = ring.Slice(p[8], n), l9 = ring.Slice(p[9], n), l10 = ring.Slice(p[10], n), l11 = ring.Slice(p[11], n);
        Vector512<short> c0 = Pair(c), c1 = Pair(c[2..]), c2 = Pair(c[4..]), c3 = Pair(c[6..]), c4 = Pair(c[8..]), c5 = Pair(c[10..]);
        var (bl, bh) = (o.Low, o.High);
        for (int i = 0; i <= n - 64; i += 64)
        {
            Vector512<int> xl = bl, xh = bh, yl = bl, yh = bh;
            Mad(l0, l1, i, c0, ref xl, ref xh, ref yl, ref yh);
            if (TTaps.Pairs > 1) Mad(l2, l3, i, c1, ref xl, ref xh, ref yl, ref yh);
            if (TTaps.Pairs > 2) Mad(l4, l5, i, c2, ref xl, ref xh, ref yl, ref yh);
            if (TTaps.Pairs > 3) Mad(l6, l7, i, c3, ref xl, ref xh, ref yl, ref yh);
            if (TTaps.Pairs > 4)
            {
                Mad(l8, l9, i, c4, ref xl, ref xh, ref yl, ref yh);
                Mad(l10, l11, i, c5, ref xl, ref xh, ref yl, ref yh);
            }
            o.Store(xl, xh, yl, yh, dst.Slice(i * o.BytesPerSample));
        }
        return n;

        static Vector512<short> Pair(ReadOnlySpan<short> c) => Vector512.Create((ushort)c[0] | c[1] << 16).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Mad(ReadOnlySpan<short> a, ReadOnlySpan<short> b, int i, Vector512<short> c, ref Vector512<int> xl, ref Vector512<int> xh, ref Vector512<int> yl, ref Vector512<int> yh)
    {
        a = a.Slice(i, 64);
        b = b.Slice(i, 64);
        Vector512<short> a0 = Vector512.Create(a), b0 = Vector512.Create(b), a1 = Vector512.Create(a.Slice(32)), b1 = Vector512.Create(b.Slice(32));
        xl += Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(a0, b0), c);
        xh += Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(a0, b0), c);
        yl += Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(a1, b1), c);
        yh += Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(a1, b1), c);
    }

    /// <summary>PlaneN with up to 8 taps, little endian.</summary>
    private static int KernelN8(ReadOnlySpan<short> ring, ReadOnlySpan<int> offs, ReadOnlySpan<short> coefs, Span<byte> dst, int w, int bias, int shift, int max, int msb)
    {
        Span<int> p = stackalloc int[8];
        Span<short> c = stackalloc short[8];
        p.Fill(offs[0]);
        c.Clear();
        offs.CopyTo(p);
        coefs[..offs.Length].CopyTo(c);
        int n = w & ~15;
        ReadOnlySpan<short> l0 = ring.Slice(p[0], n), l1 = ring.Slice(p[1], n), l2 = ring.Slice(p[2], n), l3 = ring.Slice(p[3], n);
        ReadOnlySpan<short> l4 = ring.Slice(p[4], n), l5 = ring.Slice(p[5], n), l6 = ring.Slice(p[6], n), l7 = ring.Slice(p[7], n);
        var (c2, c3, many) = (CoefPair(c[4], c[5]), CoefPair(c[6], c[7]), offs.Length > 4);
        var (c0, c1, vb, vmax) = (CoefPair(c[0], c[1]), CoefPair(c[2], c[3]), Vector256.Create(bias), Vector256.Create((ushort)max));
        var (vs, vm) = (Vector128.CreateScalar(shift), Vector128.CreateScalar((ushort)msb));
        for (int i = 0; i <= n - 16; i += 16)
        {
            Vector256<int> lo = vb, hi = vb;
            Mad(Vector256.Create(l0.Slice(i, 16)), Vector256.Create(l1.Slice(i, 16)), c0, ref lo, ref hi);
            Mad(Vector256.Create(l2.Slice(i, 16)), Vector256.Create(l3.Slice(i, 16)), c1, ref lo, ref hi);
            if (many)
            {
                Mad(Vector256.Create(l4.Slice(i, 16)), Vector256.Create(l5.Slice(i, 16)), c2, ref lo, ref hi);
                Mad(Vector256.Create(l6.Slice(i, 16)), Vector256.Create(l7.Slice(i, 16)), c3, ref lo, ref hi);
            }
            var r = Vector256.Min(Avx2.PackUnsignedSaturate(Avx2.ShiftRightArithmetic(lo, vs), Avx2.ShiftRightArithmetic(hi, vs)), vmax);
            Avx2.ShiftLeftLogical(r, vm).AsByte().CopyTo(dst.Slice(2 * i));
        }
        return n;
    }

    /// <summary>yuv2planeX_{9,10,12,14}, the MSB variants and P01x luma: clip to <paramref name="bits"/>, shift left, store.</summary>
    public static void PlaneN(in VLines l, Span<byte> dst, int w, int bits, int msb, bool be)
    {
        var ring = l.S15;
        var offs = l.Offs;
        var coefs = l.Coefs;
        int i = 0, shift = 27 - bits, max = (1 << bits) - 1, bias = 1 << (shift - 1);
        if (Avx2.IsSupported)
        {
            var vmax = Vector256.Create((ushort)max);
            var swap = Pixels.Swap16Mask256;
            if (offs.Length == 1 && coefs[0] == 4096)
            {
                var line = ring.Slice(offs[0]);
                int sh = 15 - bits;
                var rnd = Vector256.Create((short)(1 << (sh - 1)));
                for (; i <= w - 16; i += 16)
                {
                    var v = Vector256.Max(Avx2.AddSaturate(Vector256.Create(line.Slice(i, 16)), rnd) >> sh, Vector256<short>.Zero).AsUInt16();
                    var r = (Vector256.Min(v, vmax) << msb).AsByte();
                    if (be) r = Avx2.Shuffle(r, swap);
                    r.CopyTo(dst.Slice(2 * i));
                }
            }
            if (i == 0 && !be && offs.Length <= 12)
            {
                if (Avx512BW.IsSupported) i = Kernel512(ring, offs, coefs, dst, w, new PlaneNOut(bias, shift, max, msb));
                else if (offs.Length is > 1 and <= 8) i = KernelN8(ring, offs, coefs, dst, w, bias, shift, max, msb);
            }
            var vb = Vector256.Create(bias);
            for (; i < w; i += 16)
            {
                if (i > w - 16)
                {
                    if (w < 16) break;
                    i = w - 16; // overlaps the vector before
                }
                var lo = vb;
                var hi = vb;
                int j = 0;
                for (; j + 1 < offs.Length; j += 2)
                {
                    var a = Vector256.Create(ring.Slice(offs[j] + i, 16));
                    var b = Vector256.Create(ring.Slice(offs[j + 1] + i, 16));
                    var c = CoefPair(coefs[j], coefs[j + 1]);
                    lo += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), c);
                    hi += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), c);
                }
                if (j < offs.Length)
                {
                    var a = Vector256.Create(ring.Slice(offs[j] + i, 16));
                    var c = CoefPair(coefs[j], 0);
                    lo += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, Vector256<short>.Zero), c);
                    hi += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, Vector256<short>.Zero), c);
                }
                var r = (Vector256.Min(Avx2.PackUnsignedSaturate(lo >> shift, hi >> shift), vmax) << msb).AsByte();
                if (be) r = Avx2.Shuffle(r, swap);
                r.CopyTo(dst.Slice(2 * i));
            }
        }
        for (; i < w; i++)
        {
            int v = bias;
            for (int j = 0; j < offs.Length; j++) v += ring[offs[j] + i] * coefs[j];
            v = Math.Clamp(v >> shift, 0, max) << msb;
            if (be) BinaryPrimitives.WriteUInt16BigEndian(dst[(2 * i)..], (ushort)v);
            else BinaryPrimitives.WriteUInt16LittleEndian(dst[(2 * i)..], (ushort)v);
        }
    }

    /// <summary>yuv2planeX_float_c: the 16-bit samples times 1 / 65535f.</summary>
    public static void PlaneFloat(in VLines l, Span<byte> dst, int w, bool be, Span<int> tmp)
    {
        Sum19(l, tmp, w, (1 << 14) - 0x40000000, 15, 0);
        FloatRows.ToSingle(tmp, dst, w, 0x8000, be);
    }

    /// <summary>yuv2planeX_16 / yuv2plane1_16.</summary>
    public static void Plane16(in VLines l, Span<byte> dst, int w, bool be, Span<int> tmp)
    {
        Sum19(l, tmp, w, (1 << 14) - 0x40000000, 15, 0);
        int i = 0;
        if (Avx2.IsSupported)
        {
            var flip = Vector256.Create((short)-32768);
            var swap = Pixels.Swap16Mask256;
            for (; i <= w - 16; i += 16)
            {
                var v = Avx2.PackSignedSaturate(Vector256.Create<int>(tmp.Slice(i, 8)), Vector256.Create<int>(tmp.Slice(i + 8, 8)));
                var r = (Avx2.Permute4x64(v.AsInt64(), 0xD8).AsInt16() ^ flip).AsByte();
                if (be) r = Avx2.Shuffle(r, swap);
                r.CopyTo(dst.Slice(2 * i));
            }
        }
        for (; i < w; i++)
        {
            ushort v = (ushort)(0x8000 + Math.Clamp(tmp[i], -32768, 32767));
            if (be) BinaryPrimitives.WriteUInt16BigEndian(dst[(2 * i)..], v);
            else BinaryPrimitives.WriteUInt16LittleEndian(dst[(2 * i)..], v);
        }
    }
}
