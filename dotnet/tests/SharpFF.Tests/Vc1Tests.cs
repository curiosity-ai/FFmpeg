namespace SharpFF.Tests;

/// <summary>VC-1, WMV3, MSS1 and MSS2, and the vc1 and vc1test formats.</summary>
public class Vc1Tests
{
    private static string Remux(string fate) => Reference.Media("vc1rv-" + Path.GetFileNameWithoutExtension(fate) + ".mkv", $"-i {Reference.Fate(fate)} -c copy -an");

    [Theory]
    [InlineData("SA00040.vc1")]
    [InlineData("SA00050.vc1")]
    [InlineData("SA10091.vc1")]
    [InlineData("SA10143.vc1")]
    [InlineData("SA20021.vc1")]
    [InlineData("ilaced_twomv.vc1")]
    [InlineData("SMM0005.rcv")]
    [InlineData("SMM0015.rcv")]
    public void Conformance(string name)
    {
        string f = Reference.Fate("vc1/" + name);
        Reference.AssertSame(f);
        Reference.AssertSame(f, "-c copy -f framecrc");
        Reference.AssertSame(f, "-c copy -f " + (name.EndsWith(".vc1") ? "vc1" : "vc1test"));
    }

    [Theory]
    [InlineData("mss1/screen_codec.wmv")]
    [InlineData("mss2/mss2_2.wmv")]
    [InlineData("mss2/msscreencodec.wmv")]
    [InlineData("mss2/rle555.wmv")]
    [InlineData("mss2/rle555s.wmv")]
    [InlineData("mss2/rlepal.wmv")]
    [InlineData("mss2/rlepals.wmv")]
    public void Screen(string name) => Reference.AssertSame(Remux(name));

    [Theory]
    [InlineData("vc1/SA20021.vc1")]
    [InlineData("vc1/SA10143.vc1")]
    [InlineData("vc1/ilaced_twomv.vc1")]
    [InlineData("vc1/SMM0005.rcv")]
    public void Damaged(string name) => VideoFuzz.Run(Reference.Fate(name), 5);

    [Theory]
    [InlineData("vc1/SA00040.vc1", 1, 2, 3, 4, 5, 6)]
    [InlineData("vc1/SA00050.vc1", 1, 2, 3, 4, 5, 6)]
    [InlineData("vc1/SA10091.vc1", 1, 2, 3, 4, 5, 6)]
    [InlineData("vc1/SA20021.vc1", 1, 2, 3, 4, 6)] // not 5: C gives different pictures from run to run
    [InlineData("vc1/SMM0005.rcv", 1, 3, 4, 5, 6, 8)]
    [InlineData("vc1/SMM0015.rcv", 1, 2, 3, 4, 5, 6)]
    public void Concealed(string name, params int[] seeds) => VideoFuzz.Concealed(Reference.Fate(name), seeds);

    /// <summary>Encrypted, so to the decoder every picture is damaged.</summary>
    [Fact]
    public void Encrypted() => Reference.AssertSame(Reference.Fate("wmv8/wmv_drm.wmv"), "-map 0:v -f framecrc");

    [Theory]
    [InlineData("mss1/screen_codec.wmv")]
    [InlineData("mss2/msscreencodec.wmv")]
    [InlineData("mss2/rle555s.wmv")]
    [InlineData("mss2/rlepals.wmv")]
    public void ScreenDamaged(string name) => VideoFuzz.Run(Remux(name), 8);
}
