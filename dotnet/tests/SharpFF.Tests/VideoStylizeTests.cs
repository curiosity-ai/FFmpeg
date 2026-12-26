using static SharpFF.Tests.VideoGraph;

namespace SharpFF.Tests;

/// <summary>Quality metrics, geometry, stylise and generated video. The syntax of the lines is described in <see cref="VideoGraph"/>.</summary>
public class VideoStylizeTests
{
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
        odd lenscorrection=k1=0.4:k2=0.3:cx=0.2:fc=red
        odd format=yuv444p10le,lenscorrection=k1=0.4:k2=0.3:fc=blue
        lenscorrection=k1=0.3:k2=0.2:cx=0.3:cy=0.7:i=bilinear:fc=red
        odd lenscorrection=k1=0.3:k2=-0.4:i=1:fc=blue@0.3
        format=gbrap,lenscorrection=k1=0.3:k2=-0.4:i=1:fc=yellow@0.3
        format=yuv422p12le,lenscorrection=k1=-0.5:k2=0.5:i=1
        odd format=gray16le,noise=alls=80,lenscorrection=k1=-0.5:k2=0.5:i=1
        odd format=yuv420p10le,lenscorrection=k1=0.01:k2=0:cx=0:cy=1:i=1
        noise=alls=80,lenscorrection=k1=0:k2=0:i=1
        scale=7:5:flags=neighbor,lenscorrection=k1=0.2:i=1
        scale=73:5:flags=neighbor,lenscorrection=k1=0.2:cx=1:cy=0:i=1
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

    /// <summary>Options whose vector code is not used by the default options, with 8 and more bits. Blend modes that overflow with 16 bits are left out: what C gives then depends on the position in the row.</summary>
    [Fact]
    public void Options() => Run("""
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=multiply
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=multiply
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=screen:all_opacity=0.6
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=screen:all_opacity=0.6
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=overlay
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=overlay
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=overlay
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=hardlight
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=hardlight
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=hardlight
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=softlight:all_opacity=0.6
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=softlight:all_opacity=0.6
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=exclusion
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=exclusion
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=pinlight
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=pinlight
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=pinlight
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=linearlight:all_opacity=0.6
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=linearlight:all_opacity=0.6
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=linearlight:all_opacity=0.6
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=multiply128
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=multiply128
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=multiply128
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=bleach
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=bleach
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=bleach
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=stain:all_opacity=0.6
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=stain:all_opacity=0.6
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=stain:all_opacity=0.6
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=heat
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=heat
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=heat
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=freeze
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=freeze
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=freeze
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=divide:all_opacity=0.6
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=divide:all_opacity=0.6
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=divide:all_opacity=0.6
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=dodge
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=dodge
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=dodge
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=burn
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=burn
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=burn
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=reflect:all_opacity=0.6
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=reflect:all_opacity=0.6
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=reflect:all_opacity=0.6
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=glow
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=glow
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=glow
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=vividlight
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=vividlight
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=vividlight
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=softdifference:all_opacity=0.6
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=softdifference:all_opacity=0.6
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=softdifference:all_opacity=0.6
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=hardoverlay
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=hardoverlay
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=geometric
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=geometric
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=geometric
        odd format=yuv422p10le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=harmonic:all_opacity=0.6
        odd format=gbrp12le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=harmonic:all_opacity=0.6
        odd format=gbrp16le,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode=harmonic:all_opacity=0.6
        format=yuv422p10le,deblock=filter=weak:block=4:alpha=0.3:beta=0.3
        format=gbrp12le,deblock=block=4:alpha=0.5:beta=0.4:gamma=0.4:delta=0.4
        deblock=block=4:alpha=0.2:beta=0.2:gamma=0.2:delta=0.2
        odd format=rgb24,hflip
        odd format=rgb24,transpose=1
        odd format=bgr48le,hflip
        odd format=bgr48le,transpose=1
        odd format=gbrp10le,hflip
        odd format=gbrp10le,transpose=1
        odd format=rgba,hflip
        odd format=rgba,transpose=1
        scale=5:7:flags=neighbor,format=rgb24,transpose=2,hflip
        format=yuv444p,vectorscope=mode=color3
        format=yuv444p,vectorscope=mode=color4:l=0.2:h=0.7
        format=yuv444p10le,vectorscope=mode=color3
        format=yuv444p,vectorscope=mode=color2
        format=yuv444p,vectorscope=mode=color3:l=0.2:h=0.7
        format=yuv444p,vectorscope=mode=color4:x=0:y=0
        format=yuv444p,waveform=mode=row:components=7:mirror=0:intensity=0.5
        geq=lum='p(X+0.3,Y)*0.5':cb='cb(X/2,Y+0.5)':cr='cr(X,Y)'
        format=yuv444p10le,geq=lum='lum(X*2,Y-3)':cb='cr(X,Y)':cr='cb(X/3,Y)':i=nearest
        perspective=x0=in:y0=3:x1=W-on:y1=1:x2=2:y2=H-in:x3=W:y3=H:eval=frame
        perspective=x0=0:y0=0:x1=on*7:y1=0:x2=0:y2=0:x3=3:y3=0:eval=frame
        format=yuv444p,waveform=mode=row:mirror=0:components=7
        fps=30,decimate=blockx=16:blocky=8
        odd fps=30,format=yuv422p10le,decimate
        fps=30,format=yuv444p,decimate=blockx=128:blocky=64
        format=yuv420p,v360=e:flat:yaw=20:interp=linear
        format=gbrp12le,v360=e:flat:yaw=20:interp=linear
        format=yuv420p,v360=e:flat:yaw=20:interp=cubic
        format=gbrp12le,v360=e:flat:yaw=20:interp=cubic
        format=yuv420p,v360=e:flat:yaw=20:interp=lagrange9
        format=gbrp12le,v360=e:flat:yaw=20:interp=lagrange9
        odd format=gbrap,colorchannelmixer=aa=0.5:ar=0.4,format=gbrap,premultiply=inplace=1
        odd format=gbrap,colorchannelmixer=aa=0.5:ar=0.4,format=gbrap,unpremultiply=inplace=1
        odd format=yuva420p,colorchannelmixer=aa=0.5:ar=0.4,format=yuva420p,premultiply=inplace=1
        odd format=yuva420p,colorchannelmixer=aa=0.5:ar=0.4,format=yuva420p,unpremultiply=inplace=1
        odd format=yuva422p10le,colorchannelmixer=aa=0.5:ar=0.4,format=yuva422p10le,premultiply=inplace=1
        odd format=yuva422p10le,colorchannelmixer=aa=0.5:ar=0.4,format=yuva422p10le,unpremultiply=inplace=1
        odd format=gbrap16le,colorchannelmixer=aa=0.5:ar=0.4,format=gbrap16le,premultiply=inplace=1
        odd format=gbrap16le,colorchannelmixer=aa=0.5:ar=0.4,format=gbrap16le,unpremultiply=inplace=1
        odd format=gbrap12le,colorchannelmixer=aa=0.5:ar=0.4,format=gbrap12le,premultiply=inplace=1
        odd format=gbrap12le,colorchannelmixer=aa=0.5:ar=0.4,format=gbrap12le,unpremultiply=inplace=1
        format=yuv420p,colorspace=all=bt709:iall=bt601-6-625:fast=1
        format=yuv444p,colorspace=all=bt709:iall=bt601-6-625:fast=1
        format=yuv422p10le,colorspace=all=bt709:iall=bt601-6-625:fast=1
        format=yuv420p,colorspace=all=bt2020:iall=smpte170m:fast=1:format=yuv420p10:range=pc
        format=yuv444p,colorspace=all=bt2020:iall=smpte170m:fast=1:format=yuv444p12:range=pc
        format=yuv422p10le,colorspace=all=bt2020:iall=smpte170m:fast=1:format=yuv422p:range=pc
        odd format=rgba,colorchannelmixer=aa=0.5:ar=0.4,format=yuva420p,split[a][b];[b]crop=70:50,hflip[c];[a][c]overlay=5:-3:format=yuv420
        odd format=rgba,colorchannelmixer=aa=0.5:ar=0.4,format=yuva420p,split[a][b];[b]crop=70:50,hflip[c];[a][c]overlay=5:-3:format=yuv420:alpha=premultiplied
        odd format=rgba,colorchannelmixer=aa=0.5:ar=0.4,format=yuva444p,split[a][b];[b]crop=70:50,hflip[c];[a][c]overlay=5:-3:format=yuv444
        odd format=rgba,colorchannelmixer=aa=0.5:ar=0.4,format=yuva444p,split[a][b];[b]crop=70:50,hflip[c];[a][c]overlay=5:-3:format=yuv444:alpha=premultiplied
        odd format=rgba,colorchannelmixer=aa=0.5:ar=0.4,format=yuva422p10le,split[a][b];[b]crop=70:50,hflip[c];[a][c]overlay=5:-3:format=yuv422p10
        odd format=rgba,colorchannelmixer=aa=0.5:ar=0.4,format=yuva422p10le,split[a][b];[b]crop=70:50,hflip[c];[a][c]overlay=5:-3:format=yuv422p10:alpha=premultiplied
        odd format=rgba,colorchannelmixer=aa=0.5:ar=0.4,format=gbrap,split[a][b];[b]crop=70:50,hflip[c];[a][c]overlay=5:-3:format=gbrp
        odd format=rgba,colorchannelmixer=aa=0.5:ar=0.4,format=gbrap,split[a][b];[b]crop=70:50,hflip[c];[a][c]overlay=5:-3:format=gbrp:alpha=premultiplied
        odd format=rgb24,colorlevels=rimin=0.05:gomax=0.9:preserve=lum
        odd format=rgba64le,colorlevels=rimin=0.05:gomax=0.9:preserve=max
        odd format=rgb24,colorlevels=rimin=0.05:gomax=0.9:preserve=avg
        odd format=rgba64le,colorlevels=rimin=0.05:gomax=0.9:preserve=sum
        odd format=rgb24,colorlevels=rimin=0.05:gomax=0.9:preserve=nrm
        odd format=rgba64le,colorlevels=rimin=0.05:gomax=0.9:preserve=pwr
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
        0 zoompan=d=3:s=160x120,fps=50
        0 zoompan=d=3:s=160x120,tpad=stop=3:start=2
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
        odd format=rgb8,format=rgba,super2xsai
        odd format=bgr4_byte,format=rgb24,super2xsai
        odd format=rgb8,format=rgb565be,super2xsai
        odd format=bgr4_byte,format=argb,super2xsai
        scale=8:5:flags=neighbor,format=rgb24,super2xsai
        scale=17:5:flags=neighbor,format=rgb555le,super2xsai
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
}
