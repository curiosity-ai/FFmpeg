using static SharpFF.Tests.VideoGraph;

namespace SharpFF.Tests;

/// <summary>Colour, blending and scopes. The syntax of the lines is described in <see cref="VideoGraph"/>.</summary>
public class VideoColorTests
{
    private static readonly string[] s_blendModes = "addition grainmerge and average burn darken difference grainextract divide dodge exclusion extremity freeze glow hardlight hardmix heat lighten linearlight multiply multiply128 negation normal or overlay phoenix pinlight reflect screen softlight subtract vividlight xor softdifference geometric harmonic bleach stain interpolate hardoverlay".Split(' ');

    private static readonly string[] s_transitions = "fade wipeleft wiperight wipeup wipedown slideleft slideright slideup slidedown circlecrop rectcrop distance fadeblack fadewhite radial smoothleft smoothright smoothup smoothdown circleopen circleclose vertopen vertclose horzopen horzclose dissolve pixelize diagtl diagtr diagbl diagbr hlslice hrslice vuslice vdslice hblur fadegrays wipetl wipetr wipebl wipebr squeezeh squeezev zoomin fadefast fadeslow hlwind hrwind vuwind vdwind coverleft coverright coverup coverdown revealleft revealright revealup revealdown".Split(' ');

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
        format=gbrp,colorchannelmixer=2:-2:2:0:-2:2:-1.7:0:.3:-2:2
        odd format=bgr24,colorchannelmixer=.393:.769:-.189:0:.349:1.686:.168:0:.272:-1.534:2
        odd format=argb,colorchannelmixer=2:2:2:2:-2:-2:-2:-2:2:-2:2:-2:-2:-2:1:2
        odd format=gbrap,colorchannelmixer=.393:.769:-.189:0.1:.349:1.686:.168:-0.2:.272:-1.534:2:0.3:0.5:0.1:0:0.4
        odd format=gbrp10le,colorchannelmixer=.393:.769:-.189:0:.349:1.686:.168:0:.272:-1.534:2
        odd format=gbrap12le,colorchannelmixer=2:2:2:2:-2:-2:-2:-2:2:-2:2:-2:-2:-2:1:2
        scale=5:7:flags=neighbor,format=gbrap,colorchannelmixer=.5:.5:.5:.5
        format=rgb24,colorchannelmixer=rr=0.3:gr=1.2:bb=-1:br=1.5:pc=max:pa=1
        format=rgb48le,colorchannelmixer=rr=0.3:gr=1.2:bb=-1:br=1.5:pc=avg:pa=1
        format=gbrp10le,colorchannelmixer=rr=0.3:gr=1.2:bb=0.4:br=0.3:pc=sum:pa=1
        format=gbrap16le,colorchannelmixer=rr=0.3:gr=1.2:bb=0.4:br=0.3:pc=nrm:pa=1
        format=rgba64le,colorchannelmixer=rr=0.3:gr=1.2:bb=0.4:br=0.3:pc=pwr:pa=1
        odd format=bgr24,colorchannelmixer=rr=-0.8:rg=0.3:gg=-1:pc=lum
        odd format=argb,colorchannelmixer=rr=0.3:gr=1.2:bb=-1:br=1.5:ar=0.3:pc=nrm:pa=0.8
        odd format=0bgr,colorchannelmixer=rr=0.3:gr=1.2:bb=-1:br=1.5:pc=avg:pa=0.8
        odd format=bgr48le,colorchannelmixer=.393:.769:-.189:0:.349:1.686:.168:0:.272:-1.534:2
        odd format=bgra64le,colorchannelmixer=2:2:2:2:-2:-2:-2:-2:2:-2:2:-2:-2:-2:1:2
        odd format=gbrap10le,colorchannelmixer=rr=-0.8:rg=0.3:gg=-1:bb=-0.5:aa=0.5:pc=lum
        odd format=gbrp14le,colorchannelmixer=.5:.5:.5:0:.25:.125:1.5
        odd format=gbrp9le,colorchannelmixer=.393:.769:.189:0:.349:.686:.168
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
}
