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

    /// <summary>-flags2 skip_manual leaves encoder delay and padding in the frames and passes them on as side data.</summary>
    [Theory]
    [InlineData("gapless/gapless.mp3")]
    [InlineData("aac/sbr_edit_end.mp4")]
    [InlineData("vorbis/mono_small.ogg")]
    [InlineData("wmav2/wma2-8000-mono.wma")]
    [InlineData("wmapro/end_discard.mkv")]
    public void SkipManual(string sample)
    {
        const string In = "-flags2 skip_manual", Out = "-map 0:a -c:a pcm_f32le -f framecrc";
        Assert.Equal(SideData(Ref(Fate(sample), Out, In)), SideData(Net(Fate(sample), Out, In)));
        Assert.InRange(CompareFloat(Fate(sample), "-map 0:a", inArgs: In).Snr, 90, double.PositiveInfinity);

        static string[] SideData(byte[] b) =>
            [.. Encoding.Latin1.GetString(b).Split('\n').Select(static l => l.StartsWith('#') ? l : string.Join(',', l.Split(',').Where(static (_, i) => i != 5)))];
    }

    [Theory]
    [InlineData("-flags qscale -global_quality 200")]
    [InlineData("-aac_coder twoloop -flags +qscale -global_quality 60")]
    public void AacQualityFlag(string options) =>
        AssertSame(Media("review-pulses.wav", "-f lavfi -i aevalsrc=exprs='if(eq(mod(n\\,3000)\\,0)\\,1\\,0)|sin(n/20)/3':s=48000:d=1 -c:a pcm_f32le"), $"-c:a aac {options} -f framecrc", "-cpuflags 0");
}
