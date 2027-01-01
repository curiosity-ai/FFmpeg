namespace SharpFF.Tests;

public class VpxTests
{
    private const string Hash = "-map 0:v:0 -f framemd5";
    private const string Tests = "-f lavfi -i testsrc2=s=", Fractal = "-f lavfi -i mandelbrot=s=";

    /// <summary>IVF samples are remuxed to WebM.</summary>
    private static string Ivf(string rel) => Reference.Media("vpx-" + Path.GetFileNameWithoutExtension(rel) + ".webm", $"-i {Reference.Fate(rel)} -c copy");

    private static string Vp8(string name, string source, string options) => Reference.Media($"vpx-vp8-{name}.webm", $"{source} -t 1.2 -pix_fmt yuv420p -c:v libvpx {options}", systemFFmpeg: true);

    [Fact]
    public void Vp8Vectors()
    {
        for (int i = 1; i <= 17; i++) Reference.AssertSame(Ivf($"vp8-test-vectors-r1/vp80-00-comprehensive-{i:000}.ivf"), Hash);
    }

    [Fact]
    public void Vp8Samples()
    {
        Reference.AssertSame(Ivf("vp8/sintel-signbias.ivf"), Hash);
        Reference.AssertSame(Reference.Fate("vp8/RRSF49-short.webm"), Hash);
        Reference.AssertSame(Reference.Fate("vp8_alpha/vp8_video_with_alpha.webm"), Hash);
    }

    [Fact]
    public void Vp8Generated()
    {
        for (int p = 0; p < 4; p++) Reference.AssertSame(Vp8($"profile{p}", $"{Tests}351x287", $"-profile:v {p} -b:v 300k -auto-alt-ref 1 -lag-in-frames 16"), Hash);
        Reference.AssertSame(Vp8("slices", $"{Fractal}640x360", "-error-resilient 1 -slices 8 -b:v 200k -sharpness 5"), Hash);
        Reference.AssertSame(Vp8("hq", $"{Fractal}320x180", "-b:v 4M"), Hash);
        Reference.AssertSame(Vp8("tiny", $"{Tests}16x16", "-b:v 50k"), Hash);
        Reference.AssertSame(Vp8("thin", $"{Tests}33x2", "-b:v 50k"), Hash);
    }

    [Fact]
    public void Vp7() => Reference.AssertSame(Reference.Fate("vp7/potter-40.vp7"), Hash + " -frames:v 200");

    [Fact]
    public void FuzzVp8()
    {
        Fuzz.Run(Vp8("profile0", $"{Tests}351x287", "-profile:v 0 -b:v 300k -auto-alt-ref 1 -lag-in-frames 16"), 60);
        Fuzz.Run(Vp8("profile3", $"{Tests}351x287", "-profile:v 3 -b:v 300k -auto-alt-ref 1 -lag-in-frames 16"), 60);
        Fuzz.Run(Reference.Fate("vp7/potter-40.vp7"), 40, maxFrames: 40);
    }

    private const string AlphaPattern = ",format=rgba,geq=r='r(X,Y)':g='g(X,Y)':b='b(X,Y)':a='mod(X*3+Y*2+N*20,256)'";

    private static string Webp(string name, string args) => Reference.Media($"vpx-{name}.webp", "-f lavfi -i " + args, systemFFmpeg: true);

    [Fact]
    public void WebpStill()
    {
        foreach (string f in new[] { "rgb_lossless", "rgb_lena_lossless", "rgba_lossless", "dual_transform", "rgb_q80", "rgba_q80" })
            Reference.AssertSame(Reference.Fate($"webp/{f}.webp"), Hash);
        Reference.AssertSame(Webp("alpha", $"testsrc2=s=131x97{AlphaPattern} -frames:v 1 -quality 60"), Hash);
        Reference.AssertSame(Webp("alpha100", $"testsrc2=s=131x97{AlphaPattern} -frames:v 1 -quality 100 -compression_level 0"), Hash);
        Reference.AssertSame(Webp("large", "mandelbrot=s=1280x720 -frames:v 1 -quality 90"), Hash);
    }

    [Fact]
    public void WebpAnimated()
    {
        foreach (string f in new[] { "anim", "anim_rgb_yuv", "anim_yuv_rgb" })
        {
            Reference.AssertSame(Reference.Fate($"webp/{f}.webp"), Hash, "-reinit_filter 0");
            Reference.AssertSame(Reference.Fate($"webp/{f}.webp"), "-c copy -f framecrc");
        }
        Reference.AssertSame(Webp("anim", $"testsrc2=s=161x121:d=1{AlphaPattern} -c:v libwebp_anim -quality 50"), Hash);
        Reference.AssertSame(Webp("animbg", $"testsrc2=s=161x121:d=0.4{AlphaPattern} -c:v libwebp_anim -quality 50"), Hash, "-usebgcolor 1 -ignore_loop 1 -default_delay 50 -min_delay 45");
    }

    [Fact]
    public void FuzzWebp()
    {
        foreach (string f in new[] { "anim_rgb_yuv", "anim_yuv_rgb", "rgba_q80", "rgb_q80", "rgba_lossless" }) Fuzz.Run(Reference.Fate($"webp/{f}.webp"), 60, maxFrames: 20);
    }

    /// <summary>A vector with six tap filter in a block one sample right of the top left corner of a plane.</summary>
    [Fact]
    public void DamagedVp8AtOrigin() => Reference.AssertDamagedSame("vp8_alpha/vp8_video_with_alpha.webm", "4759:178", "-frames:v 30 -f framecrc");

    /// <summary>The first is a transform of ten coefficients that overflows, the second a key frame that fails after the size is set.</summary>
    [Theory]
    [InlineData("flash-vp6/clip1024.flv", "298:172 2989:59 4875:20", "-frames:v 20 -f framecrc")]
    [InlineData("vp6/interlaced32x32.avi", "8214:8", "-max_error_rate 1 -f framecrc")]
    public void DamagedVp6(string file, string errors, string args) => Reference.AssertDamagedSame(file, errors, args);

    /// <summary>The key frame flags of an AVI index are wrong: the parser reads them from the frames.</summary>
    [Fact]
    public void Vp6KeyFramesInAvi() => Reference.AssertDamagedSame("vp6/interlaced32x32.avi", "63798:0 63814:16", "-c copy -f framecrc");

    /// <summary>A lossless picture with an unknown version, whose size still counts.</summary>
    [Fact]
    public void DamagedWebp() => Reference.AssertDamagedSame("webp/rgb_lena_lossless.webp", "24:32", "-max_error_rate 1 -f framecrc");

    /// <summary>A canvas with an invalid size: no frame can be decoded, which fails the command.</summary>
    [Fact]
    public void WebpInvalidCanvas()
    {
        byte[] d = File.ReadAllBytes(Reference.Fate("webp/anim_yuv_rgb.webp"));
        (d[25], d[28]) = ((byte)(d[25] ^ 224), (byte)(d[28] ^ 160));
        string tmp = Path.Combine(Path.GetTempPath(), $"sff-canvas-{Environment.ProcessId}.webp");
        File.WriteAllBytes(tmp, d);
        try
        {
            Assert.ThrowsAny<Exception>(() => Reference.Ref(tmp, Hash));
            Assert.ThrowsAny<Exception>(() => Reference.Net(tmp, Hash));
        }
        finally { File.Delete(tmp); }
    }

    /// <summary>40x1 pixels with predictor mode 20: the first row never uses the coded modes.</summary>
    [Fact]
    public void WebpInvalidModeInFirstRow()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"sff-mode-{Environment.ProcessId}.webp");
        File.WriteAllBytes(tmp, Convert.FromHexString("5249464620000000574542505650384C140000002F27000010815214A0000528002A539E1A15B900"));
        try { Reference.AssertSame(tmp, Hash); }
        finally { File.Delete(tmp); }
    }
}
