using static SharpFF.Tests.VideoGraph;

namespace SharpFF.Tests;

/// <summary>Fields, frame rate and motion. The syntax of the lines is described in <see cref="VideoGraph"/>.</summary>
public class VideoFieldTests
{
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
        scale=19:17:flags=neighbor,tmidequalizer=radius=3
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
    public void Deinterlacers() => Run("""
        w3fdif
        w3fdif=filter=simple
        odd w3fdif=mode=frame:parity=bff
        setfield=bff,w3fdif
        P setfield=tff,w3fdif
        w3fdif=deint=interlaced
        w3fdif=enable=between(n\,3\,6)
        format=yuv420p10le,w3fdif
        odd format=yuv444p12le,w3fdif=simple
        odd format=yuv444p14le,w3fdif
        scale=19:17:flags=neighbor,w3fdif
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
        scale=68:50:flags=neighbor,telecine,pullup
        scale=76:50:flags=neighbor,noise=alls=40:allf=t,telecine,pullup=mp=v:jl=0:jr=0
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
}
