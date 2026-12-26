namespace SharpFF.Tests;

/// <summary>Monkey's Audio against the reference (tests/fate/monkeysaudio.mak).</summary>
public class ApeTests
{
    private const string Dir = "lossless-audio/";

    public static TheoryData<string> Samples
    {
        get
        {
            var d = new TheoryData<string>("luckynight-partial", "NoLegacy-cut", "sine-24bit-mac1326-c5000", "sine-24bit-mono-mac1326-c5000",
                "24bit-interim-mono-fast", "24bit-interim-mono-continuation", "24bit-interim-stereo");
            foreach (string version in (string[])["380", "388", "389b1", "391b1", "392b2", "394b1"])
                foreach (string level in (string[])["2000", "4000"]) d.Add($"luckynight-mac{version}-c{level}");
            return d;
        }
    }

    [Theory, MemberData(nameof(Samples))]
    public void Decodes(string name)
    {
        string file = Reference.Fate(Dir + name + ".ape");
        Reference.AssertSame(file, "-map 0 -c copy -f framecrc");
        Reference.AssertSame(file, "-f framecrc");
    }

    /// <summary>In 24-bit files the rounding of the encoder is found by trial, in steps of max_samples.</summary>
    [Theory]
    [InlineData("24bit-interim-mono-fast")]
    [InlineData("24bit-interim-mono-continuation")]
    [InlineData("24bit-interim-stereo")]
    [InlineData("sine-24bit-mac1326-c5000")]
    public void DecodesInSteps(string name)
    {
        foreach (string max in (string[])["7", "1000", "all"])
            Reference.AssertSame(Reference.Fate(Dir + name + ".ape"), "-f framecrc", "-max_samples " + max);
    }

    [Fact]
    public void ReadsTagsAndCoverArt() => Reference.AssertSame(Reference.Fate("cover_art/luckynight_cover.ape"), "-map 0 -c copy -f framecrc");

    [Theory]
    [InlineData("luckynight-mac380-c4000")]
    [InlineData("luckynight-mac388-c2000")]
    [InlineData("luckynight-mac391b1-c4000")]
    [InlineData("luckynight-partial")]
    [InlineData("24bit-interim-stereo")]
    [InlineData("24bit-interim-mono-fast")]
    public void SurvivesDamage(string name)
    {
        string file = Reference.Fate(Dir + name + ".ape");
        Fuzz.Run(file, 24);
        DemuxFuzz.Run(file, 20);
    }
}
