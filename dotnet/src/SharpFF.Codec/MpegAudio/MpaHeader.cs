// Port of libavcodec/mpegaudiodecheader.{c,h} and mpegaudio.c (LGPL-2.1-or-later).
namespace SharpFF.Codec.MpegAudio;

/// <summary>MPADecodeHeader2: a decoded MPEG audio frame header.</summary>
public struct MpaHeader
{
    public const int Stereo = 0, JointStereo = 1, Dual = 2, Mono = 3;
    public const int ModeExtMs = 2, ModeExtI = 1;
    /// <summary>MPA_MAX_CODED_FRAME_SIZE.</summary>
    public const int MaxCodedFrameSize = 1792;
    /// <summary>MP3_DECODER_DELAY.</summary>
    public const int DecoderDelay = 528 + 1;

    public int FrameSize, Layer, SampleRate, SampleRateIndex, BitRate, Channels, Mode, ModeExt;
    public bool ErrorProtection, Lsf;

    /// <summary>Samples per frame.</summary>
    public readonly int Samples => Layer switch { 1 => 384, 2 => 1152, _ => Lsf ? 576 : 1152 };
    public readonly CodecId CodecId => Layer switch { 1 => CodecId.Mp1, 2 => CodecId.Mp2, _ => CodecId.Mp3 };

    /// <summary>ff_mpa_check_header.</summary>
    public static bool Check(uint header) =>
        (header & 0xffe00000) == 0xffe00000 && (header & (3 << 19)) != 1 << 19 && (header & (3 << 17)) != 0 &&
        (header & (0xf << 12)) != 0xf << 12 && (header & (3 << 10)) != 3 << 10;

    /// <summary>ff_mpegaudio_decode_header: 0 on success, 1 for free format (FrameSize unknown), -1 for an invalid header.</summary>
    public static int Decode(uint header, out MpaHeader h)
    {
        h = default;
        if (!Check(header)) return -1;
        bool mpeg25 = (header & (1 << 20)) == 0;
        h.Lsf = mpeg25 || (header & (1 << 19)) == 0;
        h.Layer = 4 - (int)(header >> 17 & 3);
        int shift = (h.Lsf ? 1 : 0) + (mpeg25 ? 1 : 0), idx = (int)(header >> 10 & 3);
        h.SampleRate = MpaTables.FreqTab[idx] >> shift;
        h.SampleRateIndex = idx + 3 * shift;
        h.ErrorProtection = (header >> 16 & 1) == 0;
        int bitrateIndex = (int)(header >> 12 & 0xf), padding = (int)(header >> 9 & 1);
        h.Mode = (int)(header >> 6 & 3);
        h.ModeExt = (int)(header >> 4 & 3);
        h.Channels = h.Mode == Mono ? 1 : 2;
        if (bitrateIndex == 0) return 1;
        int kbps = MpaTables.BitrateTab[((h.Lsf ? 3 : 0) + h.Layer - 1) * 15 + bitrateIndex];
        h.BitRate = kbps * 1000;
        h.FrameSize = h.Layer switch
        {
            1 => (kbps * 12000 / h.SampleRate + padding) * 4,
            2 => kbps * 144000 / h.SampleRate + padding,
            _ => kbps * 144000 / (h.SampleRate << (h.Lsf ? 1 : 0)) + padding,
        };
        return 0;
    }

    /// <summary>ff_mpa_l2_select_table.</summary>
    internal static int Layer2Table(int bitrate, int channels, int freq, bool lsf)
    {
        int ch = bitrate / channels;
        if (lsf) return 4;
        if (freq == 48000 && ch >= 56 || ch is >= 56 and <= 80) return 0;
        if (freq != 48000 && ch >= 96) return 1;
        return freq != 32000 && ch <= 48 ? 2 : 3;
    }
}
