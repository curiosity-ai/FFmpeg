using FFmpeg.Filter;
using static FFmpeg.Tests.FilterTests;

namespace FFmpeg.Tests;

/// <summary>
/// Filter graphs compared with the reference. Lines starting with "odd " use the 101x57 yuv444p input, "flt " and "gfl " a picture with float samples, "p " is a complete lavfi graph whose frames, flags and metadata
/// are compared as ffprobe text ("P " puts the usual test source in front), and "! " means that both programs must refuse the graph.
/// "s " compares the file that the graph writes to "@";
/// "0 " compares with the scalar code of the reference, for filters that scale without accurate_rnd inside;
/// "~ " is for float filters whose output the SIMD code of the reference changes too: samples may differ by 1, at most 1 of 5000 of them;
/// "~20 " allows 2 % of them, for convolve and fftfilt: they cut results that are nearly integers, and the SIMD code of the reference changes 1 % of the samples against its own scalar code.
/// </summary>
public class VideoFilterTests
{
    private const string Source = "testsrc2=s=160x120:r=10:d=1.2,format=yuv420p,";

    /// <summary>One picture in gbrpf32le and grayf32le ("flt " and "gfl ").</summary>
    private static string Float => Reference.Media("filter_float.pfm", "-f lavfi -i testsrc2=s=83x46:d=0.04,format=gbrp,scale=flags=accurate_rnd+bitexact -frames:v 1 -pix_fmt gbrpf32le");
    private static string GrayFloat => Reference.Media("filter_gfloat.pfm", "-f lavfi -i testsrc2=s=83x46:d=0.04,format=gbrp,scale=flags=accurate_rnd+bitexact -frames:v 1 -pix_fmt grayf32le");

    /// <summary>Pictures that filters load themselves.</summary>
    private static string Picture(string name) => Reference.Media(name, name switch
    {
        "filter_object.pgm" => "-f lavfi -i testsrc2=s=160x120:d=0.04,format=yuv420p,extractplanes=y,crop=26:18:44:50 -frames:v 1",
        "filter_cover.jpg" => "-f lavfi -i mandelbrot=s=26x18:r=1,format=yuvj420p -frames:v 1 -bitexact",
        "filter_logo.pgm" => "-f lavfi -i color=black:s=160x120,format=gray,drawbox=20:10:31:17:white:fill,drawbox=100:80:20:20:white:3 -frames:v 1",
        _ => "-f lavfi -i color=black:s=160x120,format=rgb24,drawbox=20:10:31:17:red:fill,drawbox=100:80:20:20:white:3 -frames:v 1",
    });

    /// <summary>Filters that make new frames lose the time base of the demuxer.</summary>
    private static string Encode(string l) => (l[0] == '-' ? l : "-vf " + l) + " -enc_time_base filter";

    internal static void Check(string l)
    {
        l = l.Replace('¶', '\n');
        if (l.Contains('{')) l = l.Replace("{object}", Picture("filter_object.pgm")).Replace("{cover}", Picture("filter_cover.jpg")).Replace("{logo}", Picture("filter_logo.pgm")).Replace("{rgblogo}", Picture("filter_logo.png"));
        bool fails = l.StartsWith("! ");
        if (fails) l = l[2..];
        void Compare()
        {
            if (l[0] is 'P' or 'p' && l[1] == ' ') ProbeCompare.Same("-bitexact", "-f", "lavfi", "-i", (l[0] == 'P' ? Source : "") + l[2..], "-show_entries", "frame=pts,duration,width,height,pix_fmt,sample_aspect_ratio,interlaced_frame,top_field_first,key_frame,pict_type,color_range,color_space,color_primaries,color_transfer,chroma_location,alpha_mode:frame_tags:stream=width,height,pix_fmt,r_frame_rate,time_base,color_range,color_space,chroma_location,alpha_mode", "-of", "compact");
            else if (l.StartsWith("~ ")) Near(l[2..], 0.2);
            else if (l.StartsWith("~20 ")) Near(l[4..], 20);
            else if (l.StartsWith("s ")) Stats(l[2..]);
            else if (l.StartsWith("0 ")) Reference.AssertSame(l.StartsWith("0 odd ") ? Odd : Video, "-sws_flags +accurate_rnd+bitexact " + Encode(l[(l.StartsWith("0 odd ") ? 6 : 2)..]) + " -f framecrc", "-cpuflags 0");
            else if (l.StartsWith("odd ")) Same(Odd, Encode(l[4..]));
            else if (l.StartsWith("flt ")) Same(Float, Encode(l[4..]));
            else if (l.StartsWith("gfl ")) Same(GrayFloat, Encode(l[4..]));
            else Same(Video, Encode(l));
        }
        if (!fails) { Compare(); return; }
        string exe = Path.Combine(Reference.RefDir, "ffmpeg"), graph = l.StartsWith("odd ") ? l[4..] : l;
        string[] a = l[0] is 'P' or 'p' && l[1] == ' ' ? ["-f", "lavfi", "-i", (l[0] == 'P' ? Source : "") + l[2..]] : ["-i", l.StartsWith("odd ") ? Odd : Video, .. (graph[0] == '-' ? graph : "-vf " + graph).Split(' ')];
        Assert.NotEqual(0, Reference.ExecAny(exe, ["-v", "quiet", "-nostdin", .. a, "-f", "null", "-"]).Code);
        int code;
        try { code = Tool.Transcoder.Run(Tool.ToolOptions.Parse([.. a, "-f", "null", "-"])); }
        catch (Util.FFmpegException) { return; }
        Assert.True(code != 0, "the port accepts the graph");
    }

    private static void Stats(string l)
    {
        string[] files = [Path.GetTempFileName(), Path.GetTempFileName()];
        try
        {
            string args = "-sws_flags +accurate_rnd+bitexact " + Encode(l) + " -f framecrc";
            byte[] a = Reference.Ref(Video, args.Replace("@", files[0])), b = Reference.Net(Video, args.Replace("@", files[1]));
            Assert.Equal(a, b);
            Assert.Equal(File.ReadAllText(files[0]), File.ReadAllText(files[1]));
        }
        finally { foreach (string f in files) File.Delete(f); }
    }

    private static void Near(string l, double perMille)
    {
        string args = "-sws_flags +accurate_rnd+bitexact " + Encode(l) + " -f rawvideo";
        byte[] a = Reference.Ref(Video, args), b = Reference.Net(Video, args);
        Assert.Equal(a.Length, b.Length);
        int size = l.Contains("10le") || l.Contains("16le") ? 2 : 1, changed = 0;
        for (int i = 0; i < a.Length; i += size)
        {
            int d = size == 1 ? a[i] - b[i] : BitConverter.ToUInt16(a, i) - BitConverter.ToUInt16(b, i);
            if (d == 0) continue;
            changed++;
            Assert.InRange(d, -1, 1);
        }
        Assert.InRange(changed, 0, (int)(a.Length / size * perMille / 1000));
    }

    /// <summary>While set, <see cref="Run"/> only collects its graphs.</summary>
    [ThreadStatic] private static List<string>? t_seeds;

    [Fact]
    public void MalformedGraphs()
    {
        var seeds = t_seeds = [];
        try
        {
            foreach (var m in typeof(VideoFilterTests).GetMethods())
                if (m.Name != nameof(MalformedGraphs) && m.GetParameters().Length == 0 && m.GetCustomAttributes(typeof(FactAttribute), false).Length > 0) m.Invoke(this, null);
        }
        finally { t_seeds = null; }
        // not graphs with sources of their own, and none that name files
        var graphs = string.Join('\n', seeds).Split('\n').Where(static l => !l.StartsWith("p ") && !l.StartsWith("s ") && !l.Contains('{') && !l.Contains("file") && !l.Contains("/dev"))
            .Select(static l => l[(l.StartsWith("odd ") || l.StartsWith("flt ") || l.StartsWith("gfl ") || l.StartsWith("~20 ") ? 4 : l.Length > 2 && l[1] == ' ' ? 2 : 0)..].Replace('¶', '\n'));
        Assert.True(seeds.Count > 40);
        FilterTests.Fuzz([.. graphs], 6000, 160, 120, 1);
    }

    private static void Run(string lines)
    {
        if (t_seeds is { } seeds) seeds.Add(lines);
        else FilterTests.Run(lines, Check);
    }

    [Fact]
    public void Parameters() => Run("""
        setsar=2/1
        setsar=1.3333
        setsar=16:15
        setsar=w/h
        setsar=0
        setsar=sar=4/3:max=2
        setdar=16/9
        setdar=dar=1.85:max=10
        setdar=dar=0
        setdar=4:3
        ! setsar=-1
        ! setsar=foo
        P setsar=10/11,setdar=a*2
        P setparams=field_mode=tff:range=pc:color_primaries=bt709:color_trc=bt2020-10:colorspace=bt2020nc:chroma_location=topleft
        P setparams=field_mode=bff:range=tv
        P setparams=prog:unknown
        P setfield=tff
        P setfield=bff,setfield=prog
        P setfield=mode=bff
        P setrange=pc
        P setrange=limited
        P setrange=0
        ! setparams=range=foo
        framestep
        framestep=3
        framestep=step=5
        ! framestep=0
        tpad=start=3
        tpad=stop=3
        tpad=start=2:stop=2:color=red
        tpad=start=2:stop=4:start_mode=clone:stop_mode=clone
        tpad=start_duration=0.35:stop_duration=0.5:stop_mode=clone
        tpad=start_duration=0.35:color=blue@0.5,format=yuv444p
        odd tpad=start=2:stop=1:start_mode=add:stop_mode=clone
        tpad=stop=-1:stop_mode=clone,trim=end=2
        tpad=stop=-1,trim=end=2
        negate
        negate=negate_alpha=1
        negate=components=y
        negate=components=u+v
        ! negate=components=r
        odd negate
        format=rgb24,negate
        format=rgb24,negate=components=r+b
        format=rgba,negate=components=g+a
        format=argb,negate=components=b+a
        format=bgr0,negate
        format=rgba,negate=negate_alpha=1
        format=rgb48le,negate=components=g
        format=rgba64le,negate=components=r+a
        format=gbrp10le,negate=components=r
        format=gbrap,negate=components=a+g
        format=yuv420p10le,negate
        format=yuva444p12le,negate=negate_alpha=1
        format=gray,negate
        format=gray16le,negate
        format=nv12,negate
        negate=enable=between(t\,0.3\,0.6)
        """);

    [Fact]
    public void Planes() => Run("""
        extractplanes=y
        extractplanes=u
        extractplanes=v
        odd extractplanes=v
        format=yuv420p10le,extractplanes=u
        format=yuva420p,extractplanes=a
        format=nv12,extractplanes=v
        format=yuyv422,extractplanes=u
        format=rgb24,extractplanes=g
        format=argb,extractplanes=a
        format=rgba64le,extractplanes=b
        format=gbrp12le,extractplanes=r
        format=gray16le,extractplanes=y
        ! extractplanes=r
        ! extractplanes=a
        P extractplanes=y
        P format=rgba,extractplanes=a
        P format=gbrap,extractplanes=a
        P format=yuva444p,extractplanes=a
        extractplanes=y+u+v[y][u][v];[u]scale=160:120[u2];[v]scale=160:120[v2];[y][u2]hstack[a];[a][v2]hstack
        format=rgb24,extractplanes=r+g+b[r][g][b];[r][g][b]hstack=3
        extractplanes=y+u+v[y][u][v];[y][v][u]mergeplanes=0x001020:yuv420p
        split[a][b];[a][b]mergeplanes=0x001112:yuv420p
        format=yuv444p,mergeplanes=0x020100:yuv444p
        format=gbrp,mergeplanes=0x000201:format=gbrp
        format=yuv444p,mergeplanes=format=yuv444p:map0p=1:map1p=2:map2p=0
        format=gray,split=4[a][b][c][d];[a][b][c][d]mergeplanes=0x00102030:yuva444p
        format=gray16le,split=3[a][b][c];[a][b][c]mergeplanes=0x001020:yuv444p16le
        ! mergeplanes=0x001020:yuv420p
        ! mergeplanes=0x000000:rgb24
        ! format=yuv444p,mergeplanes=0x000102:yuv420p
        format=yuva420p,alphaextract
        format=rgba,alphaextract
        format=yuva444p10le,alphaextract
        split[a][b];[b]hflip,format=gray[c];[a][c]alphamerge
        split[a][b];[a]format=rgba[d];[b]hflip,format=gray[c];[d][c]alphamerge
        split[a][b];[a]format=abgr[d];[b]negate,format=gray[c];[d][c]alphamerge
        split[a][b];[b]trim=0.3:0.7,format=gray[c];[a][c]alphamerge=eof_action=pass
        split[a][b];[b]trim=0.3:0.7,format=gray[c];[a][c]alphamerge=shortest=1
        format=yuva420p,shuffleplanes=0:2:1:3
        shuffleplanes=0:2:1
        format=gbrp,shuffleplanes=2:0:1
        format=yuv444p,shuffleplanes=1:1:0
        format=yuv422p10le,shuffleplanes=0:2:2:0
        format=nv12,shuffleplanes=0:1
        swapuv
        odd swapuv
        format=yuv420p10le,swapuv
        format=yuva444p,swapuv
        shuffleplanes=0:2:1:0:enable=gt(t\,0.5)
        swapuv=enable=gt(t\,0.5)
        """);

    [Fact]
    public void Premultiply() => Run("""
        split[a][b];[b]hflip,format=gray[c];[a][c]premultiply
        split[a][b];[b]hflip,format=gray[c];[a][c]unpremultiply
        odd split[a][b];[b]hflip,format=gray[c];[a][c]premultiply=planes=1
        format=yuv444p,setrange=pc,split[a][b];[b]hflip,format=gray[c];[a][c]premultiply
        format=yuv444p10le,split[a][b];[b]hflip,format=gray10le[c];[a][c]premultiply
        format=yuv444p10le,split[a][b];[b]hflip,format=gray10le[c];[a][c]unpremultiply
        format=gbrp,split[a][b];[b]hflip,format=gray[c];[a][c]premultiply
        format=gbrp12le,split[a][b];[b]hflip,format=gray12le[c];[a][c]unpremultiply=planes=5
        format=gray16le,split[a][b];[b]hflip[c];[a][c]premultiply
        split[a][b];[b]hflip,format=gray[c];[a][c]alphamerge,premultiply=inplace=1
        split[a][b];[b]hflip,format=gray[c];[a][c]alphamerge,unpremultiply=inplace=1
        split[a][b];[b]hflip,format=gray[c];[a][c]alphamerge,format=yuva444p16le,premultiply=inplace=1
        split[a][b];[b]hflip,format=gray[c];[a][c]alphamerge,format=yuva444p16le,unpremultiply=inplace=1:planes=6
        split[a][b];[b]hflip,format=gray[c];[a][c]alphamerge,format=gbrap10le,premultiply=inplace=1
        split[a][b];[b]hflip,format=gray[c];[a][c]premultiply=enable=lt(t\,0.5)
        P format=yuva420p,premultiply=inplace=1
        P format=yuva420p,unpremultiply=inplace=1
        """);

    [Fact]
    public void Stack() => Run("""
        split[a][b];[a][b]hstack
        split[a][b];[a][b]vstack
        split=3[a][b][c];[a][b][c]vstack=inputs=3
        split[a][b];[b]scale=80:120[c];[a][c]hstack
        split[a][b];[b]scale=160:60[c];[a][c]vstack
        ! split[a][b];[b]scale=80:120[c];[a][c]vstack
        ! split[a][b];[b]scale=160:60[c];[a][c]hstack
        odd split[a][b];[a][b]hstack
        odd format=yuv420p,split=3[a][b][c];[a][b][c]hstack=3
        odd format=yuv410p,split=3[a][b][c];[a][b][c]vstack=3
        format=rgb24,split[a][b];[a][b]hstack
        format=nv12,split[a][b];[a][b]vstack
        format=yuyv422,split[a][b];[a][b]hstack
        format=yuv420p10le,split[a][b];[a][b]hstack
        split[a][b];[b]trim=0.2:0.6[c];[a][c]hstack
        split[a][b];[b]trim=0.2:0.6[c];[a][c]hstack=shortest=1
        split[a][b];[b]fps=25[c];[a][c]vstack
        split[a][b];[a][b]xstack
        split=4[a][b][c][d];[a][b][c][d]xstack=inputs=4:layout=0_0|w0_0|0_h0|w0_h0
        split=4[a][b][c][d];[a][b][c][d]xstack=grid=2x2
        split=3[a][b][c];[a][b][c]xstack=grid=3x1:shortest=1
        split=3[a][b][c];[b]scale=81:60[e];[a][e][c]xstack=inputs=3:layout=0_0|w0_7|w0+w1_h1+3:fill=green
        odd format=yuv420p,split=3[a][b][c];[a][b][c]xstack=inputs=3:layout=0_0|w0_0|13_h0:fill=0x3344ff
        split[a][b];[a][b]xstack=layout=0_0|w0_0:fill=none
        ! split=3[a][b][c];[a][b][c]xstack=inputs=3
        ! split[a][b];[a][b]xstack=layout=0_0|w1_0
        ! split[a][b];[a][b]xstack=layout=0_0
        fillborders=10:20:6:8
        fillborders=10:20:6:8:mirror
        fillborders=10:20:6:8:fixed:color=red
        fillborders=10:20:6:8:reflect
        fillborders=10:20:6:8:wrap
        fillborders=10:20:6:8:fade
        fillborders=10:20:6:8:margins
        odd fillborders=3:7:5:9:mirror
        odd fillborders=3:7:5:9:margins
        odd fillborders=3:7:5:9:fade:color=yellow
        format=yuv420p10le,fillborders=9:13:5:7:reflect
        format=yuv420p10le,fillborders=9:13:5:7:fade:0x445566
        format=yuv420p10le,fillborders=9:13:5:7:margins
        format=gbrp,fillborders=9:13:5:7:fixed:0x445566
        format=gbrp12le,fillborders=left=4:mode=fixed:color=0x445566
        format=gray,fillborders=9:13:5:7:wrap
        fillborders=0:0:4:0
        ! fillborders=81:81
        fillborders=8:8:8:8:fixed:enable=gt(t\,0.4)
        """);

    [Fact]
    public void Fields() => Run("""
        separatefields
        setfield=tff,separatefields
        setfield=bff,separatefields
        ! odd separatefields
        format=yuv420p10le,separatefields,weave
        separatefields,weave=first_field=bottom
        separatefields,doubleweave
        separatefields,doubleweave=b
        weave
        P weave
        P separatefields,weave=b
        P separatefields,doubleweave
        odd weave
        format=rgb24,weave
        format=pal8,weave
        field
        field=bottom
        odd field=top
        odd field=bottom
        P setfield=tff,field=type=bottom
        setfield=bff,fieldorder=tff
        setfield=tff,fieldorder=bff
        P setfield=tff,fieldorder=bff
        setfield=tff,fieldorder=tff
        fieldorder
        odd setfield=tff,fieldorder=bff
        format=yuv422p10le,setfield=bff,fieldorder=tff
        format=rgb24,setfield=bff,fieldorder=tff
        """);

    [Fact]
    public void Detect() => Run("""
        P blackdetect
        p color=black:s=64x48:r=10:d=1,split[a][b];[b]negate[c];[a][c]concat,blackdetect=d=0.5
        p color=black:s=64x48:r=10:d=1,split[a][b];[b]negate[c];[c][a]concat,blackdetect=d=0.5:pix_th=0
        p color=black:s=64x48:r=10:d=1,format=yuv420p10le,drawbox=0:0:10:10:white:t=fill,blackdetect=0.1:0.9
        p color=black:s=64x48:r=10:d=1,format=yuva420p,blackdetect=alpha=1
        P lutyuv=y=val/8+16,blackframe
        P lutyuv=y=val/8+16,blackframe=40:20
        P blackframe=0:255
        P pad=200:180:20:30,cropdetect
        P pad=200:180:20:30,cropdetect=0.1:2:0:skip=0
        P pad=200:180:20:30,cropdetect=limit=30:round=8:reset=3:skip=1:max_outliers=2
        P format=yuv420p10le,pad=201:181:21:31,cropdetect=24:0
        P pad=200:180:20:30,format=rgb24,cropdetect=24:4
        P format=nv12,cropdetect
        P freezedetect
        P fps=50,freezedetect=n=0.001:d=0.05
        P fps=40,format=yuv422p10le,freezedetect=noise=0.02:duration=0.04
        P idet
        P separatefields,weave,idet=half_life=3
        P setfield=tff,idet=analyze_interlaced_flag=4
        P format=yuv420p10le,idet=1.01:1.1:2
        P scdet
        P scdet=t=0.2
        P scdet=t=0.1:sc_pass=1
        P format=rgb24,scdet=1
        P format=yuv420p12le,scdet=1
        P bbox
        P lutyuv=y=val/2,bbox=min_val=100
        P format=gray10le,bbox=400
        P pad=200:180:20:30,bbox=16
        P entropy
        P entropy=diff
        P format=gbrp,entropy
        P format=yuv420p10le,entropy
        P format=yuva420p,entropy
        P format=gray,entropy
        P blurdetect
        P blurdetect=block_width=32:block_height=32:block_pct=50:planes=7
        P gblur,blurdetect=low=0.05:high=0.1:radius=10
        P signalstats
        P signalstats=stat=tout+vrep+brng
        P format=yuv444p10le,signalstats=stat=tout+vrep+brng
        P scale=flags=bitexact+accurate_rnd,format=yuv411p,signalstats
        P framestep=4,thumbnail=2
        P thumbnail=5
        P format=rgb24,thumbnail=5
        P format=argb,thumbnail=5
        P format=yuv420p10le,thumbnail=7
        signalstats=out=brng
        signalstats=out=tout:color=red
        signalstats=out=vrep
        odd signalstats=out=brng
        format=yuv422p12le,signalstats=stat=brng:out=tout:c=green
        edgedetect
        edgedetect=low=0.1:high=0.4
        edgedetect=mode=colormix
        edgedetect=mode=canny
        edgedetect=mode=canny:planes=y+v
        edgedetect=mode=colormix:planes=g
        odd edgedetect=mode=colormix
        odd edgedetect=mode=wires
        mpdecimate
        noise=alls=6:allf=t,mpdecimate=hi=700:lo=250:frac=0.2
        crop=99:81,noise=alls=9:allf=t,mpdecimate=hi=1200:lo=300:frac=0.5
        fps=30,mpdecimate=max=2
        fps=30,mpdecimate
        fps=30,mpdecimate=max=2
        fps=30,mpdecimate=max=-3
        fps=30,mpdecimate=keep=1
        fps=30,mpdecimate=mode=1:min=2
        mpdecimate=hi=2000:lo=640:frac=0.8
        fps=20,format=yuv420p10le,mpdecimate=hi=3000:lo=1000:frac=0.5
        P showinfo
        """);

    private static readonly string[] s_blendModes = "addition grainmerge and average burn darken difference grainextract divide dodge exclusion extremity freeze glow hardlight hardmix heat lighten linearlight multiply multiply128 negation normal or overlay phoenix pinlight reflect screen softlight subtract vividlight xor softdifference geometric harmonic bleach stain interpolate hardoverlay".Split(' ');

    [Fact]
    public void BlendModes() => Run(string.Join('\n', s_blendModes.SelectMany(static m => (string[])[$"tblend=all_mode={m}", $"tblend=all_mode={m}:all_opacity=0.37", $"format=yuv444p10le,tblend=all_mode={m}",
        $"odd format=yuv444p10le,tblend=all_mode={m}:all_opacity=0.7", $"format=yuv422p16le,tblend=all_mode={m}", $"format=gbrp12le,tblend=c0_mode={m}:c1_opacity=0.2:c2_mode={m}:c2_opacity=0"])));

    [Fact]
    public void Blend() => Run("""
        split[a][b];[b]hflip[c];[a][c]blend=all_mode=screen
        split[a][b];[b]hflip[c];[a][c]blend=c0_mode=addition:c1_opacity=0.4:c2_mode=and
        split[a][b];[b]hflip[c];[a][c]blend=all_expr='A*(X/W)+B*(1-X/W)'
        split[a][b];[b]hflip[c];[a][c]blend=c0_expr='if(gte(Y,H/2),A,B)*SW':c1_expr='mod(N*20+T*10,255)-128+TOP':all_expr=BOTTOM/SH
        odd split[a][b];[b]hflip[c];[a][c]blend=c0_mode=phoenix
        format=yuv420p10le,split[a][b];[b]vflip[c];[a][c]blend=all_expr='(A+B)*0.7'
        split[a][b];[b]trim=0.3:0.7[c];[a][c]blend=all_mode=average:shortest=1
        split[a][b];[b]trim=0.3:0.7[c];[a][c]blend=all_mode=average:eof_action=pass
        split[a][b];[b]trim=0.3:0.7[c];[a][c]blend=all_mode=average:repeatlast=0
        split[a][b];[b]hflip[c];[a][c]blend=all_mode=difference:enable=between(t\,0.3\,0.6)
        ! split[a][b];[b]scale=80:60[c];[a][c]blend
        ! split[a][b];[a][b]blend=all_mode=nosuch
        tblend=all_expr='A-B+N'
        tblend=all_mode=grainextract:enable=gt(t\,0.5)
        """);

    [Fact]
    public void Keys() => Run("""
        chromakey=red
        chromakey=red:0.2:0.1
        chromakey=0x40a0c0:0.15:0.3:yuv=1
        odd chromakey=blue:0.3
        odd chromakey=blue:0.3:0.2
        format=yuva422p10le,chromakey=green:0.25:0.1
        format=yuva444p16le,chromakey=green:0.25
        chromahold=red:0.2
        chromahold=red:0.2:0.2
        odd chromahold=0x808040:0.1:0.05:yuv=1
        format=yuv420p10le,chromahold=yellow:0.2:0.1
        format=yuv420p12le,chromahold=yellow:0.2
        colorkey=red
        colorkey=red:0.3:0.2
        format=bgra,colorkey=0x3366cc:0.4:0.4
        format=rgba64le,colorkey=red:0.3:0.2
        colorhold=red:0.3
        colorhold=red:0.3:0.2
        format=argb,colorhold=blue:0.4:0.1
        format=bgra64le,colorhold=red:0.3:0.2
        hsvkey=20:0.6:0.7:similarity=0.2
        hsvkey=-120:-0.6:0.7:similarity=0.2:blend=0.3
        odd hsvkey=200:0.3:-0.7:similarity=0.4:blend=0.1
        format=yuva420p10le,hsvkey=20:0.6:0.7:similarity=0.2:blend=0.2
        hsvhold=20:0.6:0.7:similarity=0.2
        odd hsvhold=-120:0.6:0.7:similarity=0.2:blend=0.3
        format=yuv422p12le,hsvhold=60:0.6:0.7:similarity=0.2:blend=0.3
        lumakey=0.2
        lumakey=0.5:0.1:0.2
        format=yuva444p12le,lumakey=0.5:0.1:0.2
        despill
        despill=blue:0.3:0.2:0.4:-0.8:0.2:0.1:alpha=1
        format=abgr,despill=type=green:mix=0.8:expand=0.4:alpha=1
        backgroundkey
        backgroundkey=0.02:0.05:0.8
        odd backgroundkey=threshold=0.2:similarity=0.02
        format=yuva420p10le,backgroundkey=0.02:0.05:0.8
        chromakey=red:0.2:enable=lt(t\,0.5)
        """);

    private static readonly string[] s_transitions = "fade wipeleft wiperight wipeup wipedown slideleft slideright slideup slidedown circlecrop rectcrop distance fadeblack fadewhite radial smoothleft smoothright smoothup smoothdown circleopen circleclose vertopen vertclose horzopen horzclose dissolve pixelize diagtl diagtr diagbl diagbr hlslice hrslice vuslice vdslice hblur fadegrays wipetl wipetr wipebl wipebr squeezeh squeezev zoomin fadefast fadeslow hlwind hrwind vuwind vdwind coverleft coverright coverup coverdown revealleft revealright revealup revealdown".Split(' ');

    [Fact]
    public void Transitions() => Run(string.Join('\n', s_transitions.SelectMany(static m => (string[])[$"format=yuv444p,split[a][b];[b]hflip,negate[c];[a][c]xfade={m}:0.5:0.2",
        $"odd format=gbrp10le,split[a][b];[b]hflip,negate[c];[a][c]xfade={m}:0.5:0.2"])));

    [Fact]
    public void XFade() => Run("""
        format=yuva444p,split[a][b];[b]hflip,negate[c];[a][c]xfade=fadegrays:0.4:0.1
        format=yuv444p,split[a][b];[b]hflip,negate[c];[a][c]xfade=custom:0.4:0.2:expr='if(gt(X\,W*P)\,A\,B)'
        format=yuv444p12le,split[a][b];[b]hflip,negate[c];[a][c]xfade=custom:0.4:0.2:expr='a0(X\,Y)*P+b1(X+4\,Y-2)*(1-P)+PLANE*0'
        format=yuv444p,split[a][b];[b]trim=0.2:0.6[c];[a][c]xfade=fade:0.4:0.2
        format=yuv444p,split[a][b];[a]trim=0:0.4[d];[b]hflip[c];[d][c]xfade=fade:0.4:0.2
        format=yuv444p,split[a][b];[a]trim=0:0.4[d];[b]hflip[c];[d][c]xfade=fade:0.2:5
        format=yuv444p,split[a][b];[b]trim=0:0.1[c];[a][c]xfade=fade:0.4:0.2
        format=yuv444p,split[a][b];[b]hflip[c];[a][c]xfade=duration=0
        ! format=yuv444p,split[a][b];[b]hflip[c];[a][c]xfade=custom
        ! format=yuv444p,split[a][b];[b]fps=5[c];[a][c]xfade
        ! format=yuv444p,split[a][b];[b]scale=80:60[c];[a][c]xfade
        """);

    [Fact]
    public void RgbColour() => Run("""
        colorcontrast=rc=0.4:gm=-0.3:by=0.6:rcw=0.3:gmw=0.8:byw=1
        colorcontrast=rc=0.4:gm=-0.3:by=0.6:rcw=0.3:gmw=0.8:byw=1:pl=0.5
        colorcontrast
        format=gbrp,colorcontrast=rc=0.4:rcw=1:pl=1
        odd format=bgra,colorcontrast=rc=-0.4:by=1:rcw=1:byw=0.4:pl=1
        format=0rgb,colorcontrast=rc=-0.4:by=1:rcw=1:byw=0.4
        odd format=gbrp10le,colorcontrast=rc=-0.4:by=1:rcw=1:byw=0.4:pl=0.2
        format=rgb48le,colorcontrast=rc=-0.4:by=1:rcw=1:byw=0.4
        format=bgra64le,colorcontrast=rc=-0.4:by=1:rcw=1:byw=0.4
        colortemperature=3000
        colortemperature=12000:0.7:0.4
        format=gbrp,colortemperature=1500:pl=1
        odd format=gbrap12le,colortemperature=8000:0.9
        format=rgb48le,colortemperature=2500
        flt colortemperature=2500:pl=0.4
        flt exposure=1.3:0.1
        flt exposure=-0.7
        vibrance=0.8
        vibrance=-0.7:1.2:0.4:0.8
        odd vibrance=1.5:alternate=1
        format=gbrp12le,vibrance=0.9
        format=rgba64le,vibrance=0.9:rlum=0.5
        format=bgr0,vibrance=-1.9:alternate=1
        colorlevels=rimin=0.1:gimin=0.05:bimax=0.8:romin=0.1:gomax=0.7
        odd format=rgba,colorlevels=rimin=0.1:gimin=0.05:bimax=0.8:romin=0.1:gomax=0.7:aomax=0.6
        format=rgb24,colorlevels=rimin=-1:rimax=-1:gimin=-0.5:bimax=-0.1
        format=bgra64le,colorlevels=rimin=-1:rimax=-1:gimin=-0.5:bimax=-0.1
        format=gbrp,colorlevels=rimin=0.1:gimax=0.5:preserve=lum
        format=rgb24,colorlevels=rimin=0.1:gimax=0.5:preserve=max
        format=rgb24,colorlevels=rimin=0.1:gimax=0.5:preserve=avg
        format=gbrp10le,colorlevels=rimin=0.1:gimax=0.5:preserve=sum
        format=rgb48le,colorlevels=rimin=0.1:gimax=0.5:preserve=nrm
        format=gbrp,colorlevels=rimin=0.1:gimax=0.5:bomin=0.4:preserve=pwr
        format=gbrp12le,colorlevels=rimin=0.1:gimax=0.5
        format=rgb24,colorlevels=rimin=0.5:rimax=0.5
        flt colorlevels=rimin=0.1:gimax=0.5:bomin=0.4
        flt colorlevels=rimin=0.1:gimax=0.5:bomin=0.4:preserve=lum
        flt grayworld
        colorchannelmixer=.393:.769:.189:0:.349:.686:.168:0:.272:.534:.131
        odd format=rgba,colorchannelmixer=.393:.769:.189:0.1:.349:.686:.168:-0.2:.272:.534:.131:0.3:0.5:0:0:0.4
        format=bgr0,colorchannelmixer=rr=0.3:gr=1.2:bb=-1:br=1.5
        format=gbrp,colorchannelmixer=rr=0.3:gr=1.2:bb=-1:br=1.5:pc=lum:pa=0.7
        format=rgb24,colorchannelmixer=rr=0.3:gr=1.2:bb=-1:br=1.5:pc=max:pa=1
        format=rgb48le,colorchannelmixer=rr=0.3:gr=1.2:bb=-1:br=1.5:pc=avg:pa=1
        format=gbrp10le,colorchannelmixer=rr=0.3:gr=1.2:bb=0.4:br=0.3:pc=sum:pa=1
        format=gbrap16le,colorchannelmixer=rr=0.3:gr=1.2:bb=0.4:br=0.3:pc=nrm:pa=1
        format=rgba64le,colorchannelmixer=rr=0.3:gr=1.2:bb=0.4:br=0.3:pc=pwr:pa=1
        flt colorchannelmixer=rr=0.3:gr=1.2:bb=0.4:br=0.3
        flt colorchannelmixer=rr=0.3:gr=1.2:bb=0.4:br=0.3:pc=pwr:pa=0.8
        huesaturation=60
        huesaturation=60:0.5:-0.1
        odd huesaturation=-60:-0.5:0.3:colors=r+c
        huesaturation=-60:-0.5:0.3:colors=y+b+m:strength=20
        huesaturation=100:strength=100
        format=rgb48le,huesaturation=60:0.5:-0.1
        format=bgra64le,huesaturation=60:0.5:-0.1:strength=100:lightness=1
        format=0bgr,huesaturation=60:0.5:-0.1:rw=0.2:gw=0.7:bw=0.1:lightness=1
        selectivecolor=greens=.5	0	-.33	0:blues=0	.27
        selectivecolor=greens=.5	0	-.33	0:blues=0	.27:correction_method=relative
        odd selectivecolor=reds=.5	0.4	-.33	0.1:yellows=0	.27:cyans=-1	1	0	0.2:magentas=0.1	0.2	0.3	0.4:whites=0.1:neutrals=0	-0.2	0.5:blacks=0	0	0	-0.6
        format=rgba64le,selectivecolor=reds=.5	0.4	-.33	0.1:yellows=0	.27:cyans=-1	1	0	0.2:magentas=0.1	0.2	0.3	0.4:whites=0.1:neutrals=0	-0.2	0.5:blacks=0	0	0	-0.6
        ! selectivecolor=reds=2
        flt split=3[a][b][c];[b]crop=16:8:0:0[d];[c]crop=16:8:40:20[e];[a][d][e]colormap=8x8
        flt split=3[a][b][c];[b]crop=16:16:0:0[d];[c]crop=16:16:40:20[e];[a][d][e]colormap=8x8
        flt split=3[a][b][c];[b]crop=24:8:20:5[d];[c]crop=24:8:40:20[e];[a][d][e]colormap=8x8
        flt split=3[a][b][c];[b]crop=8:8:20:5[d];[c]crop=8:8:40:20[e];[a][d][e]colormap=8x8
        flt split=3[a][b][c];[b]crop=64:32:0:0[d];[c]crop=64:32:10:10[e];[a][d][e]colormap=8x8:type=relative:kernel=weuclidean
        flt split=3[a][b][c];[b]crop=64:32:0:0[d];[c]crop=64:32:10:10[e];[a][d][e]colormap=8x8:nb_patches=9
        """);

    [Fact]
    public void YuvColour() => Run("""
        colorcorrect=0.1:-0.2:0.3:0.05:1.4
        colorcorrect=analyze=average
        colorcorrect=analyze=minmax:saturation=2
        odd colorcorrect=analyze=median
        format=yuv422p10le,colorcorrect=analyze=average
        format=yuv444p12le,colorcorrect=0.1:-0.2:0.3:0.05:-1.4
        colorize
        colorize=200:0.7:0.3:0.5
        odd colorize=30:0:0.8:0
        format=yuv422p10le,colorize=200:0.7:0.3:0.5
        monochrome
        monochrome=0.2:-0.3:0.4:0.5
        odd monochrome=-0.7:0.3:3:1
        format=yuv420p12le,monochrome=0.2:-0.3:0.4:0.5
        colormatrix=bt601:bt709
        colormatrix=bt709:smpte240m
        odd colormatrix=fcc:bt2020
        format=yuv422p,colormatrix=bt2020:fcc
        format=uyvy422,colormatrix=bt2020:bt601
        setparams=colorspace=bt709,colormatrix=dst=bt601
        P setparams=colorspace=smpte170m,colormatrix=dst=bt709
        ! colormatrix=bt601:bt601
        ! colormatrix=src=bt601
        chromanr
        chromanr=100:7:3
        chromanr=50:4:4:2:3
        chromanr=50:4:4:1:3
        chromanr=60:threy=20:threu=30:threv=10
        chromanr=60:distance=euclidean
        chromanr=60:threy=20:threu=30:threv=10:distance=euclidean
        odd chromanr=80:12:9
        format=yuv422p10le,chromanr=100:4:3
        format=yuv444p12le,chromanr=100:4:3:distance=1
        chromashift=3:-4:-7:11
        chromashift=3:-4:-7:11:edge=wrap
        chromashift=-200:200:100:-100
        odd chromashift=3:-4:-7:11:wrap
        format=yuv422p10le,chromashift=3:-4:-7:11
        rgbashift=3:-4:-7:11:9:-1
        rgbashift=3:-4:-7:11:9:-1:edge=wrap
        odd format=gbrap,rgbashift=3:-4:-7:11:9:-1:5:5
        odd format=gbrap16le,rgbashift=3:-4:-7:11:9:-1:5:5:wrap
        """);

    [Fact]
    public void ColorSpaces() => Run("""
        setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709,colorspace=bt601-6-625
        setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709,colorspace=smpte240m
        setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709,colorspace=bt2020:format=yuv420p10
        setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709,colorspace=bt2020:format=yuv444p12
        setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709,colorspace=bt2020:format=yuv422p
        setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709,colorspace=bt470m:wpadapt=vonkries
        setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709,colorspace=bt470m:wpadapt=identity:clipgamut=rgb
        setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709,colorspace=bt601-6-525:fast=1
        setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709,colorspace=bt601-6-525:fast=1:format=yuv422p10
        setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709,colorspace=bt709
        setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709,colorspace=bt709:format=yuv444p
        setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709,colorspace=bt709:range=pc
        setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709,colorspace=bt470bg:dither=fsb
        setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709,colorspace=bt470bg:dither=fsb:format=yuv444p
        setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709,colorspace=bt470bg:dither=fsb:format=yuv422p10
        format=yuv422p10le,colorspace=iall=bt2020:all=bt709
        format=yuv422p10le,colorspace=iall=bt2020:all=bt709:fast=1
        format=yuv422p12le,colorspace=iall=bt2020:all=bt709:fast=1:format=yuv422p
        format=yuv444p10le,colorspace=iall=bt2020:all=bt709:trc=srgb:dither=fsb:format=yuv420p
        format=yuv444p12le,colorspace=iall=bt2020:space=ycgco:primaries=smpte432:trc=linear
        format=yuv422p,colorspace=iall=bt470bg:space=gbr:primaries=smpte428:trc=gamma28:irange=pc:range=tv
        format=yuv420p12le,colorspace=ispace=fcc:iprimaries=film:itrc=xvycc:space=bt2020nc:primaries=smpte431:trc=bt2020-12
        P setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709,colorspace=bt2020:format=yuv420p12
        ! odd colorspace=iall=bt2020:all=bt709
        ! colorspace=bt709
        ! colorspace=iall=bt709
        """);

    [Fact]
    public void LookupTables() => Run("""
        split[a][b];[b]hflip[c];[a][c]lut2=c0=(x+y)/2:c1=max(x\,y):c2=abs(x-y)
        split[a][b];[b]hflip[c];[a][c]lut2=c0=x-y:c1=x*y:d=10
        split[a][b];[b]hflip,trim=end_frame=4[c];[a][c]lut2=c0=if(gt(x\,y)\,x\,y):eof_action=pass
        split[a][b];[b]hflip,format=yuv420p10le[c];[a]format=yuv420p10le[d];[d][c]lut2=c0=x-y/2+w:c1=bdx*y
        split[a][b];[b]hflip,format=yuv420p10le[c];[a][c]lut2=c0=x+y:d=12
        split[a][b];[b]hflip,format=yuv420p10le[c];[c][a]lut2=c0=(x+y)/4:d=8
        split[a][b];[b]hflip,format=yuv420p10le[c];[c][a]lut2=c0=(x+y)*4:c1=5:d=16
        odd split[a][b];[b]format=gbrp[c];[a]format=gbrp[d];[c][d]lut2=c0=x:c1=255-y
        split[a][b];[b]vflip[c];[a][c]lut2=c0=x+y:enable='lt(n,4)'
        split[a][b];[b]format=yuv444p[c];[a][c]lut2
        ! split[a][b];[b]crop=40:40[c];[a][c]lut2
        ! split[a][b];[a][b]lut2=d=11
        ! split[a][b];[a][b]lut2=c0=0/0
        tlut2=c0=(x+y)/2:c1=y:c2=x-y+128
        tlut2=c0=if(gt(abs(x-y)\,5)\,x\,0):enable='gt(n,3)'
        format=gbrp10le,tlut2=c0=x-y
        pseudocolor=c0=val*2:c1=255-val:c2=if(gt(val\,ymax)\,ymax\,vmin)
        pseudocolor=c0=val*2:c1=255-val:c2=-1:opacity=0.4
        pseudocolor=c0=val:c1=val:c2=val:index=1
        format=yuv422p10le,pseudocolor=c0=val:c1=val/2:c2=val+w:index=2
        format=yuva420p,pseudocolor=c0=val/2:c3=255-val:index=0
        pseudocolor=preset=magma
        pseudocolor=preset=inferno:opacity=0.7
        odd pseudocolor=preset=plasma
        format=gbrp,pseudocolor=preset=viridis
        format=yuv444p16le,pseudocolor=preset=turbo
        format=gray,pseudocolor=preset=cividis
        pseudocolor=preset=range1
        pseudocolor=preset=range2
        format=gbrp10le,pseudocolor=preset=range2
        pseudocolor=preset=shadows:opacity=0.3
        pseudocolor=preset=highlights
        pseudocolor=preset=solar
        pseudocolor=preset=nominal
        pseudocolor=preset=preferred
        pseudocolor=preset=total
        format=yuv420p12le,pseudocolor=preset=total
        pseudocolor=preset=spectral
        pseudocolor=preset=cool
        format=gbrp,pseudocolor=preset=cool
        pseudocolor=preset=heat
        pseudocolor=preset=fiery
        format=gbrp12le,pseudocolor=preset=fiery
        pseudocolor=preset=blues
        pseudocolor=preset=green
        pseudocolor=preset=helix
        ! format=gray,pseudocolor=index=2
        ! pseudocolor=c0=0/0
        flt tonemap
        flt tonemap=linear:param=2:peak=3
        flt tonemap=gamma
        flt tonemap=gamma:param=2.2:peak=2
        flt tonemap=clip:param=1.4:desat=0
        flt tonemap=reinhard:param=0.4:peak=4
        flt tonemap=reinhard
        flt setparams=colorspace=bt709:color_trc=smpte2084,tonemap=hable
        flt setparams=colorspace=bt2020nc,tonemap=hable:desat=0.3:peak=5
        flt setparams=colorspace=bt2020nc,tonemap=mobius:desat=0.5:peak=1.5
        flt tonemap=mobius:param=0.1:peak=10
        colordetect
        format=yuva420p,colordetect
        """);

    [Fact]
    public void Histograms() => Run("""
        histogram
        odd histogram
        format=gray,histogram
        format=gbrp,histogram
        format=yuva444p,histogram=components=15
        format=yuv420p10le,histogram
        format=gbrp12le,histogram=level_height=60:scale_height=5
        histogram=display_mode=overlay
        histogram=display_mode=parade:components=5
        histogram=levels_mode=logarithmic
        histogram=level_height=100:scale_height=0:fgopacity=0.3:bgopacity=0.9
        format=gbrp,histogram=d=1:levels_mode=1
        histogram=colors_mode=blackonwhite
        histogram=colors_mode=whiteongray
        histogram=colors_mode=blackongray
        format=yuva420p,histogram=components=15:colors_mode=coloronblack
        format=yuva420p,histogram=components=15:colors_mode=coloronwhite
        format=yuva420p,histogram=components=15:colors_mode=colorongray
        format=yuva420p,histogram=components=15:colors_mode=blackoncolor
        format=yuva420p,histogram=components=15:colors_mode=whiteoncolor
        format=yuva420p,histogram=components=15:colors_mode=grayoncolor
        format=gbrp,histogram=colors_mode=coloronblack
        format=gbrp,histogram=colors_mode=whiteoncolor
        thistogram
        thistogram=width=5:slide=frame
        thistogram=width=5:slide=replace:envelope=1
        thistogram=width=5:slide=scroll
        thistogram=width=5:slide=rscroll
        thistogram=width=5:slide=picture
        thistogram=width=40:display_mode=parade:levels_mode=logarithmic:envelope=1:ecolor=red@0.4
        format=gbrp10le,thistogram=width=40:components=6:envelope=1
        format=gray,thistogram=width=40:display_mode=overlay:bgopacity=0.2
        """);

    [Fact]
    public void Palettes() => Run("""
        palettegen
        odd palettegen
        palettegen=max_colors=20:reserve_transparent=0
        palettegen=max_colors=2:reserve_transparent=0
        palettegen=stats_mode=diff:transparency_color=red
        palettegen=stats_mode=single:max_colors=32
        P trim=end_frame=2,format=bgra,palettegen=stats_mode=single
        ! palettegen=max_colors=2
        split[a][b];[b]palettegen[c];[a][c]paletteuse
        odd split[a][b];[b]palettegen[c];[a][c]paletteuse
        split[a][b];[b]palettegen=max_colors=16[c];[a][c]paletteuse=dither=none
        split[a][b];[b]palettegen=max_colors=16[c];[a][c]paletteuse=dither=bayer
        split[a][b];[b]palettegen=max_colors=16[c];[a][c]paletteuse=dither=bayer:bayer_scale=5
        split[a][b];[b]palettegen=max_colors=16[c];[a][c]paletteuse=dither=bayer:bayer_scale=0:diff_mode=rectangle
        split[a][b];[b]palettegen=max_colors=16[c];[a][c]paletteuse=dither=heckbert
        split[a][b];[b]palettegen=max_colors=16[c];[a][c]paletteuse=dither=floyd_steinberg
        split[a][b];[b]palettegen=max_colors=16[c];[a][c]paletteuse=dither=sierra2
        split[a][b];[b]palettegen=max_colors=16[c];[a][c]paletteuse=dither=sierra2_4a
        split[a][b];[b]palettegen=max_colors=16[c];[a][c]paletteuse=dither=sierra3:diff_mode=rectangle
        split[a][b];[b]palettegen=max_colors=16[c];[a][c]paletteuse=dither=burkes
        split[a][b];[b]palettegen=max_colors=16[c];[a][c]paletteuse=dither=atkinson:diff_mode=rectangle
        split[a][b];[b]format=gray[c];[a][c]alphamerge,split[a][b];[b]palettegen=max_colors=16[c];[a][c]paletteuse=alpha_threshold=60
        format=yuva420p,fade=out:0:12:alpha=1,split[a][b];[b]palettegen[c];[a][c]paletteuse=alpha_threshold=200
        format=yuva420p,fade=out:0:12:alpha=1,split[a][b];[b]palettegen=reserve_transparent=0[c];[a][c]paletteuse
        split[a][b];[b]palettegen=stats_mode=single[c];[a][c]paletteuse=new=1
        split[a][b];[b]scale=16:16[c];[a][c]paletteuse
        ! split[a][b];[a][b]paletteuse
        format=pal8,showpalette
        format=pal8,showpalette=3
        elbg=seed=5
        elbg=l=7:n=3:seed=10
        elbg=l=30:n=10:seed=1
        odd elbg=l=200:n=2:seed=3:pal8=1
        odd elbg=l=20:n=4:seed=3:pal8=1
        format=rgb24,elbg=l=1:seed=5
        format=argb,elbg=l=16:seed=5:use_alpha=1
        format=yuva420p,fade=out:0:12:alpha=1,format=abgr,elbg=l=16:seed=5:use_alpha=1
        elbg=l=2000:n=2:seed=9
        ! elbg=l=300:pal8=1
        split[a][b];[b]scale=64:64[c];[a][c]haldclut
        split[a][b];[b]scale=64:64,format=gbrp[c];[a]format=gbrp[d];[d][c]haldclut=interp=trilinear
        odd split[a][b];[b]scale=64:64,format=gbrp10le[c];[a]format=gbrp10le[d];[d][c]haldclut=interp=nearest
        split[a][b];[b]scale=64:64,format=rgb48le[c];[a]format=rgb48le[d];[d][c]haldclut=interp=pyramid
        split[a][b];[b]scale=27:33,trim=end_frame=2[c];[a][c]haldclut=interp=prism:repeatlast=0
        split[a][b];[b]scale=27:27[c];[a][c]haldclut=clut=first
        split[a][b];[b]scale=64:64,format=gbrp16le[c];[a]format=gbrp16le[d];[d][c]haldclut
        ! split[a][b];[b]scale=60:60[c];[a][c]haldclut
        lut1d
        lut1d=interp=nearest
        odd lut1d=interp=cosine
        format=gbrp10le,lut1d=interp=cubic
        format=rgba64le,lut1d=interp=spline
        flt lut1d
        flt lut1d=interp=cosine
        flt lut1d=interp=cubic
        flt lut1d=interp=spline
        flt lut1d=interp=nearest
        ! lut1d=file=/nonexistent.cube
        """);

    [Fact]
    public void Waveform() => Run("""
        waveform=filter=lowpass
        odd format=yuv420p,waveform=f=lowpass:m=row:c=7:g=green
        format=yuv422p10le,waveform=f=lowpass:c=7:d=overlay:e=instant
        odd waveform=f=lowpass:c=7:d=parade:e=peak+instant:r=0:g=orange:s=millivolts
        format=gbrp,waveform=f=lowpass:c=7:m=row:r=0:g=invert:s=ire:fl=dots+numbers:e=peak:input=all
        format=yuva444p,waveform=f=lowpass:c=15:g=invert:s=ire:fl=numbers:i=0.3
        waveform=filter=flat
        odd format=yuv420p,waveform=f=flat:m=row:c=7:g=green
        format=yuv422p10le,waveform=f=flat:c=7:d=overlay:e=instant
        odd waveform=f=flat:c=7:d=parade:e=peak+instant:r=0:g=orange:s=millivolts
        format=gbrp,waveform=f=flat:c=7:m=row:r=0:g=invert:s=ire:fl=dots+numbers:e=peak:input=all
        format=yuva444p,waveform=f=flat:c=15:g=invert:s=ire:fl=numbers:i=0.3
        waveform=filter=aflat
        odd format=yuv420p,waveform=f=aflat:m=row:c=7:g=green
        format=yuv422p10le,waveform=f=aflat:c=7:d=overlay:e=instant
        odd waveform=f=aflat:c=7:d=parade:e=peak+instant:r=0:g=orange:s=millivolts
        format=gbrp,waveform=f=aflat:c=7:m=row:r=0:g=invert:s=ire:fl=dots+numbers:e=peak:input=all
        format=yuva444p,waveform=f=aflat:c=15:g=invert:s=ire:fl=numbers:i=0.3
        waveform=filter=chroma
        odd format=yuv420p,waveform=f=chroma:m=row:c=7:g=green
        format=yuv422p10le,waveform=f=chroma:c=7:d=overlay:e=instant
        odd waveform=f=chroma:c=7:d=parade:e=peak+instant:r=0:g=orange:s=millivolts
        format=gbrp,waveform=f=chroma:c=7:m=row:r=0:g=invert:s=ire:fl=dots+numbers:e=peak:input=all
        format=yuva444p,waveform=f=chroma:c=15:g=invert:s=ire:fl=numbers:i=0.3
        waveform=filter=color
        odd waveform=f=color:m=row:c=7:g=green
        format=yuv422p10le,waveform=f=color:c=7:d=overlay:e=instant
        odd waveform=f=color:c=7:d=parade:e=peak+instant:r=0:g=orange:s=millivolts
        format=gbrp,waveform=f=color:c=7:m=row:r=0:g=invert:s=ire:fl=dots+numbers:e=peak:input=all
        format=yuva444p,waveform=f=color:c=15:g=invert:s=ire:fl=numbers:i=0.3
        waveform=filter=acolor
        odd waveform=f=acolor:m=row:c=7:g=green
        format=yuv422p10le,waveform=f=acolor:c=7:d=overlay:e=instant
        odd waveform=f=acolor:c=7:d=parade:e=peak+instant:r=0:g=orange:s=millivolts
        format=gbrp,waveform=f=acolor:c=7:m=row:r=0:g=invert:s=ire:fl=dots+numbers:e=peak:input=all
        format=yuva444p,waveform=f=acolor:c=15:g=invert:s=ire:fl=numbers:i=0.3
        waveform=filter=xflat
        odd format=yuv420p,waveform=f=xflat:m=row:c=7:g=green
        format=yuv422p10le,waveform=f=xflat:c=7:d=overlay:e=instant
        odd waveform=f=xflat:c=7:d=parade:e=peak+instant:r=0:g=orange:s=millivolts
        format=gbrp,waveform=f=xflat:c=7:m=row:r=0:g=invert:s=ire:fl=dots+numbers:e=peak:input=all
        format=yuva444p,waveform=f=xflat:c=15:g=invert:s=ire:fl=numbers:i=0.3
        waveform=filter=yflat
        odd format=yuv420p,waveform=f=yflat:m=row:c=7:g=green
        format=yuv422p10le,waveform=f=yflat:c=7:d=overlay:e=instant
        odd waveform=f=yflat:c=7:d=parade:e=peak+instant:r=0:g=orange:s=millivolts
        format=gbrp,waveform=f=yflat:c=7:m=row:r=0:g=invert:s=ire:fl=dots+numbers:e=peak:input=all
        format=yuva444p,waveform=f=yflat:c=15:g=invert:s=ire:fl=numbers:i=0.3
        waveform=t0=0.4:t1=-0.3:d=stack:c=7
        odd waveform=t0=0.4:t1=-0.3:d=stack:c=7:m=row
        format=yuv420p,waveform=d=parade:c=7
        odd format=yuv410p,waveform=c=7
        odd format=yuv440p,waveform=c=7:m=row:d=parade
        format=gray,waveform
        format=gray10le,waveform=g=green:s=ire
        format=yuv420p12le,waveform=c=2:g=orange:o=0.3:b=0.2:fitmode=size
        format=gbrp10le,waveform=f=color:c=7:d=parade:fm=size:m=row:input=all
        format=yuv420p9le,waveform=f=aflat:s=ire:g=green:c=7
        ! format=gray,waveform=c=2
        """);

    [Fact]
    public void Scopes() => Run("""
        vectorscope
        odd vectorscope=mode=color
        odd vectorscope=mode=color2:g=green
        vectorscope=mode=color3:g=color:f=white+black+name
        vectorscope=mode=color4:g=invert:f=7:o=0.4
        vectorscope=mode=color5:e=instant
        odd vectorscope=e=peak:x=0:y=1:t0=0.2:t1=-0.3
        odd vectorscope=e=peak+instant:x=2:y=0:m=color3:i=0.1
        format=gbrp,vectorscope=m=color2:x=0:y=1
        format=gbrp,vectorscope=t0=0.2:t1=-0.6:l=0.2:h=0.7
        format=gbrp10le,vectorscope=m=color5
        format=yuv444p10le,vectorscope=m=color4:x=1:y=2:g=color:f=7
        format=yuv422p10le,vectorscope=m=color3:g=invert:f=7:c=601:e=3
        format=yuv422p12le,vectorscope=g=green:f=7:c=709
        format=yuva444p,vectorscope=b=0.6:g=invert:f=3
        ! vectorscope=l=0.5:h=0.4
        ciescope
        ciescope=system=ntsc:cie=ucs:gamuts=ntsc+rec709+dcip3:s=300:i=0.01
        ciescope=system=rec2020:cie=luv:gamuts=0xfff:s=257:i=0.1:showwhite=1
        ciescope=corrgamma=0:contrast=0.2:gamuts=cie1931:system=cie1931
        ciescope=fill=0:showwhite=1:cie=ucs
        format=rgb48le,ciescope=i=0.01
        format=rgba,ciescope=i=0.01:system=widergb
        format=rgba64le,ciescope=i=0.01:system=240m
        datascope=s=400x300
        datascope=s=401x301:mode=color:axis=1:x=20:y=100
        datascope=s=400x300:mode=color2:format=dec:components=5
        format=yuv420p10le,datascope=s=400x300:mode=color2:axis=1:x=155:y=110
        format=rgb24,datascope=s=400x300:mode=color2
        format=rgb48le,datascope=s=400x300:mode=color:format=dec
        format=gbrp,datascope=s=300x200:mode=color2:opacity=0.2
        format=gray,datascope=s=300x200:mode=1:components=1
        scale=640:480,pixscope
        scale=700:500,format=gbrp,pixscope=x=0.9:y=0.9:w=20:h=31:o=0.8
        scale=700:500,format=yuv444p10le,pixscope=x=0.1:y=0.1:wx=0.4:wy=1
        scale=700:500,format=rgb24,pixscope=wx=-0.3
        ! pixscope
        oscilloscope
        scale=640:480,oscilloscope=x=0.2:y=0.6:s=1:t=0.8
        scale=640:480,format=gbrp,oscilloscope=tw=1:c=5:sc=0
        scale=640:480,format=rgb24,oscilloscope=tw=1:c=7:g=0:t=0
        scale=640:480,format=yuv422p10le,oscilloscope=tw=1:c=3:st=1:t=1
        odd oscilloscope=st=0:th=1:ty=0:tx=0:o=0.2:c=15
        """);

    [Fact]
    public void Masked() => Run("""
        split=3[a][b][c];[b]negate[d];[c]hflip[e];[a][d][e]maskedclamp
        split=3[a][b][c];[b]vflip[d];[c]hflip[e];[a][d][e]maskedclamp=undershoot=10:overshoot=20:planes=5
        format=yuv422p10le,split=3[a][b][c];[b]vflip[d];[c]hflip[e];[a][d][e]maskedclamp=undershoot=100:overshoot=20:enable=gt(n\,3)
        odd split=3[a][b][c];[b]vflip[d];[c]hflip[e];[a][d][e]maskedmin
        split=3[a][b][c];[b]vflip[d];[c]hflip[e];[a][d][e]maskedmax=planes=3
        format=gbrp12le,split=3[a][b][c];[b]vflip[d];[c]hflip[e];[a][d][e]maskedmin
        format=gray16le,split=3[a][b][c];[b]vflip[d];[c]hflip[e];[a][d][e]maskedmax
        flt split=3[a][b][c];[b]vflip[d];[c]hflip[e];[a][d][e]maskedmax
        flt split=3[a][b][c];[b]vflip[d];[c]hflip[e];[a][d][e]maskedmin=planes=6
        odd split[a][b];[b]hflip[c];[a][c]maskedthreshold=threshold=40
        split[a][b];[b]hflip[c];[a][c]maskedthreshold=threshold=40:mode=diff:planes=1
        format=yuv420p10le,split[a][b];[b]hflip[c];[a][c]maskedthreshold=threshold=40:mode=diff
        format=yuv420p10le,split[a][b];[b]hflip[c];[a][c]maskedthreshold=threshold=400
        split[a][b];[b]hflip[c];[a][c]maskedthreshold=threshold=4000
        split[a][b];[b]hflip[c];[a][c]maskedthreshold=threshold=4000:mode=diff
        odd split=3[a][b][c];[b]vflip[d];[c]hflip[e];[a][d][e]maskedmerge
        split=3[a][b][c];[b]vflip[d];[c]hflip[e];[a][d][e]maskedmerge=planes=2
        format=yuv444p10le,split=3[a][b][c];[b]vflip[d];[c]hflip[e];[a][d][e]maskedmerge
        format=yuv420p16le,split=3[a][b][c];[b]vflip,negate[d];[c]hflip[e];[a][d][e]maskedmerge
        flt split=3[a][b][c];[b]vflip[d];[c]hflip[e];[a][d][e]maskedmerge
        odd split=4[a][b][c][d];[b]vflip[e];[c]negate[f];[d]hflip[g];[a][e][f][g]threshold
        format=yuv420p12le,split=4[a][b][c][d];[b]vflip[e];[c]negate[f];[d]hflip[g];[a][e][f][g]threshold=planes=5
        flt split[a][b];[b]hflip[c];[a][c]multiply=scale=0.7:offset=0.2
        flt split[a][b];[b]hflip[c];[a][c]multiply=scale=2:planes=3
        split[a][b];[b]gblur=2[c];[c][a]limitdiff
        odd split[a][b];[b]gblur=2[c];[c][a]limitdiff=threshold=0.05:elasticity=8:planes=6
        format=yuv422p10le,split[a][b];[b]gblur=2[c];[c][a]limitdiff=threshold=0.05:elasticity=3
        split=3[a][b][d];[b]gblur=2[c];[d]hflip[e];[c][a][e]limitdiff=threshold=0.05:elasticity=8:reference=1
        split[a][b];[b]hflip,eq=brightness=0.2,scale=80:60[c];[a][c]midequalizer
        format=yuv420p10le,split[a][b];[b]negate[c];[a][c]midequalizer=planes=3
        limiter
        odd limiter=min=30:max=100:planes=6
        format=yuv420p10le,limiter
        format=yuv420p10le,setrange=tv,limiter
        setrange=tv,limiter
        format=gbrp,limiter=min=40
        format=yuv444p16le,limiter=max=40000:enable=lt(n\,4)
        ! limiter=min=100:max=30
        lagfun
        odd lagfun=decay=0.5:planes=6
        format=yuv422p10le,lagfun=enable=gt(n\,4)
        flt lagfun=0.3
        maskfun
        odd maskfun=low=50:high=100:planes=5
        maskfun=sum=20:fill=77
        format=yuv420p10le,maskfun=low=50:high=600:fill=400:sum=300
        format=yuv420p10le,maskfun=low=300:high=200
        tmidequalizer
        odd tmidequalizer=radius=2:sigma=0.3:planes=5
        format=yuv420p10le,tmidequalizer=radius=30
        tmidequalizer=radius=2:enable=gt(n\,4)
        """);

    [Fact]
    public void FrameOrder() => Run("""
        shuffleframes=2|1|0
        shuffleframes=0|-1|1|1
        ! shuffleframes=3|1|0
        ! shuffleframes=a
        random=frames=4:seed=7
        random=frames=30:seed=5
        format=yuv422p10le,random=frames=2:seed=1
        split[a][b];[b]negate[c];[a][c]freezeframes=first=2:last=4:replace=3
        split[a][b];[b]negate[c];[a][c]freezeframes=first=0:last=2:replace=1
        split[a][b];[b]negate[c];[a][c]freezeframes=first=20:last=30:replace=1
        untile=2x2
        format=yuva444p,untile=4x3
        format=rgb24,untile=5x1
        format=pal8,untile=2x2
        ! untile=7x7
        dejudder
        setpts=N*2+mod(N\,3),dejudder=cycle=5
        setpts=N*2+mod(N\,3),vfrdet
        ccrepack
        deflicker
        P deflicker=mode=median:size=3
        P eq=brightness=sin(n):eval=frame,deflicker=mode=gm:size=4
        odd eq=brightness=sin(n):eval=frame,deflicker=mode=hm:size=7
        eq=brightness=sin(n):eval=frame,format=yuv420p10le,deflicker=mode=qm:size=5
        eq=brightness=sin(n):eval=frame,deflicker=mode=cm:size=2
        eq=brightness=sin(n):eval=frame,deflicker=mode=pm:size=10
        format=yuv420p10le,deflicker=mode=am:size=20
        P eq=brightness=sin(n):eval=frame,deflicker=bypass=1
        P eq=brightness=sin(n*2):eval=frame,format=rgb24,photosensitivity
        eq=brightness=sin(n*2):eval=frame,format=bgr24,photosensitivity=frames=4:t=0.2:skip=3
        eq=brightness=sin(n*2):eval=frame,format=rgb24,photosensitivity=frames=3:t=0.5:blend=0.5
        P eq=brightness=sin(n*2):eval=frame,format=rgb24,photosensitivity=bypass=1
        """);

    [Fact]
    public void FrameMixing() => Run("""
        split=3[a][b][c];[b]negate[d];[c]hflip[e];[a][d][e]xmedian
        odd split=3[a][b][c];[b]negate[d];[c]hflip[e];[a][d][e]xmedian=percentile=0:planes=3
        split=4[a][b][c][d];[b]negate[e];[c]hflip[f];[d]vflip[g];[a][e][f][g]xmedian=inputs=4
        format=yuv420p10le,split=4[a][b][c][d];[b]negate[e];[c]hflip[f];[d]vflip[g];[a][e][f][g]xmedian=inputs=4:percentile=1
        tmedian
        odd tmedian=radius=3:percentile=0.8
        format=yuv422p10le,tmedian=radius=2:percentile=0.2:planes=5
        format=gbrp16le,tmedian=radius=1:enable=gt(n\,4)
        split[a][b];[b]negate[c];[a][c]mix
        split[a][b];[b]hflip[c];[a][c]mix=weights=1|3
        odd split=3[a][b][c];[b]negate[d];[c]hflip[e];[a][d][e]mix=inputs=3:weights=1	-2	3:scale=0.7
        format=yuv420p10le,split[a][b];[b]hflip[c];[a][c]mix=weights=1|3:scale=1:planes=3
        format=rgb24,split[a][b];[b]hflip[c];[a][c]mix=weights=1|3
        flt split[a][b];[b]hflip[c];[a][c]mix=weights=0.3|3
        split[a][b];[b]hflip,trim=end_frame=3[c];[a][c]mix=duration=shortest
        split[a][b];[b]hflip,trim=end_frame=3[c];[a][c]mix=duration=longest
        split[a][b];[b]hflip,trim=end_frame=3[c];[c][a]mix=duration=first
        ! mix=weights=a
        tmix
        odd tmix=frames=5
        tmix=frames=4:weights=1	2	1:planes=3
        format=yuv420p10le,tmix=frames=5
        format=yuv420p16le,tmix=frames=300
        tmix=frames=300
        format=rgba64le,tmix=frames=2
        flt tmix=frames=3
        tmix=frames=1
        tmix=enable=gt(n\,3)
        framerate=fps=50
        framerate=fps=60:interp_start=0:interp_end=255:scene=100
        framerate=fps=18:flags=0
        format=yuv420p10le,framerate=fps=40:scene=30
        framerate=fps=23.976:scene=1
        atadenoise
        odd atadenoise=0a=0.1:0b=0.4:1a=0.05:1b=0.3:s=5
        atadenoise=0a=0.1:0b=0.4:a=s
        atadenoise=0a=0.3:0b=2:p=1:s=7:0s=0.3
        atadenoise=0a=0.3:0b=2:a=s:s=7:0s=0.3:1s=2
        atadenoise=0a=0:0b=0
        format=yuv422p10le,atadenoise=0a=0.1:0b=0.4
        format=yuv422p10le,atadenoise=0a=0.1:0b=0.4:a=s:2s=1
        atadenoise=s=5:enable=lt(n\,5)
        """);

    [Fact]
    public void Telecine() => Run("""
        decimate
        P telecine=pattern=55,decimate=cycle=3:blockx=16:blocky=8
        P split[a][b];[b]negate[c];[a][c]decimate=ppsrc=1
        P decimate=mixed=1:cycle=4
        odd decimate=chroma=0:cycle=2
        format=yuv420p10le,decimate=cycle=3
        ! decimate=blockx=12
        P telecine
        P telecine=pattern=2332:first_field=b
        odd telecine=pattern=41
        format=yuv420p10le,telecine=pattern=103
        ! telecine=pattern=2a
        P telecine,detelecine
        P telecine=first_field=b,detelecine=first_field=b:start_frame=2
        detelecine=pattern=2332:start_frame=3,negate
        odd detelecine=pattern=32222,negate
        telecine=first_field=b,setpts=N,fps=10,detelecine=first_field=b:start_frame=2,negate
        telecine,setpts=N,fps=10,detelecine,negate
        P detelecine=pattern=41
        phase
        phase=mode=t
        phase=mode=b
        odd phase=mode=T
        phase=mode=B
        phase=mode=u
        phase=mode=U
        telecine,phase=mode=A
        telecine,phase=mode=a
        format=yuv420p10le,phase=mode=U
        telecine,format=yuv422p12le,phase
        phase=enable=gt(n\,3)
        kerndeint
        kerndeint=order=1:sharp=1
        kerndeint=twoway=1:thresh=0
        kerndeint=twoway=1:sharp=1:thresh=3
        kerndeint=map=1
        format=yuyv422,kerndeint
        format=yuyv422,kerndeint=map=1
        format=argb,kerndeint=order=1:sharp=1:twoway=1
        format=bgra,kerndeint=map=1
        P tinterlace
        P tinterlace=mode=drop_even
        P tinterlace=mode=drop_odd
        P tinterlace=mode=pad
        format=yuvj420p,tinterlace=mode=pad
        format=yuv422p10le,tinterlace=mode=pad
        P tinterlace=mode=interleave_top
        odd tinterlace=mode=interleave_bottom:flags=vlpf
        tinterlace=mode=interleave_top:flags=cvlpf
        format=yuv420p10le,tinterlace=mode=interleave_top:flags=cvlpf
        format=yuv420p10le,tinterlace=mode=interleave_bottom:flags=vlpf+exact_tb
        P tinterlace=mode=interlacex2
        P tinterlace=mode=mergex2
        setfield=tff,tinterlace=mode=interlacex2
        P interlace
        interlace=scan=bff:lowpass=complex
        setfield=tff,interlace
        format=yuv422p12le,interlace=lowpass=off
        il
        il=l=i:c=d
        il=l=d:c=i:ls=1:cs=1
        format=yuva420p,il=l=d:a=i:as=1
        format=rgb24,il=l=i
        format=yuv420p10le,il=l=d:c=d:cs=1
        repeatfields,setpts=N
        setfield=tff,repeatfields
        """);

    [Fact]
    public void Shuffling() => Run("""
        format=yuv444p,shufflepixels=seed=1
        odd shufflepixels=seed=2:d=1:w=7
        odd shufflepixels=seed=2:m=1:h=9
        odd shufflepixels=seed=2:m=1:h=9:d=1
        odd shufflepixels=seed=3:m=2:h=9:w=8
        odd shufflepixels=seed=3:m=2:h=9:w=8:d=1
        format=yuv444p10le,shufflepixels=seed=1:w=3
        format=gbrp16le,shufflepixels=seed=1:m=2
        format=yuv444p10le,shufflepixels=seed=1:m=1:h=3
        swaprect
        swaprect=w=31:h=20:x1=n*3:y1=5:x2=70:y2=60
        odd swaprect=w=60:h=20:x1=10:y1=5:x2=70:y2=30
        format=rgb24,swaprect=w=31:h=20:x1=1:y1=5:x2=70:y2=60
        format=yuv420p10le,swaprect=w/3:h/3:w/2:h/2:0:0
        ! swaprect=w=0
        pixdesctest
        odd pixdesctest
        format=rgb565le,pixdesctest
        format=rgb565be,pixdesctest
        format=rgb444be,pixdesctest
        format=bgr4,pixdesctest
        format=monow,pixdesctest
        format=pal8,pixdesctest
        format=yuv420p10be,pixdesctest
        format=p010le,pixdesctest
        format=x2rgb10le,pixdesctest
        format=rgb0,pixdesctest
        format=uyvy422,pixdesctest
        format=nv12,pixdesctest
        """);

    [Fact]
    public void Fsync()
    {
        string map = Path.GetTempFileName();
        try
        {
            File.WriteAllText(map, "0 0 1/25\n0 1 1/25\n\n2 2 1/25\n3 5 1/25\n3 6 1/25\n7 9 1/25\n");
            Check("fsync=file=" + map);
            File.WriteAllText(map, "0 0\n");
            Check("! fsync=file=" + map);
        }
        finally { File.Delete(map); }
    }

    [Fact]
    public void Deinterlacers() => Run("""
        w3fdif
        w3fdif=filter=simple
        odd w3fdif=mode=frame:parity=bff
        setfield=bff,w3fdif
        P setfield=tff,w3fdif
        w3fdif=deint=interlaced
        w3fdif=enable=between(n\,3\,6)
        format=yuv420p10le,w3fdif
        format=yuv444p16le,w3fdif=simple
        format=yuva422p,w3fdif
        format=gray12le,w3fdif
        ! scale=20:2,w3fdif
        estdif
        odd estdif=mode=frame:parity=bff
        P setfield=tff,estdif
        setfield=bff,estdif=interp=2p
        setfield=bff,estdif=interp=2
        estdif=interp=0:rslope=3:redge=0
        odd estdif=interp=2:rslope=15:redge=15:dcost=0:ecost=1
        estdif=rslope=4:redge=4:mcost=7:dcost=50:ecost=50
        estdif=enable=between(n\,3\,6)
        format=yuv420p10le,estdif
        format=yuv444p16le,estdif=rslope=2:ecost=50
        format=gbrap,estdif=mode=frame
        scale=9:40,estdif=interp=2:rslope=9
        pullup
        telecine,pullup
        telecine,pullup=sb=1
        telecine,pullup=sb=-1
        telecine=first_field=bottom,pullup=mp=u:jl=0:jr=0:jt=1:jb=1
        odd telecine,pullup=jt=2:jb=2
        format=gray,telecine=pattern=2332,pullup
        setfield=bff,telecine,pullup
        ! pullup=jl=30
        fieldmatch
        telecine,fieldmatch
        telecine,fieldmatch,decimate
        odd telecine,fieldmatch
        P telecine,fieldmatch
        telecine,fieldmatch=order=bff
        telecine=first_field=bottom,fieldmatch=order=bff:mode=pc
        telecine,fieldmatch=order=tff:field=bottom:mode=pc_n_ub:combmatch=full
        telecine,fieldmatch=mode=pcn
        telecine,fieldmatch=mode=pcn_ub:combmatch=full
        telecine,fieldmatch=mode=pc_u:combmatch=full:combpel=2000:blockx=64:blocky=64
        telecine,fieldmatch=mode=pc_n_ub:combmatch=full:chroma=1:cthresh=2
        format=yuv444p,telecine,fieldmatch=combmatch=full:chroma=1:blockx=4:blocky=8:combpel=10
        format=yuv422p,telecine,fieldmatch=combmatch=full:chroma=1:mchroma=0
        format=yuv411p,telecine,fieldmatch=combmatch=full:chroma=1:cthresh=-1
        format=yuv410p,telecine,fieldmatch=combmatch=full:chroma=1:y0=20:y1=90
        telecine,fieldmatch=combmatch=none:scthresh=0
        telecine,fieldmatch=combdbg=pcnub:scthresh=1
        tinterlace=interleave_top,fieldmatch=combmatch=full
        split[a][b];[b]format=yuv420p10le[c];[a]scale=80:60[d];[d][c]fieldmatch=ppsrc=1
        split[a][b];[a]telecine[a1];[b]telecine,negate[b1];[a1][b1]fieldmatch=ppsrc=1:combmatch=full
        split[a][b];[a]trim=end_frame=5[a1];[a1][b]fieldmatch=ppsrc=1
        split[a][b];[a]trim=end_frame=5[a1];[b][a1]fieldmatch=ppsrc=1
        ! fieldmatch=blockx=15
        ! fieldmatch=combpel=257
        ! nnedi=weights=nothere
        """);

    /// <summary>The real weights are not distributed with FFmpeg; both programs read the same random numbers.</summary>
    [Fact]
    public void Nnedi()
    {
        string file = Path.GetTempFileName();
        try
        {
            var w = new float[13574928 / 4];
            var r = new Random(1);
            for (int i = 0; i < w.Length; i++) w[i] = (float)(r.NextDouble() - 0.5) * (i < 2000 ? 1 : 0.2f);
            using (var o = new BinaryWriter(File.Create(file))) foreach (float f in w) o.Write(f);
            foreach (string s in (string[])["", ":pscrn=none:nsize=s8x6", ":pscrn=original:field=af:nsize=s16x6", ":pscrn=new2:field=tf:nns=n16:nsize=s32x6", ":pscrn=new3:field=b:qual=slow:nsize=s8x4", ":etype=mse:nns=n64:nsize=s16x4:planes=1", ":nsize=s48x6:nns=n16:deint=interlaced"])
                Check("trim=end_frame=3,scale=80:60,nnedi=weights=" + file + s);
            Check("odd trim=end_frame=3,setfield=tff,nnedi=field=bf:weights=" + file);
            Check("trim=end_frame=3,setfield=bff,format=yuv420p10le,nnedi=weights=" + file);
            Check("trim=end_frame=3,scale=80:60,format=gbrp16le,nnedi=pscrn=none:weights=" + file);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Denoisers() => Run("""
        hqdn3d
        hqdn3d=10:2:20:3
        odd hqdn3d=1.5
        format=yuv420p10le,hqdn3d
        format=yuv422p16le,hqdn3d=8
        hqdn3d=enable=between(n\,3\,6)
        nlmeans=r=5
        nlmeans=s=8:p=3:r=7:pc=5:rc=3
        odd nlmeans=s=3:p=4:r=9
        trim=end_frame=2,scale=20:14,nlmeans=r=31:p=9
        format=gbrp,nlmeans=r=3:s=30
        cas
        cas=0.7
        odd cas=1:planes=1
        format=yuv420p10le,cas=0.4
        format=gbrp16le,cas=0.9
        fillborders=30:20:30:20:fixed:black,setrange=pc,negate,negate,cas=1
        deband
        deband=0.1:0.05:0.2
        odd deband=range=-20:direction=-1:blur=0:1thr=0.1
        format=yuv444p,deband=coupling=1:1thr=0.2:2thr=0.3:3thr=0.3
        format=yuv420p10le,deband=r=40:b=0
        format=gbrp12le,deband=c=1:b=0:1thr=0.1:2thr=0.1:3thr=0.1
        format=yuva420p,deband=4thr=0.5
        deblock
        deblock=filter=weak:block=4
        deblock=alpha=0.5:beta=0.4:gamma=0.4:delta=0.4
        deblock=alpha=1:beta=1:gamma=1:delta=1:planes=1:block=5
        scale=162:123,deblock=filter=weak:block=9:alpha=0.3:beta=0.3
        format=yuv422p10le,deblock=alpha=0.2:beta=0.2:gamma=0.2:delta=0.2
        format=gbrp16le,deblock=filter=weak:alpha=0.2:beta=0.2:gamma=0.2
        median
        median=radius=5:radiusV=2:percentile=0.2
        odd median=radius=127
        odd median=percentile=1:planes=5
        median=percentile=0
        format=yuv420p10le,median=3
        format=gray16le,median=2
        format=gbrp9le,trim=end_frame=2,median=7
        """);

    [Fact]
    public void Smoothing() => Run("""
        smartblur
        smartblur=lr=2.5:ls=0.7:lt=10
        odd smartblur=lr=5:ls=-0.8:lt=-12:cr=1:cs=1:ct=20
        smartblur=lr=0.1
        format=yuva420p,smartblur=ar=3:as=-1:at=5
        format=gray,smartblur=2:-0.5:0
        sab
        sab=lr=2.5:lpfr=2:ls=20:cr=1:cpfr=0.1:cs=3
        odd sab=lr=4:lpfr=1.5:ls=100
        gradfun
        gradfun=10:4
        odd gradfun=64:32
        format=gbrp,gradfun=0.51:9
        dedot
        odd dedot=lt=0.02:tl=0.3:tc=0.4:ct=0.001
        dedot=enable=between(n\,3\,6):lt=0.02:tl=0.3:tc=0.4:ct=0.001
        format=yuv420p10le,dedot=dotcrawl:lt=0.01:tl=0.4
        format=yuva444p,dedot=rainbows:tc=0.4:ct=0
        trim=end_frame=2,dedot
        trim=end_frame=1,dedot
        bilateral
        bilateral=sigmaS=5:sigmaR=0.3:planes=15
        odd bilateral=sigmaS=100:sigmaR=1:planes=6
        format=gbrp12le,bilateral=sigmaS=5:sigmaR=0.1:planes=7
        bilateral=sigmaR=0
        dblur
        dblur=angle=120:radius=20
        odd dblur=0:3:planes=2
        format=yuv420p10le,dblur=angle=250
        flt dblur=angle=30:radius=3
        gfl dblur=angle=100:radius=100
        owdenoise
        owdenoise=ls=10:cs=0
        odd owdenoise=ls=3:cs=100:depth=16
        format=yuv420p10le,owdenoise=ls=20:cs=5
        scale=16:9,owdenoise
        vaguedenoiser
        odd vaguedenoiser=threshold=20:method=hard:percent=100
        vaguedenoiser=threshold=8:method=soft:nsteps=3:percent=60
        vaguedenoiser=threshold=20:type=bayes:method=soft
        odd vaguedenoiser=threshold=5:type=bayes:planes=1
        format=gbrp16le,vaguedenoiser=30
        scale=5:120,vaguedenoiser
        """);

    [Fact]
    public void BlockDenoisers() => Run("""
        ~ fftdnoiz
        odd fftdnoiz=sigma=20:block=16:overlap=0.7:prev=1
        ~ fftdnoiz=sigma=10:prev=1:next=1:method=hard:window=sine
        ~ fftdnoiz=sigma=100:amount=0.5:next=1:planes=5:block=64
        fftdnoiz=sigma=30:next=1:prev=1:enable=between(n\,3\,6)
        ~ format=yuv420p10le,fftdnoiz=sigma=50:block=8:overlap=0.2
        scale=20:20,fftdnoiz=sigma=20:block=256
        dctdnoiz=5
        dctdnoiz=20:n=4
        format=gbrp,dctdnoiz=s=10:overlap=3
        format=rgb24,dctdnoiz=e=gte(c\,30)
        format=bgr24,dctdnoiz=n=4:overlap=9:e=if(lt(c\,20)\,0.5\,1.1)
        ! dctdnoiz=overlap=8
        bm3d
        bm3d=sigma=200:block=8:bstep=4:group=8:range=2:thmse=20
        bm3d=sigma=100:block=16:bstep=16
        odd bm3d=sigma=100:block=8:bstep=3:group=16:range=1:thmse=10:planes=3
        p testsrc2=s=64x48:d=0.2,split[a][b];[a]bm3d=sigma=100:block=8:bstep=8[c];[b][c]bm3d=sigma=50:block=8:bstep=4:estim=final
        format=yuv420p10le,bm3d=sigma=10:block=8:bstep=8:group=4:hdthr=1:thmse=100
        ! scale=10:10,bm3d
        spp=qp=20
        spp
        odd spp=qp=40:quality=5:mode=soft
        spp=6:63
        spp=quality=0:qp=10
        format=yuv420p10le,spp=qp=30:quality=4
        format=gbrp9le,spp=qp=63:mode=soft
        qp=30,spp
        odd qp=if(known\,qp+4\,x*4+y*2),spp=quality=2
        qp=x*3,qp=qp+20,spp=use_bframe_qp=1
        fspp=qp=20
        odd fspp=qp=40:quality=5
        fspp=4:60:10
        fspp=5:64:-15
        fspp=qp=10:strength=32
        qp=x*3+y*2,fspp
        scale=300:40,format=gbrp,qp=10+x*2,fspp=5
        fspp
        pp7=qp=20
        odd pp7=qp=40:mode=hard
        pp7=64:soft
        odd qp=x*5+y*2,pp7
        pp7=qp=1
        """);

    [Fact]
    public void Smoothers() => Run("""
        removegrain=1:2:3
        removegrain=4:5:6
        removegrain=7:8:9
        removegrain=10:11:12
        removegrain=13:14:0
        removegrain=15:0:17
        removegrain=0:16:18
        removegrain=19:20:21
        removegrain=22:23:24
        odd removegrain=2:6:8
        odd removegrain=5:10:7
        odd removegrain=24:20:18
        format=gbrap,removegrain=3:9:23:1
        format=yuv410p,scale=60:44:flags=neighbor,removegrain=6:10:20
        format=gray,removegrain=17
        guided
        guided=radius=5:eps=0.1:planes=7
        guided=mode=fast:sub=3:radius=9:planes=15
        guided=mode=fast:sub=8:radius=2
        odd guided=radius=2:planes=5
        odd format=yuv444p10le,guided=mode=fast:sub=4:radius=4:eps=0.001:planes=7
        format=yuv420p16le,guided=radius=1
        guided=enable='between(n,2,4)'
        split[a][b];[b]hflip[c];[a][c]guided=guidance=on:radius=4:planes=7
        split[a][b];[b]negate,trim=end_frame=5[c];[a][c]guided=guidance=on:eps=0.2
        split[a][b];[b]trim=end_frame=5[c];[c][a]guided=guidance=on:enable='gt(n,3)'
        ! split[a][b];[b]scale=80:60[c];[a][c]guided=guidance=on
        split[a][b];[b]hflip[c];[a][c]varblur
        split[a][b];[a][b]varblur=min_r=4:max_r=30:planes=3
        split[a][b];[a][b]varblur=min_r=9:max_r=3
        odd split[a][b];[b]vflip[c];[a][c]varblur=max_r=255
        odd format=yuv444p12le,split[a][b];[a][b]varblur=max_r=20
        flt split[a][b];[a][b]varblur=max_r=20
        split[a][b];[b]trim=end_frame=5[c];[a][c]varblur=enable='gt(n,3)':eof_action=pass
        ! split[a][b];[b]scale=80:60[c];[a][c]varblur
        yaepblur
        yaepblur=r=10:p=7:s=1
        yaepblur=radius=200:planes=15:sigma=100000
        odd yaepblur=p=7
        odd format=yuv444p16le,yaepblur=p=7:s=3000
        yaepblur=r=0
        yaepblur=enable='between(n,2,4)'
        avgblur
        avgblur=5
        avgblur=sizeX=20:sizeY=3:planes=5
        avgblur=1000:sizeY=1000
        odd avgblur=3:sizeY=9
        odd format=yuv444p10le,avgblur=2
        odd format=yuv444p16le,avgblur=40
        format=gbrap16le,avgblur=7:planes=9
        avgblur=3:enable='between(n,2,4)'
        noise=alls=20:allf=t
        noise=alls=100:allf=u
        noise=alls=50:allf=a+t
        noise=c0s=60:c0f=a+p+u:c1s=30:c1f=p:c2s=10:c2f=u+t
        noise=c1_strength=70:c1_flags=a+t+p:all_seed=5
        odd noise=alls=13:allf=p+t+u
        odd noise=c0s=40:c0f=a+u:c0_seed=77
        format=yuv420p16le,noise=alls=9
        format=gbrap,noise=c3s=50:c2s=20:c2f=t
        noise=alls=20:allf=t:enable='between(n,2,4)'
        P bitplanenoise
        bitplanenoise=filter=1
        P bitplanenoise=bitplane=3:filter=1
        odd bitplanenoise=2:1
        odd format=yuv444p10le,bitplanenoise=9:1
        odd format=gbrp16le,bitplanenoise=5:1
        P format=yuv422p10le,bitplanenoise=7
        format=gray,bitplanenoise=8:1
        convolution
        convolution=0|-1|0|-1|5|-1|0|-1|0:0|-1|0|-1|5|-1|0|-1|0
        convolution=1|1|1|1|1|1|1|1|1:1|2|1|2|4|2|1|2|1:-2|-1|0|-1|1|1|0|1|2
        convolution=0m=-1|-1|-1|-1|8|-1|-1|-1|-1:0bias=128:0rdiv=0.3:1bias=10
        convolution=0m=1|2|3|4|5|4|3|2|1:0mode=row:1m=1|1|1|1|1|1|1:1mode=column
        convolution=0m=5:0mode=row:0rdiv=0.5:1m=1|2|3:1mode=column:2m=0|1|0:2mode=row
        odd convolution=0m=1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1:1m=1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1|1
        odd format=yuv444p10le,convolution=0m=1|1|1|1|1|1|1|1|1:1m=-1|3|-1:1mode=row:2m=1|2|3|4|5:2mode=column
        odd format=yuv444p16le,convolution=0m=100000|1|1|1|70000|1|1|1|-90000:1m=0|0|0|0|0|0|-1|-1|-1|0|0|-1|9|-1|0|0|-1|-1|-1|0|0|0|0|0|0
        ! convolution=0m=1|2|3|4
        ! convolution=0m=1|2|3
        prewitt
        prewitt=planes=1:scale=3:delta=20
        odd prewitt
        odd format=yuv444p16le,prewitt=scale=0.5
        sobel
        sobel=planes=6:scale=0.2:delta=10
        odd sobel
        odd format=yuv444p10le,sobel
        roberts
        odd roberts=scale=5
        odd format=gbrp12le,roberts
        scharr
        odd scharr=delta=50
        odd format=yuv444p16le,scharr
        kirsch
        odd kirsch=scale=0.1
        odd format=yuv444p12le,kirsch=planes=3
        sobel=enable='between(n,2,4)'
        """);

    [Fact]
    public void Quality() => Run("""
        P split[a][b];[b]boxblur=2[c];[a][c]psnr
        P split[a][b];[a][b]psnr
        P split[a][b];[b]noise=alls=20[c];[a][c]psnr=enable='gt(n,3)'
        P scale=101:57:flags=neighbor,format=gbrp,split[a][b];[b]negate[c];[a][c]psnr
        P scale=101:57:flags=neighbor,format=gbrap,split[a][b];[b]negate[c];[a][c]psnr
        P scale=101:57:flags=neighbor,format=gbrp16le,split[a][b];[b]negate[c];[a][c]psnr
        P scale=101:57:flags=neighbor,format=gbrp10le,split[a][b];[b]noise,trim=end_frame=5[c];[a][c]psnr=shortest=1
        s split[a][b];[b]boxblur=2[c];[a][c]psnr=stats_file=@
        s split[a][b];[b]boxblur=2[c];[a][c]psnr=f=@:stats_version=2:output_max=1
        s format=gbrp,split[a][b];[b]negate[c];[a][c]psnr=f=@:stats_version=2
        ! split[a][b];[a][b]psnr=f=/nonexistent/x
        ! split[a][b];[b]scale=80:60[c];[a][c]psnr
        P split[a][b];[b]boxblur=2[c];[a][c]ssim
        P split[a][b];[a][b]ssim
        P scale=101:57:flags=neighbor,format=gbrp,split[a][b];[b]hflip[c];[a][c]ssim
        P scale=101:57:flags=neighbor,format=gbrp16le,split[a][b];[b]hflip[c];[a][c]ssim
        P scale=101:57:flags=neighbor,format=gbrp10le,split[a][b];[b]hflip[c];[a][c]ssim
        P scale=30:9:flags=neighbor,split[a][b];[b]hflip[c];[a][c]ssim
        P scale=30:7:flags=neighbor,split[a][b];[b]hflip[c];[a][c]ssim
        s split[a][b];[b]boxblur=2[c];[a][c]ssim=stats_file=@
        s format=gbrp,split[a][b];[b]negate[c];[a][c]ssim=f=@
        P split[a][b];[b]boxblur=2[c];[a][c]identity
        P scale=101:57:flags=neighbor,format=gbrap10le,split[a][b];[b]boxblur=2[c];[a][c]identity
        P split[a][b];[b]boxblur=2[c];[a][c]msad
        P scale=101:57:flags=neighbor,format=gbrap16le,split[a][b];[b]boxblur=2[c];[a][c]msad
        P format=gray,split[a][b];[b]negate[c];[a][c]corr
        P siti
        P siti=print_summary=1
        P format=yuvj420p,siti
        P format=yuv420p10le,siti
        P scale=9:5:flags=neighbor,siti
        P split[a][b];[b]boxblur=2[c];[a][c]vif
        P split[a][b];[a][b]vif
        P scale=101:57:flags=neighbor,format=yuv420p10le,split[a][b];[b]hflip[c];[a][c]vif
        P scale=11:9:flags=neighbor,split[a][b];[b]hflip[c];[a][c]vif
        P split[a][b];[b]trim=end_frame=5[c];[a][c]vif
        P vmafmotion
        P scale=101:57:flags=neighbor,format=yuv420p10le,vmafmotion
        P scale=5:3:flags=neighbor,vmafmotion
        s noise=alls=20:allf=t,vmafmotion=stats_file=@
        ! scale=2:2,vmafmotion
        P split[a][b];[b]boxblur=2[c];[a][c]xpsnr
        P split[a][b];[b]noise=alls=30:allf=t[c];[a][c]xpsnr
        P scale=701:499:flags=neighbor,split[a][b];[b]noise=alls=30:allf=t[c];[a][c]xpsnr
        P scale=2101:1200:flags=neighbor,trim=end_frame=3,split[a][b];[b]noise=alls=30:allf=t[c];[a][c]xpsnr
        p testsrc2=s=2304x1296:r=60:d=0.05,format=yuv422p10le,split[a][b];[b]boxblur=2[c];[a][c]xpsnr
        p testsrc2=s=320x240:r=50:d=0.1,format=yuv420p,split[a][b];[b]boxblur=2[c];[a][c]xpsnr
        P scale=128:57:flags=neighbor,format=gbrp16le,split[a][b];[b]hflip[c];[a][c]xpsnr
        P scale=128:98:flags=neighbor,format=yuv420p10le,split[a][b];[b]hflip[c];[a][c]xpsnr
        P scale=20:12:flags=neighbor,split[a][b];[b]hflip[c];[a][c]xpsnr
        P split[a][b];[a][b]xpsnr
        s split[a][b];[b]boxblur=2[c];[a][c]xpsnr=stats_file=@
        s format=gray,split[a][b];[b]negate[c];[a][c]xpsnr=f=@
        P split[a][b];[b]boxblur=2[c];[a][c]ssim360=use_tape=1
        P split[a][b];[b]boxblur=2[c];[a][c]ssim360
        P split[a][b];[b]scale=240:120:flags=neighbor[c];[a][c]ssim360=ref_projection=e:main_projection=c3x2
        P split[a][b];[b]boxblur=2[c];[a][c]ssim360=use_tape=1:ref_projection=c3x2:main_projection=c2x3:main_pad=0.02
        P split[a][b];[b]boxblur=2[c];[a][c]ssim360=use_tape=1:ref_projection=c2x3:main_projection=barrel
        P split[a][b];[b]boxblur=2[c];[a][c]ssim360=use_tape=1:ref_projection=barrel:main_projection=barrelsplit
        P split[a][b];[b]boxblur=2[c];[a][c]ssim360=use_tape=1:ref_projection=barrelsplit:ref_stereo=lr:main_stereo=tb
        P split[a][b];[b]boxblur=2[c];[a][c]ssim360=use_tape=1:frame_skip_ratio=2:compute_chroma=0
        P format=yuv420p10le,split[a][b];[b]boxblur=2[c];[a][c]ssim360=use_tape=1:compute_chroma=1
        P format=gbrp,split[a][b];[b]hflip[c];[a][c]ssim360=use_tape=1:heatmap_str='x¶1,1,0,2¶2,3,4,5':default_heatmap_width=2:default_heatmap_height=2
        s split[a][b];[b]boxblur=2[c];[a][c]ssim360=use_tape=1:stats_file=@
        """);

    [Fact]
    public void Neighbours() => Run("""
        erosion
        odd erosion=coordinates=90:threshold0=30
        format=yuv420p10le,erosion=threshold0=40:threshold1=0
        dilation
        odd dilation=coordinates=165:threshold1=10:threshold2=0
        format=gbrap12le,dilation=threshold0=300
        scale=1:20:flags=neighbor,format=yuv444p,dilation
        deflate
        odd deflate=threshold0=3
        format=gray16le,deflate
        inflate
        format=yuv420p10le,inflate=threshold0=9
        inflate=enable='between(n,2,5)'
        split[a][b];[a]curves=all='0/0'[c];[c][b]hysteresis
        split[a][b];[a]negate[c];[c][b]hysteresis=threshold=100:planes=1
        scale=101:57:flags=neighbor,format=gbrp10le,split[a][b];[a]hflip[c];[c][b]hysteresis=threshold=500
        split[a][b];[a]negate[c];[c][b]hysteresis=enable='gt(n,4)':threshold=80
        ! split[a][b];[b]scale=80:60[c];[a][c]hysteresis
        format=yuv444p,floodfill=20:20:-1:-1:-1:-1:10:200:30
        format=gray,floodfill=90:50:-1:0:0:0:77
        format=gbrp10le,floodfill=5:5:-1:-1:-1:-1:1000:500:20
        format=gray16le,floodfill=90:50:3:0:0:0:77
        format=gray,floodfill=1000:50:-1:0:0:0:77
        scroll=h=0.01:v=0.03
        odd scroll=horizontal=-0.05:vertical=-0.02:hpos=0.3:vpos=0.7
        format=yuv420p10le,scroll=h=0.013
        shear=0.4
        odd shear=0.4:-0.3:fillcolor=red
        shear=shx=-1:shy=0.2:interp=nearest:c=blue@0.5
        format=yuv422p10le,shear=0.1:0.2
        format=gbrap,shear=0.1:0.2:interp=nearest:c=green
        pixelize
        odd pixelize=w=7:h=5:mode=min
        format=yuv420p10le,pixelize=w=9:h=33:mode=max:planes=5
        format=gbrp16le,pixelize=w=1:h=3
        lenscorrection=k1=-0.2:k2=0.1
        lenscorrection=k1=0.3:k2=0.2:cx=0.3:cy=0.7:i=bilinear:fc=red
        odd lenscorrection=k1=0.3:k2=-0.4:i=1:fc=blue@0.3
        format=gbrap,lenscorrection=k1=0.3:k2=-0.4:i=1:fc=yellow@0.3
        format=yuv422p12le,lenscorrection=k1=-0.5:k2=0.5:i=1
        format=gray16le,lenscorrection=k1=-0.5
        format=rgba,epx=2
        format=bgra,epx=3
        scale=9:7:flags=neighbor,format=argb,epx
        perspective=x0=10:y0=5:x1=W-20:y1=0:x2=0:y2=H-10:x3=W:y3=H-3
        perspective=x0=10:y0=5:x1=W-20:y1=0:x2=0:y2=H-10:x3=W:y3=H-3:interpolation=cubic
        odd perspective=x0=-10:y0=5:x1=W+20:y1=0:x2=0:y2=H-10:x3=W:y3=H+3:sense=destination
        odd perspective=x0=-10:y0=5:x1=W+20:y1=0:x2=0:y2=H-10:x3=W:y3=H+3:sense=1:interpolation=1
        perspective=x0=in:y0=on*2:eval=frame
        perspective=x0=0:y0=0:x1=0:y1=0:x2=0:y2=0:x3=0:y3=0
        ! perspective=x0=foo
        amplify
        odd amplify=radius=1:factor=5:threshold=50:tolerance=2:low=20:high=30
        format=yuv420p10le,amplify=radius=3:factor=3:threshold=100
        amplify=radius=2:planes=1:factor=4:enable='gt(n,7)'
        P blockdetect
        P scale=flags=bitexact+accurate_rnd,format=yuv444p,blockdetect=period_min=5:period_max=12:planes=7
        P scale=16:16:flags=neighbor,scale=101:57:flags=neighbor,blockdetect=planes=3
        P addroi=10:10:20:iw/2:0.3
        """);

    [Fact]
    public void Logos() => Run("""
        P find_rect={object}
        P find_rect={object}:threshold=0.2:mipmaps=1:xmax=100
        P find_rect={object}:threshold=0.05:mipmaps=5:discard=1
        find_rect={object},cover_rect
        find_rect={object}:mipmaps=2,cover_rect=mode=blur
        find_rect={object},cover_rect={cover}:cover
        cover_rect
        ! cover_rect=mode=cover
        ! find_rect
        ! find_rect={cover}
        ! find_rect=/nonexistent
        delogo=x=10:y=20:w=50:h=31
        delogo=x=11:y=21:w=50:h=30:show=1
        odd delogo=x=11:y=21:w=50:h=30
        format=yuv422p,delogo=x=11:y=21:w=51:h=31
        delogo=x=10+n:y=20+t*3:w=50-n:h=31+n
        setsar=4/3,delogo=x=1:y=1:w=158:h=100
        delogo=x=11:y=21:w=50:h=30:enable='lt(n,5)'
        ! delogo=x=10:y=20:w=500:h=31
        ! delogo=x=10:y=20
        ! delogo=x=0:y=20:w=20:h=20
        removelogo={logo}
        removelogo={rgblogo}
        removelogo={logo}:enable='gt(n,3)'
        ! scale=80:60,removelogo={logo}
        ! removelogo
        """);

    [Fact]
    public void Stereo() => Run("""
        split[a][b];[b]hflip[c];[a][c]framepack
        split[a][b];[b]hflip[c];[a][c]framepack=tab
        split[a][b];[b]hflip[c];[a][c]framepack=frameseq
        split[a][b];[b]hflip[c];[a][c]framepack=lines
        split[a][b];[b]hflip[c];[a][c]framepack=columns
        odd split[a][b];[b]hflip[c];[a][c]framepack=columns
        scale=101:57:flags=neighbor,split[a][b];[b]hflip[c];[a][c]framepack=sbs
        format=yuv420p10le,split[a][b];[b]hflip[c];[a][c]framepack=columns
        format=yuv422p10le,split[a][b];[b]hflip[c];[a][c]framepack=lines
        split[a][b];[b]trim=end_frame=5[c];[a][c]framepack
        ! split[a][b];[b]scale=80:60[c];[a][c]framepack
        ! split[a][b];[b]fps=5[c];[a][c]framepack
        stereo3d
        format=bgr24,stereo3d=sbsl:arcg
        stereo3d=sbsr:arch
        stereo3d=ab2l:arcc
        stereo3d=abr:agmg
        stereo3d=irl:agmh
        stereo3d=irr:agmc
        stereo3d=icl:agmd
        stereo3d=icr:aybg
        stereo3d=al:aybh
        stereo3d=ar:aybc
        stereo3d=sbs2l:aybd
        stereo3d=sbs2r:arbg
        stereo3d=sbsl:argg
        stereo3d=sbsl:abl
        stereo3d=sbsl:sbsr
        stereo3d=sbsl:sbsl
        stereo3d=abl:sbs2r
        stereo3d=abr:ab2l
        stereo3d=abl:irl
        stereo3d=irl:irr
        stereo3d=irl:sbsl
        stereo3d=irr:abl
        stereo3d=irl:ml
        stereo3d=irl:mr
        stereo3d=irr:mr
        stereo3d=sbsl:ml
        stereo3d=sbsl:mr
        stereo3d=abr:ml
        stereo3d=abr:mr
        stereo3d=icl:ml
        stereo3d=icl:mr
        stereo3d=icr:mr
        stereo3d=al:ml
        stereo3d=al:mr
        stereo3d=ar:ml
        stereo3d=al:ar
        stereo3d=ar:al
        stereo3d=al:sbsl
        stereo3d=ar:abl
        stereo3d=sbsl:al
        stereo3d=sbsl:ar
        stereo3d=irl:al
        stereo3d=abr:ar
        stereo3d=icl:al
        stereo3d=icr:al
        stereo3d=sbsl:chl
        stereo3d=sbsl:chr
        stereo3d=irl:chl
        stereo3d=irr:chr
        stereo3d=icl:chr
        stereo3d=icr:chr
        stereo3d=abl:icl
        stereo3d=abl:icr
        stereo3d=icl:icr
        stereo3d=irl:icl
        stereo3d=icl:sbsr
        stereo3d=icl:irl
        stereo3d=icl:abl
        format=yuv420p10le,stereo3d=sbsl:chl
        format=rgb24,stereo3d=sbsl:chl
        format=rgba,stereo3d=abl:icr
        format=rgb48le,stereo3d=icl:abl
        format=rgba64le,stereo3d=sbsl:chr
        format=yuv444p,stereo3d=irr:chl
        scale=32:1440:flags=neighbor,stereo3d=abl:hdmi
        ! stereo3d=sbsl:hdmi
        ! scale=101:58,stereo3d
        ! scale=102:57,stereo3d=abl:ml
        """);

    [Fact]
    public void Maps() => Run("""
        odd split=3[a][b][c];[b]negate[d];[a][d][c]displace
        split=3[a][b][c];[b]hflip[d];[a][d][c]displace=blank
        format=yuv422p,split=3[a][b][c];[b]hflip[d];[a][d][c]displace=wrap
        format=yuva420p,split=3[a][b][c];[b]hflip[d];[a][d][c]displace=mirror
        format=rgb24,split=3[a][b][c];[b]hflip[d];[a][d][c]displace=blank
        format=rgba,split=3[a][b][c];[b]hflip[d];[a][d][c]displace=mirror
        format=gray,split=3[a][b][c];[b]hflip[d];[a][d][c]displace=wrap:enable='lt(n,5)'
        ! split=3[a][b][c];[b]scale=80:60[d];[a][d][c]displace
        format=yuv444p,split=3[a][b][c];[b]geq=lum='160-X':cb=128,format=gray16le,lut=c0='val/256'[d];[c]format=gray16le,lut=c0='val/600'[e];[a][d][e]remap=fill=red
        format=rgb24,split=3[a][b][c];[b]format=gray16le,lut=c0='val/300',scale=80:50:flags=neighbor[d];[c]format=gray16le,lut=c0='val/600',scale=80:50:flags=neighbor[e];[a][d][e]remap=fill=blue
        format=bgra64le,split=3[a][b][c];[b]format=gray16le,lut=c0='val/300'[d];[c]format=gray16le,lut=c0='val/600'[e];[a][d][e]remap=fill=blue@0.3
        format=gbrap,split=3[a][b][c];[b]format=gray16le,lut=c0='val/300'[d];[c]format=gray16le,lut=c0='val/600'[e];[a][d][e]remap=fill=blue@0.3
        format=yuv444p10le,split=3[a][b][c];[b]format=gray16le,lut=c0='val/300'[d];[c]format=gray16le,lut=c0='val/600'[e];[a][d][e]remap=fill=blue@0.3
        format=gray10le,split=3[a][b][c];[b]format=gray16le,lut=c0='val/300'[d];[c]format=gray16le,lut=c0='val/600'[e];[a][d][e]remap=format=gray
        ! format=gray16le,split=3[a][b][c];[b]scale=80:60[d];[a][d][c]remap=format=gray
        0 zoompan=d=3:s=80x60
        0 zoompan=z='min(zoom+0.25,1.5)':d=2:x='iw/2-(iw/zoom/2)':y='ih/2-(ih/zoom/2)':s=64x48:fps=30
        0 odd zoompan=z=2+sin(on/3):d=2:x=on*3:y=px+in:s=101x57
        0 zoompan=z='if(lte(zoom,1),1.5,max(1.001,zoom-0.015))':d=4
        0 format=gbrp,zoompan=z=1.5:d=1:s=160x120
        0 zoompan=z=pzoom+0.1:d=in+1:x=x+duration+pduration:y=time*20+it+frame+a+sar+dar+hsub+vsub:s=64x48
        0 zoompan=z=1:d=1:s=160x120
        ! zoompan=z=foo
        ! zoompan=d=foo
        tiltandshift=pad=150
        scale=8:8:flags=neighbor,tiltandshift
        scale=8:8:flags=neighbor,tiltandshift=tilt=0:start=frame:end=frame
        scale=8:8:flags=neighbor,format=yuv444p,tiltandshift=start=black:end=black
        scale=8:8:flags=neighbor,format=yuvj422p,tiltandshift=start=black:hold=3:pad=4
        scale=9:8:flags=neighbor,tiltandshift=start=frame:hold=5:pad=2:end=frame:tilt=0
        [in][fb]feedback=x=20:y=10:w=80:h=60[out][x];[x]hflip[fb]
        [in][fb]feedback=x=21:y=11:w=81:h=61[out][x];[x]negate[fb]
        format=rgb24[in];[in][fb]feedback=x=21:y=11[out][x];[x]vflip[fb]
        [in][fb]feedback=x=21:y=11:w=81:h=61:enable='gt(n,5)'[out][x];[x]negate[fb]
        format=yuv444p,geq=lum='p(X,Y)*2'
        geq=lum='X+Y+N':cb='cb(X+3.3,Y)':cr=128+20*sin(X/W*PI)
        geq=lum='lum(X/2,Y*1.1+0.3)':cb=cr(X\,Y)*SW:i=n
        odd geq=lum='lumsum(X+2,Y+2)-lumsum(X-3,Y+2)-lumsum(X+2,Y-3)+lumsum(X-3,Y-3)':cr='crsum(X,Y)/(X+1)/(Y+1)':cb='psum(X,Y)/9000'
        geq=lum='psum(X*2,Y*2)/1000'
        format=gbrp,geq=r='g(X,Y)':b='255*gt(X,Y)'
        format=gbrap,geq=r='r(W-X,H-Y)':a='alpha(X,Y)/2+T*10'
        format=gbrap,geq=g='gsum(X,Y)/(X+1)/(Y+1)'
        format=yuv420p10le,geq='st(0,p(X+1,Y+1));ld(0)*2'
        format=gray16le,geq=p(X\,Y)+SH
        flt geq=r='r(X/2,Y/2)'
        gfl geq='psum(X,Y)/W/H'
        format=yuv444p,geq=lum=300:cb=-5:cr=0/0:enable='between(n,2,4)'
        ! geq
        ! geq=lum=X:r=Y
        ! geq=lum=foo
        """);

    [Fact]
    public void Fourier() => Run("""
        ~20 split[a][b];[b]geq=lum='if(lt(hypot(X-80,Y-60),5),255,0)':cb=0:cr=0[c];[a][c]convolve
        split[a][b];[b]geq=lum='if(lt(hypot(X-80,Y-60),5),255,0)'[c];[a][c]convolve=planes=0
        ~ split[a][b];[b]negate[c];[a][c]convolve=impulse=first:planes=2
        ~20 scale=104:60:flags=neighbor,split[a][b];[b]geq=lum='if(lt(hypot(X-50,Y-28),6),255,0)'[c];[a][c]convolve=planes=1
        ~20 format=yuv420p10le,split[a][b];[b]geq=lum='if(lt(hypot(X-80,Y-60),5),1023,0)'[c];[a][c]convolve=planes=1
        split[a][b];[b]geq=lum='if(lt(hypot(X-80,Y-60),5),255,0)'[c];[a][c]convolve=enable=0
        ~ split[a][b];[b]geq=lum='if(lt(hypot(X-80,Y-60),2),255,0)':cb=0:cr=0[c];[a][c]deconvolve=planes=1:noise=0.1
        ~ split[a][b];[b]crop=20:20[c];[a][c]xcorrelate
        ~ format=yuv422p10le,split[a][b];[b]crop=20:20[c];[a][c]xcorrelate=secondary=first:planes=1
        ! split[a][b];[b]crop=20:20[c];[a][c]convolve
        ! split[a][b];[a][b]xcorrelate
        ~ fftfilt=dc_Y=0:weight_Y='squish((Y+X)/100-1)'
        ~ fftfilt=dc_Y=0:weight_Y='1+squish(1-(Y+X)/100)'
        ~ fftfilt=dc_Y=8:weight_Y='exp(-4*((Y+X)/(W+H)))'
        ~ fftfilt=weight_Y='gt(hypot(X/WS,Y/HS),0.1)':weight_U=1:dc_V=30
        ~20 fftfilt=weight_Y='1-0.1*N':eval=frame
        ~ fftfilt=weight_Y='if(gt(abs(weight_Y(X,Y)),3000),1,0.5)':eval=frame
        ~ scale=101:57:flags=neighbor,fftfilt=weight_Y='exp(-(X+Y)/60)'
        ~ format=yuv420p10le,fftfilt=dc_Y=2:weight_Y='exp(-(X+Y)/60)'
        ~ fftfilt=weight_Y='exp(-(X+Y)/60)':enable='gt(n,5)'
        ! fftfilt=weight_Y=foo
        """);

    [Fact]
    public void Equalizers() => Run("""
        normalize
        format=rgb24,normalize=smoothing=3:independence=0.5:strength=0.7
        format=bgra,normalize=blackpt=red:whitept=cyan:smoothing=20
        format=0rgb,normalize=strength=0
        format=gbrp,normalize=independence=0
        format=gbrap10le,eq=contrast=0.5,normalize=smoothing=2
        format=rgba64le,normalize=blackpt=blue:whitept=yellow
        format=gbrp16le,normalize=strength=0.3
        normalize=smoothing=4:enable='between(n,3,6)'
        format=rgb24,lutrgb=r=50:g=20:b=val/2,normalize
        histeq
        format=rgba,histeq=strength=0.1:intensity=0.5
        format=rgb24,histeq=antibanding=weak
        format=argb,histeq=antibanding=strong:strength=0.05
        format=bgra,histeq=strength=1:intensity=1:antibanding=1
        histeq=enable='gt(n,6)'
        scale=128:100:flags=neighbor,greyedge
        scale=128:100:flags=neighbor,greyedge=difford=0:sigma=0:minknorm=0
        scale=128:100:flags=neighbor,greyedge=difford=0:minknorm=5:sigma=2
        scale=128:100:flags=neighbor,greyedge=difford=2:minknorm=0:sigma=2
        scale=128:100:flags=neighbor,greyedge=difford=2:minknorm=3:sigma=0.5
        scale=128:100:flags=neighbor,greyedge=difford=1:minknorm=2:sigma=30:enable='gt(n,5)'
        ! greyedge=sigma=0
        """);

    [Fact]
    public void Morpho() => Run("""
        split[a][b];[b]crop=9:9,geq=lum='if(lt(hypot(X-4,Y-4),4),255,0)':cb='if(lt(hypot(X-2,Y-2),2),255,0)'[c];[a][c]morpho
        split[a][b];[b]crop=9:9,geq=lum='if(lt(hypot(X-4,Y-4),4),255,0)':cb=255[c];[a][c]morpho=dilate
        split[a][b];[b]crop=20:9,geq=lum='if(lt(X,3)+gt(X,9),255,0)':cb=255[c];[a][c]morpho=open
        split[a][b];[b]crop=20:9,geq=lum='if(lt(X,3)+gt(X,9),255,0)':cb=255[c];[a][c]morpho=close:planes=1
        split[a][b];[b]crop=20:19[c];[a][c]morpho=gradient
        split[a][b];[b]crop=20:19[c];[a][c]morpho=tophat:structure=first
        split[a][b];[b]crop=20:19[c];[a][c]morpho=blackhat
        format=yuv420p10le,split[a][b];[b]crop=20:19[c];[a][c]morpho=blackhat
        format=gbrap12le,split[a][b];[b]crop=20:19[c];[a][c]morpho=open:planes=15
        format=gbrp16le,split[a][b];[b]crop=20:19[c];[a][c]morpho=gradient
        split[a][b];[b]lut=0:0:0[c];[a][c]morpho
        split[a][b];[b]crop=30:2:0:0,lut=255:0:255[c];[a][c]morpho=dilate
        split[a][b];[b]crop=5:7[c];[a][c]morpho=erode:enable='lt(n,5)'
        scale=101:57:flags=neighbor,split[a][b];[b]scale=60:80:flags=neighbor[c];[a][c]morpho=dilate
        odd split[a][b];[b]crop=5:7[c];[a][c]morpho=eof_action=pass
        """);

    [Fact]
    public void GainMap() => Run("""
        flt setparams=color_trc=bt709:color_primaries=bt709,split[a][b];[b]setparams=color_trc=smpte2084:color_primaries=bt2020[c];[a][c]gainmap
        flt setparams=color_trc=smpte2084:color_primaries=bt2020,split[a][b];[b]setparams=color_trc=iec61966-2-1:color_primaries=smpte432[c];[a][c]gainmap=mode=luma:colorspace=alternate
        flt setparams=color_trc=arib-std-b67:color_primaries=bt2020,split[a][b];[b]setparams=color_trc=bt470m:color_primaries=bt709[c];[a][c]gainmap=mode=maxrgb:min=-3:max=1/2:gamma=2
        flt setparams=color_trc=linear:color_primaries=bt709,split[a][b];[b]setparams=color_trc=smpte428:color_primaries=bt709[c];[a][c]gainmap=alt_nits=600:gamma=1:base_offset=1/100
        flt setparams=color_trc=bt470bg:color_primaries=bt709,split[a][b];[b]setparams=color_trc=bt2020-10:color_primaries=bt2020[c];[a][c]gainmap=alt_nits=100:base_nits=700.5:min=-1
        flt setparams=color_trc=bt709:color_primaries=bt709,split[a][b];[a][b]gainmap
        ! flt split[a][b];[a][b]gainmap
        ! flt setparams=color_trc=bt709:color_primaries=bt709,split[a][b];[a][b]gainmap=min=3:max=2
        """);

    [Fact]
    public void GeneratedPatterns() => Run("""
        nullsink;smptebars=d=0.2
        nullsink;smptebars=s=101x57:d=0.1,format=yuv422p
        nullsink;smptehdbars=d=0.1
        nullsink;smptehdbars=s=333x217:d=0.1,format=yuv410p
        nullsink;smptehdbars=s=20x5:d=0.1,format=yuv411p
        nullsink;smptebars=s=3x2:d=0.1,format=yuv444p
        nullsink;pal75bars=d=0.1,format=yuv440p
        nullsink;pal100bars=d=0.1:s=99x33:r=30
        nullsink;allyuv=d=0.04
        nullsink;allyuv=d=0.04,format=gbrp
        nullsink;allrgb=d=0.04
        nullsink;colorspectrum=s=83x46:d=0.04
        nullsink;colorspectrum=s=83x46:d=0.04:type=white
        nullsink;colorspectrum=s=83x46:d=0.04:type=all
        nullsink;colorchart=d=0.1
        nullsink;colorchart=preset=skintones:patch_size=17x9:d=0.1
        nullsink;haldclutsrc=2:d=0.04,format=rgb24
        nullsink;haldclutsrc=3:d=0.04,format=argb
        nullsink;haldclutsrc=3:d=0.04,format=0rgb
        nullsink;haldclutsrc=3:d=0.04,format=bgr0
        nullsink;haldclutsrc=4:d=0.04,format=bgra64le
        nullsink;haldclutsrc=4:d=0.04,format=rgb48le
        nullsink;haldclutsrc=5:d=0.04,format=gbrap10le
        nullsink;haldclutsrc=d=0.04,format=gbrp14le
        nullsink;haldclutsrc=2:d=0.04,format=gbrap
        nullsink;zoneplate=s=160x90:d=0.3:ky=20:kt=30:kx2=100:kyt=7
        nullsink;zoneplate=s=161x91:d=0.3:kx=20:kxt=3:kxy=40:ky2=100:kt2=3:ku=100:kv=200:xo=13:yo=9:to=5:k0=11:precision=6
        nullsink;zoneplate=s=160x90:d=0.3:ky2=512:kx2=512,format=yuv444p9le
        nullsink;zoneplate=s=160x90:d=0.3:ky2=512:kx2=512:precision=16,format=yuv444p12le
        nullsink;zoneplate=s=160x90:d=0.3:ky2=512:kx2=512:precision=16,format=yuv444p16le
        nullsink;mptestsrc=m=3,trim=end_frame=32
        nullsink;mptestsrc=t=freq_luma:d=0.2
        nullsink;mptestsrc=t=dc_chroma:d=0.2
        nullsink;mptestsrc=t=ring2:d=0.6
        nullsink;mptestsrc=t=ring1:d=0.6:r=30
        nullsink;mptestsrc=t=amp_luma:d=0.2
        nullsink;mptestsrc=t=cbp:d=0.2
        nullsink;mptestsrc=t=mv:d=0.5
        p smptebars=d=0.1
        p smptehdbars=d=0.1:sar=4/3
        p zoneplate=s=16x16:d=0.1
        p mptestsrc=d=0.1
        p colorchart=d=0.1
        """);

    [Fact]
    public void GeneratedRamps() => Run("""
        nullsink;rgbtestsrc=s=83x46:d=0.04,format=rgba
        nullsink;rgbtestsrc=s=83x46:d=0.04:co=1,format=argb
        nullsink;rgbtestsrc=s=83x46:d=0.04,format=bgra
        nullsink;rgbtestsrc=s=83x46:d=0.04:co=1,format=abgr
        nullsink;rgbtestsrc=s=83x46:d=0.04,format=bgr24
        nullsink;rgbtestsrc=s=83x46:d=0.04:co=1,format=rgb24
        nullsink;rgbtestsrc=s=83x46:d=0.04,format=rgb48le
        nullsink;rgbtestsrc=s=83x46:d=0.04:co=1,format=bgr48le
        nullsink;rgbtestsrc=s=83x46:d=0.04,format=rgba64le
        nullsink;rgbtestsrc=s=83x46:d=0.04:co=1,format=bgra64le
        nullsink;rgbtestsrc=s=83x46:d=0.04,format=gbrp
        nullsink;rgbtestsrc=s=83x46:d=0.04:co=1,format=gbrp9le
        nullsink;rgbtestsrc=s=83x46:d=0.04,format=gbrp10le
        nullsink;rgbtestsrc=s=83x46:d=0.04:co=1,format=gbrp12le
        nullsink;rgbtestsrc=s=83x46:d=0.04,format=gbrp14le
        nullsink;rgbtestsrc=s=83x46:d=0.04:co=1,format=gbrp16le
        nullsink;rgbtestsrc=s=83x46:d=0.04,format=gbrap
        nullsink;rgbtestsrc=s=83x46:d=0.04:co=1,format=gbrap10le
        nullsink;rgbtestsrc=s=83x46:d=0.04,format=gbrap12le
        nullsink;rgbtestsrc=s=83x46:d=0.04:co=1,format=gbrap14le
        nullsink;rgbtestsrc=s=83x46:d=0.04,format=gbrap16le
        nullsink;rgbtestsrc=s=83x46:d=0.04:co=1,format=x2rgb10le
        nullsink;rgbtestsrc=s=83x46:d=0.04,format=x2bgr10le
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=yuv444p
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=yuvj444p
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=yuv444p9le
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=yuv444p10le
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=yuv444p12le
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=yuv444p14le
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=yuv444p16le
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=vyu444
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=yuva444p
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=yuva444p9le
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=yuva444p10le
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=yuva444p12le
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=yuva444p16le
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=yuv444p10msble
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=yuv444p12msble
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=ayuv
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=uyva
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=ayuv64le
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=vuya
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=vuyx
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=xv48le
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=xv30le
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=v30xle
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=xv36le
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=nv24
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=nv42
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=p410le
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=p412le
        nullsink;yuvtestsrc=s=83x46:d=0.04,format=p416le
        """);

    [Fact]
    public void GeneratedFractals() => Run("""
        nullsink;mandelbrot=s=96x64,trim=end_frame=6
        nullsink;mandelbrot=s=96x64:inner=period:outer=iteration_count,trim=end_frame=3
        nullsink;mandelbrot=s=97x65:inner=convergence:outer=outz,trim=end_frame=3
        nullsink;mandelbrot=s=96x64:inner=black:outer=white:maxiter=50,trim=end_frame=3
        nullsink;mandelbrot=s=64x48:morphamp=0.05:maxiter=500,trim=end_frame=4
        nullsink;mandelbrot=s=64x48:start_scale=1:end_scale=0.001:end_pts=5:bailout=3:maxiter=9000,trim=end_frame=8
        nullsink;mandelbrot=s=16x16:maxiter=5,trim=end_frame=2
        nullsink;sierpinski=s=160x90:seed=3,trim=end_frame=5
        nullsink;sierpinski=s=161x91:seed=30:type=triangle:jump=2,trim=end_frame=12
        nullsink;sierpinski=s=200x91:seed=7:jump=1,trim=end_frame=20
        nullsink;life=seed=5,trim=end_frame=6
        nullsink;life=s=101x57:seed=5:stitch=0:rule=B36/S23:ratio=0.3,trim=end_frame=12
        nullsink;life=s=101x57:seed=5:mold=10:life_color=red:death_color=blue:mold_color=yellow,trim=end_frame=25
        nullsink;life=s=101x57:seed=5:death_color=0x102030,trim=end_frame=4
        nullsink;life=s=2x1:seed=5,trim=end_frame=4
        nullsink;life=s=60x40:seed=9:rule=6152,trim=end_frame=9
        nullsink;life=s=60x40:seed=9:rule=s23/b3,trim=end_frame=4
        nullsink;life=f={logo}:s=300x200,trim=end_frame=4
        ! nullsink;life=rule=B3/X2
        ! nullsink;life=rule=12a
        nullsink;cellauto=seed=5,trim=end_frame=6
        nullsink;cellauto=s=61x20:seed=5:rule=30,trim=end_frame=40
        nullsink;cellauto=s=61x20:seed=5:rule=90:full=1:stitch=0,trim=end_frame=10
        nullsink;cellauto=s=61x20:seed=5:rule=18:scroll=0:ratio=0.1,trim=end_frame=40
        nullsink;cellauto=p='@@_x@yy@@__@@':rule=22,trim=end_frame=30
        nullsink;cellauto=p='@':rule=18:s=51x30,trim=end_frame=30
        ! nullsink;cellauto=p='@@@@@@':s=5x5
        nullsink;gradients=s=160x90:seed=2:c0=red:c1=blue,trim=end_frame=5
        nullsink;gradients=s=161x91:seed=2:c0=red:c1=blue:c2=white@0.3:n=3:type=radial:speed=0.5,trim=end_frame=5
        nullsink;gradients=s=161x91:c0=red:c1=blue:c2=white@0.3:c3=green:n=4:type=circular:x0=10:x1=30:y0=20:y1=60:speed=0.5,trim=end_frame=5
        nullsink;gradients=s=161x91:c0=red:c1=blue:c2=white@0.3:n=3:type=spiral:x0=10:x1=30:y0=20:y1=60:speed=0.5,trim=end_frame=5
        nullsink;gradients=s=161x91:c0=red:c1=blue:type=square:x0=10:x1=30:y0=20:y1=60:d=0.2
        nullsink;gradients=s=161x91:c0=red:c1=blue:type=square:x0=10:x1=30:y0=20:y1=60:d=0.2,format=rgba64le
        nullsink;gradients=s=161x91:c0=red:c1=blue:c2=0x445566:n=3:type=linear:x0=10:x1=30:y0=20:y1=60:d=0.2,format=rgba64le
        nullsink;gradients=s=161x91:c0=red:c1=blue:c2=0x445566:n=3:type=circular:x0=10:x1=30:y0=20:y1=60:d=0.2,format=gbrapf32le
        nullsink;gradients=s=61x31:c0=red:c1=blue:x0=10:x1=10:y0=20:y1=20:d=0.2
        nullsink;perlin=random_mode=ken,trim=end_frame=4
        nullsink;perlin=random_mode=seed:seed=5:s=101x57:octaves=4:persistence=0.6:xscale=5:yscale=3.3:tscale=7,trim=end_frame=4
        nullsink;perlin=random_mode=seed:seed=77:s=101x57:xscale=1000:yscale=3e10,trim=end_frame=2
        p mandelbrot=s=16x16,trim=end_frame=2
        p gradients=s=16x16:c0=red:c1=blue:d=0.1
        p life=s=16x16:seed=1,trim=end_frame=2
        """);

    [Fact]
    public void RuntimeCommands() => Run("""
        sendcmd=c='0.35¶amplify¶factor¶3;0.35¶amplify¶threshold¶11;0.35¶amplify¶tolerance¶1;0.35¶amplify¶low¶65534',amplify
        sendcmd=c='0.35¶amplify¶high¶65534;0.35¶amplify¶planes¶8',amplify
        sendcmd=c='0.35¶atadenoise¶0a¶0.113333;0.35¶atadenoise¶0b¶1.04;0.35¶atadenoise¶1a¶0.113333;0.35¶atadenoise¶1b¶1.04',atadenoise
        sendcmd=c='0.35¶atadenoise¶2a¶0.113333;0.35¶atadenoise¶2b¶1.04;0.35¶atadenoise¶3a¶0.113333;0.35¶atadenoise¶3b¶1.04',atadenoise
        sendcmd=c='0.35¶atadenoise¶p¶8;0.35¶atadenoise¶a¶1;0.35¶atadenoise¶0s¶32766;0.35¶atadenoise¶1s¶32766',atadenoise
        sendcmd=c='0.35¶atadenoise¶2s¶32766;0.35¶atadenoise¶3s¶32766',atadenoise
        sendcmd=c='0.35¶avgblur¶sizeX¶2;0.35¶avgblur¶planes¶14;0.35¶avgblur¶sizeY¶1',avgblur
        sendcmd=c='0.35¶backgroundkey¶threshold¶0.386667;0.35¶backgroundkey¶similarity¶0.4;0.35¶backgroundkey¶blend¶0.333333',backgroundkey
        sendcmd=c='0.35¶bbox¶min_val¶17',bbox
        sendcmd=c='0.35¶bilateral¶sigmaS¶1.1;0.35¶bilateral¶sigmaR¶0.4;0.35¶bilateral¶planes¶2',bilateral
        split[a][b];[b]vflip[c];[a]sendcmd=c='0.35¶blend¶c0_mode¶1;0.35¶blend¶c1_mode¶1;0.35¶blend¶c2_mode¶1;0.35¶blend¶c3_mode¶1'[d];[d][c]blend
        split[a][b];[b]vflip[c];[a]sendcmd=c='0.35¶blend¶all_mode¶1;0.35¶blend¶c0_expr¶A/2+B/3;0.35¶blend¶c1_expr¶A/2+B/3;0.35¶blend¶c2_expr¶A/2+B/3'[d];[d][c]blend
        split[a][b];[b]vflip[c];[a]sendcmd=c='0.35¶blend¶c3_expr¶A/2+B/3;0.35¶blend¶all_expr¶A/2+B/3;0.35¶blend¶c0_opacity¶0.666667;0.35¶blend¶c1_opacity¶0.666667'[d];[d][c]blend
        split[a][b];[b]vflip[c];[a]sendcmd=c='0.35¶blend¶c2_opacity¶0.666667;0.35¶blend¶c3_opacity¶0.666667;0.35¶blend¶all_opacity¶0.666667'[d];[d][c]blend
        sendcmd=c='0.35¶cas¶strength¶0.333333;0.35¶cas¶planes¶8',cas
        sendcmd=c='0.35¶chromahold¶color¶red;0.35¶chromahold¶similarity¶0.34;0.35¶chromahold¶blend¶0.333333;0.35¶chromahold¶yuv¶1',chromahold
        sendcmd=c='0.35¶chromakey¶color¶red;0.35¶chromakey¶similarity¶0.34;0.35¶chromakey¶blend¶0.333333;0.35¶chromakey¶yuv¶1',chromakey
        sendcmd=c='0.35¶chromanr¶thres¶31;0.35¶chromanr¶sizew¶6;0.35¶chromanr¶sizeh¶6;0.35¶chromanr¶stepw¶2',chromanr
        sendcmd=c='0.35¶chromanr¶steph¶2;0.35¶chromanr¶threy¶199;0.35¶chromanr¶threu¶199;0.35¶chromanr¶threv¶199',chromanr
        sendcmd=c='0.35¶chromanr¶distance¶1',chromanr
        sendcmd=c='0.35¶chromashift¶cbh¶1;0.35¶chromashift¶cbv¶1;0.35¶chromashift¶crh¶1;0.35¶chromashift¶crv¶1',chromashift
        sendcmd=c='0.35¶chromashift¶edge¶1',chromashift
        sendcmd=c='0.35¶colorbalance¶rs¶0.333333;0.35¶colorbalance¶gs¶0.333333;0.35¶colorbalance¶bs¶0.333333;0.35¶colorbalance¶rm¶0.333333',colorbalance
        sendcmd=c='0.35¶colorbalance¶gm¶0.333333;0.35¶colorbalance¶bm¶0.333333;0.35¶colorbalance¶rh¶0.333333;0.35¶colorbalance¶gh¶0.333333',colorbalance
        sendcmd=c='0.35¶colorbalance¶bh¶0.333333;0.35¶colorbalance¶pl¶1',colorbalance
        sendcmd=c='0.35¶colorchannelmixer¶rr¶1.33333;0.35¶colorchannelmixer¶rg¶0.666667;0.35¶colorchannelmixer¶rb¶0.666667;0.35¶colorchannelmixer¶ra¶0.666667',colorchannelmixer
        sendcmd=c='0.35¶colorchannelmixer¶gr¶0.666667;0.35¶colorchannelmixer¶gg¶1.33333;0.35¶colorchannelmixer¶gb¶0.666667;0.35¶colorchannelmixer¶ga¶0.666667',colorchannelmixer
        sendcmd=c='0.35¶colorchannelmixer¶br¶0.666667;0.35¶colorchannelmixer¶bg¶0.666667;0.35¶colorchannelmixer¶bb¶1.33333;0.35¶colorchannelmixer¶ba¶0.666667',colorchannelmixer
        sendcmd=c='0.35¶colorchannelmixer¶ar¶0.666667;0.35¶colorchannelmixer¶ag¶0.666667;0.35¶colorchannelmixer¶ab¶0.666667;0.35¶colorchannelmixer¶aa¶1.33333',colorchannelmixer
        sendcmd=c='0.35¶colorchannelmixer¶pc¶1;0.35¶colorchannelmixer¶pa¶0.333333',colorchannelmixer
        sendcmd=c='0.35¶colorcontrast¶rc¶0.333333;0.35¶colorcontrast¶gm¶0.333333;0.35¶colorcontrast¶by¶0.333333;0.35¶colorcontrast¶rcw¶0.333333',colorcontrast
        sendcmd=c='0.35¶colorcontrast¶gmw¶0.333333;0.35¶colorcontrast¶byw¶0.333333;0.35¶colorcontrast¶pl¶0.333333',colorcontrast
        sendcmd=c='0.35¶colorcorrect¶rl¶0.333333;0.35¶colorcorrect¶bl¶0.333333;0.35¶colorcorrect¶rh¶0.333333;0.35¶colorcorrect¶bh¶0.333333',colorcorrect
        sendcmd=c='0.35¶colorcorrect¶saturation¶1.66667;0.35¶colorcorrect¶analyze¶1',colorcorrect
        sendcmd=c='0.35¶colorize¶hue¶1;0.35¶colorize¶saturation¶0.666667;0.35¶colorize¶lightness¶0.666667;0.35¶colorize¶mix¶0.666667',colorize
        sendcmd=c='0.35¶colorkey¶color¶red;0.35¶colorkey¶similarity¶0.34;0.35¶colorkey¶blend¶0.333333',colorkey
        sendcmd=c='0.35¶colorhold¶color¶red;0.35¶colorhold¶similarity¶0.34;0.35¶colorhold¶blend¶0.333333',colorhold
        sendcmd=c='0.35¶colorlevels¶rimin¶0.333333;0.35¶colorlevels¶gimin¶0.333333;0.35¶colorlevels¶bimin¶0.333333;0.35¶colorlevels¶aimin¶0.333333',colorlevels
        sendcmd=c='0.35¶colorlevels¶rimax¶0.333333;0.35¶colorlevels¶gimax¶0.333333;0.35¶colorlevels¶bimax¶0.333333;0.35¶colorlevels¶aimax¶0.333333',colorlevels
        sendcmd=c='0.35¶colorlevels¶romin¶0.333333;0.35¶colorlevels¶gomin¶0.333333;0.35¶colorlevels¶bomin¶0.333333;0.35¶colorlevels¶aomin¶0.333333',colorlevels
        sendcmd=c='0.35¶colorlevels¶romax¶0.666667;0.35¶colorlevels¶gomax¶0.666667;0.35¶colorlevels¶bomax¶0.666667;0.35¶colorlevels¶aomax¶0.666667',colorlevels
        sendcmd=c='0.35¶colorlevels¶preserve¶1',colorlevels
        sendcmd=c='0.35¶colortemperature¶temperature¶6501;0.35¶colortemperature¶mix¶0.666667;0.35¶colortemperature¶pl¶0.333333',colortemperature
        sendcmd=c='0.35¶crop¶out_w¶50;0.35¶crop¶out_h¶50;0.35¶crop¶x¶50;0.35¶crop¶y¶50',crop
        sendcmd=c='0.35¶cropdetect¶limit¶1.09412',cropdetect
        sendcmd=c='0.35¶datascope¶x¶1;0.35¶datascope¶y¶1;0.35¶datascope¶mode¶1;0.35¶datascope¶axis¶1',datascope
        sendcmd=c='0.35¶datascope¶opacity¶0.833333;0.35¶datascope¶format¶1;0.35¶datascope¶components¶14',datascope
        sendcmd=c='0.35¶dblur¶angle¶46;0.35¶dblur¶radius¶6;0.35¶dblur¶planes¶14',dblur
        sendcmd=c='0.35¶deband¶1thr¶0.18;0.35¶deband¶2thr¶0.18;0.35¶deband¶3thr¶0.18;0.35¶deband¶4thr¶0.18',deband
        sendcmd=c='0.35¶deband¶range¶17;0.35¶deband¶direction¶5.28319;0.35¶deband¶blur¶0;0.35¶deband¶coupling¶1',deband
        sendcmd=c='0.35¶deblock¶filter¶0;0.35¶deblock¶block¶9;0.35¶deblock¶alpha¶0.398667;0.35¶deblock¶beta¶0.366667',deblock
        sendcmd=c='0.35¶deblock¶gamma¶0.366667;0.35¶deblock¶delta¶0.366667;0.35¶deblock¶planes¶14',deblock
        sendcmd=c='0.35¶deflate¶threshold0¶65534;0.35¶deflate¶threshold1¶65534;0.35¶deflate¶threshold2¶65534;0.35¶deflate¶threshold3¶65534',deflate
        sendcmd=c='0.35¶despill¶type¶1;0.35¶despill¶mix¶0.666667;0.35¶despill¶expand¶0.333333;0.35¶despill¶red¶1',despill
        sendcmd=c='0.35¶despill¶green¶0;0.35¶despill¶blue¶1;0.35¶despill¶brightness¶1;0.35¶despill¶alpha¶1',despill
        sendcmd=c='0.35¶dilation¶coordinates¶254;0.35¶dilation¶threshold0¶65534;0.35¶dilation¶threshold1¶65534;0.35¶dilation¶threshold2¶65534',dilation
        sendcmd=c='0.35¶dilation¶threshold3¶65534',dilation
        sendcmd=c='0.35¶drawbox¶x¶30;0.35¶drawbox¶y¶30;0.35¶drawbox¶width¶30;0.35¶drawbox¶height¶30',drawbox
        sendcmd=c='0.35¶drawbox¶color¶30;0.35¶drawbox¶thickness¶30;0.35¶drawbox¶replace¶1',drawbox
        sendcmd=c='0.35¶drawgrid¶x¶30;0.35¶drawgrid¶y¶30;0.35¶drawgrid¶width¶30;0.35¶drawgrid¶height¶30',drawgrid
        sendcmd=c='0.35¶drawgrid¶color¶30;0.35¶drawgrid¶thickness¶30;0.35¶drawgrid¶replace¶1',drawgrid
        sendcmd=c='0.35¶eq¶contrast¶0.7;0.35¶eq¶brightness¶0.7;0.35¶eq¶saturation¶0.7;0.35¶eq¶gamma¶0.7',eq
        sendcmd=c='0.35¶eq¶gamma_r¶0.7;0.35¶eq¶gamma_g¶0.7;0.35¶eq¶gamma_b¶0.7;0.35¶eq¶gamma_weight¶0.7',eq
        sendcmd=c='0.35¶erosion¶coordinates¶254;0.35¶erosion¶threshold0¶65534;0.35¶erosion¶threshold1¶65534;0.35¶erosion¶threshold2¶65534',erosion
        sendcmd=c='0.35¶erosion¶threshold3¶65534',erosion
        sendcmd=c='0.35¶estdif¶mode¶0;0.35¶estdif¶parity¶0;0.35¶estdif¶deint¶1;0.35¶estdif¶rslope¶2',estdif
        sendcmd=c='0.35¶estdif¶redge¶3;0.35¶estdif¶ecost¶3;0.35¶estdif¶mcost¶2;0.35¶estdif¶dcost¶2',estdif
        sendcmd=c='0.35¶estdif¶interp¶0',estdif
        ~ sendcmd=c='0.35¶fftdnoiz¶sigma¶2;0.35¶fftdnoiz¶amount¶0.67;0.35¶fftdnoiz¶planes¶8',fftdnoiz
        sendcmd=c='0.35¶fillborders¶left¶1;0.35¶fillborders¶right¶1;0.35¶fillborders¶top¶1;0.35¶fillborders¶bottom¶1',fillborders
        sendcmd=c='0.35¶fillborders¶mode¶1;0.35¶fillborders¶color¶red',fillborders
        sendcmd=c='0.35¶gblur¶sigma¶1.5;0.35¶gblur¶steps¶2;0.35¶gblur¶planes¶14;0.35¶gblur¶sigmaV¶0',gblur
        split[a][b];[b]vflip[c];[a]sendcmd=c='0.35¶guided¶radius¶4;0.35¶guided¶eps¶0.34;0.35¶guided¶mode¶1;0.35¶guided¶sub¶5'[d];[d][c]guided=guidance=on
        split[a][b];[b]vflip[c];[a]sendcmd=c='0.35¶guided¶planes¶2'[d];[d][c]guided=guidance=on
        sendcmd=c='0.35¶hqdn3d¶luma_spatial¶1;0.35¶hqdn3d¶chroma_spatial¶1;0.35¶hqdn3d¶luma_tmp¶1;0.35¶hqdn3d¶chroma_tmp¶1',hqdn3d
        sendcmd=c='0.35¶hsvhold¶hue¶1;0.35¶hsvhold¶sat¶0.333333;0.35¶hsvhold¶val¶0.333333;0.35¶hsvhold¶similarity¶0.34',hsvhold
        sendcmd=c='0.35¶hsvhold¶blend¶0.333333',hsvhold
        sendcmd=c='0.35¶hsvkey¶hue¶1;0.35¶hsvkey¶sat¶0.333333;0.35¶hsvkey¶val¶0.333333;0.35¶hsvkey¶similarity¶0.34',hsvkey
        sendcmd=c='0.35¶hsvkey¶blend¶0.333333',hsvkey
        sendcmd=c='0.35¶hue¶h¶0.5;0.35¶hue¶s¶0.5;0.35¶hue¶H¶0.5;0.35¶hue¶b¶0.5',hue
        sendcmd=c='0.35¶huesaturation¶hue¶1;0.35¶huesaturation¶saturation¶0.333333;0.35¶huesaturation¶intensity¶0.333333;0.35¶huesaturation¶colors¶1',huesaturation
        sendcmd=c='0.35¶huesaturation¶strength¶2;0.35¶huesaturation¶rw¶0.555333;0.35¶huesaturation¶gw¶0.556;0.35¶huesaturation¶bw¶0.555333',huesaturation
        sendcmd=c='0.35¶huesaturation¶lightness¶1',huesaturation
        sendcmd=c='0.35¶il¶luma_mode¶1;0.35¶il¶chroma_mode¶1;0.35¶il¶alpha_mode¶1;0.35¶il¶luma_swap¶1',il
        sendcmd=c='0.35¶il¶chroma_swap¶1;0.35¶il¶alpha_swap¶1',il
        sendcmd=c='0.35¶inflate¶threshold0¶65534;0.35¶inflate¶threshold1¶65534;0.35¶inflate¶threshold2¶65534;0.35¶inflate¶threshold3¶65534',inflate
        sendcmd=c='0.35¶lagfun¶decay¶0.966667;0.35¶lagfun¶planes¶14',lagfun
        sendcmd=c='0.35¶lenscorrection¶cx¶0.666667;0.35¶lenscorrection¶cy¶0.666667;0.35¶lenscorrection¶k1¶0.333333;0.35¶lenscorrection¶k2¶0.333333',lenscorrection
        sendcmd=c='0.35¶lenscorrection¶i¶1;0.35¶lenscorrection¶fc¶red',lenscorrection
        split[a][b];[b]vflip[c];[a]sendcmd=c='0.35¶limitdiff¶threshold¶0.335948;0.35¶limitdiff¶elasticity¶3;0.35¶limitdiff¶planes¶14'[d];[d][c]limitdiff
        sendcmd=c='0.35¶limiter¶min¶-1;0.35¶limiter¶max¶-1;0.35¶limiter¶planes¶14',limiter
        sendcmd=c='0.35¶lumakey¶threshold¶0.333333;0.35¶lumakey¶tolerance¶0.34;0.35¶lumakey¶softness¶0.333333',lumakey
        sendcmd=c='0.35¶lut¶c0¶val+10;0.35¶lut¶c1¶val+10;0.35¶lut¶c2¶val+10;0.35¶lut¶c3¶val+10',lut
        split[a][b];[b]vflip[c];[a]sendcmd=c='0.35¶lut2¶c0¶x/2+y/3;0.35¶lut2¶c1¶x/2+y/3;0.35¶lut2¶c2¶x/2+y/3;0.35¶lut2¶c3¶x/2+y/3'[d];[d][c]lut2
        sendcmd=c='0.35¶lutrgb¶c0¶val+10;0.35¶lutrgb¶c1¶val+10;0.35¶lutrgb¶c2¶val+10;0.35¶lutrgb¶c3¶val+10',lutrgb
        sendcmd=c='0.35¶lutyuv¶c0¶val+10;0.35¶lutyuv¶c1¶val+10;0.35¶lutyuv¶c2¶val+10;0.35¶lutyuv¶c3¶val+10',lutyuv
        split=3[a][b][x];[b]vflip[c];[x]hflip[y];[a]sendcmd=c='0.35¶maskedclamp¶undershoot¶1;0.35¶maskedclamp¶overshoot¶1;0.35¶maskedclamp¶planes¶14'[d];[d][c][y]maskedclamp
        split=3[a][b][x];[b]vflip[c];[x]hflip[y];[a]sendcmd=c='0.35¶maskedmax¶planes¶14'[d];[d][c][y]maskedmax
        split=3[a][b][x];[b]vflip[c];[x]hflip[y];[a]sendcmd=c='0.35¶maskedmerge¶planes¶14'[d];[d][c][y]maskedmerge
        split=3[a][b][x];[b]vflip[c];[x]hflip[y];[a]sendcmd=c='0.35¶maskedmin¶planes¶14'[d];[d][c][y]maskedmin
        split[a][b];[b]vflip[c];[a]sendcmd=c='0.35¶maskedthreshold¶threshold¶2;0.35¶maskedthreshold¶planes¶14'[d];[d][c]maskedthreshold
        sendcmd=c='0.35¶maskfun¶low¶11;0.35¶maskfun¶high¶11;0.35¶maskfun¶planes¶14',maskfun
        sendcmd=c='0.35¶maskfun¶sum¶11',maskfun
        sendcmd=c='0.35¶median¶radius¶2;0.35¶median¶planes¶14;0.35¶median¶radiusV¶1;0.35¶median¶percentile¶0.666667',median
        split[a][b];[b]vflip[c];[a]sendcmd=c='0.35¶mix¶scale¶1;0.35¶mix¶planes¶14'[d];[d][c]mix
        sendcmd=c='0.35¶monochrome¶cb¶0.333333;0.35¶monochrome¶cr¶0.333333;0.35¶monochrome¶size¶2;0.35¶monochrome¶high¶0.333333',monochrome
        split[a][b];[b]vflip[c];[a]sendcmd=c='0.35¶morpho¶mode¶1;0.35¶morpho¶planes¶8;0.35¶morpho¶structure¶0'[d];[d][c]morpho
        sendcmd=c='0.35¶negate¶components¶16;0.35¶negate¶negate_alpha¶1',negate
        sendcmd=c='0.35¶normalize¶blackpt¶red;0.35¶normalize¶whitept¶red;0.35¶normalize¶independence¶0.666667;0.35¶normalize¶strength¶0.666667',normalize
        sendcmd=c='0.35¶oscilloscope¶x¶0.666667;0.35¶oscilloscope¶y¶0.666667;0.35¶oscilloscope¶s¶0.866667;0.35¶oscilloscope¶t¶0.666667',oscilloscope
        sendcmd=c='0.35¶oscilloscope¶o¶0.866667;0.35¶oscilloscope¶tx¶0.666667;0.35¶oscilloscope¶ty¶0.933333;0.35¶oscilloscope¶tw¶0.866667',oscilloscope
        sendcmd=c='0.35¶oscilloscope¶th¶0.533333;0.35¶oscilloscope¶c¶8;0.35¶oscilloscope¶g¶0;0.35¶oscilloscope¶st¶0',oscilloscope
        sendcmd=c='0.35¶oscilloscope¶sc¶0',oscilloscope
        split[a][b];[b]vflip[c];[a]sendcmd=c='0.35¶overlay¶x¶20;0.35¶overlay¶y¶20'[d];[d][c]overlay
        sendcmd=c='0.35¶phase¶mode¶0',phase
        sendcmd=c='0.35¶pixelize¶width¶17;0.35¶pixelize¶height¶17;0.35¶pixelize¶mode¶1;0.35¶pixelize¶planes¶14',pixelize
        sendcmd=c='0.35¶pseudocolor¶c0¶1;0.35¶pseudocolor¶c1¶1;0.35¶pseudocolor¶c2¶1;0.35¶pseudocolor¶c3¶1',pseudocolor
        sendcmd=c='0.35¶pseudocolor¶index¶1;0.35¶pseudocolor¶preset¶0;0.35¶pseudocolor¶opacity¶0.666667',pseudocolor
        sendcmd=c='0.35¶rgbashift¶rh¶1;0.35¶rgbashift¶rv¶1;0.35¶rgbashift¶gh¶1;0.35¶rgbashift¶gv¶1',rgbashift
        sendcmd=c='0.35¶rgbashift¶bh¶1;0.35¶rgbashift¶bv¶1;0.35¶rgbashift¶ah¶1;0.35¶rgbashift¶av¶1',rgbashift
        sendcmd=c='0.35¶rgbashift¶edge¶1',rgbashift
        sendcmd=c='0.35¶rotate¶angle¶0.3',rotate
        sendcmd=c='0.35¶scale¶w¶100;0.35¶scale¶h¶100',scale
        sendcmd=c='0.35¶scroll¶horizontal¶0.333333;0.35¶scroll¶vertical¶0.333333',scroll
        sendcmd=c='0.35¶shear¶shx¶0.666667;0.35¶shear¶shy¶0.666667;0.35¶shear¶fillcolor¶1;0.35¶shear¶interp¶0',shear
        sendcmd=c='0.35¶spp¶quality¶4',spp
        sendcmd=c='0.35¶swaprect¶w¶1;0.35¶swaprect¶h¶1;0.35¶swaprect¶x1¶1;0.35¶swaprect¶y1¶1',swaprect
        sendcmd=c='0.35¶swaprect¶x2¶1;0.35¶swaprect¶y2¶1',swaprect
        sendcmd=c='0.35¶tblend¶c0_mode¶1;0.35¶tblend¶c1_mode¶1;0.35¶tblend¶c2_mode¶1;0.35¶tblend¶c3_mode¶1',tblend
        sendcmd=c='0.35¶tblend¶all_mode¶1;0.35¶tblend¶c0_expr¶A/2+B/3;0.35¶tblend¶c1_expr¶A/2+B/3;0.35¶tblend¶c2_expr¶A/2+B/3',tblend
        sendcmd=c='0.35¶tblend¶c3_expr¶A/2+B/3;0.35¶tblend¶all_expr¶A/2+B/3;0.35¶tblend¶c0_opacity¶0.666667;0.35¶tblend¶c1_opacity¶0.666667',tblend
        sendcmd=c='0.35¶tblend¶c2_opacity¶0.666667;0.35¶tblend¶c3_opacity¶0.666667;0.35¶tblend¶all_opacity¶0.666667',tblend
        sendcmd=c='0.35¶threshold¶planes¶14',split=4[a][b][c][d];[b]hflip[e];[a][e][c][d]threshold
        sendcmd=c='0.35¶tlut2¶c0¶x/2+y/3;0.35¶tlut2¶c1¶x/2+y/3;0.35¶tlut2¶c2¶x/2+y/3;0.35¶tlut2¶c3¶x/2+y/3',tlut2
        sendcmd=c='0.35¶tmedian¶planes¶14;0.35¶tmedian¶percentile¶0.666667',tmedian
        sendcmd=c='0.35¶tmix¶scale¶1;0.35¶tmix¶planes¶14',tmix
        split[a][b];[b]vflip[c];[a]sendcmd=c='0.35¶varblur¶min_r¶1;0.35¶varblur¶max_r¶9;0.35¶varblur¶planes¶14'[d];[d][c]varblur
        sendcmd=c='0.35¶vectorscope¶intensity¶0.336;0.35¶vectorscope¶envelope¶1;0.35¶vectorscope¶opacity¶0.833333;0.35¶vectorscope¶flags¶1',vectorscope
        sendcmd=c='0.35¶vectorscope¶bgopacity¶0.533333;0.35¶vectorscope¶tint0¶0.333333;0.35¶vectorscope¶tint1¶0.333333',vectorscope
        sendcmd=c='0.35¶vibrance¶intensity¶0.666667;0.35¶vibrance¶rbal¶2;0.35¶vibrance¶gbal¶2;0.35¶vibrance¶bbal¶2',vibrance
        sendcmd=c='0.35¶vibrance¶rlum¶0.475104;0.35¶vibrance¶glum¶0.810105;0.35¶vibrance¶blum¶0.381457;0.35¶vibrance¶alternate¶1',vibrance
        sendcmd=c='0.35¶w3fdif¶filter¶0;0.35¶w3fdif¶mode¶0;0.35¶w3fdif¶parity¶0;0.35¶w3fdif¶deint¶1',w3fdif
        sendcmd=c='0.35¶waveform¶intensity¶0.36;0.35¶waveform¶envelope¶1;0.35¶waveform¶opacity¶0.833333;0.35¶waveform¶flags¶2',waveform
        sendcmd=c='0.35¶waveform¶bgopacity¶0.833333;0.35¶waveform¶tint0¶0.333333;0.35¶waveform¶tint1¶0.333333',waveform
        sendcmd=c='0.35¶yaepblur¶radius¶4;0.35¶yaepblur¶planes¶2;0.35¶yaepblur¶sigma¶129',yaepblur
        split=3[a][b][x];[b]gblur=9[c];[x]hflip,gblur=5[y];[a]sendcmd=c='0.35¶displace¶edge¶wrap'[d];[d][c][y]displace
        split=3[a][b][x];[b]vflip[c];[x]hflip[y];[a]sendcmd=c='0.35¶xmedian¶planes¶1;0.35¶xmedian¶percentile¶0.9'[d];[d][c][y]xmedian=3
        [in]sendcmd=c='0.35¶haldclut¶interp¶nearest;0.55¶haldclut¶clut¶0'[a];haldclutsrc=4,trim=end_frame=1,format=rgb24,negate[b];[a]format=rgb24[c];[c][b]haldclut
        scale=800:600,sendcmd=c='0.35¶pixscope¶x¶0.1;0.35¶pixscope¶y¶0.9;0.35¶pixscope¶w¶11;0.45¶pixscope¶wx¶0.2;0.45¶pixscope¶o¶0.9',pixscope
        flt sendcmd=c='0.35¶exposure¶exposure¶1;0.35¶exposure¶black¶0.1',exposure
        flt split[a][b];[b]vflip[c];[a]sendcmd=c='0.35¶multiply¶scale¶0.5;0.35¶multiply¶offset¶0.1;0.5¶multiply¶planes¶2'[d];[d][c]multiply
        sendcmd=c='0.35¶curves¶red¶0/0.5|1/1;0.45¶curves¶master¶0/1|1/0;0.55¶curves¶interp¶pchip',format=rgb24,curves=r=0/0.2¶1/1:all=0/0¶0.5/0.2¶1/1
        sendcmd=c='0.35¶curves¶preset¶vintage;0.45¶curves¶all¶0/0.5|1/1;0.55¶curves¶preset¶lighter;0.65¶curves¶b¶0/1',format=rgb24,curves
        sendcmd=c='0.35¶lut3d¶interp¶nearest;0.55¶lut3d¶interp¶prism',format=rgb24,lut3d
        sendcmd=c='0.35¶lut1d¶interp¶nearest;0.55¶lut1d¶interp¶spline',format=rgb24,lut1d
        sendcmd=c='0.35¶crop¶w¶100;0.45¶crop¶h¶20;0.55¶crop¶x¶n*2;0.65¶crop¶w¶900;0.75¶crop¶y¶3;0.85¶crop¶keep_aspect¶1',crop=60:50,scale=160:120
        sendcmd=c='0.35¶scale¶w¶100;0.45¶scale¶height¶20;0.55¶scale¶w¶-1;0.65¶scale¶h¶-1;0.75¶scale¶width¶ih*2;0.85¶scale¶w¶nan',scale=60:50,scale=160:120
        sendcmd=c='0.35¶scale¶w¶100+n;0.45¶scale¶height¶t*100;0.55¶scale¶flags¶neighbor',scale=60:50:eval=frame,scale=160:120
        sendcmd=c='0.35¶rotate¶a¶n/9;0.55¶rotate¶angle¶-t;0.65¶rotate¶c¶red;0.75¶rotate¶a¶rotw(1)',rotate=0.3
        sendcmd=c='0.35¶hue¶h¶40;0.45¶hue¶s¶2;0.55¶hue¶H¶1;0.65¶hue¶b¶2;0.75¶hue¶h¶n*20;0.85¶hue¶s¶q',hue
        sendcmd=c='0.35¶hue¶s¶2*t;0.45¶hue¶h¶90;0.55¶hue¶b¶-t',hue=H=2
        sendcmd=c='0.35¶eq¶contrast¶1.4;0.45¶eq¶gamma_r¶2;0.55¶eq¶brightness¶t;0.65¶eq¶gamma_weight¶0.3;0.75¶eq¶eval¶frame;0.85¶eq¶saturation¶x',eq
        sendcmd=c='0.35¶eq¶contrast¶1.4;0.45¶eq¶gamma_r¶t*4;0.55¶eq¶brightness¶t/2;0.65¶eq¶gamma_weight¶0.3',eq=eval=frame:gamma=1.2
        split[a][b];[b]scale=40:30[c];[a]sendcmd=c='0.35¶overlay¶x¶50;0.45¶overlay¶y¶n*5;0.55¶overlay¶x¶y+3;0.75¶overlay¶x¶z'[d];[d][c]overlay=5:6
        split[a][b];[b]scale=40:30[c];[a]sendcmd=c='0.35¶overlay¶x¶50;0.45¶overlay¶y¶W-w-9;0.55¶overlay¶x¶y+3;0.75¶overlay¶format¶rgb'[d];[d][c]overlay=5:6:eval=init
        sendcmd=c='0.35¶drawbox¶x¶iw/2;0.45¶drawbox¶color¶invert;0.55¶drawbox¶t¶fill;0.65¶drawbox¶w¶nan;0.75¶drawbox¶color¶nocolour;0.85¶drawbox¶replace¶1',drawbox=5:6:40:50:red@0.5
        sendcmd=c='0.35¶drawgrid¶x¶7;0.45¶drawgrid¶w¶30;0.55¶drawgrid¶c¶blue@0.3;0.65¶drawgrid¶t¶3',drawgrid=w=20:h=30:c=white@0.4
        sendcmd=c='0.35¶deband¶coupling¶1;0.45¶deband¶1thr¶0.2;0.55¶deband¶range¶5',deband=r=20
        format=yuv444p,sendcmd=c='0.35¶deband¶coupling¶1;0.45¶deband¶1thr¶0.2;0.55¶deband¶blur¶0;0.65¶deband¶range¶5',deband=r=20
        sendcmd=c='0.35¶guided¶sub¶3;0.45¶guided¶radius¶7;0.55¶guided¶eps¶0.2',guided
        sendcmd=c='0.35¶guided¶radius¶9;0.45¶guided¶sub¶2;0.55¶guided¶planes¶6',guided=mode=fast:sub=4
        split[a][b];[b]vflip[c];[a]sendcmd=c='0.35¶blend¶all_mode¶multiply;0.45¶blend¶all_mode¶-1;0.55¶blend¶c1_mode¶screen;0.65¶blend¶all_opacity¶0.4;0.75¶blend¶all_opacity¶1;0.85¶blend¶all_expr¶A;0.95¶blend¶all_expr¶B'[d];[d][c]blend
        sendcmd=c='0.35¶median¶radius¶30;0.45¶median¶planes¶7;0.55¶median¶radius¶2;0.65¶median¶radiusV¶4;0.75¶median¶percentile¶0.9',median=planes=1
        sendcmd=c='0.35¶avgblur¶sizeX¶300;0.45¶avgblur¶sizeY¶5;0.55¶avgblur¶sizeX¶2;0.65¶avgblur¶sizeY¶0',avgblur
        sendcmd=c='0.35¶maskfun¶planes¶1;0.45¶maskfun¶sum¶50;0.65¶maskfun¶low¶90',maskfun=100:200
        sendcmd=c='0.35¶gblur¶sigma¶4;0.45¶gblur¶sigmaV¶1;0.55¶gblur¶steps¶3;0.65¶gblur¶sigmaV¶-1',gblur
        sendcmd=c='0.35¶negate¶components¶y;0.45¶negate¶components¶r;0.55¶negate¶components¶u+v',negate
        sendcmd=c='0.35¶pseudocolor¶c0¶val/2;0.45¶pseudocolor¶index¶9;0.55¶pseudocolor¶preset¶turbo;0.65¶pseudocolor¶index¶1',pseudocolor
        sendcmd=c='0.35¶tmix¶weights¶1|5|2;0.55¶tmix¶scale¶0.2',tmix=3
        sendcmd=c='0.35¶atadenoise¶0a¶0.1;0.45¶atadenoise¶a¶s;0.55¶atadenoise¶0s¶3',atadenoise
        sendcmd=c='0.35¶cropdetect¶limit¶0.3;0.55¶cropdetect¶limit¶90',cropdetect,metadata=print:file=-
        nullsink;color=red:s=64x48,sendcmd=c='0.35¶color¶c¶blue;0.65¶color¶color¶white@0.5;0.85¶color¶s¶20x20',trim=end_frame=25
        nullsink;gradients=s=64x48:c0=red:c1=blue:x0=0:y0=0:x1=50:y1=40:speed=0.1,sendcmd=c='0.35¶gradients¶speed¶0.4',trim=end_frame=25
        nullsink;zoneplate=s=64x48,sendcmd=c='0.35¶zoneplate¶kx¶9;0.55¶zoneplate¶kt¶4;0.65¶zoneplate¶t0¶9',trim=end_frame=25
        crop=w='100':h=80,sendcmd=c='0.55¶crop¶w¶50',scale=iw/2:ih*2,scale=160:120
        crop=w='100':h=80,sendcmd=c='0.55¶crop¶w¶50',scale=iw/2:ih*2:eval=frame,scale=160:120
        ! scale=ow:20
        ! scale=20:oh
        ! scale=20+n:20
        """);

    [Fact]
    public void PixelArt() => Run("""
        hqx=2
        hqx=3
        hqx
        hqx=4
        odd hqx=2
        odd hqx=3
        odd hqx=4
        crop=2:2,hqx
        crop=2:2:20:20,format=bgra,crop=1:1,hqx=4
        xbr=2
        xbr=3
        xbr=4
        odd xbr=2
        odd xbr=3
        odd xbr=4
        crop=2:2:20:20,format=bgr0,crop=1:2:exact=1,xbr=4
        super2xsai
        format=rgb24,super2xsai
        format=rgb565le,super2xsai
        format=bgr565be,super2xsai
        format=rgb555be,super2xsai
        format=bgr555le,super2xsai
        odd format=bgra,super2xsai
        odd format=bgr24,super2xsai
        format=rgba,crop=1:1:exact=1,super2xsai
        format=rgba,crop=2:3:exact=1,super2xsai
        """);

    [Fact]
    public void LatticePal() => Run("""
        latticepal
        latticepal=dither=none
        latticepal=dither=bayer
        latticepal=dither=blue_noise
        latticepal=refine=full:max_colors=30
        latticepal=refine=residual:max_colors=30
        latticepal=refine=batched:max_colors=30
        latticepal=refine=residual:max_colors=20:dither=bayer
        latticepal=refine=full:max_colors=20:dither=none
        latticepal=density=60:dither=none:max_colors=256
        latticepal=density=255:dither=none:max_colors=16
        latticepal=density=1
        latticepal=density=2:dither=blue_noise
        latticepal=alpha=1
        format=rgba,geq=r=X:g=Y:b=N*9:a=X+Y,latticepal=alpha=1
        format=argb,geq=r=X:g=Y:b=N*9:a=X+Y,latticepal=alpha=1:refine=full:max_colors=60
        format=abgr,geq=r=X:g=Y:b=N*9:a=X+Y,latticepal=alpha=1:refine=residual:max_colors=60:dither=blue_noise
        format=bgra,geq=r=X:g=Y:b=N*9:a=X+Y,latticepal=alpha=1:refine=batched:max_colors=100:dither=bayer
        odd latticepal
        odd format=bgr24,latticepal=refine=batched:density=40
        format=0bgr,latticepal=max_colors=2
        ! latticepal=density=65:alpha=1
        """);

    [Fact]
    public void MotionFilters() => Run("""
        mestimate=method=esa,codecview=mv_type=fp+bp
        minterpolate=fps=25:me=esa
        minterpolate=fps=25:me=esa:me_mode=bidir:mb_size=8
        mestimate=method=tss,codecview=mv_type=fp+bp
        minterpolate=fps=25:me=tss
        minterpolate=fps=25:me=tss:me_mode=bidir:mb_size=8
        mestimate=method=tdls,codecview=mv_type=fp+bp
        minterpolate=fps=25:me=tdls
        minterpolate=fps=25:me=tdls:me_mode=bidir:mb_size=8
        mestimate=method=ntss,codecview=mv_type=fp+bp
        minterpolate=fps=25:me=ntss
        minterpolate=fps=25:me=ntss:me_mode=bidir:mb_size=8
        mestimate=method=fss,codecview=mv_type=fp+bp
        minterpolate=fps=25:me=fss
        minterpolate=fps=25:me=fss:me_mode=bidir:mb_size=8
        mestimate=method=ds,codecview=mv_type=fp+bp
        minterpolate=fps=25:me=ds
        minterpolate=fps=25:me=ds:me_mode=bidir:mb_size=8
        mestimate=method=hexbs,codecview=mv_type=fp+bp
        minterpolate=fps=25:me=hexbs
        minterpolate=fps=25:me=hexbs:me_mode=bidir:mb_size=8
        mestimate=method=epzs,codecview=mv_type=fp+bp
        minterpolate=fps=25:me=epzs
        minterpolate=fps=25:me=epzs:me_mode=bidir:mb_size=8
        mestimate=method=umh,codecview=mv_type=fp+bp
        minterpolate=fps=25:me=umh
        minterpolate=fps=25:me=umh:me_mode=bidir:mb_size=8
        odd mestimate=method=epzs:mb_size=8:search_param=16,codecview=mv_type=bp
        mestimate=method=esa:mb_size=32,codecview=mv_type=fp:frame_type=if+bf
        mestimate=method=esa:mb_size=32,codecview=mv=pf+bf+bb
        P mestimate=method=ds
        ! mestimate=mb_size=200
        codecview=qp=1
        qp=17,codecview=qp=1
        qp=x+y*3,codecview=qp=1:block=1
        minterpolate=mi_mode=dup
        minterpolate=mi_mode=blend:fps=24000/1001
        odd minterpolate=mi_mode=blend:fps=33
        odd minterpolate=fps=33:mb_size=8
        minterpolate=fps=20:mc_mode=aobmc
        minterpolate=fps=20:mc_mode=aobmc:vsbmc=1:mb_size=8
        minterpolate=fps=20:vsbmc=1
        minterpolate=fps=20:vsbmc=1:mb_size=4:me=ds:search_param=8
        minterpolate=fps=20:vsbmc=1:mb_size=8:mc_mode=aobmc:me=umh:me_mode=bidir
        minterpolate=fps=20:scd=none
        minterpolate=fps=20:scd_threshold=0.1
        format=yuva444p,minterpolate=fps=20
        format=gray,minterpolate=fps=20
        odd format=yuv410p,minterpolate=fps=20:mb_size=8
        minterpolate=fps=4
        ! crop=16:16:0:0,minterpolate
        select='not(mod(n\,3))',minterpolate=fps=30
        rotate=a=0.03*sin(n):c=gray,deshake
        rotate=a=0.03*sin(n):c=gray,deshake=edge=blank
        rotate=a=0.03*sin(n):c=gray,deshake=edge=original:search=less
        rotate=a=0.03*sin(n):c=gray,deshake=edge=clamp:contrast=20:blocksize=16
        crop=120:90:20+5*sin(n):15+7*cos(n),deshake=contrast=10
        crop=121:91:20+5*sin(n):15+7*cos(n):exact=1,deshake=contrast=10:edge=clamp:blocksize=4
        crop=120:90:20+5*sin(n):15+7*cos(n),deshake=contrast=10:x=20:y=10:w=80:h=60:edge=blank
        crop=120:90:20+5*sin(n):15+7*cos(n),format=yuv444p,deshake=contrast=10:rx=0:ry=5
        s crop=120:90:20+5*sin(n):15+7*cos(n),deshake=contrast=10:filename=@
        ! deshake=rx=5
        """);

    [Fact]
    public void LineReaders() => Run("""
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:6:8:2:white:fill,drawbox=42:6:8:2:white:fill,drawbox=65:6:7:2:white:fill,drawbox=95:6:7:2:white:fill,drawbox=170:6:8:2:white:fill,drawbox=200:6:8:2:white:fill,drawbox=215:6:15:2:white:fill,drawbox=245:6:7:2:white:fill,drawbox=260:6:8:2:white:fill,drawbox=275:6:7:2:white:fill,drawbox=320:6:8:2:white:fill,drawbox=335:6:7:2:white:fill,drawbox=358:6:14:2:white:fill,drawbox=380:6:8:2:white:fill,drawbox=395:6:7:2:white:fill,drawbox=410:6:15:2:white:fill,drawbox=470:6:8:2:white:fill,drawbox=485:6:15:2:white:fill,drawbox=545:6:7:2:white:fill,drawbox=568:6:7:2:white:fill,drawbox=620:6:8:2:white:fill,drawbox=635:6:7:2:white:fill,drawbox=650:6:8:2:white:fill,drawbox=665:6:15:2:white:fill,drawbox=688:6:7:2:white:fill,readvitc
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:6:8:2:white:fill,drawbox=50:6:8:2:white:fill,drawbox=65:6:7:2:white:fill,drawbox=95:6:7:2:white:fill,drawbox=125:6:7:2:white:fill,drawbox=170:6:8:2:white:fill,drawbox=200:6:8:2:white:fill,drawbox=215:6:15:2:white:fill,drawbox=245:6:7:2:white:fill,drawbox=260:6:8:2:white:fill,drawbox=275:6:7:2:white:fill,drawbox=320:6:8:2:white:fill,drawbox=335:6:7:2:white:fill,drawbox=358:6:14:2:white:fill,drawbox=380:6:8:2:white:fill,drawbox=395:6:7:2:white:fill,drawbox=410:6:15:2:white:fill,drawbox=470:6:8:2:white:fill,drawbox=485:6:15:2:white:fill,drawbox=545:6:7:2:white:fill,drawbox=568:6:7:2:white:fill,drawbox=620:6:8:2:white:fill,drawbox=635:6:15:2:white:fill,drawbox=672:6:8:2:white:fill,drawbox=688:6:7:2:white:fill,readvitc=scan_max=-1
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:6:8:2:white:fill,drawbox=42:6:8:2:white:fill,drawbox=65:6:7:2:white:fill,drawbox=95:6:7:2:white:fill,drawbox=170:6:8:2:white:fill,drawbox=200:6:8:2:white:fill,drawbox=215:6:15:2:white:fill,drawbox=245:6:7:2:white:fill,drawbox=260:6:8:2:white:fill,drawbox=275:6:7:2:white:fill,drawbox=320:6:8:2:white:fill,drawbox=335:6:7:2:white:fill,drawbox=358:6:14:2:white:fill,drawbox=380:6:8:2:white:fill,drawbox=395:6:7:2:white:fill,drawbox=410:6:15:2:white:fill,drawbox=470:6:8:2:white:fill,drawbox=485:6:15:2:white:fill,drawbox=545:6:7:2:white:fill,drawbox=568:6:7:2:white:fill,drawbox=620:6:8:2:white:fill,drawbox=665:6:15:2:white:fill,drawbox=688:6:7:2:white:fill,readvitc
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:6:8:2:white:fill,drawbox=42:6:8:2:white:fill,drawbox=65:6:7:2:white:fill,drawbox=95:6:7:2:white:fill,drawbox=170:6:8:2:white:fill,drawbox=200:6:8:2:white:fill,drawbox=215:6:15:2:white:fill,drawbox=245:6:7:2:white:fill,drawbox=260:6:8:2:white:fill,drawbox=275:6:7:2:white:fill,drawbox=320:6:8:2:white:fill,drawbox=335:6:7:2:white:fill,drawbox=358:6:14:2:white:fill,drawbox=380:6:8:2:white:fill,drawbox=395:6:7:2:white:fill,drawbox=410:6:15:2:white:fill,drawbox=470:6:8:2:white:fill,drawbox=485:6:15:2:white:fill,drawbox=545:6:7:2:white:fill,drawbox=568:6:7:2:white:fill,drawbox=620:6:8:2:white:fill,drawbox=635:6:7:2:white:fill,drawbox=650:6:8:2:white:fill,drawbox=665:6:15:2:white:fill,drawbox=688:6:7:2:white:fill,readvitc=scan_max=5
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:6:8:2:white:fill,drawbox=42:6:8:2:white:fill,drawbox=65:6:7:2:white:fill,drawbox=95:6:7:2:white:fill,drawbox=170:6:8:2:white:fill,drawbox=200:6:8:2:white:fill,drawbox=215:6:15:2:white:fill,drawbox=245:6:7:2:white:fill,drawbox=260:6:8:2:white:fill,drawbox=275:6:7:2:white:fill,drawbox=320:6:8:2:white:fill,drawbox=335:6:7:2:white:fill,drawbox=358:6:14:2:white:fill,drawbox=380:6:8:2:white:fill,drawbox=395:6:7:2:white:fill,drawbox=410:6:15:2:white:fill,drawbox=470:6:8:2:white:fill,drawbox=485:6:15:2:white:fill,drawbox=545:6:7:2:white:fill,drawbox=568:6:7:2:white:fill,drawbox=620:6:8:2:white:fill,drawbox=635:6:7:2:white:fill,drawbox=650:6:8:2:white:fill,drawbox=665:6:15:2:white:fill,drawbox=688:6:7:2:white:fill,gblur=2:planes=1,readvitc
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:6:8:2:white:fill,drawbox=42:6:8:2:white:fill,drawbox=65:6:7:2:white:fill,drawbox=95:6:7:2:white:fill,drawbox=170:6:8:2:white:fill,drawbox=200:6:8:2:white:fill,drawbox=215:6:15:2:white:fill,drawbox=245:6:7:2:white:fill,drawbox=260:6:8:2:white:fill,drawbox=275:6:7:2:white:fill,drawbox=320:6:8:2:white:fill,drawbox=335:6:7:2:white:fill,drawbox=358:6:14:2:white:fill,drawbox=380:6:8:2:white:fill,drawbox=395:6:7:2:white:fill,drawbox=410:6:15:2:white:fill,drawbox=470:6:8:2:white:fill,drawbox=485:6:15:2:white:fill,drawbox=545:6:7:2:white:fill,drawbox=568:6:7:2:white:fill,drawbox=620:6:8:2:white:fill,drawbox=635:6:7:2:white:fill,drawbox=650:6:8:2:white:fill,drawbox=665:6:15:2:white:fill,drawbox=688:6:7:2:white:fill,readvitc=thr_b=0.05:thr_w=0.9
        ! readvitc=thr_b=0.9:thr_w=0.1
        P readvitc
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:8:13:1:white:fill,drawbox=46:8:13:1:white:fill,drawbox=72:8:13:1:white:fill,drawbox=98:8:13:1:white:fill,drawbox=124:8:13:1:white:fill,drawbox=150:8:13:1:white:fill,drawbox=176:8:13:1:white:fill,drawbox=242:8:27:1:white:fill,drawbox=322:8:27:1:white:fill,drawbox=376:8:27:1:white:fill,drawbox=456:8:27:1:white:fill,drawbox=536:8:54:1:white:fill,drawbox=616:8:27:1:white:fill,drawbox=20:21:13:1:white:fill,drawbox=46:21:13:1:white:fill,drawbox=72:21:13:1:white:fill,drawbox=98:21:13:1:white:fill,drawbox=124:21:13:1:white:fill,drawbox=150:21:13:1:white:fill,drawbox=176:21:13:1:white:fill,drawbox=242:21:27:1:white:fill,drawbox=322:21:54:1:white:fill,drawbox=403:21:26:1:white:fill,drawbox=536:21:27:1:white:fill,drawbox=590:21:26:1:white:fill,drawbox=670:21:26:1:white:fill,readeia608
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:8:13:1:white:fill,drawbox=46:8:13:1:white:fill,drawbox=72:8:13:1:white:fill,drawbox=98:8:13:1:white:fill,drawbox=124:8:13:1:white:fill,drawbox=150:8:13:1:white:fill,drawbox=176:8:13:1:white:fill,drawbox=242:8:27:1:white:fill,drawbox=322:8:27:1:white:fill,drawbox=376:8:27:1:white:fill,drawbox=456:8:27:1:white:fill,drawbox=536:8:54:1:white:fill,drawbox=616:8:27:1:white:fill,drawbox=20:21:13:1:white:fill,drawbox=46:21:13:1:white:fill,drawbox=72:21:13:1:white:fill,drawbox=98:21:13:1:white:fill,drawbox=124:21:13:1:white:fill,drawbox=150:21:13:1:white:fill,drawbox=176:21:13:1:white:fill,drawbox=242:21:27:1:white:fill,drawbox=322:21:54:1:white:fill,drawbox=403:21:26:1:white:fill,drawbox=536:21:27:1:white:fill,drawbox=590:21:26:1:white:fill,drawbox=670:21:26:1:white:fill,readeia608=chp=1:lp=0:scan_min=5:scan_max=100
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:8:13:1:white:fill,drawbox=46:8:13:1:white:fill,drawbox=72:8:13:1:white:fill,drawbox=98:8:13:1:white:fill,drawbox=124:8:13:1:white:fill,drawbox=150:8:13:1:white:fill,drawbox=176:8:13:1:white:fill,drawbox=242:8:27:1:white:fill,drawbox=322:8:27:1:white:fill,drawbox=376:8:27:1:white:fill,drawbox=456:8:27:1:white:fill,drawbox=536:8:54:1:white:fill,drawbox=616:8:27:1:white:fill,drawbox=20:21:13:1:white:fill,drawbox=46:21:13:1:white:fill,drawbox=72:21:13:1:white:fill,drawbox=98:21:13:1:white:fill,drawbox=124:21:13:1:white:fill,drawbox=150:21:13:1:white:fill,drawbox=176:21:13:1:white:fill,drawbox=242:21:27:1:white:fill,drawbox=322:21:54:1:white:fill,drawbox=403:21:26:1:white:fill,drawbox=536:21:27:1:white:fill,drawbox=590:21:26:1:white:fill,drawbox=670:21:26:1:white:fill,gblur=3:sigmaV=0:planes=1,readeia608=spw=0.2
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p10,drawbox=20:8:13:1:white:fill,drawbox=46:8:13:1:white:fill,drawbox=72:8:13:1:white:fill,drawbox=98:8:13:1:white:fill,drawbox=124:8:13:1:white:fill,drawbox=150:8:13:1:white:fill,drawbox=176:8:13:1:white:fill,drawbox=242:8:27:1:white:fill,drawbox=322:8:27:1:white:fill,drawbox=376:8:27:1:white:fill,drawbox=456:8:27:1:white:fill,drawbox=536:8:54:1:white:fill,drawbox=616:8:27:1:white:fill,drawbox=20:21:13:1:white:fill,drawbox=46:21:13:1:white:fill,drawbox=72:21:13:1:white:fill,drawbox=98:21:13:1:white:fill,drawbox=124:21:13:1:white:fill,drawbox=150:21:13:1:white:fill,drawbox=176:21:13:1:white:fill,drawbox=242:21:27:1:white:fill,drawbox=322:21:54:1:white:fill,drawbox=403:21:26:1:white:fill,drawbox=536:21:27:1:white:fill,drawbox=590:21:26:1:white:fill,drawbox=670:21:26:1:white:fill,readeia608
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:8:13:1:white:fill,drawbox=46:8:13:1:white:fill,drawbox=72:8:13:1:white:fill,drawbox=98:8:13:1:white:fill,drawbox=124:8:13:1:white:fill,drawbox=150:8:13:1:white:fill,drawbox=176:8:13:1:white:fill,drawbox=242:8:27:1:white:fill,drawbox=322:8:27:1:white:fill,drawbox=376:8:27:1:white:fill,drawbox=456:8:27:1:white:fill,drawbox=536:8:54:1:white:fill,drawbox=616:8:27:1:white:fill,drawbox=20:21:13:1:white:fill,drawbox=46:21:13:1:white:fill,drawbox=72:21:13:1:white:fill,drawbox=98:21:13:1:white:fill,drawbox=124:21:13:1:white:fill,drawbox=150:21:13:1:white:fill,drawbox=176:21:13:1:white:fill,drawbox=242:21:27:1:white:fill,drawbox=322:21:54:1:white:fill,drawbox=403:21:26:1:white:fill,drawbox=536:21:27:1:white:fill,drawbox=590:21:26:1:white:fill,drawbox=670:21:26:1:white:fill,noise=alls=20:allf=t,readeia608
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:8:13:1:white:fill,drawbox=46:8:13:1:white:fill,drawbox=72:8:13:1:white:fill,drawbox=98:8:13:1:white:fill,drawbox=124:8:13:1:white:fill,drawbox=150:8:13:1:white:fill,drawbox=176:8:13:1:white:fill,drawbox=242:8:27:1:white:fill,drawbox=349:8:27:1:white:fill,drawbox=429:8:80:1:white:fill,drawbox=536:8:27:1:white:fill,drawbox=616:8:80:1:white:fill,drawbox=20:21:13:1:white:fill,drawbox=46:21:13:1:white:fill,drawbox=72:21:13:1:white:fill,drawbox=98:21:13:1:white:fill,drawbox=124:21:13:1:white:fill,drawbox=150:21:13:1:white:fill,drawbox=176:21:13:1:white:fill,drawbox=242:21:54:1:white:fill,drawbox=322:21:27:1:white:fill,drawbox=403:21:80:1:white:fill,drawbox=563:21:27:1:white:fill,drawbox=643:21:53:1:white:fill,readeia608
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:8:13:1:white:fill,drawbox=46:8:13:1:white:fill,drawbox=72:8:13:1:white:fill,drawbox=98:8:13:1:white:fill,drawbox=124:8:13:1:white:fill,drawbox=150:8:13:1:white:fill,drawbox=176:8:13:1:white:fill,drawbox=242:8:27:1:white:fill,drawbox=349:8:27:1:white:fill,drawbox=429:8:80:1:white:fill,drawbox=536:8:27:1:white:fill,drawbox=616:8:80:1:white:fill,drawbox=20:21:13:1:white:fill,drawbox=46:21:13:1:white:fill,drawbox=72:21:13:1:white:fill,drawbox=98:21:13:1:white:fill,drawbox=124:21:13:1:white:fill,drawbox=150:21:13:1:white:fill,drawbox=176:21:13:1:white:fill,drawbox=242:21:54:1:white:fill,drawbox=322:21:27:1:white:fill,drawbox=403:21:80:1:white:fill,drawbox=563:21:27:1:white:fill,drawbox=643:21:53:1:white:fill,readeia608=chp=1:lp=0:scan_min=5:scan_max=100
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:8:13:1:white:fill,drawbox=46:8:13:1:white:fill,drawbox=72:8:13:1:white:fill,drawbox=98:8:13:1:white:fill,drawbox=124:8:13:1:white:fill,drawbox=150:8:13:1:white:fill,drawbox=176:8:13:1:white:fill,drawbox=242:8:27:1:white:fill,drawbox=349:8:27:1:white:fill,drawbox=429:8:80:1:white:fill,drawbox=536:8:27:1:white:fill,drawbox=616:8:80:1:white:fill,drawbox=20:21:13:1:white:fill,drawbox=46:21:13:1:white:fill,drawbox=72:21:13:1:white:fill,drawbox=98:21:13:1:white:fill,drawbox=124:21:13:1:white:fill,drawbox=150:21:13:1:white:fill,drawbox=176:21:13:1:white:fill,drawbox=242:21:54:1:white:fill,drawbox=322:21:27:1:white:fill,drawbox=403:21:80:1:white:fill,drawbox=563:21:27:1:white:fill,drawbox=643:21:53:1:white:fill,gblur=3:sigmaV=0:planes=1,readeia608=spw=0.2
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p10,drawbox=20:8:13:1:white:fill,drawbox=46:8:13:1:white:fill,drawbox=72:8:13:1:white:fill,drawbox=98:8:13:1:white:fill,drawbox=124:8:13:1:white:fill,drawbox=150:8:13:1:white:fill,drawbox=176:8:13:1:white:fill,drawbox=242:8:27:1:white:fill,drawbox=349:8:27:1:white:fill,drawbox=429:8:80:1:white:fill,drawbox=536:8:27:1:white:fill,drawbox=616:8:80:1:white:fill,drawbox=20:21:13:1:white:fill,drawbox=46:21:13:1:white:fill,drawbox=72:21:13:1:white:fill,drawbox=98:21:13:1:white:fill,drawbox=124:21:13:1:white:fill,drawbox=150:21:13:1:white:fill,drawbox=176:21:13:1:white:fill,drawbox=242:21:54:1:white:fill,drawbox=322:21:27:1:white:fill,drawbox=403:21:80:1:white:fill,drawbox=563:21:27:1:white:fill,drawbox=643:21:53:1:white:fill,readeia608
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:8:13:1:white:fill,drawbox=46:8:13:1:white:fill,drawbox=72:8:13:1:white:fill,drawbox=98:8:13:1:white:fill,drawbox=124:8:13:1:white:fill,drawbox=150:8:13:1:white:fill,drawbox=176:8:13:1:white:fill,drawbox=242:8:27:1:white:fill,drawbox=349:8:27:1:white:fill,drawbox=429:8:80:1:white:fill,drawbox=536:8:27:1:white:fill,drawbox=616:8:80:1:white:fill,drawbox=20:21:13:1:white:fill,drawbox=46:21:13:1:white:fill,drawbox=72:21:13:1:white:fill,drawbox=98:21:13:1:white:fill,drawbox=124:21:13:1:white:fill,drawbox=150:21:13:1:white:fill,drawbox=176:21:13:1:white:fill,drawbox=242:21:54:1:white:fill,drawbox=322:21:27:1:white:fill,drawbox=403:21:80:1:white:fill,drawbox=563:21:27:1:white:fill,drawbox=643:21:53:1:white:fill,noise=alls=20:allf=t,readeia608
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:8:13:1:white:fill,drawbox=46:8:13:1:white:fill,drawbox=72:8:13:1:white:fill,drawbox=98:8:13:1:white:fill,drawbox=124:8:13:1:white:fill,drawbox=150:8:13:1:white:fill,drawbox=176:8:13:1:white:fill,drawbox=242:8:27:1:white:fill,drawbox=456:8:53:1:white:fill,drawbox=20:21:13:1:white:fill,drawbox=46:21:13:1:white:fill,drawbox=72:21:13:1:white:fill,drawbox=98:21:13:1:white:fill,drawbox=124:21:13:1:white:fill,drawbox=150:21:13:1:white:fill,drawbox=176:21:13:1:white:fill,drawbox=242:21:54:1:white:fill,drawbox=670:21:26:1:white:fill,readeia608
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:8:13:1:white:fill,drawbox=46:8:13:1:white:fill,drawbox=72:8:13:1:white:fill,drawbox=98:8:13:1:white:fill,drawbox=124:8:13:1:white:fill,drawbox=150:8:13:1:white:fill,drawbox=176:8:13:1:white:fill,drawbox=242:8:27:1:white:fill,drawbox=456:8:53:1:white:fill,drawbox=20:21:13:1:white:fill,drawbox=46:21:13:1:white:fill,drawbox=72:21:13:1:white:fill,drawbox=98:21:13:1:white:fill,drawbox=124:21:13:1:white:fill,drawbox=150:21:13:1:white:fill,drawbox=176:21:13:1:white:fill,drawbox=242:21:54:1:white:fill,drawbox=670:21:26:1:white:fill,readeia608=chp=1:lp=0:scan_min=5:scan_max=100
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:8:13:1:white:fill,drawbox=46:8:13:1:white:fill,drawbox=72:8:13:1:white:fill,drawbox=98:8:13:1:white:fill,drawbox=124:8:13:1:white:fill,drawbox=150:8:13:1:white:fill,drawbox=176:8:13:1:white:fill,drawbox=242:8:27:1:white:fill,drawbox=456:8:53:1:white:fill,drawbox=20:21:13:1:white:fill,drawbox=46:21:13:1:white:fill,drawbox=72:21:13:1:white:fill,drawbox=98:21:13:1:white:fill,drawbox=124:21:13:1:white:fill,drawbox=150:21:13:1:white:fill,drawbox=176:21:13:1:white:fill,drawbox=242:21:54:1:white:fill,drawbox=670:21:26:1:white:fill,gblur=3:sigmaV=0:planes=1,readeia608=spw=0.2
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p10,drawbox=20:8:13:1:white:fill,drawbox=46:8:13:1:white:fill,drawbox=72:8:13:1:white:fill,drawbox=98:8:13:1:white:fill,drawbox=124:8:13:1:white:fill,drawbox=150:8:13:1:white:fill,drawbox=176:8:13:1:white:fill,drawbox=242:8:27:1:white:fill,drawbox=456:8:53:1:white:fill,drawbox=20:21:13:1:white:fill,drawbox=46:21:13:1:white:fill,drawbox=72:21:13:1:white:fill,drawbox=98:21:13:1:white:fill,drawbox=124:21:13:1:white:fill,drawbox=150:21:13:1:white:fill,drawbox=176:21:13:1:white:fill,drawbox=242:21:54:1:white:fill,drawbox=670:21:26:1:white:fill,readeia608
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:8:13:1:white:fill,drawbox=46:8:13:1:white:fill,drawbox=72:8:13:1:white:fill,drawbox=98:8:13:1:white:fill,drawbox=124:8:13:1:white:fill,drawbox=150:8:13:1:white:fill,drawbox=176:8:13:1:white:fill,drawbox=242:8:27:1:white:fill,drawbox=456:8:53:1:white:fill,drawbox=20:21:13:1:white:fill,drawbox=46:21:13:1:white:fill,drawbox=72:21:13:1:white:fill,drawbox=98:21:13:1:white:fill,drawbox=124:21:13:1:white:fill,drawbox=150:21:13:1:white:fill,drawbox=176:21:13:1:white:fill,drawbox=242:21:54:1:white:fill,drawbox=670:21:26:1:white:fill,noise=alls=20:allf=t,readeia608
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:8:13:1:white:fill,drawbox=46:8:13:1:white:fill,drawbox=72:8:13:1:white:fill,drawbox=98:8:13:1:white:fill,drawbox=124:8:13:1:white:fill,drawbox=150:8:13:1:white:fill,drawbox=176:8:13:1:white:fill,drawbox=242:8:27:1:white:fill,drawbox=456:8:53:1:white:fill,drawbox=20:21:13:1:white:fill,drawbox=46:21:13:1:white:fill,drawbox=72:21:13:1:white:fill,drawbox=98:21:13:1:white:fill,drawbox=124:21:13:1:white:fill,drawbox=150:21:13:1:white:fill,drawbox=176:21:13:1:white:fill,drawbox=242:21:54:1:white:fill,drawbox=670:21:26:1:white:fill,sendcmd=c='0.2 readeia608 scan_min 20;0.2 readeia608 scan_max 10',readeia608
        p color=black:s=720x48:r=5:d=0.4,format=yuv420p,drawbox=20:8:13:1:white:fill,drawbox=46:8:13:1:white:fill,drawbox=72:8:13:1:white:fill,drawbox=98:8:13:1:white:fill,drawbox=124:8:13:1:white:fill,drawbox=150:8:13:1:white:fill,drawbox=176:8:13:1:white:fill,drawbox=242:8:27:1:white:fill,drawbox=456:8:53:1:white:fill,drawbox=20:21:13:1:white:fill,drawbox=46:21:13:1:white:fill,drawbox=72:21:13:1:white:fill,drawbox=98:21:13:1:white:fill,drawbox=124:21:13:1:white:fill,drawbox=150:21:13:1:white:fill,drawbox=176:21:13:1:white:fill,drawbox=242:21:54:1:white:fill,drawbox=670:21:26:1:white:fill,sendcmd=c='0.2 readeia608 scan_max 10',readeia608
        ! readeia608=scan_min=2000
        P readeia608
        """);

    [Fact]
    public void V360() => Run("""
        v360=equirect:e:yaw=20:pitch=30:roll=10
        v360=e:equirect:yaw=20:pitch=-30:roll=10
        v360=c3x2:e:yaw=20:pitch=30:roll=10
        v360=e:c3x2:yaw=20:pitch=-30:roll=10
        v360=c6x1:e:yaw=20:pitch=30:roll=10
        v360=e:c6x1:yaw=20:pitch=-30:roll=10
        v360=eac:e:yaw=20:pitch=30:roll=10
        v360=e:eac:yaw=20:pitch=-30:roll=10
        v360=flat:e:yaw=20:pitch=30:roll=10
        v360=e:flat:yaw=20:pitch=-30:roll=10
        v360=dfisheye:e:yaw=20:pitch=30:roll=10
        v360=e:dfisheye:yaw=20:pitch=-30:roll=10
        v360=barrel:e:yaw=20:pitch=30:roll=10
        v360=e:barrel:yaw=20:pitch=-30:roll=10
        v360=c1x6:e:yaw=20:pitch=30:roll=10
        v360=e:c1x6:yaw=20:pitch=-30:roll=10
        v360=sg:e:yaw=20:pitch=30:roll=10
        v360=e:sg:yaw=20:pitch=-30:roll=10
        v360=mercator:e:yaw=20:pitch=30:roll=10
        v360=e:mercator:yaw=20:pitch=-30:roll=10
        v360=ball:e:yaw=20:pitch=30:roll=10
        v360=e:ball:yaw=20:pitch=-30:roll=10
        v360=hammer:e:yaw=20:pitch=30:roll=10
        v360=e:hammer:yaw=20:pitch=-30:roll=10
        v360=sinusoidal:e:yaw=20:pitch=30:roll=10
        v360=e:sinusoidal:yaw=20:pitch=-30:roll=10
        v360=fisheye:e:yaw=20:pitch=30:roll=10
        v360=e:fisheye:yaw=20:pitch=-30:roll=10
        v360=pannini:e:yaw=20:pitch=30:roll=10
        v360=e:pannini:yaw=20:pitch=-30:roll=10
        v360=cylindrical:e:yaw=20:pitch=30:roll=10
        v360=e:cylindrical:yaw=20:pitch=-30:roll=10
        v360=tetrahedron:e:yaw=20:pitch=30:roll=10
        v360=e:tetrahedron:yaw=20:pitch=-30:roll=10
        v360=barrelsplit:e:yaw=20:pitch=30:roll=10
        v360=e:barrelsplit:yaw=20:pitch=-30:roll=10
        v360=tsp:e:yaw=20:pitch=30:roll=10
        v360=e:tsp:yaw=20:pitch=-30:roll=10
        v360=hequirect:e:yaw=20:pitch=30:roll=10
        v360=e:hequirect:yaw=20:pitch=-30:roll=10
        v360=equisolid:e:yaw=20:pitch=30:roll=10
        v360=e:equisolid:yaw=20:pitch=-30:roll=10
        v360=og:e:yaw=20:pitch=30:roll=10
        v360=e:og:yaw=20:pitch=-30:roll=10
        v360=octahedron:e:yaw=20:pitch=30:roll=10
        v360=e:octahedron:yaw=20:pitch=-30:roll=10
        v360=cylindricalea:e:yaw=20:pitch=30:roll=10
        v360=e:cylindricalea:yaw=20:pitch=-30:roll=10
        v360=e:perspective:v_fov=100
        v360=e:flat:interp=near:yaw=40:h_fov=100:v_fov=70:w=99:h=77
        0 format=yuv422p16,v360=e:flat:interp=near:pitch=40
        format=gbrp10,v360=fisheye:c3x2:interp=near
        v360=e:flat:interp=line:yaw=40:h_fov=100:v_fov=70:w=99:h=77
        0 format=yuv422p16,v360=e:flat:interp=line:pitch=40
        format=gbrp10,v360=fisheye:c3x2:interp=line
        v360=e:flat:interp=lagrange9:yaw=40:h_fov=100:v_fov=70:w=99:h=77
        0 format=yuv422p16,v360=e:flat:interp=lagrange9:pitch=40
        format=gbrp10,v360=fisheye:c3x2:interp=lagrange9
        v360=e:flat:interp=cubic:yaw=40:h_fov=100:v_fov=70:w=99:h=77
        0 format=yuv422p16,v360=e:flat:interp=cubic:pitch=40
        format=gbrp10,v360=fisheye:c3x2:interp=cubic
        v360=e:flat:interp=lanczos:yaw=40:h_fov=100:v_fov=70:w=99:h=77
        0 format=yuv422p16,v360=e:flat:interp=lanczos:pitch=40
        format=gbrp10,v360=fisheye:c3x2:interp=lanczos
        v360=e:flat:interp=spline16:yaw=40:h_fov=100:v_fov=70:w=99:h=77
        0 format=yuv422p16,v360=e:flat:interp=spline16:pitch=40
        format=gbrp10,v360=fisheye:c3x2:interp=spline16
        v360=e:flat:interp=gauss:yaw=40:h_fov=100:v_fov=70:w=99:h=77
        0 format=yuv422p16,v360=e:flat:interp=gauss:pitch=40
        format=gbrp10,v360=fisheye:c3x2:interp=gauss
        v360=e:flat:interp=mitchell:yaw=40:h_fov=100:v_fov=70:w=99:h=77
        0 format=yuv422p16,v360=e:flat:interp=mitchell:pitch=40
        format=gbrp10,v360=fisheye:c3x2:interp=mitchell
        v360=e:e:d_fov=200:w=64:h=48
        v360=e:e:id_fov=150:w=64:h=48
        v360=e:flat:d_fov=200:w=64:h=48
        v360=flat:e:id_fov=150:w=64:h=48
        v360=e:fisheye:d_fov=200:w=64:h=48
        v360=fisheye:e:id_fov=150:w=64:h=48
        v360=e:dfisheye:d_fov=200:w=64:h=48
        v360=dfisheye:e:id_fov=150:w=64:h=48
        v360=e:sg:d_fov=200:w=64:h=48
        v360=sg:e:id_fov=150:w=64:h=48
        v360=e:equisolid:d_fov=200:w=64:h=48
        v360=equisolid:e:id_fov=150:w=64:h=48
        v360=e:og:d_fov=200:w=64:h=48
        v360=og:e:id_fov=150:w=64:h=48
        v360=e:flat:w=100:h_fov=80:v_fov=60
        v360=e:flat:h=100:h_fov=80:v_fov=60
        ! v360=e:flat:w=100
        v360=e:c3x2:out_forder=lrbfud:out_frot=012301:out_pad=0.02
        v360=c3x2:e:in_forder=lrbfud:in_frot=012301:in_pad=0.02:h_flip=1
        v360=c6x1:c1x6:fin_pad=2:fout_pad=3:v_flip=1:d_flip=1
        ! v360=e:c3x2:out_forder=lrb
        ! v360=e:c3x2:out_frot=01234x
        v360=e:e:in_stereo=sbs:out_stereo=tb
        v360=e:flat:in_stereo=tb:out_stereo=sbs:w=60:h=50
        odd v360=e:c3x2:in_stereo=sbs
        odd v360=e:eac:in_trans=1:out_trans=1
        v360=e:e:in_trans=1:ih_flip=1
        v360=e:flat:out_trans=1:iv_flip=1
        v360=e:e:h_offset=0.3:v_offset=-0.2:rorder=rpy:yaw=20:pitch=50:roll=70
        format=yuva420p,v360=fisheye:e:alpha_mask=1
        format=yuva444p10,v360=e:ball:alpha_mask=1
        format=yuva420p,v360=e:fisheye
        format=gray,v360=e:hammer:reset_rot=1
        ! v360=perspective:e
        ! crop=4:4,v360=e:eac:w=4:h=8
        sendcmd=c='0.3¶v360¶yaw¶20;0.5¶v360¶pitch¶10;0.7¶v360¶h_fov¶50',v360=e:flat:yaw=10
        sendcmd=c='0.3¶v360¶yaw¶20;0.5¶v360¶pitch¶10;0.7¶v360¶reset_rot¶0',v360=e:flat:yaw=10:reset_rot=1
        sendcmd=c='0.3¶v360¶yaw¶20;0.5¶v360¶d_fov¶120;0.7¶v360¶roll¶40',v360=e:flat:yaw=10:reset_rot=-1:interp=cubic
        sendcmd=c='0.3¶v360¶w¶70;0.5¶v360¶output¶c3x2;0.7¶v360¶interp¶cubic',v360=e:flat
        format=yuv422p16,v360=e:flat:interp=line:pitch=40
        format=yuv422p16,v360=e:flat:interp=cubic:pitch=40
        format=yuv422p16,v360=e:flat:interp=lagrange9:pitch=40
        0 format=yuv422p16,geq=lum=65535*mod(X\,2):cb=65535:cr=0,v360=e:flat:interp=line:pitch=40
        format=yuv422p16,geq=lum=65535*mod(X\,2):cb=65535:cr=0,v360=e:flat:interp=cubic:pitch=40
        0 format=yuv422p16,geq=lum=65535*mod(X\,2):cb=65535:cr=0,v360=e:flat:interp=cubic:pitch=40
        """);

    [Fact]
    public void Signature() => Run("""
        s signature=filename=@
        s signature=filename=@:format=xml
        s crop=101:57,signature=filename=@:format=xml
        s loop=200:12,setpts=N,signature=filename=@
        s loop=200:12,setpts=N,signature=filename=@:format=xml
        s format=gray,scale=1920:1080,signature=filename=@
        s format=nv12,scale=33:63,signature=filename=@:format=xml
        split,signature=nb_inputs=2:detectmode=full
        ! split,signature=nb_inputs=2:filename=x
        ! signature=format=2
        """);

    [Fact]
    public void SnowFilters() => Run("""
        mcdeint
        mcdeint=parity=tff:mode=medium
        mcdeint=mode=slow
        mcdeint=mode=extra_slow:qp=10
        yadif=1,mcdeint=qp=8
        format=yuv444p,mcdeint=mode=1:qp=3
        odd mcdeint=qp=20
        scale=96:64,mcdeint=qp=-3
        odd format=yuv420p,mcdeint=mode=2:qp=4
        crop=160:112,uspp=qp=10
        crop=160:112,uspp=quality=1:qp=2
        crop=160:112,uspp=quality=5:qp=40
        crop=160:112,uspp=qp=0
        crop=160:112,qp=10+mod(x\,3),uspp
        crop=160:112,qp=3,uspp=use_bframe_qp=1:quality=2
        crop=160:112,format=gray,uspp=qp=20:quality=2
        crop=160:112,format=yuv410p,uspp=qp=5:quality=2
        odd crop=80:48,uspp=qp=30:quality=2
        odd crop=80:48,format=yuv420p,uspp=qp=6
        crop=160:112,uspp=qp=6:quality=0
        crop=160:112,uspp=qp=12:quality=2:enable=gt(t\,0.5)
        ! uspp=codec=nonsense
        crop=144:96,uspp=qp=6:quality=4
        crop=144:96,uspp=qp=20:quality=6
        """);

    [Fact]
    public void ScaleRef() => Run("""
        split[a][b];[b]crop=50:41[c];[a][c]scale=rw:rh
        split[a][b];[b]crop=50+4*n:40[c];[a][c]scale=rw*2:-1
        split[a][b];[b]crop=50+4*n:40[c];[a][c]scale=ref_w+ref_n:rh*ref_sar+ref_t*10:eval=frame
        split[a][b];[b]trim=start=0.4:end=0.8,crop=70:40[c];[a][c]scale=rw:rh*rdar/ref_a/ref_dar*ref_a:eof_action=pass
        split[a][b];[b]trim=start=0.4:end=0.8,crop=70:40[c];[a][c]scale=rw:rh:eof_action=endall
        split[a][b];[b]fps=3,scale=60:60+10*n:eval=frame[c];[a][c]scale=rw:rh:shortest=1:eval=frame
        split[a][b];[b]scale=61:33,format=yuv444p[c];[a][c]scale=rw*ref_hsub:rh*ref_vsub:force_original_aspect_ratio=decrease
        split[a][b];[b]crop=64:40[c];[c][a]scale2ref=flags=bicubic+accurate_rnd+bitexact:w=iw/2:h=ih/2[d][e];[e]nullsink;[d]null
        split[a][b];[b]crop=64:40[c];[c][a]scale2ref=flags=bicubic+accurate_rnd+bitexact:w=iw/2:h=ih/2[d][e];[e][d]overlay
        split[a][b];[b]crop=64:40,setsar=2[c];[c][a]scale2ref=flags=bicubic+accurate_rnd+bitexact:w=oh*mdar:h=ih/4:reset_sar=1[d][e];[e][d]overlay
        split[a][b];[b]crop=64:40[c];[c][a]scale2ref=flags=bicubic+accurate_rnd+bitexact:w=main_w*main_a+main_sar+main_dar:h=main_h*2+main_hsub*main_vsub[d][e];[e][d]overlay
        split[a][b];[b]crop=64:40[c];[c][a]scale2ref=flags=bicubic+accurate_rnd+bitexact:w=iw/2+n*2+main_n:h=ih/2+t*10+main_t:eval=frame[d][e];[e][d]overlay
        split[a][b];[b]crop=64:40[c];[a]crop=100:90,rotate=n/10,scale=100+n*2:90:eval=frame[a];[c][a]scale2ref=flags=bicubic+accurate_rnd+bitexact:w=rw/2:h=rh/2:eval=frame[d][e];[e]nullsink;[d]scale=80:80
        ! split[a][b];[a][b]scale=main_w:rh
        ! scale=pos:eval=frame
        ! scale=main_w
        ! split[a][b];[a][b]scale2ref=n:ih[c][d];[c]nullsink;[d]null
        ! split[a][b];[b]crop=64:40[c];[c][a]scale2ref=w=iw/2:h=ih*n[d][e];[e]nullsink;[d]null
        split[a][b];[b]crop=64:40[c];[a]setpts=2*N[a];[c][a]scale2ref=flags=bicubic+accurate_rnd+bitexact:w=iw/2+n*4:h=ih/2+t*10+main_t:eval=frame[d][e];[e][d]overlay
        split[a][b];[b]crop=64:40,trim=end=0.5[c];[c][a]scale2ref=flags=bicubic+accurate_rnd+bitexact:w=iw/2+n*4:h=ih/2+t*10+main_t:eval=frame[d][e];[e][d]overlay
        sendcmd=c='0.3¶scale¶w¶rw*2;0.5¶scale¶h¶70',split[a][b];[b]crop=64:40[c];[a][c]scale=rw:rh
        sendcmd=c='0.3¶scale¶w¶rw*2;0.5¶scale¶h¶70',scale=50:60
        """);

    [Fact]
    public void OverlayPremultiplied() => Run("""
        0 split[a][b];[b]crop=80:60,format=yuva420p,colorchannelmixer=aa=0.5,premultiply=inplace=1[c];[a][c]overlay=10:20
        0 split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3,premultiply=inplace=1[c];[a][c]overlay=11:21:alpha=premultiplied
        0 split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a][c]overlay=11:21:alpha=premultiplied
        0 split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a][c]overlay=11:21:alpha=premultiplied:format=yuv420p10
        0 split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a][c]overlay=11:21:alpha=premultiplied:format=yuv422
        0 split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a][c]overlay=11:21:alpha=premultiplied:format=yuv422p10
        0 split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a][c]overlay=11:21:alpha=premultiplied:format=yuv444
        0 split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a][c]overlay=11:21:alpha=premultiplied:format=yuv444p10
        0 split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a][c]overlay=11:21:alpha=premultiplied:format=rgb
        0 split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a][c]overlay=11:21:alpha=premultiplied:format=gbrp
        split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a]geq=lum=lum(X\,Y):a=200-Y[a];[a][c]overlay=11:21:alpha=premultiplied:format=auto
        split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a]geq=lum=lum(X\,Y):a=200-Y,setparams=alpha_mode=premultiplied[a];[a][c]overlay=-11:-21:alpha=premultiplied:format=auto
        split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a]geq=lum=lum(X\,Y):a=200-Y,setparams=alpha_mode=premultiplied[a];[a][c]overlay=11:21:alpha=straight:format=auto
        split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a]geq=lum=lum(X\,Y):a=200-Y,setparams=alpha_mode=premultiplied[a];[a][c]overlay=11:21:format=yuv420p10
        split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a]geq=lum=lum(X\,Y):a=200-Y,format=rgba,setparams=alpha_mode=premultiplied[a];[a][c]overlay=11:21:format=auto:alpha=premultiplied
        split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a]geq=lum=lum(X\,Y):a=200-Y,format=bgra[a];[a][c]overlay=11:21:format=auto:alpha=premultiplied
        split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a]geq=lum=lum(X\,Y):a=200-Y,format=gbrap[a];[a][c]overlay=11:21:format=auto:alpha=premultiplied
        split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a]format=yuva422p10le,geq=lum=lum(X\,Y):a=900-6*Y[a];[a][c]overlay=11:21:format=auto:alpha=premultiplied
        split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a]format=yuva444p10le,geq=lum=lum(X\,Y):a=900-6*Y,setparams=alpha_mode=premultiplied[a];[a][c]overlay=11:21:format=auto:alpha=premultiplied
        split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a]format=nv12[a];[a][c]overlay=11:21:alpha=premultiplied
        0 split[a][b];[b]crop=81:61,geq=lum=lum(X\,Y):a=X*3[c];[a]format=nv12[a];[a][c]overlay=11:21:alpha=premultiplied
        drawbox=box_source=side_data_detection_bboxes
        ! drawbox=box_source=other
        """);
}
