using static SharpFF.Tests.VideoGraph;

namespace SharpFF.Tests;

/// <summary>Denoise, deblock and sharpen. The syntax of the lines is described in <see cref="VideoGraph"/>.</summary>
public class VideoDenoiseTests
{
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
        odd format=yuv444p,deband=coupling=1:range=8
        format=gbrp10le,deband=coupling=1:range=5:blur=0:1thr=0.2:2thr=0.2:3thr=0.3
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
        odd gradfun=20:4
        odd gradfun=5:17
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
        bm3d=sigma=50:block=8:bstep=8:group=4
        bm3d=sigma=50:block=16:bstep=8:group=8
        split[a][b];[a]bm3d=sigma=30:block=16[c];[b][c]bm3d=sigma=30:estim=final:block=16:bstep=8:group=4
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

    /// <summary>uspp with the encoders that have a decoder. Their output depends on the CPU in C, too.</summary>
    [Fact]
    public void OtherCodecs() => Run("""
        uspp=2:8:codec=flv
        uspp=2:8:codec=h263p
        uspp=2:8:codec=mpeg1video
        uspp=2:8:codec=mpeg2video
        uspp=2:8:codec=mpeg4
        uspp=3:20:codec=mpeg4
        uspp=2:8:codec=msmpeg4v2
        uspp=2:8:codec=msmpeg4
        uspp=2:8:codec=wmv1
        uspp=2:8:codec=wmv2
        uspp=2:8:codec=mjpeg
        uspp=2:8:codec=yuv4
        uspp=2:8:codec=pgmyuv
        uspp=2:8:codec=ffv1
        ! uspp=2:8:codec=h263
        ! uspp=2:8:codec=rv10
        ! uspp=2:8:codec=png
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
}
