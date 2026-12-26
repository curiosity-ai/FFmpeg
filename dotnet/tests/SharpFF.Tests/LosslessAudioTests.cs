using System.Text;
using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

public class LosslessAudioTests
{
    private static string Src(string fmt, int ch, string opts, string d = "2.3") =>
        $"-f lavfi -i aevalsrc=exprs='{string.Join('|', Enumerable.Range(0, ch).Select(static c => $"0.45*sin(n*0.021*(1+0.3*{c}))+0.3*sin(n*0.13+{c})+0.05*random({c})"))}':s=48000:d={d} -sample_fmt {fmt} {opts}";

    [Theory]
    [InlineData("lossless/8bit-partial"), InlineData("lossless/12bit-partial"), InlineData("lossless/16bit-partial"), InlineData("lossless/24bit-partial")]
    [InlineData("lossless/32bit_int-partial"), InlineData("lossless/32bit_float-partial"), InlineData("lossless/dsd")]
    [InlineData("lossy/2.0_32-bit_float"), InlineData("lossy/4.0_8-bit"), InlineData("lossy/4.0_16-bit"), InlineData("lossy/4.0_24-bit"), InlineData("lossy/4.0_32-bit_int")]
    [InlineData("num_channels/mono_16bit_int"), InlineData("num_channels/mono_float-partial"), InlineData("num_channels/edward_4.0_16bit-partial")]
    [InlineData("num_channels/panslab_sample_5.1_16bit-partial"), InlineData("num_channels/eva_2.22_6.1_16bit-partial"), InlineData("num_channels/panslab_sample_7.1_16bit-partial")]
    [InlineData("speed_modes/default-partial"), InlineData("speed_modes/fast-partial"), InlineData("speed_modes/high-partial"), InlineData("speed_modes/vhigh-partial")]
    [InlineData("special/clipping"), InlineData("special/false_stereo"), InlineData("special/zero_lsbs")]
    public void WavPackFate(string name)
    {
        string f = Fate($"wavpack/{name}.wv");
        AssertSame(f, "-c:a pcm_s32le -f framemd5");
        AssertSame(f, "-c:a pcm_f32le -f framemd5");
        AssertSame(f, "-c copy -f framecrc");
    }

    [Fact]
    public void WavPackRawDsd() => AssertSame(Fate("wavpack/lossless/dsd.wv"), "-c:a pcm_f32le -f framemd5", "-request_sample_fmt dsd");

    [Theory]
    [InlineData("u8p", 1), InlineData("s16p", 2), InlineData("s16p", 3), InlineData("s32p", 2), InlineData("fltp", 2), InlineData("fltp", 5)]
    public void WavPackGenerated(string fmt, int ch)
    {
        string f = Media($"wv_{fmt}_{ch}.wv", Src(fmt, ch, "-c:a wavpack"));
        AssertSame(f, "-c:a pcm_s32le -f framemd5");
        AssertSame(f, "-c copy -f framecrc");
    }

    [Theory]
    [InlineData("u8", 1), InlineData("s16", 1), InlineData("s16", 2), InlineData("s32", 2), InlineData("s16", 3), InlineData("s32", 5), InlineData("u8", 6), InlineData("s16", 8)]
    public void TtaGenerated(string fmt, int ch)
    {
        string f = Media($"tta_{fmt}_{ch}.tta", Src(fmt, ch, "-c:a tta"));
        AssertSame(f, "-c:a pcm_s32le -f framemd5");
        AssertSame(f, "-c copy -f framecrc");
    }

    [Fact]
    public void TtaFate()
    {
        AssertSame(Fate("lossless-audio/inside.tta"));
        AssertSame(Fate("lossless-audio/encrypted.tta"), inArgs: "-password ffmpeg");
    }

    [Theory]
    [InlineData("wavpack/special/cue_sheet.wv"), InlineData("lossless-audio/inside.tta"), InlineData("cover_art/cover_art.flac")]
    public void Tags(string name)
    {
        string f = Fate(name);
        using var d = FormatRegistry.Open(f);
        string want = Encoding.UTF8.GetString(Exec(Path.Combine(RefDir, "ffprobe"), "-v", "error", "-show_entries", "format_tags", "-of", "default=nw=1", f));
        Assert.Equal(want, string.Concat(d.Metadata.Select(static t => $"TAG:{t.Key}={t.Value}\n")));
    }

    /// <summary>The first packet after avformat_seek_file, as used by ffprobe -read_intervals.</summary>
    [Theory]
    [InlineData("wv"), InlineData("tta"), InlineData("flac")]
    public void Seek(string ext)
    {
        string f = Media("seek_test." + ext, Src(ext == "wv" ? "s16p" : "s16", 2, "-c:a " + (ext == "wv" ? "wavpack" : ext), "9"));
        foreach (string at in (string[])["0", "0.5", "1.3", "2.22", "3.1", "4", "5.05", "6.6", "7.77", "8.5", "8.9", "8.99"])
        {
            using var d = FormatRegistry.Open(f);
            using var p = new Packet();
            long ts = (long)(decimal.Parse(at, System.Globalization.CultureInfo.InvariantCulture) * 1000000);
            string got = d.SeekFile(-1, long.MinValue, ts, long.MaxValue, SeekFlags.None) && d.ReadFrame(p) ? $"{p.Pts},{p.Size}" : "";
            string want = Encoding.UTF8.GetString(Exec(Path.Combine(RefDir, "ffprobe"), "-v", "error", "-read_intervals", at + "%+#1",
                "-show_entries", "packet=pts,size", "-of", "csv=p=0", f)).Trim();
            Assert.True(want == got, $"{ext} at {at}: reference '{want}', port '{got}'");
        }
    }
}
