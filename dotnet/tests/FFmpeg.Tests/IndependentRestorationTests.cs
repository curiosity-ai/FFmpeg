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

    private static byte[] Run(bool port, params string[] args) => Run(port, "error", args).Output;

    private static (byte[] Output, string Log) Run(bool port, string level, string[] args)
    {
        var i = new ProcessStartInfo(port ? "dotnet" : s_c) { RedirectStandardOutput = true, RedirectStandardError = true };
        if (port) i.ArgumentList.Add(s_port);
        foreach (var a in (string[])["-v", level, "-nostats", "-nostdin", "-threads", "1", "-filter_threads", "1", .. args]) i.ArgumentList.Add(a);
        i.Environment["FFNET_NO_GPL"] = "1";
        using var p = Process.Start(i)!;
        var error = p.StandardError.ReadToEndAsync();
        var o = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(o);
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, error.Result);
        return (o.ToArray(), error.Result);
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
    // C has a race in uspp with more than one thread
    [InlineData("uspp=qp=9", "yuv420p")]
    [InlineData("uspp=qp=20:quality=1", "yuv444p")]
    [InlineData("uspp=qp=5:quality=2:codec=mpeg4", "yuv420p")]
    [InlineData("mcdeint", "yuv420p")]
    [InlineData("mcdeint=mode=medium:parity=tff:qp=10", "yuv444p")]
    [InlineData("mcdeint=mode=slow:qp=3", "yuv420p")]
    [InlineData("mcdeint=mode=extra_slow", "yuv420p")]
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
    [InlineData("uspp=quality=1")]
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

    /// <summary>
    /// Every film frame but the last one comes back, once and without fields of another one, and with the time stamp that C gives it. C also loses
    /// the first one of some clips.
    /// </summary>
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
        Assert.Equal(film.Length - 1 - lost, o.Length);
        var times = Times(true, clip, pulldown + ",pullup");
        int same = 0, common = 0;
        foreach (var (hash, time) in Times(false, clip, pulldown + ",pullup"))
        {
            if (!times.TryGetValue(hash, out var t)) continue;
            common++;
            if (t == time) same++;
        }
        Assert.True(common >= film.Length - 8, $"{common} frames in common");
        Assert.Equal(common, same);
    }

    private static Dictionary<string, string> Times(bool port, string input, string filter) =>
        System.Text.Encoding.ASCII.GetString(Run(port, "-i", input, "-vf", filter, "-fps_mode", "passthrough", "-f", "framemd5", "-")).Split('\n')
            .Where(static l => l.StartsWith("0,", StringComparison.Ordinal)).Select(static l => l.Split(',')).ToDictionary(static l => l[5].Trim(), static l => l[2].Trim());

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

    [Theory]
    [InlineData("null", "xml", 6)]
    [InlineData("null", "binary", 6)]
    // more than one segment, blocks of different sizes, another time base
    [InlineData("crop=77:51,settb=1/90000,setpts=PTS+700", "xml", 100)]
    [InlineData("crop=77:51,settb=1001/30000", "binary", 100)]
    public void WritesTheSameSignature(string before, string format, int frames)
    {
        string clip = Clip(frames: frames);
        byte[][] files = new byte[2][];
        for (int i = 0; i < 2; i++)
        {
            string f = Path.Combine(_dir, $"signature{i}");
            Run(i == 1, "-i", clip, "-vf", $"{before},signature=filename={f}:format={format}", "-fps_mode", "passthrough", "-f", "null", "-");
            files[i] = File.ReadAllBytes(f);
        }
        Assert.NotEmpty(files[0]);
        Assert.Equal(files[0], files[1]);
    }

    /// <summary>Cells that change their brightness in ways that depend on the seed.</summary>
    private static byte[] Waves(int seed, int first, int frames)
    {
        var random = new Random(seed);
        var cells = Enumerable.Range(0, 64).Select(_ => (Phase: random.NextDouble() * 6, Speed: 0.05 + random.NextDouble() * 0.2)).ToArray();
        var o = new byte[frames * 64 * 64];
        for (int i = 0; i < o.Length; i++)
        {
            var (phase, speed) = cells[(i >> 9 & 7) * 8 + (i >> 3 & 7)];
            o[i] = (byte)(128 + 100 * Math.Sin(phase + speed * (first + (i >> 12))));
        }
        return o;
    }

    /// <summary>A part of the first video is in the second one. C decides in a race between its inputs whether it compares them at all.</summary>
    [Fact]
    public void FindsACommonPart()
    {
        string a = Path.Combine(_dir, "a.gray"), b = Path.Combine(_dir, "b.gray");
        File.WriteAllBytes(a, Waves(1, 0, 300));
        File.WriteAllBytes(b, [.. Waves(2, 0, 70), .. Waves(1, 90, 170), .. Waves(2, 70, 60)]);
        Assert.InRange(Offset(false)!.Value, 18, 22);
        Assert.InRange(Offset(true)!.Value, 18, 22);
        File.WriteAllBytes(b, Waves(3, 0, 300));
        Assert.Null(Offset(true));

        double? Offset(bool port)
        {
            string[] raw = ["-f", "rawvideo", "-pix_fmt", "gray", "-s", "64x64", "-r", "25", "-i"];
            for (int i = 0; i < 20; i++)
            {
                string log = Run(port, "info", [.. raw, a, .. raw, b, "-filter_complex", "[0:v][1:v]signature=nb_inputs=2:detectmode=full:th_d=30000:th_dc=150000", "-f", "null", "-"]).Log;
                if (log.Contains("no matching of video 0 and 1", StringComparison.Ordinal)) return null;
                var m = System.Text.RegularExpressions.Regex.Match(log, @"matching of video 0 at ([\d.]+) and 1 at ([\d.]+), (\d+) frames matching");
                if (m.Success) return 25 * (double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) - double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
            }
            throw new InvalidOperationException("no result");
        }
    }
}
