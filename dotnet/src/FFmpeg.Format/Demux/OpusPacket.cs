// Port of ff_opus_packet_samples of libavcodec/opus/parse.h (LGPL-2.1-or-later).
namespace FFmpeg.Format;

internal static class OpusPacket
{
    /// <summary>Samples at 48 kHz in an Opus packet, from its TOC; -1 if invalid.</summary>
    internal static int Samples(ReadOnlySpan<byte> d)
    {
        if (d.IsEmpty || (d[0] & 3) == 3 && d.Length < 2) return -1;
        int frames = (d[0] & 3) switch { 0 => 1, 3 => d[1] & 0x3f, _ => 2 }, config = d[0] >> 3;
        int duration = config < 12 ? (config & 3) switch { 0 => 480, 1 => 960, 2 => 1920, _ => 2880 } : config < 16 ? 480 << (config & 1) : 120 << (config & 3);
        int samples = frames * duration;
        return samples > 5760 ? -1 : samples; // at most 120 ms
    }
}
