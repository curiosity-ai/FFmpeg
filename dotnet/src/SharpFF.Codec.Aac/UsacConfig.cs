// Port of the configuration parts of libavcodec/aac/aacdec_usac.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Aac;

internal enum UsacElementType { Sce, Cpe, Lfe, Ext }

/// <summary>Default SBR header of an element.</summary>
internal record struct UsacSbrHeader(int StartFreq, int StopFreq, int FreqScale, int AlterScale, int NoiseBands, int LimiterBands, int LimiterGains, bool Interpolate, bool SmoothingMode);

/// <summary>AACUsacElemConfig.</summary>
internal struct UsacElement
{
    public UsacElementType Type;
    public bool NoiseFill, TimeWarp, ExtFragments;
    public UsacSbrHeader Sbr;
    public uint ExtDefaultLength;
}

/// <summary>AACUSACConfig.</summary>
internal sealed class UsacConfig
{
    public bool Sbr;
    public int FrameLength;
    public UsacElement[] Elements = [];
    /// <summary>Raw bsMethodValue of the program or anchor loudness measurement, or -1.</summary>
    public int LoudnessMethodValue = -1;
}

internal sealed partial class AacDecoder
{
    private static uint ReadEscaped(ref BitReader br, int bits1, int bits2, int bits3)
    {
        uint v = br.Read(bits1);
        if (v < (1u << bits1) - 1) return v;
        uint v2 = br.Read(bits2);
        v += v2;
        if (bits3 != 0 && v2 == (1u << bits2) - 1) v += br.Read(bits3);
        return v;
    }

    /// <summary>
    /// ISO/IEC 23003-4, Table 58/60: loudnessInfo(). Returns the value of the first program or anchor loudness measurement that
    /// describes the unprocessed signal: no downmix, DRC or EQ set.
    /// </summary>
    private static int ReadLoudnessInfo(ref BitReader br, bool v1)
    {
        bool plain = br.Read(6) == 0; // drcSetId
        if (v1) plain &= br.Read(6) == 0; // eqSetId
        plain &= br.Read(7) == 0; // downmixId
        if (br.ReadBit()) br.Skip(12); // samplePeakLevel
        if (br.ReadBit()) br.Skip(12 + 4 + 2); // truePeakLevel, measurement, reliability
        int result = -1;
        for (int i = (int)br.Read(4); i > 0; i--)
        {
            int method = (int)br.Read(4), value = (int)br.Read(method switch { 7 => 5, 8 => 2, _ => 8 });
            br.Skip(4 + 2); // measurement system, reliability
            if (result < 0 && plain && method is 1 or 2) result = value;
        }
        return result;
    }

    private static int ReadLoudnessInfos(ref BitReader br, bool v1)
    {
        int albums = (int)br.Read(6), infos = (int)br.Read(6), result = -1;
        for (int i = 0; i < albums; i++) ReadLoudnessInfo(ref br, v1);
        for (int i = 0; i < infos; i++)
        {
            int value = ReadLoudnessInfo(ref br, v1);
            if (result < 0) result = value;
        }
        return result;
    }

    /// <summary>decode_loudness_set</summary>
    private static int ReadLoudnessSet(ref BitReader br)
    {
        int result = ReadLoudnessInfos(ref br, false);
        if (!br.ReadBit()) return result; // loudnessInfoSetExtPresent
        while (br.Read(4) is var type and not 0)
        {
            if (br.BitsLeft <= 0) throw Overread();
            int sizeBits = (int)br.Read(4) + 4;
            long left = br.Read(sizeBits) + 1L;
            int start = br.Position;
            if (type == 1)
            {
                int value = ReadLoudnessInfos(ref br, true);
                if (result < 0) result = value;
            }
            left -= br.Position - start;
            if (left < 0 || left > br.BitsLeft) throw SharpFFException.InvalidData("invalid loudness extension size");
            br.Skip((int)left);
        }
        return result;
    }

    /// <summary>decode_usac_sbr_data</summary>
    private static UsacSbrHeader ReadUsacSbr(ref BitReader br)
    {
        if (br.Read(3) != 0) throw SharpFFException.NotSupported("AAC USAC eSBR"); // harmonicSBR, bs_interTes, bs_pvc
        UsacSbrHeader h = new((int)br.Read(4), (int)br.Read(4), 2, 1, 2, 2, 2, true, true);
        bool extra1 = br.ReadBit(), extra2 = br.ReadBit();
        if (extra1) h = h with { FreqScale = (int)br.Read(2), AlterScale = br.ReadBit1(), NoiseBands = (int)br.Read(2) };
        if (extra2) h = h with { LimiterBands = (int)br.Read(2), LimiterGains = (int)br.Read(2), Interpolate = br.ReadBit(), SmoothingMode = br.ReadBit() };
        return h;
    }

    /// <summary>UsacChannelConfig(): the declared speakers must be in the native order.</summary>
    private static int ReadUsacChannels(ref BitReader br)
    {
        // ISO/IEC 23003-3, Table 74 (bsOutputChannelPos) as native channel numbers
        ReadOnlySpan<byte> positions =
        [
            0, 1, 2, 3, 9, 10, 6, 7, 4, 5, 8, 33, 34, 41, 42, 31, 32, 12, 14, 13, 15, 17, 16, 36, 37, 11, 35, 39, 40, 38, 43, 44,
        ];
        uint channels = ReadEscaped(ref br, 5, 8, 16);
        if (channels is 0 or > 64) throw SharpFFException.InvalidData("invalid USAC channel count");
        int last = -1;
        for (uint i = 0; i < channels; i++)
        {
            int position = positions[(int)br.Read(5)];
            if (position <= last) throw SharpFFException.NotSupported("USAC channel order");
            last = position;
        }
        return (int)channels;
    }

    /// <summary>ff_aac_usac_config_decode: UsacConfig(); always applied to the live configuration.</summary>
    private void ReadUsacConfig(OutputConfiguration oc, ref BitReader br)
    {
        ref var m4 = ref oc.M4;
        var usac = oc.Usac = new();
        int index = (int)br.Read(5), rate = index == 31 ? (int)br.Read(24) : UsacTables.SampleRates[index];
        if (rate <= 0) throw SharpFFException.InvalidData("invalid USAC sample rate");
        int lengthIndex = (int)br.Read(3); // coreSbrFrameLengthIndex
        if (lengthIndex is 2 or 4) throw SharpFFException.NotSupported("USAC SBR with a ratio other than 2:1");
        m4.FrameLengthShort = lengthIndex == 0;
        usac.FrameLength = lengthIndex == 0 ? 768 : 1024;
        usac.Sbr = lengthIndex == 3;
        Par.SampleRate = m4.ExtSampleRate = rate;
        m4.SampleRate = usac.Sbr ? rate / 2 : rate;
        m4.SamplingIndex = AacCommon.SampleRateIndex(m4.SampleRate);
        m4.Sbr = usac.Sbr ? 1 : 0;
        m4.Ps = m4.ChannelConfig = 0;

        Span<LayoutTag> map = stackalloc LayoutTag[AacCommon.MaxElementId], expected = stackalloc LayoutTag[AacCommon.MaxElementId];
        int config = (int)br.Read(5), channels = 0, expectedCount = -1;
        if (config == 0) channels = ReadUsacChannels(ref br);
        else
        {
            expectedCount = AacLayout.DefaultConfig(expected, config, _strict);
            if (expectedCount < 0) throw SharpFFException.InvalidData("invalid default channel configuration");
            foreach (var t in expected[..expectedCount]) channels += t.Type == ElementType.Cpe ? 2 : 1;
        }

        // UsacDecoderConfig
        uint count = ReadEscaped(ref br, 4, 8, 16) + 1;
        if (count > 64) throw SharpFFException.InvalidData($"Too many elements: {count}");
        var elements = new UsacElement[count];
        Span<byte> ids = stackalloc byte[3];
        ids.Clear();
        int tags = 0;
        foreach (ref var e in elements.AsSpan())
        {
            e.Type = (UsacElementType)br.Read(2);
            if (e.Type == UsacElementType.Ext)
            {
                ReadUsacExtensionConfig(ref br, ref e);
                continue;
            }
            var type = e.Type switch { UsacElementType.Lfe => ElementType.Lfe, UsacElementType.Cpe => ElementType.Cpe, _ => ElementType.Sce };
            if (tags >= channels) throw SharpFFException.InvalidData("Too many channels for the channel configuration");
            if (expectedCount >= 0 && (tags >= expectedCount || expected[tags].Type != type)) throw SharpFFException.InvalidData("Element does not match the channel configuration");
            if (type != ElementType.Lfe)
            {
                e.TimeWarp = br.ReadBit();
                e.NoiseFill = br.ReadBit();
                if (usac.Sbr)
                {
                    e.Sbr = ReadUsacSbr(ref br);
                    // The reference parses the MPS212 parameters but outputs the downmix on both channels.
                    if (type == ElementType.Cpe && br.Read(2) != 0) throw SharpFFException.NotSupported("AAC USAC MPS212 stereo");
                }
            }
            map[tags] = new(type, ids[(int)e.Type]++, expectedCount >= 0 ? expected[tags].Position : type == ElementType.Lfe ? ChannelPosition.Lfe : ChannelPosition.Front);
            tags++;
        }
        if (expectedCount >= 0 && tags != expectedCount) throw SharpFFException.InvalidData("Element count does not match the channel configuration");
        ConfigureOutput(map[..tags], ConfigStatus.GlobalHeader);

        if (br.ReadBit()) // usacConfigExtensionPresent
            for (uint i = ReadEscaped(ref br, 2, 4, 8) + 1; i > 0; i--)
            {
                uint type = ReadEscaped(ref br, 4, 8, 16), length = ReadEscaped(ref br, 4, 8, 16);
                if (type == 2) usac.LoudnessMethodValue = ReadLoudnessSet(ref br);
                else br.Skip(type == 7 ? 16 : (int)Math.Min(length * 8, (uint)Math.Max(br.BitsLeft, 0))); // stream identifier
            }
        Par.Profile = (int)AudioObjectType.Usac - 1;
        usac.Elements = elements;
        ResetUsac();
    }

    /// <summary>decode_usac_extension: all extension payloads (fill, audio preroll, DRC) are skipped, as in the reference.</summary>
    private static void ReadUsacExtensionConfig(ref BitReader br, ref UsacElement e)
    {
        ReadEscaped(ref br, 4, 8, 16); // usacExtElementType
        uint length = ReadEscaped(ref br, 4, 8, 16);
        if (br.ReadBit()) e.ExtDefaultLength = ReadEscaped(ref br, 8, 16, 0) + 1;
        e.ExtFragments = br.ReadBit();
        if (length * 8 > Math.Max(br.BitsLeft, 0)) throw Overread();
        br.Skip((int)length * 8);
    }

    /// <summary>ff_aac_usac_reset_state</summary>
    private void ResetUsac()
    {
        if (_oc.Usac is not { } usac) return;
        Span<byte> ids = stackalloc byte[3];
        ids.Clear();
        foreach (ref var e in usac.Elements.AsSpan())
        {
            if (e.Type == UsacElementType.Ext) continue;
            var che = GetElement(e.Type switch { UsacElementType.Lfe => ElementType.Lfe, UsacElementType.Cpe => ElementType.Cpe, _ => ElementType.Sce }, ids[(int)e.Type]++);
            if (che is null) continue;
            if (usac.Sbr) che.Sbr.TurnOff();
            (che.Ch0.Usac ??= new()).Reset(0);
            if (e.Type != UsacElementType.Cpe) continue;
            (che.Ch1.Usac ??= new()).Reset(0x10932);
            (che.UsacStereo ??= new()).Reset();
        }
    }
}
