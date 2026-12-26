// Port of the pred8x8l functions of libavcodec/h264pred_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.H264;

/// <summary>
/// Intra prediction of 8x8 luma blocks. The filtered neighbours form a line from the bottom of the left column over the corner to the end of
/// the top right row; the diagonal modes slide windows over filtered versions of it.
/// </summary>
internal static partial class H264Pred
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int F3(int a, int b, int c) => (a + 2 * b + c + 2) >> 2;

    /// <summary>Eight samples of the 16 in lo and hi, starting at byte n.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Ext(Vector128<ushort> lo, Vector128<ushort> hi, [ConstantExpected] byte n)
    {
        if (Ssse3.IsSupported) return Ssse3.AlignRight(hi.AsByte(), lo.AsByte(), n).AsUInt16();
        // indices outside of a vector give zero
        var at = Vector128.Create((ushort)0, 1, 2, 3, 4, 5, 6, 7) + Vector128.Create((ushort)(n >> 1));
        return Vector128.Shuffle(lo, at) | Vector128.Shuffle(hi, at - Vector128.Create((ushort)8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> F3(Vector128<ushort> a, Vector128<ushort> b, Vector128<ushort> c) => (a + b + b + c + Vector128.Create((ushort)2)) >>> 2;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> F2(Vector128<ushort> a, Vector128<ushort> b) => (a + b + Vector128<ushort>.One) >>> 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Last(Vector128<ushort> v) => Vector128.Create(v.GetElement(7));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Load8<P>(byte[] b, int o) where P : struct, IPixel =>
        P.Size == 1 ? Simd.Widen8(Simd.Load8(b, o)).AsUInt16() : Simd.Load16(b, o).AsUInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Row<P>(byte[] b, int o, Vector128<ushort> v) where P : struct, IPixel
    {
        if (P.Size == 1) BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o, 8), Simd.PackUs(v.AsInt16(), v.AsInt16()).AsUInt64().ToScalar());
        else v.AsByte().CopyTo(b.AsSpan(o, 16));
    }

    /// <summary>The filtered left column, from the bottom up.</summary>
    private static Vector128<ushort> FilterLeft<P>(byte[] b, int o, int stride, bool topLeft) where P : struct, IPixel
    {
        ushort first = (ushort)P.Get(b, o), last = (ushort)P.Get(b, o + 7 * stride);
        var v = Vector128.Create(last, (ushort)P.Get(b, o + 6 * stride), (ushort)P.Get(b, o + 5 * stride), (ushort)P.Get(b, o + 4 * stride),
            (ushort)P.Get(b, o + 3 * stride), (ushort)P.Get(b, o + 2 * stride), (ushort)P.Get(b, o + stride), first);
        return F3(Ext(Vector128.Create(last), v, 14), v, Ext(v, topLeft ? Vector128.Create((ushort)P.Get(b, o - stride)) : Vector128.Create(first), 2));
    }

    /// <summary>The filtered row above.</summary>
    private static Vector128<ushort> FilterTop<P>(byte[] b, int o, bool topLeft, bool topRight) where P : struct, IPixel
    {
        var v = Load8<P>(b, o);
        return F3(Ext(Vector128.Create((ushort)P.Get(b, topLeft ? o - P.Size : o)), v, 14), v, Ext(v, topRight ? Vector128.Create((ushort)P.Get(b, o + 8 * P.Size)) : Last(v), 2));
    }

    /// <summary>The filtered row above and to the right.</summary>
    private static Vector128<ushort> FilterTopRight<P>(byte[] b, int o, bool topRight) where P : struct, IPixel
    {
        var before = Vector128.Create((ushort)P.Get(b, o + 7 * P.Size));
        if (!topRight) return before;
        var v = Load8<P>(b, o + 8 * P.Size);
        return F3(Ext(before, v, 14), v, Ext(v, Last(v), 2));
    }

    /// <summary>pred8x8l[mode].</summary>
    public static void Pred8x8L<P>(byte[] b, int o, int stride, int mode, bool topLeft, bool topRight) where P : struct, IPixel
    {
        int s = P.Size, above = o - stride;
        Vector128<ushort> top = default, left = default;
        if (((1 << mode) & (1 << Vert | 1 << Dc | 1 << DownLeft | 1 << DownRight | 1 << VertRight | 1 << HorDown | 1 << VertLeft | 1 << TopDc)) != 0)
            top = FilterTop<P>(b, above, topLeft, topRight);
        if (((1 << mode) & (1 << Hor | 1 << Dc | 1 << DownRight | 1 << VertRight | 1 << HorDown | 1 << HorUp | 1 << LeftDc)) != 0)
            left = FilterLeft<P>(b, o - s, stride, topLeft);
        switch (mode)
        {
            case Dc128:
                FillRows<P>(b, o, stride, 8, 8, 1 << (P.Depth - 1));
                return;
            case LeftDc:
            case TopDc:
            case Dc:
                // the unused one is zero; the sum of 16 samples may need more than 16 bits
                var sum = Vector128.WidenLower(left) + Vector128.WidenUpper(left) + Vector128.WidenLower(top) + Vector128.WidenUpper(top);
                FillRows<P>(b, o, stride, 8, 8, mode == Dc ? (int)(Vector128.Sum(sum) + 8) >> 4 : (int)(Vector128.Sum(sum) + 4) >> 3);
                return;
            case Hor:
                for (int y = 0; y < 8; y++) Row<P>(b, o + y * stride, Vector128.Create(left.GetElement(7 - y)));
                return;
            case Vert:
                for (int y = 0; y < 8; y++) Row<P>(b, o + y * stride, top);
                return;
            case DownLeft:
            case VertLeft:
            {
                Vector128<ushort> right = FilterTopRight<P>(b, above, topRight), end = Last(right), top1 = Ext(top, right, 2), right1 = Ext(right, end, 2);
                Vector128<ushort> d0 = F3(top, top1, Ext(top, right, 4)), d1 = F3(right, right1, Ext(right, end, 4));
                if (mode == VertLeft)
                {
                    Vector128<ushort> a0 = F2(top, top1), a1 = F2(right, right1);
                    Row<P>(b, o, a0);
                    Row<P>(b, o + 1 * stride, d0);
                    Row<P>(b, o + 2 * stride, Ext(a0, a1, 2));
                    Row<P>(b, o + 3 * stride, Ext(d0, d1, 2));
                    Row<P>(b, o + 4 * stride, Ext(a0, a1, 4));
                    Row<P>(b, o + 5 * stride, Ext(d0, d1, 4));
                    Row<P>(b, o + 6 * stride, Ext(a0, a1, 6));
                    Row<P>(b, o + 7 * stride, Ext(d0, d1, 6));
                    return;
                }
                Row<P>(b, o, d0);
                Row<P>(b, o + 1 * stride, Ext(d0, d1, 2));
                Row<P>(b, o + 2 * stride, Ext(d0, d1, 4));
                Row<P>(b, o + 3 * stride, Ext(d0, d1, 6));
                Row<P>(b, o + 4 * stride, Ext(d0, d1, 8));
                Row<P>(b, o + 5 * stride, Ext(d0, d1, 10));
                Row<P>(b, o + 6 * stride, Ext(d0, d1, 12));
                Row<P>(b, o + 7 * stride, Ext(d0, d1, 14));
                return;
            }
            case HorUp:
            {
                Vector128<ushort> down = Vector128.Shuffle(left, Vector128.Create((ushort)7, 6, 5, 4, 3, 2, 1, 0)), last = Last(down), next = Ext(down, last, 2);
                Vector128<short> mean = F2(down, next).AsInt16(), smooth = F3(down, next, Ext(down, last, 4)).AsInt16();
                Vector128<ushort> d0 = Simd.ZipLow(mean, smooth).AsUInt16(), d1 = Simd.ZipHigh(mean, smooth).AsUInt16();
                Row<P>(b, o, d0);
                Row<P>(b, o + 1 * stride, Ext(d0, d1, 4));
                Row<P>(b, o + 2 * stride, Ext(d0, d1, 8));
                Row<P>(b, o + 3 * stride, Ext(d0, d1, 12));
                Row<P>(b, o + 4 * stride, d1);
                Row<P>(b, o + 5 * stride, Ext(d1, last, 4));
                Row<P>(b, o + 6 * stride, Ext(d1, last, 8));
                Row<P>(b, o + 7 * stride, Ext(d1, last, 12));
                return;
            }
        }
        // the modes that need the corner: lo and hi are the line filtered again, centred on the left column and on the corner and the row above
        var corner = Ext(Vector128.Create((ushort)F3(P.Get(b, o - s), P.Get(b, above - s), P.Get(b, above))), top, 14);
        Vector128<ushort> left1 = Ext(left, corner, 2);
        Vector128<ushort> lo = F3(Ext(left, left, 14), left, left1), hi = F3(Ext(left, corner, 14), corner, top);
        switch (mode)
        {
            case DownRight:
                Row<P>(b, o, hi);
                Row<P>(b, o + 1 * stride, Ext(lo, hi, 14));
                Row<P>(b, o + 2 * stride, Ext(lo, hi, 12));
                Row<P>(b, o + 3 * stride, Ext(lo, hi, 10));
                Row<P>(b, o + 4 * stride, Ext(lo, hi, 8));
                Row<P>(b, o + 5 * stride, Ext(lo, hi, 6));
                Row<P>(b, o + 6 * stride, Ext(lo, hi, 4));
                Row<P>(b, o + 7 * stride, Ext(lo, hi, 2));
                return;
            case VertRight:
            {
                // every other row begins with every other sample of the left column
                Vector128<ushort> mean = F2(corner, top), odd = Vector128.Shuffle(lo, Vector128.Create((ushort)0, 0, 0, 0, 0, 2, 4, 6)), even = Vector128.Shuffle(lo, Vector128.Create((ushort)0, 0, 0, 0, 0, 3, 5, 7));
                Row<P>(b, o, mean);
                Row<P>(b, o + 1 * stride, hi);
                Row<P>(b, o + 2 * stride, Ext(even, mean, 14));
                Row<P>(b, o + 3 * stride, Ext(odd, hi, 14));
                Row<P>(b, o + 4 * stride, Ext(even, mean, 12));
                Row<P>(b, o + 5 * stride, Ext(odd, hi, 12));
                Row<P>(b, o + 6 * stride, Ext(even, mean, 10));
                Row<P>(b, o + 7 * stride, Ext(odd, hi, 10));
                return;
            }
            case HorDown:
            {
                Vector128<short> mean = F2(left, left1).AsInt16(), smooth = Ext(lo, hi, 2).AsInt16();
                Vector128<ushort> d0 = Simd.ZipLow(mean, smooth).AsUInt16(), d1 = Simd.ZipHigh(mean, smooth).AsUInt16(), d2 = Ext(hi, hi, 2);
                Row<P>(b, o, Ext(d1, d2, 12));
                Row<P>(b, o + 1 * stride, Ext(d1, d2, 8));
                Row<P>(b, o + 2 * stride, Ext(d1, d2, 4));
                Row<P>(b, o + 3 * stride, d1);
                Row<P>(b, o + 4 * stride, Ext(d0, d1, 12));
                Row<P>(b, o + 5 * stride, Ext(d0, d1, 8));
                Row<P>(b, o + 6 * stride, Ext(d0, d1, 4));
                Row<P>(b, o + 7 * stride, d0);
                return;
            }
        }
    }
}
