using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Small demuxers and the parsers of codecs without a decoder: packets must be those of the reference.</summary>
public class MiscFormatTests
{
    private const string Copy = "-map 0 -c copy -f framecrc";

    [Theory]
    [InlineData("iv8/zzz-partial.mpg")]
    [InlineData("pva/PVA_test-partial.pva")]
    [InlineData("cavs/avsplus-user-data.ts")]
    [InlineData("av1-test-vectors/av1-1-b8-22-svc-L1T2.ivf")]
    [InlineData("gsm/ciao.wav")]
    [InlineData("cavs/cavs.mpg")]
    [InlineData("mov/mov-t35-cdsc-track.mp4")]
    [InlineData("prores/gray.mov")]
    public void Demux(string sample) => AssertSame(Fate(sample), Copy);

    [Theory]
    [InlineData("ac3")]
    [InlineData("eac3")]
    [InlineData("mp2")]
    public void Spdif(string codec) => AssertSame(Media($"misc-{codec}.spdif", $"-f lavfi -i sine=d=2:r=48000 -ac 2 -b:a 192k -c:a {codec} -f spdif"), Copy);

    [Fact]
    public void RawDts()
    {
        string f = Media("misc-dca.dts", "-f lavfi -i sine=d=2:r=48000 -ac 2 -strict -2 -c:a dca");
        AssertSamePackets(f);
        AssertSamePackets(Fate("dts/dts.ts"));
        DemuxFuzz.Run(f, 15);
    }

    /// <summary>Without the header lines: C takes the channel layout from its decoder, which the port does not have.</summary>
    private static void AssertSamePackets(string file)
    {
        string r = Packets(Ref(file, Copy)), n = Packets(Net(file, Copy));
        Assert.NotEmpty(r);
        Assert.Equal(r, n);

        static string Packets(byte[] text) => string.Join('\n', System.Text.Encoding.Latin1.GetString(text).Split('\n').Where(static l => !l.StartsWith('#')));
    }

    /// <summary>AAC as LATM in a transport stream (mpegts_flags=latm) and in FLV with a program config element.</summary>
    [Theory]
    [InlineData("aac/al04_44.mp4")]
    [InlineData("aac/ap05_48.mp4")]
    public void LatmInTs(string sample) => AssertSame(Fate(sample), "-map 0:a -c copy -mpegts_flags latm -f mpegts");

    [Fact]
    public void AdtsPceInFlv() =>
        AssertSame(Media("misc-pce.aac", $"-i {Fate("aac/al22_chCfg0PCE_44.mp4")} -c copy -f adts"), "-c copy -f flv");

    [Fact]
    public void AnnexBHevcInFlv() =>
        AssertSame(Media("misc-hevc.ts", $"-i {Fate("mkv/dovi-p7-hvce.mkv")} -map 0:v:0 -frames:v 10 -c copy"), "-c copy -f flv");

    [Theory]
    [InlineData("iv8/zzz-partial.mpg")]
    [InlineData("pva/PVA_test-partial.pva")]
    [InlineData("mov/mov-t35-cdsc-track.mp4")]
    public void Damaged(string sample) => DemuxFuzz.Run(Fate(sample), 15);
}
