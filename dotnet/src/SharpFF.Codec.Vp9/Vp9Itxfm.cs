// Port of the inverse transforms of libavcodec/vp9dsp_template.c (LGPL-2.1-or-later).
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Vpx;

using T8 = Vp9Transform<Lanes8, Vector128<short>, Lanes8.Wide>;
using T32 = Vp9Transform<Lanes32, Vector512<short>, Lanes32.Wide>;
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

    private readonly Vector128<short>[] _x8 = new Vector128<short>[64];
    private readonly Vector256<short>[] _x16 = new Vector256<short>[128];
    private readonly Vector512<short>[] _x32 = new Vector512<short>[64];
    private readonly Vector256<int>[] _xHi = new Vector256<int>[64];
    private readonly int[] _tmpHi = new int[32 * 32];

    /// <summary>[tx * 4 + type][0-1]: largest end of block position for which all coefficients are in the top left quarter of the rows and columns, or half of them.</summary>
    private static readonly short[][] Extents = MakeExtents();

    private static short[][] MakeExtents()
    {
        var r = new short[16][];
        for (int i = 0; i < 16; i++)
        {
            int shift = 2 + (i >> 2), size = 1 << shift;
            var e = r[i] = new short[2];
            int max = 0, n = 0;
            foreach (short pos in Vp9Tables.Scans[i])
            {
                max = Math.Max(max, Math.Max(pos >> shift, pos & (size - 1)));
                n++;
                if (max < size / 4) e[0] = (short)n;
                if (max < size / 2) e[1] = (short)n;
            }
        }
        return r;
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
            var c = coef.AsSpan(co, 16);
            if (!small) Add4Hi<P>(type, dst, d, stride, c);
            else if (type == 0) Add4<P, Dct, Dct>(dst, d, stride, c);
            else if (type == 1) Add4<P, Adst, Dct>(dst, d, stride, c);
            else if (type == 2) Add4<P, Dct, Adst>(dst, d, stride, c);
            else Add4<P, Adst, Adst>(dst, d, stride, c);
            return;
        }
        var ext = Extents[tx * 4 + type];
        if (!small)
        {
            int n = Math.Max(8, eob <= ext[0] ? size / 4 : eob <= ext[1] ? size / 2 : size);
            AddHi<P>(tx, type, dst, d, stride, coef, co, n);
            for (int i = 0; i < n; i++) Simd.ClearBlock(coef.AsSpan(co + i * size, n));
        }
        else if (tx == 1)
        {
            var c = coef.AsSpan(co, 64);
            if (type == 0)
            {
                if (eob <= ext[0]) Add8<P, Dct, Dct, FewInputs>(dst, d, stride, c);
                else if (eob <= ext[1]) Add8<P, Dct, Dct, LowInputs>(dst, d, stride, c);
                else Add8<P, Dct, Dct, AllInputs>(dst, d, stride, c);
            }
            else if (type == 1) Add8<P, Adst, Dct, AllInputs>(dst, d, stride, c);
            else if (type == 2) Add8<P, Dct, Adst, AllInputs>(dst, d, stride, c);
            else Add8<P, Adst, Adst, AllInputs>(dst, d, stride, c);
        }
        else if (tx == 2)
        {
            var c = coef.AsSpan(co, 256);
            if (eob <= ext[0]) Add16<P, FewInputs>(type, dst, d, stride, c);
            else if (eob <= ext[1]) Add16<P, LowInputs>(type, dst, d, stride, c);
            else Add16<P, AllInputs>(type, dst, d, stride, c);
        }
        else
        {
            var c = coef.AsSpan(co, 1024);
            if (eob <= ext[0]) Add32<P, FewInputs>(dst, d, stride, c);
            else if (eob <= ext[1]) Add32<P, LowInputs>(dst, d, stride, c);
            else Add32<P, AllInputs>(dst, d, stride, c);
        }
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

    /// <summary>(v + (1 &lt;&lt; shift - 1)) >> shift.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> RoundShift(Vector128<short> v, int shift) => Ssse3.IsSupported ? Ssse3.MultiplyHighRoundScale(v, Vector128.Create((short)(1 << 15 - shift)))
        : Vector128.AddSaturate(v, Vector128.Create((short)(1 << shift - 1))) >> shift;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> RoundShift(Vector256<short> v, int shift) => Avx2.IsSupported ? Avx2.MultiplyHighRoundScale(v, Vector256.Create((short)(1 << 15 - shift)))
        : Vector256.Create(RoundShift(v.GetLower(), shift), RoundShift(v.GetUpper(), shift));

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
    private static void AddRow32<P>(byte[] dst, int d, Vector512<short> r) where P : struct, IPixel
    {
        if (P.Size == 1)
        {
            var row = new Span<byte>(dst, d, 32);
            var v = Avx512BW.ConvertToVector512Int16(Vector256.Create((ReadOnlySpan<byte>)row)) + r;
            Avx512BW.ConvertToVector256ByteWithSaturation(Vector512.Max(v, Vector512<short>.Zero).AsUInt16()).CopyTo(row);
        }
        else
        {
            var row = new Span<byte>(dst, d, 64);
            Vector512.Clamp(Vector512.Create((ReadOnlySpan<byte>)row).AsInt16() + r, Vector512<short>.Zero, Vector512.Create((short)((1 << P.Depth) - 1))).AsByte().CopyTo(row);
        }
    }

    /// <summary>Takes eight coefficients, leaving zeros.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Take8(Span<int> c, int i)
    {
        var s = c.Slice(i, 8);
        var v = Vector256.Create((ReadOnlySpan<int>)s);
        Vector256<int>.Zero.CopyTo(s);
        // the values fit
        return Sse2.IsSupported ? Sse2.PackSignedSaturate(v.GetLower(), v.GetUpper()) : Vector128.Narrow(v.GetLower(), v.GetUpper());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Take16(Span<int> c, int i)
    {
        var s = c.Slice(i, 16);
        Vector256<int> a = Vector256.Create((ReadOnlySpan<int>)s), b = Vector256.Create((ReadOnlySpan<int>)s.Slice(8, 8));
        Vector256<int>.Zero.CopyTo(s);
        Vector256<int>.Zero.CopyTo(s.Slice(8, 8));
        // the values fit
        return Avx2.IsSupported ? Avx2.Permute4x64(Avx2.PackSignedSaturate(a, b).AsInt64(), 0xD8).AsInt16() : Vector256.Narrow(a, b);
    }

    private interface IKind { static abstract bool IsAdst { get; } }
    private readonly struct Dct : IKind { public static bool IsAdst => false; }
    private readonly struct Adst : IKind { public static bool IsAdst => true; }

    /// <summary>4x4: <typeparamref name="K1"/> in the first pass, <typeparamref name="K2"/> in the second one.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Add4<P, K1, K2>(byte[] dst, int d, int stride, Span<int> c) where P : struct, IPixel where K1 : struct, IKind where K2 : struct, IKind
    {
        Vector128<short> v0 = Take8(c, 0), v2 = Take8(c, 8);
        Vector128<short> v1 = High(v0), v3 = High(v2);
        if (K1.IsAdst) T8.Iadst4(ref v0, ref v1, ref v2, ref v3); else T8.Idct4(ref v0, ref v1, ref v2, ref v3);
        Vector128<int> a = Simd.ZipLow(v0, v1).AsInt32(), b = Simd.ZipLow(v2, v3).AsInt32();
        v0 = Simd.ZipLow(a, b).AsInt16();
        v2 = Simd.ZipHigh(a, b).AsInt16();
        v1 = High(v0);
        v3 = High(v2);
        if (K2.IsAdst) T8.Iadst4(ref v0, ref v1, ref v2, ref v3); else T8.Idct4(ref v0, ref v1, ref v2, ref v3);
        AddRow4<P>(dst, d, v0);
        AddRow4<P>(dst, d + stride, v1);
        AddRow4<P>(dst, d + 2 * stride, v2);
        AddRow4<P>(dst, d + 3 * stride, v3);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<short> High(Vector128<short> v) => Simd.High64(v.AsInt32(), v.AsInt32()).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddRow4<P>(byte[] dst, int d, Vector128<short> r) where P : struct, IPixel
    {
        r = RoundShift(r, 4);
        if (P.Size == 1)
        {
            r += Simd.Widen8(Simd.Load4(dst, d));
            Simd.Store4(dst, d, Simd.PackUs(r, r));
        }
        else Simd.Store8(dst, d, Vector128.Clamp(Simd.Load8(dst, d).AsInt16() + r, Vector128<short>.Zero, Vector128.Create((short)((1 << P.Depth) - 1))).AsByte());
    }

    /// <summary>8x8. A method per pass, because the JIT stops to inline in methods that get too big.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Add8<P, K1, K2, Z>(byte[] dst, int d, int stride, Span<int> c) where P : struct, IPixel where K1 : struct, IKind where K2 : struct, IKind where Z : struct, IVp9Inputs
    {
        First8<K1, Z>(c, _x8);
        Second8<P, K2, Z>(dst, d, stride, _x8);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void First8<K1, Z>(Span<int> c, Vector128<short>[] x) where K1 : struct, IKind where Z : struct, IVp9Inputs
    {
        c = c[..64];
        Vector128<short> x0 = Take8(c, 0), x1 = Take8(c, 8), x2 = default, x3 = default, x4 = default, x5 = default, x6 = default, x7 = default;
        if (!Z.MostZero) (x2, x3) = (Take8(c, 16), Take8(c, 24));
        if (!Z.HalfZero) (x4, x5, x6, x7) = (Take8(c, 32), Take8(c, 40), Take8(c, 48), Take8(c, 56));
        if (K1.IsAdst) T8.Iadst8(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7);
        else T8.Idct8<Z>(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7);
        if (Z.HalfZero)
        {
            // only the first four columns count
            Vector128<int> a0 = Simd.ZipLow(x0, x1).AsInt32(), a1 = Simd.ZipLow(x2, x3).AsInt32(), a2 = Simd.ZipLow(x4, x5).AsInt32(), a3 = Simd.ZipLow(x6, x7).AsInt32();
            Vector128<int> b0 = Simd.ZipLow(a0, a1), b1 = Simd.ZipHigh(a0, a1), b2 = Simd.ZipLow(a2, a3), b3 = Simd.ZipHigh(a2, a3);
            x0 = Simd.Low64(b0, b2).AsInt16();
            x1 = Simd.High64(b0, b2).AsInt16();
            x2 = Simd.Low64(b1, b3).AsInt16();
            x3 = Simd.High64(b1, b3).AsInt16();
        }
        else Simd.Transpose8(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7);
        var y = x.AsSpan(0, 8);
        (y[0], y[1], y[2], y[3]) = (x0, x1, x2, x3);
        if (!Z.HalfZero) (y[4], y[5], y[6], y[7]) = (x4, x5, x6, x7);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Second8<P, K2, Z>(byte[] dst, int d, int stride, Vector128<short>[] x) where P : struct, IPixel where K2 : struct, IKind where Z : struct, IVp9Inputs
    {
        var y = x.AsSpan(0, 8);
        Vector128<short> x0 = y[0], x1 = y[1], x2 = y[2], x3 = y[3], x4 = default, x5 = default, x6 = default, x7 = default;
        if (!Z.HalfZero) (x4, x5, x6, x7) = (y[4], y[5], y[6], y[7]);
        if (K2.IsAdst) T8.Iadst8(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7);
        else T8.Idct8<Z>(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7);
        AddRows8<P>(dst, d, d + stride, Vector256.Create(x0, x1));
        AddRows8<P>(dst, d + 2 * stride, d + 3 * stride, Vector256.Create(x2, x3));
        d += 4 * stride;
        AddRows8<P>(dst, d, d + stride, Vector256.Create(x4, x5));
        AddRows8<P>(dst, d + 2 * stride, d + 3 * stride, Vector256.Create(x6, x7));
    }

    /// <summary>Rounds the residuals of two rows of an 8x8 block and adds them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddRows8<P>(byte[] dst, int d, int e, Vector256<short> r) where P : struct, IPixel
    {
        r = Avx2.IsSupported ? Avx2.MultiplyHighRoundScale(r, Vector256.Create((short)1024)) : RoundShift(r, 5);
        if (P.Size == 1)
        {
            var v = Simd.PackUs(Simd.Widen16(Simd.Low64(Simd.Load8(dst, d).AsInt32(), Simd.Load8(dst, e).AsInt32()).AsByte()) + r);
            Simd.Store8(dst, d, v);
            Simd.Store8(dst, e, Simd.High64(v.AsInt32(), v.AsInt32()).AsByte());
        }
        else
        {
            var v = Vector256.Create(Simd.Load16(dst, d), Simd.Load16(dst, e)).AsInt16();
            v = Vector256.Clamp(v + r, Vector256<short>.Zero, Vector256.Create((short)((1 << P.Depth) - 1)));
            Simd.Store16(dst, d, v.GetLower().AsByte());
            Simd.Store16(dst, e, v.GetUpper().AsByte());
        }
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

    /// <summary>16x16 as two halves of eight rows.</summary>
    private static void Transpose16(Span<Vector256<short>> x)
    {
        x = x[..16];
        Transpose8x2(x[..8]);
        Transpose8x2(x[8..]);
        for (int i = 0; i < 8; i++)
        {
            Vector256<short> a = x[i], b = x[i + 8];
            x[i] = Blend(a, b, 0x20);
            x[i + 8] = Blend(a, b, 0x31);
        }
    }

    /// <summary>The first pass with 128 bit vectors: <paramref name="y"/> has eight columns of 16 rows, <paramref name="x"/> gets them as rows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8To16(Span<Vector128<short>> y, Span<Vector256<short>> x)
    {
        y = y[..16];
        x = x[..8];
        for (int i = 0; i < x.Length; i++) x[i] = Vector256.Create(y[i], y[i + 8]);
        Transpose8x2(x);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Add16<P, Z>(int type, byte[] dst, int d, int stride, Span<int> c) where P : struct, IPixel where Z : struct, IVp9Inputs
    {
        c = c[..256];
        var x = _x16.AsSpan(0, 16);
        if (Z.HalfZero)
        {
            var y = _x8.AsSpan(0, 16);
            for (int k = 0; k < (Z.MostZero ? 4 : 8); k++) y[k] = Take8(c, 16 * k);
            if ((type & 1) == 0) T8.Idct16<Z, EveryInput>(y, y);
            else
            {
                if (Z.MostZero) y[4..8].Clear();
                T8.Iadst16<LowInputs>(y, _x8.AsSpan(16, 16));
            }
            Transpose8To16(y, x);
        }
        else
        {
            for (int k = 0; k < x.Length; k++) x[k] = Take16(c, 16 * k);
            if ((type & 1) == 0) T16.Idct16<Z, EveryInput>(x, x); else T16.Iadst16<Z>(x, _x16.AsSpan(16, 16));
            Transpose16(x);
        }
        if ((type & 2) == 0) T16.Idct16<Z, EveryInput>(x, x);
        else if (Z.HalfZero) T16.Iadst16<LowInputs>(x, _x16.AsSpan(16, 16));
        else T16.Iadst16<Z>(x, _x16.AsSpan(16, 16));
        for (int y = 0; y < x.Length; y++, d += stride) AddRow16<P>(dst, d, RoundShift(x[y], 6));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Add32<P, Z>(byte[] dst, int d, int stride, Span<int> c) where P : struct, IPixel where Z : struct, IVp9Inputs
    {
        c = c[..1024];
        // the left and the right half of the inputs of the second pass
        Span<Vector256<short>> l = _x16.AsSpan(0, 32), r = _x16.AsSpan(32, 32);
        if (Z.MostZero)
        {
            var y = _x8.AsSpan(0, 32);
            for (int k = 0; k < 8; k++) y[k] = Take8(c, 32 * k);
            T8.Idct32<Z>(y, _x8.AsSpan(32, 32));
            Transpose8To16(y, l);
            Transpose8To16(y[16..], r);
        }
        else
        {
            var x = _x16.AsSpan(64, 32);
            for (int g = 0; g < (Z.HalfZero ? 16 : 32); g += 16)
            {
                for (int k = 0; k < (Z.HalfZero ? 16 : 32); k++) x[k] = Take16(c, 32 * k + g);
                T16.Idct32<Z>(x, _x16.AsSpan(96, 32));
                Transpose16(x);
                Transpose16(x[16..]);
                x[..16].CopyTo(l[g..]);
                x[16..].CopyTo(r[g..]);
            }
        }
        if (Avx512BW.IsSupported)
        {
            var x = _x32.AsSpan(0, 32);
            for (int k = 0; k < (Z.MostZero ? 8 : Z.HalfZero ? 16 : 32); k++) x[k] = Avx512F.InsertVector256(l[k].AsInt64().ToVector512(), r[k].AsInt64(), 1).AsInt16();
            T32.Idct32<Z>(x, _x32.AsSpan(32, 32));
            for (int y = 0; y < x.Length; y++, d += stride) AddRow32<P>(dst, d, Avx512BW.MultiplyHighRoundScale(x[y], Vector512.Create((short)512)));
            return;
        }
        T16.Idct32<Z>(l, _x16.AsSpan(64, 32));
        T16.Idct32<Z>(r, _x16.AsSpan(64, 32));
        for (int y = 0; y < l.Length; y++, d += stride)
        {
            AddRow16<P>(dst, d, RoundShift(l[y], 6));
            AddRow16<P>(dst, d + 16 * P.Size, RoundShift(r[y], 6));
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
        var t = _xHi.AsSpan(32, 32);
        switch (size)
        {
            case 4: if (adst) THi.Iadst4(ref x[0], ref x[1], ref x[2], ref x[3]); else THi.Idct4(ref x[0], ref x[1], ref x[2], ref x[3]); break;
            case 8:
                if (adst) THi.Iadst8(ref x[0], ref x[1], ref x[2], ref x[3], ref x[4], ref x[5], ref x[6], ref x[7]);
                else THi.Idct8<AllInputs>(ref x[0], ref x[1], ref x[2], ref x[3], ref x[4], ref x[5], ref x[6], ref x[7]);
                break;
            case 16: if (adst) THi.Iadst16<AllInputs>(x, t); else THi.Idct16<AllInputs, EveryInput>(x, x); break;
            default: THi.Idct32<AllInputs>(x, t); break;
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
