using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Options of the MPEG-like video decoders that change the picture: <c>-idct</c>, <c>-skip_*</c>, <c>-ec</c>, <c>-flags</c>.</summary>
public class VideoDecoderOptionTests
{
    private static readonly Dictionary<string, string> s_clips = new()
    {
        ["m1.nut"] = "-c:v mpeg1video -bf 2 -b:v 900k",
        ["m2.nut"] = "-c:v mpeg2video -bf 2 -flags +ildct+ilme -b:v 1500k",
        ["422.nut"] = "-pix_fmt yuv422p -c:v mpeg2video -bf 2 -b:v 2M",
        ["m4.nut"] = "-c:v mpeg4 -bf 2 -flags +mv4+qpel -b:v 900k",
        ["h261.nut"] = "-c:v h261 -b:v 500k",
        ["h263.nut"] = "-c:v h263 -b:v 500k",
        ["wmv1.nut"] = "-c:v wmv1 -b:v 500k",
        ["wmv2.nut"] = "-c:v wmv2 -b:v 500k",
        ["rv20.rm"] = "-c:v rv20 -bf 0 -b:v 500k",
        ["mjpeg.nut"] = "-pix_fmt yuvj422p -c:v mjpeg -q:v 5",
        ["dv.nut"] = "-s 720x576 -pix_fmt yuv420p -c:v dvvideo",
        ["dnxhr.nut"] = "-pix_fmt yuv422p -c:v dnxhd -profile:v dnxhr_sq",
    };

    private static string Clip(string name) => Media("decopt-" + name, $"-f lavfi -i testsrc2=s=352x288:r=25,noise=alls=10:allf=t -frames:v 10 {s_clips[name]}");

    private static string Path(string name) => name.Contains('/') ? Fate(name) : Clip(name);

    private static void Same(string clip, string options) => AssertSame(Path(clip), "-map 0:v:0 -fps_mode passthrough -frames:v 10 -f framecrc", "-threads 1 " + options);

    [Theory]
    [InlineData("m1.nut")]
    [InlineData("m2.nut")]
    [InlineData("422.nut")]
    [InlineData("m4.nut")]
    [InlineData("h261.nut")]
    [InlineData("h263.nut")]
    [InlineData("wmv1.nut")]
    [InlineData("wmv2.nut")] // C ignores the option: the format has an IDCT of its own
    [InlineData("rv20.rm")]
    [InlineData("mjpeg.nut")]
    [InlineData("dv.nut")]
    [InlineData("dnxhr.nut")]
    public void Idct(string clip)
    {
        foreach (string idct in (string[])["int", "faani", "xvid", "simple"]) Same(clip, "-idct " + idct);
    }

    [Theory]
    [InlineData("m1.nut")]
    [InlineData("m2.nut")]
    [InlineData("m4.nut")]
    [InlineData("h261.nut")]
    [InlineData("h263.nut")]
    [InlineData("rv20.rm")]
    [InlineData("vc1/SA10143.vc1")]
    [InlineData("vc1/SMM0015.rcv")]
    [InlineData("real/rv30.rm")]
    [InlineData("real/spygames-2MB.rmvb")]
    [InlineData("svq1/marymary-shackles.mov")]
    [InlineData("prores/gray.mov")]
    public void SkipFrame(string clip)
    {
        foreach (string skip in (string[])["noref", "nointra", "nokey"]) Same(clip, "-skip_frame " + skip);
    }

    [Theory]
    [InlineData("m2.nut", "-skip_idct noref")]
    [InlineData("m2.nut", "-skip_idct nokey")]
    [InlineData("m2.nut", "-skip_top 3 -skip_bottom 2")]
    [InlineData("m4.nut", "-skip_idct noref")]
    [InlineData("m4.nut", "-skip_idct all")]
    [InlineData("h261.nut", "-skip_idct nokey")]
    [InlineData("vc1/SA10143.vc1", "-skip_loop_filter nokey")]
    [InlineData("vc1/SMM0015.rcv", "-skip_loop_filter all")]
    [InlineData("vc1/SA00050.vc1", "-flags low_delay")]
    [InlineData("prores/gray.mov", "-flags +gray")]
    public void Other(string clip, string options) => Same(clip, options);

    [Theory]
    [InlineData("m2.nut", "guess_mvs")]
    [InlineData("m2.nut", "deblock+favor_inter")]
    [InlineData("m4.nut", "guess_mvs")]
    [InlineData("h263.nut", "deblock+favor_inter")]
    public void Concealment(string clip, string ec)
    {
        // a few changed bytes in the middle of every packet
        string damaged = Media($"decopt-dmg-{clip}", $"-i {Clip(clip)} -c copy -bsf:v noise=amount=3000");
        AssertSame(damaged, "-fps_mode passthrough -f framecrc", $"-threads 1 -ec {ec}");
    }

    /// <summary>Packets with only the first slice are refused unless -flags2 +chunks is given.</summary>
    [Fact]
    public void Chunks()
    {
        byte[] d = File.ReadAllBytes(Media("decopt-chunks.m2v", "-f lavfi -i color=gray:s=1280x720:r=25 -frames:v 6 -c:v mpeg2video -bf 0 -qscale 31"));
        var o = new List<byte>();
        bool keep = true;
        for (int i = 0, pictures = 0; i < d.Length; i++)
        {
            if (i + 3 < d.Length && d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1)
            {
                if (d[i + 3] == 0) pictures++;
                keep = pictures < 2 || d[i + 3] is < 2 or > 0xaf;
            }
            if (keep) o.Add(d[i]);
        }
        string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"chunks-{Guid.NewGuid():N}.m2v");
        try
        {
            File.WriteAllBytes(file, [.. o]);
            AssertSame(file, "-fps_mode passthrough -f framecrc", "-threads 1 -flags2 +chunks");
        }
        finally { File.Delete(file); }
    }

    /// <summary>The blocks before the error in the last macroblock stay.</summary>
    [Theory]
    [InlineData(20000)]
    [InlineData(30000)]
    [InlineData(40000)]
    public void DamagedMjpeg(int amount)
    {
        string damaged = Media($"decopt-dmg-{amount}-mjpeg.nut", $"-i {Clip("mjpeg.nut")} -frames:v 1 -c copy -bsf:v noise=amount={amount}");
        AssertSame(damaged, "-fps_mode passthrough -f framecrc", "-threads 1");
    }

    /// <summary>The DPCM macroblocks of a damaged picture are written only when all three planes are good.</summary>
    [Fact]
    public void DamagedStudio()
    {
        string damaged = Media("decopt-dmg-sstp.nut", $"-i {Fate("mpeg4/mpeg4_sstp_dpcm.m4v")} -c copy -bsf:v noise=amount=20000");
        AssertSame(damaged, "-fps_mode passthrough -f framecrc", "-threads 1");
    }
}
