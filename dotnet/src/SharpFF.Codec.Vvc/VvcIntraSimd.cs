// AVX2 versions of the intra prediction in VvcDspIntra.cs, port of libavcodec/vvc/intra_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.Vvc.Vvc;

namespace SharpFF.Codec.Vvc;

/// <summary>
/// Blocks of at least 4x4 samples in columns of 8 (or 4 if the block is that narrow). Samples past a narrow block may be read, never written.
/// Offsets and strides count bytes.
/// </summary>
internal sealed partial class VvcDsp<P>
{
    /// <summary>A block with rows and columns swapped, and the reference samples of position dependent prediction.</summary>
    private readonly byte[] _swapped = new byte[2 * MAX_TB_SIZE * MAX_TB_SIZE + 64], _pdpcColumns = new byte[2 * 16 * MAX_TB_SIZE + 64], _pdpcRows = new byte[2 * 16 * MAX_TB_SIZE + 64];
    private readonly short[] _mip = new short[64 + 8];

    private static Vector256<int> OneToEight { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Vector256.Create(1, 2, 3, 4, 5, 6, 7, 8); }

    /// <summary>Four or eight samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> LoadShorts(byte[] a, int o, int n) => P.Size == 1
        ? Sse41.ConvertToVector128Int16(n == 4 ? Simd.Load4(a, o) : Simd.Load8(a, o))
        : (n == 4 ? Simd.Load8(a, o) : Simd.Load16(a, o)).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> LoadInts(byte[] a, int o, int n) => Avx2.ConvertToVector256Int32(LoadShorts(a, o, n));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreShorts(byte[] a, int o, Vector128<short> v, int n)
    {
        if (P.Size == 1)
        {
            var b = Simd.PackUs(v, v);
            if (n == 4) Simd.Store4(a, o, b);
            else Simd.Store8(a, o, b);
        }
        else if (n == 4) Simd.Store8(a, o, v.AsByte());
        else Simd.Store16(a, o, v.AsByte());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Narrow(Vector256<int> v) => Sse2.PackSignedSaturate(v.GetLower(), v.GetUpper());

    /// <summary>Product of numbers that fit into 16 bits, one of them not negative.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Mul(Vector256<int> a, Vector256<int> b) => Avx2.MultiplyAddAdjacent(a.AsInt16(), b.AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> ClipRange(Vector128<short> v) => Vector128.Min(Vector128.Max(v, Vector128<short>.Zero), Vector128.Create((short)((1 << P.Depth) - 1)));

    private static void PlanarAvx2(Pix<P> src, Pix<P> top, Pix<P> left, int w, int h, int stride)
    {
        int size = w * h, shift = Log2(w) + Log2(h) + 1, bottom = left[h], right = top[w], n = Math.Min(w, 8);
        stride *= P.Size;
        for (int x = 0; x < w; x += n)
        {
            // vertical: top * size + (y + 1) * (bottom - top) * w, horizontal: left * size + (x + 1) * (right - left) * h
            var t = LoadInts(top.A, top.O + x * P.Size, n);
            var step = Mul(Vector256.Create(bottom) - t, Vector256.Create(w));
            var column = Mul(OneToEight + Vector256.Create(x), Vector256.Create(h));
            var v = Mul(t, Vector256.Create(size)) + Mul(column, Vector256.Create(right)) + Vector256.Create(size);
            var scale = Vector256.Create(size) - column;
            for (int y = 0, o = src.O + x * P.Size; y < h; y++, o += stride)
            {
                v += step;
                StoreShorts(src.A, o, Narrow((v + Mul(Vector256.Create(left[y]), scale)) >> shift), n);
            }
        }
    }

    /// <summary>Weights 32 >> (2 * i >> scale) for i from 0 to 15, 0 from 3 &lt;&lt; scale on.</summary>
    private static ReadOnlySpan<byte> PdpcWeights =>
    [
        32, 8, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        32, 16, 8, 4, 2, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        32, 32, 16, 16, 8, 8, 4, 4, 2, 2, 1, 1, 0, 0, 0, 0,
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> PdpcWeights8(int scale, int x) =>
        x < 16 ? Avx2.ConvertToVector256Int32(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(PdpcWeights.Slice(16 * scale + x))).AsByte()) : default;

    private static void PdpcAvx2(Pix<P> src, Pix<P> top, Pix<P> left, int w, int h, int stride, int mode)
    {
        int scale = (Log2(w) + Log2(h) - 2) >> 2, nw = Math.Min(w, 3 << scale), nh = Math.Min(h, 3 << scale), n = Math.Min(w, 8);
        var round = Vector256.Create(32);
        stride *= P.Size;
        if (mode == INTRA_VERT)
        {
            int corner = left[-1];
            for (int x = 0; x < nw; x += n)
            {
                var wl = PdpcWeights8(scale, x);
                for (int y = 0, o = src.O + x * P.Size; y < h; y++, o += stride)
                    StoreShorts(src.A, o, ClipRange(Narrow(LoadInts(src.A, o, n) + (Mul(Vector256.Create(left[y] - corner), wl) + round >> 6))), n);
            }
            return;
        }
        if (mode == INTRA_HORZ)
        {
            var corner = Vector256.Create((int)top[-1]);
            for (int x = 0; x < w; x += n)
            {
                var t = LoadInts(top.A, top.O + x * P.Size, n) - corner;
                for (int y = 0, o = src.O + x * P.Size; y < nh; y++, o += stride)
                    StoreShorts(src.A, o, ClipRange(Narrow(LoadInts(src.A, o, n) + (Mul(t, Vector256.Create((int)PdpcWeights[16 * scale + y])) + round >> 6))), n);
            }
            return;
        }
        for (int x = 0; x < w; x += n)
        {
            var t = LoadInts(top.A, top.O + x * P.Size, n);
            var wl = PdpcWeights8(scale, x);
            int o = src.O + x * P.Size;
            if (x >= nw)
            {
                for (int y = 0; y < nh; y++, o += stride)
                {
                    var v = LoadInts(src.A, o, n);
                    StoreShorts(src.A, o, ClipRange(Narrow(v + (Mul(t - v, Vector256.Create((int)PdpcWeights[16 * scale + y])) + round >> 6))), n);
                }
                continue;
            }
            for (int y = 0; y < h; y++, o += stride)
            {
                var v = LoadInts(src.A, o, n);
                var d = Mul(Vector256.Create(left[y]) - v, wl);
                if (y < nh) d += Mul(t - v, Vector256.Create((int)PdpcWeights[16 * scale + y]));
                StoreShorts(src.A, o, ClipRange(Narrow(v + (d + round >> 6))), n);
            }
        }
    }

    /// <summary>
    /// Rows of samples between those of a reference line, starting at <paramref name="pos"/> in 1/32 and moving by <paramref name="angle"/> per row.
    /// </summary>
    private static void AngularRows(byte[] dst, int d, int stride, Pix<P> reference, int w, int h, int pos, int angle, int refIdx, bool luma, bool gauss)
    {
        byte[] a = reference.A;
        int row = w * P.Size;
        for (int y = 0; y < h; y++, d += stride, pos += angle)
        {
            int o = reference.O + ((pos >> 5) + refIdx) * P.Size, fact = pos & 31;
            if (fact == 0 && !(luma && gauss))
            {
                a.AsSpan(o + P.Size, row).CopyTo(dst.AsSpan(d, row));
                continue;
            }
            // two taps are the same as four with doubled weights
            uint f = luma ? BinaryPrimitives.ReadUInt32LittleEndian(LumaFilter.Slice(((gauss ? 32 : 0) + fact) * 4)) : (uint)(64 - 2 * fact << 8 | 2 * fact << 16);
            int c0 = (ushort)(sbyte)f + ((sbyte)(f >> 8) << 16), c1 = (ushort)(sbyte)(f >> 16) + ((sbyte)(f >> 24) << 16);
            if (w >= 16)
            {
                Vector256<short> f0 = Vector256.Create(c0).AsInt16(), f1 = Vector256.Create(c1).AsInt16();
                var round = Vector256.Create(32);
                for (int x = 0; x < row; x += 16 * P.Size)
                {
                    Vector256<short> p0 = Load(a, o + x), p1 = Load(a, o + x + P.Size), p2 = Load(a, o + x + 2 * P.Size), p3 = Load(a, o + x + 3 * P.Size);
                    var lo = Madd(Avx2.UnpackLow(p0, p1), f0) + Madd(Avx2.UnpackLow(p2, p3), f1) + round >> 6;
                    var hi = Madd(Avx2.UnpackHigh(p0, p1), f0) + Madd(Avx2.UnpackHigh(p2, p3), f1) + round >> 6;
                    StoreClipped(dst, d + x, Avx2.PackSignedSaturate(lo, hi), 16);
                }
            }
            else
            {
                Vector128<short> p0 = LoadShorts(a, o, 8), p1 = LoadShorts(a, o + P.Size, 8), p2 = LoadShorts(a, o + 2 * P.Size, 8), p3 = LoadShorts(a, o + 3 * P.Size, 8);
                Vector128<short> f0 = Vector128.Create(c0).AsInt16(), f1 = Vector128.Create(c1).AsInt16();
                var round = Vector128.Create(32);
                var lo = Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(p0, p1), f0) + Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(p2, p3), f1) + round >> 6;
                var hi = w == 4 ? lo : Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(p0, p1), f0) + Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(p2, p3), f1) + round >> 6;
                StoreShorts(dst, d, ClipRange(Sse2.PackSignedSaturate(lo, hi)), w);
            }
        }
    }

    private static ReadOnlySpan<byte> LumaFilter { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => s_lumaFilter; }
    private static readonly byte[] s_lumaFilter = Array.ConvertAll(VvcIntraLumaFilter, v => (byte)v);

    private void AngularVAvx2(Pix<P> src, Pix<P> top, Pix<P> left, int w, int h, int stride, int cIdx, int mode, int refIdx, bool gauss, bool pdpc)
    {
        int angle = VvcIntraPredAngleDerive(mode);
        stride *= P.Size;
        AngularRows(src.A, src.O, stride, top - (1 + refIdx), w, h, (1 + refIdx) * angle, angle, refIdx, cIdx == 0, gauss);
        if (!pdpc) return;

        // the reference of column x is a part of the left column: gather them as rows, then swap rows and columns
        int inverse = VvcIntraInvAngleDerive(angle), scale = VvcNscaleDerive(w, h, mode), nw = Math.Min(w, 3 << scale), n = Math.Min(w, 8), row = h * P.Size;
        for (int x = 0; x < nw; x++)
            left.A.AsSpan(left.O + (256 + inverse * (x + 1) >> 9) * P.Size, row).CopyTo(_pdpcColumns.AsSpan(x * row, row));
        SwapAxes(_pdpcColumns, row, _pdpcRows, 0, 16 * P.Size, nw <= 4 ? 4 : nw <= 8 ? 8 : 16, h);
        var round = Vector256.Create(32);
        for (int x = 0; x < nw; x += n)
        {
            var wl = PdpcWeights8(scale, x);
            for (int y = 0, o = src.O + x * P.Size, r = x * P.Size; y < h; y++, o += stride, r += 16 * P.Size)
            {
                var v = LoadInts(src.A, o, n);
                StoreShorts(src.A, o, ClipRange(Narrow(v + (Mul(LoadInts(_pdpcRows, r, n) - v, wl) + round >> 6))), n);
            }
        }
    }

    private void AngularHAvx2(Pix<P> src, Pix<P> top, Pix<P> left, int w, int h, int stride, int cIdx, int mode, int refIdx, bool gauss, bool pdpc)
    {
        int angle = VvcIntraPredAngleDerive(mode);
        stride *= P.Size;
        AngularRows(_swapped, 0, h * P.Size, left - (1 + refIdx), h, w, (1 + refIdx) * angle, angle, refIdx, cIdx == 0, gauss);
        SwapAxes(_swapped, h * P.Size, src.A, src.O, stride, w, h);
        if (!pdpc) return;

        int inverse = VvcIntraInvAngleDerive(angle), scale = VvcNscaleDerive(w, h, mode), nh = Math.Min(h, 3 << scale), n = Math.Min(w, 8);
        var round = Vector256.Create(32);
        for (int y = 0; y < nh; y++)
        {
            var wt = Vector256.Create((int)PdpcWeights[16 * scale + y]);
            int t = top.O + (256 + inverse * (y + 1) >> 9) * P.Size, o = src.O + y * stride;
            for (int x = 0; x < w * P.Size; x += n * P.Size)
            {
                var v = LoadInts(src.A, o + x, n);
                StoreShorts(src.A, o + x, ClipRange(Narrow(v + (Mul(LoadInts(top.A, t + x, n) - v, wt) + round >> 6))), n);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> High(Vector128<short> v) => Sse2.ShiftRightLogical128BitLane(v, 8);

    /// <summary>Row y, column x of the destination is row x, column y of the source; w and h are multiples of 4.</summary>
    private static void SwapAxes(byte[] src, int srcStride, byte[] dst, int d, int stride, int w, int h)
    {
        if (((w | h) & 4) != 0)
        {
            for (int y = 0; y < h; y += 4)
                for (int x = 0; x < w; x += 4)
                {
                    int s = x * srcStride + y * P.Size, o = d + y * stride + x * P.Size;
                    Vector128<int> a = Sse2.UnpackLow(LoadShorts(src, s, 4), LoadShorts(src, s + srcStride, 4)).AsInt32();
                    Vector128<int> b = Sse2.UnpackLow(LoadShorts(src, s + 2 * srcStride, 4), LoadShorts(src, s + 3 * srcStride, 4)).AsInt32();
                    Vector128<short> r01 = Sse2.UnpackLow(a, b).AsInt16(), r23 = Sse2.UnpackHigh(a, b).AsInt16();
                    StoreShorts(dst, o, r01, 4);
                    StoreShorts(dst, o + stride, High(r01), 4);
                    StoreShorts(dst, o + 2 * stride, r23, 4);
                    StoreShorts(dst, o + 3 * stride, High(r23), 4);
                }
            return;
        }
        for (int y = 0; y < h; y += 8)
            for (int x = 0; x < w; x += 8)
            {
                int s = x * srcStride + y * P.Size, o = d + y * stride + x * P.Size;
                Vector256<short> r04 = Vector256.Create(LoadShorts(src, s, 8), LoadShorts(src, s + 4 * srcStride, 8));
                Vector256<short> r15 = Vector256.Create(LoadShorts(src, s + srcStride, 8), LoadShorts(src, s + 5 * srcStride, 8));
                Vector256<short> r26 = Vector256.Create(LoadShorts(src, s + 2 * srcStride, 8), LoadShorts(src, s + 6 * srcStride, 8));
                Vector256<short> r37 = Vector256.Create(LoadShorts(src, s + 3 * srcStride, 8), LoadShorts(src, s + 7 * srcStride, 8));
                Vector256<int> a0 = Avx2.UnpackLow(r04, r15).AsInt32(), a1 = Avx2.UnpackHigh(r04, r15).AsInt32();
                Vector256<int> a2 = Avx2.UnpackLow(r26, r37).AsInt32(), a3 = Avx2.UnpackHigh(r26, r37).AsInt32();
                // each has the halves of two rows: columns 0-3 in the lower, 4-7 in the upper lane
                var c01 = Avx2.Permute4x64(Avx2.UnpackLow(a0, a2).AsInt64(), 0b11_01_10_00).AsInt16();
                var c23 = Avx2.Permute4x64(Avx2.UnpackHigh(a0, a2).AsInt64(), 0b11_01_10_00).AsInt16();
                var c45 = Avx2.Permute4x64(Avx2.UnpackLow(a1, a3).AsInt64(), 0b11_01_10_00).AsInt16();
                var c67 = Avx2.Permute4x64(Avx2.UnpackHigh(a1, a3).AsInt64(), 0b11_01_10_00).AsInt16();
                StoreShorts(dst, o, c01.GetLower(), 8);
                StoreShorts(dst, o + stride, c01.GetUpper(), 8);
                StoreShorts(dst, o + 2 * stride, c23.GetLower(), 8);
                StoreShorts(dst, o + 3 * stride, c23.GetUpper(), 8);
                StoreShorts(dst, o + 4 * stride, c45.GetLower(), 8);
                StoreShorts(dst, o + 5 * stride, c45.GetUpper(), 8);
                StoreShorts(dst, o + 6 * stride, c67.GetLower(), 8);
                StoreShorts(dst, o + 7 * stride, c67.GetUpper(), 8);
            }
    }

    /// <summary>(1, 2, 1) / 4 over n samples from p on, rounded up to the next vector.</summary>
    private static void SmoothAvx2(Pix<P> src, Pix<P> dst, int n)
    {
        if (n < 16)
        {
            for (int o = 0; o < n * P.Size; o += 8 * P.Size)
            {
                var v = LoadShorts(src.A, src.O + o - P.Size, 8) + LoadShorts(src.A, src.O + o + P.Size, 8) + (LoadShorts(src.A, src.O + o, 8) << 1) + Vector128.Create((short)2);
                StoreShorts(dst.A, dst.O + o, v >>> 2, 8);
            }
            return;
        }
        for (int o = 0; o < n * P.Size; o += 16 * P.Size)
        {
            var v = Load(src.A, src.O + o - P.Size) + Load(src.A, src.O + o + P.Size) + (Load(src.A, src.O + o) << 1) + Vector256.Create((short)2);
            StoreClipped(dst.A, dst.O + o, v >>> 2, 16);
        }
    }

    /// <summary>
    /// The matrices of matrix based prediction for 8 results at once: rows of 16 bytes with the coefficients of two inputs for each of them.
    /// </summary>
    private static readonly byte[][] s_mipPairs = [MipPairs(MipMatrix4x4, 4), MipPairs(MipMatrix8x8, 8), MipPairs(MipMatrix16x16, 7)];

    private static byte[] MipPairs(byte[] m, int inputs)
    {
        int results = m.Length / inputs, pairs = inputs + 1 >> 1;
        var t = new byte[results * pairs * 2];
        for (int r = 0; r < results; r++)
            for (int i = 0; i < inputs; i++)
                t[((r >> 3) * pairs + (i >> 1)) * 16 + (r & 7) * 2 + (i & 1)] = m[r * inputs + i];
        return t;
    }

    /// <summary>The reduced prediction, then the samples between those and the borders, first in the rows, then in the columns.</summary>
    private void MipAvx2(Pix<P> src, Pix<P> top, Pix<P> left, int w, int h, int stride, int sizeId, int modeId, bool transposed, ReadOnlySpan<int> reduced, int inputs, int offset, int first)
    {
        int n = sizeId == 2 ? 8 : 4, pairs = inputs + 1 >> 1, upHor = w / n, upVer = h / n;
        byte[] matrix = s_mipPairs[sizeId];
        int m = modeId * (n * n / 8) * pairs * 16;
        short[] red = _mip;
        Vector256<int> in0 = Vector256.Create((ushort)reduced[0] | reduced[1] << 16), in1 = Vector256.Create((ushort)reduced[2] | reduced[3] << 16), in2 = default, in3 = default;
        if (pairs == 4)
        {
            in2 = Vector256.Create((ushort)reduced[4] | reduced[5] << 16);
            in3 = Vector256.Create((ushort)reduced[6] | (inputs == 8 ? reduced[7] << 16 : 0));
        }
        Vector256<int> round = Vector256.Create(offset), add = Vector256.Create(first);
        for (int i = 0; i < n * n; i += 8, m += pairs * 16)
        {
            var sum = Madd(Simd.Widen16(Simd.Load16(matrix, m)), in0.AsInt16()) + Madd(Simd.Widen16(Simd.Load16(matrix, m + 16)), in1.AsInt16()) + round;
            if (pairs == 4) sum += Madd(Simd.Widen16(Simd.Load16(matrix, m + 32)), in2.AsInt16()) + Madd(Simd.Widen16(Simd.Load16(matrix, m + 48)), in3.AsInt16());
            ClipRange(Narrow((sum >> 6) + add)).CopyTo(red.AsSpan(i, 8));
        }
        if (transposed) SwapMip(red, n);

        stride *= P.Size;
        for (int r = 0, o = src.O + (upVer - 1) * stride; r < n; r++, o += upVer * stride)
        {
            var after = Vector128.Create(new ReadOnlySpan<short>(red, r * n, 8));
            int before = left[(r + 1) * upVer - 1];
            if (upHor == 1) StoreShorts(src.A, o, after, n);
            else if (upHor == 2)
            {
                var middle = Sse2.Average(Sse2.ShiftLeftLogical128BitLane(after, 2).AsUInt16() | Vector128.CreateScalar((ushort)before), after.AsUInt16()).AsInt16();
                StoreShorts(src.A, o, Sse2.UnpackLow(middle, after), 8);
                if (n == 8) StoreShorts(src.A, o + 8 * P.Size, Sse2.UnpackHigh(middle, after), 8);
            }
            else
            {
                int shift = Log2(upHor), part = Math.Min(upHor, 8);
                var half = Vector128.Create((short)(upHor >> 1));
                for (int j = 0, d = o; j < n; j++)
                {
                    int next = red[r * n + j];
                    var factor = Vector128.Create(1, 2, 3, 4, 5, 6, 7, 8);
                    for (int k = 0; k < upHor; k += 8, d += part * P.Size, factor += Vector128.Create((short)8))
                        StoreShorts(src.A, d, Vector128.Create((short)before) + (Vector128.Create((short)(next - before)) * factor + half >> shift), part);
                    before = next;
                }
            }
        }
        if (upVer == 1) return;
        int columns = Math.Min(w, 8), log2 = Log2(upVer);
        var halfV = Vector128.Create((short)(upVer >> 1));
        for (int x = 0; x < w * P.Size; x += columns * P.Size)
        {
            var before = LoadShorts(top.A, top.O + x, columns);
            for (int r = 0, o = src.O + x; r < n; r++, o += upVer * stride)
            {
                var after = LoadShorts(src.A, o + (upVer - 1) * stride, columns);
                Vector128<short> step = after - before, v = (before << log2) + halfV;
                for (int k = 0, d = o; k < upVer - 1; k++, d += stride)
                {
                    v += step;
                    StoreShorts(src.A, d, v >>> log2, columns);
                }
                before = after;
            }
        }
    }

    private static void SwapMip(short[] red, int n)
    {
        for (int y = 1; y < n; y++)
            for (int x = 0; x < y; x++)
                (red[y * n + x], red[x * n + y]) = (red[x * n + y], red[y * n + x]);
    }

    /// <summary>Luma samples at the positions of the chroma samples of 4:2:0 and 4:2:2, averaged. The first column is not valid if there is nothing left of it.</summary>
    private static void CclmLumaAvx2(Pix<P> src, int stride, byte[] dst, int w, int h, bool half, bool collocated)
    {
        int n = Math.Min(w, 8);
        stride *= P.Size;
        var low = Vector256.Create(0xFFFF);
        for (int y = 0, d = 0, row = src.O; y < h; y++, d += w * P.Size, row += half ? 2 * stride : stride)
            for (int x = 0; x < w; x += n)
            {
                int o = row + 2 * x * P.Size;
                Vector256<int> v = LoadPairs(src.A, o, n), l = LoadPairs(src.A, o - P.Size, n) & low, sum = l + ((v & low) << 1) + (v >>> 16);
                if (!half) sum = sum + Vector256.Create(2) >> 2;
                else if (collocated)
                    sum = sum + ((v & low) << 1) + (LoadPairs(src.A, o - stride, n) & low) + (LoadPairs(src.A, o + stride, n) & low) + Vector256.Create(4) >> 3;
                else
                {
                    Vector256<int> b = LoadPairs(src.A, o + stride, n), bl = LoadPairs(src.A, o + stride - P.Size, n) & low;
                    sum = sum + bl + ((b & low) << 1) + (b >>> 16) + Vector256.Create(4) >> 3;
                }
                StoreShorts(dst, d + x * P.Size, Narrow(sum), n);
            }
    }

    /// <summary>n pairs of samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> LoadPairs(byte[] a, int o, int n) => n == 8 ? Load(a, o).AsInt32() : LoadShorts(a, o, 8).ToVector256().AsInt32();

    private static void CclmLinearAvx2(byte[] luma, Pix<P> dst, int stride, int w, int h, int a, int b, int k)
    {
        int n = Math.Min(w, 8);
        stride *= P.Size;
        Vector256<int> factor = Vector256.Create(a), add = Vector256.Create(b);
        for (int y = 0, s = 0, d = dst.O; y < h; y++, d += stride)
            for (int x = 0; x < w * P.Size; x += n * P.Size, s += n * P.Size)
                StoreShorts(dst.A, d + x, ClipRange(Narrow((Mul(LoadInts(luma, s, n), factor) >> k) + add)), n);
    }
}
