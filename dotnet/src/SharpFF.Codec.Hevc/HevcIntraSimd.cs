// SIMD versions of the intra predictors in HevcIntra.cs, port of libavcodec/hevc/pred_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Hevc;

internal sealed partial class HevcDsp<T>
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Load(ushort[] a, int i) => Vector256.Create(new ReadOnlySpan<ushort>(a, i, 16));

    /// <summary>Stores a row of a 4, 8, 16 or 32 wide block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRow(byte[] a, int i, Vector256<ushort> v, int n)
    {
        if (T.Size == 1)
        {
            var b = Simd.PackUs(v.AsInt16());
            if (n >= 16) Simd.Store16(a, i, b);
            else if (n == 8) Simd.Store8(a, i, b);
            else Simd.Store4(a, i, b);
        }
        else if (n >= 16) v.AsByte().CopyTo(new Span<byte>(a, i, 32));
        else if (n == 8) Simd.Store16(a, i, v.GetLower().AsByte());
        else Simd.Store8(a, i, v.GetLower().AsByte());
    }

    /// <summary>Reads at least dst.Length samples, rounded up to 8; both sides have the room for it.</summary>
    private static void LoadRowSimd(byte[] src, int off, ushort[] dst, int d, int n)
    {
        for (int i = 0; i < n; i += 8) LoadHalf(src, off + i * T.Size).AsUInt16().CopyTo(new Span<ushort>(dst, d + i, 8));
    }

    private static void Filter3TapSimd(ushort[] src, ushort[] dst, int n)
    {
        var two = Vector256.Create((ushort)2);
        for (int i = 0; i < n; i += 16)
        {
            Vector256<ushort> a = Load(src, B + i - 1), b = Load(src, B + i), c = Load(src, B + i + 1);
            ((a + b + b + c + two) >>> 2).CopyTo(new Span<ushort>(dst, B + i, 16));
        }
    }

    private static readonly ushort[] s_ramp = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32];

    private static void PlanarSimd(byte[] dst, int off, int stride, ushort[] top, ushort[] left, int log2)
    {
        int size = 1 << log2;
        Vector256<ushort> tr = Vector256.Create(top[B + size]), bl = Vector256.Create(left[B + size]);
        for (int x = 0; x < size; x += 16)
        {
            Vector256<ushort> ramp = Load(s_ramp, x), t = Load(top, B + x), back = Vector256.Create((ushort)size) - ramp;
            var sum = ramp * tr + (t << log2) + Vector256.Create((ushort)size);
            for (int y = 0, d = off + x * T.Size; y < size; y++, d += stride)
            {
                sum = sum - t + bl;
                StoreRow(dst, d, (sum + back * Vector256.Create(left[B + y])) >>> (log2 + 1), size);
            }
        }
    }

    private static void FillSimd(byte[] dst, int off, int stride, int size, int value)
    {
        var v = Vector256.Create((ushort)value);
        for (int y = 0; y < size; y++, off += stride)
        {
            StoreRow(dst, off, v, size);
            if (size == 32) StoreRow(dst, off + 16 * T.Size, v, 16);
        }
    }

    /// <summary>((32 - f) * a + f * b + 16) >> 5.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Lerp(Vector256<ushort> a, Vector256<ushort> b, int f)
    {
        if (T.Depth <= 10) return (a * Vector256.Create((ushort)(32 - f)) + b * Vector256.Create((ushort)f) + Vector256.Create((ushort)16)) >>> 5;
        var w = Vector256.Create((32 - f) | f << 16).AsInt16();
        var r = Vector256.Create(16);
        var lo = (Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b).AsInt16(), w) + r) >> 5;
        var hi = (Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b).AsInt16(), w) + r) >> 5;
        return Avx2.PackSignedSaturate(lo, hi).AsUInt16();
    }

    private static void AngularVertical(byte[] dst, int off, int stride, ushort[] r, int size, int angle)
    {
        for (int i = 0, pos = angle; i < size; i++, pos += angle, off += stride)
        {
            int p = B + (pos >> 5), f = pos & 31;
            for (int x = 0; x < size; x += 16)
            {
                var v = Load(r, p + x);
                if (f != 0) v = Lerp(v, Load(r, p + x + 1), f);
                StoreRow(dst, off + x * T.Size, v, size);
            }
        }
    }

    /// <summary>The horizontal modes predict columns: computed as rows and transposed.</summary>
    private void AngularHorizontal(byte[] dst, int off, int stride, ushort[] r, int size, int angle)
    {
        short[] t = _tmp;
        for (int i = 0, pos = angle; i < size; i++, pos += angle)
        {
            int p = B + (pos >> 5), f = pos & 31;
            for (int x = 0; x < size; x += 16)
            {
                var v = Load(r, p + x);
                if (f != 0) v = Lerp(v, Load(r, p + x + 1), f);
                Store(t, i * TmpStride + x, v.AsInt16());
            }
        }
        if (size == 4)
        {
            Vector128<short> a = Simd.ZipLow(Half(t, 0), Half(t, 2 * TmpStride)), b = Simd.ZipLow(Half(t, TmpStride), Half(t, 3 * TmpStride));
            Vector128<short> lo = Simd.ZipLow(a, b), hi = Simd.ZipHigh(a, b);
            if (T.Size == 1)
            {
                var v = Simd.PackUs(lo, hi).AsUInt32();
                for (int y = 0; y < 4; y++) System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dst.AsSpan(off + y * stride, 4), v.GetElement(y));
            }
            else
            {
                Simd.Store8(dst, off, lo.AsByte());
                Simd.Store8(dst, off + stride, Sse2.ShiftRightLogical128BitLane(lo.AsByte(), 8));
                Simd.Store8(dst, off + 2 * stride, hi.AsByte());
                Simd.Store8(dst, off + 3 * stride, Sse2.ShiftRightLogical128BitLane(hi.AsByte(), 8));
            }
            return;
        }
        for (int y = 0; y < size; y += 8)
            for (int x = 0; x < size; x += 8)
            {
                int s = x * TmpStride + y, d = off + y * stride + x * T.Size;
                Vector128<short> r0 = Half(t, s), r1 = Half(t, s + TmpStride), r2 = Half(t, s + 2 * TmpStride), r3 = Half(t, s + 3 * TmpStride);
                Vector128<short> r4 = Half(t, s + 4 * TmpStride), r5 = Half(t, s + 5 * TmpStride), r6 = Half(t, s + 6 * TmpStride), r7 = Half(t, s + 7 * TmpStride);
                if (T.Size == 1)
                {
                    Vector128<byte> a = Simd.PackUs(r0, r1), b = Simd.PackUs(r2, r3), c = Simd.PackUs(r4, r5), e = Simd.PackUs(r6, r7);
                    TransposeBytes(ref a, ref b, ref c, ref e);
                    StorePair(dst, d, stride, a);
                    StorePair(dst, d + 2 * stride, stride, b);
                    StorePair(dst, d + 4 * stride, stride, c);
                    StorePair(dst, d + 6 * stride, stride, e);
                    continue;
                }
                Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
                Simd.Store16(dst, d, r0.AsByte());
                Simd.Store16(dst, d + stride, r1.AsByte());
                Simd.Store16(dst, d + 2 * stride, r2.AsByte());
                Simd.Store16(dst, d + 3 * stride, r3.AsByte());
                Simd.Store16(dst, d + 4 * stride, r4.AsByte());
                Simd.Store16(dst, d + 5 * stride, r5.AsByte());
                Simd.Store16(dst, d + 6 * stride, r6.AsByte());
                Simd.Store16(dst, d + 7 * stride, r7.AsByte());
            }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Half(short[] a, int i) => Vector128.Create(new ReadOnlySpan<short>(a, i, 8));

    // ------------------------------------------------------------------ residual

    private static void AddResidualSimd(byte[] dst, int off, int stride, short[] res, int log2)
    {
        int size = 1 << log2;
        if (log2 == 2)
        {
            Vector128<short> a = Half(res, 0), b = Half(res, 8);
            for (int y = 0; y < 4; y++, off += stride)
            {
                var r = a;
                a = y == 1 ? b : Sse2.ShiftRightLogical128BitLane(a, 8);
                if (T.Size == 1)
                {
                    var v = Simd.AddSaturate(Simd.Widen8(Simd.Load4(dst, off)), r);
                    Simd.Store4(dst, off, Simd.PackUs(v, v));
                }
                else Simd.Store8(dst, off, ClampSample(Simd.AddSaturate(Simd.Load8(dst, off).AsInt16(), r)).AsByte());
            }
        }
        else if (log2 == 3)
            for (int y = 0; y < 8; y++, off += stride) StoreHalf(dst, off, Simd.AddSaturate(LoadHalf(dst, off), Half(res, 8 * y)));
        else
            for (int y = 0, r = 0; y < size; y++, off += stride)
                for (int x = 0; x < size; x += 16, r += 16)
                    StoreClipped(dst, off + x * T.Size, Avx2.AddSaturate(Load(dst, off + x * T.Size), Load(res, r)), 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> ClampSample(Vector128<short> v) => Vector128.Min(Vector128.Max(v, Vector128<short>.Zero), Vector128.Create((short)MaxValue));

    private static void AddDcSimd(byte[] dst, int off, int stride, int dc, int log2)
    {
        int size = 1 << log2;
        var d = Vector256.Create((short)dc);
        for (int y = 0; y < size; y++, off += stride)
            if (size >= 16)
                for (int x = 0; x < size; x += 16) StoreClipped(dst, off + x * T.Size, Avx2.AddSaturate(Load(dst, off + x * T.Size), d), 16);
            else if (size == 8) StoreHalf(dst, off, Simd.AddSaturate(LoadHalf(dst, off), d.GetLower()));
            else if (T.Size == 1)
            {
                var v = Simd.AddSaturate(Simd.Widen8(Simd.Load4(dst, off)), d.GetLower());
                Simd.Store4(dst, off, Simd.PackUs(v, v));
            }
            else Simd.Store8(dst, off, ClampSample(Simd.AddSaturate(Simd.Load8(dst, off).AsInt16(), d.GetLower())).AsByte());
    }
}
