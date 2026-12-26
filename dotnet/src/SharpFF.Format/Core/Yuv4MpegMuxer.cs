// Port of libavformat/yuv4mpegenc.c (LGPL-2.1-or-later).
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.Format.Core;

/// <summary>YUV4MPEG2 pipe format; takes rawvideo packets (the C tool passes the same picture as a wrapped AVFrame).</summary>
public sealed class Yuv4MpegMuxer : Muxer
{
    public override bool TsNegative => false;

    private static string? ColorSpace(CodecParameters p) => p.PixelFormat switch
    {
        Gray => " Cmono", Gray9le => " Cmono9", Gray10le => " Cmono10", Gray12le => " Cmono12", Gray16le => " Cmono16",
        Yuv411p => " C411 XYSCSS=411", Yuvj420p => " C420jpeg XYSCSS=420JPEG", Yuvj422p or Yuv422p => " C422 XYSCSS=422", Yuvj444p or Yuv444p => " C444 XYSCSS=444",
        Yuv420p => p.ChromaLocation switch { 3 => " C420paldv XYSCSS=420PALDV", 1 => " C420mpeg2 XYSCSS=420MPEG2", _ => " C420jpeg XYSCSS=420JPEG" },
        Yuva444p => " C444alpha XYSCSS=444",
        Yuv420p9le => " C420p9 XYSCSS=420P9", Yuv422p9le => " C422p9 XYSCSS=422P9", Yuv444p9le => " C444p9 XYSCSS=444P9",
        Yuv420p10le => " C420p10 XYSCSS=420P10", Yuv422p10le => " C422p10 XYSCSS=422P10", Yuv444p10le => " C444p10 XYSCSS=444P10",
        Yuv420p12le => " C420p12 XYSCSS=420P12", Yuv422p12le => " C422p12 XYSCSS=422P12", Yuv444p12le => " C444p12 XYSCSS=444P12",
        Yuv420p14le => " C420p14 XYSCSS=420P14", Yuv422p14le => " C422p14 XYSCSS=422P14", Yuv444p14le => " C444p14 XYSCSS=444P14",
        Yuv420p16le => " C420p16 XYSCSS=420P16", Yuv422p16le => " C422p16 XYSCSS=422P16", Yuv444p16le => " C444p16 XYSCSS=444P16",
        _ => null,
    };

    private bool NonStandard => Options.TryGetValue("strict", out var s) && (s is "unofficial" or "experimental" || s.StartsWith('-'));

    public override void WriteHeader()
    {
        if (Streams.Count != 1) throw SharpFFException.InvalidArgument("yuv4mpegpipe: exactly one video stream expected");
        var st = Streams[0];
        var p = st.Par;
        if (p.CodecId != CodecId.Rawvideo) throw SharpFFException.InvalidData("ERROR: Codec not supported.");
        string cs = ColorSpace(p) ?? throw SharpFFException.InvalidData($"yuv4mpeg cannot handle {PixelFormats.GetName(p.PixelFormat)}; use -pix_fmt to select another format");
        if (!NonStandard && p.PixelFormat is not (Gray or Yuv411p or Yuv420p or Yuv422p or Yuv444p or Yuvj420p or Yuvj422p or Yuvj444p))
            throw SharpFFException.InvalidArgument($"'{PixelFormats.GetName(p.PixelFormat)}' is not an official yuv4mpegpipe pixel format. Use '-strict -1' to encode to this pixel format.");
        string range = p.PixelFormat is Yuvj420p or Yuvj422p or Yuvj444p ? " XCOLORRANGE=FULL" :
            p.ColorRange switch { ColorRange.Mpeg => " XCOLORRANGE=LIMITED", ColorRange.Jpeg => " XCOLORRANGE=FULL", _ => "" };
        var rate = Rational.Reduce(st.TimeBase.Den, st.TimeBase.Num);
        var sar = st.SampleAspectRatio is { Num: 0, Den: 1 } ? new Rational(0, 0) : st.SampleAspectRatio;
        char inter = p.FieldOrder switch { FieldOrder.TT or FieldOrder.TB => 't', FieldOrder.BB or FieldOrder.BT => 'b', _ => 'p' };
        IO.Write(Encoding.ASCII.GetBytes($"YUV4MPEG2 W{p.Width} H{p.Height} F{rate.Num}:{rate.Den} I{inter} A{sar.Num}:{sar.Den}{cs}{range}\n"));
    }

    public override void WritePacket(Packet p)
    {
        IO.Write("FRAME\n"u8);
        IO.Write(p.Data);
    }
}
