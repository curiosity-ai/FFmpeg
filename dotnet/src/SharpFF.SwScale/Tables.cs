// Tables taken from libswscale/format.c, output.c, swscale.c and swscale_unscaled.c.
using SharpFF.Util;

namespace SharpFF.SwScale;

internal static class Tables
{
    /// <summary>legacy_format_entries: bit0 input, bit1 output, bit2 endianness conversion.</summary>
    public static readonly byte[] Support = BuildSupport();

    private static byte[] BuildSupport()
    {
        var t = new byte[300];
        t[(int)PixelFormat.Yuv420p] = 3;
        t[(int)PixelFormat.Yuyv422] = 3;
        t[(int)PixelFormat.Rgb24] = 3;
        t[(int)PixelFormat.Bgr24] = 3;
        t[(int)PixelFormat.Yuv422p] = 3;
        t[(int)PixelFormat.Yuv444p] = 3;
        t[(int)PixelFormat.Yuv410p] = 3;
        t[(int)PixelFormat.Yuv411p] = 3;
        t[(int)PixelFormat.Gray] = 3;
        t[(int)PixelFormat.Monow] = 3;
        t[(int)PixelFormat.Monob] = 3;
        t[(int)PixelFormat.Pal8] = 1;
        t[(int)PixelFormat.Yuvj420p] = 3;
        t[(int)PixelFormat.Yuvj411p] = 3;
        t[(int)PixelFormat.Yuvj422p] = 3;
        t[(int)PixelFormat.Yuvj444p] = 3;
        t[(int)PixelFormat.Yvyu422] = 3;
        t[(int)PixelFormat.Uyvy422] = 3;
        t[(int)PixelFormat.Uyyvyy411] = 1;
        t[(int)PixelFormat.Bgr8] = 3;
        t[(int)PixelFormat.Bgr4] = 2;
        t[(int)PixelFormat.Bgr4_byte] = 3;
        t[(int)PixelFormat.Rgb8] = 3;
        t[(int)PixelFormat.Rgb4] = 2;
        t[(int)PixelFormat.Rgb4_byte] = 3;
        t[(int)PixelFormat.Nv12] = 3;
        t[(int)PixelFormat.Nv21] = 3;
        t[(int)PixelFormat.Argb] = 3;
        t[(int)PixelFormat.Rgba] = 3;
        t[(int)PixelFormat.Abgr] = 3;
        t[(int)PixelFormat.Bgra] = 3;
        t[(int)PixelFormat._0rgb] = 3;
        t[(int)PixelFormat.Rgb0] = 3;
        t[(int)PixelFormat._0bgr] = 3;
        t[(int)PixelFormat.Bgr0] = 3;
        t[(int)PixelFormat.Gray9be] = 3;
        t[(int)PixelFormat.Gray9le] = 3;
        t[(int)PixelFormat.Gray10be] = 3;
        t[(int)PixelFormat.Gray10le] = 3;
        t[(int)PixelFormat.Gray12be] = 3;
        t[(int)PixelFormat.Gray12le] = 3;
        t[(int)PixelFormat.Gray14be] = 3;
        t[(int)PixelFormat.Gray14le] = 3;
        t[(int)PixelFormat.Gray16be] = 3;
        t[(int)PixelFormat.Gray16le] = 3;
        t[(int)PixelFormat.Yuv440p] = 3;
        t[(int)PixelFormat.Yuvj440p] = 3;
        t[(int)PixelFormat.Yuv440p10le] = 3;
        t[(int)PixelFormat.Yuv440p10be] = 3;
        t[(int)PixelFormat.Yuv440p12le] = 3;
        t[(int)PixelFormat.Yuv440p12be] = 3;
        t[(int)PixelFormat.Yuva420p] = 3;
        t[(int)PixelFormat.Yuva422p] = 3;
        t[(int)PixelFormat.Yuva444p] = 3;
        t[(int)PixelFormat.Yuva420p9be] = 3;
        t[(int)PixelFormat.Yuva420p9le] = 3;
        t[(int)PixelFormat.Yuva422p9be] = 3;
        t[(int)PixelFormat.Yuva422p9le] = 3;
        t[(int)PixelFormat.Yuva444p9be] = 3;
        t[(int)PixelFormat.Yuva444p9le] = 3;
        t[(int)PixelFormat.Yuva420p10be] = 3;
        t[(int)PixelFormat.Yuva420p10le] = 3;
        t[(int)PixelFormat.Yuva422p10be] = 3;
        t[(int)PixelFormat.Yuva422p10le] = 3;
        t[(int)PixelFormat.Yuva444p10be] = 3;
        t[(int)PixelFormat.Yuva444p10le] = 3;
        t[(int)PixelFormat.Yuva420p16be] = 3;
        t[(int)PixelFormat.Yuva420p16le] = 3;
        t[(int)PixelFormat.Yuva422p16be] = 3;
        t[(int)PixelFormat.Yuva422p16le] = 3;
        t[(int)PixelFormat.Yuva444p16be] = 3;
        t[(int)PixelFormat.Yuva444p16le] = 3;
        t[(int)PixelFormat.Rgb48be] = 3;
        t[(int)PixelFormat.Rgb48le] = 3;
        t[(int)PixelFormat.Rgba64be] = 7;
        t[(int)PixelFormat.Rgba64le] = 7;
        t[(int)PixelFormat.Rgb565be] = 3;
        t[(int)PixelFormat.Rgb565le] = 3;
        t[(int)PixelFormat.Rgb555be] = 3;
        t[(int)PixelFormat.Rgb555le] = 3;
        t[(int)PixelFormat.Bgr565be] = 3;
        t[(int)PixelFormat.Bgr565le] = 3;
        t[(int)PixelFormat.Bgr555be] = 3;
        t[(int)PixelFormat.Bgr555le] = 3;
        t[(int)PixelFormat.Yuv420p16le] = 3;
        t[(int)PixelFormat.Yuv420p16be] = 3;
        t[(int)PixelFormat.Yuv422p16le] = 3;
        t[(int)PixelFormat.Yuv422p16be] = 3;
        t[(int)PixelFormat.Yuv444p16le] = 3;
        t[(int)PixelFormat.Yuv444p16be] = 3;
        t[(int)PixelFormat.Rgb444le] = 3;
        t[(int)PixelFormat.Rgb444be] = 3;
        t[(int)PixelFormat.Bgr444le] = 3;
        t[(int)PixelFormat.Bgr444be] = 3;
        t[(int)PixelFormat.Ya8] = 3;
        t[(int)PixelFormat.Ya16be] = 3;
        t[(int)PixelFormat.Ya16le] = 3;
        t[(int)PixelFormat.Bgr48be] = 3;
        t[(int)PixelFormat.Bgr48le] = 3;
        t[(int)PixelFormat.Bgra64be] = 7;
        t[(int)PixelFormat.Bgra64le] = 7;
        t[(int)PixelFormat.Yuv420p9be] = 3;
        t[(int)PixelFormat.Yuv420p9le] = 3;
        t[(int)PixelFormat.Yuv420p10be] = 3;
        t[(int)PixelFormat.Yuv420p10le] = 3;
        t[(int)PixelFormat.Yuv420p12be] = 3;
        t[(int)PixelFormat.Yuv420p12le] = 3;
        t[(int)PixelFormat.Yuv420p14be] = 3;
        t[(int)PixelFormat.Yuv420p14le] = 3;
        t[(int)PixelFormat.Yuv422p9be] = 3;
        t[(int)PixelFormat.Yuv422p9le] = 3;
        t[(int)PixelFormat.Yuv422p10be] = 3;
        t[(int)PixelFormat.Yuv422p10le] = 3;
        t[(int)PixelFormat.Yuv422p12be] = 3;
        t[(int)PixelFormat.Yuv422p12le] = 3;
        t[(int)PixelFormat.Yuv422p14be] = 3;
        t[(int)PixelFormat.Yuv422p14le] = 3;
        t[(int)PixelFormat.Yuv444p9be] = 3;
        t[(int)PixelFormat.Yuv444p9le] = 3;
        t[(int)PixelFormat.Yuv444p10be] = 3;
        t[(int)PixelFormat.Yuv444p10le] = 3;
        t[(int)PixelFormat.Yuv444p12be] = 3;
        t[(int)PixelFormat.Yuv444p12le] = 3;
        t[(int)PixelFormat.Yuv444p14be] = 3;
        t[(int)PixelFormat.Yuv444p14le] = 3;
        t[(int)PixelFormat.Yuv444p10msbbe] = 3;
        t[(int)PixelFormat.Yuv444p10msble] = 3;
        t[(int)PixelFormat.Yuv444p12msbbe] = 3;
        t[(int)PixelFormat.Yuv444p12msble] = 3;
        t[(int)PixelFormat.Gbrp] = 3;
        t[(int)PixelFormat.Gbrp9le] = 3;
        t[(int)PixelFormat.Gbrp9be] = 3;
        t[(int)PixelFormat.Gbrp10le] = 3;
        t[(int)PixelFormat.Gbrp10be] = 3;
        t[(int)PixelFormat.Gbrap10le] = 3;
        t[(int)PixelFormat.Gbrap10be] = 3;
        t[(int)PixelFormat.Gbrp10msble] = 3;
        t[(int)PixelFormat.Gbrp10msbbe] = 3;
        t[(int)PixelFormat.Gbrp12le] = 3;
        t[(int)PixelFormat.Gbrp12be] = 3;
        t[(int)PixelFormat.Gbrp12msble] = 3;
        t[(int)PixelFormat.Gbrp12msbbe] = 3;
        t[(int)PixelFormat.Gbrap12le] = 3;
        t[(int)PixelFormat.Gbrap12be] = 3;
        t[(int)PixelFormat.Gbrp14le] = 3;
        t[(int)PixelFormat.Gbrp14be] = 3;
        t[(int)PixelFormat.Gbrap14le] = 3;
        t[(int)PixelFormat.Gbrap14be] = 3;
        t[(int)PixelFormat.Gbrp16le] = 3;
        t[(int)PixelFormat.Gbrp16be] = 3;
        t[(int)PixelFormat.Gbrpf32le] = 3;
        t[(int)PixelFormat.Gbrpf32be] = 3;
        t[(int)PixelFormat.Gbrapf32le] = 3;
        t[(int)PixelFormat.Gbrapf32be] = 3;
        t[(int)PixelFormat.Gbrpf16le] = 1;
        t[(int)PixelFormat.Gbrpf16be] = 1;
        t[(int)PixelFormat.Gbrapf16le] = 1;
        t[(int)PixelFormat.Gbrapf16be] = 1;
        t[(int)PixelFormat.Gbrap] = 3;
        t[(int)PixelFormat.Gbrap16le] = 3;
        t[(int)PixelFormat.Gbrap16be] = 3;
        t[(int)PixelFormat.Bayer_bggr8] = 1;
        t[(int)PixelFormat.Bayer_rggb8] = 1;
        t[(int)PixelFormat.Bayer_gbrg8] = 1;
        t[(int)PixelFormat.Bayer_grbg8] = 1;
        t[(int)PixelFormat.Bayer_bggr16le] = 1;
        t[(int)PixelFormat.Bayer_bggr16be] = 1;
        t[(int)PixelFormat.Bayer_rggb16le] = 1;
        t[(int)PixelFormat.Bayer_rggb16be] = 1;
        t[(int)PixelFormat.Bayer_gbrg16le] = 1;
        t[(int)PixelFormat.Bayer_gbrg16be] = 1;
        t[(int)PixelFormat.Bayer_grbg16le] = 1;
        t[(int)PixelFormat.Bayer_grbg16be] = 1;
        t[(int)PixelFormat.Xyz12be] = 7;
        t[(int)PixelFormat.Xyz12le] = 7;
        t[(int)PixelFormat.Ayuv64le] = 3;
        t[(int)PixelFormat.Ayuv64be] = 3;
        t[(int)PixelFormat.P010le] = 3;
        t[(int)PixelFormat.P010be] = 3;
        t[(int)PixelFormat.P012le] = 3;
        t[(int)PixelFormat.P012be] = 3;
        t[(int)PixelFormat.P016le] = 3;
        t[(int)PixelFormat.P016be] = 3;
        t[(int)PixelFormat.Grayf32le] = 3;
        t[(int)PixelFormat.Grayf32be] = 3;
        t[(int)PixelFormat.Grayf16le] = 1;
        t[(int)PixelFormat.Grayf16be] = 1;
        t[(int)PixelFormat.Yaf32le] = 3;
        t[(int)PixelFormat.Yaf32be] = 3;
        t[(int)PixelFormat.Yaf16le] = 1;
        t[(int)PixelFormat.Yaf16be] = 1;
        t[(int)PixelFormat.Yuva422p12be] = 3;
        t[(int)PixelFormat.Yuva422p12le] = 3;
        t[(int)PixelFormat.Yuva444p12be] = 3;
        t[(int)PixelFormat.Yuva444p12le] = 3;
        t[(int)PixelFormat.Nv24] = 3;
        t[(int)PixelFormat.Nv42] = 3;
        t[(int)PixelFormat.Y210le] = 3;
        t[(int)PixelFormat.Y212le] = 3;
        t[(int)PixelFormat.Y216le] = 3;
        t[(int)PixelFormat.X2rgb10le] = 3;
        t[(int)PixelFormat.X2bgr10le] = 3;
        t[(int)PixelFormat.Nv20be] = 3;
        t[(int)PixelFormat.Nv20le] = 3;
        t[(int)PixelFormat.P210be] = 3;
        t[(int)PixelFormat.P210le] = 3;
        t[(int)PixelFormat.P212be] = 3;
        t[(int)PixelFormat.P212le] = 3;
        t[(int)PixelFormat.P410be] = 3;
        t[(int)PixelFormat.P410le] = 3;
        t[(int)PixelFormat.P412be] = 3;
        t[(int)PixelFormat.P412le] = 3;
        t[(int)PixelFormat.P216be] = 3;
        t[(int)PixelFormat.P216le] = 3;
        t[(int)PixelFormat.P416be] = 3;
        t[(int)PixelFormat.P416le] = 3;
        t[(int)PixelFormat.Nv16] = 3;
        t[(int)PixelFormat.Vuya] = 3;
        t[(int)PixelFormat.Vuyx] = 3;
        t[(int)PixelFormat.Rgbaf16be] = 1;
        t[(int)PixelFormat.Rgbaf16le] = 1;
        t[(int)PixelFormat.Rgbf16be] = 1;
        t[(int)PixelFormat.Rgbf16le] = 1;
        t[(int)PixelFormat.Rgbf32be] = 3;
        t[(int)PixelFormat.Rgbf32le] = 3;
        t[(int)PixelFormat.Rgbaf32be] = 3;
        t[(int)PixelFormat.Rgbaf32le] = 3;
        t[(int)PixelFormat.Xv30le] = 3;
        t[(int)PixelFormat.Xv36le] = 3;
        t[(int)PixelFormat.Xv36be] = 3;
        t[(int)PixelFormat.Xv48le] = 3;
        t[(int)PixelFormat.Xv48be] = 3;
        t[(int)PixelFormat.Ayuv] = 3;
        t[(int)PixelFormat.Uyva] = 3;
        t[(int)PixelFormat.Vyu444] = 3;
        t[(int)PixelFormat.V30xle] = 3;
        return t;
    }

    /// <summary>ff_yuv2rgb_coeffs.</summary>
    public static readonly int[][] Yuv2RgbCoeffs =
    [
        [104597, 132201, 25675, 53279], [117489, 138438, 13975, 34925], [104597, 132201, 25675, 53279],
        [104597, 132201, 25675, 53279], [104448, 132798, 24759, 53109], [104597, 132201, 25675, 53279],
        [104597, 132201, 25675, 53279], [117579, 136230, 16907, 35559], [0, 0, 0, 0],
        [110013, 140363, 12277, 42626], [110013, 140363, 12277, 42626],
    ];

    /// <summary>sws_getCoefficients.</summary>
    public static int[] GetCoefficients(int colorspace) => Yuv2RgbCoeffs[colorspace is > 10 or < 0 or 8 ? 5 : colorspace];

    public static ReadOnlySpan<byte> Dither2x2_4 =>
    [
        1, 3, 1, 3, 1, 3, 1, 3,
        2, 0, 2, 0, 2, 0, 2, 0,
        1, 3, 1, 3, 1, 3, 1, 3,
    ];

    public static ReadOnlySpan<byte> Dither2x2_8 =>
    [
        6, 2, 6, 2, 6, 2, 6, 2,
        0, 4, 0, 4, 0, 4, 0, 4,
        6, 2, 6, 2, 6, 2, 6, 2,
    ];

    public static ReadOnlySpan<byte> Dither4x4_16 =>
    [
        8, 4, 11, 7, 8, 4, 11, 7,
        2, 14, 1, 13, 2, 14, 1, 13,
        10, 6, 9, 5, 10, 6, 9, 5,
        0, 12, 3, 15, 0, 12, 3, 15,
        8, 4, 11, 7, 8, 4, 11, 7,
    ];

    public static ReadOnlySpan<byte> Dither8x8_32 =>
    [
        17, 9, 23, 15, 16, 8, 22, 14,
        5, 29, 3, 27, 4, 28, 2, 26,
        21, 13, 19, 11, 20, 12, 18, 10,
        0, 24, 6, 30, 1, 25, 7, 31,
        16, 8, 22, 14, 17, 9, 23, 15,
        4, 28, 2, 26, 5, 29, 3, 27,
        20, 12, 18, 10, 21, 13, 19, 11,
        1, 25, 7, 31, 0, 24, 6, 30,
        17, 9, 23, 15, 16, 8, 22, 14,
    ];

    public static ReadOnlySpan<byte> Dither8x8_73 =>
    [
        0, 55, 14, 68, 3, 58, 17, 72,
        37, 18, 50, 32, 40, 22, 54, 35,
        9, 64, 5, 59, 13, 67, 8, 63,
        46, 27, 41, 23, 49, 31, 44, 26,
        2, 57, 16, 71, 1, 56, 15, 70,
        39, 21, 52, 34, 38, 19, 51, 33,
        11, 66, 7, 62, 10, 65, 6, 60,
        48, 30, 43, 25, 47, 29, 42, 24,
        0, 55, 14, 68, 3, 58, 17, 72,
    ];

    public static ReadOnlySpan<byte> Dither8x8_220 =>
    [
        117, 62, 158, 103, 113, 58, 155, 100,
        34, 199, 21, 186, 31, 196, 17, 182,
        144, 89, 131, 76, 141, 86, 127, 72,
        0, 165, 41, 206, 10, 175, 52, 217,
        110, 55, 151, 96, 120, 65, 162, 107,
        28, 193, 14, 179, 38, 203, 24, 189,
        138, 83, 124, 69, 148, 93, 134, 79,
        7, 172, 48, 213, 3, 168, 45, 210,
        117, 62, 158, 103, 113, 58, 155, 100,
    ];

    public static ReadOnlySpan<byte> Dither8x8_128 =>
    [
        36, 68, 60, 92, 34, 66, 58, 90,
        100, 4, 124, 28, 98, 2, 122, 26,
        52, 84, 44, 76, 50, 82, 42, 74,
        116, 20, 108, 12, 114, 18, 106, 10,
        32, 64, 56, 88, 38, 70, 62, 94,
        96, 0, 120, 24, 102, 6, 126, 30,
        48, 80, 40, 72, 54, 86, 46, 78,
        112, 16, 104, 8, 118, 22, 110, 14,
        36, 68, 60, 92, 34, 66, 58, 90,
    ];

    /// <summary>dithers[shift-1][row][col] of swscale_unscaled.c.</summary>
    public static ReadOnlySpan<byte> CopyDithers =>
    [
        0, 1, 0, 1, 0, 1, 0, 1,
        1, 0, 1, 0, 1, 0, 1, 0,
        0, 1, 0, 1, 0, 1, 0, 1,
        1, 0, 1, 0, 1, 0, 1, 0,
        0, 1, 0, 1, 0, 1, 0, 1,
        1, 0, 1, 0, 1, 0, 1, 0,
        0, 1, 0, 1, 0, 1, 0, 1,
        1, 0, 1, 0, 1, 0, 1, 0,
        1, 2, 1, 2, 1, 2, 1, 2,
        3, 0, 3, 0, 3, 0, 3, 0,
        1, 2, 1, 2, 1, 2, 1, 2,
        3, 0, 3, 0, 3, 0, 3, 0,
        1, 2, 1, 2, 1, 2, 1, 2,
        3, 0, 3, 0, 3, 0, 3, 0,
        1, 2, 1, 2, 1, 2, 1, 2,
        3, 0, 3, 0, 3, 0, 3, 0,
        2, 4, 3, 5, 2, 4, 3, 5,
        6, 0, 7, 1, 6, 0, 7, 1,
        3, 5, 2, 4, 3, 5, 2, 4,
        7, 1, 6, 0, 7, 1, 6, 0,
        2, 4, 3, 5, 2, 4, 3, 5,
        6, 0, 7, 1, 6, 0, 7, 1,
        3, 5, 2, 4, 3, 5, 2, 4,
        7, 1, 6, 0, 7, 1, 6, 0,
        4, 8, 7, 11, 4, 8, 7, 11,
        12, 0, 15, 3, 12, 0, 15, 3,
        6, 10, 5, 9, 6, 10, 5, 9,
        14, 2, 13, 1, 14, 2, 13, 1,
        4, 8, 7, 11, 4, 8, 7, 11,
        12, 0, 15, 3, 12, 0, 15, 3,
        6, 10, 5, 9, 6, 10, 5, 9,
        14, 2, 13, 1, 14, 2, 13, 1,
        9, 17, 15, 23, 8, 16, 14, 22,
        25, 1, 31, 7, 24, 0, 30, 6,
        13, 21, 11, 19, 12, 20, 10, 18,
        29, 5, 27, 3, 28, 4, 26, 2,
        8, 16, 14, 22, 9, 17, 15, 23,
        24, 0, 30, 6, 25, 1, 31, 7,
        12, 20, 10, 18, 13, 21, 11, 19,
        28, 4, 26, 2, 29, 5, 27, 3,
        18, 34, 30, 46, 17, 33, 29, 45,
        50, 2, 62, 14, 49, 1, 61, 13,
        26, 42, 22, 38, 25, 41, 21, 37,
        58, 10, 54, 6, 57, 9, 53, 5,
        16, 32, 28, 44, 19, 35, 31, 47,
        48, 0, 60, 12, 51, 3, 63, 15,
        24, 40, 20, 36, 27, 43, 23, 39,
        56, 8, 52, 4, 59, 11, 55, 7,
        18, 34, 30, 46, 17, 33, 29, 45,
        50, 2, 62, 14, 49, 1, 61, 13,
        26, 42, 22, 38, 25, 41, 21, 37,
        58, 10, 54, 6, 57, 9, 53, 5,
        16, 32, 28, 44, 19, 35, 31, 47,
        48, 0, 60, 12, 51, 3, 63, 15,
        24, 40, 20, 36, 27, 43, 23, 39,
        56, 8, 52, 4, 59, 11, 55, 7,
        36, 68, 60, 92, 34, 66, 58, 90,
        100, 4, 124, 28, 98, 2, 122, 26,
        52, 84, 44, 76, 50, 82, 42, 74,
        116, 20, 108, 12, 114, 18, 106, 10,
        32, 64, 56, 88, 38, 70, 62, 94,
        96, 0, 120, 24, 102, 6, 126, 30,
        48, 80, 40, 72, 54, 86, 46, 78,
        112, 16, 104, 8, 118, 22, 110, 14,
    ];
}
