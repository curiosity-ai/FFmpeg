using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

public class OpusTests
{
    private const string Speech = "-f lavfi -i aevalsrc=exprs=0.5*sin(2*PI*(120+40*sin(3*t))*t)*(0.6+0.4*sin(9*t))*(gt(sin(2*t)\\,-0.3))+0.05*random(0)|0.3*sin(2*PI*(200+90*t)*t)*sin(5*t)+0.1*random(1)*gt(sin(3*t)\\,0.5):s=48000:d=2 ";
    private const string Surround = "-f lavfi -i aevalsrc=exprs=0.3*sin(2*PI*440*t)|0.3*sin(2*PI*(200+900*t)*t)|0.2*random(0)|0.2*sin(2*PI*60*t)|0.1*random(1)|0.2*sin(2*PI*3000*t)|0.2*sin(2*PI*700*t)|0.2*sin(2*PI*500*t):s=48000:c=7.1:d=2 ";
    private const string Copy = "-map 0 -c copy -f framecrc";

    private static string Make(string name, string args) => Media("opus-" + name, Speech + "-c:a libopus " + args, systemFFmpeg: true);
    private static string MakeSurround(string name, string args) => Media("opus-" + name, Surround + args + " -c:a libopus", systemFFmpeg: true);

    /// <summary>SILK (up to about 24 kbit/s), hybrid and CELT with all frame durations.</summary>
    [Theory]
    [InlineData("voip", 6, "60")]
    [InlineData("voip", 12, "20")]
    [InlineData("voip", 16, "10")]
    [InlineData("voip", 16, "40")]
    [InlineData("voip", 32, "20")]
    [InlineData("voip", 40, "10")]
    [InlineData("audio", 24, "60")]
    [InlineData("audio", 64, "5")]
    [InlineData("audio", 128, "20")]
    [InlineData("lowdelay", 24, "20")]
    [InlineData("lowdelay", 96, "2.5")]
    public void Generated(string application, int rate, string duration)
    {
        for (int ch = 1; ch <= 2; ch++)
            VorbisTests.Same(Make($"{application}-{rate}-{duration}-{ch}.opus", $"-ac {ch} -application {application} -b:a {rate}k -frame_duration {duration}"));
    }

    /// <summary>Loud tones make the SILK prediction filters unstable: any rounding that differs from C grows until the output is unrelated.</summary>
    [Theory]
    [InlineData("chirp", "aevalsrc=0.95*sin(2*PI*3000*t*(1+0.2*sin(t))):s=48000:d=20", 16)]
    [InlineData("tremolo", "sine=f=3500:r=48000:d=20,volume=20dB,tremolo=f=3", 12)]
    public void UnstablePrediction(string name, string source, int rate) =>
        VorbisTests.Same(Media($"opus-unstable-{name}.ogg", $"-f lavfi -i {source} -c:a libopus -application voip -b:a {rate}k", systemFFmpeg: true));

    [Theory]
    [InlineData("3ch.opus", "-af pan=3.0|FL=c0|FR=c1|FC=c2 -b:a 64k")]
    [InlineData("5ch.opus", "-af pan=5.0|FL=c0|FR=c1|FC=c2|BL=c3|BR=c4 -b:a 64k")]
    [InlineData("51.mkv", "-ac 6 -b:a 48k -application voip")]
    [InlineData("71.opus", "-b:a 256k")]
    [InlineData("8ch.opus", "-mapping_family 255 -b:a 256k")]
    [InlineData("51.ts", "-ac 6 -b:a 128k")]
    [InlineData("stereo.ts", "-ac 2 -b:a 24k")]
    [InlineData("fec.mkv", "-ac 2 -b:a 24k -packet_loss 20 -fec 1 -application voip")]
    public void Containers(string name, string args)
    {
        string f = MakeSurround(name, args);
        AssertSame(f, Copy);
        VorbisTests.Same(f);
    }

    [Theory]
    [InlineData("testvector01")]
    [InlineData("testvector02")]
    [InlineData("testvector03")]
    [InlineData("testvector04")]
    [InlineData("testvector05")]
    [InlineData("testvector06")]
    [InlineData("testvector07")]
    [InlineData("testvector08")]
    [InlineData("testvector09")]
    [InlineData("testvector10")]
    [InlineData("testvector11")]
    [InlineData("testvector12")]
    [InlineData("silk-lbrr")]
    [InlineData("silk-lbrr-mono")]
    [InlineData("tron.6ch.tinypkts")]
    public void Vectors(string name) => VorbisTests.Same(Reference.Fate($"opus/{name}.mka"));

    [Theory]
    [InlineData("audiomatch/tones_opus_48000_stereo.opus")]
    [InlineData("audiomatch/tones_opus_48000_stereo.mka")]
    [InlineData("mkv/codec_delay_opus.mkv")]
    [InlineData("mkv/opus-rate44100.mka")]
    [InlineData("ogg/intro-partial.opus")]
    [InlineData("ogg-opus/chained-meta.ogg")]
    [InlineData("caf/opus.caf")]
    [InlineData("caf/opus-large-priming.caf")]
    [InlineData("mov/opus-timescale1000-full.mp4")]
    [InlineData("mov/opus-timescale1000-trim.mp4")]
    [InlineData("mov/opus-timescale32000-trim.mp4")]
    public void Fate(string path) => VorbisTests.Same(Reference.Fate(path));

    /// <summary>
    /// Loud periodic input with damaged payloads: extreme gains and unstable prediction in the recursive filters. A difference in
    /// their rounding would grow here. The output peaks far above 1.0, so only the SNR is checked, not the absolute difference.
    /// </summary>
    [Theory]
    [InlineData("celt", "-application lowdelay -b:a 48k", 30)]
    [InlineData("celt", "-application lowdelay -b:a 48k", 1000)]
    [InlineData("short", "-application lowdelay -b:a 96k -frame_duration 2.5", 30)]
    [InlineData("silk", "-application voip -b:a 14k", 30)]
    [InlineData("silk", "-application voip -b:a 14k", 200)]
    [InlineData("hybrid", "-application voip -b:a 36k", 30)]
    public void DamagedLoudInput(string name, string args, int noise)
    {
        string clean = Media($"opus-loud-{name}.mkv", "-f lavfi -i aevalsrc=exprs=0.99*(2*mod(t*330\\,1)-1)|0.99*sgn(sin(2*PI*440*t)):s=48000:d=4 -c:a libopus " + args, systemFFmpeg: true);
        VorbisTests.Same(clean);
        string damaged = Media($"opus-loud-{name}-{noise}.mkv", $"-i {clean} -c copy -bsf:a noise=amount={noise}", systemFFmpeg: true);
        double snr = CompareFloat(damaged).Snr;
        Assert.True(snr >= 110, $"SNR {snr}");
    }

    [Fact]
    public void PhaseInversionOption() => VorbisTests.Same(Reference.Fate("opus/testvector11.mka"), inArgs: "-apply_phase_inv 0");

    [Theory]
    [InlineData("ogg")]
    [InlineData("mpegts")]
    [InlineData("matroska")]
    public void Remux(string muxer) => AssertSame(MakeSurround("51.mkv", "-ac 6 -b:a 48k -application voip"), "-map 0 -c copy -f " + muxer);

    [Fact]
    public void Seek() => AudioFuzz.SeekMatches(Media("opus-seek.mkv", Speech + "-c:a libopus -b:a 128k", systemFFmpeg: true), 1, 40, 0.01);

    [Fact]
    public void Fuzz()
    {
        AudioFuzz.Run(MakeSurround("51.mkv", "-ac 6 -b:a 48k -application voip"), 24);
        AudioFuzz.Run(MakeSurround("stereo.ts", "-ac 2 -b:a 24k"));
        AudioFuzz.Run(Make("voip-32-20-2.opus", "-ac 2 -application voip -b:a 32k -frame_duration 20"));
        foreach (int v in (int[])[1, 3, 5, 10, 11]) AudioFuzz.Run(Reference.Fate($"opus/testvector{v:00}.mka"), 6);
        AudioFuzz.Run(Reference.Fate("opus/tron.6ch.tinypkts.mka"));
    }
}
