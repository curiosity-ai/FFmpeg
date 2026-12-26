// Port of libavcodec/mpeg4audio.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Aac;

/// <summary>enum AudioObjectType.</summary>
public enum AudioObjectType
{
    Null = 0, AacMain = 1, AacLc = 2, AacSsr = 3, AacLtp = 4, Sbr = 5, AacScalable = 6, TwinVq = 7, Celp = 8, Hvxc = 9,
    Ttsi = 12, MainSynth = 13, WaveSynth = 14, Midi = 15, Safx = 16, ErAacLc = 17, ErAacLtp = 19, ErAacScalable = 20,
    ErTwinVq = 21, ErBsac = 22, ErAacLd = 23, ErCelp = 24, ErHvxc = 25, ErHiln = 26, ErParam = 27, Ssc = 28, Ps = 29,
    Surround = 30, Escape = 31, L1 = 32, L2 = 33, L3 = 34, Dst = 35, Als = 36, Sls = 37, SlsNonCore = 38, ErAacEld = 39,
    SmrSimple = 40, SmrMain = 41, Usac = 42, Saoc = 43, LdSurround = 44,
}

/// <summary>MPEG4AudioConfig: a parsed AudioSpecificConfig (the extradata of AAC, ALS and MP3-on-MP4 streams).</summary>
public struct Mpeg4AudioConfig
{
    public AudioObjectType ObjectType;
    public int SamplingIndex, SampleRate, ChannelConfig;
    /// <summary>-1 implicit, 0 absent, 1 present.</summary>
    public int Sbr;
    public AudioObjectType ExtObjectType;
    public int ExtSamplingIndex, ExtSampleRate, ExtChannelConfig;
    /// <summary>Channel count implied by the channel configuration; 0 when a program configuration element follows.</summary>
    public int Channels;
    /// <summary>-1 implicit, 0 absent, 1 present.</summary>
    public int Ps;
    public bool FrameLengthShort;
    /// <summary>Samples per frame. For ELD with LD-SBR, counted at ExtSampleRate.</summary>
    public int FrameLength;
    /// <summary>Bit position of the codec specific part (GASpecificConfig, ...) in the parsed data.</summary>
    public int SpecificOffset;

    /// <summary>ff_mpeg4audio_sample_rates.</summary>
    public static ReadOnlySpan<int> SampleRates => [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350, 0, 0, 0];
    /// <summary>ff_mpeg4audio_channels.</summary>
    public static ReadOnlySpan<byte> ChannelCounts => [0, 1, 2, 3, 4, 5, 6, 8, 0, 0, 0, 7, 8, 24, 8];

    /// <summary>avpriv_mpeg4audio_get_config2. Returns false for invalid data.</summary>
    /// <param name="extraData">AudioSpecificConfig bytes.</param>
    /// <param name="syncExtension">Look for a backward compatible SBR/PS extension after the configuration.</param>
    public static bool TryParse(ReadOnlySpan<byte> extraData, bool syncExtension, out Mpeg4AudioConfig config)
    {
        config = default;
        if (extraData.IsEmpty) return false;
        var br = new BitReader(extraData);
        return config.Read(ref br, syncExtension) >= 0;
    }

    private static AudioObjectType ReadObjectType(ref BitReader br)
    {
        uint t = br.Read(5);
        return (AudioObjectType)(t == (uint)AudioObjectType.Escape ? 32 + br.Read(6) : t);
    }

    private static int ReadSampleRate(ref BitReader br, out int index)
    {
        index = (int)br.Read(4);
        return index == 15 ? (int)br.Read(24) : SampleRates[index];
    }

    /// <summary>ff_mpeg4audio_get_config_gb: returns the size in bits up to the codec specific configuration, or -1.</summary>
    internal int Read(ref BitReader br, bool syncExtension)
    {
        int start = br.Position;
        ObjectType = ReadObjectType(ref br);
        SampleRate = ReadSampleRate(ref br, out SamplingIndex);
        ChannelConfig = (int)br.Read(4);
        if (ChannelConfig >= ChannelCounts.Length) return -1;
        Channels = ChannelCounts[ChannelConfig];
        Sbr = Ps = -1;
        // check for W6132 Annex YYYY draft MP3onMP4
        if (ObjectType == AudioObjectType.Sbr || ObjectType == AudioObjectType.Ps && !((br.Peek(3) & 3) != 0 && (br.Peek(9) & 0x3F) == 0))
        {
            if (ObjectType == AudioObjectType.Ps) Ps = 1;
            ExtObjectType = AudioObjectType.Sbr;
            Sbr = 1;
            ExtSampleRate = ReadSampleRate(ref br, out ExtSamplingIndex);
            ObjectType = ReadObjectType(ref br);
            if (ObjectType == AudioObjectType.ErBsac) ExtChannelConfig = (int)br.Read(4);
        }
        else
        {
            ExtObjectType = AudioObjectType.Null;
            ExtSampleRate = 0;
        }
        int specific = br.Position;
        switch (ObjectType)
        {
            case AudioObjectType.Als:
                br.Skip(5);
                if (br.Peek(24) != 0x414C53) br.Skip(24);
                specific = br.Position;
                if (br.BitsLeft < 112 || br.Read(32) != 0x414C5300) return -1;
                // override the channel configuration and sample rate, which are buggy in old ALS conformance files
                SampleRate = (int)br.Read(32);
                if (SampleRate <= 0) return -1;
                br.Skip(32);
                ChannelConfig = 0;
                Channels = (int)br.Read(16) + 1;
                break;
            case AudioObjectType.AacMain or AudioObjectType.AacLc or AudioObjectType.AacSsr or AudioObjectType.AacLtp or AudioObjectType.ErAacLc:
                FrameLengthShort = br.ReadBit();
                FrameLength = FrameLengthShort ? 960 : 1024;
                break;
            case AudioObjectType.ErAacLd:
                FrameLengthShort = br.ReadBit();
                FrameLength = FrameLengthShort ? 480 : 512;
                break;
            case AudioObjectType.ErAacEld:
                if (br.BitsLeft < 5) return -1;
                FrameLengthShort = br.ReadBit();
                FrameLength = FrameLengthShort ? 480 : 512;
                br.Skip(3); // resilience flags
                Sbr = br.ReadBit1();
                if (Sbr != 0)
                {
                    if (br.BitsLeft < 1) return -1;
                    int dual = br.ReadBit1();
                    ExtObjectType = AudioObjectType.Sbr;
                    ExtSampleRate = SampleRate << dual;
                    FrameLength <<= dual;
                }
                break;
            case AudioObjectType.Usac:
                if (br.Read(5) == 0x1f) br.Skip(24); // usacSamplingFrequency
                uint idx = br.Read(3);
                FrameLengthShort = idx is 0 or 2;
                int length = FrameLengthShort ? 768 : 1024;
                FrameLength = idx switch { 2 => length * 8 / 3, 3 => length * 2, 4 => length * 4, _ => length };
                break;
        }

        if (ExtObjectType != AudioObjectType.Sbr && ObjectType != AudioObjectType.ErAacEld && syncExtension)
        {
            while (br.BitsLeft > 15)
            {
                if (br.Peek(11) != 0x2b7)
                {
                    br.Skip(1);
                    continue;
                }
                br.Skip(11);
                ExtObjectType = ReadObjectType(ref br);
                if (ExtObjectType == AudioObjectType.Sbr && (Sbr = br.ReadBit1()) == 1)
                {
                    ExtSampleRate = ReadSampleRate(ref br, out ExtSamplingIndex);
                    if (ExtSampleRate == SampleRate) Sbr = -1;
                }
                if (br.BitsLeft > 11 && br.Read(11) == 0x548) Ps = br.ReadBit1();
                break;
            }
        }
        if (Sbr == 0) Ps = 0; // PS requires SBR
        // limit implicit PS to the HE-AACv2 profile
        if (Ps == -1 && ObjectType != AudioObjectType.AacLc || (Channels & ~1) != 0) Ps = 0;
        return SpecificOffset = specific - start;
    }
}
