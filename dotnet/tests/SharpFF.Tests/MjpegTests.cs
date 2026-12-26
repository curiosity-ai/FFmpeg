namespace SharpFF.Tests;

/// <summary>JPEG / Motion JPEG decoder and encoder against the reference.</summary>
public class MjpegTests
{
    private const string Lavfi = "-bitexact -f lavfi -i testsrc2=s=128x96:r=10";

    private static string Make(string format, int w, int h, string options, string ext = "jpg", int frames = 1) =>
        Reference.Media($"mjpeg-{format}-{w}x{h}{string.Concat(options.Where(char.IsLetterOrDigit))}-{frames}.{ext}",
            $"{Lavfi} -frames:v {frames} -vf scale={w}:{h},format={format} -strict -1 {options}");

    private static readonly string[] s_formats = ["yuvj420p", "yuvj422p", "yuvj444p", "yuv420p", "yuv422p", "yuv444p"];
    private static readonly (int, int)[] s_sizes = [(200, 136), (93, 67), (17, 9), (1, 1)];

    [Fact]
    public void Baseline()
    {
        foreach (string f in s_formats)
            foreach (var (w, h) in s_sizes) Reference.AssertSame(Make(f, w, h, "-q:v 3"));
    }

    [Fact]
    public void RestartMarkers()
    {
        foreach (string f in s_formats[..3]) Reference.AssertSame(Make(f, 93, 67, "-threads 2 -slices 2 -huffman default -q:v 4"));
    }

    [Fact]
    public void Lossless()
    {
        foreach (string f in (string[])["yuvj420p", "yuvj422p", "yuvj444p", "bgr24", "bgra", "bgr0"])
            foreach (string p in (string[])["left", "plane", "median"]) Reference.AssertSame(Make(f, 93, 68, $"-c:v ljpeg -pred {p}"));
    }

    [Theory]
    [InlineData("12bpp"), InlineData("20242"), InlineData("george-insect-rgb-baseline"), InlineData("george-insect-rgb-progressive"), InlineData("george-insect-rgb-xyb")]
    [InlineData("jpg-8930-1"), InlineData("jpg-8930-2"), InlineData("jpg-8930-3"), InlineData("jpg-8930-4"), InlineData("jpg-8930-5"), InlineData("ticket267")]
    public void DecodeFate(string f) => Reference.AssertSame(Reference.Fate($"jpg/{f}.jpg"));

    [Fact]
    public void ExifOrientationIsLeftToTheCaller() => Reference.AssertSame(Reference.Fate("jpg/Landscape_5.jpg"), "-f framemd5", "-noautorotate");

    [Fact]
    public void Avi()
    {
        Reference.AssertSame(Reference.Fate("mjpeg/mjpeg_field_order.avi"), "-an -f framecrc"); // two fields per packet
        Reference.AssertSame(Reference.Fate("png1/corepng-partial.avi"), "-an -f framecrc");
        Reference.AssertSame(Reference.Fate("png1/corepng-partial.avi"), "-c copy -f framecrc");
        Reference.AssertSame(Reference.Fate("mjpeg/ajpg_sample.avi"), "-c copy -f framecrc");
    }

    [Fact]
    public void RawStream()
    {
        string f = Make("yuvj422p", 176, 144, "-q:v 5", "mjpeg", 12);
        Reference.AssertSame(f);
        Reference.AssertSame(f, "-c copy -f framecrc");
        Reference.AssertSame(f, "-c copy -f mjpeg");
    }

    [Theory, InlineData("yuvj420p"), InlineData("yuvj422p"), InlineData("yuvj444p"), InlineData("yuv420p"), InlineData("yuv422p"), InlineData("yuv444p")]
    public void Encode(string format)
    {
        foreach (var (w, h) in s_sizes)
        {
            string jpg = Make(format, w, h, "-q:v 2");
            foreach (string q in (string[])["1", "3.5", "31"])
                foreach (string huffman in (string[])["default", "optimal"])
                    Reference.AssertSame(jpg, $"-strict -1 -c:v mjpeg -q:v {q} -huffman {huffman} -f framecrc");
        }
    }

    [Fact]
    public void Corrupt()
    {
        Fuzz.Run(Make("yuvj420p", 93, 67, "-q:v 3"), 150);
        Fuzz.Run(Make("yuvj422p", 93, 67, "-threads 2 -slices 2 -huffman default -q:v 4"), 150);
        Fuzz.Run(Make("yuvj444p", 93, 68, "-c:v ljpeg -pred median"), 100);
        Fuzz.Run(Make("bgra", 93, 68, "-c:v ljpeg -pred left"), 100);
        Fuzz.Run(Reference.Fate("jpg/george-insect-rgb-progressive.jpg"), 40);
        Fuzz.Run(Reference.Fate("jpg/jpg-8930-1.jpg"), 40);
    }
}
