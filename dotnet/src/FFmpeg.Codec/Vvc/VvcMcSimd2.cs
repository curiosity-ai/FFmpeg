// AVX2 and AVX-512 kernels of the inter prediction in VvcDspInter.cs, port of libavcodec/vvc/inter_template.c and h26x/h2656_inter_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.CPort;
using FFmpeg.Codec.Dsp;
using static FFmpeg.Codec.Vvc.Vvc;

namespace FFmpeg.Codec.Vvc;

/// <summary>
/// Intermediate blocks have rows of 128 samples, so the kernels may write whole vectors past a narrower block. One row more than
/// asked for may be written too.
/// </summary>
internal sealed partial class VvcDsp<P>
{
    private static bool Simd512 { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Avx512BW.IsSupported && Avx512BW.VL.IsSupported && P.Depth <= 12; }

    /// <summary>Rows of samples as 16 bit values.</summary>
    private interface IRows
    {
        static abstract Vector256<short> Load16(byte[] a, short[] b, int i);
        static abstract Vector128<short> Load8(byte[] a, short[] b, int i);
        static abstract int Step { get; }
    }

    private readonly struct Pixels : IRows
    {
        public static int Step => P.Size;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> Load16(byte[] a, short[] b, int i) => Load(a, i);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Load8(byte[] a, short[] b, int i) => LoadHalf(a, i);
    }

    private readonly struct Shorts : IRows
    {
        public static int Step => 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> Load16(byte[] a, short[] b, int i) => Load(b, i);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<short> Load8(byte[] a, short[] b, int i) => Vector128.Create(new ReadOnlySpan<short>(b, i, 8));
    }

    /// <summary>8 samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> LoadHalf(byte[] a, int i) =>
        P.Size == 1 ? Vector128.WidenLower(Simd.Load8(a, i)).AsInt16() : Simd.Load16(a, i).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(short[] a, int i, Vector128<short> v) => v.CopyTo(new Span<short>(a, i, 8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<short> Load32(byte[] a, int i) => P.Size == 1
        ? Avx512BW.ConvertToVector512Int16(Vector256.Create(new ReadOnlySpan<byte>(a, i, 32)))
        : Vector512.Create(new ReadOnlySpan<byte>(a, i, 64)).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<short> Pair512(int a, int b) => Vector512.Create((ushort)a + (b << 16)).AsInt16();

    private static Vector512<short> Interleave512
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector512.Create((short)0, 32, 1, 33, 2, 34, 3, 35, 4, 36, 5, 37, 6, 38, 7, 39, 8, 40, 9, 41, 10, 42, 11, 43, 12, 44, 13, 45, 14, 46, 15, 47);
    }

    // ------------------------------------------------------------------ interpolation

    /// <summary>Two rows of 8 or one row of 16 results at a time; the pairs of neighbouring samples come from permutations.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Horizontal512(short[] dst, int d, byte[] src, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f)
    {
        bool eight = f.Length == 8;
        Vector512<short> c0 = Pair512(f[0], f[1]), c1 = Pair512(f[2], f[3]);
        Vector512<short> c2 = eight ? Pair512(f[4], f[5]) : default, c3 = eight ? Pair512(f[6], f[7]) : default;
        int shift = P.Depth - 8;
        off -= eight ? 3 * P.Size : P.Size;
        var two = Vector512.Create((short)2);
        var i0 = w <= 8
            ? Vector512.Create((short)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 16, 17, 17, 18, 18, 19, 19, 20, 20, 21, 21, 22, 22, 23, 23, 24)
            : Vector512.Create((short)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13, 14, 14, 15, 15, 16);
        Vector512<short> i1 = i0 + two, i2 = i1 + two, i3 = i2 + two;
        if (w <= 8)
        {
            for (int y = 0; y < h; y += 2, d += 2 * S, off += 2 * stride)
            {
                // the last row of an odd number of rows is done twice
                var v = Vector512.Create(Load(src, off), Load(src, y + 1 < h ? off + stride : off));
                var sum = Avx512BW.MultiplyAddAdjacent(Avx512BW.PermuteVar32x16(v, i0), c0) + Avx512BW.MultiplyAddAdjacent(Avx512BW.PermuteVar32x16(v, i1), c1);
                if (eight) sum += Avx512BW.MultiplyAddAdjacent(Avx512BW.PermuteVar32x16(v, i2), c2) + Avx512BW.MultiplyAddAdjacent(Avx512BW.PermuteVar32x16(v, i3), c3);
                var r = Avx512F.ConvertToVector256Int16(sum >> shift);
                Store(dst, d, r.GetLower());
                Store(dst, d + S, r.GetUpper());
            }
            return;
        }
        for (int y = 0; y < h; y++, d += S, off += stride)
            for (int x = 0; x < w; x += 16)
            {
                var v = Load32(src, off + x * P.Size);
                var sum = Avx512BW.MultiplyAddAdjacent(Avx512BW.PermuteVar32x16(v, i0), c0) + Avx512BW.MultiplyAddAdjacent(Avx512BW.PermuteVar32x16(v, i1), c1);
                if (eight) sum += Avx512BW.MultiplyAddAdjacent(Avx512BW.PermuteVar32x16(v, i2), c2) + Avx512BW.MultiplyAddAdjacent(Avx512BW.PermuteVar32x16(v, i3), c3);
                Store(dst, d + x, Avx512F.ConvertToVector256Int16(sum >> shift));
            }
    }

    /// <summary>Up to 8 results per row, two rows at a time.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void HorizontalNarrow(short[] dst, int d, byte[] src, int off, int stride, int h, ReadOnlySpan<sbyte> f)
    {
        bool eight = f.Length == 8;
        Vector256<short> c0 = Pair(f[0], f[1]), c1 = Pair(f[2], f[3]);
        Vector256<short> c2 = eight ? Pair(f[4], f[5]) : default, c3 = eight ? Pair(f[6], f[7]) : default;
        int shift = P.Depth - 8;
        off -= eight ? 3 * P.Size : P.Size;
        for (int y = 0; y < h; y += 2, d += 2 * S, off += 2 * stride)
        {
            int p = off, q = y + 1 < h ? off + stride : off;
            var even = Madd(Rows2(src, p, q, 0), c0) + Madd(Rows2(src, p, q, 2), c1);
            var odd = Madd(Rows2(src, p, q, 1), c0) + Madd(Rows2(src, p, q, 3), c1);
            if (eight)
            {
                even += Madd(Rows2(src, p, q, 4), c2) + Madd(Rows2(src, p, q, 6), c3);
                odd += Madd(Rows2(src, p, q, 5), c2) + Madd(Rows2(src, p, q, 7), c3);
            }
            var r = Interleave(even, odd, shift);
            Store(dst, d, r.GetLower());
            Store(dst, d + S, r.GetUpper());
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Rows2(byte[] a, int p, int q, int i) => Vector256.Create(LoadHalf(a, p + i * P.Size), LoadHalf(a, q + i * P.Size));

    /// <summary>16 columns at a time: interleaved pairs of rows, of which each serves for several results.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Vertical512<T>(short[] dst, int d0, byte[] a, short[] b, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f, int shift) where T : struct, IRows
    {
        Vector512<short> c0 = Pair512(f[0], f[1]), c1 = Pair512(f[2], f[3]), zip = Interleave512;
        if (f.Length == 4)
        {
            for (int x = 0; x < w; x += 16)
            {
                int o = off + x * T.Step;
                Vector512<short> r0 = T.Load16(a, b, o).ToVector512(), r1 = T.Load16(a, b, o += stride).ToVector512(), r2 = T.Load16(a, b, o += stride).ToVector512();
                Vector512<short> p0 = Avx512BW.PermuteVar32x16x2(r0, zip, r1), p1 = Avx512BW.PermuteVar32x16x2(r1, zip, r2);
                for (int y = 0, d = d0 + x; y < h; y++, d += S)
                {
                    r1 = T.Load16(a, b, o += stride).ToVector512();
                    var p2 = Avx512BW.PermuteVar32x16x2(r2, zip, r1);
                    r2 = r1;
                    Store(dst, d, Avx512F.ConvertToVector256Int16((Avx512BW.MultiplyAddAdjacent(p0, c0) + Avx512BW.MultiplyAddAdjacent(p2, c1)) >> shift));
                    (p0, p1) = (p1, p2);
                }
            }
            return;
        }
        Vector512<short> c2 = Pair512(f[4], f[5]), c3 = Pair512(f[6], f[7]);
        for (int x = 0; x < w; x += 16)
        {
            int o = off + x * T.Step;
            Vector512<short> r = T.Load16(a, b, o).ToVector512(), s = T.Load16(a, b, o += stride).ToVector512();
            var p0 = Avx512BW.PermuteVar32x16x2(r, zip, s);
            r = T.Load16(a, b, o += stride).ToVector512();
            var p1 = Avx512BW.PermuteVar32x16x2(s, zip, r);
            s = T.Load16(a, b, o += stride).ToVector512();
            var p2 = Avx512BW.PermuteVar32x16x2(r, zip, s);
            r = T.Load16(a, b, o += stride).ToVector512();
            var p3 = Avx512BW.PermuteVar32x16x2(s, zip, r);
            s = T.Load16(a, b, o += stride).ToVector512();
            var p4 = Avx512BW.PermuteVar32x16x2(r, zip, s);
            r = T.Load16(a, b, o += stride).ToVector512();
            var p5 = Avx512BW.PermuteVar32x16x2(s, zip, r);
            for (int y = 0, d = d0 + x; y < h; y += 2, d += 2 * S)
            {
                s = T.Load16(a, b, o += stride).ToVector512();
                var p6 = Avx512BW.PermuteVar32x16x2(r, zip, s);
                Store(dst, d, Avx512F.ConvertToVector256Int16((Avx512BW.MultiplyAddAdjacent(p0, c0) + Avx512BW.MultiplyAddAdjacent(p2, c1) +
                    Avx512BW.MultiplyAddAdjacent(p4, c2) + Avx512BW.MultiplyAddAdjacent(p6, c3)) >> shift));
                r = T.Load16(a, b, o += stride).ToVector512();
                var p7 = Avx512BW.PermuteVar32x16x2(s, zip, r);
                Store(dst, d + S, Avx512F.ConvertToVector256Int16((Avx512BW.MultiplyAddAdjacent(p1, c0) + Avx512BW.MultiplyAddAdjacent(p3, c1) +
                    Avx512BW.MultiplyAddAdjacent(p5, c2) + Avx512BW.MultiplyAddAdjacent(p7, c3)) >> shift));
                (p0, p1, p2, p3, p4, p5) = (p2, p3, p4, p5, p6, p7);
            }
        }
    }

    /// <summary>8 samples, 4 in the low half of each lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Spread(Vector128<short> v) => Avx2.Permute4x64(v.ToVector256().AsInt64(), 0x10).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Narrow8(Vector256<int> v) => Avx512F.VL.IsSupported
        ? Avx512F.VL.ConvertToVector128Int16(v)
        : Avx2.Permute4x64(Avx2.PackSignedSaturate(v, v).AsInt64(), 0x08).AsInt16().GetLower();

    /// <summary>8 columns at a time.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VerticalNarrow<T>(short[] dst, int d0, byte[] a, short[] b, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f, int shift) where T : struct, IRows
    {
        Vector256<short> c0 = Pair(f[0], f[1]), c1 = Pair(f[2], f[3]);
        if (f.Length == 4)
        {
            for (int x = 0; x < w; x += 8)
            {
                int o = off + x * T.Step;
                Vector256<short> r0 = Spread(T.Load8(a, b, o)), r1 = Spread(T.Load8(a, b, o += stride)), r2 = Spread(T.Load8(a, b, o += stride));
                Vector256<short> p0 = Avx2.UnpackLow(r0, r1), p1 = Avx2.UnpackLow(r1, r2);
                for (int y = 0, d = d0 + x; y < h; y++, d += S)
                {
                    r1 = Spread(T.Load8(a, b, o += stride));
                    var p2 = Avx2.UnpackLow(r2, r1);
                    r2 = r1;
                    Store(dst, d, Narrow8((Madd(p0, c0) + Madd(p2, c1)) >> shift));
                    (p0, p1) = (p1, p2);
                }
            }
            return;
        }
        Vector256<short> c2 = Pair(f[4], f[5]), c3 = Pair(f[6], f[7]);
        for (int x = 0; x < w; x += 8)
        {
            int o = off + x * T.Step;
            Vector256<short> r = Spread(T.Load8(a, b, o)), s = Spread(T.Load8(a, b, o += stride));
            var p0 = Avx2.UnpackLow(r, s);
            r = Spread(T.Load8(a, b, o += stride));
            var p1 = Avx2.UnpackLow(s, r);
            s = Spread(T.Load8(a, b, o += stride));
            var p2 = Avx2.UnpackLow(r, s);
            r = Spread(T.Load8(a, b, o += stride));
            var p3 = Avx2.UnpackLow(s, r);
            s = Spread(T.Load8(a, b, o += stride));
            var p4 = Avx2.UnpackLow(r, s);
            r = Spread(T.Load8(a, b, o += stride));
            var p5 = Avx2.UnpackLow(s, r);
            for (int y = 0, d = d0 + x; y < h; y += 2, d += 2 * S)
            {
                s = Spread(T.Load8(a, b, o += stride));
                var p6 = Avx2.UnpackLow(r, s);
                Store(dst, d, Narrow8((Madd(p0, c0) + Madd(p2, c1) + Madd(p4, c2) + Madd(p6, c3)) >> shift));
                r = Spread(T.Load8(a, b, o += stride));
                var p7 = Avx2.UnpackLow(s, r);
                Store(dst, d + S, Narrow8((Madd(p1, c0) + Madd(p3, c1) + Madd(p5, c2) + Madd(p7, c3)) >> shift));
                (p0, p1, p2, p3, p4, p5) = (p2, p3, p4, p5, p6, p7);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Copy(short[] dst, int d, byte[] src, int off, int stride, int w, int h)
    {
        if (w <= 8)
            for (int y = 0; y < h; y++, d += S, off += stride) Store(dst, d, LoadHalf(src, off) << (14 - P.Depth));
        else
            for (int y = 0; y < h; y++, d += S, off += stride)
                for (int x = 0; x < w; x += 16) Store(dst, d + x, Load(src, off + x * P.Size) << (14 - P.Depth));
    }

    private void InterpolateAvx2(short[] dst, int d, byte[] src, int off, int stride, int h, HPtr<sbyte> hf, HPtr<sbyte> vf, int w, bool chroma, int mx, int my)
    {
        if ((mx | my) == 0)
        {
            Copy(dst, d, src, off, stride, w, h);
            return;
        }
        int taps = chroma ? 4 : 8;
        if (my == 0)
        {
            Horizontal(dst, d, src, off, stride, w, h, hf.Span(taps));
            return;
        }
        int before = chroma ? 1 : 3;
        off -= before * stride;
        if (mx == 0)
        {
            // an even number of rows, so nothing is read past the last one
            if (Simd512 && w > 8) Vertical512<Pixels>(dst, d, src, _hv, off, stride, w, h, vf.Span(taps), P.Depth - 8);
            else VerticalNarrow<Pixels>(dst, d, src, _hv, off, stride, w, h, vf.Span(taps), P.Depth - 8);
            return;
        }
        Horizontal(_hv, 0, src, off, stride, w, h + taps - 1, hf.Span(taps));
        if (Simd512 && w > 8) Vertical512<Shorts>(dst, d, src, _hv, 0, S, w, h, vf.Span(taps), 6);
        else VerticalNarrow<Shorts>(dst, d, src, _hv, 0, S, w, h, vf.Span(taps), 6);
    }

    private static void Horizontal(short[] dst, int d, byte[] src, int off, int stride, int w, int h, ReadOnlySpan<sbyte> f)
    {
        if (Simd512) Horizontal512(dst, d, src, off, stride, w, h, f);
        else if (w <= 8) HorizontalNarrow(dst, d, src, off, stride, h, f);
        else if (f.Length == 4) Horizontal4(dst, d, src, off, stride, w, h, f);
        else Horizontal8(dst, d, src, off, stride, w, h, f);
    }

    // ------------------------------------------------------------------ edges

    /// <summary>
    /// The samples of a block with coordinates clamped to a rectangle of w x h samples; (x, y) is the position of the block in it and
    /// <paramref name="s"/> the offset of the first sample of the block. For at most 64 bytes in a row.
    /// </summary>
    private static bool ClampedCopy(byte[] dst, int d, int dstStride, byte[] src, int s, int srcStride, int blockW, int blockH, int x, int y, int w, int h)
    {
        int bytes = blockW * P.Size, first = Math.Clamp(y, 0, h - 1), last = Math.Clamp(y + blockH - 1, 0, h - 1);
        int left = s - x * P.Size, right = left + (w - 1) * P.Size;
        if (bytes > 64 || s + (first - y) * srcStride < 0 || s + (last - y) * srcStride + 64 > src.Length) return false;
        // positions below lo are left of the rectangle, positions of hi and above right of it
        var index = Vector256.Create((sbyte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31);
        int lo = Math.Clamp(-x * P.Size, 0, 64), hi = Math.Clamp((w - x) * P.Size, 0, 64);
        Vector256<sbyte> index1 = index + Vector256.Create((sbyte)32), l = Vector256.Create((sbyte)lo), r = Vector256.Create((sbyte)(hi - 1));
        Vector256<byte> l0 = Vector256.GreaterThan(l, index).AsByte(), l1 = Vector256.GreaterThan(l, index1).AsByte();
        Vector256<byte> r0 = Vector256.GreaterThan(index, r).AsByte(), r1 = Vector256.GreaterThan(index1, r).AsByte();
        for (int i = 0; i < blockH; i++, d += dstStride)
        {
            int row = (Math.Clamp(y + i, 0, h - 1) - y) * srcStride;
            Vector256<byte> a = Edge(src, left + row), b = Edge(src, right + row);
            var v = Vector256.Create(new ReadOnlySpan<byte>(src, s + row, 32));
            Avx2.BlendVariable(Avx2.BlendVariable(v, a, l0), b, r0).CopyTo(new Span<byte>(dst, d, 32));
            if (bytes <= 32) continue;
            v = Vector256.Create(new ReadOnlySpan<byte>(src, s + row + 32, 32));
            Avx2.BlendVariable(Avx2.BlendVariable(v, a, l1), b, r1).CopyTo(new Span<byte>(dst, d + 32, 32));
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Edge(byte[] a, int i) => P.Size == 1 ? Vector256.Create(a[i]) : Vector256.Create((ushort)P.Get(a, i)).AsByte();

    // ------------------------------------------------------------------ BDOF

    /// <summary>One row, shifted by 6, with its neighbours; the gradient of a prediction.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> GradientX(Vector256<short> v, int before, int after, int w)
    {
        if (w == 8) v = Vector256.Create(v.GetLower(), Vector128.CreateScalar((short)(after << (14 - P.Depth) >> 6)));
        var next = w == 8 ? Vector256<short>.Zero : Vector256.CreateScalar((short)(after << (14 - P.Depth) >> 6));
        var right = Avx2.AlignRight(Avx2.Permute2x128(v, next, 0x21), v, 2);
        var left = Avx2.AlignRight(v, Avx2.Permute2x128(Vector256.Create((short)(before << (14 - P.Depth) >> 6)), v, 0x20), 14);
        return right - left;
    }

    private readonly short[] _dh = new short[16 * 16], _dv = new short[16 * 16];
    /// <summary>For each of the five terms and each row of 4x4 blocks: its first row, its last row, the sum of its rows.</summary>
    private readonly short[] _terms = new short[4 * 5 * 3 * 16];

    /// <summary>
    /// Bi-directional optical flow. The sources are the integer samples at the position of the block, for the samples around it.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void BdofAvx2(byte[] dst, int o, int stride, short[] a, int ao, short[] b, int bo, byte[] sa, int sao, int sas, byte[] sb, int sbo, int sbs, int w, int h)
    {
        const int V = 16, Term = 3 * V, Row = 5 * Term;
        short[] terms = _terms, gradX = _dh, gradY = _dv;
        int up = 14 - P.Depth, blocks = h >> 2;
        Vector256<short> a0 = Load(sa, sao - sas) << up >> 6, b0 = Load(sb, sbo - sbs) << up >> 6;
        Vector256<short> ra = Load(a, ao), rb = Load(b, bo);
        Vector256<short> a1 = ra >> 6, b1 = rb >> 6;
        Vector256<short> t0 = default, t1 = default, t2 = default, t3 = default, t4 = default;
        for (int y = 0; y < h; y++)
        {
            Vector256<short> na = y + 1 < h ? Load(a, ao + (y + 1) * S) : Load(sa, sao + h * sas) << up, nb = y + 1 < h ? Load(b, bo + (y + 1) * S) : Load(sb, sbo + h * sbs) << up;
            Vector256<short> a2 = na >> 6, b2 = nb >> 6;
            int pa = sao + y * sas, pb = sbo + y * sbs;
            Vector256<short> ha = GradientX(a1, P.Get(sa, pa - P.Size), P.Get(sa, pa + w * P.Size), w), hb = GradientX(b1, P.Get(sb, pb - P.Size), P.Get(sb, pb + w * P.Size), w);
            Vector256<short> va = a2 - a0, vb = b2 - b0;
            Store(gradX, y * 16, ha - hb);
            Store(gradY, y * 16, va - vb);
            Vector256<short> th = (ha + hb) >> 1, tv = (va + vb) >> 1, diff = (rb >> 4) - (ra >> 4);
            Vector256<short> x0 = Vector256.Abs(th), x1 = Vector256.Abs(tv), x2 = Avx2.Sign(th, tv), x3 = Avx2.Sign(diff, th), x4 = Avx2.Sign(diff, tv);
            (a0, a1, b0, b1, ra, rb) = (a1, a2, b1, b2, na, nb);
            int k = (y >> 2) * Row;
            if ((y & 3) == 0)
            {
                (t0, t1, t2, t3, t4) = (x0, x1, x2, x3, x4);
                Store(terms, k, x0);
                Store(terms, k + Term, x1);
                Store(terms, k + 2 * Term, x2);
                Store(terms, k + 3 * Term, x3);
                Store(terms, k + 4 * Term, x4);
                continue;
            }
            (t0, t1, t2, t3, t4) = (t0 + x0, t1 + x1, t2 + x2, t3 + x3, t4 + x4);
            if ((y & 3) != 3) continue;
            Store(terms, k + V, x0);
            Store(terms, k + Term + V, x1);
            Store(terms, k + 2 * Term + V, x2);
            Store(terms, k + 3 * Term + V, x3);
            Store(terms, k + 4 * Term + V, x4);
            Store(terms, k + 2 * V, t0);
            Store(terms, k + Term + 2 * V, t1);
            Store(terms, k + 2 * Term + 2 * V, t2);
            Store(terms, k + 3 * Term + 2 * V, t3);
            Store(terms, k + 4 * Term + 2 * V, t4);
        }

        int shift = 15 - P.Depth;
        var round = Vector256.Create(1 << (shift - 1));
        var ones = Vector256<short>.One;
        var limit = Vector256.Create(15);
        for (int i = 0; i < blocks; i++)
        {
            int k = i * Row, before = i > 0 ? k - Row + V : k, after = i + 1 < blocks ? k + Row : k + V;
            Vector256<int> xx = Window(terms, before, k + 2 * V, after, w), yy = Window(terms, before + Term, k + Term + 2 * V, after + Term, w);
            Vector256<int> xy = Window(terms, before + 2 * Term, k + 2 * Term + 2 * V, after + 2 * Term, w);
            Vector256<int> dx = Window(terms, before + 3 * Term, k + 3 * Term + 2 * V, after + 3 * Term, w), dy = Window(terms, before + 4 * Term, k + 4 * Term + 2 * V, after + 4 * Term, w);
            var vx = Vector256.Min(Vector256.Max(Avx2.ShiftRightArithmeticVariable(dx << 2, Log2(xx)), -limit), limit) & Vector256.GreaterThan(xx, Vector256<int>.Zero);
            var vy = (dy << 2) - (Avx2.MultiplyLow(vx, xy) >> 1);
            vy = Vector256.Min(Vector256.Max(Avx2.ShiftRightArithmeticVariable(vy, Log2(yy)), -limit), limit) & Vector256.GreaterThan(yy, Vector256<int>.Zero);
            var v = vx & Vector256.Create(0xffff) | vy << 16;
            Vector256<short> v0 = Avx2.Shuffle(v, 0x00).AsInt16(), v1 = Avx2.Shuffle(v, 0xAA).AsInt16();
            for (int y = 4 * i; y < 4 * i + 4; y++)
            {
                Vector256<short> p = Load(a, ao + y * S), q = Load(b, bo + y * S), gx = Load(gradX, y * 16), gy = Load(gradY, y * 16);
                var lo = (Madd(Avx2.UnpackLow(p, q), ones) + Madd(Avx2.UnpackLow(gx, gy), v0) + round) >> shift;
                var hi = (Madd(Avx2.UnpackHigh(p, q), ones) + Madd(Avx2.UnpackHigh(gx, gy), v1) + round) >> shift;
                StoreClipped(dst, o + y * stride, Avx2.PackSignedSaturate(lo, hi), w);
            }
        }
    }

    /// <summary>floor(log2(v)) of small positive values as shift counts.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Log2(Vector256<int> v) => ((Avx.ConvertToVector256Single(v).AsInt32() >> 23) - Vector256.Create(127)).AsUInt32();

    /// <summary>The sums over 6x6 samples around each 4x4 block, in the even elements.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Window(short[] t, int before, int sum, int after, int w)
    {
        var v = Load(t, before) + Load(t, sum) + Load(t, after);
        var s = Madd(v, Vector256<short>.One);
        var e = w == 8
            ? Vector256.Shuffle(v, Vector256.Create((short)0, 4, 0, 4, 3, 7, 3, 7, 0, 4, 0, 4, 3, 7, 3, 7))
            : Vector256.Shuffle(v, Vector256.Create((short)0, 4, 0, 4, 3, 8, 3, 8, 7, 12, 7, 12, 11, 15, 11, 15));
        return s + Avx2.Shuffle(s, 0xB1) + Madd(e, Vector256<short>.One);
    }

    // ------------------------------------------------------------------ PROF

    /// <summary>The interpolated 4x4 block with the integer samples around it: rows of 8 from (-1, -1).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ProfFetchAvx2(short[] tmp, int o, byte[] src, int off, int stride, HPtr<sbyte> hf, HPtr<sbyte> vf, int mx, int my)
    {
        short[] put = _put;
        InterpolateAvx2(put, 0, src, off, stride, 4, hf, vf, 4, false, mx, my);
        off += ((mx >> 3) - 1) * P.Size + ((my >> 3) - 1) * stride;
        o -= 1 + S;
        Store(tmp, o, LoadHalf(src, off) << (14 - P.Depth));
        for (int y = 0; y < 4; y++)
        {
            off += stride;
            o += S;
            var v = Sse2.ShiftLeftLogical128BitLane(Vector128.Create(new ReadOnlySpan<short>(put, y * S, 8)), 2);
            Store(tmp, o, Sse41.Blend(LoadHalf(src, off) << (14 - P.Depth), v, 0x1E));
        }
        Store(tmp, o + S, LoadHalf(src, off + stride) << (14 - P.Depth));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Half(short[] a, int i) => Vector128.Create(new ReadOnlySpan<short>(a, i, 8));

    /// <summary>The refined 4x4 block: rows 0 and 1, rows 2 and 3.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Prof4x4(short[] a, int o, HPtr<short> diffX, HPtr<short> diffY, out Vector256<int> r01, out Vector256<int> r23)
    {
        o--;
        Vector128<short> r0 = Half(a, o), r1 = Half(a, o + S), r2 = Half(a, o + 2 * S), r3 = Half(a, o + 3 * S);
        Vector256<short> v0 = Vector256.Create(r0, r1), v2 = Vector256.Create(r2, r3), s0 = v0 >> 6, s2 = v2 >> 6;
        Vector256<short> m = Vector256.Create(r1, r2) >> 6, u = Vector256.Create(Half(a, o - S), r0) >> 6, l = Vector256.Create(r3, Half(a, o + 4 * S)) >> 6;
        Vector256<long> dx = Load(diffX.A!, diffX.O).AsInt64(), dy = Load(diffY.A!, diffY.O).AsInt64();
        r01 = ProfRows(v0, s0, m - u, Avx2.UnpackLow(Avx2.Permute4x64(dx, 0x10).AsInt16(), Avx2.Permute4x64(dy, 0x10).AsInt16()));
        r23 = ProfRows(v2, s2, l - m, Avx2.UnpackLow(Avx2.Permute4x64(dx, 0x32).AsInt16(), Avx2.Permute4x64(dy, 0x32).AsInt16()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> ProfRows(Vector256<short> v, Vector256<short> s, Vector256<short> gv, Vector256<short> d)
    {
        var gh = Avx2.ShiftRightLogical128BitLane(s, 4) - s;
        var limit = Vector256.Create(1 << Math.Max(13, P.Depth + 1));
        var r = Madd(Avx2.UnpackLow(gh, Avx2.ShiftRightLogical128BitLane(gv, 2)), d);
        r = Vector256.Min(Vector256.Max(r, -limit), limit - Vector256<int>.One);
        v = Avx2.ShiftRightLogical128BitLane(v, 2);
        return r + (Avx2.UnpackLow(v, v).AsInt32() >> 16);
    }

    /// <summary>Clips and stores 4 rows of 4 samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store4x4(byte[] dst, int o, int stride, Vector256<int> r01, Vector256<int> r23)
    {
        var v = Avx2.PackSignedSaturate(r01, r23); // rows 0, 2, 1, 3
        if (P.Size == 1)
        {
            var b = Avx2.PackUnsignedSaturate(v, v).AsInt32();
            Simd.Store4(dst, o, b.GetLower().AsByte());
            Simd.Store4(dst, o + stride, b.GetUpper().AsByte());
            Simd.Store4(dst, o + 2 * stride, Sse2.Shuffle(b.GetLower(), 1).AsByte());
            Simd.Store4(dst, o + 3 * stride, Sse2.Shuffle(b.GetUpper(), 1).AsByte());
            return;
        }
        v = Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), Vector256.Create((short)((1 << P.Depth) - 1)));
        Vector128<byte> l = v.GetLower().AsByte(), h = v.GetUpper().AsByte();
        Simd.Store8(dst, o, l);
        Simd.Store8(dst, o + stride, h);
        Simd.Store8(dst, o + 2 * stride, Sse2.UnpackHigh(l.AsInt64(), l.AsInt64()).AsByte());
        Simd.Store8(dst, o + 3 * stride, Sse2.UnpackHigh(h.AsInt64(), h.AsInt64()).AsByte());
    }

    // ------------------------------------------------------------------ DMVR

    /// <summary>Up to 32 columns in one pass.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Dmvr512(short[] dst, int d, byte[] src, int o, int stride, int h, int mx, int my, int x0, int x1, int y0, int y1)
    {
        int shift = P.Depth - 6;
        if ((mx | my) == 0)
        {
            for (int y = 0; y < h; y++, o += stride, d += S) (Load32(src, o) << (10 - P.Depth)).CopyTo(new Span<short>(dst, d, 32));
            return;
        }
        var round = Vector512.Create((short)(1 << (shift - 1)));
        Vector512<short> hx0 = Vector512.Create((short)x0), hx1 = Vector512.Create((short)x1), vy0 = Vector512.Create((short)y0), vy1 = Vector512.Create((short)y1);
        if (my == 0)
        {
            for (int y = 0; y < h; y++, o += stride, d += S)
                ((Load32(src, o) * hx0 + Load32(src, o + P.Size) * hx1 + round).AsUInt16() >> shift).AsInt16().CopyTo(new Span<short>(dst, d, 32));
            return;
        }
        Vector512<short> t0, t1;
        if (mx == 0)
        {
            t0 = Load32(src, o);
            for (int y = 0; y < h; y++, d += S, t0 = t1)
            {
                t1 = Load32(src, o += stride);
                ((t0 * vy0 + t1 * vy1 + round).AsUInt16() >> shift).AsInt16().CopyTo(new Span<short>(dst, d, 32));
            }
            return;
        }
        var eight = Vector512.Create((short)8);
        t0 = ((Load32(src, o) * hx0 + Load32(src, o + P.Size) * hx1 + round).AsUInt16() >> shift).AsInt16();
        for (int y = 0; y < h; y++, d += S, t0 = t1)
        {
            o += stride;
            t1 = ((Load32(src, o) * hx0 + Load32(src, o + P.Size) * hx1 + round).AsUInt16() >> shift).AsInt16();
            ((t0 * vy0 + t1 * vy1 + eight).AsUInt16() >> 4).AsInt16().CopyTo(new Span<short>(dst, d, 32));
        }
    }

    /// <summary>Every second row; the sums of absolute differences of 10 bit values from at most 8 rows fit into 16 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SadAvx2(short[] a, int ao, short[] b, int bo, int w, int h)
    {
        if (w == 8)
        {
            var s = Vector128<short>.Zero;
            for (int y = 0; y < h; y += 2, ao += 2 * S, bo += 2 * S) s += Vector128.Abs(Half(a, ao) - Half(b, bo));
            return Vector128.Sum(Sse2.MultiplyAddAdjacent(s, Vector128<short>.One));
        }
        var sum = Vector256<short>.Zero;
        for (int y = 0; y < h; y += 2, ao += 2 * S, bo += 2 * S) sum += Vector256.Abs(Load(a, ao) - Load(b, bo));
        return Vector256.Sum(Madd(sum, Vector256<short>.One));
    }

    internal override void SadSearch(HPtr<short> a, HPtr<short> b, int w, int h, Span<int> sad)
    {
        if (!Simd256 || w > 16 || h > 16)
        {
            base.SadSearch(a, b, w, h, sad);
            return;
        }
        for (int i = 0; i < 25; i++)
            if (i != 12) sad[i] = SadAvx2(a.A!, a.O + i / 5 * S + i % 5, b.A!, b.O + (4 - i / 5) * S + 4 - i % 5, w, h);
    }
}
