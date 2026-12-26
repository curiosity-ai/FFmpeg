using static SharpFF.Tests.VideoGraph;

namespace SharpFF.Tests;

/// <summary>Basic video filters, and options that change while a graph runs. The syntax of the lines is described in <see cref="VideoGraph"/>.</summary>
public class VideoFilterTests
{
    /// <summary>vflip gives frames with negative strides.</summary>
    [Fact]
    public void BottomUp() => Run("""
        vflip,format=rgb24
        vflip,format=gbrpf32le
        vflip,format=nv12
        vflip,format=gray16le
        vflip,format=yuv420p10le
        format=nv12,vflip,format=yuv420p
        format=rgb24,vflip,format=yuv420p
        format=gbrp10le,vflip,format=yuv420p
        format=yuyv422,vflip,format=yuv420p
        format=gbrpf32le,vflip,format=yuv420p
        vflip,scale=70:50
        format=rgb24,vflip,format=bgra
        vflip,rotate=.3
        format=yuv444p,vflip,stereo3d=al:sbsl
        vflip,stereo3d=sbsl:arcd
        vflip,lenscorrection=k1=.2
        vflip,mpdecimate
        vflip,perspective=5:5:90:0:0:60:90:60
        format=gbrp,vflip,pixelize
        vflip,shear=.2:.1
        vflip,tiltandshift
        """);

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
        negate,setfield=tff,fieldorder=bff
        P setfield=tff,fieldorder=bff
        setfield=tff,fieldorder=tff
        fieldorder
        odd negate,setfield=tff,fieldorder=bff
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
        P scale=101:57:flags=neighbor,format=yuv444p,interlace,idet=1.0001:1.0001:1.0001
        P scale=101:57:flags=neighbor,format=yuv422p16le,interlace,idet=1.0001:1.0001:1.0001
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
}
