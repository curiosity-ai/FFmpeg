// Generated from libavformat/nut.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format.Riff;

namespace SharpFF.Format.Nut;

internal static partial class NutTables
{
    public static readonly CodecTag[] Subtitle =
    [
        new(CodecId.Text, 0x38465455), new(CodecId.Ass, 0x00415353), new(CodecId.Ass, 0x00535341), new(CodecId.Dvd_subtitle, 0x53445644), new(CodecId.Dvb_subtitle, 0x53425644),
        new(CodecId.Dvb_teletext, 0x54425644),
    ];
    public static readonly CodecTag[] Data =
    [
        new(CodecId.Text, 0x38465455),
    ];
    public static readonly CodecTag[] Video =
    [
        new(CodecId.Gif, 0x00464947), new(CodecId.Xface, 0x43414658), new(CodecId.Vp9, 0x30395056), new(CodecId.Hevc, 0x43564548), new(CodecId.Cpia, 0x41695043),
        new(CodecId.Rawvideo, 0x0F424752), new(CodecId.Rawvideo, 0x0F524742), new(CodecId.Rawvideo, 0x10424752), new(CodecId.Rawvideo, 0x10524742), new(CodecId.Rawvideo, 0x5247420F),
        new(CodecId.Rawvideo, 0x4247520F), new(CodecId.Rawvideo, 0x52474210), new(CodecId.Rawvideo, 0x42475210), new(CodecId.Rawvideo, 0x0C424752), new(CodecId.Rawvideo, 0x0C524742),
        new(CodecId.Rawvideo, 0x5247420C), new(CodecId.Rawvideo, 0x4247520C), new(CodecId.Rawvideo, 0x41424752), new(CodecId.Rawvideo, 0x00424752), new(CodecId.Rawvideo, 0x41524742),
        new(CodecId.Rawvideo, 0x00524742), new(CodecId.Rawvideo, 0x52474241), new(CodecId.Rawvideo, 0x52474200), new(CodecId.Rawvideo, 0x42475241), new(CodecId.Rawvideo, 0x42475200),
        new(CodecId.Rawvideo, 0x18424752), new(CodecId.Rawvideo, 0x18524742), new(CodecId.Rawvideo, 0x50313134), new(CodecId.Rawvideo, 0x50323234), new(CodecId.Rawvideo, 0x50323234),
        new(CodecId.Rawvideo, 0x50303434), new(CodecId.Rawvideo, 0x50303434), new(CodecId.Rawvideo, 0x50343434), new(CodecId.Rawvideo, 0x50343434), new(CodecId.Rawvideo, 0x30573142),
        new(CodecId.Rawvideo, 0x31573042), new(CodecId.Rawvideo, 0x08524742), new(CodecId.Rawvideo, 0x08424752), new(CodecId.Rawvideo, 0x04524742), new(CodecId.Rawvideo, 0x04424752),
        new(CodecId.Rawvideo, 0x59423442), new(CodecId.Rawvideo, 0x59423452), new(CodecId.Rawvideo, 0x30524742), new(CodecId.Rawvideo, 0x30424752), new(CodecId.Rawvideo, 0x52474230),
        new(CodecId.Rawvideo, 0x42475230), new(CodecId.Rawvideo, 0x40414252), new(CodecId.Rawvideo, 0x40415242), new(CodecId.Rawvideo, 0x41425240), new(CodecId.Rawvideo, 0x41524240),
        new(CodecId.Rawvideo, 0x090B3359), new(CodecId.Rawvideo, 0x59330B09), new(CodecId.Rawvideo, 0x090A3359), new(CodecId.Rawvideo, 0x59330A09), new(CodecId.Rawvideo, 0x09003359),
        new(CodecId.Rawvideo, 0x59330009), new(CodecId.Rawvideo, 0x0A0B3359), new(CodecId.Rawvideo, 0x59330B0A), new(CodecId.Rawvideo, 0x0A0A3359), new(CodecId.Rawvideo, 0x59330A0A),
        new(CodecId.Rawvideo, 0x0A003359), new(CodecId.Rawvideo, 0x5933000A), new(CodecId.Rawvideo, 0x0C0B3359), new(CodecId.Rawvideo, 0x59330B0C), new(CodecId.Rawvideo, 0x0C0A3359),
        new(CodecId.Rawvideo, 0x59330A0C), new(CodecId.Rawvideo, 0x0C003359), new(CodecId.Rawvideo, 0x5933000C), new(CodecId.Rawvideo, 0x0E0B3359), new(CodecId.Rawvideo, 0x59330B0E),
        new(CodecId.Rawvideo, 0x0E0A3359), new(CodecId.Rawvideo, 0x59330A0E), new(CodecId.Rawvideo, 0x0E003359), new(CodecId.Rawvideo, 0x5933000E), new(CodecId.Rawvideo, 0x10003159),
        new(CodecId.Rawvideo, 0x59310010), new(CodecId.Rawvideo, 0x100B3359), new(CodecId.Rawvideo, 0x59330B10), new(CodecId.Rawvideo, 0x100A3359), new(CodecId.Rawvideo, 0x59330A10),
        new(CodecId.Rawvideo, 0x10003359), new(CodecId.Rawvideo, 0x59330010), new(CodecId.Rawvideo, 0x080B3459), new(CodecId.Rawvideo, 0x080A3459), new(CodecId.Rawvideo, 0x08003459),
        new(CodecId.Rawvideo, 0x08003259), new(CodecId.Rawvideo, 0x09003159), new(CodecId.Rawvideo, 0x59310009), new(CodecId.Rawvideo, 0x090B3459), new(CodecId.Rawvideo, 0x59340B09),
        new(CodecId.Rawvideo, 0x090A3459), new(CodecId.Rawvideo, 0x59340A09), new(CodecId.Rawvideo, 0x09003459), new(CodecId.Rawvideo, 0x59340009), new(CodecId.Rawvideo, 0x0A003159),
        new(CodecId.Rawvideo, 0x5931000A), new(CodecId.Rawvideo, 0x0A0B3459), new(CodecId.Rawvideo, 0x59340B0A), new(CodecId.Rawvideo, 0x0A0A3459), new(CodecId.Rawvideo, 0x59340A0A),
        new(CodecId.Rawvideo, 0x0A003459), new(CodecId.Rawvideo, 0x5934000A), new(CodecId.Rawvideo, 0x0C003459), new(CodecId.Rawvideo, 0x5934000C), new(CodecId.Rawvideo, 0x0C0A3459),
        new(CodecId.Rawvideo, 0x59340A0C), new(CodecId.Rawvideo, 0x0C003159), new(CodecId.Rawvideo, 0x5931000C), new(CodecId.Rawvideo, 0x10003159), new(CodecId.Rawvideo, 0x59310010),
        new(CodecId.Rawvideo, 0x100B3459), new(CodecId.Rawvideo, 0x59340B10), new(CodecId.Rawvideo, 0x100A3459), new(CodecId.Rawvideo, 0x59340A10), new(CodecId.Rawvideo, 0x10003459),
        new(CodecId.Rawvideo, 0x59340010), new(CodecId.Rawvideo, 0x0E003159), new(CodecId.Rawvideo, 0x5931000E), new(CodecId.Rawvideo, 0x08003347), new(CodecId.Rawvideo, 0x09003347),
        new(CodecId.Rawvideo, 0x47330009), new(CodecId.Rawvideo, 0x0A003347), new(CodecId.Rawvideo, 0x4733000A), new(CodecId.Rawvideo, 0x0C003347), new(CodecId.Rawvideo, 0x4733000C),
        new(CodecId.Rawvideo, 0x0E003347), new(CodecId.Rawvideo, 0x4733000E), new(CodecId.Rawvideo, 0x10003347), new(CodecId.Rawvideo, 0x47330010), new(CodecId.Rawvideo, 0x11003347),
        new(CodecId.Rawvideo, 0x47330011), new(CodecId.Rawvideo, 0x21003347), new(CodecId.Rawvideo, 0x47330021), new(CodecId.Rawvideo, 0x08003447), new(CodecId.Rawvideo, 0x0A003447),
        new(CodecId.Rawvideo, 0x4734000A), new(CodecId.Rawvideo, 0x0C003447), new(CodecId.Rawvideo, 0x4734000C), new(CodecId.Rawvideo, 0x0E003447), new(CodecId.Rawvideo, 0x4734000E),
        new(CodecId.Rawvideo, 0x10003447), new(CodecId.Rawvideo, 0x47340010), new(CodecId.Rawvideo, 0x11003447), new(CodecId.Rawvideo, 0x47340011), new(CodecId.Rawvideo, 0x21003447),
        new(CodecId.Rawvideo, 0x47340021), new(CodecId.Rawvideo, 0x245A5958), new(CodecId.Rawvideo, 0x58595A24), new(CodecId.Rawvideo, 0x084C4150), new(CodecId.Rawvideo, 0x084742BA),
        new(CodecId.Rawvideo, 0x104742BA), new(CodecId.Rawvideo, 0xBA424710), new(CodecId.Rawvideo, 0x084752BA), new(CodecId.Rawvideo, 0x104752BA), new(CodecId.Rawvideo, 0xBA524710),
        new(CodecId.Rawvideo, 0x084247BA), new(CodecId.Rawvideo, 0x104247BA), new(CodecId.Rawvideo, 0xBA474210), new(CodecId.Rawvideo, 0x085247BA), new(CodecId.Rawvideo, 0x105247BA),
        new(CodecId.Rawvideo, 0xBA475210),
    ];
    public static readonly CodecTag[] AudioExtra =
    [
        new(CodecId.Comfortnoise, 0x39383333), new(CodecId.Pcm_alaw, 0x57414C41), new(CodecId.Pcm_mulaw, 0x57414C55), new(CodecId.Mp3, 0x2033504D), new(CodecId.Opus, 0x7375704F), new(CodecId.Wavpack, 0x6B707677),
    ];
    public static readonly CodecTag[] Audio =
    [
        new(CodecId.Pcm_f32be, 0x50464420), new(CodecId.Pcm_f32le, 0x20444650), new(CodecId.Pcm_f64be, 0x50464440), new(CodecId.Pcm_f64le, 0x40444650), new(CodecId.Pcm_s16be, 0x50534410),
        new(CodecId.Pcm_s16le, 0x10445350), new(CodecId.Pcm_s24be, 0x50534418), new(CodecId.Pcm_s24le, 0x18445350), new(CodecId.Pcm_s32be, 0x50534420), new(CodecId.Pcm_s32le, 0x20445350),
        new(CodecId.Pcm_s64be, 0x50534440), new(CodecId.Pcm_s64le, 0x40445350), new(CodecId.Pcm_s8, 0x08445350), new(CodecId.Pcm_u16be, 0x50554410), new(CodecId.Pcm_u16le, 0x10445550),
        new(CodecId.Pcm_u24be, 0x50554418), new(CodecId.Pcm_u24le, 0x18445550), new(CodecId.Pcm_u32be, 0x50554420), new(CodecId.Pcm_u32le, 0x20445550), new(CodecId.Pcm_u8, 0x08445550),
        new(CodecId.Pcm_s8_planar, 0x08505350), new(CodecId.Pcm_s16be_planar, 0x50535010), new(CodecId.Pcm_s16le_planar, 0x10505350), new(CodecId.Pcm_s24le_planar, 0x18505350), new(CodecId.Pcm_s32le_planar, 0x20505350),
    ];
}
