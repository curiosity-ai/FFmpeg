// Registration of the encoders that are built on the mpegvideo encoder core.
using SharpFF.Codec.MpegEncode;
using SharpFF.Util;

namespace SharpFF.Codec;

static partial class Registration
{
    static partial void RegisterMpegEncoders()
    {
        PixelFormat[] yuv420 = [PixelFormat.Yuv420p];
        ColorRange[] limited = [ColorRange.Mpeg];

        static Encoder Start(MpvEnc e)
        {
            e.Init();
            return e;
        }

        CodecRegistry.Add(new EncoderInfo("mpeg4", CodecId.Mpeg4, static (p, t, o) => Start(new Mpeg4Encoder(p, t, o)), yuv420) { ColorRanges = limited, ChromaLocations = [1] });
        CodecRegistry.Add(new EncoderInfo("mpeg2video", CodecId.Mpeg2video, static (p, t, o) => Start(new Mpeg12Encoder(p, t, o)), [PixelFormat.Yuv420p, PixelFormat.Yuv422p]) { ColorRanges = limited, ChromaLocationsFor = static f => [f == PixelFormat.Yuv422p ? 3 : 1], FrameRates = Mpeg12Encoder.Rates2 });
        CodecRegistry.Add(new EncoderInfo("mpeg1video", CodecId.Mpeg1video, static (p, t, o) => Start(new Mpeg12Encoder(p, t, o)), yuv420) { ColorRanges = limited, ChromaLocations = [2], FrameRates = Mpeg12Encoder.Rates1 });
        CodecRegistry.Add(new EncoderInfo("msmpeg4v2", CodecId.Msmpeg4v2, static (p, t, o) => Start(new MsMpeg4Encoder(p, t, o, 2)), yuv420) { ColorRanges = limited });
        CodecRegistry.Add(new EncoderInfo("msmpeg4", CodecId.Msmpeg4v3, static (p, t, o) => Start(new MsMpeg4Encoder(p, t, o, 3)), yuv420) { ColorRanges = limited });
        CodecRegistry.Add(new EncoderInfo("wmv1", CodecId.Wmv1, static (p, t, o) => Start(new MsMpeg4Encoder(p, t, o, 4)), yuv420) { ColorRanges = limited });
        CodecRegistry.Add(new EncoderInfo("wmv2", CodecId.Wmv2, static (p, t, o) => Start(new MsMpeg4Encoder(p, t, o, 5)), yuv420) { ColorRanges = limited });
        CodecRegistry.Add(new EncoderInfo("flv", CodecId.Flv1, static (p, t, o) => Start(new H263Encoder(p, t, o)), yuv420) { ColorRanges = limited });
        CodecRegistry.Add(new EncoderInfo("h263", CodecId.H263, static (p, t, o) => Start(new H263Encoder(p, t, o)), yuv420) { ColorRanges = limited });
        CodecRegistry.Add(new EncoderInfo("h263p", CodecId.H263p, static (p, t, o) => Start(new H263Encoder(p, t, o)), yuv420) { ColorRanges = limited });
        CodecRegistry.Add(new EncoderInfo("h261", CodecId.H261, static (p, t, o) => Start(new H261Encoder(p, t, o)), yuv420) { ColorRanges = limited });
        CodecRegistry.Add(new EncoderInfo("rv10", CodecId.Rv10, static (p, t, o) => Start(new H263Encoder(p, t, o)), yuv420) { ColorRanges = limited });
        CodecRegistry.Add(new EncoderInfo("rv20", CodecId.Rv20, static (p, t, o) => Start(new H263Encoder(p, t, o)), yuv420) { ColorRanges = limited });
        CodecRegistry.Add(new EncoderInfo("speedhq", CodecId.Speedhq, static (p, t, o) => Start(new SpeedHqEncoder(p, t, o)), [PixelFormat.Yuv420p, PixelFormat.Yuv422p, PixelFormat.Yuv444p]) { ColorRanges = limited });
        ColorRange[] full = [ColorRange.Jpeg], any = [ColorRange.Mpeg, ColorRange.Jpeg];
        CodecRegistry.Add(new EncoderInfo("mjpeg", CodecId.Mjpeg, static (p, t, o) => Start(new MjpegEncoder(p, t, o)), MjpegEncoder.Formats) { ColorRangesFor = o => new MpvOptions(new(o)).Strict > -1 ? full : any });
        CodecRegistry.Add(new EncoderInfo("amv", CodecId.Amv, static (p, t, o) => Start(new MjpegEncoder(p, t, o)), [PixelFormat.Yuvj420p]) { ColorRanges = full });
        CodecRegistry.Add(new EncoderInfo("ljpeg", CodecId.Ljpeg, static (p, t, o) => new LjpegEncoder(p, t, o), LjpegEncoder.Formats) { ColorRanges = any });
        CodecRegistry.Add(new EncoderInfo("dnxhd", CodecId.Dnxhd, static (p, t, o) => new DnxhdEncoder(p, t, o), [PixelFormat.Yuv422p, PixelFormat.Yuv422p10le, PixelFormat.Yuv444p10le, PixelFormat.Gbrp10le]) { ColorRanges = limited });
        CodecRegistry.Add(new DecoderInfo("snow", CodecId.Snow, static (p, o) => new Snow.SnowDecoder(p, o)));
        CodecRegistry.Add(new EncoderInfo("snow", CodecId.Snow, static (p, t, o) => new Snow.SnowEncoder(p, t, o), Snow.SnowEncoder.Formats) { ColorRanges = limited });
        CodecRegistry.Add(new EncoderInfo("svq1", CodecId.Svq1, static (p, t, o) => new Svq1.Svq1Encoder(p, t, o), [PixelFormat.Yuv410p]) { ColorRanges = limited });
        CodecRegistry.Add(new EncoderInfo("dvvideo", CodecId.Dvvideo, static (p, t, o) => new Dv.DvEncoder(p, t, o), [PixelFormat.Yuv411p, PixelFormat.Yuv422p, PixelFormat.Yuv420p]) { ColorRanges = limited, ChromaLocations = [3] });
    }
}
