using FFmpeg.Codec;
using FFmpeg.Format.Core;
using FFmpeg.Format.Images;
using FFmpeg.Util;

namespace FFmpeg.Format
{
    internal static partial class Registration
    {
        static partial void RegisterImages()
        {
            FormatRegistry.Add(new DemuxerInfo("apng", "", ImageProbes.Apng, static () => new ApngDemuxer()));
            FormatRegistry.Add(new DemuxerInfo("gif", "gif", ImageProbes.Gif, static () => new GifDemuxer()));
            FormatRegistry.Add(new DemuxerInfo("webp_anim", "", WebpAnimDemuxer.Probe, static () => new WebpAnimDemuxer()));
            FormatRegistry.Add(new DemuxerInfo("image2", ImageProbes.Extensions, null, static () => new Image2Demuxer(false), NoFile: true, ProbeFile: ImageProbes.Image2));
            FormatRegistry.Add(new DemuxerInfo("image2pipe", "", null, static () => new Image2Demuxer(true)));
            FormatRegistry.Add(new DemuxerInfo("jpeg_mpf", "mpo", null, static () => new JpegMpfDemuxer(), ProbeFile: JpegMpfDemuxer.Probe));
            FormatRegistry.Add(new DemuxerInfo("jpegxl_anim", "jxl", JpegXlAnimDemuxer.Probe, static () => new JpegXlAnimDemuxer()));
            FormatRegistry.Add(new DemuxerInfo("mjpeg", "mjpg,mjpeg,mpo", ImageProbes.RawMjpeg, static () => new RawEsDemuxer(MediaType.Video, CodecId.Mjpeg)));
            foreach (var (name, id, probe) in ImagesFormats.Pipes)
                FormatRegistry.Add(new DemuxerInfo(name + "_pipe", "", null, () => new Image2Demuxer(true, id), ProbeFile: probe));

            FormatRegistry.Add(new MuxerInfo("gif", "gif", CodecId.Gif, CodecId.None, static () => new GifMuxer()));
            FormatRegistry.Add(new MuxerInfo("image2",
                "bmp,dpx,exr,jls,jpeg,jpg,jxs,jxl,ljpg,pam,pbm,pcx,pfm,pgm,pgmyuv,phm,png,ppm,sgi,tga,tif,tiff,jp2,j2c,j2k,xwd,sun,ras,rs,im1,im8,im24,sunras,vbn,xbm,xface,pix,y,avif,qoi,hdr,wbmp",
                CodecId.Mjpeg, CodecId.None, static () => new Image2Muxer(false), NoFile: true, GuessVideoCodec: ImageProbes.Guess));
            FormatRegistry.Add(new MuxerInfo("image2pipe", "", CodecId.Mjpeg, CodecId.None, static () => new Image2Muxer(true)));
            FormatRegistry.Add(new MuxerInfo("jpeg_mpf", "jpg,jpeg", CodecId.Mjpeg, CodecId.None, static () => new JpegMpfMuxer()));
            FormatRegistry.Add(new MuxerInfo("mjpeg", "mjpg,mjpeg", CodecId.Mjpeg, CodecId.None, static () => new RawMuxer()));
        }
    }
}

namespace FFmpeg.Format.Images
{
    internal static class ImagesFormats
    {
        private static Func<ReadOnlySpan<byte>, string, int> P(Func<ReadOnlySpan<byte>, int> f) => (d, _) => f(d);

        /// <summary>The &lt;name&gt;_pipe demuxers, in C registration order.</summary>
        public static readonly (string Name, CodecId Id, Func<ReadOnlySpan<byte>, string, int> Probe)[] Pipes =
        [
            ("bmp", CodecId.Bmp, P(ImageProbes.Bmp)), ("cri", CodecId.Cri, P(ImageProbes.Cri)), ("gem", CodecId.Gem, P(ImageProbes.Gem)), ("gif", CodecId.Gif, P(ImageProbes.GifPipe)), ("jpeg", CodecId.Mjpeg, P(ImageProbes.Jpeg)),
            ("jpegls", CodecId.Jpegls, P(ImageProbes.JpegLs)), ("pam", CodecId.Pam, P(ImageProbes.Pam)), ("pbm", CodecId.Pbm, P(ImageProbes.Pbm)),
            ("pfm", CodecId.Pfm, P(ImageProbes.Pfm)), ("pgm", CodecId.Pgm, ImageProbes.Pgm), ("pgmyuv", CodecId.Pgmyuv, ImageProbes.PgmYuv),
            ("phm", CodecId.Phm, P(ImageProbes.Phm)), ("png", CodecId.Png, P(ImageProbes.Png)), ("ppm", CodecId.Ppm, P(ImageProbes.Ppm)),
            ("qdraw", CodecId.Qdraw, P(ImageProbes.Qdraw)), ("qoi", CodecId.Qoi, P(ImageProbes.Qoi)), ("tiff", CodecId.Tiff, P(ImageProbes.Tiff)), ("vbn", CodecId.Vbn, P(ImageProbes.Vbn)), ("webp", CodecId.Webp, P(ImageProbes.Webp)),
        ];
    }
}
