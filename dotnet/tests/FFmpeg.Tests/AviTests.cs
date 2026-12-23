using System.Text;
using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;
using static FFmpeg.Tests.Reference;

namespace FFmpeg.Tests;

/// <summary>AVI demuxer (packets) and muxer (files) against the reference.</summary>
public class AviTests
{
    private const string Copy = "-map 0 -c copy -f framecrc", Remux = "-map 0 -c copy -f avi";
    private const string Av = "-f lavfi -i testsrc2=s=160x120:r=25:d=6 -f lavfi -i sine=d=6 -shortest -metadata title=Test -metadata artist=Somebody -metadata:s:a title=Tone ";

    private static readonly int Fuzz = int.TryParse(Environment.GetEnvironmentVariable("FUZZ"), out int n) ? n : 16;

    private static string Raw(string fmt) => Media($"avi-raw-{fmt}.avi", $"-f lavfi -i testsrc2=s=177x121:d=0.12 -pix_fmt {fmt} -c:v rawvideo");

    [Theory]
    [InlineData("pcm", "-c:v mpeg2video -c:a pcm_s16le")]
    [InlineData("mp2", "-c:v ffvhuff -c:a mp2")]
    [InlineData("noindex", "-c:v mpeg2video -c:a pcm_s16le -flags +bitexact -reserve_index_space 0 -write_channel_mask 0")]
    [InlineData("reserve", "-c:v mpeg2video -c:a pcm_s16le -reserve_index_space 4000")]
    public void DemuxAndRemux(string name, string args)
    {
        string f = Media($"avi-{name}.avi", Av + args);
        AssertSame(f, Copy);
        AssertSame(f, Remux);
        AssertSame(f, "-map 0:a -map 0:v -c copy -f avi");
    }

    [Theory]
    [InlineData("rgb24")]
    [InlineData("bgr24")]
    [InlineData("bgra")]
    [InlineData("rgb555le")]
    [InlineData("rgb565le")]
    [InlineData("pal8")]
    [InlineData("gray")]
    [InlineData("monob")]
    [InlineData("yuv420p")]
    [InlineData("yuv422p")]
    [InlineData("yuyv422")]
    [InlineData("uyvy422")]
    [InlineData("nv12")]
    public void RawVideo(string fmt)
    {
        AssertSame(Raw(fmt));
        AssertSame(Raw(fmt), Remux);
    }

    [Theory]
    [InlineData("zmbv/wc2_001-partial.avi")]
    [InlineData("utvideo/utvideo_rgba_gradient.avi")]
    [InlineData("lagarith/lag-yv12.avi")]
    public void FateSamples(string sample)
    {
        AssertSame(Fate(sample), Copy);
        AssertSame(Fate(sample), Remux);
    }

    /// <summary>The first packets after a seek are the ones ffprobe reads there (avformat_seek_file with the full range).</summary>
    [Theory]
    [InlineData("pcm", "-c:v mpeg2video -c:a pcm_s16le", 3.3)]
    [InlineData("pcm", "-c:v mpeg2video -c:a pcm_s16le", 0)]
    [InlineData("pcm", "-c:v mpeg2video -c:a pcm_s16le", 5.9)]
    [InlineData("mp2", "-c:v ffvhuff -c:a mp2", 2.02)]
    public void Seek(string name, string args, double seconds)
    {
        string f = Media($"avi-{name}.avi", Av + args);
        string t = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string[] expected = Encoding.ASCII.GetString(Exec(Path.Combine(RefDir, "ffprobe"), "-v", "error", "-read_intervals", t + "%+#12", "-show_entries",
            "packet=stream_index,pts,size,pos", "-of", "csv=p=0", f)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using var d = FormatRegistry.Open(f);
        long ts = (long)(seconds * 1_000_000);
        Assert.True(d.SeekFile(-1, long.MinValue, ts, long.MaxValue, SeekFlags.None));
        using var p = new Packet();
        var got = new List<string>();
        while (got.Count < expected.Length && d.ReadFrame(p))
        {
            got.Add($"{p.StreamIndex},{(p.Pts == FFConst.NoPts ? "N/A" : p.Pts.ToString())},{p.Data.Length},{p.Position}");
            p.Unref();
        }
        Assert.Equal(expected.Select(static s => s.TrimEnd(',', '\r')), got);
    }

    [Theory]
    [InlineData("pcm", "-c:v mpeg2video -c:a pcm_s16le")]
    [InlineData("mp2", "-c:v ffvhuff -c:a mp2")]
    public void Damaged(string name, string args) => VideoFuzz.Run(Media($"avi-{name}.avi", Av + args), Fuzz);

    [Theory]
    [InlineData("pal8")]
    [InlineData("yuv420p")]
    public void DamagedRaw(string fmt) => VideoFuzz.Run(Raw(fmt), Fuzz);
}
