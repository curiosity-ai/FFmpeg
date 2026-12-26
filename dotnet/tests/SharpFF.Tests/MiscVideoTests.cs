using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Small decoders of SharpFF.Codec/MiscVideo against the reference.</summary>
public class MiscVideoTests
{
    [Theory]
    [InlineData("msrle/Search-RLE.avi")]
    [InlineData("msrle/clock.avi")]
    [InlineData("cram/skating.avi")]
    [InlineData("cram/clock-cram16.avi")]
    [InlineData("rscc/8bpp.avi")]
    [InlineData("rscc/16bpp_555.avi")]
    [InlineData("rscc/24bpp.avi")]
    [InlineData("rscc/32bpp.avi")]
    [InlineData("rscc/pip.avi")]
    [InlineData("cljr/testcljr-partial.avi")]
    [InlineData("cllc/sample-cllc-argb.avi")]
    [InlineData("cllc/sample-cllc-rgb.avi")]
    [InlineData("cllc/sample-cllc-yuy2-noblock.avi")]
    [InlineData("canopus/hq.avi")]
    [InlineData("canopus/hqa.avi")]
    [InlineData("canopus/hq25i.avi")]
    [InlineData("canopus/hqx422.avi")]
    [InlineData("canopus/hqx422a.avi")]
    [InlineData("qtrle/Animation-Monochrome.mov")]
    [InlineData("qtrle/Animation-4Greys.mov")]
    [InlineData("qtrle/Animation-16Greys.mov")]
    [InlineData("qtrle/Animation-4bit-clut36.mov")]
    [InlineData("qtrle/Animation-4bit-palette-change.mov")]
    [InlineData("qtrle/Animation-8bit-clut127.mov")]
    [InlineData("qtrle/criticalpath-credits.mov")]
    [InlineData("qtrle/mr-cork-rle.mov")]
    [InlineData("qtrle/aletrek-rle.mov")]
    [InlineData("qtrle/ultra_demo_720_480_32bpp_rle.mov")]
    public void Fate(string sample) => AssertSame(Reference.Fate(sample), "-map 0:v:0 -f framecrc");

    /// <summary>Widths that are not multiples of a block, all depths of the C encoders.</summary>
    [Theory]
    [InlineData("msrle", "pal8", "avi")]
    [InlineData("msvideo1", "rgb555le", "avi")]
    [InlineData("cljr", "yuv411p", "avi")]
    [InlineData("qtrle", "gray", "mov")]
    [InlineData("qtrle", "rgb555be", "mov")]
    [InlineData("qtrle", "rgb24", "mov")]
    [InlineData("qtrle", "argb", "mov")]
    public void Encoded(string codec, string format, string container)
    {
        foreach (string size in codec == "msvideo1" ? new[] { "160x120" } : ["160x120", format == "gray" ? "76x35" : "77x35"])
        {
            string f = Media($"misc-{codec}-{format}-{size}.{container}", $"-f lavfi -i testsrc=s={size}:r=10:d=2 -strict -1 -pix_fmt {format} -c:v {codec}");
            AssertSame(f, "-f framecrc");
        }
    }

    [Theory]
    [InlineData("msrle/Search-RLE.avi")]
    [InlineData("cram/clock-cram16.avi")]
    [InlineData("rscc/8bpp.avi")]
    [InlineData("canopus/hqx422.avi")]
    [InlineData("canopus/hqa.avi")]
    [InlineData("canopus/hq25i.avi")]
    [InlineData("qtrle/Animation-4bit-clut36.mov")]
    [InlineData("qtrle/Animation-8bit-clut127.mov")]
    [InlineData("qtrle/aletrek-rle.mov")]
    [InlineData("cllc/sample-cllc-argb.avi")]
    public void Damaged(string sample) => Fuzz.Run(Reference.Fate(sample), 24, maxFrames: 4);
}
