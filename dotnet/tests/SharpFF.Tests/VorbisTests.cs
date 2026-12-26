using System.Text;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

public class VorbisTests
{
    private const string Source = "-f lavfi -i aevalsrc=0.3*sin(440*t*2*PI)*sin(t*3)|0.2*sin(t*t*800)+0.1*random(0):s=44100:d=5 ";

    private static string Make(string name, string args) => Media("vorbis-" + name, Source + args + " -c:a libvorbis", systemFFmpeg: true);

    /// <summary>Samples within the tolerance of the float codecs, and the same frame timing.</summary>
    internal static void Same(string path, string args = "-map 0:a:0", double maxDiff = 1.0 / 16384, string inArgs = "")
    {
        var (max, snr) = CompareFloat(path, args, inArgs: inArgs);
        Assert.True(max <= maxDiff && snr >= 90, $"{path}: max {max}, snr {snr}");
        Assert.Equal(Timing(Ref(path, args + " -f framecrc", inArgs)), Timing(Net(path, args + " -f framecrc", inArgs)));
        static string Timing(byte[] b) => string.Join('\n', Encoding.Latin1.GetString(b).Split('\n').Select(static l => l.StartsWith('#') ? l : l[..Math.Max(l.LastIndexOf(','), 0)]));
    }

    [Theory]
    [InlineData("q0.ogg", "-q:a 0")]
    [InlineData("q10.ogg", "-q:a 10")]
    [InlineData("mono8k.ogg", "-ac 1 -ar 8000")]
    [InlineData("96k.ogg", "-ar 96000 -q:a 5")]
    [InlineData("3ch.ogg", "-af pan=3.0|FL=c0|FR=c1|FC=0.5*c0+0.5*c1")]
    [InlineData("5ch.ogg", "-af pan=5.0(side)|FL=c0|FR=c1|FC=0.5*c0|SL=0.3*c1|SR=0.2*c0 -channel_layout 5.0")]
    [InlineData("51.ogg", "-af pan=5.1|FL=c0|FR=c1|FC=0.5*c0|LFE=0.1*c1|BL=0.3*c1|BR=0.2*c0")]
    [InlineData("71.ogg", "-af pan=7.1|FL=c0|FR=c1|FC=0.5*c0|LFE=0.1*c1|BL=0.3*c1|BR=0.2*c0|SL=0.1*c0|SR=0.7*c1")]
    [InlineData("q4.mkv", "-q:a 4")]
    public void Generated(string name, string args) => Same(Make(name, args));

    [Theory]
    [InlineData("1.0-test_small")]
    [InlineData("1.0.1-test_small")]
    [InlineData("6")]
    [InlineData("beta3-test_small")]
    [InlineData("beta4-test_small")]
    [InlineData("chain-test1_small")]
    [InlineData("chain-test2_small")]
    [InlineData("highrate-test_small")]
    [InlineData("lsp-test_small")]
    [InlineData("lsp-test2_small")]
    [InlineData("lsp-test3_small")]
    [InlineData("lsp-test4_small")]
    [InlineData("mono_small")]
    [InlineData("moog_small")]
    [InlineData("rc1-test_small")]
    [InlineData("rc2-test_small")]
    [InlineData("rc2-test2_small")]
    [InlineData("rc3-test_small")]
    [InlineData("sleepzor_small")]
    [InlineData("test-short2_small")]
    [InlineData("vorbis_chapter_extension_demo")]
    public void Fate(string name) => Same(Reference.Fate($"vorbis/{name}.ogg"));

    [Fact]
    public void ChainedLinks() => Same(Reference.Fate("ogg-vorbis/chained-meta.ogg"));

    [Fact]
    public void Seek() => AudioFuzz.SeekMatches(Make("q4.mkv", "-q:a 4"), 2.5, 2, 1e-6);

    [Fact]
    public void Fuzz()
    {
        AudioFuzz.Run(Make("q4.mkv", "-q:a 4"));
        AudioFuzz.Run(Make("51.ogg", "-af pan=5.1|FL=c0|FR=c1|FC=0.5*c0|LFE=0.1*c1|BL=0.3*c1|BR=0.2*c0"));
        AudioFuzz.Run(Reference.Fate("vorbis/lsp-test_small.ogg"));
    }
}
