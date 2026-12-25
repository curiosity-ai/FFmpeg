using System.Diagnostics;
using Xunit;

namespace FFmpeg.Tests;

/// <summary>
/// The filters of FFmpeg.Filter/Independent against the GPL filters of the C program. The port runs as a process without the GPL package.
/// Where the result is not identical, the bounds are the measured differences (licences/independent-filters.md).
/// </summary>
public sealed class IndependentRestorationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ffnet-independent").FullName;
    private static readonly string s_c = Path.Combine(Reference.RefDir, "ffmpeg");
    private static readonly string s_port = Path.Combine(Reference.DotnetDir, "src/FFmpeg.Tool/bin/Release/net11.0/ffmpeg-net.dll");

    public void Dispose() => Directory.Delete(_dir, true);

    private static byte[] Run(bool port, params string[] args)
    {
        var i = new ProcessStartInfo(port ? "dotnet" : s_c) { RedirectStandardOutput = true, RedirectStandardError = true };
        if (port) i.ArgumentList.Add(s_port);
        foreach (var a in (string[])["-v", "error", "-nostdin", "-threads", "1", .. args]) i.ArgumentList.Add(a);
        i.Environment["FFNET_NO_GPL"] = "1";
        using var p = Process.Start(i)!;
        var error = p.StandardError.ReadToEndAsync();
        var o = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(o);
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, error.Result);
        return o.ToArray();
    }

    /// <summary>A clip with edges, motion and noise, made by the C program.</summary>
    private string Clip(string format = "yuv420p", string source = "testsrc2=s=176x144:r=25", int frames = 6)
    {
        string f = Path.Combine(_dir, $"{format}-{frames}.nut");
        if (!File.Exists(f)) Run(false, "-f", "lavfi", "-i", source, "-vf", $"noise=alls=12:allf=t,format={format}", "-frames:v", $"{frames}", "-c:v", "rawvideo", f);
        return f;
    }

    private static byte[] Pictures(bool port, string input, string filter, params string[] before) =>
        Run(port, [.. before, "-i", input, "-vf", filter, "-fps_mode", "passthrough", "-f", "rawvideo", "-"]);

    [Theory]
    [InlineData("hqdn3d", "yuv420p")]
    [InlineData("hqdn3d=8:2:10:3", "yuv422p10le")]
    [InlineData("mpdecimate=hi=4000:lo=2000:frac=0.6", "yuv420p")]
    [InlineData("smartblur", "yuv420p")]
    [InlineData("smartblur=lr=2:ls=-0.8:lt=12", "yuv444p")]
    [InlineData("sab", "yuv420p")]
    [InlineData("spp=qp=9", "yuv420p")]
    [InlineData("spp=quality=6:qp=20:mode=soft", "gray")]
    [InlineData("spp=quality=4:qp=5", "yuv420p10le")]
    [InlineData("pp7=qp=9", "yuv420p")]
    [InlineData("pp7=qp=20:mode=soft", "yuv444p")]
    [InlineData("pp7=qp=6:mode=hard", "gray")]
    [InlineData("kerndeint", "yuv420p")]
    [InlineData("kerndeint=thresh=0:sharp=1:twoway=1:order=1", "rgba")]
    [InlineData("kerndeint=map=1", "yuyv422")]
    public void Identical(string filter, string format)
    {
        string clip = Clip(format);
        byte[] c = Pictures(false, clip, filter);
        Assert.NotEqual(c, Run(false, "-i", clip, "-f", "rawvideo", "-"));
        Assert.Equal(c, Pictures(true, clip, filter));
    }

    [Theory]
    [InlineData("vaguedenoiser=threshold=6", "yuv420p", 0.001)]
    [InlineData("vaguedenoiser=threshold=3:method=soft:type=bayes", "yuv444p", 0.001)]
    [InlineData("owdenoise=ls=8:cs=4", "yuv420p", 0.001)]
    public void DiffersByOneAtMost(string filter, string format, double share)
    {
        string clip = Clip(format);
        byte[] c = Pictures(false, clip, filter), port = Pictures(true, clip, filter);
        Assert.Equal(c.Length, port.Length);
        int different = 0;
        for (int i = 0; i < c.Length; i++)
        {
            Assert.InRange(port[i] - c[i], -1, 1);
            if (port[i] != c[i]) different++;
        }
        Assert.True(different <= share * c.Length, $"{different} of {c.Length} samples differ");
    }

    [Theory]
    [InlineData("spp")]
    [InlineData("pp7")]
    public void UsesTheQuantisersOfTheStream(string filter)
    {
        string f = Coded(6);
        string[] export = ["-export_side_data", "venc_params"];
        byte[] c = Pictures(false, f, filter, export);
        Assert.NotEqual(c, Pictures(false, f, filter));
        Assert.Equal(c, Pictures(true, f, filter, export));
        // nothing is known about them: pp7 of C sends frames without a picture then
        Assert.Equal(Pictures(false, f, "null"), Pictures(true, f, filter));
    }

    private string Coded(int quantiser)
    {
        string f = Path.Combine(_dir, "coded.avi");
        Run(false, "-y", "-i", Clip(), "-c:v", "mpeg4", "-qscale:v", $"{quantiser}", "-g", "1", f);
        return f;
    }

    /// <summary>fspp has own transforms: what counts is that the pictures are not further from the source than those of C.</summary>
    [Theory]
    [InlineData("fspp", 8)]
    [InlineData("fspp=quality=5", 20)]
    public void FastDeblockingIsAsGoodAsInC(string filter, int quantiser)
    {
        string f = Coded(quantiser);
        string[] export = ["-export_side_data", "venc_params"];
        byte[] source = Pictures(false, Clip(), "null"), c = Pictures(false, f, filter, export), port = Pictures(true, f, filter, export);
        Assert.NotEqual(Pictures(false, f, "null"), port);
        Assert.True(Psnr(source, port) >= Psnr(source, c) - 0.05, $"C {Psnr(source, c):F2} dB, port {Psnr(source, port):F2} dB");
    }

    private static double Psnr(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        double e = 0;
        for (int i = 0; i < a.Length; i++) e += (a[i] - b[i]) * (a[i] - b[i]);
        return 10 * Math.Log10(255.0 * 255 * a.Length / e);
    }

    [Theory]
    [InlineData("telecine=pattern=23", 0)]
    [InlineData("telecine=pattern=2332", 0)]
    [InlineData("telecine=pattern=23:first_field=bottom,setfield=bff", 0)]
    [InlineData("null", 0)]
    // one field of a film frame is all that is left of it
    [InlineData("telecine=pattern=2332,select=not(eq(n\\,30))", 1)]
    public void PullupRestoresTheFilmFrames(string pulldown, int lost)
    {
        string clip = Clip(source: "testsrc2=s=176x144:r=24000/1001", frames: 48);
        string[] film = Hashes(false, clip, "null"), o = Hashes(true, clip, pulldown + ",pullup");
        Assert.Equal(o, film.Where(o.Contains));
        Assert.Equal(film.Length - lost, o.Length);
    }

    private static string[] Hashes(bool port, string input, string filter) =>
    [
        .. System.Text.Encoding.ASCII.GetString(Run(port, "-i", input, "-vf", filter, "-fps_mode", "passthrough", "-f", "framemd5", "-")).Split('\n')
            .Where(static l => l.StartsWith("0,", StringComparison.Ordinal)).Select(static l => l.Split(',')[5].Trim()),
    ];

    [Fact]
    public void FindsAndCoversAnObject()
    {
        string clip = Clip(), pattern = Path.Combine(_dir, "object.pgm");
        Run(false, "-i", clip, "-vf", "crop=32:24:60:50,format=gray", "-frames:v", "1", pattern);
        string find = $"find_rect={pattern}:threshold=0.4:mipmaps=1";
        string[] print = ["-vf", find + ",metadata=print:file=-", "-f", "null", "-"];
        string c = System.Text.Encoding.ASCII.GetString(Run(false, ["-i", clip, .. print]));
        Assert.Contains("lavfi.rect.x=60\nlavfi.rect.y=50\n", c, StringComparison.Ordinal);
        Assert.Equal(c, System.Text.Encoding.ASCII.GetString(Run(true, ["-i", clip, .. print])));
        byte[] covered = Pictures(false, clip, find + ",cover_rect");
        Assert.NotEqual(covered, Pictures(false, clip, "null"));
        Assert.Equal(covered, Pictures(true, clip, find + ",cover_rect"));

        string cover = Path.Combine(_dir, "cover.jpg");
        Run(false, "-f", "lavfi", "-i", "testsrc=s=32x24,format=yuvj420p", "-frames:v", "1", cover);
        find += $",cover_rect={cover}:cover";
        Assert.Equal(Pictures(false, clip, find), Pictures(true, clip, find));
    }
}
