using FFmpeg.Filter;
using static FFmpeg.Tests.FilterTests;

namespace FFmpeg.Tests;

/// <summary>
/// Filter graphs compared with the reference. Lines starting with "odd " use the 101x57 yuv444p input, "p " is a complete lavfi graph whose frames, flags and metadata
/// are compared as ffprobe text ("P " puts the usual test source in front), and "! " means that both programs must refuse the graph.
/// </summary>
public class VideoFilterTests
{
    private const string Source = "testsrc2=s=160x120:r=10:d=1.2,format=yuv420p,";

    /// <summary>Filters that make new frames lose the time base of the demuxer.</summary>
    private static string Encode(string l) => (l[0] == '-' ? l : "-vf " + l) + " -enc_time_base filter";

    internal static void Check(string l)
    {
        bool fails = l.StartsWith("! ");
        if (fails) l = l[2..];
        void Compare()
        {
            if (l[0] is 'P' or 'p' && l[1] == ' ') ProbeCompare.Same("-bitexact", "-f", "lavfi", "-i", (l[0] == 'P' ? Source : "") + l[2..], "-show_entries", "frame=pts,duration,width,height,pix_fmt,sample_aspect_ratio,interlaced_frame,top_field_first,key_frame,pict_type,color_range,color_space,color_primaries,color_transfer,chroma_location,alpha_mode:frame_tags:stream=width,height,pix_fmt,r_frame_rate,time_base,color_range,color_space,chroma_location,alpha_mode", "-of", "compact");
            else if (l.StartsWith("odd ")) Same(Odd, Encode(l[4..]));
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

    private static void Run(string lines) => FilterTests.Run(lines, Check);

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
        fps=30,mpdecimate
        fps=30,mpdecimate=max=2
        fps=30,mpdecimate=max=-3
        fps=30,mpdecimate=keep=1
        fps=30,mpdecimate=mode=1:min=2
        mpdecimate=hi=2000:lo=640:frac=0.8
        fps=20,format=yuv420p10le,mpdecimate=hi=3000:lo=1000:frac=0.5
        P showinfo
        """);
}
