// Port of libavcodec/wrapped_avframe.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Raw;

/// <summary>Unwraps the frames of the lavfi input device.</summary>
public sealed class WrappedFrameDecoder(CodecParameters par, CodecOptions o) : Decoder(par, o)
{
    protected override void Decode(Packet pkt)
    {
        if (pkt.WrappedFrame is not { PlaneCount: > 0 } w) throw SharpFFException.InvalidData("packet without a frame");
        var f = NewFrame();
        f.Ref(w);
        SetTiming(f, pkt);
        Output(f);
    }
}

/// <summary>Passes frames on in packets, for the null muxer. The payload only has the size that a C AVFrame has.</summary>
public sealed class WrappedFrameEncoder : Encoder
{
    public WrappedFrameEncoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o) => Par.CodecId = CodecId.Wrapped_avframe;

    protected override void Encode(Frame f)
    {
        var p = NewPacket();
        p.Alloc(424).Clear();
        (p.WrappedFrame ??= new()).Ref(f);
        (p.Pts, p.Dts, p.Duration) = (f.Pts, f.Pts, f.Duration);
        p.Flags |= PacketFlags.Key | PacketFlags.Trusted;
        Output(p);
    }
}
