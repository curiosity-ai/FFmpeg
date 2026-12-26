// Port of the weighted prediction functions of libavcodec/h264dsp_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.H264;

/// <summary>Explicit and implicit weighted prediction.</summary>
internal static class H264Weight
{
    public static void Weight<P>(byte[] b, int o, int stride, int w, int h, int denom, int weight, int offset) where P : struct, IPixel
    {
        offset <<= denom + (P.Depth - 8);
        if (denom != 0) offset += 1 << (denom - 1);
        if (w == 2)
        {
            int max = (1 << P.Depth) - 1;
            for (; h > 0; h--, o += stride)
            {
                P.Set(b, o, Math.Clamp((P.Get(b, o) * weight + offset) >> denom, 0, max));
                P.Set(b, o + P.Size, Math.Clamp((P.Get(b, o + P.Size) * weight + offset) >> denom, 0, max));
            }
            return;
        }
        if (P.Size == 1 && Fits(weight, 0, offset))
        {
            Weight8(b, o, stride, w, h, denom, weight, offset);
            return;
        }
        for (; h > 0; h--, o += stride)
        {
            if (w == 4)
            {
                P.Store4(b, o, (P.Load4(b, o) * weight + Vector128.Create(offset)) >> denom);
                continue;
            }
            for (int x = 0; x < w; x += 8) P.Store8(b, o + x * P.Size, (P.Load8(b, o + x * P.Size) * weight + Vector256.Create(offset)) >> denom);
        }
    }

    /// <summary>The weighted sum of two 8 bit samples stays within 16 bits.</summary>
    private static bool Fits(int w0, int w1, int offset) =>
        offset + 255 * (Math.Max(w0, 0) + Math.Max(w1, 0)) <= short.MaxValue && Math.Min(offset, 0) + 255 * (Math.Min(w0, 0) + Math.Min(w1, 0)) >= short.MinValue
        && offset <= short.MaxValue;

    private static void Weight8(byte[] b, int o, int stride, int w, int h, int shift, int weight, int offset)
    {
        if (w == 16)
        {
            Vector256<short> f = Vector256.Create((short)weight), off = Vector256.Create((short)offset);
            for (; h > 0; h--, o += stride) Simd.Store16(b, o, Simd.PackUs((Simd.Widen16(Simd.Load16(b, o)) * f + off) >> shift));
            return;
        }
        Vector128<short> f8 = Vector128.Create((short)weight), off8 = Vector128.Create((short)offset);
        for (; h > 0; h--, o += stride)
        {
            var v = (Simd.Widen8(w == 4 ? Simd.Load4(b, o) : Simd.Load8(b, o)) * f8 + off8) >> shift;
            v = Simd.PackUs(v, v).AsInt16();
            if (w == 4) Simd.Store4(b, o, v.AsByte());
            else Simd.Store8(b, o, v.AsByte());
        }
    }

    public static void BiWeight<P>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int denom, int wd, int ws, int offset) where P : struct, IPixel
    {
        offset <<= P.Depth - 8;
        offset = ((offset + 1) | 1) << denom;
        if (w == 2)
        {
            int max = (1 << P.Depth) - 1;
            for (; h > 0; h--, d += ds, s += ss)
                for (int x = 0; x < 2 * P.Size; x += P.Size)
                    P.Set(dst, d + x, Math.Clamp((P.Get(src, s + x) * ws + P.Get(dst, d + x) * wd + offset) >> (denom + 1), 0, max));
            return;
        }
        if (P.Size == 1)
        {
            if (wd == (sbyte)wd && ws == (sbyte)ws && Fits(wd, ws, offset)) BiWeight16(dst.AsSpan(d), ds, src.AsSpan(s), ss, w, h, denom + 1, wd, ws, offset);
            else BiWeight8(dst, d, ds, src, s, ss, w, h, denom + 1, wd, ws, offset);
            return;
        }
        for (; h > 0; h--, d += ds, s += ss)
        {
            if (w == 4)
            {
                P.Store4(dst, d, (P.Load4(src, s) * ws + P.Load4(dst, d) * wd + Vector128.Create(offset)) >> (denom + 1));
                continue;
            }
            for (int x = 0; x < w * P.Size; x += 8 * P.Size)
                P.Store8(dst, d + x, (P.Load8(src, s + x) * ws + P.Load8(dst, d + x) * wd + Vector256.Create(offset)) >> (denom + 1));
        }
    }

    /// <summary>The weighted sum of the samples of two rows; the weights fit into signed bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Sum(Vector128<byte> pairs, Vector128<short> weights)
    {
        if (Ssse3.IsSupported) return Ssse3.MultiplyAddAdjacent(pairs, weights.AsSByte());
        var v = pairs.AsUInt16();
        return (v & Vector128.Create((ushort)255)).AsInt16() * ((weights << 8) >> 8) + (v >>> 8).AsInt16() * (weights >> 8);
    }

    /// <summary>The height is even.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BiWeight16(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int w, int h, int shift, int wd, int ws, int offset)
    {
        Vector128<short> f = Vector128.Create((short)((wd & 255) | ws << 8)), off = Vector128.Create((short)offset);
        if (w == 16)
        {
            // two rows at once, the height is even
            if (Avx2.IsSupported)
            {
                Vector256<sbyte> f2 = Vector256.Create(f, f).AsSByte();
                var off2 = Vector256.Create((short)offset);
                var count = Vector128.CreateScalar((short)shift);
                while (true)
                {
                    var next = d.Slice(ds);
                    var a = Vector256.Create(Vector128.Create((ReadOnlySpan<byte>)d), Vector128.Create((ReadOnlySpan<byte>)next));
                    var b = Vector256.Create(Vector128.Create(s), Vector128.Create(s.Slice(ss)));
                    var lo = Avx2.ShiftRightArithmetic(Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), f2) + off2, count);
                    var hi = Avx2.ShiftRightArithmetic(Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), f2) + off2, count);
                    var r = Avx2.PackUnsignedSaturate(lo, hi);
                    r.GetLower().CopyTo(d);
                    r.GetUpper().CopyTo(next);
                    if ((h -= 2) == 0) return;
                    d = next.Slice(ds);
                    s = s.Slice(2 * ss);
                }
            }
            while (true)
            {
                Vector128<byte> a = Vector128.Create((ReadOnlySpan<byte>)d), b = Vector128.Create(s);
                Simd.PackUs((Sum(Simd.ZipLow(a, b), f) + off) >> shift, (Sum(Simd.ZipHigh(a, b), f) + off) >> shift).CopyTo(d);
                if (--h == 0) return;
                d = d.Slice(ds);
                s = s.Slice(ss);
            }
        }
        while (true)
        {
            var next = d.Slice(ds);
            Vector128<byte> a, b;
            if (w == 8) (a, b) = (Rows8(d, next), Rows8(s, s.Slice(ss)));
            else (a, b) = (Rows4(d, next), Rows4(s, s.Slice(ss)));
            var r = Simd.PackUs((Sum(Simd.ZipLow(a, b), f) + off) >> shift, (Sum(Simd.ZipHigh(a, b), f) + off) >> shift).AsUInt64();
            if (w == 8)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(d, r.ToScalar());
                BinaryPrimitives.WriteUInt64LittleEndian(next, r.GetElement(1));
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(d, (uint)r.ToScalar());
                BinaryPrimitives.WriteUInt32LittleEndian(next, (uint)r.GetElement(1));
            }
            if ((h -= 2) == 0) return;
            d = next.Slice(ds);
            s = s.Slice(2 * ss);
        }
    }

    /// <summary>
    /// Implicit weighting of a 4:2:0 block at least 8 samples wide in all planes: dst = (dst * wd + src * (64 - wd) + 32) >> 6. Both weights
    /// fit into signed bytes; the rows of the sources are <paramref name="ss"/> bytes apart.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Implicit420(Span<byte> y, int ys, Span<byte> cb, Span<byte> cr, int cs, ReadOnlySpan<byte> sy, ReadOnlySpan<byte> sb, ReadOnlySpan<byte> sr, int ss, int w, int h, int wd)
    {
        var f = Vector256.Create((short)((wd & 255) | (64 - wd) << 8));
        int n = h >> 1;
        if (w == 16)
        {
            while (true)
            {
                var y1 = y.Slice(ys);
                var r = Mix64(Vector256.Create(Vector128.Create((ReadOnlySpan<byte>)y), Vector128.Create((ReadOnlySpan<byte>)y1)),
                    Vector256.Create(Vector128.Create(sy), Vector128.Create(sy.Slice(ss))), f);
                r.GetLower().CopyTo(y);
                r.GetUpper().CopyTo(y1);
                if ((h -= 2) == 0) break;
                y = y1.Slice(ys);
                sy = sy.Slice(2 * ss);
            }
            while (true)
            {
                Span<byte> b1 = cb.Slice(cs), r1 = cr.Slice(cs);
                var r = Mix64(Vector256.Create(Rows8(cb, b1), Rows8(cr, r1)), Vector256.Create(Rows8(sb, sb.Slice(ss)), Rows8(sr, sr.Slice(ss))), f);
                StoreRows8(cb, b1, r.GetLower());
                StoreRows8(cr, r1, r.GetUpper());
                if ((n -= 2) == 0) return;
                cb = b1.Slice(cs);
                cr = r1.Slice(cs);
                sb = sb.Slice(2 * ss);
                sr = sr.Slice(2 * ss);
            }
        }
        while (true)
        {
            Span<byte> y1 = y.Slice(ys), y2 = y1.Slice(ys), y3 = y2.Slice(ys);
            var r = Mix64(Vector256.Create(Rows8(y, y1), Rows8(y2, y3)), Vector256.Create(Rows8(sy, sy.Slice(ss)), Rows8(sy.Slice(2 * ss), sy.Slice(3 * ss))), f);
            StoreRows8(y, y1, r.GetLower());
            StoreRows8(y2, y3, r.GetUpper());
            if ((h -= 4) == 0) break;
            y = y3.Slice(ys);
            sy = sy.Slice(4 * ss);
        }
        while (true)
        {
            Span<byte> b1 = cb.Slice(cs), r1 = cr.Slice(cs);
            var r = Mix64(Vector256.Create(Rows4(cb, b1), Rows4(cr, r1)), Vector256.Create(Rows4(sb, sb.Slice(ss)), Rows4(sr, sr.Slice(ss))), f).AsUInt32();
            BinaryPrimitives.WriteUInt32LittleEndian(cb, r.GetLower().ToScalar());
            BinaryPrimitives.WriteUInt32LittleEndian(b1, r.GetLower().GetElement(2));
            BinaryPrimitives.WriteUInt32LittleEndian(cr, r.GetUpper().ToScalar());
            BinaryPrimitives.WriteUInt32LittleEndian(r1, r.GetUpper().GetElement(2));
            if ((n -= 2) == 0) return;
            cb = b1.Slice(cs);
            cr = r1.Slice(cs);
            sb = sb.Slice(2 * ss);
            sr = sr.Slice(2 * ss);
        }
    }

    /// <summary>The sum of a and b, weighted with the bytes of <paramref name="f"/>, divided by 64.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<byte> Mix64(Vector256<byte> a, Vector256<byte> b, Vector256<short> f)
    {
        if (!Avx2.IsSupported) return Vector256.Create(Mix64(a.GetLower(), b.GetLower(), f.GetLower()), Mix64(a.GetUpper(), b.GetUpper(), f.GetUpper()));
        var round = Vector256.Create((short)32);
        return Avx2.PackUnsignedSaturate((Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), f.AsSByte()) + round) >> 6, (Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), f.AsSByte()) + round) >> 6);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Mix64(Vector128<byte> a, Vector128<byte> b, Vector128<short> f)
    {
        var round = Vector128.Create((short)32);
        return Simd.PackUs((Sum(Simd.ZipLow(a, b), f) + round) >> 6, (Sum(Simd.ZipHigh(a, b), f) + round) >> 6);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void StoreRows8(Span<byte> a, Span<byte> b, Vector128<byte> v)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(a, v.AsUInt64().ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(b, v.AsUInt64().GetElement(1));
    }

    /// <summary>Two rows of eight samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<byte> Rows8(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
        Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(a), BinaryPrimitives.ReadUInt64LittleEndian(b)).AsByte();

    /// <summary>Two rows of four samples, one in each half.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Rows4(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
        Vector128.Create((ulong)BinaryPrimitives.ReadUInt32LittleEndian(a), BinaryPrimitives.ReadUInt32LittleEndian(b)).AsByte();

    private static void BiWeight8(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int shift, int wd, int ws, int offset)
    {
        var weights = Vector128.Create((ushort)wd | ws << 16).AsInt16();
        var off = Vector128.Create(offset);
        for (; h > 0; h--, d += ds, s += ss)
            for (int x = 0; x < w; x += 8)
            {
                var a = Simd.Widen8(w == 4 ? Simd.Load4(dst, d) : Simd.Load8(dst, d + x));
                var b = Simd.Widen8(w == 4 ? Simd.Load4(src, s) : Simd.Load8(src, s + x));
                var lo = (Simd.MulAddPairs(Simd.ZipLow(a, b), weights) + off) >> shift;
                var hi = (Simd.MulAddPairs(Simd.ZipHigh(a, b), weights) + off) >> shift;
                var r = Simd.PackSs(lo, hi);
                var v = Simd.PackUs(r, r);
                if (w == 4) Simd.Store4(dst, d, v);
                else Simd.Store8(dst, d + x, v);
            }
    }
}
