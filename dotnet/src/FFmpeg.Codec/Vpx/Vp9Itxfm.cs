// Port of the inverse transforms of libavcodec/vp9dsp_template.c (LGPL-2.1-or-later).
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.Vpx;

using T8 = Vp9Transform<Lanes8, Vector128<short>, Lanes8.Wide>;
using T16 = Vp9Transform<Lanes16, Vector256<short>, Lanes16.Wide>;
using THi = Vp9Transform<Lanes8Hi, Vector256<int>, Lanes8Hi.Wide>;

/// <summary>
/// Inverse transform and reconstruction of one block. Coefficients are 32 bit for all depths; blocks whose coefficients are small
/// enough (all of them at 8 bit) are transformed with 16 bit lanes.
/// </summary>
internal sealed class Vp9Itxfm
{
    /// <summary>If the absolute coefficients of a block sum up to less than this, nothing can overflow 16 bits.</summary>
    public const int SmallSum = 16000;

    private readonly Vector128<short>[] _x8 = new Vector128<short>[32 + 48];
    private readonly Vector256<short>[] _x16 = new Vector256<short>[32 + 48];
    private readonly Vector256<int>[] _xHi = new Vector256<int>[32 + 48];
    private readonly short[] _tmp = new short[32 * 32];
    private readonly int[] _tmpHi = new int[32 * 32];

    /// <summary>[tx * 4 + type][0-2]: largest end of block position for which all coefficients are in the top left 8x8, 16x16, 32x32.</summary>
    private static readonly short[][] Extents = MakeExtents();

    private static short[][] MakeExtents()
    {
        var r = new short[16][];
        for (int i = 0; i < 16; i++)
        {
            int shift = 2 + (i >> 2);
            var e = r[i] = new short[2];
            int max = 0, n = 0;
            foreach (short pos in Vp9Tables.Scans[i])
            {
                max = Math.Max(max, Math.Max(pos >> shift, pos & ((1 << shift) - 1)));
                n++;
                if (max < 8) e[0] = (short)n;
                if (max < 16) e[1] = (short)n;
            }
        }
        return r;
    }

    /// <summary>The number of rows and columns from the top left that can have coefficients.</summary>
    public static int Extent(int tx, int type, int eob)
    {
        var ext = Extents[tx * 4 + type];
        return tx == 1 || eob <= ext[0] ? 8 : tx == 2 || eob <= ext[1] ? 16 : 32;
    }

    /// <summary>itxfm_add; clears the coefficients.</summary>
    /// <param name="tx">0-3 for 4x4 to 32x32, 4 for lossless.</param>
    /// <param name="type">Bit 0: ADST in the first (vertical) pass, bit 1: ADST in the second pass.</param>
    /// <param name="small">The coefficients satisfy <see cref="SmallSum"/>.</param>
    public void Add<P>(int tx, int type, byte[] dst, int d, int stride, int[] coef, int co, int eob, bool small) where P : struct, IPixel
    {
        if (tx == 4)
        {
            Iwht<P>(dst, d, stride, coef.AsSpan(co, 16));
            return;
        }
        int size = 4 << tx;
        if (eob == 1 && type == 0)
        {
            long t = coef[co];
            coef[co] = 0;
            if (P.Depth == 8) t = (short)t;
            t = ((t * 11585 + (1 << 13)) >> 14) * 11585 + (1 << 13) >> 14;
            int bits = Math.Min(4 + tx, 6);
            AddDc<P>(dst, d, stride, size, (int)(t + (1 << (bits - 1)) >> bits));
            return;
        }
        if (P.Depth == 8) small = true;
        if (tx == 0)
        {
            if (small) Add4<P>(type, dst, d, stride, coef.AsSpan(co, 16)); else Add4Hi<P>(type, dst, d, stride, coef.AsSpan(co, 16));
            return;
        }
        int n = Extent(tx, type, eob);
        if (!small) AddHi<P>(tx, type, dst, d, stride, coef, co, n);
        else if (tx == 1) Add8<P>(type, dst, d, stride, coef.AsSpan(co, 64));
        else AddLarge<P>(tx, type, dst, d, stride, coef, co, n);
        for (int i = 0; i < n; i++) Simd.ClearBlock(coef.AsSpan(co + i * size, n));
    }

    private static void Iwht1(int a, int c, int d, int b, Span<int> o, int step)
    {
        // inputs 0, 1, 2, 3 are a, c, d, b
        a += c;
        d -= b;
        int e = (a - d) >> 1;
        b = e - b;
        c = e - c;
        a -= b;
        d += c;
        o[0] = a;
        o[step] = b;
        o[2 * step] = c;
        o[3 * step] = d;
    }

    private static void Iwht<P>(byte[] dst, int d, int stride, Span<int> c) where P : struct, IPixel
    {
        Span<int> t = stackalloc int[16], o = stackalloc int[4];
        for (int i = 0; i < 4; i++)
        {
            if (P.Depth == 8) Iwht1((short)c[i] >> 2, (short)c[i + 4] >> 2, (short)c[i + 8] >> 2, (short)c[i + 12] >> 2, t[(4 * i)..], 1);
            else Iwht1(c[i] >> 2, c[i + 4] >> 2, c[i + 8] >> 2, c[i + 12] >> 2, t[(4 * i)..], 1);
        }
        Simd.ClearBlock(c);
        int max = (1 << P.Depth) - 1;
        for (int i = 0; i < 4; i++)
        {
            Iwht1(t[i], t[i + 4], t[i + 8], t[i + 12], o, 1);
            for (int j = 0; j < 4; j++)
            {
                int p = d + j * stride + i * P.Size;
                P.Set(dst, p, Math.Clamp(P.Get(dst, p) + o[j], 0, max));
            }
        }
    }

    private static void AddDc<P>(byte[] dst, int d, int stride, int size, int dc) where P : struct, IPixel
    {
        if (P.Size == 1)
        {
            // saturating add of the magnitude, subtract of the negated one
            var pos = Vector128.Create((byte)Math.Clamp(dc, 0, 255));
            var neg = Vector128.Create((byte)Math.Clamp(-dc, 0, 255));
            for (int y = 0; y < size; y++, d += stride)
            {
                if (size == 4) Simd.Store4(dst, d, Vector128.SubtractSaturate(Vector128.AddSaturate(Simd.Load4(dst, d), pos), neg));
                else if (size == 8) Simd.Store8(dst, d, Vector128.SubtractSaturate(Vector128.AddSaturate(Simd.Load8(dst, d), pos), neg));
                else
                    for (int x = 0; x < size; x += 16)
                        Simd.Store16(dst, d + x, Vector128.SubtractSaturate(Vector128.AddSaturate(Simd.Load16(dst, d + x), pos), neg));
            }
            return;
        }
        var v = Vector128.Create((short)Math.Clamp(dc, -4095, 4095));
        var max = Vector128.Create((short)((1 << P.Depth) - 1));
        for (int y = 0; y < size; y++, d += stride)
        {
            if (size == 4) Simd.Store8(dst, d, Vector128.Clamp(Simd.Load8(dst, d).AsInt16() + v, Vector128<short>.Zero, max).AsByte());
            else
                for (int x = 0; x < 2 * size; x += 16)
                    Simd.Store16(dst, d + x, Vector128.Clamp(Simd.Load16(dst, d + x).AsInt16() + v, Vector128<short>.Zero, max).AsByte());
        }
    }

    /// <summary>Adds eight residuals to a row.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddRow8<P>(byte[] dst, int d, Vector128<short> r) where P : struct, IPixel
    {
        if (P.Size == 1)
        {
            var v = Simd.Widen8(Simd.Load8(dst, d)) + r;
            Simd.Store8(dst, d, Simd.PackUs(v, v));
        }
        else Simd.Store16(dst, d, Vector128.Clamp(Simd.Load16(dst, d).AsInt16() + r, Vector128<short>.Zero, Vector128.Create((short)((1 << P.Depth) - 1))).AsByte());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddRow16<P>(byte[] dst, int d, Vector256<short> r) where P : struct, IPixel
    {
        if (P.Size == 1) Simd.Store16(dst, d, Simd.PackUs(Simd.Widen16(Simd.Load16(dst, d)) + r));
        else
        {
            var v = Vector256.Create(new ReadOnlySpan<byte>(dst, d, 32)).AsInt16() + r;
            Vector256.Clamp(v, Vector256<short>.Zero, Vector256.Create((short)((1 << P.Depth) - 1))).AsByte().CopyTo(new Span<byte>(dst, d, 32));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Coef8(Span<int> c, int i)
    {
        var v = Vector256.Create((ReadOnlySpan<int>)c.Slice(i, 8));
        return Vector128.Narrow(v.GetLower(), v.GetUpper());
    }

    private static void Transpose4(Span<Vector128<short>> x)
    {
        x = x[..4];
        var a = Simd.ZipLow(x[0], x[1]).AsInt32();
        var b = Simd.ZipLow(x[2], x[3]).AsInt32();
        var l = Simd.ZipLow(a, b);
        var h = Simd.ZipHigh(a, b);
        x[0] = l.AsInt16();
        x[1] = Vector128.Create(l.GetUpper(), l.GetUpper()).AsInt16();
        x[2] = h.AsInt16();
        x[3] = Vector128.Create(h.GetUpper(), h.GetUpper()).AsInt16();
    }

    private void Add4<P>(int type, byte[] dst, int d, int stride, Span<int> c) where P : struct, IPixel
    {
        var x = _x8.AsSpan(0, 4);
        var c01 = Vector256.Create((ReadOnlySpan<int>)c[..8]);
        var c23 = Vector256.Create((ReadOnlySpan<int>)c.Slice(8, 8));
        Simd.ClearBlock(c);
        x[0] = Vector128.Narrow(c01.GetLower(), c01.GetLower());
        x[1] = Vector128.Narrow(c01.GetUpper(), c01.GetUpper());
        x[2] = Vector128.Narrow(c23.GetLower(), c23.GetLower());
        x[3] = Vector128.Narrow(c23.GetUpper(), c23.GetUpper());
        if ((type & 1) != 0) T8.Iadst4(x); else T8.Idct4(x);
        Transpose4(x);
        if ((type & 2) != 0) T8.Iadst4(x); else T8.Idct4(x);
        var r = Vector128.Create((short)8);
        for (int y = 0; y < x.Length; y++, d += stride)
        {
            var v = Simd.AddSaturate(x[y], r) >> 4;
            if (P.Size == 1)
            {
                v += Simd.Widen8(Simd.Load4(dst, d));
                Simd.Store4(dst, d, Simd.PackUs(v, v));
            }
            else Simd.Store8(dst, d, Vector128.Clamp(Simd.Load8(dst, d).AsInt16() + v, Vector128<short>.Zero, Vector128.Create((short)((1 << P.Depth) - 1))).AsByte());
        }
    }

    private static void Transpose8(Span<Vector128<short>> x)
    {
        x = x[..8];
        Vector128<int> a0 = Simd.ZipLow(x[0], x[1]).AsInt32(), a1 = Simd.ZipHigh(x[0], x[1]).AsInt32();
        Vector128<int> a2 = Simd.ZipLow(x[2], x[3]).AsInt32(), a3 = Simd.ZipHigh(x[2], x[3]).AsInt32();
        Vector128<int> a4 = Simd.ZipLow(x[4], x[5]).AsInt32(), a5 = Simd.ZipHigh(x[4], x[5]).AsInt32();
        Vector128<int> a6 = Simd.ZipLow(x[6], x[7]).AsInt32(), a7 = Simd.ZipHigh(x[6], x[7]).AsInt32();
        Vector128<int> b0 = Simd.ZipLow(a0, a2), b1 = Simd.ZipHigh(a0, a2), b2 = Simd.ZipLow(a1, a3), b3 = Simd.ZipHigh(a1, a3);
        Vector128<int> b4 = Simd.ZipLow(a4, a6), b5 = Simd.ZipHigh(a4, a6), b6 = Simd.ZipLow(a5, a7), b7 = Simd.ZipHigh(a5, a7);
        x[0] = Simd.Low64(b0, b4).AsInt16();
        x[1] = Simd.High64(b0, b4).AsInt16();
        x[2] = Simd.Low64(b1, b5).AsInt16();
        x[3] = Simd.High64(b1, b5).AsInt16();
        x[4] = Simd.Low64(b2, b6).AsInt16();
        x[5] = Simd.High64(b2, b6).AsInt16();
        x[6] = Simd.Low64(b3, b7).AsInt16();
        x[7] = Simd.High64(b3, b7).AsInt16();
    }

    private void Add8<P>(int type, byte[] dst, int d, int stride, Span<int> c) where P : struct, IPixel
    {
        var x = _x8.AsSpan(0, 8);
        for (int i = 0; i < x.Length; i++) x[i] = Coef8(c, 8 * i);
        if ((type & 1) != 0) T8.Iadst8(x); else T8.Idct8(x);
        Transpose8(x);
        if ((type & 2) != 0) T8.Iadst8(x); else T8.Idct8(x);
        var r = Vector128.Create((short)16);
        for (int y = 0; y < x.Length; y++, d += stride) AddRow8<P>(dst, d, Simd.AddSaturate(x[y], r) >> 5);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Blend(Vector256<short> a, Vector256<short> b, [ConstantExpected] byte control) =>
        Avx2.IsSupported ? Avx2.Permute2x128(a, b, control)
            : control == 0x20 ? Vector256.Create(a.GetLower(), b.GetLower()) : Vector256.Create(a.GetUpper(), b.GetUpper());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Zip16L(Vector256<short> a, Vector256<short> b) =>
        Avx2.IsSupported ? Avx2.UnpackLow(a, b) : Vector256.Create(Simd.ZipLow(a.GetLower(), b.GetLower()), Simd.ZipLow(a.GetUpper(), b.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Zip16H(Vector256<short> a, Vector256<short> b) =>
        Avx2.IsSupported ? Avx2.UnpackHigh(a, b) : Vector256.Create(Simd.ZipHigh(a.GetLower(), b.GetLower()), Simd.ZipHigh(a.GetUpper(), b.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Zip32L(Vector256<short> a, Vector256<short> b) => Avx2.IsSupported ? Avx2.UnpackLow(a.AsInt32(), b.AsInt32()).AsInt16()
        : Vector256.Create(Simd.ZipLow(a.GetLower().AsInt32(), b.GetLower().AsInt32()), Simd.ZipLow(a.GetUpper().AsInt32(), b.GetUpper().AsInt32())).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Zip32H(Vector256<short> a, Vector256<short> b) => Avx2.IsSupported ? Avx2.UnpackHigh(a.AsInt32(), b.AsInt32()).AsInt16()
        : Vector256.Create(Simd.ZipHigh(a.GetLower().AsInt32(), b.GetLower().AsInt32()), Simd.ZipHigh(a.GetUpper().AsInt32(), b.GetUpper().AsInt32())).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Zip64L(Vector256<short> a, Vector256<short> b) => Avx2.IsSupported ? Avx2.UnpackLow(a.AsInt64(), b.AsInt64()).AsInt16()
        : Vector256.Create(Simd.Low64(a.GetLower().AsInt32(), b.GetLower().AsInt32()), Simd.Low64(a.GetUpper().AsInt32(), b.GetUpper().AsInt32())).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Zip64H(Vector256<short> a, Vector256<short> b) => Avx2.IsSupported ? Avx2.UnpackHigh(a.AsInt64(), b.AsInt64()).AsInt16()
        : Vector256.Create(Simd.High64(a.GetLower().AsInt32(), b.GetLower().AsInt32()), Simd.High64(a.GetUpper().AsInt32(), b.GetUpper().AsInt32())).AsInt16();

    /// <summary>Transposes the two 8x8 blocks held by the 128 bit halves of eight vectors.</summary>
    internal static void Transpose8x2(Span<Vector256<short>> x)
    {
        x = x[..8];
        Vector256<short> a0 = Zip16L(x[0], x[1]), a1 = Zip16H(x[0], x[1]), a2 = Zip16L(x[2], x[3]), a3 = Zip16H(x[2], x[3]);
        Vector256<short> a4 = Zip16L(x[4], x[5]), a5 = Zip16H(x[4], x[5]), a6 = Zip16L(x[6], x[7]), a7 = Zip16H(x[6], x[7]);
        Vector256<short> b0 = Zip32L(a0, a2), b1 = Zip32H(a0, a2), b2 = Zip32L(a1, a3), b3 = Zip32H(a1, a3);
        Vector256<short> b4 = Zip32L(a4, a6), b5 = Zip32H(a4, a6), b6 = Zip32L(a5, a7), b7 = Zip32H(a5, a7);
        x[0] = Zip64L(b0, b4);
        x[1] = Zip64H(b0, b4);
        x[2] = Zip64L(b1, b5);
        x[3] = Zip64H(b1, b5);
        x[4] = Zip64L(b2, b6);
        x[5] = Zip64H(b2, b6);
        x[6] = Zip64L(b3, b7);
        x[7] = Zip64H(b3, b7);
    }

    /// <summary>16x16 and 32x32 with 16 bit lanes.</summary>
    private void AddLarge<P>(int tx, int type, byte[] dst, int d, int stride, int[] coef, int co, int n) where P : struct, IPixel
    {
        int size = 4 << tx;
        var tmp = _tmp.AsSpan(0, size * size);
        var x = _x16.AsSpan(0, size);
        var t = _x16.AsSpan(32, 48);
        if (n == 8)
        {
            var y = _x8.AsSpan(0, size);
            for (int k = 0; k < 8; k++) y[k] = Coef8(coef.AsSpan(co + k * size, 8), 0);
            y[8..].Clear();
            if (tx == 3) T8.Idct32(y, _x8.AsSpan(32, 48));
            else if ((type & 1) != 0) T8.Iadst16(y, _x8.AsSpan(32, 48));
            else T8.Idct16(y, _x8.AsSpan(32, 48));
            for (int o = 0; o < size; o += 8)
            {
                var b = y.Slice(o, 8);
                Transpose8(b);
                for (int k = 0; k < b.Length; k++) b[k].CopyTo(tmp.Slice(k * size + o, 8));
            }
        }
        else
        {
            for (int g = 0; g < n; g += 16)
            {
                for (int k = 0; k < n; k++)
                {
                    var c = coef.AsSpan(co + k * size + g, 16);
                    x[k] = Vector256.Narrow(Vector256.Create((ReadOnlySpan<int>)c[..8]), Vector256.Create((ReadOnlySpan<int>)c.Slice(8, 8)));
                }
                x[n..].Clear();
                if (tx == 3) T16.Idct32(x, t);
                else if ((type & 1) != 0) T16.Iadst16(x, t);
                else T16.Idct16(x, t);
                for (int o = 0; o < size; o += 16)
                {
                    var b = x.Slice(o, 16);
                    Transpose8x2(b[..8]);
                    Transpose8x2(b[8..]);
                    var lo = tmp[(g * size + o)..];
                    var hi = tmp[((g + 8) * size + o)..];
                    for (int k = 0; k < 8; k++)
                    {
                        Blend(b[k], b[k + 8], 0x20).CopyTo(lo.Slice(k * size, 16));
                        Blend(b[k], b[k + 8], 0x31).CopyTo(hi.Slice(k * size, 16));
                    }
                }
            }
        }
        var r = Vector256.Create((short)32);
        for (int g = 0; g < size; g += 16)
        {
            for (int k = 0; k < n; k++) x[k] = Vector256.Create((ReadOnlySpan<short>)tmp.Slice(k * size + g, 16));
            x[n..].Clear();
            if (tx == 3) T16.Idct32(x, t);
            else if ((type & 2) != 0) T16.Iadst16(x, t);
            else T16.Idct16(x, t);
            for (int y = 0, p = d + g * P.Size; y < x.Length; y++, p += stride) AddRow16<P>(dst, p, Simd.AddSaturate(x[y], r) >> 6);
        }
    }

    // --- high bit depth with large coefficients ---

    private static void Transpose8Hi(Span<Vector256<int>> x)
    {
        // as four 4x4 blocks
        x = x[..8];
        for (int i = 0; i < 4; i++)
        {
            Vector256<int> a = x[i], b = x[i + 4];
            x[i] = Vector256.Create(a.GetLower(), b.GetLower());
            x[i + 4] = Vector256.Create(a.GetUpper(), b.GetUpper());
        }
        for (int i = 0; i < 8; i += 4)
        {
            Vector256<int> a = x[i], b = x[i + 1], c = x[i + 2], d = x[i + 3];
            Vector128<int> l0 = a.GetLower(), l1 = b.GetLower(), l2 = c.GetLower(), l3 = d.GetLower();
            Vector128<int> h0 = a.GetUpper(), h1 = b.GetUpper(), h2 = c.GetUpper(), h3 = d.GetUpper();
            Simd.Transpose4(ref l0, ref l1, ref l2, ref l3);
            Simd.Transpose4(ref h0, ref h1, ref h2, ref h3);
            x[i] = Vector256.Create(l0, h0);
            x[i + 1] = Vector256.Create(l1, h1);
            x[i + 2] = Vector256.Create(l2, h2);
            x[i + 3] = Vector256.Create(l3, h3);
        }
    }

    private void RunHi(int size, bool adst, Span<Vector256<int>> x)
    {
        var t = _xHi.AsSpan(32, 48);
        switch (size)
        {
            case 4: if (adst) THi.Iadst4(x); else THi.Idct4(x); break;
            case 8: if (adst) THi.Iadst8(x); else THi.Idct8(x); break;
            case 16: if (adst) THi.Iadst16(x, t); else THi.Idct16(x, t); break;
            default: THi.Idct32(x, t); break;
        }
    }

    private void Add4Hi<P>(int type, byte[] dst, int d, int stride, Span<int> c) where P : struct, IPixel
    {
        var x = _xHi.AsSpan(0, 4);
        for (int i = 0; i < 4; i++) x[i] = Vector256.Create(Vector128.Create((ReadOnlySpan<int>)c.Slice(4 * i, 4)), Vector128<int>.Zero);
        Simd.ClearBlock(c);
        RunHi(4, (type & 1) != 0, x);
        Vector128<int> a = x[0].GetLower(), b = x[1].GetLower(), e = x[2].GetLower(), f = x[3].GetLower();
        Simd.Transpose4(ref a, ref b, ref e, ref f);
        x[0] = Vector256.Create(a, a);
        x[1] = Vector256.Create(b, b);
        x[2] = Vector256.Create(e, e);
        x[3] = Vector256.Create(f, f);
        RunHi(4, (type & 2) != 0, x);
        for (int y = 0; y < 4; y++, d += stride) P.Store4(dst, d, P.Load4(dst, d) + ((x[y].GetLower() + Vector128.Create(8)) >> 4));
    }

    private void AddHi<P>(int tx, int type, byte[] dst, int d, int stride, int[] coef, int co, int n) where P : struct, IPixel
    {
        int size = 4 << tx, bits = Math.Min(4 + tx, 6);
        var tmp = _tmpHi.AsSpan(0, size * size);
        var x = _xHi.AsSpan(0, size);
        for (int g = 0; g < n; g += 8)
        {
            for (int k = 0; k < n; k++) x[k] = Vector256.Create(new ReadOnlySpan<int>(coef, co + k * size + g, 8));
            x[n..].Clear();
            RunHi(size, (type & 1) != 0, x);
            for (int o = 0; o < size; o += 8)
            {
                var b = x.Slice(o, 8);
                Transpose8Hi(b);
                for (int k = 0; k < b.Length; k++) b[k].CopyTo(tmp.Slice((g + k) * size + o, 8));
            }
        }
        var r = Vector256.Create(1 << (bits - 1));
        for (int g = 0; g < size; g += 8)
        {
            for (int k = 0; k < n; k++) x[k] = Vector256.Create((ReadOnlySpan<int>)tmp.Slice(k * size + g, 8));
            x[n..].Clear();
            RunHi(size, (type & 2) != 0, x);
            for (int y = 0, p = d + g * P.Size; y < x.Length; y++, p += stride) P.Store8(dst, p, P.Load8(dst, p) + ((x[y] + r) >> bits));
        }
    }
}
