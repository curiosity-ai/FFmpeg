// Port of libavcodec/adts_header.c (LGPL-2.1-or-later).
namespace SharpFF.Codec.Aac;

/// <summary>AACADTSHeaderInfo.</summary>
public struct AdtsHeader
{
    public const int Size = 7;

    public int SampleRate, Samples, BitRate, FrameLength, SamplingIndex, ChannelConfig, FrameCount;
    public AudioObjectType ObjectType;
    public bool HasCrc;

    /// <summary>ff_adts_header_parse_buf: false unless the first 7 bytes are a valid ADTS header.</summary>
    public static bool TryParse(ReadOnlySpan<byte> b, out AdtsHeader h)
    {
        h = default;
        if (b.Length < Size || b[0] != 0xff || b[1] >> 4 != 0xf) return false;
        int rateIndex = b[2] >> 2 & 15, length = (b[3] & 3) << 11 | b[4] << 3 | b[5] >> 5;
        int rate = Mpeg4AudioConfig.SampleRates[rateIndex];
        if (rate == 0 || length < Size) return false;
        h.ObjectType = (AudioObjectType)((b[2] >> 6) + 1);
        h.ChannelConfig = (b[2] & 1) << 2 | b[3] >> 6;
        h.HasCrc = (b[1] & 1) == 0;
        h.FrameCount = (b[6] & 3) + 1;
        h.SamplingIndex = rateIndex;
        h.SampleRate = rate;
        h.Samples = h.FrameCount * 1024;
        h.BitRate = (int)((long)length * 8 * rate / h.Samples);
        h.FrameLength = length;
        return true;
    }
}
