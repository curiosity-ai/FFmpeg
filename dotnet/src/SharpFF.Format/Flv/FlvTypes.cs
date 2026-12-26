// Port of libavformat/flv.h (LGPL-2.1-or-later).
namespace SharpFF.Format.Flv;

internal static class FlvConst
{
    public const int HeaderHasVideo = 1, HeaderHasAudio = 4;
    public const int TagAudio = 8, TagVideo = 9, TagMeta = 0x12;

    public const int AudioChannelMask = 1, AudioSampleSizeMask = 2, AudioSampleRateMask = 0x0c, AudioCodecMask = 0xf0;
    public const int VideoCodecMask = 0x0f, VideoFrameTypeMask = 0x70, IsExHeader = 0x80;

    // audio codec ids, shifted into the flags byte
    public const int Pcm = 0, Adpcm = 0x10, Mp3 = 0x20, PcmLe = 0x30, Nellymoser16k = 0x40, Nellymoser8k = 0x50, Nellymoser = 0x60, PcmAlaw = 0x70,
        PcmMulaw = 0x80, AudioExHeader = 0x90, AacId = 0xa0, Speex = 0xb0;
    // video codec ids
    public const int H263 = 2, Screen = 3, Vp6 = 4, Vp6a = 5, Screen2 = 6, H264 = 7, RealH263 = 8, Mpeg4 = 9, XHevc = 12;

    public const int PacketSequenceStart = 0, PacketCodedFrames = 1, PacketCodedFramesX = 3, PacketMetadata = 4, PacketMultitrack = 6, PacketModEx = 7;
    public const int AudioPacketCodedFrames = 1, AudioPacketMultichannelConfig = 4, AudioPacketMultitrack = 5;
    public const int OrderUnspecified = 0, OrderNative = 1, OrderCustom = 2;
    public const int OneTrack = 0, ManyTracks = 0x10, ManyTracksManyCodecs = 0x20;
    public const int FrameKey = 0x10, FrameInter = 0x20, FrameDispInter = 0x30, FrameVideoInfoCmd = 0x50;

    /// <summary>AV_CHAN_LOW_FREQUENCY_2: channels 18..23 of FLV start here.</summary>
    public const int ChanLowFrequency2 = 35, ChanBottomFrontRight = 40, ChanTopBackRight = 17;

    // enhanced FLV codec fourccs (big-endian)
    public const uint FourAac = 0x6d703461, FourOpus = 0x4f707573, FourMp3 = 0x2e6d7033, FourFlac = 0x664c6143, FourAc3 = 0x61632d33, FourEac3 = 0x65632d33;
    public const uint FourVvc = 0x76766331, FourHevc = 0x68766331, FourAv1 = 0x61763031, FourVp9 = 0x76703039, FourAvc = 0x61766331;
}

internal static class Amf
{
    public const int Number = 0, Bool = 1, String = 2, Object = 3, Null = 5, Undefined = 6, MixedArray = 8, ObjectEnd = 9, Array = 10, Date = 11, Unsupported = 13;
}
