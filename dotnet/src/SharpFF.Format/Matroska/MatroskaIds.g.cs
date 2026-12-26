// Port of libavformat/matroska.{c,h} (LGPL-2.1-or-later). Generated from the C headers.
using SharpFF.Codec;

namespace SharpFF.Format.Matroska;

/// <summary>EBML and Matroska element ids.</summary>
internal static class MkvId
{
    public const uint EbmlHeader = 0x1A45DFA3;
    public const uint EbmlEbmlversion = 0x4286;
    public const uint EbmlEbmlreadversion = 0x42F7;
    public const uint EbmlEbmlmaxidlength = 0x42F2;
    public const uint EbmlEbmlmaxsizelength = 0x42F3;
    public const uint EbmlDoctype = 0x4282;
    public const uint EbmlDoctypeversion = 0x4287;
    public const uint EbmlDoctypereadversion = 0x4285;
    public const uint EbmlVoid = 0xEC;
    public const uint EbmlCrc32 = 0xBF;
    public const uint Segment = 0x18538067;
    public const uint Info = 0x1549A966;
    public const uint Tracks = 0x1654AE6B;
    public const uint Cues = 0x1C53BB6B;
    public const uint Tags = 0x1254C367;
    public const uint Seekhead = 0x114D9B74;
    public const uint Attachments = 0x1941A469;
    public const uint Cluster = 0x1F43B675;
    public const uint Chapters = 0x1043A770;
    public const uint Timecodescale = 0x2AD7B1;
    public const uint Duration = 0x4489;
    public const uint Title = 0x7BA9;
    public const uint Writingapp = 0x5741;
    public const uint Muxingapp = 0x4D80;
    public const uint Dateutc = 0x4461;
    public const uint Segmentuid = 0x73A4;
    public const uint Trackentry = 0xAE;
    public const uint Tracknumber = 0xD7;
    public const uint Trackuid = 0x73C5;
    public const uint Tracktype = 0x83;
    public const uint Trackvideo = 0xE0;
    public const uint Trackaudio = 0xE1;
    public const uint Trackoperation = 0xE2;
    public const uint Trackcombineplanes = 0xE3;
    public const uint Trackplane = 0xE4;
    public const uint Trackplaneuid = 0xE5;
    public const uint Trackplanetype = 0xE6;
    public const uint Codecid = 0x86;
    public const uint Codecprivate = 0x63A2;
    public const uint Codecname = 0x258688;
    public const uint Codecinfourl = 0x3B4040;
    public const uint Codecdownloadurl = 0x26B240;
    public const uint Codecdecodeall = 0xAA;
    public const uint Codecdelay = 0x56AA;
    public const uint Seekpreroll = 0x56BB;
    public const uint Trackname = 0x536E;
    public const uint Tracklanguage = 0x22B59C;
    public const uint Trackflagenabled = 0xB9;
    public const uint Trackflagdefault = 0x88;
    public const uint Trackflagforced = 0x55AA;
    public const uint Trackflaghearingimpaired = 0x55AB;
    public const uint Trackflagvisualimpaired = 0x55AC;
    public const uint Trackflagtextdescriptions = 0x55AD;
    public const uint Trackflagoriginal = 0x55AE;
    public const uint Trackflagcommentary = 0x55AF;
    public const uint Trackflaglacing = 0x9C;
    public const uint Trackmincache = 0x6DE7;
    public const uint Trackmaxcache = 0x6DF8;
    public const uint Trackdefaultduration = 0x23E383;
    public const uint Trackcontentencodings = 0x6D80;
    public const uint Trackcontentencoding = 0x6240;
    public const uint Tracktimecodescale = 0x23314F;
    public const uint Trackmaxblkaddid = 0x55EE;
    public const uint Trackblkaddmapping = 0x41E4;
    public const uint Videoframerate = 0x2383E3;
    public const uint Videodisplaywidth = 0x54B0;
    public const uint Videodisplayheight = 0x54BA;
    public const uint Videopixelwidth = 0xB0;
    public const uint Videopixelheight = 0xBA;
    public const uint Videopixelcropb = 0x54AA;
    public const uint Videopixelcropt = 0x54BB;
    public const uint Videopixelcropl = 0x54CC;
    public const uint Videopixelcropr = 0x54DD;
    public const uint Videodisplayunit = 0x54B2;
    public const uint Videoflaginterlaced = 0x9A;
    public const uint Videofieldorder = 0x9D;
    public const uint Videostereomode = 0x53B8;
    public const uint Videoalphamode = 0x53C0;
    public const uint Videoaspectratio = 0x54B3;
    public const uint Videocolorspace = 0x2EB524;
    public const uint Videocolor = 0x55B0;
    public const uint Videocolormatrixcoeff = 0x55B1;
    public const uint Videocolorbitsperchannel = 0x55B2;
    public const uint Videocolorchromasubhorz = 0x55B3;
    public const uint Videocolorchromasubvert = 0x55B4;
    public const uint Videocolorcbsubhorz = 0x55B5;
    public const uint Videocolorcbsubvert = 0x55B6;
    public const uint Videocolorchromasitinghorz = 0x55B7;
    public const uint Videocolorchromasitingvert = 0x55B8;
    public const uint Videocolorrange = 0x55B9;
    public const uint Videocolortransfercharacteristics = 0x55BA;
    public const uint Videocolorprimaries = 0x55BB;
    public const uint Videocolormaxcll = 0x55BC;
    public const uint Videocolormaxfall = 0x55BD;
    public const uint Videocolormasteringmeta = 0x55D0;
    public const uint VideocolorRx = 0x55D1;
    public const uint VideocolorRy = 0x55D2;
    public const uint VideocolorGx = 0x55D3;
    public const uint VideocolorGy = 0x55D4;
    public const uint VideocolorBx = 0x55D5;
    public const uint VideocolorBy = 0x55D6;
    public const uint VideocolorWhitex = 0x55D7;
    public const uint VideocolorWhitey = 0x55D8;
    public const uint VideocolorLuminancemax = 0x55D9;
    public const uint VideocolorLuminancemin = 0x55DA;
    public const uint Videoprojection = 0x7670;
    public const uint Videoprojectiontype = 0x7671;
    public const uint Videoprojectionprivate = 0x7672;
    public const uint Videoprojectionposeyaw = 0x7673;
    public const uint Videoprojectionposepitch = 0x7674;
    public const uint Videoprojectionposeroll = 0x7675;
    public const uint Audiosamplingfreq = 0xB5;
    public const uint Audiooutsamplingfreq = 0x78B5;
    public const uint Audiobitdepth = 0x6264;
    public const uint Audiochannels = 0x9F;
    public const uint Encodingorder = 0x5031;
    public const uint Encodingscope = 0x5032;
    public const uint Encodingtype = 0x5033;
    public const uint Encodingcompression = 0x5034;
    public const uint Encodingcompalgo = 0x4254;
    public const uint Encodingcompsettings = 0x4255;
    public const uint Encodingencryption = 0x5035;
    public const uint Encodingencaessettings = 0x47E7;
    public const uint Encodingencalgo = 0x47E1;
    public const uint Encodingenckeyid = 0x47E2;
    public const uint Encodingsigalgo = 0x47E5;
    public const uint Encodingsighashalgo = 0x47E6;
    public const uint Encodingsigkeyid = 0x47E4;
    public const uint Encodingsignature = 0x47E3;
    public const uint Blkaddidvalue = 0x41F0;
    public const uint Blkaddidname = 0x41A4;
    public const uint Blkaddidtype = 0x41E7;
    public const uint Blkaddidextradata = 0x41ED;
    public const uint Pointentry = 0xBB;
    public const uint Cuetime = 0xB3;
    public const uint Cuetrackposition = 0xB7;
    public const uint Cuetrack = 0xF7;
    public const uint Cueclusterposition = 0xF1;
    public const uint Cuerelativeposition = 0xF0;
    public const uint Cueduration = 0xB2;
    public const uint Cueblocknumber = 0x5378;
    public const uint Tag = 0x7373;
    public const uint Simpletag = 0x67C8;
    public const uint Tagname = 0x45A3;
    public const uint Tagstring = 0x4487;
    public const uint Taglang = 0x447A;
    public const uint Tagdefault = 0x4484;
    public const uint TagdefaultBug = 0x44B4;
    public const uint Tagtargets = 0x63C0;
    public const uint TagtargetsType = 0x63CA;
    public const uint TagtargetsTypevalue = 0x68CA;
    public const uint TagtargetsTrackuid = 0x63C5;
    public const uint TagtargetsChapteruid = 0x63C4;
    public const uint TagtargetsAttachuid = 0x63C6;
    public const uint Seekentry = 0x4DBB;
    public const uint Seekid = 0x53AB;
    public const uint Seekposition = 0x53AC;
    public const uint Clustertimecode = 0xE7;
    public const uint Clusterposition = 0xA7;
    public const uint Clusterprevsize = 0xAB;
    public const uint Blockgroup = 0xA0;
    public const uint Blockadditions = 0x75A1;
    public const uint Blockmore = 0xA6;
    public const uint Blockaddid = 0xEE;
    public const uint Blockadditional = 0xA5;
    public const uint Simpleblock = 0xA3;
    public const uint Block = 0xA1;
    public const uint Blockduration = 0x9B;
    public const uint Blockreference = 0xFB;
    public const uint Codecstate = 0xA4;
    public const uint Discardpadding = 0x75A2;
    public const uint Attachedfile = 0x61A7;
    public const uint Filedesc = 0x467E;
    public const uint Filename = 0x466E;
    public const uint Filemimetype = 0x4660;
    public const uint Filedata = 0x465C;
    public const uint Fileuid = 0x46AE;
    public const uint Editionentry = 0x45B9;
    public const uint Chapteratom = 0xB6;
    public const uint Chaptertimestart = 0x91;
    public const uint Chaptertimeend = 0x92;
    public const uint Chapterdisplay = 0x80;
    public const uint Chapstring = 0x85;
    public const uint Chaplang = 0x437C;
    public const uint Chapcountry = 0x437E;
    public const uint Editionuid = 0x45BC;
    public const uint Editionflaghidden = 0x45BD;
    public const uint Editionflagdefault = 0x45DB;
    public const uint Editionflagordered = 0x45DD;
    public const uint Chapteruid = 0x73C4;
    public const uint Chapterflaghidden = 0x98;
    public const uint Chapterflagenabled = 0x4598;
    public const uint Chapterphysequiv = 0x63C3;
}

internal static class MkvCodecTags
{
    /// <summary>ff_mkv_codec_tags.</summary>
    internal static readonly (string Str, CodecId Id)[] Mkv =
    [
        ("A_AAC", CodecId.Aac),
        ("A_AC3", CodecId.Ac3),
        ("A_ALAC", CodecId.Alac),
        ("A_ATRAC/AT1", CodecId.Atrac1),
        ("A_DTS", CodecId.Dts),
        ("A_EAC3", CodecId.Eac3),
        ("A_FLAC", CodecId.Flac),
        ("A_MLP", CodecId.Mlp),
        ("A_MPEG/L2", CodecId.Mp2),
        ("A_MPEG/L1", CodecId.Mp1),
        ("A_MPEG/L3", CodecId.Mp3),
        ("A_OPUS", CodecId.Opus),
        ("A_OPUS/EXPERIMENTAL", CodecId.Opus),
        ("A_PCM/FLOAT/IEEE", CodecId.Pcm_f32le),
        ("A_PCM/FLOAT/IEEE", CodecId.Pcm_f64le),
        ("A_PCM/INT/BIG", CodecId.Pcm_s16be),
        ("A_PCM/INT/BIG", CodecId.Pcm_s24be),
        ("A_PCM/INT/BIG", CodecId.Pcm_s32be),
        ("A_PCM/INT/LIT", CodecId.Pcm_s16le),
        ("A_PCM/INT/LIT", CodecId.Pcm_s24le),
        ("A_PCM/INT/LIT", CodecId.Pcm_s32le),
        ("A_PCM/INT/LIT", CodecId.Pcm_u8),
        ("A_QUICKTIME/QDMC", CodecId.Qdmc),
        ("A_QUICKTIME/QDM2", CodecId.Qdm2),
        ("A_REAL/14_4", CodecId.Ra_144),
        ("A_REAL/28_8", CodecId.Ra_288),
        ("A_REAL/ATRC", CodecId.Atrac3),
        ("A_REAL/COOK", CodecId.Cook),
        ("A_REAL/SIPR", CodecId.Sipr),
        ("A_TRUEHD", CodecId.Truehd),
        ("A_TTA1", CodecId.Tta),
        ("A_VORBIS", CodecId.Vorbis),
        ("A_WAVPACK4", CodecId.Wavpack),
        ("D_WEBVTT/SUBTITLES", CodecId.Webvtt),
        ("D_WEBVTT/CAPTIONS", CodecId.Webvtt),
        ("D_WEBVTT/DESCRIPTIONS", CodecId.Webvtt),
        ("D_WEBVTT/METADATA", CodecId.Webvtt),
        ("S_TEXT/UTF8", CodecId.Subrip),
        ("S_TEXT/UTF8", CodecId.Text),
        ("S_TEXT/ASCII", CodecId.Text),
        ("S_TEXT/ASS", CodecId.Ass),
        ("S_TEXT/SSA", CodecId.Ass),
        ("S_ASS", CodecId.Ass),
        ("S_SSA", CodecId.Ass),
        ("S_VOBSUB", CodecId.Dvd_subtitle),
        ("S_DVBSUB", CodecId.Dvb_subtitle),
        ("S_HDMV/PGS", CodecId.Hdmv_pgs_subtitle),
        ("S_HDMV/TEXTST", CodecId.Hdmv_text_subtitle),
        ("S_ARIBSUB", CodecId.Arib_caption),
        ("V_AV1", CodecId.Av1),
        ("V_AVS2", CodecId.Avs2),
        ("V_AVS3", CodecId.Avs3),
        ("V_DIRAC", CodecId.Dirac),
        ("V_FFV1", CodecId.Ffv1),
        ("V_JPEG2000", CodecId.Jpeg2000),
        ("V_MJPEG", CodecId.Mjpeg),
        ("V_MPEG1", CodecId.Mpeg1video),
        ("V_MPEG2", CodecId.Mpeg2video),
        ("V_MPEG4/ISO/ASP", CodecId.Mpeg4),
        ("V_MPEG4/ISO/AP", CodecId.Mpeg4),
        ("V_MPEG4/ISO/SP", CodecId.Mpeg4),
        ("V_MPEG4/ISO/AVC", CodecId.H264),
        ("V_MPEGH/ISO/HEVC", CodecId.Hevc),
        ("V_MPEGI/ISO/VVC", CodecId.Vvc),
        ("V_MPEG4/MS/V3", CodecId.Msmpeg4v3),
        ("V_PRORES", CodecId.Prores),
        ("V_REAL/RV10", CodecId.Rv10),
        ("V_REAL/RV20", CodecId.Rv20),
        ("V_REAL/RV30", CodecId.Rv30),
        ("V_REAL/RV40", CodecId.Rv40),
        ("V_SNOW", CodecId.Snow),
        ("V_THEORA", CodecId.Theora),
        ("V_UNCOMPRESSED", CodecId.Rawvideo),
        ("V_VP8", CodecId.Vp8),
        ("V_VP9", CodecId.Vp9),
    ];
    /// <summary>ff_webm_codec_tags.</summary>
    internal static readonly (string Str, CodecId Id)[] WebM =
    [
        ("V_VP8", CodecId.Vp8),
        ("V_VP9", CodecId.Vp9),
        ("V_AV1", CodecId.Av1),
        ("A_VORBIS", CodecId.Vorbis),
        ("A_OPUS", CodecId.Opus),
        ("D_WEBVTT/SUBTITLES", CodecId.Webvtt),
        ("D_WEBVTT/CAPTIONS", CodecId.Webvtt),
        ("D_WEBVTT/DESCRIPTIONS", CodecId.Webvtt),
        ("D_WEBVTT/METADATA", CodecId.Webvtt),
    ];

    /// <summary>ff_matroska_video_stereo_mode.</summary>
    internal static readonly string[] StereoModes =
    [
        "mono", "left_right", "bottom_top", "top_bottom", "checkerboard_rl", "checkerboard_lr", "row_interleaved_rl", "row_interleaved_lr",
        "col_interleaved_rl", "col_interleaved_lr", "anaglyph_cyan_red", "right_left", "anaglyph_green_magenta", "block_lr", "block_rl",
    ];

    /// <summary>ff_mkv_metadata_conv.</summary>
    internal static readonly (string Native, string Generic)[] MetadataConv = [("LEAD_PERFORMER", "performer"), ("PART_NUMBER", "track")];

    /// <summary>STEREOMODE_STEREO3D_MAPPING: AVStereo3D type (-1: none) and inversion, divisors of the display size, allowed in WebM.</summary>
    internal static readonly (sbyte Type, bool Invert, bool HalfWidth, bool HalfHeight, bool WebM)[] Stereo3D =
    [
        (0, false, false, false, true), (1, false, true, false, true), (2, true, false, true, true), (2, false, false, true, true),
        (4, true, false, false, false), (4, false, false, false, false), (6, true, false, true, false), (6, false, false, true, false),
        (7, true, true, false, false), (7, false, true, false, false), (-1, false, false, false, false), (1, true, true, false, true),
        (-1, false, false, false, false), (3, false, false, false, false), (3, true, false, false, false),
    ];
}
