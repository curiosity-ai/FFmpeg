// Port of the weighted prediction functions of libavcodec/h264dsp_template.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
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
            BiWeight8(dst, d, ds, src, s, ss, w, h, denom + 1, wd, ws, offset);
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
