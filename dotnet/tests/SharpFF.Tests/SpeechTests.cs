using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Speech codecs with their raw containers.</summary>
public class SpeechTests
{
    private const string Voice = "-f lavfi -i aevalsrc=exprs=0.4*sin(2*PI*(150+20*sin(3*t))*t)*(0.6+0.4*sin(9*t))+0.2*sin(2*PI*(700+300*sin(5*t))*t)*gt(sin(4*t)\\,-0.3)+0.05*random(0)*lt(sin(4*t)\\,0):s={0}:d=3 ";
    private static string Source(int rate) => string.Format(System.Globalization.CultureInfo.InvariantCulture, Voice, rate);
    private static string Pcm(int rate, int channels = 1) => Media($"speech-{rate}-{channels}.wav", Source(rate) + $"-ac {channels}");

    /// <summary>Codecs whose output is exact: integer codecs and float ones whose operations are done in the order of the C code.</summary>
    [Theory]
    [InlineData("gsm/ciao.wav")]
    [InlineData("gsm/sample-gsm-8000.mov")]
    [InlineData("truespeech/a6.wav")]
    [InlineData("act/REC03.act")]
    [InlineData("act/REC05.act")]
    [InlineData("g728/CW3.g728")]
    [InlineData("caf/ilbc.caf")]
    [InlineData("real/ra3_in_rm_file.rm")]
    [InlineData("realaudio/ra3.ra")]
    public void Exact(string path) => AssertSame(Reference.Fate(path), "-map 0:a:0 -f framecrc");

    [Theory]
    [InlineData("10.2k")]
    [InlineData("12.2k")]
    [InlineData("4.75k")]
    [InlineData("5.15k")]
    [InlineData("5.9k")]
    [InlineData("6.7k")]
    [InlineData("7.4k")]
    [InlineData("7.95k")]
    public void AmrNb(string rate) => Float($"amrnb/{rate}.amr");

    [Theory]
    [InlineData("deus-23k85")]
    [InlineData("seed-12k65")]
    [InlineData("seed-14k25")]
    [InlineData("seed-15k85")]
    [InlineData("seed-18k25")]
    [InlineData("seed-19k85")]
    [InlineData("seed-23k05")]
    [InlineData("seed-23k85")]
    [InlineData("seed-6k60")]
    [InlineData("seed-8k85")]
    public void AmrWb(string rate) => Float($"amrwb/{rate}.awb");

    [Theory]
    [InlineData("qcp/0036580847.QCP")]
    [InlineData("nellymoser/nellymoser.flv")]
    [InlineData("vp5/potter512-400-partial.avi")] // Speex
    [InlineData("nellymoser/nellymoser-discont.flv")]
    [InlineData("msnsiren/msnsiren2.wav")]
    [InlineData("real/ra_288.rm")]
    [InlineData("sipr/sipr_16k.rm")]
    [InlineData("sipr/sipr_6k5.rm")]
    [InlineData("sipr/sipr_5k0.rm")]
    public void Float(string path) => VorbisTests.Same(Reference.Fate(path));

    [Theory]
    [InlineData("cng-erasures")]
    [InlineData("dtx63b")]
    [InlineData("dtx63e")]
    [InlineData("ineqd53")]
    [InlineData("lost-start")]
    [InlineData("overd53")]
    [InlineData("overd63p")]
    [InlineData("pathd53")]
    [InlineData("pathd63p")]
    [InlineData("saturation")]
    [InlineData("tamed63p")]
    public void G7231(string name)
    {
        AssertSame(Reference.Fate($"g723_1/{name}.tco"), "-f framecrc");
        AssertSame(Reference.Fate($"g723_1/{name}.tco"), "-f framecrc", "-postfilter 0");
    }

    /// <summary>Random bits, for codecs without samples: the integer ones have to agree exactly.</summary>
    [Fact]
    public void RandomBits()
    {
        AssertSame(AudioBitstreams.G728(), "-f framecrc");
        AssertSame(AudioBitstreams.Gsm(), "-f framecrc");
        for (int seed = 0; seed < 10; seed++) AssertSame(AudioBitstreams.Evrc(seed), "-f framecrc");
        MiscAudioTests.SameRelative(AudioBitstreams.Siren());
    }

    [Theory]
    [InlineData(8000, 1, "8k.ogg", "-q:a 5")]
    [InlineData(16000, 1, "16k.ogg", "-q:a 8 -vbr 1")]
    [InlineData(32000, 2, "32k.ogg", "-b:a 32k")]
    public void Speex(int rate, int channels, string name, string args) =>
        VorbisTests.Same(Media("speex-" + name, $"-i {Pcm(rate, channels)} -c:a libspeex {args}", systemFFmpeg: true));

    /// <summary>The encoders, their containers and the decoders of what they produce.</summary>
    [Theory]
    [InlineData(8000, "g723_1.wav", "-c:a g723_1 -b:a 6300")]
    [InlineData(8000, "g723_1-hp.wav", "-c:a g723_1 -b:a 6300 -highpass 0")]
    [InlineData(8000, "ra144.rm", "-c:a real_144")]
    [InlineData(8000, "nelly8.flv", "-c:a nellymoser")]
    [InlineData(44100, "nelly44.flv", "-c:a nellymoser")]
    [InlineData(22050, "nelly22.flv", "-c:a nellymoser -trellis 5")]
    [InlineData(22050, "nelly22-0.flv", "-c:a nellymoser")]
    [InlineData(16000, "nelly16.flv", "-c:a nellymoser -trellis 5")]
    [InlineData(44100, "nelly44-5.flv", "-c:a nellymoser -trellis 5")]
    [InlineData(8000, "cng.nut", "-c:a comfortnoise")]
    public void Encoded(int rate, string name, string args)
    {
        string wav = Pcm(rate);
        // The Nellymoser encoder has the MDCT of the scalar C code: C itself differs in single packets with and without its assembly
        AssertSame(wav, args + " -f framecrc", args.Contains("nellymoser") ? "-cpuflags 0" : "");
        VorbisTests.Same(Media("speech-" + name, $"-i {wav} {args}"));
    }

    private static string[] Lines(byte[] b) => System.Text.Encoding.Latin1.GetString(b).Split('\n');
    private static string NoCrc(string l) => l.StartsWith('#') ? l : l[..Math.Max(l.LastIndexOf(','), 0)];

    [Theory]
    [InlineData("amrnb/12.2k.amr", "-f amr")]
    [InlineData("amrwb/deus-23k85.awb", "-f amr")]
    [InlineData("caf/ilbc.caf", "-f ilbc")]
    [InlineData("gsm/ciao.wav", "-f wav")]
    public void Muxers(string path, string args)
    {
        AssertSame(Reference.Fate(path), "-c copy -f framecrc");
        AssertSame(Reference.Fate(path), "-c copy " + args);
    }

    [Fact]
    public void Damaged()
    {
        string[] files = ["gsm/ciao.wav", "truespeech/a6.wav", "act/REC03.act", "caf/ilbc.caf", "amrnb/12.2k.amr", "amrwb/seed-23k85.awb", "qcp/0036580847.QCP",
            "msnsiren/msnsiren2.wav", "real/ra_288.rm", "sipr/sipr_16k.rm", "sipr/sipr_5k0.rm", "g723_1/dtx63b.tco", "realaudio/ra3.ra"];
        foreach (string f in files) AudioFuzz.Run(Reference.Fate(f), 6);
        AudioFuzz.Run(AudioBitstreams.Evrc(2), 6);
        AudioFuzz.Run(AudioBitstreams.G728(), 4);
        AudioFuzz.Run(Media("speex-16k.ogg", $"-i {Pcm(16000)} -c:a libspeex -q:a 8 -vbr 1", systemFFmpeg: true), 6);
        AudioFuzz.Run(Media("speech-nelly8.flv", $"-i {Pcm(8000)} -c:a nellymoser"), 6);
        AudioFuzz.Run(Media("speech-cng.nut", $"-i {Pcm(8000)} -c:a comfortnoise"), 6);
    }
}
