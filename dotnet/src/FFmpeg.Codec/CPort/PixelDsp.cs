// Port of libavcodec/h264chroma_template.c and hpeldsp.h (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.CPort;

/// <summary>Bilinear interpolation in eighths of a sample; the index 0, 1, 2 selects a width of 8, 4, 2.</summary>
internal static class H264Chroma
{
    public static void PutH264ChromaPixelsTab(int size, HPtr<byte> dst, HPtr<byte> src, int stride, int h, int x, int y) => Mc(dst, src, stride, h, x, y, 8 >> size, 32, false);
    public static void AvgH264ChromaPixelsTab(int size, HPtr<byte> dst, HPtr<byte> src, int stride, int h, int x, int y) => Mc(dst, src, stride, h, x, y, 8 >> size, 32, true);

    public static void Mc(HPtr<byte> dst, HPtr<byte> src, int stride, int h, int x, int y, int width, int round, bool avg)
    {
        byte[] s = src.A!, d = dst.A!;
        int i = src.O, o = dst.O, a = (8 - x) * (8 - y), b = x * (8 - y), c = (8 - x) * y, e = x * y;
        if (width == 2)
        {
            int right = x != 0 ? 1 : 0, down = y != 0 ? stride : 0;
            for (int n = 0; n < h; n++, i += stride, o += stride)
                for (int k = 0; k < 2; k++)
                {
                    int v = a * s[i + k] + b * s[i + k + right] + c * s[i + k + down] + e * s[i + k + down + right] + round >> 6;
                    d[o + k] = (byte)(avg ? d[o + k] + v + 1 >> 1 : v);
                }
            return;
        }
        var rnd = Vector128.Create((short)round);
        Vector128<short> va = Vector128.Create((short)a), vb = Vector128.Create((short)b), vc = Vector128.Create((short)c), ve = Vector128.Create((short)e);
        if (e == 0)
        {
            int step = c != 0 ? stride : x != 0 ? 1 : 0;
            vb += vc;
            for (int n = 0; n < h; n++, i += stride, o += stride)
                Store(d, o, Load(s, i, width) * va + Load(s, i + step, width) * vb + rnd >>> 6, width, avg);
            return;
        }
        Vector128<short> p0 = Load(s, i, width), p1 = Load(s, i + 1, width);
        for (int n = 0; n < h; n++, o += stride)
        {
            i += stride;
            Vector128<short> q0 = Load(s, i, width), q1 = Load(s, i + 1, width);
            Store(d, o, p0 * va + p1 * vb + q0 * vc + q1 * ve + rnd >>> 6, width, avg);
            (p0, p1) = (q0, q1);
        }
    }

    private static Vector128<short> Load(byte[] s, int i, int width) => Simd.Widen8(width == 8 ? Simd.Load8(s, i) : Simd.Load4(s, i));

    private static void Store(byte[] d, int o, Vector128<short> v, int width, bool avg)
    {
        var p = Simd.PackUs(v, v);
        if (width == 8) Simd.Store8(d, o, avg ? Simd.Average(Simd.Load8(d, o), p) : p);
        else Simd.Store4(d, o, avg ? Simd.Average(Simd.Load4(d, o), p) : p);
    }
}

/// <summary>HpelDSPContext: size 0 is 16 wide, 1 is 8 wide; dxy: horizontal + 2 * vertical half samples.</summary>
internal static class HpelTab
{
    private static int Need(int stride, int h, int dxy, int w) => (h - 1 + (dxy >> 1)) * stride + w + (dxy & 1);

    public static void PutPixelsTab(int size, int dxy, HPtr<byte> dst, HPtr<byte> src, int stride, int h)
    {
        if (size == 0) HpelDsp.Put16(dst.Span((h - 1) * stride + 16), stride, src.Span(Need(stride, h, dxy, 16)), stride, h, dxy);
        else HpelDsp.Put8(dst.Span((h - 1) * stride + 8), stride, src.Span(Need(stride, h, dxy, 8)), stride, h, dxy);
    }
    public static void AvgPixelsTab(int size, int dxy, HPtr<byte> dst, HPtr<byte> src, int stride, int h)
    {
        if (size == 0) HpelDsp.Avg16(dst.Span((h - 1) * stride + 16), stride, src.Span(Need(stride, h, dxy, 16)), stride, h, dxy);
        else HpelDsp.Avg8(dst.Span((h - 1) * stride + 8), stride, src.Span(Need(stride, h, dxy, 8)), stride, h, dxy);
    }
    public static void PutNoRndPixelsTab(int size, int dxy, HPtr<byte> dst, HPtr<byte> src, int stride, int h, bool bitExact = true)
    {
        if (size == 0) HpelDsp.PutNoRnd16(dst.Span((h - 1) * stride + 16), stride, src.Span(Need(stride, h, dxy, 16)), stride, h, dxy);
        else HpelDsp.PutNoRnd8(dst.Span((h - 1) * stride + 8), stride, src.Span(Need(stride, h, dxy, 8)), stride, h, dxy, bitExact);
    }
    /// <summary>16 wide only.</summary>
    public static void AvgNoRndPixelsTab(int dxy, HPtr<byte> dst, HPtr<byte> src, int stride, int h) =>
        HpelDsp.AvgNoRnd16(dst.Span((h - 1) * stride + 16), stride, src.Span(Need(stride, h, dxy, 16)), stride, h, dxy);
}
