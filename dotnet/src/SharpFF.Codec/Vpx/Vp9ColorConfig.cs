// Port of read_colorspace_details of libavcodec/vp9.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Vpx;

/// <summary>Bit depth, subsampling and colour space in the header of a VP9 frame.</summary>
internal struct Vp9ColorConfig
{
    public int Bpp, SsH, SsV, ColorSpace, ColorRange;
    public PixelFormat Format;

    /// <summary>AVColorSpace of each color_space value; 7 is RGB.</summary>
    private static ReadOnlySpan<byte> ColorSpaces => [2, 5, 1, 6, 7, 9, 3, 0];

    public static Vp9ColorConfig Read(ref BitReader b, int profile)
    {
        var h = Read(ref b, profile, out string? error);
        return error is null ? h : throw SharpFFException.InvalidData(error);
    }

    /// <summary>Also gives the values of formats that are not supported.</summary>
    public static Vp9ColorConfig Read(ref BitReader b, int profile, out string? error)
    {
        error = null;
        Vp9ColorConfig h = default;
        int bits = profile <= 1 ? 0 : 1 + (int)b.Read(1);
        h.Bpp = 8 + 2 * bits;
        h.ColorSpace = ColorSpaces[(int)b.Read(3)];
        if (h.ColorSpace == 0)
        {
            h.SsH = h.SsV = 0;
            h.ColorRange = 2;
            h.Format = bits == 0 ? PixelFormat.Gbrp : bits == 1 ? PixelFormat.Gbrp10le : PixelFormat.Gbrp12le;
            if ((profile & 1) == 0) error = $"RGB not supported in profile {profile}";
            else if (b.ReadBit()) error = "Reserved bit set in RGB";
            return h;
        }
        h.ColorRange = b.ReadBit() ? 2 : 1;
        if ((profile & 1) != 0)
        {
            h.SsH = (int)b.Read(1);
            h.SsV = (int)b.Read(1);
            if ((h.SsH & h.SsV) != 0) error = $"YUV 4:2:0 not supported in profile {profile}";
            else if (b.ReadBit()) error = $"Profile {profile} color details reserved bit set";
        }
        else h.SsH = h.SsV = 1;
        h.Format = (bits, h.SsH, h.SsV) switch
        {
            (0, 0, 0) => PixelFormat.Yuv444p, (0, 1, 0) => PixelFormat.Yuv422p, (0, 0, 1) => PixelFormat.Yuv440p, (0, _, _) => PixelFormat.Yuv420p,
            (1, 0, 0) => PixelFormat.Yuv444p10le, (1, 1, 0) => PixelFormat.Yuv422p10le, (1, 0, 1) => PixelFormat.Yuv440p10le, (1, _, _) => PixelFormat.Yuv420p10le,
            (_, 0, 0) => PixelFormat.Yuv444p12le, (_, 1, 0) => PixelFormat.Yuv422p12le, (_, 0, 1) => PixelFormat.Yuv440p12le, _ => PixelFormat.Yuv420p12le,
        };
        return h;
    }
}
