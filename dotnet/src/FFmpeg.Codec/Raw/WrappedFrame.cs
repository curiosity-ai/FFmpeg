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
