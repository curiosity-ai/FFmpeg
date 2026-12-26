// Generated from libavcodec/raw_pix_fmt_tags.h and raw.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Raw;

/// <summary>FourCC / bit depth to pixel format tables of rawvideo.</summary>
public static class RawPixelTags
{
    /// <summary>raw_pix_fmt_tags.</summary>
    public static readonly (PixelFormat Format, uint Tag)[] Raw =
    [
        (PixelFormat.Yuv420p, 0x30323449), (PixelFormat.Yuv420p, 0x56555949), (PixelFormat.Yuv420p, 0x32317679), (PixelFormat.Yuv420p, 0x32315659),
        (PixelFormat.Yuv410p, 0x39565559), (PixelFormat.Yuv410p, 0x39555659), (PixelFormat.Yuv411p, 0x42313459), (PixelFormat.Yuv422p, 0x42323459),
        (PixelFormat.Yuv422p, 0x32323450), (PixelFormat.Yuv422p, 0x36315659), (PixelFormat.Yuvj420p, 0x30323449), (PixelFormat.Yuvj420p, 0x56555949),
        (PixelFormat.Yuvj420p, 0x32315659), (PixelFormat.Yuvj422p, 0x42323459), (PixelFormat.Yuvj422p, 0x32323450), (PixelFormat.Gray, 0x30303859),
        (PixelFormat.Gray, 0x20203859), (PixelFormat.Yuyv422, 0x32595559), (PixelFormat.Yuyv422, 0x32323459), (PixelFormat.Yuyv422, 0x32323456),
        (PixelFormat.Yuyv422, 0x59555956), (PixelFormat.Yuyv422, 0x564e5559), (PixelFormat.Yuyv422, 0x56595559), (PixelFormat.Yvyu422, 0x55595659),
        (PixelFormat.Uyvy422, 0x59565955), (PixelFormat.Uyvy422, 0x43594448), (PixelFormat.Uyvy422, 0x564e5955), (PixelFormat.Uyvy422, 0x594e5955),
        (PixelFormat.Uyvy422, 0x31767975), (PixelFormat.Uyvy422, 0x31755632), (PixelFormat.Uyvy422, 0x6e525641), (PixelFormat.Uyvy422, 0x78315641),
        (PixelFormat.Uyvy422, 0x70755641), (PixelFormat.Uyvy422, 0x5a544456), (PixelFormat.Uyvy422, 0x32767561), (PixelFormat.Uyvy422, 0x76757963),
        (PixelFormat.Uyyvyy411, 0x31313459), (PixelFormat.Gray, 0x59455247), (PixelFormat.Nv12, 0x3231564e), (PixelFormat.Nv21, 0x3132564e),
        (PixelFormat.Vuya, 0x56555941), (PixelFormat.Xv30le, 0x30313459), (PixelFormat.Xv48le, 0x36313459), (PixelFormat.Y210le, 0x30313259),
        (PixelFormat.Y216le, 0x36313259), (PixelFormat.Rgb555le, 0x0f424752), (PixelFormat.Bgr555le, 0x0f524742), (PixelFormat.Rgb565le, 0x10424752),
        (PixelFormat.Bgr565le, 0x10524742), (PixelFormat.Rgb555be, 0x5247420f), (PixelFormat.Bgr555be, 0x4247520f), (PixelFormat.Rgb565be, 0x52474210),
        (PixelFormat.Bgr565be, 0x42475210), (PixelFormat.Rgb444le, 0x0c424752), (PixelFormat.Bgr444le, 0x0c524742), (PixelFormat.Rgb444be, 0x5247420c),
        (PixelFormat.Bgr444be, 0x4247520c), (PixelFormat.Rgba64le, 0x40414252), (PixelFormat.Bgra64le, 0x40415242), (PixelFormat.Rgba64be, 0x41425240),
        (PixelFormat.Bgra64be, 0x41524240), (PixelFormat.Rgba, 0x41424752), (PixelFormat.Rgb0, 0x00424752), (PixelFormat.Bgra, 0x41524742),
        (PixelFormat.Bgr0, 0x00524742), (PixelFormat.Abgr, 0x52474241), (PixelFormat._0bgr, 0x52474200), (PixelFormat.Argb, 0x42475241), (PixelFormat._0rgb, 0x42475200),
        (PixelFormat.Rgb24, 0x18424752), (PixelFormat.Bgr24, 0x18524742), (PixelFormat.Yuv411p, 0x50313134), (PixelFormat.Yuv422p, 0x50323234),
        (PixelFormat.Yuvj422p, 0x50323234), (PixelFormat.Yuv440p, 0x50303434), (PixelFormat.Yuvj440p, 0x50303434), (PixelFormat.Yuv444p, 0x50343434),
        (PixelFormat.Yuvj444p, 0x50343434), (PixelFormat.Monow, 0x30573142), (PixelFormat.Monob, 0x31573042), (PixelFormat.Bgr8, 0x08524742),
        (PixelFormat.Rgb8, 0x08424752), (PixelFormat.Bgr4, 0x04524742), (PixelFormat.Rgb4, 0x04424752), (PixelFormat.Rgb4_byte, 0x59423442),
        (PixelFormat.Bgr4_byte, 0x59423452), (PixelFormat.Rgb48le, 0x30424752), (PixelFormat.Rgb48be, 0x42475230), (PixelFormat.Bgr48le, 0x30524742),
        (PixelFormat.Bgr48be, 0x52474230), (PixelFormat.Gray9le, 0x09003159), (PixelFormat.Gray9be, 0x59310009), (PixelFormat.Gray10le, 0x0a003159),
        (PixelFormat.Gray10be, 0x5931000a), (PixelFormat.Gray12le, 0x0c003159), (PixelFormat.Gray12be, 0x5931000c), (PixelFormat.Gray14le, 0x0e003159),
        (PixelFormat.Gray14be, 0x5931000e), (PixelFormat.Gray16le, 0x10003159), (PixelFormat.Gray16be, 0x59310010), (PixelFormat.Yuv420p9le, 0x090b3359),
        (PixelFormat.Yuv420p9be, 0x59330b09), (PixelFormat.Yuv422p9le, 0x090a3359), (PixelFormat.Yuv422p9be, 0x59330a09), (PixelFormat.Yuv444p9le, 0x09003359),
        (PixelFormat.Yuv444p9be, 0x59330009), (PixelFormat.Yuv420p10le, 0x0a0b3359), (PixelFormat.Yuv420p10be, 0x59330b0a), (PixelFormat.Yuv422p10le, 0x0a0a3359),
        (PixelFormat.Yuv422p10be, 0x59330a0a), (PixelFormat.Yuv444p10le, 0x0a003359), (PixelFormat.Yuv444p10be, 0x5933000a), (PixelFormat.Yuv420p12le, 0x0c0b3359),
        (PixelFormat.Yuv420p12be, 0x59330b0c), (PixelFormat.Yuv422p12le, 0x0c0a3359), (PixelFormat.Yuv422p12be, 0x59330a0c), (PixelFormat.Yuv444p12le, 0x0c003359),
        (PixelFormat.Yuv444p12be, 0x5933000c), (PixelFormat.Yuv420p14le, 0x0e0b3359), (PixelFormat.Yuv420p14be, 0x59330b0e), (PixelFormat.Yuv422p14le, 0x0e0a3359),
        (PixelFormat.Yuv422p14be, 0x59330a0e), (PixelFormat.Yuv444p14le, 0x0e003359), (PixelFormat.Yuv444p14be, 0x5933000e), (PixelFormat.Yuv420p16le, 0x100b3359),
        (PixelFormat.Yuv420p16be, 0x59330b10), (PixelFormat.Yuv422p16le, 0x100a3359), (PixelFormat.Yuv422p16be, 0x59330a10), (PixelFormat.Yuv444p16le, 0x10003359),
        (PixelFormat.Yuv444p16be, 0x59330010), (PixelFormat.Yuva420p, 0x080b3459), (PixelFormat.Yuva422p, 0x080a3459), (PixelFormat.Yuva444p, 0x08003459),
        (PixelFormat.Ya8, 0x08003259), (PixelFormat.Pal8, 0x084c4150), (PixelFormat.Yuva420p9le, 0x090b3459), (PixelFormat.Yuva420p9be, 0x59340b09),
        (PixelFormat.Yuva422p9le, 0x090a3459), (PixelFormat.Yuva422p9be, 0x59340a09), (PixelFormat.Yuva444p9le, 0x09003459), (PixelFormat.Yuva444p9be, 0x59340009),
        (PixelFormat.Yuva420p10le, 0x0a0b3459), (PixelFormat.Yuva420p10be, 0x59340b0a), (PixelFormat.Yuva422p10le, 0x0a0a3459), (PixelFormat.Yuva422p10be, 0x59340a0a),
        (PixelFormat.Yuva444p10le, 0x0a003459), (PixelFormat.Yuva444p10be, 0x5934000a), (PixelFormat.Yuva422p12le, 0x0c0a3459), (PixelFormat.Yuva422p12be, 0x59340a0c),
        (PixelFormat.Yuva444p12le, 0x0c003459), (PixelFormat.Yuva444p12be, 0x5934000c), (PixelFormat.Yuva420p16le, 0x100b3459), (PixelFormat.Yuva420p16be, 0x59340b10),
        (PixelFormat.Yuva422p16le, 0x100a3459), (PixelFormat.Yuva422p16be, 0x59340a10), (PixelFormat.Yuva444p16le, 0x10003459), (PixelFormat.Yuva444p16be, 0x59340010),
        (PixelFormat.Gbrp, 0x08003347), (PixelFormat.Gbrp9le, 0x09003347), (PixelFormat.Gbrp9be, 0x47330009), (PixelFormat.Gbrp10le, 0x0a003347),
        (PixelFormat.Gbrp10be, 0x4733000a), (PixelFormat.Gbrp12le, 0x0c003347), (PixelFormat.Gbrp12be, 0x4733000c), (PixelFormat.Gbrp14le, 0x0e003347),
        (PixelFormat.Gbrp14be, 0x4733000e), (PixelFormat.Gbrp16le, 0x10003347), (PixelFormat.Gbrp16be, 0x47330010), (PixelFormat.Gbrpf16le, 0x11003347),
        (PixelFormat.Gbrpf16be, 0x47330011), (PixelFormat.Gbrpf32le, 0x21003347), (PixelFormat.Gbrpf32be, 0x47330021), (PixelFormat.Gbrap, 0x08003447),
        (PixelFormat.Gbrap10le, 0x0a003447), (PixelFormat.Gbrap10be, 0x4734000a), (PixelFormat.Gbrap12le, 0x0c003447), (PixelFormat.Gbrap12be, 0x4734000c),
        (PixelFormat.Gbrap14le, 0x0e003447), (PixelFormat.Gbrap14be, 0x4734000e), (PixelFormat.Gbrap16le, 0x10003447), (PixelFormat.Gbrap16be, 0x47340010),
        (PixelFormat.Gbrapf16le, 0x11003447), (PixelFormat.Gbrapf16be, 0x47340011), (PixelFormat.Gbrapf32le, 0x21003447), (PixelFormat.Gbrapf32be, 0x47340021),
        (PixelFormat.Xyz12le, 0x245a5958), (PixelFormat.Xyz12be, 0x58595a24), (PixelFormat.Bayer_bggr8, 0x084742ba), (PixelFormat.Bayer_bggr16le, 0x104742ba),
        (PixelFormat.Bayer_bggr16be, 0xba424710), (PixelFormat.Bayer_rggb8, 0x084752ba), (PixelFormat.Bayer_rggb16le, 0x104752ba),
        (PixelFormat.Bayer_rggb16be, 0xba524710), (PixelFormat.Bayer_gbrg8, 0x084247ba), (PixelFormat.Bayer_gbrg16le, 0x104247ba),
        (PixelFormat.Bayer_gbrg16be, 0xba474210), (PixelFormat.Bayer_grbg8, 0x085247ba), (PixelFormat.Bayer_grbg16le, 0x105247ba),
        (PixelFormat.Bayer_grbg16be, 0xba475210), (PixelFormat.Yuv420p, 0x30323452), (PixelFormat.Yuv411p, 0x31313452), (PixelFormat.Uyvy422, 0x79757632),
        (PixelFormat.Uyvy422, 0x79755632), (PixelFormat.Uyvy422, 0x49555641), (PixelFormat.Uyvy422, 0x76797862), (PixelFormat.Yuyv422, 0x32767579),
        (PixelFormat.Yuyv422, 0x73767579), (PixelFormat.Yuyv422, 0x4f4f5644), (PixelFormat.Vyu444, 0x38303376), (PixelFormat.Uyva, 0x38303476),
        (PixelFormat.V30xle, 0x30313476), (PixelFormat.Ayuv, 0x38303479), (PixelFormat.Rgb555le, 0x3535354c), (PixelFormat.Rgb565le, 0x3536354c),
        (PixelFormat.Rgb565be, 0x35363542), (PixelFormat.Bgr24, 0x47423432), (PixelFormat.Bgr24, 0x67627862), (PixelFormat.Bgra, 0x41524742),
        (PixelFormat.Rgba, 0x41424752), (PixelFormat.Rgb24, 0x67727862), (PixelFormat.Abgr, 0x52474241), (PixelFormat.Gray16be, 0x67363162),
        (PixelFormat.Rgb48be, 0x72383462), (PixelFormat.Rgba64be, 0x61343662), (PixelFormat.Bayer_rggb16be, 0x52474742), (PixelFormat.Yuv410p, 0x30313449),
        (PixelFormat.Yuv411p, 0x31313449), (PixelFormat.Yuv422p, 0x32323449), (PixelFormat.Yuv440p, 0x30343449), (PixelFormat.Yuv444p, 0x34343449),
        (PixelFormat.Yuvj420p, 0x3032344a), (PixelFormat.Yuvj422p, 0x3232344a), (PixelFormat.Yuvj440p, 0x3034344a), (PixelFormat.Yuvj444p, 0x3434344a),
        (PixelFormat.Yuva444p, 0x41565559), (PixelFormat.Yuva420p, 0x41303449), (PixelFormat.Yuva422p, 0x41323449), (PixelFormat.Rgb8, 0x32424752),
        (PixelFormat.Rgb555le, 0x35315652), (PixelFormat.Rgb565le, 0x36315652), (PixelFormat.Bgr24, 0x34325652), (PixelFormat.Bgr0, 0x32335652),
        (PixelFormat.Rgba, 0x32335641), (PixelFormat.Yuv420p9le, 0x4c393049), (PixelFormat.Yuv420p9be, 0x42393049), (PixelFormat.Yuv422p9le, 0x4c393249),
        (PixelFormat.Yuv422p9be, 0x42393249), (PixelFormat.Yuv444p9le, 0x4c393449), (PixelFormat.Yuv444p9be, 0x42393449), (PixelFormat.Yuv420p10le, 0x4c413049),
        (PixelFormat.Yuv420p10be, 0x42413049), (PixelFormat.Yuv422p10le, 0x4c413249), (PixelFormat.Yuv422p10be, 0x42413249), (PixelFormat.Yuv444p10le, 0x4c413449),
        (PixelFormat.Yuv444p10be, 0x42413449), (PixelFormat.Yuv420p12le, 0x4c433049), (PixelFormat.Yuv420p12be, 0x42433049), (PixelFormat.Yuv422p12le, 0x4c433249),
        (PixelFormat.Yuv422p12be, 0x42433249), (PixelFormat.Yuv444p12le, 0x4c433449), (PixelFormat.Yuv444p12be, 0x42433449), (PixelFormat.Yuv420p16le, 0x4c463049),
        (PixelFormat.Yuv420p16be, 0x42463049), (PixelFormat.Yuv444p16le, 0x4c463449), (PixelFormat.Yuv444p16be, 0x42463449), (PixelFormat.Rgb565le, 0x00000003),
        (PixelFormat.Yuv444p, 0x34325659),
    ];

    /// <summary>avpriv_pix_fmt_find(PIX_FMT_LIST_RAW).</summary>
    public static PixelFormat Find(uint tag)
    {
        foreach (var (f, t) in Raw) if (t == tag) return f;
        return PixelFormat.None;
    }

    /// <summary>avcodec_pix_fmt_to_codec_tag.</summary>
    public static uint Tag(PixelFormat fmt)
    {
        foreach (var (f, t) in Raw) if (f == fmt) return t;
        return 0;
    }

    /// <summary>avpriv_pix_fmt_find(PIX_FMT_LIST_AVI).</summary>
    public static PixelFormat FromAviDepth(int bits) => bits switch
    {
        1 or 2 or 4 or 8 => PixelFormat.Pal8,
        12 => PixelFormat.Rgb444le,
        15 or 16 => PixelFormat.Rgb555le,
        24 => PixelFormat.Bgr24,
        32 => PixelFormat.Bgra,
        _ => PixelFormat.None,
    };

    /// <summary>avpriv_pix_fmt_find(PIX_FMT_LIST_MOV).</summary>
    public static PixelFormat FromMovDepth(int bits) => bits switch
    {
        1 or 2 or 4 or 8 or 33 => PixelFormat.Pal8,
        16 => PixelFormat.Rgb555be,
        24 => PixelFormat.Rgb24,
        32 => PixelFormat.Argb,
        _ => PixelFormat.None,
    };
}
