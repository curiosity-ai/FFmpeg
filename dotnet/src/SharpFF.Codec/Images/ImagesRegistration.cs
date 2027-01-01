using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterImages()
    {
        CodecRegistry.Add(new DecoderInfo("png", CodecId.Png, static (p, o) => new PngDecoder(p, o)) { IndependentFrames = true });
        CodecRegistry.Add(new DecoderInfo("apng", CodecId.Apng, static (p, o) => new PngDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("bmp", CodecId.Bmp, static (p, o) => new BmpDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("targa", CodecId.Targa, static (p, o) => new TargaDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("qoi", CodecId.Qoi, static (p, o) => new QoiDecoder(p, o)) { IndependentFrames = true });
        CodecRegistry.Add(new DecoderInfo("gif", CodecId.Gif, static (p, o) => new GifDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("webp", CodecId.Webp, static (p, o) => new WebpDecoder(p, o)) { IndependentFrames = true });
        CodecRegistry.Add(new DecoderInfo("webp_anim", CodecId.Webp_anim, static (p, o) => new WebpAnimDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("tiff", CodecId.Tiff, static (p, o) => new TiffDecoder(p, o)) { IndependentFrames = true });
        CodecRegistry.Add(new EncoderInfo("png", CodecId.Png, static (p, t, o) => new PngEncoder(p, t, o), PngEncoder.Formats) { AlphaModes = [2] });
        CodecRegistry.Add(new EncoderInfo("bmp", CodecId.Bmp, static (p, t, o) => new BmpEncoder(p, t, o), BmpEncoder.Formats));
        CodecRegistry.Add(new EncoderInfo("targa", CodecId.Targa, static (p, t, o) => new TargaEncoder(p, t, o), TargaEncoder.Formats));
        CodecRegistry.Add(new EncoderInfo("qoi", CodecId.Qoi, static (p, t, o) => new QoiEncoder(p, t, o), QoiEncoder.Formats));
        CodecRegistry.Add(new EncoderInfo("tiff", CodecId.Tiff, static (p, t, o) => new TiffEncoder(p, t, o), TiffEncoder.Formats) { ColorRanges = [ColorRange.Mpeg] });
        CodecRegistry.Add(new EncoderInfo("gif", CodecId.Gif, static (p, t, o) => new GifEncoder(p, t, o), GifEncoder.Formats));

        CodecRegistry.Add(new DecoderInfo("mjpeg", CodecId.Mjpeg, static (p, o) => new Mjpeg.MjpegDecoder(p, o)) { IndependentFrames = true, Analyzer = static p => new Mjpeg.MjpegAnalyzer(p) });
        foreach (var (name, id) in new[] { ("mjpegb", CodecId.Mjpegb), ("media100", CodecId.Media100), ("thp", CodecId.Thp), ("sp5x", CodecId.Sp5x), ("amv", CodecId.Amv), ("smvjpeg", CodecId.Smvjpeg), ("mxpeg", CodecId.Mxpeg), ("jpegls", CodecId.Jpegls) })
            CodecRegistry.Add(new DecoderInfo(name, id, static (p, o) => new Mjpeg.MjpegDecoder(p, o)));

        Pnm("pbm", CodecId.Pbm, [PixelFormat.Monow]);
        Pnm("pgm", CodecId.Pgm, [PixelFormat.Gray, PixelFormat.Gray16be]);
        Pnm("pgmyuv", CodecId.Pgmyuv, [PixelFormat.Yuv420p, PixelFormat.Yuv420p16be]);
        Pnm("ppm", CodecId.Ppm, [PixelFormat.Rgb24, PixelFormat.Rgb48be]);
        Pnm("pam", CodecId.Pam, [PixelFormat.Rgb24, PixelFormat.Rgba, PixelFormat.Rgb48be, PixelFormat.Rgba64be, PixelFormat.Gray, PixelFormat.Ya8,
            PixelFormat.Gray16be, PixelFormat.Ya16be, PixelFormat.Monob]);
        Pnm("pfm", CodecId.Pfm, [PixelFormat.Gbrpf32le, PixelFormat.Grayf32le, PixelFormat.Gbrpf32be, PixelFormat.Grayf32be]);
        Pnm("phm", CodecId.Phm, [PixelFormat.Gbrpf32le, PixelFormat.Grayf32le]);
    }

    private static void Pnm(string name, CodecId id, PixelFormat[] encoderFormats)
    {
        CodecRegistry.Add(new DecoderInfo(name, id, static (p, o) => new PnmDecoder(p, o)));
        CodecRegistry.Add(new EncoderInfo(name, id, static (p, t, o) => new PnmEncoder(p, t, o), encoderFormats));
    }

    static partial void ParseImages()
    {
        ParserRegistry.Add(CodecId.Png, static () => new PngParser());
        ParserRegistry.Add(CodecId.Mjpeg, static () => new MjpegParser());
        ParserRegistry.Add(CodecId.Jpegls, static () => new MjpegParser());
        ParserRegistry.Add(CodecId.Bmp, static () => new BmpParser());
        ParserRegistry.Add(CodecId.Dpx, static () => new DpxParser());
        ParserRegistry.Add(CodecId.Qoi, static () => new QoiParser());
        ParserRegistry.Add(CodecId.Gif, static () => new GifParser());
        ParserRegistry.Add(CodecId.Webp, static () => new WebpParser());
        foreach (var id in (ReadOnlySpan<CodecId>)[CodecId.Pgm, CodecId.Pgmyuv, CodecId.Ppm, CodecId.Pbm, CodecId.Pam, CodecId.Pfm, CodecId.Phm])
            ParserRegistry.Add(id, () => new PnmParser(id));
    }
}
