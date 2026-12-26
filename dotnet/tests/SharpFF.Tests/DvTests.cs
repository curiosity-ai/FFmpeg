using SharpFF.Codec;
using SharpFF.Format;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>DV video decoder and raw DV demuxer.</summary>
public class DvTests
{
    private const string CopyCrc = "-map 0 -c copy -f framecrc";

    private static string Source(string size, string rate, int hz = 48000, int tracks = 1) =>
        $"-f lavfi -i testsrc2=s={size}:r={rate}:d=0.24,noise=alls=15:allf=t "
        + string.Concat(Enumerable.Range(0, tracks).Select(i => $"-f lavfi -i sine={440 << i}:r={hz}:d=0.24 "))
        + string.Concat(Enumerable.Range(0, tracks + 1).Select(static i => $"-map {i} ")) + "-ac 2 -c:v dvvideo ";

    [Theory]
    [InlineData("dvcprohd_1080p25.mov")]
    [InlineData("dvcprohd_720p50.mov")]
    public void Fate(string name) => AssertSame(Reference.Fate("dv/" + name), "-map 0:v -f framemd5");

    [Theory]
    [InlineData("pal", "720x576", "25", 48000, 1, "-pix_fmt yuv420p")]
    [InlineData("pal-field", "720x576", "25", 44100, 1, "-pix_fmt yuv420p -flags +ildct -aspect 16/9 -timecode 01:02:03:04")]
    [InlineData("pal-411", "720x576", "25", 48000, 1, "-pix_fmt yuv411p")]
    [InlineData("pal-32k", "720x576", "25", 32000, 1, "-pix_fmt yuv420p")]
    [InlineData("ntsc", "720x480", "30000/1001", 48000, 1, "-pix_fmt yuv411p -flags +ildct -aspect 16/9")]
    [InlineData("ntsc50", "720x480", "30000/1001", 48000, 2, "-pix_fmt yuv422p")]
    [InlineData("pal50", "720x576", "25", 48000, 2, "-pix_fmt yuv422p -flags +ildct")]
    [InlineData("1080i60", "1280x1080", "30000/1001", 48000, 4, "-pix_fmt yuv422p")]
    [InlineData("1080i50", "1440x1080", "25", 48000, 2, "-pix_fmt yuv422p")]
    [InlineData("720p60", "960x720", "60000/1001", 48000, 3, "-pix_fmt yuv422p")]
    [InlineData("720p50", "960x720", "50", 48000, 1, "-pix_fmt yuv422p")]
    public void Generated(string name, string size, string rate, int hz, int tracks, string args)
    {
        string path = Media($"dv-{name}.dv", Source(size, rate, hz, tracks) + args);
        AssertSame(path, "-map 0:v -f framemd5");
        AssertSame(path, CopyCrc);
    }

    /// <summary>The FLV metadata also show the time code.</summary>
    [Fact]
    public void Timecode() => AssertSame(Media("dv-pal-field.dv", Source("720x576", "25", 44100) + "-pix_fmt yuv420p -flags +ildct -aspect 16/9 -timecode 01:02:03:04"), "-map 0:a -c copy -f flv");

    /// <summary>12 bit audio: the source packs of a 16 bit file are changed.</summary>
    [Fact]
    public void Audio12Bit()
    {
        var d = File.ReadAllBytes(Media("dv-pal-32k.dv", Source("720x576", "25", 32000) + "-pix_fmt yuv420p"));
        for (int i = 0; i < d.Length; i += 80)
            if (d[i] >> 5 == 3 && d[i + 3] == 0x50) d[i + 7] = (byte)(d[i + 7] & 0xf8 | 1);
        AssertDamaged(d, CopyCrc);
    }

    [Theory]
    [InlineData("pal", "720x576", "-pix_fmt yuv420p", 1)]
    [InlineData("pal", "720x576", "-pix_fmt yuv420p", 2)]
    [InlineData("pal", "720x576", "-pix_fmt yuv420p", 3)]
    public void Concealment(string name, string size, string args, int seed)
    {
        var d = File.ReadAllBytes(Media($"dv-{name}.dv", Source(size, "25") + args));
        var rnd = new Random(seed);
        for (int i = 0; i < 60; i++) d[rnd.Next(500, d.Length)] = (byte)rnd.Next(256);
        AssertDamaged(d, "-map 0:v -f framemd5");
    }

    private static void AssertDamaged(byte[] data, string args)
    {
        string tmp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".dv");
        File.WriteAllBytes(tmp, data);
        try { AssertSame(tmp, args); }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void Seek()
    {
        using var d = FormatRegistry.Open(Media("dv-pal.dv", Source("720x576", "25") + "-pix_fmt yuv420p"));
        using var pkt = new Packet();
        Assert.True(d.SeekFile(-1, long.MinValue, 130_000, 130_000, SeekFlags.None));
        Assert.True(d.ReadFrame(pkt));
        Assert.Equal((0, 3 * 2400L, 3 * 144000L), (pkt.StreamIndex, pkt.Pts, pkt.Position)); // frame 3 at 0.12 s
    }

    [Fact]
    public void Damaged()
    {
        string path = Media("dv-pal.dv", Source("720x576", "25") + "-pix_fmt yuv420p");
        DemuxFuzz.Run(path, 20);
        VideoFuzz.Run(path, 8);
    }
}
