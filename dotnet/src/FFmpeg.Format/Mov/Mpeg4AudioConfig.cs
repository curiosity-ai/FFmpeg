// Port of libavcodec/mpeg4audio.c (LGPL-2.1-or-later).
using FFmpeg.Codec;
using FFmpeg.Util;

namespace FFmpeg.Format.Mov;

/// <summary>MPEG4AudioConfig: the AudioSpecificConfig fields the containers need.</summary>
internal struct Mpeg4AudioConfig
{
    internal const int AacMain = 1, AacLc = 2, AacSsr = 3, AacLtp = 4, Sbr = 5, ErAacLc = 17, ErBsac = 22, ErAacLd = 23, Ps = 29, L1 = 32, L2 = 33, L3 = 34,
        Als = 36, ErAacEld = 39, Usac = 42;

    public int ObjectType, SamplingIndex, SampleRate, ChanConfig, SbrFlag, ExtObjectType, ExtSamplingIndex, ExtSampleRate, ExtChanConfig, Channels, PsFlag,
        FrameLengthShort, FrameLength;

    private static ReadOnlySpan<byte> ChannelCounts => [0, 1, 2, 3, 4, 5, 6, 8, 0, 0, 0, 7, 8, 24, 8];
    internal static ReadOnlySpan<int> SampleRates => [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350, 0, 0, 0];

    private static int ReadObjectType(ref BitReader gb)
    {
        int t = (int)gb.Read(5);
        return t == 31 ? 32 + (int)gb.Read(6) : t;
    }

    private static int ReadSampleRate(ref BitReader gb, out int index)
    {
        index = (int)gb.Read(4);
        return index == 15 ? (int)gb.Read(24) : SampleRates[index];
    }

    /// <summary>avpriv_mpeg4audio_get_config2. Returns the bit position of the object type specific configuration.</summary>
    public static int Parse(ReadOnlySpan<byte> data, bool syncExtension, out Mpeg4AudioConfig c)
    {
        c = default;
        if (data.IsEmpty) throw FFmpegException.InvalidData("empty AudioSpecificConfig");
        var gb = new BitReader(data);
        c.ObjectType = ReadObjectType(ref gb);
        c.SampleRate = ReadSampleRate(ref gb, out c.SamplingIndex);
        c.ChanConfig = (int)gb.Read(4);
        if (c.ChanConfig >= ChannelCounts.Length) throw FFmpegException.InvalidData($"Invalid chan_config {c.ChanConfig}");
        c.Channels = ChannelCounts[c.ChanConfig];
        c.SbrFlag = c.PsFlag = -1;
        if (c.ObjectType == Sbr || c.ObjectType == Ps && !((gb.Peek(3) & 3) != 0 && (gb.Peek(9) & 0x3F) == 0))
        {
            if (c.ObjectType == Ps) c.PsFlag = 1;
            c.ExtObjectType = Sbr;
            c.SbrFlag = 1;
            c.ExtSampleRate = ReadSampleRate(ref gb, out c.ExtSamplingIndex);
            c.ObjectType = ReadObjectType(ref gb);
            if (c.ObjectType == ErBsac) c.ExtChanConfig = (int)gb.Read(4);
        }
        int specific = gb.Position;
        if (c.ObjectType == Als)
        {
            gb.Skip(5);
            if (gb.Peek(24) != ('A' << 16 | 'L' << 8 | 'S')) gb.Skip(24);
            specific = gb.Position;
            if (gb.BitsLeft < 112 || gb.Read(32) != 0x414C5300) throw FFmpegException.InvalidData("invalid ALS configuration");
            c.SampleRate = (int)gb.Read(32);
            if (c.SampleRate <= 0) throw FFmpegException.InvalidData($"Invalid sample rate {c.SampleRate}");
            gb.Skip(32);
            c.ChanConfig = 0;
            c.Channels = (int)gb.Read(16) + 1;
        }
        switch (c.ObjectType)
        {
            case AacMain or AacLc or AacSsr or AacLtp or ErAacLc:
                c.FrameLengthShort = gb.ReadBit1();
                c.FrameLength = c.FrameLengthShort != 0 ? 960 : 1024;
                break;
            case ErAacLd:
                c.FrameLengthShort = gb.ReadBit1();
                c.FrameLength = c.FrameLengthShort != 0 ? 480 : 512;
                break;
            case ErAacEld:
                if (gb.BitsLeft < 5) throw FFmpegException.InvalidData("truncated ELD configuration");
                c.FrameLengthShort = gb.ReadBit1();
                c.FrameLength = c.FrameLengthShort != 0 ? 480 : 512;
                gb.Skip(3);
                c.SbrFlag = gb.ReadBit1();
                if (c.SbrFlag != 0)
                {
                    if (gb.BitsLeft < 1) throw FFmpegException.InvalidData("truncated ELD configuration");
                    int dual = gb.ReadBit1();
                    c.ExtObjectType = Sbr;
                    c.ExtSampleRate = c.SampleRate << dual;
                    c.FrameLength <<= dual;
                }
                break;
            case Usac:
                if (gb.Read(5) == 0x1f) gb.Skip(24);
                int idx = (int)gb.Read(3);
                c.FrameLengthShort = idx is 0 or 2 ? 1 : 0;
                int len = c.FrameLengthShort != 0 ? 768 : 1024;
                c.FrameLength = idx switch { 2 => len * 8 / 3, 3 => len * 2, 4 => len * 4, _ => len };
                break;
        }
        if (c.ExtObjectType != Sbr && c.ObjectType != ErAacEld && syncExtension)
            while (gb.BitsLeft > 15)
            {
                if (gb.Peek(11) != 0x2b7) { gb.Skip(1); continue; }
                gb.Skip(11);
                c.ExtObjectType = ReadObjectType(ref gb);
                if (c.ExtObjectType == Sbr && (c.SbrFlag = gb.ReadBit1()) == 1)
                {
                    c.ExtSampleRate = ReadSampleRate(ref gb, out c.ExtSamplingIndex);
                    if (c.ExtSampleRate == c.SampleRate) c.SbrFlag = -1;
                }
                if (gb.BitsLeft > 11 && gb.Read(11) == 0x548) c.PsFlag = gb.ReadBit1();
                break;
            }
        if (c.SbrFlag == 0) c.PsFlag = 0; // PS requires SBR
        if (c.PsFlag == -1 && c.ObjectType != AacLc || (c.Channels & ~1) != 0) c.PsFlag = 0;
        return specific;
    }

    /// <summary>ff_mov_audio_frame_length.</summary>
    public readonly int OutputFrameLength =>
        ObjectType != ErAacEld && ObjectType != Usac && SampleRate > 0 && ExtSampleRate > SampleRate
            ? (int)Math.Min(MathUtil.Rescale(FrameLength, ExtSampleRate, SampleRate), int.MaxValue) : FrameLength;
}
