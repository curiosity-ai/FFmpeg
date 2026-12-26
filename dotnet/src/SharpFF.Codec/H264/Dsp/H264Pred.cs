// Port of libavcodec/h264pred_template.c and h264pred.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.H264;

/// <summary>Intra prediction. Offsets and strides are in bytes.</summary>
internal static partial class H264Pred
{
    public const int Vert = 0, Hor = 1, Dc = 2, DownLeft = 3, DownRight = 4, VertRight = 5, HorDown = 6, VertLeft = 7, HorUp = 8;
    public const int LeftDc = 9, TopDc = 10, Dc128 = 11;
    public const int Dc8 = 0, Hor8 = 1, Vert8 = 2, Plane8 = 3, LeftDc8 = 4, TopDc8 = 5, Dc1288 = 6, MadL0T = 7, Mad0LT = 8, MadL00 = 9, Mad0L0 = 10;

    /// <summary>pred4x4[mode]. <paramref name="tr"/> is the offset of the top right samples or -1 to replicate the last top sample.</summary>
    public static void Pred4x4<P>(byte[] b, int o, int stride, int mode, int tr) where P : struct, IPixel
    {
        if (P.Size == 1)
        {
            Pred4x4Px8(b, o, stride, mode, tr);
            return;
        }
        Pred4x4Px16(b, o, stride, mode, tr, P.Depth);
    }

    /// <summary>The samples of <paramref name="a"/> from the second on, followed by the first of <paramref name="b"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Next(Vector128<ushort> a, Vector128<ushort> b)
    {
        if (Ssse3.IsSupported) return Ssse3.AlignRight(b, a, 2);
        ulong lo = a.AsUInt64().ToScalar(), hi = a.AsUInt64().GetElement(1);
        return Vector128.Create(lo >> 16 | hi << 48, hi >> 16 | (ulong)b.ToScalar() << 48).AsUInt16();
    }

    /// <summary>The averages (a + b + 1) >> 1 of neighbouring samples, and (a + 2b + c + 2) >> 2 of three samples in a row; <paramref name="more"/> follows <paramref name="v"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Filter4x4(Vector128<ushort> v, Vector128<ushort> more, out Vector128<ulong> two, out Vector128<ulong> three)
    {
        var b = Next(v, more);
        var c = Next(b, Vector128.ShiftRightLogical(more.AsUInt64(), 16).AsUInt16());
        two = ((v + b + Vector128<ushort>.One) >>> 1).AsUInt64();
        three = ((v + b + b + c + Vector128.Create((ushort)2)) >>> 2).AsUInt64();
    }

    /// <summary>Four rows of 16 bit samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Rows4x4(byte[] b, int o, int stride, ulong r0, ulong r1, ulong r2, ulong r3)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o, 8), r0);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o + stride, 8), r1);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o + 2 * stride, 8), r2);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o + 3 * stride, 8), r3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Get16(byte[] b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o, 2));

    /// <summary>As <see cref="Filter4x4(Vector128{byte}, out Vector128{byte}, out Vector128{byte})"/>, from the bottom left over the top left (index 4) to the top right corner.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FilterCorner4(byte[] b, int o, int stride, out Vector128<ulong> two, out Vector128<ulong> three)
    {
        ulong left = Get16(b, o + 3 * stride - 2) | Get16(b, o + 2 * stride - 2) << 16 | (ulong)(Get16(b, o + stride - 2) | Get16(b, o - 2) << 16) << 32;
        var top = b.AsSpan(o - stride - 2, 10);
        var v = Vector128.Create(left, BinaryPrimitives.ReadUInt64LittleEndian(top)).AsUInt16();
        Filter4x4(v, Vector128.CreateScalar(BinaryPrimitives.ReadUInt16LittleEndian(top.Slice(8))), out two, out three);
    }

    /// <summary>The same for the top samples; the last one is repeated at the end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FilterTop8(byte[] b, int o, int stride, int tr, out Vector128<ulong> two, out Vector128<ulong> three)
    {
        ulong t = BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o - stride, 8));
        ulong r = tr >= 0 ? BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(tr, 8)) : (t >> 48) * 0x0001000100010001;
        Filter4x4(Vector128.Create(t, r).AsUInt16(), Vector128.Create((ushort)(r >> 48)), out two, out three);
    }

    /// <summary>Four samples from the one at <paramref name="i"/> (1 to 3) on.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong From(ulong lo, ulong hi, int i) => lo >> (16 * i) | hi << (64 - 16 * i);

    private static void Pred4x4Px16(byte[] b, int o, int stride, int mode, int tr, int depth)
    {
        Vector128<ulong> two, three;
        switch (mode)
        {
            case Vert:
            {
                ulong t = BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o - stride, 8));
                Rows4x4(b, o, stride, t, t, t, t);
                return;
            }
            case Hor:
                Rows4x4(b, o, stride, Get16(b, o - 2) * 0x0001000100010001UL, Get16(b, o + stride - 2) * 0x0001000100010001UL,
                    Get16(b, o + 2 * stride - 2) * 0x0001000100010001UL, Get16(b, o + 3 * stride - 2) * 0x0001000100010001UL);
                return;
            case DownLeft:
            {
                FilterTop8(b, o, stride, tr, out _, out three);
                ulong lo = three.ToScalar(), hi = three.GetElement(1);
                Rows4x4(b, o, stride, lo, From(lo, hi, 1), From(lo, hi, 2), From(lo, hi, 3));
                return;
            }
            case DownRight:
            {
                FilterCorner4(b, o, stride, out _, out three);
                ulong lo = three.ToScalar(), hi = three.GetElement(1);
                Rows4x4(b, o, stride, From(lo, hi, 3), From(lo, hi, 2), From(lo, hi, 1), lo);
                return;
            }
            case VertRight:
            {
                FilterCorner4(b, o, stride, out two, out three);
                ulong lo = three.ToScalar(), r0 = two.GetElement(1), r1 = From(lo, three.GetElement(1), 3);
                Rows4x4(b, o, stride, r0, r1, r0 << 16 | (ushort)(lo >> 32), r1 << 16 | (ushort)(lo >> 16));
                return;
            }
            case HorDown:
            {
                FilterCorner4(b, o, stride, out two, out three);
                var z = Simd.ZipLow(two.AsInt16(), three.AsInt16()).AsUInt64();
                ulong lo = z.ToScalar(), hi = z.GetElement(1);
                Rows4x4(b, o, stride, hi >> 32 | three.GetElement(1) << 32, hi, From(lo, hi, 2), lo);
                return;
            }
            case VertLeft:
            {
                FilterTop8(b, o, stride, tr, out two, out three);
                ulong y = two.ToScalar(), x = three.ToScalar();
                Rows4x4(b, o, stride, y, x, From(y, two.GetElement(1), 1), From(x, three.GetElement(1), 1));
                return;
            }
            case HorUp:
            {
                ulong l3 = Get16(b, o + 3 * stride - 2), last = l3 * 0x0001000100010001;
                ulong l = Get16(b, o - 2) | Get16(b, o + stride - 2) << 16 | (Get16(b, o + 2 * stride - 2) | l3 << 16) << 32;
                Filter4x4(Vector128.Create(l, last).AsUInt16(), Vector128.Create((ushort)l3), out two, out three);
                var z = Simd.ZipLow(two.AsInt16(), three.AsInt16()).AsUInt64();
                ulong lo = z.ToScalar(), hi = z.GetElement(1);
                Rows4x4(b, o, stride, lo, From(lo, hi, 2), hi, last);
                return;
            }
        }
        uint sum = 0;
        int shift = 1;
        if (mode is Dc or TopDc)
        {
            sum = Get16(b, o - stride) + Get16(b, o - stride + 2) + Get16(b, o - stride + 4) + Get16(b, o - stride + 6);
            shift++;
        }
        if (mode is Dc or LeftDc)
        {
            sum += Get16(b, o - 2) + Get16(b, o + stride - 2) + Get16(b, o + 2 * stride - 2) + Get16(b, o + 3 * stride - 2);
            shift++;
        }
        ulong dc = (mode == Dc128 ? 1UL << (depth - 1) : (sum + (1u << (shift - 1))) >> shift) * 0x0001000100010001;
        Rows4x4(b, o, stride, dc, dc, dc, dc);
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
