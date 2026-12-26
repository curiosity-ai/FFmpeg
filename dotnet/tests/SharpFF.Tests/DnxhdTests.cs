using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>DNxHD and DNxHR decoder, parser and raw demuxer/muxer.</summary>
public class DnxhdTests
{
    private static string Source(string size) => $"-f lavfi -i testsrc2=s={size}:r=25:d=0.12,noise=alls=12:allf=t -c:v dnxhd ";

    private static void Same(string path)
    {
        AssertSame(path, "-map 0:v:0 -f framemd5");
        AssertSame(path, "-map 0:v:0 -c copy -f framecrc");
    }

    [Theory]
    [InlineData("dnxhd100_cid1260.mov")]
    [InlineData("dnxhr444_cid1270.mov")]
    [InlineData("dnxhr_cid1271_12bit.mov")]
    [InlineData("dnxhr_cid1274.dnxhr")]
    [InlineData("prefix-256x1536.dnxhr")]
    [InlineData("prefix-256x1716.dnxhr")]
    [InlineData("prefix-256x2048.dnxhr")]
    [InlineData("prefix-256x2160.dnxhr")]
    [InlineData("prefix-256x3212.dnxhr")]
    public void Fate(string name) => Same(Reference.Fate("dnxhd/" + name));

    [Theory]
    [InlineData("1080p8.dnxhd", "1920x1080", "-b:v 120M -pix_fmt yuv422p")]
    [InlineData("1080p8-36.mov", "1920x1080", "-b:v 36M -pix_fmt yuv422p")]
    [InlineData("1080p10.mov", "1920x1080", "-b:v 185M -pix_fmt yuv422p10le")]
    [InlineData("1080i8.mov", "1920x1080", "-b:v 120M -pix_fmt yuv422p -flags +ildct")]
    [InlineData("1080i10.dnxhd", "1920x1080", "-b:v 185M -pix_fmt yuv422p10le -flags +ildct")]
    [InlineData("720p10.mov", "1280x720", "-b:v 90M -pix_fmt yuv422p10le")]
    [InlineData("720p8.mov", "1280x720", "-b:v 60M -pix_fmt yuv422p")]
    [InlineData("hr-lb.dnxhr", "640x360", "-profile:v dnxhr_lb -pix_fmt yuv422p")]
    [InlineData("hr-sq.mov", "640x360", "-profile:v dnxhr_sq -pix_fmt yuv422p")]
    [InlineData("hr-hq.dnxhr", "2048x1152", "-profile:v dnxhr_hq -pix_fmt yuv422p")]
    [InlineData("hr-hqx.mov", "640x360", "-profile:v dnxhr_hqx -pix_fmt yuv422p10le")]
    [InlineData("hr-444.mov", "640x360", "-profile:v dnxhr_444 -pix_fmt yuv444p10le")]
    [InlineData("hr-rgb.mov", "640x360", "-profile:v dnxhr_444 -pix_fmt gbrp10le")]
    public void Generated(string name, string size, string args) => Same(Media("dnx-" + name, Source(size) + args));

    [Fact]
    public void RawMuxer() => AssertSame(Media("dnx-hr-sq.mov", Source("640x360") + "-profile:v dnxhr_sq -pix_fmt yuv422p"), "-c copy -f dnxhd");

    [Theory]
    [InlineData("hr-lb.dnxhr", "-profile:v dnxhr_lb -pix_fmt yuv422p")]
    [InlineData("hr-444.mov", "-profile:v dnxhr_444 -pix_fmt yuv444p10le")]
    public void Damaged(string name, string args) => VideoFuzz.Run(Media("dnx-" + name, Source("640x360") + args), 12);
}
