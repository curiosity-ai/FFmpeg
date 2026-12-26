using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Music and other audio codecs with their raw containers.</summary>
public class MiscAudioTests
{
    private const string Noise = "-f lavfi -i aevalsrc=exprs=0.3*sin(2*PI*440*t)+0.1*random(0)|0.28*sin(2*PI*(440+300*t)*t)+0.05*random(1):s={0}:d=3 ";
    private static string Pcm(int rate, int channels = 2, string format = "pcm_s16le") =>
        Media($"misc-{rate}-{channels}-{format}.wav", string.Format(System.Globalization.CultureInfo.InvariantCulture, Noise, rate) + $"-ac {channels} -c:a {format}");

    /// <summary>Random bits can decode to signals far above full scale: the tolerance is relative to the peak.</summary>
    internal static void SameRelative(string path)
    {
        double peak = 1;
        byte[] d = Ref(path, "-f f32le");
        for (int i = 0; i + 4 <= d.Length; i += 4) peak = Math.Max(peak, Math.Abs(BitConverter.ToSingle(d, i)));
        var (max, snr) = CompareFloat(path);
        Assert.True(max <= peak / 16384 && snr >= 90, $"{path}: max {max}, peak {peak}, snr {snr}");
    }

    [Theory]
    [InlineData("lossless-audio/als_00_2ch48k16b.mp4")]
    [InlineData("lossless-audio/als_01_2ch48k16b.mp4")]
    [InlineData("lossless-audio/als_02_2ch48k16b.mp4")]
    [InlineData("lossless-audio/als_03_2ch48k16b.mp4")]
    [InlineData("lossless-audio/als_04_2ch48k16b.mp4")]
    [InlineData("lossless-audio/als_05_2ch48k16b.mp4")]
    [InlineData("lossless-audio/als_07_2ch192k32bF.mp4")]
    [InlineData("lossless-audio/als_09_512ch2k16b.mp4")]
    [InlineData("lossless-audio/luckynight-partial.osq")]
    [InlineData("lossless-audio/luckynight-partial.rka")]
    [InlineData("lossless-audio/luckynight-partial.rmvb")]
    [InlineData("lossless-audio/luckynight-partial.shn")]
    [InlineData("lossless-audio/luckynight-partial.tak")]
    [InlineData("musepack/inside-mp7.mpc")]
    [InlineData("musepack/inside-mp8.mpc")]
    [InlineData("qoa/banjo_48_2_303.qoa")]
    [InlineData("qoa/coin_48_1_152.qoa")]
    [InlineData("qoa/vibra_44_2_278.qoa")]
    [InlineData("dst/dst-64fs44-2ch.dff")]
    [InlineData("qt-surge-suite/surge-1-8-MAC3.mov")]
    [InlineData("qt-surge-suite/surge-1-8-MAC6.mov")]
    [InlineData("qt-surge-suite/surge-2-8-MAC3.mov")]
    [InlineData("qt-surge-suite/surge-2-8-MAC6.mov")]
    public void Exact(string path) => AssertSame(Reference.Fate(path), "-map 0:a:0 -f framecrc");

    [Theory]
    [InlineData("real/ra_cook.rm")]
    [InlineData("vqf/achterba.vqf")]
    [InlineData("qdm2/subpacket12.mov")]
    [InlineData("qt-surge-suite/surge-2-16-B-QDM2.mov")]
    [InlineData("qdmc/rumcoke.mov")]
    [InlineData("imc/imc.avi")]
    [InlineData("dolby_e/16-11")]
    [InlineData("xma2/xma2-multistream-tail.xma")]
    [InlineData("vp7/potter-40.vp7")]
    [InlineData("CSCD/sample_video.avi")] // MP3 with truncated packets
    public void Float(string path) => VorbisTests.Same(Reference.Fate(path));

    [Theory]
    [InlineData("s302m/s302_20bits_DolbyE_16bits.ts")]
    [InlineData("s302m/s302_24bits_DolbyE_20bits.ts")]
    public void S302m(string path) => AssertSame(Reference.Fate(path), "-map 0:a:0 -f framecrc", "-non_pcm_mode copy");

    [Fact]
    public void S302mDolbyE() => VorbisTests.Same(Reference.Fate("s302m/s302_24bits_DolbyE_20bits.ts"));

    /// <summary>MP3 with random byte errors: the bit reservoir has to go wrong in the same way.</summary>
    [Fact]
    public void Mp3Noise() => VorbisTests.Same(Media("misc-noise.mkv", $"-i {Media("misc-joint.mp3", $"-i {Pcm(44100)} -c:a libmp3lame -b:a 128k", systemFFmpeg: true)} -c copy -bsf:a noise=amount=2000"));

    [Theory]
    [InlineData("VOXi", 8, 1, 8000)]
    [InlineData("VOXj", 10, 1, 11025)]
    [InlineData("VOXk", 16, 1, 16000)]
    [InlineData("VOXL", 24, 1, 22050)]
    [InlineData("VOXq", 32, 1, 44100)]
    [InlineData("VOXs", 48, 1, 44100)]
    [InlineData("VOXt", 16, 2, 8000)]
    [InlineData("VOXu", 20, 2, 11025)]
    [InlineData("VOXv", 32, 2, 16000)]
    [InlineData("VOXw", 48, 2, 22050)]
    [InlineData("VOXy", 80, 2, 44100)]
    [InlineData("VOXz", 96, 2, 44100)]
    public void MetaSound(string tag, int kbps, int channels, int rate) => SameRelative(AudioBitstreams.MetaSound(tag, kbps, channels, rate));

    [Fact]
    public void RandomBits()
    {
        SameRelative(AudioBitstreams.Iac(1));
        SameRelative(AudioBitstreams.Iac(2));
        foreach (string f in HcaFiles()) SameRelative(f);
        foreach (string f in BonkFiles()) AssertSame(f, "-f framecrc");
        foreach (string t in (string[])["0CPY", "1DIF", "2SLP", "3NLP", "4ALP", "5ELP"])
            foreach (int bits in (int[])[8, 16])
                AssertSame(AudioBitstreams.WavArc(t, bits), "-f framecrc");
    }

    private static string[] HcaFiles() => [AudioBitstreams.Hca("a.hca", 2, 682, 0x200, 128, 96, 16, 2, -1), AudioBitstreams.Hca("b.hca", 1, 341, 0x103, 120, 60, 0, 4, 1),
        AudioBitstreams.Hca("c.hca", 6, 2000, 0x200, 100, 50, 30, 4, 0), AudioBitstreams.Hca("d.hca", 2, 400, 0x200, 64, 64, 0, 0, -1)];
    private static string[] BonkFiles() => [AudioBitstreams.Bonk("a.bonk", 1, 1, 2, 16, 1, 1024), AudioBitstreams.Bonk("b.bonk", 0, 0, 1, 32, 2, 512), AudioBitstreams.Bonk("c.bonk", 0, 1, 2, 8, 1, 900)];

    /// <summary>The encoders, their containers and the decoders of what they produce.</summary>
    [Theory]
    [InlineData("a.aptx", 48000, 2, "-c:a aptx -f aptx")]
    [InlineData("a.aptxhd", 48000, 2, "-c:a aptx_hd -f aptx_hd")]
    [InlineData("a.sbc", 44100, 2, "-c:a sbc -f sbc")]
    [InlineData("200k.sbc", 48000, 1, "-c:a sbc -b:a 200k -f sbc")]
    [InlineData("a.msbc", 16000, 1, "-c:a sbc -msbc 1 -f sbc")]
    [InlineData("a.dfpwm", 48000, 1, "-c:a dfpwm -f dfpwm")]
    [InlineData("a.ts", 48000, 2, "-c:a s302m -strict experimental -f mpegts")]
    [InlineData("a20.ts", 48000, 2, "-c:a s302m -strict experimental -sample_fmt s32 -bits_per_raw_sample 20 -f mpegts")]
    [InlineData("a24.ts", 48000, 2, "-c:a s302m -strict experimental -sample_fmt s32 -bits_per_raw_sample 24 -f mpegts")]
    public void Encoded(string name, int rate, int channels, string args)
    {
        string wav = Pcm(rate, channels);
        AssertSame(wav, args);
        AssertSame(wav, args[..args.LastIndexOf("-f ")] + "-f framecrc");
        string file = Media("misc-" + name, $"-i {wav} {args}"), format = name.EndsWith("dfpwm") || name.EndsWith("aptx") || name.EndsWith("aptxhd") ? "-f " + args[(args.LastIndexOf(' ') + 1)..] : "";
        AssertSame(file, "-f framecrc", format);
        AssertSame(file, "-c copy -f framecrc", format);
    }

    [Fact]
    public void Dsf()
    {
        string dff = Reference.Fate("dst/dst-64fs44-2ch.dff"), dsf = Media("misc-dst.dsf", $"-request_sample_fmt dsd -i {dff} -c:a dsd_lsbf_planar");
        AssertSame(dff, "-c:a dsd_lsbf_planar -f dsf", "-request_sample_fmt dsd");
        AssertSame(dsf, "-f framecrc");
        AssertSame(dsf, "-c copy -f framecrc");
    }

    [Fact]
    public void Ahx()
    {
        string f = AudioBitstreams.Ahx(Media("misc-ahx.mp2", $"-i {Pcm(22050, 1)} -c:a mp2 -b:a 160k"));
        AssertSame(f, "-c copy -f framecrc");
        VorbisTests.Same(f);
    }

    [Fact]
    public void Xma2Copy() => AssertSame(Reference.Fate("xma2/xma2-multistream-tail.xma"), "-c copy -f framecrc");

    // ---------------------------------------------------------------- fixed-point variants: byte-identical

    [Theory]
    [InlineData("mp3-conformance/compl.bit")]
    [InlineData("mp3-conformance/he_32khz.bit")]
    [InlineData("mp3-conformance/he_44khz.bit")]
    [InlineData("mp3-conformance/he_48khz.bit")]
    [InlineData("mp3-conformance/he_mode.bit")]
    [InlineData("mp3-conformance/hecommon.bit")]
    [InlineData("mp3-conformance/si.bit")]
    [InlineData("mp3-conformance/si_block.bit")]
    [InlineData("mp3-conformance/si_huff.bit")]
    [InlineData("mp3-conformance/sin1k0db.bit")]
    [InlineData("mpegaudio/extra_overread.mp3")]
    public void Mp3Fixed(string path) => AssertSame(Reference.Fate(path), "-f framecrc", "-c:a mp3");

    [Theory]
    [InlineData("joint.mp3", 44100, "-b:a 128k")]
    [InlineData("lsf.mp3", 22050, "-b:a 48k")]
    [InlineData("mpeg25.mp3", 11025, "-ac 1 -b:a 24k")]
    public void Mp3FixedGenerated(string name, int rate, string args) =>
        AssertSame(Media("misc-" + name, $"-i {Pcm(rate)} -c:a libmp3lame {args}", systemFFmpeg: true), "-f framecrc", "-c:a mp3");

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void Mp3On4(int config)
    {
        string stereo = Media("misc-nr2.mp3", $"-i {Pcm(44100)} -c:a libmp3lame -b:a 128k -reservoir 0 -write_xing 0 -id3v2_version 0", systemFFmpeg: true);
        string mono = Media("misc-nr1.mp3", $"-i {Pcm(44100, 1)} -c:a libmp3lame -b:a 64k -reservoir 0 -write_xing 0 -id3v2_version 0", systemFFmpeg: true);
        string f = AudioBitstreams.Mp3On4(stereo, mono, config, $"on4_{config}.mp4");
        AssertSame(f, "-f framecrc", "-c:a mp3on4");
        VorbisTests.Same(f, inArgs: "-c:a mp3on4float");
        if (config == 2)
        {
            f = AudioBitstreams.Mp3On4(stereo, mono, config, "adu.mp4", true);
            AssertSame(f, "-f framecrc", "-c:a mp3adu");
            VorbisTests.Same(f, inArgs: "-c:a mp3adufloat");
        }
    }

    [Theory]
    [InlineData("ac3/millers_crossing_4.0.ac3")]
    [InlineData("ac3/monsters_inc_2.0_192_small.ac3")]
    [InlineData("ac3/monsters_inc_5.1_448_small.ac3")]
    [InlineData("eac3/csi_miami_5.1_256_spx_small.eac3")]
    [InlineData("eac3/csi_miami_stereo_128_spx_small.eac3")]
    [InlineData("eac3/matrix2_commentary1_stereo_192_small.eac3")]
    [InlineData("eac3/serenity_english_5.1_1536_small.eac3")]
    [InlineData("eac3/the_great_wall_7.1.eac3")]
    public void Ac3Fixed(string path)
    {
        AssertSame(Reference.Fate(path), "-f framecrc", "-c:a ac3_fixed");
        AssertSame(Reference.Fate(path), "-f framecrc", "-c:a ac3_fixed -downmix stereo -drc_scale 0.5 -cons_noisegen 1");
    }

    [Theory]
    [InlineData("al04sf_48.mp4")]
    [InlineData("al05_44.mp4")]
    [InlineData("al07_96.mp4")]
    [InlineData("al17_44.mp4")]
    [InlineData("al22_chCfg0PCE_44.mp4")]
    [InlineData("al_sbr_cm_48_5.1.mp4")]
    [InlineData("al_sbr_ps_06_new.mp4")]
    [InlineData("al_sbr_sr_48_2_fsaac48.mp4")]
    [InlineData("am00_88.mp4")]
    [InlineData("am05_44.mp4")]
    [InlineData("ap05_48.mp4")]
    [InlineData("er_ad6000np_44_ep0.mp4")]
    [InlineData("er_eld1001np_44_ep0.mp4")]
    [InlineData("er_eld2000np_48_ep0.mp4")]
    [InlineData("er_eld2100np_48_ep0.mp4")]
    [InlineData("id3v2.aac")]
    [InlineData("sbr_edit_end.mp4")]
    public void AacFixed(string name) => AssertSame(Reference.Fate("aac/" + name), "-f framecrc", "-c:a aac_fixed");

    [Theory]
    [InlineData(48000, "-b:a 192k")]
    [InlineData(48000, "-ac 6 -b:a 448k")]
    [InlineData(32000, "-ac 1 -b:a 96k")]
    [InlineData(44100, "-b:a 128k -channel_coupling 1 -per_frame_metadata 1 -dialnorm -20")]
    [InlineData(48000, "-b:a 128k -channel_coupling 1 -mixing_level 90 -room_type large -copyright 1")]
    public void Ac3FixedEncoder(int rate, string args) => AssertSame(Pcm(rate), "-c:a ac3_fixed " + args + " -f framecrc");

    [Fact]
    public void Damaged()
    {
        string[] files = ["lossless-audio/als_00_2ch48k16b.mp4", "lossless-audio/als_05_2ch48k16b.mp4", "lossless-audio/luckynight-partial.osq", "lossless-audio/luckynight-partial.rka", "lossless-audio/luckynight-partial.shn",
            "lossless-audio/luckynight-partial.tak", "musepack/inside-mp7.mpc", "musepack/inside-mp8.mpc", "qoa/coin_48_1_152.qoa", "dst/dst-64fs44-2ch.dff", "qt-surge-suite/surge-2-8-MAC6.mov",
            "real/ra_cook.rm", "vqf/achterba.vqf", "qdm2/subpacket12.mov", "qdmc/rumcoke.mov", "imc/imc.avi", "dolby_e/16-11", "xma2/xma2-multistream-tail.xma"];
        foreach (string f in files) AudioFuzz.Run(Reference.Fate(f), 4);
        foreach (string f in HcaFiles().Concat(BonkFiles())) AudioFuzz.Run(f, 4);
        foreach (var (name, codec) in ((string, string)[])[("aac/al_sbr_ps_06_new.mp4", "aac_fixed"), ("aac/am05_44.mp4", "aac_fixed"), ("ac3/monsters_inc_5.1_448_small.ac3", "ac3_fixed"), ("mp3-conformance/he_44khz.bit", "mp3")])
            AudioFuzz.Run(Reference.Fate(name), 4, codec);
        foreach (string t in (string[])["1DIF", "3NLP", "5ELP"]) AudioFuzz.Run(AudioBitstreams.WavArc(t, 16), 4);
    }
}
