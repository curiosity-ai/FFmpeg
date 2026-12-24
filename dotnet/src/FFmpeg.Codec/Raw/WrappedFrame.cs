// Port of libavcodec/wrapped_avframe.c (LGPL-2.1-or-later).
using FFmpeg.Util;

namespace FFmpeg.Codec.Raw;

/// <summary>Unwraps the frames of the lavfi input device.</summary>
public sealed class WrappedFrameDecoder(CodecParameters par, CodecOptions o) : Decoder(par, o)
{
    protected override void Decode(Packet pkt)
    {
        if (pkt.WrappedFrame is not { PlaneCount: > 0 } w) throw FFmpegException.InvalidData("packet without a frame");
        var f = NewFrame();
        f.Ref(w);
        SetTiming(f, pkt);
        Output(f);
    }
}

/// <summary>Passes references to the frames on, for muxers that do not look at the data.</summary>
public sealed class WrappedFrameEncoder : Encoder
{
    public WrappedFrameEncoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o) => Par.CodecId = CodecId.Wrapped_avframe;

    protected override void Encode(Frame f)
    {
        var pkt = NewPacket();
        pkt.Alloc(8).Clear();
        (pkt.WrappedFrame ??= new()).Ref(f);
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (f.Pts, f.Pts, f.Duration, PacketFlags.Key | PacketFlags.Trusted);
        Output(pkt);
    }
}
