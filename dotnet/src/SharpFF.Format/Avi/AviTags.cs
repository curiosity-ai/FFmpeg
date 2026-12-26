// ff_codec_movvideo_tags of libavformat/isom_tags.c, used by avidec.c as a fallback (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format.Riff;

namespace SharpFF.Format.Avi;

internal static class AviTags
{
    private static readonly CodecTag[] s_movVideo =
    [
        new(CodecId.Rawvideo, 0x20776172), new(CodecId.Rawvideo, 0x32767579), new(CodecId.Rawvideo, 0x79757632), new(CodecId.Rawvideo, 0x73767579),
        new(CodecId.Rawvideo, 0x38303376), new(CodecId.Rawvideo, 0x38303476), new(CodecId.Rawvideo, 0x30313476), new(CodecId.Rawvideo, 0x3535354c),
        new(CodecId.Rawvideo, 0x3536354c), new(CodecId.Rawvideo, 0x35363542), new(CodecId.Rawvideo, 0x47423432), new(CodecId.Rawvideo, 0x41524742),
        new(CodecId.Rawvideo, 0x41424752), new(CodecId.Rawvideo, 0x52474241), new(CodecId.Rawvideo, 0x67363162), new(CodecId.Rawvideo, 0x72383462),
        new(CodecId.Rawvideo, 0x61343662), new(CodecId.Rawvideo, 0x67627862), new(CodecId.Rawvideo, 0x67727862), new(CodecId.Rawvideo, 0x76797862),
        new(CodecId.Rawvideo, 0x36314f4e), new(CodecId.Rawvideo, 0x4f4f5644), new(CodecId.Rawvideo, 0x30323452), new(CodecId.Rawvideo, 0x31313452),
        new(CodecId.Rawvideo, 0x76636e75), new(CodecId.R10k, 0x6b303152), new(CodecId.R10k, 0x67303152), new(CodecId.R210, 0x30313272), new(CodecId.Avui, 0x49555641),
        new(CodecId.Avrp, 0x70725641), new(CodecId.Avrp, 0x53445553), new(CodecId.V210, 0x30313276), new(CodecId.V210, 0x32797862), new(CodecId.Y41p, 0x50313459),
        new(CodecId.Yuv4, 0x34767579), new(CodecId.Targa_y216, 0x36313259), new(CodecId.Mjpeg, 0x6765706a), new(CodecId.Mjpeg, 0x61706a6d),
        new(CodecId.Mjpeg, 0x4a445641), new(CodecId.Mjpeg, 0x6e525641), new(CodecId.Mjpeg, 0x31626d64), new(CodecId.Mjpegb, 0x62706a6d), new(CodecId.Svq1, 0x31515653),
        new(CodecId.Svq1, 0x31717673), new(CodecId.Svq1, 0x69717673), new(CodecId.Svq3, 0x33515653), new(CodecId.Mpeg4, 0x7634706d), new(CodecId.Mpeg4, 0x58564944),
        new(CodecId.Mpeg4, 0x44495658), new(CodecId.Mpeg4, 0x32564933), new(CodecId.H263, 0x33363268), new(CodecId.H263, 0x33363273), new(CodecId.Dvvideo, 0x70637664),
        new(CodecId.Dvvideo, 0x20637664), new(CodecId.Dvvideo, 0x706c7664), new(CodecId.Dvvideo, 0x206c7664), new(CodecId.Dvvideo, 0x70707664),
        new(CodecId.Dvvideo, 0x70357664), new(CodecId.Dvvideo, 0x6e357664), new(CodecId.Dvvideo, 0x76645641), new(CodecId.Dvvideo, 0x31645641),
        new(CodecId.Dvvideo, 0x71687664), new(CodecId.Dvvideo, 0x70687664), new(CodecId.Dvvideo, 0x31687664), new(CodecId.Dvvideo, 0x32687664),
        new(CodecId.Dvvideo, 0x34687664), new(CodecId.Dvvideo, 0x35687664), new(CodecId.Dvvideo, 0x36687664), new(CodecId.Dvvideo, 0x33687664),
        new(CodecId.Vp3, 0x31335056), new(CodecId.Rpza, 0x617a7072), new(CodecId.Cinepak, 0x64697663), new(CodecId._8bps, 0x53504238), new(CodecId.Smc, 0x20636d73),
        new(CodecId.Qtrle, 0x20656c72), new(CodecId.Sgirle, 0x31656c72), new(CodecId.Msrle, 0x454c5257), new(CodecId.Qdraw, 0x77726471), new(CodecId.Cdtoons, 0x6b426b51),
        new(CodecId.Rawvideo, 0x57415257), new(CodecId.Vvc, 0x31637676), new(CodecId.Vvc, 0x31697676), new(CodecId.Hevc, 0x31766568), new(CodecId.Hevc, 0x31637668),
        new(CodecId.Hevc, 0x65687664), new(CodecId.H264, 0x31637661), new(CodecId.H264, 0x32637661), new(CodecId.H264, 0x33637661), new(CodecId.H264, 0x34637661),
        new(CodecId.H264, 0x70356961), new(CodecId.H264, 0x71356961), new(CodecId.H264, 0x32356961), new(CodecId.H264, 0x33356961), new(CodecId.H264, 0x35356961),
        new(CodecId.H264, 0x36356961), new(CodecId.H264, 0x70316961), new(CodecId.H264, 0x71316961), new(CodecId.H264, 0x32316961), new(CodecId.H264, 0x33316961),
        new(CodecId.H264, 0x35316961), new(CodecId.H264, 0x36316961), new(CodecId.H264, 0x6e695641), new(CodecId.H264, 0x78766961), new(CodecId.H264, 0x34367672),
        new(CodecId.H264, 0x676c6178), new(CodecId.H264, 0x676c7661), new(CodecId.H264, 0x31617664), new(CodecId.H264, 0x76617664), new(CodecId.Evc, 0x31637665),
        new(CodecId.Vp8, 0x38307076), new(CodecId.Vp9, 0x39307076), new(CodecId.Av1, 0x31307661), new(CodecId.Av1, 0x31766164), new(CodecId.Mpeg1video, 0x2076316d),
        new(CodecId.Mpeg1video, 0x3176316d), new(CodecId.Mpeg1video, 0x6765706d), new(CodecId.Mpeg1video, 0x7631706d), new(CodecId.Mpeg2video, 0x3176326d),
        new(CodecId.Mpeg2video, 0x31766468), new(CodecId.Mpeg2video, 0x32766468), new(CodecId.Mpeg2video, 0x33766468), new(CodecId.Mpeg2video, 0x34766468),
        new(CodecId.Mpeg2video, 0x35766468), new(CodecId.Mpeg2video, 0x36766468), new(CodecId.Mpeg2video, 0x37766468), new(CodecId.Mpeg2video, 0x38766468),
        new(CodecId.Mpeg2video, 0x39766468), new(CodecId.Mpeg2video, 0x61766468), new(CodecId.Mpeg2video, 0x6e35786d), new(CodecId.Mpeg2video, 0x7035786d),
        new(CodecId.Mpeg2video, 0x6e34786d), new(CodecId.Mpeg2video, 0x7034786d), new(CodecId.Mpeg2video, 0x6e33786d), new(CodecId.Mpeg2video, 0x7033786d),
        new(CodecId.Mpeg2video, 0x31356478), new(CodecId.Mpeg2video, 0x34356478), new(CodecId.Mpeg2video, 0x35356478), new(CodecId.Mpeg2video, 0x39356478),
        new(CodecId.Mpeg2video, 0x61356478), new(CodecId.Mpeg2video, 0x62356478), new(CodecId.Mpeg2video, 0x63356478), new(CodecId.Mpeg2video, 0x64356478),
        new(CodecId.Mpeg2video, 0x65356478), new(CodecId.Mpeg2video, 0x66356478), new(CodecId.Mpeg2video, 0x31766478), new(CodecId.Mpeg2video, 0x32766478),
        new(CodecId.Mpeg2video, 0x33766478), new(CodecId.Mpeg2video, 0x34766478), new(CodecId.Mpeg2video, 0x35766478), new(CodecId.Mpeg2video, 0x36766478),
        new(CodecId.Mpeg2video, 0x37766478), new(CodecId.Mpeg2video, 0x38766478), new(CodecId.Mpeg2video, 0x39766478), new(CodecId.Mpeg2video, 0x61766478),
        new(CodecId.Mpeg2video, 0x62766478), new(CodecId.Mpeg2video, 0x63766478), new(CodecId.Mpeg2video, 0x64766478), new(CodecId.Mpeg2video, 0x65766478),
        new(CodecId.Mpeg2video, 0x66766478), new(CodecId.Mpeg2video, 0x64686478), new(CodecId.Mpeg2video, 0x32686478), new(CodecId.Mpeg2video, 0x706d5641),
        new(CodecId.Mpeg2video, 0x7632706d), new(CodecId.Jpeg2000, 0x32706a6d), new(CodecId.Targa, 0x20616774), new(CodecId.Tiff, 0x66666974),
        new(CodecId.Gif, 0x20666967), new(CodecId.Png, 0x20676e70), new(CodecId.Png, 0x20474e4d), new(CodecId.Vc1, 0x312d6376), new(CodecId.Cavs, 0x32737661),
        new(CodecId.Dirac, 0x63617264), new(CodecId.Dnxhd, 0x6e645641), new(CodecId.Dnxhd, 0x68645641), new(CodecId.H263, 0x33363248), new(CodecId.Msmpeg4v3, 0x44564933),
        new(CodecId.Rawvideo, 0x78315641), new(CodecId.Rawvideo, 0x70755641), new(CodecId.Sgi, 0x20696773), new(CodecId.Dpx, 0x20787064), new(CodecId.Exr, 0x20727865),
        new(CodecId.Prores, 0x68637061), new(CodecId.Prores, 0x6e637061), new(CodecId.Prores, 0x73637061), new(CodecId.Prores, 0x6f637061),
        new(CodecId.Prores, 0x68347061), new(CodecId.Prores, 0x78347061), new(CodecId.Prores_raw, 0x6e727061), new(CodecId.Prores_raw, 0x68727061),
        new(CodecId.Flic, 0x63696c66), new(CodecId.Aic, 0x646f6369), new(CodecId.Hap, 0x31706148), new(CodecId.Hap, 0x35706148), new(CodecId.Hap, 0x59706148),
        new(CodecId.Hap, 0x41706148), new(CodecId.Hap, 0x4d706148), new(CodecId.Dxv, 0x33445844), new(CodecId.Dxv, 0x49445844), new(CodecId.Magicyuv, 0x3052304d),
        new(CodecId.Magicyuv, 0x4152304d), new(CodecId.Magicyuv, 0x4752304d), new(CodecId.Magicyuv, 0x3059304d), new(CodecId.Magicyuv, 0x3259304d),
        new(CodecId.Magicyuv, 0x3459304d), new(CodecId.Magicyuv, 0x4752384d), new(CodecId.Magicyuv, 0x4152384d), new(CodecId.Magicyuv, 0x3047384d),
        new(CodecId.Magicyuv, 0x3059384d), new(CodecId.Magicyuv, 0x3259384d), new(CodecId.Magicyuv, 0x3459384d), new(CodecId.Magicyuv, 0x4159384d),
        new(CodecId.Magicyuv, 0x4152324d), new(CodecId.Magicyuv, 0x4752324d), new(CodecId.Magicyuv, 0x4152344d), new(CodecId.Magicyuv, 0x4752344d),
        new(CodecId.Sheervideo, 0x30726853), new(CodecId.Sheervideo, 0x31726853), new(CodecId.Sheervideo, 0x32726853), new(CodecId.Sheervideo, 0x33726853),
        new(CodecId.Sheervideo, 0x34726853), new(CodecId.Sheervideo, 0x35726853), new(CodecId.Sheervideo, 0x36726853), new(CodecId.Sheervideo, 0x37726853),
        new(CodecId.Pixlet, 0x746c7870), new(CodecId.Notchlc, 0x636c636e), new(CodecId.Rawvideo, 0x52474742), new(CodecId.Media100, 0x4e313036),
        new(CodecId.Media100, 0x50313036), new(CodecId.Media100, 0x746e7464), new(CodecId.Media100, 0x544e7464), new(CodecId.Media100, 0x61707464),
        new(CodecId.Media100, 0x41507464), new(CodecId.Cfhd, 0x44484643), new(CodecId.Lcevc, 0x3163766c), new(CodecId.Avs3, 0x33737661), new(CodecId.Apv, 0x31767061),
    ];

    /// <summary>The mov table, then ff_codec_bmp_tags_unofficial.</summary>
    public static CodecId MovOrUnofficial(uint tag)
    {
        var id = RiffTags.GetId(s_movVideo, tag);
        return id != CodecId.None ? id : RiffTags.GetId(RiffTags.VideoUnofficial, tag);
    }
}
