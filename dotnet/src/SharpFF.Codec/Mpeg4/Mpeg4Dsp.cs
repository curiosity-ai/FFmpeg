// Port of libavcodec/mpeg4videodsp.c and libavcodec/h263dsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Codec.Mpeg4;

internal static class Mpeg4Dsp
{
    /// <summary>gmc1: translation with 1/16 sample accuracy, 8 pixels wide; reads 9 x (h + 1) samples.</summary>
    public static void Gmc1(Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int h, int x16, int y16, int rounder)
    {
        var a = Vector128.Create((ushort)((16 - x16) * (16 - y16)));
        var b = Vector128.Create((ushort)(x16 * (16 - y16)));
        var c = Vector128.Create((ushort)((16 - x16) * y16));
        var d = Vector128.Create((ushort)(x16 * y16));
        var r = Vector128.Create((ushort)rounder);
        var (p0, p1) = (W(src, 0), W(src, 1));
        for (int y = 0; y < h; y++)
        {
            var (q0, q1) = (W(src, (y + 1) * ss), W(src, (y + 1) * ss + 1));
            var v = (a * p0 + b * p1 + c * q0 + d * q1 + r) >> 8;
            BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(y * ds, 8), Vector128.Narrow(v, v).AsUInt64().ToScalar());
            (p0, p1) = (q0, q1);
        }

        static Vector128<ushort> W(ReadOnlySpan<byte> s, int o) => Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(o, 8))).AsByte());
    }

    /// <summary>ff_gmc: general affine motion of an 8 x h block; src is the plane starting at sample (0, 0).</summary>
    public static void Gmc(Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int h, int ox, int oy, int dxx, int dxy, int dyx, int dyy, int shift, int r, int width, int height)
    {
        if (Ssse3.IsSupported && GmcFast(dst, ds, src, ss, h, ox, oy, dxx, dxy, dyx, dyy, shift, r, width, height)) return;
        GmcSlow(dst, ds, src, ss, h, ox, oy, dxx, dxy, dyx, dyy, shift, r, width, height);
    }

    /// <summary>gmc_ssse3 (libavcodec/x86/mpeg4videodsp.c): blocks whose samples all have the same whole-sample offset.</summary>
    private static bool GmcFast(Span<byte> dst, int ds, scoped ReadOnlySpan<byte> src, int ss, int h, int ox, int oy, int dxx, int dxy, int dyx, int dyy, int shift, int r, int width, int height)
    {
        int full = 16 + shift, one = 1 << full, ix = ox >> full, iy = oy >> full, ox2 = ox & one - 1, oy2 = oy & one - 1;
        int dxx2 = dxx - one, dyy2 = dyy - one, dxw = dxx2 * 7, dyh = dyy2 * (h - 1), dxh = dxy * (h - 1), dyw = dyx * 7;
        if ((ox2 + dxw | ox2 + dxh | ox2 + dxw + dxh | oy2 + dyw | oy2 + dyh | oy2 + dyw + dyh) >> full != 0 ||
            ((dxx | dxy | dyx | dyy) & 15) != 0 || width < 8 || height < h || h > 16) return false;
        Span<byte> edge = stackalloc byte[17 * 16];
        if ((uint)ix >= (uint)(width - 8) || (uint)iy >= (uint)(height - h))
        {
            for (int y = 0; y <= h; y++)
            {
                var line = src.Slice(Math.Clamp(iy + y, 0, height - 1) * ss, width);
                var e = edge.Slice(y * 16, 16);
                for (int x = 0; x < 9; x++) e[x] = line[Math.Clamp(ix + x, 0, width - 1)];
            }
            src = edge;
            ss = 16;
        }
        else src = src[(ix + iy * ss)..];

        var ramp = Vector128.Create((short)0, 1, 2, 3, 4, 5, 6, 7);
        var vx = (Vector128.Create((short)(ox2 >> 4)) + ramp * (short)(dxx2 >> 4)).AsUInt16();
        var vy = (Vector128.Create((short)(oy2 >> 4)) + ramp * (short)(dyx >> 4)).AsUInt16();
        var (stepX, stepY) = (Vector128.Create((ushort)(short)(dxy >> 4)), Vector128.Create((ushort)(short)(dyy2 >> 4)));
        var (s, round) = (Vector128.Create((ushort)(1 << shift)), Vector128.Create((ushort)r));
        var top = Pairs(src);
        for (int y = 0; y < h; y++)
        {
            src = src[ss..];
            var bottom = Pairs(src);
            var fx = vx >> 12;
            var fy = vy >> 12;
            var w = (s - fx | fx << 8).AsSByte();
            var v = Ssse3.MultiplyAddAdjacent(top, w).AsUInt16() * (s - fy) + Ssse3.MultiplyAddAdjacent(bottom, w).AsUInt16() * fy + round;
            v >>= 2 * shift;
            BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(y * ds, 8), Vector128.Narrow(v, v).AsUInt64().ToScalar());
            vx += stepX;
            vy += stepY;
            top = bottom;
        }
        return true;

        static Vector128<byte> Pairs(ReadOnlySpan<byte> s) => Sse2.UnpackLow(
            Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s)).AsByte(), Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(1, 8))).AsByte());
    }

    private static void GmcSlow(Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int h, int ox, int oy, int dxx, int dxy, int dyx, int dyy, int shift, int r, int width, int height)
    {
        int s = 1 << shift, s2 = shift * 2;
        width--;
        height--;
        for (int y = 0; y < h; y++)
        {
            int vx = ox, vy = oy;
            var line = dst.Slice(y * ds, 8);
            for (int x = 0; x < 8; x++)
            {
                int sx = vx >> 16, sy = vy >> 16;
                int fx = sx & (s - 1), fy = sy & (s - 1);
                sx >>= shift;
                sy >>= shift;
                if ((uint)sx < (uint)width)
                {
                    if ((uint)sy < (uint)height)
                    {
                        int i = sx + sy * ss;
                        line[x] = (byte)(((src[i] * (s - fx) + src[i + 1] * fx) * (s - fy) + (src[i + ss] * (s - fx) + src[i + ss + 1] * fx) * fy + r) >> s2);
                    }
                    else
                    {
                        int i = sx + Math.Clamp(sy, 0, height) * ss;
                        line[x] = (byte)(((src[i] * (s - fx) + src[i + 1] * fx) * s + r) >> s2);
                    }
                }
                else if ((uint)sy < (uint)height)
                {
                    int i = Math.Clamp(sx, 0, width) + sy * ss;
                    line[x] = (byte)(((src[i] * (s - fy) + src[i + ss] * fy) * s + r) >> s2);
                }
                else line[x] = src[Math.Clamp(sx, 0, width) + Math.Clamp(sy, 0, height) * ss];
                vx += dxx;
                vy += dyx;
            }
            ox += dxy;
            oy += dyy;
        }
    }

    private static ReadOnlySpan<byte> LoopFilterStrength => [0, 1, 1, 2, 2, 3, 3, 4, 4, 4, 5, 5, 6, 6, 7, 7, 7, 8, 8, 8, 9, 9, 9, 10, 10, 10, 11, 11, 11, 12, 12, 12];

    /// <summary>h263_{v,h}_loop_filter over 8 samples: step crosses the edge, along moves along it; pos is the first sample behind the edge.</summary>
    public static void LoopFilter(Span<byte> pix, int pos, int step, int along, int qscale)
    {
        int strength = LoopFilterStrength[qscale];
        if (Vector128.IsHardwareAccelerated)
        {
            LoopFilterVector(pix[(pos - 2 * step)..], step, along, strength);
            return;
        }
        for (int i = 0; i < 8; i++, pos += along)
        {
            int p0 = pix[pos - 2 * step], p1 = pix[pos - step], p2 = pix[pos], p3 = pix[pos + step];
            int d = (p0 - p3 + 4 * (p2 - p1)) / 8;
            int m = Math.Abs(d);
            int d1 = m < strength ? d : m < 2 * strength ? (d < 0 ? -2 * strength - d : 2 * strength - d) : 0;
            pix[pos - step] = MathUtil.ClipUInt8(p1 + d1);
            pix[pos] = MathUtil.ClipUInt8(p2 - d1);
            int ad1 = Math.Abs(d1) >> 1;
            int d2 = Math.Clamp((p0 - p3) / 4, -ad1, ad1);
            pix[pos - 2 * step] = (byte)(p0 - d2);
            pix[pos + step] = (byte)(p3 + d2);
        }
    }

    private static void LoopFilterVector(Span<byte> pix, int step, int along, int strength)
    {
        Vector128<short> p0, p1, p2, p3;
        if (along == 1) (p0, p1, p2, p3) = (Row(pix, 0), Row(pix, step), Row(pix, 2 * step), Row(pix, 3 * step));
        else
        {
            // 8 rows of 4 samples to 4 vectors
            var a = Vector128.Create(U32(pix, 0), U32(pix, along), U32(pix, 2 * along), U32(pix, 3 * along)).AsByte();
            var b = Vector128.Create(U32(pix, 4 * along), U32(pix, 5 * along), U32(pix, 6 * along), U32(pix, 7 * along)).AsByte();
            var t = Vector128.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15);
            a = Vector128.Shuffle(a, t);
            b = Vector128.Shuffle(b, t);
            var lo = Simd.ZipLow(a.AsInt32(), b.AsInt32()).AsByte(); // p0 x8, p1 x8
            var hi = Simd.ZipHigh(a.AsInt32(), b.AsInt32()).AsByte();
            (p0, p1) = (Vector128.WidenLower(lo).AsInt16(), Vector128.WidenUpper(lo).AsInt16());
            (p2, p3) = (Vector128.WidenLower(hi).AsInt16(), Vector128.WidenUpper(hi).AsInt16());
        }
        var zero = Vector128<short>.Zero;
        var d = p0 - p3 + ((p2 - p1) << 2);
        d = (d + (d >> 15 & Vector128.Create((short)7))) >> 3; // rounds to zero
        var sign = d >> 15;
        var m = Vector128.Abs(d);
        var s1 = Vector128.Create((short)strength);
        // min(m, max(2 * strength - m, 0)) equals the three ranges of the C code
        var md = Vector128.Min(m, Vector128.Max(s1 + s1 - m, zero));
        var d1 = (md ^ sign) - sign;
        var ad1 = md >> 1;
        var e = p0 - p3;
        e = (e + (e >> 15 & Vector128.Create((short)3))) >> 2;
        var d2 = Vector128.Min(Vector128.Max(e, -ad1), ad1);
        var max = Vector128.Create((short)255);
        p1 = Vector128.Min(Vector128.Max(p1 + d1, zero), max);
        p2 = Vector128.Min(Vector128.Max(p2 - d1, zero), max);
        p0 -= d2;
        p3 += d2;
        var l = Simd.PackUs(p0, p1);
        var h = Simd.PackUs(p2, p3);
        if (along == 1)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(pix, l.AsUInt64().GetElement(0));
            BinaryPrimitives.WriteUInt64LittleEndian(pix[step..], l.AsUInt64().GetElement(1));
            BinaryPrimitives.WriteUInt64LittleEndian(pix[(2 * step)..], h.AsUInt64().GetElement(0));
            BinaryPrimitives.WriteUInt64LittleEndian(pix[(3 * step)..], h.AsUInt64().GetElement(1));
            return;
        }
        // back to rows of 4 samples
        var z = Vector128.Create((byte)0, 8, 1, 9, 2, 10, 3, 11, 4, 12, 5, 13, 6, 14, 7, 15);
        Vector128<short> x = Vector128.Shuffle(l, z).AsInt16(), y = Vector128.Shuffle(h, z).AsInt16();
        Store4(pix, along, Simd.ZipLow(x, y).AsUInt64());
        Store4(pix[(4 * along)..], along, Simd.ZipHigh(x, y).AsUInt64());

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Store4(Span<byte> p, int along, Vector128<ulong> rows)
        {
            ulong two = rows.ToScalar(), next = rows.GetElement(1);
            BinaryPrimitives.WriteUInt32LittleEndian(p, (uint)two);
            BinaryPrimitives.WriteUInt32LittleEndian(p[along..], (uint)(two >> 32));
            BinaryPrimitives.WriteUInt32LittleEndian(p[(2 * along)..], (uint)next);
            BinaryPrimitives.WriteUInt32LittleEndian(p[(3 * along)..], (uint)(next >> 32));
        }
        static Vector128<short> Row(Span<byte> p, int o) => Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(p.Slice(o, 8))).AsByte()).AsInt16();
        static uint U32(Span<byte> p, int o) => BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(o, 4));
    }
}
