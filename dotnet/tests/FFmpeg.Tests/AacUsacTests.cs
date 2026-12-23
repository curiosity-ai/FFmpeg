using static FFmpeg.Tests.Reference;

namespace FFmpeg.Tests;

/// <summary>USAC (xHE-AAC) decoding of the conformance streams in FATE.</summary>
public class AacUsacTests
{
    [Theory]
    [InlineData("aac/usac/Fd_1_c1_0x03.mp4")]
    [InlineData("aac/usac/Fd_1_c1_0x04.mp4")]
    [InlineData("aac/usac/Fd_2_c1_0x03.mp4")]
    [InlineData("aac/usac/Fd_2_c1_0x05.mp4")]
    [InlineData("aac/usac/Fd_2_c1_Tns_0x04.mp4")]
    [InlineData("aac/usac/Ext_2_c1_Ln_0x03.mp4")]
    [InlineData("aac/usac/xhe_target_level.m4a")]
    [InlineData("aac/Fd_2_c1_Ms_0x01.mp4")]
    [InlineData("aac/Fd_2_c1_Ms_0x04.mp4")]
    public void Conformance(string sample)
    {
        string path = Fate(sample);
        AssertSame(path, "-c copy -f framecrc");
        var (max, snr) = CompareFloat(path, "-map 0:a:0");
        Assert.True(snr >= 90 && max <= 1.0 / (1 << 14), $"{path}: snr {snr:F1} dB, max {max:g3}");
    }

    [Fact]
    public void Corrupted()
    {
        AudioFuzz.Run(Fate("aac/usac/Fd_1_c1_0x03.mp4"));
        AudioFuzz.Run(Fate("aac/usac/Fd_2_c1_Tns_0x04.mp4"));
        AudioFuzz.Run(Fate("aac/usac/xhe_target_level.m4a"));
    }
}
