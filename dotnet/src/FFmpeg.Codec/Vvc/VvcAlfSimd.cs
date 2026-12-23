// AVX2 versions of the adaptive loop filter in VvcDspFilter.cs, port of libavcodec/vvc/filter_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.CPort;
using FFmpeg.Codec.Dsp;
using static FFmpeg.Codec.Vvc.Vvc;

namespace FFmpeg.Codec.Vvc;

internal sealed partial class VvcDsp<P>
{
    /// <summary>Two times the difference to the current sample, clipped; the sum of both.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Clipped(byte[] s, int a, int b, Vector256<short> cur, Vector256<short> clip)
    {
        var neg = -clip;
        return Vector256.Min(Vector256.Max(Load(s, a) - cur, neg), clip) + Vector256.Min(Vector256.Max(Load(s, b) - cur, neg), clip);
    }

    /// <summary>Adds the rounded sum to the samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> AlfRound(Vector256<short> cur, Vector256<int> lo, Vector256<int> hi, int shift)
    {
        var round = Vector256.Create(1 << (shift - 1));
        return Avx2.AddSaturate(cur, Avx2.PackSignedSaturate((lo + round) >> shift, (hi + round) >> shift));
    }

    /// <summary>The offsets of the rows above and below, which are repeated at the virtual boundary (first line below it: <paramref name="vb"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AlfReach(int y, int vb, int max) => Math.Min(max, y < vb ? vb - 1 - y : y - vb);

    private readonly short[] _alfCoeff = new short[12 * 16], _alfClip = new short[12 * 16];

    /// <summary>Four elements of four blocks: element k of block i goes to vector k, elements 4 i to 4 i + 3.</summary>
    private static void AlfTranspose(short[] dst, ReadOnlySpan<short> src, int blocks)
    {
        int i1 = 12 * Math.Min(1, blocks - 1), i2 = 12 * Math.Min(2, blocks - 1), i3 = 12 * Math.Min(3, blocks - 1);
        var a = Vector256.Create(Vector128.Create(src), Vector128.Create(src[i2..])).AsInt64();
        var b = Vector256.Create(Vector128.Create(src[i1..]), Vector128.Create(src[i3..])).AsInt64();
        var c = Vector256.Create(Vector128.Create(src[4..]), Vector128.Create(src[(i2 + 4)..])).AsInt64();
        var d = Vector256.Create(Vector128.Create(src[(i1 + 4)..]), Vector128.Create(src[(i3 + 4)..])).AsInt64();
        AlfSpread(dst, 0, Avx2.UnpackLow(a, b));
        AlfSpread(dst, 64, Avx2.UnpackHigh(a, b));
        AlfSpread(dst, 128, Avx2.UnpackHigh(c, d));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AlfSpread(short[] dst, int o, Vector256<long> v)
    {
        var s = v.AsInt16();
        Store(dst, o, Avx2.ShuffleHigh(Avx2.ShuffleLow(s, 0x00), 0x00));
        Store(dst, o + 16, Avx2.ShuffleHigh(Avx2.ShuffleLow(s, 0x55), 0x55));
        Store(dst, o + 32, Avx2.ShuffleHigh(Avx2.ShuffleLow(s, 0xAA), 0xAA));
        Store(dst, o + 48, Avx2.ShuffleHigh(Avx2.ShuffleLow(s, 0xFF), 0xFF));
    }

    private void AlfFilterLumaAvx2(byte[] d, int dO, int dStride, byte[] s, int sO, int sStride, int width, int height, ReadOnlySpan<short> filter, ReadOnlySpan<short> clip, int vb)
    {
        for (int y = 0; y < height; y += 4, filter = filter[(3 * width)..], clip = clip[(3 * width)..])
            for (int x = 0; x < width; x += 16)
            {
                int blocks = Math.Min(4, (width - x) >> 2);
                AlfTranspose(_alfCoeff, filter[(3 * x)..], blocks);
                AlfTranspose(_alfClip, clip[(3 * x)..], blocks);
                for (int i = y; i < y + 4; i++)
                    AlfLumaRow(d, dO + i * dStride + x * P.Size, s, sO + i * sStride + x * P.Size, sStride, AlfReach(i, vb, 3), i == vb || i == vb - 1 ? 10 : 7, width - x);
            }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AlfLumaRow(byte[] d, int o, byte[] s, int p0, int stride, int reach, int shift, int n)
    {
        int r1 = Math.Min(1, reach) * stride, r2 = Math.Min(2, reach) * stride, r3 = reach * stride;
        int p1 = p0 + r1, p2 = p0 - r1, p3 = p0 + r2, p4 = p0 - r2, p5 = p0 + r3, p6 = p0 - r3;
        const int B1 = 1, B2 = 2, B3 = 3;
        int b1 = B1 * P.Size, b2 = B2 * P.Size, b3 = B3 * P.Size;
        ReadOnlySpan<short> f = _alfCoeff, c = _alfClip;
        f = f[..192];
        c = c[..192];
        var cur = Load(s, p0);
        Vector256<int> lo = default, hi = default;
        Tap(ref lo, ref hi, Clipped(s, p5, p6, cur, V(c, 0)), Clipped(s, p3 + b1, p4 - b1, cur, V(c, 1)), V(f, 0), V(f, 1));
        Tap(ref lo, ref hi, Clipped(s, p3, p4, cur, V(c, 2)), Clipped(s, p3 - b1, p4 + b1, cur, V(c, 3)), V(f, 2), V(f, 3));
        Tap(ref lo, ref hi, Clipped(s, p1 + b2, p2 - b2, cur, V(c, 4)), Clipped(s, p1 + b1, p2 - b1, cur, V(c, 5)), V(f, 4), V(f, 5));
        Tap(ref lo, ref hi, Clipped(s, p1, p2, cur, V(c, 6)), Clipped(s, p1 - b1, p2 + b1, cur, V(c, 7)), V(f, 6), V(f, 7));
        Tap(ref lo, ref hi, Clipped(s, p1 - b2, p2 + b2, cur, V(c, 8)), Clipped(s, p0 + b3, p0 - b3, cur, V(c, 9)), V(f, 8), V(f, 9));
        Tap(ref lo, ref hi, Clipped(s, p0 + b2, p0 - b2, cur, V(c, 10)), Clipped(s, p0 + b1, p0 - b1, cur, V(c, 11)), V(f, 10), V(f, 11));
        StoreClipped(d, o, AlfRound(cur, lo, hi, shift), n);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> V(ReadOnlySpan<short> s, int k) => Vector256.Create(s.Slice(16 * k, 16));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Tap(ref Vector256<int> lo, ref Vector256<int> hi, Vector256<short> a, Vector256<short> b, Vector256<short> fa, Vector256<short> fb)
    {
        lo += Madd(Avx2.UnpackLow(a, b), Avx2.UnpackLow(fa, fb));
        hi += Madd(Avx2.UnpackHigh(a, b), Avx2.UnpackHigh(fa, fb));
    }

    private static void AlfFilterChromaAvx2(byte[] d, int dO, int dStride, byte[] s, int sO, int sStride, int width, int height, ReadOnlySpan<short> f, ReadOnlySpan<short> c, int vb)
    {
        f = f[..6];
        c = c[..6];
        Vector256<short> f01 = Pair(f[0], f[1]), f23 = Pair(f[2], f[3]), f45 = Pair(f[4], f[5]);
        Vector256<short> c0 = Vector256.Create(c[0]), c1 = Vector256.Create(c[1]), c2 = Vector256.Create(c[2]);
        Vector256<short> c3 = Vector256.Create(c[3]), c4 = Vector256.Create(c[4]), c5 = Vector256.Create(c[5]);
        int b1 = P.Size, b2 = 2 * P.Size;
        for (int y = 0; y < height; y++, dO += dStride, sO += sStride)
        {
            int reach = AlfReach(y, vb, 2), shift = y == vb || y == vb - 1 ? 10 : 7;
            int r1 = Math.Min(1, reach) * sStride, r2 = reach * sStride;
            for (int x = 0; x < width; x += 16)
            {
                int p0 = sO + x * P.Size, p1 = p0 + r1, p2 = p0 - r1;
                var cur = Load(s, p0);
                Vector256<short> a = Clipped(s, p0 + r2, p0 - r2, cur, c0), b = Clipped(s, p1 + b1, p2 - b1, cur, c1);
                Vector256<int> lo = Madd(Avx2.UnpackLow(a, b), f01), hi = Madd(Avx2.UnpackHigh(a, b), f01);
                (a, b) = (Clipped(s, p1, p2, cur, c2), Clipped(s, p1 - b1, p2 + b1, cur, c3));
                lo += Madd(Avx2.UnpackLow(a, b), f23);
                hi += Madd(Avx2.UnpackHigh(a, b), f23);
                (a, b) = (Clipped(s, p0 + b2, p0 - b2, cur, c4), Clipped(s, p0 + b1, p0 - b1, cur, c5));
                lo += Madd(Avx2.UnpackLow(a, b), f45);
                hi += Madd(Avx2.UnpackHigh(a, b), f45);
                StoreClipped(d, dO + x * P.Size, AlfRound(cur, lo, hi, shift), width - x);
            }
        }
    }

    /// <summary>One row of the cross component filter, for luma with twice the horizontal resolution.</summary>
    private static void AlfCcRowAvx2(byte[] d, int o, byte[] s, int s0, int s1, int s2, int s3, int width, ReadOnlySpan<short> f, int center)
    {
        f = f[..7];
        Vector256<short> fa = Pair(f[0], f[6]), fb = Pair(f[1], -center), fc = Pair(f[2], f[5]), fd = Pair(f[3], f[4]);
        Vector256<int> round = Vector256.Create(64), max = Vector256.Create((1 << (P.Depth - 1)) - 1), min = ~max;
        for (int x = 0; x < width; x += 8, s0 += 16 * P.Size, s1 += 16 * P.Size, s2 += 16 * P.Size, s3 += 16 * P.Size)
        {
            var sum = Madd(Avx2.Blend(Load(s, s0), (Load(s, s3).AsInt32() << 16).AsInt16(), 0xAA), fa) + Madd(Load(s, s1 - P.Size), fb) +
                Madd(Avx2.Blend(Load(s, s1 + P.Size), (Load(s, s2 + P.Size).AsInt32() << 16).AsInt16(), 0xAA), fc) + Madd(Load(s, s2 - P.Size), fd);
            sum = Vector256.Min(Vector256.Max((sum + round) >> 7, min), max);
            var v = Avx2.PackSignedSaturate(sum.GetLower().ToVector256(), sum.GetUpper().ToVector256()).GetLower();
            int n = Math.Min(8, width - x), p = o + x * P.Size;
            var cur = P.Size == 1 ? Simd.Widen8(Simd.Load8(d, p)) : Simd.Load16(d, p).AsInt16();
            StoreClipped(d, p, (cur + v).ToVector256(), n);
        }
    }

    private readonly short[] _gradient = new short[4 * GradientPlane];
    private const int GradientStride = 160, GradientPlane = 68 * GradientStride;

    private void ClassifyAvx2(Span<int> classIdx, Span<int> transposeIdx, byte[] s, int o, int stride, int width, int height, int vb)
    {
        short[] g = _gradient;
        int h = height + 4, w = width + 4, one = P.Size;
        o -= 3 * stride + 2 * P.Size;
        for (int y = 0, q = 0; y < h; y += 2, q += GradientStride, o += 2 * stride)
        {
            int s0 = y == vb + 2 ? o + stride : o, s1 = o + stride, s2 = s1 + stride, s3 = y == vb ? s2 : s2 + stride;
            for (int x = 0; x < w; x += 16)
            {
                int b = x * P.Size;
                Vector256<short> v0 = Load(s, s1 + b) << 1, v1 = Load(s, s2 + b) << 1;
                Store(g, q + x, Vector256.Abs(Avx2.Blend(v0 - Load(s, s0 + b) - Load(s, s2 + b), v1 - Load(s, s1 + b) - Load(s, s3 + b), 0xAA)));
                Store(g, q + x + GradientPlane, Vector256.Abs(Avx2.Blend(v0 - Load(s, s1 + b - one) - Load(s, s1 + b + one), v1 - Load(s, s2 + b - one) - Load(s, s2 + b + one), 0xAA)));
                Store(g, q + x + 2 * GradientPlane, Vector256.Abs(Avx2.Blend(v0 - Load(s, s0 + b - one) - Load(s, s2 + b + one), v1 - Load(s, s1 + b - one) - Load(s, s3 + b + one), 0xAA)));
                Store(g, q + x + 3 * GradientPlane, Vector256.Abs(Avx2.Blend(v0 - Load(s, s0 + b + one) - Load(s, s2 + b - one), v1 - Load(s, s1 + b + one) - Load(s, s3 + b - one), 0xAA)));
            }
        }

        // rows of blocks: the gradients of 8 x 8 samples around each block
        var ones = Vector128<short>.One;
        for (int y = 0, k = 0; y < height; y += 4)
        {
            int q = (y >> 1) * GradientStride, rows = 4, ac = 2;
            if (y + 4 == vb || y == vb)
            {
                rows = 3;
                ac = 3;
                if (y == vb) q += GradientStride;
            }
            for (int x = 0; x < width; x += 4, k++)
            {
                var a = Sse2Hadd(Column(g, q + x, rows, ones), Column(g, q + x + GradientPlane, rows, ones));
                var b = Sse2Hadd(Column(g, q + x + 2 * GradientPlane, rows, ones), Column(g, q + x + 3 * GradientPlane, rows, ones));
                var sum = Sse2Hadd(a, b);
                (classIdx[k], transposeIdx[k]) = AlfClass(sum[0], sum[1], sum[2], sum[3], ac);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Sse2Hadd(Vector128<int> a, Vector128<int> b) => Ssse3.HorizontalAdd(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Column(short[] g, int o, int rows, Vector128<short> ones)
    {
        var s = new ReadOnlySpan<short>(g, o, 3 * GradientStride + 8);
        var a = Vector128.Create(s) + Vector128.Create(s[GradientStride..]); // two gradients of at most 16380
        var b = Vector128.Create(s[(2 * GradientStride)..]);
        if (rows == 4) b += Vector128.Create(s[(3 * GradientStride)..]);
        return Sse2.MultiplyAddAdjacent(a, ones) + Sse2.MultiplyAddAdjacent(b, ones);
    }

    /// <summary>alf_get_idx.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int Class, int Transpose) AlfClass(int vert, int horz, int dig0, int dig1, int ac)
    {
        ReadOnlySpan<byte> argVar = [0, 1, 2, 2, 2, 2, 2, 3, 3, 3, 3, 3, 3, 3, 3, 4];
        int hv1 = Math.Max(vert, horz), hv0 = Math.Min(vert, horz), d1 = Math.Max(dig0, dig1), d0 = Math.Min(dig0, dig1);
        bool dir1 = (long)d1 * hv0 <= (long)hv1 * d0;
        int hvd1 = dir1 ? hv1 : d1, hvd0 = dir1 ? hv0 : d0;
        int c = argVar[Math.Min((horz + vert) * ac >> (P.Depth - 1), 15) & 15], five = dir1 ? 10 : 0;
        if (hvd1 * 2 > 9 * hvd0) c += five + 10;
        else if (hvd1 > 2 * hvd0) c += five + 5;
        return (c, (dig0 <= dig1 ? 2 : 0) + (vert <= horz ? 1 : 0));
    }

    /// <summary>The permuted coefficients and clip values for each block.</summary>
    private static void ReconAvx2(Span<short> coeff, Span<short> clip, ReadOnlySpan<int> classIdx, ReadOnlySpan<int> transposeIdx, ReadOnlySpan<short> coeffSet,
        ReadOnlySpan<byte> clipIdxSet, ReadOnlySpan<byte> classToFilt)
    {
        ReadOnlySpan<byte> perm = AlfPermutation;
        // clip values as bytes: the exponent selects the high byte (0 for the smallest one with 8 bits)
        ReadOnlySpan<short> clipSet = [(short)(1 << P.Depth), (short)(1 << (P.Depth - 3)), (short)(1 << (P.Depth - 5)), (short)(1 << (P.Depth - 7))];
        var clipBytes = Vector128.Create(clipSet[0], clipSet[1], clipSet[2], clipSet[3], 0, 0, 0, 0).AsByte();
        for (int i = 0; i < classIdx.Length; i++)
        {
            int c = classIdx[i];
            var p = Vector128.Create(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(perm[(transposeIdx[i] * 12)..]),
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(perm[(transposeIdx[i] * 12 + 8)..])).AsByte();
            var set = coeffSet.Slice(classToFilt[c] * 12, 12);
            // coefficients are 8 bit values
            var bytes = Vector128.Narrow(Vector128.Create(set), Vector128.Create(Vector64.Create(set[8..]), default));
            var v = Avx2.ConvertToVector256Int16(Ssse3.Shuffle(bytes, p.AsSByte()));
            var o = coeff.Slice(12 * i, 12);
            v.GetLower().CopyTo(o);
            v.GetUpper().GetLower().CopyTo(o[8..]);

            var idx = clipIdxSet.Slice(c * 12, 12);
            var k = Vector128.Create(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(idx), System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(idx[8..])).AsByte();
            k = Ssse3.Shuffle(k, p) & Vector128.Create((byte)3);
            k += k;
            var k1 = k + Vector128<byte>.One;
            o = clip.Slice(12 * i, 12);
            Ssse3.Shuffle(clipBytes, Sse2.UnpackLow(k, k1)).AsInt16().CopyTo(o);
            Ssse3.Shuffle(clipBytes, Sse2.UnpackHigh(k, k1)).AsInt16().GetLower().CopyTo(o[8..]);
        }
    }

    // ------------------------------------------------------------------ SAO

    /// <summary>Adds the element of a table with 5 entries that <paramref name="idx"/> selects.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> SaoAdd(Vector256<short> v, Vector256<short> idx, Vector256<byte> table) =>
        v + Avx2.Shuffle(table, (idx * Vector256.Create((short)0x0202) + Vector256.Create((short)0x0100)).AsByte()).AsInt16();

    private static void SaoEdgeAvx2(byte[] d, int o, int stride, byte[] s, int so, int sStride, int step, ReadOnlySpan<int> offsets, int w, int h)
    {
        var t = Vector128.Create((short)offsets[0], (short)offsets[1], (short)offsets[2], (short)offsets[3], (short)offsets[4], 0, 0, 0).AsByte();
        var table = Vector256.Create(t, t);
        var two = Vector256.Create((short)2);
        for (int y = 0; y < h; y++, o += stride, so += sStride)
            for (int x = 0; x < w; x += 16)
            {
                int p = so + x * P.Size;
                Vector256<short> c = Load(s, p), a = Load(s, p - step), b = Load(s, p + step);
                var idx = two + Avx2.CompareGreaterThan(a, c) - Avx2.CompareGreaterThan(c, a) + Avx2.CompareGreaterThan(b, c) - Avx2.CompareGreaterThan(c, b);
                StoreClipped(d, o + x * P.Size, SaoAdd(c, idx, table), w - x);
            }
    }

    private static void SaoBandAvx2(byte[] d, int o, int stride, byte[] s, int so, int sStride, ReadOnlySpan<short> offsets, int left, int w, int h)
    {
        var t = Vector128.Create(offsets[1], offsets[2], offsets[3], offsets[4], 0, 0, 0, 0).AsByte();
        var table = Vector256.Create(t, t);
        Vector256<short> first = Vector256.Create((short)left), mask = Vector256.Create((short)31), four = Vector256.Create((short)4);
        for (int y = 0; y < h; y++, o += stride, so += sStride)
            for (int x = 0; x < w; x += 16)
            {
                var v = Load(s, so + x * P.Size);
                StoreClipped(d, o + x * P.Size, SaoAdd(v, Vector256.Min((v >> (P.Depth - 5)) - first & mask, four), table), w - x);
            }
    }
}
