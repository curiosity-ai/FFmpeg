// AVX2 versions of the inter prediction in VvcDspInter.cs, port of libavcodec/vvc/inter_template.c and h26x/h2656_inter_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.CPort;
using SharpFF.Codec.Dsp;
using static SharpFF.Codec.Vvc.Vvc;

namespace SharpFF.Codec.Vvc;

/// <summary>Columns of 16 samples. Planes and buffers have enough slack to read past a narrower block; writes are exact.</summary>
internal sealed partial class VvcDsp<P>
{
    private const int S = MAX_PB_SIZE;

    private static bool Simd256 { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Avx2.IsSupported && P.Depth <= 12; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Load(byte[] a, int i) =>
        P.Size == 1 ? Avx2.ConvertToVector256Int16(Simd.Load16(a, i)) : Vector256.Create(new ReadOnlySpan<byte>(a, i, 32)).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Load(short[] a, int i) => Vector256.Create(new ReadOnlySpan<short>(a, i, 16));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(short[] a, int i, Vector256<short> v) => v.CopyTo(new Span<short>(a, i, 16));

    /// <summary>Clips to the sample range and stores the first <paramref name="n"/> samples (an even number).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreClipped(byte[] a, int i, Vector256<short> v, int n)
    {
        if (P.Size == 1)
        {
            var b = Simd.PackUs(v);
            if (n >= 16) Simd.Store16(a, i, b);
            else StorePart(a, i, b, n);
        }
        else
        {
            v = Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), Vector256.Create((short)((1 << P.Depth) - 1)));
            if (n >= 16) v.AsByte().CopyTo(new Span<byte>(a, i, 32));
            else if (n >= 8)
            {
                Simd.Store16(a, i, v.GetLower().AsByte());
                if (n > 8) StorePart(a, i + 16, v.GetUpper().AsByte(), 2 * n - 16);
            }
            else StorePart(a, i, v.GetLower().AsByte(), 2 * n);
        }
    }

    /// <summary>The same for up to 8 samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreClipped8(byte[] a, int i, Vector128<short> v, int n)
    {
        if (P.Size == 1)
        {
            var b = Simd.PackUs(v, v);
            if (n == 8) Simd.Store8(a, i, b);
            else StorePart(a, i, b, n);
        }
        else
        {
            v = Vector128.Min(Vector128.Max(v, Vector128<short>.Zero), Vector128.Create((short)((1 << P.Depth) - 1)));
            if (n == 8) Simd.Store16(a, i, v.AsByte());
            else StorePart(a, i, v.AsByte(), 2 * n);
        }
    }

    /// <summary>Stores the first 2 to 14 bytes, an even number.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StorePart(byte[] a, int i, Vector128<byte> b, int n)
    {
        if ((n & 8) != 0)
        {
            Simd.Store8(a, i, b);
            b = Sse2.ShiftRightLogical128BitLane(b, 8);
            i += 8;
        }
        if ((n & 4) != 0)
        {
            Simd.Store4(a, i, b);
            b = Sse2.ShiftRightLogical128BitLane(b, 4);
            i += 4;
        }
        if ((n & 2) != 0) BinaryPrimitives.WriteInt16LittleEndian(new Span<byte>(a, i, 2), b.AsInt16().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Pair(int a, int b) => Vector256.Create((ushort)a + (b << 16)).AsInt16();

    /// <summary>Pair k of the coefficients of a filter that is given as 8 signed bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Taps(ulong f, int k) => Avx2.BroadcastScalarToVector256(TapPair(f, k)).AsInt16();

    /// <summary>Two of the coefficients, which are signed bytes, as 16 bit values.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> TapPair(ulong f, int k) => Sse41.ConvertToVector128Int16(Vector128.CreateScalar(f >> 16 * k).AsSByte()).AsInt32();

    /// <summary>Shifts the sums of the even and odd positions and puts them into order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Interleave(Vector256<int> even, Vector256<int> odd, int shift) =>
        Avx2.Blend((even >> shift).AsInt16(), (odd << (16 - shift)).AsInt16(), 0xAA);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Madd(Vector256<short> a, Vector256<short> b) => Avx2.MultiplyAddAdjacent(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> At(ReadOnlySpan<byte> r, int i) => P.Size == 1
        ? Avx2.ConvertToVector256Int16(Vector128.Create(r.Slice(i, 16)))
        : Vector256.Create(r.Slice(2 * i, 32)).AsInt16();

    private static void Horizontal8(short[] dst, int d, byte[] src, int off, int stride, int w, int h, ulong f)
    {
        Vector256<short> p0 = Taps(f, 0), p1 = Taps(f, 1), p2 = Taps(f, 2), p3 = Taps(f, 3);
        int shift = P.Depth - 8;
        off -= 3 * P.Size;
        if (P.Size == 1)
        {
            Vector256<sbyte> c0 = Pair8(f, 0), c1 = Pair8(f, 2), c2 = Pair8(f, 4), c3 = Pair8(f, 6);
            var s0 = Vector256.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8);
            Vector256<byte> two = Vector256.Create((byte)2), s1 = s0 + two, s2 = s1 + two, s3 = s2 + two;
            for (int y = 0; y < h; y++, d += S, off += stride)
                for (int x = 0; x < w; x += 16)
                {
                    var v = Vector256.Create(Simd.Load16(src, off + x), Simd.Load16(src, off + x + 8));
                    var a = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s0), c0) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s1), c1);
                    var b = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s2), c2) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s3), c3);
                    Store(dst, d + x, a + b);
                }
            return;
        }
        for (int y = 0; y < h; y++, d += S, off += stride)
            for (int x = 0; x < w; x += 16)
            {
                var r = new ReadOnlySpan<byte>(src, off + 2 * x, 46);
                var even = Madd(At(r, 0), p0) + Madd(At(r, 2), p1) + Madd(At(r, 4), p2) + Madd(At(r, 6), p3);
                var odd = Madd(At(r, 1), p0) + Madd(At(r, 3), p1) + Madd(At(r, 5), p2) + Madd(At(r, 7), p3);
                Store(dst, d + x, Interleave(even, odd, shift));
            }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<sbyte> Pair8(ulong f, int k) => Vector256.Create((short)(f >> 8 * k)).AsSByte();

    private static void Horizontal4(short[] dst, int d, byte[] src, int off, int stride, int w, int h, ulong f)
    {
        Vector256<short> p0 = Taps(f, 0), p1 = Taps(f, 1);
        int shift = P.Depth - 8;
        off -= P.Size;
        for (int y = 0; y < h; y++, d += S, off += stride)
            for (int x = 0; x < w; x += 16)
            {
                var r = new ReadOnlySpan<byte>(src, off + P.Size * x, 19 * P.Size);
                var even = Madd(At(r, 0), p0) + Madd(At(r, 2), p1);
                var odd = Madd(At(r, 1), p0) + Madd(At(r, 3), p1);
                Store(dst, d + x, Interleave(even, odd, shift));
            }
    }

    // ------------------------------------------------------------------ rounding into the picture. Strides in bytes.

    private static void RoundAvx2(byte[] dst, int o, int stride, short[] p, int s, int w, int h)
    {
        int shift = 14 - P.Depth;
        var round = Vector256.Create((short)(1 << (shift - 1)));
        if (w <= 8)
        {
            for (int y = 0; y < h; y++, o += stride, s += S)
                StoreClipped8(dst, o, Sse2.AddSaturate(Vector128.Create(new ReadOnlySpan<short>(p, s, 8)), round.GetLower()) >> shift, w);
            return;
        }
        for (int y = 0; y < h; y++, o += stride, s += S)
            for (int x = 0; x < w; x += 16)
                StoreClipped(dst, o + x * P.Size, Avx2.AddSaturate(Load(p, s + x), round) >> shift, w - x);
    }

    private static void RoundWeightedAvx2(byte[] dst, int o, int stride, short[] p, int s, int w, int h, int wx, int round, int shift, int ox)
    {
        var weights = Pair(wx, 0);
        Vector256<int> r = Vector256.Create(round), add = Vector256.Create(ox);
        for (int y = 0; y < h; y++, o += stride, s += S)
            for (int x = 0; x < w; x += 16)
            {
                var v = Load(p, s + x);
                var lo = ((Madd(Avx2.UnpackLow(v, v), weights) + r) >> shift) + add;
                var hi = ((Madd(Avx2.UnpackHigh(v, v), weights) + r) >> shift) + add;
                StoreClipped(dst, o + x * P.Size, Avx2.PackSignedSaturate(lo, hi), w - x);
            }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AvgAvx2(byte[] dst, int o, int stride, short[] a, int ao, short[] b, int bo, int w, int h)
    {
        int shift = 15 - P.Depth;
        var round = Vector256.Create((short)(1 << (shift - 1)));
        if (w <= 8)
        {
            // the loads are not larger than the stores that have just been done
            for (int y = 0; y + 1 < h; y += 2, o += 2 * stride, ao += 2 * S, bo += 2 * S)
            {
                ReadOnlySpan<short> p = new(a, ao, S + 8), q = new(b, bo, S + 8);
                var sum = Avx2.AddSaturate(Avx2.AddSaturate(Vector256.Create(Vector128.Create(p), Vector128.Create(p[S..])), Vector256.Create(Vector128.Create(q), Vector128.Create(q[S..]))), round) >> shift;
                StoreClipped8(dst, o, sum.GetLower(), w);
                StoreClipped8(dst, o + stride, sum.GetUpper(), w);
            }
            if ((h & 1) != 0)
                StoreClipped8(dst, o, Sse2.AddSaturate(Sse2.AddSaturate(Vector128.Create(new ReadOnlySpan<short>(a, ao, 8)), Vector128.Create(new ReadOnlySpan<short>(b, bo, 8))), round.GetLower()) >> shift, w);
            return;
        }
        for (int y = 0; y < h; y++, o += stride, ao += S, bo += S)
            for (int x = 0; x < w; x += 16)
                StoreClipped(dst, o + x * P.Size, Avx2.AddSaturate(Avx2.AddSaturate(Load(a, ao + x), Load(b, bo + x)), round) >> shift, w - x);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WAvgAvx2(byte[] dst, int o, int stride, short[] a, int ao, short[] b, int bo, int w, int h, int w0, int w1, int offset, int shift)
    {
        var weights = Pair(w0, w1);
        var r = Vector256.Create(offset);
        for (int y = 0; y < h; y++, o += stride, ao += S, bo += S)
            for (int x = 0; x < w; x += 16)
            {
                Vector256<short> va = Load(a, ao + x), vb = Load(b, bo + x);
                StoreClipped(dst, o + x * P.Size, Avx2.PackSignedSaturate((Madd(Avx2.UnpackLow(va, vb), weights) + r) >> shift,
                    (Madd(Avx2.UnpackHigh(va, vb), weights) + r) >> shift), w - x);
            }
    }

    private static void GpmAvx2(byte[] dst, int o, int stride, int w, int h, short[] a, int ao, short[] b, int bo, HPtr<byte> weights, int stepX, int stepY)
    {
        int shift = 17 - P.Depth;
        Vector256<int> r = Vector256.Create(1 << (shift - 1));
        var eight = Vector256.Create((short)8);
        byte[] k = weights.A!;
        int abs = Math.Abs(stepX);
        for (int y = 0, ko = weights.O; y < h; y++, o += stride, ao += S, bo += S, ko += stepY)
            for (int x = 0; x < w; x += 16)
            {
                Vector256<short> wa;
                int first = stepX > 0 ? ko + x * stepX : ko + x * stepX - 15 * abs;
                if (first >= 0 && first + 32 <= k.Length)
                {
                    if (abs == 1) wa = Avx2.ConvertToVector256Int16(Simd.Load16(k, first));
                    else wa = Vector256.Create(new ReadOnlySpan<byte>(k, first, 32)).AsInt16() & Vector256.Create((short)255);
                    if (stepX < 0)
                        wa = Avx2.Permute4x64(Avx2.Shuffle(wa.AsByte(), Vector256.Create((byte)14, 15, 12, 13, 10, 11, 8, 9, 6, 7, 4, 5, 2, 3, 0, 1,
                            14, 15, 12, 13, 10, 11, 8, 9, 6, 7, 4, 5, 2, 3, 0, 1)).AsInt64(), 0x4E).AsInt16();
                }
                else
                {
                    wa = default;
                    for (int i = Math.Min(16, w - x); --i >= 0;) wa = wa.WithElement(i, (short)k[ko + (x + i) * stepX]);
                }
                Vector256<short> wb = eight - wa, va = Load(a, ao + x), vb = Load(b, bo + x);
                var lo = (Madd(Avx2.UnpackLow(va, vb), Avx2.UnpackLow(wa, wb)) + r) >> shift;
                var hi = (Madd(Avx2.UnpackHigh(va, vb), Avx2.UnpackHigh(wa, wb)) + r) >> shift;
                StoreClipped(dst, o + x * P.Size, Avx2.PackSignedSaturate(lo, hi), w - x);
            }
    }

    // ------------------------------------------------------------------ DMVR

    private void DmvrAvx2(short[] dst, int d, byte[] src, int o, int stride, int w, int h, int mx, int my, int x0, int x1, int y0, int y1)
    {
        int shift = P.Depth - 6;
        if ((mx | my) == 0)
        {
            var add = Vector256.Create((short)(P.Depth > 10 ? 1 << (P.Depth - 11 & 31) : 0));
            for (int y = 0; y < h; y++, o += stride, d += S)
                for (int x = 0; x < w; x += 16)
                {
                    var v = Load(src, o + x * P.Size);
                    Store(dst, d + x, P.Depth > 10 ? (v + add) >> (P.Depth - 10) : v << (10 - P.Depth));
                }
            return;
        }
        if (P.Depth == 10)
        {
            Dmvr10(dst, d, src, o, stride, w, h, mx != 0 ? x1 : 0, my != 0 ? y1 : 0);
            return;
        }
        var round = Vector256.Create((short)(1 << (shift - 1)));
        Vector256<short> hx0 = Vector256.Create((short)x0), hx1 = Vector256.Create((short)x1), vy0 = Vector256.Create((short)y0), vy1 = Vector256.Create((short)y1);
        if (mx == 0 || my == 0)
        {
            int step = my == 0 ? P.Size : stride;
            if (my != 0) (hx0, hx1) = (vy0, vy1);
            for (int y = 0; y < h; y++, o += stride, d += S)
                for (int x = 0; x < w; x += 16)
                    Store(dst, d + x, Bilinear(Load(src, o + x * P.Size), Load(src, o + x * P.Size + step), hx0, hx1, round, shift));
            return;
        }
        var eight = Vector256.Create((short)8);
        for (int x = 0; x < w; x += 16)
        {
            int p = o + x * P.Size;
            var t0 = Bilinear2(src, p, hx0, hx1, round, shift);
            for (int y = 0, q = d + x; y < h; y++, q += S)
            {
                p += stride;
                var t1 = Bilinear2(src, p, hx0, hx1, round, shift);
                Store(dst, q, ((t0 * vy0 + t1 * vy1 + eight).AsUInt16() >> 4).AsInt16());
                t0 = t1;
            }
        }
    }

    /// <summary>With 10 bits both steps are a + (f * (b - a) + 8 >> 4), and that is one rounding multiplication.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Dmvr10(short[] dst, int d, byte[] src, int o, int stride, int w, int h, int mx, int my)
    {
        Vector256<short> fx = Vector256.Create((short)(mx << 11)), fy = Vector256.Create((short)(my << 11));
        for (int x = 0; x < w; x += 16)
        {
            int p = o + 2 * x, q = d + x;
            var t0 = Across(src, p, fx);
            if (my == 0)
            {
                for (int y = 0; ;)
                {
                    Store(dst, q, t0);
                    if (++y == h) break;
                    t0 = Across(src, p += stride, fx);
                    q += S;
                }
                continue;
            }
            for (int y = 0; y < h; y++, q += S)
            {
                var t1 = Across(src, p += stride, fx);
                Store(dst, q, t0 + Avx2.MultiplyHighRoundScale(t1 - t0, fy));
                t0 = t1;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Across(byte[] src, int p, Vector256<short> f)
        {
            var s = new ReadOnlySpan<byte>(src, p, 34);
            var a = Vector256.Create(s).AsInt16();
            return a + Avx2.MultiplyHighRoundScale(Vector256.Create(s[2..]).AsInt16() - a, f);
        }
    }

    /// <summary>Between the samples from p on and their right neighbours.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Bilinear2(byte[] src, int p, Vector256<short> f0, Vector256<short> f1, Vector256<short> round, int shift)
    {
        if (P.Size == 1) return Bilinear(Load(src, p), Load(src, p + 1), f0, f1, round, shift);
        var s = new ReadOnlySpan<byte>(src, p, 34);
        return Bilinear(Vector256.Create(s).AsInt16(), Vector256.Create(s[2..]).AsInt16(), f0, f1, round, shift);
    }

    /// <summary>The sums of 10 bit samples and weights that add up to 16 fit into 16 unsigned bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Bilinear(Vector256<short> a, Vector256<short> b, Vector256<short> f0, Vector256<short> f1, Vector256<short> round, int shift) =>
        ((a * f0 + b * f1 + round).AsUInt16() >> shift).AsInt16();
}
