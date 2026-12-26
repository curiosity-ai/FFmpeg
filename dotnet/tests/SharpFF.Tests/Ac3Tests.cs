using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

public class Ac3Tests
{
    private const string Source = "-f lavfi -i aevalsrc=exprs=0.3*sin(2*PI*440*t)+0.1*random(0)|0.3*sin(2*PI*(200+900*t)*t)|0.2*sin(2*PI*1000*t)*(gt(mod(t\\,0.4)\\,0.2))|0.2*sin(2*PI*60*t)|0.1*random(1)|0.2*sin(2*PI*3000*t):s=48000:c=5.1:d=2 ";
    private const string Copy = "-map 0 -c copy -f framecrc";

    private static string Make(string name, string args) => Media("ac3-" + name, Source + args);

    [Theory]
    [InlineData("mono.ac3", "-ac 1 -c:a ac3 -b:a 64k")]
    [InlineData("stereo.ac3", "-ac 2 -c:a ac3 -b:a 96k")]
    [InlineData("30.ac3", "-channel_layout 3.0 -c:a ac3 -b:a 128k")]
    [InlineData("21back.ac3", "-channel_layout 3.0(back) -c:a ac3 -b:a 128k")]
    [InlineData("40.ac3", "-channel_layout 4.0 -c:a ac3 -b:a 256k")]
    [InlineData("quad.eac3", "-channel_layout quad(side) -c:a eac3 -b:a 192k")]
    [InlineData("50.eac3", "-channel_layout 5.0(side) -c:a eac3 -b:a 192k")]
    [InlineData("51.ac3", "-c:a ac3 -b:a 448k")]
    [InlineData("51.eac3", "-c:a eac3 -b:a 128k")]
    [InlineData("44.eac3", "-ac 2 -ar 44100 -c:a eac3 -b:a 640k")]
    [InlineData("32.ac3", "-ac 2 -ar 32000 -c:a ac3 -b:a 32k")]
    [InlineData("51.mkv", "-c:a ac3 -b:a 320k")]
    [InlineData("51.ts", "-c:a eac3 -b:a 320k")]
    [InlineData("51.vob", "-c:a ac3 -b:a 320k")]
    public void Generated(string name, string args)
    {
        string f = Make(name, args);
        AssertSame(f, Copy);
        VorbisTests.Same(f);
    }

    [Theory]
    [InlineData("ac3/monsters_inc_2.0_192_small.ac3")]
    [InlineData("ac3/millers_crossing_4.0.ac3")]
    [InlineData("ac3/monsters_inc_5.1_448_small.ac3")]
    [InlineData("eac3/coupling_aht.ec3")]
    [InlineData("eac3/csi_miami_5.1_256_spx_small.eac3")]
    [InlineData("eac3/csi_miami_stereo_128_spx_small.eac3")]
    [InlineData("eac3/matrix2_commentary1_stereo_192_small.eac3")]
    [InlineData("eac3/serenity_english_5.1_1536_small.eac3")]
    [InlineData("eac3/the_great_wall_7.1.eac3")]
    public void Fate(string path)
    {
        AssertSame(Reference.Fate(path), Copy);
        VorbisTests.Same(Reference.Fate(path));
    }

    [Theory]
    [InlineData("-downmix mono", "")]
    [InlineData("-downmix stereo", "")]
    [InlineData("-downmix FC", "")]
    [InlineData("-drc_scale 0", "")]
    [InlineData("-drc_scale 2.5", "")]
    [InlineData("-heavy_compr 1 -target_level -20", "")]
    [InlineData("-cons_noisegen 1", "")]
    [InlineData("", "-ac 2")] // the resampler uses the mix levels of the stream
    [InlineData("", "-ac 1")]
    public void Options(string input, string output)
    {
        foreach (var f in (string[])["ac3/millers_crossing_4.0.ac3", "ac3/monsters_inc_5.1_448_small.ac3", "eac3/the_great_wall_7.1.eac3", "eac3/csi_miami_5.1_256_spx_small.eac3"])
            VorbisTests.Same(Reference.Fate(f), "-map 0:a:0 " + output, inArgs: input);
    }

    [Theory]
    [InlineData("mpeg2/dvd_still_frame.vob")]
    [InlineData("ac3/mp3ac325-4864-small.ts")]
    public void MpegStreams(string path)
    {
        AssertSame(Reference.Fate(path), Copy);
        VorbisTests.Same(Reference.Fate(path));
    }

    [Theory]
    [InlineData("ac3/monsters_inc_5.1_448_small.ac3", "ac3")]
    [InlineData("ac3/monsters_inc_2.0_192_small.ac3", "matroska")]
    [InlineData("eac3/the_great_wall_7.1.eac3", "eac3")]
    [InlineData("eac3/the_great_wall_7.1.eac3", "mpegts")]
    public void Remux(string path, string muxer) => AssertSame(Reference.Fate(path), "-map 0 -c copy -f " + muxer);

    /// <summary>The noise that replaces zero mantissas depends on the decoding history, so the samples only match roughly.</summary>
    [Fact]
    public void Seek() => AudioFuzz.SeekMatches(Make("51.mkv", "-c:a ac3 -b:a 320k"), 1, 3, 0.02);

    [Fact]
    public void Fuzz()
    {
        AudioFuzz.Run(Make("51.mkv", "-c:a ac3 -b:a 320k"));
        AudioFuzz.Run(Reference.Fate("ac3/millers_crossing_4.0.ac3"), 24);
        AudioFuzz.Run(Reference.Fate("eac3/coupling_aht.ec3"), 24);
        AudioFuzz.Run(Reference.Fate("eac3/the_great_wall_7.1.eac3"), 24);
        AudioFuzz.Run(Reference.Fate("eac3/csi_miami_5.1_256_spx_small.eac3"), 24);
    }
}
