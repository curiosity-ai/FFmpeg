using SharpFF.Codec.Aac;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

public class AacTests
{
    private const string Source = "-f lavfi -i aevalsrc=0.4*sin(2*PI*(200+t*300)*t)+0.25*sin(2*PI*1330*t)*sin(3*t)+0.2*(random(0)-0.5)*gt(mod(t\\,0.7)\\,0.6)|0.3*sin(2*PI*(350+t*100)*t)+0.2*sin(2*PI*5000*t)*gt(mod(t\\,0.31)\\,0.29):s=44100:d=5 ";

    private static string Aac(string name, string args) => Media(name, Source + "-c:a aac " + args);

    private static void Same(string path)
    {
        var (max, snr) = CompareFloat(path, "-map 0:a:0");
        Assert.True(snr >= 90 && max <= 1.0 / (1 << 14), $"{path}: snr {snr:F1} dB, max {max:g3}");
    }

    [Theory]
    [InlineData("lc44.aac", "-b:a 128k")]
    [InlineData("lc48.aac", "-ar 48000 -b:a 64k")]
    [InlineData("lc22mono.aac", "-ar 22050 -ac 1 -b:a 32k")]
    [InlineData("lc8.aac", "-ar 8000 -b:a 24k")]
    [InlineData("lc96.aac", "-ar 96000 -b:a 256k")]
    [InlineData("lc51.aac", "-ar 48000 -ac 6 -b:a 320k")]
    public void Generated(string name, string args)
    {
        string path = Aac(name, args);
        AssertSame(path, "-c copy -f framecrc");
        Same(path);
    }

    [Theory] // LC, Main, LTP, LD, ELD, SBR and PS, with PCE and multichannel layouts
    [InlineData("aac/ct_faac-adts.aac")]
    [InlineData("aac/foo.aac")]
    [InlineData("aac/id3v1.aac")]
    [InlineData("aac/id3v2_two_tags.aac")]
    [InlineData("aac/CT_DecoderCheck/File1.aac")]
    [InlineData("audiomatch/tones_afconvert_16000_stereo_aac_he2.adts")]
    [InlineData("audiomatch/tones_afconvert_44100_stereo_aac_he.adts")]
    public void FateAdts(string path)
    {
        path = Fate(path);
        AssertSame(path, "-c copy -f framecrc");
        Same(path);
    }

    [Theory]
    [InlineData("aac/al04_44.mp4")]
    [InlineData("aac/al04sf_48.mp4")]
    [InlineData("aac/al07_96.mp4")]
    [InlineData("aac/al15_44.mp4")]
    [InlineData("aac/al17_44.mp4")]
    [InlineData("aac/al22_chCfg0PCE_44.mp4")]
    [InlineData("aac/aac-sce-in-stereo.mp4")]
    [InlineData("aac/am05_44.mp4")]
    [InlineData("aac/ap05_48.mp4")]
    [InlineData("aac/er_ad6000np_44_ep0.mp4")]
    [InlineData("aac/er_eld1001np_44_ep0.mp4")]
    [InlineData("aac/er_eld2100np_48_ep0.mp4")]
    [InlineData("aac/al_sbr_cm_48_2.mp4")]
    [InlineData("aac/al_sbr_cm_48_5.1.mp4")]
    [InlineData("aac/al_sbr_ps_04_new.mp4")]
    [InlineData("aac/al_sbr_ps_06_new.mp4")]
    [InlineData("aac/al_sbr_sr_48_2_fsaac48.mp4")]
    [InlineData("aac/sbr_edit_end.mp4")]
    [InlineData("audiomatch/tones_dolby_44100_stereo_aac_he2.mp4")]
    [InlineData("audiomatch/tones_fdkaac_44100_stereo_aac_he2.m4a")]
    [InlineData("audiomatch/tones_nero_16000_mono_aac_he.m4a")]
    public void FateMp4(string path) => Same(Fate(path));

    [Fact] // the frame duration and output rate change in the middle of the stream
    public void Spliced()
    {
        string lc = Fate("audiomatch/tones_afconvert_44100_stereo_aac_lc.adts"), he = Fate("audiomatch/tones_afconvert_44100_stereo_aac_he.adts");
        string tmp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".aac");
        try
        {
            File.WriteAllBytes(tmp, [.. File.ReadAllBytes(lc), .. File.ReadAllBytes(he), .. File.ReadAllBytes(lc)]);
            AssertSame(tmp, "-c copy -f framecrc");
            Same(tmp);
        }
        finally { File.Delete(tmp); }
    }

    [Theory] // AudioSpecificConfig: plain LC, explicit HE-AAC, explicit HE-AACv2, LC with the backward compatible SBR sync extension
    [InlineData(new byte[] { 0x12, 0x10 }, 2, 44100, 2, -1, 0)]
    [InlineData(new byte[] { 0x2B, 0x92, 0x08, 0x00 }, 2, 22050, 2, 1, 44100)]
    [InlineData(new byte[] { 0xEB, 0x8A, 0x08, 0x00 }, 2, 22050, 1, 1, 44100)]
    [InlineData(new byte[] { 0x13, 0x90, 0x56, 0xE5, 0xA0 }, 2, 22050, 2, 1, 44100)]
    public void AudioSpecificConfig(byte[] data, int type, int rate, int channels, int sbr, int extRate)
    {
        Assert.True(Mpeg4AudioConfig.TryParse(data, true, out var c));
        Assert.Equal((type, rate, channels, sbr), ((int)c.ObjectType, c.SampleRate, c.Channels, c.Sbr));
        if (extRate != 0) Assert.Equal(extRate, c.ExtSampleRate);
        Assert.False(Mpeg4AudioConfig.TryParse([], true, out _));
    }

    [Fact]
    public void Header()
    {
        Assert.True(AdtsHeader.TryParse([0xFF, 0xF1, 0x50, 0x80, 0x2E, 0x7F, 0xFC], out var h));
        Assert.Equal((44100, 1024, 2, 371, false), (h.SampleRate, h.Samples, h.ChannelConfig, h.FrameLength, h.HasCrc));
        Assert.False(AdtsHeader.TryParse([0xFF, 0xF1, 0x7C, 0x80, 0x2E, 0x7F, 0xFC], out _)); // reserved rate
        Assert.False(AdtsHeader.TryParse([0xFF, 0x01, 0x50, 0x80, 0x2E, 0x7F, 0xFC], out _));
    }

    [Fact]
    public void Seek()
    {
        AudioFuzz.SeekMatches(Aac("lc22mono.aac", "-ar 22050 -ac 1 -b:a 32k"), 2.5, 2, 1);
        AudioFuzz.SeekMatches(Fate("aac/al04_44.mp4"), 3, 2, 1e-6);
        AudioFuzz.SeekMatches(Fate("audiomatch/tones_faac_44100_stereo_aac_lc.adts"), 1, 2, 1e-6);
        AudioFuzz.SeekMatches(Fate("aac/al_sbr_ps_06_new.mp4"), 5, 4, 1); // the SBR noise phase depends on the start
    }

    [Fact]
    public void Damaged()
    {
        AudioFuzz.Run(Aac("lc44.aac", "-b:a 128k"));
        AudioFuzz.Run(Aac("lc51.aac", "-ar 48000 -ac 6 -b:a 320k"));
        AudioFuzz.Run(Fate("aac/CT_DecoderCheck/File1.aac"), 40);
        AudioFuzz.Run(Fate("audiomatch/tones_afconvert_16000_stereo_aac_he2.adts"), 40);
        AudioFuzz.Run(Fate("audiomatch/tones_afconvert_44100_stereo_aac_he.adts"), 40);
        AudioFuzz.Run(Fate("aac/al_sbr_ps_04_new.mp4"), 24);
        AudioFuzz.Run(Fate("aac/er_ad6000np_44_ep0.mp4"));
        AudioFuzz.Run(Fate("aac/am05_44.mp4"));
    }
}
