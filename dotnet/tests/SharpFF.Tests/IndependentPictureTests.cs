using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>
/// The implementations in src/SharpFF.Filter/Independent that SharpFF.Filter.Gpl would replace: the tool runs as a process with SHARPFF_NO_GPL=1.
/// Every line is "input | filter graph"; pictures, times and metadata must be those of C unless a test says otherwise.
/// </summary>
public class IndependentPictureTests
{
    private const string Src = "testsrc2=s=130x98:r=25:d=0.4", Noisy = "testsrc2=s=130x98:r=25:d=0.3,noise=alls=12:allf=t";
    private static readonly ConcurrentDictionary<string, string> s_raw = new();

    internal static (int Code, byte[] Output, string Error) Port(params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        psi.Environment["SHARPFF_NO_GPL"] = "1";
        foreach (string a in (string[])[Path.Combine(AppContext.BaseDirectory, "sff.dll"), .. args]) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var err = p.StandardError.ReadToEndAsync();
        var ms = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(ms);
        p.WaitForExit();
        return (p.ExitCode, ms.ToArray(), err.Result);
    }

    private static (int Code, byte[] Output, string Error) C(params string[] args) => ExecAny(Path.Combine(RefDir, "ffmpeg"), args);

    /// <summary>A lavfi source, "raw:FORMAT:WxH" (made by C, so that no scaler of the port takes part) or "fate:FILE" with its side data.</summary>
    private static string[] Input(string s)
    {
        string[] f = s.Split(':', 3);
        if (f[0] == "fate") return ["-threads", "1", "-export_side_data", "venc_params+mvs", "-i", Fate(f[1])];
        if (f[0] != "raw") return ["-f", "lavfi", "-i", s];
        string file = s_raw.GetOrAdd(s, _ =>
        {
            string path = Path.Combine(Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sharpff-independent-" + Environment.ProcessId)).FullName, $"{f[1]}-{f[2]}.raw");
            File.WriteAllBytes(path, Reference.FFmpeg("-f", "lavfi", "-i", $"testsrc2=s=640x480:r=25,noise=alls=12:allf=t,scale={f[2].Replace('x', ':')}", "-frames:v", "3", "-pix_fmt", f[1], "-f", "rawvideo", "-"));
            return path;
        });
        return ["-f", "rawvideo", "-pix_fmt", f[1], "-s", f[2], "-r", "25", "-i", file];
    }

    private static string[] Command(string line, params string[] output)
    {
        int bar = line.IndexOf('|');
        return ["-v", "warning", "-nostdin", .. Input(line[..bar].Trim()), "-an", "-lavfi", line[(bar + 1)..].Trim(), "-frames:v", "40", "-fps_mode", "passthrough", "-bitexact", .. output];
    }

    private static void Same(string line)
    {
        string[] a = Command(line, "-f", "framecrc", "-");
        var (r, n) = (C(a), Port(a));
        Assert.True(r.Code == 0 && r.Output.Length > 130, r.Error);
        Assert.True(n.Code == 0, n.Error);
        Assert.Equal(Encoding.Latin1.GetString(r.Output), Encoding.Latin1.GetString(n.Output));
    }

    /// <summary>The metadata and the messages about flags.</summary>
    private static void SameMetadata(string line)
    {
        string[] a = Command(line + ",metadata=mode=print:file=-", "-f", "null", "-");
        var (r, n) = (C(a), Port(a));
        Assert.True(r.Code == 0 && r.Output.Length > 100, r.Error);
        Assert.Equal(Encoding.Latin1.GetString(r.Output), Encoding.Latin1.GetString(n.Output));
    }

    private static void Run(string lines, Action<string> test) => FilterTests.Run(lines, l => test(l.Replace("SRC", Src).Replace("NOISY", Noisy)));

    /// <summary>PSNR, largest and mean difference of the pictures.</summary>
    private static (double Psnr, int Max, double Mean) Compare(string line, Range part = default)
    {
        string[] a = Command(line, "-f", "rawvideo", "-");
        byte[] r = C(a).Output, n = Port(a).Output;
        Assert.NotEmpty(r);
        Assert.Equal(r.Length, n.Length);
        if (!part.Equals(default)) (r, n) = (r[part], n[part]);
        double sum = 0, mean = 0;
        int max = 0;
        for (int i = 0; i < r.Length; i++)
        {
            int d = Math.Abs(r[i] - n[i]);
            mean += r[i] - n[i];
            (sum, max) = (sum + d * d, Math.Max(max, d));
        }
        return (sum == 0 ? double.PositiveInfinity : 10 * Math.Log10(255 * 255 / (sum / r.Length)), max, mean / r.Length);
    }

    [Fact]
    public void Blur() => Run("""
        SRC | boxblur
        SRC | boxblur=3:1:2:3
        SRC | boxblur=luma_radius=min(h\,w)/10:luma_power=1:chroma_radius=min(cw\,ch)/10:chroma_power=1
        SRC | boxblur=30:1:20
        raw:yuva444p:131x97 | boxblur=3:2:2:1:4:1
        raw:yuv422p10le:132x97 | boxblur=3:2
        raw:gbrp:131x97 | boxblur=5:2
        raw:gray16le:131x97 | boxblur=7:3
        """, Same);

    /// <summary>C blurs only one half of the rows of interleaved chroma; the port blurs both components, luma is the same.</summary>
    [Fact]
    public void BlurInterleaved()
    {
        Assert.Equal(0, Compare("raw:nv12:132x96 | select=eq(n\\,0),boxblur=3:2", ..(132 * 96)).Max);
        // the same chroma as the planar format gives
        string[] planar = Command("raw:nv12:132x96 | format=yuv420p,boxblur=3:2", "-f", "framecrc", "-"), both = Command("raw:nv12:132x96 | boxblur=3:2,format=yuv420p", "-f", "framecrc", "-");
        Assert.Equal(Port(planar).Output, Port(both).Output);
    }

    [Fact]
    public void Colours() => Run("""
        SRC | eq=contrast=1.3:brightness=0.1
        SRC | eq=1.5:-.2:1.4:1.2:.9:1.1:1.3:.7
        SRC | eq=gamma=2.2:saturation=0
        SRC | eq=contrast=-1.2
        SRC | eq=contrast=n/5:brightness=t:eval=frame
        raw:yuv422p:131x97 | eq=1.2:.1:2
        raw:gray:131x97 | eq=1.2:.1:2
        SRC | colormatrix=bt709:bt601
        SRC | colormatrix=bt2020:fcc
        SRC | colormatrix=smpte240m:bt709:enable=gt(n\,3)
        SRC | setparams=colorspace=bt709,colormatrix=dst=bt601
        raw:uyvy422:132x96 | colormatrix=bt601:bt709
        raw:yuv444p:131x97 | colormatrix=fcc:smpte240m
        raw:rgb24:131x97 | histeq
        raw:rgba:131x97 | histeq=.4:.3
        raw:bgr24:131x97 | histeq=strength=1:intensity=.7
        raw:rgb24:640x480 | histeq=.7:.1
        """, Same);

    /// <summary>
    /// The random numbers of C are not known, so single pixels differ, but the range and the mean of the values are the same. Measured on this
    /// source: 33.9 dB (weak), 28.6 dB (strong); on four FATE clips 27.9 to 62.5 dB and 23.7 to 57 dB, mean difference below 0.03.
    /// </summary>
    [Theory]
    [InlineData("raw:rgb24:640x480 | histeq=.2:.21:weak", 32)]
    [InlineData("raw:rgb24:640x480 | histeq=.2:.21:strong", 27)]
    public void Antibanding(string line, double psnr)
    {
        var (p, _, mean) = Compare(line);
        Assert.InRange(mean, -.1, .1);
        Assert.True(p >= psnr, $"{line}: {p:0.0} dB");
    }

    [Fact]
    public void Geometry() => Run("""
        SRC | delogo=x=10:y=10:w=33:h=21
        SRC | delogo=x=11:y=9:w=33:h=21:show=1
        SRC | setsar=16/11,delogo=x=11:y=9:w=70:h=50
        SRC | delogo=x=10+n:y=10+t*20:w=33:h=21
        raw:yuva420p:131x97 | delogo=17:11:32:27
        SRC | perspective=10:5:W-20:3:5:H-10:W:H
        SRC | perspective=10:5:W-20:3:5:H-10:W:H:cubic
        SRC | perspective=10:5:W-20:3:5:H-10:W:H:cubic:destination
        SRC | perspective=in:on:W-in:3:5:H-10:W:H:eval=frame
        SRC | perspective=-30:-20:W+20:-10:-5:H+40:W+10:H+10:cubic
        raw:yuva444p:131x97 | perspective=10:5:W-20:3:5:H-10:W:H
        """, Same);

    [Fact]
    public void Fields() => Run("""
        NOISY | interlace
        NOISY | interlace=bff:complex
        NOISY | setfield=tff,interlace
        NOISY | tinterlace=0
        NOISY | tinterlace=1
        NOISY | tinterlace=2
        NOISY | tinterlace=3
        NOISY | tinterlace=4
        NOISY | tinterlace=5:flags=cvlpf
        NOISY | tinterlace=4:flags=vlpf+exact_tb
        NOISY | setfield=tff,tinterlace=6
        NOISY | setfield=bff,tinterlace=6
        NOISY | tinterlace=7
        raw:yuv422p10le:132x97 | tinterlace=5:flags=cvlpf
        NOISY | phase
        NOISY | phase=u
        NOISY | setfield=bff,phase=A
        NOISY | setfield=tff,phase=a
        NOISY | phase=T
        NOISY | phase=t:enable=gt(n\,3)
        raw:yuv420p:132x96 | repeatfields
        fate:mpeg2/sony-ct3.bs | repeatfields
        fate:mpeg2/sony-ct3.bs | tinterlace=6
        """, Same);

    [Fact]
    public void Stereo() => Run("""
        raw:yuv420p:160x96 | stereo3d
        raw:yuv420p:160x96 | setsar=5/3,stereo3d=sbs2l:abr
        raw:yuv420p:160x96 | stereo3d=abl:sbsr
        raw:yuv420p:160x96 | stereo3d=ab2r:irl
        raw:yuv420p:160x96 | stereo3d=irl:sbsl
        raw:yuv420p:160x96 | stereo3d=sbsl:icl
        raw:yuv420p:160x96 | stereo3d=icl:ml
        raw:yuv420p:160x96 | stereo3d=sbsr:chl
        raw:yuv420p:160x96 | stereo3d=irl:chr
        raw:yuv420p:160x96 | stereo3d=al:sbsl
        raw:rgb48le:160x96 | stereo3d=sbsl:icr
        raw:rgb24:160x96 | stereo3d=sbsl:arcg
        raw:rgb24:160x96 | stereo3d=abr:arch
        raw:rgb24:160x96 | stereo3d=sbsl:arcc
        raw:rgb24:160x96 | stereo3d=sbsl:arcd
        raw:rgb24:160x96 | stereo3d=sbsl:agmd
        raw:rgb24:160x96 | stereo3d=sbsl:aybd
        raw:rgb24:160x96 | stereo3d=sbsl:aybh
        raw:rgb24:160x96 | stereo3d=sbsl:arbg
        testsrc2=s=1280x720:d=0.08 | stereo3d=sbsl:hdmi
        """, Same);

    [Fact]
    public void Detection() => Run("""
        SRC | blackframe=10:100
        SRC | blackframe=amount=0
        SRC | cropdetect
        SRC | cropdetect=reset=1:skip=0:limit=100
        SRC | pad=170:140:21:19,cropdetect=round=2:max_outliers=3:limit=60
        raw:yuv420p10le:131x97 | cropdetect=skip=0:round=2
        raw:rgb24:131x97 | cropdetect=skip=0:round=2
        testsrc2=s=320x240:r=25:d=1.4 | mestimate,cropdetect=mode=mvedges:skip=0
        testsrc2=s=320x240:r=25:d=1 | mestimate,cropdetect=mode=mvedges:low=.2:high=.3:mv_threshold=3:reset=7
        fate:filter/cropdetect.mp4 | mestimate,cropdetect=mode=mvedges
        fate:filter/cropdetect2.mp4 | mestimate,cropdetect=mode=mvedges
        """, SameMetadata);

    [Fact]
    public void Sources() => Run("""
        mptestsrc=m=5:r=30000/1001:d=2 | null
        mptestsrc=t=dc_luma | null
        mptestsrc=t=freq_luma | null
        mptestsrc=t=freq_chroma | null
        mptestsrc=t=amp_chroma | null
        mptestsrc=t=cbp | null
        mptestsrc=t=mv | null
        mptestsrc=t=dc_chroma | null
        mptestsrc=t=ring1 | null
        mptestsrc=t=ring2 | null
        perlin=random_mode=ken:xscale=20:yscale=15:tscale=5 | trim=end_frame=3
        perlin=random_mode=seed:random_seed=7:octaves=4:persistence=.5:xscale=9:yscale=7:s=333x211 | trim=end_frame=3
        perlin=random_mode=seed:seed=4000000000:octaves=3:xscale=1000:yscale=700:tscale=0 | trim=end_frame=3
        """, Same);

    [Fact]
    public void CodecView() => Run("""
        fate:mpeg4/packed_bframes.avi | codecview=qp=1:block=1
        fate:mpeg4/packed_bframes.avi | codecview=mv=pf+bf+bb
        fate:mpeg4/packed_bframes.avi | codecview=mvt=fp+bp:ft=bf
        fate:h264-conformance/CAPAMA3_Sand_F.264 | codecview=qp=1
        fate:h264-conformance/CVSE2_Sony_B.jsv | codecview=mvt=fp+bp:block=1
        """, Same);

    /// <summary>Input that C refuses is refused as well.</summary>
    [Fact]
    public void Errors() => Run("""
        SRC | boxblur=49
        SRC | delogo=x=0:y=10:w=33:h=21
        raw:yuv444p:27x13 | stereo3d=sbsl:abl
        raw:yuv444p:27x13 | stereo3d=irl:abl
        SRC | stereo3d=abl:hdmi
        """, static l =>
        {
            string[] a = Command(l, "-f", "null", "-");
            Assert.NotEqual(0, C(a).Code);
            Assert.NotEqual(0, Port(a).Code);
        });
}
