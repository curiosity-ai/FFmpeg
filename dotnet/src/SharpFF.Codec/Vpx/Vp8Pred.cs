// Port of the VP7/VP8 parts of libavcodec/h264pred.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Vpx;

/// <summary>
/// Intra prediction. Neighbours outside of the picture have fixed values (VP8: 127 above, 129 to the left, VP7: 128), which makes the
/// mode replacements of C unnecessary except for DC prediction of whole blocks.
/// </summary>
internal static class Vp8Pred
{
    public const int Vert = 0, Hor = 1, Dc = 2, DownLeft = 3, DownRight = 4, VertRight = 5, HorDown = 6, VertLeft = 7, HorUp = 8, Tm = 9;
    public const int Dc8 = 0, Hor8 = 1, Vert8 = 2, Tm8 = 3;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put4(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(b, o, 4), v);

    /// <summary>(a + b + 1) >> 1 for every pair of neighbours: result[i] = avg(e[i], e[i + 1]).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Avg2(Vector128<byte> e, Vector128<byte> next) => Simd.Average(e, next);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Shr(Vector128<byte> v, [System.Diagnostics.CodeAnalysis.ConstantExpected] byte n) =>
        Sse2.IsSupported ? Sse2.ShiftRightLogical128BitLane(v, n)
            : Vector128.Shuffle(v, Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15) + Vector128.Create(n));

    /// <summary>pred4x4[mode].</summary>
    /// <param name="top">Four samples above.</param>
    /// <param name="tr">Four samples above right.</param>
    /// <param name="left">Four samples to the left, the uppermost in the low byte.</param>
    /// <param name="lt">Sample above left.</param>
    public static void Pred4x4(byte[] b, int o, int stride, int mode, uint top, uint tr, uint left, uint lt)
    {
        int o1 = o + stride, o2 = o1 + stride, o3 = o2 + stride;
        if (mode == Dc)
        {
            uint s = (top & 0xFF00FF) + (top >> 8 & 0xFF00FF) + (left & 0xFF00FF) + (left >> 8 & 0xFF00FF);
            uint v = (((s & 0xFFFF) + (s >> 16) + 4) >> 3) * 0x01010101;
            Put4(b, o, v);
            Put4(b, o1, v);
            Put4(b, o2, v);
            Put4(b, o3, v);
            return;
        }
        if (mode == Tm)
        {
            var t = Vector128.WidenLower(Vector128.CreateScalar(top).AsByte()).AsInt16() - Vector128.Create((short)lt);
            TmRow(b, o, t, left);
            TmRow(b, o1, t, left >> 8);
            TmRow(b, o2, t, left >> 16);
            TmRow(b, o3, t, left >> 24);
            return;
        }
        // edge running from the lower left corner to the top right: l3 l2 l1 l0 lt t0..t7 t7
        ulong lo = BinaryPrimitives.ReverseEndianness(left) | (ulong)lt << 32 | (ulong)top << 40;
        ulong hi = top >> 24 | (ulong)tr << 8 | (ulong)(tr >> 24) << 40;
        var e = Vector128.Create(lo, hi).AsByte();
        Vector128<byte> n1 = Shr(e, 1), n2 = Shr(e, 2);
        // f3[i] = (e[i] + 2 * e[i + 1] + e[i + 2] + 2) >> 2
        var f3 = Simd.Average(Simd.Average(e, n2) - ((e ^ n2) & Vector128<byte>.One), n1);
        ulong f = f3.AsUInt64().ToScalar();
        switch (mode)
        {
            case Vert:
            {
                uint v = Shr(f3, 4).AsUInt32().ToScalar();
                Put4(b, o, v);
                Put4(b, o1, v);
                Put4(b, o2, v);
                Put4(b, o3, v);
                break;
            }
            case Hor:
            {
                // f[3] is around l0, ..., f[0] around l2 with l3 below it
                uint l3 = left >> 24, l2 = left >> 16 & 255;
                Put4(b, o, (uint)(f >> 16 & 255) * 0x01010101 );
                Put4(b, o1, (uint)(f >> 8 & 255) * 0x01010101);
                Put4(b, o2, (uint)(f & 255) * 0x01010101);
                Put4(b, o3, ((l2 + 3 * l3 + 2) >> 2) * 0x01010101);
                break;
            }
            case DownRight:
                Put4(b, o, (uint)(f >> 24));
                Put4(b, o1, (uint)(f >> 16));
                Put4(b, o2, (uint)(f >> 8));
                Put4(b, o3, (uint)f);
                break;
            case DownLeft:
            {
                ulong g = Shr(f3, 5).AsUInt64().ToScalar();
                Put4(b, o, (uint)g);
                Put4(b, o1, (uint)(g >> 8));
                Put4(b, o2, (uint)(g >> 16));
                Put4(b, o3, (uint)(g >> 24));
                break;
            }
            case VertRight:
            {
                uint r0 = Shr(Avg2(e, n1), 4).AsUInt32().ToScalar(), r1 = (uint)(f >> 24);
                Put4(b, o, r0);
                Put4(b, o1, r1);
                Put4(b, o2, r0 << 8 | (uint)(f >> 16 & 255));
                Put4(b, o3, r1 << 8 | (uint)(f >> 8 & 255));
                break;
            }
            case HorDown:
            {
                // interleave the averages of two and of three: a2(l3,l2) a3(l3,l2,l1) a2(l2,l1) ...
                var z = Simd.ZipLow(Avg2(e, n1), f3).AsUInt64().ToScalar();
                Put4(b, o3, (uint)z);
                Put4(b, o2, (uint)(z >> 16));
                Put4(b, o1, (uint)(z >> 32));
                Put4(b, o, (uint)(z >> 48) | (uint)(f >> 32 & 0xFFFF) << 16);
                break;
            }
            case VertLeft:
            {
                ulong a = Shr(Avg2(e, n1), 5).AsUInt64().ToScalar(), g = Shr(f3, 5).AsUInt64().ToScalar();
                Put4(b, o, (uint)a);
                Put4(b, o1, (uint)g);
                Put4(b, o2, (uint)(a >> 8) & 0xFFFFFF | (uint)(g >> 32) << 24);
                Put4(b, o3, (uint)(g >> 8) & 0xFFFFFF | (uint)(g >> 40) << 24);
                break;
            }
            default: // HorUp
            {
                uint l0 = left & 255, l1 = left >> 8 & 255, l2 = left >> 16 & 255, l3 = left >> 24;
                ulong v = (l0 + l1 + 1) >> 1 | (ulong)((l0 + 2 * l1 + l2 + 2) >> 2) << 8 | (ulong)((l1 + l2 + 1) >> 1) << 16 | (ulong)((l1 + 2 * l2 + l3 + 2) >> 2) << 24
                    | (ulong)((l2 + l3 + 1) >> 1) << 32 | (ulong)((l2 + 3 * l3 + 2) >> 2) << 40 | (ulong)l3 << 48 | (ulong)l3 << 56;
                Put4(b, o, (uint)v);
                Put4(b, o1, (uint)(v >> 16));
                Put4(b, o2, (uint)(v >> 32));
                Put4(b, o3, l3 * 0x01010101);
                break;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TmRow(byte[] b, int o, Vector128<short> t, uint left)
    {
        var r = t + Vector128.Create((short)(left & 255));
        Simd.Store4(b, o, Simd.PackUs(r, r));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint SumBytes(Vector128<byte> v)
    {
        if (!Sse2.IsSupported) return Vector128.Sum(Vector128.WidenLower(v) + Vector128.WidenUpper(v));
        var s = Sse2.SumAbsoluteDifferences(v, Vector128<byte>.Zero);
        return (uint)s.ToScalar() + s.GetElement(4);
    }

    /// <summary>Fills a square block of 8 or 16 samples.</summary>
    private static void FillBlock(byte[] b, int o, int stride, int size, byte v)
    {
        var x = Vector128.Create(v);
        if (size == 16)
            for (int y = 0; y < 16; y++, o += stride) Simd.Store16(b, o, x);
        else
            for (int y = 0; y < 8; y++, o += stride) Simd.Store8(b, o, x);
    }

    /// <summary>pred16x16[mode] (size 16) or pred8x8[mode] (size 8).</summary>
    public static void PredBlock(byte[] b, int o, int stride, int size, int mode, bool haveLeft, bool haveTop, bool vp7)
    {
        byte topEdge = vp7 ? (byte)128 : (byte)127, leftEdge = vp7 ? (byte)128 : (byte)129;
        switch (mode)
        {
            case Dc8:
            {
                int sum = 0, shift = size == 16 ? 3 : 2;
                if (haveTop)
                {
                    sum = (int)SumBytes(size == 16 ? Simd.Load16(b, o - stride) : Simd.Load8(b, o - stride));
                    shift++;
                }
                if (haveLeft)
                {
                    for (int y = 0, p = o - 1; y < size; y++, p += stride) sum += b[p];
                    shift++;
                }
                FillBlock(b, o, stride, size, (byte)(haveTop | haveLeft ? (sum + (1 << shift >> 1)) >> shift : 128));
                break;
            }
            case Hor8:
                if (!haveLeft) FillBlock(b, o, stride, size, leftEdge);
                else if (size == 16)
                    for (int y = 0; y < 16; y++, o += stride) Simd.Store16(b, o, Vector128.Create(b[o - 1]));
                else
                    for (int y = 0; y < 8; y++, o += stride) BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o, 8), b[o - 1] * 0x0101010101010101UL);
                break;
            case Vert8:
                if (haveTop)
                {
                    var t = b.AsSpan(o - stride, size);
                    for (int y = 0; y < size; y++) t.CopyTo(b.AsSpan(o + y * stride, size));
                }
                else
                    FillBlock(b, o, stride, size, topEdge);
                break;
            default:
            {
                int lt = !haveTop ? topEdge : haveLeft ? b[o - stride - 1] : leftEdge;
                if (size == 16)
                {
                    var t = (haveTop ? Simd.Widen16(Simd.Load16(b, o - stride)) : Vector256.Create((short)topEdge)) - Vector256.Create((short)lt);
                    for (int y = 0; y < 16; y++, o += stride) Simd.Store16(b, o, Simd.PackUs(t + Vector256.Create((short)(haveLeft ? b[o - 1] : leftEdge))));
                }
                else
                {
                    var t = (haveTop ? Simd.Widen8(Simd.Load8(b, o - stride)) : Vector128.Create((short)topEdge)) - Vector128.Create((short)lt);
                    for (int y = 0; y < 8; y++, o += stride)
                    {
                        var r = t + Vector128.Create((short)(haveLeft ? b[o - 1] : leftEdge));
                        Simd.Store8(b, o, Simd.PackUs(r, r));
                    }
                }
                break;
            }
        }
    }
}
