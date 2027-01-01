namespace SharpFF.Tests;

public class Vp9Tests
{
    private const string Hash = "-map 0:v:0 -f framemd5";

    private static void Vector(string name) => Reference.AssertSame(Reference.Fate($"vp9-test-vectors/{name}.webm"), Hash);

    private static string Vp9(string name, string size, string options) => Reference.Media($"vpx-vp9-{name}.webm",
        $"-f lavfi -i testsrc2=s={size}:r=25:d=0.6,noise=alls=12:allf=t -c:v libvpx-vp9 -deadline realtime -cpu-used 5 {options}", systemFFmpeg: true);

    [Fact]
    public void Quantizer()
    {
        for (int q = 0; q < 64; q += 7) Vector($"vp90-2-00-quantizer-{q:00}");
        for (int s = 1; s <= 7; s++) Vector($"vp90-2-01-sharpness-{s}");
    }

    [Fact]
    public void SmallSizes()
    {
        int[] sizes = [8, 10, 16, 18, 32, 34, 64, 66];
        for (int i = 0; i < 64; i += 3) Vector($"vp90-2-02-size-{sizes[i >> 3]:00}x{sizes[i & 7]:00}");
    }

    [Fact]
    public void LargeSizes()
    {
        int[] sizes = [196, 198, 200, 202, 208, 210, 224, 226];
        for (int i = 0; i < 64; i += 5) Vector($"vp90-2-03-size-{sizes[i >> 3]}x{sizes[i & 7]}");
    }

    [Fact]
    public void Features()
    {
        foreach (string f in new[]
        {
            "03-deltaq", "06-bilinear", "09-lf_deltas", "10-show-existing-frame", "10-show-existing-frame2", "15-segkey_adpq", "16-intra-only", "2pass-akiyo",
            "parallelmode-akiyo", "segmentation-aq-akiyo", "segmentation-sf-akiyo", "tiling-pedestrian", "trac3849", "trac4359",
        })
            Vector("vp90-2-" + f);
    }

    [Fact]
    public void Profiles()
    {
        foreach (string f in new[] { "yuv422", "yuv440", "yuv444" })
        {
            Vector("vp91-2-04-" + f);
            Vector("vp93-2-20-10bit-" + f);
            Vector("vp93-2-20-12bit-" + f);
        }
        Vector("vp92-2-20-10bit-yuv420");
        Vector("vp92-2-20-12bit-yuv420");
    }

    /// <summary>References of another size.</summary>
    [Fact]
    public void Resize() => Reference.AssertSame(
        Reference.Media("vpx-vp9-resize.webm", $"-i {Reference.Fate("vp9-test-vectors/vp90-2-05-resize.ivf")} -c copy"), "-map 0:v:0 -noautoscale -f framemd5");

    [Fact]
    public void Generated()
    {
        foreach (var (name, size, options) in new[]
        {
            ("lossless", "176x144", "-lossless 1"), ("lossless444", "131x77", "-lossless 1 -pix_fmt yuv444p"), ("lossless12", "176x144", "-lossless 1 -pix_fmt yuv420p12le"),
            ("odd", "355x201", "-b:v 300k"), ("tiny", "9x7", "-b:v 50k"), ("tiles", "1100x300", "-b:v 900k -tile-columns 2 -tile-rows 1"),
            ("gbr", "320x180", "-b:v 200k -pix_fmt gbrp"), ("422p10", "321x181", "-b:v 200k -pix_fmt yuv422p10le"), ("440p12", "320x180", "-b:v 200k -pix_fmt yuv440p12le"),
            ("er", "320x180", "-b:v 200k -error-resilient 1 -frame-parallel 1"), ("arf", "320x180", "-deadline good -cpu-used 3 -b:v 200k -auto-alt-ref 1 -lag-in-frames 12"),
        })
            Reference.AssertSame(Vp9(name, size, options), Hash);
    }

    [Fact]
    public void FuzzVp9()
    {
        Fuzz.Run(Vp9("odd", "355x201", "-b:v 300k"), 90);
        Fuzz.Run(Vp9("422p10", "321x181", "-b:v 200k -pix_fmt yuv422p10le"), 45);
        Fuzz.Run(Vp9("lossless444", "131x77", "-lossless 1 -pix_fmt yuv444p"), 45);
        Fuzz.Run(Vp9("tiles", "1100x300", "-b:v 900k -tile-columns 2 -tile-rows 1"), 30);
        Fuzz.Run(Reference.Fate("vp9-test-vectors/vp90-2-16-intra-only.webm"), 45, maxFrames: 30);
        Fuzz.Run(Reference.Media("vpx-vp9-resize.webm", $"-i {Reference.Fate("vp9-test-vectors/vp90-2-05-resize.ivf")} -c copy"), 60);
    }

    /// <summary>The whole header is checked before it changes anything: padding bits that are not zero leave the frame out.</summary>
    [Fact]
    public void DamagedHeader() => Reference.AssertDamagedSame("vp9-test-vectors/vp90-2-02-size-34x64.webm", "975:62", "-f framecrc");
}
