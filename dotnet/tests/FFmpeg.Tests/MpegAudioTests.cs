using static FFmpeg.Tests.Reference;

namespace FFmpeg.Tests;

public class MpegAudioTests
{
    private const string Source = "-f lavfi -i aevalsrc=0.4*sin(2*PI*(200+t*300)*t)+0.25*sin(2*PI*1330*t)*sin(3*t)+0.2*(random(0)-0.5)*gt(mod(t\\,0.7)\\,0.6)|0.3*sin(2*PI*(350+t*100)*t)+0.2*sin(2*PI*5000*t)*gt(mod(t\\,0.31)\\,0.29):s=44100:d=6 ";

    private static string Mp3(string name, string args) => Media(name, Source + args, systemFFmpeg: true);

    private static void Same(string path, string refDecoder = "mp3float")
    {
        AssertSame(path, "-map 0:a:0 -c copy -f framecrc");
        var (max, snr) = CompareFloat(path, "-map 0:a:0", refDecoder);
        Assert.True(snr >= 90 && max <= 1.0 / (1 << 14), $"{path}: snr {snr:F1} dB, max {max:g3}");
    }

    [Theory]
    [InlineData("cbr128.mp3", "-c:a libmp3lame -b:a 128k")]
    [InlineData("vbr3.mp3", "-c:a libmp3lame -q:a 3 -metadata title=Test")]
    [InlineData("lsf.mp3", "-ar 22050 -c:a libmp3lame -b:a 48k")]
    [InlineData("mpeg25mono.mp3", "-ar 11025 -ac 1 -c:a libmp3lame -b:a 16k")]
    [InlineData("mono320.mp3", "-ar 48000 -ac 1 -c:a libmp3lame -b:a 320k")]
    [InlineData("low32.mp3", "-ar 32000 -c:a libmp3lame -b:a 40k")]
    public void Lame(string name, string args) => Same(Mp3(name, args));

    [Theory]
    [InlineData("l2.mp2", "-ar 48000 -c:a mp2 -b:a 192k")]
    [InlineData("l2low.mp2", "-ar 44100 -c:a mp2 -b:a 64k")]
    [InlineData("l2lsf.mp2", "-ar 24000 -c:a mp2 -b:a 64k")]
    public void Layer2(string name, string args) => Same(Mp3(name, args), "mp2float");

    [Theory]
    [InlineData("mp3-conformance/compl.bit")]
    [InlineData("mp3-conformance/he_32khz.bit")]
    [InlineData("mp3-conformance/he_44khz.bit")]
    [InlineData("mp3-conformance/he_48khz.bit")]
    [InlineData("mp3-conformance/hecommon.bit")]
    [InlineData("mp3-conformance/si.bit")]
    [InlineData("mp3-conformance/si_block.bit")]
    [InlineData("mp3-conformance/sin1k0db.bit")]
    [InlineData("mpegaudio/extra_overread.mp3")]
    [InlineData("gapless/gapless.mp3")]
    [InlineData("gapless/gapless-itunes.mp3")]
    [InlineData("id3v2/id3v2_priv.mp3")]
    [InlineData("id3v2/lang_xxx.mp3")]
    [InlineData("audiomatch/square3.mp3")]
    public void Fate(string path) => Same(Reference.Fate(path));

    [Fact]
    public void Seek()
    {
        AudioFuzz.SeekMatches(Mp3("vbr3.mp3", "-c:a libmp3lame -q:a 3 -metadata title=Test"), 3, 12, 1e-6);
        AudioFuzz.SeekMatches(Mp3("l2.mp2", "-ar 48000 -c:a mp2 -b:a 192k"), 3, 3, 1e-6);
    }

    [Fact]
    public void Damaged()
    {
        AudioFuzz.Run(Mp3("cbr128.mp3", "-c:a libmp3lame -b:a 128k"));
        AudioFuzz.Run(Mp3("lsf.mp3", "-ar 22050 -c:a libmp3lame -b:a 48k"));
        AudioFuzz.Run(Mp3("l2.mp2", "-ar 48000 -c:a mp2 -b:a 192k"));
    }
}
