// Port of the forward transforms of libavcodec/snow_dwt.c (LGPL-2.1-or-later).
namespace FFmpeg.Codec.MpegEncode;

internal static class SnowDwt
{
    /// <summary>avpriv_mirror.</summary>
    public static int Mirror(int v, int m)
    {
        if (m <= 0) return 0;
        while ((uint)v > (uint)m)
        {
            v = -v;
            if (v < 0) v += 2 * m;
        }
        return v;
    }

    /// <summary>ff_spatial_dwt; type 0 is 9/7 and 1 is 5/3.</summary>
    public static void Spatial(Span<int> buffer, Span<int> temp, int width, int height, int stride, int type, int levels)
    {
        for (int l = 0; l < levels; l++)
        {
            if (type == 0) Decompose97(buffer, temp, width >> l, height >> l, stride << l);
            else if (type == 1) Decompose53(buffer, temp, width >> l, height >> l, stride << l);
        }
    }

    private static void Lift(Span<int> dst, ReadOnlySpan<int> src, ReadOnlySpan<int> r, int ss, int rs, int width, int mul, int add, int shift, bool high, bool inverse)
    {
        int d = 0, s = 0, w = (width >> 1) - 1 + (high ? width & 1 : 0);
        bool right = ((width & 1) != 0) ^ high;
        int sign = inverse ? -1 : 1;
        if (!high)
        {
            dst[0] = src[0] + sign * ((mul * 2 * r[0] + add) >> shift);
            d = 1;
            s = ss;
        }
        for (int i = 0; i < w; i++) dst[d + i] = src[s + i * ss] + sign * ((mul * (r[i * rs] + r[(i + 1) * rs]) + add) >> shift);
        if (right) dst[d + w] = src[s + w * ss] + sign * ((mul * 2 * r[w * rs] + add) >> shift);
    }

    private static int LiftSValue(int src, int r) => -((-16 * src + r + 8 / 4 + 1 + (5 << 25)) / 20 - (1 << 23));

    private static void LiftS(Span<int> dst, ReadOnlySpan<int> src, ReadOnlySpan<int> r, int width)
    {
        int w = (width >> 1) - 1;
        dst[0] = LiftSValue(src[0], 2 * r[0] + 8);
        for (int i = 0; i < w; i++) dst[1 + i] = LiftSValue(src[2 + 2 * i], r[i] + r[i + 1] + 8);
        if ((width & 1) != 0) dst[1 + w] = LiftSValue(src[2 + 2 * w], 2 * r[w] + 8);
    }

    private static void Horizontal53(Span<int> b, Span<int> temp, int width)
    {
        int half = width >> 1, w2 = (width + 1) >> 1, x;
        for (x = 0; x < half; x++)
        {
            temp[x] = b[2 * x];
            temp[x + w2] = b[2 * x + 1];
        }
        if ((width & 1) != 0) temp[x] = b[2 * x];
        Lift(b[w2..], temp[w2..], temp, 1, 1, width, -1, 0, 1, true, false);
        Lift(b, temp, b[w2..], 1, 1, width, 1, 2, 2, false, false);
    }

    private static void Horizontal97(Span<int> b, Span<int> temp, int width)
    {
        int w2 = (width + 1) >> 1;
        Lift(temp[w2..], b[1..], b, 2, 2, width, 3, 0, 1, true, true);
        LiftS(temp, b, temp[w2..], width);
        Lift(b[w2..], temp[w2..], temp, 1, 1, width, 1, 0, 0, true, false);
        Lift(b, temp, b[w2..], 1, 1, width, 3, 4, 3, false, false);
    }

    private static void Decompose53(Span<int> buf, Span<int> temp, int width, int height, int stride)
    {
        int b0 = Mirror(-3, height - 1) * stride, b1 = Mirror(-2, height - 1) * stride;
        for (int y = -2; y < height; y += 2)
        {
            int b2 = Mirror(y + 1, height - 1) * stride, b3 = Mirror(y + 2, height - 1) * stride;
            if ((uint)(y + 1) < (uint)height) Horizontal53(buf[b2..], temp, width);
            if ((uint)(y + 2) < (uint)height) Horizontal53(buf[b3..], temp, width);
            if ((uint)(y + 1) < (uint)height)
                for (int i = 0; i < width; i++) buf[b2 + i] -= (buf[b1 + i] + buf[b3 + i]) >> 1;
            if ((uint)y < (uint)height)
                for (int i = 0; i < width; i++) buf[b1 + i] += (buf[b0 + i] + buf[b2 + i] + 2) >> 2;
            b0 = b2;
            b1 = b3;
        }
    }

    private static void Decompose97(Span<int> buf, Span<int> temp, int width, int height, int stride)
    {
        int m = height - 1, b0 = Mirror(-5, m) * stride, b1 = Mirror(-4, m) * stride, b2 = Mirror(-3, m) * stride, b3 = Mirror(-2, m) * stride;
        for (int y = -4; y < height; y += 2)
        {
            int b4 = Mirror(y + 3, m) * stride, b5 = Mirror(y + 4, m) * stride;
            if ((uint)(y + 3) < (uint)height) Horizontal97(buf[b4..], temp, width);
            if ((uint)(y + 4) < (uint)height) Horizontal97(buf[b5..], temp, width);
            if ((uint)(y + 3) < (uint)height)
                for (int i = 0; i < width; i++) buf[b4 + i] -= 3 * (buf[b3 + i] + buf[b5 + i]) >> 1;
            if ((uint)(y + 2) < (uint)height)
                for (int i = 0; i < width; i++)
                    buf[b3 + i] = (16 * 4 * buf[b3 + i] - 4 * (buf[b2 + i] + buf[b4 + i]) + 8 * 5 + (5 << 27)) / (5 * 16) - (1 << 23);
            if ((uint)(y + 1) < (uint)height)
                for (int i = 0; i < width; i++) buf[b2 + i] += buf[b1 + i] + buf[b3 + i];
            if ((uint)y < (uint)height)
                for (int i = 0; i < width; i++) buf[b1 + i] += (3 * (buf[b0 + i] + buf[b2 + i]) + 4) >> 3;
            b0 = b2;
            b1 = b3;
            b2 = b4;
            b3 = b5;
        }
    }
}
