// Port of libavcodec/pcm.c (LGPL-2.1-or-later). Seed: native little-endian formats only.
using FFmpeg.Util;

namespace FFmpeg.Codec.Pcm;

/// <summary>PCM formats whose coded bytes equal the in-memory sample bytes.</summary>
public sealed class PcmCopyEncoder : Encoder
{
    public PcmCopyEncoder(CodecParameters par, Rational tb, CodecOptions o, CodecId id, SampleFormat fmt) : base(par, tb, o)
    {
        Par.CodecId = id;
        Par.SampleFormat = fmt;
        Par.BitsPerCodedSample = fmt.BytesPerSample * 8;
        Par.BlockAlign = par.ChannelLayout.Channels * fmt.BytesPerSample;
        Par.BitRate = (long)Par.BlockAlign * par.SampleRate * 8;
    }

    protected override void Encode(Frame f)
    {
        if (f.SampleFormat != Par.SampleFormat) throw FFmpegException.InvalidArgument($"PCM encoder expects {Par.SampleFormat.Name}, got {f.SampleFormat.Name}");
        var pkt = NewPacket();
        pkt.CopyFrom(f.AudioData(0));
        (pkt.Pts, pkt.Dts, pkt.Flags) = (f.Pts, f.Pts, PacketFlags.Key);
        pkt.Duration = MathUtil.RescaleQ(f.SampleCount, new(1, Par.SampleRate), TimeBase);
        Output(pkt);
    }
}

public sealed class PcmCopyDecoder(CodecParameters par, CodecOptions o, SampleFormat fmt) : Decoder(par, o)
{
    protected override void Decode(Packet pkt)
    {
        int ba = Par.ChannelLayout.Channels * fmt.BytesPerSample;
        int n = pkt.Size / ba;
        if (n == 0) throw FFmpegException.InvalidData("Invalid PCM packet");
        Par.SampleFormat = fmt;
        var f = NewFrame();
        f.AllocAudio(fmt, Par.ChannelLayout, n, Par.SampleRate);
        pkt.Data[..(n * ba)].CopyTo(f.Data(0));
        SetTiming(f, pkt);
        f.IsKey = true;
        Output(f);
    }
}
