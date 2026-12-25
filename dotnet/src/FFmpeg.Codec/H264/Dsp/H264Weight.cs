// Port of the weighted prediction functions of libavcodec/h264dsp_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.H264;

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

    private static void BiWeight16(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int w, int h, int shift, int wd, int ws, int offset)
    {
        Vector128<short> f = Vector128.Create((short)((wd & 255) | ws << 8)), off = Vector128.Create((short)offset);
        if (w == 16)
        {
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
            Vector128<byte> a, b;
            if (w == 8) (a, b) = (Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(d)).AsByte(), Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s)).AsByte());
            else (a, b) = (Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(d)).AsByte(), Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(s)).AsByte());
            var v = (Sum(Simd.ZipLow(a, b), f) + off) >> shift;
            var r = Simd.PackUs(v, v);
            if (w == 8) BinaryPrimitives.WriteUInt64LittleEndian(d, r.AsUInt64().ToScalar());
            else BinaryPrimitives.WriteUInt32LittleEndian(d, r.AsUInt32().ToScalar());
            if (--h == 0) return;
            d = d.Slice(ds);
            s = s.Slice(ss);
        }
    }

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
