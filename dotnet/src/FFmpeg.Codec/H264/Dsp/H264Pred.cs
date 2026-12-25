// Port of libavcodec/h264pred_template.c and h264pred.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.H264;

/// <summary>Intra prediction. Offsets and strides are in bytes.</summary>
internal static partial class H264Pred
{
    public const int Vert = 0, Hor = 1, Dc = 2, DownLeft = 3, DownRight = 4, VertRight = 5, HorDown = 6, VertLeft = 7, HorUp = 8;
    public const int LeftDc = 9, TopDc = 10, Dc128 = 11;
    public const int Dc8 = 0, Hor8 = 1, Vert8 = 2, Plane8 = 3, LeftDc8 = 4, TopDc8 = 5, Dc1288 = 6, MadL0T = 7, Mad0LT = 8, MadL00 = 9, Mad0L0 = 10;

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int F3(int a, int b, int c) => (a + 2 * b + c + 2) >> 2;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int F2(int a, int b) => (a + b + 1) >> 1;

    /// <summary>pred4x4[mode]. <paramref name="tr"/> is the offset of the top right samples or -1 to replicate the last top sample.</summary>
    public static void Pred4x4<P>(byte[] b, int o, int stride, int mode, int tr) where P : struct, IPixel
    {
        if (P.Size == 1)
        {
            Pred4x4Px8(b, o, stride, mode, tr);
            return;
        }
        int s = P.Size, top = o - stride, o1 = o + stride, o2 = o1 + stride, o3 = o2 + stride;
        if (mode == Vert)
        {
            var v = b.AsSpan(top, 4 * s);
            v.CopyTo(b.AsSpan(o));
            v.CopyTo(b.AsSpan(o1));
            v.CopyTo(b.AsSpan(o2));
            v.CopyTo(b.AsSpan(o3));
            return;
        }
        int t0 = 0, t1 = 0, t2 = 0, t3 = 0, l0 = 0, l1 = 0, l2 = 0, l3 = 0;
        if (((1 << mode) & (1 << Dc | 1 << DownLeft | 1 << DownRight | 1 << VertRight | 1 << HorDown | 1 << VertLeft | 1 << TopDc)) != 0)
        {
            t0 = P.Get(b, top);
            t1 = P.Get(b, top + s);
            t2 = P.Get(b, top + 2 * s);
            t3 = P.Get(b, top + 3 * s);
        }
        if (((1 << mode) & (1 << DownLeft | 1 << VertLeft | 1 << TopDc | 1 << Dc128)) == 0)
        {
            l0 = P.Get(b, o - s);
            l1 = P.Get(b, o1 - s);
            l2 = P.Get(b, o2 - s);
            l3 = P.Get(b, o3 - s);
        }
        switch (mode)
        {
            case Hor:
                P.Put4(b, o, l0, l0, l0, l0);
                P.Put4(b, o1, l1, l1, l1, l1);
                P.Put4(b, o2, l2, l2, l2, l2);
                P.Put4(b, o3, l3, l3, l3, l3);
                break;
            case Dc: Fill4<P>(b, o, stride, (t0 + t1 + t2 + t3 + l0 + l1 + l2 + l3 + 4) >> 3); break;
            case LeftDc: Fill4<P>(b, o, stride, (l0 + l1 + l2 + l3 + 2) >> 2); break;
            case TopDc: Fill4<P>(b, o, stride, (t0 + t1 + t2 + t3 + 2) >> 2); break;
            case Dc128: Fill4<P>(b, o, stride, 1 << (P.Depth - 1)); break;
            case DownRight:
            {
                int lt = P.Get(b, top - s);
                int a = F3(l3, l2, l1), c = F3(l2, l1, l0), d = F3(l1, l0, lt), e = F3(l0, lt, t0), f = F3(lt, t0, t1), g = F3(t0, t1, t2), h = F3(t1, t2, t3);
                P.Put4(b, o, e, f, g, h);
                P.Put4(b, o1, d, e, f, g);
                P.Put4(b, o2, c, d, e, f);
                P.Put4(b, o3, a, c, d, e);
                break;
            }
            case VertRight:
            {
                int lt = P.Get(b, top - s);
                int a = F2(lt, t0), c = F2(t0, t1), d = F2(t1, t2), e = F3(l0, lt, t0), f = F3(lt, t0, t1), g = F3(t0, t1, t2);
                P.Put4(b, o, a, c, d, F2(t2, t3));
                P.Put4(b, o1, e, f, g, F3(t1, t2, t3));
                P.Put4(b, o2, F3(lt, l0, l1), a, c, d);
                P.Put4(b, o3, F3(l0, l1, l2), e, f, g);
                break;
            }
            case HorDown:
            {
                int lt = P.Get(b, top - s);
                int a = F2(lt, l0), c = F3(l0, lt, t0), d = F2(l0, l1), e = F3(lt, l0, l1), f = F2(l1, l2), g = F3(l0, l1, l2);
                P.Put4(b, o, a, c, F3(lt, t0, t1), F3(t0, t1, t2));
                P.Put4(b, o1, d, e, a, c);
                P.Put4(b, o2, f, g, d, e);
                P.Put4(b, o3, F2(l2, l3), F3(l1, l2, l3), f, g);
                break;
            }
            case HorUp:
            {
                int a = F2(l1, l2), c = F3(l1, l2, l3), d = F2(l2, l3), e = F3(l2, l3, l3);
                P.Put4(b, o, F2(l0, l1), F3(l0, l1, l2), a, c);
                P.Put4(b, o1, a, c, d, e);
                P.Put4(b, o2, d, e, l3, l3);
                P.Put4(b, o3, l3, l3, l3, l3);
                break;
            }
            default:
            {
                int t4 = t3, t5 = t3, t6 = t3, t7 = t3;
                if (tr >= 0)
                {
                    t4 = P.Get(b, tr);
                    t5 = P.Get(b, tr + s);
                    t6 = P.Get(b, tr + 2 * s);
                    t7 = P.Get(b, tr + 3 * s);
                }
                if (mode == DownLeft)
                {
                    int a = F3(t1, t2, t3), c = F3(t2, t3, t4), d = F3(t3, t4, t5), e = F3(t4, t5, t6), f = F3(t5, t6, t7);
                    P.Put4(b, o, F3(t0, t1, t2), a, c, d);
                    P.Put4(b, o1, a, c, d, e);
                    P.Put4(b, o2, c, d, e, f);
                    P.Put4(b, o3, d, e, f, F3(t6, t7, t7));
                }
                else
                {
                    int a = F2(t1, t2), c = F2(t2, t3), d = F2(t3, t4), e = F3(t1, t2, t3), f = F3(t2, t3, t4), g = F3(t3, t4, t5);
                    P.Put4(b, o, F2(t0, t1), a, c, d);
                    P.Put4(b, o1, F3(t0, t1, t2), e, f, g);
                    P.Put4(b, o2, a, c, d, F2(t4, t5));
                    P.Put4(b, o3, e, f, g, F3(t4, t5, t6));
                }
                break;
            }
        }
    }

    /// <summary>Moves all bytes down by one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Down1(Vector128<byte> v)
    {
        if (Sse2.IsSupported) return Sse2.ShiftRightLogical128BitLane(v, 1);
        ulong lo = v.AsUInt64().ToScalar(), hi = v.AsUInt64().GetElement(1);
        return Vector128.Create(lo >> 8 | hi << 56, hi >> 8).AsByte();
    }

    /// <summary>The averages (a + b + 1) >> 1 of neighbouring samples, and (a + 2b + c + 2) >> 2 of three samples in a row.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Filter4x4(Vector128<byte> v, out Vector128<byte> two, out Vector128<byte> three)
    {
        var b = Down1(v);
        var c = Down1(b);
        two = Simd.Average(v, b);
        three = Simd.Average(Simd.Average(v, c) - ((v ^ c) & Vector128<byte>.One), b);
    }

    /// <summary>Four rows of 8 bit samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Rows4x4(byte[] b, int o, int stride, uint r0, uint r1, uint r2, uint r3)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o, 4), r0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o + stride, 4), r1);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o + 2 * stride, 4), r2);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o + 3 * stride, 4), r3);
    }

    /// <summary>The left samples, the topmost in the lowest byte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Left4(byte[] b, int o, int stride) =>
        b[o - 1] | (uint)b[o + stride - 1] << 8 | (uint)b[o + 2 * stride - 1] << 16 | (uint)b[o + 3 * stride - 1] << 24;

    /// <summary>The samples from the bottom left over the top left (index 4) to the top right corner.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Corner4(byte[] b, int o, int stride)
    {
        ulong left = BinaryPrimitives.ReverseEndianness(Left4(b, o, stride)), top = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o - stride, 4));
        return Vector128.Create(left | (ulong)b[o - stride - 1] << 32 | top << 40, top >> 24).AsByte();
    }

    /// <summary>The top samples; the last one is repeated at the end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Top8(byte[] b, int o, int stride, int tr)
    {
        ulong t = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o - stride, 4));
        t |= (tr >= 0 ? BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(tr, 4)) : (ulong)((uint)t >> 24) * 0x01010101) << 32;
        return Vector128.Create(t, t >> 56).AsByte();
    }

    private static void Pred4x4Px8(byte[] b, int o, int stride, int mode, int tr)
    {
        Vector128<byte> two, three;
        switch (mode)
        {
            case Vert:
            {
                uint t = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o - stride, 4));
                Rows4x4(b, o, stride, t, t, t, t);
                return;
            }
            case Hor:
                Rows4x4(b, o, stride, b[o - 1] * 0x01010101u, b[o + stride - 1] * 0x01010101u, b[o + 2 * stride - 1] * 0x01010101u, b[o + 3 * stride - 1] * 0x01010101u);
                return;
            case DownLeft:
            {
                Filter4x4(Top8(b, o, stride, tr), out _, out three);
                ulong x = three.AsUInt64().ToScalar();
                Rows4x4(b, o, stride, (uint)x, (uint)(x >> 8), (uint)(x >> 16), (uint)(x >> 24));
                return;
            }
            case DownRight:
            {
                Filter4x4(Corner4(b, o, stride), out _, out three);
                ulong x = three.AsUInt64().ToScalar();
                Rows4x4(b, o, stride, (uint)(x >> 24), (uint)(x >> 16), (uint)(x >> 8), (uint)x);
                return;
            }
            case VertRight:
            {
                Filter4x4(Corner4(b, o, stride), out two, out three);
                ulong x = three.AsUInt64().ToScalar();
                uint r0 = (uint)(two.AsUInt64().ToScalar() >> 32), r1 = (uint)(x >> 24);
                Rows4x4(b, o, stride, r0, r1, r0 << 8 | (byte)(x >> 16), r1 << 8 | (byte)(x >> 8));
                return;
            }
            case HorDown:
            {
                Filter4x4(Corner4(b, o, stride), out two, out three);
                ulong z = Simd.ZipLow(two, three).AsUInt64().ToScalar();
                Rows4x4(b, o, stride, (uint)(z >> 48) | (uint)(three.AsUInt64().ToScalar() >> 32) << 16, (uint)(z >> 32), (uint)(z >> 16), (uint)z);
                return;
            }
            case VertLeft:
            {
                Filter4x4(Top8(b, o, stride, tr), out two, out three);
                ulong y = two.AsUInt64().ToScalar(), x = three.AsUInt64().ToScalar();
                Rows4x4(b, o, stride, (uint)y, (uint)x, (uint)(y >> 8), (uint)(x >> 8));
                return;
            }
            case HorUp:
            {
                uint l = Left4(b, o, stride), last = (l >> 24) * 0x01010101;
                Filter4x4(Vector128.Create(l | (ulong)last << 32).AsByte(), out two, out three);
                ulong z = Simd.ZipLow(two, three).AsUInt64().ToScalar();
                Rows4x4(b, o, stride, (uint)z, (uint)(z >> 16), (uint)(z >> 32), last);
                return;
            }
        }
        int sum = 0, shift = 1;
        if (mode is Dc or TopDc)
        {
            sum = b[o - stride] + b[o - stride + 1] + b[o - stride + 2] + b[o - stride + 3];
            shift++;
        }
        if (mode is Dc or LeftDc)
        {
            sum += b[o - 1] + b[o + stride - 1] + b[o + 2 * stride - 1] + b[o + 3 * stride - 1];
            shift++;
        }
        uint dc = (mode == Dc128 ? 128u : (uint)(sum + (1 << (shift - 1))) >> shift) * 0x01010101;
        Rows4x4(b, o, stride, dc, dc, dc, dc);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fill4<P>(byte[] b, int o, int stride, int v) where P : struct, IPixel
    {
        for (int i = 0; i < 4; i++, o += stride) P.Put4(b, o, v, v, v, v);
    }

    /// <summary>Fills a block; <paramref name="w"/> is 4, 8 or 16.</summary>
    private static void FillRows<P>(byte[] b, int o, int stride, int w, int h, int v) where P : struct, IPixel
    {
        ulong v8 = P.Size == 1 ? (byte)v * 0x0101010101010101UL : (ushort)v * 0x0001000100010001UL;
        switch (w * P.Size)
        {
            case 4:
                for (; h > 0; h--, o += stride) BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o, 4), (uint)v8);
                return;
            case 8:
                for (; h > 0; h--, o += stride) BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o, 8), v8);
                return;
            case 16:
                for (; h > 0; h--, o += stride) Vector128.Create(v8).AsByte().CopyTo(b.AsSpan(o, 16));
                return;
            default:
                for (; h > 0; h--, o += stride) Vector256.Create(v8).AsByte().CopyTo(b.AsSpan(o, 32));
                return;
        }
    }

    private static int SumTop<P>(byte[] b, int o, int stride, int x, int n) where P : struct, IPixel
    {
        int s = 0;
        for (int i = 0; i < n; i++) s += P.Get(b, o - stride + (x + i) * P.Size);
        return s;
    }

    private static int SumLeft<P>(byte[] b, int o, int stride, int y, int n) where P : struct, IPixel
    {
        int s = 0;
        for (int i = 0; i < n; i++) s += P.Get(b, o - P.Size + (y + i) * stride);
        return s;
    }

    private static void CopyTop<P>(byte[] b, int o, int stride, int w, int h) where P : struct, IPixel
    {
        var t = b.AsSpan(o - stride, w * P.Size);
        for (int i = 0; i < h; i++) t.CopyTo(b.AsSpan(o + i * stride));
    }

    private static void CopyLeft<P>(byte[] b, int o, int stride, int w, int h) where P : struct, IPixel
    {
        for (int i = 0; i < h; i++, o += stride) FillRows<P>(b, o, stride, w, 1, P.Get(b, o - P.Size));
    }

    /// <summary>pred16x16[mode].</summary>
    public static void Pred16x16<P>(byte[] b, int o, int stride, int mode) where P : struct, IPixel
    {
        int v;
        switch (mode)
        {
            case Vert8: CopyTop<P>(b, o, stride, 16, 16); return;
            case Hor8: CopyLeft<P>(b, o, stride, 16, 16); return;
            case Plane8: Plane<P>(b, o, stride, 16, 16); return;
            case Dc8: v = (SumTop<P>(b, o, stride, 0, 16) + SumLeft<P>(b, o, stride, 0, 16) + 16) >> 5; break;
            case LeftDc8: v = (SumLeft<P>(b, o, stride, 0, 16) + 8) >> 4; break;
            case TopDc8: v = (SumTop<P>(b, o, stride, 0, 16) + 8) >> 4; break;
            default: v = 1 << (P.Depth - 1); break;
        }
        FillRows<P>(b, o, stride, 16, 16, v);
    }

    private static void Plane<P>(byte[] b, int o, int stride, int w, int h) where P : struct, IPixel
    {
        int s = P.Size, top = o - stride, H = 0, V = 0, hw = w >> 1, hh = h >> 1;
        for (int k = 1; k <= hw; k++) H += k * (P.Get(b, top + (hw - 1 + k) * s) - P.Get(b, top + (hw - 1 - k) * s));
        for (int k = 1; k <= hh; k++) V += k * (P.Get(b, o - s + (hh - 1 + k) * stride) - P.Get(b, o - s + (hh - 1 - k) * stride));
        H = w == 16 ? (5 * H + 32) >> 6 : (17 * H + 16) >> 5;
        V = h == 16 ? (5 * V + 32) >> 6 : (17 * V + 16) >> 5;
        int a = 16 * (P.Get(b, o - s + (h - 1) * stride) + P.Get(b, top + (w - 1) * s) + 1) - (hw - 1) * H - (hh - 1) * V;
        var ramp = Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7) * H;
        for (int y = 0; y < h; y++, a += V, o += stride)
            for (int x = 0; x < w; x += 8)
                P.Store8(b, o + x * s, (Vector256.Create(a + x * H) + ramp) >> 5);
    }

    /// <summary>pred8x8[mode] for chroma blocks of 8 by <paramref name="h"/> samples.</summary>
    public static void PredChroma<P>(byte[] b, int o, int stride, int h, int mode) where P : struct, IPixel
    {
        int s4 = 4 * P.Size;
        switch (mode)
        {
            case Dc8: ChromaDc<P>(b, o, stride, h); break;
            case Hor8: CopyLeft<P>(b, o, stride, 8, h); break;
            case Vert8: CopyTop<P>(b, o, stride, 8, h); break;
            case Plane8: Plane<P>(b, o, stride, 8, h); break;
            case LeftDc8: ChromaLeftDc<P>(b, o, stride, h); break;
            case TopDc8: ChromaTopDc<P>(b, o, stride, h); break;
            case MadL0T:
                ChromaTopDc<P>(b, o, stride, h);
                Pred4x4<P>(b, o, stride, Dc, -1);
                break;
            case Mad0LT:
                ChromaDc<P>(b, o, stride, h);
                Pred4x4<P>(b, o, stride, TopDc, -1);
                break;
            case MadL00:
                ChromaLeftDc<P>(b, o, stride, h);
                Pred4x4<P>(b, o + 4 * stride, stride, Dc128, -1);
                Pred4x4<P>(b, o + 4 * stride + s4, stride, Dc128, -1);
                break;
            case Mad0L0:
                ChromaLeftDc<P>(b, o, stride, h);
                Pred4x4<P>(b, o, stride, Dc128, -1);
                Pred4x4<P>(b, o + s4, stride, Dc128, -1);
                break;
            default: FillRows<P>(b, o, stride, 8, h, 1 << (P.Depth - 1)); break;
        }
    }

    private static void ChromaLeftDc<P>(byte[] b, int o, int stride, int h) where P : struct, IPixel
    {
        for (int y = 0; y < h; y += 4) FillRows<P>(b, o + y * stride, stride, 8, 4, (SumLeft<P>(b, o, stride, y, 4) + 2) >> 2);
    }

    private static void ChromaTopDc<P>(byte[] b, int o, int stride, int h) where P : struct, IPixel
    {
        int a = (SumTop<P>(b, o, stride, 0, 4) + 2) >> 2, c = (SumTop<P>(b, o, stride, 4, 4) + 2) >> 2;
        FillRows<P>(b, o, stride, 4, h, a);
        FillRows<P>(b, o + 4 * P.Size, stride, 4, h, c);
    }

    private static void ChromaDc<P>(byte[] b, int o, int stride, int h) where P : struct, IPixel
    {
        int t0 = SumTop<P>(b, o, stride, 0, 4), t1 = SumTop<P>(b, o, stride, 4, 4), s4 = 4 * P.Size;
        for (int y = 0; y < h; y += 4)
        {
            int l = SumLeft<P>(b, o, stride, y, 4), p = o + y * stride;
            FillRows<P>(b, p, stride, 4, 4, y == 0 ? (l + t0 + 4) >> 3 : (l + 2) >> 2);
            FillRows<P>(b, p + s4, stride, 4, 4, y == 0 ? (t1 + 2) >> 2 : (t1 + l + 4) >> 3);
        }
    }

    /// <summary>pred4x4_add and pred8x8l_add: lossless prediction where each residual accumulates along the direction.</summary>
    public static void AddLossless<P>(byte[] b, int o, int stride, int[] coef, int c, int n, bool vertical) where P : struct, IPixel
    {
        int s = P.Size;
        for (int i = 0; i < n; i++)
            Accumulate<P>(b, vertical ? o + i * s : o + i * stride, vertical ? stride : s, coef, vertical ? c + i : c + i * n, vertical ? n : 1, n,
                P.Get(b, vertical ? o + i * s - stride : o + i * stride - s));
        coef.AsSpan(c, n * n).Clear();
    }

    private static void Accumulate<P>(byte[] b, int o, int step, int[] coef, int c, int cstep, int n, int v) where P : struct, IPixel
    {
        for (int k = 0; k < n; k++)
        {
            v += coef[c + k * cstep];
            P.Set(b, o + k * step, v);
        }
    }

    /// <summary>pred8x8l_filter_add.</summary>
    public static void AddLosslessFiltered<P>(byte[] b, int o, int stride, int[] coef, int c, bool vertical, bool topLeft, bool topRight) where P : struct, IPixel
    {
        var e = vertical ? FilterTop<P>(b, o - stride, topLeft, topRight) : FilterLeft<P>(b, o - P.Size, stride, topLeft);
        for (int i = 0; i < 8; i++)
            Accumulate<P>(b, vertical ? o + i * P.Size : o + i * stride, vertical ? stride : P.Size, coef, vertical ? c + i : c + i * 8, vertical ? 8 : 1, 8,
                e.GetElement(vertical ? i : 7 - i));
        coef.AsSpan(c, 64).Clear();
    }
}
