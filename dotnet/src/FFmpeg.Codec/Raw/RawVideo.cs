// Port of the common paths of libavcodec/rawenc.c and rawdec.c (LGPL-2.1-or-later).
using FFmpeg.Util;

namespace FFmpeg.Codec.Raw;

/// <summary>rawvideo encoder: tightly packed planes (av_image_copy_to_buffer, align 1).</summary>
public sealed class RawVideoEncoder : Encoder
{
    public RawVideoEncoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        Par.CodecId = CodecId.Rawvideo;
        Par.BitsPerCodedSample = PixelFormats.Get(par.PixelFormat).BitsPerPixel;
        if (Par.CodecTag == 0) Par.CodecTag = RawPixelTags.Tag(par.PixelFormat);
    }

    protected override void Encode(Frame f)
    {
        var d = PixelFormats.Get(f.PixelFormat);
        var pkt = NewPacket();
        var dst = pkt.Alloc(PixelFormats.GetBufferSize(f.PixelFormat, f.Width, f.Height));
        for (int p = 0; p < f.PlaneCount; p++)
        {
            int line = d.LineSize(p, f.Width), rows = d.PlaneHeight(p, f.Height);
            if (f.Stride(p) == line)
            {
                f.Data(p)[..(line * rows)].CopyTo(dst);
                dst = dst[(line * rows)..];
                continue;
            }
            for (int y = 0; y < rows; y++)
            {
                f.Row(p, y, line).CopyTo(dst);
                dst = dst[line..];
            }
        }
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (f.Pts, f.Pts, f.Duration, PacketFlags.Key);
        Output(pkt);
    }
}

/// <summary>rawvideo decoder for plain layouts (container specific quirks like bottom-up DIB rows are handled by the images/AVI owners).</summary>
public sealed class RawVideoDecoder(CodecParameters par, CodecOptions o) : Decoder(par, o)
{
    protected override void Decode(Packet pkt)
    {
        var d = PixelFormats.Get(Par.PixelFormat);
        int need = PixelFormats.GetBufferSize(Par.PixelFormat, Par.Width, Par.Height);
        if (pkt.Size < need) throw FFmpegException.InvalidData($"Invalid buffer size, packet size {pkt.Size} < expected frame_size {need}");
        var f = NewFrame();
        f.AllocVideo(Par.PixelFormat, Par.Width, Par.Height);
        ReadOnlySpan<byte> src = pkt.Data;
        for (int p = 0; p < f.PlaneCount; p++)
        {
            int line = d.LineSize(p, f.Width), rows = d.PlaneHeight(p, f.Height);
            for (int y = 0; y < rows; y++)
            {
                src[..line].CopyTo(f.Row(p, y, line));
                src = src[line..];
            }
        }
        SetTiming(f, pkt);
        f.PictureType = PictureType.I;
        f.IsKey = true;
        f.SampleAspectRatio = Par.SampleAspectRatio;
        (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) =
            (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        Output(f);
    }
}
