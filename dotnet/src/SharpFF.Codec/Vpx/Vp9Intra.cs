// Port of the intra prediction functions of libavcodec/vp9dsp_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Vpx;

/// <summary>Size of a square block as a type, so that the code of each size has constant loops.</summary>
internal interface IVp9Size
{
    static abstract int Log2 { get; }
}
internal readonly struct Size4 : IVp9Size { public static int Log2 => 2; }
internal readonly struct Size8 : IVp9Size { public static int Log2 => 3; }
internal readonly struct Size16 : IVp9Size { public static int Log2 => 4; }
internal readonly struct Size32 : IVp9Size { public static int Log2 => 5; }

/// <summary>
/// Intra prediction. The left edge is stored bottom up (except for <see cref="HorUp"/>), so that left, top left and top form one
/// sequence for the diagonal modes. The directional modes compute filtered edges and copy shifted runs of them to the rows.
/// </summary>
internal sealed class Vp9Intra
{
    public const int Vert = 0, Hor = 1, Dc = 2, DiagDownLeft = 3, DiagDownRight = 4, VertRight = 5, HorDown = 6, VertLeft = 7, HorUp = 8, Tm = 9,
        LeftDc = 10, TopDc = 11, Dc128 = 12, Dc127 = 13, Dc129 = 14;

    private const int Margin = 64;
    // filtered edges with room for vector sized overruns
    private readonly byte[] _a = new byte[2 * 96 + 2 * Margin], _b = new byte[2 * 96 + 2 * Margin], _e = new byte[2 * 96 + 2 * Margin];

    /// <param name="left">Left edge from index 0.</param>
    /// <param name="top">Top edge at <paramref name="t"/>, with the top left sample before it if the mode needs that.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Predict<P, S>(int mode, byte[] dst, int d, int stride, byte[] left, byte[] top, int t) where P : struct, IPixel where S : struct, IVp9Size
    {
        int size = 1 << S.Log2, n = size * P.Size, v;
        switch (mode)
        {
            case Vert:
                if (n < 32)
                {
                    var r = n == 4 ? Simd.Load4(top, t) : n == 8 ? Simd.Load8(top, t) : Simd.Load16(top, t);
                    for (int y = 0; y < size; y++, d += stride) Store(dst, d, n, r);
                }
                else
                {
                    Vector256<byte> r = Load32(top, t), q = n == 64 ? Load32(top, t + 32) : r;
                    for (int y = 0; y < size; y++, d += stride)
                    {
                        r.CopyTo(new Span<byte>(dst, d, 32));
                        if (n == 64) q.CopyTo(new Span<byte>(dst, d + 32, 32));
                    }
                }
                return;
            case Hor:
                for (int i = n - P.Size; i >= 0; i -= P.Size, d += stride) StoreAll(dst, d, n, Splat<P>(P.Get(left, i)));
                return;
            case Dc: v = Sum<P, S>(left, 0) + Sum<P, S>(top, t) + size >> S.Log2 + 1; break;
            case LeftDc: v = Sum<P, S>(left, 0) + size / 2 >> S.Log2; break;
            case TopDc: v = Sum<P, S>(top, t) + size / 2 >> S.Log2; break;
            case Dc128: v = 128 << (P.Depth - 8); break;
            case Dc127: v = (128 << (P.Depth - 8)) - 1; break;
            case Dc129: v = (128 << (P.Depth - 8)) + 1; break;
            case Tm: TrueMotion<P>(dst, d, stride, left, 0, top, t, size); return;
            case DiagDownLeft: PredictDownLeft<P>(dst, d, stride, top, t, size, n); return;
            case VertLeft: PredictVertLeft<P>(dst, d, stride, top, t, size, n); return;
            case HorUp: PredictHorUp<P>(dst, d, stride, left, 0, size, n); return;
            default: PredictDiagonal<P>(mode, dst, d, stride, left, 0, top, t, size, n); return;
        }
        var dc = Splat<P>(v);
        for (int y = 0; y < size; y++, d += stride) StoreAll(dst, d, n, dc);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Load32(byte[] a, int i) => Vector256.Create(new ReadOnlySpan<byte>(a, i, 32));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Splat<P>(int v) where P : struct, IPixel => P.Size == 1 ? Vector256.Create((byte)v) : Vector256.Create((ushort)v).AsByte();

    /// <summary>Stores 4, 8 or 16 bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(byte[] dst, int d, int n, Vector128<byte> r)
    {
        if (n == 4) Simd.Store4(dst, d, r); else if (n == 8) Simd.Store8(dst, d, r); else Simd.Store16(dst, d, r);
    }

    /// <summary>Stores a row of equal samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreAll(byte[] dst, int d, int n, Vector256<byte> r)
    {
        if (n < 32) Store(dst, d, n, r.GetLower());
        else
        {
            r.CopyTo(new Span<byte>(dst, d, 32));
            if (n == 64) r.CopyTo(new Span<byte>(dst, d + 32, 32));
        }
    }

    /// <summary>The left edge from the picture: bottom up, or top down for <see cref="HorUp"/>. Whole words are written, so that vector loads can follow at once.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void LoadLeft<P, S>(byte[] left, byte[] buf, int s, int stride, bool topDown) where P : struct, IPixel where S : struct, IVp9Size
    {
        int n = P.Size << S.Log2;
        if (n == 4)
        {
            uint v = (uint)(buf[s] << 24 | buf[s + stride] << 16 | buf[s + 2 * stride] << 8 | buf[s + 3 * stride]);
            BinaryPrimitives.WriteUInt32LittleEndian(left, topDown ? BinaryPrimitives.ReverseEndianness(v) : v);
            return;
        }
        for (int i = 0; i < n; i += 8)
        {
            ulong v;
            if (P.Size == 1)
            {
                uint a = (uint)(buf[s] << 24 | buf[s + stride] << 16 | buf[s + 2 * stride] << 8 | buf[s + 3 * stride]);
                s += 4 * stride;
                v = (ulong)a << 32 | (uint)(buf[s] << 24 | buf[s + stride] << 16 | buf[s + 2 * stride] << 8 | buf[s + 3 * stride]);
                if (topDown) v = BinaryPrimitives.ReverseEndianness(v);
            }
            else
            {
                ulong a = (uint)P.Get(buf, s), b = (uint)P.Get(buf, s + stride), c = (uint)P.Get(buf, s + 2 * stride), e = (uint)P.Get(buf, s + 3 * stride);
                v = topDown ? a | b << 16 | c << 32 | e << 48 : e | c << 16 | b << 32 | a << 48;
            }
            s += 4 * stride;
            BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(left, topDown ? i : n - 8 - i, 8), v);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyRow(byte[] dst, int d, byte[] src, int s, int n)
    {
        if (n == 4) Simd.Store4(dst, d, Simd.Load4(src, s));
        else if (n == 8) Simd.Store8(dst, d, Simd.Load8(src, s));
        else
            for (int x = 0; x < n; x += 16) Simd.Store16(dst, d + x, Simd.Load16(src, s + x));
    }

    /// <summary>Copies <paramref name="rows"/> runs of <paramref name="n"/> bytes; the source advances by <paramref name="step"/> bytes per row.</summary>
    private static void CopyRows(byte[] dst, int d, int stride, byte[] src, int s, int step, int n, int rows)
    {
        for (; rows > 0; rows--, d += stride, s += step) CopyRow(dst, d, src, s, n);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillRow<P>(byte[] dst, int d, int n, int v) where P : struct, IPixel
    {
        var r = P.Size == 1 ? Vector128.Create((byte)v) : Vector128.Create((ushort)v).AsByte();
        if (n == 4) Simd.Store4(dst, d, r);
        else if (n == 8) Simd.Store8(dst, d, r);
        else
            for (int x = 0; x < n; x += 16) Simd.Store16(dst, d + x, r);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Sum<P, S>(byte[] a, int i) where P : struct, IPixel where S : struct, IVp9Size
    {
        int s = 0, size = 1 << S.Log2;
        if (P.Size == 1)
        {
            if (Sse2.IsSupported)
            {
                if (size <= 8) return Sse2.SumAbsoluteDifferences(size == 4 ? Simd.Load4(a, i) : Simd.Load8(a, i), Vector128<byte>.Zero).AsInt32().ToScalar();
                var v = Sse2.SumAbsoluteDifferences(Simd.Load16(a, i), Vector128<byte>.Zero);
                if (size == 32) v += Sse2.SumAbsoluteDifferences(Simd.Load16(a, i + 16), Vector128<byte>.Zero);
                return v.AsInt32().ToScalar() + v.AsInt32().GetElement(2);
            }
            for (int k = 0; k < size; k++) s += a[i + k];
            return s;
        }
        if (size == 4) return Vector128.Sum(P.Load4(a, i));
        for (int k = 0; k < size; k += 8) s += Vector256.Sum(P.Load8(a, i + 2 * k));
        return s;
    }

    private static void TrueMotion<P>(byte[] dst, int d, int stride, byte[] left, int l, byte[] top, int t, int size) where P : struct, IPixel
    {
        int tl = P.Get(top, t - P.Size);
        l += (size - 1) * P.Size;
        if (P.Size == 1)
        {
            if (size <= 8)
            {
                var a = Simd.Widen8(size == 4 ? Simd.Load4(top, t) : Simd.Load8(top, t));
                for (int y = 0; y < size; y++, d += stride, l--)
                {
                    var v = a + Vector128.Create((short)(left[l] - tl));
                    v = Simd.PackUs(v, v).AsInt16();
                    if (size == 4) Simd.Store4(dst, d, v.AsByte()); else Simd.Store8(dst, d, v.AsByte());
                }
                return;
            }
            var a0 = Simd.Widen16(Simd.Load16(top, t));
            var a1 = size == 32 ? Simd.Widen16(Simd.Load16(top, t + 16)) : a0;
            for (int y = 0; y < size; y++, d += stride, l--)
            {
                var v = Vector256.Create((short)(left[l] - tl));
                Simd.Store16(dst, d, Simd.PackUs(a0 + v));
                if (size == 32) Simd.Store16(dst, d + 16, Simd.PackUs(a1 + v));
            }
            return;
        }
        var max = Vector128.Create((short)((1 << P.Depth) - 1));
        for (int y = 0; y < size; y++, d += stride, l -= P.Size)
        {
            var v = Vector128.Create((short)(P.Get(left, l) - tl));
            if (size == 4) Simd.Store8(dst, d, Vector128.Clamp(Simd.Load8(top, t).AsInt16() + v, Vector128<short>.Zero, max).AsByte());
            else
                for (int x = 0; x < 2 * size; x += 16)
                    Simd.Store16(dst, d + x, Vector128.Clamp(Simd.Load16(top, t + x).AsInt16() + v, Vector128<short>.Zero, max).AsByte());
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Avg<P>(Vector128<byte> a, Vector128<byte> b) where P : struct, IPixel
    {
        if (P.Size == 1) return Simd.Average(a, b);
        if (Sse2.IsSupported) return Sse2.Average(a.AsUInt16(), b.AsUInt16()).AsByte();
        return ((a.AsUInt16() + b.AsUInt16() + Vector128<ushort>.One) >>> 1).AsByte();
    }

    /// <summary>dst[i] = (src[i] + src[i + 1] + 1) >> 1 for at least <paramref name="n"/> bytes.</summary>
    private static void Avg2<P>(byte[] dst, int d, byte[] src, int s, int n) where P : struct, IPixel
    {
        for (int i = 0; i < n; i += 16) Simd.Store16(dst, d + i, Avg<P>(Simd.Load16(src, s + i), Simd.Load16(src, s + i + P.Size)));
    }

    /// <summary>dst[i] = (src[i] + 2 * src[i + 1] + src[i + 2] + 2) >> 2 for at least <paramref name="n"/> bytes.</summary>
    private static void Avg3<P>(byte[] dst, int d, byte[] src, int s, int n) where P : struct, IPixel
    {
        for (int i = 0; i < n; i += 16)
        {
            Vector128<byte> a = Simd.Load16(src, s + i), b = Simd.Load16(src, s + i + P.Size), c = Simd.Load16(src, s + i + 2 * P.Size);
            if (P.Size == 1)
            {
                // floor((a + c) / 2), then the rounded average with b
                var f = Simd.Average(a, c) - ((a ^ c) & Vector128<byte>.One);
                Simd.Store16(dst, d + i, Simd.Average(f, b));
            }
            else
                Simd.Store16(dst, d + i, ((a.AsUInt16() + (b.AsUInt16() << 1) + c.AsUInt16() + Vector128.Create((ushort)2)) >>> 2).AsByte());
        }
    }

    /// <summary>Copies an edge into <see cref="_e"/> and extends it with its last sample.</summary>
    private void Extend<P>(byte[] src, int s, int n) where P : struct, IPixel
    {
        CopyRow(_e, Margin, src, s, n);
        int v = P.Get(src, s + n - P.Size);
        FillRow<P>(_e, Margin + n, Math.Max(n, 32) + 16, v);
    }

    private void PredictDownLeft<P>(byte[] dst, int d, int stride, byte[] top, int t, int size, int n) where P : struct, IPixel
    {
        if (size == 4)
        {
            Avg3<P>(_a, Margin, top, t, 2 * n);
            P.Set(_a, Margin + 6 * P.Size, P.Get(top, t + 7 * P.Size));
        }
        else
        {
            Extend<P>(top, t, n);
            Avg3<P>(_a, Margin, _e, Margin, 2 * n);
        }
        CopyRows(dst, d, stride, _a, Margin, P.Size, n, size);
    }

    private void PredictVertLeft<P>(byte[] dst, int d, int stride, byte[] top, int t, int size, int n) where P : struct, IPixel
    {
        if (size != 4)
        {
            Extend<P>(top, t, n);
            (top, t) = (_e, Margin);
        }
        Avg2<P>(_a, Margin, top, t, 2 * n);
        Avg3<P>(_b, Margin, top, t, 2 * n);
        CopyRows(dst, d, 2 * stride, _a, Margin, P.Size, n, size / 2);
        CopyRows(dst, d + stride, 2 * stride, _b, Margin, P.Size, n, size / 2);
    }

    /// <summary>Interleaves samples of _a and _b into _e.</summary>
    private void Interleave<P>(int samples) where P : struct, IPixel
    {
        for (int i = 0; i < samples * P.Size; i += 16)
        {
            Vector128<byte> a = Simd.Load16(_a, Margin + i), b = Simd.Load16(_b, Margin + i);
            Simd.Store16(_e, Margin + 2 * i, P.Size == 1 ? Simd.ZipLow(a, b) : Simd.ZipLow(a.AsInt16(), b.AsInt16()).AsByte());
            Simd.Store16(_e, Margin + 2 * i + 16, P.Size == 1 ? Simd.ZipHigh(a, b) : Simd.ZipHigh(a.AsInt16(), b.AsInt16()).AsByte());
        }
    }

    private void PredictHorUp<P>(byte[] dst, int d, int stride, byte[] left, int l, int size, int n) where P : struct, IPixel
    {
        Extend<P>(left, l, n);
        Avg2<P>(_a, Margin, _e, Margin, n);
        Avg3<P>(_b, Margin, _e, Margin, n);
        int last = P.Get(left, l + n - P.Size);
        Interleave<P>(size);
        FillRow<P>(_e, Margin + 2 * n - 2 * P.Size, Math.Max(n, 32), last);
        CopyRows(dst, d, stride, _e, Margin, 2 * P.Size, n, size);
    }

    private void PredictDiagonal<P>(int mode, byte[] dst, int d, int stride, byte[] left, int l, byte[] top, int t, int size, int n) where P : struct, IPixel
    {
        // the edge from bottom left to top right; sample 0 is left[0], size is the top left one
        CopyRow(_e, Margin, left, l, n);
        CopyRow(_e, Margin + n + P.Size, top, t, n);
        P.Set(_e, Margin + n, P.Get(top, t - P.Size));
        if (mode == DiagDownRight)
        {
            Avg3<P>(_a, Margin, _e, Margin, 2 * n);
            CopyRows(dst, d, stride, _a, Margin + n - P.Size, -P.Size, n, size);
            return;
        }
        if (mode == VertRight)
        {
            Avg2<P>(_a, Margin, _e, Margin + n, n);
            Avg3<P>(_b, Margin, _e, Margin, 2 * n);
            // _b[size - 1 + i] is the filter centred on top[i - 1]
            CopyRow(_e, Margin, _b, Margin + n - P.Size, n);
            // the even rows shift in the filtered left samples size - 2, size - 4, ..., the odd ones size - 3, size - 5, ...
            for (int k = 1; k < size / 2; k++)
            {
                P.Set(_a, Margin - k * P.Size, P.Get(_b, Margin + (size - 2 * k) * P.Size));
                P.Set(_e, Margin - k * P.Size, P.Get(_b, Margin + (size - 1 - 2 * k) * P.Size));
            }
            CopyRows(dst, d, 2 * stride, _a, Margin, -P.Size, n, size / 2);
            CopyRows(dst, d + stride, 2 * stride, _e, Margin, -P.Size, n, size / 2);
            return;
        }
        // HorDown
        Avg2<P>(_a, Margin, _e, Margin, n);
        Avg3<P>(_b, Margin, _e, Margin, 2 * n);
        // after the interleaved pairs of the left edge the row continues with the filtered top edge
        int tail = Margin + n;
        Interleave<P>(size);
        CopyRow(_e, Margin + 2 * n, _b, tail, n);
        CopyRows(dst, d, stride, _e, Margin + 2 * n - 2 * P.Size, -2 * P.Size, n, size);
    }
}
