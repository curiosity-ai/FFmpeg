// Port of the palette conversions of libavutil/colorspace.h (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Subtitles;

internal static class BitmapPalette
{
    private const int Bits = 10, Half = 1 << (Bits - 1);
    private static int Fix(double x) => (int)(x * (1 << Bits) + 0.5);
    private static readonly int s_y = Fix(255.0 / 219.0);
    private static readonly int s_rCr = Fix(1.40200 * 255.0 / 224.0), s_gCb = Fix(0.34414 * 255.0 / 224.0), s_gCr = Fix(0.71414 * 255.0 / 224.0), s_bCb = Fix(1.77200 * 255.0 / 224.0);
    private static readonly int s_rCr709 = Fix(1.5747 * 255.0 / 224.0), s_gCb709 = Fix(0.1873 * 255.0 / 224.0), s_gCr709 = Fix(0.4682 * 255.0 / 224.0), s_bCb709 = Fix(1.8556 * 255.0 / 224.0);

    private static uint Clip(int v) => (uint)Math.Clamp(v >> Bits, 0, 255);

    /// <summary>YUV_TO_RGB1_CCIR(_BT709) and YUV_TO_RGB2_CCIR.</summary>
    public static uint FromYuv(int y, int cb, int cr, uint alpha, bool bt709 = false)
    {
        (cb, cr, y) = (cb - 128, cr - 128, (y - 16) * s_y + Half);
        return alpha << 24 | Clip(y + (bt709 ? s_rCr709 : s_rCr) * cr) << 16 |
            Clip(y - (bt709 ? s_gCb709 : s_gCb) * cb - (bt709 ? s_gCr709 : s_gCr) * cr) << 8 | Clip(y + (bt709 ? s_bCb709 : s_bCb) * cb);
    }

    private static readonly int s_ry = Fix(0.29900 * 219.0 / 255.0), s_gy = Fix(0.58700 * 219.0 / 255.0), s_by = Fix(0.11400 * 219.0 / 255.0);
    private static readonly int s_ru = Fix(0.16874 * 224.0 / 255.0), s_gu = Fix(0.33126 * 224.0 / 255.0), s_half = Fix(0.50000 * 224.0 / 255.0);
    private static readonly int s_gv = Fix(0.41869 * 224.0 / 255.0), s_bv = Fix(0.08131 * 224.0 / 255.0);

    /// <summary>RGB_TO_Y/U/V_CCIR.</summary>
    public static (byte Y, byte U, byte V) ToYuv(uint argb)
    {
        int r = (int)(argb >> 16 & 0xff), g = (int)(argb >> 8 & 0xff), b = (int)(argb & 0xff);
        return ((byte)((s_ry * r + s_gy * g + s_by * b + Half + (16 << Bits)) >> Bits),
            (byte)(((-s_ru * r - s_gu * g + s_half * b + Half - 1) >> Bits) + 128), (byte)(((s_half * r - s_gv * g - s_bv * b + Half - 1) >> Bits) + 128));
    }

    /// <summary>av_image_check_size.</summary>
    public static bool ValidSize(int w, int h) => w > 0 && h > 0 && (w + 128L) * (h + 128L) < int.MaxValue / 8;
}
