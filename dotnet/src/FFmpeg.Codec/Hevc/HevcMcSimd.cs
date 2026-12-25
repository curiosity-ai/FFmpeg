// AVX2 versions of the motion compensation in HevcMc.cs, port of libavcodec/hevc/dsp_template.c and h26x/h2656_inter_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.Hevc;

/// <summary>
/// Interpolation into 16 bit intermediates. All kernels work on columns of 16 samples: the intermediate rows have room for 64
/// samples, and planes and edge buffers have enough slack to read past a narrower block.
/// </summary>
internal sealed partial class HevcDsp<T>
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Load(byte[] a, int i) =>
        T.Size == 1 ? Avx2.ConvertToVector256Int16(Simd.Load16(a, i)) : Vector256.Create(new ReadOnlySpan<byte>(a, i, 32)).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Load(short[] a, int i) => Vector256.Create(new ReadOnlySpan<short>(a, i, 16));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(short[] a, int i, Vector256<short> v) => v.CopyTo(new Span<short>(a, i, 16));

    /// <summary>Clips to the sample range and stores the first <paramref name="n"/> samples (an even number).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreClipped(byte[] a, int i, Vector256<short> v, int n)
    {
        if (T.Size == 1)
        {
            var b = Simd.PackUs(v);
            if (n >= 16) Simd.Store16(a, i, b);
            else StorePart(a, i, b, n);
        }
        else
        {
            v = Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), Vector256.Create((short)((1 << T.Depth) - 1)));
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
        if ((n & 2) != 0) System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(new Span<byte>(a, i, 2), b.AsInt16().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<sbyte> Pair8(ReadOnlySpan<sbyte> f, int k) => Vector256.Create((short)((byte)f[k] | (byte)f[k + 1] << 8)).AsSByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Pair16(ReadOnlySpan<sbyte> f, int k) => Vector256.Create((ushort)f[k] + (f[k + 1] << 16)).AsInt16();

    private static void PutAvx2(short[] dst, short[] tmp, byte[] src, int off, int stride, int w, int h, int mx, int my, bool luma)
    {
        if ((mx | my) == 0) CopyAvx2(dst, src, off, stride, w, h);
        else if (luma)
        {
            var fx = HevcTables.QpelFilters.Slice(mx * 8, 8);
            var fy = HevcTables.QpelFilters.Slice(my * 8, 8);
            if (my == 0) Horizontal8(dst, src, off, stride, w, h, fx);
            else if (mx == 0) Vertical8(dst, src, off - 3 * stride, stride, w, h, fy);
            else
            {
                Horizontal8(tmp, src, off - 3 * stride, stride, w, h + 7, fx);
                VerticalTmp8(dst, tmp, w, h, fy);
            }
        }
        else
        {
            var fx = HevcTables.EpelFilters.Slice(mx * 4, 4);
            var fy = HevcTables.EpelFilters.Slice(my * 4, 4);
            if (my == 0) Horizontal4(dst, src, off, stride, w, h, fx);
            else if (mx == 0) Vertical4(dst, src, off - stride, stride, w, h, fy);
            else
            {
                Horizontal4(tmp, src, off - stride, stride, w, h + 3, fx);
                VerticalTmp4(dst, tmp, w, h, fy);
            }
        }
    }

    private static void CopyAvx2(short[] dst, byte[] src, int off, int stride, int w, int h)
    {
        for (int y = 0, d = 0; y < h; y++, d += TmpStride, off += stride)
            for (int x = 0; x < w; x += 16) Store(dst, d + x, Load(src, off + x * T.Size) << (14 - T.Depth));
    }

    private static void Horizontal8(short[] dst, byte[] src, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f)
    {
        if (T.Size == 1)
        {
            if (w <= 8)
            {
                Horizontal8Narrow(dst, src, off, stride, h, f);
                return;
            }
            Vector256<sbyte> c0 = Pair8(f, 0), c1 = Pair8(f, 2), c2 = Pair8(f, 4), c3 = Pair8(f, 6);
            var s0 = Vector256.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8);
            Vector256<byte> two = Vector256.Create((byte)2), s1 = s0 + two, s2 = s1 + two, s3 = s2 + two;
            off -= 3;
            for (int y = 0, d = 0; y < h; y++, d += TmpStride, off += stride)
                for (int x = 0; x < w; x += 16)
                {
                    var v = Vector256.Create(Simd.Load16(src, off + x), Simd.Load16(src, off + x + 8));
                    var a = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s0), c0) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s1), c1);
                    var b = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s2), c2) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s3), c3);
                    Store(dst, d + x, a + b);
                }
            return;
        }
        Vector256<short> p0 = Pair16(f, 0), p1 = Pair16(f, 2), p2 = Pair16(f, 4), p3 = Pair16(f, 6);
        int shift = T.Depth - 8;
        off -= 6;
        for (int y = 0, d = 0; y < h; y++, d += TmpStride, off += stride)
            for (int x = 0; x < w; x += 16)
            {
                var r = new ReadOnlySpan<byte>(src, off + 2 * x, 46);
                var even = Avx2.MultiplyAddAdjacent(At(r, 0), p0) + Avx2.MultiplyAddAdjacent(At(r, 4), p1) +
                    Avx2.MultiplyAddAdjacent(At(r, 8), p2) + Avx2.MultiplyAddAdjacent(At(r, 12), p3);
                var odd = Avx2.MultiplyAddAdjacent(At(r, 2), p0) + Avx2.MultiplyAddAdjacent(At(r, 6), p1) +
                    Avx2.MultiplyAddAdjacent(At(r, 10), p2) + Avx2.MultiplyAddAdjacent(At(r, 14), p3);
                Store(dst, d + x, Interleave(even, odd, shift));
            }
    }

    private static void Horizontal4(short[] dst, byte[] src, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f)
    {
        if (T.Size == 1)
        {
            if (w <= 8)
            {
                Horizontal4Narrow(dst, src, off, stride, h, f);
                return;
            }
            Vector256<sbyte> c0 = Pair8(f, 0), c1 = Pair8(f, 2);
            var s0 = Vector256.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8);
            var s1 = s0 + Vector256.Create((byte)2);
            off--;
            for (int y = 0, d = 0; y < h; y++, d += TmpStride, off += stride)
                for (int x = 0; x < w; x += 16)
                {
                    var v = Vector256.Create(Simd.Load16(src, off + x), Simd.Load16(src, off + x + 8));
                    Store(dst, d + x, Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s0), c0) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s1), c1));
                }
            return;
        }
        Vector256<short> p0 = Pair16(f, 0), p1 = Pair16(f, 2);
        int shift = T.Depth - 8;
        off -= 2;
        for (int y = 0, d = 0; y < h; y++, d += TmpStride, off += stride)
            for (int x = 0; x < w; x += 16)
            {
                var r = new ReadOnlySpan<byte>(src, off + 2 * x, 38);
                var even = Avx2.MultiplyAddAdjacent(At(r, 0), p0) + Avx2.MultiplyAddAdjacent(At(r, 4), p1);
                var odd = Avx2.MultiplyAddAdjacent(At(r, 2), p0) + Avx2.MultiplyAddAdjacent(At(r, 6), p1);
                Store(dst, d + x, Interleave(even, odd, shift));
            }
    }

    // Blocks of up to 8 samples are the most frequent ones: two rows at once. The last one of an odd number of rows is done twice.

    /// <summary>The 16 samples at <paramref name="i"/> and those a row below.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> TwoRows(byte[] a, int i, int stride) => Vector256.Create(Simd.Load16(a, i), Simd.Load16(a, i + stride));

    /// <summary>8 numbers of a row of intermediates and of the next one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> TwoRows(short[] a, int i) =>
        Vector256.Create(Vector128.Create(new ReadOnlySpan<short>(a, i, 8)), Vector128.Create(new ReadOnlySpan<short>(a, i + TmpStride, 8)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreTwoRows(short[] a, int i, int step, Vector256<short> v)
    {
        v.GetLower().CopyTo(new Span<short>(a, i, 8));
        v.GetUpper().CopyTo(new Span<short>(a, i + step, 8));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Horizontal8Narrow(short[] dst, byte[] src, int off, int stride, int h, ReadOnlySpan<sbyte> f)
    {
        Vector256<sbyte> c0 = Pair8(f, 0), c1 = Pair8(f, 2), c2 = Pair8(f, 4), c3 = Pair8(f, 6);
        var s0 = Vector256.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8);
        Vector256<byte> two = Vector256.Create((byte)2), s1 = s0 + two, s2 = s1 + two, s3 = s2 + two;
        off -= 3;
        for (int d = 0, step = TmpStride; h > 0; h -= 2, d += 2 * TmpStride, off += 2 * stride)
        {
            if (h == 1) stride = step = 0;
            var v = TwoRows(src, off, stride);
            var a = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s0), c0) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s1), c1);
            var b = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s2), c2) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s3), c3);
            StoreTwoRows(dst, d, step, a + b);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Horizontal4Narrow(short[] dst, byte[] src, int off, int stride, int h, ReadOnlySpan<sbyte> f)
    {
        Vector256<sbyte> c0 = Pair8(f, 0), c1 = Pair8(f, 2);
        var s0 = Vector256.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8);
        var s1 = s0 + Vector256.Create((byte)2);
        off--;
        for (int d = 0, step = TmpStride; h > 0; h -= 2, d += 2 * TmpStride, off += 2 * stride)
        {
            if (h == 1) stride = step = 0;
            var v = TwoRows(src, off, stride);
            StoreTwoRows(dst, d, step, Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s0), c0) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s1), c1));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VerticalTmp8Narrow(short[] dst, short[] src, int h, ReadOnlySpan<sbyte> f)
    {
        Vector256<short> p0 = Pair16(f, 0), p1 = Pair16(f, 2), p2 = Pair16(f, 4), p3 = Pair16(f, 6);
        const int s = TmpStride;
        Vector256<short> r0 = TwoRows(src, 0), r1 = TwoRows(src, s), r2 = TwoRows(src, 2 * s), r3 = TwoRows(src, 3 * s), r4 = TwoRows(src, 4 * s), r5 = TwoRows(src, 5 * s);
        // the height is even
        for (int y = 0, d = 0; y < h; y += 2, d += 2 * s)
        {
            Vector256<short> r6 = TwoRows(src, d + 6 * s), r7 = TwoRows(src, d + 7 * s);
            StoreTwoRows(dst, d, s, Sum8(r0, r1, r2, r3, r4, r5, r6, r7, p0, p1, p2, p3, 6));
            (r0, r1, r2, r3, r4, r5) = (r2, r3, r4, r5, r6, r7);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VerticalTmp4Narrow(short[] dst, short[] src, int h, ReadOnlySpan<sbyte> f)
    {
        Vector256<short> p0 = Pair16(f, 0), p1 = Pair16(f, 2);
        const int s = TmpStride;
        Vector256<short> r0 = TwoRows(src, 0), r1 = TwoRows(src, s);
        for (int y = 0, d = 0; y < h; y += 2, d += 2 * s)
        {
            Vector256<short> r2 = TwoRows(src, d + 2 * s), r3 = TwoRows(src, d + 3 * s);
            StoreTwoRows(dst, d, s, Sum4(r0, r1, r2, r3, p0, p1, 6));
            (r0, r1) = (r2, r3);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> At(ReadOnlySpan<byte> r, int i) => Vector256.Create(r.Slice(i, 32)).AsInt16();

    /// <summary>Shifts the sums of the even and odd positions and puts them into order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Interleave(Vector256<int> even, Vector256<int> odd, int shift) =>
        Avx2.Blend((even >> shift).AsInt16(), (odd << (16 - shift)).AsInt16(), 0xAA);

    /// <summary>16 samples of a row, 8 in each lane of 128 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Row8(byte[] a, int i) => Avx2.Permute4x64(Simd.Load16(a, i).ToVector256().AsInt64(), 0x10).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> MulAdd(Vector256<byte> a, Vector256<byte> b, Vector256<sbyte> c) => Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), c);

    private static void Vertical8(short[] dst, byte[] src, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f)
    {
        if (T.Size == 1)
        {
            Vector256<sbyte> c0 = Pair8(f, 0), c1 = Pair8(f, 2), c2 = Pair8(f, 4), c3 = Pair8(f, 6);
            for (int x = 0; x < w; x += 16)
            {
                int o = off + x;
                Vector256<byte> r0 = Row8(src, o), r1 = Row8(src, o += stride), r2 = Row8(src, o += stride), r3 = Row8(src, o += stride);
                Vector256<byte> r4 = Row8(src, o += stride), r5 = Row8(src, o += stride), r6 = Row8(src, o += stride);
                for (int y = 0, d = x; y < h; y += 2, d += 2 * TmpStride)
                {
                    Vector256<byte> r7 = Row8(src, o += stride), r8 = Row8(src, y + 1 < h ? o += stride : o);
                    Store(dst, d, MulAdd(r0, r1, c0) + MulAdd(r2, r3, c1) + MulAdd(r4, r5, c2) + MulAdd(r6, r7, c3));
                    Store(dst, d + TmpStride, MulAdd(r1, r2, c0) + MulAdd(r3, r4, c1) + MulAdd(r5, r6, c2) + MulAdd(r7, r8, c3));
                    (r0, r1, r2, r3, r4, r5, r6) = (r2, r3, r4, r5, r6, r7, r8);
                }
            }
            return;
        }
        Vector256<short> p0 = Pair16(f, 0), p1 = Pair16(f, 2), p2 = Pair16(f, 4), p3 = Pair16(f, 6);
        for (int x = 0; x < w; x += 16)
            for (int y = 0, d = x, o = off + 2 * x; y < h; y++, d += TmpStride, o += stride)
                Store(dst, d, Sum8(Load(src, o), Load(src, o + stride), Load(src, o + 2 * stride), Load(src, o + 3 * stride), Load(src, o + 4 * stride),
                    Load(src, o + 5 * stride), Load(src, o + 6 * stride), Load(src, o + 7 * stride), p0, p1, p2, p3, T.Depth - 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Sum8(Vector256<short> r0, Vector256<short> r1, Vector256<short> r2, Vector256<short> r3, Vector256<short> r4,
        Vector256<short> r5, Vector256<short> r6, Vector256<short> r7, Vector256<short> p0, Vector256<short> p1, Vector256<short> p2, Vector256<short> p3, int shift)
    {
        var lo = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r0, r1), p0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r2, r3), p1) +
            Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r4, r5), p2) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r6, r7), p3);
        var hi = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r0, r1), p0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r2, r3), p1) +
            Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r4, r5), p2) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r6, r7), p3);
        return Avx2.PackSignedSaturate(lo >> shift, hi >> shift);
    }

    private static void VerticalTmp8(short[] dst, short[] src, int w, int h, ReadOnlySpan<sbyte> f)
    {
        if (w <= 8)
        {
            VerticalTmp8Narrow(dst, src, h, f);
            return;
        }
        Vector256<short> p0 = Pair16(f, 0), p1 = Pair16(f, 2), p2 = Pair16(f, 4), p3 = Pair16(f, 6);
        const int s = TmpStride;
        for (int x = 0; x < w; x += 16)
            for (int y = 0, d = x; y < h; y++, d += s)
            {
                var r = new ReadOnlySpan<short>(src, d, 7 * s + 16);
                Store(dst, d, Sum8(Vector256.Create(r), Vector256.Create(r[s..]), Vector256.Create(r[(2 * s)..]), Vector256.Create(r[(3 * s)..]),
                    Vector256.Create(r[(4 * s)..]), Vector256.Create(r[(5 * s)..]), Vector256.Create(r[(6 * s)..]), Vector256.Create(r[(7 * s)..]), p0, p1, p2, p3, 6));
            }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Sum4(Vector256<short> r0, Vector256<short> r1, Vector256<short> r2, Vector256<short> r3,
        Vector256<short> p0, Vector256<short> p1, int shift)
    {
        var lo = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r0, r1), p0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r2, r3), p1);
        var hi = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r0, r1), p0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r2, r3), p1);
        return Avx2.PackSignedSaturate(lo >> shift, hi >> shift);
    }

    private static void Vertical4(short[] dst, byte[] src, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f)
    {
        if (T.Size == 1)
        {
            Vector256<sbyte> c0 = Pair8(f, 0), c1 = Pair8(f, 2);
            for (int x = 0; x < w; x += 16)
            {
                int o = off + x;
                Vector256<byte> r0 = Row8(src, o), r1 = Row8(src, o += stride), r2 = Row8(src, o += stride);
                for (int y = 0, d = x; y < h; y++, d += TmpStride)
                {
                    var r3 = Row8(src, o += stride);
                    Store(dst, d, MulAdd(r0, r1, c0) + MulAdd(r2, r3, c1));
                    (r0, r1, r2) = (r1, r2, r3);
                }
            }
            return;
        }
        Vector256<short> p0 = Pair16(f, 0), p1 = Pair16(f, 2);
        for (int x = 0; x < w; x += 16)
        {
            int o = off + 2 * x;
            Vector256<short> r0 = Load(src, o), r1 = Load(src, o += stride), r2 = Load(src, o += stride);
            for (int y = 0, d = x; y < h; y++, d += TmpStride)
            {
                var r3 = Load(src, o += stride);
                Store(dst, d, Sum4(r0, r1, r2, r3, p0, p1, T.Depth - 8));
                (r0, r1, r2) = (r1, r2, r3);
            }
        }
    }

    private static void VerticalTmp4(short[] dst, short[] src, int w, int h, ReadOnlySpan<sbyte> f)
    {
        if (w <= 8)
        {
            VerticalTmp4Narrow(dst, src, h, f);
            return;
        }
        Vector256<short> p0 = Pair16(f, 0), p1 = Pair16(f, 2);
        for (int x = 0; x < w; x += 16)
        {
            Vector256<short> r0 = Load(src, x), r1 = Load(src, x + TmpStride), r2 = Load(src, x + 2 * TmpStride);
            for (int y = 0, d = x; y < h; y++, d += TmpStride)
            {
                var r3 = Load(src, d + 3 * TmpStride);
                Store(dst, d, Sum4(r0, r1, r2, r3, p0, p1, 6));
                (r0, r1, r2) = (r1, r2, r3);
            }
        }
    }

    // ------------------------------------------------------------------ rounding into the picture

    private static void RoundAvx2(byte[] dst, int dOff, int dStride, short[] p, int w, int h)
    {
        int shift = 14 - T.Depth;
        var round = Vector256.Create((short)(1 << (shift - 1)));
        for (int y = 0, s = 0; y < h; y++, dOff += dStride, s += TmpStride)
            for (int x = 0; x < w; x += 16)
                StoreClipped(dst, dOff + x * T.Size, Avx2.AddSaturate(Load(p, s + x), round) >> shift, w - x);
    }

    private static void AverageAvx2(byte[] dst, int dOff, int dStride, short[] a, short[] b, int w, int h)
    {
        int shift = 15 - T.Depth;
        var round = Vector256.Create((short)(1 << (shift - 1)));
        for (int y = 0, s = 0; y < h; y++, dOff += dStride, s += TmpStride)
            for (int x = 0; x < w; x += 16)
                StoreClipped(dst, dOff + x * T.Size, Avx2.AddSaturate(Avx2.AddSaturate(Load(a, s + x), Load(b, s + x)), round) >> shift, w - x);
    }

    /// <summary>(a * wa + b * wb + round >> shift) + offset with 32 bit intermediates.</summary>
    private static void WeightAvx2(byte[] dst, int dOff, int dStride, short[] a, short[] b, int w, int h, int wa, int wb, int round, int shift, int offset)
    {
        var weights = Vector256.Create((ushort)wa + (wb << 16)).AsInt16();
        Vector256<int> r = Vector256.Create(round), o = Vector256.Create(offset);
        for (int y = 0, s = 0; y < h; y++, dOff += dStride, s += TmpStride)
            for (int x = 0; x < w; x += 16)
            {
                Vector256<short> va = Load(a, s + x), vb = Load(b, s + x);
                var lo = ((Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(va, vb), weights) + r) >> shift) + o;
                var hi = ((Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(va, vb), weights) + r) >> shift) + o;
                StoreClipped(dst, dOff + x * T.Size, Avx2.PackSignedSaturate(lo, hi), w - x);
            }
    }
}
