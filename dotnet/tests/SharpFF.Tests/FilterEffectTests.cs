using System.Globalization;
using System.Text;
using SharpFF.Filter;
using SharpFF.Util;
using static SharpFF.Tests.FilterTests;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Like <see cref="FilterTests"/>: every line is a filter graph compared byte for byte with the reference.</summary>
public class FilterEffectTests
{
    private static void SameAudio(string line)
    {
        foreach (var f in (string[])[Stereo, Surround, Mono32]) AssertSame(f, $"-af {line} -c:a pcm_f64le -f framecrc");
    }

    private static void SameVideo(string line)
    {
        Same(Video, line);
        if (!NeedsVideoSize(line)) Same(Odd, line);
    }

    private static bool NeedsVideoSize(string l) => l.Contains("x0=");

    [Fact]
    public void Effects() => Run(EffectList, SameAudio);

    [Fact]
    public void Biquads() => Run(BiquadList, SameAudio);

    /// <summary>With unselected channels, C passes blocks through buffers that start silent.</summary>
    [Fact]
    public void BiquadChannels() => Run(BiquadChannelList, static l =>
    {
        foreach (var f in (string[])[Stereo, Surround]) AssertSame(f, $"-af {l} -c:a pcm_f64le -f framecrc");
    });

    [Fact]
    public void RotateTile() => Run(RotateTileList, SameVideo);

    [Fact]
    public void Curves() => Run(CurvesList, SameVideo);

    [Fact]
    public void Vignette() => Run(VignetteList, SameVideo);

    [Fact]
    public void Concat()
    {
        Run(ConcatList, SameVideo);
        Run(ConcatAudioList, static l => AssertSame(Stereo, $"-af {l} -c:a pcm_f64le -f framecrc"));
        // one output of the graph at a time: the tool maps a single stream per option
        Run(ConcatBothList, static l =>
        {
            AssertSame(Video, $"{Exact}-vf nullsink;{l};[a]anullsink -enc_time_base filter -f framecrc", hashOnly: true);
            AssertSame(Stereo, $"{Exact}-af anullsink;{l};[v]nullsink -enc_time_base filter -f framecrc", hashOnly: true);
        });
    }

    [Fact]
    public void Lut3d()
    {
        string dir = Directory.CreateTempSubdirectory("lut3d").FullName;
        try
        {
            foreach (var (name, text) in LutFiles()) File.WriteAllText(Path.Combine(dir, name), text);
            Run(Lut3dList, l => SameVideo(l.Replace("@", dir + "/")));
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>Damaged tables either load or raise <see cref="SharpFFException"/>.</summary>
    [Fact]
    public void MalformedLuts()
    {
        string dir = Directory.CreateTempSubdirectory("lut3dbad").FullName;
        var r = new Random(3);
        using var video = new Frame();
        video.AllocVideo(PixelFormat.Gbrp, 32, 32);
        const string chars = "0123456789.-+eE \n\tLUT_3D\0";
        try
        {
            foreach (var (name, text) in LutFiles())
                for (int i = 0; i < 150; i++)
                {
                    var s = new StringBuilder(text);
                    // mostly in the header, which has the sizes
                    for (int k = r.Next(1, 5); k > 0; k--)
                    {
                        int at = r.Next(r.Next(2) == 0 ? Math.Min(120, s.Length) : s.Length);
                        switch (r.Next(4))
                        {
                            case 0: s.Remove(at, r.Next(1, Math.Min(40, s.Length - at + 1))); break;
                            case 1: s.Insert(at, chars[r.Next(chars.Length)]); break;
                            case 2: if (r.Next(4) == 0 && at > 0) s.Length = at; break;
                            default: s[at] = chars[r.Next(chars.Length)]; break;
                        }
                    }
                    string path = Path.Combine(dir, name);
                    File.WriteAllText(path, s.ToString());
                    try
                    {
                        using var g = new FilterGraph();
                        g.Parse("lut3d=" + path);
                        var input = g.AddInput(new BufferSource(video, new(1, 25), new(25, 1)), g.OpenInputs[0].Filter, g.OpenInputs[0].Pad);
                        var output = g.AddOutput(g.OpenOutputs[0].Filter, g.OpenOutputs[0].Pad);
                        g.Configure();
                        using var t = new Frame();
                        t.Ref(video);
                        t.Pts = 0;
                        input.Push(t);
                        input.Close(1);
                        while (output.Pull(t)) t.Unref();
                    }
                    catch (SharpFFException) { }
                    catch (Exception e) { Assert.Fail($"{name} #{i}: {e}"); }
                }
        }
        finally { Directory.Delete(dir, true); }
    }

    private static IEnumerable<(string, string)> LutFiles()
    {
        var r = new Random(1);
        string F(double v) => v.ToString("F6", CultureInfo.InvariantCulture);
        string Entry(int a, int b, int c, int n) => $"{F(a / (n - 1.0) + r.NextDouble() * 0.2 - 0.1)} {F(b / (n - 1.0) + r.NextDouble() * 0.2 - 0.1)} {F(c / (n - 1.0) + r.NextDouble() * 0.2 - 0.1)}\n";
        string Table(int n, Func<int, int, int, string> entry)
        {
            var s = new StringBuilder();
            for (int a = 0; a < n; a++) for (int b = 0; b < n; b++) for (int c = 0; c < n; c++) s.Append(entry(a, b, c));
            return s.ToString();
        }
        yield return ("t.cube", "TITLE \"x\"\n# comment\nLUT_3D_SIZE 7\nDOMAIN_MIN 0 0 0\nDOMAIN_MAX 1 1 1\n\n" + Table(7, (a, b, c) => Entry(c, b, a, 7)));
        yield return ("t.dat", "3DLUTSIZE 5\n" + Table(5, (a, b, c) => Entry(a, b, c, 5)));
        yield return ("t.3dl", "0 64 128\n" + Table(17, (a, b, c) => $"{a * 255} {b * 255} {c * 250}\n"));
        yield return ("t.m3d", "in 512\nout 1024\nformat lut\nvalues\tgreen red blue\n" + Table(8, (a, b, c) => $"{r.Next(1024)} {b * 146} {c * 146}\n"));
        string cube = Table(5, (a, b, c) => Entry(c, b, a, 5));
        yield return ("t.csp", "CSPLUTV100\n3D\n\nBEGIN METADATA\nx\nEND METADATA\n\n2\n0 1\n0 1\n2\n0 1\n0 1\n2\n0 1\n0 1\n\n5 5 5\n" + cube);
        yield return ("shaped.csp", "CSPLUTV100\n3D\n\n4\n0 0.2 0.6 1\n0 0.4 0.7 1\n3\n0 0.5 1\n0 0.3 1\n2\n0 1\n0 0.9\n\n5 5 5\n" + cube);
    }

    internal const string EffectList = """
        aecho
        aecho=0.8:0.9:40:0.3
        aecho=0.8:0.88:60|1000|3:0.4|0.2|0.9
        aecho=1:1:0.01|0.5|2:0.4|0.2|0.9
        aecho=0.6:0.5:300:0.5,aformat=s16p
        aformat=dblp,aecho=0.8:0.9:40|7:0.3|0.1
        aformat=s32p,aecho=0.8:0.9:40|7:0.3|0.1
        aformat=fltp,aecho=0.8:0.9:40|7:0.3|0.1
        areverse
        aformat=u8p,areverse
        aformat=s16p,areverse
        aformat=s64,areverse
        aformat=dblp,areverse
        loudnorm
        loudnorm=I=-16:TP=-1.5:LRA=11
        loudnorm=I=-10:TP=-6:LRA=5
        loudnorm=I=-5:TP=-9
        loudnorm=dual_mono=1
        loudnorm=I=-16:measured_I=-18:measured_LRA=5:measured_TP=-4:measured_thresh=-30
        atempo
        atempo=0.5
        atempo=0.73
        atempo=1.5
        atempo=2
        atempo=5
        atempo=60
        aformat=cl=5.1,atempo=0.8
        aformat=s16:cl=5.1,atempo=0.5
        aformat=dbl:cl=quad,atempo=2.5
        aformat=u8,atempo=1.3
        aformat=s32,atempo=1.3
        """;

    internal const string BiquadList = """
        equalizer=f=1000:g=6
        equalizer=f=1000:g=6:b=3000:a=dii:r=s16
        equalizer=f=1000:t=h:w=200:g=-10:b=4096:a=dii:r=s32
        equalizer=1000:o:2:5:a=zdf:r=s16
        bass=g=6:a=zdf:r=f32
        bass=g=-3:f=200:p=1:a=svf:r=f64
        lowshelf=g=5:t=s:w=0.7:a=svf:r=f64
        treble=g=4:a=latt:r=s16
        treble=g=4:p=1:f=2000:a=latt:r=s16
        highshelf=g=-5:f=2000:t=k:w=1:a=tdii:r=auto
        tiltshelf=g=3:a=tdii:r=s32
        tiltshelf=g=3:p=1:a=tdi:r=f32
        bandpass=f=1000:a=tdi:r=auto
        bandpass=f=1000:csg=1:w=2:a=dii:r=f64
        bandreject=f=1000:t=h:w=100:a=dii:r=f64
        lowpass=a=di:r=auto
        lowpass=f=1000:p=1:a=di:r=auto
        highpass=f=300
        highpass=f=300:b=32:a=zdf:r=f32
        highpass=f=300:p=1:b=4096:a=dii:r=auto
        allpass=f=700:a=zdf:r=auto
        biquad=a0=2:a1=-1:a2=0.5:b0=1:b1=0.3:b2=-0.2
        biquad=a0=2:a1=-1:a2=0.5:b0=1:b1=0.3:b2=-0.2:b=3000:a=svf:r=f64
        lowpass=n=1:f=800:m=0.6:b=256:a=tdii:r=f32
        equalizer=f=50000:a=zdf:r=auto
        lowpass=c=FL:a=zdf:r=s16
        highpass=c=FR+LFE:f=500:a=svf:r=auto
        lowpass=enable=gt(t\,0.2):a=svf:r=s32
        bass=g=30:a=latt:r=f64
        equalizer=f=440:g=30:w=0.1:a=latt:r=s32
        """;

    internal const string BiquadChannelList = """
        equalizer=f=1000:g=6:c=FL
        equalizer=f=1000:g=6:c=FL:b=1000
        lowpass=f=900:c=FR:b=4096:a=zdf
        bass=g=5:c=FL:b=512:m=0.5
        treble=g=5:c=FR:a=latt:b=300
        biquad=b0=0.5:b1=0.2:a1=0.1:c=FL:b=64
        allpass=f=500:c=FL:r=f32
        bandreject=f=700:c=FR:b=777:a=svf
        """;

    internal const string RotateTileList = """
        rotate=PI/6
        rotate=0.3*t:c=red@0.5
        rotate=n*0.1:ow=rotw(PI/6):oh=roth(PI/6):c=green
        rotate=PI/2:ow=ih:oh=iw
        rotate=PI
        rotate=3*PI/2:ow=ih:oh=iw
        rotate=0
        rotate=-0.7:bilinear=0
        rotate=1:ow=hypot(iw\,ih):oh=ow
        format=yuv420p10,rotate=0.4
        format=yuva444p16,rotate=0.4:bilinear=0
        format=gbrap,rotate=0.4
        format=rgb24,rotate=0.4
        format=rgb24,rotate=PI/2:ow=ih:oh=iw
        format=bgra,rotate=2.4:c=blue@0.3
        format=argb,rotate=PI
        format=yuv420p16,rotate=PI
        format=yuv410p,rotate=0.2
        tile
        tile=2x2
        tile=3x2:margin=7:padding=5:color=red
        tile=2x2:overlap=1
        tile=3x1:nb_frames=2
        tile=3x1:init_padding=1:color=blue
        format=rgb24,tile=2x3:overlap=2:padding=2
        format=yuv420p10,tile=3x3:nb_frames=7
        format=gray,tile=3x3:nb_frames=7
        """;

    internal const string CurvesList = """
        curves=color_negative
        curves=cross_process
        curves=darker
        curves=increase_contrast
        curves=lighter
        curves=linear_contrast
        curves=medium_contrast
        curves=negative
        curves=strong_contrast
        curves=vintage
        curves=vintage:interp=pchip
        curves=cross_process:interp=pchip
        curves=strong_contrast:interp=pchip
        curves=r='0/0.1|0.4/0.6|0.8/0.7':g=0.5/0.2
        curves=all='0.2/0.1|0.4/0.6|0.8/0.7':m='0/0.2|1/0.8':interp=pchip
        curves=all='0.2/0.1|0.8/0.7':interp=pchip
        format=rgba,curves=vintage
        format=argb,curves=vintage:interp=pchip
        format=0rgb,colorbalance=rs=0.4:gm=-0.5:bh=0.3
        format=rgb0,colorbalance=rs=0.4:gm=-0.5:bh=0.3:pl=1
        format=bgr48,curves=vintage
        format=rgba64,curves=vintage:interp=pchip
        format=bgra64,colorbalance=rs=0.4:gm=-0.5:bh=0.3
        format=gbrap,colorbalance=rs=0.4:gm=-0.5:bh=0.3:pl=1
        format=gbrp10,curves=vintage
        format=gbrap10,curves=vintage:interp=pchip
        format=gbrp12,colorbalance=rs=0.4:gm=-0.5:bh=0.3
        format=gbrap12,colorbalance=rs=0.4:gm=-0.5:bh=0.3:pl=1
        format=gbrp16,curves=vintage
        format=gbrap16,curves=vintage:interp=pchip
        """;

    internal const string VignetteList = """
        vignette
        vignette=PI/4:mode=backward
        vignette=a=1.57:mode=backward:dither=0
        vignette=x0=10:y0=20
        vignette=a='PI/4+t':eval=frame
        vignette=aspect=16/9
        vignette=mode=wavelet
        vignette=mode=wavelet:noise=20
        vignette=mode=wavelet:noise=20:decimated=1
        vignette=mode=wavelet:dither=0:decimated=1
        format=rgb24,vignette
        format=rgb24,vignette=mode=wavelet:noise=8
        format=yuv410p,vignette
        format=yuv422p,vignette=mode=wavelet:noise=8
        format=yuv440p,vignette=mode=wavelet:noise=8:decimated=1
        format=gray,vignette
        scale=20:7,vignette=mode=wavelet:noise=8
        vignette=x0=30.5:y0=70.25:aspect=3/2
        """;

    internal const string ConcatList = """
        split[a][b];[a][b]concat
        split=3[a][b][c];[a]trim=end_frame=3[a];[b]trim=start_frame=4,setpts=PTS-STARTPTS[b];[a][b][c]concat=n=3
        split[a][b];[a]fps=10[a];[a][b]concat
        split[a][b];[b]hflip[b];[a][b]concat
        split[a][b];[b]format=rgb24[b];[a][b]concat
        """;

    internal const string ConcatAudioList = """
        asplit[a][b];[a][b]concat=v=0:a=1
        asplit[a][b];[a]atrim=end=0.123[a];[a][b]concat=v=0:a=1
        asplit[a][b];[a]aformat=s32,volume=0.5[a];[a][b]concat=v=0:a=1
        """;

    internal const string ConcatBothList = """
        testsrc2=d=0.5,format=yuv420p[v0];testsrc2=d=0.8,format=yuv420p[v1];sine=d=0.3[a0];sine=d=1:f=300[a1];[v0][a0][v1][a1]concat=n=2:v=1:a=1[v][a]
        testsrc2=d=0.5,format=yuv420p[v0];testsrc2=d=0.8:r=10,format=yuv420p[v1];sine=d=0.7[a0];sine=d=0.5:f=300[a1];[v0][a0][v1][a1]concat=n=2:v=1:a=1[v][a]
        testsrc2=d=0.5,format=yuv420p[v0];testsrc2=d=0.4,format=yuv420p[v1];testsrc=d=0.2,format=yuv420p[v2];sine=d=0.1[a0];sine=d=0.1:f=300[a1];sine=d=0.5:r=48000[a2];[v0][a0][v1][a1][v2][a2]concat=n=3:v=1:a=1[v][a]
        """;

    internal const string Lut3dList = """
        format=gbrap12,lut3d=@t.cube:interp=tetrahedral
        format=gbrap12,lut3d=@t.cube:interp=prism
        format=gbrp10,lut3d=@t.cube:interp=tetrahedral
        format=gbrp10,lut3d=@t.cube:interp=nearest
        format=gbrp9,lut3d=@t.cube:interp=tetrahedral
        format=gbrp9,lut3d=@t.cube:interp=nearest
        format=rgb24,lut3d=@t.cube:interp=tetrahedral
        format=rgb24,lut3d=@t.cube:interp=trilinear
        format=gbrp16,lut3d=@t.cube:interp=prism
        format=gbrp,lut3d=@t.cube:interp=nearest
        format=bgra64,lut3d=@t.dat:interp=trilinear
        format=rgb24,lut3d=@t.dat:interp=trilinear
        format=gbrap16,lut3d=@t.dat:interp=trilinear
        format=bgr24,lut3d=@t.dat:interp=trilinear
        format=gbrp16,lut3d=@t.dat:interp=prism
        format=gbrp,lut3d=@t.dat:interp=nearest
        format=rgba,lut3d=@t.3dl:interp=pyramid
        format=rgb24,lut3d=@t.3dl:interp=pyramid
        format=gbrap16,lut3d=@t.3dl:interp=nearest
        format=gbrp14,lut3d=@t.3dl:interp=trilinear
        format=gbrap12,lut3d=@t.3dl:interp=trilinear
        format=gbrp16,lut3d=@t.3dl:interp=trilinear
        format=gbrp,lut3d=@t.3dl:interp=trilinear
        format=gbrp14,lut3d=@t.m3d:interp=trilinear
        format=bgra64,lut3d=@t.m3d:interp=trilinear
        format=rgba,lut3d=@t.m3d:interp=prism
        format=rgb24,lut3d=@t.m3d:interp=trilinear
        format=gbrp,lut3d=@t.m3d:interp=prism
        format=gbrp16,lut3d=@t.m3d:interp=prism
        format=gbrp,lut3d=@t.m3d:interp=nearest
        format=bgra64,lut3d=@t.csp:interp=prism
        format=0bgr,lut3d=@t.csp:interp=nearest
        format=rgb48,lut3d=@t.csp:interp=trilinear
        format=gbrp9,lut3d=@t.csp:interp=nearest
        format=gbrap,lut3d=@t.csp:interp=trilinear
        format=gbrp16,lut3d=@t.csp:interp=pyramid
        format=gbrp,lut3d=@t.csp:interp=prism
        format=gbrp16,lut3d=@shaped.csp:interp=trilinear
        format=rgba,lut3d=@shaped.csp:interp=prism
        format=gbrp10,lut3d=@shaped.csp:interp=pyramid
        format=rgb24,lut3d=@shaped.csp:interp=prism
        format=gbrp16,lut3d=@shaped.csp:interp=trilinear
        format=gbrp,lut3d=@shaped.csp:interp=prism
        """;
}
