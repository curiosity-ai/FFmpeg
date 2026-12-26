using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>LOAS/LATM: demuxer, parser, decoder and muxer.</summary>
public class AacLatmTests
{
    private static void Same(string path)
    {
        var (max, snr) = CompareFloat(path, "-map 0:a:0");
        Assert.True(snr >= 90 && max <= 1.0 / (1 << 14), $"{path}: snr {snr:F1} dB, max {max:g3}");
    }

    /// <summary>LC (default and PCE layouts), SBR, PS and Main profile streams packed by the reference muxer.</summary>
    [Theory]
    [InlineData("al04_44", 20)]
    [InlineData("al17_44", 1)]
    [InlineData("al22_chCfg0PCE_44", 3)]
    [InlineData("am05_44", 20)]
    [InlineData("al_sbr_cm_48_2", 20)]
    [InlineData("al_sbr_ps_06_new", 5)]
    public void Files(string sample, int interval)
    {
        string mp4 = Fate($"aac/{sample}.mp4");
        string latm = Media($"latm-{sample}.latm", $"-i {mp4} -map 0:a:0 -c copy -smc-interval {interval} -f latm");
        AssertSame(latm, "-c copy -f framecrc");
        AssertSame(latm, "-c copy -f latm");
        Same(latm);
        AssertSame(mp4, $"-map 0:a:0 -c copy -smc-interval {interval} -f latm");
    }

    /// <summary>ADTS input goes through aac_adtstoasc.</summary>
    [Theory]
    [InlineData("aac/ct_faac-adts.aac")]
    [InlineData("aac/foo.aac")]
    public void FromAdts(string sample) => AssertSame(Fate(sample), "-c copy -f latm");

    /// <summary>Transport and program streams, one with a change from stereo to 5.1.</summary>
    [Theory]
    [InlineData("aac/latm_stereo_to_51.ts")]
    [InlineData("aac/latm_000000001180bc60.mpg")]
    public void Broadcast(string sample)
    {
        string path = Fate(sample);
        AssertSame(path, "-map 0:a:0 -c copy -f framecrc");
        Same(path);
    }

    [Fact]
    public void Corrupted()
    {
        AudioFuzz.Run(Media("latm-al04_44.latm", $"-i {Fate("aac/al04_44.mp4")} -map 0:a:0 -c copy -smc-interval 20 -f latm"));
        AudioFuzz.Run(Media("latm-al_sbr_ps_06_new.latm", $"-i {Fate("aac/al_sbr_ps_06_new.mp4")} -map 0:a:0 -c copy -smc-interval 5 -f latm"));
    }
}
