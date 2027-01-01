using System.Text;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Differences between C and port that a side by side review of the audio codecs found.</summary>
public class AudioReviewTests
{
    /// <summary>A copy of the first audio stream with damaged bytes inside the packets.</summary>
    private static string Damaged(string sample, int amount, string extension = "mkv") =>
        Media($"review-{Path.GetFileName(sample)}-{amount}.{extension}", $"-t 12 -i {Fate(sample)} -map 0:a:0 -c copy -bsf:a noise=amount=-{amount}");

    /// <summary>The lines of a framecrc file without the checksums.</summary>
    private static string[] Timing(byte[] b) =>
        [.. Encoding.Latin1.GetString(b).Split('\n').Select(static l => l.StartsWith('#') ? l : l[..Math.Max(l.LastIndexOf(','), 0)])];

    /// <summary>Same frames as C, and no bits of earlier frames decoded as sound after the end of a damaged one.</summary>
    [Theory]
    [InlineData("lossless-audio/luckynight-partial.wma", -10)]
    [InlineData("wmapro/8ch_nolfe.wma", 40)]
    [InlineData("wmapro/latin_192_mulitchannel_cut.wma", 25)]
    public void DamagedWmaReservoir(string sample, double snr)
    {
        string f = Damaged(sample, 4000);
        Assert.Equal(Timing(Ref(f, "-f framecrc")), Timing(Net(f, "-f framecrc")));
        Assert.InRange(CompareFloat(f).Snr, snr, double.PositiveInfinity);
    }
}
