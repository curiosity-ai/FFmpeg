// AVX2 versions of the motion compensation in HevcMc.cs, port of libavcodec/hevc/dsp_template.c and h26x/h2656_inter_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Hevc;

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

    /// <summary>What becomes of the results of an interpolation: n samples for the picture at o, or 14 bit numbers for the buffer at d.</summary>
    private interface IOut
    {
        static abstract void Store(byte[] dst, int o, short[] buf, int d, Vector256<short> v, int n);
        /// <summary>Two rows of up to 8 samples; the second one is <paramref name="step"/> numbers behind the first one in the buffer.</summary>
        static abstract void StoreTwo(byte[] dst, int o, int dStride, short[] buf, int d, int step, Vector256<short> v, int n);
    }

    /// <summary>put_hevc_*: into the buffer.</summary>
    private readonly struct IntermediateOut : IOut
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Store(byte[] dst, int o, short[] buf, int d, Vector256<short> v, int n) => v.CopyTo(new Span<short>(buf, d, 16));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void StoreTwo(byte[] dst, int o, int dStride, short[] buf, int d, int step, Vector256<short> v, int n)
        {
            v.GetLower().CopyTo(new Span<short>(buf, d, 8));
            v.GetUpper().CopyTo(new Span<short>(buf, d + step, 8));
        }
    }

    /// <summary>put_hevc_*_uni: rounded into the picture.</summary>
    private readonly struct RoundOut : IOut
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<short> Round(Vector256<short> v) => Avx2.AddSaturate(v, Vector256.Create((short)(1 << (13 - T.Depth)))) >> (14 - T.Depth);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Store(byte[] dst, int o, short[] buf, int d, Vector256<short> v, int n) => StoreClipped(dst, o, Round(v), n);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void StoreTwo(byte[] dst, int o, int dStride, short[] buf, int d, int step, Vector256<short> v, int n) => StoreTwoClipped(dst, o, dStride, Round(v), n);
    }

    /// <summary>put_hevc_*_bi: the average with the buffer into the picture.</summary>
    private readonly struct AverageOut : IOut
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<short> Average(Vector256<short> a, Vector256<short> b) =>
            Avx2.AddSaturate(Avx2.AddSaturate(a, b), Vector256.Create((short)(1 << (14 - T.Depth)))) >> (15 - T.Depth);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Store(byte[] dst, int o, short[] buf, int d, Vector256<short> v, int n) => StoreClipped(dst, o, Average(v, Load(buf, d)), n);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void StoreTwo(byte[] dst, int o, int dStride, short[] buf, int d, int step, Vector256<short> v, int n) =>
            StoreTwoClipped(dst, o, dStride, Average(v, TwoRows(buf, d)), n);
    }

    /// <summary>Clips to the sample range and stores the first <paramref name="n"/> (an even number up to 8) of each half to a row of its own.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreTwoClipped(byte[] a, int i, int stride, Vector256<short> v, int n)
    {
        if (T.Size == 1)
        {
            var b = Simd.PackUs(v);
            if (n == 8)
            {
                Simd.Store8(a, i, b);
                Simd.Store8(a, i + stride, Sse2.UnpackHigh(b.AsInt64(), b.AsInt64()).AsByte());
            }
            else
            {
                StorePart(a, i, b, n);
                StorePart(a, i + stride, Sse2.UnpackHigh(b.AsInt64(), b.AsInt64()).AsByte(), n);
            }
            return;
        }
        v = Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), Vector256.Create((short)((1 << T.Depth) - 1)));
        if (n == 8)
        {
            Simd.Store16(a, i, v.GetLower().AsByte());
            Simd.Store16(a, i + stride, v.GetUpper().AsByte());
        }
        else
        {
            StorePart(a, i, v.GetLower().AsByte(), 2 * n);
            StorePart(a, i + stride, v.GetUpper().AsByte(), 2 * n);
        }
    }

    private static void PutAvx2<TOut>(byte[] dst, int o, int dStride, short[] buf, short[] tmp, byte[] src, int off, int stride, int w, int h, int mx, int my, bool luma) where TOut : struct, IOut
    {
        if ((mx | my) == 0) CopyAvx2<TOut>(dst, o, dStride, buf, src, off, stride, w, h);
        else if (luma)
        {
            var fx = HevcTables.QpelFilters.Slice(mx * 8, 8);
            var fy = HevcTables.QpelFilters.Slice(my * 8, 8);
            if (my == 0) Horizontal8<TOut>(dst, o, dStride, buf, src, off, stride, w, h, fx);
            else if (mx == 0) Vertical8<TOut>(dst, o, dStride, buf, src, off - 3 * stride, stride, w, h, fy);
            else
            {
                Horizontal8<IntermediateOut>(null!, 0, 0, tmp, src, off - 3 * stride, stride, w, h + 7, fx);
                VerticalTmp8<TOut>(dst, o, dStride, buf, tmp, w, h, fy);
            }
        }
        else
        {
            var fx = HevcTables.EpelFilters.Slice(mx * 4, 4);
            var fy = HevcTables.EpelFilters.Slice(my * 4, 4);
            if (my == 0) Horizontal4<TOut>(dst, o, dStride, buf, src, off, stride, w, h, fx);
            else if (mx == 0) Vertical4<TOut>(dst, o, dStride, buf, src, off - stride, stride, w, h, fy);
            else
            {
                Horizontal4<IntermediateOut>(null!, 0, 0, tmp, src, off - stride, stride, w, h + 3, fx);
                VerticalTmp4<TOut>(dst, o, dStride, buf, tmp, w, h, fy);
            }
        }
    }

    private static void CopyAvx2<TOut>(byte[] dst, int o, int dStride, short[] buf, byte[] src, int off, int stride, int w, int h) where TOut : struct, IOut
    {
        for (int y = 0, d = 0; y < h; y++, d += TmpStride, o += dStride, off += stride)
            for (int x = 0; x < w; x += 16) TOut.Store(dst, o + x * T.Size, buf, d + x, Load(src, off + x * T.Size) << (14 - T.Depth), w - x);
    }

    private static void Horizontal8<TOut>(byte[] dst, int o, int dStride, short[] buf, byte[] src, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f) where TOut : struct, IOut
    {
        if (T.Size == 1)
        {
            if (w <= 8)
            {
                Horizontal8Narrow<TOut>(dst, o, dStride, buf, src, off, stride, w, h, f);
                return;
            }
            Vector256<sbyte> c0 = Pair8(f, 0), c1 = Pair8(f, 2), c2 = Pair8(f, 4), c3 = Pair8(f, 6);
            var s0 = Vector256.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8);
            Vector256<byte> two = Vector256.Create((byte)2), s1 = s0 + two, s2 = s1 + two, s3 = s2 + two;
            off -= 3;
            for (int y = 0, d = 0; y < h; y++, d += TmpStride, o += dStride, off += stride)
                for (int x = 0; x < w; x += 16)
                {
                    var v = Vector256.Create(Simd.Load16(src, off + x), Simd.Load16(src, off + x + 8));
                    var a = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s0), c0) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s1), c1);
                    var b = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s2), c2) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s3), c3);
                    TOut.Store(dst, o + x * T.Size, buf, d + x, a + b, w - x);
                }
            return;
        }
        Vector256<short> p0 = Pair16(f, 0), p1 = Pair16(f, 2), p2 = Pair16(f, 4), p3 = Pair16(f, 6);
        int shift = T.Depth - 8;
        off -= 6;
        for (int y = 0, d = 0; y < h; y++, d += TmpStride, o += dStride, off += stride)
            for (int x = 0; x < w; x += 16)
            {
                var r = new ReadOnlySpan<byte>(src, off + 2 * x, 46);
                var even = Avx2.MultiplyAddAdjacent(At(r, 0), p0) + Avx2.MultiplyAddAdjacent(At(r, 4), p1) +
                    Avx2.MultiplyAddAdjacent(At(r, 8), p2) + Avx2.MultiplyAddAdjacent(At(r, 12), p3);
                var odd = Avx2.MultiplyAddAdjacent(At(r, 2), p0) + Avx2.MultiplyAddAdjacent(At(r, 6), p1) +
                    Avx2.MultiplyAddAdjacent(At(r, 10), p2) + Avx2.MultiplyAddAdjacent(At(r, 14), p3);
                TOut.Store(dst, o + x * T.Size, buf, d + x, Interleave(even, odd, shift), w - x);
            }
    }

    private static void Horizontal4<TOut>(byte[] dst, int o, int dStride, short[] buf, byte[] src, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f) where TOut : struct, IOut
    {
        if (T.Size == 1)
        {
            if (w <= 8)
            {
                Horizontal4Narrow<TOut>(dst, o, dStride, buf, src, off, stride, w, h, f);
                return;
            }
            Vector256<sbyte> c0 = Pair8(f, 0), c1 = Pair8(f, 2);
            var s0 = Vector256.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8);
            var s1 = s0 + Vector256.Create((byte)2);
            off--;
            for (int y = 0, d = 0; y < h; y++, d += TmpStride, o += dStride, off += stride)
                for (int x = 0; x < w; x += 16)
                {
                    var v = Vector256.Create(Simd.Load16(src, off + x), Simd.Load16(src, off + x + 8));
                    TOut.Store(dst, o + x * T.Size, buf, d + x, Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s0), c0) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s1), c1), w - x);
                }
            return;
        }
        Vector256<short> p0 = Pair16(f, 0), p1 = Pair16(f, 2);
        int shift = T.Depth - 8;
        off -= 2;
        for (int y = 0, d = 0; y < h; y++, d += TmpStride, o += dStride, off += stride)
            for (int x = 0; x < w; x += 16)
            {
                var r = new ReadOnlySpan<byte>(src, off + 2 * x, 38);
                var even = Avx2.MultiplyAddAdjacent(At(r, 0), p0) + Avx2.MultiplyAddAdjacent(At(r, 4), p1);
                var odd = Avx2.MultiplyAddAdjacent(At(r, 2), p0) + Avx2.MultiplyAddAdjacent(At(r, 6), p1);
                TOut.Store(dst, o + x * T.Size, buf, d + x, Interleave(even, odd, shift), w - x);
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Horizontal8Narrow<TOut>(byte[] dst, int o, int dStride, short[] buf, byte[] src, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f) where TOut : struct, IOut
    {
        Vector256<sbyte> c0 = Pair8(f, 0), c1 = Pair8(f, 2), c2 = Pair8(f, 4), c3 = Pair8(f, 6);
        var s0 = Vector256.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8);
        Vector256<byte> two = Vector256.Create((byte)2), s1 = s0 + two, s2 = s1 + two, s3 = s2 + two;
        off -= 3;
        for (int d = 0, step = TmpStride; h > 0; h -= 2, d += 2 * TmpStride, o += 2 * dStride, off += 2 * stride)
        {
            if (h == 1) stride = step = 0;
            var v = TwoRows(src, off, stride);
            var a = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s0), c0) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s1), c1);
            var b = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s2), c2) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s3), c3);
            TOut.StoreTwo(dst, o, dStride, buf, d, step, a + b, w);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Horizontal4Narrow<TOut>(byte[] dst, int o, int dStride, short[] buf, byte[] src, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f) where TOut : struct, IOut
    {
        Vector256<sbyte> c0 = Pair8(f, 0), c1 = Pair8(f, 2);
        var s0 = Vector256.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8);
        var s1 = s0 + Vector256.Create((byte)2);
        off--;
        for (int d = 0, step = TmpStride; h > 0; h -= 2, d += 2 * TmpStride, o += 2 * dStride, off += 2 * stride)
        {
            if (h == 1) stride = step = 0;
            var v = TwoRows(src, off, stride);
            TOut.StoreTwo(dst, o, dStride, buf, d, step, Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s0), c0) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s1), c1), w);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VerticalTmp8Narrow<TOut>(byte[] dst, int o, int dStride, short[] buf, short[] src, int w, int h, ReadOnlySpan<sbyte> f) where TOut : struct, IOut
    {
        Vector256<short> p0 = Pair16(f, 0), p1 = Pair16(f, 2), p2 = Pair16(f, 4), p3 = Pair16(f, 6);
        const int s = TmpStride;
        Vector256<short> r0 = TwoRows(src, 0), r1 = TwoRows(src, s), r2 = TwoRows(src, 2 * s), r3 = TwoRows(src, 3 * s), r4 = TwoRows(src, 4 * s), r5 = TwoRows(src, 5 * s);
        // the height is even
        for (int y = 0, d = 0; y < h; y += 2, d += 2 * s, o += 2 * dStride)
        {
            Vector256<short> r6 = TwoRows(src, d + 6 * s), r7 = TwoRows(src, d + 7 * s);
            TOut.StoreTwo(dst, o, dStride, buf, d, s, Sum8(r0, r1, r2, r3, r4, r5, r6, r7, p0, p1, p2, p3, 6), w);
            (r0, r1, r2, r3, r4, r5) = (r2, r3, r4, r5, r6, r7);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VerticalTmp4Narrow<TOut>(byte[] dst, int o, int dStride, short[] buf, short[] src, int w, int h, ReadOnlySpan<sbyte> f) where TOut : struct, IOut
    {
        Vector256<short> p0 = Pair16(f, 0), p1 = Pair16(f, 2);
        const int s = TmpStride;
        Vector256<short> r0 = TwoRows(src, 0), r1 = TwoRows(src, s);
        for (int y = 0, d = 0; y < h; y += 2, d += 2 * s, o += 2 * dStride)
        {
            Vector256<short> r2 = TwoRows(src, d + 2 * s), r3 = TwoRows(src, d + 3 * s);
            TOut.StoreTwo(dst, o, dStride, buf, d, s, Sum4(r0, r1, r2, r3, p0, p1, 6), w);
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

    private static void Vertical8<TOut>(byte[] dst, int o, int dStride, short[] buf, byte[] src, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f) where TOut : struct, IOut
    {
        if (T.Size == 1)
        {
            Vector256<sbyte> c0 = Pair8(f, 0), c1 = Pair8(f, 2), c2 = Pair8(f, 4), c3 = Pair8(f, 6);
            for (int x = 0; x < w; x += 16)
            {
                int i = off + x, to = o + x;
                Vector256<byte> r0 = Row8(src, i), r1 = Row8(src, i += stride), r2 = Row8(src, i += stride), r3 = Row8(src, i += stride);
                Vector256<byte> r4 = Row8(src, i += stride), r5 = Row8(src, i += stride), r6 = Row8(src, i += stride);
                // the height is even
                for (int y = 0, d = x; y < h; y += 2, d += 2 * TmpStride, to += 2 * dStride)
                {
                    Vector256<byte> r7 = Row8(src, i += stride), r8 = Row8(src, i += stride);
                    TOut.Store(dst, to, buf, d, MulAdd(r0, r1, c0) + MulAdd(r2, r3, c1) + MulAdd(r4, r5, c2) + MulAdd(r6, r7, c3), w - x);
                    TOut.Store(dst, to + dStride, buf, d + TmpStride, MulAdd(r1, r2, c0) + MulAdd(r3, r4, c1) + MulAdd(r5, r6, c2) + MulAdd(r7, r8, c3), w - x);
                    (r0, r1, r2, r3, r4, r5, r6) = (r2, r3, r4, r5, r6, r7, r8);
                }
            }
            return;
        }
        Vector256<short> p0 = Pair16(f, 0), p1 = Pair16(f, 2), p2 = Pair16(f, 4), p3 = Pair16(f, 6);
        for (int x = 0; x < w; x += 16)
            for (int y = 0, d = x, i = off + 2 * x, to = o + 2 * x; y < h; y++, d += TmpStride, i += stride, to += dStride)
                TOut.Store(dst, to, buf, d, Sum8(Load(src, i), Load(src, i + stride), Load(src, i + 2 * stride), Load(src, i + 3 * stride), Load(src, i + 4 * stride),
                    Load(src, i + 5 * stride), Load(src, i + 6 * stride), Load(src, i + 7 * stride), p0, p1, p2, p3, T.Depth - 8), w - x);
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

    private static void VerticalTmp8<TOut>(byte[] dst, int o, int dStride, short[] buf, short[] src, int w, int h, ReadOnlySpan<sbyte> f) where TOut : struct, IOut
    {
        if (w <= 8)
        {
            VerticalTmp8Narrow<TOut>(dst, o, dStride, buf, src, w, h, f);
            return;
        }
        Vector256<short> p0 = Pair16(f, 0), p1 = Pair16(f, 2), p2 = Pair16(f, 4), p3 = Pair16(f, 6);
        const int s = TmpStride;
        for (int x = 0; x < w; x += 16)
        {
            Vector256<short> r0 = Load(src, x), r1 = Load(src, x + s), r2 = Load(src, x + 2 * s), r3 = Load(src, x + 3 * s), r4 = Load(src, x + 4 * s);
            Vector256<short> r5 = Load(src, x + 5 * s), r6 = Load(src, x + 6 * s);
            for (int y = 0, d = x, to = o + x * T.Size; y < h; y += 2, d += 2 * s, to += 2 * dStride)
            {
                Vector256<short> r7 = Load(src, d + 7 * s), r8 = Load(src, d + 8 * s);
                TOut.Store(dst, to, buf, d, Sum8(r0, r1, r2, r3, r4, r5, r6, r7, p0, p1, p2, p3, 6), w - x);
                TOut.Store(dst, to + dStride, buf, d + s, Sum8(r1, r2, r3, r4, r5, r6, r7, r8, p0, p1, p2, p3, 6), w - x);
                (r0, r1, r2, r3, r4, r5, r6) = (r2, r3, r4, r5, r6, r7, r8);
            }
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

    private static void Vertical4<TOut>(byte[] dst, int o, int dStride, short[] buf, byte[] src, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f) where TOut : struct, IOut
    {
        if (T.Size == 1)
        {
            Vector256<sbyte> c0 = Pair8(f, 0), c1 = Pair8(f, 2);
            for (int x = 0; x < w; x += 16)
            {
                int i = off + x, to = o + x;
                Vector256<byte> r0 = Row8(src, i), r1 = Row8(src, i += stride), r2 = Row8(src, i += stride);
                for (int y = 0, d = x; y < h; y++, d += TmpStride, to += dStride)
                {
                    var r3 = Row8(src, i += stride);
                    TOut.Store(dst, to, buf, d, MulAdd(r0, r1, c0) + MulAdd(r2, r3, c1), w - x);
                    (r0, r1, r2) = (r1, r2, r3);
                }
            }
            return;
        }
        Vector256<short> p0 = Pair16(f, 0), p1 = Pair16(f, 2);
        for (int x = 0; x < w; x += 16)
        {
            int i = off + 2 * x, to = o + 2 * x;
            Vector256<short> r0 = Load(src, i), r1 = Load(src, i += stride), r2 = Load(src, i += stride);
            for (int y = 0, d = x; y < h; y++, d += TmpStride, to += dStride)
            {
                var r3 = Load(src, i += stride);
                TOut.Store(dst, to, buf, d, Sum4(r0, r1, r2, r3, p0, p1, T.Depth - 8), w - x);
                (r0, r1, r2) = (r1, r2, r3);
            }
        }
    }

    private static void VerticalTmp4<TOut>(byte[] dst, int o, int dStride, short[] buf, short[] src, int w, int h, ReadOnlySpan<sbyte> f) where TOut : struct, IOut
    {
        if (w <= 8)
        {
            VerticalTmp4Narrow<TOut>(dst, o, dStride, buf, src, w, h, f);
            return;
        }
        Vector256<short> p0 = Pair16(f, 0), p1 = Pair16(f, 2);
        for (int x = 0; x < w; x += 16)
        {
            int to = o + x * T.Size;
            Vector256<short> r0 = Load(src, x), r1 = Load(src, x + TmpStride), r2 = Load(src, x + 2 * TmpStride);
            for (int y = 0, d = x; y < h; y++, d += TmpStride, to += dStride)
            {
                var r3 = Load(src, d + 3 * TmpStride);
                TOut.Store(dst, to, buf, d, Sum4(r0, r1, r2, r3, p0, p1, 6), w - x);
                (r0, r1, r2) = (r1, r2, r3);
            }
        }
    }

    // ------------------------------------------------------------------ weighted prediction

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
