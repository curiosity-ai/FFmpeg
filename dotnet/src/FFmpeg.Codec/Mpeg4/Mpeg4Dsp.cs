// Port of libavcodec/mpeg4videodsp.c and libavcodec/h263dsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using FFmpeg.Util;

namespace FFmpeg.Codec.Mpeg4;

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
}
