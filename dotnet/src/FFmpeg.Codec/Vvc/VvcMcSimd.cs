// AVX2 versions of the inter prediction in VvcDspInter.cs, port of libavcodec/vvc/inter_template.c and h26x/h2656_inter_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.CPort;
using FFmpeg.Codec.Dsp;
using static FFmpeg.Codec.Vvc.Vvc;

namespace FFmpeg.Codec.Vvc;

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

    /// <summary>Stores the first <paramref name="n"/> elements (an even number).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(short[] a, int i, Vector256<short> v, int n)
    {
        if (n >= 16) v.CopyTo(new Span<short>(a, i, 16));
        else if (n == 8) v.GetLower().CopyTo(new Span<short>(a, i, 8));
        else if (n == 4) v.GetLower().GetLower().CopyTo(new Span<short>(a, i, 4));
        else StorePart(new Span<short>(a, i, n), v);
    }

    private static void StorePart(Span<short> d, Vector256<short> v)
    {
        var l = v.GetLower();
        if (d.Length >= 8)
        {
            l.CopyTo(d);
            d = d[8..];
            l = v.GetUpper();
        }
        if (d.Length >= 4)
        {
            l.GetLower().CopyTo(d);
            d = d[4..];
            l = Sse2.ShiftRightLogical128BitLane(l, 8);
        }
        for (int i = 0; i < d.Length; i++) d[i] = l[i];
    }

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

    /// <summary>Shifts the sums of the even and odd positions and puts them into order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Interleave(Vector256<int> even, Vector256<int> odd, int shift) =>
        Avx2.Blend((even >> shift).AsInt16(), (odd << (16 - shift)).AsInt16(), 0xAA);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Madd(Vector256<short> a, Vector256<short> b) => Avx2.MultiplyAddAdjacent(a, b);

    private void InterpolateAvx2(short[] dst, int d, byte[] src, int off, int stride, int h, HPtr<sbyte> hf, HPtr<sbyte> vf, int w, bool chroma, int mx, int my)
    {
        if ((mx | my) == 0)
        {
            for (int y = 0; y < h; y++, d += S, off += stride)
                for (int x = 0; x < w; x += 16) Store(dst, d + x, Load(src, off + x * P.Size) << (14 - P.Depth), w - x);
            return;
        }
        int taps = chroma ? 4 : 8, before = chroma ? 1 : 3;
        var fx = mx != 0 ? hf.Span(taps) : default;
        var fy = my != 0 ? vf.Span(taps) : default;
        if (my == 0)
        {
            if (chroma) Horizontal4(dst, d, src, off, stride, w, h, fx, w);
            else Horizontal8(dst, d, src, off, stride, w, h, fx, w);
        }
        else if (mx == 0)
        {
            if (chroma) Vertical4(dst, d, src, off - stride, stride, w, h, fy);
            else Vertical8(dst, d, src, off - 3 * stride, stride, w, h, fy);
        }
        else
        {
            off -= before * stride;
            if (chroma) Horizontal4(_hv, 0, src, off, stride, w, h + 3, fx, w + 15);
            else Horizontal8(_hv, 0, src, off, stride, w, h + 7, fx, w + 15);
            VerticalTmp(dst, d, _hv, w, h, fy);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> At(ReadOnlySpan<byte> r, int i) => P.Size == 1
        ? Avx2.ConvertToVector256Int16(Vector128.Create(r.Slice(i, 16)))
        : Vector256.Create(r.Slice(2 * i, 32)).AsInt16();

    private static void Horizontal8(short[] dst, int d, byte[] src, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f, int store)
    {
        f = f[..8];
        Vector256<short> p0 = Pair(f[0], f[1]), p1 = Pair(f[2], f[3]), p2 = Pair(f[4], f[5]), p3 = Pair(f[6], f[7]);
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
                    Store(dst, d + x, a + b, store - x);
                }
            return;
        }
        for (int y = 0; y < h; y++, d += S, off += stride)
            for (int x = 0; x < w; x += 16)
            {
                var r = new ReadOnlySpan<byte>(src, off + 2 * x, 46);
                var even = Madd(At(r, 0), p0) + Madd(At(r, 2), p1) + Madd(At(r, 4), p2) + Madd(At(r, 6), p3);
                var odd = Madd(At(r, 1), p0) + Madd(At(r, 3), p1) + Madd(At(r, 5), p2) + Madd(At(r, 7), p3);
                Store(dst, d + x, Interleave(even, odd, shift), store - x);
            }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<sbyte> Pair8(ReadOnlySpan<sbyte> f, int k) => Vector256.Create((short)((byte)f[k] | (byte)f[k + 1] << 8)).AsSByte();

    private static void Horizontal4(short[] dst, int d, byte[] src, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f, int store)
    {
        f = f[..4];
        Vector256<short> p0 = Pair(f[0], f[1]), p1 = Pair(f[2], f[3]);
        int shift = P.Depth - 8;
        off -= P.Size;
        for (int y = 0; y < h; y++, d += S, off += stride)
            for (int x = 0; x < w; x += 16)
            {
                var r = new ReadOnlySpan<byte>(src, off + P.Size * x, 19 * P.Size);
                var even = Madd(At(r, 0), p0) + Madd(At(r, 2), p1);
                var odd = Madd(At(r, 1), p0) + Madd(At(r, 3), p1);
                Store(dst, d + x, Interleave(even, odd, shift), store - x);
            }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Sum8(Vector256<short> r0, Vector256<short> r1, Vector256<short> r2, Vector256<short> r3, Vector256<short> r4,
        Vector256<short> r5, Vector256<short> r6, Vector256<short> r7, Vector256<short> p0, Vector256<short> p1, Vector256<short> p2, Vector256<short> p3, int shift)
    {
        var lo = Madd(Avx2.UnpackLow(r0, r1), p0) + Madd(Avx2.UnpackLow(r2, r3), p1) + Madd(Avx2.UnpackLow(r4, r5), p2) + Madd(Avx2.UnpackLow(r6, r7), p3);
        var hi = Madd(Avx2.UnpackHigh(r0, r1), p0) + Madd(Avx2.UnpackHigh(r2, r3), p1) + Madd(Avx2.UnpackHigh(r4, r5), p2) + Madd(Avx2.UnpackHigh(r6, r7), p3);
        return Avx2.PackSignedSaturate(lo >> shift, hi >> shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Sum4(Vector256<short> r0, Vector256<short> r1, Vector256<short> r2, Vector256<short> r3, Vector256<short> p0, Vector256<short> p1, int shift)
    {
        var lo = Madd(Avx2.UnpackLow(r0, r1), p0) + Madd(Avx2.UnpackLow(r2, r3), p1);
        var hi = Madd(Avx2.UnpackHigh(r0, r1), p0) + Madd(Avx2.UnpackHigh(r2, r3), p1);
        return Avx2.PackSignedSaturate(lo >> shift, hi >> shift);
    }

    private static void Vertical8(short[] dst, int d0, byte[] src, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f)
    {
        f = f[..8];
        Vector256<short> p0 = Pair(f[0], f[1]), p1 = Pair(f[2], f[3]), p2 = Pair(f[4], f[5]), p3 = Pair(f[6], f[7]);
        for (int x = 0; x < w; x += 16)
            for (int y = 0, d = d0 + x, o = off + P.Size * x; y < h; y++, d += S, o += stride)
                Store(dst, d, Sum8(Load(src, o), Load(src, o + stride), Load(src, o + 2 * stride), Load(src, o + 3 * stride), Load(src, o + 4 * stride),
                    Load(src, o + 5 * stride), Load(src, o + 6 * stride), Load(src, o + 7 * stride), p0, p1, p2, p3, P.Depth - 8), w - x);
    }

    private static void Vertical4(short[] dst, int d0, byte[] src, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f)
    {
        f = f[..4];
        Vector256<short> p0 = Pair(f[0], f[1]), p1 = Pair(f[2], f[3]);
        for (int x = 0; x < w; x += 16)
        {
            int o = off + P.Size * x;
            Vector256<short> r0 = Load(src, o), r1 = Load(src, o += stride), r2 = Load(src, o += stride);
            for (int y = 0, d = d0 + x; y < h; y++, d += S)
            {
                var r3 = Load(src, o += stride);
                Store(dst, d, Sum4(r0, r1, r2, r3, p0, p1, P.Depth - 8), w - x);
                (r0, r1, r2) = (r1, r2, r3);
            }
        }
    }

    private static void VerticalTmp(short[] dst, int d0, short[] src, int w, int h, ReadOnlySpan<sbyte> f)
    {
        Vector256<short> p0 = Pair(f[0], f[1]), p1 = Pair(f[2], f[3]);
        if (f.Length == 4)
        {
            for (int x = 0; x < w; x += 16)
            {
                Vector256<short> r0 = Load(src, x), r1 = Load(src, x + S), r2 = Load(src, x + 2 * S);
                for (int y = 0, d = d0 + x, o = x + 3 * S; y < h; y++, d += S, o += S)
                {
                    var r3 = Load(src, o);
                    Store(dst, d, Sum4(r0, r1, r2, r3, p0, p1, 6), w - x);
                    (r0, r1, r2) = (r1, r2, r3);
                }
            }
            return;
        }
        Vector256<short> p2 = Pair(f[4], f[5]), p3 = Pair(f[6], f[7]);
        for (int x = 0; x < w; x += 16)
            for (int y = 0, d = d0 + x, o = x; y < h; y++, d += S, o += S)
            {
                var r = new ReadOnlySpan<short>(src, o, 7 * S + 16);
                Store(dst, d, Sum8(Vector256.Create(r), Vector256.Create(r[S..]), Vector256.Create(r[(2 * S)..]), Vector256.Create(r[(3 * S)..]),
                    Vector256.Create(r[(4 * S)..]), Vector256.Create(r[(5 * S)..]), Vector256.Create(r[(6 * S)..]), Vector256.Create(r[(7 * S)..]), p0, p1, p2, p3, 6), w - x);
            }
    }

    // ------------------------------------------------------------------ rounding into the picture. Strides in bytes.

    private static void RoundAvx2(byte[] dst, int o, int stride, short[] p, int s, int w, int h)
    {
        int shift = 14 - P.Depth;
        var round = Vector256.Create((short)(1 << (shift - 1)));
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

    // ------------------------------------------------------------------ BDOF

    private static void GradientAvx2(short[] gh, short[] gv, short[] src, int s, int w, int h)
    {
        for (int y = 0, g = 0; y < h; y++, g += BdofStride, s += S)
        {
            Store(gh, g, (Load(src, s + 1) >> 6) - (Load(src, s - 1) >> 6));
            Store(gv, g, (Load(src, s + S) >> 6) - (Load(src, s - S) >> 6));
        }
    }

    private readonly short[] _bdof = new short[5 * 18 * 32 + 32];

    /// <summary>The five terms of the correlation for each sample, padded by one sample; then the sums over 6x6 samples around each 4x4 block.</summary>
    private void ApplyBdofAvx2(byte[] dst, int o, int stride, short[] a, int ao, short[] b, int bo, int w, int h)
    {
        const int Row = 32, Plane = 18 * Row;
        short[] t = _bdof;
        GradientAvx2(_gh0, _gv0, a, ao, w, h);
        GradientAvx2(_gh1, _gv1, b, bo, w, h);
        for (int y = 0, g = 0, r = Row + 1; y < h; y++, g += BdofStride, r += Row)
        {
            var th = (Load(_gh0, g) + Load(_gh1, g)) >> 1;
            var tv = (Load(_gv0, g) + Load(_gv1, g)) >> 1;
            var diff = (Load(b, bo + y * S) >> 4) - (Load(a, ao + y * S) >> 4);
            Store(t, r, Vector256.Abs(th));
            Store(t, r + Plane, Vector256.Abs(tv));
            Store(t, r + 2 * Plane, Avx2.Sign(th, tv));
            Store(t, r + 3 * Plane, Avx2.Sign(diff, th));
            Store(t, r + 4 * Plane, Avx2.Sign(diff, tv));
            for (int p = r; p < r + 5 * Plane; p += Plane) (t[p - 1], t[p + w]) = (t[p], t[p + w - 1]);
        }
        int size = Row * 18;
        for (int p = 0; p < 5 * size; p += size)
        {
            t.AsSpan(p + Row, Row).CopyTo(t.AsSpan(p));
            t.AsSpan(p + h * Row, Row).CopyTo(t.AsSpan(p + (h + 1) * Row));
        }
        int shift = 15 - P.Depth;
        var round = Vector256.Create(1 << (shift - 1));
        for (int y = 0; y < h; y += BdofMin)
            for (int x = 0; x < w; x += 2 * BdofMin)
            {
                int q = y * Row + x;
                Vector256<int> ax = Windows(t, q), ay = Windows(t, q + Plane), xy = Windows(t, q + 2 * Plane);
                Vector256<int> dx = Windows(t, q + 3 * Plane), dy = Windows(t, q + 4 * Plane);
                int v0 = BdofVector(ax[0], ay[0], xy[0], dx[0], dy[0]), v1 = BdofVector(ax[2], ay[2], xy[2], dx[2], dy[2]);
                var v = Vector256.Create(Vector128.Create(v0), Vector128.Create(v1)).AsInt16();
                for (int i = 0; i < BdofMin; i++)
                {
                    int g = (y + i) * BdofStride + x, s = (y + i) * S + x;
                    Vector256<short> dh = Split8(_gh0, g) - Split8(_gh1, g), dv = Split8(_gv0, g) - Split8(_gv1, g);
                    var sum = Madd(Avx2.UnpackLow(Split8(a, ao + s), Split8(b, bo + s)), Vector256<short>.One) + Madd(Avx2.UnpackLow(dh, dv), v) + round;
                    P.Store8(dst, o + (y + i) * stride + x * P.Size, sum >> shift);
                }
            }
    }

    private static int BdofVector(int sgx2, int sgy2, int sgxgy, int sgxdi, int sgydi)
    {
        int vx = sgx2 > 0 ? Math.Clamp((sgxdi * 4) >> System.Numerics.BitOperations.Log2((uint)sgx2), -15, 15) : 0;
        int vy = sgy2 > 0 ? Math.Clamp((sgydi * 4 - ((vx * sgxgy) >> 1)) >> System.Numerics.BitOperations.Log2((uint)sgy2), -15, 15) : 0;
        return (ushort)vx | vy << 16;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Low4(short[] a, int i) => Vector128.Create(Vector64.Create(new ReadOnlySpan<short>(a, i, 4)), default);

    /// <summary>8 values, 4 in the low half of each lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Split8(short[] a, int i) => Avx2.Permute4x64(Vector128.Create(new ReadOnlySpan<short>(a, i, 8)).ToVector256().AsInt64(), 0x10).AsInt16();

    /// <summary>The sums of 6 rows of 6 values, which start at columns 0 (element 0) and 4 (element 2).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Windows(short[] t, int o)
    {
        var s = new ReadOnlySpan<short>(t, o, 5 * 32 + 16);
        var v = Vector256.Create(s) + Vector256.Create(s[32..]) + Vector256.Create(s[64..]) + Vector256.Create(s[96..]) + Vector256.Create(s[128..]) + Vector256.Create(s[160..]);
        var p = Madd(v, Vector256<short>.One);
        return p + Avx2.PermuteVar8x32(p, Vector256.Create(1, 2, 3, 4, 5, 6, 7, 7)) + Avx2.PermuteVar8x32(p, Vector256.Create(2, 3, 4, 5, 6, 7, 7, 7));
    }

    // ------------------------------------------------------------------ PROF

    /// <summary>One refined row of 4 samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> ProfRow(short[] a, int o, HPtr<short> diffX, HPtr<short> diffY, int i)
    {
        var gh = (Low4(a, o + 1) >> 6) - (Low4(a, o - 1) >> 6);
        var gv = (Low4(a, o + S) >> 6) - (Low4(a, o - S) >> 6);
        var d = Sse2.UnpackLow(Low4(diffX.A!, diffX.O + i), Low4(diffY.A!, diffY.O + i));
        var limit = Vector128.Create(1 << Math.Max(13, P.Depth + 1));
        var r = Vector128.Min(Vector128.Max(Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(gh, gv), d), -limit), limit - Vector128<int>.One);
        return r + Sse41.ConvertToVector128Int32(Low4(a, o));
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
                    Store(dst, d + x, P.Depth > 10 ? (v + add) >> (P.Depth - 10) : v << (10 - P.Depth), w - x);
                }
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
                    Store(dst, d + x, Bilinear(Load(src, o + x * P.Size), Load(src, o + x * P.Size + step), hx0, hx1, round, shift), w - x);
            return;
        }
        var eight = Vector256.Create((short)8);
        for (int x = 0; x < w; x += 16)
        {
            int p = o + x * P.Size;
            var t0 = Bilinear(Load(src, p), Load(src, p + P.Size), hx0, hx1, round, shift);
            for (int y = 0, q = d + x; y < h; y++, q += S)
            {
                p += stride;
                var t1 = Bilinear(Load(src, p), Load(src, p + P.Size), hx0, hx1, round, shift);
                Store(dst, q, ((t0 * vy0 + t1 * vy1 + eight).AsUInt16() >> 4).AsInt16(), w - x);
                t0 = t1;
            }
        }
    }

    /// <summary>The sums of 10 bit samples and weights that add up to 16 fit into 16 unsigned bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Bilinear(Vector256<short> a, Vector256<short> b, Vector256<short> f0, Vector256<short> f1, Vector256<short> round, int shift) =>
        ((a * f0 + b * f1 + round).AsUInt16() >> shift).AsInt16();

    private static int SadAvx2(short[] a, int ao, short[] b, int bo, int w, int h)
    {
        var sum = Vector256<int>.Zero;
        var ones = Vector256<short>.One;
        for (int y = 0; y < h; y += 2, ao += 2 * S, bo += 2 * S)
        {
            if (w == 8)
            {
                sum += Madd(Vector256.Create(Vector128.Abs(Vector128.Create(new ReadOnlySpan<short>(a, ao, 8)) - Vector128.Create(new ReadOnlySpan<short>(b, bo, 8))), default), ones);
                continue;
            }
            for (int x = 0; x < w; x += 16) sum += Madd(Vector256.Abs(Load(a, ao + x) - Load(b, bo + x)), ones);
        }
        return Vector256.Sum(sum);
    }
}
